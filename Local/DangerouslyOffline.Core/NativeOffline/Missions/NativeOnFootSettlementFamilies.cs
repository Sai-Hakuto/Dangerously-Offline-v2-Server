using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeMissionListener;
using static DangerouslyOffline.Core.NativeMissionTransition;

namespace DangerouslyOffline.Core;

/// <summary>The target rules of <see cref="NativeOnFootSettlementRules"/>.</summary>
internal enum NativeOnFootSettlementRule{Any,LegalTarget,IllegalTarget,Production}
/// <summary>
/// Which placed settlement a terminal job may target (gap 5 of GROUND-MISSIONS-REGISTRY.md), derived from the official offers of the private captures (2026-10-31 to 2026-11-08: 445 offers, 194 settlements, targets joined with the pack; aggregates in the registry; base rate of Anarchy owners 12%).
/// <para>EVIDENCE counts of distinct settlements: legal assassination (80009, with its _Covert and _Hard offers) 34 of 34 Anarchy-owned, legal onslaught 80059 9 of 9; illegal assassination (four templates) 0 of 43 and illegal onslaught 80060 0 of 13 Anarchy-owned; heist (80041, 80042, 80043) 33 settlements, every one Industrial, Extraction or Agriculture. POLICY: applied to every terminal family of those templates; other templates show no reliable limit and stay as they were.</para>
/// <para>Off unless the token <see cref="NativeMissionGate.OptInSettlementRules"/> is named: the rule only chooses the settlement and adds no step of its own, so it does not depend on any live test of the job it filters. Test mode skips it (the owner can try any station).</para>
/// </summary>
internal static class NativeOnFootSettlementRules
{
    internal static bool Allows(NativeOnFootSettlementRule rule,NativeMissionDestination settlement)=>rule switch
    {
        NativeOnFootSettlementRule.LegalTarget=>Anarchy(settlement),
        NativeOnFootSettlementRule.IllegalTarget=>!Anarchy(settlement),
        NativeOnFootSettlementRule.Production=>Production(settlement.PrimaryEconomy),
        _=>true,
    };
    private static bool Anarchy(NativeMissionDestination settlement)=>string.Equals(settlement.Government.Trim(),"Anarchy",StringComparison.OrdinalIgnoreCase);
    /// <summary>OWNER POLICY 2026-12-20: of a war target's offers (both pools free), this many in 4 target the opponent, the rest the Anarchy pool.</summary>
    internal const uint WarOpponentShare=3;
    /// <summary>
    /// OWNER POLICY 2026-12-20 (docs/v2/WAR-ONFOOT-KILLS-1220.md; NO official evidence: the captures show at-war givers offering legal on-foot kills only
    /// against pirate-named factions): the giver's first active war or civil war of the board system (<see cref="NativeMissionContext.Conflicts"/>, the pairs
    /// the war massacre reads; pending conflicts give none) and the opponent's settlements of <paramref name="free"/> (the family's free, placed, online
    /// settlements of the destination pool, before the Anarchy rule): those in the giver's system when it has any, else those in range. (null, []) when the
    /// giver is in no war; then nothing is read or drawn and the board stays byte-identical.
    /// </summary>
    internal static (NativeMissionWar? War,NativeMissionDestination[] Enemy) WarTargets(NativeMissionContext context,StarsystemFaction giver,NativeMissionDestination[] free)
    {
        if(context.Conflicts is not {Count:>0} conflicts||conflicts.FirstOrDefault(value=>value.Opponent(giver.Id) is not null) is not {} war)return (null,[]);
        var opponent=war.Opponent(giver.Id)!;
        if(FactionIdentity.IsSuperpower(opponent.Id))return (null,[]);
        var all=free.Where(value=>value.Faction.Id==opponent.Id).ToArray();
        var home=context.System&FactionIdentity.SystemMask;
        var local=all.Where(value=>(value.System&FactionIdentity.SystemMask)==home).ToArray();
        return (war,local.Length>0?local:all);
    }
    /// <summary>The production economies, in both pack spellings ("Industrial", "$economy_Industrial;", "$economy_Agri;").</summary>
    internal static bool Production(string economy)
    {
        var letters=new string(economy.Where(char.IsAsciiLetter).ToArray());
        if(letters.StartsWith("economy",StringComparison.OrdinalIgnoreCase))letters=letters[7..];
        return letters.Equals("Industrial",StringComparison.OrdinalIgnoreCase)||letters.Equals("Extraction",StringComparison.OrdinalIgnoreCase)||letters.Equals("Agriculture",StringComparison.OrdinalIgnoreCase)||letters.Equals("Agri",StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The Odyssey concourse-terminal settlement jobs (official settlement capture 2026-10-31, GROUND-MISSIONS-STATUS.md section 9): on-foot assassination,
/// defence, collect, heist, hack download/upload, power sabotage and salvage. One table-driven base: each family is its objective table (listener,
/// index, transition, class, action, state, next), its offer/panel layouts and its special payloads, so new evidence edits a table, not code.
/// <para>EVIDENCE shared by every family (8 accepted official runs): concourse board only (RPC80 u8_10 8), SD8 "MissionType_&lt;kind&gt;", q38 = the offer's
/// seconds left; accept from the humanoid listener, RPC84 [giver station (empty), player listener]; RPC86 h148 0, b168 1, b169 0; the target is a settlement:
/// offer records 81 (settlement market), 39 GOTO_SETTLEMENT, 85 GOTO_PLANET "&lt;body&gt;:&lt;body address&gt;:&lt;ls&gt;", 39 system + distance, 22 £, 23 market,
/// 30 ""; the panel repeats them without distances (22 "&lt;address&gt;:&lt;system&gt;"); ProgressOnDistanceFromSettlement [bodysiteId, float metres, u8 0 closer /
/// 1 farther] is issued only in the target system; the settlement's bodysiteId is the one the starsystem document serves (BodySiteFields.SyntheticSiteId).</para>
/// <para>EVIDENCE failure chain (defence: the pod destroyed; collect and hack upload: the commander died on foot, PlayerDies): the failing RPC85 applies the
/// reputation penalty (giver, minus option-1 reputation) and answers state 1 [MissionFailedExternalPanelEntry t0, SendMissionObjectiveCompleteEvent t1
/// "MissionFailed", InstantProgress#0 t2]; the client fires t2 at once → 2 [failed panel t0]; its t0 (minutes later, defence) closes with RPC87 h148 2, u70 3,
/// b168 1, the giver alone u8 4 with the nominal and no second penalty. State numbers 1 and 2 in all three templates.</para>
/// <para>POLICY shared: option 1 credits drawn in the family's captured range; option 2 is the microresource option (NativeOnFootRewards: records 42/48,
/// the family's item table, credits option 1 − 10000 − qty × unit; credits only, option 1 minus the family's captured share, when no table row fits);
/// option 3 10000 credits with the 6.01 boost; the panel abandon key t0 abandons at once (RPC87 u70 3, the giver alone u8 4; INFERRED from the 80056 abandon, which
/// stepped through an InstantProgress state first); a Timeout on the mission expiry enters the failure chain (INFERRED from the captured on-foot expiries 80083, 80055 and 80017: RPC86 failure chain, then the close; it failed at once with RPC87 before 2026-11-16, closing the mission without a journal MissionFailed); PlayerCommittedCrime keeps the state; merc coins as
/// mercenary work for the combat jobs (assassination, defence) only. Opt-in until a
/// replay gate exists (EDO_MISSION_OPTIN=OnFootAssassination,OnFootDefence,OnFootCollect,OnFootHeist,OnFootHackDownload,OnFootHackUpload,
/// OnFootSabotage,OnFootSalvage,OnFootSalvageAbandoned).</para>
/// </summary>
internal abstract class NativeOnFootSettlementFamily:NativeMissionFamily
{
    /// <summary>The commander must travel to the destination station or settlement: the board applies the far-star premium (NativeMissionPremiums).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.Destination;
    internal const string InstantProgress="InstantProgress",Dies="PlayerDies",Event="ProgressOnEventRecieved",Encounter="RequestEncounter",
        Crime="PlayerCommittedCrime",Distance="ProgressOnDistanceFromSettlement",Assassinates="PlayerAssassinatesShip",Escapes="PlayerFailsToAssassinateShip",
        Flees="PlayerFleesHumanoid",Trigger="TriggerMessageLog",Complete="SendMissionObjectiveCompleteEvent",FailedPanel="MissionFailedExternalPanelEntry",
        TimeToMarket="CalculateTimeToMarket",Check="CheckPlayerMicroResources",Grant="GrantAuthorisationLevel",Panel=EdServerMissionObjectiveCodec.Panel,Timeout=EdServerMissionObjectiveCodec.Timeout,
        Visit=EdServerMissionObjectiveCodec.VisitStation;
    /// <summary>EVIDENCE: the failure chain's states in every captured template but sabotage (0 → 1, <see cref="FailedState"/>).</summary>
    internal const uint Failed=1,FailedShown=2;
    /// <summary>
    /// The job needs a settlement served powered down (Offline or Offline_Damaged_Human, <see cref="SettlementStates"/>): the abandoned salvage, the offline
    /// hack download and the scavenger onslaught. REC (the official rule): an offline settlement keeps all its services and missions.target, so the state
    /// alone tells these jobs' targets; PROVEN (client scripts): their encounters read the place as abandoned (no staff, the reactor down, scavengers).
    /// POLICY: every other on-foot job skips an offline settlement (its owner's people are not there). Default false.
    /// </summary>
    internal virtual bool TargetsOfflineSettlement=>false;
    /// <summary>Family rule of the settlement target (gap 5, <see cref="NativeOnFootSettlementRules"/>). Default none.</summary>
    protected virtual NativeOnFootSettlementRule TargetRule=>NativeOnFootSettlementRule.Any;
    /// <summary>Whether <see cref="TargetRule"/> applies whatever the opt-in and the test mode (owner rule 2026-11-10: the onslaught must not send the
    /// commander against a lawful settlement on a legal job). Default false: the rule follows <see cref="NativeMissionGate.OptInSettlementRules"/>.</summary>
    protected virtual bool MandatoryTargetRule=>false;
    /// <summary>OWNER POLICY 2026-12-20 (docs/v2/WAR-ONFOOT-KILLS-1220.md): the legal job may also target its giver's war opponent
    /// (<see cref="NativeOnFootSettlementRules.WarTargets"/>). Default false; the legal assassinations (neutral texts) say true.</summary>
    internal virtual bool TargetsWarOpponent=>false;
    /// <summary>POLICY (owner rule 2026-11-10): a job whose target rule is the legal one authorises the target faction's kills at its settlement, the illegal
    /// one makes them illegal work (<see cref="NativeSettlementKillAuthority"/>); the other jobs leave them to the normal rules.</summary>
    public override NativeSettlementKillAuthority SettlementKills=>TargetRule switch
    {
        NativeOnFootSettlementRule.LegalTarget=>NativeSettlementKillAuthority.Legal,NativeOnFootSettlementRule.IllegalTarget=>NativeSettlementKillAuthority.Illegal,
        _=>IllegalWork?NativeSettlementKillAuthority.Illegal:NativeSettlementKillAuthority.None,
    };
    /// <summary>OWNER RULE (2026-11-10, rule 2: an illegal on-foot job never makes the commander Wanted; one small reputation loss with the settlement's
    /// owner per mission): a job that is itself illegal work against its settlement's owner (the covert heist, hack download and upload, power sabotage,
    /// the illegal salvage at an abandoned settlement) holds <see cref="NativeSettlementKillAuthority.Illegal"/> over the owner's crimes at that settlement
    /// even with no target rule. Default false.</summary>
    // IllegalWork is the public NativeMissionFamily.IllegalWork (overridden below by the illegal item jobs), so shared mission code (live impact, premiums) sees it too.
    /// <summary>A legal authority holds only in a state whose objectives listen for crimes (EVIDENCE: the 80009 hunt, attacked and leave states; the 80059
    /// clearance and leave states: the job's states at the settlement) and, when it comes from <see cref="TargetRule"/>, only for an offer the rule placed
    /// (review 2026-11-10: a legal job must not license murder at a lawful settlement it was not placed at). An illegal authority holds in every state
    /// of the running job, placed by its rule or not (OWNER REPORT TEST 2026-11-21: an illegal assassination offered without the settlement-rule opt-in
    /// booked its kills as murders; owner rule 2: illegal work never makes the commander Wanted). The failure chain gives none (the caller checks
    /// <see cref="NativeMissionFamily.PenaltyApplied"/>).</summary>
    public override bool KillAuthorityActive(NativeMission mission)=>SettlementKills==NativeSettlementKillAuthority.Illegal
        ||(TargetRule==NativeOnFootSettlementRule.Any||mission.Offer.TargetRuleApplied)&&ListensForCrimes(mission.State);
    /// <summary>States where the job's fight happens (default: the states with a PlayerCommittedCrime objective).</summary>
    protected virtual bool ListensForCrimes(uint state)=>Objectives.Any(spec=>spec.State==state&&spec.Class==Crime);
    /// <summary>The family's failure chain states (EVIDENCE: 1 → 2, the sabotage 80071 0 → 1).</summary>
    protected virtual uint FailedState=>Failed;
    protected virtual uint FailedShownState=>FailedShown;
    /// <summary>The failure chain (EVIDENCE shape, the family's own panel and event indices and states).</summary>
    internal static NativeMissionObjectiveSpec[] FailureChain(ushort panel,ushort complete,ushort instant=0,uint failed=Failed,uint shown=FailedShown)=>
    [
        new(Ship,panel,0,FailedPanel,Progress,failed),new(Ship,complete,1,Complete,Progress,failed),new(Ship,instant,2,InstantProgress,Progress,failed,shown),
        new(Ship,panel,0,FailedPanel,Close,shown),
    ];
    /// <summary>EVIDENCE: the deliver stage's expiry is the mission expiry plus one day (assassination panel after the kill, as the on-foot massacre).</summary>
    internal const long DeliverySeconds=86_400;
    /// <summary>EVIDENCE distances (float metres): approach 2500 closer (assassination, collect, defence), leave 3000 farther (assassination after the
    /// kill), 90000 farther (defence while defending).</summary>
    internal const float ApproachMetres=2500f,LeaveMetres=3000f,FarMetres=90000f;
    internal const double MinorCredits=10_000,BoostedEffect=6.01;

    public override bool OnFootBoard=>true;
    public override int BoardPass=>7;
    public override byte TurnInU70=>1;
    public override byte ProgressH148=>0;
    public override string OfferType=>MissionType;
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[GiverStation,Ship];
    public override bool CloseListsPenalty=>true;
    public override bool EngineerInvite=>false;
    public override bool PenaltyApplied(NativeMission mission)=>mission.State==FailedState||mission.State==FailedShownState;
    /// <summary>POLICY: an expired job the client cannot time out itself (a state without a Timeout, the defence briefing) enters the shared failure chain,
    /// as a failure the client reports does (EVIDENCE: the chain's objectives are what the client fires after any captured failure).</summary>
    public override uint? SweepFailureState(NativeMission mission)=>FailedState;
    /// <summary>The family's own failure chain also takes a client Fail objective (the assassination target's escape: owner decision 2026-11-22, a failed
    /// mission stays listed as failed), so the shared chain (NativeMissionFailureChain) is not added.</summary>
    public override bool UsesFailureChain=>false;
    /// <summary>The on-foot death fails the job whichever arrives first, the death report (HTTP) or its PlayerDies RPC85 (UDP), and the failure chain
    /// runs to its close while the commander is dead (Fable audit 2026-11-12: a dead commander's PlayerDies changed nothing, and an InstantProgress of the
    /// failure chain answered unchanged was fired again and again). The penalty still applies once: PlayerDies acts only in a state that lists it, and a
    /// late PlayerDies key of that state is answered without an action.</summary>
    public override bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Class==Dies&&spec.Action==NativeMissionTransition.Expire||spec.State==FailedState||spec.State==FailedShownState;
    /// <summary>EVIDENCE: the failed panel lists TIME_LEFT on the hack upload, nothing on collect and defence.</summary>
    protected virtual bool FailedPanelTimeLeft=>false;

    /// <summary>The state the accept starts in (EVIDENCE: each template's RPC84 key).</summary>
    protected abstract uint AcceptState{get;}
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        mission.State=AcceptState;
        return null;
    }
    /// <summary>"MissionType_&lt;kind&gt;" (offer SD8, panel field 15, VisitStation field 21).</summary>
    protected abstract string MissionType{get;}
    /// <summary>Captured base reputation and influence effect of the family's accepted offer.</summary>
    protected abstract double Effect{get;}
    /// <summary>Required rank record: (key, name, n); soldier rank (type 16) unless the family uses the trade rank (type 14, collect).</summary>
    protected abstract (string Name,int Rank) RequiredRank{get;}
    /// <summary>The rank of one offer (default <see cref="RequiredRank"/>; a family with two captured tiers chooses per offer).</summary>
    protected virtual (string Name,int Rank) RequiredRankOf(NativeMissionOffer offer)=>RequiredRank;
    protected virtual bool TradeRank=>false;
    /// <summary>POLICY option 1 credits range (captured offers of the family) and the captured option-1 minus option-2 share.</summary>
    protected abstract (int Low,int High) RewardRange{get;}
    protected abstract double MicroresourceShare{get;}
    /// <summary>POLICY offer lifetime (official q38: about 22000 s or 25500 s by family; defence 3000 s).</summary>
    protected virtual long OfferSeconds=>25_500;
    /// <summary>The mission item (symbol, "GOODS" or "DATA"), or null for a job without one.</summary>
    protected virtual (string Symbol,string Kind)? Item=>null;
    protected virtual (string Symbol,string Kind)? ItemFor(NativeMissionOffer offer)=>Item;
    /// <summary>The captured offer and panel record orders and the offer variable keys.</summary>
    protected abstract Token[] OfferLayout{get;}
    protected abstract Token[] PanelLayout{get;}
    protected abstract string[] VariableKeys{get;}
    /// <summary>The panel of a state: description stem ("Travel" → "&lt;template&gt;_TravelPanel_description"), whether it is the deliver panel, field 9.</summary>
    protected abstract (string Stem,bool Deliver,byte Field9) PanelOf(uint state);
    /// <summary>States whose expiry is the deliver one (mission expiry plus one day).</summary>
    protected abstract bool Delivering(uint state);
    /// <summary>The RPC84 element (interactable kind, slot indices) the job uses at the settlement, or null.</summary>
    protected virtual (string Kind,byte[] Slots)? Element=>null;
    /// <summary>A family payload for its own classes (events, encounters, targets), or null for the shared ones.</summary>
    protected virtual EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)=>null;
    /// <summary>Objectives issued only on the ship listener (EVIDENCE: the assassination's zero Timeouts).</summary>
    protected virtual bool ShipOnly(NativeMissionObjectiveSpec spec)=>false;
    /// <summary>Objectives issued only on the on-foot listener (EVIDENCE: the abandoned-settlement salvage's GrantAuthorisationLevel).</summary>
    protected virtual bool HumanoidOnly(NativeMissionObjectiveSpec spec)=>false;
    /// <summary>The target panel's record order in a state (EVIDENCE: one order for every state except where a family captured another).</summary>
    protected virtual Token[] PanelLayoutOf(uint state)=>PanelLayout;
    /// <summary>
    /// The deliver panel's expiry and records. EVIDENCE: assassination (and the on-foot massacre) show the mission expiry plus one day and end with
    /// ASSOCIATE_ALT; the item job (abandoned-settlement salvage 80086, the only completed one) keeps the mission expiry, lists the mission item (65) after
    /// the options and ends with DELIVERTO.
    /// </summary>
    protected virtual bool ItemDeliverPanel=>false;

    internal enum Kind{Options,Market81,Item,Target75,Settlement,Planet,System,Pound,Market23,Empty30,Time,Rank,Marker,TargetFaction,DeliverTo,Associate,AssociateAlt,
        Material76,Urgent88,Sled87,Wing66,Object86,Poi82,Authorisation77,Warning,Tip,Help}
    internal readonly record struct Token(Kind Kind,string Key="");
    internal static Token T(Kind kind,string key="")=>new(kind,key);

    public override long? ExpiryOf(NativeMission mission)=>mission.State==FailedState||mission.State==FailedShownState?null:Delivering(mission.State)?mission.Offer.Expiry+DeliverySeconds:mission.Offer.Expiry;
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        (!ShipOnly(spec)||listener.StartsWith("localplayer_ship:",StringComparison.Ordinal))&&(!HumanoidOnly(spec)||listener.StartsWith("localplayer_humanoid:",StringComparison.Ordinal))
        &&(spec.Class!=Distance||NativeAssassinateFamily.ListenerSystem(listener) is {} system&&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask));

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation, one offer per giver: the target is a placed Odyssey settlement (bodysiteId and body known, so the client can render it
    /// and the distance objectives can name it) of any destination system, owned by a faction that is neither the giver nor a superpower, and not
    /// targeted by an active mission or another offer of the board (<see cref="NativeMissionContext.FreeSettlement"/>).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var settlements=context.Destinations.Where(value=>value.Settlement&&value.Site!=0&&context.FreeSettlement(value)&&value.BodyName.Length is >0 and <=128&&value.Faction.Id!=giver.Id
            &&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128&&value.MarketName.Length is >0 and <=128&&value.SystemName.Length is >0 and <=128
            // The abandoned / offline jobs only at a settlement served offline; every other job only at one served online (SettlementStates).
            &&value.OfflineSettlement==TargetsOfflineSettlement).ToArray();
        var ruled=TargetRule!=NativeOnFootSettlementRule.Any&&(MandatoryTargetRule||context.SettlementRules&&context.Test is not {Enabled:true});
        // OWNER POLICY 2026-12-20 (WarOpponentTargets): the opponent's free settlements of a giver at war, read before the Anarchy rule filters the pool.
        var (war,enemy)=ruled&&TargetsWarOpponent?NativeOnFootSettlementRules.WarTargets(context,giver,settlements):(null,[]);
        if(ruled)settlements=settlements.Where(value=>NativeOnFootSettlementRules.Allows(TargetRule,value)).ToArray();
        if(settlements.Length==0&&enemy.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        NativeMissionDestination target;
        // Peace (or no free enemy settlement): the peacetime draw, unchanged.
        if(enemy.Length==0)target=settlements[Draw((uint)settlements.Length)];
        else
        {
            // At war: the same single draw (so the giver's later draws keep their place): its low two bits choose the opponent (WarOpponentShare of 4)
            // or the Anarchy pool, the rest the settlement.
            var roll=Draw(1u<<30);
            var pool=settlements.Length==0||roll%4<NativeOnFootSettlementRules.WarOpponentShare?enemy:settlements;
            target=pool[(roll/4)%(uint)pool.Length];
        }
        // An Anarchy-governed opponent's settlement drawn from the Anarchy pool is still the war target.
        var conflict=war is {} fought&&target.Faction.Id==fought.Opponent(giver.Id)?.Id?fought.Civil?NativeMassacreConflictFamily.CivilWar:NativeMassacreConflictFamily.War:null;
        var (low,high)=RewardRange;var reward=low+Draw((uint)(high-low+1));
        var offer=new NativeMissionOffer
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,CombatRank=Math.Clamp(context.CombatRank,0,8),
            Options=
            [
                new(){Credits=reward,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=reward-MicroresourceShare,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=MinorCredits,Reputation=BoostedEffect,Influence=Effect,Boost=1},
            ],
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,DestinationState=target.State,
            SettlementSite=target.Site,SettlementBody=target.BodyName,SettlementBodyId=target.BodyId,TargetRuleApplied=ruled,SettlementState=target.SettlementPin,
            ConflictType=conflict,
            // Name seeds the client turns into NPC names (assassination target; the variables' second pilot): 24-bit like the captured ones.
            PilotSeeds=[Draw(1u<<22)+1,Draw(1u<<22)+1],
        };
        Generated(offer,context,Draw);
        Microresource(Key,offer,Draw);
        yield return offer;
    }
    /// <summary>
    /// Option 2's microresource (NativeOnFootRewards, EVIDENCE: every on-foot offer carries one there): a row of the family's table drawn after every other
    /// draw of the offer; option 2 stays credits only when no row fits option 1.
    /// </summary>
    internal static void Microresource(string family,NativeMissionOffer offer,Func<uint,uint> draw)
    {
        if(offer.Options.Count<2)return;
        if(NativeOnFootRewards.Draw(family,offer.Options[0].Credits,draw) is {} row)NativeOnFootRewards.Apply(offer.Options[1],row,offer.Options[0].Credits);
    }
    /// <summary>Family additions to a generated offer.</summary>
    protected virtual void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw){}

    /// <summary>Option records in the captured order (NativeOnFootRewards.OptionParams: a microresource option starts with its records 42/48; an option
    /// stored credits-only before the microresource existed keeps the boosted mark on its credits record).</summary>
    internal static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)=>NativeOnFootRewards.OptionParams(offer);
    internal static ulong BodyAddress(NativeMissionOffer offer)=>(offer.DestinationSystem&FactionIdentity.SystemMask)|((ulong)offer.SettlementBodyId<<55);
    private EdServerMissionParam RankParam(NativeMissionOffer offer)
    {
        var (name,rank)=RequiredRankOf(offer);
        return TradeRank?new("$MissionUtil_Contract_Required_Trade_Rank;",$"g+$MissionUtil_Trade_Rank_{name};+{rank}",14,0)
            :new("$MissionUtil_Contract_Required_Soldier_Rank;",$"g+$MissionUtil_Soldier_Rank_{name};+{rank}",16,0);
    }
    /// <summary>One record of the offer (<paramref name="panel"/> false) or of a target panel (true), from the captured layouts.</summary>
    private IEnumerable<EdServerMissionParam> Records(NativeMissionOffer offer,Token token,bool panel)
    {
        var system=offer.DestinationSystem.ToString(CultureInfo.InvariantCulture);
        switch(token.Kind)
        {
            case Kind.Options:foreach(var p in OptionParams(offer))yield return p;break;
            case Kind.Market81:yield return new("",offer.DestinationMarket.ToString(CultureInfo.InvariantCulture),81,0);break;
            case Kind.Item when ItemFor(offer) is {} item:
                yield return panel?new($"$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_{item.Kind};",$"{item.Symbol},1",65,1)
                    :new($"$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_{item.Kind};",$"${item.Symbol}_Name; (1) ",2,1);
                break;
            case Kind.Target75:yield return new("$MissionUtil_Contract_Assassination_Target;",offer.PilotSeeds[0].ToString(CultureInfo.InvariantCulture),75,panel?0u:1u);break;
            case Kind.Settlement:yield return new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_SETTLEMENT;",offer.DestinationKind),offer.DestinationMarketName,39,0);break;
            case Kind.Planet:
                yield return new("$MISSIONUTIL_CONTRACT_GOTO_PLANET;",panel?$"{offer.SettlementBody}:{BodyAddress(offer)}":$"{offer.SettlementBody}:{BodyAddress(offer)}:{F6(offer.DestinationDistance)}",85,0);
                break;
            case Kind.System:
                yield return new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",panel?offer.DestinationSystemName
                    :$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0);
                break;
            case Kind.Pound:
                yield return panel?new("",$"{system}:{offer.DestinationSystemName}",22,0):new(new EdServerMissionText([0xA3]),Latin1Pound(system,offer.DestinationSystemName),22,0);
                break;
            case Kind.Market23:yield return new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0);break;
            case Kind.Empty30:yield return new("","",30,0);break;
            case Kind.Time:yield return TimeLeft(offer.Expiry);break;
            case Kind.Rank:yield return RankParam(offer);break;
            case Kind.Marker:yield return new("","",84,0);break;
            case Kind.TargetFaction:yield return new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1);break;
            case Kind.DeliverTo:yield return new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.GiverName,1,1);break;
            case Kind.Associate:yield return new("$MISSIONUTIL_CONTRACT_ASSOCIATE;",offer.GiverName,1,1);break;
            case Kind.AssociateAlt:yield return new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1);break;
            case Kind.Material76 when ItemFor(offer) is {} item:yield return new("$MISSIONUTIL_CONTRACT_REQUIRED_MATERIAL_SPACE;",$"{item.Symbol},1",76,0);break;
            case Kind.Urgent88:yield return new("","MissionUtil_UrgentMission",88,0);break;
            case Kind.Sled87:yield return new("$Mission_OnFoot_Defence_SledContents_Header;",$"$Mission_OnFoot_Defence_SledContents_{SledContents(offer)};",87,1);break;
            case Kind.Wing66:yield return new("","MissionUtil_Contract_WingRecommended",66,0);break;
            case Kind.Object86:yield return new("$MISSIONUTIL_CONTRACT_REQUIRED_OBJECT;",token.Key,86,1);break;
            // EVIDENCE (80086): the settlement and the authorisation level the GrantAuthorisationLevel objective gives (3).
            case Kind.Authorisation77:yield return new("$MISSIONUTIL_CONTRACT_GRANT_AUTHORISATION_LEVEL;",$"{offer.DestinationMarketName}+3",77,1);break;
            case Kind.Poi82:yield return new("$MISSIONUTIL_CONTRACT_GOTO_PLANET;",$"{system}:{offer.SettlementSite}:{(panel?0:1)}",82,0);break;
            case Kind.Warning:yield return new("",token.Key,41,0);break;
            case Kind.Tip:yield return new("",token.Key,40,0);break;
            case Kind.Help:yield return new("",token.Key,83,0);break;
        }
    }
    /// <summary>The defence sled contents named by record 87 and the encounter override (EVIDENCE: EscapePod accepted; StandardCanister and LiquidCanister offered).</summary>
    protected virtual string SledContents(NativeMissionOffer offer)=>"EscapePod";
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>OfferLayout.SelectMany(token=>Records(offer,token,false)).ToArray();
    private IReadOnlyList<EdServerMissionParam> TargetPanel(NativeMissionOffer offer,uint state)=>PanelLayoutOf(state).SelectMany(token=>Records(offer,token,true)).ToArray();
    public override string Variables(NativeMissionOffer offer)=>string.Concat(VariableKeys.Select(key=>$":#{key}="+(key switch
    {
        "startStationName"=>offer.GiverMarketName,
        "startSystemName" or "startStationSystemName" or "StartStationSystemName" or "HandInSystemName"=>offer.GiverSystemName,
        "DestinationSystemName" or "destinationSettlementSystemName"=>offer.DestinationSystemName,
        "destinationSettlementName"=>offer.DestinationMarketName,
        "CommodityName"=>ItemFor(offer) is {} item?$"${item.Symbol}_Name;":"",
        "CommodityQuantity"=>"1",
        "pilotName1"=>$"HumanoidAINameSeed+{offer.PilotSeeds[0]}+SeedEnd",
        "pilotName2"=>$"pilotNameSeed+{offer.PilotSeeds[1]}+SeedEnd",
        "minorFaction"=>offer.GiverName,
        "factionToKill"=>offer.DestinationFactionName,
        "PrimaryMissionType"=>$"${MissionType};",
        _=>throw new InvalidDataException("On-foot variable key is not served."),
    })))+Contact(offer);
    /// <summary>EVIDENCE: q38 is the offer's seconds left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    public override IReadOnlyList<EdServerMissionVariableElement> AcceptElements(NativeMission mission)=>Element is {} element
        ?[new(mission.Offer.SettlementSite,[new(element.Kind,1,new EdServerMissionText(element.Slots))])]:[];

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(Special(mission,spec) is {} special)return special;
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case Panel:return PanelPayload(mission,spec.State);
            case Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)(ExpiryOf(mission)??0),1);
            case InstantProgress or Dies:return new EdServerMissionBitWriter().ToBitField();
            case FailedPanel:
                // EVIDENCE (defence): name, FailedPanel description, mission id, no params, category, mission type.
                return new EdServerMissionBitWriter().Text(TemplateFor(offer)+"_name").Text(TemplateFor(offer)+"_FailedPanel_description").U64(mission.MissionId)
                    .Params(FailedPanelTimeLeft?[TimeLeft(offer.Expiry)]:[]).U64(Category).Text(MissionType).ToBitField();
            case Complete when spec.State==FailedState:return CompletePayload("MissionFailed");
            // EVIDENCE (collect): [mission id, item symbol, quantity 1, true, true]; the client fires it once it holds the item.
            case Check when ItemFor(offer) is {} item:return new EdServerMissionBitWriter().U64(mission.MissionId).Text(item.Symbol).U32(1).Bool(CheckHolds).Bool(true).ToBitField();
            case Visit:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Params=[..OptionParams(offer),RankParam(offer),..VisitTail(offer)],Kind=2,Category=Category,StationFaction=offer.GiverFaction,ContactSeed=offer.ContactSeed,
                    Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),
                    MissionId=mission.MissionId,Market=offer.GiverMarket,MissionType=MissionType,
                });
            default:throw new InvalidDataException("On-foot settlement objective class is not served.");
        }
    }
    /// <summary>VisitStation params after the options and the rank (default none; EVIDENCE 80059: TIME_LEFT with the mission expiry).</summary>
    protected virtual IEnumerable<EdServerMissionParam> VisitTail(NativeMissionOffer offer)=>[];
    /// <summary>ProgressOnDistanceFromSettlement [bodysiteId, float metres, u8 0 closer / 1 farther].</summary>
    internal static EdServerMissionBitField DistancePayload(NativeMissionOffer offer,float metres,bool farther)=>
        new EdServerMissionBitWriter().U64(offer.SettlementSite).U32(BitConverter.SingleToUInt32Bits(metres)).U8(farther?(byte)1:(byte)0).ToBitField();
    /// <summary>ProgressOnEventRecieved ["&lt;event&gt;&amp;&lt;mission id&gt;", 0, ulong.MaxValue, false ×3] (EVIDENCE: assassination aggro, defence failed/complete).</summary>
    internal static EdServerMissionBitField EventPayload(NativeMission mission,string name)=>
        new EdServerMissionBitWriter().Text($"{name}&{mission.MissionId}").U64(0).U64(ulong.MaxValue).Bool(false).Bool(false).Bool(false).ToBitField();
    /// <summary>RequestEncounter [encounter, bodysiteId, override XML documents, u64].</summary>
    internal static EdServerMissionBitField EncounterPayload(NativeMissionOffer offer,string encounter,IReadOnlyList<string> overrides,ulong tail)
    {
        var w=new EdServerMissionBitWriter().Text(encounter).U64(offer.SettlementSite).Count(overrides.Count);
        foreach(var text in overrides)w.Text(text);
        return w.U64(tail).ToBitField();
    }
    /// <summary>The mission-type override document (EVIDENCE: indented with a tab on the defence, one space on assassination and collect).</summary>
    internal static string MissionTypeOverride(string missionType,string indent=" ")=>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<StringNameOveride>\n{indent}<label>MissionTypeStringFamily</label>\n{indent}<data>{missionType}</data>\n</StringNameOveride>\n";
    /// <summary>The CheckPlayerMicroResources first bool: true = fires once the item is held (EVIDENCE collect); a family that consumes the item says false.</summary>
    protected virtual bool CheckHolds=>true;
    internal static EdServerMissionBitField CompletePayload(string name)=>new EdServerMissionBitWriter().Text(name).ToBitField();

    private EdServerMissionBitField PanelPayload(NativeMission mission,uint state)
    {
        var offer=mission.Offer;var (stem,deliver,field9)=PanelOf(state);
        if(deliver)
        {
            // EVIDENCE (assassination states 12 and 3, as the on-foot massacre): back to the giver station, the deliver expiry, systems [giver, giver].
            var expiry=ItemDeliverPanel?offer.Expiry:offer.Expiry+DeliverySeconds;
            EdServerMissionParam[] parameters=
            [
                ..OptionParams(offer),..(ItemDeliverPanel?Records(offer,T(Kind.Item),true):[]),
                new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
                new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                TimeLeft(expiry),RankParam(offer),new(ItemDeliverPanel?"$MISSIONUTIL_CONTRACT_DELIVERTO;":"$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
            ];
            return EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=TemplateFor(offer),Description=$"{TemplateFor(offer)}_{stem}Panel_description",Expiry=(ulong)expiry,MissionId=mission.MissionId,Params=parameters,
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,ShortName=ShortName,Tail=new(field9,[],false,false,0,1,MissionType),
            });
        }
        var target=TargetPanel(offer,state);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=TemplateFor(offer),Description=$"{TemplateFor(offer)}_{stem}Panel_description",Expiry=(ulong)(ExpiryOf(mission)??0),MissionId=mission.MissionId,Params=target,
            Systems=PanelSystems(offer,state),Markets=[],Category=Category,ShortName=ShortName,Tail=new(field9,target,false,false,0,0,MissionType),
        });
    }
    /// <summary>Panel field 6 (EVIDENCE: the target system on the travel panels of sabotage, upload, heist, download, salvage; none on assassination).</summary>
    protected virtual IReadOnlyList<ulong> PanelSystems(NativeMissionOffer offer,uint state)=>[offer.DestinationSystem];

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE (the assassination and abandoned-settlement salvage hand-ins, as the on-foot massacre): the giver alone (u8 1), one effect of type 1
    /// at the giver system worth the option-1 reputation, no summary.
    /// <para>OWNER POLICY 2026-12-20 (a war target, <see cref="NativeMissionOffer.ConflictType"/> set): then the opponent down (u8 4) with the same option's
    /// reputation and influence in the conflict system (the giver's), the order of the captured war massacre turn-in (giver up, opponent down); also after
    /// the war ended.</para></summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>mission.Offer.ConflictType is null
        ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)]
        :[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
          (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.GiverSystem,false,true)];
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    /// <summary>EVIDENCE (defence failure RPC87): the giver alone, u8 4, the nominal (option 1 reputation).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}

/// <summary>
/// Mission_OnFoot_Assassination_MB (template 80009, category 41, "OF_MB_Assassination"): kill a named NPC at a settlement and leave, then hand in at the giver.
/// <para>EVIDENCE (one official run 2026-10-31, accept to the hand-in): accept → 0 [panel#3 t0, Timeout#20
/// t1; on the ship listener only Timeout#14 t3 at time 0] → (the client fires t3 on boarding) 10 [panel#3, Timeout#20; in the target system
/// ProgressOnDistanceFromSettlement#15 t2 2500 m closer] → 4 [panel#5 Find, Timeout#20, PlayerDies#11 t2, PlayerAssassinatesShip#10 t3, PlayerFailsToAssassinateShip#12
/// t4, ProgressOnEventRecieved#16 t5 "AssassinationTargetAggro&amp;id", RequestEncounter#18 t6 "ME_SpawnAssTarget" (fired on every listener switch with context
/// Choice 1; the state stays), PlayerCommittedCrime#42 t7] → (t5, the target aggroed) 6 [panel#7 Attacked, Timeout#20, PlayerFleesHumanoid#13 t2, PlayerDies#11 t3,
/// PlayerAssassinatesShip#10 t4, PlayerFailsToAssassinateShip#12 t5, TriggerMessageLog#21 t6 (2, PlayerAggression description, title, ""), PlayerCommittedCrime#42
/// t7] → (t4, the kill; journal MissionRedirected) 12 [panel#6 Deliver (expiry + 1 day, field 9 0, field 14 1), Timeout#20 t1 (the old expiry), PlayerDies#11 t2,
/// ProgressOnDistanceFromSettlement#17 t3 3000 m farther, Timeout#14 t4 at 0 on the ship only (fired, the state stays), PlayerCommittedCrime#42 t5] → (t3, left the
/// settlement) 3 [panel#6 Deliver, Timeout#31 t1 (deliver expiry), SendMissionObjectiveCompleteEvent#23 t3 "PlayerLeavesSettlement"]. The target's name seed
/// (variables pilotName1 HumanoidAINameSeed) is the u32 of the kill, escape, flee and crime objectives and the AiOverride nameSeed.</para>
/// <para>EVIDENCE hand-in (the same run, from the docked ship's board at the giver station): VisitStation#22 t2 on the giver station listener in state 3 (kind 2,
/// category 41, field 21 MissionType_Assassination); RPC85 context RewardChoice, PercentComplete 1.0, TotalCashReward 0; RPC87 h148 2, b168 1, the giver alone
/// (u8 1, effect type 1 = the option-1 reputation at the giver system, no summary), credits = the chosen option. The official choice was the microresource
/// option (u70 1, S50 and the locker XML): u70 for a credits option is UNKNOWN (credits-only ship hand-ins send 0, 2 or 4 by family; we keep 1).</para>
/// <para>INFERRED: a kill in state 4 without the aggro
/// goes to 12 too; PlayerFailsToAssassinateShip (the target escaped) fails; fleeing (6 t2) returns to 4; PlayerDies fails through the shared failure chain
/// (states 1/2 as collect and upload; failed panel #8, event #9). POLICY: the RequestEncounter u64 tail 0 (the official value looked like an uninitialised
/// pointer).</para>
/// </summary>
internal class NativeOnFootAssassinationFamily:NativeOnFootSettlementFamily
{
    protected override NativeOnFootSettlementRule TargetRule=>NativeOnFootSettlementRule.LegalTarget;
    /// <summary>POLICY (Fable audit 2026-11-12, as the onslaught): the target rule applies whatever the opt-in and the test mode. EVIDENCE: 80009 with its
    /// _Covert and _Hard offers targeted Anarchy-owned settlements 34 of 34, the illegal templates 0 of 43 (<see cref="NativeOnFootSettlementRules"/>); the
    /// legal job authorises the kills at its target (<see cref="NativeSettlementKillAuthority"/>), so it must never send the commander to a lawful one. The
    /// legal variants (<see cref="NativeOnFootAssassinationVariantFamily"/>) keep it; the illegal ones follow the opt-in as before.</summary>
    protected override bool MandatoryTargetRule=>true;
    /// <summary>OWNER POLICY 2026-12-20: the legal assassinations (80009 and its _Covert 80014 and _Hard 80015 variants; the illegal ones have their own rule)
    /// also target the giver's war opponent. Their client texts are neutral ("Locate and eliminate the target"), unlike the onslaught's "criminal faction".</summary>
    internal override bool TargetsWarOpponent=>TargetRule==NativeOnFootSettlementRule.LegalTarget;
    /// <summary>The kill objective means one named person at the target settlement, so the 4.5 client may excuse the same victim as the server: a legal job
    /// that holds its kill authority now (<see cref="NativeMissionServices.SettlementKillAuthority"/>). The illegal variants hold another one.</summary>
    public override bool ExcusesTargetCrimes(NativeMission mission)=>SettlementKills==NativeSettlementKillAuthority.Legal&&mission.ServerAssigned is null
        &&mission.Offer.SettlementSite!=0&&!PenaltyApplied(mission)&&KillAuthorityActive(mission);
    internal const uint Travel=0,Approach=10,Hunt=4,Attacked=6,Escape=12,Deliver=3;
    protected override uint AcceptState=>Travel;
    public override IReadOnlyList<string> Encounters=>[EncounterScenarioScript.Assassination];
    public override string Key=>"OnFootAssassination";
    public override string Template=>"Mission_OnFoot_Assassination_MB";
    public override ulong TemplateId=>80009;
    public override uint Category=>41;
    public override string ShortName=>"OF_MB_Assassination";
    protected override string MissionType=>"MissionType_Assassination";
    protected override double Effect=>1.98;
    protected override (string Name,int Rank) RequiredRank=>("Soldier",3);
    protected override (int Low,int High) RewardRange=>(118_000,129_000);
    protected override double MicroresourceShare=>115_000;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,3,0,Panel,Abandon,Travel),new(Ship,20,1,Timeout,Expire,Travel,Failed),new(Ship,14,3,Timeout,Progress,Travel,Approach),
        new(Ship,3,0,Panel,Abandon,Approach),new(Ship,20,1,Timeout,Expire,Approach,Failed),new(Ship,15,2,Distance,Progress,Approach,Hunt),
        new(Ship,5,0,Panel,Abandon,Hunt),new(Ship,20,1,Timeout,Expire,Hunt,Failed),new(Ship,11,2,Dies,Expire,Hunt,Failed),new(Ship,10,3,Assassinates,Progress,Hunt,Escape),
        new(Ship,12,4,Escapes,Fail,Hunt),new(Ship,16,5,Event,Progress,Hunt,Attacked),new(Ship,18,6,Encounter,Progress,Hunt),new(Ship,42,7,Crime,Progress,Hunt),
        new(Ship,7,0,Panel,Abandon,Attacked),new(Ship,20,1,Timeout,Expire,Attacked,Failed),new(Ship,13,2,Flees,Progress,Attacked,Hunt),new(Ship,11,3,Dies,Expire,Attacked,Failed),
        new(Ship,10,4,Assassinates,Progress,Attacked,Escape),new(Ship,12,5,Escapes,Fail,Attacked),new(Ship,21,6,Trigger,Progress,Attacked),new(Ship,42,7,Crime,Progress,Attacked),
        new(Ship,6,0,Panel,Abandon,Escape),new(Ship,20,1,Timeout,Expire,Escape,Failed),new(Ship,11,2,Dies,Expire,Escape,Failed),new(Ship,17,3,Distance,Progress,Escape,Deliver),
        new(Ship,14,4,Timeout,Progress,Escape),new(Ship,42,5,Crime,Progress,Escape),
        new(Ship,6,0,Panel,Abandon,Deliver),new(Ship,31,1,Timeout,Expire,Deliver,Failed),new(GiverStation,22,2,Visit,TurnIn,Deliver),new(Ship,23,3,Complete,Progress,Deliver),
        ..FailureChain(8,9),
    ];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Target75),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),
        T(Kind.Rank),T(Kind.Marker),T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_HostileShips_Warning"),T(Kind.Tip,"Mission_OnFootTip_CombatAnalyser"),
        T(Kind.Tip,"Mission_OnFootTip_TerminalLocateAI"),T(Kind.Help,"Mission_OnFootHelp_Assassination"),T(Kind.TargetFaction),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Target75),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
        T(Kind.Marker),T(Kind.TargetFaction),T(Kind.AssociateAlt),
    ];
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName",
        "DestinationSystemName","pilotName1","pilotName2","minorFaction","PrimaryMissionType"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch
        {Hunt=>("Find",false,2),Attacked=>("Attacked",false,2),Escape or Deliver=>("Deliver",true,0),_=>("Travel",false,2)};
    protected override bool Delivering(uint state)=>state==Deliver;
    /// <summary>EVIDENCE: the travel panels carry no systems.</summary>
    protected override IReadOnlyList<ulong> PanelSystems(NativeMissionOffer offer,uint state)=>[];
    protected override bool ShipOnly(NativeMissionObjectiveSpec spec)=>spec is {Class:Timeout,Index:14};
    /// <summary>EVIDENCE: Timeout#20 keeps the mission expiry in state 12 although its panel shows the deliver one.</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State switch{Failed or FailedShown=>null,Deliver=>mission.Offer.Expiry+DeliverySeconds,_=>mission.Offer.Expiry};
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var seed=offer.PilotSeeds[0];
        return spec.Class switch
        {
            Timeout when spec.Index==14=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
            Distance=>DistancePayload(offer,mission.State==Escape?LeaveMetres:ApproachMetres,mission.State==Escape),
            Assassinates=>new EdServerMissionBitWriter().U32(seed).Count(0).Bool(true).ToBitField(),
            Escapes=>new EdServerMissionBitWriter().U32(seed).Bool(true).ToBitField(),
            Flees=>new EdServerMissionBitWriter().U32(seed).ToBitField(),
            Event=>EventPayload(mission,"AssassinationTargetAggro"),
            Encounter=>EncounterPayload(offer,EncounterScenarioScript.Assassination,[TargetOverride(offer),MissionTypeOverride(MissionType)],0),
            // EVIDENCE: no factions, no ids, bool 0, crime kinds [24, 0], none, the target seed, bools 1/0.
            Crime=>new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Count(2).U8(24).U8(0).Count(0).U32(seed).Bool(true).Bool(false).ToBitField(),
            Trigger=>new EdServerMissionBitWriter().U32(2).Text("Mission_OnFoot_Assassination_PlayerAggression_Description").Text("Mission_OnFoot_Assassination_PlayerAggression_Title").Text("").ToBitField(),
            Complete when spec.State==Deliver=>CompletePayload("PlayerLeavesSettlement"),
            _=>null,
        };
    }
    /// <summary>EVIDENCE: the target's AI override (combat 3, citizen 0, criminality 2, difficulty set 0, not police, settlement staff, the name seed).</summary>
    internal static string TargetOverride(NativeMissionOffer offer)=>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<AiOverride>\n <label>AIAssassinationTarget</label>\n <data>\n  <combat>3</combat>\n  <citizen>0</citizen>\n  <criminality>2</criminality>\n"
        +$"  <difficultySet>0</difficultySet>\n  <police>false</police>\n  <settlementStaff>true</settlementStaff>\n  <nameSeed>{offer.PilotSeeds[0]}</nameSeed>\n </data>\n</AiOverride>\n";
    public override bool TurnInReady(NativeMission mission)=>mission.State==Deliver;
    /// <summary>POLICY (ground combat is mercenary work): the pirate-mission coins by the offer's combat rank, once.</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>policy.PirateMission(mission.Offer.CombatRank);
}

/// <summary>
/// Mission_OnFoot_Defence_MacGuffin_MB_EscapePod (template 80027, category 71, "OF_MB_Defence", wing recommended): defend an escape pod at a settlement against
/// attack waves.
/// <para>EVIDENCE (one official failed run 2026-10-31): accept → 8 [panel#1 Travel (field 9 1), CalculateTimeToMarket#19 t1 (settlement market, speed curve)];
/// the client fires t1 at once with context currentTime and timestampSeconds → 0 [panel#1, Timeout#17 t1 at currentTime + timestampSeconds,
/// ProgressOnDistanceFromSettlement#6 t2 2500 m closer] → 4 [panel#2 Find (expiry 0), PlayerDies#5 t1, ProgressOnEventRecieved#14 t2 "DefenceFailed&amp;id",
/// #7 t3 "DefenceComplete&amp;id", RequestEncounter#9 t4 "ME_Defence_Cargo" (mission-type and sled-contents overrides, u64 a deadline; fired with Choice 1, the
/// state stays), ProgressOnDistanceFromSettlement#8 t7 90000 m farther] → (t2, the pod destroyed) the reputation penalty (giver −option-1 rep) and 1
/// [MissionFailedExternalPanelEntry#4 t0, SendMissionObjectiveCompleteEvent#12 t1 "MissionFailed", InstantProgress#0 t2] → (t2 at once) 2 [failed panel#4 t0]
/// → (t0, minutes later) RPC87 h148 2, u70 3, b168 1, the giver alone u8 4 with the nominal again (no second penalty).</para>
/// <para>INFERRED: DefenceComplete (t3) → 11 leave [panel#2 Deliver (expiry + 1 day), Timeout#17 t1, PlayerDies#5 t2, ProgressOnDistanceFromSettlement#13 t3
/// 3000 m farther, on the ship only Timeout#11 t5 at 0] → (left) 5 deliver [panel#2 Deliver, Timeout#17 t1, VisitStation#10 t2 at the giver,
/// SendMissionObjectiveCompleteEvent#15 t3 "PlayerLeavesSettlement"]: the captured success tail of the two on-foot jobs whose settlement script reports
/// the success by a mission event (80059 MassacreComplete → 11 → 3, 80009 → 12 → 3; the same objective classes and order). The leave state's Deliver
/// panel is where the client writes MissionRedirected (80009, 80059), and the deliver state's PlayerLeavesSettlement is what the client reports to the
/// encounter (report k29), which completes the script's leave objective (ME_Defence_Cargo main/0 361-412: the no-fire zone and the reinforcements
/// come back). OWNER REPORT (TEST 2026-11-28, build b390b024): the former single step 4 → 5 [panel, Timeout, VisitStation] wrote no MissionRedirected
/// and the encounter never saw the leave. Leaving 90 km (t7) and PlayerDies (as collect and upload) fail like the pod's loss. POLICY: the state and
/// objective numbers (leave state 11, objectives 13, 11 and 15; chosen without a clash, the captured families' own numbers clash here); a defence saved
/// in the former state 5 keeps it (the same hand-in, now with the leave event); the RequestEncounter deadline is the state-4 entry plus 1888 s
/// (official), the speed curve is the captured constants.</para>
/// </summary>
internal class NativeOnFootDefenceFamily:NativeOnFootSettlementFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Briefing=8,Travel=0,Defend=4,Leave=11,Deliver=5;
    /// <summary>While defending (4) and leaving after the success (11: raiders that still live may follow) the raiders the encounter spawns are the job
    /// (<see cref="NativeMissionFamily.ExcusesRaiders"/>).</summary>
    public override bool ExcusesRaiders(NativeMission mission)=>mission.State is Defend or Leave;
    protected override uint AcceptState=>Briefing;
    internal const long EncounterSeconds=1888;
    /// <summary>The defence encounter (served by <see cref="DefenceEncounterScript"/>).</summary>
    internal const string EncounterName="ME_Defence_Cargo";
    public override IReadOnlyList<string> Encounters=>[EncounterName];
    public override string Key=>"OnFootDefence";
    public override string Template=>"Mission_OnFoot_Defence_MacGuffin_MB_EscapePod";
    public override ulong TemplateId=>80027;
    public override uint Category=>71;
    public override string ShortName=>"OF_MB_Defence";
    protected override string MissionType=>"MissionType_Defence";
    protected override double Effect=>1.98;
    protected override (string Name,int Rank) RequiredRank=>("Soldier",3);
    protected override (int Low,int High) RewardRange=>(450_000,520_000);
    protected override double MicroresourceShare=>100_000;
    protected override long OfferSeconds=>3_000;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,1,0,Panel,Abandon,Briefing),new(Ship,19,1,TimeToMarket,Progress,Briefing,Travel),
        new(Ship,1,0,Panel,Abandon,Travel),new(Ship,17,1,Timeout,Expire,Travel,Failed),new(Ship,6,2,Distance,Progress,Travel,Defend),
        new(Ship,2,0,Panel,Abandon,Defend),new(Ship,5,1,Dies,Expire,Defend,Failed),new(Ship,14,2,Event,Expire,Defend,Failed),new(Ship,7,3,Event,Progress,Defend,Leave),
        new(Ship,9,4,Encounter,Progress,Defend),new(Ship,8,7,Distance,Expire,Defend,Failed),
        ..FailureChain(4,12),
        new(Ship,2,0,Panel,Abandon,Leave),new(Ship,17,1,Timeout,Expire,Leave,Failed),new(Ship,5,2,Dies,Expire,Leave,Failed),new(Ship,13,3,Distance,Progress,Leave,Deliver),
        new(Ship,11,5,Timeout,Progress,Leave),
        new(Ship,2,0,Panel,Abandon,Deliver),new(Ship,17,1,Timeout,Expire,Deliver,Failed),new(GiverStation,10,2,Visit,TurnIn,Deliver),new(Ship,15,3,Complete,Progress,Deliver),
    ];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Urgent88),T(Kind.Rank),
        T(Kind.Marker),T(Kind.Sled87),T(Kind.Wing66),T(Kind.Tip,"Mission_Urgent_Tip"),T(Kind.Warning,"Mission_HostileWaves_Warning"),T(Kind.Help,"Mission_OnFootHelp_Defence"),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),T(Kind.Time),T(Kind.Sled87),
        T(Kind.AssociateAlt),T(Kind.Marker),
    ];
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName",
        "DestinationSystemName"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch{Defend=>("Find",false,2),Leave or Deliver=>("Deliver",true,0),_=>("Travel",false,1)};
    protected override bool Delivering(uint state)=>state is Leave or Deliver;
    protected override IReadOnlyList<ulong> PanelSystems(NativeMissionOffer offer,uint state)=>[];
    /// <summary>EVIDENCE (80009 Timeout#14, 80059 Timeout#11): the leave state's Timeout at 0 is on the ship listener only (fired at the embark, the state stays).</summary>
    protected override bool ShipOnly(NativeMissionObjectiveSpec spec)=>spec is {Class:Timeout,State:Leave,Index:11};
    /// <summary>EVIDENCE: travel timer = the client's currentTime + timestampSeconds (kept in TimerBase until the defence starts); the defend panel has no
    /// expiry; failed states none.</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State switch
    {
        Travel=>mission.TimerBase>0?mission.TimerBase:mission.Offer.Expiry,Defend or Failed or FailedShown=>null,Leave or Deliver=>mission.Offer.Expiry+DeliverySeconds,_=>mission.Offer.Expiry,
    };
    public override bool TurnInReady(NativeMission mission)=>mission.State==Deliver;
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.Class==TimeToMarket)
        {
            // EVIDENCE: the client reports its clock and the travel seconds it computed; the travel Timeout is their sum. POLICY: bounded to a day.
            var clock=context.FirstOrDefault(entry=>entry.Key.ToString()=="currentTime")?.Number??0;
            var seconds=context.FirstOrDefault(entry=>entry.Key.ToString()=="timestampSeconds")?.Number??0;
            mission.TimerBase=clock is >0 and <=long.MaxValue/2&&seconds<=86_400?(long)clock+(long)seconds:now+900;
        }
        if(spec.Next is {} next)mission.State=next;
        // Entering the defence: TimerBase becomes the encounter deadline (the travel timer is gone; the defend state carries no Timeout).
        if(spec.State==Travel&&mission.State==Defend)mission.TimerBase=now+EncounterSeconds;
    }
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            TimeToMarket=>TimeToMarketPayload(offer),
            Timeout when spec is {State:Leave,Index:11}=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
            Distance=>DistancePayload(offer,spec.State switch{Defend=>FarMetres,Leave=>LeaveMetres,_=>ApproachMetres},spec.State is Defend or Leave),
            Event=>EventPayload(mission,spec.Transition==2?"DefenceFailed":"DefenceComplete"),
            Encounter=>EncounterPayload(offer,EncounterName,[MissionTypeOverride(MissionType,"\t"),SledOverrideFor(SledContents(offer))],(ulong)mission.TimerBase),
            Complete when spec.State==Deliver=>CompletePayload("PlayerLeavesSettlement"),
            _=>null,
        };
    }
    internal const string SledOverride="<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<EncounterCargoSledContentsOverride>\n\t<label>CargoSledContents</label>\n\t<data>EscapePod</data>\n</EncounterCargoSledContentsOverride>\n";
    /// <summary>The sled override of <paramref name="contents"/> (<see cref="SledOverride"/> for the captured EscapePod).</summary>
    internal static string SledOverrideFor(string contents)=>SledOverride.Replace("<data>EscapePod</data>",$"<data>{contents}</data>",StringComparison.Ordinal);
    /// <summary>EVIDENCE: CalculateTimeToMarket [settlement market, 0.27, five (ls, factor) pairs, 630, 1.0] (floats as captured).</summary>
    internal static EdServerMissionBitField TimeToMarketPayload(NativeMissionOffer offer)
    {
        uint[] pairs=[0x48C35000,0,0x47C35000,0x3B03126F,0x471C4000,0x3BC49BA6,0x461C4000,0x3C23D70A,0x447A0000,0x3CA3D70A];
        var w=new EdServerMissionBitWriter().U64(offer.DestinationMarket).U32(0x3E8A3D71).Count(5);
        foreach(var word in pairs)w.U32(word);
        return w.U32(0x441D8000).U32(0x3F800000).ToBitField();
    }
    /// <summary>POLICY (ground combat is mercenary work): the pirate-mission coins by the offer's combat rank, twice (waves).</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>policy.PirateMission(mission.Offer.CombatRank)*2;
}
