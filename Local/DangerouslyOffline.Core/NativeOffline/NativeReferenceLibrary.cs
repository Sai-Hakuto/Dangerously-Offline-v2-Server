using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Definition documents that are the same for every commander, staged as files under the workspace folder native-resources and named
/// by a manifest with their hashes. A bundle is accepted as a whole or not at all, kept in memory and served byte for byte; a newly
/// published manifest is noticed on the next read. No player state is ever installed here.
/// Contract: docs/contracts/core-data/NativeReferenceLibrary.md.
/// </summary>
internal sealed class NativeReferenceLibrary
{
    private const string Resources = "/2.0/elite/resources/";
    private const string Recipes = "/2.0/elite/synthesis/recipes", UssRegions = Resources + "ussregion/list",
        Powers = "/2.0/elite/powerplay2/powers/list", Permits = Resources + "permits";
    private const int LargestManifest = 64 * 1024, LargestDocument = 16 * 1024 * 1024, LargestBundle = 64 * 1024 * 1024, LongestFileName = 160;

    /// <summary>Every operation a bundle may stage. The /edo/store/ keys are private keys of the store, never client routes.</summary>
    internal static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        Resources + "dictionary", Resources + "finance", Resources + "loadingscreentips", Resources + "microresources",
        Permits, Resources + "commodities", UssRegions, Resources + "squadron/perks", Recipes, Powers, EngineerList,
        "/2.0/elite/colonisation/resources/optionsfulllist", "/2.0/elite/colonisation/resources/marketlink/weighting", "/2.0/elite/techbroker/list",
        NativeStoreServices.Categories, NativeStoreServices.Featured, NativeStoreServices.Catalogue,
        NativeStoreBundles.FeaturedBundles, NativeStoreBundles.Loadouts, NativeStoreLanguage.Texts
    };

    private readonly string folder;
    private readonly string manifestFile;
    private readonly object gate=new();
    private Dictionary<string, NativeDataReply> documents = [];
    private string acceptedManifest = "";
    private string? refusedManifest;

    /// <summary>The 4.5 documents served to 337337 commanders only (docs/v2/V2-CONTENT.md): {workspace}/native-resources-337337, same manifest
    /// format, the manifest naming the 337337 client image. A document it lacks falls back to the ordinary library.</summary>
    internal const string LawAndDisorderFolder = "native-resources-337337";
    private readonly string? requiredBuild;

    /// <param name="folderName">The staging folder under the workspace (default native-resources).</param>
    /// <param name="requiredBuild">When set, a manifest naming any other client build is refused.</param>
    /// <param name="optional">When set, a folder that cannot be loaded at start is logged and served empty (a later valid manifest is
    /// picked up on read) instead of stopping the server: the 4.5 folder must never take legacy commanders down with it.</param>
    internal NativeReferenceLibrary(string workspace, string folderName = "native-resources", string? requiredBuild = null, bool optional = false)
    {
        this.requiredBuild = requiredBuild;
        folder = Path.Combine(Path.GetFullPath(workspace), folderName);
        // Full and split release packs live under native-resources. Keep the explicit
        // sibling first for existing TEST installations and independently staged packs.
        if(folderName==LawAndDisorderFolder&&!Directory.Exists(folder))
            folder=Path.Combine(Path.GetFullPath(workspace),"native-resources",LawAndDisorderFolder);
        manifestFile = Path.Combine(folder, "manifest.json");
        if (!Directory.Exists(folder)) return;
        try
        {
            if (!File.Exists(manifestFile)) throw new InvalidDataException("The staged reference folder has no manifest.");
            var manifest = ReadWhole(manifestFile, LargestManifest);
            documents = LoadBundle(manifest);
            acceptedManifest = Digest(manifest);
        }
        catch (Exception failure) when (optional && failure is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("error", "resources.hotload", "resources.optional.rejected",
                "An optional reference folder was refused at start; it serves nothing until a valid manifest is published.",
                new Dictionary<string, string?> { ["folder"] = folderName }, failure);
        }
    }

    internal NativeDataReply? Read(string operation)
    {
        lock (gate) return ReadCore(operation);
    }
    internal NativeDataReply? ReadEngineerList(string? language)
    {
        lock(gate)
        {
            if(ReadCore(EngineerList) is not {} original)return null;
            var selected=NativeEngineerDialogue.Language(language);
            return NativeEngineerDialogue.Project(original,documents.GetValueOrDefault(NativeEngineerDialogue.Key(selected)),selected);
        }
    }
    /// <summary>The staged document of an operation, after looking for a newly published manifest. The caller holds the lock.</summary>
    private NativeDataReply? ReadCore(string operation)
    {
        if (!Operations.Contains(operation)) return null;
        FollowManifest();
        return documents.GetValueOrDefault(operation);
    }

    /// <summary>Switches to the bundle of a changed manifest when all of it is valid; otherwise the snapshot in service stays.</summary>
    private void FollowManifest()
    {
        var seen = "unreadable";
        try
        {
            if (!File.Exists(manifestFile)) return;
            RefuseLink(folder);
            var manifest = ReadWhole(manifestFile, LargestManifest);
            seen = Digest(manifest);
            if (seen == acceptedManifest) return;
            var bundle = LoadBundle(manifest);
            documents = bundle;
            acceptedManifest = seen;
            refusedManifest = null;
            OfflineDiagnostics.Current?.Write("info", "resources.hotload", "resources.activated", "A newly published reference bundle is in service.",
                new Dictionary<string, string?> { ["manifestRevision"] = seen[..12], ["documents"] = bundle.Count.ToString() });
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // One row per bad manifest, however often it is read again.
            if (refusedManifest == seen) return;
            refusedManifest = seen;
            OfflineDiagnostics.Current?.Write("error", "resources.hotload", "resources.reload.rejected",
                "A published reference bundle was refused; the previous documents stay in service.", null, failure);
        }
    }

    /// <summary>Builds a complete new snapshot from a manifest, or throws: a snapshot in use is never edited.</summary>
    private Dictionary<string, NativeDataReply> LoadBundle(byte[] manifest)
    {
        try
        {
            RefuseLink(folder);
            using var parsed = JsonDocument.Parse(manifest);
            var root = parsed.RootElement;
            var image = root.GetProperty("gameSha256").GetString();
            if (root.GetProperty("schema").GetInt32() != 1 || !NativeClientBuild.IsRecognizedHash(image))
                throw new InvalidDataException("The reference manifest is not for a recognized client image.");
            var client = NativeClientBuild.FromHash(image);
            if (root.GetProperty("build").GetString() != client.Build)
                throw new InvalidDataException("The reference manifest names another build than its client image.");
            if (requiredBuild is not null && client.Build != requiredBuild)
                throw new InvalidDataException("The reference manifest is not for the client build this folder serves.");
            var listed = root.GetProperty("documents");
            if (listed.ValueKind != JsonValueKind.Array || listed.GetArrayLength() > Operations.Count + 2)
                throw new InvalidDataException("The reference manifest does not list a bounded set of documents.");

            var bundle = new Dictionary<string, NativeDataReply>(StringComparer.Ordinal);
            long total = 0;
            foreach (var row in listed.EnumerateArray())
            {
                var operation = row.GetProperty("operation").GetString() ?? "";
                var file = row.GetProperty("file").GetString() ?? "";
                var digest = row.GetProperty("sha256").GetString() ?? "";
                var language = row.TryGetProperty("language", out var chosen) ? chosen.GetString() : null;
                if (!Operations.Contains(operation)) throw new InvalidDataException("A reference document names an operation that cannot be staged.");
                var key = operation;
                if (!string.IsNullOrEmpty(language))
                {
                    // Only the engineer list has language snapshots, next to its base document.
                    if (operation != EngineerList || language is not ("en" or "ru"))
                        throw new InvalidDataException("A reference document carries a language it cannot have.");
                    key = NativeEngineerDialogue.Key(language);
                }
                var markup = operation is Recipes or UssRegions;
                if (bundle.ContainsKey(key) || !PlainFileName(file) || !file.EndsWith(markup ? ".xml" : ".json", StringComparison.Ordinal))
                    throw new InvalidDataException("A reference document is listed twice or under an unusable file name.");

                var content = ReadWhole(Path.Combine(folder, file), LargestDocument);
                total += content.Length;
                if (total > LargestBundle) throw new InvalidDataException("The reference bundle is larger than its bound.");
                if (Digest(content) != digest) throw new InvalidDataException("A reference document differs from its published hash.");
                var text = StrictUtf8.GetString(content);
                if (markup) CheckMarkup(content);
                else CheckDefinitions(operation, content, client.Version);
                bundle.Add(key, new NativeDataReply(200, text));
            }
            NativeEngineerDialogue.ValidateSnapshots(bundle);
            return bundle;
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException
            or FormatException or XmlException or OverflowException)
        {
            throw new InvalidDataException("The staged reference bundle is not valid.", failure);
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static bool PlainFileName(string file) => file.Length is > 0 and <= LongestFileName && Path.GetFileName(file) == file
        && file.All(static letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_' or '.');

    /// <summary>A JSON document has an object at its root; the operations with a known shape are checked against it.</summary>
    private static void CheckDefinitions(string operation, byte[] content, uint clientVersion)
    {
        using var parsed = JsonDocument.Parse(content);
        var root = parsed.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A reference document is not a JSON object.");
        switch (operation)
        {
            case Powers: ValidatePowers(root, clientVersion); break;
            case Permits: ValidatePermits(root); break;
            case NativeStoreServices.Categories: ValidateLiveryCategories(root, clientVersion); break;
            case EngineerList: ValidateEngineerList(root); break;
            case NativeStoreServices.Featured or NativeStoreBundles.FeaturedBundles: _ = NativeStoreServices.ParseFeatured(root); break;
            case NativeStoreBundles.Loadouts: _ = NativeStoreBundles.ParseLoadouts(root); break;
            case NativeStoreServices.Catalogue: _ = NativeStoreServices.ParseCatalogue(root); break;
            case NativeStoreLanguage.Texts: _ = NativeStoreLanguage.ParseTexts(root); break;
        }
    }

    /// <summary>An XML document must be well formed to its end; document type definitions are not accepted.</summary>
    private static void CheckMarkup(byte[] content)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LargestDocument };
        using var reader = XmlReader.Create(new MemoryStream(content, writable: false), settings);
        while (reader.Read()) { }
    }

    private static string Digest(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static void RefuseLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Staged reference data may not be reached through a link.");
    }

    /// <summary>The whole content of a plain file that is neither empty nor larger than the bound.</summary>
    private static byte[] ReadWhole(string path, int bound)
    {
        RefuseLink(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 1 || file.Length > bound) throw new InvalidDataException("A staged reference file is empty or exceeds its bound.");
        var content = new byte[(int)file.Length];
        file.ReadExactly(content);
        return content;
    }
    internal const string EngineerList="/2.0/elite/crafting/engineer/list";
    /// <summary>
    /// Engineer definitions as the client reader 1234EB0 accepts them: engineers and onfootengineers are objects; every ship row has
    /// an integral id equal to its key, string name, integral market_id, string conversation_graph and string voice_script (a row
    /// missing any of these is silently skipped by the client, so its workshop would never resolve). At least one ship row: an empty
    /// list leaves every workshop unresolved, which the empty startup answer already expresses. Ship market_ids must be unique (the
    /// client takes the first market match in hash order). On-foot rows are checked for an id only (their schema is not modelled).
    /// </summary>
    internal static void ValidateEngineerList(JsonElement root)
    {
        static bool Integral(JsonElement row,string name,out ulong value)
        {
            value=0;
            return row.TryGetProperty(name,out var member)&&member.ValueKind==JsonValueKind.Number&&member.GetRawText().All(char.IsAsciiDigit)&&member.TryGetUInt64(out value);
        }
        static bool Text(JsonElement row,string name)=>row.TryGetProperty(name,out var member)&&member.ValueKind==JsonValueKind.String;
        if(!root.TryGetProperty("engineers",out var ship)||ship.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("onfootengineers",out var foot)
            ||foot.ValueKind!=JsonValueKind.Object||ship.EnumerateObject().Count() is 0 or >256||foot.EnumerateObject().Count()>256)
            throw new InvalidDataException("Invalid engineer definition list.");
        var markets=new HashSet<ulong>();
        foreach(var entry in ship.EnumerateObject())
        {
            var row=entry.Value;
            if(row.ValueKind!=JsonValueKind.Object||!Integral(row,"id",out var id)||entry.Name!=id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ||!Text(row,"name")||!Integral(row,"market_id",out var market)||market==0||!markets.Add(market)||!Text(row,"conversation_graph")||!Text(row,"voice_script"))
                throw new InvalidDataException("Invalid engineer definition.");
        }
        foreach(var entry in foot.EnumerateObject())
            if(entry.Value.ValueKind!=JsonValueKind.Object||!Integral(entry.Value,"id",out var id)||entry.Name!=id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidDataException("Invalid on-foot engineer definition.");
    }
    /// <summary>
    /// Captured livery categories shape: filters is an array of filter objects; ship_model and extra_type are filter objects. Each attribute
    /// value is a string up to client 334925 (EVIDENCE full-20261117-123254: "19":"asp") and an object {display_name, item_name} of strings from
    /// client 337337 on (EVIDENCE full-20261209-201817 / -205116: "720":{"display_name":"Copperhead","item_name":"mediumsmuggler01"}); a
    /// document of the other build's shape is refused.
    /// </summary>
    internal static void ValidateLiveryCategories(JsonElement root,uint clientVersion=0)
    {
        var objects=clientVersion>=NativeCrimeModels.Crime2Build;
        bool Value(JsonElement value)=>objects
            ?value.ValueKind==JsonValueKind.Object&&value.TryGetProperty("display_name",out var shown)&&shown.ValueKind==JsonValueKind.String
                &&value.TryGetProperty("item_name",out var item)&&item.ValueKind==JsonValueKind.String
            :value.ValueKind==JsonValueKind.String;
        bool Filter(JsonElement filter)=>filter.ValueKind==JsonValueKind.Object&&filter.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number
            &&filter.TryGetProperty("attribute_code",out var code)&&code.ValueKind==JsonValueKind.String
            &&filter.TryGetProperty("attributes",out var attributes)&&attributes.ValueKind==JsonValueKind.Object
            &&attributes.EnumerateObject().All(item=>Value(item.Value)&&ulong.TryParse(item.Name,out _));
        if(!root.TryGetProperty("filters",out var filters)||filters.ValueKind!=JsonValueKind.Array||!filters.EnumerateArray().All(Filter)
            ||!root.TryGetProperty("ship_model",out var model)||!Filter(model)||!root.TryGetProperty("extra_type",out var extra)||!Filter(extra))
            throw new InvalidDataException("Invalid livery categories document.");
    }
    /// <summary>
    /// A Powerplay catalogue the client can index: at least one power (an empty catalogue crashes its spatial index), every power an
    /// object with members. Client 334925 reads the last perk of every power, so there each power needs a non-empty perk list.
    /// </summary>
    internal static void ValidatePowers(JsonElement root,uint clientVersion)
    {
        var powers = root.GetProperty("powers");
        if (powers.ValueKind != JsonValueKind.Array || powers.GetArrayLength() is < 1 or > 1024)
            throw new InvalidDataException("The powers catalogue needs between 1 and 1024 powers.");
        var perksRead = clientVersion == 334925;
        foreach (var power in powers.EnumerateArray())
        {
            if (power.ValueKind != JsonValueKind.Object || !power.EnumerateObject().Any())
                throw new InvalidDataException("A power of the catalogue is not an object with members.");
            if (!perksRead) continue;
            if (!power.TryGetProperty("perks", out var perks) || perks.ValueKind != JsonValueKind.Array || perks.GetArrayLength() == 0)
                throw new InvalidDataException("A power of the catalogue has no perks for this client build.");
        }
    }

    /// <summary>A permit catalogue is one map keyed by the permit id; each permit lists the systems it opens.</summary>
    internal static void ValidatePermits(JsonElement root)
    {
        var permits = root.GetProperty("permits");
        if (root.EnumerateObject().Count() != 1 || permits.ValueKind != JsonValueKind.Object || permits.EnumerateObject().Count() > 4096)
            throw new InvalidDataException("The permit catalogue is not a single bounded map.");
        foreach (var entry in permits.EnumerateObject())
        {
            var permit = entry.Value;
            var keyed = uint.TryParse(entry.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var key) && key <= ushort.MaxValue;
            if (!keyed || permit.ValueKind != JsonValueKind.Object || permit.EnumerateObject().Count() != 3)
                throw new InvalidDataException("A permit is not keyed by its id or is not a three-member object.");
            var id = permit.GetProperty("id");
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetUInt64(out var named) || named != key)
                throw new InvalidDataException("A permit id differs from its key.");
            var description = permit.GetProperty("description");
            if (description.ValueKind != JsonValueKind.String || description.GetString()!.Length > 4096)
                throw new InvalidDataException("A permit description is not bounded text.");
            var systems = permit.GetProperty("systems");
            if (systems.ValueKind != JsonValueKind.Array || systems.GetArrayLength() > 65_536)
                throw new InvalidDataException("A permit does not list a bounded set of systems.");
            foreach (var system in systems.EnumerateArray())
                if (system.ValueKind != JsonValueKind.Number || !system.TryGetUInt64(out var address) || address == 0)
                    throw new InvalidDataException("A permit names an invalid system address.");
        }
    }
}
