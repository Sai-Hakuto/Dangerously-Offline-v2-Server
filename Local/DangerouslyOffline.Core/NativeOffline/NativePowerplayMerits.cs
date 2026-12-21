using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Powerplay 2 merits from ordinary activities of a pledged commander (PWR-03; POWERPLAY-PACK.md, "Activity merits"). Separate from the
/// personal assignments (NativePowerplayAssignments): an activity can feed an assignment and earn its own merits.
/// <para>EVIDENCE (the owner's journals 2026-10-25..11-05, one pledged commander, PowerplayMerits paired with the activity that preceded it):
/// four credit-donation turn-ins (Mission_AltruismCredits) in a system another power controls → +82 each; five on-foot murders of a power's
/// guards (crime/commit onFoot_murder with powerId) in a Fortified system of another power → +29 each (5, 49 in a Stronghold: not modelled);
/// 0 merits for: about 30 ship bounties in systems of another power, an exploration sale in a Fortified system of another power, courier,
/// salvage, scan, delivery, passenger, massacre and assassination turn-ins, and every mission, market and exploration sale in Unoccupied
/// systems where the pledged power was not present.</para>
/// <para>CONFIRMED game definitions (the Powerplay pack's powers/list activityMeritsMultipliers): acquisition 1, reinforcement 0.65,
/// undermining 1.15; 82 and 29 are consistent with round(base × 1.15) for bases 71 and 25.</para>
/// <para>INFERRED LOCAL POLICY: bounty, trade and exploration-data merits in Reinforcement and Acquisition systems,
/// round(credits / <see cref="CreditsPerMerit"/> × multiplier), at most <see cref="MaximumPerEvent"/> per event.</para>
/// <para>Awards raise the ledger's high-water mark (PeakMerits), from which NativePowerplayRanks serves the power rank; a withdrawal lowers
/// the total but not the mark, so the rank never drops. The leaderboard tier logic is not changed here (the official tier rule is unresolved).</para>
/// </summary>
internal static class NativePowerplayMerits
{
    /// <summary>CONFIRMED: the captured powers/list activityMeritsMultipliers (game definitions).</summary>
    internal const double AcquisitionMultiplier=1.0,ReinforcementMultiplier=0.65,UnderminingMultiplier=1.15;
    /// <summary>CONFIRMED: merits of one credit-donation turn-in in an Undermining system (4 of 4 samples, 1,000,000 CR donations).</summary>
    internal const long DonationMerits=82;
    /// <summary>CONFIRMED: merits of one on-foot murder of another power's guard in an Undermining system (5 of 5 samples, Fortified).</summary>
    internal const long PowerMurderMerits=29;
    /// <summary>INFERRED LOCAL POLICY: credits of bounty, sale revenue or exploration earnings per base merit.</summary>
    internal const long CreditsPerMerit=10_000;
    /// <summary>INFERRED LOCAL POLICY: cap before applying the configured rate.</summary>
    internal const long MaximumPerEvent=1_000;
    // A saved kill can outlive a change of server settings. Accept the maximum across all supported rates.
    internal const long MaximumRecordedKill=MaximumPerEvent*4;
    internal const string Bounty="bounty",Trade="trade",Exploration="exploration",Donation="donation",PowerMurder="power-murder";

    internal enum Class{None,Acquisition,Reinforcement,Undermining}

    /// <summary>
    /// The system's class for the pledged power: controlled by it → Reinforcement; controlled by another known power → Undermining; uncontrolled
    /// with the pledged power present → Acquisition; uncontrolled without it, or no local data → None (nothing counts).
    /// </summary>
    internal static Class Classify(uint pledged,NativePowerplayAssignments.Control? control)=>control switch
    {
        null=>Class.None,
        {PowerId:0} value=>value.Powers?.Contains(pledged)==true?Class.Acquisition:Class.None,
        {PowerId:var power} when power==pledged=>Class.Reinforcement,
        _=>Class.Undermining,
    };

    /// <summary>Credit-based merits (INFERRED): Reinforcement and Acquisition only (CONFIRMED 0 in Undermining), capped per event.</summary>
    internal static long Scaled(long credits,Class type)
    {
        var multiplier=type switch{Class.Reinforcement=>ReinforcementMultiplier,Class.Acquisition=>AcquisitionMultiplier,_=>0};
        if(credits<=0||multiplier<=0)return 0;
        return Math.Min(MaximumPerEvent,(long)Math.Round((double)credits/CreditsPerMerit*multiplier,MidpointRounding.AwayFromZero));
    }

    /// <summary>State before a dispatch on a counted route: balance, bounty voucher total, and whether a crime uid was already recorded.</summary>
    /// <param name="LastKill">The uid of the kill whose bounty a following clean murder may still withdraw (NativeCombatLedger.LastKill).</param>
    internal sealed record Mark(long Credits,long BountyVouchers,bool CrimeSeen,string? LastKill);
    /// <summary>LOCAL POLICY bound of the kills whose bounty merits are remembered for a later withdrawal.</summary>
    internal const int MaximumKillMerits=32;

    internal static Mark? Before(AccountState account,string path,IReadOnlyDictionary<string,string> query,Func<uint,bool> served)=>
        NativePowerplayAssignments.Pledged(account,served)&&path is NativeCombatServices.Kill or NativeCombatServices.Crime or NativeCrime2Services.Commit or NativeMarketServices.TradePath
            or NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell
        ?new(account.Commander.Credits,BountyVouchers(account),
            path==NativeCombatServices.Crime&&NativeCombatServices.CrimeReplay(account.NativeCombat,query),
            account.NativeCombat.LastKill?.Uid)
        :null;

    private static long BountyVouchers(AccountState account)=>account.NativeCombat.Vouchers.Where(value=>value.Type=="bounty").Sum(value=>value.Value);

    /// <summary>
    /// Merits of a succeeded dispatch, once per business event, in the dispatch's own state transaction: npc/kill = the bounty value it newly
    /// credited (a retransmitted kill uid credits nothing); market/trade sell = the committed sale's profit (<paramref name="sale"/>: revenue
    /// minus the sold units' purchase value, so buying and selling back earns nothing; black-market sales excluded, no evidence); survey
    /// sell/multisell = the balance increase (sold data leaves the ledger); crime/commit = a newly recorded onFoot_murder uid naming another
    /// known power (the only captured case; a ship murder with powerId is unobserved and awards nothing).
    /// <para>A clean murder that withdraws the bounty of the preceding kill (NativeCombatServices, LastKill) also takes back that kill's merits,
    /// so both orders of the kill and its clean murder end with the same merits (a murder first leaves the kill without a bounty).</para>
    /// <paramref name="current"/> is the commander's system after the dispatch. Never throws and never changes the reply.
    /// </summary>
    internal static void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,Mark? mark,
        ulong current,Func<ulong,NativePowerplayAssignments.Control?> control,long now,NativeBgsServices.Sale? sale=null)
    {
        if(mark is null||reply.Status is <200 or >=300||account.NativePowerplay is not {PowerId:>0} ledger||current==0)return;
        try
        {
            if(path==NativeCombatServices.Crime&&mark.LastKill is {} withdrawn&&account.NativeCombat.LastKill?.Uid!=withdrawn
                &&BountyVouchers(account)<mark.BountyVouchers)Reverse(account,withdrawn,now);
            var earned=account.Commander.Credits-mark.Credits;
            (string Activity,Func<Class,long> Merits)? credit=path switch
            {
                NativeCombatServices.Kill=>(Bounty,type=>Scaled(BountyVouchers(account)-mark.BountyVouchers,type)),
                NativeMarketServices.TradePath when query.GetValueOrDefault("transactionType")=="sell"&&sale is {BlackMarket:false,SearchRescue:false} sold
                    =>(Trade,type=>Scaled(Math.Max(0,sold.Revenue-sold.Cost),type)),   // INFERRED: a rescue handover earns no merits (no change around the 1 captured handover)
                NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell=>(Exploration,type=>Scaled(earned,type)),
                NativeCrime2Services.Commit when reply.CrimeBooked is {} booking&&booking.System==current&&booking.RivalKill(ledger.PowerId)
                    =>(PowerMurder,type=>type==Class.Undermining?PowerMurderMerits:0),
                NativeCombatServices.Crime when !mark.CrimeSeen&&query.GetValueOrDefault("uid") is {} uid&&account.NativeCombat.RecentCrimes.Contains(uid)
                    &&string.Equals(query.GetValueOrDefault("crimeType"),"onFoot_murder",StringComparison.OrdinalIgnoreCase)
                    &&uint.TryParse(query.GetValueOrDefault("powerId"),NumberStyles.None,CultureInfo.InvariantCulture,out var power)
                    &&power!=ledger.PowerId&&NativePowerplayAssignments.PowerIds.Contains(power)=>(PowerMurder,type=>type==Class.Undermining?PowerMurderMerits:0),
                _=>null,
            };
            if(credit is not {} value)return;
            var merits=value.Merits(Classify(ledger.PowerId,control(current)));
            if(merits<=0)return;
            merits=Award(account,value.Activity,merits,now);
            // The kill's bounty is final only once its clean murder can no longer withdraw it: remember the merits per kill uid (bounded).
            if(path==NativeCombatServices.Kill&&account.NativeCombat.LastKill?.Uid is {} kill)
            {
                ledger.KillMerits.RemoveAll(row=>row.Uid==kill);
                ledger.KillMerits.Add(new(){Uid=kill,Merits=merits,Turn=ledger.Turn});
                if(ledger.KillMerits.Count>MaximumKillMerits)ledger.KillMerits.RemoveRange(0,ledger.KillMerits.Count-MaximumKillMerits);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.merits.failed","Powerplay activity merits were not recorded.",exception:error);
        }
    }

    /// <summary>
    /// A paid mission turn-in (NativeMissionServices.TurnIn, after the mission left the ledger in the same transaction, so a retransmitted
    /// turn-in finds no mission and awards nothing). Only a credit donation in an Undermining system counts (CONFIRMED 82); every other
    /// family and class awards nothing (CONFIRMED zeroes for the captured families; the rest unobserved). Never throws.
    /// </summary>
    internal static void MissionTurnedIn(AccountState account,NativeMissionFamily family,INativeMissionWorld world,ulong system,long now)
    {
        try
        {
            if(family is not NativeDonationFamily||account.NativePowerplay is not {PowerId:>0} ledger||!world.ServesPower(ledger.PowerId))return;
            var type=Classify(ledger.PowerId,world.PowerplayControl(system));
            if(type==Class.Undermining)Award(account,Donation,DonationMerits,now);
            // POLICY kind (§0 D15): a donation turn-in is the "Complete Aid Missions" activity.
            NativePowerplayAssignments.Advance(account,"Complete Aid Missions",1,type,now);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.merits.failed","Powerplay activity merits were not recorded.",exception:error);
        }
    }

    /// <summary>Takes back the bounty merits of a kill whose bounty was withdrawn (this turn's share only while that turn is current).</summary>
    private static void Reverse(AccountState account,string uid,long now)
    {
        var ledger=account.NativePowerplay;
        if(ledger.KillMerits.FirstOrDefault(row=>row.Uid==uid) is not {} row)return;
        ledger.KillMerits.Remove(row);
        ledger.TotalMerits=Math.Max(0,ledger.TotalMerits-row.Merits);
        if(row.Turn==ledger.Turn)ledger.MeritsThisTurn=Math.Max(0,ledger.MeritsThisTurn-row.Merits);
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.merits.withdrawn","Bounty merits were taken back with the withdrawn bounty.",
            new Dictionary<string,string?>{["activity"]=Bounty,["merits"]=row.Merits.ToString(CultureInfo.InvariantCulture)});
    }

    internal static long WithRate(long merits,double rate)=>merits<=0?0:
        rate==1.0?merits:Math.Max(1,(long)Math.Round(merits*rate,MidpointRounding.AwayFromZero));

    /// <summary>
    /// The one merit award of every source (§0 D9: assignments, activities, Power Contact hand-ins): the merits × EDO_POWERPLAY_MERIT_RATE (rounded,
    /// at least 1 for a positive base) added to the total and to this turn (the ledger first brought to the current turn), both clamped. Returns the
    /// merits added (what a later withdrawal takes back).
    /// </summary>
    internal static long Award(AccountState account,string activity,long merits,long now)
    {
        if(merits<=0)return 0;
        var rate=NativePowerplayPolicy.Current.MeritRate;
        merits=WithRate(merits,rate);
        NativePowerplayAssignments.Refresh(account,now);
        var ledger=account.NativePowerplay;
        ledger.TotalMerits=Math.Min(NativePowerplayAssignments.MaximumMerits,ledger.TotalMerits+merits);
        ledger.MeritsThisTurn=Math.Min(NativePowerplayAssignments.MaximumMerits,ledger.MeritsThisTurn+merits);
        ledger.PeakMerits=ledger.RankMerits;
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.merits.awarded","Powerplay merits were awarded for an activity.",
            new Dictionary<string,string?>{["activity"]=activity,["merits"]=merits.ToString(CultureInfo.InvariantCulture),
                ["rate"]=rate.ToString(CultureInfo.InvariantCulture)});
        return merits;
    }
}
