using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Salvage (template 80130, category 51, short name "Salvage"): recover mission cargo (black boxes, data storage, samples) from a signal
/// source in a nearby system and bring it back to the giver. Evidence (private corpus, MISSIONS.md "Salvage"): 45 official board offers, one
/// completed official run (accept → objectives → two canister collections over ServerCargoBridge → turn-in RPC87) and one abandon.
/// <para>CONFIRMED state chain (one run): 0 accepted → (PlayerEventOverride t3, context bodyName/bodyAddress: the client found the signal) 1 →
/// (InstantProgress t0; the "NavBeaconInbox" names the body) 2 → (CheckPlayerCargo t0: the mission cargo is aboard) 15 →
/// (ObjectiveCompleteVoiceNotification) 8 → (InstantProgress; the "PiratesInbox") 5 return: VisitStation at the giver = turn-in, pirates of the
/// associated faction spawn on the way (TrafficOverride, PlayerAssassinatesShip bonus target). The canisters are spawned by the client from the
/// PlayerEventOverride and collected through RPC100/RPC101 (<see cref="NativeCargoBridge"/>), which tags them with this mission.</para>
/// <para>Results (captured): turn-in RPC87 u70 1 with [associated pirate faction u8 4, effect type 4, no summary; giver EP_up]; abandon
/// [giver u8 4]. POLICY: the turn-in removes this mission's cargo from the hold (official s20 was an empty inventory); an abandon or failure turns
/// it into ordinary cargo; the per-pirate bonus (REWARD_PER_ACTION_OPTIONAL 100000) is shown but not paid (no official sample with a kill);
/// CheckPlayerCargo t5 in state 5 (cargo no longer aboard) keeps the mission; state-0 CheckPlayerCargo t2 (cargo already aboard) goes to 15.
/// OWNER RULE (2026-11-21): a death or ship loss that loses the hold with this mission's cargo fails the mission server-side
/// (<see cref="NativeMissionServices.MissionHoldLost"/>); the client's later t5 then finds it no longer held and is closed.</para>
/// </summary>
internal class NativeSalvageFamily:NativeMissionFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Found=1,Search=2,Recovered=15,Pirates=8,Return=5;
    internal const string InstantProgress="InstantProgress",CheckCargo="CheckPlayerCargo",PlayerEvent="PlayerEventOverride",Inbox="InboxMessage",
        VoiceNotification="ObjectiveCompleteVoiceNotification",Traffic="TrafficOverride",Assassinated="PlayerAssassinatesShip";
    /// <summary>Mission cargo of the official offers (30 black boxes, 12 commercial samples, 3 encrypted data storage) with their frequency.</summary>
    internal static readonly (string Commodity,int Weight)[] Cargo=[("USSCargoBlackBox",30),("ComercialSamples",12),("EncriptedDataStorage",3)];
    /// <summary>
    /// The "_Expansion" name's own cargo (<see cref="GenerateSalvage"/> with expansion). EVIDENCE (official boards: 6 MISSION_Salvage_Expansion offers of
    /// 2026-10-26 and 41 of 2026-11-07, content-unique): never a black box (0/47); ComercialSamples 31, EncriptedDataStorage 13, USSCargoRareArtwork 3,
    /// while the base, _War, _CivilWar and _Refinery names of 2026-11-07 carried black boxes only (44/44). #reward over the base fit of the same tier and
    /// units (2026-11-07): ComercialSamples 0.47..0.64, EncriptedDataStorage 0.64..0.74, USSCargoRareArtwork 0.76..0.77; option 1 = trunc(1.1·#reward +
    /// 10000) 41/41. POLICY: the 2026-11-07 counts as weights and the median ratio as the reward factor; the units keep the shared draw.
    /// </summary>
    internal static readonly ((string Commodity,double Scale) Cargo,int Weight)[] ExpansionCargo=
        [(("ComercialSamples",0.55),28),(("EncriptedDataStorage",0.66),10),(("USSCargoRareArtwork",0.76),3)];
    internal static readonly string[] ExplorationRanks=["Aimless","Mostly_Aimless","Scout","Surveyor","Trailblazer","Pathfinder","Ranger","Starblazer","Elite"];
    /// <summary>Captured spawn profile of the returning pirates.</summary>
    internal const string PirateProfile="Mission_Pirate_5";
    /// <summary>Captured panel and inbox bonus per pirate (shown; POLICY: not paid).</summary>
    internal const double PirateBonus=100_000;
    /// <summary>POLICY: three days to complete (the captured run had 2.8 days left at accept).</summary>
    internal const long OfferSeconds=3*86_400;
    /// <summary>The captured PlayerEventOverride player event (the client spawns the mission cargo signal from it).</summary>
    internal const string CargoDropEvent="usscargodropmission_playerevent";
    /// <summary>
    /// OWNER TEST AID (default off; testing_tools/AX-OBJECTIVE-PRESET.md, registry THG-16): an allowlisted player event that NEW salvage offers
    /// name in their PlayerEventOverride instead of <see cref="CargoDropEvent"/>; nothing else of the offer or the objective changes (the second
    /// string stays USSCargoMission). The names are client playerevent resources (CONFIRMED to exist in the client data); what the client spawns
    /// for them under a salvage mission is INFERRED / untested. Read once per process; unknown values are logged and leave the switch off.
    /// </summary>
    internal const string SignalTestVariable="EDO_THARGOID_SIGNAL_TEST";
    internal static readonly IReadOnlySet<string> SignalTestEvents=new HashSet<string>(StringComparer.Ordinal)
    {
        "wreckage_escapepod_tg_medusa_unknownspace_hq_playerevent","wreckage_escapepod_tg_basilisk_unknownspace_q_playerevent",
        "wreckage_escapepod_tg_hydra_unknownspace_nq_3_playerevent","wreckage_escapepod_tg_unknownspace_playerevent",
        "artifactwithwrecksmedusa_unknownspace_hq_playerevent",
        // NHSS candidates (INFERENCE, 2026-11-05): playerevent records whose name carries a Thargoid ship word (saucer, basilisk, hydra) and an
        // official ussregion region suffix (UnknownSpace*, UnknownHuman*), plus two scenario playerevents that may make the client request a
        // LUA_USS_ThargoidWar / ambushaxforces scenario (answered by EDO_NHSS_TEST). No *_playerevent name contains nonhuman or thargoid.
        "artifactwithwreckssaucer_unknownspace_playerevent","artifactwithwrecksbasilisk_unknownspace_q_playerevent",
        "artifactwithwreckshydra_unknownspace_nq_3_playerevent","convoysaucer_unknownhuman_playerevent","saucerskirmish_fed_unknownhuman_playerevent",
        "lua_uss_thargoidwar_refugeeshipmassacre_01_ambush_trigger","lua_uss_debris_encounter_ambushaxforces_trigger",
    };
    private static readonly Lazy<string?> signalTest=new(()=>SignalTestFromValue(Environment.GetEnvironmentVariable(SignalTestVariable)));
    /// <summary>The allowlisted player event a switch value names (trimmed, case-insensitive), or null: off.</summary>
    internal static string? SignalTest(string? value)=>value?.Trim().ToLowerInvariant() is {} name&&SignalTestEvents.Contains(name)?name:null;
    internal static string? SignalTestFromValue(string? value)
    {
        var name=SignalTest(value);
        if(name is null&&!string.IsNullOrWhiteSpace(value))
            OfflineDiagnostics.Current?.Write("warning","missions","signaltest.invalid","The salvage signal test value is not on its allowlist; the test stays off.",
                new Dictionary<string,string?>{["variable"]=SignalTestVariable,["length"]=value.Length.ToString(CultureInfo.InvariantCulture)});
        else if(name is not null)
            OfflineDiagnostics.Current?.Write("warning","missions","signaltest.on","Salvage signal test is on: new salvage offers name a Thargoid player event (owner test aid).",
                new Dictionary<string,string?>{["playerEvent"]=name});
        return name;
    }
    /// <summary>The player event a stored offer names: its allowlisted <see cref="NativeMissionOffer.PlayerEventName"/>, else the captured one.</summary>
    internal static string PlayerEventOf(NativeMissionOffer offer)=>offer.PlayerEventName is {} name&&SignalTestEvents.Contains(name)?name:CargoDropEvent;

    private readonly Func<string?> signal;
    /// <summary>Production: the signal test is read from the environment (once per process, at the first salvage generation).</summary>
    public NativeSalvageFamily():this(()=>signalTest.Value){}
    /// <summary>Tests: a fixed signal test value (null: off), never read from the environment.</summary>
    internal NativeSalvageFamily(string? signalTestEvent):this(()=>SignalTest(signalTestEvent)){}
    private NativeSalvageFamily(Func<string?> signal){this.signal=signal;}

    public override string Key=>"Salvage";
    public override string Template=>"Mission_Salvage";
    public override ulong TemplateId=>80130;
    public override uint Category=>51;
    public override string ShortName=>"Salvage";
    /// <summary>Captured u70 1 on the salvage turn-in.</summary>
    public override byte TurnInU70=>1;
    /// <summary>Captured h148 0 on every salvage RPC86.</summary>
    public override byte ProgressH148=>0;
    public override int BoardPass=>2;
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>Captured: an RPC85 naming the giver station listener in state 5 got [station (VisitStation), ship] back.</summary>
    public override bool ProgressEchoesListeners=>true;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,12,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,21,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,20,2,CheckCargo,NativeMissionTransition.Progress,0,Recovered),
        new(NativeMissionListener.Ship,19,3,PlayerEvent,NativeMissionTransition.Progress,0,Found),
        new(NativeMissionListener.Ship,10,0,InstantProgress,NativeMissionTransition.Progress,Found,Search),
        new(NativeMissionListener.Ship,3,1,Inbox,NativeMissionTransition.Progress,Found),
        new(NativeMissionListener.Ship,15,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Found),
        new(NativeMissionListener.Ship,19,3,PlayerEvent,NativeMissionTransition.Progress,Found),
        new(NativeMissionListener.Ship,20,0,CheckCargo,NativeMissionTransition.Progress,Search,Recovered),
        new(NativeMissionListener.Ship,19,1,PlayerEvent,NativeMissionTransition.Progress,Search),
        new(NativeMissionListener.Ship,15,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Search),
        new(NativeMissionListener.Ship,21,3,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Search),
        new(NativeMissionListener.Ship,17,0,VoiceNotification,NativeMissionTransition.Progress,Recovered,Pirates),
        new(NativeMissionListener.Ship,15,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Recovered),
        new(NativeMissionListener.Ship,10,0,InstantProgress,NativeMissionTransition.Progress,Pirates,Return),
        new(NativeMissionListener.Ship,8,1,Inbox,NativeMissionTransition.Progress,Pirates),
        new(NativeMissionListener.Ship,11,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Pirates),
        new(NativeMissionListener.GiverStation,23,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,21,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,11,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.Ship,1,3,Traffic,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,0,4,Assassinated,NativeMissionTransition.Progress,Return),
        new(NativeMissionListener.Ship,18,5,CheckCargo,NativeMissionTransition.Progress,Return),
    ];

    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.Class==PlayerEvent&&mission.State==0)SignalBody(mission,context);
        if(spec.Next is {} next)mission.State=next;
    }
    /// <summary>The signal source the client found, from the PlayerEventOverride RPC85 context (captured inbox and panel BodyAddress "name,address").</summary>
    protected static void SignalBody(NativeMission mission,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        var name=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyName"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
        var address=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyAddress"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
        if(name is {Length:>0 and <=128}&&!name.Any(char.IsControl)&&!name.Contains(','))mission.BodyName=name;
        if(address is {} value)mission.BodyAddress=value;
    }
    /// <summary>The return state is reached only through the captured chain (the client's CheckPlayerCargo saw the cargo aboard).</summary>
    public override bool TurnInReady(NativeMission mission)=>mission.State==Return;
    /// <summary>
    /// OWNER RULE (2026-11-21, mission audit D-05; POLICY): the hand-in also needs the mission's cargo aboard the current ship and none of it lost: at least
    /// one tagged unit and at least as many as the hold held after the last cargo-bridge collection (<see cref="NativeMission.CargoPeak"/>). Not the offer's
    /// quantity: the bridge adds one unit per RPC100 (EVIDENCE: two canisters gave qty 1 then 2; the RPC100 count field equalled the resulting stack in all
    /// three samples, so it is the client's total, not the canister's units), and whether one canister can carry several units of an offer is UNKNOWN; the
    /// client's own state-2 check (CheckPlayerCargo with the offer quantity) decides when the cargo is complete. The return state is reached on that report,
    /// but a later jettison, a swap to another ship or a lost hold would otherwise still pay. A refused hand-in is answered unchanged (RPC86); the cargo can
    /// be scooped again or the ship swapped back.
    /// </summary>
    public override bool TurnInReady(AccountState account,NativeMission mission)=>TurnInReady(mission)&&TaggedUnits(account,mission)>=Math.Max(1,mission.CargoPeak);
    /// <summary>The units of this mission's cargo in the current ship's hold.</summary>
    internal static long TaggedUnits(AccountState account,NativeMission mission)=>
        account.NativeSave is null?0:CurrentShip(Current(account)).Cargo.Where(row=>row.Mission==mission.MissionId).Sum(row=>(long)row.Quantity);

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation. The target system is a nearby system other than the giver's (official 5..20 ly); the associated pirate faction is
    /// an Anarchy faction there when the pack lists one, else another non-giver faction there (never the giver; none: no offer). One offer per giver.
    /// <para>Rules from 45 official offers: option 1 credits = trunc(1.1·#reward + 10000) (45/45); reputation = influence = 0.66 × (exploration
    /// rank requirement + 1) (45/45); quantity 1 (35), 2 (9) or 3 (1); q38 0. #reward ≈ 25.5k + 30k per rank for one unit (fit), × 2.6 for two.
    /// Option layout "credits | commodity | reputation boost" is a captured one (7 of 45); the other two option values are POLICY.</para>
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>GenerateSalvage(context,giver,expansion:false);
    /// <summary>The salvage offer; <paramref name="expansion"/>: the "_Expansion" cargo and reward factor (<see cref="ExpansionCargo"/>), drawn with the same
    /// draws as the shared table (the base offer's draws are unchanged).</summary>
    protected IEnumerable<NativeMissionOffer> GenerateSalvage(NativeMissionContext context,StarsystemFaction giver,bool expansion)
    {
        var targets=context.Destinations.Where(value=>TargetSystem(context,value.System)&&!FactionIdentity.IsSuperpower(value.Faction.Id)
            &&value.Faction.Name.Length is >0 and <=128).GroupBy(value=>value.System).Select(group=>group.ToArray()).ToArray();
        if(targets.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var system=targets[Draw((uint)targets.Length)];
        var target=system[Draw((uint)system.Length)];var alt=system.Length>1?system.First(value=>value.Market!=target.Market):target;
        // The associated pirates are never the giver (their ships are the bonus targets and the turn-in lists them down): an Anarchy faction of
        // the target system, else another faction of a station there, else any other faction of that system; without one there is no offer.
        bool Usable(StarsystemFaction faction)=>faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(faction.Id)&&faction.Name.Length is >0 and <=128;
        var present=context.SystemFactions?.Invoke(target.System)??[];
        var pirates=present.Where(value=>Government(value.Government)=="Anarchy"&&Usable(value.Faction)).Select(value=>value.Faction).FirstOrDefault()
            ??system.Select(value=>value.Faction).FirstOrDefault(Usable)??present.Select(value=>value.Faction).FirstOrDefault(Usable);
        if(pirates is null)yield break;
        var table=expansion?ExpansionCargo.Select(row=>(row.Cargo.Commodity,row.Weight)).ToArray():Cargo;
        var total=table.Sum(value=>value.Weight);var pick=(int)Draw((uint)total);var commodity=table[^1].Commodity;
        foreach(var (name,weight) in table){if(pick<weight){commodity=name;break;}pick-=weight;}
        var scale=expansion?ExpansionCargo.First(row=>row.Cargo.Commodity==commodity).Cargo.Scale:1.0;
        var quantity=Draw(45) switch{<35=>1,<44=>2,_=>3};
        // INFERRED tier (NativeMissionDifficulty) from the reward jitter draw (official 80130: tiers 0..8).
        var draw=BitConverter.ToUInt32(context.Random(4));
        var rank=NativeMissionDifficulty.ExplorationTier(draw/4_000);
        var reward=Math.Round(Reward(25_500+30_000*rank+draw%4_000,quantity)*scale,6);
        var cargoReward=NativeAssassinateFamily.RewardCommodities[Draw((uint)NativeAssassinateFamily.RewardCommodities.Length)];
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,Options=Options(reward,rank,cargoReward,36+(int)Draw(28)),
            CargoCommodity=commodity,CargoQuantity=quantity,CombatRank=rank,
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            DestinationFaction=pirates.Id,DestinationFactionName=pirates.Name,DestinationSuperpower=pirates.Superpower,
            AlternateDestinationKind=alt.Kind,AltMarket=alt.Market,AltMarketName=alt.MarketName,AltSystem=alt.System,AltSystemName=alt.SystemName,
            PilotSeeds=[1+Draw(3_000_000_000),1+Draw(3_000_000_000)],PlayerEventName=signal(),
        };
    }
    /// <summary>#reward from the drawn one-unit value (25.5k + 30k per rank + 0..4k): x 1.3 per unit for more than one (fit, see <see cref="Generate"/>).</summary>
    internal static double Reward(double unit,int quantity)=>Math.Round(unit*(quantity==1?1:1.3*quantity),6);
    /// <summary>Test mode: the nearest other system (<see cref="NativeMissionTestTarget.System"/>; the client places the signal there), one unit and
    /// the expiry. The reward is the offer's own formula on one unit (the drawn one-unit value, an integer, recovered from #reward).</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(offer.CargoQuantity is >0 and not NativeMissionTestMode.SalvageUnits)
        {
            var unit=Math.Round(offer.BaseReward/(offer.CargoQuantity==1?1:1.3*offer.CargoQuantity));
            var reward=Reward(unit,NativeMissionTestMode.SalvageUnits);var commodity=offer.Options[1];
            offer.CargoQuantity=NativeMissionTestMode.SalvageUnits;offer.BaseReward=reward;
            offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
        }
        return true;
    }
    internal static List<NativeMissionOption> Options(double reward,int rank,string commodity,int quantity)
    {
        var nominal=Math.Round(0.66*(rank+1),6);
        return
        [
            new(){Credits=Math.Truncate(1.1*reward+10000),Reputation=nominal,Influence=nominal,Boost=0},
            new(){Credits=Math.Round(10000+0.02*reward),Reputation=nominal,Influence=nominal,Boost=3,Commodity=commodity,CommodityQuantity=quantity},
            new(){Credits=10000,Reputation=Math.Round(nominal*2.28,2),Influence=nominal,Boost=1},
        ];
    }
    private static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer,bool visit=false)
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
                // Captured on rescue 80127 offers (12/12): the boosted influence first. Salvage itself never draws it.
                2=>[inf,reward,effect,rep],
                // Captured: the VisitStation copy of the commodity record carries 2 where the offer and panel carry 0.
                3=>[new("$MISSIONUTIL_CONTRACT_CARGO_TYPE_REWARD;",$"{o.Commodity},${o.Commodity}_Name; ({o.CommodityQuantity}) +{n}+1",43,0),
                    new("",$"{o.CommodityQuantity}+{n}+1+{(visit?2:0)}+{o.Commodity}",49,0),reward,effect,rep,inf],
                NativeMissionRewards.MaterialBoost=>[..NativeMissionRewards.MaterialRecords(o,n),reward,effect,rep,inf],
                _=>[reward,effect,rep,inf],
            };
            foreach(var p in ordered)yield return p;
        }
    }
    private static string Wrapper(NativeMissionOffer offer)=>$"{offer.CargoCommodity},$MissionUtil_Contract_CargoMissionCriticalWrapper:#commodity=${offer.CargoCommodity}_Name;;";
    private static EdServerMissionParam CargoQuantity(NativeMissionOffer offer,byte type)=>
        new(type==74?"":"$MissionUtil_Contract_Cargo_Quantity;",$"{offer.CargoCommodity}:{offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}:mission:clean:true",type,1);
    internal static EdServerMissionParam RequiredExplorationRank(int rank)
    {
        var n=Math.Clamp(rank,0,8);
        return new("$MissionUtil_Contract_Required_Exploration_Rank;",$"g+$MissionUtil_Exploration_Rank_{ExplorationRanks[n]};+{n}",15,0);
    }
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",$"{Wrapper(offer)} ({offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}) ",29,1),
        new("$MISSIONUTIL_CONTRACT_REQUIRED_CARGO_SPACE;",offer.CargoQuantity.ToString(CultureInfo.InvariantCulture),8,1),
        CargoQuantity(offer,74),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{SignalSystem(offer).Name} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(SignalSystem(offer).System.ToString(CultureInfo.InvariantCulture),SignalSystem(offer).Name),22,0),
        TimeLeft(offer.Expiry),
        RequiredExplorationRank(offer.CombatRank),
        new("","Mission_HostileShips_Warning",41,0),
        new("","Mission_DiscoveryScanner_Tip",40,0),
        new("","Mission_CargoSpace_Tip",40,0),
        new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ASS;",offer.DestinationFactionName,1,1),
        ..OptionParams(offer),
    ];
    /// <summary>The captured variable list (45/45 official offers, in order).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}:#reward={F6(offer.BaseReward)}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}:#minorFaction={offer.GiverName}"
        +Contact(offer);
    /// <summary>Captured q38 0 on every official salvage offer.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;

    // ---------------------------------------------------------------- objectives (layouts of the captured run, catalogue grammars)
    private static uint Seed(NativeMissionOffer offer,int i)=>offer.PilotSeeds.Count>i?offer.PilotSeeds[i]:throw new InvalidDataException("Salvage offer without its seeds.");
    private static EdServerMissionParam Body(NativeMission mission)=>new("$MissionUtil_Contract_BodyAddress;",
        mission.BodyName is {Length:>0} name?$"{name},{mission.BodyAddress.ToString(CultureInfo.InvariantCulture)}":",0",33,0);
    /// <summary>The return panels' bonus target rows (default the pirate block, as captured; the lost-cargo names carry no pirate step).</summary>
    protected virtual EdServerMissionParam[] ReturnPanelTarget(NativeMissionOffer offer)=>PirateTarget(offer);
    /// <summary>The return VisitStation field 15 (default clear, as captured at the giver; a hand-in at a station that is not the giver sets it, as the Delivery drop-off).</summary>
    protected virtual bool ReturnFlag15=>false;
    /// <summary>The bonus pirate block: flag 1 in the panel, 0 in the inbox (captured).</summary>
    private static EdServerMissionParam[] PirateTarget(NativeMissionOffer offer,uint flag=1)=>
    [
        new("$MissionUtil_Contract_Assassination_Target;",$"{Seed(offer,0).ToString(CultureInfo.InvariantCulture)}+(1/2)",20,flag),
        new("$MISSIONUTIL_CONTRACT_REWARD_PER_ACTION_OPTIONAL;",F6(PirateBonus),45,flag),
        new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,flag),
    ];
    /// <summary>The template name its panels and inboxes are written with (default <see cref="Template"/>, unchanged; a name-variant family returns the stored name of the offer).</summary>
    protected virtual string ObjectiveTemplate(NativeMissionOffer offer)=>Template;
    /// <summary>The state-1 inbox text (captured "_NavBeaconInbox_001"); a family whose template has another client key names it.</summary>
    protected virtual string SignalInboxText(NativeMissionOffer offer)=>ObjectiveTemplate(offer)+"_NavBeaconInbox_001";
    /// <summary>The panel description of states 8 and 5 (captured "_Pirate_description"); a family whose template has another client key names it.</summary>
    protected virtual string PiratePanelDescription(NativeMissionOffer offer)=>ObjectiveTemplate(offer)+"_Pirate_description";
    /// <summary>The description of panel #15 (states 1, 2 and 15); empty: the captured default, Template + "_description". A family whose template
    /// has a "signal found" panel text names it.</summary>
    protected virtual string SearchPanelDescription(NativeMissionOffer offer)=>"";
    /// <summary>The text and params of an inbox objective: the captured #3 signal inbox with the body, else the #8 pirates inbox with the bonus
    /// target block. A family that adds an inbox of its own answers its index first.</summary>
    protected virtual (string Text,EdServerMissionParam[] Params) InboxContent(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Index==3?(SignalInboxText(mission.Offer),[Body(mission)]):(ObjectiveTemplate(mission.Offer)+"_PiratesInbox_001",PirateTarget(mission.Offer,0));
    /// <summary>The system of the signal source (default the destination system, as captured; the lost-cargo family delivers elsewhere and names it apart).</summary>
    protected virtual (ulong System,string Name) SignalSystem(NativeMissionOffer offer)=>(offer.DestinationSystem,offer.DestinationSystemName);
    /// <summary>Where the recovered cargo is handed in (default the giver station, as captured; the lost-cargo family: the drop-off station).</summary>
    protected virtual (ulong Market,string MarketName,double Distance,NativeMissionDestinationKind Kind,ulong System,string SystemName,ulong Faction) ReturnStation(NativeMissionOffer offer)=>
        (offer.GiverMarket,offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind,offer.GiverSystem,offer.GiverSystemName,offer.GiverFaction);
    /// <summary>Panel bits after the category: field 13 = 7 in every captured salvage panel.</summary>
    private static readonly BigInteger PanelFlags=new BigInteger(7)<<47;
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)=>Objective(mission,spec,"");
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)
    {
        var offer=mission.Offer;
        var pirateSuperpower=offer.DestinationSuperpower==0?FactionIdentity.Independent:offer.DestinationSuperpower;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1);
            case InstantProgress or VoiceNotification:return new EdServerMissionBitWriter().ToBitField();
            case CheckCargo:
                // Captured: mission, commodity, quantity, flags [1,0,1,1] (index 20: the cargo is aboard) or [1,0,0,1] (index 18, state 5).
                return new EdServerMissionBitWriter().U64(mission.MissionId).Text(offer.CargoCommodity).U32((uint)offer.CargoQuantity)
                    .Bool(true).Bool(false).Bool(spec.Index==20).Bool(true).ToBitField();
            case PlayerEvent:
                return new EdServerMissionBitWriter().Count(1).Text(PlayerEventOf(offer)).U32(BitConverter.SingleToUInt32Bits(500f)).Count(1)
                    .Text("USSCargoMission").U64(ulong.MaxValue).Text("").U64(ulong.MaxValue).U32(Seed(offer,1)).U64(mission.MissionId).U32(uint.MaxValue)
                    .Text(offer.CargoCommodity).U32(BitConverter.SingleToUInt32Bits(4f)).Bool(true).Bool(true).U32((uint)offer.CargoQuantity)
                    .U64(mission.MissionId).Count(1).U64(SignalSystem(offer).System).Bool(true).ToBitField();
            case Inbox:
            {
                var words=ContactWords(offer);var w=new EdServerMissionBitWriter();
                var (text,parameters)=InboxContent(mission,spec);
                w.U64(mission.MissionId).U32(spec.Index).Text(text).Params(parameters);
                w.U64(Category).Text(text+"_Title").Text(ObjectiveTemplate(offer)+"_Name").Bool(false).Bool(false);
                w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
                w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
                return w.U32((offer.Hash+spec.Index)|0x8000_0000).Text("").ToBitField();
            }
            case Traffic:
            {
                // Captured: one spawn record (the returning pirates) on a supercruise listener, none in normal space; tail i64 92 and no systems.
                var w=new EdServerMissionBitWriter();var supercruise=listener.Contains("-supercruise:",StringComparison.Ordinal);
                w.Count(supercruise?1:0);
                if(supercruise)
                    w.U64(mission.MissionId).U32(Seed(offer,0)).Text(PirateProfile).U64(offer.DestinationFaction).Text(offer.DestinationFactionName).U64(pirateSuperpower)
                        .U32(1).U32(BitConverter.SingleToUInt32Bits(4f)).U32(BitConverter.SingleToUInt32Bits(1f)).Text("").Bool(false).Bool(false).Bool(false);
                return w.U64(mission.MissionId).U64(offer.GiverSystem).U64(0).U64(11_482_310).U64(92).Count(0).ToBitField();
            }
            case Assassinated:return new EdServerMissionBitWriter().U32(Seed(offer,0)).Count(0).Bool(false).ToBitField();
            case EdServerMissionObjectiveCodec.Panel when spec.Index==11:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=ObjectiveTemplate(offer),Description=PiratePanelDescription(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        new("$MissionUtil_Contract_Cargo_Type;",Wrapper(offer),29,1),CargoQuantity(offer,19),
                        GoToStation(ReturnStation(offer).MarketName,ReturnStation(offer).Distance,ReturnStation(offer).Kind),new("",$"{ReturnStation(offer).Market}:{ReturnStation(offer).MarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System;",ReturnStation(offer).SystemName,39,0),new("",$"{ReturnStation(offer).System}:{ReturnStation(offer).SystemName}",22,0),
                        TimeLeft(offer.Expiry),..ReturnPanelTarget(offer),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),..OptionParams(offer),
                    ],
                    Systems=[ReturnStation(offer).System],Markets=[ReturnStation(offer).Market],Category=Category,Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.Panel:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=ObjectiveTemplate(offer),Description=spec.Index==15?SearchPanelDescription(offer):"",Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        new("$MissionUtil_Contract_Cargo_Type;",Wrapper(offer),29,1),CargoQuantity(offer,19),..(spec.Index==15?new[]{Body(mission)}:[]),
                        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",SignalSystem(offer).Name,39,0),new("",$"{SignalSystem(offer).System}:{SignalSystem(offer).Name}",22,0),
                        TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),..OptionParams(offer),
                    ],
                    Systems=[SignalSystem(offer).System],Markets=[],Category=Category,Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=ObjectiveTemplate(offer),
                    Params=[new("$MissionUtil_Contract_Cargo_Type;",Wrapper(offer),29,1),CargoQuantity(offer,19),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),..OptionParams(offer,visit:true)],
                    Kind=0,Category=Category,StationFaction=ReturnStation(offer).Faction,ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=ReturnStation(offer).Market,Flag15=ReturnFlag15,
                });
            default:throw new InvalidDataException("Salvage objective class is not served.");
        }
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>Captured RPC87: [associated pirate faction (u8 4, effect type 4, no summary), giver (EP_up)].</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
    [
        (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,true),
        (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
    ];
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>down?null:(NativeMissionServices.InteractionUp,(byte)1);
    /// <summary>Captured abandon: the giver alone, u8 4.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
    /// <summary>POLICY: the delivered mission cargo leaves the hold at the turn-in (official RPC87 s20: an empty inventory).</summary>
    public override NativeCommanderSave TurnInSave(NativeCommanderSave save,NativeMission mission)
    {
        var ship=CurrentShip(save);
        if(!ship.Cargo.Any(row=>row.Mission==mission.MissionId))return save;
        return WithShip(save,ship with{Cargo=ship.Cargo.Where(row=>row.Mission!=mission.MissionId).ToArray()},save.Snapshot.Credits);
    }
    /// <summary>POLICY: an abandoned or failed salvage leaves its recovered canisters in the hold as ordinary cargo, now stolen (INFERENCE from
    /// the client texts: 337337 "cargo is stolen when you abandon a mission that gave you cargo", "Cargo currently in transit will be marked as
    /// stolen", script "Abandoned Cargo was marked as stolen"; no official abandon with canisters aboard is captured).</summary>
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
