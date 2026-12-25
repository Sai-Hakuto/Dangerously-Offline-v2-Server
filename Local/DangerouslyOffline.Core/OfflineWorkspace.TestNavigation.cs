using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

// The pilot editor's ships and places. The caller authenticates, checks the same-PC rule and the lease, and commits the complete edit once.
partial class OfflineWorkspace
{
    private static readonly Lazy<OnboardingStart[]> pilotStarts = new(() => [.. OnboardingPack.LocalTestPilot().Starts, .. OnboardingPack.Default.Starts]);
    private static OnboardingStart[] PilotStarts => pilotStarts.Value;
    private Dictionary<ulong, string>? pilotNames;
    private NativeReferenceLibrary? pilotReferences;
    private NativeReferenceLibrary? pilotLawReferences;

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
        var law = LazyInitializer.EnsureInitialized(ref pilotLawReferences, () =>
            new NativeReferenceLibrary(DirectoryPath, NativeReferenceLibrary.LawAndDisorderFolder,
                NativeClientBuild.FromHash(NativeClientBuild.V2Hash).Build, optional: true));
        return NativePermitShop.CatalogueSystems(NativePermitCatalogue.Resolve(account, library, law, null, fallback).Payload);
    }

    private static bool GalaxyFault(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
        or NativeDataException or ArgumentException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException;

    private const string GalaxyOffText = "This server has no galaxy data, so no destination can be chosen.";
    private const string GalaxyText = "The galaxy data of this server could not be read.";
    private const string PermitsText = "The permit list could not be read, so systems cannot be unlocked.";
    private const string NoPlaceText = "This server has no usable data for a start in the chosen system.";
    private const string NoUnlockText = "This server has no data for one of the systems to unlock.";

    /// <summary>The permit catalogue for a view or a search; an unreadable one is empty and blocks only the unlocks.</summary>
    private IReadOnlyDictionary<uint, ulong[]> TryPermits(AccountState account, NativeUniverseResources? fallback, JsonArray? blocked)
    {
        try { return PilotPermits(account, fallback); }
        catch (Exception error) when (GalaxyFault(error))
        {
            Block(blocked, "navigation.unlock", "permits_unreadable", PermitsText);
            return new Dictionary<uint, ulong[]>();
        }
    }

    /// <summary>Why the pilot cannot be moved or change ships now, or null. The game's own rules: these states are left inside the game only.</summary>
    private (string Code, string Message)? MoveRefusal(AccountState account, NativeCommanderSave save)
    {
        var current = NativeStationModel.CurrentShip(save);
        if (!save.Snapshot.Alive || account.NativeCombat.Death is not null)
            return ("pilot_dead", "The ship was destroyed. Choose a replacement in the game first.");
        if (save.TaxiBooking is not null) return ("in_taxi", "A taxi or dropship is booked. Finish or cancel the ride in the game first.");
        if (save.OnFoot is not null) return ("on_foot", "The pilot is on foot. Board the ship in the game first.");
        if (save.ShipSystemKey is not null || (current.Location.Address & SystemAddressBits) != save.Profile.CurrentSystem)
            return ("ship_elsewhere", "The pilot is not with the ship. Return to it in the game first.");
        if (save.Snapshot.ParentVesselId != current.Id || current.ParentShipId is not null)
            return ("vehicle_out", "A fighter or a surface vehicle is out. Dock it in the game first.");
        if (ShipRefusal(save, current) is { } ship) return ship;
        // The server hands a passenger mission in only in the ship that carries the passengers, and its stops are reached by flying.
        return Carries(account, current.Id) ? ("passengers_aboard", "Mission passengers are aboard. Finish or abandon the mission in the game first.") : null;
    }

    private static bool Carries(AccountState account, uint ship) => account.NativeMissions.Active.Any(mission =>
        mission.PassengerVessel != 0 && mission.PassengerVessel == ship && NativeMissionFamilies.Find(mission.Offer.Family) is NativePassengerFamily);

    /// <summary>Why nobody can fly this ship now, or null.</summary>
    private (string Code, string Message)? ShipRefusal(NativeCommanderSave save, NativeShipSnapshot vessel)
    {
        if (!vessel.Alive) return ("ship_destroyed", "This ship was destroyed.");
        if (vessel.ParentShipId is not null) return ("ship_unavailable", "This vehicle belongs to a ship.");
        if (save.Impounds.ContainsKey(vessel.Id)) return ("ship_impounded", "This ship is impounded. Release it in the game first.");
        if (save.ShipTransits.TryGetValue(vessel.Id, out var transit) && transit.Arrival > clock.GetUtcNow().ToUnixTimeSeconds())
            return ("ship_in_transit", "This ship is still being transferred.");
        if (vessel.MarketLocation is { Departing: true }) return ("ship_departing", "This ship is leaving a station. Finish the departure in the game first.");
        return NativeLaunchbay.Entries(save, vessel.Id).Any(entry => entry.Deployed || entry.PlayerControlled)
            ? ("vehicle_out", "A fighter or a surface vehicle of this ship is out. Dock it in the game first.") : null;
    }

    /// <summary>
    /// Why the pilot cannot leave the current ship, or null. The game stores a ship only at a market (the shipyard swap); a ship left in space or on a
    /// planet has none, and nothing shows that the client could list or fetch it again.
    /// </summary>
    private static (string Code, string Message)? LeaveRefusal(NativeShipSnapshot current) => current.MarketLocation is null
        ? ("ship_not_docked", "The current ship is not docked, so it cannot be left. Move it to a station first.") : null;

    /// <summary>Why the pilot cannot board another owned ship from here, or null.</summary>
    private (string Code, string Message)? BoardRefusal(AccountState account, NativeCommanderSave save, NativeShipSnapshot vessel)
    {
        if (ShipRefusal(save, vessel) is { } refusal) return refusal;
        // A carrier or a construction site moves its ships by the server's own records (a jump may be due): only the game knows where the ship is.
        if (vessel.MarketLocation is { } market && NativeStationBodies.ServerFramed(market.MarketId))
            return ("ship_on_carrier", "This ship is on a carrier. Board it in the game.");
        if (vessel.MarketLocation is null && Landed(save, vessel.Id)) return ("ship_landed", "This ship stands on a planet. Board it in the game.");
        if ((vessel.Location.Address & SystemAddressBits) == 0) return ("ship_unavailable", "The place of this ship is not known.");
        return Carries(account, vessel.Id) ? ("passengers_aboard", "Mission passengers are aboard this ship.") : null;
    }

    private static bool Landed(NativeCommanderSave save, uint ship) => save.UploadState?.VesselExtras.TryGetValue(ship, out var extra) == true
        && extra.ValueKind == JsonValueKind.Object && extra.TryGetProperty("landed", out var landed) && landed.ValueKind == JsonValueKind.True;

    private const string PrivateSystemText = "The current system has private data that exists only in this save. It can be left only by flying.";

    /// <param name="blocked">Receives what cannot be changed now (PilotView). A galaxy or permit fault costs names and places, never the view.</param>
    internal JsonObject TestNavigation(AccountState account, NativeUniverseResources? fallback = null, JsonArray? blocked = null)
    {
        var save = account.NativeSave ?? throw new InvalidDataException("A native pilot is required.");
        var faulty = false;
        T? Place<T>(Func<T?> read) where T : class
        {
            if (faulty) return null;   // one unreadable pack file is not asked again for every system
            try { return read(); }
            catch (Exception error) when (GalaxyFault(error)) { faulty = true; return null; }
        }
        var galaxy = Place(() => GalaxyStore.FromEnvironment(DirectoryPath));
        var system = save.Profile.CurrentSystem;
        var current = NativeStationModel.CurrentShip(save);
        var dock = current.MarketLocation is { Departing: false } market ? market : null;
        var here = Place(() => galaxy?.GetSystem(system));
        if (MoveRefusal(account, save) is { } move) Block(blocked, "navigation.move", move.Code, move.Message);
        if (save.SystemMetadata is not null) Block(blocked, "navigation.travel", "system_private", PrivateSystemText);
        if (LeaveRefusal(current) is { } leave) Block(blocked, "navigation.ship", leave.Code, leave.Message);
        var ships = new JsonArray();
        foreach (var vessel in save.Snapshot.Vessels)
        {
            var type = ShipType(vessel.Name);
            var label = FirstText(save.ShipLabels.GetValueOrDefault(vessel.Id)?.Name);
            var name = label is null || label == type ? type : $"{label} ({type})";
            if (vessel.Id == current.Id || BoardRefusal(account, save, vessel) is not { } refusal)
                ships.Add(new JsonObject { ["id"] = NavigationId(vessel.Id), ["name"] = name });
            else Block(blocked, "navigation.ship", refusal.Code, refusal.Message, NavigationId(vessel.Id), name);
        }
        var catalogue = TryPermits(account, fallback, blocked);
        var permitNames = PermitSystemNames(catalogue);
        var permitted = catalogue.Where(pair => !NativePermitShop.IsRegion(pair.Key) && NativePermitShop.Owns(account, pair.Key))
            .SelectMany(pair => pair.Value).Where(id => id is > 0 and <= SystemAddressBits).ToHashSet();
        var systems = new JsonArray();
        var explored = account.NativeExploration.Systems.Where(NativeColonisationServices.Surveyed).Select(row => row.SystemAddress);
        foreach (var id in explored.Concat(permitted).Distinct())
        {
            // Never read thousands of body shards under the account transaction.
            var name = id == system ? here?.Name : Place(() => galaxy?.ReportedSystem(id).Name);
            name = FirstText(name, PilotStarts.FirstOrDefault(s => s.SystemAddress == id)?.SystemName);
            if (name is null && galaxy is not null) name = Place(() => PilotNames(galaxy).GetValueOrDefault(id));
            name ??= permitNames.GetValueOrDefault(id);
            systems.Add(new JsonObject { ["id"] = NavigationId(id), ["name"] = name ?? NavigationId(id), ["permit"] = permitted.Contains(id) });
        }
        if (faulty) Block(blocked, "navigation.places", "galaxy_unreadable", "The galaxy data could not be read: some names are missing and no destination can be chosen.");
        else if (galaxy is null) Block(blocked, "navigation.places", "galaxy_off", GalaxyOffText);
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
    /// <summary>Reads the pack's name index once, before a view needs it under the state lock that every session waits for. Best effort.</summary>
    private void WarmPilotNames()
    {
        if (pilotNames is not null) return;
        try { if (GalaxyStore.FromEnvironment(DirectoryPath) is { } galaxy) _ = PilotNames(galaxy); }
        catch (Exception error) when (GalaxyFault(error)) { }   // the view reports it (navigation.places)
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
        var galaxy = GalaxyStore.FromEnvironment(DirectoryPath) ?? throw new PilotEditorException(400, "galaxy_off", GalaxyOffText);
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

    /// <summary>A well-formed request for exactly the place the view shows now.</summary>
    private static bool Here(NativeCommanderSave save, NativeShipSnapshot current, JsonObject location)
    {
        if (location.Any(p => p.Key is not ("systemId" or "stationId" or "docked"))
            || location["docked"] is not JsonValue flag || !flag.TryGetValue<bool>(out var docked)
            || NavigationId(location["systemId"], SystemAddressBits) != save.Profile.CurrentSystem) return false;
        var station = Text(location, "stationId") ?? "";
        return docked ? current.MarketLocation is { } market && station == NavigationId(market.MarketId) : current.MarketLocation is null && station.Length == 0;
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
                throw new PilotEditorException(400, "place_unavailable", NoPlaceText);
            if (docked)
            {
                var id = NavigationId(location["stationId"], ulong.MaxValue - 1);
                var start = PilotDocks(galaxy, known, ship.Name).FirstOrDefault(s => s.Dock?.MarketId == id)
                    ?? throw new PilotEditorException(400, "no_berth", "The station has no verified berth for this ship.");
                frame = start.Location;
                market = start.Market;
            }
            else
            {
                if (location.ContainsKey("stationId") && !JsonNode.DeepEquals(location["stationId"], JsonValue.Create("")))
                    throw new InvalidDataException("An open-space start cannot name a station.");
                frame = PilotSpace(galaxy, known) ?? throw new PilotEditorException(400, "place_unavailable", NoPlaceText);
                market = null;
            }
            ship = ship with { Location = frame, MarketLocation = market, LastLocation = ship.Location, LastMarketLocation = ship.MarketLocation };
        }
        var changedSystem = save.Profile.CurrentSystem != system;
        if (system == 0) throw new InvalidDataException("The parked ship has no system address.");
        if (changedSystem && save.SystemMetadata is not null)
            throw new PilotEditorException(400, "system_private", PrivateSystemText);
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
            // Boarding a transferred ship closes its transfer entry, as the shipyard swap does.
            ShipTransits = save.ShipTransits.ContainsKey(ship.Id) ? save.ShipTransits.Where(pair => pair.Key != ship.Id).ToDictionary() : save.ShipTransits,
            UploadState = upload
        };
    }

    internal void ApplyTestNavigation(AccountState account, JsonObject patch, NativeUniverseResources? fallback = null)
    {
        if (patch.Count == 0 || patch.Any(p => p.Key is not ("shipId" or "location" or "unlockSystems") || p.Value is null))
            throw new InvalidDataException("Invalid navigation changes.");
        var save = account.NativeSave ?? throw new InvalidDataException("A native pilot is required.");
        GalaxyStore? galaxy;
        try { galaxy = GalaxyStore.FromEnvironment(DirectoryPath); }
        catch (Exception error) when (GalaxyFault(error)) { throw new PilotEditorException(400, "galaxy_unreadable", GalaxyText); }
        NativeCommanderSave? moved = null;
        if (patch.ContainsKey("shipId") || patch.ContainsKey("location"))
        {
            // One save for the checks and the move: the stored ship record may be older than the inventory view that EditBase writes back.
            var origin = EditBase(account);
            var current = NativeStationModel.CurrentShip(origin);
            var id = patch.ContainsKey("shipId") ? (uint)NavigationId(patch["shipId"], (ulong)HighestShipId) : current.Id;
            if (patch.ContainsKey("location") && patch["location"] is not JsonObject) throw new InvalidDataException("Invalid location.");
            var ship = origin.Snapshot.Vessels.FirstOrDefault(v => v.Id == id) ?? throw new InvalidDataException("The pilot does not own this ship.");
            var location = patch["location"] as JsonObject;
            // The place the pilot is at already is no change: a move would overwrite the last berth and the exact pose.
            if (ship.Id == current.Id && location is not null && Here(origin, current, location)) location = null;
            if (ship.Id != current.Id || location is not null)
            {
                if ((MoveRefusal(account, origin) ?? (ship.Id == current.Id ? null : LeaveRefusal(current) ?? BoardRefusal(account, origin, ship))) is { } refusal)
                    throw new PilotEditorException(400, refusal.Code, refusal.Message);
                moved = PilotMove(origin, ship, location, galaxy);
                // Only another ship can leave a stale vehicle or controller entry behind.
                if (ship.Id != current.Id) moved = NativeLaunchbay.Reconcile(moved);
            }
        }
        if (patch.ContainsKey("unlockSystems"))
        {
            if (patch["unlockSystems"] is not JsonArray { Count: > 0 and <= 32 } unlock)
                throw new InvalidDataException("Choose between one and 32 systems.");
            var systems = unlock.Select(node => NavigationId(node, SystemAddressBits)).ToHashSet();
            if (systems.Count != unlock.Count) throw new InvalidDataException("Duplicate system.");
            IReadOnlyDictionary<uint, ulong[]> permits;
            try { permits = PilotPermits(account, fallback); }
            catch (Exception error) when (GalaxyFault(error)) { throw new PilotEditorException(400, "permits_unreadable", PermitsText); }
            var grants = permits.Where(p => !NativePermitShop.IsRegion(p.Key) && p.Value.Any(systems.Contains)
                && !NativePermitShop.Owns(account, p.Key)).Select(p => p.Key).ToArray();
            if (account.NativeProfile.SystemPermits.Count + grants.Length > NativePermitShop.MaximumOwned)
                throw new InvalidDataException("The pilot permit list is full.");
            // Stage a private copy. RecordHonk normally evicts old discoveries under pressure; this editor is strictly additive.
            var ledger = JsonSerializer.Deserialize<NativeExplorationLedger>(JsonSerializer.SerializeToUtf8Bytes(account.NativeExploration, Wire.Json), Wire.Json)!;
            var count = ledger.Systems.Count;
            var reveals = ledger.Systems.Sum(row => row.Honked.Count + row.Purchased.Count);
            foreach (var system in systems)
            {
                var permitOnly = permits.Any(pair => !NativePermitShop.IsRegion(pair.Key) && pair.Value.Contains(system));
                if (galaxy?.GetSystem(system) is not { Name.Length: > 0 } known)
                {
                    // A permit-only system no galaxy layer knows (Polaris): its permit is granted below; there is nothing to reveal.
                    if (permitOnly) continue;
                    throw new PilotEditorException(400, "unlock_unavailable", NoUnlockText);
                }
                if (!NativeStationBodies.ServedTree(save, system))
                    throw new PilotEditorException(400, "unlock_unavailable", NoUnlockText);
                var bodies = known.Bodies.Where(b => b.Kind is NativeBodyKind.Star or NativeBodyKind.Planet)
                    .Select(b => system | ((ulong)b.BodyId << 55)).ToArray();
                // A protected or remapped dump can withhold the planets until the client has scanned them.
                // Only the arrival star is shared across those generations.
                if (bodies.Length == 0 && PilotSpace(galaxy, known) is { } arrival) bodies = [arrival.Address];
                if (bodies.Length == 0 && !permitOnly)
                    throw new PilotEditorException(400, "unlock_unavailable", NoUnlockText);
                if (bodies.Length == 0) continue;
                var old = ledger.Systems.FirstOrDefault(row => row.SystemAddress == system);
                if (old is null) count++;
                reveals += bodies.Except(old?.Honked ?? []).Count();
                if (!ledger.RecordHonk(system, bodies) || ledger.Systems.Count != count
                    || ledger.Systems.Sum(row => row.Honked.Count + row.Purchased.Count) != reveals)
                    throw new PilotEditorException(400, "discoveries_full", "The pilot's list of discovered systems is full.");
            }
            account.NativeExploration = ledger;
            foreach (var permit in grants) NativePermitShop.Add(account, permit);
        }
        if (moved is not null)
        {
            AssignEdited(account, moved);
            NativeCombatServices.Observe(account);   // the new berth is the last dock, as after a docking
        }
    }
}
