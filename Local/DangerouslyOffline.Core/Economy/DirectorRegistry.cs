using System.Text.Json;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core.Economy;

// Names and IDs come from the power pack. Priorities and preferred partners are simulation policy.
public sealed record PoliticalLeader(uint Id,ulong Home,string Name,string Bloc,string Method,string Focus,string Partner);
public sealed record DirectorBulletin(string Id,string Trigger,string Match,string Title,string Text,string RussianTitle,string RussianText)
{
    public (string Title,string Text) Render(bool russian,IReadOnlyDictionary<string,string> values)
    {
        string Fill(string template)=>Regex.Replace(template,@"\{([a-z]+)\}",m=>
            values.TryGetValue(m.Groups[1].Value,out var value)&&value.Length>0?value:
                throw new InvalidDataException($"Missing {m.Value} for {Id}."));
        return (Fill(russian?RussianTitle:Title),Fill(russian?RussianText:Text));
    }
}

/// <summary>The shared story graph, leadership profiles and localized reports. No game state or RNG lives here.</summary>
public sealed class DirectorRegistry
{
    public const string Resource="director-registry.json";
    public IReadOnlyList<PoliticalLeader> Leaders{get;}
    public IReadOnlyList<string> People{get;}
    public IReadOnlyList<DirectorBulletin> Events{get;}
    public IReadOnlyDictionary<string,string[]> Links{get;}
    public IReadOnlyDictionary<string,string[]> Pools{get;}
    private readonly Dictionary<string,DirectorBulletin[]> groups;
    private readonly Dictionary<string,DirectorBulletin> byId;
    private readonly Dictionary<string,PoliticalLeader> byName;
    private static readonly Lazy<DirectorRegistry> Default=new(Load);
    public static DirectorRegistry Bundled=>Default.Value;
    public DirectorBulletin? Find(string id)=>byId.GetValueOrDefault(id);
    public PoliticalLeader? Leader(string name)=>byName.GetValueOrDefault(name);
    public DirectorBulletin? Pick(string trigger,string match,ulong sequence)=>
        groups.TryGetValue(trigger+"/"+match,out var entries)?entries[(int)(sequence%(ulong)entries.Length)]:null;
    private static DirectorRegistry Load()
    {
        var assembly=typeof(DirectorRegistry).Assembly;
        var name=assembly.GetManifestResourceNames().Single(n=>n.EndsWith("."+Resource,StringComparison.Ordinal));
        using var stream=assembly.GetManifestResourceStream(name)!;
        using var document=JsonDocument.Parse(stream);
        return new(document.RootElement);
    }
    public static DirectorRegistry Parse(string json)
    {
        using var document=JsonDocument.Parse(json);
        return new(document.RootElement);
    }
    private static string Text(JsonElement row,string name)=>
        row.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(value.GetString())
            ?value.GetString()!:throw new InvalidDataException($"Missing director registry field {name}.");
    private static string[] Strings(JsonElement list)
    {
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()==0)throw new InvalidDataException("Empty registry list.");
        var values=list.EnumerateArray().Select(s=>s.ValueKind==JsonValueKind.String?s.GetString()!:"").ToArray();
        if(values.Any(string.IsNullOrWhiteSpace)||values.Distinct(StringComparer.Ordinal).Count()!=values.Length)
            throw new InvalidDataException("Duplicate or blank registry value.");
        return values;
    }
    private static Dictionary<string,string[]> Graph(JsonElement node,bool pool)
    {
        var result=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var pair in node.EnumerateObject())
        {
            var destinations=Strings(pair.Value);
            if(!result.TryAdd(pair.Name,destinations)||!pool&&(DirectorKindTable.Bundled.Find(pair.Name)==null||destinations.Contains(pair.Name))
                ||destinations.Any(s=>DirectorKindTable.Bundled.Find(s)==null))
                throw new InvalidDataException($"Invalid transition at {pair.Name}.");
        }
        return result;
    }
    private DirectorRegistry(JsonElement root)
    {
        if(Text(root,"format")!="edo-director-registry/1")throw new InvalidDataException("Unknown registry version.");
        People=Strings(root.GetProperty("people"));
        Links=Graph(root.GetProperty("links"),false);Pools=Graph(root.GetProperty("pools"),true);
        if(!new[]{"opening","siege","resupply"}.All(Pools.ContainsKey))throw new InvalidDataException("Missing chapter pool.");
        Leaders=root.GetProperty("leaders").EnumerateArray().Select(e=>new PoliticalLeader(e.GetProperty("id").GetUInt32(),e.GetProperty("home").GetUInt64(),
            Text(e,"name"),Text(e,"bloc"),Text(e,"method"),Text(e,"focus"),Text(e,"partner"))).ToArray();
        if(Leaders.Count!=12||Leaders.Select(l=>l.Id).Distinct().Count()!=12||Leaders.Select(l=>l.Name).Distinct().Count()!=12
            ||Leaders.Select(l=>l.Home).Distinct().Count()!=12||Leaders.Any(l=>l.Id==0||l.Home==0||l.Bloc is not ("Empire" or "Federation" or "Alliance" or "Independent")
                ||l.Method is not ("order" or "relief" or "trade" or "mandate" or "research" or "raiding" or "autonomy")))
            throw new InvalidDataException("Invalid political leader roster.");
        byName=Leaders.ToDictionary(p=>p.Name,StringComparer.OrdinalIgnoreCase);
        var rows=new List<DirectorBulletin>();
        byId=new(StringComparer.Ordinal);
        foreach(var e in root.GetProperty("events").EnumerateArray())
        {
            var id=Text(e,"id");var trigger=Text(e,"trigger");var match=e.TryGetProperty("match",out _)?Text(e,"match"):"";
            var en=Strings(e.GetProperty("en"));var ru=Strings(e.GetProperty("ru"));
            var keys=trigger switch
            {
                "civic" when Leaders.Any(l=>l.Bloc==match)=>"system",
                "war" when Leaders.Any(l=>l.Bloc==match)=>"system a b",
                "leader" when Leaders.Any(l=>l.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)==match)=>"system leader",
                "alien" when match is "Alert" or "Invasion" or "Controlled" or "Recovery" or "Skirmish"=>"system",
                "technology" when match==""=>"",
                "people" when match==""=>"person",
                "rivalry" or "domestic" or "contest" or "campaign" or "ballot" or "transfer" or "hold" or "pact" or "pause" when match==""=>"system leader rival faction",
                _=>throw new InvalidDataException($"Invalid condition for {id}.")
            };
            if(!Regex.IsMatch(id,@"^[a-z][a-z.]{1,60}$")||en.Length!=2||ru.Length!=2)throw new InvalidDataException($"Invalid copy for {id}.");
            string[] Tokens(string[] words)
            {
                var phrase=string.Join(" ",words);
                var tokens=Regex.Matches(phrase,@"\{([a-z]+)\}").Select(m=>m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
                if(Regex.Replace(phrase,@"\{[a-z]+\}","").IndexOfAny(['{','}','$',':',';'])>=0||tokens.Except(keys.Split(' ')).Any())
                    throw new InvalidDataException($"Unsupported token or punctuation in {id}.");
                return tokens;
            }
            if(!Tokens(en).SequenceEqual(Tokens(ru)))throw new InvalidDataException($"Different translation fields in {id}.");
            var row=new DirectorBulletin(id,trigger,match,en[0],en[1],ru[0],ru[1]);
            if(!byId.TryAdd(id,row))throw new InvalidDataException($"Duplicate registry ID {id}.");
            rows.Add(row);
        }
        Events=rows;
        groups=rows.GroupBy(r=>r.Trigger+"/"+r.Match).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
        foreach(var key in new[]{"people","technology","rivalry","domestic","contest","campaign","ballot","transfer","hold","pact","pause"})
            if(Pick(key,"",0)==null)throw new InvalidDataException($"Missing report family {key}.");
        foreach(var leader in Leaders)
            if(Pick("leader",leader.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),0)==null)
                throw new InvalidDataException($"Missing report for {leader.Name}.");
        foreach(var bloc in Leaders.Select(l=>l.Bloc).Distinct())
            if(Pick("war",bloc,0)==null||Pick("civic",bloc,0)==null||bloc!="Independent"&&!Pools.ContainsKey(bloc))
                throw new InvalidDataException($"Missing political programme for {bloc}.");
        foreach(var phase in new[]{"Alert","Invasion","Controlled","Recovery","Skirmish"})
            if(Pick("alien",phase,0)==null)throw new InvalidDataException($"Missing report for {phase}.");
    }
}
