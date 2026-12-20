using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core.Mods;

/// <summary>One recipe operation of a package: its recipe member, its index there and the operation object as written.</summary>
public sealed record ModOperation(string File, int Index, string Op, JsonObject Body);

/// <summary>A package that passed the structural parse (<see cref="ModPackageFormat.Parse"/>): the manifest's identity and declarations, the recipe
/// operations as data (no op semantics) and the SHA-256 and size of the whole archive.</summary>
public sealed record ModPackage(string Format, string Id, string Version, string Title, string Author, string Description, string Effect,
    IReadOnlyList<string> Parts, string BuildClass, IReadOnlyList<string> Touches, IReadOnlyList<string> SavedReferences,
    IReadOnlyList<string> Assets, IReadOnlyList<ModOperation> Operations, string Sha256, long Bytes);

/// <summary>
/// The server's structural parser of <c>.edomod</c> packages (docs/mods/SERVER-MODS-S1.md, spec 3.9): a C# port of
/// <c>testing_tools/mod-manager/edomod_core/packages.py</c> <c>parse</c> without the op registry. The archive is read from memory by member
/// name and never extracted; the central directory is read here (not by <see cref="ZipArchive"/>), so duplicate members, the compression method,
/// encryption and every declared size are checked before a byte is inflated, and inflating stops at the declared size (zip-bomb safe).
/// Every refusal is an <see cref="InvalidDataException"/> whose message is the Python parser's sentence where one exists.
/// The server is deliberately stricter than Python's zipfile on hand-made archives: it refuses ZIP64, data before the archive, a member name that differs
/// between the central and the local header, overlapping members, encryption, and member names with a backslash or a NUL (Windows Python
/// rewrites the backslash to a slash). JSON must be UTF-8 (an optional UTF-8 BOM is skipped, as Python's <c>json.loads</c> on bytes does) and
/// is refused with a duplicate field at any depth, as <c>object_pairs_hook=json_object</c> refuses it.
/// </summary>
public static class ModPackageFormat
{
    public const string ManifestName = "manifest.json", FormatV1 = "edo-mod/1", FormatV2 = "edo-mod/2", AssetDirectory = "assets/", RecipeDirectory = "recipes/";
    /// <summary>packages.LIMIT: one recipe, the manifest and a whole edo-mod/1 package.</summary>
    public const int Limit = 256 * 1024;
    public const int MaxRecipes = 8, MaxOperations = 256, MaxAssets = 32, MaxSide = 4096;
    public const int MaxAssetBytes = 16 * 1024 * 1024, MaxAssetTotalBytes = 64 * 1024 * 1024;
    /// <summary>packages.MAX_PACKAGE = (1 + MAX_RECIPES) * LIMIT + assets.MAX_TOTAL_BYTES + 64 KiB.</summary>
    public const int MaxPackage = (1 + MaxRecipes) * Limit + MaxAssetTotalBytes + 64 * 1024;
    public const string Build = "334925";
    public const string VisualOnlyRefusal = "S1 accepts visual-only packages (texture.replace, loc.replace)";
    private const string HullRecipe = "recipes/hull-slots.json", TwinRecipe = "recipes/ship-clone.json";

    /// <summary>packages.FIELDS: the exact member set of a manifest.</summary>
    public static IReadOnlySet<string> Fields { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "format", "id", "version", "title", "author", "description", "effect", "buildClass", "builds", "parts",
        "requires", "conflicts", "reservedIds", "touches", "savedReferences", "files", "evidence"
    };

    private static readonly Regex RecipeName = new(@"\Arecipes/[a-z0-9][a-z0-9-]{0,63}\.json\z", RegexOptions.CultureInvariant);
    private static readonly Regex AssetName = new(@"\Aassets/[a-z0-9][a-z0-9_-]{0,63}\.png\z", RegexOptions.CultureInvariant);
    private static readonly Regex IdPattern = new(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"\A(0|[1-9][0-9]{0,7})(\.(0|[1-9][0-9]{0,7})){2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex HexPattern = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    // os.path.isreserved (Python 3.13, Windows) for a name of [a-z0-9-]: the DOS device names, compared without case.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9" };

    /// <summary>True for 64 lower-case hex digits (a SHA-256 as the store and the wire spell it).</summary>
    public static bool IsSha256(string? text) => text is not null && HexPattern.IsMatch(text);

    public static string Sha256Of(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>packages.identity: a lower-case id that is not a Windows device name, and a numeric major.minor.patch version.</summary>
    public static void RequireIdentity(JsonNode? id, JsonNode? version)
    {
        Need(Text(id) is { } mod && IdPattern.IsMatch(mod) && !Reserved.Contains(mod), "Invalid mod id");
        Need(Text(version) is { } text && VersionPattern.IsMatch(text), "Use a numeric major.minor.patch version");
    }

    /// <summary>The structural parse of a package (packages.parse without op semantics). Throws <see cref="InvalidDataException"/> with the reason.</summary>
    public static ModPackage Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        try { return ParseArchive(data); }
        // JSON values of a form that cannot be read as text (a lone surrogate inside a string): refused like any other malformed package.
        catch (InvalidOperationException error) { throw new InvalidDataException("Invalid package text: " + error.Message, error); }
    }

    private static ModPackage ParseArchive(byte[] data)
    {
        Need(data.Length <= MaxPackage, "Package exceeds the size limit");
        var zip = ZipView.Read(data);
        var members = new Dictionary<string, ZipView.Entry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries) Need(members.TryAdd(entry.Name, entry), "Duplicate package member");
        Need(members.TryGetValue(ManifestName, out var manifestEntry) && manifestEntry.Size <= Limit, "Missing or oversized manifest");
        Need(manifestEntry!.Method is 0 or 8, "Unexpected member compression");
        var head = StrictJson(zip.ReadMember(manifestEntry));
        var sha = Sha256Of(data);
        return head is JsonObject manifest && Text(manifest["format"]) == FormatV2
            ? ParseV2(zip, members, manifest, sha, data.Length)
            : ParseV1(zip, members, head, sha, data.Length);
    }

    /// <summary>
    /// The S1 policy on top of the structural parse (docs/mods/SERVER-MODS-S1.md): an edo-mod/2 package whose every operation is a client-side
    /// <c>texture.replace</c> or <c>loc.replace</c> (server_sets.py <c>VISUAL_OPS</c>) and whose manifest declares effect <c>visual</c>, parts
    /// <c>["client"]</c> and the buildClass the Python registry derives (<c>asset</c> when any operation consumes an image, else <c>table</c>). The
    /// declarations the Python registry derives for these ops are checked too (touches, no saved references, every asset used), so the server and the
    /// launcher give one verdict for a visual package. Anything else is refused with <see cref="VisualOnlyRefusal"/>.
    /// </summary>
    public static ModPackage RequireVisualOnly(ModPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        Visual(package.Format == FormatV2, "an edo-mod/1 package is a gameplay package");
        Visual(package.Effect == "visual" && package.Parts is ["client"], "the manifest must declare effect visual and parts [\"client\"]");
        foreach (var operation in package.Operations)
            Visual(operation.Op is "texture.replace" or "loc.replace", $"{operation.File}#{operation.Index} uses {operation.Op}");
        var buildClass = package.Operations.Any(operation => operation.Op == "texture.replace") ? "asset" : "table";
        Visual(package.BuildClass == buildClass, $"the manifest must declare buildClass {buildClass}");
        var touches = new SortedSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in package.Operations)
        {
            Visual(Text(operation.Body["side"]) == "client", $"{operation.File}#{operation.Index}: {operation.Op} is client-only");
            if (operation.Op == "loc.replace")
            {
                var (language, key) = LocReplace(operation);
                touches.Add("text:" + language + "/" + key);
                // compose.plan's self-conflict rule for this op: two operations may not write one key of one language table.
                Need(written.Add("text/" + language + "/" + key), $"The package conflicts with itself: two operations replace {language} {key}");
                continue;
            }
            var (container, texture, source, stream) = TextureReplace(operation, package.Assets);
            touches.Add("texture:" + texture);
            used.Add(source);
            // compose.plan's self-conflict rule for this op: two operations may not write one texture record (or its stream).
            Need(written.Add(container + "/tex/" + texture) && (stream is null || written.Add(stream + "/texturestream/" + texture + "_lod0")),
                $"The package conflicts with itself: two operations replace {texture}");
        }
        Visual(used.SetEquals(package.Assets), "every asset must be used by an operation, and every used asset must exist");
        Visual(package.Touches.SequenceEqual(touches, StringComparer.Ordinal) && package.SavedReferences.Count == 0,
            $"the manifest must declare touches=[{string.Join(", ", touches)}] and no saved references");
        return package;
    }

    /// <summary>Strict JSON of a package member or a draft: UTF-8 (a UTF-8 BOM is skipped), at most 64 levels, no duplicate field at any depth.</summary>
    public static JsonNode? StrictJson(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) utf8 = utf8[3..];
        var options = new JsonDocumentOptions { MaxDepth = 64 };
        try
        {
            using (var document = JsonDocument.Parse(utf8.ToArray(), options)) Unique(document.RootElement);
            return JsonNode.Parse(utf8, documentOptions: options);
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid JSON: " + error.Message, error); }
        // A lone surrogate escape (\ud800) parses but cannot become a .NET string: a malformed document, not a server fault.
        catch (InvalidOperationException error) { throw new InvalidDataException("Invalid JSON text: " + error.Message, error); }
    }

    private static void Unique(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    Need(seen.Add(property.Name), "Duplicate JSON field");
                    Unique(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Unique(item);
                break;
        }
    }

    // ---------------------------------------------------------------- edo-mod/2 (packages._parse_v2 without the op registry)

    private static ModPackage ParseV2(ZipView zip, Dictionary<string, ZipView.Entry> info, JsonObject doc, string sha, long bytes)
    {
        var recipes = info.Keys.Where(name => name.StartsWith(RecipeDirectory, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var images = info.Keys.Where(name => name.StartsWith(AssetDirectory, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        Need(info.Count == 1 + recipes.Length + images.Length, "Unexpected package members");
        Need(recipes.Length is > 0 and <= MaxRecipes && recipes.All(RecipeName.IsMatch), "Recipes must be 1-8 files named recipes/<lowercase>.json");
        Need(info.Values.All(entry => entry.Method is 0 or 8), "Unexpected member compression");
        Need(recipes.All(name => info[name].Size <= Limit), "Recipe exceeds the size limit");
        CheckAssetSet(images.Select(name => (name, info[name].Size)).ToArray());
        var raw = recipes.Concat(images).ToDictionary(name => name, name => zip.ReadMember(info[name]), StringComparer.Ordinal);
        RequireManifest(doc);
        Need(Equal(doc["builds"], [Build]), "Unsupported build");
        RequireDisplay(doc);
        RequireNoDependencies(doc);
        Need(doc["evidence"] is JsonArray evidence && evidence.All(item => Text(item) is not null), "Invalid evidence list");
        RequireDigests(doc["files"], raw);
        foreach (var name in images)
        {
            try { PngInfo(raw[name]); }
            catch (InvalidDataException error) { throw new InvalidDataException($"{name}: {error.Message}"); }
        }
        var operations = new List<ModOperation>();
        foreach (var file in recipes)
        {
            var list = StrictJson(raw[file]) as JsonArray;
            Need(list is { Count: > 0 }, $"{file} must be a non-empty JSON array");
            for (var index = 0; index < list!.Count; index++)
            {
                Need(list[index] is JsonObject operation && Text(operation["op"]) is not null, "Each operation needs an op");
                operations.Add(new(file, index, Text(list[index]!["op"])!, list[index]!.AsObject()));
            }
        }
        Need(operations.Count <= MaxOperations, "Too many recipe operations");
        // The registry derives these from the ops; without it only their shape is known: what Python could ever accept.
        Need(Text(doc["effect"]) is "visual" or "gameplay" && Text(doc["buildClass"]) is "asset" or "table"
            && SortedUnique(doc["parts"]) is { Count: > 0 } parts && parts.All(part => part is "client" or "server"),
            "Manifest must declare parts, effect and buildClass");
        Need(SortedUnique(doc["touches"]) is not null && SortedUnique(doc["savedReferences"]) is not null, "Manifest must declare touches and savedReferences");
        return Package(doc, images, operations, sha, bytes);
    }

    // ---------------------------------------------------------------- edo-mod/1 (packages._parse_v1 without hull_slots.validate)

    private static ModPackage ParseV1(ZipView zip, Dictionary<string, ZipView.Entry> info, JsonNode? head, string sha, long bytes)
    {
        Need(bytes <= Limit, "Package exceeds the recipe size limit");
        var recipe = info.ContainsKey(TwinRecipe) ? TwinRecipe : HullRecipe;
        Need(info.Count == 2 && info.ContainsKey(recipe), "Unexpected recipe or package members");
        Need(info.Values.All(entry => entry.Size <= Limit && entry.Method is 0 or 8), "Unexpected member size or compression");
        var raw = zip.ReadMember(info[recipe]);
        Need(head is JsonObject, "Unexpected manifest fields");
        var doc = head!.AsObject();
        RequireManifest(doc);
        Need(Text(doc["format"]) == FormatV1 && Equal(doc["builds"], [Build]) && Text(doc["effect"]) == "gameplay" && Text(doc["buildClass"]) == "table"
            && Equal(doc["parts"], ["client", "server"]), "Unsupported package contract");
        RequireDisplay(doc);
        RequireNoDependencies(doc);
        var record = recipe == TwinRecipe ? "hull:corsair_mkii" : "hull:corsair/slots";
        Need(Equal(doc["touches"], [record]) && Equal(doc["savedReferences"], [record]) && doc["evidence"] is JsonArray, "Recipe declarations differ from adapter");
        Need(doc["files"] is JsonObject files && files.Count == 1 && Text(files[recipe]) == Sha256Of(raw), "Recipe digest differs from manifest");
        Need(StrictJson(raw) is JsonArray { Count: > 0 and <= 89 } list && list.All(item => item is JsonObject), "Invalid number of recipe operations");
        var op = recipe == TwinRecipe ? "ship.clone" : "hull.slot.add";
        var operations = StrictJson(raw)!.AsArray().Select((item, index) => new ModOperation(recipe, index, Text(item!["op"]) ?? op, item!.AsObject())).ToArray();
        return Package(doc, [], operations, sha, bytes);
    }

    // ---------------------------------------------------------------- shared manifest rules

    private static void RequireManifest(JsonObject doc)
    {
        Need(doc.Count == Fields.Count && doc.All(pair => Fields.Contains(pair.Key)), "Unexpected manifest fields");
        RequireIdentity(doc["id"], doc["version"]);
    }

    private static void RequireDisplay(JsonObject doc) =>
        Need(Text(doc["author"]) is not null && Text(doc["description"]) is not null && Text(doc["title"]) is { } title && title.Trim().Length > 0, "Invalid display metadata");

    private static void RequireNoDependencies(JsonObject doc) =>
        Need(new[] { "requires", "conflicts", "reservedIds" }.All(key => doc[key] is JsonArray { Count: 0 }), "Unsupported dependencies, conflicts or reserved IDs");

    private static void RequireDigests(JsonNode? files, Dictionary<string, byte[]> raw) =>
        Need(files is JsonObject table && table.Count == raw.Count && raw.All(pair => Text(table[pair.Key]) == Sha256Of(pair.Value)), "Member digests differ from manifest");

    private static ModPackage Package(JsonObject doc, IReadOnlyList<string> assets, IReadOnlyList<ModOperation> operations, string sha, long bytes) => new(
        Text(doc["format"])!, Text(doc["id"])!, Text(doc["version"])!, Text(doc["title"])!, Text(doc["author"])!, Text(doc["description"])!,
        Text(doc["effect"])!, Strings(doc["parts"]), Text(doc["buildClass"])!, Strings(doc["touches"]), Strings(doc["savedReferences"]), assets, operations, sha, bytes);

    /// <summary>assets.check_set: the asset members by name and declared size.</summary>
    private static void CheckAssetSet(IReadOnlyList<(string Name, long Size)> assets)
    {
        Need(assets.Count <= MaxAssets, "Too many assets");
        Need(assets.All(asset => AssetName.IsMatch(asset.Name)), "Asset names must be assets/<lowercase>.png");
        Need(assets.Select(asset => asset.Name.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() == assets.Count, "Duplicate asset name");
        Need(assets.All(asset => asset.Size <= MaxAssetBytes), "Asset exceeds the size limit");
        Need(assets.Sum(asset => asset.Size) <= MaxAssetTotalBytes, "Assets exceed the total size limit");
    }

    /// <summary>assets.png_info: (width, height, bit depth, colour type) of a structurally valid PNG, checked chunk by chunk without decoding pixels.</summary>
    public static (int Width, int Height, int Depth, int Colour) PngInfo(ReadOnlySpan<byte> data)
    {
        Need(data.Length <= MaxAssetBytes, "Asset exceeds the size limit");
        Need(data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), "Asset is not a PNG file");
        int position = 8;
        bool first = true, seenData = false, ended = false;
        (int, int, int, int)? info = null;
        while (position < data.Length)
        {
            Need(position + 12 <= data.Length, "Truncated PNG chunk");
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            var kind = data.Slice(position + 4, 4);
            Need(length <= (uint)(data.Length - position - 12), "PNG chunk runs past the file");
            var body = data.Slice(position + 8, (int)length);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(data[(position + 8 + (int)length)..]);
            Need(Crc32.Compute(data.Slice(position + 4, 4 + (int)length)) == crc, "PNG chunk checksum mismatch");
            Need(kind.ToArray().All(c => c is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'), "Invalid PNG chunk type");
            if (first)
            {
                Need(kind.SequenceEqual("IHDR"u8) && length == 13, "PNG must start with IHDR");
                var width = BinaryPrimitives.ReadUInt32BigEndian(body);
                var height = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                int depth = body[8], colour = body[9], method = body[10], filtering = body[11], interlace = body[12];
                Need(width is > 0 and <= MaxSide && height is > 0 and <= MaxSide, "PNG dimensions exceed 4096 pixels");
                Need((colour, depth) is (0, 1) or (0, 2) or (0, 4) or (0, 8) or (0, 16) or (2, 8) or (2, 16) or (3, 1) or (3, 2) or (3, 4) or (3, 8)
                    or (4, 8) or (4, 16) or (6, 8) or (6, 16), "Unsupported PNG pixel format");
                Need(method == 0 && filtering == 0 && interlace is 0 or 1, "Unsupported PNG compression");
                info = ((int)width, (int)height, depth, colour);
                first = false;
            }
            else if (kind.SequenceEqual("IDAT"u8)) seenData = true;
            else if (kind.SequenceEqual("IEND"u8))
            {
                ended = true;
                position += 12 + (int)length;
                break;
            }
            position += 12 + (int)length;
        }
        Need(info is not null && seenData && ended, "Incomplete PNG file");
        Need(position == data.Length, "Data after the PNG end");
        return info!.Value;
    }

    // ---------------------------------------------------------------- texture.replace (ops/texture_replace.py parse, data rules only)

    private static readonly Regex Blob = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex TextureName = new(@"\A[a-z0-9_][a-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Colour = new(@"\A#([0-9a-f]{6})([0-9a-f]{2})?\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> TextureRequired = new(StringComparer.Ordinal) { "op", "side", "target", "source", "expect" };
    private static readonly HashSet<string> TextureAllowed = new(StringComparer.Ordinal) { "op", "side", "target", "source", "expect", "fit", "alpha", "mipFilter", "background" };
    private static readonly HashSet<string> ExpectFields = new(StringComparer.Ordinal) { "build", "format", "width", "height", "mips", "stock", "stream" };
    private static readonly (string Key, string[] Allowed)[] TextureOptions = [("fit", ["contain", "cover", "stretch"]), ("alpha", ["opaque", "keep"]), ("mipFilter", ["lanczos", "box"])];

    /// <summary>The argument rules of texture.replace that need no game data (TextureReplace.parse): exact fields, names, sizes, options, colours.
    /// Returns (container, texture, source, stream blob or null). A refusal reads as Python's: "&lt;file&gt;#&lt;index&gt; texture.replace: &lt;reason&gt;".</summary>
    private static (string Container, string Texture, string Source, string? Stream) TextureReplace(ModOperation operation, IReadOnlyList<string> assets)
    {
        var doc = operation.Body;
        void Rule(bool condition, string reason) => Need(condition, $"{operation.File}#{operation.Index} texture.replace: {reason}");
        Rule(doc.All(pair => TextureAllowed.Contains(pair.Key)) && TextureRequired.All(doc.ContainsKey),
            "Fields must be [expect, op, side, source, target] plus optional [alpha, background, fit, mipFilter]");
        var target = doc["target"] as JsonObject;
        Rule(target is not null && target.Count == 2 && target.ContainsKey("container") && target.ContainsKey("texture"), "target needs container and texture");
        var container = Text(target!["container"]);
        Rule(container is not null && Blob.IsMatch(container), "target.container must be a 40-character lowercase stored name");
        var texture = Text(target["texture"]);
        Rule(texture is not null && TextureName.IsMatch(texture), "Invalid target.texture");
        var source = Text(doc["source"]);
        Rule(source is not null && AssetName.IsMatch(source), "source must be assets/<name>.png");
        Rule(assets.Contains(source!), $"source {source} is not in the package");
        var expect = doc["expect"] as JsonObject;
        Rule(expect is not null && expect.Count == ExpectFields.Count && expect.All(pair => ExpectFields.Contains(pair.Key)),
            "expect needs exactly [build, format, height, mips, stock, stream, width]");
        Rule(Text(expect!["build"]) == Build, "Unsupported build");
        var format = Text(expect["format"]);
        Rule(format is "DXT1" or "DXT5", "expect.format must be DXT1 or DXT5 (other codecs are not supported)");
        var width = Whole(expect["width"], 1, MaxSide);
        Rule(width is not null, $"expect.width must be an integer 1-{MaxSide}");
        var height = Whole(expect["height"], 1, MaxSide);
        Rule(height is not null, $"expect.height must be an integer 1-{MaxSide}");
        var mips = Whole(expect["mips"], 1, 16);
        Rule(mips is not null, "expect.mips must be an integer 1-16");
        Rule(mips <= 32 - int.LeadingZeroCount(Math.Max(width!.Value, height!.Value)), "expect.mips exceeds the mip chain of the texture size");
        Rule(IsSha256(Text(expect["stock"])), "expect.stock must be a SHA-256");
        string? stream = null;
        if (expect["stream"] is not null)
        {
            var streamDoc = expect["stream"] as JsonObject;
            Rule(streamDoc is not null && streamDoc.Count == 2 && streamDoc.ContainsKey("blob") && streamDoc.ContainsKey("stock"), "expect.stream needs blob and stock");
            stream = Text(streamDoc!["blob"]);
            Rule(stream is not null && Blob.IsMatch(stream) && stream != container, "expect.stream.blob must be another 40-character stored name");
            Rule(IsSha256(Text(streamDoc["stock"])), "expect.stream.stock must be a SHA-256");
        }
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, allowed) in TextureOptions)
        {
            var value = doc.ContainsKey(key) ? Text(doc[key]) : allowed[0];
            Rule(value is not null && allowed.Contains(value), $"{key} must be one of [{string.Join(", ", allowed)}]");
            chosen[key] = value!;
        }
        var colour = doc.ContainsKey("background") ? Text(doc["background"]) : "#00373d";
        var match = colour is null ? null : Colour.Match(colour);
        Rule(match is { Success: true }, "background must be #rrggbb or #rrggbbaa (lowercase)");
        var alpha = match!.Groups[2].Success ? Convert.ToInt32(match.Groups[2].Value, 16) : 255;
        Rule(chosen["alpha"] == "keep" || alpha == 255, "A translucent background needs \"alpha\": \"keep\"");
        Rule(chosen["alpha"] == "opaque" || format == "DXT5", "\"alpha\": \"keep\" needs a DXT5 texture");
        return (container!, texture!, source!, stream);
    }

    // ---------------------------------------------------------------- loc.replace (ops/loc_replace.py parse, data rules only)

    /// <summary>The six language tables of build 334925 (loc_replace.LANGUAGES); the blobs and stock pins stay in the trusted Python op.</summary>
    public static IReadOnlySet<string> LocLanguages { get; } = new HashSet<string>(StringComparer.Ordinal) { "en", "ru", "fr", "de", "es", "pt-br" };
    private static readonly HashSet<string> LocFields = new(StringComparer.Ordinal) { "op", "side", "target", "set", "expect" };
    private const int MaxLocText = 400;

    /// <summary>The argument rules of loc.replace that need no game data (LocReplace.parse): exact fields, a known language, a lowercase key, a
    /// 1-400 character text without control, line break, surrogate or unassigned characters that differs from the stock text. Returns (language, key).
    /// A refusal reads as Python's: "&lt;file&gt;#&lt;index&gt; loc.replace: &lt;reason&gt;".</summary>
    private static (string Language, string Key) LocReplace(ModOperation operation)
    {
        var doc = operation.Body;
        void Rule(bool condition, string reason) => Need(condition, $"{operation.File}#{operation.Index} loc.replace: {reason}");
        Rule(doc.Count == LocFields.Count && doc.All(pair => LocFields.Contains(pair.Key)), "Fields must be exactly [expect, op, set, side, target]");
        var target = doc["target"] as JsonObject;
        Rule(target is not null && target.Count == 2 && target.ContainsKey("language") && target.ContainsKey("key"), "target needs language and key");
        var language = Text(target!["language"]);
        Rule(language is not null && LocLanguages.Contains(language), "target.language must be one of [de, en, es, fr, pt-br, ru]");
        var key = Text(target["key"]);
        Rule(key is not null && TextureName.IsMatch(key), "target.key must be a lowercase localisation key");
        var values = doc["set"] as JsonObject;
        Rule(values is not null && values.Count == 1 && values.ContainsKey("text"), "set needs exactly text");
        var expect = doc["expect"] as JsonObject;
        Rule(expect is not null && expect.Count == 2 && expect.ContainsKey("build") && expect.ContainsKey("text"), "expect needs exactly build and text");
        Rule(Text(expect!["build"]) == Build, "Unsupported build");
        var text = LocText(Text(values!["text"]), "set.text", Rule);
        var expected = LocText(Text(expect["text"]), "expect.text", Rule);
        Rule(text != expected, "set.text equals the stock text");
        return (language!, key!);
    }

    private static string LocText(string? value, string what, Action<bool, string> rule)
    {
        var characters = 0;
        var clean = value is not null;
        for (var index = 0; clean && index < value!.Length; index += 1)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out var length) != System.Buffers.OperationStatus.Done) { clean = false; break; }
            index += length - 1;
            characters++;
            clean = Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
        }
        rule(value is not null && characters is > 0 and <= MaxLocText, $"{what} must be 1-{MaxLocText} characters");
        rule(value == value!.Trim(), $"{what} must not start or end with whitespace");
        rule(clean, $"{what} contains a control, line break, surrogate or unassigned character");
        return value;
    }

    /// <summary>Python's <c>type(value) is int and low &lt;= value &lt;= high</c>: an integral JSON number (not a bool, not 4.0) in range, or null.</summary>
    private static int? Whole(JsonNode? node, int low, int high) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number) && number >= low && number <= high ? number : null;

    // ---------------------------------------------------------------- JSON helpers (Python equality on JSON values)

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool Equal(JsonNode? node, string[] expected) =>
        node is JsonArray list && list.Count == expected.Length && list.Select(Text).SequenceEqual(expected, StringComparer.Ordinal);

    private static IReadOnlyList<string> Strings(JsonNode? node) => node is JsonArray list ? list.Select(item => Text(item) ?? "").ToArray() : [];

    /// <summary>A list of strings in ordinal order without repeats (Python's <c>sorted(set(...))</c>), or null.</summary>
    private static IReadOnlyList<string>? SortedUnique(JsonNode? node)
    {
        if (node is not JsonArray list || list.Any(item => Text(item) is null)) return null;
        var items = list.Select(item => Text(item)!).ToArray();
        for (var index = 1; index < items.Length; index++) if (string.CompareOrdinal(items[index - 1], items[index]) >= 0) return null;
        return items;
    }

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void Visual(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(VisualOnlyRefusal + "; " + detail + ".");
    }

    /// <summary>
    /// A read-only view of a ZIP archive in memory: the end of central directory record, the central directory and each local header, checked against
    /// each other before anything is inflated. Only what a package can be is accepted: one disk, no ZIP64, no encryption, nothing before the first
    /// local header and nothing after the end record but its comment.
    /// </summary>
    internal sealed class ZipView
    {
        internal sealed record Entry(string Name, int Method, ushort Flags, uint Crc, long CompressedSize, long Size, long LocalOffset, long DataOffset);
        private const uint EndSignature = 0x06054b50, CentralSignature = 0x02014b50, LocalSignature = 0x04034b50;
        private const int MaxEntries = 1 + MaxRecipes + MaxAssets;
        private readonly byte[] data;
        internal IReadOnlyList<Entry> Entries { get; }

        private ZipView(byte[] data, IReadOnlyList<Entry> entries) { this.data = data; Entries = entries; }

        internal static ZipView Read(byte[] data)
        {
            var end = -1;
            for (var position = data.Length - 22; position >= 0 && position >= data.Length - 22 - 0xFFFF; position--)
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position)) == EndSignature
                    && position + 22 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position + 20)) == data.Length) { end = position; break; }
            Unreadable(end >= 0, "no end of central directory");
            var record = data.AsSpan(end);
            var disk = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
            var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
            var onDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
            var total = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
            var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
            Unreadable(total != 0xFFFF && directorySize != 0xFFFFFFFF && directoryOffset != 0xFFFFFFFF, "ZIP64 archives are not accepted");
            Unreadable(disk == 0 && directoryDisk == 0 && onDisk == total, "multi-disk archives are not accepted");
            Unreadable((long)directoryOffset + directorySize == end, "the central directory is not where the end record says");
            Need(total <= MaxEntries, "Unexpected package members");
            var entries = new List<Entry>(total);
            var cursor = (int)directoryOffset;
            for (var index = 0; index < total; index++)
            {
                Unreadable(cursor + 46 <= end && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(cursor)) == CentralSignature, "bad central directory entry");
                var header = data.AsSpan(cursor);
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
                int method = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
                var crc = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
                long compressed = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
                long size = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
                int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]), extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]),
                    commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
                var memberDisk = BinaryPrimitives.ReadUInt16LittleEndian(header[34..]);
                long local = BinaryPrimitives.ReadUInt32LittleEndian(header[42..]);
                Unreadable(cursor + 46 + nameLength + extraLength + commentLength <= end, "bad central directory entry");
                Unreadable(compressed != 0xFFFFFFFF && size != 0xFFFFFFFF && local != 0xFFFFFFFF, "ZIP64 members are not accepted");
                Unreadable(memberDisk == 0, "multi-disk archives are not accepted");
                Unreadable((flags & 0x0041) == 0, "encrypted members are not accepted");
                var nameBytes = header.Slice(46, nameLength);
                // Latin-1 keeps every byte distinct; a valid member name is ASCII, so any other byte simply never matches a member pattern.
                var name = Encoding.Latin1.GetString(nameBytes);
                Need(!name.Contains('\\') && !name.Contains('\0'), "Unexpected package members");
                Unreadable(local + 30 <= directoryOffset && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)local)) == LocalSignature, "bad local header");
                var localHeader = data.AsSpan((int)local);
                int localName = BinaryPrimitives.ReadUInt16LittleEndian(localHeader[26..]), localExtra = BinaryPrimitives.ReadUInt16LittleEndian(localHeader[28..]);
                Unreadable(local + 30 + localName <= directoryOffset && localHeader.Slice(30, localName).SequenceEqual(nameBytes), "the member name in the local header differs");
                var dataOffset = local + 30 + localName + localExtra;
                Unreadable(dataOffset + compressed <= directoryOffset, "a member runs into the central directory");
                entries.Add(new(name, method, flags, crc, compressed, size, local, dataOffset));
                cursor += 46 + nameLength + extraLength + commentLength;
            }
            Unreadable(cursor == end, "the central directory size differs");
            // Members must not overlap (a zip-bomb trick that reuses one deflate stream), and the first must start the file.
            var ordered = entries.OrderBy(entry => entry.LocalOffset).ToArray();
            Unreadable(ordered.Length == 0 || ordered[0].LocalOffset == 0, "data before the first member");
            for (var index = 1; index < ordered.Length; index++)
                Unreadable(ordered[index - 1].DataOffset + ordered[index - 1].CompressedSize <= ordered[index].LocalOffset, "overlapping members");
            return new ZipView(data, entries);
        }

        /// <summary>The member's bytes: at most its declared size is ever inflated, the stream must end exactly there and its CRC-32 must match.</summary>
        internal byte[] ReadMember(Entry entry)
        {
            Need(entry.Method is 0 or 8, "Unexpected member compression");
            var output = new byte[entry.Size];
            if (entry.Method == 0)
            {
                Unreadable(entry.CompressedSize == entry.Size, "a stored member's sizes differ");
                data.AsSpan((int)entry.DataOffset, (int)entry.Size).CopyTo(output);
            }
            else
            {
                try
                {
                    using var source = new MemoryStream(data, (int)entry.DataOffset, (int)entry.CompressedSize, writable: false);
                    using var inflate = new DeflateStream(source, CompressionMode.Decompress);
                    var filled = 0;
                    while (filled < output.Length)
                    {
                        var read = inflate.Read(output, filled, output.Length - filled);
                        Unreadable(read > 0, "a member is shorter than declared");
                        filled += read;
                    }
                    Unreadable(inflate.Read(new byte[1], 0, 1) == 0, "a member is longer than declared");
                }
                catch (InvalidDataException error) when (!error.Message.StartsWith("Unreadable package", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Unreadable package: " + error.Message, error);
                }
            }
            Unreadable(Crc32.Compute(output) == entry.Crc, "Bad CRC-32 for file " + entry.Name);
            return output;
        }

        private static void Unreadable(bool condition, string reason)
        {
            if (!condition) throw new InvalidDataException("Unreadable package: " + reason);
        }
    }
}

/// <summary>CRC-32 (IEEE 802.3, as zlib.crc32 and ZIP compute it).</summary>
internal static class Crc32
{
    private static readonly uint[] Table = Build();

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }

    internal static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data) crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
