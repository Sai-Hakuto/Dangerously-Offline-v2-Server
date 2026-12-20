namespace DangerouslyOffline.NativeFormat.Replication;

public enum EdServerSessionPeerState { None = 0, Requested = 1, AwaitingJoined = 2, Joined = 3 }

/// <summary>The session that exists on this side: its number, this machine, its block and what its letters say.</summary>
public sealed record EdServerLocalSessionDefinition(ulong SessionId, ulong LocalMachineRunId,
    ulong InitialObjectIdBase, IReadOnlyList<ulong> MemberMachineRunIds,
    IReadOnlyList<ulong> FirstObjectIds, IReadOnlyList<ulong> SecondObjectIds);

/// <summary>A machine that may take part, with the object block it must announce.</summary>
public readonly record struct EdServerSessionPeerDefinition(ulong MachineRunId, ulong InitialObjectIdBase);

public abstract record EdServerSessionOutbound(ulong DestinationMachineRunId)
{
    public abstract EdServerSessionLetter Letter { get; }
}

public sealed record EdServerSessionRequestOutbound(ulong DestinationMachineRunId, EdServerSessionRequest Message)
    : EdServerSessionOutbound(DestinationMachineRunId)
{
    public override EdServerSessionLetter Letter => EdServerSessionLetter.Request;
}

public sealed record EdServerSessionMembersOutbound(ulong DestinationMachineRunId, EdServerSessionMembers Message)
    : EdServerSessionOutbound(DestinationMachineRunId)
{
    public override EdServerSessionLetter Letter => EdServerSessionLetter.Members;
}

public sealed record EdServerSessionJoinedOutbound(ulong DestinationMachineRunId, EdServerSessionJoined Message)
    : EdServerSessionOutbound(DestinationMachineRunId)
{
    public override EdServerSessionLetter Letter => EdServerSessionLetter.Joined;
}

public sealed record EdServerSessionNegotiationResult(EdServerSessionPeerState State, bool StateChanged,
    bool IsDuplicate, IReadOnlyList<EdServerSessionOutbound> Outbound);

/// <summary>
/// How far the exchange of the three session letters (request 13, members 14, joined 15) has come with each peer
/// of one session that already exists on this side, and which letters to answer with. Who may take part and with
/// which object block is fixed by the caller up front. It reads no bytes and sends nothing. In the game executable
/// the four handlers of this exchange are at 0x64BDC0, 0x65BA80, 0x65C2C0 and 0x65BF60.
/// Contract: docs/contracts/protocol/EdServerSessionNegotiationMachine.md.
/// </summary>
public sealed class EdServerSessionNegotiationMachine
{
    public const int DefaultMaximumPeers = 64;
    public const int HardMaximumPeers = 1024;

    private const string BadId = "Session, machine and object references must be nonzero 48-bit IDs.";

    private readonly Lock gate = new();
    private readonly int objectReferenceBound;
    // The local machine and every authorised peer: the only numbers a member list may name.
    private readonly HashSet<ulong> allowedMachines;
    private readonly Dictionary<ulong, Peer> peers;
    // The three letters this side sends. They never change, so every answer hands out the same ones.
    private readonly EdServerSessionRequest localRequest;
    private readonly EdServerSessionMembers localMembers;
    private readonly EdServerSessionJoined localJoined;

    public ulong SessionId { get; }

    public ulong LocalMachineRunId { get; }

    public bool WorldReady => false;

    public int PeerCount => peers.Count;

    public EdServerSessionNegotiationMachine(EdServerLocalSessionDefinition existingLocalSession,
        IReadOnlyList<EdServerSessionPeerDefinition> authorizedPeers,
        int maximumPeers = DefaultMaximumPeers,
        int maximumObjectReferences = EdServerSessionMessageCodec.DefaultMaximumCollectionCount)
    {
        ArgumentNullException.ThrowIfNull(existingLocalSession);
        ArgumentNullException.ThrowIfNull(authorizedPeers);
        if (maximumPeers < 1 || maximumPeers > HardMaximumPeers)
            throw new ArgumentOutOfRangeException(nameof(maximumPeers));
        if (maximumObjectReferences < 0 || maximumObjectReferences > EdServerSessionMessageCodec.HardMaximumCollectionCount)
            throw new ArgumentOutOfRangeException(nameof(maximumObjectReferences));
        var peerCount = authorizedPeers.Count;
        if (peerCount > maximumPeers) throw new ArgumentOutOfRangeException(nameof(authorizedPeers));

        var session = existingLocalSession.SessionId;
        var localMachine = existingLocalSession.LocalMachineRunId;
        var localBase = existingLocalSession.InitialObjectIdBase;
        RequireId(session);
        RequireId(localMachine);
        RequireBlockBase(localBase);

        var machines = new HashSet<ulong>(peerCount + 1) { localMachine };
        var bases = new HashSet<ulong>(peerCount + 1) { localBase };
        var table = new Dictionary<ulong, Peer>(peerCount);
        for (var i = 0; i < peerCount; i++)
        {
            var peer = authorizedPeers[i];
            RequireId(peer.MachineRunId);
            RequireBlockBase(peer.InitialObjectIdBase);
            if (machines.Contains(peer.MachineRunId) || bases.Contains(peer.InitialObjectIdBase))
                throw new ArgumentException("Local peer IDs and allocated blocks must be distinct.", nameof(authorizedPeers));
            machines.Add(peer.MachineRunId);
            bases.Add(peer.InitialObjectIdBase);
            table.Add(peer.MachineRunId, new Peer(peer.InitialObjectIdBase));
        }

        var members = CopyMemberList(existingLocalSession.MemberMachineRunIds, machines);
        if (Array.IndexOf(members, localMachine) < 0)
            throw new ArgumentException("The existing session must contain its local machine.", nameof(existingLocalSession));
        var (first, second) = CopyObjectSets(existingLocalSession.FirstObjectIds, existingLocalSession.SecondObjectIds,
            maximumObjectReferences);

        SessionId = session;
        LocalMachineRunId = localMachine;
        objectReferenceBound = maximumObjectReferences;
        allowedMachines = machines;
        peers = table;
        localRequest = new EdServerSessionRequest(session, localBase);
        localMembers = new EdServerSessionMembers(session, localBase, Array.AsReadOnly(members));
        localJoined = new EdServerSessionJoined(session, Array.AsReadOnly(first), Array.AsReadOnly(second));
    }

    // A fork: the fixed parts are shared (nothing ever changes them), every peer gets a record of its own.
    private EdServerSessionNegotiationMachine(EdServerSessionNegotiationMachine origin)
    {
        SessionId = origin.SessionId;
        LocalMachineRunId = origin.LocalMachineRunId;
        objectReferenceBound = origin.objectReferenceBound;
        allowedMachines = origin.allowedMachines;
        localRequest = origin.localRequest;
        localMembers = origin.localMembers;
        localJoined = origin.localJoined;
        peers = new Dictionary<ulong, Peer>(origin.peers.Count);
        foreach (var (machine, peer) in origin.peers) peers.Add(machine, peer.Copy());
    }

    public EdServerSessionPeerState GetPeerState(ulong machineRunId)
    {
        lock (gate) return Authorised(machineRunId).State;
    }

    /// <summary>
    /// An independent machine in the same position. The owner tries the letters of one datagram on a fork and
    /// keeps it only when all of them were accepted.
    /// </summary>
    public EdServerSessionNegotiationMachine Fork()
    {
        lock (gate) return new EdServerSessionNegotiationMachine(this);
    }

    /// <summary>This side asks to enter: the request goes out, and goes out again while no answer has come.</summary>
    public EdServerSessionNegotiationResult BeginJoin(ulong machineRunId)
    {
        lock (gate)
        {
            var peer = Authorised(machineRunId);
            switch (peer.State)
            {
                case EdServerSessionPeerState.None:
                    peer.State = EdServerSessionPeerState.Requested;
                    return Answer(peer, changed: true, duplicate: false,
                        new EdServerSessionRequestOutbound(machineRunId, localRequest));
                case EdServerSessionPeerState.Requested:
                    return Answer(peer, changed: false, duplicate: true,
                        new EdServerSessionRequestOutbound(machineRunId, localRequest));
                default:
                    return Answer(peer, changed: false, duplicate: true);
            }
        }
    }

    public EdServerSessionNegotiationResult ReceiveRequest(ulong senderMachineRunId, EdServerSessionRequest message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (gate)
        {
            var peer = Authorised(senderMachineRunId);
            RequireThisSession(message.SessionId, message.InitialObjectIdBase, peer.BlockBase);
            // Once the answer went out, a repeated request is not answered again.
            if (peer.State is EdServerSessionPeerState.AwaitingJoined or EdServerSessionPeerState.Joined)
                return Answer(peer, changed: false, duplicate: true);
            peer.State = EdServerSessionPeerState.AwaitingJoined;
            return Answer(peer, changed: true, duplicate: false,
                new EdServerSessionMembersOutbound(senderMachineRunId, localMembers),
                new EdServerSessionJoinedOutbound(senderMachineRunId, localJoined));
        }
    }

    public EdServerSessionNegotiationResult ReceiveMembers(ulong senderMachineRunId, EdServerSessionMembers message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (gate)
        {
            var peer = Authorised(senderMachineRunId);
            RequireThisSession(message.SessionId, message.InitialObjectIdBase, peer.BlockBase);
            if (peer.State == EdServerSessionPeerState.None)
                throw new InvalidDataException("SESMEM requires a pending or established peer exchange.");
            var list = CopyMemberList(message.MachineRunIds, allowedMachines);

            // Every accepted members letter gets our joined letter, a repeated one too.
            var advances = peer.State == EdServerSessionPeerState.Requested;
            // Invariant: a peer in Requested has no member list yet (Members is null), so only a later letter can repeat.
            var repeated = !advances && peer.Members is { } before && before.AsSpan().SequenceEqual(list);
            peer.Members = list;
            if (advances) peer.State = EdServerSessionPeerState.AwaitingJoined;
            return Answer(peer, changed: advances, duplicate: repeated,
                new EdServerSessionJoinedOutbound(senderMachineRunId, localJoined));
        }
    }

    public EdServerSessionNegotiationResult ReceiveJoined(ulong senderMachineRunId, EdServerSessionJoined message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (gate)
        {
            var peer = Authorised(senderMachineRunId);
            if (message.SessionId != SessionId) throw NotThisSession();
            if (peer.State is EdServerSessionPeerState.None or EdServerSessionPeerState.Requested)
                throw new InvalidDataException("SESJOINED requires a peer awaiting the joined message.");
            var (first, second) = CopyObjectSets(message.FirstObjectIds, message.SecondObjectIds, objectReferenceBound);

            if (peer.State == EdServerSessionPeerState.Joined)
            {
                // What was accepted stays: the letter may only say the same again.
                if (!first.AsSpan().SequenceEqual(peer.FirstObjects) || !second.AsSpan().SequenceEqual(peer.SecondObjects))
                    throw new InvalidDataException("A duplicate SESJOINED cannot replace the accepted object-reference sets.");
                return Answer(peer, changed: false, duplicate: true);
            }

            peer.FirstObjects = first;
            peer.SecondObjects = second;
            peer.State = EdServerSessionPeerState.Joined;
            return Answer(peer, changed: true, duplicate: false);
        }
    }

    // What a step reports: the peer's state after it, whether it moved, whether it repeated, and the letters to send.
    private static EdServerSessionNegotiationResult Answer(Peer peer, bool changed, bool duplicate,
        params EdServerSessionOutbound[] outbound)
    {
        var letters = new System.Collections.ObjectModel.ReadOnlyCollection<EdServerSessionOutbound>(outbound);
        return new EdServerSessionNegotiationResult(peer.State, changed, duplicate, letters);
    }

    // Only an authorised peer may be named: not a stranger, not zero, not the local machine itself.
    private Peer Authorised(ulong machine)
        => peers.TryGetValue(machine, out var peer)
            ? peer
            : throw new InvalidDataException("The sender is not an explicitly authorized peer of this local session.");

    private void RequireThisSession(ulong session, ulong announcedBase, ulong pinnedBase)
    {
        if (session != SessionId || announcedBase != pinnedBase) throw NotThisSession();
    }

    private static InvalidDataException NotThisSession()
        => new("The session or pinned peer object-ID base does not match this local definition.");

    private static void RequireId(ulong number)
    {
        if (number == 0 || number > EdServerSessionMessageCodec.MaximumWireId) throw new InvalidDataException(BadId);
    }

    // The base of an ordinary block the allocator can have given out.
    private static void RequireBlockBase(ulong initialBase)
    {
        if (initialBase == 0 || initialBase % NativeObjectIdAllocator.BlockSize != 0
            || initialBase >= NativeObjectIdAllocator.ReservedStart)
            throw new ArgumentOutOfRangeException(nameof(initialBase),
                "A previously allocated ordinary aligned object-ID block is required.");
    }

    // Judges a member list (null, size, then entry by entry) and returns the machine's own copy of it.
    private static ulong[] CopyMemberList(IReadOnlyList<ulong> ids, HashSet<ulong> allowed)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var count = ids.Count;
        if (count > allowed.Count)
            throw new InvalidDataException("The session machine collection exceeds the configured peer bound.");
        var copy = new ulong[count];
        var seen = new HashSet<ulong>(count);
        for (var i = 0; i < count; i++)
        {
            var machine = ids[i];
            if (!allowed.Contains(machine) || !seen.Add(machine))
                throw new InvalidDataException("The session machine collection contains an unauthorized or duplicate reference.");
            copy[i] = machine;
        }
        return copy;
    }

    // Judges two object sets (both nulls, the size of both together, then the entries) and returns copies.
    private static (ulong[] First, ulong[] Second) CopyObjectSets(IReadOnlyList<ulong> first, IReadOnlyList<ulong> second,
        int bound)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        int firstCount = first.Count, secondCount = second.Count;
        if ((long)firstCount + secondCount > bound)
            throw new InvalidDataException("The combined object-reference count exceeds the configured bound.");
        return (CopyReferences(first, firstCount), CopyReferences(second, secondCount));
    }

    private static ulong[] CopyReferences(IReadOnlyList<ulong> references, int count)
    {
        var copy = new ulong[count];
        for (var i = 0; i < count; i++)
        {
            var reference = references[i];
            RequireId(reference);
            copy[i] = reference;
        }
        return copy;
    }

    private sealed class Peer(ulong blockBase)
    {
        internal ulong BlockBase { get; } = blockBase;
        internal EdServerSessionPeerState State { get; set; }
        // What the peer sent last. An array is never written after it is stored, so forks share it.
        internal ulong[]? Members { get; set; }
        internal ulong[] FirstObjects { get; set; } = [];
        internal ulong[] SecondObjects { get; set; } = [];

        internal Peer Copy() => new(BlockBase)
        {
            State = State, Members = Members, FirstObjects = FirstObjects, SecondObjects = SecondObjects,
        };
    }
}
