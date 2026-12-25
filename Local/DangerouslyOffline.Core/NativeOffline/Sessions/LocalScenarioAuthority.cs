using System.Collections.Immutable;
using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Server side of the scenario state-machine channel (<see cref="EdServerScenarioChannelCodec"/>): conflict zones, PowerPlay
/// convoy USS and structure scenarios (Installation_Standard). Forked per reliable group and committed with it, like the
/// resource-claim authority, so a rolled-back or retransmitted group never allocates or answers twice.
///
/// RECORDED (three private sessions, 5 starts):
/// <list type="bullet">
/// <item>RPC136 request -> RPC148 {mapped name, fresh server entity id, the request position bit for bit}.</item>
/// <item>RPC144 true (sent with the 148) -> RPC150 opener: kind 84, bag {U64[5] = the request's requester}, no payload.</item>
/// <item>RPC141 {message, accepted, flag} -> RPC152 {message, flag ? 8 : 0} (zero unless flagged; flagged = the kind-1 group events).</item>
/// <item>RPC142 {message} -> RPC153 {message}. RPC139 -> RPC149 {name, id}. RPC138 reports and RPC144 false: no reply.</item>
/// </list>
/// RECORDED START (conflict zones: Warzone_PointRace_Low_01 x2, Warzone_PointRace_High_01 x1, all identical once parameterized): with a
/// private template (<see cref="ScenarioReplayTemplates"/>) the opener is followed in the same reply by the template's batch 0 (official:
/// k24 "Battle" state and the k84 team setup; the client starts its TeamA/TeamB resource claims right after acknowledging them, 3/3), and a
/// later batch (official +5.0 s: k24, k40 teams, k15 primary objectives) goes out with the first channel call at least its delay after the
/// opener. Batches stop when the client unsubscribes (RPC144 false) or leaves.
/// LOCAL POLICY (not proven): replies are immediate (the official RPC152 followed after a ~250 ms tick); a delayed batch rides on the next
/// client call (reports come every ~3 s, so it arrives 5-8 s after the opener instead of 5.0 s); message ids and objective ids are
/// per-session counters; requester, scenario id and the RPC136 A..D values are the request's own. No other RPC150 content: the official
/// server runs the scenario Lua script (side choice, score updates, comms, rewards, end), so only the opener and the recorded opening
/// batches are sent; a scenario without a template keeps the opener only. The server never stops a scenario on its own (one recorded
/// server-initiated RPC149, trigger unknown); a repeated RPC136 for a live handle is answered with the same RPC148. The answered name
/// (<see cref="ScenarioName"/>, G-6): the recorded pair, else the script of the client's own definition table (<see cref="ScenarioDefinitions"/>, PROVEN by
/// both recorded pairs), else the name itself (recorded for every plain name); a "LUA_" name the table lacks gets the "not served" answer (itself and the
/// opener; an unanswered RPC136 was re-sent every 30 s). The server's own parent scripts start with the RPC136: the non-human signal source
/// (<see cref="ThargoidSignalScript"/>) and the POI salvage site (<see cref="ItemEncounterScript.PoiSpec"/>); a template or an owner test aid that claims
/// the start replaces them (the NHSS aid, <see cref="NhssScenarioTest"/>, matches the requested name). An undecodable call is accepted and logged,
/// never a session failure.
/// GROUND ZONE (Warzone_Settlement, GROUND-CONFLICT-ZONES.md "Battle"): with a commander id and a <see cref="NativeGroundZoneRuns"/> registry
/// the committed start of a Warzone_Settlement scenario starts the commander's zone run (factions = the request's C and D) and a committed
/// leave ends it; the run's published progress (decided by the data services, <see cref="NativeGroundZone"/>) is sent as RPC150 batches
/// (<see cref="GroundZoneScenarioEvents"/>) with the next channel call (the client reports every ~3 s; EVIDENCE: the official updates came on
/// a 3 s tick). The channel also counts each team's live humanoids and the dogfighter ships from the reports for the last stand (k15 counters,
/// k18 "Jump Now") and tells the data side when a side with a spent pool has nobody left; the outcome's tail follows 3 s later and then the zone
/// sends nothing more. EVIDENCE: the official RPC149 answered the client's RPC139 after the battle (0.6 s), not the victory; so does this one.
/// The avatar entity named by the latest RPC138 report (root bag Ids key 0) fills the templates' <c>@avatar</c>.
/// ENCOUNTERS (RPC145, <see cref="ScenarioEncounterRequest"/>): a mission's RequestEncounter objective (ME_SpawnAssTarget, ME_Onslaught, ...)
/// asks for an encounter inside the parent scenario of its RPC136 handle (Generate_Encounters). EVIDENCE (four private sessions, 10 first
/// sends): the official server answered each with one RPC148 {the requested name, a fresh id, the request position} (9 within 0.2 s, one
/// after 5.5 s); the client's RPC144 true then got a kind-84 opener for it whose requester (bag U64[5]) was the parent's (= the call's
/// commander field); a repeated RPC145 for a live encounter got no scenario reply (13 of 13). The encounter is a scenario of its own (leave stops it with the rest) under
/// a private key, because it shares the parent's client handle. The private template's "encounters" entry (<see cref="ScenarioEncounterTemplate"/>) adds
/// its recorded start batches, spawn candidates and target tag (mission id and AiOverride seed from the RPC145); ME_SpawnAssTarget and ME_Onslaught then
/// follow <see cref="EncounterScenarioScript"/> on the client's reports (target spawn retry, aggro, kill, kill count, MassacreComplete, leave) and the
/// server stops them after the leave; a stopped encounter is not restarted by a later RPC145 for the same parent, name and mission (POLICY).
/// SETTLEMENT PEOPLE (the template's "contacts" member, <see cref="EncounterScenarioScript"/>): the RPC145 ME_Delivery_Contact (the delivery recipient:
/// spawn, objectives, DeliveryAccepted on the client's hand-over) and Encounter_RespawnMissionGiver (the NPC giver back for the hand-in), and the
/// Encounter_SpawnMissionGiver this server starts itself under a Generate_Encounters parent (EVIDENCE: the official server did, with or without a
/// mission): RPC148 at the parent's position, no opener, the promotion of a reported settlement NPC (k79), and on the client's refusal a stop and
/// a new start with another NPC (bounded). A server-started giver is not remembered as finished; the parent's leave stops it with the rest.
/// </summary>
internal sealed partial class LocalScenarioAuthority
{
    /// <summary>W8 diagnostics bound: distinct report state kinds kept per AX zone.</summary>
    internal const int ZoneEntityLimit=4096;
    /// <summary>A k22 naming the point and team of the last counted capture within this time is a resend, not a new capture. EVIDENCE: the official
    /// run's shortest gap between two counted captures of one point by one team was 72 s (Charlie); both counted in its pools.</summary>
    internal const long ZoneCaptureRepeatMilliseconds=10_000;
    /// <summary>POLICY: how often a decided elimination asks the data side to settle again while its outcome has not arrived.</summary>
    internal const long ZoneSettleRetryMilliseconds=3000;
    internal const int AxZoneKindLimit=64,AxDeadLimit=2048,AxDeathLogLimit=64,AxPendingLimit=256,AxOtherLimit=256;
    /// <summary>POLICY: a settle request of the same round and stage is repeated at most this often (the data host may have been busy).</summary>
    internal const long AxSettleRetryMilliseconds=5000;
    /// <summary>POLICY: how long a reported ally death waits for the commander's own npc/kill of it before it counts as an ally kill.</summary>
    internal const long AxGraceMilliseconds=3000;
    /// <summary>A reported Thargoid death by another ship, waiting for its grace time.</summary>
    internal sealed record AxPendingDeath(ulong Object,int Points,long SeenAt);
    /// <summary>Whether a scenario is an AX conflict zone (the Lua scenarios <c>Warzone_TG_{01,Low,Med,High,VeryHigh}</c>).</summary>
    internal static bool AxZone(string name)=>NativeAxZone.IsAxLevel(name);
    internal bool ZoneFlow45{get;init;}
    internal string? GroundPoolFile{get;init;}
    // ME_Onslaught waits for the initial residents before disabling further population.
    // Recorded RPC138 root state 49 has no message id. Never carry a sighting across requests.
    // Without that report the objectives start after the limit, but the spawners stay on: stopping them in a settlement that is still
    // empty would leave nobody to fight. The official script has no limit at all.
    private const byte InitialSpawnCompleteState=49;
    private const long InitialSpawnTimeoutMs=15_000;
    private sealed record Scenario(uint Handle,string Requested,string Name,ulong Id,ulong Requester,double X,double Y,double Z,bool Opened)
    {
        internal (ulong A,ulong B,ulong C,ulong D) Values{get;init;}
        internal ScenarioReplayTemplate? Template{get;init;}
        internal int NextBatch{get;init;}
        internal long? InitialSpawnWaitSince{get;init;}
        internal bool InitialSpawnTimedOut{get;init;}
        internal long OpenedAt{get;init;}
        /// <summary>A ground zone's recorded start: the dropship wait was logged / the start was released (<see cref="DeployHold"/>).</summary>
        internal bool DeployWaitLogged{get;init;}
        internal bool DeployReleased{get;init;}
        /// <summary>A ground zone's commander side as the client reports it (RPC138 root bag Ids 26, else 27; 0 until reported).</summary>
        internal ulong Enlisted{get;init;}
        /// <summary>A ground zone whose commander enlisted with request C: the recorded team mapping (D = the player's TeamB) is mirrored by
        /// resolving @request.c / @request.d swapped, decided once when batch 0 goes out (<see cref="TeamsFor"/>).</summary>
        internal bool TeamsSwapped{get;init;}
        /// <summary>A ground zone's batch 0 went out without a reported side (<see cref="ZoneSideWaitMilliseconds"/> passed); logged once.</summary>
        internal bool SideWaitTimedOut{get;init;}
        internal bool Subscribed{get;init;}
        internal ulong ObjectiveBase{get;init;}
        internal ScenarioPose Pose{get;init;}
        /// <summary>The objective base of every sent template batch, in order.</summary>
        internal IReadOnlyList<ulong> ObjectiveBases{get;init;}=[];
        /// <summary>A ground zone's channel view (<see cref="GroundZoneScenarioEvents.View"/>): what was sent, the last-stand counts, the dogfighters, the end.</summary>
        internal GroundZoneScenarioEvents.View Zone{get;init;}=new();
        /// <summary>A ground zone's reported humanoids' teams (RPC138 object bag Strings 8) and the deaths already counted, each at most
        /// <see cref="ZoneEntityLimit"/> (oldest dropped first).</summary>
        internal ImmutableDictionary<ulong,string> ZoneTeam{get;init;}=ImmutableDictionary<ulong,string>.Empty;
        internal ImmutableQueue<ulong> ZoneTeamOrder{get;init;}=ImmutableQueue<ulong>.Empty;
        internal ImmutableHashSet<ulong> ZoneDead{get;init;}=ImmutableHashSet<ulong>.Empty;
        internal ImmutableQueue<ulong> ZoneDeadOrder{get;init;}=ImmutableQueue<ulong>.Empty;
        /// <summary>A ground zone's last counted capture per point (k22 bag Ids 3): the team and when (<see cref="ZoneCaptureRepeatMilliseconds"/>).</summary>
        internal ImmutableDictionary<ulong,(string Team,long At)> ZoneCaptures{get;init;}=ImmutableDictionary<ulong,(string Team,long At)>.Empty;
        /// <summary>The avatar the template's avatar-tagging events last named (0: none yet).</summary>
        internal ulong AvatarTagged{get;init;}
        internal bool AvatarWaitLogged{get;init;}
        /// <summary>An Operations stage scenario this authority started on its own (no RPC136): its role; null = a requested scenario.</summary>
        internal NativeOperationScenarioRole? Role{get;init;}
        /// <summary>The first client report after the opener carrying each state kind a report-gated batch of this scenario waits for.</summary>
        internal IReadOnlyDictionary<byte,long> Sightings{get;init;}=new Dictionary<byte,long>();
        /// <summary>OWNER TEST AID W8 (docs/TW-WAR-BOARDS-SPEC.md section 13.1, test W8b in 13.4): an AX zone (<c>Warzone_TG_*</c>): the client reports received while it was live
        /// and the distinct state kinds they carried (at most <see cref="AxZoneKindLimit"/>), logged once at the leave. No reply changes.</summary>
        internal int AxReports{get;init;}
        internal IReadOnlyList<byte> AxKinds{get;init;}=[];
        /// <summary>An AX zone run by the server script (<see cref="NativeAxZone"/>): its tier, and what the client was shown (null until the opener).</summary>
        internal string? AxTier{get;init;}
        internal AxZoneScenarioEvents.View? Ax{get;init;}
        internal AxZoneWaves.View? Waves{get;init;}
        internal SpaceZoneFlow.View? Space{get;init;}
        /// <summary>The AX zone's reported deaths already read (at most <see cref="AxDeadLimit"/>) and how many of them were logged (at most <see cref="AxDeathLogLimit"/>).</summary>
        internal ImmutableHashSet<ulong> AxDead{get;init;}=ImmutableHashSet<ulong>.Empty;
        internal ImmutableQueue<ulong> AxDeadOrder{get;init;}=ImmutableQueue<ulong>.Empty;
        /// <summary>Other deaths already read (AX ships, humans), so a repeated report neither logs nor rewrites them (at most <see cref="AxOtherLimit"/>).</summary>
        internal ImmutableHashSet<ulong> AxOther{get;init;}=ImmutableHashSet<ulong>.Empty;
        internal ImmutableQueue<ulong> AxOtherOrder{get;init;}=ImmutableQueue<ulong>.Empty;
        internal int AxDeathLogs{get;init;}
        /// <summary>Ally deaths waiting for their grace time (at most <see cref="AxPendingLimit"/>).</summary>
        internal ImmutableList<AxPendingDeath> AxPending{get;init;}=ImmutableList<AxPendingDeath>.Empty;
        /// <summary>An RPC145 encounter: the client handle of its parent scenario (RPC136); null = not an encounter.</summary>
        internal uint? Parent{get;init;}
        /// <summary>An RPC145 encounter's script state (mission id, seed, spawn and objective progress); null = not an encounter.</summary>
        internal EncounterScenarioScript.Run? Encounter{get;init;}
        /// <summary>A Generate_Encounters parent's mission giver: starts so far, the NPCs that refused (or died), when the next start may come, the live one.</summary>
        internal int GiverStarts{get;init;}
        internal IReadOnlyList<ulong> GiverExcluded{get;init;}=[];
        internal long GiverRetryAt{get;init;}
        internal uint? GiverLive{get;init;}
        /// <summary>A server-started giver's start time (<see cref="EncounterScenarioScript.GiverStallMilliseconds"/>).</summary>
        internal long StartedAt{get;init;}
        /// <summary>A Generate_Encounters parent: the avatar its BackpackChanged event generator (k9) was last sent for (0: none yet).</summary>
        internal ulong GeneratorAvatar{get;init;}
        /// <summary>A Generate_Encounters parent at an offline settlement: its scavenger dropship spawner (<see cref="ParentScavengerScript"/>); null: none.</summary>
        internal ParentScavengerScript.State? Scavengers{get;init;}
    }
    /// <summary>
    /// The entered operation's stage progress in this session (OPERATIONS.md 5d): the stage index last sent in RPC108, whether the brief was
    /// left, the deaths already handled and the live stage scenarios (handles into <see cref="scenarios"/>).
    /// </summary>
    private sealed record OperationRun(uint OperationId,NativeOperationStartRecord Record,NativeOperationStages Stages,uint Stage,bool BriefDone,int Deaths)
    {
        internal uint? Brief{get;init;}
        internal uint? Transit{get;init;}
        internal uint? StageScenario{get;init;}
        internal long StageStartedAt{get;init;}
        // ---- chain stages (a joined-run start, OPERATIONS.md section 8); StageScenario is the live chain stage ----
        /// <summary>Index of the next chain stage to start, and of the last one started (-1: none).</summary>
        internal int ChainNext{get;init;}
        internal int ChainCurrent{get;init;}=-1;
        internal long ChainStartedAt{get;init;}
        /// <summary>The first report carrying the undock state since the last chain start (long.MinValue: none yet).</summary>
        internal long UndockAt{get;init;}=long.MinValue;
        /// <summary>The previous chain stage the server stops at the recorded delay after the next one started.</summary>
        internal (uint Handle,long At)? ChainStop{get;init;}
        /// <summary>RPC110 updates of the current chain stage already sent.</summary>
        internal int WingsSent{get;init;}
        /// <summary>Extraction docking grants already seen (NativeOperationSite.Dockings) and when the first new one was seen.</summary>
        internal int Dockings{get;init;}
        internal long DockedAt{get;init;}=long.MinValue;
        /// <summary>The completion fired (its RPC108/RPC114 go out after the completion batch of the same call), and when.</summary>
        internal bool Completed{get;init;}
        internal bool CompletionPending{get;init;}
        internal long CompletedAt{get;init;}
        /// <summary>The seconds every replayed RPC110 time of this run moves by (<see cref="SendState"/>; null: no time-bearing RPC110 sent yet).</summary>
        internal long? TimeShift{get;init;}
        /// <summary>The last RPC110 sent in this run as it went out (readdressed and rebased); null: none yet.</summary>
        internal NativeMissionReply? LastState{get;init;}
    }
    /// <summary>POLICY (EVIDENCE 1 of 1, run 1 of full-20261113-023323): the official completion (Generic_Success, RPC108 stage 4, RPC114) came
    /// 14.4 s after the client's DockingBays claim at the extraction runner (owner 127000512; the last wing member to dock); offline the grant of that
    /// grant starts this delay (the approach and touchdown).</summary>
    internal const long CompletionAfterDockingMilliseconds=14_000;
    /// <summary>The operation's faction map (NativeOperationSite.Factions), refreshed with every look at the site.</summary>
    private IReadOnlyDictionary<ulong,ulong> factionMap=new Dictionary<ulong,ulong>();
    /// <summary>Handles of the scenarios the server starts itself (clients count their RPC136 handles from 1).</summary>
    private const uint ServerHandleBase=0x8000_0000;
    /// <summary>Private keys of the RPC145 encounters (their wire handle is the parent's): below the server handles, far above client handles.</summary>
    private const uint EncounterHandleBase=0x4000_0000;
    /// <summary>POLICY timings of the operation stage script (EVIDENCE values in parentheses; the official server ran on its own tick, these ride on
    /// the next channel call at or after the delay): the stage scenario starts after the transit opener (1.0 s, 2 of 2), the transit stops after
    /// the stage scenario started (3.0 s and 2.0 s).</summary>
    internal const long TransitToStageMilliseconds=1000,TransitStopMilliseconds=2000;
    internal sealed record Decision(string Kind,string Message,IReadOnlyDictionary<string,string?> Fields);

    /// <summary>Recorded request -> scenario name pairs whose rule is not derivable (1/1: the PowerPlay convoy USS).</summary>
    private static readonly IReadOnlyDictionary<string,string> RecordedNames=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["LUA_USS_PowerPlay_Convoy_Encounter_NOP_Traders_AmbushNOP_Timer"]="USS_PowerPlay_Convoy_Encounter",
    };

    private readonly Dictionary<uint,Scenario> scenarios;
    private ulong nextMessage;
    private ulong nextObjective;
    private ulong localIds;
    private readonly ScenarioReplayTemplates? templates;
    /// <summary>The owner Thargoid encounter test group (<see cref="ThargoidEncounterTest"/>), or null: off.</summary>
    private readonly string? thargoidEncounterGroup;
    /// <summary>The owner NHSS scenario test group (<see cref="NhssScenarioTest"/>), or null: off.</summary>
    private readonly string? nhssGroup;
    /// <summary>THG-17: the allied group sent after the encounter / NHSS test group (<see cref="ThargoidEncounterTest.Allies"/>), or null: none.</summary>
    private readonly string? thargoidEncounterAllies,nhssAllies;
    /// <summary>The owner scenario test (<see cref="ThargoidScenarioTest"/>), or null: off. Its group goes out at most once per session.</summary>
    private readonly ThargoidScenarioTest.Selection? thargoidScenario;
    private bool thargoidScenarioSent;
    /// <summary>The target tag of the commander's accepted interceptor test mission, read at request time for the "mission" switch value
    /// (<see cref="ThargoidEncounterTest.FollowMission"/>); null: none known.</summary>
    private readonly Func<string?>? missionTarget;
    private readonly Func<long> clock;
    private readonly List<Decision> decisions=[];
    private readonly List<Action> effects=[];
    private readonly NativeGroundZoneRuns? zones;
    /// <summary>AX zone runs (null: no AX zone script) and the AX zone mode (<see cref="NativeAxZone.Variable"/>; Off: opener only).</summary>
    private readonly NativeAxZoneRuns? axZones;
    private readonly NativeAxZoneMode axMode;
    /// <summary>The missions-session and HTTP facts for this commander (<see cref="NativeScenarioFeeds"/>; null: user 0, none).</summary>
    private readonly NativeScenarioFeeds? feeds;
    private readonly uint user;
    private ulong avatar;
    /// <summary>A report named the avatar since the last leave (the settlement generator never names a previous visit's entity).</summary>
    private bool avatarReported;
    /// <summary>The entered operation with recorded stages (NativeOperationsServices.Site), read on every island and channel call; null: none.</summary>
    private readonly Func<NativeOperationSite?>? operationSite;
    private OperationRun? operation;
    private uint nextServerHandle;
    private uint nextEncounterHandle;
    /// <summary>Encounters the server stopped after their leave or failure (parent handle, name, mission): a later RPC145 for the same three is not answered
    /// until the client leaves the instance (cleared on RPC139; bounded).</summary>
    private IReadOnlyList<(uint Parent,string Name,ulong Mission)> finished=[];
    /// <summary>The humanoids and deaths reported in the current settlement (every report, cleared on leave), for the onslaught's kills and fallback.</summary>
    private EncounterScenarioScript.Settlement settlement=EncounterScenarioScript.Settlement.Empty;
    internal const int MaximumFinishedEncounters=64;

    /// <param name="templates">Private recorded-start templates (null: opener only).</param>
    /// <param name="clock">Milliseconds that time the delayed template batches (default: process ticks).</param>
    /// <param name="zones">Ground zone runs (null: no zone progress); <paramref name="user"/> the commander's native id (0: none).</param>
    /// <param name="operationSite">The entered operation's recorded stages (null: no Operations stage script).</param>
    /// <param name="axZones">AX zone runs (null, or <paramref name="user"/> 0: the AX zone gets the opener only); <paramref name="axMode"/> Off also.</param>
    /// <param name="feeds">The missions-session and HTTP facts (null: the process's shared feeds); with <paramref name="user"/> 0 none (the POI salvage then
    /// waits for its mission, the upload has no safety net, the hunt places no respawn).</param>
    internal LocalScenarioAuthority(ScenarioReplayTemplates? templates=null,Func<long>? clock=null,NativeGroundZoneRuns? zones=null,uint user=0,
        string? thargoidEncounterGroup=null,string? nhssGroup=null,Func<string?>? missionTarget=null,string? thargoidEncounterAllies=null,string? nhssAllies=null,
        Func<NativeOperationSite?>? operationSite=null,ThargoidScenarioTest.Selection? thargoidScenario=null,NativeAxZoneRuns? axZones=null,
        NativeAxZoneMode axMode=NativeAxZoneMode.Tiers,NativeSettlementStates? settlementStates=null,NativeScenarioFeeds? feeds=null,NativeSettlementAlarms? alarms=null)
        :this([],1,1,0,templates,clock??(()=>Environment.TickCount64),zones,user,0,thargoidEncounterGroup,nhssGroup,missionTarget,thargoidEncounterAllies,nhssAllies,operationSite,thargoidScenario,
            axZones,axMode,feeds??NativeScenarioFeeds.Shared){this.settlementStates=settlementStates??NativeSettlementStates.Shared;this.alarms=alarms??NativeSettlementAlarms.Shared;}
    /// <summary>The served settlement states the parent's scavenger spawner reads (<see cref="NativeSettlementStates.Shared"/> unless a test passes its own).</summary>
    private NativeSettlementStates settlementStates=NativeSettlementStates.Shared;
    /// <summary>DIAGNOSTIC (docs/justice/SETTLEMENT-ALARM.md): the settlement alarm probe (<see cref="NativeSettlementAlarms.Shared"/> unless a test passes its own)
    /// and the settlement site this authority last announced to it (0: none since the last leave).</summary>
    private NativeSettlementAlarms alarms=NativeSettlementAlarms.Shared;
    private ulong alarmVisit;
    /// <summary>Tests only: runs after the alarm probe read a report (a throw there exercises the degradable-error path); null in production.</summary>
    internal Action<ScenarioReport>? ReportObservedForTests{get;set;}
    private LocalScenarioAuthority(Dictionary<uint,Scenario> scenarios,ulong nextMessage,ulong nextObjective,ulong localIds,ScenarioReplayTemplates? templates,Func<long> clock,
        NativeGroundZoneRuns? zones,uint user,ulong avatar,string? thargoidEncounterGroup,string? nhssGroup,Func<string?>? missionTarget,
        string? thargoidEncounterAllies,string? nhssAllies,Func<NativeOperationSite?>? operationSite,ThargoidScenarioTest.Selection? thargoidScenario,
        NativeAxZoneRuns? axZones,NativeAxZoneMode axMode,NativeScenarioFeeds? feeds)
    {this.feeds=user==0?null:feeds;this.thargoidScenario=thargoidScenario;this.scenarios=scenarios;this.nextMessage=nextMessage;this.nextObjective=nextObjective;this.localIds=localIds;this.templates=templates;this.clock=clock;
        this.zones=user==0?null:zones;this.user=user;this.avatar=avatar;this.thargoidEncounterGroup=thargoidEncounterGroup;this.nhssGroup=nhssGroup;this.missionTarget=missionTarget;
        this.thargoidEncounterAllies=thargoidEncounterAllies;this.nhssAllies=nhssAllies;this.operationSite=operationSite;
        this.axZones=user==0||axMode==NativeAxZoneMode.Off?null:axZones;this.axMode=axMode;}
    internal LocalScenarioAuthority Fork()=>new(new(scenarios),nextMessage,nextObjective,localIds,templates,clock,zones,user,avatar,thargoidEncounterGroup,nhssGroup,missionTarget,
        thargoidEncounterAllies,nhssAllies,operationSite,thargoidScenario,axZones,axMode,feeds)
        {operation=operation,nextServerHandle=nextServerHandle,nextEncounterHandle=nextEncounterHandle,thargoidScenarioSent=thargoidScenarioSent,finished=finished,settlement=settlement,avatarReported=avatarReported,
         settlementStates=settlementStates,alarms=alarms,alarmVisit=alarmVisit,UnixClock=UnixClock,StateRebaser=StateRebaser,Anchors=Anchors,
         DeployWaitMilliseconds=DeployWaitMilliseconds,AboardDropship=AboardDropship,ZoneFlow45=ZoneFlow45,GroundPoolFile=GroundPoolFile};
    /// <summary>The game clock in Unix seconds: the clock of the <c>/2.0/server/time</c> reply the client syncs to (<see cref="OfflineGameData.UnixNow"/>;
    /// tests pin it). Replayed RPC110 times are rebased onto it (<see cref="SendState"/>).</summary>
    internal Func<long> UnixClock{get;set;}=OfflineGameData.UnixNow;
    /// <summary>The RPC110 rebase (<see cref="EdServerOperationsStartCodec.Rebase"/>; tests replace it to exercise the fallback). A rebase that
    /// fails (InvalidDataException, e.g. a re-encode of another size) falls back to <see cref="EdServerOperationsStartCodec.Readdress"/>.</summary>
    internal Func<byte[],int,uint,long,(byte[] Payload,bool Rebased)> StateRebaser{get;set;}=(payload,bits,id,seconds)=>EdServerOperationsStartCodec.Rebase(payload,bits,id,seconds);
    private (byte[] Payload,bool Rebased) StateRebase(byte[] payload,int bits,uint operationId,long seconds)
    {
        try{return StateRebaser(payload,bits,operationId,seconds);}
        catch(InvalidDataException error)
        {
            Log("operation.state.fallback","RPC110 rebase failed; sent readdressed only, its times stay as recorded.",("bits",bits.ToString()),("error",error.Message));
            return (EdServerOperationsStartCodec.Readdress(payload,bits,operationId),false);
        }
    }
    internal int ActiveScenarios=>scenarios.Count;
    /// <summary>Humanoids remembered for the current settlement (diagnostics and tests).</summary>
    internal int SettlementHumanoids=>settlement.Humanoids.Count;
    /// <summary>The Thargoid deaths the live AX zones remember (diagnostics and tests).</summary>
    internal int AxRemembered=>scenarios.Values.Sum(s=>s.AxDead.Count);
    /// <summary>
    /// The session ends (application disposed: a disconnect, a revoke or a transport reset): every live ground-zone scenario of this authority ends its
    /// commander's run, as its RPC139 would have. POLICY: a client that vanished without leaving must not leave a run that a later on-foot death at the
    /// same battlesite would still count (bonds kept). <see cref="NativeGroundZoneRuns.Leave"/> matches the scenario id, so only this session's runs end (a counted, undecided elimination is settled first).
    /// </summary>
    internal void Close()
    {
        if(axZones is not null)foreach(var scenario in scenarios.Values.Where(value=>value.AxTier is not null))axZones.End(user,scenario.Id);
        if(zones is null)return;
        foreach(var scenario in scenarios.Values.Where(value=>value.Name==NativeGroundZone.Scenario))zones.Leave(user,scenario.Id);
    }

    /// <summary>How a requested name was mapped (<see cref="Mapping"/>): the recorded pair, the client's definition table, identity for a name outside the
    /// table (EVIDENCE for every plain name), or "not-served" for a "LUA_" name outside the table.</summary>
    internal const string MappedRecorded="recorded",MappedTable="table",MappedIdentity="identity",MappedNotServed="not-served";
    /// <summary>
    /// The scenario name answered for a requested name (G-6, docs/missions REMAINING-2026-11-21 sections 1, 3, 6): the recorded LUA_ pair, else the
    /// definition's script in the client's table (<see cref="ScenarioDefinitions"/>, case ignored; PROVEN by both recorded pairs), else the name itself.
    /// A "LUA_" name the table lacks gets the "not served" answer of this server (script-coverage: "opener only, a plain name is answered with itself"):
    /// RPC148 with the name itself and the opener, never silence (the client re-asked an unanswered RPC136 every 30 s).
    /// </summary>
    internal static string ScenarioName(string requested)=>RecordedNames.TryGetValue(requested,out var name)?name:ScenarioDefinitions.Find(requested)?.Script??requested;
    /// <summary>The mapping kind of <see cref="ScenarioName"/> (one of the Mapped* constants).</summary>
    internal static string Mapping(string requested)=>RecordedNames.ContainsKey(requested)?MappedRecorded:ScenarioDefinitions.Find(requested) is not null?MappedTable
        :requested.StartsWith("LUA_",StringComparison.OrdinalIgnoreCase)?MappedNotServed:MappedIdentity;

    /// <summary>
    /// Handles one controller call of the channel. Returns null when <paramref name="call"/> is not a channel method, otherwise
    /// the push envelopes to send in order (possibly none). The caller owns and disposes the returned envelopes.
    /// </summary>
    internal IReadOnlyList<EdServerCallEnvelope>? Handle(EdServerCallEnvelope call,bool aligned,ulong controller,Func<ulong>? allocate)
    {
        ArgumentNullException.ThrowIfNull(call);
        if(call.PayloadBits<8)return null;
        byte[] payload=call.CopyPayload();
        try
        {
            var method=payload[0];
            if(!EdServerScenarioChannelCodec.IsClientMethod(method))return null;
            var replies=new List<EdServerCallEnvelope>();
            try
            {
                // Effects are per authority and accumulate over every command of the reliable group: a failed call drops only the effects it
                // queued itself (the tail past this mark), never those of the group's earlier, successful commands.
                var mark=effects.Count;var visitMark=alarmVisit;
                try{Dispatch(method,payload,call.PayloadBits,aligned,controller,allocate,replies);}
                catch(Exception error)when(IsDegradable(error))
                {
                    // A grammar this build has not seen, or a template value this run does not have (ScenarioReplayTemplates: "Encounter seed is
                    // unknown."): accept the call without reply instead of rolling back the group (InvalidOperationException would even revoke the
                    // session). Its own effects are dropped.
                    // The alarm probe's visit marker goes back with the dropped Enter/Leave effects, so the next report announces the visit again.
                    foreach(var reply in replies)reply.Dispose();replies.Clear();DropEffectsFrom(mark);alarmVisit=visitMark;
                    Log("unparsed","Scenario channel call did not decode; accepted without reply.",("rpcMethod",method.ToString()),
                        ("payloadBits",call.PayloadBits.ToString()),("error",error.GetType().Name+": "+error.Message));
                }
                // The timed steps ride on every channel call, a call that did not decode included (it still marks the time).
                var steps=new List<EdServerCallEnvelope>();var stepsMark=effects.Count;
                try{OperationSteps(controller,allocate,steps);SendDueBatches(controller,steps);OperationCompletion(controller,steps);GiverStarts(controller,allocate,steps);
                    var generators=ParentGenerators(controller,steps);ParentScavengers(controller,steps);EncounterSteps(controller,steps);replies.AddRange(steps);CommitGenerators(generators);}
                catch(Exception error)when(IsDegradable(error))
                {
                    foreach(var reply in steps)reply.Dispose();DropEffectsFrom(stepsMark);
                    Log("unparsed","Scenario steps could not be built; none sent with this call.",("rpcMethod",method.ToString()),("error",error.GetType().Name+": "+error.Message));
                }
                catch{foreach(var reply in steps)reply.Dispose();throw;}
            }
            catch{foreach(var reply in replies)reply.Dispose();throw;}
            return replies;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload.AsSpan());
        }
    }

    /// <summary>Failures of one channel call that degrade to "accepted without reply": malformed grammar, an argument out of range, a template
    /// value the run does not have, checked arithmetic. Anything else (out of memory, ...) still rolls the group back.</summary>
    private static bool IsDegradable(Exception error)=>error is InvalidDataException or ArgumentException or InvalidOperationException or OverflowException;
    private void DropEffectsFrom(int mark){if(effects.Count>mark)effects.RemoveRange(mark,effects.Count-mark);}

    private void Dispatch(byte method,byte[] payload,int bits,bool aligned,ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies)
    {
        switch(method)
        {
            case EdServerScenarioChannelCodec.RequestMethod:
            {
                var request=EdServerScenarioChannelCodec.ReadRequest(payload,bits,aligned);
                if(!scenarios.TryGetValue(request.Handle,out var scenario))
                {
                    // The answered name (G-6): the recorded pair, the client's definition table, else the name itself. NHSS test (owner aid): matched on the
                    // requested name (the table maps its LUA_ names to the script), it keeps its group as before and replaces the served signal script.
                    var nhss=nhssGroup is not null&&NhssScenarioTest.Matches(request.Name);
                    var mapped=ScenarioName(request.Name);var mapping=Mapping(request.Name);
                    // Info, with the name: the next live test reveals which LUA_ names the client asks for that its own table lacks.
                    if(mapping==MappedNotServed)Log("request.not-served","Scenario request with a LUA_ name the client's definition table lacks; answered with the name itself (opener only).",
                        ("requested",request.Name),("handle",request.Handle.ToString()));
                    // "mission" (FollowMission) resolves here, at request time, to the accepted interceptor mission's target group.
                    var encounterGroup=ThargoidEncounterTest.Resolve(thargoidEncounterGroup,missionTarget);
                    var signalGroup=ThargoidEncounterTest.Resolve(nhssGroup,missionTarget);
                    // THG-17: the allied group rides only with a resolved Thargoid group (none is sent without one).
                    var template=templates?.Find(mapped) ?? (encounterGroup is {} group ? ThargoidEncounterTest.For(mapped,request.Pose,group,thargoidEncounterAllies) : null)
                        ?? (nhss&&signalGroup is {} selected ? ThargoidEncounterTest.GroupTemplate(mapped,request.Pose,selected,nhssAllies) : null);
                    if(ZoneFlow45&&template is null&&mapped==SpaceZoneFlow.Medium)
                        template=SpaceZoneFlow.MediumStart(templates?.Find(SpaceZoneFlow.Low));
                    else if(ZoneFlow45)template=SpaceZoneFlow.Paced(template);
                    // Scenario test: one fixed group, once per session, only for the selected plain scene and only when nothing above claimed the start.
                    if(template is null&&thargoidScenario is {} chosen&&ThargoidScenarioTest.Matches(chosen,mapped))
                    {
                        if(thargoidScenarioSent)Log("thargoid-scenario.spent","Scenario test group was already sent this session; none sent.",("scenario",mapped),("handle",request.Handle.ToString()));
                        else
                        {
                            template=ThargoidEncounterTest.GroupTemplate(mapped,request.Pose,chosen.Group);thargoidScenarioSent=true;
                            Log("thargoid-scenario.group","Scenario test group goes out with the opener.",("scenario",mapped),("group",chosen.Group),("handle",request.Handle.ToString()));
                        }
                    }
                    if(template is null&&(thargoidEncounterGroup==ThargoidEncounterTest.FollowMission&&encounterGroup is null&&ThargoidEncounterTest.IsEncounter(mapped)
                        ||nhssGroup==ThargoidEncounterTest.FollowMission&&signalGroup is null&&nhss))
                        Log("thargoid.mission.none","Thargoid test follows the accepted mission, but no interceptor test mission is known; no group sent.",
                            ("scenario",mapped),("handle",request.Handle.ToString()));
                    var groundPool=zones is not null&&mapped==NativeGroundZone.Scenario
                        ?GroundZoneScenarioEvents.ConfigurePool(ref template,GroundPoolFile):NativeGroundZone.Pool;
                    scenario=new(request.Handle,request.Name,mapped,Allocate(allocate),request.Requester,request.Pose.X,request.Pose.Y,request.Pose.Z,false)
                        {Values=(request.A,request.B,request.C,request.D),Pose=request.Pose,Template=template};
                    // The server's own parent scripts (a Thargoid signal source, a POI salvage site), unless a template or a test aid claimed the start.
                    if(template is null&&ParentScript(request,mapped,scenario.Id) is {} script)scenario=scenario with{Encounter=script};
                    // The settlement parent's scavenger spawner (ParentScavengerScript): RPC136 B is the settlement's bodysiteId (PROVEN+REC 18 of 18).
                    if(mapped==EncounterScenarioScript.Parent)
                    {
                        var served=settlementStates.State(user,request.B);
                        scenario=scenario with{Scavengers=ParentScavengerScript.Begin(served)};
                        Log("parent.state","Settlement parent: the served settlement state is read.",("scenarioId",scenario.Id.ToString()),("state",served??"unknown"),
                            ("scavengers",scenario.Scavengers is null?"off":"on"));
                    }
                    scenarios[request.Handle]=scenario;
                    // F2 (GROUND-CONFLICT-ZONES.md "Settlement height"): a settlement script's request pose is the client's own base origin (pose anchor =
                    // the body address, B = the served bodysiteId; EVIDENCE: 1.5 m from the official arrival where we served 1,874 m below it). Learned after
                    // the commit, for every commander, so the next document and dropship/taxi booking of that site stand on the client's ground.
                    if(Anchors is {} anchorStore&&(mapped==EncounterScenarioScript.Parent||mapped==NativeGroundZone.Scenario)&&request.B!=0)
                    {
                        var (pose,site,learnedAt)=(request.Pose,request.B,UnixClock());
                        effects.Add(()=>anchorStore.Learn(pose.Anchor,site,pose.X,pose.Y,pose.Z,learnedAt));
                    }
                    if(zones is not null&&mapped==NativeGroundZone.Scenario)
                    {
                        var (id,c,d)=(scenario.Id,request.C,request.D);
                        effects.Add(()=>zones.Start(user,id,c,d,groundPool));
                        Log("zone.start","Ground conflict zone run started.",("scenarioId",id.ToString()),("pool",groundPool.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    if(axZones is not null&&NativeAxZone.TierOf(mapped) is {} axTier)
                    {
                        var id=scenario.Id;
                        scenarios[request.Handle]=scenario=scenario with{AxTier=axTier};
                        var mixed=ZoneFlow45&&axMode==NativeAxZoneMode.Tiers&&scenario.Template is null;
                        effects.Add(()=>axZones.Start(user,id,axTier,mixed));
                        Log("ax-zone.start","AX conflict zone run started (server script: stages, score, end).",("scenario",mapped),("scenarioId",id.ToString()),
                            ("tier",axTier),("mode",axMode.ToString()));
                    }
                    Log("request","Scenario requested; started.",("requested",request.Name),("scenario",scenario.Name),("handle",request.Handle.ToString()),
                        ("scenarioId",scenario.Id.ToString()),("mapping",mapping),("nhssTest",nhss?"on":null),("script",scenario.Encounter?.Script.ToString()),
                        ("hunt",scenario.Encounter?.Script==EncounterScenarioScript.Kind.Signal?missionTarget?.Invoke():null));
                }
                else Log("request.repeat","Scenario request repeated for a live handle; started reply re-sent.",("requested",request.Name),("handle",request.Handle.ToString()));
                replies.Add(EdServerScenarioChannelCodec.CreateStarted(controller,scenario.Name,scenario.Id,scenario.X,scenario.Y,scenario.Z));
                break;
            }
            case EdServerScenarioChannelCodec.EncounterMethod:
            {
                var encounter=EdServerScenarioChannelCodec.ReadEncounter(payload,bits,aligned);
                var request=encounter.Request;
                if(scenarios.Values.FirstOrDefault(s=>s.Parent==request.Handle&&s.Requested==request.Name) is {} live)
                {
                    // EVIDENCE: 13 of 13 official repeats for a live encounter got no RPC148. Another mission for the same parent and name cannot happen
                    // officially (one mission per settlement; the mission board refuses a second one): warned, then treated as a repeat.
                    if(live.Encounter is {} run&&run.Mission!=encounter.Mission)
                        Log("encounter.other-mission","Encounter request from another mission for a live encounter; no reply, the live encounter keeps its mission.",
                            ("requested",request.Name),("parentHandle",request.Handle.ToString()),("scenarioId",live.Id.ToString()));
                    // TEST 337337: a contact requested before the settlement opened never produced a target.
                    // A second request after disembarkation can re-arm this one missing person, never the encounter itself.
                    else if(live.Opened&&live.Subscribed&&live.Encounter is
                        {Script:EncounterScenarioScript.Kind.Contact,Mission:>0,Spawn:EncounterScenarioScript.SpawnState.Pending or EncounterScenarioScript.SpawnState.Exhausted,
                         PreviousContactMessage:0,SpawnMessage:>0,ContactRequestedAt:>=0,Entity:0,Announced:false,HandoverSeen:false,FailedSent:false,Complete:false} pending
                        &&clock()-pending.ContactRequestedAt>=15_000&&pending.Seed==EncounterScenarioScript.Seed(encounter.Overrides))
                    {
                        scenarios[live.Handle]=live with{Encounter=pending with{Spawn=EncounterScenarioScript.SpawnState.Idle,
                            PreviousContactMessage=pending.SpawnMessage,NextSpawn=0}};
                        Log("encounter.contact.retry","Retrying an unconfirmed delivery recipient after a repeated request.",
                            ("scenario",live.Name),("previous",pending.Spawn.ToString()));
                    }
                    else Log("encounter.repeat","Encounter request repeated for a live encounter; no reply (as officially).",("requested",request.Name),
                        ("parentHandle",request.Handle.ToString()),("scenarioId",live.Id.ToString()),("spawn",live.Encounter?.Spawn.ToString()));
                    break;
                }
                if(finished.FirstOrDefault(f=>f.Parent==request.Handle&&f.Name==request.Name) is {Name:not null} done)
                {
                    // The same safety net after the server's stop: no new encounter for this parent and name in this instance. The list is cleared on
                    // the leave (RPC139), so a return to the settlement starts the encounter again (an item job's item is placed again).
                    Log(done.Mission==encounter.Mission?"encounter.finished":"encounter.other-mission",
                        "Encounter request for an encounter the server already stopped; no reply.",("requested",request.Name),("parentHandle",request.Handle.ToString()));
                    break;
                }
                // POLICY (never recorded): without a live parent the encounter still starts, with the call's commander as requester.
                var parent=scenarios.TryGetValue(request.Handle,out var found)&&found.Parent is null?found:null;
                var handle=EncounterHandleBase+nextEncounterHandle++;
                var seed=EncounterScenarioScript.Seed(encounter.Overrides);
                var shapes=templates?.FindEncounter(request.Name);
                if(shapes is {UsesSeed:true}&&seed is null)
                {
                    // Never a recorded seed: without the request's own seed the recorded shapes are not used at all.
                    Log("encounter.seed-missing","Encounter template needs the AiOverride seed, but the request carries none; template not used.",("requested",request.Name));
                    shapes=null;
                }
                // The settlement faction of the parent Generate_Encounters (its C; official: the faction id of every settlement NPC in the reports).
                var faction=parent is {Values.C:not (0 or ulong.MaxValue)}?parent.Values.C:0;
                var kind=EncounterScenarioScript.For(request.Name);
                if(kind==EncounterScenarioScript.Kind.Giver)
                {
                    // The mission giver is the server's own start (EVIDENCE: never requested); a request for it is answered like an unknown encounter.
                    kind=EncounterScenarioScript.Kind.None;shapes=null;
                }
                var texts=kind is EncounterScenarioScript.Kind.Contact or EncounterScenarioScript.Kind.Respawn or EncounterScenarioScript.Kind.Defence
                    or EncounterScenarioScript.Kind.Item?EncounterScenarioScript.Texts(encounter.Overrides):EncounterScenarioScript.RequestTexts.None;
                if(shapes is not null&&(shapes.UsesItem&&texts.Item is null||shapes.UsesGiver&&texts.Giver is null))
                    Log("encounter.request-missing","Encounter template needs a value the request does not carry; those events are not sent.",("requested",request.Name),
                        ("item",shapes.UsesItem?texts.Item is null?"missing":"request":null),("giver",shapes.UsesGiver?texts.Giver is null?"missing":"request":null));
                var script=new EncounterScenarioScript.Run(kind,encounter.Mission,seed,faction,
                    kind==EncounterScenarioScript.Kind.Assassination?EncounterScenarioScript.WithEveryTargetPlace(shapes?.Spawns??[]):shapes?.Spawns??[],shapes?.TargetTag)
                    {People=kind is EncounterScenarioScript.Kind.Contact or EncounterScenarioScript.Kind.Respawn?shapes:null,Texts=texts,
                     Defence=kind==EncounterScenarioScript.Kind.Defence?DefenceEncounterScript.Begin(texts,encounter.Mission):null,
                     Item=kind==EncounterScenarioScript.Kind.Item?ItemEncounterScript.Begin(request.Name,encounter.Overrides,texts):null};
                var scenario=new Scenario(handle,request.Name,request.Name,Allocate(allocate),parent?.Requester??encounter.Commander,
                    request.Pose.X,request.Pose.Y,request.Pose.Z,false)
                    {Values=(request.A,request.B,request.C,request.D),Pose=request.Pose,Parent=request.Handle,
                     // Start batches that need a request text the request lacks are not sent at all (never a recorded value).
                     Template=shapes is null?templates?.Find(request.Name):shapes.Start is {} batches&&batches.Batches.SelectMany(b=>b.Events).Any(e=>
                         texts.Item is null&&e.UsesText(ScenarioReplayTemplates.ItemText)||texts.Giver is null&&e.UsesText(ScenarioReplayTemplates.GiverText))?null:shapes.Start,
                     Encounter=script};
                scenarios[handle]=scenario;
                Log("encounter","Encounter requested (RPC145); started.",("requested",request.Name),("parentHandle",request.Handle.ToString()),
                    ("parent",parent?.Name??"missing"),("scenarioId",scenario.Id.ToString()),("recordedStart",scenario.Template is null?"none (opener only)":"template"),
                    ("script",script.Script.ToString()),("spawns",script.Spawns.Count.ToString()),("seed",seed is null?"none":"request"),
                    ("faction",faction==0?"unknown":"parent"));
                replies.Add(EdServerScenarioChannelCodec.CreateStarted(controller,scenario.Name,scenario.Id,scenario.X,scenario.Y,scenario.Z));
                // POLICY: an onslaught, assassination or defence must not have a friendly giver among its people.
                if(EncounterScenarioScript.Hostile(request.Name))
                    StopGivers(controller,replies,"hostile-encounter",exclude:false,held:EncounterScenarioScript.Defence(request.Name));
                break;
            }
            case EdServerScenarioChannelCodec.SubscribeMethod:
            {
                var active=EdServerScenarioChannelCodec.ReadSubscribe(payload,bits,aligned);
                if(!active)
                {
                    foreach(var scenario in scenarios.Values.ToArray())scenarios[scenario.Handle]=scenario with{Subscribed=false};
                    Log("unsubscribe","Scenario subscription cleared (no reply).");break;
                }
                foreach(var scenario in scenarios.Values.Where(s=>s.Opened).ToArray())scenarios[scenario.Handle]=scenario with{Subscribed=true};
                foreach(var scenario in scenarios.Values.Where(s=>!s.Opened).OrderBy(s=>s.Id).ToArray())
                {
                    if(scenario.Encounter is {Script:EncounterScenarioScript.Kind.Giver})
                    {
                        // EVIDENCE: 15 of 18 official mission givers got no k84 opener; the promotion follows on its own.
                        scenarios[scenario.Handle]=scenario with{Opened=true,Subscribed=true,OpenedAt=clock()};
                        continue;
                    }
                    var message=nextMessage++;
                    replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,EdServerScenarioChannelCodec.Opener(message,scenario.Id,scenario.Requester)));
                    // The first ship roster can arrive before the delayed objective batch, including
                    // in the very report that releases it. Subsequent hits only carry a ship reference.
                    scenarios[scenario.Handle]=scenario with{Opened=true,Subscribed=true,OpenedAt=clock(),ObjectiveBase=0,
                        Space=ZoneFlow45&&scenario.Template is {} spaceTemplate?SpaceZoneFlow.Begin(spaceTemplate):null};
                    Log("opener","Scenario opener event sent.",("scenario",scenario.Name),("scenarioId",scenario.Id.ToString()),("message",message.ToString()),
                        ("recordedStart",scenario.Template is null?"none (opener only)":"template"));
                    if(scenario.AxTier is {} tier)
                    {
                        // The tier script's start with the opener (as the human zones' batch 0): the first state and the progress bar.
                        var objective=nextObjective;nextObjective=checked(nextObjective+2);
                        var (events,view)=AxZoneScenarioEvents.Start(AxContext(scenario,tier),objective,clock());
                        foreach(var e in events)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
                        scenarios[scenario.Handle]=scenarios[scenario.Handle] with{Ax=view,
                            Waves=ZoneFlow45&&axMode==NativeAxZoneMode.Tiers&&scenario.Template is null
                                ?AxZoneWaves.View.Begin(view.Round,view.Stage,clock()):null};
                        Log("ax-zone.stage","AX conflict zone script started: first state and progress bar.",("scenarioId",scenario.Id.ToString()),("tier",tier),
                            ("state",NativeAxZone.FirstState(axMode)),("kinds",string.Join(",",events.Select(e=>e.Kind))));
                    }
                }
                break;
            }
            case EdServerScenarioChannelCodec.AcknowledgeMethod:
            {
                var ack=EdServerScenarioChannelCodec.ReadAcknowledge(payload,bits,aligned);
                replies.Add(EdServerScenarioChannelCodec.CreateAcknowledgeResult(controller,ack.Message,ack.Flag?8UL:0UL));
                // Acceptance confirms delivery only. Playback and NPC presence require client observation.
                if(ZoneFlow45&&ack.Message!=0)
                    foreach(var zone in scenarios.Values)
                        if(zone.Space is {} view&&(ack.Message==view.CoverMessage||ack.Message==view.WelcomeMessage))
                            Log("space-zone.ack","Client acknowledged a space conflict event.",
                                ("kind",ack.Message==view.CoverMessage?"carrier-cover":"greeting"),
                                ("accepted",ack.Accepted.ToString()),("flag",ack.Flag.ToString()),("scenario",zone.Name));
                if(!ack.Accepted||ack.Message==0||ack.Message>=nextMessage)
                    Log("ack.unexpected","Scenario event acknowledgement for an event this session did not send; echoed.",("accepted",ack.Accepted.ToString()));
                break;
            }
            case EdServerScenarioChannelCodec.ConfirmMethod:
                replies.Add(EdServerScenarioChannelCodec.CreateConfirmResult(controller,EdServerScenarioChannelCodec.ReadConfirm(payload,bits,aligned)));
                break;
            case EdServerScenarioChannelCodec.LeaveMethod:
            {
                EdServerScenarioChannelCodec.ReadLeave(payload,bits);
                if(scenarios.Count==0)
                {
                    // The previous settlement's people and deaths never carry over to the next one.
                    settlement=EncounterScenarioScript.Settlement.Empty;finished=[];avatarReported=false;AlarmLeave();
                    Log("leave.idle","Scenario leave without a live scenario (no reply).");break;
                }
                var stoppedStage=false;
                foreach(var scenario in scenarios.Values.OrderBy(s=>s.Id).ToArray())
                {
                    // The commander leaves the AX zone's team (k11 with an empty team, as the recorded ME_Defence_Cargo end), then the stop.
                    if(axZones is not null&&scenario.AxTier is {} leftTier&&scenario.Ax is not null)
                        replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,AxZoneScenarioEvents.Team(AxContext(scenario,leftTier),"")));
                    replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,scenario.Name,scenario.Id));
                    if(zones is not null&&scenario.Name==NativeGroundZone.Scenario){var id=scenario.Id;effects.Add(()=>zones.Leave(user,id));}
                    if(axZones is not null&&scenario.AxTier is not null){var id=scenario.Id;effects.Add(()=>axZones.End(user,id));}
                    stoppedStage|=scenario.Role is NativeOperationScenarioRole.Arrival or NativeOperationScenarioRole.Direct
                        ||scenario.Role==NativeOperationScenarioRole.Chain&&operation is {Stage:>0} live&&live.StageScenario==scenario.Handle;
                    Log("stop","Scenario left; stopped.",("scenario",scenario.Name),("scenarioId",scenario.Id.ToString()));
                    if(AxZone(scenario.Name))
                        Log("ax-zone.summary","AX zone left: the client reports it sent while the zone was live (owner test W8).",("scenario",scenario.Name),
                            ("scenarioId",scenario.Id.ToString()),("reports",scenario.AxReports.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("kinds",string.Join(",",scenario.AxKinds.Order().Select(k=>k.ToString(System.Globalization.CultureInfo.InvariantCulture)))),
                            ("script",scenario.Ax is null?"off":"on"),("round",scenario.Ax?.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("score",scenario.Ax?.Score.ToString(System.Globalization.CultureInfo.InvariantCulture)),("stage",scenario.Ax?.Stage));
                }
                // The next visit's avatar may be a new entity: the settlement generator waits for the next report naming one (the templates keep the
                // latest avatar: an Operations stage restarts after a leave in the same instance).
                scenarios.Clear();settlement=EncounterScenarioScript.Settlement.Empty;finished=[];avatarReported=false;AlarmLeave();
                if(operation is {} run)
                {
                    // EVIDENCE: leaving the brief (2 of 2) is answered by RPC149 only; leaving the stage scenario (3 of 3, the last one before the quit)
                    // by RPC149, then RPC108 (the current stage), RPC110 and RPC113 in one tick. The run survives the operation's end here (the quit's
                    // wing/leave can come first), so the stage replies still go out.
                    var ended=stoppedStage?AddStageEnd(run,controller,replies,"leave"):run;
                    operation=operationSite?.Invoke() is null?null:ended with{Brief=null,Transit=null,StageScenario=null,BriefDone=run.BriefDone||run.Brief is not null,ChainStop=null};
                }
                break;
            }
            case EdServerScenarioChannelCodec.ReportMethod:
                // One-way (all recorded reports unanswered). Only the avatar entity (root bag Ids key 0) is kept, for the templates' @avatar.
                var report=EdServerScenarioChannelCodec.ReadReport(payload,bits,aligned);
                if(report.Root.Bag.Ids.FirstOrDefault(i=>i.Key==0) is {Value:not 0} named){avatar=named.Value;avatarReported=true;}
                // The state kinds of this report (object states and root states), for the report-gated template batches.
                var now=clock();
                var kinds=report.Objects.SelectMany(o=>o.States).Concat(report.States).Select(s=>s.Kind).ToHashSet();
                // A chain stage that starts on the undock waits for the first undock report since the last chain start.
                if(kinds.Contains(NativeOperationsPack.UndockStateKind)&&operation is {} chainRun&&chainRun.UndockAt<chainRun.ChainStartedAt)
                    operation=chainRun with{UndockAt=now};
                foreach(var scenario in scenarios.Values.Where(s=>s.Opened&&s.Template is not null).ToArray())
                {
                    // The first sighting after the opener of every kind an unsent batch waits for (later sightings do not move it).
                    var gates=scenario.Template!.Batches.Skip(scenario.NextBatch).Select(b=>b.AfterReportState).OfType<byte>()
                        .Where(kind=>kinds.Contains(kind)&&!scenario.Sightings.ContainsKey(kind)).Distinct().ToArray();
                    if(gates.Length>0)scenarios[scenario.Handle]=scenario with{Sightings=new Dictionary<byte,long>(scenario.Sightings.Concat(gates.Select(kind=>KeyValuePair.Create(kind,now))))};
                }
                // W8 diagnostics: an AX zone counts the reports and keeps their distinct state kinds (bounded) for its leave summary.
                foreach(var scenario in scenarios.Values.Where(s=>AxZone(s.Name)).ToArray())
                    scenarios[scenario.Handle]=scenario with{AxReports=scenario.AxReports+1,
                        AxKinds=scenario.AxKinds.Count>=AxZoneKindLimit?scenario.AxKinds:[..scenario.AxKinds.Union(kinds).Take(AxZoneKindLimit)]};
                AxZoneDeaths(report,now);
                foreach(var zone in scenarios.Values.Where(s=>s.Subscribed&&s.Waves is not null).ToArray())
                    scenarios[zone.Handle]=zone with{Waves=zone.Waves!.Observe(report)};
                // EVIDENCE (live TEST 2026-11-28 vs the official capture): every report's root bag Ids 26/27 name the commander's enlisted side
                // (official: request D, the recorded TeamB; TEST: request C, before batch 0 went out).
                if(ReportedSide(report) is {} side)
                    foreach(var zone in scenarios.Values.Where(s=>s.Name==NativeGroundZone.Scenario&&s.NextBatch==0&&s.Enlisted!=side).ToArray())
                        scenarios[zone.Handle]=zone with{Enlisted=side};
                GroundZoneField(report,now);
                // Reports name the instance, not an individual progress bar. Never score two concurrent wars from one report.
                var wars=scenarios.Values.Where(s=>s.Subscribed&&s.Space is {Ended:false}).Take(2).ToArray();
                if(wars.Length==1)
                {
                    var zone=wars[0];var seen=zone.Space!.Observe(report,zone.Requester,zone.Values.C,zone.Values.D,now);
                    if(zone.Space.Ships.Count==0&&seen.Ships.Count>0&&zone.Space.Published==0)
                        Log("space-zone.roster","Space combat teams observed.",("scenario",zone.Name),("ships",seen.Ships.Count.ToString()));
                    if((seen.DeparturesA+seen.DeparturesB)/5>(zone.Space.DeparturesA+zone.Space.DeparturesB)/5)
                        Log("space-zone.departures","Active conflict ships left before a result.",
                            ("scenario",zone.Name),("body",(zone.Pose.Anchor>>55).ToString()),("seconds",((now-zone.OpenedAt)/1000).ToString()),
                            ("leftA",seen.DeparturesA.ToString()),("leftB",seen.DeparturesB.ToString()),("a",seen.A.ToString()),("b",seen.B.ToString()));
                    scenarios[zone.Handle]=zone with{Space=seen};
                }
                AlarmProbe(report);
                ReportObservedForTests?.Invoke(report);
                // Encounter scripts read the report (spawn results, the target, kills, the leave); their events go out in EncounterSteps.
                settlement=EncounterScenarioScript.Remember(settlement,report,now);
                foreach(var scenario in scenarios.Values.Where(s=>s.Opened&&s.Encounter is {Script:not EncounterScenarioScript.Kind.None}).ToArray())
                {
                    var observed=EncounterScenarioScript.Observe(scenario.Encounter!,report,scenario.Requester,settlement);
                    var ready=scenario.InitialSpawnWaitSince.HasValue&&report.States.Any(s=>s.Kind==InitialSpawnCompleteState);
                    if(ready||!ReferenceEquals(observed,scenario.Encounter))
                        scenarios[scenario.Handle]=scenario with{Encounter=observed,InitialSpawnWaitSince=ready?null:scenario.InitialSpawnWaitSince};
                }
                break;
        }
    }

    /// <summary>F2: where a settlement script's request pose is learned (<see cref="NativeSettlementAnchors"/>; host: the shared store). Null: not learned.</summary>
    internal NativeSettlementAnchors? Anchors{get;set;}
    /// <summary>The longest a ground zone's recorded start waits for the dropship set-down (<see cref="DeployHold"/>), in milliseconds of the scenario clock.</summary>
    internal long DeployWaitMilliseconds{get;set;}=DefaultDeployWaitMilliseconds;
    /// <summary>Whether this session's commander rides a boarded dropship (host: <see cref="NativeScenarioFeeds.AboardDropship"/> of the commander). Null: never held.</summary>
    internal Func<bool>? AboardDropship{get;set;}
    internal const long DefaultDeployWaitMilliseconds=120_000;
    /// <summary>
    /// The longest a ground zone's batch 0 waits for a report naming the commander's side (root bag Ids 26/27, <see cref="TeamsFor"/>), in milliseconds
    /// of the scenario clock since the opener. EVIDENCE: the first report came 0.12 s (official) and 0.14 s (TEST 2026-11-28) after RPC136 and
    /// already named the side; POLICY bound 15 s, then the recorded mapping (logged <c>zone.side.timeout</c>).
    /// </summary>
    internal long ZoneSideWaitMilliseconds{get;set;}=15_000;
    private bool SideHeld(Scenario scenario,long now)=>scenario.Name==NativeGroundZone.Scenario&&scenario.NextBatch==0&&scenario.Enlisted==0
        &&now-scenario.OpenedAt<ZoneSideWaitMilliseconds;

    /// <summary>
    /// The official order of a ground zone (EVIDENCE, capture 2026-10-31): PUT vessel/disembark (the dropship set-down), then RPC136 Warzone_Settlement
    /// 1.9 s later, then the recorded start (Dogfighter groups, team, avatar tag). A client that asks for the zone while the commander still rides a
    /// boarded dropship (TEST 2026-11-28: the dropship came within the 1,000 m script radius without setting down, the recorded start's Dogfighters shot it)
    /// gets RPC148 and the opener as usual, but the template batches wait (POLICY) until the set-down (<see cref="AboardDropship"/>
    /// false) or <see cref="DeployWaitMilliseconds"/> after the opener; the batch delays then count from the release. Returns the held scenario while it
    /// waits, null when its batches may go (the scenario's release stamp is applied in the scenarios table).
    /// </summary>
    private Scenario? DeployHold(Scenario scenario,long now)
    {
        if(scenario.Name!=NativeGroundZone.Scenario||scenario.NextBatch!=0||scenario.DeployReleased)return null;
        var aboard=AboardDropship?.Invoke()==true;
        var waited=now-scenario.OpenedAt;
        if(aboard&&waited<DeployWaitMilliseconds)
        {
            if(scenario.DeployWaitLogged)return scenario;
            Log("zone.deploy.wait","Ground zone requested while the commander is still aboard the dropship; the recorded start waits for the set-down.",
                ("scenarioId",scenario.Id.ToString()),("limitMs",DeployWaitMilliseconds.ToString()));
            return scenario with{DeployWaitLogged=true};
        }
        var released=scenario with{DeployReleased=true};
        if(scenario.DeployWaitLogged)
        {
            released=released with{OpenedAt=now};
            Log("zone.deploy.released","Ground zone recorded start released.",("scenarioId",scenario.Id.ToString()),("reason",aboard?"timeout":"set-down"),
                ("waitedMs",waited.ToString()));
        }
        scenarios[scenario.Handle]=released;
        return null;
    }

    /// <summary>
    /// Template batches that are due for every opened, subscribed scenario: batch 0 right after the opener, a later batch once its delay
    /// since the opener has passed. Each batch takes a fresh message-counter base and, when it carries objectives, a fresh objective base.
    /// </summary>
    private void SendDueBatches(ulong controller,List<EdServerCallEnvelope> replies)
    {
        var now=clock();
        foreach(var scenario in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.Template is not null).OrderBy(s=>s.Id).ToArray())
        {
            var current=scenario;
            if(DeployHold(current,now) is {} waiting){scenarios[current.Handle]=waiting;continue;}
            current=scenarios[current.Handle];
            while(current.Template!.Batches.ElementAtOrDefault(current.NextBatch) is {} batch&&Due(batch,current,now)
                &&(!batch.NeedsAvatar||avatar!=0)&&!SideHeld(current,now))
            {
                if(current.InitialSpawnWaitSince is {} sent)
                {
                    if(now-sent>=InitialSpawnTimeoutMs&&!current.InitialSpawnTimedOut)
                    {
                        Log("encounter.population.timeout","No initial settlement population report. The onslaught starts with its reinforcements left on.",
                            ("scenario",current.Name),("scenarioId",current.Id.ToString()));
                        current=current with{InitialSpawnTimedOut=true};
                    }
                    break;
                }
                // Only gate this exact pair. Missing templates and other sequences keep their normal progress.
                if(current.Encounter?.Script==EncounterScenarioScript.Kind.Onslaught
                    &&batch.Events.Any(e=>e.Kind==ScenarioEventKinds.HumanoidAIInformWhenInitialSpawnComplete)
                    &&current.Template.Batches.ElementAtOrDefault(current.NextBatch+1) is {} following
                    &&following.Events.Any(e=>e.Kind==ScenarioEventKinds.HumanoidAIDisableAllPopulators))
                    current=current with{InitialSpawnWaitSince=now};
                var counter=nextMessage;var objective=current.ObjectiveBase;
                if(current.Template.SharedObjectives)
                {
                    // One objective base for the whole scenario (an Operations chain stage), taken at its first batch.
                    if(current.ObjectiveBases.Count==0){objective=nextObjective;nextObjective=checked(nextObjective+current.Template.ScenarioObjectiveSpan+1);}
                    else objective=current.ObjectiveBases[0];
                }
                else if(batch.ObjectiveSpan>0){objective=nextObjective;nextObjective=checked(nextObjective+batch.ObjectiveSpan);}
                nextMessage=checked(nextMessage+batch.CounterSpan);
                if(current.NextBatch==0&&current.Name==NativeGroundZone.Scenario)
                {
                    current=current with{TeamsSwapped=TeamsFor(current.Values.C,current.Values.D,current.Enlisted)};
                    if(current.Enlisted==0&&!current.SideWaitTimedOut)
                    {
                        Log("zone.side.timeout","Ground conflict zone: no report named the commander's side in time; the recorded team mapping is used.",
                            ("scenarioId",current.Id.ToString()),("limitMs",ZoneSideWaitMilliseconds.ToString()));
                        current=current with{SideWaitTimedOut=true};
                    }
                    // The run's side: the commander's TeamB is request D, or C when swapped (the pools' and bonds' side before any kill of his).
                    if(zones is not null){var (id,side)=(current.Id,current.TeamsSwapped?current.Values.C:current.Values.D);var registry=zones;effects.Add(()=>registry.SetSide(user,id,side));}
                    Log("zone.team","Ground conflict zone team chosen from the commander's reported side.",("scenarioId",current.Id.ToString()),
                        ("side",current.Enlisted==0?"unreported":current.Enlisted==current.Values.D?"d":current.Enlisted==current.Values.C?"c":"other"),
                        ("swapped",current.TeamsSwapped?"true":"false"));
                }
                var context=Context(current,counter,objective);
                if(current.Space is {ObjectiveBase:null} space&&batch.Events.Contains(space.Bar))
                    current=current with{Space=space with{ObjectiveBase=objective}};
                foreach(var template in batch.Events)
                {
                    var entry=OperationFactions(current,template.Instantiate(context));
                    if(entry.Kind==40&&current.Space is {} running)
                        current=current with{Space=running with{ChoiceMessage=entry.Message}};
                    replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,entry));
                }
                Log("template","Scenario recorded-start batch sent.",("scenario",current.Name),("scenarioId",current.Id.ToString()),
                    ("batch",current.NextBatch.ToString()),("events",batch.Events.Count.ToString()),("kinds",string.Join(",",batch.Events.Select(e=>e.Kind))));
                current=current with{NextBatch=current.NextBatch+1,ObjectiveBase=objective,ObjectiveBases=[..current.ObjectiveBases,objective],
                    AvatarTagged=batch.NeedsAvatar?avatar:current.AvatarTagged};
            }
            if(current.Template.Batches.ElementAtOrDefault(current.NextBatch) is {NeedsAvatar:true} held&&avatar==0&&now-current.OpenedAt>=held.AfterMilliseconds
                &&!current.AvatarWaitLogged)
            {
                Log("template.wait","Scenario recorded-start batch waits for the first report naming the avatar.",("scenario",current.Name),
                    ("scenarioId",current.Id.ToString()),("batch",current.NextBatch.ToString()));
                current=current with{AvatarWaitLogged=true};
            }
            // EVIDENCE (ground zone redeploy): the official server tagged the new avatar entity with the batch-0 k9 again. A report naming another
            // avatar after the tagging batch re-sends the template's avatar-tagging events with the new avatar (fresh counters).
            if(current.AvatarTagged!=0&&avatar!=0&&avatar!=current.AvatarTagged)
            {
                var tags=current.Template.Batches.Take(current.NextBatch).SelectMany(b=>b.Events).Where(e=>e.Uses(TokenName.Avatar)).ToArray();
                foreach(var tag in tags)
                {
                    var counter=nextMessage;nextMessage=checked(nextMessage+Math.Max(1,tag.Span(TokenName.Counter)));
                    replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,tag.Instantiate(Context(current,counter,current.ObjectiveBases.FirstOrDefault()))));
                }
                Log("template.avatar","Scenario avatar changed; avatar-tagging events re-sent.",("scenario",current.Name),("scenarioId",current.Id.ToString()),
                    ("events",tags.Length.ToString()));
                current=current with{AvatarTagged=avatar};
            }
            scenarios[current.Handle]=current;
        }
        AxZoneSteps(controller,replies,now);
        if(ZoneFlow45)SpaceZoneSteps(controller,replies,now);
        if(zones is null)return;
        foreach(var scenario in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.Name==NativeGroundZone.Scenario).OrderBy(s=>s.Id).ToArray())
        {
            // Progress waits for the template's batch 0 (its team setup and objectives are what the updates re-send); the end's tail goes out once.
            if(scenario.Template is not null&&scenario.NextBatch==0||scenario.Zone.EndStage==2)continue;
            var progress=zones.Read(user,scenario.Id);
            var context=new GroundZoneScenarioEvents.Context(scenario.Template,Context(scenario,0,0),scenario.ObjectiveBases.Count>0?scenario.ObjectiveBases[0]:null,
                span=>{var first=nextMessage;nextMessage=checked(nextMessage+span);return first;},
                span=>{var first=nextObjective;nextObjective=checked(nextObjective+span+1);return first;});
            var before=scenario.Zone;
            var (built,view)=GroundZoneScenarioEvents.Step(context,before,progress,now);
            foreach(var e in built)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            // A side with a spent pool and nobody left: the data side decides the end (and pays the bond) in its settle transaction. The settle is
            // asked again every ZoneSettleRetryMilliseconds until the outcome arrives (POLICY: no host yet, the commander away from the site, a
            // failed or row-less scoring would otherwise leave the win undecided, since no more deaths come).
            var (id,registry)=(scenario.Id,zones);
            if(view.EnemyEliminated!=before.EnemyEliminated||view.PlayerEliminated!=before.PlayerEliminated)
            {
                var field=NativeGroundZoneRuns.Field.Empty with{EnemyEliminated=view.EnemyEliminated,PlayerEliminated=view.PlayerEliminated};
                effects.Add(()=>{registry.Observe(user,id,field);registry.RequestSettle(user);});
                view=view with{SettleAskedAt=now};
                Log("zone.eliminated","Ground conflict zone: a side with a spent pool has nobody left in the reports.",("scenarioId",id.ToString()),
                    ("side",view.EnemyEliminated!=before.EnemyEliminated?"enemy":"player"));
            }
            else if((view.EnemyEliminated||view.PlayerEliminated)&&!view.Ending&&now-view.SettleAskedAt>=ZoneSettleRetryMilliseconds)
            {
                effects.Add(()=>registry.RequestSettle(user));
                view=view with{SettleAskedAt=now};
            }
            scenarios[scenario.Handle]=scenario with{Zone=view};
            if(built.Count==0)continue;
            var shown=view.Sent;
            Log("zone.progress","Ground conflict zone progress sent.",("scenarioId",scenario.Id.ToString()),("version",(shown?.Version??0).ToString()),
                ("enemyPool",shown?.EnemyPool.ToString()),("playerPool",shown?.PlayerPool.ToString()),("bonds",shown?.Bonds.ToString()),
                ("outcome",shown?.Outcome),("enemyAlive",view.EnemyAlive.ToString()),("playerAlive",view.PlayerAlive.ToString()),("end",view.EndStage.ToString()),
                ("kinds",string.Join(",",built.Select(e=>e.Kind))));
        }
    }
    /// <summary>
    /// The AX zone script of every opened, subscribed AX zone (<see cref="AxZoneScenarioEvents.Step"/>): the published score and stages, then the timed boss
    /// group and the next round. One log line per call that sent anything (tier, round, score, stage and event kinds; no ids).
    /// </summary>
    private void AxZoneSteps(ulong controller,List<EdServerCallEnvelope> replies,long now)
    {
        if(axZones is null)return;
        foreach(var listed in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.AxTier is not null&&s.Ax is not null).OrderBy(s=>s.Id).ToArray())
        {
            // The view's ally count follows the registry (its earlier adds committed; an own kill may have taken an object first), then this call's counts.
            var synced=listed.Ax!.Ally==axZones.AllyTotal(user,listed.Id)+axZones.AllyRefunded(user,listed.Id)?listed
                :listed with{Ax=listed.Ax with{Ally=axZones.AllyTotal(user,listed.Id)+axZones.AllyRefunded(user,listed.Id)}};
            var scenario=AxZoneAllies(synced,now);
            var progress=axZones.Read(user,scenario.Id);
            var context=AxContext(scenario,scenario.AxTier!);
            var (events,view)=AxZoneScenarioEvents.Step(context,scenario.Ax!,progress,now,axZones.AllyRefunded(user,scenario.Id));
            foreach(var e in events)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            var waves=scenario.Waves;
            if(waves is not null)
            {
                var step=AxZoneWaves.Step(waves,context.Tier,view.Round,view.Stage,now,view.Bar);
                waves=step.Next;
                foreach(var group in step.Groups)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,context.Group(group)));
                if(step.Groups.Length>0)Log("ax-zone.wave","AX reinforcements requested.",("tier",context.Tier),
                    ("stage",view.Stage),("wave",waves.Sent.ToString()),("groups",string.Join(",",step.Groups)),
                    ("aliveBefore",waves.Alive.ToString()),("heavyBefore",waves.Heavy.ToString()));
            }
            scenarios[scenario.Handle]=scenario with{Ax=view,Waves=waves};
            // The data services accept the boss kill only once its group went out (an interceptor left over from stage 2 is not the boss).
            if(view.BossSent&&!scenario.Ax!.BossSent){var (id,round)=(scenario.Id,view.Round);effects.Add(()=>axZones.MarkBoss(user,id,round));}
            // The channel ended the boss stage (a reported boss death, or the timeout): the data side completes the round with the next kill.
            if(view.Round==scenario.Ax!.Round&&scenario.Ax.Stage==NativeAxZone.BossStage&&view.Stage==NativeAxZone.Complete&&view.Down!=0)
            {
                var (id,round,killed)=(scenario.Id,view.Round,view.Down==AxZoneScenarioEvents.BossDied);effects.Add(()=>axZones.MarkBossDown(user,id,round,killed));
                if(!killed)Log("ax-zone.boss-timeout","AX conflict zone: the boss did not die within the timeout; the round ends without the stage 3 bonus "+
                    "(POLICY, owner approval pending; the official script ends it when the boss has been missing for 3 ticks).",("scenarioId",scenario.Id.ToString()),
                    ("tier",scenario.AxTier),("boss",scenario.Ax.Boss),("timeoutSeconds",NativeAxZone.BossTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("round",view.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            // The stored run lags the channel (ally points that reach a threshold, or a boss end before the data side's next kill): the settle transaction
            // applies the stage change and its bonus now instead of with the commander's next kill.
            var lag=Math.Max(0,view.Ally-view.Refunded-view.Applied);
            var (dataScore,dataStage)=progress?.Round==view.Round?(progress.Score,progress.Stage):(0,NativeAxZone.Scouts);
            // Once per round and stage (key), again only after AxSettleRetryMilliseconds while the stored run still lags (the host may have been busy).
            var key=view.Round*8L+AxStageLevel(dataStage);
            if((progress is null||progress.Round==view.Round)&&NativeAxZone.SettleDue(scenario.AxTier!,dataScore,dataStage,lag,view.Down!=0,context.MixedWaves)
                &&(view.SettleKey!=key||now-view.SettleAt>=AxSettleRetryMilliseconds))
            {
                scenarios[scenario.Handle]=scenarios[scenario.Handle] with{Ax=view with{SettleKey=key,SettleAt=now}};
                var (tier,score,stage,down)=(scenario.AxTier,dataScore,dataStage,view.Down);
                effects.Add(()=>
                {
                    // Logged only when accepted (no host registered, or one already in flight, is silent).
                    if(axZones.RequestSettle(user) is null)return;
                    OfflineDiagnostics.Current?.Write("info","scenario.channel","scenario.ax-zone.settle","AX conflict zone: the stored run is asked to catch up with the channel.",
                        new Dictionary<string,string?>{["tier"]=tier,["score"]=score.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["pendingAlly"]=lag.ToString(System.Globalization.CultureInfo.InvariantCulture),["stage"]=stage,
                            ["bossDown"]=down.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                });
            }
            if(events.Count>0)
                Log("ax-zone.progress","AX conflict zone script step sent.",("scenarioId",scenario.Id.ToString()),("tier",scenario.AxTier),("team",NativeAxZone.HumanTeam),
                    ("round",view.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)),("score",view.Score.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("bar",view.Bar.ToString(System.Globalization.CultureInfo.InvariantCulture)),("ally",view.Ally.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("stage",view.Stage),("boss",view.Boss.Length==0?null:view.Boss),("kinds",string.Join(",",events.Select(e=>e.Kind))));
        }
    }
    /// <summary>
    /// The tier script's score source besides the commander's own kills (CLIENT, <c>ThargoidDeath</c>: every Thargoid death scores, whoever killed it):
    /// the deaths a report shows in a live AX zone. A Thargoid death the commander did not kill (killer set and not the requester) waits
    /// <see cref="AxGraceMilliseconds"/> (<see cref="AxZoneAllies"/>), so that the commander's own npc/kill of it (its uid = the object id) can arrive
    /// first; then it adds its points while the zone is in stage 1 or 2. A death without a killer is not counted. The boss stage ends on the death of the
    /// object the client reported for the boss group the server spawned (bag Ids 2 = the group's message; at Low the boss type is also an interceptor).
    /// Only Thargoid deaths are remembered (<see cref="AxDeadLimit"/>, oldest dropped first). One line per death (at most <see cref="AxDeathLogLimit"/>
    /// per zone) names the type, tags, killer and points: the next owner test shows the shape.
    /// </summary>
    private static int AxStageLevel(string stage)=>stage switch{NativeAxZone.Scouts=>0,NativeAxZone.Interceptors=>1,NativeAxZone.BossStage=>2,_=>3};
    /// <summary>
    /// A ground zone's battle as the client reports it (EVIDENCE, the official run's reports against its 89 pool updates, NativeGroundZone): a death is a
    /// root state k42 (bag Ids 21 = the object) whose object, in the same report, has a k0 state naming a killer (bag Ids 9, or 1 = the commander); its
    /// side is the object's last reported team (bag Strings 8). A capture is a root state k22, bag Strings 8 = the capturing team. The commander's team
    /// is the root Name (TeamB after the k11 SetPlayerTeam). New counts join the run when this call commits, and ask the data host to score them.
    /// The same report updates the zone's live counts and dogfighters (<see cref="GroundZoneScenarioEvents.Observe"/>); an ended zone counts nothing.
    /// </summary>
    private void GroundZoneField(ScenarioReport report,long now)
    {
        if(zones is null)return;
        var player=report.Root.Name is "TeamA" or "TeamB"?report.Root.Name:"TeamB";
        foreach(var scenario in scenarios.Values.Where(s=>s.Subscribed&&s.Name==NativeGroundZone.Scenario&&s.NextBatch>0).OrderBy(s=>s.Id).ToArray())
        {
            // After the outcome went out nothing more is counted (the end is sent once).
            if(scenario.Zone.Ending)continue;
            var (team,teamOrder,dead,deadOrder,captures)=(scenario.ZoneTeam,scenario.ZoneTeamOrder,scenario.ZoneDead,scenario.ZoneDeadOrder,scenario.ZoneCaptures);
            foreach(var o in report.Objects)
            {
                if(o.Key==0||o.Bag.Strings.FirstOrDefault(e=>e.Key==8).Value is not {} name||name is not ("TeamA" or "TeamB"))continue;
                if(o.Bag.Strings.FirstOrDefault(e=>e.Key==1).Value is {Length:>0} type&&type!="Humanoid")continue;
                if(team.TryGetValue(o.Key,out var known)){if(known!=name)team=team.SetItem(o.Key,name);continue;}
                team=team.Add(o.Key,name);teamOrder=teamOrder.Enqueue(o.Key);
                while(team.Count>ZoneEntityLimit){teamOrder=teamOrder.Dequeue(out var oldest);team=team.Remove(oldest);}
            }
            int enemyDeaths=0,playerDeaths=0,playerCaptures=0,enemyCaptures=0,uncounted=0;
            foreach(var state in report.States)
            {
                if(state.Kind==42&&state.Bag.Ids.FirstOrDefault(e=>e.Key==21).Value is var died&&died!=0&&!dead.Contains(died))
                {
                    var killed=report.Objects.Any(o=>o.Key==died&&o.States.Any(s=>s.Kind==0&&s.Bag.Ids.Any(e=>(e.Key==9||e.Key==1)&&e.Value!=0)));
                    if(!killed||!team.TryGetValue(died,out var side)){uncounted++;continue;}
                    dead=dead.Add(died);deadOrder=deadOrder.Enqueue(died);
                    while(dead.Count>ZoneEntityLimit){deadOrder=deadOrder.Dequeue(out var oldest);dead=dead.Remove(oldest);}
                    if(side==player)playerDeaths++;else enemyDeaths++;
                }
                else if(state.Kind==22&&state.Bag.Strings.FirstOrDefault(e=>e.Key==8).Value is {} captor&&captor is "TeamA" or "TeamB")
                {
                    var pointId=state.Bag.Ids.FirstOrDefault(e=>e.Key==3).Value;
                    if(pointId!=0&&captures.TryGetValue(pointId,out var last)&&last.Team==captor&&now-last.At<ZoneCaptureRepeatMilliseconds){uncounted++;continue;}
                    if(pointId!=0&&(captures.Count<ZoneEntityLimit||captures.ContainsKey(pointId)))captures=captures.SetItem(pointId,(captor,now));
                    if(captor==player)playerCaptures++;else enemyCaptures++;
                    var point=state.Bag.Strings.FirstOrDefault(e=>e.Key==39).Value is {Length:>0 and <=32} named?named:"";
                    Log("zone.capture","Ground conflict zone: a control point was captured.",("scenarioId",scenario.Id.ToString()),("point",point),
                        ("by",captor==player?"player":"enemy"));
                }
            }
            scenarios[scenario.Handle]=scenario with{ZoneTeam=team,ZoneTeamOrder=teamOrder,ZoneDead=dead,ZoneDeadOrder=deadOrder,ZoneCaptures=captures,
                Zone=GroundZoneScenarioEvents.Observe(scenario.Zone,report,team,player)};
            var field=new NativeGroundZoneRuns.Field(enemyDeaths,playerDeaths,playerCaptures,enemyCaptures);
            if(field.IsEmpty)continue;
            var id=scenario.Id;var registry=zones;
            effects.Add(()=>{registry.Observe(user,id,field);registry.RequestSettle(user);});
            Log("zone.field","Ground conflict zone: reported deaths and captures counted.",("scenarioId",id.ToString()),
                ("enemyDeaths",enemyDeaths.ToString()),("playerDeaths",playerDeaths.ToString()),("playerCaptures",playerCaptures.ToString()),
                ("enemyCaptures",enemyCaptures.ToString()),("uncounted",uncounted.ToString()));
        }
    }
    private void AxZoneDeaths(ScenarioReport report,long now)
    {
        if(axZones is null)return;
        foreach(var scenario in scenarios.Values.Where(s=>s.Subscribed&&s.AxTier is not null&&s.Ax is not null).OrderBy(s=>s.Id).ToArray())
        {
            var view=scenario.Ax!;var tier=scenario.AxTier!;
            // The boss object: the reported object carrying the boss group's message (ME_SpawnAssTarget's recorded spawn reply, bag Ids 2).
            if(view.BossSent&&view.BossObject==0&&view.BossMessage!=0
                &&report.Objects.FirstOrDefault(o=>o.Key!=0&&o.Bag.Ids.Any(e=>e.Key==2&&e.Value==view.BossMessage)) is {} spawned)
            {
                view=view with{BossObject=spawned.Key};
                var (id,round,key)=(scenario.Id,view.Round,spawned.Key);effects.Add(()=>axZones.MarkBossObject(user,id,round,key));
                Log("ax-zone.boss-seen","AX conflict zone: the client reported the boss object of the server's group.",("scenarioId",scenario.Id.ToString()),("tier",tier),
                    ("boss",view.Boss),("round",view.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            var deaths=AxZoneScenarioEvents.Deaths(report,scenario.Requester,tier,
                id=>scenario.AxDead.Contains(id)||scenario.AxOther.Contains(id),mixedWaves:scenario.Waves is not null);
            if(deaths.Count==0){if(view!=scenario.Ax)scenarios[scenario.Handle]=scenario with{Ax=view};continue;}
            var counting=view.Stage is NativeAxZone.Scouts or NativeAxZone.Interceptors;
            bool Own(AxZoneScenarioEvents.Death d)=>d.Killer==AxZoneScenarioEvents.KillerCommander||feeds?.RecentAxKill(user,d.Object)==true;
            // CLIENT ("AX CZ end criteria: Hydra dead"): the boss's death ends the boss stage whoever killed it; only the server's boss object is the boss.
            bool Boss(AxZoneScenarioEvents.Death d)=>view.BossObject!=0?d.Object==view.BossObject:view.BossMessage!=0&&d.SpawnMessage==view.BossMessage;
            var bossDied=view.Stage==NativeAxZone.BossStage&&view.BossSent&&view.Down==0&&deaths.Any(Boss);
            var waiting=counting?deaths.Where(d=>d.Killer==AxZoneScenarioEvents.KillerOther&&d.Points>0&&!Own(d)).Select(d=>new AxPendingDeath(d.Object,d.Points,now)).ToArray():[];
            var pending=scenario.AxPending.AddRange(waiting);
            while(pending.Count>AxPendingLimit)pending=pending.RemoveAt(0);
            var logs=scenario.AxDeathLogs;
            foreach(var d in deaths.TakeWhile(_=>logs<AxDeathLogLimit))
            {
                logs++;
                Log("ax-zone.death","AX conflict zone: a reported death.",("scenarioId",scenario.Id.ToString()),("tier",tier),("type",d.Type),
                    ("tags",string.Join(",",d.Tags)),("killer",d.Killer),("points",d.Points.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("ownKillUid",feeds?.RecentAxKill(user,d.Object)==true?"true":"false"),("bossObject",Boss(d)?"true":"false"),
                    ("counted",Own(d)?"npc/kill":waiting.Any(w=>w.Object==d.Object)?"ally-pending":Boss(d)&&view.Stage==NativeAxZone.BossStage?"boss":"no"));
            }
            // Only Thargoid deaths are remembered (the AX ships' deaths never score), oldest first out.
            var (dead,order)=(scenario.AxDead,scenario.AxDeadOrder);
            foreach(var d in deaths.Where(d=>d.Thargoid))
            {
                if(dead.Contains(d.Object))continue;
                dead=dead.Add(d.Object);order=order.Enqueue(d.Object);
                while(dead.Count>AxDeadLimit){order=order.Dequeue(out var oldest);dead=dead.Remove(oldest);}
            }
            var (other,otherOrder)=(scenario.AxOther,scenario.AxOtherOrder);
            foreach(var d in deaths.Where(d=>!d.Thargoid))
            {
                if(other.Contains(d.Object))continue;
                other=other.Add(d.Object);otherOrder=otherOrder.Enqueue(d.Object);
                while(other.Count>AxOtherLimit){otherOrder=otherOrder.Dequeue(out var oldest);other=other.Remove(oldest);}
            }
            scenarios[scenario.Handle]=scenario with{AxDead=dead,AxDeadOrder=order,AxOther=other,AxOtherOrder=otherOrder,AxDeathLogs=logs,AxPending=pending,
                Ax=view with{Down=bossDied?AxZoneScenarioEvents.BossDied:view.Down}};
            if(bossDied)Log("ax-zone.boss-down","AX conflict zone: the boss died in a report; the round ends.",("scenarioId",scenario.Id.ToString()),
                ("tier",tier),("boss",view.Boss),("round",view.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }
    /// <summary>
    /// The ally deaths whose grace time passed: a death the commander's npc/kill named meanwhile (its uid is the object id) is dropped, the others add their
    /// points (stages 1 and 2 only) to the view and, when this call commits, to the run. One line per call that counted any.
    /// </summary>
    private Scenario AxZoneAllies(Scenario scenario,long now)
    {
        if(scenario.AxPending.Count==0||scenario.Ax is not {} view)return scenario;
        var due=scenario.AxPending.Where(p=>now-p.SeenAt>=AxGraceMilliseconds).ToArray();
        if(due.Length==0)return scenario;
        var counting=view.Stage is NativeAxZone.Scouts or NativeAxZone.Interceptors;
        var own=due.Where(p=>feeds?.RecentAxKill(user,p.Object)==true||axZones!.IsOwnKill(user,scenario.Id,p.Object)).ToArray();
        var counted=counting?due.Except(own).Select(p=>(p.Object,p.Points)).ToArray():[];
        var points=counted.Sum(p=>p.Points);
        var next=scenario with{AxPending=scenario.AxPending.RemoveRange(due),Ax=points>0?view with{Ally=Math.Min(1_000_000,view.Ally+points)}:view};
        if(points>0)
        {
            var (id,round)=(scenario.Id,view.Round);effects.Add(()=>axZones!.AddAlly(user,id,counted,round));
            Log("ax-zone.ally","AX conflict zone: Thargoid deaths by others score (the tier script counts every Thargoid death).",("scenarioId",scenario.Id.ToString()),
                ("tier",scenario.AxTier),("team",NativeAxZone.HumanTeam),("round",view.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("points",points.ToString(System.Globalization.CultureInfo.InvariantCulture)),("deaths",counted.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("ownDropped",own.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("allyTotal",next.Ax!.Ally.ToString(System.Globalization.CultureInfo.InvariantCulture)),("stage",view.Stage));
        }
        return next;
    }
    /// <summary>The AX script context of a scenario: its ids, the request's A and B, fresh message counters, and the boss group in the recorded megaship shape.</summary>
    private AxZoneScenarioEvents.Context AxContext(Scenario scenario,string tier)=>new(scenario.Id,scenario.Requester,scenario.Values.A,scenario.Values.B,tier,axMode,
        span=>{var first=nextMessage;nextMessage=checked(nextMessage+span);return first;},
        group=>
        {
            var counter=nextMessage;nextMessage=checked(nextMessage+1);
            return ThargoidEncounterTest.GroupTemplate(scenario.Name,scenario.Pose,group).Batches[0].Events[0].Instantiate(Context(scenario,counter,0));
        },ZoneFlow45&&axMode==NativeAxZoneMode.Tiers&&scenario.Template is null);

    /// <summary>
    /// The server's own script of a requested parent scenario (RPC136), or null (opener only): the Thargoid signal source (<see cref="ThargoidSignalScript"/>,
    /// seeded with the scenario id) and the POI salvage site (<see cref="ItemEncounterScript.PoiSpec"/>, bound to the commander's crash-site job that names
    /// the requested definition; until one is known it waits, opener only).
    /// </summary>
    private EncounterScenarioScript.Run? ParentScript(ScenarioRequest request,string mapped,ulong id)
    {
        if(mapped==ThargoidSignalScript.Script)
            return new(EncounterScenarioScript.Kind.Signal,0,null,0,[],null){Signal=ThargoidSignalScript.Begin(ScenarioDefinitions.Find(request.Name),id)};
        if(!ItemEncounterScript.PoiScripts.Contains(mapped))return null;
        var t=request.Targets;
        var hints=((IEnumerable<ulong>)[t.First,t.Second,t.Third,t.Fourth,..t.Ids]).Where(value=>value is not (0 or ulong.MaxValue)).Distinct().Take(16).ToArray();
        var run=new EncounterScenarioScript.Run(EncounterScenarioScript.Kind.Item,0,null,0,[],null){PoiDefinition=request.Name,PoiHints=hints};
        return BindPoi(run,mapped,request.Pose.Anchor)??run;
    }
    /// <summary>
    /// A POI salvage run bound to the commander's crash-site job naming its definition, or null (opener only). POLICY (the request carries no mission
    /// overrides): a job another live site holds is never bound twice; with the site's system known (the request anchor's system, id64 &amp; mask) only a
    /// job targeting that system is a candidate, so an ambient wreck elsewhere never takes a job; then a job the request's target ids name, else the only
    /// candidate; several candidates and no hint bind nothing (logged as unbound).
    /// </summary>
    private EncounterScenarioScript.Run? BindPoi(EncounterScenarioScript.Run run,string script,ulong anchor)
    {
        if(feeds is null||run.PoiDefinition is not {} definition)return null;
        var held=scenarios.Values.Where(s=>s.Encounter is {PoiDefinition:not null,Mission:not 0}).Select(s=>s.Encounter!.Mission).ToHashSet();
        var system=anchor&Economy.FactionIdentity.SystemMask;
        var jobs=feeds.PoiMissions(user).Where(m=>string.Equals(m.Definition,definition,StringComparison.OrdinalIgnoreCase)&&!held.Contains(m.Mission)
            &&(system==0||(m.System&Economy.FactionIdentity.SystemMask)==system)).ToArray();
        var job=jobs.FirstOrDefault(m=>run.PoiHints.Contains(m.Mission))??(jobs.Length==1?jobs[0]:null);
        if(job is null||ItemEncounterScript.BeginPoi(script,job.Item,job.Quantity,job.MissionType) is not {} state)return null;
        return run with{Mission=job.Mission,Item=state};
    }

    private List<(uint Handle,ulong Avatar)> ParentGenerators(ulong controller,List<EdServerCallEnvelope> replies)
    {
        var sent=new List<(uint Handle,ulong Avatar)>();
        if(avatar==0||!avatarReported)return sent;
        // PROVEN (POI_*_Salvage AddEventGenerators): a POI salvage site registers the same BackpackChanged generator per commander as Generate_Encounters.
        foreach(var parent in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.GeneratorAvatar!=avatar&&s.Parent is null&&s.Role is null
            &&(s.Name==EncounterScenarioScript.Parent||s.Encounter is {PoiDefinition:not null}))
            .OrderBy(s=>s.Id).ToArray())
        {
            var counter=nextMessage;nextMessage=checked(nextMessage+2);
            var e=new ScenarioEvent(ScenarioPropertyBag.Empty with{Bytes=[new(10,7)],Ids=[new(5,parent.Requester),new(8,avatar),new(15,counter)]},9,counter+1,parent.Id,
                new ScenarioEventPayload(7,[2],[]),[],[]);
            replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            sent.Add((parent.Handle,avatar));
            Log("generator",parent.GeneratorAvatar==0?"Settlement parent: BackpackChanged event generator sent (k9).":"Settlement parent: the avatar changed; BackpackChanged event generator sent again (k9).",
                ("scenarioId",parent.Id.ToString()));
        }
        return sent;
    }
    /// <summary>The scavenger dropship spawner of every opened, subscribed settlement parent at an offline settlement (<see cref="ParentScavengerScript"/>).</summary>
    private void ParentScavengers(ulong controller,List<EdServerCallEnvelope> replies)
    {
        var now=clock();
        foreach(var parent in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.Scavengers is {Requested:false}&&s.Parent is null&&s.Role is null).OrderBy(s=>s.Id).ToArray())
        {
            var context=new EncounterScenarioScript.Context(Context(parent,0,0),span=>{var first=nextMessage;nextMessage=checked(nextMessage+span);return first;},
                span=>{var first=nextObjective;nextObjective=checked(nextObjective+span+1);return first;});
            var happened=new List<string>();
            var (state,events)=ParentScavengerScript.Advance(parent.Scavengers!,context,now,parent.OpenedAt,settlement,happened);
            foreach(var e in events)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            scenarios[parent.Handle]=parent with{Scavengers=state};
            if(happened.Count>0)Log("parent.scavengers","Settlement parent: scavenger dropship spawner step.",("scenarioId",parent.Id.ToString()),
                ("steps",string.Join(",",happened)),("draws",state.Draws.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }
    /// <summary>Marks the generators sent once their replies are committed to the call (a degradable failure later in the same call drops the steps, and the
    /// generator then goes out with the next call).</summary>
    private void CommitGenerators(List<(uint Handle,ulong Avatar)> sent)
    {
        foreach(var (handle,sentFor) in sent)if(scenarios.TryGetValue(handle,out var parent))scenarios[handle]=parent with{GeneratorAvatar=sentFor};
    }

    /// <summary>
    /// The due steps of every opened, subscribed encounter script (<see cref="EncounterScenarioScript.Advance"/>): its events in order, and the stop
    /// (RPC149) once the leave is old enough; a stopped encounter is remembered so a later RPC145 for it is not answered.
    /// </summary>
    private void EncounterSteps(ulong controller,List<EdServerCallEnvelope> replies)
    {
        var now=clock();
        foreach(var candidate in scenarios.Values.Where(s=>s.Opened&&s.Subscribed&&s.Encounter is {Script:not EncounterScenarioScript.Kind.None}).OrderBy(s=>s.Id).ToArray())
        {
            var scenario=candidate;
            // Observe keeps counting kills. Publish objectives after the recorded start batch, or once its wait has run out.
            if(scenario.InitialSpawnWaitSince.HasValue&&!scenario.InitialSpawnTimedOut)continue;
            if(scenario.Encounter is {Script:EncounterScenarioScript.Kind.Item,Item:null,PoiDefinition:{} definition} poi)
            {
                // A POI salvage site waits for the commander's crash-site job (the missions session publishes it after its next committed call).
                if(BindPoi(poi,scenario.Name,scenario.Pose.Anchor) is {} bound)
                {
                    scenarios[scenario.Handle]=scenario=scenario with{Encounter=bound};
                    Log("poi.bound","POI salvage site bound to the commander's crash-site job.",("scenario",scenario.Name),("requested",definition),("scenarioId",scenario.Id.ToString()));
                }
                else
                {
                    if(!poi.PoiWaitLogged&&now-scenario.OpenedAt>=ItemEncounterScript.ObjectWaitMilliseconds)
                    {
                        scenarios[scenario.Handle]=scenario with{Encounter=poi with{PoiWaitLogged=true}};
                        Log("poi.unbound","POI salvage site without a crash-site job of this commander naming it; opener only.",("scenario",scenario.Name),("requested",definition),
                            ("scenarioId",scenario.Id.ToString()),("feeds",feeds is null?"none":"shared"));
                    }
                    continue;
                }
            }
            var context=new EncounterScenarioScript.Context(Context(scenario,0,0),
                span=>{var first=nextMessage;nextMessage=checked(nextMessage+span);return first;},
                span=>{var first=nextObjective;nextObjective=checked(nextObjective+span+1);return first;})
                {Claimed=[..scenarios.Values.Where(s=>s.Handle!=scenario.Handle&&s.Encounter?.Item is {Object:not 0}).Select(s=>s.Encounter!.Item!.Object)],
                 Uploaded=feeds is null?null:mission=>feeds.Uploaded(user,mission),
                 Group=group=>
                 {
                     var counter=nextMessage;nextMessage=checked(nextMessage+1);
                     return ThargoidEncounterTest.GroupTemplate(scenario.Name,scenario.Pose,group).Batches[0].Events[0].Instantiate(Context(scenario,counter,0));
                 },
                 Hunt=missionTarget,AxKills=feeds is null?null:type=>feeds.AxKills(user,type)};
            var step=EncounterScenarioScript.Advance(scenario.Encounter!,context,now,scenario.OpenedAt,settlement);
            foreach(var e in step.Events)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            scenarios[scenario.Handle]=scenario with{Encounter=step.Run};
            // The spawned target's name as the client reported it (the hunt objective's name) for the terminal MISSIONS tab.
            if(step.Run.Script is EncounterScenarioScript.Kind.Assassination or EncounterScenarioScript.Kind.Contact&&step.Happened.Contains("target"))
                feeds?.NoteTarget(user,step.Run.Mission,step.Run.Seed,step.Run.TargetName);
            if(step.Happened.Count>0)
                Log(step.Happened.Any(h=>h is "object-missing" or "item-missing")?"encounter.item.missing"
                    :step.Happened.Contains("upload.fallback")?"encounter.upload.fallback"
                    :step.Run.Script==EncounterScenarioScript.Kind.Signal?"signal.events"
                    :step.Happened.Any(h=>h=="spawn.exhausted"||h.EndsWith("-missing",StringComparison.Ordinal))?"encounter.spawn.exhausted"
                    :step.Happened.Any(h=>h is EncounterScenarioScript.SpawnUnanswered or EncounterScenarioScript.SpawnNoPerson)?"encounter.spawn.quiet":"encounter.events","Encounter script step.",
                    ("scenario",scenario.Name),("scenarioId",scenario.Id.ToString()),("steps",string.Join(",",step.Happened.Where(h=>!h.StartsWith(DefenceEncounterScript.KillPrefix,StringComparison.Ordinal)))),
                    ("kinds",string.Join(",",step.Events.Select(e=>e.Kind))),("kills",step.Run.Script==EncounterScenarioScript.Kind.Onslaught?step.Run.Kills.Count.ToString()
                        :step.Run.Defence?.KillsCounted.ToString()),
                    // The one open link of an item site (REMAINING 3.2): the group tags the client reported when the object is missing (bounded).
                    ("tags",step.Happened.Contains("object-missing")?string.Join(",",settlement.Tags.Order(StringComparer.Ordinal).Take(EncounterScenarioScript.MaximumTags)):null),
                    ("definition",step.Run.Signal?.Definition),("hunt",step.Run.Signal?.HuntTag));
            // One line per counted defence raider kill (the wave, the count, the live raiders; the finale counter's progress).
            foreach(var kill in step.Happened.Where(h=>h.StartsWith(DefenceEncounterScript.KillPrefix,StringComparison.Ordinal)))
                Log("encounter.defence.kill","Defence: a raider kill counted.",("scenario",scenario.Name),("scenarioId",scenario.Id.ToString()),
                    ("count",kill[DefenceEncounterScript.KillPrefix.Length..]));
            if(!step.Stop)continue;
            scenarios.Remove(scenario.Handle);
            replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,scenario.Name,scenario.Id));
            if(step.Run.Script==EncounterScenarioScript.Kind.Giver)
            {
                // A refused (or dead, or unanswered) giver: its NPC is not chosen again; a new start may follow (GiverStarts).
                if(scenario.Parent is {} parentHandle&&scenarios.TryGetValue(parentHandle,out var parent))
                    scenarios[parentHandle]=parent with{GiverLive=null,GiverRetryAt=now+EncounterScenarioScript.GiverRetryMilliseconds,
                        GiverExcluded=[..parent.GiverExcluded.TakeLast(EncounterScenarioScript.MaximumGiverStarts*4-1),step.Run.Entity]};
                Log("giver.stop","Mission giver stopped by the server; another NPC may be promoted.",("scenarioId",scenario.Id.ToString()),
                    ("steps",string.Join(",",step.Happened)));
                continue;
            }
            finished=[..finished.TakeLast(MaximumFinishedEncounters-1),(scenario.Parent??0,scenario.Requested,step.Run.Mission)];
            Log("encounter.stop","Encounter stopped by the server after the leave (RPC149).",("scenario",scenario.Name),("scenarioId",scenario.Id.ToString()));
        }
    }
    /// <summary>
    /// The mission giver this server starts itself (EncounterScenarioScript, Encounter_SpawnMissionGiver) under every opened Generate_Encounters parent,
    /// when the private template holds its "contacts" entry: <see cref="EncounterScenarioScript.GiverStartMilliseconds"/> after the parent's opener (and
    /// <see cref="EncounterScenarioScript.GiverRetryMilliseconds"/> after a stopped one), at most <see cref="EncounterScenarioScript.MaximumGiverStarts"/>
    /// times, only with a candidate NPC (<see cref="EncounterScenarioScript.GiverCandidate"/>) and never under a live ME_Defence encounter (INFERRED, 1 of 1:
    /// a defended settlement in Alert got no giver). RPC148 {name, fresh id, the parent's request position}; the encounter key is private.
    /// </summary>
    private void GiverStarts(ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies)
    {
        if(templates?.FindEncounter(EncounterScenarioScript.Giver) is not {Promote:not null} template)return;
        var now=clock();
        foreach(var parent in scenarios.Values.Where(s=>s.Opened&&s.Parent is null&&s.Role is null&&s.Name==EncounterScenarioScript.Parent).OrderBy(s=>s.Id).ToArray())
        {
            if(parent.GiverLive is {} live)
            {
                // Stalled (never subscribed, or its promotion never went out): stopped, the parent may start another within its bound.
                if(!scenarios.TryGetValue(live,out var current))scenarios[parent.Handle]=parent with{GiverLive=null};
                else if(current.Encounter is {PromoteMessage:0}&&now-current.StartedAt>=EncounterScenarioScript.GiverStallMilliseconds)
                {
                    scenarios.Remove(live);
                    replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,current.Name,current.Id));
                    scenarios[parent.Handle]=parent with{GiverLive=null,GiverRetryAt=now+EncounterScenarioScript.GiverRetryMilliseconds};
                    Log("giver.stop","Mission giver stopped by the server; another NPC may be promoted.",("scenarioId",current.Id.ToString()),
                        ("steps",current.Opened?"stalled":"stalled.unsubscribed"));
                }
                continue;
            }
            if(parent.GiverStarts>=EncounterScenarioScript.MaximumGiverStarts||now-parent.OpenedAt<EncounterScenarioScript.GiverStartMilliseconds||now<parent.GiverRetryAt)continue;
            if(scenarios.Values.Any(s=>s.Parent is not null&&EncounterScenarioScript.Hostile(s.Requested)))continue;
            var taken=scenarios.Values.Select(s=>s.Encounter?.Entity??0).Where(e=>e!=0).ToHashSet();
            var npc=EncounterScenarioScript.GiverCandidate(settlement,parent.Id,parent.GiverExcluded.ToHashSet(),taken);
            if(npc==0)continue;
            var handle=EncounterHandleBase+nextEncounterHandle++;
            var faction=parent.Values.C is not (0 or ulong.MaxValue)?parent.Values.C:0;
            var giver=new Scenario(handle,EncounterScenarioScript.Giver,EncounterScenarioScript.Giver,Allocate(allocate),parent.Requester,parent.X,parent.Y,parent.Z,false)
                {Values=parent.Values,Pose=parent.Pose,Parent=parent.Handle,StartedAt=now,
                 Encounter=new EncounterScenarioScript.Run(EncounterScenarioScript.Kind.Giver,0,null,faction,[],null){People=template,Entity=npc}};
            scenarios[handle]=giver;
            scenarios[parent.Handle]=parent with{GiverLive=handle,GiverStarts=parent.GiverStarts+1};
            replies.Add(EdServerScenarioChannelCodec.CreateStarted(controller,giver.Name,giver.Id,giver.X,giver.Y,giver.Z));
            Log("giver.start","Mission giver started by the server (RPC148).",("parentHandle",parent.Handle.ToString()),("scenarioId",giver.Id.ToString()),
                ("start",(parent.GiverStarts+1).ToString()));
        }
    }
    /// <summary>Stops the live server-started givers (RPC149) when a hostile encounter starts; the parent may start another later, within its bound,
    /// once nothing hostile is live. A giver not yet held is always stopped (POLICY). A held giver (k35 = 1) is stopped only by a defence
    /// (<paramref name="held"/>): the defence scripts clear the givers themselves (k149 ClearEncounterMissionGivers, citizens smart-despawned), so the
    /// server must stop referencing it (POLICY on the script's effect); its NPC is then never promoted again in this visit. Otherwise a held giver stays
    /// until the leave (EVIDENCE: in the recorded ME_SpawnAssTarget run the giver lived until the leave stopped it with the parent; POLICY for the
    /// onslaught).</summary>
    private void StopGivers(ulong controller,List<EdServerCallEnvelope> replies,string cause,bool exclude,bool held)
    {
        var now=clock();
        foreach(var giver in scenarios.Values.Where(s=>s.Encounter is {Script:EncounterScenarioScript.Kind.Giver} run&&(held||run.Spawn!=EncounterScenarioScript.SpawnState.Spawned))
            .OrderBy(s=>s.Id).ToArray())
        {
            scenarios.Remove(giver.Handle);
            replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,giver.Name,giver.Id));
            var drop=exclude||giver.Encounter!.Spawn==EncounterScenarioScript.SpawnState.Spawned;
            if(giver.Parent is {} parentHandle&&scenarios.TryGetValue(parentHandle,out var parent))
                scenarios[parentHandle]=parent with{GiverLive=null,GiverRetryAt=now+EncounterScenarioScript.GiverRetryMilliseconds,
                    GiverExcluded=drop?[..parent.GiverExcluded.TakeLast(EncounterScenarioScript.MaximumGiverStarts*4-1),giver.Encounter!.Entity]:parent.GiverExcluded};
            Log("giver.stop","Mission giver stopped by the server; another NPC may be promoted.",("scenarioId",giver.Id.ToString()),("steps",cause));
        }
    }
    /// <summary>A batch is due once its delay has passed since the opener or, when report-gated, since the first gating report after the opener.</summary>
    private static bool Due(ScenarioReplayBatch batch,Scenario scenario,long now)=>batch.AfterReportState is {} kind
        // An Operations chain's completion releases the report-gated batches still ahead of its completion batch (a report that never came
        // must not hold the success back).
        ?scenario.Sightings.TryGetValue(kind,out var seen)&&now-seen>=batch.AfterMilliseconds
            ||kind!=NativeOperationsPack.CompletionGate&&scenario.Sightings.ContainsKey(NativeOperationsPack.CompletionGate)
        :now-scenario.OpenedAt>=batch.AfterMilliseconds;
    /// <summary>A commit-time effect (runs only if the reliable group commits; e.g. the Operations death count of an RPC123).</summary>
    internal void AfterCommit(Action effect){ArgumentNullException.ThrowIfNull(effect);effects.Add(effect);}

    // ---------------- Operations stage script (OPERATIONS.md section 5d) ----------------
    // EVIDENCE (full-20261101-072857, solo runs 1 and 2): no RPC136 at all; the official server pushed every RPC148 itself, after the client's
    // island assignment at the operation site, and drove the stage changes from the client's islands, subscriptions, leaves and death.

    /// <summary>
    /// The run of the entered operation, synchronized with <see cref="operationSite"/>: a new operation id starts a fresh run (stage 0). Without a
    /// site (no operation, or a pack without stages) nothing new starts (null), but the last run is kept: the quit's wing/leave ends the
    /// operation before the client's RPC139 (2 of 2), and that leave must still answer the stage stop; the leave then drops the run.
    /// </summary>
    private OperationRun? Run()
    {
        var site=operationSite?.Invoke();
        if(site?.Record.Stages is not {} stages)return null;
        factionMap=site.Factions;
        if(operation is not {} run||run.OperationId!=site.OperationId)
        {
            // The deaths (and extraction dockings) before this session's run are not this run's to handle.
            operation=run=new(site.OperationId,site.Record,stages,0,false,site.Deaths){Dockings=site.Dockings};
            Log("operation.run","Operation stage script attached to the entered operation.",("operation",site.OperationId.ToString()),
                ("template",site.Record.Template),("roles",string.Join(",",stages.Scenarios.Select(s=>s.Role))));
        }
        return run;
    }

    /// <summary>
    /// The client's island request was assigned (RPC3 sent): the stage scenario to push for it, if any.
    /// <list type="bullet">
    /// <item>A frame other than the start placement's (supercruise, another body): nothing (EVIDENCE: the supercruise islands, 2 of 2).</item>
    /// <item>Nearest the runner (the start placement): the brief while the stage is 0 and the brief was never left (2 of 2); else nothing (UNKNOWN).</item>
    /// <item>Nearest the megaship (the stage scenarios' position): stage 0 = the transit, which leads to the stage (2 of 2); a later stage = the
    /// stage scenario again: the direct recording when the island is docked (2 of 2, both docked at the megaship), else the arrival recording
    /// (POLICY: an undocked return was not recorded).</item>
    /// </list>
    /// POLICY: the RPC148 follows the island assignment in the same reply (official: 0.4 s to 1.1 s later, on the server's tick).
    /// </summary>
    internal IReadOnlyList<EdServerCallEnvelope> OperationIsland(EdServerIslandRequest island,ulong controller,Func<ulong>? allocate)
    {
        ArgumentNullException.ThrowIfNull(island);
        var replies=new List<EdServerCallEnvelope>();
        if(Run() is null)return replies;
        try
        {
            var run=Death(controller,replies);
            if(run.Stages.Chain.Count>0){ChainIsland(run,island,controller,allocate,replies);return replies;}
            var placement=run.Record.Start.Placement;
            if(island.Address!=placement.Frame){Log("operation.island.away","Island outside the operation site's frame; no stage scenario.");return replies;}
            var stage=run.Stages.Find(NativeOperationScenarioRole.Arrival)??run.Stages.Find(NativeOperationScenarioRole.Direct);
            var runner=Distance(island,placement.X,placement.Y,placement.Z);
            var megaship=stage is null?double.PositiveInfinity:Distance(island,stage.X,stage.Y,stage.Z);
            if(runner<=megaship)
            {
                if(run.Stage==0&&!run.BriefDone&&run.Brief is null&&run.Stages.Find(NativeOperationScenarioRole.Brief) is {} brief)
                    operation=run with{Brief=Start(brief,controller,allocate,replies)};
                else Log("operation.island.runner","Island at the runner; no stage scenario (the brief was left or the stage moved on).",("stage",run.Stage.ToString()));
                return replies;
            }
            if(stage is null||run.Transit is not null||run.StageScenario is not null)
            {Log("operation.island.live","Island at the megaship while its scenario is live (or none is recorded); nothing new.");return replies;}
            if(run.Stage==0&&run.Stages.Find(NativeOperationScenarioRole.Transit) is {} transit)
            {operation=run with{Transit=Start(transit,controller,allocate,replies)};return replies;}
            var again=island.Claims.Count!=0?run.Stages.Find(NativeOperationScenarioRole.Direct)??stage:run.Stages.Find(NativeOperationScenarioRole.Arrival)??stage;
            var handle=Start(again,controller,allocate,replies);
            if(run.Stage==0)run=AddStage(run with{Stage=again.Stage},controller,replies); // no transit recorded: the stage change goes with the start
            operation=run with{Stage=again.Stage,StageScenario=handle,StageStartedAt=clock()};
            return replies;
        }
        catch{foreach(var reply in replies)reply.Dispose();throw;}
    }

    /// <summary>
    /// The script steps that ride on a channel call (POLICY: the official server sent them on its own tick):
    /// <list type="bullet">
    /// <item>A death since the last call (NativeOperationsServices counts RPC123): the live stage scenario stops with RPC149, RPC108, RPC110,
    /// RPC113 (EVIDENCE 1 of 1: 4.2 s after the RPC123, with the client's next RPC144); the next island at the megaship starts it again.</item>
    /// <item>The transit's opener is <see cref="TransitToStageMilliseconds"/> old: the stage scenario starts with RPC108 (its stage) and RPC110.</item>
    /// <item>The stage scenario is <see cref="TransitStopMilliseconds"/> old: the transit stops (RPC149 only).</item>
    /// </list>
    /// </summary>
    private void OperationSteps(ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies)
    {
        if(Run() is null)return;
        var run=Death(controller,replies);
        var now=clock();
        if(run.Stages.Chain.Count>0){operation=ChainSteps(run,controller,allocate,replies,now);return;}
        if(run.Transit is {} transitHandle&&run.StageScenario is null&&scenarios.TryGetValue(transitHandle,out var transit)&&transit.Opened
            &&now-transit.OpenedAt>=TransitToStageMilliseconds&&(run.Stages.Find(NativeOperationScenarioRole.Arrival)??run.Stages.Find(NativeOperationScenarioRole.Direct)) is {} stage)
        {
            var handle=Start(stage,controller,allocate,replies);
            run=run with{Stage=stage.Stage,StageScenario=handle,StageStartedAt=now};
            run=AddStage(run,controller,replies);
        }
        if(run.Transit is {} ending&&run.StageScenario is not null&&now-run.StageStartedAt>=TransitStopMilliseconds)
        {
            if(scenarios.Remove(ending,out var done))
            {
                replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,done.Name,done.Id));
                Log("operation.transit.stop","Transit scenario stopped after the stage scenario started.",("scenario",done.Name),("scenarioId",done.Id.ToString()));
            }
            run=run with{Transit=null};
        }
        operation=run;
    }

    /// <summary>A death counted since the run last looked (RPC123 on the missions session): the live stage scenario stops (RPC149, RPC108, RPC110,
    /// RPC113). Checked on every channel call and before every island, so a restart island never finds the dead run's scenario still live.</summary>
    private OperationRun Death(ulong controller,List<EdServerCallEnvelope> replies)
    {
        var run=operation!;
        if(operationSite?.Invoke() is not {} site||site.Deaths<=run.Deaths)return run;
        run=run with{Deaths=site.Deaths};
        if(run.StageScenario is {} live&&scenarios.Remove(live,out var stopped))
        {
            replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,stopped.Name,stopped.Id));
            // A chain's brief (stage 0) is live here too; only a stage scenario is followed by RPC108/110/113 (as on a leave).
            if(run.Stage>0)run=AddStageEnd(run,controller,replies,"death");
            run=run with{StageScenario=null};
        }
        else Log("operation.death","Death inside the operation without a live stage scenario; nothing to stop.");
        operation=run;
        return run;
    }

    // ---------------- Operations chain stages (a start derived from a joined run, OPERATIONS.md section 8) ----------------

    /// <summary>
    /// An island assignment during a chain run: the next stage when it starts on an island (the brief at the runner, a site stage at its frame,
    /// nearer its position than the runner when both share the frame); else, while no chain stage is live after a leave or a death, the current
    /// stage (any after the brief) again on an island at its frame and position (POLICY: the official restart of a chain stage was not
    /// captured); else nothing.
    /// </summary>
    private void ChainIsland(OperationRun run,EdServerIslandRequest island,ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies)
    {
        var chain=run.Stages.Chain;
        if(run.ChainNext<chain.Count&&chain[run.ChainNext] is {Chain:{On:NativeOperationStartTrigger.Runner or NativeOperationStartTrigger.Site}} next
            &&AtChainIsland(run,island,next))
        {
            operation=StartChain(run,run.ChainNext,controller,allocate,replies,clock());
            return;
        }
        if(run.StageScenario is null&&!run.Completed&&run.ChainCurrent>=1&&chain[run.ChainCurrent] is {Chain.On:not NativeOperationStartTrigger.Runner} current
            &&AtChainIsland(run,island,current))
        {
            var handle=Start(current,controller,allocate,replies);
            operation=run with{StageScenario=handle,StageStartedAt=clock()};
            Log("operation.chain.restart","Chain stage started again on an island at its site (POLICY).",("scenario",current.Name),("stage",run.Stage.ToString()));
            return;
        }
        Log("operation.island.chain","Island during the chain; no chain stage starts here.",("next",run.ChainNext.ToString()),("live",(run.StageScenario is not null).ToString()));
    }
    private static bool AtChainIsland(OperationRun run,EdServerIslandRequest island,NativeOperationScenario stage)
    {
        var start=stage.Chain!;var runner=run.Record.Start.Placement;
        if(island.Address!=start.Frame)return false;
        if(runner.Frame!=start.Frame)return true;
        var toRunner=Distance(island,runner.X,runner.Y,runner.Z);
        if(start.On==NativeOperationStartTrigger.Runner)
            return run.Stages.Chain.Where(s=>s.Chain is {On:NativeOperationStartTrigger.Site} site&&site.Frame==start.Frame).All(s=>toRunner<=Distance(island,s.X,s.Y,s.Z));
        return Distance(island,stage.X,stage.Y,stage.Z)<toRunner;
    }

    /// <summary>
    /// Starts chain stage <paramref name="index"/>: RPC148; when its stage index is higher, RPC108 and its RPC110 (the recorded one of its start, else
    /// the start group's); the previous live stage is stopped at its recorded delay (RPC149 only, EVIDENCE 2 of 2: 4.0 s after the next started).
    /// </summary>
    private OperationRun StartChain(OperationRun run,int index,ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies,long now)
    {
        var next=run.Stages.Chain[index];var start=next.Chain!;
        ChainStopNow(run,controller,replies);
        var previous=run.StageScenario is {} live&&run.ChainCurrent>=0&&run.Stages.Chain[run.ChainCurrent].Chain!.StopMilliseconds is {} stopMs?(live,now+stopMs):((uint,long)?)null;
        var handle=Start(next,controller,allocate,replies);
        var wings=0;
        if(next.Stage>run.Stage)
        {
            using(var stage=EdServerOperationsStartCodec.WriteStageReply(run.OperationId,next.Stage))replies.Add(stage.ToEnvelope(controller));
            var wing=start.Wings.Count>0&&start.Wings[0].Milliseconds<=50?start.Wings[0].Reply:run.Record.Data[1];
            if(start.Wings.Count>0&&start.Wings[0].Milliseconds<=50)wings=1;
            run=SendState(run,wing,controller,replies);
            Log("operation.stage","Operation stage sent (RPC108, RPC110).",("operation",run.OperationId.ToString()),("stage",next.Stage.ToString()));
        }
        Log("operation.chain.start","Chain stage started.",("scenario",next.Name),("index",index.ToString()),("trigger",start.On.ToString()),
            ("previousStop",previous is null?"none":"timed"));
        return run with{Stage=Math.Max(run.Stage,next.Stage),StageScenario=handle,StageStartedAt=now,ChainCurrent=index,ChainNext=index+1,ChainStartedAt=now,
            WingsSent=wings,UndockAt=long.MinValue,ChainStop=previous};
    }
    /// <summary>A pending server stop of a previous chain stage goes out now (before another stage starts).</summary>
    private void ChainStopNow(OperationRun run,ulong controller,List<EdServerCallEnvelope> replies)
    {
        if(run.ChainStop is not {} stop||!scenarios.Remove(stop.Handle,out var done))return;
        replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,done.Name,done.Id));
        Log("operation.chain.stop","Previous chain stage stopped by the server.",("scenario",done.Name),("scenarioId",done.Id.ToString()));
    }

    /// <summary>
    /// The timed steps of a chain run (on every channel call): the previous stage's stop, the current stage's RPC110 updates, the next stage's
    /// start ("after": its delay since the current stage started, POLICY; "undock": its delay since the first undock report since then,
    /// EVIDENCE 1 of 1), and the completion: a new extraction docking grant, then <see cref="CompletionAfterDockingMilliseconds"/>, opens the
    /// live stage's "complete" batches; RPC108 and RPC114 follow them (<see cref="OperationCompletion"/>); the stage stops at its recorded delay.
    /// </summary>
    private OperationRun ChainSteps(OperationRun run,ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies,long now)
    {
        var chain=run.Stages.Chain;
        if(run.ChainStop is {} stop&&now>=stop.At){ChainStopNow(run,controller,replies);run=run with{ChainStop=null};}
        // Extraction grants count only while the last stage waits for them (a grant before it, or after the completion, is not that dock).
        if((run.ChainNext<chain.Count||run.Completed)&&operationSite?.Invoke() is {} seen&&seen.Dockings!=run.Dockings)run=run with{Dockings=seen.Dockings};
        if(run.ChainCurrent>=0&&run.StageScenario is not null)
        {
            var wings=chain[run.ChainCurrent].Chain!.Wings;
            while(run.WingsSent<wings.Count&&now-run.ChainStartedAt>=wings[run.WingsSent].Milliseconds)
            {
                var wing=wings[run.WingsSent].Reply;
                run=SendState(run,wing,controller,replies);
                Log("operation.chain.wing","Chain stage RPC110 update sent.",("index",run.ChainCurrent.ToString()),("update",run.WingsSent.ToString()),("bits",wing.PayloadBits.ToString()));
                run=run with{WingsSent=run.WingsSent+1};
            }
        }
        if(run.ChainNext<chain.Count&&run.StageScenario is not null&&chain[run.ChainNext].Chain is {} next
            &&(next.On==NativeOperationStartTrigger.After&&now-run.ChainStartedAt>=next.Milliseconds
               ||next.On==NativeOperationStartTrigger.Undock&&run.UndockAt>=run.ChainStartedAt&&now-run.UndockAt>=next.Milliseconds))
            run=StartChain(run,run.ChainNext,controller,allocate,replies,now);
        if(run.Stages.Completion is {} completion&&!run.Completed&&run.ChainNext==chain.Count)
        {
            var site=operationSite?.Invoke();
            if(site is not null&&site.Dockings>run.Dockings)
            {
                run=run with{Dockings=site.Dockings,DockedAt=run.DockedAt==long.MinValue?now:run.DockedAt};
                Log("operation.extraction.docked","Extraction docking seen; the completion follows.",("afterMs",CompletionAfterDockingMilliseconds.ToString()));
            }
            if(run.DockedAt!=long.MinValue&&now-run.DockedAt>=CompletionAfterDockingMilliseconds&&run.StageScenario is {} live&&scenarios.TryGetValue(live,out var last))
            {
                scenarios[live]=last with{Sightings=new Dictionary<byte,long>(last.Sightings){[NativeOperationsPack.CompletionGate]=now}};
                run=run with{Completed=true,CompletionPending=true,CompletedAt=now};
            }
        }
        if(run.Completed&&!run.CompletionPending&&run.Stages.Completion?.StopMilliseconds is {} after&&now-run.CompletedAt>=after
            &&run.StageScenario is {} ending&&scenarios.Remove(ending,out var done))
        {
            replies.Add(EdServerScenarioChannelCodec.CreateStopped(controller,done.Name,done.Id));
            Log("operation.chain.stop","Last chain stage stopped after the completion.",("scenario",done.Name),("scenarioId",done.Id.ToString()));
            run=run with{StageScenario=null};
        }
        return run;
    }

    /// <summary>
    /// The completion's RPC108 (the recorded final stage) and RPC114 {operation id, the recorded reward with "credits" = the commander's balance at
    /// active/start + creditsDelta less the paid crew's wages, "mercCoins" = the coin balance at active/start + mercCoinsDelta}, after the
    /// completion batch of the same call (EVIDENCE 1 of 1: Generic_Success, RPC108 stage 4, RPC114 0.1 s later; its "credits" was the start
    /// balance + 3,000,000 of 4,000,000 with crew shares 0.13 + 0.12). The reward is then handed to the operations service
    /// (<see cref="NativeOperationSite.Completed"/>), which pays it into the save at the return (owner decision 2026-11-13, OPERATIONS.md 8b).
    /// </summary>
    private void OperationCompletion(ulong controller,List<EdServerCallEnvelope> replies)
    {
        if(operation is not {CompletionPending:true,Stages.Completion:{} completion} run)return;
        // The completion batch goes first (the stage's earlier timed batches may still be due before it: batches go out in order).
        if(run.StageScenario is {} live&&scenarios.TryGetValue(live,out var last)&&last.Template is {} template
            &&template.Batches.Skip(last.NextBatch).Any(batch=>batch.AfterReportState==NativeOperationsPack.CompletionGate))return;
        operation=run with{CompletionPending=false,Stage=Math.Max(run.Stage,completion.Stage)};
        using(var stage=EdServerOperationsStartCodec.WriteStageReply(run.OperationId,completion.Stage))replies.Add(stage.ToEnvelope(controller));
        var reward=(System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(completion.Reward)!;
        var site=operationSite?.Invoke();var credits=site?.Credits;
        var delta=reward["creditsDelta"] is System.Text.Json.Nodes.JsonValue value&&value.TryGetValue<long>(out var d)?d:0;
        var net=NativeOperationRewards.Net(delta,site?.CrewShares??[]);
        var document=new System.Text.Json.Nodes.JsonObject{["credits"]=credits is {} balance?balance+net:net};
        if(site?.MercCoins is {} coins&&reward["mercCoinsDelta"] is System.Text.Json.Nodes.JsonValue coinValue&&coinValue.TryGetValue<long>(out var coinDelta)
            &&reward.ContainsKey("mercCoins"))
            // The balance the return will pay (NativeOperationRewards.Pay -> NativeMercCoinPolicy.Earn): the official caps of decision D64.
            reward["mercCoins"]=coinDelta>0
                ?NativeMercCoinPolicy.Apply(coins,site.MercCoinWeek,coinDelta,NativeMercCoinPolicy.Week(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),NativeMercCoinPolicy.Caps.Official).Balance
                :NativeMercCoinPolicy.Add(coins,coinDelta);
        foreach(var (key,node) in reward.ToArray()){reward.Remove(key);document[key]=node;}
        using(var wire=EdServerOperationsStartCodec.WriteCompletion(run.OperationId,System.Text.Encoding.UTF8.GetBytes(document.ToJsonString())))
            replies.Add(wire.ToEnvelope(controller));
        Log("operation.complete","Operation completed (RPC108, RPC114); the reward is paid into the save at the return.",
            ("operation",run.OperationId.ToString()),("stage",completion.Stage.ToString()),("creditsDelta",delta.ToString()),("credited",net.ToString()),
            ("balance",credits is null?"unknown":"local"));
        site?.Completed?.Invoke(completion.Reward);
    }

    /// <summary>An operation stage event with its recorded faction ids (bag ids and id lists: the team setups' key-13 lists, a spawn's key 6) replaced
    /// by the ids RPC107 was served with (NativeOperationSite.Factions); any other event unchanged.</summary>
    private ScenarioEvent OperationFactions(Scenario scenario,ScenarioEvent e)
    {
        if(scenario.Role is null||factionMap.Count==0)return e;
        var map=factionMap;
        if(!e.Bag.Ids.Any(x=>map.ContainsKey(x.Value))&&!e.Bag.IdLists.Any(x=>x.Value.Any(map.ContainsKey)))return e;
        ulong Map(ulong value)=>map.TryGetValue(value,out var to)?to:value;
        return e with{Bag=e.Bag with{Ids=e.Bag.Ids.Select(x=>new ScenarioKeyed<ulong>(x.Key,Map(x.Value))).ToArray(),
            IdLists=e.Bag.IdLists.Select(x=>new ScenarioKeyed<IReadOnlyList<ulong>>(x.Key,x.Value.Select(Map).ToArray())).ToArray()}};
    }

    /// <summary>Starts a recorded stage scenario: RPC148 {name, fresh id, recorded position}, requester = this commander; returns its handle.</summary>
    private uint Start(NativeOperationScenario recorded,ulong controller,Func<ulong>? allocate,List<EdServerCallEnvelope> replies)
    {
        var handle=ServerHandleBase+nextServerHandle++;
        var scenario=new Scenario(handle,recorded.Name,recorded.Name,Allocate(allocate),user,recorded.X,recorded.Y,recorded.Z,false)
            {Template=recorded.Template,Role=recorded.Role,Pose=new(0,recorded.X,recorded.Y,recorded.Z,0,0,0,false)};
        scenarios[handle]=scenario;
        replies.Add(EdServerScenarioChannelCodec.CreateStarted(controller,scenario.Name,scenario.Id,scenario.X,scenario.Y,scenario.Z));
        Log("operation.start","Operation stage scenario started by the server.",("scenario",scenario.Name),("role",recorded.Role.ToString()),
            ("scenarioId",scenario.Id.ToString()),("stage",recorded.Stage.ToString()));
        return handle;
    }
    /// <summary>
    /// UNVERIFIED, off by default: whether a stage end (leave or death) re-sends the last RPC110 this run sent instead of the recorded one of the
    /// start group. RPC110 is full state, so the start group's state (list 5 empty) makes the client reset a jump node already set (EXE
    /// 223B160/223AF60); what the official server sent on a leave or death after AllDocked's jump was never captured, so the recorded behaviour
    /// (the start group's state) stays the default.
    /// </summary>
    internal const bool ResendLastStateOnStageEnd=false;
    /// <summary>RPC108 (the run's stage) and RPC110 (the recorded one of the start group, readdressed and rebased, <see cref="SendState"/>; at a
    /// stage end with <see cref="ResendLastStateOnStageEnd"/>, the last one sent). Returns the run with the shift and the sent state.</summary>
    private OperationRun AddStage(OperationRun run,ulong controller,List<EdServerCallEnvelope> replies,bool stageEnd=false)
    {
        using(var stage=EdServerOperationsStartCodec.WriteStageReply(run.OperationId,run.Stage))replies.Add(stage.ToEnvelope(controller));
        if(stageEnd&&ResendLastStateOnStageEnd&&run.LastState is {} last)
#pragma warning disable CS0162 // the unverified branch is compiled while the switch is off
            replies.Add(new EdServerCallEnvelope(controller,false,last.PayloadBits,last.Payload.ToArray()));
#pragma warning restore CS0162
        else run=SendState(run,run.Record.Data[1],controller,replies);
        Log("operation.stage","Operation stage sent (RPC108, RPC110).",("operation",run.OperationId.ToString()),("stage",run.Stage.ToString()));
        return run;
    }
    /// <summary>The stage scenario stopped: RPC108 (the current stage again), RPC110 and RPC113. Returns the run (<see cref="AddStage"/>).</summary>
    private OperationRun AddStageEnd(OperationRun run,ulong controller,List<EdServerCallEnvelope> replies,string cause)
    {
        run=AddStage(run,controller,replies,stageEnd:true);
        using(var end=EdServerOperationsStartCodec.WriteStageEnd(run.OperationId))replies.Add(end.ToEnvelope(controller));
        Log("operation.stage.end","Operation stage scenario stopped (RPC108, RPC110, RPC113).",("operation",run.OperationId.ToString()),
            ("stage",run.Stage.ToString()),("cause",cause));
        return run;
    }
    /// <summary>
    /// The jump delay of the recorded jump-in (seconds): <c>Operation_AllDocked</c> calls <c>Operation_TriggerBodysiteJump("RunnerJumpIn", 1)</c>
    /// and the official list 5 time was the send second + 1 (EVIDENCE 1 of 1, operations-runner-jumpin.md 2.3). Template-specific (POLICY for
    /// other templates): a different recorded delay only moves the jump within that much of the rebased send.
    /// </summary>
    internal const long RecordedJumpDelaySeconds=1;
    /// <summary>
    /// The recorded game-clock send second of an RPC110, derived from its content (the pack stores no absolute time, and the capture's own times
    /// follow the capture PC clock, about 139 s behind the game clock): the earliest of every jump-in time less <see cref="RecordedJumpDelaySeconds"/>
    /// and every objective timer start other than 0 (EVIDENCE 1 of 1: the 978-bit timer start 1794527598 is its send second, 54.19 s after the 352-bit
    /// jump's send second 1794527544). Null: the state carries no absolute time.
    /// </summary>
    internal static long? RecordedSendSeconds(EdServerOperationState state)
    {
        long? earliest=null;
        void Take(ulong value){if(value<=long.MaxValue&&(earliest is null||(long)value<earliest))earliest=(long)value;}
        foreach(var jump in state.Jumps)if(jump.In!=EdServerOperationsStartCodec.NoTime&&jump.In>=(ulong)RecordedJumpDelaySeconds)Take(jump.In-(ulong)RecordedJumpDelaySeconds);
        foreach(var objective in state.Objectives)if(objective.Timer is {Start:not 0} timer)Take(timer.Start);
        return earliest;
    }
    /// <summary>
    /// Sends a recorded RPC110 of this run: addressed to the run's operation and with every absolute time (list 5 jump times, list 2 timer
    /// starts) moved onto the game clock by one shift per run, fixed at the first time-bearing RPC110 as <see cref="UnixClock"/> now less its
    /// recorded send second (<see cref="RecordedSendSeconds"/>). One shift keeps every later RPC110 of the run consistent: the jump element
    /// repeats unchanged, so the client's list 5 diff (EXE 223B160) sees no change. Returns the run with the shift and the sent state.
    /// </summary>
    private OperationRun SendState(OperationRun run,NativeMissionReply recorded,ulong controller,List<EdServerCallEnvelope> replies)
    {
        EdServerOperationState? state;
        try{state=EdServerOperationsStartCodec.TryReadState(recorded.Payload,recorded.PayloadBits);}catch(InvalidDataException){state=null;}
        var shift=run.TimeShift;
        if(shift is null&&state is not null&&RecordedSendSeconds(state) is {} sent)
        {
            shift=UnixClock()-sent;
            Log("operation.state.clock","Replayed RPC110 times rebased onto the game clock.",("recordedSend",sent.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("shiftSeconds",shift.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        var (payload,rebased)=StateRebase(recorded.Payload,recorded.PayloadBits,run.OperationId,shift??0);
        if(!rebased)Log("operation.state.raw","RPC110 not decoded (list 3 non-empty or an unknown grammar): only readdressed, its times stay as recorded.",("bits",recorded.PayloadBits.ToString()));
        replies.Add(new EdServerCallEnvelope(controller,false,recorded.PayloadBits,payload));
        return run with{TimeShift=shift,LastState=new(recorded.PayloadBits,payload)};
    }
    private static double Distance(EdServerIslandRequest island,double x,double y,double z)
    {var dx=island.X-x;var dy=island.Y-y;var dz=island.Z-z;return Math.Sqrt(dx*dx+dy*dy+dz*dz);}

    /// <summary>The commander's side in a report: root bag Ids 26, else 27 (0 and max are no side).</summary>
    private static ulong? ReportedSide(ScenarioReport report)
    {
        foreach(var key in (byte[])[26,27])
            if(report.Root.Bag.Ids.FirstOrDefault(i=>i.Key==key).Value is var side&&side!=0&&side!=ulong.MaxValue)return side;
        return null;
    }
    /// <summary>
    /// Whether a ground zone mirrors its recorded teams. The recorded start puts the commander on TeamB (k11) and maps list 8 [@request.d,
    /// @request.c] onto list 19 [TeamB, TeamA], so TeamB = D: right when the commander enlisted with D (the official capture). EVIDENCE (live TEST
    /// 2026-11-28): a commander who enlisted with C was put on D's team; the HUD and the capture lines followed the enlisted side, so they showed
    /// the pools the wrong way round and called his captures the enemy's. Mirroring C and D makes TeamB the enlisted side; every other recorded
    /// event is symmetric (the k1 and CapturePoint pairs) or follows TeamB (the k27 voice). An unreported or unknown side keeps the record.
    /// </summary>
    internal static bool TeamsFor(ulong c,ulong d,ulong enlisted)=>enlisted!=0&&c!=d&&enlisted==c;

    private ScenarioReplayContext Context(Scenario scenario,ulong counter,ulong objective)=>
        new(scenario.Requester,scenario.Id,scenario.Values.A,scenario.Values.B,scenario.TeamsSwapped?scenario.Values.D:scenario.Values.C,
            scenario.TeamsSwapped?scenario.Values.C:scenario.Values.D,counter,objective)
            {Avatar=avatar,Pose=scenario.Pose,Mission=scenario.Encounter?.Mission??0,Seed=scenario.Encounter?.Seed,Entity=scenario.Encounter?.Entity??0,
             Item=scenario.Encounter?.Texts.Item,Giver=scenario.Encounter?.Texts.Giver};

    /// <summary>One reply letter (official letter type from <see cref="NativeReplyLetters"/>, unaligned server body).</summary>
    internal static byte[] Frame(EdServerCallEnvelope response)
    {
        var bodyBits=EdServerCallEnvelopeCodec.GetBodyBitLength(response,alignedValues:false);
        var bytes=new byte[(16+bodyBits+7)>>3];
        var p=0;
        EdServerControlMessageCodec.WriteLetterType(bytes,ref p,NativeReplyLetters.For(response),16);
        EdServerCallEnvelopeCodec.WriteBody(bytes.AsSpan(),ref p,response,alignedValues:false);
        return bytes;
    }

    private ulong Allocate(Func<ulong>? allocate)
    {
        if(allocate is not null)
            try{return allocate();}
            catch(InvalidOperationException){}
        // Isolated fallback (no session allocator): a private non-zero local range.
        return 0x0000_0F00_0000_0000UL+ ++localIds;
    }

    /// <summary>The kinds of the decisions not yet committed (tests).</summary>
    internal IReadOnlyList<string> PendingDecisionKinds=>decisions.Select(d=>d.Kind).ToArray();
    /// <summary>The decisions not yet committed, with their fields (tests).</summary>
    internal IReadOnlyList<Decision> PendingDecisions=>decisions.ToArray();
    /// <summary>
    /// DIAGNOSTIC (docs/justice/SETTLEMENT-ALARM.md; no reply changes): announces the settlement visit (the live Generate_Encounters parent's RPC136 B,
    /// its bodysiteId) and the report's settlement game events (root kind 10, Strings 11) to <see cref="NativeSettlementAlarms"/>, through the committed
    /// effects (a discarded fork writes nothing). Each name logs once per visit, on its first sighting: <c>justice alarm.seen</c> when alarm-related, else
    /// <c>justice settlement.event</c> (a report with no visit logs nothing). The leave logs <c>justice alarm.summary</c> with each alarm-related name's
    /// report count and first / last age, so a repeated event and its stop are visible. A report without kind-10 states costs one scan.
    /// OWNER RULE (2026-11-29, siren rule step 2): the same report's alarm changes, classified from the raw names (<see cref="NativeSettlementAlarms.AlarmSignals"/>),
    /// set the visit's alarm state that crime/commit reads; applied in the same committed effect, before the diagnostic lines.
    /// </summary>
    private void AlarmProbe(ScenarioReport report)
    {
        if(user==0)return;
        var u=user;var store=alarms;
        if(scenarios.Values.FirstOrDefault(s=>s.Opened&&s.Parent is null&&s.Name==EncounterScenarioScript.Parent) is {Values.B:var site}&&site!=alarmVisit)
        {
            alarmVisit=site;effects.Add(()=>store.Enter(u,site));
        }
        var events=NativeSettlementAlarms.GameEvents(report);
        var signals=NativeSettlementAlarms.AlarmSignals(report);
        if(events.Count==0&&signals.Count==0)return;
        effects.Add(()=>
        {
            store.Signals(u,signals);
            foreach(var name in events)
            {
                if(store.Event(u,name) is not {First:true} seen)continue;
                var related=NativeSettlementAlarms.AlarmRelated(name);
                OfflineDiagnostics.Current?.Write("info","justice",related?"alarm.seen":"settlement.event",
                    related?"A settlement alarm-related game event was first reported this visit (diagnostic).":"A settlement game event was first reported this visit (diagnostic).",
                    new Dictionary<string,string?>
                    {
                        ["name"]=name,["raises"]=seen.Raises?"1":"0",["crimesBefore"]=NativeSettlementAlarms.Number(seen.CrimesBefore),
                        ["lastCrimeAgeSeconds"]=NativeSettlementAlarms.Number(seen.LastCrimeAgeSeconds),["visitAgeSeconds"]=NativeSettlementAlarms.Number(seen.VisitAgeSeconds),
                    });
            }
        });
    }
    /// <summary>The leave (RPC139) ends the probe's settlement visit and logs its summary (no line when there was no visit).</summary>
    private void AlarmLeave()
    {
        if(user==0)return;
        alarmVisit=0;var u=user;var store=alarms;
        effects.Add(()=>
        {
            if(store.Leave(u) is not {} summary)return;
            OfflineDiagnostics.Current?.Write("info","justice","alarm.summary","A settlement visit ended: its alarm-related game events (diagnostic).",
                new Dictionary<string,string?>
                {
                    ["visitAgeSeconds"]=NativeSettlementAlarms.Number(summary.VisitAgeSeconds),["crimes"]=NativeSettlementAlarms.Number(summary.Crimes),
                    ["events"]=NativeSettlementAlarms.Events(summary),
                });
        });
    }
    private void Log(string kind,string message,params (string Key,string? Value)[] fields)
        =>decisions.Add(new(kind,message,fields.ToDictionary(f=>f.Key,f=>f.Value)));

    /// <summary>Writes the committed decisions (scenario names are game data; the requester id is never logged).</summary>
    internal void Commit(string role)
    {
        foreach(var decision in decisions)
        {
            var fields=new Dictionary<string,string?>(decision.Fields){["sessionRole"]=role};
            OfflineDiagnostics.Current?.Write(decision.Kind is "unparsed" or "ack.unexpected" or "encounter.seed-missing" or "encounter.spawn.exhausted" or "encounter.spawn.quiet" or "encounter.other-mission"
                or "encounter.request-missing"?"warning":"info",
                "scenario.channel","scenario."+decision.Kind,decision.Message,fields);
        }
        decisions.Clear();
        foreach(var effect in effects)effect();
        effects.Clear();
    }
}
