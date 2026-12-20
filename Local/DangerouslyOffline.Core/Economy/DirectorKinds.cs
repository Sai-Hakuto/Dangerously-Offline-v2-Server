using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>Event size tiers (docs/EVENT-DIRECTOR-SPEC.md 2.1), set by the severity draw.</summary>
public enum DirectorTier{Minor,Notable,Major,Crisis}
/// <summary>The force curves of 2.2.</summary>
public enum DirectorShape{Spike,Step,Ramp,Double}
/// <summary>What an event touches: one station, every station of the system, or the system plus its neighbours (4.1).</summary>
public enum DirectorScope{Market,System,Region}
/// <summary>The market rows an effect may pick: goods the station only buys, goods it sells, or either.</summary>
public enum DirectorGoodsFrom{Buys,Sells,Any}
/// <summary>What a twist does to a running stored event (spec S8, 3.4).</summary>
public enum DirectorTwistKind{Escalate,Reverse,Spread,Resolve,Aftershock}
/// <summary>One row of a kind's twist table (spec 2.3): its outcome, the chance of that outcome, and for an escalation the kind it becomes (empty: the same kind, harder).</summary>
public sealed record DirectorTwist(DirectorTwistKind Kind,double Chance,string Into="");

/// <summary>
/// One market effect of a kind. The coefficients multiply the force F: supply ×(1 + Supply·F), demand ×(1 + Demand·F), prices ×(1 + Buy·F) and
/// ×(1 + Sell·F). <see cref="Count"/> goods are picked (0 = every matching row). <see cref="Need"/> is data for the event missions (phase 5).
/// </summary>
public sealed record DirectorEffect(DirectorGoodsFrom From,IReadOnlyList<string> Categories,IReadOnlyList<string> Symbols,int CountMin,int CountMax,
    double Supply,double Demand,double Buy,double Sell,double Need);
/// <summary>Preconditions read from the digest row of a system (pure inputs only).</summary>
public sealed record DirectorPrecondition(long Population,IReadOnlyList<string> Security,IReadOnlyList<string> Economies,IReadOnlyList<string> AbsentEconomies,DirectorTier MinTier);
/// <summary>One row of the event-kind table (<c>Local/data/director-kinds.json</c>). All values are POLICY (spec 2.3).</summary>
public sealed record DirectorKind(string Id,string Title,string Story,double Weight,DirectorScope Scope,DirectorPrecondition Pre,IReadOnlyDictionary<DirectorShape,double> Shapes,
    double HalfLifeHours,double RampHours,int DurationDaysMin,int DurationDaysMax,IReadOnlyList<DirectorEffect> Effects,double BlackMarket,string State,DirectorTier StateMinTier,
    double RumourChance,IReadOnlyList<string> Missions,string Goal)
{
    /// <summary>Twist outcomes of the stored layer (phase 4). Empty: this kind never twists.</summary>
    public IReadOnlyList<DirectorTwist> Twists{get;init;}=[];
    /// <summary>Spike and double are sudden; ramp is not; step is. The share of sudden onsets of this kind (S4).</summary>
    public double SuddenShare{get{var total=Shapes.Values.Sum();return total<=0?0:(total-Shapes.GetValueOrDefault(DirectorShape.Ramp))/total;}}
}

/// <summary>
/// The event-kind table: data, no logic (spec section 9). The embedded file is parsed once and validated: the owner's list of states an event may set
/// (decision 8) is enforced here, so a bad table cannot reach a faction.
/// </summary>
public sealed class DirectorKindTable
{
    public const string Format="edo-director-kinds/1",Resource="director-kinds.json";
    /// <summary>Owner decision 8 (2026-11-08): the only faction states an event may set. Natural Disaster only at crisis tier. Never wars, influence or sliders.</summary>
    public static readonly IReadOnlySet<string> AllowedStates=new HashSet<string>(StringComparer.Ordinal){"pirateattack","outbreak","infrastructurefailure","publicholiday","naturaldisaster"};
    public const string CrisisOnlyState="naturaldisaster";
    /// <summary>The cooldown, concurrency and budget back-scan bound (hours): every duration of the table fits inside it.</summary>
    public const int MaxDurationHours=336;
    private static readonly Lazy<DirectorKindTable> bundled=new(LoadBundled);
    public static DirectorKindTable Bundled=>bundled.Value;
    public IReadOnlyList<DirectorKind> Kinds{get;}
    private readonly Dictionary<string,DirectorKind> byId;
    private readonly Dictionary<string,DirectorKind> reversed;
    private DirectorKindTable(IReadOnlyList<DirectorKind> kinds)
    {
        Kinds=kinds;byId=kinds.ToDictionary(kind=>kind.Id,StringComparer.Ordinal);
        reversed=kinds.ToDictionary(kind=>kind.Id,Reverse,StringComparer.Ordinal);
    }
    public DirectorKind? Find(string id)=>byId.GetValueOrDefault(id);
    /// <summary>The kind a reverse twist turns this one into (spec S8: a shortage becomes a glut of the same goods, a glut becomes a shortage; POLICY coefficients inside the parser's ranges).</summary>
    public DirectorKind? Reversed(string id)=>reversed.GetValueOrDefault(id);
    private const double ReverseLimit=0.7,ReversePriceDown=0.3,ReverseBuyUp=0.4,ReverseSellUp=0.6;
    private static DirectorKind Reverse(DirectorKind kind)
    {
        var glut=kind.Story.StartsWith("glut",StringComparison.Ordinal);
        var effects=kind.Effects.Select(effect=>effect with{Supply=Math.Clamp(-effect.Supply,-ReverseLimit,2),Demand=Math.Clamp(-effect.Demand,-ReverseLimit,2),
            Buy=glut?ReverseBuyUp:-ReversePriceDown,Sell=glut?ReverseSellUp:-ReversePriceDown}).ToArray();
        return kind with{Effects=effects,Story=glut?"shortage.onset":"glut.onset"};
    }

    /// <summary>True when the owner's decision 8 lets this kind set this state at this tier (also re-checked where the state is applied).</summary>
    public static bool MaySetState(string state,DirectorTier stateMinTier,DirectorTier tier)=>
        AllowedStates.Contains(state)&&tier>=stateMinTier&&(state!=CrisisOnlyState||tier==DirectorTier.Crisis);

    private static readonly IReadOnlyDictionary<string,DirectorTier> tiers=new Dictionary<string,DirectorTier>(StringComparer.Ordinal)
        {["minor"]=DirectorTier.Minor,["notable"]=DirectorTier.Notable,["major"]=DirectorTier.Major,["crisis"]=DirectorTier.Crisis};
    private static readonly IReadOnlyDictionary<string,DirectorShape> shapes=new Dictionary<string,DirectorShape>(StringComparer.Ordinal)
        {["spike"]=DirectorShape.Spike,["step"]=DirectorShape.Step,["ramp"]=DirectorShape.Ramp,["double"]=DirectorShape.Double};
    public static DirectorTier? ParseTier(string word)=>tiers.TryGetValue(word,out var tier)?tier:null;
    public static DirectorShape? ParseShape(string word)=>shapes.TryGetValue(word,out var shape)?shape:null;

    /// <summary>Parses a table (format <see cref="Format"/>); throws InvalidDataException for anything outside the rules (written and read by hand for NativeAOT).</summary>
    public static DirectorKindTable Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=16,AllowTrailingCommas=false,CommentHandling=JsonCommentHandling.Disallow});
            using var document=JsonDocument.ParseValue(ref reader);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format)throw new InvalidDataException("Director kinds have another format.");
            var kinds=root.GetProperty("kinds").EnumerateArray().Select(ParseKind).ToArray();
            if(kinds.Length==0||kinds.Select(kind=>kind.Id).Distinct(StringComparer.Ordinal).Count()!=kinds.Length)throw new InvalidDataException("Director kinds are empty or repeated.");
            var known=kinds.Select(kind=>kind.Id).ToHashSet(StringComparer.Ordinal);
            if(kinds.SelectMany(kind=>kind.Twists).Any(twist=>twist.Into.Length>0&&!known.Contains(twist.Into)))throw new InvalidDataException("A director twist escalates into an unknown kind.");
            return new(kinds);
        }
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {throw new InvalidDataException("Director kinds are malformed.",error);}
    }
    private static IReadOnlyList<string> Words(JsonElement item,string name,bool normalized=false)=>item.TryGetProperty(name,out var list)
        ?list.EnumerateArray().Select(value=>{var text=value.GetString()??throw new InvalidDataException("A director word is not a string.");return normalized?MarketModel.NormalizeCategory(text):text;}).ToArray():[];
    private static double Number(JsonElement item,string name,double fallback=0)=>item.TryGetProperty(name,out var value)?value.GetDouble():fallback;
    private static string Text(JsonElement item,string name,string fallback="")=>item.TryGetProperty(name,out var value)?value.GetString()??fallback:fallback;
    private static (int Min,int Max) Range(JsonElement item,string name)
    {
        var range=item.GetProperty(name);
        if(range.GetArrayLength()!=2)throw new InvalidDataException("A director range is not [min, max].");
        return (range[0].GetInt32(),range[1].GetInt32());
    }
    private static DirectorKind ParseKind(JsonElement item)
    {
        var id=item.GetProperty("id").GetString()??"";
        var pre=item.GetProperty("pre");
        var minTier=ParseTier(Text(pre,"minTier","minor"))??throw new InvalidDataException("Director kind "+id+" has an unknown tier.");
        var condition=new DirectorPrecondition((long)Number(pre,"population"),Words(pre,"security"),Words(pre,"economies"),Words(pre,"absentEconomies"),minTier);
        var scope=Text(item,"scope") switch{"market"=>DirectorScope.Market,"system"=>DirectorScope.System,"region"=>DirectorScope.Region,_=>throw new InvalidDataException("Director kind "+id+" has an unknown scope.")};
        var curve=new Dictionary<DirectorShape,double>();
        foreach(var entry in item.GetProperty("shapes").EnumerateObject())
            curve[ParseShape(entry.Name)??throw new InvalidDataException("Director kind "+id+" has an unknown shape.")]=entry.Value.GetDouble();
        var (from,to)=Range(item,"duration");
        var effects=item.GetProperty("effects").EnumerateArray().Select(ParseEffect).ToArray();
        var state=Text(item,"state");
        var stateMin=ParseTier(Text(item,"stateMinTier","minor"))??throw new InvalidDataException("Director kind "+id+" has an unknown state tier.");
        var kind=new DirectorKind(id,Text(item,"title",id),Text(item,"story"),Number(item,"weight",1),scope,condition,curve,Number(item,"halfLife",24),Number(item,"ramp",12),from,to,effects,
            Number(item,"blackMarket"),state,stateMin,Number(item,"rumour"),Words(item,"missions"),Text(item,"goal")){Twists=ParseTwists(item,id)};
        if(id.Length==0||kind.Story.Length==0||!double.IsFinite(kind.Weight)||kind.Weight<=0||curve.Count==0||curve.Values.Any(value=>!double.IsFinite(value)||value<0)||curve.Values.Sum()<=0
            ||from<1||to<from||to*24+2>MaxDurationHours||kind.HalfLifeHours<=0||kind.RampHours<=0||kind.RumourChance is <0 or >1||kind.BlackMarket is <0 or >1.5
            ||(effects.Length==0&&kind.BlackMarket==0))
            throw new InvalidDataException("Director kind "+id+" has out-of-range values.");
        if(state.Length>0&&(!AllowedStates.Contains(state)||state==CrisisOnlyState&&stateMin!=DirectorTier.Crisis))
            throw new InvalidDataException("Director kind "+id+" sets a state outside the owner's list.");
        return kind;
    }
    private static DirectorTwist[] ParseTwists(JsonElement item,string id)
    {
        if(!item.TryGetProperty("twists",out var list))return [];
        var twists=list.EnumerateArray().Select(row=>new DirectorTwist(Text(row,"kind") switch{"escalate"=>DirectorTwistKind.Escalate,"reverse"=>DirectorTwistKind.Reverse,"spread"=>DirectorTwistKind.Spread,"resolve"=>DirectorTwistKind.Resolve,
            "aftershock"=>DirectorTwistKind.Aftershock,_=>throw new InvalidDataException("Director kind "+id+" has an unknown twist.")},Number(row,"chance"),Text(row,"into"))).ToArray();
        if(twists.Any(twist=>!double.IsFinite(twist.Chance)||twist.Chance<=0||twist.Chance>1)||twists.Sum(twist=>twist.Chance)>1)throw new InvalidDataException("Director kind "+id+" has out-of-range twists.");
        return twists;
    }
    private static DirectorEffect ParseEffect(JsonElement item)
    {
        var from=Text(item,"from") switch{"buys"=>DirectorGoodsFrom.Buys,"sells"=>DirectorGoodsFrom.Sells,"any"=>DirectorGoodsFrom.Any,_=>throw new InvalidDataException("A director effect has an unknown source.")};
        var (min,max)=Range(item,"count");
        var (buy,sell)=Text(item,"side") switch{"shortage"=>(0.4,0.6),"glut"=>(-0.3,0.0),"none"=>(0.0,0.0),_=>throw new InvalidDataException("A director effect has an unknown side.")};
        var effect=new DirectorEffect(from,Words(item,"categories",normalized:true),Words(item,"symbols"),min,max,Number(item,"supply"),Number(item,"demand"),Number(item,"buy",buy),Number(item,"sell",sell),Number(item,"need",1));
        if(min<0||max<min||effect.Supply is <-0.95 or >5||effect.Demand is <-0.95 or >5||effect.Buy is <-0.9 or >3||effect.Sell is <-0.9 or >3||effect.Need<1)
            throw new InvalidDataException("A director effect has out-of-range values.");
        return effect;
    }
    private static DirectorKindTable LoadBundled()
    {
        var assembly=typeof(DirectorKindTable).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+Resource,StringComparison.Ordinal))
            ??throw new InvalidDataException("The director kind table is not embedded.");
        using var stream=assembly.GetManifestResourceStream(name)!;using var memory=new MemoryStream();stream.CopyTo(memory);
        return Parse(memory.ToArray());
    }
}
