using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Rescue_Planet (template 80124, short name "PlanetaryRescue"; names "Mission_Rescue_Planet", "_CivilWar", "_Expansion"): land at a planetary
/// wreck site in a nearby system, pick up the mission cargo from it with the SRV and bring it back to the giver; a late "containment malfunction" race
/// pays a bonus for a fast return. Built from two complete official runs (captures full-20261107-152316 and full-20261107-172329: RPC84 accept, every
/// RPC85/86 pair, the RPC90 record maps of the ship, SRV and giver-station listeners in the target and giver systems, one RPC87, the journal of both
/// turn-ins) and the 22 unique official board offers of those captures. Opt-in key "RescuePlanet" (off by default).
/// <para><b>The site and its body (EVIDENCE).</b> The offer names only the target system. The CLIENT picks the body: on arrival in the target system it
/// fires the SpawnPOI objective with RPC85 context bodyName/bodyAddress (the two runs to the same system got different bodies, "... B 6" and "... B 7"),
/// spawns the wreck scene there and the mission canisters in it, and reports the pick-up with CheckPlayerCargo. The server stores the body it was told
/// and echoes it (param 33 "name,address") in the panel and inbox; it never chooses or invents a body. POLICY: the target is a system with a
/// planetary/settlement market when the board has one (a landable body exists there), else another destination system (as the planetary scan).</para>
/// <para><b>EVIDENCE graph</b> (objective indices and transitions as captured; listener kinds in brackets):</para>
/// <list type="bullet">
/// <item>2 accepted: [station VisitStation#29 t4; ship panel#16 t0 "_description", Timeout#27 t1, SpawnPOI#26 t2 (target-system listeners only: absent
/// from RPC84 in the giver system, present in the target system's RPC90), CheckPlayerCargo#25 t3, NavBeaconInterrogated#23 t5 [target]].
/// SpawnPOI t2 with the body → 3.</item>
/// <item>3: [InboxMessage#7 t0 "BeaconScannedInbox_001" (the body), panel#21 t1 "_BeaconScanned_description" (the body), InstantProgress#15 t2 → 0,
/// SpawnPOI#26 t3]; the client fires t2 at once.</item>
/// <item>0 search: [Timeout#27 t0, panel#21 t1, SpawnPOI#26 t3 (re-fired with the body on every listener change; the state stays), CheckPlayerCargo#25 t4
/// → 16 (all units aboard)].</item>
/// <item>16: [ObjectiveCompleteVoiceNotification#24 t0 → 14, InboxMessage#14 t1 "GotGoods_Inbox_001"].</item>
/// <item>14 return: [station VisitStation#29 t2; ship Timeout#27 t0, panel#19 t1 "_CollectReward_description", CalculateTimeToMarket#0 t3 (giver-system
/// listeners only), Timeout#4 t4 (kind 2, 300 s after the pick-up; it fired once, the state stayed, and the reply and every later RPC90 of state 14
/// still listed it with the same past time, which the client did not fire again)]. CalculateTimeToMarket t3 with context
/// currentTime and timestampSeconds → 8, the race deadline = currentTime + timestampSeconds (2/2: TIME_LEFT_OPTIONAL equals the sum).</item>
/// <item>8: [InboxMessage#12 t0 "Race_001" (TIME_LEFT_OPTIONAL deadline, REWARD_OPTIONAL bonus), InstantProgress#15 t1 → 9, panel#20 t2
/// "_Race_description"]; the client fires t1 at once.</item>
/// <item>9 race: [station VisitStation#29 t0 = turn-in; ship panel#20 t1, Timeout#27 t2, Timeout#3 t3 (kind 0, the race deadline)].</item>
/// <item>Every RPC86 h148 0, b168 1. Turn-in (RPC85 on the station listener, RewardChoice, PercentComplete 1.0, TotalCashReward 0.0): RPC87 h148 2,
/// creditDelta = the option's credits + the race bonus (EVIDENCE: option 2 175181 + 225000 = 400181; the journal's 430195 is that × 1.075, the
/// squadron perk, and the hostage's 55043 = (38703 + 12500) × 1.075), the giver alone (u8 1) with "SP_up" (Expansion run; the CivilWar run's journal
/// lists no effect), the mission cargo gone from the hold (s20).</item>
/// </list>
/// <para><b>The time bonus.</b> timestampSeconds is the REMAINING race window the client computed from CalculateTimeToMarket [giver market, 1.5, no
/// pairs, 900, f] (EVIDENCE f = 1 at tier 0, 0.166667 at tier 5; INFERRED f = 1 / (tier + 1)). The bonus is a fixed amount shown in the race inbox and
/// panel and paid in full at a turn-in before the deadline: 12500 × (tier + 1) × units (INFERRED, fits 2/2: 12500 tier 0 × 1, 225000 tier 5 × 3).
/// One official call (2063 s) kept state 14 (the objectives were re-sent) while 1313 s and 900 s started the race: POLICY a race starts only within
/// <see cref="RaceMaximumSeconds"/>; state 14 keeps its own turn-in without the bonus.</para>
/// <para>INFERRED (never fired): NavBeaconInterrogated t5 → 3 (the state-3 texts are the "beacon scanned" ones); CheckPlayerCargo in state 2 → 16;
/// Timeout#27 fails the mission and abandon/failure penalise the giver alone (planetary scan, megaship); the race deadline Timeout#3 moves to
/// <see cref="Late"/> (POLICY state: the state-14 turn-in without the race); the turn-in VisitStation commodity record 49 carries the mission's unit
/// count (INFERRED from one sample: 1 on the 1-unit hostage run).</para>
/// <para>POLICY: offer generation and rewards (<see cref="Generate"/>); the scene per cargo (one capture each); an abandoned or failed mission leaves
/// its cargo as ordinary cargo (as salvage).</para>
/// </summary>
internal sealed class NativeRescuePlanetFamily:NativeMissionFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const int Pass=16;
    internal const uint Accepted=2,Located=3,Search=0,Collected=16,Return=14,RaceStart=8,Race=9,Late=10;
    internal const string SpawnPoi="SpawnPOI",CheckCargo="CheckPlayerCargo",Beacon="NavBeaconInterrogated",InstantProgress="InstantProgress",Inbox="InboxMessage",
        Voice="ObjectiveCompleteVoiceNotification",TimeToMarket="CalculateTimeToMarket";
    internal const string Hostage="Hostage";
    /// <summary>EVIDENCE: the hostage offer and every one of its objectives carry category 53; the 21 cargo offers 51.</summary>
    internal const uint HostageCategory=53,CargoCategory=51;
    /// <summary>EVIDENCE scenes (one run each): the hostage wreck and the cargo wreck. POLICY: hostages use the first, every other cargo the second.</summary>
    internal const string HostageScene="POIScene_Wreckage_BuggyDrone",CargoScene="POIScene_Wreckage_Cargo_02";
    /// <summary>EVIDENCE: SpawnPOI field 3 (26 here, 18 in the planetary scan: the objective's own index).</summary>
    internal const uint PoiField=26;
    /// <summary>EVIDENCE (2/2): Timeout#4 sits 300 s after the pick-up (kind 2).</summary>
    internal const long PickupTimerSeconds=300;
    /// <summary>INFERRED fit (2/2): the race bonus per unit and tier step.</summary>
    internal const double RaceUnitBonus=12_500;
    /// <summary>POLICY: the longest window that starts the race (official: 1313 s and 900 s started it, 2063 s did not).</summary>
    internal const long RaceMaximumSeconds=1_800;
    /// <summary>EVIDENCE CalculateTimeToMarket constants (both runs): multiplier 1.5, no distance pairs, floor 900 s.</summary>
    internal const float MarketMultiplier=1.5f,MarketFloorSeconds=900f;
    /// <summary>POLICY: three days to complete (official offers showed 0.5..5 days).</summary>
    internal const long OfferSeconds=3*86_400;
    /// <summary>EVIDENCE (22/22): option 1 = #reward + 10000.</summary>
    internal const double OptionOffset=10_000;
    /// <summary>POLICY fit (22 offers): #reward ≈ units × (21000 + 22000 × tier) × 1.00..1.25 (residuals: 15 of 22 inside, the rest up to ×1.37).</summary>
    internal const double RewardBase=21_000,RewardPerTier=22_000;
    /// <summary>The giver states with an official name seen on the boards (EVIDENCE: CivilWar and Expansion givers; every other giver offered the base
    /// name). Each name's client localisation set is complete (EN and RU).</summary>
    internal static readonly string[] StateNames=["CivilWar","Expansion"];
    /// <summary>EVIDENCE: the mission cargo per name with its count over the 22 unique offers (Hostage on the CivilWar board only).</summary>
    internal static readonly (string Name,int Weight)[] CivilWarCargo=[(Hostage,1),("Landmines",3),("NerveAgents",4)],
        ExpansionCargo=[("SkimerComponents",5),("StructuralRegulators",2),("CeramicComposites",3),("GeologicalSamples",2)],BaseCargo=[("BootlegLiquor",2)];
    /// <summary>EVIDENCE: units 1, 2, 3 on 10, 7, 4 cargo offers; the one hostage offer 1 (POLICY: hostages always 1).</summary>
    internal static readonly (int Units,int Weight)[] Units=[(1,10),(2,7),(3,4)];
    /// <summary>EVIDENCE: the commodity option's goods (10 offers).</summary>
    internal static readonly (string Name,int Weight)[] RewardGoods=[("InsulatingMembrane",3),("ModularTerminals",3),("CoolingHoses",2),("Nanobreakers",2),("HNShockMount",1)];
    /// <summary>EVIDENCE (7/7 material options): grade-1 ship materials, quantity tier + 4, credits option 1 − (10000 + qty × 25000).</summary>
    internal static readonly (string Name,int Weight)[] Materials=[("BulkScanData",2),("GridResistors",2),("DisruptedWakeEchoes",1),("ScrambledEmissionData",1),("MechanicalScrap",1)];
    internal const int MaterialQuantityOffset=4;
    /// <summary>EVIDENCE: the kinds of options 2 and 3 over the 22 offers (commodity 10, material 7, reputation boost 15, influence boost 5).</summary>
    private const int CommodityKind=0,MaterialKind=1,ReputationKind=2,InfluenceKind=3;
    private static readonly (int Kind,int Weight)[] OptionKinds=[(CommodityKind,10),(MaterialKind,7),(ReputationKind,15),(InfluenceKind,5)];
    /// <summary>EVIDENCE: a boosted effect is at least 6.01; credits = option 1 − 100000 × boost (share 0.80..0.94 of option 1 / 100000), at least 10000.</summary>
    internal const double MinimumBoosted=6.01,MinimumCredits=10_000;

    public override string Key=>"RescuePlanet";
    public override string Template=>"Mission_Rescue_Planet";
    public override ulong TemplateId=>80124;
    public override uint Category=>CargoCategory;
    public override uint CategoryOf(NativeMissionOffer offer)=>offer.CargoCommodity==Hostage?HostageCategory:CargoCategory;
    public override string ShortName=>"PlanetaryRescue";
    public override int BoardPass=>Pass;
    /// <summary>POLICY (as salvage and the planetary scan): u70 1 for a credits or commodity turn-in; a material option answers 1 through the shared
    /// path (EVIDENCE).</summary>
    public override byte TurnInU70=>1;
    /// <summary>EVIDENCE: h148 0 on every RPC86 of both runs.</summary>
    public override byte ProgressH148=>0;
    /// <summary>EVIDENCE: b168 1, b169 0 on every RPC86 and the RPC87.</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    /// <summary>EVIDENCE: RPC84 lists the giver station (VisitStation#29) then the ship.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>EVIDENCE: an RPC85 naming the giver station listener got that listener back, empty in state 8.</summary>
    public override bool ProgressEchoesListeners=>true;
    public override bool ProgressListsGiverStation=>true;
    /// <summary>POLICY: an opt-in family stays out of the engineer invite rotation.</summary>
    public override bool EngineerInvite=>false;
    /// <summary>The family draws its own grade-1 material (<see cref="Options"/>); the shared table would pick a higher grade.</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    /// <summary>EVIDENCE: q38 0 on every official offer.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;
    public override string? PlacedStateName(NativeMissionOffer offer)=>StateTemplate(Template,offer,StateNames);
    public override string TemplateFor(NativeMissionOffer offer)=>offer.StateName??Template;

    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.GiverStation,29,4,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Accepted),
        new(NativeMissionListener.Ship,16,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Accepted),
        new(NativeMissionListener.Ship,27,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Accepted),
        new(NativeMissionListener.Ship,26,2,SpawnPoi,NativeMissionTransition.Progress,Accepted,Located),
        new(NativeMissionListener.Ship,25,3,CheckCargo,NativeMissionTransition.Progress,Accepted,Collected),
        new(NativeMissionListener.Ship,23,5,Beacon,NativeMissionTransition.Progress,Accepted,Located),

        new(NativeMissionListener.Ship,7,0,Inbox,NativeMissionTransition.Progress,Located),
        new(NativeMissionListener.Ship,21,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Located),
        new(NativeMissionListener.Ship,15,2,InstantProgress,NativeMissionTransition.Progress,Located,Search),
        new(NativeMissionListener.Ship,26,3,SpawnPoi,NativeMissionTransition.Progress,Located),

        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Search),
        new(NativeMissionListener.Ship,21,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Search),
        new(NativeMissionListener.Ship,26,3,SpawnPoi,NativeMissionTransition.Progress,Search),
        new(NativeMissionListener.Ship,25,4,CheckCargo,NativeMissionTransition.Progress,Search,Collected),

        new(NativeMissionListener.Ship,24,0,Voice,NativeMissionTransition.Progress,Collected,Return),
        new(NativeMissionListener.Ship,14,1,Inbox,NativeMissionTransition.Progress,Collected),

        new(NativeMissionListener.GiverStation,29,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.Ship,0,3,TimeToMarket,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,4,4,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress,Return),

        new(NativeMissionListener.Ship,12,0,Inbox,NativeMissionTransition.Progress,RaceStart),
        new(NativeMissionListener.Ship,15,1,InstantProgress,NativeMissionTransition.Progress,RaceStart,Race),
        new(NativeMissionListener.Ship,20,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,RaceStart),

        new(NativeMissionListener.GiverStation,29,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Race),
        new(NativeMissionListener.Ship,20,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Race),
        new(NativeMissionListener.Ship,27,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Race),
        new(NativeMissionListener.Ship,3,3,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress,Race,Late),

        new(NativeMissionListener.GiverStation,29,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Late),
        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Late),
        new(NativeMissionListener.Ship,19,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Late),
    ];

    // ---------------------------------------------------------------- state
    /// <summary>EVIDENCE: the mission starts in state 2 (the RPC84 keys carry currentstate 2).</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        mission.State=Accepted;
        return null;
    }
    private static bool InSystem(string listener,ulong system)=>
        NativeAssassinateFamily.ListenerSystem(listener) is {} at&&(at&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask);
    /// <summary>EVIDENCE: SpawnPOI only on target-system listeners (the client places the site where it is), CalculateTimeToMarket only on giver-system
    /// listeners (its market is the giver's).</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>spec.Class switch
    {
        SpawnPoi=>InSystem(listener,mission.Offer.DestinationSystem),
        TimeToMarket=>InSystem(listener,mission.Offer.GiverSystem),
        _=>true,
    };
    /// <summary>The chain order (state numbers are not ordered).</summary>
    private static int Order(uint state)=>state switch{Accepted=>0,Located=>1,Search=>2,Collected=>3,Return=>4,RaceStart=>5,Race=>6,Late=>7,_=>-1};
    /// <summary>
    /// POLICY (as the planetary scan): the client re-fires SpawnPOI on every listener change with the key it holds, and may fire the market estimate
    /// twice or the pick-up timer while the reply that started the race is in flight; such a call on a key of an earlier state (the reply that left it still in flight) changes nothing and the reply lists the current
    /// objectives, so the client's reliable group is never rolled back.
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>
        Order(keyState)>=0&&Order(mission.State)>Order(keyState)&&(keyState==Accepted&&transition==2||keyState is Located or Search&&transition==3||keyState==Return&&transition is 3 or 4);
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.State!=mission.State)return; // a late key (AcceptsEarlierKey): nothing changes
        if(spec.Class is SpawnPoi or Beacon)
        {
            // The body the client placed the site on (captured context bodyAddress + bodyName, shown in the panel and inbox).
            var name=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyName"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
            var address=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyAddress"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
            if(name is {Length:>0 and <=128}&&!name.Any(char.IsControl)&&!name.Contains(',')&&address is {} value){mission.BodyName=name;mission.BodyAddress=value;}
        }
        if(spec.Class==TimeToMarket)
        {
            // EVIDENCE: the race deadline is the client's clock plus the window it computed. POLICY: a window above RaceMaximumSeconds (or none) keeps
            // the return state; a client clock more than a day off ours is replaced by ours.
            var clock=context.FirstOrDefault(entry=>entry.Key.ToString()=="currentTime"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
            var seconds=context.FirstOrDefault(entry=>entry.Key.ToString()=="timestampSeconds"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
            if(seconds is not {} window||window==0||window>RaceMaximumSeconds)return;
            var start=clock is {} c&&c<=long.MaxValue/2&&Math.Abs((long)c-now)<=86_400?(long)c:now;
            mission.TimerBase=start+(long)window;mission.State=RaceStart;
            return;
        }
        if(spec.Next is {} next)mission.State=next;
        // EVIDENCE: Timeout#4 of the return state sits 300 s after the pick-up.
        if(spec.State==Collected&&mission.State==Return)mission.TimerBase=now+PickupTimerSeconds;
    }
    /// <summary>The return states have the giver hand-in (EVIDENCE 14 and 9; <see cref="Late"/> POLICY); the state-2 hand-in needs the cargo collected
    /// first (POLICY: the chain reaches 16 before any turn-in).</summary>
    public override bool TurnInReady(NativeMission mission)=>mission.State is Return or Race or Late;
    /// <summary>The race is running: state 9 and its deadline not passed.</summary>
    internal static bool RaceRunning(NativeMission mission,long now)=>mission.State==Race&&now<=mission.TimerBase;
    /// <summary>INFERRED fit (2/2): 12500 × (tier + 1) × units.</summary>
    internal static double RaceBonus(NativeMissionOffer offer)=>RaceUnitBonus*(Math.Clamp(offer.CombatRank,0,8)+1)*Math.Max(1,offer.CargoQuantity);
    /// <summary>INFERRED: the market estimate's last float, 1 / (tier + 1) (EVIDENCE 1 at tier 0, 0.166667 at tier 5).</summary>
    internal static float MarketScale(NativeMissionOffer offer)=>1f/(Math.Clamp(offer.CombatRank,0,8)+1);

    // ---------------------------------------------------------------- offers
    /// <summary>The official name for a giver state, or null (the base name).</summary>
    internal static string? Variant(string state)
    {
        var letters=new string(state.Where(char.IsAsciiLetter).ToArray());
        return StateNames.FirstOrDefault(value=>value.Equals(letters,StringComparison.OrdinalIgnoreCase));
    }
    internal static (string Name,int Weight)[] CargoFor(string? variant)=>variant switch{"CivilWar"=>CivilWarCargo,"Expansion"=>ExpansionCargo,_=>BaseCargo};
    private static bool Plain(string text)=>text.Length is >0 and <=128&&!text.Any(c=>char.IsControl(c)||c is ':' or ';' or '£');
    /// <summary>
    /// POLICY generation, one offer per giver: the target system is another destination system (official 6.4..13.5 ly), preferring one with a
    /// planetary/settlement market; the alternate destination a market of another system (EVIDENCE: never the target's); the cargo from the giver's
    /// name table; the combat tier from the pooled histogram (EVIDENCE type 13 param); #reward by <see cref="RewardBase"/>/<see cref="RewardPerTier"/>;
    /// option 1 = #reward + 10000; reputation = influence = 0.66 × (tier + 1) (EVIDENCE 22/22); options 2 and 3 by <see cref="Options"/>.
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        // Live economy (liveBoard): rescue only where a crisis state calls for aid (nothing drawn otherwise).
        if(context.Live is {Aid:false})yield break;
        var systems=context.Destinations.Where(value=>TargetSystem(context,value.System)&&Plain(value.SystemName)&&Plain(value.MarketName))
            .GroupBy(value=>value.System&FactionIdentity.SystemMask).Select(group=>group.ToArray()).ToArray();
        if(systems.Length==0)yield break;
        uint Draw(uint bound)=>bound==0?0:BitConverter.ToUInt32(context.Random(4))%bound;
        var surface=systems.Where(group=>group.Any(value=>value.Surface)).ToArray();
        var pool=surface.Length>0?surface:systems;
        var target=pool[Draw((uint)pool.Length)][0];
        var others=context.Destinations.Where(value=>(value.System&FactionIdentity.SystemMask)!=(target.System&FactionIdentity.SystemMask)&&Plain(value.SystemName)&&Plain(value.MarketName)).ToArray();
        var alt=others.Length>0?others[Draw((uint)others.Length)]:target;
        var state=context.Economy?.Factions.FirstOrDefault(value=>value.Name==giver.Name)?.State??"";
        var cargo=CargoFor(Variant(state));
        var commodity=NativeMegashipFamily.Weighted(cargo,Draw((uint)cargo.Sum(row=>row.Weight)));
        var units=NativeMegashipFamily.Weighted(Units,Draw((uint)Units.Sum(row=>row.Weight)));
        if(commodity==Hostage)units=1;
        var tier=NativeMissionDifficulty.CombatTier(BitConverter.ToUInt32(context.Random(4)));
        var reward=Math.Round(units*(RewardBase+RewardPerTier*tier)*(1+Draw(25_001)/100_000.0));
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,Options=Options(reward,tier,Draw),CombatRank=tier,CargoCommodity=commodity,CargoQuantity=units,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            AltMarket=alt.Market,AltMarketName=alt.MarketName,AltSystem=alt.System,AltSystemName=alt.SystemName,
            PilotSeeds=[1+Draw(16_000_000)],
        };
    }
    /// <summary>EVIDENCE (22/22): option-1 reputation and influence of combat tier n.</summary>
    internal static double Reputation(int tier)=>Math.Round(0.66*(Math.Clamp(tier,0,8)+1),6);
    /// <summary>
    /// The options: option 1 credits (#reward + 10000), then two different kinds drawn by their official counts in drawn order (<see cref="OptionKinds"/>):
    /// a commodity (<see cref="RewardGoods"/>, units up to 40..61 that option 1 pays at the galactic mean, credits the rest), a grade-1 material
    /// (<see cref="Materials"/>, quantity tier + 4, credits option 1 − (10000 + qty × 25000)), a reputation or an influence boost (boosted = max(6.01,
    /// nominal + 0.80..0.94 × option 1 / 100000), credits option 1 − 100000 × boost, at least 10000). A commodity or material that option 1 cannot pay
    /// becomes the unused boost.
    /// </summary>
    internal static List<NativeMissionOption> Options(double reward,int tier,Func<uint,uint> draw)
    {
        var first=reward+OptionOffset;var nominal=Reputation(tier);
        var options=new List<NativeMissionOption>{new(){Credits=first,Reputation=nominal,Influence=nominal,Boost=0}};
        var kinds=OptionKinds.ToList();var used=new HashSet<int>();
        while(options.Count<3)
        {
            var kind=NativeMegashipFamily.Weighted(kinds.ToArray(),draw((uint)kinds.Sum(row=>row.Weight)));
            kinds.RemoveAll(row=>row.Kind==kind);
            var option=kind switch{CommodityKind=>CommodityOption(first,nominal,draw),MaterialKind=>MaterialOption(first,tier,nominal,draw),_=>null};
            if(option is null&&kind is CommodityKind or MaterialKind)kind=used.Contains(ReputationKind)?InfluenceKind:ReputationKind;
            used.Add(kind);
            options.Add(option??BoostOption(first,nominal,kind==InfluenceKind,draw));
            kinds.RemoveAll(row=>row.Kind==kind);
        }
        return options;
    }
    private static NativeMissionOption? CommodityOption(double first,double nominal,Func<uint,uint> draw)
    {
        var name=NativeMegashipFamily.Weighted(RewardGoods,draw((uint)RewardGoods.Sum(row=>row.Weight)));
        var cap=40+(int)draw(22);var mean=NativeMissionCommodities.Mean(name);
        if(mean<=0)return null;
        var units=(int)Math.Min(cap,Math.Floor((first-MinimumCredits)/mean));
        return units<1?null:new(){Credits=Math.Truncate(first-units*mean),Reputation=nominal,Influence=nominal,Boost=3,Commodity=name,CommodityQuantity=units};
    }
    private static NativeMissionOption? MaterialOption(double first,int tier,double nominal,Func<uint,uint> draw)
    {
        var quantity=Math.Clamp(tier,0,8)+MaterialQuantityOffset;
        var rows=Materials.Select(row=>new NativeOnFootRewards.Row(row.Name,quantity,row.Weight)).ToArray();
        return NativeOnFootRewards.Draw(rows,first,draw) is {} row?NativeOnFootRewards.Option(row,first,nominal,nominal):null;
    }
    private static NativeMissionOption BoostOption(double first,double nominal,bool influence,Func<uint,uint> draw)
    {
        var share=0.80+draw(15)/100.0;
        var boosted=Math.Round(Math.Min(30,Math.Max(MinimumBoosted,nominal+share*first/100_000)),6);
        var credits=Math.Max(MinimumCredits,Math.Round(first-100_000*(boosted-nominal),6));
        return influence?new(){Credits=credits,Reputation=nominal,Influence=boosted,Boost=2}:new(){Credits=credits,Reputation=boosted,Influence=nominal,Boost=1};
    }
    /// <summary>Test mode: one unit and the test-mode expiry; the target is the nearest other system (<see cref="TestTarget"/>). The reward and options
    /// stay (POLICY, as rescue 80127); the race bonus follows the unit count.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        offer.CargoQuantity=NativeMissionTestMode.SalvageUnits;
        return true;
    }

    // ---------------------------------------------------------------- offer text
    private static string Wrapper(NativeMissionOffer offer)=>$"{offer.CargoCommodity},$MissionUtil_Contract_CargoMissionCriticalWrapper:#commodity=${offer.CargoCommodity}_Name;;";
    private static string UnitText(NativeMissionOffer offer)=>offer.CargoQuantity.ToString(CultureInfo.InvariantCulture);
    /// <summary>The option records in the captured order; the VisitStation copy of a commodity record 49 carries the mission's unit count.</summary>
    internal static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer,bool visit=false)
    {
        string V(double value,int option,bool boosted)=>$"{F6(value)}+{option}+{(boosted?1:0)}";
        var state=NativeMissionFamily.StateEffect(offer);
        for(var i=0;i<offer.Options.Count;i++)
        {
            var o=offer.Options[i];var n=i+1;
            var reward=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_REWARD;",V(o.Credits,n,o.Boost==0),3,0);
            var effect=new EdServerMissionParam("$MissionUtil_State_Effect;",$"{state}+{n}+0",36,0);
            var rep=new EdServerMissionParam("$MissionUtil_Reputation_Effect;",V(o.Reputation,n,o.Boost==1),34,0);
            var inf=new EdServerMissionParam("$MissionUtil_Influence_Effect;",V(o.Influence,n,o.Boost==2),35,0);
            EdServerMissionParam[] ordered=o.Boost switch
            {
                1=>[rep,reward,effect,inf],
                2=>[inf,reward,effect,rep],
                3=>[new("$MISSIONUTIL_CONTRACT_CARGO_TYPE_REWARD;",$"{o.Commodity},${o.Commodity}_Name; ({o.CommodityQuantity}) +{n}+1",43,0),
                    new("",$"{o.CommodityQuantity}+{n}+1+{(visit?offer.CargoQuantity:0)}+{o.Commodity}",49,0),reward,effect,rep,inf],
                NativeMissionRewards.MaterialBoost=>[..NativeMissionRewards.MaterialRecords(o,n),reward,effect,rep,inf],
                _=>[reward,effect,rep,inf],
            };
            foreach(var p in ordered)yield return p;
        }
    }
    /// <summary>EVIDENCE order (22/22): cargo (29, 9), the target system (39 with its distance, 22 "address£name"), time left, combat rank (13), the
    /// empty pair 27/30, "requires SRV" (2), the SRV and discovery-scanner tips, the options.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",Wrapper(offer),29,1),
        new("$MISSIONUTIL_CONTRACT_CARGO_QUANTITY;",UnitText(offer),9,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),
        new("","",27,0),new("","",30,0),
        new("$MISSIONUTIL_CONTRACT_OTHER;","$MISSIONUTIL_REQUIRES_SRV;",2,1),
        new("","Mission_SRV_Tip",40,0),new("","Mission_DiscoveryScanner_Tip",40,0),
        ..OptionParams(offer),
    ];
    /// <summary>EVIDENCE: the official variable list (22/22, in order; lower-case "commodityName", capital "DestinationStationSystemName",
    /// startStationSystemName twice).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#minorFaction={offer.GiverName}:#commodityName=${offer.CargoCommodity}_Name;:#commodityQuantity={UnitText(offer)}:#reward={F6(offer.BaseReward)}"
        +$":#DestinationStationSystemName={offer.DestinationSystemName}:#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}"
        +$":#startStationSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}"+Contact(offer);

    // ---------------------------------------------------------------- objectives (layouts of the captured runs, catalogue grammars)
    private static uint Seed(NativeMissionOffer offer)=>offer.PilotSeeds.Count>0?offer.PilotSeeds[0]:throw new InvalidDataException("Planetary rescue offer without its site seed.");
    private static EdServerMissionParam CargoType(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Cargo_Type;",Wrapper(offer),29,1);
    private static EdServerMissionParam CargoQuantity(NativeMissionOffer offer)=>
        new("$MissionUtil_Contract_Cargo_Quantity;",$"{offer.CargoCommodity}:{UnitText(offer)}:mission:clean:true",19,1);
    private static EdServerMissionParam Body(NativeMission mission)=>new("$MissionUtil_Contract_BodyAddress;",
        mission.BodyName is {Length:>0} name?$"{name},{mission.BodyAddress.ToString(CultureInfo.InvariantCulture)}":",0",33,0);
    private static EdServerMissionParam[] GoToSystem(ulong system,string name)=>
        [new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",name,39,0),new("",$"{system.ToString(CultureInfo.InvariantCulture)}:{name}",22,0)];
    private static EdServerMissionParam Associate(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1);
    private static readonly EdServerMissionParam NoBonus=new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1);
    /// <summary>EVIDENCE: catalogue field 13 = 6 in every panel of both runs.</summary>
    private static readonly EdServerMissionPanelTail PanelTail=new(0,[],false,false,6,0,"");

    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            // EVIDENCE: #27 the mission expiry (kind 1), #4 the pick-up timer (kind 2), #3 the race deadline (kind 0).
            case EdServerMissionObjectiveCodec.Timeout:
                return spec.Index switch
                {
                    4=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,mission.TimerBase),2),
                    3=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,mission.TimerBase),0),
                    _=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry),1),
                };
            case InstantProgress or Voice:return new EdServerMissionBitWriter().ToBitField();
            // EVIDENCE: the mission, the cargo, its units, [1, 0, 1, 1] (states 2 and 0).
            case CheckCargo:
                return new EdServerMissionBitWriter().U64(mission.MissionId).Text(offer.CargoCommodity).U32((uint)offer.CargoQuantity)
                    .Bool(true).Bool(false).Bool(true).Bool(true).ToBitField();
            // EVIDENCE: scene, the site seed, 26, the mission, the cargo and its units, true, false, no strings, false.
            case SpawnPoi:
                return new EdServerMissionBitWriter().Text(offer.CargoCommodity==Hostage?HostageScene:CargoScene).U32(Seed(offer)).U32(PoiField).U64(mission.MissionId)
                    .Text(offer.CargoCommodity).U32((uint)offer.CargoQuantity).Bool(true).Bool(false).Count(0).Bool(false).ToBitField();
            case Beacon:return new EdServerMissionBitWriter().Count(1).U64(offer.DestinationSystem).ToBitField();
            // EVIDENCE: the giver market, 1.5, no distance pairs, 900, the tier scale.
            case TimeToMarket:
                return new EdServerMissionBitWriter().U64(offer.GiverMarket).U32(BitConverter.SingleToUInt32Bits(MarketMultiplier)).Count(0)
                    .U32(BitConverter.SingleToUInt32Bits(MarketFloorSeconds)).U32(BitConverter.SingleToUInt32Bits(MarketScale(offer))).ToBitField();
            case Inbox:return InboxPayload(mission,spec);
            case EdServerMissionObjectiveCodec.Panel:return PanelPayload(mission,spec);
            case EdServerMissionObjectiveCodec.VisitStation:
                // EVIDENCE: kind 0, the cargo records, REWARD_OPTIONAL 0 (also during the race), the options.
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Params=[CargoType(offer),CargoQuantity(offer),NoBonus,..OptionParams(offer,visit:true)],
                    Kind=0,Category=CategoryOf(offer),StationFaction=offer.GiverFaction,ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Planetary rescue objective class is not served.");
        }
    }
    /// <summary>EVIDENCE inboxes: #7 "BeaconScannedInbox_001" with the body, #14 "GotGoods_Inbox_001" without params, #12 "Race_001" with the deadline and
    /// the bonus; the giver contact; a u32 per mail (POLICY from the offer hash, as the planetary scan).</summary>
    private EdServerMissionBitField InboxPayload(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        var text=template+spec.Index switch{7=>"_BeaconScannedInbox_001",12=>"_Race_001",_=>"_GotGoods_Inbox_001"};
        EdServerMissionParam[] parameters=spec.Index switch
        {
            7=>[Body(mission)],
            12=>[new("$MISSIONUTIL_CONTRACT_TIME_LEFT_OPTIONAL;",mission.TimerBase.ToString(CultureInfo.InvariantCulture),5,0),
                new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;",F6(RaceBonus(offer)),45,0)],
            _=>[],
        };
        var words=ContactWords(offer);var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(spec.Index).Text(text).Params(parameters);
        w.U64(CategoryOf(offer)).Text(text+"_Title").Text(template+"_Name").Bool(false).Bool(false);
        w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32((offer.Hash+spec.Index)|0x8000_0000).Text("").ToBitField();
    }
    /// <summary>
    /// EVIDENCE panels (expiry = the mission expiry, field 13 6): #16 (state 2) the target system, systems [target], no markets; #21 (3, 0) the body
    /// after the cargo records, systems and markets [giver]; #19 (14) the giver system; #20 (8, 9) the return station records, the bonus and the race
    /// deadline (flag 1), systems [giver, giver], markets [giver].
    /// </summary>
    private EdServerMissionBitField PanelPayload(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        string description;EdServerMissionParam[] parameters;ulong[] systems;ulong[] markets;
        switch(spec.Index)
        {
            case 16:
                description=template+"_description";systems=[offer.DestinationSystem];markets=[];
                parameters=[CargoType(offer),CargoQuantity(offer),..GoToSystem(offer.DestinationSystem,offer.DestinationSystemName),TimeLeft(offer.Expiry),Associate(offer)];
                break;
            case 21:
                description=template+"_BeaconScanned_description";systems=[offer.GiverSystem];markets=[offer.GiverMarket];
                parameters=[CargoType(offer),CargoQuantity(offer),Body(mission),..GoToSystem(offer.DestinationSystem,offer.DestinationSystemName),TimeLeft(offer.Expiry),Associate(offer)];
                break;
            case 20:
                description=template+"_Race_description";systems=[offer.GiverSystem,offer.GiverSystem];markets=[offer.GiverMarket];
                parameters=[CargoType(offer),CargoQuantity(offer),..NativeMegashipFamily.ReturnTo(offer),new("$MISSIONUTIL_CONTRACT_REWARD;",F6(RaceBonus(offer)),3,1),
                    new("$MISSIONUTIL_CONTRACT_TIME_LEFT;",mission.TimerBase.ToString(CultureInfo.InvariantCulture),5,1),Associate(offer)];
                break;
            default:
                description=template+"_CollectReward_description";systems=[offer.GiverSystem];markets=[offer.GiverMarket];
                parameters=[CargoType(offer),CargoQuantity(offer),..GoToSystem(offer.GiverSystem,offer.GiverSystemName),TimeLeft(offer.Expiry),Associate(offer)];
                break;
        }
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Description=description,Expiry=(ulong)Math.Max(0,offer.Expiry),MissionId=mission.MissionId,Params=[..parameters,..OptionParams(offer)],
            Systems=systems,Markets=markets,Category=CategoryOf(offer),ShortName=ShortName,Tail=PanelTail,
        });
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE: the chosen option's credits plus the race bonus while the race runs (RPC87 creditDelta 175181 + 225000).</summary>
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option,long now)=>
        TurnInCredits(mission,option)+(RaceRunning(mission,now)?(long)Math.Truncate(RaceBonus(mission.Offer)):0);
    /// <summary>EVIDENCE: the giver alone (u8 1).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    /// <summary>EVIDENCE: "SP_up" type 1 on the Expansion turn-in (RPC87); none on the CivilWar one (its journal lists no effect). The base name follows
    /// Expansion (INFERRED).</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>
        TemplateFor(mission.Offer)==Template+"_CivilWar"?null:(NativePassengerFamily.SecurityUp,(byte)1);
    /// <summary>INFERRED (no abandon or failure captured; as the planetary scan and megaship): the giver alone.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
    /// <summary>EVIDENCE (RPC87 s20): the delivered mission cargo leaves the hold.</summary>
    public override NativeCommanderSave TurnInSave(NativeCommanderSave save,NativeMission mission)
    {
        var ship=CurrentShip(save);
        if(!ship.Cargo.Any(row=>row.Mission==mission.MissionId))return save;
        return WithShip(save,ship with{Cargo=ship.Cargo.Where(row=>row.Mission!=mission.MissionId).ToArray()},save.Snapshot.Credits);
    }
    /// <summary>POLICY (as salvage, <see cref="NativeSalvageFamily.OnPenalty"/>): an abandoned or failed mission leaves its collected cargo in the
    /// hold as ordinary stolen cargo.</summary>
    public override long OnPenalty(AccountState account,NativeMission mission)
    {
        if(account.NativeSave is null)return 0;
        var save=Current(account);var changed=false;
        foreach(var ship in save.Snapshot.Vessels.Where(value=>value.Cargo.Any(row=>row.Mission==mission.MissionId)).ToArray())
        {
            save=WithShip(save,ship with{Cargo=MergeCargo(ship.Cargo.Select(row=>row.Mission==mission.MissionId?row with{Mission=null,Stolen=true}:row))},save.Snapshot.Credits);
            changed=true;
        }
        if(changed)Commit(account,save);
        return 0;
    }
}
