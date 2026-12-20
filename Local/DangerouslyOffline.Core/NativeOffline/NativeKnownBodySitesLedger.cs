namespace DangerouslyOffline.Core;

/// <summary>
/// Per-commander record of the surface body sites (planetary ports, settlements, surface installations) this commander knows of, per system
/// (not part of the savegame). Served as the starsystem document's top-level <c>discoveredBodySites</c> (see NativeBodySiteDiscovery).
/// LOCAL POLICY sources (player design rules): scanning the nav beacon of a system whose controlling faction regards the commander as at least
/// Friendly reveals every placed site of the system; accepting a mission whose destination is a placed surface site reveals that site.
/// Older state files load an empty ledger.
/// Bounded: at most <see cref="SystemCapacity"/> systems, <see cref="SiteCapacity"/> sites per system and <see cref="TotalCapacity"/> sites in
/// total (least recently revealed systems evicted first).
/// </summary>
public sealed class NativeKnownBodySitesLedger
{
    internal const int SystemCapacity=2048,SiteCapacity=512,TotalCapacity=16384;
    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>Least recently revealed first.</summary>
    public List<NativeKnownSystemSites> Systems{get;set;}=[];

    /// <summary>The known site ids of <paramref name="system"/> in first-reveal order (empty when none).</summary>
    internal IReadOnlyList<ulong> Known(ulong system)=>Find(system)?.Sites??[];

    internal NativeKnownSystemSites? Find(ulong system)=>Systems.FirstOrDefault(value=>value.SystemAddress==system);

    /// <summary>
    /// Adds <paramref name="sites"/> (body-site ids, already checked against served data) to <paramref name="system"/>. Returns true when at least one
    /// site was new; then <see cref="NativeKnownSystemSites.RevealedUnix"/> becomes <paramref name="nowUnix"/> and the system becomes most recent.
    /// </summary>
    internal bool Reveal(ulong system,IEnumerable<ulong> sites,long nowUnix)
    {
        if(system==0||system>SystemMask)throw new ArgumentOutOfRangeException(nameof(system));
        var index=Systems.FindIndex(value=>value.SystemAddress==system);
        var entry=index<0?new NativeKnownSystemSites{SystemAddress=system}:Systems[index];
        var added=false;
        foreach(var site in sites)
        {
            if(site==0||entry.Sites.Contains(site))continue;
            entry.Sites.Add(site);added=true;
        }
        if(!added)return false;
        if(entry.Sites.Count>SiteCapacity)entry.Sites.RemoveRange(0,entry.Sites.Count-SiteCapacity);
        entry.RevealedUnix=Math.Max(entry.RevealedUnix,nowUnix);
        if(index>=0)Systems.RemoveAt(index);
        Systems.Add(entry);
        if(Systems.Count>SystemCapacity)Systems.RemoveRange(0,Systems.Count-SystemCapacity);
        // The newest system holds at most SiteCapacity sites (below TotalCapacity), so it is never evicted here.
        for(var total=Systems.Sum(value=>value.Sites.Count);total>TotalCapacity;Systems.RemoveAt(0))total-=Systems[0].Sites.Count;
        return true;
    }

    internal static bool Valid(NativeKnownBodySitesLedger? ledger)=>ledger?.Systems is {} systems&&systems.Count<=SystemCapacity
        &&systems.All(value=>value?.Sites is {} sites&&value.SystemAddress is not 0&&value.SystemAddress<=SystemMask&&value.RevealedUnix>=0
            &&sites.Count is >0 and <=SiteCapacity&&!sites.Contains(0UL)&&sites.Distinct().Count()==sites.Count)
        &&systems.Sum(value=>value.Sites.Count)<=TotalCapacity&&systems.Select(value=>value.SystemAddress).Distinct().Count()==systems.Count;
}

public sealed class NativeKnownSystemSites
{
    public ulong SystemAddress{get;set;}
    /// <summary>Unix seconds of the latest reveal that added a site; the served document's lastChanged moves past it so the client refreshes.</summary>
    public long RevealedUnix{get;set;}
    /// <summary>Body-site ids (the starsystem document's bodysiteId), first-reveal order.</summary>
    public List<ulong> Sites{get;set;}=[];
}
