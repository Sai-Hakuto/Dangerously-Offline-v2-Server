using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Text messages for the client's ServerAdmin controller (RPC0, <see cref="EdServerAdminTextMessageCodec"/>), published by the data
/// services and delivered by the commander's missions-role replication session (<see cref="LocalReplicationApplication"/>, timer path
/// TakeDueControllerLetters) once its controller's first state is acknowledged.
/// EVIDENCE (private captures full-20261027-024126, full-20261101-000606): the official server sent <c>&lt;engineerUpdate&gt;</c> on the
/// ServerAdmin object that carried the missions calls (47/89/90 out, 86/90 in; never RPC3/12/133), not on the island one.
/// A message is due <see cref="NotBeforeMilliseconds"/> after it was published, so it follows the HTTP reply of the request that
/// published it (EVIDENCE: in all 18 captured rolls the RPC0 arrived 0.05-0.29 s after the craft reply). Bounded per commander
/// (<see cref="MaximumPerCommander"/>, oldest dropped) and by age (<see cref="MaximumAgeMilliseconds"/>), so a commander without a live
/// session never holds more than a few stale messages. Thread-safe: services publish on request threads, sessions take on
/// their poll thread.
/// </summary>
internal sealed class NativeServerAdminMessages(Func<long>? clock=null)
{
    internal const int MaximumPerCommander=16;
    internal const long MaximumAgeMilliseconds=60_000,NotBeforeMilliseconds=100;
    /// <summary>The process-wide outbox (data services and replication sessions of one offline runtime share it).</summary>
    internal static NativeServerAdminMessages Shared{get;}=new();
    private readonly Func<long> clock=clock??(()=>Environment.TickCount64);
    private readonly Dictionary<uint,Queue<(long At,string Text)>> pending=[];
    private readonly Lock gate=new();

    internal void Publish(uint nativeUserId,string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if(nativeUserId==0||text.Length==0||System.Text.Encoding.UTF8.GetByteCount(text)>EdServerAdminTextMessageCodec.MaximumTextBytes)
            throw new ArgumentException("Invalid ServerAdmin text message.");
        lock(gate)
        {
            if(!pending.TryGetValue(nativeUserId,out var queue))pending[nativeUserId]=queue=new();
            queue.Enqueue((clock(),text));
            while(queue.Count>MaximumPerCommander)queue.Dequeue();
        }
    }

    /// <summary>Removes and returns the commander's due messages, oldest first; expired ones are dropped, later ones stay queued.</summary>
    internal IReadOnlyList<string> Take(uint nativeUserId)
    {
        lock(gate)
        {
            if(!pending.TryGetValue(nativeUserId,out var queue))return [];
            var now=clock();var due=new List<string>();
            while(queue.TryPeek(out var item)&&now-item.At>=NotBeforeMilliseconds)
            {
                queue.Dequeue();
                if(now-item.At<=MaximumAgeMilliseconds)due.Add(item.Text);
            }
            if(queue.Count==0)pending.Remove(nativeUserId);
            return due;
        }
    }
}
