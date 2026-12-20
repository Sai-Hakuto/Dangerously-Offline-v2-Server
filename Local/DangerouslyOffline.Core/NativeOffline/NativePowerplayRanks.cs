using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The pledged commander's Powerplay 2 rank (commander/reputation <c>rankPower</c>; POWERPLAY-PACK.md, "Power rank").
/// <para>EVIDENCE (client 334925, static): the reputation parser (14257a9c0) stores <c>rankPower</c> as the commander's power rank and
/// signals a change (any change, up or down) to 142572c70, which formats the new rank; the Powerplay hub rank list (1446d24b0) draws
/// every rank row with index &lt;= that rank as reached (1445d49c0, "Rank_%d", "$PP2_Hub_Perk_Rank_0;"). The client never derives the
/// rank from merits: a server that always sends 0 leaves every perk, module and cosmetic with <c>unlockRank</c> &gt; 0 locked.</para>
/// <para>CONFIRMED (client 14141a360, powers/list parser): <c>rankThresholds</c> is a cumulative merit table. With <c>aboveRankFive</c>:
/// rank 0 = 0, rank 1 = 0, rank 2 = rankTwo, rank 3 = +rankThree, rank 4 = +rankFour, rank 5 = +rankFive, and aboveRankFive merits per rank
/// after that. Otherwise rank 0 and 1 = 0, then cumulative per-rank values under the keys "2", "3", ... and meritsPerRank (default 650)
/// after them. Without rankThresholds: rank 0 and 1 = 0, 650 per rank after them. The captured catalogue has rankTwo 2000, rankThree 3000,
/// rankFour 4000, rankFive 6000, aboveRankFive 8000 (rank 2 at 2,000, 3 at 5,000, 4 at 9,000, 5 at 15,000, 6 at 23,000 merits).</para>
/// <para>POLICY (official rule not captured): rankPower = the highest rank whose cumulative threshold the commander's merits reach, at least
/// 1 for a pledged commander (rank 1 costs 0 merits in the client's own table), at most <see cref="MaximumRank"/>. The merits counted are
/// the ledger's high-water total (<see cref="NativePowerplayLedger.PeakMerits"/>), so a withdrawn kill's merits never demote the rank.
/// UNRESOLVED: the only captured official pledged commander was served rankPower 0 with 7,915..10,057 total merits (journal Powerplay
/// Rank 0 too), which this table does not explain; the official topTen rows of other commanders carry nonzero rankPower (up to 9999).</para>
/// </summary>
internal static class NativePowerplayRanks
{
    /// <summary>INFERRED: the largest rankPower seen in official topTen rows (several commanders at exactly 9999).</summary>
    internal const int MaximumRank=9999;
    /// <summary>CONFIRMED: the client's per-rank merits when the catalogue gives none (14141a360, 0x28a).</summary>
    internal const long DefaultMeritsPerRank=650;
    /// <summary>Bound of the explicit per-rank keys read from a catalogue without aboveRankFive.</summary>
    private const int MaximumExplicitRanks=1024;

    /// <summary>Cumulative merits per rank (index = rank; [0] and [1] are 0) and the merits per rank after the last entry.</summary>
    internal sealed record Table(IReadOnlyList<long> Cumulative,long PerRankAfter)
    {
        /// <summary>The client's table without rankThresholds.</summary>
        internal static readonly Table ClientDefault=new([0,0],DefaultMeritsPerRank);
    }

    /// <summary>
    /// The table of a powers/list catalogue, read as the client reads it (see the class summary). Throws InvalidDataException for a
    /// rankThresholds member the client could not read as numbers (a negative or non-integer value).
    /// </summary>
    internal static Table Parse(JsonElement catalogue)
    {
        if(catalogue.ValueKind!=JsonValueKind.Object||!catalogue.TryGetProperty("rankThresholds",out var thresholds))return Table.ClientDefault;
        if(thresholds.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Powerplay rankThresholds must be an object.");
        var cumulative=new List<long>{0,0};
        if(thresholds.TryGetProperty("aboveRankFive",out var above))
        {
            foreach(var name in new[]{"rankTwo","rankThree","rankFour","rankFive"})
                cumulative.Add(cumulative[^1]+Merits(thresholds,name,required:true));
            return new(cumulative,Merits(above));
        }
        for(var rank=2;rank<MaximumExplicitRanks&&thresholds.TryGetProperty(rank.ToString(CultureInfo.InvariantCulture),out var value);rank++)
            cumulative.Add(cumulative[^1]+Merits(value));
        return new(cumulative,thresholds.TryGetProperty("meritsPerRank",out var perRank)?Merits(perRank):DefaultMeritsPerRank);
    }

    private static long Merits(JsonElement owner,string name,bool required)=>owner.TryGetProperty(name,out var value)?Merits(value)
        :required?throw new InvalidDataException("Powerplay rankThresholds is missing "+name+"."):0;
    private static long Merits(JsonElement value)=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var merits)&&merits is >=0 and <=NativePowerplayAssignments.MaximumMerits
        ?merits:throw new InvalidDataException("Invalid Powerplay rank threshold.");

    /// <summary>The rank <paramref name="merits"/> reach in <paramref name="table"/> (POLICY, see the class summary): 1..MaximumRank.</summary>
    internal static int Rank(Table table,long merits)
    {
        var cumulative=table.Cumulative;
        var rank=1;
        while(rank+1<cumulative.Count&&merits>=cumulative[rank+1])rank++;
        if(rank+1<cumulative.Count||table.PerRankAfter<=0||merits<cumulative[^1])return Math.Min(rank,MaximumRank);
        var beyond=(merits-cumulative[^1])/table.PerRankAfter;
        return (int)Math.Min(MaximumRank,cumulative.Count-1+beyond);
    }

    /// <summary>The served rankPower: 0 unless pledged to a served power with a known table; else the rank of the ledger's peak merits.</summary>
    /// <remarks>Probation (§0 D6): while initial assignments are left the served rank is 0 (the client's "Complete assignments to unlock rank progress").</remarks>
    internal static int Served(AccountState account,Func<uint,bool> served,Table? table)=>
        table is not null&&NativePowerplayAssignments.Pledged(account,served)&&account.NativePowerplay.ProbationAssignmentsLeft<=0?Rank(table,account.NativePowerplay.RankMerits):0;
}
