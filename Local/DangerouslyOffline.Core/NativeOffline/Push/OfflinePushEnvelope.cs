using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// The JSON envelope of a named push: <c>{"cmd":"&lt;subscription name&gt;", ...payload members at the root}</c>.
/// <para>EVIDENCE (client 334925; EDO-research/carrier-jump-arming-334925.md 1.2): the hub dispatcher 1D9CAC0 parses the PRIVMSG text as one JSON
/// object (root type 6, else "ServerAdminRegister: bad json in message"), reads the root member <c>"cmd"</c> (key string 523C3BC; only a JSON string
/// is accepted), looks it up exactly and case-sensitively in the subscription map (djb2) and calls the subscriber with the WHOLE parsed root. No other
/// gating: no sequence, timestamp, array wrapper, base64 or string-encoded JSON. An unknown name logs "ServerAdminRegister: Tag not found: %s".
/// So the payload members sit at the root beside "cmd" (bodysiteInstanceUpdate's handler 2383740 then descends into "current"; carrierUpdated's
/// 1450F40 reads root fleetCarrierId).</para>
/// <para>The former candidate shapes ({"type"|"message"|"name":n,...}, {n:payload} and their superset) never carry "cmd"; every push sent with
/// them was dropped (live v32: the refreshLogin probe got 0 of 5 confirmations). They are gone.</para>
/// </summary>
public static class OfflinePushEnvelope
{
    /// <summary>EVIDENCE: the root member that names the message (1D9CAC0, string 523C3BC).</summary>
    public const string NameMember="cmd";
    /// <summary>The only envelope (EDO_PUSH_ENVELOPE value and log field).</summary>
    public const string Shape="cmd";
    /// <summary>
    /// POLICY: the default encoder escapes every non-ASCII character (and HTML-sensitive ones) as a JSON unicode escape, so a push line is pure
    /// ASCII and a 4 KiB RecvRaw chunk boundary can never split a UTF-8 sequence; JSON readers decode the escapes to the same strings.
    /// </summary>
    private static readonly JsonSerializerOptions Compact=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.Default,WriteIndented=false};

    /// <summary>EDO_PUSH_ENVELOPE: empty/absent or "cmd" (any case, trimmed) is valid; anything else is false (the caller logs it and uses "cmd").</summary>
    public static bool ValidSetting(string? value)=>(value??"").Trim().ToLowerInvariant() is "" or Shape;

    /// <summary>Message names are the client's subscription names (ASCII letters, e.g. bodysiteInstanceUpdate, refreshLogin).</summary>
    public static bool ValidName(string? name)=>name is {Length:>0 and <=64}&&name.All(char.IsAsciiLetter);

    /// <summary>An ASCII IRC nick that cannot be mistaken for the client's special senders (json*, FBot) and fits NICK/USER lines.</summary>
    public static bool ValidNick(string? nick)=>nick is {Length:>0 and <=64}&&char.IsAsciiLetter(nick[0])
        &&nick.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-')&&!nick.StartsWith("json",StringComparison.OrdinalIgnoreCase)
        &&!string.Equals(nick,"FBot",StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One line of compact JSON: "cmd" first, then the payload members in their order (a payload member named "cmd" is dropped: the envelope's
    /// name always routes). Control characters are escaped by the serializer; the result never holds CR, LF or NUL.
    /// </summary>
    public static string Build(string name,string payloadJson)
    {
        if(!ValidName(name))throw new ArgumentException("Invalid push message name.",nameof(name));
        if(JsonNode.Parse(payloadJson) is not JsonObject payload)throw new ArgumentException("A push payload must be a JSON object.",nameof(payloadJson));
        var root=new JsonObject{[NameMember]=name};
        foreach(var (key,value) in payload)if(key!=NameMember)root[key]=value?.DeepClone();
        var text=root.ToJsonString(Compact);
        if(text.AsSpan().IndexOfAny('\r','\n','\0')>=0||!System.Text.Ascii.IsValid(text))throw new InvalidDataException("A push envelope must be one ASCII line.");
        return text;
    }

    /// <summary>
    /// The push line (no CRLF): <paramref name="sender"/> = ":jsoni-&lt;hex&gt;!...@host" (EVIDENCE 829780 _strnicmp("json", nick, 4); official
    /// sender nick jsoni-&lt;16 hex&gt;), <paramref name="target"/> = a system data channel #ed|x|sd|&lt;digits&gt; (official) or the commander's own nick.
    /// </summary>
    public static string Line(string sender,string target,string json)
    {
        if(!sender.StartsWith(":json",StringComparison.Ordinal)||sender.AsSpan().IndexOfAny(" \r\n\0")>=0)throw new ArgumentException("Invalid push sender.",nameof(sender));
        if(!ValidNick(target)&&!ValidSystemChannel(target))throw new ArgumentException("Invalid IRC push target.",nameof(target));
        return sender+" PRIVMSG "+target+" :"+json;
    }
    /// <summary>#ed|x|sd| followed by 1-20 decimal digits.</summary>
    public static bool ValidSystemChannel(string? target)=>target is {Length:>9 and <=29}&&target.StartsWith(OfflineIrcPeer.SystemChannelPrefix,StringComparison.Ordinal)
        &&target.AsSpan(OfflineIrcPeer.SystemChannelPrefix.Length).IndexOfAnyExceptInRange('0','9')<0;
}
