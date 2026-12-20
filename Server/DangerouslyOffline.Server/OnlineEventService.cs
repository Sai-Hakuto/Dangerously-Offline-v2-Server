using Microsoft.AspNetCore.Http;
using System.Text;
using System.Net.WebSockets;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

/// <summary>
/// The personal terminal's event stream (TerminalConcept API-CONTRACT.md section 6, TERMINAL-API.md): a WebSocket on the TLS game core at
/// <c>wss://&lt;host&gt;:&lt;port&gt;/game/events</c>, server to launcher only. The upgrade carries the session bearer
/// (<c>Authorization: Bearer &lt;token&gt;</c>), checked as <c>/game/invoke</c> checks it; the framework accepts the upgrade first, so a refused
/// bearer is answered by an immediate close 4401. The launcher then sends one <c>{"type":"hello","after":"&lt;epoch:seq&gt;"|null}</c>
/// (within 10 s, else close 4400) and receives <c>hello</c>, the replay or a <c>resync</c>, then live events and a <c>heartbeat</c> every 15 s.
/// The lease is re-checked at every heartbeat (expired: close 4401). A newer stream of the same account replaces this one (close 4409).
/// </summary>
public static class OnlineEventService
{
    internal const string Path="/game/events";
    internal static readonly TimeSpan Heartbeat=TimeSpan.FromSeconds(15),HelloWait=TimeSpan.FromSeconds(10);
    private const int MaximumHelloBytes=1024;

    internal static async Task RunAsync(HttpContext context, string? path, CancellationToken stopping)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        if (path != Path) { await Close(socket,4404,"not_found"); return; }
        var header = context.Request.Headers.Authorization.FirstOrDefault();
        var token = header?.StartsWith("Bearer ",StringComparison.Ordinal) == true ? header[7..] : null;
        if (token is {Length:64}) OfflineDiagnostics.Current?.RegisterSecret(token);
        var host = OnlineGameService.Host;
        var account = host?.AccountFor(token);
        if (token is null || account is null || host is null)
        {
            Log("warning","events.refused","Terminal event stream refused: no live lease.",null);
            await Close(socket,4401,"unauthorized");
            return;
        }

        Log("info","events.connected","Terminal event stream connected.",account);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        try
        {
            // WaitAsync leaves the socket usable for the timeout close frame.
            var hello = ReadHello(socket, stop.Token);
            string? after;
            try { after = await hello.WaitAsync(HelloWait, stop.Token); }
            catch (TimeoutException)
            {
                await Close(socket,4400,"hello_required");
                await stop.CancelAsync();
                await ((Task)hello).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                await Close(socket,4400,"hello_required");
                return;
            }

            var events = host.Events;
            using var subscription = events.Subscribe(account,after);
            var reader = ObserveClose(socket,stop.Token);
            var writer = PumpAsync(socket,token,account,subscription,events,stop.Token);
            try
            {
                var finished = await Task.WhenAny(reader,writer);
                await finished;
                // Cancelling a pending receive aborts TCP. Allow a close acknowledgement first.
                if (finished == writer && socket.State == WebSocketState.CloseSent)
                    await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(2),stop.Token));
            }
            finally
            {
                // Cancel the sibling on disconnect, replacement, shutdown or a broken pipe.
                await stop.CancelAsync();
                await Task.WhenAll(reader,writer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (socket.State == WebSocketState.CloseReceived) await Close(socket,1000,"closed");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log("warning","events.failed","Terminal event stream closed.",account,error);
            await Close(socket,1011,"error");
        }
        finally { Log("info","events.closed","Terminal event stream closed.",account); }
    }

    private static async Task<string?> ReadHello(WebSocket socket, CancellationToken stop)
    {
        var bytes = new byte[MaximumHelloBytes + 1];
        int length = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(bytes.AsMemory(length),stop);
            length += frame.Count;
            if (frame.MessageType != WebSocketMessageType.Text || length > MaximumHelloBytes)
                throw new JsonException("Expected a small text hello.");
            if (frame.EndOfMessage) break;
        }
        using var document = JsonDocument.Parse(bytes.AsMemory(0,length),new JsonDocumentOptions{MaxDepth=4});
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type",out var type) || type.GetString() != "hello")
            throw new JsonException("Expected hello.");
        return root.TryGetProperty("after",out var cursor) && cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
    }

    private static async Task ObserveClose(WebSocket socket,CancellationToken stop)
    {
        var buffer = new byte[1024];
        while ((await socket.ReceiveAsync(buffer.AsMemory(),stop)).MessageType != WebSocketMessageType.Close) { }
    }

    private static async Task PumpAsync(WebSocket socket, string token, string account,
        TerminalSubscription subscription, TerminalEventBus events, CancellationToken stop)
    {
        var leaseCheck = Environment.TickCount64 + (long)Heartbeat.TotalMilliseconds;
        while (socket.State == WebSocketState.Open)
        {
            var next = await subscription.NextAsync(Heartbeat,stop);
            if (next is null && subscription.Replaced) { await Close(socket,4409,"replaced"); return; }
            if (next is null || Environment.TickCount64 >= leaseCheck)
            {
                if (OnlineGameService.Host.AccountFor(token) != account) { await Close(socket,4401,"unauthorized"); return; }
                leaseCheck = Environment.TickCount64 + (long)Heartbeat.TotalMilliseconds;
            }
            next ??= events.Heartbeat(account);
            await socket.SendAsync(Encoding.UTF8.GetBytes(next.Json),WebSocketMessageType.Text,true,stop);
        }
    }

    private static async Task Close(WebSocket socket,int code,string reason)
    {
        try
        {
            if(socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync((WebSocketCloseStatus)code,reason,CancellationToken.None).ConfigureAwait(false);
        }
        catch(Exception error)when(error is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException){}
    }
    private static void Log(string level,string code,string message,string? account,Exception? error=null)=>
        OfflineDiagnostics.Current?.Write(level,"online.events",code,message,new Dictionary<string,string?>{["account"]=account},error);
}
