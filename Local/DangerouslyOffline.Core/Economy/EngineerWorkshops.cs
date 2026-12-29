using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>One ship engineer's workshop market and the base prefab token its starsystem entry names (ENGINEERING.md "Workshops in the world").</summary>
public sealed record EngineerWorkshop(ulong MarketId,ulong EngineerId,string Name,string Station)
{
    /// <summary>The client is known to build the base prefab <see cref="Station"/> (<see cref="EngineerWorkshops.VerifiedStations"/> or the
    /// opt-in <see cref="EngineerWorkshops.PrefabsVariable"/>). False: the market keeps the pack's generic planetary-port prefab and gains only
    /// the engineer market members (an unknown prefab name crashes the client, EVIDENCE Trophy Camp v47). Default false (fail safe).</summary>
    public bool PrefabVerified{get;init;}
    /// <summary>An on-foot engineer's base (<see cref="EngineerWorkshops.OnFootBases"/>): only the port model changes, the market keeps its own members.</summary>
    public bool OnFoot{get;init;}
}

/// <summary>
/// Engineer workshops in built starsystem documents (ENGINEERING.md "Workshops in the world", SYSTEM-CONTENT.md).
/// EVIDENCE (private captures, 4 of 4 engineer bases: two systems also in the overlay, Bris Dekker in 7 sessions, Farseer): the official document
/// serves the workshop market as a placed dockablePlanetStation with station = T, decoration = T_Deco1, cruiseDecoration = T_Deco1_Cruise,
/// dbname = Watson_Eng_T, gameplay/interiorGameplay/extraDecoration "", fssSignalType "", outpostType industrial, missions {target:false},
/// activity Trader, licensing horizons 1 / odyssey 0, no black market and registeringcolonisation "faction". T equals the engineer definition's
/// voice_script without its "Eng_" prefix (4 of 4). A generic planetary port prefab and a Body_Human_Generic signal are what the pack build serves
/// without this pass. The document is not gated by progression: the bases of Lori Jameson and Bris Dekker are listed while their progression row is
/// unknown (progression [] in the same sessions); presentation of the engineer itself stays in crafting/engineer/progression.
/// INFERENCE: T for the 21 engineers without a captured document (the voice_script rule); dust stays the generic port value (official values are
/// per base). Captured systems keep their verbatim overlay site members (dbname already names an engineer base); only missions and the black market
/// (which the overlay does not carry) are set there.
/// EVIDENCE that the rule is not safe (v47, 2026-11-02, client minidump 20261102_043403): Trophy Camp served with T = "TodTheBlasterMcQuinn"
/// killed the client when it built the normal-space location at the base: "MissingItem:: Item name: TodTheBlasterMcQuinn_Deco1", then the
/// object factory found no type "TodTheBlasterMcQuinn:prox" and FUN_1409c7b20 dereferenced the null factory entry (access violation reading 0x20
/// at EliteDangerous64.exe+0x9C7B30, called from the object-create path FUN_1428b3320). POLICY since: only a verified T
/// (<see cref="VerifiedStations"/>, or listed in the opt-in <see cref="PrefabsVariable"/>) gets the base prefab members; any other workshop keeps
/// the pack's generic planetary-port prefab (official layouts the client builds) and gains only the market members.
/// </summary>
public static class EngineerWorkshops
{
    public const string VoicePrefix="Eng_",DbPrefix="Watson_Eng_";
    /// <summary>Opt-in (launcher profile testOptIns): comma-separated extra base tokens to serve with the engineer prefab (live re-test of one
    /// base), or "inferred" for every token the client carries (<see cref="ClientStations"/> without <see cref="RelocatedStations"/>; before the client
    /// library it meant every voice_script token, which included five the client lacks). Absent: <see cref="VerifiedStations"/> only.</summary>
    public const string PrefabsVariable="EDO_ENGINEER_PREFABS";
    /// <summary>Base tokens the client is known to build: EVIDENCE captured official documents (Lori Jameson, The Dweller, Colonel Bris Dekker,
    /// Felicity Farseer) and Vatermann LLC (live v45: the client built object "DidiVatermann_0x...7ab6887", engine log KillObject). Known missing (EVIDENCE,
    /// v47 minidump): TodTheBlasterMcQuinn (the voice_script form; the official token is TodMcQuinn, see <see cref="TokenOverrides"/>).
    /// EVIDENCE (official starsystem document, capture full-20261108-114451, Trophy Camp): station TodMcQuinn, decoration TodMcQuinn_Deco1,
    /// cruiseDecoration TodMcQuinn_Deco1_Cruise, dbname Watson_Eng_TodMcQuinn. The other 18 tokens are unverified.</summary>
    public static readonly IReadOnlySet<string> VerifiedStations=new HashSet<string>(StringComparer.Ordinal)
        {"LoriJameson","TheDweller","ColonelBrisDekker","FelicityFarseer","DidiVatermann","TodMcQuinn"};
    /// <summary>Engineers whose base token is not the voice_script token. EVIDENCE: the capture named at <see cref="VerifiedStations"/>; the client's
    /// prefab name list holds Watson_Eng_TodMcQuinn and no Watson_Eng_TodTheBlasterMcQuinn.</summary>
    private static readonly IReadOnlyDictionary<string,string> TokenOverrides=new Dictionary<string,string>(StringComparer.Ordinal)
        {["TodTheBlasterMcQuinn"]="TodMcQuinn"};
    /// <summary>
    /// STATIC (client resource library, build 334925, catalogues/resources.tsv; docs/ENGINEERS-CLIENT-LIBRARY.md): the base tokens T for which the client
    /// carries all four names the engineer-base shape serves: item T (with its prox and model), level T_Deco1, level T_Deco1_Cruise and item Watson_Eng_T.
    /// 20 of the 25 ship engineers (after <see cref="TokenOverrides"/>). Resource existence only: no game run has built the 14 that are not in
    /// <see cref="VerifiedStations"/>. The other 5 ship engineers (Petra Olmanova, Marsha Hicks, Mel Brandon, Etienne Dorn, Chloe Sedesi) have none of the
    /// four names: their bases are planetary ports (CraterPort in the station pack) that the client builds from a generic port prefab, and serving their
    /// voice_script token is the v47 crash ("MissingItem" T_Deco1).
    /// </summary>
    public static readonly IReadOnlySet<string> ClientStations=new HashSet<string>(StringComparer.Ordinal)
    {
        "DidiVatermann","BillTurner","BrooTarquin","TheSarge","ZacariahNemo","LizRyder","HeraTani","FelicityFarseer","RamTah","LeiCheung","ColonelBrisDekker",
        "ElviraMartuuk","TheDweller","MarcoQwent","SeleneJean","ProfessorPalin","LoriJameson","JuriIshmaak","TodMcQuinn","TianaFortune",
    };
    /// <summary>
    /// STATIC: a client base that is not the engineer's current base. The ProfessorPalin prefab carries the base name "Palin Research Centre" (client text
    /// professorpalin_name), while the served workshop market is Abel Laboratory, a planetary port in another system. "inferred" therefore leaves it on the
    /// generic port; listing the token explicitly still serves it (a deliberate test).
    /// </summary>
    public static readonly IReadOnlySet<string> RelocatedStations=new HashSet<string>(StringComparer.Ordinal){"ProfessorPalin"};
    /// <summary>STATIC: the voice_script tokens of the 5 ship engineers whose base has no prefab of that name in the client (see <see cref="ClientStations"/>).
    /// Never served as a prefab, even when listed: the client would crash where the v47 Trophy Camp test crashed.</summary>
    public static readonly IReadOnlySet<string> AbsentStations=new HashSet<string>(StringComparer.Ordinal)
        {"PetraOlmanova","MarshaHicks","MelBrandon","EtienneDorn","ChloeSedesi"};

    /// <summary>
    /// Workshops from the staged engineer definitions (crafting/engineer/list): every ship row with a market_id and a voice_script "Eng_T" whose T
    /// is ASCII letters and digits. Rows that do not fit are skipped (their base keeps the pack shape). <paramref name="prefabs"/>: the
    /// <see cref="PrefabsVariable"/> value. A token is <see cref="EngineerWorkshop.PrefabVerified"/> when it is in <see cref="VerifiedStations"/>; or
    /// listed in the value (a deliberate re-test of one base) and not in <see cref="AbsentStations"/>; or the value lists "inferred" and the token is in
    /// <see cref="ClientStations"/> and not in <see cref="RelocatedStations"/>.
    /// </summary>
    public static IReadOnlyDictionary<ulong,EngineerWorkshop> FromEngineerList(JsonElement root,string? prefabs=null)
    {
        var output=new Dictionary<ulong,EngineerWorkshop>();
        var listed=(prefabs??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var inferred=listed.Contains("inferred");
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("engineers",out var ship)||ship.ValueKind!=JsonValueKind.Object)return output;
        foreach(var entry in ship.EnumerateObject())
        {
            var row=entry.Value;
            if(row.ValueKind!=JsonValueKind.Object||Number(row,"market_id") is not {} market||market==0||Number(row,"id") is not {} id)continue;
            var voice=row.TryGetProperty("voice_script",out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
            var token=voice.StartsWith(VoicePrefix,StringComparison.Ordinal)?voice[VoicePrefix.Length..]:"";
            if(token.Length is 0 or >64||!token.All(char.IsAsciiLetterOrDigit))continue;
            if(TokenOverrides.TryGetValue(token,out var official))token=official;
            output.TryAdd(market,new(market,id,row.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString()??"":"",token)
                {PrefabVerified=VerifiedStations.Contains(token)||listed.Contains(token)&&!AbsentStations.Contains(token)
                    ||inferred&&ClientStations.Contains(token)&&!RelocatedStations.Contains(token)});
        }
        return output;
    }
    /// <summary>"all" (default, also when absent), "off", or a comma-separated list of on-foot engineer market ids served with the engineer port model.</summary>
    public const string OnFootBasesVariable="EDO_ONFOOT_ENGINEER_BASES";
    /// <summary>
    /// STATIC (client library 337337): the client carries PlanetPort{A,B,C,D,G,J}_Engineer beside the plain ports. The 13 on-foot bases are listed
    /// with 2 large, 4 medium and 4 small pads (station pack); among the captured planetary ports only layout J has exactly those pads.
    /// LIVE at The Jackrabbit (2026-12-23): the model includes the engineer. LIVE at Salamander Bank (2026-12-29):
    /// the client levelled the terrain and accepted docking when dbname named the port database entry, keeping the engineer station.
    /// </summary>
    private const string OnFootPortProfile="PlanetPortJ";
    public const string OnFootStation=OnFootPortProfile+"_Engineer";
    // The captured port J layout and dressing (BodySiteFields.Ports): the engineer port has none of its own names.
    private const string OnFootGameplay="PortJ_Gameplay_002",OnFootDecoration="PortJ_deco1_CivFed";
    /// <summary>The on-foot engineer bases <paramref name="value"/> (<see cref="OnFootBasesVariable"/>) enables; ids outside the table are ignored.</summary>
    public static IReadOnlyDictionary<ulong,EngineerWorkshop> OnFootBases(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))value="all";
        var listed=value.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return NativeEngineerInvites.OnFoot.Where(row=>listed.Contains("all")||listed.Contains(row.MarketId.ToString(CultureInfo.InvariantCulture)))
            .ToDictionary(row=>row.MarketId,row=>new EngineerWorkshop(row.MarketId,row.Id,row.Name,OnFootStation){PrefabVerified=true,OnFoot=true});
    }
    private static ulong? Number(JsonElement row,string name)=>row.TryGetProperty(name,out var member)?member.ValueKind switch
    {
        JsonValueKind.Number when member.TryGetUInt64(out var value)=>value,
        JsonValueKind.String when ulong.TryParse(member.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)=>parsed,
        _=>null,
    }:null;

    /// <summary>
    /// Rewrites every placed workshop market of <paramref name="json"/> to the official engineer-base shape. A document without a workshop market,
    /// or whose workshops already carry it, is returned unchanged (same string). When anything changed, lastChanged moves forward deterministically
    /// (the war-pass rule: last + 1 + hash mod 1 h, else last + 1, never beyond now) so a client holding the generic copy refetches it.
    /// A document with a workshop whose prefab is not verified (<see cref="EngineerWorkshop.PrefabVerified"/>) moves one hour further
    /// (last + 3601 + hash mod 1 h, else now): the hash depends on the market ids only, so without it the generic-prefab copy would carry the
    /// same stamp as a copy served earlier with the unverified prefab, and a client that cached that copy (v47 Trophy Camp) would keep it.
    /// </summary>
    /// <param name="lastChanged">The document's stamp after the pass when it changed, else null.</param>
    public static string Apply(string json,IReadOnlyDictionary<ulong,EngineerWorkshop>? workshops,long nowUnixSeconds,out long? lastChanged)
        =>Apply(json,workshops,nowUnixSeconds,out lastChanged,out _);

    internal static string Apply(string json,IReadOnlyDictionary<ulong,EngineerWorkshop>? workshops,long nowUnixSeconds,out long? lastChanged,out bool onFootPort)
    {
        lastChanged=null;onFootPort=false;
        if(workshops is not {Count:>0}||!workshops.Keys.Any(id=>json.Contains("\"id\":"+id.ToString(CultureInfo.InvariantCulture)+",",StringComparison.Ordinal)))return json;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner
            ||outer["polities"] is not JsonObject polities)return json;
        var fingerprint=0UL;var changed=false;var withheldPrefab=false;
        foreach(var (_,polity) in polities)
        {
            if(polity?["markets"] is not JsonObject markets)continue;
            foreach(var (_,node) in markets)
                if(node is JsonObject market&&Id(market["id"]) is {} id&&workshops.TryGetValue(id,out var workshop)&&Shape(market,workshop,out var generic))
                {fingerprint=BodySiteFields.Mix(fingerprint^id);changed=true;withheldPrefab|=generic;onFootPort|=workshop.OnFoot;}
        }
        if(!changed)return json;
        if(Id(inner["lastChanged"]) is {} last)
        {
            var bumped=(long)last+1+(withheldPrefab?3600:0)+(long)(fingerprint%3600);
            if(bumped>nowUnixSeconds)bumped=withheldPrefab?Math.Max((long)last+1,nowUnixSeconds):(long)last+1;
            // Invalidate the old engineer-model dbname even though the market IDs are identical.
            // Four hours clears the earlier arrival correction window and matches the Bayan trial.
            const long profileOffset=4*3600;
            if(onFootPort&&bumped<nowUnixSeconds)bumped+=nowUnixSeconds-bumped>=profileOffset?profileOffset:1;
            if(bumped<=nowUnixSeconds){inner["lastChanged"]=bumped;lastChanged=bumped;}
        }
        return root.ToJsonString(Options);
    }

    /// <summary>
    /// The captured engineer-base members on one placed surface port; false when it is unplaced, another kind or already exactly that shape. A base
    /// whose site members already name an engineer base (captured overlay members, verbatim) keeps them and gains only the market members the
    /// overlay does not carry (missions, black market). A workshop whose token is not verified keeps the site (prefab) members it has and gains
    /// only the market members (<see cref="EngineerWorkshop.PrefabVerified"/>).
    /// </summary>
    private static bool Shape(JsonObject market,EngineerWorkshop workshop,out bool generic)
    {
        generic=false;
        if(!market.ContainsKey("bodysiteId")||Text(market["poiType"])!="dockablePlanetStation")return false;
        var before=market.ToJsonString();
        if(workshop.OnFoot)
        {
            // Another engineer model (a captured document) is left verbatim; everything but the port model stays the pack build's.
            if(Text(market["station"])?.EndsWith("_Engineer",StringComparison.Ordinal)==true)return false;
            foreach(var (member,value) in new[]{("station",workshop.Station),("dbname",OnFootPortProfile),("gameplay",OnFootGameplay),
                ("decoration",OnFootDecoration),("cruiseDecoration",OnFootDecoration+"_Cruise")})
                if(market.ContainsKey(member))market[member]=value;
            return market.ToJsonString()!=before;
        }
        var captured=Text(market["dbname"]) is {} db&&db.StartsWith(DbPrefix,StringComparison.Ordinal);
        if(market["services"] is JsonObject listed)listed.Remove("blackmarket");
        market["missions"]=new JsonObject{["target"]=false};
        if(captured)return market.ToJsonString()!=before;
        var t=workshop.Station;
        market["outpostType"]="industrial";
        if(market["services"] is JsonObject services&&services.ContainsKey("registeringcolonisation"))services["registeringcolonisation"]="faction";
        if(market.ContainsKey("activity_type"))market["activity_type"]=new JsonObject{["0"]="Trader"};
        if(market.ContainsKey("licensing"))market["licensing"]=new JsonObject{["horizons"]=1,["odyssey"]=0};
        if(!workshop.PrefabVerified){generic=true;return market.ToJsonString()!=before;}
        foreach(var (member,value) in new (string,JsonNode?)[]{("station",t),("gameplay",""),("interiorGameplay",""),("decoration",t+"_Deco1"),
            ("cruiseDecoration",t+"_Deco1_Cruise"),("extraDecoration",""),("bodysiteprototype","BodySite"),("fssSignalType",""),("dbname",DbPrefix+t),
            ("difficulty",""),("safeDropDistance",0),("scriptName",""),("generated",false)})
            if(market.ContainsKey(member))market[member]=value;
        if(market.ContainsKey("tags"))market["tags"]=new JsonObject();
        return market.ToJsonString()!=before;
    }

    private static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private static ulong? Id(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<ulong>(out var id)?id
        :node is JsonValue other&&other.GetValueKind()==JsonValueKind.Number&&ulong.TryParse(other.ToJsonString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
}
