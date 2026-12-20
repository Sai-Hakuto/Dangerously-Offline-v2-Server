using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The non-human signal source script <c>USS_ThargoidVsAX_Encounter</c> (docs/missions REMAINING-2026-11-21 section 6; audit E-01, E-03, E-05), served from
/// code for every definition of the client's table that names it (<see cref="ScenarioDefinitions"/>: 106 <c>LUA_USS_*</c> names, their parameters).
/// <para>PROVEN (client script, build 334925, 532 listing lines): defaults present 1, AX present 1, ambush 1, ambush delay 60..180 s, chance 90 %, increase
/// 0.9, triggered 0, Glaive 0, Scythe 0, threat 1, SpawnCargo 1, timer 180 s; the start sends <c>SpawnCargo</c> (SpawnCargo &gt; 0) and <c>SpawnCargo2</c>
/// (&gt; 1); "present already" spawns the Thargoids at once; the ambush waits a random delay between the two times, then rolls every 10 s against the
/// chance (1..100 ≤ chance spawns) and multiplies the chance by the increase after each miss; the group by threat: 4 and more one of
/// <c>Interceptors, Interceptors_X2, Interceptors_X3, Scouts_X3, Scouts_X4</c>, 3 one of <c>Interceptors, Scouts_X2..X4</c>, below one of
/// <c>Scouts, Scouts_X2..X4</c>; <c>useGlaive</c> / <c>useScythe</c> force <c>Glaive_01</c> / <c>Scythe_01</c> (1..n of them); with a Scythe an escort
/// group follows (not present: one of <c>Scouts_X2..X4</c>; present: by threat <c>Interceptors, Scouts_X4, Glaive_01</c> / <c>Interceptors, Scouts_X3,
/// Scouts_X4</c> / <c>Scouts_X2..X4</c>); after <c>timer</c> seconds k24 <c>Final</c>.</para>
/// <para>Wire (EVIDENCE): every spawn is k1 in the bag the damaged-megaship test aid sends (<see cref="ThargoidEncounterTest.GroupTemplate"/>, live-proven to
/// spawn kill-counted interceptors); k24 {Strings 21 the state, Ids 5, 8 request A, 15, 19 request B} as the AX zone script; the game events k16
/// {Strings 11, Ids 5, 15}.</para>
/// <para>POLICY / not sent: the script's k11 SetPlayerTeam (team "defender"), the spawn options (tags <c>thargoidShip</c>, team <c>attacker</c>, jump-in,
/// the 3500 m offset; the aid's bag carries none of them, as on the live-proven megaship spawn), the AX wing groups (their friendliness is the open THG-17
/// live test), the AI chatter (k4) and the scoop trigger: the CargoChanged generator payload and report kind 8 are unverified, so a triggered ambush
/// runs on the definition's ambush timer instead. Random draws come from a generator seeded with the scenario id (deterministic per start).</para>
/// <para>POLICY (the hunt, owner design 2026-11-21; audit E-01/E-05): while the commander holds a Thargoid hunt for the current system (TW massacre or an
/// interceptor test preset still needing kills: <see cref="EncounterScenarioScript.Context.Hunt"/>), the hunted interceptor type is placed at the opener
/// whatever the definition says (<see cref="ThargoidEncounterTest.GroupForTarget"/>: the single-interceptor group that appends the mission's tag), the
/// definition's own Thargoid spawn and ambush are skipped (also after the hunt ended in this instance), and after each credited kill of that type (PUT npc/kill, <see cref="NativeScenarioFeeds.AxKills"/>)
/// the next one is placed <see cref="HuntRespawnMilliseconds"/> later while the hunt still needs kills (at most <see cref="MaximumHuntGroups"/> per
/// signal). The k24 <c>Final</c> is held while the hunt is live, at most <see cref="HuntHoldMilliseconds"/> past the timer. Without a hunt the definition's own rule applies (official behaviour).</para>
/// </summary>
internal static class ThargoidSignalScript
{
    internal const string Script="USS_ThargoidVsAX_Encounter";
    internal const long RollMilliseconds=10_000,HuntRespawnMilliseconds=30_000;
    /// <summary>POLICY: how long past the definition's timer a live hunt may hold the k24 Final (10 minutes).</summary>
    internal const long HuntHoldMilliseconds=600_000;
    internal const int MaximumHuntGroups=8,MaximumThargoids=4;
    internal const string Final="Final",SpawnCargo="SpawnCargo",SpawnCargo2="SpawnCargo2";
    private static readonly string[] HighThreat=["Interceptors","Interceptors_X2","Interceptors_X3","Scouts_X3","Scouts_X4"],
        MediumThreat=["Interceptors","Scouts_X2","Scouts_X3","Scouts_X4"],LowThreat=["Scouts","Scouts_X2","Scouts_X3","Scouts_X4"],
        ScytheEscort=["Scouts_X2","Scouts_X3","Scouts_X4"],ScytheHigh=["Interceptors","Scouts_X4","Glaive_01"],ScytheMedium=["Interceptors","Scouts_X3","Scouts_X4"];

    /// <summary>The definition's parameters with the script's defaults (SetDefaultScenarioData).</summary>
    internal sealed record Parameters(bool Present,bool Ambush,bool Triggered,int Min,int Max,double Chance,double Increase,int Threat,int Cargo,int Glaive,int Scythe,int Timer)
    {
        internal static Parameters Of(ScenarioDefinitions.Definition? d)
        {
            int I(string name,int fallback)=>d?.Int(name,fallback)??fallback;
            var min=Math.Clamp(I("thargoidTimeToSpawnMin",60),0,3600);var max=Math.Clamp(I("thargoidTimeToSpawnMax",180),min,3600);
            // Three definitions spell the trigger flag with a capital S; the script reads the lowercase one (their trigger stays at the default 0).
            return new(I("shouldThargoidShipsBePresentAlready",1)>0,I("shouldThargoidsAmbush",1)>0,I("shouldTriggeredThargoidsAmbush",0)>0,min,max,
                Math.Clamp(d?.Number("thargoidAmbushChanceToSpawn",90)??90,0,100),Math.Clamp(d?.Number("thargoidAmbushChanceIncrease",0.9)??0.9,0,10),
                I("USS_ThreatOverride",1),I("SpawnCargo",1),Math.Clamp(I("useGlaive",0),0,MaximumThargoids),Math.Clamp(I("useScythe",0),0,MaximumThargoids),
                Math.Clamp(I("timer",180),1,7200));
        }
    }

    /// <summary>One signal source's state (immutable: the authority forks it with the reliable group).</summary>
    internal sealed record State(string Definition,Parameters P,ulong Seed)
    {
        internal int Draws{get;init;}
        internal bool Started{get;init;}
        /// <summary>The Thargoids of the definition went out (present, ambush) or a hunt group replaced them.</summary>
        internal bool Thargoids{get;init;}
        internal long AmbushAt{get;init;}=-1;
        internal double ChanceNow{get;init;}=-1;
        internal bool FinalSent{get;init;}
        /// <summary>The hunt: its tag, the groups placed, the credited kills of the type when the last one was placed, when the next one goes out.</summary>
        internal string? HuntTag{get;init;}
        internal int HuntGroups{get;init;}
        internal long HuntKills{get;init;}
        internal long NextHuntAt{get;init;}=-1;
        internal IReadOnlyList<string> Groups{get;init;}=[];
    }

    internal static State Begin(ScenarioDefinitions.Definition? definition,ulong seed)=>new(definition?.Name??"",Parameters.Of(definition),seed);

    /// <summary>A deterministic draw in [0, bound) (splitmix64 of the seed and the draw index).</summary>
    private static (int Value,State Next) Draw(State s,int bound)
    {
        var x=unchecked(s.Seed+0x9E37_79B9_7F4A_7C15UL*(ulong)(s.Draws+1));
        x=unchecked((x^(x>>30))*0xBF58_476D_1CE4_E5B9UL);x=unchecked((x^(x>>27))*0x94D0_49BB_1331_11EBUL);x^=x>>31;
        return ((int)(x%(ulong)Math.Max(1,bound)),s with{Draws=s.Draws+1});
    }
    private static (string Group,State Next) Pick(State s,string[] table){var (i,n)=Draw(s,table.Length);return (table[i],n);}

    /// <summary>The definition's Thargoid spawn (SpawnThargoids): the forced Glaive / Scythe or the threat table, then the Scythe's escort.</summary>
    internal static (IReadOnlyList<string> Groups,State Next) Thargoids(State s)
    {
        var p=s.P;var groups=new List<string>();
        string group;var count=1;
        if(p.Scythe>0){group="Scythe_01";(var n,s)=Draw(s,p.Scythe);count=n+1;}
        else if(p.Glaive>0){group="Glaive_01";(var n,s)=Draw(s,p.Glaive);count=n+1;}
        else (group,s)=Pick(s,p.Threat>=4?HighThreat:p.Threat>=3?MediumThreat:LowThreat);
        for(var i=0;i<count;i++)groups.Add(group);
        if(p.Scythe>0)
        {
            (var escort,s)=Pick(s,!p.Present?ScytheEscort:p.Threat>=4?ScytheHigh:p.Threat>=3?ScytheMedium:ScytheEscort);
            groups.Add(escort);
        }
        return (groups,s);
    }

    /// <summary>The events due now (<see cref="EncounterScenarioScript.Advance"/> for a signal source).</summary>
    internal static EncounterScenarioScript.Step Advance(EncounterScenarioScript.Run run,EncounterScenarioScript.Context c,long now,long openedAt)
    {
        var s=run.Signal!;var p=s.P;var events=new List<ScenarioEvent>();var happened=new List<string>();
        void Spawn(string group,string why)
        {
            if(c.Group is null)return;
            events.Add(c.Group(group));s=s with{Groups=[..s.Groups.TakeLast(31),group]};happened.Add(why+":"+group);
        }
        var hunt=c.Hunt?.Invoke() is {} tag&&ThargoidEncounterTest.GroupForTarget(tag) is not null?tag:null;
        if(!s.Started)
        {
            s=s with{Started=true};
            if(p.Cargo>0)events.Add(DefenceEncounterScript.Event(c,16,true,strings:[new(11,SpawnCargo)]));
            if(p.Cargo>1)events.Add(DefenceEncounterScript.Event(c,16,true,strings:[new(11,SpawnCargo2)]));
            if(hunt is null&&p.Present)
            {
                (var groups,s)=Thargoids(s);
                foreach(var group in groups)Spawn(group,"present");
                s=s with{Thargoids=true};
            }
            // The ambush runs beside "present already" (a second wave, as the script's own coroutine).
            if(hunt is null&&(p.Ambush||p.Triggered))
            {
                (var delay,s)=Draw(s,p.Max-p.Min+1);
                s=s with{AmbushAt=openedAt+(p.Min+delay)*1000L,ChanceNow=p.Chance};
                happened.Add("ambush.armed");
            }
            happened.Add("start");
        }
        // ---- the hunt (POLICY) ----
        if(hunt is not null&&!s.FinalSent&&ThargoidEncounterTest.GroupForTarget(hunt) is {} huntGroup)
        {
            var killed=c.AxKills?.Invoke(hunt)??0;
            if(s.HuntTag!=hunt){s=s with{HuntTag=hunt,HuntKills=killed,NextHuntAt=s.HuntGroups==0?now:now+HuntRespawnMilliseconds};}
            if(s.NextHuntAt<0&&killed>s.HuntKills){s=s with{NextHuntAt=now+HuntRespawnMilliseconds,HuntKills=killed};happened.Add("hunt.kill");}
            if(s.NextHuntAt>=0&&now>=s.NextHuntAt&&s.HuntGroups<MaximumHuntGroups)
            {
                Spawn(huntGroup,s.HuntGroups==0?"hunt":"hunt.next");
                s=s with{HuntGroups=s.HuntGroups+1,HuntKills=killed,NextHuntAt=-1,Thargoids=true};
            }
        }
        else if(hunt is null&&s.HuntTag is not null){s=s with{HuntTag=null,NextHuntAt=-1};happened.Add("hunt.over");}
        // ---- the ambush (the definition's rule; a triggered ambush on the same timer, POLICY) ----
        if(hunt is null&&s.HuntGroups==0&&s.AmbushAt>=0&&now>=s.AmbushAt)
        {
            (var roll,s)=Draw(s,100);
            if(roll+1<=s.ChanceNow)
            {
                (var groups,s)=Thargoids(s);
                foreach(var group in groups)Spawn(group,"ambush");
                s=s with{Thargoids=true,AmbushAt=-1};
            }
            else s=s with{ChanceNow=s.ChanceNow*p.Increase,AmbushAt=now+RollMilliseconds};
        }
        // ---- the end ----
        // The hunt holds the end, at most HuntHoldMilliseconds past the timer (a hunt whose kills are never credited must not keep the signal forever).
        if(!s.FinalSent&&now-openedAt>=p.Timer*1000L&&(hunt is null||now-openedAt>=p.Timer*1000L+HuntHoldMilliseconds))
        {
            events.Add(State24(c,Final));s=s with{FinalSent=true};happened.Add("final");
        }
        return new(run with{Signal=s},events,happened,false);
    }

    /// <summary>k24 SetScenarioCSMTargetState {Strings 21 the state, Ids 5 requester, 8 request A, 15 counter, 19 request B} (the AX zone script's shape).</summary>
    internal static ScenarioEvent State24(EncounterScenarioScript.Context c,string state)
    {
        var counter=c.Counters(2);var v=c.Values;
        var bag=ScenarioPropertyBag.Empty with{Strings=[new(21,state)],Ids=[new(5,v.Requester),new(8,v.A),new(15,counter),new(19,v.B)]};
        return new(bag,24,counter+1,v.Scenario,ScenarioEventPayload.None,[],[]);
    }
}
