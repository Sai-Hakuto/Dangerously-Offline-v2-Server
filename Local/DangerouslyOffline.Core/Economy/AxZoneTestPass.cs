using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// OWNER TEST AID (EDO_AX_ZONE_TEST, default off; docs/THARGOID-SPAWN.md section 8): one Thargoid "AX conflict zone" signal in one chosen system, to find out
/// whether the client shows it, drops in, requests the scenario and spawns anything by itself. Value <c>&lt;systemId64&gt;</c> or <c>&lt;systemId64&gt;:&lt;Tier&gt;</c>,
/// Tier one of Low, Med, High, VeryHigh (default Low). Absent, empty or invalid is off; an invalid value logs one refusal line.
/// <para>EVIDENCE (static, nothing tried in game): the client Lua <c>Warzone_TG_{01,Low,Med,High,VeryHigh}</c> exists and the localisation keys <c>warzone_tg_*</c> title
/// the signal "AX Conflict Zone [... Intensity]". INFERRED: the signal is an <c>unownedSettlements</c> BodySite entry shaped like the human zone
/// (<see cref="ConflictZones.Zone"/>) with the Thargoid script. UNKNOWN: whether the client lists it, whether a drop-in requests <c>Warzone_TG_*</c>, and whether the
/// scenario spawns anything without server groups (see <see cref="ThargoidScenarioTest"/> scene <c>axzone</c>).</para>
/// </summary>
internal static class AxZoneTestPass
{
    internal const string Variable="EDO_AX_ZONE_TEST";
    /// <summary>The scenario name prefix; the entry's scenarioCSMName and scriptName are this plus the tier.</summary>
    internal const string ScenarioPrefix="Warzone_TG_";
    /// <summary>
    /// The entry's gameplay in the rollback modes (<see cref="NativeAxZoneMode.Prototype"/>, <see cref="NativeAxZoneMode.Off"/>): the 2026-11-17 choice. gameplay
    /// names a level (all 72 distinct gameplay values of the official captures resolve to client levels; served-lint); Warzone_TG_Low/Med/High/VeryHigh are
    /// Lua only, so they never go there (the "MissingItem" crash class of the v47 engineer base).
    /// <para>Since 2026-11-18 (docs/TW-WAR-BOARDS-SPEC.md section 13) the default mode serves the tier's own level and state machine,
    /// <c>Warzone_AX_&lt;Tier&gt;</c> (<see cref="NativeAxZone.Level"/>; CLIENT: item + level each, the tier scripts' states and capital-ship markers; the
    /// 2026-11-17 search missed them because they are not named Warzone_TG). Owner test W8b checks it in game.</para>
    /// </summary>
    internal const string Gameplay=NativeAxZone.PrototypeLevel;
    private static readonly string[] Tiers=["Low","Med","High","VeryHigh"];

    /// <summary>The chosen system and tier. One instance per process in production, so the first-application line is once per process.</summary>
    internal sealed class Selection(ulong address,string tier)
    {
        internal ulong Address{get;}=address;
        internal string Tier{get;}=tier;
        internal string Scenario=>ScenarioPrefix+Tier;
        private int announced,skipped;
        internal bool FirstApplication()=>Interlocked.Exchange(ref announced,1)==0;
        internal bool FirstSkip()=>Interlocked.Exchange(ref skipped,1)==0;
    }

    /// <summary>The selection of a switch value, or null: off (absent, empty or not recognised).</summary>
    internal static Selection? Parse(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return null;
        var parts=value.Trim().Split(':');
        if(parts.Length>2)return null;
        var digits=parts[0].Trim();
        if(digits.Length==0||!digits.All(char.IsAsciiDigit)||!ulong.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var address)
            ||address==0||address>FactionIdentity.SystemMask)return null;
        var tier="Low";
        if(parts.Length==2)
        {
            var asked=parts[1].Trim();
            tier=asked.Equals("all",StringComparison.OrdinalIgnoreCase)?"all":Tiers.FirstOrDefault(t=>t.Equals(asked,StringComparison.OrdinalIgnoreCase))!;
            if(tier is null)return null;
        }
        return new(address,tier);
    }

    private static readonly Lazy<Selection?> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's selection, read once per process.</summary>
    internal static Selection? FromEnvironment()=>environment.Value;

    /// <summary><see cref="Parse"/> with one refusal line for a value that is set but not recognised (the value itself is not logged).</summary>
    internal static Selection? FromValue(string? value)
    {
        var selected=Parse(value);
        if(selected is null&&!string.IsNullOrWhiteSpace(value))
            OfflineDiagnostics.Current?.Write("warning","scenario","ax-zone-test.invalid","The AX zone test value is not recognised; the test stays off.",
                new Dictionary<string,string?>{["variable"]=Variable,["length"]=value.Length.ToString(CultureInfo.InvariantCulture)});
        return selected;
    }

    /// <summary>
    /// The second side of every AX zone: the Thargoids (superpower id 9; CLIENT <c>faction_thargoid</c> "Thargoids", CAPTURE: the Thargoid victim faction of
    /// <c>npc/kill</c> and the daily digest's superpower map). Before 2026-11-18 the controlling faction was served twice and the HUD read "&lt;faction&gt; vs
    /// &lt;faction&gt;" (owner report, TEST, Deciat). That the HUD resolves 9 to "Thargoids" is INFERRED (docs/TW-WAR-BOARDS-SPEC.md section 7; owner test W6).
    /// </summary>
    internal const ulong ThargoidSide=NativeAxBonds.ThargoidFactionId;

    /// <summary>
    /// The document with the one AX zone added when it is the chosen system's, else the same instance. Idempotent: a document that already carries a
    /// <c>Warzone_TG_*</c> entry (a natural zone of the war world, or an earlier pass) is returned unchanged. <paramref name="sites"/> gives the anchor body
    /// (null: the main star falls back to body 0).
    /// </summary>
    internal static StarsystemDocument Apply(StarsystemDocument document,Selection? selection,SystemBodySites? sites,long nowUnixSeconds,NativeAxZoneMode? mode=null)
    {
        if(selection is null||document.Address!=selection.Address)return document;
        return Apply(document,selection.Tier=="all"?Tiers:[selection.Tier],sites,nowUnixSeconds,selection,mode??NativeAxZone.Mode);
    }
    /// <summary>
    /// The natural AX zones of a war system (EDO_TW_WORLD, docs/TW-WAR-BOARDS-SPEC.md section 7): one zone per tier (at most <see cref="NativeAxZones.MaximumZones"/>),
    /// each with its own bodysite id and offset. Idempotent as <see cref="Apply(StarsystemDocument,Selection?,SystemBodySites?,long)"/>.
    /// </summary>
    internal static StarsystemDocument ApplyNatural(StarsystemDocument document,IReadOnlyList<string> tiers,SystemBodySites? sites,long nowUnixSeconds,NativeAxZoneMode? mode=null)=>
        tiers.Count==0?document:Apply(document,[..tiers.Take(NativeAxZones.MaximumZones)],sites,nowUnixSeconds,null,mode??NativeAxZone.Mode);

    private static StarsystemDocument Apply(StarsystemDocument document,IReadOnlyList<string> tiers,SystemBodySites? sites,long nowUnixSeconds,Selection? test,NativeAxZoneMode mode)
    {
        try
        {
            var json=Apply(document.Json,document.Address,tiers,sites,nowUnixSeconds,test,mode,out var stamp);
            return ReferenceEquals(json,document.Json)?document:document with{Json=json,LastChanged=stamp??document.LastChanged};
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","scenario",test is null?"ax-zones.failed":"ax-zone-test.failed","The AX zone could not be written; the plain document is served.",
                new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return document;
        }
    }

    private static string Apply(string json,ulong address,IReadOnlyList<string> tiers,SystemBodySites? sites,long nowUnixSeconds,Selection? test,NativeAxZoneMode mode,
        out long? lastChanged)
    {
        lastChanged=null;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        if(outer["unownedSettlements"] is JsonObject existing
            &&existing.Select(p=>p.Value).OfType<JsonObject>().Any(u=>ConflictZones.Text(u["scriptName"]) is {} script&&script.StartsWith(ScenarioPrefix,StringComparison.Ordinal)))
        {
            if(test is not null&&test.FirstSkip())
                OfflineDiagnostics.Current?.Write("info","scenario","ax-zone-test.natural","The chosen system already has AX zones (the Thargoid world); the test adds none.",
                    new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)});
            return json;
        }
        if(ConflictZones.Id(inner["minorfaction_id"]) is not {} faction)
        {
            if(test is not null&&test.FirstSkip())
                OfflineDiagnostics.Current?.Write("warning","scenario","ax-zone-test.skipped","The chosen system has no controlling faction; no AX zone is added.",
                    new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)});
            return json;
        }
        var unowned=outer["unownedSettlements"] as JsonObject;
        var used=ConflictZones.AllSiteIds(outer);
        var bodies=ConflictZones.AnchorBodies(outer,sites);
        var setHash=BodySiteFields.Mix(BodySiteFields.Mix(address^0x4158_5A54UL)^faction);
        var anchor=ConflictZones.Anchor(bodies,sites,setHash);
        if(unowned is null)outer["unownedSettlements"]=unowned=new JsonObject();
        var ids=new List<ulong>();
        for(var index=0;index<tiers.Count;index++)
        {
            var tier=tiers[index];var scenario=ScenarioPrefix+tier;
            // Zone 0 keeps the single test zone's hash; each further zone its own, so ids and offsets differ.
            var hash=BodySiteFields.Mix(setHash^(1UL+(ulong)index*0x9E37UL));
            var (x,y,z)=ConflictZones.Offset(hash,bodies.Length>0,anchor.Radius);
            var id=0xC000_0000UL|(BodySiteFields.Mix(hash^0x4158)&0x3FFF_FFFFUL);
            while(!used.Add(id))id=0xC000_0000UL|(BodySiteFields.Mix(id)&0x3FFF_FFFFUL);
            var zone=ConflictZones.Zone(address,id,tier,scenario,"$"+scenario+";",faction,ThargoidSide,(ulong)anchor.Body<<55|address,anchor.Distance,x,y,z);
            // The tier's level and state machine (default), or the 2026-11-18 entry (rollback modes); scriptName stays the tier's Lua (the RPC136 name).
            zone["gameplay"]=NativeAxZone.Level(tier,mode);
            zone["scenarioCSMName"]=NativeAxZone.StateMachine(tier,mode);
            var key=unowned.Count;
            while(unowned.ContainsKey(key.ToString(CultureInfo.InvariantCulture)))key++;
            unowned[key.ToString(CultureInfo.InvariantCulture)]=zone;
            ids.Add(id);
        }
        if(ConflictZones.Id(inner["lastChanged"]) is {} last
            // The tier levels fold a marker, so a client holding the 2026-11-18 copy (same ids, prototype level) fetches the new one; the rollback modes keep that stamp.
            &&ConflictZones.Bump((long)last,ids.Aggregate(BodySiteFields.Mix(address)^(mode==NativeAxZoneMode.Tiers?0x5449_4552_5331UL:0UL),
                (fold,id)=>BodySiteFields.Mix(fold^id)),nowUnixSeconds) is {} bumped)
        {inner["lastChanged"]=bumped;lastChanged=bumped;}
        if(test is not null&&test.FirstApplication())
            OfflineDiagnostics.Current?.Write("warning","scenario","ax-zone-test.on","AX zone test is on (owner test aid): the chosen AX levels are served in the selected system.",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),["tier"]=test.Tier,
                    ["bodysiteId"]=ids[0].ToString(CultureInfo.InvariantCulture)});
        return root.ToJsonString(ConflictZones.Options);
    }
}
