using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;
using DangerouslyOffline.Core.Mods;

namespace DangerouslyOffline.Server;

/// <summary>
/// Server-owned mod sets, phase S1 (docs/mods/SERVER-MODS-S1.md section 5): the player download (<c>/game/mods/session</c>, <c>/game/mods/chunk</c>),
/// the admin upload (<c>/game/mods/upload</c>) and the <c>mods.*</c> operations of <c>/game/admin</c>. Without EDO_SERVER_MODS every route here
/// answers 404 <c>unavailable</c>. Never logged; every route goes through <see cref="Guard"/>. The upload and chunk routes are authenticated by their
/// token alone (no password, no admission budget): a token is 32 random bytes, bound to its account and content, and lives ten minutes.
/// Refusal texts are English unless the request's Accept-Language (or, for <c>mods.*</c>, the admin language) is Russian.
/// </summary>
public partial class OnlineGameService
{
    /// <summary>The upload route's body cap: one 256 KiB chunk in base64 (about 342 KiB) with its token and offset.</summary>
    internal const int ModsUploadBodyLimit = 400 * 1024;
    private const int ModsSmallBodyLimit = 8192;

    private string? RequestLanguage => Header("Accept-Language");

    private static ServerModStore RequireMods(string? language) => Host.Mods
        ?? throw new ServerModsException(404, "unavailable", "Server mods are not available on this server.", "Моды сервера недоступны на этом сервере.").In(language);

    /// <summary>POST {email,password} (body ≤ 8192): a read-only download token bound to the account and the active manifest, and that manifest's text.
    /// Credentials, admission budget and failure backoff as <c>summary</c>.</summary>
    public async Task ModsSession()=>await Guard(async()=>
    {
        RequirePost();
        var mods=RequireMods(RequestLanguage);
        var body=requestBody;
        if(bodyBytes>ModsSmallBodyLimit)throw new ConnectBodyTooLargeException();
        using var attempt=ConnectGate.Begin(ClientIP);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4})?.AsObject()
            ?? throw new InvalidDataException("A mods session requires a JSON object.");
        if(input.Any(pair=>pair.Key is not("email" or "password"))||input["email"] is not JsonValue||input["password"] is not JsonValue)
            throw new InvalidDataException("A mods session accepts only email and password.");
        string account;
        try{account=await Host.SignedInAccountAsync(input["email"]!.GetValue<string>(),input["password"]!.GetValue<string>(),ClientIP);attempt.Succeeded();}
        catch(Exception error) when(LoginThrottle.IsFailedGuess(error))
        {attempt.AuthenticationFailed();throw;}
        await Send(mods.OpenSession(account),200);
    });

    /// <summary>POST {token,sha256,offset} (body ≤ 8192): up to 1 MiB (decoded) of a package of the token's manifest, as base64.</summary>
    public async Task ModsChunk()=>await Guard(async()=>
    {
        RequirePost();
        var language=RequestLanguage;
        var mods=RequireMods(language);
        var input=ModsBody(ModsSmallBodyLimit,["token","sha256","offset"],language);
        // The token is never logged; the store registered it as a secret when it minted it (not here: anyone can send 64 characters).
        var token=ModsText(input["token"]);
        try{await Send(await mods.ReadChunkAsync(token,ModsText(input["sha256"]),ModsWhole(input["offset"])??-1),200);}
        catch(ServerModsException refused){throw refused.In(language);}
    });

    /// <summary>POST {token,offset,data} (body ≤ 400 KiB): the next upload chunk of <c>mods.upload.begin</c>, strictly in order.</summary>
    public async Task ModsUpload()=>await Guard(async()=>
    {
        RequirePost();
        var language=RequestLanguage;
        var mods=RequireMods(language);
        var input=ModsBody(ModsUploadBodyLimit,["token","offset","data"],language);
        var token=ModsText(input["token"]);
        await Send(await mods.UploadChunkAsync(token,ModsWhole(input["offset"])??-1,ModsText(input["data"]),language),200);
    });

    /// <summary>The <c>mods.*</c> operations of the admin route, after its sign-in and Administrator check.</summary>
    private static async Task<JsonNode> ModsAdmin(ServerModStore mods,string actor,string operation,JsonObject arguments,string? language)=>operation switch
    {
        "mods.read"=>await mods.ReadAsync(language),
        "mods.upload.begin"=>await mods.BeginUploadAsync(actor,ModsText(arguments["kind"]),ModsText(arguments["sha256"]),ModsWhole(arguments["bytes"])??0,language),
        "mods.stage"=>await mods.StageAsync(actor,ModsText(arguments["draft"]),ModsRevision(arguments["baseRevision"])
            ?? throw new ServerModsException(400,"invalid_request","baseRevision is required.","Нужен baseRevision.").In(language),language),
        "mods.discard"=>await mods.DiscardAsync(actor,ModsRevision(arguments["revision"]),language),
        "mods.apply"=>await mods.ApplyAsync(actor,ModsRevision(arguments["revision"]),language),
        _=>throw new InvalidDataException("Unknown admin operation.")
    };

    /// <summary>A small JSON object body with exactly the known members (any may be absent), within the route's byte cap.</summary>
    private JsonObject ModsBody(int limit,string[] members,string? language)
    {
        var body=requestBody;
        if(bodyBytes>limit)
            throw new ServerModsException(413,"too_large",$"The request exceeds {limit} bytes.",$"Запрос больше {limit} байт.").In(language);
        var input=JsonNode.Parse(body,documentOptions:new(){MaxDepth=4}) as JsonObject
            ?? throw new ServerModsException(400,"invalid_request","The request must be a JSON object.","Запрос должен быть объектом JSON.").In(language);
        if(input.Any(pair=>Array.IndexOf(members,pair.Key)<0))
            throw new ServerModsException(400,"invalid_request","The request has unknown members.","В запросе неизвестные поля.").In(language);
        return input;
    }

    private static string? ModsText(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>A whole JSON number, or null when absent; anything else is a 400.</summary>
    private static long? ModsWhole(JsonNode? node)=>node switch
    {
        null=>null,
        JsonValue value when value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<long>(out var whole)=>whole,
        _=>throw new InvalidDataException("Expected a whole number.")
    };

    private static int? ModsRevision(JsonNode? node)=>ModsWhole(node) is {} revision ? revision is >= 0 and <= int.MaxValue ? (int)revision : throw new InvalidDataException("Expected a revision.") : null;
}
