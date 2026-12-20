using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

// ---- The profile part of a stored save. Every type here refuses unknown members when it is read. ----

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeSavegameGameVersion(
    [property: JsonRequired] string Name, [property: JsonRequired] string Semver, [property: JsonRequired] uint Version, [property: JsonRequired] uint Dev);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeProvingGroundSnapshot(
    [property: JsonRequired] uint EliteRank, [property: JsonRequired] uint Rank, [property: JsonRequired] uint RankXp, [property: JsonRequired] uint TotalXp);

// Two markers that say "this container is known to be empty". Both are stored as an empty object.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeEmptyObject;
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeEmptyArray;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeEmptyMicroresources
{
    public required NativeEmptyObject Inventory { get; init; }   public required NativeEmptyObject Discovered { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeEmptyOnboardingObjectives
{
    public required NativeEmptyObject Objectives { get; init; }  public required NativeEmptyObject ExtraData { get; init; }
}

// The containers the game expects in a savegame even when the commander has nothing in them.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeFullSavegameEmptyCollections
{
    public required NativeEmptyObject Rank { get; init; }                        public required NativeEmptyObject Constants { get; init; }
    public required NativeEmptyObject Pinned { get; init; }                      public required NativeEmptyArray CurrentCrew { get; init; }
    public required NativeEmptyArray Suits { get; init; }                        public required NativeEmptyArray WeaponRack { get; init; }
    public required NativeEmptyArray SystemHyperspacePermits { get; init; }      public required NativeEmptyArray RegionHyperspacePermits { get; init; }
    public required NativeEmptyArray LandingPermits { get; init; }               public required NativeEmptyArray LegacyFines { get; init; }
    public required NativeEmptyArray LegalStates { get; init; }                  public required NativeEmptyArray TaxiBookings { get; init; }
    public required NativeEmptyMicroresources Microresources { get; init; }      public required NativeEmptyObject ShipLocker { get; init; }
    public required NativeEmptyOnboardingObjectives OnboardingObjectives { get; init; }   // the two nested markers count too
}

// What the complete savegame needs beyond ships: identity texts, profile numbers, the current system and its key.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeFullSavegameProfile
{
    public required string Name { get; init; }                                   public required long LoanCeiling { get; init; }
    public required long Debt { get; init; }                                     public required uint StartupState { get; init; }
    public required string Gender { get; init; }                                 public required NativeProvingGroundSnapshot ProvingGround { get; init; }
    public required uint BattleRating { get; init; }                             public required string Avatar { get; init; }
    public required string AvatarXml { get; init; }                              public required int VehicleDistanceTravelled { get; init; }
    public required uint AtrLevel { get; init; }                                 public required int Notoriety { get; init; }
    public required bool MarkedWanted { get; init; }                             public required string CurrentSystemKey { get; init; }
    public required ulong CurrentSystem { get; init; }                           public required NativeSavegameGameVersion GameVersion { get; init; }
    public required NativeFullSavegameEmptyCollections EmptyCollections { get; init; }    // the statement "nothing in these"
}

// Frames the startup document with the game version, the commander's profile and the containers the game's
// savegame reader insists on. The ship part is carried over as text, never re-read as numbers.
public static class NativeFullSavegameDocument
{
    private const int NameLength = 64, GenderLength = 16, AvatarLength = 262_144, VersionTextLength = 200, KeyLength = 20;
    private const ulong PairMask = 0x1FF0;
    private const int PairShift = 51;

    public static string SerializeComplete(NativeSavegameSnapshot snapshot, NativeSavegameCatalogue catalogue, NativeFullSavegameProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Vessels is null) throw new ArgumentException("The complete savegame needs the vessel list.", nameof(snapshot));
        foreach (var vessel in snapshot.Vessels)
            if (vessel?.LastLocation is null) throw new ArgumentException("The complete savegame needs the previous place of every vessel.", nameof(snapshot));
        Inspect(profile);

        using var startup = JsonDocument.Parse(NativeSavegameDocument.Serialize(snapshot, catalogue));
        var output = new ArrayBufferWriter<byte>(8192);
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteStartObject("gameVersion");
            json.WriteString("name", profile.GameVersion.Name);
            json.WriteString("semver", profile.GameVersion.Semver);
            json.WriteNumber("version", profile.GameVersion.Version);
            json.WriteNumber("dev", profile.GameVersion.Dev);
            json.WriteEndObject();
            WriteMenuHangar(json);

            json.WriteStartObject("commander");
            json.WriteNumber("id", snapshot.CommanderNativeId);
            json.WriteString("name", profile.Name);
            foreach (var member in startup.RootElement.GetProperty("commander").EnumerateObject())
            {
                json.WritePropertyName(member.Name);
                json.WriteRawValue(member.Value.GetRawText(), skipInputValidation: true);
            }
            json.WriteNumber("loanCeiling", profile.LoanCeiling);
            json.WriteNumber("debt", profile.Debt);
            Hollow(json, "rank");
            json.WriteNumber("startupState", profile.StartupState);
            json.WriteString("gender", profile.Gender);
            json.WriteStartObject("provingGround");
            json.WriteNumber("eliteRank", profile.ProvingGround.EliteRank);
            json.WriteNumber("rank", profile.ProvingGround.Rank);
            json.WriteNumber("rankXP", profile.ProvingGround.RankXp);
            json.WriteNumber("totalXP", profile.ProvingGround.TotalXp);
            json.WriteEndObject();
            json.WriteNumber("battleRating", profile.BattleRating);
            json.WriteString("avatar", profile.Avatar);
            json.WriteString("avatarXML", profile.AvatarXml);
            json.WriteNumber("vehicleDistanceTravelled", profile.VehicleDistanceTravelled);
            json.WriteNumber("atrLevel", profile.AtrLevel);
            json.WriteNumber("notoriety", profile.Notoriety);
            json.WriteBoolean("markedWanted", profile.MarkedWanted);
            json.WriteString("currentSystemKey", profile.CurrentSystemKey);
            json.WriteNumber("currentSystem", profile.CurrentSystem);
            Bare(json, "currentCrew");
            json.WriteEndObject();

            json.WritePropertyName("vessels");
            json.WriteRawValue(startup.RootElement.GetProperty("vessels").GetRawText(), skipInputValidation: true);

            Hollow(json, "constants");
            Hollow(json, "pinned");
            foreach (var list in EmptyLists) Bare(json, list);
            json.WriteStartObject("microresources");
            Hollow(json, "inventory");
            Hollow(json, "discovered");
            json.WriteEndObject();
            Hollow(json, "shipLocker");
            json.WriteStartObject("onboardingObjectives");
            Hollow(json, "objectives");
            Hollow(json, "extraData");
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static readonly string[] EmptyLists =
        ["suits", "weaponRack", "systemHyperspacePermits", "regionHyperspacePermits", "landingPermits", "legacyFines", "legalStates", "taxiBookings"];

    /// <summary>Main-menu hangar state the official savegame always carries (captured verbatim).</summary>
    public const string MenuHangarState = "State_LocalPlayerOccupied_Default";

    /// <summary>
    /// Writes "menuHangar":{"doIExist":1} and "hangarState", before "commander" as in the official document.
    /// PROVEN: all 25 official GET savegames in the private captures (6 markets, docked and undocked, Jameson Memorial
    /// included) carry exactly these two members with these values. Native reader (savegame parse near 0x25757B1): only
    /// when "menuHangar" is present does it store a menu hangar state (top-level "hangarState", else menuHangar.hangarState);
    /// without the member the state stays unset. THEORY (renderer not traced): the unset state is why the main menu showed
    /// a damaged, evacuating hangar instead of the commander's own station.
    /// </summary>
    private static void WriteMenuHangar(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("menuHangar"); writer.WriteNumber("doIExist", 1); writer.WriteEndObject();
        writer.WriteString("hangarState", MenuHangarState);
    }

    private static void Hollow(Utf8JsonWriter json, string member) { json.WriteStartObject(member); json.WriteEndObject(); }
    private static void Bare(Utf8JsonWriter json, string member) { json.WriteStartArray(member); json.WriteEndArray(); }

    private static ArgumentException Fault(string what) => new("Native profile: " + what + ".");

    // A profile text: present, bounded, free of NUL; emptiness is allowed only where the caller says so.
    private static void Text(string? value, int most, bool mayBeEmpty, string what)
    {
        if (value is null || value.Length > most || value.Contains('\0')) throw Fault(what + " is missing, too long or holds a NUL");
        if (!mayBeEmpty && string.IsNullOrWhiteSpace(value)) throw Fault(what + " is blank");
    }

    private static void Inspect(NativeFullSavegameProfile profile)
    {
        Text(profile.Name, NameLength, false, "the commander name");
        Text(profile.Gender, GenderLength, false, "the gender");
        if (!profile.Gender.Equals("M", StringComparison.OrdinalIgnoreCase) && !profile.Gender.Equals("F", StringComparison.OrdinalIgnoreCase))
            throw Fault("the gender is neither M nor F");
        Text(profile.Avatar, AvatarLength, true, "the avatar");
        Text(profile.AvatarXml, AvatarLength, true, "the avatar document");
        if (profile.GameVersion is null) throw Fault("the game version is missing");
        Text(profile.GameVersion.Name, VersionTextLength, true, "the game version name");
        Text(profile.GameVersion.Semver, VersionTextLength, true, "the game version number text");
        if (profile.ProvingGround is null) throw Fault("the proving ground numbers are missing");

        var text = profile.CurrentSystemKey;
        if (text is null || text.Length is 0 or > KeyLength
            || !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var key)
            || !string.Equals(key.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal))
            throw Fault("the system key is not a canonical unsigned number");
        var system = profile.CurrentSystem;
        if (key == system || ((key >> PairShift) & PairMask) != ((key ^ system) & PairMask))
            throw Fault("the system key does not belong to the current system");

        if (profile.EmptyCollections is not { } empty) throw Fault("the empty containers are missing");
        object?[] markers =
        [
            empty.Rank, empty.Constants, empty.Pinned, empty.CurrentCrew, empty.Suits, empty.WeaponRack, empty.SystemHyperspacePermits,
            empty.RegionHyperspacePermits, empty.LandingPermits, empty.LegacyFines, empty.LegalStates, empty.TaxiBookings, empty.Microresources,
            empty.ShipLocker, empty.OnboardingObjectives, empty.Microresources?.Inventory, empty.Microresources?.Discovered,
            empty.OnboardingObjectives?.Objectives, empty.OnboardingObjectives?.ExtraData
        ];
        if (Array.IndexOf(markers, null) >= 0) throw Fault("an empty container marker is missing");
    }
}
