using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The pirate kickback's daily clock (online.economy.colonyPiracy; docs COLONY-LEVELS-PIRACY-BRIEF B3), the <see cref="NativeCarrierUpkeep"/> pattern by UTC day:
/// the first sight only starts the clock; every day elapsed up to the inactivity horizon is paid, at most <see cref="ColonyPiracy.MaximumCatchUpDays"/> per
/// catch-up (older days are dropped); while the switch is off or the colony has no finished Pirate Base the clock still moves, so nothing accrues. A sector that
/// is not readable yet (the neighbour or route index still building) leaves the clock where it is, so those days are paid once it is.
/// </summary>
internal static class NativeColonyPiracyClock
{
    /// <summary>One catch-up: days elapsed, days dropped (the cap, the switch, no base), days skipped after the inactivity horizon, the daily loss and kickback,
    /// the days paid and their total.</summary>
    internal sealed record Result(long Days,long Dropped,long Suspended,double Loss,long Kickback,long Paid,long Total,bool Enabled);

    /// <summary>
    /// Moves the claim's clock to today and appends one ledger row per paid day (bounded, oldest first out). The caller credits <see cref="Result.Total"/> in
    /// the same transaction. Null when no day elapsed, on the first sight, or when <paramref name="loss"/> has no answer yet.
    /// </summary>
    internal static Result? Advance(NativeColonyClaim claim,int bases,long now,bool enabled,long? horizon,Func<double?> loss)
    {
        if(claim.Piracy?.Valid()!=true)claim.Piracy=new NativeColonyPiracy();   // a damaged record starts over
        var piracy=claim.Piracy;
        var today=NativeColonisationServices.Day(now);
        if(piracy.Day<=0){piracy.Day=today;return null;}
        if(today<=piracy.Day)return null;
        var elapsed=today-piracy.Day;
        if(!enabled||bases<=0){piracy.Day=today;return new(elapsed,elapsed,0,0,0,0,0,enabled);}
        var last=horizon is {} limit&&limit<now?Math.Max(piracy.Day,NativeColonisationServices.Day(limit)):today;
        var due=last-piracy.Day;
        if(due<=0){piracy.Day=today;return new(elapsed,0,elapsed,0,0,0,0,true);}
        if(loss() is not {} value||!double.IsFinite(value))return null;
        var paid=Math.Min(due,ColonyPiracy.MaximumCatchUpDays);
        var kickback=ColonyPiracy.Kickback(value,bases);
        for(var day=last-paid+1;day<=last;day++)
            piracy.Rows.Add(new NativeColonyPiracyRow{Day=day,Loss=(long)Math.Round(Math.Max(0,value),MidpointRounding.AwayFromZero),Kickback=kickback,Bases=ColonyPiracy.EffectiveBases(bases)});
        if(piracy.Rows.Count>NativeColonyPiracy.MaximumRows)piracy.Rows.RemoveRange(0,piracy.Rows.Count-NativeColonyPiracy.MaximumRows);
        piracy.Day=today;
        return new(elapsed,due-paid,today-last,value,kickback,paid,checked(kickback*paid),true);
    }
}
