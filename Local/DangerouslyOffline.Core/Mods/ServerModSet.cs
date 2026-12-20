using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core.Mods;

/// <summary>A refused mods operation (docs/mods/SERVER-MODS-S1.md): the HTTP status, a machine code and an English sentence, with its Russian version.</summary>
public sealed class ServerModsException(int status, string code, string message, string? russian = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Russian { get; } = russian;
    /// <summary>Upload offset refusals: the bytes the server holds, so the launcher resumes from there.</summary>
    public long? Received { get; init; }

    /// <summary>This refusal in the requested language (<see cref="Settings.AdminLanguage"/>): same status, code and offset, the Russian sentence only for Russian.</summary>
    public ServerModsException In(string? language) =>
        Settings.AdminLanguage.IsRussian(language) && Russian is { } text && text != Message ? new(Status, Code, text, text) { Received = Received } : this;
}

/// <summary>One package row of a set manifest: what the server's own parse of the stored package says.</summary>
public sealed record ServerModSetPackage(string Id, string Version, string Sha256, long Bytes, string Title, string Author, string Effect, IReadOnlyList<string> Parts);

/// <summary>One client output row of a draft and of the manifest built from it.</summary>
public sealed record ServerModSetOutput(string RelPath, string Sha256, long Size, string Integrity);

/// <summary>An uploaded draft (<c>edo-server-modset-draft/1</c>) that passed <see cref="ServerModSet.ParseDraft"/>.</summary>
public sealed record ServerModSetDraft(IReadOnlyList<string> Packages, string BuilderVersion, string ManagerContract, bool Lab, JsonObject? BuildEnvironment,
    IReadOnlyList<ServerModSetOutput> ClientOutputs);

/// <summary>
/// The set documents of S1 (docs/mods/SERVER-MODS-S1.md sections 2-4): the <c>gameplaySetId</c> of packages.set_id, the manifest
/// <c>edo-server-modset/1</c> the server writes at stage time (its bytes as written are what is served and hashed; it is never re-serialised) and the
/// draft the admin launcher uploads.
/// </summary>
public static class ServerModSet
{
    public const string ManifestFormat = "edo-server-modset/1", DraftFormat = "edo-server-modset-draft/1", ManagerContract = "edomod/3";
    public const int MaxPackages = 32, MaxOutputs = 512, MaxText = 512, MaxEnvironmentMembers = 16;
    public const long MaxSetBytes = 256L * 1024 * 1024;
    public const int MaxDraftBytes = 1024 * 1024;
    /// <summary>packages.set_id([]): the gameplay set of a server without mods.</summary>
    public const string EmptySetId = "4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945";
    private static readonly Regex RelPath = new(@"\AProducts/elite-dangerous-odyssey-64/Win64/0([0-9a-f])/\1[0-9a-f]{39}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> DraftFields = new(StringComparer.Ordinal) { "format", "packages", "builderVersion", "managerContract", "lab", "buildEnvironment", "clientOutputs" };
    private static readonly HashSet<string> OutputFields = new(StringComparer.Ordinal) { "relPath", "sha256", "size", "integrity" };

    /// <summary>packages.set_id: SHA-256 of <c>[{"id":…,"packageSha256":…,"version":…},…]</c> sorted by (id, version), no spaces. Ids, versions and hashes
    /// are [a-z0-9.-] by the package rules, so no character needs escaping and the text equals Python's <c>json.dumps(sort_keys=True, separators=(",",":"))</c>.</summary>
    public static string GameplaySetId(IEnumerable<(string Id, string Version, string Sha256)> packages)
    {
        var text = new StringBuilder("[");
        var first = true;
        foreach (var (id, version, sha) in packages.OrderBy(row => row.Id, StringComparer.Ordinal).ThenBy(row => row.Version, StringComparer.Ordinal))
        {
            if (!first) text.Append(',');
            first = false;
            if (!new[] { id, version, sha }.All(value => value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
                throw new InvalidDataException("A package id, version or hash is outside the package rules.");
            text.Append("{\"id\":\"").Append(id).Append("\",\"packageSha256\":\"").Append(sha).Append("\",\"version\":\"").Append(version).Append("\"}");
        }
        return ModPackageFormat.Sha256Of(Encoding.UTF8.GetBytes(text.Append(']').ToString()));
    }

    /// <summary>The manifest bytes of revision 0: nothing was ever applied. A constant, so its hash is the same after every restart.</summary>
    public static byte[] Stock { get; } = Manifest(0, DateTimeOffset.UnixEpoch, ManagerContract, "phase0-linker/1", false, null, [], []);

    /// <summary>The manifest of a staged set, compact, in the order of the contract's example, ASCII only (non-ASCII text is \u-escaped).</summary>
    public static byte[] Manifest(int revision, DateTimeOffset created, string managerContract, string builderVersion, bool lab, JsonObject? buildEnvironment,
        IReadOnlyList<ServerModSetPackage> packages, IReadOnlyList<ServerModSetOutput> outputs)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("format", ManifestFormat);
            writer.WriteNumber("revision", revision);
            writer.WriteString("createdUtc", Utc(created));
            writer.WriteNumber("nativeBuild", 334925);
            writer.WriteString("managerContract", managerContract);
            writer.WriteString("builderVersion", builderVersion);
            writer.WriteString("gameplaySetId", GameplaySetId(packages.Select(row => (row.Id, row.Version, row.Sha256))));
            writer.WriteBoolean("lab", lab);
            writer.WritePropertyName("buildEnvironment");
            if (buildEnvironment is null) writer.WriteNullValue();
            else
            {
                writer.WriteStartObject();
                foreach (var (name, value) in buildEnvironment) writer.WriteString(name, value!.GetValue<string>());
                writer.WriteEndObject();
            }
            writer.WriteStartArray("packages");
            foreach (var row in packages)
            {
                writer.WriteStartObject();
                writer.WriteString("id", row.Id);
                writer.WriteString("version", row.Version);
                writer.WriteString("sha256", row.Sha256);
                writer.WriteNumber("bytes", row.Bytes);
                writer.WriteString("title", row.Title);
                writer.WriteString("author", row.Author);
                writer.WriteString("effect", row.Effect);
                writer.WriteStartArray("parts");
                foreach (var part in row.Parts) writer.WriteStringValue(part);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartObject("clientInputs");
            writer.WriteEndObject();
            writer.WriteStartArray("clientOutputs");
            foreach (var row in outputs)
            {
                writer.WriteStartObject();
                writer.WriteString("relPath", row.RelPath);
                writer.WriteString("sha256", row.Sha256);
                writer.WriteNumber("size", row.Size);
                writer.WriteString("integrity", row.Integrity);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteNull("serverBundle");
            writer.WriteStartArray("savedReferences");
            writer.WriteEndArray();
            writer.WriteStartArray("itemIds");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    public static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The draft's own rules (contract section 4) that need no store: exact fields, counts, patterns, text lengths and the lab and empty-set rules.</summary>
    public static ServerModSetDraft ParseDraft(ReadOnlySpan<byte> bytes)
    {
        Draft(bytes.Length <= MaxDraftBytes, "The draft is larger than 1 MiB.", "Черновик больше 1 МиБ.");
        JsonNode? node;
        try { node = ModPackageFormat.StrictJson(bytes); }
        catch (InvalidDataException error) { throw new ServerModsException(400, "invalid_draft", "The draft is not valid JSON: " + error.Message, "Черновик не является корректным JSON: " + error.Message); }
        Draft(node is JsonObject root && root.Count == DraftFields.Count && root.All(pair => DraftFields.Contains(pair.Key)), "The draft has unexpected fields.", "В черновике лишние или недостающие поля.");
        var draft = node!.AsObject();
        Draft(Text(draft["format"]) == DraftFormat, "The draft format is not " + DraftFormat + ".", "Формат черновика не " + DraftFormat + ".");
        Draft(draft["packages"] is JsonArray list && list.Count <= MaxPackages && list.All(item => ModPackageFormat.IsSha256(Text(item))),
            "packages must be at most 32 SHA-256 values.", "packages: не больше 32 значений SHA-256.");
        var packages = draft["packages"]!.AsArray().Select(item => Text(item)!).ToArray();
        Draft(packages.Distinct(StringComparer.Ordinal).Count() == packages.Length, "A package is listed twice.", "Пакет указан дважды.");
        var builder = Text(draft["builderVersion"]);
        var contract = Text(draft["managerContract"]);
        Draft(builder is { Length: > 0 and <= MaxText } && contract is { Length: > 0 and <= MaxText }, "builderVersion and managerContract must be text of 1-512 characters.",
            "builderVersion и managerContract должны быть текстом из 1-512 символов.");
        Draft(draft["lab"] is JsonValue lab && lab.GetValueKind() is JsonValueKind.True or JsonValueKind.False, "lab must be true or false.", "lab должен быть true или false.");
        var environment = draft["buildEnvironment"];
        Draft(environment is null || environment is JsonObject table && table.Count <= MaxEnvironmentMembers
            && table.All(pair => pair.Key.Length is > 0 and <= 64 && Text(pair.Value) is { Length: <= MaxText }),
            "buildEnvironment must be null or at most 16 text members.", "buildEnvironment должен быть null или не больше 16 текстовых полей.");
        Draft(draft["clientOutputs"] is JsonArray rows && rows.Count <= MaxOutputs, "clientOutputs must be a list of at most 512 rows.", "clientOutputs: список не больше 512 строк.");
        var outputs = new List<ServerModSetOutput>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in draft["clientOutputs"]!.AsArray())
        {
            Draft(row is JsonObject output && output.Count == OutputFields.Count && output.All(pair => OutputFields.Contains(pair.Key)), "A client output has unexpected fields.",
                "В строке clientOutputs лишние или недостающие поля.");
            var path = Text(row!["relPath"]);
            Draft(path is not null && RelPath.IsMatch(path), "A client output path is not a game container path.", "Путь в clientOutputs не является путём контейнера игры.");
            Draft(paths.Add(path!), "A client output path is listed twice.", "Путь в clientOutputs указан дважды.");
            Draft(ModPackageFormat.IsSha256(Text(row["sha256"])), "A client output hash is not a SHA-256.", "Хэш в clientOutputs не SHA-256.");
            Draft(row["size"] is JsonValue size && size.GetValueKind() == JsonValueKind.Number && size.TryGetValue<long>(out var length) && length >= 0,
                "A client output size is not a whole number of bytes.", "Размер в clientOutputs не целое число байт.");
            var integrity = Text(row["integrity"]);
            Draft(integrity is "owner-tested" or "lab-unverified", "integrity must be owner-tested or lab-unverified.", "integrity должен быть owner-tested или lab-unverified.");
            outputs.Add(new(path!, Text(row["sha256"])!, row["size"]!.GetValue<long>(), integrity!));
        }
        var isLab = draft["lab"]!.GetValue<bool>();
        Draft(isLab == outputs.Any(row => row.Integrity == "lab-unverified"), "lab must be true exactly when a client output is lab-unverified.",
            "lab должен быть true ровно тогда, когда есть строка lab-unverified.");
        Draft(outputs.Count == 0 == (packages.Length == 0), "Client outputs must be empty exactly when the set has no packages.",
            "clientOutputs должны быть пустыми ровно тогда, когда в наборе нет пакетов.");
        return new(packages, builder!, contract!, isLab, environment?.AsObject(), outputs);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static void Draft(bool condition, string english, string russian)
    {
        if (!condition) throw new ServerModsException(400, "invalid_draft", english, russian);
    }
}
