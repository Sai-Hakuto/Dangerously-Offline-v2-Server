namespace DangerouslyOffline.Core;

/// <summary>A carrier service a simulated visitor may buy (POLICY mod, <see cref="CarrierVisitorEconomy"/>): the roster role key and the pack station service names of the local alternative.</summary>
internal enum CarrierVisitorService{Refuel,Repair,Rearm}

/// <summary>One carrier service as the visitor economy sees it: installed and running, the owner tax (percent, 0-100) and whether a station of the same system offers it (the local alternative).</summary>
internal readonly record struct CarrierServiceOffer(bool Running,int TaxPercent,bool Alternative);

/// <summary>
/// The input of <see cref="CarrierVisitorEconomy"/>: everything about one carrier and its system the visitor simulation needs, and nothing about who owns it.
/// It is deliberately free of NativeOwnedCarrier and AccountState, so a simulator of world carriers (the community-dump player carriers of the station
/// pack, later served as dockable stations) builds the same input from a pack station (services, tax 0 or a synthesised rate, docking "all") and
/// reuses the same prices, demand and draws (CARRIER-VENDOR.md, "World carriers").
/// </summary>
/// <param name="CarrierId">Seeds the deterministic draws (with the period and a department index).</param>
/// <param name="Population">The current system's population (economy pack); null = unknown (no pack data): neutral, <see cref="CarrierVisitorEconomy.PopulationFactor"/> 1.</param>
/// <param name="DockingAccess">all, squadron, friends, squadronfriends or none (owner/dockingaccess).</param>
/// <param name="Services">Refuel, repair and rearm as offered (absent = not installed).</param>
/// <param name="Redemption">The Redemption Office (role voucherredemption) is installed and running.</param>
/// <param name="InTransit">The carrier is locked down or jumping in the simulated period: nobody docks.</param>
internal sealed record CarrierEconomyInput(ulong CarrierId,long? Population,string DockingAccess,IReadOnlyDictionary<CarrierVisitorService,CarrierServiceOffer> Services,
    bool Redemption,bool InTransit=false);

/// <summary>
/// POLICY mod (owner request, maintainer 2026-11-02; not official behaviour): simulated NPC visitors docking at a fleet carrier buy fuel, repairs and rearming and
/// redeem bounty vouchers at its Redemption Office, earning the carrier's bank a margin, the owner tax and the office's cut. Pure and deterministic:
/// no owner, account or clock state; the caller passes the input, a period index and a seed, and books the result. Design and calibration:
/// CARRIER-VENDOR.md, section "Simulated service revenue" (testing_tools/living-world/backend).
/// <para>Rules (all POLICY unless tagged):</para>
/// <list type="bullet">
/// <item>Price split: a visitor pays the base price (the station price model, <see cref="NativeStationModel"/>) plus the owner tax on top. Of the base,
/// 80 % is material cost and 20 % the carrier's minimum margin; the tax goes fully to the bank. Carrier income per purchase = margin + tax, each
/// rounded half up to whole credits (<see cref="Split"/>).</item>
/// <item>Demand (owner rule 1): at or below the local alternative price full demand, above it 1 / (1 + K x (p / p_alt - 1)) with K = 2 (+50 % = half
/// demand). Every station of our model charges the same base, so p / p_alt = 1 + tax / 100. Without an alternative in the system (owner rule 2) demand
/// is inelastic: full at any tax.</item>
/// <item>Visitors scale with the system population, logarithmically around the median populated pack system (<see cref="PopulationFactor"/>), and with
/// the docking access (all 100 %, squadron / friends 25 %, none 0).</item>
/// <item>Redemption Office: the carrier's net income per redemption is the office cut (the facilitator tithe, <see cref="NativeCombatServices.Tithe"/>,
/// EVIDENCE 0.25 on 11,702 of 11,702 captured market entries): the visitor gets value - cut and the issuing faction settles the full value with the
/// office, which keeps the cut. Not elastic (the cut is fixed, no owner tax).</item>
/// </list>
/// </summary>
internal static class CarrierVisitorEconomy
{
    /// <summary>EVIDENCE (economy pack economy-20261029b, 135,582 systems with population &gt; 0): the median populated system's population.</summary>
    internal const long MedianPopulation=479_604;
    /// <summary>POLICY: the population factor's floor (zero/unpopulated or tiny systems: a trickle) and ceiling (the most populous systems).</summary>
    internal const double TrickleFactor=0.1,MaximumFactor=3.0;
    /// <summary>POLICY: the demand slope above the alternative price (demand = 1 / (1 + K x relative excess); K = 2 halves demand at +50 %).</summary>
    internal const double DemandSlope=2.0;
    /// <summary>The base price split (owner rule): material 80 %, carrier margin 20 %.</summary>
    internal const int MarginPercent=20;

    /// <summary>
    /// Visitors relative to the median populated system: 1 + 0.5 x log10(population / median), clamped to [0.1, 3]: x0.5 at a tenth of the median, x2 at
    /// a hundred times, x3 from 10,000 times (4.8e9); 0.1 for zero, unpopulated or tiny systems; 1 when the population is unknown (no pack data).
    /// </summary>
    internal static double PopulationFactor(long? population)
    {
        if(population is null)return 1;
        if(population<=0)return TrickleFactor;
        return Math.Clamp(1+0.5*Math.Log10((double)population.Value/MedianPopulation),TrickleFactor,MaximumFactor);
    }
    /// <summary>Docking access in percent (the existing NPC trade scaling): all 100, none 0, squadron / friends / squadronfriends 25.</summary>
    internal static int AccessPercent(string access)=>access switch{"all"=>100,"none"=>0,_=>25};

    /// <summary>Demand fraction for a carrier price <paramref name="taxPercent"/> above the base (see the class remarks); 1 without an alternative.</summary>
    internal static double Demand(int taxPercent,bool alternative)=>!alternative||taxPercent<=0?1:1/(1+DemandSlope*taxPercent/100.0);
    /// <summary>The general curve: demand for a carrier price against the local alternative price (null = none in the system: inelastic).</summary>
    internal static double Demand(double price,double? alternative)
        =>alternative is not {} p||p<=0||price<=p?1:1/(1+DemandSlope*(price/p-1));

    /// <summary>One purchase: what the visitor pays and how the carrier books it (half up to whole credits).</summary>
    internal readonly record struct Purchase(long Base,long Material,long Margin,long Tax)
    {
        internal long VisitorPays=>Base+Tax;
        internal long CarrierIncome=>Margin+Tax;
    }
    /// <summary>Margin = round(base x 20 / 100), tax = round(base x tax / 100), material = base - margin (all half up, integer).</summary>
    internal static Purchase Split(long basePrice,int taxPercent)
    {
        if(basePrice<=0)return new(0,0,0,0);
        var margin=checked(basePrice*MarginPercent+50)/100;
        var tax=checked(basePrice*Math.Clamp(taxPercent,0,100)+50)/100;
        return new(basePrice,basePrice-margin,margin,tax);
    }

    // ---- visitors and their ships ----

    /// <summary>
    /// A visiting ship class: the share of visitors, the reference hull for the repair price (EVIDENCE: shipyard basevalue of the reference price list,
    /// reference-prices-20261029-tbmod.json: Cobra Mk III 340,976, Krait Mk II 44,668,851, Anaconda 143,295,216), the main tank (public ship data:
    /// 16, 32, 32 t) and a full rearm (POLICY: typical costToRearm of a combat fit of that size).
    /// </summary>
    internal sealed record ShipClass(string Name,int Weight,long BaseValue,int TankTons,long FullRearm);
    internal static readonly ShipClass[] ShipClasses=
    [
        new("small",40,340_976,16,2_000),new("medium",35,44_668_851,32,6_000),new("large",25,143_295_216,32,12_000),
    ];
    /// <summary>POLICY: the chance a visitor wants each service before demand: refuel 70 %, repair 50 %, rearm 30 %.</summary>
    internal static int WantPercent(CarrierVisitorService service)=>service switch{CarrierVisitorService.Refuel=>70,CarrierVisitorService.Repair=>50,_=>30};
    /// <summary>POLICY draws: fuel 20-100 % of the main tank, hull damage 2-40 %, rearm 20-100 % of a full load (uniform, in permille / millionths).</summary>
    internal const int MinimumFillPermille=200,MaximumFillPermille=1000,MinimumDamageMillion=20_000,MaximumDamageMillion=400_000;

    /// <summary>Refuel base: the station rule (<see cref="NativeStationModel.FuelCostPerTon"/> 50 per tonne, rounded up) for <paramref name="permille"/> of the tank.</summary>
    internal static long FuelBase(ShipClass ship,int permille)=>NativeStationModel.Ceiling(NativeStationModel.FuelCostPerTon*ship.TankTons*permille/1000m);
    /// <summary>
    /// Repair base: the station hull rule (<see cref="NativeStationModel.RepairQuote.HullPartialOf"/> and DamageCost: max(10, ceil(partial x damage /
    /// 100,000)) for <paramref name="damageMillion"/>) plus the same again for the modules (POLICY: module damage comparable to the hull's).
    /// </summary>
    internal static long RepairBase(ShipClass ship,int damageMillion)
        =>2*NativeStationModel.RepairQuote.DamageCost(NativeStationModel.RepairQuote.HullPartialOf(ship.BaseValue),(uint)(NativeStationModel.FullHealth-damageMillion));
    internal static long RearmBase(ShipClass ship,int permille)=>NativeStationModel.Ceiling(ship.FullRearm*permille/1000m);

    /// <summary>
    /// Voucher holders (POLICY): the voucher totals NPC bounty hunters bring (credits, weight percent): 20k 30, 80k 30, 250k 20, 750k 15, 2.5M 5;
    /// mean 317,500, office cut at 25 % 79,375.
    /// </summary>
    internal static readonly (long Value,int Weight)[] VoucherTotals=[(20_000,30),(80_000,30),(250_000,20),(750_000,15),(2_500_000,5)];

    /// <summary>One period's service and office tally.</summary>
    internal sealed class Tally
    {
        public int Visitors,Purchases,Lost,Redeemed;
        /// <summary>Visitor spend (base + tax), material cost, margin and tax booked; voucher value redeemed and the office cut.</summary>
        public long Spent,Material,Margin,Tax,VoucherValue,Cut;
        internal long Income=>Margin+Tax+Cut;
        internal void Add(Tally other)
        {
            Visitors+=other.Visitors;Purchases+=other.Purchases;Lost+=other.Lost;Redeemed+=other.Redeemed;
            Spent+=other.Spent;Material+=other.Material;Margin+=other.Margin;Tax+=other.Tax;VoucherValue+=other.VoucherValue;Cut+=other.Cut;
        }
    }

    /// <summary>Department indices of the splitmix streams (0 bar and 1 warehouse are NativeCarrierNpcTrade's; unchanged).</summary>
    internal const int ServiceDepartment=2,RedemptionDepartment=3;

    /// <summary>
    /// One simulated period (an hour): service visitors (mean <paramref name="serviceVisitorsPerDay"/> / 24 at the median population with full
    /// access) each buying the services it wants and accepts at the carrier's price, and voucher holders (mean <paramref name="voucherVisitorsPerDay"/>
    /// / 24) redeeming at the office. Deterministic in (input.CarrierId, period).
    /// </summary>
    internal static Tally Hour(CarrierEconomyInput input,long period,int serviceVisitorsPerDay,int voucherVisitorsPerDay)
    {
        var tally=new Tally();
        if(input.InTransit)return tally;
        var scale=PopulationFactor(input.Population)*AccessPercent(input.DockingAccess)/100.0;
        if(scale<=0)return tally;
        if(input.Services.Values.Any(offer=>offer.Running)&&serviceVisitorsPerDay>0)
        {
            var random=new CarrierSplitMix(CarrierSplitMix.Seed(input.CarrierId,period,ServiceDepartment));
            var visitors=random.Count(serviceVisitorsPerDay/24.0*scale);
            for(var visitor=0;visitor<visitors;visitor++)Visit(input,tally,ref random);
        }
        if(input.Redemption&&voucherVisitorsPerDay>0)
        {
            var random=new CarrierSplitMix(CarrierSplitMix.Seed(input.CarrierId,period,RedemptionDepartment));
            var visitors=random.Count(voucherVisitorsPerDay/24.0*scale);
            for(var visitor=0;visitor<visitors;visitor++)
            {
                var value=Pick(VoucherTotals,ref random);
                var cut=NativeCombatServices.Tithe(value);
                tally.Redeemed++;tally.VoucherValue+=value;tally.Cut+=cut;
            }
        }
        return tally;
    }

    private static void Visit(CarrierEconomyInput input,Tally tally,ref CarrierSplitMix random)
    {
        tally.Visitors++;
        var ship=PickClass(ref random);
        // Every draw is made whether or not the service is offered, so one service's state never shifts another's stream.
        foreach(var service in (CarrierVisitorService[])[CarrierVisitorService.Refuel,CarrierVisitorService.Repair,CarrierVisitorService.Rearm])
        {
            var wants=random.Below(100)<WantPercent(service);
            var amount=service==CarrierVisitorService.Repair?(int)random.Range(MinimumDamageMillion,MaximumDamageMillion):(int)random.Range(MinimumFillPermille,MaximumFillPermille);
            var accept=random.Below(1_000_000);
            if(!wants||!input.Services.TryGetValue(service,out var offer)||!offer.Running)continue;
            if(accept>=(long)Math.Round(Demand(offer.TaxPercent,offer.Alternative)*1_000_000)){tally.Lost++;continue;}
            var basePrice=service switch{CarrierVisitorService.Refuel=>FuelBase(ship,amount),CarrierVisitorService.Repair=>RepairBase(ship,amount),_=>RearmBase(ship,amount)};
            var purchase=Split(basePrice,offer.TaxPercent);
            tally.Purchases++;tally.Spent+=purchase.VisitorPays;tally.Material+=purchase.Material;tally.Margin+=purchase.Margin;tally.Tax+=purchase.Tax;
        }
    }
    private static ShipClass PickClass(ref CarrierSplitMix random)
    {
        var pick=random.Below(ShipClasses.Sum(ship=>ship.Weight));
        foreach(var ship in ShipClasses){if(pick<ship.Weight)return ship;pick-=ship.Weight;}
        return ShipClasses[^1];
    }
    private static long Pick((long Value,int Weight)[] table,ref CarrierSplitMix random)
    {
        var pick=random.Below(table.Sum(row=>row.Weight));
        foreach(var (value,weight) in table){if(pick<weight)return value;pick-=weight;}
        return table[^1].Value;
    }

    // ---- expectations (calibration) ----

    /// <summary>Expected values per real day (analytic; the draws above converge to them): visitors, income and its parts.</summary>
    internal sealed record Expectation(double ServiceVisitors,double VoucherVisitors,double Margin,double Tax,double Cut)
    {
        internal double Income=>Margin+Tax+Cut;
    }
    /// <summary>The analytic daily expectation of <see cref="Hour"/> x 24 for <paramref name="input"/> (no transit).</summary>
    internal static Expectation Daily(CarrierEconomyInput input,int serviceVisitorsPerDay,int voucherVisitorsPerDay)
    {
        var scale=PopulationFactor(input.Population)*AccessPercent(input.DockingAccess)/100.0;
        var serviceVisitors=input.Services.Values.Any(offer=>offer.Running)?serviceVisitorsPerDay*scale:0;
        var voucherVisitors=input.Redemption?voucherVisitorsPerDay*scale:0;
        double margin=0,tax=0;
        var weights=(double)ShipClasses.Sum(ship=>ship.Weight);
        foreach(var (service,offer) in input.Services)
        {
            if(!offer.Running)continue;
            var take=WantPercent(service)/100.0*Demand(offer.TaxPercent,offer.Alternative);
            foreach(var ship in ShipClasses)
            {
                var (m,t)=MeanSplit(service,ship,offer.TaxPercent);
                margin+=serviceVisitors*ship.Weight/weights*take*m;tax+=serviceVisitors*ship.Weight/weights*take*t;
            }
        }
        var voucherWeights=(double)VoucherTotals.Sum(row=>row.Weight);
        var cut=voucherVisitors*VoucherTotals.Sum(row=>row.Weight/voucherWeights*NativeCombatServices.Tithe(row.Value));
        return new(serviceVisitors,voucherVisitors,margin,tax,cut);
    }
    /// <summary>The mean margin and tax of one purchase of a ship class (exact over the uniform draw, integer rounding included; sampled at 64 points).</summary>
    private static (double Margin,double Tax) MeanSplit(CarrierVisitorService service,ShipClass ship,int taxPercent)
    {
        const int Points=64;
        double margin=0,tax=0;
        for(var i=0;i<Points;i++)
        {
            var u=(i+0.5)/Points;
            var basePrice=service switch
            {
                CarrierVisitorService.Refuel=>FuelBase(ship,(int)(MinimumFillPermille+u*(MaximumFillPermille-MinimumFillPermille))),
                CarrierVisitorService.Repair=>RepairBase(ship,(int)(MinimumDamageMillion+u*(MaximumDamageMillion-MinimumDamageMillion))),
                _=>RearmBase(ship,(int)(MinimumFillPermille+u*(MaximumFillPermille-MinimumFillPermille))),
            };
            var split=Split(basePrice,taxPercent);margin+=split.Margin;tax+=split.Tax;
        }
        return (margin/Points,tax/Points);
    }
}

/// <summary>splitmix64 (Steele, Lea, Flood 2014): a fixed, platform-independent stream (System.Random's seeded sequence is not a contract). Shared by the carrier NPC simulations.</summary>
internal struct CarrierSplitMix(ulong seed)
{
    private ulong state=seed;
    internal static ulong Mix(ulong z)
    {
        z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);
    }
    /// <summary>The stream of (carrier, period, department): the seed NativeCarrierNpcTrade has always used.</summary>
    internal static ulong Seed(ulong carrier,long period,int department)
        =>Mix(Mix(carrier^0x4E50435472616465UL)^unchecked((ulong)period*0x9E3779B97F4A7C15UL)^(ulong)department);
    internal ulong Next(){state+=0x9E3779B97F4A7C15UL;return Mix(state);}
    /// <summary>Uniform-enough draw in 0..<paramref name="bound"/>-1 (modulo bias below 2^-40 for the bounds used here).</summary>
    internal long Below(long bound)=>(long)(Next()%(ulong)bound);
    /// <summary>Uniform in [<paramref name="minimum"/>, <paramref name="maximum"/>].</summary>
    internal long Range(long minimum,long maximum)=>minimum+Below(maximum-minimum+1);
    /// <summary>A visitor count with mean <paramref name="mean"/>: binomial over n = max(2, ceil(2 x mean)) slots of probability mean / n (in millionths).</summary>
    internal int Count(double mean)
    {
        if(!(mean>0))return 0;
        var slots=Math.Max(2,(int)Math.Ceiling(2*mean));
        var threshold=(long)Math.Round(mean/slots*1_000_000);
        var count=0;
        for(var slot=0;slot<slots;slot++)if(Below(1_000_000)<threshold)count++;
        return count;
    }
}
