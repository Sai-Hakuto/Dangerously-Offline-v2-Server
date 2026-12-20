using System.Collections.Immutable;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>4.5 policy for the two-sided space conflict. No independent reward or BGS write here.</summary>
internal static class SpaceZoneFlow
{
    internal const string Low="Warzone_PointRace_Low_01",Medium="Warzone_PointRace_Med_01",High="Warzone_PointRace_High_01";
    private const string Objective="$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Intro;";
    internal const int LowGoal=1000,MediumGoal=1500,HighGoal=2000;
    internal const string Variable="EDO_ZONE_FLOW_45";
    internal static bool EnabledFromValue(string? value)=>value=="1";
    internal static readonly bool Enabled=EnabledFromValue(Environment.GetEnvironmentVariable(Variable));

    private static bool Primary(ScenarioEventTemplate e)=>e.Kind==15&&e.Objects.Count==2
        &&e.Objects.All(o=>o.Name==Objective&&o.ByteA==4&&o.ByteB==1&&o.ByteC==6)
        &&e.Objects.Select(o=>o.Label).Order().SequenceEqual(["TeamA","TeamB"]);

    // A missing Medium can use the recorded Low event layout. Apply the pacing policy to all three starts.
    internal static ScenarioReplayTemplate? MediumStart(ScenarioReplayTemplate? low)
    {
        if(low is null||low.Name!=Low||low.Batches.Count!=2||!low.Batches[1].Events.Any(Primary))return null;
        return Paced(low with{Name=Medium});
    }

    internal static ScenarioReplayTemplate? Paced(ScenarioReplayTemplate? template)
    {
        if(template is null||template.Name is not (Low or Medium or High))return template;
        var goal=template.Name==High?HighGoal:template.Name==Medium?MediumGoal:LowGoal;
        return template with{Batches=template.Batches.Select(batch=>batch with{
            Events=batch.Events.Select(e=>!Primary(e)?e:e with
            {Objects=e.Objects.Select(o=>o with{NumberC=BitConverter.SingleToUInt32Bits(goal)}).ToArray()}).ToArray()
        }).ToArray()};
    }

    // All 14 changes in the recorded Low engagement match signed field 1. Omitted rank defaults to 5.
    internal static int Points(long rank)=>rank is >=0 and <=8?160+8*(int)rank:200;
    // The longest captured post-win stay was 111 seconds. Keep the winner's short patrol,
    // then stand down a persistent instance even when the pilot stays docked nearby.
    internal const long PatrolMilliseconds=120_000;
    internal const long RecentShipMilliseconds=30_000;
    internal readonly record struct Ship(string Team,int Score,long Seen);

    internal sealed record View(ScenarioEventTemplate Bar,ScenarioEventTemplate Teams,ScenarioEventTemplate State,ulong? ObjectiveBase,int Goal)
    {
        internal ImmutableDictionary<ulong,Ship> Ships{get;init;}=ImmutableDictionary<ulong,Ship>.Empty;
        internal ulong? ChoiceMessage{get;init;}
        internal string? Joined{get;init;}
        internal string? JoinReason{get;init;}
        internal bool Welcomed{get;init;}
        internal int PersonalKills{get;init;}
        internal int AnnouncedKills{get;init;}
        internal int FriendlyLosses{get;init;}
        internal int EnemyLosses{get;init;}
        internal int AnnouncedFriendly{get;init;}
        internal int AnnouncedEnemy{get;init;}
        internal int DeparturesA{get;init;}
        internal int DeparturesB{get;init;}
        internal int RadioMilestone{get;init;}
        internal int RetreatRounds{get;init;}
        internal int StandDownRounds{get;init;}
        internal long NextRetreat{get;init;}
        internal bool Reinforced{get;init;}
        internal ulong? CoverMessage{get;init;}
        internal ulong? WelcomeMessage{get;init;}
        internal ImmutableHashSet<ulong> Counted{get;init;}=ImmutableHashSet<ulong>.Empty;
        internal int A{get;init;}
        internal int B{get;init;}
        internal int Published{get;init;}
        internal long? EndAt{get;init;}
        internal bool Ended{get;init;}
        internal bool CapitalDecided{get;init;}
        internal bool CapitalSeen{get;init;}
        internal string? Winner=>A>=Goal?"TeamA":B>=Goal?"TeamB":null;

        // Object reports can omit unchanged descriptors. Only a known team ship and an explicit killer count.
        internal View Observe(ScenarioReport report,ulong requester,ulong first,ulong second,long now)
        {
            if(Ended)return this;
            var finished=Winner!=null;
            var ships=Ships;var counted=Counted;int a=A,b=B;bool capital=CapitalSeen;
            var team=Joined;
            var reason=JoinReason;
            var avatar=report.Root.Bag.Ids.FirstOrDefault(i=>i.Key==0).Value;
            var own=requester!=0&&report.Root.Requester==requester;
            if(!finished&&own&&team==null)
            {
                if(report.Root.Name is "TeamA" or "TeamB")team=report.Root.Name;
                else if(first!=second)
                    foreach(var entry in report.Root.Bag.Ids)
                        if(entry.Key is 26 or 27&&entry.Value is not (0 or ulong.MaxValue)&&(entry.Value==first||entry.Value==second))
                        {team=entry.Value==first?"TeamA":"TeamB";break;}
                if(team!=null)reason="choice";
            }
            int personal=PersonalKills,friendly=FriendlyLosses,enemy=EnemyLosses,leftA=DeparturesA,leftB=DeparturesB;
            foreach(var o in report.Objects)
            {
                if(o.Key==0||counted.Contains(o.Key))continue;
                var type=o.Bag.Strings.FirstOrDefault(f=>f.Key==1).Value;
                var tags=o.Bag.StringLists.FirstOrDefault(f=>f.Key==0).Value;
                if(type=="CapitalShip"||tags?.Contains("CapitalShip",StringComparer.OrdinalIgnoreCase)==true)capital=true;
                // In Ogmar ambient police, traders and civilians inherit the side label too.
                // Require the actual Conflict tag on admission. Later deltas may omit all tags.
                if(o.Key==avatar||type is {Length:>0}&&type!="Ship"||
                    tags is {Count:>0}&&!tags.Contains("conflict",StringComparer.OrdinalIgnoreCase))
                {
                    ships=ships.Remove(o.Key);
                    continue;
                }
                var side=o.Bag.Strings.FirstOrDefault(f=>f.Key==8).Value;
                var known=ships.TryGetValue(o.Key,out var ship);
                if((known||type=="Ship"&&tags is {Count:>0})&&side is ("TeamA" or "TeamB")&&(known||ships.Count<512))
                {
                    var rank=o.Bag.Signed.Where(i=>i.Key==1).Select(i=>(long?)i.Value).FirstOrDefault();
                    ship=new(side,rank is {} r?Points(r):known?ship.Score:200,now);
                    known=true;
                }
                if(!known)continue;
                ships=ships.SetItem(o.Key,ship with{Seen=now});
                if(finished)
                {
                    if(o.States.Any(s=>s.Kind is 0 or 1))ships=ships.Remove(o.Key);
                    continue;
                }
                var opposite=ship.Team=="TeamA"?"TeamB":"TeamA";
                // Recorded pre-choice k6 names the commander's avatar at key 3 on the other side's ship.
                if(own&&team==null&&avatar is not (0 or ulong.MaxValue)&&o.States.Any(s=>s.Kind==6&&s.Bag.Ids.Any(f=>f.Key==3&&f.Value==avatar)))
                {team=opposite;reason="attack";}
                var death=o.States.FirstOrDefault(s=>s.Kind==0&&s.Bag.Ids.Any(f=>f.Key is 1 or 9&&f.Value is not (0 or ulong.MaxValue)));
                if(death is null)
                {
                    if(o.States.Any(s=>s.Kind==1))
                    {
                        ships=ships.Remove(o.Key);
                        if(ship.Team=="TeamA")leftA++;else leftB++;
                    }
                    continue;
                }
                var playerKill=own&&death.Bag.Ids.Any(f=>f.Key==1&&f.Value==requester||f.Key==9&&avatar is not (0 or ulong.MaxValue)&&f.Value==avatar);
                if(playerKill)
                {
                    if(team==null){team=opposite;reason="kill";}
                    if(team==opposite)personal++;
                }
                counted=counted.Add(o.Key);ships=ships.Remove(o.Key);
                // Ogmar Low finished entirely between NPCs while the offer was still open. Consume these
                // deaths so a replay cannot score them later. The joining report counts only personal kills,
                // independent of object order. Subsequent reports count both teams normally.
                if(Joined==null&&!playerKill)continue;
                if(ship.Team==team)friendly++;
                else if(!playerKill)enemy++;
                // All three recorded finishes keep the surplus from the last ship.
                if(ship.Team=="TeamA")b+=ship.Score;else a+=ship.Score;
                if(a>=Goal||b>=Goal)break;
            }
            return this with{Ships=ships,Counted=counted,A=a,B=b,CapitalSeen=capital,Joined=team,JoinReason=reason,PersonalKills=personal,
                FriendlyLosses=friendly,EnemyLosses=enemy,DeparturesA=leftA,DeparturesB=leftB};
        }
    }

    internal static View? Begin(ScenarioReplayTemplate template)
    {
        if(template.Name is not (Low or Medium or High))return null;
        var bar=template.Batches.SelectMany(batch=>batch.Events).FirstOrDefault(Primary);
        var teams=template.Batches[0].Events.FirstOrDefault(e=>e.Kind==84);
        var state=template.Batches[0].Events.FirstOrDefault(e=>e.Kind==24&&e.Bag.Strings.Any(s=>s.Key==21&&s.Value=="Battle"));
        if(bar is null||teams is null||state is null)return null;
        float goal=BitConverter.UInt32BitsToSingle(bar.Objects[0].NumberC);
        if(goal is not (LowGoal or MediumGoal or HighGoal)||bar.Objects[0].NumberC!=bar.Objects[1].NumberC)return null;
        return new(bar,teams,state,null,(int)goal);
    }

    internal static bool CapitalRoll(ulong system,ulong site,long day)=>BodySiteFields.Mix(system^BodySiteFields.Mix(site)^(ulong)day)%100<40;

    internal static (View Next,ScenarioEvent[] Events) Step(View v,long now,Func<ScenarioEventTemplate,ulong,ScenarioEvent> create,
        Func<ScenarioEvent?> capital)
    {
        if(v.Ended||v.ObjectiveBase is not {} objective)return (v,[]);
        if(v.EndAt!=null)return (v,[]);
        if(v.Published==v.A+v.B)return (v,[]);
        var events=new List<ScenarioEvent>();
        // Close both existing HUD objectives. BattleEnded alone left the last two bars active on 337337.
        var bar=v.Bar with{Objects=v.Bar.Objects.Select(o=>o with{
            Name=v.Winner is {} win?o.Label==win?"$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Success;":"$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Failure;":o.Name,
            ByteB=v.Winner is {} victor?(byte)(o.Label==victor?2:3):o.ByteB,
            NumberA=BitConverter.SingleToUInt32Bits(o.Label=="TeamA"?v.A:v.B),
            NumberB=BitConverter.SingleToUInt32Bits(o.Label=="TeamA"?v.B:v.A)}).ToArray()};
        if(v.Winner is {} won)
        {
            // Space uses the named winning team. BattleEnded and k84 victor are the ground protocol.
            events.Add(create(v.State with{Bag=v.State.Bag with{Strings=[(21,won+"_Wins")]}},0));
            v=v with{EndAt=now,NextRetreat=now+7000};
        }
        events.Add(create(bar,objective));
        if(v.Winner==null&&v.Goal==HighGoal&&!v.CapitalDecided&&Math.Max(v.A,v.B)>=HighGoal/2)
        {
            if(!v.CapitalSeen&&capital() is {} arrival)events.Add(arrival);
            v=v with{CapitalDecided=true};
        }
        return (v with{Published=v.A+v.B},[..events]);
    }
}
