using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY (owner rule, 2026-11-08; CARRIER-WALLET.md "Inactivity"): the carrier simulation of a commander with no game activity for
/// <see cref="SuspendAfterDays"/> days is suspended. Every lazy catch-up (simulated NPC bar and Secure Warehouse trade, service and Redemption
/// Office income, weekly upkeep; the route hops and delivery orders of the route branch) simulates only up to <see cref="SimulationHorizon"/>;
/// the time after it is skipped, never back-filled, and the catch-up resumes from the return.
/// <para>Activity = any game data call of the account, stamped into <see cref="AccountState.LastActivityUnix"/> by <see cref="Touch"/> at most once
/// per <see cref="StampSeconds"/> (so an unchanged state still skips its write) as the LAST step of the dispatch's carrier pre-pass: every
/// catch-up of that pre-pass reads the horizon first and so still sees the previous activity. An active session never suspends.</para>
/// </summary>
internal static class NativeCarrierActivity
{
    internal const int SuspendAfterDays=30;
    internal const long SuspendAfterSeconds=SuspendAfterDays*86_400L;
    /// <summary>The activity stamp moves at most once an hour (the horizon is then at most an hour early for an active commander, never reached).</summary>
    internal const long StampSeconds=3_600;

    /// <summary>
    /// The last moment the carrier simulation of <paramref name="account"/> may reach at <paramref name="now"/>: min(now, last activity + 30 days).
    /// Last activity = <see cref="AccountState.LastActivityUnix"/>; without a stamp (state from before the rule) the latest NPC trade clock of the
    /// owned carriers stands in (every game call moved it to the call's hour); with neither, now (no suspension). Read it ONCE per pre-pass,
    /// before any catch-up moves the NPC clock (NativeCarrierManagement.Horizon).
    /// </summary>
    internal static long SimulationHorizon(AccountState account,long now)
    {
        var last=LastActivity(account);
        return last<=0?now:Math.Min(now,last>long.MaxValue-SuspendAfterSeconds?long.MaxValue:last+SuspendAfterSeconds);
    }
    /// <summary>The stamp, else the owned carriers' latest NPC trade clock (hour start), else 0.</summary>
    internal static long LastActivity(AccountState account)
    {
        if(account.LastActivityUnix>0)return account.LastActivityUnix;
        var period=account.NativeFleetCarrier?.Owned.Select(carrier=>carrier.NpcTradePeriod).DefaultIfEmpty(0).Max()??0;
        return period>0&&period<=long.MaxValue/NativeCarrierNpcTrade.PeriodSeconds?period*NativeCarrierNpcTrade.PeriodSeconds:0;
    }

    /// <summary>True when the simulation of <paramref name="account"/> is suspended at <paramref name="now"/>.</summary>
    internal static bool Suspended(AccountState account,long now)=>SimulationHorizon(account,now)<now;

    /// <summary>
    /// Game activity at <paramref name="now"/>: stamps it when there is no stamp or the stamp is <see cref="StampSeconds"/> or more behind (a clock
    /// behind the stamp keeps it). When the simulation was suspended (by the stamp or, for unstamped state, the NPC clock fallback), logs the
    /// row-free diagnostic carrier.simulation.resumed with the suspended span. Call it after the pre-pass's catch-ups.
    /// </summary>
    /// <param name="previous">The last activity the pre-pass saw (<see cref="LastActivity"/> before its catch-ups); null = read it now.</param>
    internal static void Touch(AccountState account,long now,long? previous=null)
    {
        var last=previous??LastActivity(account);
        if(last>0&&now-last>SuspendAfterSeconds&&account.NativeFleetCarrier?.Owned.Any()==true)
            OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.simulation.resumed",
                "The commander is active again: the carrier simulation resumes now (the suspended time is not back-filled).",
                new Dictionary<string,string?>{["suspendedFrom"]=(last+SuspendAfterSeconds).ToString(CultureInfo.InvariantCulture),
                    ["suspendedSeconds"]=(now-last-SuspendAfterSeconds).ToString(CultureInfo.InvariantCulture)});
        if(account.LastActivityUnix<=0||now-account.LastActivityUnix>=StampSeconds)account.LastActivityUnix=Math.Max(account.LastActivityUnix,now);
    }

    /// <summary>Logs carrier.simulation.suspended (row-free) for a catch-up that skipped <paramref name="skipped"/> units (hours or weeks) after the horizon.</summary>
    internal static void LogSuspended(ulong carrierId,string part,long skipped,long horizon,long now)
        =>OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.simulation.suspended",
            "The commander has had no game activity for "+SuspendAfterDays+" days: the carrier simulation stopped at the horizon and the time after it is skipped.",
            new Dictionary<string,string?>{["carrierId"]=carrierId.ToString(CultureInfo.InvariantCulture),["part"]=part,["skipped"]=skipped.ToString(CultureInfo.InvariantCulture),
                ["horizon"]=horizon.ToString(CultureInfo.InvariantCulture),["now"]=now.ToString(CultureInfo.InvariantCulture)});
}
