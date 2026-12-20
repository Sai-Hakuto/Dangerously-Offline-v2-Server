using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeMissionListener;
using static DangerouslyOffline.Core.NativeMissionTransition;

namespace DangerouslyOffline.Core;

/// <summary>
/// The on-foot item jobs: travel to a settlement, get (or use) a mission item there, leave, hand in at the giver. The objective table follows one shape.
/// <para>EVIDENCE (collect 80023, official 2026-10-31): travel [panel t0, Timeout t1, in the target system ProgressOnDistanceFromSettlement t2 2500 m closer] →
/// find 4 [panel Find t0, Timeout t1, RequestEncounter t2 "ME_SpawnCollectItem" (item name, quantity and mission-type overrides; fired on every listener
/// switch with Choice 1, the state stays), PlayerDies t3 (fired on an on-foot death: the failure chain), CheckPlayerMicroResources t4 [mission id, item, 1,
/// true, true]]. The hack upload's accept state already lists PlayerDies (t2, fired on the same death: the failure chain, failed panel with TIME_LEFT) and
/// its RPC84 carries the virus in the ship locker (s18 &lt;datas&gt; item with the missionId).</para>
/// <para>EVIDENCE of the shared item mechanism (the abandoned-settlement salvage 80086, the only item job completed officially, 2026-10-31; see
/// <see cref="NativeOnFootSalvageAbandonedFamily"/>): the picked-up item carries the mission id (PUT updatebackpack row {id, quantity, previousQuantity,
/// missionId}; journal BackpackChange MissionID), the CheckPlayerMicroResources [mission id, item, 1, true, true] fires at the pickup (the same
/// millisecond) and moves to the deliver stage (journal MissionRedirected to the giver station: client-side, from the deliver panel); the deliver stage
/// keeps the mission expiry (no extra day), its panel lists the item after the options and ends with DELIVERTO; leaving the settlement (3000 m farther)
/// → SendMissionObjectiveCompleteEvent "PlayerLeavesSettlement" + InstantProgress (fired at once) → the hand-in state [panel, Timeout, VisitStation at the
/// giver station]; RPC87 as every on-foot hand-in (h148 2, b168 1, the giver alone, credits = the chosen option).</para>
/// <para>INFERRED: the families below share that mechanism after their own find step (the leave → instant → hand-in tail is also the assassination's);
/// heist, download, upload and sabotage approach 2500 m as collect and complete the find state on the item check. POLICY: their find/deliver/leave/hand-in
/// state and objective numbers that were not captured (chosen without a clash with the captured ones; the earlier tables reused one index for the deliver
/// panel and the item check or PlayerDies); the "MainObjectiveComplete" event of the deliver stage keeps the state (never fired officially). The RPC84
/// element (interactable kind and slot bytes) is the captured one of each template; the slot meaning is UNKNOWN.</para>
/// </summary>
internal abstract class NativeOnFootItemFamily:NativeOnFootSettlementFamily
{
    /// <summary>The graph's states and objective indices (captured where the family has evidence): travel, find, deliver (leave the settlement), left
    /// (the instant step), hand-in, failure chain.</summary>
    internal sealed record Graph(uint Travel,ushort TravelPanel,ushort Timeout,ushort? TravelDies,ushort Approach,uint Find,ushort FindPanel,ushort? Encounter,ushort Dies,
        ushort? FailEvent,ushort Check,uint Deliver,ushort DeliverPanel,ushort Leave,ushort MainComplete,uint Left,ushort LeftComplete,ushort Instant,uint HandIn,ushort Visit,
        ushort FailedPanel,ushort FailedEvent);
    protected abstract Graph Shape{get;}
    protected override uint AcceptState=>Shape.Travel;
    private IReadOnlyList<NativeMissionObjectiveSpec>? objectives;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives??=Build(Shape);
    private NativeMissionObjectiveSpec[] Build(Graph g)
    {
        var failed=FailedState;
        var specs=new List<NativeMissionObjectiveSpec>{new(Ship,g.TravelPanel,0,Panel,Abandon,g.Travel),new(Ship,g.Timeout,1,Timeout,Expire,g.Travel,failed)};
        if(g.TravelDies is {} dies)specs.Add(new(Ship,dies,2,Dies,Expire,g.Travel,failed));
        specs.Add(new(Ship,g.Approach,g.TravelDies is null?2u:3u,Distance,Progress,g.Travel,g.Find));
        specs.AddRange(FindObjectives(g));
        specs.AddRange([new(Ship,g.DeliverPanel,0,Panel,Abandon,g.Deliver),new(Ship,g.Timeout,1,Timeout,Expire,g.Deliver,failed),new(Ship,g.Dies,2,Dies,Expire,g.Deliver,failed),
            new(Ship,g.Leave,3,Distance,Progress,g.Deliver,g.Left),new(Ship,g.MainComplete,4,Complete,Progress,g.Deliver)]);
        specs.AddRange([new(Ship,g.DeliverPanel,0,Panel,Abandon,g.Left),new(Ship,g.Timeout,1,Timeout,Expire,g.Left,failed),new(Ship,g.Dies,2,Dies,Expire,g.Left,failed),
            new(Ship,g.LeftComplete,3,Complete,Progress,g.Left),new(Ship,g.Instant,4,InstantProgress,Progress,g.Left,g.HandIn)]);
        specs.AddRange([new(Ship,g.DeliverPanel,0,Panel,Abandon,g.HandIn),new(Ship,g.Timeout,1,Timeout,Expire,g.HandIn,failed),new(GiverStation,g.Visit,2,Visit,TurnIn,g.HandIn)]);
        specs.AddRange(FailureChain(g.FailedPanel,g.FailedEvent,g.Instant,failed,FailedShownState));
        return specs.ToArray();
    }
    /// <summary>The find state's objectives: [panel, Timeout, RequestEncounter?, PlayerDies, ProgressOnEventRecieved?, CheckPlayerMicroResources] (EVIDENCE
    /// collect, heist, hack download); a family with another captured order overrides it.</summary>
    protected virtual IEnumerable<NativeMissionObjectiveSpec> FindObjectives(Graph g)
    {
        yield return new(Ship,g.FindPanel,0,Panel,Abandon,g.Find);yield return new(Ship,g.Timeout,1,Timeout,Expire,g.Find,FailedState);
        var t=2u;
        if(g.Encounter is {} encounter)yield return new(Ship,encounter,t++,Encounter,Progress,g.Find);
        yield return new(Ship,g.Dies,t++,Dies,Expire,g.Find,FailedState);
        if(g.FailEvent is {} failEvent)yield return new(Ship,failEvent,t++,Event,Expire,g.Find,FailedState);
        yield return new(Ship,g.Check,t,Check,Progress,g.Find,g.Deliver);
    }
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>
        state==Shape.Find?("Find",false,(byte)2):state==Shape.Deliver||state==Shape.Left||state==Shape.HandIn?("Deliver",true,(byte)0):("Travel",false,(byte)2);
    protected override bool Delivering(uint state)=>false;
    protected override bool ItemDeliverPanel=>true;
    public override bool TurnInReady(NativeMission mission)=>mission.State==Shape.HandIn;
    /// <summary>The find step's encounter and its override label prefix (EVIDENCE: collect "ME_SpawnCollectItem"/collect, heist
    /// "ME_SpawnHeistItem_Covert"/heist, hack download "ME_SpawnHackData_Covert"/data, sabotage "ME_SabotagePower"/powerCore).</summary>
    protected virtual (string Name,string Label) EncounterKind=>("ME_SpawnCollectItem","collect");
    public override IReadOnlyList<string> Encounters=>Shape.Encounter is null?[]:[EncounterKind.Name];
    /// <summary>The encounter's override labels (EVIDENCE: "&lt;label&gt;ResourceName"/"...ResourceQuantity", sabotage "powerCoreName"/"powerCoreQuantity").</summary>
    protected virtual (string Name,string Quantity) OverrideLabels=>(EncounterKind.Label+"ResourceName",EncounterKind.Label+"ResourceQuantity");
    /// <summary>The event the client fires when the job is blown (EVIDENCE: heist "HeistFailed", hack download "DownloadFailed", each fired on detection:
    /// the failure chain).</summary>
    protected virtual string FailEventName=>"";
    /// <summary>The failure event the find state listens for (null: none): the script's <c>&lt;X&gt;Failed</c> (ItemEncounterScript).</summary>
    internal string? FindFailEvent=>Shape.FailEvent is null?null:FailEventName;
    /// <summary>The find panel's record order, when it differs from the travel one (EVIDENCE: heist and 80086 move TIME_LEFT after the item).</summary>
    protected virtual Token[]? FindLayout=>null;
    protected override Token[] PanelLayoutOf(uint state)=>state==Shape.Find&&FindLayout is {} find?find:PanelLayout;
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class switch
    {
        Distance=>DistancePayload(mission.Offer,spec.State==Shape.Deliver?LeaveMetres:ApproachMetres,spec.State==Shape.Deliver),
        Complete when spec.State==Shape.Deliver=>CompletePayload(MainObjectiveComplete),
        Complete when spec.State==Shape.Left=>CompletePayload(LeavesSettlement),
        Event when spec.State==Shape.Find=>EventPayload(mission,FailEventName),
        Encounter when Item is {} item=>EncounterPayload(mission.Offer,EncounterKind.Name,[ItemOverride("MicroResourceNameOverride",OverrideLabels.Name,item.Symbol),
            ItemOverride("MicroResourceQuantityOverride",OverrideLabels.Quantity,"1"),MissionTypeOverride(MissionType)],0),
        _=>null,
    };
    /// <summary>EVIDENCE (80086, assassination): the deliver stage's events.</summary>
    internal const string MainObjectiveComplete="MainObjectiveComplete",LeavesSettlement="PlayerLeavesSettlement";
    /// <summary>An encounter override document (EVIDENCE: one-space indent on collect, a tab on the abandoned-settlement salvage).</summary>
    internal static string ItemOverride(string element,string label,string data,string indent=" ")=>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<{element}>\n{indent}<label>{label}</label>\n{indent}<data>{data}</data>\n</{element}>\n";
}

/// <summary>Mission_OnFoot_Collect_MB (80023, category 55, "OF_MB_Collect"): collect documents at a settlement. EVIDENCE offer, accept, approach, find,
/// the death failure and its close (the client fired the failed panel's t0 later: RPC87 h148 2, u70 3, b168 1); the item check payload is the one 80086
/// fired at its pickup (EVIDENCE of the mechanism); the collect pickup, deliver tail and hand-in INFERRED from 80086.</summary>
internal sealed class NativeOnFootCollectFamily:NativeOnFootItemFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    public override string Key=>"OnFootCollect";
    public override string Template=>"Mission_OnFoot_Collect_MB";
    public override ulong TemplateId=>80023;
    public override uint Category=>55;
    public override string ShortName=>"OF_MB_Collect";
    protected override string MissionType=>"MissionType_Collect";
    protected override double Effect=>1.98;
    protected override (string Name,int Rank) RequiredRank=>("Penniless",0);
    protected override bool TradeRank=>true;
    protected override (int Low,int High) RewardRange=>(55_000,57_000);
    protected override double MicroresourceShare=>40_000;
    protected override long OfferSeconds=>22_000;
    protected override (string Symbol,string Kind)? Item=>("PersonalDocuments","GOODS");
    protected override (string Kind,byte[] Slots)? Element=>("Container",[14,15,16,17,18,19,20,21]);
    protected override Graph Shape{get;}=new(0,1,12,null,7,4,2,9,5,null,6,3,3,11,13,5,14,0,6,8,4,10);
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
        T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Help,"Mission_OnFootHelp_Collect"),
        T(Kind.DeliverTo),T(Kind.Marker),
    ];
    protected override Token[] PanelLayout{get;}=
        [T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),T(Kind.AssociateAlt)];
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","startStationName","startSystemName","startStationSystemName","destinationSettlementName",
        "destinationSettlementSystemName","DestinationSystemName","StartStationSystemName"];
}

/// <summary>Mission_OnFoot_Heist_Covert_MB (80042, category 68, "OF_MB_Heist_C"): steal an item from a settlement container. EVIDENCE (one official run
/// 2026-10-31, failed on detection): offer, accept (travel 4 [panel#3, Timeout#13, ProgressOnDistanceFromSettlement#7 t2 2500 m closer], element Container),
/// approach → find 3 [panel#1 Find (TIME_LEFT after the item), Timeout#13, RequestEncounter#10 t2 "ME_SpawnHeistItem_Covert" (heistResourceName,
/// heistResourceQuantity, mission type; one-space indent; fired with Choice 1, the state stays), PlayerDies#5 t3, ProgressOnEventRecieved#8 t4
/// "HeistFailed&amp;id", CheckPlayerMicroResources#6 t5 [id, item, 1, true, true]]; the client fired t4 when the commander was caught trespassing (journal
/// CommitCrime onFoot_trespass a few seconds before; no death) → the failure chain 1 [failed panel#4 with TIME_LEFT, "MissionFailed"#12, InstantProgress#0]
/// → 2. The pickup, deliver tail and hand-in INFERRED from 80086 (POLICY states 5/6/7, indices 9, 11, 14, 15, 2).</summary>
internal class NativeOnFootHeistFamily:NativeOnFootItemFamily
{
    protected override NativeOnFootSettlementRule TargetRule=>NativeOnFootSettlementRule.Production;
    public override string Key=>"OnFootHeist";
    /// <summary>Illegal work against the settlement owner (owner rule 2026-11-10, <see cref="NativeOnFootSettlementFamily.IllegalWork"/>).</summary>
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_OnFoot_Heist_Covert_MB";
    public override ulong TemplateId=>80042;
    public override uint Category=>68;
    public override string ShortName=>"OF_MB_Heist_C";
    protected override string MissionType=>"MissionType_Heist_Covert";
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Soldier",3);
    protected override (int Low,int High) RewardRange=>(215_000,311_000);
    protected override double MicroresourceShare=>100_000;
    protected override long OfferSeconds=>22_000;
    protected override (string Symbol,string Kind)? Item=>("PersonalComputer","GOODS");
    protected override (string Kind,byte[] Slots)? Element=>("Container",[0,1,2,3,4,5,6,7,8,9,10,11]);
    protected override Graph Shape{get;}=new(4,3,13,null,7,3,1,10,5,8,6,5,9,11,14,6,15,0,7,2,4,12);
    protected override (string Name,string Label) EncounterKind=>("ME_SpawnHeistItem_Covert","heist");
    protected override string FailEventName=>"HeistFailed";
    protected override bool FailedPanelTimeLeft=>true;
    protected override Token[]? FindLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),
    ];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
        T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Warning,"Mission_PartComplete_Warning"),
        T(Kind.Help,"Mission_OnFootHelp_Heist"),T(Kind.Marker),T(Kind.DeliverTo),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),
    ];
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","HandInSystemName","startStationName","startSystemName","startStationSystemName",
        "destinationSettlementName","destinationSettlementSystemName","DestinationSystemName"];
}

/// <summary>Mission_OnFoot_Hack_Download_Covert_MB (80032, category 67, "OF_MB_Hack_Download_C"): download data at a settlement data port. EVIDENCE offer
/// and accept (travel 4 [panel#3, Timeout#13, ProgressOnDistanceFromSettlement#7 t2], element DataPort) and one official run 2026-10-31, failed on
/// detection: approach → find 3 [panel#1 Find (the travel record order), Timeout#13, RequestEncounter#10 t2 "ME_SpawnHackData_Covert" (dataResourceName,
/// dataResourceQuantity, mission type; one-space indent), PlayerDies#5 t3, ProgressOnEventRecieved#8 t4 "DownloadFailed&amp;id", CheckPlayerMicroResources#6
/// t5 [id, item, 1, true, true]]; the client fired t4 16 s after an onFoot_failureToSubmitToPolice crime against the settlement owner (no death) → the
/// failure chain 1 [failed panel#4 with TIME_LEFT, "MissionFailed"#11, InstantProgress#0] → 2 [failed panel#4], whose t0 later closed it (RPC87 h148 2,
/// u70 3). The download, deliver tail and hand-in INFERRED from 80086 (POLICY states 5/6/7, indices 9, 12, 14, 15, 2).</summary>
internal class NativeOnFootHackDownloadFamily:NativeOnFootItemFamily
{
    public override string Key=>"OnFootHackDownload";
    /// <summary>Illegal work against the settlement owner (owner rule 2026-11-10, <see cref="NativeOnFootSettlementFamily.IllegalWork"/>).</summary>
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_OnFoot_Hack_Download_Covert_MB";
    public override ulong TemplateId=>80032;
    public override uint Category=>67;
    public override string ShortName=>"OF_MB_Hack_Download_C";
    protected override string MissionType=>"MissionType_Hack_Download_Covert";
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>(300_000,321_000);
    protected override double MicroresourceShare=>85_000;
    protected override (string Symbol,string Kind)? Item=>("PatientHistory","DATA");
    protected override (string Kind,byte[] Slots)? Element=>("DataPort",[0,1,2,3,4,5,6,7,8,9,10,11,12]);
    protected override Graph Shape{get;}=new(4,3,13,null,7,3,1,10,5,8,6,5,9,12,14,6,15,0,7,2,4,11);
    protected override (string Name,string Label) EncounterKind=>("ME_SpawnHackData_Covert","data");
    protected override string FailEventName=>"DownloadFailed";
    protected override bool FailedPanelTimeLeft=>true;
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
        T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Warning,"Mission_Illegal_Warning"),
        T(Kind.Warning,"Mission_OnFootTip_LocalAlarmAction"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Help,"Mission_OnFootHelp_HackDownload"),T(Kind.Marker),
        T(Kind.TargetFaction),T(Kind.DeliverTo),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.TargetFaction),T(Kind.AssociateAlt),
    ];
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","HandInSystemName","startStationName","startSystemName","startStationSystemName",
        "destinationSettlementName","destinationSettlementSystemName","DestinationSystemName"];
}

/// <summary>Mission_OnFoot_Hack_Upload_Covert_MB (80035, category 63, "OF_MB_Hack_Upload_C"): upload a virus at a settlement data port. EVIDENCE offer,
/// accept (travel 4 [panel#4, Timeout#14, PlayerDies#6 t2], element DataPort, the virus handed over in the RPC84 ship locker) and the death failure (failed
/// panel #5 with TIME_LEFT, event #13) and its close (RPC87 u70 3, as collect); the find state follows the client script ME_HackUpload_Covert (its encounter,
/// the UploadFailed and MissionDataUploaded game events, see <see cref="FindObjectives"/>), the deliver tail and hand-in INFERRED from collect and 80086.
/// EVIDENCE: a failed upload's virus stays in the ship locker with its missionId (the locker XML of a later hand-in still listed it). Quarantined
/// (mission-quarantine.json) until one live run: k89 AddExpectedData and report kind 30 are INFERRED (docs/missions/HACK-UPLOAD-CAPTURE.md, C-1).</summary>
internal class NativeOnFootHackUploadFamily:NativeOnFootItemFamily
{
    /// <summary>EVIDENCE: the Virus ship-locker data item (game item id) and value the official RPC84 handed over.</summary>
    internal const ulong VirusItem=128972381;internal const int VirusValue=25_000;
    public override string Key=>"OnFootHackUpload";
    /// <summary>Illegal work against the settlement owner (owner rule 2026-11-10, <see cref="NativeOnFootSettlementFamily.IllegalWork"/>).</summary>
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_OnFoot_Hack_Upload_Covert_MB";
    public override ulong TemplateId=>80035;
    public override uint Category=>63;
    public override string ShortName=>"OF_MB_Hack_Upload_C";
    protected override string MissionType=>"MissionType_Hack_Upload_Covert";
    protected override double Effect=>4.62;
    protected override (string Name,int Rank) RequiredRank=>("Warrior",5);
    protected override (int Low,int High) RewardRange=>(310_000,460_000);
    protected override double MicroresourceShare=>85_000;
    protected override (string Symbol,string Kind)? Item=>("Virus","DATA");
    protected override (string Kind,byte[] Slots)? Element=>("DataPort",[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16]);
    protected override bool FailedPanelTimeLeft=>true;
    /// <summary>
    /// The find state (docs/missions REMAINING-2026-11-21 section 2.2 step 1; PROVEN: ME_HackUpload_Covert sends <c>MissionDataUploaded</c> after the upload and
    /// <c>UploadFailed</c> on a failure, both with the owner and the mission): [panel, Timeout, RequestEncounter "ME_HackUpload_Covert" (dataResourceName,
    /// dataResourceQuantity, mission type), PlayerDies, ProgressOnEventRecieved "UploadFailed&amp;id" → the failure chain, ProgressOnEventRecieved
    /// "MissionDataUploaded&amp;id" → deliver]. The earlier reversed CheckPlayerMicroResources is gone (audit W-5). POLICY: the indices 16 and 17 (never
    /// captured, unused by the captured ones) and the order (the settlement families' find order with the success event last, where the item check was).
    /// </summary>
    protected override Graph Shape{get;}=new(4,4,14,6,7,5,3,16,6,17,8,3,10,11,12,6,15,0,7,9,5,13);
    protected override (string Name,string Label) EncounterKind=>("ME_HackUpload_Covert","data");
    protected override string FailEventName=>ItemEncounterScript.UploadFailed;
    protected override IEnumerable<NativeMissionObjectiveSpec> FindObjectives(Graph g)
    {
        yield return new(Ship,g.FindPanel,0,Panel,Abandon,g.Find);yield return new(Ship,g.Timeout,1,Timeout,Expire,g.Find,FailedState);
        yield return new(Ship,g.Encounter!.Value,2,Encounter,Progress,g.Find);
        yield return new(Ship,g.Dies,3,Dies,Expire,g.Find,FailedState);
        yield return new(Ship,g.FailEvent!.Value,4,Event,Expire,g.Find,FailedState);
        yield return new(Ship,g.Check,5,Event,Progress,g.Find,g.Deliver);
    }
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Class==Event&&spec.State==Shape.Find&&spec.Next==Shape.Deliver?EventPayload(mission,ItemEncounterScript.Uploaded):base.Special(mission,spec);
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
        T(Kind.Material76),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Warning,"Mission_Illegal_Warning"),
        T(Kind.Warning,"Mission_OnFootTip_LocalAlarmAction"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Help,"Mission_OnFootHelp_HackUpload"),T(Kind.Marker),
        T(Kind.TargetFaction),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.TargetFaction),T(Kind.Rank),
        T(Kind.Marker),T(Kind.Associate),
    ];
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","HandInSystemName","startStationName","startSystemName","startStationSystemName",
        "destinationSettlementName","destinationSettlementSystemName","DestinationSystemName"];
    /// <summary>
    /// EVIDENCE: the accept hands the virus over in the ship locker (a &lt;datas&gt; row with the missionId; a failed upload's virus stays there). It is credited
    /// to the locker (NativeOnFootLocker) at accept; a locker the import validator refuses refuses the accept (nothing assigned).
    /// </summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        if(base.Accepting(account,ledger,mission,accept,now) is {} refusal)return refusal;
        var locker=NativeOnFootLocker.Locker(account);
        NativeOnFootLocker.Add(locker,"datas",(uint)VirusItem,1,mission.MissionId,VirusValue);
        try{NativeOnFootLocker.Store(account,locker);}
        catch(InvalidDataException){return "MissionNotAvailable";}
        return null;
    }
    /// <summary>EVIDENCE: the official RPC84 s18 is the whole ship locker, the virus row included.</summary>
    public override string AcceptLocker(AccountState account,NativeMission mission)=>NativeOnFootLocker.Xml("locker",NativeOnFootLocker.Locker(account));
    /// <summary>The reduced s18 (the reply would not fit one local call with the whole locker): the four lists with the mission item only.</summary>
    public override string AcceptLocker(NativeMission mission)=>
        $"<locker>\n\t<items />\n\t<components />\n\t<consumables />\n\t<datas>\n\t\t<item>\n\t\t\t<id>{VirusItem}</id>\n\t\t\t<missionId>{mission.MissionId}</missionId>\n"
        +$"\t\t\t<quantity>1</quantity>\n\t\t\t<value>{VirusValue}</value>\n\t\t</item>\n\t</datas>\n</locker>\n";
}

/// <summary>Mission_OnFoot_Sabotage_Power_MB (80071, category 65, "OF_MB_Sabotage_Power"): cut a settlement's power (take its power regulator). EVIDENCE offer
/// and accept (travel 3 [panel#2, Timeout#11, ProgressOnDistanceFromSettlement#7 t2], element Dropbox) and one official run 2026-10-31 that failed on
/// the commander's on-foot death: approach → find 4 [panel#3 Find (the travel record order), Timeout#11, PlayerDies#5 t2, CheckPlayerMicroResources#6 t3
/// [id, item, 1, true, true], RequestEncounter#9 t4 "ME_SabotagePower" (powerCoreName, powerCoreQuantity, mission type; fired with Choice 1 on each
/// listener switch, the state stays), PlayerCommittedCrime#20 t5 (never fired: three fines and two murders against the owner while it was listed left the state unchanged)];
/// the death fired t2 → the failure chain in its own states 0 [failed panel#4 with TIME_LEFT, "MissionFailed"#10, InstantProgress#0] → 1 [failed
/// panel#4], whose t0 later closed it (RPC87 h148 2, u70 3). The pickup, deliver tail and hand-in INFERRED from 80086 (POLICY states 5/6/7, indices 12,
/// 13, 14, 15, 8); PlayerCommittedCrime keeps the state (POLICY, as the assassination's).</summary>
internal class NativeOnFootSabotageFamily:NativeOnFootItemFamily
{
    public override string Key=>"OnFootSabotage";
    /// <summary>Illegal work against the settlement owner (owner rule 2026-11-10, <see cref="NativeOnFootSettlementFamily.IllegalWork"/>).</summary>
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_OnFoot_Sabotage_Power_MB";
    public override ulong TemplateId=>80071;
    public override uint Category=>65;
    public override string ShortName=>"OF_MB_Sabotage_Power";
    protected override string MissionType=>"MissionType_Sabotage_Power";
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>(200_000,206_000);
    protected override double MicroresourceShare=>100_000;
    protected override (string Symbol,string Kind)? Item=>("LargeCapacityPowerRegulator","GOODS");
    protected override (string Kind,byte[] Slots)? Element=>("Dropbox",[12]);
    protected override Graph Shape{get;}=new(3,2,11,null,7,4,3,9,5,null,6,5,12,13,14,6,15,0,7,8,4,10);
    protected override uint FailedState=>0;
    protected override uint FailedShownState=>1;
    protected override bool FailedPanelTimeLeft=>true;
    protected override (string Name,string Label) EncounterKind=>("ME_SabotagePower","powerCore");
    protected override (string Name,string Quantity) OverrideLabels=>("powerCoreName","powerCoreQuantity");
    /// <summary>EVIDENCE order: panel, Timeout, PlayerDies, the item check, RequestEncounter, PlayerCommittedCrime#20.</summary>
    protected override IEnumerable<NativeMissionObjectiveSpec> FindObjectives(Graph g)=>
    [
        new(Ship,g.FindPanel,0,Panel,Abandon,g.Find),new(Ship,g.Timeout,1,Timeout,Expire,g.Find,FailedState),new(Ship,g.Dies,2,Dies,Expire,g.Find,FailedState),
        new(Ship,g.Check,3,Check,Progress,g.Find,g.Deliver),new(Ship,g.Encounter!.Value,4,Encounter,Progress,g.Find),new(Ship,CrimeObjective,5,Crime,Progress,g.Find),
        ..(g.FailEvent is {} fail?[new NativeMissionObjectiveSpec(Ship,fail,6,Event,Expire,g.Find,FailedState)]:Array.Empty<NativeMissionObjectiveSpec>()),
    ];
    internal const ushort CrimeObjective=20;
    /// <summary>EVIDENCE PlayerCommittedCrime payload: [], [], false, [29,0,0,0,27,0,0,0,28,0,0], [], u32 max, false, false (the crime list is UNKNOWN).</summary>
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(spec.Class!=Crime)return base.Special(mission,spec);
        var w=new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Count(CrimeCodes.Length);
        foreach(var code in CrimeCodes)w.U8(code);
        return w.Count(0).U32(uint.MaxValue).Bool(false).Bool(false).ToBitField();
    }
    private static readonly byte[] CrimeCodes=[29,0,0,0,27,0,0,0,28,0,0];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),T(Kind.Time),
        T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Warning,"Mission_OnFootTip_SettlementAlarmAction"),
        T(Kind.Warning,"Mission_HostileShips_Warning"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Help,"Mission_OnFootHelp_SabotagePower"),T(Kind.Marker),T(Kind.TargetFaction),
        T(Kind.DeliverTo),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.TargetFaction),T(Kind.AssociateAlt),
    ];
    protected override string[] VariableKeys{get;}=["destinationSettlementName","destinationSettlementSystemName","startStationName","startSystemName","startStationSystemName",
        "DestinationSystemName","HandInSystemName","CommodityName","CommodityQuantity","pilotName2","minorFaction","PrimaryMissionType"];
}

/// <summary>
/// Mission_OnFoot_Salvage_MB (80083, category 51, "OF_MB_Salvage"): take an item from a crash site the client generates on a planet. One official run
/// (accepted 2026-10-31, never progressed, failed by its expiry; GROUND-MISSIONS-STATUS.md "80083 failure decode").
/// <para>EVIDENCE: offer and accept (state 6 [panel#1 POI, Timeout#8 t1]; GOTO_PLANET type 82 "&lt;system&gt;:&lt;seed&gt;:&lt;0|1&gt;", no settlement records, no
/// element); in the target system state 6 also lists ProgressOnDistanceFromPOI#10 t2 [mission id, float 500 m, u8 0 closer] and SpawnPOI#7 t3 [the
/// wreck scenario, the record-82 seed, u32 7, mission id, "", 0, false, false, overrides (salvageResourceName, salvageResourceQuantity, mission type; one-space
/// indent), true] (neither was fired). The expiry: the client fired the state-6 Timeout at its next login (8.8 h after the expiry) → RPC86 h148 0, b168 0,
/// no factions, state 0 [MissionFailedExternalPanelEntry#3 t0 (with TIME_LEFT), SendMissionObjectiveCompleteEvent#6 t1 "MissionFailed", InstantProgress#0 t2] →
/// (t2 at once) 1 [failed panel#3 t0] → (t0, 15 min later) RPC87 h148 2, u70 3, b168 0, CreditDelta 0 and no factions (unlike the settlement families'
/// close, which lists the giver).</para>
/// <para>POLICY (never captured): the approach (t2) moves to a find state 4 [panel#1, Timeout#8, PlayerDies#5 t2, CheckPlayerMicroResources#11 t3 (the item
/// held → deliver), SpawnPOI#7 t4]; SpawnPOI keeps the state (the client re-places the wreck, as the scan's); the deliver stage 3 keeps the mission expiry and
/// lists the item, as the sibling 80086 (panel#2, VisitStation#9); a death or the expiry in states 4 and 3 enters the same failure chain; the reputation
/// penalty is applied on the failing step (the capture holds no reputation read before it); the wreck scenario is the one captured for every offer; the
/// type-82 seed is per offer (1 on the offer and 0 on the panel as captured). The expiry sweep waits a week (the client drives the failure, as the courier).</para>
/// </summary>
internal class NativeOnFootSalvageFamily:NativeOnFootSettlementFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Search=6,Find=4,Deliver=3;
    internal const string DistancePoi="ProgressOnDistanceFromPOI",SpawnPoi="SpawnPOI",PoiScene="POIScenario_Watson_Wreckage_Satellite_01_Salvage_Easy";
    /// <summary>EVIDENCE: the approach distance (500 m closer) and the SpawnPOI third field.</summary>
    internal const float PoiMetres=500f;internal const uint PoiField=7;
    protected override uint AcceptState=>Search;
    /// <summary>EVIDENCE: the failure chain's states 0 → 1 (as the sabotage 80071).</summary>
    protected override uint FailedState=>0;
    protected override uint FailedShownState=>1;
    protected override bool FailedPanelTimeLeft=>true;
    /// <summary>EVIDENCE: b168 0 on the failure RPC86s and the close RPC87; the other states keep the settlement families' b168 1 (no 80083 sample).</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(mission.State!=FailedState&&mission.State!=FailedShownState,false);
    /// <summary>
    /// POLICY (as the scan): the client re-fires SpawnPOI on every listener switch with the key it holds; one sent with the key of the state it just left
    /// (6 or 4: the reply that changed the state was in flight) is still served and changes nothing (after a failure it re-sends the failure chain).
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>
        (keyState==Search&&transition==3||keyState==Find&&transition==4)&&mission.State is Find or Deliver or Left or HandIn or 0 or 1;
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.State!=mission.State)return; // a late SpawnPOI (AcceptsEarlierKey): nothing changes
        base.Progressed(mission,spec,now,listener,context);
    }
    /// <summary>EVIDENCE: the close RPC87 lists no faction.</summary>
    public override bool CloseListsPenalty=>false;
    /// <summary>
    /// The commander's crash-site jobs whose SpawnPOI is listed (the search and find states), as the scenario channel binds them to the site the client
    /// requests (<see cref="NativeScenarioFeeds.PoiMissions"/>, ItemEncounterScript POI salvage): the definition (<see cref="PoiScene"/>), the item, quantity 1
    /// and the mission type of the SpawnPOI overrides.
    /// </summary>
    internal static IReadOnlyList<NativeScenarioFeeds.PoiMission> PoiJobs(AccountState account)=>(account.NativeMissions?.Active??[])
        .Where(mission=>mission.ServerAssigned is null&&mission.State is Search or Find)
        .Select(mission=>(Mission:mission,Family:NativeMissionFamilies.Find(mission.Offer.Family) as NativeOnFootSalvageFamily))
        .Where(pair=>pair.Family?.Item is not null)
        .Select(pair=>new NativeScenarioFeeds.PoiMission(pair.Mission.MissionId,PoiScene,pair.Family!.Item!.Value.Symbol,1,pair.Family.MissionType,
            pair.Mission.Offer.DestinationSystem,pair.Mission.State))
        .Take(NativeScenarioFeeds.MaximumPoiMissions).ToArray();
    /// <summary>EVIDENCE: the client fires the expiry Timeout itself (at login, hours later); the sweep must not close the mission first.</summary>
    public override long SweepGraceSeconds=>7*24*3600;
    public override string Key=>"OnFootSalvage";
    public override string Template=>"Mission_OnFoot_Salvage_MB";
    public override ulong TemplateId=>80083;
    public override uint Category=>51;
    public override string ShortName=>"OF_MB_Salvage";
    protected override string MissionType=>"MissionType_Salvage";
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Rookie",2);
    protected override (int Low,int High) RewardRange=>(110_000,178_000);
    protected override double MicroresourceShare=>85_000;
    protected override long OfferSeconds=>22_000;
    protected override (string Symbol,string Kind)? Item=>("EncryptedMemoryChip","GOODS");
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,1,0,Panel,Abandon,Search),new(Ship,8,1,Timeout,Expire,Search,0),new(Ship,10,2,DistancePoi,Progress,Search,Find),new(Ship,7,3,SpawnPoi,Progress,Search),
        new(Ship,1,0,Panel,Abandon,Find),new(Ship,8,1,Timeout,Expire,Find,0),new(Ship,5,2,Dies,Expire,Find,0),new(Ship,11,3,Check,Progress,Find,Deliver),
        new(Ship,7,4,SpawnPoi,Progress,Find),
        new(Ship,2,0,Panel,Abandon,Deliver),new(Ship,8,1,Timeout,Expire,Deliver,0),new(GiverStation,9,2,Visit,TurnIn,Deliver),new(Ship,5,3,Dies,Expire,Deliver,0),
        new(Ship,12,4,DistancePoi,Progress,Deliver,Left),
        new(Ship,2,0,Panel,Abandon,Left),new(Ship,8,1,Timeout,Expire,Left,0),new(Ship,5,2,Dies,Expire,Left,0),new(Ship,13,3,Complete,Progress,Left),
        new(Ship,14,4,InstantProgress,Progress,Left,HandIn),
        new(Ship,2,0,Panel,Abandon,HandIn),new(Ship,8,1,Timeout,Expire,HandIn,0),new(GiverStation,9,2,Visit,TurnIn,HandIn),new(Ship,5,3,Dies,Expire,HandIn,0),
        ..FailureChain(3,6,0,0,1),
    ];
    /// <summary>
    /// POLICY (never captured; the 80086 settlement tail, docs/missions REMAINING-2026-11-21 section 3.2 step 4): leaving the crash site moves the deliver
    /// stage to <see cref="Left"/> [SendMissionObjectiveCompleteEvent "PlayerLeavesPOI" + InstantProgress, fired at once], which completes the POI script's
    /// leave objective (SettlementUtils.LeavePOIObjective waits for that report-29 name with this mission), then to the hand-in state <see cref="HandIn"/>.
    /// The hand-in stays possible in the deliver stage too (as before), so a leave the client never reports blocks nothing.
    /// </summary>
    internal const uint Left=7,HandIn=8;
    /// <summary>POLICY: the leave distance from the site (the POI scripts start at 500 m; the settlement leave is 3000 m).</summary>
    internal const float LeaveMetres=1000f;
    /// <summary>EVIDENCE: the crash-site objectives are listed only in the target system.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>base.Issued(mission,spec,now,listener)
        &&(spec.Class is not(DistancePoi or SpawnPoi)||NativeAssassinateFamily.ListenerSystem(listener) is {} system
            &&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask));
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class switch
    {
        // The approach (500 m closer, EVIDENCE) and the leave (farther, POLICY: the settlement payload's flag 1).
        DistancePoi=>new EdServerMissionBitWriter().U64(mission.MissionId).U32(BitConverter.SingleToUInt32Bits(spec.State==Deliver?LeaveMetres:PoiMetres))
            .U8(spec.State==Deliver?(byte)1:(byte)0).ToBitField(),
        SpawnPoi=>SpawnPayload(mission),
        Complete when spec.State==Left=>CompletePayload(ItemEncounterScript.PoiLeave),
        _=>null,
    };
    private EdServerMissionBitField SpawnPayload(NativeMission mission)
    {
        var item=Item!.Value;
        string[] overrides=[NativeOnFootItemFamily.ItemOverride("MicroResourceNameOverride","salvageResourceName",item.Symbol),
            NativeOnFootItemFamily.ItemOverride("MicroResourceQuantityOverride","salvageResourceQuantity","1"),MissionTypeOverride(MissionType)];
        var w=new EdServerMissionBitWriter().Text(PoiScene).U32((uint)mission.Offer.SettlementSite).U32(PoiField).U64(mission.MissionId).Text("").U32(0).Bool(false).Bool(false)
            .Count(overrides.Length);
        foreach(var text in overrides)w.Text(text);
        return w.Bool(true).ToBitField();
    }
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.System),T(Kind.Pound),T(Kind.Item),T(Kind.Time),T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Poi82),T(Kind.Rank),T(Kind.Marker),
        T(Kind.Object86,"1:$Mission_OnFootTip_Ship_Prominent;+ 2:Humanoid_RepairTool"),
    ];
    protected override Token[] PanelLayout{get;}=
        [T(Kind.Poi82),T(Kind.System),T(Kind.Pound),T(Kind.Options),T(Kind.Item),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),T(Kind.AssociateAlt)];
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","DestinationSystemName","CommodityName","CommodityQuantity"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state is Deliver or Left or HandIn?("Deliver",true,(byte)0):("POI",false,(byte)2);
    protected override bool Delivering(uint state)=>false;
    protected override bool ItemDeliverPanel=>true;
    public override bool TurnInReady(NativeMission mission)=>mission.State is Deliver or HandIn;
    /// <summary>POLICY: any destination system (a crash site needs no market there); the seed stands in SettlementSite; the target faction is not named.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var systems=context.Destinations.Where(value=>value.SystemName.Length is >0 and <=128).GroupBy(value=>value.System).Select(group=>group.First()).ToArray();
        if(systems.Length==0)yield break;
        // Both variants request the same scene. Avoid a second ambiguous job at a live wreck
        // when an alternative exists. Do not suppress an isolated board's only destination.
        if(systems.Length>1&&context.ActiveWrecks is {Count:>0} taken)
        {
            var free=systems.Where(value=>!taken.Contains(value.System&FactionIdentity.SystemMask)).ToArray();
            if(free.Length!=0)systems=free;
        }
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var target=systems[Draw((uint)systems.Length)];
        var (low,high)=RewardRange;var reward=low+Draw((uint)(high-low+1));
        var offer=new NativeMissionOffer
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,CombatRank=Math.Clamp(context.CombatRank,0,8),
            Options=
            [
                new(){Credits=reward,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=reward-MicroresourceShare,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=MinorCredits,Reputation=BoostedEffect,Influence=Effect,Boost=1},
            ],
            DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,SettlementSite=1+Draw(1u<<24),PilotSeeds=[0,0],
        };
        Microresource(Key,offer,Draw);
        yield return offer;
    }
}

/// <summary>
/// Mission_OnFoot_Salvage_BS_MB (80086, category 51, "OF_MB_Salvage_BS", MissionType_Salvage_BS): find an item in an ABANDONED settlement (no target faction
/// record; the giver grants the settlement's authorisation level 3). The first on-foot item job completed officially (2026-10-31: offer, accept on foot,
/// travel, approach, find among the settlement containers, pickup, leave, hand-in from the docked ship's board at the giver).
/// <para>EVIDENCE: accept → 6 [panel#8 Travel t0, Timeout#21 t1, ProgressOnDistanceFromSettlement#14 t2 2500 m closer (target system only); on the ship listener
/// only Timeout#13 t3 at time 0] → (the client fires t3 on boarding) 4 [panel#9 Travel, Timeout#21, #14 t2] → (approach) 3 [panel#6 Find (another record
/// order), Timeout#21, RequestEncounter#17 t2 "ME_SpawnSalvageItem" (salvageResourceName, salvageResourceQuantity and mission-type overrides, tab-indented;
/// fired on every listener switch with Choice 1, the state stays), PlayerDies#11 t3, on the on-foot listener only GrantAuthorisationLevel#0 t4 [bodysiteId,
/// float 2000, u8 3], CheckPlayerMicroResources#12 t5 [mission id, item, 1, true, true]] → (the pickup: the same millisecond as PUT updatebackpack with the
/// item's missionId) 11 [panel#7 Deliver (mission expiry, the item record, DELIVERTO), Timeout#21, PlayerDies#11 t2, ProgressOnDistanceFromSettlement#16 t3
/// 3000 m farther, SendMissionObjectiveCompleteEvent#23 t4 "MainObjectiveComplete"] → (left) 12 [panel#7, Timeout#21, PlayerDies#11, #20 t3
/// "PlayerLeavesSettlement", InstantProgress#2 t4] → (fired at once) 0 [panel#7, Timeout#21; giver station VisitStation#22 t2] → RPC87 h148 2, b168 1, the
/// giver alone (u8 1, effect type 1 = 3.3 at the giver system), credits = the chosen option. RPC84 element Container with slot byte 32; offer record 77
/// GRANT_AUTHORISATION_LEVEL "&lt;settlement&gt;+3".</para>
/// <para>REC (Economy.SettlementStates, 2026-11-21): the target is a placed settlement not owned by the giver that its document serves Offline or
/// Offline_Damaged_Human (the abandoned state follows the settlement's own bgs_state); none in range: no offer.</para>
/// <para>POLICY: "MainObjectiveComplete" keeps the
/// state (never fired); a death fails through the shared chain (states 1/2, failed panel #4, event #10, InstantProgress#2: no death was captured); option 1
/// 110000..125000 (the captured offers' range), option 2 = option 1 − 100000 (the accepted offer's share; another offer's was smaller), one item
/// (PersonalDocuments; another offer named a different item).</para>
/// </summary>
internal class NativeOnFootSalvageAbandonedFamily:NativeOnFootSettlementFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    /// <summary>An abandoned settlement: one served offline (Economy.SettlementStates).</summary>
    internal override bool TargetsOfflineSettlement=>true;
    internal const uint Accepted=6,Travel=4,Find=3,Deliver=11,Left=12,HandIn=0;
    protected override uint AcceptState=>Accepted;
    internal const string EncounterName="ME_SpawnSalvageItem";
    public override IReadOnlyList<string> Encounters=>[EncounterName];
    public override string Key=>"OnFootSalvageAbandoned";
    public override string Template=>"Mission_OnFoot_Salvage_BS_MB";
    public override ulong TemplateId=>80086;
    public override uint Category=>51;
    public override string ShortName=>"OF_MB_Salvage_BS";
    protected override string MissionType=>"MissionType_Salvage_BS";
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Soldier",3);
    protected override (int Low,int High) RewardRange=>(110_000,125_000);
    protected override double MicroresourceShare=>100_000;
    protected override long OfferSeconds=>22_000;
    protected override (string Symbol,string Kind)? Item=>("PersonalDocuments","GOODS");
    protected override (string Kind,byte[] Slots)? Element=>("Container",[32]);
    protected override bool ItemDeliverPanel=>true;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,8,0,Panel,Abandon,Accepted),new(Ship,21,1,Timeout,Expire,Accepted,Failed),new(Ship,14,2,Distance,Progress,Accepted,Find),new(Ship,13,3,Timeout,Progress,Accepted,Travel),
        new(Ship,9,0,Panel,Abandon,Travel),new(Ship,21,1,Timeout,Expire,Travel,Failed),new(Ship,14,2,Distance,Progress,Travel,Find),
        new(Ship,6,0,Panel,Abandon,Find),new(Ship,21,1,Timeout,Expire,Find,Failed),new(Ship,17,2,Encounter,Progress,Find),new(Ship,11,3,Dies,Expire,Find,Failed),
        new(Ship,0,4,Grant,Progress,Find),new(Ship,12,5,Check,Progress,Find,Deliver),
        new(Ship,7,0,Panel,Abandon,Deliver),new(Ship,21,1,Timeout,Expire,Deliver,Failed),new(Ship,11,2,Dies,Expire,Deliver,Failed),new(Ship,16,3,Distance,Progress,Deliver,Left),
        new(Ship,23,4,Complete,Progress,Deliver),
        new(Ship,7,0,Panel,Abandon,Left),new(Ship,21,1,Timeout,Expire,Left,Failed),new(Ship,11,2,Dies,Expire,Left,Failed),new(Ship,20,3,Complete,Progress,Left),
        new(Ship,2,4,InstantProgress,Progress,Left,HandIn),
        new(Ship,7,0,Panel,Abandon,HandIn),new(Ship,21,1,Timeout,Expire,HandIn,Failed),new(GiverStation,22,2,Visit,TurnIn,HandIn),
        ..FailureChain(4,10,2),
    ];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Authorisation77),
        T(Kind.Time),T(Kind.Rank),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),
        T(Kind.Tip,"Mission_OnFootTip_UtilitySuit"),T(Kind.Help,"Mission_OnFootHelp_SalvageBodysite"),T(Kind.Marker),T(Kind.Warning,"Mission_OnFootTip_Scavengers"),
        T(Kind.Object86,"1:$Mission_OnFootTip_Ship_Prominent;+ 2:Humanoid_RepairTool"),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),
    ];
    /// <summary>EVIDENCE: the find panel moves TIME_LEFT to after the item.</summary>
    private static readonly Token[] FindLayout=
    [
        T(Kind.Options),T(Kind.Item),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),
    ];
    protected override Token[] PanelLayoutOf(uint state)=>state==Find?FindLayout:PanelLayout;
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","HandInSystemName","startStationName","startSystemName","startStationSystemName",
        "destinationSettlementName","destinationSettlementSystemName","DestinationSystemName"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch
        {Find=>("Find",false,2),Deliver or Left or HandIn=>("Deliver",true,0),_=>("Travel",false,2)};
    protected override bool Delivering(uint state)=>false;
    public override bool TurnInReady(NativeMission mission)=>mission.State==HandIn;
    protected override bool ShipOnly(NativeMissionObjectiveSpec spec)=>spec is {Class:Timeout,Index:13};
    protected override bool HumanoidOnly(NativeMissionObjectiveSpec spec)=>spec.Class==Grant;
    /// <summary>EVIDENCE: the authorisation level and its radius (float metres) the GrantAuthorisationLevel names.</summary>
    internal const float AuthorisationMetres=2000f;internal const byte AuthorisationLevel=3;
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            Timeout when spec.Index==13=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
            Distance=>DistancePayload(offer,spec.State==Deliver?LeaveMetres:ApproachMetres,spec.State==Deliver),
            Encounter when Item is {} item=>EncounterPayload(offer,EncounterName,
                [NativeOnFootItemFamily.ItemOverride("MicroResourceNameOverride","salvageResourceName",item.Symbol,"\t"),
                 NativeOnFootItemFamily.ItemOverride("MicroResourceQuantityOverride","salvageResourceQuantity","1","\t"),MissionTypeOverride(MissionType,"\t")],0),
            Grant=>new EdServerMissionBitWriter().U64(offer.SettlementSite).U32(BitConverter.SingleToUInt32Bits(AuthorisationMetres)).U8(AuthorisationLevel).ToBitField(),
            Complete when spec.State==Deliver=>CompletePayload(NativeOnFootItemFamily.MainObjectiveComplete),
            Complete when spec.State==Left=>CompletePayload(NativeOnFootItemFamily.LeavesSettlement),
            _=>null,
        };
    }
}
