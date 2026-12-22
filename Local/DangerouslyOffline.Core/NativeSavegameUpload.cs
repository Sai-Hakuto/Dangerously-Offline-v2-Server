using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

// What only the game's savegame upload tells us: two commander values, the onboarding progress and, per vessel, the
// state members the server merely stores and serves again. An unknown member in the stored form is refused.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record NativeSavegameUploadState
{
    public required int OnFootDistanceTravelled { get; init; }   public required bool NearPlanet { get; init; }
    public JsonElement? OnboardingObjectives { get; init; }      public bool? OnboardingObjectivesComplete { get; init; }
    public IReadOnlyDictionary<uint, JsonElement> VesselExtras { get; init; } = new Dictionary<uint, JsonElement>();   // by vessel id
}

/// <summary>
/// Applies what the game client sends on PUT commander/savegame. The client does not send its savegame back; it sends
/// the runtime state that changed, and that is merged into the stored save or refused as a whole
/// (contract: docs/contracts/core-save/NativeSavegameUpload.md).
/// <para>
/// Owner requirement R8 (2026-11-18): uploaded ship state is parsed leniently, so one
/// odd value never fails a whole save. Every numeric state member accepts any finite JSON number: it is rounded where the stored
/// field is integral and clamped to that field's range (health 0..1,000,000, module priority 0..4, capacitor pips 0..255, fuel and reserve
/// 0..capacity, the shield damage timer 0..float.MaxValue, other counters the UInt32 range, distances the Int32 range); members
/// the server only stores and echoes keep the client's exact number. Each adjusted value is logged once per upload
/// (<c>save.state.clamped</c>). An unmodelled member (unknown state key or module member, firegroup index above 7, capacitor
/// index above 15) is ignored, stores nothing and is logged once per upload (<c>save.state.unknown</c>). The save module returns
/// both as reply notes, which the host writes to its log (throttled, see <see cref="WriteNotes"/>). Text in a numeric ship-state
/// or commander member never fails the save: client 334925 writes the literal string <c>Invalid</c> for -1 / unset, which keeps
/// the stored value (0 pips for a capacitor the upload creates; unset energy and optional module members stay unset; an
/// echo-only extra stores "Invalid" as sent) and is logged as save.state.clamped; any other text is ignored like an unknown
/// member (save.state.unknown). The remaining strict checks, each refused with the whole upload (400 on both paths):
/// </para>
/// <list type="bullet">
/// <item>Malformed or duplicate-key JSON, a structural member of the wrong JSON type, a Boolean, null, object or array in a numeric
/// member, a non-finite number (overflow such as 1e400): there is no value to clamp.</item>
/// <item>Identities: <c>ownedshipid</c>, <c>parentshipid</c>, <c>location.market</c> must be exact unsigned integers, and a numeric
/// <c>modules.*.id</c> too (text keeps the recorded uid); rounding an identity would name another object.</item>
/// <item>An unowned or repeated vessel (404/400), a parent change (409), a new market without docking authority (409), a system
/// change (409), a location that does not parse: these are ownership and world transitions, not state values.</item>
/// <item>A module absent from the recorded fit (409): fits change only through host-owned outfitting, so this is a real
/// inconsistency, not an odd value.</item>
/// <item>Text bounds (<c>prototype</c>, <c>purchaseData</c>, <c>validLandingPads</c>, firegroup lists, vanity echoes, onboarding):
/// stored text is echoed into the GET document, so it stays bounded and free of control characters.</item>
/// </list>
/// </summary>
internal static class NativeSavegameUpload
{
    private const int MaximumVesselDeltas=256;

    /// <param name="dockingAuthority">Markets with live server-issued docking authority in the current system
    /// (<see cref="LocalDockingAuthority"/>); only these may become the current vessel's new market.</param>
    internal static NativeDataReply Handle(AccountState account,bool selected,byte[] body,IReadOnlyCollection<ulong>? dockingAuthority=null)
    {
        // The adjusted and ignored values are logged for refused uploads too: they show what the client sent.
        var clamps=new StateClamps();
        try{return Handle(account,selected,body,dockingAuthority,clamps);}
        finally{WriteNotes(clamps.Notes());}
    }

    /// <summary>The upload with its notes collected in <paramref name="clamps"/> (the save module returns them to the host).</summary>
    internal static NativeDataReply Handle(AccountState account, bool selected, byte[] body, IReadOnlyCollection<ulong>? dockingAuthority, StateClamps clamps)
    {
        if (!selected) throw new NativeDataException(409, "Select a private commander before saving.");
        if (body.Length > MaximumBodyBytes) throw new NativeDataException(413, "Native save upload exceeds the private limit.");
        if (account.NativeSave is not { } stored) throw new NativeDataException(409, "Native save is not initialized.");
        // The save as it is now, with the account's inventory written back; a delta is always applied to that.
        var baseline = stored.ExportCurrent(account);
        using var upload = NativeJson.Parse(body);
        var reply = Merge(account, baseline, upload.RootElement, dockingAuthority, clamps);
        clamps.Accepted = true;
        return reply;
    }

    private const int MaximumBodyBytes = 1024 * 1024;
    private const ulong SystemMask = 0x007F_FFFF_FFFF_FFFFUL;
    private const int PrototypeLength = 256, PlaceLength = 512, PadsLength = 4096, PurchaseLength = 32_768, WeaponListLength = 8192, SuitLength = 256;
    private const uint WeaponGroups = 8, CapacitorCount = 16;
    private const string ModulePrefix = "modules.", Unset = "unset";

    // The onboarding objectives the client knows; any subset may be reported.
    private static readonly string[] OnboardingNames =
    [
        "ShipVendorAndTutorial", "SuitWeaponsVendor", "CreateLoadoutWithTerminal", "CompleteFirstMission",
        "CommanderFirstShip", "VisitShipVendor", "FinishShipTutorial", "VisitSuitWeaponsVendor",
        "PurchaseUtilitySuit", "AccessTerminal", "ApplyLoadout", "GoToTurboLift",
        "SelectShipHangarFloor", "BoardShip", "AccessMissionBoardTerminal", "AcceptMission"
    ];

    // The state members the server keeps per vessel only to serve them again.
    private static readonly string[] ExtraNames =
        ["landed", "firegroupSelected", "health.caustic", "health.scorch", "health.shielddamagetimer", "fuel.superchargedFSD", "purchaseData"];

    private static string Stored(NativeCommanderSave save) =>
        JsonSerializer.Serialize(save, (JsonTypeInfo<NativeCommanderSave>)Wire.Json.GetTypeInfo(typeof(NativeCommanderSave)));

    private static string Digits(uint? value) => value is { } known ? known.ToString(CultureInfo.InvariantCulture) : Unset;

    // Reads the whole delta in the order the contract fixes, builds the candidate save, proves it and only then
    // touches the account. Nothing of the account changes on any refusal.
    private static NativeDataReply Merge(AccountState account, NativeCommanderSave baseline, JsonElement root, IReadOnlyCollection<ulong>? dockingAuthority, StateClamps clamps)
    {
        // A 337337 upload (CAPTURE full-20261209-205116, every upload) adds a top-level legalStates (the client's honour counters) and no longer sends
        // commander.markedWanted; a legacy upload keeps the v1 contract exactly (both refused/required as before).
        var crime2 = NativeCrimeModels.Of(account) == NativeCrimeModel.Crime2;
        if (crime2) NativeJson.Fields(root, "commander", "vessels", "onboardingObjectives", "onboardingObjectivesComplete", "fleetCarrier", "legalStates");
        else NativeJson.Fields(root, "commander", "vessels", "onboardingObjectives", "onboardingObjectivesComplete", "fleetCarrier");
        var trust = crime2 && root.TryGetProperty("legalStates", out var legalStates) ? NativeCrime2Services.UploadedTrust(legalStates) : null;
        var commander = NativeJson.Field(root, "commander");
        NativeJson.Fields(commander, "vehicleDistanceTravelled", "onFootDistanceTravelled", "startupState", "atrLevel", "nearplanet", "markedWanted", "gender");

        var recorded = baseline.UploadState;
        var before = baseline.Profile;
        var driven = LenientI32(commander, "vehicleDistanceTravelled", clamps, before.VehicleDistanceTravelled);
        var startup = LenientU32(commander, "startupState", clamps, before.StartupState);
        var atr = LenientU32(commander, "atrLevel", clamps, before.AtrLevel);
        var wanted = crime2 && !commander.TryGetProperty("markedWanted", out _) ? before.MarkedWanted : NativeJson.Boolean(commander, "markedWanted");
        var gender = commander.TryGetProperty("gender", out _) ? NativeJson.Text(commander, "gender", 1) : before.Gender;
        // A plain location save is not a Holo-Me edit. Keep the installer's starter choice until an actual avatar is saved.
        if (baseline.LocalTestStarter && baseline.AvatarUpdatedMs == 0 && before.Avatar.Length == 0 && before.AvatarXml.Length == 0
            && before.Gender == "F" && gender is "M" or "m") gender = before.Gender;
        var profile = before with { VehicleDistanceTravelled = driven, StartupState = startup, AtrLevel = atr, MarkedWanted = wanted, Gender = gender };

        var walked = LenientI32(commander, "onFootDistanceTravelled", clamps, recorded?.OnFootDistanceTravelled ?? 0);
        var nearPlanet = NativeJson.Boolean(commander, "nearplanet");
        var objectives = root.TryGetProperty("onboardingObjectives", out var reported) ? Onboarding(reported) : recorded?.OnboardingObjectives;
        var complete = root.TryGetProperty("onboardingObjectivesComplete", out _) ? NativeJson.Boolean(root, "onboardingObjectivesComplete") : recorded?.OnboardingObjectivesComplete;

        var entries = NativeJson.Field(root, "vessels");
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > MaximumVesselDeltas)
            throw new NativeDataException(400, "Invalid native vessel delta collection.");

        var extras = new Dictionary<uint, JsonElement>();
        if (recorded?.VesselExtras is { } kept)
            foreach (var pair in kept) extras[pair.Key] = pair.Value;
        var uploaded = new Dictionary<uint, NativeShipSnapshot>();
        foreach (var entry in entries.EnumerateArray())
        {
            NativeJson.Fields(entry, "ownedshipid", "parentshipid", "prototype", "location", "state");
            var id = NativeJson.U32(entry, "ownedshipid");
            var ship = baseline.Snapshot.Vessels.FirstOrDefault(vessel => vessel.Id == id) ?? throw new NativeDataException(404, "Native upload references an unowned vessel.");
            if (uploaded.ContainsKey(id)) throw new NativeDataException(400, "Duplicate native vessel delta.");
            if (entry.TryGetProperty("parentshipid", out _) && ship.ParentShipId != NativeJson.U32(entry, "parentshipid"))
                throw new NativeDataException(409, "Native vessel parent changes require a separate transaction.");
            NativeJson.Text(entry, "prototype", PrototypeLength);

            var location = NativeJson.Field(entry, "location");
            NativeJson.Fields(location, "ua", "landed", "market", "departing", "validLandingPads");
            var place = ship.Location;
            var placeSent = location.TryGetProperty("ua", out _);
            if (placeSent)
            {
                var text = NativeJson.Text(location, "ua", PlaceLength);
                if (!NativeLocationStringCodec.TryParse(text, out place))
                {
                    // R8 (live 2026-11-23, TAXI.md "Docked frame form"): an unreadable ua of a ship that stays docked where the server has it (the
                    // entry names its recorded market) changes nothing the server keeps; its location is kept and noted. Anywhere else it refuses.
                    clamps.Vessel = id;
                    try
                    {
                        var docked = ship.MarketLocation is { } recordedMarket && location.TryGetProperty("market", out var sentMarket)
                            && sentMarket.ValueKind == JsonValueKind.Number && sentMarket.TryGetUInt64(out var named) && named == recordedMarket.MarketId;
                        clamps.Note("location.ua", UnreadableLocation(text), docked ? "server location kept" : "refused");
                        if (!docked) throw new NativeDataException(400, "Invalid native uploaded location.");
                    }
                    finally { clamps.Vessel = null; }
                    place = ship.Location;
                }
                if ((place.Address & SystemMask) != before.CurrentSystem)
                    throw new NativeDataException(409, "A system transition requires its own confirmed system state.");
            }

            var market = ship.MarketLocation;
            var departureSent = location.TryGetProperty("departing", out _);
            if (location.TryGetProperty("market", out _))
            {
                var marketId = NativeJson.U64(location, "market");
                if (ship.MarketLocation?.MarketId != marketId)
                {
                    // Docking somewhere new is the server's decision: only the flown ship, only with its authority.
                    if (id != baseline.Snapshot.CurrentVesselId || dockingAuthority is null || !dockingAuthority.Contains(marketId))
                        throw new NativeDataException(409, "A new market location requires confirmed docking authority.");
                    market = new NativeMarketLocation(marketId);
                }
                if (departureSent) market = market! with { Departing = NativeJson.Boolean(location, "departing") };
            }
            else
            {
                if (departureSent) throw new NativeDataException(400, "Departure state requires a reported market.");
                if (placeSent) market = null;
            }
            if (location.TryGetProperty("validLandingPads", out _))
            {
                if (market is null) throw new NativeDataException(409, "Pad metadata requires a recorded market location.");
                market = market with { ValidLandingPads = NativeJson.Text(location, "validLandingPads", PadsLength) };
            }
            try { market?.Validate(); }
            catch (ArgumentException fault) { throw new NativeDataException(400, fault.Message); }

            var extra = extras.TryGetValue(id, out var earlier) && earlier.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(earlier.GetRawText())!.AsObject()
                : new JsonObject();
            if (location.TryGetProperty("landed", out _)) extra["landed"] = NativeJson.Boolean(location, "landed");

            var state = NativeJson.Field(entry, "state");
            clamps.Vessel = id;
            try { ship = Runtime(ship, state, extra, clamps); }
            finally { clamps.Vessel = null; }

            var moved = place != ship.Location || market?.MarketId != ship.MarketLocation?.MarketId;
            uploaded[id] = ship with
            {
                Location = place, MarketLocation = market,
                LastLocation = moved ? ship.Location : ship.LastLocation,
                LastMarketLocation = moved ? ship.MarketLocation : ship.LastMarketLocation
            };
            extras[id] = JsonSerializer.SerializeToElement(extra, (JsonTypeInfo<JsonObject>)Wire.Json.GetTypeInfo(typeof(JsonObject)));
        }

        var vessels = new NativeShipSnapshot[baseline.Snapshot.Vessels.Count];
        for (var position = 0; position < vessels.Length; position++)
        {
            var recordedShip = baseline.Snapshot.Vessels[position];
            vessels[position] = uploaded.TryGetValue(recordedShip.Id, out var changed) ? changed : recordedShip;
        }
        // The commander stands where the flown ship is, unless that ship was left behind in another system.
        var commanderPlace = baseline.Snapshot.Location;
        foreach (var vessel in vessels)
            if (vessel.Id == baseline.Snapshot.CurrentVesselId && (vessel.Location.Address & SystemMask) == before.CurrentSystem)
                commanderPlace = vessel.Location;

        var candidate = baseline with
        {
            Profile = profile,
            UploadState = new NativeSavegameUploadState
            {
                OnFootDistanceTravelled = walked, NearPlanet = nearPlanet, OnboardingObjectives = objectives,
                OnboardingObjectivesComplete = complete, VesselExtras = extras
            },
            Snapshot = baseline.Snapshot with { Vessels = vessels, Location = commanderPlace }
        };
        try
        {
            var inventory = candidate.CreateInventory(account, account.Commander.Revision);
            candidate.SerializeCurrent(new AccountState { NativeUserId = account.NativeUserId, Commander = inventory });
            if (!string.Equals(Stored(candidate), Stored(baseline), StringComparison.Ordinal))
            {
                if (inventory.Revision == long.MaxValue) throw new NativeDataException(409, "Native inventory revision exhausted.");
                inventory.Revision++;
                account.NativeSave = candidate;
                account.Commander = inventory;
            }
        }
        catch (Exception fault) when (fault is ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new NativeDataException(400, "Native save delta is inconsistent with the private state.");
        }
        // The honour counters are client-owned (CAPTURE: the upload raised interactions to 1 before any payoff): stored as uploaded, once the save is accepted.
        if (trust is not null) (account.NativeCrime2 ??= new()).Trust = trust;
        return new NativeDataReply(200, "<data />");
    }

    // Why a ua text is unreadable, without its coordinates: the field count, and the first token that is no plain number (shown only when it holds
    // no digit, e.g. "nan" or "inf", so a coordinate never reaches the log).
    private static string UnreadableLocation(string text)
    {
        var pieces = text.Split(',');
        for (var index = 0; index < pieces.Length; index++)
        {
            var token = pieces[index].Trim(' ');
            if (token.Length > 0 && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                && token.All(character => char.IsAsciiDigit(character) || character is '+' or '-' or '.' or 'e' or 'E')) continue;
            var shown = token.Length == 0 ? "empty" : token.Any(char.IsAsciiDigit) ? "malformed" : token.Length <= 16 ? token : "text";
            return $"fields={pieces.Length} token={index}:{shown}";
        }
        return $"fields={pieces.Length}";
    }

    // A decimal index of a weapon group or capacitor key: digits only, below the given bound.
    private static bool Index(string text, uint bound, out uint index)
    {
        index = 0;
        if (text.Length == 0) return false;
        foreach (var character in text)
            if (character is < '0' or > '9') return false;
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < bound;
    }

    // Applies the state members of one vessel, one by one in the order they were sent (R8: values are brought into
    // range and noted, unknown members are ignored and noted, only structure refuses).
    private static NativeShipSnapshot Runtime(NativeShipSnapshot ship, JsonElement state, JsonObject extra, StateClamps clamps)
    {
        if (state.ValueKind != JsonValueKind.Object) throw new NativeDataException(400, "Expected native vessel state.");
        var breached = ship.CockpitBreached;
        float level = ship.Fuel.Level, reserve = ship.Fuel.ReserveLevel;
        var health = ship.Health;
        uint oxygen = ship.OxygenRemainingMilliseconds, radar = ship.RadarRangeSelection, weaponMode = ship.WeaponMode;
        var groups = new Dictionary<uint, NativeFiregroupSnapshot>();
        foreach (var group in ship.Firegroups) groups[group.Index] = group;
        var capacitors = new Dictionary<uint, NativeCapacitorSnapshot>();
        foreach (var capacitor in ship.Capacitors) capacitors[capacitor.Index] = capacitor;
        NativeSlotSnapshot[] ordinary = [.. ship.Modules], fixedSlots = [.. ship.FixedModules];

        foreach (var member in state.EnumerateObject())
        {
            var key = member.Name;
            switch (key)
            {
                case "cockpitBreached": breached = NativeJson.Boolean(state, key); continue;
                case "fuel.lvl": level = Quantity(state, key, ship.Fuel.Capacity, clamps, ship.Fuel.Level); continue;
                // The reserve is bounded by the main tank's capacity on purpose.
                case "reserve.lvl": reserve = Quantity(state, key, ship.Fuel.Capacity, clamps, ship.Fuel.ReserveLevel); continue;
                case "health.hull": health = health with { HullMillion = Million(state, key, clamps, ship.Health.HullMillion) }; continue;
                case "health.shield": health = health with { ShieldMillion = Million(state, key, clamps, ship.Health.ShieldMillion) }; continue;
                case "health.integrity": health = health with { IntegrityMillion = Million(state, key, clamps, ship.Health.IntegrityMillion) }; continue;
                case "health.paintwork": health = health with { PaintworkMillion = Million(state, key, clamps, ship.Health.PaintworkMillion) }; continue;
                case "health.shieldup": health = health with { ShieldUp = NativeJson.Boolean(state, key) }; continue;
                case "oxygenRemaining": oxygen = LenientU32(state, key, clamps, ship.OxygenRemainingMilliseconds); continue;
                case "radarRangeSelection": radar = LenientU32(state, key, clamps, ship.RadarRangeSelection); continue;
                case "weaponMode": weaponMode = LenientU32(state, key, clamps, ship.WeaponMode); continue;
                case "firegroupSelected" or "health.caustic" or "health.scorch" or "fuel.superchargedFSD":
                    Extra(extra, state, key, clamps, () => LenientNumber(state, key)); continue;
                case "health.shielddamagetimer": Extra(extra, state, key, clamps, () => Timer(state, key, clamps)); continue;
                case "purchaseData": extra[key] = NativeJson.Text(state, key, PurchaseLength); continue;
            }

            var parts = key.Split('.');
            if (parts.Length == 3 && parts[0] == "firegroups" && parts[2] is "primary" or "secondary" && Index(parts[1], WeaponGroups, out var groupIndex))
            {
                var weapons = Indices(NativeJson.Text(state, key, WeaponListLength), key, clamps);
                if (!groups.TryGetValue(groupIndex, out var group)) group = new NativeFiregroupSnapshot(groupIndex, [], []);
                groups[groupIndex] = parts[2] == "primary" ? group with { Primary = weapons } : group with { Secondary = weapons };
            }
            else if (parts.Length == 3 && parts[0] == "capacitors" && parts[2] is "pips" or "energy" && Index(parts[1], CapacitorCount, out var capacitorIndex))
            {
                if (!capacitors.TryGetValue(capacitorIndex, out var capacitor)) capacitors[capacitorIndex] = capacitor = new NativeCapacitorSnapshot(capacitorIndex, 0, null);
                if (parts[2] == "pips") capacitors[capacitorIndex] = capacitor with { Pips = Byte(state, key, clamps, capacitor.Pips) };
                else if (Marker(state, key, clamps, Digits(capacitor.EnergyMillion)) == TextMarker.None)
                    capacitors[capacitorIndex] = capacitor with { EnergyMillion = LenientU32(state, key, clamps) };
            }
            else if (key.StartsWith(ModulePrefix, StringComparison.Ordinal))
            {
                var rest = key[ModulePrefix.Length..];
                var list = ordinary;
                var at = Locate(ordinary, rest);
                if (at < 0) { list = fixedSlots; at = Locate(fixedSlots, rest); }
                if (at < 0 || list[at].Module is not { } module) throw new NativeDataException(409, "Native save module is absent from the recorded fit.");
                list[at] = list[at] with { Module = ModuleMember(module, rest[(list[at].Name.Length + 1)..], state, key, clamps) };
            }
            else if (key is "vanity.name" or "vanity.shipid" or "vanity.suppliedName" or "vanity.suppliedShipId")
            {
                // Labels belong to the server: the echo is only checked, never stored.
                var echo = member.Value;
                if (echo.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                    || !NativeLiveryServices.ValidEcho(echo.GetString(), key is "vanity.shipid" or "vanity.suppliedShipId"))
                    throw new NativeDataException(400, "Invalid native vanity value.");
            }
            else clamps.Ignore(key, member.Value.GetRawText());
        }

        Contiguous(groups, index => new NativeFiregroupSnapshot(index, [], []), "firegroups", clamps);
        Contiguous(capacitors, index => new NativeCapacitorSnapshot(index, 0, null), "capacitors", clamps);
        return ship with
        {
            CockpitBreached = breached, Fuel = ship.Fuel with { Level = level, ReserveLevel = reserve }, Health = health,
            OxygenRemainingMilliseconds = oxygen, RadarRangeSelection = radar, WeaponMode = weaponMode,
            Modules = ordinary, FixedModules = fixedSlots,
            Firegroups = [.. groups.Values.OrderBy(group => group.Index)],
            Capacitors = [.. capacitors.Values.OrderBy(capacitor => capacitor.Index)]
        };
    }

    // The slot a "modules.<slot>.<member>" key names in one slot list (the key without its prefix is given), or -1.
    private static int Locate(NativeSlotSnapshot[] slots, string rest)
    {
        for (var position = 0; position < slots.Length; position++)
        {
            var name = slots[position].Name;
            if (rest.Length > name.Length && rest[name.Length] == '.' && rest.StartsWith(name, StringComparison.Ordinal)) return position;
        }
        return -1;
    }

    // A text in a numeric module member (the client's "Invalid", or anything else) leaves the module as recorded.
    private static NativeModuleSnapshot ModuleMember(NativeModuleSnapshot module, string member, JsonElement state, string key, StateClamps clamps)
    {
        bool Number(string recordedText) => Marker(state, key, clamps, recordedText) == TextMarker.None;
        switch (member)
        {
            case "id":
                return Number(module.Uid is { } uid ? uid.ToString(CultureInfo.InvariantCulture) : Unset) ? module with { Uid = NativeJson.U64(state, key) } : module;
            case "health":
                return Number(Digits(module.HealthMillion)) ? module with { HealthMillion = Million(state, key, clamps) } : module;
            case "on":
                return module with { On = NativeJson.Boolean(state, key) };
            case "priority":
                return Number(Digits(module.Priority)) ? module with { Priority = ModulePriority(state, key, clamps) } : module;
            case "boost":
                return Number(Digits(module.Boost)) ? module with { Boost = LenientU32(state, key, clamps) } : module;
            case "damageOverride":
                return Number(Digits(module.DamageOverride)) ? module with { DamageOverride = LenientU32(state, key, clamps) } : module;
            case "ammo.clip":
                return Number(Digits(module.Ammo?.Clip)) ? module with { Ammo = (module.Ammo ?? new NativeModuleAmmo(0, 0)) with { Clip = LenientU32(state, key, clamps) } } : module;
            case "ammo.hopper":
                return Number(Digits(module.Ammo?.Hopper)) ? module with { Ammo = (module.Ammo ?? new NativeModuleAmmo(0, 0)) with { Hopper = LenientU32(state, key, clamps) } } : module;
            default:
                clamps.Ignore(key, NativeJson.Field(state, key).GetRawText());
                return module;
        }
    }

    // The onboarding progress as the client reports it: known objectives as Booleans, at most the one extra text.
    // Returns a copy that owns its memory and keeps the text exactly as sent.
    private static JsonElement Onboarding(JsonElement value)
    {
        NativeJson.Fields(value, "objectives", "extraData");
        var objectives = NativeJson.Field(value, "objectives");
        NativeJson.Fields(objectives, OnboardingNames);
        foreach (var objective in objectives.EnumerateObject()) NativeJson.Boolean(objectives, objective.Name);
        var extraData = NativeJson.Field(value, "extraData");
        NativeJson.Fields(extraData, "firstPurchasedSuit");
        if (extraData.TryGetProperty("firstPurchasedSuit", out _)) NativeJson.Text(extraData, "firstPurchasedSuit", SuitLength);
        return value.Clone();
    }

    /// <summary>Writes upload notes to the host log: only the two upload events, at most 2×(32+1) lines, every text bounded.</summary>
    /// <remarks>
    /// Volume: a client that sends the same odd value in every save would log the same lines forever. Each (event, vessel, field,
    /// kind) is written in full the first time and then at most once per <see cref="NoteInterval"/> per server process; the lines
    /// in between are counted and the next written line carries that count as <c>suppressed</c>. Kind separates the client's
    /// "Invalid" marker from numeric adjustments. The throttle table is bounded (<see cref="MaximumThrottleKeys"/>; when full it is
    /// cleared, which only lets lines through early).
    /// </remarks>
    internal static void WriteNotes(IReadOnlyList<NativeSaveModuleNote>? notes,NoteThrottle? throttle=null)
    {
        if(notes is null||OfflineDiagnostics.Current is not{} log)return;
        throttle??=NoteThrottle.Process;
        foreach(var note in notes.Take(2*(StateClamps.MaximumEntries+1)))
        {
            if(note?.Event is not("save.state.clamped" or "save.state.unknown")||note.Fields is null)continue;
            var fields=note.Fields.Take(8).ToDictionary(pair=>StateClamps.Bound(pair.Key),pair=>pair.Value is null?null:StateClamps.Bound(pair.Value));
            if(!throttle.Admit(note.Event,fields,out var suppressed))continue;
            if(suppressed>0)fields["suppressed"]=suppressed.ToString(CultureInfo.InvariantCulture);
            log.Write("info","savegame",note.Event,StateClamps.Bound(note.Message??"",160),fields);
        }
    }

    /// <summary>Once per <see cref="Interval"/> per (event, vessel, field, kind); see <see cref="WriteNotes"/>.</summary>
    internal sealed class NoteThrottle(Func<long> clock)
    {
        internal static readonly NoteThrottle Process=new(()=>Environment.TickCount64);
        internal static readonly TimeSpan Interval=TimeSpan.FromHours(1);
        internal const int MaximumKeys=4096;
        private readonly object gate=new();
        private readonly Dictionary<string,(long Written,long Suppressed)> entries=new(StringComparer.Ordinal);
        internal bool Admit(string name,IReadOnlyDictionary<string,string?> fields,out long suppressed)
        {
            string Get(string field)=>fields.GetValueOrDefault(field)??"";
            // Kind: the client's "Invalid" marker, an omitted-count line, or an adjusted/ignored value.
            var kind=Get("raw")==InvalidMarker?"invalid":Get("omitted").Length>0?"omitted":"value";
            var key=string.Join('\u001f',name,Get("vessel"),Get("field")+Get("key"),kind);
            var now=clock();suppressed=0;
            lock(gate)
            {
                var known=entries.TryGetValue(key,out var entry);
                if(known&&now-entry.Written<(long)Interval.TotalMilliseconds){entries[key]=entry with{Suppressed=entry.Suppressed+1};return false;}
                if(!known&&entries.Count>=MaximumKeys)entries.Clear();
                suppressed=entry.Suppressed;entries[key]=(now,0);return true;
            }
        }
    }

    // With a <c>current</c> value (every upload call), a text member is not refused: see Marker. Without it (direct calls) text is refused.
    /// <summary>A finite number as UInt32: integral values as is, fractions rounded, negatives 0, overflow UInt32.MaxValue; a non-number is refused.</summary>
    internal static uint LenientU32(JsonElement state,string key,StateClamps? clamps=null,uint? current=null)=>
        (uint)Integral(state,key,0,uint.MaxValue,clamps,current);
    /// <summary>A finite number as Int32 (signed distances): rounded, clamped to the Int32 range; a non-number is refused.</summary>
    internal static int LenientI32(JsonElement state,string key,StateClamps? clamps=null,int? current=null)=>
        (int)Integral(state,key,int.MinValue,int.MaxValue,clamps,current);
    /// <summary>A normalized health value (one million = 100 %): rounded and clamped to 0..1,000,000.</summary>
    internal static uint Million(JsonElement state,string key,StateClamps? clamps=null,uint? current=null)=>(uint)Integral(state,key,0,1_000_000,clamps,current);
    /// <summary>A module power priority: rounded and clamped to the five groups 0..4 the inventory projection accepts.</summary>
    internal static uint ModulePriority(JsonElement state,string key,StateClamps? clamps=null,uint? current=null)=>(uint)Integral(state,key,0,4,clamps,current);
    /// <summary>Capacitor pips, stored as one byte: rounded and clamped to 0..255.</summary>
    internal static uint Byte(JsonElement state,string key,StateClamps? clamps=null,uint? current=null)=>(uint)Integral(state,key,0,byte.MaxValue,clamps,current);
    /// <summary>A finite number kept exactly as the client sent it (an extra state member the server only stores and echoes).</summary>
    internal static JsonNode LenientNumber(JsonElement state,string key)
    {_=Finite(state,key);return JsonNode.Parse(state.GetProperty(key).GetRawText())!;}
    /// <summary>A fuel quantity: clamped to 0..<paramref name="maximum"/> (the tank capacity; a negative capacity reads as 0), not rounded.</summary>
    internal static float Quantity(JsonElement state,string key,float maximum,StateClamps? clamps=null,float? current=null)
    {
        if(current is{} kept&&clamps is not null&&Marker(state,key,clamps,kept.ToString("R",CultureInfo.InvariantCulture))!=TextMarker.None)return kept;
        var value=Finite(state,key);var clamped=Math.Clamp(value,0,Math.Max(0d,maximum));
        if(clamped==value)return state.GetProperty(key).GetSingle(); // Read in-range decimals directly at Single precision.
        clamps?.Note(key,state.GetProperty(key).GetRawText(),((float)clamped).ToString("R",CultureInfo.InvariantCulture));
        return (float)clamped;
    }
    /// <summary>The shield damage timer (an extra member): the client's exact number when within 0..float.MaxValue, else clamped to it.</summary>
    internal static JsonNode Timer(JsonElement state,string key,StateClamps? clamps=null)
    {
        var value=Finite(state,key);var clamped=Math.Clamp(value,0,float.MaxValue);
        if(clamped==value)return JsonNode.Parse(state.GetProperty(key).GetRawText())!;
        var stored=JsonValue.Create(clamped);
        clamps?.Note(key,state.GetProperty(key).GetRawText(),stored.ToJsonString());return stored;
    }

    /// <summary>The client's text for "-1 / unset" in a numeric member (client 334925 writes the literal string <c>Invalid</c>).</summary>
    internal const string InvalidMarker="Invalid";
    internal enum TextMarker{None,Invalid,Ignored}
    /// <summary>
    /// A text value in a numeric member never fails the save. The exact string "Invalid" (the client's -1 / unset) is noted as
    /// save.state.clamped (raw "Invalid", stored <paramref name="stored"/>); any other text is ignored and noted as
    /// save.state.unknown. In both cases the caller stores nothing new (the earlier value stays), except that an echo-only extra
    /// keeps "Invalid" as sent. Returns None for a non-text member, which the numeric parse then handles (or refuses).
    /// </summary>
    private static TextMarker Marker(JsonElement state,string key,StateClamps clamps,string stored)
    {
        var field=NativeJson.Field(state,key);
        if(field.ValueKind!=JsonValueKind.String)return TextMarker.None;
        if(field.GetString()==InvalidMarker){clamps.Note(key,InvalidMarker,stored);return TextMarker.Invalid;}
        clamps.Ignore(key,field.GetRawText());return TextMarker.Ignored;
    }
    /// <summary>An echo-only extra: "Invalid" is stored as sent (it round-trips), other text keeps the earlier value, a number is read by <paramref name="read"/>.</summary>
    private static void Extra(JsonObject extra,JsonElement state,string key,StateClamps clamps,Func<JsonNode> read)
    {
        switch(Marker(state,key,clamps,InvalidMarker))
        {
            case TextMarker.Invalid:extra[key]=InvalidMarker;break;
            case TextMarker.None:extra[key]=read();break;
        }
    }

    private static double Finite(JsonElement state,string key)
    {
        var field=NativeJson.Field(state,key);
        if(field.ValueKind!=JsonValueKind.Number)throw new InvalidDataException($"Expected a native number for '{key}'.");
        if(!field.TryGetDouble(out var value)||!double.IsFinite(value))throw new InvalidDataException($"Expected a finite native number for '{key}'.");
        return value;
    }
    private static double Integral(JsonElement state,string key,double minimum,double maximum,StateClamps? clamps,double? current)
    {
        if(current is{} kept&&clamps is not null&&Marker(state,key,clamps,kept.ToString("R",CultureInfo.InvariantCulture))!=TextMarker.None)return kept;
        var value=Finite(state,key);
        var stored=Math.Clamp(Math.Round(value,MidpointRounding.AwayFromZero),minimum,maximum);
        // -0 stores as 0 without an entry: only a changed value is worth a log line.
        if(stored!=value)clamps?.Note(key,state.GetProperty(key).GetRawText(),stored.ToString("R",CultureInfo.InvariantCulture));
        return stored;
    }

    /// <summary>
    /// One upload's notes, each kept once per vessel and field so the client's real values can be learned: values stored adjusted to
    /// their range (save.state.clamped) and ignored unmodelled members (save.state.unknown). At most 32 of each, then an omitted count.
    /// Only field names and bounded raw/stored values are kept; never the request body.
    /// </summary>
    internal sealed class StateClamps
    {
        internal const int MaximumEntries=32,MaximumText=64;
        internal sealed record Entry(uint? Vessel,string Field,string Raw,string Stored);
        private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal),unknown=new(StringComparer.Ordinal);
        private int omitted,omittedUnknown;
        /// <summary>The vessel whose state is being applied; null for commander members.</summary>
        internal uint? Vessel {get;set;}
        internal bool Accepted {get;set;}
        /// <summary>Adjusted values, keyed "field" (commander) or "vessel:field".</summary>
        internal IReadOnlyDictionary<string,Entry> Entries=>entries;
        /// <summary>Ignored unmodelled members, keyed like <see cref="Entries"/>; Stored is empty.</summary>
        internal IReadOnlyDictionary<string,Entry> Unknown=>unknown;
        internal int Omitted=>omitted;
        internal int OmittedUnknown=>omittedUnknown;
        internal void Note(string field,string raw,string stored)=>Add(entries,ref omitted,field,raw,stored);
        internal void Ignore(string field,string raw)=>Add(unknown,ref omittedUnknown,field,raw,"");
        private void Add(Dictionary<string,Entry> target,ref int skipped,string field,string raw,string stored)
        {
            field=Bound(field);
            var key=Vessel is{} vessel?vessel.ToString(CultureInfo.InvariantCulture)+":"+field:field;
            if(target.ContainsKey(key))return;
            if(target.Count>=MaximumEntries){skipped++;return;}
            target[key]=new(Vessel,field,Bound(raw),Bound(stored));
        }
        internal NativeSaveModuleNote[] Notes()
        {
            var upload=Accepted?"accepted":"refused";var notes=new List<NativeSaveModuleNote>();
            var adjusted=Accepted?"An uploaded ship-state value was stored adjusted to its field's range."
                :"An uploaded ship-state value would have been adjusted; the upload was refused for another reason.";
            foreach(var entry in entries.Values)
                notes.Add(new("save.state.clamped",adjusted,new()
                {
                    ["vessel"]=entry.Vessel?.ToString(CultureInfo.InvariantCulture),["field"]=entry.Field,["raw"]=entry.Raw,["stored"]=entry.Stored,["upload"]=upload
                }));
            if(omitted>0)notes.Add(new("save.state.clamped","Further adjusted ship-state fields were not logged.",
                new(){["omitted"]=omitted.ToString(CultureInfo.InvariantCulture),["upload"]=upload}));
            foreach(var entry in unknown.Values)
                notes.Add(new("save.state.unknown","An uploaded ship-state member the server does not model was ignored (nothing stored).",new()
                {
                    ["vessel"]=entry.Vessel?.ToString(CultureInfo.InvariantCulture),["key"]=entry.Field,["raw"]=entry.Raw,["upload"]=upload
                }));
            if(omittedUnknown>0)notes.Add(new("save.state.unknown","Further ignored ship-state members were not logged.",
                new(){["omitted"]=omittedUnknown.ToString(CultureInfo.InvariantCulture),["upload"]=upload}));
            return[..notes];
        }
        /// <summary>At most <paramref name="maximum"/> UTF-16 units, never ending inside a surrogate pair.</summary>
        internal static string Bound(string text,int maximum=MaximumText)=>
            text.Length<=maximum?text:text[..(char.IsHighSurrogate(text[maximum-1])?maximum-1:maximum)];
    }

    private static void Contiguous<T>(Dictionary<uint,T> values,Func<uint,T> fill,string branch,StateClamps clamps)
    {
        if(values.Count==0)return;
        var last=values.Keys.Max();
        for(var index=0u;index<last;index++)
            if(values.TryAdd(index,fill(index)))clamps.Note(branch+"."+index.ToString(CultureInfo.InvariantCulture),"absent","empty default");
    }

    // The check of stored upload state. It accepts everything an accepted upload can have stored, nothing else.
    internal static void Validate(NativeCommanderSave save)
    {
        if (save.UploadState is not { } state) return;
        if (state.OnboardingObjectives is { } objectives) Onboarding(objectives);
        if (state.VesselExtras is not { } extras || extras.Count > save.Snapshot.Vessels.Count)
            throw new ArgumentException("Native upload state lists more vessels than the save holds.");
        foreach (var id in extras.Keys)
            if (!save.Snapshot.Vessels.Any(vessel => vessel.Id == id)) throw new ArgumentException("Native upload state names a vessel the save does not hold.");

        foreach (var extra in extras.Values)
        {
            NativeJson.Fields(extra, ExtraNames);
            foreach (var member in extra.EnumerateObject())
            {
                var name = member.Name;
                if (name == "landed") NativeJson.Boolean(extra, name);
                else if (name == "purchaseData") NativeJson.Text(extra, name, PurchaseLength);
                else if (member.Value.ValueKind == JsonValueKind.String && member.Value.ValueEquals(InvalidMarker)) continue;
                else if (name != "health.shielddamagetimer") LenientNumber(extra, name);
                else if (Finite(extra, name) < 0) throw new InvalidDataException("Invalid native runtime quantity.");
            }
        }
    }

    // Puts the stored upload state into a savegame document. Whatever is not set here keeps its text.
    internal static string Compose(string json, NativeCommanderSave save)
    {
        if (save.UploadState is not { } state) return json;
        Validate(save);
        var root = JsonNode.Parse(json)!.AsObject();
        var commander = root["commander"]!.AsObject();
        commander["onFootDistanceTravelled"] = state.OnFootDistanceTravelled;
        commander["nearplanet"] = state.NearPlanet;
        if (state.OnboardingObjectives is { } objectives) root["onboardingObjectives"] = JsonNode.Parse(objectives.GetRawText());
        if (state.OnboardingObjectivesComplete is { } complete) root["onboardingObjectivesComplete"] = complete;

        foreach (var entry in root["vessels"]!.AsArray())
        {
            if (entry is not JsonObject vessel || vessel["id"] is not JsonValue number || !number.TryGetValue<uint>(out var id)) continue;
            if (!state.VesselExtras.TryGetValue(id, out var extra)) continue;
            foreach (var member in extra.EnumerateObject())
            {
                // "landed" belongs to the location; a dotted name is a path of nested objects ending in the member.
                var path = member.Name == "landed" ? ["location", "landed"] : member.Name.Split('.');
                var target = vessel;
                for (var step = 0; step < path.Length - 1; step++)
                {
                    if (target[path[step]] is null) target[path[step]] = new JsonObject();
                    target = target[path[step]]!.AsObject();
                }
                target[path[^1]] = JsonNode.Parse(member.Value.GetRawText());
                // The selected group is served within the ship's groups (text such as "Invalid" keeps its echo).
                if (member.Name == "firegroupSelected" && NativeLaunchbay.SelectedGroup(target[path[^1]], (vessel["firegroups"] as JsonObject)?.Count ?? 0) is { } chosen)
                    target[path[^1]] = chosen;
            }
        }
        return root.ToJsonString(Wire.Json);
    }

    /// <summary>A firegroup weapon list "0,1,2": an entry that is not an index below 1024, or repeats one, is dropped (and logged)
    /// instead of failing the save, so at most 1024 indices remain.</summary>
    private static uint[] Indices(string text,string key,StateClamps clamps)
    {
        if(text is "")return Array.Empty<uint>(); // nothing listed
        var result=new List<uint>();var seen=new HashSet<uint>();var dropped=false;
        foreach(var value in text.Split(','))
        {
            if(uint.TryParse(value.AsSpan().Trim(' '),NumberStyles.None,CultureInfo.InvariantCulture,out var index)&&index<1024&&seen.Add(index))
                result.Add(index);
            else dropped=true;
        }
        if(dropped)clamps.Note(key,text,string.Join(',',result));
        return[..result];
    }
}
