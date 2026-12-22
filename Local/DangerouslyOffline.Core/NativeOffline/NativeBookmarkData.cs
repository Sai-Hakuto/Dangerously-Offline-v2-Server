using System.Text.Json;
using System.Text.Json.Nodes;
namespace DangerouslyOffline.Core;
/// <summary>
/// GET/PUT bookmarks. GET answers the official shape (61 captured replies): bookmarks = an object keyed by uid (empty: []),
/// bookmarksCount, bookmarksAvailable = <see cref="Capacity"/> - count (official 196 with 4), squadron_bookmarks [],
/// squadron_bookmarksCount 0, squadron_bookmarksAvailable 128. The commander's own official bookmarks arrive through the profile
/// import (PROFILE-IMPORT.md). PUT was never captured: its request shape (edit/delete) is the existing local contract; its reply is the
/// GET document plus bookmarksDeleted.
/// </summary>
internal static class NativeBookmarkOperations
{
    /// <summary>Official personal quota (bookmarksAvailable 196 with 4 bookmarks) and squadron quota (128, no squadron bookmarks offline).</summary>
    internal const int Capacity=200,SquadronCapacity=128;
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long>? clock=null)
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
        NativeJson.Fields(root,"edit","delete");
        var requestMs=clock is null?DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():clock();
        var stored=account.NativeBookmarks;
        // Work on a copy keyed by id; the account is only touched once the whole request has been accepted.
        var next=new SortedDictionary<ulong,NativeBookmark>();
        foreach(var bookmark in stored)next[bookmark.Id]=bookmark;

        var edited=new HashSet<ulong>();
        var changes=new List<NativeBookmark>();
        if(root.TryGetProperty("edit",out var edits))
        {
            if(edits.ValueKind!=JsonValueKind.Array||edits.GetArrayLength()>NativeBookmarkData.Capacity)
                throw new NativeDataException(400,"Invalid native bookmark edits.");
            foreach(var edit in edits.EnumerateArray())
            {
                NativeJson.Fields(edit,"id","systemAddr","bodyAddr","marketId","bookmarkName","iconName","bodyType","isCluster","hasRings","favourite");
                var id=NativeJson.U64(edit,"id");
                var market=NativeJson.U64(edit,"marketId");
                next.TryGetValue(id,out var previous);
                // Creation time and the plain names are not part of an edit: they stay with the bookmark that is replaced.
                var change=UnknownMembers.Carry(previous,new NativeBookmark
                {
                    Id=id,SystemAddr=NativeJson.U64(edit,"systemAddr"),BodyAddr=NativeJson.U64(edit,"bodyAddr"),MarketId=market,
                    BookmarkName=NativeJson.Text(edit,"bookmarkName",256),IconName=NativeJson.U32(edit,"iconName"),BodyType=NativeJson.U32(edit,"bodyType"),
                    IsCluster=NativeJson.Boolean(edit,"isCluster"),HasRings=NativeJson.Boolean(edit,"hasRings"),Favourite=NativeJson.Boolean(edit,"favourite"),
                    CreatedMs=previous is {CreatedMs:>0}?previous.CreatedMs:requestMs,
                    StarSystemName=previous?.StarSystemName??"",
                    StationName=previous is not null&&previous.MarketId==market?previous.StationName:""
                });
                if(!edited.Add(id))throw new NativeDataException(400,"Duplicate native bookmark edit identity.");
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

        foreach(var id in removed)next.Remove(id);
        foreach(var change in changes)next[change.Id]=change;
        // The served quota bounds growth only: a list saved under the older, larger bound stays editable.
        if(next.Count>Capacity&&next.Count>stored.Count)throw new NativeDataException(409,"Bookmark quota exceeded.");
        account.NativeBookmarks=[..next.Values];
        return Response(account,[..removed]);
    }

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
