using System.Security.Cryptography;

namespace DangerouslyOffline.Core;

/// <summary>
/// A stored vessel ordered to another market by PUT commander/ship/transfer. The vessel's Location and
/// MarketLocation already name the destination (the official server moves the ship at order time); it stays
/// unusable until <see cref="Arrival"/> (unix seconds). <see cref="Cost"/> is the debited price, kept only so an
/// identical client retry can be recognised. An entry whose arrival has passed is inert and pruned on later writes.
/// </summary>
public sealed record NativeShipTransit(long Arrival,long Cost) : StateRecord
{
    internal static void Validate(IReadOnlyDictionary<uint,NativeShipTransit>? transits,NativeSavegameSnapshot snapshot)
    {
        if(transits is null||transits.Count>snapshot.Vessels.Count)throw new ArgumentException("Invalid native ship transits.");
        foreach(var (id,transit) in transits)
            if(transit is null||transit.Arrival<=0||transit.Cost<0||!snapshot.Vessels.Any(ship=>ship.Id==id&&ship.ParentShipId is null))
                throw new ArgumentException("Invalid native ship transit entry.");
    }
}

/// <summary>
/// One inbox message. Subject and body hold the plain text; the wire carries them as lowercase hex of their UTF-8 bytes.
/// Server-authored messages keep the constant captured fields (from "", messageType 0, icon ""); client-authored ones
/// (PUT inbox, e.g. mission mails) also store from, messageType, icon and factionId. capabilities null and
/// hasAudioLocal 1 are constant. See testing_tools/living-world/backend/SHIP-TRANSFER.md and MISSIONS.md.
/// </summary>
public sealed record NativeInboxMessage : StateRecord
{
    /// <summary>Bound on persisted messages; the oldest are dropped first.</summary>
    internal const int MaximumMessages=100;
    /// <summary>Characters per subject/body (client mission mails carry a hex-encoded JSON body).</summary>
    internal const int MaximumText=16384;
    internal const int MaximumShortText=512;
    /// <summary>Bound on the serialized inbox (JSON characters with the default escaping). The inbox travels inside SaveJson, which the
    /// hot save module caps at 4 MiB; this keeps it well below that. The oldest read mails are evicted first, then the oldest.</summary>
    internal const int MaximumSerializedChars=512*1024;
    public required string Id{get;init;}
    public required ulong Uid{get;init;}
    public required long Date{get;init;}
    public required string Subject{get;init;}
    public required string Body{get;init;}
    public required long EmbargoDate{get;init;}
    public required bool Read{get;init;}
    public string From{get;init;}="";
    public int MessageType{get;init;}
    public string Icon{get;init;}="";
    /// <summary>Mission thread from the client or mission host. Null on older saves.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ulong? MissionId{get;init;}
    /// <summary>Emitted as factionId when present (captured on mission-related mails).</summary>
    public ulong? FactionId{get;init;}
    /// <summary>
    /// The system a server-authored archive mail came from (captured tourist-beacon mail, full-20261029-213852 19:03:27Z). When set the
    /// item carries originSystemAddress after embargoDate and hasAudioTTS/hasAudioLocal 0 (false) instead of the constant hasAudioLocal 1.
    /// Absent (null) in older files and on every other mail, whose output is unchanged.
    /// </summary>
    public ulong? OriginSystemAddress{get;init;}

    /// <summary>
    /// The uid as the client can read it. It parses the text as a signed 64-bit number and clamps, so every uid from 2^63 up became the same letter:
    /// some never showed, others showed as copies and could not be deleted (2026-12-24). Official uids stay below 2^63. Letters stored with a larger
    /// uid keep it in the save and are served with the top bit cleared.
    /// </summary>
    internal static ulong WireUid(ulong uid)=>Math.Max(1,uid&long.MaxValue);
    /// <summary>Captured ids are 24 hex digits whose first 8 are the message date; the rest are random here.</summary>
    internal static NativeInboxMessage Create(IReadOnlyList<NativeInboxMessage> existing,long date,long embargo,string subject,string body)
    {
        string id;ulong uid;
        do
        {
            var random=RandomNumberGenerator.GetBytes(16);
            id=((uint)date).ToString("x8",System.Globalization.CultureInfo.InvariantCulture)+Convert.ToHexString(random,0,8).ToLowerInvariant();
            uid=WireUid(BitConverter.ToUInt64(random,8));
        } while(existing.Any(value=>value.Id==id||WireUid(value.Uid)==uid));
        return new(){Id=id,Uid=uid,Date=date,Subject=subject,Body=body,EmbargoDate=embargo,Read=false};
    }
    /// <summary>
    /// Newest first, bounded by count and by serialized size: the new message is prepended, then the oldest read messages and
    /// after them the oldest messages are dropped. Messages in <paramref name="keep"/> (and the new one) are never dropped; when
    /// the bound cannot be met without them an ArgumentException is thrown.
    /// </summary>
    internal static IReadOnlyList<NativeInboxMessage> Prepend(IReadOnlyList<NativeInboxMessage> inbox,NativeInboxMessage message,IReadOnlySet<string>? keep=null)
    {
        var output=new List<NativeInboxMessage>(inbox.Count+1){message};output.AddRange(inbox);
        bool Removable(NativeInboxMessage value)=>value.Id!=message.Id&&keep?.Contains(value.Id)!=true;
        while(output.Count>MaximumMessages||SerializedChars(output)>MaximumSerializedChars)
        {
            var victim=output.LastOrDefault(value=>value.Read&&Removable(value))??output.LastOrDefault(Removable)
                ??throw new ArgumentException("The inbox cannot hold this message.");
            output.Remove(victim);
        }
        return output;
    }
    // Generated metadata (NativeAOT): the parameterless reflection overload is not trim-safe. Same length as the former default options:
    // camelCase only changes the first letter of each name, the encoder and null handling are the defaults in both.
    internal static int SerializedChars(IReadOnlyList<NativeInboxMessage> inbox)=>System.Text.Json.JsonSerializer.Serialize(inbox,CoreJsonContext.Default.IReadOnlyListNativeInboxMessage).Length;
    internal static string Hex(string text)=>Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(text)).ToLowerInvariant();

    internal static void Validate(IReadOnlyList<NativeInboxMessage>? inbox)
    {
        if(inbox is null||inbox.Count>MaximumMessages||inbox.Any(value=>value is null)
            ||inbox.Select(value=>value.Id).Distinct(StringComparer.Ordinal).Count()!=inbox.Count||inbox.Select(value=>value.Uid).Distinct().Count()!=inbox.Count)
            throw new ArgumentException("Invalid native inbox.");
        if(SerializedChars(inbox)>MaximumSerializedChars)throw new ArgumentException("Native inbox exceeds its serialized bound.");
        foreach(var message in inbox)
            if(message.Id is not {Length:24}||!message.Id.All(c=>c is >='0' and <='9' or >='a' and <='f')||message.Uid==0||message.Date<0||message.EmbargoDate<0
                ||!Text(message.Subject,MaximumText,true)||!Text(message.Body,MaximumText,true)||!Text(message.From,MaximumShortText)||!Text(message.Icon,MaximumShortText)
                ||message.MessageType is <0 or >1000||message.FactionId==0||message.OriginSystemAddress==0)
                throw new ArgumentException("Invalid native inbox message.");
        // Captured client-authored mission mails (12 of 12) wrap a subject segment in U+000E ... U+000F (the client's text markup).
        // Subject and body are hex-encoded on every wire (XML and JSON), so only they may hold these two; From and Icon are sent raw.
        static bool Text(string? value,int maximum,bool markup=false)=>value is not null&&value.Length<=maximum
            &&!value.Any(c=>char.IsControl(c)&&c is not('\t' or '\n' or '\r')&&!(markup&&c is '\u000e' or '\u000f'));
    }
}
