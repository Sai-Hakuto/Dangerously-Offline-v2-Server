using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_MassacreWing (template 80001, category 43, short name "MassacreLegalWing"): kill a number of ships of a pirate faction in a nearby
/// system, then collect the reward at the giver. Evidence (private corpus, MISSIONS.md "Massacre"): 30 official board offers, four accepted
/// official runs with 26 kill reports, and four official abandons (2026-10-28).
/// <para>CONFIRMED state chain (four runs): 0 accepted → (InstantProgress t5, issued only to a ship listener in the target system) 3 arrived →
/// (Timeout#18 t5) 10 hunting. In 3 and 10 the nav beacon event (PlayerEventOverride t4, context bodyName/bodyAddress) steps to 9 / 11, which
/// show the "NavBeaconScanned" inbox and return through InstantProgress t2. Every PlayerKillsFactionShip t1 (states 0, 3, 10) is one kill:
/// the server counts it and the panel shows "KillsMade/TotalKills". Abandon (panel t2; t1 in 9/11) ends with RPC87 [giver u8 4]. b168 is constant
/// per mission (1 in one of four wing runs, rule unknown): POLICY false, as in the other three.</para>
/// <para>INFERRED (no official completion captured): when the count is reached the mission steps to <see cref="Complete"/>
/// (ObjectiveCompleteVoiceNotification → <see cref="Collect"/>, VisitStation at the giver = turn-in; the done state also lists the completion inbox
/// "_CollectRewardInbox_001" and the "_CollectReward_description" panel, as the captured war massacre 79989 does), following the captured assassination
/// chain 4 → 16; no Timeout after completion (as captured for the assassination); turn-in factions [target down, giver up] and u70 0 as the
/// assassination.</para>
/// <para>POLICY: the official server rotated the objective token after every kill; this server keeps one token per mission (re-issued keys stay
/// valid, so two kills fired before the next RPC86 both count; an exact retransmission is answered from the host's replay cache and counts
/// once). A normal-space kill acknowledgement does not immediately request a replacement ship. New listener maps can request traffic again.</para>
/// </summary>
internal class NativeMassacreFamily:NativeMissionFamily
{
    /// <summary>EVIDENCE: the fit doubles at Cordial or better (standing &gt; 4; the variants multiply their own fit the same way).</summary>
    internal override double CapturedStanding(double standing)=>standing>4?2.0:1.0;
    internal const uint Arrived=3,ScannedArrived=9,Hunting=10,ScannedHunting=11,Complete=4,Collect=16;
    internal const string Pirate="Pirate";
    internal const string InstantProgress="InstantProgress",Kill="PlayerKillsFactionShip",Traffic="TrafficOverride",PlayerEvent="PlayerEventOverride",
        Inbox="InboxMessage",VoiceNotification="ObjectiveCompleteVoiceNotification",Dies="PlayerDies";
    /// <summary>OWNER RULE (THG-16, not official): the template objective index of the interceptor-only PlayerDies objective. The captured 80001 runs use
    /// 0..3, 5 and 15..20; the next unused index after them is taken so no index the official template might own in a gap is reused.</summary>
    internal const ushort DiesIndex=21;
    /// <summary>
    /// The objective index of the completion inbox (state <see cref="Complete"/>, docs/missions/OBJECTIVE-DONE.md). INFERRED from the captured war massacre
    /// 79989 (<see cref="NativeMassacreConflictFamily"/>: its done state lists ObjectiveCompleteVoiceNotification, InboxMessage "_CollectRewardInbox_001" and the
    /// collect panel); no 80001 completion was captured, so the index is POLICY: the next unused one after <see cref="DiesIndex"/> (the captured index 15 is
    /// the nav beacon inbox and stays its own).
    /// </summary>
    internal const ushort CollectInboxIndex=22;
    /// <summary>
    /// EVIDENCE (client 334925 localisation, EN and RU): the served massacre names whose "_CollectRewardInbox_001" body or "_CollectRewardInbox_001_Title" is
    /// missing (Mission_Massacre_Illegal_Retreat has no title, Mission_TW_Massacre_Medusa_Singular no body). Every other served massacre name has both (checked
    /// 2026-11-23 for the 80001, 79996, 79991, 79992, state, crisis, skimmer and Thargoid-war names). POLICY: these names get no completion inbox.
    /// </summary>
    internal static readonly IReadOnlySet<string> CollectInboxAbsent=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {"Mission_Massacre_Illegal_Retreat","Mission_TW_Massacre_Medusa_Singular"};
    /// <summary>Whether the completion inbox is issued for a template name (<see cref="CollectInboxAbsent"/>).</summary>
    internal static bool HasCollectInbox(string template)=>!CollectInboxAbsent.Contains(template);
    /// <summary>The captured spawn profile of the TrafficOverride record (both official targets were pirate factions).</summary>
    internal const string SpawnProfile="Massacre_PirateMedium_Maint";
    /// <summary>The captured nav beacon event (pirate targets) and the client's Citizen event (EVIDENCE, client library 334925: the 48 massacre_*_playerevent
    /// resources include massacre_citizen_playerevent; the three scenarios that name the tags Citizen and Commuter also hold the MassTarget context name the
    /// captured payload fills).</summary>
    internal const string PirateEvent="massacre_pirates_001_playerevent",CitizenEvent="massacre_citizen_playerevent";
    /// <summary>
    /// The traffic profile the TrafficOverride spawn record names. EVIDENCE (client library 334925, testing_tools/mission-client-data massacre_profiles.py):
    /// the client ships 61 profiles Massacre_&lt;Tag&gt;&lt;Easy|Medium|Hard&gt;_Maint, each holding the faction tag it gives its ships (Massacre_Citizen*_Maint:
    /// Citizen, Commuter). Pirate targets keep the captured Medium profile (80001, 79996). Citizen targets (79991, 79992, the illegal state names) take
    /// Massacre_Citizen&lt;D&gt;_Maint, D by the offer's combat tier (POLICY): Easy below 3, Medium to 6, Hard above. INFERRED (not traced in the executable):
    /// that the profile's ships answer the kill objective's tag Citizen; the live check reads the "massacre.spawn" and "massacre.kill" lines.
    /// </summary>
    internal static string SpawnProfileFor(NativeMissionOffer offer)=>offer.TargetTag==NativeMassacreVariantFamily.Citizen
        ?$"Massacre_Citizen{Difficulty(offer.CombatRank)}_Maint":SpawnProfile;
    /// <summary>POLICY profile difficulty by combat tier (0..8): Easy below 3, Medium 3..6, Hard 7 and 8.</summary>
    internal static string Difficulty(int tier)=>tier<3?"Easy":tier<=6?"Medium":"Hard";
    /// <summary>The nav beacon event of the PlayerEventOverride record: the Citizen event for Citizen targets, else the captured pirate event.</summary>
    internal static string PlayerEventFor(NativeMissionOffer offer)=>offer.TargetTag==NativeMassacreVariantFamily.Citizen?CitizenEvent:PirateEvent;
    /// <summary>The tags whose spawn and kill counting are not traced yet (the live check): their issue and kill lines are logged.</summary>
    internal static bool Probed(NativeMissionOffer offer)=>offer.TargetTag is NativeMassacreVariantFamily.Citizen or NativeMassacreSkimmerFamily.Skimmer;
    /// <summary>Captured q38 = 604800 (seven days) in every official 80001 offer; the offer expiry is the same seven days.</summary>
    internal const ulong OfferSeconds=604_800;
    /// <summary>Captured: the state-3 Timeout#18 was 127/128 s after the mission entered state 3 (two runs).</summary>
    internal const long ArrivalTimerSeconds=128;
    /// <summary>Official kill counts on 30 offers: 20..72 (median 35). POLICY: drawn from these values.</summary>
    internal static readonly int[] KillCounts=[20,25,30,35,40];
    /// <summary>OWNER TEST AID (off by default): overrides the kill count of newly generated offers (1..100), so the INFERRED completion can be
    /// reached quickly in a live test.</summary>
    internal const string KillCountVariable="EDO_MASSACRE_KILLS";
    private static readonly Lazy<int?> killOverride=new(()=>int.TryParse(Environment.GetEnvironmentVariable(KillCountVariable),NumberStyles.None,CultureInfo.InvariantCulture,out var value)
        &&value is >=1 and <=100?value:null);
    /// <summary>The owner's <see cref="KillCountVariable"/> count (the Thargoid-war massacre honours it too), or null.</summary>
    internal static int? KillOverride=>killOverride.Value;

    public override string Key=>"Massacre";
    public override string Template=>"Mission_MassacreWing";
    public override ulong TemplateId=>80001;
    public override uint Category=>43;
    public override string ShortName=>"MassacreLegalWing";
    /// <summary>INFERRED (assassination turn-in: u70 0).</summary>
    public override byte TurnInU70=>0;
    /// <summary>Captured h148 0 on every massacre RPC86.</summary>
    public override byte ProgressH148=>0;
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>Generated after the first five families and the lounge (its own bound), so it never displaces their offers.</summary>
    public override int BoardPass=>2;
    private static readonly IReadOnlyList<NativeMissionObjectiveSpec> SharedObjectives=
    [
        // state 0 (captured RPC84 order), plus the target-system arrival trigger (captured RPC86 index 17 on the supercruise listener)
        new(NativeMissionListener.Ship,1,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,2,1,Kill,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,3,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,5,3,Traffic,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,16,4,PlayerEvent,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,17,5,InstantProgress,NativeMissionTransition.Progress,0,Arrived),
        new(NativeMissionListener.Ship,DiesIndex,6,Dies,NativeMissionTransition.Fail), // OWNER RULE THG-16: interceptor test offers only (Issued)
        // state 3: the same objectives and the short arrival timer
        new(NativeMissionListener.Ship,1,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Arrived),
        new(NativeMissionListener.Ship,2,1,Kill,NativeMissionTransition.Progress,Arrived),
        new(NativeMissionListener.Ship,3,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Arrived),
        new(NativeMissionListener.Ship,5,3,Traffic,NativeMissionTransition.Progress,Arrived),
        new(NativeMissionListener.Ship,16,4,PlayerEvent,NativeMissionTransition.Progress,Arrived,ScannedArrived),
        new(NativeMissionListener.Ship,18,5,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress,Arrived,Hunting),
        new(NativeMissionListener.Ship,DiesIndex,6,Dies,NativeMissionTransition.Fail,Arrived),
        // states 9 / 11: the nav beacon inbox, then back
        new(NativeMissionListener.Ship,15,0,Inbox,NativeMissionTransition.Progress,ScannedArrived),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,ScannedArrived),
        new(NativeMissionListener.Ship,0,2,InstantProgress,NativeMissionTransition.Progress,ScannedArrived,Arrived),
        new(NativeMissionListener.Ship,16,3,PlayerEvent,NativeMissionTransition.Progress,ScannedArrived),
        new(NativeMissionListener.Ship,DiesIndex,4,Dies,NativeMissionTransition.Fail,ScannedArrived),
        // state 10: hunting
        new(NativeMissionListener.Ship,1,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Hunting),
        new(NativeMissionListener.Ship,2,1,Kill,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,3,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Hunting),
        new(NativeMissionListener.Ship,5,3,Traffic,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,16,4,PlayerEvent,NativeMissionTransition.Progress,Hunting,ScannedHunting),
        new(NativeMissionListener.Ship,DiesIndex,5,Dies,NativeMissionTransition.Fail,Hunting),
        new(NativeMissionListener.Ship,15,0,Inbox,NativeMissionTransition.Progress,ScannedHunting),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,ScannedHunting),
        new(NativeMissionListener.Ship,0,2,InstantProgress,NativeMissionTransition.Progress,ScannedHunting,Hunting),
        new(NativeMissionListener.Ship,16,3,PlayerEvent,NativeMissionTransition.Progress,ScannedHunting),
        new(NativeMissionListener.Ship,DiesIndex,4,Dies,NativeMissionTransition.Fail,ScannedHunting),
        // INFERRED completion (assassination pattern)
        new(NativeMissionListener.Ship,19,0,VoiceNotification,NativeMissionTransition.Progress,Complete,Collect),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Complete),
        // INFERRED (79989's done state): the completion inbox, appended as t2 so the t0/t1 keys keep their meaning; the voice leaves this state.
        new(NativeMissionListener.Ship,CollectInboxIndex,2,Inbox,NativeMissionTransition.Progress,Complete),
        new(NativeMissionListener.GiverStation,20,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Collect),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Collect),
    ];

    // A reconnect can put the player back at the giver before the completion voice has been
    // acknowledged. Use a distinct key and keep all three existing ship keys valid.
    private static readonly IReadOnlyList<NativeMissionObjectiveSpec> WingObjectives=
        [..SharedObjectives,new(NativeMissionListener.GiverStation,20,3,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Complete)];
    // TWMassacre shares template 80001 but has separate interception and hand-in rules.
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>Key=="Massacre"?WingObjectives:SharedObjectives;
    internal bool WingHunt(NativeMissionOffer offer)=>Key=="Massacre"&&!NativeMissionTestMode.IsInterceptorOffer(offer);

    /// <summary>After completion there is no timer (INFERRED from the captured assassination: no Timeout and panel expiry 0 after the kill).</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State is Complete or Collect?null:mission.Offer.Expiry;
    /// <summary>The state-0 arrival trigger is issued only to a ship listener in the target system (captured: absent from the RPC84 listener in the
    /// giver system, present on the target system's supercruise listener). The state-3 arrival timer is issued until it elapses.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>spec switch
    {
        {Class:InstantProgress,State:0}=>InTargetSystem(mission,listener),
        {Class:EdServerMissionObjectiveCodec.VisitStation,State:Complete}=>WingHunt(mission.Offer)&&TurnInReady(mission),
        {Class:Dies}=>NativeMissionTestMode.IsInterceptorOffer(mission.Offer),
        {Class:Inbox,State:Complete}=>HasCollectInbox(TemplateFor(mission.Offer)),
        _=>true,
    };
    /// <summary>OWNER RULE (THG-16): the PlayerDies objective exists only on interceptor test offers; a PlayerDies key of any other Massacre (this family
    /// and its variants) was never issued and is refused.</summary>
    public override bool Serves(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class!=Dies||NativeMissionTestMode.IsInterceptorOffer(mission.Offer);
    /// <summary>OWNER RULE (THG-16): an interceptor mission's PlayerDies is the death itself, so it fails the mission although the commander is dead
    /// (when the death route already failed it, the key finds no mission and is closed as "no longer held", without a second penalty).</summary>
    public override bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class==Dies&&NativeMissionTestMode.IsInterceptorOffer(mission.Offer);
    /// <summary>An interceptor test preset names its tag (<see cref="NativeMissionTestMode.IsInterceptorOffer"/>); the pirate massacre names none.</summary>
    public override string? InterceptorTarget(NativeMissionOffer offer)=>NativeMissionTestMode.IsInterceptorOffer(offer)?offer.TargetTag:null;
    /// <summary>
    /// Audit E-02 (docs/missions REMAINING-2026-11-21 section 6.3 step 4): a credited Thargoid kill (PUT npc/kill, NativeCombatServices) of
    /// <paramref name="shipType"/> counts for every active hunt that names that type (<see cref="NativeMissionFamily.InterceptorTarget"/>: the TW massacre, the
    /// interceptor test presets) and still needs kills, in its target system (a test preset anywhere, as its spawns). POLICY (no official sample of the
    /// server's count): the count is kept beside the client's (<see cref="NativeMission.ServerKills"/>) and applied at the client's next kill report for the
    /// mission (<see cref="Progressed"/>: Kills = max(client reports, ServerKills)); a mission state never changes outside a client call, so the client's
    /// objectives and the server stay in step. Each source counts each kill at most once (npc/kill by its uid, the client per report), so a kill both saw counts
    /// once, in either arrival order.
    /// Known limit: a kill only the server saw followed by one only the client saw counts as one. Returns the missions counted.
    /// </summary>
    internal static int ServerKill(AccountState account,string shipType,ulong system)
    {
        if(account.NativeMissions is not {} ledger||!NativeMissionTestMode.IsInterceptorTag(shipType))return 0;
        var counted=0;
        foreach(var mission in ledger.Active)
        {
            if(mission.ServerAssigned is not null||mission.State is Complete or Collect||NativeMissionFailureChain.Done(mission)||mission.ServerKills>=mission.Offer.KillCount
                ||NativeMissionFamilies.Find(mission.Offer.Family)?.InterceptorTarget(mission.Offer)!=shipType
                ||!NativeMissionTestMode.IsInterceptorOffer(mission.Offer)&&(mission.Offer.DestinationSystem&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask))continue;
            mission.ServerKills++;counted++;
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","hunt.server-kill","A Thargoid kill of the hunted type was counted by the server.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["target"]=shipType,
                    ["serverKills"]=mission.ServerKills.ToString(CultureInfo.InvariantCulture),["kills"]=mission.Kills.ToString(CultureInfo.InvariantCulture),
                    ["killCount"]=mission.Offer.KillCount.ToString(CultureInfo.InvariantCulture)});
        }
        return counted;
    }
    private static bool InTargetSystem(NativeMission mission,string listener)=>
        NativeAssassinateFamily.ListenerSystem(listener) is {} system&&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask);

    /// <summary>
    /// POLICY: a kill objective of an earlier hunting state (0, 3 or 10) stays valid. The client fires a kill on the key it holds; when the reply to
    /// a state change (arrival, timer, nav beacon detour, the last kill) is still in flight, that key is one state behind. Rejecting it would roll
    /// back the client's reliable group, which the client retransmits unchanged. Such a kill counts while the mission is hunting and is ignored
    /// after completion; nothing else of an earlier state is accepted.
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>
        transition==1&&keyState is 0 or Arrived or Hunting&&mission.State is 0 or Arrived or ScannedArrived or Hunting or ScannedHunting or Complete or Collect;
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        switch(spec.Class)
        {
            case Kill:
                if(mission.State is Complete or Collect)return; // a late kill after the count was reached
                // RPC84 also exposes a kill key at the giver. Only a target-system listener
                // may advance 80001. The listener can lead the saved ship during a jump.
                // Timeout grace lets the client report failure, never earn a late completion.
                if(WingHunt(mission.Offer)&&(now>=mission.Offer.Expiry||!InTargetSystem(mission,listener)))return;
                // E-02 (ServerKill): the server's own count of the hunted type joins here, so a kill the client did not report (an AX zone, an
                // interdiction) is credited with the next one it does report; a kill both sources saw counts once (credited = the larger of the two counts).
                if(mission.ServerKills==0)mission.ReportedKills=Math.Max(mission.ReportedKills,mission.Kills);
                mission.ReportedKills=Math.Min(mission.Offer.KillCount,mission.ReportedKills+1);
                mission.Kills=Math.Min(mission.Offer.KillCount,Math.Max(mission.Kills,Math.Max(mission.ReportedKills,mission.ServerKills)));
                if(mission.Kills>=mission.Offer.KillCount)mission.State=Complete; // INFERRED
                if(Probed(mission.Offer))LogProbe("massacre.kill","A kill report of an untraced massacre target tag moved the kill count.",mission);
                return;
            case PlayerEvent when spec.Next is not null:
            {
                // The scanned nav beacon names the body where the pirates gather (captured panel BodyAddress "name,address").
                var name=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyName"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
                var address=context.FirstOrDefault(entry=>entry.Key.ToString()=="bodyAddress"&&entry.TypeHash==EdServerMissionContextEntry.U64Type)?.Number;
                if(name is {Length:>0 and <=128}&&!name.Any(char.IsControl)&&!name.Contains(','))mission.BodyName=name;
                if(address is {} value)mission.BodyAddress=value;
                break;
            }
        }
        if(spec.Next is {} next)
        {
            if(next==Arrived&&mission.State==0)mission.TimerBase=now;
            mission.State=next;
        }
    }
    private static readonly object probeGate=new();
    private static readonly HashSet<(ulong Mission,uint State)> probedIssues=[];
    /// <summary>
    /// The live-check line of an untraced target tag (<see cref="Probed"/>): family key, tag, state, n/N, the Citizen profile and event, the skimmer
    /// settlement's level and its skimmer groups. No names or ids. <paramref name="once"/>: once per mission and state (an issued record is written on
    /// every listener query; bounded memory, a cleared set only repeats a line).
    /// </summary>
    internal static void LogProbe(string code,string message,NativeMission mission,bool once=false)
    {
        if(once)
            lock(probeGate)
            {
                if(probedIssues.Count>=512)probedIssues.Clear();
                if(!probedIssues.Add((mission.MissionId,mission.State)))return;
            }
        var offer=mission.Offer;
        var data=new Dictionary<string,string?>{["family"]=offer.Family,["tag"]=offer.TargetTag,["state"]=mission.State.ToString(CultureInfo.InvariantCulture),
            ["kills"]=mission.Kills.ToString(CultureInfo.InvariantCulture),["total"]=offer.KillCount.ToString(CultureInfo.InvariantCulture),
            ["tier"]=offer.CombatRank.ToString(CultureInfo.InvariantCulture)};
        if(offer.TargetTag==NativeMassacreVariantFamily.Citizen){data["profile"]=SpawnProfileFor(offer);data["event"]=PlayerEventFor(offer);}
        if(offer.SettlementLevel is {} level){data["level"]=level;data["groups"]=string.Join("|",NativeSkimmerLevels.Groups(level));}
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions",code,message,data);
    }

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation. The target system is a nearby system other than the giver's (official targets were 4..9 ly away); the target
    /// faction is an Anarchy faction there when the pack lists one, else a market controller there (as the assassination). Up to two offers per
    /// giver with distinct target systems.
    /// <para>Rules from 30 official offers: TargetType Pirate (30/30); reputation = influence = 0.66 × (combat rank requirement + 1) (30/30);
    /// option 1 credits ≈ 120.7k per kill, doubled when the commander's standing with the giver is Cordial or better (fit: 20 kills 2.42M /
    /// 4.83M, 30 kills 3.64M / 7.27M, 40 kills 4.83M / 9.63M); q38 604800. Option layout "credits | reputation boost 30 | commodity" is one of
    /// the captured layouts; the other two option values are POLICY.</para>
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var interceptor=Key=="Massacre"&&context.Test?.InterceptorTag is not null;
        var targets=context.Destinations.Where(value=>(!interceptor||(value.System&FactionIdentity.SystemMask)==(context.System&FactionIdentity.SystemMask))
            &&TargetSystem(context,value.System)&&value.Faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(value.Faction.Id)
            &&value.Faction.Name.Length is >0 and <=128).GroupBy(value=>value.System).Select(group=>group.First()).ToArray();
        if(targets.Length==0)yield break;
        var start=(int)(BitConverter.ToUInt32(context.Random(4))%(uint)targets.Length);
        var cordial=context.Standing is {} standing&&standing(giver.Id)>4;
        for(var i=0;i<2&&i<targets.Length;i++)
        {
            var target=targets[(start+i)%targets.Length];
            if(context.SystemFactions?.Invoke(target.System).Where(value=>Government(value.Government)=="Anarchy"&&value.Faction.Id!=giver.Id
                &&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128).Select(value=>value.Faction).FirstOrDefault() is {} pirates)
                target=target with{Faction=pirates};
            var kills=killOverride.Value??KillCounts[BitConverter.ToUInt32(context.Random(4))%(uint)KillCounts.Length];
            // INFERRED tier (NativeMissionDifficulty) from the reward jitter draw; the reputation 0.66 x (tier + 1) and the merc coins follow it.
            var draw=BitConverter.ToUInt32(context.Random(4));
            var rank=NativeMissionDifficulty.CombatTier(draw/400);
            var reward=Math.Round((120_700.0+draw%400)*kills*(cordial?2.0:1.0));
            var commodity=NativeAssassinateFamily.RewardCommodities[BitConverter.ToUInt32(context.Random(4))%(uint)NativeAssassinateFamily.RewardCommodities.Length];
            var quantity=34+(int)(BitConverter.ToUInt32(context.Random(4))%30);
            yield return new()
            {
                Family=Key,Expiry=context.Now+(long)OfferSeconds,BaseReward=reward,Options=Options(reward,rank,commodity,quantity),KillCount=kills,
                DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
                DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
                DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,
                TargetTag=Pirate,CombatRank=rank,
            };
        }
    }
    internal static List<NativeMissionOption> Options(double reward,int rank,string commodity,int quantity)
    {
        var nominal=Math.Round(0.66*(rank+1),6);
        return
        [
            new(){Credits=reward,Reputation=nominal,Influence=nominal,Boost=0},
            new(){Credits=Math.Round(reward*0.685),Reputation=30,Influence=nominal,Boost=1},
            new(){Credits=Math.Round(reward*0.97),Reputation=nominal,Influence=nominal,Boost=3,Commodity=commodity,CommodityQuantity=quantity},
        ];
    }
    /// <summary>The reward option block in the captured order (offer and panel params).</summary>
    private static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
    {
        string V(double value,int option,bool boosted)=>$"{F6(value)}+{option}+{(boosted?1:0)}";
        var state=NativeMissionFamily.StateEffect(offer);
        for(var i=0;i<offer.Options.Count;i++)
        {
            var o=offer.Options[i];var n=i+1;
            var reward=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_REWARD;",V(o.Credits,n,o.Boost==0),3,0);
            var effect=new EdServerMissionParam("$MissionUtil_State_Effect;",$"{state}+{n}+0",36,0);
            var rep=new EdServerMissionParam("$MissionUtil_Reputation_Effect;",V(o.Reputation,n,o.Boost==1),34,0);
            var inf=new EdServerMissionParam("$MissionUtil_Influence_Effect;",V(o.Influence,n,o.Boost==2),35,0);
            EdServerMissionParam[] ordered=o.Boost switch
            {
                1=>[rep,reward,effect,inf],
                3=>[new("$MISSIONUTIL_CONTRACT_CARGO_TYPE_REWARD;",$"{o.Commodity},${o.Commodity}_Name; ({o.CommodityQuantity}) +{n}+1",43,0),
                    new("",$"{o.CommodityQuantity}+{n}+1+0+{o.Commodity}",49,0),reward,effect,rep,inf],
                NativeMissionRewards.MaterialBoost=>[..NativeMissionRewards.MaterialRecords(o,n),reward,effect,rep,inf],
                _=>[reward,effect,rep,inf],
            };
            foreach(var p in ordered)yield return p;
        }
    }
    private static EdServerMissionParam TargetType(NativeMissionOffer offer)=>NativeMissionTestMode.IsInterceptorOffer(offer)
        ?new("$MissionUtil_Contract_Target_Type;",offer.TargetTag,1,1)
        :new("$MissionUtil_Contract_Target_Type;","MissionUtil_FactionTag_"+offer.TargetTag,0,1);
    /// <summary>The captured offer params: target block (types 1, 0, 4, flag 1), route, time, rank, warning and tip, wing hint (66), the options,
    /// then the wing-share note (67).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
        TargetType(offer),
        new("$MissionUtil_Contract_Kills_Required;",offer.KillCount.ToString(CultureInfo.InvariantCulture),4,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),
        new("","Mission_HostileShips_Warning",41,0),
        new("","Mission_FSDInterdictor_Tip",40,0),
        new("","MissionUtil_Contract_WingRecommended",66,0),
        ..OptionParams(offer),
        new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0),
    ];
    /// <summary>The captured variable list (30/30 official 80001 offers, in order). The destination and alternative station are a station of the
    /// target system; altFactionToKill names the giver (captured).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#targettype={(NativeMissionTestMode.IsInterceptorOffer(offer)?offer.TargetTag:$"$MissionUtil_FactionTag_{offer.TargetTag};")}:#killcount={offer.KillCount.ToString(CultureInfo.InvariantCulture)}:#minorFaction={offer.GiverName}"
        +$":#factionToKill={offer.DestinationFactionName}:#altFactionToKill={offer.GiverName}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={offer.DestinationMarketName}:#altDestinationStationSystemName={offer.DestinationSystemName}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
        +Contact(offer);
    /// <summary>Captured q38 604800. A test-mode offer shows the time it really has left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>offer.TestMode?(ulong)Math.Max(0,offer.Expiry-now):OfferSeconds;
    /// <summary>Test mode: the nearest other system with an Anarchy faction (<see cref="NativeMissionTestTarget.PirateSystem"/>).</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.PirateSystem;
    /// <summary>
    /// Test mode: <see cref="NativeMissionTestMode.MassacreKills"/> kills unless <see cref="KillCountVariable"/> is set (the owner's count wins), and the
    /// expiry. The reward is the offer's own formula on the new count: the drawn per-kill rate (× 2 when Cordial) times the kills.
    /// </summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(offer.Family=="Massacre"&&settings.InterceptorTag is {} tag)offer.TargetTag=tag;
        if(killOverride.Value is null&&offer.KillCount>0&&offer.KillCount!=NativeMissionTestMode.MassacreKills)
        {
            var reward=Math.Round(offer.BaseReward/offer.KillCount*NativeMissionTestMode.MassacreKills);
            var commodity=offer.Options[2];
            offer.KillCount=NativeMissionTestMode.MassacreKills;offer.BaseReward=reward;
            offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
        }
        return true;
    }

    // ---------------------------------------------------------------- objectives (layouts of the captured runs, catalogue grammars)
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)=>Objective(mission,spec,"");
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)
        =>BuildObjective(mission,spec,listener,false);
    internal EdServerMissionBitField BuildObjective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener,bool killReply)
    {
        var offer=mission.Offer;
        var targetSuperpower=offer.DestinationSuperpower==0?FactionIdentity.Independent:offer.DestinationSuperpower;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:
                return spec.Index==18?EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+ArrivalTimerSeconds),1)
                    :EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1);
            case InstantProgress or VoiceNotification or Dies:return new EdServerMissionBitWriter().ToBitField();
            case Kill:
                // Captured: target faction, faction tag, giver faction (the client's same-giver grouping key), scope [target system].
                return new EdServerMissionBitWriter().U64(InterceptorTarget(offer) is not null?ulong.MaxValue:offer.DestinationFaction)
                    .Text(offer.TargetTag).U64(offer.GiverFaction).Count(1).U64(offer.DestinationSystem).ToBitField();
            case Traffic:
            {
                var w=new EdServerMissionBitWriter();
                // Recorded normal-space kill replies usually carry an empty spawn list.
                // A refresh, transition to supercruise or new listener can request traffic again.
                var hold=killReply&&WingHunt(offer)&&listener.Contains("-normal:",StringComparison.Ordinal);
                var spawn=!hold&&InterceptorTarget(offer) is null&&(mission.State is 0 or Arrived or Hunting)&&InTargetSystem(mission,listener);
                w.Count(spawn?1:0);
                if(spawn)
                {
                    w.U64(mission.MissionId).U32(uint.MaxValue).Text(SpawnProfileFor(offer)).U64(offer.DestinationFaction).Text(offer.DestinationFactionName)
                        .U64(targetSuperpower).U32(1).U32(BitConverter.SingleToUInt32Bits(4f)).U32(BitConverter.SingleToUInt32Bits(1f)).Text("").Bool(false).Bool(false).Bool(false);
                    if(Probed(offer))LogProbe("massacre.spawn","The spawn record of an untraced massacre target tag was issued in the target system.",mission,once:true);
                }
                // The second u64 was a process-local value in the captures (meaning unknown; the assassination writes the target system the same
                // way). i64 0, 11482310, 94 as captured in both runs.
                w.U64(mission.MissionId).U64(offer.DestinationSystem).U64(0).U64(11_482_310).U64(94).Count(1).U64(offer.DestinationSystem);
                return w.ToBitField();
            }
            case PlayerEvent:
                if(InterceptorTarget(offer) is not null)
                    return new EdServerMissionBitWriter().Count(0).U64(mission.MissionId).Count(1).U64(offer.DestinationSystem).Bool(true).ToBitField();
                return new EdServerMissionBitWriter().Count(1).Text(PlayerEventFor(offer)).U32(BitConverter.SingleToUInt32Bits(5f)).Count(1)
                    .Text("MassTarget").U64(offer.DestinationFaction).Text(offer.DestinationFactionName).U64(targetSuperpower).U32(1).U64(mission.MissionId)
                    .U32(uint.MaxValue).Text("").U32(BitConverter.SingleToUInt32Bits(4f)).Bool(false).Bool(false).U32(uint.MaxValue)
                    .U64(mission.MissionId).Count(1).U64(offer.DestinationSystem).Bool(true).ToBitField();
            case Inbox when spec.State==Complete:return CollectInbox(mission,spec);
            case Inbox:
            {
                var template=TemplateFor(offer);var words=ContactWords(offer);
                var w=new EdServerMissionBitWriter();
                w.U64(mission.MissionId).U32(spec.Index).Text(template+"_NavBeaconScanned").Params([]);
                w.U64(CategoryOf(offer)).Text(template+"_NavBeaconScanned_Title").Text(template+"_Name").Bool(false).Bool(false);
                w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
                w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
                // A u32 unique per mission in the capture (meaning unknown): derived from the offer hash, as for the other inboxes.
                return w.U32(offer.Hash|0x8000_0000).Text("").ToBitField();
            }
            case EdServerMissionObjectiveCodec.Panel:return Panel(mission);
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Params=[..OptionParams(offer),..Optional()],Kind=2,Category=CategoryOf(offer),StationFaction=offer.GiverFaction,
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Massacre objective class is not served.");
        }
    }
    private static EdServerMissionParam[] Optional()=>
        [new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1)];
    /// <summary>The panel params (captured order, identical in states 0, 3, 9, 10 and 11 but for the kill count and the scanned body).</summary>
    private static IReadOnlyList<EdServerMissionParam> PanelParams(NativeMission mission)
    {
        var offer=mission.Offer;
        var body=mission.BodyName is {Length:>0} name?$"{name},{mission.BodyAddress.ToString(CultureInfo.InvariantCulture)}":",0";
        return
        [
            TargetType(offer),
            new("$MissionUtil_SidePanel_Kills_Made;",$"$MissionUtil_SidePanel_Kills_Made_Value:#KillsMade=&{mission.Kills.ToString(CultureInfo.InvariantCulture)}:#TotalKills=&{offer.KillCount.ToString(CultureInfo.InvariantCulture)};",2,1),
            new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),
            new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
            TimeLeft(offer.Expiry),
            new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
            new("$MissionUtil_Contract_BodyAddress;",body,33,0),
            ..OptionParams(offer),
        ];
    }
    /// <summary>
    /// The captured massacre panel (catalogue MissionExternalPanelEntry): name, description, abandon text, expiry, mission id, params, systems
    /// [target], markets [], category (u64), u8 1, the same params again, bools 0/0, u32 3, u8 0, "", short name. The codec's panel writer
    /// cannot carry the second params list, so it is written here. INFERRED after completion: the route back to the giver and expiry 0.
    /// </summary>
    /// <summary>The panel description key after the count is reached (states 4 and 16): "_CollectReward_description" ("Collect your reward ..."). EVIDENCE: the
    /// 79989 collect panel uses that key, and every served massacre name has it in EN and RU (client 334925, checked 2026-11-23); INFERRED for these templates.</summary>
    protected virtual string CompletedDescription(NativeMissionOffer offer)=>TemplateFor(offer)+"_CollectReward_description";
    /// <summary>The completion inbox (INFERRED: the captured 79989 inbox#8 layout, <see cref="NativeMassacreConflictFamily"/>): the mission, the objective index,
    /// "_CollectRewardInbox_001" with the route back to the giver, the category, title and name keys, the giver contact and giver record, then a u32 unique
    /// per mail (meaning unknown; POLICY from the offer hash, another salt than the nav beacon inbox) and "".</summary>
    private EdServerMissionBitField CollectInbox(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);var key=template+"_CollectRewardInbox_001";var words=ContactWords(offer);
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(spec.Index).Text(key).Params(ReturnRoute(offer));
        w.U64(CategoryOf(offer)).Text(key+"_Title").Text(template+"_Name").Bool(false).Bool(false);
        w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32((offer.Hash^0x2C1B_3C6Du)&0x7FFF_FFFF).Text("").ToBitField();
    }
    /// <summary>The route back to the giver (station, market, system), as the completed panel lists it.</summary>
    internal static EdServerMissionParam[] ReturnRoute(NativeMissionOffer offer)=>
    [
        new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
        new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
    ];
    private EdServerMissionBitField Panel(NativeMission mission)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        var complete=mission.State is Complete or Collect;
        IReadOnlyList<EdServerMissionParam> parameters=complete
            ?[..OptionParams(offer),..ReturnRoute(offer)]
            :PanelParams(mission);
        var w=new EdServerMissionBitWriter();
        w.Text(template+"_name").Text(complete?CompletedDescription(offer):template+"_description").Text("MISSIONUTIL_SIDEPANEL_ABANDON_MISSION");
        w.U64(complete?0:(ulong)offer.Expiry).U64(mission.MissionId).Params(parameters);
        w.Count(1).U64(complete?offer.GiverSystem:offer.DestinationSystem);
        if(complete)w.Count(1).U64(offer.GiverMarket);else w.Count(0);
        w.U64(CategoryOf(offer)).U8(1).Params(parameters).Bool(false).Bool(false).U32(3).U8(0).Text("").Text(ShortName);
        return w.ToBitField();
    }

    // ---------------------------------------------------------------- results
    public override bool TurnInReady(NativeMission mission)=>
        (mission.State==Collect||mission.State==Complete&&WingHunt(mission.Offer))
        &&mission.Offer.KillCount>0&&mission.Kills>=mission.Offer.KillCount;
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>
    /// A pirate massacre is mercenary work (NativeMercCoinPolicy): its turn-in pays the policy's pirate-mission coins scaled by the offer's combat
    /// rank, once per ten required kills (at least once). POLICY (owner request: coins for pirate-kill missions).
    /// </summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>
        mission.Offer.TargetTag==Pirate?policy.PirateMission(mission.Offer.CombatRank)*Math.Max(1,mission.Offer.KillCount/10):0;
    /// <summary>INFERRED (assassination RPC87): [target faction down, giver up].</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
    [
        (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,true),
        (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
    ];
    /// <summary>Captured abandons (four): the giver alone, u8 4.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
