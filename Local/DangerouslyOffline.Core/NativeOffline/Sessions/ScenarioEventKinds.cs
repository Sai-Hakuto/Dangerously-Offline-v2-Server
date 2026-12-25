using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The numbers of the scenario script events (RPC150 <c>Kind</c>) of the served client 4.5 (337337, 337574, 337764): the only place that knows them
/// (docs/v2/GROUND-MISSIONS-4-5.md). EVIDENCE (event name tables and dispatchers of 334925, 337337 and 337764): 4.5 inserted 106 OverrideAIPiracySurrenderChance and
/// 107 ClearAIPiracySurrenderChanceOverride, so 0 to 105 are the same on both clients and 334925's 106 to 149 are 4.5's 108 to 151, with the same bodies.
/// The game carries out a wrong number without an error.
/// <para>Our code sends the constants below. A recording is converted once, when it is loaded (<see cref="FromRecording"/>); from there on every number in the process
/// is a 4.5 number and nothing is converted when it is sent. EVIDENCE comments elsewhere name the numbers of the recorded client 334925.</para>
/// <para>Not event numbers, never converted: the client's report states (RPC138, 0 to 51, the same on both clients), which also stand in an event
/// generator's (k9, k10) Bytes key 10 and payload type.</para>
/// </summary>
internal static class ScenarioEventKinds
{
    // The game's own names, 106 and up. Lower numbers did not move and stay literal in the scripts.
    internal const byte AddRelevantMissionID=110,RemoveRelevantMissionID=111,RequestEnableHumanoidMarkerType=115,ReleaseEnableHumanoidMarkerTypeRequest=116,
        HumanoidAIAddCrimeScanExclusion=119,HumanoidAIDisableAllPopulators=126,HumanoidAIInformWhenInitialSpawnComplete=132,
        HumanoidAIRemoveHumanoid=134,HumanoidAIRemoveCrimeScanExclusion=135,
        HumanoidAISmartDespawn=147,HumanoidAISpawn=148,ClearEncounterMissionGivers=151;

    /// <summary>The optional root member of a recorded file: the client build it was recorded on. Absent = 334925 (every file made before the member existed).</summary>
    internal const string BuildMember="clientBuild";
    internal const int RecordedBuild=334925;
    private const byte FirstMoved=106,Inserted=2,LastRecorded=149,Last=ClearEncounterMissionGivers;
    /// <summary>ExecuteActionOnNearestObjects names the event to carry out in Bytes key 27 (EVIDENCE: its builder reads the event name table).</summary>
    private const byte ExecuteActionOnNearestObjects=75,ExecutedActionKey=27;

    /// <summary>The build a recorded file names; an unknown or malformed one is refused, because its numbers could not be trusted.</summary>
    internal static int BuildOf(JsonElement root)
    {
        if(!root.TryGetProperty(BuildMember,out var member))return RecordedBuild;
        return member.ValueKind==JsonValueKind.Number&&member.TryGetInt32(out var build)&&build is RecordedBuild or 337337 or 337574 or 337764
            ?build:throw new InvalidDataException("The recorded file names an unknown client build.");
    }

    /// <summary>A recorded event with the 4.5 numbers. Call it once per event, after any check against the recorded bytes.</summary>
    internal static ScenarioEventTemplate FromRecording(ScenarioEventTemplate recorded,int build)
    {
        var bag=recorded.Kind!=ExecuteActionOnNearestObjects?recorded.Bag
            :recorded.Bag with{Bytes=recorded.Bag.Bytes.Select(x=>x.Key==ExecutedActionKey?(x.Key,Current(x.Value,build)):x).ToArray()};
        return recorded with{Kind=Current(recorded.Kind,build),Bag=bag};
    }

    private static byte Current(byte kind,int build)=>build==RecordedBuild
        ?kind<FirstMoved?kind:kind<=LastRecorded?(byte)(kind+Inserted):throw Unknown(kind,build)
        :kind<=Last?kind:throw Unknown(kind,build);
    private static InvalidDataException Unknown(byte kind,int build)=>new($"Client {build} has no scenario event {kind}.");
}
