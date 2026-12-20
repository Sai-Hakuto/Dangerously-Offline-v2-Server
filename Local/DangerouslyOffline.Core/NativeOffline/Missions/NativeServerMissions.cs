using System.Globalization;
using System.Security.Cryptography;

namespace DangerouslyOffline.Core;

/// <summary>
/// Server-assigned missions (ported from development 9230accf, where the bank's overdue-loan payment mission uses it; the court summons of
/// FRONTIER-JUSTICE-DESIGN.md 6.2 is the owner on this branch). A server-assigned mission is inserted into <see cref="NativeMissionLedger.Active"/>
/// through the same checks as an accept (the 20-mission cap, a fresh mission id, the ledger validation) inside the caller's StateStore transaction,
/// never by editing the state file. The client learns it from the ledger: RPC79 at login and RPC90 at each listener (EVIDENCE, owner observation
/// 2026-11-07: missions removed server-side disappear at the client's next list refresh; the server ledger is authoritative).
/// <para><b>Template: <c>Mission_AltruismCredits</c> (79935, the donation family).</b> FRONTIER-JUSTICE-DESIGN.md 6.2 compared the candidates:
/// it is the only captured family whose turn-in CHARGES credits at the giver (EVIDENCE), and a donation the commander cannot pay is refused with
/// RPC86 and stays active (EVIDENCE, MISSIONS.md). Courier pays the commander at a destination (the wrong direction); Altruism and Delivery ask for
/// cargo. So the giver is the creditor's station, the amount is the debt, and the turn-in at that station pays it.</para>
/// <para>Behaviour (<see cref="NativeMissionServices"/> routes every transition of a mission with <see cref="NativeMission.ServerAssigned"/> here, by
/// the tag's kind): the turn-in pays through the owner (no squadron boost, no influence, rank, statistics or Powerplay hooks; the owner may report a
/// flat reputation change); an abandon is accepted only when the owner says so (the summons: the refusal), every other abandon, failure and expiry is
/// refused (RPC86, the mission stays and is served again by RPC79/RPC90); the expiry is renewed while the mission lives; the owner removes it when its
/// debt is cleared by any channel.</para>
/// <para>Merged with development (rs93): the owners are dispatched by kind and the turn-in returns <see cref="Settled"/>; the bank's
/// <see cref="BankDebt"/> mission is one more case of <see cref="TurnIn"/> (no reputation change; Abandon: refused, Renewal: <see cref="Lifetime"/>).</para>
/// </summary>
internal static class NativeServerMissions
{
    internal const long Lifetime=30*86_400,Renew=7*86_400;
    /// <summary>The bank's overdue-loan payment mission (development S3b, TERMINAL-API.md 8.6): one at a time, tag <c>bank.debt:&lt;loanId&gt;</c>.</summary>
    internal const string BankDebt="bank.debt";
    /// <summary>The colony steward (NativeColonyStewardFamily, TEST only): one per finished own colony Odyssey settlement, tag <c>colony.steward:&lt;market&gt;</c>;
    /// never handed in, abandoned or expired.</summary>
    internal const string ColonySteward="colony.steward";
    internal sealed record Giver(ulong System,string SystemName,ulong Market,string MarketName,ulong Faction,string FactionName);
    /// <summary>A paid turn-in: the credits charged, and the flat reputation changes RPC87 reports (faction, system, delta).</summary>
    internal sealed record Settled(long Charged,IReadOnlyList<(ulong Faction,ulong System,double Delta)> Reputation);
    internal static string Tag(string kind,string reference)=>kind+":"+reference;
    internal static string Kind(NativeMission mission)=>mission.ServerAssigned is {} tag&&tag.IndexOf(':') is var at and >0?tag[..at]:"";
    internal static string Reference(NativeMission mission)=>mission.ServerAssigned is {} tag&&tag.IndexOf(':') is var at and >0?tag[(at+1)..]:"";

    /// <summary>
    /// Keeps exactly the wanted mission of <paramref name="kind"/>: none when <paramref name="reference"/> is null; else one, inserted when missing
    /// (when the 20-mission cap allows; retried at the next step otherwise) and carrying <paramref name="amount"/>. Returns whether the ledger changed.
    /// For a kind with one mission at a time (the bank's loan); kinds with several use <see cref="Keep"/> and <see cref="Remove"/>.
    /// </summary>
    internal static bool Sync(AccountState account,string kind,string? reference,Giver? giver,long now,long amount=0)
    {
        var ledger=account.NativeMissions;var changed=false;
        var prefix=kind+":";var wanted=reference is null?null:Tag(kind,reference);
        foreach(var stale in ledger.Active.Where(mission=>mission.ServerAssigned is {} tag&&tag.StartsWith(prefix,StringComparison.Ordinal)&&tag!=wanted).ToList())
        {ledger.Active.Remove(stale);changed=true;Log("removed",stale,null);}
        if(wanted is null||giver is null)return changed;
        return Keep(account,wanted,giver,now,amount,null).Changed|changed;
    }

    /// <summary>
    /// Keeps the mission <paramref name="tag"/>: inserted when missing (when the 20-mission cap allows; null mission otherwise, retried at the next
    /// step), carrying <paramref name="amount"/>; its expiry is <paramref name="expiry"/> when given, else renewed to <see cref="Lifetime"/> when less
    /// than <see cref="Renew"/> is left.
    /// </summary>
    internal static (NativeMission? Mission,bool Changed) Keep(AccountState account,string tag,Giver giver,long now,long amount,long? expiry,
        string family="AltruismCredits",Action<NativeMissionOffer>? shape=null)
    {
        var ledger=account.NativeMissions;var changed=false;
        var mission=ledger.Active.FirstOrDefault(value=>value.ServerAssigned==tag);
        if(mission is null)
        {
            mission=Assign(account,tag,giver,amount,expiry??now+Lifetime,now,family,shape);
            if(mission is null)return (null,false);
            changed=true;
        }
        if(mission.Offer.BaseReward!=amount)
        {
            mission.Offer.BaseReward=amount;mission.Offer.Options=[new NativeMissionOption{Credits=-amount}];changed=true;
        }
        if(expiry is {} wanted){if(mission.Offer.Expiry!=wanted){mission.Offer.Expiry=wanted;changed=true;}}
        else if(mission.Offer.Expiry-now<Renew){mission.Offer.Expiry=now+Lifetime;changed=true;}
        return (mission,changed);
    }

    /// <summary>Removes the mission <paramref name="tag"/>; returns whether it was held.</summary>
    internal static bool Remove(AccountState account,string tag)
    {
        var ledger=account.NativeMissions;
        if(ledger.Active.FirstOrDefault(value=>value.ServerAssigned==tag) is not {} mission)return false;
        ledger.Active.Remove(mission);Log("removed",mission,null);
        return true;
    }

    /// <summary>Sets the amount of an existing mission (no insert, no removal).</summary>
    internal static void Update(AccountState account,string tag,long amount)
    {
        if(account.NativeMissions.Active.FirstOrDefault(mission=>mission.ServerAssigned==tag) is not {} mission||mission.Offer.BaseReward==amount)return;
        mission.Offer.BaseReward=amount;mission.Offer.Options=[new NativeMissionOption{Credits=-amount}];
    }

    private static NativeMission? Assign(AccountState account,string tag,Giver giver,long amount,long expiry,long now,string family,Action<NativeMissionOffer>? shape)
    {
        var ledger=account.NativeMissions;
        if(ledger.Active.Count>=NativeMissionServices.MaximumActive)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","server.mission.waiting","A server-assigned mission waits for a free slot (20 held).",
                new Dictionary<string,string?>{["tag"]=tag});
            return null;
        }
        var id=ledger.LastMissionId<NativeMissionServices.FirstMissionId?NativeMissionServices.FirstMissionId:checked(ledger.LastMissionId+1);
        var offer=new NativeMissionOffer
        {
            Family=family,Expiry=expiry,BaseReward=amount,Options=[new NativeMissionOption{Credits=-amount}],
            GiverFaction=giver.Faction,GiverName=giver.FactionName,GiverMarket=giver.Market,GiverMarketName=giver.MarketName,GiverSystem=giver.System,GiverSystemName=giver.SystemName,
            Token=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),KeyId=BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)),
        };
        shape?.Invoke(offer);
        var mission=new NativeMission{MissionId=id,Accepted=now,Secret=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            ObjectiveToken=Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),Offer=offer,ServerAssigned=tag};
        ledger.Active.Add(mission);
        try{ledger.Validate();}
        catch(ArgumentException error){ledger.Active.Remove(mission);Log("refused",mission,error);return null;}
        ledger.LastMissionId=id;
        Log("assigned",mission,null);
        return mission;
    }

    // ---------------- owner dispatch (by the tag's kind) ----------------

    /// <summary>The turn-in at the giver: the owner charges the current amount. Null: refused (cannot pay, or no owner; the mission stays).</summary>
    internal static Settled? TurnIn(AccountState account,NativeMission mission,long now)=>Kind(mission) switch
    {
        NativeJusticeSummons.MissionKind=>NativeJusticeSummons.TurnIn(account,Reference(mission),now),
        BankDebt=>BankDebtTurnIn(account,mission,now),
        _=>null,
    };
    /// <summary>The bank debt turn-in (S3b): pays what the loan owes now from the credits, at the bank (no surcharge). Null: refused (no such loan,
    /// nothing owed, or the payment fails, e.g. too few credits; the mission stays).</summary>
    private static Settled? BankDebtTurnIn(AccountState account,NativeMission mission,long now)
    {
        if(account.NativeBank?.Loan is not {} loan||Tag(BankDebt,loan.Id)!=mission.ServerAssigned)return null;
        var quote=new NativeBankLoans.PayQuote("amount",NativeBankLoans.Remaining(loan),0,NativeBankLoans.Remaining(loan),0);
        if(quote.Total<=0)return null;
        try{NativeBankLoans.Pay(account,loan,quote,now,true);}
        catch(BankActionException){return null;}
        return new(quote.Total,[]);
    }
    /// <summary>An abandon: true when the owner accepts it (it has run its own hook; the caller closes the mission with RPC87), false: refused.</summary>
    internal static bool Abandon(AccountState account,NativeMission mission,INativeMissionWorld world,long now)=>Kind(mission) switch
    {
        NativeJusticeSummons.MissionKind=>NativeJusticeSummons.Abandoned(account,Reference(mission),world,now),
        _=>false,
    };
    /// <summary>Seconds a refused abandon, failure or expiry renews the expiry by (the owner's own step corrects it later).</summary>
    internal static long Renewal(NativeMission mission)=>Kind(mission) switch
    {
        NativeJusticeSummons.MissionKind=>NativeJusticeSummons.RenewalSeconds,
        _=>Lifetime,
    };
    /// <summary>An RPC79 or RPC90 reply carried the records of <paramref name="delivered"/>: each server-assigned mission among them tells its owner
    /// (the summons starts its clock).</summary>
    internal static void Served(AccountState account,IReadOnlyCollection<ulong> delivered,long now)
    {
        foreach(var mission in account.NativeMissions.Active.Where(value=>value.ServerAssigned is not null&&delivered.Contains(value.MissionId)).ToArray())
            if(Kind(mission)==NativeJusticeSummons.MissionKind)NativeJusticeSummons.Served(account,Reference(mission),now);
    }

    internal static void Log(string what,NativeMission mission,Exception? error)=>DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(error is null?"info":"warning","missions",
        "server.mission."+what,"Server-assigned mission "+what+".",new Dictionary<string,string?>{["tag"]=mission.ServerAssigned,
            ["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["amount"]=mission.Offer.BaseReward.ToString(CultureInfo.InvariantCulture)},error);
}
