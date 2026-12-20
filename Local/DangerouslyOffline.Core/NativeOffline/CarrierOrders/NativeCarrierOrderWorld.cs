using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>An orderable commodity: id, symbol, display name, category, whether it needs the Secure Warehouse.</summary>
internal sealed record CarrierOrderGood(uint Id,string Symbol,string Name,string Category,bool Illegal);
/// <summary>A market selling a commodity near the carrier (pack baseline: stock above 0, a price, not prohibited there).</summary>
internal sealed record CarrierOrderSeller(ulong MarketId,string Station,ulong SystemAddress,string SystemName,double[] Coords,double DistanceLy,long Price,
    int LargePads,int MediumPads,bool PadsKnown)
{
    /// <summary>True when a ship needing <paramref name="pad"/> (S, M, L) can land (unknown pads: assumed yes).</summary>
    internal bool Serves(string pad)=>!PadsKnown||pad switch{"L"=>LargePads>0,"M"=>LargePads+MediumPads>0,_=>true};
}
internal sealed record CarrierOrderPlace(string Name,double DistanceLy);
/// <summary>The sellers of every commodity near one carrier position, each list nearest first (distance, then market id).</summary>
internal sealed class CarrierOrderVicinity(IReadOnlyDictionary<uint,IReadOnlyList<CarrierOrderSeller>> sellers,int systems)
{
    internal IReadOnlyDictionary<uint,IReadOnlyList<CarrierOrderSeller>> Sellers{get;}=sellers;
    internal int SystemsScanned{get;}=systems;
    internal IReadOnlyList<CarrierOrderSeller> Of(uint commodity)=>Sellers.TryGetValue(commodity,out var list)?list:[];
}

/// <summary>
/// What the delivery orders need from the galaxy (CARRIER-ORDERS.md section 3): the orderable goods, the nearest populated system (the 50 ly rule)
/// and the markets selling each good near the carrier. Tests inject their own.
/// </summary>
internal interface ICarrierOrderWorld
{
    // Automatic spending requires positive population at the actual address, never a rounded distance.
    CarrierOrderPlace? LocalPopulation(ulong system)=>null;
    IReadOnlyList<CarrierOrderGood> Goods{get;}
    /// <summary>The nearest populated system to the carrier's system (itself when populated, distance 0); null when unknown (catalogue loading).</summary>
    CarrierOrderPlace? NearestPopulated(ulong system,double[]? coords);
    /// <summary>The sellers near the carrier; null while the system catalogue is loading.</summary>
    CarrierOrderVicinity? Vicinity(ulong system,double[]? coords);
}

/// <summary>
/// The real order world: the economy pack (markets, populations, commodity names) and the carrier route catalogue (every populated system with
/// pack coordinates, in 500 ly cells). POLICY: the vicinity is the <see cref="NativeCarrierOrderRules.SearchSystems"/> populated systems nearest to the
/// carrier within <see cref="NativeCarrierOrderRules.SearchRadiusLy"/>, read once per carrier position (a few cached), on a private pack reader
/// so the market view's own shard list is not flushed (what stays parsed is the process-wide budget of the pack, <see cref="EconomyPack.ProcessCacheBytes"/>, which these reads share). Prices are the pack baseline (the local market deltas of the commander's state are not applied).
/// </summary>
internal sealed class NativeCarrierOrderWorld(Func<EconomyPack?> pack,Func<NativeCarrierRouteCatalog?> catalog):ICarrierOrderWorld
{
    private const int CachedVicinities=4;
    private readonly object gate=new();
    private readonly List<(ulong System,object? Pack,object? Catalog,CarrierOrderVicinity Vicinity)> cache=[];
    private (EconomyPack Live,EconomyPack Reader)? reader;
    private (object? Pack,IReadOnlyList<CarrierOrderGood> Goods)? goods;

    public IReadOnlyList<CarrierOrderGood> Goods
    {
        get
        {
            EconomyPack? live=null;
            try{live=pack();}catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            lock(gate)
            {
                if(goods is {} known&&ReferenceEquals(known.Pack,live))return known.Goods;
                var list=EconomyReference.BundledNative.Values
                    .Where(info=>!NativeCarrierOrderRules.ExcludedCategories.Contains(info.Category.Trim(),StringComparer.OrdinalIgnoreCase))
                    .OrderBy(info=>info.Id)
                    .Select(info=>new CarrierOrderGood(info.Id,info.Name,live?.Commodities.GetValueOrDefault(info.Id)?.Name is {Length:>0} name?name:NativeCarrierOrderRules.Spell(info.Name),
                        info.Category.Trim(),NativeCarrierOrderRules.IsIllegal(info.Category))).ToArray();
                goods=(live,list);
                return list;
            }
        }
    }

    public CarrierOrderPlace? LocalPopulation(ulong system)
    {
        try{return pack()?.GetSystem(system) is {Population:>0} own?new(own.Name,0):null;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
    public CarrierOrderPlace? NearestPopulated(ulong system,double[]? coords)
    {
        SystemEconomy? own=null;
        try{own=pack()?.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(own is {Population:>0})return new(own.Name,0);
        if(catalog() is not {} systems)return null;
        var at=coords is {Length:3}?coords:own?.Coords is {} c?[c.X,c.Y,c.Z]:null;
        if(at is null)return null;
        int? best=null;double nearest=double.MaxValue;
        foreach(var row in Around(systems,at))
        {
            if(systems.Address(row)==system)continue;   // the carrier's own system is not populated (the pack says so)
            var p=systems.Coords(row);var d=NativeCarrierOrderRules.Distance(at,[p.X,p.Y,p.Z]);
            if(d<nearest||d==nearest&&best is {} b&&systems.Address(row)<systems.Address(b)){nearest=d;best=row;}
        }
        return best is {} found?new(systems.Name(found),nearest):new("",double.MaxValue);
    }

    public CarrierOrderVicinity? Vicinity(ulong system,double[]? coords)
    {
        EconomyPack? live;
        try{live=pack();}catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){live=null;}
        var systems=catalog();
        if(systems is null||live is null)return null;
        lock(gate)
        {
            foreach(var entry in cache)if(entry.System==system&&ReferenceEquals(entry.Pack,live)&&ReferenceEquals(entry.Catalog,systems))return entry.Vicinity;
        }
        var at=coords is {Length:3}?coords:systems.Row(system) is {} own?Triple(systems.Coords(own)):null;
        var candidates=new List<(double Distance,ulong Address)>();
        if(at is not null)
            foreach(var row in Around(systems,at))
            {
                var d=NativeCarrierOrderRules.Distance(at,Triple(systems.Coords(row)));
                if(d<=NativeCarrierOrderRules.SearchRadiusLy)candidates.Add((d,systems.Address(row)));
            }
        if(!candidates.Any(c=>c.Address==system))candidates.Add((0,system));
        candidates.Sort((a,b)=>a.Distance!=b.Distance?a.Distance.CompareTo(b.Distance):a.Address.CompareTo(b.Address));
        var source=Reader(live);
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        var sellers=new Dictionary<uint,List<CarrierOrderSeller>>();
        var scanned=0;var largeLoads=0L;
        foreach(var (distance,address) in candidates.Take(NativeCarrierOrderRules.SearchSystems))
        {
            SystemEconomy? economy;
            try
            {
                economy=source.SystemIfCheap(address);
                if(economy is null&&largeLoads<NativeCarrierOrderRules.SearchLargeShards)
                {
                    var before=source.ShardLoads;
                    economy=source.GetSystem(address);
                    largeLoads+=source.ShardLoads-before;
                }
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){economy=null;}
            scanned++;
            if(economy is null)continue;
            var place=economy.Coords is {} c?new[]{c.X,c.Y,c.Z}:at??[0,0,0];
            foreach(var market in economy.Markets)
            {
                if(market.IsFleetCarrier)continue;
                var pads=market.Pads;var known=pads.Large+pads.Medium+pads.Small>0;
                foreach(var row in market.Commodities)
                {
                    if(row.Supply<=0||row.BuyPrice<=0||market.IsProhibited(row.CommodityId))continue;
                    if(!sellers.TryGetValue(row.CommodityId,out var list))sellers[row.CommodityId]=list=[];
                    list.Add(new(market.MarketId,market.Name,address,economy.Name,place,Math.Round(distance,2),row.BuyPrice,pads.Large,pads.Medium,known));
                }
            }
        }
        var vicinity=new CarrierOrderVicinity(sellers.ToDictionary(pair=>pair.Key,pair=>(IReadOnlyList<CarrierOrderSeller>)pair.Value
            .OrderBy(seller=>seller.DistanceLy).ThenBy(seller=>seller.MarketId).ToArray()),scanned);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.order.vicinity",
            "The markets near the carrier were read for delivery orders (once per carrier position).",
            new Dictionary<string,string?>{["systems"]=scanned.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sellers"]=sellers.Sum(pair=>pair.Value.Count).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["ms"]=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0",System.Globalization.CultureInfo.InvariantCulture)});
        lock(gate)
        {
            cache.Insert(0,(system,live,systems,vicinity));
            if(cache.Count>CachedVicinities)cache.RemoveAt(cache.Count-1);
        }
        return vicinity;
    }

    /// <summary>A private reader of the live pack's directory (2 cached shards); the live pack itself when it cannot be opened.</summary>
    private EconomyPack Reader(EconomyPack live)
    {
        lock(gate)
        {
            if(reader is {} known&&ReferenceEquals(known.Live,live))return known.Reader;
            EconomyPack opened;
            try{opened=EconomyPack.Open(live.Root,cacheShards:2,blackMarketEverywhere:live.BlackMarketEverywhere,cacheBytes:128L<<20);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException){opened=live;}
            reader=(live,opened);
            return opened;
        }
    }

    private static double[] Triple((double X,double Y,double Z) p)=>[p.X,p.Y,p.Z];
    /// <summary>The catalogue rows of the 27 cells (500 ly each) around <paramref name="at"/>.</summary>
    private static IEnumerable<int> Around(NativeCarrierRouteCatalog systems,double[] at)
    {
        int cx=NativeCarrierRouteCatalog.Cell(at[0]),cy=NativeCarrierRouteCatalog.Cell(at[1]),cz=NativeCarrierRouteCatalog.Cell(at[2]);
        for(var dx=-1;dx<=1;dx++)for(var dy=-1;dy<=1;dy++)for(var dz=-1;dz<=1;dz++)
        {
            var (start,count)=systems.CellRows(cx+dx,cy+dy,cz+dz);
            for(var row=start;row<start+count;row++)yield return row;
        }
    }
}
