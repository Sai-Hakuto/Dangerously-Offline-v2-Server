using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// War pass of a built starsystem document: every ACTIVE war or civil war of <c>conflictDetails</c> gets its conflict zones, so a system at
/// war in the economy pack (or forced by <see cref="ConflictOverrides"/>) offers ground and space conflict zones. Runs after the private
/// overlay, so captured systems are reconciled with the local conflict state.
/// <para>CAPTURED SHAPE (private captures, 19 distinct documents with 128 conflict-zone settlements; GET starsystem/factionconflicts 38 replies):</para>
/// <list type="bullet">
/// <item>Ground: an onFootSettlement of a faction at war becomes a conflict zone: gameplay "&lt;layout&gt;_Gameplay_CZ" (all 28 layouts seen),
/// scenarioCSMName "Watson_ConflictZone_Prototype", scriptName "Warzone_Settlement", scriptStartDistance 1000, movePlayerOnLogin 0,
/// scriptParameters {PrimaryFactionID: faction_id1, SecondaryFactionID: faction_id2} of the conflict (84/84 where the pair is listed; the
/// owner is always one of them, 128/128), tags {"0": security word, "1": intensity Low/Med/High}, services all "unavailable" except
/// missions "ok" (128/128), missions {"target": false}, activity_type Mercenary, bgs_state = the conflict type (128/128).</item>
/// <item>Space: unownedSettlements "Warzone_PointRace_{Low,Med,High}_01" (prototype BodySite, fssSignalType Body_Human_Weapons, script
/// Warzone_PointRace_*_01 with start distance 8000, the same Primary/Secondary parameters, tags {"0": intensity}, name
/// "$Warzone_PointRace_{Low,Med,High};", arrival a few thousand km from a body). The RPC136 request of a dropped-in zone carries the zone's
/// bodysiteId and its two faction ids (3/3 recorded starts), so these entries are what the space conflict-zone channel is started from.</item>
/// </list>
/// <para>LOCAL POLICY (not derivable from public data): every placed settlement layout of both factions becomes a zone (official: 97 of 125
/// settlements of factions at war); the intensity tag is a deterministic draw with the captured weights (Low 83, Med 32, High 13); the CSM state
/// of an added zone is "Online" (official also "Offline_Damaged_Human", meaning unknown); a conflict without a captured space zone gets two
/// sets of Low/Med/High zones (the latest capture: 6 and 9 per conflict), anchored to bodies that carry a placed surface market (radius known)
/// 3-8 thousand km above the surface, else 0.6-1.8e9 m from the main star; their bodysiteIds are deterministic, unique in the document and above
/// Int32 like the official ones. A settlement marked as a zone (captured overlay) whose owner is in no active local war is restored to a plain
/// settlement. Captured space zones are kept as served (official documents keep zones of pairs no longer listed).</para>
/// </summary>
public static class ConflictZones
{
    public const string SettlementScenario="Watson_ConflictZone_Prototype",SettlementScript="Warzone_Settlement",ZoneSuffix="_CZ";
    private const string Primary="PrimaryFactionID",Secondary="SecondaryFactionID";
    private static readonly (string Tier,int Weight)[] Intensities=[("Low",83),("Med",32),("High",13)];
    /// <summary>Space zone sets added for a conflict without captured space zones.</summary>
    public const int SpaceZoneSets=2;

    internal sealed record Conflict(string Type,ulong First,ulong Second,ulong Attacker);

    /// <summary>The active war/civil war pairs of a document's conflictDetails.</summary>
    internal static IReadOnlyList<Conflict> ActiveWars(JsonObject inner)
    {
        var list=new List<Conflict>();
        if(inner["conflictDetails"] is not JsonObject details)return list;
        foreach(var (_,node) in details)
        {
            if(node is not JsonObject d||Text(d["type"]) is not {} type||type is not("war" or "civilwar")||Text(d["status"])!="active")continue;
            if(Id(d["faction_id1"]) is not {} first||Id(d["faction_id2"]) is not {} second||first==second)continue;
            list.Add(new(type,first,second,Id(d["attacker"])??first));
        }
        return list;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string,IReadOnlyList<Conflict>> activeCache=new();
    /// <summary>
    /// The active war/civil war pairs of a served GET starsystem document (the reply JSON), as <see cref="ActiveWars"/> reads them: the pairs the
    /// client sees conflict zones for (this pass gives each one its zones). Empty without a document, a parsable starsystem or an active conflict.
    /// Parsed once per document instance (the catalog caches built documents), so repeated board reads cost nothing.
    /// </summary>
    internal static IReadOnlyList<Conflict> ActivePairs(string? documentJson)
    {
        if(string.IsNullOrEmpty(documentJson))return [];
        return activeCache.GetValue(documentJson,text=>
        {
            try{return JsonNode.Parse(text) is JsonObject root&&root["starsystem"]?["starsystem"] is JsonObject inner?ActiveWars(inner):[];}
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return [];}
        });
    }

    /// <summary>
    /// Applies the war pass to a GET starsystem document. Returns the (possibly unchanged) text; <paramref name="changed"/> tells whether any
    /// member changed, in which case lastChanged moved forward (deterministically, never past <paramref name="nowUnixSeconds"/>) so a client
    /// holding the document cached without zones fetches it again; <paramref name="lastChanged"/> is the document's stamp after the pass.
    /// </summary>
    /// <param name="secured">ONF-20 (owner MOD, POLICY): settlements the commander's side holds against its war opponent, market → (holder id,
    /// opponent id). While the settlement's owner is at war with exactly that opponent it is served as a plain settlement (no zone), so it
    /// leaves the battlesites (factionconflicts, the Frontline intendant, the dropship destinations). Null: none.</param>
    public static string Apply(string json,ulong address,SystemBodySites? sites,long nowUnixSeconds,out bool changed,out long? lastChanged,
        IReadOnlyDictionary<ulong,(ulong Holder,ulong Opponent)>? secured=null)
    {
        changed=false;lastChanged=null;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        var wars=ActiveWars(inner);
        var fingerprint=new List<ulong>();
        if(outer["polities"] is JsonObject polities)
            foreach(var (_,node) in polities)
            {
                if(node is not JsonObject polity||Id(polity["controllingMinorFaction"]) is not {} owner||polity["markets"] is not JsonObject markets)continue;
                var war=wars.FirstOrDefault(w=>w.First==owner||w.Second==owner);
                foreach(var (_,marketNode) in markets)
                {
                    if(marketNode is not JsonObject market||Text(market["poiType"])!="onFootSettlement"||!market.ContainsKey("bodysiteId"))continue;
                    var id=Id(market["id"])??0;
                    var held=war is not null&&secured?.TryGetValue(id,out var pair)==true&&pair.Holder==owner
                        &&(pair.Opponent==war.First||pair.Opponent==war.Second)&&pair.Opponent!=owner;
                    if(war is not null&&!held&&MakeZone(market,war,id)){changed=true;fingerprint.Add(id);}
                    else if((war is null||held)&&Restore(market,keepState:held)){changed=true;fingerprint.Add(id^1);}
                }
            }
        if(wars.Count>0)
        {
            if(outer["unownedSettlements"] is not JsonObject unowned)outer["unownedSettlements"]=unowned=new JsonObject();
            var used=AllSiteIds(outer);
            foreach(var war in wars)
            {
                if(unowned.Select(p=>p.Value).OfType<JsonObject>().Any(u=>IsSpaceZone(u)&&(PairOf(u)==(war.First,war.Second)||PairOf(u)==(war.Second,war.First))))continue;
                foreach(var zone in SpaceZones(address,inner,outer,sites,war,used))
                {
                    unowned[unowned.Count.ToString(CultureInfo.InvariantCulture)]=zone;
                    fingerprint.Add(Id(zone["bodysiteId"])??0);changed=true;
                }
            }
        }
        if(!changed)return json;
        if(Id(inner["lastChanged"]) is {} last)
        {
            var hash=fingerprint.Aggregate(BodySiteFields.Mix(address),(h,v)=>BodySiteFields.Mix(h^v));
            if(Bump((long)last,hash,nowUnixSeconds) is {} bumped){inner["lastChanged"]=bumped;lastChanged=bumped;}
            else lastChanged=(long)last;
        }
        return root.ToJsonString(Options);
    }

    /// <summary>
    /// The moved lastChanged of a document that gained members (so a client holding the earlier copy fetches it again), or null when no move
    /// fits. Deterministic: a stamp that would pass now falls back to last + 1 (no bump when even that is in the future).
    /// </summary>
    internal static long? Bump(long last,ulong hash,long nowUnixSeconds)
    {
        var bumped=last+1+(long)(hash%3600);
        if(bumped>nowUnixSeconds)bumped=last+1;
        return bumped<=nowUnixSeconds?bumped:null;
    }

    /// <summary>Turns a settlement of a faction at war into its conflict zone (or corrects a captured one). False when nothing changed.</summary>
    private static bool MakeZone(JsonObject market,Conflict war,ulong marketId)
    {
        var gameplay=Text(market["gameplay"])??"";
        var layout=gameplay.EndsWith(ZoneSuffix,StringComparison.Ordinal)?gameplay[..^ZoneSuffix.Length]:gameplay;
        if(!BodySiteFields.HasConflictZoneVariant(layout))return false;
        var before=market.ToJsonString();
        var captured=Text(market["scenarioCSMName"])==SettlementScenario;
        market["gameplay"]=layout+ZoneSuffix;
        market["scenarioCSMName"]=SettlementScenario;
        if(!captured||Text(market["scenarioCSMState"]) is not {Length:>0})market["scenarioCSMState"]="Online";
        market["scriptName"]=SettlementScript;market["scriptStartDistance"]=1000;market["movePlayerOnLogin"]=0;
        market["scriptParameters"]=new JsonObject{[Primary]=war.First,[Secondary]=war.Second};
        var tags=market["tags"] as JsonObject;
        var security=Text(tags?["0"]) is {Length:>0} word?word:"Medium";
        var intensity=captured&&Text(tags?["1"]) is {} kept&&Intensities.Any(i=>i.Tier==kept)?kept:Intensity(marketId);
        market["tags"]=new JsonObject{["0"]=security,["1"]=intensity};
        if(market["services"] is JsonObject services)
        {
            foreach(var (name,_) in services.ToArray())services[name]=name=="missions"?"ok":"unavailable";
            if(!services.ContainsKey("missions"))services["missions"]="ok";
        }
        market["missions"]=new JsonObject{["target"]=false};
        market["activity_type"]=new JsonObject{["0"]="Mercenary"};
        market["bgs_state"]=war.Type;
        return market.ToJsonString()!=before;
    }

    /// <summary>A captured zone whose owner is in no active local war (or that the commander's side secured: <paramref name="keepState"/>, the
    /// owner's war state stays) goes back to the plain settlement members.</summary>
    private static bool Restore(JsonObject market,bool keepState=false)
    {
        var gameplay=Text(market["gameplay"])??"";
        if(Text(market["scenarioCSMName"])!=SettlementScenario&&!gameplay.EndsWith(ZoneSuffix,StringComparison.Ordinal))return false;
        if(gameplay.EndsWith(ZoneSuffix,StringComparison.Ordinal))market["gameplay"]=gameplay[..^ZoneSuffix.Length];
        market["scenarioCSMName"]="";
        market["scriptName"]="Generate_Encounters";market["scriptStartDistance"]=1000;market["scriptParameters"]=new JsonObject();
        if(!keepState&&Text(market["bgs_state"]) is "war" or "civilwar")market["bgs_state"]="none";
        // REC (SettlementStates): a plain settlement's state follows its own bgs_state.
        market["scenarioCSMState"]=SettlementStates.CsmState(Text(market["bgs_state"]));
        if(market["tags"] is JsonObject tags&&Text(tags["0"]) is {} security)market["tags"]=new JsonObject{["0"]=security};
        return true;
    }

    private static string Intensity(ulong marketId)
    {
        var roll=(long)(BodySiteFields.Mix(marketId^0x435A)%(ulong)Intensities.Sum(i=>i.Weight));
        foreach(var (tier,weight) in Intensities){if(roll<weight)return tier;roll-=weight;}
        return Intensities[0].Tier;
    }

    internal static bool IsSpaceZone(JsonObject entry)=>Text(entry["gameplay"]) is {} g&&g.StartsWith("Warzone_",StringComparison.Ordinal)&&!NativeAxZone.IsAxLevel(g);
    internal static (ulong,ulong)? PairOf(JsonObject entry)
        =>entry["scriptParameters"] is JsonObject p&&Id(p[Primary]) is {} a&&Id(p[Secondary]) is {} b?(a,b):null;

    internal static HashSet<ulong> AllSiteIds(JsonObject outer)
    {
        var used=new HashSet<ulong>();
        void Visit(JsonNode? node)
        {
            if(node is JsonObject o){if(Id(o["bodysiteId"]) is {} id)used.Add(id);foreach(var (_,v) in o)Visit(v);}
            else if(node is JsonArray a)foreach(var v in a)Visit(v);
        }
        Visit(outer);
        return used;
    }

    /// <summary>Two Low/Med/High sets for <paramref name="war"/>, each anchored to one body (see the class remarks).</summary>
    private static IEnumerable<JsonObject> SpaceZones(ulong address,JsonObject inner,JsonObject outer,SystemBodySites? sites,Conflict war,HashSet<ulong> used)
    {
        var bodies=AnchorBodies(outer,sites);
        var pairHash=BodySiteFields.Mix(BodySiteFields.Mix(address^war.First)^war.Second);
        var index=0;
        for(var set=0;set<SpaceZoneSets;set++)
        {
            var setHash=BodySiteFields.Mix(pairHash+(ulong)set);
            var anchor=Anchor(bodies,sites,setHash);
            foreach(var tier in new[]{"Low","Med","High"})
            {
                var hash=BodySiteFields.Mix(setHash^(ulong)(++index));
                var (x,y,z)=Offset(hash,bodies.Length>0,anchor.Radius);
                var id=0xC000_0000UL|(BodySiteFields.Mix(hash^0x575A)&0x3FFF_FFFFUL);
                while(!used.Add(id))id=0xC000_0000UL|(BodySiteFields.Mix(id)&0x3FFF_FFFFUL);
                yield return Zone(address,id,tier,$"Warzone_PointRace_{tier}_01",$"$Warzone_PointRace_{tier};",war.First,war.Second,(ulong)anchor.Body<<55|address,anchor.Distance,x,y,z);
            }
        }
    }

    /// <summary>Bodies with a placed surface market: (body id, radius, distance in ls of that market), in body id order. The anchors of a space signal.</summary>
    internal static (uint Body,double Radius,double Distance)[] AnchorBodies(JsonObject outer,SystemBodySites? sites)
    {
        var distances=new Dictionary<ulong,double>();
        if(outer["polities"] is JsonObject polities)
            foreach(var (_,p) in polities)
                if(p is JsonObject polity&&polity["markets"] is JsonObject markets)
                    foreach(var (_,m) in markets)
                        if(m is JsonObject market&&Id(market["id"]) is {} id&&market["distFromSystem"] is JsonValue d&&d.TryGetValue<double>(out var ls))distances[id]=ls;
        return (sites?.Sites??new Dictionary<ulong,BodySite>()).Where(s=>s.Value.Radius>0&&double.IsFinite(s.Value.Radius))
            .GroupBy(s=>s.Value.BodyId).OrderBy(g=>g.Key)
            .Select(g=>(Body:g.Key,Radius:g.First().Value.Radius,Distance:g.Select(s=>distances.GetValueOrDefault(s.Key,0)).Max())).ToArray();
    }

    /// <summary>The anchor of one signal: a body with a placed surface market chosen by <paramref name="setHash"/>, else the main star.</summary>
    internal static (uint Body,double Radius,double Distance) Anchor((uint Body,double Radius,double Distance)[] bodies,SystemBodySites? sites,ulong setHash)
        =>bodies.Length>0?bodies[(int)(setHash%(ulong)bodies.Length)]:(sites?.MainStar??0,0,0);

    /// <summary>The arrival offset from the anchor: 3-8 thousand km above the surface of a body, else 0.6-1.8e9 m from the main star.</summary>
    internal static (double X,double Y,double Z) Offset(ulong hash,bool onBody,double radius)
    {
        var u=(hash&0xFFFF_FFFF)/(double)0x1_0000_0000*2-1;var phi=(hash>>32)/(double)0x1_0000_0000*2*Math.PI;var planar=Math.Sqrt(1-u*u);
        var height=onBody?radius+3e6+BodySiteFields.Mix(hash)%5_000_000UL:6e8+BodySiteFields.Mix(hash)%1_200_000_000UL;
        return (Math.Round(height*planar*Math.Cos(phi),3),Math.Round(height*u,3),Math.Round(height*planar*Math.Sin(phi),3));
    }

    /// <summary>One space signal in the captured member order: a human conflict zone, or (EDO_AX_ZONE_TEST) an AX one with the same shape.</summary>
    internal static JsonObject Zone(ulong address,ulong id,string tier,string scenario,string name,ulong primary,ulong secondary,ulong body,double distance,double x,double y,double z)
    {
        return new JsonObject
        {
            ["bodysiteId"]=id,["bodyrot"]=0,["bodyrotInSpace"]=0,["hidden"]=0,["station"]="",["gameplay"]=scenario,["interiorGameplay"]="",
            ["decoration"]="",["cruiseDecoration"]="",["extraDecoration"]="",["levels"]=new JsonObject(),["bodysiteprototype"]="BodySite",
            ["fssSignalType"]="Body_Human_Weapons",["overrides"]="",["scenarioCSMName"]=scenario,["scenarioCSMState"]="",["dbname"]="",["dust"]="",
            ["difficulty"]="",["audioLayer"]="",["audioMessage"]="",["audioStart"]=null,["audioInterval"]=null,["audioRepeatCount"]=null,
            ["flatteningTextureOverride"]="",["flatteningTextureWidth"]=null,["flatteningTextureHeight"]=null,["encounters"]=new JsonObject(),
            ["movePlayerOnLogin"]=1,["safeDropDistance"]=10000,["distFromSystem"]=Math.Round(distance,6),["scriptName"]=scenario,["scriptStartDistance"]=8000,
            ["scriptParameters"]=new JsonObject{[Primary]=primary,[Secondary]=secondary},["tags"]=new JsonObject{["0"]=tier},["generated"]=true,
            ["activity_type"]=new JsonObject{["0"]="Mercenary"},["activeInstance"]=0,
            ["instances"]=new JsonObject{["0"]=new JsonObject{["arrival"]=new JsonObject
            {
                ["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=body,["posX"]=x,["posY"]=y,["posZ"]=z,["rotX"]=0,["rotY"]=0,["rotZ"]=0,
                ["timestamp"]=null,["state"]="success",
            }}},
            ["name"]=name,
        };
    }

    internal static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    internal static ulong? Id(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<ulong>(out var id)?id
        :node is JsonValue other&&other.GetValueKind()==JsonValueKind.Number&&ulong.TryParse(other.ToJsonString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
    internal static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
}
