using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The RPC145 item encounters of the on-foot item jobs (docs/ENCOUNTER-TEMPLATES.md "Item encounters"): the server names a level object the settlement
/// already has (a container, the reactor's dropbox, a data port), puts the mission item into it (SetLoot k81), publishes the objectives and waits for the
/// client: the pickup (report kind 7 BackpackChanged), the mission's own MainObjectiveComplete / MissionFailed / PlayerLeavesSettlement (report kind 29),
/// the settlement alarm (covert) and a bystander's death (no collateral damage). Built from game constants; every id comes from the request or the
/// client's reports.
/// <para>EVIDENCE, two sources:</para>
/// <list type="bullet">
/// <item>The official scripts themselves: client build 334925 ships the server's Lua bytecode (STATIC blob 7656e754..., chunks
/// <c>MissionEncounters/*/ME_SpawnCollectItem</c>, <c>ME_SpawnHeistItem</c> (+ <c>_Covert</c>, <c>_NCD</c>), <c>ME_SabotagePower</c> (+ <c>_Covert</c>),
/// <c>ME_SpawnHackData</c> (+ <c>_Covert</c>), <c>ME_SpawnSalvageItem</c>; their library <c>SettlementUtils</c> in blob 4d9e2454...: GetALevelObjectID,
/// AddDataToDataPort, WaitForItemPickup, TemplateMainObjectiveTracker, MissionFailureHandler, LeaveSettlementObjective, SetMissionCritical, AlarmTracker,
/// NoCollateralDamageTracker, SetObjectiveComplete / SetObjectiveFailed), read with branch development's luadis.py.</item>
/// <item>Five official runs (private captures 2026-10-31: ME_SpawnCollectItem failed by the mission, ME_SpawnSalvageItem completed to the leave,
/// ME_SpawnHeistItem_Covert and ME_SpawnHackData_Covert failed by the settlement alarm, ME_SabotagePower failed by the mission). They fix the wire shape of
/// every call: k81 {Strings 39 item, Bytes 43 append, Signed 10/11 amount min/max, Ids 8 the object, 11 the mission, 15 counter} (the data port's also
/// Ids 3 = the port as owner; the heist and salvage bucket roll {Strings 38 MiscellaneousHard, Bytes 43 = 1, Signed 10 = 1, 11 = 4}); k108 / k109
/// {Ids 8, 11, 15}; the objective {name "", text = the locstring without $ and ;, id = the object, sort index 1}; the covert / no-collateral objective
/// (text name, sort index 2); k33 ObjectiveComplete {Signed 6 = 1} and MissionFailed {Signed 6 = 0}, one per failed objective that has the owner;
/// k16 PlayerCommittedMissionCrime {Ids 1, 5, 11} (no counter) and <c>&lt;X&gt;Failed</c> {Ids 5, 11, 15}; the stop (RPC149) 3 s after the failure or
/// the leave. The level objects are the report's groups (lowercase tag names, a group may carry several). Report kind 29 names its mission in Signed 12
/// (another mission's PlayerLeavesSettlement streams every 3 s), kind 7 in Ids 11 (lowercase item name).</item>
/// </list>
/// <para>PROVEN by the recorded hack download (PatientHistory into a port tagged dataport_security): AddDataToDataPort's item table is dead code (its first
/// test is <c>x == "EmployeeDirectory" or "EncryptedCorrespondence"</c>, always true): every data item goes to DataPort_Security / DataPort_Computer, else
/// any DataPort.</para>
/// <para>POLICY: replies ride on the next channel call (official: one tick a second); the 2 s re-send of the primary objective reference is not sent;
/// the object is chosen among the reported ones by a hash of the mission id (official: a random generator seeded with the mission id over the level's
/// own order), never one another live encounter holds; with none reported the script waits (logged once after <see cref="ObjectWaitMilliseconds"/>) and
/// never sends an object id 0; a failure before the objectives exist sends <c>&lt;X&gt;Failed</c> only; the wing parts (shared objectives' members, item
/// watchers k110, secondary pick-ups) are not sent (single commander); the wrinkle labels are not read (our families send none).</para>
/// <para>INFERRED (never recorded): the success paths of collect, heist, sabotage and download (the salvage's is recorded; the others follow the same
/// library calls), the no-collateral rule and the plain / NCD / covert-sabotage step timings (read from the scripts' sleeps).</para>
/// </summary>
internal static class ItemEncounterScript
{
    internal enum Place{Collect,Heist,Reactor,DataPort,Upload,Panel,SalvageContainer}
    internal enum Rule{None,Covert,Ncd}
    internal enum Done{Pickup,Main,Either,Upload}
    /// <summary>One timed setup step: what goes out (in order) once its delay after the previous step has passed.</summary>
    [Flags]internal enum Act{None=0,Loot=1,Add=2,Remove=4,Objectives=8,Owner=16,Expect=32}
    internal sealed record Step(long After,Act Acts);
    /// <summary>
    /// A script: its default mission type, where the item goes, the objective text, the rule, what completes it, the failure event, the override labels,
    /// the bucket roll, whether the main objectives already carry the owner (and the rule objectives, when they come with them), the timed setup, whether
    /// the completion lifts the relevant mission (k109), and whether its objective lists name the shared group first (the recorded download).
    /// <para>The optional members: the shared objective's own text (default <see cref="Objective"/>), a plain-text objective (the text in the name, no
    /// object: the POI scripts' <c>text =</c> form) instead of the container form, the leave objective texts and the report-29 name that completes them, the
    /// script's success game event, and <see cref="Poi"/>: the script is a parent scenario (RPC136, a point of interest) that the server never stops.</para>
    /// </summary>
    internal sealed record Spec(string Name,string Type,Place Place,string Objective,Rule Rule,Done Done,string Failed,string ItemLabel,string? QuantityLabel,bool Bucket,
        bool Owned,bool RuleWithObjectives,IReadOnlyList<Step> Steps,bool CompletionRemoves,bool SharedFirst=false)
    {
        internal string? SharedObjective{get;init;}
        internal bool Plain{get;init;}
        internal string LeavePrimary{get;init;}=EncounterScenarioScript.LeavePrimary;
        internal string LeaveShared{get;init;}=EncounterScenarioScript.LeaveShared;
        internal string LeaveEvent{get;init;}=EncounterScenarioScript.Leave;
        internal string? Success{get;init;}
        internal bool Poi{get;init;}
        /// <summary>The offline download's reactor reboot objective (<see cref="RebootText"/>, sort index 1, the main objective's moves to 2), completed by the
        /// client's game event <see cref="RebootEvent"/>.</summary>
        internal bool Reboot{get;init;}
    }

    private const string Collect="LUASC_Mission_Objective_Collect_FromContainer",Heist="LUASC_Mission_Objective_Heist_FromContainer",
        Sabotage="LUASC_Mission_Objective_Sabotage_Power_Dropbox",Download="LUASC_Mission_Objective_Download_FromDataPort",Salvage="LUASC_Mission_Objective_Salvage_FromContainer",
        Upload="LUASC_Mission_Objective_Upload_ToDataPort",UploadShared="LUASC_Mission_SharedObjective_Assist_Upload";
    /// <summary>PROVEN (POI_*_Salvage, SettlementUtils.LeavePOIObjective): the POI texts (plain form) and the report-29 name of the POI leave.</summary>
    internal const string PoiPanelText="$LUASC_Mission_Objective_SalvagePOI_FromPanel;",PoiContainerText="$LUASC_Mission_Objective_SalvagePOI_FromContainer;",
        PoiLeavePrimary="$LUASC_Mission_Objective_LeaveArea;",PoiLeaveShared="$LUASC_Mission_SharedObjective_LeaveArea;",PoiLeave="PlayerLeavesPOI";
    /// <summary>PROVEN (ME_HackUpload(_Covert)): the success and failure game events (k16) the upload mission listens for.</summary>
    internal const string Uploaded="MissionDataUploaded",UploadFailed="UploadFailed";
    /// <summary>POLICY (the hack upload's safety net, report kind 30 never recorded): an upload seen on PUT uploaddata completes the objective this long
    /// after it was first seen when no kind-30 report came.</summary>
    internal const long UploadFallbackMilliseconds=5000;
    internal const string CovertText="$LUASC_Mission_Objective_CovertAlarms;",NcdText="$LUASC_Mission_Objective_NoCollateralDamage;";
    internal const string Alarm="Settlement_Alert",Crime="PlayerCommittedMissionCrime",MainComplete="MainObjectiveComplete",MissionFailed="MissionFailed";
    /// <summary>PROVEN (ME_SpawnHackData_Offline, RebootTracker): the reboot objective's text and the client game event that completes it (REC: report kind 10
    /// Strings 11 "ReactorCore_Present", 6 official sightings).</summary>
    internal const string RebootText="$LUASC_Mission_Objective_Reboot_Reactor_PlayerSourced;",RebootEvent="ReactorCore_Present";
    private const string Bucket="MiscellaneousHard";

    // EVIDENCE timings (from the opener): collect 1 / 3 / 4 s; covert heist 1.2 / 3 / 4 / 5 s; covert download 0 / 2 / 3 / 4 s; sabotage 1 / 2 / 3 s;
    // salvage 1 / 2 / 3 s. INFERRED from the scripts' sleeps: the plain and NCD heist as collect, the plain download as the covert one, the covert
    // sabotage as the plain one.
    private static readonly Step[] CollectSteps=[new(1000,Act.Loot),new(2000,Act.Objectives),new(1000,Act.Add)];
    private static readonly Step[] CovertHeistSteps=[new(1000,Act.Loot),new(2000,Act.Objectives),new(1000,Act.Owner),new(1000,Act.Add)];
    private static readonly Step[] DownloadSteps=[new(0,Act.Loot),new(2000,Act.Objectives),new(1000,Act.Owner),new(1000,Act.Add)];
    private static readonly Step[] SabotageSteps=[new(1000,Act.Loot),new(1000,Act.Objectives),new(1000,Act.Add|Act.Remove|Act.Owner)];
    private static readonly Step[] SalvageSteps=[new(1000,Act.Loot|Act.Add),new(1000,Act.Objectives),new(1000,Act.Add|Act.Remove|Act.Owner)];
    // INFERRED (ME_HackUpload(_Covert) sleeps; the recorded covert download 0 / 2 / 3 / 4 s): k89 at once, the objectives, the owner, SetMissionCritical (k108).
    private static readonly Step[] UploadSteps=[new(0,Act.Expect),new(2000,Act.Objectives),new(1000,Act.Owner),new(1000,Act.Add)];

    /// <summary>The served item scripts (NativeEncounterServing). ME_SabotagePower_NCD (a mission title objective and a POI leave), the production
    /// heist / sabotage are not served. The POI salvage scripts are parents (RPC136), not RPC145 encounters: <see cref="PoiSpec"/>.</summary>
    internal static readonly IReadOnlyDictionary<string,Spec> Specs=new Dictionary<string,Spec>(StringComparer.Ordinal)
    {
        ["ME_SpawnCollectItem"]=new("ME_SpawnCollectItem","MissionType_Collect",Place.Collect,Collect,Rule.None,Done.Pickup,"CollectFailed","collectResourceName",
            "collectResourceQuantity",false,true,true,CollectSteps,false),
        ["ME_SpawnHeistItem"]=new("ME_SpawnHeistItem","MissionType_Heist",Place.Heist,Heist,Rule.None,Done.Pickup,"HeistFailed","heistResourceName","heistResourceQuantity",
            true,true,true,CollectSteps,false),
        ["ME_SpawnHeistItem_NCD"]=new("ME_SpawnHeistItem_NCD","MissionType_Heist_NCD",Place.Heist,Heist,Rule.Ncd,Done.Pickup,"HeistFailed","heistResourceName",
            "heistResourceQuantity",true,true,true,CollectSteps,false),
        ["ME_SpawnHeistItem_Covert"]=new("ME_SpawnHeistItem_Covert","MissionType_Heist_Covert",Place.Heist,Heist,Rule.Covert,Done.Pickup,"HeistFailed","heistResourceName",
            "heistResourceQuantity",true,false,false,CovertHeistSteps,false),
        ["ME_SabotagePower"]=new("ME_SabotagePower","MissionType_Sabotage_Power",Place.Reactor,Sabotage,Rule.None,Done.Either,"SabotagePowerFailed","powerCoreName",null,
            false,false,true,SabotageSteps,false),
        ["ME_SabotagePower_Covert"]=new("ME_SabotagePower_Covert","MissionType_Sabotage_Power_Covert",Place.Reactor,Sabotage,Rule.Covert,Done.Either,"SabotagePowerFailed",
            "powerCoreName",null,false,false,true,SabotageSteps,false),
        ["ME_SpawnHackData"]=new("ME_SpawnHackData","MissionType_Hack_Download",Place.DataPort,Download,Rule.None,Done.Main,"DownloadFailed","dataResourceName",null,
            false,false,false,DownloadSteps,true,SharedFirst:true),
        ["ME_SpawnHackData_Covert"]=new("ME_SpawnHackData_Covert","MissionType_Hack_Download_Covert",Place.DataPort,Download,Rule.Covert,Done.Main,"DownloadFailed",
            "dataResourceName",null,false,false,false,DownloadSteps,true,SharedFirst:true),
        ["ME_SpawnSalvageItem"]=new("ME_SpawnSalvageItem","MissionType_SalvageIllegal",Place.Heist,Salvage,Rule.None,Done.Main,"SalvageFailed","salvageResourceName",null,
            true,false,true,SalvageSteps,true),
        // The hack upload (docs/missions REMAINING-2026-11-21 section 2): the download's shape with AddExpectedData (k89) in place of SetLoot.
        ["ME_HackUpload"]=new("ME_HackUpload","MissionType_Hack_Upload",Place.Upload,Upload,Rule.None,Done.Upload,UploadFailed,"dataResourceName","dataResourceQuantity",
            false,false,false,UploadSteps,true,SharedFirst:true){SharedObjective=UploadShared,Success=Uploaded},
        ["ME_HackUpload_Covert"]=new("ME_HackUpload_Covert","MissionType_Hack_Upload_Covert",Place.Upload,Upload,Rule.Covert,Done.Upload,UploadFailed,"dataResourceName",
            "dataResourceQuantity",false,false,false,UploadSteps,true,SharedFirst:true){SharedObjective=UploadShared,Success=Uploaded},
        // PROVEN (client Lua, diff against ME_SpawnHackData): the plain download plus the reboot objective (created after the main pair, the owner added to
        // both primaries) and its RebootTracker; the scavenger wrinkle runs only with activeMissionWrinkle = scavengersWrinkle, which our offers never send.
        ["ME_SpawnHackData_Offline"]=new("ME_SpawnHackData_Offline","MissionType_Hack_Download",Place.DataPort,Download,Rule.None,Done.Main,"DownloadFailed",
            "dataResourceName",null,false,false,false,DownloadSteps,true,SharedFirst:true){Reboot=true},
    };
    internal static bool Served(string name)=>Specs.ContainsKey(name);

    // ---------------- the crash-site salvage (POI parent scripts) ----------------
    // PROVEN (client scripts POI_Crashed_Probe_Salvage, POI_Abandoned_Buggy_Salvage, POI_Damaged_Ship_Salvage, POI_Shipwreck_Salvage, SalvageMissionManager
    // lines 797-951 and siblings): SetLoot {the panel or container, salvageResourceName, amount 1, the mission, append false} one tick after the start; the
    // buggy, damaged-ship and shipwreck sites add the bucket roll {MiscellaneousHard, 1..4, append true} into the same object (the probe does not); one tick
    // later the objective groups, one tick later the two plain-text objectives, one tick later the owner (WaitForItemPickup on report 7); no
    // SetMissionCritical (no k108/k109) and no failure game event; the leave is LeavePOIObjective (LeaveArea texts, report 29 PlayerLeavesPOI). The object:
    // the probe always takes Panel_Salvage; the buggy and damaged ship take Panel_Salvage for an EncryptedMemoryChip or MemoryChip, else Container_Salvage;
    // the shipwreck always takes Container_Salvage. POLICY: one tick = 1 s (the settlement salvage's recorded 1 / 2 / 3 s).
    private static readonly Step[] PoiSteps=[new(1000,Act.Loot),new(2000,Act.Objectives),new(1000,Act.Owner)];
    private const string Probe="POI_Crashed_Probe_Salvage",Buggy="POI_Abandoned_Buggy_Salvage",Damaged="POI_Damaged_Ship_Salvage",Shipwreck="POI_Shipwreck_Salvage";
    /// <summary>The POI salvage scripts this server runs.</summary>
    internal static readonly IReadOnlySet<string> PoiScripts=new HashSet<string>(StringComparer.Ordinal){Probe,Buggy,Damaged,Shipwreck};
    /// <summary>The spec of a POI salvage script for the mission item (null: not one of <see cref="PoiScripts"/>).</summary>
    internal static Spec? PoiSpec(string script,string? item)
    {
        if(!PoiScripts.Contains(script))return null;
        var panel=script==Probe||script!=Shipwreck&&item is "EncryptedMemoryChip" or "MemoryChip";
        return new(script,"MissionType_SalvageIllegal",panel?Place.Panel:Place.SalvageContainer,panel?PoiPanelText:PoiContainerText,Rule.None,Done.Pickup,"",
            "salvageResourceName",null,script!=Probe,false,false,PoiSteps,false)
            {Plain=true,LeavePrimary=PoiLeavePrimary,LeaveShared=PoiLeaveShared,LeaveEvent=PoiLeave,Poi=true};
    }
    /// <summary>The state of a POI salvage script bound to its mission (the item, quantity and mission type come from the mission's SpawnPOI overrides).</summary>
    internal static State? BeginPoi(string script,string item,int quantity,string? missionType)=>PoiSpec(script,item) is {} spec
        ?new(spec,item,Math.Clamp(quantity,1,MaximumQuantity),missionType??spec.Type):null;

    /// <summary>POLICY: how long a missing level object is waited for before it is logged (the script keeps waiting); the level objects remembered.</summary>
    internal const long ObjectWaitMilliseconds=30_000;
    internal const int MaximumLevelObjects=2048,MaximumQuantity=100;

    /// <summary>The level-object tags the item scripts look for (lowercase, as reported); the data port tags (see the class summary).</summary>
    internal static IReadOnlyList<IReadOnlyList<string>> Tags(Place place)=>place switch
    {
        Place.Collect=>[["container_collect"]],
        Place.Heist=>[["container_heist"]],
        Place.Reactor=>[["dropbox_reactor"]],
        // PROVEN (SettlementUtils GetSalvagePanel / GetSalvageContainer): Panel_Salvage, Container_Salvage (lowercase as reported).
        Place.Panel=>[["panel_salvage"]],
        Place.SalvageContainer=>[["container_salvage"]],
        // PROVEN (ME_HackUpload GetDataPort): any DataPort; POLICY: the security / computer ports when no plain DataPort tag is reported.
        Place.Upload=>[["dataport"],["dataport_security","dataport_computer"]],
        _=>[["dataport_security","dataport_computer"],["dataport"]],
    };
    /// <summary>Whether a reported group name is a level-object tag worth remembering.</summary>
    internal static bool Remembered(string tag)=>tag.StartsWith("container_",StringComparison.Ordinal)||tag.StartsWith("dropbox_",StringComparison.Ordinal)
        ||tag.StartsWith("dataport",StringComparison.Ordinal)||tag.StartsWith("panel_",StringComparison.Ordinal);

    /// <summary>One encounter's state (immutable: the authority forks it with the reliable group).</summary>
    internal sealed record State(Spec Spec,string? Item,int Quantity,string MissionType)
    {
        // ---- what the client reported ----
        internal bool Picked{get;init;}
        internal bool MainSeen{get;init;}
        internal bool FailedSeen{get;init;}
        internal bool AlarmSeen{get;init;}
        internal bool CollateralSeen{get;init;}
        internal bool LeftSeen{get;init;}
        /// <summary>The upload: a report kind 30 (or a kind 32 upload) named this mission's item; how it was seen ("report", "download-report", "uploaddata").</summary>
        internal bool UploadSeen{get;init;}
        internal string? UploadBy{get;init;}
        /// <summary>The upload safety net: when this script first saw the PUT uploaddata of its mission (-1: not yet).</summary>
        internal long UploadNoticedAt{get;init;}=-1;
        /// <summary>The feed's upload sequence of this mission when the script first looked (-1: not yet); only a later one counts.</summary>
        internal long UploadBase{get;init;}=-1;
        /// <summary>The reactor reboot game event came after the objectives existed (<see cref="Spec.Reboot"/>).</summary>
        internal bool RebootSeen{get;init;}
        // ---- what went out ----
        /// <summary>The reboot objective was completed (k33, k15 state 2).</summary>
        internal bool RebootDone{get;init;}
        internal int NextStep{get;init;}
        internal long StepAt{get;init;}=-1;
        internal ulong Object{get;init;}
        internal bool MissingLogged{get;init;}
        internal ulong Objectives{get;init;}
        internal bool ObjectivesSent{get;init;}
        internal bool OwnerSent{get;init;}
        internal bool RuleSent{get;init;}
        internal bool Relevant{get;init;}
        internal bool CrimeSent{get;init;}
        internal long CompletedAt{get;init;}=-1;
        internal ulong Leave{get;init;}
        /// <summary>"complete", "left" or "failed" (null: running).</summary>
        internal string? Outcome{get;init;}
        internal bool SetupDone=>NextStep>=Spec.Steps.Count;
        internal bool Failing=>FailedSeen||Spec.Rule==Rule.Covert&&AlarmSeen||Spec.Rule==Rule.Ncd&&CollateralSeen;
    }

    /// <summary>The state of a new encounter of <paramref name="name"/> (null: not an item script): the item, its quantity and the mission type from the
    /// request's override labels.</summary>
    internal static State? Begin(string name,string overrides,EncounterScenarioScript.RequestTexts texts)
    {
        if(!Specs.TryGetValue(name,out var spec))return null;
        var item=Label(overrides,spec.ItemLabel,"[A-Za-z0-9_]{1,128}");
        var quantity=spec.QuantityLabel is {} q&&Label(overrides,q,"[0-9]{1,3}") is {} text&&int.TryParse(text,System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,out var n)&&n is >0 and <=MaximumQuantity?n:1;
        return new(spec,item,quantity,texts.MissionType??spec.Type);
    }
    /// <summary>The bounded data of an override label (<c>&lt;label&gt;X&lt;/label&gt;&lt;data&gt;Y&lt;/data&gt;</c>), or null.</summary>
    internal static string? Label(string overrides,string label,string pattern)
    {
        if(overrides.Length>EdServerScenarioChannelCodec.MaximumText)return null;
        try
        {
            var m=Regex.Match(overrides,$"<label>\\s*{Regex.Escape(label)}\\s*</label>\\s*<data>\\s*({pattern})\\s*</data>",RegexOptions.Singleline|RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(50));
            return m.Success?m.Groups[1].Value:null;
        }
        catch(RegexMatchTimeoutException){return null;}
    }

    /// <summary>Folds one client report into the state: kind 29 of this mission (Signed 12), kind 7 of this mission's item (Ids 11), the settlement
    /// alarm (root kind 10), the owner's kill of an AI humanoid (object kind 0 with Ids 1 = the owner).</summary>
    internal static State Observe(State s,ScenarioReport report,ulong requester,ulong mission,EncounterScenarioScript.Settlement settlement)
    {
        var next=s;
        var states=report.States.Select(x=>(Object:(ulong?)null,State:x)).Concat(report.Objects.SelectMany(o=>o.States.Select(x=>(Object:(ulong?)o.Key,State:x))));
        foreach(var (obj,state) in states)
        {
            var bag=state.Bag;
            switch(state.Kind)
            {
                case 29 when mission!=0&&bag.Signed.Any(e=>e.Key==12&&unchecked((ulong)e.Value)==mission):
                    switch(bag.Strings.FirstOrDefault(e=>e.Key==46).Value)
                    {
                        case MainComplete:next=next with{MainSeen=true};break;
                        case MissionFailed:next=next with{FailedSeen=true};break;
                        // EVIDENCE (LeaveSettlementObjective, LeavePOIObjective): only a leave after the leave objective exists counts.
                        case {} name when name==s.Spec.LeaveEvent&&next.Leave!=0:next=next with{LeftSeen=true};break;
                    }
                    break;
                // PROVEN (ME_HackUpload MainObjectiveTracker, ScenarioUtils DataTransferContains): report 30 MissionDataTransferCompleted lists the item
                // (ignoring case) with this mission at the same index; the direction is not tested for an upload. INFERRED (report 30 never recorded): its bag is
                // the recorded 31/32 bag (string list 22 items, id list 12 missions, Bytes 41 download). A kind-32 DataTransferCompleted with Bytes 41 = 0 and
                // the item counts the same way (POLICY safety net).
                case 30 or 32 when s.Spec.Done==Done.Upload&&s.Item is {} data&&mission!=0&&!next.UploadSeen
                    &&(state.Kind==30||bag.Bytes.FirstOrDefault(e=>e.Key==41).Value==0)&&Transfers(bag,data,mission):
                    next=next with{UploadSeen=true,UploadBy=state.Kind==30?"report":"transfer-report"};break;
                case 7 when s.Item is {} item&&mission!=0&&bag.Ids.Any(e=>e.Key==11&&e.Value==mission)
                    &&string.Equals(bag.Strings.FirstOrDefault(e=>e.Key==39).Value,item,StringComparison.OrdinalIgnoreCase)
                    &&bag.Signed.FirstOrDefault(e=>e.Key==6).Value>=s.Quantity:
                    next=next with{Picked=true};break;
                case 10 when obj is null&&bag.Strings.Any(e=>e.Key==11&&e.Value==Alarm):
                    next=next with{AlarmSeen=true};break;
                // PROVEN (RebootTracker: WaitFor_GameEvent after the objectives exist): a reboot before that is not waited for.
                case 10 when s.Spec.Reboot&&s.ObjectivesSent&&bag.Strings.Any(e=>e.Key==11&&e.Value==RebootEvent):
                    next=next with{RebootSeen=true};break;
                case 0 when obj is {} victim&&requester!=0&&bag.Ids.Any(e=>e.Key==1&&e.Value==requester)
                    &&settlement.Humanoids.TryGetValue(victim,out var npc)&&npc.Ai:
                    next=next with{CollateralSeen=true};break;
            }
        }
        return next==s?s:next;
    }
    /// <summary>Whether a transfer report bag lists <paramref name="item"/> (ignoring case) with <paramref name="mission"/> at the same index.</summary>
    internal static bool Transfers(ScenarioPropertyBag bag,string item,ulong mission)
    {
        var items=bag.StringLists.FirstOrDefault(e=>e.Key==22).Value??[];var missions=bag.IdLists.FirstOrDefault(e=>e.Key==12).Value??[];
        for(var i=0;i<items.Count&&i<missions.Count;i++)
            if(missions[i]==mission&&string.Equals(items[i],item,StringComparison.OrdinalIgnoreCase))return true;
        return false;
    }

    /// <summary>
    /// POLICY: the level object for the item: among the reported objects carrying one of the first tag set's tags (then the fallback set's), not held by
    /// another live encounter (<paramref name="claimed"/>), the lowest hash of the mission and object ids. 0: none reported yet.
    /// </summary>
    internal static ulong Choose(Place place,EncounterScenarioScript.Settlement settlement,ulong mission,IReadOnlyCollection<ulong> claimed)
    {
        foreach(var set in Tags(place))
        {
            var pick=settlement.Objects.Where(o=>!claimed.Contains(o.Key)&&o.Value.Any(set.Contains)).Select(o=>o.Key)
                .OrderBy(key=>(key*0x9E37_79B9_7F4A_7C15UL)^mission).ThenBy(key=>key).FirstOrDefault();
            if(pick!=0)return pick;
        }
        return 0;
    }

    /// <summary>The events due now (<see cref="EncounterScenarioScript.Advance"/> for an item script).</summary>
    internal static EncounterScenarioScript.Step Advance(EncounterScenarioScript.Run run,EncounterScenarioScript.Context c,long now,long openedAt,
        EncounterScenarioScript.Settlement settlement)
    {
        var s=run.Item!;var spec=s.Spec;var events=new List<ScenarioEvent>();var happened=new List<string>();var v=c.Values;
        var type="$"+s.MissionType+";";var owner=(IReadOnlyList<ulong>)[v.Requester];var rule=spec.Rule==Rule.Covert?CovertText:spec.Rule==Rule.Ncd?NcdText:null;
        ulong o()=>s.Objectives;
        ScenarioEventReference Primary()=>EncounterScenarioScript.Ref(o(),v,EncounterScenarioScript.PrimaryPrefix,type);
        ScenarioEventReference Shared()=>EncounterScenarioScript.Ref(o()+1,v,EncounterScenarioScript.SharedPrefix,type);
        IReadOnlyList<ScenarioEventReference> Both()=>spec.SharedFirst?[Shared(),Primary()]:[Primary(),Shared()];
        // The container form names the locstring (no $ and ;) and the object; the plain form (POI scripts) names the text itself and no object.
        ScenarioEventObject Main(bool primary,byte state,bool owned)
        {
            var text=primary?spec.Objective:spec.SharedObjective??spec.Objective;
            return spec.Plain?EncounterScenarioScript.Obj(primary?o()+2:o()+3,primary?o():o()+1,v,0,state,text,0,0,owned?owner:[])
                :new(primary?o()+2:o()+3,0,primary?o():o()+1,v.Scenario,0,state,6,"",0,0,0,null,[],text,s.Object,false,owned?owner:[],"",15,spec.Reboot?2:1);
        }
        // The offline download's reboot objective (the ids the rule objectives take elsewhere: the offline download has no rule).
        ScenarioEventObject RebootObj(bool primary,byte state,bool owned)=>new(primary?o()+4:o()+5,0,primary?o():o()+1,v.Scenario,0,state,6,RebootText,0,0,0,null,[],"",0,false,
            owned?owner:[],"",15,1);
        IEnumerable<ScenarioEventObject> RebootObjs(byte state,bool owned)=>!spec.Reboot?[]:spec.SharedFirst?[RebootObj(false,state,false),RebootObj(true,state,owned)]
            :[RebootObj(true,state,owned),RebootObj(false,state,false)];
        ScenarioEventObject RuleObj(bool primary,byte state,bool owned)=>new(primary?o()+4:o()+5,0,primary?o():o()+1,v.Scenario,0,state,6,rule!,0,0,0,null,[],"",0,false,
            owned?owner:[],"",15,2);
        ScenarioEventObject LeaveObj(bool primary,byte state)=>EncounterScenarioScript.Obj(primary?s.Leave:s.Leave+1,primary?o():o()+1,v,0,state,
            primary?spec.LeavePrimary:spec.LeaveShared,0,0,primary?owner:[]);
        void FailedEvent(){if(spec.Failed.Length>0)events.Add(Counted(c,16,strings:[new(11,spec.Failed)],ids:[new(11,run.Mission)]));}
        IEnumerable<ScenarioEventObject> RuleObjs(byte state,bool owned)=>rule is null||!s.RuleSent?[]:[RuleObj(false,state,false),RuleObj(true,state,owned)];
        IEnumerable<ScenarioEventObject> MainObjs(byte state)=>spec.SharedFirst?[Main(false,state,false),Main(true,state,s.OwnerSent)]:[Main(true,state,s.OwnerSent),Main(false,state,false)];
        void Relevance(byte kind)=>events.Add(Counted(c,kind,ids:[new(8,s.Object),new(11,run.Mission)]));

        // ---- the setup ----
        while(!s.SetupDone&&s.Outcome is null)
        {
            var step=spec.Steps[s.NextStep];
            var from=s.StepAt<0?openedAt:s.StepAt;
            if(now-from<step.After)break;
            if(step.Acts.HasFlag(Act.Loot))
            {
                if(s.Item is null)
                {
                    if(!s.MissingLogged){happened.Add("item-missing");s=s with{MissingLogged=true};}
                    break;
                }
                var chosen=Choose(spec.Place,settlement,run.Mission,c.Claimed);
                if(chosen==0)
                {
                    if(!s.MissingLogged&&now-from>=ObjectWaitMilliseconds){happened.Add("object-missing");s=s with{MissingLogged=true};}
                    break;
                }
                s=s with{Object=chosen};
                // EVIDENCE k81: the data port names itself as the owner (Ids 3) and appends; the container and the reactor replace.
                var data=spec.Place==Place.DataPort;
                events.Add(Counted(c,81,strings:[new(39,s.Item)],bytes:[new(43,(byte)(data?1:0))],signed:[new(10,s.Quantity),new(11,s.Quantity)],
                    ids:data?[new(3,chosen),new(8,chosen),new(11,run.Mission)]:[new(8,chosen),new(11,run.Mission)]));
                if(spec.Bucket)events.Add(Counted(c,81,strings:[new(38,Bucket)],bytes:[new(43,1)],signed:[new(10,1),new(11,4)],ids:[new(8,chosen),new(11,run.Mission)]));
                happened.Add("loot");
            }
            if(step.Acts.HasFlag(Act.Expect))
            {
                if(s.Item is null)
                {
                    if(!s.MissingLogged){happened.Add("item-missing");s=s with{MissingLogged=true};}
                    break;
                }
                var chosen=Choose(spec.Place,settlement,run.Mission,c.Claimed);
                if(chosen==0)
                {
                    if(!s.MissingLogged&&now-from>=ObjectWaitMilliseconds){happened.Add("object-missing");s=s with{MissingLogged=true};}
                    break;
                }
                s=s with{Object=chosen};
                // PROVEN (executable FUN_1429c91a0, Action_AddExpectedData): k89 {Ids 8 the port, Strings 39 the item, Ids 11 the mission}; the script passes no
                // count, so Signed 6 is not sent. INFERRED: the counter (Ids 15) and requester (Ids 5) as every recorded counted script event.
                events.Add(Counted(c,89,strings:[new(39,s.Item)],ids:[new(8,chosen),new(11,run.Mission)]));
                happened.Add("expect");
            }
            if(step.Acts.HasFlag(Act.Add)){Relevance(ScenarioEventKinds.AddRelevantMissionID);s=s with{Relevant=true};}
            if(step.Acts.HasFlag(Act.Remove)){Relevance(ScenarioEventKinds.RemoveRelevantMissionID);s=s with{Relevant=false};}
            if(step.Acts.HasFlag(Act.Objectives))
            {
                s=s with{Objectives=c.Objectives(6),ObjectivesSent=true,OwnerSent=spec.Owned,RuleSent=rule is not null&&spec.RuleWithObjectives};
                IEnumerable<ScenarioEventObject> objects=[..MainObjs(1),..(spec.RuleWithObjectives?RuleObjs(1,spec.Owned):Enumerable.Empty<ScenarioEventObject>()),
                    ..RebootObjs(1,spec.Owned)];
                events.Add(EncounterScenarioScript.Objectives(c,Both(),[..objects]));
                happened.Add("objectives");
            }
            if(step.Acts.HasFlag(Act.Owner))
            {
                // EVIDENCE: the owner's k15 lists the main primary objective with the owner and the rule objectives (created here, or only their primary
                // with the owner when they came with the objectives).
                var created=rule is not null&&!s.RuleSent;
                s=s with{OwnerSent=true,RuleSent=rule is not null};
                // PROVEN (offline download): AddCommanderToObjective on the main primary, then on the reboot primary.
                IReadOnlyList<ScenarioEventObject> objects=rule is null?spec.Reboot?[Main(true,1,true),RebootObj(true,1,true)]:[Main(true,1,true)]
                    :created?spec.SharedFirst?[RuleObj(false,1,false),RuleObj(true,1,true),Main(true,1,true)]:[Main(true,1,true),RuleObj(false,1,false),RuleObj(true,1,true)]
                    :[Main(true,1,true),RuleObj(true,1,true)];
                events.Add(EncounterScenarioScript.Objectives(c,rule is not null&&created?Both():[Primary()],objects));
                happened.Add("owner");
            }
            s=s with{NextStep=s.NextStep+1,StepAt=now};
        }

        // ---- the upload's safety net (POLICY, report kind 30 never recorded): the PUT uploaddata of this mission, then no report for 5 s ----
        if(spec.Done==Done.Upload&&s.Outcome is null&&!s.UploadSeen&&c.Uploaded is {} uploaded)
        {
            // Only an upload after this encounter started counts (the feed lives for the process: a return to the settlement restarts the encounter).
            if(s.UploadBase<0)s=s with{UploadBase=uploaded(run.Mission)};
            if(s.UploadNoticedAt<0&&uploaded(run.Mission)>s.UploadBase){s=s with{UploadNoticedAt=now};happened.Add("upload.noticed");}
            if(s.UploadNoticedAt>=0&&now-s.UploadNoticedAt>=UploadFallbackMilliseconds){s=s with{UploadSeen=true,UploadBy="uploaddata"};happened.Add("upload.fallback");}
        }

        // ---- the offline download's reboot (RebootTracker): SetObjectiveComplete(reboot, intensity 0): k33 for the commander holding the primary, then both
        // reboot objectives Complete; the main objective is untouched (the data port is downloaded on its own) ----
        if(spec.Reboot&&s.RebootSeen&&!s.RebootDone&&s.ObjectivesSent&&s.Outcome is null or "complete")
        {
            if(s.OwnerSent)events.Add(Flourish(c,"ObjectiveComplete",0));
            events.Add(EncounterScenarioScript.Objectives(c,Both(),[..RebootObjs(2,s.OwnerSent)]));
            s=s with{RebootDone=true};happened.Add("reboot");
        }
        // ---- the failure: the mission's MissionFailed, the alarm (covert), a bystander's death (no collateral) ----
        if(s.Failing&&s.Outcome is null or "complete")
        {
            if(spec.Rule==Rule.Covert&&s.AlarmSeen&&!s.CrimeSent)
            {
                events.Add(EncounterScenarioScript.Signal(c,Crime,run.Mission));
                s=s with{CrimeSent=true};
            }
            if(!s.ObjectivesSent)FailedEvent();
            else
            {
                if(s.Outcome=="complete"&&s.Leave==0)
                {
                    s=s with{Leave=c.Objectives(2)};
                    events.Add(EncounterScenarioScript.Objectives(c,[Primary(),Shared()],[LeaveObj(true,1),LeaveObj(false,1)]));
                }
                var leave=s.Outcome=="complete";
                // EVIDENCE: one k33 MissionFailed per failed objective the owner holds, then <X>Failed, then the objectives in state 3.
                if(leave||s.OwnerSent)events.Add(Flourish(c,MissionFailed,0));
                if(rule is not null&&s.RuleSent&&s.OwnerSent)events.Add(Flourish(c,MissionFailed,0));
                FailedEvent();
                IEnumerable<ScenarioEventObject> failed=leave?[LeaveObj(true,3),LeaveObj(false,3)]:MainObjs(3);
                events.Add(EncounterScenarioScript.Objectives(c,Both(),spec.SharedFirst?[..RuleObjs(3,true),..failed]:[..failed,..RuleObjs(3,true)]));
            }
            s=s with{Outcome="failed"};run=run with{LeftAt=now};
            happened.Add(spec.Rule==Rule.Covert&&s.AlarmSeen?"failed.alarm":spec.Rule==Rule.Ncd&&s.CollateralSeen?"failed.collateral":"failed");
        }
        // ---- the completion ----
        else if(s.Outcome is null&&s.SetupDone&&(spec.Done switch{Done.Pickup=>s.Picked,Done.Main=>s.MainSeen,Done.Upload=>s.UploadSeen,_=>s.Picked||s.MainSeen}))
        {
            events.Add(Flourish(c,"ObjectiveComplete",1));
            // EVIDENCE (salvage: its own RemoveRelevantMissionID; the download: SetMissionCritical sees the objective inactive).
            if(spec.CompletionRemoves){Relevance(ScenarioEventKinds.RemoveRelevantMissionID);s=s with{Relevant=false};}
            events.Add(EncounterScenarioScript.Objectives(c,Both(),[..MainObjs(2)]));
            // PROVEN (ME_HackUpload): Action_SendGameEvent("MissionDataUploaded", owner, true, mission) after the objective completes: the mission's
            // ProgressOnEventRecieved "MissionDataUploaded&id". The shape of the scripts' other owner/mission game events (<X>Failed {Ids 5, 11, 15}).
            if(spec.Success is {} success)events.Add(Counted(c,16,strings:[new(11,success)],ids:[new(11,run.Mission)]));
            s=s with{Outcome="complete",CompletedAt=now};run=run with{CompletedAt=now};
            happened.Add(spec.Done==Done.Upload?"complete.upload."+s.UploadBy:s.Picked?"complete.pickup":"complete.main");
        }
        else if(s.Outcome=="complete"&&s.Leave==0&&now-s.CompletedAt>=EncounterScenarioScript.FollowUpMilliseconds)
        {
            s=s with{Leave=c.Objectives(2)};
            events.Add(EncounterScenarioScript.Objectives(c,[Primary(),Shared()],[LeaveObj(true,1),LeaveObj(false,1)]));
            happened.Add("leave.objective");
        }
        else if(s.Outcome=="complete"&&s.Leave!=0&&s.LeftSeen)
        {
            events.Add(Flourish(c,"ObjectiveComplete",1));
            if(rule is not null&&s.RuleSent)events.Add(Flourish(c,"ObjectiveComplete",1));
            events.Add(EncounterScenarioScript.Objectives(c,[Primary(),Shared()],[LeaveObj(true,2),LeaveObj(false,2),..RuleObjs(2,true)]));
            s=s with{Outcome="left"};run=run with{LeftAt=now};happened.Add("leave");
        }
        run=run with{Item=s};
        // A POI script is the parent scenario of its site: the server never stops it (the client's leave, RPC139, ends it with the instance).
        return new(run,events,happened,!spec.Poi&&run.LeftAt>=0&&now-run.LeftAt>=EncounterScenarioScript.StopAfterLeaveMilliseconds);
    }

    /// <summary>A counted script event: bag Ids 5 the requester and 15 a counter (message = counter + 1) plus the given values, ids sorted.</summary>
    internal static ScenarioEvent Counted(EncounterScenarioScript.Context c,byte kind,IReadOnlyList<ScenarioKeyed<string>>? strings=null,IReadOnlyList<ScenarioKeyed<byte>>? bytes=null,
        IReadOnlyList<ScenarioKeyed<long>>? signed=null,IReadOnlyList<ScenarioKeyed<ulong>>? ids=null)
    {
        var counter=c.Counters(2);
        var all=new List<ScenarioKeyed<ulong>>{new(5,c.Values.Requester),new(15,counter)};
        if(ids is not null)all.AddRange(ids);
        return new(ScenarioPropertyBag.Empty with{Strings=strings??[],Bytes=bytes??[],Signed=signed??[],Ids=all.OrderBy(e=>e.Key).ToArray()},kind,counter+1,c.Values.Scenario,
            ScenarioEventPayload.None,[],[]);
    }
    /// <summary>k33 AudioMissionFlourish {Strings 15, Signed 6, Ids 5} (no counter).</summary>
    private static ScenarioEvent Flourish(EncounterScenarioScript.Context c,string name,long intensity)=>new(ScenarioPropertyBag.Empty with
        {Strings=[new(15,name)],Signed=[new(6,intensity)],Ids=[new(5,c.Values.Requester)]},33,c.Counters(1),c.Values.Scenario,ScenarioEventPayload.None,[],[]);
}
