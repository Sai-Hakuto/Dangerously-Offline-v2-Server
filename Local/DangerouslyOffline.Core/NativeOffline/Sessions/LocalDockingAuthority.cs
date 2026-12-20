namespace DangerouslyOffline.Core;

/// <summary>A committed DockingBays grant (RPC62 or RPC3 p8/p9) or renewal (RPC59) for a market.</summary>
internal readonly record struct LocalDockingBayAllocation(ulong Entity,ulong Market,bool Renewal);

/// <summary>
/// Server-issued docking authority for one account's launch. The savegame upload may record a NEW
/// market only while this ledger holds a live DockingBays allocation for that market in the current
/// system. Official captures (testing_tools/living-world/backend/DOCKING-AUTHORITY.md) show the
/// player's pad claim granted at the docking request, renewed every ~60 s while docked and released
/// only after undocking, so authority follows the local claim lease: one lease after the last grant
/// or renewal. Release does not revoke it. Player and NPC pad claims carry no distinguishing field;
/// any DockingBays grant for market X proves only that the client runs X's local instance (policy).
/// </summary>
internal sealed class LocalDockingAuthority
{
    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFF;
    internal const int MaximumEntries=256;
    private sealed record Entry(ulong Market,ulong System,long Expires);
    private readonly object gate=new();
    private readonly Func<long> clock;
    private readonly Dictionary<ulong,Entry> entries=[];
    internal LocalDockingAuthority(Func<long>? clock=null){this.clock=clock??(()=>Environment.TickCount64);}
    internal int Count{get{lock(gate)return entries.Count;}}
    /// <summary>Called (outside the lock, on the committing thread) with the market and system of every recorded grant, never for a renewal:
    /// the client runs that station's instance (the mission board warm-up starts from it). Must not block.</summary>
    internal Action<ulong,ulong>? Granted{get;set;}

    /// <summary>
    /// A grant records authority in the selected system; a renewal only extends an entry that still
    /// exists, so a consumed or system-cleared grant is not resurrected by its later renewals.
    /// </summary>
    internal void Observe(ulong? selectedSystem,LocalDockingBayAllocation allocation)
    {
        ulong granted=0;
        lock(gate)
        {
            var now=clock();Expire(now);
            if(allocation.Entity==0||allocation.Market==0||now>long.MaxValue-LocalResourceClaimAuthority.LeaseMilliseconds)return;
            var expires=now+LocalResourceClaimAuthority.LeaseMilliseconds;
            if(allocation.Renewal)
            {
                if(entries.TryGetValue(allocation.Entity,out var held)&&held.Market==allocation.Market)
                    entries[allocation.Entity]=held with{Expires=expires};
                return;
            }
            if(selectedSystem is not{} system||(system&SystemMask)==0)return;
            if(!entries.ContainsKey(allocation.Entity)&&entries.Count>=MaximumEntries)
                entries.Remove(entries.MinBy(item=>item.Value.Expires).Key);
            entries[allocation.Entity]=new(allocation.Market,system&SystemMask,expires);granted=system&SystemMask;
        }
        if(granted!=0)
            try{Granted?.Invoke(allocation.Market,granted);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","board.warm.failed","The docking-grant observer failed.",exception:error);}
    }

    /// <summary>Markets with live docking authority in this system; empty for no system.</summary>
    internal IReadOnlyCollection<ulong> Markets(ulong? system)
    {
        lock(gate)
        {
            Expire(clock());
            if(system is not{} value)return [];
            return entries.Values.Where(item=>item.System==(value&SystemMask)).Select(item=>item.Market).ToHashSet();
        }
    }

    /// <summary>Drops authority issued in any other system (a committed system change).</summary>
    internal void Retain(ulong? system)
    {
        lock(gate)
        {
            foreach(var entity in entries.Where(item=>system is not{} value||item.Value.System!=(value&SystemMask)).Select(item=>item.Key).ToList())
                entries.Remove(entity);
        }
    }

    /// <summary>A recorded docking consumes every outstanding grant.</summary>
    internal void Clear(){lock(gate)entries.Clear();}

    private void Expire(long now)
    {
        foreach(var entity in entries.Where(item=>item.Value.Expires<=now).Select(item=>item.Key).ToList())entries.Remove(entity);
    }
}
