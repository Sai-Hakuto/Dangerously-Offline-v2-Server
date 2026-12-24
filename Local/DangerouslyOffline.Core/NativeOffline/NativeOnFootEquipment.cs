using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// On-foot equipment (ONFOOT-VENDORS.md, "Equipment"): suit purchase, suit and weapon grade upgrades, on-foot engineer modifications, and the
/// vendorType=100 modification price list. Every change is applied to copies of the imported on-foot inventory, checked by the import validator
/// (<see cref="NativeProfileImport.ValidateOnFoot"/>) and the suit-entry check below, and assigned only after the save commit succeeded; any
/// refusal (4xx) changes nothing.
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    internal const string SuitUpgrade=Root+"suits/upgrade",FittableUpgrade=Root+"personafittables/upgrade",
        ApplyWeaponModification=Root+"engineers/applyweaponmodification",ApplySuitModification=Root+"engineers/applysuitmodification";
    internal const int MaximumGrade=5;
    /// <summary>Opt-in for operations that write an inferred catalogue id (<see cref="InferredIds"/>): "1" enables them; absent = refused (409).</summary>
    internal const string InferredVariable="EDO_ONFOOT_INFERRED";
    internal static bool InferredFromEnvironment()=>Environment.GetEnvironmentVariable(InferredVariable)=="1";
    /// <summary>
    /// INFERENCE: catalogue ids the equipment code would write that no official capture shows (interpolated from the captured +2 suit-id and +1
    /// shield-id steps). Writing any of them needs <see cref="InferredVariable"/>=1; without it the operation answers 409 and changes nothing.
    /// A capture that shows an id moves it to EVIDENCE: delete it here (the <see cref="SuitKinds"/> tables stay as they are).
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint,string> InferredIds=new Dictionary<uint,string>
    {
        [128962587]="Humanoid_ShieldGenerator_Tactical_Class1",[128962589]="Humanoid_ShieldGenerator_Tactical_Class3",[128962590]="Humanoid_ShieldGenerator_Tactical_Class4",
        [128962593]="Humanoid_ShieldGenerator_Utility_Class2",[128962578]="Humanoid_ShieldGenerator_Exploration_Class2",[128962580]="Humanoid_ShieldGenerator_Exploration_Class4",
        [128962581]="Humanoid_ShieldGenerator_Exploration_Class5",[128958386]="TacticalSuit_Class2",[128958388]="TacticalSuit_Class3",[128958390]="TacticalSuit_Class4",
        [128958396]="UtilitySuit_Class2",[128958665]="ExplorationSuit_Class4",[128958667]="ExplorationSuit_Class5",
    };
    /// <summary>Refuses (409, nothing changed) a suit of that type and class whose suit or shield id is in <see cref="InferredIds"/>, unless opted in.</summary>
    private static bool Verified(SuitKind kind,int grade)=>!InferredIds.ContainsKey(kind.Ids[grade-1])&&!InferredIds.ContainsKey(kind.Shields[grade-1]);
    private static void RequireVerified(SuitKind kind,int grade,bool inferred)
    {
        if(inferred)return;
        var ids=new[]{kind.Ids[grade-1],kind.Shields[grade-1]}.Where(InferredIds.ContainsKey).ToArray();
        if(ids.Length==0)return;
        OfflineDiagnostics.Current?.Write("warning","business.onfoot","vendor.inferred.refused","On-foot operation would write an inferred catalogue id; set "+InferredVariable+"=1 to allow it.",
            new Dictionary<string,string?>{["ids"]=string.Join(",",ids.Select(id=>Number(id)))});
        throw new NativeDataException(409,"This suit operation is not yet verified against an official capture.");
    }

    // ---------- suit templates ----------

    internal sealed record SuitKind(string Prefix,string Shield,string Manufacturer,int BodyBase,int Primaries,uint[] Ids,uint[] Shields,
        uint Backpack,int Items,int Components,int Datas,(uint Id,int Multiplier)[] Specific,uint Battery,uint LifeSupport,uint JumpBooster,
        (uint Id,string Name)? Utility3,(uint Id,string Name) Suit,(uint Id,string Name) Helmet);
    /// <summary>
    /// The three suit types (game catalogue; captured official suit entries of classes 1, 3, 4 and 5 and the suit purchase reply).
    /// EVIDENCE: the fixed modules, backpack capacities and stack multipliers per type; Body slots = class (tactical, exploration) or class + 1
    /// (utility); two primary weapon slots on the tactical suit only; suit ids Tactical C1 128957874 / C5 128958392, Utility C1 128958394 /
    /// C3-C5 128958398-128958402, Exploration C1-C3 128958659-128958663; shield ids Exploration C1/C3, Tactical C2/C5, Utility C1/C3-C5; the tactical
    /// default cosmetics (purchase reply); the utility (Sal01Day1C1 suit 128980729 / head 128980723) and exploration (Qst01Day1C1 suit 128980737 /
    /// head 128980734) class-1 default cosmetics (official purchases of all three class-1 suits, capture full-20261105-015004). INFERENCE: the ids
    /// between and after them follow the captured +2 (suits) and +1 (shields) steps (<see cref="InferredIds"/>); the suit manufacturers (grade
    /// upgrade material sets Manticore / Remlok / Supratech) are not in any captured document. NOTE: the savegame replies of the same capture show
    /// the class-1 tactical shield 128962587 "Humanoid_ShieldGenerator_Tactical_Class1" (EVIDENCE); it stays in <see cref="InferredIds"/> in this
    /// documentation-only pass (removing it would let a tactical class-1 purchase run without the opt-in, a behaviour change).
    /// </summary>
    internal static readonly SuitKind[] SuitKinds=
    [
        new("TacticalSuit","Tactical","Manticore",0,2,[128957874,128958386,128958388,128958390,128958392],[128962587,128962588,128962589,128962590,128962591],
            128962660,10,20,10,[(128932270,2),(128941245,2),(128951161,3),(128951162,3),(128951163,2)],128962663,128962667,128962671,null,
            (128980757,"Humanoid_EVASuit_Skr01Day1C1_Suit"),(128980751,"Humanoid_EVASuit_Skr01Day1C1_Head")),
        new("UtilitySuit","Utility","Remlok",1,1,[128958394,128958396,128958398,128958400,128958402],[128962592,128962593,128962594,128962595,128962596],
            128962658,40,60,20,[(128941245,2),(128951162,2),(128961251,2)],128962661,128962664,128962670,(128937320,"Humanoid_RepairTool"),
            (128980729,"Humanoid_EVASuit_Sal01Day1C1_Suit"),(128980723,"Humanoid_EVASuit_Sal01Day1C1_Head")),
        new("ExplorationSuit","Exploration","Supratech",0,1,[128958659,128958661,128958663,128958665,128958667],[128962577,128962578,128962579,128962580,128962581],
            128962659,20,40,10,[(128941245,3)],128962662,128962665,128962669,(128940980,"Humanoid_SampleTool"),
            (128980737,"Humanoid_EVASuit_Qst01Day1C1_Suit"),(128980734,"Humanoid_EVASuit_Qst01Day1C1_Head")),
    ];
    private static readonly string[] CosmeticSlotOrder=["EVA_Suit","EVA_Helmet","EVA_Torso","EVA_ShoulderLeft","EVA_ShoulderRight","EVA_ArmLeft","EVA_ArmRight",
        "EVA_Legs","EVA_KneeLeft","EVA_KneeRight","SuitDecal_Left","SuitDecal_Right"];
    internal static (SuitKind Kind,int Class)? SuitOf(string? name)
    {
        if(name is null)return null;
        foreach(var kind in SuitKinds)
            if(name.StartsWith(kind.Prefix+"_Class",StringComparison.Ordinal)&&int.TryParse(name.AsSpan(kind.Prefix.Length+6),NumberStyles.None,CultureInfo.InvariantCulture,out var grade)
                &&grade is >=1 and <=MaximumGrade)return (kind,grade);
        return null;
    }
    /// <summary>EVIDENCE: the canonical slot order of a suit's modules/slotsConfig (captured suits of every type and class).</summary>
    private static IEnumerable<string> SuitSlots(SuitKind kind,int grade)
    {
        yield return "PrimaryWeapon1";
        if(kind.Primaries==2)yield return "PrimaryWeapon2";
        yield return "SecondaryWeapon";yield return "NightVision";
        for(var body=1;body<=grade+kind.BodyBase;body++)yield return "Body"+body.ToString(CultureInfo.InvariantCulture);
        foreach(var slot in CosmeticSlotOrder)yield return slot;
    }
    /// <summary>EVIDENCE: class 1 carries modifications {slots:null}; class N carries Mod1..Mod(N-1) (classes 3, 4 and 5 captured).</summary>
    private static JsonObject Modifications(int grade,JsonObject? previous)
    {
        if(grade<=1)return new JsonObject{["slots"]=null};
        var slots=new JsonObject();var old=previous?["slots"] as JsonObject;
        for(var index=1;index<grade;index++){var key="Mod"+index.ToString(CultureInfo.InvariantCulture);slots[key]=old?[key]?.DeepClone();}
        return new JsonObject{["slots"]=slots};
    }
    private static JsonObject CosmeticModule(uint id,string name)=>new(){["module"]=new JsonObject{["id"]=id,["uid"]=0,["name"]=name,["value"]=0,["unloaded"]=0,["free"]=true,
        ["health"]=1_000_000,["on"]=true,["priority"]=1,["excess"]=0,["default"]=new JsonObject{["id"]=id,["name"]=name,["cost"]=0}}};
    private static JsonObject CosmeticConfig(uint id,string name)=>new(){["name"]=name,["id"]=Number(id),["uid"]=0,["cosmetics"]=true,["moduleConfig"]=true};
    /// <summary>A fixed suit module in the captured savegame form (each with its own uid; slots, slotsConfig and usedUniqueIds as captured).</summary>
    private static JsonObject FixedModule(uint id,string name,ulong uid,bool on=true,int grade=1,bool ammo=false)
    {
        var module=new JsonObject{["id"]=id,["name"]=name,["uid"]=uid,["value"]=1000,["free"]=false,["health"]=1_000_000,["on"]=on,["priority"]=1};
        if(ammo)module["ammo"]=new JsonObject();
        module["slots"]=new JsonObject();module["slotsConfig"]=new JsonObject();module["usedUniqueIds"]=new JsonArray(uid);module["class"]=grade;
        module["modifications"]=new JsonObject{["slots"]=null};
        return module;
    }
    private static string ShieldName(SuitKind kind,int grade)=>"Humanoid_ShieldGenerator_"+kind.Shield+"_Class"+grade.ToString(CultureInfo.InvariantCulture);
    private static string BackpackName(SuitKind kind)=>"Humanoid_Backpack_"+kind.Shield;
    /// <summary>A new suit entry in the captured savegame "suits" shape (key order of the captured class-1 entries).</summary>
    internal static JsonObject NewSuit(SuitKind kind,int grade,Func<ulong> uid)
    {
        var suitUid=uid();
        var config=new JsonObject();var modules=new JsonObject();
        foreach(var slot in SuitSlots(kind,grade))
        {
            if(slot=="EVA_Suit"){config[slot]=CosmeticConfig(kind.Suit.Id,kind.Suit.Name);modules[slot]=CosmeticModule(kind.Suit.Id,kind.Suit.Name);}
            else if(slot=="EVA_Helmet"){config[slot]=CosmeticConfig(kind.Helmet.Id,kind.Helmet.Name);modules[slot]=CosmeticModule(kind.Helmet.Id,kind.Helmet.Name);}
            else{config[slot]=new JsonObject();modules[slot]=new JsonObject();}
        }
        var backpack=FixedModule(kind.Backpack,BackpackName(kind),uid());
        backpack["itemCapacity"]=kind.Items;backpack["componentCapacity"]=kind.Components;backpack["dataCapacity"]=kind.Datas;
        backpack["consumableStackLimitMultiplier"]=1;backpack["ammoCapacityMultiplier"]=1;
        var specific=new JsonObject();foreach(var (id,multiplier) in kind.Specific)specific[Number(id)]=multiplier;backpack["specificMultipliers"]=specific;
        var fixedSlots=new JsonObject{["SuitUI"]=FixedModule(128938101,"SuitUI",uid()),["Backpack"]=backpack,
            ["UtilityWeapon1"]=FixedModule(128943315,"Humanoid_RechargeTool",uid()),["UtilityWeapon2"]=FixedModule(128961246,"Humanoid_CompAnalyser",uid())};
        if(kind.Utility3 is {} tool)fixedSlots["UtilityWeapon3"]=FixedModule(tool.Id,tool.Name,uid());
        fixedSlots["JumpBooster"]=FixedModule(kind.JumpBooster,"Humanoid_JumpBooster_"+kind.Shield,uid());
        fixedSlots["Flashlight"]=FixedModule(128937297,"Humanoid_VisionMode_Flashlight",uid(),on:false);
        fixedSlots["LifeSupport"]=FixedModule(kind.LifeSupport,"Humanoid_LifeSupport_"+kind.Shield,uid());
        fixedSlots["Battery"]=FixedModule(kind.Battery,"Humanoid_Battery_"+kind.Shield,uid());
        fixedSlots["ShieldGenerator"]=FixedModule(kind.Shields[grade-1],ShieldName(kind,grade),uid(),on:false,grade:grade);
        fixedSlots["Grenade"]=FixedModule(128937314,"Humanoid_Grenade",uid(),ammo:true);
        fixedSlots["Sensors"]=FixedModule(128951168,"Humanoid_Sensors",uid());
        fixedSlots["Feet"]=FixedModule(128962744,"Humanoid_Feet",uid());
        return new JsonObject
        {
            ["id"]=kind.Ids[grade-1],["name"]=kind.Prefix+"_Class"+grade.ToString(CultureInfo.InvariantCulture),["uid"]=suitUid,["value"]=Suits[0].Base,["free"]=false,
            ["health"]=new JsonObject{["hull"]=1_000_000,["shield"]=0,["shieldup"]=false,["paintwork"]=0,["integrity"]=0,["caustic"]=0,["scorch"]=0,["shielddamagetimer"]=0},
            ["on"]=true,["priority"]=1,["slotsConfig"]=config,["usedUniqueIds"]=new JsonArray(suitUid),["class"]=grade,["modifications"]=Modifications(grade,null),
            ["fixedSlots"]=fixedSlots,["alive"]=null,["avatarXML"]=new JsonObject{["male"]="",["female"]=""},["modules"]=modules
        };
    }
    /// <summary>
    /// The structural contract a served suit entry keeps (the savegame reader walks these members): numeric id, uid and class 1-5, a name, the
    /// slotsConfig and modules maps with the same keys in the same order, a fixedSlots map of modules with id, name and uid, usedUniqueIds holding uid.
    /// </summary>
    internal static void RequireSuitEntry(JsonObject entry)
    {
        // Checked on the serialized form (in-memory nodes keep their CLR number types).
        var suit=JsonNode.Parse(entry.ToJsonString())!.AsObject();
        bool Number(string key,out ulong value){value=0;return suit[key] is JsonValue node&&node.TryGetValue(out value);}
        if(!Number("id",out _)||!Number("uid",out var uid)||!Number("class",out var grade)||grade is <1 or >MaximumGrade
            ||suit["name"]?.GetValueKind()!=JsonValueKind.String||suit["slotsConfig"] is not JsonObject config||suit["modules"] is not JsonObject modules
            ||!config.Select(pair=>pair.Key).SequenceEqual(modules.Select(pair=>pair.Key))||suit["fixedSlots"] is not JsonObject fixedSlots
            ||fixedSlots.Any(pair=>pair.Value is not JsonObject module||module["id"] is not JsonValue||module["name"] is not JsonValue||module["uid"] is not JsonValue)
            ||suit["usedUniqueIds"] is not JsonArray used||!used.Any(value=>value is JsonValue id&&id.TryGetValue<ulong>(out var entry)&&entry==uid))
            throw Refuse(409,"The suit entry would not be a valid savegame suit.","suit-entry");
    }

    // ---------- purchase ----------

    /// <summary>
    /// PUT vendors/suits/buy?suitName&amp;suitPrice&amp;marketId&amp;vendorType=1 (empty body). EVIDENCE (1 sample): suitName is the catalogue name in lower
    /// case, suitPrice the served credits_basevalue; reply {uid, suitName (catalogue case), suitModifications: null, modules (the new suit's slots:
    /// weapon and Body slots empty, the default EVA_Suit and EVA_Helmet cosmetics), credits, debt: "0" (a string), first_purchase}. The new entry is
    /// appended to the savegame suits (<see cref="NewSuit"/>). POLICY: first_purchase = no suit of that name was owned (the captured purchase of a
    /// type the commander did not own answered true).
    /// <para>A premium row (<see cref="RequestedPremium"/>) sells an upgraded suit. RE (reply reader 261FCA0): suitModifications is the flat slot map,
    /// each value taken as a modification name; only filled slots are sent.</para>
    /// </summary>
    private static JsonObject BuySuit(AccountState account,IReadOnlyDictionary<string,string> query,long now,bool inferred)
    {
        RequireVendor(query,PioneerSupplies);
        var name=NativeProfileData.Field(query,"suitName");var price=Price(query,"suitPrice");
        var premium=RequestedPremium(account,query,suit:true,name,price,now,inferred);
        var item=premium is not null?new Fittable(premium.Id,premium.Name,premium.Class,premium.Base)
            :Suits.FirstOrDefault(suit=>string.Equals(suit.Name,name,StringComparison.OrdinalIgnoreCase))??throw Refuse(404,"That suit is not sold here.","item");
        var (kind,grade)=SuitOf(item.Name)??throw Refuse(409,"Unknown suit type.","suit-kind");
        RequireVerified(kind,grade,inferred);
        var rate=TaxRate(account,Market(query));
        var total=premium?.Price??checked(item.Base+(rate is {} taxed?Tax(item.Base,taxed):0));
        if(price!=total)throw Refuse(409,"The suit price differs from the vendor's.","price");
        var onFoot=Inventory(account);
        var save=NativeStationModel.Current(account);
        if(total>save.Snapshot.Credits)throw Refuse(409,"Insufficient credits for this native operation.","credits");
        var suits=Array(onFoot.Suits);
        var first=!suits.OfType<JsonObject>().Any(suit=>suit["name"]?.GetValueKind()==JsonValueKind.String&&suit["name"]!.GetValue<string>()==item.Name);
        var next=checked(HighestUid(onFoot)+1);
        var suit=NewSuit(kind,grade,()=>next++);
        if(premium is not null)suit["modifications"]=new JsonObject{["slots"]=premium.Slots()};
        RequireSuitEntry(suit);
        suits.Add(suit.DeepClone());
        var validated=Validate(onFoot,suits:suits);
        var credits=save.Snapshot.Credits-total;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        onFoot.Suits=validated.Suits;
        JsonObject? filled=null;
        if(premium is not null)
        {
            PremiumCommitted(account,onFoot,Market(query)!.Value,premium,now);
            foreach(var (slot,modification) in premium.Slots())if(modification is not null)(filled??=new())[slot]=modification.DeepClone();
        }
        Trade(premium is null?"vendor.buy.suit":"vendor.buy.suit.premium",("id",Number(item.Id)),("price",Long(total)));
        return new JsonObject{["uid"]=suit["uid"]!.DeepClone(),["suitName"]=item.Name,["suitModifications"]=filled,["modules"]=suit["modules"]!.DeepClone(),["credits"]=credits,
            ["debt"]=save.Profile.Debt.ToString(CultureInfo.InvariantCulture),["first_purchase"]=first};
    }

    // ---------- grade upgrades ----------

    /// <summary>
    /// EVIDENCE (vendors/items, both captured documents): priceModifiersUpgrade {Class1 0, Class2 4, Class3 15, Class4 30, Class5 50}.
    /// <para>RE (client 334925; the suit and weapon request builders 24FC470 / 24FC710 and the vendor screen's upgradeCost 24D4720 share the code;
    /// parser 1E359D0 stores the modifiers as floats, 1E3E2E0 reads outfitting.tax_rate, default 0): for an owned item of class c &lt; 5 the client
    /// sends x + ceil(tax_rate × x × 0.01) where x = trunc(value × priceModifiersUpgrade[c]) (index c from 0 = Class(c+1), the target class), all in
    /// single precision. value is the owned item's vendor value: its savegame value (owned items carry no credits_tax; INFERENCE from the
    /// owned-item builder 24EAB10, consistent with every captured sale = value × 60%). tax_rate is the served outfitting.tax_rate: absent at a
    /// station (0), the owner's pioneersupplies rate at his own carrier.</para>
    /// <para>LIVE (TEST 2026-11-13): both upgrades were refused 409 reason=price; the server computed base × modifier and left out the carrier
    /// tax the client adds. No capture of an upgrade exists.</para>
    /// </summary>
    internal static readonly int[] UpgradeModifiers=[0,4,15,30,50];
    /// <summary>The client's upgrade price (see <see cref="UpgradeModifiers"/>), emulated in single precision like the client.</summary>
    internal static long UpgradePrice(long value,int target,int? taxRate)
    {
        var credits=(long)((float)value*UpgradeModifiers[target-1]);
        var tax=(long)MathF.Ceiling((float)checked((taxRate??0)*credits)*0.01f);
        return checked(credits+tax);
    }
    /// <summary>The material set of an upgrade (upgradePriceResources), or null for an unknown type/manufacturer/grade.</summary>
    internal static IReadOnlyDictionary<uint,int>? UpgradeMaterials(string type,string manufacturer,int target)
    {
        if(target is <2 or >MaximumGrade)return null;
        foreach(var (setType,setManufacturer,materials) in UpgradeSets)
            if(setType==type&&setManufacturer==manufacturer)
            {
                var needs=new Dictionary<uint,int>();
                for(var i=0;i<materials.Length;i++)needs[materials[i]]=UpgradeQuantities[target-2][i];
                return needs;
            }
        return null;
    }
    /// <summary>EVIDENCE (engineer/list modification costs keyed by manufacturer; weapon names): kinetic = KinematicArmaments, laser = Takada, plasma = Manticore.</summary>
    internal static string? WeaponManufacturer(string name)=>name.Contains("_Kinetic_",StringComparison.Ordinal)||name.Contains("_Launcher_",StringComparison.Ordinal)?"KinematicArmaments"
        :name.Contains("_Laser_",StringComparison.Ordinal)?"Takada":name.Contains("_Plasma_",StringComparison.Ordinal)?"Manticore":null;

    /// <summary>
    /// PUT vendors/suits/upgrade?suitUid&amp;suitUpgradePrice&amp;marketId&amp;vendorType=1 and PUT vendors/personafittables/upgrade?fittableUid&amp;
    /// fittableUpgradePrice&amp;marketId&amp;vendorType=1, JSON body of microresources {id: quantity}. EVIDENCE (RE, serializers 3461EF0 / 34623C0 and
    /// 3430B40's body writer): the query fields and vendorType=1; RE: the price rule (<see cref="UpgradePrice"/>). INFERENCE (no capture): the body =
    /// the material set, and the replies read by the consumers: suit 19F4700 {upgradeSuitUniqueId, upgradeSuitItemName, upgradeSuitClass,
    /// currentLoadout when the upgraded suit is worn}, weapon 19F3770 {personafittable: {module}}; credits and debt are added as in every vendor reply.
    /// POLICY: the body must equal the computed set for the item's manufacturer (a suit body may name another suit manufacturer's set of the same
    /// grade: the suit manufacturers are inferred; the quantities are identical); a class-5 item, a price or material mismatch, or missing materials are refused.
    /// </summary>
    private static JsonObject Upgrade(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,bool suit,bool inferred)
    {
        RequireVendor(query,PioneerSupplies);
        var uid=ULong(query,suit?"suitUid":"fittableUid");var price=Price(query,suit?"suitUpgradePrice":"fittableUpgradePrice");
        var materials=MaterialBody(body);
        var onFoot=Inventory(account);
        var suits=Array(onFoot.Suits);var rack=Array(onFoot.WeaponRack);var loadouts=onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList();
        JsonObject item;string type,manufacturer,name;int grade;SuitKind? kind=null;
        if(suit)
        {
            item=suits.OfType<JsonObject>().FirstOrDefault(entry=>Uid(entry)==uid)??throw Refuse(404,"Suit not found.","suit");
            name=item["name"]?.GetValueKind()==JsonValueKind.String?item["name"]!.GetValue<string>():"";
            (kind,grade)=SuitOf(name)??throw Refuse(409,"This suit cannot be upgraded locally.","suit-kind");
            type="Suit";manufacturer=kind.Manufacturer;
        }
        else
        {
            item=Weapon(rack,uid)??throw Refuse(404,"Weapon not found.","weapon");
            name=item["name"]!.GetValue<string>();
            var catalogue=Weapons.FirstOrDefault(weapon=>weapon.Name==name)??throw Refuse(409,"This weapon cannot be upgraded locally.","weapon-kind");
            grade=item["class"] is JsonValue value&&value.TryGetValue<int>(out var held)?held:1;
            type="Weapon";manufacturer=WeaponManufacturer(name)??throw Refuse(409,"This weapon cannot be upgraded locally.","weapon-kind");
        }
        if(grade is <1 or >=MaximumGrade)throw Refuse(409,"This item is already at the highest grade.","grade");
        var target=grade+1;
        if(suit)RequireVerified(kind!,target,inferred);
        // The client prices the owned item's own value (RE, UpgradeModifiers); an item without a usable value is refused rather than guessed.
        if(item["value"] is not JsonValue valueNode||!valueNode.TryGetValue<long>(out var owned)||owned<=0)throw Refuse(409,"The item has no value.","value");
        var rate=TaxRate(account,Market(query));
        var credits=UpgradePrice(owned,target,rate);
        // The two numbers go to the log: without them a price refusal cannot be explained (TEST 2026-11-13).
        if(price!=credits)throw Refuse(409,"The upgrade price differs from the vendor's.","price",
            ("clientPrice",Long(price)),("expectedPrice",Long(credits)),("taxRate",Long(rate??0)),("targetClass",Long(target)));
        var needs=UpgradeMaterials(type,manufacturer,target)!;
        // POLICY: only the suit manufacturers are inferred, so only a suit body may name another manufacturer's set of the same grade.
        if(materials.Count>0&&!SameMaterials(materials,needs))
            needs=(suit?UpgradeSets.Where(set=>set.Type==type).Select(set=>UpgradeMaterials(type,set.Manufacturer,target)!).FirstOrDefault(set=>SameMaterials(materials,set)):null)
                ??throw Refuse(409,"The upgrade materials differ from the vendor's.","materials");
        var save=NativeStationModel.Current(account);
        if(credits>save.Snapshot.Credits)throw Refuse(409,"Insufficient credits for this native operation.","credits");
        var locker=Locker(onFoot);Deduct(locker,needs);
        JsonObject reply;
        if(suit)
        {
            UpgradeSuit(item,kind!,target);RequireSuitEntry(item);
            foreach(var loadout in loadouts.Where(loadout=>Uid(loadout)==uid))UpgradeSuitLoadout(loadout,item,kind!,target);
            reply=new JsonObject{["upgradeSuitUniqueId"]=uid,["upgradeSuitItemName"]=item["name"]!.DeepClone(),["upgradeSuitClass"]=target};
        }
        else
        {
            item["class"]=target;item["modifications"]=Modifications(target,item["modifications"] as JsonObject);
            ReplaceWeaponInLoadouts(loadouts,item);
            reply=new JsonObject{["personafittable"]=new JsonObject{["module"]=item.DeepClone()}};
        }
        var validated=Validate(onFoot,suits:suits,rack:rack,locker:locker,loadouts:loadouts);
        var balance=save.Snapshot.Credits-credits;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=balance}});
        Assign(onFoot,validated);
        // The worn loadout as the savegame serves it (owner and current place), the form every captured currentLoadout has.
        if(suit&&onFoot.CurrentLoadout is {} worn&&loadouts.FirstOrDefault(loadout=>Id(loadout)==worn) is {} current&&Uid(current)==uid)
            reply["currentLoadout"]=NativeOnFootLoadoutServices.Served(account,worn);
        reply["credits"]=balance;reply["debt"]=save.Profile.Debt;
        NativeCommanderStatistics.OnFootUpgraded(account,suit,target==MaximumGrade);
        Trade(suit?"vendor.upgrade.suit":"vendor.upgrade.weapon",("grade",Number((ulong)target)),("price",Long(credits)));
        return reply;
    }
    /// <summary>The upgraded suit entry: id, name, class, Body slots, modification slots and the class shield (the rest is kept, cosmetics included).</summary>
    private static void UpgradeSuit(JsonObject suit,SuitKind kind,int target)
    {
        suit["id"]=kind.Ids[target-1];suit["name"]=kind.Prefix+"_Class"+target.ToString(CultureInfo.InvariantCulture);suit["class"]=target;
        suit["modifications"]=Modifications(target,suit["modifications"] as JsonObject);
        var config=suit["slotsConfig"]!.AsObject();var modules=suit["modules"]!.AsObject();
        var newConfig=new JsonObject();var newModules=new JsonObject();
        foreach(var slot in SuitSlots(kind,target))
        {
            newConfig[slot]=config[slot]?.DeepClone()??new JsonObject();newModules[slot]=modules[slot]?.DeepClone()??new JsonObject();
        }
        suit["slotsConfig"]=newConfig;suit["modules"]=newModules;
        if(suit["fixedSlots"]?["ShieldGenerator"] is JsonObject shield){shield["id"]=kind.Shields[target-1];shield["name"]=ShieldName(kind,target);shield["class"]=target;}
    }
    /// <summary>A loadout vessel of an upgraded suit: name, class, the Body slots and the shield module follow the suit (captured loadout shape).</summary>
    private static void UpgradeSuitLoadout(JsonObject loadout,JsonObject suit,SuitKind kind,int target)
    {
        loadout["name"]=suit["name"]!.DeepClone();loadout["class"]=target;
        if(loadout["modules"] is JsonObject modules)
        {
            var rebuilt=new JsonObject();
            foreach(var slot in SuitSlots(kind,target))rebuilt[slot]=modules[slot]?.DeepClone()??new JsonObject();
            loadout["modules"]=rebuilt;
        }
        if(loadout["fixedModules"]?["ShieldGenerator"]?["module"] is JsonObject shield){shield["id"]=kind.Shields[target-1];shield["name"]=ShieldName(kind,target);shield["class"]=target;}
        if(loadout["modifications"] is JsonObject)loadout["modifications"]=new JsonObject();
    }

    // ---------- engineer modifications ----------

    internal sealed record ModificationCost(string Type,string Name,string Manufacturer,long Credits,long MercCoins,IReadOnlyDictionary<uint,int> Materials);
    /// <summary>
    /// EVIDENCE: the on-foot modification prices of the captured engineer/list (onfootengineer.modifications.personasuit|personaweapon, 25
    /// modifications, identical at every engineer that offers one): cost {credits, mercCoins, micro_resources} or cost.byManufacturer.&lt;weapon
    /// manufacturer&gt; for three weapon modifications. Rows: type|name|manufacturer|credits|mercCoins|id:qty,...
    /// </summary>
    private const string ModificationTable=
        "suit|suit_adsmovementspeed||750000|0|128962575:5,128962576:8,128972313:5,128972321:3;suit|suit_backpackcapacity||750000|0|128961534:5,128961537:3,128972295:5,128972305:5,128972383:5;"
        +"suit|suit_improvedarmourrating||750000|0|128961526:3,128961534:8,128961549:3,128972286:5,128972383:5;suit|suit_improvedjumpassist||750000|0|128961541:3,128961543:5,128961565:5,128972373:5;"
        +"suit|suit_improvedradar||750000|0|128961529:3,128961550:3,128972368:5,128972369:5,128972373:5;suit|suit_increasedammoreserves||750000|0|128965845:3,128972350:5,128972357:8,128972384:5;"
        +"suit|suit_increasedbatterycapacity||750000|0|128961532:5,128961540:5,128965844:3,128972330:8,128972356:5;suit|suit_increasedmeleedamage||500000|0|128961541:8,128962575:5,128972300:5,128972301:5;"
        +"suit|suit_increasedo2capacity||750000|0|128962574:5,128962576:8,128972283:8,128972390:3;suit|suit_increasedshieldregen||750000|0|128961532:8,128961542:8,128965844:3,128972356:5;"
        +"suit|suit_increasedsprintduration||750000|0|128961527:8,128962574:5,128972320:3,128972333:3,128972375:3;suit|suit_nightvision||1000000|0|128961530:5,128962610:5,128972280:3,128972355:3,128972370:3;"
        +"suit|suit_quieterfootsteps||1000000|0|128961539:3,128961552:8,128972344:5,128972363:3,128972371:5;suit|suit_reducedtoolbatteryconsumption||500000|0|128961531:3,128961532:8,128961542:5,128972356:5;"
        +"weapon|weapon_accuracy|KinematicArmaments|500000|0|128961552:5,128962572:5,128964034:3,128972301:5,128972315:5;weapon|weapon_accuracy|Manticore|500000|0|128961527:5,128961538:5,128962573:5,128972296:3,128972301:5;"
        +"weapon|weapon_accuracy|Takada|500000|0|128961532:8,128961538:5,128961545:3,128972301:5,128972355:3;weapon|weapon_backpackreloading||1000000|0|128961529:3,128961533:8,128972305:5,128972341:5,128972351:5;"
        +"weapon|weapon_clipsize||750000|0|128961538:5,128961551:3,128965845:3,128972361:3,128972384:5;weapon|weapon_handling||500000|0|128961552:3,128972300:5,128972301:5,128972341:5;"
        +"weapon|weapon_headshotdamage|KinematicArmaments|500000|0|128961527:5,128962572:8,128965845:3,128972332:3,128972384:5;weapon|weapon_headshotdamage|Manticore|500000|0|128961540:8,128962573:5,128965844:5,128972289:3,128972293:5;"
        +"weapon|weapon_headshotdamage|Takada|750000|0|128961545:3,128961547:5,128964034:3,128965844:5,128972368:5;weapon|weapon_range|KinematicArmaments|500000|0|128961538:5,128962572:5,128965845:3,128972286:5,128972373:5;"
        +"weapon|weapon_range|Manticore|500000|0|128961531:3,128961543:3,128962573:5,128972294:5,128972335:8;weapon|weapon_range|Takada|500000|0|128961529:3,128961542:8,128961545:3,128972359:8,128972369:5;"
        +"weapon|weapon_reloadspeed||500000|0|128961539:5,128962573:5,128972300:5,128972341:5,128972350:5;weapon|weapon_scope||500000|0|128961544:3,128961545:5,128964034:3,128972368:5;"
        +"weapon|weapon_stability||500000|0|128961539:5,128961552:5,128972336:5,128972359:8;weapon|weapon_suppression_pressurised||1000000|0|128961552:8,128965845:3,128972284:5,128972336:5;"
        +"weapon|weapon_suppression_unpressurised||1000000|0|128961529:3,128961547:5,128961550:8,128972285:3,128972344:5";
    internal static readonly IReadOnlyList<ModificationCost> ModificationCosts=ModificationTable.Split(';').Select(row=>
    {
        var fields=row.Split('|');
        return new ModificationCost(fields[0],fields[1],fields[2],long.Parse(fields[3],CultureInfo.InvariantCulture),long.Parse(fields[4],CultureInfo.InvariantCulture),
            fields[5].Split(',').Select(pair=>pair.Split(':')).ToDictionary(pair=>uint.Parse(pair[0],CultureInfo.InvariantCulture),pair=>int.Parse(pair[1],CultureInfo.InvariantCulture)));
    }).ToArray();
    internal static ModificationCost? ModificationOf(string type,string name,string? manufacturer)
        =>ModificationCosts.FirstOrDefault(cost=>cost.Type==type&&cost.Name==name&&cost.Manufacturer=="")
            ??ModificationCosts.FirstOrDefault(cost=>cost.Type==type&&cost.Name==name&&cost.Manufacturer==manufacturer);

    /// <summary>
    /// GET vendors/items?vendorType=100 (the on-foot engineer). EVIDENCE (RE, parser 1E35030 + cost reader 1E35CA0): onfootmodifications.personasuit|
    /// personaweapon entries {name, cost} with cost either {credits, merc coins, micro_resources} or cost.byManufacturer.&lt;manufacturer&gt; — the
    /// engineer/list cost shape. INFERENCE: the entries are the engineer/list rows (same table, so both documents agree).
    /// <paramref name="offered"/>: the modifications of the engineer at this market (the workshop gate refuses the others); null = every row.
    /// </summary>
    internal static JsonObject ModificationCatalogue(IReadOnlySet<string>? offered=null)
    {
        JsonObject Cost(ModificationCost cost)
        {
            var materials=new JsonObject();foreach(var (id,quantity) in cost.Materials)materials[Number(id)]=quantity;
            return new JsonObject{["credits"]=cost.Credits,["mercCoins"]=cost.MercCoins,["micro_resources"]=materials};
        }
        var root=new JsonObject();
        foreach(var type in new[]{"suit","weapon"})
        {
            var entries=new JsonObject();
            foreach(var group in ModificationCosts.Where(cost=>cost.Type==type&&offered?.Contains(cost.Name)!=false).GroupBy(cost=>cost.Name))
            {
                JsonObject cost;
                if(group.All(row=>row.Manufacturer!=""))
                {
                    var byManufacturer=new JsonObject();foreach(var row in group)byManufacturer[row.Manufacturer]=Cost(row);
                    cost=new JsonObject{["byManufacturer"]=byManufacturer};
                }
                else cost=Cost(group.First());
                entries[group.Key]=new JsonObject{["name"]=group.Key,["cost"]=cost};
            }
            root["persona"+type]=entries;
        }
        return new JsonObject{["onfootmodifications"]=new JsonObject{["personasuit"]=root["personasuit"]!.DeepClone(),["personaweapon"]=root["personaweapon"]!.DeepClone()}};
    }

    /// <summary>
    /// PUT vendors/engineers/applyweaponmodification?fittableUid&amp;fittableModification&amp;fittableModificationPrice[&amp;fittableModification…Price
    /// (merc coins, only when non-zero)]&amp;vendorId and PUT …/applysuitmodification?suitUid&amp;suitModification&amp;suitModificationPrice[&amp;…]&amp;
    /// vendorId, JSON body of microresources {id: quantity}. EVIDENCE (RE, serializers 3430B40 / 342FED0): the fields; the client sends the price it
    /// saw, so the server recomputes it from <see cref="ModificationCosts"/> and refuses a mismatch (it never debits the echoed value). INFERENCE (no
    /// capture): the modification lands in the first free modifications.slots.ModN of the item (class N has N-1 slots); replies read by the
    /// consumers: weapon 19F2BC0 {personafittable: {module (with modifications.slots)}}, suit 19F11A0 {suitModifications = the slot map itself, suitUid}: its
    /// scan 19F0D80 takes the first string child the suit lacks and, finding none, fails the reply and the panel waits forever (live, 2026-12-23). credits,
    /// debt and mercCoins are added. Refused: unknown modification, no free slot, a modification the item already carries, a mismatching price or materials,
    /// missing credits, merc coins or materials.
    /// </summary>
    private static JsonObject ApplyModification(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,bool suit)
    {
        var uid=ULong(query,suit?"suitUid":"fittableUid");
        var name=NativeProfileData.Field(query,suit?"suitModification":"fittableModification");
        var price=Price(query,suit?"suitModificationPrice":"fittableModificationPrice");
        var coinField=query.Keys.FirstOrDefault(key=>key.StartsWith("fittableModification",StringComparison.Ordinal)&&key.EndsWith("Price",StringComparison.Ordinal)&&key!="fittableModificationPrice");
        var coins=coinField is null?0:Price(query,coinField);
        var materials=MaterialBody(body);
        var onFoot=Inventory(account);
        var suits=Array(onFoot.Suits);var rack=Array(onFoot.WeaponRack);var loadouts=onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList();
        var item=suit?suits.OfType<JsonObject>().FirstOrDefault(entry=>Uid(entry)==uid)??throw Refuse(404,"Suit not found.","suit")
            :Weapon(rack,uid)??throw Refuse(404,"Weapon not found.","weapon");
        var itemName=item["name"]?.GetValueKind()==JsonValueKind.String?item["name"]!.GetValue<string>():"";
        var cost=ModificationOf(suit?"suit":"weapon",name,suit?null:WeaponManufacturer(itemName))??throw Refuse(404,"Unknown on-foot modification.","modification");
        if(price!=cost.Credits||coins!=cost.MercCoins)throw Refuse(409,"The modification price differs from the engineer's.","price");
        if(materials.Count>0&&!SameMaterials(materials,cost.Materials))throw Refuse(409,"The modification materials differ from the engineer's.","materials");
        if(item["modifications"]?["slots"] is not JsonObject slots||slots.Count==0)throw Refuse(409,"This item has no modification slot.","slots");
        if(slots.Any(slot=>slot.Value?.GetValueKind()==JsonValueKind.String&&slot.Value.GetValue<string>()==name))throw Refuse(409,"The item already carries that modification.","duplicate");
        var free=slots.FirstOrDefault(slot=>slot.Value is null).Key??throw Refuse(409,"Every modification slot is in use.","full");
        var save=NativeStationModel.Current(account);
        if(cost.Credits>save.Snapshot.Credits||cost.MercCoins>save.MercCoins)throw Refuse(409,"Insufficient credits or merc coins for this native operation.","credits");
        var locker=Locker(onFoot);Deduct(locker,cost.Materials);
        slots[free]=name;
        JsonObject reply;
        if(suit)
        {
            RequireSuitEntry(item);
            // The flat slot map, not {slots}: see the summary (live hang 2026-12-23).
            reply=new JsonObject{["suitModifications"]=slots.DeepClone(),["suitUid"]=uid};
        }
        else
        {
            ReplaceWeaponInLoadouts(loadouts,item);
            reply=new JsonObject{["personafittable"]=new JsonObject{["module"]=item.DeepClone()}};
        }
        var validated=Validate(onFoot,suits:suits,rack:rack,locker:locker,loadouts:loadouts);
        var balance=save.Snapshot.Credits-cost.Credits;var coinBalance=save.MercCoins-cost.MercCoins;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=balance},MercCoins=coinBalance});
        NativeCommanderStatistics.MercCoinsSpent(account,cost.MercCoins,NativeCommanderStatistics.EngineeringSpend);   // 337337 commander/stats
        Assign(onFoot,validated);
        reply["credits"]=balance;reply["debt"]=save.Profile.Debt;reply["mercCoins"]=coinBalance;
        NativeCommanderStatistics.OnFootModified(account,suit,slots.All(slot=>slot.Value is not null));
        Trade(suit?"vendor.modification.suit":"vendor.modification.weapon",("modification",name),("price",Long(cost.Credits)));
        return reply;
    }

    // ---------- shared ----------

    private static JsonArray Array(JsonElement element)=>element.ValueKind==JsonValueKind.Array?JsonNode.Parse(element.GetRawText())!.AsArray():new JsonArray();
    /// <summary>A weapon (not a part) of the flattened rack by uid, as a mutable module object of the given rack copy.</summary>
    private static JsonObject? Weapon(JsonArray rack,ulong uid)=>rack.OfType<JsonObject>().Select(entry=>entry["module"] as JsonObject)
        .FirstOrDefault(module=>module is not null&&Uid(module)==uid&&module["ammo"] is not null&&module["name"]?.GetValueKind()==JsonValueKind.String
            &&module["name"]!.GetValue<string>().StartsWith("Wpn_",StringComparison.Ordinal));
    /// <summary>Loadout copies of a weapon (modules.&lt;slot&gt;.module with the same uid) follow the rack entry.</summary>
    private static void ReplaceWeaponInLoadouts(List<JsonObject> loadouts,JsonObject weapon)
    {
        var uid=Uid(weapon);
        foreach(var loadout in loadouts)
            if(loadout["modules"] is JsonObject modules)
                foreach(var slot in modules.Select(pair=>pair.Key).ToArray())
                    if(modules[slot]?["module"] is JsonObject fitted&&Uid(fitted)==uid)modules[slot]=new JsonObject{["module"]=weapon.DeepClone()};
    }
    /// <summary>The JSON microresource body {id: quantity} (empty body = none). Bounded; ids and quantities must be positive integers.</summary>
    private static Dictionary<uint,int> MaterialBody(byte[] body)
    {
        var materials=new Dictionary<uint,int>();
        if(body.Length==0)return materials;
        if(body.Length>MaximumSellBody)throw new NativeDataException(400,"Invalid native microresource body.");
        JsonObject root;
        try{root=JsonNode.Parse(body)?.AsObject()??throw new NativeDataException(400,"Invalid native microresource body.");}
        catch(Exception error)when(error is JsonException or InvalidOperationException){throw new NativeDataException(400,"Invalid native microresource body.");}
        foreach(var (key,value) in root)
        {
            if(!uint.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||value is not JsonValue count||!count.TryGetValue<int>(out var quantity)
                ||quantity is <1 or >MaximumStack||materials.Count>=MaximumSellRows)throw new NativeDataException(400,"Invalid native microresource body.");
            materials[id]=quantity;
        }
        return materials;
    }
    private static bool SameMaterials(IReadOnlyDictionary<uint,int> left,IReadOnlyDictionary<uint,int> right)
        =>left.Count==right.Count&&left.All(pair=>right.TryGetValue(pair.Key,out var quantity)&&quantity==pair.Value);
    /// <summary>Takes materials from the ship locker (the list of the bartender category, else any list holding the id); refuses when short.</summary>
    private static void Deduct(JsonObject locker,IReadOnlyDictionary<uint,int> needs)
    {
        foreach(var (id,quantity) in needs)
        {
            var lists=BartenderById.TryGetValue(id,out var row)?new[]{row.Locker}:new[]{"items","components","datas","consumables"};
            var held=lists.Select(list=>locker[list]!.AsArray()).SelectMany(list=>list.OfType<JsonObject>().Select(entry=>(list,entry))).FirstOrDefault(pair=>Id(pair.entry)==id);
            if(held.entry is null||Count(held.entry)<quantity)throw Refuse(409,"The ship locker does not hold the required materials.","materials-missing");
            var left=Count(held.entry)-quantity;
            if(left==0)held.list.Remove(held.entry);else held.entry["quantity"]=left;
        }
    }
    /// <summary>The candidate inventory through the import validator (a refusal is a 409 that changes nothing).</summary>
    private static NativeOnFootInventory Validate(NativeOnFootInventory onFoot,JsonArray? suits=null,JsonArray? rack=null,JsonObject? locker=null,List<JsonObject>? loadouts=null)
    {
        try
        {
            return NativeProfileImport.ValidateOnFoot(suits??Array(onFoot.Suits),rack??Array(onFoot.WeaponRack),locker??Locker(onFoot),
                loadouts??onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList(),onFoot.CurrentLoadout);
        }
        catch(InvalidDataException){throw Refuse(409,"The on-foot inventory would not be valid.","inventory");}
    }
    private static void Assign(NativeOnFootInventory onFoot,NativeOnFootInventory validated)
    {
        onFoot.Suits=validated.Suits;onFoot.WeaponRack=validated.WeaponRack;onFoot.ShipLocker=validated.ShipLocker;onFoot.Loadouts=validated.Loadouts;
        onFoot.CurrentLoadout=validated.CurrentLoadout;
    }
}
