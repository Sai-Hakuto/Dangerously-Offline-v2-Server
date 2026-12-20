namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY (owner request 2026-11-07): a mission whose destination station is far from the arrival star pays clearly more, for the supercruise time
/// or for owning a ship with a fast drive. The multiplier scales the offer's #reward (option 1's base), so every option derived from it stays
/// consistent with its family's own rules.
/// <para><b>Curve.</b> Exactly ×1 up to 5,000 ls; m(ls) = 1 + 0.5·log2(ls / 5000) from 5,000 to 20,000 ls (+50% per doubling: ×1.5 at
/// 10,000 ls, ×1.79 at 15,000 ls, ×2 at 20,000 ls); then m(ls) = 2 + log2(ls / 20,000) / log2(15) up to exactly ×3 at 300,000 ls (about +0.256 per
/// doubling: ×2.51 at 80,000 ls), flat ×3 beyond (owner decision 2026-11-21: "300к это прям в три раза должно увеличивать цену"). Monotone and
/// continuous.</para>
/// <para><b>Evidence (official boards 2026-11-07, unique offers, option 1 credits, ls of the destination station param).</b> Courier (n=133)
/// medians: &lt;1k ls 45,695 at 16.1 ly; 1–5k 48,004 at 17.0 ly; 5–10k 53,821 at 16.5 ly; 10k+ 64,230 at 9.3 ly (about +40% for half the jump
/// distance). Delivery (n=25) medians: &lt;1k 352k; 1–5k 280k; 10k+ 1.59M (3 offers). Measured against our fits before this policy (option 1,
/// ours/official, median of ratios): courier &lt;1k 0.97, 1–5k 1.18, 5–10k 1.24, 10k+ 1.24; delivery 79966 &lt;1k 1.10, 1–5k 1.27, 10k+ 1.12.
/// After: courier 5–10k 1.46, 10k+ 1.93; delivery 10k+ 2.23 (the bands below 5k are unchanged). The fits already follow the official ls
/// dependence; the owner wanted the effect stronger than that and clearly noticeable, so the 10k+ band now pays about twice the official median.</para>
/// <para><b>Combination with the fits' own ls terms.</b> The family fits keep their official-derived ls terms (courier 275.7·√ls, delivery
/// 1697.5·√ls, passengers 0.0525·ln(1 + ls)); they model the official board's own premium. This multiplier is the owner's bonus on top, applied
/// once to the whole #reward. Same offer at 10 ly, 500 ls → 20,000 ls: courier option 1 ×1.91 from the √ls term alone, ×3.57 with the policy.
/// Very far stations are bounded by the ×3 cap from 300,000 ls on.</para>
/// <para><b>Covered</b> (destination is a station with a known ls the commander must fly to): Courier; Delivery and its INFERRED variants
/// DeliveryWing and DeliveryFounder; Smuggle; Passengers and the INFERRED PassengerVIP, PassengerVIPConflict and PassengerEvacuation; the INFERRED
/// Thargoid-war TWPassengerEvacuation, TWRefugeeVIP, TWRescue and TWDelivery (their destination is a station; the war file's reward scale applies on top). Each
/// base class applies <see cref="Scale"/> once where it computes #reward, before its options are built: the courier in Generate (its test-mode
/// parameters keep the reward), the delivery and passenger bases in Generate and in their test-mode parameters (PricedReward).
/// <b>Applied by the board instead</b> (owner 2026-11-21, "это надбавка ко всем типам миссиям": the premium follows the place the commander must
/// travel to, combat and ground jobs included; <see cref="NativeMissionPremiums"/>, families with <see cref="NativeFarStarRule.Destination"/>): the
/// on-foot settlement families, the on-foot massacre, the skimmer massacre (a settlement), the NPC contact jobs and the lost-cargo delivery (its drop-off station).
/// <b>Not covered</b> (no fixed place to travel to): Sightseeing and the long-range expedition (own stops); Rescue, RescuePlanet, Salvage, SalvageIllegal
/// (signals the client places); Massacre, its variants and the conflict massacre, Assassinate and its variants (a whole target system); Megaship (no ls
/// known); Mining, Collect, Altruism, PlanetaryScan, Donation (the giver or a site the client picks).</para>
/// </summary>
internal static class NativeFarStationReward
{
    /// <summary>Distance from the arrival star (ls) up to which nothing changes.</summary>
    internal const double StartLs=5_000;
    /// <summary>Multiplier added per doubling of the distance from <see cref="StartLs"/> to <see cref="KneeLs"/>.</summary>
    internal const double PerDoubling=0.5;
    /// <summary>The end of the first segment (×2).</summary>
    internal const double KneeLs=20_000;
    /// <summary>Where the second segment reaches the cap.</summary>
    internal const double CapLs=300_000;
    /// <summary>The cap (reached at <see cref="CapLs"/>).</summary>
    internal const double Cap=3.0;
    private const double KneeMultiplier=2.0;

    /// <summary>The far-station multiplier for a destination <paramref name="ls"/> from its star (1 for an unknown (non-finite), negative or near one).</summary>
    internal static double Multiplier(double ls)
    {
        if(!double.IsFinite(ls)||ls<=StartLs)return 1.0;
        if(ls<=KneeLs)return Math.Min(KneeMultiplier,1+PerDoubling*Math.Log2(ls/StartLs));
        if(ls>=CapLs)return Cap;
        return Math.Min(Cap,KneeMultiplier+(Cap-KneeMultiplier)*Math.Log2(ls/KneeLs)/Math.Log2(CapLs/KneeLs));
    }

    /// <summary>
    /// #reward with the far-station bonus: <paramref name="reward"/> unchanged (bit for bit) when the multiplier is 1, else rounded to whole
    /// credits. Families call it once on their fit's value, before deriving the options from it.
    /// </summary>
    internal static double Scale(double reward,double ls)=>Multiplier(ls) is var m&&m>1?Math.Round(reward*m):reward;
}
