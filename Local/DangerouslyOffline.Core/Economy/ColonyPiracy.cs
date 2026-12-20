namespace DangerouslyOffline.Core.Economy;

/// <summary>One populated system of a pirate colony's sector: its distance from the colony (ly), its served security level (0..127) and the value of the goods
/// on sale there (Σ over its markets of stock × the price the station sells at, credits).</summary>
public readonly record struct PiracySectorSystem(double DistanceLy,double Security,double Value);

/// <summary>
/// Pirate installations (server switch <c>online.economy.colonyPiracy</c>, needs colonyLevels, off by default; docs COLONY-LEVELS-PIRACY-BRIEF section 5,
/// decisions D54, D55). Pure: the host supplies the sector and runs the clock (NativeColonyPiracyClock).
/// <para>OWNER (2026-11-17): the architect receives 25 % of the goods losses simulated in the sector. Every other number is POLICY (D54), to be tuned in the
/// production harness before any default-on: sector radius 20 ly; daily loss fraction 0.01 · min(n, 3) · (1 − d / 20) · (1 − security / 127) of the value of
/// the goods on sale; kickback min(0.25 · loss, 2,000,000 · min(n, 3)) a day; Pirate Attack (security × 0.8, wealth × 0.95) while the colony has a base and its
/// catalogue security sum is below 0; Anarchy after the sum stayed ≤ −8 for 7 days, back after it stayed ≥ 0 for 7 days.</para>
/// <para>Economy lead's warning (kept for the owner test): with a 1 % daily loss and real market values a sector inside the bubble reaches the cap at once, so the
/// architect gets a flat 2-6 M credits a day; the 25 % only shows in thin, remote sectors.</para>
/// </summary>
public static class ColonyPiracy
{
    public const double RadiusLy=20,DailyRatePerBase=0.01,OwnerShare=0.25;
    public const int MaximumBases=3,MaximumCatchUpDays=7,AnarchySecuritySum=-8,RecoverySecuritySum=0,AnarchyDays=7;
    public const long CapPerBase=2_000_000;
    /// <summary>The state the colony's controlling faction shows (pack spelling; MarketModel.NormalizeState gives the captured digest token "pirateattack").</summary>
    public const string PirateAttackState="Pirate Attack";

    /// <summary>n_eff = min(n, 3): a fourth base adds nothing.</summary>
    public static int EffectiveBases(int bases)=>Math.Clamp(bases,0,MaximumBases);

    /// <summary>The daily loss fraction of one sector system (0 outside the radius or with no base): 0.01 · n_eff · (1 − d / R) · (1 − security / 127).</summary>
    public static double LossFraction(int effectiveBases,double distanceLy,double security)
    {
        if(effectiveBases<=0||!double.IsFinite(distanceLy)||distanceLy<0||distanceLy>=RadiusLy)return 0;
        var guard=1-Math.Clamp(double.IsFinite(security)?security:0,0,StarsystemProfile.MaximumLevel)/StarsystemProfile.MaximumLevel;
        return DailyRatePerBase*effectiveBases*(1-distanceLy/RadiusLy)*guard;
    }

    /// <summary>The simulated daily loss L = Σ ℓ_s · V_s over the sector (credits; negative or non-finite values count as 0).</summary>
    public static double Loss(int bases,IEnumerable<PiracySectorSystem> sector)
    {
        ArgumentNullException.ThrowIfNull(sector);
        var effective=EffectiveBases(bases);
        return sector.Sum(system=>double.IsFinite(system.Value)&&system.Value>0?LossFraction(effective,system.DistanceLy,system.Security)*system.Value:0);
    }

    /// <summary>The daily kickback K = min(0.25 · L, 2,000,000 · n_eff), whole credits (rounded down).</summary>
    public static long Kickback(double loss,int bases)
    {
        var effective=EffectiveBases(bases);
        if(effective==0||!double.IsFinite(loss)||loss<=0)return 0;
        return (long)Math.Floor(Math.Min(OwnerShare*loss,(double)CapPerBase*effective));
    }

    /// <summary>
    /// The value of the goods on sale at one market (brief B2; economy lead D58): Σ stock × the station's sell-to-player price (BuyPrice) over the ordinary
    /// commodity market's rows with stock above 0. Never a black-market row (the listing carries a black-market offer on an illegal row, legality "I") and never a
    /// prohibited good. <paramref name="rows"/> are the market/list rows without a commander's trades.
    /// </summary>
    public static double GoodsValue(EconomyMarket market,IEnumerable<MarketCommodity> rows)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(rows);
        return rows.Where(row=>row.Stock>0&&row.BuyPrice>0&&row.Legality!=MarketModel.IllegalLegality&&!market.IsProhibited(row.Id))
            .Sum(row=>(double)row.Stock*row.BuyPrice);
    }

    /// <summary>B4: the colony shows Pirate Attack while it has a finished Pirate Base and its catalogue security sum is below 0.</summary>
    public static bool PirateAttack(int bases,int catalogueSecurity)=>bases>=1&&catalogueSecurity<0;
}
