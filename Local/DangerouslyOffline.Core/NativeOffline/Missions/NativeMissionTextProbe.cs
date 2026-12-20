using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID, mission text probe (EDO_MISSION_TEXT_PROBE, default off; docs/MISSION-TEXT-CONTROL.md section 9; testing_tools/mission-text-probe/).
/// The value is the path of an <c>edo-mission-text-probe/1</c> JSON file. While the mission test mode (<see cref="NativeMissionTestMode"/>) is on,
/// each new board offer whose family and per-board index match a rule gets that rule's text overrides, resolved once for the board request's language
/// (RPC80 <c>Language</c>) and stored on the offer (<see cref="NativeMissionOffer.TextProbe"/>), so RPC81, RPC84 s1 and RPC79 serve the same bytes.
/// <para>What a rule can change: values of the family's own variables (free text, an {en, ru} pair or a client key), extra board rows of type 40 (tip)
/// or 41 (warning), the board template name (RPC81/82 only; accepted missions keep the family's name), and, for the assassination families, the panel
/// description key, the state-4 inbox key and the target faction text of the spawn records.</para>
/// <para>HARD RULE: the probe never writes an offer field other than <see cref="NativeMissionOffer.TextProbe"/>. TargetTag (merc coins, claim prefix),
/// faction/market/system ids, seeds, rewards and objectives' numbers are untouched; navigation rows (types 22/23 and the like) cannot be added.</para>
/// <para>An unreadable file, invalid JSON, an unknown member, an unknown family or an invalid value rejects the whole file: one logged warning, no effect.</para>
/// </summary>
internal sealed class NativeMissionTextProbe
{
    internal const string Variable="EDO_MISSION_TEXT_PROBE";
    internal const string Format="edo-mission-text-probe/1";
    internal const int MaximumFileBytes=256*1024,MaximumRules=64,MaximumVariables=32,MaximumParams=8;
    internal static readonly IReadOnlySet<byte> ParamTypes=new HashSet<byte>{40,41};

    private readonly IReadOnlyList<Rule> rules;
    private NativeMissionTextProbe(IReadOnlyList<Rule> rules){this.rules=rules;}
    internal int Count=>rules.Count;

    /// <summary>One text choice: a client key (<see cref="Key"/>) or a literal per language (at least one of <see cref="En"/>, <see cref="Ru"/>).</summary>
    internal sealed record Text(string? Key,string? En,string? Ru)
    {
        /// <summary>The literal for <paramref name="language"/> ("en"/"ru"); the other language when this one is absent (deliberate: test T13).</summary>
        internal string Literal(string language)=>(language=="ru"?Ru??En:En??Ru)!;
    }
    internal sealed record Rule(string Family,int? Index,IReadOnlyList<(string Name,Text Value)> Variables,IReadOnlyList<(byte Type,Text Value)> Params,
        string? Template,Text? PanelDescription,Text? InboxKey,Text? SpawnFactionText);

    // ---------------------------------------------------------------- environment
    private static readonly Lazy<NativeMissionTextProbe?> environment=new(()=>FromPath(Environment.GetEnvironmentVariable(Variable)));
    private static readonly AsyncLocal<Holder?> scoped=new();
    private sealed record Holder(NativeMissionTextProbe? Probe);
    /// <summary>The probe in force: a test scope's (<see cref="Use"/>), else the environment's (read once per process).</summary>
    internal static NativeMissionTextProbe? Current=>scoped.Value is {} holder?holder.Probe:environment.Value;
    /// <summary>Tests: <paramref name="probe"/> is <see cref="Current"/> for this async flow until the scope is disposed.</summary>
    internal static IDisposable Use(NativeMissionTextProbe? probe){var previous=scoped.Value;scoped.Value=new(probe);return new Scope(previous);}
    private sealed class Scope(Holder? previous):IDisposable{public void Dispose()=>scoped.Value=previous;}

    internal static NativeMissionTextProbe? FromPath(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        string json;
        try
        {
            var info=new FileInfo(path);
            if(!info.Exists||info.Length>MaximumFileBytes)return Invalid(info.Exists?"file too large":"file not found");
            json=File.ReadAllText(path);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return Invalid("file unreadable");}
        var probe=Parse(json,out var reason);
        if(probe is null)return Invalid(reason);
        OfflineDiagnostics.Current?.Write("warning","missions","textprobe.on",
            "Mission text probe is on (owner test aid): matching new offers get text overrides while the mission test mode is on.",
            new Dictionary<string,string?>{["rules"]=probe.Count.ToString(CultureInfo.InvariantCulture)});
        return probe;
    }
    private static NativeMissionTextProbe? Invalid(string reason)
    {
        OfflineDiagnostics.Current?.Write("warning","missions","textprobe.invalid","The mission text probe file was rejected; the probe has no effect.",
            new Dictionary<string,string?>{["variable"]=Variable,["reason"]=reason});
        return null;
    }

    // ---------------------------------------------------------------- parsing (strict: any problem rejects the file)
    internal static NativeMissionTextProbe? Parse(string json,out string reason)
    {
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Disallow,AllowTrailingCommas=false,MaxDepth=8});
            var root=document.RootElement;
            Object(root,"root","format","offers");
            if(root.GetProperty("format").ValueKind!=JsonValueKind.String||root.GetProperty("format").GetString()!=Format)throw new FormatException("format must be "+Format);
            var offers=root.GetProperty("offers");
            if(offers.ValueKind!=JsonValueKind.Array||offers.GetArrayLength() is 0 or >MaximumRules)throw new FormatException("offers must list 1.."+MaximumRules+" rules");
            var rules=new List<Rule>();
            foreach(var item in offers.EnumerateArray())rules.Add(ParseRule(item));
            reason="";
            return new(rules);
        }
        catch(Exception error)when(error is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            reason=error is KeyNotFoundException?"a required member is missing":error.Message;
            return null;
        }
    }
    private static Rule ParseRule(JsonElement item)
    {
        Object(item,"offer","family","index","variables","extraParams","template","panelDescription","inboxKey","spawnFactionText");
        var familyKey=item.TryGetProperty("family",out var f)&&f.ValueKind==JsonValueKind.String?f.GetString()!:throw new FormatException("offer.family is required");
        if(NativeMissionFamilies.Find(familyKey) is null)throw new FormatException("unknown family "+familyKey);
        int? index=null;
        if(item.TryGetProperty("index",out var i))index=i.ValueKind==JsonValueKind.Number&&i.TryGetInt32(out var n)&&n is >=0 and <1000?n:throw new FormatException("offer.index must be 0..999");
        var variables=new List<(string,Text)>();
        if(item.TryGetProperty("variables",out var v))
        {
            if(v.ValueKind!=JsonValueKind.Object)throw new FormatException("variables must be an object");
            foreach(var property in v.EnumerateObject())
            {
                if(!NativeMissionText.IsVariableName(property.Name))throw new FormatException("invalid variable name");
                if(variables.Any(value=>value.Item1.Equals(property.Name,StringComparison.OrdinalIgnoreCase)))throw new FormatException("duplicate variable "+property.Name);
                variables.Add((property.Name,ParseText(property.Value,"variables."+property.Name,keyAllowed:true)));
            }
            if(variables.Count>MaximumVariables)throw new FormatException("too many variables");
        }
        var parameters=new List<(byte,Text)>();
        if(item.TryGetProperty("extraParams",out var p))
        {
            if(p.ValueKind!=JsonValueKind.Array||p.GetArrayLength()>MaximumParams)throw new FormatException("extraParams must list at most "+MaximumParams+" rows");
            foreach(var row in p.EnumerateArray())
            {
                Object(row,"extraParams row","type","value");
                var type=row.GetProperty("type").ValueKind==JsonValueKind.Number&&row.GetProperty("type").TryGetByte(out var t)&&ParamTypes.Contains(t)
                    ?t:throw new FormatException("extraParams type must be 40 (tip) or 41 (warning)");
                parameters.Add((type,ParseText(row.GetProperty("value"),"extraParams.value",keyAllowed:true)));
            }
        }
        string? template=null;
        if(item.TryGetProperty("template",out var tp))
            template=tp.ValueKind==JsonValueKind.String&&tp.GetString() is {} name&&NativeMissionText.IsKey(name)&&name.StartsWith("Mission_",StringComparison.Ordinal)
                ?name:throw new FormatException("template must be a Mission_ key name");
        Text? Optional(string member,bool keyAllowed)=>item.TryGetProperty(member,out var value)?ParseText(value,member,keyAllowed):null;
        var rule=new Rule(familyKey,index,variables,parameters,template,Optional("panelDescription",true),Optional("inboxKey",true),Optional("spawnFactionText",false));
        if(rule.Variables.Count==0&&rule.Params.Count==0&&rule.Template is null&&rule.PanelDescription is null&&rule.InboxKey is null&&rule.SpawnFactionText is null)
            throw new FormatException("an offer rule changes nothing");
        return rule;
    }
    /// <summary>A text choice: a string (one literal for both languages), {"key": name} or {"en": …, "ru": …}. Literals must survive
    /// <see cref="NativeMissionText.Free"/> non-empty (they are stored cleaned).</summary>
    private static Text ParseText(JsonElement value,string where,bool keyAllowed)
    {
        if(value.ValueKind==JsonValueKind.String)return new(null,Literal(value,where),Literal(value,where));
        Object(value,where,"key","en","ru");
        if(value.TryGetProperty("key",out var key))
        {
            if(!keyAllowed)throw new FormatException(where+" takes text only");
            if(value.EnumerateObject().Count()!=1)throw new FormatException(where+": key and text cannot be combined");
            return key.ValueKind==JsonValueKind.String&&NativeMissionText.IsKey(key.GetString())?new(key.GetString(),null,null):throw new FormatException(where+".key is not a key name");
        }
        string? en=value.TryGetProperty("en",out var e)?Literal(e,where+".en"):null;
        string? ru=value.TryGetProperty("ru",out var r)?Literal(r,where+".ru"):null;
        return en is null&&ru is null?throw new FormatException(where+" needs en or ru"):new(null,en,ru);
    }
    private static string Literal(JsonElement value,string where)
    {
        var text=value.ValueKind==JsonValueKind.String?NativeMissionText.Free(value.GetString()):throw new FormatException(where+" must be a string");
        return text.Length>0?text:throw new FormatException(where+" is empty after cleaning");
    }
    private static void Object(JsonElement element,string where,params string[] allowed)
    {
        if(element.ValueKind!=JsonValueKind.Object)throw new FormatException(where+" must be an object");
        foreach(var property in element.EnumerateObject())
            if(!allowed.Contains(property.Name,StringComparer.Ordinal))throw new FormatException("unknown member "+where+"."+property.Name);
    }

    // ---------------------------------------------------------------- placement (Generate.Place, test mode only)
    /// <summary>
    /// The override of one new offer: the first rule of <paramref name="family"/> whose index is absent or equals <paramref name="index"/> (the number of
    /// that family's offers already placed on this board), resolved for <paramref name="language"/>. Variables the family does not emit are dropped (logged):
    /// the probe never adds a variable. Null when no rule matches.
    /// </summary>
    internal NativeMissionTextOverride? Resolve(NativeMissionFamily family,NativeMissionOffer offer,int index,string language)
    {
        var rule=rules.FirstOrDefault(value=>value.Family==family.Key&&(value.Index is null||value.Index==index));
        if(rule is null)return null;
        var emitted=NativeMissionText.Split(family.Variables(offer));
        var result=new NativeMissionTextOverride{Language=language};
        var dropped=new List<string>();
        foreach(var (name,text) in rule.Variables)
        {
            var match=emitted?.FirstOrDefault(entry=>entry.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).Name;
            if(match is null){dropped.Add(name);continue;}
            (result.Variables??=new(StringComparer.Ordinal))[match]=text.Key is {} key?NativeMissionText.KeyToken(key):text.Literal(language);
        }
        if(rule.Params.Count>0)result.Params=rule.Params.Select(row=>new NativeMissionTextParam{Type=row.Type,Value=row.Value.Key??row.Value.Literal(language)}).ToList();
        result.Template=rule.Template;
        result.PanelDescription=rule.PanelDescription is {} panel?panel.Key??panel.Literal(language):null;
        if(rule.InboxKey is {} inbox){result.InboxKey=inbox.Key??inbox.Literal(language);result.InboxTitle=inbox.Key is {} k?k+"_Title":null;}
        result.SpawnFactionText=rule.SpawnFactionText?.Literal(language);
        OfflineDiagnostics.Current?.Write(dropped.Count>0?"warning":"info","missions","textprobe.offer","A mission offer was generated with text-probe overrides.",
            new Dictionary<string,string?>{["family"]=family.Key,["index"]=index.ToString(CultureInfo.InvariantCulture),["language"]=language,
                ["variables"]=string.Join(",",result.Variables?.Keys??Enumerable.Empty<string>()),["dropped"]=string.Join(",",dropped),
                ["rows"]=(result.Params?.Count??0).ToString(CultureInfo.InvariantCulture),["template"]=result.Template,
                ["variablesReadable"]=(emitted is not null).ToString()});
        return result.Empty?null:result;
    }

    // ---------------------------------------------------------------- emission (every value re-checked: a stored override that is not clean is ignored)
    private static bool Clean(string value)=>NativeMissionText.IsFree(value)||NativeMissionText.IsKeyToken(value);
    private static bool CleanField(string value)=>NativeMissionText.IsFree(value)||NativeMissionText.IsKey(value);

    /// <summary>The variables string of <paramref name="offer"/> (RPC81, RPC84 s1, RPC79): the family's, with the stored overrides replacing the values of
    /// the same names (every occurrence). Never adds, removes or reorders an entry.</summary>
    internal static string Variables(NativeMissionFamily family,NativeMissionOffer offer)
    {
        var variables=family.Variables(offer);
        if(offer.TextProbe?.Variables is not {Count:>0} overrides||NativeMissionText.Split(variables) is not {} entries)return variables;
        return NativeMissionText.Join(entries.Select(entry=>overrides.TryGetValue(entry.Name,out var value)&&Clean(value)?(entry.Name,value):entry));
    }
    /// <summary>The board template name of an offer (RPC81/82 Template, Variant, Template2).</summary>
    internal static string Template(NativeMissionFamily family,NativeMissionOffer offer)=>
        offer.TextProbe?.Template is {} name&&NativeMissionText.IsKey(name)&&name.StartsWith("Mission_",StringComparison.Ordinal)?name:family.TemplateFor(offer);
    /// <summary>The board rows of an offer: the family's, then the stored type-40/41 rows (name empty, flag 0, as the captured tips).</summary>
    internal static IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionFamily family,NativeMissionOffer offer)
    {
        var rows=family.OfferParams(offer);
        if(offer.TextProbe?.Params is not {Count:>0} extra)return rows;
        return [..rows,..extra.Where(row=>ParamTypes.Contains(row.Type)&&CleanField(row.Value)).Select(row=>new EdServerMissionParam("",row.Value,row.Type,0))];
    }
    /// <summary>The panel description key (or probe text) of an objective; <paramref name="standard"/> without an override.</summary>
    internal static string PanelDescription(NativeMissionOffer offer,string standard)=>offer.TextProbe?.PanelDescription is {} value&&CleanField(value)?value:standard;
    /// <summary>The inbox body key and title key of an InboxMessage objective.</summary>
    internal static (string Body,string Title) Inbox(NativeMissionOffer offer,string body,string title)=>offer.TextProbe?.InboxKey is {} value&&CleanField(value)
        ?(value,offer.TextProbe.InboxTitle is {} t&&NativeMissionText.IsKey(t)?t:title):(body,title);
    /// <summary>The faction text of the spawn records (TrafficOverride, PlayerEventOverride); the faction id beside it is never changed.</summary>
    internal static string SpawnFactionText(NativeMissionOffer offer,string standard)=>offer.TextProbe?.SpawnFactionText is {} value&&NativeMissionText.IsFree(value)?value:standard;
}

/// <summary>The text overrides stored on one offer by the mission text probe (<see cref="NativeMissionTextProbe"/>), already cleaned and resolved for
/// <see cref="Language"/>. Values: free text (<see cref="NativeMissionText.Free"/>), a key token <c>$Key;</c> (variables) or a bare key name (rows,
/// panel, inbox).</summary>
public sealed class NativeMissionTextOverride
{
    public string Language{get;set;}="en";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public Dictionary<string,string>? Variables{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public List<NativeMissionTextParam>? Params{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? Template{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? PanelDescription{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? InboxKey{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? InboxTitle{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? SpawnFactionText{get;set;}
    [System.Text.Json.Serialization.JsonIgnore]internal bool Empty=>Variables is not {Count:>0}&&Params is not {Count:>0}&&Template is null&&PanelDescription is null
        &&InboxKey is null&&SpawnFactionText is null;
}

/// <summary>One extra board row of the probe: type 40 (tip) or 41 (warning) and its value (a bare key name or free text).</summary>
public sealed class NativeMissionTextParam
{
    public byte Type{get;set;}
    public string Value{get;set;}="";
}
