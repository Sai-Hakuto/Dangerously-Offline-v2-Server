using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Sightseeing: VIP passengers who want to visit one to four tourist beacons and then return to the giver, on the passenger lounge
/// (category 37, short name "PassengerSightSeeing"). Template 80097 is built from its own official run (capture full-20261107-105116,
/// Mission_Sightseeing_Criminal_CIVILWAR, accept → two stops → return → turn-in with the material option; SPACE-MISSIONS-STATUS.md section 10);
/// the conflict template 80098 has offers only and follows the 80097 graph (INFERRED, <see cref="NativeMissionFamily.InferredFrom"/>).
/// <para>EVIDENCE state graph (every RPC85/RPC86 pair and RPC90 map of the run):</para>
/// <list type="bullet">
/// <item>0 (travel): Timeout#0 t0 = the expiry (1,0,0); Timeout#19 t1 and Timeout#4 t5 = re-arm time + 300 / + 420 s (1,1,0; t1 fired once
/// while docked and changed nothing); PlayerReceiveDamageThreshold#33 t2; PlayerCommittedCrime#34 t3; PlayerScanned#2 t4; panel#6 t6;
/// TouristBeaconInterrogated#28 t7 (the current stop's bodysiteId, issued only to a ship listener in a stop system); Timeout#38 t8 (time 0: the
/// client fires it on every new ship listener and the reply re-arms t1/t5); PlayerDies#41 t9; AcquireBodyData#48 t10 (the current stop's body
/// address and "not yet acquired", issued only in the current stop's system); PlayerArrivedInSystem2#60 t11 (the passenger ThargoidWar constant).</item>
/// <item>The en-route refresh: on entering the stop system the client fires t10 with context bodyName/bodyAddress → 62 [NavBeaconInbox#47 t0,
/// InstantProgress#51 t1, panel#6 t2, PlayerScanned#2 t3, PlayerDies#41 t4, Arrived#60 t5]; the client fires t1 → 0, the panel now names the body
/// ("name,address") and AcquireBodyData carries "acquired".</item>
/// <item>The stop advance: scanning the beacon fires t7 (with the scannable/scan PUT) → 34 [InstantProgress#51 t0, LocationVisitedGoToNextInbox_001#32
/// t1, panel#6 t2 (already the next stop), PlayerScanned, PlayerDies, Arrived]; t0 → 0 at the next stop (body cleared). No accept/decline, no reward
/// change.</item>
/// <item>The last stop: t7 → 32 [LocationVisitedGoHome_001#29 t0, ObjectiveCompleteVoiceNotification#42 t1, the return panel#30 t2 (GOTO_STATION
/// the giver, REWARD_OPTIONAL, the giver system and market listed), PlayerScanned, PlayerDies, Arrived]; t1 → 33 (journal MissionRedirected to the
/// giver) [panel#30 t0, Timeout#0 t2, PlayerDies#41 t3, Crime#34 t4, Damage#33 t5, Scanned#2 t6, Arrived#60 t7] plus VisitStation#31 t1 on the
/// giver station listener (second string Template + "_Mission_PassengerCollectRewards").</item>
/// <item>Turn-in: RPC85 33/t1 on the station listener with RewardChoice → RPC87 h148 2, the option's credits, only the giver faction (u8 1, the
/// option's reputation and influence, no summary), the cabin list left and the ship's modules XML, b168 false, b169 true; the material option
/// answered u70 1 with S50 "&lt;Mat&gt;,&lt;qty&gt;;" (the shared material grant path). The wish-list commodity (#CommodityName) is not paid.</item>
/// </list>
/// <para>INFERRED (never fired in the run): Timeout t0 and PlayerDies fail (the passenger rule), Arrived fails (the passenger ThargoidWar rule),
/// PlayerScanned, PlayerCommittedCrime, PlayerReceiveDamageThreshold and the inbox objectives change nothing (wanted VIPs were never scanned or
/// interdicted: nothing is invented for them); abandon and failure penalise the giver only. POLICY: stop selection, offer generation and rewards
/// (see <see cref="Generate"/>).</para>
/// </summary>
internal class NativeSightseeingFamily(bool conflict):NativePassengerFamily
{
    /// <summary>Its own tour price: no far-star bonus, no planetary premium.</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>1.0;
    internal const int Pass=12,MaximumStops=4;
    internal const uint Acquired=62,Visited=34,LastVisited=32,Return=33;
    internal const string Beacon="TouristBeaconInterrogated",Acquire="AcquireBodyData",Instant="InstantProgress",Voice="ObjectiveCompleteVoiceNotification",
        Scanned="PlayerScanned",Crime="PlayerCommittedCrime",Damage="PlayerReceiveDamageThreshold";
    /// <summary>EVIDENCE: the captured re-armed timers t1 and t5 sit 120 s apart; INFERRED (capture clock offset 108 s): + 300 and + 420 s after the re-arm.</summary>
    internal const long TimerOneSeconds=300,TimerFiveSeconds=420;
    /// <summary>POLICY: a beacon is a stop candidate up to this distance from the giver's system (official stops 15.7..500 ly, first stops 15.7..99 ly).</summary>
    internal const double MaximumStopLy=150;
    /// <summary>POLICY (sightseeing catalogue): a famous beacon (fame at least <see cref="FamousFame"/>) draws tourists from up to this distance.</summary>
    internal const double FamousStopLy=300;
    internal const int FamousFame=7;
    /// <summary>POLICY: the #Reward bonus per fame point above 1 of every stop of the tour, and its cap (the best-paying passenger jobs, owner 2026-11-18).</summary>
    internal const double FameBonus=0.05,MaximumFameFactor=2.0;
    /// <summary>EVIDENCE (129 official offers): PlayerReceiveDamageThreshold u32 (0.75f).</summary>
    internal const uint DamageThreshold=1061158912;

    /// <summary>A sightseeing name variant: suffix (template "Mission_Sightseeing" + suffix), passenger type, cabin classes with their official offer
    /// counts, and how many of its official offers carried wanted passengers (record tail "+1+1") out of all of them.</summary>
    internal sealed record SightseeingVariant(string Name,string Type,(int Class,int Weight)[] Classes,int Wanted,int Offers);
    internal static SightseeingVariant V(string suffix,string type,int wanted,int offers,params (int Class,int Weight)[] classes)=>
        new("Mission_Sightseeing"+(suffix.Length>0?"_"+suffix:""),type,classes,wanted,offers);
    /// <summary>The base variant for every giver (EVIDENCE: 79 of the 83 base offers carried Tourists in class-1 cabins, 3 of them wanted; POLICY: never
    /// wanted, the others' passenger types are not drawn).</summary>
    internal static readonly SightseeingVariant BaseVariant=V("","Tourist",0,1,(1,1));
    /// <summary>EVIDENCE per template (official boards 2026-11-05 and 2026-11-07, 129 offers): the state names each template offered, their passenger
    /// types, cabin classes and wanted counts. Every name has the complete client localisation set (build 334925, 106 keys). POLICY: a giver whose pack
    /// state matches draws uniformly among the base variant and its state's names (as the VIP family).</summary>
    internal static readonly IReadOnlyDictionary<string,SightseeingVariant[]> NormalStates=new Dictionary<string,SightseeingVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Boom"]=[V("CEO_BOOM","Business",0,3,(3,2),(4,1)),V("Criminal_BOOM","Criminal",1,1,(1,1))],
        ["Expansion"]=[V("CEO_EXPANSION","Business",0,3,(3,2),(2,1)),V("Explorer_EXPANSION","Explorer",0,2,(4,1),(3,1)),V("Tourist_EXPANSION","Tourist",1,2,(4,1),(1,1))],
        ["War"]=[V("General_WAR","Soldier",0,4,(3,2),(4,1),(2,1)),V("Terrorist_WAR","Terrorist",3,3,(1,1))],
        ["CivilWar"]=[V("Criminal_CIVILWAR","Criminal",1,1,(2,1)),V("Doctor_CIVILWAR","Medical",0,1,(2,1)),V("Terrorist_CIVILWAR","Terrorist",1,1,(1,1))],
        ["Election"]=[V("Celebrity_ELECTION","MinorCelebrity",0,1,(4,1)),V("Tourist_ELECTION","Tourist",0,2,(1,1)),V("Whistleblower_ELECTION","PoliticalPrisoner",1,1,(1,1))],
    };
    internal static readonly IReadOnlyDictionary<string,SightseeingVariant[]> ConflictStates=new Dictionary<string,SightseeingVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Boom"]=[V("CEO_BOOM","Business",0,1,(3,1)),V("Criminal_BOOM","Criminal",1,1,(1,1)),V("Tourist_BOOM","Tourist",0,1,(2,1))],
        ["Expansion"]=[V("CEO_EXPANSION","Business",1,3,(2,1)),V("Explorer_EXPANSION","Explorer",0,4,(2,2),(1,1),(4,1))],
        ["War"]=[V("Doctor_WAR","Medical",1,3,(2,2),(3,1)),V("General_WAR","Soldier",0,2,(1,1),(2,1)),V("Scientist_WAR","Scientist",2,3,(1,1))],
        ["Election"]=[V("Celebrity_ELECTION","MinorCelebrity",0,1,(4,1)),V("Tourist_ELECTION","Tourist",0,1,(3,1)),V("Whistleblower_ELECTION","PoliticalPrisoner",1,1,(2,1))],
    };
    /// <summary>EVIDENCE: the VIP traits (type 56) by passenger type, in the official order (every one of the 129 offers).</summary>
    internal static readonly IReadOnlyDictionary<string,string[]> Traits=new Dictionary<string,string[]>(StringComparer.Ordinal)
    {
        ["Tourist"]=["Cowardly","Indifferent","LVT","Carefree","Demanding"],["Criminal"]=["Stoic","Indifferent","LVT","Secretive","Criminal"],
        ["Business"]=["Cowardly","Impatient","HVT","Carefree","Demanding"],["MinorCelebrity"]=["Cowardly","Impatient","HVT","Secretive","Carefree","Demanding"],
        ["Medical"]=["Stoic","Impatient","LVT","Lawful"],["Explorer"]=["Cowardly","Indifferent","LVT","Secretive","Carefree"],
        ["Soldier"]=["Stoic","Impatient","HVT","Secretive","Lawful"],["Scientist"]=["Cowardly","Indifferent","LVT","Secretive","Carefree"],
        ["Terrorist"]=["Stoic","Impatient","LVT","Secretive","Criminal"],["PoliticalPrisoner"]=["Cowardly","Indifferent","HVT","Secretive","Criminal"],
    };
    /// <summary>EVIDENCE: the number of stops per offer (1, 2, 3, 4) per template.</summary>
    internal static readonly int[] NormalStopWeights=[18,32,23,6],ConflictStopWeights=[10,18,15,7];
    /// <summary>EVIDENCE: the wish-list commodities (#CommodityName) with their offer counts; quantity 1..3 (46/44/39 offers).</summary>
    internal static readonly (string Name,int Weight)[] Wishes=
    [
        ("Clothing",44),("DomesticAppliances",25),("ConsumerTechnology",19),("EvacuationShelter",5),("BasicMedicines",3),("NonLethalWeapons",3),("Coffee",3),
        ("Tobacco",3),("Tea",2),("FruitAndVegetables",2),("Animalmeat",2),("AdvancedMedicines",2),("Beer",2),("Explosives",2),("Algae",2),("Wine",2),
        ("Liquor",1),("ReactiveArmour",1),("BattleWeapons",1),("BasicNarcotics",1),("FoodCartridges",1),("Grain",1),("ProgenitorCells",1),("Landmines",1),
    ];

    public override string Key=>conflict?"SightseeingConflict":"Sightseeing";
    /// <summary>Its own graph ends at the giver (beacon stops): the war only clears its fail mask (docs/TW-WAR-BOARDS-SPEC.md 16.3).</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    public override string Template=>"Mission_Sightseeing";
    public override ulong TemplateId=>conflict?80098UL:80097UL;
    public override uint Category=>37;
    public override string ShortName=>"PassengerSightSeeing";
    public override int BoardPass=>Pass;
    /// <summary>80097: its own official run (no analogue); 80098: offers only, the 80097 graph.</summary>
    public override string? InferredFrom=>conflict?"Sightseeing":null;
    /// <summary>EVIDENCE: RPC84 lists the giver station (empty) then the ship.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>EVIDENCE: an RPC85 naming the giver station gets it back in RPC86, with an empty list.</summary>
    public override bool ProgressListsGiverStation=>true;
    /// <summary>POLICY: an opt-in family stays out of the engineer invite rotation (the rotation of the served families is unchanged).</summary>
    public override bool EngineerInvite=>false;
    /// <summary>EVIDENCE: every RPC86 and the RPC87 carried b168 false, b169 true (cabin class 2).</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(false,true);
    protected override PassengerVariant[] VariantTable=>[new(BaseVariant.Name,BaseVariant.Type,1,2,8,true,NativeMissionServices.InteractionUp,false,true)];
    protected virtual IReadOnlyDictionary<string,SightseeingVariant[]> States=>conflict?ConflictStates:NormalStates;
    internal virtual SightseeingVariant[] VariantsOf(string state)=>States.TryGetValue(state,out var extra)?[BaseVariant,..extra]:[BaseVariant];
    internal SightseeingVariant SightseeingVariantOf(NativeMissionOffer offer)=>States.Values.SelectMany(value=>value).FirstOrDefault(value=>value.Name==offer.Variant)??BaseVariant;
    protected override string RecordTail(NativeMissionOffer offer)=>offer.PassengerWanted?"+1+1":"+1+0";
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant.Length>0?offer.Variant:Template;

    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,33,2,Damage,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,34,3,Crime,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,2,4,Scanned,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,4,5,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,6,6,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,28,7,Beacon,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,38,8,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,41,9,PlayerDies,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,48,10,Acquire,NativeMissionTransition.Progress,0,Acquired),
        new(NativeMissionListener.Ship,60,11,Arrived,NativeMissionTransition.Fail),
        // 62: the body of the stop acquired (NavBeaconInbox), back to 0 on InstantProgress
        new(NativeMissionListener.Ship,47,0,Inbox,NativeMissionTransition.Progress,Acquired),
        new(NativeMissionListener.Ship,51,1,Instant,NativeMissionTransition.Progress,Acquired,0),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Acquired),
        new(NativeMissionListener.Ship,2,3,Scanned,NativeMissionTransition.Progress,Acquired),
        new(NativeMissionListener.Ship,41,4,PlayerDies,NativeMissionTransition.Fail,Acquired),
        new(NativeMissionListener.Ship,60,5,Arrived,NativeMissionTransition.Fail,Acquired),
        // 34: a stop visited, more to go; back to 0 at the next stop on InstantProgress
        new(NativeMissionListener.Ship,51,0,Instant,NativeMissionTransition.Progress,Visited,0),
        new(NativeMissionListener.Ship,32,1,Inbox,NativeMissionTransition.Progress,Visited),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Visited),
        new(NativeMissionListener.Ship,2,3,Scanned,NativeMissionTransition.Progress,Visited),
        new(NativeMissionListener.Ship,41,4,PlayerDies,NativeMissionTransition.Fail,Visited),
        new(NativeMissionListener.Ship,60,5,Arrived,NativeMissionTransition.Fail,Visited),
        // 32: the last stop visited; the voice notification redirects to the giver
        new(NativeMissionListener.Ship,29,0,Inbox,NativeMissionTransition.Progress,LastVisited),
        new(NativeMissionListener.Ship,42,1,Voice,NativeMissionTransition.Progress,LastVisited,Return),
        new(NativeMissionListener.Ship,30,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,LastVisited),
        new(NativeMissionListener.Ship,2,3,Scanned,NativeMissionTransition.Progress,LastVisited),
        new(NativeMissionListener.Ship,41,4,PlayerDies,NativeMissionTransition.Fail,LastVisited),
        new(NativeMissionListener.Ship,60,5,Arrived,NativeMissionTransition.Fail,LastVisited),
        // 33: return to the giver; the turn-in at the giver station
        new(NativeMissionListener.Ship,30,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.GiverStation,31,1,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,0,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,41,3,PlayerDies,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,34,4,Crime,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,33,5,Damage,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,2,6,Scanned,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,60,7,Arrived,NativeMissionTransition.Fail,Return),
    ];

    // ---------------------------------------------------------------- stops
    private static NativeTouristStop? Current(NativeMission mission)=>mission.Offer.Stops is {Count:>0} stops?stops[Math.Clamp(mission.Stop,0,stops.Count-1)]:null;
    private static bool InSystem(string listener,ulong system)=>
        NativeAssassinateFamily.ListenerSystem(listener) is {} at&&(at&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask);
    /// <summary>EVIDENCE: TouristBeaconInterrogated was issued to every ship listener in a stop system (also in the first stop's system right after the
    /// advance, with the next stop's beacon) and to none elsewhere; AcquireBodyData only in the current stop's system.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>(spec.State,spec.Class) switch
    {
        (0,Beacon)=>mission.Offer.Stops?.Any(stop=>InSystem(listener,stop.System))==true,
        (0,Acquire)=>Current(mission) is {} stop&&InSystem(listener,stop.System),
        _=>true,
    };
    /// <summary>The passengers must be aboard, as for every passenger family; the turn-in is at the giver (<see cref="NativeMissionFamily.TurnInTarget"/>).</summary>
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.GiverMarket,mission.Offer.GiverSystem);
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        if(mission.Offer.Stops is not {Count:>0} stops)return "MissionNotAvailable";
        if(base.Accepting(account,ledger,mission,accept,now) is {} refused)return refused;
        mission.Stop=0;mission.BodyName=null;mission.BodyAddress=stops[0].Body;
        return null;
    }
    /// <summary>The captured steps (class summary). A beacon or body report from a ship listener outside the current stop's system changes nothing
    /// (POLICY: the client cannot have scanned that stop's beacon there).</summary>
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        var stops=mission.Offer.Stops;
        switch((mission.State,spec.Class,spec.Transition))
        {
            case (0,EdServerMissionObjectiveCodec.Timeout,8):mission.TimerBase=now;return;
            case (0,Acquire,_):
            {
                if(Current(mission) is not {} stop||!InSystem(listener,stop.System))return;
                var name=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyName"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
                mission.BodyName=name is {Length:>0 and <=128}&&!name.Any(char.IsControl)&&!name.Contains(',')?name:stop.SystemName;
                mission.BodyAddress=stop.Body;mission.State=Acquired;
                return;
            }
            case (0,Beacon,_):
                if(stops is null||Current(mission) is not {} at||!InSystem(listener,at.System))return;
                if(mission.Stop+1<stops.Count){mission.Stop++;mission.State=Visited;}else mission.State=LastVisited;
                return;
            case (Visited,Instant,_):
                mission.BodyName=null;mission.BodyAddress=Current(mission)?.Body??0;mission.State=0;
                return;
        }
        if(spec.Next is {} next)mission.State=next;
    }

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// The stop candidates of a board: every served tourist beacon (<see cref="INativeMissionWorld.TouristBeacons"/>) outside the giver's system within
    /// <see cref="MaximumStopLy"/> (<see cref="FamousStopLy"/> for a beacon of fame <see cref="FamousFame"/> or more) by indexed or surveyed coordinates
    /// (no pack shard is read), outside the permit-locked systems (<see cref="NativeSightseeingCatalogue.PermitSystems"/>, EVIDENCE), whose arrival body
    /// is a body of its system, and whose name the commander's game can read
    /// (<see cref="NativeMissionDisplay.TouristSiteName(INativeMissionWorld?,ulong,ulong,string)"/>; the stop keeps the captured name, the served texts
    /// resolve it per call). Each candidate carries its catalogue fame and coordinates for the route planner (not stored). POLICY.
    /// </summary>
    /// <param name="budget">The read budget of the board build or the warm-up (<see cref="NativeBoardBudget"/>; only cold checks count against it); a beacon
    /// whose served-document check is skipped is no stop. Null (direct callers): every check is made.</param>
    internal static List<NativeTouristStop> Prospects(INativeMissionWorld world,SystemEconomy here)
    {
        var beacons=world.TouristBeacons();
        if(beacons.Count==0||(here.Coords??world.Coordinates(here.Address)) is not {} origin)return [];
        var catalogue=NativeSightseeingCatalogue.Bundled;
        var prospects=new List<NativeTouristStop>();
        foreach(var beacon in beacons.OrderBy(value=>value.System).ThenBy(value=>value.Site))
        {
            var system=beacon.System&FactionIdentity.SystemMask;
            if(system==(here.Address&FactionIdentity.SystemMask)||beacon.Site==0||(beacon.Body&FactionIdentity.SystemMask)!=system||beacon.Body>>55==0
                ||beacon.Name is not {Length:>0 and <=128}||beacon.SystemName is not {Length:>0 and <=128}
                // EVIDENCE: no official tour ever stopped in a permit-locked system (NativeSightseeingCatalogue.PermitSystems).
                ||catalogue.PermitLocked(beacon.SystemName)
                // A beacon the commander's game cannot read (English, Cyrillic captured name, no label and no catalogue name) is no stop (NativeMissionDisplay).
                ||NativeMissionDisplay.TouristSiteName(world,beacon.System,beacon.Site,beacon.Name) is null
                ||(world.Coordinates(system)??beacon.SurveyCoords) is not {} at)continue;
            var ly=Math.Round(Math.Sqrt((at.X-origin.X)*(at.X-origin.X)+(at.Y-origin.Y)*(at.Y-origin.Y)+(at.Z-origin.Z)*(at.Z-origin.Z)),6);
            var fame=catalogue.Fame(beacon.Site,beacon.Name,beacon.SystemName,world.TouristTitle(beacon.System,beacon.Site,beacon.Name));
            if(ly>(fame>=FamousFame?FamousStopLy:MaximumStopLy)||!double.IsFinite(ly))continue;
            prospects.Add(new(){System=beacon.System,SystemName=beacon.SystemName,Site=beacon.Site,Name=beacon.Name,Body=beacon.Body,DistanceLy=ly,Fame=fame,At=at});
        }
        return prospects;
    }
    internal static IReadOnlyList<NativeTouristStop> Candidates(INativeMissionWorld world,SystemEconomy here,NativeBoardBudget? budget=null)
    {
        var prospects=Prospects(world,here);
        // Owner rule: only a beacon the system's served document really lists (a withheld one could never be scanned), with its served client-frame
        // body (INativeMissionWorld.ServedTouristBeacon, as the megaship targets). Checked last, as it may build the document (a pack shard parse when
        // cold). The checks run grouped by pack shard, so a cold board parses each shard once instead of once per address-order revisit (the process
        // pool keeps two shards; EVIDENCE TEST 2026-11-19: 19 parses for 9 shards, 52.8 s); the stops keep the address order above.
        var served=new NativeTouristBeacon?[prospects.Count];
        foreach(var index in Enumerable.Range(0,prospects.Count).OrderBy(index=>EconomyPack.ShardKey(prospects[index].System)).ThenBy(index=>index))
            if(budget?.Allows("stops",world.TouristDocumentCold(prospects[index].System))!=false)served[index]=world.ServedTouristBeacon(prospects[index].System,prospects[index].Site);
        var output=new List<NativeTouristStop>();
        for(var index=0;index<prospects.Count;index++)
        {
            var system=prospects[index].System&FactionIdentity.SystemMask;
            if(served[index] is not {} beacon||(beacon.Body&FactionIdentity.SystemMask)!=system||beacon.Body>>55==0)continue;
            prospects[index].Body=beacon.Body;output.Add(prospects[index]);
        }
        return output;
    }
    /// <summary>
    /// The systems whose served documents <see cref="Candidates"/> may read for a giver at <paramref name="origin"/>, grouped by pack shard: every beacon
    /// system within <see cref="FamousStopLy"/> by indexed or surveyed coordinates, outside <paramref name="here"/>. A superset (no fame, name or permit
    /// check: those may read the pack's labels), read by the board warm-up's preload outside the store so the documents then build from parsed systems.
    /// </summary>
    internal static IReadOnlyList<ulong> ReadSystems(INativeMissionWorld world,ulong here,(double X,double Y,double Z) origin)
    {
        var output=new List<ulong>();
        foreach(var beacon in world.TouristBeacons().Where(b=>b.Site!=0).DistinctBy(b=>b.System&FactionIdentity.SystemMask))
        {
            var system=beacon.System&FactionIdentity.SystemMask;
            if(system==0||system==(here&FactionIdentity.SystemMask)||(world.Coordinates(system)??beacon.SurveyCoords) is not {} at)continue;
            var ly=Math.Sqrt((at.X-origin.X)*(at.X-origin.X)+(at.Y-origin.Y)*(at.Y-origin.Y)+(at.Z-origin.Z)*(at.Z-origin.Z));
            if(ly<=FamousStopLy)output.Add(system);
        }
        return output.OrderBy(EconomyPack.ShardKey).ThenBy(system=>system).ToArray();
    }
    /// <summary>
    /// POLICY generation, one offer per giver: a variant of the giver's state (<see cref="VariantsOf"/>), 2..8 passengers (EVIDENCE range), a cabin class
    /// by the variant's weights, wanted by the variant's official share, 1..4 stops by the official weights (at most the candidate systems), then a hot
    /// route of that many systems (<see cref="NativeSightseeingRoutes.Plan"/>; fewer when no route of that size exists) drawn by its heat, and in each of
    /// its systems a beacon drawn by fame (one beacon per system, distinct systems, the route's visiting order), the exploration tier from the pooled
    /// histogram (<see cref="NativeMissionDifficulty"/>; reputation 0.66 + 0.33 × tier: EVIDENCE 129/129), the #Reward <see cref="TourReward"/> (the
    /// official fit times the route's fame factor), option 1 = #Reward + 10000 (80097, EVIDENCE 79/79) or 1.1 × #Reward + 10000 (80098, EVIDENCE 50/50),
    /// a wish-list commodity, and an expiry 9..17 h ahead (the official offers' range).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.TouristStops is not {Count:>0} pool)yield break;
        // No tour stop in a system under Thargoid attack (docs/MISSION-LOGIC-SPEC.md section 17); no war list: the pool unchanged.
        if(context.War is {Configured:true}&&pool.Any(stop=>!NativePassengerDestinationPolicy.TourStop(context,stop.System,stop.SystemName)))
        {
            pool=[..pool.Where(stop=>NativePassengerDestinationPolicy.TourStop(context,stop.System,stop.SystemName))];
            if(pool.Count==0)yield break;
        }
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var table=VariantsOf(GiverState(context,giver));
        var variant=table[Draw((uint)table.Length)];
        var count=2+(int)Draw(7);
        var cabinClass=Weighted(variant.Classes,Draw((uint)variant.Classes.Sum(value=>value.Weight)));
        var wanted=variant.Wanted>0&&Draw((uint)variant.Offers)<variant.Wanted;
        var systems=pool.Select(stop=>stop.System).Distinct().Count();
        var weights=conflict?ConflictStopWeights:NormalStopWeights;
        var stopCount=Math.Min(systems,1+Weighted(weights.Select((weight,index)=>(index,weight)).ToArray(),Draw((uint)weights.Sum())));
        // The stop draws run on their own sub-stream seeded by exactly the board draws the stops always took (two per stop: system and beacon, the
        // pre-catalogue rule), so the board stream after this offer, and every later pass, moves exactly as before whatever the route search does.
        var tour=new StopStream(Enumerable.Range(0,2*stopCount).SelectMany(_=>context.Random(4)).ToArray());
        // The hot routes of that size (fewer stops when none exists; one stop always has routes), drawn by heat.
        var routes=Enumerable.Range(1,stopCount).Reverse().Select(size=>NativeSightseeingRoutes.Plan(pool,size)).FirstOrDefault(found=>found.Count>0);
        if(routes is null)yield break;
        var route=Weighted(routes.Select(value=>(value,HeatWeight(value.Heat))).ToArray(),tour.Draw((uint)routes.Sum(value=>(long)HeatWeight(value.Heat))));
        var stops=new List<NativeTouristStop>();
        foreach(var at in route.Stops)
        {
            var beacons=pool.Where(stop=>stop.System==at.System).OrderBy(stop=>stop.Site).ToArray();
            var pick=Weighted(beacons.Select(stop=>(stop,Math.Max(1,stop.Fame))).ToArray(),tour.Draw((uint)beacons.Sum(stop=>Math.Max(1,stop.Fame))));
            stops.Add(new(){System=pick.System,SystemName=pick.SystemName,Site=pick.Site,Name=pick.Name,Body=pick.Body,DistanceLy=pick.DistanceLy,Fame=pick.Fame,At=pick.At});
        }
        var tier=NativeMissionDifficulty.ExplorationTier(BitConverter.ToUInt32(context.Random(4)));
        var wish=Weighted(Wishes,Draw((uint)Wishes.Sum(value=>value.Weight)));
        var quantity=1+(int)Draw(3);
        var expiry=context.Now+9*3600+Draw(8*3600);
        var reward=TourReward(count,cabinClass,tier,stops,conflict);
        var first=stops[0];
        yield return new()
        {
            Family=Key,Expiry=expiry,ListedUntil=0,BaseReward=reward,Options=SightseeingOptions(OptionOne(reward,conflict),Reputation(tier),context.Random),
            Variant=variant.Name,PassengerType=variant.Type,PassengerCount=count,CabinClass=cabinClass,PassengerSeed=1+Draw(3_000_000),PassengerWanted=wanted,
            CombatRank=tier,Stops=stops,WishCommodity=wish,WishQuantity=quantity,
            DestinationSystem=first.System,DestinationSystemName=first.SystemName,DistanceLy=first.DistanceLy,
        };
    }
    /// <summary>The stop draws' sub-stream: SplitMix64 seeded by the board bytes the stops consumed (deterministic per board seed, no shared state).</summary>
    internal sealed class StopStream(byte[] seed)
    {
        private ulong state=seed.Aggregate(0xCBF2_9CE4_8422_2325UL,(hash,value)=>(hash^value)*0x0000_0100_0000_01B3UL);
        internal uint Draw(uint bound)
        {
            state+=0x9E37_79B9_7F4A_7C15UL;
            var z=state;z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;z^=z>>31;
            return bound==0?0:(uint)(z%bound);
        }
    }
    private static T Weighted<T>((T Value,int Weight)[] rows,uint pick)
    {
        foreach(var (value,weight) in rows){if(pick<weight)return value;pick-=(uint)weight;}
        return rows[^1].Value;
    }
    /// <summary>The draw weight of a route: its heat in hundredths, at least 1.</summary>
    private static int HeatWeight(double heat)=>(int)Math.Clamp(Math.Round(heat*100),1,1_000_000);
    /// <summary>POLICY: 1 + <see cref="FameBonus"/> per fame point above 1 of each stop, at most <see cref="MaximumFameFactor"/> (a tour of plain visitor
    /// beacons pays the official fit; famous tours pay up to twice as much).</summary>
    internal static double FameFactor(IEnumerable<NativeTouristStop> stops)=>Math.Min(MaximumFameFactor,1+FameBonus*stops.Sum(stop=>Math.Max(0,stop.Fame-1)));
    /// <summary>The #Reward of a tour: the official fit <see cref="Reward"/> on the stops' distances from the giver (its calibration input) times
    /// <see cref="FameFactor"/>, rounded to 100 cr, at least 10000.</summary>
    internal static double TourReward(int count,int cabinClass,int tier,IReadOnlyList<NativeTouristStop> stops,bool conflict)=>
        Math.Max(10_000,Math.Round(Reward(count,cabinClass,tier,stops.Sum(stop=>stop.DistanceLy),Math.Max(1,stops.Count),conflict)*FameFactor(stops)/100)*100);
    /// <summary>EVIDENCE (129/129): the option-1 reputation and influence of exploration tier n.</summary>
    internal static double Reputation(int tier)=>Math.Round(0.66+0.33*Math.Clamp(tier,0,8),2);
    /// <summary>EVIDENCE: option 1 credits from #Reward (80097 + 10000; 80098 1.1 × + 10000).</summary>
    internal static double OptionOne(double reward,bool conflict)=>conflict?Math.Round(1.1*reward)+10_000:reward+10_000;
    /// <summary>POLICY fit of #Reward over 129 official offers (log least squares, residual ×0.68..×1.57), rounded to 100 cr: exp(9.5098 + 0.6 ln n +
    /// 0.1285 class + 0.2017 tier + 0.5305 ln(Σ stop ly) + 0.1083 stops + 0.0674 conflict).</summary>
    internal static double Reward(int count,int cabinClass,int tier,double totalLy,int stops,bool conflict)=>
        Math.Max(10_000,Math.Round(Math.Exp(9.5098+0.6*Math.Log(Math.Max(1,count))+0.1285*cabinClass+0.2017*tier+0.5305*Math.Log(Math.Max(1,totalLy))+0.1083*stops
            +(conflict?0.0674:0))/100)*100);
    /// <summary>
    /// The three options: option 1 credits (boosted), then two of {reputation boost, influence boost, commodity} in drawn order (the material option
    /// replaces one of them in the shared pipeline, NativeMissionRewards). EVIDENCE: a boost option pays option 1 − 100000 × boost (129/129, the
    /// captured turn-in included), at least 10000; the boost never takes the effect above 30 (2.97 + 27.03, 3.30 + 26.70, 1.98 + 28.02); a reputation
    /// and an influence option of one offer carry the same boost. POLICY: the uncapped boost is 0.45..0.99 × option 1 / 100000 (official 0.43..0.99).
    /// </summary>
    internal static List<NativeMissionOption> SightseeingOptions(double optionOne,double reputation,Func<int,byte[]> random)
    {
        uint Draw(uint bound)=>BitConverter.ToUInt32(random(4))%bound;
        var share=0.45+Draw(55)/100.0;
        var boost=Math.Round(Math.Max(0,Math.Min(30-reputation,share*optionOne/100_000)),6);
        var minor=Math.Max(10_000,Math.Round(optionOne-100_000*boost,6));
        var options=new List<NativeMissionOption>{new(){Credits=optionOne,Reputation=reputation,Influence=reputation,Boost=0}};
        int[] kinds=[1,2,3];
        var firstKind=kinds[Draw(3)];var rest=kinds.Where(kind=>kind!=firstKind).ToArray();var secondKind=rest[Draw(2)];
        foreach(var kind in new[]{firstKind,secondKind})
            options.Add(kind switch
            {
                1=>new(){Credits=minor,Reputation=Math.Round(reputation+boost,6),Influence=reputation,Boost=1},
                2=>new(){Credits=minor,Reputation=reputation,Influence=Math.Round(reputation+boost,6),Boost=2},
                _=>CommodityOption(optionOne,reputation,random),
            });
        return options;
    }
    private static NativeMissionOption CommodityOption(double optionOne,double reputation,Func<int,byte[]> random)
    {
        var (name,units)=RewardCommodity(optionOne,random);
        return new(){Credits=Math.Max(0,Math.Truncate(optionOne-units*NativeMissionCommodities.Mean(name))),Reputation=reputation,Influence=reputation,Boost=3,
            Commodity=name,CommodityQuantity=units};
    }
    /// <summary>Test mode: one VIP passenger, the first stop only, the test-mode expiry. POLICY (coordinator 2026-11-23, owner report "for a VIP mission it's
    /// somehow cheap"): test mode shortens the tour, not the pay, so the #Reward is <see cref="TourReward"/> of the tour as drawn (its passenger count and
    /// every stop) before the passengers and stops are cut; the options from the family's own rules (the same option draws as before).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context,passengers:true);
        var reward=TourReward(offer.PassengerCount,offer.CabinClass,offer.CombatRank,offer.Stops??[],conflict);
        offer.PassengerCount=NativeMissionTestMode.VipPassengers;
        if(offer.Stops is {Count:>1} stops)offer.Stops=[stops[0]];
        offer.BaseReward=reward;
        offer.Options=SightseeingOptions(OptionOne(reward,conflict),Reputation(offer.CombatRank),context.Random);
        return true;
    }
    /// <summary>EVIDENCE: TimeLimit (q38) 0 on all 129 official offers.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;

    // ---------------------------------------------------------------- offer text
    private const string Inner="$MISSIONUTIL_MULTIPLE_INNER_SEPARATOR;",Final="$MISSIONUTIL_MULTIPLE_FINAL_SEPARATOR;";
    /// <summary>EVIDENCE list form: "a", "a FINAL b", "a INNER b FINAL c".</summary>
    internal static string Join(IReadOnlyList<string> items)=>items.Count<=1?string.Concat(items):string.Join(Inner,items.Take(items.Count-1))+Final+items[^1];
    private static string Short(IReadOnlyList<string> items)=>items.Count<=1?"":$"|$MissionUtil_Contract_Multiple_Short:#firstEntry={items[0]}:#numberExtra={items.Count-1};";
    internal static IEnumerable<EdServerMissionParam> TraitParams(NativeMissionOffer offer)=>
        (Traits.TryGetValue(offer.PassengerType,out var traits)?traits:Traits["Tourist"]).Select(trait=>new EdServerMissionParam($"Mission_VipTrait_{trait}_short",$"Mission_VipTrait_{trait}",56,0));
    internal static EdServerMissionParam TimeLeftShown(long expiry)=>new("$MISSIONUTIL_CONTRACT_TIME_LEFT;",expiry.ToString(CultureInfo.InvariantCulture),5,1);
    /// <summary>EVIDENCE order (129/129 minus the optional 18/27/30 records, POLICY omitted): records 50/51/52, the wanted warning, the system list,
    /// the first system, the tourist-site list, time left, exploration rank, 55, route tip, traits, options, ThargoidWar tip.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var record=PassengerRecord(offer);var stops=offer.Stops??[];
        var systems=stops.Select(stop=>stop.SystemName).ToArray();var names=stops.Select(NativeMissionDisplay.TouristSiteName).ToArray();
        var list=Join(stops.Select(stop=>$"{stop.SystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(stop.DistanceLy)};)").ToArray())+Short(systems);
        return
        [
            new("",record,50,1),new("",record,51,1),new("",record,52,1),
            ..(offer.PassengerWanted?new EdServerMissionParam[]{new("","MissionUtil_Contract_Passenger_Wanted",41,1)}:[]),
            new("$MISSIONUTIL_CONTRACT_GOTO_System;",list,39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound((stops.FirstOrDefault()?.System??0).ToString(CultureInfo.InvariantCulture),stops.FirstOrDefault()?.SystemName??""),22,0),
            new("$MISSIONUTIL_CONTRACT_GOTO_TOURIST_SITE_LIST;",string.Join(", ",names)+Short(names),39,0),
            TimeLeftShown(offer.Expiry),NativeSalvageFamily.RequiredExplorationRank(offer.CombatRank),new("","1.000000",55,1),new("","Mission_Route_Tip",40,0),
            ..TraitParams(offer),..OptionParams(offer),new("","Mission_ThargoidWar_AvoidWarStates_Tip",40,0),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (129/129).</summary>
    public override string Variables(NativeMissionOffer offer)
    {
        // An offer always holds its stops (Generate); without them (a malformed record) the first-stop fields name the destination system.
        IReadOnlyList<NativeTouristStop> stops=offer.Stops is {Count:>0} held?held:[new(){System=offer.DestinationSystem,SystemName=offer.DestinationSystemName,Name=offer.DestinationSystemName}];
        return $":#passenger1Type=$MissionUtil_Passenger_Type_{offer.PassengerType}_VIP;:#passenger1Name=passengerNameSeed+{offer.PassengerSeed}+SeedEnd"
            +$":#passenger1Quantity={offer.PassengerCount}:#passenger1Cabin=$MissionUtil_Passenger_Cabin_Class{offer.CabinClass};"
            +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
            +$":#CommodityName=${offer.WishCommodity??"Clothing"}_Name;:#CommodityQuantity={Math.Max(1,offer.WishQuantity)}"
            +$":#DestinationStationSystemName={Join(stops.Select(stop=>stop.SystemName).ToArray())}:#Reward={F6(offer.BaseReward)}"
            +$":#TouristLocation01={Join(stops.Select(NativeMissionDisplay.TouristSiteName).ToArray())}:#TouristSystemName={Join(stops.Select(stop=>stop.SystemName).ToArray())}"+Contact(offer);
    }

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:
                return (spec.State,spec.Transition) switch
                {
                    (0,1)=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+TimerOneSeconds),3),
                    (0,5)=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+TimerFiveSeconds),3),
                    (0,8)=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
                    _=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry),1),
                };
            case Damage:return new EdServerMissionBitWriter().U32(DamageThreshold).ToBitField();
            case Crime:return new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Count(0).Count(0).U32(uint.MaxValue).Bool(false).Bool(true).ToBitField();
            case Scanned:return new EdServerMissionBitWriter().Bool(true).ToBitField();
            case Beacon:return new EdServerMissionBitWriter().U64(Current(mission)?.Site??0).ToBitField();
            case Acquire:return new EdServerMissionBitWriter().U64(Current(mission)?.Body??0).Bool(mission.BodyName is null).ToBitField();
            case PlayerDies or Instant or Voice:return new EdServerMissionBitWriter().ToBitField();
            case Arrived:
                return new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Bool(false).U64(ArrivalForbiddenStates).Text("_Passenger_InvalidSystem_ThargoidWar")
                    .Bool(true).Bool(true).U32(45).ToBitField();
            case Inbox:
            {
                var stop=Current(mission);
                return spec.Index switch
                {
                    47=>Mail(mission,47,template+"_NavBeaconInbox",[BodyParam(mission)]),
                    32=>Mail(mission,32,template+"_LocationVisitedGoToNextInbox_001",stop is null?[]:StopParams(stop)),
                    _=>Mail(mission,29,template+"_LocationVisitedGoHome_001",[]),
                };
            }
            case EdServerMissionObjectiveCodec.Panel:return spec.Index==30?ReturnPanel(mission,template):StopPanel(mission,template);
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=template,Objective=template+"_Mission_PassengerCollectRewards",Params=[..OptionParams(offer)],Kind=0,Category=Category,
                    StationFaction=offer.GiverFaction,ContactSeed=offer.Hash,Field10=mission.PassengerCode,Field11=offer.PassengerSeed,Field12=true,Field14=3,
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Sightseeing objective class is not served.");
        }
    }
    private static EdServerMissionParam BodyParam(NativeMission mission)=>
        new("$MissionUtil_Contract_BodyAddress;",$"{mission.BodyName??""},{mission.BodyAddress.ToString(CultureInfo.InvariantCulture)}",33,0);
    /// <summary>EVIDENCE: the stop records of the panel and the GoToNext inbox: "system:name" (22), GOTO_SYSTEM and GOTO_TOURIST_SITE (39).</summary>
    private static EdServerMissionParam[] StopParams(NativeTouristStop stop)=>
    [
        new("",$"{stop.System.ToString(CultureInfo.InvariantCulture)}:{stop.SystemName}",22,0),new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",stop.SystemName,39,0),
        new("$MISSIONUTIL_CONTRACT_GOTO_TOURIST_SITE;",NativeMissionDisplay.TouristSiteName(stop),39,0),
    ];
    internal static EdServerMissionParam Disgruntled=>new("$MissionUtil_Passenger_Disgruntled_State;",
        "$MissionUtil_Passenger_Disgruntled_State_Unchanged:#State=$MissionUtil_Passenger_Disgruntled_State_Happy;;",2,1);
    /// <summary>EVIDENCE panel#6 (states 0, 62, 34): records (flag 1), wanted warning, the current stop, time left, the passengers' mood (always
    /// "Happy": no disgruntlement is modelled), the running reward 0, traits, the body, options; no system or market list.</summary>
    private EdServerMissionBitField StopPanel(NativeMission mission,string template)
    {
        var offer=mission.Offer;var record=PassengerRecord(offer);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,
            Params=
            [
                new("",record,50,1),new("",record,58,1),new("",record,53,1),
                ..(offer.PassengerWanted?new EdServerMissionParam[]{new("","MissionUtil_Contract_Passenger_Wanted",41,1)}:[]),
                ..(Current(mission) is {} stop?StopParams(stop):[]),
                TimeLeftShown(offer.Expiry),Disgruntled,new("$MISSIONUTIL_CONTRACT_REWARD;","0.000000",3,1),..TraitParams(offer),BodyParam(mission),..OptionParams(offer),
            ],
        });
    }
    /// <summary>EVIDENCE panel#30 (states 32, 33): records and wanted warning (flag 0), GOTO_STATION the giver (captured at a megaship giver with this
    /// key), the giver market and system, time left, mood, REWARD_OPTIONAL 0, traits, options; systems [giver, giver], markets [giver].</summary>
    private EdServerMissionBitField ReturnPanel(NativeMission mission,string template)
    {
        var offer=mission.Offer;var record=PassengerRecord(offer);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,Description=template+"_Mission_PassengerCollectRewards_description",
            Params=
            [
                new("",record,50,0),new("",record,58,0),new("",record,53,0),
                ..(offer.PassengerWanted?new EdServerMissionParam[]{new("","MissionUtil_Contract_Passenger_Wanted",41,0)}:[]),
                new(ReturnKey(offer),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
                new("",$"{offer.GiverMarket.ToString(CultureInfo.InvariantCulture)}:{offer.GiverMarketName}",23,0),new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                new("",$"{offer.GiverSystem.ToString(CultureInfo.InvariantCulture)}:{offer.GiverSystemName}",22,0),
                TimeLeftShown(offer.Expiry),Disgruntled,new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),..TraitParams(offer),..OptionParams(offer),
            ],
            Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],
        });
    }
    /// <summary>EVIDENCE: GOTO_STATION at a megaship giver (the captured run); a settlement giver takes the settlement key (POLICY, the shared label rule).</summary>
    internal static string ReturnKey(NativeMissionOffer offer)=>offer.GiverDestinationKind==NativeMissionDestinationKind.MegaShip?"$MISSIONUTIL_CONTRACT_GOTO_STATION;"
        :NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind);
    /// <summary>EVIDENCE passenger mail (as the bulk inbox): mission id, the objective index, key, params, category, title, the template's "_Name", the
    /// passenger's seed and avatar (status VIP), the unnamed passenger sender record, then a u32 unique per mail (meaning unknown; POLICY from the offer
    /// hash and the index).</summary>
    private EdServerMissionBitField Mail(NativeMission mission,uint index,string key,IReadOnlyList<EdServerMissionParam> parameters)=>Mail(Category,TemplateFor(mission.Offer),mission,index,key,parameters);
    /// <summary>The same passenger mail for any passenger family following this graph (the long-distance expedition).</summary>
    internal static EdServerMissionBitField Mail(uint category,string template,NativeMission mission,uint index,string key,IReadOnlyList<EdServerMissionParam> parameters)
    {
        var offer=mission.Offer;
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(index).Text(key).Params(parameters);
        w.U64(category).Text(key+"_Title").Text(template+"_Name").Bool(false).Bool(false);
        w.U32(offer.PassengerSeed).Text(VipAvatar(offer)).Text("");
        w.U64(ulong.MaxValue).Text("").U32(5).U64(ulong.MaxValue).U32(0).U32(0).Text("").U32(0).Bool(false).Bool(true).Text("");
        return w.U32((offer.Hash^(index*0x9E3779B1u))&0x7FFF_FFFF).Text("").ToBitField();
    }
    /// <summary>The VIP avatar (captured form; gender POLICY from the seed, matching the one captured sample).</summary>
    internal static string VipAvatar(NativeMissionOffer offer)
    {
        var context=offer.CabinClass switch{2=>"Business",3=>"First",4=>"Luxury",_=>"Economy"};
        return $"img://avatar:Seed:{offer.PassengerSeed}/Expression:eExpression_Neutral/Labels:Gender|{((offer.PassengerSeed&1)==1?"female":"male")}-Passenger|{offer.PassengerType}"
            +$"-PassengerStatus|VIP-NPCType|Passenger/AvatarContext:AvatarOnShip_{context}/";
    }

    // ---------------------------------------------------------------- results
    /// <summary>EVIDENCE: the giver only (no destination faction).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    /// <summary>EVIDENCE: no summary.</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    /// <summary>POLICY (no abandon or failure captured): the giver only, −(option 1 reputation).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];

    // ---------------------------------------------------------------- live beacon source
    private static readonly object beaconLock=new();
    private static (SpaceSites? Source,IReadOnlyList<NativeTouristBeacon> Beacons) beaconCache=(null,[]);
    /// <summary>The tourist beacons of the host's space-sites file (TouristBeacon_Space / _Planet entries with their arrival body), cached per loaded
    /// file. The captured overlay's beacons are also in that file (2026-11-03: the 3 overlay beacon systems are space-sites systems).</summary>
    internal static IReadOnlyList<NativeTouristBeacon> FromSpaceSites(SpaceSites? sites)
    {
        if(sites is null)return [];
        lock(beaconLock)
        {
            if(ReferenceEquals(beaconCache.Source,sites))return beaconCache.Beacons;
            var list=new List<NativeTouristBeacon>();
            foreach(var system in sites.Systems)
                foreach(var site in system.Sites)
                {
                    if(SpaceSites.Text(site["gameplay"]) is not ("TouristBeacon_Space" or "TouristBeacon_Planet")||SpaceSites.Id(site["bodysiteId"]) is not {} id
                        ||SpaceSites.Text(site["name"]) is not {Length:>0} name||site["instances"]?["0"]?["arrival"] is not JsonObject arrival||SpaceSites.Id(arrival["bodyAddr"]) is not {} body)continue;
                    list.Add(new(system.Address,system.Name,id,name,body){SurveyCoords=system.TouristCoords});
                }
            beaconCache=(sites,list);
            return list;
        }
    }
}
