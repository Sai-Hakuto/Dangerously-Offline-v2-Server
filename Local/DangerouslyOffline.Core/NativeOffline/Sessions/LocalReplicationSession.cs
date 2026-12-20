using System.Net;
using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;
using DangerouslyOffline.Client;
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DangerouslyOffline.Tests")]
namespace DangerouslyOffline.Core;

// One transport connection of the game. Contract: docs/contracts/sessions/LocalReplicationSession.md. The owner serialises every call.
internal sealed class LocalReplicationSession : IDisposable
{
    internal const ushort Protocol = 33837;
    private readonly ushort expectedProtocol;
    internal const int OutgoingTypeBits = 16;
    private readonly IPEndPoint remote;
    private readonly NativeObjectIdAllocator allocator;
    private readonly string launchId;
    private readonly TimeProvider clock;
    /// <summary>Seam: the source of local sequence seeds (1..65535); null draws them at random.</summary>
    private readonly Func<ushort>? sequenceSeed;
    private ushort NextSequenceSeed()=>sequenceSeed is null?(ushort)RandomNumberGenerator.GetInt32(1,ushort.MaxValue+1):sequenceSeed();
    private readonly bool initiateMtuProbe;
    private LocalReplicationApplication? application;
    // R3 (docs/R3-SESSION-WORKER-SPEC.md): null = today's synchronous path, exactly. With a worker this (transport) side never touches the
    // application: work goes through the worker, reads go to its view, and `application` is only an identity (null check, role name).
    private readonly LocalSessionWorker? worker;
    private readonly string roleName;
    private readonly Func<ulong,EdServerIp4Endpoint?>? resolveRoute;
    private EdServerHandshakeMachine? machine;
    private EdServerReliableOutbox? outbox;
    private LocalFragmentInbox fragments;
    private ushort fragmentSequence;
    // Sized for a route plot's RPC66 burst (97 keys captured) whose RPC67 override texts reach the 8179-byte bound: 110 such
    // replies of poorly compressible text need ~770 fragments; 512 / 1 MiB closed the session (reply-spool-capacity).
    internal const int MaximumQueuedReplies=2048,MaximumQueuedReplyBytes=4*1024*1024;
    private readonly Queue<DeferredReply> deferredReplies=[];
    private int deferredReplyBytes;
    private ushort counter, receivedSequence;
    private long lastMtuProbe;
    private int mtuProbeAttempts;
    private readonly Dictionary<ushort, Replay> replays = [];
    private readonly Queue<ushort> replayOrder = [];
    private readonly Dictionary<ushort, long> seenTypes = [];
    private readonly Queue<object> recentControls = [];
    private readonly Dictionary<string,long> controlFailureCounts=new(StringComparer.Ordinal);
    private List<object> currentTags = [];
    // Poison-group circuit breaker (live host only, see the constructor's skipPoisonGroups). A handler failure rolls the whole reliable group
    // back and never ACKs it; the client then retransmits that same sequence forever and every later group waits behind it (window stall,
    // disconnect after ~2 min). The breaker counts consecutive deterministic rejections of the expected-next group, keyed by its sequence AND
    // its identity digest; after PoisonGroupThreshold it isolates that group (later groups of the packet and its unreliable letters are left to
    // the client's retransmission) and, if it still fails alone, accepts it through the ordinary commit path with its application letters left
    // out: replay record without replies, ACK, receive window advanced. Busy stores and flow control never count (they succeed on retransmit).
    internal const int PoisonGroupThreshold=3;
    private readonly bool skipPoisonGroups;
    private byte[]? poisonIdentity;
    private ushort poisonSequence;
    private int poisonRejections;
    private bool poisonIsolated;
    private string poisonReason="";
    internal int PoisonRejections=>poisonRejections;
    internal long SkippedPoisonGroups { get; private set; }
    internal bool Closed { get; private set; }
    internal EdServerHandshakeState State => machine?.State??EdServerHandshakeState.Disconnected;
    internal int IncomingTypeBits => machine?.IncomingLetterTypeBits??EdServerControlMessageCodec.InitialLetterTypeBits;
    internal bool IncomingLengthDelimited => machine is {IncomingLengthDelimited:true};
    internal byte IncomingAlignmentMode => machine is {} agreed?agreed.IncomingAlignmentMode:(byte)0;
    internal DateTimeOffset LastSeen { get; set; }
    internal ushort? EstablishedMtu { get; private set; }
    internal ulong? InitialObjectIdBase { get; private set; }
    internal int PendingReliable => outbox?.PendingCount??0;
    internal int QueuedReliableReplies=>deferredReplies.Count;
    internal long UnsupportedLetters { get; private set; }
    internal long ControlErrors { get; private set; }
    internal int MtuProbeAttempts => mtuProbeAttempts;
    internal IReadOnlyDictionary<ushort, long> SeenTypes => new Dictionary<ushort,long>(seenTypes);
    internal IReadOnlyList<object> RecentControls => recentControls.ToArray();
    internal IReadOnlyDictionary<string,long> ControlFailureCounts=>new Dictionary<string,long>(controlFailureCounts,StringComparer.Ordinal);
    internal string LastControlFailure { get; private set; } = "";
    internal ushort? LastMtuReplyCandidate { get; private set; }
    internal int LastReliableDistance { get; private set; }
    internal int AcceptedRoutes { get; private set; }
    internal int TransportRestarts {get;private set;}
    internal long HeartbeatPackets {get;private set;}
    private long lastOutputTimestamp;
    internal object? RouteSchemaFailure{get;private set;}
    internal object? LastCallEnvelopeShape{get;private set;}
    private readonly Queue<object> recentCallShapes=[];
    internal IReadOnlyList<object> RecentCallShapes => recentCallShapes.ToArray();
    private readonly List<object> objectStateShapes=[];
    internal IReadOnlyList<object> ObjectStateShapes => objectStateShapes.ToArray();
    internal object? ApplicationSnapshot=>worker is null?application?.Snapshot():worker.TryRunIdle(app=>app.Snapshot(),out var snapshot)?snapshot:null;
    internal string StateSummary=>worker is {} busy
        ?$"{State}\tresets={TransportRestarts}\tallocation={InitialObjectIdBase.HasValue}\tstarts={busy.View.AcceptedStarts}\tmember={busy.View.PeerState}"
        :$"{State}\tresets={TransportRestarts}\tallocation={InitialObjectIdBase.HasValue}\tstarts={application?.AcceptedStarts??0}\tmember={application?.PeerState.ToString()??"None"}";
    // Transport-path reads of application state (spec 3.4.2): the worker's view of the last committed work item, or the application itself
    // on the synchronous path.
    private bool ApplicationRecognizesController(ulong reference)=>worker is {} busy?busy.View.RecognizesController(reference):application?.RecognizesController(reference)==true;
    private string? ApplicationCallReferenceKind(ulong reference)=>worker is {} busy?busy.View.CallReferenceKind(reference):application?.CallReferenceKind(reference);
    private string ApplicationPeerInfoTargetKind(ulong reference)=>worker is {} busy?busy.View.PeerInfoTargetKind(reference):application!.PeerInfoTargetKind(reference);
    /// <param name="skipPoisonGroups">Live host: a reliable group whose handlers reject it <see cref="PoisonGroupThreshold"/> times in a row is
    /// accepted without its application letters (logged as an error) instead of stalling the window. Off (default): the replay and conformance
    /// harnesses keep every rejection strict, as with LocalReplicationApplication's acceptUnimplementedCalls.</param>
    internal LocalReplicationSession(IPEndPoint remote, NativeObjectIdAllocator allocator, string launchId, TimeProvider? clock = null, bool initiateMtuProbe = false,LocalReplicationApplication? application=null,Func<ulong,EdServerIp4Endpoint?>? resolveRoute=null,ushort protocol=Protocol,
        bool skipPoisonGroups=false,Func<ushort>? sequenceSeed=null,LocalSessionWorkerSettings? worker=null)
    {
        if(protocol is not(33835 or 33836 or 33837 or 33839))throw new ArgumentOutOfRangeException(nameof(protocol));
        this.skipPoisonGroups=skipPoisonGroups;this.sequenceSeed=sequenceSeed;
        (this.remote, this.allocator, this.launchId, this.clock, this.initiateMtuProbe,this.application,this.resolveRoute,expectedProtocol) = (remote, allocator, launchId, clock ?? TimeProvider.System, initiateMtuProbe,application,resolveRoute,protocol);
        fragments=new(()=>(long)this.clock.GetElapsedTime(0).TotalMilliseconds);
        roleName=application?.RoleName??"unknown";
        if(worker is {Enabled:true}&&application is not null)this.worker=new(application,worker,this.clock);
    }
    /// <summary>Application work accepted from the client that is neither answered, harvested nor dropped yet.</summary>
    internal int PendingWork=>worker?.Outstanding??0;
    /// <summary>Work items whose result was dropped because their session generation ended (close, transport restart).</summary>
    internal long DroppedWorkItems=>worker?.Dropped??0;
    /// <summary>Groups acknowledged past the inline budget whose application work then failed (spec 3.3): no reply, never retransmitted.</summary>
    internal long DeferredFailures{get;private set;}
    internal string LastDeferredFailure{get;private set;}="";
    /// <summary>Packets of unreliable application letters only that were shed because the role's work queue was above its high-water mark.</summary>
    internal long ShedUnreliablePackets{get;private set;}
    private bool sheddingUnreliable;
    /// <summary>Waits until the worker neither runs nor queues work (results may still wait for the next Receive or poll).</summary>
    internal bool WaitForWorkerIdle(TimeSpan limit)=>worker?.WaitIdle(limit)??true;
    internal ushort NextPacketCounter()
    {
        // 1 .. 32767 and round again; zero is never handed out and a restart does not touch it.
        counter=counter>=EdServerDatagramHeader.MaximumCounter?(ushort)1:(ushort)(counter+1);
        return counter;
    }
    internal void BindClientAllocator(ulong firstBase)
    {
        // The game has one identifier allocator for all its connections: the block one connection was given is the block of the other too.
        var outside=firstBase<NativeObjectIdAllocator.FirstReplicatedObjectBase||firstBase>=NativeObjectIdAllocator.ReservedStart
            ||firstBase%NativeObjectIdAllocator.BlockSize!=0;
        if(outside||InitialObjectIdBase is {} known&&known!=firstBase)throw new InvalidDataException("local-client-allocation-mismatch");
        InitialObjectIdBase??=firstBase;
    }

    internal IReadOnlyList<byte[]> Receive(ReadOnlyMemory<byte> letters, bool compressed,ulong? selectedSystemAddress=null)
    {
        // Results of work that finished since the last call go out first, in the order the work was accepted.
        List<byte[]>? harvested=null;
        if(worker is not null&&!Closed){harvested=[];HarvestWork(harvested);}
        var replies=ReceiveCore(letters,compressed,selectedSystemAddress);
        if(harvested is {Count:>0}){harvested.AddRange(replies);replies=harvested;}
        MarkOutput(replies.Count);
        return replies;
    }

    private IReadOnlyList<byte[]> ReceiveCore(ReadOnlyMemory<byte> letters, bool compressed,ulong? selectedSystemAddress)
    {
        if(!BeginPacket(compressed,out var receiveUtc))return [];
        // Poison-group breaker state of this packet: the expected-next group's sequence and identity (a copy: the identities are zeroed below),
        // whether a failure now is attributable to that group's handlers (countable), and whether only that group's letters ran (isolated).
        byte[]? headIdentity=null;ushort headSequence=0;var countable=false;var isolated=false;var skipHead=false;
        try
        {
            using var packet = Parse(letters.Span);
            if(Admit(packet) is {} early)return early;
            var outbox=this.outbox!;
            var identities = new List<byte[]>(); var accepted = new List<Group>(); var duplicates = new List<Replay>();
            var nextFragments=fragments.Fork();var fragmentsAdopted=false;
            var encodedEmissions=new Dictionary<LocalReplicationApplication.Emission,IReadOnlyList<byte[]>>();
            try
            {
                ClassifyGroups(packet,identities,accepted,duplicates);
                if(accepted.Count>0){headIdentity=identities[packet.Groups.IndexOf(accepted[0])].ToArray();headSequence=accepted[0].Sequence;}
                var unreliableApplications=packet.UnreliableApplications;
                if(headIdentity is not null&&skipPoisonGroups&&IsPoisonHead(headSequence,headIdentity))
                {
                    // Tripped: run the expected-next group alone. Later groups stay un-ACKed (the client retransmits them) and this packet's
                    // unreliable letters are dropped, so the outcome is that group's own. A group that already failed alone is skipped below.
                    if(accepted.Count>1)accepted.RemoveRange(1,accepted.Count-1);
                    unreliableApplications=[];
                    skipHead=poisonIsolated;
                }
                countable=headIdentity is not null;isolated=accepted.Count==1&&unreliableApplications.Count==0;
                var expanded=new Dictionary<Group,List<Command>>();
                foreach(var group in accepted)
                {
                    var commands=new List<Command>();expanded.Add(group,commands);
                    foreach(var command in group.Commands)
                    {
                        commands.Add(command);if(command.Fragment is null)continue;
                        if(skipHead&&group.Sequence==headSequence){nextFragments.Drop(command.Fragment,"poison-skip");continue;}
                        var original=nextFragments.Accept(command.Fragment!);if(original is null)continue;
                        try
                        {
                            using var inner=Parse(original);
                            if(inner.Sync is not null||inner.Ack is not null||inner.Groups.Count!=0||inner.MtuTests.Count!=0
                                ||inner.UnreliableApplications.Count!=1||inner.UnreliableApplications[0].Call is null)
                                throw new InvalidDataException("fragment-inner-letter-unimplemented");
                            var app=inner.UnreliableApplications[0];
                            commands.Add(new(app.Type,Application:app));
                            packet.OwnedApplications.AddRange(inner.OwnedApplications);inner.OwnedApplications.Clear();
                        }
                        finally{CryptographicOperations.ZeroMemory(original);}
                    }
                }
                // A skipped poison group keeps its control letters (MTU, route, ID allocation); its application letters never reach a
                // handler and its fragments are not accepted (a fragment may be the poison itself): their message is dropped, its stored
                // parts are released and its later parts are dropped on arrival (LocalFragmentInbox.Drop), so they cannot poison the next group.
                var applicationCommands=accepted.Where(group=>!skipHead||group.Sequence!=headSequence).SelectMany(group=>expanded[group])
                    .Where(command=>command.Application is not null).Select(command=>command.Application!)
                    .Concat(unreliableApplications).ToArray();
                RequireApplication(applicationCommands.Length);
                // The application part of this packet: on the calling thread (no worker), or one work item on the role's worker. With a
                // worker, `deferred` means the packet is accepted now without the item's result (inline budget over, or earlier work pending).
                using var applicationWork=PrepareApplication(applicationCommands,packet,InitialObjectIdBase,
                    AgreedMtu(accepted),
                    EdServerNetworkTime.FromUtc(receiveUtc),
                    EdServerNetworkTime.FromUtc(clock.GetUtcNow()),selectedSystemAddress,NowMilliseconds(),letters.Length,accepted.Count==0);
                var applicationPlan=applicationWork.Plan;var deferred=applicationWork.Deferred;
                countable=false; // Later failures (send window, spool, ACK) are flow control, not this group's handlers.
                var routeReplies=ResolveRoutes(accepted);
                var nextFragmentSequence=fragmentSequence;
                if(applicationPlan is not null)
                    foreach(var emission in applicationPlan.Emissions.Where(x=>x.Reliable))
                    {
                        if(emission.Payload.Length<=outbox.FrameBudget.MaximumLetterPayloadBytes)encodedEmissions.Add(emission,[emission.Payload]);
                        else
                        {
                            encodedEmissions.Add(emission,EdServerFragmentCodec.EncodeReliable(emission.Payload,nextFragmentSequence,outbox.FrameBudget.MaximumLetterPayloadBytes,OutgoingTypeBits));
                            nextFragmentSequence=unchecked((ushort)(nextFragmentSequence+1));
                        }
                    }
                var controlReplyCount=packet.MtuTests.Count+routeReplies.Count+accepted.Sum(group=>group.Commands.Count(value=>value.Type==(byte)EdServerBuiltInLetter.IdAllocationRequest));
                var replyCount=controlReplyCount+encodedEmissions.Values.Sum(x=>x.Count);
                var replyByteBound=controlReplyCount*outbox.FrameBudget.MaximumLetterPayloadBytes+encodedEmissions.Values.Sum(x=>x.Sum(b=>b.Length));
                if(replyCount>MaximumQueuedReplies-deferredReplies.Count||replyByteBound>MaximumQueuedReplyBytes-deferredReplyBytes)
                    throw new InvalidOperationException("reply-spool-capacity"); // close instead of retrying a packet whose ACK cannot relieve exhaustion
                // Preserve allocating-control admission: a full window must not consume object IDs.
                // Application replies instead reserve FIFO storage independently of current send slots.
                if(controlReplyCount>0&&!CanQueue(controlReplyCount,packet.Ack))throw new NotSupportedException("send-window-full");
                var payloads = new List<(Group? Owner, byte[] Bytes)>(); var replies = new List<byte[]>();
                var cache = new Dictionary<Group, List<byte[]>>();
                var stagedReplies=new List<DeferredReply>();var stagedReplays=new Dictionary<Group,Replay>();var stagedAdopted=false;
                foreach (var group in accepted) cache.Add(group, []);
                // One answer of the application: a reliable one as frames of its owner, an unreliable one straight into the replies
                // (and into the record of the group it answers, so that a duplicate gets it again).
                void Place(LocalReplicationApplication.Emission emission,Group? owner)
                {
                    if(emission.Reliable){foreach(var frame in encodedEmissions[emission])payloads.Add((owner,frame.ToArray()));return;}
                    var direct=emission.Payload.ToArray();replies.Add(direct);
                    if(owner is not null)cache[owner].Add(direct.ToArray());
                }
                try
                {
                    foreach (var mtu in packet.MtuTests) payloads.Add((null, MtuAnswer(mtu)));
                    foreach (var group in accepted)
                    foreach (var command in expanded[group])
                    {
                        foreach(var control in ControlRepliesFor(command,routeReplies))payloads.Add((group,control));
                        if(applicationPlan is not null&&command.Application is {} letter)
                            foreach(var emission in applicationPlan.Emissions)if(ReferenceEquals(emission.Owner,letter))Place(emission,group);
                    }
                    if(applicationPlan is not null)
                        foreach(var emission in applicationPlan.Emissions)if(unreliableApplications.Contains(emission.Owner))Place(emission,null);
                    // Own all future frames and their replay records before ACK/commit. No queue
                    // capacity or encoding failure may strand committed state without its reply.
                    foreach(var group in accepted)stagedReplays.Add(group,new(Identity(group),cache[group]));
                    foreach(var payload in payloads)
                    {
                        if(payload.Bytes.Length is 0||payload.Bytes.Length>outbox.FrameBudget.MaximumLetterPayloadBytes)
                            throw new InvalidDataException("Invalid deferred reliable frame size.");
                        stagedReplies.Add(new(payload.Bytes.ToArray(),payload.Owner is {} owner?stagedReplays[owner]:null));
                    }
                    deferredReplies.EnsureCapacity(deferredReplies.Count+stagedReplies.Count);
                    replays.EnsureCapacity(replays.Count+stagedReplays.Count);replayOrder.EnsureCapacity(replays.Count+stagedReplays.Count);
                    AcceptAcknowledgement(packet);
                    applicationWork.Commit();
                    fragments.Dispose();fragments=nextFragments;fragmentsAdopted=true;fragmentSequence=nextFragmentSequence;
                    ReplayDuplicates(duplicates,replies);
                    foreach (var group in accepted)
                    {
                        CommitGroup(group);
                        AddReplay(group.Sequence,stagedReplays[group]);cache.Remove(group);
                    }
                    foreach(var pending in stagedReplies){deferredReplies.Enqueue(pending);deferredReplyBytes+=pending.Payload.Length;}
                    stagedAdopted=true;
                    if(deferred)
                    {
                        // The groups are accepted (replay record, ACK, window) and their work is still running or queued: its emissions are
                        // staged when it completes (HarvestWork), owned by these groups' replay records as the inline path owns them.
                        var owners=new List<(LocalApplicationCommand Application,Replay Owner)>();
                        foreach(var group in accepted)
                        foreach(var command in expanded[group])
                            if(command.Application is {} app)owners.Add((app,stagedReplays[group]));
                        applicationWork.Defer(new DeferredStage(owners,unreliableApplications.ToArray()));
                    }
                    // After adoption: a diagnostic failure must never sit between the commit and the replay/spool ownership.
                    if(skipHead)
                    {
                        SkippedPoisonGroups++;
                        try{LogPoisonSkip(headSequence,expanded[accepted[0]]);}catch(Exception error)when(error is not OutOfMemoryException){}
                    }
                    try{LogFragmentNotices(fragments.TakeNotices());}catch(Exception error)when(error is not OutOfMemoryException){}
                    if(poisonIdentity is not null&&accepted.Any(group=>group.Sequence==poisonSequence))ResetPoison();
                    DrainDeferredReplies(replies);
                    if (packet.Groups.Count > 0) replies.Add(AckLetter());
                    return replies;
                }
                catch { foreach (var reply in replies) CryptographicOperations.ZeroMemory(reply); throw; }
                finally
                {
                    foreach (var payload in payloads) CryptographicOperations.ZeroMemory(payload.Bytes);
                    if(!stagedAdopted)
                    {
                        foreach(var pending in stagedReplies)CryptographicOperations.ZeroMemory(pending.Payload);
                        foreach(var replay in stagedReplays.Values)replay.Dispose();
                    }
                    foreach (var pending in cache.Values) foreach (var bytes in pending) CryptographicOperations.ZeroMemory(bytes);
                }
            }
            finally
            {
                if(!fragmentsAdopted)nextFragments.Dispose();
                foreach(var (emission,encoded) in encodedEmissions)
                    foreach(var bytes in encoded)if(!ReferenceEquals(bytes,emission.Payload))CryptographicOperations.ZeroMemory(bytes);
                foreach (var identity in identities) CryptographicOperations.ZeroMemory(identity);
            }
        }
        catch(Exception error)when(IsPacketFailure(error))
        {
            if(RecordFailure(error)&&countable)RegisterRejection(headSequence,headIdentity!,isolated,error);
        }
        finally
        {
            if(headIdentity is not null)CryptographicOperations.ZeroMemory(headIdentity);
            RecordPacket(letters.Length);
        }
        return [];
    }
    /// <summary>Rules 2 and 3 and the reset of the per-datagram values; false: the datagram is not read.</summary>
    private bool BeginPacket(bool compressed,out DateTimeOffset receiveUtc)
    {
        receiveUtc=default;
        if(Closed)return false;
        if(compressed)
        {
            UnsupportedLetters++;
            OfflineDiagnostics.Current?.Write("warning","protocol.replication","packet.compressed.unsupported","Compressed letter stream is unsupported.");
            return false;
        }
        receiveUtc=clock.GetUtcNow();
        currentTags.Clear();
        LastControlFailure="";LastMtuReplyCandidate=null;LastReliableDistance=-2;
        return true;
    }
    /// <summary>Rules 5 to 10: the replies of a datagram that ends here (a SYNC, the lone first acknowledgement), else null.</summary>
    private IReadOnlyList<byte[]>? Admit(Packet packet)
    {
        LastReliableDistance=packet.Groups.Count==0?-1:Distance(receivedSequence,packet.Groups[0].Sequence);
        if(packet.Sync is {} sync)return ReceiveSync(sync);
        if(machine is {State:EdServerHandshakeState.AwaitingAcknowledgement} waiting&&packet.Ack is {} first)
        {
            if(!CanAcceptAck(first)||!waiting.ReceiveAcknowledgement(first))throw new InvalidDataException("initial-ack-mismatch");
            // The acknowledgement alone ends the handshake; with anything else beside it the datagram is judged like every later one.
            if(packet.Groups.Count==0&&packet.MtuTests.Count==0&&packet.UnreliableApplications.Count==0)return InitialMtuProbe();
        }
        if(State!=EdServerHandshakeState.Established)throw new InvalidDataException("transport-not-established");
        if(packet.Ack is {} ack&&!CanAcceptAck(ack))throw new InvalidDataException("ack-outside-sent-span");
        outbox!.VerifyActive();
        return null;
    }
    /// <summary>Table G: one identity per group, in the order of the datagram; each group is a duplicate, accepted or dropped (ahead of
    /// a gap, or outside the window). A changed duplicate or a wrong MTU value refuses the datagram. The accepted groups are the chain of consecutive
    /// sequences after the receive position, in sequence order whatever their order in the datagram.</summary>
    private void ClassifyGroups(Packet packet,List<byte[]> identities,List<Group> accepted,List<Replay> duplicates)
    {
        // The game retransmits its unacknowledged groups bundled and in no particular order (TEST 2026-12-04: after a lost datagram every
        // retransmission bundle carried the missing group somewhere in the middle). Judging by position refused every bundle and stalled the
        // session until the client gave up; judging by distance accepts the whole contiguous run at once.
        var fresh=new Dictionary<ushort,Group>();var freshIdentities=new Dictionary<ushort,byte[]>();
        foreach(var group in packet.Groups)
        {
            var identity=Identity(group);identities.Add(identity);
            if(replays.TryGetValue(group.Sequence,out var record))
            {
                if(!CryptographicOperations.FixedTimeEquals(record.Identity,identity))throw new InvalidDataException("changed-reliable-duplicate");
                duplicates.Add(record);continue;
            }
            // Parse refuses a sequence twice in one datagram (repeated-reliable-group); kept defensive here: the same group again is
            // ignored, a different one under the same sequence is a changed duplicate.
            if(freshIdentities.TryGetValue(group.Sequence,out var first))
            {
                if(!CryptographicOperations.FixedTimeEquals(first,identity))throw new InvalidDataException("changed-reliable-duplicate");
                continue;
            }
            fresh.Add(group.Sequence,group);freshIdentities.Add(group.Sequence,identity);
        }
        var reached=receivedSequence;
        while(fresh.Remove(Successor(reached),out var next))
        {
            if(initiateMtuProbe)
                foreach(var command in next.Commands)
                    if(command.Type==(byte)EdServerBuiltInLetter.MtuReply&&(mtuProbeAttempts==0||command.Mtu!=ProbedMtu))
                        throw new InvalidDataException("mtu-value-mismatch");
            accepted.Add(next);reached=next.Sequence;
        }
        if(fresh.Count!=0)NoteDroppedGroups(fresh.Keys,reached);
    }
    /// <summary>The sequence after <paramref name="sequence"/> (1..65535, zero is not a sequence).</summary>
    private static ushort Successor(ushort sequence)=>sequence==ushort.MaxValue?(ushort)1:(ushort)(sequence+1);
    /// <summary>Groups of the received span that are not remembered and not the next one: ahead of a gap, or behind the receive position
    /// and forgotten. They are dropped without an error: the client keeps retransmitting what the cumulative ACK does not cover.</summary>
    internal const int ReceiveWindow=MaximumReplayRecords;
    internal long DroppedAheadGroups{get;private set;}
    internal long DroppedOutsideGroups{get;private set;}
    private ushort gapWarnedAt;
    private bool gapWarned;
    private void NoteDroppedGroups(IEnumerable<ushort> sequences,ushort reached)
    {
        int ahead=0,outside=0,nearest=int.MaxValue,farthest=0;
        foreach(var sequence in sequences)
        {
            var distance=Distance(reached,sequence);
            if(distance>=2&&distance<=ReceiveWindow){ahead++;nearest=Math.Min(nearest,distance);farthest=Math.Max(farthest,distance);}
            else outside++;
        }
        DroppedAheadGroups+=ahead;DroppedOutsideGroups+=outside;
        if(OfflineDiagnostics.Current is not {} log)return;
        var invariant=System.Globalization.CultureInfo.InvariantCulture;
        var fields=new Dictionary<string,string?>{["sessionRole"]=roleName,["received"]=reached.ToString(invariant),
            ["ahead"]=ahead.ToString(invariant),["outside"]=outside.ToString(invariant),
            ["nearestDistance"]=ahead==0?null:nearest.ToString(invariant),["farthestDistance"]=ahead==0?null:farthest.ToString(invariant)};
        log.Write("debug","protocol.replication","reliable.gap.dropped","Reliable groups after a gap (or forgotten old ones) were dropped; the cumulative ACK asks for the missing one.",fields);
        // One warning per gap: until the receive position moves again.
        if(ahead!=0&&(!gapWarned||gapWarnedAt!=reached))
        {
            gapWarned=true;gapWarnedAt=reached;
            log.Write("warning","protocol.replication","reliable.gap","A reliable group is missing; later groups wait for its retransmission.",fields);
        }
    }
    /// <summary>Rule 14: letters for the application need an application.</summary>
    private void RequireApplication(int applicationLetters)
    {
        if(applicationLetters>0&&application is null)throw new NotSupportedException("unsupported-letter-type");
    }
    /// <summary>Rule 15: the MTU the application is told.</summary>
    private ushort? AgreedMtu(List<Group> accepted)
    {
        var agreed=EstablishedMtu;
        foreach(var group in accepted)
            foreach(var command in group.Commands)
                if(command.Type==(byte)EdServerBuiltInLetter.MtuReply&&command.Mtu is {} size)agreed=size;
        return agreed;
    }
    /// <summary>K1: the route answers of the accepted groups, by the letter they answer.</summary>
    private Dictionary<Command,byte[]> ResolveRoutes(List<Group> accepted)
    {
        var answers=new Dictionary<Command,byte[]>();
        foreach(var group in accepted)
            foreach(var command in group.Commands)
            {
                if(command.Route is not {IsRequest:true} route)continue;
                var endpoint=resolveRoute?.Invoke(route.MachineRunId);
                OfflineDiagnostics.Current?.Write("debug","protocol.route","route.lookup","Native route request resolved against the private instance directory.",
                    new Dictionary<string,string?>{["requestedMachine"]=route.MachineRunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["available"]=endpoint.HasValue.ToString()});
                if(endpoint is {} known)answers[command]=EdServerRouteMessageCodec.EncodeIp4Update(route.MachineRunId,known);
            }
        return answers;
    }
    /// <summary>K3: the answer to one MTU test.</summary>
    private static byte[] MtuAnswer(ushort mtu)
    {
        var letter=new byte[4];var at=0;
        EdServerControlMessageCodec.WriteLetterType(letter,ref at,(byte)EdServerBuiltInLetter.MtuReply,OutgoingTypeBits);
        EdServerMtuMessageCodec.WriteReply(letter,ref at,mtu);
        return letter;
    }
    /// <summary>K1 and K2: the control answers to one letter of an accepted group, in order (none, one or two).</summary>
    private List<byte[]> ControlRepliesFor(Command command,Dictionary<Command,byte[]> routeReplies)
    {
        var answers=new List<byte[]>();
        if(routeReplies.TryGetValue(command,out var route))answers.Add(route);
        if(command.Type==(byte)EdServerBuiltInLetter.IdAllocationRequest)
        {
            var block=allocator.AllocateBlock(launchId);
            InitialObjectIdBase??=block.Base;
            answers.Add(EdServerControlMessageCodec.EncodeAllocatedIdLetter(block.Base,OutgoingTypeBits));
        }
        return answers;
    }
    /// <summary>Rule 20.</summary>
    private void AcceptAcknowledgement(Packet packet)
    {
        if(packet.Ack is {} ack&&!outbox!.TryAcknowledge(ack))throw new InvalidDataException("ack-rejected");
    }
    /// <summary>Rule 23: the recorded replies of the duplicate groups.</summary>
    private static void ReplayDuplicates(List<Replay> duplicates,List<byte[]> replies)
    {
        foreach(var duplicate in duplicates)
            foreach(var reply in duplicate.Replies)replies.Add(reply.ToArray());
    }
    /// <summary>Rule 24 without the record: what an accepted group changes in the session.</summary>
    private void CommitGroup(Group group)
    {
        foreach(var command in group.Commands)
        {
            if(command.Type==(byte)EdServerBuiltInLetter.MtuReply&&command.Mtu is {} size)EstablishedMtu=size;
            if(command.Route is not null)AcceptedRoutes++;
        }
        receivedSequence=group.Sequence;
    }
    /// <summary>Rule 27 and C7: the ACK letter for the receive position.</summary>
    private byte[] AckLetter()
    {
        return EdServerControlMessageCodec.EncodeAckLetter(new(receivedSequence,0,AdvertisedAllowance),OutgoingTypeBits);
    }
    /// <summary>Rule 41: the failures a datagram is refused with (anything else escapes).</summary>
    private static bool IsPacketFailure(Exception error)
    {
        return error is NotSupportedException or InvalidDataException or ArgumentException or InvalidOperationException;
    }
    /// <summary>Rule 41: counts and labels a failure, closes the session where the rule says so; true when the breaker may count it.</summary>
    private bool RecordFailure(Exception error)
    {
        if(error is NotSupportedException)
        {
            UnsupportedLetters++;LastControlFailure=Label(error);LogFailure(error);
            if(error is EdServerRouteSchemaException schema)RouteSchemaFailure=new{schema.Kind,schema.NameBytes,schema.Depth};
            return true;
        }
        if(error is InvalidDataException or ArgumentException)
        {
            ControlErrors++;LastControlFailure=Label(error);LogFailure(error);
            return true;
        }
        // What is left is a state the transport cannot go on from: the stream ended or the spool is full.
        ControlErrors++;
        LastControlFailure=error.Message=="reply-spool-capacity"?"reply-spool-capacity":"control-commit-failed";
        LogFailure(error);
        Revoke();
        return false;
    }
    /// <summary>Rule 43: the failure count and the list of recent datagrams.</summary>
    private void RecordPacket(int bytes)
    {
        if(LastControlFailure.Length!=0)CountFailure(LastControlFailure);
        recentControls.Enqueue(new{bytes,outcome=LastControlFailure.Length==0?"accepted":LastControlFailure,reliableDistance=LastReliableDistance,
            mtu=LastMtuReplyCandidate,tags=currentTags.ToArray()});
        while(recentControls.Count>24)recentControls.Dequeue();
    }
    /// <summary>Rule 4 and C8: something was sent.</summary>
    private void MarkOutput(int letters)
    {
        if(letters!=0)lastOutputTimestamp=clock.GetTimestamp();
    }

    internal IReadOnlyList<byte[]> ClaimDueRetransmissions()
    {
        if(!TransportOpen())return [];
        try
        {
            var replies = new List<byte[]>();
            if(worker is not null){HarvestWork(replies);if(Closed){foreach(var reply in replies)CryptographicOperations.ZeroMemory(reply);return [];}}
            ClaimTransport(replies);
            if(application is not null&&State==EdServerHandshakeState.Established)
            {
                // The controller's timer letters are application state. Without a worker: read here, as ever. With one: only while it is
                // idle (then nothing else touches the application); while work is pending they wait behind it, so the order is kept and
                // the poll never waits for application work.
                var now=NowMilliseconds();
                if(worker is null)QueueServerLetters(application.TakeDueControllerLetters(now));
                else if(worker.TryRunIdle(app=>app.TakeDueControllerLetters(now),out var due))QueueServerLetters(due);
            }
            DrainDeferredReplies(replies);
            KeepAlive(replies);
            return replies;
        }
        catch (InvalidOperationException error){return CloseOnDeliveryFailure(error);}
    }
    /// <summary>C1.</summary>
    private bool TransportOpen()
    {
        return !Closed&&outbox is not null;
    }
    /// <summary>C3 and C4: the probe, then the letters that are due again.</summary>
    private void ClaimTransport(List<byte[]> replies)
    {
        replies.AddRange(InitialMtuProbe());
        var due=outbox!.ClaimDueRetransmissions();
        try{foreach(var snapshot in due)replies.Add(EncodeTransmission(snapshot));}
        finally{foreach(var snapshot in due)snapshot.Dispose();}
    }
    /// <summary>C7 and C8.</summary>
    private void KeepAlive(List<byte[]> replies)
    {
        // An idle connection still says something once a second, as the game's own transport does; the letter uses no sequence.
        if(replies.Count==0&&application is not null&&State==EdServerHandshakeState.Established
            &&clock.GetElapsedTime(lastOutputTimestamp)>=TimeSpan.FromSeconds(1))
        {
            replies.Add(AckLetter());HeartbeatPackets++;
        }
        MarkOutput(replies.Count);
    }
    /// <summary>C9.</summary>
    private IReadOnlyList<byte[]> CloseOnDeliveryFailure(InvalidOperationException error)
    {
        ControlErrors++;
        LastControlFailure="reliable-delivery-"+outbox!.State;
        LogFailure(error);
        Revoke();
        return [];
    }
    private long NowMilliseconds()=>(long)clock.GetElapsedTime(0).TotalMilliseconds;
    private ApplicationWork PrepareApplication(LocalApplicationCommand[] commands,Packet packet,ulong? clientBase,ushort? mtu,
        EdServerNetworkTime received,EdServerNetworkTime sent,ulong? selectedSystemAddress,long now,int letterBytes,bool unreliableOnly)
    {
        if(commands.Length==0)return new(null,null,null,false);
        if(worker is null)return new(null,null,application!.Prepare(commands,clientBase,mtu,received,sent,selectedSystemAddress,now),false);
        // A packet of unreliable letters only queues like any other (processed late but processed, as the base does). Only when the
        // role's queue is nearly full is it shed instead: from 75 % of the bound until the queue is back under 50 %. An unreliable letter
        // may be lost by definition, and a very long stall must not fill the bounded queue with them and close the session (measured
        // rates: spec step log 9.8; a 60 s stall queues about 50). Reliable groups are never shed.
        if(unreliableOnly)
        {
            var pending=worker.Outstanding;var bound=worker.Settings.MaximumPendingItems;
            if(sheddingUnreliable){if(pending<bound/2)sheddingUnreliable=false;}
            else if(pending>=bound*3/4)sheddingUnreliable=true;
        }
        if(unreliableOnly&&sheddingUnreliable)
        {
            ShedUnreliablePackets++;
            if(ShedUnreliablePackets is 1 or 10 or 100||ShedUnreliablePackets%1000==0)
                OfflineDiagnostics.Current?.Write("warning","protocol.replication","work.unreliable.shed","Unreliable application letters are shed: the role's work queue is above its high-water mark.",
                    new Dictionary<string,string?>{["sessionRole"]=roleName,["packets"]=ShedUnreliablePackets.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["letters"]=commands.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["pendingWork"]=worker.Outstanding.ToString(System.Globalization.CultureInfo.InvariantCulture)});
            return new(null,null,null,false);
        }
        // Bounded queue (spec 3.4.6): the existing reply-spool rule, the session closes; nothing is dropped silently.
        if(!worker.CanAccept(letterBytes))throw new InvalidOperationException("reply-spool-capacity");
        // Inputs are captured here, at enqueue time (spec 3.4.3). The item owns the packet's command objects: it may outlive the packet.
        var work=worker.Enqueue(new(){Generation=worker.Generation,Commands=commands,Owned=packet.OwnedApplications.ToArray(),ClientBase=clientBase,Mtu=mtu,
            ReceivedTime=received,SentTime=sent,SelectedSystem=selectedSystemAddress,NowMilliseconds=now,Bytes=letterBytes,UnreliableOnly=unreliableOnly});
        packet.OwnedApplications.Clear();
        // Never inline behind pending work: later packets queue behind it, so the order of a role's calls is kept.
        if(!worker.IsAlone(work))return new(worker,work,null,true);
        switch(worker.WaitInline(work))
        {
            case LocalSessionWorker.InlineResult.Prepared:return new(worker,work,work.Plan,false);
            case LocalSessionWorker.InlineResult.Failed:
                if(work.CommandsReturned)foreach(var command in work.Owned)command.Dispose();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(work.Error!).Throw();throw work.Error!;
            default:return new(worker,work,null,true);
        }
    }
    /// <summary>
    /// Collects deferred work that finished, in the order it was accepted (transport thread only): its reliable emissions join the reply
    /// spool behind everything already queued, its unreliable ones are added to <paramref name="replies"/>. A failed item is recorded like
    /// a whole-group failure, except that its groups were already acknowledged (spec 3.3): no reply, no retransmission.
    /// </summary>
    private void HarvestWork(List<byte[]> replies)
    {
        if(worker is null||Closed)return;
        if(worker.Faulted)
        {
            ControlErrors++;LastControlFailure=LastDeferredFailure="control-commit-failed";CountFailure(LastControlFailure);
            LogFailure(new InvalidOperationException("The application restart after a transport restart failed."));Revoke();return;
        }
        var staged=false;
        while(!Closed&&worker.TryTakeCompleted(out var work))
        {
            try
            {
                if(work.Error is InvalidOperationException stale)throw stale;
                if(work.Error is {} failure)RecordDeferredFailure(work,failure);
                else{StageDeferredWork(work,replies);staged=true;}
            }
            catch(InvalidOperationException error)
            {
                // As on the synchronous path: a spool that cannot take the replies, or a stale commit, closes the session.
                ControlErrors++;LastControlFailure=LastDeferredFailure=error.Message=="reply-spool-capacity"?"reply-spool-capacity":"control-commit-failed";
                CountFailure(LastControlFailure);LogFailure(error);Revoke();
            }
            catch(Exception error)when(error is not OutOfMemoryException){RecordDeferredFailure(work,error);}
            finally{worker.Release(work);}
        }
        // Late replies leave at once, before the caller looks at the packet in hand (its ACK may already name them in a replay) and
        // before any letter queued after them. Only when something was staged: otherwise the spool is drained where it always was.
        if(!staged||Closed)return;
        try{DrainDeferredReplies(replies);}
        catch(InvalidOperationException error)
        {
            ControlErrors++;LastControlFailure=LastDeferredFailure="control-commit-failed";CountFailure(LastControlFailure);LogFailure(error);Revoke();
        }
    }
    private void CountFailure(string label)
    {
        if(controlFailureCounts.Count<64||controlFailureCounts.ContainsKey(label))controlFailureCounts[label]=controlFailureCounts.GetValueOrDefault(label)+1;
    }
    private void RecordDeferredFailure(LocalSessionWork work,Exception error)
    {
        if(error is NotSupportedException)UnsupportedLetters++;else ControlErrors++;
        DeferredFailures++;LastControlFailure=LastDeferredFailure=Label(error);CountFailure(LastDeferredFailure);
        var methods=new List<string>();
        foreach(var app in work.Commands)methods.Add(MethodTag(app));
        var invariant=System.Globalization.CultureInfo.InvariantCulture;
        OfflineDiagnostics.Current?.Write("error","protocol.replication","replication.deferred.failed",
            "Application work failed after its reliable group was acknowledged: the group has no reply and the client will not retransmit it.",
            new Dictionary<string,string?>{["sessionRole"]=roleName,["failure"]=LastDeferredFailure,["methods"]=string.Join(",",methods),
                ["attempts"]=work.Attempts.ToString(invariant),["queueMs"]=work.QueueMilliseconds.ToString("0.###",invariant),
                ["workMs"]=work.WorkMilliseconds.ToString("0.###",invariant),["state"]=StateSummary},error);
    }
    /// <summary>Encodes, fragments and spools one finished work item's emissions exactly as Receive does for an inline plan: fragment
    /// sequences in plan order, letters in the order of their owning commands, all or nothing.</summary>
    private void StageDeferredWork(LocalSessionWork work,List<byte[]> replies)
    {
        var stage=(DeferredStage)work.Stage!;var emissions=work.Emissions!;var limit=outbox!.FrameBudget.MaximumLetterPayloadBytes;
        var encoded=new Dictionary<int,IReadOnlyList<byte[]>>();var nextFragmentSequence=fragmentSequence;
        var frames=new List<DeferredReply>();var direct=new List<(byte[] Wire,Replay? Owner)>();
        try
        {
            for(var index=0;index<emissions.Count;index++)
            {
                var emission=emissions[index];if(!emission.Reliable)continue;
                if(emission.Payload.Length<=limit)encoded.Add(index,[emission.Payload.ToArray()]);
                else
                {
                    encoded.Add(index,EdServerFragmentCodec.EncodeReliable(emission.Payload,nextFragmentSequence,limit,OutgoingTypeBits));
                    nextFragmentSequence=unchecked((ushort)(nextFragmentSequence+1));
                }
            }
            void Add(int index,Replay? owner,bool cache)
            {
                if(emissions[index].Reliable)foreach(var frame in encoded[index])frames.Add(new(frame.ToArray(),owner));
                else direct.Add((emissions[index].Payload.ToArray(),cache?owner:null));
            }
            foreach(var (app,owner) in stage.Owners)
                for(var index=0;index<emissions.Count;index++)if(ReferenceEquals(emissions[index].Owner,app))Add(index,owner,true);
            for(var index=0;index<emissions.Count;index++)if(stage.Unreliable.Contains(emissions[index].Owner))Add(index,null,false);
            foreach(var frame in frames)
                if(frame.Payload.Length is 0||frame.Payload.Length>limit)throw new InvalidDataException("Invalid deferred reliable frame size.");
            if(frames.Count>MaximumQueuedReplies-deferredReplies.Count||frames.Sum(frame=>frame.Payload.Length)>MaximumQueuedReplyBytes-deferredReplyBytes)
                throw new InvalidOperationException("reply-spool-capacity");
            foreach(var frame in frames){deferredReplies.Enqueue(frame);deferredReplyBytes+=frame.Payload.Length;}
            frames.Clear();fragmentSequence=nextFragmentSequence;
            foreach(var (wire,owner) in direct){replies.Add(wire);owner?.CacheReply(wire);}
            direct.Clear();
        }
        finally
        {
            foreach(var frame in frames)CryptographicOperations.ZeroMemory(frame.Payload);
            foreach(var (wire,_) in direct)CryptographicOperations.ZeroMemory(wire);
            foreach(var list in encoded.Values)foreach(var bytes in list)CryptographicOperations.ZeroMemory(bytes);
        }
    }
    /// <summary>Server-initiated reliable letters (the controller's deferred first state, LocalReplicationApplication.TakeDueControllerLetters):
    /// spooled behind any queued replies with no owning inbound group (no replay caches them), fragmented like Receive's emissions.
    /// The letters are consumed (zeroed).</summary>
    private void QueueServerLetters(IReadOnlyList<byte[]> letters)
    {
        var frames=new List<byte[]>();
        try
        {
            foreach(var letter in letters)
                if(letter.Length<=outbox!.FrameBudget.MaximumLetterPayloadBytes)frames.Add(letter.ToArray());
                else
                {
                    frames.AddRange(EdServerFragmentCodec.EncodeReliable(letter,fragmentSequence,outbox.FrameBudget.MaximumLetterPayloadBytes,OutgoingTypeBits));
                    fragmentSequence=unchecked((ushort)(fragmentSequence+1));
                }
            if(frames.Count>MaximumQueuedReplies-deferredReplies.Count||frames.Sum(frame=>frame.Length)>MaximumQueuedReplyBytes-deferredReplyBytes)
                throw new InvalidOperationException("reply-spool-capacity");
            foreach(var frame in frames){deferredReplies.Enqueue(new(frame,null));deferredReplyBytes+=frame.Length;}
            frames.Clear();
        }
        finally{foreach(var frame in frames)CryptographicOperations.ZeroMemory(frame);foreach(var letter in letters)CryptographicOperations.ZeroMemory(letter);}
    }
    private void LogFailure(Exception error,[System.Runtime.CompilerServices.CallerFilePath]string file="",
        [System.Runtime.CompilerServices.CallerLineNumber]int line=0,[System.Runtime.CompilerServices.CallerMemberName]string member="")
    {
        OfflineDiagnostics.Current?.Write("error","protocol.replication","replication.rejected",LastControlFailure,
            new Dictionary<string,string?>{["sessionRole"]=roleName,["state"]=StateSummary,["reliableDistance"]=LastReliableDistance.ToString(),
                ["pendingReliable"]=PendingReliable.ToString()},error,file,line,member);
    }
    private IReadOnlyList<byte[]> InitialMtuProbe()
    {
        if(!initiateMtuProbe||State!=EdServerHandshakeState.Established||EstablishedMtu is not null||mtuProbeAttempts>=MaximumMtuProbes)return [];
        if(mtuProbeAttempts!=0&&clock.GetElapsedTime(lastMtuProbe)<TimeSpan.FromSeconds(1))return [];
        // Type, size and count take six bytes; the padding fills the letter so that its datagram is exactly the size asked about.
        var probe=new byte[ProbedMtu-10];var at=0;
        EdServerControlMessageCodec.WriteLetterType(probe,ref at,(byte)EdServerBuiltInLetter.MtuTest,OutgoingTypeBits);
        EdServerMtuMessageCodec.WriteTest(probe,ref at,ProbedMtu,new byte[probe.Length-6]);
        mtuProbeAttempts++;lastMtuProbe=clock.GetTimestamp();
        return [probe];
    }
    private IReadOnlyList<byte[]> ReceiveSync(EdServerSyncMessage sync)
    {
        var hard=sync.Acknowledgement==0;
        if(machine is {} current)
        {
            if(hard&&sync.Sequence!=current.RemoteSequence&&current.State is EdServerHandshakeState.Established or EdServerHandshakeState.AwaitingAcknowledgement)
                return RestartTransport(sync);
            return current.ReceiveSync(sync) is {} again?[EdServerControlMessageCodec.EncodeSyncLetter(again)]:[];
        }
        if(!hard)throw new InvalidDataException("first-sync-is-not-hard");
        // The seed is drawn once the SYNC is known to be hard and before the machine judges it: a refused SYNC has spent it.
        var seed=NextSequenceSeed();
        var address=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(remote.Address.GetAddressBytes());
        var fresh=new EdServerHandshakeMachine(sync with
        {
            IsClient=false,LetterTypeBits=OutgoingTypeBits,CompressionVersion=0,LengthDelimited=false,AlignmentMode=0,
            EncryptedKeyBytes=ReadOnlyMemory<byte>.Empty,NameBytes=System.Text.Encoding.ASCII.GetBytes("DangerouslyOffline"),
            ObservedAddress=address,ObservedPort=(ushort)remote.Port,
        },seed);
        var answer=fresh.ReceiveSync(sync);
        var stream=NewOutbox(fresh.LocalSequence);
        machine=fresh;receivedSequence=fresh.RemoteSequence;outbox=stream;
        return answer is null?[]:[EdServerControlMessageCodec.EncodeSyncLetter(answer)];
    }
    /// <summary>Z2: the outbox of a new transport.</summary>
    private EdServerReliableOutbox NewOutbox(ushort localSequence)
    {
        // One retry a second for a minute: the game's callbacks can be seconds apart while its window has no focus.
        return new(localSequence,new(ProbedMtu,4),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(60),60,clock);
    }
    private IReadOnlyList<byte[]> RestartTransport(EdServerSyncMessage sync)
    {
        var (next,reply)=BeginRestart(sync);
        LocalReplicationApplication? nextApplication=null;
        EdServerReliableOutbox? nextOutbox=null;
        // With a worker that has work pending, the application cannot be replaced here (it is running): the generation ends now and the
        // worker replaces it after the running item (LocalSessionWorker.EnqueueRestart). Idle or without a worker: here, as ever.
        var busy=worker is {IsIdle:false};var current=worker is null?application:worker.Application;
        NativeObjectIdBlock freshBlock=default;
        try
        {
            if(busy)freshBlock=ManagementBlock();
            else nextApplication=current?.Restart(ManagementBlock());
            nextOutbox=NewOutbox(next.LocalSequence);
        }
        catch
        {
            nextApplication?.Dispose();
            nextOutbox?.Dispose();
            CryptographicOperations.ZeroMemory(reply);
            throw;
        }
        DropTransport();
        if(!busy)current?.Dispose();
        ClearDeferredReplies();
        ResetPoison();
        AdoptTransport(next,nextOutbox);
        if(worker is null)application=nextApplication;
        else if(busy)worker.EnqueueRestart(freshBlock);
        else{worker.ResetIdle(nextApplication!);application=nextApplication;}
        fragments.Dispose();fragments=new(()=>(long)clock.GetElapsedTime(0).TotalMilliseconds);fragmentSequence=0;
        return[reply];
    }
    /// <summary>T1 to T3: the seed, the restarted machine and the SYNC that answers the client.</summary>
    private (EdServerHandshakeMachine Next,byte[] Reply) BeginRestart(EdServerSyncMessage sync)
    {
        var old=outbox!;var acknowledged=old.LastAcknowledgedSequence;var sentSpan=Distance(acknowledged,old.LastSentSequence);
        ushort seed;
        while(true)
        {
            // The first sequence of the new stream stays 32 steps clear of everything the old stream sent, on both sides.
            seed=NextSequenceSeed();
            var first=EdServerHandshakeMachine.Next(seed);
            if(Distance(acknowledged,first)>sentSpan+32&&Distance(first,acknowledged)>32)break;
        }
        var next=machine!.CreateRestart(sync,seed);
        return (next,EdServerControlMessageCodec.EncodeSyncLetter(next.PendingSync!));
    }
    /// <summary>T4: the block of a restarted application.</summary>
    private NativeObjectIdBlock ManagementBlock()
    {
        return allocator.AllocateBlock("management-"+launchId);
    }
    /// <summary>T5: the old outbox and the replay records go.</summary>
    private void DropTransport()
    {
        outbox?.Dispose();
        foreach(var record in replays.Values)record.Dispose();
        replays.Clear();replayOrder.Clear();
    }
    /// <summary>T5 and T6: the new machine and outbox take over.</summary>
    private void AdoptTransport(EdServerHandshakeMachine next,EdServerReliableOutbox nextOutbox)
    {
        machine=next;outbox=nextOutbox;
        receivedSequence=next.RemoteSequence;gapWarned=false;
        EstablishedMtu=null;mtuProbeAttempts=0;lastMtuProbe=0;
        TransportRestarts++;
    }
    private bool CanAcceptAck(EdServerAckMessage ack)
    {
        // Table W of the contract: the session's own reading of the window, on the outbox's public numbers.
        if(machine is not {} agreed||ack.Sequence==0||ack.SelectiveMask>1023||ack.Allowance>63)return false;
        if(agreed.State==EdServerHandshakeState.AwaitingAcknowledgement)return ack.Sequence==agreed.LocalSequence&&ack.SelectiveMask==0;
        if(outbox is not {} stream)return false;
        var acknowledged=stream.LastAcknowledgedSequence;var span=Distance(acknowledged,stream.LastSentSequence);
        if(Distance(acknowledged,ack.Sequence)>span)return false;
        for(var bit=0;bit<10;bit++)
        {
            if((ack.SelectiveMask&(1<<bit))==0)continue;
            var named=Distance(acknowledged,SelectiveSequence(ack.Sequence,bit));
            if(named==0||named>span)return false;
        }
        return true;
    }
    private bool CanQueue(int count, EdServerAckMessage? ack)
    {
        if(outbox is not {State:EdServerReliableOutboxState.Active} stream)return false;
        var acknowledged=stream.LastAcknowledgedSequence;var position=ack?.Sequence??acknowledged;
        var waiting=0;
        foreach(var pending in stream.PendingSequences())
        {
            if(ack is {} given)
            {
                if(Distance(acknowledged,pending)<=Distance(acknowledged,given.Sequence))continue;
                var named=false;
                for(var bit=0;bit<10&&!named;bit++)named=(given.SelectiveMask&(1<<bit))!=0&&pending==SelectiveSequence(given.Sequence,bit);
                if(named)continue;
            }
            waiting++;
        }
        // A letter named by the mask leaves the count but not the span: only the cumulative part makes room.
        return waiting+count<=stream.Capacity&&Distance(position,stream.LastSentSequence)+count<=stream.Capacity;
    }
    internal const int MaximumLettersPerDatagram = 512;
    // Policy numbers of this server: the datagram size asked about and offered, the probes per transport, the allowance every ACK
    // of ours states, the groups whose answers are remembered.
    private const ushort ProbedMtu=1360;
    private const int MaximumMtuProbes=5,MaximumReplayRecords=32;
    private const byte AdvertisedAllowance=16;
    /// <summary>The sequence that bit <paramref name="bit"/> of an ACK's selective mask names: two steps and more behind the ACK's own.</summary>
    private static ushort SelectiveSequence(ushort acknowledged,int bit)=>(ushort)((acknowledged-1+bit+2)%ushort.MaxValue+1);
    private Packet Parse(ReadOnlySpan<byte> letters)
    {
        var packet=new Packet();
        try
        {
            var typeBits=IncomingTypeBits;var lengthDelimited=IncomingLengthDelimited;var alignment=IncomingAlignmentMode;
            var alignedCalls=(alignment&2)!=0;
            var end=letters.Length*8;var at=0;var read=0;Group? open=null;
            while(end-at>=typeBits)
            {
                if(at!=0&&EdServerControlMessageCodec.IsZeroPadding(letters,at))break;
                if(read==MaximumLettersPerDatagram)throw new NotSupportedException("control-count-bound");
                read++;
                var start=at;
                var type=EdServerControlMessageCodec.ReadLetterType(letters,ref at,typeBits);
                currentTags.Add(new{type,offset=start});
                ushort counted=type;
                if(seenTypes.Count<32||seenTypes.ContainsKey(counted))seenTypes[counted]=seenTypes.GetValueOrDefault(counted)+1;
                if(type==(byte)EdServerBuiltInLetter.Sync)
                {
                    // A SYNC is a datagram of its own and is read from its first bit again, preamble included.
                    if(start!=0)throw new InvalidDataException("nonzero-terminator");
                    WarnSyncProtocol(letters);
                    at=0;
                    var sync=EdServerControlMessageCodec.ReadSyncLetter(letters,ref at,expectedProtocol);
                    if(sync.AlignmentMode!=0)EdServerLetterFramingCodec.AlignRead(letters,ref at);
                    if(!EdServerControlMessageCodec.IsZeroPadding(letters,at))throw new InvalidDataException("sync-trailing-data");
                    packet.Sync=sync;
                    return packet;
                }
                var frame=EdServerLetterFramingCodec.BeginRead(letters,ref at,type,lengthDelimited,alignment);
                Command? member=null;LocalApplicationCommand? loose=null;
                switch(type)
                {
                    case (byte)EdServerBuiltInLetter.Ack:
                        if(packet.Ack is not null)throw new InvalidDataException("repeated-ack");
                        packet.Ack=EdServerControlMessageCodec.ReadAckBody(letters,ref at);
                        break;
                    case (byte)EdServerBuiltInLetter.Sequence:
                    {
                        if(open is {Commands.Count:0})throw new InvalidDataException("empty-reliable-group");
                        var sequence=EdServerControlMessageCodec.ReadSequenceBody(letters,ref at);
                        foreach(var earlier in packet.Groups)
                            if(earlier.Sequence==sequence)throw new InvalidDataException("repeated-reliable-group");
                        open=new(sequence);packet.Groups.Add(open);
                        break;
                    }
                    case (byte)EdServerBuiltInLetter.MtuTest:
                    {
                        var size=EdServerMtuMessageCodec.ReadTest(letters,ref at).Mtu;
                        ValidateMtu(size);packet.MtuTests.Add(size);
                        break;
                    }
                    case (byte)EdServerBuiltInLetter.MtuReply:
                    {
                        var size=EdServerMtuMessageCodec.ReadReply(letters,ref at);
                        LastMtuReplyCandidate=size;
                        ValidateMtu(size);member=new(type,size);
                        break;
                    }
                    case (byte)EdServerBuiltInLetter.Route:
                        member=new(type,null,EdServerRouteMessageCodec.ReadBody(letters,ref at));
                        break;
                    case (byte)EdServerBuiltInLetter.IdAllocationRequest:
                        member=new(type);
                        break;
                    case (byte)EdServerBuiltInLetter.ReliableFragment:
                    {
                        var fragment=EdServerFragmentCodec.ReadBody(letters,ref at);
                        packet.OwnedFragments.Add(fragment);member=new(type,Fragment:fragment);
                        break;
                    }
                    case 26 or 13 or 14 or 15 or 16 or 32:
                    {
                        var letter=LocalApplicationCommand.Read(type,letters,ref at);
                        packet.OwnedApplications.Add(letter);member=new(type,Application:letter);
                        break;
                    }
                    case 20 or 21 or 22 or 23:
                    {
                        var letter=LocalApplicationCommand.Read(type,letters,ref at,alignedCalls);
                        packet.OwnedApplications.Add(letter);
                        if(letter.Call is {} call)NoteCallShape(type,call,alignedCalls);
                        if(open is null)loose=letter;else member=new(type,Application:letter);
                        break;
                    }
                    case 19 or 18 or 33:
                    {
                        var letter=LocalApplicationCommand.Read(type,letters,ref at);
                        packet.OwnedApplications.Add(letter);
                        if(type!=19&&letter.State is {} state)NoteStateShape(type,state);
                        if(open is null)loose=letter;else member=new(type,Application:letter);
                        break;
                    }
                    default:throw new NotSupportedException("unsupported-letter-type");
                }
                EdServerLetterFramingCodec.CompleteRead(letters,ref at,frame);
                if(loose is not null)packet.UnreliableApplications.Add(loose);
                else if(member is not null)
                {
                    if(open is null)throw new InvalidDataException("missing-reliable-prefix");
                    open.Commands.Add(member);
                }
            }
            if(open is {Commands.Count:0})throw new InvalidDataException("empty-reliable-group");
            if(!EdServerControlMessageCodec.IsZeroPadding(letters,at))throw new InvalidDataException("truncated-letter-type");
            return packet;
        }
        catch
        {
            packet.Dispose();
            throw;
        }
    }
    /// <summary>A SYNC of another protocol than this server profile is logged before the reader refuses it.</summary>
    private void WarnSyncProtocol(ReadOnlySpan<byte> letters)
    {
        if(letters.Length<4)return;
        var observed=System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(letters[2..]);
        if(observed!=expectedProtocol)OfflineDiagnostics.Current?.Write("warning","protocol.replication","sync.protocol.mismatch",
            "Native SYNC protocol differs from this server profile.",new Dictionary<string,string?>{
                ["expectedProtocol"]=expectedProtocol.ToString(),["observedProtocol"]=observed.ToString()});
    }
    /// <summary>Rule 47: the shape of a call letter.</summary>
    private void NoteCallShape(byte type,EdServerCallEnvelope call,bool alignedCalls)
    {
        var reference=call.ObjectReference;var bits=call.PayloadBits;
        byte? methodIndex=null;string? peerInfoTargetKind=null;uint? method128Scalar=null;
        if(bits>=8&&ApplicationRecognizesController(reference))
        {
            var payload=call.CopyPayload();
            try
            {
                if(payload[0]<LocalReplicationApplication.ControllerRegisteredMethods)
                {
                    methodIndex=payload[0];
                    if(methodIndex==13&&bits==88)
                        peerInfoTargetKind=ApplicationPeerInfoTargetKind(EdServerPeerInfoMessageCodec.ReadRequest(call).MachineReference);
                    else if(methodIndex==128&&bits==40)
                    {
                        var scalar=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(1));
                        if(scalar<=byte.MaxValue)method128Scalar=scalar;
                    }
                }
            }
            finally{CryptographicOperations.ZeroMemory(payload);}
        }
        object shape=new{letterType=type,payloadBits=bits,flag=call.Flag,alignedValues=alignedCalls,
            referenceKind=ApplicationCallReferenceKind(reference)??"unbound",methodIndex,peerInfoTargetKind,method128Scalar,applicationExecuted=false};
        LastCallEnvelopeShape=shape;
        if(recentCallShapes.Count<32&&!recentCallShapes.Contains(shape))recentCallShapes.Enqueue(shape);
    }
    /// <summary>Rule 47: the shape of a state letter.</summary>
    private void NoteStateShape(byte type,EdServerObjectUpdate state)
    {
        object shape=new{letterType=type,referenceKind=ApplicationCallReferenceKind(state.ObjectReference)??"unbound",state.SecondaryArchive,
            state.ConstructionVersion,state.PayloadBits,BaseSequence=state.PayloadBits>=10?state.BaseSequence:(ushort)0};
        if(objectStateShapes.Count<32&&!objectStateShapes.Contains(shape))objectStateShapes.Add(shape);
    }
    private static void ValidateMtu(ushort value)
    {
        if(value is <576 or >65507)throw new InvalidDataException("invalid-mtu-bound");
    }
    private static byte[] EncodeTransmission(EdServerReliableTransmission transmission)
    {
        var frame=new byte[4+transmission.PayloadLength];var at=0;
        EdServerControlMessageCodec.WriteSequenceLetter(frame,ref at,transmission.Sequence,OutgoingTypeBits);
        transmission.CopyPayloadTo(frame.AsSpan(4));
        return frame;
    }
    // The official server sends many reply letters of one received group behind ONE reliable
    // sequence (24 Call letters in one datagram at an instance change). Our outgoing SYNC
    // advertises AlignmentMode0 without length delimiting, so letters in a group are bit-contiguous.
    internal const int MaximumLettersPerReliableGroup=24;
    /// <summary>Spool-only behaviour (one letter per sequence) for focused window/FIFO tests.</summary>
    internal bool PackReplies{get;set;}=true;
    private void DrainDeferredReplies(List<byte[]> replies)
    {
        var sent=0;var letters=0;
        while(deferredReplies.Count!=0&&CanQueue(1,null))
        {
            var batch=TakePackableBatch();var payload=Concatenate(batch);
            IReadOnlyList<EdServerReliableTransmission> queued;
            try
            {
                if(!outbox!.TryEnqueueBatch(new ReadOnlyMemory<byte>[]{payload},out queued))
                    throw new InvalidOperationException("Deferred reply queue changed after preflight.");
            }
            finally{if(batch.Count>1)CryptographicOperations.ZeroMemory(payload);}
            // The outbox now owns these letters under a sequence: leave the spool before encoding,
            // so a later failure can never re-send them under a second sequence.
            var owner=batch[0].Reply.Owner;
            foreach(var item in batch)
            {deferredReplies.Dequeue();deferredReplyBytes-=item.Reply.Payload.Length;CryptographicOperations.ZeroMemory(item.Reply.Payload);}
            using(var transmission=queued[0]){var wire=EncodeTransmission(transmission);replies.Add(wire);owner?.CacheReply(wire);}
            sent++;letters+=batch.Count;
        }
        if(sent!=0)OfflineDiagnostics.Current?.Write("debug","protocol.replication","reply.spool.drained","Reliable replies advanced through the bounded send window.",
            new Dictionary<string,string?>{["sessionRole"]=roleName,["sent"]=sent.ToString(),["letters"]=letters.ToString(),["queued"]=deferredReplies.Count.ToString(),["pendingReliable"]=PendingReliable.ToString()});
    }
    /// <summary>Head of the spool plus following replies of the SAME received group (so the cached
    /// replay of that group stays exact), while each has a known exact bit length and the packed
    /// letters fit one reliable frame. A letter of unknown length always travels alone.</summary>
    private List<(DeferredReply Reply,int Bits)> TakePackableBatch()
    {
        var budget=outbox!.FrameBudget.MaximumLetterPayloadBytes*8;var batch=new List<(DeferredReply,int)>();var total=0;
        foreach(var reply in deferredReplies)
        {
            var bits=ExactLetterBits(reply.Payload);
            if(batch.Count==0){batch.Add((reply,bits??reply.Payload.Length*8));if(bits is null||!PackReplies)break;total=bits.Value;continue;}
            if(bits is null||!ReferenceEquals(reply.Owner,batch[0].Item1.Owner)||batch.Count>=MaximumLettersPerReliableGroup
                ||(total+bits.Value+7)/8*8>budget)break;
            batch.Add((reply,bits.Value));total+=bits.Value;
        }
        return batch;
    }
    private static byte[] Concatenate(List<(DeferredReply Reply,int Bits)> batch)
    {
        if(batch.Count==1)return batch[0].Reply.Payload;
        var result=new byte[(batch.Sum(item=>item.Bits)+7)/8];var p=0;
        foreach(var (reply,bits) in batch)
            for(var i=0;i<bits;i++,p++)if((reply.Payload[i/8]&(1<<(i%8)))!=0)result[p/8]|=(byte)(1<<(p%8));
        return result;
    }
    /// <summary>Exact bit length of one outgoing letter (16-bit type + body) when its body grammar is
    /// self-delimiting here: Call letters 20..23 and reliable fragments (3). Trailing bits must be zero.</summary>
    internal static int? ExactLetterBits(byte[] payload)
    {
        try
        {
            var p=0;var type=EdServerControlMessageCodec.ReadLetterType(payload,ref p,OutgoingTypeBits);
            if(type is 20 or 21 or 22 or 23){using var call=EdServerCallEnvelopeCodec.ReadBody(payload,ref p,false);}
            else if(type==3){using var fragment=EdServerFragmentCodec.ReadBody(payload,ref p);}
            else return null;
            return EdServerControlMessageCodec.IsZeroPadding(payload,p)&&(payload.Length*8-p)<8?p:null;
        }
        catch(Exception error) when(error is InvalidDataException or ArgumentException){return null;}
    }
    private void ClearDeferredReplies()
    {while(deferredReplies.TryDequeue(out var pending))CryptographicOperations.ZeroMemory(pending.Payload);deferredReplyBytes=0;}
    private static byte[] Identity(Group group)
    {
        // Sequence and letter count, then per letter: type, MTU value, 32 bytes that name its content.
        const int perLetter=35;
        var input=new byte[4+perLetter*group.Commands.Count];
        try
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(input,group.Sequence);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(2),(ushort)group.Commands.Count);
            var at=4;
            foreach(var command in group.Commands)
            {
                input[at]=command.Type;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(at+1),command.Mtu??(ushort)0);
                var content=command.Route?.CopyIdentityDigest()??command.Application?.Identity()??command.Fragment?.CopyIdentityDigest();
                if(content is not null)
                {
                    try{content.AsSpan().CopyTo(input.AsSpan(at+3,32));}
                    finally{CryptographicOperations.ZeroMemory(content);}
                }
                at+=perLetter;
            }
            return SHA256.HashData(input);
        }
        finally{CryptographicOperations.ZeroMemory(input);}
    }
    private void AddReplay(ushort sequence, Replay replay)
    {
        replays.Add(sequence,replay);replayOrder.Enqueue(sequence);
        while(replays.Count>MaximumReplayRecords)
            if(replays.Remove(replayOrder.Dequeue(),out var oldest))oldest.Dispose();
    }
    /// <summary>Closes the session. With a worker the application is closed there: at once when it is idle, else after the running item,
    /// for which only <see cref="Dispose"/> waits (bounded); queued and finished work is dropped and wiped.</summary>
    internal void Revoke()=>Revoke(TimeSpan.Zero);
    private void Revoke(TimeSpan wait) { Closed = true; outbox?.Revoke();if(worker is null)application?.Dispose();else worker.Close(wait);fragments.Dispose();ClearDeferredReplies(); foreach (var replay in replays.Values) replay.Dispose(); replays.Clear(); replayOrder.Clear();ResetPoison(); }
    private bool IsPoisonHead(ushort sequence,byte[] identity)=>poisonIdentity is not null&&poisonRejections>=PoisonGroupThreshold&&poisonSequence==sequence
        &&CryptographicOperations.FixedTimeEquals(poisonIdentity,identity);
    /// <summary>A store that was busy for the bounded wait ("mission-store-busy", "cargo-store-busy", ...) is answered on retransmit: never poison.</summary>
    private static bool IsTransientRejection(Exception error)=>error.Message.EndsWith("-store-busy",StringComparison.Ordinal);
    private void RegisterRejection(ushort sequence,byte[] identity,bool isolatedAttempt,Exception error)
    {
        if(IsTransientRejection(error))return;
        if(poisonIdentity is not null&&poisonSequence==sequence&&CryptographicOperations.FixedTimeEquals(poisonIdentity,identity))poisonRejections++;
        else{ResetPoison();poisonIdentity=identity.ToArray();poisonSequence=sequence;poisonRejections=1;}
        poisonIsolated=isolatedAttempt;
        var reason=LastControlFailure+": "+error.Message;poisonReason=reason.Length>240?reason[..240]:reason;
    }
    private void ResetPoison()
    {
        if(poisonIdentity is not null)CryptographicOperations.ZeroMemory(poisonIdentity);
        poisonIdentity=null;poisonSequence=0;poisonRejections=0;poisonIsolated=false;poisonReason="";
    }
    private void LogPoisonSkip(ushort sequence,IReadOnlyList<Command> commands)
    {
        var methods=new List<string>();
        foreach(var command in commands)if(command.Application is {} app)methods.Add(MethodTag(app));
        OfflineDiagnostics.Current?.Write("error","protocol.replication","replication.poison-group.skipped",
            "A reliable group was rejected by its handlers "+poisonRejections+" times in a row; it is acknowledged without its application letters so the window keeps moving.",
            new Dictionary<string,string?>{["sessionRole"]=application?.RoleName??"unknown",["sequence"]=sequence.ToString(),
                ["rejections"]=poisonRejections.ToString(),["methods"]=string.Join(",",methods),["reason"]=poisonReason});
    }
    /// <summary>"type" or "type:method" of an application letter, for diagnostics only.</summary>
    private static string MethodTag(LocalApplicationCommand letter)
    {
        if(letter.Call is not {PayloadBits:>=8} envelope)return letter.Type.ToString();
        var copy=envelope.CopyPayload();var method=copy[0];
        CryptographicOperations.ZeroMemory(copy);
        return letter.Type+":"+method;
    }
    /// <summary>Sizes of dropped and of large accepted fragment messages (written after the inbox was adopted: once per message event).</summary>
    private void LogFragmentNotices(IReadOnlyList<LocalFragmentInbox.Notice> notices)
    {
        if(notices.Count==0||OfflineDiagnostics.Current is not {} log)return;
        var invariant=System.Globalization.CultureInfo.InvariantCulture;
        foreach(var notice in notices)
        {
            var (level,name,text)=notice.Kind switch
            {
                "dropped"=>("error","replication.fragment.dropped",
                    "A client fragment message was dropped (size bound or a skipped poison group); the reliable group that carries it is admitted and the window keeps moving."),
                "dropped-total"=>("warning","replication.fragment.dropped.total","The last part of a dropped client fragment message arrived: its full wire size."),
                _=>("info","replication.fragment.large","A client fragment message above the outgoing bound was reassembled."),
            };
            log.Write(level,"protocol.replication",name,text,new Dictionary<string,string?>{
                ["sessionRole"]=application?.RoleName??"unknown",["reason"]=notice.Reason.Length==0?null:notice.Reason,
                ["messageSequence"]=notice.MessageSequence.ToString(invariant),["compressed"]=notice.Compressed.ToString(),
                ["parts"]=notice.Parts.ToString(invariant),["lastPart"]=notice.LastPart?.ToString(invariant),["complete"]=notice.Complete.ToString(),
                ["wireBits"]=notice.WireBits.ToString(invariant),["wireBytes"]=((notice.WireBits+7)/8).ToString(invariant),
                ["originalBytes"]=notice.OriginalBytes==0?null:notice.OriginalBytes.ToString(invariant),
                ["refusedPart"]=notice.RefusedPart<0?null:notice.RefusedPart.ToString(invariant),
                ["refusedPartBits"]=notice.RefusedPart<0?null:notice.RefusedBits.ToString(invariant),
                ["boundBytes"]=EdServerFragmentCodec.MaximumIncomingMessageBytes.ToString(invariant)});
        }
    }
    public void Dispose() => Revoke(worker?.Settings.DisposeWait??TimeSpan.Zero);
    private static int Distance(ushort from, ushort to)
    {
        return (to-from+ushort.MaxValue)%ushort.MaxValue;
    }
    private static string Label(Exception error)
    {
        if(error is EdServerRouteSchemaException)return "unsupported-route-schema";
        return error.Message switch
        {
            "Expected a zero SYNC type/preamble."=>"sync-preamble-mismatch",
            "The native SYNC protocol version does not match."=>"sync-protocol-mismatch",
            "The native SYNC key vector exceeds the supported bound."=>"sync-key-bound",
            "The SYNC protocol, peer role or build revisions do not match this local session."=>"sync-peer-version-mismatch",
            "The client advertised a disconnected/error SYNC."=>"client-disconnected-sync",
            "The soft SYNC acknowledgement is outside the outstanding exchange."=>"sync-ack-mismatch",
            "A new hard SYNC after establishment requires the reconnect state machine."=>"reconnect-unimplemented",
            "Native control letter is truncated or has an invalid offset."=>"control-truncated",
            "The native letter body does not match its declared bit length."=>"letter-body-length-mismatch",
            "The native letter trailer is not 0xFADE."=>"letter-trailer-mismatch",
            "Invalid native letter frame boundaries."=>"letter-frame-bounds",
            "Native letter envelope is truncated or has an invalid offset."=>"letter-frame-truncated",
            _=>LabelApplication(error),
        };
    }
    // Mission host failures are business/store outcomes, not framing: label them as such. "mission-store-busy" is the
    // bounded store wait expiring (an HTTP transaction held the store); the group is not ACKed, the session stays open
    // and the client's reliable retransmit of the same sequence is processed normally.
    private static string LabelApplication(Exception error)
    {
        var text=error.Message;
        if(text.StartsWith("controller-secondary-",StringComparison.Ordinal))return text;
        if(text.StartsWith("Mission call rejected: ",StringComparison.Ordinal))return "mission-call-rejected";
        return text is "mission-store-busy" or "initial-ack-mismatch" or "transport-not-established" or "ack-outside-sent-span"
            or "changed-reliable-duplicate" or "receive-window-required" or "mtu-value-mismatch" or "send-window-full" or "ack-rejected"
            or "control-count-bound" or "nonzero-terminator" or "sync-trailing-data" or "repeated-ack" or "unsupported-letter-type"
            or "missing-reliable-prefix" or "truncated-letter-type" or "invalid-mtu-bound" or "empty-reliable-group" or "repeated-reliable-group"
            or "application-closed" or "application-already-started" or "application-transport-not-ready" or "unsupported-application-role"
            or "application-credentials-rejected" or "application-not-started" or "application-session-mismatch" or "controller-ack-mismatch"
            or "controller-salute-mismatch" or "controller-call-mismatch" or "controller-call-unimplemented" or "controller-state-mismatch"
            or "controller-state-unimplemented" or "stored-state-handles-capacity" or "stored-state-keys-capacity" or "stored-state-aliases-capacity"
            or "controller-profile-context-required" or "controller-profile-identity-mismatch" or "native-rep-truncated" or "native-rep-payload-bound"
            ?text:"invalid-control-shape";
    }
    private sealed record Command(byte Type, ushort? Mtu = null, EdServerRouteMetadata? Route = null,LocalApplicationCommand? Application=null,EdServerFragment? Fragment=null);
    private sealed class Group(ushort sequence){internal ushort Sequence{get;}=sequence;internal List<Command> Commands{get;}=[];}
    private sealed class Packet:IDisposable
    {
        internal EdServerSyncMessage? Sync;internal EdServerAckMessage? Ack;internal readonly List<Group> Groups=[];internal readonly List<ushort> MtuTests=[];
        internal readonly List<LocalApplicationCommand> OwnedApplications=[];
        internal readonly List<LocalApplicationCommand> UnreliableApplications=[];
        internal readonly List<EdServerFragment> OwnedFragments=[];
        public void Dispose(){foreach(var app in OwnedApplications)app.Dispose();foreach(var fragment in OwnedFragments)fragment.Dispose();}
    }
    private sealed record DeferredReply(byte[] Payload,Replay? Owner);
    /// <summary>What a deferred work item's emissions belong to: each application command's received group (its replay record), in the
    /// order the inline path emits them, and the packet's unreliable application letters.</summary>
    private sealed record DeferredStage(List<(LocalApplicationCommand Application,Replay Owner)> Owners,LocalApplicationCommand[] Unreliable);
    /// <summary>The application part of one packet between Prepare and its Commit or rollback (disposing rolls back what was not committed
    /// or deferred, like the plan's own Dispose on the synchronous path).</summary>
    private sealed class ApplicationWork(LocalSessionWorker? worker,LocalSessionWork? work,LocalReplicationApplication.Plan? plan,bool deferred):IDisposable
    {
        internal LocalReplicationApplication.Plan? Plan=>plan;
        internal bool Deferred=>deferred;
        internal void Commit(){if(work is null)plan?.Commit();else if(!deferred)worker!.CommitInline(work);}
        internal void Defer(DeferredStage stage){work!.Stage=stage;worker!.Defer(work);}
        public void Dispose()
        {
            if(work is null){plan?.Dispose();return;}
            worker!.Settle(work);
            // An item that ended here (inline) hands the packet's commands back: disposed now, at the end of the packet, as without a worker.
            if(work.CommandsReturned)foreach(var command in work.Owned)command.Dispose();
        }
    }
    private sealed class Replay(byte[] identity,List<byte[]> replies):IDisposable
    {
        internal byte[] Identity{get;}=identity;
        internal List<byte[]> Replies{get;}=replies;
        private bool disposed;
        internal void CacheReply(byte[] wire){if(!disposed)Replies.Add(wire.ToArray());}
        public void Dispose(){if(disposed)return;disposed=true;CryptographicOperations.ZeroMemory(Identity);foreach(var reply in Replies)CryptographicOperations.ZeroMemory(reply);Replies.Clear();}
    }
}
