using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>How the AX conflict zones are served and run (<see cref="NativeAxZone.Variable"/>, docs/TW-WAR-BOARDS-SPEC.md section 13).</summary>
internal enum NativeAxZoneMode
{
    /// <summary>Default: the tier's own level and state machine (<c>Warzone_AX_&lt;Tier&gt;</c>) and the server half of the tier script (stages, score, end, boss).</summary>
    Tiers,
    /// <summary>Rollback of the level only: the 2026-11-18 entry (level <c>Warzone_TG_01</c>), still with the server script. Not byte-identical behaviour:
    /// it sends k24 states. They are that level's own: CLIENT, the <c>warzone_tg_01</c> state machine holds Active, Stage 2, Stage 3, Win Pause, Inactive
    /// and <c>Warzone_TG_01.lua</c> sets exactly Active / Stage 2 / Stage 3 / Win Pause, so the first state is <c>Active</c> and the later ones are the
    /// tier script's. Only <see cref="Off"/> is the exact 2026-11-18 behaviour.</summary>
    Prototype,
    /// <summary>Full rollback: the 2026-11-18 entry and the opener only (no stage, score or end).</summary>
    Off,
}

/// <summary>
/// The server half of the AX conflict zone (docs/TW-WAR-BOARDS-SPEC.md section 13). The official server ran the tier's Lua script
/// (<c>Warzone_TG_&lt;Tier&gt;.lua</c>, client Lua bundle 7656e754, Lua 5.3 bytecode; read with a disassembler, nothing run): it moved the zone's
/// client state machine with <c>Action_SetScenarioCSMTargetState</c> (RPC150 k24, bag string 21: the same call and kind as the recorded human zone's
/// <c>Battle</c>/<c>BattleEnded</c>), kept a kill score and paid stage bonuses. Without it the client stays in its first state, which spawns
/// scouts only (the Lua's own debug text "Stage 1: Scouts Only"); that is the 2026-11-18 owner report for every tier.
/// <para>CLIENT (the tier script's <c>SetDefaultScenarioData</c>, identical point table in all four): scout 5, glaive 10, cyclops 20, basilisk 30,
/// medusa 40, hydra 100 points. Stage 1 (scouts) until <c>targetScoreA</c>, then "Stage 2: Interceptors Spawn" until <c>targetScoreB</c>, then
/// <c>Win Pause</c>, the Hydra (<c>Action_SpawnObjectGroup('ScenarioObjectGroups','Hydra_CZ',{jumpIn=true})</c>) with <c>Stage 3</c>, and after
/// it dies ("AX CZ end criteria: Hydra dead") the completion, <c>Win Pause</c>, 10 s + <c>timeBetweenRounds</c> (120 s) and a new round with the
/// <c>_Restart</c> text ("Thargoids Incoming"). Each threshold pays a Pilots' Federation combat bond (victim faction 9) to every commander.</para>
/// <para>POLICY (owner, 2026-11-18): the boss comes only sometimes (a surprise): a deterministic chance per zone, round and UTC day
/// (<see cref="BossRolls"/>), so a relog does not reroll. The official script always spawned it. The boss kill pays its AX bond times
/// <see cref="BossBondFactor"/>. The server cannot count the live Thargoids, so the Lua's "wait until all Thargoids are dead" steps are fixed
/// delays (<see cref="BossDelaySeconds"/>, <see cref="RestartSeconds"/>).</para>
/// <para>Score source: the AX kills <c>npc/kill</c> credits (<see cref="NativeAxBonds"/>) while the commander has a live AX zone run
/// (<see cref="NativeAxZoneRuns"/>); the client reports kills there with warzone=0, so the run is the attribution (CAPTURE: TEST 2026-11-18).</para>
/// </summary>
internal static class NativeAxZone
{
    internal const string Variable="EDO_AX_ZONE_MODE";
    /// <summary>The Lua script name prefix (the entry's scriptName and the RPC136 request name).</summary>
    internal const string LuaPrefix="Warzone_TG_";
    /// <summary>The tier level and state machine item prefix (CLIENT: <c>warzone_ax_{low,med,high,veryhigh}</c> item + level; the level's own state
    /// machine is named <c>Warzone_AX_&lt;Tier&gt;</c> and has the tier script's states <c>Stage 1</c>, <c>Stage 2</c>, <c>Stage 3</c>, <c>Win Pause</c>
    /// and the <c>CapShip1..8SpawnPoint</c> markers the script's capital-ship assist names; <c>warzone_tg_01</c> has neither).</summary>
    internal const string LevelPrefix="Warzone_AX_";
    /// <summary>The 2026-11-18 level (rollback modes).</summary>
    internal const string PrototypeLevel="Warzone_TG_01";

    internal const string Scouts="scouts",Interceptors="interceptors",BossStage="boss",Complete="complete";
    internal const string StageTwo="Stage 2",StageThree="Stage 3",WinPause="Win Pause";

    /// <summary>CLIENT values of one tier script (<c>SetDefaultScenarioData</c>).</summary>
    internal sealed record TierData(int ScoreA,int ScoreB,long Stage1Bonus,long Stage2Bonus,long Stage3Bonus,int RoundSeconds);
    internal static readonly IReadOnlyDictionary<string,TierData> Tiers=new Dictionary<string,TierData>(StringComparer.Ordinal)
    {
        ["Low"]=new(50,300,100_000,5_000_000,10_000_000,120),
        ["Med"]=new(60,500,300_000,10_000_000,20_000_000,120),
        ["High"]=new(60,600,500_000,15_000_000,30_000_000,120),
        ["VeryHigh"]=new(70,600,500_000,20_000_000,50_000_000,120),
    };
    /// <summary>CLIENT: the Lua sleeps <c>CapShip_JumpOutDelay</c> (10 s) before <c>timeBetweenRounds</c> after the completion.</summary>
    internal const int JumpOutSeconds=10;
    // Only Very High retains the native Stage 2 interceptor spawners on TEST.
    private static readonly Dictionary<string,TierData> Finales=new(StringComparer.Ordinal)
    {
        ["Low"]=Tiers["Low"] with{ScoreB=100,Stage2Bonus=0},
        ["Med"]=Tiers["Med"] with{ScoreA=80,ScoreB=160,Stage2Bonus=0},
        ["High"]=Tiers["High"] with{ScoreA=120,ScoreB=240,Stage2Bonus=0}
    };
    internal static bool SingleBoss(string tier,bool mixedWaves)=>mixedWaves&&Finales.ContainsKey(tier);
    internal static TierData Rules(string tier,bool mixedWaves)=>mixedWaves&&Finales.TryGetValue(tier,out var rules)?rules:Tiers[tier];
    internal static Boss Leader(string tier,bool mixedWaves)=>Bosses[SingleBoss(tier,mixedWaves)?"Low":tier];
    /// <summary>Seconds from the completion to the next round (the Lua's 10 s + timeBetweenRounds; its "all Thargoids dead" wait is not counted).</summary>
    internal static int RestartSeconds(string tier)=>JumpOutSeconds+Tiers[tier].RoundSeconds;

    /// <summary>CLIENT points per ship type (the four scout variants 5); POLICY: Scythe as a Glaive, Orthrus as a Cyclops (its bond price), unknown as a scout.</summary>
    internal static int Points(string shipType)=>shipType switch
    {
        "Glaive" or "Scythe"=>10,"Cyclops" or "Orthrus"=>20,"Basilisk"=>30,"Medusa"=>40,"Hydra"=>100,_=>5,
    };

    /// <summary>
    /// CLIENT (the tier script's <c>ThargoidPointValues</c>, keyed by object tag; <c>ThargoidDeath</c>, Lua 531-552, adds the points of every tag of a
    /// dead object tagged <c>Thargoid</c> while the score is below <c>targetScoreB</c>, whoever killed it): the points of one object tag in a tier, 0 for
    /// a tag the tier does not score (the Glaive is in the High and Very High tables only). Case-insensitive (the client's tag spelling is unrecorded).
    /// </summary>
    internal static int TagPoints(string tier,string tag)=>tag.ToLowerInvariant() switch
    {
        "scout_v" or "scout_e" or "scout_h" or "scout_f"=>5,
        "glaive"=>tier is "High" or "VeryHigh"?10:0,
        "cyclops"=>20,"basilisk"=>30,"medusa"=>40,"hydra"=>100,_=>0,
    };
    // TEST tiers use the same point adjustment for personal
    // and ally credit. Currency and the mission script's thresholds stay separate.
    internal static int BattlePoints(string tier,int points,bool mixedWaves)
    {
        if(!mixedWaves)return points;
        return tier switch
        {
            "Low" or "Med"=>points==5?10:points*3/2,
            "High" or "VeryHigh"=>points==5?15:points*2,
            _=>points
        };
    }
    /// <summary>CLIENT: the script's team of the commanders (<c>Action_SetPlayerTeam{team='Human'}</c>, main/3/0 and main/3/1) and of the progress
    /// objective (<c>AddObjective{objectiveType='ProgressBar',team='Human'}</c>, Lua 193-197).</summary>
    internal const string HumanTeam="Human";

    /// <summary>POLICY: the surprise boss of a tier: one class above the tier's interceptors, the Hydra at VeryHigh (the official <c>Hydra_CZ</c> group);
    /// the single-interceptor groups are the client object groups live-proven at the damaged megaship (<see cref="ThargoidEncounterTest"/>).</summary>
    internal sealed record Boss(string Type,string Group,int ChancePercent);
    internal static readonly IReadOnlyDictionary<string,Boss> Bosses=new Dictionary<string,Boss>(StringComparer.Ordinal)
    {
        ["Low"]=new("Cyclops","interceptor_cyclops",25),
        ["Med"]=new("Basilisk","interceptor_basilisk",30),
        ["High"]=new("Medusa","interceptor_medusa",35),
        ["VeryHigh"]=new("Hydra","Hydra_CZ",40),
    };
    /// <summary>POLICY: the boss kill pays its type's AX bond this many times (the extra is credited with the kill).</summary>
    internal const int BossBondFactor=2;
    /// <summary>POLICY: how long the boss stage waits for the boss after its group went out; then the round ends without the stage 3 bonus (CLIENT: the Lua
    /// also ends it when the Hydra has been missing for 3 ticks, "progressing as if they've died"; this server cannot see a missing boss).</summary>
    internal const int BossTimeoutSeconds=600;
    /// <summary>POLICY: the Win Pause before the boss group is sent (the Lua waits until every Thargoid is dead).</summary>
    internal const int BossDelaySeconds=20;

    /// <summary>The tier of an AX zone scenario name (<c>Warzone_TG_&lt;Tier&gt;</c>, also <c>Warzone_AX_&lt;Tier&gt;</c> should a client ask by the state machine name), or null.</summary>
    internal static string? TierOf(string scenario)
    {
        var rest=scenario.StartsWith(LuaPrefix,StringComparison.Ordinal)?scenario[LuaPrefix.Length..]
            :scenario.StartsWith(LevelPrefix,StringComparison.Ordinal)?scenario[LevelPrefix.Length..]:null;
        return rest is not null&&Tiers.ContainsKey(rest)?rest:null;
    }
    /// <summary>An AX zone level (<c>Warzone_TG_*</c> or <c>Warzone_AX_*</c>): never a human space conflict zone for the conflict readers.</summary>
    internal static bool IsAxLevel(string gameplay)=>gameplay.StartsWith(LuaPrefix,StringComparison.Ordinal)||gameplay.StartsWith(LevelPrefix,StringComparison.Ordinal);
    /// <summary>The level and state machine name of a tier in a mode.</summary>
    internal static string Level(string tier,NativeAxZoneMode mode)=>mode==NativeAxZoneMode.Tiers?LevelPrefix+tier:PrototypeLevel;
    /// <summary>The served scenarioCSMName: the tier's state machine item; the rollback modes keep the 2026-11-18 value (the Lua name).</summary>
    internal static string StateMachine(string tier,NativeAxZoneMode mode)=>mode==NativeAxZoneMode.Tiers?LevelPrefix+tier:LuaPrefix+tier;
    /// <summary>The first state of the round: <c>Stage 1</c> of the tier scripts; <c>Active</c> for the prototype level (its own <c>Warzone_TG_01.lua</c>).</summary>
    internal static string FirstState(NativeAxZoneMode mode)=>mode==NativeAxZoneMode.Prototype?"Active":"Stage 1";

    /// <summary>The mode of a switch value: empty or <c>tiers</c> → Tiers, <c>prototype</c>, <c>off</c>/<c>0</c>/<c>false</c> → Off; null for anything else.</summary>
    internal static NativeAxZoneMode? ParseMode(string? value)=>value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "tiers" or "on" or "1"=>NativeAxZoneMode.Tiers,
        "prototype"=>NativeAxZoneMode.Prototype,
        "off" or "0" or "false"=>NativeAxZoneMode.Off,
        _=>null,
    };
    private static readonly Lazy<NativeAxZoneMode> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The process's mode, read once (one log line when it is not the default or not recognised).</summary>
    internal static NativeAxZoneMode Mode=>environment.Value;
    internal static NativeAxZoneMode FromValue(string? value)
    {
        if(ParseMode(value) is {} mode)
        {
            if(mode!=NativeAxZoneMode.Tiers)
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","scenario","ax-zone.mode","AX conflict zone rollback mode is on.",
                    new Dictionary<string,string?>{["mode"]=mode.ToString()});
            return mode;
        }
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","scenario","ax-zone.mode.invalid","The AX zone mode is not recognised; the default (tiers) applies.",
            new Dictionary<string,string?>{["variable"]=Variable,["length"]=value!.Length.ToString(CultureInfo.InvariantCulture)});
        return NativeAxZoneMode.Tiers;
    }

    /// <summary>
    /// POLICY: whether this round of this zone brings the boss: SHA-256 over the system, tier, commander, UTC day and round, the first four bytes
    /// modulo 100 below the tier's chance. Deterministic, so a relog (a new run, round 0 again) gets the same answer the same day.
    /// </summary>
    internal static bool BossRolls(ulong system,string tier,uint user,long nowUnixSeconds,int round)
    {
        var day=Math.Max(0,nowUnixSeconds)/86_400;
        var text=string.Create(CultureInfo.InvariantCulture,$"edo-ax-zone-boss/1|{system}|{tier}|{user}|{day}|{round}");
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return BitConverter.ToUInt32(hash,0)%100<(uint)Bosses[tier].ChancePercent;
    }

    /// <summary>The run key: scenario id and start (scenario ids restart with the process; the record persists).</summary>
    internal static string Key(NativeAxZoneRuns.Run run)=>run.Scenario.ToString(CultureInfo.InvariantCulture)+":"+run.StartedAt.ToString(CultureInfo.InvariantCulture);
    /// <summary>The commander's record of this run, a fresh one when the run changed (relog or another zone).</summary>
    internal static NativeAxZoneRecord Record(NativeCombatLedger ledger,NativeAxZoneRuns.Run run,ulong system)
    {
        var key=Key(run);
        if(ledger.AxZone is {} known&&known.Run==key)return known;
        return ledger.AxZone=new(){Run=key,Scenario=run.Scenario,System=system,Tier=run.Tier,Stage=Scouts,StartedAt=run.StartedAt};
    }

    /// <summary>What one scored kill paid on top of its own bond: the extra credits and how many bonus credits (each a voucher-row quantity).</summary>
    internal readonly record struct Step(long Extra,int Bonuses,bool Scored);

    /// <summary>
    /// A credited AX kill inside the run (after the kill's replay check, so once per uid), or with <paramref name="shipType"/> null the settle step the
    /// channel asks for (no kill of its own: the ally points and a boss end only): adds the points and advances the stages; returns the bonus credits
    /// due. A kill during the completion pause scores nothing; the first kill after <see cref="RestartSeconds"/> starts the next round.
    /// </summary>
    /// <param name="bossLive">The scenario channel sent this round's boss group (<see cref="NativeAxZoneRuns.BossLive"/>): only then can a kill end the boss
    /// stage, so an interceptor left over from stage 2 does not.</param>
    /// <param name="allyTotal">The run's ally points so far, refunds deducted (<see cref="NativeAxZoneRuns.AllyTotal"/>: Thargoid deaths the scenario reports
    /// showed that the commander did not kill). The change since <see cref="NativeAxZoneRecord.AllyApplied"/> (rolled back with the transaction; negative
    /// after a refund) joins the score in stages 1 and 2 (the script scores only below <c>targetScoreB</c>).</param>
    /// <param name="bossDown">The scenario channel saw this round's boss die (whoever killed it) or gave up on it (<see cref="NativeAxZoneRuns.BossDown"/>):
    /// unless this kill is the commander's own boss kill, the round completes at that time first, with the stage 3 bonus only for a seen death.</param>
    /// <param name="bossObject">The boss object the channel saw reported for the group it spawned (<see cref="NativeAxZoneRuns.BossObject"/>): when known, only
    /// a kill with that uid is the boss (at Low the boss type Cyclops is also the stage 2 interceptor); unknown, a kill of the boss type after the group.</param>
    internal static Step Kill(NativeAxZoneRecord record,string? shipType,long value,uint user,long now,bool bossLive=false,int allyTotal=0,
        NativeAxZoneRuns.BossEnd? bossDown=null,ulong uid=0,ulong? bossObject=null,bool mixedWaves=false)
    {
        if(!Tiers.ContainsKey(record.Tier))return default;
        var data=Rules(record.Tier,mixedWaves);
        var single=SingleBoss(record.Tier,mixedWaves);
        long extra=0;var bonuses=0;var changed=false;
        // High deliberately opens with Cyclops escorts of the same type. Until
        // the final group's object is known, type alone cannot identify its leader.
        var ownBoss=shipType is not null&&shipType==record.Boss&&bossLive&&
            (bossObject is {} boss?boss==uid:!(single&&record.Tier=="High"));
        if(record.Stage==BossStage&&bossDown is {} down&&down.Round==record.Round&&!ownBoss)
        {
            // CLIENT: "AX CZ end criteria: Hydra dead" waits for the boss's ObjectDied, not for the commander's kill.
            if(down.Killed)
            {
                extra=checked(extra+data.Stage3Bonus);bonuses++;record.BossKilled=true;
                if(single)record.Score=data.ScoreB;
            }
            record.Stage=Complete;record.CompletedAt=Math.Max(1,Math.Min(now,down.At));changed=true;
        }
        if(record.Stage==Complete)
        {
            if(now-record.CompletedAt<RestartSeconds(record.Tier)||shipType is null)
            {
                if(!changed)return default;
                record.Bonuses=checked(record.Bonuses+extra);record.Version++;
                return new(extra,bonuses,true);
            }
            record.Round++;record.Score=0;record.Stage=Scouts;record.Boss="";record.BossKilled=false;
            record.StageAt=now;record.CompletedAt=0;
        }
        var ally=allyTotal-record.AllyApplied;record.AllyApplied=allyTotal;
        if(ally!=0&&record.Stage is Scouts or Interceptors){record.Score=Math.Clamp(record.Score+ally,0,1_000_000);changed=true;}
        if(shipType is not null)
        {
            if(!single||record.Stage!=BossStage)
                record.Score=Math.Min(1_000_000,record.Score+BattlePoints(record.Tier,Points(shipType),mixedWaves));
            record.Kills++;
            changed=true;
        }
        if(record.Stage==BossStage)
        {
            if(ownBoss)
            {
                extra=checked(extra+value*(BossBondFactor-1)+data.Stage3Bonus);bonuses++;
                if(single)record.Score=data.ScoreB;
                record.Stage=Complete;record.CompletedAt=Math.Max(1,now);record.BossKilled=true;
            }
        }
        else
        {
            if(record.Stage==Scouts&&record.Score>=data.ScoreA)
            {
                extra=checked(extra+data.Stage1Bonus);bonuses++;record.StageAt=now;changed=true;
                record.Stage=single?BossStage:Interceptors;
                if(single)
                {
                    record.Score=data.ScoreA;
                    record.Boss=Leader(record.Tier,mixedWaves).Type;
                    record.BossKilled=false;
                }
            }
            if(record.Stage==Interceptors&&record.Score>=data.ScoreB)
            {
                extra=checked(extra+data.Stage2Bonus);bonuses++;record.StageAt=now;record.BossKilled=false;changed=true;
                if(BossRolls(record.System,record.Tier,user,now,record.Round)){record.Stage=BossStage;record.Boss=Bosses[record.Tier].Type;}
                else{record.Stage=Complete;record.CompletedAt=Math.Max(1,now);}
            }
        }
        if(!changed&&record.AllyApplied==allyTotal&&shipType is null)return default;
        record.Bonuses=checked(record.Bonuses+extra);
        record.Version++;
        return new(extra,bonuses,true);
    }

    /// <summary>Whether the stored run lags what the channel shows (ally points that reach a threshold, or a boss end): the settle transaction is due.</summary>
    internal static bool SettleDue(string tier,int score,string stage,int pendingAlly,bool bossDown,bool mixedWaves=false)
    {
        if(!Tiers.ContainsKey(tier))return false;
        var data=Rules(tier,mixedWaves);
        if(stage==BossStage)return bossDown;
        var next=stage==Scouts?data.ScoreA:stage==Interceptors?data.ScoreB:int.MaxValue;
        return pendingAlly>0&&score+pendingAlly>=next;
    }

    internal static NativeAxZoneRuns.Progress Progress(NativeAxZoneRecord record)=>
        new(record.Scenario,record.Version,record.Tier,record.Round,record.Score,record.Stage,record.Boss,record.BossKilled){AllyApplied=record.AllyApplied};

    /// <summary>One info line per scored kill of a run (owner test readability; no ids): tier, level, round, team, points, score before and after with the
    /// targets, stage before and after, the bonus of this step and the ally points inside the score.</summary>
    internal static void LogScore(NativeAxZoneRecord record,string shipType,int roundBefore,int scoreBefore,string stageBefore,Step step,bool refunded=false,bool mixedWaves=false)
    {
        static string N(long value)=>value.ToString(CultureInfo.InvariantCulture);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","ax-zone.score",
            step.Scored?"AX conflict zone score changed.":"AX conflict zone kill during the round pause: no score.",
            new Dictionary<string,string?>{["tier"]=record.Tier,["level"]=LevelPrefix+record.Tier,["round"]=N(record.Round),["team"]=HumanTeam,
                ["shipType"]=shipType,["points"]=N(record.Round==roundBefore?record.Score-scoreBefore:record.Score),["scoreBefore"]=N(record.Round==roundBefore?scoreBefore:0),["score"]=N(record.Score),
                ["targets"]=Tiers.ContainsKey(record.Tier)?N(Rules(record.Tier,mixedWaves).ScoreA)+"/"+N(Rules(record.Tier,mixedWaves).ScoreB):null,
                ["stageBefore"]=stageBefore,["stage"]=record.Stage,["boss"]=record.Boss.Length==0?null:record.Boss,["bonus"]=N(step.Extra),
                ["allyApplied"]=N(record.AllyApplied),["allyRefund"]=refunded?"true":null});
    }
}

/// <summary>
/// The live AX zone runs of this process, keyed by commander (native user id), like <see cref="NativeGroundZoneRuns"/>: the scenario channel starts a
/// run when it answers an RPC136 <c>Warzone_TG_&lt;Tier&gt;</c> and ends it at the leave; the data services (npc/kill and the settle transaction)
/// score it inside their transaction and publish a read-only snapshot, which the scenario channel turns into RPC150 events. Thread-safe.
/// </summary>
internal sealed class NativeAxZoneRuns(Func<long>? clock=null)
{
    internal static NativeAxZoneRuns Shared{get;}=new();
    internal sealed record Run(ulong Scenario,string Tier,long StartedAt,bool MixedWaves=false);
    /// <summary>The zone as the client should see it; <see cref="Version"/> grows with every scored kill of one run.</summary>
    internal sealed record Progress(ulong Scenario,int Version,string Tier,int Round,int Score,string Stage,string Boss,bool BossKilled)
    {
        /// <summary>The ally points already inside <see cref="Score"/> (<see cref="NativeAxZoneRecord.AllyApplied"/>).</summary>
        internal int AllyApplied{get;init;}
    }
    /// <summary>The boss of a round is down: <see cref="Killed"/> a reported death, else the channel gave up waiting (<see cref="NativeAxZone.BossTimeoutSeconds"/>);
    /// <see cref="At"/> unix seconds.</summary>
    internal readonly record struct BossEnd(int Round,bool Killed,long At);
    /// <summary>The most ally-counted objects a run remembers for the own-kill reconciliation (oldest dropped first).</summary>
    internal const int MaximumAllyObjects=512;

    private sealed class State(Run run)
    {
        internal readonly Run Run=run;
        internal Progress? Progress;
        /// <summary>The round whose boss group the channel sent (-1: none), the boss object it spawned (0: not reported yet) and its round.</summary>
        internal int BossRound=-1,BossObjectRound=-1;
        internal ulong BossObject;
        /// <summary>Ally points counted and refunded (an npc/kill arrived for an object already counted as an ally kill).</summary>
        internal int Ally,Refunded;
        internal BossEnd? Down;
        /// <summary>Ally-counted objects (points and round) and the uids the commander's own npc/kill took (both bounded, oldest out first).</summary>
        internal readonly Dictionary<ulong,(int Points,int Round)> AllyObjects=[];
        internal readonly Queue<ulong> AllyOrder=new();
        internal readonly HashSet<ulong> OwnKills=[];
        internal readonly Queue<ulong> OwnOrder=new();
    }
    private readonly Func<long> clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private readonly Dictionary<uint,State> runs=[];
    /// <summary>Per commander: the data host's settle transaction (<see cref="RegisterSettler"/>) and whether one is in flight.</summary>
    private readonly Dictionary<uint,Func<Task>> settlers=[];
    private readonly HashSet<uint> settling=[];
    private readonly Lock gate=new();

    internal Run Start(uint user,ulong scenario,string tier,bool mixedWaves=false)
    {
        var run=new Run(scenario,tier,clock(),mixedWaves);
        lock(gate)
        {
            if(runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario)return known.Run;
            runs[user]=new(run);
        }
        return run;
    }
    private State? Find(uint user,ulong scenario)=>runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario?known:null;
    internal void End(uint user,ulong scenario){lock(gate){if(Find(user,scenario) is not null)runs.Remove(user);}}
    internal void EndAll(uint user){lock(gate){runs.Remove(user);}}
    internal Run? Current(uint user){lock(gate){return runs.TryGetValue(user,out var known)?known.Run:null;}}
    internal void Publish(uint user,Progress progress)
    {
        lock(gate)
        {
            if(Find(user,progress.Scenario) is not {} known)return;
            if(known.Progress is {} old&&old.Version>=progress.Version)return;
            known.Progress=progress;
        }
    }
    internal Progress? Read(uint user,ulong scenario){lock(gate){return Find(user,scenario)?.Progress;}}
    /// <summary>The scenario channel sent the boss group of this round (called when its reply group commits).</summary>
    internal void MarkBoss(uint user,ulong scenario,int round){lock(gate){if(Find(user,scenario) is {} known)known.BossRound=Math.Max(known.BossRound,round);}}
    /// <summary>Whether this round's boss group went out (the data services accept the boss kill only then).</summary>
    internal bool BossLive(uint user,ulong scenario,int round){lock(gate){return Find(user,scenario)?.BossRound==round;}}
    /// <summary>The object the client reported for this round's boss group (bag Ids 2 = the group event's message), learnt by the channel.</summary>
    internal void MarkBossObject(uint user,ulong scenario,int round,ulong id)
    {
        if(id==0)return;
        lock(gate){if(Find(user,scenario) is {} known&&known.BossObjectRound<=round){known.BossObject=id;known.BossObjectRound=round;}}
    }
    /// <summary>This round's boss object, or null while the channel has not seen it reported.</summary>
    internal ulong? BossObject(uint user,ulong scenario,int round){lock(gate){return Find(user,scenario) is {} known&&known.BossObjectRound==round&&known.BossObject!=0?known.BossObject:null;}}

    /// <summary>The scenario channel counted Thargoid deaths the commander did not kill (called when its reply group commits); each object once, bounded.</summary>
    /// <summary>The scenario channel counted Thargoid deaths the commander did not kill in <paramref name="round"/> (called when its reply group commits); each
    /// object once, bounded. An object the commander's npc/kill already took (<see cref="TakeOwnKill"/>, same gate) is skipped: the check and the count
    /// are atomic. Returns the points added.</summary>
    internal int AddAlly(uint user,ulong scenario,IReadOnlyList<(ulong Object,int Points)> deaths,int round=0)
    {
        var added=0;
        lock(gate)
        {
            if(Find(user,scenario) is not {} known)return 0;
            foreach(var (id,points) in deaths)
            {
                if(points<=0||known.AllyObjects.ContainsKey(id)||known.OwnKills.Contains(id))continue;
                known.Ally=Math.Min(1_000_000,known.Ally+points);added+=points;
                known.AllyObjects[id]=(points,round);known.AllyOrder.Enqueue(id);
                while(known.AllyOrder.Count>MaximumAllyObjects)known.AllyObjects.Remove(known.AllyOrder.Dequeue());
            }
        }
        return added;
    }
    /// <summary>
    /// The commander's npc/kill of <paramref name="uid"/>: marks it as an own kill (a later ally count of the same object is skipped) and returns the ally
    /// points an earlier count gave it in this <paramref name="round"/> (0: none, or counted in an earlier round: no refund across rounds).
    /// </summary>
    internal int TakeOwnKill(uint user,ulong scenario,ulong uid,int round)
    {
        lock(gate)
        {
            if(Find(user,scenario) is not {} known)return 0;
            if(known.OwnKills.Add(uid)){known.OwnOrder.Enqueue(uid);while(known.OwnOrder.Count>MaximumAllyObjects)known.OwnKills.Remove(known.OwnOrder.Dequeue());}
            return known.AllyObjects.TryGetValue(uid,out var counted)&&counted.Round==round?counted.Points:0;
        }
    }
    /// <summary>Whether the commander's npc/kill already took this uid (<see cref="TakeOwnKill"/>).</summary>
    internal bool IsOwnKill(uint user,ulong scenario,ulong uid){lock(gate){return Find(user,scenario)?.OwnKills.Contains(uid)==true;}}
    /// <summary>The ally points of an object counted in <paramref name="round"/> (0: none).</summary>
    internal int AllyPoints(uint user,ulong scenario,ulong id,int round=0)
    {
        lock(gate){return Find(user,scenario) is {} known&&known.AllyObjects.TryGetValue(id,out var counted)&&counted.Round==round?counted.Points:0;}
    }
    /// <summary>The own kill of an object ally-counted in the same round committed: its points leave the ally total (the reconciliation), once.</summary>
    internal void Refund(uint user,ulong scenario,ulong id,int round=0)
    {
        lock(gate)
        {
            if(Find(user,scenario) is not {} known||!known.AllyObjects.TryGetValue(id,out var counted)||counted.Round!=round)return;
            known.AllyObjects.Remove(id);
            known.Ally=Math.Max(0,known.Ally-counted.Points);known.Refunded=Math.Min(1_000_000,known.Refunded+counted.Points);
        }
    }
    /// <summary>The run's ally points so far, refunds deducted (0: none or no run).</summary>
    internal int AllyTotal(uint user,ulong scenario){lock(gate){return Find(user,scenario)?.Ally??0;}}
    /// <summary>The run's refunded ally points (the channel deducts them from what it counted).</summary>
    internal int AllyRefunded(uint user,ulong scenario){lock(gate){return Find(user,scenario)?.Refunded??0;}}

    /// <summary>The scenario channel saw the boss of this round die, or gave up on it (called when its reply group commits). The first mark of a round stays.</summary>
    internal void MarkBossDown(uint user,ulong scenario,int round,bool killed)
    {
        var at=clock();
        lock(gate){if(Find(user,scenario) is {} known&&(known.Down is not {} d||d.Round<round))known.Down=new(round,killed,at);}
    }
    /// <summary>This round's boss end, or null.</summary>
    internal BossEnd? BossDown(uint user,ulong scenario,int round){lock(gate){return Find(user,scenario)?.Down is {} d&&d.Round==round?d:null;}}

    /// <summary>The data host's settle transaction of a commander (<c>OfflineGameData.SettleAxZoneAsync</c>): it applies the ally points and a boss end to the
    /// stored run (stage changes and bonuses) without waiting for the commander's next kill. Returns the unregistration.</summary>
    internal IDisposable RegisterSettler(uint user,Func<Task> settle)
    {
        lock(gate)settlers[user]=settle;
        return new Unregister(()=>{lock(gate){if(settlers.TryGetValue(user,out var known)&&known==settle)settlers.Remove(user);}});
    }
    private sealed class Unregister(Action action):IDisposable{private int done;public void Dispose(){if(Interlocked.Exchange(ref done,1)==0)action();}}
    /// <summary>Asks the commander's settle transaction to run (in the background, at most one at a time; false: no host registered or one in flight).
    /// The returned task completes when it has run (tests await it).</summary>
    internal Task? RequestSettle(uint user)
    {
        Func<Task>? settle;
        lock(gate)
        {
            if(!settlers.TryGetValue(user,out settle)||!settling.Add(user))return null;
        }
        return Task.Run(async()=>
        {
            try{await settle().ConfigureAwait(false);}
            // The data host went away meanwhile (session end, shutdown): nothing to settle.
            catch(ObjectDisposedException){}
            catch(Exception error)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","ax-zone.settle.failed","AX conflict zone settle transaction failed.",exception:error);
            }
            finally{lock(gate)settling.Remove(user);}
        });
    }
}

/// <summary>A commander's latest AX conflict zone run (NativeCombatLedger.AxZone); null in older state. Replaced when a new run starts.</summary>
public sealed class NativeAxZoneRecord
{
    /// <summary>The run key "scenario:start" (<see cref="NativeAxZone.Key"/>).</summary>
    public string Run{get;set;}="";
    public ulong Scenario{get;set;}
    public ulong System{get;set;}
    public string Tier{get;set;}="Low";
    public long StartedAt{get;set;}
    /// <summary>Rounds completed and restarted (0 = the first round).</summary>
    public int Round{get;set;}
    public int Score{get;set;}
    public int Kills{get;set;}
    /// <summary>The run's ally points already added to <see cref="Score"/> (<see cref="NativeAxZoneRuns.AllyTotal"/>).</summary>
    public int AllyApplied{get;set;}
    /// <summary>scouts, interceptors, boss or complete (<see cref="NativeAxZone"/> constants).</summary>
    public string Stage{get;set;}="scouts";
    /// <summary>The boss ship type of this round ("" = none rolled).</summary>
    public string Boss{get;set;}="";
    public bool BossKilled{get;set;}
    /// <summary>When the current stage began, and when the round completed (0: not completed), unix seconds.</summary>
    public long StageAt{get;set;}
    public long CompletedAt{get;set;}
    /// <summary>Stage bonuses and boss extras credited in this run (diagnostics).</summary>
    public long Bonuses{get;set;}
    public int Version{get;set;}
}
