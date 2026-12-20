using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

internal sealed partial class LocalScenarioAuthority
{
    // Team spawners on 337337 use request A as their owner. Do not affect other sites or generic traffic.
    internal bool SpaceReplenishmentClosed(ulong owner,string family)
    {
        if(!ZoneFlow45||owner==0||family is not ("TeamA" or "TeamB"))return false;
        foreach(var zone in scenarios.Values)
            if(zone.Subscribed&&zone.Values.A==owner&&zone.Space is {Winner:{} winner,EndAt:{} at})
                return family!=winner||clock()-at>=SpaceZoneFlow.PatrolMilliseconds;
        return false;
    }

    private void SpaceZoneSteps(ulong controller,List<EdServerCallEnvelope> replies,long now)
    {
        foreach(var scenario in scenarios.Values.Where(s=>s.Subscribed&&s.Space is {Ended:false,ObjectiveBase:not null}).OrderBy(s=>s.Id).ToArray())
        {
            var view=scenario.Space!;
            ScenarioEvent Create(ScenarioEventTemplate template,ulong objective)
            {
                var counter=nextMessage;
                nextMessage=checked(counter+template.Span(TokenName.Counter));
                return template.Instantiate(Context(scenario,counter,objective));
            }
            // Only the commander's first unambiguous choice closes this zone's k40 offer. The official
            // reply is k43 (reference to that message), k11 (team), k25 (acceptance radio).
            void Emit(byte kind,ScenarioPropertyBag bag)
            {
                var id=nextMessage;
                nextMessage=checked(nextMessage+1);
                replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,
                    new ScenarioEvent(bag,kind,id,scenario.Id,ScenarioEventPayload.None,[],[])));
            }
            void Radio(string line,string voice,bool pilot=false,byte kind=25)
            {
                var speaker=pilot?"$ShipName_Military_Independent;":"$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Sender;";
                Emit(kind,ScenarioPropertyBag.Empty with{Ids=[new(5,scenario.Requester)],
                    Strings=[new(5,line),new(6,speaker),new(15,"VoxLua_ScOb_"+voice+"_"+line)]});
            }
            var before=view;
            if(view.EndAt is {} wonAt)
            {
                // Three completed Low captures show five one-second rounds, beginning at +7 s.
                // Never replay a backlog of orders after a delayed tick.
                if(now<view.NextRetreat)continue;
                var standDown=now-wonAt>=SpaceZoneFlow.PatrolMilliseconds;
                var leaving=view.Ships.Where(p=>(standDown||p.Value.Team!=view.Winner)
                    &&now-p.Value.Seen<=SpaceZoneFlow.RecentShipMilliseconds).Select(p=>p.Key).Order().ToArray();
                foreach(var ship in leaving)
                {
                    var counter=nextMessage;
                    nextMessage=checked(counter+1);
                    Emit(18,ScenarioPropertyBag.Empty with{Strings=[new(12,"Jump Now")],
                        Ids=[new(5,scenario.Requester),new(8,ship),new(15,counter)]});
                }
                var round=(standDown?view.StandDownRounds:view.RetreatRounds)+1;
                var done=round>=5||leaving.Length==0;
                var updated=standDown?view with{StandDownRounds=round,Ended=done,NextRetreat=now+1000}
                    :view with{RetreatRounds=round,NextRetreat=done?wonAt+SpaceZoneFlow.PatrolMilliseconds:now+1000};
                scenarios[scenario.Handle]=scenario with{Space=updated};
                if(round==1||done)Log(standDown?"space-zone.stand-down":"space-zone.retreat","Space conflict departure round.",
                    ("winner",view.Winner),("scenario",scenario.Name),("round",round.ToString()),("ships",leaving.Length.ToString()),("done",done.ToString()));
                continue;
            }
            if(view.Joined is {} side&&!view.Welcomed)
            {
                if(view.ChoiceMessage is {} choice)Emit(43,ScenarioPropertyBag.WithIds(new(5,scenario.Requester),new(14,choice)));
                Emit(11,ScenarioPropertyBag.Empty with{Ids=[new(5,scenario.Requester)],Strings=[new(8,side)]});
                view=view with{Welcomed=true,WelcomeMessage=nextMessage};
                Radio("CZ_Human_Accept_002","008");
                Log("space-zone.join","Commander joined a space conflict.",("team",side),("scenario",scenario.Name),
                    ("source",view.JoinReason),("greeting","CZ_Human_Accept_002"),("observedLosses",view.Counted.Count.ToString()));
            }
            if(view.PersonalKills>view.AnnouncedKills)
            {
                var (line,voice)=(view.PersonalKills%3) switch{1=>("003","006"),2=>("005","006"),_=>("004","004")};
                Radio("DirectShared_ConfirmedKill_"+line,voice,true);
                view=view with{AnnouncedKills=view.PersonalKills};
            }
            if(view.FriendlyLosses>view.AnnouncedFriendly)
            {
                Radio("Indirect_FriendlyDestroyed_003","007",true,26);
                view=view with{AnnouncedFriendly=view.FriendlyLosses};
            }
            if(view.EnemyLosses>view.AnnouncedEnemy)
            {
                Radio("Indirect_EnemyDestroyed_004","006",true,26);
                view=view with{AnnouncedEnemy=view.EnemyLosses};
            }
            // Recorded A and B calls occur near one third and two thirds. Exact thresholds are policy.
            if(view.Joined!=null&&view.Winner==null&&view.A!=view.B)
            {
                int milestone=Math.Max(view.A,view.B)*3/view.Goal;
                if(milestone>view.RadioMilestone)
                {
                    var ahead=(view.Joined=="TeamA")== (view.A>view.B);
                    if(milestone==1)Radio(ahead?"CZ_Human_Progress_WinningA_001":"CZ_Human_Progress_LosingA_002",ahead?"001":"008");
                    else if(ahead)Radio("CZ_Human_Progress_WinningB_001","008");
                    view=view with{RadioMilestone=milestone};
                }
            }
            ScenarioEvent Group(string name,string team)
            {
                var template=ThargoidEncounterTest.GroupTemplate(scenario.Name,scenario.Pose,name).Batches[0].Events[0];
                var arrival=Create(template,0);
                var faction=team=="TeamA"?scenario.Values.C:scenario.Values.D;
                return faction is not (0 or ulong.MaxValue)&&scenario.Values.C!=scenario.Values.D
                    ?CarrierCombatCover.Assign(arrival,team,faction)
                    :arrival with{Bag=arrival.Bag with{Strings=[..arrival.Bag.Strings,new(8,team)]}};
            }
            // A support jump can finish after the pilot enlists. Recheck presence until the first dispatch.
            if(view.Joined is {} ally&&view.CoverMessage==null&&view.Winner==null&&scenario.Values.C!=scenario.Values.D
                &&scenario.Values.C is not (0 or ulong.MaxValue)&&scenario.Values.D is not (0 or ulong.MaxValue)
                &&view.Ships.Values.Any(ship=>ship.Team!=ally)&&feeds?.HasCover(user,scenario.Pose,UnixClock())==true)
            {
                var wing=Group("WarzoneSpecOpsWing",ally);
                replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,wing));
                view=view with{CoverMessage=wing.Message};
                Log("space-zone.carrier-cover","Requested one allied carrier support wing.",("team",ally),("scenario",scenario.Name));
            }
            // TEST policy: one matched reinforcement pair in High. No timed loop, no changes to AX or ground.
            if(scenario.Name==SpaceZoneFlow.High&&view.Welcomed&&!view.Reinforced&&view.Winner==null
                &&Math.Max(view.A,view.B)>=SpaceZoneFlow.HighGoal/4)
            {
                foreach(var team in new[]{"TeamA","TeamB"})
                    replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,Group("MilitaryHard",team)));
                view=view with{Reinforced=true};
                Log("space-zone.reinforcements","Requested one High reinforcement group per side.",("group","MilitaryHard"));
            }
            ScenarioEvent? Capital()
            {
                if(scenario.Name!=SpaceZoneFlow.High||feeds is null)return null;
                var system=scenario.Pose.Anchor&Economy.FactionIdentity.SystemMask;
                if(!SpaceZoneFlow.CapitalRoll(system,scenario.Values.B,UnixClock()/86400))return null;
                var setup=view.Teams.Instantiate(Context(scenario,0,0)).Bag;
                var teams=setup.StringLists.FirstOrDefault(x=>x.Key==19).Value;
                var ids=setup.IdLists.FirstOrDefault(x=>x.Key==8).Value;
                if(teams?.Count!=2||ids?.Count!=2)return null;
                // Prefer the trailing team. Never assign an independent conflict an unrelated superpower.
                foreach(var i in Enumerable.Range(0,2).OrderBy(i=>teams[i]=="TeamA"?view.A:view.B))
                {
                    if(teams[i] is not ("TeamA" or "TeamB")||feeds.CapitalGroup(user,system,ids[i]) is not {} group)continue;
                    Log("space-zone.capital","High intensity capital arrival requested.",("team",teams[i]),("group",group));
                    return Group(group,teams[i]);
                }
                return null;
            }
            if(view.Winner is {} winner&&view.Joined!=null)
            {
                var won=winner==view.Joined;
                if(won)Radio("CZ_Human_Success_002","008");
                Emit(6,ScenarioPropertyBag.Empty with{Ids=[new(5,scenario.Requester)],
                    Strings=[new(5,won?"$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Success;":"$LUASC_Scenario_Warzone_PointRace_PrimaryObjective_Failure;")],
                    Bytes=[new(5,won?(byte)5:(byte)3)]});
            }
            var (next,events)=SpaceZoneFlow.Step(view,now,Create,Capital);
            foreach(var e in events)replies.Add(EdServerScenarioChannelCodec.CreateEvent(controller,e));
            if(events.Length==0&&ReferenceEquals(before,next))continue;
            scenarios[scenario.Handle]=scenario with{Space=next};
            Log("space-zone.progress","Space conflict objectives updated.",("scenario",scenario.Name),
                ("a",next.A.ToString()),("b",next.B.ToString()),("goal",next.Goal.ToString()),
                ("winner",next.Winner),("ended",next.Ended.ToString()));
        }
    }
}
