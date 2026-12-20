using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// One thing that happened in the world (NEWS-STATS.md section 5). Published by the module whose state changed, at the point it changed;
/// the module's own state stays the source of truth and the log is a derived, rebuildable feed (safe to lose).
/// <para><see cref="Id"/> is stable for one occurrence (it names the occurrence from the module's state: a conflict's start tick, a carrier's
/// jump count, a goal id and phase), so publishing the same occurrence again is a no-op. <see cref="Time"/> is the state's own time (tick,
/// arrival, goal start), never the moment it was observed when the state has one. <see cref="Scope"/> "" is public; otherwise the account id
/// whose commander alone may see it (personal progress such as an engineer unlock). <see cref="Payload"/> carries ids and short texts the
/// stories need; names of systems and markets are resolved when a story is written.</para>
/// </summary>
public sealed record WorldEvent(string Id,long Time,string Kind,ulong System,IReadOnlyList<string> Factions,IReadOnlyList<string> Powers,string Scope,
    IReadOnlyDictionary<string,string> Payload)
{
    internal string Value(string key)=>Payload.TryGetValue(key,out var value)?value:"";
    internal ulong Number(string key)=>ulong.TryParse(Value(key),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:0;
    internal bool VisibleTo(string account)=>Scope.Length==0||string.Equals(Scope,account,StringComparison.Ordinal);
}

/// <summary>
/// Where modules publish world events. Today: BGS (NativeBgsServices.Commit), community goals (NativeCommunityGoalServices.PublishLifecycle),
/// the owned carrier and engineer unlocks (<see cref="WorldEventSources.Observe"/>), Powerplay pack generations. Future simulations (NPC carrier
/// routes, Thargoid events, colonisation, market shortages) publish through the same sink; the kinds they will use are in <see cref="WorldEventKinds"/>.
/// </summary>
public interface IWorldEventSink
{
    /// <summary>Appends <paramref name="item"/> unless its id is already logged (or it is invalid, or older than everything a full log keeps).</summary>
    void Publish(WorldEvent item);
    /// <summary>True when an event with this id is logged (lets a publisher skip computing it again).</summary>
    bool Contains(string id);
}

/// <summary>Event kinds. Lowercase dotted; a kind without a story template is logged but never shown.</summary>
internal static class WorldEventKinds
{
    internal const string ConflictPending="bgs.conflict.pending",ConflictActive="bgs.conflict.active",ConflictEnded="bgs.conflict.ended";
    internal const string ExpansionPending="bgs.expansion.pending",ExpansionActive="bgs.expansion.active",ExpansionRecovering="bgs.expansion.recovering";
    internal const string RetreatPending="bgs.retreat.pending",RetreatActive="bgs.retreat.active",RetreatRecovering="bgs.retreat.recovering";
    internal const string FactionArrived="bgs.faction.arrived",FactionRetreated="bgs.faction.retreated",ControllerChanged="bgs.controller.changed";
    // Director orders share the CG lifecycle. A confirmed cargo sale can precede the first reward tier.
    internal const string GoalLaunched="cg.launched",GoalTier="cg.tier",GoalProgress="cg.progress",GoalConcluded="cg.concluded";
    internal const string CarrierCommissioned="carrier.commissioned",CarrierJumped="carrier.jumped",CarrierScheduled="carrier.jump.scheduled",
        CarrierCancelled="carrier.jump.cancelled",CarrierCountdown="carrier.arrival.countdown";
    internal const string EngineerUnlocked="engineer.unlocked";
    /// <summary>A ground conflict-zone run ended (NativeGroundZone.Ended): payload outcome, winner, loser, side, market, tier, time. No template yet.</summary>
    internal const string GroundZoneEnded="ground.zone.ended";
    /// <summary>Faction wars (docs/faction-wars/SPEC-2026-11-20.md 6.11): a story beat (payload title, text, a, b, asset, cause, chain, stage), a foothold
    /// campaign, a ruin and a liberation. Published only by a faction-war policy (EDO_FACTION_WARS on).</summary>
    internal const string FactionWarStory="fw.story",FactionWarFootholdStarted="fw.foothold.started",FactionWarFootholdArrived="fw.foothold.arrived",
        FactionWarRuin="fw.ruin",FactionWarLiberation="fw.liberation";
    /// <summary>A settlement changed hands by capture points (ONF-20, BgsModel.Point): payload faction (the new holder), loser (the owner before),
    /// market, cause (mercenary | retaken | background). Stories "settlement.&lt;cause&gt;".</summary>
    internal const string SettlementCaptured="settlement.captured";
    internal const string PowerplaySnapshot="powerplay.snapshot";
    /// <summary>Reserved for the NPC carrier routes branch (development, not merged): payload name, callsign, from, to. Templates exist.</summary>
    internal const string NpcCarrierArrived="carrier.npc.arrived",NpcCarrierDeparted="carrier.npc.departed";
    /// <summary>Reserved, no publisher yet (Powerplay is a static verbatim pack; markets have no event model): no template.</summary>
    internal const string PowerplayCycle="powerplay.cycle",PowerplayControl="powerplay.control",MarketShortage="market.shortage";
    /// <summary>The event director (docs/EVENT-DIRECTOR-SPEC.md 4.6): payload story (the template key), kd, tier, thread, prio, near (a reader system when it is not the target), false (a false rumour), gn (a GalNet story kept in the log).</summary>
    internal const string MarketGlut="market.glut",DirectorOnset="director.onset",DirectorRumour="director.rumour",DirectorResolved="director.resolved",DirectorTwist="director.twist";
    internal static bool Director(string kind)=>kind is MarketShortage or MarketGlut or DirectorOnset or DirectorRumour or DirectorResolved or DirectorTwist;
    /// <summary>The Thargoid war (EDO_NEWS_WORLD, NativeWorldNews; derived per read, never logged): the phase of the reader's system (payload thread) and one weekly GalNet report (payload invasion, controlled, alert, recovery: system names or ids, one per line, moreX=1 when cut).</summary>
    internal const string ThargoidAlert="thargoid.alert",ThargoidInvasion="thargoid.invasion",ThargoidControlled="thargoid.controlled",ThargoidRecovery="thargoid.recovery",ThargoidReport="thargoid.report";
    /// <summary>The war escalation's fronts (EDO_TW_ESCALATION, docs/TW-WAR-BOARDS-SPEC.md section 15.6; derived per read, never logged): sightings (Rumour), ships
    /// attacked (Incursion) and a repelled front (Local News of the system and GalNet), and one GalNet item per war stage a front reached (payload thread).</summary>
    internal const string ThargoidSighting="thargoid.sighting",ThargoidIncursion="thargoid.incursion",ThargoidRepelled="thargoid.repelled",
        ThargoidFrontAlert="thargoid.front.alert",ThargoidFrontInvasion="thargoid.front.invasion",ThargoidFrontControlled="thargoid.front.controlled",ThargoidFrontRecovery="thargoid.front.recovery";
    /// <summary>Colonisation milestones (EDO_NEWS_WORLD, NativeWorldNews; derived per read, scoped to the owner): payload thread, systemName, from (the origin system). <see cref="ColonyEstablished"/> also carries the payload station (colonisation slice 2).</summary>
    internal const string ColonyClaimed="colony.claimed",ColonyDeployed="colony.deployed",ColonyComplete="colony.complete",ColonyEstablished="colony.established";
    /// <summary>News hooks (EDO_NEWS_HOOKS, <see cref="NativeNewsHooks"/>; docs/news/NEWS-HOOKS.md). Logged: a faction's contract momentum over one BGS tick (payload faction, dir, big,
    /// pp, share, voice, thread), a notable mission completion (payload faction, group, kills, units, state, thread) and a contract breach (payload faction, group, thread).
    /// An intervention step (payload faction, step, galnet, thread) is built by <see cref="NativeNewsHooks.InterventionStep"/> for its future publisher.
    /// Derived per read, never logged: a faction state started or ended (payload faction, code, caused, voice, thread).</summary>
    internal const string FactionMomentum="bgs.momentum",MissionOutcome="mission.outcome",MissionBreach="mission.breach",InterventionStep="intervention.step",
        StateStarted="state.started",StateEnded="state.ended";
    internal static bool Hook(string kind)=>kind is FactionMomentum or MissionOutcome or MissionBreach or InterventionStep or StateStarted or StateEnded;
}

/// <summary>
/// The world-event log: <c>DatabaseState.WorldEvents</c>, a bounded list of JSON objects written inside the StateStore transaction of the
/// action that caused them (a failed action writes no event). Each entry is validated when read, never at load: an invalid entry is skipped
/// (and evicted first). At most <see cref="Maximum"/> entries; beyond it the oldest go, and an event older than every kept entry is refused,
/// so a publisher that re-derives an occurrence from state cannot bring an evicted event back as news.
/// </summary>
internal static class WorldEventLog
{
    internal const int Maximum=512,MaximumId=160,MaximumNames=8,MaximumName=160,MaximumPayload=24,MaximumKey=32,MaximumValue=1024;

    internal static IWorldEventSink Sink(DatabaseState state)=>new StateSink(state);
    /// <summary>
    /// Publishes into one transaction's state. The id index of the log is built once and rebuilt only when the list changed under it (another
    /// sink appended, or an eviction replaced the list), so a pass that republishes many known events decodes the log once.
    /// </summary>
    private sealed class StateSink(DatabaseState state):IWorldEventSink
    {
        private Index? index;
        public void Publish(WorldEvent item)=>WorldEventLog.Publish(state,item,Current());
        public bool Contains(string id)=>Current().Ids.ContainsKey(id);
        private Index Current()
        {
            var list=state.WorldEvents??=[];
            if(index is {} known&&ReferenceEquals(known.List,list)&&known.Count==list.Count)return known;
            return index=Index.Build(list);
        }
    }
    /// <summary>Valid entries of one list: id → time, and the indexes of invalid entries.</summary>
    internal sealed class Index(List<JsonElement> list,Dictionary<string,long> ids,List<int> invalid)
    {
        internal List<JsonElement> List=list;internal int Count=list.Count;internal readonly Dictionary<string,long> Ids=ids;internal readonly List<int> Invalid=invalid;
        internal static Index Build(List<JsonElement> list)
        {
            var ids=new Dictionary<string,long>(StringComparer.Ordinal);var invalid=new List<int>();
            for(var i=0;i<list.Count;i++)if(Decode(list[i]) is {} item&&ids.TryAdd(item.Id,item.Time)){}else invalid.Add(i);
            return new(list,ids,invalid);
        }
    }
    /// <summary>A sink that collects (tests, dry runs).</summary>
    internal sealed class ListSink:IWorldEventSink
    {
        internal readonly List<WorldEvent> Items=[];
        public void Publish(WorldEvent item){if(!Contains(item.Id))Items.Add(item);}
        public bool Contains(string id)=>Items.Any(value=>value.Id==id);
    }

    internal static bool Publish(DatabaseState state,WorldEvent item)=>Publish(state,item,Index.Build(state.WorldEvents??=[]));
    private static bool Publish(DatabaseState state,WorldEvent item,Index index)
    {
        if(!Valid(item))
        {
            OfflineDiagnostics.Current?.Write("warning","news","world.event.invalid","A world event was refused (invalid shape).",new Dictionary<string,string?>{["kind"]=Safe(item.Kind)});
            return false;
        }
        var list=state.WorldEvents??=[];
        if(!ReferenceEquals(index.List,list)||index.Count!=list.Count)index=Index.Build(list);
        if(index.Ids.ContainsKey(item.Id))return false;
        if(list.Count>=Maximum)
        {
            // Invalid entries go first, then the oldest valid ones (time, then id: deterministic). A full log refuses an event that would itself
            // be the first to go (same order), so an evicted occurrence re-derived from state never comes back as news.
            var oldest=index.Ids.OrderBy(pair=>pair.Value).ThenBy(pair=>pair.Key,StringComparer.Ordinal).ToList();
            if(index.Invalid.Count==0&&oldest.Count>0&&(item.Time<oldest[0].Value||item.Time==oldest[0].Value&&string.CompareOrdinal(item.Id,oldest[0].Key)<0))return false;
            var drop=list.Count-Maximum+1;
            var remove=index.Invalid.Take(drop).ToHashSet();
            var victims=oldest.Take(drop-remove.Count).Select(pair=>pair.Key).ToHashSet(StringComparer.Ordinal);
            list=list.Where((entry,position)=>!remove.Contains(position)&&!(victims.Count>0&&Decode(entry) is {} decoded&&victims.Contains(decoded.Id))).ToList();
            state.WorldEvents=list;
        }
        list.Add(Encode(item));
        return true;
    }

    /// <summary>Every valid entry, newest first (time, then id).</summary>
    internal static IReadOnlyList<WorldEvent> Read(DatabaseState state)
    {
        if(state.WorldEvents is not {Count:>0} list)return [];
        var output=new List<WorldEvent>(list.Count);var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in list)if(Decode(entry) is {} item&&ids.Add(item.Id))output.Add(item);
        return output.OrderByDescending(item=>item.Time).ThenBy(item=>item.Id,StringComparer.Ordinal).ToArray();
    }

    internal static bool Valid(WorldEvent item)=>item.Id is {Length:>0 and <=MaximumId}&&item.Id.All(c=>c is >'\x20' and <'\x7f')
        &&item.Kind is {Length:>0 and <=48}&&item.Kind.All(c=>c is >='a' and <='z' or >='0' and <='9' or '.' or '-')
        &&item.Time>0&&item.Time<=253402300799&&item.Scope is {Length:<=64}&&Names(item.Factions)&&Names(item.Powers)
        &&item.Payload.Count<=MaximumPayload&&item.Payload.All(pair=>pair.Key is {Length:>0 and <=MaximumKey}&&pair.Key.All(char.IsAsciiLetterOrDigit)
            &&pair.Value is {Length:<=MaximumValue}&&Text(pair.Value));
    private static bool Names(IReadOnlyList<string> names)=>names.Count<=MaximumNames&&names.All(name=>name is {Length:>0 and <=MaximumName}&&Text(name));
    /// <summary>No control characters but newlines, no lone surrogates.</summary>
    private static bool Text(string text)
    {
        for(var i=0;i<text.Length;i++)
        {
            if(char.IsControl(text[i])&&text[i]!='\n')return false;
            if(char.IsHighSurrogate(text[i])){if(i+1>=text.Length||!char.IsLowSurrogate(text[i+1]))return false;i++;}
            else if(char.IsLowSurrogate(text[i]))return false;
        }
        return true;
    }
    private static string Safe(string? text)=>text is null?"":new(text.Where(char.IsAsciiLetterOrDigit).Take(48).ToArray());

    // Entry shape: {"id","t","k","s","f":[],"p":[],"sc","d":{}} (empty members omitted). Written and read by hand (NativeAOT, no reflection).
    internal static JsonElement Encode(WorldEvent item)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id",item.Id);writer.WriteNumber("t",item.Time);writer.WriteString("k",item.Kind);
            if(item.System!=0)writer.WriteNumber("s",item.System);
            if(item.Factions.Count>0){writer.WriteStartArray("f");foreach(var name in item.Factions)writer.WriteStringValue(name);writer.WriteEndArray();}
            if(item.Powers.Count>0){writer.WriteStartArray("p");foreach(var name in item.Powers)writer.WriteStringValue(name);writer.WriteEndArray();}
            if(item.Scope.Length>0)writer.WriteString("sc",item.Scope);
            if(item.Payload.Count>0)
            {
                writer.WriteStartObject("d");
                foreach(var (key,value) in item.Payload.OrderBy(pair=>pair.Key,StringComparer.Ordinal))writer.WriteString(key,value);
                writer.WriteEndObject(); // d
            }
            writer.WriteEndObject(); // this event
        }
        using var document=JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
    internal static WorldEvent? Decode(JsonElement entry)
    {
        try
        {
            if(entry.ValueKind!=JsonValueKind.Object)return null;
            string id="",kind="",scope="";long time=0;ulong system=0;List<string> factions=[],powers=[];var payload=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var member in entry.EnumerateObject())
                switch(member.Name)
                {
                    case "id":id=member.Value.GetString()??"";break;
                    case "t":time=member.Value.GetInt64();break;
                    case "k":kind=member.Value.GetString()??"";break;
                    case "s":system=member.Value.GetUInt64();break;
                    case "sc":scope=member.Value.GetString()??"";break;
                    case "f":factions=member.Value.EnumerateArray().Select(value=>value.GetString()??"").ToList();break;
                    case "p":powers=member.Value.EnumerateArray().Select(value=>value.GetString()??"").ToList();break;
                    case "d":foreach(var pair in member.Value.EnumerateObject())payload[pair.Name]=pair.Value.GetString()??throw new InvalidDataException();break;
                    default:return null;
                }
            var item=new WorldEvent(id,time,kind,system,factions,powers,scope,payload);
            return Valid(item)?item:null;
        }
        catch(Exception error)when(error is InvalidOperationException or FormatException or InvalidDataException or ArgumentException){return null;}
    }

    /// <summary>A short stable id: the kind plus the first 20 hex of SHA-256 over the occurrence key parts.</summary>
    internal static string Id(string kind,params object[] parts)
    {
        var key=string.Join("\u001f",parts.Select(part=>Convert.ToString(part,CultureInfo.InvariantCulture)));
        return kind+":"+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    }
    internal static IReadOnlyDictionary<string,string> Payload(params (string Key,object? Value)[] pairs)
    {
        var output=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var (key,value) in pairs)
        {
            var text=Convert.ToString(value,CultureInfo.InvariantCulture);
            if(!string.IsNullOrEmpty(text))output[key]=text.Length<=MaximumValue?text:text[..MaximumValue];
        }
        return output;
    }
}

/// <summary>
/// The publishers that diff a module's state before and after a change (the module's state stays authoritative). Each one names the
/// occurrence from that state, so a re-run of the same change (a BGS tick repeated after a failed commit) yields the same ids.
/// </summary>
internal static class WorldEventSources
{
    /// <summary>Request-time Local News only. The current jump is authoritative; nothing is persisted or mailed.</summary>
    internal static WorldEvent? CarrierCountdown(AccountState account,long now)
        =>account.NativeFleetCarrier?.Carrier is {} carrier?CarrierCountdown(account,carrier,now):null;
    /// <summary>Every owned carrier's countdown (personal, then squadron).</summary>
    internal static IEnumerable<WorldEvent> CarrierCountdowns(AccountState account,long now)
        =>(account.NativeFleetCarrier?.Owned.ToArray()??[]).Select(carrier=>CarrierCountdown(account,carrier,now)).OfType<WorldEvent>();
    private static WorldEvent? CarrierCountdown(AccountState account,NativeOwnedCarrier carrier,long now)
    {
        if(carrier.Jump is not {} jump)return null;
        if(jump.DepartureUnix<0||jump.DepartureUnix>253402300799-NativeCarrierManagement.JumpSeconds)return null;
        var arrival=jump.DepartureUnix+NativeCarrierManagement.JumpSeconds;
        var left=arrival-now;
        if(left<=0||left>600)return null;
        var threshold=left<=60?60:left<=300?300:600;
        return new($"carrier:{carrier.Id}:countdown:{jump.DepartureUnix}:{jump.SystemAddress}:{threshold}",arrival-threshold,
            WorldEventKinds.CarrierCountdown,jump.SystemAddress,[],[],account.Id,
            WorldEventLog.Payload(("thread",$"carrier:{carrier.Id}:countdown"),("name",carrier.VanityName),("callsign",carrier.Callsign),
                ("from",carrier.SystemAddress),("to",jump.SystemAddress),("expiry",arrival),("observed",now),("minutes",(left+59)/60),("where",jump.Arrive??"")));
    }

    // ------------------------------------------------------------------ BGS (called from NativeBgsServices.Commit)

    /// <summary>
    /// Events of one system between two committed states (<paramref name="before"/> null: newly seeded, so its current conflicts and
    /// timers are announced and faction/controller changes are not). Several caught-up ticks show as their net change only.
    /// </summary>
    internal static IEnumerable<WorldEvent> Bgs(BgsSystemState? before,BgsSystemState after,BgsOptions options)
    {
        var address=after.Address;
        var time=BgsModel.TickUnix(address,after.Tick,options);
        foreach(var conflict in after.Conflicts)
        {
            var old=before?.Conflicts.FirstOrDefault(value=>value.Type==conflict.Type&&value.A==conflict.A&&value.B==conflict.B&&value.Start==conflict.Start);
            if(old?.Phase==conflict.Phase)continue;
            var kind=conflict.Phase switch{BgsModel.Pending=>WorldEventKinds.ConflictPending,BgsModel.Active=>WorldEventKinds.ConflictActive,_=>WorldEventKinds.ConflictEnded};
            var thread=WorldEventLog.Id("thread",address,conflict.Type,conflict.A,conflict.B,conflict.Start);
            yield return new(WorldEventLog.Id(kind,address,conflict.Type,conflict.A,conflict.B,conflict.Start,conflict.Phase),time,kind,address,[conflict.A,conflict.B],[],"",
                WorldEventLog.Payload(("type",conflict.Type),("a",conflict.A),("b",conflict.B),("winner",conflict.Winner),
                    ("wonA",Math.Min(conflict.WonA,Economy.StarsystemDocumentBuilder.MaximumWonDays)),("wonB",Math.Min(conflict.WonB,Economy.StarsystemDocumentBuilder.MaximumWonDays)),
                    ("stakeA",conflict.StakeA==0?null:conflict.StakeA),("stakeB",conflict.StakeB==0?null:conflict.StakeB),("thread",thread)));
        }
        // An intervention's directed timer (docs/factions/INTERVENTION-SPEC.md 6, T14) is told by its own intervention stories, never as a generic expansion.
        foreach(var timer in after.Timers.Where(value=>value.Kind is BgsModel.Expansion or BgsModel.Retreat&&value.Target==0))
        {
            var old=before?.Timers.FirstOrDefault(value=>value.Faction==timer.Faction&&value.Kind==timer.Kind);
            if(old?.Phase==timer.Phase)continue;
            var kind=$"bgs.{timer.Kind}.{timer.Phase}";
            yield return new(WorldEventLog.Id(kind,address,timer.Faction,timer.Until),time,kind,address,[timer.Faction],[],"",
                WorldEventLog.Payload(("faction",timer.Faction),("thread",WorldEventLog.Id("thread",address,timer.Kind,timer.Faction))));
        }
        if(before is null)yield break;
        foreach(var faction in after.Factions)
        {
            var old=before.Factions.FirstOrDefault(value=>value.Name==faction.Name);
            if(!faction.Gone&&(old is null||old.Gone))
                yield return new(WorldEventLog.Id(WorldEventKinds.FactionArrived,address,faction.Name,after.Tick),time,WorldEventKinds.FactionArrived,address,[faction.Name],[],"",
                    WorldEventLog.Payload(("faction",faction.Name)));
            else if(faction.Gone&&old is {Gone:false})
                yield return new(WorldEventLog.Id(WorldEventKinds.FactionRetreated,address,faction.Name,after.Tick),time,WorldEventKinds.FactionRetreated,address,[faction.Name],[],"",
                    WorldEventLog.Payload(("faction",faction.Name)));
        }
        // Settlement captures (ONF-20): one event per owner change by capture points; the id names the settlement's capture count.
        foreach(var settlement in after.Settlements??[])
        {
            var old=before.Settlements?.FirstOrDefault(value=>value.Market==settlement.Market);
            if(settlement.Captures<=(old?.Captures??0)||settlement.Holder.Length==0)continue;
            yield return new(WorldEventLog.Id(WorldEventKinds.SettlementCaptured,address,settlement.Market,settlement.Captures),settlement.At>0?settlement.At:time,
                WorldEventKinds.SettlementCaptured,address,settlement.Previous.Length>0?[settlement.Holder,settlement.Previous]:[settlement.Holder],[],"",
                WorldEventLog.Payload(("faction",settlement.Holder),("loser",settlement.Previous),("market",settlement.Market),("cause",settlement.Cause),
                    ("thread",WorldEventLog.Id("thread",address,"settlement",settlement.Market))));
        }
        if(before.Controller!=after.Controller&&after.Controller.Length>0)
            yield return new(WorldEventLog.Id(WorldEventKinds.ControllerChanged,address,after.Controller,after.Tick),time,WorldEventKinds.ControllerChanged,address,
                before.Controller.Length>0?[before.Controller,after.Controller]:[after.Controller],[],"",WorldEventLog.Payload(("from",before.Controller),("to",after.Controller)));
    }

    // ------------------------------------------------------------------ owned carrier and engineer unlocks (around each data transaction)

    /// <summary>What the account-level publishers compare: the owned carrier and the stored engineer unlocks before a transaction.</summary>
    /// <param name="Squadron">The squadron carrier's mark (Id, System, Jumps, Departure), all 0 without one.</param>
    internal sealed record AccountMark(ulong Carrier,ulong System,int Jumps,long Departure,IReadOnlySet<uint> Unlocked,(ulong Id,ulong System,int Jumps,long Departure) Squadron=default);
    internal static AccountMark Mark(AccountState account)
    {
        var carrier=account.NativeFleetCarrier?.Carrier;var squadron=account.NativeFleetCarrier?.SquadronCarrier;
        return new(carrier?.Id??0,carrier?.SystemAddress??0,carrier?.Jumps??0,carrier?.Jump?.DepartureUnix??0,Unlocked(account),
            (squadron?.Id??0,squadron?.SystemAddress??0,squadron?.Jumps??0,squadron?.Jump?.DepartureUnix??0));
    }
    private static HashSet<uint> Unlocked(AccountState account)=>account.NativeEngineering?.Engineers is {} rows
        ?rows.Where(row=>row.Rank>=1&&row.Progression.Contains("ranked")).Select(row=>row.Id).ToHashSet():[];
    /// <summary>More stored unlocks than this in one transaction is a bulk write (profile import), not news.</summary>
    internal const int MaximumUnlocksPerChange=2;

    /// <param name="engineer">The engineer's shown name and workshop system, or null when unlocks are not earned in the current access mode.</param>
    internal static void Observe(IWorldEventSink sink,AccountState account,AccountMark before,Func<uint,(string Name,ulong System)?> engineer,long now)
    {
        if(account.NativeFleetCarrier?.Carrier is {} personal)ObserveCarrier(sink,personal,(before.Carrier,before.System,before.Jumps,before.Departure),now);
        if(account.NativeFleetCarrier?.SquadronCarrier is {} squadron)ObserveCarrier(sink,squadron,before.Squadron,now);
        var unlocked=Unlocked(account);unlocked.ExceptWith(before.Unlocked);
        if(unlocked.Count is 0 or >MaximumUnlocksPerChange)return;
        foreach(var engineerId in unlocked.Order())
            if(engineer(engineerId) is var (name,system))
                sink.Publish(new($"engineer:{account.Id}:{engineerId}",now,WorldEventKinds.EngineerUnlocked,system,[],[],account.Id,
                    WorldEventLog.Payload(("engineer",name),("engineerId",engineerId))));
    }

    /// <summary>One owned carrier's commissioned / jumped / cancelled / scheduled news against its mark before the transaction.</summary>
    private static void ObserveCarrier(IWorldEventSink sink,NativeOwnedCarrier carrier,(ulong Carrier,ulong System,int Jumps,long Departure) before,long now)
    {
        {
            var id=carrier.Id;
            IReadOnlyDictionary<string,string> Data(params (string,object?)[] extra)=>WorldEventLog.Payload([("name",carrier.VanityName),("callsign",carrier.Callsign),("thread","carrier:"+id),..extra]);
            if(before.Carrier!=id)
                sink.Publish(new($"carrier:{id}:commissioned",carrier.PurchasedUnix>0?carrier.PurchasedUnix:now,WorldEventKinds.CarrierCommissioned,carrier.SystemAddress,[],[],"",Data()));
            else
            {
                if(carrier.Jumps>before.Jumps&&carrier.SystemAddress!=before.System)
                    sink.Publish(new($"carrier:{id}:jump:{carrier.Jumps}",carrier.ArrivalUnix>0?carrier.ArrivalUnix:now,WorldEventKinds.CarrierJumped,carrier.SystemAddress,[],[],"",
                        Data(("from",before.System),("to",carrier.SystemAddress))));
                else if(before.Departure>0&&carrier.Jump is null&&carrier.Jumps==before.Jumps)
                    sink.Publish(new($"carrier:{id}:cancel:{before.Departure}",carrier.JumpPlanUnix>0?carrier.JumpPlanUnix:now,WorldEventKinds.CarrierCancelled,carrier.SystemAddress,[],[],"",Data()));
            }
            if(carrier.Jump is {} jump&&jump.DepartureUnix!=before.Departure)
                sink.Publish(new($"carrier:{id}:plan:{jump.DepartureUnix}",jump.RequestedUnix>0?jump.RequestedUnix:now,WorldEventKinds.CarrierScheduled,carrier.SystemAddress,[],[],"",
                    Data(("to",jump.SystemAddress),("departure",jump.DepartureUnix))));
        }
    }

    /// <summary>
    /// The owned carrier's current position as the event that put it there (the same id the jump or purchase publisher used), for a log that
    /// does not have it yet: a carrier bought before the log existed, or an evicted arrival. Null without a carrier. No origin is known.
    /// </summary>
    internal static WorldEvent? CarrierPosition(AccountState account,long now)
        =>account.NativeFleetCarrier?.Carrier is {} carrier?CarrierPosition(carrier,now):null;
    /// <summary>Every owned carrier's position event (personal, then squadron).</summary>
    internal static IEnumerable<WorldEvent> CarrierPositions(AccountState account,long now)
        =>(account.NativeFleetCarrier?.Owned.ToArray()??[]).Select(carrier=>CarrierPosition(carrier,now));
    private static WorldEvent CarrierPosition(NativeOwnedCarrier carrier,long now)
    {
        var payload=WorldEventLog.Payload(("name",carrier.VanityName),("callsign",carrier.Callsign),("thread","carrier:"+carrier.Id),("to",carrier.SystemAddress));
        var time=Math.Clamp(carrier.Arrival>0?carrier.Arrival:now,1,Math.Max(1,now));
        return carrier.Jumps>0
            ?new($"carrier:{carrier.Id}:jump:{carrier.Jumps}",time,WorldEventKinds.CarrierJumped,carrier.SystemAddress,[],[],"",payload)
            :new($"carrier:{carrier.Id}:commissioned",time,WorldEventKinds.CarrierCommissioned,carrier.SystemAddress,[],[],"",payload);
    }

    // ------------------------------------------------------------------ Powerplay (a new pack generation)

    /// <summary>The only Powerplay change the server has: a newly activated pack generation (the pack is served verbatim, nothing is simulated).</summary>
    internal static WorldEvent PowerplaySnapshot(string manifestSha256,long lastModified,long now)=>
        new("powerplay:pack:"+manifestSha256[..Math.Min(20,manifestSha256.Length)].ToLowerInvariant(),Math.Clamp(lastModified,1,Math.Max(1,now)),
            WorldEventKinds.PowerplaySnapshot,0,[],[],"",WorldEventLog.Payload(("thread","powerplay")));
}
