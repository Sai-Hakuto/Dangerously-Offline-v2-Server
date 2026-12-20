using System.Text.RegularExpressions;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// What a colony's primary port sells in its shipyard and outfitting (docs/COLONISATION-PORT-FEATURES.md section 1.3).
/// EVIDENCE: the services exist on every captured colony starport (shipyard and outfitting 38 of 38); what they stock was never captured (no
/// shipyard/ships/list or modules/list of a colony port in the private captures), and the economy pack has no row for a port this host created.
/// POLICY (owner, 2026-11-17: "the dock works in any case, the question is only what it stocks"; a small baseline that grows with the colony): a
/// stock level picks the hulls and modules out of the host's reference price list (the same ids and prices every pack station uses; nothing is
/// invented, and a host without a price list stocks nothing). Level = the station class (outposts and Coriolis ports 0, Orbis/Ocellus/Dodec 1)
/// + 1 per two finished facilities of the colony, at most <see cref="MaximumLevel"/>.
/// <list type="bullet">
/// <item>Hulls: list price at most 1.1 M, 5 M, 20 M, 60 M, 150 M credits at levels 0..4, every priced hull at level 5. Outposts sell no hulls
/// (EVIDENCE: 0 of 62 captured colony outposts have a shipyard).</item>
/// <item>Sized modules (<c>_SizeN_ClassM</c>): size at most 4 + level and class (rating E=1 .. A=5) at most 2 + level.</item>
/// <item>Mounted weapons and tools: small (and tiny utilities) at once, medium from level 1, large from 2, huge from 3. Only plain mounts
/// (<c>Hpt_Name_Fixed|Gimbal|Turret_Size</c>, mining tools included): Powerplay and technology-broker variants carry a suffix and stay out.</item>
/// <item>Armour: grade 1 at once, grade 2 from level 1, grade 3 from 2, mirrored and reactive from 3.</item>
/// <item>Never: anti-xeno and Guardian equipment, merc gear, ship defaults (cockpits, cargo doors), SCO drives below level 2.</item>
/// </list>
/// </summary>
internal static partial class ColonyPortStock
{
    internal const int MaximumLevel=5;
    private static readonly long[] HullCeiling=[1_100_000,5_000_000,20_000_000,60_000_000,150_000_000,long.MaxValue];

    [GeneratedRegex(@"_Size(\d+)_Class(\d+)",RegexOptions.CultureInvariant)]private static partial Regex Sized();
    [GeneratedRegex(@"^Hpt_[A-Za-z_]+?_(?:Fixed|Gimbal|Turret)_(Small|Medium|Large|Huge)$",RegexOptions.CultureInvariant)]private static partial Regex Mounted();
    [GeneratedRegex(@"_Armour_(Grade(\d)|Mirrored|Reactive)$",RegexOptions.CultureInvariant)]private static partial Regex Armour();
    // "^Int_MkII" (the Mk II hulls' own internals), never a bare "MkII": hull names carry it (CobraMkIII, Krait_MkII armour).
    [GeneratedRegex(@"Xeno|^Hpt_AT|ATVent|AntiUnknown|Caustic|Guardian|Human_Extraction|UnkVessel|Decontamination|DroneControl_Recon|ExpModuleStabiliser|^Int_MkII|Flak|Flechette|PlasmaShock|MetaAlloy|Corrosion",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]private static partial Regex Exotic();

    /// <summary>The stock level of a port: its class plus one per two finished facilities.</summary>
    internal static int Level(string template,int finishedFacilities)
    {
        var large=template.StartsWith("ONeill",StringComparison.Ordinal)||template.StartsWith("BernalSphere",StringComparison.Ordinal)||template.StartsWith("Dodec",StringComparison.Ordinal);
        return Math.Clamp((large?1:0)+Math.Max(0,finishedFacilities)/2,0,MaximumLevel);
    }

    /// <summary>The hull ids the port sells, ascending; none for an outpost or without a price list.</summary>
    internal static IReadOnlyList<uint> Ships(NativeReferencePrices? prices,string template,int level)
    {
        if(prices is null||ColonyDepots.IsOutpost(template))return [];
        var ceiling=HullCeiling[Math.Clamp(level,0,MaximumLevel)];
        return prices.Ships.Values.Where(ship=>ship.BaseValue>0&&ship.BaseValue<=ceiling).Select(ship=>ship.Id).Order().ToArray();
    }

    /// <summary>The module ids the port sells, ascending; none without a price list.</summary>
    internal static IReadOnlyList<uint> Modules(NativeReferencePrices? prices,int level)
    {
        if(prices is null)return [];
        level=Math.Clamp(level,0,MaximumLevel);
        return prices.Modules.Values.Where(module=>Sold(module,level)).Select(module=>module.Id).Order().ToArray();
    }

    internal static bool Sold(ReferenceModule module,int level)
    {
        if(!module.ForCredits||module.Category is not ("module" or "weapon" or "utility")||Exotic().IsMatch(module.Name)||NativeModuleRules.IsClone(module.Id))return false;
        var name=module.Name;
        if(name.Contains("Hyperdrive_Overcharge",StringComparison.Ordinal)&&level<2)return false;
        if(Armour().Match(name) is {Success:true} armour)
            return armour.Groups[2].Success?int.Parse(armour.Groups[2].Value,System.Globalization.CultureInfo.InvariantCulture)<=1+level:level>=3;
        if(Sized().Match(name) is {Success:true} sized)
            return int.Parse(sized.Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture)<=4+level
                &&int.Parse(sized.Groups[2].Value,System.Globalization.CultureInfo.InvariantCulture)<=2+level;
        if(name.StartsWith("Hpt_",StringComparison.Ordinal))
        {
            // Tiny utilities without a size/class pair (chaff, heat sink, ECM, point defence) are ordinary everywhere.
            if(name.EndsWith("_Tiny",StringComparison.Ordinal))return true;
            return Mounted().Match(name) is {Success:true} mount&&mount.Groups[1].Value switch{"Small"=>true,"Medium"=>level>=1,"Large"=>level>=2,_=>level>=3};
        }
        // Unsized internals (docking computers, planetary approach suite, surface scanner).
        return name.StartsWith("Int_",StringComparison.Ordinal);
    }

    /// <summary>The port with its stock for the colony's finished facilities.</summary>
    internal static ColonyPortSite With(ColonyPortSite site,NativeReferencePrices? prices,int finishedFacilities)
    {
        if(prices is null)return site with{Shipyard=[],Outfitting=[]};
        var level=Level(site.Template,finishedFacilities);
        // The lists depend on the price list, the station class and the level only: computed once per combination (the host asks on every dispatch).
        var outpost=ColonyDepots.IsOutpost(site.Template);
        var stock=Cache.GetOrCreateValue(prices).GetOrAdd((outpost,level),_=>(Ships(prices,site.Template,level),Modules(prices,level)));
        return site with{Shipyard=stock.Ships,Outfitting=stock.Modules};
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NativeReferencePrices,
        System.Collections.Concurrent.ConcurrentDictionary<(bool Outpost,int Level),(IReadOnlyList<uint> Ships,IReadOnlyList<uint> Modules)>> Cache=new();
}
