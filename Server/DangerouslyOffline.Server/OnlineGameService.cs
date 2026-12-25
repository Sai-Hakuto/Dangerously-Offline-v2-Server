using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed partial class OnlineGameService(Microsoft.AspNetCore.Http.HttpContext http, string requestBody, int bodyBytes) : HttpService(http)
{
    internal const bool NativeMultiplayerValidated=true;
    internal const string NativeValidationScope="pinned-odyssey-two-clients-loopback";
    /// <summary>The game host of this process. Program publishes it before the listener starts; tools set it by name.</summary>
    internal static OnlineGameHost Host = default!;
    private static readonly ConnectAdmission ConnectGate=new();
    /// <summary>Self-registration (docs/ONBOARDING.md); null until Program configures it. Mode off refuses every registration.</summary>
    internal static OnboardingRegistrar? Registrar;
    // Separate peer budget from connect, same bounds and failure backoff (a wrong invite code counts as a failed authentication).
    private static readonly ConnectAdmission RegisterGate=new();
    // The admin route's own budget: a tab that polls must never eat into the connect allowance.
    private static readonly ConnectAdmission AdminGate=new();
    private sealed class ConnectBodyTooLargeException : Exception { }
    /// <summary>The session token of the request: what follows the bearer scheme word and its one space; null for any other header.</summary>
    private string? Bearer
    {
        get
        {
            const string scheme="Bearer ";
            var header=Header("Authorization");
            return header is not null&&header.StartsWith(scheme,StringComparison.Ordinal) ? header.Substring(scheme.Length) : null;
        }
    }
    public Task Health()
    {
        var mode=Host.Capabilities.Mode;
        var body=new JsonObject{["service"]="DangerouslyOffline.Game", ["protocol"]=mode==GameServerCapabilities.RemoteSolo?GameServerCapabilities.CurrentProtocol:1,
            ["mode"]=mode, ["onlinePlayers"]=Host.OnlinePlayers, ["gameSilenceSeconds"]=Host.GameSilenceSeconds};
        if(mode==GameServerCapabilities.Shared)
        {
            body["nativeMultiplayerValidated"]=NativeMultiplayerValidated;
            body["nativeMultiplayerValidationScope"]=NativeValidationScope;
        }
        if(Host.Mods is {} mods)body["modSetRevision"]=mods.Active.Revision;   // docs/mods/SERVER-MODS-S1.md: only with EDO_SERVER_MODS
        return Send(body,200);
    }
    public async Task Capabilities()=>await Guard(async()=>
    {
        RequirePost();
        await Send(JsonSerializer.SerializeToNode(Host.Capabilities,GameLinkJson.Default.GameServerCapabilities)!,200);
    });
    public async Task Connect()=>await Guard(async()=>
    {
        RequirePost();
        var text=requestBody;
        var received=bodyBytes;
        if(received>ConnectBodyLimit)throw new ConnectBodyTooLargeException();
        // Counted against the peer before the body is parsed; given back when the route ends.
        using var attempt=ConnectGate.Begin(ClientIP);
        var parsed=JsonNode.Parse(text,documentOptions:new JsonDocumentOptions{MaxDepth=8})
            ?? throw new InvalidDataException("Connect requires a JSON object.");
        var input=parsed.AsObject();
        foreach(var member in input)
            if(Array.IndexOf(ConnectMembers,member.Key)<0)throw new InvalidDataException(AppText.Get("OnlineGameService.Text452"));
        var email=input["email"]?.GetValue<string>();
        var password=input["password"]?.GetValue<string>();
        var target=input["accountId"]?.GetValue<string>();
        var mode=input["mode"]?.GetValue<string>();
        var protocol=input["protocolVersion"]?.GetValue<int>();
        var build=input["nativeBuild"]?.GetValue<int>();
        // The launcher's gameplay set id of the server's mods (docs/mods/SERVER-MODS-S1.md section 5); a server without mod sets ignores it entirely.
        var modSetId=Host.Mods is null && Host.LayoutSetId is null ? null : input["modSetId"] switch{null=>null,JsonValue value when value.GetValueKind()==JsonValueKind.String=>value.GetValue<string>(),
            _=>throw new InvalidDataException("modSetId must be text.")};
        var fromThisMachine=IPAddress.TryParse(ClientIP,out var peer)&&IPAddress.IsLoopback(peer);
        OnlineGameLease lease;
        try
        {
            lease=await Host.OpenAsync(Bearer,email,password,target,fromThisMachine,mode,protocol,build,ClientIP,modSetId);
            attempt.Succeeded();
        }
        catch(DangerouslyOffline.Core.Mods.ServerModsException refused){throw refused.In(RequestLanguage);}   // not a failed guess
        catch(Exception refused) when(LoginThrottle.IsFailedGuess(refused))
        {
            // Only a wrong guess counts against the peer; a full server or a busy save does not.
            attempt.AuthenticationFailed();
            throw;
        }
        await Send(JsonSerializer.SerializeToNode(lease,GameLinkJson.Default.OnlineGameLease)!,200);
    });
    private const int ConnectBodyLimit=8192;
    private static readonly string[] ConnectMembers=["email","password","accountId","mode","protocolVersion","nativeBuild","modSetId"];
    /// <summary>
    /// POST {email,password}: the launcher's read-only commander card (REWORK-SPEC.md section 9). Same credentials, admission gate and failure
    /// backoff as connect (a wrong password counts as a failed authentication), body cap 8192 bytes, never logged; opens no game lease.
    /// </summary>
    public async Task Summary()=>await Guard(async()=>
    {
        RequirePost();
        var body=requestBody;
        if(bodyBytes>8192)
            throw new ConnectBodyTooLargeException();
        using var attempt=ConnectGate.Begin(ClientIP);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4})?.AsObject()
            ?? throw new InvalidDataException("Summary requires a JSON object.");
        if(input.Any(pair=>pair.Key is not("email" or "password"))||input["email"] is not JsonValue||input["password"] is not JsonValue)
            throw new InvalidDataException("Summary accepts only email and password.");
        JsonNode summary;
        try{summary=await Host.SummaryAsync(input["email"]!.GetValue<string>(),input["password"]!.GetValue<string>(),ClientIP);attempt.Succeeded();}
        catch(Exception error) when(LoginThrottle.IsFailedGuess(error))
        {attempt.AuthenticationFailed();throw;}
        // Only a server that can answer the admin route announces the role (docs/SERVER-ADMIN-TAB.md); the mods operations count (SERVER-MODS-S1.md 1).
        if(Host.Admin is not {Available:true}&&Host.Mods is null)summary.AsObject().Remove("administrator");
        await Send(summary,200);
    });
    /// <summary>
    /// POST {email,password,operation:"status"|"rescue",dryRun?,requestId?}: alarm mode, the commander rescue (docs/ALARM-MODE.md section 5).
    /// Same credentials, admission budget, failure backoff, body cap and logging as <c>summary</c>. 404 unavailable while EDO_ALARM_MODE is off.
    /// </summary>
    public async Task Alarm()=>await Guard(async()=>
    {
        RequirePost();
        var body=requestBody;
        if(bodyBytes>8192)
            throw new ConnectBodyTooLargeException();
        if(!Host.AlarmMode)throw new NativeAlarmException(404,"unavailable","Alarm mode is off.");
        using var attempt=ConnectGate.Begin(ClientIP);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4})?.AsObject()
            ?? throw new InvalidDataException("Alarm requires a JSON object.");
        if(input.Any(pair=>pair.Key is not("email" or "password" or "operation" or "dryRun" or "requestId"))
            ||input["email"] is not JsonValue||input["password"] is not JsonValue||input["operation"] is not JsonValue operationValue
            ||!operationValue.TryGetValue<string>(out var operation)||operation is not("status" or "rescue"))
            throw new InvalidDataException("Alarm accepts email, password, operation (status or rescue), dryRun and requestId.");
        var dryRun=true;
        if(input["dryRun"] is {} dryNode&&(dryNode is not JsonValue dryValue||!dryValue.TryGetValue(out dryRun)))
            throw new InvalidDataException("Alarm dryRun must be true or false.");
        string? requestId=null;
        if(input["requestId"] is {} idNode&&(idNode is not JsonValue idValue||!idValue.TryGetValue(out requestId)))
            throw new InvalidDataException("Alarm requestId must be a string.");
        var email=input["email"]!.GetValue<string>();var password=input["password"]!.GetValue<string>();
        JsonNode reply;
        try
        {
            reply=operation=="status"
                ?await Host.AlarmStatusAsync(email,password,ClientIP)
                :await Host.AlarmRescueAsync(email,password,ClientIP,dryRun,requestId);
            attempt.Succeeded();
        }
        catch(Exception error) when(LoginThrottle.IsFailedGuess(error))
        {attempt.AuthenticationFailed();throw;}
        await Send(reply,200);
    });
    /// <summary>
    /// POST {email,password}: the pilots of a login for the launcher's sign-in to an existing pilot (docs/release/RELEASE-ONBOARDING-SPEC.md 2.5, 3.3):
    /// <c>{schema:1, commanders:[card]}</c>, each card the <c>summary</c> reply. One entry until several pilots per login exist; the shape does not
    /// change then. Same credentials, admission budget, failure backoff, body cap and logging as <c>summary</c>; opens no game lease.
    /// </summary>
    public async Task Commanders()=>await Guard(async()=>
    {
        RequirePost();
        var body=requestBody;
        if(bodyBytes>8192)
            throw new ConnectBodyTooLargeException();
        using var attempt=ConnectGate.Begin(ClientIP);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4})?.AsObject()
            ?? throw new InvalidDataException("Commanders requires a JSON object.");
        if(input.Any(pair=>pair.Key is not("email" or "password"))||input["email"] is not JsonValue||input["password"] is not JsonValue)
            throw new InvalidDataException("Commanders accepts only email and password.");
        JsonNode card;
        try{card=await Host.SummaryAsync(input["email"]!.GetValue<string>(),input["password"]!.GetValue<string>(),ClientIP);attempt.Succeeded();}
        catch(Exception error) when(LoginThrottle.IsFailedGuess(error))
        {attempt.AuthenticationFailed();throw;}
        if(Host.Admin is not {Available:true}&&Host.Mods is null)card.AsObject().Remove("administrator");
        await Send(new JsonObject{["schema"]=1,["commanders"]=new JsonArray(card)},200);
    });
    /// <summary>
    /// POST {email,password,operation,arguments[,language]}: the launcher's server admin tab (docs/SERVER-ADMIN-TAB.md). Every call signs in again and requires the Administrator role,
    /// never logged, body cap 16 KiB, its own admission budget. A wrong password is 401 and a failed guess; correct credentials without the role are 403 and not one.
    /// The texts of the reply are English unless the language ("language" at the top or, as the launcher sends it, in "arguments") is Russian; refusals raised
    /// before the body is read are always English. Operations named <c>mods.*</c> (docs/mods/SERVER-MODS-S1.md) need the mods store, not the settings tab:
    /// with only one of the two, the operations of the other answer 404 <c>unavailable</c> once the body is read.
    /// </summary>
    public async Task Admin()=>await Guard(async()=>
    {
        RequirePost();
        var admin=Host.Admin is {Available:true} available ? available : null;
        var mods=Host.Mods;
        if(admin is null&&mods is null)
            throw new DangerouslyOffline.Core.Settings.ServerAdminException(404,"unavailable",DangerouslyOffline.Core.Settings.ServerSettingsAdmin.Unavailable);
        var body=requestBody;
        if(bodyBytes>16384)
            throw new DangerouslyOffline.Core.Settings.ServerAdminException(413,"too_large","The request is too large.");
        using var attempt=AdminGate.Begin(ClientIP);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=8})?.AsObject() ?? throw new InvalidDataException("Admin requires a JSON object.");
        if(input.Any(pair=>pair.Key is not("email" or "password" or "operation" or "arguments" or "language"))||input["email"] is not JsonValue||input["password"] is not JsonValue||input["operation"] is not JsonValue
            ||input["arguments"] is not(null or JsonObject))
            throw new InvalidDataException("Admin accepts only email, password, operation, arguments and language.");
        var arguments=input["arguments"]?.AsObject()??[];
        var language=AdminLanguageOf(input["language"])??AdminLanguageOf(arguments["language"]);
        var operation=AdminText(input["operation"]);
        var modsOperation=operation is not null&&operation.StartsWith("mods.",StringComparison.Ordinal);
        if(modsOperation&&mods is null)RequireMods(language);
        if(!modsOperation&&admin is null)
            throw new DangerouslyOffline.Core.Settings.ServerAdminException(404,"unavailable",DangerouslyOffline.Core.Settings.ServerSettingsAdmin.Unavailable,
                DangerouslyOffline.Core.Settings.ServerSettingsAdmin.UnavailableRu).In(language);
        string actor;
        try{actor=await Host.AdministratorAccountAsync(AdminText(input["email"])??"",AdminText(input["password"])??"",ClientIP);attempt.Succeeded();}
        catch(Exception error) when(LoginThrottle.IsFailedGuess(error)&&error is not DangerouslyOffline.Core.Settings.AdminDeniedException)
        {attempt.AuthenticationFailed();throw;}
        catch(DangerouslyOffline.Core.Settings.AdminDeniedException) when(DangerouslyOffline.Core.Settings.AdminLanguage.IsRussian(language))
        {throw new DangerouslyOffline.Core.Settings.AdminDeniedException(language);}
        if(modsOperation){await Send(await ModsAdmin(mods!,actor,operation!,arguments,language),200);return;}
        var revision=AdminText(arguments["revision"]);
        var reply=operation switch
        {
            "read"=>await admin!.ReadAsync(language),
            "stage"=>await admin!.StageAsync(actor,AdminChanges(arguments["changes"]),revision,language),
            "discard"=>await admin!.DiscardAsync(actor,revision,language),
            "apply"=>await admin!.ApplyAsync(actor,revision,language),
            "restart"=>await admin!.RestartAsync(actor,language),
            // The live "accept new pilots" switch (spec 3.2): not a staged setting, no restart. arguments.accepting true/false sets it; absent reads it.
            "registration"=>await AdminRegistration(actor,arguments["accepting"]),
            _=>throw new InvalidDataException("Unknown admin operation.")
        };
        await Send(reply,200);
    });
    private static async Task<JsonNode> AdminRegistration(string actor,JsonNode? accepting)
    {
        var registrar=Registrar??throw new InvalidDataException("Registration is not configured on this server.");
        if(accepting is null)return await registrar.StatusForAsync(actor);
        if(accepting is not JsonValue value||!value.TryGetValue<bool>(out var on))throw new InvalidDataException("accepting must be true or false.");
        return await registrar.SetAcceptingForAsync(actor,on);
    }
    private static string? AdminText(JsonNode? node)=>node switch{null=>null,JsonValue value when value.TryGetValue<string>(out var text)=>text,_=>throw new InvalidDataException("Expected text.")};
    /// <summary>The optional admin language: only short text counts, anything else (absent, a number, an object, a long string) is English and never a refusal.</summary>
    private static string? AdminLanguageOf(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)&&text.Length<=16?text:null;
    private static List<DangerouslyOffline.Core.Settings.AdminSettingChange> AdminChanges(JsonNode? node)
    {
        if(node is not JsonArray rows)throw new InvalidDataException("Changes must be a list.");
        var changes=new List<DangerouslyOffline.Core.Settings.AdminSettingChange>(rows.Count);
        foreach(var row in rows)
        {
            if(row is not JsonObject item||item["name"] is not JsonValue||item.Any(pair=>pair.Key is not("name" or "value")))throw new InvalidDataException("Each change has a name and a value.");
            changes.Add(new(AdminText(item["name"])!,AdminText(item["value"])));
        }
        return changes;
    }
    /// <summary>
    /// GET or POST: whether the server accepts new pilots and, while it does, the onboarding choices the launcher renders. Read only: it validates
    /// nothing and never reads the state file (the gate keeps the live switch in memory). Not accepting: <c>{"registration":"off","accepting":false}</c>.
    /// </summary>
    public async Task Onboarding()=>await Guard(async()=>
    {
        if(Context.Request.Method is not("GET" or "POST"))throw new InvalidDataException(AppText.Get("OnlineGameService.Text454"));
        await Send(Registrar?.Options()??new JsonObject{["registration"]=RegistrationModes.Off,["accepting"]=false},200);
    });
    /// <summary>
    /// POST: creates an account with a blank starter commander; the first pilot of a workspace becomes Administrator (decided in the store
    /// transaction). Order (docs/release/RELEASE-ONBOARDING-SPEC.md 3.2): method, body cap, the peer budget (before parsing or hashing), then the
    /// gate: not accepting is 403 <c>closed</c>; a wrong invite code counts as a failed authentication.
    /// </summary>
    public async Task Register()=>await Guard(async()=>
    {
        RequirePost();
        var body=requestBody;
        if(bodyBytes>8192)
            throw new ConnectBodyTooLargeException();
        using var attempt=RegisterGate.Begin(ClientIP);
        if(Registrar is not {Accepting:true} registrar)throw new RegistrationClosedException();
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4})?.AsObject()
            ?? throw new InvalidDataException("Registration requires a JSON object.");
        JsonNode created;
        try{created=await registrar.RegisterAsync(input);attempt.Succeeded();}
        catch(RegistrationInviteException){attempt.AuthenticationFailed();throw;}
        OfflineDiagnostics.Current?.Write("info","online.registration","account.registered","Self-registered commander created.",
            new Dictionary<string,string?>{["account"]=created["account"]?["id"]?.GetValue<string>(),["role"]=created["account"]?["role"]?.GetValue<string>(),
                ["start"]=created["start"]?.GetValue<string>(),["ship"]=created["ship"]?.GetValue<string>()});
        await Send(created,201);
    });
    public async Task Invoke()=>await Guard(async()=>
    {
        RequirePost();
        var token=Bearer;
        // The token is checked first: without a live session the body is never looked at.
        Host.RequireLiveBearer(token);
        var call=JsonSerializer.Deserialize(requestBody,GameLinkJson.Default.GameLinkRequest)
            ?? throw new InvalidDataException(AppText.Get("OnlineGameService.Text453"));
        var answer=await Host.ExecuteAsync(token,call);
        await Send(JsonSerializer.SerializeToNode(answer,GameLinkJson.Default.GameLinkReply)!,200);
    });
    public async Task Disconnect()=>await Guard(async()=>
    {
        RequirePost();
        await Host.CloseAsync(Bearer);
        await Send(new JsonObject{["closed"]=true},200);
    });
    private void RequirePost()
    {
        if(Context.Request.Method!="POST")throw new InvalidDataException(AppText.Get("OnlineGameService.Text454"));
    }
    /// <summary>Runs a route in the language of its request and turns any failure into the one error shape of this listener.</summary>
    private async Task Guard(Func<Task> action)
    {
        using var requestLanguage=AppText.UseLanguage(Header("Accept-Language"));
        if(Bearer is {Length:64} lease)OfflineDiagnostics.Current?.RegisterSecret(lease);
        try{await action();}
        catch(Exception failure)
        {
            var status=StatusOf(failure);
            var retryAfter=failure switch
            {
                ConnectThrottledException throttled=>throttled.RetryAfterSeconds,
                LoginThrottledException throttled=>throttled.RetryAfterSeconds,
                _=>(int?)null
            };
            if(retryAfter is {} seconds)SetReplyHeader("Retry-After",seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            OfflineDiagnostics.Current?.Write(status==500?"error":"warning","online.api","request.rejected","Online game request rejected.",
                new Dictionary<string,string?>{["correlationId"]=Context.TraceIdentifier,["status"]=status.ToString(System.Globalization.CultureInfo.InvariantCulture)},failure);
            var message=status switch
            {
                413 when failure is not DangerouslyOffline.Core.Mods.ServerModsException=>"Connect body exceeds 8192 UTF-8 bytes.",
                500=>AppText.Get("OnlineGameService.Text455"),
                _=>failure.Message
            };
            var reply=new JsonObject{["error"]=message,["code"]=CodeOf(failure),["correlationId"]=Context.TraceIdentifier};
            // An upload offset refusal tells the launcher where to resume (docs/mods/SERVER-MODS-S1.md section 5).
            if(failure is DangerouslyOffline.Core.Mods.ServerModsException{Received:{} received})reply["received"]=received;
            await Send(reply,status);
        }
    }
    private static int StatusOf(Exception failure)=>failure switch
    {
        DangerouslyOffline.Core.Settings.ServerAdminException admin=>admin.Status,
        DangerouslyOffline.Core.Mods.ServerModsException mods=>mods.Status,
        NativeAlarmException alarm=>alarm.Status,
        PilotEditorException editor=>editor.Status,
        ConnectThrottledException or LoginThrottledException=>429,
        ConnectBodyTooLargeException=>413,
        LocalSessionException=>401,
        UnauthorizedAccessException=>403,
        SaveConflictException=>409,
        JsonException or ArgumentException or InvalidDataException or OverflowException=>400,
        InvalidOperationException=>409,
        _=>500
    };
    private static string CodeOf(Exception failure)=>failure switch
    {
        DangerouslyOffline.Core.Settings.ServerAdminException admin=>admin.Code,
        DangerouslyOffline.Core.Mods.ServerModsException mods=>mods.Code,
        NativeAlarmException alarm=>alarm.Code,
        PilotEditorException editor=>editor.Code,
        DangerouslyOffline.Core.Settings.AdminDeniedException=>"not_admin",
        SaveConflictException=>"save_conflict",
        RegistrationInviteException=>"invite_rejected",
        RegistrationClosedException=>RegistrationClosedException.Code,
        RegistrationConflictException conflict=>conflict.Code,
        LoginThrottledException=>"sign_in_throttled",
        _=>"request_rejected"
    };
    private void SetReplyHeader(string name,string value)
    {
        Context.Response.Headers[name]=value;
    }
    private Task Send(JsonNode value,int status)
    {
        var text=value.ToJsonString();
        // Large replies travel gzip-compressed when the launcher offers it (ReplyCompression: the login digests over a slow link).
        if(ReplyCompression.Accepts(Header("Accept-Encoding"))&&ReplyCompression.Compress(text) is {} packed)
        {
            Context.Response.Headers["Content-Encoding"]="gzip";
            Context.Response.Headers["Vary"]="Accept-Encoding";
            return JsonReply(packed,status);
        }
        return JsonReply(text,status);
    }
}
