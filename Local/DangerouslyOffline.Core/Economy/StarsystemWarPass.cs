using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>What one system's starsystem document says about its station states (<see cref="NativeThargoidWorld"/>: the war file of EDO_TW_WORLD and
/// the one-station test EDO_STATION_STATE_TEST).</summary>
/// <param name="SystemState">The served <c>minorfaction_state</c> (a <c>system_state_thargoid_*</c> name); null leaves the system header untouched
/// (a station-only view: the one-station test, or the safety scrub).</param>
/// <param name="ControlledUss">True: the document carries <c>thargoidControlledUSS</c>.</param>
/// <param name="MarketState">The <c>market_state</c> of a port by market id and name; "" keeps the value the document already has.</param>
/// <param name="Modified">Unix seconds the war file was last written (0: unknown): an edited file moves the stamp forward again.</param>
internal sealed record StarsystemWarView(string? SystemState,bool ControlledUss,Func<ulong,string,string> MarketState,long Modified=0)
{
    /// <summary>The safety gate (<see cref="NativeStationStateSafety.Admit"/>): the value a port is finally served, from its market id and the wanted
    /// value; "" refuses it. Null: no gate (unit tests of the pass alone).</summary>
    internal Func<ulong,string,string>? Gate{get;init;}
    /// <summary>False for the safety scrub, which must not move the stamp of a document the client never saw in another shape.</summary>
    internal bool MovesStamp{get;init;}=true;
}

/// <summary>
/// Writes the station states (and, for a listed war system, the Thargoid war) into one system's starsystem document (docs/THARGOID-SPAWN.md section
/// 7, docs/STATION-STATES.md). One pass over the finished text, so built and pinned documents are treated alike and a document with no view is
/// returned untouched, byte for byte. Only ports take a station state. The document records its dark ports and its open ports for the pilot guard.
/// </summary>
internal static class StarsystemWarPass
{
    /// <summary>The smallest move of lastChanged (past every deterministic bump +1..+5 of the builder); an edited war file moves it to its write time.</summary>
    internal const long StampOffset=7;
    private static readonly JsonSerializerOptions Options=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    /// <summary>The market kinds that are ports: the only ones with a Thargoid station state (POLICY; a carrier, megaship or settlement stays empty).</summary>
    internal static bool IsPort(string poiType)=>poiType is "starport" or "outpost" or "dockablePlanetStation";

    /// <summary>The document with the war written in, or <paramref name="document"/> unchanged when <paramref name="view"/> is null or the text cannot be
    /// edited. The stamp moves so a client holding the earlier copy fetches this one.</summary>
    internal static StarsystemDocument Apply(StarsystemDocument document,StarsystemWarView? view,long nowUnixSeconds,out int markets)
    {
        markets=0;
        if(view is null)return document;
        try
        {
            var json=Apply(document.Json,view,nowUnixSeconds,out var stamp,out markets,out var dark,out var open,out var unusable);
            if(ReferenceEquals(json,document.Json))return document;
            return document with{Json=json,LastChanged=stamp??document.LastChanged,DarkMarkets=dark,OpenPorts=open,UnusableMarkets=unusable};
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.world.document.failed","The Thargoid state could not be written; the plain document is served.",
                new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return document;
        }
    }

    /// <summary>
    /// The safety scrub of a document that already carries a dark value (a pinned official document, or one the world did not write): its ports go
    /// through <paramref name="gate"/> and the dark ports are recorded for the pilot guard; the stamp does not move. A document without any dark
    /// spelling is returned as is (no parse). Null when a dark value is present but the text cannot be edited (fail closed: not served).
    /// </summary>
    internal static StarsystemDocument? Scrub(StarsystemDocument document,Func<ulong,string,string> gate)
    {
        if(document.Json.IndexOf(NativeStationStateSafety.Abandoned,StringComparison.OrdinalIgnoreCase)<0
           &&document.Json.IndexOf("\""+NativeStationStateSafety.Offline+"\"",StringComparison.OrdinalIgnoreCase)<0)return document;
        try
        {
            var json=Apply(document.Json,new(null,false,(_,_)=>""){Gate=gate,MovesStamp=false},0,out _,out _,out var dark,out var open,out var unusable);
            return document with{Json=json,DarkMarkets=dark,OpenPorts=open,UnusableMarkets=unusable};
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","station.state.scrub.failed","A document with a dark station state could not be checked; it is not served.",
                new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return null;
        }
    }

    /// <summary>
    /// The pilot guard's copy: every dark port of <paramref name="document"/> served with an empty <c>market_state</c>, and lastChanged set to
    /// <paramref name="stamp"/> (the caller passes one past the final stamp of the dark copy, so the two copies never share a stamp and the guarded
    /// one is never older). Null when the text cannot be edited, or carries no lastChanged to move.
    /// </summary>
    internal static StarsystemDocument? Guard(StarsystemDocument document,long stamp)
    {
        if(document.DarkMarkets.Count==0)return document;
        try
        {
            if(JsonNode.Parse(document.Json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return null;
            if(inner["lastChanged"] is not JsonValue value||!value.TryGetValue(out long _))return null;
            var cleared=0;
            foreach(var market in Markets(outer))
                if(document.DarkMarkets.Contains(market.Id)){market.Node["market_state"]="";cleared++;}
            inner["lastChanged"]=stamp;
            return document with{Json=root.ToJsonString(Options),LastChanged=stamp,DarkMarkets=[],OpenPorts=document.OpenPorts+cleared,
                UnusableMarkets=[..document.UnusableMarkets.Where(id=>!document.DarkMarkets.Contains(id))]};
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","station.state.guard.failed","The pilot guard could not serve the dark stations normal; the document is not served.",
                new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return null;
        }
    }

    /// <summary>Every market id (any kind: ports, settlements, installations) whose <c>market_state</c> in <paramref name="json"/> is dark, without
    /// any gate: no services, no docking, so never a mission destination. Empty for a text without a dark spelling or that cannot be read.</summary>
    internal static IReadOnlySet<ulong> DarkIds(string json)
    {
        var ids=new HashSet<ulong>();
        if(json.IndexOf(NativeStationStateSafety.Abandoned,StringComparison.OrdinalIgnoreCase)<0
           &&json.IndexOf("\""+NativeStationStateSafety.Offline+"\"",StringComparison.OrdinalIgnoreCase)<0)return ids;
        try
        {
            if(JsonNode.Parse(json) is JsonObject root&&root["starsystem"] is JsonObject outer)
                foreach(var (id,market) in Markets(outer))
                    if(NativeStationStateSafety.IsDark(Text(market["market_state"])))ids.Add(id);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException){}
        return ids;
    }

    private static string Apply(string json,StarsystemWarView view,long nowUnixSeconds,out long? lastChanged,out int markets,out IReadOnlyList<ulong> dark,out int open,
        out IReadOnlyList<ulong> unusable)
    {
        lastChanged=null;markets=0;open=0;
        var darkList=new List<ulong>();dark=darkList;
        var unusableList=new List<ulong>();unusable=unusableList;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        var changed=false;
        if(view.SystemState is {} system){inner["minorfaction_state"]=system;changed=true;}
        if(view.ControlledUss){inner["thargoidControlledUSS"]=true;changed=true;}
        foreach(var (id,market) in Markets(outer))
        {
            // A non-port keeps its value (official settlements of an abandoned system carry tw_abandoned too); a dark one is still unusable.
            if(!IsPort(Text(market["poiType"]))){if(NativeStationStateSafety.IsDark(Text(market["market_state"])))unusableList.Add(id);continue;}
            var current=Text(market["market_state"]);
            var wanted=view.MarketState(id,Text(market["name"]));
            var served=wanted.Length>0?wanted:current;
            if(served.Length>0&&view.Gate is {} gate)served=gate(id,served);
            if(served!=current){market["market_state"]=served;changed=true;}
            if(served.Length>0&&wanted.Length>0)markets++;
            if(NativeStationStateSafety.IsDark(served)){darkList.Add(id);unusableList.Add(id);}else open++;
        }
        if(!changed)return json;
        if(view.MovesStamp&&inner["lastChanged"] is JsonValue value&&value.TryGetValue(out long last))
        {
            var moved=checked(last+StampOffset);
            if(view.Modified>moved&&view.Modified<=nowUnixSeconds)moved=view.Modified;
            if(moved<=nowUnixSeconds){inner["lastChanged"]=moved;lastChanged=moved;}
        }
        return root.ToJsonString(Options);
    }
    /// <summary>The markets of every polity that carry a <c>market_state</c> member, by numeric id.</summary>
    private static IEnumerable<(ulong Id,JsonObject Node)> Markets(JsonObject outer)
    {
        if(outer["polities"] is not JsonObject polities)yield break;
        foreach(var (_,polity) in polities)
            if(polity?["markets"] is JsonObject listed)
                foreach(var (key,node) in listed)
                    if(node is JsonObject market&&market.ContainsKey("market_state")&&ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id))
                        yield return (id,market);
    }
    private static string Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue(out string? text)?text:"";
}
