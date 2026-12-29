namespace DangerouslyOffline.Core;

/// <summary>
/// Server-side record of the bodies this commander has sent to POST survey/body/multiscan, and of the surface-mapping (DSS)
/// bits sent to PUT survey/body/scan, per system (not part of the savegame), plus the body physics and FSS completion read from the
/// commander's uploaded journal (<see cref="NativeExplorationJournal"/>; the inputs of NativeExplorationValue), and the bodies a nav beacon
/// revealed (PUT survey/trade/buy, <see cref="RecordPurchase"/>). Older state files load an
/// empty ledger, and older system entries load without mapping, physics or completion records.
/// Bounded: at most <see cref="SystemCapacity"/> systems and <see cref="IdCapacity"/> ids in total (systems without unsold data first,
/// then the least recently scanned; journal writes never reorder and never evict a system holding unsold data; state.json is reloaded on every request, so the total stays a few hundred KB; multiscan ids, mapping
/// records and physics records all count) and at most <see cref="BodyCapacity"/> ids per system and per list (a body index is the 9 bits
/// above the 55-bit system address).
/// </summary>
public sealed class NativeExplorationLastSale
{
    public string Key{get;set;}="";
    public long Unix{get;set;}
    public string Reply{get;set;}="";
}

public sealed class NativeExplorationLedger
{
    internal const int SystemCapacity=4096,BodyCapacity=512,IdCapacity=16384;
    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>Least recently scanned first.</summary>
    public List<NativeScannedSystem> Systems{get;set;}=[];
    // Map knowledge is independent of sale order. Journal-only systems are inserted at the oldest end
    // of Systems to protect unsold scans, and a visit need not produce a new scan at all.
    internal const int TradeLimit=1024;
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong,long>? TradeVisits{get;set;}

    internal void Visit(ulong address,long unix)
    {
        if(address is 0 or >SystemMask||unix is <=0 or >NativeScannableLedger.MaximumUnix)return;
        var visits=TradeVisits??=[];
        if(visits.GetValueOrDefault(address)>=unix)return; // old journal replay
        visits[address]=unix;
        if(visits.Count>TradeLimit)visits.Remove(visits.MinBy(pair=>pair.Value).Key);
    }

    internal ulong[] TradeSystems(ulong current)
    {
        // Preserve the old scan order for ties. Read old saves without manufacturing visits, and
        // keep the current location even before the first scan / journal upload of a new pilot.
        var known=Systems.ToDictionary(entry=>entry.SystemAddress,entry=>entry.ScannedUnix);
        if(TradeVisits is not null)foreach(var (address,when) in TradeVisits)
            known[address]=Math.Max(known.GetValueOrDefault(address),when);
        if(current is >0 and <=SystemMask)known[current]=long.MaxValue;
        return known.OrderBy(row=>row.Value).TakeLast(TradeLimit).Select(row=>row.Key).ToArray();
    }
    /// <summary>The answer of the last committed sale, for a client's retry of it (NativeExplorationSaleServices). Null before the first sale.</summary>
    public NativeExplorationLastSale? LastSale{get;set;}

    /// <summary>Records <paramref name="ids"/> (already validated against <paramref name="system"/>) and returns the
    /// system's recorded ids in first-scan order, requested ids included.</summary>
    internal IReadOnlyList<ulong> Record(ulong system,IEnumerable<ulong> ids,long now=0)
    {
        var index=Systems.FindIndex(value=>value.SystemAddress==system);
        var entry=index<0?new NativeScannedSystem{SystemAddress=system}:Systems[index];
        if(index>=0)Systems.RemoveAt(index);
        var added=false;
        foreach(var id in ids)if(!entry.Bodies.Contains(id)){entry.Bodies.Add(id);added=true;}
        if(added&&now>0)entry.ScannedUnix=now;
        // A system holds at most 512 distinct ids (9-bit body index), so this only trims a hand-edited file.
        if(entry.Bodies.Count>BodyCapacity){entry.Bodies.RemoveRange(0,entry.Bodies.Count-BodyCapacity);Prune(entry);}
        Touch(entry);
        return entry.Bodies;
    }

    /// <summary>Adds <paramref name="bits"/> to this commander's mapping record of <paramref name="body"/> (already validated
    /// against <paramref name="system"/>) and returns the body's resulting bits.</summary>
    internal uint RecordMapping(ulong system,ulong body,uint bits,long now=0,bool efficient=false)
    {
        var index=Systems.FindIndex(value=>value.SystemAddress==system);
        var entry=index<0?new NativeScannedSystem{SystemAddress=system}:Systems[index];
        if(index>=0)Systems.RemoveAt(index);
        var record=entry.Mapped.FirstOrDefault(value=>value.BodyAddress==body);
        if(record is null)entry.Mapped.Add(record=new NativeMappedBody{BodyAddress=body});
        if((record.Bitmask|bits)!=record.Bitmask&&now>0)entry.ScannedUnix=now;
        record.Bitmask|=bits;
        // EVIDENCE: the route's efficient flag (0/1); one efficient mapping of a body is enough.
        record.Efficient|=efficient;
        // At most 512 distinct bodies per system (9-bit body index), so this only trims a hand-edited file.
        if(entry.Mapped.Count>BodyCapacity){entry.Mapped.RemoveRange(0,entry.Mapped.Count-BodyCapacity);Prune(entry);}
        Touch(entry);
        return record.Bitmask;
    }

    /// <summary>Records the journal physics of a body (already validated with <see cref="ValidPhysics"/>); does not change the scan time (the
    /// journal upload is not a scan). A later Scan of the same body replaces class and mass but keeps a false WasDiscovered/WasMapped: this
    /// server serves the commander's own credit as soon as the multiscan or mapping is recorded, so a revisit or DSS-time Scan reports
    /// true flags the first scan did not see. A rescan without StarType/PlanetClass never replaces a known star or planet. False: dropped
    /// (no room without evicting unsold data).</summary>
    internal bool RecordPhysics(ulong system,NativeBodyPhysics physics)=>Journal(system,entry=>
    {
        var existing=entry.Physics.FindIndex(value=>value.BodyAddress==physics.BodyAddress);
        if(existing<0){entry.Physics.Add(physics);return ()=>entry.Physics.Remove(physics);}
        var previous=entry.Physics[existing];
        if(physics.Kind==NativeBodyKind.Other&&previous.Kind!=NativeBodyKind.Other)return ()=>{};
        physics.WasDiscovered&=previous.WasDiscovered;physics.WasMapped&=previous.WasMapped;
        physics.Radius??=previous.Radius;physics.DistanceLs??=previous.DistanceLs;
        physics.HasAtmosphere??=previous.HasAtmosphere;
        entry.Physics[existing]=physics;
        return ()=>entry.Physics[existing]=previous;
    });
    /// <summary>Records a complete FSS of <paramref name="system"/> with <paramref name="count"/> bodies (journal FSSAllBodiesFound).
    /// False: dropped (no room without evicting unsold data).</summary>
    internal bool RecordFssComplete(ulong system,int count)=>Journal(system,entry=>
    {
        var previous=entry.FssBodies;
        entry.FssBodies=Math.Clamp(count,1,BodyCapacity);
        return ()=>entry.FssBodies=previous;
    });
    /// <summary>Records the bodies of a nav beacon data reveal (PUT survey/trade/buy, NativeSurveyServices.TradeBuy; ids already validated
    /// against <paramref name="system"/>, the commander's own multiscans already left out) as purchased (bitmask 3). Not unsold data: never
    /// sold, never paid, and the first thing cleared (oldest system first) before any unsold data would be evicted. Written like the journal (keeps the system's place, evicts only systems without
    /// unsold data); false: dropped (no room without evicting unsold data), so only the relog survival is lost.</summary>
    internal bool RecordPurchase(ulong system,IEnumerable<ulong> ids)
    {
        var added=ids.ToArray();
        if(added.Length==0)return true;
        return Journal(system,entry=>
        {
            var fresh=added.Where(id=>!entry.Purchased.Contains(id)).Distinct().Take(Math.Max(0,BodyCapacity-entry.Purchased.Count)).ToArray();
            entry.Purchased.AddRange(fresh);
            return ()=>entry.Purchased.RemoveAll(fresh.Contains);
        });
    }

    /// <summary>Records the bodies of a honk reveal (journal FSSDiscoveryScan with EDO_HONK_REVEAL on, NativeSurveyServices.HonkReveal; ids already
    /// validated against <paramref name="system"/>, the commander's own multiscans already left out). Served as the commander's own discovery
    /// (bitmask 7, own discoverer) by survey/info and discoveredby, except in a settled system (known data, bitmask 3, no own credit:
    /// NativeSurveyServices.SettledPolicy, a read-time rule). Not unsold data (docs/HONK-REVEAL.md, open question 1):
    /// never listed for sale, and cleared like the nav beacon reveals before any unsold data would be evicted. Written like the journal; false:
    /// dropped (no room without evicting unsold data).</summary>
    internal bool RecordHonk(ulong system,IEnumerable<ulong> ids)
    {
        var added=ids.ToArray();
        if(added.Length==0)return true;
        return Journal(system,entry=>
        {
            var fresh=added.Where(id=>!entry.Honked.Contains(id)).Distinct().Take(Math.Max(0,BodyCapacity-entry.Honked.Count)).ToArray();
            entry.Honked.AddRange(fresh);
            return ()=>entry.Honked.RemoveAll(fresh.Contains);
        });
    }

    /// <summary>A journal write: keeps the system's place (a new system goes to the oldest end), evicts only systems without unsold data
    /// (oldest first) and is undone when that is not enough, so a large or backlogged journal upload never costs unsold exploration data.</summary>
    private bool Journal(ulong system,Func<NativeScannedSystem,Action> write)
    {
        var entry=Systems.FirstOrDefault(value=>value.SystemAddress==system);
        var created=entry is null;
        if(entry is null){entry=new NativeScannedSystem{SystemAddress=system};Systems.Insert(0,entry);}
        var undo=write(entry);
        if(Evict(entry,unsoldToo:false))return true;
        undo();
        if(created)Systems.Remove(entry);
        return false;
    }
    /// <summary>A system still holding data a sale would pay for (an unsold multiscan id or mapping).</summary>
    internal static bool HoldsUnsold(NativeScannedSystem value)=>value.Bodies.Any(id=>!value.Sold.Contains(id))
        ||value.Mapped.Any(record=>record.IsMapping?!value.SoldMapped.Contains(record.BodyAddress):!value.Sold.Contains(record.BodyAddress));
    internal static bool ValidPhysics(NativeBodyPhysics? value,ulong system)=>value is not null&&(value.BodyAddress&SystemMask)==system
        &&value.Kind is NativeBodyKind.Other or NativeBodyKind.Star or NativeBodyKind.Planet&&value.Class is {Length:<=64} text&&text.All(c=>c is >=' ' and <='~')
        &&double.IsFinite(value.Mass)&&value.Mass is >=0 and <=MaximumMass
        &&(value.Kind!=NativeBodyKind.Other||(value.Class.Length==0&&value.Mass==0&&!value.Terraformable))
        &&(value.Radius is null||double.IsFinite(value.Radius.Value)&&value.Radius is >0 and <=MaximumRadius)
        &&(value.DistanceLs is null||double.IsFinite(value.DistanceLs.Value)&&value.DistanceLs is >=0 and <=MaximumDistanceLs);
    /// <summary>Above any real body radius (the largest supergiants are about 1e12 m).</summary>
    internal const double MaximumRadius=1e13;
    /// <summary>Above any real distance from the arrival star (about 1.5 ly).</summary>
    internal const double MaximumDistanceLs=5e7;
    /// <summary>Above any real body (the largest gas giants hold a few thousand Earth masses, supermassive black holes millions of suns).</summary>
    internal const double MaximumMass=1e10;

    /// <summary>Sale records follow the trimmed lists (only a hand-edited file holds more than 512 ids per system).</summary>
    private static void Prune(NativeScannedSystem entry)
    {
        entry.Sold.RemoveAll(id=>!entry.Bodies.Contains(id)&&entry.Mapped.All(record=>record.BodyAddress!=id));
        entry.SoldMapped.RemoveAll(id=>entry.Mapped.All(record=>record.BodyAddress!=id));
    }
    /// <summary>A scan: the system moves to the recent end; eviction prefers systems without unsold data, then the least recently scanned.</summary>
    private void Touch(NativeScannedSystem entry)
    {
        Systems.Add(entry);
        // The current system holds at most 5 x BodyCapacity ids (multiscans, mappings, physics, beacon and honk reveals; below IdCapacity) and is never evicted here.
        Evict(entry,unsoldToo:true);
    }
    /// <summary>Restores both bounds without evicting <paramref name="keep"/>: systems without unsold data first (oldest first), then the nav
    /// beacon and honk reveals (<see cref="NativeScannedSystem.Purchased"/>, <see cref="NativeScannedSystem.Honked"/>) of the oldest others (free data never costs unsold data), then, only when
    /// <paramref name="unsoldToo"/>, the oldest others. False: the bounds still do not hold.</summary>
    private bool Evict(NativeScannedSystem keep,bool unsoldToo)
    {
        var total=Systems.Sum(Count);
        while(Systems.Count>SystemCapacity||total>IdCapacity)
        {
            var victim=Systems.FindIndex(value=>!ReferenceEquals(value,keep)&&!HoldsUnsold(value));
            if(victim<0&&total>IdCapacity&&Systems.FirstOrDefault(value=>!ReferenceEquals(value,keep)&&value.Purchased.Count+value.Honked.Count>0) is {} revealed)
            {
                total-=revealed.Purchased.Count+revealed.Honked.Count;revealed.Purchased.Clear();revealed.Honked.Clear();
                continue;
            }
            if(victim<0&&unsoldToo)victim=Systems.FindIndex(value=>!ReferenceEquals(value,keep));
            if(victim<0)return false;
            total-=Count(Systems[victim]);Systems.RemoveAt(victim);
        }
        return true;
    }
    private static int Count(NativeScannedSystem value)=>value.Bodies.Count+value.Mapped.Count+value.Physics.Count+value.Purchased.Count+value.Honked.Count;

    internal static bool Valid(NativeExplorationLedger? ledger)=>ledger?.Systems is {} systems&&systems.Count<=SystemCapacity
        &&(ledger.TradeVisits is null||ledger.TradeVisits.Count<=TradeLimit&&ledger.TradeVisits.All(pair=>pair.Key is >0 and <=SystemMask&&pair.Value is >0 and <=NativeScannableLedger.MaximumUnix))
        &&systems.All(value=>value?.Bodies is {} bodies&&value.SystemAddress is not 0&&value.SystemAddress<=SystemMask
            &&bodies.Count<=BodyCapacity&&bodies.All(id=>(id&SystemMask)==value.SystemAddress)&&bodies.Distinct().Count()==bodies.Count
            &&value.Mapped is {} mapped&&mapped.Count<=BodyCapacity&&mapped.All(record=>record is not null&&(record.BodyAddress&SystemMask)==value.SystemAddress&&record.Bitmask!=0)
            &&mapped.Select(record=>record.BodyAddress).Distinct().Count()==mapped.Count
            &&value.ScannedUnix is >=0 and <=NativeScannableLedger.MaximumUnix&&value.Sold is {} sold&&value.SoldMapped is {} soldMapped
            &&sold.Distinct().Count()==sold.Count&&sold.All(id=>bodies.Contains(id)||mapped.Any(record=>record.BodyAddress==id))
            &&soldMapped.Distinct().Count()==soldMapped.Count&&soldMapped.All(id=>mapped.Any(record=>record.BodyAddress==id))
            &&value.Physics is {} physics&&physics.Count<=BodyCapacity&&physics.All(record=>ValidPhysics(record,value.SystemAddress))
            &&physics.Select(record=>record.BodyAddress).Distinct().Count()==physics.Count&&value.FssBodies is >=0 and <=BodyCapacity&&value.Bonuses is >=0 and <=3
            &&value.Purchased is {} purchased&&purchased.Count<=BodyCapacity&&purchased.All(id=>(id&SystemMask)==value.SystemAddress)&&purchased.Distinct().Count()==purchased.Count
            &&value.Honked is {} honked&&honked.Count<=BodyCapacity&&honked.All(id=>(id&SystemMask)==value.SystemAddress)&&honked.Distinct().Count()==honked.Count)
        &&systems.Sum(Count)<=IdCapacity&&systems.Select(value=>value.SystemAddress).Distinct().Count()==systems.Count;
}

public sealed class NativeScannedSystem
{
    public ulong SystemAddress{get;set;}
    /// <summary>The system address itself and/or body ids ((bodyIndex &lt;&lt; 55) | SystemAddress), first-scan order.</summary>
    public List<ulong> Bodies{get;set;}=[];
    /// <summary>Surface-mapping (DSS) records, first-scan order; absent in older state files.</summary>
    public List<NativeMappedBody> Mapped{get;set;}=[];
    /// <summary>Unix seconds of the last new scan or mapping bit recorded here (the sale list's scanDate); 0 in older state files.</summary>
    public long ScannedUnix{get;set;}
    /// <summary>Bodies whose discovery data was sold at Universal Cartographics (NativeExplorationSaleServices); absent in older files.</summary>
    public List<ulong> Sold{get;set;}=[];
    /// <summary>Mapped bodies whose mapping data was sold; absent in older files.</summary>
    public List<ulong> SoldMapped{get;set;}=[];
    /// <summary>Journal physics of this system's bodies (any body the client scanned, sold or not); absent in older files.</summary>
    public List<NativeBodyPhysics> Physics{get;set;}=[];
    /// <summary>Body count of the journal's FSSAllBodiesFound for this system; 0 when no complete FSS is known (and in older files).</summary>
    public int FssBodies{get;set;}
    /// <summary>Full-scan bonuses already paid: 1 = complete FSS, 2 = complete surface map; absent in older files.</summary>
    public int Bonuses{get;set;}
    /// <summary>Bodies revealed by the system's nav beacon data (PUT survey/trade/buy, served with bitmask 3 by survey/info and the multiscan
    /// reply), first-reveal order. Not exploration data of this commander: never listed for sale. Absent in older files.</summary>
    public List<ulong> Purchased{get;set;}=[];
    /// <summary>Bodies revealed as the commander's own discovery by the honk reveal (EDO_HONK_REVEAL, docs/HONK-REVEAL.md; bitmask 7 and own
    /// discoverer in survey/info and discoveredby; bitmask 3 without own credit in a settled system, NativeSurveyServices.SettledPolicy), first-reveal
    /// order. Not unsold data: never listed for sale. Absent in
    /// older files.</summary>
    public List<ulong> Honked{get;set;}=[];
}

public sealed class NativeBodyPhysics
{
    /// <summary>(bodyIndex &lt;&lt; 55) | SystemAddress.</summary>
    public ulong BodyAddress{get;set;}
    public NativeBodyKind Kind{get;set;}
    /// <summary>Journal StarType (star) or PlanetClass (planet); "" otherwise.</summary>
    public string Class{get;set;}="";
    /// <summary>StellarMass (solar masses) or MassEM (Earth masses); 0 otherwise.</summary>
    public double Mass{get;set;}
    public bool Terraformable{get;set;}
    /// <summary>Unknown in older saves. A missing field cannot prove a vacuum.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasAtmosphere{get;set;}
    /// <summary>The journal's DistanceFromArrivalLS was 0: the arrival star, which is paid the system's FSS value (NativeExplorationValue.Honk).</summary>
    public bool Arrival{get;set;}
    /// <summary>The first journal Scan's WasDiscovered / WasMapped (false: first discovery / first mapping); true in a hand-made record.</summary>
    public bool WasDiscovered{get;set;}=true;
    public bool WasMapped{get;set;}=true;
    /// <summary>The journal Scan's Radius in metres (a star or planet); null when not reported (and in older files). Used by carrier poses
    /// (<see cref="CarrierBodyKnowledge"/>), not by the exploration value.</summary>
    public double? Radius{get;set;}
    /// <summary>The journal Scan's DistanceFromArrivalLS (light seconds); null when not reported (and in older files).</summary>
    public double? DistanceLs{get;set;}
    internal NativeBodyPhysicsValue Value=>new(Kind,Class,Mass,Terraformable);
}

public sealed class NativeMappedBody
{
    /// <summary>(bodyIndex &lt;&lt; 55) | SystemAddress.</summary>
    public ulong BodyAddress{get;set;}
    /// <summary>The mapping bits this commander was credited for the body (see PUT survey/body/scan in NativeTravelServices).</summary>
    public uint Bitmask{get;set;}
    /// <summary>A mapping of this body was sent with efficient=1 (the ×1.25 efficiency bonus); false in older files.</summary>
    public bool Efficient{get;set;}
    /// <summary>The bit of a full spectrum scan (PUT survey/body/scan bit=2; TEST 2026-11-17: every FSS-resolved body, NativeSurveyServices.SystemView.Detailed).</summary>
    internal const uint DetailedScanBit=4;
    /// <summary>The record holds a surface mapping: any bit besides the FSS scan's. A record with that bit alone is a scan, never a mapping.</summary>
    internal bool IsMapping=>(Bitmask&~DetailedScanBit)!=0;
    /// <summary>The record holds the commander's own FSS scan of the body (a discovery, like a multiscan).</summary>
    internal bool IsDetailedScan=>(Bitmask&DetailedScanBit)!=0;
}
