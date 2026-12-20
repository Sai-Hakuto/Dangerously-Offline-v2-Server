using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Commander interventions on the plain BGS (EDO_INTERVENTION, slice S1 of docs/factions/INTERVENTION-SPEC.md): a directed expansion. This host is the only writer of
/// the intervention timer fields and of the edo-iv/1 map, both in the same commit (spec 3.2, T2, T4, T5): <see cref="Nominate"/> (also directing a pending natural
/// expansion, T18), <see cref="Support"/> (a turn-in's points; ready at the threshold), <see cref="Fail"/> (a failed or abandoned mission), <see cref="Withdraw"/>, the
/// targeted placement at the end of a ready timer (refusals re-checked there, T15) and the reconciliation every commit runs (vanished timers, phases, pinned sources,
/// pruning). Reads use the published snapshot.
/// </summary>
internal sealed partial class NativeBgsServices
{
    internal const string InterventionVariable="EDO_INTERVENTION";
    /// <summary>EDO_INTERVENTION (read once at start): "1" on; anything else off (byte-identical: no record is written, intervention timers are stripped once).</summary>
    internal bool InterventionsOn{get;init;}
    internal static bool InterventionsFromValue(string? value)=>(value??"").Trim()=="1";
    /// <summary>Re-checked at arrival (spec 5.7): a Thargoid target (the war file and escalation state the BGS does not see) and another commander's colony; null: never.</summary>
    internal Func<ulong,bool>? ThargoidTarget{get;set;}
    internal Func<ulong,bool>? ColonyTarget{get;set;}
    private bool interventionsReported;

    /// <summary>What a nomination needs from the host (account and neighbour facts the BGS cannot see): the sponsor's opaque key, the docked source, the faction, the
    /// chosen target with its distance, the sponsor's reputation, whether the faction has a faction-index entry, the target's pack factions when it is not simulated
    /// (null: not read yet), and the host's refusal facts.</summary>
    internal sealed record Nomination(string Sponsor,ulong Source,string Faction,ulong Target,double DistanceLy,double Reputation,bool Indexed,IReadOnlyCollection<string>? TargetFactions,
        bool Pinned=false,bool Thargoid=false,bool Colony=false);

    // ------------------------------------------------------------------ read API (published snapshot)

    /// <summary>Every stored intervention record (running and recently ended), as published.</summary>
    internal IReadOnlyList<InterventionRecord> InterventionRecords()=>snapshot.Interventions?.Records??[];
    internal InterventionRecord? InterventionRecord(string id)=>snapshot.Interventions?.Records.FirstOrDefault(r=>r.Id==id);
    /// <summary>The offers of this intervention are listed (T11: active or ready).</summary>
    internal bool InterventionListed(string id)=>InterventionsOn&&InterventionRecord(id) is {} record&&InterventionModel.Listed(record);
    /// <summary>The published map (cooldowns included); null when none is stored.</summary>
    internal InterventionState? InterventionMap()=>snapshot.Interventions;
    /// <summary>The published BGS state of a system (null: the pack snapshot).</summary>
    internal BgsSystemState? Simulated(ulong address)=>snapshot.Systems.GetValueOrDefault(address&SystemMask);

    // ------------------------------------------------------------------ writes (inside a StateStore transaction)

    /// <summary>
    /// A nomination (spec 4.2.1): the rules are checked again inside the write (after the source ticked to now), then the directed timer (pending, one tick) and the
    /// record are added in one commit, or a pending natural expansion of the faction is directed (T18). Returns the refusal code (InterventionModel) or the record.
    /// </summary>
    internal (string? Refusal,InterventionRecord? Record) Nominate(DatabaseState state,Nomination request)
    {
        if(!InterventionsOn)return ("off",null);
        if(FactionWarsMode!=0||PolicyOn)return (InterventionModel.FactionWars,null);
        try
        {
            var current=Sync(state);
            if(Blocked(current,state))return ("busy",null);
            var work=new Work(current,state);
            var address=request.Source&SystemMask;var target=request.Target&SystemMask;
            if(Seed(work,address) is not {} source)return (InterventionModel.NotPresent,null);
            var ended=new List<BgsExpansion>();
            Tick(work,source,ended);
            PlaceAll(work,ended);
            Reconcile(work);
            var view=work.Interventions??work.StoredInterventions??new InterventionState();
            var tick=source.Tick;
            if(InterventionModel.Eligible(request.Reputation,request.Indexed,source,request.Faction,view,request.Sponsor,tick) is {} refused)return (refused,null);
            work.Systems.TryGetValue(target,out var simulated);
            if(InterventionModel.Target(address,target,request.DistanceLy,request.Faction,simulated,request.TargetFactions,view,tick,
                request.Pinned||Excluded?.Invoke(target)==true,request.Thargoid||ThargoidTarget?.Invoke(target)==true,request.Colony||ColonyTarget?.Invoke(target)==true) is {} closed)
                return (closed,null);
            var id=WorldEventLog.Id("iv",address,request.Faction,target,tick);
            if(view.Records.Any(r=>r.Id==id))return (InterventionModel.FactionRunning,null);
            var natural=source.Timers.FirstOrDefault(t=>t.Faction==request.Faction&&t.Kind==BgsModel.Expansion&&t.Phase==BgsModel.Pending&&t.Target==0&&!t.Seeded);
            var record=new InterventionRecord{Id=id,Faction=request.Faction,Source=address,Target=target,Sponsor=request.Sponsor,Start=tick,Directed=natural is not null};
            if(natural is not null){natural.Target=target;natural.Intervention=id;natural.Directed=true;record.Until=natural.Until;}
            else
            {
                if(source.Timers.Count>=BgsModel.TimerBound)return (InterventionModel.Busy,null);
                source.Timers.Add(new(){Faction=request.Faction,Kind=BgsModel.Expansion,Phase=BgsModel.Pending,Until=tick+1,Target=target,Intervention=id});
                record.Until=tick+1;
            }
            source.Version++;
            source.Stamp=Math.Min(Now,Math.Max(source.Stamp+1,BgsModel.TickUnix(address,source.Tick,options)));
            source.Seen=source.Tick;
            EditInterventions(work).Records.Add(record);
            Story(work,record,"announced",address,Now);Story(work,record,"announced",target,Now);
            Commit(state,work);
            OfflineDiagnostics.Current?.Write("info","economy","intervention.nominated","A faction intervention was nominated.",new Dictionary<string,string?>
                {["source"]=Text(address),["target"]=Text(target),["directed"]=record.Directed?"1":"0"});
            return (null,record);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","intervention.nominate.failed","An intervention could not be nominated.",exception:error);
            return ("error",null);
        }
    }

    /// <summary>
    /// A forward hand-in for intervention <paramref name="id"/> (spec 5.4): the source ticks to now first (T4), the points count within the day's cap, and at the threshold the
    /// timer turns ready (sticky) with its arrival influence and ends at the next source tick; points while ready rewrite the arrival. Returns the counted points.
    /// </summary>
    internal int Support(DatabaseState state,string key,string id,int points)=>Change(state,id,(record,source)=>
    {
        var counted=InterventionModel.Count(record,key,points,source.Tick);
        if(counted>0&&record.Progress>=InterventionModel.Threshold&&source.Timers.FirstOrDefault(t=>t.Intervention==id&&t.Kind==BgsModel.Expansion) is {} timer
            &&timer.Phase==BgsModel.Active)
        {
            if(!timer.Ready){timer.Ready=true;timer.Until=source.Tick+1;record.Phase=InterventionModel.Ready;record.Until=timer.Until;}
            timer.Arrival=record.Arrival=InterventionModel.Arrival(record.Progress);
        }
        return counted;
    });
    /// <summary>A failed or abandoned forward mission of <paramref name="key"/> (spec 5.4, T8, T9): −1 point, at most 3 a source tick day. Returns the counted failure points.</summary>
    internal int Fail(DatabaseState state,string key,string id)=>Change(state,id,(record,source)=>InterventionModel.Fail(record,key,source.Tick));
    /// <summary>The common write of a running record: the source ticks to now and the records are reconciled before <paramref name="change"/> sees them.</summary>
    private int Change(DatabaseState state,string id,Func<InterventionRecord,BgsSystemState,int> change)
    {
        if(!InterventionsOn||id.Length==0)return 0;
        try
        {
            var current=Sync(state);
            if(current.Interventions?.Records.FirstOrDefault(r=>r.Id==id) is not {} known||!InterventionModel.Running(known)||Blocked(current,state))return 0;
            var work=new Work(current,state);
            if(Seed(work,known.Source) is not {} source)return 0;
            var ended=new List<BgsExpansion>();
            Tick(work,source,ended);
            PlaceAll(work,ended);
            Reconcile(work);
            if((work.Interventions??work.StoredInterventions)?.Records.FirstOrDefault(r=>r.Id==id) is not {} running||!InterventionModel.Listed(running))
            {Commit(state,work);return 0;}
            var record=EditInterventions(work).Records.First(r=>r.Id==id);
            var result=change(record,source);
            Commit(state,work);
            return result;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","intervention.change.failed","An intervention could not be updated; the mission is unaffected.",exception:error);
            return 0;
        }
    }

    /// <summary>
    /// The sponsor withdraws his running intervention (spec 4.2.5, T3, T10): while pending the timer is removed (no tax); while active or ready it ends at the next source tick
    /// without arrival (the failure tax). A directed natural expansion only loses its target and continues. Returns the refusal ("none": nothing of his runs) or the record.
    /// </summary>
    internal (string? Refusal,InterventionRecord? Record) Withdraw(DatabaseState state,string key)
    {
        if(!InterventionsOn)return ("off",null);
        try
        {
            var current=Sync(state);
            if(current.Interventions?.Records.FirstOrDefault(r=>r.Sponsor==key&&InterventionModel.Running(r)) is not {} known)return ("none",null);
            if(Blocked(current,state))return ("busy",null);
            var work=new Work(current,state);
            // A source that can no longer be simulated (an invalid entry, an excluded system): the record ends at once, nothing else to undo.
            if(Seed(work,known.Source) is not {} source)
            {
                var gone=EditInterventions(work);var stopped=gone.Records.First(r=>r.Id==known.Id);
                InterventionModel.End(gone,stopped,InterventionModel.Withdrawn,"",TickNow(known.Source));
                Story(work,stopped,"abandoned",stopped.Source,Now);
                Commit(state,work);
                return (null,stopped);
            }
            var ended=new List<BgsExpansion>();
            Tick(work,source,ended);
            PlaceAll(work,ended);
            Reconcile(work);
            if((work.Interventions??work.StoredInterventions)?.Records.FirstOrDefault(r=>r.Id==known.Id) is not {} running||!InterventionModel.Running(running))
            {Commit(state,work);return ("none",null);}
            var iv=EditInterventions(work);var record=iv.Records.First(r=>r.Id==known.Id);
            if(source.Timers.FirstOrDefault(t=>t.Intervention==record.Id&&t.Kind==BgsModel.Expansion) is {} timer)
            {
                if(timer.Directed)Clear(timer);
                else if(timer.Phase==BgsModel.Pending)source.Timers.Remove(timer);
                else{timer.Ready=false;timer.Until=source.Tick+1;}
                source.Version++;
                source.Stamp=Math.Min(Now,Math.Max(source.Stamp+1,BgsModel.TickUnix(source.Address,source.Tick,options)));
            }
            InterventionModel.End(iv,record,InterventionModel.Withdrawn,"",source.Tick);
            Story(work,record,"abandoned",record.Source,Now);
            Commit(state,work);
            return (null,record);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","intervention.withdraw.failed","An intervention could not be withdrawn.",exception:error);
            return ("error",null);
        }
    }

    // ------------------------------------------------------------------ placement and reconciliation (inside the write)

    /// <summary>
    /// The end of a ready timer (spec 4.2.4, 5.7, T15): only the target is tried. Pinned, Thargoid and colony refusals are checked at this tick, the target is seeded inside
    /// the write as a natural expansion's is, then the faction count and presence, then <see cref="BgsModel.Arrive"/> with the arrival influence passed in as
    /// ExpansionArrival (the faction-wars pattern). The generic arrival story is left out (T14). The source pays its tax by the outcome.
    /// </summary>
    private void PlaceIntervention(Work work,BgsExpansion expansion,List<BgsExpansion> ended)
    {
        var id=expansion.Intervention??"";var address=expansion.Target&SystemMask;var outcome="";
        try
        {
            if(Excluded?.Invoke(address)==true)outcome=InterventionModel.Pinned;
            else if(ThargoidTarget?.Invoke(address)==true)outcome=InterventionModel.Thargoid;
            else if(ColonyTarget?.Invoke(address)==true)outcome=InterventionModel.Colony;
            else if(Seed(work,address) is not {} target)outcome=InterventionModel.Unreadable;
            else
            {
                Tick(work,target,ended);
                var prior=BgsModel.Clone(target);
                if(target.Factions.Count(f=>!f.Gone)>=InterventionModel.MaximumFactions)outcome=InterventionModel.Full;
                else if(target.Factions.Any(f=>f.Name==expansion.Faction&&!f.Gone))outcome=InterventionModel.Present;
                else if(!BgsModel.Arrive(target,expansion,options with{ExpansionArrival=expansion.Arrival},Now))outcome=InterventionModel.Locked;
                else
                {
                    work.Events.AddRange(WorldEventSources.Bgs(prior,target,options).Where(item=>!(item.Kind==WorldEventKinds.FactionArrived&&item.Value("faction")==expansion.Faction)));
                    target.Seen=Math.Max(target.Seen,target.Tick);
                }
            }
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            outcome=InterventionModel.Unreadable;
            OfflineDiagnostics.Current?.Write("warning","economy","intervention.target.failed","An intervention target could not be read.",exception:error);
        }
        var arrived=outcome.Length==0;
        work.Ends[id]=(arrived?InterventionModel.Arrived:InterventionModel.Failed,outcome,expansion.Tick);
        if(work.Edit(expansion.Source&SystemMask) is {} source)BgsModel.TaxIntervention(source,id,arrived?InterventionModel.ArrivedTax:InterventionModel.FailedTax,options,Now);
        OfflineDiagnostics.Current?.Write("info","economy",arrived?"intervention.arrived":"intervention.refused",arrived?"An intervention arrived in its target.":"An intervention was refused at its target.",
            new Dictionary<string,string?>{["source"]=Text(expansion.Source),["target"]=Text(address),["outcome"]=outcome});
    }

    /// <summary>
    /// Brings the records in line with this write (spec 3.2): the ends the write decided first, then every running record against its source timer (gone: failed source; ended
    /// without arrival: failed window; ended ready with the faction in the target: arrived; active: the record follows), orphan timers lose their fields, final records and
    /// cooldowns are pruned, and the sources of running records are seen at their tick (T1). Off: nothing (records stay as they are).
    /// </summary>
    private void Reconcile(Work work)
    {
        if(!InterventionsOn)return;
        if((work.Interventions??work.StoredInterventions) is null&&!work.Systems.Values.Any(DirectedTimers))return;
        foreach(var (id,end) in work.Ends)
            if((work.Interventions??work.StoredInterventions)?.Records.FirstOrDefault(r=>r.Id==id) is {} known&&InterventionModel.Running(known))
                Finish(work,id,end.Phase,end.Outcome,end.Tick);
        foreach(var known in (work.Interventions??work.StoredInterventions)?.Records.Where(InterventionModel.Running).ToArray()??[])
        {
            // The source state is gone (invalid, excluded, removed): its timer can never end the record, which would block the faction and its target for good.
            if(!work.Systems.TryGetValue(known.Source,out var source)){Finish(work,known.Id,InterventionModel.Failed,InterventionModel.SourceGone,TickNow(known.Source));continue;}
            var timer=source.Timers.FirstOrDefault(t=>t.Intervention==known.Id&&t.Kind==BgsModel.Expansion);
            if(timer is null){Finish(work,known.Id,InterventionModel.Failed,InterventionModel.SourceGone,source.Tick);continue;}
            if(timer.Phase==BgsModel.Recovering)
            {
                var at=timer.Until-options.ExpansionRecoveringTicks;
                var present=work.Systems.TryGetValue(known.Target,out var target)&&target.Factions.Any(f=>f.Name==known.Faction&&!f.Gone);
                Finish(work,known.Id,timer.Ready&&present?InterventionModel.Arrived:InterventionModel.Failed,
                    timer.Ready&&present?"":timer.Ready?InterventionModel.Unreadable:InterventionModel.Window,at);
                continue;
            }
            var phase=timer.Ready?InterventionModel.Ready:timer.Phase==BgsModel.Active?InterventionModel.Active:InterventionModel.Pending;
            if(known.Phase!=phase||known.Until!=timer.Until)
            {
                var record=EditInterventions(work).Records.First(r=>r.Id==known.Id);
                record.Phase=phase;record.Until=timer.Until;
            }
        }
        // Orphan timers (a lost or invalid map, spec 7.12): they lose their fields; an undirected one recovers as a natural expansion would.
        var ids=(work.Interventions??work.StoredInterventions)?.Records.Select(r=>r.Id).ToHashSet(StringComparer.Ordinal)??[];
        foreach(var address in work.Systems.Where(x=>x.Value.Timers.Any(t=>(t.Target!=0||t.Intervention is not null)&&!ids.Contains(t.Intervention??""))).Select(x=>x.Key).ToArray())
        {
            var state=work.Edit(address)!;
            foreach(var t in state.Timers.Where(t=>(t.Target!=0||t.Intervention is not null)&&!ids.Contains(t.Intervention??"")))Strip(t,state.Tick);
            state.Version++;
        }
        var day=BgsModel.TickOf(0,Now,options);
        if((work.Interventions??work.StoredInterventions) is {} view&&(view.Records.Any(r=>InterventionModel.Final(r.Phase)&&r.Ended+InterventionModel.KeepDays<day)
            ||view.Cooldowns.Any(c=>c.Until<=day)||view.Records.Count>InterventionModel.MaximumRecords))
            InterventionModel.Prune(EditInterventions(work),day);
        foreach(var address in PinnedSources(work))
            if(work.Systems.TryGetValue(address,out var source)&&source.Seen<source.Tick)work.Edit(address)!.Seen=source.Tick;
    }
    /// <summary>Ends a running record and tells its story: an arrival in the target (GalNet) and the source, a failure in the source; stamped at the source tick of the change (T6).</summary>
    private void Finish(Work work,string id,string phase,string outcome,long tick)
    {
        var iv=EditInterventions(work);
        if(iv.Records.FirstOrDefault(r=>r.Id==id) is not {} record||!InterventionModel.Running(record))return;
        InterventionModel.End(iv,record,phase,outcome,tick);
        var time=Math.Min(Now,BgsModel.TickUnix(record.Source,tick,options));
        if(phase==InterventionModel.Arrived){Story(work,record,"arrived",record.Target,time,galnet:true);Story(work,record,"arrived",record.Source,time);}
        else Story(work,record,"abandoned",record.Source,time);
    }
    private static void Story(Work work,InterventionRecord record,string step,ulong system,long time,bool galnet=false)
    {
        if(NativeNewsHooks.InterventionStep(record.Id,step,system,record.Faction,time,galnet,record.Target) is {} item)work.Events.Add(item);
    }
    /// <summary>This write's own copy of the map (a new one when none is stored).</summary>
    private static InterventionState EditInterventions(Work work)=>work.Interventions??=work.StoredInterventions is {} stored?InterventionModel.Clone(stored):new InterventionState();
    /// <summary>A target a running intervention reserved (I-7): natural expansions skip it.</summary>
    private bool Reserved(Work work,ulong address)=>InterventionsOn&&(work.Interventions??work.StoredInterventions)?.Records.Any(r=>InterventionModel.Running(r)&&r.Target==address)==true;
    /// <summary>The sources of running interventions (never evicted, seen every tick).</summary>
    private HashSet<ulong> PinnedSources(Work work)=>InterventionsOn?(work.Interventions??work.StoredInterventions)?.Records.Where(InterventionModel.Running).Select(r=>r.Source).ToHashSet()??[]:[];
    private static bool DirectedTimers(BgsSystemState state)=>state.Timers.Any(t=>t.Target!=0||t.Intervention is not null);
    /// <summary>A running record whose source is not simulated any more: the dispatch's fast path must still commit, so Reconcile ends it.</summary>
    private bool OrphanedRecords(Snapshot current)=>InterventionsOn&&current.Interventions?.Records.Any(r=>InterventionModel.Running(r)&&!current.Systems.ContainsKey(r.Source))==true;
    private static void Clear(BgsTimer t){t.Target=0;t.Intervention=null;t.Ready=false;t.Arrival=0;t.Directed=false;}
    /// <summary>A timer leaves the intervention: a directed natural expansion keeps its course; an undirected pending or active one recovers from <paramref name="tick"/>.</summary>
    private void Strip(BgsTimer t,long tick)
    {
        if(!t.Directed&&t.Phase is BgsModel.Pending or BgsModel.Active){t.Phase=BgsModel.Recovering;t.Until=tick+options.ExpansionRecoveringTicks;}
        Clear(t);
    }
    /// <summary>EDO_INTERVENTION off (spec 7.11): the intervention fields are stripped from every timer once; the records are kept as they are.</summary>
    private void StripInterventions(Work work)
    {
        var count=0;
        foreach(var address in work.Systems.Where(x=>DirectedTimers(x.Value)).Select(x=>x.Key).ToArray())
        {
            var state=work.Edit(address)!;
            // Switching off rolls the intervention back whole: a waiting intervention tax goes too (an active withdraw keeps it, so Clear does not reset it).
            foreach(var t in state.Timers.Where(t=>t.Target!=0||t.Intervention is not null)){Strip(t,state.Tick);t.DeferredTax=0;count++;}
            state.Version++;
        }
        OfflineDiagnostics.Current?.Write("info","economy","intervention.stripped","Intervention fields were stripped from the BGS timers (EDO_INTERVENTION is off).",
            new Dictionary<string,string?>{["timers"]=count.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>The stored map; an invalid one is logged once and read as empty (the BGS is untouched; orphan timers lose their fields at the next commit).</summary>
    private InterventionState? ReadInterventions(DatabaseState state)
    {
        if(state.Interventions is not {} stored)return null;
        try{return InterventionModel.Deserialize(System.Text.Encoding.UTF8.GetBytes(stored.GetRawText()));}
        catch(Exception error)when(error is InvalidDataException or InvalidOperationException)
        {
            lock(gate){if(interventionsReported)return new InterventionState();interventionsReported=true;}
            OfflineDiagnostics.Current?.Write("warning","economy","intervention.state.invalid","The stored intervention map is invalid; it is read as empty and the BGS is unaffected.",exception:error);
            return new InterventionState();
        }
    }
}
