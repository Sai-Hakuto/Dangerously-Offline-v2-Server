using System.Collections.Immutable;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The RPC145 encounter ME_Defence_Cargo of the on-foot defence jobs (80027 and its canister variants): defend a cargo sled at the settlement against raider
/// dropship waves (docs/ENCOUNTER-TEMPLATES.md "ME_Defence_Cargo"). Built from game constants only; every id comes from the request or the client's reports.
/// <para>EVIDENCE, two sources:</para>
/// <list type="bullet">
/// <item>The official script itself: client build 334925 ships the server's Lua bytecode (STATIC blob 7656e754..., chunk
/// <c>MissionEncounters/Defence/ME_Defence_Cargo.lua</c>, read with testing_tools/client-data/lua53dis.py). Functions cited as main/n (source line):
/// ScenarioMain main/0 (26-414), TeamManagement main/1 (416), DefenceMissionProgression main/2 (499), DefenceMissionFinale main/3 (578), EstablishNumberOfWaves
/// main/4 (659), TrackOnFootTeamCounts main/5 (683), ProtectObjectiveStatus main/7 (859), SetAIAttackBehaviour main/8 (879), SpawnCargo main/13 (959),
/// PerCommanderCoroutine main/14 (1016), the backup timers main/19 (1254) and main/20 (1267), ActivateRaidersCoroutine main/24 (1329), DeactivateRaidersCoroutine
/// main/25 (1387), ActivateRaiders_LastWaveExtras_Coroutine main/26 (1420).</item>
/// <item>One official run (private capture 2026-10-31, the only ME_Defence_Cargo in 59 captures; the cargo was destroyed, so it is a failure run). It fixes the
/// wire shape of each script call: Action_SendGameEvent k16 {Strings 11, Ids 5, 15 counter} (with the mission: Ids 11 too, no Ids 1); SmartDespawn k145
/// {5, 15, 21 NPC}; SetVesselTeam k12 {Strings 8 team, Ids 5, 8 NPC, 15}; SetSkimmersTeam k14 and SetTurretsTeam k13 {Strings 8, Ids 5, 15}; AddCrimeScanExclusion
/// k117 and RemoveCrimeScanExclusion k133 {5, 15, 21 NPC, 24 commander}; SetPlayerTeam k11 {Strings 8, Ids 5}; PardonPlayerHostility k96,
/// DisableAllPopulators k124 and ClearEncounterMissionGivers k149 {5, 15}; SetHumanoidAdditionalMarker k65 {Numbers 10 = 4000f, Bytes 47 = 0, Ids 4 the
/// sled, 5}; ClearHumanoidAdditionalMarker k66 {Ids 4, 5}; the friendly-fire rules k95 {Bytes 11 = 1/0, Ids 5, 15}; RequestEnableHumanoidMarkerType k113 and its
/// release k114 {Bytes 63 = 0, Ids 5}; SendInfoMessage k6 {Strings 5 the text, Bytes 5 = 3 (BigAlarm), Ids 5}; RemoveHumanoid k132 {5, 15, 21}; UpdateObjectives
/// k15 and the AudioMissionFlourish k33 (on SetObjectiveFailed: Strings 15 MissionFailed, Signed 6 = 0; the failed objectives in state 3); the action
/// names agree with the client's action table (scenario-wire-dictionary.json, branch development); the objective group of the team goals
/// (reference text '' number 0; the Protect goal object bytes 0/0/1, Interact 0/1/5, Attack 0/1/0, label the team, Ids A the sled, Signed 0).
/// The sled is the object the client names in its report k10 {Strings 11 RaidDefence_WaitingForScript, Ids 3}. Raiders are the reported objects whose bag
/// Strings 8 is "Raiders" (humanoids and their dropships).</item>
/// </list>
/// <para>EVIDENCE (the recorded run, 3.2 s, in the setup tick after the citizens' k145 and before the marker): the perimeter generators of main/16-18,
/// three k9 AddEventGenerator {Bytes 10 = 5 ApproachedByObject, Ids 5, 8 the level object, 15 counter; payload type 5, value the detected type
/// (2 PlayerVessel, 1 Vessel), one item (the perimeter name, the radius as float bits, false)}: PlayerEntersCargoSledPerimeter 150 m and
/// BeginDropshipsPerimeter 75 m on the object of report group <c>defence_cargosledlocation</c>, TaxiEntersCargoSledPerimeter 150 m (Vessel) on
/// <c>defence_cargosledlocation_taxi</c>. The client answers with report state k5 {Strings 18 the perimeter name, Ids 3 the subject; the state id is the
/// level object}. The player perimeter marks the player near the sled (the ally markers, then the 60 s mission timer, main/0 229-238, main/19), the
/// dropship perimeter starts the raid at once (main/18), the taxi perimeter counts only for a subject tagged <c>taxi</c> (main/17/0; in the recorded run
/// it fired for guards, raiders and ships, none tagged taxi, and the raid came on the backup timers at 244 s). Without the level objects reported the
/// raid starts on the backup timers (approach 180 s, then 60 s).</para>
/// <para>EVIDENCE (main/0 185-197, main/2, main/3, main/5): the Prepare objective is 'Simple', not 'Timer', so the official script shows no preparation
/// countdown (its RaiderWaveTimer and NumberOfWavesRemaining are Debug_Watch entries, never sent); no wave has a kill target (every wave is a 120 s timer,
/// the next one waits for fewer than two live raider humanoids); kills count only in the finale's remaining-raiders counter.</para>
/// <para>POLICY: replies ride on the next channel call (official: a 1 s tick); the 2 s primary-reference re-send of the objectives is not sent;
/// ActivateIntruderAlarm at most once a second; a generator whose level object is reported only after the setup goes out when it is; only a death (object state k0, or the
/// settlement's k42) ends a raider (official: State 'Live'; the recorded raiders report states k40 and k0 only, so no other state is read as leaving);
/// the raid does not wait for the cargo handshake (official: SpawnCargo is its own coroutine, main/0 87, and the raid waits only for beginDropships,
/// main/0 241); three waves (the script's default and Easy/Medium; the settlement difficulty
/// is unknown here); the cargo handshake waits <see cref="CargoStepMilliseconds"/> per confirmation (official 1 s, every recorded step timed out and the
/// script retried four times); the cargo amount is drawn from the mission id as the script's 1..6 roll; the people sent to a team or despawned are bounded
/// by <see cref="MaximumPeople"/>; the SetAIAttackBehaviour goal is sent once (official every tick); the "retreating" notification after the last wave is not
/// sent (its priority byte was never recorded).</para>
/// <para>INFERRED (never recorded): the success path (main/0 296-412, main/3, main/5): when the last wave's timer ends and every reported raider humanoid
/// is dead, the main objective completes (k33 ObjectiveComplete, k15 state 2) and DefenceComplete goes out in DefenceFailed's shape; then the leave
/// objectives, and on the client's leave (k29 PlayerLeavesSettlement) their completion and the stop.</para>
/// </summary>
internal static class DefenceEncounterScript
{
    internal const string Name="ME_Defence_Cargo";
    internal const string DefendersTeam="Defenders",RaidersTeam="Raiders";
    /// <summary>EVIDENCE delays (the script's sleeps, measured from the opener in the recorded run: team 1.2 s, crime exclusions and the cargo reset 2.2 s,
    /// the setup 3.2 s after the sled report).</summary>
    internal const long TeamMilliseconds=1000,CrimeMilliseconds=2000,SetupMilliseconds=3000;
    /// <summary>POLICY: the setup waits this long for the sled report, then goes out without the sled-bound goals (they follow when it comes).</summary>
    internal const long SledWaitMilliseconds=10_000;
    /// <summary>EVIDENCE (main/20, main/19): the approach backup timer, then the mission timer before the raid.</summary>
    internal const long ApproachMilliseconds=180_000,MissionTimerMilliseconds=60_000;
    /// <summary>EVIDENCE (main/2): a wave lasts 120 s; the last wave's extras at 60 s left, their notification 15 s later (main/26).</summary>
    internal const long WaveMilliseconds=120_000,ExtrasRemainingMilliseconds=60_000,ExtrasMessageMilliseconds=15_000;
    /// <summary>EVIDENCE (main/24): the wave notification 10 s after the activation, the activation re-sent every 10 s while no raider exists.</summary>
    internal const long ActivationMilliseconds=10_000;
    /// <summary>EVIDENCE (main/0 252-280): the defend text 11 s after the raid start, the raiders' Interact goal 3 s later.</summary>
    internal const long TextMilliseconds=11_000,RaidersGoalMilliseconds=14_000;
    /// <summary>EVIDENCE (main/25): the deactivation 1 s after the wave end, re-sent every 5 s while the raider count does not fall and stays above 1;
    /// the next wave at least 5 s after the wave end, once the deactivation went out and fewer than two raider humanoids live (main/2, main/5).</summary>
    internal const long DeactivateMilliseconds=1000,DeactivateRepeatMilliseconds=5000,RestMilliseconds=5000;
    /// <summary>EVIDENCE (main/3): the remaining-raiders counter 11 s after the last wave ended.</summary>
    internal const long FinaleMilliseconds=11_000;
    /// <summary>EVIDENCE (main/6, main/7, main/14, main/0): the attack goal 3 s after the sabotage; after the end the crime exclusions are lifted and the
    /// marker cleared 3 s later, the friendly-fire rules off 5 s after the failure (8 s after the success); the lingering despawned people removed 100 s
    /// after the team management (main/1).</summary>
    internal const long AttackMilliseconds=3000,TailMilliseconds=3000,FailureMilliseconds=5000,SuccessFriendlyFireMilliseconds=8000,LingerMilliseconds=100_000;
    internal const long AlarmMilliseconds=1000;
    /// <summary>POLICY: one cargo handshake step waits this long for the client's confirmation; four attempts (EVIDENCE main/14).</summary>
    internal const long CargoStepMilliseconds=4000;
    internal const int CargoAttempts=4;
    /// <summary>EVIDENCE (main/0, main/4): three waves by default and on VeryEasy/Easy/Medium settlements, four on Hard/VeryHard (GetBodysiteInfo
    /// SettlementDifficulty, which this server does not know: POLICY always three); five guards join the defenders (main/1: four "desired", the check lets
    /// a fifth in; 5 recorded).</summary>
    internal const int Waves=3,Guards=5;
    /// <summary>POLICY bounds: people named per event batch, raiders remembered.</summary>
    internal const int MaximumPeople=64,MaximumRaiders=256;

    private const string Waiting="RaidDefence_WaitingForScript",TypeSelected="RaidDefence_CargoTypeSelected",AmountSelected="RaidDefence_CargoAmountSelected";
    private const string Destroyed="RaidDefence_CargoDestroyed",Sabotaged="RaidDefence_SabotageComplete",OnFoot="Defend_PlayerOnFoot";
    private static readonly string[] Awaited=[Waiting,TypeSelected,AmountSelected];
    /// <summary>EVIDENCE (main/16-18, the recorded k9s): the level-object tags (report group names, lowercase), the perimeters and their radii.</summary>
    internal const string SledPointTag="defence_cargosledlocation",TaxiPointTag="defence_cargosledlocation_taxi",TaxiTag="taxi";
    internal const string PlayerPerimeter="PlayerEntersCargoSledPerimeter",TaxiPerimeter="TaxiEntersCargoSledPerimeter",DropshipsPerimeter="BeginDropshipsPerimeter";
    internal const float PerimeterRadius=150f,DropshipsRadius=75f;
    /// <summary>EVIDENCE: the event kind ApproachedByObject (k9 Bytes 10, the report state kind) and the detected types (PlayerVessel 2, Vessel 1).</summary>
    internal const byte ApproachedByObject=5,PlayerVessel=2,Vessel=1;
    /// <summary>POLICY bound: objects tagged taxi remembered.</summary>
    internal const int MaximumTaxis=16;
    private const string NotificationDropships="$LUASC_Mission_Notification_Hostile_Dropships;",NotificationNext="$LUASC_Mission_Notification_Hostile_Dropships_NextWave;",
        NotificationFinal="$LUASC_Mission_Notification_Hostile_Dropships_Final;";
    private const string Prepare="$LUASC_Mission_SharedObjective_Prepare;",Remaining="$LUASC_Mission_SharedObjective_Remaining_Raiders;";

    /// <summary>The defence's state (immutable: the authority forks it with the reliable group).</summary>
    internal sealed record State(string? Contents,string MissionType,int CargoAmount)
    {
        // ---- what the client reported ----
        internal ulong Sled{get;init;}
        /// <summary>Raider objects (team "Raiders") and whether each is a humanoid.</summary>
        internal ImmutableDictionary<ulong,bool> Raiders{get;init;}=ImmutableDictionary<ulong,bool>.Empty;
        /// <summary>The cargo confirmations seen since the last cargo step went out.</summary>
        internal ImmutableHashSet<string> Seen{get;init;}=ImmutableHashSet<string>.Empty;
        internal bool PlayerOnFoot{get;init;}
        internal bool SabotageSeen{get;init;}
        internal bool DestroyedSeen{get;init;}
        /// <summary>The level objects of the sled's perimeters (report groups <see cref="SledPointTag"/>, <see cref="TaxiPointTag"/>; 0: unknown).</summary>
        internal ulong SledPoint{get;init;}
        internal ulong TaxiPoint{get;init;}
        /// <summary>Reported objects tagged taxi (the taxi perimeter's filter, main/17/0).</summary>
        internal ImmutableHashSet<ulong> Taxis{get;init;}=ImmutableHashSet<ulong>.Empty;
        /// <summary>The perimeter reports: the player near the sled (the player or taxi perimeter), the dropships perimeter.</summary>
        internal bool PerimeterNear{get;init;}
        internal bool PerimeterDropships{get;init;}
        // ---- what went out ----
        internal bool Started{get;init;}
        internal bool SledGenerators{get;init;}
        internal bool TaxiGenerator{get;init;}
        /// <summary>Raider humanoids counted dead so far (one log entry each).</summary>
        internal int KillsCounted{get;init;}
        internal long TeamAt{get;init;}=-1;
        internal ImmutableArray<ulong> Despawned{get;init;}=[];
        internal bool LingerSent{get;init;}
        internal bool CrimeSent{get;init;}
        internal int CargoAttempt{get;init;}
        internal int CargoStep{get;init;}
        internal long CargoSentAt{get;init;}=-1;
        internal bool CargoError{get;init;}
        internal bool CargoDone{get;init;}
        internal long SetupAt{get;init;}=-1;
        internal ulong Objectives{get;init;}
        internal bool SledGoals{get;init;}
        internal long AlarmAt{get;init;}=-1;
        internal bool Markers{get;init;}
        internal long NearAt{get;init;}=-1;
        internal long RaidAt{get;init;}=-1;
        internal int WavesLeft{get;init;}=Waves;
        internal long WaveStart{get;init;}=-1;
        internal long WaveEndAt{get;init;}=-1;
        internal bool Spawning{get;init;}
        internal long ActivatedAt{get;init;}=-1;
        internal bool ActivationMessage{get;init;}
        /// <summary>The raider count before the activation (main/24: the first re-send check compares it; later checks the count then).</summary>
        internal int ActivationCount{get;init;}
        internal long ActivationCheckAt{get;init;}=-1;
        internal long ExtrasAt{get;init;}=-1;
        internal bool ExtrasMessage{get;init;}
        internal bool TextSent{get;init;}
        internal bool RaidersGoal{get;init;}
        internal bool AttackGoal{get;init;}
        internal long SabotageAt{get;init;}=-1;
        internal long DeactivateAt{get;init;}=-1;
        internal int DeactivateStored{get;init;}
        internal long DeactivateRepeatAt{get;init;}=-1;
        internal long FinaleAt{get;init;}=-1;
        internal ulong Remaining{get;init;}
        internal int RemainingMax{get;init;}
        internal int RemainingSent{get;init;}=-1;
        /// <summary>"complete" or "failed" (null: running).</summary>
        internal string? Outcome{get;init;}
        internal long OutcomeAt{get;init;}=-1;
        internal bool TailSent{get;init;}
        internal bool EndSent{get;init;}
        internal ulong Leave{get;init;}
        internal bool LeaveDone{get;init;}
    }

    /// <summary>The state of a new encounter: the request's sled contents and mission type, the cargo amount drawn from the mission id.</summary>
    internal static State Begin(EncounterScenarioScript.RequestTexts texts,ulong mission)
    {
        // EVIDENCE main/13: math.random(1, 6) → 1: one, 2-3: two, 4-5: three, 6: four cargo; POLICY: the roll is the mission id's.
        var roll=(int)((unchecked(mission*0x9E37_79B9_7F4A_7C15UL)>>32)%6)+1;
        return new(texts.Contents,texts.MissionType??"MissionType_Defence",roll switch{1=>1,2 or 3=>2,4 or 5=>3,_=>4});
    }

    /// <summary>EVIDENCE main/13: the cargo spawn event and the defend objective text of each sled content (anything else: no cargo, the generic text).</summary>
    internal static (string Spawn,string Text) Cargo(string? contents)=>contents switch
    {
        "EscapePod"=>("RaidDefence_SpawnCargo_EscapePods","$LUASC_Mission_SharedObjective_Defend_MacGuffin_EscapePod;"),
        "StandardCanister"=>("RaidDefence_SpawnCargo_StandardCanisters","$LUASC_Mission_SharedObjective_Defend_MacGuffin_StandardCanister;"),
        "LiquidCanister"=>("RaidDefence_SpawnCargo_LiquidCanisters","$LUASC_Mission_SharedObjective_Defend_MacGuffin_LiquidCanister;"),
        _=>("RaidDefence_SpawnCargo_NoCargo","$LUASC_Mission_SharedObjective_Defend_MacGuffin;"),
    };

    /// <summary>Folds one client report into the state: the sled, the script events the client confirmed (k10 Strings 11), and the raiders.</summary>
    internal static State Observe(State s,ScenarioReport report)
    {
        var next=s;
        foreach(var g in report.Groups)
        {
            if(g.Id is 0 or ulong.MaxValue)continue;
            if(next.SledPoint==0&&g.Names.Any(n=>string.Equals(n,SledPointTag,StringComparison.OrdinalIgnoreCase)))next=next with{SledPoint=g.Id};
            if(next.TaxiPoint==0&&g.Names.Any(n=>string.Equals(n,TaxiPointTag,StringComparison.OrdinalIgnoreCase)))next=next with{TaxiPoint=g.Id};
        }
        foreach(var o in report.Objects)
        {
            if(next.Taxis.Count<MaximumTaxis&&!next.Taxis.Contains(o.Key)&&o.Bag.StringLists.FirstOrDefault(e=>e.Key==0).Value is {} tags
                &&tags.Contains(TaxiTag,StringComparer.OrdinalIgnoreCase))next=next with{Taxis=next.Taxis.Add(o.Key)};
        }
        // EVIDENCE main/16/0, main/17/0, main/18/0: the perimeter reports (state k5, Strings 18 the perimeter, Ids 3 the subject).
        foreach(var state in report.States.Where(x=>x.Kind==ApproachedByObject))
        {
            var perimeter=state.Bag.Strings.FirstOrDefault(e=>e.Key==18).Value;
            var subject=state.Bag.Ids.FirstOrDefault(e=>e.Key==3).Value;
            if(perimeter==DropshipsPerimeter){if(!next.PerimeterDropships)next=next with{PerimeterDropships=true,PerimeterNear=true};}
            else if(!next.PerimeterNear&&(perimeter==PlayerPerimeter||perimeter==TaxiPerimeter&&next.Taxis.Contains(subject)))next=next with{PerimeterNear=true};
        }
        foreach(var state in report.States.Where(x=>x.Kind==10))
        {
            var name=state.Bag.Strings.FirstOrDefault(e=>e.Key==11).Value;
            switch(name)
            {
                case null:continue;
                case Waiting when next.Sled==0&&state.Bag.Ids.FirstOrDefault(e=>e.Key==3).Value is not (0 or ulong.MaxValue) and var sled:next=next with{Sled=sled};break;
                case Destroyed:next=next with{DestroyedSeen=true};break;
                case Sabotaged:next=next with{SabotageSeen=true};break;
                case OnFoot:next=next with{PlayerOnFoot=true};break;
            }
            if(Awaited.Contains(name)&&!next.Seen.Contains(name))next=next with{Seen=next.Seen.Add(name)};
        }
        foreach(var o in report.Objects)
        {
            // The team (Strings 8) and the type (Strings 1) may come in different reports (a later report often carries a partial bag): the team adds the
            // object, the type Humanoid in any report marks it (also the settlement memory's humanoids, see Live).
            var humanoid=o.Bag.Strings.FirstOrDefault(e=>e.Key==1).Value==EncounterScenarioScript.Humanoid;
            if(next.Raiders.TryGetValue(o.Key,out var known))
            {
                if(humanoid&&!known)next=next with{Raiders=next.Raiders.SetItem(o.Key,true)};
            }
            else if(o.Bag.Strings.FirstOrDefault(e=>e.Key==8).Value==RaidersTeam&&next.Raiders.Count<MaximumRaiders)next=next with{Raiders=next.Raiders.Add(o.Key,humanoid)};
        }
        return next==s?s:next;
    }

    /// <summary>Live raiders (any type: GetNumberOfObjectsWithTeam) and live raider humanoids (TrackOnFootTeamCounts' raidersAlive: typed Humanoid in
    /// any report, the team's own or an earlier one the settlement memory kept).</summary>
    internal static (int Team,int Humanoids) Live(State s,EncounterScenarioScript.Settlement settlement)
    {
        var team=0;var humanoids=0;
        foreach(var (key,humanoid) in s.Raiders)
        {
            if(settlement.Dead.Contains(key))continue;
            team++;if(humanoid||settlement.Humanoids.ContainsKey(key))humanoids++;
        }
        return (team,humanoids);
    }

    /// <summary>The events due now (<see cref="EncounterScenarioScript.Advance"/> for the defence).</summary>
    internal static EncounterScenarioScript.Step Advance(EncounterScenarioScript.Run run,EncounterScenarioScript.Context c,long now,long openedAt,EncounterScenarioScript.Settlement settlement)
    {
        var s=run.Defence!;var events=new List<ScenarioEvent>();var happened=new List<string>();var v=c.Values;var since=now-openedAt;
        var type="$"+s.MissionType+";";
        var cargo=Cargo(s.Contents);
        void Game(string name)=>events.Add(Event(c,16,true,strings:[new(11,name)]));
        ScenarioEvent Main(byte state,string text,bool withTeam)
        {
            var o=s.Objectives;
            IReadOnlyList<ScenarioEventReference> refs=withTeam?[EncounterScenarioScript.Ref(o,v,EncounterScenarioScript.PrimaryPrefix,type),TeamRef(o+4,v),
                EncounterScenarioScript.Ref(o+1,v,EncounterScenarioScript.SharedPrefix,type)]
                :[EncounterScenarioScript.Ref(o,v,EncounterScenarioScript.PrimaryPrefix,type),EncounterScenarioScript.Ref(o+1,v,EncounterScenarioScript.SharedPrefix,type)];
            IReadOnlyList<ScenarioEventObject> objects=withTeam?[EncounterScenarioScript.Obj(o+2,o,v,0,state,text,0,0,[v.Requester]),TeamGoal(o+5,o+4,v,0,1,DefendersTeam,s.Sled),
                EncounterScenarioScript.Obj(o+3,o+1,v,0,state,text,0,0,[])]
                :[EncounterScenarioScript.Obj(o+2,o,v,0,state,text,0,0,[v.Requester]),EncounterScenarioScript.Obj(o+3,o+1,v,0,state,text,0,0,[])];
            return EncounterScenarioScript.Objectives(c,refs,objects);
        }
        ScenarioEvent Counter(byte state,int killed)
        {
            var o=s.Objectives;var r=s.Remaining;
            return EncounterScenarioScript.Objectives(c,[EncounterScenarioScript.Ref(o,v,EncounterScenarioScript.PrimaryPrefix,type),EncounterScenarioScript.Ref(o+1,v,EncounterScenarioScript.SharedPrefix,type)],
                [EncounterScenarioScript.Obj(r,o,v,1,state,Remaining,EncounterScenarioScript.F(killed),EncounterScenarioScript.F(s.RemainingMax),[v.Requester]),
                 EncounterScenarioScript.Obj(r+1,o+1,v,1,state,Remaining,EncounterScenarioScript.F(killed),EncounterScenarioScript.F(s.RemainingMax),[])]);
        }
        ScenarioEvent LeaveGoals(byte state)
        {
            var o=s.Objectives;var l=s.Leave;
            return EncounterScenarioScript.Objectives(c,[EncounterScenarioScript.Ref(o,v,EncounterScenarioScript.PrimaryPrefix,type),EncounterScenarioScript.Ref(o+1,v,EncounterScenarioScript.SharedPrefix,type)],
                [EncounterScenarioScript.Obj(l,o,v,0,state,EncounterScenarioScript.LeavePrimary,0,0,[v.Requester]),EncounterScenarioScript.Obj(l+1,o+1,v,0,state,EncounterScenarioScript.LeaveShared,0,0,[])]);
        }
        void Goal(byte byteC,string team)
        {
            var g=c.Objectives(2);
            events.Add(EncounterScenarioScript.Objectives(c,[TeamRef(g,v)],[TeamGoal(g+1,g,v,1,byteC,team,s.Sled)]));
        }
        ulong[] People(Func<EncounterScenarioScript.Npc,bool> which)=>settlement.Humanoids.Where(h=>h.Value.Ai&&!settlement.Dead.Contains(h.Key)&&which(h.Value))
            .OrderBy(h=>h.Value.FirstSeen).ThenBy(h=>h.Key).Select(h=>h.Key).Take(MaximumPeople).ToArray();
        void Activate(int count)
        {
            // POLICY: a new activation ends the previous wave's deactivation re-sends (the official coroutine kept running and could switch the new
            // wave's deploy points off while two raider dropships lived).
            Game("Activate_Raiders_DefenceMission");Game("Activate_Raiders_DefenceMission_EnableDeployPoints");
            s=s with{Spawning=true,ActivatedAt=now,ActivationMessage=false,ActivationCount=count,ActivationCheckAt=now+ActivationMilliseconds,DeactivateRepeatAt=-1};
        }
        void Deactivate(){Game("Deactivate_Raiders_DefenceMission");Game("Deactivate_Raiders_DefenceMission_DisableDeployPoints");}
        // EVIDENCE main/16-18 (the recorded k9 order): the player and dropship perimeters on the sled's point, the taxi perimeter on its own point.
        void Generators()
        {
            if(!s.SledGenerators&&s.SledPoint!=0)
            {
                events.Add(Generator(c,s.SledPoint,PlayerVessel,PlayerPerimeter,PerimeterRadius));
                if(!s.TaxiGenerator&&s.TaxiPoint!=0){events.Add(Generator(c,s.TaxiPoint,Vessel,TaxiPerimeter,PerimeterRadius));s=s with{TaxiGenerator=true};}
                events.Add(Generator(c,s.SledPoint,PlayerVessel,DropshipsPerimeter,DropshipsRadius));
                s=s with{SledGenerators=true};happened.Add("perimeters");
            }
            if(!s.TaxiGenerator&&s.TaxiPoint!=0){events.Add(Generator(c,s.TaxiPoint,Vessel,TaxiPerimeter,PerimeterRadius));s=s with{TaxiGenerator=true};happened.Add("perimeter.taxi");}
        }
        void CrimeExclusions(byte kind)
        {
            foreach(var npc in People(_=>true))events.Add(Event(c,kind,true,ids:[new(21,npc),new(24,v.Requester)]));
        }

        // EVIDENCE main/0 75-76: with the opener, the sled's attractor and interaction point.
        if(!s.Started)
        {
            Game("EnableAttractor_DefenceMission");Game("Activate_InteractionPoint_DefenceMission");
            s=s with{Started=true};happened.Add("start");
        }
        // EVIDENCE main/1: citizens and guards beyond five smart-despawn, five guards join the defenders, then the skimmers and turrets.
        if(s.TeamAt<0&&since>=TeamMilliseconds)
        {
            var citizens=People(n=>n.Citizen);var guards=People(n=>!n.Citizen);
            foreach(var npc in citizens)events.Add(Event(c,ScenarioEventKinds.HumanoidAISmartDespawn,true,ids:[new(21,npc)]));
            foreach(var npc in guards.Take(Guards))events.Add(Event(c,12,true,strings:[new(8,DefendersTeam)],ids:[new(8,npc)]));
            foreach(var npc in guards.Skip(Guards))events.Add(Event(c,ScenarioEventKinds.HumanoidAISmartDespawn,true,ids:[new(21,npc)]));
            events.Add(Event(c,14,true,strings:[new(8,DefendersTeam)]));events.Add(Event(c,13,true,strings:[new(8,DefendersTeam)]));
            s=s with{TeamAt=now,Despawned=[..citizens,..guards.Skip(Guards)]};happened.Add("team");
        }
        // EVIDENCE main/14: the crime-scan exclusions for every AI humanoid, then the cargo handshake.
        if(!s.CrimeSent&&since>=CrimeMilliseconds)
        {
            CrimeExclusions(ScenarioEventKinds.HumanoidAIAddCrimeScanExclusion);
            s=s with{CrimeSent=true};happened.Add("crime");
        }
        if(s.CrimeSent&&!s.CargoDone&&s.Outcome is null)
        {
            for(var guard=0;guard<8&&!s.CargoDone;guard++)
            {
                if(s.CargoSentAt<0)
                {
                    Game(s.CargoStep switch{0=>"RaidDefence_SpawnCargo_Reset",1=>cargo.Spawn,_=>$"RaidDefence_Spawn{s.CargoAmount}Cargo"});
                    s=s with{CargoSentAt=now,Seen=ImmutableHashSet<string>.Empty};happened.Add("cargo."+s.CargoStep);
                    break;
                }
                var confirmed=s.Seen.Contains(Awaited[s.CargoStep]);
                if(!confirmed&&now-s.CargoSentAt<CargoStepMilliseconds)break;
                s=s with{CargoStep=s.CargoStep+1,CargoSentAt=-1,CargoError=s.CargoError||!confirmed};
                if(!confirmed)happened.Add("cargo.timeout");
                if(s.CargoStep<Awaited.Length)continue;
                Game("RaidDefence_SpawnCargo_CargoSpawned");
                var attempt=s.CargoAttempt+1;
                if(!s.CargoError||attempt>=CargoAttempts)
                {
                    Game("Defend_CargoSpawned");
                    s=s with{CargoAttempt=attempt,CargoDone=true};happened.Add("cargo.spawned");
                }
                else s=s with{CargoAttempt=attempt,CargoStep=0,CargoError=false};
            }
        }
        // EVIDENCE main/0 127-224: the player joins the defenders, the settlement is closed down and alarmed, the citizens leave, the objectives (Prepare and
        // the defenders' Protect goal on the sled), the sled marker and the friendly-fire rules. Waits for the sled report (POLICY bound).
        if(s.SetupAt<0&&s.CrimeSent&&s.Outcome is null&&since>=SetupMilliseconds&&(s.Sled!=0||since>=SledWaitMilliseconds))
        {
            events.Add(Event(c,11,false,strings:[new(8,DefendersTeam)]));
            events.Add(Event(c,96,true));events.Add(Event(c,ScenarioEventKinds.HumanoidAIDisableAllPopulators,true));
            events.Add(Event(c,ScenarioEventKinds.ClearEncounterMissionGivers,true));
            Game("DisableHumanoidReinforcements");Game("ActivateIntruderAlarm");
            foreach(var npc in People(n=>n.Citizen))events.Add(Event(c,ScenarioEventKinds.HumanoidAISmartDespawn,true,ids:[new(21,npc)]));
            Generators();
            // EVIDENCE order (one tick): the perimeter generators k9, the marker k65, the friendly-fire rules k95, then the tick's objectives k15.
            s=s with{Objectives=c.Objectives(6),SetupAt=now,AlarmAt=now,SledGoals=s.Sled!=0};
            if(s.Sled!=0)events.Add(Marker(c,s.Sled));
            events.Add(Event(c,95,true,bytes:[new(11,1)]));
            events.Add(Main(1,Prepare,s.Sled!=0));
            happened.Add(s.Sled==0?"setup(no-sled)":"setup");
        }
        if(s.SetupAt>=0&&!s.SledGoals&&s.Sled!=0&&s.Outcome is null)
        {
            var o=s.Objectives;
            events.Add(EncounterScenarioScript.Objectives(c,[TeamRef(o+4,v)],[TeamGoal(o+5,o+4,v,0,1,DefendersTeam,s.Sled)]));
            events.Add(Marker(c,s.Sled));
            s=s with{SledGoals=true};happened.Add("sled");
        }
        // EVIDENCE main/11: the alarm, every tick until the end.
        if(s.SetupAt>=0&&s.Outcome is null&&now-s.AlarmAt>=AlarmMilliseconds){Game("ActivateIntruderAlarm");s=s with{AlarmAt=now};}
        // EVIDENCE main/1 113-140: the despawned people still alive 100 s later are removed.
        if(s.TeamAt>=0&&!s.LingerSent&&now-s.TeamAt>=LingerMilliseconds)
        {
            foreach(var npc in s.Despawned.Where(npc=>!settlement.Dead.Contains(npc)))events.Add(Event(c,ScenarioEventKinds.HumanoidAIRemoveHumanoid,true,ids:[new(21,npc)]));
            s=s with{LingerSent=true};happened.Add("linger");
        }
        // EVIDENCE main/9, main/10, main/20, main/19: the ally markers once the player is on foot or near the sled (the approach timer), the raid 60 s later.
        if(s.SetupAt>=0&&s.Outcome is null)
        {
            // POLICY: a perimeter level object reported only after the setup gets its generators then (before the raid; afterwards they decide nothing).
            if(s.RaidAt<0)Generators();
            // EVIDENCE main/16-18, main/20: near once a perimeter reports the player (or a taxi), else on the approach timer.
            if(s.NearAt<0&&(s.PerimeterNear||now-s.SetupAt>=ApproachMilliseconds)){s=s with{NearAt=now};happened.Add(s.PerimeterNear?"near.perimeter":"near");}
            if(!s.Markers&&(s.NearAt>=0||s.PlayerOnFoot))
            {
                events.Add(Event(c,ScenarioEventKinds.RequestEnableHumanoidMarkerType,false,bytes:[new(63,0)]));
                s=s with{Markers=true};happened.Add("markers");
            }
        }
        var live=Live(s,settlement);
        if(s.NearAt>=0&&s.RaidAt<0&&s.Outcome is null&&(s.PerimeterDropships||now-s.NearAt>=MissionTimerMilliseconds))
        {
            // EVIDENCE main/0 241-258, main/18, main/19, main/24: the raid when the dropship perimeter reports the player, else on the mission timer.
            Game("Deactivate_NoFireZone_DefenceMission");Game("Activate_Raiders_DefenceMission");
            Activate(live.Team);
            s=s with{RaidAt=now,WaveStart=now};happened.Add(s.PerimeterDropships?"raid.perimeter":"raid");
        }
        // The raider humanoids killed so far: one entry each (the wave, the count, the live raiders; in the finale the counter's progress).
        if(s.RaidAt>=0)
        {
            var killed=s.Raiders.Count(r=>(r.Value||settlement.Humanoids.ContainsKey(r.Key))&&settlement.Dead.Contains(r.Key));
            for(var n=s.KillsCounted+1;n<=killed&&n<=s.KillsCounted+MaximumPeople;n++)
                happened.Add(KillPrefix+(s.WavesLeft>0?$"wave={Waves-s.WavesLeft+1}/{Waves}":"wave=finale")+$",killed={n},alive={live.Humanoids}"
                    +(s.Remaining!=0?$",remaining={Math.Max(0,s.RemainingMax-live.Humanoids)}/{s.RemainingMax}":""));
            if(killed!=s.KillsCounted)s=s with{KillsCounted=killed};
        }
        if(s.RaidAt>=0&&s.Outcome is null)
        {
            // EVIDENCE main/24: the wave notification, the activation re-sent while no raider was reported.
            if(s.ActivationCheckAt>=0&&now>=s.ActivationCheckAt)
            {
                // The first check compares the count from before the activation, every later one the count now (main/24 60-78).
                var count=s.ActivationMessage?live.Team:s.ActivationCount;
                if(!s.ActivationMessage)
                {
                    events.Add(Notification(c,s.WavesLeft>2?NotificationDropships:s.WavesLeft==2?NotificationNext:NotificationFinal));
                    s=s with{ActivationMessage=true};happened.Add("notice."+(Waves-s.WavesLeft+1));
                }
                if(count<1&&s.Spawning)
                {
                    Game("Activate_Raiders_DefenceMission");Game("Activate_Raiders_DefenceMission_EnableDeployPoints");
                    s=s with{ActivationCheckAt=now+ActivationMilliseconds};happened.Add("activate.again");
                }
                else s=s with{ActivationCheckAt=-1};
            }
            if(!s.TextSent&&now-s.RaidAt>=TextMilliseconds){events.Add(Main(1,cargo.Text,false));s=s with{TextSent=true};}
            if(!s.RaidersGoal&&s.Sled!=0&&now-s.RaidAt>=RaidersGoalMilliseconds){Goal(5,RaidersTeam);s=s with{RaidersGoal=true};}
            // EVIDENCE main/2: the wave timer, the last wave's extras, the deactivation at its end.
            if(s.WaveEndAt<0&&s.WavesLeft>0)
            {
                var elapsed=now-s.WaveStart;
                if(s.WavesLeft==1&&s.ExtrasAt<0&&elapsed>=WaveMilliseconds-ExtrasRemainingMilliseconds)
                {
                    Game("Activate_Raiders_DefenceMission_Extras");
                    s=s with{ExtrasAt=now,Spawning=true,DeactivateRepeatAt=-1};happened.Add("extras");
                }
                if(elapsed>=WaveMilliseconds)
                {
                    s=s with{WaveEndAt=now,DeactivateAt=now+DeactivateMilliseconds};happened.Add("wave.end."+(Waves-s.WavesLeft+1));
                }
            }
            if(s.ExtrasAt>=0&&!s.ExtrasMessage&&now-s.ExtrasAt>=ExtrasMessageMilliseconds){events.Add(Notification(c,NotificationNext));s=s with{ExtrasMessage=true};happened.Add("notice.extras");}
            if(s.WaveEndAt>=0&&s.WavesLeft>1&&s.DeactivateAt<0&&!s.Spawning&&now-s.WaveEndAt>=RestMilliseconds&&live.Humanoids<2)
            {
                // EVIDENCE main/2 556-567, main/5 127-135: the rest ends once fewer than two raiders live; the next wave.
                s=s with{WavesLeft=s.WavesLeft-1,WaveEndAt=-1,WaveStart=now};
                Activate(live.Team);happened.Add("wave."+(Waves-s.WavesLeft+1));
            }
            else if(s.WaveEndAt>=0&&s.WavesLeft==1)
            {
                s=s with{WavesLeft=0,FinaleAt=s.WaveEndAt};happened.Add("finale");
            }
            // EVIDENCE main/3, main/5: the remaining-raiders counter, its progress, and the completion once no raider humanoid lives.
            if(s.FinaleAt>=0&&s.Remaining==0&&now-s.FinaleAt>=FinaleMilliseconds)
            {
                s=s with{Remaining=c.Objectives(2),RemainingMax=live.Team,RemainingSent=0};
                events.Add(Counter(1,0));
                happened.Add(s.Raiders.IsEmpty?"remaining(no-raiders)":"remaining");
            }
            else if(s.Remaining!=0)
            {
                var killed=Math.Max(0,s.RemainingMax-live.Humanoids);
                if(live.Humanoids==0)
                {
                    events.Add(Counter(2,killed));
                    events.Add(EncounterScenarioScript.Completed(c,1));events.Add(Main(2,cargo.Text,false));
                    events.Add(Event(c,16,true,strings:[new(11,"DefenceComplete")],ids:[new(11,run.Mission)]));
                    Game("DisableIntruderAlarm");Game("DeactivateIntruderAlarm");
                    s=s with{RemainingSent=killed,Outcome="complete",OutcomeAt=now,DeactivateAt=now+DeactivateMilliseconds};
                    run=run with{CompletedAt=now};happened.Add("complete");
                }
                else if(killed!=s.RemainingSent){events.Add(Counter(1,killed));s=s with{RemainingSent=killed};happened.Add("progress");}
            }
        }
        // EVIDENCE main/6, main/8: once the sled was sabotaged the raiders are ordered to attack it.
        if(s.SabotageSeen&&s.SabotageAt<0)s=s with{SabotageAt=now};
        if(s.SabotageAt>=0&&!s.AttackGoal&&s.Outcome is null&&s.Sled!=0&&now-s.SabotageAt>=AttackMilliseconds){Goal(0,RaidersTeam);s=s with{AttackGoal=true};happened.Add("attack");}
        // EVIDENCE (the recorded failure, main/7, main/0 341-386): the cargo destroyed.
        if(s.DestroyedSeen&&s.Outcome is null)
        {
            // EVIDENCE order (one tick): the alarm off, the ally markers released, the attractor off, the sled icon cleared. Only what was switched on
            // is switched off (a cargo destroyed before the setup has no alarm, objectives or friendly-fire rules yet).
            if(s.SetupAt>=0)Game("DeactivateIntruderAlarm");
            if(s.Markers)events.Add(Event(c,ScenarioEventKinds.ReleaseEnableHumanoidMarkerTypeRequest,false,bytes:[new(63,0)]));
            Game("DisableAttractor_DefenceMission");
            if(s.SledGoals)events.Add(Event(c,66,false,ids:[new(4,s.Sled)]));
            s=s with{Outcome="failed",OutcomeAt=now,DeactivateAt=now+DeactivateMilliseconds,DeactivateRepeatAt=-1};happened.Add("failed");
        }
        // EVIDENCE main/25: the deactivation and its re-sends.
        if(s.DeactivateAt>=0&&now>=s.DeactivateAt)
        {
            Deactivate();
            s=s with{Spawning=false,DeactivateAt=-1,DeactivateStored=live.Team,DeactivateRepeatAt=now+DeactivateRepeatMilliseconds};happened.Add("deactivate");
        }
        else if(s.DeactivateRepeatAt>=0&&now>=s.DeactivateRepeatAt)
        {
            if(live.Team>=s.DeactivateStored&&live.Team>1){Deactivate();s=s with{DeactivateRepeatAt=now+DeactivateRepeatMilliseconds};}
            else s=s with{DeactivateRepeatAt=-1};
        }
        if(s.Outcome=="failed")
        {
            if(!s.TailSent&&now-s.OutcomeAt>=TailMilliseconds)
            {
                if(s.SledGoals)events.Add(Event(c,66,false,ids:[new(4,s.Sled)]));
                if(s.CrimeSent)CrimeExclusions(ScenarioEventKinds.HumanoidAIRemoveCrimeScanExclusion);
                s=s with{TailSent=true};
            }
            if(!s.EndSent&&now-s.OutcomeAt>=FailureMilliseconds)
            {
                if(s.SetupAt>=0)
                {
                    events.Add(Event(c,95,true,bytes:[new(11,0)]));
                    events.Add(new(ScenarioPropertyBag.Empty with{Strings=[new(15,"MissionFailed")],Signed=[new(6,0)],Ids=[new(5,v.Requester)]},33,c.Counters(1),v.Scenario,
                        ScenarioEventPayload.None,[],[]));
                }
                events.Add(Event(c,16,true,strings:[new(11,"DefenceFailed")],ids:[new(11,run.Mission)]));
                if(s.SetupAt>=0)events.Add(Main(3,s.TextSent?cargo.Text:Prepare,false));
                if(s.Remaining!=0)events.Add(Counter(3,Math.Max(0,s.RemainingSent)));
                s=s with{EndSent=true};happened.Add("failed.mission");
            }
        }
        else if(s.Outcome=="complete")
        {
            if(!s.TailSent&&now-s.OutcomeAt>=TailMilliseconds)
            {
                // EVIDENCE main/0 316-350 (INFERRED order on success): the player leaves the team, the leave objectives, markers, attractor and icon off.
                events.Add(Event(c,11,false,strings:[new(8,"")]));
                s=s with{Leave=c.Objectives(2)};
                events.Add(LeaveGoals(1));
                if(s.Markers)events.Add(Event(c,ScenarioEventKinds.ReleaseEnableHumanoidMarkerTypeRequest,false,bytes:[new(63,0)]));
                Game("DisableAttractor_DefenceMission");
                if(s.SledGoals)events.Add(Event(c,66,false,ids:[new(4,s.Sled)]));
                CrimeExclusions(ScenarioEventKinds.HumanoidAIRemoveCrimeScanExclusion);
                s=s with{TailSent=true};happened.Add("leave.objective");
            }
            if(!s.EndSent&&now-s.OutcomeAt>=SuccessFriendlyFireMilliseconds){events.Add(Event(c,95,true,bytes:[new(11,0)]));s=s with{EndSent=true};}
            if(s.TailSent&&run.LeaveSeen&&!s.LeaveDone)
            {
                // EVIDENCE main/0 361-410: the leave objective completes; the no-fire zone and the settlement's reinforcements come back.
                events.Add(EncounterScenarioScript.Completed(c,1));events.Add(LeaveGoals(2));
                Game("Reactivate_NoFireZone_DefenceMission");Game("BeginReinforcements");
                events.Add(Event(c,11,false,strings:[new(8,"")]));
                s=s with{LeaveDone=true};run=run with{LeftAt=now};happened.Add("leave");
            }
        }
        run=run with{Defence=s};
        return new(run,events,happened,run.LeftAt>=0&&now-run.LeftAt>=EncounterScenarioScript.StopAfterLeaveMilliseconds);
    }

    /// <summary>A script event: bag Ids 5 the requester plus <paramref name="ids"/>, and with <paramref name="counted"/> Ids 15 a counter (message = counter + 1).</summary>
    internal static ScenarioEvent Event(EncounterScenarioScript.Context c,byte kind,bool counted,IReadOnlyList<ScenarioKeyed<string>>? strings=null,
        IReadOnlyList<ScenarioKeyed<ulong>>? ids=null,IReadOnlyList<ScenarioKeyed<byte>>? bytes=null,IReadOnlyList<ScenarioKeyed<uint>>? numbers=null,
        ScenarioEventPayload? payload=null)
    {
        var all=new List<ScenarioKeyed<ulong>>{new(5,c.Values.Requester)};
        if(ids is not null)all.AddRange(ids);
        ulong message;
        if(counted){var counter=c.Counters(2);all.Add(new(15,counter));message=counter+1;}
        else message=c.Counters(1);
        return new(ScenarioPropertyBag.Empty with{Strings=strings??[],Numbers=numbers??[],Bytes=bytes??[],Ids=all.OrderBy(e=>e.Key).ToArray()},kind,message,c.Values.Scenario,
            payload??ScenarioEventPayload.None,[],[]);
    }
    /// <summary>The prefix of a counted-kill entry in <see cref="EncounterScenarioScript.Step.Happened"/> (logged one line each).</summary>
    internal const string KillPrefix="raider.killed:";
    /// <summary>EVIDENCE (the recorded k9s): an ApproachedByObject generator on a level object.</summary>
    private static ScenarioEvent Generator(EncounterScenarioScript.Context c,ulong point,byte detect,string perimeter,float radius)=>
        Event(c,9,true,ids:[new(8,point)],bytes:[new(10,ApproachedByObject)],
            payload:new ScenarioEventPayload(5,[detect],[new ScenarioEventPayloadItem(perimeter,BitConverter.SingleToUInt32Bits(radius),false)]));
    /// <summary>EVIDENCE k65: the mission marker on the sled, visible 4000 m.</summary>
    private static ScenarioEvent Marker(EncounterScenarioScript.Context c,ulong sled)=>
        Event(c,65,false,ids:[new(4,sled)],bytes:[new(47,0)],numbers:[new(10,BitConverter.SingleToUInt32Bits(4000f))]);
    /// <summary>EVIDENCE k6: an info message with priority BigAlarm (Bytes 5 = 3).</summary>
    private static ScenarioEvent Notification(EncounterScenarioScript.Context c,string text)=>Event(c,6,false,strings:[new(5,text)],bytes:[new(5,3)]);
    /// <summary>EVIDENCE: the team goals' own objective group (reference text '' and number 0).</summary>
    private static ScenarioEventReference TeamRef(ulong id,ScenarioReplayContext v)=>new(id,v.Scenario,"","",0);
    /// <summary>EVIDENCE: a team goal on the sled (Protect bytes 0/0/1, Interact 0/1/5, Attack 0/1/0; the label is the team).</summary>
    private static ScenarioEventObject TeamGoal(ulong id,ulong group,ScenarioReplayContext v,byte state,byte goal,string team,ulong sled)=>
        new(id,0,group,v.Scenario,0,state,goal,"",0,0,0,null,sled==0?[]:[sled],"",0,false,[],team,15,0);
}
