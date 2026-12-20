using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Switches of the per-role application worker of the replication sessions (docs/R3-SESSION-WORKER-SPEC.md): the session's network side
/// keeps acknowledging, keeping alive and retransmitting while game logic runs. A null object or <see cref="Enabled"/> false is today's
/// synchronous path, exactly. The type lives outside NativeOffline/Sessions on purpose (as <see cref="OfflineWorldSeams"/>): it is part of
/// the fixed surface the code in that folder consumes.
/// </summary>
public sealed record LocalSessionWorkerSettings
{
    /// <summary>On in the server host unless 0/off/false; off in the in-process runtime unless 1/on/true.</summary>
    public const string EnabledVariable="EDO_SESSION_WORKER";
    /// <summary>Milliseconds the transport waits for a packet's application work before it answers without it (0..600000).</summary>
    public const string InlineBudgetVariable="EDO_SESSION_INLINE_BUDGET_MS";
    /// <summary>TEST only: <c>method:milliseconds[,method:milliseconds...]</c>, e.g. <c>80:60000</c>; delays that controller method inside its work item.</summary>
    public const string TestDelayVariable="EDO_TEST_DELAY_RPC";
    /// <summary>See the step log of the spec (budget measurement): well above normal RPC work, well below the 1 s retransmit interval.</summary>
    public const int DefaultInlineBudgetMilliseconds=250;
    public const int MaximumInlineBudgetMilliseconds=600_000;
    public const int MaximumTestDelayMilliseconds=600_000;

    public bool Enabled{get;init;}
    /// <summary>Measured on the session's clock (the seam clock in replays). <see cref="Timeout.InfiniteTimeSpan"/>: never answer before the work is done.</summary>
    public TimeSpan InlineBudget{get;init;}=TimeSpan.FromMilliseconds(DefaultInlineBudgetMilliseconds);
    /// <summary>Controller method (first payload byte) to real milliseconds of delay inside the work item; empty in every live host.</summary>
    public IReadOnlyDictionary<byte,int> TestDelays{get;init;}=new Dictionary<byte,int>();
    /// <summary>How long closing a session waits for its running work item before abandoning it.</summary>
    public TimeSpan DisposeWait{get;init;}=TimeSpan.FromSeconds(2);
    /// <summary>Bound of work items (and of their datagram letter bytes) that wait for or run on one role's worker; beyond it the session closes (reply-spool-capacity).</summary>
    public int MaximumPendingItems{get;init;}=256;
    public int MaximumPendingBytes{get;init;}=4*1024*1024;
    /// <summary>
    /// Acknowledged work whose store was only busy ("*-store-busy") is retried by the worker for this long on the session clock, counted
    /// from the packet's arrival: as long as the client itself would have kept retransmitting the group (the reliable outbox lifetime).
    /// </summary>
    public TimeSpan RetryLifetime{get;init;}=TimeSpan.FromSeconds(60);
    /// <summary>Pause between two such attempts, on the session clock (the client's retransmit interval).</summary>
    public TimeSpan RetryPause{get;init;}=TimeSpan.FromSeconds(1);

    public static LocalSessionWorkerSettings FromEnvironment(bool defaultEnabled)=>Parse(Environment.GetEnvironmentVariable(EnabledVariable),
        Environment.GetEnvironmentVariable(InlineBudgetVariable),Environment.GetEnvironmentVariable(TestDelayVariable),defaultEnabled);

    public static LocalSessionWorkerSettings Parse(string? enabled,string? inlineBudget,string? testDelay,bool defaultEnabled)
    {
        var word=enabled?.Trim().ToLowerInvariant();
        var on=word switch{"1" or "on" or "true"=>true,"0" or "off" or "false"=>false,_=>defaultEnabled};
        var budget=int.TryParse(inlineBudget?.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var milliseconds)
            &&milliseconds<=MaximumInlineBudgetMilliseconds?milliseconds:DefaultInlineBudgetMilliseconds;
        return new(){Enabled=on,InlineBudget=TimeSpan.FromMilliseconds(budget),TestDelays=ParseDelays(testDelay)};
    }

    /// <summary>Malformed text is no delay at all (a TEST aid never fails a start).</summary>
    public static IReadOnlyDictionary<byte,int> ParseDelays(string? text)
    {
        var result=new Dictionary<byte,int>();
        if(string.IsNullOrWhiteSpace(text))return result;
        foreach(var part in text.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var pair=part.Split(':');
            if(pair.Length!=2||!byte.TryParse(pair[0].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var method)
                ||!int.TryParse(pair[1].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var delay)||delay>MaximumTestDelayMilliseconds)
                return new Dictionary<byte,int>();
            result[method]=delay;
        }
        return result;
    }
}
