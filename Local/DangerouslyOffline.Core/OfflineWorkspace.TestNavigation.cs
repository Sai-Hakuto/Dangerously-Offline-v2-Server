using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

// Private installer's pilot only. The caller authenticates, checks the pilot and lease, and commits the complete edit once.
partial class OfflineWorkspace
{
    private static readonly Lazy<OnboardingStart[]> pilotStarts = new(() => [.. OnboardingPack.LocalTestPilot().Starts, .. OnboardingPack.Default.Starts]);
    private static OnboardingStart[] PilotStarts => pilotStarts.Value;
    private Dictionary<ulong, string>? pilotNames;
    private NativeReferenceLibrary? pilotReferences;

    private static string NavigationId(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    private static ulong NavigationId(JsonNode? node, ulong maximum)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && text is { Length: > 0 and <= 20 }
            && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id > 0 && id <= maximum && NavigationId(id) == text) return id;
        throw new InvalidDataException("Expected a positive decimal ID within the native range.");
    }

    private IReadOnlyDictionary<uint, ulong[]> PilotPermits(AccountState account, NativeUniverseResources? fallback)
    {
        var library = LazyInitializer.EnsureInitialized(ref pilotReferences, () => new NativeReferenceLibrary(DirectoryPath, optional: true));
        var source = library.Read("/2.0/elite/resources/permits") is { Status: 200 } staged
            ? staged.Payload : account.NativeProfile.PermitDefinitions?.GetRawText();
        var permits = source is null && fallback is not null
            ? fallback.Permits.ToDictionary(permit => permit.Id, permit => permit.Systems.ToArray())
            : NativePermitShop.CatalogueSystems(source);
        // The one unconditional grant of LocalTestPilot also exists in a minimal workspace without a permit reference.
        return permits.Count > 0 ? permits : new Dictionary<uint, ulong[]> { [52] = [PilotStarts[0].SystemAddress] };
    }

    private bool Boardable(NativeCommanderSave save, NativeShipSnapshot vessel) =>
        vessel is { Alive: true, ParentShipId: null } && vessel.MarketLocation is not { Departing: true }
        && !save.Impounds.ContainsKey(vessel.Id)
        && (!save.ShipTransits.TryGetValue(vessel.Id, out var transit) || transit.Arrival <= clock.GetUtcNow().ToUnixTimeSeconds())
        && !NativeLaunchbay.Entries(save, vessel.Id).Any(entry => entry.Deployed || entry.PlayerControlled);

    internal JsonObject TestNavigation(AccountState account, NativeUniverseResources? fallback = null)
    {
        var save = account.NativeSave ?? throw new InvalidDataException("A native pilot is required.");
        var galaxy = GalaxyStore.FromEnvironment(DirectoryPath);
        var system = save.Profile.CurrentSystem;
        var current = NativeStationModel.CurrentShip(save);
        var dock = current.MarketLocation is { Departing: false } market ? market : null;
        var here = galaxy?.GetSystem(system);
        var ships = new JsonArray();
        foreach (var vessel in save.Snapshot.Vessels.Where(v => v.Id == current.Id || Boardable(save, v)))
        {
            var type = ShipType(vessel.Name);
            var label = FirstText(save.ShipLabels.GetValueOrDefault(vessel.Id)?.Name);
            ships.Add(new JsonObject { ["id"] = NavigationId(vessel.Id), ["name"] = label is null || label == type ? type : $"{label} ({type})" });
        }
        var catalogue = PilotPermits(account, fallback);
        var permitNames = PermitSystemNames(catalogue);
        var permitted = catalogue.Where(pair => !NativePermitShop.IsRegion(pair.Key) && NativePermitShop.Owns(account, pair.Key))
            .SelectMany(pair => pair.Value).Where(id => id is > 0 and <= SystemAddressBits).ToHashSet();
        var systems = new JsonArray();
        var explored = account.NativeExploration.Systems.Where(NativeColonisationServices.Surveyed).Select(row => row.SystemAddress);
        foreach (var id in explored.Concat(permitted).Distinct())
        {
            // Never read thousands of body shards under the account transaction.
            var name = id == system ? here?.Name : galaxy?.ReportedSystem(id).Name;
            name = FirstText(name, PilotStarts.FirstOrDefault(s => s.SystemAddress == id)?.SystemName);
            if (name is null && galaxy is not null) name = PilotNames(galaxy).GetValueOrDefault(id);
            name ??= permitNames.GetValueOrDefault(id);
            systems.Add(new JsonObject { ["id"] = NavigationId(id), ["name"] = name ?? NavigationId(id), ["permit"] = permitted.Contains(id) });
        }
        var start = PilotStarts.FirstOrDefault(s => s.SystemAddress == system);
        return new JsonObject
        {
            ["shipId"] = NavigationId(current.Id), ["ships"] = ships, ["systems"] = systems,
            ["systemId"] = NavigationId(system), ["systemName"] = FirstText(save.SystemMetadata?.Name, here?.Name, start?.SystemName) ?? NavigationId(system),
            ["docked"] = dock is not null, ["stationId"] = dock is null ? "" : NavigationId(dock.MarketId),
            ["stationName"] = dock is null ? "" : FirstText(here?.Stations.FirstOrDefault(s => s.MarketId == dock.MarketId)?.StationName,
                start?.Dock?.MarketId == dock.MarketId ? start.StationName : null) ?? NavigationId(dock.MarketId)
        };
    }

    private Dictionary<ulong, string> PilotNames(GalaxyStore galaxy) => LazyInitializer.EnsureInitialized(ref pilotNames, () =>
    {
        var names = PilotStarts.ToDictionary(s => s.SystemAddress, s => s.SystemName);
        if (galaxy.Root is null) return names;
        var index = Path.Combine(galaxy.Root, "body-pack", "systems-index.json.gz");
        if (File.Exists(index)) _ = NpcCarrierRouteBuilder.FromBodyIndex(index, names, new HashSet<ulong>());
        return names;
    });

    /// <summary>
    /// Single-system permits (not regions) whose system the galaxy store may not know at all: a permit-only system such as Polaris has no body,
    /// station or journal line (MENU-SMOKE-337764: the search found only Polaris Australis). The permit's own name (NativePermitShop, EVIDENCE the
    /// official resources/permits and the client's permit_*_name texts) is the system's name there. A name any galaxy layer reports wins.
    /// </summary>
    private static Dictionary<ulong, string> PermitSystemNames(IReadOnlyDictionary<uint, ulong[]>? permits)
    {
        var names = new Dictionary<ulong, string>();
        foreach (var (id, systems) in permits ?? new Dictionary<uint, ulong[]>())
            if (!NativePermitShop.IsRegion(id) && systems is [var system] && system is > 0 and <= SystemAddressBits
                && FirstText(NativePermitShop.FindOffer(id)?.Name, NativePermitShop.FindClosed(id)?.Name) is { } name)
                names.TryAdd(system, name);
        return names;
    }

    /// <param name="permits">The pilot's permit catalogue (<see cref="PilotPermits"/>); its permit-only systems become findable by name.</param>
    internal JsonArray TestDestinations(string query, IReadOnlyDictionary<uint, ulong[]>? permits = null)
    {
        if (query.Length > 96 || query.Any(char.IsControl)) throw new InvalidDataException("Invalid system search.");
        query = query.Trim();
        var galaxy = GalaxyStore.FromEnvironment(DirectoryPath) ?? throw new InvalidDataException("The local galaxy store is disabled.");
        var permitNames = PermitSystemNames(permits);
        IEnumerable<ulong> ids;
        if (query.Length == 0) ids = PilotStarts.Select(start => start.SystemAddress);
        else if (ulong.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is > 0 and <= SystemAddressBits)
            ids = [number];
        else
        {
            var known = PilotNames(galaxy);
            var names = known.Concat(permitNames.Where(row => !known.ContainsKey(row.Key))
                .Select(row => KeyValuePair.Create(row.Key, galaxy.ReportedSystem(row.Key).Name ?? row.Value)));
            ids = names.Where(row => row.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.Value.Equals(query, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(row => row.Value.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(row => row.Value, StringComparer.OrdinalIgnoreCase).Select(row => row.Key).Take(12).ToArray();
        }
        var results = new JsonArray();
        foreach (var id in ids)
        {
            if (galaxy.GetSystem(id) is not { Name.Length: > 0 } system)
            {
                // Only its permit can be granted here (unlock); the in-game galaxy map plots the route itself once the permit is held.
                if (permitNames.TryGetValue(id, out var permitName))
                    results.Add(new JsonObject { ["id"] = NavigationId(id), ["name"] = permitName, ["stations"] = new JsonArray(), ["spaceAvailable"] = false });
                continue;
            }
            var stations = new JsonArray();
            foreach (var start in PilotDocks(galaxy, system))
                stations.Add(new JsonObject { ["id"] = NavigationId(start.Dock!.MarketId), ["name"] = start.StationName });
            results.Add(new JsonObject { ["id"] = NavigationId(id), ["name"] = system.Name, ["stations"] = stations,
                ["spaceAvailable"] = PilotSpace(galaxy, system) is not null });
        }
        return results;
    }

    // A station's parent body (the ordinary pack placement) is NOT a docked frame. Use a client observation for
    // the served generation, else the captured onboarding position. Check the actual station and frame again on apply.
    private static IEnumerable<OnboardingStart> PilotDocks(GalaxyStore galaxy, GalaxySystem system, string? hull = null)
    {
        foreach (var station in system.Stations)
        {
            if (station.MarketId == 0 || station.Secret == true || station.IsConstructionDepot == true || NativeColonies.IsColonyMarket(station.MarketId)
                || NativeStationStateSafety.IsDark(station.StationState ?? "") || FirstText(station.StationName) is not { } name) continue;
            var known = PilotStarts.FirstOrDefault(s => s.SystemAddress == system.Address && s.Dock?.MarketId == station.MarketId);
            // Deciat and Diso were recorded with official keys. Gohar Hub's recorded docking failed in a native trial.
            var captured = known?.Id switch
            {
                "shinrarta-jameson" => known.Dock,
                "deciat-garay" or "diso-shifnalport" when NativeSystemKeys.HasOfficial(system.Address) => known.Dock,
                _ => null
            };
            var body = galaxy.StationFrameBody(system.Address, station.MarketId) ?? captured?.FrameBody;
            if (body is not (> 0 and <= 511)) continue;
            if (hull is not null && station.LandingPads is { } pads
                && !NavigatorPadRule.Decide(hull, NavigatorProtocol.KindStation, new(pads.Small, pads.Medium, pads.Large)).Land) continue;
            if (station.LandingPads is null && (known is null || hull is not null && NavigatorPadRule.ShipSize(hull) != 'S')) continue;
            var start = new OnboardingStart("pilot", name, system.Name, system.Address, known?.StationName ?? name,
                new(body.Value, station.MarketId, captured?.ValidLandingPads), null, "Orbital station frame");
            if (OnboardingStations.Check(start, [station], system.Bodies) is null) yield return start;
        }
    }

    private static NativeLocationStringValue? PilotSpace(GalaxyStore galaxy, GalaxySystem system)
    {
        // The host's star-relative placement rule handles close binaries and avoids the other known stars' clearance bands.
        // A station consumes the market ID as its deterministic seed. Here the seed is the destination system itself.
        var star = galaxy.Map(system.Address).ClientArrivalStar();
        var facts = UnkeyedStations.FactsOf(system.Address, galaxy.GetDumpBodies(system.Address), star, settled: true);
        if (facts.Anchor is not { Known: true, Radius: > 0, Body: <= 511 }) return null;
        var distance = UnkeyedStations.Orbit(system.Address, facts, null);
        return new(system.Address | ((ulong)facts.Anchor.Body << 55), new(distance, 0, 0), default, false);
    }

    private static NativeCommanderSave PilotMove(NativeCommanderSave save, NativeShipSnapshot ship, JsonObject? location, GalaxyStore? galaxy)
    {
        var frame = ship.Location;
        var market = ship.MarketLocation;
        var system = frame.Address & SystemAddressBits;
        if (location is not null)
        {
            if (location.Any(p => p.Key is not ("systemId" or "stationId" or "docked"))
                || location["docked"] is not JsonValue flag || !flag.TryGetValue<bool>(out var docked))
                throw new InvalidDataException("Expected a system and a docking choice.");
            system = NavigationId(location["systemId"], SystemAddressBits);
            if (galaxy?.GetSystem(system) is not { Name.Length: > 0 } known || !NativeStationBodies.ServedTree(save, system))
                throw new InvalidDataException("The destination is unknown or its system generation does not match.");
            if (docked)
            {
                var id = NavigationId(location["stationId"], ulong.MaxValue - 1);
                var start = PilotDocks(galaxy, known, ship.Name).FirstOrDefault(s => s.Dock?.MarketId == id)
                    ?? throw new InvalidDataException("No verified orbital berth for this ship at the requested station.");
                frame = start.Location;
                market = start.Market;
            }
            else
            {
                if (location.ContainsKey("stationId") && !JsonNode.DeepEquals(location["stationId"], JsonValue.Create("")))
                    throw new InvalidDataException("An open-space start cannot name a station.");
                frame = PilotSpace(galaxy, known) ?? throw new InvalidDataException("The arrival star has no usable position.");
                market = null;
            }
            ship = ship with { Location = frame, MarketLocation = market, LastLocation = ship.Location, LastMarketLocation = ship.MarketLocation };
        }
        var changedSystem = save.Profile.CurrentSystem != system;
        if (system == 0) throw new InvalidDataException("The parked ship has no system address.");
        if (changedSystem && save.SystemMetadata is not null)
            throw new InvalidDataException("Cannot leave a system with private authored metadata.");
        var upload = save.UploadState;
        if (upload is not null)
        {
            var extras = upload.VesselExtras.ToDictionary();
            if (location is not null && extras.TryGetValue(ship.Id, out var held) && held.TryGetProperty("landed", out _))
            {
                var copy = JsonNode.Parse(held.GetRawText())!.AsObject();
                copy.Remove("landed");
                extras[ship.Id] = JsonSerializer.SerializeToElement(copy, CoreJsonContext.Default.JsonObject);
            }
            upload = upload with { NearPlanet = false, VesselExtras = extras };
        }
        return save with
        {
            Profile = changedSystem ? save.Profile with { CurrentSystem = system, CurrentSystemKey = NativeSystemKeys.Text(system) } : save.Profile,
            Snapshot = save.Snapshot with { CurrentVesselId = ship.Id, ParentVesselId = ship.Id, Location = frame,
                Vessels = save.Snapshot.Vessels.Select(v => v.Id == ship.Id ? ship : v).ToArray() },
            UploadState = upload
        };
    }

    internal void ApplyTestNavigation(AccountState account, JsonObject patch, NativeUniverseResources? fallback = null)
    {
        if (patch.Count == 0 || patch.Any(p => p.Key is not ("shipId" or "location" or "unlockSystems") || p.Value is null))
            throw new InvalidDataException("Invalid navigation changes.");
        var save = account.NativeSave ?? throw new InvalidDataException("A native pilot is required.");
        var galaxy = GalaxyStore.FromEnvironment(DirectoryPath);
        var moved = patch.ContainsKey("shipId") || patch.ContainsKey("location");
        if (moved)
        {
            var current = NativeStationModel.CurrentShip(save);
            var id = patch.ContainsKey("shipId") ? (uint)NavigationId(patch["shipId"], (ulong)HighestShipId) : current.Id;
            if (!save.Snapshot.Alive || account.NativeCombat.Death is not null || save.OnFoot is not null || save.TaxiBooking is not null
                || save.ShipSystemKey is not null || save.Snapshot.ParentVesselId != current.Id || !Boardable(save, current)
                || save.Snapshot.Vessels.FirstOrDefault(v => v.Id == id) is not { } ship || !Boardable(save, ship))
                throw new InvalidDataException("Board a living, available owned ship before moving the pilot.");
            if (patch.ContainsKey("location") && patch["location"] is not JsonObject) throw new InvalidDataException("Invalid location.");
            if (ship.Id != current.Id || patch.ContainsKey("location")) save = PilotMove(save, ship, patch["location"] as JsonObject, galaxy);
        }
        if (patch.ContainsKey("unlockSystems"))
        {
            if (patch["unlockSystems"] is not JsonArray { Count: > 0 and <= 32 } unlock)
                throw new InvalidDataException("Choose between one and 32 systems.");
            var systems = unlock.Select(node => NavigationId(node, SystemAddressBits)).ToHashSet();
            if (systems.Count != unlock.Count) throw new InvalidDataException("Duplicate system.");
            var permits = PilotPermits(account, fallback);
            var grants = permits.Where(p => !NativePermitShop.IsRegion(p.Key) && p.Value.Any(systems.Contains)
                && !NativePermitShop.Owns(account, p.Key)).Select(p => p.Key).ToArray();
            if (account.NativeProfile.SystemPermits.Count + grants.Length > NativePermitShop.MaximumOwned)
                throw new InvalidDataException("The pilot permit list is full.");
            // Stage a private copy. RecordHonk normally evicts old discoveries under pressure; this editor is strictly additive.
            var type = CoreJsonContext.Default.NativeExplorationLedger;
            var ledger = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(account.NativeExploration, type), type)!;
            var count = ledger.Systems.Count;
            var reveals = ledger.Systems.Sum(row => row.Honked.Count + row.Purchased.Count);
            foreach (var system in systems)
            {
                var permitOnly = permits.Any(pair => !NativePermitShop.IsRegion(pair.Key) && pair.Value.Contains(system));
                if (galaxy?.GetSystem(system) is not { Name.Length: > 0 } known)
                {
                    // A permit-only system no galaxy layer knows (Polaris): its permit is granted below; there is nothing to reveal.
                    if (permitOnly) continue;
                    throw new InvalidDataException("No local data for the requested system.");
                }
                if (!NativeStationBodies.ServedTree(save, system))
                    throw new InvalidDataException("No local data for the requested system.");
                var bodies = known.Bodies.Where(b => b.Kind is NativeBodyKind.Star or NativeBodyKind.Planet)
                    .Select(b => system | ((ulong)b.BodyId << 55)).ToArray();
                // A protected or remapped dump can withhold the planets until the client has scanned them.
                // Only the arrival star is shared across those generations.
                if (bodies.Length == 0 && PilotSpace(galaxy, known) is { } arrival) bodies = [arrival.Address];
                if (bodies.Length == 0 && !permitOnly)
                    throw new InvalidDataException("No known bodies or permit for this system.");
                if (bodies.Length == 0) continue;
                var old = ledger.Systems.FirstOrDefault(row => row.SystemAddress == system);
                if (old is null) count++;
                reveals += bodies.Except(old?.Honked ?? []).Count();
                if (!ledger.RecordHonk(system, bodies) || ledger.Systems.Count != count
                    || ledger.Systems.Sum(row => row.Honked.Count + row.Purchased.Count) != reveals)
                    throw new InvalidDataException("The exploration ledger is full.");
            }
            account.NativeExploration = ledger;
            foreach (var permit in grants) NativePermitShop.Add(account, permit);
        }
        if (moved)
        {
            account.NativeSave = save;
            NativeCombatServices.Observe(account);
        }
    }
}
