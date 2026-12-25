using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The reactions of the two RPC145 mission encounters whose missions wait on them (ENCOUNTER-TEMPLATES.md), driven by the client's RPC138 reports.
/// The recorded opaque shapes (the onslaught's timed start events, the assassination target's spawn candidates and target tag) come from the private
/// template (<see cref="ScenarioEncounterTemplate"/>); everything here is built from game constants (strings exactly as the official server sent them).
/// <para>EVIDENCE ME_SpawnAssTarget (80009, one official run 2026-10-31): after the opener a k146 spawn request {sL 0 [mission, missionAISeed_&lt;seed&gt;],
/// sL 14 [a spawn location class], the AI profile lists, idL 6 [seed], idL 12 [mission]}; the client answered in its next report with a root state
/// k48 {Ids 2 = that event's message, Bytes 30 = 0 failed / 1 spawned}; on 0 the server sent the next candidate (Admin, then Exterior); on 1 the report
/// carried the spawned object (bag Ids 2 = the message, Strings 10 = its <c>$npc_name_decorate:#name=...;</c>). Then the target tag k9 {Ids 8 = the
/// object} and the objectives k15 (shared + primary, <c>$LUASC_Mission_Objective_Assassination; </c> + that name). An object state k6 on the target
/// (it aggroed) → k16 AssassinationTargetAggro {Ids 1, 5 = commander, 11 = mission}: the mission's ProgressOnEventRecieved "AssassinationTargetAggro&amp;id".
/// An object state k0 on the target (killed) → k33 ObjectiveComplete and k15 (assassination objectives complete, leave objectives open); 1 s later
/// the primary leave objective again with the commander.</para>
/// <para>EVIDENCE ME_Onslaught (80059, one official run 2026-11-10): after the opener k130 (empty), +3 s k124 and k16 DisableHumanoidReinforcements
/// (template), +6 s the objectives k15 (primary + shared <c>$LUASC_Mission_Objective_Onslaught;</c>, bytes 1/1/6, number A = kills as a float, C = 12f).
/// Each counted kill re-sent them with the new count (12 of 13 recorded kills counted: every report object state k0 whose killer, Ids 1, was the
/// commander on a 'Humanoid' object of the settlement faction; the skimmer kill did not count). At 12: k33 ObjectiveComplete, k16 MassacreComplete
/// {Ids 1, 5 = commander, 11 = mission} (the mission's ProgressOnEventRecieved "MassacreComplete&amp;id"), k15 complete (bytes 1/2/6); 1 s later the
/// leave objectives. No waves: the server sent no spawn for the onslaught; the defenders are the settlement's own population.</para>
/// <para>EVIDENCE (both): a report state k29 {Strings 46 PlayerLeavesSettlement} after the completion → k33 and k15 (leave objectives complete);
/// 3 s (assassination) and 6 s (onslaught) later the server stopped the encounter (RPC149).</para>
/// <para>POLICY: replies ride on the next channel call (official: the server's own 1-2 s tick); the 2 s re-send of the primary objective reference
/// (no objects) and the k84 sent after the stop are not sent; the kill target 12 is the one recorded run's (the mission has no count); a kill counts
/// when the faction is unknown (no Generate_Encounters parent C, no bag faction); the target counts as killed on any k0 state on it; the stop
/// follows the leave after <see cref="StopAfterLeaveMilliseconds"/>.</para>
/// <para>POLICY (never recorded), small settlements: the onslaught completes at <see cref="OnslaughtKills"/> counted kills, or earlier by
/// <see cref="FallbackDue"/>: at least <see cref="FallbackMinimumKills"/> counted kill, every settlement-faction humanoid the client reported in this
/// settlement is dead, and none first appeared in the last <see cref="FallbackQuietMilliseconds"/>. Humanoids and deaths are remembered per settlement
/// from every report (<see cref="Settlement"/>, kept by the authority from before the RPC145 too), so a kill counts when its object was typed Humanoid
/// in any report, earlier or at the kill.</para>
/// <para>SETTLEMENT PEOPLE ("contacts" template member, ENCOUNTER-TEMPLATES.md). EVIDENCE ME_Delivery_Contact (one official run 2026-10-31, the 80092 NPC
/// smuggle contact): after the opener a k146 spawn request (location class MissionContactSpawn, the request's seed and mission); the client's k48 {30 = 1}
/// and the spawned object (bag Ids 2 = that message, Strings 10 its decorated name); then k117, k135 Legal_Callout and k140 MissionContact_ItemReceiver
/// {the item, the mission, Ids 21 = the contact} (template "targetEvents") and the objectives k15 (primary <c>$LUASC_Mission_Objective_DeliverToContact_Item; </c>
/// + the name, shared <c>$LUASC_Mission_SharedObjective_Meet_Contact;</c>, <c>$MissionType_Smuggle;</c> = the request's MissionTypeStringFamily). The
/// hand-over is the client's root state k10 {Strings 11 <c>MissionAccept:&lt;mission id&gt;</c>, Ids 1 commander, 3 avatar}: then k16 DeliveryAccepted
/// {Ids 1, 5 commander, 11 mission} (the mission's ProgressOnEventRecieved "DeliveryAccepted&amp;id"; its RPC85 followed 0.3 s later), k121 {Ids 21 the
/// contact} (template "handover"), k33 ObjectiveComplete {Signed 6 = 0} and k15 complete; 1 s later the leave objectives; the leave k29 → k33 {6 = 1} and
/// k15; RPC149 3 s later.</para>
/// <para>EVIDENCE Encounter_RespawnMissionGiver (one run, the same job's return): 11 s after the opener a k146 whose sL 20 is the giver's creation data
/// (the request's MissionGiverOverride, unescaped) and sL 0 empty; k48 {30 = 1} and the object; then k142 PR_Mission_Contact, k117 {21 the giver,
/// 24 commander} and k140 MissionGiver {19 request B, 21 the giver}; k117 again every second until the leave (the hand-in is a mission conversation).</para>
/// <para>EVIDENCE Encounter_SpawnMissionGiver (18 starts in 6 private sessions): the server starts it itself (RPC148 at the parent's request position)
/// 12-26 s after a Generate_Encounters parent started, with or without a mission (a settlement in Alert under a defence encounter got none, 1 of 1);
/// 12-13 s later k79 {MissionGeneric, MissionGiver, Ids 19 = the parent's B, 21 = a settlement humanoid the client reported with the tag
/// potentialencountermissiongiver (18 of 18)}; the client answers with root state k35 {30 = 1 / 0, Ids 2 = the k79 message, 21 = the NPC}. On 1: k142
/// PR_Mission_Contact[_n] and k117, then k117 every second until the leave. On 0: RPC149 2-4 s later and a new start with another NPC 1-4 s
/// after it (4 of 18; one more got no answer and was stopped about 40 s later). Most starts had no k84 opener (15 of 18).</para>
/// <para>POLICY (people): replies ride on the next channel call (k117 with the first call at least <see cref="RepeatMilliseconds"/> after the last:
/// its acknowledgement comes sooner, so it follows the about 3 s report cadence; official every second); the mission giver starts <see cref="GiverStartMilliseconds"/> after the parent's opener, at most <see cref="MaximumGiverStarts"/>
/// times per parent, with a candidate chosen by a hash of the parent and NPC ids (official choice rule UNKNOWN), no opener; a promotion without an
/// answer for <see cref="PromoteTimeoutMilliseconds"/> fails like a refused one; a giver whose NPC dies before its promotion stops like a refused
/// one (a death after the promotion waits for the k35 result or the timeout);
/// a contact that dies before the hand-over sends k16 DeliveryFailed (never recorded: the mission listens for it and nothing else would fire it).</para>
/// <para>EVIDENCE (client script Encounter_SpawnMissionGiver, 334925): the script waits for no ObjectDied and ends only when the giver request
/// returns 0 or less (refused, unanswered); after a held result it runs until the parent stops. A held giver is therefore never stopped or replaced
/// before the leave, also not when it dies (log step <c>giver.dead.held</c>) or an onslaught or assassination starts. The exception is a defence
/// (<see cref="Defence"/>): its script clears the givers itself, so the server stops them too (LocalScenarioAuthority.StopGivers).</para>
/// </summary>
internal static class EncounterScenarioScript
{
    internal const string Assassination="ME_SpawnAssTarget",Onslaught="ME_Onslaught",Contact="ME_Delivery_Contact",Respawn="Encounter_RespawnMissionGiver",
        Giver="Encounter_SpawnMissionGiver",Parent="Generate_Encounters";
    /// <summary>POLICY (one recorded run): the onslaught's kill target (official objective number C 12f).</summary>
    internal const int OnslaughtKills=12;
    /// <summary>POLICY: the small-settlement fallback (<see cref="FallbackDue"/>).</summary>
    internal const int FallbackMinimumKills=1;
    internal const long FallbackQuietMilliseconds=60_000;
    /// <summary>EVIDENCE delays (riding on the next call): onslaught objectives after the opener, the leave follow-up after the completion, the stop
    /// after the leave.</summary>
    internal const long OnslaughtObjectivesMilliseconds=6000,FollowUpMilliseconds=1000,StopAfterLeaveMilliseconds=3000;
    /// <summary>Bounds: humanoid objects (and twice as many deaths) remembered per settlement, the reported target name length.</summary>
    internal const int MaximumHumanoids=1024,MaximumTargetName=256;
    /// <summary>POLICY: a spawn request without its person after this time is logged once (nothing is sent). EVIDENCE: 334925 answered after 0.4 to 2.9 s.</summary>
    internal const long SpawnQuietMilliseconds=15_000;
    /// <summary>EVIDENCE delays of the settlement people (POLICY where noted): k117 repeat (1 s), the giver's promotion after its start (12.2-13.3 s),
    /// the giver start after the parent's opener (POLICY 15 s; 12.4-26 s after the parent's RPC148), the stop after a refused promotion (2-4 s), the
    /// next start after that stop (0.9-4.3 s), the promotion timeout (POLICY; one unanswered promotion was stopped about 40 s later).</summary>
    internal const long RepeatMilliseconds=1000,PromoteMilliseconds=12_500,GiverStartMilliseconds=15_000,GiverStopMilliseconds=2000,GiverRetryMilliseconds=2000,
        PromoteTimeoutMilliseconds=40_000;
    /// <summary>POLICY: a giver whose promotion never went out (never subscribed, or its promotion could not be built) is stopped this long after its start.</summary>
    internal const long GiverStallMilliseconds=30_000;
    /// <summary>POLICY: no settlement giver while one of these encounters is live (the defenders or the target must not include a friendly giver;
    /// EVIDENCE for the defence: a defended settlement got none, 1 of 1).</summary>
    internal static bool Hostile(string name)=>Defence(name)||name is Onslaught or Assassination;
    /// <summary>The defence encounters (ME_Defence_Cargo, ME_Defence_Cargo_Illegal): their client script clears the settlement's mission givers (k149
    /// ClearEncounterMissionGivers) and despawns citizens, so a held giver does not survive them either.</summary>
    internal static bool Defence(string name)=>name.StartsWith("ME_Defence",StringComparison.Ordinal);
    /// <summary>POLICY: mission giver starts per parent (EVIDENCE: up to 3 tries before one held).</summary>
    internal const int MaximumGiverStarts=4;
    private const string GiverTag="potentialencountermissiongiver",MissionTag="mission",Handover="MissionAccept:";
    // POLICY: a wanted person turns hostile when scanned, and a policeman is on duty. The official Encounter_SpawnMissionGiver builds a list without both but
    // then picks from the full one (client script); of 19 recorded promotions 4 went to a 'criminal'.
    private static readonly string[] NeverGivers=["criminal","policehumanoid"];
    private const string ContactShared="$LUASC_Mission_SharedObjective_Meet_Contact;",ContactPrimary="$LUASC_Mission_Objective_DeliverToContact_";
    private const byte RequesterKey=5,CounterKey=15;
    internal const string Leave="PlayerLeavesSettlement",Humanoid="Humanoid";
    internal const string PrimaryPrefix="$LUASC_Mission_PrimaryObjective_Prefix;",SharedPrefix="$LUASC_Mission_SharedObjective_Prefix;";
    internal const string LeavePrimary="$LUASC_Mission_Objective_LeaveSettlement;",LeaveShared="$LUASC_Mission_SharedObjective_LeaveSettlement;";
    private const string CitizenTag="citizenhumanoid",AiTag="aihumanoid";
    private const string AssassinationObjective="$LUASC_Mission_Objective_Assassination;",OnslaughtObjective="$LUASC_Mission_Objective_Onslaught;";
    private const string AssassinationType="$MissionType_Assassination;",OnslaughtType="$MissionType_Onslaught;";

    internal enum Kind{None,Assassination,Onslaught,Contact,Respawn,Giver,Defence,Item,Signal}
    internal enum SpawnState{Idle,Pending,Failed,Spawned,Exhausted}
    internal static Kind For(string name)=>name switch{Assassination=>Kind.Assassination,Onslaught=>Kind.Onslaught,Contact=>Kind.Contact,Respawn=>Kind.Respawn,
        Giver=>Kind.Giver,DefenceEncounterScript.Name=>Kind.Defence,_ when ItemEncounterScript.Served(name)=>Kind.Item,_=>Kind.None};

    /// <summary>The values a contact encounter takes from its RPC145 override text (never from a recording): the delivered item
    /// (MicroResourceNameOverride), the mission type (StringNameOveride MissionTypeStringFamily), the item type (dynamicOverride itemType) and the giver's
    /// creation data (MissionGiverOverride EncounterMissionGiverCreationData, XML-unescaped); null when absent or out of bounds.</summary>
    internal sealed record RequestTexts(string? Item,string? MissionType,string? ItemType,string? Giver)
    {
        internal static readonly RequestTexts None=new(null,null,null,null);
        /// <summary>The defence's cargo sled contents (EncounterCargoSledContentsOverride CargoSledContents: EscapePod, StandardCanister, LiquidCanister).</summary>
        internal string? Contents{get;init;}
    }
    internal static RequestTexts Texts(string overrides)
    {
        if(overrides.Length>EdServerScenarioChannelCodec.MaximumText)return RequestTexts.None;
        string? Data(string element,string label,string pattern,int bound)
        {
            try
            {
                var m=Regex.Match(overrides,$"<{element}>\\s*<label>{label}</label>\\s*<data>({pattern})</data>",RegexOptions.Singleline|RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(50));
                if(!m.Success)return null;
                var value=System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                return value.Length is >0&&value.Length<=bound&&value.All(c=>c is >=' ' and <=(char)0xFF)?value:null;
            }
            catch(RegexMatchTimeoutException){return null;}
        }
        return new(Data("MicroResourceNameOverride","deliveryResourceName","[A-Za-z0-9_]{1,128}",ScenarioReplayTemplates.MaximumItem),
            Data("StringNameOveride","MissionTypeStringFamily","[A-Za-z0-9_]{1,64}",64),Data("dynamicOverride","itemType","[A-Za-z0-9_]{1,32}",32),
            Data("MissionGiverOverride","EncounterMissionGiverCreationData","[^<]{1,"+(6*ScenarioReplayTemplates.MaximumGiver).ToString(System.Globalization.CultureInfo.InvariantCulture)+"}",
                ScenarioReplayTemplates.MaximumGiver))
            {Contents=Data("EncounterCargoSledContentsOverride","CargoSledContents","[A-Za-z0-9_]{1,32}",32)};
    }

    /// <summary>The AiOverride nameSeed of an RPC145 override text (INFERRED from the one run: it equals the k146 seed), or null (also when the
    /// bounded match times out).</summary>
    internal static uint? Seed(string overrides)
    {
        if(overrides.Length>EdServerScenarioChannelCodec.MaximumText)return null;
        try
        {
            return Regex.Match(overrides,"<AiOverride>.*?<nameSeed>\\s*([0-9]{1,10})\\s*</nameSeed>",RegexOptions.Singleline|RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(50)) is {Success:true} m&&uint.TryParse(m.Groups[1].Value,out var seed)?seed:null;
        }
        catch(RegexMatchTimeoutException){return null;}
    }

    /// <summary>A reported humanoid: its bag faction (0 unknown), when it was first reported and whether its tags (bag string list 0) offer it as a
    /// mission giver (potentialencountermissiongiver, not a mission's own NPC, not wanted and not police).</summary>
    internal readonly record struct Npc(ulong Faction,long FirstSeen)
    {
        internal bool Giver{get;init;}
        /// <summary>Tags (bag string list 0): an AI humanoid (aihumanoid) and a citizen (citizenhumanoid), for the defence's team management.</summary>
        internal bool Ai{get;init;}
        internal bool Citizen{get;init;}
        /// <summary>Tagged scavenger (an offline settlement's scavengers, <see cref="ParentScavengerScript"/>).</summary>
        internal bool Scavenger{get;init;}
    }
    /// <summary>
    /// The humanoids and deaths the client reported in the current settlement (kept by the authority from every report, cleared on leave; immutable,
    /// so a rolled-back group forgets its part). <see cref="Full"/>: a bound was hit, so the fallback is off.
    /// </summary>
    internal sealed record Settlement(ImmutableDictionary<ulong,Npc> Humanoids,ImmutableHashSet<ulong> Dead,bool Full)
    {
        internal static readonly Settlement Empty=new(ImmutableDictionary<ulong,Npc>.Empty,ImmutableHashSet<ulong>.Empty,false);
        /// <summary>The level objects the item scripts look for (report groups: id and lowercase tag names; <see cref="ItemEncounterScript.Remembered"/>).</summary>
        internal ImmutableDictionary<ulong,ImmutableArray<string>> Objects{get;init;}=ImmutableDictionary<ulong,ImmutableArray<string>>.Empty;
        /// <summary>The distinct group tag names reported here (lowercase, at most <see cref="MaximumTags"/>): logged when an item script finds no object.</summary>
        internal ImmutableHashSet<string> Tags{get;init;}=ImmutableHashSet<string>.Empty;
    }
    internal const int MaximumTags=64;
    /// <summary>Folds one report into the settlement memory: objects typed Humanoid (bag Strings 1) with their faction (Ids 6), deaths (object state
    /// k0, root state k42 {Ids 21}).</summary>
    internal static Settlement Remember(Settlement settlement,ScenarioReport report,long now)
    {
        var humanoids=settlement.Humanoids;var dead=settlement.Dead;var full=settlement.Full;var objects=settlement.Objects;var seenTags=settlement.Tags;
        foreach(var g in report.Groups)
        {
            foreach(var name in g.Names)if(seenTags.Count<MaximumTags&&name.Length is >0 and <=64)seenTags=seenTags.Add(name.ToLowerInvariant());
            if(g.Id is 0 or ulong.MaxValue||objects.ContainsKey(g.Id)||!g.Names.Any(n=>ItemEncounterScript.Remembered(n.ToLowerInvariant())))continue;
            if(objects.Count>=ItemEncounterScript.MaximumLevelObjects)break;
            objects=objects.Add(g.Id,[..g.Names.Select(n=>n.ToLowerInvariant())]);
        }
        foreach(var o in report.Objects)
        {
            if(o.Bag.Strings.FirstOrDefault(e=>e.Key==1).Value!=Humanoid)continue;
            var faction=o.Bag.Ids.FirstOrDefault(e=>e.Key==6).Value;
            var tags=o.Bag.StringLists.FirstOrDefault(e=>e.Key==0).Value;
            bool? giver=tags is null?null:tags.Contains(GiverTag,StringComparer.Ordinal)&&!tags.Contains(MissionTag,StringComparer.Ordinal)
                &&!tags.Any(tag=>NeverGivers.Contains(tag,StringComparer.OrdinalIgnoreCase));
            bool? ai=tags?.Contains(AiTag,StringComparer.Ordinal),citizen=tags?.Contains(CitizenTag,StringComparer.Ordinal),
                scavenger=tags?.Contains(ParentScavengerScript.ScavengerTag,StringComparer.Ordinal);
            if(humanoids.TryGetValue(o.Key,out var known))
            {
                var updated=known with{Faction=known.Faction==0?faction:known.Faction,Giver=giver??known.Giver,Ai=ai??known.Ai,Citizen=citizen??known.Citizen,
                    Scavenger=scavenger??known.Scavenger};
                if(updated!=known)humanoids=humanoids.SetItem(o.Key,updated);
                continue;
            }
            if(humanoids.Count>=MaximumHumanoids){full=true;continue;}
            humanoids=humanoids.Add(o.Key,new(faction,now){Giver=giver??false,Ai=ai??false,Citizen=citizen??false,Scavenger=scavenger??false});
        }
        var deaths=report.Objects.Where(o=>o.States.Any(s=>s.Kind==0)).Select(o=>o.Key)
            .Concat(report.States.Where(s=>s.Kind==42).SelectMany(s=>s.Bag.Ids.Where(e=>e.Key==21).Select(e=>e.Value)));
        foreach(var key in deaths)
        {
            if(dead.Contains(key))continue;
            if(dead.Count>=2*MaximumHumanoids){full=true;continue;}
            dead=dead.Add(key);
        }
        return humanoids==settlement.Humanoids&&dead==settlement.Dead&&full==settlement.Full&&objects==settlement.Objects&&seenTags==settlement.Tags?settlement:new(humanoids,dead,full){Objects=objects,Tags=seenTags};
    }
    /// <summary>
    /// POLICY small-settlement completion: at least <see cref="FallbackMinimumKills"/> counted kills, the settlement-faction humanoids the client
    /// reported (every humanoid when the faction is unknown) are all dead, none first appeared in the last <see cref="FallbackQuietMilliseconds"/>,
    /// and the memory is complete (not <see cref="Settlement.Full"/>).
    /// </summary>
    /// <summary>
    /// POLICY: the settlement NPC a new mission giver promotes: a living reported humanoid offered as a giver (EVIDENCE: 18 of 18 promoted NPCs carried
    /// potentialencountermissiongiver), not excluded (refused before) and not another live encounter's person (<paramref name="taken"/>: a contact, a
    /// respawned giver, an assassination target); among them the lowest hash of the parent and NPC ids (the official choice rule is UNKNOWN). 0: none.
    /// </summary>
    internal static ulong GiverCandidate(Settlement settlement,ulong parent,IReadOnlyCollection<ulong> excluded,IReadOnlyCollection<ulong> taken)=>settlement.Humanoids
        .Where(h=>h.Value.Giver&&!settlement.Dead.Contains(h.Key)&&!excluded.Contains(h.Key)&&!taken.Contains(h.Key))
        .Select(h=>h.Key).OrderBy(key=>(key*0x9E37_79B9_7F4A_7C15UL)^parent).ThenBy(key=>key).FirstOrDefault();

    internal static bool FallbackDue(Run run,Settlement settlement,long now)
    {
        if(run.Kills.Count<FallbackMinimumKills||settlement.Full)return false;
        var faction=settlement.Humanoids.Where(h=>run.Faction==0||h.Value.Faction==run.Faction).ToArray();
        return faction.Length>0&&faction.All(h=>settlement.Dead.Contains(h.Key))&&now-faction.Max(h=>h.Value.FirstSeen)>=FallbackQuietMilliseconds;
    }

    /// <summary>One encounter's state (immutable: the authority forks it with the reliable group).</summary>
    internal sealed record Run(Kind Script,ulong Mission,uint? Seed,ulong Faction,IReadOnlyList<ScenarioEventTemplate> Spawns,ScenarioEventTemplate? TargetTag)
    {
        internal int NextSpawn{get;init;}
        internal ulong SpawnMessage{get;init;}
        internal long ContactRequestedAt{get;init;}=-1;
        /// <summary>When the last spawn request went out, -1 once its missing person was logged (<see cref="SpawnQuiet"/>).</summary>
        internal long SpawnSentAt{get;init;}=-1;
        internal ulong PreviousContactMessage{get;init;}
        internal SpawnState Spawn{get;init;}
        internal ulong Entity{get;init;}
        internal string? TargetName{get;init;}
        internal bool Announced{get;init;}
        internal bool AggroSeen{get;init;}
        internal bool AggroSent{get;init;}
        internal bool KillSeen{get;init;}
        /// <summary>Counted onslaught kills (object keys, at most <see cref="OnslaughtKills"/>) and the count last sent.</summary>
        internal IReadOnlyList<ulong> Kills{get;init;}=[];
        internal int KillsSent{get;init;}=-1;
        /// <summary>How the onslaught completed: "kills" or "fallback" (null: not yet).</summary>
        internal string? CompletedBy{get;init;}
        /// <summary>People: the "contacts" template entry (target, repeat, hand-over and promotion events; null: none) and the request's own texts.</summary>
        internal ScenarioEncounterTemplate? People{get;init;}
        internal RequestTexts Texts{get;init;}=RequestTexts.None;
        /// <summary>People: when the repeat event last went out; the hand-over (contact) and the person's death were reported; DeliveryFailed sent.</summary>
        internal long RepeatedAt{get;init;}=-1;
        internal bool HandoverSeen{get;init;}
        internal bool FailedSent{get;init;}
        /// <summary>Giver: the promotion's message and time (0 / -1: not sent), when its refusal (or timeout, or the NPC's death) was seen.</summary>
        internal ulong PromoteMessage{get;init;}
        internal long PromotedAt{get;init;}=-1;
        internal long RefusedAt{get;init;}=-1;
        /// <summary>Giver: the death of a held giver was logged (it is not stopped; <see cref="People"/>).</summary>
        internal bool HeldDeathLogged{get;init;}
        internal ulong Objectives{get;init;}
        internal long CompletedAt{get;init;}=-1;
        internal bool FollowUpSent{get;init;}
        internal bool LeaveSeen{get;init;}
        internal long LeftAt{get;init;}=-1;
        internal bool Complete=>CompletedAt>=0;
        /// <summary>The defence's own state (<see cref="DefenceEncounterScript"/>); null for the other scripts.</summary>
        internal DefenceEncounterScript.State? Defence{get;init;}
        /// <summary>An item script's own state (<see cref="ItemEncounterScript"/>); null for the other scripts.</summary>
        internal ItemEncounterScript.State? Item{get;init;}
        /// <summary>A Thargoid signal source's own state (<see cref="ThargoidSignalScript"/>); null for the other scripts.</summary>
        internal ThargoidSignalScript.State? Signal{get;init;}
        /// <summary>A POI salvage parent: the definition its RPC136 requested (the mission is bound to it lazily); null for the other scripts.</summary>
        internal string? PoiDefinition{get;init;}
        /// <summary>A POI salvage parent: the ids its request's target sets carried (a mission id among them is preferred), and whether the wait for a
        /// mission was logged.</summary>
        internal IReadOnlyList<ulong> PoiHints{get;init;}=[];
        internal bool PoiWaitLogged{get;init;}
    }

    /// <summary>The values a step needs: the scenario's template context, fresh message counters and objective ids (span → first).</summary>
    internal sealed record Context(ScenarioReplayContext Values,Func<ulong,ulong> Counters,Func<ulong,ulong> Objectives)
    {
        /// <summary>The level objects other live item encounters hold (an item script never chooses one of them).</summary>
        internal IReadOnlyCollection<ulong> Claimed{get;init;}=[];
        /// <summary>The hack upload's safety net: the sequence number of the PUT uploaddata of a mission (0: none; <see cref="NativeScenarioFeeds.Uploaded"/>).</summary>
        internal Func<ulong,long>? Uploaded{get;init;}
        /// <summary>A Thargoid object group event (k1 ScenarioObjectGroups, the megaship test aid's recorded bag) for a group name, with a fresh counter.</summary>
        internal Func<string,ScenarioEvent>? Group{get;init;}
        /// <summary>The interceptor tag of the commander's active hunt for this system (Cyclops, Basilisk, Medusa, Hydra; null: none), read at each step.</summary>
        internal Func<string?>? Hunt{get;init;}
        /// <summary>The commander's credited Thargoid kills of a ship type so far (<see cref="NativeScenarioFeeds.AxKills"/>).</summary>
        internal Func<string,long>? AxKills{get;init;}
    }
    /// <summary>One step: the new state, the events to send in order, what happened (for the log) and whether the encounter stops now.</summary>
    internal sealed record Step(Run Run,IReadOnlyList<ScenarioEvent> Events,IReadOnlyList<string> Happened,bool Stop);

    /// <summary>Folds one client report into the run (no events: those go out in <see cref="Advance"/>); <paramref name="settlement"/> already holds
    /// this report.</summary>
    internal static Run Observe(Run run,ScenarioReport report,ulong requester,Settlement settlement)
    {
        if(run.Script is Kind.None or Kind.Signal)return run;
        if(run.Script==Kind.Item)
            return run.Item is {} item&&ItemEncounterScript.Observe(item,report,requester,run.Mission,settlement) is var seen&&!ReferenceEquals(seen,item)?run with{Item=seen}:run;
        var states=report.States.Select(s=>(Object:(ulong?)null,State:s)).Concat(report.Objects.SelectMany(o=>o.States.Select(s=>(Object:(ulong?)o.Key,State:s)))).ToArray();
        // Leave (both): only meaningful once complete (the mission's leave objective exists only then).
        if(run.Complete&&states.Any(x=>x.State.Kind==29&&x.State.Bag.Strings.Any(e=>e.Key==46&&e.Value==Leave)))run=run with{LeaveSeen=true};
        if(run.Script==Kind.Defence)
            return run.Defence is {} defence&&DefenceEncounterScript.Observe(defence,report) is var seen&&!ReferenceEquals(seen,defence)?run with{Defence=seen}:run;
        if(run.Script==Kind.Giver)
        {
            // k35 {30 = 1 held / 0 refused, Ids 2 = the promotion}; the giver's death (any report) ends it.
            foreach(var (_,state) in states.Where(x=>x.Object is null&&x.State.Kind==35&&run.PromoteMessage!=0&&x.State.Bag.Ids.Any(e=>e.Key==2&&e.Value==run.PromoteMessage)))
                if(run.Spawn==SpawnState.Pending&&state.Bag.Bytes.Where(e=>e.Key==30).Select(e=>(byte?)e.Value).FirstOrDefault() is {} held)
                    run=run with{Spawn=held==0?SpawnState.Failed:SpawnState.Spawned};
            if(run.Entity!=0&&settlement.Dead.Contains(run.Entity))run=run with{KillSeen=true};
            return run;
        }
        if(run.Script is Kind.Assassination or Kind.Contact or Kind.Respawn)
        {
            if(run.Script==Kind.Contact&&run.Mission!=0&&states.Any(x=>x.Object is null&&x.State.Kind==10
                &&x.State.Bag.Strings.Any(e=>e.Key==11&&e.Value==Handover+run.Mission.ToString(System.Globalization.CultureInfo.InvariantCulture))))
                run=run with{HandoverSeen=true};
            if(run.Spawn is SpawnState.Pending or SpawnState.Spawned&&run.SpawnMessage!=0)
            {
                foreach(var (_,state) in states.Where(x=>x.State.Kind==48&&x.State.Bag.Ids.Any(e=>e.Key==2&&e.Value==run.SpawnMessage)))
                    if(run.Spawn==SpawnState.Pending&&state.Bag.Bytes.Where(e=>e.Key==30).Select(e=>(byte?)e.Value).FirstOrDefault() is {} result)
                        run=run with{Spawn=result==0?SpawnState.Failed:SpawnState.Spawned};
                if(run.Spawn!=SpawnState.Failed&&!run.Announced
                    &&report.Objects.FirstOrDefault(o=>o.Bag.Ids.Any(e=>e.Key==2&&(e.Value==run.SpawnMessage||
                        run.PreviousContactMessage!=0&&e.Value==run.PreviousContactMessage))) is {} spawned)
                    run=run with{Spawn=SpawnState.Spawned,Entity=spawned.Key,TargetName=TargetName(spawned.Bag)??run.TargetName};
            }
            if(run.Entity!=0)
            {
                if(states.Any(x=>x.Object==run.Entity&&x.State.Kind==6))run=run with{AggroSeen=true};
                if(states.Any(x=>x.Object==run.Entity&&x.State.Kind==0||x.Object is null&&x.State.Kind==42&&x.State.Bag.Ids.Any(e=>e.Key==21&&e.Value==run.Entity)))
                    run=run with{KillSeen=true};
            }
            return run;
        }
        // Onslaught: the commander's kills of humanoids the settlement memory knows (typed in this or any earlier report, before the RPC145 too).
        var kills=run.Kills;
        foreach(var (key,_) in states.Where(x=>x.Object is not null&&x.State.Kind==0&&x.State.Bag.Ids.Any(e=>e.Key==1&&e.Value==requester)))
        {
            if(kills.Count>=OnslaughtKills||kills.Contains(key!.Value)||!settlement.Humanoids.TryGetValue(key.Value,out var npc))continue;
            if(run.Faction!=0&&npc.Faction!=0&&npc.Faction!=run.Faction)continue;
            kills=[..kills,key.Value];
        }
        return kills==run.Kills?run:run with{Kills=kills};
    }

    /// <summary>The bounded Latin-1 decorated name of a reported object (Strings 10), or null.</summary>
    private static string? TargetName(ScenarioPropertyBag bag)=>bag.Strings.FirstOrDefault(e=>e.Key==10).Value is {Length:>0 and <=MaximumTargetName} name
        &&name.All(c=>c is >=' ' and <=(char)0xFF)?name:null;

    /// <summary>The events due now for an opened, subscribed encounter.</summary>
    internal static Step Advance(Run run,Context c,long now,long openedAt,Settlement settlement)
    {
        var events=new List<ScenarioEvent>();var happened=new List<string>();
        var v=c.Values;
        if(run.Script is Kind.Contact or Kind.Respawn or Kind.Giver)return People(run,c,now,openedAt);
        if(run.Script==Kind.Defence)return DefenceEncounterScript.Advance(run,c,now,openedAt,settlement);
        if(run.Script==Kind.Item)return ItemEncounterScript.Advance(run,c,now,openedAt,settlement);
        if(run.Script==Kind.Signal)return ThargoidSignalScript.Advance(run,c,now,openedAt);
        if(run.Script==Kind.Assassination)
        {
            if(run.Spawn is SpawnState.Idle or SpawnState.Failed&&run.Spawns.Count>0)
            {
                if(run.Spawn==SpawnState.Failed)happened.Add("spawn.failed");
                if(run.NextSpawn>=run.Spawns.Count){run=run with{Spawn=SpawnState.Exhausted};happened.Add("spawn.exhausted");}
                else if(run.Seed is null&&run.Spawns[run.NextSpawn].Uses(TokenName.Seed)){run=run with{Spawn=SpawnState.Exhausted};happened.Add("spawn.seed-missing");}
                else
                {
                    var spawn=Instantiate(run.Spawns[run.NextSpawn],c,run);
                    events.Add(spawn);
                    run=run with{Spawn=SpawnState.Pending,SpawnMessage=spawn.Message,SpawnSentAt=now,NextSpawn=run.NextSpawn+1};
                    happened.Add("spawn");
                }
            }
            run=SpawnQuiet(run,now,happened);
            if(run.Spawn==SpawnState.Spawned&&run.Entity!=0&&!run.Announced)
            {
                // The k9 target tag is what marks the spawned NPC as the mission target in the client (owner 2026-11-21: spawned but not found);
                // a template without it is logged so a live log tells an unmarked target apart.
                if(run.TargetTag is {} tag)events.Add(Instantiate(tag,c,run));
                else happened.Add("target.no-tag");
                run=run with{Announced=true,Objectives=c.Objectives(6)};
                var name=run.TargetName is {} n?AssassinationObjective+" "+n:AssassinationObjective;
                events.Add(Objectives(c,[Ref(run.Objectives+1,v,SharedPrefix,AssassinationType),Ref(run.Objectives,v,PrimaryPrefix,AssassinationType)],
                    [Obj(run.Objectives+3,run.Objectives+1,v,0,1,name,0,0,[]),Obj(run.Objectives+2,run.Objectives,v,0,1,name,0,0,[v.Requester])]));
                happened.Add(run.TargetName is null?"target(unnamed)":"target");
            }
            if(run.AggroSeen&&!run.AggroSent&&!run.Complete&&run.Announced)
            {
                events.Add(Signal(c,"AssassinationTargetAggro",run.Mission));
                run=run with{AggroSent=true};happened.Add("aggro");
            }
            if(run.KillSeen&&!run.Complete&&run.Announced)
            {
                events.Add(Completed(c));
                var name=run.TargetName is {} n?AssassinationObjective+" "+n:AssassinationObjective;
                var o=run.Objectives;
                events.Add(Objectives(c,[Ref(o+1,v,SharedPrefix,AssassinationType),Ref(o,v,PrimaryPrefix,AssassinationType)],
                    [Obj(o+3,o+1,v,0,2,name,0,0,[]),Obj(o+5,o+1,v,0,1,LeaveShared,0,0,[]),Obj(o+2,o,v,0,2,name,0,0,[v.Requester]),Obj(o+4,o,v,0,1,LeavePrimary,0,0,[])]));
                run=run with{CompletedAt=now};happened.Add("complete");
            }
            else if(run.Complete&&!run.FollowUpSent&&now-run.CompletedAt>=FollowUpMilliseconds)
            {
                var o=run.Objectives;
                events.Add(Objectives(c,[Ref(o,v,PrimaryPrefix,AssassinationType)],[Obj(o+4,o,v,0,1,LeavePrimary,0,0,[v.Requester])]));
                run=run with{FollowUpSent=true};happened.Add("leave.objective");
            }
            if(run.Complete&&run.FollowUpSent&&run.LeaveSeen&&run.LeftAt<0)
            {
                var o=run.Objectives;
                events.Add(Completed(c));
                events.Add(Objectives(c,[Ref(o+1,v,SharedPrefix,AssassinationType),Ref(o,v,PrimaryPrefix,AssassinationType)],
                    [Obj(o+5,o+1,v,0,2,LeaveShared,0,0,[]),Obj(o+4,o,v,0,2,LeavePrimary,0,0,[v.Requester])]));
                run=run with{LeftAt=now};happened.Add("leave");
            }
        }
        else if(run.Script==Kind.Onslaught)
        {
            var count=run.Kills.Count;
            var by=run.Complete?null:count>=OnslaughtKills?"kills":FallbackDue(run,settlement,now)?"fallback":null;
            if(!run.Complete&&(count!=run.KillsSent&&now-openedAt>=OnslaughtObjectivesMilliseconds||by is not null))
            {
                if(run.Objectives==0)run=run with{Objectives=c.Objectives(6)};
                if(by is not null){events.Add(Completed(c));events.Add(Signal(c,"MassacreComplete",run.Mission));}
                events.Add(OnslaughtObjectives(c,run.Objectives,by is null?(byte)1:(byte)2,count));
                happened.Add(by is not null?"complete."+by:run.KillsSent<0?"objectives":"progress");
                run=run with{KillsSent=count,CompletedAt=by is null?-1:now,CompletedBy=by};
            }
            else if(run.Complete&&!run.FollowUpSent&&now-run.CompletedAt>=FollowUpMilliseconds)
            {
                var o=run.Objectives;
                events.Add(Objectives(c,[Ref(o,v,PrimaryPrefix,OnslaughtType),Ref(o+1,v,SharedPrefix,OnslaughtType)],
                    [Obj(o+4,o,v,0,1,LeavePrimary,0,0,[v.Requester]),Obj(o+5,o+1,v,0,1,LeaveShared,0,0,[])]));
                run=run with{FollowUpSent=true};happened.Add("leave.objective");
            }
            if(run.Complete&&run.FollowUpSent&&run.LeaveSeen&&run.LeftAt<0)
            {
                var o=run.Objectives;
                events.Add(Completed(c));
                events.Add(Objectives(c,[Ref(o,v,PrimaryPrefix,OnslaughtType),Ref(o+1,v,SharedPrefix,OnslaughtType)],
                    [Obj(o+4,o,v,0,2,LeavePrimary,0,0,[v.Requester]),Obj(o+5,o+1,v,0,2,LeaveShared,0,0,[])]));
                run=run with{LeftAt=now};happened.Add("leave");
            }
        }
        var stop=run.LeftAt>=0&&now-run.LeftAt>=StopAfterLeaveMilliseconds;
        return new(run,events,happened,stop);
    }

    /// <summary>EVIDENCE (client script settlementutils.lua, SpawnAssassinationTarget): the official script asks for these places in this order until one succeeds. The
    /// recorded run ended at the second, and some settlement layouts have neither of the first two.</summary>
    private static readonly string[] TargetPlaces=["MissionTarget_Admin","MissionTarget_Exterior","MissionTarget_Cupboard_Interior","MissionTarget_Cupboard_Exterior","MissionTarget"];
    private const byte SpawnPlaceKey=14;
    /// <summary>The recorded assassination spawns plus the last one again for every official place the recording does not name.</summary>
    internal static IReadOnlyList<ScenarioEventTemplate> WithEveryTargetPlace(IReadOnlyList<ScenarioEventTemplate> recorded)
    {
        if(recorded.Count==0||recorded.Count>=ScenarioReplayTemplates.MaximumSpawns)return recorded;
        var last=recorded[^1];
        // A custom recording may not use place tags. Cloning the event would retry the same request verbatim.
        if(last.Kind!=ScenarioEventKinds.HumanoidAISpawn||last.Bag.StringLists.Count(l=>l.Key==SpawnPlaceKey)!=1)return recorded;
        var named=recorded.SelectMany(e=>e.Bag.StringLists.Where(l=>l.Key==SpawnPlaceKey).SelectMany(l=>l.Value)).ToHashSet(StringComparer.Ordinal);
        var extra=TargetPlaces.Where(place=>!named.Contains(place)).Take(ScenarioReplayTemplates.MaximumSpawns-recorded.Count);
        return [..recorded,..extra.Select(place=>last with
            {Bag=last.Bag with{StringLists=last.Bag.StringLists.Select(l=>l.Key==SpawnPlaceKey?(l.Key,(IReadOnlyList<string>)[place]):l).ToArray()}})];
    }

    /// <summary>Notes once that a spawn request brought no person: "spawn.unanswered" without the client's result (state 48) either, "spawn.no-person" when the
    /// client reported a success but never the person. The game carries out a wrong event without an error, so this is the only trace of one.</summary>
    private static Run SpawnQuiet(Run run,long now,List<string> happened)
    {
        if(run.SpawnSentAt<0||run.Entity!=0||run.Spawn is not (SpawnState.Pending or SpawnState.Spawned)||now-run.SpawnSentAt<SpawnQuietMilliseconds)return run;
        happened.Add(run.Spawn==SpawnState.Pending?SpawnUnanswered:SpawnNoPerson);
        return run with{SpawnSentAt=-1};
    }
    internal const string SpawnUnanswered="spawn.unanswered",SpawnNoPerson="spawn.no-person";

    /// <summary>The settlement people (contact, respawned giver, promoted giver): spawn or promotion, the person's events, the repeat, the contact's
    /// objectives, hand-over, leave and stop, the giver's stop after a refusal.</summary>
    private static Step People(Run run,Context c,long now,long openedAt)
    {
        var events=new List<ScenarioEvent>();var happened=new List<string>();var v=c.Values;var t=run.People;var stop=false;
        // The hand-over is acted on only in a step after the one that announced the contact (a k10 seen earlier waits until then).
        var announcedBefore=run.Announced;
        if(run.Script==Kind.Giver)
        {
            if(run.PromoteMessage==0&&t?.Promote is {} promote&&run.Entity!=0&&!run.KillSeen&&Missing(run,promote) is null&&now-openedAt>=PromoteMilliseconds)
            {
                var e=Instantiate(promote,c,run);events.Add(e);
                run=run with{PromoteMessage=e.Message,PromotedAt=now,Spawn=SpawnState.Pending};happened.Add("promote");
            }
            if(run.Spawn==SpawnState.Pending&&run.PromotedAt>=0&&now-run.PromotedAt>=PromoteTimeoutMilliseconds)
            {run=run with{Spawn=SpawnState.Failed};happened.Add("promote.timeout");}
            // EVIDENCE (client script Encounter_SpawnMissionGiver): no ObjectDied wait; the script ends only on a request result <= 0 (refused or
            // unanswered). After a held result (k35 = 1) it runs until the parent's leave. So a held giver's death neither stops it nor lets
            // another start. POLICY: a death before the hold (no conversation yet) ends it like a refusal.
            if(run.KillSeen&&run.Spawn==SpawnState.Spawned)
            {
                if(!run.HeldDeathLogged){run=run with{HeldDeathLogged=true};happened.Add("giver.dead.held");}
            }
            // A death while the promotion is unanswered waits for its result (the script blocks on the request): k35 = 0 or the timeout ends it, a
            // late k35 = 1 makes it a held giver above. Only a death before any promotion ends it at once.
            else if(run.KillSeen&&run.PromoteMessage==0&&run.RefusedAt<0){run=run with{RefusedAt=now};happened.Add("giver.dead");}
            else if(run.Spawn==SpawnState.Failed&&run.RefusedAt<0){run=run with{RefusedAt=now};happened.Add("promote.refused");}
            if(run.RefusedAt>=0)return new(run,events,happened,now-run.RefusedAt>=GiverStopMilliseconds);
        }
        else if(run.Spawn is SpawnState.Idle or SpawnState.Failed&&run.Spawns.Count>0&&(run.Spawn==SpawnState.Failed||now-openedAt>=(t?.SpawnAfterMilliseconds??0)))
        {
            if(run.Spawn==SpawnState.Failed)happened.Add("spawn.failed");
            if(run.NextSpawn>=run.Spawns.Count){run=run with{Spawn=SpawnState.Exhausted};happened.Add("spawn.exhausted");}
            else if(Missing(run,run.Spawns[run.NextSpawn]) is {} missing){run=run with{Spawn=SpawnState.Exhausted};happened.Add("spawn."+missing+"-missing");}
            else
            {
                var spawn=Instantiate(run.Spawns[run.NextSpawn],c,run);
                if(run.Script==Kind.Contact&&MissionType(run)!=Smuggling)spawn=NotWanted(spawn);
                events.Add(spawn);
                if(run.Script==Kind.Contact)run=run with{ContactRequestedAt=now};
                run=run with{Spawn=SpawnState.Pending,SpawnMessage=spawn.Message,SpawnSentAt=now,NextSpawn=run.NextSpawn+1};happened.Add("spawn");
            }
        }
        run=SpawnQuiet(run,now,happened);
        // The person is known: its events (and the contact's objectives) once, then the repeat while it lives. POLICY: a giver held and killed in
        // the same report gets no events (the official script would still send them); the repeat stops at a death (official: k117 every second until
        // the leave).
        if(run.Spawn==SpawnState.Spawned&&run.Entity!=0&&!run.Announced&&!(run.Script==Kind.Giver&&run.KillSeen))
        {
            var person=(t?.TargetEvents??[]).ToArray();
            if(person.FirstOrDefault(e=>Missing(run,e) is not null) is {} lacking)
            {
                happened.Add("target."+Missing(run,lacking)+"-missing");person=[];
            }
            foreach(var template in person)events.Add(Instantiate(template,c,run));
            run=run with{Announced=true,RepeatedAt=now};
            if(run.Script==Kind.Contact)
            {
                run=run with{Objectives=c.Objectives(6)};
                events.Add(ContactObjectives(c,run,1,false));
            }
            happened.Add(run.Script==Kind.Giver?"giver":run.TargetName is null&&run.Script==Kind.Contact?"target(unnamed)":"target");
        }
        else if(run.Announced&&t?.Repeat is {} repeat&&!run.KillSeen&&run.LeftAt<0&&now-run.RepeatedAt>=RepeatMilliseconds&&Missing(run,repeat) is null)
        {
            events.Add(Instantiate(repeat,c,run));run=run with{RepeatedAt=now};
        }
        if(run.Script!=Kind.Contact)return new(run,events,happened,stop);

        var o=run.Objectives;
        if(run.HandoverSeen&&announcedBefore&&!run.Complete&&!run.FailedSent)
        {
            events.Add(Signal(c,"DeliveryAccepted",run.Mission));
            foreach(var template in t?.Handover??[])if(Missing(run,template) is null)events.Add(Instantiate(template,c,run));
            events.Add(Completed(c,0));
            events.Add(ContactObjectives(c,run,2,false));
            run=run with{CompletedAt=now};happened.Add("delivered");
        }
        else if(run.KillSeen&&run.Announced&&!run.Complete&&!run.FailedSent)
        {
            // POLICY (never recorded): the mission's DeliveryFailed listener; nothing else would fire it.
            events.Add(Signal(c,"DeliveryFailed",run.Mission));
            run=run with{FailedSent=true};happened.Add("failed");
        }
        else if(run.Complete&&!run.FollowUpSent&&now-run.CompletedAt>=FollowUpMilliseconds)
        {
            events.Add(ContactObjectives(c,run,1,true));
            run=run with{FollowUpSent=true};happened.Add("leave.objective");
        }
        if(run.Complete&&run.FollowUpSent&&run.LeaveSeen&&run.LeftAt<0)
        {
            events.Add(Completed(c,1));
            events.Add(ContactObjectives(c,run,2,true));
            run=run with{LeftAt=now};happened.Add("leave");
        }
        return new(run,events,happened,run.LeftAt>=0&&now-run.LeftAt>=StopAfterLeaveMilliseconds);
    }

    private const string Smuggling="MissionType_Smuggle";
    /// <summary>The request's mission type; without a readable one the official ME_Delivery_Contact takes it for a delivery.</summary>
    private static string MissionType(Run run)=>run.Texts.MissionType??"MissionType_Delivery";
    /// <summary>Byte list 4 of a spawn: criminality per person. 0 none, 1 wanted here, 2 wanted elsewhere, 3 both, 4 unset (the client may then roll a criminal).</summary>
    private const byte CriminalityKey=4;
    /// <summary>POLICY 2026-12-25: the recipient of a lawful delivery is not wanted. The one recorded contact (criminality 2) belongs to a smuggling
    /// job, and a wanted person attacks when the commander's profile scan of him completes. No recording shows a lawful recipient's value.</summary>
    private static ScenarioEvent NotWanted(ScenarioEvent spawn)
    {
        var none=new ScenarioKeyed<IReadOnlyList<byte>>(CriminalityKey,[(byte)0]);
        var lists=spawn.Bag.ByteLists;
        return spawn with{Bag=spawn.Bag with{ByteLists=lists.Any(l=>l.Key==CriminalityKey)?lists.Select(l=>l.Key==CriminalityKey?none:l).ToArray():[..lists,none]}};
    }

    /// <summary>The request value a people template needs but the request lacks ("seed", "item", "giver"), or null.</summary>
    private static string? Missing(Run run,ScenarioEventTemplate template)=>
        run.Seed is null&&template.Uses(TokenName.Seed)?"seed":run.Texts.Item is null&&template.UsesText(ScenarioReplayTemplates.ItemText)?"item"
        :run.Texts.Giver is null&&template.UsesText(ScenarioReplayTemplates.GiverText)?"giver":null;

    /// <summary>The contact's k15: the delivery objectives (<paramref name="leave"/> false) or the leave objectives, in state 1 (open) or 2 (complete);
    /// references and objects primary first (EVIDENCE order), the type from the request.</summary>
    private static ScenarioEvent ContactObjectives(Context c,Run run,byte state,bool leave)
    {
        var v=c.Values;var o=run.Objectives;
        var type="$"+MissionType(run)+";";
        var name=ContactPrimary+(run.Texts.ItemType??"Item")+";"+(run.TargetName is {} n?" "+n:"");
        return Objectives(c,[Ref(o,v,PrimaryPrefix,type),Ref(o+1,v,SharedPrefix,type)],leave
            ?[Obj(o+4,o,v,0,state,LeavePrimary,0,0,[v.Requester]),Obj(o+5,o+1,v,0,state,LeaveShared,0,0,[])]
            :[Obj(o+2,o,v,0,state,name,0,0,[v.Requester]),Obj(o+3,o+1,v,0,state,ContactShared,0,0,[])]);
    }

    private static ScenarioEvent Instantiate(ScenarioEventTemplate template,Context c,Run run)
    {
        var counter=c.Counters(Math.Max(1,template.Span(TokenName.Counter)));
        return template.Instantiate(c.Values with{Counter=counter,Mission=run.Mission,Seed=run.Seed,Entity=run.Entity,Item=run.Texts.Item,Giver=run.Texts.Giver});
    }
    private static ScenarioEvent OnslaughtObjectives(Context c,ulong o,byte state,int count)
    {
        var v=c.Values;var kills=F(Math.Min(count,OnslaughtKills));
        return Objectives(c,[Ref(o,v,PrimaryPrefix,OnslaughtType),Ref(o+1,v,SharedPrefix,OnslaughtType)],
            [Obj(o+2,o,v,1,state,OnslaughtObjective,kills,F(OnslaughtKills),[v.Requester]),Obj(o+3,o+1,v,1,state,OnslaughtObjective,kills,F(OnslaughtKills),[])]);
    }
    /// <summary>k15 {Ids 5 requester, 15 counter} with the references and objects (message = counter + 1).</summary>
    internal static ScenarioEvent Objectives(Context c,IReadOnlyList<ScenarioEventReference> references,IReadOnlyList<ScenarioEventObject> objects)
    {
        var counter=c.Counters(2);
        return new(ScenarioPropertyBag.WithIds(new(RequesterKey,c.Values.Requester),new(CounterKey,counter)),15,counter+1,c.Values.Scenario,ScenarioEventPayload.None,
            references,objects);
    }
    internal static ScenarioEventReference Ref(ulong id,ScenarioReplayContext v,string prefix,string type)=>new(id,v.Scenario,prefix+" "+type,"",1);
    internal static ScenarioEventObject Obj(ulong id,ulong parent,ScenarioReplayContext v,byte a,byte state,string name,uint numberA,uint numberC,IReadOnlyList<ulong> owners)
        =>new(id,0,parent,v.Scenario,a,state,6,name,numberA,0,numberC,null,[],"",0,false,owners,"",15,1);
    /// <summary>k33 ObjectiveComplete {Strings 15, Signed 6, Ids 5 requester} (no counter key). EVIDENCE Signed 6: 1 for a completed objective
    /// set with nothing after it, 0 for the contact's hand-over (its leave objectives follow).</summary>
    internal static ScenarioEvent Completed(Context c,long signed=1)=>new(ScenarioPropertyBag.Empty with
        {Strings=[new(15,"ObjectiveComplete")],Signed=[new(6,signed)],Ids=[new(RequesterKey,c.Values.Requester)]},33,c.Counters(1),c.Values.Scenario,ScenarioEventPayload.None,[],[]);
    /// <summary>k16 {Strings 11 the event name, Ids 1 and 5 requester, 11 mission} (no counter key): what the mission's ProgressOnEventRecieved waits for.</summary>
    internal static ScenarioEvent Signal(Context c,string name,ulong mission)=>new(ScenarioPropertyBag.Empty with
        {Strings=[new(11,name)],Ids=[new(1,c.Values.Requester),new(RequesterKey,c.Values.Requester),new(11,mission)]},16,c.Counters(1),c.Values.Scenario,ScenarioEventPayload.None,[],[]);
    internal static uint F(int value)=>BitConverter.SingleToUInt32Bits(value);
}
