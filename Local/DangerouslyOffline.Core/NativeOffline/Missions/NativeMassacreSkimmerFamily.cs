using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Massacre_Skimmer (template 80002, category 62, short name "MassacreSkimmer"; opt-in key "MassacreSkimmer", registry MIS-14): kill a number of
/// skimmer drones (faction tag Skimmer) of the faction that owns a surface settlement in a nearby system, then collect the reward at the giver. Offered
/// on the ship mission board. INFERRED family: the private corpus v4 holds 9 content-unique official board offers ("_Expansion" 7, "_CivilUnrest" 2) and
/// one accepted run that was abandoned in state 0 (2026-10-26); no kill, completion or turn-in of this template was captured.
/// <para>EVIDENCE (offers, 9/9 unless counted): the record order 0 Target_Type (flag 1), 4 Kills_Required, 1 TARGET_FACTION, 39 GOTO_SETTLEMENT, 85
/// GOTO_PLANET "&lt;body&gt;:&lt;body address&gt;:&lt;ls&gt;" (body address = system | body id &lt;&lt; 55), 39 system + distance, 22 £, 23 "&lt;market&gt;:&lt;settlement&gt;",
/// 30 "", 5 TIME_LEFT, 13 combat rank, 27 "" and 30 "" (flag 1), 41 Illegal and 41 Authority warnings, then the options; the variable list in
/// <see cref="Variables"/>; tag Skimmer 8/9 with 2 or 3 kills (BossSkimmer 1/9, 1 kill); reputation = influence = 0.66 × (combat rank + 1); q38 = the
/// offer's seconds left (24.5..47 h).</para>
/// <para>EVIDENCE (accept RPC84): giver station listener empty; the ship listener [NavBeaconInterrogated#17 t0 [target system], Timeout#1 t1 (expiry,
/// kind 1), MissionExternalPanelEntry#3 t2, PlayerKillsFactionShip#2 t3 [target faction, "Skimmer", giver faction, [target system]]] in state 0; the
/// panel lists target type, kills made, settlement, planet "&lt;body&gt;:&lt;address&gt;", system, 22, 23, 30, TIME_LEFT, ASSOCIATE_ALT (the giver), the options;
/// systems [target], markets [], then category 62, u8 0, an empty second params list, false, false, u32 2, u8 0, "", the short name. Abandon (panel t2):
/// RPC87 h148 2, u70 3, b168 1, b169 0, credits 0, the giver alone with u8 4.</para>
/// <para>INFERRED (the Massacre 80001 graph, <see cref="NativeMassacreFamily"/>): every report on the Skimmer-tagged kill key is one kill (the client
/// matches its kill against the objective's faction and tag; the RPC85 carries no tag, as the captured 80001 kill reports); when the count is reached
/// the mission steps to <see cref="NativeMassacreFamily.Complete"/> (voice notification, completion inbox, collect panel) → <see cref="NativeMassacreFamily.Collect"/> → VisitStation at
/// the giver = turn-in (u70 0, [target faction down, giver up]); no timer after completion; b168 1 on every result (as the abandon); the nav beacon key
/// keeps the state (its official next state was never fired); the completion panel keeps the skimmer panel tail with the "_CollectReward_description" text.</para>
/// <para>POLICY: Skimmer targets only (no BossSkimmer); 2 or 3 kills; #reward = 50000 + kills × (45000 + 16000 × combat rank) + 0..3999 (fit over the
/// 9 offers, residual within 26k); options "credits | reputation 6.01 + 10000 | influence 6.01 + 10000" (the captured "_CivilUnrest" layout; no
/// microresource option); 36 h to complete; the "_CivilUnrest" name when the target settlement's owner is in CivilUnrest, else "_Expansion" (the
/// captured state effect record is "Boom" on both variants, so the giver's state does not pick the name; the two variants also differ by giver and by
/// target system: which one picks it is UNKNOWN); the target is a placed Odyssey
/// settlement (bodysiteId and body known) in another system, owned by neither the giver nor a superpower, whose served gameplay level names a skimmer
/// group (<see cref="NativeSkimmerLevels"/>; EVIDENCE: no mission mechanism spawns skimmers, the targets are the settlement's own), and the target faction
/// is its owner; the alternative station is a station of the target system (the settlement when it has none). No merc coins: skimmers are not pirates.
/// Not offered (POLICY): the BossSkimmer variant (1/9 official offers, 1 kill; the boss-only Military layouts) until the Skimmer tag is live-checked.</para>
/// <para>UNKNOWN until the live count (the "massacre.skimmer-target" and "massacre.kill" lines name the level and its groups): how many skimmers a level
/// spawns, whether they respawn, and whether the laser and shield variants answer the tag Skimmer. Killing them is the client's crime rule for the
/// settlement owner's drones (the offer carries the Illegal and Authority warnings); this family gives no settlement kill authority.</para>
/// </summary>
internal sealed class NativeMassacreSkimmerFamily:NativeMassacreFamily
{
    /// <summary>The commander must travel to the destination station or settlement: the board applies the far-star premium (NativeMissionPremiums).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.Destination;
    /// <summary>Own board pass after every earlier one (the rescue's pass 10 included): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=11;
    internal const string Skimmer="Skimmer",Beacon="NavBeaconInterrogated";
    /// <summary>POLICY: 36 hours (official TIME_LEFT 24.5..47 h after the board).</summary>
    internal const long SkimmerOfferSeconds=36*3600;
    /// <summary>EVIDENCE kill counts of the Skimmer offers (2 and 3).</summary>
    internal static readonly int[] SkimmerKills=[2,3];
    /// <summary>EVIDENCE: the boosted reputation / influence option value and its credits on the captured "_CivilUnrest" layout.</summary>
    internal const double BoostedEffect=6.01,MinorCredits=10_000;
    private static readonly Lazy<int?> ownerKills=new(()=>int.TryParse(Environment.GetEnvironmentVariable(KillCountVariable),NumberStyles.None,CultureInfo.InvariantCulture,out var value)
        &&value is >=1 and <=100?value:null);

    public override string Key=>"MassacreSkimmer";
    /// <summary>The skimmer fit has no standing term (its own <see cref="SkimmerReward"/>, no Cordial x2).</summary>
    internal override double CapturedStanding(double standing)=>1.0;
    public override string Template=>"Mission_Massacre_Skimmer_Expansion";
    public override ulong TemplateId=>80002;
    public override uint Category=>62;
    public override string ShortName=>"MassacreSkimmer";
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Massacre";
    /// <summary>POLICY: no material option (no 80002 layout is fitted).</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>Test mode: a settlement of the nearest other system.</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    /// <summary>EVIDENCE: b168 1 on the captured abandon; INFERRED for the progress replies and the turn-in.</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    /// <summary>POLICY "_CivilUnrest" when the target settlement's owner is in civil unrest, else "_Expansion" (see the class summary).</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>offer.DestinationState.Equals("CivilUnrest",StringComparison.OrdinalIgnoreCase)
        ?"Mission_Massacre_Skimmer_CivilUnrest":Template;
    /// <summary>Skimmers are not pirates: no merc coins (NativeMercCoinPolicy pays pirate-kill missions only).</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>0;

    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        // state 0: the captured RPC84 order and transitions
        new(NativeMissionListener.Ship,17,0,Beacon,NativeMissionTransition.Progress), // POLICY: keeps the state
        new(NativeMissionListener.Ship,1,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,3,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,2,3,Kill,NativeMissionTransition.Progress),
        // INFERRED completion (the Massacre graph)
        new(NativeMissionListener.Ship,19,0,VoiceNotification,NativeMissionTransition.Progress,Complete,Collect),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Complete),
        new(NativeMissionListener.Ship,CollectInboxIndex,2,Inbox,NativeMissionTransition.Progress,Complete), // INFERRED: the Massacre completion inbox
        new(NativeMissionListener.GiverStation,20,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Collect),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Collect),
    ];
    /// <summary>
    /// POLICY: only a kill on the state-0 key is still served after completion (the reply to the last kill can be in flight while the client fires
    /// another): it counts nothing. Every other state-0 key (the Timeout, the panel, the beacon) is refused once the mission has completed.
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>transition==3&&keyState==0&&mission.State is Complete or Collect;

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// The board inputs' settlement levels (<see cref="NativeMissionServices.WorldInputs"/>, also run by the warm-up; no draw): every placed settlement of
    /// <paramref name="destinations"/> with the gameplay level its served starsystem document names (<see cref="INativeMissionWorld.ServedSettlementLevel"/>);
    /// every other destination unchanged. A read the board budget skips leaves the level "" (no skimmer offer there). Order and count unchanged.
    /// </summary>
    internal static IReadOnlyList<NativeMissionDestination> WithLevels(INativeMissionWorld world,IReadOnlyList<NativeMissionDestination> destinations,NativeBoardBudget? budget)
    {
        var output=new NativeMissionDestination[destinations.Count];
        for(var i=0;i<destinations.Count;i++)
        {
            var value=destinations[i];
            output[i]=value.Settlement&&value.Site!=0&&value.Level.Length==0&&budget?.Allows("skimmerLevels",world.DocumentCold(value.System))!=false
                &&world.ServedSettlementLevel(value.System,value.Market) is {Length:>0 and <=128} level?value with{Level=level}:value;
        }
        return output;
    }
    /// <summary>
    /// One offer per giver (POLICY, see the class summary), at a settlement whose served level names skimmers (<see cref="NativeSkimmerLevels.HasSkimmers"/>:
    /// EVIDENCE, the targets are the settlement's own skimmers; every Tourism layout, Research_Bio Small 01 and the boss-only Military layouts have none
    /// of the Skimmer tag). No such settlement in range (or no level read): no offer.
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var settlements=context.Destinations.Where(value=>value.Settlement&&value.Site!=0&&value.BodyName.Length is >0 and <=128&&context.FreeSettlement(value)
            &&TargetSystem(context,value.System)&&value.Faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128
            &&value.MarketName.Length is >0 and <=128&&value.SystemName.Length is >0 and <=128&&NativeSkimmerLevels.HasSkimmers(value.Level)).ToArray();
        if(settlements.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var target=settlements[Draw((uint)settlements.Length)];
        var kills=ownerKills.Value??SkimmerKills[Draw((uint)SkimmerKills.Length)];
        // INFERRED tier (NativeMissionDifficulty) from the reward jitter draw (official 80002: tiers 1, 2, 6, 7).
        var draw=BitConverter.ToUInt32(context.Random(4));
        var rank=NativeMissionDifficulty.CombatTier(draw/4_000);
        var reward=SkimmerReward(rank,kills,draw%4_000);
        var alternative=context.Destinations.FirstOrDefault(value=>value.System==target.System&&!value.Settlement&&value.MarketName.Length is >0 and <=128)?.MarketName??target.MarketName;
        yield return new()
        {
            Family=Key,Expiry=context.Now+SkimmerOfferSeconds,BaseReward=reward,Options=SkimmerOptions(reward,rank),KillCount=kills,TargetTag=Skimmer,CombatRank=rank,
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,DestinationState=target.State,
            SettlementSite=target.Site,SettlementBody=target.BodyName,SettlementBodyId=target.BodyId,AltMarketName=alternative,SettlementLevel=target.Level,
        };
    }
    /// <summary>POLICY fit (see the class summary).</summary>
    internal static double SkimmerReward(int rank,int kills,uint draw)=>50_000+kills*(45_000+16_000*Math.Clamp(rank,0,8))+draw%4_000;
    /// <summary>The options: credits (boosted), reputation 6.01 + 10000, influence 6.01 + 10000; nominal effect 0.66 × (rank + 1) (EVIDENCE 9/9).</summary>
    internal static List<NativeMissionOption> SkimmerOptions(double reward,int rank)
    {
        var nominal=Math.Round(0.66*(Math.Clamp(rank,0,8)+1),6);
        return
        [
            new(){Credits=reward,Reputation=nominal,Influence=nominal,Boost=0},
            new(){Credits=MinorCredits,Reputation=BoostedEffect,Influence=nominal,Boost=1},
            new(){Credits=MinorCredits,Reputation=nominal,Influence=BoostedEffect,Boost=2},
        ];
    }
    /// <summary>The option records in the captured 80002 order: the boosted record first, then credits, state effect and the other effects.</summary>
    internal static IEnumerable<EdServerMissionParam> SkimmerOptionParams(NativeMissionOffer offer)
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
            EdServerMissionParam[] ordered=o.Boost switch{1=>[rep,reward,effect,inf],2=>[inf,reward,effect,rep],_=>[reward,effect,rep,inf]};
            foreach(var p in ordered)yield return p;
        }
    }
    private static string Planet(NativeMissionOffer offer)=>$"{offer.SettlementBody}:{NativeOnFootSettlementFamily.BodyAddress(offer).ToString(CultureInfo.InvariantCulture)}";
    private static EdServerMissionParam SkimmerTargetType(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Target_Type;","MissionUtil_FactionTag_"+offer.TargetTag,0,1);
    private static EdServerMissionParam Settlement(NativeMissionOffer offer)=>
        new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_SETTLEMENT;",offer.DestinationKind),offer.DestinationMarketName,39,0);
    /// <summary>The captured offer record order (see the class summary).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        SkimmerTargetType(offer),
        new("$MissionUtil_Contract_Kills_Required;",offer.KillCount.ToString(CultureInfo.InvariantCulture),4,1),
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
        Settlement(offer),
        new("$MISSIONUTIL_CONTRACT_GOTO_PLANET;",$"{Planet(offer)}:{F6(offer.DestinationDistance)}",85,0),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
        new("","",30,0),
        TimeLeft(offer.Expiry),
        NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),
        new("","",27,1),
        new("","",30,1),
        new("","Mission_Illegal_Warning",41,0),
        new("","Mission_Authority_Warning",41,0),
        ..SkimmerOptionParams(offer),
    ];
    /// <summary>The captured variable list (9/9 official offers, in order, with the repeated startStationSystemName and the capitalised
    /// DestinationStationSystemName).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#targettype=$MissionUtil_FactionTag_{offer.TargetTag};:#killcount={offer.KillCount.ToString(CultureInfo.InvariantCulture)}:#minorFaction={offer.GiverName}"
        +$":#factionToKill={offer.DestinationFactionName}:#altFactionToKill={offer.GiverName}:#DestinationStationSystemName={offer.DestinationSystemName}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={(offer.AltMarketName.Length>0?offer.AltMarketName:offer.DestinationMarketName)}:#altDestinationStationSystemName={offer.DestinationSystemName}"
        +$":#startStationSystemName={offer.GiverSystemName}:#destinationSettlementName={offer.DestinationMarketName}:#destinationSettlementSystemName={offer.DestinationSystemName}"
        +Contact(offer);
    /// <summary>EVIDENCE: q38 = the offer's seconds left (9/9, within the board's timing).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    /// <summary>Test mode: one kill unless <see cref="NativeMassacreFamily.KillCountVariable"/> is set, the reward re-priced for it, and the expiry.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(ownerKills.Value is null&&offer.KillCount>1)
        {
            var reward=SkimmerReward(offer.CombatRank,1,(uint)(offer.BaseReward-SkimmerReward(offer.CombatRank,offer.KillCount,0)));
            offer.KillCount=1;offer.BaseReward=reward;offer.Options=SkimmerOptions(reward,offer.CombatRank);
        }
        return true;
    }

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case Beacon:return new EdServerMissionBitWriter().Count(1).U64(offer.DestinationSystem).ToBitField();
            case EdServerMissionObjectiveCodec.Panel:return SkimmerPanel(mission);
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Params=[..SkimmerOptionParams(offer),..Optional()],Kind=2,Category=Category,StationFaction=offer.GiverFaction,
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            case Kill:
                LogProbe("massacre.skimmer-target","The kill objective of a skimmer massacre was issued (its settlement level and skimmer groups).",mission,once:true);
                return base.Objective(mission,spec,listener);
            // Timeout (expiry, kind 1), the Skimmer-tagged kill [target faction, tag, giver faction, [target system]] and the voice notification: the Massacre payloads.
            default:return base.Objective(mission,spec,listener);
        }
    }
    private static EdServerMissionParam[] Optional()=>
        [new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1)];
    /// <summary>
    /// The captured skimmer panel (EVIDENCE state 0, see the class summary). INFERRED after completion: the Massacre route back to the giver (the options,
    /// station, market, system), systems [giver], markets [giver market], expiry 0, with the same skimmer tail.
    /// </summary>
    private EdServerMissionBitField SkimmerPanel(NativeMission mission)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        var complete=mission.State is Complete or Collect;
        IReadOnlyList<EdServerMissionParam> parameters=complete
            ?[..SkimmerOptionParams(offer),..ReturnRoute(offer)]
            :[
                SkimmerTargetType(offer),
                new("$MissionUtil_SidePanel_Kills_Made;",$"$MissionUtil_SidePanel_Kills_Made_Value:#KillsMade=&{mission.Kills.ToString(CultureInfo.InvariantCulture)}:#TotalKills=&{offer.KillCount.ToString(CultureInfo.InvariantCulture)};",2,1),
                Settlement(offer),
                new("$MISSIONUTIL_CONTRACT_GOTO_PLANET;",Planet(offer),85,0),
                new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),
                new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                new("","",30,0),
                TimeLeft(offer.Expiry),
                new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                ..SkimmerOptionParams(offer),
            ];
        var w=new EdServerMissionBitWriter();
        w.Text(template+"_name").Text(complete?CompletedDescription(offer):template+"_description").Text("MISSIONUTIL_SIDEPANEL_ABANDON_MISSION");
        w.U64(complete?0:(ulong)offer.Expiry).U64(mission.MissionId).Params(parameters);
        w.Count(1).U64(complete?offer.GiverSystem:offer.DestinationSystem);
        if(complete)w.Count(1).U64(offer.GiverMarket);else w.Count(0);
        w.U64(Category).U8(0).Params([]).Bool(false).Bool(false).U32(2).U8(0).Text("").Text(ShortName);
        return w.ToBitField();
    }
}
