using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// One recorded operation start (OPERATIONS.md section 5b): the official RPC105 start reply and the recorded part of the RPC120 reply group
/// (RPC108, RPC110, RPC107 in captured order) of one solo run, for one template at one site (the system the runner and the megaship were placed
/// in). Served with the request id and the operation id replaced, nothing else (EVIDENCE: the two solo RPC107 samples differ only in the
/// operation id and the 13 site placements; RPC110 only in the operation id). RPC109, the member list, is not recorded: it carries commander
/// identity and is built from the local commander.
/// </summary>
internal sealed record NativeOperationStartRecord(string Template,ulong System,EdServerOperationStart Start,IReadOnlyList<NativeMissionReply> Data)
{
    /// <summary>The recorded stage scenarios of this run (slice 5; null = a pack built before slice 5: no stage is served).</summary>
    internal NativeOperationStages? Stages{get;init;}
}

/// <summary>
/// The role of a recorded stage scenario (OPERATIONS.md section 5d; EVIDENCE: runs 1 and 2 of full-20261101-072857, every RPC148 pushed by the
/// server without an RPC136 request).
/// <list type="bullet">
/// <item><see cref="Brief"/>: Operation_StartBrief, started on the commander's first island at the runner (2 of 2).</item>
/// <item><see cref="Transit"/>: Operation_BlankStage, started on the first island at the megaship while the stage was 0 (2 of 2).</item>
/// <item><see cref="Arrival"/>: Operation_Defend_Megaship_001 started 1.0 s after the transit opener, with RPC108 (stage 1) and RPC110 (2 of 2).</item>
/// <item><see cref="Direct"/>: the same stage scenario started again on an island docked at the megaship, without RPC108 (2 of 2, run 2 only).</item>
/// </list>
/// </summary>
internal enum NativeOperationScenarioRole{Brief,Transit,Arrival,Direct,Chain}

/// <summary>What starts a chain stage (OPERATIONS.md section 8; operations_pack.py chain_entries).</summary>
internal enum NativeOperationStartTrigger
{
    /// <summary>The first island at the runner (the brief; EVIDENCE 2 of 2 joined runs).</summary>
    Runner,
    /// <summary>An island request at the stage's frame, nearer the stage position than the runner (the drop at the site; EVIDENCE 2 of 2).</summary>
    Site,
    /// <summary>The recorded delay after the previous stage started (the wing drove it: POLICY timed).</summary>
    After,
    /// <summary>The recorded delay after the first report carrying the undock state since the previous stage started (EVIDENCE 1 of 1).</summary>
    Undock,
}

/// <summary>A chain stage's start trigger, the island frame of a site start, the server's stop of it (ms after the next stage started; null: never
/// by the server) and its RPC110 updates (ms since its start).</summary>
internal sealed record NativeOperationChainStart(NativeOperationStartTrigger On,long Milliseconds,ulong Frame,long? StopMilliseconds,
    IReadOnlyList<(long Milliseconds,NativeMissionReply Reply)> Wings);

/// <summary>The recorded completion of a chain (RPC108 stage, RPC114 reward JSON without the commander's balance, the last stage's stop after it).</summary>
internal sealed record NativeOperationCompletion(uint Stage,string Reward,long? StopMilliseconds);

/// <summary>One recorded stage scenario: role, scenario name, its stage index, the RPC148 position (the frame is the start placement's) and the
/// recorded RPC150 events after the opener as a replay template (session values tokenized).</summary>
internal sealed record NativeOperationScenario(NativeOperationScenarioRole Role,string Name,uint Stage,double X,double Y,double Z,ScenarioReplayTemplate Template)
{
    /// <summary>A chain stage's start (role <see cref="NativeOperationScenarioRole.Chain"/>); null for the role stages.</summary>
    internal NativeOperationChainStart? Chain{get;init;}
}

internal sealed record NativeOperationStages(IReadOnlyList<NativeOperationScenario> Scenarios)
{
    internal NativeOperationScenario? Find(NativeOperationScenarioRole role)=>Scenarios.FirstOrDefault(scenario=>scenario.Role==role);
    /// <summary>The chain stages in recorded order (a joined-run start); empty for the role stages of a solo start.</summary>
    internal IReadOnlyList<NativeOperationScenario> Chain=>Scenarios.Where(scenario=>scenario.Role==NativeOperationScenarioRole.Chain).ToArray();
    /// <summary>The chain's recorded completion (null: none recorded).</summary>
    internal NativeOperationCompletion? Completion{get;init;}
    /// <summary>Recorded events the chain filter dropped (other members, other session entities), for the log.</summary>
    internal int Dropped{get;init;}
}

/// <summary>
/// The deploy-supplied private Operations pack (<c>edo-operations/1</c>, opt-in <see cref="NativeOperationsServices.OptInVariable"/> = its path),
/// built from the owner's capture by <c>testing_tools/living-world/backend/operations_pack.py</c> and never committed (it holds captured
/// payloads). Members:
/// <list type="bullet">
/// <item><c>catalogue</c>: {bits, payload hex} of one captured RPC103/RPC104 reply (method byte included); its 32 template records are served,
/// its per-player system lists are not.</item>
/// <item><c>details</c> (optional): the captured <c>operations/available/details</c> texts, {template: {name, description, objectives,
/// requiredequipment}}.</item>
/// <item><c>starts</c>: [{template, system, replies: [{bits, payload hex}...], stages}], replies[0] = RPC105, then RPC108/110/107 (no RPC109).</item>
/// <item><c>starts[].stages</c> (optional, slice 5; packs built before it load without stages): the run's stage scenarios
/// (<see cref="ParseStages"/>).</item>
/// </list>
/// The optional root member <c>clientBuild</c> names the client the pack was recorded on (<see cref="ScenarioEventKinds"/>; absent = 334925): the stage events are
/// converted to the 4.5 event numbers after the bit-exact check against the recording.
/// Every member is validated at load; a pack that fails is refused whole (the host then serves the lobby slice only and logs why).
/// </summary>
internal sealed class NativeOperationsPack
{
    internal const string Format="edo-operations/1";
    private const int MaximumPackBytes=8<<20,MaximumStarts=64,MaximumTextLength=16384;
    private static readonly byte[] DataMethods=[EdServerOperationsStartCodec.StageReplyMethod,EdServerOperationsStartCodec.WingReplyMethod,
        EdServerOperationsStartCodec.DataReplyMethod];

    /// <summary>The captured template records, each with an empty system list.</summary>
    internal IReadOnlyList<EdServerOperationTemplate> Templates{get;}
    internal IReadOnlyDictionary<string,IReadOnlyList<string>>? Details{get;}
    internal IReadOnlyList<NativeOperationStartRecord> Starts{get;}

    internal NativeOperationsPack(IReadOnlyList<EdServerOperationTemplate> templates,IReadOnlyDictionary<string,IReadOnlyList<string>>? details,
        IReadOnlyList<NativeOperationStartRecord> starts){Templates=templates;Details=details;Starts=starts;}

    /// <summary>The recorded start of <paramref name="template"/> at <paramref name="system"/>, if any.</summary>
    internal NativeOperationStartRecord? Start(string template,ulong system)=>Starts.FirstOrDefault(start=>start.Template==template&&start.System==system);
    /// <summary>The recorded sites of <paramref name="template"/> (empty: the template cannot be started).</summary>
    internal IReadOnlyList<ulong> Sites(string template)=>Starts.Where(start=>start.Template==template).Select(start=>start.System).Distinct().ToArray();

    internal static NativeOperationsPack Load(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new InvalidDataException("The Operations pack does not exist.");
        if(info.Length>MaximumPackBytes)throw new InvalidDataException("The Operations pack exceeds its bound.");
        return Parse(File.ReadAllBytes(path));
    }

    internal static NativeOperationsPack Parse(ReadOnlySpan<byte> json)
    {
        using var document=JsonDocument.Parse(json.ToArray());
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format)
            throw new InvalidDataException("Not an "+Format+" pack.");
        var build=ScenarioEventKinds.BuildOf(root);
        var known=NativeOperationsServices.Templates.ToHashSet(StringComparer.Ordinal);

        var (catalogueBits,cataloguePayload)=Payload(root.GetProperty("catalogue"));
        var (_,_,catalogue)=EdServerOperationsCatalogueCodec.ReadReply(cataloguePayload,catalogueBits);
        if(catalogue.Version!=LocalReplicationApplication.OperationsTemplateVersion)throw new InvalidDataException("The pack catalogue has another template version.");
        var templates=catalogue.Templates.Select(template=>template with{Systems=[]}).ToArray();
        if(templates.Length==0||templates.Any(template=>!known.Contains(template.Name.ToString()))
            ||templates.Select(template=>template.Name.ToString()).Distinct(StringComparer.Ordinal).Count()!=templates.Length)
            throw new InvalidDataException("The pack catalogue names an unknown or repeated template.");

        Dictionary<string,IReadOnlyList<string>>? details=null;
        if(root.TryGetProperty("details",out var detailElement)&&detailElement.ValueKind!=JsonValueKind.Null)
        {
            details=new(StringComparer.Ordinal);
            foreach(var entry in detailElement.EnumerateObject())
            {
                if(!known.Contains(entry.Name))throw new InvalidDataException("The pack details name an unknown template.");
                details[entry.Name]=NativeOperationsServices.DetailMembers.Select(member=>
                {
                    var text=entry.Value.GetProperty(member).GetString()??throw new InvalidDataException("A pack detail text is null.");
                    return text.Length<=MaximumTextLength?text:throw new InvalidDataException("A pack detail text exceeds its bound.");
                }).ToArray();
            }
        }

        var starts=new List<NativeOperationStartRecord>();
        foreach(var element in root.GetProperty("starts").EnumerateArray())
        {
            if(starts.Count==MaximumStarts)throw new InvalidDataException("The pack has too many starts.");
            var template=element.GetProperty("template").GetString()??"";
            if(!known.Contains(template))throw new InvalidDataException("A pack start names an unknown template.");
            var system=element.GetProperty("system").GetUInt64();
            var replies=element.GetProperty("replies").EnumerateArray().Select(Payload).ToArray();
            if(replies.Length!=1+DataMethods.Length)throw new InvalidDataException("A pack start needs RPC105, RPC108, RPC110 and RPC107.");
            var start=EdServerOperationsStartCodec.ReadStart(replies[0].Payload,replies[0].Bits);
            if(start.Template.ToString()!=template||start.System!=system||start.Version!=LocalReplicationApplication.OperationsTemplateVersion
                ||start.Systems.Count==0||start.Systems[0].System!=system)
                throw new InvalidDataException("A pack start reply does not match its template and system.");
            // The served RPC105 is re-encoded from this record: it must reproduce the recorded reply bit for bit (and fit the writer's bounds).
            try
            {
                using var again=EdServerOperationsStartCodec.WriteStart(start);
                if(again.PayloadBits!=replies[0].Bits||!again.CopyPayload().AsSpan().SequenceEqual(replies[0].Payload))
                    throw new InvalidDataException("A pack start reply does not re-encode exactly.");
            }
            catch(ArgumentException error){throw new InvalidDataException("A pack start reply exceeds the start writer's bounds.",error);}
            var data=new NativeMissionReply[DataMethods.Length];
            for(var i=0;i<data.Length;i++)
            {
                var (bits,payload)=replies[i+1];
                if(payload.Length==0||payload[0]!=DataMethods[i]||bits>EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits
                    ||EdServerOperationsStartCodec.OperationOf(payload,bits)!=start.OperationId)
                    throw new InvalidDataException("A pack start data reply is out of order or names another operation.");
                data[i]=new(bits,payload);
            }
            NativeOperationStages? stages=null;
            if(element.TryGetProperty("stages",out var stageElement)&&stageElement.ValueKind!=JsonValueKind.Null)
                stages=ParseStages(stageElement,build,element.TryGetProperty("completion",out var completion)&&completion.ValueKind!=JsonValueKind.Null?completion:null);
            starts.Add(new(template,system,start,data){Stages=stages});
        }
        if(starts.GroupBy(start=>(start.Template,start.System)).Any(group=>group.Count()>1))throw new InvalidDataException("A pack site is recorded twice.");
        return new(templates,details,starts);
    }

    /// <summary>The value operations_pack.py writes in place of the recorded commander id in every copied RPC150 (REQUESTER_SENTINEL); it
    /// becomes the <c>@requester</c> token, i.e. the local commander.</summary>
    internal const ulong RequesterSentinel=0x7E57_0000_0000_C0DE;
    /// <summary>EVIDENCE (2 of 2): the brief's undock line followed, by 4.08 s and 3.98 s, the first client report carrying an object state of
    /// this kind (the commander's ship leaving the runner's pad; no other report of runs 1 and 2 carries it).</summary>
    internal const byte UndockStateKind=12;
    /// <summary>The value operations_pack.py writes in place of every other wing member's commander id in a joined run's chain (OTHER_SENTINEL):
    /// the objectives, list entries and events that name it are dropped at load (<see cref="Solo"/>).</summary>
    internal const ulong OtherMemberSentinel=0x7E57_0000_0000_0B7E;
    /// <summary>The report-gate value of a chain batch that waits for the completion (the extraction dock), not for a report state.</summary>
    internal const byte CompletionGate=255;
    private const int MaximumStageScenarios=8;
    private const uint MaximumStage=64;
    /// <summary>Bounds of a chain stage (run 1 of full-20261113-023323: 55 batches, 103 events, objective ids over a span of 176 in one stage,
    /// up to 80 message ids in one batch).</summary>
    internal const int MaximumChainBatches=160,ChainCounterSpan=256,ChainObjectiveSpan=1024,MaximumChainWings=8;

    /// <summary>
    /// The optional <c>stages</c> member of a start (slice 5): [{role, name, scenario, stage, position [x,y,z], batches: [{ms, trigger
    /// ("start"/"undock"), triggerMs, events: [{bits, payload hex}]}]}], RPC150 payloads with the method byte and the commander id replaced by
    /// <see cref="RequesterSentinel"/>. Each scenario becomes a <see cref="ScenarioReplayTemplate"/>: the recorded opener (kind 84 with the
    /// requester only) is dropped, because the scenario authority sends its own on subscribe, and the batch times count from it (or from the
    /// first batch when the recording had none); an "undock" batch waits for the undock report instead. Session values become tokens and
    /// every event must re-encode bit for bit from its tokens with the recorded values, or the pack is refused.
    /// A joined-run start (slice 6b) carries role "chain" entries instead, every one in recorded order, each with frame, start {on, ms}, stopMs,
    /// wings [{ms, bits, payload}] (RPC110) and batches whose trigger may also be "complete"; the start may carry <c>completion</c> {stage, reward,
    /// stopMs}. Chain events are made solo first (<see cref="Solo"/>) and tokenized against one objective base per stage.
    /// </summary>
    private static NativeOperationStages ParseStages(JsonElement element,int build,JsonElement? completionElement)
    {
        if(element.ValueKind!=JsonValueKind.Array||element.GetArrayLength() is 0 or >MaximumStageScenarios)
            throw new InvalidDataException("The pack stages are not a bounded list.");
        var scenarios=new List<NativeOperationScenario>();var dropped=0;
        foreach(var item in element.EnumerateArray())
        {
            var role=item.GetProperty("role").GetString() switch
            {
                "brief"=>NativeOperationScenarioRole.Brief,"transit"=>NativeOperationScenarioRole.Transit,"arrival"=>NativeOperationScenarioRole.Arrival,
                "direct"=>NativeOperationScenarioRole.Direct,"chain"=>NativeOperationScenarioRole.Chain,_=>throw new InvalidDataException("A pack stage names an unknown role."),
            };
            var chain=role==NativeOperationScenarioRole.Chain;
            if(!chain&&scenarios.Any(scenario=>scenario.Role==role))throw new InvalidDataException("A pack stage role is recorded twice.");
            if(scenarios.Count>0&&(scenarios[0].Role==NativeOperationScenarioRole.Chain)!=chain)throw new InvalidDataException("A pack mixes chain and role stages.");
            var name=item.GetProperty("name").GetString()??"";
            if(name.Length is 0 or >EdServerOperationsStartCodec.MaximumTemplateBytes||name.Any(c=>c is <' ' or >'~'))
                throw new InvalidDataException("A pack stage scenario name is invalid.");
            var recorded=item.GetProperty("scenario").GetUInt64();
            var stage=item.GetProperty("stage").GetUInt32();
            if(stage>MaximumStage||!chain&&(role is NativeOperationScenarioRole.Arrival or NativeOperationScenarioRole.Direct)!=(stage>0))
                throw new InvalidDataException("A pack stage index does not fit its role.");
            var position=item.GetProperty("position");
            if(position.ValueKind!=JsonValueKind.Array||position.GetArrayLength()!=3)throw new InvalidDataException("A pack stage position is invalid.");
            var xyz=position.EnumerateArray().Select(value=>value.GetDouble()).ToArray();
            if(xyz.Any(value=>!double.IsFinite(value)))throw new InvalidDataException("A pack stage position is invalid.");
            var (batches,lost)=Batches(item.GetProperty("batches"),recorded,chain,chain?Milliseconds(item,"subscribedMs")??0:null);dropped+=lost;
            // The batches passed their check against the recorded bytes: from here on they carry the served client's event numbers.
            batches=batches.Select(batch=>batch with{Events=batch.Events.Select(e=>ScenarioEventKinds.FromRecording(e,build)).ToArray()}).ToList();
            scenarios.Add(new(role,name,stage,xyz[0],xyz[1],xyz[2],new(name,batches){SharedObjectives=chain}){Chain=chain?ChainStart(item,scenarios.Count==0):null});
        }
        if(scenarios.Where(s=>s.Role is NativeOperationScenarioRole.Arrival or NativeOperationScenarioRole.Direct).Select(s=>(s.Name,s.Stage)).Distinct().Count()>1)
            throw new InvalidDataException("The pack's arrival and direct stage scenarios differ.");
        if(scenarios.Zip(scenarios.Skip(1)).Any(pair=>pair.Second.Stage<pair.First.Stage))throw new InvalidDataException("A pack chain stage goes back.");
        NativeOperationCompletion? completion=null;
        if(completionElement is {} c)
        {
            if(scenarios[0].Role!=NativeOperationScenarioRole.Chain)throw new InvalidDataException("A pack completion needs a chain.");
            var stage=c.GetProperty("stage").GetUInt32();
            var reward=c.GetProperty("reward").GetString()??"";
            if(stage>MaximumStage||stage<scenarios[^1].Stage||reward.Length is 0 or >EdServerOperationsStartCodec.MaximumCompletionBytes-64)
                throw new InvalidDataException("A pack completion is out of range.");
            if(System.Text.Json.Nodes.JsonNode.Parse(reward) is not System.Text.Json.Nodes.JsonObject reward_||reward_.ContainsKey("credits"))
                throw new InvalidDataException("A pack completion reward is not an object without the balance.");
            completion=new(stage,reward,Milliseconds(c,"stopMs"));
        }
        return new(scenarios){Completion=completion,Dropped=dropped};
    }

    private static long? Milliseconds(JsonElement element,string name)
    {
        if(!element.TryGetProperty(name,out var value)||value.ValueKind==JsonValueKind.Null)return null;
        var ms=value.GetInt64();
        return ms is <0 or >ScenarioReplayTemplates.MaximumAfterMilliseconds?throw new InvalidDataException("A pack chain delay is out of range."):ms;
    }

    private static NativeOperationChainStart ChainStart(JsonElement item,bool first)
    {
        var start=item.GetProperty("start");
        var on=start.GetProperty("on").GetString() switch
        {
            "runner"=>NativeOperationStartTrigger.Runner,"site"=>NativeOperationStartTrigger.Site,"after"=>NativeOperationStartTrigger.After,
            "undock"=>NativeOperationStartTrigger.Undock,_=>throw new InvalidDataException("A pack chain start trigger is unknown."),
        };
        if(first!=(on==NativeOperationStartTrigger.Runner))throw new InvalidDataException("A pack chain starts at the runner first, and only there.");
        var frame=item.GetProperty("frame").GetUInt64();
        if((on is NativeOperationStartTrigger.Runner or NativeOperationStartTrigger.Site)&&(frame&0x007F_FFFF_FFFF_FFFFUL)==0)
            throw new InvalidDataException("A pack chain island start has no frame.");
        var wings=new List<(long,NativeMissionReply)>();
        if(item.TryGetProperty("wings",out var list)&&list.ValueKind==JsonValueKind.Array)
        {
            if(list.GetArrayLength()>MaximumChainWings)throw new InvalidDataException("A pack chain stage has too many RPC110 updates.");
            long previous=0;
            foreach(var wing in list.EnumerateArray())
            {
                var ms=Milliseconds(wing,"ms")??0;var (bits,payload)=Payload(wing);
                if(ms<previous||payload[0]!=EdServerOperationsStartCodec.WingReplyMethod||bits<8+32)throw new InvalidDataException("A pack chain RPC110 update is invalid.");
                previous=ms;wings.Add((ms,new NativeMissionReply(bits,payload)));
            }
        }
        return new(on,Milliseconds(start,"ms")??0,frame,Milliseconds(item,"stopMs"),wings);
    }

    private static (IReadOnlyList<ScenarioReplayBatch> Batches,int Dropped) Batches(JsonElement element,ulong recorded,bool chain,long? subscribed)
    {
        if(element.ValueKind!=JsonValueKind.Array||element.GetArrayLength()>(chain?MaximumChainBatches:ScenarioReplayTemplates.MaximumBatches+1))
            throw new InvalidDataException("A pack stage has too many batches.");
        var raw=new List<(long Ms,byte? Gate,long TriggerMs,List<(int Bits,byte[] Payload,ScenarioEvent Event)> Events)>();
        long previous=0;var dropped=0;
        foreach(var batch in element.EnumerateArray())
        {
            var ms=batch.GetProperty("ms").GetInt64();
            if(ms<previous||ms>ScenarioReplayTemplates.MaximumAfterMilliseconds)throw new InvalidDataException("A pack stage batch time is out of order.");
            previous=ms;
            byte? gate=batch.GetProperty("trigger").GetString() switch
            {
                "start"=>null,"undock"=>UndockStateKind,"complete" when chain=>CompletionGate,_=>throw new InvalidDataException("A pack stage batch trigger is unknown."),
            };
            var triggerMs=gate is null?0:batch.GetProperty("triggerMs").GetInt64();
            if(triggerMs is <0 or >ScenarioReplayTemplates.MaximumAfterMilliseconds)throw new InvalidDataException("A pack stage trigger delay is out of range.");
            var events=batch.GetProperty("events");
            if(events.ValueKind!=JsonValueKind.Array||events.GetArrayLength() is 0 or >ScenarioReplayTemplates.MaximumEvents)
                throw new InvalidDataException("A pack stage batch has no or too many events.");
            var list=new List<(int,byte[],ScenarioEvent)>();
            var tagged=false;
            foreach(var value in events.EnumerateArray())
            {
                var (bits,payload)=Payload(value);
                if(payload[0]!=EdServerScenarioChannelCodec.EventMethod)throw new InvalidDataException("A pack stage event is not an RPC150.");
                var decoded=EdServerScenarioChannelCodec.ReadEvent(payload,bits);
                if(decoded.Scenario!=recorded)throw new InvalidDataException("A pack stage event names another scenario.");
                if(chain)
                {
                    // A joined run: only this commander's share of the event is kept; one avatar tag per batch (every k9 of a batch tags one
                    // member's ship the same way; offline the only ship is the commander's).
                    if(Solo(decoded) is not {} solo||solo.Kind==AvatarTagKind&&tagged){dropped++;continue;}
                    tagged|=solo.Kind==AvatarTagKind;
                    if(!ReferenceEquals(solo,decoded))
                    {
                        using var again=EdServerScenarioChannelCodec.CreateEvent(1,solo);
                        (bits,payload,decoded)=(again.PayloadBits,again.CopyPayload(),solo);
                    }
                }
                else if(ContainsOther(decoded))throw new InvalidDataException("A pack role stage names another wing member.");
                list.Add((bits,payload,decoded));
            }
            raw.Add((ms,gate,triggerMs,list));
        }
        var result=new List<ScenarioReplayBatch>();
        if(raw.Count==0)return (result,dropped);
        // The authority's own opener replaces the recorded one (the same event: kind 84, bag {Ids[5] = requester}, nothing else).
        // A chain stage counts from the client's recorded subscribe (the opener; batch times are ms since the RPC148 there), a role stage from its first batch.
        var origin=subscribed??raw[0].Ms;
        if(raw[0].Events.Count>0&&IsOpener(raw[0].Events[0].Event))raw[0].Events.RemoveAt(0);
        (ulong Counter,ulong Objective) spans=chain?((ulong)ChainCounterSpan,(ulong)ChainObjectiveSpan):((ulong)ScenarioReplayTemplates.CounterSpan,(ulong)ScenarioReplayTemplates.ObjectiveSpan);
        // A chain stage's objectives live across its batches: one base for the whole stage (the smallest objective id of any batch).
        ulong? shared=chain?SharedObjectiveBase(raw.Where(b=>b.Events.Count>0).SelectMany(b=>ObjectiveCandidates(b.Events,recorded,spans.Counter)).ToArray(),spans.Objective):null;
        foreach(var (ms,gate,triggerMs,events) in raw)
        {
            if(events.Count==0)continue;
            result.Add(new(gate is null?Math.Max(0,ms-origin):triggerMs,Tokenize(events,recorded,spans,shared)){AfterReportState=gate});
        }
        if(result.Count>(chain?MaximumChainBatches:ScenarioReplayTemplates.MaximumBatches))throw new InvalidDataException("A pack stage has too many batches.");
        return (result,dropped);
    }

    /// <summary>The scenario event kind that tags a commander's ship (bag Ids key 8; OPERATIONS.md 5d).</summary>
    private const byte AvatarTagKind=9;
    /// <summary>The scenario event kind "Jump Now" (bag Ids key 8 = an entity of the recording client's own session; full-20261113-023323 run 1,
    /// 10 events as the stage moved to the extraction): those entities do not exist in another session.</summary>
    private const byte SessionEntityKind=18;

    private static bool ContainsOther(ScenarioEvent e)=>Ids(e).Contains(OtherMemberSentinel);
    private static IEnumerable<ulong> Ids(ScenarioEvent e)=>new[]{e.Message}.Concat(e.Bag.Ids.Select(x=>x.Value)).Concat(e.Bag.IdLists.SelectMany(x=>x.Value))
        .Concat(e.Bag.Poses.Select(x=>x.Value.Anchor)).Concat(e.References.SelectMany(r=>new[]{r.First,r.Second}))
        .Concat(e.Objects.SelectMany(o=>new[]{o.First,o.Second,o.Third,o.Fourth,o.Id}.Concat(o.IdsA).Concat(o.IdsB).Concat(o.Optional is {} opt?[opt.Id]:[])));

    /// <summary>
    /// The local commander's share of a joined run's event (POLICY: offline the commander is the operation's only member; EVIDENCE for the
    /// shapes: run 1 of full-20261113-023323): objectives assigned to another member (an object whose ids name <see cref="OtherMemberSentinel"/>)
    /// are dropped, with each reference only they used; entries naming another member are dropped from a bag id list together with the same
    /// positions of every other id list of the same length (the extraction team list: commanders and their entities in parallel); an event
    /// still naming another member (bag ids, the message, a pose) or one whose objectives were all another member's is dropped (null), as is a
    /// "Jump Now" event (it names an entity of the recording session). Unchanged events are returned as they are.
    /// </summary>
    internal static ScenarioEvent? Solo(ScenarioEvent e)
    {
        if(e.Kind==SessionEntityKind&&e.Bag.Ids.Any(x=>x.Key==8))return null;
        if(!ContainsOther(e))return e;
        var objects=e.Objects.Where(o=>!new[]{o.First,o.Second,o.Third,o.Fourth,o.Id}.Concat(o.IdsA).Concat(o.IdsB).Concat(o.Optional is {} opt?[opt.Id]:[])
            .Contains(OtherMemberSentinel)).ToArray();
        if(e.Objects.Count>0&&objects.Length==0)return null;
        var removed=e.Objects.Except(objects).SelectMany(o=>new[]{o.First,o.Third}).ToHashSet();
        var kept=objects.SelectMany(o=>new[]{o.First,o.Second,o.Third,o.Fourth,o.Id}).ToHashSet();
        var references=e.References.Where(r=>!(removed.Contains(r.First)&&!kept.Contains(r.First))&&r.First!=OtherMemberSentinel&&r.Second!=OtherMemberSentinel).ToArray();
        var lists=e.Bag.IdLists;
        foreach(var list in lists.Where(x=>x.Value.Contains(OtherMemberSentinel)).ToArray())
        {
            var length=list.Value.Count;
            var drop=Enumerable.Range(0,length).Where(i=>list.Value[i]==OtherMemberSentinel).ToHashSet();
            lists=lists.Select(x=>x.Value.Count==length?new ScenarioKeyed<IReadOnlyList<ulong>>(x.Key,x.Value.Where((_,i)=>!drop.Contains(i)).ToArray()):x).ToArray();
        }
        var solo=e with{Objects=objects,References=references,Bag=e.Bag with{IdLists=lists}};
        return ContainsOther(solo)?null:solo;
    }

    private static bool IsOpener(ScenarioEvent e)=>e.Kind==EdServerScenarioChannelCodec.OpenerKind&&e.References.Count==0&&e.Objects.Count==0
        &&e.Payload.Type==ScenarioEventPayload.None.Type&&e.Bag.Ids.Count==1&&e.Bag.Ids[0]==new ScenarioKeyed<ulong>(EdServerScenarioChannelCodec.RequesterKey,RequesterSentinel)
        &&e.Bag.Strings.Count+e.Bag.Numbers.Count+e.Bag.Signed.Count+e.Bag.Bytes.Count+e.Bag.StringLists.Count+e.Bag.NumberLists.Count+e.Bag.SignedLists.Count
            +e.Bag.ByteLists.Count+e.Bag.IdLists.Count+e.Bag.Poses.Count+e.Bag.Triples.Count==0;

    private static IEnumerable<ulong> ObjectiveIds(ScenarioEvent e)=>e.References.SelectMany(r=>new[]{r.First,r.Second})
        .Concat(e.Objects.SelectMany(o=>new[]{o.First,o.Second,o.Third,o.Fourth,o.Id}.Concat(o.IdsA).Concat(o.IdsB).Concat(o.Optional is {} opt?[opt.Id]:[])));
    private static IEnumerable<ulong> AllIds(ScenarioEvent e)=>new[]{e.Message}.Concat(e.Bag.Ids.Select(x=>x.Value)).Concat(e.Bag.IdLists.SelectMany(x=>x.Value))
        .Concat(e.Bag.Poses.Select(x=>x.Value.Anchor)).Concat(ObjectiveIds(e));
    private static bool Special(ulong value,ulong recorded)=>value is 0 or RequesterSentinel||value==recorded;
    private static HashSet<ulong> Avatars(IReadOnlyList<ScenarioEvent> all,ulong recorded)=>
        all.Where(e=>e.Kind==AvatarTagKind).SelectMany(e=>e.Bag.Ids.Where(x=>x.Key==8&&!Special(x.Value,recorded)).Select(x=>x.Value)).ToHashSet();
    private static Func<ulong,bool> Window(IReadOnlyList<ScenarioEvent> all,ulong span)
    {
        var low=all.Min(e=>e.Message);var high=all.Max(e=>e.Message);
        return value=>value<=high&&value>=(low>=span-1?low-(span-1):0)&&value is not 0;
    }
    /// <summary>The objective base of a chain stage: the smallest objective id of the cluster around the median objective id (ids within the span
    /// of it); 0 when the stage has none.</summary>
    private static ulong SharedObjectiveBase(IReadOnlyList<ulong> candidates,ulong span)
    {
        if(candidates.Count==0)return 0;
        var sorted=candidates.Order().ToArray();var median=sorted[sorted.Length/2];
        return sorted.Where(value=>value<=median&&median-value<span).Min();
    }
    /// <summary>The objective ids of one batch: identifiers of references and objects outside its message window, not special, not the avatar.</summary>
    private static IEnumerable<ulong> ObjectiveCandidates(IReadOnlyList<(int Bits,byte[] Payload,ScenarioEvent Event)> events,ulong recorded,ulong counterSpan)
    {
        var all=events.Select(e=>e.Event).ToArray();var avatars=Avatars(all,recorded);var inWindow=Window(all,counterSpan);
        return all.SelectMany(ObjectiveIds).Where(value=>!Special(value,recorded)&&!avatars.Contains(value)&&!inWindow(value)).ToArray();
    }

    /// <summary>
    /// The recorded events of one batch as templates. Tokens (EVIDENCE: every RPC150 of runs 1 and 2 decodes to exactly these classes):
    /// <see cref="RequesterSentinel"/> = <c>@requester</c>; the recorded scenario id = <c>@scenario</c>; the Ids key 8 of a kind-9 event (the
    /// commander's ship, equal to the root Ids key 0 of the client's latest report in 3 of 3) = <c>@avatar</c>; every identifier in the batch's
    /// message-id window (the message ids and the key-15 ids just below them) = <c>@counter+N</c>; the remaining non-zero identifiers of the
    /// references and objects (the objective ids) = <c>@objective+N</c> from the batch's smallest one, or from <paramref name="shared"/> (a chain
    /// stage: one base for the stage); anything else stays the recorded literal (site values such as the team faction ids, which the authority
    /// maps onto the operation system's factions when it sends them). The batch must re-encode bit for bit from its tokens with the recorded values.
    /// </summary>
    private static IReadOnlyList<ScenarioEventTemplate> Tokenize(IReadOnlyList<(int Bits,byte[] Payload,ScenarioEvent Event)> events,ulong recorded,
        (ulong Counter,ulong Objective) spans,ulong? shared)
    {
        var all=events.Select(e=>e.Event).ToArray();
        var span=spans.Counter;
        var inWindow=Window(all,span);
        bool IsSpecial(ulong value)=>Special(value,recorded);
        var avatars=Avatars(all,recorded);
        if(avatars.Count>1)throw new InvalidDataException("A pack stage batch names two avatars.");
        var counters=all.SelectMany(AllIds).Where(value=>!IsSpecial(value)&&!avatars.Contains(value)&&inWindow(value)).ToArray();
        if(counters.Length==0)throw new InvalidDataException("A pack stage batch has no message id.");
        var counterBase=counters.Min();
        var candidates=ObjectiveCandidates(events,recorded,span).ToArray();
        // A chain stage: only the stage's objective cluster is tokenized; other ids in objective fields (the LUASC code objectives carry one far
        // outside it, 3 of 3 in run 1) stay literal.
        var objectives=shared is {} sharedBase?candidates.Where(value=>value>=sharedBase&&value-sharedBase<spans.Objective).ToArray():candidates;
        var objectiveSet=objectives.ToHashSet();
        var objectiveBase=shared??(objectives.Length>0?objectives.Min():0);
        if(objectives.Any(value=>value<objectiveBase||value-objectiveBase>=spans.Objective))
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,$"A pack stage batch's objective ids exceed the objective span ({all.Length} events, kinds {string.Join(",",all.Select(e=>e.Kind))}, below base {objectives.Count(v=>v<objectiveBase)}, widest offset {(objectives.Where(v=>v>=objectiveBase).Select(v=>v-objectiveBase).DefaultIfEmpty(0UL).Max()>>10)}K)."));
        ScenarioToken Token(ulong value)
        {
            if(value==RequesterSentinel)return new(TokenName.Requester,0);
            if(value==recorded&&value!=0)return new(TokenName.Scenario,0);
            if(avatars.Contains(value))return new(TokenName.Avatar,0);
            if(inWindow(value))
                return value-counterBase<span?new(TokenName.Counter,value-counterBase):throw new InvalidDataException("A pack stage batch's message ids exceed the counter span.");
            return new(TokenName.Literal,value);
        }
        ScenarioToken Objective(ulong value)=>objectiveSet.Contains(value)?new(TokenName.Objective,value-objectiveBase):Token(value);
        static (byte Key,T Value)[] K<T>(IReadOnlyList<ScenarioKeyed<T>> list)=>list.Select(x=>(x.Key,x.Value)).ToArray();
        var templates=new List<ScenarioEventTemplate>();
        foreach(var (bits,payload,e) in events)
        {
            var message=Token(e.Message);
            if(message.Name!=TokenName.Counter)throw new InvalidDataException("A pack stage event's message id is not a counter.");
            var bag=new ScenarioBagTemplate(K(e.Bag.Strings),K(e.Bag.Numbers),K(e.Bag.Signed),K(e.Bag.Bytes),e.Bag.Ids.Select(x=>(x.Key,Token(x.Value))).ToArray(),
                e.Bag.StringLists.Select(x=>(x.Key,x.Value)).ToArray(),K(e.Bag.NumberLists),K(e.Bag.SignedLists),K(e.Bag.ByteLists),
                e.Bag.IdLists.Select(x=>(x.Key,(IReadOnlyList<ScenarioToken>)x.Value.Select(Token).ToArray())).ToArray(),K(e.Bag.Triples),
                e.Bag.Poses.Select(x=>(x.Key,new ScenarioPoseTemplate(Token(x.Value.Anchor),[x.Value.X,x.Value.Y,x.Value.Z],[x.Value.RotX,x.Value.RotY,x.Value.RotZ],x.Value.Flag))).ToArray());
            var template=new ScenarioEventTemplate(e.Kind,message,bag,e.Payload,
                e.References.Select(r=>new ScenarioReferenceTemplate(Objective(r.First),Objective(r.Second),r.Text,r.Detail,r.Number)).ToArray(),
                e.Objects.Select(o=>new ScenarioObjectTemplate(Objective(o.First),Objective(o.Second),Objective(o.Third),Objective(o.Fourth),o.ByteA,o.ByteB,o.ByteC,o.Name,
                    o.NumberA,o.NumberB,o.NumberC,o.Optional is {} opt?(opt.Number,Objective(opt.Id)):null,o.IdsA.Select(Objective).ToArray(),o.Text,Objective(o.Id),o.Flag,
                    o.IdsB.Select(Objective).ToArray(),o.Label,o.NumberD,o.Signed)).ToArray());
            // The recorded values must give the recorded bits back; the largest session values must still fit the call bound.
            var recordedContext=new ScenarioReplayContext(RequesterSentinel,recorded,0,0,0,0,counterBase,objectiveBase){Avatar=avatars.FirstOrDefault()};
            using(var again=EdServerScenarioChannelCodec.CreateEvent(1,template.Instantiate(recordedContext)))
                if(again.PayloadBits!=bits||!again.CopyPayload().AsSpan().SequenceEqual(payload))
                    throw new InvalidDataException("A pack stage event does not re-encode exactly from its tokens.");
            var probe=new ScenarioReplayContext(ulong.MaxValue,ulong.MaxValue,0,0,0,0,ulong.MaxValue-span,ulong.MaxValue-spans.Objective){Avatar=ulong.MaxValue};
            using(EdServerScenarioChannelCodec.CreateEvent(1,template.Instantiate(probe))){}
            templates.Add(template);
        }
        return templates;
    }

    private static (int Bits,byte[] Payload) Payload(JsonElement element)
    {
        var bits=element.GetProperty("bits").GetInt32();
        var payload=Convert.FromHexString(element.GetProperty("payload").GetString()??"");
        if(bits<8||bits>EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||payload.Length!=(bits+7)/8
            ||(bits%8!=0&&payload[^1]>>(bits%8)!=0))
            throw new InvalidDataException("A pack payload does not match its bit length.");
        return (bits,payload);
    }

    /// <summary>A pack summary for the log: counts and template names only (no payload, no position).</summary>
    internal string Describe()=>string.Create(CultureInfo.InvariantCulture,
        $"templates={Templates.Count} details={Details?.Count??0} starts={string.Join(",",Starts.Select(start=>start.Template))} stages={string.Join(",",
            Starts.Select(start=>start.Stages is {} stages?stages.Chain.Count>0
                ?$"chain{stages.Chain.Count}{(stages.Completion is null?"":"+completion")}(dropped {stages.Dropped})"
                :string.Join("+",stages.Scenarios.Select(s=>s.Role.ToString().ToLowerInvariant())):"none"))}");
}
