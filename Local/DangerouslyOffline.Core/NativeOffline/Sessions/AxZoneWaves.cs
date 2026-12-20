using System.Collections.Immutable;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Supplement the native 337337 level only on the test server. Never catch up missed waves in one tick.</summary>
internal static class AxZoneWaves
{
    private sealed record Plan(int Limit,int Seconds,string? Opening,int Escorts=0);
    private static readonly Dictionary<string,Plan> Plans=new(StringComparer.Ordinal)
    {
        ["Low"]=new(12,32,null),
        ["Med"]=new(14,27,null),
        ["High"]=new(16,18,"interceptor_cyclops",2),
        ["VeryHigh"]=new(18,15,"interceptor_basilisk",1)
    };

    // Advance by score, never by time spent idling. These limits include the level's
    // own interceptors. The optional boss still comes from the separate boss stage.
    private static (string Group,int Limit) Reinforcement(string tier,int score)=>tier switch
    {
        "VeryHigh" when score<240=>("interceptor_basilisk",2),
        "VeryHigh"=>("interceptor_medusa",score<450?3:4),
        _=>throw new ArgumentOutOfRangeException(nameof(tier))
    };

    internal sealed record View(int Round,string Stage,long Due,int Sent=0,int Alive=0,int Heavy=0,
        int Estimated=0,int EstimatedHeavy=0,int LastScore=0)
    {
        internal ImmutableDictionary<ulong,bool> Live{get;init;}=ImmutableDictionary<ulong,bool>.Empty;
        internal int Samples{get;init;}
        internal int PreviousAlive{get;init;}
        internal int PeakAlive{get;init;}
        public static View Begin(int round,string stage,long now)=>new(round,stage,now+5_000);
        public View Observe(ScenarioReport report)
        {
            if(report.Objects.Count==0)return this;
            // Reports can list a known object without repeating its tags. A report about other objects
            // alone is not evidence that a requested group has arrived or that every enemy has gone.
            var live=ImmutableDictionary.CreateBuilder<ulong,bool>();
            bool relevant=false;
            foreach(var o in report.Objects)
            {
                if(o.Key==0)continue;
                var tags=o.Bag.StringLists.FirstOrDefault(x=>x.Key==0).Value;
                if(!Live.TryGetValue(o.Key,out var heavy)&&tags?.Contains("Thargoid",StringComparer.OrdinalIgnoreCase)!=true)continue;
                relevant=true;
                if(o.States.Any(x=>x.Kind==0)||live.Count>=128)continue;
                live[o.Key]=heavy||tags?.Any(t=>t.ToLowerInvariant() is "interceptor" or "cyclops" or "basilisk" or "medusa" or "hydra" or "orthrus")==true;
            }
            return relevant?this with{Live=live.ToImmutable(),Alive=live.Count,Heavy=live.Values.Count(x=>x),
                Estimated=0,EstimatedHeavy=0,Samples=Math.Min(2,Samples+1),PreviousAlive=Alive,
                PeakAlive=Math.Max(PeakAlive,live.Count)}:this;
        }
    }

    // A bounded reserve even on a client which never reports its locally spawned ships.
    // High tiers supplement the opening with interceptors. The boss remains a separate stage.
    internal static (View Next,string[] Groups) Step(View view,string tier,int round,string stage,long now,int score=0)
    {
        if(view.Round!=round||view.Stage!=stage)
        {
            var next=View.Begin(round,stage,now) with{LastScore=score};
            if(view.Round==round)
                next=next with{Alive=view.Alive,Heavy=view.Heavy,Live=view.Live,Due=Math.Max(next.Due,view.Due)};
            return (next,[]);
        }
        if(stage is not (NativeAxZone.Scouts or NativeAxZone.Interceptors)||now<view.Due)return (view,[]);
        var plan=Plans[tier];
        bool second=stage==NativeAxZone.Interceptors;
        if(!second)
        {
            if(score>=NativeAxZone.Rules(tier,true).ScoreA)return (view,[]);
            // 337574 reported four native scouts, eight after the first reserve,
            // then as few as three. Refill a real gap in one tick. Never infer
            // losses from silence, one partial report, or repeated stale counts.
            var opening=view.Sent==0;
            var seen=opening?view.Alive:Math.Max(view.Alive,view.PreviousAlive);
            var room=Math.Max(0,plan.Limit-seen);
            if(!opening)
            {
                var scoutPoints=NativeAxZone.BattlePoints(tier,5,true);
                if(view.Samples<2||room<4||view.Sent>=2+score/scoutPoints)return (view,[]);
                if(seen>=view.PeakAlive&&score<=view.LastScore)return (view,[]);
            }
            var groups=new List<string>();
            if(opening&&room>0&&plan.Opening is not null)
            {
                var count=Math.Min(room,Math.Max(0,plan.Escorts-view.Heavy));
                for(int i=0;i<count;i++)groups.Add(plan.Opening);
                room-=count;
            }
            // The verified client groups have two, three or four scouts.
            // Five is split into 3+2 so we never ask for a nonexistent x1.
            while(room>=2)
            {
                var size=room==5?3:Math.Min(room,4);
                groups.Add("scouts_x"+size);
                room-=size;
            }
            var delay=opening?Math.Min(18,plan.Seconds):15;
            return (view with{Sent=view.Sent+1,Due=now+delay*1000L,LastScore=score,
                Samples=0,PreviousAlive=0,PeakAlive=view.Alive},[..groups]);
        }
        // A stale stage report cannot request an extra interceptor before the finale.
        if(NativeAxZone.SingleBoss(tier,true))return (view,[]);
        var earned=Math.Max(0,score-NativeAxZone.Tiers[tier].ScoreA);
        if(view.Sent>=2+earned/NativeAxZone.BattlePoints(tier,20,true))return (view,[]);
        var estimated=score>view.LastScore?0:view.EstimatedHeavy;
        var (escort,limit)=Reinforcement(tier,score);
        if(view.Alive+estimated>=plan.Limit||view.Heavy+estimated>=limit)return (view,[]);
        const int interval=21;
        return (view with{Sent=view.Sent+1,Due=now+interval*1000L,
            Estimated=estimated+1,EstimatedHeavy=estimated+1,LastScore=score},[escort]);
    }
}
