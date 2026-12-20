using System.Diagnostics;
using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The time budget of one cold mission board build (perf 2026-11-20). The world reads of a board (destination systems, sightseeing stops, megaship targets)
/// each may build a starsystem document whose economy-pack shard is not parsed: 1.5..4 s per shard. EVIDENCE (TEST 2026-11-19 23:51:20, a system under
/// Thargoid attack, test mode, every family opted in, EDO_SIGHTS_BEACONS on): the sightseeing stop check read the served documents of about 35 beacon systems
/// in 9 shards in system-address order; the process pool keeps two shards, so it parsed 19 shards in 52.8 s while the RPC80 waited, and the client gave up
/// on the RPC82 reply and dropped to the main menu.
/// <para>Every such read loop asks <see cref="Allows"/> before a read, saying whether that read is cold (INativeMissionWorld.DocumentCold / SystemCold:
/// it may parse a shard). A warm read (document built, system in memory) is always made. Within the budget nothing changes (the board is exactly the
/// board it was); past it, the remaining cold reads are skipped and the board is built from what was read: fewer far destinations, stops or targets,
/// never an invalid offer. Not a hard stop: the read under way finishes, so a build ends within the budget plus one cold read.</para>
/// <para>While the board's warm-up preloads its systems (outside the store) a query does not wait for it and starts no cold read at all
/// (<see cref="ForbidCold"/>): a cold read could queue behind the parse the preload is making (one parse at a time per process).</para>
/// <para>A cut board is degraded: it lives <see cref="NativeMissionServices.DegradedBoardSeconds"/> instead of the full lifetime, so the next digest query
/// after that (the next board screen opened; tab queries keep the board whose digest the client shows) rebuilds it from the reads now cached. ACCEPTED: a cut also moves the board's later draws (a family that gets fewer stops or destinations draws a
/// different number of times from the shared board stream, so the offers of later passes differ from the full board's); only a board within its budget
/// is byte-identical to the board built warm.</para>
/// <para>The warm-up (<see cref="NativeMissionServices.Warm"/>) makes the same reads ahead of the query under the larger <see cref="WarmLimit"/>, after its
/// preload parsed their systems outside the store.</para>
/// </summary>
internal sealed class NativeBoardBudget
{
    /// <summary>POLICY: the cold world reads of one board build stop being started after this (worst case about this plus one shard parse, 4 s).</summary>
    internal static readonly TimeSpan DefaultLimit=TimeSpan.FromSeconds(3);
    /// <summary>POLICY: the warm-up's own bound. It holds the store (every data and mission call waits), and its preload normally leaves it only document
    /// builds of parsed systems; when the preload could not (catalog pack not open yet, read cache evicted) it stops here and the board budget covers the rest.</summary>
    internal static readonly TimeSpan WarmLimit=TimeSpan.FromSeconds(10);
    private readonly Func<TimeSpan> elapsed;
    private readonly Dictionary<string,int> skipped=new(StringComparer.Ordinal);
    private bool forbidCold;
    /// <param name="elapsed">The time spent so far (tests inject a clock that slow reads advance); null: a stopwatch started now.</param>
    internal NativeBoardBudget(TimeSpan limit,Func<TimeSpan>? elapsed=null)
    {
        Limit=limit;
        if(elapsed is null){var watch=Stopwatch.StartNew();this.elapsed=()=>watch.Elapsed;}
        else this.elapsed=elapsed;
    }
    internal TimeSpan Limit{get;}
    internal TimeSpan Elapsed=>elapsed();
    /// <summary>No cold read is started at all (the warm-up's preload is parsing this board's shards).</summary>
    internal NativeBoardBudget ForbidCold(){forbidCold=true;return this;}
    /// <summary>True for a warm read, and for a cold one while the budget lasts; otherwise false, and the skipped read is counted under <paramref name="stage"/>.</summary>
    internal bool Allows(string stage,bool cold)
    {
        if(!cold||!forbidCold&&elapsed()<Limit)return true;
        skipped[stage]=skipped.GetValueOrDefault(stage)+1;
        return false;
    }
    /// <summary>Whether a read was skipped (the board is degraded).</summary>
    internal bool Cut=>skipped.Count>0;
    /// <summary>The skipped reads per stage, e.g. "stops:12,destinations:2" (diagnostics).</summary>
    internal string Summary=>string.Join(",",skipped.OrderBy(entry=>entry.Key,StringComparer.Ordinal).Select(entry=>entry.Key+":"+entry.Value.ToString(CultureInfo.InvariantCulture)));
}
