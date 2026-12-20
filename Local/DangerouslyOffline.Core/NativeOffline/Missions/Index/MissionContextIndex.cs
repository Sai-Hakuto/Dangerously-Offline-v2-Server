using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>The read API the family generators get (docs/MISSION-LOGIC-SPEC.md section 6.6). Read-only and thread-safe.</summary>
internal interface IMissionContextIndex
{
    bool Ready{get;}
    MissionBoardContext? Context(ulong system,ulong market,long now);
    MissionNeighbourhood Around(ulong system);
    IReadOnlyList<MissionCandidate> Stations(ulong system,MissionStationQuery query,long now);
    IReadOnlyList<MissionCandidate> Systems(ulong system,MissionSystemQuery query,long now);
    IReadOnlyList<MissionCandidate> Settlements(ulong system,MissionSettlementQuery query,long now);
    IReadOnlyList<MissionLane> Lanes(ulong system,MissionLaneKind kind);
    IReadOnlyList<MissionStackGood> Stack(ulong system,ulong market,long now);
    void Invalidate(ulong system);
}

/// <summary>
/// The mission context index (MCI, docs/MISSION-LOGIC-SPEC.md section 6, slice 0): every populated system, every indexed market and the faction
/// tables as flat arrays, so "what is around this station" and "where can a mission of this type go" are array passes over at most a
/// neighbourhood (≤ ~1,200 systems in the densest bubble), never a pack shard.
/// <list type="bullet">
/// <item>Static layer (this class): a pure function of the daily digest, the market route index (<see cref="EconomyRouteIndex"/>, every market
/// with its rows) and the body-site sidecar (rings, placed settlements). Immutable, so reads need no lock. Persisted as
/// <c>mci-&lt;key&gt;.bin</c> (<see cref="FileFormat"/>) next to the route index.</item>
/// <item>Station rows are small for every market; the market summary (economy shares, production and consumption, surpluses, shortages, the
/// stack set) is kept only for space stations: the ground view needs placement, owner and economy, not rows (MEASURED 2026-11-19: 626,674
/// markets, 365,789 of them settlements and installations).</item>
/// <item>Spatial lookups reuse the mission neighbour grid (<see cref="NativeMissionNeighbourIndex"/>); the index keeps no coordinates.</item>
/// <item>Live layer (<see cref="MissionContextLive"/>): the BGS and scheduled states, overrides and the small site sets, overlaid at read time and
/// cached per hourly epoch; never a rebuild.</item>
/// </list>
/// Nothing in mission generation reads the index in slice 0.
/// </summary>
internal sealed class MissionContextIndex:IMissionContextIndex
{
    internal const string FileFormat="edo-mission-context/2";
    /// <summary>The build logic's version, part of the file key: bump it with any change to what a build writes (summaries, medians, thresholds), so
    /// a file an earlier build wrote is never loaded as current.</summary>
    internal const string BuildVersion="2026-11-19.3";
    private static readonly byte[] Magic=Encoding.ASCII.GetBytes("EDO-MCIDX-1\n");
    internal const int SurplusSlots=6,ShortageSlots=6,EconomySlots=3,MaximumFactions=16;
    internal const byte NoController=255;
    /// <summary>POLICY: the neighbourhood LRU (spec 6.4: a commander revisits few systems) and the inverted-result cache.</summary>
    internal const int NeighbourhoodCache=64,ResultCache=256;
    /// <summary>Station kind byte: class in bits 0-3, largest pad in bits 4-5, placed (body site known) bit 6, generated rows bit 7.</summary>
    private const byte PlacedBit=1<<6,GeneratedBit=1<<7;
    /// <summary>Influence (parts per 10,000) in bits 0-14, the faction's home system flag in bit 15.</summary>
    private const ushort HomeBit=1<<15;

    internal string Key{get;}
    private readonly Arrays a;
    private readonly Func<NativeMissionNeighbourIndex?> grid;
    private readonly Lock cacheGate=new();
    private readonly Dictionary<ulong,LinkedListNode<MissionNeighbourhood>> hoods=[];
    private readonly LinkedList<MissionNeighbourhood> hoodOrder=new();
    private readonly Dictionary<(ulong,object,long,long),IReadOnlyList<MissionCandidate>> results=[];
    private readonly Queue<(ulong,object,long,long)> resultOrder=new();
    internal MissionContextLive Live{get;}

    internal int SystemCount=>a.SAddress.Length;
    internal int StationCount=>a.TMarket.Length;
    internal int SummaryCount=>a.UProduction.Length;
    internal int FactionEntries=>a.FName.Length;
    internal int FactionNames=>a.NameStarts.Length-1;
    public bool Ready=>true;

    private MissionContextIndex(string key,Arrays arrays,Func<NativeMissionNeighbourIndex?> grid,MissionContextLive? live)
    {
        Key=key;a=arrays;this.grid=grid;Live=live??new MissionContextLive();
        Live.Attach(this);
    }
    /// <summary>The same static layer bound to another live layer (another world's BGS view and colony): the arrays are shared, the caches are not.</summary>
    internal MissionContextIndex Bind(MissionContextLive live)=>new(Key,a,grid,live);
    /// <summary>Heap bytes of the static arrays (exact element bytes plus the array headers).</summary>
    internal long Bytes=>a.Bytes;

    // ================================================================ build
    /// <summary>One digest row as the build keeps it (codes only, so a page's strings are released as soon as it is read).</summary>
    internal readonly record struct DigestFacts(ulong Address,byte Allegiance,byte Government,byte PrimaryEconomy,byte SecondaryEconomy,MissionSecurity Security,MissionPopulation Population)
    {
        internal static DigestFacts Of(ulong address,string allegiance,string government,string primaryEconomy,string secondaryEconomy,string security,long population)=>
            new(address,MissionContextCodes.Allegiance(allegiance),MissionContextCodes.Government(government),MissionContextCodes.Economy(primaryEconomy),
                MissionContextCodes.Economy(secondaryEconomy),MissionContextCodes.Security(security),MissionContextCodes.Population(population));
    }

    /// <summary>What one build measured.</summary>
    internal readonly record struct BuildResult(int Systems,int Stations,int Summaries,int FactionEntries,int FactionNames,int OutsideDigest,long Milliseconds,long SleptMilliseconds=0);

    /// <summary>
    /// Builds the static layer. <paramref name="digest"/>: the populated systems (any order); <paramref name="routes"/>: the market route index
    /// (every indexed market with its rows); <paramref name="bodies"/>: the body-site sidecar (rings, placed settlements; null: none);
    /// <paramref name="reference"/>: the commodity reference the route index was built with; <paramref name="factionHome"/>: a faction's home
    /// system (the faction index; null: no home flags). The result is the same for the same inputs whatever their order, so two builds write the
    /// same bytes.
    /// </summary>
    /// <param name="duty">The share of one core the build may use (0 &lt; duty ≤ 1; 1: no throttle). Thread priority is a no-op on Linux, so the
    /// host throttles by time (<see cref="DutyCycle"/>) over every phase: the digest, the body-site pass and the route-index pass.</param>
    internal static (MissionContextIndex Index,BuildResult Result) Build(string key,IEnumerable<DigestFacts> digest,EconomyRouteIndex? routes,Func<ulong,SystemBodySites?>? bodies,
        EconomyReference reference,Func<NativeMissionNeighbourIndex?> grid,MissionContextLive? live=null,CancellationToken cancel=default,double duty=1,
        Func<string,ulong>? factionHome=null)
    {
        var watch=Stopwatch.StartNew();
        var throttle=new DutyCycle(duty,cancel);
        var builder=new Builder(reference,factionHome);
        var digestRows=digest.Select(row=>{throttle.Step();return row;}).GroupBy(row=>row.Address&FactionIdentity.SystemMask).Select(group=>group.First())
            .OrderBy(row=>row.Address&FactionIdentity.SystemMask).ToArray();
        var routeCount=routes?.Count??0;
        // The body facts first, in the sidecar's shard order (BodySiteCatalog shards by the address's low 12 bits and caches 16 shards): one shard
        // read per shard instead of one per system (MEASURED: per-system order took minutes on the real pack). Only ring counts and placed ids are kept.
        var rings=new Dictionary<ulong,int>();var placed=new HashSet<ulong>();
        if(bodies is not null)
        {
            var all=digestRows.Select(row=>row.Address&FactionIdentity.SystemMask).Concat(Enumerable.Range(0,routeCount).Select(routes!.AddressAt)).Distinct()
                .OrderBy(address=>address&0xFFF).ThenBy(address=>address);
            foreach(var address in all)
            {
                throttle.Step();
                if(bodies(address) is not {} found)continue;
                if(found.Rings.Count>0)rings[address]=found.Rings.Count;
                foreach(var market in found.Sites.Keys)placed.Add(market);
            }
        }
        // Merge the sorted digest with the sorted route index: one pass, one system at a time.
        int d=0,r=0,outside=0;
        while(d<digestRows.Length||r<routeCount)
        {
            throttle.Step();
            var da=d<digestRows.Length?digestRows[d].Address&FactionIdentity.SystemMask:ulong.MaxValue;
            var ra=r<routeCount?routes!.AddressAt(r):ulong.MaxValue;
            var address=Math.Min(da,ra);
            DigestFacts? facts=da==address?digestRows[d++]:null;
            EconomyRouteIndex.IndexedSystem? head=null;
            if(ra==address)
            {
                r++;
                // A system the route index lists but cannot read (a damaged record, or the index disposed under the build) fails the build: a
                // partial index must never be written as if it were complete.
                head=routes!.ReadHead(address)??throw new InvalidDataException("The route index lists system "+address+" but its record cannot be read.");
            }
            builder.Add(address,facts,head,routes,rings.GetValueOrDefault(address),placed);
            if(facts is null)outside++;
        }
        cancel.ThrowIfCancellationRequested();
        var index=new MissionContextIndex(key,builder.Finish(),grid,live);
        return (index,new(index.SystemCount,index.StationCount,index.SummaryCount,index.FactionEntries,index.FactionNames,outside,watch.ElapsedMilliseconds,throttle.SleptMilliseconds));
    }

    /// <summary>
    /// A time-based throttle: after every <see cref="Slice"/> of work it sleeps long enough that the work is <c>duty</c> of the wall time (25%: 5 ms
    /// of work, 15 ms of sleep). Cheap to call per row. Also the build's cancellation point.
    /// </summary>
    internal sealed class DutyCycle(double duty,CancellationToken cancel)
    {
        internal static readonly TimeSpan Slice=TimeSpan.FromMilliseconds(5);
        private readonly double duty=double.IsFinite(duty)?Math.Clamp(duty,0.01,1):1;
        private readonly Stopwatch busy=Stopwatch.StartNew();
        private int calls;
        internal long SleptMilliseconds{get;private set;}
        internal void Step()
        {
            if((++calls&15)!=0)return;
            cancel.ThrowIfCancellationRequested();
            if(duty>=1||busy.Elapsed<Slice)return;
            var sleep=busy.Elapsed.TotalMilliseconds*(1-duty)/duty;
            if(cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(sleep)))cancel.ThrowIfCancellationRequested();
            SleptMilliseconds+=(long)sleep;
            busy.Restart();
        }
    }

    /// <summary>Reads the populated rows of a pack's daily digest (sha256-verified pages).</summary>
    internal static IEnumerable<DigestFacts> DigestOf(EconomyPack pack)
    {
        if(pack.DailyDigestSha256 is not {} hash)throw new InvalidDataException("The economy pack has no daily digest.");
        var digest=DailyDigestPack.Load(pack.Root,hash);
        for(var page=0;page<digest.Pages;page++)
            foreach(var row in digest.ReadPage(page))
                yield return DigestFacts.Of(row.Address,row.Allegiance,row.Government,row.PrimaryEconomy,row.SecondaryEconomy,row.Security,row.Population);
    }

    /// <summary>
    /// The file key: the route index's pack key, the body-site manifest, the format and the code tables the rows store (state, government,
    /// economy and stack lists): a new pack, sidecar, format or table is a new file, never a silent reinterpretation of an old one.
    /// </summary>
    internal static string KeyOf(string routeKey,string? bodySitesDirectory)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(routeKey));
        var manifest=bodySitesDirectory is null?null:Path.Combine(bodySitesDirectory,"manifest.json");
        if(manifest is not null&&File.Exists(manifest))hash.AppendData(File.ReadAllBytes(manifest));
        hash.AppendData(Encoding.ASCII.GetBytes(FileFormat));
        hash.AppendData(Encoding.ASCII.GetBytes(BuildVersion));
        hash.AppendData(Encoding.UTF8.GetBytes(MissionContextCodes.Schema));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }
    internal static string FilePath(string directory,string key)=>Path.Combine(directory,"mci-"+key+".bin");

    private sealed class Builder(EconomyReference reference,Func<string,ulong>? factionHome)
    {
        /// <summary>Price histogram per commodity: buy price as a percentage of the reference mean, 0..<see cref="HistogramTop"/> (the last bucket holds the rest).</summary>
        private const int HistogramTop=500;
        private readonly Dictionary<uint,int> commodity=[];private readonly List<uint> commodityIds=[];private readonly List<long[]> histograms=[];
        private readonly Dictionary<string,int> faction=new(StringComparer.Ordinal);private readonly List<string> factionNames=[];
        private readonly uint[] stackIds=MissionContextCodes.StackGoods.Select(symbol=>reference.IdForSymbol(symbol)??0).ToArray();
        private Dictionary<uint,int>? stackBit;
        private readonly List<ulong> sAddress=[];private readonly List<byte> sAllegiance=[],sGovernment=[],sSecurity=[],sEconomy=[],sEconomy2=[],sPopulation=[],sRings=[],sFactionCount=[],sController=[];
        private readonly List<ushort> sFlags=[],sStationCount=[];private readonly List<int> sFactionStart=[],sStationStart=[];
        private readonly List<int> fName=[];private readonly List<ushort> fInfluence=[];private readonly List<byte> fCodes=[];private readonly List<uint> fActive=[];
        private readonly List<ulong> tMarket=[];private readonly List<byte> tKind=[],tServices=[],tController=[],tEconomy=[];private readonly List<ushort> tLs=[];private readonly List<int> tSummary=[];
        private readonly List<byte> uEconomy=[],uShare=[],uProduction=[],uConsumption=[],uSurplusClass=[],uShortageClass=[];private readonly List<ushort> uSurplus=[],uShortage=[];
        /// <summary>Raw buy prices of the surplus slots and stack entries: turned into ratios against the pack median in <see cref="Finish"/>.</summary>
        private readonly List<int> uSurplusPrice=[],kPrice=[];
        private readonly List<int> uStackStart=[];private readonly List<byte> kBit=[],kSupply=[];
        // Per-station scratch, reused for every station (the build allocates per system only what the route index's head read needs).
        private readonly List<(uint Id,long Supply,long Demand,long Buy)> rowBuffer=[];
        private readonly List<(uint Id,double Value,byte Class,long Buy)> sold=[];
        private readonly List<(uint Id,double Value,byte Class)> bought=[];
        private readonly SortedDictionary<int,(byte Supply,long Buy)> stack=[];
        private readonly List<(string Key,double Value)> economies=[];
        private readonly List<int> order=[];
        private Action<uint,long,long,long,long>? visit;
        private static readonly Comparison<(uint Id,double Value,byte Class,long Buy)> ByValueSold=(x,y)=>x.Value!=y.Value?y.Value.CompareTo(x.Value):x.Id.CompareTo(y.Id);
        private static readonly Comparison<(uint Id,double Value,byte Class)> ByValueBought=(x,y)=>x.Value!=y.Value?y.Value.CompareTo(x.Value):x.Id.CompareTo(y.Id);
        private static readonly Comparison<(string Key,double Value)> ByShare=(x,y)=>x.Value!=y.Value?y.Value.CompareTo(x.Value):string.CompareOrdinal(x.Key,y.Key);

        private int Commodity(uint id)
        {
            if(!commodity.TryGetValue(id,out var index)){index=commodityIds.Count;commodity[id]=index;commodityIds.Add(id);histograms.Add(new long[HistogramTop+1]);}
            return index;
        }
        private int Faction(string name){if(!faction.TryGetValue(name,out var index)){index=factionNames.Count;faction[name]=index;factionNames.Add(name);}return index;}
        private int StackBit(uint id)
        {
            stackBit??=Enumerable.Range(0,stackIds.Length).Where(bit=>stackIds[bit]!=0).GroupBy(bit=>stackIds[bit]).ToDictionary(group=>group.Key,group=>group.First());
            return stackBit.TryGetValue(id,out var value)?value:-1;
        }

        internal void Add(ulong address,DigestFacts? digest,EconomyRouteIndex.IndexedSystem? head,EconomyRouteIndex? routes,int rings,IReadOnlySet<ulong> placed)
        {
            var system=head?.System;
            var row=sAddress.Count;
            sAddress.Add(address);
            var facts=digest??DigestFacts.Of(address,system?.Allegiance??"",system?.Government??"",system?.PrimaryEconomy??"",system?.SecondaryEconomy??"",system?.Security??"",system?.Population??0);
            sAllegiance.Add(facts.Allegiance);sGovernment.Add(facts.Government);sSecurity.Add((byte)facts.Security);
            sEconomy.Add(facts.PrimaryEconomy);sEconomy2.Add(facts.SecondaryEconomy);sPopulation.Add((byte)facts.Population);
            var flags=MissionSystemFlags.None;
            if(digest is null)flags|=MissionSystemFlags.OutsideDigest;
            if(rings>0)flags|=MissionSystemFlags.Rings;
            sRings.Add((byte)Math.Min(255,rings));
            // Faction table (pack order, at most MaximumFactions).
            sFactionStart.Add(fName.Count);
            var factions=system?.Factions??[];
            var count=Math.Min(factions.Count,MaximumFactions);
            byte controller=NoController;
            for(var i=0;i<count;i++)
            {
                var f=factions[i];
                fName.Add(Faction(f.Name));
                var home=(factionHome?.Invoke(f.Name)??0)&FactionIdentity.SystemMask;
                fInfluence.Add((ushort)((int)Math.Clamp(Math.Round((f.Influence??0)*10_000),0,10_000)|(home!=0&&home==address?HomeBit:0)));
                var government=MissionContextCodes.Government(f.Government);
                fCodes.Add((byte)(government|MissionContextCodes.Allegiance(f.Allegiance)<<4));
                fActive.Add(MissionContextCodes.StateMask(f.ActiveStates)|(f.ActiveStates.Count==0?MissionContextCodes.StateBit(f.State):0));
                if(government==MissionContextCodes.AnarchyGovernment)flags|=MissionSystemFlags.AnarchyFaction;
                if(system!.ControllingFaction?.Name==f.Name)controller=(byte)i;
            }
            sFactionCount.Add((byte)count);sController.Add(controller);
            sFlags.Add((ushort)flags);
            // Stations by market id.
            sStationStart.Add(tMarket.Count);
            var stations=0;
            if(system is not null&&routes is not null)
            {
                order.Clear();for(var i=0;i<system.Markets.Count;i++)order.Add(i);
                order.Sort((x,y)=>system.Markets[x].MarketId.CompareTo(system.Markets[y].MarketId));
                foreach(var i in order){AddStation(system,i,head!,routes,placed,factions,count);stations++;}
            }
            sStationCount.Add((ushort)Math.Min(stations,ushort.MaxValue));
        }

        private void AddStation(SystemEconomy system,int index,EconomyRouteIndex.IndexedSystem head,EconomyRouteIndex routes,IReadOnlySet<ulong> placed,
            IReadOnlyList<EconomyFaction> factions,int factionCount)
        {
            var market=system.Markets[index];
            var stationClass=MissionContextCodes.Class(market.Type);
            var pad=market.Pads.Large>0?3:market.Pads.Medium>0?2:market.Pads.Small>0?1:0;
            tMarket.Add(market.MarketId);
            tKind.Add((byte)((int)stationClass|pad<<4|(placed.Contains(market.MarketId)?PlacedBit:0)|(head.Generated[index]?GeneratedBit:0)));
            tLs.Add(MissionContextCodes.EncodeLs(market.Distance));
            tServices.Add((byte)MissionContextCodes.Services(market));
            byte controller=NoController;
            for(var f=0;f<factionCount;f++)if(factions[f].Name==market.ControllingFaction){controller=(byte)f;break;}
            tController.Add(controller);
            economies.Clear();
            foreach(var (name,share) in market.Economies)economies.Add((name,share));
            economies.Sort(ByShare);
            if(economies.Count>EconomySlots)economies.RemoveRange(EconomySlots,economies.Count-EconomySlots);
            tEconomy.Add(economies.Count>0?MissionContextCodes.Economy(economies[0].Key):MissionContextCodes.Economy(market.PrimaryEconomy));
            if(MissionContextCodes.Ground(stationClass)){tSummary.Add(-1);return;}
            // The market summary of a space station (spec 6.3).
            tSummary.Add(uProduction.Count);
            for(var e=0;e<EconomySlots;e++)
            {
                if(e<economies.Count){uEconomy.Add(MissionContextCodes.Economy(economies[e].Key));uShare.Add((byte)Math.Clamp(Math.Round(economies[e].Value*(economies[e].Value<=1?100:1)),0,100));}
                else if(e==0&&market.PrimaryEconomy.Length>0){uEconomy.Add(MissionContextCodes.Economy(market.PrimaryEconomy));uShare.Add(100);}
                else{uEconomy.Add(0);uShare.Add(0);}
            }
            rowBuffer.Clear();
            routes.VisitRows(head,index,visit??=(id,supply,demand,buy,_)=>rowBuffer.Add((id,supply,demand,buy)));
            double produced=0,consumed=0;
            sold.Clear();bought.Clear();stack.Clear();
            foreach(var (id,supply,demand,buy) in rowBuffer)
            {
                var mean=reference.MeanPrice(id);var unit=Math.Max(1,mean);
                if(supply>0&&buy>0)
                {
                    produced+=(double)supply*unit;
                    var slot=Commodity(id);
                    if(mean>0)histograms[slot][Math.Min(HistogramTop,(int)Math.Round(100.0*buy/mean))]++;
                    sold.Add((id,(double)supply*unit,MissionContextCodes.SupplyClass(supply),buy));
                    if(StackBit(id) is var bit and >=0)stack[bit]=(MissionContextCodes.SupplyClass(supply),buy);
                }
                else if(demand>0&&supply<=0)
                {
                    consumed+=(double)demand*unit;
                    bought.Add((id,(double)demand*unit,MissionContextCodes.SupplyClass(demand)));
                }
            }
            var total=produced+consumed;
            uProduction.Add((byte)(total<=0?0:Math.Round(255*produced/total)));
            uConsumption.Add((byte)(total<=0?0:Math.Round(255*consumed/total)));
            sold.Sort(ByValueSold);
            bought.Sort(ByValueBought);
            for(var s=0;s<SurplusSlots;s++)
            {
                if(s<sold.Count){uSurplus.Add((ushort)(Commodity(sold[s].Id)+1));uSurplusClass.Add(sold[s].Class);uSurplusPrice.Add((int)Math.Min(int.MaxValue,sold[s].Buy));}
                else{uSurplus.Add(0);uSurplusClass.Add(0);uSurplusPrice.Add(0);}
            }
            for(var s=0;s<ShortageSlots;s++)
            {
                if(s<bought.Count){uShortage.Add((ushort)(Commodity(bought[s].Id)+1));uShortageClass.Add(bought[s].Class);}
                else{uShortage.Add(0);uShortageClass.Add(0);}
            }
            uStackStart.Add(kBit.Count);
            foreach(var (bit,entry) in stack){kBit.Add((byte)bit);kSupply.Add(entry.Supply);kPrice.Add((int)Math.Min(int.MaxValue,entry.Buy));}
        }

        /// <summary>The pack median buy price of a commodity (from its histogram), 0 when nobody sells it or it has no mean.</summary>
        private long Median(int slot)
        {
            var histogram=histograms[slot];var total=histogram.Sum();
            if(total==0)return 0;
            long seen=0;
            for(var bucket=0;bucket<=HistogramTop;bucket++){seen+=histogram[bucket];if(seen*2>=total)return Math.Max(1,(long)Math.Round(reference.MeanPrice(commodityIds[slot])*bucket/100.0));}
            return reference.MeanPrice(commodityIds[slot]);
        }

        internal Arrays Finish()
        {
            if(commodityIds.Count>=ushort.MaxValue)throw new InvalidDataException("The mission context index holds too many commodities.");
            if(tMarket.Count>0&&sAddress.Count==0)throw new InvalidDataException("The mission context index has stations without systems.");
            uStackStart.Add(kBit.Count);
            // Deterministic ids: commodities and faction names sorted, then every reference remapped.
            var sortedCommodities=commodityIds.Order().ToArray();
            var commodityMap=new ushort[commodityIds.Count+1];
            var medians=new long[sortedCommodities.Length];
            for(var i=0;i<sortedCommodities.Length;i++){var slot=commodity[sortedCommodities[i]];commodityMap[slot+1]=(ushort)(i+1);medians[i]=Median(slot);}
            static ushort[] Remap(List<ushort> slots,ushort[] map){var result=new ushort[slots.Count];for(var i=0;i<result.Length;i++)result[i]=map[slots[i]];return result;}
            // Ratios against the pack median, not the reference mean (owner rule R8: "cheap" means cheap among the pack's own sellers; MEASURED: the
            // medians sit at 85-97% of the bundled mean for most traded minerals, but Water at 17% and Liquid Oxygen at 59%).
            byte Ratio(int price,uint id)=>MissionContextCodes.PriceRatio(price,medians[Array.BinarySearch(sortedCommodities,id)]);
            var surplusRatio=new byte[uSurplus.Count];
            for(var i=0;i<surplusRatio.Length;i++)if(uSurplus[i]>0)surplusRatio[i]=Ratio(uSurplusPrice[i],commodityIds[uSurplus[i]-1]);
            var stackRatio=new byte[kBit.Count];
            for(var i=0;i<stackRatio.Length;i++)stackRatio[i]=Ratio(kPrice[i],stackIds[kBit[i]]);
            var sortedNames=factionNames.Select(name=>(Name:name,Bytes:Encoding.UTF8.GetBytes(name))).ToArray();
            Array.Sort(sortedNames,(x,y)=>x.Bytes.AsSpan().SequenceCompareTo(y.Bytes));
            var nameMap=new int[factionNames.Count];
            var blob=new List<byte>();var starts=new int[sortedNames.Length+1];
            for(var i=0;i<sortedNames.Length;i++){nameMap[faction[sortedNames[i].Name]]=i;starts[i]=blob.Count;blob.AddRange(sortedNames[i].Bytes);}
            starts[^1]=blob.Count;
            return new Arrays
            {
                Commodities=sortedCommodities,Medians=medians,StackIds=stackIds,Names=[..blob],NameStarts=starts,
                SAddress=[..sAddress],SAllegiance=[..sAllegiance],SGovernment=[..sGovernment],SSecurity=[..sSecurity],SEconomy=[..sEconomy],SEconomy2=[..sEconomy2],SPopulation=[..sPopulation],
                SRings=[..sRings],SFactionCount=[..sFactionCount],SController=[..sController],SFlags=[..sFlags],SStationCount=[..sStationCount],SFactionStart=[..sFactionStart],SStationStart=[..sStationStart],
                FName=fName.Select(id=>nameMap[id]).ToArray(),FInfluence=[..fInfluence],FCodes=[..fCodes],FActive=[..fActive],
                TMarket=[..tMarket],TKind=[..tKind],TLs=[..tLs],TServices=[..tServices],TController=[..tController],TEconomy=[..tEconomy],TSummary=[..tSummary],
                UEconomy=[..uEconomy],UShare=[..uShare],UProduction=[..uProduction],UConsumption=[..uConsumption],USurplus=Remap(uSurplus,commodityMap),UShortage=Remap(uShortage,commodityMap),
                USurplusClass=[..uSurplusClass],USurplusRatio=surplusRatio,UShortageClass=[..uShortageClass],UStackStart=[..uStackStart],KBit=[..kBit],KSupply=[..kSupply],KRatio=stackRatio,
            };
        }
    }

    // ================================================================ arrays, file
    /// <summary>The static layer as plain arrays (build output, file content). <see cref="All"/> and <see cref="Assign"/> share one order.</summary>
    private sealed class Arrays
    {
        internal uint[] Commodities=[];internal long[] Medians=[];internal uint[] StackIds=[];internal byte[] Names=[];internal int[] NameStarts=[0];
        internal ulong[] SAddress=[];internal byte[] SAllegiance=[],SGovernment=[],SSecurity=[],SEconomy=[],SEconomy2=[],SPopulation=[],SRings=[],SFactionCount=[],SController=[];
        internal ushort[] SFlags=[],SStationCount=[];internal int[] SFactionStart=[],SStationStart=[];
        internal int[] FName=[];internal ushort[] FInfluence=[];internal byte[] FCodes=[];internal uint[] FActive=[];
        internal ulong[] TMarket=[];internal byte[] TKind=[];internal ushort[] TLs=[];internal byte[] TServices=[],TController=[],TEconomy=[];internal int[] TSummary=[];
        internal byte[] UEconomy=[],UShare=[],UProduction=[],UConsumption=[];internal ushort[] USurplus=[],UShortage=[];internal byte[] USurplusClass=[],USurplusRatio=[],UShortageClass=[];
        internal int[] UStackStart=[0];internal byte[] KBit=[],KSupply=[],KRatio=[];

        internal Array[] All=>[Commodities,Medians,StackIds,Names,NameStarts,SAddress,SAllegiance,SGovernment,SSecurity,SEconomy,SEconomy2,SPopulation,SRings,SFactionCount,SController,
            SFlags,SStationCount,SFactionStart,SStationStart,FName,FInfluence,FCodes,FActive,TMarket,TKind,TLs,TServices,TController,TEconomy,TSummary,
            UEconomy,UShare,UProduction,UConsumption,USurplus,UShortage,USurplusClass,USurplusRatio,UShortageClass,UStackStart,KBit,KSupply,KRatio];
        internal void Assign(Array[] x)
        {
            var i=0;
            T Next<T>()where T:class=>(T)(object)x[i++];
            Commodities=Next<uint[]>();Medians=Next<long[]>();StackIds=Next<uint[]>();Names=Next<byte[]>();NameStarts=Next<int[]>();SAddress=Next<ulong[]>();
            SAllegiance=Next<byte[]>();SGovernment=Next<byte[]>();SSecurity=Next<byte[]>();SEconomy=Next<byte[]>();SEconomy2=Next<byte[]>();SPopulation=Next<byte[]>();
            SRings=Next<byte[]>();SFactionCount=Next<byte[]>();SController=Next<byte[]>();SFlags=Next<ushort[]>();SStationCount=Next<ushort[]>();SFactionStart=Next<int[]>();
            SStationStart=Next<int[]>();FName=Next<int[]>();FInfluence=Next<ushort[]>();FCodes=Next<byte[]>();FActive=Next<uint[]>();TMarket=Next<ulong[]>();TKind=Next<byte[]>();
            TLs=Next<ushort[]>();TServices=Next<byte[]>();TController=Next<byte[]>();TEconomy=Next<byte[]>();TSummary=Next<int[]>();UEconomy=Next<byte[]>();UShare=Next<byte[]>();
            UProduction=Next<byte[]>();UConsumption=Next<byte[]>();USurplus=Next<ushort[]>();UShortage=Next<ushort[]>();USurplusClass=Next<byte[]>();USurplusRatio=Next<byte[]>();
            UShortageClass=Next<byte[]>();UStackStart=Next<int[]>();KBit=Next<byte[]>();KSupply=Next<byte[]>();KRatio=Next<byte[]>();
            if(i!=x.Length)throw new InvalidOperationException("The array order is inconsistent.");
        }
        internal long Bytes=>All.Sum(array=>(long)AsSpan(array).Length+24);
        /// <summary>The structural invariants a file must keep: after this, no query can index out of range (a damaged or foreign file is refused, never trusted).</summary>
        internal void Validate()
        {
            int s=SAddress.Length,f=FName.Length,t=TMarket.Length,u=UProduction.Length,k=KBit.Length;
            static bool Same(int n,params Array[] arrays)=>arrays.All(array=>array.Length==n);
            if(!Same(s,SAllegiance,SGovernment,SSecurity,SEconomy,SEconomy2,SPopulation,SRings,SFactionCount,SController,SFlags,SStationCount,SFactionStart,SStationStart)
                ||!Same(f,FInfluence,FCodes,FActive)||!Same(t,TKind,TLs,TServices,TController,TEconomy,TSummary)
                ||!Same(u,UConsumption)||!Same(u*EconomySlots,UEconomy,UShare)||!Same(u*SurplusSlots,USurplus,USurplusClass,USurplusRatio)||!Same(u*ShortageSlots,UShortage,UShortageClass)
                ||UStackStart.Length!=u+1||!Same(k,KSupply,KRatio)||Commodities.Length!=Medians.Length
                ||StackIds.Length!=MissionContextCodes.StackGoods.Length
                ||NameStarts.Length<1||NameStarts[0]!=0||NameStarts[^1]!=Names.Length)
                throw new InvalidDataException("The mission context index arrays do not match.");
            for(var i=1;i<s;i++)if(SAddress[i]<=SAddress[i-1])throw new InvalidDataException("The mission context index systems are not sorted.");
            for(var i=1;i<NameStarts.Length;i++)if(NameStarts[i]<NameStarts[i-1])throw new InvalidDataException("The mission context index names are malformed.");
            for(var i=1;i<Commodities.Length;i++)if(Commodities[i]<=Commodities[i-1])throw new InvalidDataException("The mission context index commodities are not sorted.");
            var names=NameStarts.Length-1;
            int expectFaction=0,expectStation=0;
            for(var i=0;i<s;i++)
            {
                // Ranges are contiguous and in order (the station-to-system search relies on it), and inside the row arrays.
                if(SFactionStart[i]!=expectFaction||SStationStart[i]!=expectStation||(long)SFactionStart[i]+SFactionCount[i]>f||(long)SStationStart[i]+SStationCount[i]>t||SController[i]!=NoController&&SController[i]>=SFactionCount[i]
                    ||SAllegiance[i]>=MissionContextCodes.Allegiances.Length||SGovernment[i]>=MissionContextCodes.Governments.Length||SSecurity[i]>(byte)MissionSecurity.High
                    ||SEconomy[i]>=MissionContextCodes.Economies.Length||SEconomy2[i]>=MissionContextCodes.Economies.Length||SPopulation[i]>(byte)MissionPopulation.Capital)
                    throw new InvalidDataException("The mission context index system rows are malformed.");
                expectFaction+=SFactionCount[i];expectStation+=SStationCount[i];
                for(var m=SStationStart[i];m<SStationStart[i]+SStationCount[i];m++)
                {
                    if(m>SStationStart[i]&&TMarket[m]<=TMarket[m-1])throw new InvalidDataException("The mission context index stations are not sorted.");
                    if(TController[m]!=NoController&&TController[m]>=SFactionCount[i])throw new InvalidDataException("The mission context index station controller is malformed.");
                }
            }
            if(expectFaction!=f||expectStation!=t)throw new InvalidDataException("The mission context index ranges do not cover the rows.");
            foreach(var name in FName)if((uint)name>=(uint)names)throw new InvalidDataException("The mission context index refers to an unknown faction.");
            foreach(var codes in FCodes)if((codes&15)>=MissionContextCodes.Governments.Length||codes>>4>=MissionContextCodes.Allegiances.Length)throw new InvalidDataException("The mission context index faction codes are malformed.");
            var summaries=0;
            for(var i=0;i<t;i++)
            {
                if((TKind[i]&15)>(int)MissionStationClass.OtherStarport||TEconomy[i]>=MissionContextCodes.Economies.Length)throw new InvalidDataException("The mission context index station rows are malformed.");
                if(TSummary[i]>=0&&TSummary[i]!=summaries++)throw new InvalidDataException("The mission context index summaries are malformed.");
            }
            if(summaries!=u)throw new InvalidDataException("The mission context index summaries do not cover the rows.");
            for(var i=0;i<u;i++)if(UStackStart[i]>UStackStart[i+1])throw new InvalidDataException("The mission context index stack entries are malformed.");
            if(UStackStart[0]!=0||UStackStart[u]!=k)throw new InvalidDataException("The mission context index stack entries do not cover the pool.");
            foreach(var bit in KBit)if(bit>=StackIds.Length)throw new InvalidDataException("The mission context index refers to an unknown stack good.");
            foreach(var code in UEconomy)if(code>=MissionContextCodes.Economies.Length)throw new InvalidDataException("The mission context index economies are malformed.");
            foreach(var slot in USurplus.Concat(UShortage))if(slot>Commodities.Length)throw new InvalidDataException("The mission context index refers to an unknown commodity.");
        }
    }

    /// <summary>Writes the static layer to <paramref name="path"/> (a temporary name, then a move: the file appears only when complete). The body ends
    /// with a SHA-256 of everything before it.</summary>
    internal void Write(string path)
    {
        var temporary=path+"."+Environment.ProcessId+".tmp";
        try
        {
            using(var file=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None,1<<20))
            using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                void Put(ReadOnlySpan<byte> bytes){file.Write(bytes);hash.AppendData(bytes);}
                Put(Magic);
                var key=Encoding.UTF8.GetBytes(Key);
                Span<byte> number=stackalloc byte[8];
                BinaryPrimitives.WriteInt32LittleEndian(number,key.Length);Put(number[..4]);Put(key);
                foreach(var array in a.All)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(number,array.Length);Put(number);
                    Put(AsSpan(array));
                }
                file.Write(hash.GetHashAndReset());
                file.Flush(true);
            }
            File.Move(temporary,path,true);
        }
        catch{try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}throw;}
    }
    private static Span<byte> AsSpan(Array array)=>array switch
    {
        byte[] x=>x,ushort[] x=>MemoryMarshal.AsBytes(x.AsSpan()),int[] x=>MemoryMarshal.AsBytes(x.AsSpan()),uint[] x=>MemoryMarshal.AsBytes(x.AsSpan()),
        long[] x=>MemoryMarshal.AsBytes(x.AsSpan()),ulong[] x=>MemoryMarshal.AsBytes(x.AsSpan()),
        _=>throw new InvalidOperationException("Unsupported array."),
    };

    /// <summary>
    /// Opens the file of <paramref name="key"/>; null when it is absent or cannot be read now (an I/O or permission error: left in place, a build
    /// replaces it), or when its content is bad in any way (any other exception, a truncated file included: renamed aside, so it is never read again
    /// and a new build replaces it).
    /// </summary>
    internal static MissionContextIndex? Open(string directory,string key,Func<NativeMissionNeighbourIndex?> grid,MissionContextLive? live=null)
    {
        var path=FilePath(directory,key);
        if(!File.Exists(path))return null;
        try{return Load(path,key,grid,live);}
        catch(Exception error)when(error is IOException and not EndOfStreamException or UnauthorizedAccessException){return null;}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            try{File.Move(path,path+".invalid",true);}catch(IOException){}catch(UnauthorizedAccessException){}
            return null;
        }
    }
    internal static MissionContextIndex Load(string path,string key,Func<NativeMissionNeighbourIndex?> grid,MissionContextLive? live=null)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1<<20);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Get(Span<byte> bytes){file.ReadExactly(bytes);hash.AppendData(bytes);}
        if(file.Length<Magic.Length+4+32)throw new InvalidDataException("The mission context index is truncated.");
        var head=new byte[Magic.Length];Get(head);
        if(!head.AsSpan().SequenceEqual(Magic))throw new InvalidDataException("The mission context index has another format.");
        Span<byte> number=stackalloc byte[8];
        Get(number[..4]);
        var keyLength=BinaryPrimitives.ReadInt32LittleEndian(number);
        if(keyLength is <0 or >256)throw new InvalidDataException("The mission context index key is malformed.");
        var keyBytes=new byte[keyLength];Get(keyBytes);
        if(Encoding.UTF8.GetString(keyBytes)!=key)throw new InvalidDataException("The mission context index belongs to another pack.");
        var template=new Arrays().All;var read=new Array[template.Length];
        for(var i=0;i<template.Length;i++)
        {
            Get(number);
            var length=BinaryPrimitives.ReadInt64LittleEndian(number);
            var left=file.Length-32-file.Position;
            // The wire data is primitive spans, with no interop marshalling. Keep every array
            // allocation statically reachable in NativeAOT and bound it before allocating.
            T[] Allocate<T>() where T:unmanaged
            {
                if(length<0||length>int.MaxValue||length>left/System.Runtime.CompilerServices.Unsafe.SizeOf<T>())
                    throw new InvalidDataException("The mission context index is truncated.");
                return new T[(int)length];
            }
            var type=template[i].GetType();
            Array array=type==typeof(byte[])?Allocate<byte>():
                type==typeof(ushort[])?Allocate<ushort>():
                type==typeof(int[])?Allocate<int>():
                type==typeof(uint[])?Allocate<uint>():
                type==typeof(long[])?Allocate<long>():
                type==typeof(ulong[])?Allocate<ulong>():
                throw new InvalidDataException("Unsupported mission context index array.");
            Get(AsSpan(array));
            read[i]=array;
        }
        if(file.Position!=file.Length-32)throw new InvalidDataException("The mission context index has trailing data.");
        var stored=new byte[32];file.ReadExactly(stored);
        if(!stored.AsSpan().SequenceEqual(hash.GetHashAndReset()))throw new InvalidDataException("The mission context index checksum does not match.");
        var loaded=new Arrays();
        loaded.Assign(read);
        loaded.Validate();
        return new MissionContextIndex(key,loaded,grid,live);
    }

    // ================================================================ rows
    internal int SystemRow(ulong address)=>Array.BinarySearch(a.SAddress,address&FactionIdentity.SystemMask) is var row and >=0?row:-1;
    internal int StationRow(ulong system,ulong market)
    {
        var row=SystemRow(system);
        if(row<0)return -1;
        var found=Array.BinarySearch(a.TMarket,a.SStationStart[row],a.SStationCount[row],market);
        return found>=0?found:-1;
    }
    /// <summary>The system row of a station row: the last system whose station range starts at or before it (empty systems share the next start).</summary>
    internal int StationSystem(int station)
    {
        int low=0,high=a.SStationStart.Length-1;
        while(low<high){var mid=(low+high+1)>>>1;if(a.SStationStart[mid]<=station)low=mid;else high=mid-1;}
        return low;
    }
    internal ulong SystemAddress(int row)=>a.SAddress[row];
    internal ulong StationMarket(int row)=>a.TMarket[row];
    internal MissionStationClass StationClass(int row)=>(MissionStationClass)(a.TKind[row]&15);
    internal int StationPad(int row)=>a.TKind[row]>>4&3;
    internal double StationLs(int row)=>MissionContextCodes.DecodeLs(a.TLs[row]);
    internal bool StationPlaced(int row)=>(a.TKind[row]&PlacedBit)!=0;
    /// <summary>The station's rows are generated by the market generator (the pack has none for it), not the pack's.</summary>
    internal bool StationGenerated(int row)=>(a.TKind[row]&GeneratedBit)!=0;
    internal MissionStationServices StationServices(int row)=>(MissionStationServices)a.TServices[row];
    /// <summary>The station's largest-share economy (a settlement's economy).</summary>
    internal byte StationEconomy(int row)=>a.TEconomy[row];
    private int Summary(int row)=>a.TSummary[row];
    internal int StationProduction(int row)=>Summary(row) is var u and >=0?a.UProduction[u]:0;
    internal int StationConsumption(int row)=>Summary(row) is var u and >=0?a.UConsumption[u]:0;
    internal IEnumerable<(string Economy,int Share)> StationEconomies(int row)
    {
        if(Summary(row) is not (var u and >=0)){if(a.TEconomy[row]>0)yield return (MissionContextCodes.Economies[a.TEconomy[row]],100);yield break;}
        for(var e=0;e<EconomySlots;e++)if(a.UEconomy[u*EconomySlots+e] is var code and >0)yield return (MissionContextCodes.Economies[code],a.UShare[u*EconomySlots+e]);
    }
    internal IEnumerable<(uint Commodity,byte Class,byte Ratio)> StationSurpluses(int row)
    {
        if(Summary(row) is not (var u and >=0))yield break;
        for(var s=0;s<SurplusSlots;s++)if(a.USurplus[u*SurplusSlots+s] is var slot and >0)yield return (a.Commodities[slot-1],a.USurplusClass[u*SurplusSlots+s],a.USurplusRatio[u*SurplusSlots+s]);
    }
    internal IEnumerable<(uint Commodity,byte Class)> StationShortages(int row)
    {
        if(Summary(row) is not (var u and >=0))yield break;
        for(var s=0;s<ShortageSlots;s++)if(a.UShortage[u*ShortageSlots+s] is var slot and >0)yield return (a.Commodities[slot-1],a.UShortageClass[u*ShortageSlots+s]);
    }
    /// <summary>The stack goods the station sells with stock (bit, commodity, supply class, buy price as a percentage of the pack median).</summary>
    internal IEnumerable<(int Bit,uint Commodity,byte Supply,byte Ratio)> StationStack(int row)
    {
        if(Summary(row) is not (var u and >=0))yield break;
        for(var k=a.UStackStart[u];k<a.UStackStart[u+1];k++)yield return (a.KBit[k],a.StackIds[a.KBit[k]],a.KSupply[k],a.KRatio[k]);
    }
    /// <summary>The station's controller faction name (static layer; null: none recorded).</summary>
    internal string? StationController(int row)=>a.TController[row]==NoController?null:FactionName(a.FName[a.SFactionStart[StationSystem(row)]+a.TController[row]]);
    internal MissionSecurity SystemSecurity(int row)=>(MissionSecurity)a.SSecurity[row];
    internal byte SystemGovernment(int row)=>a.SGovernment[row];
    internal byte SystemAllegiance(int row)=>a.SAllegiance[row];
    internal byte SystemEconomy(int row)=>a.SEconomy[row];
    internal byte SystemEconomy2(int row)=>a.SEconomy2[row];
    internal MissionPopulation SystemPopulation(int row)=>(MissionPopulation)a.SPopulation[row];
    internal int SystemRings(int row)=>a.SRings[row];
    internal MissionSystemFlags StaticFlags(int row)=>(MissionSystemFlags)a.SFlags[row];
    internal (int Start,int Count) SystemStations(int row)=>(a.SStationStart[row],a.SStationCount[row]);
    internal (int Start,int Count) SystemFactions(int row)=>(a.SFactionStart[row],a.SFactionCount[row]);
    internal int SystemController(int row)=>a.SController[row]==NoController?-1:a.SFactionStart[row]+a.SController[row];
    internal int FactionNameId(int entry)=>a.FName[entry];
    internal double FactionInfluence(int entry)=>(a.FInfluence[entry]&~HomeBit)/10_000.0;
    internal byte FactionGovernment(int entry)=>(byte)(a.FCodes[entry]&15);
    internal byte FactionAllegiance(int entry)=>(byte)(a.FCodes[entry]>>4);
    internal uint FactionActive(int entry)=>a.FActive[entry];
    /// <summary>The faction's home system is this system (the faction index; false without one).</summary>
    internal bool FactionHome(int entry)=>(a.FInfluence[entry]&HomeBit)!=0;

    /// <summary>The conflict states the terminal's crisis list reads across every faction of a system (TERMINAL-API.md section 12), in list order.</summary>
    private static readonly (string Code,uint Bit)[] ConflictBits=[("war",MissionContextCodes.StateBit("War")),("civilwar",MissionContextCodes.StateBit("Civil War")),("election",MissionContextCodes.StateBit("Election"))];
    private static readonly uint ConflictMask=ConflictBits.Aggregate(0u,(mask,item)=>mask|item.Bit);
    /// <summary>
    /// The active wars, civil wars and elections of a system with the factions in each (table order), as the live layer serves them (BGS, live states,
    /// conflict overrides: the view the documents and the conflict zones read); null when the system is not indexed. The live view is built only when the
    /// static table already has a conflict state or <paramref name="overlaid"/> says a live writer covers the system (a simulated system, an override), so a
    /// scan of thousands of calm systems neither builds views nor rolls the live cache over.
    /// </summary>
    internal IReadOnlyList<(string Code,IReadOnlyList<string> Factions)>? Conflicts(ulong system,long now,Func<ulong,bool>? overlaid=null)
    {
        var row=SystemRow(system);
        if(row<0)return null;
        var (start,count)=SystemFactions(row);
        var any=false;
        for(var f=start;f<start+count&&!any;f++)any=(a.FActive[f]&ConflictMask)!=0;
        if(!any&&overlaid?.Invoke(system)!=true)return [];
        var live=Live.System(row,now);
        List<(string,IReadOnlyList<string>)>? found=null;
        foreach(var (code,bit) in ConflictBits)
        {
            List<string>? parties=null;
            for(var f=0;f<live.Count;f++)if((live.Active(f)&bit)!=0)(parties??=[]).Add(live.Name(f));
            if(parties is not null)(found??=[]).Add((code,parties));
        }
        return found??(IReadOnlyList<(string,IReadOnlyList<string>)>)[];
    }
    internal string FactionName(int nameId)=>Encoding.UTF8.GetString(a.Names,a.NameStarts[nameId],a.NameStarts[nameId+1]-a.NameStarts[nameId]);
    /// <summary>The name id of a faction (binary search over the UTF-8 table), -1 when no indexed system lists it.</summary>
    internal int FactionId(string name)
    {
        var key=Encoding.UTF8.GetBytes(name);
        int low=0,high=a.NameStarts.Length-2;
        while(low<=high)
        {
            var mid=(low+high)>>>1;
            var compare=a.Names.AsSpan(a.NameStarts[mid],a.NameStarts[mid+1]-a.NameStarts[mid]).SequenceCompareTo(key);
            if(compare==0)return mid;
            if(compare<0)low=mid+1;else high=mid-1;
        }
        return -1;
    }
    /// <summary>The pack median buy price of a commodity among the stations that sell it (0: nobody sells it).</summary>
    internal long Median(uint commodity)=>Array.BinarySearch(a.Commodities,commodity) is var i and >=0?a.Medians[i]:0;
    /// <summary>The station class histogram (diagnostics and the census).</summary>
    internal IReadOnlyDictionary<MissionStationClass,int> Classes()
    {
        var counts=new Dictionary<MissionStationClass,int>();
        foreach(var kind in a.TKind){var value=(MissionStationClass)(kind&15);counts[value]=counts.GetValueOrDefault(value)+1;}
        return counts;
    }

    // ================================================================ spatial
    /// <summary>The bands around a system (spec 6.4), from the neighbour grid in one scan; cached for the last <see cref="NeighbourhoodCache"/> origins.
    /// Without the grid (still building) only the origin itself, never cached.</summary>
    public MissionNeighbourhood Around(ulong system)
    {
        system&=FactionIdentity.SystemMask;
        lock(cacheGate)
        {
            if(hoods.TryGetValue(system,out var node)){hoodOrder.Remove(node);hoodOrder.AddFirst(node);return node.Value;}
        }
        var built=BuildNeighbourhood(system);
        if(!built.Complete)return built;
        lock(cacheGate)
        {
            if(hoods.TryGetValue(system,out var node))return node.Value;
            hoods[system]=hoodOrder.AddFirst(built);
            while(hoodOrder.Count>NeighbourhoodCache){hoods.Remove(hoodOrder.Last!.Value.Origin);hoodOrder.RemoveLast();}
            return built;
        }
    }
    private MissionNeighbourhood BuildNeighbourhood(ulong system)
    {
        var origin=SystemRow(system);
        var rows=new List<int>();var distances=new List<float>();var bands=new List<byte>();
        if(origin>=0){rows.Add(origin);distances.Add(0);bands.Add(0);}
        var unindexed=0;
        var neighbours=grid();
        if(neighbours is not null&&neighbours.Coordinates(system) is {} point)
            foreach(var near in neighbours.Near(point,system,MissionContextCodes.FarLy,int.MaxValue))
            {
                var row=SystemRow(near.System);
                if(row<0){unindexed++;continue;}
                rows.Add(row);distances.Add((float)near.DistanceLy);bands.Add((byte)(near.DistanceLy<=MissionContextCodes.NearLy?1:2));
            }
        // Complete: the grid answered (an origin it does not hold, e.g. an unpopulated system, has only itself, for good).
        return new(system,[..rows],[..distances],[..bands],unindexed,neighbours is not null);
    }
    private static bool InBand(MissionBands bands,byte band)=>((int)bands&(1<<band))!=0;

    // ================================================================ inverted queries
    /// <summary>
    /// Cached per (origin, query, epoch, live version). Not cached: answers from an incomplete neighbourhood (grid still building) and queries the
    /// caller marks as volatile (a settlement query with its ledger's taken set). The delegate-backed live inputs (own colony, mission stations,
    /// war list, director events) are read at query time; a cached answer may lag their change by up to the epoch (one hour) unless a writer calls
    /// <see cref="Invalidate"/>.
    /// </summary>
    private IReadOnlyList<MissionCandidate> Cached(ulong system,object query,long now,bool cacheable,Func<MissionNeighbourhood,IReadOnlyList<MissionCandidate>> compute)
    {
        var key=(system&FactionIdentity.SystemMask,query,MissionContextLive.Epoch(now),Live.Version);
        if(cacheable)lock(cacheGate){if(results.TryGetValue(key,out var known))return known;}
        var hood=Around(system);
        var value=compute(hood);
        if(!cacheable||!hood.Complete)return value;
        lock(cacheGate)
        {
            if(results.TryAdd(key,value))
            {
                resultOrder.Enqueue(key);
                while(resultOrder.Count>ResultCache)results.Remove(resultOrder.Dequeue());
            }
        }
        return value;
    }
    private int[]? Ids(IReadOnlyCollection<string>? names)=>names?.Select(FactionId).Where(id=>id>=0).Order().ToArray();
    private static bool Has(int[] sorted,int id)=>Array.BinarySearch(sorted,id)>=0;
    /// <summary>Total order (spec 6.5): score descending, then distance, then the row's market id or address.</summary>
    private void Order(List<MissionCandidate> found,bool stations)
    {
        found.Sort((x,y)=>
        {
            if(x.Score!=y.Score)return y.Score.CompareTo(x.Score);
            if(x.DistanceLy!=y.DistanceLy)return x.DistanceLy.CompareTo(y.DistanceLy);
            return stations?a.TMarket[x.Row].CompareTo(a.TMarket[y.Row]):a.SAddress[x.Row].CompareTo(a.SAddress[y.Row]);
        });
    }
    private static IReadOnlyList<MissionCandidate> Limit(List<MissionCandidate> found,int limit)=>found.Count>limit?found.GetRange(0,Math.Max(0,limit)).ToArray():found.ToArray();

    public IReadOnlyList<MissionCandidate> Stations(ulong system,MissionStationQuery query,long now)=>Cached(system,query,now,true,hood=>
    {
        var include=Ids(query.ControllerIn);var exclude=Ids(query.ControllerNotIn);
        var surplusSlot=query.Surplus is {} wanted?Array.BinarySearch(a.Commodities,wanted)+1:0;
        var stackBit=query.Surplus is {} good?Array.IndexOf(a.StackIds,good):-1;
        var shortageSlot=query.Shortage is {} need?Array.BinarySearch(a.Commodities,need)+1:0;
        if(query.Surplus is not null&&surplusSlot<=0&&stackBit<0||query.Shortage is not null&&shortageSlot<=0)return [];
        if(query.ControllerIn is not null&&include!.Length==0)return [];
        var found=new List<MissionCandidate>();
        var rows=hood.Rows;var distances=hood.Distances;var bands=hood.Bands;
        for(var i=0;i<rows.Length;i++)
        {
            if(!InBand(query.Bands,bands[i])||distances[i]>query.MaximumLy)continue;
            var s=rows[i];
            var live=query.ControllerStates!=0?Live.System(s,now):null;
            var colonySystem=query.ExcludeOwnColony&&Live.OwnColonySystem?.Invoke(a.SAddress[s])==true;
            for(var t=a.SStationStart[s];t<a.SStationStart[s]+a.SStationCount[s];t++)
            {
                var stationClass=StationClass(t);
                if(query.Classes is {} classes?!classes.Contains(stationClass):MissionContextCodes.Ground(stationClass))continue;
                if(StationPad(t)<query.MinimumPad||!query.SurfaceAllowed&&MissionContextCodes.Surface(stationClass)||StationLs(t)<query.MinimumLs)continue;
                if(((MissionStationServices)a.TServices[t]&query.Services)!=query.Services||a.TMarket[t]==query.ExcludeMarket)continue;
                var u=a.TSummary[t];
                if((query.Shortage is not null||query.Surplus is not null)&&u<0)continue;
                float score=0;
                if(query.Shortage is not null)
                {
                    var at=Slot(a.UShortage,u*ShortageSlots,ShortageSlots,shortageSlot);
                    if(at<0)continue;
                    score=a.UShortageClass[u*ShortageSlots+at];
                }
                if(query.Surplus is not null)
                {
                    int ratio=-1,supply=0;
                    if(stackBit>=0)
                    {
                        for(var k=a.UStackStart[u];k<a.UStackStart[u+1];k++)if(a.KBit[k]==stackBit){ratio=a.KRatio[k];supply=a.KSupply[k];break;}
                    }
                    else if(Slot(a.USurplus,u*SurplusSlots,SurplusSlots,surplusSlot) is var at and >=0){ratio=a.USurplusRatio[u*SurplusSlots+at];supply=a.USurplusClass[u*SurplusSlots+at];}
                    // A cheap-source query for a stack good asks the same stock as Stack() (≥ 64 t), whatever the query's own minimum.
                    var minimum=Math.Max(Math.Max((byte)1,query.MinimumSupplyClass),stackBit>=0&&query.MaximumPriceRatio>0?MissionContextCodes.StackMinimumSupplyClass:(byte)1);
                    if(ratio<0||supply<minimum||query.MaximumPriceRatio>0&&(ratio==0||ratio>query.MaximumPriceRatio*100))continue;
                    // Cheapest first (a missing price sorts last).
                    score=ratio==0?0:(256-ratio)/256f;
                }
                var controllerEntry=a.TController[t]==NoController?-1:a.SFactionStart[s]+a.TController[t];
                var controllerName=controllerEntry<0?-1:a.FName[controllerEntry];
                if(include is not null&&(controllerName<0||!Has(include,controllerName)))continue;
                if(exclude is not null&&controllerName>=0&&Has(exclude,controllerName))continue;
                if(query.ControllerStates!=0&&(controllerName<0||live!.Find(controllerName) is var f&&(f<0||(live.Active(f)&query.ControllerStates)==0)))continue;
                if(query.MissionStationsOnly&&!Live.MissionStation(a.TMarket[t]))continue;
                if(query.ExcludeOwnColony&&(colonySystem||Live.OwnColonyMarket(a.SAddress[s],a.TMarket[t],controllerName<0?"":FactionName(controllerName))))continue;
                found.Add(new(t,distances[i],StationLs(t),bands[i],score));
            }
        }
        Order(found,true);
        return Limit(found,query.Limit);
    });
    private static int Slot(ushort[] slots,int start,int count,int wanted)
    {
        for(var i=0;i<count;i++)if(slots[start+i]==wanted)return i;
        return -1;
    }

    public IReadOnlyList<MissionCandidate> Systems(ulong system,MissionSystemQuery query,long now)=>Cached(system,query,now,true,hood=>
    {
        var present=Ids(query.FactionPresent);var party=Ids(query.WarParty);
        var war=MissionContextCodes.StateMask("War","Civil War");
        var found=new List<MissionCandidate>();
        var rows=hood.Rows;var distances=hood.Distances;var bands=hood.Bands;
        for(var i=0;i<rows.Length;i++)
        {
            if(!InBand(query.Bands,bands[i])||distances[i]>query.MaximumLy)continue;
            var s=rows[i];
            if(query.Security is {} security&&!security.Contains((MissionSecurity)a.SSecurity[s]))continue;
            // The live faction table is read only when the query asks about factions or states (a view per system is the expensive part).
            var flags=(MissionSystemFlags)a.SFlags[s]|Live.CheapFlags(a.SAddress[s]);
            if(query.RequireRings&&(flags&MissionSystemFlags.Rings)==0||query.RequireMegaship&&(flags&MissionSystemFlags.Megaship)==0
                ||query.RequireTouristBeacon&&(flags&MissionSystemFlags.TouristBeacon)==0||query.RequireAnarchyFaction&&(flags&MissionSystemFlags.AnarchyFaction)==0
                ||query.ExcludeOwnColony&&(flags&MissionSystemFlags.OwnColony)!=0)continue;
            float score=query.RequireRings?a.SRings[s]:0;
            if(query.States!=0||present is not null||party is not null)
            {
                var live=Live.System(s,now);
                if(query.States!=0)
                {
                    var hit=0f;
                    for(var f=0;f<live.Count;f++)if((live.Active(f)&query.States)!=0)hit=Math.Max(hit,f==live.Controller?2:1);
                    if(hit==0)continue;
                    score+=hit;
                }
                if(present is not null)
                {
                    var ok=false;
                    for(var f=0;f<live.Count&&!ok;f++)ok=live.NameId(f) is var id and >=0&&Has(present,id)&&live.Influence(f)>=query.MinimumInfluence;
                    if(!ok)continue;
                }
                if(party is not null)
                {
                    bool ours=false,theirs=false;
                    for(var f=0;f<live.Count;f++)
                    {
                        if((live.Active(f)&war)==0)continue;
                        if(live.NameId(f) is var id and >=0&&Has(party,id))ours=true;else theirs=true;
                    }
                    if(!ours||!theirs)continue;
                }
            }
            found.Add(new(s,distances[i],0,bands[i],score));
        }
        Order(found,false);
        return Limit(found,query.Limit);
    });

    public IReadOnlyList<MissionCandidate> Settlements(ulong system,MissionSettlementQuery query,long now)=>Cached(system,query,now,query.Taken is null,hood=>
    {
        var include=Ids(query.OwnerIn);var exclude=Ids(query.OwnerNotIn);
        if(query.OwnerIn is not null&&include!.Length==0)return [];
        var found=new List<MissionCandidate>();
        var rows=hood.Rows;var distances=hood.Distances;var bands=hood.Bands;
        for(var i=0;i<rows.Length;i++)
        {
            if(!InBand(query.Bands,bands[i])||distances[i]>query.MaximumLy)continue;
            var s=rows[i];
            if(query.ExcludeOwnColony&&Live.OwnColonySystem?.Invoke(a.SAddress[s])==true)continue;
            for(var t=a.SStationStart[s];t<a.SStationStart[s]+a.SStationCount[s];t++)
            {
                if(StationClass(t)!=MissionStationClass.Settlement)continue;
                if(query.PlacedOnly&&!StationPlaced(t)||query.Taken?.Contains(a.TMarket[t])==true)continue;
                if(query.Economies is {} economies&&!economies.Contains(a.TEconomy[t]))continue;
                var entry=a.TController[t]==NoController?-1:a.SFactionStart[s]+a.TController[t];
                var owner=entry<0?-1:a.FName[entry];
                if(include is not null&&(owner<0||!Has(include,owner))||exclude is not null&&owner>=0&&Has(exclude,owner))continue;
                var government=entry<0?(byte)0:FactionGovernment(entry);
                if(query.OwnerGovernments is {} allowed&&!allowed.Contains(government)||query.OwnerGovernmentsNot is {} refused&&refused.Contains(government))continue;
                if(query.ExcludeOwnColony&&Live.OwnColonyMarket(a.SAddress[s],a.TMarket[t],owner<0?"":FactionName(owner)))continue;
                found.Add(new(t,distances[i],StationLs(t),bands[i],0));
            }
        }
        Order(found,true);
        return Limit(found,query.Limit);
    });

    /// <summary>The static flags plus the live site set and the live state flags (wars, election, Thargoid war, own colony, director events).</summary>
    internal MissionSystemFlags Flags(int row,long now)=>(MissionSystemFlags)a.SFlags[row]|Live.Flags(row,a.SAddress[row],now);

    /// <summary>
    /// Lanes from the origin (spec 6.3): hubs of the passenger route table within its route reach (nearest first); trade pairs of a surplus of a
    /// space station here and a shortage of a space station within 30 ly (top 16, nearest first); sights come with the sights catalogue (slice 4).
    /// </summary>
    public IReadOnlyList<MissionLane> Lanes(ulong system,MissionLaneKind kind)
    {
        system&=FactionIdentity.SystemMask;
        switch(kind)
        {
            case MissionLaneKind.Hubs:
            {
                if(grid()?.Coordinates(system) is not {} point)return [];
                var table=Live.Routes??NativePassengerRouteTable.Bundled;
                return table.Hubs.Select(hub=>(Hub:hub,Ly:Math.Sqrt(Math.Pow(hub.Coords.X-point.X,2)+Math.Pow(hub.Coords.Y-point.Y,2)+Math.Pow(hub.Coords.Z-point.Z,2))))
                    .Where(item=>item.Ly<=table.MaximumRouteLy&&item.Hub.Address!=system).OrderBy(item=>item.Ly).ThenBy(item=>item.Hub.Address)
                    .Select(item=>new MissionLane(MissionLaneKind.Hubs,system,0,item.Hub.Address,0,0,item.Ly,item.Hub.Key)).ToArray();
            }
            case MissionLaneKind.Trade:
            {
                var origin=SystemRow(system);
                if(origin<0)return [];
                var hood=Around(system);
                var lanes=new List<MissionLane>();
                for(var t=a.SStationStart[origin];t<a.SStationStart[origin]+a.SStationCount[origin];t++)
                {
                    var u=a.TSummary[t];
                    if(u<0)continue;
                    for(var s=0;s<SurplusSlots;s++)
                    {
                        var slot=a.USurplus[u*SurplusSlots+s];
                        if(slot==0)continue;
                        for(var i=1;i<hood.Count;i++)
                        {
                            if(hood.Bands[i]!=1)continue;
                            var row=hood.Rows[i];
                            for(var v=a.SStationStart[row];v<a.SStationStart[row]+a.SStationCount[row];v++)
                                if(a.TSummary[v] is var w and >=0&&Slot(a.UShortage,w*ShortageSlots,ShortageSlots,slot)>=0)
                                    lanes.Add(new(MissionLaneKind.Trade,system,a.TMarket[t],a.SAddress[row],a.TMarket[v],a.Commodities[slot-1],hood.Distances[i],""));
                        }
                    }
                }
                return lanes.OrderBy(lane=>lane.DistanceLy).ThenBy(lane=>lane.Commodity).ThenBy(lane=>lane.FromMarket).ThenBy(lane=>lane.ToMarket).Take(16).ToArray();
            }
            default:return [];
        }
    }

    /// <summary>
    /// The stack-worthy goods of a station (owner rule R8, spec 8.4 K1): each stack good with a source in bands 0-1 holding at least 64 t
    /// (<see cref="MissionContextCodes.StackMinimumSupplyClass"/>) at most at <see cref="MissionContextCodes.CheapRatio"/> of the pack median, its cheapest source (then the nearest, then the market id).
    /// </summary>
    public IReadOnlyList<MissionStackGood> Stack(ulong system,ulong market,long now)
    {
        var hood=Around(system);
        var best=new (int Row,int Band,float Ly,byte Ratio,byte Supply)?[a.StackIds.Length];
        for(var i=0;i<hood.Count;i++)
        {
            if(hood.Bands[i]>1)continue;
            var s=hood.Rows[i];
            for(var t=a.SStationStart[s];t<a.SStationStart[s]+a.SStationCount[s];t++)
            {
                if(a.TSummary[t] is not (var u and >=0))continue;
                for(var k=a.UStackStart[u];k<a.UStackStart[u+1];k++)
                {
                    var bit=a.KBit[k];var ratio=a.KRatio[k];var supply=a.KSupply[k];
                    if(supply<MissionContextCodes.StackMinimumSupplyClass||ratio==0||ratio>MissionContextCodes.CheapRatio*100)continue;
                    var known=best[bit];
                    if(known is null||ratio<known.Value.Ratio||ratio==known.Value.Ratio&&(hood.Distances[i]<known.Value.Ly||hood.Distances[i]==known.Value.Ly&&a.TMarket[t]<a.TMarket[known.Value.Row]))
                        best[bit]=(t,hood.Bands[i],hood.Distances[i],ratio,supply);
                }
            }
        }
        var result=new List<MissionStackGood>();
        for(var bit=0;bit<best.Length;bit++)
            if(best[bit] is {} source)result.Add(new(a.StackIds[bit],MissionContextCodes.StackGoods[bit],source.Row,source.Band,source.Ly,source.Ratio/100.0,source.Supply,StationGenerated(source.Row)));
        return result;
    }

    // ================================================================ forward
    /// <summary>
    /// The board context vector (spec 7) of a docked market: station, economy role, market summary, system, sites, factions with live states,
    /// distances (systems, space stations and placed settlements per band; far-star stations in bands 0-1; reachable hubs) and the stack goods.
    /// Null when the index does not hold the market.
    /// </summary>
    public MissionBoardContext? Context(ulong system,ulong market,long now)
    {
        var station=StationRow(system,market);
        if(station<0)return null;
        var row=SystemRow(system);
        var hood=Around(system);
        var live=Live.System(row,now);
        var factions=new List<MissionFactionView>();
        for(var f=0;f<live.Count;f++)
            factions.Add(new(live.Name(f),live.Influence(f),MissionContextCodes.Name(MissionContextCodes.Governments,live.Government(f)),
                MissionContextCodes.Name(MissionContextCodes.Allegiances,live.Allegiance(f)),[..MissionContextCodes.StateList(live.Active(f))],[..MissionContextCodes.StateList(live.Pending(f))],f==live.Controller));
        int[] systems=new int[3],spaceStations=new int[3],settlements=new int[3];var farStars=0;
        for(var i=0;i<hood.Count;i++)
        {
            var band=hood.Bands[i];systems[band]++;
            var s=hood.Rows[i];
            for(var t=a.SStationStart[s];t<a.SStationStart[s]+a.SStationCount[s];t++)
            {
                if(a.TMarket[t]==market)continue;
                var stationClass=StationClass(t);
                if(stationClass==MissionStationClass.Settlement){if(StationPlaced(t))settlements[band]++;continue;}
                if(MissionContextCodes.Ground(stationClass))continue;
                spaceStations[band]++;
                if(band<=1&&StationLs(t)>=FarStarLs&&StationPad(t)>=2)farStars++;
            }
        }
        var production=StationProduction(station);var consumption=StationConsumption(station);
        var services=StationServices(station);
        return new MissionBoardContext
        {
            System=system&FactionIdentity.SystemMask,Market=market,SystemRow=row,StationRow=station,Class=StationClass(station),Pad=StationPad(station),Ls=StationLs(station),
            Services=services,Economies=[..StationEconomies(station)],Production=production,Consumption=consumption,
            Role=a.TSummary[station]<0?MissionStationRole.Unknown:Role(a.TEconomy[station],production,consumption),
            Surpluses=[..StationSurpluses(station)],Shortages=[..StationShortages(station)],
            Security=(MissionSecurity)a.SSecurity[row],Government=MissionContextCodes.Name(MissionContextCodes.Governments,a.SGovernment[row]),
            Allegiance=MissionContextCodes.Name(MissionContextCodes.Allegiances,a.SAllegiance[row]),Population=(MissionPopulation)a.SPopulation[row],
            PrimaryEconomy=MissionContextCodes.Name(MissionContextCodes.Economies,a.SEconomy[row]),Flags=Flags(row,now),Rings=a.SRings[row],
            Factions=factions,SystemsByBand=systems,StationsByBand=spaceStations,SettlementsByBand=settlements,FarStarStations=farStars,
            Hubs=Lanes(system,MissionLaneKind.Hubs).Count,Stack=Stack(system,market,now),Epoch=MissionContextLive.Epoch(now),
        };
    }
    /// <summary>POLICY (spec 11.2): the far-star slot's distance.</summary>
    internal const double FarStarLs=20_000;
    /// <summary>
    /// PROVISIONAL role thresholds on the production score (0..255, the share of the station's row value it sells), set from the census of the
    /// 2026-10-29 pack (260,885 space stations with rows: p33 = 12, p67 = 50) so that about a third of stations are Producers and a third
    /// Consumers (spec 7: P1, P0 and C1 are confirmed in slice 3). Producer: ≥ <see cref="ProducerAt"/>; Consumer: ≤ <see cref="ConsumerAtMost"/>.
    /// </summary>
    internal const int ProducerAt=50,ConsumerAtMost=12;
    internal static MissionStationRole Role(byte economy,int production,int consumption)
    {
        var code=MissionContextCodes.Name(MissionContextCodes.Economies,economy);
        if(code=="military")return MissionStationRole.Military;
        if(code=="colony")return MissionStationRole.Colony;
        if(production==0&&consumption==0)return MissionStationRole.Unknown;
        if(production>=ProducerAt)return MissionStationRole.Producer;
        if(code is "service" or "tourism")return MissionStationRole.Service;
        return production<=ConsumerAtMost?MissionStationRole.Consumer:MissionStationRole.Mixed;
    }

    /// <summary>Drops the cached live view of one system and the cached query results (writers: the BGS tick, war list, colony and director stores).</summary>
    public void Invalidate(ulong system)
    {
        Live.Invalidate(system);
        lock(cacheGate){results.Clear();resultOrder.Clear();}
    }
}

/// <summary>One faction of the board context (spec 7), with its live states.</summary>
internal sealed record MissionFactionView(string Name,double Influence,string Government,string Allegiance,IReadOnlyList<string> States,IReadOnlyList<string> Pending,bool Controller);

/// <summary>The board context vector (docs/MISSION-LOGIC-SPEC.md section 7) as slice 0 supplies it.</summary>
internal sealed record MissionBoardContext
{
    internal ulong System{get;init;}
    internal ulong Market{get;init;}
    internal int SystemRow{get;init;}
    internal int StationRow{get;init;}
    internal MissionStationClass Class{get;init;}
    internal int Pad{get;init;}
    internal double Ls{get;init;}
    internal MissionStationServices Services{get;init;}
    internal IReadOnlyList<(string Economy,int Share)> Economies{get;init;}=[];
    /// <summary>0..255: the share of the station's row value it sells (production) and only buys (consumption).</summary>
    internal int Production{get;init;}
    internal int Consumption{get;init;}
    internal MissionStationRole Role{get;init;}
    internal IReadOnlyList<(uint Commodity,byte Class,byte Ratio)> Surpluses{get;init;}=[];
    internal IReadOnlyList<(uint Commodity,byte Class)> Shortages{get;init;}=[];
    internal MissionSecurity Security{get;init;}
    internal string Government{get;init;}="";
    internal string Allegiance{get;init;}="";
    internal MissionPopulation Population{get;init;}
    internal string PrimaryEconomy{get;init;}="";
    internal MissionSystemFlags Flags{get;init;}
    internal int Rings{get;init;}
    internal IReadOnlyList<MissionFactionView> Factions{get;init;}=[];
    /// <summary>Per band 0/1/2: systems, space stations (the docked one excluded) and placed settlements.</summary>
    internal IReadOnlyList<int> SystemsByBand{get;init;}=[];
    internal IReadOnlyList<int> StationsByBand{get;init;}=[];
    internal IReadOnlyList<int> SettlementsByBand{get;init;}=[];
    /// <summary>Stations ≥ 20,000 ls with a medium or large pad in bands 0-1 (the far-star slot, spec 11.2).</summary>
    internal int FarStarStations{get;init;}
    internal int Hubs{get;init;}
    internal IReadOnlyList<MissionStackGood> Stack{get;init;}=[];
    internal long Epoch{get;init;}
}
