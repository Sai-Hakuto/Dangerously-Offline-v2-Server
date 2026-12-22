using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// MISSION_Scan (template 80113, category 63, short name "PlanetaryScan"): a hybrid ground job. Fly to a nearby system, scan its nav beacon to learn
/// the planet, land at the surface point of interest the client spawns there, and scan its data link from the SRV (or on foot), then return to the
/// giver. Evidence (private corpus, GROUND-MISSIONS-STATUS.md): 38 unique official board offers (22 MISSION_Scan, 16 Mission_Scan_War), one completed
/// official run with every RPC84/85/86/87 and the RPC90 record maps of the ship, on-foot, SRV and giver-station listeners.
/// <para>CONFIRMED state chain (one run): 8 accepted → (InstantProgress#12 t1, issued only to a player listener in the target system) 6 → (the
/// ScanMissionDetails inbox; InstantProgress#5 t1) 0 search → (NavBeaconInterrogated#10 t3: the target system's nav beacon was scanned) 9 →
/// (SpawnPOI#18 t0 with RPC85 context bodyAddress/bodyName: the client placed the point of interest on that body) 7 survey; SpawnPOI t2 fires again on
/// every listener change (ship, on foot, SRV) and keeps the state → (ProgressOnEventRecieved#15 t3 "DataLink_ShelterBuilding": the data link was
/// scanned) 5 → (ProgressAfterDelay#14 t2, 45.0 s) 4 → (ObjectiveCompleteVoiceNotification#11 t0) 1 return: VisitStation#20 at the giver station
/// (RPC90 for that station) = turn-in.</para>
/// <para>CONFIRMED results: every RPC86 h148 0, b168 1; turn-in RPC87 h148 2, u70 1, b168 1, the giver alone (u8 1, EP_up, influence in the giver
/// system). The client spawns the point of interest and picks its body: the server holds no settlement, body-site or item state for this family.</para>
/// <para>POLICY (no official sample): the other two data-link events of state 7 (t4, t5) and the three of state 0 (scanned before the beacon) also
/// complete the scan (→ 5); SpawnPOI in state 0 with a body context moves to 7; Timeout and PlayerDies fail the mission; abandon and failure penalise
/// the giver alone (u8 4, as the captured salvage abandon); states 4 and 1 carry no timer (no Timeout objective, panel expiry 0), so they never
/// expire; option 3 is a ship-material reward when its share fits (NativeOnFootRewards.ScanMaterial; the captured turn-in chose one: RPC87 s50
/// "&lt;name&gt;,&lt;qty&gt;;" with the S38 materials, S28 locker and S30 backpack XML); no merc coins (survey work, not mercenary work).</para>
/// <para>POLICY, opt-in (server.json online.missions.scanDefenders, owner 2026-11-23, docs/missions/SCAN-DEFENDERS.md): tier 7-8 offers are defended. Their
/// SpawnPOI names the client's skimmer twin of the captured scene (<see cref="DefendedScene"/>: same layout and data link, plus a skimmer patrol; EVIDENCE
/// client level data, INFERRED that the level wakes them itself), they pay <see cref="DefendedRewardFactor"/> x the reward, their crimes at the site are
/// covered (<see cref="NativeScanSiteCover"/>), and the return leg carries the salvage pursuers' TrafficOverride (wanted pirates of an Anarchy faction of the
/// target system; none there: no pursuers).</para>
/// </summary>
internal sealed class NativePlanetaryScanFamily:NativeMissionFamily
{
    internal const uint Accepted=8,Briefed=6,Search=0,Located=9,Survey=7,Scanned=5,Uploaded=4,Return=1;
    internal const string InstantProgress="InstantProgress",Inbox="InboxMessage",PlayerDies="PlayerDies",SpawnPoi="SpawnPOI",Beacon="NavBeaconInterrogated",
        DataLink="ProgressOnEventRecieved",Delay="ProgressAfterDelay",VoiceNotification="ObjectiveCompleteVoiceNotification";
    /// <summary>The captured point of interest and its three data-link events (one official sample; POLICY: every offer uses it).</summary>
    internal const string PoiScene="POIScene_Shelter_Building_02";
    internal static readonly string[] DataLinkEvents=["DataLink_ShelterBuilding","DataLink_ShelterData","DataLink_ShelterTower"];
    /// <summary>Captured SpawnPOI field 2 (meaning unknown).</summary>
    internal const uint PoiField2=18;
    /// <summary>Captured ProgressAfterDelay: float seconds before the upload completes.</summary>
    internal const float UploadSeconds=45f;
    /// <summary>POLICY: three days to complete (official offers showed 1 to 5 days left).</summary>
    internal const long OfferSeconds=3*86_400;
    /// <summary>#reward per exploration rank requirement 0..8: the mean of the official offers (38 unique, ±1.5% around these).</summary>
    internal static readonly double[] RankReward=[61_000,126_500,196_500,338_000,540_000,622_000,851_000,1_100_000,1_497_000];
    internal const string FamilyKey="PlanetaryScan";
    /// <summary>POLICY (slice 1): the one defended scene, the skimmer twin of the captured <see cref="PoiScene"/> (same <c>DataLink_ShelterBuilding</c>).</summary>
    internal const string DefendedScene="POIScene_Shelter_Building_02_Skimmers";
    /// <summary>POLICY: the lowest defended tier (7 Starblazer, 8 Elite: about 20% of scan offers).</summary>
    internal const int DefendedTier=7;
    /// <summary>POLICY: the defended offer's reward factor (on #reward, so option 1 and the material share follow it).</summary>
    internal const double DefendedRewardFactor=1.2;
    /// <summary>The client's own warning record (type 41, served by other families) on a defended offer with return-leg pursuers.</summary>
    internal const string HostileWarning="Mission_HostileShips_Warning";
    internal const string Traffic="TrafficOverride";
    /// <summary>A defended offer: its SpawnPOI names a skimmer scene (fixed at generation).</summary>
    internal static bool Defended(NativeMissionOffer offer)=>offer.Family==FamilyKey&&offer.PoiScene is {} scene&&scene.EndsWith("_Skimmers",StringComparison.Ordinal);

    public override string Key=>FamilyKey;
    public override string Template=>"MISSION_Scan";
    public override ulong TemplateId=>80113;
    public override uint Category=>63;
    public override string ShortName=>"PlanetaryScan";
    /// <summary>Captured u70 1 on the planetary scan turn-in.</summary>
    public override byte TurnInU70=>1;
    /// <summary>Captured h148 0 on every planetary scan RPC86.</summary>
    public override byte ProgressH148=>0;
    /// <summary>Captured b168 1 (b169 0) on every planetary scan RPC86 and on the turn-in RPC87.</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    /// <summary>Generation pass 3: after the massacre and salvage pass, so their draws are unchanged when this family is enabled.</summary>
    public override int BoardPass=>3;
    /// <summary>Captured RPC84: [giver station (no objectives), ship].</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>POLICY (as salvage): a refused turn-in also lists the giver station objectives the RPC85 named.</summary>
    public override bool ProgressEchoesListeners=>true;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,7,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Accepted),
        new(NativeMissionListener.Ship,12,1,InstantProgress,NativeMissionTransition.Progress,Accepted,Briefed),
        new(NativeMissionListener.Ship,19,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Accepted),
        new(NativeMissionListener.Ship,13,3,PlayerDies,NativeMissionTransition.Fail,Accepted),

        new(NativeMissionListener.Ship,3,0,Inbox,NativeMissionTransition.Progress,Briefed),
        new(NativeMissionListener.Ship,5,1,InstantProgress,NativeMissionTransition.Progress,Briefed,Search),
        new(NativeMissionListener.Ship,7,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Briefed),

        new(NativeMissionListener.Ship,7,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Search),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Search),
        new(NativeMissionListener.Ship,18,2,SpawnPoi,NativeMissionTransition.Progress,Search),
        new(NativeMissionListener.Ship,10,3,Beacon,NativeMissionTransition.Progress,Search,Located),
        new(NativeMissionListener.Ship,15,4,DataLink,NativeMissionTransition.Progress,Search,Scanned),
        new(NativeMissionListener.Ship,16,5,DataLink,NativeMissionTransition.Progress,Search,Scanned),
        new(NativeMissionListener.Ship,17,6,DataLink,NativeMissionTransition.Progress,Search,Scanned),
        new(NativeMissionListener.Ship,13,7,PlayerDies,NativeMissionTransition.Fail,Search),

        new(NativeMissionListener.Ship,18,0,SpawnPoi,NativeMissionTransition.Progress,Located,Survey),
        new(NativeMissionListener.Ship,7,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Located),

        new(NativeMissionListener.Ship,8,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Survey),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Survey),
        new(NativeMissionListener.Ship,18,2,SpawnPoi,NativeMissionTransition.Progress,Survey),
        new(NativeMissionListener.Ship,15,3,DataLink,NativeMissionTransition.Progress,Survey,Scanned),
        new(NativeMissionListener.Ship,16,4,DataLink,NativeMissionTransition.Progress,Survey,Scanned),
        new(NativeMissionListener.Ship,17,5,DataLink,NativeMissionTransition.Progress,Survey,Scanned),
        new(NativeMissionListener.Ship,4,6,Inbox,NativeMissionTransition.Progress,Survey),
        new(NativeMissionListener.Ship,13,7,PlayerDies,NativeMissionTransition.Fail,Survey),

        new(NativeMissionListener.Ship,2,0,Inbox,NativeMissionTransition.Progress,Scanned),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Scanned),
        new(NativeMissionListener.Ship,14,2,Delay,NativeMissionTransition.Progress,Scanned,Uploaded),
        new(NativeMissionListener.Ship,6,3,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Scanned),

        new(NativeMissionListener.Ship,11,0,VoiceNotification,NativeMissionTransition.Progress,Uploaded,Return),
        new(NativeMissionListener.Ship,0,1,Inbox,NativeMissionTransition.Progress,Uploaded),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Uploaded),
        new(NativeMissionListener.Ship,13,3,PlayerDies,NativeMissionTransition.Fail,Uploaded),
        // Defended offers only (Issued): the salvage pursuers' spawn record on the return leg (option C).
        new(NativeMissionListener.Ship,1,4,Traffic,NativeMissionTransition.Progress,Uploaded),

        new(NativeMissionListener.GiverStation,20,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,6,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.Ship,1,2,Traffic,NativeMissionTransition.Progress,Return),
    ];

    /// <summary>Captured: the mission starts in state 8 (the RPC84 objective keys carry currentstate 8).</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        mission.State=Accepted;
        if(Defended(mission.Offer))OfflineDiagnostics.Current?.Write("info","missions","scan.defended","A defended planetary scan mission was accepted.",
            new Dictionary<string,string?>{["mission"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["scene"]=mission.Offer.PoiScene,
                ["tier"]=mission.Offer.CombatRank.ToString(CultureInfo.InvariantCulture),["system"]=mission.Offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),
                ["pursuers"]=mission.Offer.ScanPirateFaction!=0?"1":"0"});
        return null;
    }
    /// <summary>The state-8 arrival trigger is issued only to a player listener in the target system (captured: absent from the RPC84 listener in the
    /// giver system, present in the RPC90 of the target system's supercruise listener).
    /// <para>The return-leg TrafficOverride (option C) is issued only for a defended offer with pursuers, and only to ship listeners (official class there;
    /// on foot and in the SRV it has no official sample).</para></summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        spec.Class==Traffic?Defended(mission.Offer)&&mission.Offer.ScanPirateFaction!=0&&listener.StartsWith("localplayer_ship:",StringComparison.Ordinal)
        :spec is not {Class:InstantProgress,State:Accepted}||NativeAssassinateFamily.ListenerSystem(listener) is {} system
            &&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask);
    /// <summary>
    /// POLICY (as massacre): the survey's SpawnPOI (state 7 t2) stays valid after the scan (states 5, 4, 1). The client re-fires it on every
    /// ship / on-foot / SRV switch on the key it holds (captured 9 times); a switch right after the data-link scan, while the reply that left state
    /// 7 is in flight, sends a key one state behind. Rejecting it would roll back the client's reliable group, which is retransmitted unchanged.
    /// Such a late call changes nothing and the reply lists the current state's objectives.
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>
        keyState==Survey&&transition==2&&mission.State is Scanned or Uploaded or Return;
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.State!=mission.State)return; // a late survey SpawnPOI (AcceptsEarlierKey): nothing changes
        if(spec.Class==SpawnPoi)
        {
            // The body the client placed the point of interest on (captured context bodyAddress + bodyName, shown in the survey panel and inbox).
            var name=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyName"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
            var address=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyAddress"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
            var valid=name is {Length:>0 and <=128}&&!name.Any(char.IsControl)&&!name.Contains(',')&&address is not null;
            if(valid){mission.BodyName=name;mission.BodyAddress=address!.Value;}
            // POLICY: SpawnPOI in state 0 (no beacon scanned yet) moves to the survey only when the client names the body.
            if(spec.State==Search){if(valid)mission.State=Survey;return;}
        }
        if(spec.Next is {} next)
        {
            // The upload is done: the defended site's crime-cover grace window starts here (NativeScanSiteCover).
            if(next is Uploaded or Return&&mission.ScanUploaded==0)mission.ScanUploaded=now;
            mission.State=next;
        }
    }
    /// <summary>After the scan is uploaded there is no timer (captured: no Timeout objective in states 4 and 1, panel expiry 0).</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State is Uploaded or Return?null:mission.Offer.Expiry;
    /// <summary>The return state is reached only through the captured chain.</summary>
    public override bool TurnInReady(NativeMission mission)=>mission.State==Return;

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation, one offer per giver. The target system is a nearby system other than the giver's (official 7..20 ly); the destination
    /// station (#destinationStationName) is a market there; the target faction (TARGET_FACTION, the owner of the scanned site) is a faction of that
    /// system other than the giver (none: no offer).
    /// <para>Rules from 38 official offers: option 1 credits = trunc(1.1·#reward + 10000) (38/38); reputation = influence = 0.66 × (exploration rank
    /// requirement + 1) (38/38); #reward by rank (<see cref="RankReward"/>); q38 0. The served layout is the captured MISSION_Scan form without the
    /// reputation requirement: credits | influence boost | ship material (the accepted official offer's layout; 22 of 44 official offers carry a material,
    /// 15 of them at option 3), or credits | influence boost | reputation boost when the material's share does not fit option 1 (rank 0). Material
    /// credits = option 1 − 10000 − qty × unit, qty = rank + 4 (EVIDENCE 22/22). Boosts and credits of option 2 at ranks 3..8 are POLICY fits.</para>
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var here=context.System&FactionIdentity.SystemMask;
        var targets=context.Destinations.Where(value=>(value.System&FactionIdentity.SystemMask)!=here&&value.MarketName.Length is >0 and <=128)
            .GroupBy(value=>value.System).Select(group=>group.ToArray()).ToArray();
        if(targets.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var system=targets[Draw((uint)targets.Length)];
        var destination=system[Draw((uint)system.Length)];
        bool Usable(StarsystemFaction faction)=>faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(faction.Id)&&faction.Name.Length is >0 and <=128;
        var present=(context.SystemFactions?.Invoke(destination.System)??[]).Select(value=>value.Faction).Where(Usable).ToArray();
        var owner=present.Length>0?present[Draw((uint)present.Length)]:system.Select(value=>value.Faction).FirstOrDefault(Usable);
        if(owner is null)yield break;
        // INFERRED tier (NativeMissionDifficulty), not bounded by the commander's exploration rank (official tiers 0..8 at exploration 4).
        var rank=NativeMissionDifficulty.ExplorationTier(BitConverter.ToUInt32(context.Random(4)));
        var reward=Math.Round(RankReward[rank]*(0.985+Draw(3_001)/100_000.0));
        // Defended (online.missions.scanDefenders): no draw, so every board is unchanged with the switch off and only the tier 7-8 offers change with it on.
        var defended=context.ScanDefenders&&rank>=DefendedTier;
        if(defended&&!context.VanillaLike)reward=Math.Round(reward*DefendedRewardFactor);
        // The return-leg pursuers: the first Anarchy faction of the target system other than the giver and the site owner (no draw; none: no pursuers).
        var pirates=defended?(context.SystemFactions?.Invoke(destination.System)??[])
            .Where(value=>Government(value.Government)=="Anarchy"&&Usable(value.Faction)&&value.Faction.Id!=owner.Id).Select(value=>value.Faction).FirstOrDefault():null;
        var options=Options(reward,rank);
        // Option 3 is the ship-material option when its share fits (NativeOnFootRewards.ScanMaterial; drawn after every other draw of the offer).
        var material=NativeOnFootRewards.ScanMaterial(rank,options[0].Credits,Draw);
        if(material is {} row)options[2]=NativeOnFootRewards.Option(row,options[0].Credits,options[0].Reputation,options[0].Influence);
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,Options=options,CombatRank=rank,
            DestinationKind=destination.Kind,DestinationMarket=destination.Market,DestinationMarketName=destination.MarketName,DestinationDistance=destination.DistanceLs,
            DestinationSystem=destination.System,DestinationSystemName=destination.SystemName,DistanceLy=destination.DistanceLy,
            DestinationFaction=owner.Id,DestinationFactionName=owner.Name,DestinationSuperpower=owner.Superpower,
            PilotSeeds=[1+Draw(16_000_000)],
            PoiScene=defended?DefendedScene:null,
            ScanPirateFaction=pirates?.Id??0,ScanPirateFactionName=pirates?.Name,ScanPirateSuperpower=pirates?.Superpower??0,
        };
    }
    internal static List<NativeMissionOption> Options(double reward,int rank)
    {
        var nominal=Math.Round(0.66*(rank+1),6);
        // Captured 6.01 at ranks 0..2; about 2.4 × the nominal effect at ranks 3..8 (POLICY fit).
        var boosted=Math.Max(6.01,Math.Round(2.4*nominal,6));
        var minor=rank<=2?10_000:Math.Round(10_000+0.18*reward,6);
        return
        [
            new(){Credits=Math.Truncate(1.1*reward+10000),Reputation=nominal,Influence=nominal,Boost=0},
            new(){Credits=minor,Reputation=nominal,Influence=boosted,Boost=2},
            new(){Credits=minor,Reputation=boosted,Influence=nominal,Boost=1},
        ];
    }
    /// <summary>Option records in the captured order (NativeOnFootRewards.OptionParams; the material option starts with its records 42/48).</summary>
    private static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)=>NativeOnFootRewards.OptionParams(offer);
    private static readonly EdServerMissionParam DontDie=new("","Mission_DontDie_Warning",41,0);
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        NativeSalvageFamily.RequiredExplorationRank(offer.CombatRank),
        new("$MISSIONUTIL_CONTRACT_OTHER;","$MISSIONUTIL_REQUIRES_SRV;",2,1),
        new("","Mission_SRV_Tip",40,0),
        new("","",27,0),
        new("","",30,0),
        ..OptionParams(offer),
        new("","Mission_IllegalScan_Warning",41,0),
        ..(Defended(offer)&&offer.ScanPirateFaction!=0?new[]{new EdServerMissionParam("",HostileWarning,41,0)}:[]),
        DontDie,
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
    ];
    /// <summary>The captured variable list (38/38 official offers, in order).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#minorFaction={offer.GiverName}:#reward={F6(offer.BaseReward)}:#POISystemName={offer.DestinationSystemName}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"+Contact(offer);
    /// <summary>Captured q38 0 on every official planetary scan offer.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;

    // ---------------------------------------------------------------- objectives (layouts of the captured run, catalogue grammars)
    private static uint Seed(NativeMissionOffer offer)=>offer.PilotSeeds.Count>0?offer.PilotSeeds[0]:throw new InvalidDataException("Planetary scan offer without its seed.");
    /// <summary>The pursuers' seed, derived from the offer seed (no extra draw; in the salvage seeds' range 1..3e9).</summary>
    internal static uint PirateSeed(NativeMissionOffer offer)=>(uint)((ulong)Seed(offer)*2_654_435_761UL%3_000_000_000UL)+1;
    /// <summary>The scene the SpawnPOI names: the offer's (a defended skimmer twin) or the captured one.</summary>
    internal static string SceneOf(NativeMissionOffer offer)=>offer.PoiScene??PoiScene;
    private static EdServerMissionParam Body(NativeMission mission)=>new("$MissionUtil_Contract_BodyAddress;",
        mission.BodyName is {Length:>0} name?$"{name},{mission.BodyAddress.ToString(CultureInfo.InvariantCulture)}":",0",33,0);
    private static EdServerMissionParam[] ReturnTo(NativeMissionOffer offer)=>
    [
        GoToStation(offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
    ];
    private static readonly EdServerMissionParam NoBonus=new("$MISSIONUTIL_CONTRACT_REWARD_BONUS;","0.000000",45,1);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)=>
        spec.Class==Traffic?Pursuers(mission,listener):Objective(mission,spec);
    /// <summary>
    /// The salvage pursuers' TrafficOverride (NativeSalvageFamily, PROVEN LIVE there: pursuer interdictions), copied for the defended scan's return leg with the
    /// scan's pirates: one spawn record on a supercruise listener, none in normal space; tail i64 92 and no systems. INFERRED on this template.
    /// </summary>
    private static EdServerMissionBitField Pursuers(NativeMission mission,string listener)
    {
        var offer=mission.Offer;var w=new EdServerMissionBitWriter();var supercruise=listener.Contains("-supercruise:",StringComparison.Ordinal);
        w.Count(supercruise?1:0);
        if(supercruise)
            w.U64(mission.MissionId).U32(PirateSeed(offer)).Text(NativeSalvageFamily.PirateProfile).U64(offer.ScanPirateFaction).Text(offer.ScanPirateFactionName??"")
                .U64(offer.ScanPirateSuperpower==0?FactionIdentity.Independent:offer.ScanPirateSuperpower)
                .U32(1).U32(BitConverter.SingleToUInt32Bits(4f)).U32(BitConverter.SingleToUInt32Bits(1f)).Text("").Bool(false).Bool(false).Bool(false);
        return w.U64(mission.MissionId).U64(offer.GiverSystem).U64(0).U64(11_482_310).U64(92).Count(0).ToBitField();
    }
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1);
            case InstantProgress or VoiceNotification or PlayerDies:return new EdServerMissionBitWriter().ToBitField();
            case SpawnPoi:
                // Captured: scene, u32 (per mission), u32 18, mission id, "", 0, false, false, no strings, false.
                return new EdServerMissionBitWriter().Text(SceneOf(offer)).U32(Seed(offer)).U32(PoiField2).U64(mission.MissionId).Text("").U32(0)
                    .Bool(false).Bool(false).Count(0).Bool(false).ToBitField();
            case Beacon:return new EdServerMissionBitWriter().Count(1).U64(offer.DestinationSystem).ToBitField();
            case DataLink:
            {
                // Captured: the event name, the body (0 before the body is known, state 0), u64 max, three false bools.
                var name=DataLinkEvents[spec.Index-15];
                var body=spec.State==Search?0:mission.BodyAddress;
                return new EdServerMissionBitWriter().Text(name).U64(body).U64(ulong.MaxValue).Bool(false).Bool(false).Bool(false).ToBitField();
            }
            case Traffic:return Pursuers(mission,"");
            case Delay:return new EdServerMissionBitWriter().U32(BitConverter.SingleToUInt32Bits(UploadSeconds)).ToBitField();
            case Inbox:
            {
                // Captured: #3 the briefing (state 6), #4 the planet named (state 7), #2 the scan done (state 5), #0 the return (state 4).
                var text=Template+spec.Index switch{3=>"_ScanMissionDetails",4=>"_NavBeaconInbox_001",2=>"_OutpostScanned",_=>"_CollectRewardMessage_001"};
                EdServerMissionParam[] parameters=spec.Index switch{4=>[Body(mission)],0=>ReturnTo(offer),_=>[]};
                var words=ContactWords(offer);var w=new EdServerMissionBitWriter();
                w.U64(mission.MissionId).U32(spec.Index).Text(text).Params(parameters);
                w.U64(Category).Text(text+"_Title").Text(Template+"_Name").Bool(false).Bool(false);
                w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
                w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
                return w.U32((offer.Hash+spec.Index)|0x8000_0000).Text("").ToBitField();
            }
            case EdServerMissionObjectiveCodec.Panel when spec.Index==6:
                // Captured after the scan (states 5, 4, 1): the return to the giver, no expiry.
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=Template,Description=Template+"_CollectReward_description",Expiry=0,MissionId=mission.MissionId,
                    Params=[..ReturnTo(offer),TimeLeft(offer.Expiry),NoBonus,new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),..OptionParams(offer),DontDie],
                    Systems=[offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,Flags=0,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.Panel:
            {
                // Captured: #7 before the body is known (the "don't die" warning last), #8 in the survey (the body first, no warning).
                var survey=spec.Index==8;
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=Template,Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        ..(survey?new[]{Body(mission)}:[]),
                        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                        TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),..OptionParams(offer),
                        ..(survey?Array.Empty<EdServerMissionParam>():[DontDie]),
                    ],
                    Systems=[offer.DestinationSystem],Markets=[],Category=Category,Flags=0,ShortName=ShortName,
                });
            }
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=Template,Params=[NoBonus,..OptionParams(offer)],
                    Kind=2,Category=Category,StationFaction=offer.GiverFaction,ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Planetary scan objective class is not served.");
        }
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>Captured RPC87: the giver alone (u8 1, EP_up); the target faction of the offer is not listed.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    /// <summary>POLICY (no official abandon of this template): the giver alone, u8 4, as the captured salvage abandon.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
