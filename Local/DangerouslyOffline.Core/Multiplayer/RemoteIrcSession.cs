using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>One authenticated solo lease. Calls are serialized by the owning session gate.</summary>
public sealed class RemoteIrcSession : IDisposable
{
    public const int MaximumSend=32*1024,MaximumRead=16*1024;
    private readonly OfflinePushHub hub=new(false,null);
    private OfflineIrcPeer? peer;
    private long sequence,generation;
    private bool ready,disposed;

    public GameLinkReply Execute(GameLinkRequest request)
    {
        if(disposed)throw new ObjectDisposedException(GetType().FullName);
        if(request.Kind!="irc" || request.Datagrams is not null || request.Fields is not {} fields ||
            fields.Count!=2 || !long.TryParse(fields.GetValueOrDefault("sequence"),NumberStyles.None,CultureInfo.InvariantCulture,out var next)
            || next!=sequence+1 || !long.TryParse(fields.GetValueOrDefault("socket"),NumberStyles.None,CultureInfo.InvariantCulture,out var socket)
            || socket<0 || request.Body is not {} body || body.Length>MaximumSend)
            throw new InvalidDataException("Invalid or replayed IRC operation.");
        var operation=request.Method;
        if(operation is not ("ready" or "open" or "exchange" or "close")
            || operation!="open" && request.Path is not null || operation!="exchange" && body.Length!=0)
            throw new InvalidDataException("Invalid IRC operation shape.");
        if(operation=="ready")
        {
            if(ready || socket!=0 || OfflinePushHub.Current is not null)
                throw new InvalidDataException("IRC readiness is already owned.");
            hub.MarkLive();OfflinePushHub.Current=hub;ready=true;sequence=next;
            return new(200);
        }
        if(!ready)throw new InvalidDataException("IRC shims have not reported readiness.");
        if(operation=="open")
        {
            if(peer is not null || socket<=generation || request.Path!=OfflinePushHub.Host+":"+OfflinePushHub.Port)
                throw new InvalidDataException("IRC endpoint or socket generation refused.");
            generation=socket;peer=hub.Open(1,OfflinePushHub.Host,OfflinePushHub.Port);sequence=next;
            return new(200);
        }
        if(peer is null || socket!=generation)throw new InvalidDataException("IRC socket is closed or stale.");
        sequence=next;
        if(operation=="close")
        {
            hub.Close(1,"remote-client-close");peer=null;return new(200);
        }
        peer.Receive(body,Environment.TickCount64);
        var buffer=new byte[MaximumRead];
        var count=peer.Read(buffer,Environment.TickCount64);
        return new(200,peer.Closing && count==0 ? "closed" : "",Binary:buffer[..count]);
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;hub.Dispose();peer=null;
    }
}
