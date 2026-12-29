using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// One launch-bay subslot of an owned ship (fighter hangar or planetary vehicle hangar). Server-owned: the client
/// never uploads the tree, only <c>launchbay.&lt;slot&gt;.&lt;sub&gt;.cooldown</c> patches. The vehicle's modules,
/// fuel and health are a pure function of (Template, Variant), see <see cref="NativeLaunchbay"/>.
/// </summary>
public sealed record NativeLaunchbayEntry : StateRecord
{
    /// <summary>The ship's optional-internal slot holding the bay module, e.g. Slot07_Size5.</summary>
    public required string Slot {get;init;}
    /// <summary>SubSlot0, SubSlot1, ...</summary>
    public required string SubSlot {get;init;}
    /// <summary>Lowercase template name as the server sends it, e.g. independent_fighter, testbuggy.</summary>
    public required string Template {get;init;}
    public required string Variant {get;init;}
    /// <summary>The vehicle's own vessel id, from the commander's vessel id counter (never reused).</summary>
    public required uint VehicleId {get;init;}
    public bool Deployed {get;init;}
    public uint Rebuilds {get;init;}
    public double Cooldown {get;init;}
    /// <summary>
    /// The commander pilots this deployed vehicle (vehicle/launch with playerControlled=1, or vessel/embark into it), or left it
    /// on foot (vessel/disembark from it). At most one entry, and only a deployed entry of the current ship; dock clears it.
    /// Absent in older files (false).
    /// </summary>
    public bool PlayerControlled {get;init;}
    /// <summary>Last accepted body-fixed location of a deployed planetary rover. Older saves have no pose.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public NativeLocationStringValue? SurfaceFrame {get;init;}
    /// <summary>
    /// Unix seconds of the specialise that put a store loadout (Nomad) in this subslot. EVIDENCE (full-20261031-123111): the Nomad's
    /// specialise and launch replies both carry purchaseDate = the specialise time and cargoLastModified.sec = the specialise fTime, and the
    /// launched vehicle's upload state repeats it as purchaseData. Null for every other template; absent in older files.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? PurchasedAt {get;init;}
    /// <summary>
    /// The vehicle's eight weapon groups as the client last uploaded them for its launched vessel entry (<c>firegroups.N.primary/secondary</c>),
    /// served on the next launch. EVIDENCE: the client uploads them (full-20261031-123111 body 000143778, the Nomad under its carrier) and the
    /// official server keeps them per vehicle (full-20261213-132738 body 000000130: a docked Scorpion with player-set group 1). Null (absent in
    /// older files, never uploaded, or cleared by a specialise to another vehicle): the loadout default.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NativeFiregroupSnapshot>? Firegroups {get;init;}
    /// <summary>
    /// The vehicle's selected weapon group as last uploaded (<c>firegroupSelected</c> in its launched vessel entry, captured beside the groups),
    /// 0..7. Null (absent in older files, never uploaded, cleared by a specialise): 0.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public uint? FiregroupSelected {get;init;}
    /// <summary>
    /// Cosmetics fitted to this vehicle on the Livery screen, one row per changed slot, laid over the loadout's own modules
    /// (<see cref="NativeLaunchbay.Fitted"/>). Null (absent in older files, never painted, or cleared by a specialise to another vehicle): the loadout as sold.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NativeVehicleCosmetic>? Cosmetics {get;init;}
}

/// <summary>One changed cosmetic slot of a launch-bay vehicle; a null module is a slot the commander emptied.</summary>
public sealed record NativeVehicleCosmetic([property:JsonRequired] string Slot,[property:JsonRequired] NativeModuleDefinition? Module) : StateRecord;

/// <summary>
/// The commander is on foot (vessel/disembark): <see cref="VesselId"/> is the vessel left (the current ship or one of its
/// deployed vehicles), <see cref="LoadoutId"/> the suit loadout the client named. vessel/embark clears it. Server-owned; suits are
/// not otherwise modelled (LAUNCHBAY.md). <see cref="MarketId"/> is set only after a taxi ride (vessel/disembark?taxi=1) that ended at a
/// market other than the current ship's: the commander walks there while the ship stays docked where it was (TAXI.md). Absent in older files.
/// </summary>
public sealed record NativeOnFoot(uint VesselId,ulong LoadoutId,
    [property:JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ulong? MarketId=null,
    [property:JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] NativeLocationStringValue? MarketFrame=null) : StateRecord
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public NativeLocationStringValue? SurfaceFrame {get;init;}
    /// <summary>
    /// The market of a docked disembark (vessel/disembark with marketId, not a taxi) or of a taxi ride that ended at the ship's own market: the
    /// commander walks in the hangar or concourse beside the docked ship (docs/v2/LOGIN-RESUME-1220.md). Unlike <see cref="MarketId"/> this is
    /// not "away from the ship". Absent in older files.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ulong? DockedMarket {get;init;}
    /// <summary>
    /// The suit's last environment (cmdrEnvironmentType of the disembark, then the humanoid.environmentType of an accepted suit upload).
    /// EVIDENCE (official captures): 0 settlement or surface, 1 hangar, 2 concourse. Absent in older files.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public uint? Environment {get;init;}
    /// <summary>
    /// The settlement the commander walks in while the ship is not docked: the market the last suit upload named. EVIDENCE (official captures, every
    /// walk from a landed ship): the suit's location is {market, departing} inside a settlement and {ua, landed} on open ground, and the client uploads
    /// about two seconds before commander/logout. Null on open ground (docs/v2/LOGIN-RESUME-1220.md, owner rule 2026-12-28). Absent in older files.
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ulong? SettlementMarket {get;init;}
}

/// <summary>
/// Launch-bay model (testing_tools/living-world/backend/LAUNCHBAY.md). Bay layouts, default templates and vehicle
/// loadouts are tables taken from owned captures (build 334925); a bay module or (template, variant) that is not in
/// these tables has no local tree and cannot be specialised. Reconcile is deterministic and only runs inside committed
/// mutations, so a vehicle id is never shown before it is persisted by the same path that allocates it.
/// </summary>
internal static class NativeLaunchbay
{
    internal const int MaximumEntriesPerShip=16,MaximumName=64,MaximumCosmetics=32,MaximumCosmeticName=200;
    internal const double MaximumCooldown=86_400;
    /// <summary>Highest stored suit environment (captured values 0, 1 and 2; a larger uploaded value is ignored, never refused).</summary>
    internal const uint MaximumEnvironment=255;
    /// <summary>Upper bound of <see cref="NativeLaunchbayEntry.PurchasedAt"/> (unix seconds, year 9999: DateTimeOffset.FromUnixTimeSeconds stays valid).</summary>
    internal const long MaximumPurchaseTime=253_402_300_799;
    internal const string Fighter="fighter",Buggy="buggy";

    /// <param name="FighterSubslots">with a null subslot list: how many subslots hold the per-hull default fighter.</param>
    internal sealed record Layout(string Kind,uint Rebuilds,IReadOnlyList<(string Template,string Variant)>? Subslots,int FighterSubslots=1);
    /// <summary>
    /// Captured bay modules, and (INFERRED) the vessel hangars and SRV hangars the client sells beside them. A null subslot list means the
    /// per-hull fighter default in <see cref="Layout.FighterSubslots"/> subslots. A bay module missing here has no tree: the client then
    /// finds no subslot to specialise (404 "No launch-bay subslot is recorded there").
    /// </summary>
    private static readonly Dictionary<string,Layout> Layouts=new(StringComparer.OrdinalIgnoreCase)
    {
        // Explorer_NX and AnacondaMkII: 1 fighter subslot, rebuilds 6.
        ["Int_FighterBay_Size5_Class1"]=new(Fighter,6,null),
        // No captured tree (live 334925 bought them and specialise found no subslot). Bay counts are the published game figures: 6D 2 bays,
        // 7D 2 bays (5D: 1 bay / 6, matching the captured rebuilds 6). Live v19 (334925): the client restocked each 6D subslot to 8 and its
        // hangar panel showed 8 of 8 in each, so the published capacity is per bay (not shared). INFERRED: 7D likewise holds 15 per bay.
        ["Int_FighterBay_Size6_Class1"]=new(Fighter,8,null,2),
        ["Int_FighterBay_Size7_Class1"]=new(Fighter,15,null,2),
        // INFERRED (LOCKED-MODULES.md): the Mk II vessel hangars and the Mk II large vehicle hangars not captured below take the layouts of
        // the matching ordinary hangar; without a tree a bought hangar has no subslot to specialise (404 "No launch-bay subslot").
        ["Int_FighterBayMk2_Size5_Class1"]=new(Fighter,6,null),
        ["Int_FighterBayMk2_Size6_Class1"]=new(Fighter,8,null,2),
        ["Int_FighterBayMk2_Size7_Class1"]=new(Fighter,15,null,2),
        ["Int_MkIILargeBuggyBay_Size2_Class3"]=new(Buggy,1,[("testbuggy","starter")]),
        ["Int_MkIILargeBuggyBay_Size6_Class3"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        // Resurrect free-ship option (SideWinder Slot02_Size2): testbuggy only.
        ["Int_BuggyBay_Size2_Class1"]=new(Buggy,1,[("testbuggy","starter")]),
        // Corsair Slot08_Size3 (ships/list): one subslot holding the combat SRV (single sample; may be a selection).
        ["Int_BuggyBay_Size2_Class2"]=new(Buggy,1,[("combat_multicrew_srv_01","default")]),
        // Explorer_NX / AnacondaMkII Slot08_Size4: testbuggy then the combat SRV.
        ["Int_BuggyBay_Size4_Class2"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_MkIILargeBuggyBay_Size4_Class3"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        // INFERRED: the same two-vehicle tree as the captured size-4 hangars of the same family (live: Int_LargeBuggyBay_Size4_Class3 had
        // no tree, so its SRVs could not be chosen).
        ["Int_BuggyBay_Size4_Class1"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_LargeBuggyBay_Size4_Class3"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        // INFERRED (docs/srv/RHINO.md): the other large hangars (client fittables int_largebuggybay_size2/6_class3 and the "_free" variants of every
        // large family) take the layout of the Mk II large hangar of the same size, so the hangar the Rhino needs always has a tree.
        ["Int_LargeBuggyBay_Size2_Class3"]=new(Buggy,1,[("testbuggy","starter")]),
        ["Int_LargeBuggyBay_Size6_Class3"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_LargeBuggyBay_Size2_Class3_Free"]=new(Buggy,1,[("testbuggy","starter")]),
        ["Int_LargeBuggyBay_Size4_Class3_Free"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_LargeBuggyBay_Size6_Class3_Free"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_MkIILargeBuggyBay_Size2_Class3_Free"]=new(Buggy,1,[("testbuggy","starter")]),
        ["Int_MkIILargeBuggyBay_Size4_Class3_Free"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
        ["Int_MkIILargeBuggyBay_Size6_Class3_Free"]=new(Buggy,1,[("testbuggy","starter"),("combat_multicrew_srv_01","default")]),
    };
    /// <summary>
    /// A large planetary vehicle hangar (Int_LargeBuggyBay_*, Int_MkIILargeBuggyBay_*). EVIDENCE: the Rhino loadouts' store text (resources/loadouts
    /// locStrings, full-20261105-015004) says the Rhino needs a large planetary vehicle hangar, not included; the client text of these modules reads
    /// "Module designed to house ground-based vehicles, including large varieties".
    /// </summary>
    internal static bool LargeBay(string? module)=>module is not null&&module.Contains("LargeBuggyBay",StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether the bay module <paramref name="module"/> can hold <paramref name="loadout"/>: same bay family, and a large hangar for a large vehicle.</summary>
    internal static bool Accepts(string? module,Loadout loadout)=>BayLayout(module) is {} layout&&layout.Kind==loadout.Bay&&(!loadout.Large||LargeBay(module));
    /// <summary>Default fighter variant by hull (swap reply and fresh resurrect bundles); other hulls use "three".</summary>
    private static readonly Dictionary<string,string> FighterDefaults=new(StringComparer.OrdinalIgnoreCase){["Explorer_NX"]="three",["AnacondaMkII"]="one"};
    internal static Layout? BayLayout(string? module)=>module is not null&&Layouts.TryGetValue(module,out var layout)?layout:null;
    /// <summary>
    /// The planetary-vehicle restock price list, identical in every captured shipyard/prices (full-20261026-222937, full-20261027-024126,
    /// full-20261028-213150): <c>vehicles</c> {moduleId: {name, variant, restock}}.
    /// </summary>
    internal static readonly IReadOnlyList<(uint Id,string Name,string Variant,long Restock)> Vehicles=
    [
        (128049616,"TestBuggy","starter",1030),(128957073,"MEV_Rhino","starter",63850),(128986581,"Combat_Multicrew_SRV_01","default",25500),
        (129046065,"MEV_Rhino","base",0),(129046066,"MEV_Rhino","advanced",0),(129046067,"MEV_Rhino","galactic",0),
        (129046068,"MEV_Rhino","mining_galactic",0),(129046180,"MEV_Rhino","mining_advanced",0),
    ];
    /// <summary>
    /// The SRVs sold for credits at outfitting (modules/list <c>vehicles</c> priced rows, sku ELITE_HORIZONS_V_PLANETARY_LANDINGS). EVIDENCE: every
    /// modules/list of the owned captures lists only these two with an id and a cost; the cost varies by market (TestBuggy 4368/4625/5139, the
    /// Scorpion 22377), the Rhino rows never carry one. POLICY: the costs listed together in 10 captures (TestBuggy 4625, Scorpion 22377) at
    /// every outfitting market; the Rhino is never sold for credits (only its ARX store loadouts unlock it).
    /// </summary>
    internal static readonly IReadOnlyList<(uint Id,string Name,string Variant,long Cost)> PricedVehicles=
        [(128049616,"TestBuggy","starter",4625),(128986581,"Combat_Multicrew_SRV_01","default",22377)];
    internal const string VehicleSku="ELITE_HORIZONS_V_PLANETARY_LANDINGS";
    /// <summary>One rebuild of a bay subslot: the fighter's reference restock price, or the captured SRV price; 0 when neither is known.</summary>
    internal static long RestockPrice(NativeLaunchbayEntry entry,NativeReferencePrices? reference)=>Find(entry.Template,entry.Variant)?.Bundle is not null?0
        :Kind(entry.Template)==Fighter?reference?.Fighter(entry.Template,entry.Variant)?.Restock??0
        :Vehicles.Where(value=>string.Equals(value.Name,entry.Template,StringComparison.OrdinalIgnoreCase)&&value.Variant==entry.Variant)
            .Select(value=>value.Restock).FirstOrDefault();

    /// <summary>
    /// The Nomad rows of the fighters price list, EVIDENCE (shipyard/prices, full-20261031-123111): {id: {name, variant, restock}}. shipyard/prices
    /// adds a row the private reference list lacks, so the client always finds the Nomad's restock entry.
    /// </summary>
    internal static readonly IReadOnlyList<(uint Id,string Name,string Variant,long Restock)> StoreVehiclePrices=
        [(129045424,"Lander01","starter",1030),(129045536,"Lander01","base",0),(129045537,"Lander01","advanced",0),(129045538,"Lander01","galactic",0)];

    /// <param name="DefaultCost">with <paramref name="Default"/>: the default block's cost (0 for every fighter/SRV module; the Nomad lists list prices).</param>
    /// <param name="Loose">a store-loadout module that is not part of the bundle (no bundle member; the Nomad's voice pack).</param>
    /// <param name="Stock">the loadout's own default module this one replaces: its default block stays (a changed voice pack).</param>
    internal sealed record VehicleModule(uint Id,string Name,bool Default=false,uint? Clip=null,uint? Hopper=null,long DefaultCost=0,int Priority=2,bool Loose=false,
        VehicleModule? Stock=null);
    internal sealed record VehicleSlot(string Name,VehicleModule? Module);
    /// <summary>
    /// A vehicle loadout. <see cref="Kind"/> is the vehicle document's type (fighter or buggy); <see cref="Bay"/> the bay family whose subslots
    /// hold it (equal to Kind except for the Nomad: a "buggy" document in a fighter-bay subslot). <see cref="Bundle"/>/<see cref="BundleSku"/> mark a
    /// store loadout (ARX unlock, infinite rebuilds, bundle members); <see cref="Firegroup"/> is firegroup 0 (primary, secondary).
    /// </summary>
    internal sealed record Loadout(string Template,string Variant,string Kind,string Hull,float Reserve,IReadOnlyList<VehicleSlot> Modules,IReadOnlyList<VehicleSlot> FixedModules)
    {
        internal string Bay{get;init;}=Kind;
        // Captured: the fighter is free and carries 300 s of oxygen, the SRV is not free and carries 240 s (the Nomad: not free, 300 s).
        internal bool Free{get;init;}=Kind!=Buggy;
        internal uint Oxygen{get;init;}=Kind==Buggy?240_000u:300_000u;
        internal uint? Bundle{get;init;}
        internal string? BundleSku{get;init;}
        internal (uint[] Primary,uint[] Secondary) Firegroup{get;init;}=([],[]);
        /// <summary>Fits only a large planetary vehicle hangar (<see cref="LargeBay"/>): the Rhino.</summary>
        internal bool Large{get;init;}
    }
    private static VehicleSlot S(string name,VehicleModule? module=null)=>new(name,module);
    private static VehicleSlot[] FighterSlots(VehicleModule weapon,VehicleModule utility)=>
    [
        S("PaintJob"),S("Independent_Fighter_Shield",new(128731463,"Ext_Emitter_Standard")),S("SmallHardpoint1",weapon),S("SmallHardpoint2",weapon),
        S("TinyHardpoint1",utility),S("ShieldGenerator",new(128731465,"Int_ShieldGenerator_Fighter_Class1")),
        S("Armour",new(128731467,"Independent_Fighter_Armour_Standard",true)),S("WeaponColour"),S("EngineColour"),S("Decal1"),S("Decal2"),S("Decal3"),
        S("VesselVoice",new(128824469,"VoicePack_Verity",true))
    ];
    private static readonly VehicleSlot[] FighterFixed=[S("ShipCockpit",new(128734659,"Independent_Fighter_Cockpit",true))];
    private static VehicleSlot[] BuggySlots(VehicleModule powerPlant,VehicleModule distributor,VehicleModule? scanner,VehicleModule tank,VehicleModule rack,VehicleModule[] turrets)=>
    [
        S("PaintJob"),S("Decal1"),S("Decal2"),S("Decal3"),S("SmallHardpoint1"),S("PowerPlant",powerPlant),S("PowerDistributor",distributor),
        S("Radar",new(128672439,"Int_Sensors_Surface_Size1_Class1",true)),..(scanner is null?Array.Empty<VehicleSlot>():[S("SineWaveScanner",scanner)]),
        S("FuelTank",tank),S("Slot01_Size2",rack),S("Turret",turrets[0]),..(turrets.Length>1?[S("Turret2",turrets[1])]:Array.Empty<VehicleSlot>()),
        S("DataLinkScanner",new(128672441,"Hpt_DataLinkScanner")),S("Armour",new(128672435,"Scarab_Armour_Grade1")),
        S("ShieldGenerator",new(128672444,"Int_ShieldGenerator_Size0_Class3",true)),S("LifeSupport",new(128672442,"Int_LifeSupport_Size0_Class1",true)),
        S("WeaponColour"),S("VesselVoice",new(128824469,"VoicePack_Verity",true))
    ];
    private static readonly VehicleModule CargoHatch=new(128672436,"BuggyCargoBayDoor",true);
    /// <summary>Captured loadouts only (savegame GET, commander/ship, swap, restock, resurrect, specialise).</summary>
    private static readonly Loadout[] Loadouts=
    [
        new("independent_fighter","one",Fighter,"Independent_Fighter",0.24f,
            FighterSlots(new(128734696,"Hpt_BeamLaser_Fixed_Indie_Fighter"),new(128049519,"Hpt_HeatSinkLauncher_Turret_Tiny",Clip:1,Hopper:2)),FighterFixed),
        new("independent_fighter","three",Fighter,"Independent_Fighter",0.24f,
            FighterSlots(new(128734670,"Hpt_Pulselaser_Fixed_Indie_Fighter"),new(128049522,"Hpt_PlasmaPointDefence_Turret_Tiny",Clip:12,Hopper:10000)),FighterFixed),
        new("testbuggy","starter",Buggy,"TestBuggy",0.5f,
            BuggySlots(new(128672437,"Int_PowerPlant_Size0_Class1",true),new(128672438,"Int_PowerDistributor_Size0_Class1",true),
                new(128672443,"Int_SineWaveScanner_Size1_Class1",true),new(128672809,"Int_FuelTank_Size0_Class3",true),new(128064339,"Int_CargoRack_Size2_Class1"),
                [new(128672440,"Vehicle_TurretGun",Clip:2000,Hopper:0)]),
            [S("ShipCockpit",new(128672434,"TestBuggy_Cockpit",true)),S("BuggyCargoHatch",CargoHatch)]),
        new("combat_multicrew_srv_01","default",Buggy,"Combat_Multicrew_SRV_01",0.45f,
            BuggySlots(new(128986583,"Int_Powerplant_Size0_Class1_CMS",true),new(128986584,"Int_PowerDistributor_Size0_Class1_CMS",true),
                null,new(129002187,"Int_FuelTank_Size0_Class2",true),new(128064338,"Int_CargoRack_Size1_Class1"),
                [new(128986585,"Vehicle_PlasmaMinigun_TurretGun",Clip:2000,Hopper:2000),new(128986586,"Vehicle_Scorpion_MissileRack_LockOn",Clip:1,Hopper:12)]),
            [S("ShipCockpit",new(128986582,"Combat_Multicrew_SRV_01_Cockpit",true)),S("BuggyCargoHatch",CargoHatch)]),
        ..NomadLoadouts(),
        ..RhinoLoadouts(),
    ];

    private static Loadout[] NomadLoadouts()
    {
        // EVIDENCE (full-20261031-123111, specialise reply 133770 and launch reply 142230): the Nomad, an ARX store loadout (bundle 129045536 =
        // the resources/loadouts id of FORC_FDEV_V_LANDER01_LOADOUT_001, loadoutTemplate base). It sits in the fighter-bay subslot it replaced
        // (Int_FighterBay_Size5_Class1, vehicle id kept) but its document is type "buggy", hull Lander01, not free, 300 s of oxygen, reserve
        // 0.5, firegroup 0 = [336, 344] / [96]. Module slots, ids, names, default costs and the voice pack's priority 1 and 0/0 ammo are as captured.
        var standard=new Loadout("lander01","base",Buggy,"Lander01",0.5f,
        [
            S("PaintJob"),S("Decal1"),S("Decal2"),S("Decal3"),S("PowerPlant",new(128064035,"Int_Powerplant_Size2_Class3",true,DefaultCost:17793)),
            S("PowerDistributor",new(128064180,"Int_PowerDistributor_Size1_Class3",true,DefaultCost:3231)),S("Radar",new(128064218,"Int_Sensors_Size1_Class1",true,DefaultCost:517)),
            S("FuelTank",new(128672809,"Int_FuelTank_Size0_Class3",true)),S("DataLinkScanner",new(129045656,"Hpt_ShipDataLinkScanner")),
            S("BiologicalScanner",new(129045962,"Hpt_MkII_BiologicalScanner_Class1")),S("Armour",new(129045648,"Lander01_Armour_Grade1")),
            S("ShieldGenerator",new(128672444,"Int_ShieldGenerator_Size0_Class3",true)),S("LifeSupport",new(128672442,"Int_LifeSupport_Size0_Class1",true)),
            S("WeaponColour"),S("VesselVoice",new(128824469,"VoicePack_Verity",true,Clip:0,Hopper:0,Priority:1,Loose:true)),S("EngineColour"),
            S("MainEngines",new(128064072,"Int_Engine_Size2_Class5",true,DefaultCost:160224)),S("PlanetaryApproachSuite",new(128975719,"Int_PlanetApproachSuite_Advanced")),
            S("SmallHardpoint1",new(129045655,"Vehicle_Lander01_PulseLaser_Fixed_Left")),S("SmallHardpoint2",new(129045654,"Vehicle_Lander01_PulseLaser_Fixed_Right")),
            S("ShipKitChassis"),S("ShipKitEngines"),S("ShipKitDoors"),S("ShipKitInternal"),S("Hologram"),S("ShipName0"),S("ShipName1"),S("ShipID0"),S("ShipID1")
        ],[S("ShipCockpit",new(129045426,"Lander01_Cockpit",true))])
        {Bay=Fighter,Oxygen=300_000,Bundle=129045536,BundleSku="FORC_FDEV_V_LANDER01_LOADOUT_001",Firegroup=([336,344],[96])};

        // 337337 resources/loadouts: the two other editions differ only in these cosmetic slots.
        // Register each exact SKU here so both stores route it to the bay instead of reserving a fleet slot.
        Loadout Edition(string variant,uint id,string sku,Dictionary<string,VehicleModule> cosmetics)=>standard with
        {
            Variant=variant,Bundle=id,BundleSku=sku,
            Modules=standard.Modules.Select(slot=>cosmetics.TryGetValue(slot.Name,out var item)?S(slot.Name,item):slot).ToArray()
        };
        return [
            standard,
            Edition("advanced",129045537,"FORC_FDEV_V_LANDER01_LOADOUT_002",new()
            {
                ["PaintJob"]=new(129045642,"PaintJob_Lander01_01_01"),
                ["ShipKitChassis"]=new(129045622,"Lander01_ShipkitA_Chassis2"),
                ["ShipKitEngines"]=new(129045629,"Lander01_ShipkitA_Engines2"),
                ["ShipKitDoors"]=new(129045625,"Lander01_ShipkitA_Doors2")
            }),
            Edition("galactic",129045538,"FORC_FDEV_V_LANDER01_LOADOUT_003",new()
            {
                ["PaintJob"]=new(129045665,"PaintJob_Lander01_02_01"),
                ["ShipKitChassis"]=new(129045637,"Lander01_ShipkitB_Chassis1"),
                ["ShipKitEngines"]=new(129045640,"Lander01_ShipkitB_Engines1"),
                ["ShipKitDoors"]=new(129045638,"Lander01_ShipkitB_Doors1"),
                ["ShipKitInternal"]=new(129045632,"Lander01_ShipkitA_Internal2"),
                ["Hologram"]=new(129045671,"Lander01_HologramA_01")
            })
        ];
    }

    /// <summary>The Rhino's vehicle template name (lower case, as every captured tree names its template).</summary>
    internal const string Rhino="mev_rhino";
    /// <summary>
    /// The Rhino's product sku: the resources/loadouts ship block of every Rhino loadout. EVIDENCE (full-20261113-023323, the client's own POST event
    /// allSkus list = its entitlement set E): the official set held ELITE_V_MEV_RHINO beside ELITE_V_LANDER01 and ELITE_V_LARGEBUGGYBAY_FREE. No
    /// client check of it was found (the exe holds no ELITE_V_ literal; the Nomad flew locally without ELITE_V_LANDER01). POLICY (precaution): a
    /// commander who owns any Rhino store loadout is also entitled to it, as on the official server (<see cref="DerivedEntitlements"/>).
    /// </summary>
    internal const string RhinoSku="ELITE_V_MEV_RHINO";
    /// <summary>The vehicle product skus implied by owned store loadout skus (<see cref="RhinoSku"/> for any owned Rhino loadout).</summary>
    internal static IEnumerable<string> DerivedEntitlements(IReadOnlyCollection<string> owned)
        =>Loadouts.Any(value=>value.Template==Rhino&&value.BundleSku is {} sku&&owned.Contains(sku))?[RhinoSku]:[];
    /// <summary>
    /// The five ARX store loadouts of the Rhino (docs/srv/RHINO.md). EVIDENCE: resources/loadouts (full-20261105-015004 body 000003010)
    /// FORC_FDEV_V_MEV_RHINO_LOADOUT_001..005 = ids 129046065/66/67/68/180, loadoutTemplate base/advanced/galactic/mining_galactic/
    /// mining_advanced, ship block {id 128957073, item_name MEV_Rhino, category vehicle, sku ELITE_V_MEV_RHINO}; the same ids and variants are
    /// the captured shipyard/prices vehicle rows (<see cref="Vehicles"/>). Every functional module, id, name, ammunition, default block (cost:
    /// PowerPlant 1977, otherwise 0) and bundle member is as listed there; the five variants share the fit and differ only in cosmetics.
    /// Modules the loadout lists without a bundle member (PaintJob, ShipKitSpoiler/Chassis/Bumper, VesselVoice) are <c>Loose</c>.
    /// Document form as the Nomad's captured documents (the loadout entry is not the vehicle document): the voice pack priority 1 and ammo 0/0.
    /// Every module name is a client 334925 fittable (client library resources.tsv). The client resolves modules by name: neither its item
    /// archive nor its exe holds any numeric module id, not even the proven TestBuggy_Cockpit 128672434.
    /// INFERENCE: fixed modules ShipCockpit MEV_Rhino_Cockpit 128957074 (the name is a client fittable; the id sits between the hull 128957073
    /// and the armour 128957075, the hull/cockpit adjacency of the Scorpion 128986581/128986582) and BuggyCargoHatch BuggyCargoBayDoor (shared by
    /// both captured SRVs). No mineral-scanner slot: the official loadout lists none and no local source has its id (LOCKED-MODULES.md).
    /// POLICY: reserve 0.5 (the TestBuggy's), 240 s of oxygen like the other SRVs; empty cosmetic slots PaintJob, Decal1-3, WeaponColour and the
    /// ship-kit/hologram slots the advanced/galactic variants fill.
    /// </summary>
    private static Loadout[] RhinoLoadouts()
    {
        VehicleModule D(uint id,string name,long cost=0,uint? clip=null,uint? hopper=null)=>new(id,name,true,clip,hopper,cost);
        VehicleModule M(uint id,string name,uint? clip=null,uint? hopper=null)=>new(id,name,false,clip,hopper);
        VehicleModule L(uint id,string name)=>new(id,name,Loose:true);
        (uint Bundle,string Variant,VehicleModule? Paint,(VehicleModule Spoiler,VehicleModule Wheels,VehicleModule Chassis,VehicleModule Bumper)? Kit,VehicleModule? Hologram)[] variants=
        [
            (129046065,"base",null,null,null),
            (129046066,"advanced",L(129045984,"PaintJob_MEV_Rhino_02_01"),
                (L(129045970,"MEV_Rhino_ShipkitA_Spoiler1"),M(129045972,"MEV_Rhino_ShipkitA_Wheels1"),L(129045968,"MEV_Rhino_ShipkitA_Chassis1"),L(129045966,"MEV_Rhino_ShipkitA_Bumper1")),null),
            (129046067,"galactic",L(129046049,"PaintJob_MEV_Rhino_05_05"),
                (L(129045976,"MEV_Rhino_ShipkitB_Spoiler1"),M(129045977,"MEV_Rhino_ShipkitB_Wheels1"),L(129045975,"MEV_Rhino_ShipkitB_Chassis1"),L(129045974,"MEV_Rhino_ShipkitB_Bumper1")),
                M(129046023,"MEV_Rhino_HologramA_05")),
            (129046068,"mining_galactic",L(129046049,"PaintJob_MEV_Rhino_05_05"),
                (L(129045976,"MEV_Rhino_ShipkitB_Spoiler1"),M(129045977,"MEV_Rhino_ShipkitB_Wheels1"),L(129045975,"MEV_Rhino_ShipkitB_Chassis1"),L(129045974,"MEV_Rhino_ShipkitB_Bumper1")),
                M(129046023,"MEV_Rhino_HologramA_05")),
            (129046180,"mining_advanced",L(129045984,"PaintJob_MEV_Rhino_02_01"),
                (L(129045970,"MEV_Rhino_ShipkitA_Spoiler1"),M(129045972,"MEV_Rhino_ShipkitA_Wheels1"),L(129045968,"MEV_Rhino_ShipkitA_Chassis1"),L(129045966,"MEV_Rhino_ShipkitA_Bumper1")),null),
        ];
        return variants.Select((variant,index)=>new Loadout(Rhino,variant.Variant,Buggy,"MEV_Rhino",0.5f,
        [
            S("PaintJob",variant.Paint),S("Decal1"),S("Decal2"),S("Decal3"),
            S("PowerPlant",D(128064033,"Int_Powerplant_Size2_Class1",1977)),S("PowerDistributor",D(129046178,"Int_PowerDistributor_Size0_Class1_RNO")),
            S("Radar",D(128672439,"Int_Sensors_Surface_Size1_Class1")),S("SineWaveScanner",D(128672443,"Int_SineWaveScanner_Size1_Class1")),
            S("FuelTank",D(129046179,"Int_FuelTank_Size0_Class4")),S("Slot01_Size6",M(128064343,"Int_CargoRack_Size6_Class1")),
            S("Slot02_Size3",M(128064340,"Int_CargoRack_Size3_Class1")),S("Turret",M(128672440,"Vehicle_TurretGun",2000,0)),
            S("DataLinkScanner",M(128672441,"Hpt_DataLinkScanner")),S("Armour",M(128957075,"MEV_Rhino_Armour")),
            S("ShieldGenerator",D(128672444,"Int_ShieldGenerator_Size0_Class3")),S("LifeSupport",D(128672442,"Int_LifeSupport_Size0_Class1")),
            S("MiningRigDeployment",D(129046053,"Int_MiningRigDeployment",clip:12,hopper:0)),S("Refinery",D(129046054,"Int_RefinerySRV_Size1_Class3")),
            S("WeaponColour"),S("VesselVoice",new(128824469,"VoicePack_Verity",true,Clip:0,Hopper:0,Priority:1,Loose:true)),
            S("ShipKitSpoiler",variant.Kit?.Spoiler),S("ShipKitWheels",variant.Kit?.Wheels),S("ShipKitChassis",variant.Kit?.Chassis),S("ShipKitBumper",variant.Kit?.Bumper),
            S("Hologram",variant.Hologram)
        ],[S("ShipCockpit",new(128957074,"MEV_Rhino_Cockpit",true)),S("BuggyCargoHatch",CargoHatch)])
        {Bundle=variant.Bundle,BundleSku="FORC_FDEV_V_MEV_RHINO_LOADOUT_00"+(index+1).ToString(CultureInfo.InvariantCulture),Large=true}).ToArray();
    }
    internal static Loadout? Find(string template,string variant)=>Loadouts.FirstOrDefault(value=>
        string.Equals(value.Template,template,StringComparison.OrdinalIgnoreCase)&&string.Equals(value.Variant,variant,StringComparison.Ordinal));
    /// <summary>The bay family (fighter or buggy) whose subslots hold <paramref name="template"/>; the vehicle document type is <see cref="Loadout.Kind"/>.</summary>
    internal static string? Kind(string template)=>Loadouts.FirstOrDefault(value=>string.Equals(value.Template,template,StringComparison.OrdinalIgnoreCase))?.Bay;
    /// <summary>The store loadout (ARX unlock) behind loadout sku <paramref name="sku"/>, or null (ship loadouts and unmodelled vehicles).</summary>
    internal static Loadout? StoreLoadout(string sku)=>Loadouts.FirstOrDefault(value=>value.BundleSku==sku);
    internal static bool Infinite(NativeLaunchbayEntry entry)=>Find(entry.Template,entry.Variant)?.Bundle is not null;

    // ---------- vehicle cosmetics ----------
    /// <summary>
    /// Vehicle hulls with cosmetics of their own (client item names PaintJob_&lt;hull&gt;_*, &lt;hull&gt;_Shipkit*, &lt;hull&gt;_Hologram*), the unmodelled fighters
    /// included. No ship hull starts with one of them.
    /// </summary>
    private static readonly string[] VehicleHulls=[..Loadouts.Select(value=>value.Hull).Distinct(StringComparer.OrdinalIgnoreCase),"Federation_Fighter","Empire_Fighter"];
    /// <summary>The vehicle hull a cosmetic is made for, or null for a ship's own or a generic one (decal, colour, voice).</summary>
    internal static string? CosmeticHull(string name)
    {
        const string Paint="PaintJob_";
        var item=name.StartsWith(Paint,StringComparison.OrdinalIgnoreCase)?name.AsSpan(Paint.Length):name.AsSpan();
        foreach(var hull in VehicleHulls)
            if(item.Length>hull.Length&&item[hull.Length]=='_'&&item.StartsWith(hull,StringComparison.OrdinalIgnoreCase))return hull;
        return null;
    }
    /// <summary>
    /// The loadout's module slots with the vehicle's own cosmetics (<see cref="NativeLaunchbayEntry.Cosmetics"/>) laid over them. An item made for another
    /// vehicle is left out: an older server that keeps unknown members can carry a paint over to the vehicle it switches the subslot to.
    /// </summary>
    internal static IReadOnlyList<VehicleSlot> Fitted(NativeLaunchbayEntry entry,Loadout loadout)=>entry.Cosmetics is not {Count:>0} cosmetics?loadout.Modules
        :loadout.Modules.Select(slot=>cosmetics.FirstOrDefault(value=>value.Slot==slot.Name) is not {} own
            ||own.Module is {} made&&CosmeticHull(made.Name) is {} hull&&!hull.Equals(loadout.Hull,StringComparison.OrdinalIgnoreCase)?slot
            :slot with{Module=own.Module is not {} item?null
                :slot.Module is {Default:true} stock?stock with{Id=item.Id,Name=item.Name,Default=false,Stock=stock}
                :new(item.Id,item.Name,Priority:slot.Name.StartsWith("ShipKit",StringComparison.Ordinal)?1:2,Loose:true)}).ToArray();
    /// <summary>
    /// The entry with <paramref name="module"/> in cosmetic slot <paramref name="slot"/> (null empties it). The loadout's own module there, or emptying a
    /// slot whose module is the vehicle's default (the voice), only drops the change.
    /// </summary>
    internal static NativeLaunchbayEntry Dress(NativeLaunchbayEntry entry,VehicleSlot slot,NativeModuleDefinition? module)
    {
        var rows=(entry.Cosmetics??[]).Where(value=>value.Slot!=slot.Name).ToList();
        if(module is null?slot.Module is {Default:false}:module.Id!=slot.Module?.Id)rows.Add(new(slot.Name,module));
        return entry with{Cosmetics=rows.Count==0?null:rows};
    }
    private static bool SoundCosmetics(IReadOnlyList<NativeVehicleCosmetic> rows)=>rows.Count is >0 and <=MaximumCosmetics
        &&rows.All(row=>row is not null&&Name(row.Slot)&&NativeShipyardServices.CosmeticSlot(row.Slot)
            &&(row.Module is not {} module||module.Id is not(0 or uint.MaxValue)&&module.Name is {Length:>0 and <=MaximumCosmeticName}&&!module.Name.Any(char.IsControl)))
        &&rows.Select(row=>row.Slot).Distinct(StringComparer.Ordinal).Count()==rows.Count;

    // ---------- reconciliation and validation ----------
    internal static IReadOnlyList<NativeLaunchbayEntry> Entries(NativeCommanderSave save,uint ship)=>save.LaunchBays.TryGetValue(ship,out var entries)?entries:[];
    /// <summary>Highest vessel or vehicle id ever seen by the save.</summary>
    internal static uint HighWater(NativeCommanderSave save)=>Math.Max(Math.Max(save.VesselIdHighWater,save.Snapshot.Vessels.Max(value=>value.Id)),
        save.LaunchBays.Values.SelectMany(value=>value).Select(value=>value.VehicleId).DefaultIfEmpty(0u).Max());

    /// <summary>
    /// Makes the tree match the fitted bay modules: entries of removed ships or bays are dropped, a subslot keeps its
    /// entry while its kind matches, and every new subslot gets the next vehicle id (slot order, then subslot order).
    /// VesselIdHighWater covers every id ever allocated. Returns the same instance when nothing changes.
    /// </summary>
    internal static NativeCommanderSave Reconcile(NativeCommanderSave save)
    {
        var high=HighWater(save);
        var vesselIds=save.Snapshot.Vessels.Select(value=>value.Id).ToHashSet();var used=new HashSet<uint>();
        var result=new Dictionary<uint,IReadOnlyList<NativeLaunchbayEntry>>();var changed=false;
        foreach(var ship in save.Snapshot.Vessels.Where(value=>value.ParentShipId is null))
        {
            var existing=Entries(save,ship.Id);var entries=new List<NativeLaunchbayEntry>();
            foreach(var slot in ship.Modules)
            {
                if(BayLayout(slot.Module?.Name) is not {} layout)continue;
                var templates=layout.Subslots??Enumerable.Repeat(("independent_fighter",FighterDefaults.GetValueOrDefault(ship.Name,"three")),layout.FighterSubslots).ToArray();
                for(var index=0;index<templates.Count;index++)
                {
                    var sub="SubSlot"+index.ToString(CultureInfo.InvariantCulture);
                    // A fighter subslot keeps any (specialised) fighter; an SRV subslot keeps its layout's own template or any modelled SRV the bay
                    // accepts (a specialised Rhino in a large hangar, a swapped Scarab/Scorpion), so a commit never puts the default back.
                    var kept=existing.FirstOrDefault(value=>value.Slot==slot.Name&&value.SubSlot==sub&&Kind(value.Template)==layout.Kind
                        &&(layout.Kind==Fighter||value.Template==templates[index].Template
                            ||Find(value.Template,value.Variant) is {} held&&Accepts(slot.Module?.Name,held))
                        &&!vesselIds.Contains(value.VehicleId)&&!used.Contains(value.VehicleId)&&value.VehicleId is not(0 or uint.MaxValue));
                    if(kept is null)
                    {
                        if(high>=uint.MaxValue-1)throw new NativeDataException(409,"Native vessel identities are exhausted.");
                        kept=new(){Slot=slot.Name,SubSlot=sub,Template=templates[index].Template,Variant=templates[index].Variant,VehicleId=++high,Rebuilds=layout.Rebuilds};
                    }
                    used.Add(kept.VehicleId);entries.Add(kept);
                }
            }
            if(entries.Count>MaximumEntriesPerShip)throw new NativeDataException(409,"The ship has more launch-bay subslots than the local bound.");
            if(entries.Count>0)result[ship.Id]=entries;
            if(!entries.SequenceEqual(existing))changed=true;
        }
        // Player state only exists on the current ship: a controlled flag elsewhere, on a vehicle in its bay, or a second one is stale.
        var pilot=false;
        foreach(var (ship,entries) in result.ToArray())
        {
            var normalised=entries.Select(value=>
            {
                var keep=value.PlayerControlled&&value.Deployed&&ship==save.Snapshot.CurrentVesselId&&!pilot;
                if(keep)pilot=true;
                var surface=keep && value.SurfaceFrame is {} at && NativeSurfaceResume.Matches(save,at) ? value.SurfaceFrame : null;
                return value.PlayerControlled==keep&&surface==value.SurfaceFrame?value:value with{PlayerControlled=keep,SurfaceFrame=surface};
            }).ToArray();
            if(!normalised.SequenceEqual(entries)){result[ship]=normalised;changed=true;}
        }
        // On foot only next to the current ship or one of its deployed vehicles; anything else (ship swapped, vehicle docked) is stale.
        var onFoot=save.OnFoot is {} foot&&(foot.VesselId==save.Snapshot.CurrentVesselId
            ||result.GetValueOrDefault(save.Snapshot.CurrentVesselId)?.Any(value=>value.VehicleId==foot.VesselId&&value.Deployed)==true)?save.OnFoot:null;
        if(onFoot!=save.OnFoot)changed=true;
        // The mark covers every vehicle id, kept, new or dropped; a save without bays keeps its mark untouched.
        var mark=Math.Max(save.VesselIdHighWater,save.LaunchBays.Values.SelectMany(value=>value).Concat(result.Values.SelectMany(value=>value))
            .Select(value=>value.VehicleId).DefaultIfEmpty(0u).Max());
        if(!changed&&result.Count==save.LaunchBays.Count&&mark==save.VesselIdHighWater)return save;
        return save with{LaunchBays=result,VesselIdHighWater=mark,OnFoot=onFoot};
    }

    /// <summary>Bounds and identity rules. Entries of a vessel that no longer exists are tolerated (Reconcile drops them).</summary>
    internal static void Validate(NativeCommanderSave save)
    {
        var bays=save.LaunchBays;
        if(bays is null||bays.Count>save.Snapshot.Vessels.Count+64)throw new ArgumentException("Invalid native launch-bay map.");
        var vesselIds=save.Snapshot.Vessels.Select(value=>value.Id).ToHashSet();var vehicles=new HashSet<uint>();
        foreach(var (ship,entries) in bays)
        {
            if(entries is null||entries.Count is 0 or >MaximumEntriesPerShip||entries.Any(value=>value is null))throw new ArgumentException("Invalid native launch-bay entries.");
            if(entries.Select(value=>(value.Slot,value.SubSlot)).Distinct().Count()!=entries.Count)throw new ArgumentException("Duplicate native launch-bay subslot.");
            foreach(var entry in entries)
            {
                if(!Name(entry.Slot)||!Name(entry.SubSlot)||!Name(entry.Template)||!Name(entry.Variant))throw new ArgumentException("Invalid native launch-bay names.");
                if(entry.VehicleId is 0 or uint.MaxValue||vesselIds.Contains(entry.VehicleId)||entry.VehicleId==ship||!vehicles.Add(entry.VehicleId))
                    throw new ArgumentException("Native launch-bay vehicle ids must be unique and distinct from vessel ids.");
                if(save.VesselIdHighWater!=0&&entry.VehicleId>save.VesselIdHighWater)throw new ArgumentException("Native launch-bay vehicle id exceeds the vessel high-water mark.");
                if(entry.Rebuilds>1000||!double.IsFinite(entry.Cooldown)||entry.Cooldown is <0 or >MaximumCooldown)throw new ArgumentException("Invalid native launch-bay counters.");
                if(entry.PlayerControlled&&!entry.Deployed)throw new ArgumentException("A player-controlled native vehicle must be deployed.");
                if(entry.PurchasedAt is <0 or >MaximumPurchaseTime)throw new ArgumentException("Invalid native launch-bay purchase time.");
                if(entry.Firegroups is {} groups&&!SoundGroups(groups)||entry.FiregroupSelected>=VehicleGroupCount)
                    throw new ArgumentException("Invalid native launch-bay vehicle weapon groups.");
                if(entry.Cosmetics is {} cosmetics&&!SoundCosmetics(cosmetics))throw new ArgumentException("Invalid native launch-bay vehicle cosmetics.");
            }
        }
        if(bays.Values.SelectMany(value=>value).Count(value=>value.PlayerControlled)>1)throw new ArgumentException("At most one native vehicle is player-controlled.");
        if(save.OnFoot is {} foot&&(foot.VesselId is 0 or uint.MaxValue||foot.LoadoutId==0||foot.MarketId is 0 or ulong.MaxValue
            ||foot.DockedMarket is 0 or ulong.MaxValue||foot.Environment>MaximumEnvironment
            ||foot.SettlementMarket is 0 or ulong.MaxValue))throw new ArgumentException("Invalid native on-foot state.");
        if(save.OnFoot?.MarketFrame is {} at&&(save.OnFoot.MarketId is null||(at.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem
            ||!double.IsFinite(at.Position.X)||!double.IsFinite(at.Position.Y)||!double.IsFinite(at.Position.Z)
            ||!double.IsFinite(at.RotationVector.X)||!double.IsFinite(at.RotationVector.Y)||!double.IsFinite(at.RotationVector.Z)))
            throw new ArgumentException("Invalid native on-foot market frame.");
    }
    private static bool Name(string? value)=>value is {Length:>0 and <=MaximumName}&&value.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_');

    internal static NativeCommanderSave With(NativeCommanderSave save,uint ship,NativeLaunchbayEntry entry)
    {
        if(!entry.Deployed || !entry.PlayerControlled)entry=entry with{SurfaceFrame=null};
        var map=new Dictionary<uint,IReadOnlyList<NativeLaunchbayEntry>>(save.LaunchBays)
            {[ship]=Entries(save,ship).Select(value=>value.Slot==entry.Slot&&value.SubSlot==entry.SubSlot?entry:value).ToArray()};
        return save with{LaunchBays=map};
    }

    /// <summary>
    /// Marks <paramref name="vehicle"/> (a deployed vehicle of the current ship) as the one the commander pilots and clears the mark
    /// everywhere else; null clears it everywhere (the commander is in the ship). Returns the same instance when nothing changes.
    /// </summary>
    internal static NativeCommanderSave Pilot(NativeCommanderSave save,uint? vehicle)
    {
        if(save.LaunchBays.Values.SelectMany(value=>value).All(value=>value.PlayerControlled==(value.VehicleId==vehicle)))return save;
        return save with{LaunchBays=save.LaunchBays.ToDictionary(pair=>pair.Key,pair=>(IReadOnlyList<NativeLaunchbayEntry>)pair.Value
            .Select(value=>value.PlayerControlled==(value.VehicleId==vehicle)?value:value with{PlayerControlled=value.VehicleId==vehicle,SurfaceFrame=null}).ToArray())};
    }

    // ---------- projections ----------
    /// <summary>
    /// The ship's launchbay object (empty for a ship without a bay). Full form: vehicle {slot, fuel, health, vanity,
    /// modules, fixedModules}. Compact form (vehicle/dock, ships/list): vehicle {slot, commander_id}.
    /// </summary>
    internal static JsonObject Tree(NativeCommanderSave save,uint ship,bool compact=false)
    {
        var root=new JsonObject();
        foreach(var entry in Entries(save,ship))
        {
            if(root[entry.Slot] is not JsonObject bay)root[entry.Slot]=bay=new JsonObject();
            var loadout=Find(entry.Template,entry.Variant);
            // EVIDENCE: the Nomad's subslot reads hasInfiniteRebuilds, isBundle and isEarlyAccess 1 (specialise and dock replies); every other
            // captured subslot reads 0.
            var store=loadout?.Bundle is not null;
            bay[entry.SubSlot]=new JsonObject
            {
                ["template"]=new JsonObject{["name"]=entry.Template,["variant"]=entry.Variant},
                ["vehicle"]=compact||loadout is null?new JsonObject{["slot"]=entry.VehicleId,["commander_id"]=save.Snapshot.CommanderNativeId}:Vehicle(entry,loadout),
                ["deployed"]=entry.Deployed,["rebuilds"]=entry.Rebuilds,["cooldown"]=entry.Cooldown,
                ["hasInfiniteRebuilds"]=store,["isBundle"]=store,["isEarlyAccess"]=store
            };
        }
        return root;
    }
    private static JsonObject Vehicle(NativeLaunchbayEntry entry,Loadout loadout)=>new()
    {
        ["slot"]=entry.VehicleId,["fuel"]=Fuel(loadout,false),["health"]=Health(),["vanity"]=new JsonObject{["name"]="",["shipid"]=null},
        ["modules"]=Slots(Fitted(entry,loadout),false,false,loadout.Bundle),["fixedModules"]=Slots(loadout.FixedModules,false,false,loadout.Bundle)
    };
    private static JsonObject Fuel(Loadout loadout,bool totals)
    {
        var fuel=new JsonObject{["main"]=new JsonObject{["capacity"]=0,["level"]=0},["reserve"]=new JsonObject{["capacity"]=loadout.Reserve,["level"]=loadout.Reserve}};
        if(totals){fuel["lvl"]=0;fuel["capacity"]=0;}
        return fuel;
    }
    // Bay vehicles are always stored repaired: integrity and paintwork read 0 in every captured tree.
    private static JsonObject Health()=>new(){["hull"]=NativeStationModel.FullHealth,["shield"]=NativeStationModel.FullHealth,["shieldup"]=true,
        ["integrity"]=0,["paintwork"]=0,["caustic"]=0,["scorch"]=0};
    /// <param name="bundle">a store loadout's bundle id: every module not marked Loose carries bundle "&lt;id&gt;" before its default block (EVIDENCE: a
    /// JSON string in the launch reply, while the document's own bundle member is a number).</param>
    private static JsonObject Slots(IReadOnlyList<VehicleSlot> slots,bool excess,bool free,uint? bundle=null)
    {
        var output=new JsonObject();
        foreach(var slot in slots)
        {
            if(slot.Module is not {} module){output[slot.Name]=new JsonObject();continue;}
            // Captured fresh trees: value 0, free 0, priority 2, full health.
            var item=new JsonObject{["id"]=module.Id,["name"]=module.Name,["value"]=0,["unloaned"]=0,["free"]=free&&!slot.Name.Equals("ShipCockpit",StringComparison.Ordinal),
                ["health"]=NativeStationModel.FullHealth,["on"]=true,["priority"]=module.Priority};
            if(module.Clip is {} clip)item["ammo"]=new JsonObject{["clip"]=clip,["hopper"]=module.Hopper??0};
            if(excess)item["excess"]=0;
            if(bundle is {} id&&!module.Loose)item["bundle"]=id.ToString(CultureInfo.InvariantCulture);
            if((module.Default?module:module.Stock) is {} stock)item["default"]=new JsonObject{["id"]=stock.Id,["name"]=stock.Name,["cost"]=stock.DefaultCost};
            output[slot.Name]=new JsonObject{["module"]=item};
        }
        return output;
    }
    /// <summary>
    /// The vehicle as its own vessel document (vehicle/launch reply, specialise reply): captured key order, NPC-crew
    /// constants, launchbay lastLocation. <paramref name="location"/> is the launch UA frame, or null while in the bay.
    /// <paramref name="launchedAt"/> (unix seconds, launch replies only) adds the launch-reply members: purchaseDate, and for an
    /// SRV firegroupSelected and cargoLastModified (captured SRV launch; values are POLICY: the launch time and selection 0).
    /// A store loadout (the Nomad) carries them in the specialise reply too, dated by the entry's PurchasedAt, plus bundle and bundleSKU
    /// (EVIDENCE: specialise reply 133770 and launch reply 142230 carry the same purchaseDate; cargoLastModified.ms is POLICY 0).
    /// </summary>
    internal static JsonObject VehicleDocument(NativeCommanderSave save,uint parent,NativeLaunchbayEntry entry,NativeLocationStringValue? location,long? launchedAt=null)
    {
        var loadout=Find(entry.Template,entry.Variant)??throw new NativeDataException(409,"No local loadout is known for that vehicle.");
        var owner=save.Snapshot.CommanderNativeId;var buggy=loadout.Kind==Buggy;
        var dated=loadout.Bundle is not null?entry.PurchasedAt??launchedAt:launchedAt;
        JsonObject Bay()=>new(){["type"]="launchbay",["ship"]=new JsonObject{["commander_id"]=owner,["slot"]=parent},["slot"]=entry.Slot,["subslot"]=entry.SubSlot};
        var firegroups=new JsonObject();
        foreach(var group in entry.Firegroups??DefaultGroups(loadout))firegroups[group.Index.ToString(CultureInfo.InvariantCulture)]=new JsonObject
            {["primary"]=new JsonArray(group.Primary.Select(value=>(JsonNode?)value).ToArray()),
             ["secondary"]=new JsonArray(group.Secondary.Select(value=>(JsonNode?)value).ToArray())};
        var capacitors=new JsonObject();
        for(var index=0;index<3;index++)capacitors[index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["energy"]=null,["pips"]=4};
        var document=new JsonObject
        {
            ["id"]=entry.VehicleId,["owner"]=owner,["type"]=loadout.Kind,["name"]=loadout.Hull,["alive"]=true,["legalStates"]=new JsonArray(),
            ["isHot"]=false,["isImpounded"]=false,["free"]=loadout.Free,["cockpitBreached"]=false,["oxygenRemaining"]=loadout.Oxygen,["radarRangeSelection"]=6,["weaponMode"]=3,
            ["fingerprint"]=0
        };
        // A stored selection is served for any vehicle (the captured fighter launch carries no member while none was uploaded).
        if(dated is not null&&buggy||entry.FiregroupSelected is not null)document["firegroupSelected"]=entry.FiregroupSelected??0;
        foreach(var (key,value) in new (string,JsonNode?)[]
        {
            ("health",Health()),("fuel",Fuel(loadout,true)),("firegroups",firegroups),("capacitors",capacitors),
            ("value",new JsonObject{["hull"]=0,["modules"]=0,["cargo"]=0,["total"]=0,["unloaned"]=0}),("saleValue",0),("excess",0),
            ("modules",Slots(Fitted(entry,loadout),true,loadout.Bundle is null,loadout.Bundle)),("fixedModules",Slots(loadout.FixedModules,false,false,loadout.Bundle)),
            ("location",location is {} frame?UaPlace(save,frame):Bay()),("lastLocation",Bay()),("reserve",new JsonObject{["lvl"]=1}),("vanity",new JsonArray())
        })document[key]=value;
        if(dated is {} seconds)
        {
            document["purchaseDate"]=DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'",CultureInfo.InvariantCulture);
            if(loadout.Bundle is {} bundle){document["bundle"]=bundle;document["bundleSKU"]=loadout.BundleSku;}
            // Captured order: the SRV lists cargo and cargoLastModified before parentShipId, the fighter parentShipId before cargo.
            if(buggy)
            {
                document["cargo"]=new JsonArray();document["cargoLastModified"]=new JsonObject{["sec"]=seconds,["ms"]=0};
                document["parentShipId"]=parent;return document;
            }
        }
        document["parentShipId"]=parent;document["cargo"]=new JsonArray();
        return document;
    }
    /// <summary>A UA location member {type ua, ua, landed false, system, systemName} (vehicle and suit documents).</summary>
    internal static JsonObject UaPlace(NativeCommanderSave save,NativeLocationStringValue frame)
    {
        var system=frame.Address&0x007F_FFFF_FFFF_FFFFUL;
        return new(){["type"]="ua",["ua"]=NativeLocationStringCodec.Format(frame),["landed"]=false,["system"]=system,
            ["systemName"]=save.SystemMetadata is {} metadata&&metadata.Address==system?metadata.Name:""};
    }

    /// <summary>Adds launchbay to every ordinary vessel of the GET savegame document (empty object without a bay).</summary>
    internal static string Compose(string json,NativeCommanderSave save)
    {
        var root=JsonNode.Parse(json)!.AsObject();
        foreach(var node in root["vessels"]!.AsArray())
        {
            var ship=node!.AsObject();
            if(ship["parentShipId"] is not null)continue;
            ship["launchbay"]=Tree(save,ship["id"]!.GetValue<uint>());
        }
        return root.ToJsonString(Wire.Json);
    }

    // ---------- vehicle weapon groups ----------
    /// <summary>Eight groups per vehicle (every captured vehicle document and upload); a weapon number is below 1024 like a ship's (the captured maximum is 776).</summary>
    private const int VehicleGroupCount=8,WeaponCeiling=1024,WeaponListLength=8192;
    /// <summary>The loadout's groups: group 0 as captured for that vehicle (the Nomad's), the rest empty.</summary>
    internal static IReadOnlyList<NativeFiregroupSnapshot> DefaultGroups(Loadout loadout)=>Enumerable.Range(0,VehicleGroupCount)
        .Select(index=>index==0?new NativeFiregroupSnapshot(0,loadout.Firegroup.Primary,loadout.Firegroup.Secondary):new NativeFiregroupSnapshot((uint)index,[],[])).ToArray();
    /// <summary>
    /// An uploaded selected group (<c>firegroupSelected</c>, ship and vehicle state): a finite number, rounded and clamped to 0..groups-1 (a ship
    /// whose groups were never uploaded counts the client's eight); null for a missing member, text (the client's "Invalid" = unset) or any other kind.
    /// </summary>
    internal static uint? SelectedGroup(JsonNode? value,int groups)=>value is JsonValue number&&number.GetValueKind()==JsonValueKind.Number
        &&number.TryGetValue<double>(out var raw)&&double.IsFinite(raw)
        ?(uint)Math.Clamp(Math.Round(raw,MidpointRounding.AwayFromZero),0,(groups>0?groups:VehicleGroupCount)-1):null;
    private static bool SoundGroups(IReadOnlyList<NativeFiregroupSnapshot> groups)
    {
        if(groups.Count!=VehicleGroupCount)return false;
        for(var index=0;index<groups.Count;index++)
            if(groups[index] is not {} group||group.Index!=(uint)index||!SoundWeapons(group.Primary)||!SoundWeapons(group.Secondary))return false;
        return true;
    }
    private static bool SoundWeapons(IReadOnlyList<uint>? weapons)=>weapons is not null&&weapons.Count<=WeaponCeiling&&weapons.All(value=>value<WeaponCeiling)
        &&weapons.Distinct().Count()==weapons.Count;
    /// <summary>
    /// The weapon groups a launched vehicle's upload state names, applied over the subslot's current groups (or its loadout default), or null when
    /// it names none. Lenient like a ship's lists (NativeSavegameUpload R8): a group index above 7, a value that is not a text list, a non-index or
    /// a repeated entry is dropped; nothing here refuses an upload.
    /// </summary>
    private static IReadOnlyList<NativeFiregroupSnapshot>? UploadedGroups(JsonObject state,NativeLaunchbayEntry entry)
    {
        if(Find(entry.Template,entry.Variant) is not {} loadout)return null;
        NativeFiregroupSnapshot[]? groups=null;
        foreach(var (key,value) in state)
        {
            var path=key.Split('.');
            if(path.Length!=3||path[0]!="firegroups"||path[2] is not("primary" or "secondary")||path[1].Length is 0 or >1||path[1][0] is <'0' or >'7')continue;
            if(value is not JsonValue text||!text.TryGetValue<string>(out var list)||list.Length>WeaponListLength)continue;
            var weapons=new List<uint>();
            foreach(var item in list.Split(',',StringSplitOptions.RemoveEmptyEntries))
                if(uint.TryParse(item.AsSpan().Trim(' '),NumberStyles.None,CultureInfo.InvariantCulture,out var number)&&number<WeaponCeiling&&!weapons.Contains(number))weapons.Add(number);
            groups??=[..entry.Firegroups??DefaultGroups(loadout)];
            var index=path[1][0]-'0';
            groups[index]=path[2]=="primary"?groups[index] with{Primary=[..weapons]}:groups[index] with{Secondary=[..weapons]};
        }
        return groups;
    }

    // ---------- savegame upload ----------
    internal abstract record Patch;
    private sealed record CooldownPatch(uint Ship,string Slot,string SubSlot,double Cooldown):Patch;
    private sealed record SurfacePatch(uint Vessel,bool Suit,NativeLocationStringValue Frame):Patch;
    /// <summary>The worn suit's uploaded environment while it stands at <paramref name="Market"/> (docked form).</summary>
    private sealed record EnvironmentPatch(ulong Suit,ulong Market,uint Environment):Patch;
    /// <summary>Where the worn suit of an undocked ship stands: inside the settlement <paramref name="Market"/>, or on open ground (null).</summary>
    private sealed record SettlementPatch(ulong Suit,ulong? Market):Patch;
    /// <summary>The launched vehicle's uploaded weapon groups and/or selected group (owner report 2026-12-19), for the subslot holding it.</summary>
    private sealed record VehicleGroupsPatch(uint Ship,string Slot,string SubSlot,uint VehicleId,IReadOnlyList<NativeFiregroupSnapshot>? Firegroups,uint? Selected):Patch;
    /// <summary>
    /// Host-side pre-pass over a savegame PUT. Removes <c>launchbay.&lt;slot&gt;.&lt;sub&gt;.cooldown</c> state keys (collected as
    /// patches; a subslot the local tree does not hold is ignored) and the launched vehicle's own vessel entry
    /// (its parent must match; only its weapon groups and selected group are kept, as a patch) and the on-foot commander's suit entry
    /// (at most one per upload). Keep the surface frames separately until the ship delta succeeds. Also remove the taxi or dropship member. Other launchbay
    /// members are rejected. The original bytes are returned unchanged when nothing applies, so every other upload
    /// rule (and an older save module) sees exactly what it saw before.
    /// </summary>
    /// <param name="shipFollows">B0 switch (EDO_TAXI_MOVES_SHIP): a stale upload of a ship the server moved after a ride is corrected
    /// (<see cref="NativeTaxiServices.FollowedShipUpload"/>); false (the default): uploads are passed on unchanged.</param>
    internal static (byte[] Body,IReadOnlyList<Patch> Patches) Split(AccountState account,byte[] body,bool shipFollows=false)
    {
        if(account.NativeSave is not {} save||body.Length is 0 or >1024*1024)return(body,[]);
        JsonNode? parsed;
        try{using var check=NativeJson.Parse(body);parsed=JsonNode.Parse(body);}
        catch(Exception error)when(error is JsonException or InvalidDataException){return(body,[]);}
        if(parsed is not JsonObject root||root["vessels"] is not JsonArray vessels)return(body,[]);
        var patches=new List<Patch>();var changed=false;var onFoot=0;var vesselIds=save.Snapshot.Vessels.Select(value=>value.Id).ToHashSet();
        // The taxi the commander rides (top-level "taxi" {location, landed}) is not an owned vessel: checked and removed (TAXI.md).
        // A Frontline dropship ride uploads the same member named "dropship" (GROUND-CONFLICT-ZONES.md).
        foreach(var ride in new[]{"taxi","dropship"})
            if(root.ContainsKey(ride)){NativeTaxiServices.CheckUpload(root[ride],save.Profile.CurrentSystem);root.Remove(ride);changed=true;}
        foreach(var item in vessels.ToArray())
        {
            if(item is not JsonObject entry||entry["ownedshipid"] is not JsonValue idNode||!idNode.TryGetValue<uint>(out var id))continue;
            if(!vesselIds.Contains(id)&&save.LaunchBays.SelectMany(pair=>pair.Value.Select(value=>(Ship:pair.Key,Entry:value))).FirstOrDefault(pair=>pair.Entry.VehicleId==id) is {Entry:not null} owner)
            {
                // The deployed vehicle reported as its own vessel (prototype independent_fighter, parentshipid = the carrier).
                if(entry.Any(pair=>pair.Key is not("ownedshipid" or "parentshipid" or "prototype" or "location" or "state")))
                    throw new NativeDataException(400,"Unsupported native vehicle delta fields.");
                if(entry["parentshipid"] is not JsonValue parentNode||!parentNode.TryGetValue<uint>(out var parent)||parent!=owner.Ship)
                    throw new NativeDataException(409,"Native vehicle delta names another parent ship.");
                if(entry["prototype"] is not JsonValue prototype||!prototype.TryGetValue<string>(out var label)||label.Length>256)
                    throw new NativeDataException(400,"Invalid native vehicle prototype.");
                if(entry["state"] is not JsonObject vehicleState)throw new NativeDataException(400,"Expected native vehicle state.");
                // Rhino slice R3 probe (docs/srv/RHINO.md): the SRV hold is server-modelled; any cargo or refinery key the client reports
                // for the launched vehicle is named in the log (never applied), so one live test shows whether uploads carry SRV cargo.
                if(vehicleState.Select(pair=>pair.Key).Where(key=>key.Contains("cargo",StringComparison.OrdinalIgnoreCase)||key.Contains("refinery",StringComparison.OrdinalIgnoreCase))
                    .Take(16).Select(NativePlanetaryMining.Bounded).ToArray() is {Length:>0} cargoKeys)
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.mining","srv.cargo.upload",
                        "A launched vehicle's upload named cargo or refinery keys; they are not applied (the SRV hold is server-modelled).",
                        new Dictionary<string,string?>{["vehicleId"]=id.ToString(CultureInfo.InvariantCulture),["keys"]=string.Join(",",cargoKeys)});
                if(entry["location"] is JsonObject location&&location["ua"] is JsonValue ua)
                {
                    if(!ua.TryGetValue<string>(out var text)||!NativeLocationStringCodec.TryParse(text,out var frame))throw new NativeDataException(400,"Invalid native vehicle location.");
                    if((frame.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem)throw new NativeDataException(409,"A launched vehicle cannot report another system.");
                    if(owner.Ship==save.Snapshot.CurrentVesselId && owner.Entry.Deployed && owner.Entry.PlayerControlled && NativeSurfaceResume.Rover(owner.Entry))
                        patches.Add(new SurfacePatch(id,false,frame));
                }
                // Its weapon groups and selected group are kept (owner report 2026-12-19): stored on the subslot after an accepted upload.
                var groups=UploadedGroups(vehicleState,owner.Entry);var selected=SelectedGroup(vehicleState["firegroupSelected"],VehicleGroupCount);
                if(groups is not null||selected is not null)patches.Add(new VehicleGroupsPatch(owner.Ship,owner.Entry.Slot,owner.Entry.SubSlot,id,groups,selected));
                vessels.Remove(item);changed=true;continue;
            }
            if(!vesselIds.Contains(id)&&!entry.ContainsKey("parentshipid")&&entry["state"] is JsonObject humanoid
                &&(humanoid.ContainsKey("humanoid.pitch") || IsSelectedSuit(account,save,id,entry)))
            {
                // A partial upload can omit unchanged pitch (4.5, docked environment transition). Suit inventory
                // has its own authoritative routes. Never merge a suit's runtime delta into the ship or cargo.
                if(onFoot++>0)throw new NativeDataException(400,"Duplicate native on-foot delta.");
                if(entry.Any(pair=>pair.Key is not("ownedshipid" or "prototype" or "location" or "state")))
                    throw new NativeDataException(400,"Unsupported native on-foot delta fields.");
                if(entry["prototype"] is not JsonValue prototype||!prototype.TryGetValue<string>(out var label)||label.Length is 0 or >256)
                    throw new NativeDataException(400,"Invalid native on-foot prototype.");
                // Captured docked form (official upload while on foot aboard a visited fleet carrier): location {market, departing}.
                if(entry["location"] is not JsonObject location||location.Any(pair=>pair.Key is not("ua" or "landed" or "market" or "departing"))
                    ||location["landed"] is {} landed&&landed.GetValueKind() is not(JsonValueKind.True or JsonValueKind.False)
                    ||location["departing"] is {} departing&&departing.GetValueKind() is not(JsonValueKind.True or JsonValueKind.False)
                    ||location["market"] is {} market&&(market is not JsonValue marketValue||!marketValue.TryGetValue<ulong>(out _)))
                    throw new NativeDataException(400,"Invalid native on-foot location.");
                if(location["ua"] is {} ua)
                {
                    if(ua is not JsonValue uaValue||!uaValue.TryGetValue<string>(out var text)||!NativeLocationStringCodec.TryParse(text,out var frame))
                        throw new NativeDataException(400,"Invalid native on-foot location.");
                    if(save.OnFoot is {MarketId:null} wornSuit && wornSuit.LoadoutId==id && location["market"] is null &&
                       (frame.Address&0x007F_FFFF_FFFF_FFFFUL)==save.Profile.CurrentSystem)
                    {
                        patches.Add(new SurfacePatch(id,true,frame));
                        patches.Add(new SettlementPatch(id,null));
                    }
                }
                if(location["market"] is JsonValue inside&&inside.TryGetValue<ulong>(out var settlement)&&settlement is not(0 or ulong.MaxValue))
                    patches.Add(new SettlementPatch(id,settlement));
                // EVIDENCE (official uploads on foot at a station, carrier or settlement): {market, departing} with humanoid.environmentType
                // (1 hangar, 2 concourse) when it changes; the next official login served that environment (docs/v2/LOGIN-RESUME-1220.md).
                if(location["market"] is JsonValue standing&&standing.TryGetValue<ulong>(out var at)&&humanoid["humanoid.environmentType"] is JsonValue kind
                   &&kind.GetValueKind()==JsonValueKind.Number&&kind.TryGetValue<double>(out var raw)&&double.IsFinite(raw)&&raw>=0&&raw<=MaximumEnvironment&&raw==Math.Floor(raw))
                    patches.Add(new EnvironmentPatch(id,at,(uint)raw));
                vessels.Remove(item);changed=true;continue;
            }
            if (!vesselIds.Contains(id) && save.OnFoot is { } worn)
            {
                // Only structural hints. Never log the upload, inventory identifiers or player position.
                var stateFields = entry["state"] as JsonObject;
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning", "business.onfoot", "suit.upload.unmatched",
                    "Unmatched on-foot vessel. Fleet validation remains active.", new Dictionary<string,string?>
                    {
                        ["selected"] = worn.LoadoutId == id ? "1" : "0",
                        ["parent"] = entry.ContainsKey("parentshipid") ? "1" : "0",
                        ["slot"] = id >= NativeProfileImport.MinimumLoadoutId ? "1" : "0",
                        ["humanoid"] = stateFields?.Any(field => field.Key.StartsWith("humanoid.",StringComparison.Ordinal)) == true ? "1" : "0",
                        ["environment"] = stateFields?.ContainsKey("humanoid.environmentType") == true ? "1" : "0"
                    });
            }
            // Identify the unrecognised delta on the next ride without writing upload contents or relaxing ownership.
            if(!vesselIds.Contains(id)&&save.OnFoot is not null&&NativeCarrierManagement.Aboard(account) is {} carrier)
            {
                var fields=entry["state"] as JsonObject;
                var place=entry["location"] as JsonObject;
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.ride.unknown-vessel",
                    "A carrier passenger upload contains an unrecognised vessel. Normal validation still applies.",
                    new Dictionary<string,string?>{
                        ["support"]=carrier.Jump?.Support==true?"1":"0",
                        ["parent"]=entry.ContainsKey("parentshipid")?"1":"0",
                        ["carrierId"]=id==carrier.Id?"1":"0",
                        ["marketId"]=id==carrier.MarketId?"1":"0",
                        ["marketFrame"]=place?.ContainsKey("market")==true?"1":"0",
                        ["pitch"]=fields?.ContainsKey("humanoid.pitch")==true?"1":"0",
                        ["humanoid"]=fields?.Any(x=>x.Key.StartsWith("humanoid.",StringComparison.Ordinal))==true?"1":"0",
                        ["suit"]=entry["prototype"] is JsonValue proto&&proto.TryGetValue<string>(out var text)
                            &&text.Contains("suit",StringComparison.OrdinalIgnoreCase)?"1":"0"});
            }
            if(shipFollows&&NativeTaxiServices.FollowedShipUpload(save,id,entry))changed=true;
            if(entry["state"] is not JsonObject state)continue;
            foreach(var (key,value) in state.ToArray())
            {
                if(!key.StartsWith("launchbay.",StringComparison.Ordinal))continue;
                var path=key.Split('.');
                if(path.Length!=4||path[3]!="cooldown")throw new NativeDataException(501,"Native save contains an unsupported runtime branch: "+key);
                if(value is not JsonValue number||number.GetValueKind()!=JsonValueKind.Number||!number.TryGetValue<double>(out var cooldown)
                    ||!double.IsFinite(cooldown))
                    throw new NativeDataException(400,$"Invalid native launch-bay cooldown '{key}'.");
                if(Entries(save,id).Any(bay=>bay.Slot==path[1]&&bay.SubSlot==path[2]))
                    patches.Add(new CooldownPatch(id,path[1],path[2],Math.Clamp(cooldown,0,MaximumCooldown)));
                state.Remove(key);changed=true;
            }
        }
        return changed?(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(Wire.Json)),patches):(body,[]);
    }

    private static bool IsSelectedSuit(AccountState account, NativeCommanderSave save, uint id, JsonObject entry)
    {
        if (id < NativeProfileImport.MinimumLoadoutId || account.NativeProfile.OnFoot is not { } outfit
            || (save.OnFoot?.LoadoutId ?? outfit.CurrentLoadout) != id
            || entry["prototype"] is not JsonValue proto || !proto.TryGetValue<string>(out var name)) return false;
        return outfit.Loadouts.Any(item =>
            item.TryGetProperty("id", out var slot) && slot.TryGetUInt64(out var number) && number == id
            && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "humanoid"
            && item.TryGetProperty("name", out var model) && model.ValueKind == JsonValueKind.String
            && string.Equals(name, model.GetString(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Apply host-owned deltas only after the ship upload was accepted by the fixed or hot path.</summary>
    internal static void ApplyUpload(AccountState account,IReadOnlyList<Patch> patches)
    {
        if(account.NativeSave is not {} save)return;
        var candidate=Reconcile(save);
        // Only for the vehicle the groups were read for (a reconcile in between may have replaced it).
        foreach(var patch in patches.OfType<VehicleGroupsPatch>())
            if(Entries(candidate,patch.Ship).FirstOrDefault(value=>value.Slot==patch.Slot&&value.SubSlot==patch.SubSlot&&value.VehicleId==patch.VehicleId) is {} entry)
            {
                var next=entry with{Firegroups=patch.Firegroups??entry.Firegroups,FiregroupSelected=patch.Selected??entry.FiregroupSelected};
                if(next!=entry)candidate=With(candidate,patch.Ship,next);
            }
        foreach(var patch in patches.OfType<CooldownPatch>())
            if(Entries(candidate,patch.Ship).FirstOrDefault(value=>value.Slot==patch.Slot&&value.SubSlot==patch.SubSlot) is {} entry&&entry.Cooldown!=patch.Cooldown)
                candidate=With(candidate,patch.Ship,entry with{Cooldown=patch.Cooldown});
        foreach(var patch in patches.OfType<SurfacePatch>())
        {
            if(!NativeSurfaceResume.Matches(candidate,patch.Frame))continue;
            if(patch.Suit)
            {
                if(candidate.OnFoot is {MarketId:null} foot&&foot.LoadoutId==patch.Vessel&&foot.SurfaceFrame!=patch.Frame)
                    candidate=candidate with{OnFoot=foot with{SurfaceFrame=patch.Frame}};
            }
            else if(Entries(candidate,candidate.Snapshot.CurrentVesselId).FirstOrDefault(v=>v.VehicleId==patch.Vessel)
                is {Deployed:true,PlayerControlled:true} vehicle && vehicle.SurfaceFrame!=patch.Frame)
                candidate=With(candidate,candidate.Snapshot.CurrentVesselId,vehicle with{SurfaceFrame=patch.Frame});
        }
        // Only for the worn suit at the market it stands at (beside the docked ship, or at a taxi destination).
        foreach(var patch in patches.OfType<EnvironmentPatch>())
            if(candidate.OnFoot is {} foot&&foot.LoadoutId==patch.Suit&&(foot.DockedMarket==patch.Market||foot.MarketId==patch.Market)&&foot.Environment!=patch.Environment)
                candidate=candidate with{OnFoot=foot with{Environment=patch.Environment}};
        // Only for a walk from an undocked ship or its vehicle: a docked or taxi walk already names its market.
        foreach(var patch in patches.OfType<SettlementPatch>())
            if(candidate.OnFoot is {MarketId:null,DockedMarket:null} foot&&foot.LoadoutId==patch.Suit&&foot.SettlementMarket!=patch.Market)
                candidate=candidate with{OnFoot=foot with{SettlementMarket=patch.Market}};
        if(ReferenceEquals(candidate,save))return;
        if(JsonSerializer.Serialize(candidate,Wire.Json)==JsonSerializer.Serialize(save,Wire.Json))return;
        Validate(candidate);
        if(account.Commander.Revision==long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");
        account.NativeSave=candidate;account.Commander.Revision++;
    }
}
