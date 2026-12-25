using System.Globalization;
using DangerouslyOffline.Client;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>Read-only world facts the mission business needs (pack systems, faction tables, live docking authority).</summary>
internal interface INativeMissionWorld
{
    SystemEconomy? System(ulong systemAddress);
    IReadOnlyList<StarsystemFaction>? Factions(ulong systemAddress);
    /// <summary>Markets with live server-issued docking authority in that system.</summary>
    IReadOnlyCollection<ulong> DockingMarkets(ulong systemAddress);
    /// <summary>False when the client cannot render the market with the data this host serves (a surface port or settlement without a
    /// known body-site placement); such markets are never offered as mission destinations.</summary>
    bool Renderable(ulong systemAddress,EconomyMarket market)=>true;
    /// <summary>A market as the uncut sources list it (Economy.SurfaceCut: the raw pack market, else the galaxy store's station or sidecar site); null when
    /// unknown. The mission rule asks it for a market the served system no longer lists.</summary>
    EconomyMarket? UncutMarket(ulong systemAddress,ulong marketId)=>null;
    /// <summary>The bodysiteId the served starsystem document gives this surface market (a placed planetary port, settlement or installation),
    /// else null.</summary>
    ulong? PlacedBodySite(ulong systemAddress,EconomyMarket market)=>null;
    /// <summary>False for a market that has no mission board and cannot take a hand-in (an engineer workshop); such markets are never
    /// offered as mission destinations.</summary>
    bool MissionStation(ulong marketId)=>true;
    /// <summary>True for a market of the commander's own colony (owner rule 2026-11-17): in one of his colony systems, his finished colony settlement or a
    /// market of the colony's faction (NativeMissionDestination.OwnColony). Default: none.</summary>
    bool OwnColony(ulong systemAddress,ulong marketId,string faction)=>false;
    /// <summary>The body-site placement (body index, body name) of a placed surface market, else null (on-foot settlement families name the body).</summary>
    BodySite? SurfaceSite(ulong systemAddress,EconomyMarket market)=>null;
    /// <summary>A placed on-foot settlement as the served starsystem document lists it (its bgs_state and scenarioCSMState, <see cref="SettlementStates"/>),
    /// else null (no document, not a placed settlement): the abandoned / offline jobs target only settlements served offline.</summary>
    ServedSettlement? ServedSettlement(ulong systemAddress,ulong marketId)=>null;
    /// <summary>The gameplay level (client level id) the served starsystem document of <paramref name="systemAddress"/> gives the market
    /// <paramref name="market"/> (NativeStarsystemCatalog.SettlementLevel), else null (the default: no document source). Read only for the skimmer
    /// massacre's settlement destinations (<see cref="NativeMassacreSkimmerFamily.WithLevels"/>), within the board budget.</summary>
    string? ServedSettlementLevel(ulong systemAddress,ulong market)=>null;
    /// <summary>The nearest populated pack systems within <paramref name="radiusLy"/> of <paramref name="coords"/> (the pack coordinates of
    /// <paramref name="systemAddress"/>, which is never listed), nearest first, at most <paramref name="maximum"/> (NativeMissionNeighbours). Empty
    /// without a neighbour source (synthetic and replay worlds, or while the live index builds): the destinations are then exactly those
    /// of the faction-home and stored-ship systems.</summary>
    IReadOnlyList<NativeMissionNeighbour> Neighbours(ulong systemAddress,(double X,double Y,double Z) coords,double radiusLy,int maximum)=>[];
    /// <summary>The pack coordinates the neighbour source holds for a populated system (NativeMissionNeighbourIndex.Coordinates), else null (no
    /// neighbour source, index still building, or an address it does not list). Used to skip reading a far candidate system from the pack
    /// (<see cref="NativeMissionServices.Destinations"/>), and as the preferred coordinate source for sightseeing stops.</summary>
    (double X,double Y,double Z)? Coordinates(ulong systemAddress)=>null;
    /// <summary>Background-simulation sink (BGS.md): a turn-in (<paramref name="influence"/> = the option's signed influence) or a failure
    /// (<paramref name="failed"/>) changes <paramref name="faction"/>'s influence in <paramref name="systemAddress"/> at the next tick.</summary>
    void Influence(ulong systemAddress,ulong faction,double influence,bool combat,bool failed){}
    /// <summary>News hooks (EDO_NEWS_HOOKS, NativeNewsHooks): a world event of this mission call (a notable completion; a contract breach built by
    /// <see cref="NativeNewsHooks.Breach"/>), published in the call's transaction. Default: dropped (the switch is off).</summary>
    void News(WorldEvent? item){}
    /// <summary>True when the live impact layer is on (online.economy.liveImpact): offers name the official state effect and turn-ins move levels and relieve crises.</summary>
    bool LiveImpact=>false;
    /// <summary>Level change of a completed mission (signed influence levels on the economy and security sliders), applied at the next tick.</summary>
    void Impact(ulong systemAddress,ulong faction,double economyLevels,double securityLevels){}
    /// <summary>A completed mission handed goods to a faction: a crisis those goods answer is shortened (<see cref="NativeBgsServices.Relieve"/>).</summary>
    void Relief(ulong systemAddress,ulong faction,string commodity,int units){}
    /// <summary>The Powerplay control of a system (OfflineGameData.PowerplayControl) for activity merits (NativePowerplayMerits); null: no data.</summary>
    NativePowerplayAssignments.Control? PowerplayControl(ulong systemAddress)=>null;
    /// <summary>Whether the served powers/list names this power (NativePowerplayDigestServices.Serves); false: no pledge counts.</summary>
    bool ServesPower(uint powerId)=>false;
    /// <summary>Every tourist beacon this host serves in its starsystem documents (the sightseeing stops, NativeSightseeingFamily); empty without
    /// beacon data (synthetic and replay worlds unless they list some).</summary>
    IReadOnlyList<NativeTouristBeacon> TouristBeacons()=>[];
    /// <summary>The tourist beacon <paramref name="site"/> exactly as the served starsystem document of <paramref name="system"/> lists it (its
    /// client-frame body and served name), or null when the document withholds it. Default: the <see cref="TouristBeacons"/> entry (worlds without a
    /// document builder).</summary>
    NativeTouristBeacon? ServedTouristBeacon(ulong system,ulong site)=>TouristBeacons().FirstOrDefault(value=>value.System==system&&value.Site==site);
    /// <summary>The ru/en titles of the captured tourist beacon <paramref name="site"/> of <paramref name="system"/> whose captured name is
    /// <paramref name="source"/> (the optional poi-labels.json sidecar, NativePoiLabels); null without a matching label (the default).
    /// Read by <see cref="NativeMissionDisplay"/>.</summary>
    (string Ru,string En)? TouristTitle(ulong system,ulong site,string source)=>null;
    /// <summary>Every megaship of this host's space-sites data (the megaship families' target candidates, NativeMegashipFamily); empty without site data.</summary>
    IReadOnlyList<NativeMegaship> Megaships()=>[];
    /// <summary>The megaship <paramref name="site"/> exactly as the served starsystem document of <paramref name="system"/> lists it (its client-frame
    /// arrival body), else the one served megaship named <paramref name="name"/> (the same ship under another capture's bodysiteId; its served
    /// Site), or null when the document withholds it. Default: the <see cref="Megaships"/> entry (worlds without a document builder).</summary>
    NativeMegaship? ServedMegaship(ulong system,ulong site,string? name=null)=>Megaships().FirstOrDefault(value=>value.System==system&&value.Site==site);
    /// <summary>The owner's Thargoid-war list (EDO_TW_WAR, <see cref="NativeThargoidWar"/>; board-side only); none by default.</summary>
    NativeThargoidWar ThargoidWar()=>NativeThargoidWar.None;
    /// <summary>The wounded-wording switch of WND-01 (EDO_MISSION_WOUNDED_WORDING); board-side only.</summary>
    NativeWoundedWording WoundedWording=>NativeCrisisMissions.ConfiguredWording;
    /// <summary>The active war/civil war pairs of <paramref name="systemAddress"/> as its served starsystem document lists them (conflictDetails, the pairs
    /// its conflict zones are served for; NativeStarsystemCatalog.Wars): type "war" or "civilwar" and the two faction ids. Empty by default (no document,
    /// no conflict). Read only when the war massacre (NativeMassacreConflictFamily) is enabled.</summary>
    IReadOnlyList<(string Type,ulong First,ulong Second)> Wars(ulong systemAddress)=>[];
    /// <summary>The live economy mission hooks (docs/ECONOMY-LIVE.md section 5, server.json online.economy.liveBoard); null (the default): every board
    /// is built exactly as before.</summary>
    NativeLiveBoardOptions? LiveBoard=>null;
    /// <summary>The passenger route network (PASSENGER-ROUTES.md, server.json online.economy.passengerRoutes); null (the default): every board is built exactly as before.</summary>
    NativePassengerRouteOptions? PassengerRoutes=>null;
    /// <summary>The far systems of the long-distance expedition 80093 (server.json online.economy.passengerLongRange; PASSENGER-ROUTES.md section 6); null (the default): off, no draw.</summary>
    NativeLongRangeOptions? LongRange=>null;
    /// <summary>The event director's missions (server.json online.director.missions); null (the default): off, every board is built exactly as before.</summary>
    NativeDirectorMissions? DirectorMissions=>null;
    /// <summary>Commander interventions (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md 4.3); null (the default): off, every board is built exactly as before.</summary>
    NativeInterventionMissions? Interventions=>null;
    /// <summary>The war adaptation's tunables (docs/TW-WAR-BOARDS-SPEC.md 16.7): the owner's EDO_WAR_CARGO_REDIRECT by default.</summary>
    NativeWarAdaptPolicy WarAdapt=>NativeWarAdaptPolicy.FromEnvironment();
    /// <summary>A Thargoid-war mission (a TW* family) was turned in (the war escalation's effort, docs/TW-WAR-BOARDS-SPEC.md section 15.3; the host stages it and
    /// counts it once the call committed). Nothing by default.</summary>
    void TwTurnedIn(NativeMissionOffer offer){}
    /// <summary>The mission context index (docs/MISSION-LOGIC-SPEC.md section 6, slice 0: read-only, no family reads it yet); null (the default): absent,
    /// still building or switched off, and every board is built exactly as before.</summary>
    IMissionContextIndex? ContextIndex=>null;
    /// <summary>The mission board logic (docs/MISSION-LOGIC-SPEC.md 13.4, server.json online.missions.logic); Off (the default): every board is built exactly
    /// as before.</summary>
    NativeMissionLogic MissionLogic=>NativeMissionLogic.Off;
    /// <summary>The far-star and time-limit premiums on the finished offer (server.json online.missions.premiums, <see cref="NativeMissionPremiums"/>); false (the
    /// default): every board is built exactly as before.</summary>
    bool MissionPremiums=>false;
    /// <summary>The systems <paramref name="account"/> cannot jump to for want of a permit (docs/PERMITS.md); null: none. A mission there could be accepted but never
    /// completed, so no board names one (the giver's own system is never tested). Resolving it can parse the served catalogue: ask once per request and pass it on.</summary>
    Func<ulong,bool>? PermitLock(AccountState account)=>null;
    bool VanillaLike=>false;
    /// <summary>The base chance in percent that a ship scan misses a mission's cargo (server.json online.missions.smuggleEvasion, NativeSmuggleEvasion);
    /// 0 (the default of a world without the setting): every scan fails the mission.</summary>
    int SmuggleEvasion=>0;
    /// <summary>Defended planetary scans (server.json online.missions.scanDefenders, docs/missions/SCAN-DEFENDERS.md); false (the default): every board as before.</summary>
    bool ScanDefenders=>false;
    /// <summary>The most in-system offers per board surface in percent (server.json online.missions.inSystemShare, rule D12 of NativeMissionDiversity); read only by
    /// the diversity shaper (<see cref="MissionLogic"/> Diversity). Default 30.</summary>
    int InSystemShare=>NativeMissionDiversity.DefaultInSystemShare;
    /// <summary>A new time budget for the world reads of one board build (<see cref="NativeBoardBudget"/>); tests inject one whose clock slow reads advance.</summary>
    NativeBoardBudget BoardBudget()=>new(NativeBoardBudget.DefaultLimit);
    /// <summary>Whether reading the served starsystem document of <paramref name="systemAddress"/> (Factions, Renderable, ServedTouristBeacon, ...) may parse
    /// a pack shard (the board budget checks only such reads). Memory only, never waits. Default (unknown): true.</summary>
    bool DocumentCold(ulong systemAddress)=>true;
    /// <summary>A sightseeing stop needs the built document, even when its economy shard is already in memory.</summary>
    bool TouristDocumentCold(ulong systemAddress)=>DocumentCold(systemAddress);
    /// <summary>Whether <see cref="System"/> of <paramref name="systemAddress"/> may parse a pack shard. Memory only, never waits. Default (unknown): true.</summary>
    bool SystemCold(ulong systemAddress)=>true;
}

/// <summary>A served tourist beacon: its system, bodysiteId, served name and the body its arrival pose names.</summary>
internal sealed record NativeTouristBeacon(ulong System,string SystemName,ulong Site,string Name,ulong Body)
{
    internal (double X,double Y,double Z)? SurveyCoords{get;init;}
}
/// <summary>A megaship (unowned settlement with bodysiteprototype MegaShipBodySite): its system, bodysiteId, name, the body its arrival pose names, its
/// prefab tags (e.g. "Comms_Array", "Defence_Turrets_5_10") and, for a target candidate, its distance from the giver's system.</summary>
internal sealed record NativeMegaship(ulong System,string SystemName,ulong Site,string Name,ulong Body,IReadOnlyList<string> Tags,double DistanceLy=0);

/// <summary>One ServerMissionBridge call from the missions session: payload with the method byte, in its stream alignment.</summary>
internal sealed record NativeMissionCall(byte Method,int PayloadBits,byte[] Payload,bool Aligned);

/// <summary>
/// The mission business (ServerMissionBridge 80..87 plus the RPC89/90 objective record map) over AccountState. Pure: callers run it
/// inside one StateStore transaction, so mission state, credits and reputation commit together and a throw writes nothing.
/// Families come only from the allowlist <see cref="NativeMissionFamilies"/>, offered only when the replay gate marks them green. Shapes, proofs and policies:
/// testing_tools/living-world/backend/MISSIONS.md.
/// </summary>
internal static partial class NativeMissionServices
{
    internal const byte NamedRecordMethod=EdServerMissionRecordMapCodec.RequestMethod,VariablesMethod=EdServerPersistentRecordMapMessageCodec.RequestMethod;
    /// <summary>POLICY bounds: offers kept on one board, accepted missions (the RPC90 ship map must stay within one call).</summary>
    // POLICY (owner): allow twenty active missions; shared by admission and persisted ledger validation.
    internal const int MaximumOffers=28,MaximumActive=20,MaximumGivers=4;
    /// <summary>Prefix of the family key in the diversity refill's stream seed (<see cref="NativeTwBoards.BackfillSeed"/>): its draws never coincide with
    /// the war backfill's.</summary>
    internal const string DiversitySalt="diversity:";
    /// <summary>The salt of the D12 swap's own refill streams (NativeMissionDiversity, online.missions.inSystemShare).</summary>
    internal const string InSystemSalt="insystem:";
    /// <summary>The salt of the D13 concourse mix's own refill streams (NativeMissionDiversity, docs/v2/MISSION-FAMILY-REVIEW-1220.md).</summary>
    internal const string GroundMixSalt="groundmix:";
    /// <summary>The salt of the D14 mining hotspot step's own streams (NativeMiningHotspots, docs/v2/MINING-MISSION-HOTSPOTS-1220.md).</summary>
    internal const string HotspotSalt="hotspot:";
    /// <summary>A family that reads the board system's war pairs (<see cref="NativeMassacreConflictFamily.Conflicts"/>): the war massacre, and the legal
    /// on-foot kills that may target the giver's war opponent (OWNER POLICY 2026-12-20, <see cref="NativeOnFootSettlementFamily.TargetsWarOpponent"/>).</summary>
    internal static bool ReadsConflicts(NativeMissionFamily family)=>family is NativeMassacreConflictFamily or NativeOnFootSettlementFamily{TargetsWarOpponent:true};
    /// <summary>POLICY: passenger lounge offers kept on one board, besides the mission-board offers.</summary>
    internal const int MaximumPassengerOffers=8;
    /// <summary>POLICY: offers of the mission-board families added after the first five (generation pass 2), besides the others.</summary>
    internal const int MaximumAddedOffers=8;
    /// <summary>POLICY: offers of the ground/hybrid families (generation pass 3: planetary scan), besides the others.</summary>
    internal const int MaximumGroundOffers=8;
    /// <summary>POLICY: offers of the on-foot (concourse terminal) families, generation pass 4, besides the others.</summary>
    internal const int MaximumOnFootOffers=8;
    /// <summary>POLICY: offers of the on-foot settlement families (generation pass 7: assassination, defence, collect, heist, hack, sabotage, salvage,
    /// abandoned-settlement salvage), besides the others, so the on-foot massacre's pass-4 draws and bound are unchanged; one per family for the first giver
    /// when every family is opted in.</summary>
    internal const int MaximumSettlementOffers=9;
    /// <summary>RPC80 u8_10 of the Odyssey concourse terminal (EVIDENCE: 2026-10-31, 5 of 5 terminal queries; the ship board sends 0).</summary>
    internal const byte OnFootBoardKind=8;
    /// <summary>POLICY: offers of the INFERRED families (NativeMissionFamily.InferredFrom), mission board (pass 5), lounge (pass 6), analogy (pass 8), rescue (pass 10),
    /// skimmer massacre (pass 11), sightseeing (pass 12), megaship (pass 13), Thargoid-war supply (pass 14), evacuation (pass 15), planetary rescue
    /// (pass 16), Thargoid-war rescue/delivery (pass 17), war massacre (pass 18), the ship-board name variants (pass 19), the long-distance expedition (pass 20) and the Thargoid-war massacre
    /// (pass 21) each, besides the others (the ledger's board bound counts them: SharedBoundPasses).</summary>
    internal const int MaximumInferredOffers=8;
    /// <summary>How many board passes share <see cref="MaximumInferredOffers"/> (the ledger's board cap counts them; a test counts the handlers' passes, so a new pass on that bound fails until this grows).</summary>
    internal const int SharedBoundPasses=20;
    /// <summary>POLICY: offers of the INFERRED on-foot analogy families (generation pass 9, NativeOnFootAnalogyFamilies.cs), besides the others: one per family
    /// when every one is opted in (test mode), so the captured on-foot passes 4 and 7 keep their draws and bounds.</summary>
    internal const int MaximumOnFootAnalogyOffers=22;
    /// <summary>POLICY: reserved offers a ledger holds (the two-step illegal evacuation).</summary>
    internal const int MaximumReservations=4;
    /// <summary>POLICY: rounds over the givers the mission catalogue (<see cref="NativeMissionCatalogue"/>) tries per family before it counts the family as missing.</summary>
    internal const int CatalogueRounds=3;
    /// <summary>The generated offers one board may hold (the sum of every pass bound, the broker's and the event director's; the ledger's board cap adds
    /// <see cref="MaximumReservations"/>). The mission catalogue (<see cref="NativeMissionCatalogue"/>) fills up to it. The mining hotspot step (D14) adds up to
    /// <see cref="NativeMiningHotspots.MaximumBoardOffers"/> after the shaping.</summary>
    internal const int MaximumBoardOffers=MaximumOffers+MaximumPassengerOffers+MaximumAddedOffers+MaximumGroundOffers+MaximumOnFootOffers+MaximumSettlementOffers
        +SharedBoundPasses*MaximumInferredOffers+2*MaximumCrisisShipOffers+MaximumBrokerOffers+MaximumEventOffers+MaximumOnFootAnalogyOffers+NativeMiningHotspots.MaximumBoardOffers;
    /// <summary>Private bound of a war redirect's bonus (docs/TW-WAR-BOARDS-SPEC.md 16.3).</summary>
    internal const long MaximumRedirectBonus=100_000_000;
    /// <summary>POLICY: offers of the first-batch ship-board pass (one family each when all are opted in, test mode); the lounge pass shares the inferred bound.</summary>
    internal const int MaximumCrisisShipOffers=12;
    /// <summary>POLICY: offers of the shadow broker's pass (<see cref="NativeShadowBrokerFamily"/>): two material contracts and one identity contract per board.</summary>
    internal const int MaximumBrokerOffers=3;
    /// <summary>POLICY (owner decision 5, docs/EVENT-DIRECTOR-SPEC.md 4.4): the event director's offers on one board (generation pass 32, <see cref="NativeDirectorPass"/>).</summary>
    internal const int MaximumEventOffers=4;
    /// <summary>POLICY destination systems: at most this many (the current one included), each within this distance by pack coordinates.</summary>
    internal const int MaximumDestinationSystems=8;
    internal const double DestinationLy=50;
    /// <summary>Margin over <see cref="DestinationLy"/> for the neighbour-index distance pre-check of a faction-home or stored-ship candidate: the
    /// index keeps single-precision pack coordinates (EVIDENCE 2026-11-05, 2026-10-29 pack: index and shard coordinates of the five Leesti
    /// candidates agree to 0.000 ly), so a candidate the index puts farther than this can never pass the exact pack-coordinate check.</summary>
    internal const double CandidateMarginLy=1;
    /// <summary>POLICY neighbour search (<see cref="INativeMissionWorld.Neighbours"/>): nearest systems asked for, and at most this many of them
    /// read from the pack per search (each read may load a pack shard, 13..36 MB of gzip in the populated bubble).</summary>
    internal const int MaximumNeighbours=64,MaximumNeighbourProbes=12;
    /// <summary>POLICY: pack shards the normal-mode neighbour top-up may read besides those of the systems already chosen (EVIDENCE, 2026-11-03
    /// probe on the 2026-10-29 pack: one populated-bubble shard, 30 MB of gzip, kept about 1.5 GB of heap per EconomyPack instance and took about
    /// 4 s, inside the store transaction). 0: the top-up loads no economy-pack shard in either pack instance (the market view's, read here, and the
    /// starsystem catalog's, read by the faction table's document); a probe still builds that document, which may read the small galaxy body and
    /// station pack shards (about 0.2..0.3 MB of gzip each). The rule uses only the shard key, so the board never depends on cache state.</summary>
    internal const int MaximumNeighbourShardLoads=0;
    /// <summary>Station offers rotate on the first digest after 15 minutes, at another market, or on a fresh solo login.</summary>
    internal const long BoardSeconds=900,ExpiryGraceSeconds=60;
    /// <summary>POLICY (coordinator 2026-11-20): the lifetime of a board whose read budget was cut (<see cref="NativeBoardBudget"/>): the next digest query
    /// after it (the next time a board screen opens) rebuilds the board from the reads cached meanwhile, so the player gets the full board soon. Tab queries
    /// in between keep listing the degraded board, whose digest the client is showing (a tab query never replaces a stale board: Board, owner report
    /// 2026-11-20 of tile counts that did not match the tabs). ACCEPTED TRADE-OFF: a degraded board therefore lasts the whole screen visit (the full
    /// board comes with the next opening of a board screen), so tiles and tabs always agree. Offers it listed are refused at accept after that rebuild
    /// (MissionNotAvailable), as after any rebuild.</summary>
    internal const long DegradedBoardSeconds=120;
    /// <summary>POLICY (safety ceiling): a board this old is replaced by any query, a tab query too (normally only a digest query replaces a stale board).</summary>
    internal const long MaximumBoardAgeSeconds=90*60;
    internal const ulong FirstMissionId=1_100_000_000;
    internal const string InteractionUp="$MISSIONUTIL_Interaction_Summary_EP_up",InteractionDown="$MISSIONUTIL_Interaction_Summary_EP_down";
    /// <summary>POLICY: cargo stacks a ship may hold before a commodity reward is refused.</summary>
    internal const int MaximumRewardStacks=64;
    private static readonly Regex UpdateKey=new("^<MissionUpdate missionid=\"([0-9]{1,20})\" templateid=\"([0-9]{1,20})\" currentstate=\"([0-9]{1,10})\" transition=\"([0-9]{1,10})\" listener=\"([^\"<>&]{1,256})\" />$",RegexOptions.CultureInvariant);

    internal static bool Handles(byte method)=>method is EdServerMissionBoardCodec.QueryMethod or EdServerMissionBoardCodec.AcceptMethod
        or EdServerMissionBoardCodec.TransitionMethod or NamedRecordMethod or VariablesMethod;

    /// <param name="gate">Which templates may be offered and accepted (default: the committed replay gate). Accepted missions are
    /// served regardless of the gate.</param>
    /// <param name="coins">Merc coin awards of turn-ins (default <see cref="NativeMercCoinPolicy.Default"/>).</param>
    /// <param name="ranks">Rank progression of successful turn-ins (default <see cref="NativeRankPolicy.Disabled"/>; the host passes the environment's).</param>
    /// <param name="testMode">Mission test mode of new boards (default <see cref="NativeMissionTestMode.Off"/>; the host passes the environment's).</param>
    /// <param name="coldReads">False while the board's warm-up preloads its systems: a board built now starts no cold read (<see cref="NativeBoardBudget.ForbidCold"/>).</param>
    internal static List<EdServerMissionWire> Handle(AccountState account,NativeMissionCall call,INativeMissionWorld world,long now,Func<int,byte[]>? random=null,NativeMissionGate? gate=null,
        NativeMercCoinPolicy? coins=null,NativeRankPolicy? ranks=null,NativeMissionTestMode? testMode=null,bool coldReads=true,NativeMissionBoardWarmer? warmer=null)
    {
        random??=RandomNumberGenerator.GetBytes;gate??=NativeMissionGate.Committed;coins??=NativeMercCoinPolicy.Default;ranks??=NativeRankPolicy.Disabled;testMode??=NativeMissionTestMode.Off;
        // Captured names in the served texts follow the game's language (owner report 2026-11-17: Russian beacon names on an English client).
        using var display=NativeMissionDisplay.Scope(NativeGameLanguage.Russian(account),world);
        var ledger=account.NativeMissions??=new();
        // Dead (pending death record or Alive=false; POLICY, MISSIONS.md "Dead commander"): nothing the commander holds changes. Accept is refused
        // with MissionNotAvailable, every RPC85 (turn-in, progress, abandon) answers RPC86 with the mission unchanged, and the expiry sweep
        // (which fines) waits until after resurrect. Board reads (RPC80) and RPC89 stay served.
        var dead=NativeCombatServices.IsDead(account);
        if(!dead)ExpireMissions(account,ledger,now,world);
        foreach(var mission in ledger.Active)NativeMissionFamilies.Find(mission.Offer.Family)?.Observe(account,mission);
        NativeMegashipFamily.Resolve(ledger,world);
        if(call.Method==NamedRecordMethod)WarnWithheldDestinations(ledger,world);
        var delivered=new List<ulong>();
        List<EdServerMissionWire> replies=call.Method switch
        {
            EdServerMissionBoardCodec.QueryMethod=>Board(account,ledger,EdServerMissionBoardCodec.ReadQuery(call.Payload,call.PayloadBits,call.Aligned),world,now,random,gate,testMode,coldReads,ranks,warmer),
            EdServerMissionBoardCodec.AcceptMethod=>[Accept(account,ledger,EdServerMissionBoardCodec.ReadAccept(call.Payload,call.PayloadBits,call.Aligned),world,now,random,gate,dead,ranks)],
            EdServerMissionBoardCodec.TransitionMethod=>[Transition(account,ledger,EdServerMissionBoardCodec.ReadTransition(call.Payload,call.PayloadBits,call.Aligned),world,now,dead,coins,ranks)],
            NamedRecordMethod=>[RecordMap(ledger,NativeContentBuild.LawAndDisorder(account),EdServerMissionRecordMapCodec.ReadRequest(call.Payload,call.PayloadBits),now,delivered)],
            VariablesMethod=>[VariablesMap(ledger,EdServerPersistentRecordMapMessageCodec.ReadRequest(call.Payload,call.PayloadBits),delivered)],
            _=>throw new InvalidDataException("Unsupported mission method."),
        };
        // RPC79 (login) and RPC90 (a listener) show the held missions to the client: the owner of a server-assigned mission whose record is in the
        // reply learns that it was served (the summons clock starts then, FRONTIER-JUSTICE-DESIGN.md 6.2), in this transaction. A record left out
        // (map or call bound, an invalid listener) starts nothing.
        if(delivered.Count>0)NativeServerMissions.Served(account,delivered,now);
        // Every reply must fit one reply envelope (EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits, sent as reliable fragments). Checked here, inside the
        // caller's transaction, so an undeliverable reply never commits.
        if(replies.Any(reply=>reply.PayloadBits>EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits))
        {
            var sizes=string.Join(",",replies.Select(reply=>reply.PayloadBits.ToString(CultureInfo.InvariantCulture)));
            foreach(var reply in replies)reply.Dispose();
            throw new InvalidDataException($"Mission reply exceeds one call (method {call.Method}, {sizes} bits).");
        }
        return replies;
    }

    // ---------------------------------------------------------------- board (RPC80 -> RPC82 / RPC81)
    /// <summary>The offer's identity: token, key id (unique on the board), hash and contact (the board draws, in this order).</summary>
    private static void Stamp(NativeMissionOffer offer,NativeMissionBoard board,Func<int,byte[]> random)
    {
        offer.Token=Convert.ToHexString(random(10)).ToLowerInvariant();
        do{offer.KeyId=BitConverter.ToUInt32(random(4));}while(offer.KeyId==0||board.Offers.Any(value=>value.KeyId==offer.KeyId));
        offer.Hash=BitConverter.ToUInt32(random(4));offer.ContactSeed=BitConverter.ToUInt32(random(4));offer.ContactFemale=(random(1)[0]&1)!=0;
    }
    /// <summary>
    /// Places the reserved offers of this market on its board (<see cref="NativeMissionLedger.Reservations"/>, the two-step illegal evacuation): a reservation not yet on the board is stamped like a generated offer, once per board,
    /// with the giver's current government and state and no other draw. No reservation: nothing is drawn or changed.
    /// </summary>
    private static void PlaceReserved(AccountState account,NativeMissionLedger ledger,NativeMissionBoard board,INativeMissionWorld world,long now,Func<int,byte[]> random,NativeMissionGate gate,Func<ulong,bool>? locked)
    {
        if(ledger.Reservations is not {Count:>0} reserved)return;
        foreach(var offer in reserved)
        {
            if(offer.GiverMarket!=board.Market||offer.GiverSystem!=board.System||offer.Expiry<=now||board.Offers.Any(value=>value.ReservedFrom==offer.ReservedFrom)
                ||NativeMissionFamilies.Find(offer.Family) is not {} family||!gate.Enabled(family)||!NativeTwBoards.ReservedAllowed(board,family)
                // It stays reserved until the commander holds the permit.
                ||Locked(locked,board.System,offer))continue;
            var pack=world.System(board.System)?.Factions.FirstOrDefault(value=>value.Name==offer.GiverName);
            offer.GiverGovernment=pack?.Government??"";offer.GiverState=pack?.State??"";
            if(world.LiveImpact)offer.EffectState=family.LiveEffectState(offer);
            // The premiums (spec 11.2; standing EARNING-PATHS-SPEC 2.2) once per reservation, at its first placement (the standing and ranks of then): the same offer is placed on every later board of this market.
            if(world.VanillaLike&&offer.PremiumFactor==0)offer.PremiumFactor=1;
            if(!world.VanillaLike&&world.MissionPremiums&&offer.PremiumFactor==0)offer.PremiumFactor=NativeMissionPremiums.Apply(family,offer,now,NativeCommanderRanks.Of(account),
                NativeReputationServices.Value(account,offer.GiverFaction));
            Stamp(offer,board,random);
            offer.Relationship=NativeMissionFamily.Relationship(NativeReputationServices.Value(account,offer.GiverFaction)).Name;
            offer.Payload=Payload(account,offer);
            board.Offers.Add(offer);
        }
    }
    private static List<EdServerMissionWire> Board(AccountState account,NativeMissionLedger ledger,EdServerMissionQuery query,INativeMissionWorld world,long now,Func<int,byte[]> random,NativeMissionGate gate,
        NativeMissionTestMode test,bool coldReads,NativeRankPolicy ranks,NativeMissionBoardWarmer? warmer)
    {
        // NPC giver queries (u8_10 6 concourse, 7 settlement) have their own boards: they never build, replace or read the terminal/ship board.
        if(query.U8_10 is NpcConcourseKind or NpcSettlementKind)return NpcBoard(account,ledger,query,world,now,random,gate);
        var save=account.NativeSave;
        var docked=save is null?null:NativeTaxiServices.CommanderMarket(save.ExportCurrent(account));
        var system=save?.Profile.CurrentSystem??0;
        // The mission board and the passenger lounge (PassengerBoard) share one generated board; each lists only its own families.
        var valid=docked==query.Market&&system!=0&&(query.System&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask);
        var offers=new List<NativeMissionOffer>();
        if(valid)
        {
            var permits=world.PermitLock(account);
            // A query without scopes (a ship or terminal query naming no giver; the NPC u8_10 6/7 queries never reach this path) names no giver: it
            // neither builds nor replaces the board, which would otherwise stay empty for BoardSeconds and hide the terminal's and the ship board's offers.
            // Test mode replaces a board built without it (no test-mode offer) at once. A test-mode board keeps the normal lifetime: accept finds
            // offers on the current board only, so a faster rebuild would strand the offers the client is still showing (MissionNotAvailable).
            // POLICY (owner report TEST 2026-11-20, tiles "1 of 1" over 4 listed offers, "6 of 6" over 1): a board that is merely stale (aged out,
            // degraded, test mode switched) is replaced only by a digest query (RPC80 digestOnly -> RPC82). EVIDENCE (official 334925 board
            // captures, mission-corpus-v4): the client asks for the digest once when a board screen opens, takes every tab's tile count from it, and
            // then asks the tabs (RPC80 with the tab's categories -> RPC81) for minutes without a new digest. A tab query that rebuilt the board listed
            // the offers of a board the tiles never counted. A missing board or another market is still built by any query. EVIDENCE that every board
            // screen asks for its digest first: starport and lounge (mission-corpus-v4, e.g. board_full-20261025-194220-0a8ea3 16:45:55 and 16:50:06),
            // concourse terminal (raw captures full-20261031-044401 and full-20261031-083058: RPC80 u8_10 8 digestOnly, then the tab queries).
            // Safety ceiling: a board older than MaximumBoardAgeSeconds is replaced by any query, so a path that lists without a digest can never keep
            // an arbitrarily old board.
            IReadOnlyList<NativeMissionWar>? currentWars=null;
            IReadOnlyList<NativeMissionWar> Wars()=>currentWars??=NativeMassacreConflictFamily.Conflicts(world,system);
            bool PromotionStale(NativeMissionBoard current)
            {
                if(!gate.Enabled(NativeNavyPromotions.Family))return current.PromotionSignature is not null;
                if(current.PromotionSignature is null&&NativeNavyPromotions.Pending(account,ranks).Count==0)return false;
                return current.PromotionSignature!=NativeNavyPromotions.Signature(account,ranks,Givers(world.Factions(system)??[],query.ScopeIds))
                    ||NativeNavyPromotions.UnfitShipment(account,current,gate);
            }
            // A board from the future (the PC clock was ahead and is set back) is stale too: its lifetime would last until that time comes round again.
            var stale=ledger.Board is {} current&&current.Market==query.Market&&current.System==system
                ?current.VanillaLike!=world.VanillaLike||current.ValidUntil<=now||now-current.Generated>=BoardSeconds||current.Generated>now||test.Enabled!=current.Offers.Any(offer=>offer.TestMode)||test.ReplacesInterceptorBoard(current.Offers)
                    ||query.DigestOnly&&NativeMissionFamilies.Enabled(gate).Any(ReadsConflicts)
                        &&current.ConflictSignature!=NativeMassacreConflictFamily.Signature(Wars())
                    // The mission catalogue (NativeMissionCatalogue) switched on or off for this market.
                    ||current.Catalogue!=NativeMissionCatalogue.Covers(query.Market)
                    // A navy promotion became due here, its giver reached Cordial, or one was abandoned, failed or accepted (docs/v2/NAVY-PROMOTIONS-1220.md):
                    // the digest rebuilds the board. Nothing pending on either side: no read, no change.
                    ||query.DigestOnly&&!current.Catalogue&&PromotionStale(current)
                :(bool?)null;
            var outlived=stale==true&&now-ledger.Board!.Generated>=MaximumBoardAgeSeconds;
            var generated=false;
            if((stale is null||stale==true&&(query.DigestOnly||outlived))&&query.ScopeIds.Count>0)
            {
                ledger.Board=(test.Enabled?null:warmer?.Prepared?.Take(account,world,query,system,now,gate,ranks))
                    ??Generate(account,ledger,query,world,system,query.Market,now,random,gate,test,coldReads,ranks,permits);
                generated=true;
            }
            // A reserved offer joins the board only when its digest is served (or the board was just built): placed by a tab query it would be listed
            // without a tile count.
            if((query.DigestOnly||generated)&&ledger.Board is {} held&&held.Market==query.Market&&held.System==system)PlaceReserved(account,ledger,held,world,now,random,gate,permits);
            // A tab query lists the held board even past its lifetime: the board the digest the client shows counted (the offers keep their own expiry).
            var board=ledger.Board is {} built&&built.Market==query.Market&&built.System==system&&(built.ValidUntil>now||!query.DigestOnly)?built:new NativeMissionBoard();
            var scopes=query.ScopeIds.ToHashSet();var onFoot=query.U8_10==OnFootBoardKind;
            // Frontier justice slice 4 (L13): a claimant that summons the commander, or whose summons was refused, offers no missions.
            var renderable=new Dictionary<(ulong,ulong),bool>();var handIn=new Dictionary<(ulong,ulong),bool>();
            // A landing offer whose destination has no mission board (NativeMissionHandIn.Served; only a board built before that rule holds one) is not served.
            offers.AddRange(board.Offers.Where(offer=>offer.Expiry>now&&scopes.Contains(offer.GiverFaction)&&!NativeJusticeSummons.Withholds(account,offer.GiverFaction)
                &&NativeMissionFamilies.Find(offer.Family) is {} family&&gate.Enabled(family)&&!family.NpcGiver
                &&NativeNavyPromotions.Listed(account,ranks,gate,family,offer)
                &&family.PassengerBoard==query.PassengerBoard&&family.OnFootBoard==onFoot&&(offer.ListedUntil==0||offer.ListedUntil>now)
                // A war offer (the war massacre, a war on-foot kill: ConflictType) leaves the board when its war ends (OWNER POLICY 2026-12-20 for the on-foot ones).
                &&(family is not NativeMassacreConflictFamily&&offer.ConflictType is null||NativeMassacreConflictFamily.Current(offer,Wars()))
                // Also a board built before the permit rule, or before the commander's catalogue changed: a system they may not enter is never listed.
                &&SettlementAvailable(world,offer,family)&&!Locked(permits,system,offer)
                &&(offer.Event is null||world.DirectorMissions?.Running(offer.Event,now)==true)
                // An intervention offer leaves the board when its intervention ends (T11) and while the commander holds the most he may (T7).
                &&(offer.Intervention is null||world.Interventions?.Listed(offer.Intervention)==true&&!NativeInterventionMissions.HeldCapReached(account))
                &&DestinationRenderable(world,offer,renderable)&&NativeMissionHandIn.Served(world,family,offer,handIn)));
        }
        if(query.DigestOnly)
        {
            var digest=offers.GroupBy(offer=>NativeMissionFamilies.Find(offer.Family)! is var family&&family.OnFootBoard?NativeOnFootBoardTabs.DigestCategory(family):family.CategoryOf(offer))
                .Select(group=>new EdServerMissionDigestEntry(group.Key,group.GroupBy(offer=>offer.GiverFaction).Select(g=>new EdServerMissionScopeCount(g.Key,(uint)g.Count())).ToArray()))
                .ToArray();
            return [EdServerMissionBoardCodec.WriteDigestReply(new(query.Correlation,digest,[]))];
        }
        var requested=offers.Where(offer=>NativeMissionFamilies.Find(offer.Family) is {} family&&query.Categories.Contains(family.CategoryOf(offer))
            &&(!family.OnFootBoard||NativeOnFootBoardTabs.Includes(family,query.Categories))).ToArray();
        if(requested.Length==0)return [EdServerMissionBoardCodec.WriteOfferMessage(new(query.Correlation,EdServerMissionOffer.Inactive))];
        var blobA=ledger.Board!.BlobA;
        return requested.Select(offer=>EdServerMissionBoardCodec.WriteOfferMessage(new(query.Correlation,Offer(offer,blobA,(uint)requested.Length,now)))).ToList();
    }

    /// <summary>Visible factions in the client's query. Hidden service records are not mission givers.</summary>
    private static StarsystemFaction[] Givers(IReadOnlyList<StarsystemFaction> factions,IReadOnlyList<ulong> scopeIds)
    {
        var scopes=scopeIds.Take(EdServerMissionBoardCodec.MaximumVectorCount).ToHashSet();
        return factions.Where(faction=>scopes.Contains(faction.Id)&&VisibleGiver(faction)).ToArray();
    }
    private static NativeMissionBoard Generate(AccountState account,NativeMissionLedger ledger,EdServerMissionQuery query,INativeMissionWorld world,ulong system,ulong market,long now,Func<int,byte[]> random,NativeMissionGate gate,
        NativeMissionTestMode test,bool coldReads,NativeRankPolicy rankPolicy,Func<ulong,bool>? locked,NativeBoardBudget? preparedBudget=null)
    {
        ledger.LastBoard=ledger.LastBoard==uint.MaxValue?1:ledger.LastBoard+1;
        // The catalogue flag is set even when the board stays empty (an unusable catalogue market): the next digest then finds it current, not stale.
        var board=new NativeMissionBoard{VanillaLike=world.VanillaLike,Market=market,System=system,Generated=now,ValidUntil=now+BoardSeconds,
            BlobA=(2_000_000+ledger.LastBoard).ToString(CultureInfo.InvariantCulture),Catalogue=NativeMissionCatalogue.Covers(market)};
        // A 337337 commander finds black markets only in criminal systems (EconomyTrade.PlacedBlackMarkets), so no family reads one elsewhere.
        var economy=world.System(system) is {} found?EconomyTrade.PlacedBlackMarkets(found,NativeContentBuild.LawAndDisorder(account)):null;var here=economy?.Market(market);
        var factions=world.Factions(system);
        var inScope=Givers(factions??[],query.ScopeIds);
        // A withheld settlement is never a giver context either (MissionUsable): its board stays empty.
        // The promotion signature is stored on an empty board too, so a pending promotion does not mark it stale at every digest.
        if(gate.Enabled(NativeNavyPromotions.Family))
            board.PromotionSignature=NativeNavyPromotions.Signature(account,rankPolicy,inScope);
        if(economy is null||here is null||factions is null||!MissionUsable(world,system,here))return board;
        var timing=System.Diagnostics.Stopwatch.StartNew();var phases=new Dictionary<string,string?>();
        void Phase(string name){phases[name]=timing.Elapsed.TotalMilliseconds.ToString("F1",CultureInfo.InvariantCulture);timing.Restart();}
        // Every pack, document and placement read of the board (the slow part when cold) happens here; NativeMissionBoardWarmer runs the same reads
        // ahead of the query. No draw, no ledger change. A cold build stops starting reads past its budget (NativeBoardBudget): the RPC80 waits for it
        // under the world gate, and a client waiting too long for the RPC82 drops to the main menu (TEST 2026-11-19).
        var budget=preparedBudget??world.BoardBudget();
        // While the warm-up preloads this board's systems, no cold read is started (it would queue behind the preload's parse): a degraded board now.
        if(!coldReads)budget.ForbidCold();
        var inputs=WorldInputs(account,world,economy,system,market,test,gate,budget,locked);var destinations=inputs.Destinations;var plan=inputs.Plan;Phase("worldMs");
        board.ConflictSignature=NativeMassacreConflictFamily.Signature(inputs.Conflicts);
        // The landing families (NativeMissionHandIn) skip destinations without a medium or large pad or without a mission board; say so when the pool has
        // such destinations, a warning when none is left for them (their offers then disappear from this board). Diagnostic only.
        if(destinations.Count(NativeMissionHandIn.Possible) is var landable&&landable<destinations.Count)
            OfflineDiagnostics.Current?.Write(landable==0?"warning":"debug","missions","destinations.unlandable",
                landable==0?"No mission destination has a medium or large pad and a mission board: courier, delivery and passenger offers are left out of this board."
                    :"Mission destinations without a medium or large pad or without a mission board are left out for courier, delivery and passenger offers.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["destinations"]=destinations.Count.ToString(CultureInfo.InvariantCulture),
                    ["landable"]=landable.ToString(CultureInfo.InvariantCulture),["small"]=destinations.Count(value=>value.Pad==NativeMissionPads.Small).ToString(CultureInfo.InvariantCulture),
                    ["unknownPads"]=destinations.Count(value=>value.Pad==NativeMissionPads.None).ToString(CultureInfo.InvariantCulture),
                    ["noMissionBoard"]=destinations.Count(value=>NativeMissionPads.Landable(value)&&!value.MissionBoard).ToString(CultureInfo.InvariantCulture)});
        // POW-01: the enabled Power families and the pledged Power (0: none or no family enabled); read once, no draw. Control comes from the pack rows the board has already loaded (world.System).
        var powerFamilies=NativeMissionFamilies.Enabled(gate).Where(NativePowerContracts.Member).Select(family=>family.Key).ToHashSet();
        var pledged=powerFamilies.Count>0&&NativePowerplayAssignments.Pledged(account,world.ServesPower)?account.NativePowerplay.PowerId:0;
        // The Combat and Mercenary ranks of the premiums (spec 11.2): read once, when the board is generated.
        var ranks=NativeCommanderRanks.Of(account);
        var context=new NativeMissionContext(now,market,here.Name,here.Distance,system,economy.Name,destinations,random,id=>NativeReputationServices.Value(account,id),
            address=>(world.Factions(address)??[]).Select(faction=>(faction,inputs.Systems.Read(address)?.Factions.FirstOrDefault(value=>value.Name==faction.Name)?.Government??"")).ToArray(),
            TradeRank:NativeProfileImport.Rank(account,"trade"),CombatRank:NativeProfileImport.Rank(account,"combat"),ExplorationRank:NativeProfileImport.Rank(account,"explore"),Economy:economy,
            // POLICY (NativeMissionContext.FreeSettlement): one set for the whole board (the test-mode contexts share it): the active on-foot missions'
            // settlements, then each placed on-foot offer's (Place).
            TakenSettlements:NativeMissionContext.TakenBy(ledger),
            // The sightseeing stop candidates, the megaship targets and the board system's war pairs (WorldInputs: read only when such a family is
            // enabled, and by the warm-up too). No draw.
            TouristStops:inputs.TouristStops,Megaships:inputs.Megaships,
            // The Thargoid-war list (EDO_TW_WAR; board-side only): read by the TW families alone.
            War:world.ThargoidWar(),
            Conflicts:inputs.Conflicts,
            // The live economy view of this board (liveBoard on): the giver's and destinations' demand/supply views. No draw, no read until a hook asks.
            Live:world.LiveBoard is {} live?new NativeLiveBoard(live,inputs.Systems.Read,economy,market):null,
            // A selected route may need a distant hub's live states and war fallback coordinates. That read shares the board budget.
            Routes:plan is null&&world.PassengerRoutes is {} routes?NativePassengerRouteBoard.Build(routes,account,world,economy,market,inputs.Systems,locked):null,
            // The long-distance expedition view (opt-in key and passengerLongRange on): no draw until the family asks, no pack shard.
            LongRange:world.LongRange is {} far&&NativeMissionFamilies.Enabled(gate).Any(family=>family is NativeLongRangePassengerFamily)?NativeLongRangeBoard.Build(far,world,economy,locked):null,
            // The medical destination ranker reads the systems of the destination pool (already loaded by WorldInputs) and the wounded wording switch. No draw.
            SystemOf:inputs.Systems.Read,Wounded:world.WoundedWording,MedicalEvacuationEnabled:NativeMissionFamilies.Find(NativeMedicalEvacuationFamily.FamilyKey) is {} medical&&gate.Enabled(medical),
            Broker:account.NativeShadowBroker,BrokerPlayed:NativeNotoriety.Played(account),SettlementRules:gate.SettlementRules,PledgedPower:pledged,PowerControl:pledged==0?null:address=>inputs.Systems.Read(address) is {} row?NativePowerplayAssignments.ControlOf(row):null,PowerFamilies:pledged==0?null:powerFamilies,Board:ledger.LastBoard,ScanDefenders:world.ScanDefenders,
            // Mining hotspots (NativeMiningHotspots): with the diversity logic only, never in test mode or on the catalogue board. No draw of its own.
            VanillaLike:world.VanillaLike,MiningHotspots:world.MissionLogic==NativeMissionLogic.Diversity&&plan is null&&!board.Catalogue&&!NativeMiningHotspots.Suspended
                ?NativeMiningHotspotMode.Weighted:NativeMiningHotspotMode.Off);
        if(plan is null&&world.MissionLogic==NativeMissionLogic.Diversity&&ledger.Active.Count!=0)
            context=context with{ActiveWrecks=NativeOnFootSalvageFamily.PoiJobs(account).Select(job=>job.System&FactionIdentity.SystemMask).ToHashSet()};
        // Mission-board families first (their generation order and draws are unchanged), then the passenger lounge families, then the mission-board
        // families added later (pass 2: massacre, salvage), then the ground/hybrid families (pass 3: planetary scan), then the on-foot families (pass 4), then the INFERRED mission-board and
        // lounge families (passes 5 and 6), each pass with its own bound, so a new family neither changes the draws of the earlier ones nor
        // takes their places on a full board.
        // Test mode (NativeMissionTestMode): near destination lists (plan, from WorldInputs), a round-robin fill that gives every enabled family an
        // offer, test parameters.
        // pass 8: the INFERRED analogy families (spec 2026-11-02 §4.7); pass 9: the INFERRED on-foot analogy families (GROUND-MISSIONS-REGISTRY.md section 7);
        // pass 10: the INFERRED rescue (NativeRescueFamily, its own bound); pass 11: the INFERRED skimmer massacre (NativeMassacreSkimmerFamily, its own bound).
        // pass 12: the sightseeing lounge families (NativeSightseeingFamily, its own bound); pass 13: the megaship families (NativeMegashipFamily).
        // pass 14: the Thargoid-war supply contracts (NativeTwCollectFamily); pass 15: the Thargoid-war evacuation (NativeTwPassengerEvacuationFamily).
        // The TW passes list in their sections (docs/TW-WAR-BOARDS-SPEC.md section 4; passengers in the lounge); each pass has its own bound and draws nothing outside an EDO_TW_WAR system.
        // pass 16: the planetary rescue (NativeRescuePlanetFamily); pass 17: the Thargoid-war escape-pod rescue and aid delivery (NativeTwDeliveryShapeFamily).
        // pass 18: the war massacre (NativeMassacreConflictFamily, its own bound; draws nothing outside a system at war).
        // pass 19: the ship-board name variants (NativeStateVariantFamilies.cs, its own bound; draws nothing for a giver no variant names).
        // pass 20: the long-distance expedition (NativeLongRangePassengerFamily, its own bound; draws nothing unless opted in with passengerLongRange on).
        // pass 21: the Thargoid-war massacre (NativeTwMassacreFamily, its own bound; draws nothing unless opted in with an EDO_TW_WAR list).
        // Passes 5, 6, 8, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 23, 25, 27 and 28 share MaximumInferredOffers: the ledger cap counts them (SharedBoundPasses).
        // passes 22 and 23: the first batch of docs/MISSION-REGISTRY.md (NativeCrisisMissionFamilies.cs): ship-board families and lounge families, each with its own bound.
        // passes 24 and 25: the second batch (NativeCrisisMissionFamilies2.cs, group key CrisisMissions2), ship-board and lounge, after every pass of the live board so its withdrawal leaves that board byte-identical.
        // pass 26: the shadow broker (NativeShadowBrokerFamily, its own bound; draws nothing unless its key is named and the station has a Black Market).
        // pass 27: the Thargoid-war refugee evacuation (NativeTwRefugeeFamily.cs), named opt-in only.
        // pass 28: the Power contracts (NativePowerContractFamilies.cs, group key PowerContracts; the shared bound; draws nothing without a pledge and pack control of the system).
        // pass 29: the Thargoid-war reinforcements (NativeTwReinforcementFamily.cs, lounge; the shared bound; draws nothing unless a listed war system is near).
        // A war-zone board (the giver in or near a war system, docs/TW-WAR-BOARDS-SPEC.md section 3): its redirectable offers name their first war fallback as the
        // alternative destination (NativeWarAdapt.Prepare, section 16.3). No draw; a far board keeps its offer bytes.
        var situation=NativeTwBoards.Situation(context.War,system,economy.Name,market,here.Name,world.Coordinates,destinations);
        var warBoard=situation!=NativeTwBoardSituation.Normal;
        var localPower=world.MissionLogic==NativeMissionLogic.Diversity&&!test.Enabled&&!board.Catalogue&&!warBoard
            ?LocalPower(economy,factions):0;
        var givers=test.Enabled||board.Catalogue?inScope.Take(MaximumGivers).ToArray():
            StationGivers(inScope,here.ControllingFaction,ledger.LastBoard,account,market,localPower);
        // The context build (route and expedition views, the war situation) has its own timing: before 2026-11-20 it was counted in pass0Ms.
        Phase("contextMs");
        // The war-zone backfill's fresh-offer sources (Backfill below), one per family, kept across its calls on this board.
        var backfillSources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        // The diversity refill's own sources (Refill below), apart from the war backfill's; and the D12 swap's (AwayRefill below).
        var awaySources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        // The D13 concourse mix's own sources (MixRefill below): its draws never move the refill's or D12's.
        var mixSources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        var refillSources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        // The mining hotspot step's own sources (D14, HotspotRefill below), after D13: its draws never move an earlier one.
        var hotspotSources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        var localSources=new Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)>(ReferenceEqualityComparer.Instance);
        // OWNER TEST AID (NativeMissionCatalogue, EDO_MISSION_CATALOGUE): the catalogue market's board is one offer per enabled family, nothing else.
        if(NativeMissionCatalogue.Covers(market))
        {
            FillCatalogue();Phase("catalogueMs");
            phases["offers"]=board.Offers.Count.ToString(CultureInfo.InvariantCulture);phases["destinations"]=destinations.Count.ToString(CultureInfo.InvariantCulture);
            phases["testMode"]=test.Enabled.ToString();phases["catalogue"]="True";
            if(budget.Cut){board.ValidUntil=Math.Min(board.ValidUntil,now+DegradedBoardSeconds);phases["budgetCut"]=budget.Summary;}
            OfflineDiagnostics.Current?.Write("info","missions","board.generated","A mission board was generated (phase timings).",phases);
            return board;
        }
        for(var pass=0;pass<=NativeTwReinforcementFamily.Pass;pass++){Fill(pass);Phase("pass"+pass.ToString(CultureInfo.InvariantCulture)+"Ms");}
        // pass 32: the event director's offers (NativeDirectorPass, online.director.missions), last, with their own draws, so no earlier offer moves.
        var eventOffers=0;
        if(world.DirectorMissions is {} events)
        {
            try{foreach(var placement in NativeDirectorPass.Build(context,events,here,givers,ledger.LastBoard,gate)){Place(placement.Offer,placement.Giver,Pack(placement.Giver),stamp:placement.Random);eventOffers++;}}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","director","missions.failed","The event offers of a board could not be built; the board is served without them.",exception:error);}
        }
        // pass 33: the intervention offers (NativeInterventionPass, EDO_INTERVENTION), after the director's, in the room the director left of the shared event bound (T12).
        if(world.Interventions is {} interventions)
        {
            try{foreach(var placement in NativeInterventionPass.Build(context,interventions,world,economy,givers,ledger.LastBoard,gate,MaximumEventOffers-eventOffers,account,locked))
                Place(placement.Offer,placement.Giver,Pack(placement.Giver),stamp:placement.Random);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","missions","intervention.offers.failed","The intervention offers of a board could not be built; the board is served without them.",exception:error);}
        }
        // Board diversity (docs/MISSION-LOGIC-SPEC.md slice 1, online.missions.logic=diversity): after every pass and the event offers, before the war shaping. Off
        // (the default): never entered, no stream, no context change, so the board is byte-identical. Its refills draw from per-family streams of their own.
        if(world.MissionLogic==NativeMissionLogic.Diversity)
        {
            // D12 (owner 2026-11-28): the in-system share, swapped for offers to other systems drawn from streams of their own (AwayRefill), while a populated
            // system is in reach (the destination pool, DestinationLy, names another system); an isolated board keeps its in-system offers.
            var reach=destinations.Any(value=>(value.System&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask));
            NativeMissionDiversity.Shape(board,givers.Length,plan is not null,NativeMissionFamilies.Enabled(gate).ToArray(),Refill,reach?world.InSystemShare:100,AwayRefill,MixRefill,
                context.MiningHotspots==NativeMiningHotspotMode.Off?null:HotspotRefill,
                localPower:localPower,localRefill:localPower!=0&&givers.Any(g=>g.Superpower==localPower)?LocalRefill:null);
            // An on-foot offer the shaper restored holds its settlement again (the refill released the settlements of removed offers), so the war backfill
            // after it never places a second offer there.
            foreach(var offer in board.Offers)context.Take(offer);
            Phase("diversityMs");
        }
        // War-zone shaping (docs/TW-WAR-BOARDS-SPEC.md section 3): after every pass and the event offers. It changes the mix, not the count: the offers it keeps
        // are chosen without a draw, the slots it frees are refilled by Backfill, whose draws come after every other offer of the board (so none moves).
        // A Normal board (no war list, or far from it) is untouched.
        if(situation!=NativeTwBoardSituation.Normal)
        {
            NativeTwBoards.Shape(board,situation,gate,Backfill);
            phases["war"]=situation.ToString();
            Phase("warMs");
        }
        // Navy promotions (docs/v2/NAVY-PROMOTIONS-1220.md): after every pass and shaper (they remove offers), so no earlier offer moves; nothing pending: no read, no draw.
        if(board.PromotionSignature is not null)PlacePromotions();
        phases["offers"]=board.Offers.Count.ToString(CultureInfo.InvariantCulture);phases["destinations"]=destinations.Count.ToString(CultureInfo.InvariantCulture);
        phases["testMode"]=test.Enabled.ToString();
        if(budget.Cut)
        {
            // A synchronous fallback lives briefly. A populated draft gets the full rotation on adoption.
            if(preparedBudget is null)board.ValidUntil=Math.Min(board.ValidUntil,now+DegradedBoardSeconds);
            phases["budgetCut"]=budget.Summary;
            OfflineDiagnostics.Current?.Write("warning","missions","board.budget.cut",
                "A cold mission board ran out of its read budget: it is served with fewer far destinations, stops or targets (the reads it made are cached for the next board).",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["skipped"]=budget.Summary,
                    ["budgetMs"]=budget.Limit.TotalMilliseconds.ToString("F0",CultureInfo.InvariantCulture)});
        }
        OfflineDiagnostics.Current?.Write("info","missions","board.generated","A mission board was generated (phase timings).",phases);
        return board;
        static int Bound(int pass)=>pass switch{0=>MaximumOffers,1=>MaximumPassengerOffers,2=>MaximumAddedOffers,3=>MaximumGroundOffers,4=>MaximumOnFootOffers,7=>MaximumSettlementOffers,9=>MaximumOnFootAnalogyOffers,NativeCrisisMissions.ShipPass or NativeCrisisMissions2.ShipPass=>MaximumCrisisShipOffers,NativeShadowBrokerFamily.Pass=>MaximumBrokerOffers,_=>MaximumInferredOffers};
        EconomyFaction? Pack(StarsystemFaction giver)=>economy.Factions.FirstOrDefault(value=>value.Name==giver.Name);
        // Per pending navy (owner 2026-12-20): the courier promotion always; next to it, on even rotations, the freight promotion when the hold
        // fits it; and a navy strike (better paid, see NativeNavyCombatPromotions) when a target is near. Accepting any one of them hides the others
        // (NativeNavyPromotions.Listed: one held promotion per navy). A missing depot, cargo or target never blocks the courier.
        void PlacePromotions()
        {
            var courier=NativeNavyPromotions.Family;
            var delivery=NativeNavyPromotions.Delivery;
            var cargo=(ledger.LastBoard&1)==0&&gate.Enabled(delivery)?NativeNavyPromotions.FreeHold(account):0;
            // POLICY: the pirate Strike Contract and the Strike Contract Authorised (one target) take turns as the first choice; no target for the
            // first: the other one.
            NativeMissionFamily[] combat=[..((ledger.LastBoard&1)==0?new NativeMissionFamily[]{NativeNavyPromotions.Massacre,NativeNavyPromotions.Assassinate}
                :[NativeNavyPromotions.Assassinate,NativeNavyPromotions.Massacre]).Where(gate.Enabled)];
            var renderable=new Dictionary<(ulong,ulong),bool>();var handIn=new Dictionary<(ulong,ulong),bool>();
            foreach(var (navy,rank) in NativeNavyPromotions.Pending(account,rankPolicy))
            {
                var givers=NativeNavyPromotions.Givers(account,rankPolicy,navy,inScope);
                bool TryPlace(NativeMissionFamily family,Func<NativeMissionContext,StarsystemFaction,int,IEnumerable<NativeMissionOffer>> candidates)
                {
                    foreach(var giver in givers)
                        foreach(var offer in candidates(family.Scoped(context),giver,Array.IndexOf(inScope,giver)))
                        {
                            if(family is NativeNavyDeliveryFamily&&(offer.CargoQuantity<=0||offer.CargoQuantity>cargo))continue;
                            if(!DestinationRenderable(world,offer,renderable)||!NativeMissionHandIn.Served(world,family,offer,handIn))continue;
                            Place(offer,giver,Pack(giver));return true;
                        }
                    return false;
                }
                var placed=TryPlace(courier,(scope,giver,ordinal)=>courier.Promotion(scope,giver,ordinal,navy,rank));
                var freight=cargo>0&&TryPlace(delivery,(scope,giver,ordinal)=>delivery.Promotion(scope,giver,ordinal,navy,rank,cargo));
                var strike=combat.FirstOrDefault(family=>TryPlace(family,(scope,giver,ordinal)=>((INativeNavyCombatPromotion)family).Promotion(scope,giver,ordinal,navy,rank)));
                placed|=freight||strike is not null;
                OfflineDiagnostics.Current?.Write(placed?"info":"warning","rank",placed?"navy.promotion.offered":"navy.promotion.unavailable",
                    placed?"A navy promotion mission was offered.":"A promotion is due but no aligned giver here has a served destination.",
                    new Dictionary<string,string?>{["navy"]=navy,["rank"]=rank.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),
                        ["freight"]=freight.ToString(),["strike"]=strike?.Key});
            }
        }
        void Fill(int pass)
        {
            if(plan is not null){FillTest(pass,plan);return;}
            var added=0;
            for(var ordinal=0;ordinal<givers.Length;ordinal++)
            {
                var giver=givers[ordinal];var pack=Pack(giver);
                foreach(var family in Rotated(NativeMissionFamilies.Enabled(gate).Where(value=>value.BoardPass==pass).ToArray(),pass))
                foreach(var offer in family.Generate(family.Scoped(context),giver,ordinal))
                {
                    if(added>=Bound(pass))return;
                    Place(offer,giver,pack);added++;
                }
            }
        }
        // POLICY (pass 9 only): the family order starts at a family that rotates with the board number, so with few free settlements every analogy
        // family is offered in turn instead of the first ones taking them all; the other passes keep their fixed order (and their draws).
        NativeMissionFamily[] Rotated(NativeMissionFamily[] families,int pass)=>pass is not (9 or NativeCrisisMissions.ShipPass or NativeCrisisMissions.LoungePass or NativeCrisisMissions2.ShipPass or NativeCrisisMissions2.LoungePass)||families.Length<2?families
            :[..families.Skip((int)(ledger.LastBoard%(uint)families.Length)),..families.Take((int)(ledger.LastBoard%(uint)families.Length))];
        // The offer's giver, key and payload; in test mode the family's test parameters first (after the giver fields, before the payload).
        void Place(NativeMissionOffer offer,StarsystemFaction giver,EconomyFaction? pack,NativeMissionFamily? family=null,NativeMissionContext? familyContext=null,Func<int,byte[]>? stamp=null)
        {
            offer.GiverFaction=giver.Id;offer.GiverName=giver.Name;offer.GiverSuperpower=giver.Superpower;
            offer.GiverGovernment=pack?.Government??"";offer.GiverState=pack?.State??"";offer.GiverEconomy=NativeDeliveryFamily.StationEconomy(economy.Market(market));
            // An event offer already carries the name its event chose (NativeDirectorPass.Name).
            if(offer.Event is null&&offer.Intervention is null)offer.StateName=(family??NativeMissionFamilies.Find(offer.Family))?.PlacedStateName(offer);
            // Live impact (online.economy.liveImpact): the reward options name what the official ones name (never read with the switch off).
            if(world.LiveImpact)offer.EffectState=(family??NativeMissionFamilies.Find(offer.Family))?.LiveEffectState(offer)??NativeLiveImpact.BoomEffect;
            offer.GiverMarket=market;offer.GiverMarketName=here.Name;offer.GiverMarketDistance=here.Distance;offer.GiverSystem=system;offer.GiverSystemName=economy.Name;
            offer.GiverDestinationKind=NativeMissionDestinationText.Classify(here);
            // The hand-in pads (NativeMissionPads): the giver's from the pack, the destination's from the destination pool the offer was drawn from
            // (a family that knows its destination's pad already set it). No draw, no pack read.
            offer.GiverPad=NativeMissionPads.Rank(here);
            if(offer.DestinationMarket!=0&&offer.DestinationPad==0)
                offer.DestinationPad=(familyContext?.Destinations??destinations).FirstOrDefault(value=>value.Market==offer.DestinationMarket)?.Pad
                    ??destinations.FirstOrDefault(value=>value.Market==offer.DestinationMarket)?.Pad??(offer.DestinationMarket==market?offer.GiverPad:NativeMissionPads.None);
            if(family is not null&&familyContext is not null&&family.TestParameters(offer,test,familyContext))
            {
                offer.TestMode=true;
                OfflineDiagnostics.Current?.Write("info","missions","testmode.offer","A mission offer was generated with test-mode parameters.",
                    new Dictionary<string,string?>{["family"]=offer.Family,["mode"]=test.ToString(),["destinationSystem"]=offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),
                        ["kills"]=offer.KillCount.ToString(CultureInfo.InvariantCulture),["cargo"]=offer.CargoQuantity.ToString(CultureInfo.InvariantCulture),
                        ["passengers"]=offer.PassengerCount.ToString(CultureInfo.InvariantCulture),["expirySeconds"]=(offer.Expiry-now).ToString(CultureInfo.InvariantCulture),
                        ["reward"]=offer.BaseReward.ToString("F0",CultureInfo.InvariantCulture)});
            }
            // The far-star, time-limit, risk and rank premiums (NativeMissionPremiums, spec 11.2) on the finished reward, before the material option derives
            // from option 1. The ranks are the ones read when this board was generated: a rank-up does not reprice a listed offer.
            // The standing premium (EARNING-PATHS-SPEC 2.2) reads the commander's standing with this giver now, at generation, like the ranks.
            if(!world.VanillaLike&&world.MissionPremiums&&(family??NativeMissionFamilies.Find(offer.Family)) is {} priced)NativeMissionPremiums.Apply(priced,offer,now,ranks,NativeReputationServices.Value(account,giver.Id));
            Stamp(offer,board,stamp??random);
            // The material reward option (NativeMissionRewards): drawn from the offer's own key and hash, so no board draw moves.
            if((family??NativeMissionFamilies.Find(offer.Family)) is {} owner)
            {
                NativeMissionRewards.Apply(owner,offer);
                // The war redirect's fallback stations (docs/TW-WAR-BOARDS-SPEC.md 16.3): only with a war list or the escalation; no draw.
                NativeWarAdapt.Prepare(owner,offer,familyContext??context,familyContext?.Destinations??destinations,inputs.Systems.Read,warBoard);
                // Raids in or at a war system pay more (section 16.5): credits only, no draw.
                if(!context.VanillaLike)NativeWarAdapt.RaidReward(owner,offer,context.War,system,economy.Name);
            }
            offer.Relationship=NativeMissionFamily.Relationship(NativeReputationServices.Value(account,giver.Id)).Name;
            offer.Payload=Payload(account,offer);
            // OWNER TEST AID (NativeMissionTextProbe): text overrides only, in test mode only; no other offer field is written.
            if(test.Enabled&&NativeMissionTextProbe.Current is {} probe&&(family??NativeMissionFamilies.Find(offer.Family)) is {} probed)
                offer.TextProbe=probe.Resolve(probed,offer,board.Offers.Count(value=>value.Family==offer.Family),NativeMissionText.Language(query.Language.ToString()));
            board.Offers.Add(offer);
            context.Take(offer);
        }
        // The catalogue fill (NativeMissionCatalogue): every enabled board family in the catalogue order, one after another (each sees the settlements the
        // earlier ones took), the first offer of its first giver that offers one; test mode's near destinations first when it is on (FillTest's rule).
        // No pass bound; the ledger's board cap (MaximumBoardOffers) is the only one. A family that offers nothing here is logged as missing.
        void FillCatalogue()
        {
            var missing=new List<string>();var counts=new int[3];var renderable=new Dictionary<(ulong,ulong),bool>();var handIn=new Dictionary<(ulong,ulong),bool>();
            var hidden=false;
            var catalogue=NativeMissionCatalogue.Current!;
            foreach(var (slot,candidates) in catalogue.Slots(gate))
            {
                if(board.Offers.Count>=MaximumBoardOffers){missing.Add(slot);continue;}
                hidden=false;
                var placedFamily=candidates.FirstOrDefault(PlaceCatalogue);
                // "Name:hidden": the slot offered only offers the listing would hide (a destination not rendered, no hand-in board, a withholding giver).
                if(placedFamily is not null)counts[NativeMissionCatalogue.Surface(placedFamily)]++;else missing.Add(hidden?slot+":hidden":slot);
            }
            OfflineDiagnostics.Current?.Write(missing.Count>0?"warning":"info","missions","catalogue.built",
                "The mission catalogue board was built: one offer per mechanic group (or family); the missing ones offer nothing at this station.",
                new Dictionary<string,string?>{["market"]=market.ToString(CultureInfo.InvariantCulture),["mode"]=catalogue.EveryFamily?"families":"mechanics",
                    ["ship"]=counts[0].ToString(CultureInfo.InvariantCulture),["lounge"]=counts[1].ToString(CultureInfo.InvariantCulture),
                    ["concourse"]=counts[2].ToString(CultureInfo.InvariantCulture),["missing"]=string.Join(",",missing),
                    ["skipped"]=string.Join(",",catalogue.Skip.Order(StringComparer.OrdinalIgnoreCase))});
            // One family's first visible offer, placed; false when it offers none.
            bool PlaceCatalogue(NativeMissionFamily family)
            {
                var normal=family.Scoped(plan is null?context:context with{Test=test});
                var near=plan?.For(family.TestTarget) is {} list?family.Scoped(context with{Destinations=list,Test=test}):null;
                var placed=false;
                foreach(var familyContext in near is null?new[]{normal}:new[]{near,normal})
                {
                    // A family whose offer is a draw (a chance, a state or a destination pick) gets CatalogueRounds tries over the givers.
                    for(var step=0;step<CatalogueRounds*givers.Length&&!placed;step++)
                    foreach(var offer in family.Generate(familyContext,givers[step%givers.Length],step%givers.Length))
                    {
                        if(NativeMissionContext.HoldsSettlement(offer)&&context.TakenSettlements?.Contains(offer.DestinationMarket)==true)continue;
                        var giver=givers[step%givers.Length];
                        // The listing's own filters (Board): an offer they would hide is not counted; the family tries its next candidate.
                        if(NativeJusticeSummons.Withholds(account,giver.Id)||Locked(locked,system,offer)||!DestinationRenderable(world,offer,renderable)||!NativeMissionHandIn.Served(world,family,offer,handIn)){hidden=true;continue;}
                        Place(offer,giver,Pack(giver),plan is null?null:family,plan is null?null:familyContext);
                        placed=true;break;
                    }
                    if(placed)break;
                }
                return placed;
            }
        }
        // Test mode: each family generates from its test-mode destination list (the normal list when it yields nothing there), every giver in turn
        // starting at a giver that rotates with the family; then the pass takes one offer per family in rounds until its own bound, so every enabled
        // family is offered before any family's second offer.
        void FillTest(int pass,NativeMissionTestMode.Plan destinations)
        {
            var families=NativeMissionFamilies.Enabled(gate).Where(value=>value.BoardPass==pass).ToArray();
            if(families.Length==0||givers.Length==0)return;
            var queues=new Queue<(NativeMissionOffer Offer,StarsystemFaction Giver,int Ordinal,NativeMissionContext Context)>[families.Length];
            for(var index=0;index<families.Length;index++)
            {
                var family=families[index];var near=destinations.For(family.TestTarget);
                var offers=Candidates(family,context with{Destinations=near??context.Destinations,Test=test},index);
                if(offers.Count==0&&near is not null)
                {
                    OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-near-destination","A family offers nothing near in test mode: it keeps the normal destinations.",
                        new Dictionary<string,string?>{["family"]=family.Key,["system"]=system.ToString(CultureInfo.InvariantCulture)});
                    offers=Candidates(family,context with{Test=test},index);
                }
                queues[index]=new(offers);
            }
            var added=0;
            for(var progress=true;progress&&added<Bound(pass);)
            {
                progress=false;
                for(var index=0;index<families.Length&&added<Bound(pass);index++)
                    if(queues[index].TryDequeue(out var next))
                    {
                        progress=true;
                        // POLICY (NativeMissionContext.FreeSettlement): the queued offers were generated before this pass placed any; one whose settlement
                        // an offer placed since has taken is generated again for its giver (its settlement drawn among the free ones), else skipped.
                        var offer=next.Offer;
                        if(families[index].OnFootBoard&&context.TakenSettlements!.Contains(offer.DestinationMarket))
                        {
                            if(families[index].Generate(next.Context,next.Giver,next.Ordinal).FirstOrDefault() is not {} redrawn)continue;
                            offer=redrawn;
                        }
                        Place(offer,next.Giver,Pack(next.Giver),families[index],next.Context);added++;
                    }
            }
        }
        // War-zone backfill (NativeTwBoards.Backfill, docs/TW-WAR-BOARDS-SPEC.md section 3.1): up to `count` fresh offers of the enabled families of one role that
        // list on one surface, one family after another in rounds; a family stops after NativeTwBoards.BackfillPerFamily offers or when it offers nothing new.
        // An offer whose content another board offer already has (NativeTwBoards.Signature) is skipped, so the backfill adds no clones. Test mode: the family's
        // test destinations and test parameters, as FillTest.
        int Backfill(NativeTwBoardSurface surface,NativeTwBoardRole role,int count)
        {
            if(count<=0||givers.Length==0)return 0;
            var families=NativeMissionFamilies.Enabled(gate).Where(family=>!family.NpcGiver&&NativeTwBoards.SurfaceOf(family)==surface&&NativeTwBoards.Role(family)==role).ToArray();
            return Supply(backfillSources,"",families,count,null);
        }
        // Diversity refill (NativeMissionDiversity.Shape): the same supply over the shaper's families, each placed offer kept only when the shaper admits it. Its
        // own sources and streams (the family key salted, NativeTwBoards.BackfillSeed), so the war backfill after it draws exactly what it draws without it.
        int Refill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit)
        {
            if(count<=0||givers.Length==0)return 0;
            return Supply(refillSources,DiversitySalt,families.Where(family=>!family.NpcGiver&&NativeTwBoards.SurfaceOf(family)==surface).ToArray(),count,admit);
        }
        // The D12 swap's refill: the same supply with its own sources and streams, so the diversity refill before it draws exactly what it draws without D12.
        int AwayRefill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit)
        {
            if(count<=0||givers.Length==0)return 0;
            return Supply(awaySources,InSystemSalt,families.Where(family=>!family.NpcGiver&&NativeTwBoards.SurfaceOf(family)==surface).ToArray(),count,admit,away:true);
        }
        // D13's refill (the concourse family mix): the same supply with its own sources and streams, after D12, so every earlier draw of the board is unchanged.
        int MixRefill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit)
        {
            if(count<=0||givers.Length==0)return 0;
            var asked=families.Where(family=>!family.NpcGiver&&NativeTwBoards.SurfaceOf(family)==surface).ToArray();
            var placed=Supply(mixSources,GroundMixSalt,asked,count,admit);
            // Nothing placed: the family's stream may have ended for want of a free settlement. D13 then frees another settlement and asks again, so the
            // stream starts over (the same salted draws, the settlements as they are then), keeping the count the family already placed.
            if(placed==0)foreach(var family in asked)if(mixSources.TryGetValue(family,out var spent))mixSources[family]=(Fresh(family,GroundMixSalt).GetEnumerator(),spent.Added);
            return placed;
        }
        // D14's refill (the mining hotspots, NativeMiningHotspots): the same supply with its own sources and streams, after D13, in the Extra mode (only a hot
        // giver offers). Each giver adds at most its state's extras and WingPerGiver wing offers; the shaper's own admission (every rule) decides the rest.
        int HotspotRefill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit)
        {
            if(count<=0||givers.Length==0)return 0;
            var quota=new Dictionary<ulong,int>();
            foreach(var giver in givers)quota.TryAdd(giver.Id,NativeMiningHotspots.Heat(context,giver)?.Extras??0);
            if(quota.Values.All(value=>value==0))return 0;
            var added=new Dictionary<ulong,int>();var wings=new Dictionary<ulong,int>();
            return Supply(hotspotSources,HotspotSalt,families.Where(family=>!family.NpcGiver&&NativeTwBoards.SurfaceOf(family)==surface).ToArray(),count,offer=>
            {
                var wing=offer.Family=="MiningWing";
                if(added.GetValueOrDefault(offer.GiverFaction)>=quota.GetValueOrDefault(offer.GiverFaction)||wing&&wings.GetValueOrDefault(offer.GiverFaction)>=NativeMiningHotspots.WingPerGiver)return false;
                if(!admit(offer))return false;
                added[offer.GiverFaction]=added.GetValueOrDefault(offer.GiverFaction)+1;
                if(wing)wings[offer.GiverFaction]=wings.GetValueOrDefault(offer.GiverFaction)+1;
                return true;
            },mode:NativeMiningHotspotMode.Extra);
        }
        int LocalRefill(NativeTwBoardSurface surface,IReadOnlyList<NativeMissionFamily> families,int count,Func<NativeMissionOffer,bool> admit)=>
            Supply(localSources,"local-power:",families.ToArray(),count,admit,requiredPower:localPower);
        int Supply(Dictionary<NativeMissionFamily,(IEnumerator<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Offers,int Added)> sources,string salt,
            NativeMissionFamily[] families,int count,Func<NativeMissionOffer,bool>? admit,bool away=false,NativeMiningHotspotMode? mode=null,ulong requiredPower=0)
        {
            if(families.Length==0)return 0;
            var seen=board.Offers.Select(NativeTwBoards.Signature).ToHashSet(StringComparer.Ordinal);
            // A settlement only an offer the shaping removed held is free again (independent review): the active missions' and the board's on-foot offers keep theirs.
            // The set is the holders now, not a subset of the last one: an offer the shaping put back (a relaxed restore, D13's returned offer) holds its
            // settlement again although an earlier call freed it.
            if(context.TakenSettlements is {} taken)
            {
                var holding=NativeMissionContext.TakenBy(ledger);
                foreach(var offer in board.Offers)if(NativeMissionContext.HoldsSettlement(offer))holding.Add(offer.DestinationMarket);
                taken.Clear();taken.UnionWith(holding);
            }
            var added=0;
            for(var progress=true;progress&&added<count;)
            {
                progress=false;
                foreach(var family in families)
                {
                    if(added>=count)break;
                    var source=sources.TryGetValue(family,out var held)?held:(Offers:Fresh(family,salt,away,mode,requiredPower).GetEnumerator(),Added:0);
                    while(source.Added<NativeTwBoards.BackfillPerFamily&&source.Offers.MoveNext())
                    {
                        var (offer,giver,familyContext)=source.Offers.Current;
                        // Each offer is drawn after the previous one was placed, so an on-foot family already sees the settlements taken; a settlement taken since is skipped.
                        if(NativeMissionContext.HoldsSettlement(offer)&&context.TakenSettlements?.Contains(offer.DestinationMarket)==true)continue;
                        offer.GiverFaction=giver.Id;
                        if(seen.Contains(NativeTwBoards.Signature(offer)))continue;
                        if(admit is null)offer.WarBackfill=true;else offer.DiversityRefill=true;
                        // Stamped from the family's own stream too (the event director's rule), so the offer's identity moves with no other draw.
                        if(plan is null)Place(offer,giver,Pack(giver),stamp:familyContext.Random);else Place(offer,giver,Pack(giver),family,familyContext,familyContext.Random);
                        // Test mode rewrites a few compared fields (cargo, name) after the draw: a clone only then is taken off again.
                        if(!seen.Add(NativeTwBoards.Signature(offer))){board.Offers.RemoveAt(board.Offers.Count-1);continue;}
                        // The diversity shaper judges the placed offer (its name, cargo and destination are final only now); a refused one is taken off again
                        // and frees the settlement it took.
                        if(admit is not null&&!admit(offer))
                        {
                            board.Offers.RemoveAt(board.Offers.Count-1);seen.Remove(NativeTwBoards.Signature(offer));
                            if(NativeMissionContext.HoldsSettlement(offer))context.TakenSettlements?.Remove(offer.DestinationMarket);
                            continue;
                        }
                        source.Added++;added++;progress=true;
                        break;
                    }
                    sources[family]=source;
                }
            }
            return added;
        }
        // A family's fresh offers, lazily: every giver in turn (the start rotating each round), at most NativeTwBoards.BackfillRounds rounds, ending at a round
        // that offers nothing. Test mode: the near destinations first, the normal ones when the family offers nothing near (FillTest's rule). The draws come
        // from the family's own stream (NativeTwBoards.BackfillSeed: the board's time and number, the market and the family), not the board's: opting
        // another family in or out moves no draw of this one (as the event director's offers).
        IEnumerable<(NativeMissionOffer Offer,StarsystemFaction Giver,NativeMissionContext Context)> Fresh(NativeMissionFamily family,string salt,bool away=false,NativeMiningHotspotMode? mode=null,ulong requiredPower=0)
        {
            var stream=NativeDirectorPass.Stream(NativeTwBoards.BackfillSeed(now,ledger.LastBoard,market,salt+family.Key));
            // D12's swap (away): the family sees only the destinations in other systems, so the offer it draws sends the commander elsewhere.
            var pool=away?context.Destinations.Where(value=>(value.System&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask)).ToArray():context.Destinations;
            // D14 (mode Extra): the mining hotspot step; every other source keeps the board's mode.
            var normal=family.Scoped((plan is null?context:context with{Test=test}) with{Random=stream,Destinations=pool,MiningHotspots=mode??context.MiningHotspots});
            // Test mode's near list holds the board system's own markets first: D12's swap (owner 2026-12-03, test mode too) keeps only its other systems,
            // and the normal pool (already away) when none is left.
            var nearList=plan?.For(family.TestTarget);
            if(away&&nearList is not null)
            {
                nearList=nearList.Where(value=>(value.System&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask)).ToArray();
                if(nearList.Count==0)nearList=null;
            }
            var near=nearList is {} list?family.Scoped(context with{Destinations=list,Test=test,Random=stream}):null;
            var familyContext=near??normal;
            for(var round=0;round<NativeTwBoards.BackfillRounds;round++)
            {
                var any=false;
                for(var step=0;step<givers.Length;step++)
                {
                    var ordinal=(round+step)%givers.Length;
                    if(requiredPower!=0&&givers[ordinal].Superpower!=requiredPower)continue;
                    foreach(var offer in family.Generate(familyContext,givers[ordinal],ordinal)){any=true;yield return (offer,givers[ordinal],familyContext);}
                }
                if(any)continue;
                if(round==0&&near is not null&&!ReferenceEquals(familyContext,normal)){familyContext=normal;round=-1;continue;}
                yield break;
            }
        }
        List<(NativeMissionOffer Offer,StarsystemFaction Giver,int Ordinal,NativeMissionContext Context)> Candidates(NativeMissionFamily family,NativeMissionContext familyContext,int rotation)
        {
            // The scoped context is also the one a redraw uses (NativeMissionFamily.Scoped: no own-colony targets for hostile families).
            familyContext=family.Scoped(familyContext);
            var perGiver=Enumerable.Range(0,givers.Length).Select(step=>(rotation+step)%givers.Length)
                .Select(ordinal=>(Giver:givers[ordinal],Ordinal:ordinal,Offers:family.Generate(familyContext,givers[ordinal],ordinal).ToList())).ToArray();
            var output=new List<(NativeMissionOffer,StarsystemFaction,int,NativeMissionContext)>();
            for(var round=0;perGiver.Any(value=>value.Offers.Count>round);round++)
                foreach(var (giver,ordinal,offers) in perGiver)if(offers.Count>round)output.Add((offers[round],giver,ordinal,familyContext));
            return output;
        }
    }

    /// <summary>
    /// POLICY destinations: other markets of the current system, of the home systems of the factions present here (minor factions
    /// expand to neighbours, so their homes are nearby systems) and of systems where the commander keeps stored ships, then of the nearest
    /// populated pack systems (<see cref="INativeMissionWorld.Neighbours"/>; none without a neighbour source) until
    /// <see cref="MaximumDestinationSystems"/>; each within <see cref="DestinationLy"/> by pack coordinates and with a controlling faction the pack
    /// faction table resolves. A neighbour is added only when it yields a destination; at most <see cref="MaximumNeighbourProbes"/> are read, and
    /// only from the pack shards of the systems already chosen (plus <see cref="MaximumNeighbourShardLoads"/> others).
    /// </summary>
    /// <param name="budget">The read budget (<see cref="NativeBoardBudget"/>): past it no further cold system read is started (fewer far destinations;
    /// the current system's always stay). Null: no bound.</param>
    /// <param name="locked">The commander's permit lock (<see cref="INativeMissionWorld.PermitLock"/>, resolved by the caller); null: every system is open.</param>
    internal static IReadOnlyList<NativeMissionDestination> Destinations(AccountState account,INativeMissionWorld world,SystemEconomy here,ulong docked,NativeBoardBudget? budget=null,NativeBoardSystems? rows=null,Func<ulong,bool>? locked=null)
    {
        var systems=new List<SystemEconomy>{here};
        // The table's home (a pinned official id need not encode it; for every other id it equals FactionIdentity.HomeSystem(id)).
        var homes=(world.Factions(here.Address)??[]).Select(faction=>faction.HomeSystem);
        // Unknown or distant systems are skipped before the bound, so the bound counts only usable systems.
        foreach(var address in homes.Concat(account.NativeSave!.Snapshot.Vessels.Select(ship=>ship.Location.Address&FactionIdentity.SystemMask)).Distinct().Take(256))
        {
            if(systems.Count>=MaximumDestinationSystems)break;
            if(address==0||address==(here.Address&FactionIdentity.SystemMask)||systems.Any(value=>value.Address==address)||locked?.Invoke(address)==true)continue;
            // A candidate the neighbour index puts beyond the bound is not read from the pack (EVIDENCE 2026-11-05, Leesti: the three far candidates,
            // a 54 ly stored ship and a 111 ly faction home, cost 3.1 s of cold shard loads and none could become a destination).
            if(world.Coordinates(address) is {} known&&here.Coords is {} origin&&Distance(origin,known)>DestinationLy+CandidateMarginLy)continue;
            if(budget?.Allows("destinations",Cold(world,address))==false)continue;
            if(world.System(address) is {} other&&Distance(here,other) is <=DestinationLy and >0)systems.Add(other);
        }
        var output=new List<NativeMissionDestination>();
        foreach(var system in systems)output.AddRange(SystemDestinations(world,here,system,docked));
        // Top-up: the nearest populated systems, after every system above (whose destinations and order are unchanged).
        if(systems.Count<MaximumDestinationSystems&&here.Coords is {} point)
        {
            var probes=0;var loads=0;var shards=systems.Select(value=>EconomyPack.ShardKey(value.Address)).ToHashSet();
            foreach(var near in world.Neighbours(here.Address,point,DestinationLy,MaximumNeighbours))
            {
                if(systems.Count>=MaximumDestinationSystems||probes>=MaximumNeighbourProbes)break;
                if(systems.Any(value=>value.Address==near.System)||locked?.Invoke(near.System)==true)continue;
                if(!shards.Contains(EconomyPack.ShardKey(near.System)))
                {
                    if(loads>=MaximumNeighbourShardLoads)continue;
                    loads++;shards.Add(EconomyPack.ShardKey(near.System));
                }
                probes++;
                if(budget?.Allows("destinations",Cold(world,near.System))==false)continue;
                if(Usable(world,here,near.System,docked) is not var (other,list))continue;
                systems.Add(other);output.AddRange(list);
            }
        }
        rows?.Remember(systems);
        return output;
    }
    /// <summary>
    /// The landing destinations of an intervention target (NativeInterventionPass): its stations with a mission board and a medium or large pad, never a carrier market (T17),
    /// never the docked one. Null when the target's pack system or document would need a shard parse now (T13: the caller warms it) or it is not another system.
    /// </summary>
    internal static IReadOnlyList<NativeMissionDestination>? TargetDestinations(INativeMissionWorld world,SystemEconomy here,ulong target,ulong docked)
    {
        if(world.SystemCold(target)||world.DocumentCold(target)||world.System(target) is not {} system||Distance(here,system) is not >0)return null;
        return SystemDestinations(world,here,system,docked).Where(NativeMissionHandIn.Possible).ToArray();
    }
    /// <summary>A neighbour system read from the pack within <see cref="DestinationLy"/> (and not the current system) with at least one
    /// destination, else null.</summary>
    private static (SystemEconomy System,IReadOnlyList<NativeMissionDestination> Destinations)? Usable(INativeMissionWorld world,SystemEconomy here,ulong address,ulong docked)
        =>world.System(address) is {} other&&Distance(here,other) is <=DestinationLy and >0&&SystemDestinations(world,here,other,docked) is {Count:>0} list?(other,list):null;
    /// <summary>The destinations of one system: up to 8 named non-carrier markets (never the docked one) in market-id order that the client can
    /// render, each controlled by a non-superpower faction of the system's faction table.</summary>
    private static List<NativeMissionDestination> SystemDestinations(INativeMissionWorld world,SystemEconomy here,SystemEconomy system,ulong docked)
    {
        var output=new List<NativeMissionDestination>();
        var factions=world.Factions(system.Address);if(factions is null)return output;
        foreach(var market in system.Markets.Where(value=>value.MarketId!=docked&&!value.IsFleetCarrier&&value.Name.Length is >0 and <=128).OrderBy(value=>value.MarketId))
        {
            if(output.Count>=8)break;
            // An engineer workshop has no mission board: a mission sent there could never be handed in (owner report, v58).
            if(!world.MissionStation(market.MarketId))continue;
            if(!MissionUsable(world,system.Address,market))
            {
                OfflineDiagnostics.Current?.Write("debug","missions","mission.destination.unrenderable","Mission destination skipped: the client cannot render it from served data.",
                    new Dictionary<string,string?>{["system"]=system.Address.ToString(),["market"]=market.MarketId.ToString()});
                continue;
            }
            if(factions.FirstOrDefault(value=>value.Name==market.ControllingFaction&&!FactionIdentity.IsSuperpower(value.Id)) is {} faction)
            {
                var settlement=StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType=="onFootSettlement";
                // A placed settlement also carries its bodysiteId and body (the settlement families target it on foot); other markets none.
                var site=settlement?world.PlacedBodySite(system.Address,market):null;var body=site is null?null:world.SurfaceSite(system.Address,market);
                var served=site is null?null:world.ServedSettlement(system.Address,market.MarketId);
                if(served is {MissionTarget:false})continue;
                output.Add(new(market.MarketId,market.Name,Math.Max(0,market.Distance),system.Address,system.Name,Distance(here,system)??0,faction,
                    system.Factions.FirstOrDefault(value=>value.Name==faction.Name)?.State??"",market.IsSurface,settlement,
                    body is null?0:site!.Value,body?.BodyName??"",body?.BodyId??0,market.Type,system.Factions.FirstOrDefault(value=>value.Name==faction.Name)?.Government??"",market.PrimaryEconomy,
                    world.OwnColony(system.Address,market.MarketId,faction.Name),
                    market.Pads.Large>0?3:market.Pads.Medium>0?2:market.Pads.Small>0?1:0,
                    // A station without a mission board stays a target (massacre, settlements) but is never a landing hand-in (NativeMissionHandIn).
                    NativeMissionHandIn.Board(market),served?.BgsState??"",served?.CsmState??"",Concourse:market.HasService("Social Space")));
            }
        }
        return output;
    }
    /// <summary>
    /// Test mode (<see cref="NativeMissionTestMode.Destinations"/>): the destinations of the nearest neighbour system that yields one (target) and of
    /// the nearest one within <see cref="DestinationLy"/> whose pack faction table lists an Anarchy faction (pirate target), each null when none
    /// qualifies within <see cref="MaximumNeighbourProbes"/> pack reads; both null without a neighbour source. Pirate candidates are the neighbours
    /// with the Anarchy hint and those already read for the target (a non-controlling Anarchy faction homed elsewhere gives no hint).
    /// <para>POLICY (owner decision 2026-11-03): only neighbours in <paramref name="shards"/>, the economy-pack shards the board already reads (this
    /// system's and its normal destinations'), the same rule as the normal top-up: a populated-bubble shard costs about 1.5 GB of heap and seconds
    /// per EconomyPack instance, past the game PC's per-process budget. So "nearest" is the nearest in those shards (Leesti: Diso, 2.57 ly, not
    /// CD-34 9020 at 1.87 ly in shard 973). Neighbours that all lie in other shards give no target (logged "missions/testmode.no-loaded-neighbour");
    /// the board then keeps the normal-list behaviour.</para>
    /// </summary>
    internal static (IReadOnlyList<NativeMissionDestination>? Target,IReadOnlyList<NativeMissionDestination>? Pirate) NearestTargets(INativeMissionWorld world,SystemEconomy here,ulong docked,
        IReadOnlySet<int> shards,NativeBoardBudget? budget=null,Func<ulong,bool>? locked=null)
    {
        if(here.Coords is not {} point)return (null,null);
        var all=world.Neighbours(here.Address,point,DestinationLy,MaximumNeighbours);
        if(locked is not null)all=all.Where(value=>!locked(value.System)).ToArray();
        if(all.Count==0)return (null,null);
        var neighbours=all.Where(value=>shards.Contains(EconomyPack.ShardKey(value.System))).ToArray();
        if(neighbours.Length==0)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-loaded-neighbour",
                "No neighbour system lies in a pack shard this board already reads: the target-system families keep the normal destinations.",
                new Dictionary<string,string?>{["system"]=here.Address.ToString(CultureInfo.InvariantCulture),["neighbours"]=all.Count.ToString(CultureInfo.InvariantCulture)});
            return (null,null);
        }
        IReadOnlyList<NativeMissionDestination>? target=null,pirate=null;
        var read=new HashSet<ulong>();
        foreach(var near in neighbours)
        {
            if(target is not null||read.Count>=MaximumNeighbourProbes)break;
            if(budget?.Allows("testTargets",Cold(world,near.System))==false)continue;
            read.Add(near.System);target=Usable(world,here,near.System,docked)?.Destinations;
        }
        var probes=0;
        foreach(var near in neighbours.Where(value=>value.AnarchyHint||read.Contains(value.System)))
        {
            if(pirate is not null||probes>=MaximumNeighbourProbes)break;
            if(budget?.Allows("testTargets",Cold(world,near.System))==false)continue;
            probes++;
            if(world.System(near.System)?.Factions.Any(faction=>NativeMissionFamily.Government(faction.Government)=="Anarchy")==true)pirate=Usable(world,here,near.System,docked)?.Destinations;
        }
        return (target,pirate);
    }
    /// <summary>Whether <paramref name="locked"/> (<see cref="INativeMissionWorld.PermitLock"/>) keeps the commander out of <paramref name="target"/>: never the system they are in,
    /// nor an offer without a target system.</summary>
    private static bool Locked(Func<ulong,bool>? locked,ulong here,ulong target)=>locked is not null&&target!=0&&(target&FactionIdentity.SystemMask)!=(here&FactionIdentity.SystemMask)&&locked(target&FactionIdentity.SystemMask);
    /// <summary>Whether <paramref name="offer"/> sends the commander to a system they may not enter: its destination, its alternate or a sightseeing stop.</summary>
    private static bool Locked(Func<ulong,bool>? locked,ulong here,NativeMissionOffer offer)=>locked is not null
        &&(Locked(locked,here,offer.DestinationSystem)||Locked(locked,here,offer.AltSystem)||offer.Stops?.Any(stop=>Locked(locked,here,stop.System))==true);
    /// <summary>A destination candidate's read (its pack system, then its served document's faction table and placements) may parse a shard.</summary>
    private static bool Cold(INativeMissionWorld world,ulong system)=>world.SystemCold(system)||world.DocumentCold(system);
    private static double Distance((double X,double Y,double Z) p,(double X,double Y,double Z) q)=>Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y)+(p.Z-q.Z)*(p.Z-q.Z));
    /// <summary>The world-derived inputs of one board (<see cref="WorldInputs"/>): destinations, the test-mode plan, and the reads of the families that
    /// confirm targets in served documents (sightseeing stops, megaship targets, the board system's war pairs; each null when no such family is enabled).</summary>
    internal sealed record BoardInputs(IReadOnlyList<NativeMissionDestination> Destinations,NativeMissionTestMode.Plan? Plan,IReadOnlyList<NativeTouristStop>? TouristStops,
        IReadOnlyList<NativeMegaship>? Megaships,IReadOnlyList<NativeMissionWar>? Conflicts,NativeBoardSystems Systems);
    /// <summary>
    /// The world-derived inputs of a board (<see cref="Generate"/>): its destinations, in test mode the near-destination plan, and the sightseeing
    /// stops, megaship targets and war pairs of the enabled families. Every pack, starsystem-document and placement read of a board build happens
    /// here (cold: seconds of shard loads and document builds), and the warm-up (<see cref="Warm"/>) calls this very function, so it caches every one
    /// of them (TEST 2026-11-19: the sightseeing stops were read outside it and outside the warm-up, 52.8 s cold). It draws nothing and changes nothing
    /// in the account. Callers hold the store transaction (the starsystem catalog is serialized by it).
    /// </summary>
    /// <param name="budget">The board build's read budget (<see cref="NativeBoardBudget"/>; destinations first, then the test targets, megaships and
    /// stops; the warm-up has its own); null: every read is made.</param>
    internal static BoardInputs WorldInputs(AccountState account,INativeMissionWorld world,SystemEconomy economy,ulong system,ulong market,NativeMissionTestMode test,
        NativeMissionGate gate,NativeBoardBudget? budget=null,Func<ulong,bool>? locked=null)
    {
        var rows=new NativeBoardSystems(world,budget);
        var destinations=Destinations(account,world,economy,market,budget,rows,locked);
        var enabled=NativeMissionFamilies.Enabled(gate).ToArray();
        // The skimmer massacre's settlement levels (their served documents' gameplay member), only when that family is enabled: the normal destinations,
        // then the test-mode target lists, before the plan is drawn from them (the plan keeps the same destinations, now with their level).
        var levels=enabled.Any(family=>family is NativeMassacreSkimmerFamily);
        if(levels)destinations=NativeMassacreSkimmerFamily.WithLevels(world,destinations,budget);
        var nearest=test.Enabled&&!test.TargetsHere?NearestTargets(world,economy,market,
            destinations.Select(value=>EconomyPack.ShardKey(value.System)).Append(EconomyPack.ShardKey(system)).ToHashSet(),budget,locked):default;
        if(levels)nearest=(nearest.Target is null?null:NativeMassacreSkimmerFamily.WithLevels(world,nearest.Target,budget),
            nearest.Pirate is null?null:NativeMassacreSkimmerFamily.WithLevels(world,nearest.Pirate,budget));
        var plan=test.Enabled?test.Destinations(destinations,system,rows.Read,nearest):null;
        // The megaship targets (space-sites megaships near the giver, confirmed in their served documents), only when a megaship family is enabled.
        var megaships=enabled.OfType<NativeMegashipFamily>().ToArray() is {Length:>0} hunters?NativeMegashipFamily.Targets(world,economy,hunters,test.TargetsHere,budget):null;
        // The board system's active war pairs (its served document's conflictDetails), only when a war massacre family is enabled.
        var conflicts=enabled.Any(ReadsConflicts)?NativeMassacreConflictFamily.Conflicts(world,system):null;
        // The sightseeing stop candidates (served tourist beacons near the giver), only when a sightseeing family is enabled.
        var stops=enabled.Any(family=>family is NativeSightseeingFamily)?NativeSightseeingFamily.Candidates(world,economy,budget):null;
        if(locked is not null)
        {
            megaships=megaships?.Where(value=>!Locked(locked,system,value.System)).ToArray();
            stops=stops?.Where(value=>!Locked(locked,system,value.System)).ToArray();
        }
        return new(destinations,plan,stops,megaships,conflicts,rows);
    }
    /// <summary>Only the market pack supplies these systems. The warm-up can read them outside the store before the route draws.</summary>
    internal static IReadOnlyList<ulong> PreloadPassengerSystems(INativeMissionWorld world,SystemEconomy here,NativeMissionTestMode test,NativeMissionGate gate)
    {
        if(test.Enabled||world.PassengerRoutes is not {} options)return [];
        var families=NativeMissionFamilies.Enabled(gate).OfType<NativePassengerFamily>().Where(family=>family.UsesRoutes).Select(family=>family.Key).ToHashSet();
        return families.Count==0?[]:NativePassengerRouteBoard.HubSystems(options.Table,here,families);
    }
    /// <summary>
    /// The pack systems the board of a giver in <paramref name="here"/> reads beyond its destinations (sightseeing stop systems, megaship target systems),
    /// grouped by pack shard, for the warm-up's preload: read outside the store (EconomyPack locks itself), so the documents <see cref="Warm"/> then builds
    /// inside it find their systems parsed. No document read, no draw. Empty when no such family is enabled.
    /// </summary>
    internal static IReadOnlyList<ulong> PreloadSystems(INativeMissionWorld world,SystemEconomy here,NativeMissionTestMode test,NativeMissionGate? gate=null)
    {
        var enabled=NativeMissionFamilies.Enabled(gate??NativeMissionGate.Committed).ToArray();
        var output=new List<ulong>();
        if(enabled.OfType<NativeMegashipFamily>().ToArray() is {Length:>0} hunters)
            output.AddRange(NativeMegashipFamily.TargetSystems(world,here,hunters,test.TargetsHere).Select(group=>group.Key&FactionIdentity.SystemMask));
        if(enabled.Any(family=>family is NativeSightseeingFamily)&&(here.Coords??world.Coordinates(here.Address)) is {} origin)
            output.AddRange(NativeSightseeingFamily.ReadSystems(world,here.Address,origin));
        return output.Distinct().OrderBy(EconomyPack.ShardKey).ThenBy(value=>value).ToArray();
    }
    /// <summary>
    /// Board warm-up (<see cref="NativeMissionBoardWarmer"/>): the world reads of the board the commander's next RPC80 would build (their current
    /// system, the docked market, else <paramref name="market"/>: the station whose instance the client entered), results discarded, so that build
    /// finds the pack shards and starsystem documents cached. Draws nothing and changes nothing; the caller holds the store gate. Returns the outcome
    /// for the log.
    /// </summary>
    internal static string Warm(AccountState account,INativeMissionWorld world,ulong market,NativeMissionTestMode test,NativeMissionGate? gate=null)
    {
        if(account.NativeSave is not {} save||save.Profile.CurrentSystem is not (>0 and var system))return "no-commander";
        var docked=NativeTaxiServices.CommanderMarket(save.ExportCurrent(account))??market;
        // The same early exits as Generate: no board is built there, so nothing is read for one.
        if(world.System(system) is not {} economy||economy.Market(docked) is null||world.Factions(system) is null)return "no-market";
        // Bounded too (NativeBoardBudget.WarmLimit): the caller holds the store. A cut warm-up still cached what it read; the board budget covers the rest.
        var budget=new NativeBoardBudget(NativeBoardBudget.WarmLimit);
        WorldInputs(account,world,economy,system,docked,test,gate??NativeMissionGate.Committed,budget,world.PermitLock(account));
        if(budget.Cut)OfflineDiagnostics.Current?.Write("warning","missions","board.warm.cut","The board warm-up ran out of its read budget; the board reads the rest itself (within its own budget).",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["skipped"]=budget.Summary});
        return "warmed";
    }
    private static double? Distance(SystemEconomy a,SystemEconomy b)
    {
        if(a.Address==b.Address)return 0;
        if(a.Coords is not {} p||b.Coords is not {} q)return null;
        return Math.Round(Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y)+(p.Z-q.Z)*(p.Z-q.Z)),6);
    }

    /// <summary>Offer key BlobB: the captured Payload XML (ranks from the imported profile, else 0). The accept must echo it exactly.</summary>
    private static string Payload(AccountState account,NativeMissionOffer offer)
    {
        var text=new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<Payload>\r\n");
        text.Append(CultureInfo.InvariantCulture,$"\t<hashString>{offer.Hash}</hashString>\r\n");
        // Captured: the commander's own ranks (official payloads carried the real combat/trade ranks); 0 without an imported profile.
        foreach(var (rank,source) in new[]{("playerCombatRank","combat"),("playerTradeRank","trade"),("playerExplorationRank","explore"),("playerEmpireRank","empire"),("playerFederationRank","federation")})
            text.Append(CultureInfo.InvariantCulture,$"\t<{rank}>{NativeProfileImport.Rank(account,source)}</{rank}>\r\n");
        text.Append(CultureInfo.InvariantCulture,$"\t<playerIsFounder>false</playerIsFounder>\r\n\t<missionMarketID>{offer.GiverMarket}</missionMarketID>\r\n\t<missionSystemAddress>{offer.GiverSystem}</missionSystemAddress>\r\n\t<reputations>\r\n");
        foreach(var (id,value) in NativeReputationServices.OfferReputations(account,offer.GiverFaction).OrderBy(value=>value.FactionId))
            text.Append(CultureInfo.InvariantCulture,$"\t\t<commanderReputation>\r\n\t\t\t<factionID>{id}</factionID>\r\n\t\t\t<reputation>{value.ToString("F6",CultureInfo.InvariantCulture)}</reputation>\r\n\t\t</commanderReputation>\r\n");
        return text.Append("\t</reputations>\r\n</Payload>\r\n").ToString();
    }

    private static EdServerMissionOffer Offer(NativeMissionOffer offer,string blobA,uint total,long now)
    {
        var family=NativeMissionFamilies.Find(offer.Family)??throw new InvalidDataException("Mission family is not supported.");
        return new()
        {
            Template=NativeMissionTextProbe.Template(family,offer),Variant=NativeMissionTextProbe.Template(family,offer),Template2=NativeMissionTextProbe.Template(family,offer),
            Variables=NativeMissionTextProbe.Variables(family,offer),Category=family.CategoryOf(offer),
            TemplateId=family.TemplateId,TimeLimit=family.OfferTimeLimit(offer,now),Params=NativeMissionNoRepRequirement.Served(NativeMissionPads.Apply(family,offer,NativeMissionTextProbe.OfferParams(family,offer))),U24=family.OfferLook(offer).U24,U28=family.OfferLook(offer).U28,
            Key=new(blobA,offer.Payload,offer.Token,offer.KeyId),GiverFaction=offer.GiverFaction,Hash=offer.Hash,Total=total,ShortName=family.ShortName,
            SD8=family.OfferType,
        };
    }

    /// <summary>
    /// OWNER RULE (maintainer 2026-11-11: in the official game, once a mission to a settlement is accepted, every other offer to that settlement turns grey
    /// and cannot be accepted): a settlement offer (a body site with a named settlement body) whose site is the site of a mission the commander
    /// holds is refused at accept (RPC84 MissionNotAvailable, the shape of every other unavailable offer). It stays listed unchanged: EVIDENCE
    /// (private sessions 2026-10-31, 10 accepts): the official on-foot board queries after an accept still listed 47 offers to settlements the
    /// commander had just taken missions for, with offer records of the same shape as any other (U24, U28, H2C, BBC, UD0 all 0), and on 2026-11-10
    /// no board query followed the accept at all; so the client greys them from its own active missions. None of the 10 accepts named a held
    /// settlement, so the official accept reply to one is unknown; the refusal here is a safety net. A held mission whose failure
    /// penalty was applied (failed, waiting for its failure to be shown or abandoned) no longer holds its site; a retired one still does. A mission
    /// leaves the ledger at its turn-in. Offers whose site is only a seed (the abandoned-crash salvage) name no settlement body and are not guarded.
    /// One RPC145 encounter per settlement (LocalScenarioAuthority) relies on this.
    /// </summary>
    /// <summary>
    /// False for an offer whose surface destination (port or settlement) the client can no longer render: its placement was withheld after the
    /// board was built (development: a settlement whose own body is missing from the client's tree). Such an offer is not served; the
    /// board itself is unchanged. Orbital destinations, unknown markets and offers without a destination are kept. <paramref name="cache"/> holds
    /// the answers of one query.
    /// </summary>
    internal static bool DestinationRenderable(INativeMissionWorld world,NativeMissionOffer offer,Dictionary<(ulong,ulong),bool>? cache=null)
    {
        bool Usable(ulong system,ulong marketId)
        {
            if(system==0||marketId==0)return true;
            var key=(system,marketId);
            if(cache?.TryGetValue(key,out var known)==true)return known;
            // A market the surface cut left out (Economy.SurfaceCut) is not unknown: it is no longer served (POLICY: as a withheld site).
            var result=world.System(system)?.Market(marketId) is not {} market?!CutMarket(world,system,marketId):MissionUsable(world,system,market);
            if(cache is not null)cache[key]=result;
            return result;
        }
        // Every market an offer names: destination (and its settlement site), the redirect/alternative leg, the war fallbacks and the giver.
        return Usable(offer.DestinationSystem,offer.DestinationMarket)&&Usable(offer.AltSystem,offer.AltMarket)&&Usable(offer.GiverSystem,offer.GiverMarket)
            &&(offer.WarFallbacks??[]).All(fallback=>Usable(fallback.System,fallback.Market));
    }
    /// <summary>
    /// The one predicate every mission generator uses for a market in any role (destination, target, giver, kill site, pickup, hub, return leg):
    /// an orbital market always; a surface port, settlement or installation only while the client renders it from served data (it has a body
    /// site that is not withheld). OWNER RULE (maintainer, 2026-11-19): a withheld settlement is never chosen by mission generation, not just hidden.
    /// </summary>
    internal static bool MissionUsable(INativeMissionWorld world,ulong system,EconomyMarket market)=>world.Renderable(system,market);
    /// <summary>True when the surface cut (Economy.SurfaceCut) removes <paramref name="marketId"/>: a pure function of the rule and the uncut market.</summary>
    internal static bool CutMarket(INativeMissionWorld world,ulong system,ulong marketId)
        =>system!=0&&marketId!=0&&Economy.SurfaceCut.Current is {} rule&&rule.Cuts(system)&&rule.CutsMarket(system,world.UncutMarket(system,marketId));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> warnedWithheld=new();
    /// <summary>
    /// One warning per accepted mission (per process) whose surface destination is no longer rendered, or whose landing hand-in has no mission board
    /// (<see cref="NativeMissionHandIn.Served"/>): nothing is cancelled, the owner is told which missions to abandon (development; TEST
    /// 2026-11-18: Romero Deposits and Lagrange Drilling Platform in Herfang). POLICY (surface cut, owner 2026-11-29): a mission naming a market the
    /// surface cut left out (Economy.SurfaceCut) is handled the same way: kept in the ledger untouched (switching the cut off serves it again), never
    /// offered again, warned once as missions.destination.cut; the commander abandons it in game.
    /// </summary>
    private static void WarnWithheldDestinations(NativeMissionLedger ledger,INativeMissionWorld world)
    {
        foreach(var mission in ledger.Active)
        {
            if(warnedWithheld.ContainsKey(mission.MissionId))continue;
            bool renderable,board;
            try
            {
                renderable=DestinationRenderable(world,mission.Offer);
                board=NativeMissionFamilies.Find(mission.Offer.Family) is not {} family||NativeMissionHandIn.Served(world,family,mission.Offer);
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){continue;}
            if(renderable&&board||warnedWithheld.Count>=4096||!warnedWithheld.TryAdd(mission.MissionId,0))continue;
            // TEST 2026-11-20: a passenger mission accepted before the mission-board rule (NativeMissionHandIn) named Haber's Inheritance (Kuanes), which has none.
            var cut=!renderable&&new[]{(mission.Offer.DestinationSystem,mission.Offer.DestinationMarket),(mission.Offer.AltSystem,mission.Offer.AltMarket),
                (mission.Offer.GiverSystem,mission.Offer.GiverMarket)}.Any(pair=>CutMarket(world,pair.Item1,pair.Item2));
            OfflineDiagnostics.Current?.Write("warning","missions",renderable?"missions.destination.no-board":cut?"missions.destination.cut":"missions.destination.withheld",
                renderable?"An accepted mission's hand-in station has no mission board, so it cannot be handed in there; the mission is kept, abandon it in game."
                    :cut?"An accepted mission names a surface market the surface cut leaves out (no system key, not on the keep-list); the mission is kept, abandon it in game."
                    :"An accepted mission's surface destination is no longer served (its placement was withheld); the mission is kept, abandon it in game.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                    ["system"]=mission.Offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),["market"]=mission.Offer.DestinationMarket.ToString(CultureInfo.InvariantCulture),
                    ["destination"]=mission.Offer.DestinationMarketName});
        }
    }

    internal static bool HoldsSettlement(NativeMissionLedger ledger,NativeMissionOffer offer)
    {
        if(!SettlementOffer(offer))return false;
        foreach(var mission in ledger.Active)
        {
            if(mission.Offer.SettlementSite!=offer.SettlementSite||!SettlementOffer(mission.Offer))continue;
            if(NativeMissionFamilies.Find(mission.Offer.Family) is {} family&&family.PenaltyApplied(mission)&&!family.Retired(mission))continue;
            return true;
        }
        return false;
    }
    private static bool SettlementOffer(NativeMissionOffer offer)=>offer.SettlementSite!=0&&offer.SettlementBody.Length>0;
    // Recheck unaccepted offers against the served location, including after an outbreak or the start of a war.
    // A secured settlement can be open even when its owner is at war. Do not infer availability from faction state.
    private static bool SettlementAvailable(INativeMissionWorld world,NativeMissionOffer offer,NativeMissionFamily family)
    {
        if(!SettlementOffer(offer)||offer.DestinationMarket==0)return true;
        var site=world.ServedSettlement(offer.DestinationSystem,offer.DestinationMarket);
        if(site is null)return true;
        if(!site.MissionTarget)return false;
        return family switch
        {
            NativeOnFootSettlementFamily settlement=>site.Offline==settlement.TargetsOfflineSettlement,
            NativeNpcContactFamily or NativeOnFootMassacreFamily=>!site.Offline,
            _=>true
        };
    }

    // ---------------------------------------------------------------- accept (RPC83 -> RPC84)
    private static EdServerMissionWire Accept(AccountState account,NativeMissionLedger ledger,EdServerMissionAccept accept,INativeMissionWorld world,long now,Func<int,byte[]> random,NativeMissionGate gate,bool dead,NativeRankPolicy ranks)
    {
        // Where the commander is (NativeTaxiServices.CommanderMarket: the market a taxi ride left them at, else the ship's berth), as the board lists it.
        var save=Current(account);var docked=NativeTaxiServices.CommanderMarket(save);
        EdServerMissionWire Refuse(string reason)=>EdServerMissionBoardCodec.WriteAcceptResult(new(){Correlation=accept.Correlation,Error=reason,Market=docked??0});
        if(dead)return Refuse("MissionNotAvailable");
        // Ship-board families are accepted from the ship listener only; on-foot families (concourse terminal) from any player listener (EVIDENCE: both
        // official on-foot accepts named the humanoid listener). The location check is the commander's market (a taxi ride may have left the ship
        // elsewhere); a ship-board family also needs the ship berthed there (its accept may use the hold or the cabins).
        var player=PlayerListener(accept.Listeners);var ship=ShipListener(accept.Listeners);
        NativeMissionBoard? board;ulong market;
        // An NPC offer (its own board, by BlobA) is accepted where the giver stood: in the board's system, on any player listener naming the giver's market
        // (EVIDENCE: the settlement accept named station:<settlement> and the humanoid listener). POLICY: no docked check (the commander may land off the pad).
        if(ledger.NpcBoards.FirstOrDefault(value=>value.BlobA==accept.Key.BlobA.ToString()&&value.System==save.Profile.CurrentSystem) is {} npc)
        {
            if(player is null||!accept.Listeners.Any(value=>value.ToString()==$"station:{npc.Market}"))return Refuse("MissionAcceptLocationInvalid");
            board=npc;market=npc.Market;
        }
        else
        {
            if(docked is not {} at||player is null||!accept.Listeners.Any(value=>value.ToString()==$"station:{at}"))return Refuse("MissionAcceptLocationInvalid");
            board=ledger.Board;market=at;
            if(board is null||board.Market!=market||board.System!=save.Profile.CurrentSystem||accept.Key.BlobA.ToString()!=board.BlobA)board=null;
        }
        var offer=board?.Offers.FirstOrDefault(value=>value.KeyId==accept.Key.Id&&value.Token==accept.Key.Token.ToString()&&value.Payload==accept.Key.BlobB.ToString());
        if(offer is null||offer.Expiry<=now||offer.ListedUntil!=0&&offer.ListedUntil<=now)return Refuse("MissionNotAvailable");
        var family=NativeMissionFamilies.Find(offer.Family);
        if(family is null||!gate.Enabled(family))return Refuse("MissionNotAvailable");
        if(!NativeNavyPromotions.Listed(account,ranks,gate,family,offer))return Refuse("MissionNotAvailable");
        if(!SettlementAvailable(world,offer,family)||(family is NativeMassacreConflictFamily||offer.ConflictType is not null)
            &&!NativeMassacreConflictFamily.Current(offer,NativeMassacreConflictFamily.Conflicts(world,board!.System)))
            return Refuse("MissionNotAvailable");
        var accepting=family.OnFootBoard||family.NpcGiver?player:ship;
        if(accepting is null||ShipBoard(family)&&DockedMarket(save)!=market)return Refuse("MissionAcceptLocationInvalid");
        if(ledger.Active.Count>=MaximumActive)return Refuse("MissionLimitReached");
        // An intervention offer is accepted only while its intervention takes points and below the held cap (T7, T11).
        if(offer.Intervention is {} intervention&&(world.Interventions?.Listed(intervention)!=true||NativeInterventionMissions.HeldCapReached(account)))return Refuse("MissionNotAvailable");
        if(HoldsSettlement(ledger,offer))
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","accept.settlement-held",
                "A second mission to a settlement the commander already holds a mission for is refused.",new Dictionary<string,string?>{["family"]=family.Key});
            return Refuse("MissionNotAvailable");
        }
        var id=ledger.LastMissionId<FirstMissionId?FirstMissionId:checked(ledger.LastMissionId+1);
        var mission=new NativeMission{MissionId=id,Accepted=now,Secret=Convert.ToHexString(random(16)),ObjectiveToken=Convert.ToHexString(random(4)).ToLowerInvariant(),Offer=offer};
        if(family.Accepting(account,ledger,mission,accept,now) is {} refusal)return Refuse(refusal);
        board!.Offers.Remove(offer);ledger.LastMissionId=id;ledger.Active.Add(mission);
        // An immediate abandon can remove the held mission before any board query sees it.
        if(NativeNavyPromotions.IsPromotion(family))board.PromotionSignature=null;
        if(!family.PaidService)NativeCommanderStatistics.MissionAccepted(account,family);
        NativeReputationServices.Met(account,offer.GiverFaction);
        RevealDestination(account,offer,world,now);
        var entries=family.AcceptEntries(account,ledger);var elements=family.AcceptElements(mission);var backpack=family.AcceptBackpack(mission);
        // LOCAL POLICY: a mission whose replies would not all fit one local call with the microresource records leaves them out for its whole life.
        var lawAndDisorder=NativeContentBuild.LawAndDisorder(account);
        if(!RewardsFit(family,mission,accepting,now,lawAndDisorder))
        {
            mission.CompactRewards=true;
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","reply.compact","A mission's objectives leave out the microresource records to fit one call.",
                new Dictionary<string,string?>{["family"]=family.Key});
        }
        EdServerMissionAcceptResult Result(bool wholeLocker)
        {
            var listeners=new List<EdServerMissionListenerObjectives>();
            foreach(var kind in family.AcceptListeners)
            {
                var name=kind==NativeMissionListener.Ship?accepting:$"station:{offer.GiverMarket}";
                listeners.Add(new(name,CurrentObjectives(family,mission,kind,name,now).Select(spec=>Objective(family,mission,spec,name,lawAndDisorder)).ToArray()));
            }
            return new()
            {
                Correlation=accept.Correlation,Listeners=listeners,Variables=NativeMissionTextProbe.Variables(family,offer),Success=true,MissionId=id,Market=market,
                Entries=entries,Elements=elements,S18=wholeLocker?family.AcceptLocker(account,mission):family.AcceptLocker(mission),S20=backpack,
            };
        }
        // LOCAL POLICY: the whole ship locker (EVIDENCE: the official s18) is reduced to the mission's own rows when the reply would not fit one local call.
        return Fit(()=>EdServerMissionBoardCodec.WriteAcceptResult(Result(true)),()=>EdServerMissionBoardCodec.WriteAcceptResult(Result(false)));
    }
    /// <summary>
    /// LOCAL POLICY: the local transport carries one call of at most <see cref="EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits"/> bits (2^18, the shared admission bound); the
    /// official server sent larger mission replies (RPC84/86/87 up to 205079 bits). A reply that does not fit is written again by each smaller form in turn;
    /// the last form is returned as it is (Handle refuses it when it still does not fit). The microresource records are decided per mission at accept.
    /// </summary>
    private static EdServerMissionWire Fit(params Func<EdServerMissionWire>[] forms)
    {
        for(var index=0;index<forms.Length-1;index++)
        {
            var wire=forms[index]();
            if(wire.PayloadBits<=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits)return wire;
            wire.Dispose();
        }
        return forms[^1]();
    }
    /// <summary>
    /// LOCAL POLICY (player design rule): accepting a mission whose destination is a placed surface site (settlement, planetary port or surface
    /// installation) makes that site known to the commander (<see cref="NativeKnownBodySitesLedger"/>, served as discoveredBodySites). Runs inside
    /// the accept transaction, so the site is known exactly when the mission is.
    /// </summary>
    internal static bool RevealDestination(AccountState account,NativeMissionOffer offer,INativeMissionWorld world,long now)
    {
        if(offer.DestinationSystem is 0 or >NativeKnownBodySitesLedger.SystemMask||offer.DestinationMarket==0)return false;
        if(world.System(offer.DestinationSystem)?.Markets.FirstOrDefault(value=>value.MarketId==offer.DestinationMarket) is not {} market)return false;
        return world.PlacedBodySite(offer.DestinationSystem,market) is {} site&&account.NativeKnownBodySites.Reveal(offer.DestinationSystem,[site],now);
    }
    /// <summary>A ship-board family (mission board or passenger lounge, not the concourse terminal or an NPC giver): its accept and turn-in may use the
    /// current ship's hold or cabins, so they need the ship berthed at the market, not only the commander there.</summary>
    private static bool ShipBoard(NativeMissionFamily family)=>!family.OnFootBoard&&!family.NpcGiver;
    private static string? ShipListener(IReadOnlyList<EdServerMissionText> listeners)=>OnePlayerListener(listeners,value=>value.StartsWith("localplayer_ship:",StringComparison.Ordinal));
    /// <summary>
    /// The commander's own listeners: ship, on foot (humanoid) and SRV (vehicle). CONFIRMED (official 2026-10-26, planetary scan run): after a
    /// disembark or SRV launch the client asks RPC89 for "localplayer_humanoid:&lt;cmdr&gt;:&lt;system&gt;" or
    /// "localplayer_vehicle:&lt;cmdr&gt;:Vehicle:&lt;system&gt;", and the official RPC90 lists every mission's ship objectives there (a courier's panel and
    /// timers too, byte-identical to its ship map); RPC85 then arrives on that listener and RPC86 answers on it. The listener the commander just left
    /// is asked as "inactivelocalplayer_…" and gets an empty map. Accept is ship-only for ship-board families; on-foot families
    /// (<see cref="NativeMissionFamily.OnFootBoard"/>) are accepted from the humanoid listener too (EVIDENCE: two official concourse accepts, 2026-10-31).
    /// </summary>
    internal static readonly string[] PlayerListenerPrefixes=["localplayer_ship:","localplayer_humanoid:","localplayer_vehicle:"];
    internal static bool IsPlayerListener(string listener)=>PlayerListenerPrefixes.Any(prefix=>listener.StartsWith(prefix,StringComparison.Ordinal));
    private static string? PlayerListener(IReadOnlyList<EdServerMissionText> listeners)=>OnePlayerListener(listeners,IsPlayerListener);
    private static string? OnePlayerListener(IReadOnlyList<EdServerMissionText> listeners,Func<string,bool> kind)
    {
        var players=listeners.Select(value=>value.ToString()).Where(kind).ToArray();
        return players.Length==1&&players[0].Length<=256&&!players[0].Any(c=>c is '"' or '<' or '>' or '&'||char.IsControl(c))?players[0]:null;
    }
    /// <summary>Whether <paramref name="spec"/> is sent to <paramref name="listener"/> now: the family's own rule (<see cref="NativeMissionFamily.Issued(NativeMission,NativeMissionObjectiveSpec,long,string)"/>),
    /// then the server-wide safety layer (<see cref="NativeMissionObjectiveGuard"/>: classes known per listener kind; e.g. <c>PlayerArrivedInSystem2</c> is
    /// never sent on foot or in the SRV, TEST 2026-11-20 crashes). Every RPC84, RPC86 and RPC90 objective list goes through here; a guarded objective is
    /// left out and logged (missions / reply.unsafe-dropped).</summary>
    internal static bool IssuedTo(NativeMissionFamily family,NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)
    {
        // The shared failure chain is always issued (a family's own issue rules know nothing of it).
        if(!NativeMissionFailureChain.Owns(spec)&&!family.Issued(mission,spec,now,listener))return false;
        // A scan that missed the cargo (NativeSmuggleEvasion): the scan objective rests for the quiet window, so the client cannot fire it again at once.
        if(NativeSmuggleEvasion.Applies(spec)&&now<mission.ScanQuietUntil)return false;
        if(NativeMissionObjectiveGuard.Allowed(spec.Class,listener))return true;
        NativeMissionObjectiveGuard.Dropped(mission,spec,listener);
        return false;
    }
    /// <summary>The objectives of the mission's current state for one listener kind that are issued to that listener now.</summary>
    private static IEnumerable<NativeMissionObjectiveSpec> CurrentObjectives(NativeMissionFamily family,NativeMission mission,NativeMissionListener kind,string listener,long now)=>
        family.Graph.Where(spec=>spec.State==mission.State&&spec.Listener==kind&&IssuedTo(family,mission,spec,now,listener));
    /// <param name="lawAndDisorder">The receiving client is 4.5 (<see cref="NativeContentBuild"/>): the kill objectives take its layout (<see cref="NativeKillObjectives"/>).</param>
    internal static EdServerMissionObjective Objective(NativeMissionFamily family,NativeMission mission,NativeMissionObjectiveSpec spec,string listener,bool lawAndDisorder,bool killReply=false)
    {
        // A compact mission's objectives never carry the microresource records (decided at accept, CompactRewards).
        using var compact=mission.CompactRewards?NativeOnFootRewards.Compact():null;
        var data=NativeMissionFailureChain.Owns(spec)?NativeMissionFailureChain.Payload(family,mission,spec)
            :killReply&&family is NativeMassacreFamily hunt&&hunt.WingHunt(mission.Offer)&&spec.Class==NativeMassacreFamily.Traffic
                ?hunt.BuildObjective(mission,spec,listener,true):family.Objective(mission,spec,listener);
        return new(Key(family,mission,spec,listener),spec.Index,spec.Class,lawAndDisorder?NativeKillObjectives.For45(family,mission,spec,data):data);
    }
    /// <summary>
    /// Whether every state's objectives of a mission with a microresource option fit one local call with the records 42/48 (the decision for
    /// <see cref="NativeMission.CompactRewards"/>, made once at accept): a dry write of each state's RPC86 with every objective of that state on the player
    /// and giver-station listeners (an upper bound: target-system objectives included). The mission state is restored. A state whose payloads cannot be
    /// written is skipped (the real reply fails the same way).
    /// </summary>
    private static bool RewardsFit(NativeMissionFamily family,NativeMission mission,string player,long now,bool lawAndDisorder)
    {
        if(!mission.Offer.Options.Any(option=>option.Microresource.Length>0))return true;
        var saved=mission.State;
        try
        {
            foreach(var state in family.Objectives.Select(spec=>spec.State).Distinct())
            {
                mission.State=state;
                List<EdServerMissionListenerObjectives> listeners;
                try
                {
                    listeners=family.Objectives.Where(spec=>spec.State==state&&spec.Listener!=NativeMissionListener.DestinationStation).GroupBy(spec=>spec.Listener)
                        .Select(group=>{var name=group.Key==NativeMissionListener.Ship?player:$"station:{mission.Offer.GiverMarket}";
                            return new EdServerMissionListenerObjectives(name,group.Select(spec=>Objective(family,mission,spec,name,lawAndDisorder)).ToArray());}).ToList();
                }
                catch(InvalidDataException){continue;}
                // The codec refuses a payload above its own bound (the envelope bound) with ArgumentException: that state does not fit either.
                EdServerMissionWire wire;
                try{wire=EdServerMissionBoardCodec.WriteProgressResult(new(){Correlation=uint.MaxValue,Listeners=listeners,
                    Result=new(){Correlation=uint.MaxValue,H148=2,GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,I08=long.MaxValue}});}
                catch(ArgumentException){return false;}
                using(wire)if(wire.PayloadBits>EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits)return false;
            }
            return true;
        }
        finally{mission.State=saved;}
    }
    private static EdServerMissionKey Key(NativeMissionFamily family,NativeMission mission,NativeMissionObjectiveSpec spec,string listener)=>
        new("",EdServerMissionObjectiveCodec.MissionUpdate(mission.MissionId,family.TemplateId,mission.State,spec.Transition,listener),mission.ObjectiveToken,ObjectiveId(mission,listener,spec.Transition,mission.State));
    /// <summary>POLICY: objective ids derive from the mission secret, so every re-issue of an objective keeps its id (official ids were fresh per issue).
    /// States other than 0 are part of the derivation (state 0 keeps the original listener|transition form).</summary>
    internal static uint ObjectiveId(NativeMission mission,string listener,uint transition,uint state=0)
    {
        var text=listener+"|"+(state==0?"":state.ToString(CultureInfo.InvariantCulture)+"|")+transition.ToString(CultureInfo.InvariantCulture);
        var hash=HMACSHA256.HashData(Convert.FromHexString(mission.Secret),Encoding.UTF8.GetBytes(text));
        var id=BitConverter.ToUInt32(hash);return id==0?1:id;
    }

    // ---------------------------------------------------------------- mission variables (RPC78 -> RPC79)
    /// <summary>POLICY bound of the decompressed RPC79 map (codec map bound, reserving padding). Its compressed reply also obeys the shared call bound.</summary>
    internal const long MaximumVariablesMapBits=EdServerPersistentRecordMapMessageCodec.MaximumMapBytes*8L-64;
    /// <summary>
    /// RPC79: the variables (RPC84 s1, byte-identical) of every mission the commander holds, failed missions awaiting close included
    /// (PROVEN: official login maps). The client resolves the $#...; tokens of the template texts from them after a restart; without a record
    /// the mission list shows the raw tokens. A mission whose family is no longer served is skipped; records past the POLICY size bound are
    /// left out rather than failing the login call.
    /// </summary>
    internal static List<EdServerMissionVariablesRecord> VariablesRecords(NativeMissionLedger ledger)
    {
        var records=new List<EdServerMissionVariablesRecord>();long bits=5+64;
        foreach(var mission in ledger.Active)
        {
            if(NativeMissionFamilies.Find(mission.Offer.Family) is not {} family)continue;
            var record=new EdServerMissionVariablesRecord(mission.MissionId,NativeMissionTextProbe.Variables(family,mission.Offer))
                {Elements=family.AcceptElements(mission)};
            if((bits+=EdServerPersistentRecordMapMessageCodec.RecordBits(record))>MaximumVariablesMapBits)break;
            records.Add(record);
        }
        return records;
    }
    private static EdServerMissionWire VariablesMap(NativeMissionLedger ledger,uint correlation,List<ulong>? delivered=null)
    {
        var records=VariablesRecords(ledger);
        while(true)
        {
            var reply=EdServerPersistentRecordMapMessageCodec.WriteReply(correlation,records);
            if(reply.PayloadBits<=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||records.Count==0){delivered?.AddRange(records.Select(record=>record.MissionId));return reply;}
            reply.Dispose();records.RemoveAt(records.Count-1);
        }
    }

    // ---------------------------------------------------------------- objective record map (RPC89 -> RPC90)
    /// <summary>POLICY bound of the decompressed RPC90 map (the codec's own bound, padding included). The compressed reply is further held to one
    /// call envelope (<see cref="EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits"/>) by <see cref="RecordMap"/>.</summary>
    internal const long MaximumRecordMapBits=EdServerMissionRecordMapCodec.MaximumMapBytes*8L-64;
    /// <summary>
    /// RPC90 for one listener. POLICY: when the compressed map does not fit one call envelope, the most recently accepted missions are left out
    /// (logged) until it does, so the reply is always delivered and the client's RPC89 retry loop ends.
    /// </summary>
    private static EdServerMissionWire RecordMap(NativeMissionLedger ledger,bool lawAndDisorder,(uint Correlation,string Name) request,long now,List<ulong>? delivered=null)
    {
        var records=ObjectiveRecords(ledger,request.Name,now,lawAndDisorder);
        while(true)
        {
            var reply=EdServerMissionRecordMapCodec.WriteReply(request.Correlation,records);
            if(reply.PayloadBits<=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||records.Count==0){delivered?.AddRange(records.Select(record=>record.MissionId));return reply;}
            reply.Dispose();
            var dropped=records[^1];records.RemoveAt(records.Count-1);
            SkippedRecord(ledger.Active.First(mission=>mission.MissionId==dropped.MissionId),request.Name,"call-bound",null);
        }
    }
    /// <summary>
    /// The RPC90 records of one listener: per mission of the current state, the objectives issued to it. The client re-sends RPC89 until it
    /// gets a reply, so one mission never fails the whole map: a mission whose record cannot be built (or would push the map past
    /// <see cref="MaximumRecordMapBits"/>) is logged and left out, and the others are served (POLICY; no official partial map is captured).
    /// </summary>
    internal static List<EdServerMissionRecord> ObjectiveRecords(NativeMissionLedger ledger,string requested,long now,bool lawAndDisorder=false)
    {
        var records=new List<EdServerMissionRecord>();long bits=5+64;
        // Player listeners (ship, on foot, SRV) follow the RPC83 ship-listener rules (they are embedded in the objective XML); an invalid one gets an
        // empty map.
        var name=IsPlayerListener(requested)&&PlayerListener([requested]) is null?"":requested;
        foreach(var mission in name.Length==0?[]:ledger.Active)
        {
            if(NativeMissionFamilies.Find(mission.Offer.Family) is not {} family)continue;
            EdServerMissionRecord record;int recordBits;
            try
            {
                var specs=family.Graph.Where(spec=>spec.State==mission.State&&Matches(spec.Listener,mission,name)&&IssuedTo(family,mission,spec,now,name)).ToArray();
                if(specs.Length==0)continue;
                record=new(mission.MissionId,specs.Select(spec=>Objective(family,mission,spec,name,lawAndDisorder)).ToArray());
                recordBits=EdServerMissionRecordMapCodec.RecordBits(record);
            }
            catch(Exception error)when(error is ArgumentException or InvalidDataException or FormatException or OverflowException)
            {
                SkippedRecord(mission,name,"record-unavailable",error);continue;
            }
            if(bits+recordBits>MaximumRecordMapBits){SkippedRecord(mission,name,"map-bound",null);continue;}
            bits+=recordBits;records.Add(record);
        }
        return records;
    }
    private static void SkippedRecord(NativeMission mission,string listener,string reason,Exception? error)=>
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","record-map.skipped","A mission record was left out of the RPC90 objective map.",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["state"]=mission.State.ToString(CultureInfo.InvariantCulture),["listener"]=listener,["reason"]=reason},error);
    private static bool Matches(NativeMissionListener kind,NativeMission mission,string listener)=>kind switch
    {
        NativeMissionListener.Ship=>IsPlayerListener(listener),
        NativeMissionListener.GiverStation=>listener==$"station:{mission.Offer.GiverMarket}",
        _=>listener==$"station:{mission.Offer.DestinationMarket}",
    };

    // ---------------------------------------------------------------- transitions (RPC85 -> RPC86 / RPC87)
    private static EdServerMissionWire Transition(AccountState account,NativeMissionLedger ledger,EdServerMissionTransition transition,INativeMissionWorld world,long now,bool dead,NativeMercCoinPolicy coins,NativeRankPolicy ranks)
    {
        var match=UpdateKey.Match(transition.Key.BlobB.ToString());
        if(transition.Key.BlobA.Length!=0||!match.Success)throw new InvalidDataException("Invalid mission objective key.");
        var missionId=ulong.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture);var templateId=ulong.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture);
        var number=uint.Parse(match.Groups[4].Value,CultureInfo.InvariantCulture);var listener=match.Groups[5].Value;
        if(!uint.TryParse(match.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var state))throw new InvalidDataException("Invalid mission objective key.");
        var mission=ledger.Active.FirstOrDefault(value=>value.MissionId==missionId);
        // POLICY: a mission this server no longer holds (already failed by expiry) is closed with an empty terminal result.
        if(mission is null)return EdServerMissionBoardCodec.WriteTransitionResult(new(){Correlation=transition.Correlation,H148=2,U70=3,I08=Balance(account)});
        var family=NativeMissionFamilies.Find(mission.Offer.Family)??throw new InvalidDataException("Mission family is not supported.");
        // A mission of an older objective table (NativeMissionFamily.Retired): its key is checked as any other except against the current table, which
        // would misread it, and any objective of it closes it without a penalty (h148 2, u70 3, no factions, no credits), dead or alive. A key of any
        // state the server issued for this mission (its id derives from the mission secret and the state) closes it too: an earlier key the client still
        // held when the old table stepped is as good as a current one, and the close carries nothing that could apply twice.
        if(family.Retired(mission))
        {
            if(templateId!=family.TemplateId||!transition.Listeners.Any(value=>value.ToString()==listener)||transition.Key.Token.ToString()!=mission.ObjectiveToken
                ||transition.Key.Id!=ObjectiveId(mission,listener,number,state)||transition.Key.BlobB.ToString()!=EdServerMissionObjectiveCodec.MissionUpdate(missionId,templateId,state,number,listener))
                throw new InvalidDataException("Mission objective key does not match server state.");
            ledger.Active.Remove(mission);
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","retired.closed","A mission of a retired objective table was closed without a penalty.",
                new Dictionary<string,string?>{["missionId"]=missionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,["state"]=state.ToString(CultureInfo.InvariantCulture)});
            var (retiredEntries,retiredModules)=family.Terminal(account,ledger);var (retiredB168,retiredB169)=family.ResultFlags(mission);
            return WriteTerminal(new(){Correlation=transition.Correlation,H148=2,GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,U70=3,
                I08=Balance(account),Entries=retiredEntries,S190=retiredModules,B198=retiredModules.Length>0,B168=retiredB168,B169=retiredB169,Factions=[]});
        }
        // A key of an earlier state (an objective the client held before a state change) does not match the current state, unless the family
        // accepts that earlier objective as still valid (massacre: a kill fired while the reply that changed the state was in flight).
        var keyState=state==mission.State||family.AcceptsEarlierKey(mission,state,number)?state:mission.State;
        var before=mission.State; // the state this call starts from (A-02: a reply that changes it may list the turn-in station, TurnInStationPush)
        // Any other key of an earlier state (Fable audit 2026-11-12: a late RPC85 on an objective the client held before the reply that changed the
        // state, e.g. the onslaught's 4/t2, 4/t5, 11/t5, 11/t6): a genuine one is answered with the current objectives and no action at all (no report,
        // no state step, no credits or penalty), as a key of a mission the server no longer holds is; only a malformed or foreign key is refused.
        if(state!=keyState)
        {
            if(!IssuedKey(family,mission,transition,templateId,state,number,listener))throw new InvalidDataException("Mission objective key does not match server state.");
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","transition.stale-key","A key of an earlier mission state was answered with the current objectives.",
                new Dictionary<string,string?>{["missionId"]=missionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                    ["keyState"]=state.ToString(CultureInfo.InvariantCulture),["transition"]=number.ToString(CultureInfo.InvariantCulture),["state"]=mission.State.ToString(CultureInfo.InvariantCulture)});
            return Progress(account,transition,mission,family,now,stale:true);
        }
        var spec=family.Graph.FirstOrDefault(value=>value.State==keyState&&value.Transition==number&&Matches(value.Listener,mission,listener));
        if(spec is null||!(NativeMissionFailureChain.Owns(spec)||family.Serves(mission,spec))||templateId!=family.TemplateId||state!=keyState||!transition.Listeners.Any(value=>value.ToString()==listener)
            ||transition.Key.Token.ToString()!=mission.ObjectiveToken||transition.Key.Id!=ObjectiveId(mission,listener,number,keyState)
            ||transition.Key.BlobB.ToString()!=EdServerMissionObjectiveCodec.MissionUpdate(missionId,templateId,keyState,number,listener))
            throw new InvalidDataException("Mission objective key does not match server state.");
        // The client's report about itself (delivery cargo checks) applies first, dead or alive: the reply must not re-arm the check the client
        // just fired, or the client fires it again every frame (live run 8a933390).
        if(!NativeMissionFailureChain.Owns(spec))family.Reported(mission,spec);
        // A key of an earlier state after a server-side failure (NPC giver killed: the client still holds the old keys) only re-sends the failure chain:
        // no action, so the penalty never applies twice.
        if(keyState!=mission.State&&family.PenaltyApplied(mission))return Progress(account,transition,mission,family,now);
        // Dead: the mission stays as it is (no credits, reputation, cargo or state step) and its objectives are re-sent; only an objective that is the
        // death itself acts (OWNER RULE THG-16: the interceptor mission's PlayerDies).
        // The shared failure chain runs while dead too (its penalty applied on entry): answered unchanged, its InstantProgress would be fired again and again.
        if(dead&&!NativeMissionFailureChain.Owns(spec)&&!family.ActsWhileDead(mission,spec))return Progress(account,transition,mission,family,now);
        // A server-assigned mission (NativeServerMissions: the court summons; the bank's payment mission on development) answers through its owner.
        if(mission.ServerAssigned is not null)return ServerTransition(account,ledger,mission,family,spec,transition,world,now,before);
        // OWNER REQUEST (2026-11-23, NativeSmuggleEvasion): a ship scan may miss the cargo; the mission then stays as it is (RPC86, the refusal answer of a
        // refused turn-in or an earlier-state key) and the scan objective rests for the quiet window.
        if(NativeSmuggleEvasion.Applies(spec)&&NativeSmuggleEvasion.Evaded(account,mission,world,now))return Progress(account,transition,mission,family,now,before:before);
        switch(spec.Action)
        {
            case NativeMissionTransition.TurnIn:
            {
                if(TurnIn(account,ledger,mission,family,transition,world,now,coins,ranks) is {} done)return done;
                family.TurnInRefused(account,mission);
                return Progress(account,transition,mission,family,now,before:before);
            }
            case NativeMissionTransition.Abandon:case NativeMissionTransition.Fail:
            {
                // OWNER DECISION (2026-11-22, NativeMissionFailureChain): a client failure keeps the mission, marked failed, until the commander discards it.
                // The shared chain, or a family's own failure chain (the on-foot settlement families).
                var chainState=spec.Action==NativeMissionTransition.Fail?family.SweepFailureState(mission):null;var chain=chainState is not null;
                // Which client objective ended the mission (owner report 2026-11-18: an RPC87 failure could only be traced by elimination).
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","transition.terminal","A client objective ended the mission.",
                    new Dictionary<string,string?>{["missionId"]=missionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                        ["state"]=keyState.ToString(CultureInfo.InvariantCulture),["transition"]=number.ToString(CultureInfo.InvariantCulture),
                        ["objective"]=spec.Class,["action"]=spec.Action.ToString(),["chain"]=chain?"true":"false"});
                if(chain)
                {
                    mission.State=chainState!.Value;
                    Penalty(account,ledger,mission,family,transition.Correlation,now,reply:false,world:world);
                    return Progress(account,transition,mission,family,now,before:before);
                }
                ledger.Active.Remove(mission);
                return WriteTerminal(Penalty(account,ledger,mission,family,transition.Correlation,now,world:world,abandoned:spec.Action==NativeMissionTransition.Abandon));
            }
            case NativeMissionTransition.Expire:
                // Captured courier expiry: the penalty applies now (reputation only), the mission stays in its failed state and RPC86 lists the
                // failure objectives; no RPC87 follows.
                Penalty(account,ledger,mission,family,transition.Correlation,now,reply:false,world:world);
                family.Progressed(mission,spec,now);
                return Progress(account,transition,mission,family,now,before:before);
            case NativeMissionTransition.Close:
            {
                // Captured courier cleanup (state 7 t0, official capture 2026-10-28): RPC87 with h148 2, u70 3, the giver and short name, no
                // factions and no credits: the failure penalty was already applied on the Expire step, so none is applied again.
                ledger.Active.Remove(mission);
                var (entries,modules)=family.Terminal(account,ledger);var (b168,b169)=family.ResultFlags(mission);
                // EVIDENCE (on-foot defence failure, official 2026-10-31): that family's closing RPC87 lists the penalised factions again (u8 4, the
                // nominal, its effect in the giver system), although the reputation moved on the failure step; the record changes nothing here.
                var nominal=Float(family.PenaltyNominal(mission));
                List<EdServerMissionFactionChange> factions=family.CloseListsPenalty?family.PenaltyFactions(mission).Select(value=>new EdServerMissionFactionChange(value.Faction,[],
                    [new(mission.Offer.GiverSystem,4,nominal)],4,nominal)).ToList():[];
                return WriteTerminal(new(){Correlation=transition.Correlation,H148=2,GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,U70=3,
                    I08=Balance(account),Entries=entries,S190=modules,B198=modules.Length>0,B168=b168,B169=b169,Factions=factions});
            }
            default:
                // The shared failure chain steps by its own specs (a family's progress hooks know nothing of it).
                if(NativeMissionFailureChain.Owns(spec)){if(spec.Next is {} shown)mission.State=shown;return Progress(account,transition,mission,family,now,before:before);}
                var killsBefore=mission.Kills;
                family.Progressed(mission,spec,now,listener,transition.Context);
                // The war adapts the mission, never cancels it (docs/TW-WAR-BOARDS-SPEC.md 16.3, 16.4): a redirect moves it to the redirect state, whose
                // objectives this reply carries.
                NativeWarAdapt.AfterProgress(world.ThargoidWar(),mission,family,spec,transition.Context,now,world.WarAdapt);
                return Progress(account,transition,mission,family,now,before:before,killReply:mission.Kills>killsBefore);
        }
    }
    /// <summary>Whether a key of state <paramref name="state"/> is one the server issued for this mission: the family defines that objective (and serves it
    /// to this mission), the RPC85 names its listener, and the template, token, text and id match. The id derives from the mission secret and the state
    /// (<see cref="ObjectiveId"/>), so a key passing this was issued earlier and cannot be forged by the client.</summary>
    /// <remarks>A war-redirected mission (docs/TW-WAR-BOARDS-SPEC.md 16.3) also accepts its earlier destination station's keys here: the client may still hold that
    /// station's objectives; they are answered as any earlier key (current objectives, no action).</remarks>
    private static bool IssuedKey(NativeMissionFamily family,NativeMission mission,EdServerMissionTransition transition,ulong templateId,uint state,uint number,string listener)=>
        family.Graph.FirstOrDefault(value=>value.State==state&&value.Transition==number&&(Matches(value.Listener,mission,listener)
            ||value.Listener==NativeMissionListener.DestinationStation&&mission.WarRedirect is {Outcome:NativeWarRedirect.Redirected} redirect&&listener==$"station:{redirect.FromMarket}")) is {} spec
        &&(NativeMissionFailureChain.Owns(spec)||family.Serves(mission,spec))
        &&templateId==family.TemplateId&&transition.Listeners.Any(value=>value.ToString()==listener)&&transition.Key.Token.ToString()==mission.ObjectiveToken
        &&transition.Key.Id==ObjectiveId(mission,listener,number,state)
        &&transition.Key.BlobB.ToString()==EdServerMissionObjectiveCodec.MissionUpdate(mission.MissionId,templateId,state,number,listener);
    /// <summary>
    /// A server-assigned mission's transition (ported from development 9230accf; the owner dispatch is <see cref="NativeServerMissions"/>):
    /// the turn-in at the giver pays through the owner (RPC87 with the debit and the owner's flat reputation; no squadron boost and none of the
    /// influence, rank, statistics or Powerplay hooks); a turn-in it cannot pay is refused (RPC86). An abandon the owner accepts (the summons: the
    /// refusal hook) closes the mission with RPC87 and no penalty of the family; every other abandon, failure or expiry is refused (RPC86: the
    /// mission stays, its expiry renewed, and RPC79/RPC90 serve it again).
    /// </summary>
    private static EdServerMissionWire ServerTransition(AccountState account,NativeMissionLedger ledger,NativeMission mission,NativeMissionFamily family,NativeMissionObjectiveSpec spec,
        EdServerMissionTransition transition,INativeMissionWorld world,long now,uint before)
    {
        if(spec.Action==NativeMissionTransition.TurnIn)
        {
            var save=Current(account);var target=family.TurnInTarget(mission);
            // The owner settles credits only (no hold or cabin), so the commander's own market counts (NativeTaxiServices.CommanderMarket).
            var docked=NativeTaxiServices.CommanderMarket(save)==target.Item1||world.DockingMarkets(save.Profile.CurrentSystem).Contains(target.Item1);
            if((save.Profile.CurrentSystem&FactionIdentity.SystemMask)==(target.Item2&FactionIdentity.SystemMask)&&docked&&NativeServerMissions.TurnIn(account,mission,now) is {} paid)
            {
                ledger.Active.Remove(mission);
                NativeServerMissions.Log("settled",mission,null);
                var (entries,modules)=family.Terminal(account,ledger);var (b168,b169)=family.ResultFlags(mission);
                var factions=paid.Reputation.Select(value=>new EdServerMissionFactionChange(value.Faction,[],[new(value.System,1,Float(0))],1,Float(value.Delta))).ToList();
                return WriteTerminal(new(){Correlation=transition.Correlation,CreditDelta=-paid.Charged,CreditDelta2=-paid.Charged,H148=2,GiverFaction=mission.Offer.GiverFaction,
                    ShortName=family.ShortName,U70=family.TurnInU70,I08=Balance(account),Entries=entries,S190=modules,B198=modules.Length>0,B168=b168,B169=b169,Factions=factions});
            }
            family.TurnInRefused(account,mission);
            return Progress(account,transition,mission,family,now,before:before);
        }
        if(spec.Action==NativeMissionTransition.Abandon&&NativeServerMissions.Abandon(account,mission,world,now))
        {
            ledger.Active.Remove(mission);
            NativeServerMissions.Log("abandoned",mission,null);
            var (entries,modules)=family.Terminal(account,ledger);var (b168,b169)=family.ResultFlags(mission);
            return WriteTerminal(new(){Correlation=transition.Correlation,H148=2,GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,U70=3,
                I08=Balance(account),Entries=entries,S190=modules,B198=modules.Length>0,B168=b168,B169=b169,Factions=[]});
        }
        if(spec.Action is NativeMissionTransition.Abandon or NativeMissionTransition.Fail or NativeMissionTransition.Expire or NativeMissionTransition.Close)
        {
            mission.Offer.Expiry=Math.Max(mission.Offer.Expiry,now+NativeServerMissions.Renewal(mission));
            NativeServerMissions.Log("abandon.refused",mission,null);
            return Progress(account,transition,mission,family,now);
        }
        family.Progressed(mission,spec,now,transition.Listeners.Select(value=>value.ToString()).FirstOrDefault()??"",transition.Context);
        return Progress(account,transition,mission,family,now,before:before);
    }
    /// <summary>RPC86: the mission continues; the ship objectives are re-sent unchanged (POLICY for refused turn-ins and progress timers).
    /// A family that echoes listeners (captured delivery) also lists each station listener the RPC85 named, in its order, when this mission has
    /// objectives there (POLICY: a station without objectives of this mission is left out). The player listener is the one the RPC85 named: ship, on
    /// foot or SRV (CONFIRMED: planetary scan RPC86 on the humanoid and vehicle listeners).</summary>
    /// <param name="stale">The answer to a key of an earlier state (<see cref="IssuedKey"/>): an RPC85 that named no player listener is answered on the
    /// station listeners it named (their current objectives, an empty list where there are none) instead of being refused.</param>
    /// <param name="before">The mission state the RPC85 started from (null: the reply cannot have changed it): a reply that changed it may list the turn-in
    /// station (<see cref="TurnInStationPush"/>). A reply that would not fit one call with that station is sent without it.</param>
    private static EdServerMissionWire Progress(AccountState account,EdServerMissionTransition transition,NativeMission mission,NativeMissionFamily family,long now,bool stale=false,uint? before=null,bool killReply=false)
    {
        // The codec refuses a payload past its bound (the envelope bound) with ArgumentException, so the form with the pushed station is tried on its own;
        // the push is logged only once that form is the one sent.
        if(before is not null)
        {
            var pushed=false;
            try
            {
                var wire=ProgressReply(account,transition,mission,family,now,stale,before,()=>pushed=true,killReply);
                if(wire.PayloadBits<=PushBound)
                {
                    if(pushed)PushLog("progress.station-pushed","The turn-in station the RPC85 did not name was listed on the RPC86.",mission,family,null);
                    return wire;
                }
                wire.Dispose();
                if(pushed)PushLog("progress.station-push-dropped","The reply with the pushed turn-in station did not fit one call; it was sent without it.",mission,family,"envelope-bound");
            }
            catch(ArgumentException)when(pushed)
            {
                PushLog("progress.station-push-dropped","The reply with the pushed turn-in station did not fit one call; it was sent without it.",mission,family,"codec-bound");
            }
        }
        return Fit(()=>ProgressReply(account,transition,mission,family,now,stale,null,null,killReply));
    }
    /// <summary>The payload bound of the form with the pushed turn-in station (the call envelope bound). Tests lower it for one call flow to drive the fallback.</summary>
    internal static long PushBound=>PushBoundOverride.Value??EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits;
    internal static readonly AsyncLocal<long?> PushBoundOverride=new();
    private static void PushLog(string name,string message,NativeMission mission,NativeMissionFamily family,string? reason)
    {
        var fields=new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
            ["state"]=mission.State.ToString(CultureInfo.InvariantCulture),["market"]=family.TurnInTarget(mission).Market.ToString(CultureInfo.InvariantCulture)};
        if(reason is not null)fields["reason"]=reason;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(reason is null?"info":"warning","missions",name,message,fields);
    }
    private static EdServerMissionWire ProgressReply(AccountState account,EdServerMissionTransition transition,NativeMission mission,NativeMissionFamily family,long now,bool stale,uint? before,
        Action? pushedStation,bool killReply)
    {
        var ship=PlayerListener(transition.Listeners);
        if(ship is null&&!stale)throw new InvalidDataException("Mission transition needs the player listener.");
        IEnumerable<string> names=family.ProgressEchoesListeners||ship is null
            ?transition.Listeners.Select(value=>value.ToString()).Where(name=>name==ship||name.StartsWith("station:",StringComparison.Ordinal)&&name.Length<=64).Distinct(StringComparer.Ordinal)
            :[ship];
        var listeners=new List<EdServerMissionListenerObjectives>();var lawAndDisorder=NativeContentBuild.LawAndDisorder(account);
        // A-02: the turn-in station the RPC85 did not name, listed first (the captured station-then-ship order) when this reply moved the mission into
        // its hand-in there.
        if(before is {} from&&from!=mission.State&&TurnInStationPush(transition,mission,family,ship,now,lawAndDisorder) is {} pushed){listeners.Add(pushed);pushedStation?.Invoke();}
        foreach(var name in names)
        {
            var objectives=family.Graph.Where(spec=>spec.State==mission.State&&Matches(spec.Listener,mission,name)&&IssuedTo(family,mission,spec,now,name))
                .Select(spec=>Objective(family,mission,spec,name,lawAndDisorder,killReply)).ToArray();
            if(name==ship||ship is null||objectives.Length>0||family.ProgressListsGiverStation&&name==$"station:{mission.Offer.GiverMarket}")listeners.Add(new(name,objectives));
        }
        return EdServerMissionBoardCodec.WriteProgressResult(new()
        {
            Correlation=transition.Correlation,
            Listeners=listeners,
            Result=new(){Correlation=transition.Correlation,H148=family.ProgressH148Of(mission),GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,I08=Balance(account),
                B168=family.ResultFlags(mission).B168,B169=family.ResultFlags(mission).B169},
        });
    }
    /// <summary>
    /// A-02 (docs/missions/AUDIT-2026-11-21.md X-2, WP-1): the turn-in station listener with its current objectives, for an RPC86 whose call moved the mission
    /// into another state, or null. Listed when the family allows it (<see cref="NativeMissionFamily.ProgressPushesTurnInStation"/>), the RPC85 named a player
    /// listener but not the turn-in station (<see cref="NativeMissionFamily.TurnInTarget"/>), that player listener is in the station's system, and the new
    /// state holds the turn-in VisitStation there (after the objective guard: the objectives are exactly what RPC90 serves for that station now).
    /// <para>EVIDENCE for the trigger: TEST 2026-11-20 (TW massacre, killed and voiced in the giver's own system): the client asked RPC89 for the giver
    /// station only at login and never again, so a hand-in that appears on a station listener the client already holds reaches it only on an RPC86.</para>
    /// <para>EVIDENCE for the limits (official salvage 80130, the one captured run): the RPC86 of a ship-only RPC85 in supercruise in the giver system, the
    /// mission already in its Return state, listed the ship only; the station's VisitStation came with the next RPC85, which named the station. So nothing
    /// is pushed on a reply that leaves the state unchanged. The same run entered Return in the salvage system (ship only): nothing is pushed outside the
    /// station's system, where the client meets that station's listener afresh when it arrives (INFERRED). The private replay of every captured run
    /// (MissionReplayTests) is unchanged by the push.</para>
    /// </summary>
    private static EdServerMissionListenerObjectives? TurnInStationPush(EdServerMissionTransition transition,NativeMission mission,NativeMissionFamily family,string? ship,long now,bool lawAndDisorder)
    {
        if(ship is null||!family.ProgressPushesTurnInStation)return null;
        var target=family.TurnInTarget(mission);
        if(target.Market==0)return null;
        var name=$"station:{target.Market}";
        if(transition.Listeners.Any(value=>value.ToString()==name))return null;
        if(NativeAssassinateFamily.ListenerSystem(ship) is not {} here||(here&FactionIdentity.SystemMask)!=(target.System&FactionIdentity.SystemMask))return null;
        var specs=family.Graph.Where(spec=>spec.State==mission.State&&Matches(spec.Listener,mission,name)&&IssuedTo(family,mission,spec,now,name)).ToArray();
        if(!specs.Any(spec=>spec.Action==NativeMissionTransition.TurnIn&&spec.Class==EdServerMissionObjectiveCodec.VisitStation))return null;
        return new(name,specs.Select(spec=>Objective(family,mission,spec,name,lawAndDisorder)).ToArray());
    }
    private static EdServerMissionWire? TurnIn(AccountState account,NativeMissionLedger ledger,NativeMission mission,NativeMissionFamily family,EdServerMissionTransition transition,INativeMissionWorld world,long now,
        NativeMercCoinPolicy coins,NativeRankPolicy ranks)
    {
        var save=Current(account);var offer=mission.Offer;
        if(family.ExpiryOf(mission) is {} expiry&&expiry<=now)return null; // an expired mission pays nothing; the expiry sweep fails it
        var target=family.TurnInTarget(mission);
        var system=save.Profile.CurrentSystem&FactionIdentity.SystemMask;
        // Presence (Fable audit 2026-11-12, as the board): an on-foot or NPC job hands in where the commander is (NativeTaxiServices.CommanderMarket: a taxi
        // ride may have left the ship elsewhere); a ship-board job, whose turn-in may use the hold or the cabins, needs the ship berthed there as before.
        var granted=world.DockingMarkets(save.Profile.CurrentSystem).Contains(target.Item1);
        var berthed=DockedMarket(save)==target.Item1||granted;
        var docked=family.TurnInInGiverSystem||(ShipBoard(family)?berthed:NativeTaxiServices.CommanderMarket(save)==target.Item1||granted);
        // A hand-over turn-in (NativeMissionFamily.TurnInAway: the board delivery contact pays when the contact takes the item) has no station to be at.
        var here=family.TurnInAway(mission)||system==(target.Item2&FactionIdentity.SystemMask)&&docked;
        if(!here||!family.TurnInReady(account,mission)||family.TurnInBlocked(account,mission,now) is not null)return null;
        var choice=transition.Context.FirstOrDefault(entry=>entry.Key.ToString()=="RewardChoice"&&entry.TypeHash==EdServerMissionContextEntry.U32Type)?.Number??1;
        if(choice<1||choice>(ulong)offer.Options.Count)throw new InvalidDataException("Invalid mission reward choice.");
        var option=offer.Options[(int)choice-1];
        // A war redirect's bonus (docs/TW-WAR-BOARDS-SPEC.md 16.3) on top of the option's credits.
        long credits;
        try{credits=checked(family.TurnInCredits(save,mission,option,now,account)+NativeWarAdapt.Bonus(mission));}
        catch(OverflowException){return null;}
        // The balance moves by the squadron-boosted, crew-shared amount; RPC87 creditDelta stays the base value (PROFILE-IMPORT.md).
        NativeProfileImport.Settlement settlement;
        try{settlement=NativeProfileImport.Mission(account,credits);}
        catch(OverflowException){return null;}
        if(save.Snapshot.Credits+settlement.Credited<0)return null; // a donation the commander cannot pay stays active (POLICY)
        NativeCommanderSave next;
        try{next=save with{Snapshot=save.Snapshot with{Credits=checked(save.Snapshot.Credits+settlement.Credited)}};}
        catch(OverflowException){return null;}
        // Family-owned hold changes of the turn-in first (salvage: the delivered mission cargo leaves the hold), so a reward can use the freed space.
        next=family.TurnInSave(next,mission);
        // A commodity reward goes into the current ship's hold; without the free capacity the turn-in is refused and the mission stays active (POLICY).
        var inventory="";
        if(option.Commodity.Length>0)
        {
            if(!berthed&&!family.TurnInInGiverSystem)return null; // the hold is not here (the commander walked in from a taxi)
            if(WithRewardCargo(account,next,option,target.Item1) is not {} loaded)return null;
            next=loaded.Save;inventory=InventoryXml([loaded.Row]);
        }
        // Merc coins of mercenary work (NativeMercCoinPolicy) join the same commit, so every refusal above pays none and a replayed
        // turn-in (the mission already left the ledger) pays none again. RPC87 has no coin field (X-175): the client shows the new balance
        // on its next savegame read or craft/outfitting reply.
        // The official weekly and total caps apply to the earning (NativeMercCoinPolicy.Earn, decision D64); a grandfathered balance is never reduced.
        var award=family.TurnInMercCoins(mission,coins);var earned=0L;
        if(award>0)(next,earned)=NativeMercCoinPolicy.Earn(account,next,award,now);
        // The microresource reward and the mission's own items (NativeOnFootRewards: ship locker, backpack, ship materials) join the same commit: the
        // locker is validated before anything is assigned, and a refusal keeps the mission active.
        var grant=NativeOnFootRewards.Prepare(account,next,mission,option);
        System.Text.Json.JsonElement grantLocker=default;
        if(grant is not null)
        {
            next=grant.Save;
            try{grantLocker=NativeOnFootRewards.Validate(account,grant);}
            catch(InvalidDataException){return null;}
        }
        // A balance the private bound refuses (credit cap) keeps the mission active instead of rejecting the call (POLICY).
        try{Commit(account,next);}
        catch(Exception error)when(error is NativeDataException or OverflowException){return null;}
        if(grant is not null)NativeOnFootRewards.Assign(account,grant,grantLocker);
        NativeProfileImport.Pay(account,settlement);
        NativeCommanderStatistics.MercCoinsEarned(account,earned);   // 337337 commander/stats (after the commit; a refusal above counts none)
        var factions=new List<EdServerMissionFactionChange>();
        foreach(var (faction,superpower,factionSystem,giver,down) in family.TurnInFactions(mission))
        {
            // Captured assassination: the target faction loses the option's reputation and influence (u8 4, "EP_down", type 4).
            var sign=down?-1:1;var kind=(byte)(down?4:1);var summary=family.TurnInSummary(mission,faction,down);
            // Live impact (online.economy.liveImpact): one classification gives the shown summary and the level change, so what the player reads matches what moves.
            if(world.LiveImpact)
            {
                var impact=NativeLiveImpact.Classify(family,mission,faction,down,summary);
                summary=impact.Summary;
                if(option.Influence!=0&&(impact.Economy!=0||impact.Security!=0))
                {
                    var levels=NativeBgsServices.Levels(option.Influence);
                    world.Impact(factionSystem,faction,impact.Economy*levels,impact.Security*levels);
                }
            }
            // A paid service moves no standing: the faction is listed (the captured donation shape) with zero changes, and neither ledger is touched.
            if(family.PaidService){factions.Add(new(faction,summary is {} free?[new(free.Text,free.Type,factionSystem)]:[],[new(factionSystem,kind,Float(0))],kind,Float(0)));continue;}
            var before=NativeReputationServices.Value(account,faction);
            NativeReputationServices.ApplyMissionReputation(account,faction,superpower,sign*option.Reputation,giver);
            NativeReputationServices.BandMail(account,faction,FactionName(offer,faction),before,NativeReputationServices.Value(account,faction),now);
            factions.Add(new(faction,summary is {} s?[new(s.Text,s.Type,factionSystem)]:[],[new(factionSystem,kind,Float(sign*option.Influence))],kind,Float(sign*option.Reputation)));
            // OWNER POLICY 2026-12-20: a war on-foot kill (ConflictType) counts as a combat mission too, so the giver's influence is war contribution (FactionWarPolicy).
            world.Influence(factionSystem,faction,sign*option.Influence*(down?1:1+(double)NativeProfileImport.MissionBoost(account,"influence")),family is NativeMassacreFamily or NativeAssassinateFamily or NativeOnFootMassacreFamily or NativeMassacreConflictFamily
                ||family is NativeOnFootSettlementFamily&&offer.ConflictType is not null,false);
        }
        if(world.LiveImpact&&family.ReliefCargo(mission) is {Units:>0,Commodity.Length:>0} cargo)world.Relief(cargo.System,cargo.Faction,cargo.Commodity,cargo.Units);
        if(offer.Event is not null)world.DirectorMissions?.HandedIn(offer);
        if(offer.Intervention is not null)world.Interventions?.HandedIn(account.Id,offer,option.Influence);
        ledger.Active.Remove(mission);
        family.TurnedIn(ledger,mission,now);
        family.Settled(account,mission,option,credits,settlement.Credited,now);
        if(!family.PaidService)world.News(NativeNewsHooks.Completed(account.Id,mission.MissionId,offer,family.Key,credits,mission.Kills,now));
        if(family.Key.StartsWith("TW",StringComparison.Ordinal))world.TwTurnedIn(offer);
        if(!family.PaidService)
        {
            // Record earned engineer conditions after applying the mission's reputation changes.
            account.NativeEngineering.RecordMission(family.Key);
            NativeEngineerInvites.RecordFactionJob(account,offer.GiverSystem,offer.GiverFaction);
            // Rank progression of a successful turn-in (NativeRanks.MissionTurnIn, RANKS.md), after the reputation change (the navy promotion gate
            // reads the giver's new standing). It never refuses the turn-in; the client shows it on its MissionsUpdate reputation re-read.
            NativeRanks.MissionTurnIn(account,ranks,family.Key,offer,option);
            // Commander statistics of the turn-in (RNK-05; NEWS-STATS.md): the mission has left the ledger, so a retransmission counts nothing.
            NativeCommanderStatistics.MissionTurnedIn(account,family,mission,credits);
            // Powerplay activity merits of the turn-in (PWR-03, NativePowerplayMerits), in the same transaction: a retransmission awards nothing.
            NativePowerplayMerits.MissionTurnedIn(account,family,world,save.Profile.CurrentSystem,now);
        }
        var (entries,modules)=family.Terminal(account,ledger);var (b168,b169)=family.ResultFlags(mission);
        var result=new EdServerMissionTransitionResult
        {
            Correlation=transition.Correlation,CreditDelta=credits,H148=2,GiverFaction=offer.GiverFaction,ShortName=family.ShortName,
            Factions=factions,CreditDelta2=credits,U70=family.TurnInU70For(option),I08=Balance(account),S20=inventory,
            Entries=entries,S190=modules,B198=modules.Length>0,B168=b168,B169=b169,
        };
        // A ship-material hand-in answers u70 1 whatever the family's credits value (EVIDENCE: the 3 official ship-material hand-ins, delivery 2 → 1,
        // salvage, planetary scan); an on-foot or NPC item keeps the family's (on-foot terminal 1, NPC 0).
        if(grant is {S50.Length:>0,Material:true})result=result with{U70=family.MaterialTurnInU70};
        // A microresource hand-in carries S50 and the inventory documents (EVIDENCE), reduced only if it would exceed the envelope bound.
        return grant is {S50.Length:>0}?NativeOnFootRewards.Write(result,grant,account):WriteTerminal(result);
    }
    /// <summary>The abandon/failure result. Called after the mission left the ledger or entered its failure chain (the expiry sweep discards the reply).
    /// <para>The mission-failure fine (i150 to the faction q158, EVIDENCE: the captured delivery abandon; TEST 2026-11-22: the HUD showed exactly the
    /// i150 of the smuggle failure, 4958 = trunc(1.1 × 4508), as a fine) is also held by the server (<see cref="NativeMissionFailureFine"/>), so the terminal
    /// lists it, crime/pay settles it and the legal rows the server serves keep it. A failure (not an abandon) also stores the giver's mail
    /// (<see cref="NativeMissionFailureMail"/>, owner decision 2026-11-22).</para></summary>
    /// <param name="abandoned">The commander's own abandon: no giver mail.</param>
    private static EdServerMissionTransitionResult Penalty(AccountState account,NativeMissionLedger ledger,NativeMission mission,NativeMissionFamily family,uint correlation,long now,bool reply=true,
        INativeMissionWorld? world=null,bool abandoned=false)
    {
        var nominal=family.PenaltyNominal(mission);
        var giverBefore=NativeReputationServices.Value(account,mission.Offer.GiverFaction);
        var credits=family.OnPenalty(account,mission,abandoned);var (i150,q158,s160)=family.PenaltyResult(mission);
        // An abandon stays as before (review 2026-11-23): only a failure's fine is held by the server.
        if(!abandoned)NativeMissionFailureFine.Record(account,mission,i150,q158,s160);
        // A failed or abandoned intervention mission costs its intervention one point, on every path (death included, T8): noted on the account, counted at the next write.
        // Only while interventions are on (the world's source; on the world-less death and lost-hold paths the startup flag): off, nothing is written (byte identity).
        if(world?.Interventions is not null||world is null&&NativeInterventionMissions.Enabled)NativeInterventionMissions.Note(account,mission);
        // A failed passenger mission kept in the failure chain frees its berths (its passengers are gone; the cabin lists of later replies leave it out).
        if(NativeMissionFailureChain.In(mission)&&mission.Cabins.Count>0)mission.Cabins=[];
        if(!abandoned)NativeMissionFailureMail.Send(account,mission,giverBefore,now);
        // News hooks (EDO_NEWS_HOOKS): a real failure (not an abandon) is a contract breach for the giver's Local News, staged in this call as a turn-in's
        // outcome is. The HTTP failure paths (death, lost hold) carry no mission world and publish nothing.
        if(!abandoned&&!family.PaidService)world?.News(NativeNewsHooks.Breach(account.Id,mission.MissionId,mission.Offer,family.Key,now));
        var factions=new List<EdServerMissionFactionChange>();
        foreach(var (faction,superpower,giver) in family.PenaltyFactions(mission))
        {
            var before=NativeReputationServices.Value(account,faction);
            NativeReputationServices.ApplyMissionReputation(account,faction,superpower,nominal,giver);
            NativeReputationServices.BandMail(account,faction,FactionName(mission.Offer,faction),before,NativeReputationServices.Value(account,faction),now);
            factions.Add(new(faction,[],[],4,Float(nominal)));
            // BGS (PUBLIC, sinc 2024: a failed mission costs the victim faction influence, assumed one influence point): giver system.
            if(!family.PaidService)world?.Influence(mission.Offer.GiverSystem,faction,0,false,true);
        }
        var (entries,modules)=reply?family.Terminal(account,ledger):([],"");var (b168,b169)=family.ResultFlags(mission);
        return new(){Correlation=correlation,H148=2,GiverFaction=mission.Offer.GiverFaction,ShortName=family.ShortName,Factions=factions,U70=3,
            CreditDelta=credits,CreditDelta2=credits,I150=i150,Q158=q158,S160=s160,I08=Balance(account),
            Entries=entries,S190=modules,B198=modules.Length>0,B168=b168,B169=b169};
    }
    /// <summary>RPC87. The optional s190 (passengers: the ship's modules XML) is dropped, with b198, when the result would not fit one call: an
    /// oversized reply would reject the call and strand the mission (POLICY).</summary>
    private static EdServerMissionWire WriteTerminal(EdServerMissionTransitionResult result)
    {
        var wire=EdServerMissionBoardCodec.WriteTransitionResult(result);
        if(wire.PayloadBits<=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||result.S190.Length==0)return wire;
        wire.Dispose();
        return EdServerMissionBoardCodec.WriteTransitionResult(result with{S190=default,B198=false});
    }
    private static uint Float(double value)=>BitConverter.SingleToUInt32Bits((float)value);
    /// <summary>The name of a faction a mission changes, from its offer (giver or destination/target); "" when the offer does not name it.</summary>
    private static string FactionName(NativeMissionOffer offer,ulong faction)=>
        faction==offer.GiverFaction?offer.GiverName:faction==offer.DestinationFaction?offer.DestinationFactionName:"";
    /// <summary>
    /// i08 of the 212C7A0 result block = the commander's balance after the transition (PROVEN on every official RPC86/RPC87 with a
    /// balance probe nearby: courier, donation, salvage, planetary scan, passengers, assassination). The official balance includes the client
    /// economy's squadron perk and crew shares (donation −1.075 × amount; gains +0.80625 × creditDelta with two crew); this server applies
    /// the imported perk and crew shares the same way (NativeProfileImport.Mission), so ours is the local balance.
    /// </summary>
    private static long Balance(AccountState account)=>account.NativeSave?.ExportCurrent(account).Snapshot.Credits??0;
    /// <summary>
    /// The save with the option's commodity added to the current ship's hold, or null when the hold lacks the free capacity or the stack bound
    /// is reached. Captured delivery turn-in (RPC87 s20 and the hold right after): the offered 51 arrived as 55 = round(51 × 1.075), the squadron
    /// perk the server also applies to stored reputation gains; value = quantity × galactic mean price; origin = the turn-in market; marked 0.
    /// </summary>
    private static (NativeCommanderSave Save,NativeCargoSnapshot Row)? WithRewardCargo(AccountState account,NativeCommanderSave save,NativeMissionOption option,ulong market)
    {
        if(option.CommodityQuantity is <=0 or >ushort.MaxValue/2||option.Commodity.Length>64||!option.Commodity.All(char.IsAsciiLetterOrDigit))
            throw new InvalidDataException("Invalid mission commodity reward.");
        var quantity=RewardQuantity(option.CommodityQuantity,account,"commodities");
        var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        if(ship is null||ship.Cargo.Sum(row=>(long)row.Quantity)+quantity>CargoCapacity(ship))return null;
        var row=new NativeCargoSnapshot{Commodity=option.Commodity.ToLowerInvariant(),Owner=save.Snapshot.CommanderNativeId,Quantity=(uint)quantity,
            TotalValue=checked(quantity*NativeMissionCommodities.Mean(option.Commodity)),Origin=market,Marked=0};
        // The stack bound counts the merged hold (a reward that joins an existing stack adds none).
        var cargo=MergeCargo([..ship.Cargo,row]);
        if(cargo.Length>ship.Cargo.Count&&cargo.Length>MaximumRewardStacks)return null;
        return (WithShip(save,ship with{Cargo=cargo},save.Snapshot.Credits),row);
    }
    /// <summary>Round once at delivery. The captured 51 → 55 was a commander with a 7.5% commodity perk.</summary>
    internal static int RewardQuantity(int offered,AccountState? account=null,string rewardType="materials")=>
        (int)decimal.Round(offered*(1m+NativeProfileImport.MissionBoost(account,rewardType)),0,MidpointRounding.AwayFromZero);
    /// <summary>RPC87 s20: the captured inventory XML of the cargo a turn-in loads into the hold (commodity, origin, owner, [mission], qty, value, marked, stolen).</summary>
    internal static string InventoryXml(IEnumerable<NativeCargoSnapshot> rows)
    {
        var text=new StringBuilder("<inventory>\r\n");
        foreach(var row in rows)
        {
            text.Append(CultureInfo.InvariantCulture,$"\t<item>\r\n\t\t<commodity>{row.Commodity}</commodity>\r\n\t\t<origin>{row.Origin??0}</origin>\r\n\t\t<owner>{row.Owner}</owner>\r\n");
            if(NativeCargoDocuments.IsMission(row))text.Append(CultureInfo.InvariantCulture,$"\t\t<mission>{row.Mission}</mission>\r\n");
            text.Append(CultureInfo.InvariantCulture,$"\t\t<qty>{row.Quantity}</qty>\r\n\t\t<value>{row.TotalValue}</value>\r\n\t\t<marked>{row.Marked??0}</marked>\r\n\t\t<stolen>{(NativeCargoDocuments.IsStolen(row)?1:0)}</stolen>\r\n\t</item>\r\n");
        }
        return text.Append("</inventory>\r\n").ToString();
    }

    /// <summary>
    /// OWNER RULE (maintainer 2026-11-10, NativeCombatServices crime/commit): the authority an active on-foot mission gives over a crime against
    /// <paramref name="victimFaction"/> at the body site <paramref name="site"/> in <paramref name="system"/>. A mission matches when its family has an
    /// authority (<see cref="NativeMissionFamily.SettlementKills"/>), its target faction is the victim and its target is that site (the offer's
    /// SettlementSite; a family whose offers name no site, the on-foot massacre 80055/80056, matches by the target system instead). A mission whose
    /// failure penalty was applied (a retired one excepted: it still runs on the client), or that is server-assigned, gives none. Legal wins over illegal (one settlement holds one mission, so both cannot
    /// normally meet). Kills of any other faction at the same site keep the normal rules.
    /// </summary>
    /// <summary>
    /// The live check of the untraced massacre target tags (NativeMassacreFamily.Probed: Citizen, Skimmer): a credited-route kill (crime/kill) of the
    /// target faction of an active such massacre in its target system is logged with the family, tag, n/N so far, the vessel type and the prototype
    /// token. The kill objective's own report (RPC85, the "massacre.kill" line) moves the count; a "massacre.kill-seen" line without a following
    /// "massacre.kill" means the client's ship did not answer the objective's tag. Diagnostics only: nothing changes. No names or ids.
    /// </summary>
    internal static void MassacreKillSeen(AccountState account,ulong victimFaction,string vessel,string prototype,ulong system)
    {
        if(victimFaction==0||account.NativeMissions is not {} ledger)return;
        foreach(var mission in ledger.Active)
        {
            var offer=mission.Offer;
            if(offer.DestinationFaction!=victimFaction||!NativeMassacreFamily.Probed(offer)||NativeMissionFamilies.Find(offer.Family) is not NativeMassacreFamily
                ||(offer.DestinationSystem&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask))continue;
            OfflineDiagnostics.Current?.Write("info","missions","massacre.kill-seen","A kill of an untraced massacre target faction was reported on the combat route.",
                new Dictionary<string,string?>{["family"]=offer.Family,["tag"]=offer.TargetTag,["state"]=mission.State.ToString(CultureInfo.InvariantCulture),
                    ["kills"]=mission.Kills.ToString(CultureInfo.InvariantCulture),["total"]=offer.KillCount.ToString(CultureInfo.InvariantCulture),
                    ["vesselType"]=vessel,["prototype"]=prototype.Length<=64?prototype:prototype[..64],["level"]=offer.SettlementLevel});
        }
    }
    /// <summary>Diagnostics for the crime/commit line: whether an active on-foot job with a kill authority (or a defence) has its settlement at
    /// <paramref name="site"/> (the site-less on-foot massacre: the target system) and the victim is its target faction ("target"), another faction
    /// ("other"), or no such job is there ("none"). Changes nothing.</summary>
    internal static string SiteRelation(AccountState account,ulong site,ulong victimFaction,ulong system)
    {
        if(account.NativeMissions is not {} ledger||site==0)return "none";
        var relation="none";
        foreach(var mission in ledger.Active)
        {
            if(NativeMissionFamilies.Find(mission.Offer.Family) is not {} family||family.SettlementKills==NativeSettlementKillAuthority.None&&family is not NativeOnFootDefenceFamily)continue;
            var here=mission.Offer.SettlementSite!=0?mission.Offer.SettlementSite==site
                :system!=0&&(mission.Offer.DestinationSystem&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask);
            if(!here)continue;
            if(victimFaction!=0&&mission.Offer.DestinationFaction==victimFaction)return "target";
            relation="other";
        }
        return relation;
    }
    /// <summary>Kill sites kept per site-less massacre (<see cref="NativeMission.KillSites"/>).</summary>
    internal const int MaximumKillSites=8;
    /// <param name="crime">The crime type: an access crime (<see cref="NativeCombatServices.AccessCrime"/>) the client sends without a victim faction
    /// (trespass, breaking and entering, eBreach, arc cutter) matches an illegal job's settlement by its site and running state alone.</param>
    /// <param name="power">The client named a Powerplay power (powerId): a power's guard, never a defence raider.</param>
    /// <param name="againstAuthority">The victim was the authority (security): never a defence raider.</param>
    /// <param name="localFaction">Whether a faction is one of the current system's (null: unknown, none is): the settlement staff of the system's factions
    /// are never defence raiders.</param>
    internal static (NativeSettlementKillAuthority Authority,NativeMission? Mission) SettlementKillAuthority(AccountState account,ulong site,ulong victimFaction,ulong system,
        string crime="",bool power=false,bool againstAuthority=false,Func<ulong,bool>? localFaction=null)
    {
        if(account.NativeMissions is not {} ledger||site==0)return (NativeSettlementKillAuthority.None,null);
        // REVIEW 2026-11-22: the access crimes of the illegal item jobs arrive without victimFactionId (settlement captures): owner rule 2 covers them too.
        if(victimFaction==0)
        {
            if(!NativeCombatServices.AccessCrime(crime))return (NativeSettlementKillAuthority.None,null);
            foreach(var mission in ledger.Active)
                if(mission.ServerAssigned is null&&mission.Offer.SettlementSite==site&&NativeMissionFamilies.Find(mission.Offer.Family) is {SettlementKills:NativeSettlementKillAuthority.Illegal} work
                    &&!(work.PenaltyApplied(mission)&&!work.Retired(mission))&&work.KillAuthorityActive(mission))
                    return (NativeSettlementKillAuthority.Illegal,mission);
            return (NativeSettlementKillAuthority.None,null);
        }
        NativeMission? illegal=null;
        foreach(var mission in ledger.Active)
        {
            // The defence's raiders at its settlement while it defends: the job (ExcusesRaiders). REVIEW 2026-11-22: the server does not know the raiders'
            // faction (the encounter's reports name their team, not the crime's victim faction), so a raider is a victim that is neither the defended owner,
            // nor a faction of this system (its staff and security), nor a power's guard, nor the authority.
            if(mission.ServerAssigned is null&&mission.Offer.SettlementSite==site&&mission.Offer.DestinationFaction!=victimFaction&&mission.Offer.DestinationFaction!=0
                &&!power&&!againstAuthority&&localFaction?.Invoke(victimFaction)!=true&&!FactionIdentity.IsSuperpower(victimFaction)
                &&NativeMissionFamilies.Find(mission.Offer.Family) is {} defence&&!defence.PenaltyApplied(mission)&&defence.ExcusesRaiders(mission))
                return (NativeSettlementKillAuthority.Legal,mission);
            if(mission.ServerAssigned is not null||mission.Offer.DestinationFaction!=victimFaction||NativeMissionFamilies.Find(mission.Offer.Family) is not {} family
                ||family.SettlementKills==NativeSettlementKillAuthority.None||family.PenaltyApplied(mission)&&!family.Retired(mission)||!family.KillAuthorityActive(mission))continue;
            // REVIEW 2026-11-22: a site-less massacre matches its target system while it hunts; once its count is reached only the sites of its kills.
            var here=mission.Offer.SettlementSite!=0?mission.Offer.SettlementSite==site
                :system!=0&&(mission.Offer.DestinationSystem&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask)
                    &&(family is not NativeOnFootMassacreFamily||mission.State is NativeOnFootMassacreFamily.Hunting or NativeOnFootMassacreFamily.Killed
                        ||mission.KillSites is not {Count:>0} sites||sites.Contains(site));
            if(!here)continue;
            if(family.SettlementKills==NativeSettlementKillAuthority.Legal)return (NativeSettlementKillAuthority.Legal,mission);
            illegal??=mission;
        }
        return illegal is null?(NativeSettlementKillAuthority.None,null):(NativeSettlementKillAuthority.Illegal,illegal);
    }
    /// <summary>
    /// OWNER RULE (maintainer 2026-11-22, interim until the siren/mask design: "if nobody saw the crime it must not be recorded"; TEST 2026-11-22 a heist and a
    /// sabotage without any alarm booked Powerplay guard murders as bounties and reckless endangerment as civil claims): while the commander holds a running
    /// on-foot job whose settlement is the body site <paramref name="site"/>, every crime he commits there is covered by the job, whoever the victim is
    /// (another faction, a power's guard, security) and whatever the type: no bounty, fine, civil claim, notoriety, Wanted state or BGS crime effect.
    /// A job matches by its offer's SettlementSite; the site-less on-foot massacre (80055/80056) only at its recorded kill sites
    /// (<see cref="NativeMission.KillSites"/>). Running: not server-assigned and not in the failure chain (a retired job excepted, it still runs on the
    /// client); a massacre while its kill authority holds. Illegal is true when the job is illegal work (an illegal authority or
    /// <see cref="NativeMissionFamily.IllegalWork"/>): its one reputation loss with the settlement's owner (<see cref="SettlementRaid"/>) still applies once.
    /// A legal job wins over an illegal one at the same site. The caller asks only when <see cref="SettlementKillAuthority"/> gave none.
    /// </summary>
    internal static (bool Covered,bool Illegal,NativeMission? Mission) SiteCover(AccountState account,ulong site)
    {
        if(account.NativeMissions is not {} ledger||site==0)return (false,false,null);
        NativeMission? illegal=null;
        foreach(var mission in ledger.Active)
        {
            if(mission.ServerAssigned is not null||NativeMissionFamilies.Find(mission.Offer.Family) is not {} family
                ||family is not(NativeOnFootSettlementFamily or NativeOnFootMassacreFamily)||family.PenaltyApplied(mission)&&!family.Retired(mission))continue;
            var here=mission.Offer.SettlementSite!=0?mission.Offer.SettlementSite==site
                :family is NativeOnFootMassacreFamily&&mission.KillSites?.Contains(site)==true;
            if(!here||family is NativeOnFootMassacreFamily&&!family.KillAuthorityActive(mission))continue;
            if(family.SettlementKills!=NativeSettlementKillAuthority.Illegal&&!family.IllegalWork)return (true,false,mission);
            illegal??=mission;
        }
        return illegal is null?(false,false,null):(true,true,illegal);
    }
    /// <summary>An excused crime of a site-less massacre while it hunts: its body site is remembered (<see cref="NativeMission.KillSites"/>, bounded).</summary>
    internal static void NoteKillSite(NativeMission mission,ulong site)
    {
        if(site==0||mission.Offer.SettlementSite!=0||NativeMissionFamilies.Find(mission.Offer.Family) is not NativeOnFootMassacreFamily
            ||mission.State is not(NativeOnFootMassacreFamily.Hunting or NativeOnFootMassacreFamily.Killed)||mission.KillSites?.Contains(site)==true)return;
        var sites=mission.KillSites??[];
        if(sites.Count>=MaximumKillSites)sites.RemoveAt(0);
        sites.Add(site);mission.KillSites=sites;
    }
    /// <summary>
    /// OWNER RULE (maintainer 2026-11-10: "a small penalty, and only with those whose settlement it was"): the reputation an illegal settlement job costs with the
    /// settlement's owner (the mission's target faction), once per mission (<see cref="NativeMission.SettlementPenalised"/>), instead of any bounty,
    /// notoriety or Wanted state. POLICY size: the job's own nominal effect (option 1 reputation, the size of its abandon penalty: 3.30 for 80060),
    /// as a plain row change (no superpower share or alignment multiplier: the owner only). Returns the applied delta (0 when already taken).
    /// </summary>
    internal static double SettlementRaid(AccountState account,NativeMission mission,long now)
    {
        if(mission.SettlementPenalised)return 0;
        mission.SettlementPenalised=true;
        var faction=mission.Offer.DestinationFaction;
        var size=mission.Offer.Options.Count>0?Math.Abs(mission.Offer.Options[0].Reputation):0;
        if(faction==0||!double.IsFinite(size)||size==0)return 0;
        var before=NativeReputationServices.Value(account,faction);
        var applied=NativeReputationServices.Adjust(account,faction,-size);
        NativeReputationServices.BandMail(account,faction,mission.Offer.DestinationFactionName,before,NativeReputationServices.Value(account,faction),now);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","settlement.raid","Illegal settlement work cost the settlement owner's reputation once.",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["delta"]=applied.ToString("F6",CultureInfo.InvariantCulture)});
        return applied;
    }

    /// <summary>
    /// OWNER RULE (THG-16, maintainer 2026-11-05; deliberately NOT official behaviour: an official Massacre 80001 survives the commander's death): the
    /// commander's death fails every active interceptor test Massacre (<see cref="NativeMissionTestMode.IsInterceptorOffer"/>) that still needs kills
    /// (states 0, 3, 9, 10, 11). A mission whose count is reached (<see cref="NativeMassacreFamily.Complete"/>, <see cref="NativeMassacreFamily.Collect"/>)
    /// has succeeded and is kept, as is every ordinary Massacre and every other family (a mission whose cargo the death loses fails separately,
    /// <see cref="MissionHoldLost"/>). Called by the PUT commander/death route (ship and off-ship)
    /// inside its transaction on the first report only (a retried death returns before it), after the death state is written. The mission leaves the
    /// ledger first and then takes the normal failure penalty. No RPC87 is sent; the server no longer holds the mission, but whether the client drops
    /// it from its panel when RPC90 stops listing it is UNKNOWN: it may keep it until it fires an objective on it (PlayerDies if that inference holds,
    /// otherwise the Timeout at expiry), and that key is then closed as "no longer held" without a second penalty. A throw inside the penalty is
    /// logged and never fails the death report. The failure moves no BGS influence (no mission world on the HTTP path). Returns the failed count.
    /// </summary>
    internal static int CommanderDied(AccountState account,long now)
    {
        if(account.NativeMissions is not {} ledger||account.NativeSave is null)return 0;
        var failed=0;
        foreach(var mission in ledger.Active.ToArray())
        {
            if(!NativeMissionTestMode.IsInterceptorOffer(mission.Offer)||mission.State is NativeMassacreFamily.Complete or NativeMassacreFamily.Collect
                ||NativeMissionFamilies.Find(mission.Offer.Family) is not {} family||family.PenaltyApplied(mission))continue;
            // Owner decision 2026-11-22: kept listed as failed in the family's failure chain (NativeMissionFailureChain) when it has one.
            if(family.SweepFailureState(mission) is {} chain)mission.State=chain;else ledger.Active.Remove(mission);
            failed++;
            try{Penalty(account,ledger,mission,family,0,now,reply:false);}
            catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidDataException or OverflowException)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","interceptor.failed.death.penalty","The interceptor death-failure penalty could not be applied.",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture)},error);
            }
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","interceptor.failed.death","The commander died: the interceptor test mission fails (owner rule THG-16).",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["target"]=mission.Offer.TargetTag,
                    ["state"]=mission.State.ToString(CultureInfo.InvariantCulture),["kills"]=mission.Kills.ToString(CultureInfo.InvariantCulture)});
        }
        return failed;
    }

    /// <summary>
    /// OWNER RULE (maintainer 2026-11-21, TEST report: a rescue whose hostage was lost with the ship stayed active; mission audit 2026-11-21 A-01/WP-3). Not
    /// official evidence: no official loss of mission cargo, passengers or items is captured; the captured salvage graph 80130 has no PlayerDies objective
    /// and its state-5 CheckPlayerCargo#18 "no longer aboard" report is uncaptured (MISSIONS-NEEDS-CAPTURE.md).
    /// <para>A lost hold (<paramref name="ship"/>: destroyed with the commander, destroyed while vacant, replaced by the rebuy, or sold from storage)
    /// fails every active mission that loses something with it: mission cargo (hold rows tagged with the mission id: canisters of the cargo bridge, depot
    /// units; the salvage graph, the planetary rescue, every depot delivery with collected units aboard) and passengers (a passenger family whose cabins
    /// are in that ship). A mission with nothing in that hold (nothing collected, everything delivered, cargo in another ship, couriers, massacres, the
    /// deliver-only mining depot whose cargo is the commander's own) keeps its documented behaviour.</para>
    /// <para><paramref name="death"/>: the loss is the commander's death report. Then a mission whose current state has a PlayerDies objective is left
    /// to it (the passenger families, the on-foot find/deliver states: EVIDENCE that the client fires PlayerDies on a ship death, TEST 2026-11-20
    /// 23:37:08, and those families fail through it with their RPC87 or failure chain, dead or alive); the rebuy calls this again without
    /// <paramref name="death"/>, so a PlayerDies that never came still fails the mission there.</para>
    /// <para>The failure is <see cref="FailServerSide"/>: the family's normal failure penalty once (depot fine included). A mission whose penalty was already
    /// applied or that is server-assigned is skipped; a retried death returns before this call. The client's next objective on a removed mission (the
    /// salvage graph's CheckPlayerCargo#18 after the rebuy) gets the empty terminal close, which ends the re-armed report the client otherwise fired about
    /// every 250 ms (TEST 2026-11-21). As <see cref="CommanderDied"/>, the HTTP path moves no BGS influence. Returns the failed count.</para>
    /// </summary>
    internal static int MissionHoldLost(AccountState account,NativeShipSnapshot ship,long now,string cause,bool death)
    {
        if(account.NativeMissions is not {} ledger||account.NativeSave is null)return 0;
        var units=new Dictionary<ulong,long>();
        foreach(var row in ship.Cargo)
            if(NativeCargoDocuments.IsMission(row))units[row.Mission!.Value]=units.GetValueOrDefault(row.Mission.Value)+row.Quantity;
        var failed=0;
        foreach(var mission in ledger.Active.ToArray())
        {
            if(mission.ServerAssigned is not null||NativeMissionFamilies.Find(mission.Offer.Family) is not {} family||family.PenaltyApplied(mission))continue;
            var cargo=units.GetValueOrDefault(mission.MissionId);
            var passengers=family is NativePassengerFamily&&mission.PassengerVessel==ship.Id&&mission.PassengerVessel!=0;
            if(cargo<=0&&!passengers||death&&ClientFailsOnDeath(family,mission))continue;
            FailServerSide(account,ledger,mission,family,now,"hold-lost",new(){["cause"]=cause,["units"]=cargo.ToString(CultureInfo.InvariantCulture),
                ["passengers"]=passengers?"true":"false"});
            failed++;
        }
        return failed;
    }
    /// <summary>
    /// OWNER RULE (2026-11-21, audit A-01/F-20; POLICY): the commander's death loses the suit backpack (<see cref="NativeOnFootLocker.ClearBackpack"/>), so a
    /// mission whose item row (missionId, quantity above 0) was in <paramref name="backpack"/> fails, unless its current state has a PlayerDies objective (the
    /// client's own failure chain: EVIDENCE for the find states of collect, upload and sabotage). In practice that is the hand-in state after leaving the
    /// settlement, where the official 80086 run listed no PlayerDies (EVIDENCE) and the job would otherwise still pay. The ship locker is not lost. The
    /// on-foot defence families are left out (their encounter cargo is another branch's work, ME_Defence_Cargo). Returns the failed count.
    /// </summary>
    internal static int MissionItemsLost(AccountState account,System.Text.Json.Nodes.JsonObject backpack,long now)
    {
        if(account.NativeMissions is not {} ledger)return 0;
        var held=new HashSet<ulong>();
        foreach(var name in NativeOnFootLocker.Lists)
            if(backpack[name] is System.Text.Json.Nodes.JsonArray rows)
                foreach(var row in rows.OfType<System.Text.Json.Nodes.JsonObject>())
                    if(NativeOnFootLocker.Mission(row) is var id and not 0&&NativeOnFootLocker.Quantity(row)>0)held.Add(id);
        if(held.Count==0)return 0;
        var failed=0;
        foreach(var mission in ledger.Active.ToArray())
        {
            if(!held.Contains(mission.MissionId)||mission.ServerAssigned is not null||NativeMissionFamilies.Find(mission.Offer.Family) is not {} family
                ||family.Key is "OnFootDefence" or "OnFootDefenceCanister"||family.PenaltyApplied(mission)||ClientFailsOnDeath(family,mission))continue;
            FailServerSide(account,ledger,mission,family,now,"items-lost",new(){["cause"]="backpack"});
            failed++;
        }
        return failed;
    }
    /// <summary>Whether the mission's current state lists a PlayerDies objective this mission is served (the client fails it itself on a death).</summary>
    private static bool ClientFailsOnDeath(NativeMissionFamily family,NativeMission mission)=>
        family.Objectives.Any(spec=>spec.State==mission.State&&spec.Class==NativePassengerFamily.PlayerDies&&family.Serves(mission,spec));
    /// <summary>
    /// A failure the server decides on its own (no client objective), as the expiry sweep applies one: a family with a failure chain the client runs from a
    /// listener map (<see cref="NativeMissionFamily.SweepFailureState"/>) keeps the mission in that chain, so RPC79/RPC90 show the failure; any other mission
    /// leaves the ledger. Either way the family's normal failure penalty applies once (reply discarded). A throw inside the penalty is logged and never fails
    /// the caller (a death report or a shipyard sale).
    /// </summary>
    private static void FailServerSide(AccountState account,NativeMissionLedger ledger,NativeMission mission,NativeMissionFamily family,long now,string eventName,Dictionary<string,string?> fields)
    {
        var from=mission.State;
        var chain=family.SweepFailureState(mission);
        if(chain is {} state)mission.State=state;else ledger.Active.Remove(mission);
        try{Penalty(account,ledger,mission,family,0,now,reply:false);}
        // Any failure of the penalty is logged: it must never fail (and roll back) the death report or the sale that lost the hold.
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions",eventName+".penalty","The server-side failure penalty could not be applied.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=family.Key},error);
        }
        fields["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture);fields["family"]=family.Key;
        fields["state"]=from.ToString(CultureInfo.InvariantCulture);fields["chain"]=chain is {} c?c.ToString(CultureInfo.InvariantCulture):"";
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions",eventName+".failed","What the mission needed was lost: the mission fails (owner rule 2026-11-21).",fields);
    }

    /// <summary>
    /// POLICY until a failure is captured: a mission past its expiry plus the grace of its current state (<see cref="NativeMissionFamily.SweepGraceOf"/>: a
    /// week while the client can still report the expiry with its own Timeout or show a failure already applied, else
    /// <see cref="ExpiryGraceSeconds"/>) fails with the abandon penalty. A family with a failure chain the client runs from a listener map
    /// (<see cref="NativeMissionFamily.SweepFailureState"/>) keeps the mission in that chain, so RPC79/RPC90 show the failure; any other mission leaves
    /// the ledger (the sweep's reply is never sent). A failure chain without an expiry (those families' failed states) stays until the client closes it.
    /// </summary>
    private static void ExpireMissions(AccountState account,NativeMissionLedger ledger,long now,INativeMissionWorld? world=null)
    {
        foreach(var mission in ledger.Active.ToArray())
        {
            if(mission.ServerAssigned is not null)continue; // its owner keeps it (and renews its expiry); the sweep never fails it
            var family=NativeMissionFamilies.Find(mission.Offer.Family);
            var failed=family?.PenaltyApplied(mission)==true;
            // A state without a timer (assassinate after the kill: no Timeout objective, panel expiry 0; a failure chain of the on-foot families) does not expire.
            // The shared failure chain keeps the offer's expiry (a family's own ExpiryOf knows nothing of its states), so an unclosed failure is removed after the grace.
            var deadline=family is null||NativeMissionFailureChain.In(mission)?mission.Offer.Expiry:family.ExpiryOf(mission);
            if(deadline is not {} expiry||expiry+(family?.SweepGraceOf(mission)??ExpiryGraceSeconds)>=now)continue;
            if(family is not null&&!failed&&family.SweepFailureState(mission) is {} chain)
            {
                var from=mission.State;
                mission.State=chain;
                Penalty(account,ledger,mission,family,0,now,reply:false,world:world);
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","expired.failed","An expired mission entered its failure chain; the client shows it at its next mission refresh.",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=family.Key,
                        ["fromState"]=from.ToString(CultureInfo.InvariantCulture),["state"]=chain.ToString(CultureInfo.InvariantCulture)});
                continue;
            }
            ledger.Active.Remove(mission);
            if(family is not null&&!failed)Penalty(account,ledger,mission,family,0,now,reply:false,world:world); // the sweep's reply is never sent
        }
        if(ledger.Board is {} board)board.Offers.RemoveAll(offer=>offer.Expiry<=now);
        if(ledger.Reservations is {} reserved)
        {
            reserved.RemoveAll(offer=>offer.Expiry<=now);
            if(reserved.Count==0)ledger.Reservations=null;
        }
    }
}
