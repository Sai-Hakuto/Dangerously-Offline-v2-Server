namespace DangerouslyOffline.Client;

/// <summary>Where a probe's server consent stands (<see cref="ProbeConsentGate"/>).</summary>
public enum ProbeConsentPhase{Waiting,Refused,Consented}

/// <summary>
/// The server consent of a TEST probe poller before it arms (the navigator executor, the guard probe, the autopilot probe). It never gives up for the
/// process: owner report 2026-11-16, the navigator started in the launcher, the game session came about 80 s later than the old 120 s consent window
/// allowed, and the executor stayed disarmed for the whole launch.
/// <list type="bullet">
/// <item>A schema-valid answer: consent (the caller arms). Only the caller's first consent matters; it never asks the gate again after that.</item>
/// <item>A definite "no" (404: the server has no such route or setting; a 200 that is not the probe's schema) <see cref="Refusals"/> times in a row:
/// <see cref="ProbeConsentPhase.Refused"/>, asked again every <see cref="RefusedRetryMilliseconds"/> (a restarted or reconfigured server can still say
/// yes; the cost is one tiny GET per half minute).</item>
/// <item>Anything else (no reply, 401 before the game logs in, 403, 409, 5xx): not an answer yet; asked again after a back-off from
/// <see cref="FirstRetryMilliseconds"/> doubling up to <see cref="MaxRetryMilliseconds"/>.</item>
/// </list>
/// Pure and single-threaded (each poller owns one); the tests drive it directly.
/// </summary>
public sealed class ProbeConsentGate
{
    public const int Refusals=3;
    public const long FirstRetryMilliseconds=1_000,MaxRetryMilliseconds=10_000,RefusedRetryMilliseconds=30_000;

    private int refusals;
    private long backoff;

    public ProbeConsentPhase Phase{get;private set;}=ProbeConsentPhase.Waiting;
    /// <summary>The last observed status word for the logs and the probe's report: an HTTP status, or "-" for no reply, or "schema".</summary>
    public string LastAnswer{get;private set;}="";

    /// <summary>One poll's outcome before consent.</summary>
    /// <param name="status">The reply's HTTP status; null when the call failed (no reply).</param>
    /// <param name="accepted">The reply carried a schema-valid intent.</param>
    /// <param name="pollMilliseconds">The probe's normal poll period.</param>
    /// <returns>How long to wait before the next poll, and whether <see cref="Phase"/> changed (the caller writes one row then).</returns>
    public (long WaitMilliseconds,bool Changed) Observe(int? status,bool accepted,long pollMilliseconds)
    {
        var before=Phase;
        LastAnswer=accepted?"200":status is null?"-":status==200?"schema":status.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        long wait;
        if(accepted)
        {
            Phase=ProbeConsentPhase.Consented;refusals=0;backoff=0;wait=pollMilliseconds;
        }
        else if(status is 404 or 200)
        {
            backoff=0;
            if(++refusals>=Refusals)Phase=ProbeConsentPhase.Refused;
            wait=Phase==ProbeConsentPhase.Refused?RefusedRetryMilliseconds:pollMilliseconds;
        }
        else
        {
            // Not an answer: a definite refusal needs consecutive ones. A Refused gate keeps its slow cadence (a live server's bridge hiccup is not news).
            refusals=0;
            backoff=backoff==0?FirstRetryMilliseconds:Math.Min(backoff*2,MaxRetryMilliseconds);
            wait=Phase==ProbeConsentPhase.Refused?RefusedRetryMilliseconds:backoff;
        }
        return (wait,Phase!=before);
    }
}

/// <summary>
/// Rate limit for a probe poller's failure rows (owner run 2026-11-16: every navigator poll failed with a 400 for ten minutes and the log showed one
/// "no consent yet" row, nothing else). Each reason is written at most once every <see cref="RepeatMilliseconds"/> (a new reason at once; two reasons
/// that alternate do not write a row per poll), with the number of failures not written since the last row. The first success after failures is
/// reported once (the caller writes a "recovered" row). Pure and single-threaded (each poller owns one); the tests drive it directly.
/// </summary>
public sealed class ProbePollFailures
{
    public const long RepeatMilliseconds=60_000;
    /// <summary>Reasons remembered at most (a poller has a handful; past this the memory starts again).</summary>
    public const int MaximumReasons=32;
    private readonly Dictionary<string,long> written=new(StringComparer.Ordinal);
    private int unwritten,failures;

    /// <summary>Failures since the last success.</summary>
    public int Failures=>failures;

    /// <summary>One failed poll. Returns whether to write a row now and how many failures (any reason) were not written since the last row.</summary>
    public (bool Write,int Suppressed) Failed(string reason,long now)
    {
        ArgumentNullException.ThrowIfNull(reason);
        failures++;
        if(!written.TryGetValue(reason,out var at)||now-at>=RepeatMilliseconds)
        {
            if(written.Count>=MaximumReasons&&!written.ContainsKey(reason))written.Clear();
            written[reason]=now;
            var suppressed=unwritten;unwritten=0;
            return (true,suppressed);
        }
        unwritten++;
        return (false,0);
    }

    /// <summary>One good poll. Returns the number of failures before it when it ends a failure run (the caller writes one row then), else 0.</summary>
    public int Succeeded()
    {
        var before=failures;
        failures=0;unwritten=0;written.Clear();
        return before;
    }
}
