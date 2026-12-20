using System.Diagnostics;

namespace DangerouslyOffline.Core;

/// <summary>
/// When a native data call started queueing in its host, before the host's own gates (the online host's per-session data gate and per-account lock).
/// The host stamps it in the calling flow; <see cref="OfflineGameData.InvokeAsync"/> reads it and reports the host wait on the call's <c>operation.end</c>
/// row (<c>hostWaitMs</c>), so the log separates queueing from a call's own work. Unset (0): the host queued nothing measurable (in-process callers).
/// </summary>
public static class NativeCallTiming
{
    private static readonly AsyncLocal<long> queuedAt = new();
    /// <summary>Stamps the calling flow's queue start (a <see cref="Stopwatch"/> timestamp; now when omitted). An async method's stamp reverts when it returns.</summary>
    public static void MarkQueued(long? timestamp = null) => queuedAt.Value = timestamp ?? Stopwatch.GetTimestamp();
    /// <summary>The flow's queue start, or null when no host stamped it.</summary>
    public static long? QueuedAt => queuedAt.Value is var value && value != 0 ? value : null;

    /// <summary>
    /// Time the calling flow spent waiting for locks outside its own work (R3 spec 3.6): the workspace store (its in-process gate and the
    /// <c>workspace.lock</c> file lease) and the world authority's gate. One object per data call or session work item; the store and the
    /// authority add to the flow's current one. Diagnostics only.
    /// </summary>
    public sealed class Waits
    {
        private long storeTicks, worldTicks;
        public double StoreMilliseconds => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref storeTicks)).TotalMilliseconds;
        public double WorldMilliseconds => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref worldTicks)).TotalMilliseconds;
        internal void AddStore(long ticks) => Interlocked.Add(ref storeTicks, ticks);
        internal void AddWorld(long ticks) => Interlocked.Add(ref worldTicks, ticks);
    }
    private static readonly AsyncLocal<Waits?> waits = new();
    /// <summary>Starts the wait account of the calling flow (it flows into the calls made from here; an async method's reverts when it returns).</summary>
    public static Waits BeginWaits() { var account = new Waits(); waits.Value = account; return account; }
    /// <summary>Adds a store wait that began at <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp) to the flow's account, if any.</summary>
    internal static void AddStoreWait(long started) => waits.Value?.AddStore(Stopwatch.GetTimestamp() - started);
    internal static void AddWorldWait(long started) => waits.Value?.AddWorld(Stopwatch.GetTimestamp() - started);
}
