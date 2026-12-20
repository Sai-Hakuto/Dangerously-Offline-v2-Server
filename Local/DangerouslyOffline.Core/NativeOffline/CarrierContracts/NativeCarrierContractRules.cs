using System.Globalization;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>A refusal of a contract call (the terminal's envelope: status, code, display message in the request's language, details).</summary>
internal sealed class NativeCarrierContractException(int status,string code,string message,IReadOnlyDictionary<string,long>? details=null):InvalidOperationException(message)
{
    internal int Status{get;}=status;
    internal string Code{get;}=code;
    internal IReadOnlyDictionary<string,long>? Details{get;}=details;
}

/// <summary>One orderable item of the contract catalogue.</summary>
/// <param name="Reason">Why it is black market (<see cref="NativeCarrierContractRules.ReasonRank"/> and the other codes); null for an ordinary item.</param>
/// <param name="Gated">A technology-broker or Guardian module: the game may hide it in outfitting until the commander has its broker unlock.</param>
internal sealed record ContractOffer(string Kind,uint Id,string Symbol,string Name,string Category,int? Size,string? Rating,long BasePrice,bool Black,string? Reason,
    string? Navy=null,int? RequiredRank=null,bool Gated=false)
{
    internal int Markup=>!Black?1:Kind==NativeCarrierContract.Ship?NativeCarrierContractRules.ShipMarkup:NativeCarrierContractRules.ModuleMarkup;
    internal long Price=>checked(BasePrice*Markup);
}

/// <summary>
/// POLICY mod "Shipyard Contracts" (owner 2026-11-17; CARRIER-CONTRACTS.md): the owner orders any ship or module the server can build for an owned carrier;
/// the price is charged at the next main menu (never in flight: TEST-CHEATS.md "Why credits wait"), the delivery is a timer, and the delivered item is in
/// that carrier's shipyard or outfitting for 1 Cr (NativeShipyardServices), never in the commander's storage. Items not available to the commander are
/// the "black market": x5 for a ship, x10 for a module, and a black-market module arrives hot (captured stored-module isHot/cleanCost).
/// </summary>
internal static partial class NativeCarrierContractRules
{
    internal const int ShipMarkup=5,ModuleMarkup=10;
    /// <summary>What the delivered item costs in the carrier's shipyard or outfitting.</summary>
    internal const long CollectPrice=1;
    internal const long MinimumDelivery=120,MaximumDelivery=900;
    internal const string ReasonRank="rank",ReasonTechBroker="techbroker",ReasonGuardian="guardian",ReasonMk2="mk2",ReasonPowerplay="powerplay";
    internal const string WalletSource="carrier.contract";

    /// <summary>
    /// POLICY delivery time: 2 minutes for 1,000 Cr and below, +130 s per tenfold price, at most 15 minutes (1 billion Cr and above), from the price paid
    /// (the markup included): 10 k 4:10, 100 k 6:20, 1 M 8:30, 10 M 10:40, 100 M 12:50.
    /// </summary>
    internal static long DeliverySeconds(long price)=>Math.Clamp((long)Math.Round(MinimumDelivery+130*(Math.Log10(Math.Max(1,price))-3),MidpointRounding.AwayFromZero),MinimumDelivery,MaximumDelivery);

    /// <summary>POLICY cleaning fee of a hot black-market module: 5 % of its ordinary price, to the nearest 100 Cr (three captured hot stored modules: 5 % of the
    /// public list price rounded to 100: 1,800 / 7,000 / 9,800), at least 100.</summary>
    internal static long CleanCost(long basePrice)=>Math.Max(100,(long)Math.Round(basePrice*0.05m/100m,MidpointRounding.AwayFromZero)*100);

    /// <summary>
    /// Navy rank locks of the hulls (ladder index 0..14 as NativeProfile.Ranks). EVIDENCE: the captured shipyard lists of 2026-10-26/27 mark Empire_Trader
    /// (requiredRank 7) and Cutter (12) "Insufficient Rank", factionId 2 (Empire). The other six are the published requirements (Federation: Midshipman 3,
    /// Chief Petty Officer 5, Ensign 7, Rear Admiral 12; Empire: Imperial Eagle Outsider 1, Imperial Courier Master 3; corrected 2026-12-20 from Master 3 / Squire 4 after the review against coriolis-data and the official Imperial Eagle page). Station shipyards enforce them too (NativeRankRewards.ShipLock);
    /// a delivered contract is the bypass.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,(string Navy,int Rank)> RankLocks=new Dictionary<string,(string,int)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Federation_Dropship"]=("federation",3),["Federation_Dropship_MkII"]=("federation",5),["Federation_Gunship"]=("federation",7),["Federation_Corvette"]=("federation",12),
        ["Empire_Eagle"]=("empire",1),["Empire_Courier"]=("empire",3),["Empire_Trader"]=("empire",7),["Cutter"]=("empire",12),
    };
    private static readonly NativeLockedModules LockedTable=NativeLockedModules.Parse("all")!;

    // ---------------- catalogue ----------------

    /// <summary>
    /// Every item the commander may order, ships first, by name. Ships: every priced hull of the price list the server can build (its default fit
    /// known); black market when the commander's navy rank is below its <see cref="RankLocks"/> entry. Modules: every credit-priced module, weapon or
    /// utility row of the price list (merc gear, ship defaults and unpriced rows never), plus the technology broker unlocks of the staged broker list and
    /// the EDO_LOCKED_MODULES table (Mk II and Powerplay rewards) priced by the unlock price chain (NativeShipyardServices.UnlockedOffer: price list, module
    /// catalogue, public base cost; no price, no item). Locked Guardian items are excluded. Other black market items are broker or table modules the
    /// commander has not unlocked (shop.Unlocked: the broker ledger, plus the table while EDO_LOCKED_MODULES is on); every other priced row is sold at
    /// stations. No id or price is invented. Empty without a price list or a commander.
    /// </summary>
    internal static IReadOnlyList<ContractOffer> Catalogue(AccountState account,ShipyardCatalogue shop,IReadOnlyCollection<string> brokerSymbols)
    {
        if(account.NativeSave is null)return [];
        // Quote and checkout must agree with the build-specific shipyard that delivers the contract.
        shop=shop.For(account);
        if(shop.Prices() is not {} prices)return [];
        var save=NativeStationModel.Current(account);var current=NativeStationModel.CurrentShip(save);
        var items=new List<ContractOffer>();
        var ranks=account.NativeProfile?.Ranks??[];
        foreach(var ship in prices.Ships.Values.Where(value=>value.BaseValue>0).OrderBy(value=>ShipName(value.Name),StringComparer.OrdinalIgnoreCase))
        {
            if(NativeShipyardServices.Build(save,ship,prices,1,current,out _,out _) is not null)continue;
            var locked=RankLocks.TryGetValue(ship.Name,out var rule)&&ranks.GetValueOrDefault(rule.Navy)<rule.Rank;
            items.Add(new(NativeCarrierContract.Ship,ship.Id,ship.Name,ShipName(ship.Name),NativeCarrierContract.Ship,null,null,ship.BaseValue,locked,locked?ReasonRank:null,
                locked?rule.Navy:null,locked?rule.Rank:null));
        }
        var unlocked=new HashSet<string>(shop.Unlocked(account),StringComparer.OrdinalIgnoreCase);
        var broker=new HashSet<string>(brokerSymbols.Where(ModuleSymbol),StringComparer.OrdinalIgnoreCase);
        var modules=new Dictionary<uint,ContractOffer>();
        ContractOffer Module(uint id,string symbol,string category,long cost)
        {
            var special=Special(symbol,broker);
            var black=special is not null&&!unlocked.Contains(symbol);
            var (size,rating)=SizeRating(symbol);
            return new(NativeCarrierContract.Module,id,symbol,ModuleName(symbol),category,size,rating,cost,black,black?special:null,
                Gated:special is ReasonTechBroker or ReasonGuardian&&!unlocked.Contains(symbol));
        }
        foreach(var row in prices.Modules.Values)
            // Module clones (mod manager) are sold only at the markets their package lists, never by contract.
            if(row.ForCredits&&row.Category is "module" or "weapon" or "utility"&&ModuleSymbol(row.Name)&&!NativeModuleRules.IsClone(row.Id))modules.TryAdd(row.Id,Module(row.Id,row.Name,row.Category,row.Cost));
        var catalogue=shop.ModuleCatalogue();
        var listed=new HashSet<string>(modules.Values.Select(value=>value.Symbol),StringComparer.OrdinalIgnoreCase);
        foreach(var symbol in LockedTable.Symbols.Concat(broker).Distinct(StringComparer.OrdinalIgnoreCase).Where(value=>!listed.Contains(value)))
            if(NativeShipyardServices.UnlockedOffer(save,prices,catalogue,symbol,LockedTable) is {} offer&&offer.Cost>0&&!modules.ContainsKey(offer.Id)&&ModuleSymbol(offer.Name))
                modules[offer.Id]=Module(offer.Id,offer.Name,CategoryOf(offer.Name),offer.Cost);
        // Only locked offers carry a reason. Filter both price sources before listing or accepting
        // an order, since a delivery cannot grant the client its Guardian broker entitlement.
        items.AddRange(modules.Values.Where(value=>value.Reason!=ReasonGuardian)
            .OrderBy(value=>value.Name,StringComparer.OrdinalIgnoreCase).ThenBy(value=>value.Size).ThenBy(value=>value.Rating,StringComparer.Ordinal));
        return items;
    }

    /// <summary>Why a module symbol is not ordinary station stock, or null: a broker unlock, a Guardian module, a Mk II or Powerplay table module.</summary>
    private static string? Special(string symbol,IReadOnlySet<string> broker)
    {
        if(symbol.Contains("Guardian",StringComparison.OrdinalIgnoreCase))return ReasonGuardian;
        if(broker.Contains(symbol))return ReasonTechBroker;
        if(LockedTable.Module(symbol) is {} row)return row.Set==LockedModuleSet.Powerplay?ReasonPowerplay:ReasonMk2;
        return null;
    }
    private static bool ModuleSymbol(string symbol)=>NativeCarrierManagement.ValidModuleName(symbol)
        &&(symbol.StartsWith("Int_",StringComparison.OrdinalIgnoreCase)||symbol.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase));
    /// <summary>module, weapon or utility: a hardpoint symbol with a tiny mount (_Tiny, also before a variant suffix) or size 0 is a utility.</summary>
    private static string CategoryOf(string symbol)=>!symbol.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase)?"module"
        :symbol.EndsWith("_Tiny",StringComparison.OrdinalIgnoreCase)||symbol.Contains("_Tiny_",StringComparison.OrdinalIgnoreCase)
            ||symbol.Contains("_Size0_",StringComparison.OrdinalIgnoreCase)?"utility":"weapon";

    // ---------------- names, sections and groups ----------------

    [GeneratedRegex(@"_Size(\d+)_Class(\d+)",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]private static partial Regex SizeClass();
    [GeneratedRegex(@"_(Tiny|Small|Medium|Large|Huge)(?:_|$)",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase)]private static partial Regex Mount();
    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|_",RegexOptions.CultureInvariant)]private static partial Regex Words();
    [GeneratedRegex(@"[^a-z0-9]+",RegexOptions.CultureInvariant)]private static partial Regex Slug();
    private const string Ratings="EDCBA";
    /// <summary>The client module names (tests may swap them). Never throws: without a readable table the contracts use symbol-derived names.</summary>
    internal static NativeModuleNames Names{get;set;}=NativeModuleNames.SafeBundled();

    /// <summary>The module size (0..8) and rating letter from the symbol: _SizeN_ClassM (class 1..5 = E..A), else a hardpoint's Tiny 0 .. Huge 4 without a rating.</summary>
    internal static (int? Size,string? Rating) SizeRating(string symbol)
    {
        if(SizeClass().Match(symbol) is {Success:true} sized)
        {
            var size=int.Parse(sized.Groups[1].Value,CultureInfo.InvariantCulture);var rating=int.Parse(sized.Groups[2].Value,CultureInfo.InvariantCulture);
            return (size is >=0 and <=8?size:null,rating is >=1 and <=5?Ratings[rating-1].ToString():null);
        }
        if(symbol.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase)&&Mount().Match(symbol) is {Success:true} mount)
            return (mount.Groups[1].Value.ToLowerInvariant() switch{"tiny"=>0,"small"=>1,"medium"=>2,"large"=>3,_=>4},null);
        return (null,null);
    }

    private static readonly Dictionary<string,string> Ships=new(StringComparer.OrdinalIgnoreCase)
    {
        ["Adder"]="Adder",["Anaconda"]="Anaconda",["AnacondaMkII"]="Anaconda Mk II",["Asp"]="Asp Explorer",["Asp_Scout"]="Asp Scout",["BelugaLiner"]="Beluga Liner",
        ["CobraMkIII"]="Cobra Mk III",["CobraMkIV"]="Cobra Mk IV",["CobraMkV"]="Cobra Mk V",["Corsair"]="Corsair",["Cutter"]="Imperial Cutter",["DiamondBack"]="Diamondback Scout",
        ["DiamondBackXL"]="Diamondback Explorer",["Dolphin"]="Dolphin",["Eagle"]="Eagle",["Empire_Courier"]="Imperial Courier",["Empire_Eagle"]="Imperial Eagle",
        ["Empire_Trader"]="Imperial Clipper",["Explorer_NX"]="Caspian Explorer",["Federation_Corvette"]="Federal Corvette",["Federation_Dropship"]="Federal Dropship",
        ["Federation_Dropship_MkII"]="Federal Assault Ship",["Federation_Gunship"]="Federal Gunship",["FerDeLance"]="Fer-de-Lance",["Hauler"]="Hauler",
        ["Independant_Trader"]="Keelback",["Krait_Light"]="Krait Phantom",["Krait_MkII"]="Krait Mk II",["LakonMiner"]="Type-11 Prospector",["Mamba"]="Mamba",
        ["Mandalay"]="Mandalay",["MediumTransport01"]="Type-8 Transporter",["Orca"]="Orca",["PantherMkII"]="Panther Clipper Mk II",["Python"]="Python",
        ["Python_NX"]="Python Mk II",["SideWinder"]="Sidewinder",["SmallCombat01_NX"]="Kestrel Mk II",["Type6"]="Type-6 Transporter",["Type7"]="Type-7 Transporter",
        ["Type8"]="Type-8 Transporter",["Type9"]="Type-9 Heavy",["Type9_Military"]="Type-10 Defender",["TypeX"]="Alliance Chieftain",["TypeX_2"]="Alliance Crusader",
        ["TypeX_3"]="Alliance Challenger",["Viper"]="Viper Mk III",["Viper_MkIV"]="Viper Mk IV",["Vulture"]="Vulture",
        ["MediumSmuggler01"]="Copperhead",
    };
    /// <summary>The player hull symbols this table names (tests check them against the hull slot class table).</summary>
    internal static IReadOnlyCollection<string> ShipSymbols=>Ships.Keys;
    /// <summary>The English game name of a hull symbol; an unknown symbol is spelled out from its words.</summary>
    internal static string ShipName(string symbol)=>Ships.TryGetValue(symbol,out var name)?name:Spell(symbol);

    /// <summary>Fallback family names for a symbol the client table lacks (the client's names win).</summary>
    private static readonly (string Family,string Name)[] Families=
    [
        ("Hyperdrive_Overcharge","Frame Shift Drive (SCO)"),("Hyperdrive","Frame Shift Drive"),("Engine","Thrusters"),("PowerPlant","Power Plant"),
        ("PowerDistributor","Power Distributor"),("LifeSupport","Life Support"),("Sensors","Sensors"),("FuelTank","Fuel Tank"),("LargeCargoRack","Large Cargo Rack"),
        ("CorrosionProofCargoRack","Corrosion Resistant Cargo Rack"),("CargoRack","Cargo Rack"),("ShieldGenerator","Shield Generator"),("ShieldCellBank","Shield Cell Bank"),
        ("HullReinforcement","Hull Reinforcement Package"),("ModuleReinforcement","Module Reinforcement Package"),("FuelScoop","Fuel Scoop"),("Refinery","Refinery"),
        ("PassengerCabin","Passenger Cabin"),("MkII_PassengerCabin","Mk II Passenger Cabin"),("DockingComputer","Docking Computer"),("DetailedSurfaceScanner","Detailed Surface Scanner"),
        ("FighterBayMk2","Mk II Vessel Hangar"),("FighterBay","Fighter Hangar"),("MkIILargeBuggyBay","Mk II Large Planetary Vehicle Hangar"),("BuggyBay","Planetary Vehicle Hangar"),
        ("MkIIAgileBoost_Engine","Mk II Agile Boost Thrusters"),("PulseLaserBurst","Burst Laser"),("PulseLaser","Pulse Laser"),("BeamLaser","Beam Laser"),
        ("MultiCannon","Multi-Cannon"),("Cannon","Cannon"),("Railgun","Rail Gun"),("PlasmaAccelerator","Plasma Accelerator"),("Slugshot","Fragment Cannon"),
        ("MineLauncher","Mine Launcher"),("DumbfireMissileRack","Missile Rack"),("BasicMissileRack","Seeker Missile Rack"),("DrunkMissileRack","Pack-Hound Missile Rack"),
        ("MiningLaser","Mining Laser"),("ShieldBooster","Shield Booster"),("MkIIPlasmaShockAutocannon","Mk II Plasma Shock Accelerator"),
    ];
    /// <summary>The family name from the fallback table (or the symbol's first word) and the symbol's variant words, for a symbol the client lacks.</summary>
    private static (string Family,List<string> Variant) Fallback(string symbol)
    {
        var rest=symbol.Length>4&&symbol[3]=='_'?symbol[4..]:symbol;
        string family,tail;
        var known=Families.FirstOrDefault(pair=>rest.StartsWith(pair.Family+"_",StringComparison.OrdinalIgnoreCase)||string.Equals(rest,pair.Family,StringComparison.OrdinalIgnoreCase));
        if(known.Family is not null){family=known.Name;tail=rest.Length>known.Family.Length?rest[(known.Family.Length+1)..]:"";}
        else{var cut=rest.IndexOf('_');family=Spell(cut<0?rest:rest[..cut]);tail=cut<0?"":rest[(cut+1)..];}
        var variant=new List<string>();
        foreach(var word in tail.Split('_',StringSplitOptions.RemoveEmptyEntries))
        {
            if(Regex.IsMatch(word,@"^(Size|Class)\d+$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))continue;
            switch(word.ToLowerInvariant())
            {
                case "fixed" or "gimbal" or "turret" or "tiny" or "small" or "medium" or "large" or "huge":continue;
                case "fast":variant.Add("Bi-Weave");continue;
                case "strong":variant.Add("Prismatic");continue;
                default:variant.Add(Spell(word));continue;
            }
        }
        return (family,variant);
    }

    /// <summary>The module's base name in English and Russian: the client's own name ("Pulse Laser", "Prismatic Shield"), else the fallback family and variant.</summary>
    internal static (string En,string Ru) BaseName(string symbol)
    {
        if(Names.Module(symbol) is {} client)
        {
            // The client names a Mk II module like its ordinary family ("Thrusters"); the locked table keeps them apart.
            var mk2=LockedTable.Module(symbol) is {Set:LockedModuleSet.Mk2}&&!client.En.Contains("Mk II",StringComparison.OrdinalIgnoreCase);
            return mk2?(client.En+" Mk II",client.Ru+" Mk II"):client;
        }
        var (family,variant)=Fallback(symbol);
        var name=variant.Count>0?family+" "+string.Join(" ",variant):family;
        return (name,name);
    }
    private static string Pick((string En,string Ru) text)=>English?text.En:text.Ru;
    /// <summary>The client's label for a Russian or English request; lt/et take our catalogue text (the client has no lt/et).</summary>
    private static string MountLabel(string key,string fallback)=>TerminalLanguage.Code is TerminalLanguage.Russian or "en"&&Names.Label(key) is {} label?Pick(label):fallback;

    /// <summary>The display name in the language of the request: a ship's game name; a module's client name, then "5A" for a sized module or
    /// "(Gimballed, Medium)" for a mounted one.</summary>
    internal static string DisplayName(string kind,string symbol)
    {
        if(kind==NativeCarrierContract.Ship)return ShipName(symbol);
        var name=Pick(BaseName(symbol));
        var (size,rating)=SizeRating(symbol);
        if(rating is not null&&size is not null)return name+" "+size.Value.ToString(CultureInfo.InvariantCulture)+rating;
        if(!symbol.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase)||Mount().Match(symbol) is not {Success:true} m)return name;
        var lower=symbol.ToLowerInvariant();
        var mount=lower.Contains("_fixed_")?MountLabel("fixed",Tr("Фиксированное","Fixed")):lower.Contains("_gimbal_")?MountLabel("gimballed",Tr("Карданное","Gimballed"))
            :lower.Contains("_turret_")?MountLabel("turret",Tr("Турельное","Turret")):null;
        var sizeWord=m.Groups[1].Value.ToLowerInvariant() switch
        {
            "tiny"=>Tr("крошечное","Tiny"),"small"=>Tr("малое","Small"),"medium"=>Tr("среднее","Medium"),"large"=>Tr("большое","Large"),_=>Tr("огромное","Huge"),
        };
        return mount is null?name+" ("+sizeWord+")":name+" ("+mount+", "+sizeWord+")";
    }
    /// <summary>The English display name (persisted with a contract and searched).</summary>
    internal static string ModuleName(string symbol){using var english=TerminalLanguage.Scope("en");return DisplayName(NativeCarrierContract.Module,symbol);}

    internal const string SectionShip="ship",SectionHardpoint="hardpoint",SectionUtility="utility",SectionCore="core",SectionOptional="optional";
    /// <summary>The outfitting sections in the game's order (ships first).</summary>
    internal static readonly string[] Sections=[SectionShip,SectionHardpoint,SectionUtility,SectionCore,SectionOptional];
    private static readonly string[] CoreFamilies=["powerplant","engine","hyperdrive","lifesupport","powerdistributor","sensors","fueltank","guardianpowerplant",
        "guardianpowerdistributor","mkiiagileboost_engine"];
    /// <summary>The outfitting section of an item: ship, hardpoint, utility (tiny mounts), core internal or optional internal.</summary>
    internal static string Section(string kind,string symbol)
    {
        if(kind==NativeCarrierContract.Ship)return SectionShip;
        if(symbol.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase))return CategoryOf(symbol)=="utility"?SectionUtility:SectionHardpoint;
        var rest=symbol.Length>4?symbol[4..].ToLowerInvariant():"";
        return CoreFamilies.Any(family=>rest.StartsWith(family+"_",StringComparison.Ordinal))?SectionCore:SectionOptional;
    }
    internal static string SectionLabel(string section)=>section switch
    {
        SectionShip=>Tr("Корабли","Ships"),
        SectionHardpoint=>MountLabel("hardpoint",Tr("Гнезда","Hardpoints")),
        SectionUtility=>MountLabel("utility",Tr("Внешнее оборудование","Utility Mounts")),
        SectionCore=>MountLabel("core",Tr("Осн. оборудование","Core Internal")),
        _=>MountLabel("optional",Tr("Доп. оборудование","Optional Internal")),
    };
    /// <summary>The filter group of an item (the game's own grouping: one per module name, e.g. "pulse-laser"; every ship in "ships"), section-qualified.</summary>
    internal static string Group(string kind,string symbol)=>kind==NativeCarrierContract.Ship?"ships"
        :Section(kind,symbol)+":"+Slug().Replace(BaseName(symbol).En.ToLowerInvariant(),"-").Trim('-');
    internal static string GroupLabel(string kind,string symbol)=>kind==NativeCarrierContract.Ship?Tr("Корабли","Ships"):Pick(BaseName(symbol));
    private static string Spell(string symbol)=>string.Join(" ",Words().Split(symbol).Where(word=>word.Length>0));

    // ---------------- state ----------------

    internal static IEnumerable<NativeCarrierContract> All(AccountState account)=>(account.NativeFleetCarrier?.Owned??[]).SelectMany(carrier=>carrier.Contracts?.Items??[]);
    /// <summary>The contracts that count against <see cref="NativeCarrierContracts.MaximumOpen"/>: open ones and cancelled ones whose refund is still due (never
    /// trimmed before the next main menu), so a carrier's book stays within its validated bound.</summary>
    internal static int OpenCount(AccountState account)=>All(account).Count(item=>item.IsOpen||item.RefundDue>0);
    /// <summary>The credits promised to contracts awaiting their charge (subtracted from NativeJusticeActions.Available).</summary>
    internal static long Held(AccountState account)=>All(account).Where(item=>item.Status==NativeCarrierContract.Unpaid).Aggregate(0L,(sum,item)=>checked(sum+item.Price));
    /// <summary>The role of a contract kind's carrier service: shipyard for a ship, outfitting for a module.</summary>
    internal static string Service(string kind)=>kind==NativeCarrierContract.Ship?"shipyard":"outfitting";
    /// <summary>Whether that service of the carrier is installed and running (a suspended or absent service keeps the delivered item waiting).</summary>
    internal static bool Running(NativeOwnedCarrier carrier,string kind)=>carrier.Crew?.GetValueOrDefault(Service(kind)) is {Enabled:true};

    /// <summary>
    /// The delivered items of <paramref name="kind"/> waiting in the owned carrier whose market is <paramref name="market"/>, oldest first: paid, delivered,
    /// not bought, and the carrier's shipyard (ships) or outfitting (modules) running. Empty anywhere else.
    /// </summary>
    internal static IReadOnlyList<NativeCarrierContract> Stock(AccountState account,ulong market,long now,string kind)
    {
        if(market==0||account.NativeFleetCarrier?.ByMarket(market) is not {Contracts.Items.Count:>0} carrier||!Running(carrier,kind))return [];
        return carrier.Contracts!.Items.Where(item=>item.Kind==kind&&item.InStock(now)).OrderBy(item=>item.DeliverUnix).ThenBy(item=>item.OrderedUnix).ToArray();
    }

    /// <summary>Takes one unit of a delivered contract (after the purchase's save commit, in the same transaction); the last unit closes it.</summary>
    internal static void Collect(AccountState account,NativeCarrierContract contract,long now)
    {
        contract.Bought=Math.Min(contract.Quantity,contract.Bought+1);
        if(contract.Remaining==0){contract.Status=NativeCarrierContract.Collected;contract.ClosedUnix=now;}
        if(Owner(account,contract) is {} carrier)Trim(carrier.Contracts!);
        Log("carrier.contract.collected","A unit of a delivered shipyard contract was bought at the carrier.",contract,("bought",contract.Bought),("quantity",contract.Quantity));
    }
    internal static NativeOwnedCarrier? Owner(AccountState account,NativeCarrierContract contract)=>
        (account.NativeFleetCarrier?.Owned??[]).FirstOrDefault(carrier=>carrier.Contracts?.Items.Contains(contract)==true);

    /// <summary>Drops the oldest closed contracts past <see cref="NativeCarrierContracts.MaximumClosed"/> (never one with a refund still due).</summary>
    private static void Trim(NativeCarrierContracts book)
    {
        var closed=book.Items.Where(item=>!item.IsOpen&&item.RefundDue==0).OrderBy(item=>item.ClosedUnix).ToList();
        for(var i=0;i<closed.Count-NativeCarrierContracts.MaximumClosed;i++)book.Items.Remove(closed[i]);
    }

    // ---------------- order and cancel (terminal) ----------------

    /// <summary>Ship units ordered and not yet bought on <paramref name="carrier"/> (open contracts, legacy ones awaiting their charge included).</summary>
    internal static int ShipUnits(NativeOwnedCarrier carrier)=>(carrier.Contracts?.Items??[]).Where(item=>item.Kind==NativeCarrierContract.Ship&&item.IsOpen).Sum(item=>item.Remaining);
    internal const string WalletCode="ctr";

    /// <summary>
    /// A new contract of <paramref name="quantity"/> units (1..100): the item from <see cref="Catalogue"/> (else 404 item_not_found), the total the terminal
    /// showed (quantity x item price, else 409 price_changed), at most <see cref="NativeCarrierContracts.MaximumOpen"/> open, at most
    /// <see cref="NativeCarrierContracts.MaximumShips"/> ship units per carrier, and the total within the carrier bank's available balance
    /// (NativeCarrierManagement.Available). Paid from the carrier's bank at once (one wallet row "ctr"; owner 2026-11-17: no main-menu wait). Every check
    /// happens before the first change.
    /// </summary>
    internal static NativeCarrierContract Order(AccountState account,ShipyardCatalogue shop,IReadOnlyCollection<string> brokerSymbols,string kind,uint itemId,ulong? carrierMarket,
        int quantity,long expectedTotal,long now)
    {
        if(account.NativeFleetCarrier?.Owned.FirstOrDefault() is null)
            throw new NativeCarrierContractException(409,"no_carrier",Tr("У вас нет своего носителя.","You do not own a fleet carrier."));
        if(quantity is <1 or >NativeCarrierContracts.MaximumQuantity)
            throw new NativeCarrierContractException(400,"invalid_argument",Tr("Количество: от 1 до {0}.","Quantity: 1 to {0}.",NativeCarrierContracts.MaximumQuantity));
        var carrier=carrierMarket is {} market?account.NativeFleetCarrier.ByMarket(market)
            ??throw new NativeCarrierContractException(404,"carrier_not_found",Tr("Такого носителя у вас нет.","You do not own that carrier.")):account.NativeFleetCarrier.Owned.First();
        var item=Catalogue(account,shop,brokerSymbols).FirstOrDefault(value=>value.Kind==kind&&value.Id==itemId)
            ??throw new NativeCarrierContractException(404,"item_not_found",Tr("Этого нет в каталоге контрактов.","This is not in the contract catalogue."));
        var total=checked(item.Price*quantity);
        if(expectedTotal!=total)throw new NativeCarrierContractException(409,"price_changed",Tr("Цена изменилась: подтвердите ещё раз.","The price changed: confirm again."),
            new Dictionary<string,long>{["price"]=total,["unitPrice"]=item.Price});
        if(OpenCount(account)>=NativeCarrierContracts.MaximumOpen)
            throw new NativeCarrierContractException(409,"too_many_contracts",Tr("Открыто уже {0} контрактов: дождитесь доставки или отмените один.","{0} contracts are already open: wait for a delivery or cancel one.",
                NativeCarrierContracts.MaximumOpen),new Dictionary<string,long>{["max"]=NativeCarrierContracts.MaximumOpen});
        if(kind==NativeCarrierContract.Ship&&ShipUnits(carrier) is var used&&used+quantity>NativeCarrierContracts.MaximumShips)
            throw new NativeCarrierContractException(409,"too_many_ships",Tr("На носитель можно заказать не больше {0} кораблей сразу: заказано {1}, осталось место для {2}.",
                "At most {0} ships can be ordered for one carrier: {1} are ordered, room for {2}.",NativeCarrierContracts.MaximumShips,used,Math.Max(0,NativeCarrierContracts.MaximumShips-used)),
                new Dictionary<string,long>{["max"]=NativeCarrierContracts.MaximumShips,["used"]=used,["room"]=Math.Max(0,NativeCarrierContracts.MaximumShips-used)});
        var bank=NativeCarrierManagement.Available(carrier);
        if(bank<total)throw new NativeCarrierContractException(409,"carrier_bank_insufficient",
            Tr("В банке носителя не хватает {0} cr: пополните его в управлении носителем.","The carrier bank is short by {0} cr: deposit in carrier management.",TerminalViews.Credits(total-bank)),
            new Dictionary<string,long>{["needed"]=total,["have"]=bank,["shortfall"]=total-bank});
        var book=carrier.Contracts??=new();
        var sequence=Math.Max(book.Sequence,(account.NativeFleetCarrier.Owned.Max(value=>value.Contracts?.Sequence??0)))+1;
        var contract=new NativeCarrierContract
        {
            Id="ctr-"+sequence.ToString(CultureInfo.InvariantCulture),Kind=item.Kind,ItemId=item.Id,Symbol=item.Symbol,Name=item.Name,Category=item.Category,Size=item.Size,
            Rating=item.Rating,BasePrice=item.BasePrice,Price=total,Quantity=quantity,BlackMarket=item.Black,Reason=item.Reason,
            CleanCost=item.Black&&item.Kind==NativeCarrierContract.Module?CleanCost(item.BasePrice):0,OrderedUnix=now,DeliverUnix=checked(now+DeliverySeconds(total)),
            Status=NativeCarrierContract.Paid,PaidUnix=now,Payment=NativeCarrierContract.CarrierPayment,
        };
        NativeCarrierWallet.Apply(carrier,-total,WalletCode,WalletParameters(contract,quantity),now);
        book.Sequence=sequence;
        book.Items.Add(contract);
        Trim(book);
        Log("carrier.contract.ordered","A shipyard contract was ordered and paid from the carrier bank.",contract,("quantity",quantity));
        return contract;
    }
    /// <summary>The "ctr" wallet row's parameters: contract id, item symbol and kind, and the units the row pays or refunds.</summary>
    private static Dictionary<string,string> WalletParameters(NativeCarrierContract contract,int units)=>new()
        {["c"]=contract.Id,["i"]=contract.Symbol,["k"]=contract.Kind,["q"]=units.ToString(CultureInfo.InvariantCulture)};

    /// <summary>
    /// Cancels an open contract. Paid from the carrier bank: the units not yet bought are refunded there at once. A contract of the first version awaiting its
    /// charge: the held price is released; already charged: the units not yet bought are refunded to the commander at the next main menu (<see cref="Settle"/>).
    /// Returns the refund and where it goes ("carrier" or "credits"; 0 when nothing was charged).
    /// </summary>
    internal static (long Refund,string To) Cancel(AccountState account,string id,long now,out NativeCarrierContract contract)
    {
        contract=All(account).FirstOrDefault(item=>item.Id==id)
            ??throw new NativeCarrierContractException(404,"contract_not_found",Tr("Такого контракта нет.","No such contract."));
        if(!contract.IsOpen)throw new NativeCarrierContractException(409,"not_cancellable",Tr("Контракт уже закрыт.","The contract is already closed."));
        var units=contract.Remaining;
        var refund=contract.Status==NativeCarrierContract.Paid?checked(contract.UnitPrice*units):0;
        var carrier=Owner(account,contract);
        var to=contract.CarrierPaid?NativeCarrierContract.CarrierPayment:"credits";
        if(contract.CarrierPaid){if(refund>0&&carrier is not null)NativeCarrierWallet.Apply(carrier,refund,WalletCode,WalletParameters(contract,units),now);}
        else contract.RefundDue=refund;
        contract.Status=NativeCarrierContract.Cancelled;contract.ClosedUnix=now;
        Log("carrier.contract.cancelled","A shipyard contract was cancelled.",contract,("refund",refund));
        if(carrier is not null)Trim(carrier.Contracts!);
        return (refund,to);
    }

    /// <summary>
    /// Removes the closed contracts (all units bought, cancelled, failed) of the commander's carriers, of one market (<paramref name="black"/>) or both; never an
    /// open one or one whose refund is still due. Returns how many were removed.
    /// </summary>
    internal static int Clear(AccountState account,bool? black)
    {
        var removed=0;
        foreach(var carrier in account.NativeFleetCarrier?.Owned??[])
            if(carrier.Contracts is {} book)
                removed+=book.Items.RemoveAll(item=>!item.IsOpen&&item.RefundDue==0&&(black is null||item.BlackMarket==black.Value));
        return removed;
    }

    // ---------------- charge (main menu) ----------------

    internal sealed record Settlement(int Paid,int Failed,long Charged,int Refunds,long Refunded);
    /// <summary>
    /// Run at a dispatch made while no game session is selected (the window of the queued claim payments): charges every contract awaiting its price, oldest
    /// first, while the credits cover it (a contract the credits no longer cover fails, logged); pays every refund due. One save commit, one wallet row per
    /// charge and refund. Null when nothing was due.
    /// </summary>
    internal static Settlement? Settle(AccountState account,long now)
    {
        if(account.NativeSave is null)return null;
        var due=All(account).Where(item=>item.Status==NativeCarrierContract.Unpaid||item.RefundDue>0).OrderBy(item=>item.OrderedUnix).ThenBy(item=>item.Id,StringComparer.Ordinal).ToList();
        if(due.Count==0)return null;
        var save=NativeStationModel.Current(account);var credits=save.Snapshot.Credits;
        int paid=0,failed=0,refunds=0;long charged=0,refunded=0;
        foreach(var item in due.Where(value=>value.RefundDue>0))
        {
            credits=checked(credits+item.RefundDue);refunded+=item.RefundDue;refunds++;
            NativeWallet.Record(account,item.RefundDue,NativeWallet.Ships,WalletSource,"Возврат за контракт "+item.Id+": "+item.Name, // lang-ok: persisted (wallet row label)
                new NativeWalletRef{Type="contract",Id=item.Id});
            Log("carrier.contract.refunded","A cancelled shipyard contract was refunded.",item,("refund",item.RefundDue));
            item.RefundDue=0;
        }
        foreach(var item in due.Where(value=>value.Status==NativeCarrierContract.Unpaid))
        {
            if(credits<item.Price)
            {
                item.Status=NativeCarrierContract.Failed;item.Note="credits";item.ClosedUnix=now;failed++;
                Log("carrier.contract.failed","A shipyard contract was not paid: not enough credits at the main menu.",item,("credits",credits));
                continue;
            }
            credits-=item.Price;charged+=item.Price;paid++;item.Status=NativeCarrierContract.Paid;item.PaidUnix=now;
            NativeWallet.Record(account,-item.Price,NativeWallet.Ships,WalletSource,"Контракт "+item.Id+": "+item.Name, // lang-ok: persisted (wallet row label)
                new NativeWalletRef{Type="contract",Id=item.Id});
            Log("carrier.contract.paid","A shipyard contract was charged at the main menu.",item);
        }
        if(credits!=save.Snapshot.Credits)NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        foreach(var carrier in account.NativeFleetCarrier?.Owned??[])if(carrier.Contracts is {} book)Trim(book);
        return new(paid,failed,charged,refunds,refunded);
    }

    private static void Log(string code,string message,NativeCarrierContract contract,params (string Key,long Value)[] extra)
    {
        var fields=new Dictionary<string,string?>
        {
            ["contract"]=contract.Id,["kind"]=contract.Kind,["item"]=contract.Symbol,["itemId"]=contract.ItemId.ToString(CultureInfo.InvariantCulture),
            ["blackMarket"]=contract.BlackMarket?"true":"false",["price"]=contract.Price.ToString(CultureInfo.InvariantCulture),["status"]=contract.Status,
            ["deliverUnix"]=contract.DeliverUnix.ToString(CultureInfo.InvariantCulture),
        };
        foreach(var (key,value) in extra)fields[key]=value.ToString(CultureInfo.InvariantCulture);
        OfflineDiagnostics.Current?.Write("info","business.carrier",code,message,fields);
    }
}
