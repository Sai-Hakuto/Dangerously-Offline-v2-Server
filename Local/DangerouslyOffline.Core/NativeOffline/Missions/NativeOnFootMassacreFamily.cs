using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_OnFoot_Massacre_MB (template 80055, category 43, short name "OF_MB_Massacre"): an Odyssey concourse-terminal job. Kill a number of the
/// target faction's guards on foot at its settlement, then hand in at the giver station (on foot at the terminal or from the docked ship).
/// Evidence (private settlement capture 2026-10-31, GROUND-MISSIONS-STATUS.md): 2 unique 80055 offers, one accepted official run (accept on foot,
/// 15 kill reports across a death and respawn, the hand-in from the docked ship's board), the RPC90 maps of the ship, on-foot, SRV and giver-station
/// listeners, and one abandoned 80056 (Mission_OnFoot_MassacreIllegal_MB, same structure).
/// <para>EVIDENCE state chain: accept → 3 hunting [panel#1 t0, Timeout#5 t1, PlayerKillsFactionShip#4 t2]. Each kill (t2) → 5 [TriggerMessageLog#6 t0
/// "KillTitle/KillNotification", InstantProgress#0 t1]; the client fires t1 at once → 3 with the panel's KillsMade raised. The kill that reaches the
/// count → 6 [panel#2 t0, TriggerMessageLog#6 t1, InstantProgress#0 t2] → (t2) 2 deliver [panel#2 t0, Timeout#8 t1; giver station VisitStation#7 t2] with
/// the expiry pushed back by one day. Hand-in = VisitStation t2 (RewardChoice in the context). Only the target faction's NPCs count: 14 of 14 kills of
/// the target faction raised a report, the 5 kills of a Powerplay power's guards at the same settlement none. Every RPC86 h148 0, b168 0; the hand-in
/// RPC87 h148 2, u70 1, the giver alone (u8 1, an influence effect in the giver system, no summary). The objectives are served on every player listener
/// (ship, on foot, SRV), as the official maps did.</para>
/// <para>INFERRED from the 80056 abandon: panel t0 → 4 [InstantProgress#0 t0] → (t0) RPC87 with the giver alone (u8 4, u70 3, h148 2).</para>
/// <para>EVIDENCE expiry (official capture 2026-11-07, two 80055 missions that expired while the game was closed; the journal wrote MissionFailed for
/// each): at the next login the client fires the hunting Timeout (3 t1) → RPC86 h148 0, b168 0, no factions, state 0 [MissionFailedExternalPanelEntry#3
/// t0 (name, FailedPanel description, mission id, TIME_LEFT = the mission expiry, category, mission type), InstantProgress#0 t1] → (t1 at once) 1
/// [the failed panel#3 t0] → (t0, 23 min later) RPC87 h148 2, b168 0, no factions, CreditDelta 0. POLICY: the reputation penalty is applied on the
/// failing step (no reputation read was captured); the deliver Timeout (2 t1, never captured) and the expiry sweep (a mission the client cannot time
/// out) enter the same chain.</para>
/// <para>POLICY: the target is the controlling faction of an Odyssey settlement the client can render (placed body site), not the giver (INFERENCE:
/// the client fills the settlement with its owner's guards; the official target owned the settlement fought at); kill count 6..15 (official 8..15);
/// rewards (official option 1 218847..223637 credits); option 2 is the microresource option (NativeOnFootRewards: records 42/48, the 80055 item table,
/// credits option 1 − 10000 − qty × unit; the hand-in credits the ship locker and sends S50 with the locker XML, as the captured one); a kill on an older
/// hunting key still counts; merc coins as mercenary work (NativeMercCoinPolicy). Opt-in until the replay gate is green (EDO_MISSION_OPTIN=OnFootMassacre).</para>
/// </summary>
internal class NativeOnFootMassacreFamily:NativeMissionFamily
{
    /// <summary>The commander must travel to the destination station or settlement: the board applies the far-star premium (NativeMissionPremiums).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.Destination;
    internal const uint Hunting=3,Killed=5,Complete=6,Deliver=2,Abandoning=4;
    /// <summary>EVIDENCE: the expiry's failure chain states (0 → 1).</summary>
    internal const uint TimedOut=0,TimedOutShown=1;
    internal const string Kill="PlayerKillsFactionShip",Trigger="TriggerMessageLog",InstantProgress="InstantProgress",FailedPanel="MissionFailedExternalPanelEntry";
    internal const string TargetTag="AIHumanoid",MissionType="MissionType_Massacre";
    /// <summary>EVIDENCE: the delivery stage's expiry is the hunting expiry plus one day (the official panel and Timeout after the last kill).</summary>
    internal const long DeliverySeconds=86_400;
    /// <summary>POLICY: an offer lasts about eight hours (official q38 28832..29519 s on 11 on-foot offers).</summary>
    internal const long OfferSeconds=29_400;
    /// <summary>EVIDENCE (11 of 11 on-foot offers): reputation and influence 2.64; required soldier rank Gunslinger (4).</summary>
    internal const double Effect=2.64;
    internal const int SoldierRank=4;
    internal const double BoostedEffect=6.01,MinorCredits=10_000;
    /// <summary>EVIDENCE (the first 2 official 80055 offers): option 2 paid option 1's credits minus 85000 plus 15 MiningAnalytics (10000 + 15 × 5000). Used
    /// only when no row of the item table fits option 1 (option 2 then stays credits only).</summary>
    internal const double MicroresourceShare=85_000;

    public override string Key=>"OnFootMassacre";
    public override string Template=>"Mission_OnFoot_Massacre_MB";
    public override ulong TemplateId=>80055;
    public override uint Category=>43;
    public override string ShortName=>"OF_MB_Massacre";
    public override string OfferType=>Type;
    /// <summary>SD8 and panel field 21 (EVIDENCE: "MissionType_Massacre"; the illegal variant its own).</summary>
    protected virtual string Type=>MissionType;
    /// <summary>The target tag of an offer (EVIDENCE: AIHumanoid on every 80055 offer and kill report).</summary>
    protected virtual string Tag(NativeMissionOffer offer)=>TargetTag;
    /// <summary>POLICY draw ranges and the offer's target tags (the 80055 ones; a variant names its own).</summary>
    protected virtual (int Low,int High) KillRange=>(6,15);
    protected virtual (int Low,int High) RewardRange=>(200_000,260_000);
    protected virtual string[] Tags=>[TargetTag];
    protected virtual double Share=>MicroresourceShare;
    protected virtual long OfferLifetime=>OfferSeconds;
    /// <summary>The kill log texts (EVIDENCE: the 80055 TriggerMessageLog; loc keys exist per template).</summary>
    protected virtual (string Title,string Notification) KillTexts=>("Mission_OnFoot_Massacre_KillTitle","Mission_OnFoot_Massacre_KillNotification");
    /// <summary>POLICY (owner rule 2026-11-10): the job authorises the target faction's kills at the offered settlement (NativeSettlementKillAuthority).</summary>
    public override NativeSettlementKillAuthority SettlementKills=>NativeSettlementKillAuthority.Legal;
    /// <summary>OWNER REPORT (TEST 2026-11-21, a stealth massacre made the commander Wanted): the whole run until the hand-in, the count step (6) and
    /// the way back (2) included. The kill that reaches the count moves the mission to 6 by its RPC85 (UDP), which can arrive before that kill's
    /// crime/commit (HTTP); a hunting-only authority booked that last kill (and any later target kill at the settlement) as a murder. Owner rule
    /// 2026-11-10 has no state limit: the target faction's people at the job's settlement are the job. The failure chain gives none
    /// (<see cref="PenaltyApplied"/>), nor does the transient abandon step (4).</summary>
    public override bool KillAuthorityActive(NativeMission mission)=>mission.State is Hunting or Killed or Complete or Deliver;
    public override bool OnFootBoard=>true;
    public override int BoardPass=>4;
    public override byte TurnInU70=>1;
    public override byte ProgressH148=>0;
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,1,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Progress,Hunting,Abandoning),
        new(NativeMissionListener.Ship,5,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Expire,Hunting,TimedOut),
        new(NativeMissionListener.Ship,4,2,Kill,NativeMissionTransition.Progress,Hunting),

        new(NativeMissionListener.Ship,6,0,Trigger,NativeMissionTransition.Progress,Killed),
        new(NativeMissionListener.Ship,0,1,InstantProgress,NativeMissionTransition.Progress,Killed),

        new(NativeMissionListener.Ship,2,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Progress,Complete,Abandoning),
        new(NativeMissionListener.Ship,6,1,Trigger,NativeMissionTransition.Progress,Complete),
        new(NativeMissionListener.Ship,0,2,InstantProgress,NativeMissionTransition.Progress,Complete),

        new(NativeMissionListener.Ship,2,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Progress,Deliver,Abandoning),
        new(NativeMissionListener.Ship,8,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Expire,Deliver,TimedOut),
        new(NativeMissionListener.GiverStation,7,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Deliver),

        new(NativeMissionListener.Ship,0,0,InstantProgress,NativeMissionTransition.Abandon,Abandoning),

        new(NativeMissionListener.Ship,3,0,FailedPanel,NativeMissionTransition.Progress,TimedOut),
        new(NativeMissionListener.Ship,0,1,InstantProgress,NativeMissionTransition.Progress,TimedOut,TimedOutShown),
        new(NativeMissionListener.Ship,3,0,FailedPanel,NativeMissionTransition.Close,TimedOutShown),
    ];

    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        mission.State=Hunting;
        return null;
    }
    public override long? ExpiryOf(NativeMission mission)=>mission.State switch
    {
        TimedOut or TimedOutShown=>null,Complete or Deliver=>mission.Offer.Expiry+DeliverySeconds,_=>mission.Offer.Expiry,
    };
    public override bool PenaltyApplied(NativeMission mission)=>mission.State is TimedOut or TimedOutShown;
    /// <summary>POLICY: an expired mission the client did not time out itself enters the captured expiry chain (the penalty applies then, once).</summary>
    public override uint? SweepFailureState(NativeMission mission)=>TimedOut;
    /// <summary>The expiry chain runs to its close while the commander is dead (as the settlement families' failure chain): answered unchanged, its
    /// InstantProgress would be fired again and again until the respawn. Its penalty was applied on entry, so nothing applies twice.</summary>
    public override bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.State is TimedOut or TimedOutShown;
    public override bool TurnInReady(NativeMission mission)=>mission.State==Deliver&&mission.Kills>=mission.Offer.KillCount;

    /// <summary>
    /// POLICY: an RPC85 on a key the reply in flight has just replaced stays valid, so the client's reliable group is never rolled back (it would be
    /// retransmitted unchanged): a hunting kill (3 t2) while the mission is in 5, 6, 2 or 4 (a grenade kills several guards at once; it counts while
    /// hunting), the return InstantProgress (5 t1) and the delivery step (6 t2) after the mission moved on. Such a late call changes only the count.
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>(keyState,transition) switch
    {
        (Hunting,2)=>mission.State is Killed or Complete or Deliver or Abandoning,
        (Killed,1)=>mission.State is Hunting or Complete or Deliver,
        (Complete,2)=>mission.State==Deliver,
        _=>false,
    };
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        switch(spec)
        {
            case {Class:Kill}:
                if(mission.State is not(Hunting or Killed))return; // a late kill after the count was reached or while abandoning
                mission.Kills=Math.Min(mission.Offer.KillCount,mission.Kills+1);
                // The reaching kill goes straight to 6 (EVIDENCE); a late kill in 5 that reaches the count does the same, so 5 t1 cannot undo it.
                mission.State=mission.Kills>=mission.Offer.KillCount?Complete:Killed;
                return;
            case {Class:InstantProgress,State:Killed}:if(mission.State==Killed)mission.State=Hunting;return;
            case {Class:InstantProgress,State:Complete}:if(mission.State==Complete)mission.State=Deliver;return;
            case {Class:Trigger}:return;
            default:if(spec.State==mission.State&&spec.Next is {} next)mission.State=next;return;
        }
    }

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation, one offer per giver: the target is an Odyssey settlement the client can render (any system of the destination list,
    /// the current one included) whose controlling faction is not the giver and not a superpower, and that no active mission and no other offer of the
    /// board targets (<see cref="NativeMissionContext.FreeSettlement"/>; POLICY: the massacre's destination market is that settlement) (none: no offer).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var settlements=context.Destinations.Where(value=>value.Settlement&&context.FreeSettlement(value)&&value.Faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(value.Faction.Id)
            &&value.Faction.Name.Length is >0 and <=128&&value.MarketName.Length is >0 and <=128&&value.SystemName.Length is >0 and <=128
            // POLICY (Economy.SettlementStates): the faction's people are not at a settlement served offline.
            &&!value.OfflineSettlement).ToArray();
        if(settlements.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var target=settlements[Draw((uint)settlements.Length)];
        var kills=KillRange.Low+(int)Draw((uint)(KillRange.High-KillRange.Low+1));
        var reward=RewardRange.Low+Draw((uint)(RewardRange.High-RewardRange.Low+1));
        var tags=Tags;var tag=tags.Length==1?tags[0]:tags[Draw((uint)tags.Length)];
        var offer=new NativeMissionOffer
        {
            Family=Key,Expiry=context.Now+OfferLifetime,BaseReward=reward,KillCount=kills,TargetTag=tag,CombatRank=Math.Clamp(context.CombatRank,0,8),
            Options=
            [
                new(){Credits=reward,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=reward-Share,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=MinorCredits,Reputation=BoostedEffect,Influence=Effect,Boost=1},
            ],
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,DestinationState=target.State,
            SettlementState=target.SettlementPin,
        };
        NativeOnFootSettlementFamily.Microresource(Key,offer,Draw);
        yield return offer;
    }
    /// <summary>Option records in the captured order (NativeOnFootRewards.OptionParams; option 2 starts with its microresource records 42/48).</summary>
    private protected static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)=>NativeOnFootRewards.OptionParams(offer);
    private protected static readonly EdServerMissionParam Rank=new("$MissionUtil_Contract_Required_Soldier_Rank;",$"g+$MissionUtil_Soldier_Rank_Gunslinger;+{SoldierRank}",16,0);
    private protected EdServerMissionParam Target(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Target_Type;","MissionUtil_FactionTag_"+Tag(offer),0,1);
    private protected static readonly EdServerMissionParam Marker=new("","",84,0);
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..OptionParams(offer),
        TimeLeft(offer.Expiry),Rank,Target(offer),
        new("$MissionUtil_Contract_Kills_Required;",offer.KillCount.ToString(CultureInfo.InvariantCulture),4,1),
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        new("","Mission_Fine_Warning",41,0),
        new("","Mission_OnFootHelp_Massacre",83,0),
        Marker,
    ];
    /// <summary>The captured variable list (2 of 2 official 80055 offers, in order).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#TargetType=$MissionUtil_FactionTag_{Tag(offer)};:#KillCount={offer.KillCount.ToString(CultureInfo.InvariantCulture)}:#factionToKill={offer.DestinationFactionName}"+Contact(offer);
    /// <summary>EVIDENCE: q38 is the offer's seconds left (official q38 within 80 s of TIME_LEFT minus the board time).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);

    // ---------------------------------------------------------------- objectives (layouts of the official run, catalogue grammars)
    private protected static EdServerMissionParam KillsMade(NativeMission mission)=>new("$MissionUtil_SidePanel_Kills_Made;",
        $"$MissionUtil_SidePanel_Kills_Made_Value:#KillsMade=&{mission.Kills.ToString(CultureInfo.InvariantCulture)}:#TotalKills=&{mission.Offer.KillCount.ToString(CultureInfo.InvariantCulture)};",2,1);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)(ExpiryOf(mission)??offer.Expiry),1);
            case InstantProgress:return new EdServerMissionBitWriter().ToBitField();
            // EVIDENCE (the 2026-11-07 expiry): name, FailedPanel description, mission id, [TIME_LEFT = the mission expiry], category, mission type.
            case FailedPanel:return new EdServerMissionBitWriter().Text(Template+"_name").Text(Template+"_FailedPanel_description").U64(mission.MissionId)
                .Params([TimeLeft(offer.Expiry)]).U64(Category).Text(Type).ToBitField();
            // EVIDENCE: the target faction, the target tag, the giver faction, no extra ids.
            case Kill:return new EdServerMissionBitWriter().U64(offer.DestinationFaction).Text(Tag(offer)).U64(offer.GiverFaction).Count(0).ToBitField();
            case Trigger:return new EdServerMissionBitWriter().U32(4).Text(KillTexts.Title).Text(KillTexts.Notification).Text("").ToBitField();
            case EdServerMissionObjectiveCodec.Panel when spec.State==Hunting:
            {
                // EVIDENCE: the find panel; its params repeated as tail field 10 with field 9 = 2.
                EdServerMissionParam[] parameters=
                [
                    ..OptionParams(offer),Target(offer),KillsMade(mission),TimeLeft(offer.Expiry),Rank,new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
                    new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),Marker,
                ];
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=Template,Description=Template+"_FindPanel_description",Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,Params=parameters,
                    Systems=[offer.DestinationSystem],Markets=[],Category=Category,ShortName=ShortName,
                    Tail=new(2,parameters,false,false,0,0,Type),
                });
            }
            case EdServerMissionObjectiveCodec.Panel:
            {
                // EVIDENCE (states 6 and 2): the deliver panel back to the giver station, the new expiry, systems [giver, giver], field 14 = 1.
                var expiry=offer.Expiry+DeliverySeconds;
                EdServerMissionParam[] parameters=
                [
                    ..OptionParams(offer),Target(offer),KillsMade(mission),
                    new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
                    new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                    TimeLeft(expiry),Rank,new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                ];
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=Template,Description=Template+"_DeliverPanel_description",Expiry=(ulong)expiry,MissionId=mission.MissionId,Params=parameters,
                    Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,ShortName=ShortName,
                    Tail=new(0,[],false,false,0,1,Type),
                });
            }
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=Template,Params=[..OptionParams(offer),Rank],Kind=2,Category=Category,StationFaction=offer.GiverFaction,ContactSeed=offer.ContactSeed,
                    Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),
                    MissionId=mission.MissionId,Market=offer.GiverMarket,MissionType=Type,
                });
            default:throw new InvalidDataException("On-foot massacre objective class is not served.");
        }
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE: the giver alone, its influence effect in the giver system, and no summary entry.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    /// <summary>INFERRED from the 80056 abandon: the giver alone, u8 4.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
    /// <summary>POLICY (owner decision 2026-10-29: ground missions are mercenary work): the pirate-mission coins by the offer's combat rank, once per ten
    /// required kills (at least once). The official RPC87 carries no coin field.</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>
        policy.PirateMission(mission.Offer.CombatRank)*Math.Max(1,mission.Offer.KillCount/10);
}
