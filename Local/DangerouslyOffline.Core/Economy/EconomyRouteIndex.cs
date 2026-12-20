using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The market index of the terminal's route finder (docs/ECONOMY-ROUTES.md): every system of the economy pack with its stations and all their commodity rows, packed into one file in the state
/// directory (never into the managed heap), so that a station's market or a route search over 5,000 systems reads a few MB of already decided bytes and never touches a shard.
/// <list type="bullet">
/// <item>Built once per pack by <see cref="Build"/> on a background thread of the lowest priority; each shard is streamed through <see cref="EconomyPack.ScanSystems"/>, one system at a time, so the
/// build needs a few MB of buffers and leaves the shard LRU alone.</item>
/// <item>What the process holds: the sorted address directory (<see cref="MemoryBytes"/>, about 17 bytes per system) and a table of short strings. Row bytes live in the OS page cache.</item>
/// <item>Immutable: pack rows only. A commander's stock changes (the market deltas), the states of the moment and the event director are all applied at read time through
/// <see cref="NativeMarketServices"/>, the code path of market/list, so nothing here ever goes stale against a trade or a tick; only a new pack (a new <see cref="PackKey"/>) replaces the file.</item>
/// </list>
/// </summary>
public sealed class EconomyRouteIndex:IDisposable
{
    public const string FileFormat="edo-route-index/2";
    private static readonly byte[] Magic=Encoding.ASCII.GetBytes("EDO-RTIDX-1\n");
    /// <summary>POLICY: a build beyond these is abandoned instead of filling the disk (the 2026-10-29 pack measures about 0.23 GB, 8.8 M rows; see docs/ECONOMY-ROUTES.md).</summary>
    public const long MaximumFileBytes=2L<<30,MaximumRows=64_000_000;
    /// <summary>POLICY: one system's bytes; larger than any system the pack holds (a record is a few MB at most), so a bad file cannot ask for a huge buffer.</summary>
    public const int MaximumRecordBytes=32<<20;
    private readonly SafeFileHandle handle;
    private readonly ulong[] addresses;
    private readonly long[] offsets;
    private readonly uint[] lengths;
    private readonly byte[] pads;
    private readonly string[] strings;
    private readonly uint[] commodities;
    private readonly long dataEnd;
    public string Path{get;}
    public string PackKey{get;}
    /// <summary>Systems held in the file.</summary>
    public int Count=>addresses.Length;
    public long FileBytes=>dataEnd;
    /// <summary>Approximate heap bytes of the directory and string table (diagnostics).</summary>
    public long MemoryBytes=>addresses.LongLength*8+offsets.LongLength*8+lengths.LongLength*4+pads.LongLength+strings.Sum(text=>(long)(32+text.Length*2))+commodities.LongLength*4;
    /// <summary>The address of the <paramref name="row"/>-th system, in ascending address order (0 ≤ row &lt; <see cref="Count"/>; no read). Lets a
    /// derived index stream every system in order.</summary>
    public ulong AddressAt(int row)=>addresses[row];
    /// <summary>Whether the index knows this system (no read).</summary>
    public bool Contains(ulong address)=>Array.BinarySearch(addresses,address)>=0;
    /// <summary>The largest landing pad of the system's indexed stations (3 L, 2 M, 1 S, 0 none or unknown), read from the directory; null for a system the index does not hold.</summary>
    public int? LargestPad(ulong address)=>Array.BinarySearch(addresses,address) is var row and >=0?pads[row]:null;
    /// <summary>The bytes the index would read for one system (0: not held). Lets a read budget stop before the bytes are fetched.</summary>
    public int RecordLength(ulong address)
    {
        var row=Array.BinarySearch(addresses,address);
        if(row<0)return 0;
        return (int)Math.Min(lengths[row],(uint)MaximumRecordBytes+1);
    }

    private EconomyRouteIndex(string path,string packKey,SafeFileHandle handle,ulong[] addresses,long[] offsets,uint[] lengths,byte[] pads,string[] strings,uint[] commodities,long dataEnd)
    {
        Path=path;PackKey=packKey;this.handle=handle;this.addresses=addresses;this.offsets=offsets;this.lengths=lengths;this.pads=pads;this.strings=strings;this.commodities=commodities;this.dataEnd=dataEnd;
    }
    public void Dispose()=>handle.Dispose();

    // ---------------------------------------------------------------- identity and file name
    /// <summary>The index belongs to the exact pack manifest (and to the black-market switch, which changes the services the parser reports).</summary>
    public static string PackKeyOf(EconomyPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(File.ReadAllBytes(System.IO.Path.Combine(pack.Root,"manifest.json")));
        hash.AppendData(pack.BlackMarketEverywhere?"bm1"u8:"bm0"u8);
        // The surface cut (EDO_SURFACE_KEEP) changes the markets the scan reports: its keep-list and key table are part of the key (off: unchanged).
        if(SurfaceCut.Current is {} cut)hash.AppendData(Encoding.ASCII.GetBytes("cut:"+cut.Identity));
        // Generated rows are baked in: a new generator table or commodity table (with the same pack) is a new index.
        foreach(var resource in new[]{"market-generator-intensity.json","native-commodities.json"})
            if(typeof(EconomyRouteIndex).Assembly.GetManifestResourceNames().FirstOrDefault(name=>name.EndsWith(resource,StringComparison.Ordinal)) is {} name&&typeof(EconomyRouteIndex).Assembly.GetManifestResourceStream(name) is {} stream)
                using(stream){hash.AppendData(new BinaryReader(stream).ReadBytes((int)stream.Length));}
        hash.AppendData(Encoding.ASCII.GetBytes(FileFormat));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }
    public static string FilePath(string directory,string packKey)=>System.IO.Path.Combine(directory,"index-"+packKey+".bin");
    /// <summary>Opens the file for this pack; null when it is absent, or malformed (it is then renamed aside and a new build replaces it).</summary>
    public static EconomyRouteIndex? Open(string directory,string packKey)
    {
        var path=FilePath(directory,packKey);
        if(!File.Exists(path))return null;
        try{return Load(path,packKey);}
        catch(InvalidDataException)
        {
            try{File.Move(path,path+".invalid",true);}catch(IOException){}catch(UnauthorizedAccessException){}
            return null;
        }
    }
    private static EconomyRouteIndex Load(string path,string packKey)
    {
        var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,FileOptions.RandomAccess);
        try
        {
            var length=RandomAccess.GetLength(handle);
            if(length<Magic.Length+16)throw new InvalidDataException("The route index is too short.");
            var tail=new byte[16];
            ReadExactly(handle,tail,length-16);
            var footerAt=BinaryPrimitives.ReadInt64LittleEndian(tail);
            var footerBytes=BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(8));
            if(footerAt<Magic.Length||footerBytes<=0||footerBytes>256<<20||footerAt+footerBytes+16!=length)throw new InvalidDataException("The route index footer is invalid.");
            var head=new byte[Magic.Length];
            ReadExactly(handle,head,0);
            if(!head.AsSpan().SequenceEqual(Magic))throw new InvalidDataException("The route index has another format.");
            var footer=new byte[footerBytes];
            ReadExactly(handle,footer,footerAt);
            var reader=new ByteReader(footer);
            if(reader.Text()!=packKey)throw new InvalidDataException("The route index belongs to another pack.");
            var strings=new string[reader.Int(1<<24)];
            for(var i=0;i<strings.Length;i++)strings[i]=reader.Text();
            var ids=new uint[reader.Int(1<<20)];
            for(var i=0;i<ids.Length;i++)ids[i]=reader.UInt();
            var count=reader.Int(1<<24);
            var addresses=new ulong[count];var offsets=new long[count];var lengths=new uint[count];var pads=new byte[count];
            for(var i=0;i<count;i++)addresses[i]=reader.Fixed64();
            for(var i=0;i<count;i++)offsets[i]=(long)reader.Fixed64();
            for(var i=0;i<count;i++)lengths[i]=reader.UInt();
            for(var i=0;i<count;i++)pads[i]=reader.Byte();
            if(!reader.Done)throw new InvalidDataException("The route index footer has trailing data.");
            for(var i=1;i<count;i++)if(addresses[i]<=addresses[i-1])throw new InvalidDataException("The route index directory is not sorted.");
            for(var i=0;i<count;i++)if(offsets[i]<Magic.Length||offsets[i]+lengths[i]>footerAt)throw new InvalidDataException("The route index directory points outside the data.");
            return new(path,packKey,handle,addresses,offsets,lengths,pads,strings,ids,footerAt);
        }
        catch(ArgumentOutOfRangeException error){handle.Dispose();throw new InvalidDataException("The route index is malformed.",error);}
        catch(EndOfStreamException error){handle.Dispose();throw new InvalidDataException("The route index is truncated.",error);}
        catch{handle.Dispose();throw;}
    }
    private static void ReadExactly(SafeFileHandle handle,Span<byte> buffer,long offset)
    {
        while(buffer.Length>0)
        {
            var read=RandomAccess.Read(handle,buffer,offset);
            if(read<=0)throw new EndOfStreamException();
            offset+=read;buffer=buffer[read..];
        }
    }

    // ---------------------------------------------------------------- build
    /// <summary>What one finished build measured (logged, and the numbers in docs/ECONOMY-ROUTES.md).</summary>
    public readonly record struct BuildResult(int Systems,long Markets,long Rows,long Bytes,long Milliseconds);

    /// <summary>
    /// Writes the index of <paramref name="pack"/> and opens it. The file appears only when complete (temporary name, then a move). Older index files of this directory are removed once the new one is in
    /// place. A cancelled or refused build leaves no file.
    /// </summary>
    public static (EconomyRouteIndex Index,BuildResult Result) Build(EconomyPack pack,string directory,EconomyRouteBuildOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(pack);ArgumentException.ThrowIfNullOrEmpty(directory);
        options??=new();
        var watch=System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(directory);
        // What an interrupted build or a set-aside file left behind.
        foreach(var old in Directory.EnumerateFiles(directory,"index-*").Where(file=>file.EndsWith(".tmp",StringComparison.Ordinal)||file.EndsWith(".invalid",StringComparison.Ordinal)))
            try{File.Delete(old);}catch(IOException){}catch(UnauthorizedAccessException){}
        var key=PackKeyOf(pack);
        var path=FilePath(directory,key);
        var temporary=path+"."+Environment.ProcessId.ToString(CultureInfo.InvariantCulture)+".tmp";
        var writer=new IndexWriter(pack,temporary,options.MaximumBytes,options.MaximumRows,options.Reference??new EconomyReference(pack.Commodities));
        BuildResult result;
        var holes=new List<string>();
        try
        {
            pack.ScanSystems(writer.Add,options.Cancel,options.ShardPause,(shard,error)=>holes.Add(shard+": "+error.Message));
            // A file with a hole would be kept for good: some systems would silently be gone from every route.
            if(holes.Count>0)throw new InvalidDataException("The route index cannot be built: "+holes.Count+" shard(s) unreadable, e.g. "+holes[0]);
            result=writer.Finish(key,watch);
            writer.Close();
        }
        catch{writer.Abort();try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}throw;}
        File.Move(temporary,path,true);
        foreach(var old in Directory.EnumerateFiles(directory,"index-*.bin"))
            if(!string.Equals(old,path,StringComparison.OrdinalIgnoreCase))try{File.Delete(old);}catch(IOException){}catch(UnauthorizedAccessException){}
        return (Load(path,key),result);
    }

    /// <summary>Stations a route can use: a market with rows, or a market the generator serves (its rows are written to the file, flagged generated); never a fleet carrier (a carrier moves and the host replaces its row set) or a construction depot.</summary>
    public static bool Indexed(EconomyMarket market)=>!market.IsFleetCarrier&&!market.Type.Contains("Construction",StringComparison.OrdinalIgnoreCase)
        &&(market.Commodities.Count>0||MarketGenerator.NeedsRows(market));

    private sealed class IndexWriter
    {
        private readonly FileStream file;
        private readonly long maxBytes,maxRows;
        private readonly Dictionary<string,int> shortText=new(StringComparer.Ordinal);
        private readonly List<string> texts=[];
        private readonly Dictionary<uint,int> commodity=[];
        private readonly List<uint> ids=[];
        private readonly List<(ulong Address,long Offset,uint Length,byte Pad)> rows=[];
        private readonly ByteWriter scratch=new();
        private long markets,written,rowCount;
        private bool closed;
        private readonly EconomyReference reference;
        internal IndexWriter(EconomyPack pack,string path,long maxBytes,long maxRows,EconomyReference reference)
        {
            this.maxBytes=maxBytes;this.maxRows=maxRows;this.reference=reference;
            foreach(var id in pack.Commodities.Keys.Order())Commodity(id);
            file=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None,1<<20);
            file.Write(Magic);written=Magic.Length;
        }
        private int Short(string text)
        {
            if(!shortText.TryGetValue(text,out var index)){index=texts.Count;shortText[text]=index;texts.Add(text);}
            return index;
        }
        private int Commodity(uint id)
        {
            if(!commodity.TryGetValue(id,out var index)){index=ids.Count;commodity[id]=index;ids.Add(id);}
            return index;
        }
        internal void Add(SystemEconomy system)
        {
            // A market without pack rows is written with its generated rows, flagged: a pure function of the pack (economies, station type, population), so a request does not pay for the generator.
            var kept=system.Markets.Where(Indexed).Select(market=>market.Commodities.Count==0&&MarketGenerator.NeedsRows(market)?(Market:MarketGenerator.Fill(market,system,reference),Generated:true):(Market:market,Generated:false))
                .Where(item=>item.Market.Commodities.Count>0).ToArray();
            if(kept.Length==0)return;
            var w=scratch;w.Reset();
            w.Text(system.Name);
            w.Flag(system.Coords is not null);
            if(system.Coords is var (x,y,z)){w.Double(x);w.Double(y);w.Double(z);}
            w.UInt((uint)Short(system.Allegiance));w.UInt((uint)Short(system.Government));w.UInt((uint)Short(system.PrimaryEconomy));w.UInt((uint)Short(system.SecondaryEconomy));w.UInt((uint)Short(system.Security));
            w.ULong(system.Population is {} population?(ulong)population+1:0);
            w.UInt((uint)system.Factions.Count);
            foreach(var f in system.Factions)
            {
                w.Text(f.Name);w.UInt((uint)Short(f.State));List(w,f.ActiveStates);List(w,f.PendingStates);List(w,f.RecoveringStates);
                w.UInt((uint)Short(f.Allegiance));w.UInt((uint)Short(f.Government));
                w.Flag(f.Influence is not null);
                if(f.Influence is {} influence)w.Double(influence);
            }
            w.Flag(system.ControllingFaction is not null);
            if(system.ControllingFaction is {} controller)
            {
                w.Text(controller.Name);w.UInt((uint)Short(controller.State));List(w,controller.ActiveStates);
                w.UInt((uint)Short(controller.Allegiance));w.UInt((uint)Short(controller.Government));
            }
            w.UInt((uint)kept.Length);
            byte largest=0;
            foreach(var (market,generated) in kept)
            {
                w.Flag(generated);
                var pad=(byte)(market.Pads.Large>0?3:market.Pads.Medium>0?2:market.Pads.Small>0?1:0);
                if(pad>largest)largest=pad;
                w.Fixed64(market.MarketId);w.Text(market.Name);w.UInt((uint)Short(market.Type));w.Double(market.Distance);
                w.UInt((uint)market.Services.Count);foreach(var service in market.Services)w.UInt((uint)Short(service));
                w.UInt((uint)market.Economies.Count);foreach(var (economy,share) in market.Economies){w.UInt((uint)Short(economy));w.Double(share);}
                w.Text(market.ControllingFaction);w.UInt((uint)Short(market.ControllingFactionState));w.UInt((uint)Short(market.PrimaryEconomy));w.UInt((uint)Short(market.Government));
                w.UInt((uint)market.Pads.Large);w.UInt((uint)market.Pads.Medium);w.UInt((uint)market.Pads.Small);
                w.UInt((uint)market.Prohibited.Count);foreach(var id in market.Prohibited)w.UInt((uint)Commodity(id));
                // A row with neither stock nor demand can never be bought or sold, under any state (a zero stays zero), and no event picks it; two rows in three are like that. A market whose
                // rows are all zero keeps one, so it does not read back as a market without rows, which the generator would fill.
                var rows=market.Commodities.Where(row=>row.Supply>0||row.Demand>0).ToArray();
                if(rows.Length==0&&market.Commodities.Count>0)rows=[market.Commodities[0]];
                w.UInt((uint)rows.Length);
                foreach(var row in rows)
                {
                    w.UInt((uint)Commodity(row.CommodityId));w.ULong((ulong)row.Supply);w.ULong((ulong)row.Demand);w.ULong((ulong)row.BuyPrice);w.ULong((ulong)row.SellPrice);
                }
                markets++;rowCount+=rows.Length;
            }
            if(rowCount>maxRows||written+w.Length>maxBytes)throw new InvalidDataException("The route index exceeds its size bound.");
            if(w.Length>MaximumRecordBytes)throw new InvalidDataException("A system exceeds the route index record bound.");
            rows.Add((system.Address,written,(uint)w.Length,largest));
            file.Write(w.Span);written+=w.Length;
        }
        private void List(ByteWriter w,IReadOnlyList<string> values){w.UInt((uint)values.Count);foreach(var value in values)w.UInt((uint)Short(value));}
        internal BuildResult Finish(string key,System.Diagnostics.Stopwatch watch)
        {
            rows.Sort((a,b)=>a.Address.CompareTo(b.Address));
            for(var i=1;i<rows.Count;i++)if(rows[i].Address==rows[i-1].Address)throw new InvalidDataException("The pack lists a system twice.");
            var w=new ByteWriter();
            w.Text(key);
            w.UInt((uint)texts.Count);foreach(var text in texts)w.Text(text);
            w.UInt((uint)ids.Count);foreach(var id in ids)w.UInt(id);
            w.UInt((uint)rows.Count);foreach(var row in rows)w.Fixed64(row.Address);foreach(var row in rows)w.Fixed64((ulong)row.Offset);foreach(var row in rows)w.UInt(row.Length);foreach(var row in rows)w.Byte(row.Pad);
            var footerAt=written;
            file.Write(w.Span);
            Span<byte> tail=stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(tail,footerAt);BinaryPrimitives.WriteInt64LittleEndian(tail[8..],w.Length);
            file.Write(tail);
            written+=w.Length+16;
            return new(rows.Count,markets,rowCount,written,watch.ElapsedMilliseconds);
        }
        internal void Close(){if(!closed){file.Flush(true);file.Dispose();closed=true;}}
        internal void Abort(){if(!closed){file.Dispose();closed=true;}}
    }

    // ---------------------------------------------------------------- read
    /// <summary>One system as the pack served it, with its markets; the row bytes stay in the record.</summary>
    public sealed class IndexedSystem
    {
        internal IndexedSystem(SystemEconomy system,(int Offset,int Length,int Count)[] rows,bool[] generated,byte[] record,bool full){System=system;Rows=rows;Generated=generated;Record=record;IsFull=full;}
        /// <summary>False for a scan's head (services and economies left out, <see cref="EconomyRouteIndex.Full"/>).</summary>
        internal bool IsFull{get;}
        /// <summary>Per market, parallel to <see cref="SystemEconomy.Markets"/>: its rows are generated, not the pack's (a host with the generator off leaves these markets out).</summary>
        internal bool[] Generated{get;}
        /// <summary>The system with its markets as heads (empty commodity lists); <see cref="SystemEconomy.Markets"/> runs parallel to the row ranges.</summary>
        public SystemEconomy System{get;}
        internal (int Offset,int Length,int Count)[] Rows{get;}
        internal byte[] Record{get;}
    }

    /// <summary>The system with every row, as the pack served it (null: not held; a damaged record reads as absent and is reported through <see cref="Problem"/>).</summary>
    public SystemEconomy? ReadSystem(ulong address)
    {
        var head=ReadHead(address);
        if(head is null)return null;
        return Materialize(head);
    }
    /// <summary>The system with its markets as heads and the row bytes kept for <see cref="VisitRows"/>/<see cref="Materialize"/> (null: not held or damaged).</summary>
    /// <param name="services">False for a scan: services and economies are left empty (they are needed only where market/list reads them, for the stations that end up priced), which is most of a head's allocation.</param>
    public IndexedSystem? ReadHead(ulong address,bool services=true)
    {
        var row=Array.BinarySearch(addresses,address);
        if(row<0)return null;
        var length=RecordLength(address);
        if(length<=0||length>MaximumRecordBytes){Report(address);return null;}
        var bytes=new byte[length];
        try
        {
            ReadExactly(handle,bytes,offsets[row]);
            return Decode(address,bytes,services);
        }
        catch(Exception error)when(error is EndOfStreamException or IOException or InvalidDataException or ArgumentOutOfRangeException or ObjectDisposedException){Report(address);return null;}
    }
    /// <summary>The whole record of a head already read (services and economies included), without another file read.</summary>
    public IndexedSystem Full(IndexedSystem head)=>head.IsFull?head:Decode(head.System.Address,head.Record,true);
    /// <summary>Called once per damaged record read (the host logs it).</summary>
    public Action<ulong>? Problem{get;set;}
    private void Report(ulong address)=>Problem?.Invoke(address);

    private static readonly IReadOnlyDictionary<string,double> NoEconomies=new Dictionary<string,double>(StringComparer.Ordinal);
    private IndexedSystem Decode(ulong address,byte[] bytes,bool full)
    {
        var r=new ByteReader(bytes);
        var name=r.Text();
        (double X,double Y,double Z)? coords=null;
        if(r.Flag())coords=(r.Double(),r.Double(),r.Double());
        var allegiance=Short(ref r);var government=Short(ref r);var primary=Short(ref r);var secondary=Short(ref r);var security=Short(ref r);
        var population=r.ULong() is var p and >0?(long?)(long)(p-1):null;
        var factions=new EconomyFaction[r.Int(4096)];
        for(var i=0;i<factions.Length;i++)
        {
            var faction=r.Text();var state=Short(ref r);var active=ShortList(ref r);var pending=ShortList(ref r);var recovering=ShortList(ref r);var a=Short(ref r);var g=Short(ref r);
            double? influence=r.Flag()?r.Double():null;
            factions[i]=new(faction,state,active){Allegiance=a,Government=g,Influence=influence,PendingStates=pending,RecoveringStates=recovering};
        }
        EconomyFaction? controlling=null;
        if(r.Flag())
        {
            var faction=r.Text();var state=Short(ref r);var active=ShortList(ref r);var a=Short(ref r);var g=Short(ref r);
            var member=Array.Find(factions,f=>f.Name==faction);
            controlling=new(faction,state,active){Allegiance=a,Government=g,Influence=member?.Influence,PendingStates=member?.PendingStates??[],RecoveringStates=member?.RecoveringStates??[]};
        }
        var count=r.Int(EconomyPackLimits.MaximumMarketsPerSystem);
        var markets=new EconomyMarket[count];var ranges=new (int,int,int)[count];var generated=new bool[count];
        for(var i=0;i<count;i++)
        {
            generated[i]=r.Flag();
            var id=r.Fixed64();var market=r.Text();var type=Short(ref r);var distance=r.Double();
            var services=r.Int(4096);
            var serviceNames=full&&services>0?new string[services]:[];
            for(var s=0;s<services;s++){var service=Short(ref r);if(serviceNames.Length>0)serviceNames[s]=service;}
            IReadOnlyDictionary<string,double> economies=NoEconomies;
            var economyCount=r.Int(4096);
            if(full&&economyCount>0)economies=new Dictionary<string,double>(economyCount,StringComparer.Ordinal);
            for(var e=0;e<economyCount;e++){var economy=Short(ref r);var share=r.Double();if(full)((Dictionary<string,double>)economies)[economy]=share;}
            var owner=r.Text();var ownerState=Short(ref r);var economyName=Short(ref r);var gov=Short(ref r);
            var pads=(r.Int(1000),r.Int(1000),r.Int(1000));
            var prohibitedCount=r.Int(EconomyPackLimits.MaximumMarketRows);
            var prohibited=prohibitedCount>0?new uint[prohibitedCount]:[];
            for(var s=0;s<prohibited.Length;s++)prohibited[s]=Id(r.Int(int.MaxValue));
            var rows=r.Int(EconomyPackLimits.MaximumMarketRows);
            var from=r.Position;
            for(var s=0;s<rows;s++){Id(r.Int(int.MaxValue));r.ULong();r.ULong();r.ULong();r.ULong();}   // a damaged commodity index must surface here, not in the middle of a scan
            ranges[i]=(from,r.Position-from,rows);
            markets[i]=new EconomyMarket(id,market,type,distance,serviceNames,economies,owner,ownerState,[],prohibited){PrimaryEconomy=economyName,Government=gov,Pads=pads};
        }
        if(!r.Done)throw new InvalidDataException("The route index record has trailing data.");
        var system=new SystemEconomy(address,name,factions,controlling,markets);
        // The snapshot states are stamped as the pack parser stamps them, so everything downstream cannot tell this system from a shard's.
        var whole=system with{Coords=coords,Allegiance=allegiance,Government=government,PrimaryEconomy=primary,SecondaryEconomy=secondary,Security=security,Population=population};
        // Generated rows are a no-state equilibrium: the snapshot stays empty, as MarketGenerator.Fill leaves it.
        return new(whole with{Markets=whole.Markets.Select((market,i)=>market with{SnapshotStates=generated[i]?[]:MarketModel.ActiveStates(market,whole)}).ToArray()},ranges,generated,bytes,full);
    }
    private string Short(ref ByteReader reader)
    {
        var index=reader.Int(strings.Length);
        return index<strings.Length?strings[index]:throw new InvalidDataException("The route index refers to an unknown string.");
    }
    private string[] ShortList(ref ByteReader reader)
    {
        var list=new string[reader.Int(4096)];
        for(var i=0;i<list.Length;i++)list[i]=Short(ref reader);
        return list;
    }
    private uint Id(int index)=>index<commodities.Length?commodities[index]:throw new InvalidDataException("The route index refers to an unknown commodity.");

    /// <summary>Calls <paramref name="visit"/> for each row of a market without creating a row object (id, supply, demand, buy price, sell price).</summary>
    public void VisitRows(IndexedSystem system,int market,Action<uint,long,long,long,long> visit)
    {
        var (offset,length,count)=system.Rows[market];
        var r=new ByteReader(system.Record.AsSpan(offset,length));
        for(var i=0;i<count;i++)visit(Id(r.Int(int.MaxValue)),(long)r.ULong(),(long)r.ULong(),(long)r.ULong(),(long)r.ULong());
    }
    /// <summary>The system with every market's rows.</summary>
    public SystemEconomy Materialize(IndexedSystem indexed)
    {
        var system=indexed.System;
        var markets=new EconomyMarket[system.Markets.Count];
        for(var i=0;i<markets.Length;i++)markets[i]=RowsOf(indexed,i);
        return system with{Markets=markets};
    }
    /// <summary>One market of the system with its rows.</summary>
    public EconomyMarket RowsOf(IndexedSystem indexed,int market)
    {
        var (offset,length,count)=indexed.Rows[market];
        var r=new ByteReader(indexed.Record.AsSpan(offset,length));
        var rows=new EconomyMarketRow[count];
        for(var i=0;i<count;i++)rows[i]=new(Id(r.Int(int.MaxValue)),(long)r.ULong(),(long)r.ULong(),(long)r.ULong(),(long)r.ULong());
        return indexed.System.Markets[market] with{Commodities=rows};
    }

    // ---------------------------------------------------------------- bytes
    private sealed class ByteWriter
    {
        private byte[] buffer=new byte[1<<16];
        internal int Length{get;private set;}
        internal ReadOnlySpan<byte> Span=>buffer.AsSpan(0,Length);
        internal void Reset()=>Length=0;
        private void Room(int bytes){if(Length+bytes>buffer.Length)Array.Resize(ref buffer,Math.Max(buffer.Length*2,Length+bytes));}
        internal void Byte(byte value){Room(1);buffer[Length++]=value;}
        internal void Flag(bool value)=>Byte(value?(byte)1:(byte)0);
        internal void UInt(uint value)=>ULong(value);
        internal void ULong(ulong value)
        {
            Room(10);
            while(value>=0x80){buffer[Length++]=(byte)(value|0x80);value>>=7;}
            buffer[Length++]=(byte)value;
        }
        internal void Fixed64(ulong value){Room(8);BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(Length),value);Length+=8;}
        internal void Double(double value){Room(8);BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(Length),value);Length+=8;}
        internal void Text(string value)
        {
            var bytes=Encoding.UTF8.GetByteCount(value);
            UInt((uint)bytes);Room(bytes);
            Encoding.UTF8.GetBytes(value,buffer.AsSpan(Length,bytes));Length+=bytes;
        }
    }
    private ref struct ByteReader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> bytes=bytes;
        internal int Position{get;private set;}
        internal readonly bool Done=>Position==bytes.Length;
        internal byte Byte(){if(Position>=bytes.Length)throw new InvalidDataException("The route index record is truncated.");return bytes[Position++];}
        internal bool Flag()=>Byte() switch{0=>false,1=>true,_=>throw new InvalidDataException("The route index has a bad flag.")};
        internal ulong ULong()
        {
            ulong value=0;var shift=0;
            for(;;)
            {
                var b=Byte();
                value|=(ulong)(b&0x7F)<<shift;
                if(b<0x80)return value;
                shift+=7;
                if(shift>63)throw new InvalidDataException("The route index has a bad integer.");
            }
        }
        internal uint UInt()=>checked((uint)ULong());
        internal int Int(int maximum){var value=ULong();if(value>(ulong)maximum)throw new InvalidDataException("The route index value exceeds its bound.");return (int)value;}
        internal ulong Fixed64()
        {
            if(Position+8>bytes.Length)throw new InvalidDataException("The route index record is truncated.");
            var value=BinaryPrimitives.ReadUInt64LittleEndian(bytes[Position..]);Position+=8;return value;
        }
        internal double Double()=>BitConverter.Int64BitsToDouble((long)Fixed64());
        internal string Text()
        {
            var length=Int(1<<20);
            if(Position+length>bytes.Length)throw new InvalidDataException("The route index record is truncated.");
            var text=Encoding.UTF8.GetString(bytes.Slice(Position,length));Position+=length;return text;
        }
    }
}

/// <summary>Build tuning of <see cref="EconomyRouteIndex.Build"/>.</summary>
public sealed record EconomyRouteBuildOptions
{
    /// <summary>POLICY: a pause between shards so the build stays out of the data authority's way (the galaxy index's 5 ms).</summary>
    public TimeSpan ShardPause{get;init;}=TimeSpan.FromMilliseconds(5);
    public CancellationToken Cancel{get;init;}
    public long MaximumBytes{get;init;}=EconomyRouteIndex.MaximumFileBytes;
    public long MaximumRows{get;init;}=EconomyRouteIndex.MaximumRows;
    /// <summary>The commodity reference for the generated rows (default: the pack's and the bundled native table's).</summary>
    public EconomyReference? Reference{get;init;}
}

/// <summary>The pack's per-system and per-market row bounds, shared by the parser and the route index.</summary>
internal static class EconomyPackLimits
{
    internal const int MaximumMarketRows=4096,MaximumMarketsPerSystem=4096;
}
