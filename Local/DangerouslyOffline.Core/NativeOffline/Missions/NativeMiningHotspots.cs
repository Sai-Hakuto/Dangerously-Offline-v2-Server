using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>How a board context treats mining hotspots (<see cref="NativeMiningHotspots"/>).</summary>
internal enum NativeMiningHotspotMode
{
    /// <summary>No hotspot rule: the mining families generate as before (mission logic Off, test mode, the catalogue board, the suspended seam).</summary>
    Off,
    /// <summary>The board's own passes and refills: a hot giver's mining offer asks for a hot-list good, pays the hotspot factor and draws the official
    /// reputation weights; the number of draws is unchanged, so no other family's offer moves.</summary>
    Weighted,
    /// <summary>The hotspot step's own stream (rule D14 of <see cref="NativeMissionDiversity"/>): a hot giver's extra offers; a cold giver yields none.</summary>
    Extra,
}

/// <summary>A giver's mining heat: its hot state, the extra offers it may add (<see cref="NativeMiningHotspots.ExtraOffers"/>) and the reward factor.</summary>
internal sealed record NativeMiningHeat(string State,int Extras,double Factor);

/// <summary>
/// Mining hotspots (owner request 2026-12-20; docs/v2/MINING-MISSION-HOTSPOTS-1220.md). Official boards carry many mining offers where the giver faction is in
/// Boom or Expansion, and few or none elsewhere; this class says which givers are hot and what that changes.
/// <para>EVIDENCE (private 334925 corpus: 29 board queries listing category 46 at 13 stations, 163 giver rows, 35 distinct station-faction pairs on the 7 stations
/// that carry mining; aggregates only; no 4.x capture holds a mining offer):</para>
/// <list type="bullet">
/// <item>The variant name follows the giver's state: Boom gives Mission_Mining_Boom, Expansion _Expansion (or _Boom), CivilLiberty _CivilLiberty, no state the base
/// name. Mining offers per giver and board, on boards that carry mining (mean of each station-faction pair): Boom 7.5 (3 pairs), Expansion 4.9 (8),
/// CivilLiberty 4.0 (1), no state 1.2 (21), Election 0.25, CivilWar 0.07, War 0 (4).</item>
/// <item>A hot giver with less than 5% influence offered none (10 of 10 rows): <see cref="MinimumInfluence"/>.</item>
/// <item>Every 80007 offer of a hot giver (155 of 155) asked for one of <see cref="Commodities"/>; the no-state givers asked for cheaper goods (cobalt, water,
/// hydrogen peroxide, rutile, bauxite...). Option 1 per tonne: hot 16k..168k by good (53k mix-weighted), no state 11k..45k (23k): about x2.4. The hot list,
/// the tier weights and <see cref="StateFactor"/> together give x2.5 per tonne on the probe boards (docs section 3).</item>
/// <item>Reputation effect of the hot givers' offers: 3.96 15%, 4.62 9%, 5.28 12%, 5.94 64% (<see cref="Tier"/>); our tier draw is uniform (5.94: 25%).</item>
/// <item>Wing offers per hot giver about 1.0-1.4 (no state 0.3): <see cref="WingPerGiver"/>.</item>
/// <item>The mining share of the ship offers on the official boards that carry mining: 0.07..0.37 by station (mean 0.23-0.27 by economy): <see cref="ShareCap"/>.</item>
/// </list>
/// <para>NOT PROVEN: the station economy. Every Refinery or Extraction primary station in the sample (3 boards, 2 stations) showed no mining offer at all (with a
/// boom controller), and so did Industrial and High Tech stations with no hot giver; the busiest mining boards were a Rescue megaship, an Agriculture and a
/// Military station with boom or expansion givers. So the economy never changes how many offers appear; <see cref="EconomyFactor"/> is a small POLICY
/// reward factor for the owner's request (refinery and extraction stations consume the ore). Not checked either: rings and belts in the system, the
/// commander's standing (the corpus keeps no minor-faction reputation), the system population (no pattern in 13 stations).</para>
/// <para>Wing offers (80008) keep their price: the reward evidence is all solo; a hot giver only offers more of them.</para>
/// <para>POLICY: the extras per hot giver (<see cref="ExtraOffers"/>, below the official per-giver counts: our board is about half the size of an official tab),
/// the per-board bound <see cref="MaximumBoardOffers"/>, the reward factor <see cref="StateFactor"/> (the only good asked by both groups, samarium, paid
/// x2.4 per tonne to a hot giver, 12 against 4 offers) and the Investment state (the client has Mission_Mining_Investment, no offer is captured).</para>
/// </summary>
internal static class NativeMiningHotspots
{
    /// <summary>EVIDENCE (see the class remarks): a hot giver below this influence offers no mining.</summary>
    internal const double MinimumInfluence=0.05;
    /// <summary>POLICY: the hotspot reward factor of a hot giver's mining offer (evidence: x2.4 for the one good both groups asked for).</summary>
    internal const double StateFactor=1.5;
    /// <summary>POLICY (not evidenced; owner request): the extra reward factor at a station whose primary economy is Refinery or Extraction.</summary>
    internal const double EconomyFactor=1.1;
    /// <summary>POLICY: the most hotspot extras one board takes (rule D14).</summary>
    internal const int MaximumBoardOffers=6;
    /// <summary>EVIDENCE bound (see the class remarks): D14 never lifts the mining offers of the ship surface above this share of it.</summary>
    internal const double ShareCap=0.30;
    /// <summary>EVIDENCE (about one wing offer per hot giver): the most wing extras one giver adds.</summary>
    internal const int WingPerGiver=1;
    /// <summary>EVIDENCE: the goods every official 80007 offer of a hot giver asked for (155 of 155).</summary>
    internal static readonly string[] Commodities=["MethanolMonohydrateCrystals","LithiumHydroxide","Praseodymium","Osmium","Samarium","Bromellite"];
    /// <summary>The hot states and their extra offers per giver (POLICY numbers below the evidence: Boom 7.5, Expansion 4.9, CivilLiberty 4.0 official offers
    /// per giver against 1.2 without a state; Investment has only the client's variant name).</summary>
    private static readonly (string State,int Extras)[] Hot=[("Boom",3),("Expansion",2),("CivilLiberty",2),("Investment",1)];
    /// <summary>The extras a giver in <paramref name="state"/> may add (0: not a hot state).</summary>
    internal static int ExtraOffers(string state)=>Hot.FirstOrDefault(row=>row.State.Equals(Letters(state),StringComparison.OrdinalIgnoreCase)).Extras;
    /// <summary>The families D14 adds extras of: the base solo and wing templates (the state-name family keeps its own pass).</summary>
    internal static bool Extends(NativeMissionFamily family)=>family.Key is "Mining" or "MiningWing";

    private static readonly AsyncLocal<bool> suspended=new();
    /// <summary>TEST SEAM (the probe's before/after and the tests): no hotspot rule in this execution flow until the scope is disposed.</summary>
    internal static bool Suspended=>suspended.Value;
    internal static IDisposable Suspend(){var before=suspended.Value;suspended.Value=true;return new Scope(before);}
    private sealed class Scope(bool before):IDisposable{public void Dispose()=>suspended.Value=before;}

    /// <summary>
    /// The giver's heat on this board, or null (cold, unknown or the mode Off): the pack faction by name, its state and active states (letters only, any case;
    /// the hottest named state wins), its influence when the pack lists it. No draw. Unknown economy or faction: null, so the board keeps its old behaviour.
    /// </summary>
    internal static NativeMiningHeat? Heat(NativeMissionContext context,StarsystemFaction giver)
    {
        if(context.MiningHotspots==NativeMiningHotspotMode.Off||context.Economy?.Factions.FirstOrDefault(value=>value.Name==giver.Name) is not {} pack)return null;
        if(pack.Influence is {} influence&&influence<MinimumInfluence)return null;
        var states=pack.ActiveStates.Prepend(pack.State).Select(Letters).ToArray();
        // EVIDENCE: a giver at war offered no mining (War 0 of 4 pairs, Civil War 0.07): a war state cools a hot one.
        if(states.Any(state=>state.Equals("War",StringComparison.OrdinalIgnoreCase)||state.Equals("CivilWar",StringComparison.OrdinalIgnoreCase)))return null;
        foreach(var (state,extras) in Hot)
            if(states.Contains(state,StringComparer.OrdinalIgnoreCase))
                return new(state,extras,StateFactor*(PaysExtra(context)?EconomyFactor:1.0));
        return null;
    }
    /// <summary>The station's primary economy is Refinery or Extraction (the pack's word, letters only, an "economy" prefix dropped).</summary>
    internal static bool PaysExtra(NativeMissionContext context)
    {
        var economy=Letters(context.Economy?.Market(context.Market)?.PrimaryEconomy??"");
        if(economy.StartsWith("economy",StringComparison.OrdinalIgnoreCase))economy=economy[7..];
        return economy.Equals("Refinery",StringComparison.OrdinalIgnoreCase)||economy.Equals("Extraction",StringComparison.OrdinalIgnoreCase);
    }
    /// <summary>The solo tier of a hot giver from the tier draw <paramref name="draw"/> (the same single draw as the uniform pick): the reputation by the official
    /// weights (3.96 15%, 4.62 9%, 5.28 12%, 5.94 64%), then one of the two tonnages of that reputation in <see cref="NativeMiningFamily.Tiers"/>.</summary>
    internal static (int Units,double Reputation) Tier(uint draw)
    {
        var percent=draw%100;
        var reputation=percent<15?3.96:percent<24?4.62:percent<36?5.28:5.94;
        var pair=NativeMiningFamily.Tiers.Where(tier=>tier.Reputation==reputation).ToArray();
        return pair[(int)(draw/100%(uint)pair.Length)];
    }
    /// <summary>A hot solo offer's #reward: <paramref name="reward"/> times <paramref name="factor"/>, never so high that option 1 (1.1 x #reward + 10000) passes the
    /// stack ceiling (<see cref="NativeMissionPremiums.StackCeiling"/>, 150 M) because of the hotspot (a reward already above it is left alone). A guard only: a solo
    /// offer is far below it (wing offers, the stacks the ceiling is for, never take the factor).</summary>
    internal static double Priced(double reward,double factor)=>Math.Round(Math.Min(reward*factor,Math.Max(reward,(NativeMissionPremiums.StackCeiling-10_000)/1.1-1)));
    private static string Letters(string? text)=>new((text??"").Where(char.IsAsciiLetter).ToArray());
}
