using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Alarm mode, the commander rescue (docs/ALARM-MODE.md, owner decision 2026-12-03): a login-failure counter the launcher reads, and a rescue that
/// removes every mission without penalty, stores the stuck ship at the nearest reliable station and docks the commander there in a free Sidewinder.
/// Switch <see cref="Variable"/>, on by default (owner decision 2026-12-22, for existing installs too): off, nothing is observed and nothing is written.
/// </summary>
public static class NativeAlarmMode
{
    public const string Variable="EDO_ALARM_MODE";
    /// <summary>Owner rule 1: the launcher offers the rescue after this many failed logins in a row.</summary>
    public const int OfferThreshold=2;
    /// <summary>POLICY: a login attempt still open after this long counts as failed. EVIDENCE (NativeStationBodies, live 2026-11-19): the client
    /// gives up after about 130 s (WaitForLocationReadyActivity-timeout); the journal upload of Location follows a good login within seconds.</summary>
    public const long LoginWindowSeconds=180;
    /// <summary>A rescue request id: 8-64 characters [A-Za-z0-9_-] (docs/ALARM-MODE.md section 5).</summary>
    public static bool ValidRequestId(string? value)=>value is {Length:>=8 and <=64}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
    /// <summary>On unless the value is an explicit off word: installs keep their own settings file on an upgrade, so absent has to mean on.</summary>
    public static bool Parse(string? value)=>value?.Trim().ToLowerInvariant() is not ("0" or "off" or "false");
    public static bool FromEnvironment()=>Parse(Environment.GetEnvironmentVariable(Variable));
}

/// <summary>The account's alarm-mode state in state.json (<see cref="AccountState.NativeAlarm"/>): null until the first observed login with the
/// switch on, and omitted while null (byte identity with the switch off).</summary>
public sealed class NativeAlarmLedger
{
    /// <summary>Failed logins in a row, as stored (an open attempt that failed is added on read, <see cref="NativeAlarmLogins.Effective"/>).</summary>
    public int LoginFailures{get;set;}
    /// <summary>Unix seconds of the open login attempt (commander/login answered, no in-world event yet); null: none open.</summary>
    public long? PendingSince{get;set;}
    /// <summary>Unix seconds of the last confirmed login (0: none).</summary>
    public long LastInWorld{get;set;}
    /// <summary>The game session (game data run id) that last reached the world; null: none. A restored lease keeps its run id, so a re-login of
    /// that session (reconnect, lease restore) is not a new attempt.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ulong? InWorldRun{get;set;}
    /// <summary>The last executed rescue; null before the first.</summary>
    public NativeAlarmRescueRecord? LastRescue{get;set;}

    /// <summary>The bounds checked when state.json loads (null is valid: no alarm state yet).</summary>
    public static bool Valid(NativeAlarmLedger? ledger)=>ledger is null||ledger.LoginFailures is >=0 and <=1_000_000&&ledger.PendingSince is null or >=0&&ledger.LastInWorld>=0
        &&(ledger.LastRescue is null||ledger.LastRescue.RequestId.Length is >=8 and <=64&&ledger.LastRescue.Reply.Length<=262_144);
}

/// <summary>An executed rescue as stored for idempotent retries (<see cref="Reply"/> is the JSON answer, replayed verbatim).</summary>
public sealed class NativeAlarmRescueRecord
{
    public string RequestId{get;set;}="";
    public long At{get;set;}
    public ulong System{get;set;}
    public string SystemName{get;set;}="";
    public ulong Market{get;set;}
    public string StationName{get;set;}="";
    public uint SidewinderId{get;set;}
    public string Backup{get;set;}="";
    public string Reply{get;set;}="";
}

/// <summary>A refusal of the alarm routes: HTTP status and a stable code for the launcher (docs/ALARM-MODE.md section 5).</summary>
public sealed class NativeAlarmException(int status,string code,string message):Exception(message)
{
    public int Status{get;}=status;
    public string Code{get;}=code;
}

/// <summary>
/// The failed-login counter (docs/ALARM-MODE.md section 3). EVIDENCE for the marker: the game uploads its journal a few seconds after each event
/// (NativeCommanderPlaces), and of the owner's offline game starts 170 journals hold LoadGame and Location while the 16 without Location are the
/// known hangs (2026-11-19 Jameson Memorial, 2026-11-29 39 Herculis). Pure transitions over <see cref="NativeAlarmLedger"/>.
/// </summary>
public static class NativeAlarmLogins
{
    /// <summary>POLICY: Location plus events that only happen in the world (any of them after the commander login confirms it).</summary>
    private static readonly Regex InWorldEvent=new("\"event\"\\s*:\\s*\"(Location|Docked|Undocked|FSDJump|CarrierJump|SupercruiseEntry|SupercruiseExit|ApproachBody|ApproachSettlement|Touchdown|Liftoff|Embark|Disembark)\"",
        RegexOptions.CultureInvariant|RegexOptions.Compiled,TimeSpan.FromMilliseconds(200));

    /// <summary>True when the journal upload holds an in-world event. Never throws for content.</summary>
    public static bool IsInWorld(ReadOnlySpan<byte> journal)
    {
        if(journal.Length==0)return false;
        try{return InWorldEvent.IsMatch(Encoding.UTF8.GetString(journal));}
        catch(Exception error)when(error is ArgumentException or RegexMatchTimeoutException){return false;}
    }

    /// <summary>A commander login the server answered (<paramref name="accepted"/>: 2xx). An attempt still open failed; an accepted login opens a
    /// new one, a refused one counts at once. POLICY: an accepted re-login of the game session (<paramref name="run"/>) that already reached the
    /// world with no attempt open (reconnect, lease restore, return from an Operation) opens nothing. Returns true when the ledger changed.</summary>
    public static bool Login(NativeAlarmLedger ledger,long now,bool accepted,ulong? run=null)
    {
        if(accepted&&run is not null&&ledger.InWorldRun==run&&ledger.PendingSince is null)return false;
        if(ledger.PendingSince is not null)ledger.LoginFailures=Bump(ledger.LoginFailures);
        if(accepted){ledger.PendingSince=now;return true;}
        ledger.PendingSince=null;ledger.LoginFailures=Bump(ledger.LoginFailures);
        return true;
    }

    /// <summary>An in-world event arrived: an open attempt succeeded (counter 0). Without an open attempt nothing changes (no write per upload).</summary>
    public static bool InWorld(NativeAlarmLedger ledger,long now,ulong? run=null)
    {
        if(ledger.PendingSince is null)return false;
        ledger.PendingSince=null;ledger.LoginFailures=0;ledger.LastInWorld=now;ledger.InWorldRun=run;
        return true;
    }

    /// <summary>The counter the launcher sees: the stored one plus an open attempt that failed (the session ended, <paramref name="online"/>
    /// false, or the attempt is older than <see cref="NativeAlarmMode.LoginWindowSeconds"/>).</summary>
    public static int Effective(NativeAlarmLedger? ledger,long now,bool online)
    {
        if(ledger is null)return 0;
        var open=ledger.PendingSince is {} since&&(!online||now-since>NativeAlarmMode.LoginWindowSeconds);
        return open?Bump(ledger.LoginFailures):ledger.LoginFailures;
    }

    private static int Bump(int value)=>value>=1_000_000?value:value+1;
}

/// <summary>
/// One station the rescue may choose (docs/ALARM-MODE.md section 4): what the server serves for it, gathered by the host
/// (OfflineGameData.AlarmStations) so the choice itself is a pure function.
/// </summary>
public sealed record NativeAlarmStation(ulong System,string SystemName,ulong Market,string StationName,string StationType)
{
    public (double X,double Y,double Z)? Coords{get;init;}
    public bool Surface{get;init;}
    public bool Carrier{get;init;}
    /// <summary>A colonisation market or construction site (depot), or a colony ghost system.</summary>
    public bool Colony{get;init;}
    public bool Secret{get;init;}
    /// <summary>Large pads when known; null: unknown.</summary>
    public int? LargePads{get;init;}
    public IReadOnlyList<string> Services{get;init;}=[];
    /// <summary>Governments of the station, its controlling faction and the system.</summary>
    public IReadOnlyList<string> Governments{get;init;}=[];
    /// <summary>States (current and active) of every faction of the system, and conflict types of its conflicts.</summary>
    public IReadOnlyList<string> States{get;init;}=[];
    public bool Keyed{get;init;}
    public bool ThargoidWar{get;init;}
    public string? StationState{get;init;}
    /// <summary>The station's own frame body as the client reported it under the served key, or a captured onboarding start's; null: unknown.</summary>
    public uint? FrameBody{get;init;}
}

/// <summary>The nearest reliable station (docs/ALARM-MODE.md section 4).</summary>
public static class NativeAlarmDestinations
{
    private static readonly string[] LargeTypes=["coriolis","orbis","ocellus","bernal","dodec","asteroidbase"];
    private static readonly string[] NormalStates=["","none","normal"];

    /// <summary>Null when <paramref name="station"/> may be a destination, else the first reason it may not.</summary>
    public static string? Reject(NativeAlarmStation station)
    {
        var type=Letters(station.StationType);
        if(station.Carrier||type.Contains("carrier",StringComparison.Ordinal))return "carrier";
        if(station.Surface)return "surface";
        if(!LargeTypes.Any(large=>type.StartsWith(large,StringComparison.Ordinal)))return "not-large-starport";
        if(station.LargePads is <=0)return "no-large-pad";
        if(station.Colony)return "colony";
        if(station.Secret)return "secret";
        if(!station.Keyed)return "unkeyed";
        var services=station.Services.Select(Letters).ToHashSet(StringComparer.Ordinal);
        if(!services.Contains("shipyard")||!services.Contains("outfitting"))return "no-shipyard";
        if(station.Governments.Any(value=>Letters(value).Contains("anarchy",StringComparison.Ordinal)))return "anarchy";
        if(station.States.Any(value=>Letters(value) is "war" or "civilwar"))return "war";
        if(station.ThargoidWar)return "thargoid-war";
        if(!NormalStates.Contains(Letters(station.StationState)))return "station-state";
        if(station.FrameBody is not(>0 and <=511))return "frame-unknown";
        if(station.Coords is null)return "no-coordinates";
        return null;
    }

    /// <summary>
    /// The candidate nearest to <paramref name="origin"/> (light years between system coordinates; Sol when the origin is unknown), ties by the smaller
    /// MarketID; never <paramref name="excludedMarket"/> (where the commander is stuck). Null when none passes <see cref="Reject"/>.
    /// </summary>
    public static (NativeAlarmStation Station,double DistanceLy)? Choose((double X,double Y,double Z)? origin,IEnumerable<NativeAlarmStation> candidates,ulong? excludedMarket,
        IDictionary<ulong,string>? rejected=null)
    {
        var (x,y,z)=origin??(0,0,0);
        (NativeAlarmStation Station,double DistanceLy)? best=null;
        foreach(var station in candidates)
        {
            var reason=station.Market==excludedMarket?"current-market":Reject(station);
            if(reason is not null){if(rejected is not null)rejected[station.Market]=reason;continue;}
            var (cx,cy,cz)=station.Coords!.Value;
            var distance=Math.Sqrt((cx-x)*(cx-x)+(cy-y)*(cy-y)+(cz-z)*(cz-z));
            if(best is not {} known||distance<known.DistanceLy||distance==known.DistanceLy&&station.Market<known.Station.Market)best=(station,distance);
        }
        return best;
    }

    private static string Letters(string? value)
    {
        if(string.IsNullOrEmpty(value))return "";
        var text=new StringBuilder(value.Length);
        foreach(var c in value)if(char.IsAsciiLetter(c))text.Append(char.ToLowerInvariant(c));
        // Journal form "$government_Anarchy;" reads "governmentanarchy": Contains("anarchy") still matches.
        return text.ToString();
    }
}

/// <summary>What a rescue does to one commander (docs/ALARM-MODE.md section 6), planned and applied from the same inputs.</summary>
public sealed record NativeAlarmPlan(NativeAlarmStation Destination,double DistanceLy,IReadOnlyList<(ulong Id,string Family)> Missions,
    IReadOnlyList<(ulong Id,string Kind)> KeptServerMissions,long MissionCargoUnits,int Passengers,int MissionItems,
    (uint Id,string Type,long CargoUnits)? StoredShip,uint SidewinderId,IReadOnlyList<string> Reset);

/// <summary>
/// The rescue itself (docs/ALARM-MODE.md section 6): <see cref="Plan"/> reads the account, <see cref="Apply"/> changes it inside the caller's
/// StateStore transaction. The candidate save is validated before any member of the account is touched, so a refusal changes nothing.
/// </summary>
public static class NativeAlarmRescue
{
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumVessels=128;
    private const string Sidewinder="SideWinder";

    public static NativeAlarmPlan Plan(AccountState account,NativeAlarmStation destination,double distanceLy)
    {
        var save=account.NativeSave is null?throw new NativeAlarmException(409,"no_save","The commander has no save to rescue."):NativeStationModel.Current(account);
        var active=account.NativeMissions?.Active??[];
        var removed=active.Where(mission=>mission.ServerAssigned is null).ToArray();
        var kept=active.Where(mission=>mission.ServerAssigned is not null).Select(mission=>(mission.MissionId,NativeServerMissions.Kind(mission))).ToArray();
        var cargo=save.Snapshot.Vessels.SelectMany(vessel=>vessel.Cargo).Where(NativeCargoDocuments.IsMission).Sum(row=>(long)row.Quantity);
        var ids=removed.Select(mission=>mission.MissionId).ToHashSet();
        var items=0;
        if(account.NativeProfile.OnFoot is not null)
            foreach(var lists in new[]{NativeOnFootLocker.Locker(account),NativeOnFootLocker.Backpack(account)})
                foreach(var name in NativeOnFootLocker.Lists)
                    items+=lists[name]?.AsArray().OfType<JsonObject>().Count(row=>ids.Contains(NativeOnFootLocker.Mission(row)))??0;
        var ship=StuckShip(save);
        var stored=ship is not null&&Movable(save,ship)
            ?(ship.Id,ship.Name,ship.Cargo.Where(row=>!NativeCargoDocuments.IsMission(row)).Sum(row=>(long)row.Quantity)):((uint,string,long)?)null;
        var reset=new List<string>();
        if(save.OnFoot is not null)reset.Add("onFoot");
        if(save.TaxiBooking is not null)reset.Add("taxi");
        if(save.Snapshot.CurrentVesselId!=save.Snapshot.ParentVesselId||ship is not null&&NativeLaunchbay.Entries(save,ship.Id).Any(entry=>entry.Deployed||entry.PlayerControlled))reset.Add("vehicle");
        if(account.NativeCombat.Death is not null)reset.Add("death");
        if(save.ShipSystemKey is not null)reset.Add("shipSystemKey");
        var floor=Math.Max(save.VesselIdHighWater,save.Snapshot.Vessels.Count==0?0:save.Snapshot.Vessels.Max(vessel=>vessel.Id));
        if(floor>=uint.MaxValue-1)throw new NativeAlarmException(409,"fleet_full","Native vessel identities are exhausted.");
        if(save.Snapshot.Vessels.Count(vessel=>vessel.ParentShipId is null)>=MaximumVessels)throw new NativeAlarmException(409,"fleet_full","The fleet is full; sell a ship first.");
        return new(destination,distanceLy,removed.Select(mission=>(mission.MissionId,mission.Offer.Family)).ToArray(),kept,cargo,
            removed.Sum(mission=>Math.Max(0,mission.Offer.PassengerCount)),items,stored,floor+1,reset);
    }

    /// <summary>The ship the commander is stuck with: the current ship, or the parent ship of a launched vehicle; null when there is none.</summary>
    internal static NativeShipSnapshot? StuckShip(NativeCommanderSave save)
    {
        var current=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId);
        if(current is {ParentShipId:{} parent})current=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==parent);
        return current is {ParentShipId:null}?current:null;
    }
    /// <summary>A destroyed or impounded ship stays where it is (only a rebuy or a release brings it back).</summary>
    private static bool Movable(NativeCommanderSave save,NativeShipSnapshot ship)=>ship.Alive&&!save.Impounds.ContainsKey(ship.Id);

    /// <summary>
    /// Applies <paramref name="plan"/> to <paramref name="account"/> (call inside a StateStore transaction): the candidate save is built and validated
    /// first (a refusal throws <see cref="NativeAlarmException"/> rescue_refused and nothing changed), then missions, the on-foot lists, a pending
    /// death and the save are changed. No family penalty hook runs.
    /// </summary>
    public static void Apply(AccountState account,NativeAlarmPlan plan)
    {
        var save=NativeStationModel.Current(account);
        var destination=plan.Destination;
        var system=destination.System&SystemMask;
        var frame=new NativeLocationStringValue(system|((ulong)destination.FrameBody!.Value<<55),new(0,0,0),new(0,0,0),false);
        var market=new NativeMarketLocation(destination.Market);
        var ship=StuckShip(save);
        // A launched vehicle hands over to its ship and every deployed vehicle is stowed (no rebuild charged): NativeResetToOrbit.Aboard.
        if(ship is not null)save=NativeResetToOrbit.Aboard(save,ship.Id);
        var moved=ship is not null&&Movable(save,ship)?ship.Id:(uint?)null;
        var vessels=save.Snapshot.Vessels.Select(vessel=>
        {
            var hold=vessel.Cargo.Any(NativeCargoDocuments.IsMission)?vessel.Cargo.Where(row=>!NativeCargoDocuments.IsMission(row)).ToArray():vessel.Cargo;
            var kept=ReferenceEquals(hold,vessel.Cargo)?vessel:vessel with{Cargo=hold};
            return vessel.Id==moved?kept with{Location=frame,MarketLocation=market,LastLocation=vessel.Location,LastMarketLocation=vessel.MarketLocation}:kept;
        }).ToList();
        var id=plan.SidewinderId;
        if(vessels.Any(vessel=>vessel.Id==id))throw new NativeAlarmException(409,"rescue_refused","The new vessel identity is already in use.");
        var profile=save.Profile with{CurrentSystem=system,CurrentSystemKey=NativeSystemKeys.Text(system)};
        var (sidewinder,catalogue)=GiftSidewinder(save,id,profile,frame,market);
        vessels.Add(sidewinder);
        var candidate=save with
        {
            Snapshot=save.Snapshot with{Alive=true,CurrentVesselId=id,ParentVesselId=id,Location=frame,Vessels=vessels},
            Catalogue=catalogue,
            Profile=profile,
            SystemMetadata=save.SystemMetadata?.Address==system?save.SystemMetadata:null,
            ShipSystemKey=null,OnFoot=null,TaxiBooking=null,VesselIdHighWater=id,
            ShipTransits=moved is {} transit?save.ShipTransits.Where(pair=>pair.Key!=transit).ToDictionary():save.ShipTransits,
            UploadState=save.UploadState is {} upload?upload with{NearPlanet=false,VesselExtras=moved is {} stored?NotLanded(upload.VesselExtras,stored):upload.VesselExtras}:null
        };
        // Validated before the account is touched: StateStore validates every save on load, one bad save would block the workspace.
        try{NativeStationModel.Validate(account,candidate);}
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {throw new NativeAlarmException(409,"rescue_refused","The rescued save failed validation; nothing was changed. "+error.Message);}
        var removed=plan.Missions.Select(mission=>mission.Id).ToHashSet();
        account.NativeMissions.Active.RemoveAll(mission=>removed.Contains(mission.MissionId)&&mission.ServerAssigned is null);
        // Ship-locker and backpack rows of the removed missions (a row of a mission no longer held is stale, OWNER RULE 2026-11-22); other items stay.
        NativeOnFootLocker.Prune(account,"alarm");
        account.NativeCombat.Death=null;
        NativeStationModel.Commit(account,candidate);
    }

    /// <summary>A free starter Sidewinder docked at <paramref name="market"/> and the save's catalogue with its definitions added; also the free
    /// resurrect option (NativeCombatServices.FreeShip). The save's own catalogue rules: a module it already names keeps the id it has there (an imported
    /// save lists the voice pack under its catalogue id, the starter fit under 0), and the ship carries exactly the slots of the save's own SideWinder
    /// definition when it has one (a ship-layout mod adds slots). A slot the starter does not know gets the slot's default module, else stays empty and is
    /// no longer required, as outfitting does.</summary>
    internal static (NativeShipSnapshot Ship,NativeSavegameCatalogue Catalogue) GiftSidewinder(NativeCommanderSave save,uint id,NativeFullSavegameProfile profile,
        NativeLocationStringValue frame,NativeMarketLocation market)
    {
        // Only the new vessel and its catalogue rows are taken from the factory save (commander id 1 is a placeholder the factory requires).
        var gift=NativeSidewinderSaveFactory.Create(1,id,save.Snapshot.Credits,profile,frame);
        var ship=gift.Snapshot.Vessels.Single();
        var starter=ship.Modules.Concat(ship.FixedModules).Where(slot=>slot.Module is not null).ToDictionary(slot=>slot.Name,slot=>slot.Module!,StringComparer.Ordinal);
        // The fixed parts (cockpit, hatch) of a hull the starter does not describe are those of an owned ship of the type.
        var owned=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Name==Sidewinder&&vessel.ParentShipId is null)?.FixedModules??[];
        var hull=save.Catalogue.Ships.FirstOrDefault(definition=>definition.Name==Sidewinder)??gift.Catalogue.Ships.Single();
        var modules=save.Catalogue.Modules.ToList();
        NativeModuleDefinition Known(uint moduleId,string name)
        {
            // A price list may spell the name in another case (Int_SupercruiseAssist): the same module, not one more without an id.
            if((modules.FirstOrDefault(value=>!value.MercVariant&&value.Name==name)
                ??modules.FirstOrDefault(value=>!value.MercVariant&&value.Name.Equals(name,StringComparison.OrdinalIgnoreCase))) is {} known)return known;
            // An id the catalogue gives to another module cannot be used twice: the module is then listed without one.
            var added=new NativeModuleDefinition(moduleId!=0&&modules.Any(value=>value.Id==moduleId)?0:moduleId,name);
            modules.Add(added);return added;
        }
        (NativeSlotDefinition Definition,NativeSlotSnapshot Slot) Fill(NativeSlotDefinition definition,bool fixedSlot)
        {
            var wanted=starter.TryGetValue(definition.Name,out var part)?Known(part.Id,part.Name):null;
            // A module without an id is only valid where the slot names it as its default (fixed slots excepted).
            if(wanted is {Id:0}&&!fixedSlot&&definition.ResourceDefaultName!=wanted.Name)
            {
                if(definition.ResourceDefaultName is null)definition=definition with{ResourceDefaultName=wanted.Name};else wanted=null;
            }
            if(wanted is null&&definition.ResourceDefaultName is {} standard)wanted=Known(0,standard);
            if(wanted is null&&fixedSlot&&owned.FirstOrDefault(slot=>slot.Name==definition.Name)?.Module is {} template)wanted=Known(template.Id,template.Name);
            return wanted is null
                ?(definition with{RequiredModule=false},new(definition.Name,null))
                :(definition,new(definition.Name,new(){Id=wanted.Id,Name=wanted.Name,Value=0,Excess=0,On=true,Priority=0,HealthMillion=1_000_000,Free=true}));
        }
        var ordinary=hull.Modules.Select(slot=>Fill(slot,false)).ToArray();var built=hull.FixedModules.Select(slot=>Fill(slot,true)).ToArray();
        hull=hull with{Modules=ordinary.Select(row=>row.Definition).ToArray(),FixedModules=built.Select(row=>row.Definition).ToArray()};
        return (ship with{MarketLocation=market,LastMarketLocation=market,Modules=ordinary.Select(row=>row.Slot).ToArray(),FixedModules=built.Select(row=>row.Slot).ToArray()},
            save.Catalogue with{Modules=modules,Ships=[..save.Catalogue.Ships.Where(definition=>definition.Name!=Sidewinder),hull]});
    }

    /// <summary>The stored ship's upload extras without "landed" (the savegame would otherwise show the ship now docked at the station as landed).</summary>
    internal static IReadOnlyDictionary<uint,System.Text.Json.JsonElement> NotLanded(IReadOnlyDictionary<uint,System.Text.Json.JsonElement> extras,uint ship)
    {
        if(!extras.TryGetValue(ship,out var held)||held.ValueKind!=System.Text.Json.JsonValueKind.Object||!held.TryGetProperty("landed",out _))return extras;
        var copy=JsonNode.Parse(held.GetRawText())!.AsObject();copy.Remove("landed");
        var result=extras.ToDictionary();result[ship]=System.Text.Json.JsonSerializer.SerializeToElement(copy,Wire.Json);
        return result;
    }

    /// <summary>The JSON reply of the rescue route (docs/ALARM-MODE.md section 5).</summary>
    public static JsonObject Reply(NativeAlarmPlan plan,bool dryRun,bool changed,string? requestId,string? backup)
    {
        var destination=plan.Destination;
        var missions=new JsonArray();
        foreach(var (id,family) in plan.Missions)missions.Add(new JsonObject{["missionId"]=id,["family"]=family});
        var kept=new JsonArray();
        foreach(var (id,kind) in plan.KeptServerMissions)kept.Add(new JsonObject{["missionId"]=id,["kind"]=kind});
        var reset=new JsonArray();
        foreach(var item in plan.Reset)reset.Add(item);
        return new JsonObject
        {
            ["schema"]=1,["dryRun"]=dryRun,["changed"]=changed,["replayed"]=false,["requestId"]=requestId,
            ["destination"]=new JsonObject{["systemAddress"]=destination.System,["systemName"]=destination.SystemName,["marketId"]=destination.Market,
                ["stationName"]=destination.StationName,["stationType"]=destination.StationType,["distanceLy"]=Math.Round(plan.DistanceLy,2)},
            ["missions"]=missions,["keptServerMissions"]=kept,["missionCargoUnits"]=plan.MissionCargoUnits,["passengers"]=plan.Passengers,
            ["missionItems"]=plan.MissionItems,
            ["storedShip"]=plan.StoredShip is {} ship?new JsonObject{["vesselId"]=ship.Id,["type"]=ship.Type,["cargoUnits"]=ship.CargoUnits}:null,
            ["sidewinder"]=new JsonObject{["vesselId"]=plan.SidewinderId},["reset"]=reset,["backup"]=backup
        };
    }

    /// <summary>One diagnostics row per executed rescue: the account id and counts only, never names or credentials.</summary>
    internal static void Log(string account,NativeAlarmPlan plan,string backup)=>
        OfflineDiagnostics.Current?.Write("info","business.alarm","alarm.rescue.executed","Alarm mode rescued the commander to the nearest reliable station.",
            new Dictionary<string,string?>
            {
                ["account"]=account,["system"]=plan.Destination.System.ToString(CultureInfo.InvariantCulture),
                ["market"]=plan.Destination.Market.ToString(CultureInfo.InvariantCulture),
                ["distanceLy"]=plan.DistanceLy.ToString("0.00",CultureInfo.InvariantCulture),
                ["missions"]=plan.Missions.Count.ToString(CultureInfo.InvariantCulture),["keptServerMissions"]=plan.KeptServerMissions.Count.ToString(CultureInfo.InvariantCulture),
                ["missionCargoUnits"]=plan.MissionCargoUnits.ToString(CultureInfo.InvariantCulture),["missionItems"]=plan.MissionItems.ToString(CultureInfo.InvariantCulture),
                ["storedShip"]=plan.StoredShip?.Id.ToString(CultureInfo.InvariantCulture),["sidewinder"]=plan.SidewinderId.ToString(CultureInfo.InvariantCulture),
                ["reset"]=string.Join(",",plan.Reset),["backup"]=backup
            });
}
