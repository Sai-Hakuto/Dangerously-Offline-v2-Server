using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The colony steward (owner request 2026-11-17, docs/COLONISATION-SECONDARY-TEST-MATRIX.md 12.4.3; TEST only, EDO_COLONISATION_STEWARD): a server-assigned
/// mission per finished colony Odyssey settlement of the commander that carries the settlement's access grant, so he has full access to his own
/// settlement's buildings while it lives. Never offered on a board, never handed in, never abandoned or expired (<see cref="NativeServerMissions"/>).
/// <para>EVIDENCE: the only known server-side access grant is the objective <c>GrantAuthorisationLevel</c> [bodysiteId u64, radius float metres, level u8]
/// that the official 80086 run sent on the on-foot listener (2000 m, level 3; <see cref="NativeOnFootSalvageAbandonedFamily"/>).</para>
/// <para>UNKNOWN (never native-tested): whether the client honours that objective on the donation template (79935, the template every server-assigned
/// mission uses); whether level 3 is the top level; whether 2000 m covers a large settlement. The objective index 3 is unused by the donation template;
/// what the client does with the index is UNKNOWN too. POLICY: radius <see cref="Radius"/> (the captured 2000 m doubled, so a large settlement's
/// outer buildings are inside), level 3 (the only captured level).</para>
/// </summary>
internal sealed class NativeColonyStewardFamily:NativeDonationFamily
{
    internal const float Radius=4000f;internal const byte Level=NativeOnFootSalvageAbandonedFamily.AuthorisationLevel;
    public override string Key=>"ColonySteward";
    /// <summary>Never against anything: it generates no offer (server-assigned only).</summary>
    public override bool MayTargetOwnColony=>false;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.GiverStation,1,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,2,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,3,3,NativeOnFootSettlementFamily.Grant,NativeMissionTransition.Progress),
    ];
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];
    /// <summary>EVIDENCE (80086): the grant is issued on the on-foot listener only.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        spec.Class!=NativeOnFootSettlementFamily.Grant||listener.StartsWith("localplayer_humanoid:",StringComparison.Ordinal);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class==NativeOnFootSettlementFamily.Grant
        ?new EdServerMissionBitWriter().U64(mission.Offer.SettlementSite).U32(BitConverter.SingleToUInt32Bits(Radius)).U8(Level).ToBitField()
        :base.Objective(mission,spec);
}
