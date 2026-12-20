namespace DangerouslyOffline.Core;

/// <summary>
/// The required-rank tier of a mission offer: the n in "g+$MissionUtil_&lt;Ladder&gt;_Rank_&lt;Name&gt;;+n" (types 13 combat, 14 trade, 15 exploration).
/// <para>EVIDENCE (official boards of 2026-11-07, 520 unique offers, the commander at combat 3, trade 9, exploration 4): every space offer except
/// HackMegaship carries exactly one such param. Combat and exploration tiers span 0..8 independently of the commander's rank, and the reward rises
/// with the tier (e.g. Massacre_Conflict 79989: tier 0 about 10 kills / 0.5M, tier 7 80 kills / 20M). Trade tiers stay at or below the commander's
/// trade rank (5..8 at trade 9; 375/375 in the older corpus). A combat-3 commander accepted official offers at combat tier 4 (80001, four times)
/// and 6 (80002), so a tier above the commander's rank does not block the accept (RPC83 sent, RPC84 served).</para>
/// <para>The client shows the skull when the first type 13..17 param has n &gt; 6 (client code, <c>0x20D0920</c>; not yet seen on screen).</para>
/// <para>INFERRED distribution, POLICY sampling: the tier is a weighted draw from the pooled official histogram of its ladder. Families draw it from
/// a value they already draw (no extra RNG draw), so seeded boards keep their draw sequence.</para>
/// </summary>
internal static class NativeMissionDifficulty
{
    /// <summary>Pooled combat tiers 0..8 of 110 unique official space offers (79936, 79941, 79950, 79989, 79990, 79992, 79996, 80002, 80105,
    /// 80116..80121, 80124, 80127). Tier 8 appears only on the wing-Elite templates 79953 and 80123, which are fixed at 8.</summary>
    internal static readonly int[] CombatWeights=[26,12,8,17,12,10,14,11,0];
    /// <summary>Pooled exploration tiers 0..8 of 114 unique official offers (80093, 80097, 80098, 80113, 80130).</summary>
    internal static readonly int[] ExplorationWeights=[10,9,22,12,17,12,9,14,9];
    /// <summary>Trade: how far below min(8, commander trade rank) the tier sits, offsets 0..3, from 98 unique official non-passenger trade offers at
    /// trade rank 9 (tiers 8/7/6/5 = 61/11/11/15). Passenger display danger is a separate owner POLICY (<see cref="NativePassengerFamily.DangerLevel"/>).</summary>
    internal static readonly int[] TradeOffsetWeights=[61,11,11,15];
    /// <summary>The first tier whose cumulative weight exceeds draw mod the total weight.</summary>
    internal static int Pick(int[] weights,uint draw)
    {
        var total=0;foreach(var weight in weights)total+=weight;
        var pick=(int)(draw%(uint)total);
        for(var i=0;i<weights.Length;i++){if(pick<weights[i])return i;pick-=weights[i];}
        return weights.Length-1;
    }
    internal static int CombatTier(uint draw)=>Pick(CombatWeights,draw);
    internal static int ExplorationTier(uint draw)=>Pick(ExplorationWeights,draw);
    /// <summary>The trade tier for an offer: min(8, commander rank) minus a weighted offset, never below 0; derived from the offer hash (no RNG draw).
    /// INFERRED below trade rank 9: no official board of a lower-ranked trader is captured.</summary>
    internal static int TradeTier(int commanderRank,uint hash)=>Math.Max(0,Math.Clamp(commanderRank,0,8)-Pick(TradeOffsetWeights,hash>>7));
    /// <summary>EVIDENCE from tier 5 up: solo Assassinate 79936 offers carry the extra type 10 "+b" combat-rank param at tiers 5..7 (6/6 unique offers on
    /// the 2026-11-07 boards) and never at 0..3 (0/14); 79950 carries it at 4..7 (11/11) and not at 0..3, 79941 never (0/7, tiers 1..4); the wing-Elite
    /// 79953 carries it at 8 (28/28). INFERRED at tier 4 for 79936 (no official 79936 tier-4 offer; 79950 has it there, 79941 does not).</summary>
    internal const int AssassinateEliteHintTier=5;
}
