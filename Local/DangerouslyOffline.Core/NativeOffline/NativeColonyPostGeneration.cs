using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

/// <summary>
/// RPC66 -> RPC67 for a published colony (slice 2, docs/COLONISATION-PLAYABLE-SPEC.md section 9): the post-generation text of the commander's established port, in the
/// generator shape of POSTGEN-OVERRIDES.md (ten Placeholder bodies, then one NewStation entry without Type).
/// <para>The replication path may not touch the store's gate or the account, so the texts are built off that path (<see cref="Update"/>, called from the HTTP dispatch) and read
/// through a volatile snapshot; a published colony always wins over the pack, whose memoised answer for an unclaimed system is the empty list.</para>
/// <para>The client treats a changed answer for a key as "Inconsistent post-generation data": EVIDENCE, 3CD0310 logs it and keeps going (no abort), and repeated keys are not requested
/// again in one client run (POSTGEN-KEY-POLICY.md). So the station appears after the client asks afresh (a relog; LIVE-TEST whether a process restart is needed).</para>
/// </summary>
internal sealed class NativeColonyPostGeneration
{
    private const int Placeholders=10,MaximumBodyIndex=511;
    private const double LightSecond=299_792_458;
    private const long DefaultSemiMajorAxis=5_000_000;
    private volatile IReadOnlyDictionary<ulong,byte[]> texts=new Dictionary<ulong,byte[]>();
    private volatile IReadOnlyDictionary<ulong,ulong> stations=new Dictionary<ulong,ulong>();
    /// <summary>Each published port's distance from arrival (ls) by market id, beside <see cref="texts"/> (the fallback-key rule's orbit).</summary>
    private volatile IReadOnlyDictionary<ulong,double> portDistances=new Dictionary<ulong,double>();
    private readonly Dictionary<ulong,(long Created,string Name,byte[]? Text,ulong Body)> built=[];

    /// <summary>
    /// The body address of a published port's NewStation entry (body index &lt;&lt; 55 | system), else null. The station sits at the origin of its own frame,
    /// so a commander whose position frame is this address is that far from the port (EVIDENCE, 2026-11-16 TEST journal: SupercruiseExit at the port reports
    /// BodyType Station with the entry's BodyID 22). Read beside data calls (volatile snapshot).
    /// </summary>
    internal ulong? PortBody(ulong system)=>stations.TryGetValue(system,out var body)?body:null;
    /// <summary>True when a published port answers this system's RPC67 key (the colony text replaces the pack's generated stations).</summary>
    internal bool Covers(ulong system)=>texts.ContainsKey(system);

    /// <summary>Rebuilds the snapshot from the commander's established ports (a port's text is built once per publication and name; a removed port leaves).
    /// Off the replication path. A renamed port (docs/COLONISATION-PORT-FEATURES.md section 2) gets its text again: owner, TEST 2026-11-17, the station's
    /// interior signage kept the old name after a relog because the text built at publication was kept until the server restarted.</summary>
    internal void Update(IReadOnlyList<ColonyPortSite> ports,Func<ulong,IReadOnlyList<GalaxyBody>>? bodies)
    {
        if(ports.Count==0&&texts.Count==0)return;
        foreach(var stale in built.Keys.Where(key=>ports.All(port=>port.System!=key)).ToArray())built.Remove(stale);
        foreach(var port in ports)
        {
            if(built.TryGetValue(port.System,out var known)&&known.Created==port.Created&&string.Equals(known.Name,port.Name,StringComparison.Ordinal))continue;
            IReadOnlyList<GalaxyBody> listed=[];
            try{if(bodies is not null)listed=bodies(port.System);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){OfflineDiagnostics.Current?.Write("warning","protocol.stellarforge","postgen.colony.bodies","The colony system's bodies are unreadable; its station is placed by the no-data rule.",exception:error);}
            var text=Text(port,listed);
            built[port.System]=(port.Created,port.Name,text,text is null?0:((ulong)StationIndex(listed)<<55)|port.System);
        }
        var snapshot=new Dictionary<ulong,byte[]>();var frames=new Dictionary<ulong,ulong>();
        foreach(var (key,value) in built)if(value.Text is {} text){snapshot[key]=text;frames[key]=value.Body;}
        var distances=new Dictionary<ulong,double>();
        foreach(var port in ports)if(snapshot.ContainsKey(port.System)&&double.IsFinite(port.DistanceLs)&&port.DistanceLs>0)distances.TryAdd(port.MarketId,port.DistanceLs);
        portDistances=distances;texts=snapshot;stations=frames;
    }

    /// <summary>The override lookup with the colony layer in front of <paramref name="inner"/> (<paramref name="maps"/>: the client body tree, as ClientTreePostGeneration; off: the
    /// inner answer unchanged).</summary>
    /// <param name="unkeyed">The fallback-key rule's station facts (Galaxy.GalaxyStore.UnkeyedStationFacts; null for a system it does not cover): there
    /// the port's text, built once at publication in whatever frame was known then, is re-parented on read to the arrival star at the port's own
    /// distance (Galaxy.UnkeyedStations, owner 2026-11-28), its index kept (a docked commander's frame, <see cref="PortBody"/>), in every client-tree
    /// state; the persisted colony and the built text are not changed. Null or not covered: as before.</param>
    internal Func<ulong,PostGenerationOverride?> Wrap(Func<ulong,PostGenerationOverride?>? inner,Func<bool> enabled,Func<ulong,(ClientBodyMap? Map,bool Settled)>? maps,
        Func<ulong,UnkeyedStations.Facts?>? unkeyed=null)=>key=>
    {
        if(enabled()&&texts.TryGetValue(key,out var text))
        {
            UnkeyedStations.Facts? facts=null;
            try{facts=unkeyed?.Invoke(key);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){facts=UnkeyedStations.FactsOf(key,null,null,false);}
            if(facts is not null)
            {
                var distances=portDistances;
                if(UnkeyedStations.Rewrite(text,key,null,facts,out _,null,market=>distances.TryGetValue(market,out var ls)?ls:null) is {} moved)
                    return new PostGenerationOverride(moved,"colony+unkeyed");
            }
            // The text is built in the client's body frame (Update reads GalaxyStore.GetBodies, the client-frame list, and the hub's pose comes from the same frame), so a learned
            // tree needs no rebase: only an unlearned tree withholds it, the same rule as ClientTreePostGeneration (the empty list until the client tree is known).
            (ClientBodyMap? Map,bool Settled) lookup=(null,true);
            try{if(maps is not null)lookup=maps(key);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            if(!lookup.Settled||ClientTreePostGeneration.Frame(lookup.Map)!="withheld")return new PostGenerationOverride(text,"colony");
        }
        return inner?.Invoke(key);
    };

    /// <summary>The Placeholder/NewStation array of one port (the generator's shape, POSTGEN-OVERRIDES.md). No body data: base 1, parent 0, default orbit (POLICY: a placeholder below the
    /// client's counter still reserves exactly one index). Null: no free body index or a text over the bound.</summary>
    internal static byte[]? Text(ColonyPortSite site,IReadOnlyList<GalaxyBody> bodies)
    {
        var shape=ColonyDepots.Shape(site.Template);
        var usable=bodies.Where(body=>body.Kind is NativeBodyKind.Star or NativeBodyKind.Planet&&body.DistanceFromArrivalLS is not null&&body.BodyId<=MaximumBodyIndex).ToArray();
        var indexBase=StationIndex(bodies)-Placeholders;
        if(indexBase+Placeholders+1>MaximumBodyIndex)return null;
        var key=site.System;
        var entries=new JsonArray();
        for(var i=0;i<Placeholders;i++)entries.Add(new JsonObject{["Type"]="Placeholder",["BodyAddr"]=((ulong)indexBase+(ulong)i)<<55|key,["ID"]=indexBase+(uint)i});
        var frame=(uint)(site.BodyAddress>>55);
        var parent=usable.FirstOrDefault(body=>body.BodyId==frame)??usable.OrderBy(body=>Math.Abs(body.DistanceFromArrivalLS!.Value-site.DistanceLs)).ThenBy(body=>body.BodyId).FirstOrDefault();
        var index=indexBase+Placeholders;
        var seed=SHA256.HashData(Encoding.ASCII.GetBytes("edo-postgen/1:"+site.MarketId.ToString(CultureInfo.InvariantCulture)));
        double Angle(int offset,int low,int high)=>Math.Round(Math.PI*(low+(int)(BitConverter.ToUInt32(seed,offset)%(uint)(high-low+1)))/100,3);
        var station=new JsonObject{["SystemAddress"]=key,["SystemName"]=site.SystemName.Length>0?site.SystemName:site.System.ToString(CultureInfo.InvariantCulture),
            ["StationName"]=site.Name,["ParentBodyIndex"]=parent?.BodyId??0,["Prototype"]=shape.Prototype,["StationType"]=shape.StationType};
        if(shape.SubType is {} sub)station["StationSubType"]=sub;
        station["MarketID"]=site.MarketId;station["InfluenceRadius"]=500000;station["StationRadius"]=3000;
        station["StationCustomisations"]=new JsonArray(shape.Customisations.Select(value=>(JsonNode?)JsonValue.Create(value)).ToArray());
        station["SemiMajorAxis"]=SemiMajorAxis(site.DistanceLs,parent,parent is not null&&parent.BodyId==frame);station["Inclination"]=Angle(0,0,100);station["LongitudeOfAscendingNode"]=Angle(4,-50,50);
        station["rotX"]=0.785;station["rotY"]=0;station["rotZ"]=0;station["stellarforge_generated"]="0";station["BodyAddr"]=((ulong)index<<55)|key;station["ID"]=index;
        entries.Add(station);
        var bytes=Encoding.UTF8.GetBytes(entries.ToJsonString());
        return bytes.Length<=NativePostGenerationOverrides.MaximumTextBytes?bytes:null;
    }

    /// <summary>The NewStation entry's body index: after the system's known bodies and the <see cref="Placeholders"/> placeholders.</summary>
    internal static uint StationIndex(IReadOnlyList<GalaxyBody> bodies)=>(bodies.Count>0?bodies.Max(body=>body.BodyId)+1:1u)+Placeholders;

    /// <summary><paramref name="relative"/>: the distance is measured from the parent itself (the hub's frame body), not from the arrival star.</summary>
    private static long SemiMajorAxis(double distance,GalaxyBody? parent,bool relative)
    {
        if(parent?.DistanceFromArrivalLS is not {} from)return DefaultSemiMajorAxis;
        var radius=parent.Radius??0;
        if(relative)return (long)Math.Round(Math.Max(distance*LightSecond,radius>0?radius*1.8:DefaultSemiMajorAxis));
        if(parent.Kind==NativeBodyKind.Star)
        {
            var value=Math.Abs(distance-from)*LightSecond;var floor=radius*1.5;
            return (long)Math.Round(value>floor?value:(radius>0?radius:DefaultSemiMajorAxis/1.8)*4.5);
        }
        return radius>0?(long)Math.Round(radius*1.8):DefaultSemiMajorAxis;
    }
}
