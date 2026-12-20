using System.Globalization;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Serves a commander's known surface sites in GET starsystem and applies the reveal rules.
/// <para>Wire shape (client 334925, starsystem reader 3471BE0): the top-level <c>discoveredBodySites</c> is an OBJECT whose member VALUES are read
/// as unsigned 64-bit body-site ids and appended to the system's discovered-site list (system data +0x1F8 vector: capacity +1F8, count +208,
/// data +210; the parser at 3471D47 is the only u64 push into it found in the image). Members are written in the documents' index-keyed form
/// {"0":id,"1":id,...}. Every captured official document (53 systems, 302 replies) carries it empty, including the two Arro Naga replies
/// fetched after the captured official nav beacon scan (2026-10-26, full-20261026-204051), so the official server does not use it for the
/// beacon reveal and a non-empty value is not captured; which client view consumes the list is NOT proven (theory: settlement visibility).</para>
/// <para>Known sites of a document (LOCAL POLICY, player design rules): the commander's ledger (<see cref="NativeKnownBodySitesLedger"/>:
/// nav beacon and FSS discovery scans, approaches and mission accepts) plus the destination of every active mission in the system, resolved against the served document at
/// serve time (so missions accepted before the ledger existed, and pinned documents with official site ids, are covered).</para>
/// <para>The client keeps a cached document while lastChanged (echoed as cachedTimeStamp) does not move, so a document that gains known sites
/// carries lastChanged = max(document lastChanged, latest reveal or accept that contributed a site).</para>
/// </summary>
internal static class NativeBodySiteDiscovery
{
    internal const string BeaconScan="/2.0/elite/survey/beacon/scan";
    private const string EmptyPrefix="{\"discoveredBodySites\":{}";
    /// <summary>ED reputation band rank of Friendly (Hostile 1 .. Allied 6, <see cref="NativeMissionFamily.Relationship(double)"/>).</summary>
    internal const int FriendlyRank=5;

    /// <summary>The document as served to this commander: known sites the document places in discoveredBodySites, lastChanged moved past
    /// the latest contributing reveal and past <paramref name="changed"/> (Unix seconds of a commander-specific change of the document's content,
    /// e.g. an owned carrier placed in the system). A document without such sites or change is served unchanged (pinned official text stays
    /// byte-identical).</summary>
    internal static string Personalize(StarsystemDocument document,AccountState account,long changed=0)
    {
        var (sites,revealed)=Known(document,account);
        revealed=Math.Max(revealed,changed);
        if(sites.Count==0&&revealed<=document.LastChanged||!document.Json.StartsWith(EmptyPrefix,StringComparison.Ordinal))return document.Json;
        var text=new StringBuilder(document.Json.Length+sites.Count*24).Append("{\"discoveredBodySites\":{");
        for(var i=0;i<sites.Count;i++)
        {
            if(i>0)text.Append(',');
            text.Append('"').Append(i.ToString(CultureInfo.InvariantCulture)).Append("\":").Append(sites[i].ToString(CultureInfo.InvariantCulture));
        }
        text.Append('}');
        var rest=document.Json.AsSpan(EmptyPrefix.Length);
        // The first member "lastChanged":<document value> followed by ',' or '}' (the header's own stamp; the header precedes polities).
        var stamp="\"lastChanged\":"+document.LastChanged.ToString(CultureInfo.InvariantCulture);
        var at=document.LastChanged>0?rest.IndexOf(stamp.AsSpan(),StringComparison.Ordinal):-1;
        if(at>=0&&(at+stamp.Length>=rest.Length||rest[at+stamp.Length] is not (',' or '}')))at=-1;
        if(revealed>document.LastChanged&&at>=0)
            text.Append(rest[..at]).Append("\"lastChanged\":").Append(revealed.ToString(CultureInfo.InvariantCulture)).Append(rest[(at+stamp.Length)..]);
        else text.Append(rest);
        return text.ToString();
    }

    /// <summary>
    /// The site ids this commander knows in the document (ledger order, then active mission destinations), each one a site the document serves,
    /// and the latest time one of them became known. Ledger ids match the served id, or the host's synthetic id of a served market (a mission
    /// accept records the synthetic id; a pinned document serves the official one).
    /// </summary>
    internal static (IReadOnlyList<ulong> Sites,long Revealed) Known(StarsystemDocument document,AccountState account)
    {
        if(document.PlacedBodySites.Count==0||document.Unpopulated)return ([],0);
        // Common case first: nothing known and no mission into this system.
        if(account.NativeKnownBodySites.Find(document.Address) is null
            &&!account.NativeMissions.Active.Any(mission=>mission?.Offer?.DestinationSystem==document.Address&&!NativeMissionFailureChain.Done(mission)))return ([],0);
        var placed=document.PlacedBodySites.ToHashSet();
        var sites=new List<ulong>();var seen=new HashSet<ulong>();long revealed=0;
        void Add(ulong site,long when){if(placed.Contains(site)&&seen.Add(site)){sites.Add(site);revealed=Math.Max(revealed,when);}}
        if(account.NativeKnownBodySites.Find(document.Address) is {} known)
        {
            foreach(var site in known.Sites)Add(site,known.RevealedUnix);
            if(document.SiteByMarket is {} listed)
            {
                var ledger=known.Sites.ToHashSet();
                foreach(var (market,site) in listed)if(ledger.Contains((ulong)BodySiteFields.SyntheticSiteId(market)))Add(site,known.RevealedUnix);
            }
        }
        foreach(var mission in account.NativeMissions.Active)
            // A failed mission (kept listed until discarded, NativeMissionFailureChain) reveals nothing.
            if(mission?.Offer is {} offer&&offer.DestinationSystem==document.Address&&offer.DestinationMarket!=0&&!NativeMissionFailureChain.Done(mission)
                &&document.SiteOf(offer.DestinationMarket) is {} site)
                Add(site,mission.Accepted);
        return (sites,revealed);
    }

    /// <summary>
    /// Beacon scan and system scan rule (POLICY, maintainer, 2026-11-01 / 2026-11-02; replaces the former "at least Friendly with the controlling
    /// faction" rule): scanning a system's nav beacon (journal NavBeaconScan, PUT survey/beacon/scan) or the general system scan (journal
    /// FSSDiscoveryScan, the FSS "honk", also in a system without a nav beacon) makes every man-made surface object of the system known, except the
    /// ones marked secret (<see cref="StarsystemDocument.SecretBodySites"/>), which become known only by other means (<see cref="Approached"/>, a
    /// mission to them). Orbital stations, megaships, installations, carriers and unowned settlements are listed in our documents regardless of
    /// exploration state; the known list concerns surface sites. Sites whose body the client has not confirmed yet
    /// (<see cref="StarsystemDocument.PendingBodySites"/>, GALAXY-STORE.md section 11 "Confirmed bodies") are marked known as well: they are served
    /// as known as soon as their body is confirmed and they are placed (<see cref="Known"/> filters by the served sites). Sites withheld because
    /// their own body is missing from the client's tree (SystemBodySites.OtherBodyMarkets, development) are not in that list and are
    /// never marked known by a scan. Returns whether the commander's known sites changed.
    /// </summary>
    internal static bool SystemScanned(AccountState account,StarsystemDocument document,long nowUnix)
    {
        if(document.PlacedBodySites.Count==0&&document.PendingBodySites.Count==0)return false;
        var secret=document.SecretBodySites.ToHashSet();
        return account.NativeKnownBodySites.Reveal(document.Address,document.PlacedBodySites.Where(site=>!secret.Contains(site)).Concat(document.PendingBodySites),nowUnix);
    }

    /// <summary>
    /// Body scan rule (POLICY, maintainer, 2026-11-11, branch development; owner report Smei Ti: "if we scan a planet we must serve all
    /// settlements on that planet too"): a client body event for one body — journal Scan (any ScanType: AutoScan, Detailed, Basic,
    /// NavBeaconDetail), FSSBodySignals, SAASignalsFound, SAAScanComplete or ApproachBody — makes every non-secret surface site the served
    /// document places on that body known. The body index is the client's own (journal BodyID); the served document is already in the client
    /// frame (ClientBodyMap.Apply), and a site is matched by its served arrival bodyAddr (<see cref="SiteBodies"/>), so only sites placed on a
    /// body the client has are ever revealed (a withheld/pending site has no served body and stays out until it is placed). EVIDENCE (official,
    /// capture full-20261029-213852): settlements of nearby planets appear in the nav panel client-side, with no server call, and every
    /// official document carries an empty discoveredBodySites; this per-body reveal is our discoveredBodySites POLICY, not an official route.
    /// Returns whether the commander's known sites changed.
    /// </summary>
    internal static bool BodiesScanned(AccountState account,StarsystemDocument document,IReadOnlySet<uint> bodies,long nowUnix)
    {
        if(bodies.Count==0||document.PlacedBodySites.Count==0||document.Unpopulated)return false;
        var onBodies=SiteBodies(document);
        if(onBodies.Count==0)return false;
        var secret=document.SecretBodySites.ToHashSet();
        var sites=document.PlacedBodySites.Where(site=>!secret.Contains(site)&&onBodies.TryGetValue(site,out var body)&&bodies.Contains(body)).ToArray();
        return sites.Length>0&&account.NativeKnownBodySites.Reveal(document.Address,sites,nowUnix);
    }

    /// <summary>
    /// The served body index of every body site of a document (bodysiteId → instances.0.arrival.bodyAddr &gt;&gt; 55), from polities markets and
    /// unownedSettlements; built and pinned documents alike. A site without a numeric bodyAddr of this system is left out. Cached per document
    /// text (a rebuilt or re-shaped document is a new string), so repeated body events of one system parse it once.
    /// </summary>
    internal static IReadOnlyDictionary<ulong,uint> SiteBodies(StarsystemDocument document)
        =>SiteBodyCache.GetValue(document.Json,json=>new SiteBodyMap(ParseSiteBodies(json,document.Address))).Map;
    private sealed record SiteBodyMap(IReadOnlyDictionary<ulong,uint> Map);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string,SiteBodyMap> SiteBodyCache=new();

    private static Dictionary<ulong,uint> ParseSiteBodies(string json,ulong address)
    {
        var map=new Dictionary<ulong,uint>();
        try
        {
            using var parsed=JsonDocument.Parse(json);
            if(!parsed.RootElement.TryGetProperty("starsystem",out var root)||root.ValueKind!=JsonValueKind.Object)return map;
            void Add(JsonElement entry)
            {
                if(entry.ValueKind!=JsonValueKind.Object||!entry.TryGetProperty("bodysiteId",out var site)||site.ValueKind!=JsonValueKind.Number
                    ||!site.TryGetUInt64(out var siteId)||siteId==0||!entry.TryGetProperty("instances",out var instances))return;
                JsonElement first=default;
                if(instances.ValueKind==JsonValueKind.Object){if(!instances.TryGetProperty("0",out first))return;}
                else if(instances.ValueKind==JsonValueKind.Array&&instances.GetArrayLength()>0)first=instances[0];
                else return;
                if(first.ValueKind!=JsonValueKind.Object||!first.TryGetProperty("arrival",out var arrival)||arrival.ValueKind!=JsonValueKind.Object
                    ||!arrival.TryGetProperty("bodyAddr",out var bodyAddr)||bodyAddr.ValueKind!=JsonValueKind.Number||!bodyAddr.TryGetUInt64(out var value))return;
                if((value&SystemMask)!=address)return;
                map.TryAdd(siteId,(uint)(value>>55));
            }
            if(root.TryGetProperty("polities",out var polities)&&polities.ValueKind==JsonValueKind.Object)
                foreach(var polity in polities.EnumerateObject())
                    if(polity.Value.ValueKind==JsonValueKind.Object&&polity.Value.TryGetProperty("markets",out var markets)&&markets.ValueKind==JsonValueKind.Object)
                        foreach(var market in markets.EnumerateObject())Add(market.Value);
            if(root.TryGetProperty("unownedSettlements",out var unowned)&&unowned.ValueKind==JsonValueKind.Object)
                foreach(var entry in unowned.EnumerateObject())Add(entry.Value);
        }
        catch(JsonException){}
        return map;
    }
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>An approached settlement (journal ApproachSettlement) becomes known, secret or not: found by other means.</summary>
    internal static bool Approached(AccountState account,StarsystemDocument document,ulong market,long nowUnix)
        =>document.SiteOf(market) is {} site&&account.NativeKnownBodySites.Reveal(document.Address,[site],nowUnix);

    /// <summary>
    /// Surface sites of an official (pinned) document: every surface-kind market (<see cref="BodySiteFields.IsSurfaceKind"/>) that carries a
    /// bodysiteId, in document order, by market id; and starsystem.starsystem.lastChanged (0 when absent). A document without polities or with
    /// non-numeric ids yields no sites (served unchanged, never personalized).
    /// </summary>
    internal static (IReadOnlyList<ulong> Placed,IReadOnlyDictionary<ulong,ulong> ByMarket,long LastChanged) OfficialSites(string json)
    {
        var placed=new List<ulong>();var byMarket=new Dictionary<ulong,ulong>();long lastChanged=0;
        using var parsed=JsonDocument.Parse(json);
        if(!parsed.RootElement.TryGetProperty("starsystem",out var root)||root.ValueKind!=JsonValueKind.Object)return (placed,byMarket,0);
        if(root.TryGetProperty("starsystem",out var header)&&header.ValueKind==JsonValueKind.Object&&header.TryGetProperty("lastChanged",out var stamp)
            &&stamp.ValueKind==JsonValueKind.Number&&stamp.TryGetInt64(out var value)&&value>0)lastChanged=value;
        if(!root.TryGetProperty("polities",out var polities)||polities.ValueKind!=JsonValueKind.Object)return (placed,byMarket,lastChanged);
        foreach(var polity in polities.EnumerateObject())
        {
            if(polity.Value.ValueKind!=JsonValueKind.Object||!polity.Value.TryGetProperty("markets",out var markets)||markets.ValueKind!=JsonValueKind.Object)continue;
            foreach(var entry in markets.EnumerateObject())
            {
                var market=entry.Value;
                if(market.ValueKind!=JsonValueKind.Object||!market.TryGetProperty("poiType",out var poi)||poi.ValueKind!=JsonValueKind.String
                    ||!BodySiteFields.IsSurfaceKind(poi.GetString()!))continue;
                if(!market.TryGetProperty("id",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt64(out var marketId)
                    ||!market.TryGetProperty("bodysiteId",out var site)||site.ValueKind!=JsonValueKind.Number||!site.TryGetUInt64(out var siteId)||siteId==0)continue;
                if(byMarket.TryAdd(marketId,siteId))placed.Add(siteId);
            }
        }
        return (placed,byMarket,lastChanged);
    }
}
