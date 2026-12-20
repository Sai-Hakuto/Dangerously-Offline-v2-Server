using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

/// <summary>
/// RPC67 generated override texts in the client's own body frame (GALAXY-STORE.md section 11, POSTGEN-OVERRIDES.md). The generated pack places
/// ten Placeholder bodies at "highest Spansh body id + 1" and parents stations by Spansh index; in a system whose client tree contradicts the
/// dump (EVIDENCE: Leesti's client tree ends at 41, Spansh's at 22) both are wrong. Rules (POLICY):
/// - captured texts are official wire bytes and stay verbatim; 1:1 systems keep the generated text;
/// - Mapped: placeholder base = client max natural body index + 1 (stations excluded: George Lucas = 47 is a station index), station ID/BodyAddr
///   renumbered after the placeholders like the generator does, ParentBodyIndex mapped (name, class/distance, nearest star or planet); a station
///   whose parent cannot be mapped or whose index would exceed 511 is dropped;
/// - Partial / Withheld / a provisional Mapped tree (not learned yet: the client max index and the station parents would be guesses;
///   development: Partial is the default for a hand-authored system until its tree is complete): the empty answer.
/// The mapping comes from <see cref="GalaxyStore.PostGenerationMap"/>: the kept one (computed at store start, after journal uploads and by
/// starsystem documents), else computed from the body pack on the spot, so a route's RPC66 burst before any document is answered in the right
/// frame. POSTGEN-KEY-POLICY.md: a key's answer must not change within a native cache lifetime, so the first answer per key is
/// memoised for the process, keyed by the body frame it was computed in (<see cref="Frame"/>: dump, withheld, or mapped in epoch n). When the
/// system's frame changes (a later contradiction makes a 1:1 or withheld system Mapped, or a re-learn starts a new epoch) the memo is dropped
/// and the key answered in the new frame; new scans within one frame never change a memoised answer.
/// </summary>
internal sealed class ClientTreePostGeneration
{
    private const int Placeholders=10;
    private readonly Func<ulong,PostGenerationOverride?> inner;
    private readonly Func<ulong,(ClientBodyMap? Map,bool Settled)> maps;
    private readonly ConcurrentDictionary<ulong,(PostGenerationOverride? Value,string? Frame)> answered=new();
    private static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    private readonly Func<ulong,UnkeyedStations.Facts?>? unkeyed;
    private readonly ConcurrentDictionary<ulong,string> unkeyedLogged=new();
    private readonly ConcurrentDictionary<ulong,byte> unkeyedUnread=new();

    /// <param name="unkeyed">The fallback-key rule's station facts (<see cref="GalaxyStore.UnkeyedStationFacts"/>; null for a system the rule does
    /// not cover): such a system's generated stations orbit its arrival star (<see cref="UnkeyedStations"/>) in every frame. Null: as before.</param>
    /// <param name="planets">EDO_UNKEYED_STATIONS=planet: the frozen client-planet assignments of a fallback-key system
    /// (<see cref="GalaxyStore.UnkeyedStationPlanetsOf"/>, memory only); in a learned client frame a frozen station orbits its planet. Null: the star.</param>
    /// <param name="planetsReady">False while the freeze file is unread (<see cref="GalaxyStore.UnkeyedStationPlanetsReady"/>: a transient read
    /// failure at start): a learned fallback-key system's answer (the star orbit, maybe frozen on a planet in the unread file) is then not
    /// memoised, so it never sticks for the process while another process (or this one after the read) serves the planet. Null: always ready.</param>
    internal ClientTreePostGeneration(Func<ulong,PostGenerationOverride?> inner,Func<ulong,(ClientBodyMap? Map,bool Settled)> maps,Func<ulong,UnkeyedStations.Facts?>? unkeyed=null,
        Func<ulong,UnkeyedStationPlanets.View?>? planets=null,Func<bool>? planetsReady=null)
    {this.inner=inner;this.maps=maps;this.unkeyed=unkeyed;this.planets=planets;this.planetsReady=planetsReady;}
    private readonly Func<ulong,UnkeyedStationPlanets.View?>? planets;
    private readonly Func<bool>? planetsReady;
    internal ClientTreePostGeneration(Func<ulong,PostGenerationOverride?> inner,Func<ulong,ClientBodyMap?> maps):this(inner,key=>(maps(key),true)){}

    /// <summary>The answer for a key, memoised once settled, per body frame (<see cref="Frame"/>). Unsettled (first run, the hand-authored index
    /// not built yet and the system not known otherwise): the generated text, not memoised, so the index can still withhold the key later.
    /// Captured texts and keys without a generated text do not depend on the frame (memoised for good).</summary>
    internal PostGenerationOverride? Find(ulong key)
    {
        if(answered.TryGetValue(key,out var known))
        {
            if(known.Frame is null)return known.Value;
            var (current,settled)=Lookup(key);
            var facts=Unkeyed(key);
            var now=FrameOf(current,facts,Planets(key,current,facts));
            if(!settled||now==known.Frame)return known.Value;
            answered.TryRemove(key,out _);
            OfflineDiagnostics.Current?.Write("info","protocol.stellarforge","postgen.clienttree.reframed",
                "A system's body frame changed since its generated overrides were answered; the key is answered again in the new frame.",
                new Dictionary<string,string?>{["system"]=key.ToString(CultureInfo.InvariantCulture),["from"]=known.Frame,["to"]=now});
        }
        var (value,frame,isSettled)=Compute(key);
        return isSettled?answered.GetOrAdd(key,(value,frame)).Value:value;
    }

    /// <summary>
    /// The stations of a fallback-key system as its RPC67 answer serves them now (the HTTP path: carrier and taxi frames, the document's distance):
    /// market -> the entry's own index (the station's frame, the station at its origin), its orbit around the anchor and whether the answer is in a
    /// learned client frame (base client max + 1, the colony-port shape whose index the client reported back, EVIDENCE TEST 2026-11-16) and
    /// whether it is the cold orbit. Empty when the rule does not cover the system or there is no generated text. Never throws for data faults.
    /// </summary>
    internal IReadOnlyDictionary<ulong,UnkeyedStations.Served> Stations(ulong key)
    {
        var facts=Unkeyed(key);
        if(facts is null)return Empty;
        PostGenerationOverride? answer;
        try{answer=Find(key);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException){return Empty;}
        if(answer is null||answer.Source!="generated+unkeyed")return Empty;
        var map=Lookup(key).Map;var view=Planets(key,map,facts);
        var learned=FrameOf(map,facts,view).StartsWith("unkeyed/mapped/",StringComparison.Ordinal);
        var cold=!answered.ContainsKey(key);
        if(parsed.TryGetValue(key,out var known)&&ReferenceEquals(known.Text,answer.Text)&&known.Learned==learned&&known.Cold==cold)return known.Stations;
        var stations=UnkeyedStations.ServedStations(answer.Text,learned,cold,view);
        parsed[key]=(answer.Text,learned,cold,stations);
        return stations;
    }
    private static readonly IReadOnlyDictionary<ulong,UnkeyedStations.Served> Empty=new Dictionary<ulong,UnkeyedStations.Served>();
    private readonly ConcurrentDictionary<ulong,(byte[] Text,bool Learned,bool Cold,IReadOnlyDictionary<ulong,UnkeyedStations.Served> Stations)> parsed=new();

    /// <summary>The body frame an answer was computed in: "dump" (no mapping, Unknown, Identity: the generated text as is), "withheld"
    /// (Partial/Withheld or a provisional Mapped tree: the empty list) or "mapped/&lt;epoch&gt;" (rebased into the client frame of that epoch).</summary>
    internal static string Frame(ClientBodyMap? map)=>map is null||map.State is ClientTreeState.Unknown or ClientTreeState.Identity?"dump"
        :map.State==ClientTreeState.Mapped&&!map.Provisional?"mapped/"+map.Epoch.ToString(CultureInfo.InvariantCulture):"withheld";

    /// <summary>The frame of an answer: <see cref="Frame"/>, or for a system the fallback-key rule covers "unkeyed/dump" (generated placeholder base)
    /// or "unkeyed/mapped/&lt;epoch&gt;" (a learned client tree's base), with "/planet:&lt;freeze time&gt;" when a frozen client-planet assignment
    /// applies (<see cref="Planets"/>) and ":&lt;stations&gt;" (a market assigned later): the answer is computed again once after the freeze and once
    /// per later assignment, never otherwise (assignments never change).</summary>
    private static string FrameOf(ClientBodyMap? map,UnkeyedStations.Facts? facts,UnkeyedStationPlanets.View? view)
        =>facts is null?Frame(map):Learned(map)?"unkeyed/mapped/"+map!.Epoch.ToString(CultureInfo.InvariantCulture)
            +(view is null?"":"/planet:"+view.Frozen.ToString(CultureInfo.InvariantCulture)+":"+view.Stations.Count.ToString(CultureInfo.InvariantCulture)):"unkeyed/dump";
    private static bool Learned(ClientBodyMap? map)=>map is {State:ClientTreeState.Mapped,Provisional:false,ClientMax:not null};

    /// <summary>The frozen client-planet record of a system the fallback-key rule covers, only in a learned client frame (the planet ids are
    /// client indices below the placeholder base there); null otherwise or without the planet switch. Memory only; never throws for data faults.</summary>
    private UnkeyedStationPlanets.View? Planets(ulong key,ClientBodyMap? map,UnkeyedStations.Facts? facts)
    {
        if(planets is null||facts is null||!Learned(map))return null;
        try{return planets(key);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }

    private UnkeyedStations.Facts? Unkeyed(ulong key)
    {
        if(unkeyed is null)return null;
        try{return unkeyed(key);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Unreadable facts: the cold answer (body 0, the conservative orbit), never memoised.
            OfflineDiagnostics.Current?.Write("warning","protocol.stellarforge","postgen.unkeyed.unreadable","The fallback-key station facts are unreadable; the conservative orbit is used.",exception:error);
            return UnkeyedStations.FactsOf(key,null,null,false);
        }
    }

    /// <summary>The fallback-key answer: the frame's placeholders and IDs (generated, or rebased onto a learned client tree's base), every station
    /// re-parented to the arrival star (<see cref="UnkeyedStations.Rewrite"/>). Settled only with the pack's facts and a settled lookup.</summary>
    private (PostGenerationOverride? Value,string? Frame,bool Settled) UnkeyedAnswer(PostGenerationOverride found,ulong key,ClientBodyMap? map,UnkeyedStations.Facts facts,bool settled)
    {
        long? newBase=Learned(map)?(long)map!.ClientMax!.Value+1:null;
        var view=Planets(key,map,facts);
        var missing=0;
        // A frozen planet must still be the same natural body of the current client tree (below the placeholder base, the frozen radius within
        // ClientBodyMap.PoseRadiusTolerance: a re-learned tree may hold another body at that id); else the star orbit (logged).
        (uint Body,double Orbit)? PlanetOf(ulong market)
        {
            if(view is null||!view.Stations.TryGetValue(market,out var assigned)||assigned.Body is not {} body)return null;
            var frozen=view.Planets.FirstOrDefault(p=>p.Id==body);
            if(body<newBase&&frozen is not null&&map!.Client(body) is {Barycentre:false,Radius:{} radius}&&Math.Abs(radius-frozen.Radius)<=ClientBodyMap.PoseRadiusTolerance*frozen.Radius)
                return (body,assigned.Orbit);
            missing++;
            return null;
        }
        var text=UnkeyedStations.Rewrite(found.Text,key,newBase,facts,out var stations,out var onPlanets,
            newBase is null?null:parent=>map!.Resolve((uint)parent,BodyPurpose.Orbital).ClientId is not null,null,view is null?null:PlanetOf);
        var frame=FrameOf(map,facts,view);
        if(missing>0)
            OfflineDiagnostics.Current?.Write("warning","protocol.stellarforge","postgen.unkeyed.planet-missing",
                "A frozen client planet of a fallback-key station is not in the current client tree; the station keeps the star orbit.",
                new Dictionary<string,string?>{["system"]=key.ToString(CultureInfo.InvariantCulture),["frame"]=frame,["stations"]=missing.ToString(CultureInfo.InvariantCulture),["label"]="POLICY"});
        var signature=string.Join("|",frame,facts.Settled,facts.Anchor.Body,stations,onPlanets);
        if(unkeyedLogged.GetValueOrDefault(key)!=signature)
        {
            unkeyedLogged[key]=signature;
            OfflineDiagnostics.Current?.Write("info","protocol.stellarforge","postgen.unkeyed.star-relative",
                "A fallback-key system's generated stations orbit its arrival star (the client generates its own planets there).",
                new Dictionary<string,string?>{["system"]=key.ToString(CultureInfo.InvariantCulture),["frame"]=frame,["anchor"]=facts.Anchor.Body.ToString(CultureInfo.InvariantCulture),
                    ["starClass"]=facts.Anchor.Class.ToString(),["basis"]=facts.Anchor.Basis,["minimum"]=facts.Anchor.Minimum.ToString("0",CultureInfo.InvariantCulture),
                    ["stations"]=stations.ToString(CultureInfo.InvariantCulture),["onPlanets"]=onPlanets.ToString(CultureInfo.InvariantCulture),["settled"]=facts.Settled.ToString(),["label"]="POLICY"});
        }
        // The freeze file unread (EDO_UNKEYED_STATIONS=planet): not memoised; the next RPC67 after the read serves the frozen record.
        var unread=planets is not null&&newBase is not null&&planetsReady?.Invoke()==false;
        if(unread&&unkeyedUnread.TryAdd(key,0))
            OfflineDiagnostics.Current?.Write("warning","protocol.stellarforge","postgen.unkeyed.planets-unread",
                "The fallback-key station file is not read yet; this system's answer is served without being memoised until it is.",
                new Dictionary<string,string?>{["system"]=key.ToString(CultureInfo.InvariantCulture),["label"]="POLICY"});
        return (text is null?null:new(text,"generated+unkeyed"),frame,settled&&facts.Settled&&!unread);
    }

    private (ClientBodyMap? Map,bool Settled) Lookup(ulong key)
    {
        try{return maps(key);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return (null,false);}
    }

    private (PostGenerationOverride? Value,string? Frame,bool Settled) Compute(ulong key)
    {
        var found=inner(key);
        if(found is null||found.Source!="generated"||key is 0 or >=1UL<<55)return (found,null,true);
        var (map,settled)=Lookup(key);
        if(Unkeyed(key) is {} facts)return UnkeyedAnswer(found,key,map,facts,settled);
        if(!settled)return (found,null,false);
        return (Answer(found,key,map),Frame(map),true);
    }

    private static PostGenerationOverride? Answer(PostGenerationOverride found,ulong key,ClientBodyMap? map)
    {
        if(map is null||map.State is ClientTreeState.Unknown or ClientTreeState.Identity)return found;
        var fields=new Dictionary<string,string?>{["system"]=key.ToString(CultureInfo.InvariantCulture),["state"]=map.State.ToString(),["fingerprint"]=map.Fingerprint};
        if(map.State!=ClientTreeState.Mapped||map.Provisional)
        {
            OfflineDiagnostics.Current?.Write("info","protocol.stellarforge","postgen.clienttree.withheld",
                "A system's client body tree is not learned yet (hand-authored or contradicted, incomplete); its generated overrides are withheld (the empty list).",fields);
            return null;
        }
        var text=Rebase(found.Text,key,map,out var oldBase,out var newBase,out var dropped);
        fields["oldBase"]=oldBase?.ToString(CultureInfo.InvariantCulture);fields["newBase"]=newBase?.ToString(CultureInfo.InvariantCulture);
        fields["droppedStations"]=dropped.ToString(CultureInfo.InvariantCulture);fields["label"]=map.Complete?"POLICY":"INFERENCE";
        OfflineDiagnostics.Current?.Write("info","protocol.stellarforge","postgen.clienttree.rebased",
            "Generated overrides were moved into the client's body frame (placeholder base and station parents).",fields);
        return text is null?null:new(text,"generated+client-tree");
    }

    /// <summary>The generated text with the placeholder base at client max + 1 and parents remapped; null when nothing placeable remains.</summary>
    internal static byte[]? Rebase(byte[] text,ulong key,ClientBodyMap map,out long? oldBase,out long? newBase,out int dropped)
    {
        oldBase=null;newBase=null;dropped=0;
        if(JsonNode.Parse(text) is not JsonArray entries)return null;
        var placeholders=entries.OfType<JsonObject>().Where(e=>Text(e["Type"])=="Placeholder").ToArray();
        var stations=entries.OfType<JsonObject>().Where(e=>Text(e["Type"])!="Placeholder").ToArray();
        if(placeholders.Length==0||map.ClientMax is not {} max)return text;
        oldBase=placeholders.Min(e=>Number(e["ID"])??long.MaxValue);
        var start=(long)max+1;newBase=start;
        if(start+placeholders.Length>GalaxyJson.MaximumBodyId+1)return null;
        var output=new JsonArray();
        for(var i=0;i<placeholders.Length;i++)
        {
            var entry=(JsonObject)placeholders[i].DeepClone();
            entry["BodyAddr"]=((ulong)(start+i)<<55)|key;entry["ID"]=start+i;
            output.Add(entry);
        }
        var index=start+placeholders.Length;
        foreach(var station in stations)
        {
            var entry=(JsonObject)station.DeepClone();
            if(Number(entry["ParentBodyIndex"]) is not {} parent||parent is <0 or >GalaxyJson.MaximumBodyId||index>GalaxyJson.MaximumBodyId
                ||map.Resolve((uint)parent,BodyPurpose.Orbital).ClientId is not {} client){dropped++;continue;}
            entry["ParentBodyIndex"]=client;entry["BodyAddr"]=((ulong)index<<55)|key;entry["ID"]=index;
            output.Add(entry);index++;
        }
        // Same bound as the pack: drop stations from the end until the text fits.
        while(true)
        {
            var bytes=Encoding.UTF8.GetBytes(output.ToJsonString(Options));
            if(bytes.Length<=NativePostGenerationOverrides.MaximumTextBytes)return output.Count>placeholders.Length?bytes:null;
            if(output.Count<=placeholders.Length)return null;
            output.RemoveAt(output.Count-1);dropped++;
        }
    }

    /// <summary>The market ids of a generated text's station entries (EDO_UNKEYED_STATIONS=planet: the markets the freeze assigns); null for
    /// another source (captured, colony) or no text. Never throws for content.</summary>
    internal static IReadOnlyCollection<ulong>? GeneratedMarkets(PostGenerationOverride? found)
    {
        if(found is null||found.Source!="generated")return null;
        try
        {
            if(JsonNode.Parse(found.Text) is not JsonArray entries)return null;
            return entries.OfType<JsonObject>().Select(e=>Number(e["MarketID"])).Where(m=>m is >0).Select(m=>(ulong)m!.Value).Distinct().Order().ToArray();
        }
        catch(JsonException){return null;}
    }

    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
    private static long? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&long.TryParse(value.ToJsonString(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var n)?n:null;
}
