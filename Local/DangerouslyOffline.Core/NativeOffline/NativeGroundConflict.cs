namespace DangerouslyOffline.Core;

/// <summary>
/// On-foot (ground) conflict-zone bonds: the value of a humanoid kill reported with warzone=1 (PUT npc/kill?...&amp;prototype&amp;rank&amp;factionId
/// &amp;warzone=1&amp;vesselType=humanoid). Shapes, evidence and gaps: testing_tools/living-world/backend/GROUND-CONFLICT-ZONES.md.
/// <para>EVIDENCE (one official ground conflict zone, client 334925, 2026-10-31; 31 kills, each followed by GET voucher/list): every kill raised
/// the awarding faction's bond row by a fixed amount per (prototype, rank) and its qty by 1 (space bonds: +2). Repeated kills of the same
/// (prototype, rank) always added the same amount: AssaultSuitAI_Class1 5500 (rank 0, 7 kills) / 10500 (rank 1, 8 kills),
/// LightAssaultSuitAI_Class1 5335 / 10335, CloseSuitAI_Class1 5410 / 10410, RangedSuitAI_Class1 5746 (rank 0), HeavySuitAI_Class1 5911 (rank 0).
/// The journal FactionKillBond amounts (1,896-3,189) are the client's own figures and are not what the server credits (the redeemed total
/// was the voucher row, 399,633).</para>
/// <para>INFERENCE: rank adds 5000 per step (only ranks 0 and 1 were seen; every captured rank-1 value is the rank-0 value + 5000).
/// POLICY: a prototype outside the table (other suit classes, other AI) is valued as AssaultSuitAI_Class1.</para>
/// </summary>
internal static class NativeGroundConflict
{
    internal const long RankStep=5000;
    private const long DefaultBase=5500;
    private static readonly IReadOnlyDictionary<string,long> Base=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase)
    {
        ["AssaultSuitAI_Class1"]=5500,["LightAssaultSuitAI_Class1"]=5335,["CloseSuitAI_Class1"]=5410,
        ["RangedSuitAI_Class1"]=5746,["HeavySuitAI_Class1"]=5911,
    };

    /// <summary>POLICY (owner 2026-11-28: "pay about three times more for kills"): every on-foot zone kill bond is the captured value
    /// (<see cref="Captured"/>) times this scale. Objective and victory bonds are unchanged.</summary>
    internal const long KillBondScale=3;
    /// <summary>The official value of one on-foot conflict-zone kill (EVIDENCE table above; rank clamped to the request bound 0..8).</summary>
    internal static long Captured(string prototype,int rank)=>Base.GetValueOrDefault(prototype,DefaultBase)+RankStep*Math.Clamp(rank,0,8);
    /// <summary>The bond credited for one on-foot conflict-zone kill: <see cref="Captured"/> x <see cref="KillBondScale"/>.</summary>
    internal static long Bond(string prototype,int rank)=>KillBondScale*Captured(prototype,rank);

    /// <summary>EVIDENCE: an on-foot bond adds 1 to the row's qty, a ship bond 2, a bounty 1.</summary>
    internal static int Quantity(bool warzone,bool humanoid)=>warzone&&!humanoid?2:1;
}
