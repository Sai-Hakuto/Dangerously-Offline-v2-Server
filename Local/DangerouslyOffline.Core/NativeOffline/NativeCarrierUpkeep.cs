namespace DangerouslyOffline.Core;

/// <summary>
/// The owned carrier's weekly upkeep, behind the launcher test opt-in <see cref="Variable"/> (default OFF, so a live calibration run never meets a
/// surprise debit). Design: CARRIER-VENDOR.md, section "Weekly upkeep".
/// <para>EVIDENCE (126 captured fleetcarrier/info replies): finance.maintenance = coreCost 5,000,000 + servicesCost, servicesCost = the sum of the
/// installed services' roster salaries (active upkeep while running, suspended upkeep while suspended); that is the weekly figure charged here
/// (<see cref="NativeCarrierManagement.Maintenance"/>). Public sources: upkeep is charged once a week at the weekly server tick (Thursday 07:00 UTC).</para>
/// <para>LOCAL POLICY: the clock is <see cref="NativeOwnedCarrier.UpkeepWeek"/> (weeks since the first Thursday 07:00 UTC after the Unix epoch); a
/// carrier seen for the first time only starts it; every week elapsed up to the inactivity horizon is charged, at most <see cref="MaximumWeeks"/> per catch-up
/// (owner rule 2026-11-08, NativeCarrierActivity: weeks after the horizon are skipped; older weeks are dropped, as the NPC simulation's 30-day
/// cap); while the opt-in is off the clock still moves, so switching it on never charges a backlog. A bank that cannot pay floors at 0 and the
/// shortfall is logged: official carriers run into debt (debtThreshold -300,000,000 is captured on every carrier) with services going offline and a
/// decommission at the threshold, but that debt state is not modelled locally. The charge comes out of the whole balance, reserve included
/// (bankReservedBalance is upkeep money); the reserve is then cut to what remains. Bar purchase-order allocations are not protected, so the
/// available balance can drop below 0 (no further NPC purchase then).</para>
/// </summary>
internal static class NativeCarrierUpkeep
{
    internal const string Variable="EDO_CARRIER_UPKEEP";
    internal const long WeekSeconds=7*86_400;
    /// <summary>1970-01-01 was a Thursday: week boundaries fall on Thursday 07:00 UTC.</summary>
    internal const long WeekOffsetSeconds=7*3_600;
    internal static long Week(long now)=>Math.Max(0,now-WeekOffsetSeconds)/WeekSeconds;

    /// <summary>On only for "1", "on" or "true" (case-insensitive); anything else, absent included, is off.</summary>
    internal static bool FromEnvironment(Func<string,string?>? variable=null)
        =>(variable??Environment.GetEnvironmentVariable)(Variable)?.Trim().ToLowerInvariant() is "1" or "on" or "true";

    /// <summary>
    /// POLICY (owner inactivity rule 2026-11-08, <see cref="NativeCarrierActivity"/>): every week elapsed up to the simulation horizon is charged,
    /// at most this many per catch-up (the 30 days of the rule span at most 5 week boundaries; was 1). Older weeks are dropped.
    /// </summary>
    internal const int MaximumWeeks=5;

    /// <summary>
    /// One catch-up: weeks elapsed, weeks dropped by the cap (with the opt-in off: every elapsed week), the weekly charge, what the bank paid and
    /// the unpaid rest (over all charged weeks), and the weeks skipped after the inactivity horizon (charged = Weeks - Dropped - Suspended).
    /// </summary>
    internal sealed record Result(long Weeks,long Dropped,long Charge,long Paid,long Shortfall,bool Enabled)
    {
        internal long Suspended{get;init;}
    }

    /// <summary>The Unix time week <paramref name="week"/> begins (Thursday 07:00 UTC).</summary>
    internal static long Start(long week)=>week*WeekSeconds+WeekOffsetSeconds;

    /// <summary>
    /// Charges the weeks elapsed since <see cref="NativeOwnedCarrier.UpkeepWeek"/> up to the week of <paramref name="horizon"/> (null = now; at most
    /// <see cref="MaximumWeeks"/>) and moves the clock to now (weeks after the horizon are skipped, never charged); null when none elapsed or on the
    /// first sight. Wallet: one "upk" row per charged week at its Thursday 07:00 UTC start (lifted to the last row's time), with the core and per-service
    /// breakdown and any shortfall in its params; committed at the end (a throwing charge writes none).
    /// </summary>
    internal static Result? Charge(NativeOwnedCarrier carrier,long now,bool enabled,long? horizon=null)
    {
        var current=Week(now);
        if(carrier.UpkeepWeek<=0){carrier.UpkeepWeek=current;return null;}
        if(current<=carrier.UpkeepWeek)return null;
        var weeks=current-carrier.UpkeepWeek;
        var last=horizon is {} limit&&limit<now?Math.Max(carrier.UpkeepWeek,Week(limit)):current;
        var due=last-carrier.UpkeepWeek;
        var first=carrier.UpkeepWeek+1+Math.Max(0,due-MaximumWeeks);
        carrier.UpkeepWeek=current;
        if(!enabled)return new(weeks,weeks-(current-last),0,0,0,false){Suspended=current-last};
        var charge=NativeCarrierManagement.Maintenance(carrier);
        var journal=new NativeCarrierWallet.Journal(carrier);
        long paid=0,shortfall=0;
        for(var week=first;week<=last;week++)
        {
            // The delivery-order reserve is never spent on upkeep (CARRIER-ORDERS.md): what it would take is shortfall.
            var part=Math.Min(charge,Math.Max(0,carrier.Balance-NativeCarrierManagement.OrdersReserved(carrier)));
            journal.Move(NativeCarrierWallet.Upkeep,-part);
            paid+=part;shortfall+=charge-part;
            carrier.ReservedBalance=Math.Min(carrier.ReservedBalance,Math.Max(0,carrier.Balance));
            Breakdown(journal,carrier,week,charge-part);
            journal.Close(Math.Min(now,Start(week)),force:true);
        }
        journal.Commit(now);
        return new(weeks,Math.Max(0,due-MaximumWeeks),charge,paid,shortfall,true){Suspended=current-last};
    }

    /// <summary>The upkeep row's params: week, core cost, each installed service's salary by roster role, the unpaid shortfall.</summary>
    private static void Breakdown(NativeCarrierWallet.Journal journal,NativeOwnedCarrier carrier,long week,long shortfall)
    {
        const string Code=NativeCarrierWallet.Upkeep;
        journal.Count(Code,"week",week);
        journal.Count(Code,"core",NativeCarrierManagement.CoreCostOf(carrier));
        foreach(var role in NativeCarrierManagement.Roles.Where(role=>!role.Core))
            if(carrier.Crew?.GetValueOrDefault(role.Key) is {} member)
            {
                journal.Count(Code,role.Key,NativeCarrierManagement.SalaryOf(carrier,role,member.Enabled));
                if(!member.Enabled)journal.Set(Code,role.Key+".off","1");
            }
        if(shortfall>0)journal.Count(Code,"short",shortfall);
    }
}
