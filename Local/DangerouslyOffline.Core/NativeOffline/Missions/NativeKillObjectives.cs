using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The kill objectives of client 4.5. PROVEN (parameter readers of 334925, 337337 and 337764): PlayerAssassinatesShip and PlayerKillsFactionShip read one more
/// bool at the end. The families write the 334925 layout; this adds the bit for a 4.5 commander, whatever the family.
/// <para>PROVEN (337337 and 337764): each payload is its own bit field and a read past its end gives 0, so a payload without the bit meant false and moved nothing.</para>
/// <para>PROVEN, the bit set: while the objective is active, the client sets the penalty of eight crimes of the commander against the objective's own target to
/// zero (assault, murder, interdiction, shuttleDestruction, onFoot_murder, onFoot_murderCommander, onFoot_assault, onFoot_recklessEndangerment). It
/// then sends no crime2/commit for them. The kill report is another subscription with the same target test, so the mission still counts the kill.</para>
/// <para>POLICY: true only where the family says so (<see cref="NativeMissionFamily.ExcusesTargetCrimes"/>). The on-foot massacre stays false although its kills
/// are legal: its objective names no system, so the client would excuse them everywhere, and the server learns the job's settlement from those very
/// commits (<see cref="NativeMissionServices.NoteKillSite"/>). Illegal work stays false: its reputation loss comes from the commit. So do all ship families: the
/// server excuses no ship crime.</para>
/// </summary>
internal static class NativeKillObjectives
{
    internal const string Assassinates="PlayerAssassinatesShip",KillsFaction="PlayerKillsFactionShip";
    internal static EdServerMissionBitField For45(NativeMissionFamily family,NativeMission mission,NativeMissionObjectiveSpec spec,EdServerMissionBitField data)
    {
        if(spec.Class is not(Assassinates or KillsFaction))return data;
        var writer=new EdServerMissionBitWriter();var bytes=data.Span;
        for(var at=0;at<data.BitLength;at+=8)writer.Put(bytes[at/8],Math.Min(8,data.BitLength-at));
        return writer.Bool(spec.Class==Assassinates&&family.ExcusesTargetCrimes(mission)).ToBitField();
    }
}
