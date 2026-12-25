using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// PRIVATE recorded-start templates for the scenario channel (format edo-scenario-templates/1): per scenario name, the RPC150 batches
/// the official server sent after the opener, with every session value replaced by a token. Built outside the repository from the
/// private captures (build_templates.py in the private conformance directory; the file is never committed); env <see cref="Variable"/>
/// names the JSON file. Format:
/// <c>{"format":"edo-scenario-templates/1","scenarios":{"&lt;name&gt;":{"recordedStarts":n,"batches":[{"afterMs":ms,"events":[EVENT]}]}}}</c>.
/// EVENT mirrors <see cref="ScenarioEvent"/>: kind, message, bag (the twelve keyed lists; absent = empty), payload {type, values, items},
/// references and objects. Every 64-bit identifier is a number or a token:
/// <c>@requester</c> (RPC136 last U64), <c>@scenario</c> (the RPC148 id), <c>@request.a</c> .. <c>@request.d</c> (RPC136 A..D),
/// <c>@counter+N</c> (the batch's message-counter base + N, N &lt; 64), <c>@objective+N</c> (the scenario's objective-id base + N, N &lt; 16)
/// or <c>@avatar</c> (the commander's avatar entity: Ids key 0 of the root bag of the latest RPC138 report; a batch that uses it waits for
/// the first report). Bag poses (key, {anchor, position, rotation, flag}): anchor a token or "@request.pose" (the RPC136 pose anchor),
/// position and rotation three numbers or "@request.pose" (the RPC136 pose values). Both extensions are additive: a file without them
/// loads unchanged. Batch 0 (afterMs 0) follows the opener in the same reply; a later batch is sent with the first channel call at least
/// afterMs after the opener. Invalid content refuses the whole file.
/// BUILD (optional root member <c>"clientBuild"</c>, <see cref="ScenarioEventKinds"/>): the client the file was recorded on, absent = 334925. The event kinds in the
/// file are that client's; loading converts them to the 4.5 numbers. A file recorded on 4.5 must name its build, or its numbers from 106 up are moved wrongly.
/// ENCOUNTERS (additive root member, ignored by builds before it, so a merged file still loads there): <c>"encounters":{"&lt;name&gt;":{"recordedStarts":n,
/// "batches":[...],"spawns":[EVENT...],"targetTag":EVENT|null}}</c> for the RPC145 encounters (<see cref="ScenarioEncounterTemplate"/>). Their events
/// may also use <c>@mission</c> (the RPC145 mission id), <c>@seed</c> (the AiOverride nameSeed of the RPC145 override text) and, in the target tag only,
/// <c>@entity</c> (the spawned target's entity as the client reported it); bag strings and string lists may hold the placeholder <c>@{seed}</c>
/// (the seed in decimal). Batches may be empty when spawns or a target tag are given. These tokens are refused under "scenarios".
/// CONTACTS (a second additive root member, parsed on its own, ignored by builds before it): <c>"contacts":{"&lt;name&gt;":{...}}</c> for the settlement
/// people (ME_Delivery_Contact, Encounter_RespawnMissionGiver, the server-started Encounter_SpawnMissionGiver; <see cref="EncounterScenarioScript"/>).
/// An entry has the encounter members plus <c>"spawnAfterMs"</c> (the first spawn's delay after the opener), <c>"targetEvents"</c> (sent once the
/// person is known), <c>"repeat"</c> (EVENT|null: re-sent at most every second while the person lives), <c>"handover"</c> (sent with the delivery) and
/// <c>"promote"</c> (EVENT|null: the request that makes a reported settlement NPC the person); all but the spawns may use <c>@entity</c> (the person).
/// Bag strings may also hold <c>@{item}</c> (the RPC145 MicroResourceNameOverride) and <c>@{giver}</c> (the RPC145 MissionGiverOverride creation data,
/// XML-unescaped). They live in their own member because an older build refuses an unknown placeholder, and one refused entry would drop every
/// encounter it reads.
/// </summary>
internal sealed class ScenarioReplayTemplates
{
    internal const string Variable="EDO_SCENARIO_TEMPLATES",Format="edo-scenario-templates/1";
    internal const int CounterSpan=64,ObjectiveSpan=16,MaximumBatches=8,MaximumEvents=64,MaximumScenarios=256;
    internal const long MaximumAfterMilliseconds=600_000;
    private const long MaximumBytes=4L*1024*1024;
    /// <summary>Bound of an encounter's spawn candidates.</summary>
    internal const int MaximumSpawns=8;
    /// <summary>The string placeholder of the encounter seed (<c>@seed</c> in decimal).</summary>
    internal const string SeedText="@{seed}";
    /// <summary>The "contacts" string placeholders: the delivered item and the mission giver's creation data, both from the RPC145 override text.</summary>
    internal const string ItemText="@{item}",GiverText="@{giver}";
    /// <summary>Bounds of the placeholder values (the probe instantiates every event with values this long).</summary>
    internal const int MaximumItem=128,MaximumGiver=2048;
    private readonly IReadOnlyDictionary<string,ScenarioReplayTemplate> scenarios;
    private readonly IReadOnlyDictionary<string,ScenarioEncounterTemplate> encounters;
    private readonly IReadOnlyDictionary<string,ScenarioEncounterTemplate> contacts;
    private ScenarioReplayTemplates(IReadOnlyDictionary<string,ScenarioReplayTemplate> scenarios,IReadOnlyDictionary<string,ScenarioEncounterTemplate> encounters,
        IReadOnlyDictionary<string,ScenarioEncounterTemplate> contacts)
    {this.scenarios=scenarios;this.encounters=encounters;this.contacts=contacts;}

    internal int Count=>scenarios.Count;
    internal int EncounterCount=>encounters.Count;
    internal int ContactCount=>contacts.Count;
    /// <summary>The template of an RPC148 scenario name, or null.</summary>
    internal ScenarioReplayTemplate? Find(string name)=>scenarios.GetValueOrDefault(name);
    /// <summary>The encounter template of an RPC145 encounter name, or null.</summary>
    internal ScenarioEncounterTemplate? FindEncounter(string name)=>encounters.GetValueOrDefault(name)??contacts.GetValueOrDefault(name);

    /// <summary>The file named by <see cref="Variable"/>; null when unset or invalid (reported; every start then sends the opener only).</summary>
    internal static ScenarioReplayTemplates? FromEnvironment()
    {
        var path=Environment.GetEnvironmentVariable(Variable);
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            var templates=Load(Path.GetFullPath(path.Trim()));
            OfflineDiagnostics.Current?.Write("info","scenario.channel","scenario.templates.activated","Scenario recorded-start templates verified.",
                new Dictionary<string,string?>{["scenarios"]=templates.Count.ToString(CultureInfo.InvariantCulture),
                    ["encounters"]=templates.EncounterCount.ToString(CultureInfo.InvariantCulture),["contacts"]=templates.ContactCount.ToString(CultureInfo.InvariantCulture)});
            return templates;
        }
        catch(Exception error)when(error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException
            or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","scenario.channel","scenario.templates.invalid",
                "Scenario recorded-start templates are unusable; scenarios send the opener only.",exception:error);
            return null;
        }
    }

    internal static ScenarioReplayTemplates Load(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new FileNotFoundException("Scenario template file not found.",path);
        if(info.Length>MaximumBytes)throw new InvalidDataException("Scenario template file exceeds its bound.");
        using var document=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(document.RootElement);
    }

    /// <summary>Validates <paramref name="root"/>; any invalid content (including a number of the wrong kind or range, or an event that does
    /// not encode within the call bound) throws <see cref="InvalidDataException"/>.</summary>
    internal static ScenarioReplayTemplates Parse(JsonElement root)
    {
        try{return ParseChecked(root);}
        catch(Exception error)when(error is FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {throw new InvalidDataException("Scenario template file has an invalid value.",error);}
    }

    private static ScenarioReplayTemplates ParseChecked(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("Scenario template file has an unsupported format.");
        var build=ScenarioEventKinds.BuildOf(root);
        var map=Member(root,"scenarios",JsonValueKind.Object);
        var scenarios=new Dictionary<string,ScenarioReplayTemplate>(StringComparer.Ordinal);
        foreach(var entry in map.EnumerateObject())
        {
            if(entry.Name.Length is 0 or >EdServerScenarioChannelCodec.MaximumText||scenarios.Count>=MaximumScenarios)
                throw new InvalidDataException("Scenario template file has an invalid scenario entry.");
            var list=Batches(Member(entry.Value,"batches",JsonValueKind.Array),TokenScope.Scenario,build);
            if(list.Count==0)throw new InvalidDataException("Scenario template batch count is out of range.");
            if(!scenarios.TryAdd(entry.Name,new(entry.Name,list)))throw new InvalidDataException("Scenario template file lists a scenario twice.");
        }
        // The encounters are parsed on their own: an invalid "encounters" member is skipped with a warning, the scenarios (Warzone starts) stay active.
        IReadOnlyDictionary<string,ScenarioEncounterTemplate> encounters,contacts;
        try{encounters=Encounters(root,"encounters",false,build);}
        catch(Exception error)when(error is InvalidDataException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {
            OfflineDiagnostics.Current?.Write("warning","scenario.channel","scenario.templates.encounters-invalid",
                "Scenario template encounters are unusable; encounters send the opener only, the scenario templates stay active.",exception:error);
            encounters=new Dictionary<string,ScenarioEncounterTemplate>();
        }
        try{contacts=Encounters(root,"contacts",true,build);}
        catch(Exception error)when(error is InvalidDataException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException or ArgumentException)
        {
            OfflineDiagnostics.Current?.Write("warning","scenario.channel","scenario.templates.contacts-invalid",
                "Scenario template contacts are unusable; settlement contacts and mission givers are not served, the other templates stay active.",exception:error);
            contacts=new Dictionary<string,ScenarioEncounterTemplate>();
        }
        if(contacts.Keys.FirstOrDefault(encounters.ContainsKey) is {} twice)
        {
            OfflineDiagnostics.Current?.Write("warning","scenario.channel","scenario.templates.contacts-invalid",
                "Scenario template contacts repeat an encounter name; contacts are not served.",new Dictionary<string,string?>{["name"]=twice});
            contacts=new Dictionary<string,ScenarioEncounterTemplate>();
        }
        return new(scenarios,encounters,contacts);
    }

    /// <summary>The optional "encounters" or (<paramref name="extended"/>) "contacts" member (empty when absent); invalid content throws.</summary>
    private static IReadOnlyDictionary<string,ScenarioEncounterTemplate> Encounters(JsonElement root,string member,bool extended,int build)
    {
        var encounters=new Dictionary<string,ScenarioEncounterTemplate>(StringComparer.Ordinal);
        if(root.TryGetProperty(member,out var encounterMap))
        {
            if(encounterMap.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Scenario template encounters are invalid.");
            var (encounterScope,targetScope)=extended?(TokenScope.Contact,TokenScope.ContactTarget):(TokenScope.Encounter,TokenScope.Target);
            foreach(var entry in encounterMap.EnumerateObject())
            {
                if(entry.Name.Length is 0 or >EdServerScenarioChannelCodec.MaximumText||encounters.Count>=MaximumScenarios)
                    throw new InvalidDataException("Scenario template file has an invalid encounter entry.");
                var batches=Batches(Member(entry.Value,"batches",JsonValueKind.Array),encounterScope,build);
                var spawns=Member(entry.Value,"spawns",JsonValueKind.Array);
                if(spawns.GetArrayLength()>MaximumSpawns)throw new InvalidDataException("Scenario template spawn count is out of range.");
                var spawnList=spawns.EnumerateArray().Select(x=>Probed(Event(x,encounterScope,build))).ToArray();
                var tag=Member(entry.Value,"targetTag");
                var tagTemplate=tag.ValueKind==JsonValueKind.Null?null:Probed(Event(tag,targetScope,build));
                var template=new ScenarioEncounterTemplate(entry.Name,batches.Count==0?null:new(entry.Name,batches),spawnList,tagTemplate);
                if(extended)
                {
                    ScenarioEventTemplate[] Events(string name)
                    {
                        var list=Member(entry.Value,name,JsonValueKind.Array);
                        if(list.GetArrayLength()>MaximumEvents)throw new InvalidDataException("Scenario template event count is out of range.");
                        return list.EnumerateArray().Select(x=>Probed(Event(x,targetScope,build))).ToArray();
                    }
                    ScenarioEventTemplate? Optional(string name){var x=Member(entry.Value,name);return x.ValueKind==JsonValueKind.Null?null:Probed(Event(x,targetScope,build));}
                    var after=Member(entry.Value,"spawnAfterMs",JsonValueKind.Number).GetInt64();
                    if(after is <0 or >MaximumAfterMilliseconds)throw new InvalidDataException("Scenario template spawn delay is out of range.");
                    template=template with{SpawnAfterMilliseconds=after,TargetEvents=Events("targetEvents"),Repeat=Optional("repeat"),Handover=Events("handover"),
                        Promote=Optional("promote")};
                }
                if(batches.Count==0&&spawnList.Length==0&&tagTemplate is null&&template.TargetEvents.Count==0&&template.Promote is null)
                    throw new InvalidDataException("Scenario template encounter is empty.");
                if(!encounters.TryAdd(entry.Name,template))throw new InvalidDataException("Scenario template file lists an encounter twice.");
            }
        }
        return encounters;
    }

    /// <summary>The batches of one entry (none for an empty list); times start at 0 and never decrease.</summary>
    private static List<ScenarioReplayBatch> Batches(JsonElement batches,TokenScope scope,int build)
    {
        if(batches.GetArrayLength()>MaximumBatches)throw new InvalidDataException("Scenario template batch count is out of range.");
        var list=new List<ScenarioReplayBatch>();long previous=0;
        foreach(var batch in batches.EnumerateArray())
        {
            var after=Member(batch,"afterMs",JsonValueKind.Number).GetInt64();
            if(after<previous||after>MaximumAfterMilliseconds||list.Count==0&&after!=0)
                throw new InvalidDataException("Scenario template batch times must start at 0 and not decrease.");
            previous=after;
            var events=Member(batch,"events",JsonValueKind.Array);
            if(events.GetArrayLength() is 0 or >MaximumEvents)throw new InvalidDataException("Scenario template event count is out of range.");
            list.Add(new(after,events.EnumerateArray().Select(x=>Probed(Event(x,scope,build))).ToArray()));
        }
        return list;
    }

    /// <summary>Every event must encode within the call bound with any session values (largest identifiers and seed text: the widths are fixed).</summary>
    private static ScenarioEventTemplate Probed(ScenarioEventTemplate template)
    {
        var probe=new ScenarioReplayContext(ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,1,1)
            {Avatar=ulong.MaxValue,Pose=new(ulong.MaxValue,double.MaxValue,double.MaxValue,double.MaxValue,double.MaxValue,double.MaxValue,double.MaxValue,true),
             Mission=ulong.MaxValue,Seed=uint.MaxValue,Entity=ulong.MaxValue,Item=new string('\xFF',MaximumItem),Giver=new string('\xFF',MaximumGiver)};
        using(EdServerScenarioChannelCodec.CreateEvent(1,template.Instantiate(probe))){}
        return template;
    }

    /// <summary>Where an event lives: under "scenarios" (no encounter tokens), an encounter batch or spawn (mission, seed), or the target tag (also entity);
    /// the "contacts" twins also allow the <see cref="ItemText"/> and <see cref="GiverText"/> placeholders.</summary>
    private enum TokenScope{Scenario,Encounter,Target,Contact,ContactTarget}

    private static ScenarioEventTemplate Event(JsonElement value,TokenScope scope,int build)
    {
        ScenarioToken Token(JsonElement x)=>ScenarioReplayTemplates.Token(x,scope);
        string Text(JsonElement x)=>ScenarioReplayTemplates.Text(x,scope,false);
        string BagText(JsonElement x)=>ScenarioReplayTemplates.Text(x,scope,true);
        var kind=Byte(Member(value,"kind",JsonValueKind.Number));
        var message=Token(Member(value,"message"));
        if(message.Name!=TokenName.Counter)throw new InvalidDataException("Scenario template message must be a counter token.");
        var payload=Member(value,"payload",JsonValueKind.Object);
        var type=Byte(Member(payload,"type",JsonValueKind.Number));
        var values=List(payload,"values",Byte);
        var items=List(payload,"items",x=>
        {
            if(x.ValueKind!=JsonValueKind.Array||x.GetArrayLength()!=3)throw new InvalidDataException("Scenario template payload item is invalid.");
            return new ScenarioEventPayloadItem(Text(x[0]),x[1].GetUInt32(),Flag(x[2]));
        });
        if(values.Count!=ScenarioEventPayloadValueCount(type)||type!=5&&items.Count!=0)throw new InvalidDataException("Scenario template payload is invalid.");
        var references=List(value,"references",x=>new ScenarioReferenceTemplate(Token(Member(x,"first")),Token(Member(x,"second")),
            Text(Member(x,"text")),Text(Member(x,"detail")),Member(x,"number",JsonValueKind.Number).GetInt32()));
        var objects=List(value,"objects",x=>
        {
            var bytes=List(x,"bytes",Byte);var numbers=List(x,"numbers",y=>y.GetUInt32());
            if(bytes.Count!=3||numbers.Count!=3)throw new InvalidDataException("Scenario template object is invalid.");
            (uint,ScenarioToken)? optional=null;
            if(Member(x,"optional") is {ValueKind:JsonValueKind.Array} o&&o.GetArrayLength()==2)optional=(o[0].GetUInt32(),Token(o[1]));
            else if(Member(x,"optional").ValueKind!=JsonValueKind.Null)throw new InvalidDataException("Scenario template object optional is invalid.");
            return new ScenarioObjectTemplate(Token(Member(x,"first")),Token(Member(x,"second")),Token(Member(x,"third")),Token(Member(x,"fourth")),
                bytes[0],bytes[1],bytes[2],Text(Member(x,"name")),numbers[0],numbers[1],numbers[2],optional,List(x,"idsA",Token),Text(Member(x,"text")),
                Token(Member(x,"id")),Flag(Member(x,"flag")),List(x,"idsB",Token),Text(Member(x,"label")),Member(x,"numberD",JsonValueKind.Number).GetUInt32(),
                Member(x,"signed",JsonValueKind.Number).GetInt32());
        });
        var bag=Member(value,"bag",JsonValueKind.Object);
        IReadOnlyList<(byte Key,T Value)> Keyed<T>(string name,Func<JsonElement,T> read)=>List(bag,name,x=>
        {
            if(x.ValueKind!=JsonValueKind.Array||x.GetArrayLength()!=2)throw new InvalidDataException("Scenario template bag entry is invalid.");
            return (Byte(x[0]),read(x[1]));
        },optional:true);
        IReadOnlyList<T> Inner<T>(JsonElement x,Func<JsonElement,T> read)
        {
            if(x.ValueKind!=JsonValueKind.Array||x.GetArrayLength()>EdServerScenarioChannelCodec.MaximumCount)throw new InvalidDataException("Scenario template list is invalid.");
            return x.EnumerateArray().Select(read).ToArray();
        }
        double[]? Triple(JsonElement x)
        {
            if(x.ValueKind==JsonValueKind.String&&x.GetString()=="@request.pose")return null;
            if(x.ValueKind!=JsonValueKind.Array||x.GetArrayLength()!=3)throw new InvalidDataException("Scenario template pose vector is invalid.");
            var values=x.EnumerateArray().Select(y=>y.ValueKind==JsonValueKind.Number&&y.TryGetDouble(out var d)&&double.IsFinite(d)?d
                :throw new InvalidDataException("Scenario template pose number is invalid.")).ToArray();
            return values;
        }
        var poseTemplates=Keyed("poses",x=>
        {
            var anchor=Member(x,"anchor");
            return new ScenarioPoseTemplate(anchor.ValueKind==JsonValueKind.String&&anchor.GetString()=="@request.pose"?null:Token(anchor),
                Triple(Member(x,"position")),Triple(Member(x,"rotation")),Flag(Member(x,"flag")));
        });
        var bagTemplate=new ScenarioBagTemplate(Keyed("strings",BagText),Keyed("numbers",x=>x.GetUInt32()),Keyed("signed",x=>x.GetInt64()),Keyed("bytes",Byte),
            Keyed("ids",Token),Keyed("stringLists",x=>Inner(x,BagText)),Keyed("numberLists",x=>Inner(x,y=>y.GetUInt32())),Keyed("signedLists",x=>Inner(x,y=>y.GetInt64())),
            Keyed("byteLists",x=>Inner(x,Byte)),Keyed("idLists",x=>Inner(x,Token)),
            Keyed("triples",x=>{var t=Inner(x,y=>y.GetUInt32());return t.Count==3?new ScenarioTriple(t[0],t[1],t[2]):throw new InvalidDataException("Scenario template triple is invalid.");}),
            poseTemplates);
        return ScenarioEventKinds.FromRecording(new(kind,message,bagTemplate,new(type,values,items),references,objects),build);
    }

    private static int ScenarioEventPayloadValueCount(byte type)=>type switch{5 or 7 or 8 or 9=>1,21=>3,_=>0};
    private static JsonElement Member(JsonElement value,string name,JsonValueKind? kind=null)
    {
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty(name,out var member)||kind is {} k&&member.ValueKind!=k)
            throw new InvalidDataException("Scenario template lacks "+name+".");
        return member;
    }
    private static IReadOnlyList<T> List<T>(JsonElement value,string name,Func<JsonElement,T> read,bool optional=false)
    {
        if(optional&&(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty(name,out _)))return [];
        var list=Member(value,name,JsonValueKind.Array);
        if(list.GetArrayLength()>EdServerScenarioChannelCodec.MaximumCount)throw new InvalidDataException("Scenario template list exceeds its bound.");
        return list.EnumerateArray().Select(read).ToArray();
    }
    private static byte Byte(JsonElement value)=>value.ValueKind==JsonValueKind.Number&&value.TryGetByte(out var b)?b:throw new InvalidDataException("Scenario template byte is invalid.");
    private static bool Flag(JsonElement value)=>value.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw new InvalidDataException("Scenario template flag is invalid.")};
    /// <summary>A text; under an encounter only bag strings (<paramref name="bag"/>) may hold <see cref="SeedText"/> (and, under "contacts",
    /// <see cref="ItemText"/> and <see cref="GiverText"/>), and no other "@{" may appear there (an unreplaced placeholder must never reach the client).</summary>
    private static string Text(JsonElement value,TokenScope scope,bool bag)
    {
        if(value.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Scenario template text is invalid.");
        var text=value.GetString()!;
        if(text.Length>EdServerScenarioChannelCodec.MaximumText||text.Any(c=>c>0xFF))throw new InvalidDataException("Scenario template text is out of range.");
        var rest=text;
        if(bag)
        {
            // A sentinel, not "": removing one placeholder must never join the text around it into another one ("@{@{seed}item}").
            rest=rest.Replace(SeedText,"\u0001",StringComparison.Ordinal);
            if(scope is TokenScope.Contact or TokenScope.ContactTarget)rest=rest.Replace(ItemText,"\u0001",StringComparison.Ordinal).Replace(GiverText,"\u0001",StringComparison.Ordinal);
        }
        if(scope!=TokenScope.Scenario&&rest.Contains("@{",StringComparison.Ordinal))throw new InvalidDataException("Scenario template text has an unknown placeholder.");
        return text;
    }

    private static ScenarioToken Token(JsonElement value,TokenScope scope)
    {
        if(value.ValueKind==JsonValueKind.Number&&value.TryGetUInt64(out var literal))return new(TokenName.Literal,literal);
        if(value.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Scenario template identifier is invalid.");
        var text=value.GetString()!;
        var plus=text.IndexOf('+');
        var name=plus<0?text:text[..plus];
        ulong offset=0;
        if(plus>=0&&!ulong.TryParse(text.AsSpan(plus+1),NumberStyles.None,CultureInfo.InvariantCulture,out offset))
            throw new InvalidDataException("Scenario template token offset is invalid.");
        var token=name switch
        {
            "@requester"=>TokenName.Requester,"@scenario"=>TokenName.Scenario,"@request.a"=>TokenName.RequestA,"@request.b"=>TokenName.RequestB,
            "@request.c"=>TokenName.RequestC,"@request.d"=>TokenName.RequestD,"@counter"=>TokenName.Counter,"@objective"=>TokenName.Objective,
            "@avatar"=>TokenName.Avatar,
            "@mission" when scope!=TokenScope.Scenario=>TokenName.Mission,"@seed" when scope!=TokenScope.Scenario=>TokenName.Seed,
            "@entity" when scope is TokenScope.Target or TokenScope.ContactTarget=>TokenName.Entity,
            _=>throw new InvalidDataException("Scenario template token is unknown."),
        };
        var span=token switch{TokenName.Counter=>CounterSpan,TokenName.Objective=>ObjectiveSpan,_=>0};
        if(span==0?plus>=0:plus<0||offset>=(ulong)span)throw new InvalidDataException("Scenario template token offset is out of range.");
        return new(token,offset);
    }
}

internal enum TokenName{Literal,Requester,Scenario,RequestA,RequestB,RequestC,RequestD,Counter,Objective,Avatar,Mission,Seed,Entity}
internal readonly record struct ScenarioToken(TokenName Name,ulong Value);
/// <summary>The session values a template is instantiated with.</summary>
internal readonly record struct ScenarioReplayContext(ulong Requester,ulong Scenario,ulong A,ulong B,ulong C,ulong D,ulong Counter,ulong Objective)
{
    /// <summary>The commander's avatar entity (<c>@avatar</c>; 0 = not reported yet).</summary>
    internal ulong Avatar{get;init;}
    /// <summary>The RPC136 request pose (<c>@request.pose</c>).</summary>
    internal ScenarioPose Pose{get;init;}
    /// <summary>An RPC145 encounter's mission id (<c>@mission</c>).</summary>
    internal ulong Mission{get;init;}
    /// <summary>An RPC145 encounter's AiOverride name seed (<c>@seed</c>, <see cref="ScenarioReplayTemplates.SeedText"/>); null: none (templates using it are never instantiated).</summary>
    internal uint? Seed{get;init;}
    /// <summary>An RPC145 encounter's spawned target entity as reported by the client (<c>@entity</c>).</summary>
    internal ulong Entity{get;init;}
    /// <summary>A contact encounter's delivered item (<see cref="ScenarioReplayTemplates.ItemText"/>); null: none.</summary>
    internal string? Item{get;init;}
    /// <summary>A respawned mission giver's creation data (<see cref="ScenarioReplayTemplates.GiverText"/>); null: none.</summary>
    internal string? Giver{get;init;}
    /// <summary>A bag string with the placeholders replaced (a template using an unknown value is never instantiated: the script checks first).</summary>
    internal string Text(string value)
    {
        if(!value.Contains("@{",StringComparison.Ordinal))return value;
        if(value.Contains(ScenarioReplayTemplates.SeedText,StringComparison.Ordinal))
            value=value.Replace(ScenarioReplayTemplates.SeedText,(Seed??throw new InvalidOperationException("Encounter seed is unknown.")).ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal);
        if(value.Contains(ScenarioReplayTemplates.ItemText,StringComparison.Ordinal))
            value=value.Replace(ScenarioReplayTemplates.ItemText,Item??throw new InvalidOperationException("Encounter item is unknown."),StringComparison.Ordinal);
        if(value.Contains(ScenarioReplayTemplates.GiverText,StringComparison.Ordinal))
            value=value.Replace(ScenarioReplayTemplates.GiverText,Giver??throw new InvalidOperationException("Encounter giver is unknown."),StringComparison.Ordinal);
        return value;
    }
    internal ulong Resolve(ScenarioToken token)=>token.Name switch
    {
        TokenName.Literal=>token.Value,TokenName.Requester=>Requester,TokenName.Scenario=>Scenario,TokenName.Avatar=>Avatar,
        TokenName.Mission=>Mission,TokenName.Seed=>Seed??throw new InvalidOperationException("Encounter seed is unknown."),TokenName.Entity=>Entity,
        TokenName.RequestA=>A,TokenName.RequestB=>B,TokenName.RequestC=>C,TokenName.RequestD=>D,
        TokenName.Counter=>checked(Counter+token.Value),TokenName.Objective=>checked(Objective+token.Value),
        _=>throw new InvalidOperationException(),
    };
}
internal sealed record ScenarioBagTemplate(IReadOnlyList<(byte Key,string Value)> Strings,IReadOnlyList<(byte Key,uint Value)> Numbers,
    IReadOnlyList<(byte Key,long Value)> Signed,IReadOnlyList<(byte Key,byte Value)> Bytes,IReadOnlyList<(byte Key,ScenarioToken Value)> Ids,
    IReadOnlyList<(byte Key,IReadOnlyList<string> Value)> StringLists,IReadOnlyList<(byte Key,IReadOnlyList<uint> Value)> NumberLists,
    IReadOnlyList<(byte Key,IReadOnlyList<long> Value)> SignedLists,IReadOnlyList<(byte Key,IReadOnlyList<byte> Value)> ByteLists,
    IReadOnlyList<(byte Key,IReadOnlyList<ScenarioToken> Value)> IdLists,IReadOnlyList<(byte Key,ScenarioTriple Value)> Triples,
    IReadOnlyList<(byte Key,ScenarioPoseTemplate Value)> Poses);
/// <summary>A bag pose: a null anchor, position or rotation takes the RPC136 request pose's value.</summary>
internal sealed record ScenarioPoseTemplate(ScenarioToken? Anchor,double[]? Position,double[]? Rotation,bool Flag)
{
    internal ScenarioPose Instantiate(ScenarioReplayContext c)=>new(Anchor is {} a?c.Resolve(a):c.Pose.Anchor,
        Position?[0]??c.Pose.X,Position?[1]??c.Pose.Y,Position?[2]??c.Pose.Z,Rotation?[0]??c.Pose.RotX,Rotation?[1]??c.Pose.RotY,Rotation?[2]??c.Pose.RotZ,Flag);
}
internal sealed record ScenarioReferenceTemplate(ScenarioToken First,ScenarioToken Second,string Text,string Detail,int Number);
internal sealed record ScenarioObjectTemplate(ScenarioToken First,ScenarioToken Second,ScenarioToken Third,ScenarioToken Fourth,byte ByteA,byte ByteB,byte ByteC,
    string Name,uint NumberA,uint NumberB,uint NumberC,(uint Number,ScenarioToken Id)? Optional,IReadOnlyList<ScenarioToken> IdsA,string Text,ScenarioToken Id,
    bool Flag,IReadOnlyList<ScenarioToken> IdsB,string Label,uint NumberD,int Signed);
internal sealed record ScenarioEventTemplate(byte Kind,ScenarioToken Message,ScenarioBagTemplate Bag,ScenarioEventPayload Payload,
    IReadOnlyList<ScenarioReferenceTemplate> References,IReadOnlyList<ScenarioObjectTemplate> Objects)
{
    internal ScenarioEvent Instantiate(ScenarioReplayContext c)
    {
        static ScenarioKeyed<T>[] K<TIn,T>(IReadOnlyList<(byte Key,TIn Value)> list,Func<TIn,T> map)=>list.Select(e=>new ScenarioKeyed<T>(e.Key,map(e.Value))).ToArray();
        var bag=new ScenarioPropertyBag(K(Bag.Strings,c.Text),K(Bag.Numbers,v=>v),K(Bag.Signed,v=>v),K(Bag.Bytes,v=>v),K(Bag.Ids,c.Resolve),K<IReadOnlyList<string>,IReadOnlyList<string>>(Bag.StringLists,v=>v.Select(c.Text).ToArray()),
            K(Bag.NumberLists,v=>v),K(Bag.SignedLists,v=>v),K(Bag.ByteLists,v=>v),
            K<IReadOnlyList<ScenarioToken>,IReadOnlyList<ulong>>(Bag.IdLists,v=>v.Select(c.Resolve).ToArray()),K(Bag.Poses,v=>v.Instantiate(c)),K(Bag.Triples,v=>v));
        return new(bag,Kind,c.Resolve(Message),c.Scenario,Payload,
            References.Select(r=>new ScenarioEventReference(c.Resolve(r.First),c.Resolve(r.Second),r.Text,r.Detail,r.Number)).ToArray(),
            Objects.Select(o=>new ScenarioEventObject(c.Resolve(o.First),c.Resolve(o.Second),c.Resolve(o.Third),c.Resolve(o.Fourth),o.ByteA,o.ByteB,o.ByteC,o.Name,
                o.NumberA,o.NumberB,o.NumberC,o.Optional is {} opt?(opt.Number,c.Resolve(opt.Id)):null,o.IdsA.Select(c.Resolve).ToArray(),o.Text,c.Resolve(o.Id),o.Flag,
                o.IdsB.Select(c.Resolve).ToArray(),o.Label,o.NumberD,o.Signed)).ToArray());
    }
    private IEnumerable<ScenarioToken> Tokens()=>new[]{Message}.Concat(Bag.Ids.Select(e=>e.Value)).Concat(Bag.IdLists.SelectMany(e=>e.Value))
        .Concat(Bag.Poses.Where(e=>e.Value.Anchor is not null).Select(e=>e.Value.Anchor!.Value))
        .Concat(References.SelectMany(r=>new[]{r.First,r.Second}))
        .Concat(Objects.SelectMany(o=>new[]{o.First,o.Second,o.Third,o.Fourth,o.Id}.Concat(o.IdsA).Concat(o.IdsB).Concat(o.Optional is {} opt?[opt.Id]:[])));
    internal ulong Span(TokenName name)=>Tokens().Where(t=>t.Name==name).Select(t=>t.Value+1).DefaultIfEmpty(0UL).Max();
    internal bool Uses(TokenName name)=>Tokens().Any(t=>t.Name==name)||name==TokenName.Seed&&UsesText(ScenarioReplayTemplates.SeedText);
    /// <summary>A bag string or string list holds the placeholder.</summary>
    internal bool UsesText(string placeholder)=>Bag.Strings.Select(e=>e.Value).Concat(Bag.StringLists.SelectMany(e=>e.Value)).Any(v=>v.Contains(placeholder,StringComparison.Ordinal));
}
/// <summary>One batch: sent <see cref="AfterMilliseconds"/> after the opener (0 = with the opener), or, with <see cref="AfterReportState"/>,
/// that long after the first client report since the opener that carries an object state of that kind.</summary>
internal sealed record ScenarioReplayBatch(long AfterMilliseconds,IReadOnlyList<ScenarioEventTemplate> Events)
{
    /// <summary>Report gate (Operations stage scripts, OPERATIONS.md 5d): the RPC138 state kind that starts this batch's delay; null = the opener.
    /// The JSON template format has no such member (always null there).</summary>
    internal byte? AfterReportState{get;init;}
    /// <summary>Message-counter values the batch consumes (highest counter offset + 1).</summary>
    internal ulong CounterSpan=>Events.Max(e=>e.Span(TokenName.Counter));
    /// <summary>Objective ids the batch consumes (highest objective offset + 1, plus one so the next batch's base never touches a used child id).</summary>
    internal ulong ObjectiveSpan=>Events.Max(e=>e.Span(TokenName.Objective)) is var span&&span>0?span+1:0;
    /// <summary>The batch names the commander's avatar (<c>@avatar</c>): it waits until a report has named it.</summary>
    internal bool NeedsAvatar=>Events.Any(e=>e.Uses(TokenName.Avatar));
}
internal sealed record ScenarioReplayTemplate(string Name,IReadOnlyList<ScenarioReplayBatch> Batches)
{
    /// <summary>The objective ids are tokenized against one base for the whole scenario (an Operations chain stage: later batches update
    /// objectives created by earlier ones); the authority allocates that base once, at the first batch. False: a fresh base per batch.</summary>
    internal bool SharedObjectives{get;init;}
    /// <summary>The objective span of the whole scenario (shared objectives).</summary>
    internal ulong ScenarioObjectiveSpan=>Batches.Select(b=>b.ObjectiveSpan).DefaultIfEmpty(0UL).Max();
}
/// <summary>
/// An RPC145 encounter's recorded shapes (<see cref="ScenarioReplayTemplates"/> "encounters"): the timed start batches (null: none), the ordered spawn
/// candidates (the first goes out after the opener, each next one after the client reported the previous spawn failed) and the event that tags the
/// spawned target once the client reported it (<c>@entity</c>). The reactions in between are built by <see cref="EncounterScenarioScript"/>.
/// </summary>
internal sealed record ScenarioEncounterTemplate(string Name,ScenarioReplayTemplate? Start,IReadOnlyList<ScenarioEventTemplate> Spawns,ScenarioEventTemplate? TargetTag)
{
    /// <summary>"contacts" only: the first spawn's delay after the opener.</summary>
    internal long SpawnAfterMilliseconds{get;init;}
    /// <summary>"contacts" only: the events sent once the person is known (<c>@entity</c>), in order.</summary>
    internal IReadOnlyList<ScenarioEventTemplate> TargetEvents{get;init;}=[];
    /// <summary>"contacts" only: the event re-sent at most every second while the person lives (null: none).</summary>
    internal ScenarioEventTemplate? Repeat{get;init;}
    /// <summary>"contacts" only: the events sent with the delivery (besides the scripted signal, completion and objectives).</summary>
    internal IReadOnlyList<ScenarioEventTemplate> Handover{get;init;}=[];
    /// <summary>"contacts" only: the request that makes a reported settlement NPC (<c>@entity</c>) the person (null: none).</summary>
    internal ScenarioEventTemplate? Promote{get;init;}
    private IEnumerable<ScenarioEventTemplate> All=>(Start?.Batches.SelectMany(b=>b.Events)??[]).Concat(Spawns).Concat(TargetTag is null?[]:[TargetTag]).Concat(TargetEvents)
        .Concat(Repeat is null?[]:[Repeat]).Concat(Handover).Concat(Promote is null?[]:[Promote]);
    /// <summary>Some event needs the AiOverride seed (<c>@seed</c> or <see cref="ScenarioReplayTemplates.SeedText"/>).</summary>
    internal bool UsesSeed=>All.Any(e=>e.Uses(TokenName.Seed));
    /// <summary>Some event needs the delivered item or the giver's creation data.</summary>
    internal bool UsesItem=>All.Any(e=>e.UsesText(ScenarioReplayTemplates.ItemText));
    internal bool UsesGiver=>All.Any(e=>e.UsesText(ScenarioReplayTemplates.GiverText));
}
