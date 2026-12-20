namespace DangerouslyOffline.Server;

/// <summary>
/// Makes a process exit that the runtime starts by itself (SIGTERM from systemd, a closing console) wait for the graceful stop.
/// The runtime ends the process as soon as its ProcessExit handlers return, without waiting for the main flow; a handler that only
/// asked for the stop would let the process die while sessions are still being closed and saves flushed. So the handler asks for the
/// stop and then blocks until the main flow reports that it has disposed everything, or until <see cref="Limit"/> has passed.
/// (docs/contracts/server/Program.md, rule 24.)
/// </summary>
internal sealed class ProcessExitWait
{
    /// <summary>Upper bound of the wait; below systemd's default stop timeout (90 s) and the usual 30 s of container runtimes.</summary>
    internal static readonly TimeSpan Limit=TimeSpan.FromSeconds(25);
    private readonly TaskCompletionSource runEnded=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan limit;
    private EventHandler? hook;

    internal ProcessExitWait(TimeSpan? limit=null)
    {
        this.limit=limit??Limit;
    }

    /// <summary>Installs the process-exit hook; <paramref name="requestStop"/> is what asks the run to stop.</summary>
    internal void Install(Action requestStop)
    {
        if(hook is not null)throw new InvalidOperationException("The process-exit hook is already installed.");
        hook=(_,_)=>OnProcessExit(requestStop);
        AppDomain.CurrentDomain.ProcessExit+=hook;
    }

    /// <summary>What the hook does: asks for the stop, then waits for <see cref="RunEnded"/>. False when the limit passed first.</summary>
    internal bool OnProcessExit(Action requestStop)
    {
        try{requestStop();}
        catch(ObjectDisposedException){}   // the run is already past its stop source: only the wait is left
        return runEnded.Task.Wait(limit);
    }

    /// <summary>Called by the main flow after its disposals: removes the hook (a normal return must not wait) and releases a waiting exit.</summary>
    internal void RunEnded()
    {
        if(hook is {} installed)
        {
            AppDomain.CurrentDomain.ProcessExit-=installed;
            hook=null;
        }
        runEnded.TrySetResult();
    }
}
