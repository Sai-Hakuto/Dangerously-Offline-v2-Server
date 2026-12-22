using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The live ground conflict-zone runs of this process, keyed by commander (native user id): the scenario channel (<see cref="LocalScenarioAuthority"/>,
/// replication thread) starts a run when it answers RPC136 <c>Warzone_Settlement</c> and ends it when the client leaves (RPC139); the data services
/// (npc/kill, commander/death, the dropship booking; request threads) decide the run's progress inside their StateStore transaction
/// (<see cref="NativeGroundZone"/>) and publish a read-only snapshot here, which the scenario channel turns into RPC150 batches. A snapshot is
/// display state only: the persisted <see cref="NativeGroundZoneRecord"/> is the source of truth (bonds, outcome). Thread-safe.
/// </summary>
internal sealed class NativeGroundZoneRuns(Func<long>? clock=null)
{
    /// <summary>The process-wide registry (the replication sessions and data services of one offline runtime share it).</summary>
    internal static NativeGroundZoneRuns Shared{get;}=new();
    /// <summary>One run: the RPC148 scenario id, the two faction ids of the RPC136 request (C, D: the zone's pair) and its start (unix seconds).</summary>
    internal sealed record Run(ulong Scenario,ulong FactionC,ulong FactionD,long StartedAt)
    {
        internal int InitialPool{get;init;}=NativeGroundZone.Pool;
        /// <summary>The commander's enlisted side as the client reported it (RPC138 root bag Ids 26/27), C or D; 0 until known.</summary>
        internal ulong Side{get;init;}
    }
    /// <summary>
    /// The battle as the client reports it (the scenario channel counts RPC138 reports, <see cref="NativeGroundZone"/> scores them): humanoid deaths
    /// of each side and control points each side captured, from the commander's side; and whether a side with a spent pool has nobody left in the
    /// reports (the channel's last-stand count reached 0; sticky).
    /// </summary>
    internal sealed record Field(int EnemyDeaths,int PlayerDeaths,int PlayerCaptures,int EnemyCaptures,bool EnemyEliminated=false,bool PlayerEliminated=false)
    {
        internal static readonly Field Empty=new(0,0,0,0);
        internal bool IsEmpty=>this==Empty;
        internal Field Add(Field other)=>new(EnemyDeaths+other.EnemyDeaths,PlayerDeaths+other.PlayerDeaths,PlayerCaptures+other.PlayerCaptures,EnemyCaptures+other.EnemyCaptures,
            EnemyEliminated||other.EnemyEliminated,PlayerEliminated||other.PlayerEliminated);
    }
    /// <summary>The zone's state as the client should see it. <see cref="Version"/> grows with every published change of one run. The pools
    /// fall below 0 after they are spent (EVIDENCE: the official k84 kept counting deaths after pool 0).</summary>
    internal sealed record Progress(ulong Scenario,int Version,ulong PlayerFaction,ulong EnemyFaction,int PlayerPool,int EnemyPool,
        int Bonds,string Outcome,long VictoryBond)
    {
        internal int InitialPool{get;init;}=NativeGroundZone.Pool;
    }
    private readonly Func<long> clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private readonly Dictionary<uint,(Run Run,Progress? Progress)> runs=[];
    private readonly Dictionary<uint,Field> fields=[];
    private readonly Dictionary<uint,Func<Task>> settlers=[];
    private readonly HashSet<uint> settling=[];
    private readonly HashSet<uint> again=[];
    private readonly Dictionary<uint,ulong> leaving=[];
    private readonly Lock gate=new();

    internal Run Start(uint user,ulong scenario,ulong factionC,ulong factionD,int initialPool=NativeGroundZone.Pool)
    {
        var run=new Run(scenario,factionC,factionD,clock()){InitialPool=initialPool};
        lock(gate)
        {
            // A repeated start of the same scenario keeps its progress; a new scenario (relog, another zone) replaces the run.
            if(runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario)return known.Run;
            runs[user]=(run,null);fields.Remove(user);leaving.Remove(user);
        }
        return run;
    }
    internal void End(uint user,ulong scenario){lock(gate){if(runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario){runs.Remove(user);fields.Remove(user);leaving.Remove(user);}}}
    /// <summary>Ends the commander's run whatever its scenario (a commander/login: the previous session's scenarios are gone). POLICY.</summary>
    internal void EndAll(uint user){lock(gate){runs.Remove(user);fields.Remove(user);leaving.Remove(user);}}
    /// <summary>
    /// The commander leaves the zone (RPC139, or the session closes): the run ends. An elimination the channel already counted whose end the data
    /// side has not decided yet is settled first (the run ends when that settle has run): OWNER DECISION 2026-12-04, the win (and its bond) is
    /// paid as in the original even when the commander leaves before the settle ran. Returns that settle (tests), null when the run ended at once.
    /// </summary>
    internal Task? Leave(uint user,ulong scenario)
    {
        lock(gate)
        {
            if(!runs.TryGetValue(user,out var known)||known.Run.Scenario!=scenario)return null;
            var field=fields.GetValueOrDefault(user,Field.Empty);
            if(!(field.EnemyEliminated||field.PlayerEliminated)||known.Progress is {Outcome.Length:>0}||!settlers.ContainsKey(user))
            {runs.Remove(user);fields.Remove(user);leaving.Remove(user);return null;}
            leaving[user]=scenario;
        }
        return RequestSettle(user)??Task.CompletedTask;
    }
    /// <summary>Records the commander's reported side of the live run (C or D of its request; anything else is ignored).</summary>
    internal void SetSide(uint user,ulong scenario,ulong side)
    {
        lock(gate)
        {
            if(runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario&&(side==known.Run.FactionC||side==known.Run.FactionD))
                runs[user]=(known.Run with{Side=side},known.Progress);
        }
    }
    /// <summary>Adds the channel's newly counted deaths and captures of the live run; returns the run's totals (null: not the live run).</summary>
    internal Field? Observe(uint user,ulong scenario,Field added)
    {
        lock(gate)
        {
            if(!runs.TryGetValue(user,out var known)||known.Run.Scenario!=scenario)return null;
            var total=fields.GetValueOrDefault(user,Field.Empty).Add(added);
            fields[user]=total;return total;
        }
    }
    /// <summary>The live run's counted battle (empty before the first report counted anything; null: not the live run).</summary>
    internal Field? Tally(uint user,ulong scenario){lock(gate){return runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario?fields.GetValueOrDefault(user,Field.Empty):null;}}

    /// <summary>The data host's settle transaction of a commander (<c>OfflineGameData.SettleGroundZoneAsync</c>): it scores the counted battle
    /// into the stored run (objective bonds, the end) without waiting for the commander's next request. Returns the unregistration.</summary>
    internal IDisposable RegisterSettler(uint user,Func<Task> settle)
    {
        lock(gate)settlers[user]=settle;
        return new Unregister(()=>{lock(gate){if(settlers.TryGetValue(user,out var known)&&known==settle)settlers.Remove(user);}});
    }
    private sealed class Unregister(Action action):IDisposable{private int done;public void Dispose(){if(Interlocked.Exchange(ref done,1)==0)action();}}
    /// <summary>Asks the commander's settle transaction to run in the background (at most one at a time; null: no host registered or one in
    /// flight, the next count asks again). The task completes when it has run (tests await it).</summary>
    internal Task? RequestSettle(uint user)
    {
        Func<Task>? settle;
        lock(gate)
        {
            if(!settlers.TryGetValue(user,out settle))return null;
            // A count during a running settle asks it to run once more (nothing counted is left waiting for the next report).
            if(!settling.Add(user)){again.Add(user);return null;}
        }
        return Task.Run(async()=>
        {
            while(true)
            {
                try{await settle().ConfigureAwait(false);}
                catch(ObjectDisposedException){}
                catch(Exception error)
                {
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","ground-zone.settle.failed","Ground conflict zone settle transaction failed.",exception:error);
                }
                // One critical section decides the exit and releases the slot, so a request in between is never lost.
                lock(gate)
                {
                    if(again.Remove(user))continue;
                    settling.Remove(user);
                    // A run left with an undecided elimination (Leave) ends once its settle has run.
                    if(leaving.Remove(user,out var left)&&runs.TryGetValue(user,out var known)&&known.Run.Scenario==left){runs.Remove(user);fields.Remove(user);}
                    return;
                }
            }
        });
    }
    /// <summary>True while a requested settle of the commander is queued or running, a repeat asked for meanwhile included (tests wait for false).</summary>
    internal bool Settling(uint user){lock(gate)return settling.Contains(user);}
    internal Run? Current(uint user){lock(gate){return runs.TryGetValue(user,out var known)?known.Run:null;}}
    internal void Publish(uint user,Progress progress)
    {
        lock(gate)
        {
            if(!runs.TryGetValue(user,out var known)||known.Run.Scenario!=progress.Scenario)return;
            if(known.Progress is {} old&&old.Version>=progress.Version)return;
            runs[user]=(known.Run,progress);
        }
    }
    internal Progress? Read(uint user,ulong scenario){lock(gate){return runs.TryGetValue(user,out var known)&&known.Run.Scenario==scenario?known.Progress:null;}}
}

/// <summary>A commander's latest ground conflict-zone run (NativeCombatLedger.GroundZone); null in older state. Replaced when a new run starts.</summary>
public sealed class NativeGroundZoneRecord
{
    /// <summary>Only nonstandard starts persist a pool. An older run always uses the original 1000.</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? InitialPool{get;set;}
    /// <summary>The run key "scenario:start" (<see cref="NativeGroundZone.Key"/>): scenario ids restart with the process, the start time makes it unique.</summary>
    public string Run{get;set;}="";
    /// <summary>The RPC148 scenario id of the run.</summary>
    public ulong Scenario{get;set;}
    public ulong System{get;set;}
    /// <summary>The battlesite settlement's market id.</summary>
    public ulong Market{get;set;}
    public string Tier{get;set;}="Low";
    /// <summary>The commander's side (the awarding faction of the zone's bonds); 0 until the first kill names the enemy.</summary>
    public ulong PlayerFaction{get;set;}
    public ulong EnemyFaction{get;set;}
    public long StartedAt{get;set;}
    public int Kills{get;set;}
    public int Deaths{get;set;}
    /// <summary>Objective bonds paid (<see cref="NativeGroundZone.ObjectiveBond"/> each, one per control point the commander's side captured).</summary>
    public int Bonds{get;set;}
    /// <summary>The counted battle (<see cref="NativeGroundZoneRuns.Field"/>) as last scored: humanoid deaths of each side, captures by each side.</summary>
    public int EnemyDeaths{get;set;}
    public int PlayerDeaths{get;set;}
    public int PlayerCaptures{get;set;}
    public int EnemyCaptures{get;set;}
    /// <summary>The channel reported that the side, its pool spent, has nobody left (the last stand is over; <see cref="NativeGroundZoneRuns.Field"/>).</summary>
    public bool EnemyEliminated{get;set;}
    public bool PlayerEliminated{get;set;}
    public int Version{get;set;}
    /// <summary>"" while the zone runs, else "won" or "lost" from the commander's side.</summary>
    public string Outcome{get;set;}="";
    public long EndedAt{get;set;}
    /// <summary>The ended run's settlement capture point and capture reward were applied (ONF-20, NativeSettlementCapture): once per run, in the
    /// transaction that first saw the end. False while the run lasts and in older state.</summary>
    public bool Settled{get;set;}
}

/// <summary>
/// Progress, rewards and end of a ground conflict zone (<c>Warzone_Settlement</c>). Shapes and labels: GROUND-CONFLICT-ZONES.md "Battle".
/// <para>EVIDENCE (one official win, Low tier, 2026-10-31, private capture full-20261031-083058): each team starts with 1000 reinforcements; the
/// enemy pool reached 0 after 24 of the commander's 31 kills (566.9 s). In that tick the official server sent k27 TeamLeader_NoEnemyReinforcements,
/// k18 "Jump Now" to the four dogfighter ships (both teams; repeated every second until each jumped, 182 in all), the four last-stand Counter
/// objectives and a k84 whose byte list 13 (each team's spawn state) turned the enemy's slot from 1 to 2: the enemy got no more reinforcements.
/// The last stand counted the enemy's live humanoids 10 → 0 (k27 TeamLeader_LastEnemyRemaining at 1); 0.85 s after the report of the last enemy
/// death came the win (675.3 s): k87, k27 TeamLeader_BattleWon, k6 Success, k15, k84 with the victor (Strings 45 = TeamB, Bytes 40 = 1) and both
/// spawn slots 2, the victory bond battlesiteRewards.Low.combatBond (120000, qty +1) 1 s later, and 3 s later k27 BattleWonReward, k95, k24
/// BattleEnded, k99; the client then retreated by itself. 15 objective bonds of 3000 (qty +1 each, the kill bonds' row) were paid, each for a control
/// point our side captured. No defeat was captured.</para>
/// <para>CLIENT (the official Lua in client 334925, OnFootConflictZoneCore / OnFootConflictZoneCoroutines): a team whose enemy's pool is spent stops
/// the enemy's spawns and moves to phase two; it wins when the enemy team's member count (its live humanoids) reaches 0; the winner's spawns stop
/// too, and the Success / Failure messages, the bond and the end follow (EndBattle). Defeat is the same seen from the losing team.</para>
/// <para>EVIDENCE (the official run's RPC138 reports, replayed against its 89 k84 pool updates): a side's pool falls by <see cref="DeathLoss"/>
/// per death of one of its humanoids (root report state k42 naming the object, whose own k0 state names a killer) and by <see cref="CaptureLoss"/>
/// per control point the other side captures (root state k22, Strings 8 = the capturing team). The enemy pool matched every update; the
/// friendly pool all but two deaths that had no killer state (not counted here either).</para>
/// <para>Rules: the scenario channel counts the reports (<see cref="NativeGroundZoneRuns.Field"/>), the data transactions score them here
/// (a kill, a death, the dropship booking, or the channel's settle request). One objective bond per capture of the commander's side while the zone
/// runs. OWNER DECISION 2026-12-04 (replaces the 2026-11-28 "no last stand" rule, which ended the zone at pool 0 and left the client spawning
/// enemies with no banner): the official end. Won when the enemy pool is spent and the channel then reports no live enemy humanoid
/// (<see cref="NativeGroundZoneRuns.Field.EnemyEliminated"/>): the victory bond is paid at that moment, not at pool 0. INFERENCE (no defeat
/// captured, the Lua mirrored): lost when our pool is spent and none of our humanoids is left (no victory bond; the bonds already earned stay).
/// The commander's kills pay their kill bonds and count only as the reported deaths.</para>
/// </summary>
internal static class NativeGroundZone
{
    internal const string Scenario="Warzone_Settlement";
    internal const int Pool=1000,Teams=12,DeathLoss=5,CaptureLoss=50;
    /// <summary>The official run's counts, for the earning census only: the commander's kills by the pool's end and by the win, the objective bonds paid.</summary>
    internal const int KillsToExhaust=24,ObjectiveBonds=15,KillsToWin=31;
    internal const long ObjectiveBond=3000;
    internal const string Won="won",Lost="lost";
    /// <summary>EVIDENCE shape: an empty element, no XML header (35-byte RPC0 argument, 31 text bytes); sent after every bond credit.</summary>
    internal const string VoucherUpdate="<voucherUpdate></voucherUpdate>";

    internal static int EnemyPool(NativeGroundZoneRecord record)=>Spent(record.InitialPool??Pool,record.EnemyDeaths,record.PlayerCaptures);
    internal static int PlayerPool(NativeGroundZoneRecord record)=>Spent(record.InitialPool??Pool,record.PlayerDeaths,record.EnemyCaptures);
    /// <summary>EVIDENCE: the pool keeps falling after it is spent (official k84: -5 .. -50 through the last stand).</summary>
    private static int Spent(int initial,int deaths,int captures)=>(int)Math.Clamp(initial-(long)DeathLoss*deaths-(long)CaptureLoss*captures,int.MinValue/2,initial);
    /// <summary>The enemy's pool is spent and the channel reported none of its humanoids left: won.</summary>
    internal static bool EnemyBeaten(NativeGroundZoneRecord record)=>EnemyPool(record)<=0&&record.EnemyEliminated;
    internal static bool PlayerBeaten(NativeGroundZoneRecord record)=>PlayerPool(record)<=0&&record.PlayerEliminated;

    /// <summary>The live run and battlesite the commander stands at, or null (no run, not on foot at a battlesite of the current system).</summary>
    internal static (NativeGroundZoneRuns.Run Run,FactionConflicts.Battlesite Site)? Locate(AccountState account,NativeCommanderSave save,NativeGroundZoneRuns zones,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? battlesites)
    {
        if(battlesites is null||zones.Current(account.NativeUserId) is not {} run||save.OnFoot?.MarketId is not {} market)return null;
        var site=battlesites(save.Profile.CurrentSystem).FirstOrDefault(value=>value.Market==market);
        return site.Market==market&&market!=0?(run,site):null;
    }

    /// <summary>The run key: the scenario id and the run's start (scenario ids repeat after a restart; the record persists).</summary>
    internal static string Key(NativeGroundZoneRuns.Run run)=>run.Scenario.ToString(CultureInfo.InvariantCulture)+":"+run.StartedAt.ToString(CultureInfo.InvariantCulture);
    /// <summary>The commander's record of this run, a fresh one when the run changed (relog or another zone: POLICY reset).</summary>
    internal static NativeGroundZoneRecord Record(NativeCombatLedger ledger,NativeGroundZoneRuns.Run run,FactionConflicts.Battlesite site,ulong system)
    {
        var key=Key(run);
        if(ledger.GroundZone is {} known&&known.Run==key){Sides(known,run);return known;}
        var record=ledger.GroundZone=new(){Run=key,Scenario=run.Scenario,System=system,Market=site.Market,Tier=site.Tier,StartedAt=run.StartedAt};
        if(run.InitialPool!=Pool)record.InitialPool=run.InitialPool;
        Sides(record,run);return record;
    }
    /// <summary>Names the record's sides from the run's reported side when no kill has named them yet.</summary>
    internal static void Sides(NativeGroundZoneRecord record,NativeGroundZoneRuns.Run run)
    {
        if(record.PlayerFaction!=0||run.Side==0)return;
        record.PlayerFaction=run.Side;record.EnemyFaction=run.Side==run.FactionC?run.FactionD:run.FactionC;
    }

    /// <summary>Whether the running zone has anything to score: counts in <paramref name="field"/> the record has not taken, or bonds or a win a
    /// scoring without a bond row (a death) could not pay.</summary>
    internal static bool Due(NativeGroundZoneRecord record,NativeGroundZoneRuns.Field? field)=>record.Outcome.Length==0&&(record.Bonds<record.PlayerCaptures||EnemyBeaten(record)
        ||PlayerBeaten(record)||field is {} f&&(f.EnemyDeaths>record.EnemyDeaths||f.PlayerDeaths>record.PlayerDeaths||f.PlayerCaptures>record.PlayerCaptures
        ||f.EnemyCaptures>record.EnemyCaptures||f.EnemyEliminated&&!record.EnemyEliminated||f.PlayerEliminated&&!record.PlayerEliminated));

    /// <summary>
    /// Scores the counted battle: takes the newer counts, pays one objective bond per new capture of the commander's side and, when the enemy is
    /// beaten (pool spent, nobody left), the victory bond into <paramref name="row"/> (the commander's side's bond row) and ends the zone won; our
    /// side beaten ends it lost.
    /// Without a row nothing is paid and no win is decided (the next scoring with a row does). Returns the bond credits made.
    /// </summary>
    internal static int Score(NativeGroundZoneRecord record,NativeGroundZoneRuns.Field? field,NativeVoucher? row,long now,long maximumCredits,long maximumQuantity)
    {
        if(record.Outcome.Length!=0)return 0;
        var changed=false;
        if(field is {} f)
        {
            if(f.EnemyDeaths>record.EnemyDeaths){record.EnemyDeaths=f.EnemyDeaths;changed=true;}
            if(f.PlayerDeaths>record.PlayerDeaths){record.PlayerDeaths=f.PlayerDeaths;changed=true;}
            if(f.PlayerCaptures>record.PlayerCaptures){record.PlayerCaptures=f.PlayerCaptures;changed=true;}
            if(f.EnemyCaptures>record.EnemyCaptures){record.EnemyCaptures=f.EnemyCaptures;changed=true;}
            // An elimination counts only once the side's pool is spent (the channel reports it only then; a stale flag never ends a running pool).
            if(f.EnemyEliminated&&!record.EnemyEliminated&&EnemyPool(record)<=0){record.EnemyEliminated=true;changed=true;}
            if(f.PlayerEliminated&&!record.PlayerEliminated&&PlayerPool(record)<=0){record.PlayerEliminated=true;changed=true;}
        }
        var credits=0;
        // POLICY: a credit that would take the bond row past its bound is skipped with a warning; the bond or the win it pays is still decided
        // (a refused transaction would leave the end undecided and the channel asking again forever).
        void Credit(long value,string what)
        {
            if(row!.Value>maximumCredits-value||row.Quantity>=maximumQuantity)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","ground-zone.bond.over-limit",
                    "Ground conflict zone bond skipped: the bond voucher is at its bound.",new Dictionary<string,string?>{["what"]=what,["run"]=record.Run,
                    ["value"]=row.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),["quantity"]=row.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                return;
            }
            row.Value+=value;row.Quantity++;credits++;
        }
        if(row is not null)
        {
            while(record.Bonds<record.PlayerCaptures){Credit(ObjectiveBond,"objective");record.Bonds++;changed=true;}
            if(EnemyBeaten(record)){Credit(FactionConflicts.CombatBond(record.Tier),"victory");End(record,Won,now);changed=true;}
        }
        // A scoring without a bond row (a death) cannot pay a win; the win then waits for the next scoring with a row and is never turned into a loss.
        if(record.Outcome.Length==0&&PlayerBeaten(record)&&!EnemyBeaten(record)){End(record,Lost,now);changed=true;}
        if(changed)record.Version++;
        return credits;
    }

    /// <summary>
    /// A credited on-foot zone kill (after the kill's replay check, so once per uid): counts it, names the sides when unknown, scores the counted
    /// battle into <paramref name="row"/> (the kill bond's row) and returns how many bond credits were made (kill included) for the voucherUpdate
    /// pushes. The kill itself moves no pool: it is one of the reported deaths. Nothing changes after the zone ended.
    /// </summary>
    internal static int Kill(NativeGroundZoneRecord record,NativeVoucher row,ulong issuer,ulong victim,long now,long maximumCredits,long maximumQuantity,
        NativeGroundZoneRuns.Field? field=null)
    {
        if(record.Outcome.Length!=0)return 1;
        if(record.PlayerFaction==0){record.PlayerFaction=issuer;record.EnemyFaction=victim;}
        record.Kills++;record.Version++;
        // A kill of the commander's own side (another faction than the record's) pays its bond but scores nothing.
        if(issuer!=record.PlayerFaction)return 1;
        return 1+Score(record,field,row,now,maximumCredits,maximumQuantity);
    }

    /// <summary>A commander death in the zone: counted (the pool falls by the reported death, <see cref="Score"/>); a spent own pool loses the zone.</summary>
    internal static void Death(NativeGroundZoneRecord record,long now,NativeGroundZoneRuns.Field? field=null)
    {
        if(record.Outcome.Length!=0)return;
        record.Deaths++;record.Version++;
        Score(record,field,null,now,long.MaxValue,long.MaxValue);
    }
    private static void End(NativeGroundZoneRecord record,string outcome,long now){record.Outcome=outcome;record.EndedAt=Math.Max(1,now);}

    internal static NativeGroundZoneRuns.Progress Progress(NativeGroundZoneRecord record,long now)=>new(
        record.Scenario,record.Version,record.PlayerFaction,record.EnemyFaction,PlayerPool(record),EnemyPool(record),
        record.Bonds,record.Outcome,FactionConflicts.CombatBond(record.Tier)){InitialPool=record.InitialPool??Pool};

    internal const string EndedKind=WorldEventKinds.GroundZoneEnded;
    /// <summary>
    /// The world event of an ended zone run (once per run: the id is the run key). Kind <see cref="EndedKind"/>; payload outcome (won|lost from the
    /// commander's side), winner, loser and side (faction ids), market (the settlement), tier, time (unix seconds); factions = the winner's and
    /// loser's names when known. No story template yet: a follow-up counts wins per settlement (owner design).
    /// </summary>
    internal static WorldEvent? Ended(NativeGroundZoneRecord? record,Func<ulong,ulong,string?>? factionName=null)
    {
        if(record is not {Outcome.Length:>0}||record.PlayerFaction==0)return null;
        var winner=record.Outcome==Won?record.PlayerFaction:record.EnemyFaction;var loser=record.Outcome==Won?record.EnemyFaction:record.PlayerFaction;
        static string Id(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
        var names=new[]{winner,loser}.Select(id=>factionName?.Invoke(record.System,id)).Where(name=>!string.IsNullOrEmpty(name)).Select(name=>name!).ToArray();
        return new("ground.zone.ended:"+record.Run,record.EndedAt,EndedKind,record.System,names,[],"",new Dictionary<string,string>
        {
            ["outcome"]=record.Outcome,["winner"]=Id(winner),["loser"]=Id(loser),["side"]=Id(record.PlayerFaction),["market"]=Id(record.Market),
            ["tier"]=record.Tier,["time"]=record.EndedAt.ToString(CultureInfo.InvariantCulture),
        });
    }
}
