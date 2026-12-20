using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>
/// RPC67 orbital stations of a fallback-key system under the fallback-key rule (<see cref="UnkeyedSurface.Variable"/> hide or remap).
/// <para>EVIDENCE (TEST 2026-11-28, Praea Euq PY-Y b1-0, 672029025809): the generated text parents Oliver Prospect (Dodec, market 4392188675) to pack
/// body 7 "... 3" (a 1,189 km planet) at SemiMajorAxis 2,139,927 m (1.8 radii of that body, build_postgen_overrides.py). The client's own tree has
/// a 39,689 km gas giant "... 3" at index 27 and a belt cluster at 7, so the rebase (name match, ClientTreePostGeneration) put the station 2,140 km
/// from the centre of the gas giant, and the 1:1 text (tree not known) names the belt cluster.</para>
/// <para>The arrival star is the one body both trees share: EVIDENCE (TEST client trees 2026-11-28, 11 of 11 fallback-key systems the body pack
/// knows) its index, type, luminosity class and radius (within 0.1 %) are the pack's; companions mostly too (one distant Y dwarf differed). So
/// every station entry is re-parented to the arrival star (POLICY, owner 2026-11-28: star-relative, distance by the star's type) at the station's
/// pack distance from arrival, never nearer than the nav beacon rule allows for that star class (<see cref="SystemPoi.BeaconRuleOf"/>): past the
/// far end of the class's beacon band (<see cref="BandEnd"/>) times <see cref="StandOffMin"/>-<see cref="StandOffMax"/> (per market, so a station
/// never sits at the beacon's distance). A close binary takes twice the beacon's barycentre distance (which clears both stars,
/// <see cref="SystemPoi.BeaconPlacementOf"/>), still around the arrival star (a barycentre index is not verified in the client tree). A distance
/// that would pass another pack star closer than its own band end is pushed past it. Without star facts (the pack shard not cached on the
/// replication path, or no arrival star in the pack) the anchor is body 0, the tree's root, at <see cref="ColdOrbit"/> or more.</para>
/// <para>Placeholders, IDs and BodyAddr follow the frame exactly as before (the station's own index is a docked ship's frame, NativeStationBodies):
/// only ParentBodyIndex and SemiMajorAxis change.</para>
/// <para>EDO_UNKEYED_STATIONS=planet (owner 2026-11-29, <see cref="UnkeyedStationPlanets"/>): in a learned client frame a station with a frozen
/// client-planet assignment orbits that planet instead (the same two members change); every other station keeps the star orbit above.</para>
/// </summary>
public static class UnkeyedStations
{
    /// <summary>Stand-off factor band past the beacon band's far end (POLICY).</summary>
    public const double StandOffMin=1.2,StandOffMax=1.6;
    /// <summary>The minimum orbit without star facts (metres): past any close binary's beacon (18 ls separation x 2.95), POLICY.</summary>
    public const double ColdOrbit=SystemPoi.CloseBinaryMaxSeparation*SystemPoi.BinaryRatioMax;
    /// <summary>The radius a station's own frame stands for in carrier poses (metres): the entries' StationRadius (3,000 m), so a carrier is posed
    /// 3,000-20,000 km from the station (NativeCarrierVendor.BodyPose band; the floor r + 3e6 m decides), POLICY.</summary>
    public const double CarrierRadius=3000;

    /// <summary>One served station entry: its own index (frame), orbit around its parent (metres), whether the answer is in a learned client frame,
    /// whether it is the cold orbit. <paramref name="Distance"/>: the distance from arrival (ls) of the client planet it orbits
    /// (<see cref="UnkeyedStationPlanets"/>), null for the star orbit (the orbit is the distance). <paramref name="Planet"/>: the freeze time of that
    /// planet assignment (unix seconds), 0 for the star orbit.</summary>
    public sealed record Served(uint Frame,double Orbit,bool Learned,bool Cold,double? Distance=null,long Planet=0);

    /// <summary>The station entries of a served text by market id (entries without a market id, index or orbit are left out).
    /// <paramref name="planets"/>: the frozen planet assignments the text was built with (null: none); an entry parented to its assigned planet
    /// serves that planet's distance.</summary>
    public static IReadOnlyDictionary<ulong,Served> ServedStations(byte[] text,bool learned,bool cold,UnkeyedStationPlanets.View? planets=null)
    {
        var result=new Dictionary<ulong,Served>();
        if(JsonNode.Parse(text) is not JsonArray entries)return result;
        foreach(var entry in entries.OfType<JsonObject>())
            if(Number(entry["MarketID"]) is {} market&&market>0&&Number(entry["ID"]) is {} id&&id is >0 and <=GalaxyJson.MaximumBodyId
                &&Number(entry["SemiMajorAxis"]) is {} orbit&&orbit>0)
            {
                UnkeyedStationPlanets.Assignment? planet=planets is not null&&planets.Stations.TryGetValue((ulong)market,out var assigned)&&assigned.Body is {} body
                    &&Number(entry["ParentBodyIndex"])==body?assigned:null;
                result.TryAdd((ulong)market,new((uint)id,orbit,learned,cold,planet?.Distance,planet is null?0:planets!.Frozen));
            }
        return result;
    }

    /// <summary>The body every station orbits. <paramref name="Known"/> false: no star facts (body 0, <see cref="ColdOrbit"/>).
    /// <paramref name="Minimum"/>: the far end of the beacon band for this star (metres, before the per-market stand-off factor).</summary>
    public sealed record Anchor(uint Body,BeaconStarClass Class,double? Radius,double Minimum,bool Known,string Basis);

    /// <summary>The facts one system's answer is built from. <paramref name="Settled"/> false: built without the pack (cold cache): never memoised.
    /// <paramref name="Distances"/>: pack planets' distance from arrival (ls) by pack index, the anchor star at 0. <paramref name="Stars"/>: the other
    /// pack stars (distance from arrival in ls, clearance in metres).</summary>
    public sealed record Facts(bool Settled,Anchor Anchor,IReadOnlyDictionary<uint,double> Distances,IReadOnlyList<(double Distance,double Clearance)> Stars);

    /// <summary>The facts from the dump bodies (body pack; null: not known) and the client's own arrival star (a learned tree; null: not known).</summary>
    public static Facts FactsOf(ulong address,IReadOnlyList<GalaxyBody>? dump,GalaxyBody? clientStar,bool settled)
    {
        var anchor=AnchorOf(address,dump,clientStar);
        var distances=new Dictionary<uint,double>();
        foreach(var body in dump??[])
        {
            // Planets and other stars (a companion parent: its distance, then the push past that star below).
            if(body.Kind is NativeBodyKind.Planet or NativeBodyKind.Star&&body.BodyId!=anchor.Body&&body.DistanceFromArrivalLS is {} d&&double.IsFinite(d)&&d>0)
                distances.TryAdd(body.BodyId,d);
            else if(anchor.Known&&body.Kind==NativeBodyKind.Star&&body.BodyId==anchor.Body)distances.TryAdd(body.BodyId,0);
        }
        var stars=(dump??[]).Where(b=>b.Kind==NativeBodyKind.Star&&b.BodyId!=anchor.Body&&b.DistanceFromArrivalLS is {} d&&double.IsFinite(d)&&d>0)
            .Select(b=>(Distance:b.DistanceFromArrivalLS!.Value,Clearance:BandEnd(SystemPoi.BeaconRuleOf(SystemPoi.ClassOf(b.StarType,b.Luminosity)),Valid(b.Radius))*StandOffMax))
            .OrderBy(s=>s.Distance).ToArray();
        return new(settled,anchor,distances,stars);
    }

    /// <summary>The arrival star (pack DistanceFromArrivalLS 0, lowest index; the client's own arrival star when a learned tree has it at another
    /// index) and its beacon-rule minimum; body 0 and unknown when neither is known.</summary>
    public static Anchor AnchorOf(ulong address,IReadOnlyList<GalaxyBody>? dump,GalaxyBody? clientStar)
    {
        var arrival=dump?.Where(b=>b.Kind==NativeBodyKind.Star&&b.DistanceFromArrivalLS==0).OrderBy(b=>b.BodyId).FirstOrDefault();
        IReadOnlyList<GalaxyBody>? source=dump;
        if(clientStar is {} client&&(arrival is null||arrival.BodyId!=client.BodyId))
        {
            arrival=client with{BodyType="Star",DistanceFromArrivalLS=0,Parents=null,
                Luminosity=client.Luminosity??(arrival is not null&&arrival.StarType==client.StarType?arrival.Luminosity:null)};
            source=[arrival];
        }
        if(arrival is null)return new(0,BeaconStarClass.Unknown,null,ColdOrbit,false,"no star facts");
        var placement=SystemPoi.BeaconPlacementOf(address,arrival.BodyId,source,trustedTree:true);
        var radius=Valid(arrival.Radius);
        // A close binary: the beacon's barycentre distance clears both stars; twice it, measured from the arrival star, still does (the beacon
        // distance is at least 2.25 pair separations).
        var minimum=placement.Barycentre?2*placement.Distance:Math.Max(BandEnd(SystemPoi.BeaconRuleOf(placement.Class),radius),placement.Distance);
        return new(arrival.BodyId,placement.Class,radius,minimum,true,placement.Barycentre?"close binary":placement.Basis);
    }

    /// <summary>The far end of a star's beacon band (metres): RatioMax radii, else (no radius, or an absolute class) AbsoluteMax; a class whose floor
    /// is an absolute stand-off (white dwarfs, Wolf-Rayet, neutron stars, black holes) at least AbsoluteMax; never below the beacon minimum.</summary>
    internal static double BandEnd(BeaconRule rule,double? radius)
    {
        var end=rule.RatioMax>0&&radius is {} r?rule.RatioMax*r:rule.AbsoluteMax;
        if(rule.Floor>SystemPoi.BeaconFloor)end=Math.Max(end,rule.AbsoluteMax);
        return Math.Max(end,SystemPoi.BeaconMinimum(rule,radius));
    }
    private static double? Valid(double? radius)=>radius is {} r&&double.IsFinite(r)&&r>0?r:null;

    /// <summary>The station's orbit around the anchor (metres): its distance from arrival when known, never below the anchor's minimum times the
    /// per-market stand-off factor, pushed past another star it would pass closer than that star's clearance.</summary>
    public static double Orbit(ulong market,Facts facts,double? distanceLs)
    {
        var u=(BodySiteFields.Mix(market^0x5354_4154_494F_4EUL)>>11)/(double)(1UL<<53);
        var minimum=facts.Anchor.Minimum*(StandOffMin+u*(StandOffMax-StandOffMin));
        if(!facts.Anchor.Known)minimum=Math.Max(minimum,ColdOrbit);
        var orbit=Math.Max(distanceLs is {} d&&double.IsFinite(d)&&d>0?d*SystemPoi.LightSecond:0,minimum);
        foreach(var (distance,clearance) in facts.Stars)
        {
            var at=distance*SystemPoi.LightSecond;
            if(Math.Abs(orbit-at)<clearance)orbit=at+clearance;
        }
        return Math.Round(orbit);
    }

    /// <summary>
    /// The generated text with every station entry re-parented to the anchor at <see cref="Orbit"/> (the station's distance: its pack parent's
    /// distance from arrival, the original SemiMajorAxis for an arrival-star parent, else unknown). <paramref name="newBase"/>: the learned client
    /// frame's placeholder base (client max + 1), null to keep every ID and BodyAddr. With a base the indices are exactly those of
    /// ClientTreePostGeneration.Rebase for the same text: placeholders from the base, then the entries Rebase keeps (<paramref name="rebaseKeeps"/>:
    /// their parent maps into the client tree) in order; the entries Rebase drops are kept here (they no longer need a mapped parent) after them,
    /// so the kept stations' indices (docked frames) do not move; an index past 511 drops the entry; no placeholders: no renumbering (Rebase keeps
    /// that text); placeholders past 511: null (Rebase answers nothing). Null also when the text is not an array or no entry fits the bound.
    /// <paramref name="stations"/>: stations re-parented.
    /// </summary>
    /// <param name="marketDistance">The station's distance from arrival (ls) by market id when the caller knows it (a colony port's own
    /// distance; its text names a client-frame parent), else null: the pack parent's distance.</param>
    /// <param name="planet">A market's frozen client planet and orbit (<see cref="UnkeyedStationPlanets"/>, only in a learned client frame), else
    /// null: the star orbit.</param>
    public static byte[]? Rewrite(byte[] text,ulong key,long? newBase,Facts facts,out int stations,Func<long,bool>? rebaseKeeps=null,Func<ulong,double?>? marketDistance=null,
        Func<ulong,(uint Body,double Orbit)?>? planet=null)=>Rewrite(text,key,newBase,facts,out stations,out _,rebaseKeeps,marketDistance,planet);

    /// <summary>As the overload above; <paramref name="planets"/> counts the entries placed on their frozen planet.</summary>
    public static byte[]? Rewrite(byte[] text,ulong key,long? newBase,Facts facts,out int stations,out int planets,Func<long,bool>? rebaseKeeps,Func<ulong,double?>? marketDistance,
        Func<ulong,(uint Body,double Orbit)?>? planet)
    {
        stations=0;planets=0;
        if(JsonNode.Parse(text) is not JsonArray entries)return null;
        var placeholders=entries.OfType<JsonObject>().Where(e=>Text(e["Type"])=="Placeholder").ToArray();
        var others=entries.OfType<JsonObject>().Where(e=>Text(e["Type"])!="Placeholder").ToArray();
        if(placeholders.Length==0)newBase=null;
        if(newBase is {} start&&start+placeholders.Length>GalaxyJson.MaximumBodyId+1)return null;
        var output=new JsonArray();
        for(var i=0;i<placeholders.Length;i++)
        {
            var entry=(JsonObject)placeholders[i].DeepClone();
            if(newBase is {} b){entry["BodyAddr"]=((ulong)(b+i)<<55)|key;entry["ID"]=b+i;}
            output.Add(entry);
        }
        bool Kept(JsonObject entry)=>Number(entry["ParentBodyIndex"]) is {} parent&&parent is >=0 and <=GalaxyJson.MaximumBodyId&&(rebaseKeeps?.Invoke(parent)??true);
        var ordered=newBase is null?others:others.Where(Kept).Concat(others.Where(e=>!Kept(e))).ToArray();
        var index=newBase+placeholders.Length;
        var counted=new List<bool>();var onPlanet=new List<bool>();
        foreach(var station in ordered)
        {
            if(index is >GalaxyJson.MaximumBodyId)break;
            var entry=(JsonObject)station.DeepClone();
            var moved=false;var orbitsPlanet=false;
            if(Number(entry["MarketID"]) is {} marketId&&marketId>0&&planet?.Invoke((ulong)marketId) is {} own)
            {
                // The frozen client planet (UnkeyedStationPlanets): only the parent and the orbit change, as under the star rule.
                entry["ParentBodyIndex"]=own.Body;
                entry["SemiMajorAxis"]=(long)Math.Round(own.Orbit);
                moved=true;orbitsPlanet=true;
            }
            else if(Number(entry["MarketID"]) is {} market&&market>0)
            {
                double? distance=marketDistance?.Invoke((ulong)market) is {} given&&double.IsFinite(given)&&given>0?given:null;
                if(distance is null&&Number(entry["ParentBodyIndex"]) is {} parent&&parent is >=0 and <=GalaxyJson.MaximumBodyId&&facts.Distances.TryGetValue((uint)parent,out var at))
                    distance=at>0?at:Number(entry["SemiMajorAxis"]) is {} sma&&sma>0?sma/SystemPoi.LightSecond:null;
                entry["ParentBodyIndex"]=facts.Anchor.Body;
                entry["SemiMajorAxis"]=(long)Orbit((ulong)market,facts,distance);
                moved=true;
            }
            if(index is {} next){entry["BodyAddr"]=((ulong)next<<55)|key;entry["ID"]=next;index++;}
            output.Add(entry);counted.Add(moved);onPlanet.Add(orbitsPlanet);
        }
        while(true)
        {
            var bytes=Encoding.UTF8.GetBytes(output.ToJsonString(Options));
            if(bytes.Length<=EdServerStellarForgeMessageCodec.MaximumCatalogueTextBytes)
            {
                stations=counted.Count(m=>m);planets=onPlanet.Count(m=>m);
                return output.Count>placeholders.Length?bytes:null;
            }
            if(output.Count<=placeholders.Length)return null;
            output.RemoveAt(output.Count-1);counted.RemoveAt(counted.Count-1);onPlanet.RemoveAt(onPlanet.Count-1);
        }
    }
    private static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
    private static long? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number
        &&long.TryParse(value.ToJsonString(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var n)?n:null;
}
