using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Which locked-module group a <see cref="NativeLockedModule"/> belongs to (EDO_LOCKED_MODULES).</summary>
internal enum LockedModuleSet{Mk2,Powerplay,Variants}

/// <param name="BaseCost">Public base cost (EDDiscovery/coriolis-data), the last-resort price; null when no public source lists one.</param>
internal sealed record NativeLockedModule(string Symbol,uint Id,LockedModuleSet Set,long? BaseCost);

/// <summary>
/// OWNER POLICY (off by default): EDO_LOCKED_MODULES lists Mk II modules and Powerplay rewards at every market with outfitting, with no
/// rank or pledge requirement, on any ship the slot rules allow. testing_tools/living-world/backend/LOCKED-MODULES.md holds the full
/// table, the evidence and the live-test steps. Value: "all", "mk2", "powerplay", "variants" or a comma-separated list of the last three;
/// anything else leaves it off. "all" stays Mk II plus Powerplay: the "variants" group (hidden module variants the client carries but no
/// captured outfitting list sells; TEST only, LOCKED-MODULES.md "Hidden variants") is named on its own, so a server that already says "all" (and the
/// carrier contract table, which parses "all") is unchanged.
/// <para>EVIDENCE: the module ids and symbols come from public FDevIDs/EDDiscovery data via the module catalogue and are cross-checked
/// against the price list at runtime; the Powerplay set is the module perks of the staged powers document (Prismatic in all eight
/// sizes). POLICY: the fixed set, no rank or pledge gate, and accepting a listed core module without any size check; the client refuses
/// "Item class too high for this slot" itself, as it does for dedicated compartments. (The server now has the client's hull slot classes,
/// <see cref="NativeHullSlotClasses"/>, used by the ordinary rule; this policy deliberately does not apply them yet.)</para>
/// </summary>
internal sealed class NativeLockedModules
{
    internal const string Variable="EDO_LOCKED_MODULES";

    private static readonly NativeLockedModule[] All=
    [
        new("Hpt_MkIIPlasmaShockAutocannon_Fixed_Large",129040538,LockedModuleSet.Mk2,4612670),
        new("Hpt_XenoScannerMk2_Basic_Tiny",128808878,LockedModuleSet.Mk2,745950),
        new("Int_Engine_Size7_Class5_GravityOptimised_MkII",129039228,LockedModuleSet.Mk2,68368390),
        new("Int_FighterBayMk2_Size5_Class1",129045540,LockedModuleSet.Mk2,794390),
        new("Int_FighterBayMk2_Size6_Class1",129045539,LockedModuleSet.Mk2,2579690),
        new("Int_FighterBayMk2_Size7_Class1",129045541,LockedModuleSet.Mk2,3269660),
        new("Int_Hyperdrive_Overcharge_Size8_Class5_OverchargeBooster_MkII",129038968,LockedModuleSet.Mk2,82042060),
        new("Int_LargeCargoRack_Size6_Class1",129051593,LockedModuleSet.Mk2,null),
        new("Int_LargeCargoRack_Size7_Class1",129034963,LockedModuleSet.Mk2,1958680),
        new("Int_LargeCargoRack_Size8_Class1",129034964,LockedModuleSet.Mk2,4929320),
        new("Int_MkIIAgileBoost_Engine_Size5_Class5",129041074,LockedModuleSet.Mk2,6803570),
        new("Int_MkIILargeBuggyBay_Size2_Class3",129046058,LockedModuleSet.Mk2,32400),
        new("Int_MkIILargeBuggyBay_Size4_Class3",129046059,LockedModuleSet.Mk2,129600),
        new("Int_MkIILargeBuggyBay_Size6_Class3",129046060,LockedModuleSet.Mk2,1036800),
        new("Int_MkII_PassengerCabin_Size2_Class1",129043770,LockedModuleSet.Mk2,5750),
        new("Int_MkII_PassengerCabin_Size3_Class1",129043771,LockedModuleSet.Mk2,11540),
        new("Int_MkII_PassengerCabin_Size3_Class2",129043772,LockedModuleSet.Mk2,35610),
        new("Int_MkII_PassengerCabin_Size4_Class1",129043773,LockedModuleSet.Mk2,25270),
        new("Int_MkII_PassengerCabin_Size4_Class2",129043774,LockedModuleSet.Mk2,75820),
        new("Int_MkII_PassengerCabin_Size5_Class1",129043775,LockedModuleSet.Mk2,46610),
        new("Int_MkII_PassengerCabin_Size5_Class2",129043776,LockedModuleSet.Mk2,123150),
        new("Int_MkII_PassengerCabin_Size6_Class1",129043777,LockedModuleSet.Mk2,81880),
        new("Int_MkII_PassengerCabin_Size6_Class2",129043778,LockedModuleSet.Mk2,245640),
        new("Int_MultiDroneControl_MiningV2_Size5_Class5",129036138,LockedModuleSet.Mk2,2332800),
        new("Hpt_BeamLaser_Fixed_Small_Heat",128671346,LockedModuleSet.Powerplay,56150),
        new("Hpt_Cannon_Gimbal_Medium_Burst",129030051,LockedModuleSet.Powerplay,314620),
        new("Hpt_DrunkMissileRack_Fixed_Medium",128671344,LockedModuleSet.Powerplay,768600),
        new("Hpt_DumbfireMissileRack_Fixed_Medium_Lasso",128732552,LockedModuleSet.Powerplay,1951040),
        new("Hpt_MiningLaser_Fixed_Small_Advanced",128671340,LockedModuleSet.Powerplay,33860),
        new("Hpt_MultiCannon_Fixed_Small_Strong",128671345,LockedModuleSet.Powerplay,14250),
        new("Hpt_PlasmaAccelerator_Fixed_Large_Advanced",128671339,LockedModuleSet.Powerplay,4576800),
        new("Hpt_PulseLaserBurst_Fixed_Small_Scatter",128671449,LockedModuleSet.Powerplay,8800),
        new("Hpt_PulseLaser_Fixed_Medium_Disruptor",128671342,LockedModuleSet.Powerplay,26400),
        new("Hpt_Railgun_Fixed_Medium_Burst",128671341,LockedModuleSet.Powerplay,619200),
        new("Hpt_Slugshot_Fixed_Large_Range",128671343,LockedModuleSet.Powerplay,1751040),
        new("Int_ShieldGenerator_Size1_Class5_Strong",128671323,LockedModuleSet.Powerplay,132200),
        new("Int_ShieldGenerator_Size2_Class5_Strong",128671324,LockedModuleSet.Powerplay,240340),
        new("Int_ShieldGenerator_Size3_Class5_Strong",128671325,LockedModuleSet.Powerplay,761870),
        new("Int_ShieldGenerator_Size4_Class5_Strong",128671326,LockedModuleSet.Powerplay,2415120),
        new("Int_ShieldGenerator_Size5_Class5_Strong",128671327,LockedModuleSet.Powerplay,7655930),
        new("Int_ShieldGenerator_Size6_Class5_Strong",128671328,LockedModuleSet.Powerplay,24269300),
        new("Int_ShieldGenerator_Size7_Class5_Strong",128671329,LockedModuleSet.Powerplay,76933670),
        new("Int_ShieldGenerator_Size8_Class5_Strong",128671330,LockedModuleSet.Powerplay,243879730),
        // Enhanced Performance Thrusters: the client carries item + fittable records and the localisation (library resources.tsv, module-names.json); no captured
        // outfitting list sells them. Ids: EDCD FDevIDs through the module catalogue (module-catalogue-20261029, "class": "fdevids"). POLICY price: the public
        // EDDiscovery base cost (the price list has no row; the module catalogue's baseCost is the same number and wins when loaded).
        new("Int_Engine_Size2_Class5_Fast",128682014,LockedModuleSet.Variants,1610080),
        new("Int_Engine_Size3_Class5_Fast",128682013,LockedModuleSet.Variants,5103950),
    ];
    private static readonly Dictionary<string,NativeLockedModule> TableBySymbol=All.ToDictionary(value=>value.Symbol,StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The hull a ship-specific Mk II module belongs to. EVIDENCE: the only hull each was seen fitted on in captured official ship documents
    /// (LOCKED-MODULES.md "Ship restrictions known per module"): the Kestrel Mk II (SmallCombat01_NX) and the Caspian Explorer (Explorer_NX). The other
    /// Mk II rows have no known home hull (racks, cabins, bays, scanners): they keep one price everywhere.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,string> HomeHull=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Hpt_MkIIPlasmaShockAutocannon_Fixed_Large"]="SmallCombat01_NX",
        ["Int_MkIIAgileBoost_Engine_Size5_Class5"]="SmallCombat01_NX",
        ["Int_Engine_Size7_Class5_GravityOptimised_MkII"]="Explorer_NX",
        ["Int_Hyperdrive_Overcharge_Size8_Class5_OverchargeBooster_MkII"]="Explorer_NX",
    };
    /// <summary>POLICY (owner 2026-12-20): a ship-specific Mk II module fits any hull the slot allows, at this many times its price off its home hull.</summary>
    internal const long ForeignHullFactor=2;
    /// <summary>The price of <paramref name="module"/> when bought for <paramref name="hull"/>: <see cref="ForeignHullFactor"/> × off its home hull.</summary>
    internal static long HullPrice(string module,string? hull,long cost)=>HomeHull.TryGetValue(module,out var home)&&!string.Equals(home,hull,StringComparison.OrdinalIgnoreCase)
        ?checked(cost*ForeignHullFactor):cost;
    /// <summary>Whether <paramref name="symbol"/> is a Mk II row of the table (whatever the setting).</summary>
    internal static bool IsMk2(string? symbol)=>symbol is not null&&TableBySymbol.TryGetValue(symbol,out var row)&&row.Set==LockedModuleSet.Mk2;
    /// <summary>
    /// POLICY (owner 2026-12-20, "bleeding-edge technology"): Mk II modules are sold only at large stations: a shipyard and a large pad, never a fleet
    /// carrier. Every other module answers true. Applies to the official outfitting rows and to the EDO_LOCKED_MODULES set alike.
    /// </summary>
    internal static bool SoldAt(string? symbol,Economy.EconomyMarket market)=>!IsMk2(symbol)||LargeStation(market);
    /// <summary>A shipyard, not a fleet carrier, and a large pad: from the pack's pad counts when it has them, otherwise from the station type
    /// (no outpost, settlement, megaship or carrier).</summary>
    internal static bool LargeStation(Economy.EconomyMarket market)=>market.Shipyard.Count>0&&!market.IsFleetCarrier
        &&(market.Pads!=(0,0,0)?market.Pads.Large>0:!SmallTypes.Any(word=>market.Type.Contains(word,StringComparison.OrdinalIgnoreCase)));
    private static readonly string[] SmallTypes=["Outpost","Settlement","Mega ship","Megaship","Carrier"];
    /// <summary>Core slots a listed module may enter, with the module families each one takes (matched as "family_size").</summary>
    private static readonly (string Slot,string[] Families)[] CoreSlots=
        [("MainEngines",["int_engine","int_mkiiagileboost_engine"]),("FrameShiftDrive",["int_hyperdrive","int_hyperdrive_overcharge"])];

    private readonly Dictionary<string,NativeLockedModule> bySymbol;
    /// <summary>The listed symbols, in table order.</summary>
    internal IReadOnlyList<string> Symbols{get;}
    private NativeLockedModules(IEnumerable<NativeLockedModule> modules)
    {
        var list=modules.ToArray();
        bySymbol=list.ToDictionary(value=>value.Symbol,StringComparer.OrdinalIgnoreCase);
        Symbols=list.Select(value=>value.Symbol).ToArray();
    }

    /// <summary>Every row of the table, whatever the setting.</summary>
    internal static IReadOnlyList<NativeLockedModule> Table=>All;
    /// <summary>The policy read from the environment; null (off) when the variable is unset or invalid.</summary>
    internal static NativeLockedModules? FromEnvironment()=>Parse(Environment.GetEnvironmentVariable(Variable));
    /// <summary>"all", "mk2", "powerplay", "variants" or a comma-separated list of the last three (case-insensitive). Anything else is logged and off.</summary>
    internal static NativeLockedModules? Parse(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return null;
        var sets=new HashSet<LockedModuleSet>();
        foreach(var token in text.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            switch(token.ToLowerInvariant())
            {
                case "all":sets.Add(LockedModuleSet.Mk2);sets.Add(LockedModuleSet.Powerplay);break;
                case "mk2":sets.Add(LockedModuleSet.Mk2);break;
                case "powerplay":sets.Add(LockedModuleSet.Powerplay);break;
                case "variants":sets.Add(LockedModuleSet.Variants);break;
                default:
                    OfflineDiagnostics.Current?.Write("warning","shipyard","lockedmodules.invalid",$"{Variable} is invalid; locked modules stay locked.");
                    return null;
            }
        return sets.Count==0?null:new(All.Where(value=>sets.Contains(value.Set)));
    }

    internal NativeLockedModule? Module(string? symbol)=>symbol is not null&&bySymbol.TryGetValue(symbol,out var value)?value:null;
    /// <summary>The commander's technology broker unlocks plus the listed symbols; the ledger itself is never written.</summary>
    internal IReadOnlyCollection<string> Merge(IReadOnlyCollection<string> unlocked)=>unlocked.Concat(Symbols).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    /// <summary>
    /// The identity of a listed module without a price-list entry. Null unless the symbol is listed and neither the save catalogue nor the
    /// price list binds its id to another symbol, or the symbol to another id: no id ever overrides a recorded binding.
    /// </summary>
    internal NativeModuleDefinition? Identity(string symbol,NativeSavegameCatalogue catalogue,NativeReferencePrices prices)
    {
        if(Module(symbol) is not {} row)return null;
        if(catalogue.Modules.Any(value=>value.Id==row.Id&&!string.Equals(value.Name,row.Symbol,StringComparison.OrdinalIgnoreCase)))return null;
        if(prices.Modules.TryGetValue(row.Id,out var listed)&&!string.Equals(listed.Name,row.Symbol,StringComparison.OrdinalIgnoreCase))return null;
        if(prices.Identify(row.Symbol) is {} known&&known.Id!=row.Id)return null;
        return new(row.Id,row.Symbol);
    }
    /// <summary>Whether the symbol is in the table, whatever the setting.</summary>
    internal static bool Listed(string? symbol)=>symbol is not null&&TableBySymbol.ContainsKey(symbol);
    /// <summary>
    /// A swap the ordinary rule refuses but this policy allows, when the incoming or the fitted module is listed: see <see cref="SlotTakes"/>.
    /// Every other slot keeps the ordinary rule (NativeShipyardServices.Fits).
    /// </summary>
    internal bool AllowsSwap(string slot,string? current,string module)=>(Module(module) is not null||Module(current) is not null)&&SlotTakes(slot,current,module);
    /// <summary>
    /// Replacing a fitted table module by an ordinary one, with any setting (also off): a table module in a core slot or a dedicated
    /// compartment cannot be emptied, so without this a ship fitted while the policy was on could never return to ordinary modules. Never
    /// lets a table module in.
    /// </summary>
    internal static bool AllowsReturn(string slot,string? current,string module)=>Listed(current)&&!Listed(module)&&SlotTakes(slot,current,module);
    /// <summary>
    /// The module families of a core slot in <see cref="CoreSlots"/> (which always holds a module) or of a dedicated passenger or limpet
    /// controller compartment (captured: MediumTransport01 Passenger01..03, LakonMiner LimpetController01), which may be empty.
    /// </summary>
    private static bool SlotTakes(string slot,string? current,string module)
    {
        var name=module.ToLowerInvariant();
        if(PassengerCompartment.IsMatch(slot))return name.StartsWith("int_passengercabin_",StringComparison.Ordinal)||name.StartsWith("int_mkii_passengercabin_",StringComparison.Ordinal);
        if(LimpetCompartment.IsMatch(slot))return name.StartsWith("int_dronecontrol_",StringComparison.Ordinal)||name.StartsWith("int_multidronecontrol_",StringComparison.Ordinal);
        return current is not null&&CoreSlots.Any(value=>value.Slot==slot&&value.Families.Any(family=>name.StartsWith(family+"_size",StringComparison.Ordinal)));
    }
    private static readonly Regex PassengerCompartment=new("^Passenger[0-9]+$",RegexOptions.CultureInvariant),LimpetCompartment=new("^LimpetController[0-9]+$",RegexOptions.CultureInvariant);
}
