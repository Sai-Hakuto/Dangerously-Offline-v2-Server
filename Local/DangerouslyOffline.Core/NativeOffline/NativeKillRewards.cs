using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// What the client says its kills pay in bounties: the controller call RPC130 (<see cref="EdServerKillRewardCodec"/>), one (issuer, credits) pair per
/// issuing faction, sent within milliseconds of PUT npc/kill. A committed call is credited in a store transaction of its own (the data host's settler), so
/// it needs no pairing with the kill: a resent datagram, a busy store or a repeated npc/kill neither loses the money nor pays it twice, and no data call waits.
/// <para>While a primary session of the commander is open (<see cref="Reporting"/>), npc/kill itself pays no bounty: no call means a clean victim. Without a
/// session (tests, tools) there is no such channel and the kill route uses its own price list.</para>
/// <para>A call leaves the queue only after its transaction is durable. The queue lives in memory: a server stopped in those milliseconds loses it.</para>
/// </summary>
internal sealed class NativeKillRewards(Func<long>? clock=null,TimeSpan? retry=null)
{
    internal static readonly NativeKillRewards Shared=new();
    /// <summary>A kill sent just before its session ended is still a reported one.</summary>
    internal const long ClosedGraceMilliseconds=60_000;
    internal const int MaximumPending=256,MaximumAttempts=12;
    private static readonly TimeSpan LongestRetry=TimeSpan.FromSeconds(30);
    /// <summary>One queued call and when it came (Unix seconds), compared by reference: two equal kills are two rewards.</summary>
    internal sealed class Entry(KillRewardCall call,long at){internal KillRewardCall Call{get;}=call;internal long At{get;}=at;}
    private readonly Func<long> clock=clock??(()=>Environment.TickCount64);
    private readonly TimeSpan retry=retry??TimeSpan.FromSeconds(1);
    private readonly object gate=new();
    private readonly Dictionary<uint,int> sessions=[];
    private readonly Dictionary<uint,long> closed=[];
    private readonly Dictionary<uint,List<Entry>> pending=[];
    private readonly Dictionary<uint,Func<Task>> settlers=[];
    private readonly Dictionary<uint,Task> running=[];

    /// <summary>A primary session of this commander is open until the result is disposed.</summary>
    internal IDisposable? Open(uint user)
    {
        if(user==0)return null;
        lock(gate)sessions[user]=sessions.GetValueOrDefault(user)+1;
        return new Release(()=>
        {
            lock(gate)
                if(sessions.GetValueOrDefault(user)<=1){sessions.Remove(user);closed[user]=clock();}
                else sessions[user]--;
        });
    }
    /// <summary>The commander's client reports its bounties here, so npc/kill credits none.</summary>
    internal bool Reporting(uint user)
    {
        lock(gate)return sessions.ContainsKey(user)||closed.TryGetValue(user,out var at)&&clock()-at<=ClosedGraceMilliseconds;
    }

    /// <summary>A committed RPC130 of this commander. Bonds (kind 0) stay priced by the server; a call that names another commander is not ours.
    /// The result completes when the queue has been worked off (tests await it); null when nothing was queued or no data host is there yet.</summary>
    internal Task? Publish(uint user,KillRewardCall call)
    {
        if(user==0||call.Kind!=EdServerKillRewardCodec.Bounty||call.Shares.Count==0)return null;
        if(!call.Commanders.Contains(user)){Warn("bounty.foreign","A reported kill reward names another commander; not credited here.");return null;}
        lock(gate)
        {
            if(!pending.TryGetValue(user,out var rows))pending[user]=rows=[];
            if(rows.Count<MaximumPending){rows.Add(new(call,OfflineGameData.UnixNow()));return Start(user);}
            Start(user);   // a loop that gave up on a broken store gets another chance
        }
        Warn("bounty.queue.full","Too many kill rewards wait for the store; this one was dropped.");
        return null;
    }

    /// <summary>The data host's transaction for this commander (<c>OfflineGameData.SettleKillRewardsAsync</c>): it credits <see cref="Pending"/> and calls
    /// <see cref="Settled"/> once that is durable. Rewards an earlier host left are worked off at once.</summary>
    internal IDisposable Register(uint user,Func<Task> settle)
    {
        lock(gate){settlers[user]=settle;Start(user);}
        return new Release(()=>{lock(gate)if(settlers.TryGetValue(user,out var known)&&known==settle)settlers.Remove(user);});
    }
    internal IReadOnlyList<Entry> Pending(uint user){lock(gate)return pending.TryGetValue(user,out var rows)?[..rows]:[];}
    internal void Settled(uint user,IReadOnlyList<Entry> done)
    {
        lock(gate)if(pending.TryGetValue(user,out var rows)){rows.RemoveAll(done.Contains);if(rows.Count==0)pending.Remove(user);}
    }

    /// <summary>Starts the commander's settle loop unless one runs already (it takes what is added meanwhile). Under the gate.</summary>
    private Task? Start(uint user)
    {
        if(running.TryGetValue(user,out var known))return known;
        if(!pending.ContainsKey(user)||!settlers.ContainsKey(user))return null;
        return running[user]=Task.Run(()=>RunAsync(user));
    }
    private async Task RunAsync(uint user)
    {
        for(var failures=0;;)
        {
            Func<Task>? settle;Entry first;
            // One critical section decides the end and frees the slot, so a reward added in between is never left waiting.
            lock(gate)
            {
                if(!pending.TryGetValue(user,out var rows)||!settlers.TryGetValue(user,out settle)){running.Remove(user);return;}
                first=rows[0];
            }
            try{await settle().ConfigureAwait(false);}
            catch(ObjectDisposedException){}   // a host on its way out; the next one goes on
            catch(Exception error){OfflineDiagnostics.Current?.Write("warning","business.combat","bounty.settle.failed","Kill rewards could not be stored; tried again.",exception:error);}
            lock(gate)
            {
                if(!pending.TryGetValue(user,out var left)||!ReferenceEquals(left[0],first)){failures=0;continue;}
                // Given up at once, not after another wait: the next kill or host then starts a new loop instead of joining one that is leaving.
                if(++failures>=MaximumAttempts){running.Remove(user);return;}
            }
            var wait=retry*Math.Pow(2,failures-1);
            await Task.Delay(wait<LongestRetry?wait:LongestRetry).ConfigureAwait(false);
        }
    }
    private static void Warn(string code,string text)=>OfflineDiagnostics.Current?.Write("warning","business.combat",code,text);
    private sealed class Release(Action action):IDisposable{private int done;public void Dispose(){if(Interlocked.Exchange(ref done,1)==0)action();}}
}
