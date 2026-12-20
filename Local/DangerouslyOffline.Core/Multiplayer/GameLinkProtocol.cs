using System.Text.Json.Serialization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

public sealed record GameDatagram(
    ushort ClientPort,
    ushort Port,
    byte[] Payload);
public sealed record GameLinkRequest(string Kind,string? Method=null,string? Path=null,Dictionary<string,string>? Fields=null,byte[]? Body=null,GameDatagram[]? Datagrams=null)
{
    /// <summary>A native data request ("data" kind) in the one shape the server accepts (<see cref="IsDataShape"/>): fields and body are always
    /// present (an empty body for a GET). Owner run 2026-11-16: the navigator executor built its poll without a body, the server answered 400
    /// "The data request is malformed: its fields and body are required." to every poll, and the executor never reached the navigator route.</summary>
    public static GameLinkRequest Data(string method,string path,Dictionary<string,string> fields,byte[]? body=null)
        =>new("data",method,path,fields,body??[]);
    /// <summary>The server's shape check of a "data" request (OnlineGameHost.ExecuteAsync): method, path, fields and body present, no datagrams.</summary>
    public static bool IsDataShape(GameLinkRequest request)
        =>request.Method is not null&&request.Path is not null&&request.Fields is not null&&request.Body is not null&&request.Datagrams is null;
}
public sealed record GameLinkReply(int Status,string Payload="",GameDatagram[]? Datagrams=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] byte[]? Binary=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ContentType=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? LastModified=null)
{
    /// <summary>Carry the native response without changing its status, body kind or validators.</summary>
    public static GameLinkReply FromNative(NativeDataReply reply)
        =>new(reply.Status,reply.Payload,Binary:reply.Binary,ContentType:reply.ContentType,LastModified:reply.LastModified);
    public NativeDataReply ToNative()=>new(Status,Payload,LastModified,Binary,ContentType);
}
public sealed record OnlineServerProfile(
    string Address,
    string CertificateSha256);
public sealed record OnlineGameLease(string Token,string AccountId,ulong RunId,string Commander,uint NativeUserId,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Mode=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? ProtocolVersion=null);

/// <summary>The active server mod set as capabilities announce it (docs/mods/SERVER-MODS-S1.md section 5): counts and hashes only, no package names.</summary>
public sealed record GameServerModSet(int Revision, string GameplaySetId, string ManifestSha256, int Packages, long Bytes, bool Gameplay, bool Lab);

public sealed record GameServerCapabilities(int ProtocolVersion, int NativeBuild, string Mode, string[] Features, int MaxPlayers)
{
    public const string RemoteSolo = "remote-solo";
    /// <summary>The feature of a server that owns a mod set (EDO_SERVER_MODS); it comes with <see cref="ModSet"/>.</summary>
    public const string ServerModsFeature = "server-mods-v1";
    /// <summary>The active mod set; null (and absent from the JSON) on a server without mod sets, so an older launcher sees the reply it always saw.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GameServerModSet? ModSet { get; init; }
    public const string Shared = "shared";
    public const int CurrentProtocol = 3;
    public const int CurrentNativeBuild = 334925;
    /// <summary>The native builds this server accepts on a remote-solo connect. Build 334925 (v1) keeps working;
    /// 337337 (v2, "Law and Disorder") is added next to it. An unknown build is refused, never silently substituted.</summary>
    public static bool SupportsNativeBuild(int build) => build == 334925 || NativeClientBuild.IsLawAndDisorder((uint)build);
    /// <summary>The recognized client record of an accepted native build.</summary>
    public static NativeClientBuild BuildOf(int build) => NativeClientBuild.FromVersion((uint)build);
    private static readonly string[] RequiredSoloFeatures = ["binary-replies", "response-validators", "solo-data", "solo-world", "exclusive-session", "irc-relay-v1"];

    public static GameServerCapabilities ForServer(string mode, int maxPlayers) => new(CurrentProtocol, CurrentNativeBuild,
        mode, mode == RemoteSolo ? [.. RequiredSoloFeatures] : ["binary-replies", "response-validators", "shared-world"], maxPlayers);

    public void RequireRemoteSolo()
    {
        if (ProtocolVersion != CurrentProtocol || !SupportsNativeBuild(NativeBuild) || Mode != RemoteSolo || MaxPlayers != 1 ||
            Features is null || RequiredSoloFeatures.Except(Features, StringComparer.Ordinal).Any())
            throw new InvalidDataException("The game server does not support the required remote-solo protocol, build or features.");
    }
}
public sealed record OnlineLaunch(
    OnlineServerProfile Server,
    OnlineGameLease Lease);
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GameLinkRequest)),
 JsonSerializable(typeof(GameLinkReply)),
 JsonSerializable(typeof(OnlineServerProfile)),
 JsonSerializable(typeof(OnlineGameLease)),
 JsonSerializable(typeof(GameServerCapabilities)),
 JsonSerializable(typeof(OnlineLaunch))]
public partial class GameLinkJson
    : JsonSerializerContext
{
}
