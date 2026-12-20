using System.Collections.Frozen;
using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>The listener kinds a mission objective is served to (the RPC84/RPC86/RPC90 listener name's prefix).</summary>
internal enum NativeObjectiveListenerKind{Ship,OnFoot,Srv,Station,Other}

/// <summary>
/// The safety layer of every objective the server sends (RPC84 accept, RPC86 progress, RPC90 record map): each objective class is checked against the
/// classes known for that listener kind before it is written. An objective outside the known set is left out and logged (missions / reply.unsafe-dropped)
/// instead of being sent; the rest of the reply is served. On foot covers the station concourse, the fleet carrier and a settlement alike: the client names
/// one listener there, "localplayer_humanoid:…".
/// <para>EVIDENCE (<see cref="Official"/>): every objective of the official captures, scanned 2026-11-20 (61 captures with mission traffic under
/// tools/re/capture-out; RPC84, RPC86 and RPC90 server replies; classes by the listener of their key).</para>
/// <para>NEEDS CAPTURE (<see cref="NeedsCapture"/>): classes our families serve on a kind where no official sample shows them. They stay allowed, so the
/// guard hides no data the server sends today, and they are listed so a capture can confirm or deny them. MissionOnFootArrivalTests keeps this list
/// exact (every family's class on every kind is official, needs capture or denied; no stale entry).</para>
/// <para>DENIED (<see cref="Denied"/>, crash evidence): <c>PlayerArrivedInSystem2</c> on foot and in the SRV. TEST 2026-11-20 (server 911de2c2): three
/// client crashes to the desktop 3 to 9 s after a disembark (two station concourses, one fleet carrier), each right after the humanoid RPC90 carrying an
/// accepted passenger mission's ship graph with #41; the owner abandoned the mission and the next disembark did not crash. Officially #41/#60 is on
/// "localplayer_ship:" only (100+ samples).</para>
/// </summary>
internal static class NativeMissionObjectiveGuard
{
    internal const string Arrived="PlayerArrivedInSystem2";
    /// <summary>Official classes per listener kind (EVIDENCE: the capture scan of 2026-11-20).</summary>
    internal static readonly FrozenDictionary<NativeObjectiveListenerKind,FrozenSet<string>> Official=new Dictionary<NativeObjectiveListenerKind,FrozenSet<string>>
    {
        [NativeObjectiveListenerKind.Ship]=Set("AcquireBodyData","CalculateTimeToMarket","CheckPlayerCargo","CheckPlayerMicroResources","InboxMessage","InstantProgress",
            "MissionBackpackItemsOnDisembark","MissionExternalPanelEntry","MissionFailedExternalPanelEntry","MissionGiverConversation","NavBeaconInterrogated",
            "ObjectiveCompleteVoiceNotification",Arrived,"PlayerAssassinatesShip","PlayerCommittedCrime","PlayerDies","PlayerEventOverride",
            "PlayerFailsToAssassinateShip","PlayerKillsFactionShip","PlayerReceiveDamageThreshold","PlayerScanned","ProgressOnDistanceFromPOI",
            "ProgressOnDistanceFromSettlement","ProgressOnEventRecieved","RequestEncounter","SendMissionObjectiveCompleteEvent","SpawnPOI","Timeout",
            "TouristBeaconInterrogated","TrafficOverride"),
        [NativeObjectiveListenerKind.OnFoot]=Set("CalculateTimeToMarket","CheckPlayerMicroResources","GrantAuthorisationLevel","InboxMessage","InstantProgress",
            "MissionExternalPanelEntry","MissionFailedExternalPanelEntry","MissionGiverConversation","PlayerAssassinatesShip","PlayerCommittedCrime","PlayerDies",
            "PlayerFailsToAssassinateShip","PlayerFleesHumanoid","PlayerKillsFactionShip","ProgressOnDistanceFromPOI","ProgressOnDistanceFromSettlement",
            "ProgressOnEventRecieved","RequestEncounter","SendMissionObjectiveCompleteEvent","SpawnPOI","Timeout","TriggerMessageLog"),
        [NativeObjectiveListenerKind.Srv]=Set("CheckPlayerCargo","InboxMessage","MissionExternalPanelEntry","MissionGiverConversation","ObjectiveCompleteVoiceNotification",
            "PlayerDies","PlayerKillsFactionShip","ProgressAfterDelay","ProgressOnEventRecieved","SpawnPOI","Timeout"),
        [NativeObjectiveListenerKind.Station]=Set("VisitStation"),
        [NativeObjectiveListenerKind.Other]=Set(),
    }.ToFrozenDictionary();
    /// <summary>NEEDS CAPTURE: classes served on a kind without an official sample there (allowed; see the class summary).</summary>
    internal static readonly FrozenDictionary<NativeObjectiveListenerKind,FrozenSet<string>> NeedsCapture=new Dictionary<NativeObjectiveListenerKind,FrozenSet<string>>
    {
        [NativeObjectiveListenerKind.Ship]=Set("GrantAuthorisationLevel","PlayerFleesHumanoid","ProgressAfterDelay","TriggerMessageLog"),
        [NativeObjectiveListenerKind.OnFoot]=Set("AcquireBodyData","CheckPlayerCargo","MissionBackpackItemsOnDisembark","NavBeaconInterrogated","ObjectiveCompleteVoiceNotification",
            "PlayerEventOverride","PlayerReceiveDamageThreshold","PlayerScanned","ProgressAfterDelay","TouristBeaconInterrogated","TrafficOverride"),
        [NativeObjectiveListenerKind.Srv]=Set("AcquireBodyData","CalculateTimeToMarket","CheckPlayerMicroResources","GrantAuthorisationLevel","InstantProgress",
            "MissionBackpackItemsOnDisembark","MissionFailedExternalPanelEntry","NavBeaconInterrogated","PlayerAssassinatesShip","PlayerCommittedCrime",
            "PlayerEventOverride","PlayerFailsToAssassinateShip","PlayerFleesHumanoid","PlayerReceiveDamageThreshold","PlayerScanned","ProgressOnDistanceFromPOI",
            "ProgressOnDistanceFromSettlement","RequestEncounter","SendMissionObjectiveCompleteEvent","TouristBeaconInterrogated","TrafficOverride","TriggerMessageLog"),
        [NativeObjectiveListenerKind.Station]=Set(),
        [NativeObjectiveListenerKind.Other]=Set(),
    }.ToFrozenDictionary();
    /// <summary>DENIED with crash evidence (see the class summary); never served on that kind, whatever the family or switches.</summary>
    internal static readonly FrozenDictionary<NativeObjectiveListenerKind,FrozenSet<string>> Denied=new Dictionary<NativeObjectiveListenerKind,FrozenSet<string>>
    {
        [NativeObjectiveListenerKind.Ship]=Set(),
        [NativeObjectiveListenerKind.OnFoot]=Set(Arrived),
        [NativeObjectiveListenerKind.Srv]=Set(Arrived),
        [NativeObjectiveListenerKind.Station]=Set(),
        [NativeObjectiveListenerKind.Other]=Set(),
    }.ToFrozenDictionary();

    private static FrozenSet<string> Set(params string[] values)=>values.ToFrozenSet(StringComparer.Ordinal);

    internal static NativeObjectiveListenerKind KindOf(string listener)=>
        listener.StartsWith("localplayer_ship:",StringComparison.Ordinal)?NativeObjectiveListenerKind.Ship
        :listener.StartsWith("localplayer_humanoid:",StringComparison.Ordinal)?NativeObjectiveListenerKind.OnFoot
        :listener.StartsWith("localplayer_vehicle:",StringComparison.Ordinal)?NativeObjectiveListenerKind.Srv
        :listener.StartsWith("station:",StringComparison.Ordinal)?NativeObjectiveListenerKind.Station
        :NativeObjectiveListenerKind.Other;

    /// <summary>Whether an objective of <paramref name="objectiveClass"/> may be sent to <paramref name="listener"/>: not denied there, and official or
    /// needing a capture there.</summary>
    internal static bool Allowed(string objectiveClass,string listener)
    {
        var kind=KindOf(listener);
        return !Denied[kind].Contains(objectiveClass)&&(Official[kind].Contains(objectiveClass)||NeedsCapture[kind].Contains(objectiveClass));
    }

    // One warning per mission, class and listener kind (bounded, so a disembark loop does not flood the log).
    private const int MaximumReported=4096;
    private static readonly HashSet<(ulong,string,NativeObjectiveListenerKind)> reported=[];
    private static readonly Lock gate=new();

    /// <summary>Logs an objective the guard left out of a reply (missions / reply.unsafe-dropped). Never throws.</summary>
    internal static void Dropped(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)
    {
        var kind=KindOf(listener);
        lock(gate)
        {
            if(reported.Count>=MaximumReported)reported.Clear();
            if(!reported.Add((mission.MissionId,spec.Class,kind)))return;
        }
        var denied=Denied[kind].Contains(spec.Class);
        // The log must never fail the reply it guards (this runs inside the mission call's transaction).
        try{DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(denied?"info":"warning","missions","reply.unsafe-dropped",
            denied?"A mission objective known to crash the client on this listener kind was left out of the reply."
                :"A mission objective of a class not known for this listener kind was left out of the reply.",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["state"]=mission.State.ToString(CultureInfo.InvariantCulture),["class"]=spec.Class,["index"]=spec.Index.ToString(CultureInfo.InvariantCulture),
                ["listenerKind"]=kind.ToString(),["reason"]=denied?"denied":"unknown"});}
        catch(Exception error)when(error is not OutOfMemoryException){}
    }
}
