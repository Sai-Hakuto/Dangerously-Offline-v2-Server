using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The sightseeing catalogue (POLICY, owner request 2026-11-18: a list of sights and "hot routes" for the sightseeing passengers who pay the most;
/// docs/SIGHTSEEING-CATALOGUE.md): every client tourist beacon text (tourist_NNNN_name, client 334925) with a theme category and a fame weight,
/// plus the famous systems that add fame to a beacon served in them. The embedded edo-sights-catalogue/1 file (Local/data/sights-catalogue.json)
/// holds client facts only and is built by testing_tools/sights-catalogue/build_sights_catalogue.py.
/// <para>EVIDENCE: a served tourist beacon's bodysiteId is 700000 + NNNN of its client text key (33 of the 35 captured beacons carry exactly that key's
/// Russian text; the other 2 carry a drifted text whose reviewed poi-labels pair names the same key). The catalogue never places a beacon: only the beacons
/// the host serves (space-sites.json, <see cref="INativeMissionWorld.TouristBeacons"/>) are stops, and a beacon takes a catalogue entry only when its
/// captured name (or its poi-labels pair) is that entry's Russian or English text (<see cref="Match"/>), so no name is ever invented.</para>
/// </summary>
internal sealed class NativeSightseeingCatalogue
{
    internal const string Format="edo-sights-catalogue/1";
    internal const int MinimumFame=1,MaximumFame=10;
    /// <summary>A client tourist beacon text: its key number (tourist_NNNN_name), theme category, fame (1..10) and the client's English and Russian name.</summary>
    internal sealed record Sight(int Number,string Category,int Fame,string En,string Ru);

    internal ulong SiteBase{get;}
    internal IReadOnlyDictionary<int,Sight> Sights{get;}
    internal IReadOnlyDictionary<string,int> FamousSystems{get;}
    /// <summary>The permit-locked systems by name (the client's system permit texts, build_sights_catalogue.py). EVIDENCE: 151 official sightseeing
    /// offers (6 givers, 181 stop systems) never stopped in one, although Sol (20 served beacons) lay 64 ly from a giver and Shinrarta Dezhra (8) 78 ly
    /// from another; so a beacon there is never a stop, whatever permits the commander holds.</summary>
    internal IReadOnlySet<string> PermitSystems{get;}
    private NativeSightseeingCatalogue(ulong siteBase,IReadOnlyDictionary<int,Sight> sights,IReadOnlyDictionary<string,int> famous,IReadOnlySet<string> permits)
    {SiteBase=siteBase;Sights=sights;FamousSystems=famous;PermitSystems=permits;}

    private static readonly Lazy<NativeSightseeingCatalogue> bundled=new(()=>
    {
        var assembly=typeof(NativeSightseeingCatalogue).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith(".sights-catalogue.json",StringComparison.Ordinal))
            ??throw new InvalidDataException("The embedded sightseeing catalogue is missing.");
        using Stream stream=assembly.GetManifestResourceStream(name)!;
        using var memory=new MemoryStream();stream.CopyTo(memory);
        return Parse(memory.ToArray());
    });
    /// <summary>The embedded catalogue (Local/data/sights-catalogue.json).</summary>
    internal static NativeSightseeingCatalogue Bundled=>bundled.Value;

    /// <summary>Parses and validates a catalogue; any invalid content throws.</summary>
    internal static NativeSightseeingCatalogue Parse(ReadOnlySpan<byte> utf8)
    {
        var reader=new Utf8JsonReader(utf8);
        using var document=JsonDocument.ParseValue(ref reader);
        var root=document.RootElement;
        if(root.GetProperty("format").GetString()!=Format)throw new InvalidDataException("Unknown sightseeing catalogue format.");
        var siteBase=root.GetProperty("siteBase").GetUInt64();
        if(siteBase==0)throw new InvalidDataException("Invalid sightseeing catalogue site base.");
        var sights=new Dictionary<int,Sight>();
        foreach(var row in root.GetProperty("sights").EnumerateArray())
        {
            var sight=new Sight(row.GetProperty("n").GetInt32(),Text(row,"category"),row.GetProperty("fame").GetInt32(),Text(row,"en"),Text(row,"ru"));
            if(sight.Number is <1 or >9999||sight.Fame is <MinimumFame or >MaximumFame||!sights.TryAdd(sight.Number,sight))
                throw new InvalidDataException("Invalid or duplicate sightseeing catalogue entry.");
        }
        var famous=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in root.GetProperty("famousSystems").EnumerateArray())
            if(row.GetProperty("fame").GetInt32() is var fame and >=0 and <=MaximumFame&&famous.TryAdd(Text(row,"system"),fame))continue;
            else throw new InvalidDataException("Invalid or duplicate famous system.");
        var permits=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in root.GetProperty("permitSystems").EnumerateArray())
            if(row.GetString() is {Length:>0 and <=128} name&&permits.Add(name.Trim()))continue;
            else throw new InvalidDataException("Invalid or duplicate permit system.");
        // A famous permit system would be dead data: a beacon there is never a stop.
        if(famous.Keys.Any(permits.Contains))throw new InvalidDataException("A famous system is a permit system.");
        return new(siteBase,sights,famous,permits);
    }
    /// <summary>True when <paramref name="systemName"/> is a permit-locked system (<see cref="PermitSystems"/>).</summary>
    internal bool PermitLocked(string systemName)=>PermitSystems.Contains(systemName.Trim());
    private static string Text(JsonElement row,string name)=>
        row.GetProperty(name).GetString() is {Length:>0 and <=128} text&&!text.Any(c=>char.IsControl(c)||c is ':' or ';' or '#' or '$' or '|' or '£')
            ?text:throw new InvalidDataException($"Invalid sightseeing catalogue {name}.");

    /// <summary>The catalogue entry of the served tourist beacon <paramref name="site"/> whose captured name is <paramref name="name"/>: the entry
    /// of key number site − <see cref="SiteBase"/> when the captured name, or the beacon's poi-labels pair, is that entry's Russian or English text;
    /// else null (an unknown or mismatching beacon is never named or weighted by the catalogue).</summary>
    internal Sight? Match(ulong site,string name,(string Ru,string En)? label)
    {
        if(site<=SiteBase||site-SiteBase>int.MaxValue||!Sights.TryGetValue((int)(site-SiteBase),out var sight))return null;
        bool Same(string? text)=>text is not null&&(string.Equals(text.Trim(),sight.Ru,StringComparison.Ordinal)||string.Equals(text.Trim(),sight.En,StringComparison.Ordinal));
        return Same(name)||label is var (ru,en)&&(Same(ru)||Same(en))?sight:null;
    }
    /// <summary>POLICY fame of a served beacon: its matched entry's fame (an unmatched beacon counts as a plain visitor beacon, 1) plus the famous-system
    /// bonus of its system, within 1..10.</summary>
    internal int Fame(ulong site,string name,string systemName,(string Ru,string En)? label)=>
        Math.Clamp((Match(site,name,label)?.Fame??MinimumFame)+FamousSystems.GetValueOrDefault(systemName.Trim()),MinimumFame,MaximumFame);
}

/// <summary>
/// Hot routes (POLICY, docs/SIGHTSEEING-CATALOGUE.md section 3): ordered sightseeing tours of 1..<see cref="NativeSightseeingFamily.MaximumStops"/>
/// distinct systems among a board's stop candidates, scored by fame and travel. EVIDENCE bounds kept: one beacon per system and distinct systems (every
/// official offer), at most 4 stops (official 1..4; the stored state accepts no more). The route is the stop order the passengers ask for; the client
/// follows it stop by stop (the captured advance), so a short tour is a real saving of jumps.
/// </summary>
internal static class NativeSightseeingRoutes
{
    /// <summary>A leg between two stops is at most this long (POLICY: about a 4–6 jump hop for a passenger ship).</summary>
    internal const double MaximumLegLy=120;
    /// <summary>Length scale of the heat score: a tour of this length counts as one unit of travel.</summary>
    internal const double LengthScaleLy=50;
    /// <summary>Bound the multi-stop search. Single-stop routes need no pairwise search.</summary>
    internal const int MaximumSystems=48;

    /// <summary>A tour: its stops in visiting order (one representative beacon per system, the best-fame one), the round-trip length from the giver and
    /// back, the sum of the systems' fame and the heat <see cref="Heat"/>.</summary>
    internal sealed record Route(IReadOnlyList<NativeTouristStop> Stops,double TourLy,int Fame,double Heat);

    /// <summary>Heat of a tour: total fame over the square root of its travel in <see cref="LengthScaleLy"/> units (at least 1): more and more famous sights
    /// raise it, longer flying lowers it.</summary>
    internal static double Heat(int fame,double tourLy)=>fame/Math.Sqrt(Math.Max(1,tourLy/LengthScaleLy));

    /// <summary>Distance between two candidate stops by their coordinates; infinity when one has none.</summary>
    internal static double Leg(NativeTouristStop a,NativeTouristStop b)=>a.At is var (ax,ay,az)&&b.At is var (bx,by,bz)
        ?Math.Sqrt((ax-bx)*(ax-bx)+(ay-by)*(ay-by)+(az-bz)*(az-bz)):double.PositiveInfinity;
    /// <summary>Round trip giver → stops in order → giver (the first and last legs are the stops' distances from the giver).</summary>
    internal static double Tour(IReadOnlyList<NativeTouristStop> order)
    {
        if(order.Count==0)return 0;
        var length=order[0].DistanceLy+order[^1].DistanceLy;
        for(var i=1;i<order.Count;i++)length+=Leg(order[i-1],order[i]);
        return length;
    }

    /// <summary>
    /// Every hot route of exactly <paramref name="stops"/> systems among <paramref name="pool"/> (the board's stop candidates), hottest first. One stop:
    /// every system. More: from each system as the anchor, add the system with the highest fame / √(1 + leg / 50) whose nearest leg to the route is at most
    /// <see cref="MaximumLegLy"/> until the size is reached (an anchor that cannot reach it gives no route); duplicates collapse; each route is put in its
    /// shortest visiting order whose every leg is at most <see cref="MaximumLegLy"/> (all orders of ≤ 4 stops are tried; a set with no such order, e.g.
    /// a star around one hub, gives no route). Deterministic, no draw.
    /// </summary>
    internal static IReadOnlyList<Route> Plan(IReadOnlyList<NativeTouristStop> pool,int stops)
    {
        if(stops<1)return [];
        // One node per system: its best-fame beacon (ties: the lowest site), with coordinates; the hottest single stops first.
        var systems=pool.Where(stop=>stop.At is not null).GroupBy(stop=>stop.System)
            .Select(group=>group.OrderByDescending(stop=>stop.Fame).ThenBy(stop=>stop.Site).First())
            .OrderByDescending(stop=>Heat(stop.Fame,2*stop.DistanceLy)).ThenBy(stop=>stop.System)
            .Take(stops==1?pool.Count:MaximumSystems).ToArray();
        var routes=new Dictionary<string,Route>(StringComparer.Ordinal);
        foreach(var anchor in systems)
        {
            var members=new List<NativeTouristStop>{anchor};
            while(members.Count<stops)
            {
                NativeTouristStop? best=null;var score=double.NegativeInfinity;
                foreach(var next in systems)
                {
                    if(members.Contains(next))continue;
                    var leg=members.Min(member=>Leg(member,next));
                    if(leg>MaximumLegLy)continue;
                    var value=next.Fame/Math.Sqrt(1+leg/LengthScaleLy);
                    if(value>score||value==score&&best is not null&&next.System<best.System){best=next;score=value;}
                }
                if(best is null)break;
                members.Add(best);
            }
            if(members.Count!=stops)continue;
            var key=string.Join(",",members.Select(member=>member.System).Order());
            if(routes.ContainsKey(key))continue;
            // The members form a tree of short legs, not always a path: a set with no visiting order of short legs (a star) gives no route.
            if(Shortest(members) is not {} order)continue;
            var fame=order.Sum(stop=>stop.Fame);var tour=Tour(order);
            routes[key]=new(order,Math.Round(tour,6),fame,Heat(fame,tour));
        }
        return routes.OrderByDescending(pair=>pair.Value.Heat).ThenBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>pair.Value).ToArray();
    }
    /// <summary>The visiting order with the shortest round trip among the orders whose every leg is at most <see cref="MaximumLegLy"/> (ties: the
    /// first order found, members in their given order first); null when no order keeps every leg short.</summary>
    internal static IReadOnlyList<NativeTouristStop>? Shortest(IReadOnlyList<NativeTouristStop> members)
    {
        IReadOnlyList<NativeTouristStop>? best=null;var length=double.PositiveInfinity;
        foreach(var order in Permutations(members))
        {
            var legal=true;
            for(var i=1;i<order.Count&&legal;i++)legal=Leg(order[i-1],order[i])<=MaximumLegLy;
            if(!legal)continue;
            var tour=Tour(order);
            if(tour<length-1e-9){best=order;length=tour;}
        }
        return best;
    }
    private static IEnumerable<IReadOnlyList<NativeTouristStop>> Permutations(IReadOnlyList<NativeTouristStop> items)
    {
        if(items.Count<=1){yield return items;yield break;}
        for(var i=0;i<items.Count;i++)
        {
            var rest=items.Where((_,index)=>index!=i).ToArray();
            foreach(var tail in Permutations(rest))yield return [items[i],..tail];
        }
    }
}
