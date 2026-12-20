using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed class ManagementService(Microsoft.AspNetCore.Http.HttpContext http, string requestBody) : HttpService(http)
{
    private const string BearerPrefix = "Bearer ";
    private const string OwnerSignIn = "auth/local-owner";

    /// <summary>Operations that change a commander: refused while that commander is played, online or in a local game.</summary>
    private static readonly HashSet<string> CommanderEdits = new(StringComparer.Ordinal)
    {
        "inventory/edit", "fleet/edit", "materials/prepare", "native/import", "native/import-profile",
        "native/grant-credits", "native/grant-arx", "native/initialize", "native/initialize-starter", "journal/import", "carrier/blind-rescue"
    };

    // The listener creates the service objects itself, so what Configure received is kept per process.
    private static OfflineWorkspace store = null!;
    private static ManagementCommands executor = null!;
    private static ServerConfiguration settings = null!;
    private static string ownerKey = null!;
    private static Action requestStop = null!;

    /// <summary>How an edit of one account is run. The program swaps in the game host's gate; alone, the edit simply runs.</summary>
    internal static Func<string,Func<Task<JsonNode>>,Task<JsonNode>> EditOnlineIdle = static (_, edit) => edit();

    public static void Configure(OfflineWorkspace data,ServerConfiguration options,string key,Action shutdown,OnboardingPack? onboarding=null,OnboardingRegistrar? registrar=null)
    {
        store = data;
        settings = options;
        ownerKey = key;
        requestStop = shutdown;
        executor = new ManagementCommands(data, onboarding, registrar);
        OfflineDiagnostics.Current?.RegisterSecret(key);
    }

    public async Task Health()
    {
        var players = OnlineGameService.Host?.OnlinePlayers;
        var report = new JsonObject
        {
            ["status"] = "ready",
            ["framework"] = "ASP.NET Core/Kestrel",
            ["version"] = 1,
            ["workspace"] = settings.Workspace,
            ["pid"] = Environment.ProcessId,
            ["onlinePlayers"] = players is { } count ? JsonValue.Create(count) : null
        };
        await Answer(report, HttpStatusCode.OK);
    }

    public async Task Shutdown()
    {
        using var requestLanguage = AppText.UseLanguage(Header("Accept-Language"));
        var allowed = Context.Request.Method == "POST" && Wire.Equal(Header("Authorization"), BearerPrefix + ownerKey);
        if (!allowed)
        {
            await Answer(new JsonObject { ["error"] = AppText.Get("ManagementService.Text427") }, HttpStatusCode.Unauthorized);
            return;
        }
        await Answer(new JsonObject { ["stopping"] = true }, HttpStatusCode.OK);
        requestStop();
    }

    // The loopback owner signs this read with the same header as /api/shutdown. Do not accept
    // a pilot/session token or reveal whether the optional report exists before authorization.
    public async Task DirectorMap()
    {
        Context.Response.Headers["Cache-Control"] = "no-store";
        if (Context.Request.Headers.Authorization.Count != 1 || !Wire.Equal(SessionToken(), ownerKey))
        {
            using var requestLanguage = AppText.UseLanguage(Header("Accept-Language"));
            await Answer(new JsonObject { ["error"] = AppText.Get("ManagementService.Text427") }, HttpStatusCode.Unauthorized);
            return;
        }
        if (Context.Request.Method != "GET")
        {
            Context.Response.Headers.Allow = "GET";
            Context.Response.StatusCode = 405;
            return;
        }
        if (Context.Request.QueryString.HasValue || requestBody.Length != 0)
        {
            Context.Response.StatusCode = 400;
            return;
        }
        await DirectorMapReport.SendAsync(Context, settings.Workspace);
    }

    public async Task Control()
    {
        using var requestLanguage = AppText.UseLanguage(Header("Accept-Language"));
        using var timing = OfflineDiagnostics.Current?.Begin("management", "request",
            new Dictionary<string, string?> { ["correlationId"] = Context.TraceIdentifier });
        if (Context.Request.Method != "POST")
        {
            await Answer(new JsonObject { ["error"] = AppText.Get("ManagementService.Text428") }, HttpStatusCode.MethodNotAllowed);
            return;
        }

        var operation = "unparsed";
        try
        {
            var parsed = JsonNode.Parse(requestBody, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })
                ?? throw new InvalidDataException(AppText.Get("ManagementService.Text429"));
            var call = parsed.AsObject();
            if (call.Count != 2 || call["arguments"] is not JsonObject arguments)
                throw new InvalidDataException(AppText.Get("ManagementService.Text430"));
            var named = call["operation"] ?? throw new InvalidDataException(AppText.Get("ManagementService.Text431"));
            operation = named.GetValue<string>();

            var token = SessionToken();
            if (token is not null) OfflineDiagnostics.Current?.RegisterSecret(token);

            var result = await Run(operation, token, arguments);
            if (operation == "status") AddTransportFacts(result.AsObject());
            await Answer(result, HttpStatusCode.OK);
            timing?.Complete("completed");
        }
        catch (Exception failure)
        {
            var status = StatusOf(failure);
            var unexpected = status == HttpStatusCode.InternalServerError;
            OfflineDiagnostics.Current?.Write(unexpected ? "error" : "warning", "management", "request.rejected", failure.Message,
                new Dictionary<string, string?>
                {
                    ["operation"] = operation,
                    ["status"] = ((int)status).ToString(CultureInfo.InvariantCulture)
                }, failure);
            var refusal = new JsonObject
            {
                ["error"] = unexpected ? AppText.Get("ManagementService.Text432") : failure.Message,
                ["code"] = failure is SaveConflictException ? "save_conflict" : "request_rejected",
                ["correlationId"] = Context.TraceIdentifier
            };
            await Answer(refusal, status);
            timing?.Complete("rejected");
        }
    }

    /// <summary>The text behind the bearer scheme of this request, or null when the header is absent or has another form.</summary>
    private string? SessionToken()
    {
        var header = Header("Authorization");
        if (header is null || !header.StartsWith(BearerPrefix, StringComparison.Ordinal)) return null;
        return header.Substring(BearerPrefix.Length);
    }

    private static async Task<JsonNode> Run(string operation, string? token, JsonObject arguments)
    {
        if (operation == OwnerSignIn)
        {
            if (!Wire.Equal(token, ownerKey)) throw new LocalSessionException(AppText.Get("ManagementService.Text427"));
            return await store.OpenLocalOwnerSessionAsync();
        }
        if (!CommanderEdits.Contains(operation)) return await executor.ExecuteAsync(operation, token, arguments);

        var caller = await store.ProfileAsync(token);
        var account = arguments["accountId"]?.GetValue<string>() ?? caller["id"]!.GetValue<string>();
        RefuseWhileLocalGameIsBusy();
        return await EditOnlineIdle(account, () => executor.ExecuteAsync(operation, token, arguments));
    }

    private static void AddTransportFacts(JsonObject status)
    {
        status["networkTransport"] = true;
        status["managementTransport"] = "loopback-http";
        status["gameTransport"] = settings.Online is { Enabled: true } ? "launcher-https" : "in-process";
        status["nativeMultiplayerValidated"] = OnlineGameService.NativeMultiplayerValidated;
        status["nativeMultiplayerValidationScope"] = OnlineGameService.NativeValidationScope;
    }

    private static HttpStatusCode StatusOf(Exception failure)
    {
        switch (failure)
        {
            case LocalSessionException:
                return HttpStatusCode.Unauthorized;
            case UnauthorizedAccessException:
                return HttpStatusCode.Forbidden;
            case SaveConflictException:
            case ManagementBusyException:
                return HttpStatusCode.Conflict;
            case JsonException:
            case InvalidDataException:
            case ArgumentException:
            case OverflowException:
            case InvalidOperationException:
                return HttpStatusCode.BadRequest;
            default:
                return HttpStatusCode.InternalServerError;
        }
    }

    private Task Answer(JsonNode? body, HttpStatusCode status)
    {
        return JsonReply(body is null ? "null" : body.ToJsonString(), (int)status);
    }

    /// <summary>
    /// A commander that a local offline game of this workspace has open may be edited only while that game shows its main menu.
    /// The bootstrapper leaves one launch receipt per game in the artifacts folder; a receipt of a game that still runs decides.
    /// </summary>
    private static void RefuseWhileLocalGameIsBusy()
    {
        var artifacts = settings.ArtifactsRoot;
        if (artifacts is null || !Directory.Exists(artifacts)) return;

        foreach (var launchFolder in Directory.GetDirectories(artifacts, "offline-game-*"))
        {
            var receipt = Path.Combine(launchFolder, "launch.json");
            if (!File.Exists(receipt)) continue;

            JsonObject launch;
            try { launch = JsonNode.Parse(File.ReadAllText(receipt))!.AsObject(); }
            catch (IOException) { continue; }

            var launchWorkspace = launch["workspace"]!.GetValue<string>();
            if (!Path.GetFullPath(launchWorkspace).Equals(settings.Workspace, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                if (!NativeGameProcess.IsRunningLaunch(launch, receipt)) continue;
                if (launch["nativeManagementSchema"]?.GetValue<int>() != 1)
                    throw new ManagementBusyException(AppText.Get("ManagementService.Text433"));
                var flow = Path.Combine(launchFolder, "logs", "native-game-flow.tsv");
                if (!File.Exists(flow)) throw new ManagementBusyException(AppText.Get("ManagementService.Text434"));
                if (!AtMainMenu(ReadWhileWritten(flow))) throw new ManagementBusyException(AppText.Get("ManagementService.Text435"));
            }
            catch (ArgumentException) { continue; }
        }
    }

    /// <summary>The whole file, opened so that the game may go on writing, replacing or removing it.</summary>
    private static string ReadWhileWritten(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>True when the newest flow line of the game's state file says it went from the main menu to the main menu.</summary>
    private static bool AtMainMenu(string flowLog)
    {
        string? newest = null;
        foreach (var line in flowLog.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Contains("\tFLOW\t", StringComparison.Ordinal)) newest = line;
        return newest is not null && newest.Trim().EndsWith("\tMainMenu\tMainMenu", StringComparison.Ordinal);
    }
}

/// <summary>An account cannot be changed or opened right now because a game has it in use.</summary>
internal sealed class ManagementBusyException : InvalidOperationException
{
    public ManagementBusyException(string message) : base(message) { }
}
