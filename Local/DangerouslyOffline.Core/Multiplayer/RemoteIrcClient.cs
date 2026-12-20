using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>Bounded raw IRC relay. Only the launcher makes network requests.</summary>
public sealed class RemoteIrcClient : IDisposable
{
    private readonly NativeGameBridge bridge;
    private readonly object gate=new(),transportGate=new();
    private readonly Queue<byte> outgoing=new(),incoming=new();
    private readonly CancellationTokenSource quit=new CancellationTokenSource();
    private Task worker=Task.CompletedTask;
    private long sequence,generation,wireGeneration;
    private nint socket;
    private bool ready,closed=true,disposed,failed;
    private const int QueueLimit=OfflineIrcPeer.MaximumOutboundBytes;
    /// <summary>How long one call waits for the launcher's reply before the relay is declared failed.</summary>
    internal static readonly TimeSpan DefaultCallTimeout=TimeSpan.FromSeconds(10);
    private readonly TimeSpan callTimeout;
    public bool Ready { get { lock(gate)return ready && !disposed; } }

    public RemoteIrcClient(string directory):this(directory,DefaultCallTimeout){}

    /// <param name="callTimeout">TEST SEAM: the per-call reply wait (production: <see cref="DefaultCallTimeout"/>). A test peer that holds a reply
    /// until the test releases it must not race a wall-clock bound meant for a dead launcher.</param>
    internal RemoteIrcClient(string directory,TimeSpan callTimeout)
    {
        this.callTimeout=callTimeout;
        bridge=NativeGameBridge.Open(Path.Combine(directory,"irc.bridge"),world:true);
        if(!bridge.RemoteSolo){bridge.Dispose();throw new InvalidDataException("IRC bridge requires a remote solo lease.");}
    }

    // Only transportGate owns sequence, wireGeneration and calls into the bridge.
    // When both locks are needed the order is transportGate -> gate. No caller waits
    // for transportGate or an IPC reply while holding the queue/state gate.
    private GameLinkReply Call(string action,long version,byte[] body,string? path=null)
    {
        try
        {
            var reply=bridge.Call(new("irc",action,path,new() {
                ["sequence"]=(++sequence).ToString(CultureInfo.InvariantCulture),
                ["socket"]=version.ToString(CultureInfo.InvariantCulture)},body),callTimeout);
            if(reply.Status!=200)throw new IOException("Remote IRC channel refused the operation.");
            return reply;
        }
        catch
        {
            lock(gate){closed=true;failed=true;}
            throw;
        }
    }

    public void MarkReady()
    {
        lock(transportGate)
        {
            lock(gate)
            {
                if(disposed)throw new ObjectDisposedException(GetType().FullName);
                if(ready)throw new InvalidOperationException("IRC relay already initialized.");
            }
            Call("ready",0,[]);
            lock(gate)
            {
                if(disposed)return;
                ready=true;
                worker=Task.Run(RelayUntilQuitAsync);
            }
        }
    }

    public bool Open(nint key,string host,ushort port)
    {
        long version;
        lock(gate)
        {
            if(!ready || disposed || failed || key==0 || !OfflinePushHub.AcceptsEndpoint(host,port))return false;
            version=++generation;
            socket=key;closed=true;outgoing.Clear();incoming.Clear();
        }
        lock(transportGate)
        {
            lock(gate)
                if(disposed || failed || generation!=version || socket!=key)return false;
            if(wireGeneration!=0)
            {
                Call("close",wireGeneration,[]);
                wireGeneration=0;
            }
            Call("open",version,[],OfflinePushHub.Host+":"+port);
            wireGeneration=version;
            lock(gate)
            {
                if(disposed || generation!=version || socket!=key)return false;
                closed=false;
                return true;
            }
        }
    }

    public void Close(nint key)
    {
        long version;
        lock(gate)
        {
            if(socket!=key || disposed)return;
            version=generation;
            socket=0;closed=true;outgoing.Clear();incoming.Clear();
        }
        lock(transportGate)
        {
            lock(gate)if(disposed || failed)return;
            // A newer Open may have closed this generation before we acquired transport.
            if(wireGeneration!=version)return;
            Call("close",version,[]);
            wireGeneration=0;
        }
    }

    public bool Poll(nint key)
    {
        lock(gate)return key==socket && (closed || incoming.Count>0);
    }

    public bool Send(nint key,ReadOnlySpan<byte> bytes)
    {
        lock(gate)
        {
            if(key!=socket || closed || bytes.Length>RemoteIrcSession.MaximumSend || outgoing.Count+bytes.Length>QueueLimit)return false;
            foreach(var value in bytes)outgoing.Enqueue(value);
            return true;
        }
    }

    public int Read(nint key,Span<byte> destination,out int count)
    {
        lock(gate)
        {
            count=0;
            if(key!=socket)return 2;
            while(count<destination.Length && incoming.TryDequeue(out var value))destination[count++]=value;
            return count>0 ? 0 : closed ? 2 : 1;
        }
    }

    private void Exchange()
    {
        lock(transportGate)
        {
            byte[] bytes;
            long version;
            nint key;
            lock(gate)
            {
                if(disposed || socket==0 || closed)return;
                version=generation;key=socket;
                bytes=new byte[Math.Min(outgoing.Count,RemoteIrcSession.MaximumSend)];
                for(var i=0;i<bytes.Length;i++)bytes[i]=outgoing.Dequeue();
            }
            var reply=Call("exchange",version,bytes);
            var payload=reply.Binary ?? throw new InvalidDataException("IRC reply lacks bytes.");
            if(payload.Length>RemoteIrcSession.MaximumRead)throw new InvalidDataException("IRC reply exceeds its bound.");
            lock(gate)
            {
                // Close/reopen invalidates queued bytes immediately, even while this reply waits.
                if(disposed || closed || generation!=version || socket!=key)return;
                if(incoming.Count+payload.Length>QueueLimit)throw new InvalidDataException("IRC inbound queue limit reached.");
                foreach(var value in payload)incoming.Enqueue(value);
                if(reply.Payload=="closed")closed=true;
            }
        }
    }

    private async Task RelayUntilQuitAsync()
    {
        try
        {
            while(!quit.IsCancellationRequested)
            {
                Exchange();
                await Task.Delay(25,quit.Token).ConfigureAwait(false);
            }
        }
        catch(OperationCanceledException) when(quit.IsCancellationRequested) { }
        catch(Exception error)
        {
            lock(gate){closed=true;failed=true;}
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("error","remote.irc","relay.failed","Remote IRC relay closed.",exception:error);
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;socket=0;closed=true;incoming.Clear();outgoing.Clear();
        }
        quit.Cancel();
        worker.GetAwaiter().GetResult();
        lock(transportGate){bridge.Dispose();quit.Dispose();}
    }
}
