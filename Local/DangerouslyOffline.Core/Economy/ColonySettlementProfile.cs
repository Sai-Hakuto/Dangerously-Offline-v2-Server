using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// What a finished colony Odyssey settlement serves beyond its shape (colonisation phase (d); docs/COLONISATION-SECONDARY-TEST-MATRIX.md section 12).
/// <para>EVIDENCE: 115 distinct finished colony onFootSettlement entries (268 served copies) of 19 templates in private official starsystem captures to
/// 2026-11-17, every one in a colonised system (isColonised true):</para>
/// <list type="bullet">
/// <item>economies: the template's own economy only (catalogue <c>marketEffects.marketEconomy</c>, 28 of 28 settlement templates name their family), at
/// 1.0 or boosted: Agri 1.0 (21), Military 1.0 (14), Tourism 1.0 (2), Industrial 1.4 (25), Extraction 1.4 (25) or 1.8 (4), HighTech 1.0 (13) or 1.4 (11).
/// That is <see cref="ColonyPortEconomy.Of"/> for a fixed-economy template (no body share, D48). Never below 1.0 (POLICY floor here: the port rule's
/// reduction of Agriculture on an icy body was never seen on a settlement).</item>
/// <item>services: dock, contacts, commodities, refuel, repair, rearm, missionsgenerated, autodock, stationmenu, missions, engineer on 114 of 115 (the
/// 115th is an offline settlement, everything "unavailable"); exploration (Universal Cartographics) on Research Bio settlements only (23 of 24, the
/// 24th the offline one; 0 of 91 other families); blackmarket by the owner's government, not by family: absent under Corporate (0 of 50), Patronage
/// (0 of 8) and Feudal (0 of 1), present under Democracy, Cooperative, Confederacy, Anarchy and Communism (56 of 56); searchrescue on every
/// non-anarchy settlement (111 of 111 online), absent under Anarchy (0 of 3); facilitator on 24 of 115, in low-security and anarchy systems only.</item>
/// <item>activity_type: Trader, plus Smuggler exactly when the black market is listed (115 of 115).</item>
/// <item>difficulty and tags per settlement, not per system (one system of security 106 serves high 12, medium 8, low 4): high/Hard 33, medium/Medium
/// 47, low/Easy 23, none ("" and {}) 12.</item>
/// <item>economy ids: the colony-settlement ids, not the ordinary settlement ones: HighTech 156 (24 of 24), Military 167 (14 of 14), Tourism 166 (2 of
/// 2), Industrial 168 (11 of 25), Extraction 164 (9 of 29), Agri 157 (8 of 21); the most frequent per name is served.</item>
/// </list>
/// <para>POLICY: facilitator is not served (the host keeps no system security level for a colony); the difficulty is a stable draw from the market id
/// over the 103 captured settlements with a tier (the 12 without one are left out: a settlement with guards is the gameplay asked for); the mission
/// board follows the port's switch (<see cref="ColonyDepotSite.Missions"/>).</para>
/// </summary>
public static class ColonySettlementProfile
{
    private static readonly Regex Template=new(@"^Settlement_(Agriculture|Extraction|Industrial|Military|Research_Bio|Tourism)_([SML])_0\d\d$",RegexOptions.CultureInvariant);

    /// <summary>The template's family (Agriculture, Extraction, Industrial, Military, Research_Bio, Tourism), or null for anything else.</summary>
    public static string? Family(string template)=>Template.Match(template??"") is {Success:true} match?match.Groups[1].Value:null;

    /// <summary>The settlement's economies, never below <see cref="ColonyPortEconomy.Base"/> (see the class summary).</summary>
    public static IReadOnlyList<(string Economy,double Proportion)> Economies(IReadOnlyList<(string Economy,double Proportion)> computed)=>
        computed.Select(item=>(item.Economy,Math.Max(ColonyPortEconomy.Base,item.Proportion))).OrderByDescending(item=>item.Item2).ThenBy(item=>item.Economy,StringComparer.Ordinal).ToArray();

    /// <summary>The pack economy map (percentages, as the port's EconomyMap), Colony 100 without economies.</summary>
    public static IReadOnlyDictionary<string,double> EconomyMap(ColonyDepotSite site)=>site.Economies.Count>0
        ?site.Economies.GroupBy(item=>item.Economy).ToDictionary(group=>group.Key,group=>Math.Round(group.First().Proportion*100,2))
        :new Dictionary<string,double>{["Colony"]=100};
    public static string PrimaryEconomy(ColonyDepotSite site)=>site.Economies.Count>0?site.Economies[0].Economy:"Colony";

    /// <summary>EVIDENCE: the colony-settlement economy ids (class summary); an economy outside them takes the builder's settlement id.</summary>
    private static readonly IReadOnlyDictionary<string,string> EconomyIds=new Dictionary<string,string>(StringComparer.Ordinal)
        {["Agri"]="157",["Extraction"]="164",["Industrial"]="168",["HighTech"]="156",["Military"]="167",["Tourism"]="166"};

    /// <summary>The document <c>economies</c> member: {id: {name, proportion}} with official names (Agri, HighTech); without economies the earlier
    /// Colony 1 (id 107).</summary>
    public static JsonObject DocumentEconomies(ColonyDepotSite site)
    {
        if(site.Economies.Count==0)return new JsonObject{["107"]=new JsonObject{["name"]="Colony",["proportion"]=1}};
        var output=new JsonObject();
        foreach(var (economy,proportion) in site.Economies)
        {
            var name=StarsystemProfile.EconomyNames.TryGetValue(economy,out var mapped)?mapped:new string(economy.Where(char.IsAsciiLetter).ToArray());
            var id=EconomyIds.TryGetValue(name,out var known)?known
                :StarsystemProfile.EconomyIds.TryGetValue(name,out var ids)&&(ids.TryGetValue("settlement",out var number)||ids.TryGetValue("",out number))
                    ?number.ToString(CultureInfo.InvariantCulture):null;
            if(id is null||output.ContainsKey(id))continue;
            output[id]=new JsonObject{["name"]=name,["proportion"]=Math.Round(proportion,2)};
        }
        return output;
    }

    private static string Government(ColonyDepotSite site)
    {
        var key=new string((site.OwnerGovernment??"").Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
        return key.StartsWith("government",StringComparison.Ordinal)?key[10..]:key;
    }
    /// <summary>EVIDENCE: no black market under Corporate, Patronage or Feudal (0 of 59), one under every other captured government (56 of 56).</summary>
    public static bool BlackMarket(ColonyDepotSite site)=>Government(site) is not ("corporate" or "patronage" or "feudal");
    /// <summary>EVIDENCE: search and rescue on every online non-anarchy settlement (111 of 111), never under Anarchy (0 of 3).</summary>
    public static bool SearchRescue(ColonyDepotSite site)=>Government(site)!="anarchy";
    /// <summary>EVIDENCE: Universal Cartographics on Research Bio settlements only (23 of 23 online; 0 of 91 others).</summary>
    public static bool Cartographics(ColonyDepotSite site)=>Family(site.Template)=="Research_Bio";

    /// <summary>The document services in the captured member order (class summary).</summary>
    public static JsonObject DocumentServices(ColonyDepotSite site)
    {
        var services=new JsonObject{["dock"]="ok",["contacts"]="ok"};
        if(Cartographics(site))services["exploration"]="ok";
        foreach(var key in new[]{"commodities","refuel","repair","rearm"})services[key]="ok";
        if(site.Missions)services["missionsgenerated"]="ok";
        services["autodock"]="ok";services["stationmenu"]="ok";
        if(site.Missions)services["missions"]="ok";
        services["engineer"]="ok";
        if(BlackMarket(site))services["blackmarket"]="ok";
        if(SearchRescue(site))services["searchrescue"]="ok";
        return services;
    }
    /// <summary>The same set as pack service names (EconomyMappers.DocumentServices), so market routes, black-market trades and cartographic sales agree
    /// with the document.</summary>
    public static IReadOnlyList<string> PackServices(ColonyDepotSite site)
    {
        var services=new List<string>(ColonyDepots.SettlementServices){"Workshop"};
        if(Cartographics(site))services.Add("Universal Cartographics");
        if(site.Missions){services.Add("Missions");services.Add("Missions Generated");}
        if(BlackMarket(site))services.Add("Black Market");
        if(SearchRescue(site))services.Add("Search and Rescue");
        return services;
    }
    /// <summary>activity_type: Trader, then Smuggler with a black market (EVIDENCE 115 of 115).</summary>
    public static JsonObject Activity(ColonyDepotSite site)=>BlackMarket(site)?new JsonObject{["0"]="Trader",["1"]="Smuggler"}:new JsonObject{["0"]="Trader"};

    /// <summary>The settlement's security tier (difficulty string, tag): a stable draw from the market id over the captured spread high 33, medium 47,
    /// low 23 (POLICY, class summary).</summary>
    public static (string Difficulty,string Tag) Difficulty(ulong marketId)
    {
        var z=marketId+0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;z^=z>>31;
        var draw=(int)(z%103);
        return draw<33?("$PLANET_security_status_high;","Hard"):draw<80?("$PLANET_security_status_medium;","Medium"):("$PLANET_security_status_low;","Easy");
    }
}
