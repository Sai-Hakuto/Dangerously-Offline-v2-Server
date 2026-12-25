using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Optional private list of names the client carries as assets (format edo-engineering-client-names/1, built outside Git by
/// testing_tools/engineering-pack/build_client_names.py): <see cref="Modifiers"/> = ItemModifier asset names, <see cref="RecipeKeys"/> =
/// the client's recipe text keys, lowercase, without "recipe_" and "_name". A name absent from both this file and the loaded catalogue
/// is refused. Absent file: only names the catalogue already uses are accepted.
/// </summary>
internal sealed record EngineeringClientNames(IReadOnlySet<string> Modifiers,IReadOnlySet<string> RecipeKeys)
{
    internal const string Format="edo-engineering-client-names/1";
    internal static readonly EngineeringClientNames None=new(new HashSet<string>(),new HashSet<string>());
    internal static EngineeringClientNames Parse(ReadOnlySpan<byte> bytes)
    {
        using var document=JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.GetProperty("format").GetString()!=Format)throw new InvalidDataException($"Engineering client names file is not {Format}.");
        return new(Names(root,"modifiers"),Names(root,"recipeKeys"));
    }
    private static HashSet<string> Names(JsonElement root,string member)
    {
        var list=root.GetProperty(member);
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>4096)throw new InvalidDataException($"Engineering client names member {member} is not a bounded array.");
        return list.EnumerateArray().Select(item=>item.GetString() is {Length:>0 and <=160} text&&!text.Any(char.IsControl)
            ?text:throw new InvalidDataException($"Engineering client names member {member} has an invalid entry.")).ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// The custom engineering pack (docs/CUSTOM-ENGINEERING.md; POLICY, off unless EDO_ENGINEERING_PACK names a file or a ';'-separated list of files): new blueprint families on
/// existing engineers, format edo-engineering-pack/1. The pack adds recipes to the loaded catalogue, so every route (crafting/engineer, pins,
/// craft, the module) reads them through the one existing path. A pack is applied whole or not at all: anything invalid is logged
/// (engineering/pack.invalid) and the catalogue is served unchanged, so a bad pack can never remove or corrupt the base recipes.
/// Rules that protect the client (what a recipe can name is closed by client assets, ENGINEERING.md and CUSTOM-ENGINEERING.md section 2):
/// a modifier must be a mod_* name the catalogue uses or the client names file lists; a family's text key must be a recipe key the client
/// has; its (name, moduletag) must not exist in the catalogue (the client groups grades by name and level); ids stay in a reserved block
/// below 2^31; grades are 1..n with a ranged modifier and continuous ranges (a roll that changes nothing hangs the client's craft).
/// </summary>
internal static class NativeEngineeringPack
{
    internal const string Variable="EDO_ENGINEERING_PACK",NamesVariable="EDO_ENGINEERING_PACK_NAMES",Format="edo-engineering-pack/1";
    /// <summary>POLICY: pack recipe ids. Above the derived synthetic block (from 1,900,000,000) and below 2^31 (client signedness unproven).</summary>
    internal const uint FirstRecipeId=1_950_000_000,LastRecipeId=1_999_999_999;
    /// <summary>POLICY: the limit for a modifier the catalogue does not use, so no official value exists to calibrate against.</summary>
    internal const double UnprovenLimit=0.5;
    /// <summary>POLICY: the absolute limits of a blueprint marked <c>"unbalanced":true</c> (owner 2026-11-08: anti-xeno kit; +400 % / -95 %). Finite on purpose: no client clamp has been read.</summary>
    internal const double UnbalancedHigh=4.0,UnbalancedLow=-0.95;
    /// <summary>Smallest modifier span that counts as ranged: every roll must change the module (ENGINEERING.md "Unchanged rolls").</summary>
    internal const double MinimumSpan=0.001;
    private const long MaximumFileBytes=1<<20;
    private const int MaximumBlueprints=64,MaximumGrades=5,MaximumModifiers=8,MaximumIngredients=4,MaximumQuantity=10,MaximumEngineerList=256,MaximumText=64;
    /// <summary>
    /// POLICY (docs/CUSTOM-ENGINEERING.md section 4): the list separator of EDO_ENGINEERING_PACK. Fixed, unlike <see cref="Path.PathSeparator"/> (a settings.json written on Windows is read on
    /// Linux), and not ':' (Windows drive letters). A path containing ';' cannot be a pack.
    /// </summary>
    internal const char FileSeparator=';';
    /// <summary>POLICY: how many files one EDO_ENGINEERING_PACK list may name. The merged recipes are bounded by the per-engineer bound.</summary>
    private const int MaximumPackFiles=32;
    /// <summary>The members a served recipe carries, in captured order, as derived recipes (ENGINEERING.md "Derived recipe documents"); POLICY version values.</summary>
    private const uint FirstGradeVersion=166485,LaterGradeVersion=230060;
    private const double ContinuityTolerance=1e-9;
    /// <summary>EVIDENCE (client CustomiseWeaponClipSize 21394E0, CustomiseWeaponAmmoCapacity 2139410, 3069420 case 0x17): the two ammunition modifiers. See <see cref="EngineeredAmmo"/>.</summary>
    internal const string ClipModifier="mod_weapon_clip_size",ReserveModifier="mod_weapon_ammo_capacity";
    /// <summary>POLICY: ammunition may at most double (the official maximum); it never falls, because a stored load would then exceed the new maximum.</summary>
    internal const double MaximumAmmoIncrease=1.0;
    /// <summary>POLICY: a Decorative_ blueprint may cut damage this far (its client text promises a large reduction); every other blueprint keeps the official range.</summary>
    internal const double DecorativeDamageFloor=-0.6;
    internal const string ColourModifier="mod_weapon_colour";
    internal const string SpecialPrefix="special_";
    /// <summary>
    /// POLICY: how many fixed experimental-effect rows one grade may carry. Two names the client's own descriptions promise (Force Impact Cannon, Exposing Missiles); the rows count toward the 8-row limit.
    /// A captured official module carried two installed effects at once (Hpt_Railgun_Fixed_Medium_Burst: two type-3 rows), so two effect rows are not unheard of, but never as blueprint rows: live test.
    /// </summary>
    private const int MaximumFixedSpecials=2;
    private const string ClipOverrideModifier="mod_weapon_clip_size_override",BurstSizeModifier="mod_weapon_burst_size",DamageModifier="mod_weapon_damage",DecorativePrefix="Decorative_";
    private const string TorpedoTag="eTag_Torpedo";
    private const string AxMultiCannonTag="eTag_ExperimentalMultiCannon",AxMissileTag="eTag_ExperimentalDumbfireMissile";
    /// <summary>EVIDENCE (client name table 172F1D0, 78 entries): a module family the pack declares may only carry tags the client can resolve (1727800 maps anything else to eTag_None).</summary>
    internal static readonly IReadOnlySet<string> ClientTags=new HashSet<string>(StringComparer.Ordinal)
    {
        "eTag_None","eTag_Weapon","eTag_PulseLaser","eTag_BurstLaser","eTag_BeamLaser","eTag_PlasmaAccelerator","eTag_RailGun","eTag_Cannon","eTag_Multicannon","eTag_FragCannon",
        "eTag_Missile","eTag_SeekerMissile","eTag_DumbMissile","eTag_Mine","eTag_Torpedo","eTag_ShieldGenerator","eTag_FSD","eTag_Engine","eTag_PowerPlant","eTag_PowerDistributor",
        "eTag_HullReinforcement","eTag_ModuleReinforcement","eTag_Armour","eTag_ShieldBooster","eTag_FSDInterdictor","eTag_ShieldCell","eTag_CargoScanner","eTag_KillWarrantScanner",
        "eTag_WakeScanner","eTag_ChaffLauncher","eTag_ECM","eTag_HeatSinkLauncher","eTag_PlanetaryVehicleBay","eTag_CargoRack","eTag_CollectionLimpet","eTag_HatchBreakerLimpet",
        "eTag_ProspectingLimpet","eTag_RepairLimpet","eTag_FuelTransferLimpet","eTag_ReconLimpet","eTag_FuelScoop","eTag_FuelTank","eTag_Refineries","eTag_AFM","eTag_SurfaceScanner",
        "eTag_StellarBodyScanner","eTag_PointDefence","eTag_DockingComputer","eTag_MiningTool","eTag_PassengerCabin","eTag_LifeSupport","eTag_WeaponCustomisation","eTag_EngineCustomisation",
        "eTag_Sensor","eTag_Experimental","eTag_ExperimentalWeapon","eTag_ExperimentalFlakLauncher",AxMultiCannonTag,AxMissileTag,"eTag_ExperimentalHullReinforcement",
        "eTag_ExperimentalResearchLimpet","eTag_ExperimentalDecontaminationLimpet","eTag_FSDBooster","eTag_WingModule","eTag_GuardianModule","eTag_MRAScanner","eTag_SupercruiseAssist",
        "eTag_MultiLimpet","eTag_ExperimentalWeaponStabiliser","eTag_GuardianModuleResistance","eTag_GuardianWeapon","eTag_NoEngineering","eTag_FighterHangar","eTag_ResearchLimpet",
        "eTag_Powerplay","eTag_XenoScanner","eTag_AutoLaunch","eTag_FlightAssist",
    };
    private static readonly Regex FamilyName=new("^(Hpt|Int)_[A-Za-z0-9]{1,48}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private static readonly string[] AmmoTags=["eTag_Missile","eTag_SeekerMissile","eTag_DumbMissile",TorpedoTag,"eTag_Mine","eTag_Cannon","eTag_Multicannon","eTag_FragCannon","eTag_RailGun","eTag_PlasmaAccelerator",AxMultiCannonTag,AxMissileTag];
    private static readonly string[] LaserTags=["eTag_PulseLaser","eTag_BurstLaser","eTag_BeamLaser"];
    private static readonly string[] WeaponTags=[..AmmoTags,..LaserTags,"eTag_MiningTool"];
    /// <summary>Names the server could not keep in step with the client: a fixed clip override and the probe ammunition of the surface scanner.</summary>
    private static readonly string[] Unsupported=[ClipOverrideModifier,"mod_dss_ammo"];
    /// <summary>A modifier family only applies to these module tags. A name in no family (the generic mass, integrity, power rows) fits every tag.</summary>
    private static readonly (string Prefix,string[] Tags)[] ModifierFamilies=[("mod_weapon_",WeaponTags),("mod_fsdinterdictor_",["eTag_FSDInterdictor"]),("mod_fsd_",["eTag_FSD"]),
        ("mod_cargorack_",["eTag_CargoRack"]),("mod_fuel_scoop_",["eTag_FuelScoop"]),("mod_shieldcell_",["eTag_ShieldCell"]),("mod_powerdistributor_",["eTag_PowerDistributor"]),
        ("mod_powerplant_",["eTag_PowerPlant"]),("mod_engine_",["eTag_Engine"]),("mod_sensor_",["eTag_Sensor"])];
    /// <summary>POLICY "no free lunch": which direction of a modifier is the drawback (+1: a positive value hurts; -1: a negative value hurts). Every grade needs one.</summary>
    private static readonly IReadOnlyDictionary<string,int> Polarity=new Dictionary<string,int>(StringComparer.Ordinal)
    {
        ["mod_mass"]=1,["mod_passive_power"]=1,["mod_boot_time"]=1,["mod_weapon_active_power"]=1,["mod_weapon_active_heat"]=1,["mod_weapon_reload_time"]=1,["mod_weapon_burst_interval"]=1,
        ["mod_weapon_jitter_radius"]=1,["mod_fsd_heat_rate"]=1,["mod_engine_heat"]=1,["mod_powerplant_heat"]=1,
        ["mod_health"]=-1,[DamageModifier]=-1,["mod_weapon_range"]=-1,["mod_weapon_hardness_piercing"]=-1,["mod_fsd_optimised_mass"]=-1,["mod_cargorack_capacity"]=-1,[ClipModifier]=-1,[ReserveModifier]=-1,
        ["mod_fuel_scoop_scoop_rate"]=-1,["mod_sensor_range"]=-1,
    };
    private static readonly Regex Key=new("^[a-z0-9][a-z0-9-]{0,39}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private static readonly Regex RecipeName=new("^[A-Za-z0-9_]{1,64}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));

    /// <summary>The catalogue with the configured pack applied. No pack path: the same object. Any failure: logged, the same object.</summary>
    internal static NativeEngineeringCatalogue FromConfiguration(NativeEngineeringCatalogue catalogue,string? packPath,string? namesPath)
    {
        if(string.IsNullOrWhiteSpace(packPath))return catalogue;
        try
        {
            var names=string.IsNullOrWhiteSpace(namesPath)?EngineeringClientNames.None:EngineeringClientNames.Parse(Read(namesPath));
            var merged=packPath.Contains(FileSeparator)?ApplySet(catalogue,Paths(packPath),names):Apply(catalogue,Read(packPath),names);
            OfflineDiagnostics.Current?.Write("info","engineering","pack.loaded",$"Custom engineering pack added {merged.Recipes.Count-catalogue.Recipes.Count} recipes.");
            return merged;
        }
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException
            or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            OfflineDiagnostics.Current?.Write("warning","engineering","pack.invalid","Custom engineering pack is invalid and ignored; the base catalogue is served.",exception:error);
            return catalogue;
        }
    }
    /// <summary>The files of a ';'-separated list, in the order given. An empty entry (a stray or doubled separator) or a list beyond the bound is an error: refused, never skipped.</summary>
    internal static string[] Paths(string list)
    {
        var paths=list.Split(FileSeparator).Select(path=>path.Trim()).ToArray();
        if(paths.Length>MaximumPackFiles||paths.Any(path=>path.Length==0))throw new InvalidDataException("Engineering pack list has an empty entry or too many files.");
        return paths;
    }
    /// <summary>
    /// A list of packs, applied whole or not at all. Each file must first be valid on its own against the base catalogue, so that any subset of the list loads (the crash bisection of
    /// section 9.3) and a refusal can name the file; then all files are validated together. Any failure refuses the whole set.
    /// </summary>
    private static NativeEngineeringCatalogue ApplySet(NativeEngineeringCatalogue catalogue,IReadOnlyList<string> paths,EngineeringClientNames names)
    {
        var packs=new List<byte[]>();
        foreach(var path in paths)
        {
            try{var bytes=Read(path);Apply(catalogue,bytes,names);packs.Add(bytes);}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            {throw new InvalidDataException($"Engineering pack file {Path.GetFileName(path)} is invalid on its own: {error.Message}",error);}
        }
        return ApplyAll(catalogue,packs,names);
    }
    private static byte[] Read(string path)
    {
        var file=new FileInfo(path.Trim());
        if(!file.Exists||file.Length>MaximumFileBytes)throw new InvalidDataException("Engineering pack file is missing or exceeds its bound.");
        return File.ReadAllBytes(file.FullName);
    }

    /// <summary>Validates <paramref name="pack"/> against <paramref name="catalogue"/> and returns the merged catalogue; throws on the first problem.</summary>
    internal static NativeEngineeringCatalogue Apply(NativeEngineeringCatalogue catalogue,ReadOnlySpan<byte> pack,EngineeringClientNames names)=>ApplyAll(catalogue,[pack.ToArray()],names);

    /// <summary>
    /// Validates one or several packs together against the base <paramref name="catalogue"/>; throws on the first problem. All files share the one set of base facts and the one
    /// accumulation of recipes: a chain of single applies would let an earlier pack's "unbalanced" values widen the official limits of a later file, and each apply would replace the last's
    /// blueprint keys. A key, a recipe id, a recipe name on tags sharing a module and a module family are each unique across the whole set.
    /// </summary>
    private static NativeEngineeringCatalogue ApplyAll(NativeEngineeringCatalogue catalogue,IReadOnlyList<byte[]> packs,EngineeringClientNames names)
    {
        var documents=new List<JsonDocument>();
        try
        {
            var families=new Dictionary<string,IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            var blueprints=new List<JsonElement>();
            foreach(var pack in packs)
            {
                var document=JsonDocument.Parse(pack,new JsonDocumentOptions{MaxDepth=8});
                documents.Add(document);
                var root=document.RootElement;
                Members(root,"pack",["format","blueprints","moduleFamilies"]);
                if(root.GetProperty("format").GetString()!=Format)throw new InvalidDataException($"Engineering pack is not {Format}.");
                var listed=Elements(root,"blueprints",MaximumBlueprints);
                if(listed.Length==0)throw new InvalidDataException("Engineering pack has no blueprints.");
                blueprints.AddRange(listed);
                // New module families first (the anti-xeno weapons have no tag row in the captured catalogue), so a blueprint's moduleTag can name one. A family may be declared once: a second declaration could silently replace the first.
                if(root.TryGetProperty("moduleFamilies",out var declared))
                    foreach(var (family,tags) in Families(declared,catalogue))
                        if(!families.TryAdd(family,tags))throw new InvalidDataException("Engineering pack set declares a module family twice.");
            }
            if(families.Count>0)catalogue=catalogue.WithFamilies(families);
            var context=new Context(catalogue,names);
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var added=new List<EngineeringRecipe>();
            var offers=new Dictionary<uint,List<uint>>();
            var packed=new Dictionary<string,EngineeringPackBlueprint>(StringComparer.Ordinal);
            foreach(var blueprint in blueprints)Blueprint(blueprint,context,keys,added,offers,packed);
            foreach(var (engineer,ids) in offers)
                if(catalogue.Engineers[engineer].Recipes.Count+ids.Count>MaximumEngineerList)throw new InvalidDataException("Engineering pack exceeds an engineer's recipe list bound.");
            return catalogue.With(added,offers.ToDictionary(pair=>pair.Key,pair=>(IReadOnlyList<uint>)pair.Value),packed);
        }
        finally
        {
            foreach(var document in documents)document.Dispose();
        }
    }

    /// <summary>
    /// The optional moduleFamilies object: {whole family name:[client tags]}. Only a family the catalogue does not know (an official family keeps its captured tags), named as the family
    /// matcher would reduce it (<see cref="NativeEngineeringCatalogue.Family"/>), with 1..8 tags the client can resolve (<see cref="ClientTags"/>).
    /// </summary>
    private static IReadOnlyDictionary<string,IReadOnlyList<string>> Families(JsonElement value,NativeEngineeringCatalogue catalogue)
    {
        if(value.ValueKind!=JsonValueKind.Object||value.EnumerateObject().Count()>32)throw new InvalidDataException("Engineering pack moduleFamilies is not a bounded object.");
        var result=new Dictionary<string,IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach(var member in value.EnumerateObject())
        {
            if(!FamilyName.IsMatch(member.Name)||NativeEngineeringCatalogue.Family(member.Name)!=member.Name||catalogue.HasFamily(member.Name)||result.ContainsKey(member.Name))
                throw new InvalidDataException("Engineering pack module family is invalid or already known.");
            if(member.Value.ValueKind!=JsonValueKind.Array||member.Value.GetArrayLength() is 0 or >8)throw new InvalidDataException("Engineering pack module family needs 1 to 8 tags.");
            var tags=member.Value.EnumerateArray().Select(tag=>tag.ValueKind==JsonValueKind.String?tag.GetString()!:throw new InvalidDataException("Engineering pack module family tag is invalid.")).ToArray();
            if(tags.Distinct(StringComparer.Ordinal).Count()!=tags.Length||tags.Any(tag=>tag=="eTag_None"||!ClientTags.Contains(tag)))throw new InvalidDataException("Engineering pack module family names a tag the client does not have.");
            result[member.Name]=tags;
        }
        return result;
    }

    /// <summary>What the catalogue already proves: modifier names and their official ranges, materials, and the families it offers.</summary>
    private sealed class Context
    {
        internal readonly NativeEngineeringCatalogue Catalogue;
        internal readonly EngineeringClientNames Names;
        internal readonly Dictionary<string,(double Low,double High)> Official=new(StringComparer.Ordinal);
        internal readonly Dictionary<string,EngineeringIngredient> Materials=new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> RecipeNames=new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The module tags each recipe name is already offered on (lowercase names).</summary>
        internal readonly Dictionary<string,List<string>> FamilyTags=new(StringComparer.OrdinalIgnoreCase);
        internal readonly IReadOnlySet<string> KnownTags;
        internal readonly HashSet<uint> Ids;
        /// <summary>Exact token names of the official experimental-effect list (crafting/specials, as the catalogue serves them).</summary>
        internal readonly Dictionary<string,EngineeringSpecial> SpecialsByName;
        /// <summary>(token, module tag) pairs where an official recipe carries the effect as a fixed row at 1: proof the effect is used as a blueprint row on that tag.</summary>
        internal readonly HashSet<(string Token,string Tag)> OfficialFixedSpecials=[];
        internal Context(NativeEngineeringCatalogue catalogue,EngineeringClientNames names)
        {
            Catalogue=catalogue;Names=names;KnownTags=catalogue.KnownTags;Ids=[..catalogue.Recipes.Keys];
            SpecialsByName=catalogue.Specials.ToDictionary(value=>value.Name,StringComparer.Ordinal);
            foreach(var recipe in catalogue.Recipes.Values)
            {
                RecipeNames.Add(recipe.Name);
                if(!FamilyTags.TryGetValue(recipe.Name,out var used))FamilyTags[recipe.Name]=used=[];
                used.Add(recipe.ModuleTag);
                foreach(var ingredient in recipe.Ingredients)
                    if(!Materials.TryGetValue(ingredient.Name,out var known)||ingredient.Name.Any(char.IsLower)&&ingredient.Name==ingredient.Name.ToLowerInvariant()&&known.Name!=known.Name.ToLowerInvariant())Materials[ingredient.Name]=ingredient; // official documents spell a material both ways; lowercase is the common form
                foreach(var range in recipe.Modifiers)
                {
                    if(IsFixedSpecial(range)&&range.Min==1&&range.Max==1)OfficialFixedSpecials.Add((range.Name,recipe.ModuleTag));
                    var low=Math.Min(range.Min,range.Max);var high=Math.Max(range.Min,range.Max);
                    Official[range.Name]=Official.TryGetValue(range.Name,out var seen)?(Math.Min(seen.Low,low),Math.Max(seen.High,high)):(low,high);
                }
            }
        }
    }
    private static void Blueprint(JsonElement value,Context context,HashSet<string> keys,List<EngineeringRecipe> added,Dictionary<uint,List<uint>> offers,Dictionary<string,EngineeringPackBlueprint> packed)
    {
        Members(value,"blueprint",["key","name","type","theme","moduleTag","baseId","engineers","grades","unbalanced","specialRowsInferred"]);
        var key=Text(value,"key");
        if(!Key.IsMatch(key)||!keys.Add(key))throw new InvalidDataException("Engineering pack blueprint key is invalid or repeated.");
        var name=Text(value,"name");var type=Text(value,"type");var theme=Text(value,"theme");var tag=Text(value,"moduleTag");
        if(!RecipeName.IsMatch(name))throw new InvalidDataException("Engineering pack blueprint name is invalid.");
        // The client names a recipe by "$Recipe_<type>_<theme>_Name;" (spaces removed, 1EB96D0 -> 122E040), or by "$Recipe_<name>_Name;" once only the
        // module is known. The two must be one key, and that key must exist: names are localisation keys, never free text.
        var textKey=name.ToLowerInvariant();
        if(!string.Equals(type.Replace(" ","")+"_"+theme.Replace(" ",""),name,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Engineering pack blueprint type and theme do not form its name.");
        if(!context.RecipeNames.Contains(name)&&!context.Names.RecipeKeys.Contains(textKey))throw new InvalidDataException("Engineering pack blueprint names a recipe text the client does not have.");
        if(!context.KnownTags.Contains(tag))throw new InvalidDataException("Engineering pack blueprint module tag is unknown to the catalogue.");
        // The client groups a family by name and level (grade state 1EFAD90, pins by name and tag): a reused family would merge with the official one.
        // A tag that shares a module with the used tag counts too (eTag_Missile and eTag_SeekerMissile are the same rack).
        if(!context.FamilyTags.TryGetValue(name,out var used))context.FamilyTags[name]=used=[];
        if(used.Any(other=>string.Equals(other,tag,StringComparison.OrdinalIgnoreCase)||context.Catalogue.TagsShareModule(other,tag)))
            throw new InvalidDataException("Engineering pack blueprint repeats a family the catalogue already offers.");
        used.Add(tag);
        var baseId=value.GetProperty("baseId").GetUInt32();
        var grades=Elements(value,"grades",MaximumGrades+1);
        if(grades.Length is 0 or >MaximumGrades)throw new InvalidDataException("Engineering pack blueprint must have 1 to 5 grades.");
        if(baseId<FirstRecipeId||baseId>LastRecipeId-(uint)grades.Length+1)throw new InvalidDataException("Engineering pack blueprint id is outside the reserved block.");
        var engineers=Elements(value,"engineers",MaximumEngineerList).Select(item=>item.GetUInt32()).ToArray();
        if(engineers.Length==0||engineers.Distinct().Count()!=engineers.Length||engineers.Any(id=>!context.Catalogue.Engineers.ContainsKey(id)))
            throw new InvalidDataException("Engineering pack blueprint names an unknown or repeated engineer.");
        // "unbalanced" must be the literal true when present: a typo or false cannot silently widen a blueprint's limits (POLICY, see UnbalancedHigh).
        var unbalanced=false;
        if(value.TryGetProperty("unbalanced",out var flag))unbalanced=flag.ValueKind==JsonValueKind.True?true:throw new InvalidDataException("Engineering pack unbalanced must be true when present.");
        // "specialRowsInferred" must be the literal true when present: a typo or false cannot accept an experimental effect that the client data does not prove as a blueprint row.
        var specialRowsInferred=false;
        if(value.TryGetProperty("specialRowsInferred",out var inferredFlag))specialRowsInferred=inferredFlag.ValueKind==JsonValueKind.True?true:throw new InvalidDataException("Engineering pack specialRowsInferred must be true when present.");
        var recipes=new List<EngineeringRecipe>();
        IReadOnlyList<EngineeringModifierRange>? previous=null;
        for(var index=0;index<grades.Length;index++)
        {
            var id=baseId+(uint)index;
            if(!context.Ids.Add(id))throw new InvalidDataException("Engineering pack recipe id collides with another recipe.");
            var recipe=Grade(grades[index],context,previous,id,index+1,name,type,theme,tag,index+1<grades.Length?id+1:null,unbalanced,specialRowsInferred);
            recipes.Add(recipe);previous=recipe.Modifiers;
        }
        added.AddRange(recipes);
        packed[key]=new(key,recipes.Select(recipe=>recipe.Id).ToArray(),engineers,unbalanced);
        foreach(var engineer in engineers)
        {
            if(!offers.TryGetValue(engineer,out var list))offers[engineer]=list=[];
            list.AddRange(recipes.Select(recipe=>recipe.Id));
        }
    }

    private static EngineeringRecipe Grade(JsonElement value,Context context,IReadOnlyList<EngineeringModifierRange>? previous,uint id,int level,string name,string type,string theme,string tag,uint? next,bool unbalanced,bool specialRowsInferred)
    {
        Members(value,"grade",["level","ingredients","modifiers"]);
        if(value.GetProperty("level").GetInt32()!=level)throw new InvalidDataException("Engineering pack grades must be consecutive from 1.");
        var ingredients=Elements(value,"ingredients",MaximumIngredients);
        if(ingredients.Length==0)throw new InvalidDataException("Engineering pack grade has no ingredients.");
        var materials=new List<EngineeringIngredient>();
        foreach(var ingredient in ingredients)
        {
            Members(ingredient,"ingredient",["material","qty"]);
            if(!context.Materials.TryGetValue(Text(ingredient,"material"),out var material))throw new InvalidDataException("Engineering pack ingredient is a material the catalogue does not use.");
            var quantity=ingredient.GetProperty("qty").GetInt32();
            if(quantity is <1 or >MaximumQuantity||materials.Any(row=>row.Id==material.Id))throw new InvalidDataException("Engineering pack ingredient has an invalid quantity or repeats a material.");
            materials.Add(material with{Quantity=quantity});
        }
        var modifiers=Modifiers(value,context,name,tag,unbalanced,specialRowsInferred);
        FixedSpecialRules(modifiers,previous);
        if(modifiers.All(range=>Math.Abs(range.Max-range.Min)<MinimumSpan))throw new InvalidDataException("Engineering pack grade has no ranged modifier.");
        if(!modifiers.Any(IsDrawback))throw new InvalidDataException("Engineering pack grade has no drawback.");
        AmmunitionRules(modifiers,tag);
        // EVIDENCE (174/174 captured grade pairs, ENGINEERING.md "Unchanged rolls"): a ranged modifier stays ranged at the next grade and starts where it ended.
        foreach(var before in previous?.Where(range=>Math.Abs(range.Max-range.Min)>=MinimumSpan)??[])
            if(modifiers.FirstOrDefault(range=>range.Name==before.Name) is not {} after||Math.Abs(after.Max-after.Min)<MinimumSpan||Math.Abs(after.Min-before.Max)>ContinuityTolerance)
                throw new InvalidDataException("Engineering pack grade breaks the range continuity of the grade before it.");
        var version=level==1?FirstGradeVersion:LaterGradeVersion;
        var reputation=context.Catalogue.RankThresholds[level-1];
        var served=new JsonObject{["_id"]=id,["type"]=type,["theme"]=theme,["level"]=level,["version"]=version,["name"]=name,["moduletag"]=tag,
            ["ingredients"]=new JsonArray(materials.Select(row=>(JsonNode?)new JsonObject{["type"]="microresource",["id"]=row.Id,["qty"]=row.Quantity,["name"]=row.Name}).ToArray()),
            ["modifiers"]=new JsonObject(modifiers.Select(range=>KeyValuePair.Create(range.Name,(JsonNode?)new JsonObject{["min"]=range.Min,["max"]=range.Max})))};
        if(next is {} convert)served["convert"]=new JsonArray(JsonValue.Create(convert));
        served["reputation"]=reputation;
        using var parsed=JsonDocument.Parse(served.ToJsonString());
        return new(id,name,(uint)level,version,tag,materials,modifiers,next is {} target?[target]:[],0,false,0,parsed.RootElement.Clone());
    }

    /// <summary>Whether this row is a real cost of the grade, read at the top of its range.</summary>
    /// <summary>A fixed experimental-effect row of a blueprint (<see cref="FixedSpecial"/>).</summary>
    private static bool IsFixedSpecial(EngineeringModifierRange range)=>range.Name.StartsWith(SpecialPrefix,StringComparison.Ordinal);
    /// <summary>POLICY: at most <see cref="MaximumFixedSpecials"/> fixed effects, the same ones at every grade: an effect does not change with the grade.</summary>
    private static void FixedSpecialRules(IReadOnlyList<EngineeringModifierRange> modifiers,IReadOnlyList<EngineeringModifierRange>? previous)
    {
        var fixedRows=modifiers.Where(IsFixedSpecial).Select(range=>range.Name).ToHashSet(StringComparer.Ordinal);
        if(fixedRows.Count>MaximumFixedSpecials)throw new InvalidDataException("Engineering pack grade has too many fixed experimental rows.");
        if(previous is not null&&!fixedRows.SetEquals(previous.Where(IsFixedSpecial).Select(range=>range.Name)))throw new InvalidDataException("Engineering pack fixed experimental rows must be the same at every grade.");
    }
    private static bool IsDrawback(EngineeringModifierRange range)=>Polarity.TryGetValue(range.Name,out var sign)&&range.Max*sign>0;
    /// <summary>
    /// POLICY, on the client rules in <see cref="EngineeredAmmo"/>. Ammunition rows only on launchers, never lowered, at most doubled. A burst-size row is refused because the
    /// client then rounds the clip to a multiple of the burst (1B316C0) and the server's maximum would drift. A torpedo blueprint takes clip or reserve, not both: at clip 1 and
    /// reserve 1 (size 1 pylon) any clip row adds a whole round and the reserve row needs +100 %, so both together would quadruple its load.
    /// </summary>
    private static void AmmunitionRules(IReadOnlyList<EngineeringModifierRange> modifiers,string tag)
    {
        var rows=modifiers.Where(range=>range.Name is ClipModifier or ReserveModifier).ToArray();
        if(rows.Length==0)return;
        if(!AmmoTags.Contains(tag,StringComparer.Ordinal))throw new InvalidDataException("Engineering pack ammunition modifiers apply to launchers only.");
        if(rows.Any(range=>range.Min<0||range.Max<0||range.Min>MaximumAmmoIncrease||range.Max>MaximumAmmoIncrease))throw new InvalidDataException("Engineering pack ammunition modifier is outside 0 to +100 %.");
        if(tag==TorpedoTag&&rows.Length>1)throw new InvalidDataException("Engineering pack torpedo blueprint must choose clip or reserve.");
        if(modifiers.Any(range=>range.Name==BurstSizeModifier))throw new InvalidDataException("Engineering pack ammunition modifiers cannot be combined with a burst size.");
    }
    private static bool ModifierFits(string name,string tag)=>Array.Find(ModifierFamilies,family=>name.StartsWith(family.Prefix,StringComparison.Ordinal)) is not {Prefix:not null} match||match.Tags.Contains(tag,StringComparer.Ordinal);
    /// <summary>
    /// The largest load a pack blueprint allows, as the client computes it, or null when this server should not predict it (not a pack blueprint, or carrying an experimental row
    /// that could change ammunition too). EVIDENCE (client 334925): clip = max(1, ceil((1 + v) x clip)) in single precision (21394E0); reserve = floor((1 + v) x hopper), the factor a
    /// float and the product a double (2139410, 3069420 case 0x17). Both match 16 of 16 engineered launchers in the official resources/loadouts document (17th: a load below its maximum).
    /// Both effects have scale 1 in the client data. A clip row on a burst weapon rounds further (1B316C0), which the pack forbids (<see cref="AmmunitionRules"/>).
    /// Merc Gear (client 337337): the same two rows; a clip override replaces the clip (217CD70); after every row a burst size above 1 rounds the clip up to a whole number of
    /// bursts (217CA20, 1B6FF80, called at the end of 2175A40), so the frag cannons hold 4, not 3. Its experimental rows touch no ammunition (client itemmodifier data).
    /// </summary>
    internal static NativeModuleAmmo? EngineeredAmmo(NativeModuleAmmo maximum,NativeModuleEngineering engineering)
    {
        // A fixed experimental row (type 1) counts as experimental too: what it does to the client's ammunition is not read, as for an installed type-3 row.
        if(!engineering.IsMerc&&(engineering.RecipeId is <FirstRecipeId or >LastRecipeId||engineering.Modifiers.Any(row=>row.Type!=1||row.Name.StartsWith(SpecialPrefix,StringComparison.Ordinal))))return null;
        var clip=maximum.Clip;var hopper=maximum.Hopper;
        if(engineering.Modifiers.FirstOrDefault(row=>row.Name==ClipModifier) is {} clipRow)
            clip=(uint)Math.Max(1,(long)MathF.Ceiling(((float)clipRow.Value+1f)*(float)clip));
        if(engineering.Modifiers.FirstOrDefault(row=>row.Name==ReserveModifier) is {} reserveRow)
            hopper=(uint)Math.Floor((double)((float)reserveRow.Value+1f)*(double)hopper);
        if(engineering.IsMerc)
        {
            if(engineering.Modifiers.FirstOrDefault(row=>row.Name==ClipOverrideModifier) is {} fixedClip)clip=(uint)Math.Max(1,(long)fixedClip.Value);
            if(engineering.Modifiers.FirstOrDefault(row=>row.Name==BurstSizeModifier) is {Value:>1} burstRow){var burst=(uint)burstRow.Value;clip=(clip+burst-1)/burst*burst;}
        }
        return new(clip,hopper);
    }

    private static EngineeringModifierRange[] Modifiers(JsonElement grade,Context context,string name,string tag,bool unbalanced,bool specialRowsInferred)
    {
        var map=grade.GetProperty("modifiers");
        if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Engineering pack grade modifiers is not an object.");
        var members=map.EnumerateObject().ToArray();
        if(members.Length is 0 or >MaximumModifiers||members.Select(member=>member.Name).Distinct(StringComparer.Ordinal).Count()!=members.Length)
            throw new InvalidDataException("Engineering pack grade must have 1 to 8 distinct modifiers.");
        return members.Select(member=>
        {
            Members(member.Value,"modifier",["min","max"]);
            if(member.Name.StartsWith(SpecialPrefix,StringComparison.Ordinal))return FixedSpecial(member,context,tag,specialRowsInferred);
            if(!member.Name.StartsWith("mod_",StringComparison.Ordinal)||Unsupported.Contains(member.Name,StringComparer.Ordinal))throw new InvalidDataException("Engineering pack accepts mod_ modifiers and fixed special_ rows only.");
            if(!ModifierFits(member.Name,tag))throw new InvalidDataException("Engineering pack modifier does not apply to this module type.");
            if(member.Name==ColourModifier)return Colour(member.Value,name,tag,context);
            var official=context.Official.TryGetValue(member.Name,out var seen);
            if(!official&&!context.Names.Modifiers.Contains(member.Name))throw new InvalidDataException("Engineering pack names a modifier the client does not have.");
            // POLICY: an official name stays inside the official range of that name (0 always allowed); any other name inside +/-UnprovenLimit.
            var low=official?Math.Min(0,seen.Low):-UnprovenLimit;var high=official?Math.Max(0,seen.High):UnprovenLimit;
            if(member.Name==DamageModifier&&name.StartsWith(DecorativePrefix,StringComparison.Ordinal))low=Math.Min(low,DecorativeDamageFloor);
            if(unbalanced){low=Math.Min(low,UnbalancedLow);high=Math.Max(high,UnbalancedHigh);}
            var min=Finite(member.Value,"min");var max=Finite(member.Value,"max");
            if(min<low||min>high||max<low||max>high)throw new InvalidDataException("Engineering pack modifier is outside its balance limit.");
            return new EngineeringModifierRange(member.Name,min,max);
        }).ToArray();
    }

    /// <summary>
    /// A fixed experimental effect carried as a blueprint row: an ordinary recipe row {min:1,max:1}, which the craft writer turns into a module row {name,value:1,type:1}.
    /// EVIDENCE that the shape exists: official recipes carry special_ rows inside modifiers (BurstLaser_Regenerative, fixed at 1), and the client's apply path 21341D0 runs a row's effects with no
    /// branch between types 1 and 3 (only 5 and 6 differ), at the row's value (every captured installed marker has value 1). INFERRED: every other effect working as a blueprint row, so it needs
    /// the blueprint's "specialRowsInferred":true (POLICY: live test). The whitelist is the loaded catalogue, never a copy in Git: a token must be offered by the official crafting/specials list
    /// (STATIC: the 85 served tokens are all client assets) and fit every module the tag reaches; otherwise it is refused even with the flag. Only the exact spelling is accepted (client selection is case-sensitive, 1F819E0).
    /// </summary>
    private static EngineeringModifierRange FixedSpecial(JsonProperty member,Context context,string tag,bool specialRowsInferred)
    {
        var min=Finite(member.Value,"min");var max=Finite(member.Value,"max");
        if(min!=1||max!=1)throw new InvalidDataException("Engineering pack fixed experimental row must have min and max 1.");
        if(context.Catalogue.TagReachesGuardian(tag))throw new InvalidDataException("Engineering pack fixed experimental row reaches a Guardian module.");
        if(context.OfficialFixedSpecials.Contains((member.Name,tag)))return new(member.Name,1,1);
        if(!context.SpecialsByName.TryGetValue(member.Name,out var special)||!context.Catalogue.AcceptsEveryModuleOf(special,tag))
            throw new InvalidDataException("Engineering pack names an experimental effect the client catalogue does not offer on this module type.");
        if(!specialRowsInferred)throw new InvalidDataException("Engineering pack experimental row is not proven as a blueprint row; it needs specialRowsInferred.");
        return new(member.Name,1,1);
    }

    /// <summary>
    /// EVIDENCE (client OverrideWeaponColour 213A830): the row's value is a packed 0xRRGGBB number, not a percentage. POLICY: an exact whole number on a Decorative_ laser blueprint, fixed at every roll.
    /// </summary>
    private static EngineeringModifierRange Colour(JsonElement value,string name,string tag,Context context)
    {
        if(!name.StartsWith(DecorativePrefix,StringComparison.Ordinal)||!LaserTags.Contains(tag,StringComparer.Ordinal)||!context.Names.Modifiers.Contains(ColourModifier)&&!context.Official.ContainsKey(ColourModifier))
            throw new InvalidDataException("Engineering pack colour modifier needs a Decorative_ laser blueprint and a client name for it.");
        var min=Finite(value,"min");var max=Finite(value,"max");
        if(min!=max||min<0||min>0xFFFFFF||min!=Math.Floor(min))throw new InvalidDataException("Engineering pack colour must be one fixed 0xRRGGBB whole number.");
        return new(ColourModifier,min,max);
    }

    /// <summary>A strict object: a member outside <paramref name="allowed"/> is refused, so a typo cannot silently change what a pack means.</summary>
    private static void Members(JsonElement value,string what,IReadOnlyList<string> allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object||value.EnumerateObject().Any(member=>!allowed.Contains(member.Name)))throw new InvalidDataException($"Engineering pack {what} has an unknown member.");
    }
    private static JsonElement[] Elements(JsonElement value,string name,int maximum)
    {
        var list=value.GetProperty(name);
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>maximum)throw new InvalidDataException($"Engineering pack member {name} is not a bounded array.");
        return list.EnumerateArray().ToArray();
    }
    private static string Text(JsonElement value,string name)=>value.GetProperty(name).GetString() is {Length:>0 and <=MaximumText} text&&!text.Any(char.IsControl)
        ?text:throw new InvalidDataException($"Engineering pack member {name} is invalid.");
    private static double Finite(JsonElement value,string name)=>value.GetProperty(name).GetDouble() is var number&&double.IsFinite(number)
        ?number:throw new InvalidDataException($"Engineering pack member {name} is not finite.");
}
