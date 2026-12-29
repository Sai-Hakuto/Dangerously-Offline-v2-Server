using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>One letter of the client as the application takes it: its type and the one body that type has.
/// Contract: docs/contracts/sessions/LocalReplicationApplication.md, table L.</summary>
internal sealed record LocalApplicationCommand(byte Type,EdServerStartServerAdmin? Start=null,
    EdServerSessionRequest? Request=null,EdServerSessionMembers? Members=null,EdServerSessionJoined? Joined=null,
    EdServerSessionLeft? Left=null,EdServerObjectStateAcknowledgement? StateAck=null,EdServerObjectSalute? Salute=null,EdServerCallEnvelope? Call=null,EdServerObjectUpdate? State=null,bool AlignedCallValues=false):IDisposable
{
    internal static LocalApplicationCommand Read(byte type,ReadOnlySpan<byte> bytes,ref int position,bool alignedCallValues=false)
    {
        // One reader per letter type; only the reader moves the position.
        const int CredentialBound=256,StartBodyBound=1041,ListBound=64;
        switch(type)
        {
            case 26:return new(type,Start:EdServerAdminMessageCodec.ReadStartBody(bytes,ref position,CredentialBound,StartBodyBound));
            case 13:return new(type,Request:EdServerSessionMessageCodec.ReadRequestBody(bytes,ref position));
            case 14:return new(type,Members:EdServerSessionMessageCodec.ReadMembersBody(bytes,ref position,ListBound));
            case 15:return new(type,Joined:EdServerSessionMessageCodec.ReadJoinedBody(bytes,ref position,ListBound));
            case 16:return new(type,Left:EdServerSessionMessageCodec.ReadLeftBody(bytes,ref position));
            case 19:return new(type,StateAck:EdServerObjectReplicationCodec.ReadAcknowledgementBody(bytes,ref position));
            case 32:return new(type,Salute:EdServerObjectReplicationCodec.ReadSaluteBody(bytes,ref position));
            case 18 or 33:return new(type,State:EdServerObjectUpdateCodec.ReadBody(bytes,ref position));
            case 20 or 21 or 22 or 23:
                return new(type,Call:EdServerCallEnvelopeCodec.ReadBody(bytes,ref position,alignedCallValues),AlignedCallValues:alignedCallValues);
            default:throw new NotSupportedException("unsupported-letter-type");
        }
    }
    internal byte[] Identity(){
        // The letter is written once more and hashed. A call gets a row of its own size (always in the aligned form), any other letter the fixed row.
        const int FixedRow=1472;
        var callWritten=Call is not null&&Start is null&&Request is null&&Members is null&&Joined is null&&Left is null&&StateAck is null&&Salute is null;
        var row=new byte[callWritten?(16+EdServerCallEnvelopeCodec.GetBodyBitLength(Call!,alignedValues:true)+7)/8:FixedRow];
        try
        {
            var at=0;
            EdServerControlMessageCodec.WriteLetterType(row,ref at,Type,16);
            if(Start is {} start)EdServerAdminMessageCodec.WriteStartBody(row,ref at,start,256,1041);
            else if(Request is {} request)EdServerSessionMessageCodec.WriteRequestBody(row,ref at,request);
            else if(Members is {} members)EdServerSessionMessageCodec.WriteMembersBody(row,ref at,members,64);
            else if(Joined is {} joined)EdServerSessionMessageCodec.WriteJoinedBody(row,ref at,joined,64);
            else if(Left is {} left)EdServerSessionMessageCodec.WriteLeftBody(row,ref at,left);
            else if(StateAck is {} ack)EdServerObjectReplicationCodec.WriteAcknowledgementBody(row,ref at,ack);
            else if(Salute is {} salute)EdServerObjectReplicationCodec.WriteSaluteBody(row,ref at,salute);
            else if(Call is {} call)EdServerCallEnvelopeCodec.WriteBody(row,ref at,call,alignedValues:true);
            else if(State is {} state)EdServerObjectUpdateCodec.WriteBody(row,ref at,state);
            return SHA256.HashData(row.AsSpan(0,(at+7)/8));
        }
        finally{CryptographicOperations.ZeroMemory(row);}
    }
    public void Dispose()
    {
        Start?.Dispose();Call?.Dispose();State?.Dispose();
    }
}

/// <summary>
/// What the letters of one connection of the game mean: the start, the join, the controller object and the calls on it.
/// Every batch is tried on copies (<see cref="Prepare"/>) and applied by <see cref="Plan.Commit"/>.
/// Contract: docs/contracts/sessions/LocalReplicationApplication.md.
/// </summary>
internal sealed class LocalReplicationApplication:IDisposable
{
    private readonly EdServerLocalSessionDefinition definition;
    private readonly ulong remote;
    private readonly byte[] machineDigest,authDigest;
    private readonly bool enableControllerCreation;
    /// <summary>
    /// A controller call without a local implementation: false (default, the replay and conformance harnesses) rejects its reliable group,
    /// true (the live host, <see cref="UnimplementedCallsAccepted"/>) accepts it without a reply and logs a warning.
    /// </summary>
    private readonly bool acceptUnimplementedCalls;
    private readonly ulong controllerReference;
    private EdServerSessionNegotiationMachine? membership;
    private long version;
    private bool closed;
    private bool controllerCreationQueued;
    private bool controllerStateAcknowledged,controllerLiveAcknowledged;
    // The controller's deferred first state (see ControllerFirstStateLetter): built with the create, sent with OBJLive 31 by the first client
    // batch or poll at least FirstStateGapMilliseconds after it, resent once without REP_ACK. Times are session-clock milliseconds.
    private byte[]? controllerFirstState;
    private long controllerCreatedAt;
    private long? controllerStateSentAt;
    private bool controllerStateResent;
    // Capability-key updates after a purchase (CapabilityUpdate): the keys and published revision of the latest primary state built, its
    // sequence, the highest REP_ACK'd primary sequence, and the one update in flight (sent time, resent once without its REP_ACK).
    private readonly Func<EntitlementRevision?>? entitlements;
    /// <summary>RPC0 text messages for this commander's ServerAdmin controller (missions role only, see TakeDueControllerLetters).</summary>
    private readonly NativeServerAdminMessages serverMessages;
    /// <summary>The accepted interceptor test mission's target tag (Thargoid test switch value "mission"); null: not bound.</summary>
    private readonly Func<string?>? missionTarget;
    private uint[]? controllerKeys;
    private long controllerKeysRevision;
    // Live v38: the client REP_ACKs the seq-1 base-0 first state but its capability array stays empty; the same override 98 as a UREP delta on
    // the acked base was applied at once (set=38, result=1). So the first update after the first state's REP_ACK re-sends the current keys
    // even when unchanged (CapabilityUpdate).
    private bool controllerKeysReinforced;
    // The client's capability-set request (controller method 15, letter 23, no arguments) since the last update was built. EVIDENCE (official
    // full-20261031-044401, full-20261101-000606): every override-98 re-send (UREP 18, base != 0) followed a method 15 by 130-250 ms, 15 of 15,
    // the pair right before each commander/login; offline the request went unanswered and LoadGame (1D1AA80) read an empty set (set=0 at
    // 0x1D1B47B, "Odyssey":false). So a committed method 15 makes the next CapabilityUpdate re-send the current keys even when unchanged.
    private bool controllerRefreshRequested;
    internal int ControllerCapabilityRefreshRequests{get;private set;}
    private ushort controllerSequence=1,controllerAckedSequence;
    private byte[]? controllerUpdate;
    private long controllerUpdateSentAt;
    private bool controllerUpdateResent;
    internal int ControllerCapabilityUpdates{get;private set;}
    private bool controllerSaluted,controllerSaluteLive;
    private bool? terrainCapability;
    private readonly uint nativeUserId;
    private readonly bool missionsRole;
    /// <summary>Tells the kill route that this commander's client reports its rewards here (RPC130, <see cref="NativeKillRewards"/>).</summary>
    private readonly IDisposable? killRewardSession;
    private readonly Func<NativeRpcModuleRequest,NativeRpcModuleReply?>? rpcModule;
    private readonly ulong islandId,wakeId;
    private readonly Func<ulong,NativePeerInformation?>? resolvePeer;
    // The client's own player information (RPC13 self lookup -> RPC14), read at request time; null keeps the unavailable reply.
    private readonly Func<NativeLocalPlayerInformation?>? localPlayer;
    private readonly Action<bool>? rpcTransaction;
    // Missions role only: the durable mission business (ServerMissionBridge 80/83/85 and the RPC89 objective record map).
    private readonly Func<NativeMissionCall,NativeMissionReply[]?>? missionHost;
    // Primary role only: the durable cargo bridge (ServerCargoBridge RPC100 canister collection -> RPC101, NativeCargoBridge).
    private readonly Func<NativeMissionCall,NativeMissionReply[]?>? cargoBridge;
    // Both roles: the Operations start path (NativeOperationsServices.HandleNative; OPERATIONS.md slices 2-4): RPC117/118/119 on the missions
    // controller, RPC120/122 on the primary controller of the operation session. The Boolean is the missions role; null = not answered here.
    private readonly Func<NativeMissionCall,bool,NativeMissionReply[]?>? operationsHost;
    // Primary role only: the entered operation's recorded stages (NativeOperationsServices.Site), read by the scenario authority's stage script
    // (OPERATIONS.md slice 5); null = no stage script.
    private readonly Func<NativeOperationSite?>? operationSite;
    internal int MissionReplies{get;private set;}
    internal string RoleName=>missionsRole?"missions":"primary";
    private bool? profileRegistration33,profileRegistration34;
    private uint clientNotificationReceipts;
    private uint? clientScalar128;
    private bool? clientDeathFlag;
    private EdServerAdminSecondaryArchive? secondaryArchive;
    private LocalResourceClaimAuthority claims;
    private LocalScenarioAuthority scenarios; // scenario state-machine channel (RPC136..153), see LocalScenarioAuthority
    private readonly ScenarioReplayTemplates? scenarioTemplates;
    private readonly Func<ulong>? allocateResourceId;
    // Primary role: the commander's mission-target spawn quota (resource claims named after an assassination target).
    private readonly LocalResourceClaimAuthority.MissionTargetQuota? missionTargets;
    /// <summary>RPC18 system markers for a system address (null: no markers known; the RPC module answers with the empty list).</summary>
    private readonly Func<ulong,IReadOnlyList<InstanceDefinitionItem>?>? instanceDefinitions;
    /// <summary>RPC67 override text for a generation key (null: no override; the reply is the established "[]").</summary>
    private readonly Func<ulong,PostGenerationOverride?>? postGenerationOverrides;
    /// <summary>
    /// Primary role only: the host's transit check (OfflineWorldAuthority.Transit). An RPC17 or RPC2 naming another system than the selected one
    /// asks it whether the commander is in transit there (the owner riding along in the owned carrier's jump, NativeCarrierManagement.Transit);
    /// a confirmed system is the selected system for the rest of the batch. Null or a null answer: the request is refused as before.
    /// </summary>
    private readonly Func<ulong,ulong?>? transit;
    // Committed DockingBays grants/renewals, reported to the launch-wide docking authority.
    private readonly Action<ulong?,LocalDockingBayAllocation>? observeDockingBay;
    private LocalStoredStateAuthority storedState=new();
    // Instance-entry pushes after every RPC3 (EdServerInstanceClockCodec, EdServerCodeChallengeCodec): the RPC12 clock and the index of
    // the last RPC133 challenge issued. The index survives Restart, as the official node kept counting across a player's reconnects.
    private readonly Func<ulong> serverClock;
    /// <summary>Seams: the tick clock of the resource-claim authority (null: its default) and the wall clock of the operations catalogue.</summary>
    private readonly Func<long>? tickClock;
    private readonly Func<DateTimeOffset> utcNow;
    private uint codeChallengeIndex;
    // The beacon/resource-site instance entered by the last committed RPC2 (null elsewhere). The official server re-pushed its RPC10
    // scenarios after every RPC4 pose update of that island hook (138/144 RPC4 within 1 s, typically 0.1-0.4 s; the other 6 were
    // coalesced with the next RPC4 or answered 1-2 s later) and never after the next RPC2 that left it.
    private ScenarioInstance? scenarioInstance;
    internal sealed record ScenarioInstance(uint Hook,ulong Frame,IReadOnlyList<ScenarioLocation> Scenarios);
    internal ScenarioInstance? ActiveScenarioInstance=>scenarioInstance;
    internal uint CodeChallengeIndex=>codeChallengeIndex;
    private static readonly System.Diagnostics.Stopwatch ProcessClock=System.Diagnostics.Stopwatch.StartNew();
    /// <summary>Base of the default RPC12 clock: the official values are node uptimes (7.5 h to 103 h in the corpus); 24 h keeps ours in
    /// that range. Only the monotonic millisecond progression is observable.</summary>
    internal const ulong ServerClockBaseMilliseconds=86_400_000;
    /// <summary>The default RPC12 clock: monotonic process milliseconds plus <see cref="ServerClockBaseMilliseconds"/>.</summary>
    internal static ulong ProcessClockMilliseconds()=>ServerClockBaseMilliseconds+(ulong)ProcessClock.ElapsedMilliseconds;
    // The ServerAdmin controller as the pinned client build registers it (contract: "Pinned numbers").
    internal const ushort ControllerConstructionVersion=64655;
    internal const int ControllerOptionalProperties=0;
    internal const int ControllerRegisteredMethods=155;
    // EVIDENCE (official full-20261031-044401 / full-20261101-000606, 13/13 controllers): the first primary-archive state of every
    // ServerAdmin controller came as CertREP letter 33 (seq 1, base 0) carrying only override 98, the capability keys behind the docked
    // panel's Disembark gate (NativeCapabilitySet), then OBJLive 31 (ref48 only), both one server tick (250-575 ms) after the create and
    // after the client's own 15/32 replies; the client then sent REP_ACK 19 (seq 1, primary).
    // EVIDENCE (static 334925; live v36 set=0 with the state in the create's batch): REP receive 652020 silently drops a body whose object
    // does not resolve or is below state 3 (AssigningVariables). INFERENCE (high): the ServerAdmin object is constructed by a later manager
    // tick (639480 -> 642180 -> 8C2A80 -> 63B460), not by the letter-17 handler, so a state in the create's own batch is dropped.
    // Letters 18 and 33 share handler vtable 50CF6B0 and that path; 33 is delivery class 1 (it must follow a SEQ, as every reliable letter
    // we send does). POLICY: the state is deferred by at least FirstStateGapMilliseconds and then carried by the first client batch (end of
    // Prepare) or session poll (TakeDueControllerLetters), whichever comes first, as 33 + 31. The gap is required on both paths: the client's
    // immediate 15/32 replies can precede its construction tick.
    internal const byte ControllerFirstStateLetter=EdServerObjectReplicationCodec.CertifiedLetterType;
    /// <summary>POLICY (EVIDENCE: the official gap was 250-575 ms): the first state is never sent sooner than this after the create; the
    /// first client batch or session poll at or after it carries it.</summary>
    internal const long FirstStateGapMilliseconds=250;
    /// <summary>POLICY: no REP_ACK (letter 19, controller, primary, seq 1) this long after the first state: resend it once, byte for byte.</summary>
    internal const long AcknowledgementTimeoutMilliseconds=1000;
    /// <summary>The commander's session entitlement names (RPC14 vector order, capabilities included) as published after a committed change,
    /// with a monotonic revision (OfflineWorldAuthority.PublishEntitlements).</summary>
    internal sealed record EntitlementRevision(long Revision,IReadOnlyList<string> Names);
    /// <summary>Launch variable: "0", "off" or "false" disables the capability-key update after a purchase (CapabilityUpdate). Absent: on.</summary>
    internal const string CapabilityUpdateVariable="EDO_CONTROLLER_CAPABILITY_RESEND";
    internal static bool CapabilityUpdateFromEnvironment()=>Environment.GetEnvironmentVariable(CapabilityUpdateVariable)?.Trim().ToLowerInvariant() is not("0" or "off" or "false");
    /// <summary>The default session clock (milliseconds of <see cref="TimeProvider.System"/>, as LocalReplicationSession reads its clock).</summary>
    internal static long MonotonicMilliseconds()=>(long)TimeProvider.System.GetElapsedTime(0).TotalMilliseconds;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>The system (low 55 bits of the frame address) an RPC17 instance-definition or RPC2 island request names; null for any other call
    /// or a payload its codec refuses (the ordinary dispatch below then rejects it as before).</summary>
    /// <summary>POLICY: how many attempts of an RPC17/RPC2 for one system other than the selected one are rejected (the client retransmits
    /// them, so a transit refused because the store was busy is asked again) before it is answered without content. Below
    /// LocalReplicationSession.PoisonGroupThreshold, so the answer comes before the breaker would drop the group unanswered.</summary>
    internal const int OutsideSystemRejections=2;
    // Plain fields, not part of the forked candidate state: a rejected attempt rolls the candidate back but must still count.
    private ulong outsideSystemRequested,outsideSystemSelected;
    private int outsideSystemAttempts;
    private static ulong? RequestedSystem(LocalApplicationCommand command,EdServerCallEnvelope call)
    {
        if(command.Type is not(22 or 23)||call.PayloadBits<8)return null;
        var payload=call.CopyPayload();
        try
        {
            if(command.Type==23&&payload[0]==EdServerInstanceDefinitionMessageCodec.Method)
                return EdServerInstanceDefinitionMessageCodec.ReadRequest(payload,call.PayloadBits,command.AlignedCallValues).System&SystemMask;
            if(command.Type==22&&payload[0]==2)return EdServerIslandMessageCodec.ReadRequest(payload,call.PayloadBits,command.AlignedCallValues).Address&SystemMask;
            return null;
        }
        catch(Exception error)when(error is InvalidDataException or ArgumentException){return null;}
        finally{CryptographicOperations.ZeroMemory(payload);}
    }
    private static byte MethodOf(EdServerCallEnvelope call)
    {
        var payload=call.CopyPayload();
        try{return payload.Length>0?payload[0]:(byte)0;}
        finally{CryptographicOperations.ZeroMemory(payload);}
    }
    internal int AcceptedStarts{get;private set;}
    internal int ClockReplies{get;private set;}
    /// <summary>Committed RPC67 replies of any content ("[]" or override text; the name predates the override pack).</summary>
    internal int StellarForgeNoOverridesReplies{get;private set;}
    internal int MissionListNoOffersReplies{get;private set;}
    internal int FocusFrameUpdates{get;private set;}
    internal EdServerFocusFrameUpdate? LatestFocusFrame{get;private set;}
    internal int UnavailablePeerInfoReplies{get;private set;}
    internal int PlayerInfoReplies{get;private set;}
    internal int EmptyArenaCatalogueReplies{get;private set;}
    internal int ResourceClaimResults{get;private set;}
    internal int IslandClaimGrants{get;private set;}
    internal int OperationsResultReplies{get;private set;}
    /// <summary>Committed RPC103/RPC104 operations catalogue replies (OPERATIONS.md slice 2).</summary>
    internal int OperationsCatalogueReplies{get;private set;}
    /// <summary>Committed operation start-path replies (RPC105, RPC107..110, RPC111; OPERATIONS.md slice 4).</summary>
    internal int OperationsStartReplies{get;private set;}
    internal bool? ClientDeathFlag=>clientDeathFlag;
    internal int LiveResourceAllocations=>claims.LiveAllocations;
    internal EdServerSessionPeerState PeerState
    {
        get{return membership is {} machine?machine.GetPeerState(remote):EdServerSessionPeerState.None;}
    }
    internal bool RecognizesController(ulong reference)
    {
        return reference==controllerReference&&enableControllerCreation&&controllerCreationQueued&&!closed&&PeerState==EdServerSessionPeerState.Joined;
    }
    internal string CallReferenceKind(ulong reference)
    {
        const ulong FirstAlias=0xFFFF_FFFF_FF00UL;
        var blockBase=definition.InitialObjectIdBase;
        if(reference==controllerReference)return "controller";
        if(reference==definition.SessionId)return "management-session";
        if(reference==definition.LocalMachineRunId)return "server-machine";
        if(reference>=blockBase&&reference-blockBase<NativeObjectIdAllocator.BlockSize)return "allocated-server-block";
        return reference>=FirstAlias?"reserved-alias":"other";
    }
    internal string PeerInfoTargetKind(ulong reference)
    {
        if(reference==remote)return "authenticated-game-machine";
        return reference==definition.LocalMachineRunId?"private-control-machine":"other";
    }
    /// <summary>The transport-visible facts of this application (R3 spec 3.4.2): what a session may read without touching it.</summary>
    internal LocalApplicationView View()=>new(RoleName,controllerReference,definition.SessionId,definition.LocalMachineRunId,definition.InitialObjectIdBase,remote,
        !closed&&enableControllerCreation&&controllerCreationQueued&&PeerState==EdServerSessionPeerState.Joined,PeerState,AcceptedStarts);
    /// <summary>The view of the application <see cref="Restart"/> will create on <paramref name="freshBlock"/>; reads immutable fields only.</summary>
    internal LocalApplicationView FreshView(NativeObjectIdBlock freshBlock)=>new(RoleName,freshBlock.Base+2,freshBlock.Base+1,definition.LocalMachineRunId,freshBlock.Base,remote,
        false,EdServerSessionPeerState.None,0);
    // After a transport reset: a new application on a fresh block for the same client (contract S6).
    internal LocalReplicationApplication Restart(NativeObjectIdBlock freshBlock)
    {
        RequireOpen();
        var next=new LocalReplicationApplication(definition.LocalMachineRunId,remote,freshBlock,machineDigest,authDigest,enableControllerCreation,nativeUserId,missionsRole,rpcModule,islandId,wakeId,resolvePeer,rpcTransaction,allocateResourceId,observeDockingBay,missionHost,missionTargets,instanceDefinitions,postGenerationOverrides,serverClock,scenarioTemplates,cargoBridge,localPlayer,transit,entitlements,serverMessages,missionTarget,operationsHost,operationSite,acceptUnimplementedCalls,tickClock,utcNow);
        // The scenario instance is not carried over: the reconnected client requests its island again.
        next.storedState=storedState.WithoutHandles();next.codeChallengeIndex=codeChallengeIndex;return next;
    }
    internal LocalReplicationApplication(ulong local,ulong remote,NativeObjectIdBlock serverBlock,
        ReadOnlySpan<byte> machineDigest,ReadOnlySpan<byte> authDigest,bool enableControllerCreation=false,uint nativeUserId=0,bool missionsRole=false,
        Func<NativeRpcModuleRequest,NativeRpcModuleReply?>? rpcModule=null,ulong islandId=0,ulong wakeId=0,Func<ulong,NativePeerInformation?>? resolvePeer=null,Action<bool>? rpcTransaction=null,Func<ulong>? allocateResourceId=null,Action<ulong?,LocalDockingBayAllocation>? observeDockingBay=null,
        Func<NativeMissionCall,NativeMissionReply[]?>? missionHost=null,LocalResourceClaimAuthority.MissionTargetQuota? missionTargets=null,
        Func<ulong,IReadOnlyList<InstanceDefinitionItem>?>? instanceDefinitions=null,Func<ulong,PostGenerationOverride?>? postGenerationOverrides=null,
        Func<ulong>? serverClock=null,ScenarioReplayTemplates? scenarioTemplates=null,Func<NativeMissionCall,NativeMissionReply[]?>? cargoBridge=null,
        Func<NativeLocalPlayerInformation?>? localPlayer=null,Func<ulong,ulong?>? transit=null,Func<EntitlementRevision?>? entitlements=null,
        NativeServerAdminMessages? serverMessages=null,Func<string?>? missionTarget=null,Func<NativeMissionCall,bool,NativeMissionReply[]?>? operationsHost=null,
        Func<NativeOperationSite?>? operationSite=null,bool acceptUnimplementedCalls=false,Func<long>? tickClock=null,Func<DateTimeOffset>? utcNow=null)
    {
        this.acceptUnimplementedCalls=acceptUnimplementedCalls;this.tickClock=tickClock;this.utcNow=utcNow??(()=>DateTimeOffset.UtcNow);
        this.entitlements=entitlements;this.operationsHost=operationsHost;this.operationSite=missionsRole?null:operationSite;this.missionTarget=missionTarget;this.serverMessages=serverMessages??NativeServerAdminMessages.Shared;
        this.serverClock=serverClock??ProcessClockMilliseconds;
        this.scenarioTemplates=scenarioTemplates;
        var scenarioClock=this.serverClock;
        scenarios=new(scenarioTemplates,()=>(long)scenarioClock(),NativeGroundZoneRuns.Shared,nativeUserId,
            thargoidEncounterGroup: ThargoidEncounterTest.EffectiveFromEnvironment(),nhssGroup: NhssScenarioTest.FromEnvironment(),missionTarget: missionTarget,
            thargoidEncounterAllies: ThargoidEncounterTest.AlliesFromEnvironment(),nhssAllies: NhssScenarioTest.AlliesFromEnvironment(),
            operationSite: missionsRole?null:operationSite,thargoidScenario: ThargoidScenarioTest.FromEnvironment(),
            axZones: NativeAxZoneRuns.Shared,axMode: NativeAxZone.Mode){Anchors=NativeSettlementAnchors.Shared,
            ZoneFlow45=SpaceZoneFlow.Enabled,
            GroundPoolFile=Environment.GetEnvironmentVariable("EDO_GROUND_CZ_POOL_FILE"),
            AboardDropship=nativeUserId==0?null:()=>NativeScenarioFeeds.Shared.AboardDropship(nativeUserId)};
        RequireDefinition(local,remote,serverBlock,machineDigest,authDigest,enableControllerCreation);
        this.remote=remote;this.machineDigest=machineDigest.ToArray();this.authDigest=authDigest.ToArray();
        this.nativeUserId=nativeUserId;
        this.missionsRole=missionsRole;
        this.rpcModule=rpcModule;this.islandId=islandId;this.wakeId=wakeId;
        this.resolvePeer=resolvePeer;this.localPlayer=localPlayer;
        this.rpcTransaction=rpcTransaction;
        this.allocateResourceId=allocateResourceId;this.missionTargets=missionTargets;claims=new(clock:tickClock,allocate:allocateResourceId,missionTargets:missionTargets);
        this.observeDockingBay=observeDockingBay;this.instanceDefinitions=instanceDefinitions;this.postGenerationOverrides=postGenerationOverrides;
        this.missionHost=missionsRole?missionHost:null;
        this.cargoBridge=missionsRole?null:cargoBridge;
        this.transit=missionsRole?null:transit;
        this.enableControllerCreation=enableControllerCreation;controllerReference=serverBlock.Base+2;
        definition=DefineSession(local,serverBlock,enableControllerCreation,controllerReference);
        killRewardSession=missionsRole?null:NativeKillRewards.Shared.Open(nativeUserId);
    }
    internal Plan Prepare(IReadOnlyList<LocalApplicationCommand> commands,ulong? actualClientBase,ushort? actualMtu,
        EdServerNetworkTime? receivedTime=null,EdServerNetworkTime? sentTime=null,ulong? selectedSystemAddress=null,long? monotonicMilliseconds=null)
    {
        RequireOpenBatch();
        var now=monotonicMilliseconds??MonotonicMilliseconds();byte[]? createdState=null;string? firstStateTrigger=null;
        uint[]? createdKeys=null;long createdRevision=0;var nextAckedSequence=controllerAckedSequence;var capabilityRequests=0;
        // The draft of this batch: copies of the committed values. Nothing here is written back before Plan.Commit.
        EdServerSessionNegotiationMachine? candidate=membership?.Fork();
        List<Emission> payloads=[];
        int starts=0;bool nextClosed=false;
        bool nextControllerQueued=controllerCreationQueued,nextStateAcknowledged=controllerStateAcknowledged,nextLiveAcknowledged=controllerLiveAcknowledged;
        bool nextControllerSaluted=controllerSaluted,nextControllerSaluteLive=controllerSaluteLive;
        bool? nextTerrain=terrainCapability,nextRegistration33=profileRegistration33,nextRegistration34=profileRegistration34;
        uint nextNotifications=clientNotificationReceipts;uint? nextScalar128=clientScalar128;
        var nextDeathFlag=clientDeathFlag;
        var nextFocusFrame=LatestFocusFrame;var focusUpdates=0;
        EdServerAdminSecondaryArchive? nextArchive=secondaryArchive;bool ownsArchive=false;
        var nextClaims=claims.Fork();var dockingBays=new List<LocalDockingBayAllocation>();var killRewards=new List<KillRewardCall>();
        var nextScenarios=scenarios.Fork();
        var nextStoredState=storedState.Fork();
        var nextChallengeIndex=codeChallengeIndex;var nextScenarioInstance=scenarioInstance;var scenarioRepushed=false;
        void AddCall(LocalApplicationCommand owner,EdServerCallEnvelope response)
        {
            var bytes=ReplyLetter(response);
            payloads.Add(new(owner,bytes));
        }
        void AddScenarios(LocalApplicationCommand owner,IReadOnlyList<ScenarioLocation> scenarios)
        {foreach(var scenario in scenarios){using var push=EdServerScenarioLocationMessageCodec.CreatePush(controllerReference,scenario);AddCall(owner,push);}}
        void AddCodeChallenge(LocalApplicationCommand owner)
        {
            var challenge=EdServerCodeChallengeCodec.Next(nextChallengeIndex);nextChallengeIndex=challenge.Index;
            using var push=EdServerCodeChallengeCodec.CreateChallenge(controllerReference,challenge);AddCall(owner,push);
        }
        // Official: every RPC3 island assignment is followed, in the same frame, by RPC12 (server clock) and RPC133 (code challenge).
        void AddInstanceEntryPushes(LocalApplicationCommand owner)
        {
            using(var clock=EdServerInstanceClockCodec.CreatePush(controllerReference,serverClock()))AddCall(owner,clock);
            AddCodeChallenge(owner);
        }
        try
        {
            foreach(var command in commands)
            {
                RequireStillOpen(nextClosed);
                if(command.Start is {} start)
                {
                    AcceptStart(command,start,ref candidate,actualClientBase,actualMtu,payloads,ref starts);
                    continue;
                }
                RequireStarted(candidate);
                if(command.State is {} update)
                {
                    ReceiveState(command,update,ref nextArchive,ref ownsArchive,payloads);continue;
                }
                if(command.Call is {} call)
                {
                    EnterCall(command,call);
                    // Transit (see the field): asked before any system check below, so the RPC18 markers, the island claims, the scenario lookup and
                    // the RPC module's CurrentSystem all see the commander's new system. Live v34: RPC17 for the carrier jump's destination from T+26.
                    if(transit is not null&&RequestedSystem(command,call) is {} requested
                        &&((selectedSystemAddress??0)&SystemMask)!=requested&&transit(requested) is {} moved)
                        selectedSystemAddress=moved;
                    // Still another system than the selected one (no transit, or the transit check refused or found the store busy). The first
                    // OutsideSystemRejections attempts of one requested system are rejected, so the client's retransmission retries the transit
                    // (live v34: a busy store during the carrier jump). After that the request is answered instead of stalling the reliable window
                    // until the poison-group breaker drops it unanswered: RPC17 with an empty marker list (the client builds the instance without
                    // beacons), RPC2 with its island assignment, every resource claim denied (entity 0), and the official RPC12/RPC133 entry
                    // pushes; no docking bay, scenario or operation push. POLICY: no official cross-system capture exists.
                    // The attempts are consecutive: a request naming the selected system starts the count again.
                    if(!missionsRole&&RequestedSystem(command,call) is {} outside)
                    {
                        if(((selectedSystemAddress??0)&SystemMask)==outside)outsideSystemAttempts=0;
                        else
                        {
                            // Keyed by the requested AND the selected system: a later jump context (another selected system) gets its own retries.
                            var context=selectedSystemAddress.GetValueOrDefault()&SystemMask;
                            if(outside==outsideSystemRequested&&context==outsideSystemSelected)outsideSystemAttempts++;
                            else{outsideSystemRequested=outside;outsideSystemSelected=context;outsideSystemAttempts=1;}
                            if(outsideSystemAttempts<=OutsideSystemRejections)throw OutsideSelectedSystem();
                            var outsidePayload=call.CopyPayload();
                            try
                            {
                                if(command.Type==23)
                                {
                                    var query=EdServerInstanceDefinitionMessageCodec.ReadRequest(outsidePayload,call.PayloadBits,command.AlignedCallValues);
                                    using var response=EdServerInstanceDefinitionMessageCodec.CreateEmptyReply(controllerReference,query.Target);
                                    AddCall(command,response);
                                }
                                else
                                {
                                    if(islandId==0||wakeId==0)throw new InvalidDataException("controller-island-identity-required");
                                    var island=EdServerIslandMessageCodec.ReadRequest(outsidePayload,call.PayloadBits,command.AlignedCallValues);
                                    // Another location as well: stored state starts a new visit (see the island block below).
                                    nextStoredState.BeginVisit(new(island.Address,island.FlightMode));
                                    using var response=EdServerIslandMessageCodec.CreateAssignment(controllerReference,island.Correlation,islandId,wakeId,[],
                                        island.Claims.Select(_=>new EdServerIslandClaimGrant(0,0)).ToArray());
                                    AddCall(command,response);AddInstanceEntryPushes(command);
                                    // Every island request replaces the instance (as the island block below): none of its scenarios is re-pushed.
                                    nextScenarioInstance=null;scenarioRepushed=false;
                                }
                            }
                            finally{CryptographicOperations.ZeroMemory(outsidePayload);}
                            OfflineDiagnostics.Current?.Write("warning","protocol.rpc","rpc.outside-system.answered",
                                "A request for another system than the selected one was answered without content after its retries.",
                                new Dictionary<string,string?>{["sessionRole"]=RoleName,["rpcMethod"]=command.Type==23?"17":"2",
                                    ["requested"]=outside.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    ["selected"]=selectedSystemAddress?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    ["attempts"]=outsideSystemAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                            continue;
                        }
                    }
                    if(!missionsRole&&command.Type==23&&nextScenarios.Handle(call,command.AlignedCallValues,controllerReference,allocateResourceId) is {} scenarioReplies)
                    {foreach(var reply in scenarioReplies)using(reply)payloads.Add(new(command,LocalScenarioAuthority.Frame(reply)));continue;}
                    if(!missionsRole&&command.Type==23&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();var method=payload[0];CryptographicOperations.ZeroMemory(payload);
                        if(method is EdServerStoredStateCodec.RegisterMethod or EdServerStoredStateCodec.SetMethod or EdServerStoredStateCodec.ReleaseMethod)
                        {
                            if(!command.AlignedCallValues)throw new InvalidDataException("stored-state-alignment-unverified");
                            void EmitState(EdServerCallEnvelope response)
                            {
                                using(response)
                                {
                                    var wire=ReplyLetter(response);
                                    payloads.Add(new(command,wire));
                                }
                            }
                            if(method==EdServerStoredStateCodec.RegisterMethod)
                            {
                                var registration=EdServerStoredStateCodec.ReadRegistration(call);
                                var value=nextStoredState.Register(registration,islandId);
                                EmitState(EdServerStoredStateCodec.CreateInitial(controllerReference,registration.Handle,value));
                            }
                            else if(method==EdServerStoredStateCodec.SetMethod)
                                foreach(var valueChange in nextStoredState.Set(EdServerStoredStateCodec.ReadSet(call)))
                                    EmitState(EdServerStoredStateCodec.CreateChanged(controllerReference,valueChange.Handle,valueChange.Value));
                            else
                            {
                                var handle=EdServerStoredStateCodec.ReadRelease(call);nextStoredState.Release(handle);
                                EmitState(EdServerStoredStateCodec.CreateReleased(controllerReference,handle));
                            }
                            continue;
                        }
                        if(method is EdServerResourceClaimCodec.ClaimMethod or EdServerResourceClaimCodec.RenewMethod or EdServerResourceClaimCodec.ReleaseMethod)
                        {
                            // ServerAdmin resource claims (NPC population groups, docking bays, scenarios).
                            // The private authority grants, renews or denies through RPC62; release is one-way.
                            if(method==EdServerResourceClaimCodec.ReleaseMethod){nextClaims.Release(EdServerResourceClaimCodec.ReadRelease(call));continue;}
                            uint claimRequest;(ulong Entity,uint Value) claimResult;
                            if(method==EdServerResourceClaimCodec.ClaimMethod)
                            {
                                var claim=EdServerResourceClaimCodec.ReadClaim(call,command.AlignedCallValues);claimRequest=claim.Request;claimResult=nextClaims.Claim(claim,nextScenarios);
                                if(claimResult.Entity!=0&&LocalResourceClaimAuthority.BaseName(claim.Resource)=="DockingBays")dockingBays.Add(new(claimResult.Entity,claim.Owner,false));
                            }
                            else
                            {
                                var renewal=EdServerResourceClaimCodec.ReadRenewal(call);claimRequest=renewal.Request;claimResult=nextClaims.Renew(renewal.Entity,nextScenarios);
                                if(claimResult.Entity!=0&&nextClaims.DockingOwner(claimResult.Entity) is {} market)dockingBays.Add(new(claimResult.Entity,market,true));
                            }
                            using var response=EdServerResourceClaimCodec.CreateResult(controllerReference,claimRequest,claimResult.Entity,claimResult.Value);
                            var bytes=ReplyLetter(response);
                            payloads.Add(new(command,bytes,ResourceClaimResult:true));continue;
                        }
                    }
                    if(!missionsRole&&command.Type==23)
                    {
                        var payload=call.CopyPayload();var focusFrame=payload.Length>0&&payload[0]==EdServerFocusFrameMessageCodec.Method;
                        CryptographicOperations.ZeroMemory(payload);
                        if(focusFrame)
                        {
                            if(selectedSystemAddress is null or 0)throw new InvalidDataException("controller-focus-frame-context-required");
                            var focus=EdServerFocusFrameMessageCodec.Read(call,command.AlignedCallValues);
                            nextFocusFrame=focus;
                            focusUpdates=checked(focusUpdates+1);
                            // Inside a beacon/resource-site instance the official server answered each pose update of that island hook
                            // with the instance's RPC10 scenarios again (one burst per update; at most once per Prepare call here).
                            if(!scenarioRepushed&&nextScenarioInstance is {} instance&&focus.HookId==instance.Hook
                                &&(focus.FrameAddress&0x007F_FFFF_FFFF_FFFF)==(instance.Frame&0x007F_FFFF_FFFF_FFFF))
                            {
                                AddScenarios(command,instance.Scenarios);scenarioRepushed=true;
                                OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc10.repush","Re-pushed the instance scenarios after a pose update.",
                                    new Dictionary<string,string?>{["templates"]=string.Join(",",instance.Scenarios.Select(x=>x.Template))});
                            }
                            // A one-way PointOfFocus notification, retained only in
                            // this private session. No application ACK, registration,
                            // island assignment, save write or world-ready transition.
                            // The full body/frame reference is not the public system ID.
                            // Bind HookId to an assigned island before using this pose
                            // for future routing/matchmaking/gameplay authority.
                            continue;
                        }
                    }
                    if(cargoBridge is not null&&command.Type==23&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();
                        try
                        {
                            // RPC100 canister collection: the bridge commits the hold durably and returns RPC101 (status + inventory XML); null = not its call.
                            if(cargoBridge(new(payload[0],call.PayloadBits,payload,command.AlignedCallValues)) is {} replies)
                            {
                                foreach(var reply in replies)
                                {
                                    if(reply.PayloadBits<8||reply.Payload.Length!=(reply.PayloadBits+7)/8)throw new InvalidDataException("cargo-reply-invalid");
                                    // The reply envelope bound shared with the mission and operations replies (2^18 bits, sent as reliable fragments):
                                    // the whole-hold RPC101 XML is ~200 bytes per stack, so ~160 distinct stacks fit (the call bound, 65536 bits,
                                    // rejected every pickup from ~39 stacks on). Above it the collection is already committed durably (and cached
                                    // for the retransmit), so a rejection would roll nothing back and only stall the window: the call is accepted
                                    // without a reply. POLICY: no capture shows whether the client accepts an RPC101 that lists only the joined
                                    // stack, so no partial hold is invented.
                                    if(reply.PayloadBits>EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits)
                                    {
                                        OfflineDiagnostics.Current?.Write("error","protocol.rpc","cargo.reply.oversized",
                                            "The cargo collection reply exceeds the reply envelope bound; the collection is kept and the call is accepted without a reply.",
                                            new Dictionary<string,string?>{["sessionRole"]=RoleName,["rpcMethod"]=reply.Payload[0].ToString(),
                                                ["payloadBits"]=reply.PayloadBits.ToString(),["bound"]=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits.ToString()});
                                        CryptographicOperations.ZeroMemory(reply.Payload);continue;
                                    }
                                    using var response=new EdServerCallEnvelope(controllerReference,false,reply.PayloadBits,reply.Payload);
                                    var bytes=ReplyLetter(response);
                                    payloads.Add(new(command,bytes));
                                }
                                continue;
                            }
                        }
                        finally{CryptographicOperations.ZeroMemory(payload);}
                    }
                    if(missionHost is not null&&command.Type==23&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();
                        try
                        {
                            // The host commits durably and returns the exact replies (RPC81/82/84/86/87/90); null = not a mission call.
                            if(missionHost(new(payload[0],call.PayloadBits,payload,command.AlignedCallValues)) is {} replies)
                            {
                                foreach(var reply in replies)
                                {
                                    if(reply.PayloadBits is <8 or >EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||reply.Payload.Length!=(reply.PayloadBits+7)/8)
                                        throw new InvalidDataException("mission-reply-invalid");
                                    using var response=new EdServerCallEnvelope(controllerReference,false,reply.PayloadBits,reply.Payload);
                                    var bytes=ReplyLetter(response);
                                    payloads.Add(new(command,bytes,MissionReply:true));
                                    CryptographicOperations.ZeroMemory(reply.Payload);
                                }
                                continue;
                            }
                        }
                        finally{CryptographicOperations.ZeroMemory(payload);}
                    }
                    if(TryRecordMap(command,call,payloads))continue;
                    if(missionsRole&&command.Type==23)
                    {
                        var payload=call.CopyPayload();var missionList=payload.Length>0&&payload[0]==EdServerMissionListMessageCodec.RequestMethod;
                        CryptographicOperations.ZeroMemory(payload);
                        if(missionList)
                        {
                            if(selectedSystemAddress is null or 0)throw new InvalidDataException("controller-mission-list-context-required");
                            var query=EdServerMissionListMessageCodec.ReadRequest(call,command.AlignedCallValues);
                            // The private authority currently publishes no mission offers.
                            // Complete that transient query with its FULL empty result;
                            // never acknowledge/drop it or pretend to generate/accept missions.
                            using var response=EdServerMissionListMessageCodec.CreateNoOffersReply(controllerReference,query.Correlation);
                            var bytes=ReplyLetter(response);
                            payloads.Add(new(command,bytes,MissionListReply:true));continue;
                        }
                    }
                    if(TryArenaCatalogue(command,call,payloads))continue;
                    // Peer-info is method 13 at exactly 88 bits; other 88-bit type-23 calls (captured 23/141) are not peer lookups.
                    if(command.Type==23&&call.PayloadBits==88&&MethodOf(call)==13)
                    {
                        var peerAsk=EdServerPeerInfoMessageCodec.ReadRequest(call);
                        // EVIDENCE: the client asks for its OWN machine (live log: requested == caller, 10/10) and the official server
                        // answered with the player information (commander, ship, entitlements + mode capabilities), 6/6. This vector does
                        // not fill the capability array the docked menu's Disembark button tests (SPACE_LEGS): that array is the controller's
                        // replicated override 98, keyed from the same names (ControllerFirstState, CONFORMANCE.md). POLICY: no commander/save (or a busy store) keeps the negative reply.
                        // POLICY: player data the codec refuses (control characters, over-long text, empty SKU) degrades to the unavailable
                        // reply with a warning instead of failing the whole batch.
                        EdServerCallEnvelope? info=null;
                        if(peerAsk.MachineReference==remote&&localPlayer?.Invoke() is {} self)
                        {
                            try{info=EdServerPeerInfoMessageCodec.CreatePlayerInfoReply(controllerReference,peerAsk.RequestId,self.CommanderId,
                                self.CommanderName,self.ShipName,self.ShipFingerprint,self.Entitlements);}
                            catch(ArgumentException error)
                            {
                                OfflineDiagnostics.Current?.Write("warning","protocol.rpc","player.lookup.refused","Local player information is not encodable; the unavailable reply is sent.",
                                    new Dictionary<string,string?>{["nativeUserId"]=nativeUserId.ToString()},error);
                            }
                            if(info is not null)OfflineDiagnostics.Current?.Write("debug","protocol.rpc","player.lookup","Native self player information served.",
                                new Dictionary<string,string?>{["nativeUserId"]=nativeUserId.ToString(),["entitlements"]=self.Entitlements.Count.ToString()});
                        }
                        if(info is not null)
                        {
                            using var owned=info;
                            var infoBytes=ReplyLetter(info);
                            payloads.Add(new(command,infoBytes,PlayerInfoReply:true));continue;
                        }
                        AnswerPeerLookup(command,peerAsk,payloads);continue;
                    }
                    {
                        var notice=NoticeReceipt(command,call);
                        // Method 15 (receipt bit 1) is the client's capability-set request (controllerRefreshRequested): answered by the next poll's UREP 18.
                        if(notice==1)capabilityRequests++;
                        if(notice!=0){nextNotifications|=notice;continue;}
                    }
                    if(TryPostGeneration(command,call,selectedSystemAddress,payloads))continue;
                    if(IsNoOp(command,call))continue;
                    if(TryProfileRegistration(command,call,ref nextRegistration33,ref nextRegistration34))continue;
                    if(TryScalar(command,call,ref nextScalar128))continue;
                    if(TryTerrainFlag(command,call,ref nextTerrain))continue;
                    if(TryClock(command,call,receivedTime,sentTime,payloads))continue;
                    if(!missionsRole&&command.Type==22&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();
                        try
                        {
                            if(payload[0]==2)
                            {
                                // Bare-system requests without claims keep the existing module path. A body/station
                                // frame is also valid without a claim vector (e.g. leaving supercruise near a station),
                                // but the old Solo module intentionally supports bare system addresses only.
                                EdServerIslandRequest? island;
                                try{island=EdServerIslandMessageCodec.ReadRequest(payload,call.PayloadBits,command.AlignedCallValues);}
                                catch(InvalidDataException error)
                                {
                                    island=null;
                                    OfflineDiagnostics.Current?.Write("debug","protocol.island","island.claims.not-parsed",
                                        "RequestIsland left to the RPC module: claim grammar did not accept it.",exception:error);
                                }
                                // Stored state belongs to one location visit (LocalStoredStateAuthority, 2026-11-28 settlement crash): another
                                // location starts empty, so the next settlement never inherits object states of the previous one.
                                nextStoredState.BeginVisit(island is null?null:new(island.Address,island.FlightMode));
                                // Scenario activation (EdServerScenarioLocationMessageCodec): a normal-space request at a beacon or resource
                                // site is answered, as officially, with that marker's RPC10 scenarios after RPC18 and before RPC3. Without the
                                // push the client builds the instance with no scenario and claims no scenario resources (MaintainNavBeacon,
                                // AIFixedScenarioAmbientSpawner, ...).
                                IReadOnlyList<ScenarioLocation> scenarios=[];
                                if(island is not null&&island.FlightMode==0&&instanceDefinitions is not null&&selectedSystemAddress is {} scenarioSystem
                                    &&scenarioSystem!=0&&(island.Address&0x007F_FFFF_FFFF_FFFF)==(scenarioSystem&0x007F_FFFF_FFFF_FFFF)
                                    &&instanceDefinitions(scenarioSystem&0x007F_FFFF_FFFF_FFFFUL) is {Count:>0} markers
                                    &&Economy.SystemPoi.NearestMarker(markers,island.Address,island.X,island.Y,island.Z) is {} marker)
                                {
                                    scenarios=Economy.SystemPoi.ScenariosOf(marker);
                                    AddScenarios(command,scenarios);
                                    if(scenarios.Count!=0)
                                        OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc10.scenarios","Activated the marker scenarios for the island request.",
                                            new Dictionary<string,string?>{["frame"]=island.Address.ToString(),["templates"]=string.Join(",",scenarios.Select(x=>x.Template)),
                                                ["names"]=string.Join(",",scenarios.Select(x=>x.Properties[1].Text))});
                                    else
                                        // The arrival landed at a marker whose scenario was never captured (Economy.SystemPoi.UncapturedScenarioTemplates):
                                        // no RPC10, so the client builds the instance without it. Template id only, so a live run shows which one.
                                        OfflineDiagnostics.Current?.Write("info","protocol.rpc","rpc10.scenario.unknown","Island request at a marker with no known scenario; no RPC10 pushed.",
                                            new Dictionary<string,string?>{["template"]=marker.Template.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                                }
                                // Every island request replaces the instance; RPC4 re-pushes only the scenarios of the one it entered.
                                nextScenarioInstance=island is not null&&scenarios.Count!=0?new(island.Correlation,island.Address,scenarios):null;
                                scenarioRepushed=false;
                                if(island is not null&&(island.Claims.Count!=0||island.Address>0x007F_FFFF_FFFF_FFFF))
                                {
                                    // A docked start claims DockingBays inside RequestIsland. Grant each claim from the
                                    // same authority that later renews it (RPC59). 267DB20 reads the reply's p8/p9 by
                                    // index without a length check, so every claim gets one entry (zero entity = denied).
                                    if(selectedSystemAddress is null or 0||(island.Address&0x007F_FFFF_FFFF_FFFF)!=(selectedSystemAddress.Value&0x007F_FFFF_FFFF_FFFF))
                                        throw OutsideSelectedSystem();
                                    if(islandId==0||wakeId==0)throw new InvalidDataException("controller-island-identity-required");
                                    var grants=new EdServerIslandClaimGrant[island.Claims.Count];
                                    for(var i=0;i<grants.Length;i++)
                                    {
                                        var item=island.Claims[i];
                                        var granted=nextClaims.Claim(new(island.Correlation,0,item.Owner,item.Resource,item.Candidates.Select(value=>(uint)value).ToArray(),item.Minimum,item.Maximum,item.FlagB,item.FlagA));
                                        grants[i]=new(granted.Entity,granted.Value);
                                        if(granted.Entity!=0&&LocalResourceClaimAuthority.BaseName(item.Resource)=="DockingBays")dockingBays.Add(new(granted.Entity,item.Owner,false));
                                    }
                                    using var response=EdServerIslandMessageCodec.CreateAssignment(controllerReference,island.Correlation,islandId,wakeId,[],grants);
                                    var bytes=ReplyLetter(response);
                                    payloads.Add(new(command,bytes,IslandClaimGrant:grants.Length!=0));
                                    AddInstanceEntryPushes(command);
                                    // Operations stage script (slice 5): an island at the operation site starts the brief, the transit or the stage
                                    // scenario (RPC148, and RPC108/110 for a stage change), right after the assignment.
                                    foreach(var push in nextScenarios.OperationIsland(island,controllerReference,allocateResourceId))
                                        using(push)payloads.Add(new(command,LocalScenarioAuthority.Frame(push)));
                                    continue;
                                }
                            }
                        }
                        finally{CryptographicOperations.ZeroMemory(payload);}
                    }
                    if(command.Type==22&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();var method=payload[0];CryptographicOperations.ZeroMemory(payload);
                        // Ship destruction (EdServerDeathSequenceCodec). Rejecting either call stalls its whole reliable
                        // group: the client retransmits for ~20 s, the missions session resets and the native
                        // disconnect (reason 6) drops the commander to the main menu before the rebuy screen.
                        if(!missionsRole&&method==EdServerDeathSequenceCodec.FlagMethod)
                        {
                            // One-way Bool (true at destruction, false after commander/death); the official server never answered it.
                            nextDeathFlag=EdServerDeathSequenceCodec.ReadFlag(call,command.AlignedCallValues);
                            OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.death.flag","Destruction flag RPC129 accepted without reply.",
                                new Dictionary<string,string?>{["sessionRole"]=RoleName,["value"]=nextDeathFlag.ToString()});
                            continue;
                        }
                        if(operationsHost is not null&&method is EdServerOperationsCatalogueCodec.CatalogueRequestMethod or EdServerOperationsCatalogueCodec.SystemRequestMethod
                            or EdServerOperationsStartCodec.StartRequestMethod or EdServerOperationsStartCodec.DataRequestMethod or EdServerOperationsStartCodec.QuitRequestMethod)
                        {
                            // Operations (opt-in EDO_OPERATIONS, OPERATIONS.md slices 2-4): the host answers the catalogue from its private pack and the
                            // start path (RPC119 -> RPC105, RPC120 -> RPC108/110/107/109, RPC122 -> RPC111); null = not its call (the code below runs).
                            var operationCall=call.CopyPayload();
                            try
                            {
                                if(operationsHost(new(method,call.PayloadBits,operationCall,command.AlignedCallValues),missionsRole) is {} operationReplies)
                                {
                                    var catalogue=method is EdServerOperationsCatalogueCodec.CatalogueRequestMethod or EdServerOperationsCatalogueCodec.SystemRequestMethod;
                                    foreach(var reply in operationReplies)
                                    {
                                        if(reply.PayloadBits is <8 or >EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||reply.Payload.Length!=(reply.PayloadBits+7)/8)
                                            throw new InvalidDataException("operations-reply-invalid");
                                        using var response=new EdServerCallEnvelope(controllerReference,false,reply.PayloadBits,reply.Payload);
                                        var bytes=ReplyLetter(response);
                                        payloads.Add(new(command,bytes,OperationsCatalogueReply:catalogue,OperationsStartReply:!catalogue));
                                        CryptographicOperations.ZeroMemory(reply.Payload);
                                    }
                                    continue;
                                }
                            }
                            finally{CryptographicOperations.ZeroMemory(operationCall);}
                        }
                        if(missionsRole&&method==EdServerDeathSequenceCodec.OperationsNoticeMethod)
                        {
                            // ServerOperationsScenarioBridge notice; the official server answered it with RPC102 {U32 0}.
                            // The result is that captured constant in every case (inside an operation too: 1 of 1, full-20261101-072857).
                            var notice=EdServerDeathSequenceCodec.ReadOperationsNotice(call);
                            // Operations (slice 5): inside an operation the host counts the death once this group commits (a retransmitted or
                            // rolled-back group never counts twice); the stage script on the primary session then stops the stage scenario.
                            if(operationsHost is {} host)
                            {
                                var aligned=command.AlignedCallValues;
                                nextScenarios.AfterCommit(()=>host(new(EdServerDeathSequenceCodec.OperationsNoticeMethod,8,[EdServerDeathSequenceCodec.OperationsNoticeMethod],aligned),true));
                            }
                            OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.operations.notice","Operations notice RPC123 answered with RPC102 result 0.",
                                new Dictionary<string,string?>{["sessionRole"]=RoleName,["first"]=notice.First.ToString(),["second"]=notice.Second.ToString(),["third"]=notice.Third.ToString()});
                            using var response=EdServerDeathSequenceCodec.CreateOperationsResult(controllerReference);
                            var bytes=ReplyLetter(response);
                            payloads.Add(new(command,bytes,OperationsResultReply:true));continue;
                        }
                        if(missionsRole&&method is EdServerOperationsCatalogueCodec.CatalogueRequestMethod or EdServerOperationsCatalogueCodec.SystemRequestMethod)
                        {
                            // Operations screens (OPERATIONS.md slice 2): RPC118 -> RPC104 and RPC117 -> RPC103, the template catalogue.
                            // Unanswered, each rolled its reliable group back and the missions session reset. The reply echoes the request id.
                            var catalogueCall=call.CopyPayload();
                            try
                            {
                                using var wire=OperationsCatalogueReply(method,catalogueCall,call.PayloadBits,utcNow());
                                using var response=wire.ToEnvelope(controllerReference);
                                var bytes=ReplyLetter(response);
                                payloads.Add(new(command,bytes,OperationsCatalogueReply:true));continue;
                            }
                            finally{CryptographicOperations.ZeroMemory(catalogueCall);}
                        }
                    }
                    if(!missionsRole&&command.Type is 22 or 23&&call.PayloadBits>=8)
                    {
                        var payload=call.CopyPayload();
                        try
                        {
                            var method=payload[0];
                            if(method==EdServerControllerNotificationCodec.Method&&command.Type==23&&command.AlignedCallValues)
                            {
                                var notice=EdServerControllerNotificationCodec.Read(call);
                                // POLICY: this isolated server has no implementation of the optional native service that
                                // callback987D50 forwards to. Admit the exact notification as a receipt without inventing
                                // a reply, world mutation or success result. Other shapes/objects still reject.
                                OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.controller8.receipt","Validated two-scalar controller notification received.",
                                    new Dictionary<string,string?>{["first"]=notice.First.ToString(),["second"]=notice.Second.ToString()});
                                continue;
                            }
                            // RPC17 instance definitions for the selected system: the official reply lists the system markers (nav beacon,
                            // resource sites) as RPC18 items (EdServerInstanceDefinitionMessageCodec). A request for another system, or no
                            // marker source, falls through to the RPC module (empty list, or the rejection that rolls the group back).
                            if(method==EdServerInstanceDefinitionMessageCodec.Method&&command.Type==23&&instanceDefinitions is not null
                                &&selectedSystemAddress is {} selected&&selected!=0&&call.PayloadBits==144)
                            {
                                var query=EdServerInstanceDefinitionMessageCodec.ReadRequest(payload,call.PayloadBits,command.AlignedCallValues);
                                if((query.System&0x007F_FFFF_FFFF_FFFFUL)==(selected&0x007F_FFFF_FFFF_FFFFUL)&&instanceDefinitions(selected&0x007F_FFFF_FFFF_FFFFUL) is {} items)
                                {
                                    using var response=EdServerInstanceDefinitionMessageCodec.CreateReply(controllerReference,query.Target,items);
                                    OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc18.markers","Answered RPC17 with the system markers.",
                                        new Dictionary<string,string?>{["system"]=selected.ToString(),["items"]=items.Count.ToString(),
                                            ["kinds"]=string.Join(",",items.Select(item=>item.Kind)),["payloadBits"]=response.PayloadBits.ToString()});
                                    var bytes=ReplyLetter(response);
                                    payloads.Add(new(command,bytes));continue;
                                }
                            }
                            if(method==43&&call.PayloadBits==8+96)
                            {
                                // Official sessions answered every RPC43 {U32, U64 id} with RPC44 {same U64}
                                // (40/40 pairs across five private captures). Echo it without other state.
                                var echo=new byte[9];echo[0]=44;payload.AsSpan(5,8).CopyTo(echo.AsSpan(1));
                                using var response=new EdServerCallEnvelope(controllerReference,false,72,echo);
                                var bytes=ReplyLetter(response);
                                payloads.Add(new(command,bytes));continue;
                            }
                            // Authored receipt policy, derived from capture evidence only (semantics NOT proven):
                            // the official server never answered these calls in five captures, observed solely with
                            // RPC5: 40/264 argument bits, RPC42: 40, RPC132: 904. Each is accepted as a receipt only at
                            // exactly those observed widths (8 method bits + arguments) instead of rolling back the
                            // whole reliable group; no reply, no state. Any other width stays a rejection.
                            // Same policy, conformance replay of 13 captures: RPC98/RPC99 {U64 object id, U8} on letter 23 (361/355 calls, always
                            // 72 argument bits, drop then release of the same consecutive client-allocated ids) and RPC130 on letter 22 (41x 480,
                            // 1x 352 argument bits). No paired server reply in any capture (lift test: no reply method above base rate).
                            // RPC137 on letter 23, 1384 argument bits: 2 calls in the settlement capture of 2026-10-31, each on approach to an
                            // Odyssey settlement, no server reply (one-way in the extractor); rejected before, which would roll back the group.
                            // RPC130 names the kill's reward per issuing faction (EdServerKillRewardCodec): any exactly decodable width is accepted (one
                            // issuer 480 bits, 128 more for each further one) and is credited once this batch is committed (NativeKillRewards).
                            KillRewardCall? reward=null;
                            if(method==EdServerKillRewardCodec.Method&&command.Type==22&&EdServerKillRewardCodec.TryRead(payload,call.PayloadBits,out reward))killRewards.Add(reward!);
                            if(method==5&&call.PayloadBits is 8+40 or 8+264||method==42&&call.PayloadBits==8+40||method==132&&call.PayloadBits==8+904
                                ||method is 98 or 99&&command.Type==23&&call.PayloadBits==8+72||reward is not null||method==130&&command.Type==22&&call.PayloadBits is 8+480 or 8+352
                                ||method==137&&command.Type==23&&call.PayloadBits==8+1384)
                            {
                                OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.one-way.receipt","Observed one-way controller notification accepted without reply.",
                                    new Dictionary<string,string?>{["rpcMethod"]=method.ToString(),["payloadBits"]=call.PayloadBits.ToString()});
                                // Official: every RPC130 (42/42) was followed 0.1-0.4 s later by a standalone RPC133 challenge.
                                if(method==130)
                                {
                                    AddCodeChallenge(command);
                                    if(reward is null)OfflineDiagnostics.Current?.Write("warning","protocol.rpc","rpc.kill-reward.unreadable","A kill reward call could not be read; its bounty is not credited.",
                                        new Dictionary<string,string?>{["payloadBits"]=call.PayloadBits.ToString()});
                                }
                                // F2 early (NativeSettlementApproach): the RPC5 position is the placed base origin of the settlement being approached.
                                if(method==5&&nativeUserId!=0&&NativeSettlementApproach.Read(payload,call.PayloadBits) is {} at)
                                    NativeScenarioFeeds.Shared.SettlementApproach(nativeUserId,at.X,at.Y,at.Z);
                                continue;
                            }
                            // RPC134, the client's answer to RPC133 (EdServerCodeChallengeCodec). The official server got one per challenge
                            // (172/172) and sent nothing back. Accept every exact-width answer; a mismatch is only logged, because rejecting
                            // it would roll back the whole reliable group.
                            if(method==EdServerCodeChallengeCodec.AnswerMethod&&command.Type==22&&call.PayloadBits==EdServerCodeChallengeCodec.PayloadBits)
                            {
                                var answer=EdServerCodeChallengeCodec.ReadAnswer(payload,call.PayloadBits);
                                var entry=EdServerCodeChallengeCodec.Entry(answer.Index);
                                OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc134.answer","Code-challenge answer accepted without reply.",
                                    new Dictionary<string,string?>{["index"]=answer.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                        ["lastIssued"]=nextChallengeIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                        ["echoesTable"]=(entry is {} e&&e.Challenge.Length==answer.Length&&e.Challenge.Rva==answer.Rva).ToString(),
                                        ["crcMatches334925"]=(entry?.Crc334925==answer.Crc).ToString()});
                                continue;
                            }
                            // RPC45 (U64 owner id + compact vector<U64> keys) puts the client component 3B871C0 in a
                            // waiting state that only RPC46 {same id, (key,value) pairs} completes (3B51B30).
                            // Official captures (2026-10-26 and 2026-10-27; 5 exchanges, 25/61/1/97/37 keys): keys are
                            // system addresses; values are opaque nonzero per-key tokens, identical for a repeated key in
                            // one session and unrelated to the RPC67 body. RPC46 arrives in letter type 22 (the request's
                            // type; deliveryClass 1), never 23. The client then sends RPC66 within ~16 ms for every key it
                            // has not seen yet (25/25, 61/61, 97/97) and none for repeats (0/1, 0/37).
                            // POLICY (default): one stable nonzero per-key token per key, in letter 22, so the client
                            // takes its official path and fetches each new key through the existing RPC66 -> RPC67 reply.
                            // The former live crash replied in letter 23 (also fragmented, 97 keys); the official 12491-bit
                            // reply is fragmented the same way (2 compressed parts) and survives.
                            // FALLBACK (EDO_RPC46_VALUES=empty): same owner id, empty pair list (entries keep their default
                            // +48 = 0, mode 1 in 3B458A0; no RPC66 expected). Accepted only when the payload decodes exactly.
                            if(method==EdServerObjectIdListNotificationCodec.Method
                                &&EdServerObjectIdListNotificationCodec.TryReadKeys(payload,call.PayloadBits,command.AlignedCallValues,out var keys,out var owner))
                            {
                                var empty=Rpc46ValuePolicy==KeyedValuePolicy.Empty;
                                OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.keyed-values.reply",
                                    empty?"Answered keyed-value request with an empty value list.":"Answered keyed-value request with one stable token per key.",
                                    new Dictionary<string,string?>{["rpcMethod"]=method.ToString(),["payloadBits"]=call.PayloadBits.ToString(),
                                        ["entryCount"]=keys.Length.ToString(),["policy"]=Rpc46ValuePolicy.ToString()});
                                using var response=empty?EdServerObjectIdListNotificationCodec.CreateEmptyReply(controllerReference,owner)
                                    :EdServerObjectIdListNotificationCodec.CreateReply(controllerReference,owner,keys,KeyToken);
                                var bytes=ReplyLetter(response);
                                payloads.Add(new(command,bytes));continue;
                            }
                        }
                        finally{CryptographicOperations.ZeroMemory(payload);}
                    }
                    if(TryModule(command,call,selectedSystemAddress,payloads,out var followsIslandAssignment))
                    {
                        // A module-answered island request (bare system, shared world): RPC12 and RPC133 follow its RPC3, as officially.
                        if(followsIslandAssignment)AddInstanceEntryPushes(command);
                        continue;
                    }
                    // No local implementation. Rejecting rolls the whole candidate group back (including any preceding Salute/REP_ACK
                    // changes) and never ACKs it, so the client retransmits the same group forever and every later reliable group waits
                    // behind it: the 2026-11-10 RPC145 stall (receive-window-required every second, client quit after ~2 min). The replay
                    // and conformance harnesses keep the rejection (it names the missing method); the live host accepts the call without
                    // a reply, so the reliable window keeps moving, and logs a warning with the payload head for offline decoding.
                    LogUnimplemented(command,call,acceptUnimplementedCalls);
                    if(acceptUnimplementedCalls)continue;
                    throw UnimplementedCall();
                }
                if(command.Salute is {} salute)
                {
                    ReceiveSalute(candidate,salute,nextControllerQueued,ref nextControllerSaluted,ref nextControllerSaluteLive);
                    continue;
                }
                if(command.StateAck is {} ack)
                {
                    // The primary states we sent: the first (seq 1) and the capability updates (CapabilityUpdate) up to controllerSequence.
                    RequireAcknowledgement(candidate,ack,nextControllerQueued);
                    nextStateAcknowledged=true;nextLiveAcknowledged|=ack.Live;nextAckedSequence=Math.Max(nextAckedSequence,ack.Sequence);continue;
                }
                var result=Negotiate(candidate,command,ref nextClosed,payloads);
                if(CreateController(command,result,nextControllerQueued,payloads))
                {
                    // Not in this batch: the client constructs the object a tick later and would drop the REP (ControllerFirstStateLetter).
                    createdState=ControllerFirstState(out createdKeys,out createdRevision);nextControllerQueued=true;
                    LogControllerQueued();
                }
            }
            // The first client batch at least FirstStateGapMilliseconds after the create's commit carries the deferred first state, then OBJLive,
            // owned by its last letter. An earlier batch (e.g. the client's immediate 15/32) or a rolled-back one leaves it pending.
            if(controllerFirstState is {} pending&&controllerStateSentAt is null&&!nextClosed&&commands.Count>0&&now-controllerCreatedAt>=FirstStateGapMilliseconds
                &&candidate?.GetPeerState(remote)==EdServerSessionPeerState.Joined)
            {var owner=commands[^1];payloads.Add(new(owner,pending.ToArray()));payloads.Add(new(owner,ControllerLive()));firstStateTrigger="inbound:"+owner.Type;}
            return new(this,version,candidate,starts,nextClosed,nextControllerQueued,nextStateAcknowledged,nextLiveAcknowledged,nextControllerSaluted,nextControllerSaluteLive,nextTerrain,nextRegistration33,nextRegistration34,nextNotifications,nextScalar128,nextDeathFlag,nextFocusFrame,checked(FocusFrameUpdates+focusUpdates),nextArchive,ownsArchive,payloads,nextClaims,nextStoredState,dockingBays,nextChallengeIndex,nextScenarioInstance)
                {Scenarios=nextScenarios,CreatedFirstState=createdState,CreatedKeys=createdKeys,CreatedRevision=createdRevision,AckedSequence=nextAckedSequence,
                    FirstStateTrigger=firstStateTrigger,CapabilityRequests=capabilityRequests,Now=now,SelectedSystem=selectedSystemAddress,KillRewards=killRewards};
        }
        catch
        {
            rpcTransaction?.Invoke(false);if(ownsArchive)nextArchive?.Dispose();foreach(var emission in payloads)CryptographicOperations.ZeroMemory(emission.Payload);
            if(createdState is not null)CryptographicOperations.ZeroMemory(createdState);throw;
        }
    }
    /// <summary>
    /// Timer path (LocalReplicationSession.ClaimDueRetransmissions, every poll): the deferred first state + OBJLive once
    /// <see cref="FirstStateGapMilliseconds"/> have passed since the create without a client batch to carry them, and the one resend of
    /// the identical state when no REP_ACK came within <see cref="AcknowledgementTimeoutMilliseconds"/>. The caller owns (and zeroes) the letters.
    /// </summary>
    internal IReadOnlyList<byte[]> TakeDueControllerLetters(long now)
    {
        if(closed||controllerFirstState is not {} state||PeerState!=EdServerSessionPeerState.Joined)return [];
        if(controllerStateSentAt is not {} sent)
        {
            if(now-controllerCreatedAt<FirstStateGapMilliseconds)return [];
            controllerStateSentAt=now;LogFirstStateSent("timer",now);return [state.ToArray(),ControllerLive()];
        }
        if(controllerStateAcknowledged)return [..CapabilityUpdate(now),..ServerMessages()];
        if(controllerStateResent||now-sent<AcknowledgementTimeoutMilliseconds)return [];
        controllerStateResent=true;
        OfflineDiagnostics.Current?.Write("warning","protocol.replication","controller.capabilities.resent","No REP_ACK for the controller first state; resent once.",
            new Dictionary<string,string?>{["sessionRole"]=RoleName,["letter"]=ControllerFirstStateLetter.ToString(),["sinceSentMs"]=(now-sent).ToString()});
        return [state.ToArray()];
    }
    /// <summary>
    /// RPC0 text messages published for this commander (<see cref="NativeServerAdminMessages"/>), on the missions-role controller only and
    /// only after its first state's REP_ACK (the client's ServerAdmin object exists and is live). Each is one letter 22 call to the
    /// controller, as the official server sent <c>&lt;engineerUpdate&gt;</c> (see <see cref="EdServerAdminTextMessageCodec"/>).
    /// </summary>
    private IReadOnlyList<byte[]> ServerMessages()
    {
        if(!missionsRole||nativeUserId==0)return [];
        var texts=serverMessages.Take(nativeUserId);
        if(texts.Count==0)return [];
        var letters=new List<byte[]>(texts.Count);
        foreach(var text in texts)
        {
            using var push=EdServerAdminTextMessageCodec.CreatePush(controllerReference,text);
            var bytes=new byte[(16+EdServerCallEnvelopeCodec.GetBodyBitLength(push,false)+7)/8];var bit=0;
            EdServerControlMessageCodec.WriteLetterType(bytes,ref bit,NativeReplyLetters.For(EdServerAdminTextMessageCodec.Method),16);
            EdServerCallEnvelopeCodec.WriteBody(bytes,ref bit,push,false);
            letters.Add(bytes);
            var root=text.Length>0&&text[0]=='<'?System.Text.RegularExpressions.Regex.Match(text,@"<([A-Za-z][A-Za-z0-9]*)>").Groups[1].Value:"json";
            OfflineDiagnostics.Current?.Write("info","protocol.replication","serveradmin.message.sent","ServerAdmin RPC0 text message sent.",
                new Dictionary<string,string?>{["sessionRole"]=RoleName,["root"]=root,["textBytes"]=System.Text.Encoding.UTF8.GetByteCount(text).ToString()});
        }
        return letters;
    }
    /// <summary>
    /// Override 98 after a purchase: the first state's capability keys were read at the create, so a commander who buys a cosmetic in this
    /// session would keep the old key set until the next session (the RPC14 reply and GET user already read the store at request time).
    /// When the published entitlement revision changes and its keys differ from the last state built, the controller gets one more primary
    /// state: UREP letter 18, sequence = next, base = the highest REP_ACK'd sequence, override 98 only (the body of
    /// <see cref="ControllerFirstState"/> with the new keys). Only after the first state's REP_ACK; one update in flight, resent once byte for
    /// byte without its REP_ACK after <see cref="AcknowledgementTimeoutMilliseconds"/> and released one more timeout later (logged), so a
    /// client that never acks a UREP 18 still gets the next change (seq + 1 on the highest acked base; every update carries the whole vector);
    /// none past sequence 1023 (a reconnect's fresh controller carries the set). EVIDENCE: the official server re-sent override 98 in 9 of
    /// ~375 later controller deltas (letter 18, base != 0, override 98 only), and every official controller REP (base 0 or delta, 381+6) held
    /// only fixed runs and index 98 in this layout (disembark-capability-writer-334925.md E2, E2b). INFERENCE: the client applies a later
    /// state's override 98 like the first (apply 65E590 runs vfunc +0x88 instead of +0x28 after state 3) and acks it with REP_ACK 19 as it
    /// acks the first; whether those official re-sends carried a changed set is UNKNOWN. Forced (current keys, even unchanged; the store's
    /// vector at revision 0 when nothing was published): the first update after the first state's REP_ACK, and the answer to the client's
    /// capability-set request (controller method 15, see controllerRefreshRequested: every official re-send followed one). Behind
    /// <see cref="CapabilityUpdateVariable"/> (on by default; the caller passes no revision source when off).
    /// </summary>
    private IReadOnlyList<byte[]> CapabilityUpdate(long now)
    {
        if(entitlements is null)return [];
        if(controllerUpdate is {} pending)
        {
            if(!controllerUpdateResent)
            {
                if(now-controllerUpdateSentAt<AcknowledgementTimeoutMilliseconds)return [];
                controllerUpdateResent=true;
                OfflineDiagnostics.Current?.Write("warning","protocol.replication","controller.capabilities.update.resent","No REP_ACK for the capability update; resent once.",
                    new Dictionary<string,string?>{["sessionRole"]=RoleName,["sequence"]=controllerSequence.ToString(),["sinceSentMs"]=(now-controllerUpdateSentAt).ToString()});
                return [pending.ToArray()];
            }
            if(now-controllerUpdateSentAt<2*AcknowledgementTimeoutMilliseconds)return [];
            CryptographicOperations.ZeroMemory(pending);controllerUpdate=null;
            OfflineDiagnostics.Current?.Write("warning","protocol.replication","controller.capabilities.update.unacknowledged","No REP_ACK for the capability update after its resend; the next change is sent on the last acked base.",
                new Dictionary<string,string?>{["sessionRole"]=RoleName,["sequence"]=controllerSequence.ToString(),["base"]=controllerAckedSequence.ToString()});
        }
        var trigger=!controllerKeysReinforced?"first-state-ack":controllerRefreshRequested?"client-request":"revision";
        var reinforce=trigger!="revision";
        // Nothing published yet (no purchase or unlock this session): a forced update re-sends the keys the first state carried (same names,
        // no store read on the poll path, where the store may be held by commander/login right before LoadGame); only without them the
        // store's current vector at revision 0. Live v38/906aea: without this the post-ack reinforcement and the method-15 answer never fired
        // before a purchase.
        var published=entitlements();uint[] keys;
        if(published is null&&reinforce&&nativeUserId!=0&&controllerKeys is {} carried)
        {
            controllerKeysReinforced=true;controllerRefreshRequested=false;keys=carried;
        }
        else
        {
            if(published is null&&reinforce&&localPlayer?.Invoke() is {} self)published=new(0,self.Entitlements);
            if(published is null||!reinforce&&published.Revision==controllerKeysRevision)return [];
            controllerKeysRevision=published.Revision;controllerKeysReinforced=true;controllerRefreshRequested=false;
            if(nativeUserId==0||published.Names.Count>EdServerObjectReplicationCodec.MaximumVectorEntries||published.Names.Any(name=>name is null))return [];
            keys=NativeCapabilitySet.Keys(unchecked((int)nativeUserId),published.Names);
        }
        if(!reinforce&&controllerKeys is not null&&keys.AsSpan().SequenceEqual(controllerKeys))return [];
        if(controllerSequence>=1023)
        {
            OfflineDiagnostics.Current?.Write("warning","protocol.replication","controller.capabilities.update.exhausted","The controller sequence is exhausted; the new keys wait for the next controller.",
                new Dictionary<string,string?>{["sessionRole"]=RoleName});
            return [];
        }
        var sequence=(ushort)(controllerSequence+1);var state=new EdServerDefaultObjectState(controllerReference,ControllerConstructionVersion,sequence,ControllerOptionalProperties);
        var bytes=new byte[(16+EdServerObjectReplicationCodec.GetU32VectorBodyBitLength(state,NativeCapabilitySet.ControllerIndexBits,NativeCapabilitySet.ControllerPropertyIndex,keys.Length)+7)/8];var bit=0;
        EdServerControlMessageCodec.WriteLetterType(bytes,ref bit,EdServerObjectReplicationCodec.LetterType,16);
        EdServerObjectReplicationCodec.WriteU32VectorBody(bytes,ref bit,state,NativeCapabilitySet.ControllerIndexBits,NativeCapabilitySet.ControllerPropertyIndex,keys,controllerAckedSequence);
        controllerSequence=sequence;controllerKeys=keys;controllerUpdate=bytes;controllerUpdateSentAt=now;controllerUpdateResent=false;ControllerCapabilityUpdates++;
        OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.updated","Controller capability keys re-sent after an entitlement change (UREP delta, override 98 only).",
            new Dictionary<string,string?>{["sessionRole"]=RoleName,["keys"]=keys.Length.ToString(),["sequence"]=sequence.ToString(),["base"]=controllerAckedSequence.ToString(),
                ["revision"]=(published?.Revision??0).ToString(),["spaceLegs"]=NativeCapabilitySet.Analyze(keys,unchecked((int)nativeUserId)).SpaceLegs.ToString(),["trigger"]=trigger});
        return [bytes.ToArray()];
    }
    private void LogFirstStateSent(string trigger,long now)=>OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.sent",
        "Controller first state sent (CertREP), followed by OBJLive.",new Dictionary<string,string?>{["sessionRole"]=RoleName,
            ["letter"]=ControllerFirstStateLetter.ToString(),["live"]=EdServerObjectReplicationCodec.LiveLetterType.ToString(),["trigger"]=trigger,["sinceCreateMs"]=(now-controllerCreatedAt).ToString()});
    /// <summary>OBJLive 31 for the controller: the bare ref48 (EVIDENCE: the official one followed the first CertREP in the same tick).</summary>
    private byte[] ControllerLive()
    {
        var bytes=new byte[(16+EdServerObjectReplicationCodec.LiveBodyBits+7)/8];var bit=0;
        EdServerControlMessageCodec.WriteLetterType(bytes,ref bit,EdServerObjectReplicationCodec.LiveLetterType,16);
        EdServerObjectReplicationCodec.WriteLiveBody(bytes,ref bit,controllerReference);return bytes;
    }
    /// <summary>
    /// The controller's first primary-archive state (seq 1, base 0): the registered defaults plus override
    /// <see cref="NativeCapabilitySet.ControllerPropertyIndex"/> = one <see cref="NativeCapabilitySet.Key"/> per name of the RPC14 self reply
    /// (the same <see cref="NativeLocalPlayerInformation.Entitlements"/>: unlock SKUs + the nine capabilities, SPACE_LEGS included), keyed with
    /// the account id U = <see cref="nativeUserId"/> (what our user document serves as &lt;user&gt;&lt;id&gt; and our login as fid "F"+id).
    /// Built with the create from the store, so a Restart's fresh controller gets it again; kept byte for byte for the deferred send and
    /// its one resend. No commander/save, no identity or an unencodable set keeps the plain default body (logged), equally deferred.
    /// This is the only base-0 primary state we send for the controller (deltas inherit it).
    /// </summary>
    private byte[] ControllerFirstState(out uint[]? keys,out long revision)
    {
        EdServerDefaultObjectState state=new(controllerReference,ControllerConstructionVersion,Sequence:1,OptionalPropertyCount:ControllerOptionalProperties);
        // The revision is read before the store: a change published after it triggers a CapabilityUpdate, which skips an unchanged key set.
        revision=entitlements?.Invoke()?.Revision??0;
        keys=ControllerCapabilityKeys();
        var bits=keys is null?EdServerObjectReplicationCodec.GetDefaultBodyBitLength(state)
            :EdServerObjectReplicationCodec.GetU32VectorBodyBitLength(state,NativeCapabilitySet.ControllerIndexBits,NativeCapabilitySet.ControllerPropertyIndex,keys.Length);
        var bytes=new byte[(16+bits+7)/8];var bit=0;
        EdServerControlMessageCodec.WriteLetterType(bytes,ref bit,ControllerFirstStateLetter,16);
        if(keys is null)EdServerObjectReplicationCodec.WriteDefaultBody(bytes,ref bit,state);
        else EdServerObjectReplicationCodec.WriteU32VectorBody(bytes,ref bit,state,NativeCapabilitySet.ControllerIndexBits,NativeCapabilitySet.ControllerPropertyIndex,keys);
        return bytes;
    }
    private uint[]? ControllerCapabilityKeys()
    {
        string? reason=null;IReadOnlyList<string>? names=null;
        if(nativeUserId==0)reason="no-identity";
        else if(localPlayer?.Invoke() is not {} self)reason="no-player";
        else if(self.Entitlements.Count>EdServerObjectReplicationCodec.MaximumVectorEntries||self.Entitlements.Any(name=>name is null))reason="unencodable";
        else names=self.Entitlements;
        if(names is null)
        {
            OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.absent","Controller first state carries no capability keys (default body).",
                new Dictionary<string,string?>{["sessionRole"]=RoleName,["reason"]=reason});
            return null;
        }
        var keys=NativeCapabilitySet.Keys(unchecked((int)nativeUserId),names);
        OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities","Controller first state carries the capability keys.",
            new Dictionary<string,string?>{["sessionRole"]=RoleName,["keys"]=keys.Length.ToString(),["letter"]=ControllerFirstStateLetter.ToString(),
                ["spaceLegs"]=names.Contains("SPACE_LEGS").ToString()});
        return keys;
    }
    /// <summary>RPC46 answer policy for RPC45 keys.</summary>
    internal enum KeyedValuePolicy{Versioned,Empty}
    internal const string Rpc46ValuesVariable="EDO_RPC46_VALUES";
    internal static KeyedValuePolicy ParseKeyedValuePolicy(string? text)
        =>string.Equals(text?.Trim(),"empty",StringComparison.OrdinalIgnoreCase)?KeyedValuePolicy.Empty:KeyedValuePolicy.Versioned;
    internal static readonly KeyedValuePolicy Rpc46ValuePolicy=ParseKeyedValuePolicy(Environment.GetEnvironmentVariable(Rpc46ValuesVariable));
    /// <summary>Live-host policy for controller calls without an implementation: accepted without reply (default) or, with
    /// EDO_UNIMPLEMENTED_CALLS=reject, rejected as the harnesses do (a debugging aid: it stalls the client's reliable window). The same switch turns
    /// the session's poison-group breaker (LocalReplicationSession skipPoisonGroups) on (default) or off (reject).</summary>
    internal const string UnimplementedCallsVariable="EDO_UNIMPLEMENTED_CALLS";
    internal static bool ParseUnimplementedCalls(string? text)=>!string.Equals(text?.Trim(),"reject",StringComparison.OrdinalIgnoreCase);
    internal static readonly bool UnimplementedCallsAccepted=ParseUnimplementedCalls(Environment.GetEnvironmentVariable(UnimplementedCallsVariable));
    /// <summary>Per-key token = the system key pair (address XOR 1), the same pair rule as starsystem/key and hyperspace.
    /// The client checks token != systemAddress and ((token &gt;&gt; 51) &amp; 0x1FF0) == ((token ^ systemAddress) &amp; 0x1FF0)
    /// before using it (3CDCE30/3989E80) and writes through null when the check fails (X-138); all 87 official captured
    /// values satisfy it. Arbitrary hashes (the earlier FNV token) violated it for 99 of 100 keys.</summary>
    /// Key 1 would map to 0, the client's "no server value" state (mode 1, X-141); it gets 3, which also passes the rule.
    internal static ulong KeyToken(ulong key)=>key==1?3UL:NativeSystemKeys.For(key);
    /// <summary>The client's acceptance rule for an RPC46 token (see <see cref="KeyToken"/>).</summary>
    internal static bool ClientAcceptsToken(ulong key,ulong token)=>token!=key&&((token>>51)&0x1FF0UL)==((token^key)&0x1FF0UL);
    /// <summary>Bounded payload hex for a rejected controller call, so the next unimplemented method can be decoded from the log.</summary>
    internal const int MaximumRejectedPayloadLogBytes=512;
    private void LogUnimplemented(LocalApplicationCommand command,EdServerCallEnvelope call,bool accepted)
    {
        if(OfflineDiagnostics.Current is not {} diagnostics)return;
        var payload=call.CopyPayload();
        try
        {
            var shown=Math.Min(payload.Length,MaximumRejectedPayloadLogBytes);
            diagnostics.Write(accepted?"warning":"debug","protocol.rpc","rpc.unimplemented",accepted
                ?"Controller call has no local implementation; accepted without reply so the reliable window keeps moving."
                :"Controller call has no local implementation; its reliable batch is rejected.",
                new Dictionary<string,string?>{["sessionRole"]=RoleName,["letterType"]=command.Type.ToString(),
                    ["rpcMethod"]=payload.Length>0?payload[0].ToString():"missing",["payloadBits"]=call.PayloadBits.ToString(),["flag"]=call.Flag.ToString(),
                    ["aligned"]=command.AlignedCallValues.ToString(),["payloadHex"]=FormatHex(payload.AsSpan(0,shown)),["payloadTruncated"]=(shown<payload.Length).ToString()});
        }
        finally{CryptographicOperations.ZeroMemory(payload);}
    }
    /// <summary>Space-separated bytes: the diagnostic log redacts unbroken hex runs of 32+ characters as possible keys.</summary>
    internal static string FormatHex(ReadOnlySpan<byte> bytes)
    {
        var text=new System.Text.StringBuilder(bytes.Length*3);
        foreach(var value in bytes){if(text.Length>0)text.Append(' ');text.Append(value.ToString("X2",System.Globalization.CultureInfo.InvariantCulture));}
        return text.ToString();
    }
    private bool Authenticate(EdServerStartServerAdmin message)
    {
        // Both tokens are hashed and both hashes compared, whatever the first comparison says; nothing of them outlives this call.
        byte[]? machineToken=null,authToken=null;
        Span<byte> machineHash=stackalloc byte[SHA256.HashSizeInBytes],authHash=stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            machineToken=message.CopyMachineTokenBytes();authToken=message.CopyAuthTokenBytes();
            SHA256.HashData(machineToken,machineHash);SHA256.HashData(authToken,authHash);
            var machineKnown=CryptographicOperations.FixedTimeEquals(machineHash,machineDigest);
            var authKnown=CryptographicOperations.FixedTimeEquals(authHash,authDigest);
            return machineKnown&authKnown;
        }
        finally
        {
            if(machineToken is not null)CryptographicOperations.ZeroMemory(machineToken);
            if(authToken is not null)CryptographicOperations.ZeroMemory(authToken);
            CryptographicOperations.ZeroMemory(machineHash);CryptographicOperations.ZeroMemory(authHash);
        }
    }
    /// <summary>Bytes of an unimplemented call logged at debug level so future methods can be decoded offline.</summary>
    internal const int UnimplementedPayloadLogBytes=512;
    /// <summary>8-byte groups separated by spaces: the diagnostic sanitizer redacts unbroken hex runs of 32+ digits.</summary>
    internal static string FormatPayloadHex(ReadOnlySpan<byte> payload,int bytes)
    {
        bytes=Math.Min(bytes,payload.Length);var text=new System.Text.StringBuilder(bytes*2+bytes/8);
        for(var i=0;i<bytes;i+=8){if(i>0)text.Append(' ');text.Append(Convert.ToHexString(payload.Slice(i,Math.Min(8,bytes-i))));}
        return text.ToString();
    }
    private static byte[] Encode(EdServerSessionOutbound outbound)
    {
        if(outbound is not(EdServerSessionRequestOutbound or EdServerSessionMembersOutbound or EdServerSessionJoinedOutbound))
            throw new NotSupportedException("unsupported-application-reply");
        var row=new byte[SessionLetterRow];
        try
        {
            var at=0;
            EdServerControlMessageCodec.WriteLetterType(row,ref at,(byte)outbound.Letter,16);
            if(outbound is EdServerSessionRequestOutbound request)EdServerSessionMessageCodec.WriteRequestBody(row,ref at,request.Message);
            else if(outbound is EdServerSessionMembersOutbound members)EdServerSessionMessageCodec.WriteMembersBody(row,ref at,members.Message,SessionListBound);
            else if(outbound is EdServerSessionJoinedOutbound joined)EdServerSessionMessageCodec.WriteJoinedBody(row,ref at,joined.Message,SessionListBound);
            return row.AsSpan(0,(at+7)/8).ToArray();
        }
        finally{CryptographicOperations.ZeroMemory(row);}
    }
    /// <summary>OPERATIONS.md slice 2, EdServerOperationsCatalogueCodec. EVIDENCE: version 334737 and range 15.0 in 6 of 6 replies; valid-until
    /// about one hour after the reply (2 of 2 decoded); RPC103 echoes the RPC117 system. POLICY: no template and no candidate system, so no
    /// captured catalogue content is served and the screens list nothing (the start path is not served either, slice 3+).</summary>
    internal const uint OperationsTemplateVersion=334737,OperationsRange=0x41700000;
    private static EdServerMissionWire OperationsCatalogueReply(byte method,byte[] payload,int payloadBits,DateTimeOffset now)
    {
        var validUntil=(ulong)now.ToUnixTimeSeconds()+3600;
        if(method==EdServerOperationsCatalogueCodec.CatalogueRequestMethod)
        {
            var (request,_)=EdServerOperationsCatalogueCodec.ReadCatalogueRequest(payload,payloadBits);
            return EdServerOperationsCatalogueCodec.WriteReply(EdServerOperationsCatalogueCodec.CatalogueReplyMethod,request,
                new(OperationsTemplateVersion,validUntil,0,OperationsRange,[],[]));
        }
        var query=EdServerOperationsCatalogueCodec.ReadSystemRequest(payload,payloadBits);
        OfflineDiagnostics.Current?.Write("debug","protocol.rpc","rpc.operations.catalogue","Operations system catalogue RPC117 answered with an empty RPC103.",
            new Dictionary<string,string?>{["request"]=query.Request.ToString(System.Globalization.CultureInfo.InvariantCulture)});
        return EdServerOperationsCatalogueCodec.WriteReply(EdServerOperationsCatalogueCodec.SystemReplyMethod,query.Request,
            new(OperationsTemplateVersion,validUntil,query.System,OperationsRange,[],[]));
    }
    // ---- The sections of the import, one member each. Every member is specified in docs/contracts/sessions/LocalReplicationApplication.md,
    // "The stubbed members". ----
    private static void RequireDefinition(ulong local,ulong remote,NativeObjectIdBlock serverBlock,ReadOnlySpan<byte> machineDigest,ReadOnlySpan<byte> authDigest,bool enableControllerCreation)
    {
        const ulong Widest=0xFFFF_FFFF_FFFFUL;
        var machines=local is not 0 and <=Widest&&remote is not 0 and <=Widest&&remote!=local;
        var block=serverBlock.Base is not 0 and <NativeObjectIdAllocator.ReservedStart&&serverBlock.Base%NativeObjectIdAllocator.BlockSize==0;
        var digests=machineDigest.Length==SHA256.HashSizeInBytes&&authDigest.Length==SHA256.HashSizeInBytes;
        if(!machines||!block||!digests)throw new ArgumentException("Invalid private management session definition.");
        if(enableControllerCreation&&serverBlock.Base<NativeObjectIdAllocator.FirstReplicatedObjectBase)
            throw new ArgumentException("Controller objects require the native replicated reference domain.");
    }
    private static EdServerLocalSessionDefinition DefineSession(ulong local,NativeObjectIdBlock serverBlock,bool enableControllerCreation,ulong controllerReference)
    {
        // The server's one management session: its number follows the block base, the server is its only member so far.
        ulong[] firstObjects=enableControllerCreation?[controllerReference]:[];
        return new(serverBlock.Base+1,local,serverBlock.Base,Array.AsReadOnly(new[]{local}),Array.AsReadOnly(firstObjects),Array.AsReadOnly(Array.Empty<ulong>()));
    }
    private void RequireOpen()
    {
        if(closed)throw new InvalidOperationException("Private application is closed.");
    }
    private void RequireOpenBatch()
    {
        if(closed)throw new InvalidDataException("application-closed");
    }
    private static void RequireStillOpen(bool nextClosed)
    {
        if(nextClosed)throw new InvalidDataException("application-closed");
    }
    private void AcceptStart(LocalApplicationCommand command,EdServerStartServerAdmin start,ref EdServerSessionNegotiationMachine? candidate,ulong? actualClientBase,ushort? actualMtu,List<Emission> payloads,ref int starts)
    {
        if(candidate is not null)throw new InvalidDataException("application-already-started");
        if(actualClientBase is not {} clientBlock)throw new InvalidDataException("application-transport-not-ready");
        // A start may come before the MTU was agreed; an agreed one must be a possible datagram size.
        if(actualMtu is {} mtu&&(mtu<SmallestMtu||mtu>LargestMtu))throw new InvalidDataException("application-mtu-invalid");
        if(start.Missions!=missionsRole||start.NeutralAlternateAuthenticationBytesLength!=0)throw new NotSupportedException("unsupported-application-role");
        if(!Authenticate(start))throw new InvalidDataException("application-credentials-rejected");
        // Nothing of the draft changes before the machine and the answer both exist.
        var machine=new EdServerSessionNegotiationMachine(definition,[new EdServerSessionPeerDefinition(remote,clientBlock)],maximumPeers:1,maximumObjectReferences:SessionListBound);
        var ready=new byte[(16+EdServerAdminMessageCodec.ReadyBodyBits+7)/8];var at=0;
        EdServerControlMessageCodec.WriteLetterType(ready,ref at,(byte)EdServerAdminLetter.ServerAdminReady,16);
        EdServerAdminMessageCodec.WriteReadyBody(ready,ref at,new(definition.SessionId,missionsRole));
        payloads.Add(new(command,ready));
        candidate=machine;starts=checked(starts+1);
    }
    private static void RequireStarted([System.Diagnostics.CodeAnalysis.NotNull]EdServerSessionNegotiationMachine? candidate)
    {
        if(candidate is null)throw new InvalidDataException("application-not-started");
    }
    private void ReceiveState(LocalApplicationCommand command,EdServerObjectUpdate update,ref EdServerAdminSecondaryArchive? nextArchive,ref bool ownsArchive,List<Emission> payloads)
    {
        if(!RecognizesController(update.ObjectReference)||update.ConstructionVersion!=ControllerConstructionVersion)throw new InvalidDataException("controller-state-mismatch");
        if(!update.SecondaryArchive)throw new NotSupportedException("controller-state-unimplemented");
        if(!ownsArchive)
        {
            // The first state of the batch: from here on the batch works on its own archive, which the caller disposes or commits.
            EdServerAdminSecondaryArchive own;
            if(nextArchive is {} committedArchive)own=committedArchive.Fork();
            else
            {
                // What the game holds before any state came: the float 100 in front, zeros behind it, and the texts 0, 1, 2 and 5 empty.
                Span<byte> defaults=stackalloc byte[EdServerAdminSecondaryArchive.FixedBits/8];
                defaults.Clear();
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(defaults,100f);
                own=new(controllerReference,ControllerConstructionVersion,defaults,KnownEmptyTexts);
            }
            nextArchive=own;ownsArchive=true;
        }
        nextArchive!.Apply(update);
        var receipt=new byte[StateReceiptBytes];var at=0;
        EdServerControlMessageCodec.WriteLetterType(receipt,ref at,EdServerObjectReplicationCodec.AcknowledgementLetterType,16);
        EdServerObjectReplicationCodec.WriteAcknowledgementBody(receipt,ref at,new(controllerReference,SecondaryArchive:true,Live:true,update.Sequence));
        payloads.Add(new(command,receipt,Reliable:false));
    }
    private void EnterCall(LocalApplicationCommand command,EdServerCallEnvelope call)
    {
        if(OfflineDiagnostics.Current is {} log)
        {
            var seen=call.CopyPayload();
            try
            {
                log.Write("debug","protocol.rpc","rpc.received","Native RPC entered local dispatch.",new Dictionary<string,string?>
                {
                    ["sessionRole"]=RoleName,["letterType"]=Number(command.Type),["rpcMethod"]=seen.Length>0?Number(seen[0]):"missing",
                    ["payloadBits"]=Number(call.PayloadBits),["flag"]=call.Flag.ToString(),["referenceKind"]=CallReferenceKind(call.ObjectReference),
                });
            }
            finally{CryptographicOperations.ZeroMemory(seen);}
        }
        // Only what is committed counts: the controller exists for calls once its creation went out with a committed join.
        if(!RecognizesController(call.ObjectReference))throw new InvalidDataException("controller-call-mismatch");
    }
    private bool TryRecordMap(LocalApplicationCommand command,EdServerCallEnvelope call,List<Emission> payloads)
    {
        if(!missionsRole||!IsCall(command,call,23,40,EdServerPersistentRecordMapMessageCodec.RequestMethod))return false;
        var requestId=EdServerPersistentRecordMapMessageCodec.ReadRequest(call);
        using var answer=EdServerPersistentRecordMapMessageCodec.CreateEmptyReply(controllerReference,requestId);
        payloads.Add(new(command,ReplyLetter(answer)));
        return true;
    }
    private bool TryArenaCatalogue(LocalApplicationCommand command,EdServerCallEnvelope call,List<Emission> payloads)
    {
        if(!IsCall(command,call,22,8,ArenaCatalogueMethod))return false;
        EdServerArenaCatalogueMessageCodec.ReadRequest(call);
        using var answer=EdServerArenaCatalogueMessageCodec.CreateEmptyReply(controllerReference);
        payloads.Add(new(command,ReplyLetter(answer),ArenaCatalogueReply:true));
        return true;
    }
    private void AnswerPeerLookup(LocalApplicationCommand command,(uint RequestId,ulong MachineReference) query,List<Emission> payloads)
    {
        var peer=resolvePeer?.Invoke(query.MachineReference);
        OfflineDiagnostics.Current?.Write("debug","protocol.rpc","peer.lookup","Native machine directory lookup completed.",new Dictionary<string,string?>
        {
            ["nativeUserId"]=Number(nativeUserId),["requestedMachine"]=Number(query.MachineReference),["callerMachine"]=Number(remote),
            ["available"]=(peer is not null).ToString(),
        });
        if(peer is null)
        {
            using var nobody=EdServerPeerInfoMessageCodec.CreateUnavailableReply(controllerReference,query.RequestId);
            payloads.Add(new(command,ReplyLetter(nobody),UnavailablePeerReply:true));
            return;
        }
        using var somebody=EdServerPeerInfoMessageCodec.CreateAvailableReply(controllerReference,query.RequestId,peer.Identity,peer.ConnectionDetails,peer.EncryptionKey,peer.NativeUserId);
        payloads.Add(new(command,ReplyLetter(somebody)));
    }
    private static uint NoticeReceipt(LocalApplicationCommand command,EdServerCallEnvelope call)
    {
        // Four notices nobody answers; each has its own bit in the receipts.
        if(command.Type==23&&call.PayloadBits==8)return MethodOf(call) switch{15=>1u,16=>2u,36=>8u,_=>0u};
        if(command.Type==22&&call.PayloadBits==72)return MethodOf(call)==35?4u:0u;
        return 0;
    }
    private bool TryPostGeneration(LocalApplicationCommand command,EdServerCallEnvelope call,ulong? selectedSystemAddress,List<Emission> payloads)
    {
        if(!IsCall(command,call,22,72,EdServerStellarForgeMessageCodec.RequestMethod))return false;
        var key=EdServerStellarForgeMessageCodec.ReadRequest(call);
        if(selectedSystemAddress is not {} selected||selected==0)throw new InvalidDataException("controller-postgen-selected-system-required");
        var chosen=postGenerationOverrides?.Invoke(key);
        OfflineDiagnostics.Current?.Write("debug","protocol.stellarforge",chosen is null?"postgen.no-overrides":"postgen.overrides",
            chosen is null?"No post-generation override for this key; answered the empty list.":"Answered the key's post-generation override text.",
            new Dictionary<string,string?>
            {
                ["matchesSelectedSystem"]=(key==selected).ToString(),["source"]=chosen?.Source??"none",["textBytes"]=Number(chosen?.Text.Length??2),
            });
        // The key goes back as it came, whichever system it names.
        using var answer=chosen is null?EdServerStellarForgeMessageCodec.CreateEmptyCatalogueReply(controllerReference,key)
            :EdServerStellarForgeMessageCodec.CreateCatalogueReply(controllerReference,key,chosen.Text);
        payloads.Add(new(command,ReplyLetter(answer),StellarForgeReply:true));
        return true;
    }
    private static bool IsNoOp(LocalApplicationCommand command,EdServerCallEnvelope call)
    {
        return IsCall(command,call,23,8,47);
    }
    private bool TryProfileRegistration(LocalApplicationCommand command,EdServerCallEnvelope call,ref bool? nextRegistration33,ref bool? nextRegistration34)
    {
        if(command.Type!=22||call.PayloadBits!=80)return false;
        var seen=call.CopyPayload();
        try
        {
            var method=seen[0];var value=seen[1];
            if(method is not(33 or 34)||value>1)return false;
            if(nativeUserId==0)throw new InvalidDataException("controller-profile-context-required");
            if(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(seen.AsSpan(2,8))!=nativeUserId)throw new InvalidDataException("controller-profile-identity-mismatch");
            if(method==33)nextRegistration33=value==1;
            else nextRegistration34=value==1;
            return true;
        }
        finally{CryptographicOperations.ZeroMemory(seen);}
    }
    private static bool TryScalar(LocalApplicationCommand command,EdServerCallEnvelope call,ref uint? nextScalar128)
    {
        if(command.Type!=22||call.PayloadBits!=40||call.Flag)return false;
        var seen=call.CopyPayload();
        try
        {
            if(seen[0]!=128)return false;
            nextScalar128=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(seen.AsSpan(1,4));
            return true;
        }
        finally{CryptographicOperations.ZeroMemory(seen);}
    }
    private static bool TryTerrainFlag(LocalApplicationCommand command,EdServerCallEnvelope call,ref bool? nextTerrain)
    {
        if(command.Type!=23||call.PayloadBits!=16)return false;
        var seen=call.CopyPayload();
        try
        {
            if(seen[0]!=94||seen[1]>1)return false;
            nextTerrain=seen[1]==1;
            return true;
        }
        finally{CryptographicOperations.ZeroMemory(seen);}
    }
    private bool TryClock(LocalApplicationCommand command,EdServerCallEnvelope call,EdServerNetworkTime? receivedTime,EdServerNetworkTime? sentTime,List<Emission> payloads)
    {
        if(command.Type!=20||call.PayloadBits!=104)return false;
        var asked=EdServerClockMessageCodec.ReadRequest(call);
        if(receivedTime is not {} received||sentTime is not {} sent)throw new InvalidDataException("controller-clock-context-required");
        OfflineDiagnostics.Current?.Write("debug","protocol.clock","clock.reply","UTC FILETIME clock sample; monotonic timestamps are reserved for retransmission timers.",
            new Dictionary<string,string?>
            {
                ["sessionRole"]=RoleName,["echoSeconds"]=Number(asked.Seconds),["echoNanoseconds"]=Number(asked.Nanoseconds),
                ["receiveSeconds"]=Number(received.Seconds),["receiveNanoseconds"]=Number(received.Nanoseconds),
                ["sendSeconds"]=Number(sent.Seconds),["sendNanoseconds"]=Number(sent.Nanoseconds),["clockEpoch"]="1601-01-01T00:00:00Z",
            });
        using var answer=EdServerClockMessageCodec.CreateReply(controllerReference,asked,received,sent);
        // A clock sample is worth nothing late: it is never repeated.
        payloads.Add(new(command,ReplyLetter(answer),Reliable:false));
        return true;
    }
    private bool TryModule(LocalApplicationCommand command,EdServerCallEnvelope call,ulong? selectedSystemAddress,List<Emission> payloads,out bool followsIslandAssignment)
    {
        followsIslandAssignment=false;
        if(rpcModule is not {} module)return false;
        if(call.PayloadBits<8)throw new InvalidDataException("rpc-module-method-required");
        var handed=call.CopyPayload();
        try
        {
            var islandRequest=!missionsRole&&command.Type==22&&handed[0]==2;
            var reply=module(new(ModuleProtocol,RoleName,command.Type,call.Flag,command.AlignedCallValues,call.PayloadBits,handed,selectedSystemAddress??0,remote,islandId,wakeId));
            if(reply is null)return false;
            if(reply.Protocol!=ModuleProtocol||!reply.Handled||reply.Emissions is not {} letters||letters.Length>MaximumModuleEmissions)
                throw new InvalidDataException("rpc-module-emissions-required");
            foreach(var letter in letters)
            {
                if(letter is null||letter.LetterType is <20 or >23||letter.Payload is not {} content
                    ||letter.PayloadBits is <8 or >EdServerCallEnvelopeCodec.MaximumPayloadBits||content.Length!=(letter.PayloadBits+7)/8)
                    throw new InvalidDataException("rpc-module-emission-invalid");
                if(!NativeReplyLetters.Matches(content[0],letter.LetterType))throw new InvalidDataException("rpc-module-emission-letter-differs-from-official");
                using var answer=new EdServerCallEnvelope(controllerReference,letter.Flag,letter.PayloadBits,content);
                payloads.Add(new(command,ReplyLetter(answer,letter.LetterType),letter.Reliable));
                // The module assigned an island (call 3) to an island request: the caller sends the entry pushes behind it.
                if(islandRequest&&content[0]==3)followsIslandAssignment=true;
            }
            return true;
        }
        finally{CryptographicOperations.ZeroMemory(handed);}
    }
    private static NotSupportedException UnimplementedCall()
    {
        return new NotSupportedException("controller-call-unimplemented");
    }
    // A call for a system other than the one the commander is in (the text is what tests and logs know it by).
    private static InvalidDataException OutsideSelectedSystem()=>new("The request is outside the selected local system.");
    private void ReceiveSalute(EdServerSessionNegotiationMachine candidate,EdServerObjectSalute salute,bool nextControllerQueued,ref bool nextControllerSaluted,ref bool nextControllerSaluteLive)
    {
        var reference=salute.ObjectReference;
        var forController=enableControllerCreation&&nextControllerQueued&&reference==controllerReference;
        var known=forController||reference==definition.SessionId||reference==definition.LocalMachineRunId;
        if(!known||candidate.GetPeerState(remote)!=EdServerSessionPeerState.Joined)throw new InvalidDataException("controller-salute-mismatch");
        if(reference!=controllerReference)return;
        nextControllerSaluted=true;nextControllerSaluteLive|=salute.Live;
    }
    private void RequireAcknowledgement(EdServerSessionNegotiationMachine candidate,EdServerObjectStateAcknowledgement ack,bool nextControllerQueued)
    {
        // Only a state this server sent to the controller's primary archive can be acknowledged: sequence 1 up to the last one built.
        var sent=ack.Sequence>=1&&ack.Sequence<=controllerSequence;
        var forController=enableControllerCreation&&nextControllerQueued&&ack.ObjectReference==controllerReference&&!ack.SecondaryArchive;
        if(!forController||!sent||candidate.GetPeerState(remote)!=EdServerSessionPeerState.Joined)throw new InvalidDataException("controller-ack-mismatch");
    }
    private EdServerSessionNegotiationResult? Negotiate(EdServerSessionNegotiationMachine candidate,LocalApplicationCommand command,ref bool nextClosed,List<Emission> payloads)
    {
        EdServerSessionNegotiationResult result;
        if(command.Request is {} request)result=candidate.ReceiveRequest(remote,request);
        else if(command.Members is {} members)result=candidate.ReceiveMembers(remote,members);
        else if(command.Joined is {} joined)result=candidate.ReceiveJoined(remote,joined);
        else
        {
            // The client leaves: taken in any state of the exchange, never answered. A letter with nothing in it does nothing.
            if(command.Left is {} left)
            {
                if(left.SessionId!=definition.SessionId)throw new InvalidDataException("application-session-mismatch");
                nextClosed=true;
            }
            return null;
        }
        foreach(var outbound in result.Outbound)payloads.Add(new(command,Encode(outbound)));
        return result;
    }
    private bool CreateController(LocalApplicationCommand command,EdServerSessionNegotiationResult? result,bool nextControllerQueued,List<Emission> payloads)
    {
        if(!enableControllerCreation||nextControllerQueued)return false;
        if(result is not {State:EdServerSessionPeerState.Joined,StateChanged:true})return false;
        // The client has just joined: its controller is made in its own root, depends on the session and answers to the client.
        var creation=new EdServerLeafObjectCreate(controllerReference,EdServerObjectCreateCodec.ClientRootReference,GoLiveWhenReady:true,
            new EdServerObjectFactory(1,"ServerAdmin"),ControllerConstructionVersion,[definition.SessionId],remote);
        var letter=new byte[(16+EdServerObjectCreateCodec.GetLeafBodyBitLength(creation)+7)/8];var at=0;
        EdServerControlMessageCodec.WriteLetterType(letter,ref at,EdServerObjectCreateCodec.LetterType,16);
        EdServerObjectCreateCodec.WriteLeafBody(letter,ref at,creation);
        payloads.Add(new(command,letter));
        return true;
    }
    private void LogControllerQueued()
    {
        OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.create.queued",
            "Native controller create queued after membership joined; its first state is deferred.",new Dictionary<string,string?>
            {
                ["sessionRole"]=RoleName,["constructionVersion"]=Number(ControllerConstructionVersion),["registeredMethods"]=Number(ControllerRegisteredMethods),
            });
    }
    private static byte[] ReplyLetter(EdServerCallEnvelope response)
    {
        return ReplyLetter(response,NativeReplyLetters.For(response));
    }
    private static byte[] ReplyLetter(EdServerCallEnvelope response,byte letter)
    {
        // One answer on the wire: the letter type in sixteen bits, then the call written bit to bit, in an array of exactly that size.
        var bits=16+EdServerCallEnvelopeCodec.GetBodyBitLength(response,alignedValues:false);
        var letterBytes=new byte[(bits+7)>>3];var at=0;
        EdServerControlMessageCodec.WriteLetterType(letterBytes,ref at,letter,letterTypeBits:16);
        EdServerCallEnvelopeCodec.WriteBody(letterBytes,ref at,response,alignedValues:false);
        return letterBytes;
    }
    // ---- Numbers and small helpers of the members above. ----
    /// <summary>Bound of the member and object lists of the session letters, on the way in and on the way out.</summary>
    private const int SessionListBound=64;
    /// <summary>The work row a session letter is written into before it is cut to its length.</summary>
    private const int SessionLetterRow=512;
    /// <summary>The datagram sizes a client may have agreed on before it starts.</summary>
    private const int SmallestMtu=576,LargestMtu=65507;
    /// <summary>The acknowledgement of a state: sixteen bits of type and the sixty of its body.</summary>
    private const int StateReceiptBytes=10;
    /// <summary>Texts 0, 1, 2 and 5 of the secondary archive are empty until the client says otherwise.</summary>
    private const byte KnownEmptyTexts=1<<0|1<<1|1<<2|1<<5;
    private const byte ArenaCatalogueMethod=70;
    /// <summary>The one version of the module interface, and how many letters one answer of the module may hold.</summary>
    private const int ModuleProtocol=1,MaximumModuleEmissions=8;
    /// <summary>True for a call on that letter with exactly that many payload bits (at least eight) whose first byte is that method.</summary>
    private static bool IsCall(LocalApplicationCommand command,EdServerCallEnvelope call,byte letter,int bits,byte method)
        =>command.Type==letter&&call.PayloadBits==bits&&MethodOf(call)==method;
    /// <summary>A number of a diagnostic line: decimal digits, the same in every culture.</summary>
    private static string Number(long value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal sealed record Emission(LocalApplicationCommand Owner,byte[] Payload,bool Reliable=true,bool StellarForgeReply=false,bool UnavailablePeerReply=false,bool PlayerInfoReply=false,bool ArenaCatalogueReply=false,bool MissionListReply=false,bool ResourceClaimResult=false,bool IslandClaimGrant=false,bool OperationsResultReply=false,bool MissionReply=false,bool OperationsCatalogueReply=false,bool OperationsStartReply=false);
    internal sealed class Plan(LocalReplicationApplication owner,long expected,EdServerSessionNegotiationMachine? candidate,int starts,bool nextClosed,bool nextControllerQueued,bool nextStateAcknowledged,bool nextLiveAcknowledged,bool nextControllerSaluted,bool nextControllerSaluteLive,bool? nextTerrain,bool? nextRegistration33,bool? nextRegistration34,uint nextNotifications,uint? nextScalar128,bool? nextDeathFlag,EdServerFocusFrameUpdate? nextFocusFrame,int focusUpdates,EdServerAdminSecondaryArchive? nextArchive,bool ownsArchive,List<Emission> emissions,LocalResourceClaimAuthority nextClaims,LocalStoredStateAuthority nextStoredState,List<LocalDockingBayAllocation> dockingBays,uint nextChallengeIndex,ScenarioInstance? nextScenarioInstance):IDisposable
    {
        private bool committed;
        internal LocalScenarioAuthority? Scenarios{get;init;}
        // The controller first state built with this batch's create (ownership passes to the owner on Commit), the trigger when this batch
        // carries the deferred state, and the session-clock time of the batch.
        internal byte[]? CreatedFirstState{get;init;}
        internal uint[]? CreatedKeys{get;init;}
        internal long CreatedRevision{get;init;}
        internal ushort AckedSequence{get;init;}
        internal string? FirstStateTrigger{get;init;}
        /// <summary>Controller method-15 capability requests in this batch (controllerRefreshRequested).</summary>
        internal int CapabilityRequests{get;init;}
        internal long Now{get;init;}
        /// <summary>The selected system this batch ended in: the one captured with the packet, or the one a transit in the batch moved to.</summary>
        internal ulong? SelectedSystem{get;init;}
        /// <summary>The kill rewards (RPC130) this batch reported; only a committed batch hands them on, so a repeated batch pays once.</summary>
        internal IReadOnlyList<KillRewardCall> KillRewards{get;init;}=[];
        internal IReadOnlyList<Emission> Emissions=>emissions;
        internal void Commit()
        {
            RequireFresh();
            CommitTransaction();
            var acknowledged=!owner.controllerStateAcknowledged&&nextStateAcknowledged;
            ApplyMembership();
            if(CreatedFirstState is {} created){owner.controllerFirstState=created;owner.controllerCreatedAt=Now;owner.controllerKeys=CreatedKeys;owner.controllerKeysRevision=CreatedRevision;}
            if(AckedSequence>owner.controllerAckedSequence)
            {
                owner.controllerAckedSequence=AckedSequence;
                if(owner.controllerUpdate is {} update&&AckedSequence>=owner.controllerSequence)
                {
                    CryptographicOperations.ZeroMemory(update);owner.controllerUpdate=null;
                    OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.update.acked","Client REP_ACK for the capability update.",
                        new Dictionary<string,string?>{["sessionRole"]=owner.RoleName,["sequence"]=AckedSequence.ToString(),["sinceSentMs"]=(Now-owner.controllerUpdateSentAt).ToString()});
                }
            }
            if(FirstStateTrigger is {} trigger){owner.controllerStateSentAt=Now;owner.LogFirstStateSent(trigger,Now);}
            if(CapabilityRequests>0)
            {
                owner.controllerRefreshRequested=true;owner.ControllerCapabilityRefreshRequests+=CapabilityRequests;
                OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.requested","Client controller method 15 (capability-set request); the next poll re-sends override 98.",
                    new Dictionary<string,string?>{["sessionRole"]=owner.RoleName,["requests"]=CapabilityRequests.ToString(),["firstStateAcked"]=owner.controllerStateAcknowledged.ToString()});
            }
            if(acknowledged)OfflineDiagnostics.Current?.Write("info","protocol.replication","controller.capabilities.acked","Client REP_ACK for the controller first state.",
                new Dictionary<string,string?>{["sessionRole"]=owner.RoleName,["sinceSentMs"]=owner.controllerStateSentAt is {} sent?(Now-sent).ToString():null,
                    ["resent"]=owner.controllerStateResent.ToString()});
            ApplyReceipts();
            owner.clientScalar128=nextScalar128;owner.clientDeathFlag=nextDeathFlag;
            owner.LatestFocusFrame=nextFocusFrame;owner.FocusFrameUpdates=focusUpdates;
            AdoptArchive();
            CountReplies();
            owner.MissionListNoOffersReplies+=emissions.Count(value=>value.MissionListReply);
            owner.PlayerInfoReplies+=emissions.Count(value=>value.PlayerInfoReply);
            // One line per committed resource decision: family, context, outcome, candidate, quota; "other" adds the bounded spawner prefix. Never owner, entity or full name.
            foreach(var decision in nextClaims.TakeDecisions())
            {
                var fields=new Dictionary<string,string?>{["sessionRole"]=owner.RoleName,["family"]=decision.Family,["context"]=decision.Context.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["granted"]=decision.Granted?"true":"false",["candidate"]=decision.Candidate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["held"]=decision.Held.ToString(System.Globalization.CultureInfo.InvariantCulture),["maximum"]=decision.Maximum.ToString(System.Globalization.CultureInfo.InvariantCulture),["reason"]=decision.Reason};
                if(decision.Resource is {} resource)fields["resource"]=resource;
                OfflineDiagnostics.Current?.Write("info","resource.claim","resource.claim."+decision.Kind,"Resource claim decision committed.",fields);
            }
            owner.claims=nextClaims;owner.ResourceClaimResults+=emissions.Count(value=>value.ResourceClaimResult);owner.IslandClaimGrants+=emissions.Count(value=>value.IslandClaimGrant);
            owner.OperationsResultReplies+=emissions.Count(value=>value.OperationsResultReply);
            owner.OperationsCatalogueReplies+=emissions.Count(value=>value.OperationsCatalogueReply);
            owner.OperationsStartReplies+=emissions.Count(value=>value.OperationsStartReply);
            owner.MissionReplies+=emissions.Count(value=>value.MissionReply);
            owner.storedState=nextStoredState;
            owner.codeChallengeIndex=nextChallengeIndex;owner.scenarioInstance=nextScenarioInstance;
            if(Scenarios is not null){Scenarios.Commit(owner.RoleName);owner.scenarios=Scenarios;}
            // The client left the application session: its ground-zone runs end now, RPC139 or not (GROUND-CONFLICT-ZONES.md).
            if(nextClosed)owner.scenarios.Close();
            // Only committed allocations become docking authority; a rolled-back batch reports nothing.
            foreach(var bay in dockingBays)owner.observeDockingBay?.Invoke(SelectedSystem,bay);
            foreach(var reward in KillRewards)NativeKillRewards.Shared.Publish(owner.nativeUserId,reward);
            LogQueuedReplies();
            committed=true;
        }
        private void RequireFresh()
        {
            if(owner.closed||owner.version!=expected)throw new InvalidOperationException("Private session candidate became stale.");
        }
        private void CommitTransaction()
        {
            owner.rpcTransaction?.Invoke(true);
        }
        private void ApplyMembership()
        {
            owner.membership=candidate;
            owner.AcceptedStarts+=starts;
            owner.closed=nextClosed;
            owner.version++;
            owner.controllerCreationQueued=nextControllerQueued;
            owner.controllerStateAcknowledged=nextStateAcknowledged;owner.controllerLiveAcknowledged=nextLiveAcknowledged;
            owner.controllerSaluted=nextControllerSaluted;owner.controllerSaluteLive=nextControllerSaluteLive;
        }
        private void ApplyReceipts()
        {
            owner.terrainCapability=nextTerrain;
            owner.profileRegistration33=nextRegistration33;owner.profileRegistration34=nextRegistration34;
            owner.clientNotificationReceipts=nextNotifications;
        }
        private void AdoptArchive()
        {
            if(!ownsArchive)return;
            owner.secondaryArchive?.Dispose();
            owner.secondaryArchive=nextArchive;
        }
        private void CountReplies()
        {
            int clock=0,postGeneration=0,nobody=0,arena=0;
            foreach(Emission emission in emissions)
            {
                if(!emission.Reliable&&emission.Owner.Type==20)clock++;
                if(emission.StellarForgeReply)postGeneration++;
                if(emission.UnavailablePeerReply)nobody++;
                if(emission.ArenaCatalogueReply)arena++;
            }
            owner.ClockReplies+=clock;owner.StellarForgeNoOverridesReplies+=postGeneration;
            owner.UnavailablePeerInfoReplies+=nobody;owner.EmptyArenaCatalogueReplies+=arena;
        }
        private void LogQueuedReplies()
        {
            if(OfflineDiagnostics.Current is not {} log)return;
            foreach(Emission emission in emissions)
            {
                try
                {
                    var at=0;
                    var letter=EdServerControlMessageCodec.ReadLetterType(emission.Payload,ref at,16);
                    if(letter is <20 or >23)continue;
                    using var reply=EdServerCallEnvelopeCodec.ReadBody(emission.Payload,ref at,alignedValues:false);
                    var seen=reply.CopyPayload();
                    try
                    {
                        log.Write("debug","protocol.rpc","rpc.reply.queued","Committed native RPC response queued.",new Dictionary<string,string?>
                        {
                            ["sessionRole"]=owner.RoleName,["letterType"]=Number(letter),["rpcMethod"]=seen.Length>0?Number(seen[0]):"missing",
                            ["payloadBits"]=Number(reply.PayloadBits),["flag"]=reply.Flag.ToString(),["reliable"]=emission.Reliable.ToString(),
                        });
                    }
                    finally{CryptographicOperations.ZeroMemory(seen);}
                }
                catch(Exception error)
                {
                    // The letter is committed already; a line that cannot be written about it must not undo that.
                    try{log.Write("warning","protocol.rpc","diagnostic.decode.failed","Could not describe an already committed reply.",exception:error);}
                    catch(Exception){}
                }
            }
        }
        public void Dispose(){if(!committed)owner.rpcTransaction?.Invoke(false);if(ownsArchive&&!committed)nextArchive?.Dispose();
            if(!committed&&CreatedFirstState is {} created)CryptographicOperations.ZeroMemory(created);foreach(Emission emission in emissions)CryptographicOperations.ZeroMemory(emission.Payload);}
    }
    internal object Snapshot()=>new{started=membership is not null,acceptedStarts=AcceptedStarts,peerState=PeerState.ToString(),closed,
        controllerCreationEnabled=enableControllerCreation,controllerCreationQueued,controllerInitialStateQueued=controllerStateSentAt.HasValue,controllerInitialStateResent=controllerStateResent,
        controllerSequence,controllerAckedSequence,controllerCapabilityUpdates=ControllerCapabilityUpdates,controllerUpdatePending=controllerUpdate is not null,
        controllerStateAcknowledged,controllerLiveAcknowledged,controllerSaluted,controllerSaluteLive,terrainCapability,profileRegistration33,profileRegistration34,clockReplies=ClockReplies,
        stellarForgeNoOverridesReplies=StellarForgeNoOverridesReplies,
        missionListNoOffersReplies=MissionListNoOffersReplies,
        focusFrameUpdates=FocusFrameUpdates,hasFocusFrame=LatestFocusFrame.HasValue,
        unavailablePeerInfoReplies=UnavailablePeerInfoReplies,playerInfoReplies=PlayerInfoReplies,emptyArenaCatalogueReplies=EmptyArenaCatalogueReplies,resourceClaimResults=ResourceClaimResults,islandClaimGrants=IslandClaimGrants,liveResourceAllocations=claims.LiveAllocations,clientNotificationReceipts,clientScalar128,clientDeathFlag,operationsResultReplies=OperationsResultReplies,operationsCatalogueReplies=OperationsCatalogueReplies,operationsStartReplies=OperationsStartReplies,
        storedStateHandles=storedState.HandleCount,storedStateKeys=storedState.KeyCount,
        codeChallengeIndex,activeInstanceScenarios=scenarioInstance?.Scenarios.Count??0,
        notificationPolicy="typed session retention only; no optional server subsystem or world transition",
        secondaryArchiveStates=secondaryArchive?.StateCount??0,secondaryArchiveSequence=secondaryArchive?.LatestSequence??0,worldReady=false};
    public void Dispose(){killRewardSession?.Dispose();scenarios.Close();closed=true;membership=null;if(controllerFirstState is not null)CryptographicOperations.ZeroMemory(controllerFirstState);if(controllerUpdate is not null)CryptographicOperations.ZeroMemory(controllerUpdate);LatestFocusFrame=null;secondaryArchive?.Dispose();secondaryArchive=null;CryptographicOperations.ZeroMemory(machineDigest);CryptographicOperations.ZeroMemory(authDigest);}
}
