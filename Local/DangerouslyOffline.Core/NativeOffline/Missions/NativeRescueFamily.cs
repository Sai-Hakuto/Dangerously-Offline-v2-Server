using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Rescue (template 80127, category 53, short name "Rescue"; opt-in key "Rescue", registry MIS-10): liberate six hostages held by a named
/// captor in a nearby system and bring them back to the giver. INFERRED family: the private corpus v4 holds 53 official board offers (48 base,
/// 5 "_Agricultural"; 3 captures; 26 content-unique Hostage offers) and NO accepted run.
/// <para>EVIDENCE (53/53 offers unless counted): the record order 29 cargo type (CargoMissionCriticalWrapper), 8 cargo space, 74 "&lt;C&gt;:&lt;n&gt;:mission:clean:true",
/// 20 Assassination_Target = the captor's pilot seed (= #pilotName1), 1 ASSOCIATE (a faction of the target system), 39/22 target system, 5 TIME_LEFT,
/// 13 combat rank, 18 "fb", 41 HostileShips, 40 Piracy, 40 FSDInterdictor, 40 DiscoveryScanner, then the three options; cargo Hostage ×6 (50/53;
/// ComercialSamples ×6 2, PreciousGems ×3 1); option 1 = trunc(1.1·#reward + 10000); reputation = influence = 0.66 × (combat rank + 1); q38 0; the
/// variable list below; #destinationStationName is a station of the target system (53/53), never the giver. The client text (build 334925)
/// says where the turn-in is: Mission_ReturnGoods "Take the items to $#StartStationname; in the $#StartStationSystemname; system" (the giver).</para>
/// <para>EVIDENCE re-check (official boards of 2026-11-07, 59 content-unique 80127 offers: 29 base, 30 "_Elections" with DiplomaticBag ×6 20 and
/// PoliticalPrisoner ×3 10): base cargo Hostage ×6 29/29; the record order above 46/59 (8 add the empty pair 27/89, 5 the pair 27/30); the
/// Assassination_Target seed = #pilotName1 59/59 (all in 23087..2995468); "$MISSIONUTIL_CONTRACT_ASSOCIATE;" 59/59; #destinationStationName in the
/// target system 59/59; option 1 = trunc(1.1·#reward + 10000) 29/29; base combat tiers 0..7; no "requires SRV" record (2) on any offer (80124: 22/22).</para>
/// <para><b>Client keys (EVIDENCE, build 334925, EN and RU).</b> The base name's own keys (variant prefixes excluded) hold "_description",
/// "_BeaconScanned_description", "_BeaconScannedInbox_001", "_GotGoods_Inbox_001", "_GotCargo_description", "_Pirates_description",
/// "_PiratesInbox_001", the bodyguard, kill-target and destination-change texts, and NO "_NavBeaconInbox_001", "_Pirate_description",
/// "_CollectReward_description", "_Race_001" or "_Race_description" (the "mission_rescue_planett_dynamicscan_*_race_001" keys under the same prefix
/// belong to another name, "Mission_Rescue_PlanetT_DynamicScan", which has no "_name" key). So: no race state, no CalculateTimeToMarket, no race
/// bonus (unlike Mission_Rescue_Planet 80124, <see cref="NativeRescuePlanetFamily"/>).</para>
/// <para><b>Chain.</b> Salvage 80130 and Mission_Rescue_Planet 80124 (two complete official runs, 2026-11-07) have the same skeleton: the client
/// places the site in the target system and reports it with its body, a "beacon scanned" state, the search, CheckPlayerCargo (the cargo aboard), a
/// "got the goods" state, the return and the turn-in at the giver. INFERRED from 80124 because 80127 holds 80124's texts and not Salvage's: the
/// "signal found" panel #15 of the found, search and recovered states says "_BeaconScanned_description" (80124 panel #21 of states 3 and 0; Salvage
/// has no such key and showed "_description"), and the recovered state adds the "_GotGoods_Inbox_001" inbox (80124 #14 of state 16; index 14 is free
/// in the Salvage graph, here transition 2 after the voice notification and the panel). INFERRED from Salvage (80127 holds the Salvage-only texts
/// "_Pirates_description"/"_PiratesInbox_001", lacks 80124's "_CollectReward_description", and needs no SRV): the signal source (the captured
/// "usscargodropmission_playerevent" with its "USSCargoMission" item naming Hostage ×6: the client spawns scoopable canisters, collected over
/// RPC100/RPC101 by <see cref="NativeCargoBridge"/>, which tags them with this mission; 80124's SpawnPOI places a planetary wreck scene for the SRV),
/// the pirates state and its texts, the return, the turn-in VisitStation at the giver, the results (RPC87 u70 1: the ASSOCIATE faction down, giver
/// up; the hostages leave the hold; 80124 lists the giver alone, but its offer names no ASSOCIATE faction) and the failure on expiry. The official
/// rescue spawn is UNKNOWN: the client holds "mission_rescue_{easy,medium,hard}{trader,smuggler}_playerevent" records ($USS_Type_MissionTarget;) and
/// the text names a captor ("held captive by $#pilotname1;") with bodyguards, but the event-item slot name that would put the hostages in the
/// captor's hold is not in the client data, so the captor, its escort and the "kill the target" branch are not served (no guessed spawn).</para>
/// <para><b>Options</b> (<see cref="RescueOptions"/>; EVIDENCE fit over the 29 base offers of 2026-11-07, none of which shows the Salvage layout).
/// Option 1: credits trunc(1.1·#reward + 10000), reputation = influence = 0.66 × (tier + 1) (29/29). Options 2 and 3 never repeat a kind; the
/// ordered kind pairs are <see cref="OptionPairs"/> (29/29; slot 2: commodity 15, influence 6, reputation 4, material 4; slot 3: material 11,
/// reputation 9, influence 6, commodity 3). Every non-boosted reputation and influence is the nominal (29/29). The record layouts are the shared ones
/// (commodity 43/49 and material 42/48 first, a boosted reputation or influence record first; 87/87 options). A boost: boosted = nominal + share × option 1 / 100000, at least 6.01,
/// credits option 1 − 100000 × (boosted − nominal), at least 10000 (25/25 within 0.3 credits; the 2 tier-0 boosts sit at the floors); both boosts of
/// an offer share one value (3/3). A material: 2 × tier + 4 units (15/15) of the highest grade whose value option 1 pays, credits option 1 − (10000
/// + units × <see cref="NativeMissionRewards.UnitValue"/>[grade]) (15/15; grades 1 and 2 seen), Manufactured 8, Encoded 7. A commodity: credits
/// option 1 − units × unit price, units up to what option 1 − 10000 pays (1 of 18 offers was limited, 24 units).
/// POLICY residual: the boost share is drawn in 0.49..0.94 (seen 0.50..0.93 over 23 unfloored boosts); the commodity unit price is the galactic
/// mean × 1.03..1.22 (16 of 18 seen in 1.026..1.223, two cheap goods at 1.44 and 3.57: the official price source is UNKNOWN); the unlimited units
/// are drawn in 33..62 (seen); the goods and materials are drawn by their seen counts (<see cref="RewardGoods"/>, the shared material table).</para>
/// <para>POLICY: #reward = 242000 + 268000 × combat rank + 0..7999 (fit over the 26 content-unique Hostage offers of corpus v4, residual within 51k;
/// the 29 base offers of 2026-11-07 sit within −27.5k..+48.8k); Hostage ×6 only; 24 h to complete (offers had at most 23.7 h left); the base template
/// name (the "_Agricultural" variant is not served; "_Elections" is served by the crisis keys with its own cargo, <see cref="ElectionCargo"/>); the 27/30
/// and 27/89 pairs are omitted. Test mode: one unit, the nearest other system, the short expiry; the reward and options stay.</para>
/// <para><b>"_Elections" cargo</b> (<see cref="GenerateRescue"/> with elections): EVIDENCE (official boards of 2026-11-07, 30 content-unique
/// Mission_Rescue_Elections offers): DiplomaticBag ×6 on 20, PoliticalPrisoner ×3 on 10, Hostage on none; option 1 = trunc(1.1·#reward + 10000) 30/30;
/// the same record order and texts as the base. #reward over the Hostage fit of the same tier: DiplomaticBag 0.89..0.96, PoliticalPrisoner 0.77..0.84
/// (POLICY: the medians 0.925 and 0.805 on the fit). The client spawns the canisters from the USSCargoMission item, which names the mission commodity
/// (as for the three Salvage goods); a canister of either good is INFERRED (no accepted official run of 80127).</para>
/// </summary>
internal class NativeRescueFamily:NativeSalvageFamily
{
    /// <summary>Own board pass after every earlier one (pass 8 is full at its bound): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=10;
    internal const string Hostage="Hostage";
    /// <summary>EVIDENCE: six hostages and six tonnes of cargo space on every Hostage offer.</summary>
    internal const int Hostages=6;
    /// <summary>EVIDENCE (30/30 official "_Elections" offers of 2026-11-07): the cargo, its units, the reward factor on <see cref="RescueReward"/> (POLICY
    /// median of the seen ratios) and the seen count.</summary>
    internal static readonly ((string Commodity,int Units,double Scale) Cargo,int Weight)[] ElectionCargo=[(("DiplomaticBag",6,0.925),20),(("PoliticalPrisoner",3,0.805),10)];
    /// <summary>POLICY: one day to complete.</summary>
    internal const long RescueOfferSeconds=86_400;
    /// <summary>EVIDENCE: the reputation requirement record of every official offer (meaning UNKNOWN, see SPACE-MISSIONS-REGISTRY.md).</summary>
    internal const string ReputationBand="fb";

    public override string Key=>"Rescue";
    public override string Template=>"Mission_Rescue";
    public override ulong TemplateId=>80127;
    public override uint Category=>53;
    public override string ShortName=>"Rescue";
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Salvage";
    /// <summary>The family draws its own material option (<see cref="RescueOptions"/>); the shared layout would replace an option with its own draw.</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>Client key of this template (mission_rescue_beaconscannedinbox_001); Mission_Rescue has no NavBeaconInbox.</summary>
    protected override string SignalInboxText(NativeMissionOffer offer)=>ObjectiveTemplate(offer)+"_BeaconScannedInbox_001";
    /// <summary>Client key of this template (mission_rescue_pirates_description, plural).</summary>
    protected override string PiratePanelDescription(NativeMissionOffer offer)=>ObjectiveTemplate(offer)+"_Pirates_description";
    /// <summary>INFERRED from 80124 (panel #21 "_BeaconScanned_description" of its found and search states): mission_rescue_beaconscanned_description.</summary>
    protected override string SearchPanelDescription(NativeMissionOffer offer)=>ObjectiveTemplate(offer)+"_BeaconScanned_description";
    /// <summary>The "got the goods" inbox of the recovered state (index 14 as 80124's; no params, as captured there).</summary>
    internal const ushort GotGoodsInbox=14;
    /// <summary>INFERRED from 80124 (InboxMessage#14 "GotGoods_Inbox_001" without params in its cargo-collected state 16).</summary>
    protected override (string Text,EdServerMissionParam[] Params) InboxContent(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Index==GotGoodsInbox?(ObjectiveTemplate(mission.Offer)+"_GotGoods_Inbox_001",[]):base.InboxContent(mission,spec);
    private IReadOnlyList<NativeMissionObjectiveSpec>? objectives;
    /// <summary>The Salvage graph with the "got the goods" inbox after the recovered state's voice notification (t0) and panel (t1), and the hidden
    /// signal state of the owner reveal rule (<see cref="Hidden"/>).</summary>
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives??=WithHiddenSignal(WithGotGoods(base.Objectives));
    private static NativeMissionObjectiveSpec[] WithGotGoods(IReadOnlyList<NativeMissionObjectiveSpec> salvage)
    {
        var at=salvage.Select((spec,i)=>(spec,i)).Last(row=>row.spec.State==Recovered).i+1;
        return [..salvage.Take(at),new(NativeMissionListener.Ship,GotGoodsInbox,2,Inbox,NativeMissionTransition.Progress,Recovered),..salvage.Skip(at)];
    }

    // ---------------------------------------------------------------- the reveal (OWNER RULE 2026-12-01)
    /// <summary>
    /// OWNER RULE (maintainer, 2026-12-01; POLICY, not official evidence): "50/50 — the honk may work; if it does not, the nav beacon scan is needed". The
    /// inferred Salvage chain revealed the target on arrival: the client's state-0 PlayerEventOverride report (it placed the signal) went straight to the
    /// "signal found" state with the "_BeaconScannedInbox_001" inbox and the body in the panel, without any scan. Now:
    /// <list type="bullet">
    /// <item>That report (state 0, t3) records the body and steps to <see cref="Hidden"/>, unless the reveal was already earned (then to Found, as before).</item>
    /// <item><see cref="Hidden"/> keeps the signal placed (PlayerEventOverride, as the found state does) and lists the target system's nav beacon
    /// (NavBeaconInterrogated, the CONFIRMED PlanetaryScan 80113 shape: Count(1) + the system) → Found. A beacon scan always reveals, whatever the
    /// outcome; a beacon scanned in state 0 is remembered (<see cref="NativeMission.RevealEarned"/>). Scooping the canisters anyway still counts
    /// (CheckPlayerCargo → Recovered, as in state 0).</item>
    /// <item>The outcome is drawn per mission, once and for good: <see cref="HonkReveals(NativeMissionOffer)"/> mixes the offer's stored hash with its own
    /// salt (never stored, never re-drawn: a relog, a restart or an older offer gives the same answer).</item>
    /// <item>The honk: the client calls no route for the FSS discovery scan; the server learns it only from the journal upload a few seconds later
    /// (FSSDiscoveryScan line, docs/HONK-REVEAL.md "Trigger"), an HTTP call that cannot answer a mission RPC. <see cref="JournalHonks"/> sets the
    /// flag on a honk-outcome mission whose target system was honked, and the hidden state of such a mission lists a poll Timeout to a ship
    /// listener in the target system (<see cref="PollSeconds"/> after the state was entered or last polled; the re-armed timer shape of the conflict
    /// massacre's arming Timeout, kind 1): the client fires it, and the reply steps to Found when the flag is set, else re-arms it. Any other report
    /// of the hidden state (the re-reported signal) also reveals once the flag is set. A beacon-outcome mission ignores the honk and has
    /// no poll.</item>
    /// <item>Missions held from an older build: one past state 0 is unchanged; one still in state 0 follows the new rule at its next report.</item>
    /// </list>
    /// </summary>
    internal const uint Hidden=30;
    /// <summary>The objective indexes of the reveal (free in the Salvage graph and below its highest index, so the failure chain keeps its indexes).</summary>
    internal const ushort BeaconIndex=22,PollIndex=16;
    /// <summary>POLICY: the poll period of a honk-outcome mission in <see cref="Hidden"/> (the journal upload follows a honk by a few seconds).</summary>
    internal const long PollSeconds=15;
    internal const string NavBeacon="NavBeaconInterrogated";
    /// <summary>The salt of the reveal outcome (its own, so no other draw of the offer hash predicts it).</summary>
    private const uint OutcomeSalt=0x5EC0_4E57;
    /// <summary>Whether the honk reveals this offer's target (else only the nav beacon does): 50/50 over the stored offer hash.</summary>
    internal static bool HonkReveals(NativeMissionOffer offer)
    {
        var x=offer.Hash^OutcomeSalt;
        x^=x>>16;x*=0x7FEB_352D;x^=x>>15;x*=0x846C_A68B;x^=x>>16;
        return (x&1)==0;
    }
    private static NativeMissionObjectiveSpec[] WithHiddenSignal(IReadOnlyList<NativeMissionObjectiveSpec> graph)
    {
        var ship=NativeMissionListener.Ship;var progress=NativeMissionTransition.Progress;
        // State 0: the arrival report steps to Hidden (Progressed reveals at once when earned); the beacon is remembered (t4, the state stays).
        var zero=graph.Where(spec=>spec.State==0).Select(spec=>spec.Class==PlayerEvent?spec with{Next=Hidden}:spec);
        return
        [
            ..zero,new(ship,BeaconIndex,4,NavBeacon,progress,0),
            new(ship,12,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Hidden),
            new(ship,21,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Hidden),
            new(ship,20,2,CheckCargo,progress,Hidden,Recovered),
            new(ship,19,3,PlayerEvent,progress,Hidden),
            new(ship,BeaconIndex,4,NavBeacon,progress,Hidden,Found),
            new(ship,PollIndex,5,EdServerMissionObjectiveCodec.Timeout,progress,Hidden,Hidden),
            ..graph.Where(spec=>spec.State!=0),
        ];
    }
    private static bool Poll(NativeMissionObjectiveSpec spec)=>spec.State==Hidden&&spec.Index==PollIndex;
    /// <summary>The poll is served (and accepted) only for a honk-outcome mission.</summary>
    public override bool Serves(NativeMission mission,NativeMissionObjectiveSpec spec)=>!Poll(spec)||HonkReveals(mission.Offer);
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now)=>Serves(mission,spec)&&base.Issued(mission,spec,now);
    /// <summary>The poll goes only to a ship listener in the target system (the honk can only happen there; the state-0 arrival trigger of the massacre
    /// is gated the same way), so a mission left hidden elsewhere sends no RPC85 every <see cref="PollSeconds"/>. An earned flag is kept: the poll on the
    /// next arrival there, the re-reported signal or the beacon then reveals.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        Issued(mission,spec,now)&&(!Poll(spec)||NativeAssassinateFamily.ListenerSystem(listener) is {} system
            &&(system&FactionIdentity.SystemMask)==(SignalSystem(mission.Offer).System&FactionIdentity.SystemMask));
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        var from=mission.State;
        if(spec.Class==NavBeacon)mission.RevealEarned=true;
        if(spec.Class==PlayerEvent&&from==Hidden)SignalBody(mission,context);
        base.Progressed(mission,spec,now,listener,context);
        if(mission.State!=Hidden)return;
        if(mission.RevealEarned){mission.State=Found;return;}
        // Entering the hidden state or a poll without the reveal: the poll is re-armed from now.
        if(from!=Hidden||Poll(spec))mission.TimerBase=now;
    }
    /// <summary>The reveal objectives: the target system's nav beacon (the PlanetaryScan shape) and the poll Timeout; the rest is the Salvage layout.</summary>
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)=>
        spec.Class==NavBeacon?new EdServerMissionBitWriter().Count(1).U64(SignalSystem(mission.Offer).System).ToBitField()
        :Poll(spec)?EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,mission.TimerBase+PollSeconds),1)
        :base.Objective(mission,spec,listener);
    /// <summary>
    /// The honk of an uploaded journal (called by the PUT journal route for a new receipt outside an operation; docs/HONK-REVEAL.md "Trigger"): every
    /// FSSDiscoveryScan line names a honked system; an active rescue of this chain, still before the reveal (state 0 or <see cref="Hidden"/>), whose drawn
    /// outcome lets the honk reveal it (<see cref="HonkReveals(NativeMissionOffer)"/>) and whose target is that system, earns the reveal (the client
    /// learns it at the poll or its next report). Unparseable lines are skipped; never throws for content. Returns the missions that earned it now.
    /// </summary>
    internal static int JournalHonks(AccountState account,ReadOnlySpan<byte> journal)
    {
        if(journal.Length==0||account.NativeMissions is not {Active.Count:>0} ledger)return 0;
        var systems=new HashSet<ulong>();
        foreach(var line in System.Text.Encoding.UTF8.GetString(journal).Split('\n'))
        {
            if(line.Length is 0 or >65536||!line.Contains("\"FSSDiscoveryScan\"",StringComparison.Ordinal))continue;
            try
            {
                using var parsed=System.Text.Json.JsonDocument.Parse(line,new System.Text.Json.JsonDocumentOptions{MaxDepth=8});
                var e=parsed.RootElement;
                if(e.ValueKind==System.Text.Json.JsonValueKind.Object&&e.TryGetProperty("event",out var name)&&name.ValueEquals("FSSDiscoveryScan")
                    &&e.TryGetProperty("SystemAddress",out var a)&&a.TryGetUInt64(out var system)&&system is not 0 and <=FactionIdentity.SystemMask)systems.Add(system);
            }
            catch(Exception error)when(error is System.Text.Json.JsonException or InvalidOperationException or FormatException){}
        }
        if(systems.Count==0)return 0;
        var earned=0;
        foreach(var mission in ledger.Active)
        {
            if(mission.RevealEarned||mission.State is not (0 or Hidden)||NativeMissionFamilies.Find(mission.Offer.Family) is not NativeRescueFamily family
                ||!HonkReveals(mission.Offer)||!systems.Contains(family.SignalSystem(mission.Offer).System))continue;
            mission.RevealEarned=true;earned++;
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","rescue.honk-reveal","The discovery scan in the rescue's target system earned the reveal of its signal.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                    ["state"]=mission.State.ToString(CultureInfo.InvariantCulture)});
        }
        return earned;
    }

    // ---------------------------------------------------------------- offers
    /// <summary>Whether this board shows a rescue at all (default: with the live economy, only where a crisis state calls for aid).</summary>
    protected virtual bool Offered(NativeMissionContext context)=>context.Live is not {Aid:false};
    /// <summary>The factor on #reward (default 1, the fit unchanged).</summary>
    protected virtual double RewardScale=>1;
    /// <summary>POLICY fit (see the class summary).</summary>
    internal static double RescueReward(int rank,uint draw)=>242_000+268_000*Math.Clamp(rank,0,8)+draw%8_000;
    /// <summary>
    /// The Salvage target rule (a nearby other system; the associated faction an Anarchy faction there, else another non-giver faction there; none:
    /// no offer), with the rescue cargo, rank and reward. Seeds: the captor (1..3M, the official range 28829..2981799) and the signal.
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>GenerateRescue(context,giver,elections:false);
    /// <summary>The rescue offer; <paramref name="elections"/>: the "_Elections" cargo and reward factor (<see cref="ElectionCargo"/>; one extra draw after
    /// the tier draw, so the base offer's draws are unchanged).</summary>
    protected IEnumerable<NativeMissionOffer> GenerateRescue(NativeMissionContext context,StarsystemFaction giver,bool elections)
    {
        // Live economy (liveBoard): rescue only where a crisis state calls for aid (nothing drawn otherwise).
        if(!Offered(context))yield break;
        var targets=context.Destinations.Where(value=>TargetSystem(context,value.System)&&!FactionIdentity.IsSuperpower(value.Faction.Id)
            &&value.Faction.Name.Length is >0 and <=128).GroupBy(value=>value.System).Select(group=>group.ToArray()).ToArray();
        if(targets.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var system=targets[Draw((uint)targets.Length)];
        var target=system[Draw((uint)system.Length)];var alt=system.Length>1?system.First(value=>value.Market!=target.Market):target;
        bool Usable(StarsystemFaction faction)=>faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(faction.Id)&&faction.Name.Length is >0 and <=128;
        var present=context.SystemFactions?.Invoke(target.System)??[];
        var captors=present.Where(value=>Government(value.Government)=="Anarchy"&&Usable(value.Faction)).Select(value=>value.Faction).FirstOrDefault()
            ??system.Select(value=>value.Faction).FirstOrDefault(Usable)??present.Select(value=>value.Faction).FirstOrDefault(Usable);
        if(captors is null)yield break;
        // INFERRED tier (NativeMissionDifficulty) from the reward jitter draw (official 80127 base offers: tiers 0..7).
        var draw=BitConverter.ToUInt32(context.Random(4));
        var rank=NativeMissionDifficulty.CombatTier(draw/8_000);
        var cargo=elections?NativeMegashipFamily.Weighted(ElectionCargo,Draw((uint)ElectionCargo.Sum(row=>row.Weight))):(Commodity:Hostage,Units:Hostages,Scale:1.0);
        var reward=Math.Round(RescueReward(rank,draw%8_000)*cargo.Scale*RewardScale);
        yield return new()
        {
            Family=Key,Expiry=context.Now+RescueOfferSeconds,BaseReward=reward,Options=RescueOptions(reward,rank,Draw),
            CargoCommodity=cargo.Commodity,CargoQuantity=cargo.Units,CombatRank=rank,
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            DestinationFaction=captors.Id,DestinationFactionName=captors.Name,DestinationSuperpower=captors.Superpower,
            AlternateDestinationKind=alt.Kind,AltMarket=alt.Market,AltMarketName=alt.MarketName,AltSystem=alt.System,AltSystemName=alt.SystemName,
            PilotSeeds=[1+Draw(3_000_000),1+Draw(3_000_000_000)],
        };
    }
    // ---------------------------------------------------------------- options (see the class summary)
    private const int CommodityKind=0,MaterialKind=1,ReputationKind=2,InfluenceKind=3;
    /// <summary>EVIDENCE (29/29 base offers): the kinds of options 2 and 3 as ordered pairs, with their counts.</summary>
    internal static readonly ((int Second,int Third) Kinds,int Weight)[] OptionPairs=
    [
        ((CommodityKind,MaterialKind),6),((CommodityKind,InfluenceKind),5),((ReputationKind,MaterialKind),4),((CommodityKind,ReputationKind),4),
        ((InfluenceKind,ReputationKind),3),((MaterialKind,ReputationKind),2),((InfluenceKind,CommodityKind),2),((InfluenceKind,MaterialKind),1),
        ((MaterialKind,InfluenceKind),1),((MaterialKind,CommodityKind),1),
    ];
    /// <summary>EVIDENCE: the goods of the 18 commodity options with their counts.</summary>
    internal static readonly (string Name,int Weight)[] RewardGoods=
    [
        ("NeofabricInsulation",3),("InsulatingMembrane",2),("BioReducingLichen",1),("CoolingHoses",1),("NonLethalWeapons",1),("MicroControllers",1),
        ("Drones",1),("HNShockMount",1),("ModularTerminals",1),("AdvancedMedicines",1),("AgronomicTreatment",1),("TerrainEnrichmentSystems",1),
        ("SyntheticMeat",1),("AgriculturalMedicines",1),("MilitaryGradeFabrics",1),
    ];
    /// <summary>EVIDENCE: the kinds of the 15 material options (Manufactured 8, Encoded 7).</summary>
    internal static readonly (string Kind,int Weight)[] MaterialKinds=[("Manufactured",8),("Encoded",7)];
    /// <summary>EVIDENCE floors (a tier-0 boost: 6.01 and 10000 credits) and the material credits offset (15/15).</summary>
    internal const double MinimumBoosted=6.01,MinimumCredits=10_000,MaterialOffset=10_000;
    /// <summary>POLICY ranges around the seen values (see the class summary): boost share in hundredths, unit price factor in hundredths, units.</summary>
    internal const int ShareLow=49,ShareHigh=94,PriceLow=103,PriceHigh=122,UnitsLow=33,UnitsHigh=62;
    /// <summary>EVIDENCE: the option-1 reputation and influence of combat tier n (29/29).</summary>
    internal static double Nominal(int tier)=>Math.Round(0.66*(Math.Clamp(tier,0,8)+1),6);
    /// <summary>EVIDENCE (15/15): the material units of combat tier n.</summary>
    internal static int MaterialUnits(int tier)=>2*Math.Clamp(tier,0,8)+4;
    /// <summary>The three options of an offer (see the class summary). A commodity or material that option 1 cannot pay becomes the boost the offer
    /// does not have yet (POLICY).</summary>
    internal static List<NativeMissionOption> RescueOptions(double reward,int tier,Func<uint,uint> draw)
    {
        var first=Math.Truncate(1.1*reward+10_000);var nominal=Nominal(tier);
        var pair=NativeMegashipFamily.Weighted(OptionPairs,draw((uint)OptionPairs.Sum(row=>row.Weight)));
        var share=(ShareLow+draw(ShareHigh-ShareLow+1))/100.0;
        var boosted=Math.Round(Math.Max(MinimumBoosted,nominal+share*first/100_000),6);
        var boostCredits=Math.Max(MinimumCredits,Math.Round(first-100_000*(boosted-nominal),6));
        var options=new List<NativeMissionOption>{new(){Credits=first,Reputation=nominal,Influence=nominal,Boost=0}};
        foreach(var kind in new[]{pair.Second,pair.Third})
        {
            var option=kind switch{CommodityKind=>CommodityOption(first,nominal,draw),MaterialKind=>MaterialOption(first,tier,nominal,draw),_=>null};
            var boost=kind==InfluenceKind||option is null&&options.Any(value=>value.Boost==1);
            options.Add(option??(boost?new(){Credits=boostCredits,Reputation=nominal,Influence=boosted,Boost=2}:new(){Credits=boostCredits,Reputation=boosted,Influence=nominal,Boost=1}));
        }
        return options;
    }
    private static NativeMissionOption? CommodityOption(double first,double nominal,Func<uint,uint> draw)
    {
        var name=NativeMegashipFamily.Weighted(RewardGoods,draw((uint)RewardGoods.Sum(row=>row.Weight)));
        var price=NativeMissionCommodities.Mean(name)*(PriceLow+draw(PriceHigh-PriceLow+1))/100.0;
        var cap=UnitsLow+(int)draw(UnitsHigh-UnitsLow+1);
        if(price<=0)return null;
        var units=(int)Math.Min(cap,Math.Floor((first-MinimumCredits)/price));
        return units<1?null:new(){Credits=Math.Truncate(first-units*price),Reputation=nominal,Influence=nominal,Boost=3,Commodity=name,CommodityQuantity=units};
    }
    private static NativeMissionOption? MaterialOption(double first,int tier,double nominal,Func<uint,uint> draw)
    {
        var units=MaterialUnits(tier);var grade=0;
        for(var g=NativeMissionRewards.UnitValue.Length-1;g>=1;g--)if(MaterialOffset+units*NativeMissionRewards.UnitValue[g]<=first){grade=g;break;}
        if(grade==0)return null;
        var kind=NativeMegashipFamily.Weighted(MaterialKinds,draw((uint)MaterialKinds.Sum(row=>row.Weight)));
        var rows=NativeMissionRewards.Materials.Where(row=>row.Tier==grade&&row.Kind==kind).Select(row=>(row.Name,row.Count)).ToArray();
        if(rows.Length==0)return null;
        var name=NativeMegashipFamily.Weighted(rows,draw((uint)rows.Sum(row=>row.Count)));
        return new(){Credits=Math.Round(first-(MaterialOffset+units*NativeMissionRewards.UnitValue[grade]),6),Reputation=nominal,Influence=nominal,
            Boost=NativeMissionRewards.MaterialBoost,Microresource=name,MicroresourceQuantity=units};
    }
    /// <summary>Test mode: one unit of the mission cargo (one free cargo unit), the expiry; the reward and options stay (the official reward does not follow the count).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        offer.CargoQuantity=NativeMissionTestMode.SalvageUnits;
        return true;
    }
    private static uint Captor(NativeMissionOffer offer)=>offer.PilotSeeds.Count>0?offer.PilotSeeds[0]:throw new InvalidDataException("Rescue offer without its captor seed.");
    private static bool OptionRecord(EdServerMissionParam value)=>value.Type is 3 or 34 or 35 or 36 or 42 or 43 or 48 or 49;
    /// <summary>EVIDENCE: the official order (see the class summary); the cargo, route and option records are the Salvage ones.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var all=base.OfferParams(offer);
        EdServerMissionParam Text(byte type,string value)=>new("",value,type,0);
        return
        [
            ..all.Where(value=>value.Type is 29 or 8 or 74),
            new("$MissionUtil_Contract_Assassination_Target;",Captor(offer).ToString(CultureInfo.InvariantCulture),20,1),
            new("$MISSIONUTIL_CONTRACT_ASSOCIATE;",offer.DestinationFactionName,1,1),
            ..all.Where(value=>value.Type is 39 or 22 or 5),
            NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),NativeMassacreVariantFamily.Reputation(ReputationBand),
            Text(41,"Mission_HostileShips_Warning"),Text(40,"Mission_Piracy_Tip"),Text(40,"Mission_FSDInterdictor_Tip"),Text(40,"Mission_DiscoveryScanner_Tip"),
            ..all.Where(OptionRecord),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (53/53, in order; startStationSystemName twice, the second with a lower-case "n", as captured).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
        +$":#pilotName1=pilotNameSeed+{Captor(offer).ToString(CultureInfo.InvariantCulture)}+SeedEnd:#reward={F6(offer.BaseReward)}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#startStationSystemname={offer.GiverSystemName}"+Contact(offer);
}
