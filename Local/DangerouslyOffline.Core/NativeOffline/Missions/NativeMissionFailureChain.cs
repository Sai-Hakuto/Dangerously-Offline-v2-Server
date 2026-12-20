using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The shared failure chain of every family whose graph fails a mission through a client objective (<see cref="NativeMissionTransition.Fail"/>).
/// OWNER DECISION (2026-11-22, smuggle scan on TEST): a failed mission must not vanish; it stays in the mission list marked as failed, as an expired
/// courier does, until the commander discards it.
/// <para>EVIDENCE for the shape: the captured courier expiry (official 2026-10-28; <see cref="NativeCourierFamily"/>): the penalty applies on the failing
/// objective, the reply is an RPC86 (h148 0) listing the failure objectives [InstantProgress t0 → shown, MissionFailedExternalPanelEntry t2], then the
/// shown state lists the failed panel alone, whose t0 closes the mission with the RPC87 of <see cref="NativeMissionTransition.Close"/> (h148 2, u70 3,
/// no factions, no credits). EVIDENCE that the client writes the journal MissionFailed only for such a chain: every MissionFailed of the TEST journal
/// uploads (7 of 7, 2026-11-09..22) comes from a family with a failure chain (courier expiry, on-foot failure chains); a direct RPC87 failure (the
/// smuggle scan, 2026-11-22 19:45:55 UTC) wrote none and the mission vanished.</para>
/// <para>POLICY: the chain uses its own states (<see cref="Failed"/>, <see cref="Shown"/>) and objective indexes past the family's own, so it never
/// collides with a family graph; the courier's captured failure inbox objective is not served (the giver's mail, <see cref="NativeMissionFailureMail"/>,
/// replaces it, so the commander gets one message, not two). The panel names the template's own "_FailedPanel_description" key (present for every
/// template with a failure set in the client localisation, e.g. mission_smuggle_anarchy_failedpanel_description = Mission_MissionFailed).</para>
/// </summary>
internal static class NativeMissionFailureChain
{
    /// <summary>The failed state (penalty applied, the failure objectives listed) and the shown state (the failed panel alone). Above every family state.</summary>
    internal const uint Failed=120,Shown=121;
    internal const string InstantProgress="InstantProgress",FailedPanel="MissionFailedExternalPanelEntry";

    /// <summary>Whether the family fails a mission through a client objective (the chain then replaces the direct RPC87).</summary>
    internal static bool Applies(NativeMissionFamily family)=>family.Objectives.Any(spec=>spec.Action==NativeMissionTransition.Fail);
    /// <summary>Whether the mission is in the chain (its failure penalty was applied).</summary>
    internal static bool In(NativeMission mission)=>mission.State is Failed or Shown;
    /// <summary>Whether the spec is one of the chain's objectives (never a family's own).</summary>
    internal static bool Owns(NativeMissionObjectiveSpec spec)=>spec.State is Failed or Shown;
    /// <summary>Whether a held mission has failed (its family's failure chain: this one or the family's own). A failed mission stays in the ledger until the
    /// commander discards it, so the routes that act on running missions (cargo depot, cargo bridge, kill counts, spawn targets) skip it.</summary>
    internal static bool Done(NativeMission mission)=>NativeMissionFamilies.Find(mission.Offer.Family)?.PenaltyApplied(mission)==true;

    /// <summary>The chain objectives for a family graph: indexes after the family's highest index, the courier's transition numbers.</summary>
    internal static IReadOnlyList<NativeMissionObjectiveSpec> Specs(IReadOnlyList<NativeMissionObjectiveSpec> objectives)
    {
        var top=objectives.Count==0?0:objectives.Max(spec=>(int)spec.Index);
        var instant=(ushort)Math.Min(ushort.MaxValue-1,top+1);var panel=(ushort)(instant+1);
        return
        [
            new(NativeMissionListener.Ship,instant,0,InstantProgress,NativeMissionTransition.Progress,Failed,Shown),
            new(NativeMissionListener.Ship,panel,2,FailedPanel,NativeMissionTransition.Progress,Failed),
            new(NativeMissionListener.Ship,panel,0,FailedPanel,NativeMissionTransition.Close,Shown),
        ];
    }

    /// <summary>The chain payloads: InstantProgress empty; the failed panel in the captured courier layout (name, failed description, mission id,
    /// the giver as associate, category, "").</summary>
    internal static EdServerMissionBitField Payload(NativeMissionFamily family,NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(spec.Class==InstantProgress)return new EdServerMissionBitWriter().ToBitField();
        var offer=mission.Offer;var template=family.TemplateFor(offer);
        return new EdServerMissionBitWriter().Text(template+"_name").Text(template+"_FailedPanel_description").U64(mission.MissionId)
            .Params([new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1)]).U64(family.CategoryOf(offer)).Text("").ToBitField();
    }
}
