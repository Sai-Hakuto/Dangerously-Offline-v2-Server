using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// System levels of a starsystem document. Base values are the unmodified levels the threshold tables are built from;
/// the effective values are the base values times the controlling faction's state modifiers.
/// </summary>
public sealed record SystemLevels(double Wealth,double Security,double StandardOfLiving,double DevelopmentLevel,double TechLevel,
    double BaseWealth,double BaseSecurity,double BaseStandardOfLiving,double BaseDevelopmentLevel)
{
    public static readonly SystemLevels Zero=new(0,0,0,0,0,0,0,0,0);
}

/// <summary>
/// System-level members of the starsystem document that the pack has no direct source for, derived from the pack's
/// Spansh fields. Derivation (47 captured official documents joined with an economy pack; derived constants only):
/// <list type="bullet">
/// <item>Threshold tables are exact functions of four base levels (all 47 official documents): with base wealth W, security S,
/// standard of living L and development D, epStateThresholds anchors are W, W+D, W+D+L (boom end, boom trigger/investment end,
/// investment trigger; negative mirrors for bust/famine), min = -1.15 * top, max = top + 0.15 * W; spStateThresholds anchors are
/// S, S+L, S+L+D (civilliberty end, civilliberty trigger, lockdown trigger), min = -1.15 * top, max = 1.15 * (S+L).</item>
/// <item>Effective wealth/security/standardofliving/developmentlevel = base times the controlling faction's active-state
/// modifiers (<see cref="StateModifiers"/>; exact on every official document whose controller had only these states).</item>
/// <item>Base levels per Spansh security band (LOCAL FIT, official values vary per system): security =
/// <see cref="DailyDigestDocument.SecurityLevel"/> (Anarchy 0), standard of living / development / tech level = the band medians,
/// wealth = a per-band line over log10(population). Unpopulated systems are all zero (a prison government keeps security 127).</item>
/// <item>effects is the same object in every official document: antiGuardian {strength 0.1, body_address = system address, active false}.</item>
/// <item>Market economy ids: several ids per economy name officially (body/station variants); <see cref="EconomyIds"/> holds the
/// most frequent id per (economy, station category).</item>
/// </list>
/// </summary>
public static class StarsystemProfile
{
    /// <summary>Base levels per band: (standard of living, development, tech level) medians and the wealth line (a + b * log10 population).</summary>
    private static readonly Dictionary<string,(double Sol,double Dev,double Tech,double WealthA,double WealthB)> Bands=new(StringComparer.Ordinal)
    {
        ["low"]=(44,43,57,5.1,5.65),["medium"]=(66,71,101,-90.4,22.35),["high"]=(82,125,118,-64.7,17.98),
    };
    /// <summary>Controlling-faction active-state multipliers (wealth, security, standard of living, development) from official base/effective pairs.</summary>
    public static readonly IReadOnlyDictionary<string,(double Wealth,double Security,double Sol,double Dev)> StateModifiers=
        new Dictionary<string,(double,double,double,double)>(StringComparer.Ordinal)
        {
            ["boom"]=(1.1,1,1,1),["expansion"]=(0.7,1,1,1),["civilliberty"]=(1.05,0.8,1.05,1.05),["investment"]=(1.1,1,1.1,1.2),
            ["outbreak"]=(0.9,0.9,0.75,0.9),["publicholiday"]=(1,1,1.3,1),
        };
    public const double MaximumLevel=127;
    /// <summary>
    /// The multipliers of a colony system (<see cref="SystemEconomy.ColonyLevels"/>, online.economy.colonyLevels only): <see cref="StateModifiers"/> plus Drought
    /// (EVIDENCE, capture fit 2026-11-17: wealth 0.9, standard of living 0.9, one colony) and Pirate Attack (POLICY, brief B4: wealth 0.95, security 0.8; the
    /// state comes only from a pirate colony under online.economy.colonyPiracy, or the live schedule). Kept apart from <see cref="StateModifiers"/> so a pack
    /// system in Drought or Pirate Attack serves what it served before (R4); Drought stays colony-only (economy lead, D59).
    /// </summary>
    public static readonly IReadOnlyDictionary<string,(double Wealth,double Security,double Sol,double Dev)> ColonyStateModifiers=
        new Dictionary<string,(double,double,double,double)>(StateModifiers.ToDictionary(pair=>pair.Key,pair=>pair.Value),StringComparer.Ordinal)
        {
            ["drought"]=(0.9,1,0.9,1),["pirateattack"]=(0.95,0.8,1,1),
        };

    public static SystemLevels Levels(SystemEconomy system)
    {
        ArgumentNullException.ThrowIfNull(system);
        if(system.ColonyLevels is {} colony)return ColonyLevels(system,colony);
        var government=StarsystemDocumentBuilder.Government(system.Government);
        if(system.Population is not > 0)
            return government is "prison" or "prisoncolony"?SystemLevels.Zero with{Security=MaximumLevel,BaseSecurity=MaximumLevel}:SystemLevels.Zero;
        var band=StarsystemDocumentBuilder.Code(system.Security);
        var row=Bands.TryGetValue(band,out var known)?known:Bands["low"];
        var security=band=="anarchy"||government=="anarchy"?0:DailyDigestDocument.SecurityLevel(system.Security);
        var wealth=Math.Clamp(Math.Round(row.WealthA+row.WealthB*Math.Log10(system.Population.Value)),0,MaximumLevel);
        var (w,s,l,d)=(1.0,1.0,1.0,1.0);
        foreach(var state in (system.ControllingFaction?.ActiveStates??[]).Select(MarketModel.NormalizeState).Distinct())
            if(StateModifiers.TryGetValue(state,out var m)){w*=m.Wealth;s*=m.Security;l*=m.Sol;d*=m.Dev;}
        return new(Round(wealth*w),Round(security*s),Round(row.Sol*l),Round(row.Dev*d),row.Tech,wealth,security,row.Sol,row.Dev);
    }
    /// <summary>
    /// A colony system (brief A2): served = floor(base) × the controlling faction's state multipliers (<see cref="ColonyStateModifiers"/>), the base levels
    /// unfloored in the threshold anchors, tech level as computed. A colony under Anarchy keeps its computed security (EVIDENCE: captured anarchy colonies
    /// serve 11-65), unlike the band rule.
    /// </summary>
    private static SystemLevels ColonyLevels(SystemEconomy system,ColonyLevels colony)
    {
        var (w,s,l,d)=(1.0,1.0,1.0,1.0);
        foreach(var state in (system.ControllingFaction?.ActiveStates??[]).Select(MarketModel.NormalizeState).Distinct())
            if(ColonyStateModifiers.TryGetValue(state,out var m)){w*=m.Wealth;s*=m.Security;l*=m.Sol;d*=m.Dev;}
        return new(Round(Math.Floor(colony.Wealth)*w),Round(Math.Floor(colony.Security)*s),Round(Math.Floor(colony.StandardOfLiving)*l),Round(Math.Floor(colony.Development)*d),
            colony.Tech,colony.Wealth,colony.Security,colony.StandardOfLiving,colony.Development);
    }
    private static double Round(double value)=>Math.Round(value,2)+0.0;   // +0.0 turns -0 into 0

    /// <summary>Writes "epStateThresholds" and "spStateThresholds" (see the class summary for the anchors).</summary>
    public static void WriteThresholds(Utf8JsonWriter writer,SystemLevels levels)
    {
        var (w,s,l,d)=(levels.BaseWealth,levels.BaseSecurity,levels.BaseStandardOfLiving,levels.BaseDevelopmentLevel);
        var (e1,e2)=(w+d,w+d+l);
        writer.WriteStartObject("epStateThresholds");
        writer.WriteNumber("min",Round(-1.15*e2));
        writer.WriteStartObject("states");
        State(writer,"famine","famine","bust",-e2,-e1);State(writer,"bust","famine",null,-e1,-w);
        State(writer,"boom",null,"investment",e1,w);State(writer,"investment","boom","investment",e2,e1);
        writer.WriteEndObject();
        writer.WriteNumber("max",Round(e2+0.15*w));
        writer.WriteEndObject();
        var (s1,s2)=(s+l,s+l+d);
        writer.WriteStartObject("spStateThresholds");
        writer.WriteNumber("min",Round(-1.15*s2));
        writer.WriteStartObject("states");
        State(writer,"lockdown","lockdown","civilunrest",-s2,-s1);State(writer,"civilunrest","lockdown",null,-s1,-s);
        State(writer,"civilliberty",null,"civilliberty",s1,s);
        writer.WriteEndObject();
        writer.WriteNumber("max",Round(1.15*s1));
        writer.WriteEndObject();
    }
    private static void State(Utf8JsonWriter writer,string name,string? lower,string? higher,double trigger,double end)
    {
        writer.WriteStartObject(name);
        writer.WriteString("name",name);
        if(lower is null)writer.WriteNull("nextLower");else writer.WriteString("nextLower",lower);
        if(higher is null)writer.WriteNull("nextHigher");else writer.WriteString("nextHigher",higher);
        writer.WriteNumber("trigger",Round(trigger));writer.WriteNumber("end",Round(end));
        writer.WriteEndObject();
    }

    /// <summary>Writes the constant "effects" object (identical in every official document apart from body_address = the system address).</summary>
    public static void WriteEffects(Utf8JsonWriter writer,ulong address)
    {
        writer.WriteStartObject("effects");
        writer.WriteStartObject("antiGuardian");
        writer.WriteNumber("strength",0.1);writer.WriteNumber("body_address",address);writer.WriteBoolean("active",false);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Spansh economy name → official document name (other spellings are the Spansh name without spaces).</summary>
    public static readonly IReadOnlyDictionary<string,string> EconomyNames=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {["Agriculture"]="Agri",["High Tech"]="HighTech",["Private Enterprise"]="Carrier"};
    /// <summary>
    /// Official economy id per (document economy name, station category); "" is the economy's fallback. Most frequent id per pair over
    /// 4,600 captured market economies (official ids vary with the station's body; settlements and carriers dominate the counts).
    /// </summary>
    public static readonly IReadOnlyDictionary<string,IReadOnlyDictionary<string,uint>> EconomyIds=new Dictionary<string,IReadOnlyDictionary<string,uint>>(StringComparer.Ordinal)
    {
        ["Agri"]=Ids(("starport",15),("outpost",16),("planetary",158),("settlement",16),("depot",158),("",16)),
        ["Colony"]=Ids(("planetary",85),("poi",111),("depot",107),("",110)),
        ["Extraction"]=Ids(("starport",57),("outpost",56),("planetary",98),("settlement",53),("poi",98),("depot",154),("",53)),
        ["HighTech"]=Ids(("starport",27),("outpost",26),("planetary",90),("settlement",26),("poi",90),("megaship",25),("depot",156),("",26)),
        ["Industrial"]=Ids(("starport",33),("outpost",34),("planetary",113),("settlement",161),("poi",113),("depot",168),("",161)),
        ["Military"]=Ids(("starport",67),("outpost",68),("planetary",101),("settlement",70),("poi",101),("",70)),
        ["Refinery"]=Ids(("starport",46),("outpost",48),("planetary",93),("poi",95),("",48)),
        ["Tourism"]=Ids(("starport",78),("outpost",74),("planetary",86),("settlement",166),("",166)),
        ["Terraforming"]=Ids(("",81)),["Service"]=Ids(("",137)),["Rescue"]=Ids(("",134)),["Prison"]=Ids(("",152)),["Carrier"]=Ids(("",136)),
    };
    private static IReadOnlyDictionary<string,uint> Ids(params (string Category,uint Id)[] ids)=>ids.ToDictionary(item=>item.Category,item=>item.Id,StringComparer.Ordinal);

    /// <summary>Station category of a document poiType for <see cref="EconomyIds"/>.</summary>
    public static string Category(string poiType)=>poiType switch
    {
        "starport"=>"starport",
        "outpost"=>"outpost",
        "dockablePlanetStation"=>"planetary",
        "onFootSettlement"=>"settlement",
        "gameplayPOI"=>"poi",
        "megaship"=>"megaship",
        "planetaryConstructionDepot" or "spaceConstructionDepot"=>"depot",
        _=>"",
    };

    /// <summary>
    /// Document economies of one market: the pack's economies (or its primary economy at proportion 1 when the map is empty), named and
    /// numbered per <see cref="EconomyNames"/>/<see cref="EconomyIds"/>; economies without a known id are left out. Proportions above 1 are percentages.
    /// </summary>
    public static IReadOnlyList<EconomyShare> MarketEconomies(EconomyMarket market,string poiType)
    {
        IEnumerable<KeyValuePair<string,double>> source=market.Economies.Count>0?market.Economies
            :market.PrimaryEconomy.Length>0?[KeyValuePair.Create(market.PrimaryEconomy,1.0)]:[];
        var category=Category(poiType);
        var output=new List<EconomyShare>();
        foreach(var (spansh,proportion) in source)
        {
            var name=EconomyNames.TryGetValue(spansh,out var mapped)?mapped:new string(spansh.Where(char.IsAsciiLetter).ToArray());
            if(!EconomyIds.TryGetValue(name,out var ids)||!(ids.TryGetValue(category,out var id)||ids.TryGetValue("",out id)))continue;
            if(output.Any(share=>share.Id==id.ToString(System.Globalization.CultureInfo.InvariantCulture)))continue;
            output.Add(new(id.ToString(System.Globalization.CultureInfo.InvariantCulture),name,proportion>1?proportion/100:proportion));
        }
        return output;
    }

    /// <summary>tw_rescueMarket: the system has a market whose economy is Rescue (one official true, on a system with a rescue megaship; false on the 46 others).</summary>
    public static bool RescueMarket(SystemEconomy system)=>system.Markets.Any(market=>StarsystemDocumentBuilder.Code(market.PrimaryEconomy)=="rescue"
        ||market.Economies.Keys.Any(key=>StarsystemDocumentBuilder.Code(key)=="rescue"));

    /// <summary>
    /// Powerplay 2 power ids by Spansh name. The 40 captured systems cover eight leaders.
    /// The staged powerplay-20261027/powers.json confirms the full roster including the other four.
    /// </summary>
    public static readonly IReadOnlyDictionary<string,uint> PowerIds=new Dictionary<string,uint>(StringComparer.OrdinalIgnoreCase)
    {
        ["A. Lavigny-Duval"]=200010,["Aisling Duval"]=200020,["Edmund Mahon"]=200060,["Felicia Winters"]=200070,["Yuri Grom"]=200100,
        ["Archon Delaine"]=200030,["Denton Patreus"]=200050,["Li Yong-Rui"]=200080,["Pranav Antal"]=200090,
        ["Zemina Torval"]=200120,["Nakato Kaine"]=200130,["Jerome Archer"]=200140,
    };
    /// <summary>Spansh powerState → official powerplay_v2 state (other states, e.g. Unoccupied, write powerplay_v2 null).</summary>
    public static readonly IReadOnlyDictionary<string,string> PowerStates=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {["Exploited"]="POWERPLAY_STATE_EXPLOITED",["Fortified"]="POWERPLAY_STATE_FORTIFIED",["Stronghold"]="POWERPLAY_STATE_STRONGHOLD"};

    /// <summary>
    /// Writes "powerplay_v2": {power_id, state} for a controlled system with a known power and state, else null. The legacy "powerplay"
    /// member is not written (absent or null in 24 of 47 official documents; its ids are a separate table).
    /// </summary>
    public static void WritePowerplay(Utf8JsonWriter writer,SystemEconomy system)
    {
        if(PowerIds.TryGetValue(system.ControllingPower,out var id)&&PowerStates.TryGetValue(system.PowerState,out var state))
        {
            writer.WriteStartObject("powerplay_v2");writer.WriteNumber("power_id",id);writer.WriteString("state",state);writer.WriteEndObject();
        }
        else writer.WriteNull("powerplay_v2");
    }

    /// <summary>Wildcard factions per document (20 in every official document).</summary>
    public const int WildcardCount=20;
    /// <summary>Home radius (ly) of wildcard candidates (official wildcard homes lie 8..445 ly away, median 153).</summary>
    public const double WildcardRadius=250;

    /// <summary>
    /// LOCAL POLICY wildcard factions: officially 20 factions not present in the system, homed 8..445 ly away (identity not reproducible).
    /// Here: index entries homed within <see cref="WildcardRadius"/> ly, not listed in the system, ordered by SHA-256(address, name), first
    /// <see cref="WildcardCount"/>. Empty without an index with home coordinates or without system coordinates.
    /// </summary>
    public static IReadOnlyList<FactionIndexEntry> Wildcards(SystemEconomy system,FactionIdPolicy policy,IReadOnlySet<string> listed)
    {
        var index=policy.Index;
        if(index is null||system.Coords is not {} point)return [];
        return index.Near(point,WildcardRadius).Where(entry=>!listed.Contains(entry.Name)&&policy.Id(entry.Name) is not null)
            .OrderBy(entry=>Rank(system.Address,entry.Name)).ThenBy(entry=>entry.Name,StringComparer.Ordinal).Take(WildcardCount).ToArray();
    }
    private static ulong Rank(ulong address,string name)
    {
        var bytes=Encoding.UTF8.GetBytes(address.ToString(System.Globalization.CultureInfo.InvariantCulture)+"|"+name);
        return BitConverter.ToUInt64(SHA256.HashData(bytes),0);
    }
}
