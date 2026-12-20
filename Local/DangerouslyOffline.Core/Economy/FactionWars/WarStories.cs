using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>One pre-written story beat (title and text with slots), optionally flavoured for some superpowers.</summary>
public sealed record StoryBeat(string Title,string Text,IReadOnlyList<string> Powers);
/// <summary>One story chain: a cause, the facts drawn once per war, and the beats of every stage.</summary>
public sealed record StoryChain(string Id,string Cause,IReadOnlyDictionary<string,IReadOnlyList<string>> Facts,IReadOnlyDictionary<string,IReadOnlyList<StoryBeat>> Beats);

/// <summary>
/// The casus-belli story catalogue (owner decisions FW-D38/FW-D39; data in <c>war-stories.json</c>, embedded): causes with their weight and incident
/// chance, chains per cause, and the shared hero beats. Writers extend the JSON; <see cref="Load"/> validates it (every chain covers every stage).
/// </summary>
public sealed class StoryCatalogue
{
    public const string Format="edo-fw-stories/1";
    /// <summary>The stages every chain must cover (a war's whole news life).</summary>
    public static readonly IReadOnlyList<string> Stages=["start","quiet","incident","escalation","peak","winddown","attacker","defender","draw"];
    /// <summary>Hero stages (owner FW-D40): a decisive commander named in the news.</summary>
    public static readonly IReadOnlyList<string> HeroStages=["hero.opening","hero.war","hero.loser","hero.foothold","hero.liberation"];
    public required IReadOnlyDictionary<string,(double Weight,double Incident)> Causes{get;init;}
    public required IReadOnlyList<StoryChain> Chains{get;init;}
    public required IReadOnlyDictionary<string,IReadOnlyList<StoryBeat>> Hero{get;init;}

    private static readonly Lazy<StoryCatalogue> builtIn=new(()=>
    {
        using var stream=typeof(StoryCatalogue).Assembly.GetManifestResourceStream("DangerouslyOffline.Core.Economy.FactionWars.war-stories.json")
            ??throw new InvalidDataException("The war story catalogue is not embedded.");
        using var reader=new StreamReader(stream);
        return Load(reader.ReadToEnd());
    });
    /// <summary>The catalogue shipped with the code (embedded <c>war-stories.json</c>).</summary>
    public static StoryCatalogue BuiltIn=>builtIn.Value;

    /// <summary>Parses and validates a catalogue; throws InvalidDataException naming the first hole.</summary>
    public static StoryCatalogue Load(string json)
    {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        if(!root.TryGetProperty("format",out var f)||f.GetString()!=Format)throw new InvalidDataException("The story catalogue is not "+Format+".");
        static IReadOnlyList<StoryBeat> Beats(JsonElement list)=>list.EnumerateArray().Select(b=>new StoryBeat(b.GetProperty("title").GetString()!,b.GetProperty("text").GetString()!,
            b.TryGetProperty("powers",out var p)?p.EnumerateArray().Select(x=>x.GetString()!).ToArray():[])).ToArray();
        var causes=root.GetProperty("causes").EnumerateObject().ToDictionary(c=>c.Name,c=>(c.Value.GetProperty("weight").GetDouble(),c.Value.GetProperty("incident").GetDouble()),StringComparer.Ordinal);
        var chains=root.GetProperty("chains").EnumerateArray().Select(c=>new StoryChain(c.GetProperty("id").GetString()!,c.GetProperty("cause").GetString()!,
            c.GetProperty("facts").EnumerateObject().ToDictionary(x=>x.Name,x=>(IReadOnlyList<string>)x.Value.EnumerateArray().Select(v=>v.GetString()!).ToArray(),StringComparer.Ordinal),
            c.GetProperty("beats").EnumerateObject().ToDictionary(x=>x.Name,x=>Beats(x.Value),StringComparer.Ordinal))).ToArray();
        var hero=root.TryGetProperty("hero",out var h)?h.EnumerateObject().ToDictionary(x=>x.Name,x=>Beats(x.Value),StringComparer.Ordinal):new Dictionary<string,IReadOnlyList<StoryBeat>>();
        foreach(var chain in chains)
        {
            if(!causes.ContainsKey(chain.Cause))throw new InvalidDataException($"Chain {chain.Id} names an unknown cause {chain.Cause}.");
            foreach(var stage in Stages)
                if(!chain.Beats.TryGetValue(stage,out var beats)||beats.Count==0||beats.All(b=>b.Powers.Count>0))
                    throw new InvalidDataException($"Chain {chain.Id} lacks an untagged beat for stage {stage}.");
        }
        foreach(var cause in causes.Keys)if(!chains.Any(c=>c.Cause==cause))throw new InvalidDataException($"Cause {cause} has no chain.");
        foreach(var stage in HeroStages)if(!hero.TryGetValue(stage,out var beats)||beats.Count==0)throw new InvalidDataException($"The catalogue lacks hero beats for {stage}.");
        return new(){Causes=causes,Chains=chains,Hero=hero};
    }
}

/// <summary>A commander's share of one side's score in one war (owner FW-D40). Only the host's commander key is kept; the display name is resolved
/// by the host when a beat is written (cover and opt-out applied then), and is never stored (round 5).</summary>
public sealed class StoryCredit
{
    [JsonPropertyName("k")]public string Key{get;set;}="";
    [JsonPropertyName("sd")]public string Side{get;set;}="";
    [JsonPropertyName("o")]public double Opening{get;set;}
    [JsonPropertyName("p")]public double Primary{get;set;}
}

/// <summary>The story of one war (edo-fw/1 list "st"): its cause, chain, start variant, the facts drawn at start, every beat published so far,
/// the sides' running scores and the commanders' credits. Every later beat reads these, so the story never changes cause or facts.</summary>
public sealed class StoryRecord
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("st")]public long Start{get;set;}
    [JsonPropertyName("y")]public string Type{get;set;}="";
    [JsonPropertyName("c")]public string Cause{get;set;}="";
    [JsonPropertyName("ch")]public string Chain{get;set;}="";
    [JsonPropertyName("in")]public bool Incident{get;set;}
    [JsonPropertyName("pw")]public string Power{get;set;}="";
    [JsonPropertyName("f")]public Dictionary<string,string> Facts{get;set;}=new(StringComparer.Ordinal);
    [JsonPropertyName("pb")]public List<string> Published{get;set;}=[];
    [JsonPropertyName("ka")]public ulong Asset{get;set;}
    [JsonPropertyName("oa")]public double OpenA{get;set;}
    [JsonPropertyName("ob")]public double OpenB{get;set;}
    [JsonPropertyName("qa")]public double PrimaryA{get;set;}
    [JsonPropertyName("qb")]public double PrimaryB{get;set;}
    [JsonPropertyName("cr")]public List<StoryCredit> Credits{get;set;}=[];
}

/// <summary>One beat ready for the news: the template key's beat with every slot filled except {system} and {asset} (the news resolves names).</summary>
public sealed record StoryLine(string Stage,int Index,string Title,string Text);

/// <summary>
/// The casus-belli engine (owner FW-D38..FW-D40): picks a war's cause by weights from the pair's relation, governments and superpower, its chain and
/// start variant (incident or quiet), draws the facts once, then hands out beats per stage without ever repeating one or switching cause. Pure and
/// deterministic: every draw is <see cref="BgsModel.Unit"/> keyed by the war.
/// </summary>
public static class WarStories
{
    /// <summary>The cause weights of a pair (catalogue weight × relation, government and superpower modifiers).</summary>
    public static IReadOnlyList<(string Cause,double Weight)> CauseWeights(StoryCatalogue catalogue,Relation relation,Alignment a,Alignment b)
    {
        bool Any(GovernmentFamily f)=>a.Family==f||b.Family==f;
        var empire=a.Power=="empire"||b.Power=="empire";var federation=a.Power=="federation"||b.Power=="federation";
        return catalogue.Causes.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>(x.Key,x.Value.Weight*(x.Key switch
        {
            "feud"=>relation==Relation.Hostile?3.0:1.0,
            "violence"=>(relation==Relation.Hostile?2.0:1.0)*(Any(GovernmentFamily.Anarchic)?3.0:1.0),
            "accident"=>Any(GovernmentFamily.Anarchic)?1.5:1.0,
            "court"=>(relation==Relation.Neutral?1.5:1.0)*(Any(GovernmentFamily.Corporate)?2.0:1.0)*(federation?1.5:1.0),
            "affair"=>Any(GovernmentFamily.Authoritarian)||empire?1.5:1.0,
            "diplomatic"=>(relation==Relation.Neutral?1.5:1.0)*(empire||federation?1.3:1.0),
            _=>1.0,
        }))).ToArray();
    }
    private static T Pick<T>(IReadOnlyList<(T Item,double Weight)> items,double unit)
    {
        var total=items.Sum(x=>x.Weight);var at=unit*total;
        foreach(var (item,weight) in items){if(at<weight)return item;at-=weight;}
        return items[^1].Item;
    }
    /// <summary>Starts a war's story: cause, chain (flavoured chains preferred for their superpower), incident or quiet start, facts.</summary>
    public static StoryRecord Begin(StoryCatalogue catalogue,ulong system,string a,string b,long start,string type,ulong asset,Relation relation,Alignment pa,Alignment pb,double incidentScale)
    {
        string Key(string purpose)=>"fw-story|"+purpose+"|"+a+"|"+b;
        var cause=Pick(CauseWeights(catalogue,relation,pa,pb),BgsModel.Unit(system,start,Key("cause")));
        var power=pa.Power.Length>0?pa.Power:pb.Power;
        var chains=catalogue.Chains.Where(c=>c.Cause==cause).OrderBy(c=>c.Id,StringComparer.Ordinal)
            .Select(c=>(c,c.Beats.Values.SelectMany(x=>x).Any(x=>x.Powers.Contains(power))?2.0:1.0)).ToArray();
        var chain=Pick(chains,BgsModel.Unit(system,start,Key("chain")));
        var incident=BgsModel.Unit(system,start,Key("incident"))<Math.Clamp(catalogue.Causes[cause].Incident*incidentScale,0,1);
        var record=new StoryRecord{System=system,A=a,B=b,Start=start,Type=type,Cause=cause,Chain=chain.Id,Incident=incident,Power=power,Asset=asset};
        // Facts are drawn once; "body" first because other facts may name it.
        foreach(var key in chain.Facts.Keys.OrderBy(k=>k=="body"?0:1).ThenBy(k=>k,StringComparer.Ordinal))
        {
            var options=chain.Facts[key];
            var value=options[Math.Min(options.Count-1,(int)(BgsModel.Unit(system,start,Key("fact|"+key))*options.Count))];
            // Facts keep their case (they sit inside sentences); only the earlier facts and the faction names are filled in.
            var filled=value.Replace("{a}",a).Replace("{b}",b);
            foreach(var (k,f) in record.Facts)filled=filled.Replace("{"+k+"}",f);
            record.Facts[key]=filled;
        }
        return record;
    }
    /// <summary>The next beat of a stage (never one already published in this war; null when the stage is used up or unknown).</summary>
    /// <param name="commander">The display name for a hero beat (written into the text, never stored).</param>
    /// <param name="heroKey">The commander's key: a hero beat is not repeated for the same commander (stored as a digest, never a name).</param>
    public static StoryLine? Beat(StoryCatalogue catalogue,StoryRecord record,string stage,string winner="",string loser="",string commander="",string heroKey="")
    {
        var suffix=heroKey.Length>0?":"+HeroDigest(heroKey):"";
        var chain=catalogue.Chains.FirstOrDefault(c=>c.Id==record.Chain);
        if(chain is null)return null;
        IReadOnlyList<StoryBeat>? beats=null;
        if(stage.StartsWith("hero.",StringComparison.Ordinal)){if(!chain.Beats.TryGetValue(stage,out beats))catalogue.Hero.TryGetValue(stage,out beats);}
        else chain.Beats.TryGetValue(stage,out beats);
        if(beats is null||beats.Count==0)return null;
        var fitting=Enumerable.Range(0,beats.Count).Where(i=>beats[i].Powers.Count==0||beats[i].Powers.Contains(record.Power))
            .Where(i=>!record.Published.Contains(stage+":"+i+suffix)).ToArray();
        if(fitting.Length==0)return null;
        var index=fitting[Math.Min(fitting.Length-1,(int)(BgsModel.Unit(record.System,record.Start,"fw-story|beat|"+stage+"|"+record.Published.Count)*fitting.Length))];
        record.Published.Add(stage+":"+index+suffix);
        var beat=beats[index];
        return new(stage,index,Fill(beat.Title,record,winner,loser,commander,title:true),Fill(beat.Text,record,winner,loser,commander));
    }
    /// <summary>A short digest of a commander key (published beats and hero news threads carry it, never the key or the name).</summary>
    public static string HeroDigest(string key)=>Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("edo-fw-hero:"+key)))[..12];
    /// <summary>Fills every slot the model knows; {system} and {asset} stay for the news (names are resolved there).</summary>
    public static string Fill(string text,StoryRecord record,string winner,string loser,string commander,bool title=false)
    {
        var value=text.Replace("{a}",record.A).Replace("{b}",record.B);
        if(winner.Length>0)value=value.Replace("{winner}",winner);
        if(loser.Length>0)value=value.Replace("{loser}",loser);
        if(commander.Length>0)value=value.Replace("{commander}",commander);
        foreach(var (key,fact) in record.Facts)value=value.Replace("{"+key+"}",title?Headline(fact):fact);
        return Sentences(value);
    }
    private static readonly HashSet<string> Minor=new(["a","an","the","of","in","on","at","to","for","and","or","by","with","near","over","from","as"],StringComparer.Ordinal);
    /// <summary>
    /// Round 3 (FW-D42 Q6): a fact inside a headline in headline case: its first word and every significant word start upper-case, short articles
    /// and prepositions stay lower-case; names and news slots are kept as written ("a massacre of dock workers" → "A Massacre of Dock Workers").
    /// </summary>
    public static string Headline(string fact)
    {
        var words=fact.Split(' ');
        for(var i=0;i<words.Length;i++)
        {
            var w=words[i];
            if(w.Length==0||w[0]=='{'||!char.IsLower(w[0]))continue;
            if(i>0&&Minor.Contains(w))continue;
            words[i]=char.ToUpperInvariant(w[0])+w[1..];
        }
        return string.Join(' ',words);
    }
    /// <summary>
    /// Capitalises the first letter of the text and of every sentence (a fact such as "a retired captain" may open one). A slot left for the news
    /// ({system}, {asset}) is a proper name: it is skipped untouched and counts as the sentence's first word.
    /// </summary>
    public static string Sentences(string text)
    {
        var chars=text.ToCharArray();var start=true;
        for(var i=0;i<chars.Length;i++)
        {
            if(chars[i]=='{'){var end=Array.IndexOf(chars,'}',i);if(end<0)break;i=end;start=false;}
            else if(start&&char.IsLetter(chars[i])){chars[i]=char.ToUpperInvariant(chars[i]);start=false;}
            else if(chars[i] is '.' or '!' or '?')start=true;
            else if(!char.IsWhiteSpace(chars[i]))start=false;
        }
        return new string(chars);
    }
}

/// <summary>
/// Owner FW-D40: who may be named as the commander who turned a war. The host resolves the name when a hero beat is written (round 5: through
/// <see cref="FactionWarPolicy.CommanderName"/>, so a later opt-out or cover counts): the name exactly as
/// the game shows it, unless the commander opted out, the server switch is off, or a shadow identity cover is active (NameOnly or NameAndCamo:
/// the news then speaks of the covered ship, or of an unidentified pilot, never of the real commander).
/// </summary>
public static class WarHeroes
{
    public static string? DisplayName(string commander,NativeShadowCover cover,string? coverShipName,bool optedOut,bool serverSwitch)
    {
        if(!serverSwitch||optedOut||string.IsNullOrWhiteSpace(commander))return null;
        if(cover!=NativeShadowCover.None)return string.IsNullOrWhiteSpace(coverShipName)?"an unidentified pilot":"the pilot of the "+coverShipName;
        return "Commander "+commander;
    }
    /// <summary>The decisive commanders of a concluded war: on the winning side a share of at least <paramref name="share"/> of the side's opening score
    /// (opening decided) or of its war-day score with at least <paramref name="minimum"/> points; on the losing side the same share for an honourable mention.</summary>
    public static IReadOnlyList<(StoryCredit Credit,string Stage)> Decisive(StoryRecord record,WarOutcome outcome,string winner,double share,double minimum)
    {
        var list=new List<(StoryCredit,string)>();
        if(outcome==WarOutcome.None)return list;
        foreach(var c in record.Credits.Where(c=>c.Key.Length>0).OrderBy(c=>c.Key,StringComparer.Ordinal))
        {
            var isA=c.Side==record.A;
            var open=isA?record.OpenA:record.OpenB;var primary=isA?record.PrimaryA:record.PrimaryB;
            var won=winner.Length>0&&c.Side==winner;
            if(won&&outcome is WarOutcome.Blitz or WarOutcome.Repelled&&open>0&&c.Opening>=share*open)list.Add((c,"hero.opening"));
            else if(won&&primary>0&&c.Primary>=minimum&&c.Primary>=share*primary)list.Add((c,"hero.war"));
            else if(!won&&winner.Length>0&&(c.Primary>=minimum&&primary>0&&c.Primary>=share*primary||open>0&&c.Opening>=share*open&&c.Opening>=minimum))list.Add((c,"hero.loser"));
        }
        return list;
    }
}
