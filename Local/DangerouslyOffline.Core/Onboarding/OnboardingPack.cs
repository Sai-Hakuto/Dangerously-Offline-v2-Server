using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>A docked start: the station frame (body index of the station in the system, address = body &lt;&lt; 55 | system) and its market.</summary>
public sealed record OnboardingDock(uint FrameBody, ulong MarketId, string? ValidLandingPads);

/// <summary>
/// One allow-listed starting place. Exactly one of <see cref="Dock"/> (docked at a station, zero pose in the station frame, like the
/// captured docked start) or <see cref="Space"/> (normal space, pose in the system frame) is set. <see cref="Evidence"/> is free text
/// naming where the values come from (PROVEN / INFERRED); it is shown to operators, never interpreted.
/// </summary>
public sealed record OnboardingStart(string Id, string DisplayName, string SystemName, ulong SystemAddress, string? StationName,
    OnboardingDock? Dock, NativeLocationVector3? Space, string Evidence)
{
    internal const ulong SystemMask = 0x007F_FFFF_FFFF_FFFFUL;
    public NativeLocationStringValue Location => Dock is { } dock
        ? new(((ulong)dock.FrameBody << 55) | SystemAddress, new(0, 0, 0), new(0, 0, 0), false)
        : new(SystemAddress, Space!.Value, new(0, 0, 0), false);
    public NativeMarketLocation? Market => Dock is { } dock ? new(dock.MarketId, dock.ValidLandingPads) : null;
}

/// <summary>One allow-listed starter hull: <see cref="ShipType"/> is the native shipyard symbol (SideWinder, Eagle, Hauler, Adder...).</summary>
public sealed record OnboardingShip(string Id, string DisplayName, string ShipType, string Evidence);

/// <summary>
/// Server-owned onboarding pack (format <c>edo-onboarding/1</c>): the starts, starter ships and new-commander policy offered to
/// self-registered players. The default pack is embedded (Local/data/onboarding-pack.json); a server may point
/// <c>online.registration.onboardingPack</c> at its own file. Parsing is strict and fails closed: unknown members, duplicate ids,
/// out-of-range values or an empty allow-list reject the whole file. Values are never guessed.
/// </summary>
public sealed class OnboardingPack
{
    public const string Format = "edo-onboarding/1";
    public const long MaximumFileBytes = 256 * 1024;
    public const int MaximumStarts = 16, MaximumShips = 16;
    public const long MaximumStartingCredits = 1_000_000_000;
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);
    private static readonly Regex ShipTypePattern = new("^[A-Za-z][A-Za-z0-9_]{0,39}$", RegexOptions.CultureInvariant);
    private static readonly Lazy<OnboardingPack> embedded = new(ReadEmbedded);

    public int Version { get; }
    /// <summary>Credits on the new commander's account (policy, see docs/ONBOARDING.md).</summary>
    public long StartingCredits { get; }
    /// <summary>Whether the flight and on-foot tutorials are recorded complete (policy, see docs/ONBOARDING.md).</summary>
    public bool TutorialsComplete { get; }
    public IReadOnlyList<OnboardingStart> Starts { get; }
    public IReadOnlyList<OnboardingShip> Ships { get; }
    private OnboardingPack(int version, long credits, bool tutorials, IReadOnlyList<OnboardingStart> starts, IReadOnlyList<OnboardingShip> ships)
    { Version = version; StartingCredits = credits; TutorialsComplete = tutorials; Starts = starts; Ships = ships; }

    /// <summary>The pack shipped with the server (embedded resource).</summary>
    public static OnboardingPack Default => embedded.Value;

    // Internal only. A custom pack cannot opt into the private installer's one-time account policy by copying a start id.
    internal bool IsLocalTestPilot { get; private init; }
    internal string ProbeGender => IsLocalTestPilot ? OnboardingChoice.Female : OnboardingChoice.Male;
    internal static OnboardingPack LocalTestPilot()
    {
        const ulong system = 3_932_277_478_106;
        // NativeStationBodies: Jameson Memorial has a different frame under the fallback system key.
        var frame = NativeSystemKeys.For(system) == NativeSystemKeys.Fallback(system) ? 63u : 69u;
        var start = new OnboardingStart("shinrarta-jameson", "Shinrarta Dezhra (docked, Jameson Memorial)", "Shinrarta Dezhra",
            system, "Jameson Memorial", new(frame, 128_666_762, null), null, "NativeStationBodies, Jameson Memorial station frames.");
        return new OnboardingPack(1, 10_000, true, [start], [Default.Ship("sidewinder")!]) { IsLocalTestPilot = true };
    }

    public OnboardingStart? Start(string? id) => Starts.FirstOrDefault(start => start.Id == id);
    public OnboardingShip? Ship(string? id) => Ships.FirstOrDefault(ship => ship.Id == id);

    public static OnboardingPack Load(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists) throw new InvalidDataException("Onboarding pack file is missing.");
        if (file.Length is 0 or > MaximumFileBytes) throw new InvalidDataException("Onboarding pack file is empty or exceeds its bound.");
        return Parse(File.ReadAllBytes(file.FullName));
    }

    public static OnboardingPack Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > (int)MaximumFileBytes) throw new InvalidDataException("Onboarding pack is empty or exceeds its bound.");
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Onboarding pack root must be an object.");
            Only(root, "onboarding pack", "format", "version", "comment", "startingCredits", "tutorialsComplete", "starts", "ships");
            if (Text(root, "format", 32) != Format) throw new InvalidDataException($"Onboarding pack is not {Format}.");
            var version = Number(root, "version") is var v && v is >= 1 and <= int.MaxValue ? (int)v : throw new InvalidDataException("Onboarding pack version is invalid.");
            if (root.TryGetProperty("comment", out var comment) && comment.ValueKind is not (JsonValueKind.String or JsonValueKind.Array))
                throw new InvalidDataException("Onboarding pack comment must be text.");
            var credits = Number(root, "startingCredits");
            if (credits is < 0 or > MaximumStartingCredits) throw new InvalidDataException("Onboarding pack starting credits are out of range.");
            var tutorials = Flag(root, "tutorialsComplete");
            var starts = Array(root, "starts", MaximumStarts).Select(ParseStart).ToArray();
            var ships = Array(root, "ships", MaximumShips).Select(ParseShip).ToArray();
            if (starts.DistinctBy(start => start.Id).Count() != starts.Length || ships.DistinctBy(ship => ship.Id).Count() != ships.Length)
                throw new InvalidDataException("Onboarding pack ids must be unique.");
            if (ships.DistinctBy(ship => ship.ShipType, StringComparer.OrdinalIgnoreCase).Count() != ships.Length)
                throw new InvalidDataException("Onboarding pack lists a ship type twice.");
            return new(version, credits, tutorials, System.Array.AsReadOnly(starts), System.Array.AsReadOnly(ships));
        }
        catch (JsonException error) { throw new InvalidDataException("Onboarding pack is malformed JSON.", error); }
        catch (FormatException error) { throw new InvalidDataException("Onboarding pack has a malformed number.", error); }
    }

    private static OnboardingStart ParseStart(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Onboarding start must be an object.");
        Only(value, "onboarding start", "id", "displayName", "systemName", "systemAddress", "stationName", "dock", "space", "evidence");
        var id = Id(value);
        var address = Unsigned(value, "systemAddress");
        if (address is 0 or > OnboardingStart.SystemMask) throw new InvalidDataException("Onboarding start system address is invalid: " + id);
        var hasDock = value.TryGetProperty("dock", out var dockValue) && dockValue.ValueKind != JsonValueKind.Null;
        var hasSpace = value.TryGetProperty("space", out var spaceValue) && spaceValue.ValueKind != JsonValueKind.Null;
        if (hasDock == hasSpace) throw new InvalidDataException("Onboarding start needs exactly one of dock or space: " + id);
        OnboardingDock? dock = null; NativeLocationVector3? space = null;
        if (hasDock)
        {
            if (dockValue.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Onboarding dock must be an object: " + id);
            Only(dockValue, "onboarding dock", "frameBody", "marketId", "validLandingPads");
            var body = Unsigned(dockValue, "frameBody");
            var market = Unsigned(dockValue, "marketId");
            if (body is 0 or > 511 || market == 0) throw new InvalidDataException("Onboarding dock frame or market is invalid: " + id);
            string? pads = null;
            if (dockValue.TryGetProperty("validLandingPads", out var padValue) && padValue.ValueKind != JsonValueKind.Null)
            {
                pads = padValue.ValueKind == JsonValueKind.String ? padValue.GetString()! : throw new InvalidDataException("Onboarding landing pads must be text: " + id);
                // The same bounded canonical pad rule as a recorded market location.
                try { if (pads.Length == 0) throw new ArgumentException("empty"); new NativeMarketLocation(market, pads).Validate(); }
                catch (ArgumentException error) { throw new InvalidDataException("Onboarding landing pads are invalid: " + id, error); }
            }
            dock = new((uint)body, market, pads);
        }
        else
        {
            if (spaceValue.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Onboarding space position must be an object: " + id);
            Only(spaceValue, "onboarding space position", "x", "y", "z");
            double Axis(string name) => spaceValue.TryGetProperty(name, out var axis) && axis.ValueKind == JsonValueKind.Number && axis.GetDouble() is var number
                && double.IsFinite(number) && Math.Abs(number) <= 1e13 ? number : throw new InvalidDataException("Onboarding space position is invalid: " + id);
            space = new(Axis("x"), Axis("y"), Axis("z"));
        }
        string? station = value.TryGetProperty("stationName", out var stationValue) && stationValue.ValueKind != JsonValueKind.Null ? Text(value, "stationName", 80) : null;
        if (dock is null && station is not null) throw new InvalidDataException("A space start has no station: " + id);
        return new(id, Text(value, "displayName", 80), Text(value, "systemName", 80), address, station, dock, space, Text(value, "evidence", 1000));
    }

    private static OnboardingShip ParseShip(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Onboarding ship must be an object.");
        Only(value, "onboarding ship", "id", "displayName", "shipType", "evidence");
        var id = Id(value);
        var type = Text(value, "shipType", 40);
        if (!ShipTypePattern.IsMatch(type)) throw new InvalidDataException("Onboarding ship type is invalid: " + id);
        return new(id, Text(value, "displayName", 80), type, Text(value, "evidence", 1000));
    }

    private static void Only(JsonElement value, string what, params string[] names)
    {
        foreach (var property in value.EnumerateObject())
            if (!names.Contains(property.Name, StringComparer.Ordinal)) throw new InvalidDataException($"Unknown {what} member: {property.Name}");
    }
    private static string Id(JsonElement value)
    {
        var id = Text(value, "id", 40);
        return IdPattern.IsMatch(id) ? id : throw new InvalidDataException("Onboarding id is invalid: " + id);
    }
    private static string Text(JsonElement value, string name, int max)
    {
        if (!value.TryGetProperty(name, out var text) || text.ValueKind != JsonValueKind.String) throw new InvalidDataException("Onboarding pack member is missing or not text: " + name);
        var result = text.GetString()!;
        if (string.IsNullOrWhiteSpace(result) || result.Length > max || result.Any(char.IsControl) || result != result.Trim())
            throw new InvalidDataException("Onboarding pack text is empty, too long or untrimmed: " + name);
        return result;
    }
    private static long Number(JsonElement value, string name)
        => value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var result)
            ? result : throw new InvalidDataException("Onboarding pack member is missing or not an integer: " + name);
    private static ulong Unsigned(JsonElement value, string name)
        => value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetUInt64(out var result)
            ? result : throw new InvalidDataException("Onboarding pack member is missing or not an unsigned integer: " + name);
    private static bool Flag(JsonElement value, string name)
        => value.TryGetProperty(name, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean() : throw new InvalidDataException("Onboarding pack member is missing or not a boolean: " + name);
    private static IEnumerable<JsonElement> Array(JsonElement value, string name, int max)
    {
        if (!value.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 || list.GetArrayLength() > max)
            throw new InvalidDataException($"Onboarding pack {name} must be a non-empty list of at most {max}.");
        return list.EnumerateArray().ToArray();
    }
    private static OnboardingPack ReadEmbedded()
    {
        var assembly = typeof(OnboardingPack).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith(".onboarding-pack.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var bytes = new MemoryStream(); stream.CopyTo(bytes);
        return Parse(bytes.ToArray());
    }
}
