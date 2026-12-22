using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DangerouslyOffline.Server;

/// <summary>Only the configured sockets are opened. Never route management by a caller-supplied Host header.</summary>
public sealed class ServerTransport : IAsyncDisposable
{
    private readonly WebApplication app;
    internal static readonly FrozenDictionary<string, Func<OnlineGameService, Task>> GameRoutes =
        new Dictionary<string, Func<OnlineGameService, Task>>
        {
            ["health"] = service => service.Health(),
            ["capabilities"] = service => service.Capabilities(),
            ["connect"] = service => service.Connect(),
            ["summary"] = service => service.Summary(),
            ["test-pilot"] = service => service.TestPilot(),
            ["director"] = service => service.Director(),
            ["alarm"] = service => service.Alarm(),
            ["commanders"] = service => service.Commanders(),
            ["admin"] = service => service.Admin(),
            ["onboarding"] = service => service.Onboarding(),
            ["register"] = service => service.Register(),
            ["invoke"] = service => service.Invoke(),
            ["disconnect"] = service => service.Disconnect(),
            ["mods/session"] = service => service.ModsSession(),
            ["mods/chunk"] = service => service.ModsChunk(),
            ["mods/upload"] = service => service.ModsUpload(),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static readonly FrozenDictionary<string, Func<ManagementService, Task>> ManagementRoutes =
        new Dictionary<string, Func<ManagementService, Task>>
        {
            ["health"] = service => service.Health(),
            ["control"] = service => service.Control(),
            ["directormap"] = service => service.DirectorMap(),
            ["shutdown"] = service => service.Shutdown(),
        }.ToFrozenDictionary(StringComparer.Ordinal);


    public ServerTransport(int? managementPort, OnlineServerOptions? online, X509Certificate2? certificate)
    {
        var game = online is { Enabled: true } ? online : null;
        if (game is not null && managementPort == game.Port)
            throw new InvalidDataException(Client.AppText.Get("Program.Text457"));

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 16 * 1024 * 1024;
            if (managementPort is int port) options.Listen(IPAddress.Loopback, port);
            if (game is not null)
                options.Listen(IPAddress.Parse(game.BindAddress), game.Port, socket => socket.UseHttps(certificate!));
        });
        app = builder.Build();
        app.UseWebSockets();
        app.Run(context => Dispatch(context, app.Lifetime.ApplicationStopping));
    }

    public async Task RunAsync(CancellationToken stop)
    {
        try { await app.StartAsync(stop); }
        catch (IOException failure) when (failure.GetBaseException() is System.Net.Sockets.SocketException)
        {
            // The startup log and CLI report the original socket failure for an occupied port.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.GetBaseException()).Throw();
        }
        await app.WaitForShutdownAsync(stop);
    }
    public ValueTask DisposeAsync() => app.DisposeAsync();

    /// <summary>The management listener is plain HTTP on 127.0.0.1, which any web page open on this computer can address too: a cross-site post
    /// carries an Origin, and a page whose own name was pointed at 127.0.0.1 carries that name as the Host. The local tools send neither.</summary>
    private static bool LocalTool(HttpRequest request)
    {
        if (request.Headers.ContainsKey("Origin")) return false;
        var host = request.Host.Host;
        return host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address);
    }

    private static async Task Dispatch(HttpContext context, CancellationToken stopping)
    {
        var request = context.Request;
        var game = request.IsHttps;
        var path = request.Path.Value?.TrimEnd('/');
        context.TraceIdentifier = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-Correlation-Id"] = context.TraceIdentifier;
        if (game && context.WebSockets.IsWebSocketRequest)
        {
            await OnlineEventService.RunAsync(context, path, stopping);
            return;
        }
        if (!game && !LocalTool(request))
        {
            context.Response.StatusCode = 403;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Forbidden");
            return;
        }

        var limit = (game ? 16 : 8) * 1024 * 1024;
        context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = limit;
        using var bytes = new MemoryStream();
        try
        {
            await request.Body.CopyToAsync(bytes, context.RequestAborted);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException error) when (error.StatusCode == 413)
        {
            context.Response.StatusCode = 413;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Payload Too Large");
            return;
        }
        var size = (int)bytes.Length;
        var body = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, size);
        if (game && path?.StartsWith("/game/", StringComparison.Ordinal) == true &&
            GameRoutes.TryGetValue(path[6..], out var play))
            await play(new OnlineGameService(context,body,size));
        else if (!game && path?.StartsWith("/api/", StringComparison.Ordinal) == true &&
            ManagementRoutes.TryGetValue(path[5..], out var manage))
            await manage(new ManagementService(context,body));
        else
        {
            context.Response.StatusCode = 404;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Not Found");
        }
    }
}

public abstract class HttpService(HttpContext context)
{
    protected HttpContext Context => context;
    protected string? Header(string name) => context.Request.Headers[name].FirstOrDefault();
    protected string ClientIP => context.Connection.RemoteIpAddress?.ToString() ?? "";

    protected Task JsonReply(string text, int status)
        => JsonReply(Encoding.UTF8.GetBytes(text), status);

    protected Task JsonReply(byte[] bytes, int status)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        return context.Response.Body.WriteAsync(bytes, context.RequestAborted).AsTask();
    }
}
