using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

// A galaxy map bookmark as the account stores it. Member order is the stored order.
public sealed record NativeBookmark : StateRecord
{
    public required ulong Id { get; init; }             public required ulong SystemAddr { get; init; }
    public required ulong BodyAddr { get; init; }       public required ulong MarketId { get; init; }
    /// <summary>As the client sends it and as official GET bookmarks serves it (hex-encoded UTF-8 in every capture).</summary>
    public required string BookmarkName { get; init; }  public required uint IconName { get; init; }
    public required uint BodyType { get; init; }        public required bool IsCluster { get; init; }
    public required bool HasRings { get; init; }        public required bool Favourite { get; init; }
    /// <summary>Plain-text names served by GET bookmarks ("" in older state files). The station name is served only with a market id.</summary>
    public string StationName{get;init;}="";
    public string StarSystemName{get;init;}="";
    /// <summary>Creation time in unix milliseconds (0 in older state files).</summary>
    public long CreatedMs{get;init;}

    /// <summary>The official GET bookmarks entry in the captured key order: uid, bookmarkName, systemAddr, [bodyAddr], hasRings, iconName,
    /// [marketId], isCluster, [stationName], starSystemName, createdTimestamp{$date{$numberLong}}, favourite. A system bookmark has no
    /// bodyAddr, marketId or stationName (3 of 4 captured entries); a station bookmark has all three.</summary>
    internal JsonObject Public()
    {
        var entry=new JsonObject{["uid"]=Id,["bookmarkName"]=BookmarkName,["systemAddr"]=SystemAddr};
        if(BodyAddr!=0)entry["bodyAddr"]=BodyAddr;
        entry["hasRings"]=HasRings;entry["iconName"]=IconName;
        if(MarketId!=0)entry["marketId"]=MarketId;
        entry["isCluster"]=IsCluster;
        if(MarketId!=0)entry["stationName"]=StationName;
        entry["starSystemName"]=StarSystemName;
        entry["createdTimestamp"]=new JsonObject{["$date"]=new JsonObject{["$numberLong"]=CreatedMs.ToString(CultureInfo.InvariantCulture)}};
        entry["favourite"]=Favourite;
        return entry;
    }
}

internal static class NativeBookmarkData
{
    /// <summary>Load bound of a saved list (states were written under an older 500 quota). The served quota is
    /// <see cref="NativeBookmarkOperations.Capacity"/>.</summary>
    internal const int Capacity = 500; // most entries a stored list may hold

    // Whether a saved list may be loaded: bounded, complete entries with clean texts, no identity twice.
    internal static bool Valid(IReadOnlyList<NativeBookmark>? entries)
    {
        if (entries is null || entries.Count > Capacity) return false;
        var seen = new HashSet<ulong>();
        foreach (var entry in entries)
        {
            if (entry is null || entry.CreatedMs < 0) return false;
            if (!Text(entry.BookmarkName) || !Text(entry.StationName) || !Text(entry.StarSystemName)) return false;
            if (!seen.Add(entry.Id)) return false;
        }
        return true;
    }
    private static bool Text(string? value)=>value is {Length:<=256}&&!value.Any(char.IsControl);
}
