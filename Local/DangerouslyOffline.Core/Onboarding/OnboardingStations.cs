using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The server-data check of a docked start, applied while registration is on (docs/ONBOARDING.md, "Station check"). A docked start is offered
/// only when the server's galaxy data knows its market in its system as a dockable orbital station that is not a fleet carrier, with the pack's
/// station name, and when its frame body is not a star or planet index of that system. The frame body itself cannot be derived from the
/// galaxy packs: the docked frame is the station's own body index (recorded by the client: journal Location/SupercruiseExit with BodyType
/// Station, GalaxyStore.StationFrameBody since GAL-27), and the packs know only the parent body (SystemBodySites.StationBody). EVIDENCE: Gohar
/// Hub, Soyota is captured docked in frame 58, parent 21 (Soyota 2); Garay Terminal, Deciat is recorded by the client as body 60, parent 15.
/// This check opens the packs without the discoveries files, so it guards against a wrong or stale pack entry; it does not prove the frame.
/// </summary>
public static class OnboardingStations
{
    /// <summary>Journal StationType values of orbital stations (used only when a record does not say Surface true/false).</summary>
    private static readonly string[] OrbitalTypes = ["Coriolis", "Orbis", "Ocellus", "Bernal", "Outpost", "AsteroidBase", "Dodec", "MegaShip"];

    /// <summary>Null when the start passes; otherwise the reason it is not offered. A space start always passes.</summary>
    internal static string? Check(OnboardingStart start, IReadOnlyList<GalaxyStation> stations, IReadOnlyList<GalaxyBody> bodies)
    {
        if (start.Dock is not { } dock) return null;
        var station = stations.FirstOrDefault(value => value.MarketId == dock.MarketId);
        if (station is null) return "The server's galaxy data does not list this station's market in this system.";
        if (station.Carrier) return "The station is a fleet carrier.";
        if (station.Surface == true || station.Surface is null && !OrbitalTypes.Contains(station.StationType ?? "", StringComparer.OrdinalIgnoreCase))
            return "The station is not known as an orbital station.";
        if (station.StationServices is not { } services || !services.Contains("Dock", StringComparer.OrdinalIgnoreCase)
            || !services.Contains("Market", StringComparer.OrdinalIgnoreCase))
            return "The station has no docking or market service in the server's galaxy data.";
        if (start.StationName is { } name && !string.Equals(station.StationName?.Trim(), name, StringComparison.OrdinalIgnoreCase))
            return "The station name does not match the server's galaxy data.";
        if (bodies.Any(body => body.BodyId == dock.FrameBody && !string.Equals(body.BodyType, "Station", StringComparison.OrdinalIgnoreCase)))
            return "The frame body is a star or planet of the system, not the station's own body index.";
        return null;
    }

    /// <summary>
    /// The check over the workspace's galaxy packs: env <see cref="GalaxyStore.Variable"/> names the pack directory, else
    /// {workspace}/native-resources/galaxy (the game host's rule). Opened read-only, without the discoveries files. Missing or unreadable
    /// data fails the docked starts (fail closed), with the reason.
    /// </summary>
    public static Func<OnboardingStart, string?> FromWorkspace(string workspaceDirectory)
    {
        var setting = Environment.GetEnvironmentVariable(GalaxyStore.Variable);
        if (setting?.Trim().ToLowerInvariant() is "off" or "0" or "false")
            return start => start.Dock is null ? null : "The server's galaxy store is switched off, so the station cannot be checked.";
        var root = setting is { Length: > 0 } ? setting.Trim() : Path.Combine(Path.GetFullPath(workspaceDirectory), "native-resources", GalaxyStore.DirectoryName);
        var store = new GalaxyStore(root, null);
        return start =>
        {
            if (start.Dock is null) return null;
            try
            {
                var stations = store.GetStations(start.SystemAddress);
                if (stations.Count == 0) return "The server's galaxy data has no stations for this system.";
                return Check(start, stations, store.GetDumpBodies(start.SystemAddress));
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            { return "The server's galaxy data could not be read: " + error.Message; }
        };
    }
}
