using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Xml;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The content of galaxy.json (docs/contracts/core-world/SharedGalaxyStore.md, "File format"). The four members, their order
/// and their start values are the file format; documents are kept as text.
/// </summary>
public sealed class SharedGalaxyState {
    public int Schema { get; set; } = SharedGalaxyStore.FileSchema;

    public long Revision { get; set; } = 0L;

    public Dictionary<string, string> Definitions { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public Dictionary<ulong, string> Systems { get; set; } = new Dictionary<ulong, string>();
}

/// <summary>
/// World data owned by the server rather than by a commander: administrator overrides of a few game definitions and one
/// document per known star system. Nothing is cached; each call takes the lock file, reads galaxy.json and, for a change,
/// replaces it. Contract: docs/contracts/core-world/SharedGalaxyStore.md.
/// </summary>
public sealed class SharedGalaxyStore {
    internal const int FileSchema = 1;
    private const int MostSystems = 4096, MostPowers = 1024, DeepestJson = 64;
    /// <summary>The strict generated format (exact member names, numbers as numbers), which also keeps a newer version's unknown members.</summary>
    private static readonly JsonTypeInfo<SharedGalaxyState> FileFormat = (JsonTypeInfo<SharedGalaxyState>)new JsonSerializerOptions(CoreJsonContext.Default.Options) {
        TypeInfoResolver = CoreJsonContext.Default.WithAddedModifier(UnknownMembers.AddTo)
    }.GetTypeInfo(typeof(SharedGalaxyState));
    private const long LargestFile = 64L * 1024 * 1024;
    private const int LargestDocument = 2 * 1024 * 1024;
    private const ulong HighestAddress = 0x007F_FFFF_FFFF_FFFF;
    private const string Recipes = "/2.0/elite/synthesis/recipes", UssRegions = "/2.0/elite/resources/ussregion/list";
    private const string Powers = "/2.0/elite/powerplay2/powers/list", Commodities = "/2.0/elite/resources/commodities";
    private const string Permits = "/2.0/elite/resources/permits";
    private static readonly TimeSpan LeaseLimit = TimeSpan.FromSeconds(10), LeasePause = TimeSpan.FromMilliseconds(5);

    private static readonly string[] Shareable = [
        "/2.0/elite/resources/dictionary",
        "/2.0/elite/resources/finance",
        "/2.0/elite/resources/loadingscreentips",
        "/2.0/elite/resources/microresources",
        Permits,
        Commodities,
        UssRegions,
        Recipes,
        Powers,
        "/2.0/elite/colonisation/resources/optionsfulllist",
        "/2.0/elite/colonisation/resources/marketlink/weighting"
    ];

    /// <summary>The only paths that may be published to everybody, in the order the administrator sees them. Never a player path.</summary>
    public static IReadOnlyList<string> DefinitionOperations { get; } = Array.AsReadOnly(Shareable);

    private readonly string folder;
    private readonly string galaxyFile;

    public SharedGalaxyStore(string workspace) {
        folder = Path.GetFullPath(workspace);
        galaxyFile = Path.Combine(folder, "galaxy.json");
    }

    public SharedGalaxyState Snapshot() {
        using var lease = Lease();
        return Load();
    }

    public NativeDataReply? Definition(string operation) {
        if (!Listed(operation)) return null;
        using var lease = Lease();
        return Load().Definitions.TryGetValue(operation, out var document) ? new NativeDataReply(200, document) : null;
    }

    public NativeDataReply System(ulong address, NativeSystemMetadata? seed) {
        using var lease = Lease();
        var galaxy = Load();
        if (galaxy.Systems.TryGetValue(address, out var known)) return new NativeDataReply(200, known);
        if (seed is null || seed.Address != address) return new NativeDataReply(404, "{\"error\":\"UnknownSharedSystem\"}");

        var document = seed.Serialize(address);
        ValidateSystem(address, document);
        RequireRoom(galaxy);
        galaxy.Systems.Add(address, document);
        galaxy.Revision = checked(galaxy.Revision + 1);
        Store(galaxy, keepDatedCopy: false);
        return new NativeDataReply(200, document);
    }

    public SharedGalaxyState Update(string version, string kind, string key, string payload) {
        using var lease = Lease();
        var galaxy = Load();
        if (!string.Equals(version, galaxy.Revision.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) throw new SaveConflictException();
        try {
            switch (kind) {
                case "definition":
                    ValidateDefinition(key, payload);
                    galaxy.Definitions[key] = payload;
                    break;
                case "system":
                    if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var address))
                        throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text365"));
                    ValidateSystem(address, payload);
                    if (!galaxy.Systems.ContainsKey(address)) RequireRoom(galaxy);
                    galaxy.Systems[address] = payload;
                    break;
                default:
                    throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text367"));
            }
        }
        catch (Exception structural) when (structural is JsonException or XmlException or KeyNotFoundException or InvalidOperationException or FormatException) {
            throw new InvalidDataException(AppText.Get("SharedGalaxyStore.Text368"), structural);
        }
        galaxy.Revision = checked(galaxy.Revision + 1);
        Store(galaxy, keepDatedCopy: true);
        return galaxy;
    }

    internal static void ValidateDefinition(string operation, string payload) {
        RequireDocument(payload);
        if (!Listed(operation)) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text372"));

        if (operation is Recipes or UssRegions) {
            var rules = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LargestDocument };
            using var text = new StringReader(payload);
            using var xml = XmlReader.Create(text, rules);
            while (xml.Read()) { }
            return;
        }

        using var parsed = Parse(payload);
        var root = parsed.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text373"));
        switch (operation) {
            case Powers:
                var usable = root.TryGetProperty("powers", out var powers) && powers.ValueKind == JsonValueKind.Array
                    && powers.GetArrayLength() is >= 1 and <= MostPowers;
                if (usable)
                    foreach (var power in powers.EnumerateArray()) {
                        if (power.ValueKind == JsonValueKind.Object && power.EnumerateObject().MoveNext()) continue;
                        usable = false;
                        break;
                    }
                if (!usable) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text374"));
                break;
            case Commodities:
                if (!root.TryGetProperty("commodities", out var commodities) || commodities.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                    throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text375"));
                break;
            case Permits:
                NativeReferenceLibrary.ValidatePermits(root);
                break;
        }
    }

    internal static void ValidateSystem(ulong address, string payload) {
        RequireDocument(payload);
        if (address == 0 || address > HighestAddress) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text376"));

        using var parsed = Parse(payload);
        // The JSON reader's own exceptions report a missing member or a member of another kind; they are not translated here.
        var outer = parsed.RootElement.GetProperty("starsystem");
        var inner = outer.GetProperty("starsystem");

        var identified = inner.GetProperty("address").GetUInt64() == address
            && inner.GetProperty("id").GetUInt64() != 0
            && !string.IsNullOrWhiteSpace(inner.GetProperty("name").GetString())
            && outer.GetProperty("polities").ValueKind == JsonValueKind.Object
            && outer.GetProperty("unownedSettlements").ValueKind == JsonValueKind.Object;
        if (!identified) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text377"));

        foreach (var rating in (ReadOnlySpan<string>)["wealth", "security", "standardofliving", "developmentlevel"]) {
            var value = inner.GetProperty(rating).GetDouble();
            if (!double.IsFinite(value) || value < 0 || value > float.MaxValue) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text378"));
        }
    }

    private static bool Listed(string? operation) => operation is not null && Array.IndexOf(Shareable, operation) >= 0;

    private static JsonDocument Parse(string payload) => JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = DeepestJson });

    /// <summary>A document must say something and stay within 2 MiB once encoded.</summary>
    private static void RequireDocument(string? payload) {
        if (string.IsNullOrWhiteSpace(payload) || Encoding.UTF8.GetByteCount(payload) > LargestDocument)
            throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text379"));
    }

    private static void RequireRoom(SharedGalaxyState galaxy) {
        if (galaxy.Systems.Count >= MostSystems) throw new ArgumentException(AppText.Get("SharedGalaxyStore.Text366"));
    }

    /// <summary>
    /// The exclusive hold on galaxy.lock for one operation. Another holder shows as an IOException of the open; that is waited
    /// out in small steps until ten seconds have passed since the operation began.
    /// </summary>
    private FileStream Lease() {
        var giveUp = Environment.TickCount64 + (long)LeaseLimit.TotalMilliseconds;
        Directory.CreateDirectory(folder);
        var lockFile = Path.Combine(folder, "galaxy.lock");
        while (true) {
            try {
                return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 <= giveUp) {
                Thread.Sleep(LeasePause);
            }
        }
    }

    /// <summary>Reads the file as it is now. A file that cannot be used fails the operation; nothing is repaired.</summary>
    private SharedGalaxyState Load() {
        var file = new FileInfo(galaxyFile);
        if (!file.Exists) return new SharedGalaxyState();
        if (file.Length > LargestFile) throw new InvalidDataException(AppText.Get("SharedGalaxyStore.Text369"));

        var galaxy = JsonSerializer.Deserialize(File.ReadAllBytes(galaxyFile), FileFormat)
            ?? throw new InvalidDataException(AppText.Get("SharedGalaxyStore.Text370"));
        var usable = galaxy.Schema == FileSchema && galaxy.Revision >= 0
            && galaxy.Definitions is { Count: var definitions } && definitions <= Shareable.Length
            && galaxy.Systems is { Count: var systems } && systems <= MostSystems;
        if (!usable) throw new InvalidDataException(AppText.Get("SharedGalaxyStore.Text371"));

        foreach (var (operation, document) in galaxy.Definitions) ValidateDefinition(operation, document);
        foreach (var (address, document) in galaxy.Systems) ValidateSystem(address, document);
        return galaxy;
    }

    /// <summary>Writes a candidate beside the file, forces it to the disk and swaps it in. An update first keeps a dated copy of the file it replaces.</summary>
    private void Store(SharedGalaxyState galaxy, bool keepDatedCopy) {
        Directory.CreateDirectory(folder);
        if (keepDatedCopy && File.Exists(galaxyFile)) {
            var copies = Path.Combine(folder, "galaxy-backups");
            Directory.CreateDirectory(copies);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            File.Copy(galaxyFile, Path.Combine(copies, stamp + "-" + Guid.NewGuid().ToString("N") + ".json"));
        }

        var candidate = Path.Combine(folder, "galaxy-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                JsonSerializer.Serialize(output, galaxy, FileFormat);
                output.Flush(flushToDisk: true);
            }
            StateStore.Commit(candidate, galaxyFile);
        }
        finally {
            if (File.Exists(candidate)) File.Delete(candidate);
        }
    }
}
