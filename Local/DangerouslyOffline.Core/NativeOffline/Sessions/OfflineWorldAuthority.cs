using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.NativeFormat.Replication;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>One datagram for the game: the port of the role that sends it (a routing label, not a socket) and the datagram.</summary>
public sealed record OfflineLocalPacket(ushort SourcePort, byte[] Payload);

/// <summary>One client's primary and missions connection. Contract: docs/contracts/sessions/OfflineWorldAuthority.md.</summary>
public sealed class OfflineWorldAuthority : IDisposable, INativeWorldAuthority
{
    private sealed class Role(bool missions, ushort port, ulong runId, byte[] key)
    {
        internal readonly bool Missions = missions;
        internal readonly ushort Port = port;
        internal readonly ulong RunId = runId;
        internal readonly byte[] Key = key;
        internal LocalReplicationSession? Session;
        internal ushort ClientPort;
        internal readonly object Transport=new();
        /// <summary>The session's state summary at the end of the role's last Receive or Poll (session workers only; transport lock held).</summary>
        internal string? SeenState;
    }
    private readonly object gate = new();
    private readonly ulong clientRunId;
    private readonly uint userId;
    private readonly ushort networkProtocol;
    private readonly NativeObjectIdAllocator allocator;
    private readonly Func<ulong,NativePeerInformation?>? resolvePeer;
    private readonly Action<bool>? rpcTransaction;
    private readonly string launch;
    /// <summary>Replay seams (OfflineWorldSeams); null in every host: random ids and keys, system clocks.</summary>
    private readonly OfflineWorldSeams? seams;
    /// <summary>R3 (docs/R3-SESSION-WORKER-SPEC.md): null = the synchronous path, everything under <see cref="gate"/> as ever. Set: each role's
    /// application work runs on its own worker; the gate then covers only this object's own state and is never held while a session receives,
    /// polls or works. Each role's transport is serialized by <see cref="Role.Transport"/> (taken before the gate, never after it).</summary>
    private readonly LocalSessionWorkerSettings? sessionWorker;
    private readonly Role[] roles;
    private readonly ulong islandId,wakeId;
    private Func<NativeRpcModuleRequest,NativeRpcModuleReply?>? rpcModule;
    private Func<NativeMissionCall,NativeMissionReply[]?>? missionHost;
    private Func<NativeMissionCall,NativeMissionReply[]?>? cargoBridge;
    private Func<NativeMissionCall,bool,NativeMissionReply[]?>? operationsHost;
    private Func<NativeOperationSite?>? operationSite;
    private Func<NativeLocalPlayerInformation?>? localPlayer;
    /// <summary>The latest published session entitlement names (PublishEntitlements); read by every controller's capability update.</summary>
    private LocalReplicationApplication.EntitlementRevision? entitlements;
    /// <summary>EDO_CONTROLLER_CAPABILITY_RESEND (default on): sessions re-send override 98 after a published change.</summary>
    private readonly bool capabilityUpdates=LocalReplicationApplication.CapabilityUpdateFromEnvironment();
    private LocalResourceClaimAuthority.MissionTargetQuota? missionTargets;
    private Func<string?>? missionInterceptorTarget;
    private Func<ulong,IReadOnlyList<InstanceDefinitionItem>?>? instanceDefinitions;
    private Func<ulong,PostGenerationOverride?>? postGenerationOverrides;
    private ScenarioReplayTemplates? scenarioTemplates;
    private Func<ulong,ulong?>? transit;
    private byte[]? machineDigest, authDigest;
    private ulong? selectedSystem;
    /// <summary>Launch-wide docking authority from committed DockingBays allocations, kept across transport resets.</summary>
    internal LocalDockingAuthority Docking { get; }
    private ulong? nativeClientBase;
    private bool disposed;
    public Action<string>? Diagnostic { get; set; }
    public bool CanRoute(ushort port)
    {
        foreach(var role in roles)if(role.Port==port)return true;
        return false;
    }
    public OfflineWorldAuthority(ulong clientRunId, uint nativeUserId,NativeObjectIdAllocator? sharedAllocator=null,Func<ulong,NativePeerInformation?>? resolvePeer=null,Action<bool>? rpcTransaction=null,ushort protocol=33837,OfflineWorldSeams? seams=null,LocalSessionWorkerSettings? sessionWorker=null)
    {
        RequireIdentity(clientRunId,nativeUserId);
        if(protocol is not(33835 or 33836 or 33837 or 33839))throw new ArgumentOutOfRangeException(nameof(protocol));
        networkProtocol=protocol;
        this.clientRunId=clientRunId;
        userId=nativeUserId;
        allocator=sharedAllocator??OwnAllocator();
        this.resolvePeer=resolvePeer;
        this.rpcTransaction=rpcTransaction;
        sessionWorker=sessionWorker is {Enabled:true}?sessionWorker:null;this.sessionWorker=sessionWorker;
        this.seams=seams;launch=seams?.LaunchId??Guid.NewGuid().ToString("N");Docking=new(seams?.TickClock);
        var primary = Seam(seams?.PrimaryRunId,clientRunId);
        roles = [new(false, 46001, primary, SeamKey(seams?.PrimaryKey)), new(true, 46002, Seam(seams?.MissionsRunId,clientRunId, primary), SeamKey(seams?.MissionsKey))];
        islandId=Seam(seams?.IslandId,clientRunId,roles[0].RunId,roles[1].RunId);
        wakeId=Seam(seams?.WakeId,clientRunId,roles[0].RunId,roles[1].RunId,islandId);
        RegisterRoleSecrets();
    }
    private static void RequireIdentity(ulong clientRunId,uint nativeUserId)
    {
        if(clientRunId is 0 or >EdServerDatagramHeader.MaximumRunId||nativeUserId==0)throw new ArgumentException("Invalid local runtime identity.");
    }
    private static NativeObjectIdAllocator OwnAllocator()
    {
        return new(NativeObjectIdAllocator.FirstReplicatedObjectBase);
    }
    private void RegisterRoleSecrets()
    {
        // A key appears as hexadecimal text in the directory and may appear as Base64 elsewhere: neither form may reach the log.
        if(OfflineDiagnostics.Current is not {} log)return;
        foreach(var role in roles)
        {
            log.RegisterSecret(Convert.ToHexStringLower(role.Key));
            log.RegisterSecret(Convert.ToBase64String(role.Key));
        }
    }
    /// <summary>Waits until no role's worker runs or queues application work (their results may still wait for the next exchange).</summary>
    internal bool WaitForWorkersIdle(TimeSpan limit)
    {
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        foreach(var role in roles)
        {
            LocalReplicationSession? session;lock(gate)session=role.Session;
            var left=limit-System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if(session is not null&&!session.WaitForWorkerIdle(left>TimeSpan.Zero?left:TimeSpan.Zero))return false;
        }
        return true;
    }
    internal void SetRpcModule(Func<NativeRpcModuleRequest,NativeRpcModuleReply?> handler)
    {
        lock(gate)
        {
            if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("RPC host must be bound before any peer session.");
            rpcModule=handler;
        }
    }
    internal void SetMissionHost(Func<NativeMissionCall,NativeMissionReply[]?> handler)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Mission host must be bound before any peer session.");missionHost=handler;}}
    /// <summary>Binds the Operations host (both sessions; the Boolean is the missions role; OPERATIONS.md slices 2-4) and the entered operation's
    /// recorded stages for the primary session's stage script (slice 5).</summary>
    internal void SetOperationsHost(Func<NativeMissionCall,bool,NativeMissionReply[]?> handler,Func<NativeOperationSite?>? site=null)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Operations host must be bound before any peer session.");operationsHost=handler;operationSite=site;}}
    /// <summary>Binds the client's own player information (RPC13 self lookup -> RPC14, both sessions); read at request time.</summary>
    internal void SetLocalPlayer(Func<NativeLocalPlayerInformation?> provider)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Local player must be bound before any peer session.");localPlayer=provider;}}
    /// <summary>
    /// Publishes the commander's session entitlement names (the RPC14 vector, capabilities included) after a committed change (a store order or
    /// a broker unlock); every live controller then re-sends its capability keys (LocalReplicationApplication.CapabilityUpdate). Lock-free:
    /// one writer (the serialized data calls), readers on the session poll.
    /// </summary>
    internal void PublishEntitlements(IReadOnlyList<string> names)
    {
        var previous=Volatile.Read(ref entitlements);
        Volatile.Write(ref entitlements,new(checked((previous?.Revision??0)+1),names.ToArray()));
    }
    private LocalReplicationApplication.EntitlementRevision? PublishedEntitlements()=>Volatile.Read(ref entitlements);
    /// <summary>Binds the primary session's cargo bridge (RPC100 canister collection, <see cref="NativeCargoBridge"/>).</summary>
    internal void SetCargoBridge(Func<NativeMissionCall,NativeMissionReply[]?> handler)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Cargo bridge must be bound before any peer session.");cargoBridge=handler;}}
    /// <summary>Binds the mission-target spawn quota the primary session's resource-claim authority consults.</summary>
    internal void SetMissionTargets(LocalResourceClaimAuthority.MissionTargetQuota quota)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Mission targets must be bound before any peer session.");missionTargets=quota;}}
    /// <summary>Binds the accepted interceptor test mission's target tag, read by the primary session's scenario authority for the Thargoid test
    /// switch value "mission" (<see cref="ThargoidEncounterTest.FollowMission"/>).</summary>
    internal void SetMissionInterceptorTarget(Func<string?> target)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Mission targets must be bound before any peer session.");missionInterceptorTarget=target;}}
    /// <summary>RPC18 system markers for the primary session (<see cref="NativeSystemPoi"/>); bound before any peer session.</summary>
    internal void SetInstanceDefinitions(Func<ulong,IReadOnlyList<InstanceDefinitionItem>?> provider)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Instance definitions must be bound before any peer session.");instanceDefinitions=provider;}}
    /// <summary>RPC67 post-generation overrides for the primary session (<see cref="NativePostGenerationOverrides"/>); bound before any
    /// peer session, so a key never changes its answer within a native cache lifetime.</summary>
    internal void SetPostGenerationOverrides(Func<ulong,PostGenerationOverride?> provider)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Post-generation overrides must be bound before any peer session.");postGenerationOverrides=provider;}}
    /// <summary>Private recorded-start templates of the scenario channel (<see cref="ScenarioReplayTemplates"/>); bound before any peer session.</summary>
    internal void SetScenarioTemplates(ScenarioReplayTemplates templates)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Scenario templates must be bound before any peer session.");scenarioTemplates=templates;}}
    /// <summary>
    /// Binds the replication transit check (NativeCarrierManagement.Transit through the data authority's bounded store transaction): a primary
    /// RPC17/RPC2 naming another system than the selected one asks it whether the commander is in transit there; bound before any peer session.
    /// </summary>
    internal void SetTransit(Func<ulong,ulong?> resolver)
    {lock(gate){if(roles.Any(role=>role.Session is not null))throw new InvalidOperationException("Transit must be bound before any peer session.");transit=resolver;}}
    /// <summary>
    /// The primary application's transit callback (world gate held, reentrant): <paramref name="requested"/> (a system address) is confirmed when
    /// the bound check returns it; it then becomes the selected system at once, as <see cref="SelectSystem"/> after a data call would select it, so
    /// the rest of the batch, the next packets and the docking authority follow the move without waiting for the next HTTP call.
    /// </summary>
    internal ulong? Transit(ulong requested)
    {
        // The bound check (a bounded store transaction) runs outside the gate: with session workers it is application work, and the gate is
        // never held for that. On the synchronous path the caller holds the (reentrant) gate anyway, so nothing changes there.
        bool closed;ulong? selected;
        lock(gate){closed=disposed;selected=selectedSystem;}
        if(closed||transit?.Invoke(requested&SystemMask) is not {} system||system!=(requested&SystemMask))
        {
            // System addresses only: a live run then shows which system a refused request named (v34 did not record it).
            OfflineDiagnostics.Current?.Write("debug","protocol.replication","transit.refused","A request outside the selected system is not a transit.",
                new Dictionary<string,string?>{["requested"]=(requested&SystemMask).ToString(CultureInfo.InvariantCulture),
                    ["selected"]=selected?.ToString(CultureInfo.InvariantCulture)});
            return null;
        }
        SelectSystem(system);
        Diagnostic?.Invoke("SELECTED_SYSTEM_TRANSIT\t"+system.ToString(CultureInfo.InvariantCulture));
        return system;
    }
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumTokenCharacters=4096;
    private static string NameOf(Role role)=>role.Missions?"missions":"primary";
    private static byte[] DigestOf(string token)
    {
        var text=Encoding.UTF8.GetBytes(token);
        try{return SHA256.HashData(text);}
        finally{CryptographicOperations.ZeroMemory(text);}
    }
    internal void BindIdentity(IReadOnlyDictionary<string,string> fields)
    {
        if(!fields.TryGetValue("machineToken",out var machineToken)||!fields.TryGetValue("authToken",out var authToken))return;
        if(machineToken.Length is 0 or >MaximumTokenCharacters||authToken.Length is 0 or >MaximumTokenCharacters)
            throw new NativeDataException(400,"Invalid local runtime credential size.");
        OfflineDiagnostics.Current?.RegisterSecret(machineToken);
        OfflineDiagnostics.Current?.RegisterSecret(authToken);
        // Only the digests are kept; the tokens themselves end here.
        var machine=DigestOf(machineToken);var auth=DigestOf(authToken);
        var kept=false;
        try
        {
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                if(machineDigest is not null&&authDigest is not null)
                {
                    // Both comparisons are always made, so the time taken says nothing about which token differs.
                    var sameMachine=CryptographicOperations.FixedTimeEquals(machineDigest,machine);
                    var sameAuth=CryptographicOperations.FixedTimeEquals(authDigest,auth);
                    if(!(sameMachine&sameAuth))throw new NativeDataException(409,"The local runtime identity changed during this launch.");
                    return;
                }
                machineDigest=machine;authDigest=auth;kept=true;
            }
        }
        finally
        {
            if(!kept){CryptographicOperations.ZeroMemory(machine);CryptographicOperations.ZeroMemory(auth);}
        }
    }
    internal void SelectSystem(ulong? address)
    {
        // worldWaitMs of a data call's operation.end row: how long this gate was held by someone else.
        var queued=System.Diagnostics.Stopwatch.GetTimestamp();
        lock(gate)
        {
            NativeCallTiming.AddWorldWait(queued);
            // Authority issued in the previous system never survives a committed jump.
            if(selectedSystem!=address)Docking.Retain(address);
            selectedSystem=address;
        }
    }
    internal ulong? SelectedSystem { get { lock(gate) return selectedSystem; } }
    internal string DirectoryDocument()
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(machineDigest is null)throw new NativeDataException(409,"The local runtime identity has not reached its native login boundary.");
            // The member names and their order are the game's; each list holds the one record of its role.
            var text=new StringBuilder(384);
            text.Append('{');
            foreach(var role in roles)
            {
                if(role.Missions)text.Append(',');
                text.Append('"').Append(role.Missions?"missionsservers":"servers").Append("\":[{\"runId\":\"")
                    .Append(role.RunId.ToString(CultureInfo.InvariantCulture))
                    .Append("\",\"id\":").Append(role.Missions?'2':'1')
                    .Append(",\"connectionDetails\":\"").Append(new EdServerIp4Endpoint(0x7F000001,role.Port,1360).ToString())
                    .Append("\",\"encryptionKey\":\"").Append(Convert.ToHexStringLower(role.Key)).Append("\"}]");
            }
            return text.Append('}').ToString();
        }
    }
    public IReadOnlyList<OfflineLocalPacket> Receive(ushort clientPort, ushort targetPort, ReadOnlySpan<byte> packet)
    {
        using var diagnostic=BeginReceive(clientPort,targetPort,packet.Length);
        if(sessionWorker is not null)return ReceiveWithWorker(diagnostic,clientPort,targetPort,packet);
        return ReceiveSynchronous(diagnostic,clientPort,targetPort,packet);
    }
    public IReadOnlyList<OfflineLocalPacket> Poll(ushort clientPort)
    {
        if(sessionWorker is not null)return PollWithWorker(clientPort);
        return PollSynchronous(clientPort);
    }
    private static OfflineDiagnosticLog.Operation? BeginReceive(ushort clientPort,ushort targetPort,int packetBytes)
    {
        return OfflineDiagnostics.Current?.Begin("protocol.datagram","local.receive",new Dictionary<string,string?>
        {
            ["sourcePort"]=clientPort.ToString(CultureInfo.InvariantCulture),["targetPort"]=targetPort.ToString(CultureInfo.InvariantCulture),
            ["packetBytes"]=packetBytes.ToString(CultureInfo.InvariantCulture),
        });
    }
    private IReadOnlyList<OfflineLocalPacket> ReceiveSynchronous(OfflineDiagnosticLog.Operation? diagnostic,ushort clientPort,ushort targetPort,ReadOnlySpan<byte> packet)
    {
        lock(gate)
        {
            if(RoleFor(targetPort,clientPort) is not {} role)return [];
            try
            {
                using var datagram=OpenDatagram(role,packet);
                var session=EnterSession(role,clientPort);
                // Before the state text is noted: the block of the other connection is no change of this one.
                if(nativeClientBase is {} shared)session.BindClientAllocator(shared);
                var before=session.StateSummary;
                var letters=session.Receive(datagram.OpaqueLetterBytes,datagram.Header.OpaqueFlag,selectedSystem);
                var after=session.StateSummary;
                ReportReceive(role,session,before,after,letters.Count,false);
                if(nativeClientBase is null&&session.InitialObjectIdBase is {} granted)
                {
                    nativeClientBase=granted;
                    Diagnostic?.Invoke("SHARED_CLIENT_ALLOCATOR_BOUND");
                }
                ReportRejection(role,session,after);
                return Encode(role,letters);
            }
            catch(Exception error)when(error is InvalidDataException or ArgumentException or CryptographicException)
            {
                RejectDatagram(diagnostic,error);
                return [];
            }
        }
    }
    private IReadOnlyList<OfflineLocalPacket> PollSynchronous(ushort clientPort)
    {
        lock(gate)
        {
            if(disposed)return [];
            var datagrams=new List<OfflineLocalPacket>();
            foreach(var role in roles)
                if(role.Session is {} session&&role.ClientPort==clientPort)datagrams.AddRange(Encode(role,session.ClaimDueRetransmissions()));
            return datagrams;
        }
    }
    /// <summary>Gate held. The role a datagram is for, or none when it is to be dropped in silence.</summary>
    private Role? RoleFor(ushort targetPort,ushort clientPort)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(machineDigest is null||clientPort==0)return null;
        foreach(var role in roles)if(role.Port==targetPort)return role;
        return null;
    }
    /// <summary>The clear datagram of this client; the caller disposes it.</summary>
    private EdServerDecodedDatagram OpenDatagram(Role role,ReadOnlySpan<byte> packet)
    {
        var datagram=EdServerDatagramCodec.DecodeMode3(packet,role.Key);
        if(datagram.Header.SenderRunId==clientRunId)return datagram;
        datagram.Dispose();
        throw new InvalidDataException("local-sender-identity-mismatch");
    }
    /// <summary>Gate held. The role's session, opened for this client port when there is none yet.</summary>
    private LocalReplicationSession EnterSession(Role role,ushort clientPort)
    {
        if(role.Session is null)
        {
            role.Session=CreateSession(role,clientPort);
            role.ClientPort=clientPort;
        }
        if(role.ClientPort!=clientPort)throw new InvalidDataException("local-channel-changed");
        return role.Session;
    }
    /// <summary>The log row of one processed datagram and the state line when the state text changed.</summary>
    private void ReportReceive(Role role,LocalReplicationSession session,string before,string after,int replyCount,bool withPendingWork)
    {
        if(OfflineDiagnostics.Current is {} log)
        {
            var failure=session.LastControlFailure;
            var fields=new Dictionary<string,string?>
            {
                ["sessionRole"]=NameOf(role),["stateBefore"]=before,["stateAfter"]=after,
                ["replyCount"]=replyCount.ToString(CultureInfo.InvariantCulture),
                ["pendingReliable"]=session.PendingReliable.ToString(CultureInfo.InvariantCulture),
            };
            if(withPendingWork)fields["pendingWork"]=session.PendingWork.ToString(CultureInfo.InvariantCulture);
            if(failure.Length!=0)log.Write("warning","protocol.session","session.receive",failure,fields);
            else log.Write("debug","protocol.session","session.receive","Native packet processed.",fields);
        }
        if(before!=after)Diagnostic?.Invoke("SESSION_STATE\t"+NameOf(role)+"\t"+after);
    }
    /// <summary>The reject line when the session refused the datagram.</summary>
    private void ReportRejection(Role role,LocalReplicationSession session,string state)
    {
        var failure=session.LastControlFailure;
        if(failure.Length==0)return;
        Diagnostic?.Invoke("SESSION_REJECT\t"+NameOf(role)+"\t"+failure+"\t"+state+"\t"+session.LastCallEnvelopeShape);
    }
    /// <summary>A datagram that could not be read or does not belong here.</summary>
    private void RejectDatagram(OfflineDiagnosticLog.Operation? diagnostic,Exception error)
    {
        diagnostic?.Complete("rejected");
        OfflineDiagnostics.Current?.Write("error","protocol.datagram","datagram.rejected","Local datagram decode/identity validation failed.",null,error);
        Diagnostic?.Invoke("SESSION_ERROR\t"+error.GetType().Name+"\t"+error.Message);
    }
    /// <summary>Creates the role's application and session (gate held; the identity digests and the bound hosts are read here).</summary>
    private LocalReplicationSession CreateSession(Role role,ushort clientPort)
    {
        var application=new LocalReplicationApplication(role.RunId,clientRunId,allocator.AllocateBlock(launch),machineDigest,authDigest!,true,userId,role.Missions,rpcModule,islandId,wakeId,resolvePeer,role.Missions?null:rpcTransaction,
            ()=>allocator.AllocateBlock(launch).Base,role.Missions?null:ObserveDockingBay,role.Missions?missionHost:null,role.Missions?null:missionTargets,role.Missions?null:instanceDefinitions,role.Missions?null:postGenerationOverrides,scenarioTemplates:role.Missions?null:scenarioTemplates,cargoBridge:role.Missions?null:cargoBridge,localPlayer:localPlayer,
            transit:role.Missions||transit is null?null:Transit,entitlements:capabilityUpdates?PublishedEntitlements:null,
            missionTarget:role.Missions?null:missionInterceptorTarget,operationsHost:operationsHost,
            operationSite:role.Missions||operationSite is null?null:operationSite,
            acceptUnimplementedCalls:LocalReplicationApplication.UnimplementedCallsAccepted,
            serverClock:seams?.ServerClock,tickClock:seams?.TickClock,utcNow:seams?.UtcNow);
        return new(new IPEndPoint(IPAddress.Loopback,clientPort),allocator,launch,clock:seams?.Clock,sequenceSeed:seams?.SequenceSeed,initiateMtuProbe:true,application:application,
            resolveRoute:resolvePeer is null?null:target=>resolvePeer(target) is {} peer?EdServerIp4Endpoint.Parse(peer.ConnectionDetails):null,protocol:networkProtocol,
            skipPoisonGroups:LocalReplicationApplication.UnimplementedCallsAccepted,worker:sessionWorker);
    }
    /// <summary>
    /// Committed docking allocations become docking authority. Synchronous path: under the selected system, read with the gate held as ever.
    /// With session workers the commit runs on a worker thread, later than the packet: the system is the one captured with the packet (or
    /// the one a transit in its batch moved to), which the application passes in (R3 spec 3.4.3).
    /// </summary>
    private void ObserveDockingBay(ulong? system,LocalDockingBayAllocation bay)=>Docking.Observe(sessionWorker is null?selectedSystem:system,bay);
    /// <summary>
    /// <see cref="Receive"/> with session workers (R3): the gate is held only to read and write this object's own state. The role's
    /// transport lock serializes its session; the session waits for application work at most its inline budget and never holds the gate.
    /// </summary>
    private IReadOnlyList<OfflineLocalPacket> ReceiveWithWorker(OfflineDiagnosticLog.Operation? diagnostic,ushort clientPort,ushort targetPort,ReadOnlySpan<byte> packet)
    {
        Role? role;
        lock(gate)role=RoleFor(targetPort,clientPort);
        if(role is null)return [];
        lock(role.Transport)
        {
            try
            {
                using var decoded=OpenDatagram(role,packet);
                LocalReplicationSession session;ulong? firstBase,selected;
                lock(gate)
                {
                    ObjectDisposedException.ThrowIf(disposed,this);
                    session=EnterSession(role,clientPort);
                    // Captured with the packet (spec 3.4.3): its work may run after a data call selected another system.
                    firstBase=nativeClientBase;selected=selectedSystem;
                }
                ReportLateState(role,session);
                if(firstBase is {} shared)session.BindClientAllocator(shared);
                var before=session.StateSummary;
                var letters=session.Receive(decoded.OpaqueLetterBytes,decoded.Header.OpaqueFlag,selected);
                var after=session.StateSummary;role.SeenState=after;
                ReportReceive(role,session,before,after,letters.Count,true);
                if(session.InitialObjectIdBase is {} allocated)
                {
                    var bound=false;
                    lock(gate)if(nativeClientBase is null){nativeClientBase=allocated;bound=true;}
                    if(bound)Diagnostic?.Invoke("SHARED_CLIENT_ALLOCATOR_BOUND");
                }
                ReportRejection(role,session,after);
                return Encode(role,letters);
            }
            catch(Exception error)when(error is InvalidDataException or ArgumentException or CryptographicException)
            { RejectDatagram(diagnostic,error);return []; }
        }
    }
    /// <summary>
    /// <see cref="Poll"/> with session workers: never waits for application work. A role whose transport is inside a Receive at this
    /// moment (another thread, at most the inline budget) is left to the next poll.
    /// </summary>
    private IReadOnlyList<OfflineLocalPacket> PollWithWorker(ushort clientPort)
    {
        var output=new List<OfflineLocalPacket>();
        foreach(var role in roles)
        {
            if(!Monitor.TryEnter(role.Transport))continue;
            try
            {
                LocalReplicationSession? session;
                lock(gate){if(disposed)return output;session=role.ClientPort==clientPort?role.Session:null;}
                if(session is null)continue;
                ReportLateState(role,session);
                output.AddRange(Encode(role,session.ClaimDueRetransmissions()));
                role.SeenState=session.StateSummary;
            }
            finally{Monitor.Exit(role.Transport);}
        }
        return output;
    }
    /// <summary>
    /// A state change that deferred work committed between two calls of the role (role transport lock held): the SESSION_STATE line the
    /// synchronous path writes inside the Receive that made the change. Nothing is written while every reply is built inline.
    /// </summary>
    private void ReportLateState(Role role,LocalReplicationSession session)
    {
        var state=session.StateSummary;
        if(role.SeenState is {} seen&&seen!=state)Diagnostic?.Invoke("SESSION_STATE\t"+(role.Missions?"missions":"primary")+"\t"+state);
        role.SeenState=state;
    }
    private static IReadOnlyList<OfflineLocalPacket> Encode(Role role,IReadOnlyList<byte[]> letters)
    {
        var session=role.Session!;
        var datagrams=new List<OfflineLocalPacket>(letters.Count);
        try
        {
            foreach(var letter in letters)
            {
                var counter=session.NextPacketCounter();
                datagrams.Add(new(role.Port,EdServerDatagramCodec.EncodeMode3(new(role.RunId,false,counter),letter,role.Key)));
                OfflineDiagnostics.Current?.Write("debug","protocol.datagram","datagram.reply","Local packet queued.",new Dictionary<string,string?>
                {
                    ["sessionRole"]=NameOf(role),["packetCounter"]=counter.ToString(CultureInfo.InvariantCulture),
                    ["letterBytes"]=letter.Length.ToString(CultureInfo.InvariantCulture),
                    ["pendingReliable"]=session.PendingReliable.ToString(CultureInfo.InvariantCulture),
                });
            }
        }
        finally
        {
            // The clear letters end here, whether or not every one of them became a datagram.
            foreach(var letter in letters)CryptographicOperations.ZeroMemory(letter);
        }
        return datagrams;
    }
    public void Dispose()
    {
        if(sessionWorker is null){DisposeSynchronous();return;}
        // The gate is not held while a session closes: its worker may be inside a callback that takes the gate (transit, docking).
        lock(gate){if(disposed)return;disposed=true;}
        foreach(var role in roles)lock(role.Transport){LocalReplicationSession? session;lock(gate)session=role.Session;session?.Dispose();}
        lock(gate)WipeIdentity();
    }
    private void DisposeSynchronous()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            foreach(var role in roles)role.Session?.Dispose();
            WipeIdentity();
        }
    }
    /// <summary>Gate held. Overwrites the role keys and the identity digests.</summary>
    private void WipeIdentity()
    {
        foreach(var role in roles)CryptographicOperations.ZeroMemory(role.Key);
        if(machineDigest is not null)CryptographicOperations.ZeroMemory(machineDigest);
        if(authDigest is not null)CryptographicOperations.ZeroMemory(authDigest);
    }
    /// <summary>A seam value (validated like a drawn one) or, by default, a random run id.</summary>
    private static ulong Seam(ulong? fixedValue,params ulong[] excluded)
    {
        if(fixedValue is not {} value)return NewRunId(excluded);
        if(value is 0 or >EdServerDatagramHeader.MaximumRunId||excluded.Contains(value))throw new ArgumentException("Invalid seam run id.");
        return value;
    }
    private static byte[] SeamKey(byte[]? fixedKey)=>fixedKey is null?RandomNumberGenerator.GetBytes(32)
        :fixedKey.Length==32?fixedKey.ToArray():throw new ArgumentException("Invalid seam key.");
    private static ulong NewRunId(params ulong[] excluded)
    {
        while(true)
        {
            var drawn=RandomNumberGenerator.GetBytes(8);
            var candidate=BinaryPrimitives.ReadUInt64LittleEndian(drawn)&EdServerDatagramHeader.MaximumRunId;
            if(candidate!=0&&Array.IndexOf(excluded,candidate)<0)return candidate;
        }
    }
}
