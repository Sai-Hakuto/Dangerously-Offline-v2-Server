using System.Text.RegularExpressions;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The economies of a colony's primary port by its host body (docs/COLONISATION-LIBRARY-AUDIT.md section 3).
/// <para>CLIENT TEXT (334925 localisation, Pilot's Handbook "Economy Overrides" and "System Characteristics"): a facility with a market that does not start
/// with a specific economy derives one from the body it is on or orbiting, and the sets combine (a ringed rocky body: Refinery and Extraction); boosting and
/// reducing characteristics strengthen or weaken an economy.</para>
/// <para>EVIDENCE (private captures: 46 finished colony ports without any colonisation link, joined by body name with the public body data of their
/// systems): this rule reproduces the served <c>economies</c> exactly for 42 of 46, and for 41 of the 43 whose body is known. The two misses there are
/// Scientific outposts at 1.4 instead of 1.0, on bodies with geological or biological signals, which the host's body data does not carry.
/// Measured values: a class economy is served at 1.0, plus 0.4 per matching boosting characteristic (a young Orbis at a red dwarf: Military 1.0; an
/// icy body: Industrial 1.4, boosted by the system's resources; a ringed icy body with volcanism: Extraction 1.8). A template with its own economy
/// (catalogue <c>marketEconomy</c> not Colony: Industrial, Scientific, Military, Criminal outposts, the asteroid base, the E-J industrial and
/// scientific planetary ports) keeps that one economy, boosted the same way (an Industrial outpost at a K star: Industrial 1.4, no Military).</para>
/// <para>POLICY: a system whose resource level is unknown counts as major/pristine (every captured young port shows the boosted 1.4 on Industrial,
/// Refinery and Extraction); a reducing characteristic subtracts 0.4 (magnitude never captured), never below <see cref="Floor"/>; geological and
/// biological signals are not evaluated (absent from the body data). An unknown host body keeps Colony (production-economy spec D46).</para>
/// </summary>
public static class ColonyPortEconomy
{
    /// <summary>A class economy's served proportion before characteristics, the step per characteristic and the lowest value (POLICY).</summary>
    public const double Base=1.0,Step=0.4,Floor=0.2;

    /// <summary>The catalogue <c>marketEffects.marketEconomy</c> token ("$market_effects_economy_HighTech;") as a pack economy name; Colony, an empty
    /// or unknown token: "Colony". Contraband is served as Service (EVIDENCE: the captured Criminal outposts list Service).</summary>
    public static string PackEconomy(string token)=>Regex.Match(token??"",@"^\$market_effects_economy_([A-Za-z]+);$").Groups[1].Value switch
    {
        "Agri"=>"Agriculture","HighTech"=>"High Tech","Industrial"=>"Industrial","Military"=>"Military","Extraction"=>"Extraction",
        "Refinery"=>"Refinery","Tourism"=>"Tourism","Terraforming"=>"Terraforming","Contraband"=>"Service",_=>"Colony",
    };

    /// <summary>
    /// The port's economies (pack names) with their served proportions, highest first (ties by name). <paramref name="host"/> is the body the port
    /// orbits or stands on (null: unknown); <paramref name="system"/> every body of the system the host knows (for the resource level and exotic stars).
    /// </summary>
    public static IReadOnlyList<(string Economy,double Proportion)> Of(string catalogueEconomy,GalaxyBody? host,IReadOnlyList<GalaxyBody> system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var own=PackEconomy(catalogueEconomy);
        HashSet<string> members;
        if(own!="Colony")members=[own];
        else if(host is null||Classes(host) is not {} classes)return [("Colony",Base)];
        else
        {
            members=[..classes];
            if(host.Rings is {Count:>0})members.Add("Extraction");
            if(Terraformable(host)&&host.Kind==NativeBodyKind.Planet){members.Add("Agriculture");members.Add("Terraforming");}
        }
        var reserve=Reserve(system);
        return members.Select(economy=>(Economy:economy,Proportion:Math.Round(Math.Max(Floor,Base+Step*(Boosts(economy,host,system,reserve)-Reductions(economy,host,reserve))),2)))
            .OrderByDescending(item=>item.Proportion).ThenBy(item=>item.Economy,StringComparer.Ordinal).ToArray();
    }

    /// <summary>The class set of a host body (client text "Economy Overrides"); null for a body without a known class.</summary>
    internal static IReadOnlyList<string>? Classes(GalaxyBody body)
    {
        if(body.Kind==NativeBodyKind.Star)return ExoticStar(body)?["High Tech","Tourism"]:["Military"];
        if(body.Kind!=NativeBodyKind.Planet||body.PlanetClass is not {Length:>0} name)return null;
        var text=name.ToLowerInvariant();
        if(text.Contains("earth"))return ["Agriculture","High Tech","Military","Tourism"];
        if(text.Contains("water world"))return ["Agriculture","Tourism"];
        if(text.Contains("ammonia world"))return ["High Tech","Tourism"];
        if(text.Contains("gas giant")||text.Contains("water giant"))return ["High Tech","Industrial"];
        if(text.Contains("metal"))return ["Extraction"];   // "High metal content body", "Metal rich body"
        if(text.Contains("rocky ice"))return ["Industrial","Refinery"];
        if(text.Contains("rocky"))return ["Refinery"];
        if(text.Contains("icy"))return ["Industrial"];
        return null;
    }

    /// <summary>Black holes, neutron stars and white dwarfs (journal StarType H, SupermassiveBlackHole, N, D*).</summary>
    internal static bool ExoticStar(GalaxyBody body)=>body.StarType is {Length:>0} type&&(type is "H" or "N" or "SupermassiveBlackHole"||type.StartsWith('D'));

    private enum ResourceLevel{Unknown,Rich,Common,Poor}
    /// <summary>The system's resource level from the bodies' ReserveLevel: any low/depleted value is poor, else any major/pristine value rich.</summary>
    private static ResourceLevel Reserve(IReadOnlyList<GalaxyBody> system)
    {
        var levels=system.Select(body=>body?.ReserveLevel??"").Where(level=>level.Length>0).ToArray();
        if(levels.Any(level=>level.Contains("Low",StringComparison.OrdinalIgnoreCase)||level.Contains("Depleted",StringComparison.OrdinalIgnoreCase)))return ResourceLevel.Poor;
        if(levels.Any(level=>level.Contains("Pristine",StringComparison.OrdinalIgnoreCase)||level.Contains("Major",StringComparison.OrdinalIgnoreCase)))return ResourceLevel.Rich;
        return levels.Length>0?ResourceLevel.Common:ResourceLevel.Unknown;
    }

    /// <summary>Boosting characteristics (client text "System Characteristics"), counted once each.</summary>
    private static int Boosts(string economy,GalaxyBody? host,IReadOnlyList<GalaxyBody> system,ResourceLevel reserve)
    {
        var planet=host?.Kind==NativeBodyKind.Planet?host.PlanetClass?.ToLowerInvariant()??"":"";
        bool Is(string word)=>planet.Contains(word,StringComparison.Ordinal);
        var rich=reserve is ResourceLevel.Rich or ResourceLevel.Unknown;
        return economy switch
        {
            "Agriculture"=>Count(Is("earth"),host is not null&&Terraformable(host),Is("water world")),
            "Extraction"=>Count(rich,host?.Kind==NativeBodyKind.Planet&&Named(host.Volcanism)),
            "High Tech"=>Count(Is("ammonia world"),Is("earth"),Is("water world")),
            "Industrial" or "Refinery"=>Count(rich),
            "Tourism"=>Count(Is("ammonia world"),Is("earth"),Is("water world"),
                system.Any(body=>body?.StarType is "H" or "SupermassiveBlackHole"),system.Any(body=>body?.StarType?.StartsWith('D')==true),
                system.Any(body=>body?.StarType=="N")),
            _=>0,
        };
    }

    /// <summary>Reducing characteristics (client text): Agriculture on or orbiting an icy body; Extraction, Industrial and Refinery in a system with low
    /// or depleted resources. Not applied: the client text's tidal-lock reduction of Agriculture. EVIDENCE against it for the port's own economy: the
    /// one captured young port on a planet tidally locked to its star (a terraformable high-metal-content world) serves Agriculture 1.4, unreduced.</summary>
    private static int Reductions(string economy,GalaxyBody? host,ResourceLevel reserve)=>economy switch
    {
        "Agriculture"=>Count(host?.PlanetClass?.Contains("icy",StringComparison.OrdinalIgnoreCase)==true&&host.PlanetClass.Contains("rocky",StringComparison.OrdinalIgnoreCase)==false),
        "Extraction" or "Industrial" or "Refinery"=>Count(reserve==ResourceLevel.Poor),
        _=>0,
    };

    private static int Count(params bool[] facts)=>facts.Count(fact=>fact);
    private static bool Terraformable(GalaxyBody body)=>body.TerraformState is {Length:>0} state&&(state.StartsWith("Terraformable",StringComparison.OrdinalIgnoreCase)
        ||state.StartsWith("Terraforming",StringComparison.OrdinalIgnoreCase));
    private static bool Named(string? value)=>value is {Length:>0}&&!value.Equals("None",StringComparison.OrdinalIgnoreCase)
        &&!value.StartsWith("No ",StringComparison.OrdinalIgnoreCase);
}
