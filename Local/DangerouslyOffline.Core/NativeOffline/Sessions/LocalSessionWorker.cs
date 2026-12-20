using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;
using DangerouslyOffline.Client;
namespace DangerouslyOffline.Core;

/// <summary>
/// What the transport side of a session may know of its application without touching it (R3 spec 3.4.2): an immutable copy taken by the
/// worker after every committed work item, restart and idle call. The three functions mirror the application's own.
/// </summary>
internal sealed record LocalApplicationView(string RoleName,ulong ControllerReference,ulong SessionId,ulong LocalMachineRunId,ulong InitialObjectIdBase,
    ulong Remote,bool ControllerRecognized,EdServerSessionPeerState PeerState,int AcceptedStarts)
{
    internal bool RecognizesController(ulong reference)=>ControllerRecognized&&reference==ControllerReference;
    internal string CallReferenceKind(ulong reference)
    {
        if(reference==ControllerReference)return "controller";
        if(reference==SessionId)return "management-session";
        if(reference==LocalMachineRunId)return "server-machine";
        if(reference>=InitialObjectIdBase&&reference-InitialObjectIdBase<4096)return "allocated-server-block";
        // The last 256 numbers of the 48-bit range are the client's own aliases.
        return reference>=0xFFFF_FFFF_FF00UL?"reserved-alias":"other";
    }
    internal string PeerInfoTargetKind(ulong reference)=>reference==Remote?"authenticated-game-machine":
        reference==LocalMachineRunId?"private-control-machine":"other";
}

/// <summary>
/// One work item: the application part of ONE received packet (everything one <see cref="LocalReplicationApplication.Prepare"/> call gets,
/// plus its Commit or rollback). Inputs are captured when the transport enqueues it (R3 spec 3.4.3). Fields are guarded by the worker's lock
/// unless stated.
/// </summary>
internal sealed class LocalSessionWork
{
    internal enum WorkPhase{Queued,Running,Prepared,Failed,Finished}
    internal enum WorkVerdict{None,CommitInline,Rollback,Deferred}
    internal required long Generation{get;init;}
    internal required IReadOnlyList<LocalApplicationCommand> Commands{get;init;}
    /// <summary>Every command object of the packet (the item owns and disposes them: the work may outlive the packet).</summary>
    internal required IReadOnlyList<LocalApplicationCommand> Owned{get;init;}
    internal ulong? ClientBase{get;init;}
    internal ushort? Mtu{get;init;}
    internal EdServerNetworkTime? ReceivedTime{get;init;}
    internal EdServerNetworkTime? SentTime{get;init;}
    internal ulong? SelectedSystem{get;init;}
    internal long NowMilliseconds{get;init;}
    internal int Bytes{get;init;}
    internal long EnqueuedAt{get;}=Stopwatch.GetTimestamp();
    /// <summary>Session-clock timestamp of the enqueue: the inline budget counts from here, before the worker can start the item.</summary>
    internal long BudgetStartedAt;
    internal WorkPhase Phase;
    internal WorkVerdict Verdict;
    /// <summary>The transport gave up on the item while it ran (flow control): rolled back when its Prepare returns, nobody waits.</summary>
    internal bool Abandoned;
    /// <summary>The item left the worker's accounting (answered, harvested, rolled back or dropped); its buffers are wiped.</summary>
    internal bool Forgotten;
    /// <summary>The item ended on the transport's side (answered inline, rolled back or failed there): the transport still reads the
    /// packet's commands and disposes them itself, as it does without a worker. Otherwise the worker disposes them with the item.</summary>
    internal bool CommandsReturned;
    /// <summary>The item's Prepare found the store busy before the transport decided: the worker waits for that decision (inline: the
    /// packet is rejected and retransmitted, as ever; deferred: the worker retries). The phase is Failed meanwhile.</summary>
    internal bool AwaitingVerdict;
    /// <summary>Unreliable letters only (no reliable group): shed instead of queued above the queue's high-water mark (the session's PrepareApplication).</summary>
    internal bool UnreliableOnly{get;init;}
    internal LocalReplicationApplication.Plan? Plan;
    internal Exception? Error;
    /// <summary>Copies of a deferred item's committed emissions, in plan order; wiped when the item is released or dropped.</summary>
    internal List<(LocalApplicationCommand Owner,byte[] Payload,bool Reliable)>? Emissions;
    /// <summary>The session's own record of which received group owns which command (set by the transport before it defers the item).</summary>
    internal object? Stage;
    internal double QueueMilliseconds,WorkMilliseconds,StoreWaitMilliseconds;
    internal int Attempts;
}

/// <summary>
/// The serial application worker of one role session (R3, docs/R3-SESSION-WORKER-SPEC.md). It alone runs application code
/// (<see cref="LocalReplicationApplication"/>, its RPC modules, the store transactions they open); it never touches the handshake, the
/// negotiation on the transport side, the reliable outbox or the fragment inbox. The transport thread (the session, serialized by its owner)
/// enqueues work, waits for it up to the inline budget on the session clock, and otherwise collects the result later.
///
/// THE ONE SEMANTIC CHANGE (spec 3.3): past the budget a group is acknowledged before its application work is done. If that work then
/// fails, the client does not retransmit it; the failure is recorded (diagnostics, failure counters, LastControlFailure) and the group has
/// no reply. A store that was only busy is retried here, because the client's retransmission that used to retry it no longer comes.
///
/// Only the transport thread enqueues; one lock guards the queue, the item phases and the counters. A dedicated background thread, started
/// with the first item, runs the items in order and ends after <see cref="IdleExit"/> without work or when the worker closes.
/// </summary>
internal sealed class LocalSessionWorker
{
    private static readonly TimeSpan IdleExit=TimeSpan.FromSeconds(30);
    private readonly object sync=new();
    private readonly TimeProvider clock;
    private readonly Queue<object> queue=new();
    private readonly Queue<LocalSessionWork> completed=new();
    private readonly ManualResetEventSlim closeSignal=new(false);
    private LocalReplicationApplication application;
    private Thread? thread;
    private object? running;
    private long generation;
    private int outstanding,outstandingBytes,controlPending;
    private bool closing;
    private volatile LocalApplicationView view;
    private sealed record RestartEntry(NativeObjectIdBlock Block);
    private sealed record CloseEntry;
    internal LocalSessionWorkerSettings Settings{get;}
    internal LocalApplicationView View=>view;
    internal long Dropped{get{lock(sync)return dropped;}}
    private long dropped;
    /// <summary>A restart on the worker failed: the session closes at its next harvest (as a failed synchronous restart closes it).</summary>
    internal bool Faulted{get{lock(sync)return faulted;}}
    private bool faulted;
    /// <summary>Work items the transport handed over that are neither answered inline, harvested nor dropped yet.</summary>
    internal int Outstanding{get{lock(sync)return outstanding;}}
    internal bool IsIdle{get{lock(sync)return outstanding==0&&controlPending==0&&!closing;}}
    /// <summary>The current application; only the transport thread may use it, and only while <see cref="IsIdle"/>.</summary>
    internal LocalReplicationApplication Application{get{lock(sync)return application;}}

    internal LocalSessionWorker(LocalReplicationApplication application,LocalSessionWorkerSettings settings,TimeProvider clock)
    {this.application=application;Settings=settings;this.clock=clock;view=application.View();}

    internal bool CanAccept(int bytes){lock(sync)return outstanding<Settings.MaximumPendingItems&&bytes<=Settings.MaximumPendingBytes-outstandingBytes;}

    internal LocalSessionWork Enqueue(LocalSessionWork work)
    {
        lock(sync)
        {
            ObjectDisposedException.ThrowIf(closing,this);
            work.BudgetStartedAt=clock.GetTimestamp();
            outstanding++;outstandingBytes+=work.Bytes;queue.Enqueue(work);
            EnsureThread();Monitor.PulseAll(sync);
        }
        return work;
    }
    /// <summary>The generation new work belongs to; it ends with a transport restart and with the close.</summary>
    internal long Generation{get{lock(sync)return generation;}}
    /// <summary>True when <paramref name="work"/> is the only outstanding item and nothing else occupies the worker: it may be answered inline.</summary>
    internal bool IsAlone(LocalSessionWork work){lock(sync)return outstanding==1&&controlPending==0&&completed.Count==0;}

    internal enum InlineResult{Prepared,Failed,TimedOut}
    /// <summary>
    /// Waits for the item's Prepare up to the inline budget, measured on the session clock (a replay clock that stands still never times
    /// out; budget zero never waits). Prepared: the worker holds the plan until <see cref="CommitInline"/> or <see cref="Settle"/>.
    /// Failed: the item is over (its Prepare rolled itself back) and <see cref="LocalSessionWork.Error"/> is the exception.
    /// </summary>
    internal InlineResult WaitInline(LocalSessionWork work)
    {
        var budget=Settings.InlineBudget;
        if(budget==TimeSpan.Zero)return InlineResult.TimedOut;
        var started=work.BudgetStartedAt;var real=ReferenceEquals(clock,TimeProvider.System);
        lock(sync)
        {
            while(work.Phase is not(LocalSessionWork.WorkPhase.Prepared or LocalSessionWork.WorkPhase.Failed))
            {
                if(budget==Timeout.InfiniteTimeSpan){Monitor.Wait(sync);continue;}
                var remaining=budget-clock.GetElapsedTime(started);
                if(remaining<=TimeSpan.Zero)return InlineResult.TimedOut;
                // An injected clock does not wake a waiter: look at it every millisecond of real time.
                Monitor.Wait(sync,real?remaining:TimeSpan.FromMilliseconds(1));
            }
            if(work.Phase==LocalSessionWork.WorkPhase.Prepared)return InlineResult.Prepared;
            // Failed. (An item dropped while it waited in the queue has left the accounting already; its commands are gone with it.)
            if(!work.Forgotten){work.CommandsReturned=true;Forget(work);}
            return InlineResult.Failed;
        }
    }
    /// <summary>Inline: Commit on the worker thread, then the plan is disposed. A Commit exception is rethrown here (the plan rolled back).</summary>
    internal void CommitInline(LocalSessionWork work)
    {
        lock(sync)
        {
            work.Verdict=LocalSessionWork.WorkVerdict.CommitInline;Monitor.PulseAll(sync);
            while(work.Phase!=LocalSessionWork.WorkPhase.Finished)Monitor.Wait(sync);
            work.CommandsReturned=true;Forget(work);
        }
        if(work.Error is {} error)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    /// <summary>
    /// The transport accepted the packet without the item's result (budget over, or work pending before it): the worker commits it when its
    /// Prepare is done and keeps the emissions for <see cref="TryTakeCompleted"/>.
    /// </summary>
    internal void Defer(LocalSessionWork work)
    {
        lock(sync)
        {
            work.Verdict=LocalSessionWork.WorkVerdict.Deferred;
            if(work.Phase==LocalSessionWork.WorkPhase.Failed)
            {
                // A busy store found between the budget's end and this call (the store's bounded wait is as long as the default budget):
                // the worker waits for this decision and now retries. Any other failure in that gap is over, with that error.
                if(work.AwaitingVerdict){work.Phase=LocalSessionWork.WorkPhase.Running;work.Error=null;}
                else Complete(work);
            }
            Monitor.PulseAll(sync);
        }
    }
    /// <summary>
    /// End of the transport's use of an item that was neither committed inline nor deferred (the packet was rejected after Prepare, or by
    /// flow control while it ran): a prepared plan is rolled back now, as the synchronous path does; a running item rolls back when its
    /// Prepare returns and nobody waits for it. A no-op for a settled item.
    /// </summary>
    internal void Settle(LocalSessionWork work)
    {
        lock(sync)
        {
            if(work.Verdict!=LocalSessionWork.WorkVerdict.None)return;
            if(work.Phase==LocalSessionWork.WorkPhase.Failed){work.CommandsReturned=true;Forget(work);return;}
            work.Verdict=LocalSessionWork.WorkVerdict.Rollback;
            if(work.Phase!=LocalSessionWork.WorkPhase.Prepared){work.Abandoned=true;return;}
            Monitor.PulseAll(sync);
            while(work.Phase!=LocalSessionWork.WorkPhase.Finished)Monitor.Wait(sync);
            work.CommandsReturned=true;Forget(work);
        }
    }
    /// <summary>The next finished deferred item of the current generation, in the order the work was accepted. Release it afterwards.</summary>
    internal bool TryTakeCompleted(out LocalSessionWork work){lock(sync)return completed.TryDequeue(out work!);}
    /// <summary>The transport staged (or discarded) a harvested item's result: its buffers are wiped and its commands released.</summary>
    internal void Release(LocalSessionWork work){lock(sync)Forget(work);}
    /// <summary>
    /// Runs a short application call on the calling (transport) thread when no work is outstanding, so nothing else can touch the
    /// application meanwhile; false (nothing ran) while the worker is busy. Used for the poll's due controller letters.
    /// </summary>
    internal bool TryRunIdle<T>(Func<LocalReplicationApplication,T> call,out T result)
    {
        LocalReplicationApplication current;
        lock(sync){if(outstanding!=0||controlPending!=0||closing){result=default!;return false;}current=application;}
        result=call(current);return true;
    }
    /// <summary>The idle transport restarted the application itself (today's path): a new generation with <paramref name="next"/>.</summary>
    internal void ResetIdle(LocalReplicationApplication next)
    {
        lock(sync){generation++;DropPending("transport-restart");application=next;view=next.View();}
    }
    /// <summary>
    /// A transport restart while work is pending: the generation ends now (queued items never run, the running item's result is dropped)
    /// and the application is replaced on the worker thread, after the running item.
    /// </summary>
    internal void EnqueueRestart(NativeObjectIdBlock block)
    {
        lock(sync)
        {
            generation++;DropPending("transport-restart");
            view=application.FreshView(block);
            queue.Enqueue(new RestartEntry(block));controlPending++;EnsureThread();Monitor.PulseAll(sync);
        }
    }
    /// <summary>
    /// Ends the worker: the generation ends, queued and finished items are dropped and wiped. An idle worker disposes the application here;
    /// a busy one disposes it on its thread after the running item, and this call waits for that at most <paramref name="wait"/>.
    /// </summary>
    internal void Close(TimeSpan wait)
    {
        LocalReplicationApplication? idle=null;
        lock(sync)
        {
            if(closing)return;
            closing=true;generation++;DropPending("session-closed");closeSignal.Set();
            // What a disposed application reports (no membership), at once: the session's state summary must not wait for the worker.
            view=view with{ControllerRecognized=false,PeerState=EdServerSessionPeerState.None};
            if(running is null&&queue.Count==0)idle=application;
            else{queue.Enqueue(new CloseEntry());controlPending++;}
            Monitor.PulseAll(sync);
        }
        if(idle is not null){idle.Dispose();return;}
        var started=Stopwatch.GetTimestamp();
        lock(sync)
            while(controlPending>0)
            {
                var remaining=wait-Stopwatch.GetElapsedTime(started);
                if(remaining<=TimeSpan.Zero)break; // abandoned: the thread disposes the application when the item returns
                Monitor.Wait(sync,remaining);
            }
    }
    /// <summary>Waits until nothing is queued or running (finished items may still wait for their harvest).</summary>
    internal bool WaitIdle(TimeSpan limit)
    {
        var started=Stopwatch.GetTimestamp();
        lock(sync)
            while(running is not null||queue.Count!=0)
            {
                var remaining=limit-Stopwatch.GetElapsedTime(started);
                if(remaining<=TimeSpan.Zero)return false;
                Monitor.Wait(sync,remaining);
            }
        return true;
    }

    // ---- under the lock ----
    private void EnsureThread()
    {
        if(thread is not null)return;
        thread=new Thread(Loop){IsBackground=true,Name="edo-session-"+view.RoleName};
        thread.Start();
    }
    /// <summary>The item leaves the worker's accounting: buffers wiped, commands released.</summary>
    private void Forget(LocalSessionWork work)
    {
        if(work.Forgotten)return;
        work.Forgotten=true;outstanding--;outstandingBytes-=work.Bytes;Wipe(work);Monitor.PulseAll(sync);
    }
    private static void Wipe(LocalSessionWork work)
    {
        if(work.Emissions is {} emissions){foreach(var emission in emissions)CryptographicOperations.ZeroMemory(emission.Payload);emissions.Clear();}
        work.Emissions=null;work.Stage=null;work.Plan=null;
        if(!work.CommandsReturned)foreach(var command in work.Owned)command.Dispose();
    }
    private void Drop(LocalSessionWork work,string reason)
    {
        var ran=work.Phase!=LocalSessionWork.WorkPhase.Queued;
        // A queued item never reaches the worker again: whoever still waits for it (an inline wait without a budget) sees it as failed.
        if(!ran){work.Error??=new InvalidDataException("application-closed");work.Phase=LocalSessionWork.WorkPhase.Failed;}
        dropped++;Forget(work);
        OfflineDiagnostics.Current?.Write("warning","protocol.replication","work.dropped","Application work of an ended session generation was dropped.",
            new Dictionary<string,string?>{["sessionRole"]=view.RoleName,["reason"]=reason,["ran"]=ran.ToString(),
                ["commands"]=work.Commands.Count.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>Queued and finished items of the generation that just ended; the running item is dropped when it returns.</summary>
    private void DropPending(string reason)
    {
        var kept=new List<object>();
        while(queue.TryDequeue(out var entry))if(entry is LocalSessionWork work)Drop(work,reason);else kept.Add(entry);
        foreach(var entry in kept)queue.Enqueue(entry);
        while(completed.TryDequeue(out var finished))Drop(finished,reason);
    }
    /// <summary>A deferred item is done: to the harvest queue, or dropped when its generation ended meanwhile.</summary>
    private void Complete(LocalSessionWork work)
    {
        work.Phase=LocalSessionWork.WorkPhase.Finished;
        if(work.Generation!=generation||closing)Drop(work,closing?"session-closed":"transport-restart");else completed.Enqueue(work);
        Monitor.PulseAll(sync);
    }

    // ---- the worker thread ----
    private void Loop()
    {
        for(;;)
        {
            object entry;
            lock(sync)
            {
                while(queue.Count==0)
                {
                    if(closing||!Monitor.Wait(sync,IdleExit)&&queue.Count==0){thread=null;return;}
                }
                entry=queue.Dequeue();running=entry;
            }
            try
            {
                switch(entry)
                {
                    case LocalSessionWork work:Run(work);break;
                    case RestartEntry restart:Restart(restart.Block);break;
                    case CloseEntry:application.Dispose();break;
                }
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                // Nothing may end the worker thread: a session whose worker died would acknowledge work that never runs.
                OfflineDiagnostics.Current?.Write("error","protocol.replication","work.crashed","The session worker caught an unexpected failure.",
                    new Dictionary<string,string?>{["sessionRole"]=view.RoleName},error);
                // An item that crashed outside its guarded calls (a rollback or view that threw) must still end: nobody may wait for it
                // forever and it must leave the accounting. It ends as a failure of whatever the transport decided for it.
                if(entry is LocalSessionWork crashed)
                    lock(sync)
                    {
                        crashed.Error??=error;crashed.Plan=null;
                        if(crashed.Forgotten||crashed.Phase==LocalSessionWork.WorkPhase.Finished){}
                        else if(crashed.Verdict==LocalSessionWork.WorkVerdict.Deferred)Complete(crashed);
                        else if(crashed.Abandoned)Forget(crashed);
                        else if(crashed.Verdict==LocalSessionWork.WorkVerdict.None)crashed.Phase=LocalSessionWork.WorkPhase.Failed;
                        else crashed.Phase=LocalSessionWork.WorkPhase.Finished;
                        Monitor.PulseAll(sync);
                    }
            }
            lock(sync)
            {
                running=null;if(entry is not LocalSessionWork)controlPending--;
                Monitor.PulseAll(sync);
            }
        }
    }
    private void Restart(NativeObjectIdBlock block)
    {
        try
        {
            var next=application.Restart(block);
            application.Dispose();
            lock(sync){application=next;view=next.View();}
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(sync)faulted=true;
            OfflineDiagnostics.Current?.Write("error","protocol.replication","work.restart.failed","The application could not be restarted after a transport restart.",
                new Dictionary<string,string?>{["sessionRole"]=view.RoleName},error);
        }
    }
    private void Run(LocalSessionWork work)
    {
        LocalReplicationApplication current;
        var started=Stopwatch.GetTimestamp();
        lock(sync)
        {
            // Normally already removed from the queue when its generation ended.
            if(work.Generation!=generation){Drop(work,closing?"session-closed":"transport-restart");return;}
            // The transport rejected the packet (flow control) before this item started: nothing to run, nothing to roll back.
            if(work.Verdict==LocalSessionWork.WorkVerdict.Rollback){Forget(work);return;}
            current=application;work.Phase=LocalSessionWork.WorkPhase.Running;
            work.QueueMilliseconds=Stopwatch.GetElapsedTime(work.EnqueuedAt,started).TotalMilliseconds;
        }
        var waits=NativeCallTiming.BeginWaits();
        LocalReplicationApplication.Plan? plan=null;Exception? error=null;
        Delay(work);
        for(;;)
        {
            // Before the attempt: the pause to the next one counts from here (start to start), so it does not depend on how long an attempt takes.
            var attemptAt=clock.GetTimestamp();
            work.Attempts++;
            try
            {
                plan=current.Prepare(work.Commands,work.ClientBase,work.Mtu,work.ReceivedTime,work.SentTime,work.SelectedSystem,work.NowMilliseconds);
                error=null;
            }
            catch(Exception failure)when(failure is not OutOfMemoryException){plan=null;error=failure;}
            lock(sync)
            {
                if(error is null)
                {
                    if(work.Verdict==LocalSessionWork.WorkVerdict.None)
                    {
                        // Inline: the transport decides (commit, roll back, or accept the packet without the result).
                        work.Plan=plan;work.Phase=LocalSessionWork.WorkPhase.Prepared;Monitor.PulseAll(sync);
                        while(work.Verdict==LocalSessionWork.WorkVerdict.None)Monitor.Wait(sync);
                    }
                    break;
                }
                if(work.Verdict==LocalSessionWork.WorkVerdict.None)
                {
                    // Inline failure: the transport rejects the packet as the synchronous path does (not acknowledged, retransmitted).
                    work.Error=error;work.Phase=LocalSessionWork.WorkPhase.Failed;Stamp(work,started,waits);
                    // Unless the store was only busy and the transport is just now deciding to accept the packet without the result (the
                    // store's bounded wait and the default budget are both 250 ms, so the two timers meet by construction): then the group
                    // is acknowledged after all and nobody retransmits it. Wait for the decision, as a prepared item does.
                    work.AwaitingVerdict=IsTransient(error);Monitor.PulseAll(sync);
                    while(work.AwaitingVerdict&&work.Verdict==LocalSessionWork.WorkVerdict.None&&!work.Forgotten)Monitor.Wait(sync);
                    work.AwaitingVerdict=false;
                    if(work.Verdict!=LocalSessionWork.WorkVerdict.Deferred){Report(work,false,error);return;}
                }
                if(work.Verdict!=LocalSessionWork.WorkVerdict.Deferred||work.Generation!=generation||closing||!IsTransient(error))break;
                // Acknowledged work whose store was busy: the client will not retransmit it, so the retry happens here, for as long as the
                // client would have retransmitted (RetryLifetime from the packet's arrival), one attempt per RetryPause, both on the session
                // clock. Each attempt runs the whole item again, earlier commands of the group included: what a retransmitted group does.
                if(!PauseBeforeRetry(work,attemptAt))break;
            }
        }
        var deferred=work.Verdict==LocalSessionWork.WorkVerdict.Deferred;
        if(plan is not null)
        {
            if(work.Verdict==LocalSessionWork.WorkVerdict.Rollback)plan.Dispose();
            else
            {
                try
                {
                    plan.Commit();
                    if(deferred)
                    {
                        var copies=new List<(LocalApplicationCommand,byte[],bool)>(plan.Emissions.Count);
                        foreach(var emission in plan.Emissions)copies.Add((emission.Owner,emission.Payload.ToArray(),emission.Reliable));
                        work.Emissions=copies;
                    }
                }
                catch(Exception failure)when(failure is not OutOfMemoryException){error=failure;}
                finally{plan.Dispose();}
                var committed=current.View();
                lock(sync)if(work.Generation==generation&&ReferenceEquals(application,current))view=committed;
            }
        }
        lock(sync)
        {
            work.Error=error;work.Plan=null;Stamp(work,started,waits);
            if(work.Verdict==LocalSessionWork.WorkVerdict.Deferred)Complete(work);
            else if(work.Abandoned)Forget(work); // rolled back, nobody waits
            else{work.Phase=LocalSessionWork.WorkPhase.Finished;Monitor.PulseAll(sync);}
        }
        Report(work,deferred,error);
    }
    /// <summary>
    /// Lock held. Waits until RetryPause after the last attempt's start, on the session clock; false when the item must not be tried again: its lifetime is over, its generation
    /// ended (close, transport restart) or the worker closes. Checked again after the pause, so no attempt runs on an ended generation.
    /// </summary>
    private bool PauseBeforeRetry(LocalSessionWork work,long attemptAt)
    {
        var real=ReferenceEquals(clock,TimeProvider.System);var paused=attemptAt;
        for(;;)
        {
            if(work.Generation!=generation||closing)return false;
            if(clock.GetElapsedTime(work.BudgetStartedAt)>=Settings.RetryLifetime)return false;
            var remaining=Settings.RetryPause-clock.GetElapsedTime(paused);
            if(remaining<=TimeSpan.Zero)return true;
            // An injected clock does not wake a waiter: look at it every millisecond of real time (close and restart pulse the lock).
            Monitor.Wait(sync,real?remaining:TimeSpan.FromMilliseconds(1));
        }
    }
    private static void Stamp(LocalSessionWork work,long started,NativeCallTiming.Waits waits)
    {
        work.WorkMilliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;work.StoreWaitMilliseconds=waits.StoreMilliseconds;
    }
    /// <summary>Timing row of one work item (spec 3.6): values only, never a payload.</summary>
    private void Report(LocalSessionWork work,bool deferred,Exception? error)
    {
        if(OfflineDiagnostics.Current is not {} log)return;
        var invariant=CultureInfo.InvariantCulture;
        log.Write(deferred?"info":"debug","protocol.rpc","rpc.work",deferred?"Application work finished after its packet was acknowledged.":"Application work finished within the inline budget.",
            new Dictionary<string,string?>{["sessionRole"]=view.RoleName,["commands"]=work.Commands.Count.ToString(invariant),
                ["queueMs"]=work.QueueMilliseconds.ToString("0.###",invariant),["workMs"]=work.WorkMilliseconds.ToString("0.###",invariant),
                ["storeWaitMs"]=work.StoreWaitMilliseconds.ToString("0.###",invariant),["deferred"]=deferred?"true":"false",
                ["attempts"]=work.Attempts.ToString(invariant),["outcome"]=error is null?(work.Verdict==LocalSessionWork.WorkVerdict.Rollback?"rolled-back":"committed"):"failed"});
    }
    /// <summary>EDO_TEST_DELAY_RPC: real time inside the work item, before its Prepare; ended early by the close.</summary>
    private void Delay(LocalSessionWork work)
    {
        if(Settings.TestDelays.Count==0)return;
        var total=0;
        foreach(var command in work.Commands)
        {
            if(command.Call is not {} call||call.PayloadBits<8)continue;
            var method=call.CopyPayload();
            var wanted=Settings.TestDelays.TryGetValue(method[0],out var delay)?delay:0;
            CryptographicOperations.ZeroMemory(method);
            total=Math.Max(total,wanted);
        }
        if(total<=0)return;
        OfflineDiagnostics.Current?.Write("warning","protocol.rpc","rpc.work.test-delay","TEST delay switch: this work item is delayed.",
            new Dictionary<string,string?>{["sessionRole"]=view.RoleName,["delayMs"]=total.ToString(CultureInfo.InvariantCulture)});
        closeSignal.Wait(total);
    }
    /// <summary>The bounded store wait expired ("mission-store-busy", "cargo-store-busy", ...): the same rule as the session's poison breaker.</summary>
    internal static bool IsTransient(Exception error)=>error.Message.EndsWith("-store-busy",StringComparison.Ordinal);
}
