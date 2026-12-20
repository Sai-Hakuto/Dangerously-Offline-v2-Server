using System.Collections.Immutable;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// RPC150 events of a ground conflict zone (<see cref="NativeGroundZone"/>), in the shapes and order of the official zone (one private capture of a
/// win, GROUND-CONFLICT-ZONES.md "Battle"; strings are game constants) and of the official Lua that ran it (client 334925 OnFootConflictZoneCore and
/// OnFootConflictZoneCoroutines, read with luadis; cited, never copied). Team setup and the reinforcement objectives are the private template's
/// batch-0 events re-sent with new values (EVIDENCE: the official updates were those events with only the changed fields); everything else is
/// built here.
/// <list type="bullet">
/// <item>Pools changed: k15 (the ReinforcementsRemaining objectives, number A = the objective's team pool, B = the other team's) then k84 (team
/// setup, Ids list 11 = each team's pool in list 8's order). INFERENCE: objective j belongs to team 1 - j of list 8 (one capture). EVIDENCE: a pool
/// keeps falling below 0 after it is spent (written as unsigned in list 11, negative floats in the k15).</item>
/// <item>An objective bond: k6 {5: $INFO_earned_voucher_generic:#amount=3000;, 7: voucher, bytes 5=4, 57=1}.</item>
/// <item>Phase two (a team's pool spent; Lua PrimaryCZObjective): EVIDENCE order k27 TeamLeader_NoEnemyReinforcements (the commander's team spent
/// the enemy's pool), k18 "Jump Now" on the reported dogfighter ships, one k15 with the four last-stand Counter objectives (TeammatesRemaining /
/// EnemiesRemaining per team, bytes 1/1/6, number A = the team's live humanoids, C = 12f) and the reinforcement objectives, then k84 with byte
/// list 13 = each team's spawn state (1 spawning, 2 stopped; EVIDENCE [1|1] all battle, the spent team's slot 2 at pool 0, both 2 at the win;
/// INFERENCE: the Lua SetConflictZoneTeamSpawnState(team,false), which is what stops the client's reinforcements). INFERENCE (no defeat
/// captured): our own pool spent sends k27 TeamLeader_NoFriendlyReinforcements in our voice instead (the Lua's line to the spent team).</item>
/// <item>Last stand: a k15 of the changed counters when a team's live count changes (EVIDENCE order: the enemy count's two objectives, then ours);
/// k27 TeamLeader_LastEnemyRemaining once at one enemy left (EVIDENCE), k27 TeamLeader_LastManStanding once at one of ours left in our phase
/// two (INFERENCE, the Lua's line to the spent team). The count is the channel's (<see cref="View"/>): reported humanoids of the team, present in
/// the latest report, without a death (EVIDENCE: equals the official EnemiesRemaining series 10..1, 0 one tick before the win).</item>
/// <item>k18 "Jump Now" {12: Jump Now, Ids 5 requester, 8 the ship, 15 counter}: EVIDENCE the official server sent it to all four dogfighter ships
/// (both teams) from pool 0 until each reported its jump (bag Bytes 0 = 2 with a k1 state) and left the reports: <see cref="JumpFirstRounds"/>
/// rounds over the ships (in id order) in the pool-0 tick, then <see cref="JumpRounds"/> rounds every <see cref="JumpIntervalMilliseconds"/>
/// (official: 16, then 8 a second, 2 a second for the last ship; 182 over 23 s). No time limit: a ship gets them until it has left.</item>
/// <item>Won (EVIDENCE, the Lua EndBattle): k87, k27 TeamLeader_BattleWon, k6 PrimaryObjective_Success {bytes 5 = 5 PositiveBigAlarm}, k15, k84
/// with the victor (Strings 45 = the winning team, Bytes 40 = 1; Lua RegisterConflictZoneVictor) and both spawn slots 2, then the earned voucher
/// k6 (the tier's combat bond; official +1 s); after <see cref="EndTailMilliseconds"/> (the Lua Sleep; official +3 s) k27
/// TeamLeader_BattleWonReward, k95 {11: 0}, k24 BattleEnded, k99 {1: 0f}. POLICY: the official k6 BGS influence/reputation texts (faction
/// names) are not sent.</item>
/// <item>Lost (INFERENCE, no defeat captured; the Lua EndBattle seen from the losing team): k87, k6 PrimaryObjective_Failure {bytes 5 = 3
/// BigAlarm}, k15, k84 with the enemy team as victor and both spawn slots 2; after <see cref="EndTailMilliseconds"/> k95, k24 BattleEnded, k99.
/// The BattleWon lines and the bond go to the winning team's commanders only.</item>
/// </list>
/// After the tail nothing more is sent for the zone. Without a template only k6, k18, k87, k95, k24 and k99 are sent.
/// </summary>
internal static class GroundZoneScenarioEvents
{
    private const string Prefix="$LUASC_Scenario_Warzone_PointRace_",Sender=Prefix+"PrimaryObjective_Sender;";
    private const string Teammates=Prefix+"OnFoot_PrimaryObjective_TeammatesRemaining_Intro;",Enemies=Prefix+"OnFoot_PrimaryObjective_EnemiesRemaining_Intro;";
    private const byte RequesterKey=5,CounterKey=15;
    /// <summary>EVIDENCE: info message priorities (k6 Bytes 5): 5 = PositiveBigAlarm (the win's Success), 3 = BigAlarm (DefenceEncounterScript).</summary>
    private const byte PositiveBigAlarm=5,BigAlarm=3;
    /// <summary>EVIDENCE: the end's second part came 3 s after the first (one Lua Sleep).</summary>
    internal const long EndTailMilliseconds=3000;
    /// <summary>EVIDENCE: the official k18 went out on a 1 s tick.</summary>
    internal const long JumpIntervalMilliseconds=1000;
    /// <summary>EVIDENCE: k18 rounds over the dogfighter ships in the pool-0 tick (official 16 = 4 ships x 4) and in each later tick (8 = 4 x 2).</summary>
    internal const int JumpFirstRounds=4,JumpRounds=2;
    /// <summary>The dogfighter ships remembered per zone (official: 4).</summary>
    internal const int DogfighterLimit=64;
    /// <summary>The dead objects remembered per zone for the live counts (the reported humanoids are bounded the same way).</summary>
    internal const int FallenLimit=LocalScenarioAuthority.ZoneEntityLimit;

    internal sealed record Context(ScenarioReplayTemplate? Template,ScenarioReplayContext Values,ulong? FirstObjectiveBase,Func<ulong,ulong> Counters,Func<ulong,ulong> Objectives);

    /// <summary>
    /// What the client was shown and what the channel saw in the reports. <see cref="PlayerAlive"/> / <see cref="EnemyAlive"/>: the live humanoids
    /// of each team in the latest report with objects (-1 unknown); <see cref="Reports"/> counts those reports. <see cref="Dogfighters"/>: the
    /// reported dogfighter ships that have not jumped (key → team).
    /// </summary>
    internal sealed record View
    {
        internal NativeGroundZoneRuns.Progress? Sent{get;init;}
        internal int PlayerAlive{get;init;}=-1;
        internal int EnemyAlive{get;init;}=-1;
        internal int Reports{get;init;}
        internal ImmutableDictionary<ulong,string> Dogfighters{get;init;}=ImmutableDictionary<ulong,string>.Empty;
        /// <summary>Every object a report named dead (root k42, with or without a killer; at most <see cref="FallenLimit"/>).</summary>
        internal ImmutableHashSet<ulong> Fallen{get;init;}=ImmutableHashSet<ulong>.Empty;
        /// <summary>The last-stand objectives' id base (0: not sent yet) and the counts they show.</summary>
        internal ulong StandBase{get;init;}
        internal int PlayerShown{get;init;}=-1;
        internal int EnemyShown{get;init;}=-1;
        /// <summary>The value of <see cref="Reports"/> when each side's phase two went out (-1: not yet); a count of 0 decides only from a later report.</summary>
        internal int PlayerTwoReports{get;init;}=-1;
        internal int EnemyTwoReports{get;init;}=-1;
        internal long PhaseTwoAt{get;init;}=-1;
        internal long JumpAt{get;init;}=-1;
        internal bool LastEnemyWarned{get;init;}
        internal bool LastManWarned{get;init;}
        /// <summary>The channel asked the data side to decide the elimination (once per side) and when it last asked to settle (ms, -1 never).</summary>
        internal bool EnemyEliminated{get;init;}
        internal bool PlayerEliminated{get;init;}
        internal long SettleAskedAt{get;init;}=-1;
        /// <summary>0 running, 1 the outcome went out at <see cref="EndAt"/>, 2 the tail went out (nothing more).</summary>
        internal int EndStage{get;init;}
        internal long EndAt{get;init;}
        internal bool Ending=>EndStage!=0;
    }

    /// <summary>
    /// One channel call of a running zone: the progress the data side published (null: none yet) at scenario time <paramref name="at"/> (ms).
    /// Returns the events and the new view; a view whose <see cref="View.EnemyEliminated"/> / <see cref="View.PlayerEliminated"/> turned true asks
    /// the data side to decide the end.
    /// </summary>
    internal static (IReadOnlyList<ScenarioEvent> Events,View View) Step(Context c,View v,NativeGroundZoneRuns.Progress? now,long at)
    {
        var events=new List<ScenarioEvent>();
        if(v.EndStage==2)return (events,v);
        var teams=TeamTemplate(c.Template) is {} team?Teams(team,c.Values):null;
        if(v.EndStage==1)
        {
            if(at-v.EndAt<EndTailMilliseconds)return (events,v);
            if(v.Sent?.Outcome==NativeGroundZone.Won&&Voice(c,teams,PlayerIndex(teams,v.Sent)) is {} voice)events.Add(Comms(c,"TeamLeader_BattleWonReward",voice));
            events.Add(Event(c,95,Bag(c,counter:true) with{Bytes=[new(11,0)]},fixCounter:true));
            events.Add(Event(c,24,Bag(c,counter:true) with{Strings=[new(21,"BattleEnded")],
                Ids=[new(RequesterKey,c.Values.Requester),new(8,c.Values.A),new(CounterKey,0),new(19,c.Values.B)]},fixCounter:true));
            events.Add(Event(c,99,Bag(c,counter:true) with{Numbers=[new(1,0)]},fixCounter:true));
            return (events,v with{EndStage=2});
        }
        if(now is not null&&now.Version>(v.Sent?.Version??0))(events,v)=Changed(c,v,now,teams,at);
        if(v.Ending||v.Sent is not {} sent)return (events,v);
        var playerTwo=sent.EnemyPool<=0;var enemyTwo=sent.PlayerPool<=0;
        if(!playerTwo&&!enemyTwo)return (events,v);
        var voiceB=Voice(c,teams,PlayerIndex(teams,sent));
        if(playerTwo&&v.EnemyAlive==1&&!v.LastEnemyWarned){if(voiceB is not null)events.Add(Comms(c,"TeamLeader_LastEnemyRemaining",voiceB));v=v with{LastEnemyWarned=true};}
        if(enemyTwo&&v.PlayerAlive==1&&!v.LastManWarned){if(voiceB is not null)events.Add(Comms(c,"TeamLeader_LastManStanding",voiceB));v=v with{LastManWarned=true};}
        if(v.StandBase!=0)
        {
            var (player,enemy)=(Shown(v.PlayerAlive),Shown(v.EnemyAlive));
            if(player!=v.PlayerShown||enemy!=v.EnemyShown)
            {
                var rows=new List<int>();
                if(enemy!=v.EnemyShown)rows.Add(4);
                if(player!=v.PlayerShown)rows.Add(6);
                if(enemy!=v.EnemyShown)rows.Add(2);
                if(player!=v.PlayerShown)rows.Add(0);
                events.Add(Stand(c,v.StandBase,rows,player,enemy,null));
                v=v with{PlayerShown=player,EnemyShown=enemy};
            }
        }
        if(v.PhaseTwoAt>=0&&at-v.JumpAt>=JumpIntervalMilliseconds&&v.Dogfighters.Count>0)
        {
            events.AddRange(Jumps(c,v,JumpRounds));v=v with{JumpAt=at};
        }
        // The end is decided by the data side (it pays the bond); the channel tells it once that a spent side has nobody left.
        if(playerTwo&&v.EnemyAlive==0&&v.Reports>v.PlayerTwoReports&&v.PlayerTwoReports>=0)v=v with{EnemyEliminated=true};
        if(enemyTwo&&v.PlayerAlive==0&&v.Reports>v.EnemyTwoReports&&v.EnemyTwoReports>=0)v=v with{PlayerEliminated=true};
        return (events,v);
    }

    /// <summary>A newer published progress: phase two, pools and spawn states, objective bonds, the outcome's first part.</summary>
    private static (List<ScenarioEvent>,View) Changed(Context c,View v,NativeGroundZoneRuns.Progress now,ulong[]? teams,long at)
    {
        var events=new List<ScenarioEvent>();
        var sent=v.Sent;
        var known=now.PlayerFaction!=0&&now.EnemyFaction!=0&&teams is not null;
        var playerIndex=PlayerIndex(teams,now);
        var voice=Voice(c,teams,playerIndex);
        var ending=now.Outcome.Length!=0;
        var playerTwo=now.EnemyPool<=0&&!(sent?.EnemyPool<=0);
        var enemyTwo=now.PlayerPool<=0&&!(sent?.PlayerPool<=0);
        if(playerTwo&&voice is not null)events.Add(Comms(c,"TeamLeader_NoEnemyReinforcements",voice));
        if(enemyTwo&&voice is not null)events.Add(Comms(c,"TeamLeader_NoFriendlyReinforcements",voice));
        if(playerTwo)v=v with{PlayerTwoReports=v.Reports};
        if(enemyTwo)v=v with{EnemyTwoReports=v.Reports};
        if((playerTwo||enemyTwo)&&v.PhaseTwoAt<0)
        {
            v=v with{PhaseTwoAt=at};
            if(!ending&&v.Dogfighters.Count>0){events.AddRange(Jumps(c,v,JumpFirstRounds));v=v with{JumpAt=at};}
        }
        var stand=(playerTwo||enemyTwo)&&v.StandBase==0&&known&&!ending;
        if(stand)v=v with{StandBase=c.Objectives(7)};
        var won=now.Outcome==NativeGroundZone.Won;
        if(ending)
        {
            events.Add(Event(c,87,Bag(c,counter:true) with{Ids=[new(RequesterKey,c.Values.Requester),new(CounterKey,0),new(19,c.Values.B)]},fixCounter:true));
            if(won&&voice is not null)events.Add(Comms(c,"TeamLeader_BattleWon",voice));
            events.Add(won?Info(c,Prefix+"PrimaryObjective_Success;",PositiveBigAlarm):Info(c,Prefix+"PrimaryObjective_Failure;",BigAlarm));
        }
        var winner=!ending?0UL:won?now.PlayerFaction:now.EnemyFaction;
        if(known)
        {
            int Pool(ulong faction)=>faction==now.EnemyFaction?now.EnemyPool:now.PlayerPool;
            byte Spawn(ulong faction)=>Pool(faction)<=0||faction==winner?(byte)2:(byte)1;
            var pools=sent is null?now.PlayerPool!=now.InitialPool||now.EnemyPool!=now.InitialPool:sent.PlayerPool!=now.PlayerPool||sent.EnemyPool!=now.EnemyPool;
            var spawns=sent is null?teams!.Any(t=>Spawn(t)!=1):teams!.Any(t=>Spawn(t)!=((sent.EnemyPool<=0&&t==sent.EnemyFaction)||(sent.PlayerPool<=0&&t==sent.PlayerFaction)?2:1));
            if(pools||spawns||ending||stand)
            {
                var reinforcements=ReinforcementTemplate(c.Template) is {} objective&&c.FirstObjectiveBase is {} first?Reinforcements(objective,c,first,teams!,Pool):null;
                if(stand)
                {
                    var (player,enemy)=(Shown(v.PlayerAlive),Shown(v.EnemyAlive));
                    events.Add(Stand(c,v.StandBase,[4,6,2,0],player,enemy,reinforcements));
                    v=v with{PlayerShown=player,EnemyShown=enemy};
                }
                else if(reinforcements is not null)events.Add(reinforcements);
                events.Add(Setup(TeamTemplate(c.Template)!,c,teams!,Pool,Spawn,ending?winner:null));
            }
        }
        for(var bond=sent?.Bonds??0;bond<now.Bonds;bond++)events.Add(Voucher(c,NativeGroundZone.ObjectiveBond));
        if(ending)
        {
            if(won)events.Add(Voucher(c,now.VictoryBond));
            v=v with{EndStage=1,EndAt=at};
        }
        return (events,v with{Sent=now});
    }

    private static int Shown(int alive)=>alive<0?NativeGroundZone.Teams:alive;
    // The battle owns its template snapshot. Never mutate the shared recording or refresh the size mid-fight.
    internal static int ConfigurePool(ref ScenarioReplayTemplate? template,string? path)
    {
        const int normal=NativeGroundZone.Pool;
        if(string.IsNullOrEmpty(path)||template is not {Name:NativeGroundZone.Scenario,Batches.Count:>0}
            ||TeamTemplate(template) is not {} teams||ReinforcementTemplate(template) is not {} objectives)return normal;
        if(!new byte[]{10,11}.All(key=>teams.Bag.IdLists.Any(l=>l.Key==key&&l.Value.Count==2&&l.Value.All(v=>v==new ScenarioToken(TokenName.Literal,normal))))
            ||objectives.Objects.Any(o=>o.NumberA!=F(normal)||o.NumberB!=F(normal)||o.NumberC!=F(normal)))return normal;
        int size;
        try
        {
            using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(file.Length is <1 or >32)throw new InvalidDataException("Invalid ground pool file length.");
            using var reader=new StreamReader(file);
            if(!int.TryParse(reader.ReadToEnd().Trim(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out size)
                ||size is <100 or >normal||size%NativeGroundZone.DeathLoss!=0)throw new InvalidDataException("Expected a multiple of 5 from 100 to 1000.");
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","scenario.channel","scenario.zone.pool.invalid","Using the default ground pool.",exception:error);
            return normal;
        }
        if(size==normal)return normal;
        var value=new ScenarioToken(TokenName.Literal,(ulong)size);
        var setup=teams with{Bag=teams.Bag with{IdLists=teams.Bag.IdLists.Select(l=>l.Key is 10 or 11
            ?(l.Key,(IReadOnlyList<ScenarioToken>)new[]{value,value}):l).ToArray()}};
        var score=objectives with{Objects=objectives.Objects.Select(o=>o with{NumberA=F(size),NumberB=F(size),NumberC=F(size)}).ToArray()};
        var first=template.Batches[0];
        template=template with{Batches=[first with{Events=first.Events.Select(e=>ReferenceEquals(e,teams)?setup:ReferenceEquals(e,objectives)?score:e).ToArray()},..template.Batches.Skip(1)]};
        return size;
    }

    private static ScenarioEventTemplate? TeamTemplate(ScenarioReplayTemplate? template)=>template?.Batches[0].Events
        .FirstOrDefault(e=>e.Kind==84&&e.Bag.StringLists.Any(l=>l.Key==19)&&e.Bag.IdLists.Any(l=>l.Key==8&&l.Value.Count==2)&&e.Bag.IdLists.Any(l=>l.Key==11&&l.Value.Count==2));
    private static ScenarioEventTemplate? ReinforcementTemplate(ScenarioReplayTemplate? template)=>template?.Batches[0].Events
        .FirstOrDefault(e=>e.Kind==15&&e.Objects.Count==2&&e.Objects.All(o=>o.Name.Contains("ReinforcementsRemaining",StringComparison.Ordinal)));
    private static ulong[] Teams(ScenarioEventTemplate team,ScenarioReplayContext values)=>team.Bag.IdLists.First(l=>l.Key==8).Value.Select(values.Resolve).ToArray();
    private static int PlayerIndex(ulong[]? teams,NativeGroundZoneRuns.Progress p)=>teams is null||p.PlayerFaction==0?-1:Array.IndexOf(teams,p.PlayerFaction);
    /// <summary>The player's team voice (template k84 string list 21 in list 8's order), or null.</summary>
    private static string? Voice(Context c,ulong[]? teams,int playerIndex)
    {
        if(teams is null||playerIndex<0||TeamTemplate(c.Template) is not {} team||team.Bag.StringLists.FirstOrDefault(l=>l.Key==21).Value is not {Count:2} voices)return null;
        return voices[playerIndex];
    }

    /// <summary>A template event instantiated on fresh counters (and the batch-0 objective base).</summary>
    private static ScenarioEvent Instantiate(ScenarioEventTemplate template,Context c,ulong objective)
    {
        var base_=c.Counters(Math.Max(1,template.Span(TokenName.Counter)));
        return template.Instantiate(c.Values with{Counter=base_,Objective=objective});
    }
    /// <summary>The team setup k84: pools (list 11), spawn states (byte list 13) in list 8's order and, at the end, the victor (Strings 45, Bytes 40).</summary>
    private static ScenarioEvent Setup(ScenarioEventTemplate team,Context c,ulong[] teams,Func<ulong,int> pool,Func<ulong,byte> spawn,ulong? winner)
    {
        var e=Instantiate(team,c,c.FirstObjectiveBase??0);
        var lists=e.Bag.IdLists.Select(l=>l.Key==11?new ScenarioKeyed<IReadOnlyList<ulong>>(11,teams.Select(t=>unchecked((ulong)(long)pool(t))).ToArray()):l).ToArray();
        IReadOnlyList<ScenarioKeyed<IReadOnlyList<byte>>> bytes=e.Bag.ByteLists.Any(l=>l.Key==13)
            ?e.Bag.ByteLists.Select(l=>l.Key==13?new ScenarioKeyed<IReadOnlyList<byte>>(13,teams.Select(spawn).ToArray()):l).ToArray()
            :[..e.Bag.ByteLists,new(13,teams.Select(spawn).ToArray())];
        var bag=e.Bag with{IdLists=lists,ByteLists=bytes};
        if(winner is {} w&&e.Bag.StringLists.FirstOrDefault(l=>l.Key==19).Value is {Count:2} names&&Array.IndexOf(teams,w) is var index and >=0)
            bag=bag with{Strings=[..e.Bag.Strings.Where(s=>s.Key!=45),new(45,names[index])],Bytes=[..e.Bag.Bytes.Where(b=>b.Key!=40),new(40,1)]};
        return e with{Bag=bag};
    }
    private static ScenarioEvent Reinforcements(ScenarioEventTemplate objective,Context c,ulong first,ulong[] teams,Func<ulong,int> pool)
    {
        var e=Instantiate(objective,c,first);
        var objects=e.Objects.Select((o,j)=>o with{NumberA=F(pool(teams[1-j])),NumberB=F(pool(teams[j]))}).ToArray();
        return e with{Objects=objects};
    }
    /// <summary>
    /// The last-stand Counter objectives (ids base..base+7, EVIDENCE order of creation): +0 our team's TeammatesRemaining (our count), +2 our
    /// EnemiesRemaining (the enemy's), +4 the enemy team's TeammatesRemaining (the enemy's), +6 its EnemiesRemaining (ours). <paramref name="rows"/>
    /// picks and orders them; the reinforcement objectives join the first one after +6 (EVIDENCE).
    /// </summary>
    private static ScenarioEvent Stand(Context c,ulong standBase,IReadOnlyList<int> rows,int player,int enemy,ScenarioEvent? reinforcements)
    {
        var scenario=c.Values.Scenario;
        (string Name,int Count) Row(int offset)=>offset switch{0=>(Teammates,player),2=>(Enemies,enemy),4=>(Teammates,enemy),_=>(Enemies,player)};
        ScenarioEventReference Reference(int offset)=>new(standBase+(ulong)offset,scenario,"","",0);
        ScenarioEventObject Objective(int offset)=>new(standBase+(ulong)offset+1,0,standBase+(ulong)offset,scenario,1,1,6,Row(offset).Name,F(Row(offset).Count),0,F(NativeGroundZone.Teams),
            null,[],"",0,false,[],"",15,0);
        var references=new List<ScenarioEventReference>();var objects=new List<ScenarioEventObject>();
        foreach(var offset in rows)
        {
            references.Add(Reference(offset));objects.Add(Objective(offset));
            if(offset==6&&reinforcements is not null){references.AddRange(reinforcements.References);objects.AddRange(reinforcements.Objects);}
        }
        if(reinforcements is not null&&!rows.Contains(6)){references.AddRange(reinforcements.References);objects.AddRange(reinforcements.Objects);}
        var counter=c.Counters(2);
        return new(Bag(c,counter:false) with{Ids=[new(RequesterKey,c.Values.Requester),new(CounterKey,counter)]},15,counter+1,scenario,ScenarioEventPayload.None,references,objects);
    }
    /// <summary>k18 "Jump Now" on every remembered dogfighter ship, <paramref name="rounds"/> rounds in ship id order (EVIDENCE shape and order).</summary>
    private static IEnumerable<ScenarioEvent> Jumps(Context c,View v,int rounds)=>Enumerable.Repeat(v.Dogfighters.Keys.Order().ToArray(),rounds).SelectMany(ships=>ships)
        .Select(ship=>Event(c,18,Bag(c,counter:true) with
        {Strings=[new(12,"Jump Now")],Ids=[new(RequesterKey,c.Values.Requester),new(8,ship),new(CounterKey,0)]},fixCounter:true)).ToArray();
    private static ScenarioEvent Voucher(Context c,long amount)=>Event(c,6,Bag(c,counter:false) with
        {Strings=[new(5,"$INFO_earned_voucher_generic:#amount="+amount.ToString(System.Globalization.CultureInfo.InvariantCulture)+";"),new(7,"voucher")],Bytes=[new(5,4),new(57,1)]});
    private static ScenarioEvent Info(Context c,string text,byte priority)=>Event(c,6,Bag(c,counter:false) with{Strings=[new(5,text)],Bytes=[new(5,priority)]});
    private static ScenarioEvent Comms(Context c,string line,string voice)
    {
        var bag=Bag(c,counter:true) with{Strings=[new(6,Sender),new(15,line),new(16,"SLScenarioObjective_ConflictZones"),new(17,voice)],
            IdLists=[new(0,[c.Values.Requester])]};
        return Event(c,27,bag,fixCounter:true);
    }

    /// <summary>The recorded bag base: Ids {5: requester} and, for most kinds, {15: a fresh counter} (filled by <see cref="Event"/>).</summary>
    private static ScenarioPropertyBag Bag(Context c,bool counter)=>ScenarioPropertyBag.Empty with
        {Ids=counter?[new(RequesterKey,c.Values.Requester),new(CounterKey,0)]:[new(RequesterKey,c.Values.Requester)]};
    private static ScenarioEvent Event(Context c,byte kind,ScenarioPropertyBag bag,bool fixCounter=false)
    {
        var counter=c.Counters(fixCounter?2UL:1UL);
        if(fixCounter)bag=bag with{Ids=bag.Ids.Select(i=>i.Key==CounterKey?new ScenarioKeyed<ulong>(CounterKey,counter):i).ToArray()};
        return new(bag,kind,fixCounter?counter+1:counter,c.Values.Scenario,ScenarioEventPayload.None,[],[]);
    }
    private static uint F(int value)=>BitConverter.SingleToUInt32Bits(value);

    /// <summary>
    /// One RPC138 report seen by a running zone: the dogfighter ships (Strings 1 Ship with string list 0 naming "dogfighter"; gone when the client
    /// reports its jump, Bytes 0 = 2 or a k1 state, or it leaves the reported objects) and each team's live humanoids (<paramref name="team"/>: the
    /// reported humanoids' teams; present in this report and never reported dead, root k42 with or without a killer). A report without objects
    /// changes no count. EVIDENCE: this count replayed over the official run's reports equals its EnemiesRemaining / TeammatesRemaining counters.
    /// </summary>
    internal static View Observe(View v,ScenarioReport report,IReadOnlyDictionary<ulong,string> team,string player)
    {
        if(v.Ending)return v;
        var fallen=v.Fallen;
        foreach(var state in report.States)
            if(state.Kind==42&&state.Bag.Ids.FirstOrDefault(e=>e.Key==21).Value is var died and not 0&&fallen.Count<FallenLimit)fallen=fallen.Add(died);
        v=v with{Fallen=fallen};
        if(report.Objects.Count==0)return v;
        var dogfighters=v.Dogfighters;
        foreach(var o in report.Objects)
        {
            if(o.Key==0)continue;
            if(!dogfighters.ContainsKey(o.Key)&&dogfighters.Count<DogfighterLimit&&o.Bag.Strings.FirstOrDefault(s=>s.Key==1).Value=="Ship"
                &&o.Bag.StringLists.FirstOrDefault(l=>l.Key==0).Value is {} tags&&tags.Contains("dogfighter")
                &&o.Bag.Strings.FirstOrDefault(s=>s.Key==8).Value is {} side)
                dogfighters=dogfighters.Add(o.Key,side);
            if(dogfighters.ContainsKey(o.Key)&&(o.Bag.Bytes.Any(b=>b.Key==0&&b.Value==2)||o.States.Any(s=>s.Kind==1)))dogfighters=dogfighters.Remove(o.Key);
        }
        // A ship-only update is not a fresh count of either infantry team. Still retire departing ships.
        var present=report.Objects.Select(o=>o.Key).ToHashSet();
        foreach(var gone in dogfighters.Keys.Where(k=>!present.Contains(k)).ToArray())dogfighters=dogfighters.Remove(gone);
        if(!present.Any(team.ContainsKey))return v with{Dogfighters=dogfighters};
        // The last defender can remain in the roster with an object death before the root death arrives.
        // Count this only as last-stand evidence. Pool scoring still requires the correlated root event.
        foreach(var o in report.Objects)
            if(team.ContainsKey(o.Key)&&fallen.Count<FallenLimit&&o.States.Any(s=>s.Kind==0&&s.Bag.Ids.Any(e=>e.Key is 1 or 9&&e.Value!=0)))
                fallen=fallen.Add(o.Key);
        int playerAlive=0,enemyAlive=0;
        foreach(var key in present)
        {
            if(!team.TryGetValue(key,out var side)||fallen.Contains(key))continue;
            if(side==player)playerAlive++;else enemyAlive++;
        }
        return v with{Fallen=fallen,Dogfighters=dogfighters,PlayerAlive=playerAlive,EnemyAlive=enemyAlive,Reports=v.Reports+1};
    }
}
