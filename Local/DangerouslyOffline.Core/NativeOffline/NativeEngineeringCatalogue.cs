using System.Globalization;
using DangerouslyOffline.Client;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core;

internal sealed record EngineeringIngredient(uint Id,int Quantity,string Name);
/// <summary>One blueprint family of the custom engineering pack by its pack key (the chat command's handle): grade N is <see cref="RecipeIds"/>[N-1].</summary>
internal sealed record EngineeringPackBlueprint(string Key,IReadOnlyList<uint> RecipeIds,IReadOnlyList<uint> Engineers,bool Unbalanced);
internal sealed record EngineeringModifierRange(string Name,double Min,double Max);
/// <summary>
/// One captured blueprint grade. <see cref="Document"/> is the captured recipe object; <see cref="Served"/> is what the client receives.
/// <see cref="MercCoins"/> and <see cref="Credits"/> are the captured coin and credit prices per craft (roll). <see cref="CreditPrice"/> is
/// the credits charged per craft under X-157 "coins to credits" pricing (captured credits + coins x
/// <see cref="NativeEngineeringCatalogue.CreditsPerMercCoin"/>). Which one applies is <see cref="NativeEngineerPricing"/> (see <see cref="Price"/>).
/// </summary>
internal sealed record EngineeringRecipe(uint Id,string Name,uint Level,uint Version,string ModuleTag,IReadOnlyList<EngineeringIngredient> Ingredients,
    IReadOnlyList<EngineeringModifierRange> Modifiers,IReadOnlyList<uint> Convert,uint MercCoins,bool MercGear,uint CreditPrice,JsonElement Document,uint Credits=0)
{
    /// <summary>The (credits, coins) one craft costs under <paramref name="pricing"/>: coins = the captured prices; credits = X-157 (no coins).</summary>
    internal (long Credits,long Coins) Price(NativeEngineerPricing pricing)=>pricing==NativeEngineerPricing.Coins?(Credits,MercCoins):(CreditPrice,0);
    /// <summary>
    /// The recipe document the client reads (crafting/engineer and the pin list share the native recipe reader 124EC70), so the client's
    /// expected credit and coin deltas equal what <see cref="Price"/> debits. Coins pricing: the captured object unchanged (its mercCoins and
    /// credits are the charge). Credits pricing: every spelling of mercCoins and credits is removed (the native member lookup casefolds) and
    /// a nonzero <see cref="CreditPrice"/> is written as one plain integer credits member (expected coin delta 0). A recipe without either
    /// price is the captured object unchanged in both modes. isMercGear is kept verbatim (its reader is unproven).
    /// </summary>
    internal JsonObject Served(NativeEngineerPricing pricing)
    {
        var document=JsonNode.Parse(Document.GetRawText())!.AsObject();
        if(pricing==NativeEngineerPricing.Coins)return document;
        foreach(var name in document.Select(member=>member.Key).Where(NativeEngineeringCatalogue.IsPriceMember).ToArray())document.Remove(name);
        if(CreditPrice>0)document["credits"]=CreditPrice;
        return document;
    }
}
/// <summary>
/// An engineer workshop. <see cref="Complete"/>: a whole crafting/engineer document was captured; otherwise <see cref="Recipes"/> holds
/// pinned captured recipes and/or recipes derived from community blueprints (the pack's top-level provenance map, not read here).
/// Every engineer with a non-empty list is served.
/// <see cref="SystemAddress"/>: the workshop's star system (optional definition data); the official invite target of type mission is a
/// SystemAddress string.
/// </summary>
internal sealed record EngineeringEngineer(uint Id,string Name,ulong MarketId,string? Face,bool Complete,IReadOnlyList<uint> Recipes,ulong? SystemAddress=null);
/// <summary>One experimental-effect ingredient (client reader 124F4E0: id, type, name, qty; qty 0 is read as 1).</summary>
internal sealed record EngineeringSpecialIngredient(uint Id,int Quantity,string Name);
/// <summary>
/// One experimental effect of GET crafting/specials (reader 124F4E0): the <see cref="Name"/> string (the craft request's special= value
/// and the installed type-3 marker's name), its ingredients and its compatibility <see cref="Tags"/> (singular member "tag"). The client
/// reads no credit or coin price for a special. <see cref="Document"/> is the served row.
/// </summary>
internal sealed record EngineeringSpecial(string Name,IReadOnlyList<EngineeringSpecialIngredient> Ingredients,IReadOnlyList<string> Tags,JsonElement Document);

/// <summary>
/// Local engineering definitions (format edo-engineering-recipes/1, built outside Git from captured crafting documents by
/// testing_tools/living-world/backend/extract_engineering_recipes.py). Holds no commander state.
/// </summary>
internal sealed class NativeEngineeringCatalogue
{
    internal const string Format="edo-engineering-recipes/1";
    internal const long MaximumFileBytes=16L<<20;
    private const int MaximumEngineers=256,MaximumRecipes=16_384,MaximumFamilies=4096,MaximumList=256,MaximumName=160;
    internal IReadOnlyDictionary<uint,EngineeringEngineer> Engineers{get;}
    internal IReadOnlyDictionary<uint,EngineeringRecipe> Recipes{get;}
    /// <summary>Reputation required for ranks 1..5 (index 0..4), from the captured recipes' reputation member per level.</summary>
    internal IReadOnlyList<double> RankThresholds{get;}
    /// <summary>Module family (name before its size/mount suffix) to its tags; captured, then policy families.</summary>
    private readonly IReadOnlyDictionary<string,IReadOnlyList<string>> tags;
    internal IReadOnlySet<string> PolicyFamilies{get;}
    /// <summary>The experimental effects (catalogue member specials.recipes, document order); empty when not supplied.</summary>
    internal IReadOnlyList<EngineeringSpecial> Specials{get;}
    /// <summary>The global specials.progressPercent value (served verbatim; its client meaning is not traced); null when not supplied.</summary>
    internal double? ProgressPercent{get;}
    /// <summary>
    /// Reputation (hundredths) one craft of grade 1..n earns, from specials.reputationRewards (keys "1".."n"), else grades 1..4 of
    /// <see cref="NativeEngineeringServices.ReputationPerCraft"/>. A grade beyond the table earns 0 (the official table has no grade 5).
    /// The craft award and the served table read this one value, so the client's gain preview equals the award.
    /// </summary>
    internal IReadOnlyList<long> ReputationRewards{get;}
    internal long Reward(uint grade)=>grade>=1&&grade<=ReputationRewards.Count?ReputationRewards[(int)grade-1]:0;
    private NativeEngineeringCatalogue(IReadOnlyDictionary<uint,EngineeringEngineer> engineers,IReadOnlyDictionary<uint,EngineeringRecipe> recipes,
        IReadOnlyList<double> thresholds,IReadOnlyDictionary<string,IReadOnlyList<string>> tags,IReadOnlySet<string> policy,
        IReadOnlyList<EngineeringSpecial> specials,double? progressPercent,IReadOnlyList<long> rewards,IReadOnlyDictionary<string,EngineeringPackBlueprint>? packBlueprints=null)
    {Engineers=engineers;Recipes=recipes;RankThresholds=thresholds;this.tags=tags;PolicyFamilies=policy;Specials=specials;ProgressPercent=progressPercent;ReputationRewards=rewards;
        PackBlueprints=packBlueprints??new Dictionary<string,EngineeringPackBlueprint>(StringComparer.Ordinal);}
    /// <summary>The pack blueprints by key (empty without a pack); recipes alone cannot name them, a name repeats across module tags.</summary>
    internal IReadOnlyDictionary<string,EngineeringPackBlueprint> PackBlueprints{get;}

    /// <summary>NonBacktracking: linear in the name, which comes from the save. The backtracking engine is quadratic here (60k chars of
    /// "_Small" before a line break: 10 s), and its former 100 ms wall-clock timeout also fired on short names during GC pauses.</summary>
    private static readonly Regex FamilyPattern=new("^(.+?)(?:_(?:Size\\d|Fixed|Gimbal|Turret|Tiny|Small|Medium|Large|Huge)(?:_.*)?)$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking,Regex.InfiniteMatchTimeout);
    /// <summary>Hpt_PulseLaserBurst_Gimbal_Medium -> Hpt_PulseLaserBurst; matching is by whole family, so it never equals Hpt_PulseLaser.</summary>
    internal static string Family(string module)=>FamilyPattern.Match(module) is {Success:true} match?match.Groups[1].Value:module;
    internal bool Fits(EngineeringRecipe recipe,string module)=>
        tags.TryGetValue(Family(module),out var list)&&list.Contains(recipe.ModuleTag,StringComparer.Ordinal);
    /// <summary>Client tags that exclude experimental effects (172AF90: ids 0x43/0x4B/0x4C).</summary>
    internal static readonly string[] GuardianTags=["eTag_GuardianModule","eTag_GuardianModuleResistance","eTag_GuardianWeapon"];
    /// <summary>
    /// Whether <paramref name="special"/> may be installed on <paramref name="module"/>: a module tag intersects the special's tags
    /// (case-insensitive, as client tag lookup 1727800) and the module carries no Guardian tag (1EC01B0 / 172AF90).
    /// </summary>
    internal bool Accepts(EngineeringSpecial special,string module)=>
        tags.TryGetValue(Family(module),out var list)&&!list.Any(tag=>GuardianTags.Contains(tag,StringComparer.OrdinalIgnoreCase))
        &&list.Any(tag=>special.Tags.Contains(tag,StringComparer.OrdinalIgnoreCase));
    /// <summary>Whether a module family carrying <paramref name="tag"/> also carries a Guardian tag (pack-declared families included): such a module never takes an experimental effect.</summary>
    internal bool TagReachesGuardian(string tag)=>tags.Values.Any(list=>list.Contains(tag,StringComparer.OrdinalIgnoreCase)&&list.Any(item=>GuardianTags.Contains(item,StringComparer.OrdinalIgnoreCase)));
    /// <summary>
    /// Whether <paramref name="special"/> may be fixed on a blueprint of <paramref name="tag"/>: every module family carrying the tag fits it (a blueprint tag reaches every such family, so one
    /// family that does not fit would receive an effect the client never offers on it), by the same tag-intersection and Guardian rules as <see cref="Accepts"/>. No such family: false.
    /// </summary>
    internal bool AcceptsEveryModuleOf(EngineeringSpecial special,string tag)
    {
        var families=tags.Values.Where(list=>list.Contains(tag,StringComparer.OrdinalIgnoreCase)).ToArray();
        return families.Length>0&&families.All(list=>!list.Any(item=>GuardianTags.Contains(item,StringComparer.OrdinalIgnoreCase))
            &&list.Any(item=>special.Tags.Contains(item,StringComparer.OrdinalIgnoreCase)));
    }
    /// <summary>Case-insensitive lookup, as the client's 124AD40 (names are unique case-insensitively at load).</summary>
    internal EngineeringSpecial? Special(string name)=>Specials.FirstOrDefault(value=>value.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
    /// <summary>The tags at least one module family carries: a recipe with any other tag could never fit a module.</summary>
    internal IReadOnlySet<string> KnownTags=>tags.Values.SelectMany(list=>list).ToHashSet(StringComparer.Ordinal);
    /// <summary>Whether one module family carries both tags (one physical module matches a recipe of either).</summary>
    internal bool TagsShareModule(string first,string second)=>tags.Values.Any(list=>list.Contains(first,StringComparer.OrdinalIgnoreCase)&&list.Contains(second,StringComparer.OrdinalIgnoreCase));
    /// <summary>Whether <paramref name="family"/> (a whole family name, as <see cref="Family"/> returns) already has tags.</summary>
    internal bool HasFamily(string family)=>tags.ContainsKey(family);
    /// <summary>A copy with extra module families from a pack (official families are refused by <see cref="NativeEngineeringPack"/> before this runs).</summary>
    internal NativeEngineeringCatalogue WithFamilies(IReadOnlyDictionary<string,IReadOnlyList<string>> families)
    {
        var merged=new Dictionary<string,IReadOnlyList<string>>(tags,StringComparer.OrdinalIgnoreCase);
        foreach(var (family,list) in families)merged.Add(family,list);
        return new(Engineers,Recipes,RankThresholds,merged,PolicyFamilies,Specials,ProgressPercent,ReputationRewards,PackBlueprints);
    }
    /// <summary>A copy with <paramref name="added"/> recipes and the engineers' <paramref name="offers"/> appended (NativeEngineeringPack). Every existing recipe object and engineer order is kept.</summary>
    internal NativeEngineeringCatalogue With(IReadOnlyList<EngineeringRecipe> added,IReadOnlyDictionary<uint,IReadOnlyList<uint>> offers,IReadOnlyDictionary<string,EngineeringPackBlueprint>? blueprints=null)
    {
        var recipes=new Dictionary<uint,EngineeringRecipe>(Recipes);
        foreach(var recipe in added)recipes.Add(recipe.Id,recipe);
        var engineers=Engineers.ToDictionary(pair=>pair.Key,pair=>offers.TryGetValue(pair.Key,out var extra)?pair.Value with{Recipes=[..pair.Value.Recipes,..extra]}:pair.Value);
        return new(engineers,recipes,RankThresholds,tags,PolicyFamilies,Specials,ProgressPercent,ReputationRewards,blueprints??PackBlueprints);
    }

    internal static NativeEngineeringCatalogue Load(string path)
    {
        if(!File.Exists(path))throw new InvalidDataException("Engineering recipe file is missing.");
        if(new FileInfo(path).Length>MaximumFileBytes)throw new InvalidDataException("Engineering recipe file exceeds its bound.");
        try{return Parse(File.ReadAllBytes(path));}
        catch(JsonException error){throw new InvalidDataException("Engineering recipe file is malformed.",error);}
        catch(InvalidOperationException error){throw new InvalidDataException("Engineering recipe file has a mistyped member.",error);}
        catch(FormatException error){throw new InvalidDataException("Engineering recipe file has a malformed number.",error);}
        catch(KeyNotFoundException error){throw new InvalidDataException("Engineering recipe file lacks a required member.",error);}
    }
    internal static NativeEngineeringCatalogue Parse(ReadOnlySpan<byte> bytes)
    {
        using var document=JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions{MaxDepth=16});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException($"Engineering recipe file is not {Format}.");
        var thresholds=root.GetProperty("rankThresholds").EnumerateArray().Select(value=>value.GetDouble()).ToArray();
        if(thresholds.Length!=5||thresholds[0]!=0||thresholds.Any(value=>!double.IsFinite(value))||thresholds.Zip(thresholds.Skip(1)).Any(pair=>Math.Round(pair.Second*100)<=Math.Round(pair.First*100)))
            throw new InvalidDataException("Engineering rank thresholds must be five increasing values starting at 0.");
        var recipes=new Dictionary<uint,EngineeringRecipe>();
        foreach(var item in Members(root,"recipes",MaximumRecipes))
        {
            var id=Id(item.Name);var value=item.Value;
            if(Id(value.GetProperty("_id"))!=id)throw new InvalidDataException("Engineering recipe key differs from its _id.");
            var level=value.GetProperty("level").GetUInt32();
            if(level is <1 or >5)throw new InvalidDataException("Engineering recipe level is invalid.");
            var ingredients=Array(value,"ingredients").Select(entry=>new EngineeringIngredient(Id(entry.GetProperty("id")),
                entry.GetProperty("qty").GetInt32() is var qty and >0 and <=1000?qty:throw new InvalidDataException("Engineering ingredient quantity is invalid."),
                entry.GetProperty("type").GetString()=="microresource"?Name(entry,"name"):throw new InvalidDataException("Engineering ingredient type is unsupported."))).ToArray();
            if(ingredients.Select(entry=>entry.Id).Distinct().Count()!=ingredients.Length)throw new InvalidDataException("Engineering ingredients repeat a material.");
            var modifiers=Members(value,"modifiers",64).Select(entry=>new EngineeringModifierRange(Text(entry.Name),Finite(entry.Value.GetProperty("min")),Finite(entry.Value.GetProperty("max")))).ToArray();
            var convert=value.TryGetProperty("convert",out var c)?c.EnumerateArray().Select(Id).ToArray():[];
            var merc=Price(value,"mercCoins");var credits=Price(value,"credits");
            var mercGear=value.TryGetProperty("isMercGear",out var g)&&g.ValueKind==JsonValueKind.True;
            recipes[id]=new(id,Name(value,"name"),level,value.GetProperty("version").GetUInt32(),Name(value,"moduletag"),ingredients,modifiers,convert,
                merc,mercGear,CreditPrice(credits,merc),value.Clone(),credits);
        }
        ContinueFixedGrades(recipes);
        var engineers=new Dictionary<uint,EngineeringEngineer>();
        foreach(var item in Members(root,"engineers",MaximumEngineers))
        {
            var id=Id(item.Name);var value=item.Value;
            var list=Array(value,"recipes").Select(Id).ToArray();
            if(list.Length>MaximumRecipes||list.Distinct().Count()!=list.Length||list.Any(recipe=>!recipes.ContainsKey(recipe)))
                throw new InvalidDataException("Engineering engineer lists an unknown or repeated recipe.");
            var market=value.GetProperty("marketId").GetUInt64();
            if(market==0)throw new InvalidDataException("Engineering engineer market is invalid.");
            string? face=value.TryGetProperty("face",out var f)&&f.ValueKind==JsonValueKind.String?Text(f.GetString()!):null;
            ulong? system=value.TryGetProperty("systemAddress",out var a)&&a.ValueKind!=JsonValueKind.Null
                ?a.GetUInt64() is var address and >0?address:throw new InvalidDataException("Engineering engineer system is invalid."):null;
            engineers[id]=new(id,Text(value.GetProperty("name").GetString()??""),market,face,value.GetProperty("complete").GetBoolean(),list,system);
        }
        var families=new Dictionary<string,IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var policy=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (member,isPolicy) in new[]{("moduleTags",false),("policyModuleTags",true)})
        {
            if(!root.TryGetProperty(member,out var map)||map.ValueKind==JsonValueKind.Null){if(isPolicy)continue;throw new InvalidDataException("Engineering module tags are missing.");}
            foreach(var item in Members(root,member,MaximumFamilies))
            {
                var family=Text(item.Name);
                if(!families.TryAdd(family,item.Value.EnumerateArray().Select(entry=>Text(entry.GetString()??"")).ToArray()))
                    throw new InvalidDataException("Engineering module family is listed twice.");
                if(isPolicy)policy.Add(family);
            }
        }
        var (specials,progressPercent,rewards)=ParseSpecials(root,thresholds);
        return new(engineers,recipes,thresholds,families,policy,specials,progressPercent,rewards);
    }
    /// <summary>
    /// A grade continues its predecessor's ranges. EVIDENCE (the 20261102 pack's 190 captured recipes): for every captured convert pair
    /// (grade N-1 -> N of one blueprint) a modifier that is ranged at N-1 is ranged at N and starts where N-1 ends (min(N) = max(N-1),
    /// 174/174; "min" and "max" are the values at progress 0 and 1, not the numeric bounds), and no captured grade fixes a modifier
    /// its predecessor ranged (0/174). Derived recipes (community "captured-template" and "table" modifiers) break that rule: 41 of 637
    /// fix such a modifier (min = max), e.g. ShieldBooster_Resistive grade 2..5, and an all-fixed grade gives the same blueprint on every
    /// roll, which the client never confirms (the workshop spinner hangs; see ENGINEERING.md "Unchanged rolls").
    /// POLICY: in grade order, a fixed modifier whose every same-name predecessor grade (convert source, same blueprint name, level - 1)
    /// ranges it to one common end gets min := that end, in both the craft maths and the served recipe document. Captured recipes
    /// never match, so they stay byte-identical.
    /// </summary>
    private static void ContinueFixedGrades(Dictionary<uint,EngineeringRecipe> recipes)
    {
        var sources=recipes.Values.SelectMany(recipe=>recipe.Convert.Select(next=>(Next:next,Source:recipe.Id)))
            .GroupBy(pair=>pair.Next).ToDictionary(group=>group.Key,group=>group.Select(pair=>pair.Source).Distinct().ToArray());
        foreach(var id in recipes.Values.OrderBy(recipe=>recipe.Level).ThenBy(recipe=>recipe.Id).Select(recipe=>recipe.Id).ToArray())
        {
            var recipe=recipes[id];
            if(!sources.TryGetValue(id,out var before))continue;
            // Predecessors as already continued (grade order), so a chain of fixed grades continues grade by grade.
            var previous=before.Select(source=>recipes[source]).Where(source=>source.Level+1==recipe.Level&&source.Name==recipe.Name).ToArray();
            if(previous.Length==0)continue;
            var starts=new Dictionary<string,double>(StringComparer.Ordinal);
            var modifiers=recipe.Modifiers.Select(range=>
            {
                if(range.Min!=range.Max)return range;
                var ends=previous.Select(source=>source.Modifiers.FirstOrDefault(value=>value.Name==range.Name)).ToArray();
                if(ends.Any(end=>end is null||end.Min==end.Max))return range;
                var start=ends[0]!.Max;
                if(ends.Any(end=>end!.Max!=start)||start==range.Max)return range;
                starts[range.Name]=start;
                return range with{Min=start};
            }).ToArray();
            if(starts.Count==0)continue;
            var document=JsonNode.Parse(recipe.Document.GetRawText())!.AsObject();
            var served=document["modifiers"]!.AsObject();
            foreach(var (name,start) in starts)served[name]!["min"]=start;
            using var parsed=JsonDocument.Parse(document.ToJsonString());
            recipes[id]=recipe with{Modifiers=modifiers,Document=parsed.RootElement.Clone()};
        }
    }
    private const int MaximumSpecials=1024;
    /// <summary>
    /// Optional member specials {progressPercent, reputationThresholds{"1".."5"}, reputationRewards{"1".."n"}, recipes[]}: the global
    /// GET crafting/specials document (built outside Git by extract_engineering_recipes.py). reputationThresholds must equal
    /// rankThresholds; rewards are exact hundredths in 0..100 for consecutive grades from 1, positive for grades 1..4 (at most 5). Each recipes row needs a string
    /// special (unique case-insensitively), microresource ingredients {type,id,qty,name} (qty 0 is read as 1, as the client does) and a
    /// string array tag.
    /// </summary>
    private static (IReadOnlyList<EngineeringSpecial>,double?,IReadOnlyList<long>) ParseSpecials(JsonElement root,IReadOnlyList<double> thresholds)
    {
        IReadOnlyList<long> rewards=NativeEngineeringServices.ReputationPerCraft.Take(4).ToArray();
        if(!root.TryGetProperty("specials",out var specials)||specials.ValueKind==JsonValueKind.Null)return ([],null,rewards);
        if(specials.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Engineering specials is not an object.");
        double? percent=null;
        if(specials.TryGetProperty("progressPercent",out var p)&&p.ValueKind!=JsonValueKind.Null)
            percent=p.GetDouble() is var value&&double.IsFinite(value)&&value is >=0 and <=100?value:throw new InvalidDataException("Engineering specials progressPercent is invalid.");
        if(specials.TryGetProperty("reputationThresholds",out var t)&&t.ValueKind!=JsonValueKind.Null)
        {
            var table=Grades(t,"reputationThresholds");
            if(table.Length!=5||table.Zip(thresholds).Any(pair=>Math.Round(pair.First*100)!=Math.Round(pair.Second*100)))
                throw new InvalidDataException("Engineering specials reputationThresholds differ from rankThresholds.");
        }
        if(specials.TryGetProperty("reputationRewards",out var r)&&r.ValueKind!=JsonValueKind.Null)
        {
            rewards=Grades(r,"reputationRewards").Select(value=>Math.Round(value*100) is var hundredths&&Math.Abs(hundredths-value*100)<1e-6&&hundredths is >=0 and <=10_000
                ?(long)hundredths:throw new InvalidDataException("Engineering specials reputationRewards must be hundredths in 0..100.")).ToArray();
            // The official table covers grades 1..4; a shorter or all-zero table would leave ranks unreachable.
            if(rewards.Count<4||rewards.Take(4).Any(value=>value<=0))throw new InvalidDataException("Engineering specials reputationRewards must reward grades 1..4.");
        }
        var list=new List<EngineeringSpecial>();
        if(specials.TryGetProperty("recipes",out var rows)&&rows.ValueKind!=JsonValueKind.Null)
        {
            if(rows.ValueKind!=JsonValueKind.Array||rows.GetArrayLength()>MaximumSpecials)throw new InvalidDataException("Engineering specials recipes is not a bounded array.");
            foreach(var row in rows.EnumerateArray())
            {
                var name=Name(row,"special");
                var ingredients=Array(row,"ingredients").Select(entry=>new EngineeringSpecialIngredient(Id(entry.GetProperty("id")),
                    entry.GetProperty("qty").GetInt32() is var qty and >=0 and <=1000?Math.Max(1,qty):throw new InvalidDataException("Engineering special quantity is invalid."),
                    entry.GetProperty("type").GetString()=="microresource"?Name(entry,"name"):throw new InvalidDataException("Engineering special ingredient type is unsupported."))).ToArray();
                if(ingredients.Select(entry=>entry.Id).Distinct().Count()!=ingredients.Length)throw new InvalidDataException("Engineering special repeats a material.");
                var tagList=Array(row,"tag").Select(entry=>Text(entry.GetString()??"")).ToArray();
                if(list.Any(value=>value.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("Engineering special is listed twice.");
                list.Add(new(name,ingredients,tagList,row.Clone()));
            }
        }
        return (list,percent,rewards);
    }
    /// <summary>A grade-keyed map "1".."n" (consecutive from 1, at most 5) of finite nonnegative numbers, in grade order.</summary>
    private static double[] Grades(JsonElement map,string name)
    {
        if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException($"Engineering specials {name} is not an object.");
        var members=map.EnumerateObject().OrderBy(member=>member.Name,StringComparer.Ordinal).ToArray();
        if(members.Length is 0 or >5||!members.Select(member=>member.Name).SequenceEqual(Enumerable.Range(1,members.Length).Select(grade=>grade.ToString(CultureInfo.InvariantCulture))))
            throw new InvalidDataException($"Engineering specials {name} must be keyed 1..n.");
        return members.Select(member=>member.Value.GetDouble() is var value&&double.IsFinite(value)&&value>=0
            ?value:throw new InvalidDataException($"Engineering specials {name} has an invalid value.")).ToArray();
    }
    /// <summary>POLICY X-157 (maintainer, coins to credits; EDO_ENGINEER_PRICING=credits): one merc coin of a recipe price is charged as exactly 1,000,000 credits.</summary>
    internal const long CreditsPerMercCoin=1_000_000;
    /// <summary>The client's recipe price members (reader 124EC70: credits -> +30, MercCoins -> +34), matched case-insensitively like its getter.</summary>
    internal static bool IsPriceMember(string name)=>name.Equals("credits",StringComparison.OrdinalIgnoreCase)||name.Equals("mercCoins",StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// Captured credits plus the converted coin component, in wide arithmetic. The client reads recipe prices as U32
    /// (4C0FE30: a larger value silently becomes 0), so a price above U32 is refused at load instead of wrapping, clamping or vanishing.
    /// </summary>
    internal static uint CreditPrice(uint credits,uint coins)
    {
        var total=credits+(long)coins*CreditsPerMercCoin;
        return total<=uint.MaxValue?(uint)total:throw new InvalidDataException("Engineering recipe credit price exceeds the client's U32 price field.");
    }
    /// <summary>
    /// A recipe price member (any casing, at most one): absent or null is 0; otherwise a plain nonnegative decimal integer within U32.
    /// Exponent, fraction and sign forms are refused (the native getter reads an integer-prefix lane, so they would not mean their value).
    /// </summary>
    private static uint Price(JsonElement value,string name)
    {
        var members=value.EnumerateObject().Where(member=>member.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(members.Length>1)throw new InvalidDataException($"Engineering recipe repeats its {name} price.");
        if(members.Length==0||members[0].Value.ValueKind==JsonValueKind.Null)return 0;
        var token=members[0].Value;
        var text=token.ValueKind==JsonValueKind.Number?token.GetRawText():"";
        if(text.Length is 0 or >10||!text.All(char.IsAsciiDigit)||text.Length>1&&text[0]=='0'||!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var price))
            throw new InvalidDataException($"Engineering recipe {name} price must be a plain integer within U32.");
        return price;
    }
    private static IEnumerable<JsonProperty> Members(JsonElement value,string name,int maximum)
    {
        if(!value.TryGetProperty(name,out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException($"Engineering member {name} is not an object.");
        var members=map.EnumerateObject().ToArray();
        if(members.Length>maximum)throw new InvalidDataException($"Engineering member {name} exceeds its bound.");
        if(members.Select(member=>member.Name).Distinct(StringComparer.Ordinal).Count()!=members.Length)throw new InvalidDataException($"Engineering member {name} has duplicate keys.");
        return members;
    }
    private static JsonElement[] Array(JsonElement value,string name)
    {
        var list=value.GetProperty(name);
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumList)throw new InvalidDataException($"Engineering member {name} is not a bounded array.");
        return list.EnumerateArray().ToArray();
    }
    /// <summary>Captured ids are numbers or decimal strings (ingredient ids use both).</summary>
    private static uint Id(JsonElement value)=>value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetUInt32(out var id)&&id!=0=>id,
        JsonValueKind.String=>Id(value.GetString()!),
        _=>throw new InvalidDataException("Engineering id is invalid.")
    };
    private static uint Id(string text)=>uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:throw new InvalidDataException("Engineering id is invalid.");
    private static double Finite(JsonElement value)=>value.GetDouble() is var number&&double.IsFinite(number)&&Math.Abs(number)<=1e6?number:throw new InvalidDataException("Engineering modifier bound is invalid.");
    private static string Name(JsonElement value,string name)=>Text(value.GetProperty(name).GetString()??"");
    private static string Text(string text)=>text.Length is >0 and <=MaximumName&&!text.Any(char.IsControl)?text:throw new InvalidDataException("Engineering name is invalid.");
}

/// <summary>
/// Lazily loads <see cref="NativeEngineeringCatalogue"/> from EDO_ENGINEERING_RECIPES. A missing or invalid file is logged and
/// retried after 30 s; meanwhile engineer documents are a documented gap (404) and crafts are refused (409). Recipes are never invented.
/// </summary>
internal sealed class NativeEngineeringSource
{
    internal const string Variable="EDO_ENGINEERING_RECIPES";
    internal const long RetryMilliseconds=30_000;
    internal static readonly NativeEngineeringSource None=new((string?)null);
    private readonly object gate=new();
    private readonly string? path;
    private readonly Func<long> clock;
    private long nextAttempt=long.MinValue;
    private NativeEngineeringCatalogue? loaded;
    internal NativeEngineeringSource(string? path,Func<long>? clock=null)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    internal NativeEngineeringSource(NativeEngineeringCatalogue catalogue):this((string?)null){loaded=catalogue;}
    internal static NativeEngineeringSource FromEnvironment()=>new(Environment.GetEnvironmentVariable(Variable));
    /// <summary>A catalogue was supplied (a path or a loaded catalogue); <see cref="Get"/> may still be null while it fails to load.</summary>
    internal bool Configured=>path is not null||loaded is not null;
    internal NativeEngineeringCatalogue? Get()
    {
        lock(gate)
        {
            if(loaded is not null||path is null)return loaded;
            var now=clock();
            if(now<nextAttempt)return null;
            // EDO_ENGINEERING_PACK (off when unset): custom blueprints merged here, so every route reads them; a bad pack leaves the base catalogue.
            try{loaded=NativeEngineeringPack.FromConfiguration(NativeEngineeringCatalogue.Load(path),Environment.GetEnvironmentVariable(NativeEngineeringPack.Variable),
                Environment.GetEnvironmentVariable(NativeEngineeringPack.NamesVariable));}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                nextAttempt=now+RetryMilliseconds;
                OfflineDiagnostics.Current?.Write("warning","engineering","recipes.unavailable","Local engineering recipe file is invalid; crafts are refused.",exception:error);
            }
            return loaded;
        }
    }
}
