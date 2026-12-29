using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
namespace DangerouslyOffline.Core;
/// <summary>
/// GET/PUT bookmarks. GET answers the official shape (61 captured replies): bookmarks = an object keyed by uid (empty: []),
/// bookmarksCount, bookmarksAvailable = <see cref="Capacity"/> - count (official 196 with 4), squadron_bookmarks [],
/// squadron_bookmarksCount 0, squadron_bookmarksAvailable 128. The commander's own official bookmarks arrive through the profile
/// import (PROFILE-IMPORT.md). PUT was never captured: its request shape is read from the client (337337 builders 2616C20 add, 26186B0 edit,
/// 2619660 bulk add, 2630490 send; the same names in 337764); its reply is the GET document plus bookmarksDeleted.
/// </summary>
internal static class NativeBookmarkOperations
{
    /// <summary>Official personal quota (bookmarksAvailable 196 with 4 bookmarks) and squadron quota (128, no squadron bookmarks offline).</summary>
    internal const int Capacity=200,SquadronCapacity=128;
    /// <summary>The client's "no body" value (2619660, 26186B0 leave bodyAddr out for it).</summary>
    private const ulong NoBodyAddress=0x200;
    /// <summary>The only uid the client can send without having looked for a free one: the first entry of a bulk add (2619660).</summary>
    private const ulong UncheckedUid=1;
    private const int NameLimit=256;

    /// <param name="systemName">Display name of a system, null when unknown: the request carries none, the official document serves one.</param>
    /// <param name="stationName">Display name of a market in a system, null when unknown.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long>? clock=null,
        Func<ulong,string?>? systemName=null,Func<ulong,ulong,string?>? stationName=null)
    {
        if(path!="/2.0/elite/bookmarks")return null;
        NativeProfileData.OwnCommander(account,query);
        if(method=="GET")
        {
            NativeProfileData.NoBody(body);
            return Response(account,null);
        }
        NativeProfileData.Verb(method,"PUT");
        using var request=NativeJson.Parse(body);
        var root=request.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native bookmark request.");
        var unknown=new SortedSet<string>(StringComparer.Ordinal);
        NoteUnknown(root,unknown,"edit","delete");
        var requestMs=clock is null?DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():clock();
        var stored=account.NativeBookmarks;
        // Work on a copy keyed by id; the account is only touched once the whole request has been accepted.
        var next=new SortedDictionary<ulong,NativeBookmark>();
        foreach(var bookmark in stored)next[bookmark.Id]=bookmark;

        var edited=new HashSet<ulong>();
        var changes=new List<NativeBookmark>();
        var moved=-1;
        if(root.TryGetProperty("edit",out var edits))
        {
            if(edits.ValueKind!=JsonValueKind.Array||edits.GetArrayLength()>NativeBookmarkData.Capacity)
                throw new NativeDataException(400,"Invalid native bookmark edits.");
            foreach(var edit in edits.EnumerateArray())
            {
                if(edit.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native bookmark edits.");
                NoteUnknown(edit,unknown,"uid","systemAddr","bodyAddr","marketId","bookmarkName","iconName","bodyType","isCluster","hasRings","favourite");
                var id=NativeJson.U64(edit,"uid");
                if(!edited.Add(id))throw new NativeDataException(400,"Duplicate native bookmark edit identity.");
                var system=NativeJson.U64(edit,"systemAddr");
                var place=Optional(edit,"bodyAddr");if(place==NoBodyAddress)place=0;
                var market=Optional(edit,"marketId");
                next.TryGetValue(id,out var previous);
                if(id==UncheckedUid&&previous is not null&&(previous.SystemAddr!=system||previous.BodyAddr!=place||previous.MarketId!=market))
                {
                    // Another place under the unchecked uid is a new bookmark of a bulk add, not an edit: it must not replace the stored one.
                    previous=null;moved=changes.Count;
                }
                // Creation time and the plain names are not part of an edit: they stay with the bookmark that is replaced.
                var change=UnknownMembers.Carry(previous,new NativeBookmark
                {
                    Id=id,SystemAddr=system,BodyAddr=place,MarketId=market,
                    BookmarkName=Name(edit),IconName=NativeJson.U32(edit,"iconName"),BodyType=NativeJson.U32(edit,"bodyType"),
                    IsCluster=Flag(edit,"isCluster"),HasRings=Flag(edit,"hasRings"),Favourite=Flag(edit,"favourite"),
                    CreatedMs=previous is {CreatedMs:>0}?previous.CreatedMs:requestMs,
                    StarSystemName=previous is {StarSystemName.Length:>0}&&previous.SystemAddr==system?previous.StarSystemName:Display(systemName?.Invoke(system)),
                    StationName=market==0?"":previous is {StationName.Length:>0}&&previous.MarketId==market?previous.StationName:Display(stationName?.Invoke(system,market))
                });
                changes.Add(change);
            }
        }

        var removed=new SortedSet<ulong>();
        if(root.TryGetProperty("delete",out var deletions))
        {
            if(deletions.ValueKind!=JsonValueKind.Array||deletions.GetArrayLength()>NativeBookmarkData.Capacity)
                throw new NativeDataException(400,"Invalid native bookmark deletions.");
            foreach(var deletion in deletions.EnumerateArray())
                if(deletion.ValueKind!=JsonValueKind.Number||!deletion.TryGetUInt64(out var id)||!removed.Add(id))
                    throw new NativeDataException(400,"Invalid native bookmark deletion identity.");
        }
        if(!root.EnumerateObject().Any()||removed.Overlaps(edited))throw new NativeDataException(400,"Conflicting native bookmark operations.");

        if(moved>=0)
        {
            var free=2UL;
            while(next.ContainsKey(free)||edited.Contains(free)||removed.Contains(free))free++;
            changes[moved]=changes[moved] with{Id=free};
        }
        foreach(var id in removed)next.Remove(id);
        foreach(var change in changes)next[change.Id]=change;
        // The served quota bounds growth only: a list saved under the older, larger bound stays editable.
        // EVIDENCE (264E5F0): the client names the full list only for a 403 whose text holds "exceed the limit"; any other failure is "Bookmark Server error".
        if(next.Count>Capacity&&next.Count>stored.Count)throw new NativeDataException(403,"Bookmarks exceed the limit.");
        if(unknown.Count>0)
            OfflineDiagnostics.Current?.Write("info","data.authority","bookmarks.members.unknown","A bookmark request carried members this server does not know; they were ignored.",
                new Dictionary<string,string?>{["members"]=string.Join(',',unknown)});
        account.NativeBookmarks=[..next.Values];
        return Response(account,[..removed]);
    }

    // Names only, bounded: a later client build may add a member, and a bookmark must not be lost for it.
    private static void NoteUnknown(JsonElement value,SortedSet<string> unknown,params string[] known)
    {
        foreach(var member in value.EnumerateObject())
            if(unknown.Count<16&&Array.IndexOf(known,member.Name)<0)unknown.Add(member.Name.Length>40?member.Name[..40]:member.Name);
    }
    private static ulong Optional(JsonElement value,string name)=>value.TryGetProperty(name,out _)?NativeJson.U64(value,name):0;
    /// <summary>The client writes its flags as 0 or 1 (4CBA980).</summary>
    private static bool Flag(JsonElement value,string name)
    {
        if(NativeJson.Field(value,name).ValueKind!=JsonValueKind.Number)return NativeJson.Boolean(value,name);
        return NativeJson.U64(value,name) switch{0=>false,1=>true,_=>throw new InvalidDataException("Expected native Boolean.")};
    }
    /// <summary>The name as sent (upper-case hex of its UTF-8). A name over the stored bound is shortened at a whole character instead of refusing the bookmark.</summary>
    private static string Name(JsonElement value)
    {
        var text=NativeJson.Text(value,"bookmarkName",4096);
        if(text.Length<=NameLimit)return text;
        if(text.Length%2!=0||!text.All(char.IsAsciiHexDigit))throw new NativeDataException(400,"Invalid native bookmark name.");
        var end=NameLimit;
        // The byte after the cut must start a character: step back over UTF-8 continuation bytes (10xxxxxx, first digit 8, 9, A or B).
        while(end>0&&text[end] is '8' or '9' or 'A' or 'B' or 'a' or 'b')end-=2;
        return text[..end];
    }
    /// <summary>A catalogue name within the stored bounds, else empty.</summary>
    private static string Display(string? name)=>name is {Length:<=NameLimit}&&!name.Any(char.IsControl)?name:"";

    /// <summary>The official GET document; a PUT reply adds bookmarksDeleted.</summary>
    internal static NativeDataReply Response(AccountState account,ulong[]? deleted)
    {
        var bookmarks=account.NativeBookmarks;
        // An empty map is serialized as [] (as squadron_bookmarks is in every capture).
        JsonNode list=bookmarks.Count==0?new JsonArray():new JsonObject(bookmarks.Select(value=>
            new KeyValuePair<string,JsonNode?>(value.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),value.Public())));
        var reply=new JsonObject{["bookmarks"]=list};
        if(deleted is not null)reply["bookmarksDeleted"]=new JsonArray(deleted.Select(id=>(JsonNode?)id).ToArray());
        reply["bookmarksCount"]=bookmarks.Count;reply["bookmarksAvailable"]=Math.Max(0,Capacity-bookmarks.Count);
        reply["squadron_bookmarks"]=new JsonArray();reply["squadron_bookmarksCount"]=0;reply["squadron_bookmarksAvailable"]=SquadronCapacity;
        return new(200,reply.ToJsonString());
    }
}
