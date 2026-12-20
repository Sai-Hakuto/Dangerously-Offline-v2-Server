using System.Globalization;
using System.Security.Cryptography;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>What one game may learn about another game in its instance: where to send to and with which key.</summary>
public sealed record NativePeerInformation(
    ulong Identity,
    string ConnectionDetails,
    string EncryptionKey,
    uint NativeUserId);

/// <summary>RPC14 player information for the client's own machine (<see cref="EdServerPeerInfoMessageCodec.CreatePlayerInfoReply"/>).</summary>
public sealed record NativeLocalPlayerInformation(ulong CommanderId,string CommanderName,string ShipName,uint ShipFingerprint,IReadOnlyList<string> Entitlements);

/// <summary>One row of the server's member list. The member names and their order are the list format.</summary>
public sealed record SharedWorldMember(
    ulong RunId,
    uint NativeUserId,
    ulong? System,
    uint FlightMode,
    ulong? IslandId,
    ushort RoutePort);

/// <summary>
/// The players of one shared server, in memory only: who is seated, which instance each one is in, which peer routes were
/// admitted and which peer datagrams wait for whom. Its answers decide who may send game packets to whom.
/// Contract: docs/contracts/core-world/SharedWorldDirectory.md.
/// </summary>
public sealed class SharedWorldDirectory : IDisposable {
    private const int MostSeats = 32, FirstRoutePort = 47000, LastRoutePort = 57000;
    private const int LongestQueue = 256, LargestDrain = 128, SmallestDatagram = 8, LargestDatagram = 1472;
    private const byte InstanceRequestLetter = 22, InstanceAssignmentLetter = 23, SoloRequestMethod = 2;
    private const string Area = "online.world";

    private readonly record struct RoomKey(ulong System, uint FlightMode, bool Frame);

    /// <summary>An instance: a place in the galaxy plus the two identities the games know it by.</summary>
    private sealed class Room(RoomKey place, ulong island, ulong wake) {
        internal RoomKey Place { get; } = place;
        internal ulong Island { get; } = island;
        internal ulong Wake { get; } = wake;
    }

    /// <summary>One registered game session.</summary>
    private sealed class Seat(ulong run, uint user, ushort routePort, byte[] key) {
        internal ulong Run { get; } = run;
        internal uint User { get; } = user;
        internal ushort RoutePort { get; } = routePort;
        internal byte[] Key { get; } = key;
        /// <summary>0 until the server reported the client port of the seat's own channel.</summary>
        internal ushort Channel { get; set; }
        internal Room? Joined { get; set; }
        internal Room? Asked { get; set; }
        internal HashSet<ushort> Admitted { get; } = [];
        internal Queue<GameDatagram> Inbox { get; } = new();
        internal string KeyText => Convert.ToHexStringLower(Key);
    }

    private readonly object gate = new();
    // Enumeration order of this dictionary is what member lists and snapshots show.
    private readonly Dictionary<ulong, Seat> seats = [];
    private readonly Dictionary<RoomKey, Room> rooms = [];
    // Counts up only: a port that was handed out once never names another seat.
    private int upcomingPort = FirstRoutePort;

    public NativeObjectIdAllocator Allocator { get; } = new(NativeObjectIdAllocator.FirstReplicatedObjectBase);

    public void Register(ulong run, uint user) {
        lock (gate) {
            if (seats.Count >= MostSeats || seats.ContainsKey(run) || upcomingPort > LastRoutePort)
                throw new InvalidOperationException(AppText.Get("SharedWorldDirectory.Text380"));
            if (run == 0 || run > EdServerSessionMessageCodec.MaximumWireId) throw new ArgumentException("The run id of a session must be a nonzero 48-bit number.", nameof(run));
            if (user == 0) throw new ArgumentException("A session needs a native user id.", nameof(user));

            var seat = new Seat(run, user, (ushort)upcomingPort, RandomNumberGenerator.GetBytes(32));
            upcomingPort++;
            seats.Add(run, seat);
            OfflineDiagnostics.Current?.RegisterSecret(seat.KeyText);
        }
    }

    public NativeRpcModuleReply? Handle(ulong run, NativeRpcModuleRequest request) {
        var mine = request.Role == "primary" && request.LetterType == InstanceRequestLetter
            && request.Payload is { Length: > 0 } letter && letter[0] == SoloRequestMethod;
        if (!mine) return null;

        var wanted = EdServerIslandMessageCodec.ReadSoloRequest(request.Payload, request.PayloadBits, request.AlignedValues);
        if (wanted.Address != request.CurrentSystem || request.ClientMachine != run)
            throw new InvalidDataException("The instance request does not name the session that sent it.");

        lock (gate) {
            var seat = seats[run];
            var place = new RoomKey(wanted.Address, wanted.FlightMode, wanted.FrameFlag);
            if (!rooms.TryGetValue(place, out var room)) {
                var island = FreshIdentity();
                ulong wake;
                do wake = FreshIdentity(); while (wake == island);
                room = new Room(place, island, wake);
                rooms.Add(place, room);
            }

            var present = new List<ulong>();
            foreach (var other in seats.Values)
                if (other != seat && other.Joined == room) present.Add(other.Run);
            seat.Asked = room;

            NativeRpcEmission assignment;
            using (var envelope = EdServerIslandMessageCodec.CreateAssignment(0, wanted.Correlation, room.Island, room.Wake, present))
                assignment = new NativeRpcEmission(InstanceAssignmentLetter, envelope.Flag, envelope.PayloadBits, envelope.CopyPayload());

            OfflineDiagnostics.Current?.Write("debug", Area, "instance.prepared",
                "An instance candidate was prepared; it counts only once the transport reports the reply as delivered.",
                new Dictionary<string, string?> {
                    ["system"] = Decimal(wanted.Address), ["members"] = Decimal((ulong)present.Count), ["nativeUserId"] = Decimal(seat.User)
                });
            return new NativeRpcModuleReply(1, true, [assignment]);
        }
    }

    public void Complete(ulong run, bool committed) {
        lock (gate) {
            if (!seats.TryGetValue(run, out var seat) || seat.Asked is not { } room) return;
            if (committed) {
                seat.Joined = room;
                OfflineDiagnostics.Current?.Write("info", Area, "instance.committed", "A session entered its instance.",
                    new Dictionary<string, string?> { ["system"] = Decimal(room.Place.System), ["nativeUserId"] = Decimal(seat.User) });
            }
            seat.Asked = null;
            RetireUnusedRooms();
        }
    }

    public NativePeerInformation? Resolve(ulong requester, ulong target) {
        lock (gate) {
            if (!seats.TryGetValue(requester, out var asking) || !seats.TryGetValue(target, out var wanted)) return null;
            if (asking != wanted) {
                if (asking.Joined is null || wanted.Joined != asking.Joined) return null;
                // Knowing each other opens the route both ways; delivery still checks the instance for every datagram.
                asking.Admitted.Add(wanted.RoutePort);
                wanted.Admitted.Add(asking.RoutePort);
            }
            var endpoint = new EdServerIp4Endpoint(0x7F000001, wanted.RoutePort, 1360);
            return new NativePeerInformation(wanted.Run, endpoint.ToString(), wanted.KeyText, wanted.User);
        }
    }

    public void BindChannel(ulong run, ushort channel) {
        if (channel == 0) throw new InvalidDataException("A channel port cannot be 0.");
        lock (gate) {
            var seat = seats[run];
            if (seat.Channel != 0 && seat.Channel != channel) throw new InvalidDataException("The session already talks from another channel port.");
            seat.Channel = channel;
        }
    }

    public void Route(ulong run, GameDatagram packet) {
        lock (gate) {
            var sender = seats[run];
            if (packet.Payload is not { Length: >= SmallestDatagram and <= LargestDatagram } bytes || EdServerDatagramHeader.Read(bytes).SenderRunId != run)
                throw new InvalidDataException("The peer datagram has an impossible size or names another sender.");
            if (!sender.Admitted.Contains(packet.Port)) throw new InvalidDataException("No route to that peer port was admitted for this session.");

            // From here on a datagram that cannot be delivered is dropped quietly: a peer that just left is normal.
            Seat? receiver = null;
            foreach (var candidate in seats.Values)
                if (candidate.RoutePort == packet.Port) { receiver = candidate; break; }
            if (receiver is null || receiver == sender || sender.Joined is null || receiver.Joined != sender.Joined || receiver.Channel == 0) return;

            if (receiver.Inbox.Count >= LongestQueue) throw new InvalidOperationException("The peer's datagram queue is full.");
            receiver.Inbox.Enqueue(new GameDatagram(receiver.Channel, sender.RoutePort, bytes.ToArray()));
        }
    }

    public GameDatagram[] Drain(ulong run) {
        lock (gate) {
            var inbox = seats[run].Inbox;
            var taken = new GameDatagram[Math.Min(inbox.Count, LargestDrain)];
            for (var at = 0; at < taken.Length; at++) taken[at] = inbox.Dequeue();
            return taken;
        }
    }

    public void Leave(ulong run) {
        lock (gate) {
            if (seats.TryGetValue(run, out var seat)) {
                seat.Joined = null;
                seat.Asked = null;
                seat.Inbox.Clear();
            }
            RetireUnusedRooms();
        }
    }

    public SharedWorldMember[] Snapshot() {
        lock (gate) {
            var members = new SharedWorldMember[seats.Count];
            var at = 0;
            foreach (var seat in seats.Values) {
                var room = seat.Joined;
                members[at++] = new SharedWorldMember(seat.Run, seat.User, room?.Place.System, room?.Place.FlightMode ?? 0, room?.Island, seat.RoutePort);
            }
            return members;
        }
    }

    public void Remove(ulong run) {
        lock (gate) {
            if (seats.Remove(run, out var seat)) Forget(seat);
            RetireUnusedRooms();
        }
    }

    public void Dispose() {
        lock (gate) {
            foreach (var seat in seats.Values) Forget(seat);
            seats.Clear();
            rooms.Clear();
        }
    }

    private static void Forget(Seat seat) {
        CryptographicOperations.ZeroMemory(seat.Key);
        seat.Inbox.Clear();
    }

    /// <summary>Deletes every room nobody is in or on the way into. Its identities die with it; the same place gets new ones next time.</summary>
    private void RetireUnusedRooms() {
        var used = new HashSet<Room>();
        foreach (var seat in seats.Values) {
            if (seat.Joined is { } joined) used.Add(joined);
            if (seat.Asked is { } asked) used.Add(asked);
        }
        List<Room>? empty = null;
        foreach (var room in rooms.Values)
            if (!used.Contains(room)) (empty ??= []).Add(room);
        if (empty is null) return;
        foreach (var room in empty) {
            rooms.Remove(room.Place);
            OfflineDiagnostics.Current?.Write("info", Area, "instance.retired", "An empty instance was closed.",
                new Dictionary<string, string?> { ["system"] = Decimal(room.Place.System) });
        }
    }

    /// <summary>A nonzero 48-bit number, every value equally likely.</summary>
    private static ulong FreshIdentity() {
        Span<byte> random = stackalloc byte[8];
        while (true) {
            random.Clear();
            RandomNumberGenerator.Fill(random[..6]);
            var identity = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(random);
            if (identity != 0) return identity;
        }
    }

    private static string Decimal(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
