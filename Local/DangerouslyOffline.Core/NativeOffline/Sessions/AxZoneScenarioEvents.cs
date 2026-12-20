using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// RPC150 events of the AX conflict zone's server script (<see cref="NativeAxZone"/>, docs/TW-WAR-BOARDS-SPEC.md section 13). Shapes:
/// <list type="bullet">
/// <item>State (the Lua's <c>Action_SetScenarioCSMTargetState</c>): k24, bag string 21 = the state, Ids {5 requester, 8 request A, 15 counter, 19 request B}
/// (CAPTURE: the human zones' recorded <c>Battle</c> and <c>BattleEnded</c>; CLIENT: <c>Watson_ConflictZone_Prototype.lua</c> sets exactly those two).</item>
/// <item>Progress bar (the Lua's <c>AddObjective{objectiveType='ProgressBar', maxValue=targetScoreB}</c> and its <c>UpdateObjective</c>): k15 with one
/// reference and one object, bytes 4/1/6, number A = the score and C = the maximum as float bits (CAPTURE: the human space zone's
/// <c>PrimaryObjective_Intro</c> progress objective, 0/0/1500f at Low and 0/0/5000f at High). An update re-sends the same objective ids
/// (EVIDENCE: the ground zone's official updates). Label <c>Human</c>, the Lua's objective team (the recorded space-zone objective is labelled with its team),
/// after a k11 that puts the commander in that team (the Lua's <c>Action_SetPlayerTeam</c>; INFERRED that the client then shows it; 2026-11-19..22 the
/// label was "" and no team was sent).</item>
/// <item>Texts (the Lua's <c>Action_SendInfoMessage</c>): k6 {5: text}, byte 5 = 5; bond credits (<c>Action_AwardVoucher</c>): the ground zone's earned-voucher
/// k6. The amounts are paid by the data services (npc/kill); these lines only show them.</item>
/// <item>Boss: one k1 <c>ScenarioObjectGroups</c> group in the megaship shape (<see cref="ThargoidEncounterTest.GroupTemplate"/>), as the Lua's
/// <c>Action_SpawnObjectGroup('ScenarioObjectGroups','Hydra_CZ',{jumpIn=true})</c>, then <c>Stage 3</c>.</item>
/// </list>
/// </summary>
internal static class AxZoneScenarioEvents
{
    private const string Prefix="$LUASC_Scenario_Warzone_TG_";
    internal const string ObjectiveText=Prefix+"PrimaryObjective_Intro;",SuccessText=Prefix+"PrimaryObjective_Success;",RestartText=Prefix+"PrimaryObjective_Restart;",
        BossIntroText=Prefix+"SecondaryObjective_Hydra_Intro;",BossSuccessText=Prefix+"SecondaryObjective_Hydra_Success;";
    private const byte RequesterKey=5,CounterKey=15;
    private const string HydraType="Hydra";

    /// <summary>What the client was last shown: the objective id base, the last progress version and round, score and stage shown, the stage's first sight
    /// (milliseconds, the authority clock) and whether this round's boss group went out.</summary>
    internal sealed record View(ulong Objective,int Version,int Round,int Score,string Stage,string Boss,long SeenAt,bool BossSent)
    {
        /// <summary>The bar value last sent.</summary>
        internal int Bar{get;init;}
        /// <summary>The ally points this channel counted (<see cref="Deaths"/>) and how many of them the last progress said the score holds.</summary>
        internal int Ally{get;init;}
        internal int Applied{get;init;}
        /// <summary>This round's boss end the channel decided: 0 none, <see cref="BossDied"/> (a reported death), <see cref="BossGaveUp"/> (the timeout).</summary>
        internal int Down{get;init;}
        /// <summary>The message id of this round's boss group event (0: not sent) and the object the client reported for it (0: not seen).</summary>
        internal ulong BossMessage{get;init;}
        internal ulong BossObject{get;init;}
        /// <summary>The run's refunded ally points (<see cref="NativeAxZoneRuns.AllyRefunded"/>) as of this step.</summary>
        internal int Refunded{get;init;}
        /// <summary>The last settle request: its key (round and stage level, -1: none) and when (milliseconds).</summary>
        internal long SettleKey{get;init;}=-1;
        internal long SettleAt{get;init;}
    }
    internal const int BossDied=1,BossGaveUp=2;

    /// <summary>One scenario's values: ids, the request's A and B, tier, mode, a message-counter source and the boss group builder.</summary>
    internal sealed record Context(ulong Scenario,ulong Requester,ulong A,ulong B,string Tier,NativeAxZoneMode Mode,Func<ulong,ulong> Counters,
        Func<string,ScenarioEvent> Group,bool MixedWaves=false);

    /// <summary>The start that follows the opener: the first state, the commander in the script's team and the progress bar at 0 (the Lua's start:
    /// <c>Stage 1</c>, <c>AddObjective{team='Human'}</c>; POLICY: the team at once, the Lua sets it when the commander accepts the recruitment offer or
    /// is first attacked by a Thargoid, neither of which this server sees).</summary>
    internal static (IReadOnlyList<ScenarioEvent> Events,View View) Start(Context c,ulong objective,long now)=>
        ([State(c,NativeAxZone.FirstState(c.Mode)),Team(c),Progress(c,objective,0)],new(objective,0,0,0,NativeAxZone.Scouts,"",now,false));

    internal const string KillerCommander="commander",KillerOther="other",KillerNone="none";
    /// <summary>A reported death (object state k0) in an AX zone: the object, its bag type (Strings 1) and tags (StringLists 0), who killed it (state Ids 1
    /// against the zone's requester) and its points in the tier (<see cref="NativeAxZone.TagPoints"/>, 0 unless tagged <c>Thargoid</c>).</summary>
    internal sealed record Death(ulong Object,string Type,IReadOnlyList<string> Tags,string Killer,int Points)
    {
        /// <summary>The object is tagged <c>Thargoid</c>.</summary>
        internal bool Thargoid{get;init;}
        /// <summary>The spawn event the object came from (bag Ids 2; 0: none reported).</summary>
        internal ulong SpawnMessage{get;init;}
    }
    private const int MaximumTags=16,MaximumTagLength=64;
    /// <summary>
    /// The deaths of one client report not seen before. CLIENT: the tier script scores every <c>ObjectDied</c> of an object tagged <c>Thargoid</c> by the
    /// points of its tags (<c>ThargoidDeath</c>, Lua 531-552), whoever killed it. EVIDENCE (other scripts' recorded runs): a death is a report object state
    /// k0 whose bag Ids 1 is the killer, and a reported object's tags are its bag StringLists 0 (the humanoids' <c>potentialencountermissiongiver</c>).
    /// INFERRED: Thargoid ships are reported the same way (no AX zone report object is recorded).
    /// </summary>
    internal static IReadOnlyList<Death> Deaths(ScenarioReport report,ulong requester,string tier,Func<ulong,bool> seen,bool mixedWaves=false)
    {
        var deaths=new List<Death>();
        foreach(var o in report.Objects)
        {
            if(o.States.FirstOrDefault(state=>state.Kind==0) is not {} died||seen(o.Key)||deaths.Any(d=>d.Object==o.Key))continue;
            var tags=(o.Bag.StringLists.FirstOrDefault(e=>e.Key==0).Value??[]).Where(t=>t.Length is >0 and <=MaximumTagLength).Take(MaximumTags).ToArray();
            var type=o.Bag.Strings.FirstOrDefault(e=>e.Key==1).Value is {Length:>0 and <=MaximumTagLength} named?named:"";
            var killer=died.Bag.Ids.FirstOrDefault(e=>e.Key==1).Value;
            var thargoid=tags.Any(t=>t.Equals("Thargoid",StringComparison.OrdinalIgnoreCase));
            // 337574 can repeat the entire tag list. One object contributes its class once.
            var points=thargoid?tags.Max(t=>NativeAxZone.TagPoints(tier,t)):0;
            points=NativeAxZone.BattlePoints(tier,points,mixedWaves);
            deaths.Add(new(o.Key,type,tags,killer==0?KillerNone:killer==requester?KillerCommander:KillerOther,points)
                {Thargoid=thargoid,SpawnMessage=o.Bag.Ids.FirstOrDefault(e=>e.Key==2).Value});
        }
        return deaths;
    }

    private static int Level(string stage)=>stage switch{NativeAxZone.Scouts=>0,NativeAxZone.Interceptors=>1,NativeAxZone.BossStage=>2,_=>3};

    /// <summary>
    /// The events due now: the published progress (scores, stages, bonuses, the end) not yet shown, then the timed steps: the boss group
    /// <see cref="NativeAxZone.BossDelaySeconds"/> after the boss stage was seen, the next round <see cref="NativeAxZone.RestartSeconds"/> after the end.
    /// A progress of an older round (the restart was already shown) only moves the version.
    /// </summary>
    internal static (IReadOnlyList<ScenarioEvent> Events,View View) Step(Context c,View view,NativeAxZoneRuns.Progress? progress,long now,int refunded=0)
    {
        var events=new List<ScenarioEvent>();var v=view with{Refunded=refunded};var data=NativeAxZone.Rules(c.Tier,c.MixedWaves);
        var single=NativeAxZone.SingleBoss(c.Tier,c.MixedWaves);
        if(progress is {} p&&p.Version>v.Version)
        {
            if(p.Round<v.Round)v=v with{Version=p.Version};
            else
            {
                var forceProgress=false;
                if(p.Round>v.Round)
                {
                    // The data side started the next round (a kill after the restart time) before this authority's timer did.
                    events.AddRange(Restart(c));
                    v=v with{Round=p.Round,Stage=NativeAxZone.Scouts,Boss="",BossSent=false,SeenAt=now,Down=0,BossMessage=0,BossObject=0};forceProgress=true;
                }
                // A stage never goes back inside a round (the channel may have ended the boss stage before the data side's next kill).
                if(p.Stage!=v.Stage&&Level(p.Stage)>Level(v.Stage))
                {
                    int from=Level(v.Stage),to=Level(p.Stage);
                    if(from<1&&to>=1){events.Add(Voucher(c,data.Stage1Bonus));if(to==1)events.Add(State(c,NativeAxZone.StageTwo));}
                    if(from<2&&to>=2)
                    {
                        if(data.Stage2Bonus>0)events.Add(Voucher(c,data.Stage2Bonus));
                        events.Add(State(c,NativeAxZone.WinPause));
                    }
                    if(to==3&&from<3)
                    {
                        if(p.BossKilled)
                        {
                            // The client's boss texts name the Hydra ("Destroy the Hydra", "Hydra destroyed"): only for a Hydra boss.
                            if(p.Boss==HydraType)events.Add(Info(c,BossSuccessText));
                            // One line for what the boss kill added: the stage 3 bonus and the boss's extra bond (NativeAxZone.Kill pays both).
                            events.Add(Voucher(c,data.Stage3Bonus+BossExtra(p.Boss)));
                        }
                        if(!single||p.BossKilled)events.Add(Info(c,SuccessText));
                        if(from==2)events.Add(State(c,NativeAxZone.WinPause));
                    }
                    v=v with{Stage=p.Stage,Boss=p.Boss,SeenAt=now,BossSent=from==2&&to==2&&v.BossSent};
                }
                v=v with{Version=p.Version,Score=p.Score,Applied=p.AllyApplied};
                if(forceProgress)v=v with{Bar=-1};
            }
        }
        if(v.Stage==NativeAxZone.BossStage&&!v.BossSent&&now-v.SeenAt>=NativeAxZone.BossDelaySeconds*1000L)
        {
            var boss=NativeAxZone.Leader(c.Tier,c.MixedWaves);
            var group=c.Group(boss.Group);
            events.Add(group);events.Add(State(c,NativeAxZone.StageThree));
            if(boss.Type==HydraType)events.Add(Info(c,BossIntroText));
            v=v with{BossSent=true,BossMessage=group.Message,BossObject=0};
        }
        // The boss died in a report (any killer) or never came (the timeout): the round ends here; the data side pays the stage 3 bonus with the next kill.
        if(v.Stage==NativeAxZone.BossStage&&v.BossSent&&(v.Down==BossDied
            ||now-v.SeenAt>=(NativeAxZone.BossDelaySeconds+NativeAxZone.BossTimeoutSeconds)*1000L))
        {
            var died=v.Down==BossDied;
            if(died)
            {
                if(single)v=v with{Score=data.ScoreB};
                if(v.Boss==HydraType)events.Add(Info(c,BossSuccessText));
                events.Add(Voucher(c,data.Stage3Bonus));events.Add(Info(c,SuccessText));
            }
            events.Add(State(c,NativeAxZone.WinPause));
            v=v with{Stage=NativeAxZone.Complete,SeenAt=now,Down=died?BossDied:BossGaveUp};
        }
        if(v.Stage==NativeAxZone.Complete&&now-v.SeenAt>=NativeAxZone.RestartSeconds(c.Tier)*1000L)
        {
            events.AddRange(Restart(c));events.Add(Progress(c,v.Objective,0));
            v=v with{Round=v.Round+1,Score=0,Stage=NativeAxZone.Scouts,Boss="",BossSent=false,SeenAt=now,Bar=0,Applied=v.Ally-v.Refunded,Down=0,BossMessage=0,BossObject=0};
        }
        // The bar: the score capped at targetScoreB (kills past it, the boss stage, resend nothing), in stages 1 and 2 with the ally points the data side
        // has not added yet (they join the score with the commander's next kill).
        var bar=Math.Min(data.ScoreB,v.Score+(v.Stage is NativeAxZone.Scouts or NativeAxZone.Interceptors?Math.Max(0,v.Ally-v.Refunded-v.Applied):0));
        if(single&&v.Stage!=NativeAxZone.Complete)bar=Math.Min(data.ScoreA,bar);
        if(bar!=v.Bar){events.Add(Progress(c,v.Objective,bar));v=v with{Bar=bar};}
        return (events,v);
    }

    /// <summary>The extra bond the boss kill paid on top of its own (<see cref="NativeAxZone.BossBondFactor"/>); 0 for an unknown type.</summary>
    private static long BossExtra(string boss)=>NativeAxBonds.Values.TryGetValue(boss,out var value)?value*(NativeAxZone.BossBondFactor-1):0;

    /// <summary>A new round (the Lua's restart): "Thargoids Incoming" and the first state again.</summary>
    private static ScenarioEvent[] Restart(Context c)=>[Info(c,RestartText),State(c,NativeAxZone.FirstState(c.Mode))];

    /// <summary>k24: the target state of the zone's state machine.</summary>
    internal static ScenarioEvent State(Context c,string state)
    {
        var counter=c.Counters(2);
        var bag=ScenarioPropertyBag.Empty with{Strings=[new(21,state)],
            Ids=[new(RequesterKey,c.Requester),new(8,c.A),new(CounterKey,counter),new(19,c.B)]};
        return new(bag,24,counter+1,c.Scenario,ScenarioEventPayload.None,[],[]);
    }
    /// <summary>k11: the commander joins the script's team (the Lua's <c>Action_SetPlayerTeam{team='Human'}</c>) in the recorded shape of ME_Defence_Cargo's
    /// SetPlayerTeam: {Strings 8 = the team, Ids 5 = the requester}, uncounted (<see cref="DefenceEncounterScript"/>).</summary>
    /// <param name="team">The team; "" leaves it (the recorded ME_Defence_Cargo end sends k11 with an empty team).</param>
    internal static ScenarioEvent Team(Context c,string team=NativeAxZone.HumanTeam)=>
        new(ScenarioPropertyBag.Empty with{Strings=[new(8,team)],Ids=[new(RequesterKey,c.Requester)]},11,c.Counters(1),c.Scenario,ScenarioEventPayload.None,[],[]);
    /// <summary>k15: the progress bar (score of the maximum <c>targetScoreB</c>) on the objective ids from <paramref name="objective"/>.</summary>
    internal static ScenarioEvent Progress(Context c,ulong objective,int score)
    {
        var max=NativeAxZone.Rules(c.Tier,c.MixedWaves).ScoreB;
        var counter=c.Counters(2);
        var reference=new ScenarioEventReference(objective,c.Scenario,"","",0);
        // The label is the objective's team (the recorded space-zone objective carries TeamA/TeamB; the Lua's AddObjective names team 'Human').
        var item=new ScenarioEventObject(objective+1,0,objective,c.Scenario,4,1,6,ObjectiveText,F(score),0,F(max),null,[],"",0,false,[],NativeAxZone.HumanTeam,15,0);
        var bag=ScenarioPropertyBag.Empty with{Ids=[new(RequesterKey,c.Requester),new(CounterKey,counter)]};
        return new(bag,15,counter+1,c.Scenario,ScenarioEventPayload.None,[reference],[item]);
    }
    /// <summary>k6: an information text.</summary>
    internal static ScenarioEvent Info(Context c,string text)=>
        new(ScenarioPropertyBag.Empty with{Strings=[new(5,text)],Bytes=[new(5,5)],Ids=[new(RequesterKey,c.Requester)]},6,c.Counters(1),c.Scenario,ScenarioEventPayload.None,[],[]);
    /// <summary>k6: the earned-voucher line of a bond credit.</summary>
    internal static ScenarioEvent Voucher(Context c,long amount)=>
        new(ScenarioPropertyBag.Empty with{Strings=[new(5,"$INFO_earned_voucher_generic:#amount="+amount.ToString(System.Globalization.CultureInfo.InvariantCulture)+";"),new(7,"voucher")],
            Bytes=[new(5,4),new(57,1)],Ids=[new(RequesterKey,c.Requester)]},6,c.Counters(1),c.Scenario,ScenarioEventPayload.None,[],[]);
    private static uint F(int value)=>BitConverter.SingleToUInt32Bits(value);
}
