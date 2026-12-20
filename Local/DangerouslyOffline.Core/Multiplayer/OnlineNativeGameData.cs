using System.Collections.Concurrent;
using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// What the runtime inside an online game uses in place of local game data. The game process has no network of its own: data
/// requests go through the launcher's data bridge, and the game's datagrams are tunnelled through the world bridge by a
/// background loop. An exchange the server refuses (any status but 200: the server restarted, the launcher could not reach it, the
/// lease is unknown) disconnects the tunnel and it retries with a growing pause for <see cref="DefaultReconnectWindow"/>; an answer
/// with 200 reconnects it (docs/LEASE-RESTART.md: Continue in the main menu after a server restart). Any other failure, and a window
/// that passes without an answer, is final. Contract: docs/contracts/core-world/OnlineNativeGameData.md.
/// </summary>
public sealed class OnlineNativeGameData
    : INativeGameData, INativeWorldAuthority
{
    private const int MostWaiting = 256, MostPerClientPort = 256, LargestBatch = 64, LargestPoll = 128;
    private const int SmallestDatagram = 8, LargestDatagram = 1472;
    private static readonly TimeSpan ExchangeLimit = TimeSpan.FromSeconds(10), ExchangePause = TimeSpan.FromMilliseconds(10);
    /// <summary>How long a refused tunnel keeps retrying, the first pause and the longest pause between two attempts (doubling).</summary>
    internal static readonly TimeSpan DefaultReconnectWindow = TimeSpan.FromMinutes(10), DefaultFirstRetry = TimeSpan.FromSeconds(1), DefaultLongestRetry = TimeSpan.FromSeconds(10);
    /// <summary>A refusal this soon after a reconnect is final: the launcher answers every server error with 503, so a session that refuses one
    /// exchange for good (a fifth client port, a bad datagram) would otherwise disconnect and reconnect for ever.</summary>
    internal static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(60);
    private readonly TimeSpan reconnectWindow, firstRetry, longestRetry, settle;
    /// <summary><see cref="System.Diagnostics.Stopwatch"/> timestamp of the last reconnect; 0 before the first.</summary>
    private long reconnectedAt;
    /// <summary>A well-formed answer with a status other than 200: the only failure the tunnel recovers from.</summary>
    private sealed class ExchangeRefusedException(string message) : IOException(message);

    private readonly NativeGameBridge data;
    private readonly NativeGameBridge world;
    private readonly CancellationTokenSource stop;
    private readonly Task tunnel;
    // Datagrams the game handed over, in the order they were accepted, with their number (the limit is on the total).
    private readonly ConcurrentQueue<GameDatagram> departing = new();
    private int waiting;
    // Datagrams that arrived, per local port of the game.
    private readonly ConcurrentDictionary<ushort, ConcurrentQueue<OfflineLocalPacket>> arrived = new();
    // Set once by the loop when the tunnel broke; never cleared.
    private volatile Exception? broken;

    public INativeWorldAuthority World => this;
    public RemoteIrcClient? Irc { get; }
    /// <summary>True when the bootstrapper created the bridge for a remote-solo lease (the bridge header's mode, written from the lease); false for a
    /// shared online session.</summary>
    public bool RemoteSolo=>data.RemoteSolo;
    public Action<string>? Diagnostic
    {
        get;
        set;
    }

    public OnlineNativeGameData(string bridgeDirectory) : this(bridgeDirectory, DefaultReconnectWindow, DefaultFirstRetry, DefaultLongestRetry) { }

    /// <summary>Test seam: the reconnect window, the pauses of a refused tunnel and the settle time after a reconnect.</summary>
    internal OnlineNativeGameData(string bridgeDirectory, TimeSpan reconnectWindow, TimeSpan firstRetry, TimeSpan longestRetry, TimeSpan? settle = null)
    {
        this.reconnectWindow = reconnectWindow; this.firstRetry = firstRetry; this.longestRetry = longestRetry; this.settle = settle ?? DefaultSettle;
        var dataBridge = NativeGameBridge.Open(Path.Combine(bridgeDirectory, "data.bridge"));
        NativeGameBridge? worldBridge = null;
        try
        {
            worldBridge = NativeGameBridge.Open(Path.Combine(bridgeDirectory, "world.bridge"), world: true);
            if (dataBridge.RemoteSolo != worldBridge.RemoteSolo)
                throw new InvalidDataException("The data bridge and the world bridge were created for different session modes.");
            if (dataBridge.RemoteSolo) Irc = new RemoteIrcClient(bridgeDirectory);
        }
        catch
        {
            worldBridge?.Dispose();
            dataBridge.Dispose();
            throw;
        }
        data = dataBridge;
        world = worldBridge;
        stop = new CancellationTokenSource();
        // A dedicated thread: every exchange blocks while it waits for the launcher (up to ExchangeLimit), so on the shared pool a busy process
        // (many sessions, or a loaded test run) could delay the next exchange past the launcher's patience.
        tunnel = Task.Factory.StartNew(ExchangeUntilStopped, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public Task<NativeDataReply> InvokeAsync(string method,string operation,IReadOnlyDictionary<string,string> fields,byte[] body)
    {
        if (broken is not null) return Task.FromResult(new NativeDataReply(503, AppText.Get("OnlineNativeGameData.Text360")));
        var request = GameLinkRequest.Data(method, operation, new Dictionary<string, string>(fields), body);
        return Task.FromResult(data.Call(request).ToNative());
    }

    public bool CanRoute(ushort port)=>port is 46001 or 46002 || (!world.RemoteSolo && port is >=47000 and <=57000);

    public IReadOnlyList<OfflineLocalPacket> Receive(
        ushort clientPort,
        ushort targetPort,
        ReadOnlySpan<byte> packet)
    {
        if (broken is not null || packet.Length is < SmallestDatagram or > LargestDatagram || !CanRoute(targetPort)) return [];
        Arrivals(clientPort);
        if (Interlocked.Increment(ref waiting) > MostWaiting)
        {
            Interlocked.Decrement(ref waiting);
            throw new IOException(AppText.Get("OnlineNativeGameData.Text361"));
        }
        departing.Enqueue(new GameDatagram(clientPort, targetPort, packet.ToArray()));
        return [];
    }

    public IReadOnlyList<OfflineLocalPacket> Poll(ushort clientPort)
    {
        if (!arrived.TryGetValue(clientPort, out var queue)) return [];
        var taken = new List<OfflineLocalPacket>();
        while (taken.Count < LargestPoll && queue.TryDequeue(out var next)) taken.Add(next);
        return taken;
    }

    private ConcurrentQueue<OfflineLocalPacket> Arrivals(ushort clientPort) => arrived.GetOrAdd(clientPort, static _ => new ConcurrentQueue<OfflineLocalPacket>());

    /// <summary>The tunnel: one exchange with the server about every ten milliseconds, traffic or not, until the object is disposed or an exchange
    /// fails for good. A refused exchange (<see cref="ExchangeRefusedException"/>) goes through <see cref="Reconnect"/> first.</summary>
    private void ExchangeUntilStopped()
    {
        var stopped = stop.Token;
        try
        {
            // Disposal ends the pause at once and the loop quietly.
            while (!stopped.IsCancellationRequested)
            {
                try { ExchangeOnce(); }
                catch (ExchangeRefusedException refused)
                {
                    var last = Interlocked.Read(ref reconnectedAt);
                    if (last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last) < settle) throw;   // refused again right after a reconnect: final
                    if (!Reconnect(refused, stopped)) return;
                    continue;
                }
                if (stopped.WaitHandle.WaitOne(ExchangePause)) break;
            }
        }
        catch (Exception failure)
        {
            var first = broken is null;
            broken ??= failure;
            // Neither a failing log write nor a throwing listener may fault the loop (disposal awaits it), and a log
            // failure must not keep the launcher from hearing about the disconnect.
            Log("error", "connection.failed", "The authoritative connection to the server failed. There is no fallback; the session must be restarted.", failure);
            if (first) Tell("ONLINE_DISCONNECTED");
        }
    }

    /// <summary>
    /// The server refused an exchange. The tunnel is disconnected at once (data calls are answered locally with 503, game datagrams are dropped,
    /// <c>ONLINE_DISCONNECTED</c> is told once) and an empty exchange is retried after 1 s, then after a pause that doubles up to 10 s. The first
    /// answer with 200 reconnects it: the datagrams of the old connection are dropped, that answer's datagrams are taken, data calls go to the
    /// server again and <c>ONLINE_RECONNECTED</c> is told; true. False: disposal, or the window passed (final, logged). A probe that fails in
    /// any other way (a timeout, a malformed answer) is thrown and ends the tunnel for good.
    /// </summary>
    private bool Reconnect(ExchangeRefusedException refused, CancellationToken stopped)
    {
        broken = refused;
        while (departing.TryDequeue(out _)) Interlocked.Decrement(ref waiting);
        Log("warning", "connection.lost", "The server refused the tunnel (a restart or a lost lease); it is retried for a while.", refused);
        Tell("ONLINE_DISCONNECTED");
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var pause = firstRetry;
        while (true)
        {
            if (stopped.WaitHandle.WaitOne(pause)) return false;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > reconnectWindow)
            {
                Log("error", "connection.failed", "The server refused the tunnel for the whole reconnect window. There is no fallback; the session must be restarted.", refused);
                return false;
            }
            var answer = world.Call(new GameLinkRequest("exchange", Datagrams: []), ExchangeLimit);
            if (answer.Status == 401) RefuseUnless200(answer);   // the lease is gone: final (rule 18), no second report
            if (answer.Status == 200)
            {
                foreach (var queue in arrived.Values) queue.Clear();
                while (departing.TryDequeue(out _)) Interlocked.Decrement(ref waiting);
                Take(answer);
                Interlocked.Exchange(ref reconnectedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                broken = null;
                Log("info", "connection.restored", "The server accepted the tunnel again; the game can sign in again.", null);
                Tell("ONLINE_RECONNECTED");
                return true;
            }
            var doubled = pause + pause;
            pause = doubled > longestRetry ? longestRetry : doubled;
        }
    }

    private static void Log(string level, string code, string message, Exception? error)
    {
        try { OfflineDiagnostics.Current?.Write(level, "online.bridge", code, message, exception: error); }
        catch { }
    }
    private void Tell(string text)
    {
        try { Diagnostic?.Invoke(text); }
        catch { }
    }

    private void ExchangeOnce()
    {
        var batch = new List<GameDatagram>(LargestBatch);
        while (batch.Count < LargestBatch && departing.TryDequeue(out var outgoing))
        {
            Interlocked.Decrement(ref waiting);
            batch.Add(outgoing);
        }

        var answer = world.Call(new GameLinkRequest("exchange", Datagrams: batch.ToArray()), ExchangeLimit);
        RefuseUnless200(answer);
        Take(answer);
    }

    /// <summary>Rule 15: any status but 200 is a refusal, except 401: the launcher forwards it only when the server no longer knows the lease
    /// (closed, replaced, expired), and no retry can bring that back, so it is final at once (rule 18).</summary>
    private static void RefuseUnless200(GameLinkReply answer)
    {
        if (answer.Status == 200) return;
        var text = AppText.Get("OnlineNativeGameData.Text362") + answer.Status.ToString(CultureInfo.InvariantCulture);
        if (answer.Status == 401) throw new IOException(text);
        throw new ExchangeRefusedException(text);
    }

    /// <summary>The datagrams of a 200 answer, in order, into the queues of their client ports (rules 16-17 of the contract).</summary>
    private void Take(GameLinkReply answer)
    {
        if (answer.Datagrams is not { } incoming) return;
        foreach (var datagram in incoming)
        {
            if (datagram.Payload.Length > LargestDatagram || !CanRoute(datagram.Port)) throw new InvalidDataException(AppText.Get("OnlineNativeGameData.Text363"));
            var queue = Arrivals(datagram.ClientPort);
            if (queue.Count >= MostPerClientPort) throw new IOException(AppText.Get("OnlineNativeGameData.Text364"));
            queue.Enqueue(new OfflineLocalPacket(datagram.Port, datagram.Payload));
        }
    }

    public async ValueTask DisposeAsync(){stop.Cancel();await tunnel.ConfigureAwait(false);Irc?.Dispose();data.Dispose();world.Dispose();stop.Dispose();}
}
