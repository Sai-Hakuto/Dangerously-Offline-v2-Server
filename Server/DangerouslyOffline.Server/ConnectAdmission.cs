using System.Net;

namespace DangerouslyOffline.Server;

public sealed class ConnectThrottledException(int retryAfterSeconds) : Exception("Connection attempts are temporarily limited.")
{
    public int RetryAfterSeconds { get; }=retryAfterSeconds;
}

/// <summary>Bounded actual-peer admission, before JSON parsing or password hashing.</summary>
public sealed class ConnectAdmission(Func<long>? milliseconds=null)
{
    private readonly Func<long> clock=milliseconds??(()=>Environment.TickCount64);
    private readonly object gate=new();
    private readonly Dictionary<IPAddress,Entry> peers=[];
    private sealed class Entry(long now)
    {
        internal long Window=now,LastSeen=now,BlockedUntil;
        internal int Attempts,Failures;
        internal bool InFlight;
    }
    public const int MaximumPeers=1024,AttemptsPerMinute=20;
    internal int AttemptLimit { get; init; } = AttemptsPerMinute;
    private const long WindowMilliseconds=60_000,IdleMilliseconds=600_000;

    public Attempt Begin(string actualPeer)
    {
        if(!IPAddress.TryParse(actualPeer,out var ip))throw new UnauthorizedAccessException("Peer address is unavailable.");
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        lock(gate)
        {
            var now=clock();
            if(!peers.TryGetValue(ip,out var entry))
            {
                foreach(var old in peers.Where(p=>!p.Value.InFlight && now-p.Value.LastSeen>=IdleMilliseconds && now>=p.Value.BlockedUntil).Select(p=>p.Key).ToArray())
                    peers.Remove(old);
                if(peers.Count>=MaximumPeers)throw new ConnectThrottledException(60);
                entry=new(now);peers.Add(ip,entry);
            }
            entry.LastSeen=now;
            if(now-entry.Window>=WindowMilliseconds){entry.Window=now;entry.Attempts=0;}
            if(entry.InFlight)throw new ConnectThrottledException(1);
            if(now<entry.BlockedUntil)throw new ConnectThrottledException(Seconds(entry.BlockedUntil-now));
            if(entry.Attempts>=AttemptLimit)throw new ConnectThrottledException(Seconds(entry.Window+WindowMilliseconds-now));
            entry.Attempts++;entry.InFlight=true;
            return new Attempt(this,ip);
        }
    }

    private static int Seconds(long duration)=>(int)Math.Clamp((duration+999)/1000,1,600);
    private void Complete(IPAddress ip,bool success,bool authenticationFailed)
    {
        lock(gate)
        {
            var entry=peers[ip];
            entry.InFlight=false;entry.LastSeen=clock();
            if(success){entry.Failures=0;entry.BlockedUntil=0;}
            else if(authenticationFailed)
            {
                entry.Failures=Math.Min(entry.Failures+1,8);
                if(entry.Failures>=3)
                    entry.BlockedUntil=entry.LastSeen+Math.Min(30_000,1000L<<(entry.Failures-3));
            }
        }
    }

    public sealed class Attempt : IDisposable
    {
        private ConnectAdmission? owner;
        private readonly IPAddress ip;
        private bool success,failed;
        internal Attempt(ConnectAdmission owner,IPAddress ip){this.owner=owner;this.ip=ip;}
        public void Succeeded()=>success=true;
        public void AuthenticationFailed()=>failed=true;
        public void Dispose()=>Interlocked.Exchange(ref owner,null)?.Complete(ip,success,failed);
    }
}
