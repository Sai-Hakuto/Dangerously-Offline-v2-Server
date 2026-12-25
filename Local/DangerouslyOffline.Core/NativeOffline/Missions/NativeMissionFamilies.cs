using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>One objective the server defines for a mission: listener kind, objective index, transition and class, the mission state it belongs
/// to (key currentstate) and, for a progress transition, the state it moves the mission to (null: the state is kept).</summary>
internal sealed record NativeMissionObjectiveSpec(NativeMissionListener Listener,ushort Index,uint Transition,string Class,NativeMissionTransition Action,uint State=0,uint? Next=null);
internal enum NativeMissionListener{Ship,GiverStation,DestinationStation}
/// <summary>What an RPC85 on that objective means. Progress keeps the mission (RPC86); the others end it (RPC87).</summary>
/// <summary>Expire: the client's own expiry Timeout. The failure penalty applies (reputation; no RPC87), the mission steps to
/// <see cref="NativeMissionObjectiveSpec.Next"/> and RPC86 lists that state's failure objectives (captured courier expiry).
/// Close: the last failure objective; the mission leaves the ledger with an RPC87 that carries no factions and no credits (captured courier
/// cleanup, official 2026-10-28: h148 2, u70 3, giver, short name).</summary>
internal enum NativeMissionTransition{TurnIn,Abandon,Fail,Progress,Expire,Close}
/// <summary>
/// What a mission says about killing its target faction's people at its target settlement (owner rule 2026-11-10, NativeCombatServices crime/commit):
/// None, the kill is judged as any other; Legal, the job authorises it (no bounty, notoriety or justice record); Illegal, the job is illegal work against
/// a lawful settlement (no bounty, notoriety or Wanted either, but one small reputation loss with the settlement's owner per mission).
/// </summary>
internal enum NativeSettlementKillAuthority{None,Legal,Illegal}

/// <summary>
/// A mission family the server can serve end to end. Only families in <see cref="NativeMissionFamilies.All"/> are generated, so the
/// board never shows a mission whose states and rewards this server cannot complete (design rule: offer only what we can do).
/// </summary>
internal abstract class NativeMissionFamily
{
    /// <summary>
    /// Whether this family may send the commander to the architect's own colony (owner rule 2026-11-17: no jobs against one's own settlements). Fail safe:
    /// false, so a family is kept away from <see cref="NativeMissionDestination.OwnColony"/> destinations unless it is friendly or neutral to its target
    /// (courier, delivery, passenger, salvage and rescue, cargo hand-in, the settlement defence, collect, salvage and contact families override it).
    /// Hostile families (massacre, onslaught, assassination, heist, hack, sabotage, illegal salvage and the illegal crisis jobs) keep false.
    /// </summary>
    public virtual bool MayTargetOwnColony=>false;
    /// <summary>The context this family generates from: without the own-colony destinations unless <see cref="MayTargetOwnColony"/>, and, for a family
    /// whose turn-in is a landing at its destination (<see cref="LandsAtDestination"/>), without destinations that have no medium or large pad
    /// (<see cref="NativeMissionPads.Landable"/>: the client cannot grey a small-only hand-in for a medium or large ship) or no mission board
    /// (<see cref="NativeMissionHandIn"/>: the turn-in is made at the board). Every board entry point (the
    /// board passes, the test-mode queues and their redraws, NPC boards, the director) goes through it.
    /// <para>A landing family other than the Thargoid-war ones also loses destinations in a Thargoid-controlled system (no working human port: owner rule
    /// 2026-11-21, docs/MISSION-LOGIC-SPEC.md section 17). Without a war list nothing changes.</para></summary>
    internal NativeMissionContext Scoped(NativeMissionContext context)
    {
        var overrun=LandsAtDestination&&context.War is {Configured:true}&&!NativeThargoidWarFamilies.Member(this);
        bool Keep(NativeMissionDestination value)=>(MayTargetOwnColony||!value.OwnColony)&&(!LandsAtDestination||NativeMissionHandIn.Possible(value))
            &&(!overrun||!NativePassengerDestinationPolicy.Overrun(context,value.System,value.SystemName));
        return context.Destinations.All(Keep)?context:context with{Destinations=context.Destinations.Where(Keep).ToArray()};
    }
    /// <summary>Whether the turn-in is a landing at the offer's destination station (<see cref="TurnInTarget"/> names the destination market): courier,
    /// delivery and passenger families and their variants. Derived once from <see cref="TurnInTarget"/> on a probe mission, so a family that moves its
    /// turn-in is covered without a second declaration.</summary>
    internal bool LandsAtDestination=>landsAtDestination??=TurnInTarget(new NativeMission{Offer=new(){GiverMarket=1,GiverSystem=1,DestinationMarket=2,DestinationSystem=2}}).Market==2;
    private bool? landsAtDestination;
    public abstract string Key{get;}
    public abstract string Template{get;}
    public abstract ulong TemplateId{get;}
    public abstract uint Category{get;}
    /// <summary>The board category of one offer (its board tab, offer message and digest count). Default <see cref="Category"/>; a template whose
    /// offers sit in two tabs (planetary rescue: the hostage offers 53, the cargo offers 51) chooses per offer.</summary>
    public virtual uint CategoryOf(NativeMissionOffer offer)=>Category;
    public abstract string ShortName{get;}
    /// <summary>Objectives per listener, in the captured RPC84 order.</summary>
    public abstract IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}
    private IReadOnlyList<NativeMissionObjectiveSpec>? graph;
    /// <summary>Whether a client Fail objective enters the shared failure chain (<see cref="NativeMissionFailureChain"/>, owner decision 2026-11-22)
    /// instead of closing the mission at once. Default: every family with a Fail objective.</summary>
    public virtual bool UsesFailureChain=>NativeMissionFailureChain.Applies(this);
    /// <summary>The objectives the server serves and accepts: <see cref="Objectives"/>, plus the shared failure chain when <see cref="UsesFailureChain"/>.</summary>
    public IReadOnlyList<NativeMissionObjectiveSpec> Graph=>graph??=UsesFailureChain?[..Objectives,..NativeMissionFailureChain.Specs(Objectives)]:Objectives;
    /// <summary>u70 of the RPC87 turn-in result (captured: courier 4, donation 3; abandon 3 for all).</summary>
    public abstract byte TurnInU70{get;}
    /// <summary>u70 of the turn-in for the option taken (default <see cref="TurnInU70"/>, one value for every option).</summary>
    public virtual byte TurnInU70For(NativeMissionOption option)=>TurnInU70;
    public abstract IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal);
    public abstract IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer);
    public abstract string Variables(NativeMissionOffer offer);
    public abstract ulong OfferTimeLimit(NativeMissionOffer offer,long now);
    public abstract EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec);
    /// <summary>Listener-dependent payload (default: <see cref="Objective(NativeMission,NativeMissionObjectiveSpec)"/>).</summary>
    public virtual EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)=>Objective(mission,spec);
    /// <summary>Credits moved at turn-in for the chosen option (negative for a donation).</summary>
    public abstract long TurnInCredits(NativeMission mission,NativeMissionOption option);
    /// <summary>Time-dependent turn-in credits (planetary rescue: the race bonus before its deadline). Default <see cref="TurnInCredits(NativeMission,NativeMissionOption)"/>.</summary>
    public virtual long TurnInCredits(NativeMission mission,NativeMissionOption option,long now)=>TurnInCredits(mission,option);
    /// <summary>State-dependent turn-in credits, read from the save before the hand-in (the shadow broker: units that do not fit the material stack are
    /// paid back in the hand-in's own creditDelta). Default <see cref="TurnInCredits(NativeMission,NativeMissionOption,long)"/>, plus, for a ship
    /// material option, the credit value of the units that do not fit the material stack (<see cref="NativeMissionRewards.OverflowRefund"/>,
    /// the shadow broker's overflow rule applied to a reward).</summary>
    public virtual long TurnInCredits(NativeCommanderSave save,NativeMission mission,NativeMissionOption option,long now,AccountState? account=null)=>
        TurnInCredits(mission,option,now)+NativeMissionRewards.OverflowRefund(this,save,mission,option,account);
    /// <summary>
    /// Merc coins earned by a successful turn-in (POLICY, NativeMercCoinPolicy: mercenary work only). Default none; a family that is
    /// mercenary work (pirate kills; ground missions once served) overrides it. Added in the turn-in's own commit, so a refused, dead,
    /// abandoned, failed or replayed turn-in never pays coins.
    /// </summary>
    public virtual long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>0;
    /// <summary>Factions changed by a turn-in, in the captured RPC87 order: (faction, superpower, system, giver?).</summary>
    /// <summary>Down: the faction loses (assassination target: u8 4, "EP_down" summary and effect type 4, negative reputation and influence).</summary>
    public abstract IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission);
    /// <summary>Factions penalised by an abandon/failure, in the captured order.</summary>
    public abstract IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission);
    /// <summary>Nominal penalty: −(base reputation effect of option 1) (captured 3/3 abandons).</summary>
    public virtual double PenaltyNominal(NativeMission mission)=>-mission.Offer.Options[0].Reputation;
    /// <summary>Whether an objective is (still) issued at <paramref name="now"/>; a timer already past is not re-sent.</summary>
    public virtual bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now)=>true;
    /// <summary>Listener-dependent issue rule (default: <see cref="Issued(NativeMission,NativeMissionObjectiveSpec,long)"/>).</summary>
    public virtual bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>Issued(mission,spec,now);
    /// <summary>The template name sent for an offer (a family may have per-giver variants of one template id).</summary>
    public virtual string TemplateFor(NativeMissionOffer offer)=>Template;
    /// <summary>
    /// <paramref name="prefix"/> + "_" + the giver's pack state (letters only, case of <paramref name="states"/>) when <paramref name="states"/> lists
    /// it, else null. Callers list only official names seen on boards whose client localisation set is complete (checked per name).
    /// </summary>
    /// <summary>The giver-state template name to store on a new offer (<see cref="NativeMissionOffer.StateName"/>), or null (default: none). Called once
    /// when the offer is placed; <see cref="TemplateFor"/> reads the stored value, never the live state.</summary>
    public virtual string? PlacedStateName(NativeMissionOffer offer)=>null;
    protected static string? StateTemplate(string prefix,NativeMissionOffer offer,IReadOnlyCollection<string> states)
    {
        var state=new string(offer.GiverState.Where(char.IsAsciiLetter).ToArray());
        return states.FirstOrDefault(value=>value.Equals(state,StringComparison.OrdinalIgnoreCase)) is {} match?prefix+"_"+match:null;
    }
    /// <summary>The RPC84 listener kinds in order (default: the kinds of the state-0 objectives, destination stations excluded).</summary>
    public virtual IReadOnlyList<NativeMissionListener> AcceptListeners=>
        Objectives.Where(spec=>spec.State==0&&spec.Listener!=NativeMissionListener.DestinationStation).Select(spec=>spec.Listener).Distinct().ToArray();
    /// <summary>h148 of a progress RPC86 (POLICY 2 for refused turn-ins and timers; assassinate captured 0 on its state changes).</summary>
    public virtual byte ProgressH148=>2;
    /// <summary>Where the turn-in is accepted: (market, system). Default the giver station.</summary>
    public virtual (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.GiverMarket,mission.Offer.GiverSystem);
    /// <summary>Seconds past <see cref="ExpiryOf"/> before the expiry sweep fails the mission (default
    /// <see cref="NativeMissionServices.ExpiryGraceSeconds"/>). A family whose failure the client drives with its own Timeout call waits longer, so the
    /// sweep never races that call (captured courier: the client sent the Timeout 2 h 40 min after expiry, 14 s after an RPC89).</summary>
    /// <para>POLICY (live v62, 2026-11-05: two OnFootMassacre missions expired while the game was closed; the 60 s sweep removed them at the next
    /// login before the client's Timeout, so the client showed no failure and never saw the penalty): every family whose expiry fails through a
    /// client Timeout objective (Fail or Expire) waits <see cref="ClientTimeoutGraceSeconds"/>, as the captured courier and on-foot salvage do.</para>
    public virtual long SweepGraceSeconds=>ClientDrivenExpiry?ClientTimeoutGraceSeconds:NativeMissionServices.ExpiryGraceSeconds;
    internal const long ClientTimeoutGraceSeconds=7*24*3600;
    /// <summary>Whether a Timeout objective of this family fails or expires the mission (the client then reports the expiry itself).</summary>
    public bool ClientDrivenExpiry=>Objectives.Any(FailingTimeout);
    /// <summary>Whether state <paramref name="state"/> lists a Timeout objective that fails or expires the mission (the client reports that expiry itself).</summary>
    public bool ClientTimesOut(uint state)=>Objectives.Any(spec=>spec.State==state&&FailingTimeout(spec));
    private static bool FailingTimeout(NativeMissionObjectiveSpec spec)=>spec.Class==EdServerMissionObjectiveCodec.Timeout
        &&spec.Action is NativeMissionTransition.Fail or NativeMissionTransition.Expire;
    /// <summary>
    /// Seconds past the expiry before the sweep acts on this mission in its current state. <see cref="SweepGraceSeconds"/> only while the client can still
    /// report the expiry itself (the state lists a failing Timeout) or show a failure already applied (the failure chain, <see cref="PenaltyApplied"/>);
    /// otherwise <see cref="NativeMissionServices.ExpiryGraceSeconds"/>.
    /// <para>Owner report 2026-11-16 (TEST): an on-foot defence accepted 2026-11-11 stayed in its briefing state 8, whose objectives are the panel and
    /// CalculateTimeToMarket only (the client never fired the latter). The family-wide week of grace (the family's travel and deliver states have
    /// Timeouts) kept the expired mission active for days, with nothing that could ever fail it before the week was over.</para>
    /// </summary>
    public long SweepGraceOf(NativeMission mission)=>ClientTimesOut(mission.State)||PenaltyApplied(mission)?SweepGraceSeconds:NativeMissionServices.ExpiryGraceSeconds;
    /// <summary>
    /// The state of the failure chain the expiry sweep moves an expired mission into (the penalty applies then, once), or null: the sweep removes the
    /// mission. A family whose failure chain the client can run from a listener map (RPC79/RPC90) names it, so a mission that expired in a state
    /// without a client Timeout is still shown as failed (panel, "MissionFailed" event, journal MissionFailed) instead of vanishing. Default null.
    /// </summary>
    public virtual uint? SweepFailureState(NativeMission mission)=>UsesFailureChain?NativeMissionFailureChain.Failed:null;
    /// <summary>Whether the failure penalty was already applied in the current state (the sweep then removes the mission without a second one).
    /// Default: the mission is in the shared failure chain.</summary>
    public virtual bool PenaltyApplied(NativeMission mission)=>NativeMissionFailureChain.In(mission);
    /// <summary>The family's authority over kills of its target faction at its target settlement (<see cref="NativeSettlementKillAuthority"/>; read by
    /// <see cref="NativeMissionServices.SettlementKillAuthority"/>). Default none.</summary>
    public virtual NativeSettlementKillAuthority SettlementKills=>NativeSettlementKillAuthority.None;
    /// <summary>Whether this mission holds its <see cref="SettlementKills"/> authority now (review 2026-11-10): only in the states where its job is the
    /// fight (the hunt and leave states, where the official graphs listen for crimes), and, for an authority derived from a target rule, only when that
    /// rule chose the settlement (<see cref="NativeMissionOffer.TargetRuleApplied"/>). Default true.</summary>
    public virtual bool KillAuthorityActive(NativeMission mission)=>true;
    /// <summary>Whether a 4.5 client drops the penalties of the crimes the commander commits against the target of this mission's kill objective
    /// (<see cref="NativeKillObjectives"/>). Only for a target whose on-foot crimes the server itself excuses; the client also drops
    /// the four ship crimes against that one target, which the server would book. Default false.</summary>
    public virtual bool ExcusesTargetCrimes(NativeMission mission)=>false;
    /// <summary>Whether this mission's settlement is under the attack the job itself spawned now (the defence's raider waves): a crime there against any
    /// faction but the defended owner (<see cref="NativeMissionOffer.DestinationFaction"/>) is the job, not a crime (owner rule 2026-11-10; the client
    /// script pardons the commander's hostility and lifts the crime scan for those waves). Default false.</summary>
    public virtual bool ExcusesRaiders(NativeMission mission)=>false;
    /// <summary>
    /// A mission accepted under an older objective table of this family whose keys the current table would misread (the old 80059 kill counter): any RPC85
    /// of it closes it with an RPC87 that carries no penalty, no factions and no credits (h148 2, u70 3), and the expiry sweep removes it without a
    /// penalty (the family's <see cref="PenaltyApplied"/> must also say true for it). Default false.
    /// </summary>
    public virtual bool Retired(NativeMission mission)=>false;
    /// <summary>h148 of an RPC86 in the mission's current state (default <see cref="ProgressH148"/>).</summary>
    /// <summary>The shared failure chain answers h148 0, as the captured courier failure RPC86s.</summary>
    public virtual byte ProgressH148Of(NativeMission mission)=>NativeMissionFailureChain.In(mission)?(byte)0:ProgressH148;
    /// <summary>The time after which the mission fails and a turn-in pays nothing; null when the current state carries no timer.</summary>
    public virtual long? ExpiryOf(NativeMission mission)=>mission.Offer.Expiry;
    /// <summary>The Thargoid interceptor tag this offer hunts (Cyclops, Basilisk, Medusa or Hydra), or null: not an interceptor-kill offer. It marks the kill objective's
    /// faction bypass and the encounter the Thargoid "mission" switch serves (<see cref="ThargoidEncounterTest.FollowMission"/>). The death-fail owner rule is NOT tied to it
    /// (THG-16 test presets only, <see cref="NativeMissionTestMode.IsInterceptorOffer"/>); a Thargoid-war massacre survives death (docs/TW-MISSIONS-SPEC.md 5.4).</summary>
    public virtual string? InterceptorTarget(NativeMissionOffer offer)=>null;
    /// <summary>RPC86 lists the current objectives of every listener the RPC85 named, in its order (captured delivery: station then ship).
    /// Default: the ship listener only (courier, donation and assassination captures).</summary>
    public virtual bool ProgressEchoesListeners=>false;
    /// <summary>With <see cref="ProgressEchoesListeners"/>: the giver station listener, when the RPC85 named it, is listed even without objectives of
    /// the current state (an empty list), so a state change away from the giver hand-in withdraws the station objective the client still holds
    /// (cargo-gated hand-ins, <see cref="NativeCargoHandInFamily"/>). Default false: a station without objectives is left out.</summary>
    public virtual bool ProgressListsGiverStation=>false;
    /// <summary>
    /// A-02 (docs/missions/AUDIT-2026-11-21.md X-2): whether an RPC86 whose call moved the mission into a state with its turn-in VisitStation on the
    /// <see cref="TurnInTarget"/> station also lists that station (first, the captured station-then-ship order) with its current objectives when the RPC85
    /// named only a player listener in the station's system (NativeMissionServices.TurnInStationPush has the rule and its evidence). Default true for every
    /// family: the rule reads the family's own graph. A family overrides it only when an official capture shows the unpushed reply in exactly that
    /// situation (none known; the private replay of the captured runs is unchanged by the push).
    /// <para>EVIDENCE (TEST 2026-11-20, TW_Massacre_Cyclops_Singular accepted, killed and voiced in the giver's own system): RPC89 came only at login (the
    /// docked station, before the accept: no station objective); re-docking at the giver sent none, so the giver VisitStation the in-space voice reply did
    /// not carry never reached the client: no hand-in, only Abandon. A TWCollectWing of the same giver was handed in there (its docked RPC85 named the station).
    /// INFERRED: the client asks RPC89 for a station listener only when it meets that listener anew (login, arrival in its system), not again while it stays.</para>
    /// </summary>
    public virtual bool ProgressPushesTurnInStation=>true;
    /// <summary>Whether a turn-in at the right place may complete now (delivery: every unit delivered to the depot). Otherwise RPC86.</summary>
    public virtual bool TurnInReady(NativeMission mission)=>true;
    /// <summary>Account-dependent turn-in rule (default: <see cref="TurnInReady(NativeMission)"/>; passengers: they are aboard the current ship).</summary>
    public virtual bool TurnInReady(AccountState account,NativeMission mission)=>TurnInReady(mission);
    /// <summary>Why a turn-in cannot deliver what it would charge for, or null; checked with the time of the call, before anything is charged. A refusal answers RPC86 and keeps the mission. Default none.</summary>
    public virtual string? TurnInBlocked(AccountState account,NativeMission mission,long now)=>null;
    /// <summary>A turn-in at the giver/destination was refused (wrong place, expired, not ready, unpayable): the family may step its state before the
    /// RPC86 lists the objectives (cargo-gated hand-ins: back to gathering when the hold lacks the units). Default none.</summary>
    public virtual void TurnInRefused(AccountState account,NativeMission mission){}
    /// <summary>Before every mission call: the family reads what its objectives depend on from the commander's state (cargo-gated hand-ins: whether
    /// the hold covers the units, <see cref="NativeMission.HoldCovers"/>). Changes nothing stored. Default none.</summary>
    public virtual void Observe(AccountState account,NativeMission mission){}
    /// <summary>The RPC87 turn-in summary (loc key, type) of one faction, or null for none. Captured: "EP_up" type 1 for a gain, "EP_down" type 4
    /// for the assassination target; a delivery destination in Outbreak "Outbreak_down" type 2; a passenger destination none.</summary>
    public virtual (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>
        down?(NativeMissionServices.InteractionDown,(byte)4):(NativeMissionServices.InteractionUp,(byte)1);
    /// <summary>The value of the $MissionUtil_State_Effect option record: <see cref="NativeMissionOffer.EffectState"/> when the live impact layer set one
    /// (online.economy.liveImpact), else the giver's state as before.</summary>
    internal static string StateEffect(NativeMissionOffer offer)=>(offer.EffectState??(offer.GiverState.Length==0?"None":offer.GiverState))+",l";
    /// <summary>The state effect official reward options name (EVIDENCE: "Boom" on 1,024 of the 1,044 corpus offers that carry a state effect, every family and whatever the
    /// giver's state; docs/ECONOMY-LIVE.md section 10). Collect overrides it for a good asked for because of a crisis.</summary>
    public virtual string LiveEffectState(NativeMissionOffer offer)=>NativeLiveImpact.BoomEffect;
    /// <summary>The faction this completed mission works against although <see cref="TurnInFactions"/> lists it as a plain gain (smuggling into a station's faction). With
    /// liveImpact the turn-in names its economy going down and its levels fall; reputation and influence stay as they are. Default none.</summary>
    public virtual bool ActsAgainst(NativeMission mission,ulong faction)=>false;
    /// <summary>Illegal work (POLICY direction, owner 2026-11-08): with liveImpact its victims also lose security level.</summary>
    public virtual bool IllegalWork=>false;
    /// <summary>The mission's cargo is stolen goods (its cargo record ends ":stolen:true"): canisters collected for it enter the hold stolen.</summary>
    public virtual bool StolenCargo=>false;
    /// <summary>The war redirect this family's accepted missions can take when their destination becomes a war system (docs/TW-WAR-BOARDS-SPEC.md
    /// sections 16.3, 16.4; <see cref="NativeWarAdapt"/>). Default none: the war changes nothing for the mission.</summary>
    public virtual NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    /// <summary>Whether a station of the board's destination pool may be a war redirect target of this offer (the family's own destination rule;
    /// <see cref="NativeWarAdapt.Prepare"/> adds the giver, system and pad rules). Default any.</summary>
    internal virtual bool WarFallbackCandidate(NativeMissionOffer offer,NativeMissionDestination value)=>true;
    /// <summary>The stations of <paramref name="pool"/> this family generates its destinations from (its own narrowing: calm or medical stations); default the
    /// whole pool. A war fallback is chosen only among them (<see cref="NativeWarAdapt.Prepare"/>). No draw.</summary>
    internal virtual IReadOnlyList<NativeMissionDestination> WarFallbackPool(NativeMissionContext context,IReadOnlyList<NativeMissionDestination> pool)=>pool;
    /// <summary>Goods this completed mission hands to a faction: (system, faction, commodity symbol, units), or null (no goods, or not market goods). Crisis relief
    /// (<see cref="NativeBgsServices.Relieve"/>) reads it with liveImpact.</summary>
    public virtual (ulong System,ulong Faction,string Commodity,int Units)? ReliefCargo(NativeMission mission)=>null;
    /// <summary>Offered on the passenger lounge board (RPC80 PassengerBoard set) instead of the mission board.</summary>
    public virtual bool PassengerBoard=>false;
    /// <summary>
    /// Offered on the Odyssey concourse terminal (RPC80 u8_10 = <see cref="NativeMissionServices.OnFootBoardKind"/>) instead of the ship mission board,
    /// and accepted from the on-foot (humanoid) listener as well. EVIDENCE (official 2026-10-31): the concourse terminal queried with u8_10 8 and got
    /// only Mission_OnFoot_* offers (119 of 119 in four queries), the ship board queries carried u8_10 0 (corpus v4: 69 of 69 board queries 0 or 1,
    /// ship templates only), and both on-foot accepts named "localplayer_humanoid:…". On-foot categories overlap the ship ones (43 for both
    /// massacres), so the board kind, not the category, separates them.
    /// </summary>
    public virtual bool OnFootBoard=>false;
    /// <summary>Offer field SD8 (EVIDENCE: "" on every ship-board offer, "MissionType_&lt;kind&gt;" on the on-foot offers).</summary>
    public virtual string OfferType=>"";
    /// <summary>Board generation pass: 0 the first mission-board families, 1 the passenger lounge, 2 mission-board families added later (their
    /// draws come after the others', so the earlier families' offers, and the replays pairing them, are unchanged), 3 ground/hybrid families,
    /// 4 on-foot (concourse terminal) families, 5 INFERRED mission-board families, 6 INFERRED lounge families (<see cref="InferredFrom"/>), 7 the on-foot
    /// settlement families (<see cref="NativeOnFootSettlementFamily"/>), and the later INFERRED passes 8, 10 (Rescue), 11 (MassacreSkimmer), 12
    /// (Sightseeing), 13 (Megaship), 14 (Thargoid-war supply), 15 (Thargoid-war evacuation), 16 (planetary rescue), 17 (Thargoid-war rescue and aid delivery), 18 (war massacre) and 19 (ship-board
    /// name variants, NativeStateVariantFamilies.cs) and 20 (the long-distance expedition), which share the INFERRED offer bound with 5 and 6; 28 the Power contracts (POW-01), also on that bound.</summary>
    public virtual int BoardPass=>PassengerBoard?1:0;
    /// <summary>b168/b169 of the RPC86/RPC87 result block (captured false/false for every family but passengers).</summary>
    public virtual (bool B168,bool B169) ResultFlags(NativeMission mission)=>(false,false);
    /// <summary>Family checks and state at accept, inside the call's transaction, before the mission is added (passengers: the cabin allocation).
    /// Returns the RPC84 refusal error, or null to accept.</summary>
    public virtual string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)=>null;
    /// <summary>RPC84 list entries (passengers: every cabin allocation on the current ship, the new mission included).</summary>
    public virtual IReadOnlyList<EdServerMissionListEntry> AcceptEntries(AccountState account,NativeMissionLedger ledger)=>[];
    /// <summary>RPC84 variable elements (on-foot settlement families: the settlement's interactable kind and slots the job uses). Default none.</summary>
    public virtual IReadOnlyList<EdServerMissionVariableElement> AcceptElements(NativeMission mission)=>[];
    /// <summary>RPC84 s18 ship-locker XML (on-foot upload: the mission data the job hands over). Default "" (none).</summary>
    public virtual string AcceptLocker(NativeMission mission)=>"";
    /// <summary>RPC84 s18 with the commander's whole ship locker (on-foot upload, EVIDENCE); default <see cref="AcceptLocker(NativeMission)"/>, which is
    /// also the reduced form when the reply would not fit one local call.</summary>
    public virtual string AcceptLocker(AccountState account,NativeMission mission)=>AcceptLocker(mission);
    /// <summary>Whether the <see cref="NativeMissionTransition.Close"/> RPC87 lists the penalised factions (u8 4, nominal) again (default none).</summary>
    public virtual bool CloseListsPenalty=>false;
    /// <summary>RPC87 list entries and s190 after the mission ended (passengers: the remaining cabin allocations and the ship's modules XML).</summary>
    public virtual (IReadOnlyList<EdServerMissionListEntry> Entries,string Modules) Terminal(AccountState account,NativeMissionLedger ledger)=>([],"");
    /// <summary>A validated RPC85 the client fired, before its action, also while the commander is dead: a family records here what the
    /// client reports about itself without changing anything the commander holds (delivery: the CheckPlayerCargo report). Default none.</summary>
    public virtual void Reported(NativeMission mission,NativeMissionObjectiveSpec spec){}
    /// <summary>A progress transition: the state step (default <see cref="NativeMissionObjectiveSpec.Next"/>) and any family timer.</summary>
    public virtual void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now){if(spec.Next is {} next)mission.State=next;}
    /// <summary>Whether an RPC85 on a key of an earlier state <paramref name="keyState"/> is still served (its spec of that state applies; the reply
    /// lists the current state's objectives). Default false: a genuine key of an earlier state is answered with the current objectives and no action
    /// (NativeMissionServices.IssuedKey); a key the server never issued is rejected.</summary>
    public virtual bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>false;
    /// <summary>Whether an RPC85 on this objective is served for this mission at all (an objective the family issues to some of its missions only:
    /// a key of it on another mission is refused as forged). Default true.</summary>
    public virtual bool Serves(NativeMission mission,NativeMissionObjectiveSpec spec)=>true;
    /// <summary>Whether this objective's action applies while the commander is dead (default false: a dead commander's RPC85 changes nothing).</summary>
    public virtual bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>false;
    /// <summary>A progress transition with the listener that fired it and the RPC85 context (massacre: kill counting and the scanned nav beacon's
    /// body). Default: <see cref="Progressed(NativeMission,NativeMissionObjectiveSpec,long)"/>.</summary>
    public virtual void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)=>
        Progressed(mission,spec,now);
    /// <summary>RPC87 abandon/failure fields i150, q158, s160. Captured: 0, ulong.MaxValue, "" (massacre, salvage); delivery the fine, the
    /// giver id and the giver name.</summary>
    public virtual (long I150,ulong Q158,string S160) PenaltyResult(NativeMission mission)=>(0,ulong.MaxValue,"");
    /// <summary>Family-owned save effects of an abandon or failure, inside the call's transaction (delivery: its cargo leaves the hold and an
    /// undelivered load is fined). Returns the credit change (≤ 0).</summary>
    public virtual long OnPenalty(AccountState account,NativeMission mission)=>0;
    /// <summary>The same, knowing whether the commander abandoned the mission or it failed (default: the abandon/failure hook above).</summary>
    public virtual long OnPenalty(AccountState account,NativeMission mission,bool abandoned)=>OnPenalty(account,mission);
    /// <summary>A successful turn-in has left the ledger, inside the transaction of the call (the two-step illegal evacuation reserves its return offer here). Default none.</summary>
    public virtual void TurnedIn(NativeMissionLedger ledger,NativeMission mission,long now){}
    /// <summary>Family-owned save changes of a successful turn-in, applied to the candidate save before the commodity reward and the commit
    /// (salvage: the mission cargo leaves the hold). Default unchanged.</summary>
    public virtual NativeCommanderSave TurnInSave(NativeCommanderSave save,NativeMission mission)=>save;
    /// <summary>
    /// INFERRED family (SPACE-MISSIONS-STATUS.md): the key of the captured family whose objective graph, results and policies this one follows,
    /// because no official accepted run of its own template exists (only board offers). Null for a family built from its own capture. Such a
    /// family is offered only through <see cref="NativeMissionGate.OptInVariable"/> (its template can never be green: the replay has no official
    /// run to compare), and the private replay leaves it out of its boards so the captured families' pairing is unchanged.
    /// </summary>
    public virtual string? InferredFrom=>null;
    /// <summary>Whether the opt-in key must be named: the token "all" of <see cref="NativeMissionGate.OptInVariable"/> leaves this family out (the live server runs "all", and a
    /// family that charges credits on an untested reply shape must not arrive with a redeploy). Default false.</summary>
    public virtual bool ExplicitOptIn=>false;
    /// <summary>The scenario encounters (RPC145 names) this family's RequestEncounter objectives ask the server for; empty when it asks for none. A family is
    /// offered only while every one of them can be served (<see cref="NativeEncounterServing"/>).</summary>
    public virtual IReadOnlyList<string> Encounters=>[];
    /// <summary>A guaranteed material option (tier 1..5, quantity range) of an offer, outside the captured layouts (<see cref="NativeMissionRewards"/>); null (the
    /// default): the family's <see cref="RewardLayout"/> decides. Every Thargoid-war family uses it (docs/TW-WAR-BOARDS-SPEC.md section 6.4; owner 2026-11-22:
    /// Thargoid missions pay well and give engineering resources).</summary>
    internal virtual (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>null;
    /// <summary>Whether the guaranteed war material may also be one of the served AX salvage materials of its tier (<see cref="NativeMissionRewards.WarSalvage"/>:
    /// Sensor Fragment, Guardian blueprints), besides the official engineering materials. Default false; the Thargoid hunt sets it.</summary>
    internal virtual bool WarSalvage(NativeMissionOffer offer)=>false;
    /// <summary>Whether the guaranteed war material option keeps the boosted influence of the influence option it replaces (slot 3, Boost 2), so the
    /// family loses no influence lever. Default false; TW_Reinforcements sets it (coordinator review 2026-11-22).</summary>
    internal virtual bool WarMaterialKeepsInfluence=>false;
    /// <summary>A paid service sold through the mission window, not work: a turn-in changes no reputation or influence, and the rank, statistics, engineer and Powerplay hooks of a
    /// turn-in are skipped (docs/SHADOW-BROKER-SPEC.md section 8). Default false.</summary>
    public virtual bool PaidService=>false;
    /// <summary>How the far-from-star premium reaches this family's offers (docs/MISSION-LOGIC-SPEC.md 11.2, <see cref="NativeMissionPremiums"/>). Default
    /// <see cref="NativeFarStarRule.None"/>: the work has no fixed place the commander must travel to (signals the client places, a whole target system, the giver).</summary>
    internal virtual NativeFarStarRule FarStar=>NativeFarStarRule.None;
    /// <summary>The distance and planetary factors already in this family's #reward (the in-family part of the spec 11.2 combined cap). Default 1.</summary>
    internal virtual double InFamilyPremium(NativeMissionOffer offer)=>1.0;
    /// <summary>The standing factor C this family's own fit already applies for a giver <paramref name="standing"/> (EVIDENCE captured x2 / x1.25 of the
    /// kill families at Cordial or better, standing &gt; 4), which the standing premium (<see cref="NativeMissionPremiums.StandingFactor"/>, spec
    /// EARNING-PATHS 2.2) divides out so the captured factor is never doubled. Default 1 (the fit has no standing term).</summary>
    internal virtual double CapturedStanding(double standing)=>1.0;
    /// <summary>u70 of a hand-in that grants a ship material. Default 1 (EVIDENCE: 6 of 6 microresource hand-ins).</summary>
    public virtual byte MaterialTurnInU70=>1;
    /// <summary>A successful turn-in, inside the call's transaction, after the save commit and after the mission left the ledger, with the base credits of the option and the
    /// amount the balance moved (a retransmitted turn-in finds no mission and never comes here). Default none.</summary>
    public virtual void Settled(AccountState account,NativeMission mission,NativeMissionOption option,long credits,long moved,long now){}
    /// <summary>Whether the family is in the default engineer invite rotation (NativeEngineeringServices). Default yes; the on-foot settlement families
    /// stay out (POLICY: their hand-ins are INFERRED, and the rotation of the existing families is unchanged).</summary>
    public virtual bool EngineerInvite=>true;
    /// <summary>
    /// Offered by a walking NPC giver (RPC80 u8_10 6 concourse / 7 settlement, NPC-MISSIONS.md) on the NPC boards only: never on the terminal (u8_10 8)
    /// or ship (0) boards and never in the board passes (<see cref="BoardPass"/> is ignored). Accepted from any player listener without the docked check.
    /// </summary>
    public virtual bool NpcGiver=>false;
    /// <summary>Offer U24/U28 (EVIDENCE: 0/0 on every terminal and ship offer; NPC offers 1..4 by family / per offer).</summary>
    public virtual (uint U24,uint U28) OfferLook(NativeMissionOffer offer)=>(0,0);
    /// <summary>The turn-in needs only the giver's system (no docked market): the NPC hand-in is a conversation with the respawned giver.</summary>
    public virtual bool TurnInInGiverSystem=>false;
    /// <summary>Whether an offer or mission of this family holds its destination market as a settlement target (<see cref="NativeMissionContext.HoldsSettlement"/>:
    /// one on-foot job per settlement, the settlement pins). Default: every on-foot board and NPC family; the station delivery (a station, not a settlement) does not.</summary>
    internal virtual bool HoldsDestination=>OnFootBoard||NpcGiver;
    /// <summary>
    /// Whether this mission's turn-in in its current state is a client objective fired away from any station (OWNER REQUEST 2026-12-03: the board delivery
    /// contact pays when the contact NPC takes the item): the turn-in's presence check (the system and docked market of <see cref="TurnInTarget"/>) is skipped.
    /// <see cref="TurnInTarget"/> itself stays the giver (it drives <see cref="LandsAtDestination"/>, the pushed hand-in station and the terminal guide).
    /// EVIDENCE that the client takes an RPC87 turn-in away from a station: the official 80092 run handed in on a ship-listener objective (the giver
    /// conversation, NativeNpcContactFamily). The objective key is server-issued and bound to the mission secret, so only the client that holds the
    /// objective can fire it. Default false.
    /// </summary>
    public virtual bool TurnInAway(NativeMission mission)=>false;
    /// <summary>Where the commander hands the job in, for display and navigation (terminal): the destination (the contact's settlement) for a hand-over
    /// turn-in (<see cref="TurnInAway"/>), else <see cref="TurnInTarget"/>.</summary>
    public (ulong Market,ulong System) HandInPlace(NativeMission mission)=>TurnInAway(mission)?(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem):TurnInTarget(mission);
    /// <summary>States kept in <see cref="Objectives"/> only for missions accepted before a graph change (their client still holds those keys); a new
    /// mission never enters them, so the terminal guide leaves them out of a new job's steps (a mission still in one of them shows the full path). Default none.</summary>
    public virtual IReadOnlyCollection<uint> LegacyStates=>[];
    /// <summary>RPC84 s20 backpack XML (NPC contact jobs: the mission item the giver hands over). Default "" (none).</summary>
    public virtual string AcceptBackpack(NativeMission mission)=>"";
    /// <summary>The on-foot item (ship-locker list, id, units, value) the commander must still carry in this mission state, or null. The contact jobs
    /// (NPC and terminal) carry the item the giver handed over until the contact takes it; the savegame serves it in the ship locker when the server holds
    /// none (<see cref="NativeOnFootLocker.Served"/>). Default null: other families pick their items up in the field (updatebackpack) or store them at
    /// accept (the hack upload's virus).</summary>
    internal virtual (string List,uint Id,int Quantity,long Value)? CarriedItem(NativeMission mission)=>null;
    /// <summary>Whether the mission still needs its on-foot items (rows with its missionId) in this state. Default: every state; the contact jobs only until
    /// the contact takes the item (<see cref="CarriedItem"/>). A failed mission (<see cref="PenaltyApplied"/>) or one no longer active never needs them
    /// (<see cref="NativeOnFootLocker.Needed"/>).</summary>
    internal virtual bool NeedsItem(NativeMission mission)=>true;
    /// <summary>Which test-mode destination list <see cref="Generate"/> sees (<see cref="NativeMissionTestMode.Plan"/>). Default station destinations.</summary>
    public virtual NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.Station;
    /// <summary>
    /// Mission test mode (<see cref="NativeMissionTestMode"/>): called on each offer right after <see cref="Generate"/> (with the giver fields set)
    /// while the mode is on. A family clamps its own quantities and expiry here and re-applies its own reward formula to them (the formulas stay
    /// untouched). Returns whether the family has test-mode parameters (the offer is then marked <see cref="NativeMissionOffer.TestMode"/>).
    /// Default none: the on-foot, ground and NPC families keep their normal parameters.
    /// </summary>
    public virtual bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)=>false;
    /// <summary>
    /// The template's material reward option (spec 2026-11-02 §4.1/§4.4): how often and with what the official board offered it. The board pipeline
    /// calls <see cref="NativeMissionRewards.Apply"/> with it once per offer, after <see cref="Generate"/> and <see cref="TestParameters"/>. Default: the
    /// per-template EVIDENCE table <see cref="NativeMissionRewards.Layouts"/> (null for a template without material options, e.g. the courier, the
    /// donations and the on-foot families). A family returning a layout writes option Boost 4 with <see cref="NativeMissionRewards.MaterialRecords"/>.
    /// </summary>
    public virtual NativeMissionRewardLayout? RewardLayout=>NativeMissionRewards.Layout(TemplateId);
    /// <summary>The test-mode offer and mission expiry (<see cref="NativeMissionTestMode.Expiry"/>).</summary>
    protected static void TestExpiry(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context,bool passengers=false)=>
        offer.Expiry=settings.Expiry(context.Now,offer.Expiry,passengers);
    /// <summary>Whether a target-system family may target <paramref name="system"/>: another system than the giver's, or any in the test mode's
    /// "here" option (the current system is then the target).</summary>
    protected static bool TargetSystem(NativeMissionContext context,ulong system)=>
        context.Test?.TargetsHere==true||(system&FactionIdentity.SystemMask)!=(context.System&FactionIdentity.SystemMask);

    // ---------------------------------------------------------------- shared text builders
    internal static string F6(double value)=>value.ToString("F6",CultureInfo.InvariantCulture);
    internal static EdServerMissionText Latin1Pound(string left,string right)=>new([..Encoding.UTF8.GetBytes(left),0xA3,..Encoding.UTF8.GetBytes(right)]);
    internal static string Government(string government)
    {
        var text=new string(government.Where(char.IsAsciiLetter).ToArray());
        if(text.StartsWith("government",StringComparison.OrdinalIgnoreCase))text=text[10..];
        return text.Length is 0 or >32?"Democracy":char.ToUpperInvariant(text[0])+text[1..].ToLowerInvariant();
    }
    internal static string Allegiance(ulong superpower)=>superpower switch
        {FactionIdentity.Federation=>"Federation",FactionIdentity.Empire=>"Empire",FactionIdentity.Alliance=>"Alliance",_=>"Independent"};
    /// <summary>
    /// Contact relationship from the commander's standing with the giver when the offer was generated. ED bands: Hostile ≤ −90, Unfriendly ≤ −35,
    /// Neutral ≤ 4, Cordial ≤ 35, Friendly ≤ 90, Allied. The contact title rank is PROVEN for Neutral 3 (143 offers, standing −26.4..3.225) and
    /// Cordial 4 (137 offers, 5.676..27.33); 1/2/5/6 for the other bands are POLICY. An offer stored before this field existed counts as Neutral.
    /// </summary>
    internal static (string Name,int Rank) Relationship(double standing)=>standing switch
        {<=-90=>("Hostile",1),<=-35=>("Unfriendly",2),<=4=>("Neutral",3),<=35=>("Cordial",4),<=90=>("Friendly",5),_=>("Allied",6)};
    internal static (string Name,int Rank) Relationship(NativeMissionOffer offer)=>offer.Relationship switch
        {"Hostile"=>("Hostile",1),"Unfriendly"=>("Unfriendly",2),"Cordial"=>("Cordial",4),"Friendly"=>("Friendly",5),"Allied"=>("Allied",6),_=>("Neutral",3)};
    internal static string ContactTitle(NativeMissionOffer offer)=>$"$GovernmentRankContact{Government(offer.GiverGovernment)}_{Relationship(offer).Rank}_{(offer.ContactFemale?"Female":"Male")};";
    /// <summary>
    /// The eight contact words that follow the giver name in VisitStation (avatar record u32, u64, i32, u32, str, u32, bool, bool, then the empty string
    /// length): [government word A, giver superpower (u64), 0, 0, empty string, government word B, bools 0/1]. PROVEN over 20 official VisitStation
    /// and 15 InboxMessage avatars: the u64 is the giver's superpower id (Federation 3, Independent 4); (A, B) is Democracy (0, 4), Corporate (2, 6),
    /// Dictatorship (3, 9). Other governments are not captured: POLICY Democracy's pair.
    /// </summary>
    internal static uint[] ContactWords(NativeMissionOffer offer)
    {
        var (a,b)=Government(offer.GiverGovernment) switch{"Corporate"=>(2u,6u),"Dictatorship"=>(3u,9u),_=>(0u,4u)};
        var superpower=offer.GiverSuperpower==0?FactionIdentity.Independent:offer.GiverSuperpower;
        return [a,(uint)superpower,(uint)(superpower>>32),0,0,0,b,2];
    }
    /// <summary>
    /// Courier/trade offers carry "$MissionUtil_Contract_Required_Trade_Rank;" (type 14) = "g+$MissionUtil_Trade_Rank_&lt;rank&gt;;+&lt;n&gt;" (54/54 official
    /// courier offers: n 5..8, the commander was trade rank 9). No rule for n emerged (it does not follow reward, distance or giver). INFERRED
    /// (<see cref="NativeMissionDifficulty.TradeTier"/>): n = min(8, the commander's trade rank) minus a weighted offset 0..3 taken from the offer hash
    /// (official tiers 8/7/6/5 = 61/11/11/15 of 98 non-passenger trade offers on 2026-11-07), so an offer is never above the player. The trade rank is
    /// the imported profile's (0 without one: the offer payload then advertises rank 0), fixed on the offer at generation. The rank names for 0..4 follow the captured naming of the combat/exploration keys (…_Rank_Harmless;, …_Rank_Mostly_Aimless;): inferred.
    /// </summary>
    internal static readonly string[] TradeRanks=["Penniless","Mostly_Penniless","Peddler","Dealer","Merchant","Broker","Entrepreneur","Tycoon","Elite"];
    internal static EdServerMissionParam RequiredTradeRank(NativeMissionOffer offer)=>RequiredTradeRank(NativeMissionDifficulty.TradeTier(offer.TradeRank,offer.Hash));
    /// <summary>The trade-rank param at exactly tier n (clamped to 0..8).</summary>
    internal static EdServerMissionParam RequiredTradeRank(int n)
    {
        n=Math.Clamp(n,0,8);
        return new("$MissionUtil_Contract_Required_Trade_Rank;",$"g+$MissionUtil_Trade_Rank_{TradeRanks[n]};+{n}",14,0);
    }
    internal static string Contact(NativeMissionOffer offer)=>
        $":#missionGiverFactionContact=passengerNameSeed+{offer.ContactSeed}+SeedEnd:#missionGiverFactionContactTitle={ContactTitle(offer)}";
    internal static string Avatar(NativeMissionOffer offer)=>
        $"img://avatar:Seed:{offer.ContactSeed}/Expression:eExpression_Neutral/FactionID:{offer.GiverFaction}/Labels:Gender|{(offer.ContactFemale?"female":"male")}-Faction|{Allegiance(offer.GiverSuperpower)}-Government|{Government(offer.GiverGovernment)}-Relationship|{Relationship(offer).Name}-NPCType|MissionGiver/";
    internal static EdServerMissionParam GoToStation(string name,double ls,NativeMissionDestinationKind kind=NativeMissionDestinationKind.Unknown)=>
        new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",kind),$"{name}+($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(ls)};)",21,0);
    internal static EdServerMissionParam TimeLeft(long expiry)=>new("$MISSIONUTIL_CONTRACT_TIME_LEFT;",expiry.ToString(CultureInfo.InvariantCulture),5,0);
}

/// <summary>The board facts a family generates offers from. Test: the mission test mode while it is on (null off); <see cref="Destinations"/> is
/// then the family's test-mode list. Economy: the pack system of the board (its markets and their commodity rows; null when unknown), read only
/// by test-mode parameters (<see cref="NativeCargoHandInFamily.TestCommodity"/>). TakenSettlements: the settlement markets an on-foot settlement
/// target must avoid (<see cref="NativeMissionContext.FreeSettlement"/>); the board fills it as it places offers (null: none taken). War: the
/// EDO_TW_WAR list the Thargoid-war families read (<see cref="NativeThargoidWar"/>; null: none). Conflicts: the board system's active war/civil war
/// pairs with both factions resolved (<see cref="NativeMassacreConflictFamily.Conflicts"/>; null: not read, no family that reads them is enabled, NativeMissionServices.ReadsConflicts).
/// MiningHotspots: the mining hotspot rule of this context (<see cref="NativeMiningHotspots"/>; Off: none).</summary>
internal sealed record NativeMissionContext(long Now,ulong Market,string MarketName,double MarketDistance,ulong System,string SystemName,
    IReadOnlyList<NativeMissionDestination> Destinations,Func<int,byte[]> Random,Func<ulong,double>? Standing=null,
    Func<ulong,IReadOnlyList<(StarsystemFaction Faction,string Government)>>? SystemFactions=null,int TradeRank=0,int CombatRank=0,int ExplorationRank=0,
    NativeMissionTestMode? Test=null,SystemEconomy? Economy=null,ISet<ulong>? TakenSettlements=null,IReadOnlyList<NativeTouristStop>? TouristStops=null,
    IReadOnlyList<NativeMegaship>? Megaships=null,NativeThargoidWar? War=null,IReadOnlyList<NativeMissionWar>? Conflicts=null,NativeLiveBoard? Live=null,NativePassengerRouteBoard? Routes=null,NativeLongRangeBoard? LongRange=null,Func<ulong,SystemEconomy?>? SystemOf=null,NativeWoundedWording Wounded=NativeWoundedWording.Wounded,bool MedicalEvacuationEnabled=false,NativeShadowBrokerLedger? Broker=null,long BrokerPlayed=0,bool SettlementRules=false,uint PledgedPower=0,Func<ulong,NativePowerplayAssignments.Control?>? PowerControl=null,IReadOnlySet<string>? PowerFamilies=null,uint Board=0,bool ScanDefenders=false,
    NativeMiningHotspotMode MiningHotspots=NativeMiningHotspotMode.Off,bool VanillaLike=false)
{
    /// <summary>
    /// POLICY (owner report 2026-11-05: the client refuses a second mission at a settlement already targeted): an on-foot family that targets a
    /// settlement draws only among settlements no active mission and no offer already placed on the board being built targets; with none left it
    /// offers nothing (no offer is better than one that cannot be accepted).
    /// </summary>
    internal bool FreeSettlement(NativeMissionDestination value)=>TakenSettlements is null||!TakenSettlements.Contains(value.Market);
    /// <summary>Destination systems of this pilot's unresolved satellite wrecks, both legal and illegal.</summary>
    internal IReadOnlySet<ulong>? ActiveWrecks{get;init;}
    /// <summary>POLICY: the missions that hold their settlement: the on-foot ones (concourse terminal and NPC givers). A ship mission to a
    /// settlement market holds nothing (the conflict was seen between on-foot missions only).</summary>
    internal static bool HoldsSettlement(NativeMissionOffer offer)=>offer.DestinationMarket!=0&&NativeMissionFamilies.Find(offer.Family) is {HoldsDestination:true};
    /// <summary>The taken set a board starts from: the settlements of the active on-foot missions.</summary>
    internal static HashSet<ulong> TakenBy(NativeMissionLedger ledger)=>ledger.Active.Where(mission=>HoldsSettlement(mission.Offer)).Select(mission=>mission.Offer.DestinationMarket).ToHashSet();
    /// <summary>Records a placed offer in the board's taken set (when it holds its settlement).</summary>
    internal void Take(NativeMissionOffer offer){if(HoldsSettlement(offer))TakenSettlements?.Add(offer.DestinationMarket);}
    /// <summary>
    /// POLICY (SettlementStates): the settlement states the active missions hold, by system and settlement market: the bgs_state word each was offered with
    /// (<see cref="NativeMissionOffer.SettlementState"/>), "none" for a mission offered before the word was recorded (every settlement was served Online then).
    /// The starsystem document serves a held settlement with that word until the mission ends. Only missions that hold their settlement (<see cref="HoldsSettlement"/>).
    /// </summary>
    internal static IReadOnlyDictionary<ulong,IReadOnlyDictionary<ulong,string>> SettlementPins(NativeMissionLedger ledger)=>SettlementPins([ledger]);
    /// <summary>
    /// The pins of every commander of the host (co-op: the built documents are shared, so every commander is served the same, stable pins): a settlement
    /// held by anyone stays pinned; when several missions hold it, the earliest accepted one's word wins (then the lower mission id), whatever the order
    /// of the ledgers or of the dispatches.
    /// </summary>
    internal static IReadOnlyDictionary<ulong,IReadOnlyDictionary<ulong,string>> SettlementPins(IEnumerable<NativeMissionLedger> ledgers)
    {
        var pins=new Dictionary<ulong,Dictionary<ulong,string>>();
        foreach(var mission in ledgers.SelectMany(ledger=>ledger.Active).Where(mission=>HoldsSettlement(mission.Offer)).OrderBy(mission=>mission.Accepted).ThenBy(mission=>mission.MissionId))
        {
            var system=mission.Offer.DestinationSystem&FactionIdentity.SystemMask;
            if(!pins.TryGetValue(system,out var markets))pins[system]=markets=new();
            markets.TryAdd(mission.Offer.DestinationMarket,SettlementStates.Word(mission.Offer.SettlementState));
        }
        return pins.ToDictionary(p=>p.Key,p=>(IReadOnlyDictionary<ulong,string>)p.Value);
    }
}
/// <summary>A destination market. State: the pack state of its controlling faction ("" when unknown); Surface: a planetary/settlement station type.</summary>
/// <para>Settlement: an Odyssey on-foot settlement (station type → "onFootSettlement"); the client spawns its owner's NPCs there.</para>
/// <para>Site, BodyName, BodyId: a placed settlement's bodysiteId and body (0 / "" otherwise; the settlement families need all three).</para>
/// <para>MarketType: the pack type retained for destination wording; it does not change destination eligibility.</para>
/// <para>OwnColony: in one of the commander's own colony systems, a finished colony settlement of his or a market of the colony's faction there
/// (<see cref="NativeMissionFamily.MayTargetOwnColony"/>).</para>
/// <param name="Pad">The market's largest landing pad from the pack (3 large, 2 medium, 1 small, 0 unknown): the war redirect's pad rule (docs/TW-WAR-BOARDS-SPEC.md 16.3).</param>
/// <param name="MissionBoard">The market has a mission board (<see cref="NativeMissionHandIn.Board"/>): a family that lands at its destination hands in
/// there only through it (<see cref="NativeMissionHandIn.Possible"/>). Default true: a destination built without pack services (route hubs, tests).</param>
/// <param name="SettlementBgs">A settlement's bgs_state and scenarioCSMState as its served document lists them (<see cref="SettlementStates"/>); "" when unknown
/// (not a placed settlement, no document).</param>
/// <param name="Level">A placed settlement's gameplay level as its served starsystem document names it (<see cref="INativeMissionWorld.ServedSettlementLevel"/>);
/// "" unless read: only the skimmer massacre's board inputs read it (<see cref="NativeMassacreSkimmerFamily.WithLevels"/>).</param>
/// <param name="Concourse">The market lists the pack service "Social Space" (a concourse with mission terminals): the on-foot station delivery
/// (<see cref="NativeOnFootStationDeliveryFamily"/>) hands in there. Default false: unknown counts as none (the job is never sent where nobody can walk in).</param>
internal sealed record NativeMissionDestination(ulong Market,string MarketName,double DistanceLs,ulong System,string SystemName,double DistanceLy,StarsystemFaction Faction,string State="",bool Surface=false,
    bool Settlement=false,ulong Site=0,string BodyName="",uint BodyId=0,string MarketType="",string Government="",string PrimaryEconomy="",bool OwnColony=false,int Pad=0,bool MissionBoard=true,
    string SettlementBgs="",string SettlementCsm="",string Level="",bool Concourse=false)
{
    internal NativeMissionDestinationKind Kind=>NativeMissionDestinationText.Classify(MarketType,Surface,Settlement);
    /// <summary>The settlement is served powered down (Offline or Offline_Damaged_Human): only the abandoned / offline jobs target it.</summary>
    internal bool OfflineSettlement=>SettlementStates.IsOffline(SettlementCsm);
    /// <summary>The bgs_state an offer records for its pin (<see cref="NativeMissionOffer.SettlementState"/>): the served word, else null (unknown).</summary>
    internal string? SettlementPin=>SettlementBgs.Length>0?SettlementBgs:null;
}

/// <summary>
/// The allowlist. <see cref="Handlers"/> holds every family with a handler class (a newly captured family is one entry plus its
/// handler). A family is OFFERED and ACCEPTED only when its handler exists AND the replay gate marks its template green
/// (<see cref="NativeMissionGate"/>). Missions already accepted are always served through <see cref="Find"/>, so a template that
/// turns red never strands an active mission (its transitions, record map and expiry keep working).
/// </summary>
internal static class NativeMissionFamilies
{
    internal static readonly NativeMissionFamily[] Handlers=[new NativeCourierFamily(),new NativeDonationFamily(),new NativeAssassinateFamily(),new NativeDeliveryFamily(),new NativePassengerFamily(),
        new NativeMassacreFamily(),new NativeSalvageFamily(),new NativePlanetaryScanFamily(),new NativeOnFootMassacreFamily(),
        // On-foot settlement families (concourse terminal, official settlement capture 2026-10-31): opt-in only, board pass 7.
        new NativeOnFootAssassinationFamily(),new NativeOnFootDefenceFamily(),new NativeOnFootCollectFamily(),new NativeOnFootHeistFamily(),new NativeOnFootHackDownloadFamily(),
        new NativeOnFootHackUploadFamily(),new NativeOnFootSabotageFamily(),new NativeOnFootSalvageFamily(),new NativeOnFootSalvageAbandonedFamily(),
        // INFERRED families (offers captured, no accepted run): opt-in only, built from the captured analogue named by InferredFrom.
        new NativeMiningFamily(wing:false),new NativeMiningFamily(wing:true),new NativeAltruismFamily(),new NativeDeliveryVariantFamily(founder:false),
        new NativeDeliveryVariantFamily(founder:true),new NativeAssassinationWingFamily(),new NativePassengerVipFamily(conflict:false),
        new NativePassengerVipFamily(conflict:true),new NativePassengerEvacuationFamily(),
        // INFERRED analogy families (board pass 8): solo/illegal massacre, illegal assassination, illegal salvage, smuggling, collect.
        new NativeMassacreVariantFamily(NativeMassacreVariant.SoloLegal),new NativeMassacreVariantFamily(NativeMassacreVariant.Illegal),new NativeMassacreVariantFamily(NativeMassacreVariant.IllegalBlops),
        new NativeIllegalAssassinationFamily(),new NativeSalvageIllegalFamily(),new NativeSmuggleFamily(),new NativeCollectFamily(wing:false),new NativeCollectFamily(wing:true),
        // INFERRED Salvage analogy with its own board pass 10 (pass 8 is full): rescue 80127 (registry MIS-10).
        new NativeRescueFamily(),
        // INFERRED Massacre analogy with its own board pass 11: the ship-board skimmer massacre 80002 at a settlement (registry MIS-14).
        new NativeMassacreSkimmerFamily(),
        // Sightseeing lounge families with their own board pass 12: 80097 from its own official run (opt-in "Sightseeing"), 80098 INFERRED from it.
        new NativeSightseeingFamily(conflict:false),new NativeSightseeingFamily(conflict:true),
        // Long-distance expedition 80093 (lounge, INFERRED from Sightseeing, opt-in "LongDistanceExpedition"; also needs server.json passengerLongRange), board pass 20.
        new NativeLongRangePassengerFamily(),
        // Megaship families with their own board pass 13, each from its own official run (opt-in "HackMegaship" 80006, "DisableMegaship" 80005).
        new NativeMegashipFamily(disable:false),new NativeMegashipFamily(disable:true),
        // INFERRED Thargoid-war families (docs/TW-MISSIONS-SPEC.md): opt-in only, offered only around EDO_TW_WAR systems and only in the Thargoid tab
        // (category 45): supply contracts on board pass 14, the evacuation on board pass 15, escape-pod rescue and aid delivery on board pass 17.
        new NativeTwCollectFamily(wing:false),new NativeTwCollectFamily(wing:true),new NativeTwPassengerEvacuationFamily(),
        // Planetary rescue 80124 from its own two official runs (opt-in "RescuePlanet"), board pass 16.
        new NativeRescuePlanetFamily(),
        new NativeTwRescueFamily(),new NativeTwDeliveryFamily(),new NativeTwMassacreFamily(),
        // War massacre with its own board pass 18, offered only to a giver at war with a served opponent: 79989 from its own official runs (opt-in
        // "MassacreConflict"), the wing 79990 INFERRED from it ("MassacreConflictWing").
        new NativeMassacreConflictFamily(wing:false),new NativeMassacreConflictFamily(wing:true),
        // INFERRED ship-board name variants with their own board pass 19 (NativeStateVariantFamilies.cs): courier for a service-economy, Democracy or Election giver, illegal
        // massacre and illegal assassination for a giver in a matching state or government; each opt-in only.
        new NativeCourierVariantFamily("CourierService",NativeCourierVariantFamily.Service),new NativeCourierVariantFamily("CourierDemocracy",NativeCourierVariantFamily.Democracy),
        new NativeCourierVariantFamily("CourierElections",NativeCourierVariantFamily.Elections),new NativeMassacreIllegalStateFamily(),new NativeAssassinateIllegalStateFamily(),
        // NPC giver families (RPC80 u8_10 6/7, NPC-MISSIONS.md): opt-in only, NPC boards only.
        new NativeNpcContactFamily(smuggle:true),new NativeNpcContactFamily(smuggle:false),
        // The first batch of docs/MISSION-REGISTRY.md section 5 (NativeCrisisMissionFamilies.cs): opt-in only, group key CrisisMissions, board passes 22 (ship board) and 23 (lounge).
        new NativeWoundedEvacuationFamily(),new NativeEvacuationNamesFamily(),new NativeMedicalEvacuationFamily(),new NativeWoundedRefugeeFallbackFamily(),new NativeCollectCrisisFamily(),new NativeRescueCrisisFamily(),
        new NativeSmuggleCrisisFamily(),new NativeCourierCrisisFamily(),new NativeDeliveryCrisisFamily(),new NativeVipCrisisFamily(),new NativeSalvageCrisisFamily(),new NativeMassacreCrisisFamily(),
        new NativeIllegalExtractionFamily(),new NativeIllegalEvacuationFamily(),new NativeIllegalEvacuationReturnFamily(),
        // The second batch of docs/MISSION-REGISTRY.md (NativeCrisisMissionFamilies2.cs): opt-in only, group key CrisisMissions2, board passes 24 and 25.
        ..NativeCrisisMissions2.Families,
        // INFERRED on-foot analogy families (concourse terminal, board pass 9, GROUND-MISSIONS-REGISTRY.md section 7): opt-in only.
        ..NativeOnFootAnalogy.Families,
        // POW-01 Power-aligned contracts (NativePowerContractFamilies.cs, board pass 28, group key PowerContracts).
        new NativePowerCourierFamily(),new NativePowerDeliveryFamily(),
        // The shadow broker's contract on the donation template (docs/SHADOW-BROKER-SPEC.md, board pass 26): opt-in by its own key only, never through "all".
        new NativeShadowBrokerFamily(),
        // The Thargoid-war refugee evacuation (docs/TW-MISSIONS-SPEC.md 5.6, board pass 27): a lounge offer since 2026-11-18, in "all" and "Thargoid" (docs/TW-WAR-BOARDS-SPEC.md section 4).
        new NativeTwRefugeeVipFamily(),
        // The Thargoid-war reinforcements from neighbour systems (docs/TW-WAR-BOARDS-SPEC.md 6.3, board pass 29, lounge).
        new NativeTwReinforcementFamily()];
    /// <summary>Families with a handler AND a green gate status: the only ones generated on boards and accepted.</summary>
    internal static IEnumerable<NativeMissionFamily> Enabled(NativeMissionGate gate)=>Handlers.Where(gate.Enabled);
    /// <summary>Handler lookup for stored offers and accepted missions (independent of the gate).</summary>
    internal static NativeMissionFamily? Find(string key)=>Handlers.FirstOrDefault(value=>value.Key==key)??ServerOnly.FirstOrDefault(value=>value.Key==key)
        ??(key switch
        {
            NativeNavyPromotionFamily.FamilyKey=>NativeNavyPromotions.Family,
            NativeNavyDeliveryFamily.FamilyKey=>NativeNavyPromotions.Delivery,
            NativeNavyMassacreFamily.FamilyKey=>NativeNavyPromotions.Massacre,
            NativeNavyAssassinateFamily.FamilyKey=>NativeNavyPromotions.Assassinate,
            _=>null
        });
    /// <summary>Families that only server-assigned missions use (never on a board, never in <see cref="Handlers"/>): the colony steward.</summary>
    internal static readonly NativeMissionFamily[] ServerOnly=[new NativeColonyStewardFamily()];
}

/// <summary>
/// Per-template replay status loaded from the committed, non-private gate file
/// testing_tools/living-world/backend/mission-gate.json (embedded). It is produced by the private mission replay
/// (Local/Tests/DangerouslyOffline.Tests/Missions, see MISSION-REPLAY.md): template id → green/red/unknown, evidence run count, date.
/// Fail closed: a missing or invalid file enables nothing.
/// </summary>
internal sealed class NativeMissionGate
{
    internal const string Green="green",Red="red",Unknown="unknown";
    internal const string ResourceName="DangerouslyOffline.Core.mission-gate.json";
    internal sealed record Entry(string Status,int EvidenceRuns,string Date);
    internal IReadOnlyDictionary<ulong,Entry> Templates{get;}
    /// <summary>Family keys the owner opted in for live testing although their template is not green (<see cref="OptInVariable"/>).</summary>
    internal IReadOnlySet<string> OptIn{get;}
    /// <summary>Family keys withdrawn with a "-Key" token of <see cref="OptInVariable"/> (any family, even one the replay gate marks green; accepted missions keep being served).</summary>
    internal IReadOnlySet<string> OptOut{get;}
    /// <summary>Whether a family's scenario encounters can be served (<see cref="NativeEncounterServing"/>); null: no such check (test and tool gates).</summary>
    internal Func<NativeMissionFamily,bool>? Served{get;}
    /// <summary>The committed quarantine (<see cref="QuarantineResourceName"/>): family key → reason. A quarantined family is never offered, also not under
    /// "all" or a group key. Its key named on its own in <see cref="OptInVariable"/> (<see cref="Named"/>) lifts the quarantine only: a family whose
    /// encounter is not served (<see cref="Served"/>) also needs <see cref="OptInUnservedEncounters"/>.</summary>
    internal IReadOnlyDictionary<string,string> Blocked{get;}
    /// <summary>Family keys named on their own in the opt-in list (not reached through "all" or a group key).</summary>
    internal IReadOnlySet<string> Named{get;}
    private NativeMissionGate(IReadOnlyDictionary<ulong,Entry> templates,IReadOnlySet<string>? optIn=null,IReadOnlySet<string>? optOut=null,Func<NativeMissionFamily,bool>? served=null,
        IReadOnlyDictionary<string,string>? blocked=null,IReadOnlySet<string>? named=null)
    {Templates=templates;OptIn=optIn??new HashSet<string>();OptOut=optOut??new HashSet<string>();Served=served;Blocked=blocked??new Dictionary<string,string>();Named=named??new HashSet<string>();}
    /// <summary>A green template enables only its own (non-inferred) family; an inferred family sharing the id (e.g. the 80027 canister variant) needs its opt-in.
    /// A family whose RequestEncounter this server cannot serve is not enabled either (<see cref="Served"/>), unless <see cref="OptInUnservedEncounters"/> is named,
    /// nor a quarantined one (<see cref="Blocked"/>) unless its key is named on its own: offers and accepts stop; missions already accepted keep being served
    /// (their handler is found without the gate).</summary>
    // The promotion variants share the owner switch. Freight additionally requires the normal cargo chain.
    internal bool Enabled(NativeMissionFamily family)=>family is NativeNavyPromotionFamily?!OptOut.Contains(family.Key):
        family is NativeNavyDeliveryFamily?!OptOut.Contains(NativeNavyPromotionFamily.FamilyKey)&&!OptOut.Contains(family.Key)&&Enabled(NativeMissionFamilies.Find("Delivery")!):
        // A combat promotion follows its base chain (its template, opt-in and encounter serving): MassacreSolo or Assassinate.
        family is INativeNavyCombatPromotion combat?!OptOut.Contains(NativeNavyPromotionFamily.FamilyKey)&&!OptOut.Contains(family.Key)
            &&NativeMissionFamilies.Find(combat.BaseKey) is {} baseFamily&&Enabled(baseFamily):
        !OptOut.Contains(family.Key)&&(family.InferredFrom is null&&Templates.TryGetValue(family.TemplateId,out var entry)&&entry.Status==Green||OptIn.Contains(family.Key))
        &&(Served is null||UnservedEncounters||Served(family))&&(!Blocked.ContainsKey(family.Key)||Named.Contains(family.Key));
    /// <summary>The same gate with an encounter check (<see cref="Served"/>).</summary>
    internal NativeMissionGate WithServing(Func<NativeMissionFamily,bool>? served)=>new(Templates,OptIn,OptOut,served,Blocked,Named);
    /// <summary>The same gate with a quarantine (<see cref="Blocked"/>).</summary>
    internal NativeMissionGate WithQuarantine(IReadOnlyDictionary<string,string> blocked)=>new(Templates,OptIn,OptOut,Served,blocked,Named);

    internal static NativeMissionGate Empty{get;}=new(new Dictionary<ulong,Entry>());
    private static readonly Lazy<NativeMissionGate> committed=new(()=>LoadCommitted().WithQuarantine(LoadQuarantine())
        .WithOptIn(Environment.GetEnvironmentVariable(OptInVariable)).WithServing(NativeEncounterServing.Served));
    internal const string QuarantineResourceName="DangerouslyOffline.Core.mission-quarantine.json";
    /// <summary>The committed quarantine (testing_tools/living-world/backend/mission-quarantine.json, embedded; hand-written, unlike the generated gate file).
    /// Missing or invalid: nothing is quarantined, with a warning (the encounter check still applies).</summary>
    private static IReadOnlyDictionary<string,string> LoadQuarantine()
    {
        try
        {
            using var stream=typeof(NativeMissionGate).Assembly.GetManifestResourceStream(QuarantineResourceName);
            if(stream is null)throw new InvalidDataException("The mission quarantine is not embedded.");
            using var reader=new StreamReader(stream,new UTF8Encoding(false,true));
            var blocked=ParseQuarantine(reader.ReadToEnd());
            foreach(var (key,reason) in blocked)
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","gate.quarantined","A mission family is quarantined (offered only when its key is named on its own in EDO_MISSION_OPTIN).",
                    new Dictionary<string,string?>{["family"]=key,["reason"]=reason});
            return blocked;
        }
        catch(Exception error)when(error is InvalidDataException or IOException or DecoderFallbackException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","gate.quarantine-invalid","The mission quarantine is unusable; nothing is quarantined.",exception:error);
            return new Dictionary<string,string>();
        }
    }
    /// <summary>Strict parse: schema 1, "families" object keyed by a handler family key, each with a non-empty "reason".</summary>
    internal static IReadOnlyDictionary<string,string> ParseQuarantine(string json)
    {
        try
        {
            using var document=System.Text.Json.JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=System.Text.Json.JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.ValueKind!=System.Text.Json.JsonValueKind.Number||schema.GetInt32()!=1
                ||!root.TryGetProperty("families",out var families)||families.ValueKind!=System.Text.Json.JsonValueKind.Object)
                throw new InvalidDataException("Invalid mission quarantine.");
            var blocked=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var property in families.EnumerateObject())
            {
                if(NativeMissionFamilies.Find(property.Name) is null||property.Value.ValueKind!=System.Text.Json.JsonValueKind.Object||!property.Value.TryGetProperty("reason",out var reason)
                    ||reason.ValueKind!=System.Text.Json.JsonValueKind.String||string.IsNullOrWhiteSpace(reason.GetString())||!blocked.TryAdd(property.Name,reason.GetString()!))
                    throw new InvalidDataException("Invalid mission quarantine entry.");
            }
            return blocked;
        }
        catch(Exception error)when(error is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid mission quarantine.",error);
        }
    }
    /// <summary>The committed gate (embedded resource; <see cref="Empty"/> when it is missing or invalid) plus the owner's opt-in list.</summary>
    internal static NativeMissionGate Committed=>committed.Value;
    /// <summary>
    /// OWNER TEST AID (off by default): a comma-separated list of handler family keys (e.g. "Massacre") offered and accepted although the
    /// replay gate does not mark their template green, so a family whose lifecycle is partly INFERRED can be live-tested and captured. Keys:
    /// Massacre, Salvage, PlanetaryScan, and the INFERRED families Mining, MiningWing, Altruism, DeliveryWing, DeliveryFounder, AssassinationWing,
    /// PassengerVIP, PassengerVIPConflict, PassengerEvacuation (SPACE-MISSIONS-STATUS.md), the INFERRED analogy families MassacreSolo (79996),
    /// MassacreIllegal (79991), MassacreIllegalBLOPS (79992), AssassinateIllegal (79941), SalvageIllegal (80132), Smuggle (80142), Collect (79954),
    /// CollectWing (79959), Rescue (80127) (SPACE-MISSIONS-REGISTRY.md section 4), MassacreSkimmer (80002, GROUND-MISSIONS-STATUS.md section 12), the
    /// long-distance expedition LongDistanceExpedition (80093; INFERRED from Sightseeing, also needs server.json online.economy.passengerLongRange), the
    /// sightseeing families Sightseeing (80097) and SightseeingConflict (80098), the megaship families HackMegaship (80006) and DisableMegaship (80005), the planetary rescue RescuePlanet (80124), the war
    /// massacre families MassacreConflict (79989) and MassacreConflictWing (79990), the INFERRED ship-board name variants CourierService, CourierDemocracy, CourierElections (79960), MassacreIllegalState
    /// (79991) and AssassinateIllegalState (79941) (NativeStateVariantFamilies.cs, board pass 19), and the NPC giver families NpcSmuggleContact,
    /// NpcDeliveryContact (NPC-MISSIONS.md), and the INFERRED on-foot analogy families (NativeOnFootAnalogyFamilies.cs; the group key
    /// <see cref="OptInOnFootAnalogy"/> opts in all of them), and the INFERRED Thargoid-war families TWPassengerEvacuation, TWCollect, TWCollectWing, TWRescue, TWDelivery, TWMassacre
/// and TWRefugeeVIP (docs/TW-MISSIONS-SPEC.md; the group key <see cref="NativeThargoidWarFamilies.GroupKey"/> opts in all of them; each also needs EDO_TW_WAR). Only keys
    /// with a handler class are honoured; unknown keys are ignored. Every honoured key is logged once as a warning. The key "all" opts in every
    /// handler family except the ones that must be named (<see cref="NativeMissionFamily.ExplicitOptIn"/>; the full list exceeds the launcher's 256-character opt-in value). The first batch of docs/MISSION-REGISTRY.md section 5 is opted in by its keys or the group key
    /// CrisisMissions; a "-Key" token (a key or group key) withdraws a family after "all" is expanded.
    /// </summary>
    internal const string OptInVariable="EDO_MISSION_OPTIN",OptInAll="all";
    /// <summary>Group key (any case): every INFERRED on-foot analogy family (board pass 9, NativeOnFootAnalogyFamilies.cs), whose keys together exceed the
    /// launcher's 256-character opt-in value.</summary>
    internal const string OptInOnFootAnalogy="OnFootAnalogy";
    /// <summary>Opt-in token (any case) that is a switch, not a family: the settlement rules of NativeOnFootSettlementRules. Named only: "all" never turns it on (it reshapes existing terminal boards), "-OnFootSettlementRules" withdraws it.</summary>
    internal const string OptInSettlementRules="OnFootSettlementRules";
    /// <summary>Whether the settlement rules were opted in (<see cref="OptInSettlementRules"/>).</summary>
    internal bool SettlementRules=>OptIn.Contains(OptInSettlementRules)&&!OptOut.Contains(OptInSettlementRules);
    /// <summary>OWNER TEST AID, a switch named only ("all" never turns it on): families whose scenario encounter this server cannot serve
    /// (<see cref="NativeEncounterServing"/>) are offered anyway, for captures of the official encounter or tests of the client side.</summary>
    internal const string OptInUnservedEncounters="UnservedEncounters";
    internal bool UnservedEncounters=>OptIn.Contains(OptInUnservedEncounters)&&!OptOut.Contains(OptInUnservedEncounters);
    /// <summary>A "-Key" token (key or group key, any place in the list) withdraws that family after the positive tokens are expanded, so "all,-CourierCrisis" disables one misbehaving family without the whole list; changes need a server restart, like the whole variable.</summary>
    internal NativeMissionGate WithOptIn(string? list)
    {
        var tokens=(list??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        HashSet<string> Expand(IEnumerable<string> requested,bool withdrawing=false)
        {
            var names=requested.ToArray();
            bool Group(string key)=>names.Contains(key,StringComparer.OrdinalIgnoreCase);
            return (Group(OptInAll)?NativeMissionFamilies.Handlers.Where(family=>withdrawing||!family.ExplicitOptIn).Select(family=>family.Key).Concat(names.Where(key=>NativeMissionFamilies.Find(key) is {ExplicitOptIn:true}))
                    :names.Concat(NativeMissionFamilies.Handlers.Where(family=>Group(OptInOnFootAnalogy)&&NativeOnFootAnalogy.Member(family)
                        ||Group(NativeThargoidWarFamilies.GroupKey)&&NativeThargoidWarFamilies.Member(family)&&(withdrawing||!family.ExplicitOptIn)||Group(NativeCrisisMissions.GroupKey)&&NativeCrisisMissions.Member(family)
                        ||Group(NativeCrisisMissions2.GroupKey)&&NativeCrisisMissions2.Member(family)||Group(NativePowerContracts.GroupKey)&&NativePowerContracts.Member(family)).Select(family=>family.Key))
                        .SelectMany(key=>NativeCrisisMissions.Companions(key).Prepend(key)))
                .Where(key=>NativeMissionFamilies.Find(key) is not null)
                .Concat(names.Where(key=>key.Equals(OptInSettlementRules,StringComparison.OrdinalIgnoreCase)).Take(1).Select(_=>OptInSettlementRules))
                .Concat(names.Where(key=>key.Equals(OptInUnservedEncounters,StringComparison.OrdinalIgnoreCase)).Take(1).Select(_=>OptInUnservedEncounters)).ToHashSet(StringComparer.Ordinal);
        }
        var withdrawn=Expand(tokens.Where(value=>value.StartsWith('-')).Select(value=>value[1..].Trim()).Where(value=>value.Length>0),withdrawing:true);
        var keys=Expand(tokens.Where(value=>!value.StartsWith('-')));
        keys.ExceptWith(withdrawn);
        if(keys.Count==0&&withdrawn.Count==0)return this;
        foreach(var key in keys.Where(value=>NativeMissionFamilies.Find(value) is not null))
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","gate.opt-in","A mission family is offered by owner opt-in although its replay gate is not green.",
                new Dictionary<string,string?>{["family"]=key,["template"]=NativeMissionFamilies.Find(key)!.TemplateId.ToString(CultureInfo.InvariantCulture),
                    ["status"]=Templates.TryGetValue(NativeMissionFamilies.Find(key)!.TemplateId,out var entry)?entry.Status:Unknown});
        foreach(var key in withdrawn.Where(value=>NativeMissionFamilies.Find(value) is not null))DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","gate.opt-out","A mission family is withdrawn by the owner opt-in list.",new Dictionary<string,string?>{["family"]=key});
        // A key named on its own (not through "all" or a group key) is the only way past the quarantine.
        var named=tokens.Where(value=>!value.StartsWith('-')).Where(value=>NativeMissionFamilies.Find(value) is not null&&!withdrawn.Contains(value)).ToHashSet(StringComparer.Ordinal);
        return new(Templates,keys,withdrawn,Served,Blocked,named);
    }
    /// <summary>A gate with explicit statuses (tests and tools); a template id named twice (a sled variant shares 80027 with its analogue) keeps its first status.</summary>
    internal static NativeMissionGate Of(params (ulong TemplateId,string Status)[] entries)=>
        new(entries.DistinctBy(entry=>entry.TemplateId).ToDictionary(entry=>entry.TemplateId,entry=>new Entry(entry.Status,0,"")));

    private static NativeMissionGate LoadCommitted()
    {
        try
        {
            using var stream=typeof(NativeMissionGate).Assembly.GetManifestResourceStream(ResourceName);
            if(stream is null)return Empty;
            using var reader=new StreamReader(stream,new UTF8Encoding(false,true));
            return Parse(reader.ReadToEnd());
        }
        catch(Exception error)when(error is InvalidDataException or IOException or DecoderFallbackException){return Empty;}
    }
    /// <summary>Strict parse: schema 1, "templates" object keyed by decimal template id, each with a known status.</summary>
    internal static NativeMissionGate Parse(string json)
    {
        try
        {
            using var document=System.Text.Json.JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=System.Text.Json.JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.ValueKind!=System.Text.Json.JsonValueKind.Number||schema.GetInt32()!=1
                ||!root.TryGetProperty("templates",out var templates)||templates.ValueKind!=System.Text.Json.JsonValueKind.Object)
                throw new InvalidDataException("Invalid mission gate.");
            var entries=new Dictionary<ulong,Entry>();
            foreach(var property in templates.EnumerateObject())
            {
                if(!ulong.TryParse(property.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||property.Value.ValueKind!=System.Text.Json.JsonValueKind.Object
                    ||!property.Value.TryGetProperty("status",out var status)||status.ValueKind!=System.Text.Json.JsonValueKind.String||status.GetString() is not (Green or Red or Unknown))
                    throw new InvalidDataException("Invalid mission gate entry.");
                var runs=property.Value.TryGetProperty("evidenceRuns",out var count)&&count.ValueKind==System.Text.Json.JsonValueKind.Number?count.GetInt32():0;
                var date=property.Value.TryGetProperty("date",out var day)&&day.ValueKind==System.Text.Json.JsonValueKind.String?day.GetString()!:"";
                if(runs<0||!entries.TryAdd(id,new(status.GetString()!,runs,date)))throw new InvalidDataException("Invalid mission gate entry.");
            }
            return new(entries);
        }
        catch(Exception error)when(error is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid mission gate.",error);
        }
    }
}

/// <summary>
/// Mission_Courier (template 79960, category 54): deliver data to another station; three reward options. Captured end to end
/// (offer, accept, RPC89/90 objectives at the destination, turn-in with RewardChoice, abandon pattern from Delivery).
/// </summary>
internal class NativeCourierFamily:NativeMissionFamily
{
    /// <summary>The far-star premium is priced inside the family (NativeFarStationReward.Scale on #reward before the options derive).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.InFamily;
    /// <summary>The far-star bonus and the planetary premium this family priced into #reward (PricedReward / Generate).</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>NativeMissionPremiums.FarAndPlanetary(offer);
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    /// <summary>
    /// The giver states with an official state name (EVIDENCE: board names `Mission_Courier_Expansion` (corpus v4, captured run), `_CivilWar`
    /// (corpus v4), `_Boom` (raw board 2026-10-29), `_Lockdown` (raw board 2026-10-31), `_War` (board of 2026-11-05); each has the complete client
    /// localisation set of `Mission_Courier_Expansion`, build 334925, 28 keys, checked 2026-11-05). POLICY: a giver in one of these states offers
    /// that name (the template id stays 79960 by name, INFERENCE); any other giver the base name. The government name `_Democracy` is not served
    /// (a government, not a state; it would rename every Democracy giver's offer).
    /// </summary>
    internal static readonly string[] StateNames=["War","CivilWar","Expansion","Boom","Lockdown"];
    public override string Key=>"Courier";
    public override string Template=>"Mission_Courier";
    public override string? PlacedStateName(NativeMissionOffer offer)=>StateTemplate(Template,offer,StateNames);
    public override string TemplateFor(NativeMissionOffer offer)=>offer.StateName??Template;
    public override ulong TemplateId=>79960;
    public override uint Category=>54;
    public override string ShortName=>"Courier";
    public override byte TurnInU70=>4;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,1,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,3,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Expire,0,Failed),
        new(NativeMissionListener.Ship,2,3,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.DestinationStation,0,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        // Captured expiry (one official run): state 5 [InstantProgress#4 t0 -> 7, InboxMessage#5 t1, MissionFailedExternalPanelEntry#6 t2], then
        // state 7 [MissionFailedExternalPanelEntry#6 t0]. t1/t2 in state 5 and t0 in state 7 were not sent by the client: POLICY.
        new(NativeMissionListener.Ship,4,0,InstantProgress,NativeMissionTransition.Progress,Failed,FailedShown),
        new(NativeMissionListener.Ship,5,1,InboxMessage,NativeMissionTransition.Progress,Failed),
        new(NativeMissionListener.Ship,6,2,FailedPanel,NativeMissionTransition.Progress,Failed),
        new(NativeMissionListener.Ship,6,0,FailedPanel,NativeMissionTransition.Close,FailedShown),
    ];
    internal const uint Failed=5,FailedShown=7;
    internal const string InstantProgress="InstantProgress",InboxMessage="InboxMessage",FailedPanel="MissionFailedExternalPanelEntry";
    /// <summary>POLICY: the client sends its expiry Timeout itself (captured), so the sweep waits 7 days before failing a courier it never heard from,
    /// and it removes a failed courier (state 5/7) whose last objective the client never answered without a second penalty.</summary>
    public override long SweepGraceSeconds=>7*24*3600;
    public override bool PenaltyApplied(NativeMission mission)=>mission.State is Failed or FailedShown;
    /// <summary>Captured h148 0 on both failure RPC86s; 2 otherwise (refused turn-in, short timer).</summary>
    public override byte ProgressH148Of(NativeMission mission)=>mission.State is Failed or FailedShown?(byte)0:ProgressH148;
    /// <summary>POLICY fit over 29 captured courier offers: #reward = 8843 + 1198·ly + 275.7·sqrt(ls) (residual within ~20%). The offered #reward
    /// adds the POLICY far-station bonus on top (<see cref="NativeFarStationReward"/>, in <see cref="Generate"/>).</summary>
    internal static double BaseReward(double ly,double ls)=>Math.Round(8843+1198*ly+275.7*Math.Sqrt(Math.Max(0,ls)));
    /// <summary>Captured courier offers: option 1 credits = 1.1·#reward + 10000 (29/29 within 1%). POLICY for the other two.</summary>
    internal static List<NativeMissionOption> Options(double reward)
    {
        var boost=1+reward/310000; // captured boosted rep/influence ≈ base × (1 + #reward/310000)
        var minor=Math.Round(10000+0.1*reward,6);
        return
        [
            new(){Credits=Math.Round(1.1*reward+10000),Reputation=2.97,Influence=5.94,Boost=0},
            new(){Credits=minor,Reputation=Math.Round(2.97*boost,6),Influence=5.94,Boost=1},
            new(){Credits=minor,Reputation=2.97,Influence=Math.Round(5.94*boost,6),Boost=2},
        ];
    }
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var candidates=context.Destinations.Where(value=>value.Market!=context.Market).ToArray();
        if(candidates.Length==0)yield break;
        var used=new List<int>();
        for(var i=0;i<2&&i<candidates.Length;i++)
        {
            // POLICY destination weighting (NativeMissionPads.Pick): medium-pad stations most often, large-pad stations often, surface rarely; picked by a
            // per-board hash, no draw.
            var index=NativeMissionPads.Pick(candidates,NativeMissionPads.Mix(context.Now,context.Board,context.Market,ordinal,i),used);used.Add(index);
            var destination=candidates[index];
            // POLICY far-station bonus (NativeFarStationReward) on #reward, then the planetary premium (NativeMissionPads.Premium), before the options derive from it.
            var reward=context.VanillaLike?BaseReward(destination.DistanceLy,destination.DistanceLs):NativeMissionPads.Premium(NativeFarStationReward.Scale(BaseReward(destination.DistanceLy,destination.DistanceLs),destination.DistanceLs),destination.Surface||destination.Settlement);
            yield return new()
            {
                Family=Key,Expiry=context.Now+24*3600,BaseReward=reward,Options=Options(reward),TradeRank=Math.Clamp(context.TradeRank,0,8),
                DestinationPad=destination.Pad,DestinationKind=destination.Kind,DestinationMarket=destination.Market,DestinationMarketName=destination.MarketName,DestinationDistance=destination.DistanceLs,
                DestinationSystem=destination.System,DestinationSystemName=destination.SystemName,DistanceLy=destination.DistanceLy,
                DestinationFaction=destination.Faction.Id,DestinationFactionName=destination.Faction.Name,DestinationSuperpower=destination.Faction.Superpower,
            };
        }
    }
    /// <summary>The courier option records (the station delivery on the concourse reuses them).</summary>
    protected static IEnumerable<EdServerMissionParam> CourierOptionParams(NativeMissionOffer offer)=>OptionParams(offer);
    private static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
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
            // Captured order: the boosted entry first, then the remaining ones in reward/state/rep/influence order.
            EdServerMissionParam[] ordered=o.Boost switch{1=>[rep,reward,effect,inf],2=>[inf,reward,effect,rep],_=>[reward,effect,rep,inf]};
            foreach(var p in ordered)yield return p;
        }
    }
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..OptionParams(offer),
        new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
        GoToStation(offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        RequiredTradeRank(offer),
        new("","$MISSIONUTIL_CONTRACT_GOTO_STATION_INVALID_VAGUE;",28,1),
        // 54/54 official courier offers carry this warning (type 41, flag 0) right before the route tip.
        new("","Mission_HostileShips_Warning",41,0),
        new("","Mission_Route_Tip",40,0),
    ];
    public override string Variables(NativeMissionOffer offer)=>
        $":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}:#reward={F6(offer.BaseReward)}:#factionToKill={offer.DestinationFactionName}{Contact(offer)}";
    /// <summary>Test mode: the expiry only (the destination is already a near one and the reward its formula's value for that distance).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context){TestExpiry(offer,settings,context);return true;}
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0; // captured 0 for every courier offer
    /// <summary>POLICY: the short kind-2 timer (transition 3) is issued only until it elapses, so answering its own transition with
    /// RPC86 never re-arms it.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now)=>spec.Transition!=3||now<mission.Accepted+ShortTimerSeconds;
    internal const long ShortTimerSeconds=120;
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            InstantProgress=>new EdServerMissionBitWriter().ToBitField(),
            InboxMessage=>FailureInbox(mission),
            FailedPanel=>new EdServerMissionBitWriter().Text(TemplateFor(offer)+"_name").Text(TemplateFor(offer)+"_FailedPanel_description").U64(mission.MissionId)
                .Params([new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1)]).U64(Category).Text("").ToBitField(),
            EdServerMissionObjectiveCodec.Timeout=>spec.Transition==2
                ?EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1)
                :EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.Accepted+ShortTimerSeconds),2), // POLICY: captured +116 s / +166 s after accept
            EdServerMissionObjectiveCodec.Panel=>EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=TemplateFor(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    ..OptionParams(offer),
                    GoToStation(offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
                    new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.DestinationSystemName,39,0),
                    new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                    TimeLeft(offer.Expiry),
                    new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                ],
                Systems=[offer.DestinationSystem,offer.DestinationSystem],Markets=[offer.DestinationMarket],Category=Category,
                Flags=(BigInteger.One<<47)|(BigInteger.One<<50),ShortName=ShortName,
            }),
            _=>EdServerMissionObjectiveCodec.WriteVisitStation(new()
            {
                Template=TemplateFor(offer),
                Params=[..OptionParams(offer),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1)],
                Kind=1,Category=Category,StationFaction=offer.DestinationFaction,ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),
                GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.DestinationMarket,
            }),
        };
    }
    /// <summary>
    /// The failure inbox (captured courier expiry, catalogue InboxMessage): mission id, u32 5, T_FailureInbox_001, no params, category,
    /// title, T_Name, bools 0/0, the giver contact (seed, avatar, title) and its avatar record [giver faction, giver name, government
    /// word A, superpower, 0, 0, "", word B, bools 0/1, ""], then a u32 unique per mission (meaning unknown: the offer hash, as for the
    /// passenger inbox, POLICY) and "".
    /// </summary>
    private EdServerMissionBitField FailureInbox(NativeMission mission)
    {
        var offer=mission.Offer;var words=ContactWords(offer);var template=TemplateFor(offer);
        var superpower=offer.GiverSuperpower==0?FactionIdentity.Independent:offer.GiverSuperpower;
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(5).Text(template+"_FailureInbox_001").Params([]).U64(Category).Text(template+"_FailureInbox_001_Title").Text(template+"_Name")
            .Bool(false).Bool(false).U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(superpower).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32(offer.Hash|0x8000_0000).Text("").ToBitField();
    }
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem);
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        mission.Offer.DestinationFaction==mission.Offer.GiverFaction
            ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)]
            :[(mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,false),
              (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        mission.Offer.DestinationFaction==mission.Offer.GiverFaction
            ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)]
            :[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true),(mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,false)];
}

/// <summary>
/// Mission_AltruismCredits (template 79935, category 42): donate credits at the giver station. Captured end to end ×8;
/// four tiers on the official boards (<see cref="Tiers"/>).
/// </summary>
internal class NativeDonationFamily:NativeMissionFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    public override string Key=>"AltruismCredits";
    public override string Template=>"Mission_AltruismCredits";
    public override ulong TemplateId=>79935;
    public override uint Category=>42;
    public override string ShortName=>"AltruismCredits";
    public override byte TurnInU70=>3;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.GiverStation,1,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,2,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
    ];
    /// <summary>Donation tiers (amount, reputation, influence) and their weight among 66 official donation offers (corpus v1): PROVEN values,
    /// frequency POLICY.</summary>
    internal static readonly (long Amount,double Reputation,double Influence,int Weight)[] Tiers=
        [(450_000,3.0,3.96,15),(575_000,3.2,4.62,10),(750_000,3.6,5.28,2),(1_000_000,4.0,5.94,39)];
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var total=Tiers.Sum(tier=>tier.Weight);
        var pick=(int)(BitConverter.ToUInt32(context.Random(4))%(uint)total);
        var tier=Tiers[^1];
        foreach(var candidate in Tiers){if(pick<candidate.Weight){tier=candidate;break;}pick-=candidate.Weight;}
        yield return new()
        {
            Family=Key,Expiry=context.Now+4*3600,BaseReward=tier.Amount,
            Options=[new(){Credits=-tier.Amount,Reputation=tier.Reputation,Influence=tier.Influence}],
        };
    }
    private static EdServerMissionParam Donate(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_REWARD_DONATE;",F6(-offer.BaseReward),3,1);
    /// <summary>The summons panel's extra params: the combat rank "Deadly" (7, the skull) and the type-41 warning (client keys verified, 334925 EN/RU).</summary>
    internal static readonly EdServerMissionParam[] SummonsMarks=[NativeAssassinateFamily.RequiredCombatRank(7),new("","Mission_HostileShips_Warning",41,0)];
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        Donate(offer),TimeLeft(offer.Expiry),
        new("$MissionUtil_Reputation_Effect;",F6(offer.Options[0].Reputation),34,1),
        new("$MissionUtil_Influence_Effect;",F6(offer.Options[0].Influence),35,1),
        new("","Mission_AltruismCredits_Tip",40,0),
    ];
    public override string Variables(NativeMissionOffer offer)=>$":#Donation={F6(offer.BaseReward)}{Contact(offer)}";
    /// <summary>Test mode: the expiry only (the donation tiers are the formula).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context){TestExpiry(offer,settings,context);return true;}
    /// <summary>Captured q38 = the seconds left on the offer when the board was sent (13444, 13713).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            EdServerMissionObjectiveCodec.Timeout=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1),
            EdServerMissionObjectiveCodec.Panel=>EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=TemplateFor(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    Donate(offer),GoToStation(offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
                    new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                    new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                    TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                    // Frontier justice slice 4: the court summons carries the skull (the first type 13..17 param with level > 6) and the hostile-ships
                    // warning. Both are INFERRED on a panel (the evidence is offer-level, SERVER-DRIVEN-SPAWN.md B.0); remove these two if the live panel breaks.
                    ..(NativeServerMissions.Kind(mission)==NativeJusticeSummons.MissionKind?SummonsMarks:Array.Empty<EdServerMissionParam>()),
                ],
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,Flags=BigInteger.Zero,ShortName=ShortName,
            }),
            _=>EdServerMissionObjectiveCodec.WriteVisitStation(new()
            {
                Template=TemplateFor(offer),Params=[Donate(offer),TimeLeft(offer.Expiry)],Kind=3,Category=Category,StationFaction=offer.GiverFaction,
                ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
            }),
        };
    }
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)option.Credits;
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
