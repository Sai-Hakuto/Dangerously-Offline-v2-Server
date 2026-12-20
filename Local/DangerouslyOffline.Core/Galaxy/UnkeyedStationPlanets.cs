using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>The server switch <see cref="UnkeyedStationPlanets.Variable"/>: where the RPC67 orbital stations of a fallback-key system orbit
/// (only with <see cref="UnkeyedSurface.Variable"/> hide or remap).</summary>
public enum UnkeyedStationsMode
{
    /// <summary>Default: every station orbits the arrival star (<see cref="UnkeyedStations"/>, owner 2026-11-28).</summary>
    Star,
    /// <summary>Owner 2026-11-29: a station orbits a planet the client generated (its learned tree), frozen once per system; without a
    /// suitable planet (or before the tree is learned) the star orbit.</summary>
    Planet,
}

/// <summary>
/// The planet orbits of a fallback-key system's RPC67 stations (owner rule 2026-11-29, plan 2026-11-29-edo-unkeyed-stations-near-planets.md):
/// orbital stations always exist and orbit the planets the CLIENT generates from the fallback key; only without a suitable client planet they keep
/// the star orbit. The client's planets are known only from its journal Scans (GalaxyStore.Ingest, the learned ClientBodyMap: radius, mass,
/// orbit, rings, parents). EDO_HONK_TREE gives ids and kinds only and is not used. The assignment is frozen once per system (the first
/// count-complete learned tree) and persisted (<see cref="FileName"/> in the galaxy discoveries directory, format <see cref="Format"/>), so a
/// station never moves when the tree grows or is re-learned and every commander sees the same orbit. Thread-safe; written with a temporary file
/// and an atomic replace. A write failure is logged and the memory state serves (the assignment is deterministic for the same inputs).
/// </summary>
public sealed class UnkeyedStationPlanets
{
    public const string Variable="EDO_UNKEYED_STATIONS",FileName="unkeyed-stations.json",Format="edo-unkeyed-stations/1";
    public const long MaximumBytes=16L<<20;
    public const int MaximumSystems=10_000,MaximumPlanets=64,MaximumMarkets=256;

    /// <summary>A planet of the frozen set: client body id, the station orbit bounds around it (metres), its distance from arrival (ls) and its
    /// radius (metres: serving checks the current tree still has this very body at the id, ClientBodyMap.PoseRadiusTolerance).</summary>
    public sealed record Planet(uint Id,double Inner,double Outer,double Distance,double Radius);
    /// <summary>A frozen station: its planet (null: the star orbit, for good), orbit around it (metres) and the planet's distance from arrival (ls).</summary>
    public readonly record struct Assignment(uint? Body,double Orbit,double Distance);
    /// <summary>One system's frozen record as served: freeze time (unix seconds), the client tree fingerprint, the planets and the stations.</summary>
    public sealed record View(long Frozen,string Fingerprint,IReadOnlyList<Planet> Planets,IReadOnlyDictionary<ulong,Assignment> Stations);

    private sealed class SystemRecord
    {
        public long Frozen;
        public string Fingerprint="";
        public List<Planet> Planets{get;}=[];
        public Dictionary<ulong,Assignment> Stations{get;}=[];
    }

    private readonly object gate=new();
    private readonly string? path;
    private Dictionary<ulong,SystemRecord>? systems;
    private readonly Dictionary<ulong,View> views=[];
    private bool fullReported;
    /// <summary>Bumped on every change (the galaxy store's placement memo includes it).</summary>
    public long Version=>Interlocked.Read(ref version);
    private long version;

    /// <param name="directory">The galaxy discoveries directory; null keeps the state in memory only.</param>
    public UnkeyedStationPlanets(string? directory){path=directory is null?null:Path.Combine(directory,FileName);}

    /// <summary>"planet" (case-insensitive) = <see cref="UnkeyedStationsMode.Planet"/>; absent, empty or "star" = star; another value is star and reported.</summary>
    public static UnkeyedStationsMode Parse(string? value)
    {
        switch(value?.Trim().ToLowerInvariant())
        {
            case "planet":return UnkeyedStationsMode.Planet;
            case null or "" or "star":return UnkeyedStationsMode.Star;
            default:
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.mode",Variable+" is neither star nor planet; star is used.",
                    new Dictionary<string,string?>{["value"]=value});
                return UnkeyedStationsMode.Star;
        }
    }

    /// <summary>
    /// Reads the file now (host start), so the replication path never reads it first; a transient read failure is retried
    /// <paramref name="attempts"/> times, <paramref name="pause"/> apart (default 250 ms). Returns <see cref="Loaded"/>. While the file is unread, the
    /// RPC67 answer of a learned fallback-key system is not memoised (ClientTreePostGeneration), and every later freeze reads it again.
    /// </summary>
    public bool Preload(int attempts=3,TimeSpan? pause=null)
    {
        for(var attempt=0;;attempt++)
        {
            lock(gate)Load();
            if(Loaded||attempt+1>=Math.Max(1,attempts))return Loaded;
            Thread.Sleep(pause??TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>True once the file was read (or found absent, or set aside as invalid): <see cref="Find"/> then tells the whole truth. False after
    /// a transient read failure: a frozen record may exist that <see cref="Find"/> cannot see yet.</summary>
    public bool Loaded=>Volatile.Read(ref systems) is not null;

    /// <summary>The frozen record of a system, null when none. Memory only, never a file read (the replication path: RPC67): null until the
    /// file was read (<see cref="Preload"/> at host start, or the first <see cref="Freeze"/>).</summary>
    public View? Find(ulong system)
    {
        lock(gate)
        {
            if(views.TryGetValue(system,out var known))return known;
            if(systems?.GetValueOrDefault(system) is not {} record)return null;
            return views[system]=ViewOf(record);
        }
    }
    private static View ViewOf(SystemRecord record)=>new(record.Frozen,record.Fingerprint,record.Planets.ToArray(),new Dictionary<ulong,Assignment>(record.Stations));

    /// <summary>
    /// Freezes the system on its first call (<paramref name="candidates"/> from <see cref="Candidates"/>, possibly none: every market then stays on
    /// the star for good) and assigns every market of <paramref name="markets"/> without an assignment (<see cref="Assign"/>; earlier ones never
    /// move). A later call with another <paramref name="fingerprint"/> only fills new markets on the frozen planets. Returns the record as served,
    /// null when the store is full.
    /// </summary>
    public View? Freeze(ulong system,string fingerprint,long now,IReadOnlyList<Planet> candidates,IReadOnlyCollection<ulong> markets)
    {
        (byte[] Bytes,long Sequence)? write=null;
        var view=Locked(ref write);
        // Outside the gate: the serialised state of this change (or nothing), so Find (the RPC67 path) never waits for the disk.
        if(write is var (bytes,sequence))Save(bytes,sequence);
        return view;

        View? Locked(ref (byte[] Bytes,long Sequence)? write)
        {
        lock(gate)
        {
            var all=Load();
            // A transient read failure (Load did not keep a state): nothing is frozen now, so no record is built over an unread file.
            if(systems is null)return null;
            var changed=false;
            if(!all.TryGetValue(system,out var record))
            {
                if(all.Count>=MaximumSystems)
                {
                    if(!fullReported)
                    {
                        fullReported=true;
                        OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.full",
                            "The fallback-key station store is full; further systems keep their stations at the star orbit.",
                            new Dictionary<string,string?>{["systems"]=MaximumSystems.ToString(CultureInfo.InvariantCulture)});
                    }
                    return null;
                }
                all[system]=record=new SystemRecord{Frozen=Math.Max(1,now),Fingerprint=fingerprint};
                record.Planets.AddRange(candidates.Take(MaximumPlanets));
                changed=true;
            }
            var open=markets.Where(m=>m>0&&!record.Stations.ContainsKey(m)).Distinct().Order().Take(Math.Max(0,MaximumMarkets-record.Stations.Count)).ToArray();
            if(open.Length>0)
            {
                foreach(var (market,assignment) in Assign(record.Planets,record.Stations,open))record.Stations[market]=assignment;
                changed=true;
            }
            if(changed)
            {
                views.Remove(system);
                Interlocked.Increment(ref version);
                // Serialised under the gate (a consistent state, its sequence number); written after the gate is released.
                if(path is not null)write=(Serialize(systems),++writeSequence);
                OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.unkeyed.stations.frozen",
                    "A fallback-key system's orbital stations were assigned to the client's planets (frozen; earlier stations never move).",
                    new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["planets"]=record.Planets.Count.ToString(CultureInfo.InvariantCulture),
                        ["stations"]=record.Stations.Count.ToString(CultureInfo.InvariantCulture),["onPlanets"]=record.Stations.Values.Count(a=>a.Body is not null).ToString(CultureInfo.InvariantCulture),
                        ["new"]=open.Length.ToString(CultureInfo.InvariantCulture),["fingerprint"]=fingerprint,["label"]="POLICY"});
            }
            return views[system]=ViewOf(record);
        }
        }
    }
    private long writeSequence;

    // ---------------------------------------------------------------- picker (pure)

    /// <summary>Carriers, resettoorbit and taxi poses sit up to this far from a station's own frame (metres; NativeCarrierVendor.BodyDistanceMax).</summary>
    public const double CarrierBand=2e7;
    /// <summary>Margin past every clearance (metres), POLICY.</summary>
    public const double Margin=5e6;
    /// <summary>Radial step between two stations of one planet (metres): two carrier bands and the margin, POLICY.</summary>
    public const double SlotSpacing=2*CarrierBand+Margin;
    /// <summary>The client culls an object inside 1.2 radii (NativeCarrierVendor.ClientCullFactor); clearances use the carrier floor factor 1.6.</summary>
    public const double ClearFactor=1.6;
    /// <summary>At most this many stations per planet, POLICY.</summary>
    public const int MaximumPerPlanet=3;
    private const double EarthMass=5.9722e24,SolarMass=1.98847e30;

    /// <summary>
    /// The planets of a client tree (journal Scans of the learned tree) a station may orbit, ordered by distance from arrival then id (POLICY:
    /// unknown data excludes a planet, never a guess). A candidate is a Planet whose Parents[0] is a star the client scanned with a StellarMass (no
    /// moon, no binary-planet or circumbinary orbit), with radius, MassEM, SemiMajorAxis and DistanceFromArrivalLS known; every body that names it
    /// in its Parents chain must be its direct moon with a known SemiMajorAxis. Bounds (metres, clear = max(radius, outer ring edge)): inner =
    /// max(2 r, 1.6 clear + <see cref="CarrierBand"/>, clear + <see cref="CarrierBand"/> + <see cref="Margin"/>): a carrier posed anywhere in its band stays
    /// outside the planet's cull radius and its rings; outer = min(Hill radius / 3 at periapsis, per moon min(q / 2, q - 1.6 clear_moon -
    /// <see cref="CarrierBand"/> - <see cref="Margin"/>)) with q the moon's periapsis: well inside the planet's own space and never on a moon's path.
    /// </summary>
    public static IReadOnlyList<Planet> Candidates(IReadOnlyList<GalaxyBody> client)
    {
        var byId=new Dictionary<uint,GalaxyBody>();
        foreach(var body in client)byId.TryAdd(body.BodyId,body);
        var result=new List<Planet>();
        foreach(var planet in byId.Values)
        {
            if(planet.Kind!=NativeBodyKind.Planet||planet.Parents is not {Count:>0} parents||parents[0].Kind!="Star")continue;
            if(!byId.TryGetValue(parents[0].BodyId,out var star)||star.Kind!=NativeBodyKind.Star||Positive(star.StellarMass) is not {} starMass)continue;
            if(Positive(planet.Radius) is not {} radius||Positive(planet.MassEM) is not {} mass||Positive(planet.SemiMajorAxis) is not {} axis
                ||planet.DistanceFromArrivalLS is not {} distance||!double.IsFinite(distance)||distance<0)continue;
            var eccentricity=Eccentricity(planet.Eccentricity);
            var clear=Math.Max(radius,RingOuter(planet)??0);
            var inner=Math.Max(2*radius,Math.Max(ClearFactor*clear+CarrierBand,clear+CarrierBand+Margin));
            var hill=axis*(1-eccentricity)*Math.Cbrt(mass*EarthMass/(3*starMass*SolarMass));
            var outer=hill/3;
            var usable=true;
            foreach(var other in byId.Values)
            {
                if(other.BodyId==planet.BodyId||other.Parents is not {Count:>0} chain||!chain.Any(p=>p.BodyId==planet.BodyId&&p.Kind=="Planet"))continue;
                // The planet's own ring (a ring Scan): its radii are in the planet's Rings (clear above).
                if(other.Kind==NativeBodyKind.Other&&other.BodyType is null or "Ring" or "PlanetaryRing"&&other.BodyName?.EndsWith(" Ring",StringComparison.Ordinal)==true)continue;
                // A body under this planet: only a direct moon with a known orbit is understood (a moon pair's barycentre has no Scan orbit).
                if(chain[0].Kind!="Planet"||chain[0].BodyId!=planet.BodyId||Positive(other.SemiMajorAxis) is not {} moonAxis){usable=false;break;}
                var periapsis=moonAxis*(1-Eccentricity(other.Eccentricity));
                var moonClear=Math.Max(Positive(other.Radius)??0,RingOuter(other)??0);
                outer=Math.Min(outer,Math.Min(periapsis/2,periapsis-ClearFactor*moonClear-CarrierBand-Margin));
            }
            if(!usable||!double.IsFinite(inner)||!double.IsFinite(outer))continue;
            // The stored bounds are whole metres; the check is made on them (ParseFile requires outer >= inner, else the file is set aside).
            var storedInner=Math.Round(inner);var storedOuter=Math.Floor(outer);
            if(storedOuter<storedInner)continue;
            result.Add(new(planet.BodyId,storedInner,storedOuter,Math.Round(distance,6),radius));
        }
        return result.OrderBy(p=>p.Distance).ThenBy(p=>p.Id).ToArray();
    }

    /// <summary>
    /// The assignment of <paramref name="markets"/> (ascending) to <paramref name="planets"/> (in their order) next to the <paramref name="existing"/>
    /// ones (never moved): each market takes the planet with the fewest stations (ties: the planet order), on its next free slot k (orbit = inner +
    /// k x <see cref="SlotSpacing"/>, at most outer and <see cref="MaximumPerPlanet"/>); with no slot left anywhere: the star (Body null) for good.
    /// Deterministic: the same planets and markets give the same result.
    /// </summary>
    public static IReadOnlyDictionary<ulong,Assignment> Assign(IReadOnlyList<Planet> planets,IReadOnlyDictionary<ulong,Assignment> existing,IReadOnlyList<ulong> markets)
    {
        var used=planets.ToDictionary(p=>p.Id,p=>existing.Values.Where(a=>a.Body==p.Id).Select(a=>a.Orbit).ToList());
        var result=new Dictionary<ulong,Assignment>();
        foreach(var market in markets.Distinct().Order())
        {
            Assignment? picked=null;
            foreach(var planet in planets.Select((p,i)=>(Planet:p,Order:i)).OrderBy(p=>used[p.Planet.Id].Count).ThenBy(p=>p.Order).Select(p=>p.Planet))
            {
                var taken=used[planet.Id];
                if(taken.Count>=MaximumPerPlanet)continue;
                for(var k=0;k<MaximumPerPlanet;k++)
                {
                    var orbit=planet.Inner+k*SlotSpacing;
                    if(orbit>planet.Outer)break;
                    if(taken.Any(o=>Math.Abs(o-orbit)<SlotSpacing))continue;
                    picked=new Assignment(planet.Id,orbit,planet.Distance);taken.Add(orbit);
                    break;
                }
                if(picked is not null)break;
            }
            result[market]=picked??new Assignment(null,0,0);
        }
        return result;
    }

    private static double? Positive(double? value)=>value is {} v&&double.IsFinite(v)&&v>0?v:null;
    private static double Eccentricity(double? value)=>value is {} e&&double.IsFinite(e)&&e>=0&&e<1?e:0;
    private static double? RingOuter(GalaxyBody body)=>body.Rings?.Select(r=>r.OuterRad).Where(r=>r is {} v&&double.IsFinite(v)&&v>0).Max();

    // ---------------------------------------------------------------- file

    private Dictionary<ulong,SystemRecord> Load()
    {
        if(systems is not null)return systems;
        if(path is null||!File.Exists(path))return systems=[];
        byte[] bytes;
        try
        {
            if(new FileInfo(path).Length>MaximumBytes)throw new InvalidDataException("The unkeyed stations file exceeds its bound.");
            bytes=File.ReadAllBytes(path);
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            // Transient: an empty state for this call only, never cached and never written over the file; the next call reads again.
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.unreadable","The unkeyed stations file could not be read; it is read again at the next use.",exception:error);
            return [];
        }
        catch(InvalidDataException error){return SetAside(error);}
        try{systems=ParseFile(bytes);}
        catch(Exception error)when(error is InvalidDataException or JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {return SetAside(error);}
        return systems;
    }

    private Dictionary<ulong,SystemRecord> SetAside(Exception error)
    {
        systems=[];
        try{File.Move(path!,path+".invalid",true);}catch(Exception moveError)when(moveError is IOException or UnauthorizedAccessException){}
        OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.invalid","The unkeyed stations file is invalid; it was set aside and the state starts empty.",exception:error);
        return systems;
    }

    private static Dictionary<ulong,SystemRecord> ParseFile(byte[] bytes)
    {
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format
            ||!root.TryGetProperty("systems",out var list)||list.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("The unkeyed stations file has another format.");
        var result=new Dictionary<ulong,SystemRecord>();
        foreach(var entry in list.EnumerateObject())
        {
            if(result.Count>=MaximumSystems)throw new InvalidDataException("The unkeyed stations file lists too many systems.");
            var value=entry.Value;
            var record=new SystemRecord{Frozen=value.GetProperty("frozen").GetInt64(),Fingerprint=value.GetProperty("fingerprint").GetString()??""};
            foreach(var p in value.GetProperty("planets").EnumerateArray().Take(MaximumPlanets))
                record.Planets.Add(new(p.GetProperty("id").GetUInt32(),p.GetProperty("inner").GetDouble(),p.GetProperty("outer").GetDouble(),p.GetProperty("distance").GetDouble(),
                    p.GetProperty("radius").GetDouble()));
            foreach(var s in value.GetProperty("stations").EnumerateObject().Take(MaximumMarkets))
                record.Stations[ulong.Parse(s.Name,NumberStyles.None,CultureInfo.InvariantCulture)]=new(
                    s.Value.TryGetProperty("b",out var b)&&b.ValueKind==JsonValueKind.Number?b.GetUInt32():null,
                    s.Value.GetProperty("orbit").GetDouble(),s.Value.GetProperty("distance").GetDouble());
            if(record.Planets.Select(p=>p.Id).Distinct().Count()!=record.Planets.Count
                ||record.Planets.Any(p=>p.Id>GalaxyJson.MaximumBodyId||!(p.Inner>0)||!(p.Outer>=p.Inner)||!double.IsFinite(p.Outer)||!double.IsFinite(p.Distance)||p.Distance<0||!(p.Radius>0)||!double.IsFinite(p.Radius)))
                throw new InvalidDataException("The unkeyed stations file holds an invalid planet.");
            // A station names a frozen planet at a finite orbit inside its bounds; a star entry carries no planet.
            if(record.Stations.Values.Any(a=>a.Body is {} id&&(record.Planets.FirstOrDefault(p=>p.Id==id) is not {} planet||!(a.Orbit>=planet.Inner&&a.Orbit<=planet.Outer)
                ||!double.IsFinite(a.Distance))))
                throw new InvalidDataException("The unkeyed stations file holds an invalid station.");
            result[ulong.Parse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture)]=record;
        }
        return result;
    }

    private static byte[] Serialize(IReadOnlyDictionary<ulong,SystemRecord> all)
    {
        using var stream=new MemoryStream();
        using(var w=new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();w.WriteString("format",Format);w.WriteStartObject("systems");
            foreach(var (system,record) in all.OrderBy(p=>p.Key))
            {
                w.WriteStartObject(system.ToString(CultureInfo.InvariantCulture));
                w.WriteNumber("frozen",record.Frozen);w.WriteString("fingerprint",record.Fingerprint);
                w.WriteStartArray("planets");
                foreach(var p in record.Planets)
                {w.WriteStartObject();w.WriteNumber("id",p.Id);w.WriteNumber("inner",p.Inner);w.WriteNumber("outer",p.Outer);w.WriteNumber("distance",p.Distance);w.WriteNumber("radius",p.Radius);w.WriteEndObject();}
                w.WriteEndArray();
                w.WriteStartObject("stations");
                foreach(var (market,a) in record.Stations.OrderBy(p=>p.Key))
                {
                    w.WriteStartObject(market.ToString(CultureInfo.InvariantCulture));
                    if(a.Body is {} body)w.WriteNumber("b",body);
                    w.WriteNumber("orbit",a.Orbit);w.WriteNumber("distance",a.Distance);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndObject();w.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>Test seam: the file round trip (parse of a serialized state).</summary>
    internal static bool RoundTrips(byte[] bytes)=>Serialize(ParseFile(bytes)).AsSpan().SequenceEqual(bytes);

    /// <summary>Writes one serialised state (temporary file, then an atomic replace) outside the state gate. Writes are ordered by their sequence
    /// number: a state older than the one already written is skipped (every later state contains it). A failure is logged; memory keeps serving.</summary>
    private void Save(byte[] bytes,long sequence)
    {
        if(path is null)return;
        lock(writeGate)
        {
            if(sequence<=writtenSequence)return;
            var temporary=path+".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(temporary,bytes);
                File.Move(temporary,path,true);
                writtenSequence=sequence;
            }
            catch(Exception error)when(error is UnauthorizedAccessException or IOException)
            {
                try{if(File.Exists(temporary))File.Delete(temporary);}catch(Exception cleanup)when(cleanup is IOException or UnauthorizedAccessException){}
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.write-failed","The unkeyed stations file could not be written; the state serves from memory.",exception:error);
            }
        }
    }
    private readonly object writeGate=new();
    private long writtenSequence;
}
