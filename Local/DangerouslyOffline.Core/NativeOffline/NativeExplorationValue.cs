namespace DangerouslyOffline.Core;

/// <summary>What a body is, as far as the exploration value needs it: a star, a planet, or anything else (belt cluster, unknown).</summary>
public enum NativeBodyKind{Other=0,Star=1,Planet=2}

/// <summary>Body physics for the value formula (from the uploaded journal's Scan events, see <see cref="NativeExplorationJournal"/>).</summary>
/// <param name="Class">Journal StarType ("K", "DA", "N", ...) for a star, PlanetClass ("Water world", ...) for a planet, "" otherwise.</param>
/// <param name="Mass">StellarMass (solar masses) for a star, MassEM (Earth masses) for a planet, 0 otherwise.</param>
internal readonly record struct NativeBodyPhysicsValue(NativeBodyKind Kind,string Class,double Mass,bool Terraformable);

/// <summary>
/// Universal Cartographics body values (pure functions). Formulas: EDO-research exploration-ranks-cg-formulas.md section 1 (MattG
/// "Exploration value formulae", cross-checked by EDDI, EDMC-Pioneer and EliteNexus).
/// <para>EVIDENCE (official survey/trade/list/sell replies joined with the same session's uploaded journal Scan events, private captures,
/// 2026-10-28/29; counts only): 52 star items match k + m·k/66.25 exactly; 8 planet items match B = k(1 + q·MassEM^0.2) to ±1 Cr
/// (the k constants are fitted, so a .57 fraction is paid rounded down in one item and up in another); 9 small rocky/icy bodies are paid the 500 floor;
/// 29 belt clusters are listed at 0 with bodyType ""; 5 fully scanned systems reproduce the arrival star's value as its own value plus
/// <see cref="Honk"/> of every other body; one first-discovered, already-mapped, inefficiently mapped icy body is paid
/// originalScanValue = round(B·10/3) (no Odyssey bonus) and scanValue = round(B·10/3·2.6).</para>
/// <para>SOURCED only (no capture): the first-mapper multipliers 3.6996/8.0956, the Odyssey bonus on other mapped bodies, ×1.25 efficient
/// mapping, ×0.75 at a fleet carrier, the white-dwarf/neutron/black-hole k and the terraformable k.</para>
/// </summary>
internal static class NativeExplorationValue
{
    internal const double Q=0.56591828,FirstDiscoveryAndMapping=3.699622554,FirstMappingOnly=8.0956,AlreadyMapped=10.0/3.0,
        OdysseyShare=0.3,OdysseyMinimum=555,Efficient=1.25,Minimum=500,FirstDiscovery=2.6,CarrierShare=0.75,StarK=1_200,WhiteDwarfK=14_057,
        CompactK=22_628,SupermassiveK=33.5678,DefaultK=300,DefaultTerraformK=93_328;
    /// <summary>SOURCED full-scan bonuses (MEDIUM): per body for a complete FSS, per mappable body for a complete surface map.</summary>
    internal const long FssCompleteBonus=1_000,FullMapBonus=10_000;

    /// <summary>[base k, terraformable k] per journal PlanetClass; every other class uses [<see cref="DefaultK"/>, <see cref="DefaultTerraformK"/>].
    /// Earth-like worlds always carry the terraform part (already included). Metal-rich terraformable k is disputed (MattG 105678, EDDiscovery
    /// 65631): ESTIMATED 65631.</summary>
    private static readonly Dictionary<string,(double Base,double Terraform)> PlanetK=new(StringComparer.Ordinal)
    {
        ["Metal rich body"]=(21_790,65_631),["High metal content body"]=(9_654,100_677),["Earthlike body"]=(181_126,0),["Water world"]=(64_831,116_295),
        ["Ammonia world"]=(96_932,0),["Sudarsky class I gas giant"]=(1_656,0),["Sudarsky class II gas giant"]=(9_654,0),
    };

    /// <summary>The unmultiplied value: k + m·k/66.25 for a star, B for a planet, 0 for anything else (EVIDENCE: belt clusters are worth 0).</summary>
    internal static double Base(NativeBodyPhysicsValue body)
    {
        var mass=double.IsFinite(body.Mass)&&body.Mass>0?body.Mass:0;
        switch(body.Kind)
        {
            case NativeBodyKind.Star:
            {
                // SOURCED: white dwarfs D*, neutron stars N and black holes H have their own k. SupermassiveBlackHole has no agreed value
                // (EDDI/EDDiscovery k = 33.5678 "not confirmed", Pioneer a flat 261,790): ESTIMATED / POLICY k = 33.5678 in the same formula,
                // so Sagittarius A* (about 4.3 million suns) pays about 2.2 million, not the 1.5 billion the black-hole k would give.
                var k=body.Class is "SupermassiveBlackHole"?SupermassiveK:body.Class is "N" or "H"?CompactK:body.Class.StartsWith('D')?WhiteDwarfK:StarK;
                return k+mass*k/66.25;
            }
            case NativeBodyKind.Planet:
            {
                var (k,terraform)=PlanetK.TryGetValue(body.Class,out var known)?known:(DefaultK,DefaultTerraformK);
                if(body.Terraformable)k+=terraform;
                return k+k*Q*Math.Pow(mass,0.2);
            }
            default:return 0;
        }
    }

    /// <summary>One body's sale value in the MattG order. <paramref name="mapped"/>: the commander's surface mapping is part of this sale value.</summary>
    /// <returns>Original: the value before the first-discovery and carrier multipliers (the list's originalScanValue); Value: the paid value.
    /// Both rounded once, half away from zero, from the unrounded chain (reproduces the worked example 4,433,370).</returns>
    internal static (long Original,long Value) Body(NativeBodyPhysicsValue body,bool firstDiscovery,bool firstMapping,bool mapped,bool efficient,bool carrier)
    {
        var value=Base(body);
        if(body.Kind==NativeBodyKind.Other)return (0,0);
        if(mapped&&body.Kind==NativeBodyKind.Planet)
        {
            value*=firstMapping?firstDiscovery?FirstDiscoveryAndMapping:FirstMappingOnly:AlreadyMapped;
            // EVIDENCE (1 official item) + SOURCED (EDDI/Pioneer rule): a body undiscovered but already mapped by someone else gets no Odyssey bonus.
            if(!(firstDiscovery&&!firstMapping))value+=Math.Max(value*OdysseyShare,OdysseyMinimum);
            if(efficient)value*=Efficient;
        }
        value=Math.Max(Minimum,value);
        var original=value;
        if(firstDiscovery)value*=FirstDiscovery;
        if(carrier)value*=CarrierShare;
        return (Round(original),Round(value));
    }

    /// <summary>EVIDENCE (5 fully scanned official systems): the arrival star is also paid, per other body, a star's value / 3; a planet's
    /// max(500, B / 3) (SOURCED floor, not observed); 0 for a belt cluster. ×2.6 when undiscovered (SOURCED).</summary>
    internal static double Honk(NativeBodyPhysicsValue body,bool firstDiscovery)
    {
        var value=body.Kind switch{NativeBodyKind.Star=>Base(body)/3,NativeBodyKind.Planet=>Math.Max(Minimum,Base(body)/3),_=>0};
        return firstDiscovery?value*FirstDiscovery:value;
    }

    /// <summary>A planet can be surface-mapped (stars and belt clusters cannot).</summary>
    internal static bool Mappable(NativeBodyPhysicsValue body)=>body.Kind==NativeBodyKind.Planet;

    /// <summary>
    /// The sale list's numeric bodyType. EVIDENCE (official items joined with journal Scans): 2 Water world, 5 High metal content body,
    /// 7 Icy body, 8 Rocky ice body, 32 A, 33 F, 35 K, 36 M, 37 L, 38 T; INFERENCE from the value ranges of unjoined items: 4 Metal rich body,
    /// 6 Rocky body, 34 G. Any other class (and a belt cluster, EVIDENCE) is "".
    /// </summary>
    internal static string BodyType(NativeBodyPhysicsValue body)=>body.Kind switch
    {
        NativeBodyKind.Star=>body.Class switch{"A"=>"32","F"=>"33","G"=>"34","K"=>"35","M"=>"36","L"=>"37","T"=>"38",_=>""},
        NativeBodyKind.Planet=>body.Class switch{"Water world"=>"2","Metal rich body"=>"4","High metal content body"=>"5","Rocky body"=>"6","Icy body"=>"7",
            "Rocky ice body"=>"8",_=>""},
        _=>""
    };

    internal static long Round(double value)=>double.IsFinite(value)?(long)Math.Min(long.MaxValue,Math.Round(value,MidpointRounding.AwayFromZero)):0;
}
