using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Server-owned commander inbox (stable host only; HotNativeReadModule refuses these paths).
/// GET inbox returns every stored message, embargoed ones included, newest first, with refresh = now + 300:
/// the official server returned an embargoed ship-arrival item 3 minutes after the order, and the client
/// hides it until embargoDate. PUT inbox/read (query _id, empty body) marks one message read and replies
/// {"message":{...}}; repeating it is a no-op with the same reply. PUT inbox stores client-authored messages (mission mails)
/// and replies with the assigned ids; DELETE inbox?messageId removes one and replies {deleted, messages:[remaining]}.
/// Shapes: testing_tools/living-world/backend/SHIP-TRANSFER.md and MISSIONS.md.
/// </summary>
internal static class NativeInboxServices
{
    internal const string List="/2.0/elite/inbox",MarkRead="/2.0/elite/inbox/read";
    internal const long RefreshSeconds=300;
    /// <summary>Messages accepted by one PUT inbox (POLICY bound; the capture sent one).</summary>
    internal const int MaximumPut=16,MaximumPutBytes=1024*1024;
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clock)
    {
        if(path is not(List or MarkRead))return null;
        NativeProfileData.OwnCommander(account,query);
        if(path==List&&method=="PUT")return Store(account,body,clock);
        NativeProfileData.NoBody(body);
        if(path==List&&method=="DELETE")return Delete(account,NativeProfileData.Field(query,"messageId"));
        if(path==List)
        {
            NativeProfileData.Verb(method,"GET");
            var stored=account.NativeSave??throw new NativeDataException(409,"A complete local commander is required.");
            var messages=new XElement("messages",stored.Inbox.Select(Item));
            return XmlReply(new XElement("data",messages,new XElement("refresh",checked(clock()+RefreshSeconds))));
        }
        NativeProfileData.Verb(method,"PUT");
        var id=NativeProfileData.Field(query,"_id");
        var save=Current(account);
        var message=save.Inbox.FirstOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"Inbox message not found.");
        if(!message.Read)
        {
            message=message with{Read=true};
            Commit(account,save with{Inbox=save.Inbox.Select(value=>value.Id==id?message:value).ToArray()});
        }
        return NativeDataReply.Json(new JsonObject{["message"]=Json(message)});
    }

    /// <summary>
    /// PUT inbox: the client authors a mail (captured: a mission "next steps" mail) and the server stores it and assigns ids.
    /// The request is form-encoded and carries a JSON array of {uid (client uid), date, from, subject (hex), body (hex), messageType,
    /// icon, missionId, important, read, factionId}; the form field name was not captured, so the body is accepted either as the
    /// raw array or as a single form field holding it (POLICY). Reply (captured): data/messageIds/item{clientUID,id} plus an
    /// empty messageSaveFailures. Nothing is stored unless every message is valid.
    /// </summary>
    private static NativeDataReply Store(AccountState account,byte[] body,Func<long> clock)
    {
        if(body.Length is 0 or >MaximumPutBytes)throw new NativeDataException(400,"Invalid native inbox message list.");
        var save=Current(account);
        JsonArray array;
        try{array=JsonNode.Parse(Payload(body)) as JsonArray??throw new NativeDataException(400,"Invalid native inbox message list.");}
        catch(JsonException){throw new NativeDataException(400,"Invalid native inbox message list.");}
        if(array.Count is 0 or >MaximumPut)throw new NativeDataException(400,"Invalid native inbox message count.");
        IReadOnlyList<NativeInboxMessage> inbox=save.Inbox;var ids=new XElement("messageIds");var stored=new HashSet<string>(StringComparer.Ordinal);var clientIds=new HashSet<string>(StringComparer.Ordinal);
        foreach(var node in array)
        {
            if(node is not JsonObject item)throw new NativeDataException(400,"Invalid native inbox message.");
            var clientUid=Scalar(item,"uid");
            if(clientUid.Length is 0 or >20||!clientUid.All(char.IsAsciiDigit)||!clientIds.Add(clientUid))throw new NativeDataException(400,"Invalid native inbox client uid.");
            var date=Scalar(item,"date") is var dateText&&long.TryParse(dateText,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:clock();
            var faction=Scalar(item,"factionId");
            ulong? factionId=faction.Length==0||faction=="0"?null:ulong.TryParse(faction,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:
                throw new NativeDataException(400,"Invalid native inbox faction.");
            var type=Scalar(item,"messageType");
            var message=NativeInboxMessage.Create(inbox,Math.Max(0,date),0,Unhex(Scalar(item,"subject")),Unhex(Scalar(item,"body"))) with
            {
                From=Scalar(item,"from"),Icon=Scalar(item,"icon"),FactionId=factionId,
                MissionId=ReadMissionId(item),
                MessageType=type.Length==0?0:int.TryParse(type,NumberStyles.None,CultureInfo.InvariantCulture,out var kind)?kind:throw new NativeDataException(400,"Invalid native inbox message type."),
            };
            try{NativeInboxMessage.Validate([message]);}catch(ArgumentException){throw new NativeDataException(400,"Invalid native inbox message.");}
            // Older mail makes room; mail of this same request is never evicted for it (a request that cannot fit is refused whole).
            try{inbox=NativeInboxMessage.Prepend(inbox,message,stored);}catch(ArgumentException){throw new NativeDataException(413,"The inbox cannot hold these messages.");}
            stored.Add(message.Id);
            ids.Add(new XElement("item",new XElement("clientUID",clientUid),new XElement("id",message.Id)));
        }
        Commit(account,save with{Inbox=inbox});
        return new(200,XmlHeader+new XElement("data",ids,new XElement("messageSaveFailures","")).ToString(SaveOptions.DisableFormatting));
    }
    /// <summary>DELETE inbox?messageId (captured): {"deleted":id,"messages":[remaining, message JSON shape]}. The official server once
    /// returned the remainder as an object with numeric keys (an un-reindexed PHP array); this server always sends the array (POLICY).</summary>
    private static NativeDataReply Delete(AccountState account,string id)
    {
        var save=Current(account);
        if(save.Inbox.All(value=>value.Id!=id))throw new NativeDataException(404,"Inbox message not found.");
        var remaining=save.Inbox.Where(value=>value.Id!=id).ToArray();
        Commit(account,save with{Inbox=remaining});
        return NativeDataReply.Json(new JsonObject{["deleted"]=id,["messages"]=new JsonArray(remaining.Select(value=>(JsonNode)Json(value)).ToArray())});
    }
    private static string Payload(byte[] body)
    {
        var text=Encoding.UTF8.GetString(body).Trim();
        if(text.StartsWith('['))return text;
        if(text.Contains('&'))throw new NativeDataException(400,"Invalid native inbox form.");
        var separator=text.IndexOf('=');
        return separator<0?throw new NativeDataException(400,"Invalid native inbox form."):Uri.UnescapeDataString(text[(separator+1)..].Replace('+',' '));
    }
    private static string Scalar(JsonObject item,string name)=>item[name] switch
    {
        null=>"",
        JsonValue value when value.TryGetValue<string>(out var text)=>text,
        JsonValue value when value.TryGetValue<long>(out var number)=>number.ToString(CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<ulong>(out var large)=>large.ToString(CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<bool>(out var flag)=>flag?"1":"0",
        _=>throw new NativeDataException(400,"Invalid native inbox field."),
    };
    private static string Unhex(string hex)
    {
        if(hex.Length%2!=0||hex.Length>2*NativeInboxMessage.MaximumText)throw new NativeDataException(400,"Invalid native inbox text.");
        try{return new UTF8Encoding(false,true).GetString(Convert.FromHexString(hex));}
        catch(Exception error)when(error is FormatException or DecoderFallbackException){throw new NativeDataException(400,"Invalid native inbox text.");}
    }

    private static ulong? ReadMissionId(JsonObject item)
    {
        var node=item["missionId"]??item["missionID"];
        return node is JsonValue value&&ulong.TryParse(value.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id:null;
    }

    // The message UID is not the thread ID. Explicit zero keeps standalone EDO notices
    // outside mission conversations. Older client mail may still carry the ID in its JSON body.
    private static ulong? ThreadOf(NativeInboxMessage message)
    {
        if(message.MissionId is {} id)return id;
        if(message.From==NativeChatCommands.Sender)return 0;
        if(!message.Body.AsSpan().TrimStart().StartsWith("{",StringComparison.Ordinal))return null;
        try
        {
            using var parsed=JsonDocument.Parse(message.Body);
            var payload=parsed.RootElement;
            if(payload.ValueKind==JsonValueKind.Object&&
                (payload.TryGetProperty("missionID",out var value)||payload.TryGetProperty("missionId",out value))
                &&ulong.TryParse(value.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var legacy))return legacy;
            return null;
        }
        catch(JsonException){return null;} // Localized text can also begin with a brace.
    }

    private static XElement Item(NativeInboxMessage message)
    {
        var item=new XElement("item",
            new XElement("uid",NativeInboxMessage.WireUid(message.Uid)),new XElement("date",message.Date),new XElement("from",message.From),
            new XElement("subject",NativeInboxMessage.Hex(message.Subject)),new XElement("body",NativeInboxMessage.Hex(message.Body)),
            new XElement("messageType",message.MessageType),new XElement("icon",message.Icon),new XElement("capabilities",""),new XElement("embargoDate",message.EmbargoDate));
        if(ThreadOf(message) is {} mission)item.Add(new XElement("missionId",mission));
        // Captured archive mail (tourist beacon): originSystemAddress, read, hasAudioTTS 0, hasAudioLocal 0, id.
        if(message.OriginSystemAddress is {} origin)
        {
            item.Add(new XElement("originSystemAddress",origin),new XElement("read",message.Read?1:0),new XElement("hasAudioTTS",0),new XElement("hasAudioLocal",0),new XElement("id",message.Id));
            return item;
        }
        item.Add(new XElement("read",message.Read?1:0));
        if(message.FactionId is {} faction)item.Add(new XElement("factionId",faction));
        item.Add(new XElement("hasAudioLocal",1),new XElement("id",message.Id));
        return item;
    }
    private static JsonObject Json(NativeInboxMessage message)
    {
        var json=new JsonObject
        {
            ["uid"]=NativeInboxMessage.WireUid(message.Uid),["date"]=message.Date,["from"]=message.From,["subject"]=NativeInboxMessage.Hex(message.Subject),["body"]=NativeInboxMessage.Hex(message.Body),
            ["messageType"]=message.MessageType,["icon"]=message.Icon,["capabilities"]=null,["embargoDate"]=message.EmbargoDate,
        };
        if(ThreadOf(message) is {} mission)json["missionId"]=mission;
        if(message.OriginSystemAddress is {} origin)
        {
            // Captured inbox/read reply of the tourist-beacon mail: originSystemAddress, read, hasAudioTTS false, hasAudioLocal false, id.
            json["originSystemAddress"]=origin;json["read"]=message.Read;json["hasAudioTTS"]=false;json["hasAudioLocal"]=false;json["id"]=message.Id;
            return json;
        }
        json["read"]=message.Read;
        if(message.FactionId is {} faction)json["factionId"]=faction;
        json["hasAudioLocal"]=true;json["id"]=message.Id;
        return json;
    }
}
