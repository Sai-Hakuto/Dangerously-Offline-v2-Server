using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's side of a settlement capture (ONF-20, owner MOD "the mercenary loop"; GROUND-CONFLICT-ZONES.md "Settlement capture"; every
/// rule POLICY): an ended ground conflict-zone run gives its winner one capture point at the settlement (<see cref="NativeBgsServices.ZoneEnded"/>);
/// when that point makes the commander's side take the settlement, the commander is paid a capture bonus and reputation and gets an inbox
/// message; when the enemy takes it after a lost zone, only the message. Applied once per run (<see cref="NativeGroundZoneRecord.Settled"/>) in
/// the transaction that ended it, after the BGS write succeeded.
/// <para>POLICY payment: the bonus is credited to the commander's bond row of the winning faction (qty +1) like the zone's victory bond, with the
/// RPC0 voucherUpdate push, and is redeemed at a station. A direct credit would make the client's remembered balance differ from the server's
/// until the next load, and every later request that reports finalCredits (the automatic retreat booking first) would be refused.</para>
/// </summary>
internal static class NativeSettlementCapture
{
    /// <summary>POLICY: capture bonus by the settlement's intensity tier (Low 250,000 / Med 500,000 / High 1,000,000; unknown = Low).</summary>
    internal static long Bonus(string tier)=>tier switch{"Med"=>500_000,"High"=>1_000_000,_=>250_000};
    /// <summary>POLICY: reputation with the winning faction, the largest captured mission option nominal (2.97, stored × 1.075 like a mission turn-in).</summary>
    internal const double Reputation=2.97;
    internal const string Sender="Frontline Solutions";
    /// <summary>An ended run first seen more than this after its end (a record from before ONF-20) counts nothing.</summary>
    internal const long StaleSeconds=3600;

    /// <summary>What the commander got: the bond credited (0 when none), whether a message was stored.</summary>
    internal sealed record Reward(long Bond,bool Mailed);

    /// <summary>
    /// The commander's ended ground-zone run, once (<see cref="NativeGroundZoneRecord.Settled"/>, set in the caller's transaction): the winner's
    /// capture point and war-day zone in the BGS state (<see cref="NativeBgsServices.ZoneEnded"/>), then <see cref="Apply"/> only when that write
    /// counted the point, then one RPC0 voucherUpdate when a bonus was credited. Without the simulation, without names for both sides, or in a
    /// system the simulation does not keep (pinned documents) nothing is counted. Never throws for a failed lookup (logged). Null when nothing was counted.
    /// </summary>
    /// <param name="siteOwner">The battlesite owner's faction id of (system, market) in the served document, 0 when unknown.</param>
    internal static Reward? Settle(DatabaseState state,AccountState account,NativeBgsServices? bgs,Func<ulong,IReadOnlyList<StarsystemFaction>?> factions,
        Func<ulong,ulong,ulong> siteOwner,Func<ulong,ulong,string?> marketName,Func<ulong,string?> systemName,long now,NativeServerAdminMessages messages)
    {
        if(account.NativeCombat.GroundZone is not {Outcome.Length:>0,PlayerFaction:not 0,Settled:false} record)return null;
        // Faction wars on while their world inputs are still read (the first seconds of a session): the run stays unsettled and is settled by a later
        // transaction (within StaleSeconds), so its point and reward are not lost. Off: never true.
        if(bgs?.Waiting(state)==true)return null;
        record.Settled=true;
        // POLICY: a run is settled in the transaction that ends it; an ended run first seen much later is state from before this feature: no point.
        if(now-record.EndedAt>StaleSeconds)return null;
        // Commander statistics (RNK-05): the zone fought to its end, once per run (the Settled flag above), with or without the simulation.
        NativeCommanderStatistics.GroundZoneEnded(account,record.Tier,record.Outcome==NativeGroundZone.Won);
        if(bgs is null)return null;
        T? Read<T>(Func<T?> read,string part)
        {
            try{return read();}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("warning","economy","bgs.settlement.lookup","A settlement capture lookup failed.",new Dictionary<string,string?>{["part"]=part},error);
                return default;
            }
        }
        var table=Read(()=>factions(record.System),"factions");
        string Name(ulong id)=>id==0?"":table?.FirstOrDefault(f=>f.Id==id)?.Name??"";
        var side=Name(record.PlayerFaction);var enemy=Name(record.EnemyFaction);
        if(side.Length==0||enemy.Length==0)return null;
        var won=record.Outcome==NativeGroundZone.Won;
        var owner=Name(Read(()=>siteOwner(record.System,record.Market),"owner"));
        if(bgs.ZoneEnded(state,record.System,record.Run,record.Market,won?side:enemy,won?enemy:side,side,enemy,record.EndedAt,owner,bgs.FactionWars is null?"":account.Id) is not {} point)return null;
        Reward reward;
        // The route that ended the zone keeps its reply: a save that cannot take the reputation mail or the message is logged, not thrown.
        try{reward=Apply(account,record,point,side,enemy,Read(()=>marketName(record.System,record.Market),"market"),Read(()=>systemName(record.System),"system"),now);}
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","combat","settlement.reward.failed","The settlement capture reward could not be applied in full.",exception:error);
            return null;
        }
        if(reward.Bond>0)messages.Publish(account.NativeUserId,NativeGroundZone.VoucherUpdate);
        return reward;
    }

    /// <summary>
    /// Applies the commander's part of one capture point. A capture by the commander's side: bond row + reputation (+ the band mail) + inbox
    /// message; a capture by the enemy (a lost zone): the inbox message only; a point without a capture: nothing. Never throws for a bound that
    /// is full (the part is skipped and logged), so the route that ended the zone keeps its reply.
    /// </summary>
    internal static Reward Apply(AccountState account,NativeGroundZoneRecord record,BgsSettlementPoint point,string side,string enemy,string? settlement,string? system,long now)
    {
        if(!point.Captured)return new(0,false);
        var mine=point.Winner==side;
        long bond=0;
        if(mine)
        {
            NativeCommanderStatistics.SettlementConquered(account);
            bond=Bonus(record.Tier);
            if(!Credit(account,record,side,bond))bond=0;
            var before=NativeReputationServices.Value(account,record.PlayerFaction);
            NativeReputationServices.ApplyMissionEffect(account,record.PlayerFaction,Reputation);
            NativeReputationServices.BandMail(account,record.PlayerFaction,side,before,NativeReputationServices.Value(account,record.PlayerFaction),now);
        }
        var (subject,body)=Message(mine,point.Winner,mine?enemy:side,settlement,system,bond);
        return new(bond,Mail(account,subject,body,now,record.System,mine?record.PlayerFaction:record.EnemyFaction));
    }

    /// <summary>The bond row of the winning faction in the zone's system gets the bonus (qty +1). False (nothing changed) when a bound is full.</summary>
    private static bool Credit(AccountState account,NativeGroundZoneRecord record,string side,long bonus)
    {
        var vouchers=account.NativeCombat.Vouchers;
        var row=vouchers.SingleOrDefault(value=>value.FactionId==record.PlayerFaction&&value.Type=="bond");
        if(row is null&&vouchers.Count>=NativeCombatServices.MaximumVouchers||row is not null&&(row.Value>NativeStationModel.MaximumCredits-bonus||row.Quantity>=NativeCombatServices.MaximumQuantity))
        {
            OfflineDiagnostics.Current?.Write("warning","combat","settlement.bonus.skipped","The capture bonus would exceed the voucher bounds; it is not credited.");
            return false;
        }
        if(row is null)vouchers.Add(row=new(){FactionId=record.PlayerFaction,FactionName=side,Type="bond",IssuerSystem=record.System});
        row.Value+=bonus;row.Quantity++;
        return true;
    }

    /// <summary>The inbox message, in English (POLICY: no language preference is stored for the inbox, and the game's English font has no Cyrillic glyphs:
    /// the former Russian half reached English clients as squares, Fable audit 2026-11-12; as the bank and justice mail).</summary>
    internal static (string Subject,string Body) Message(bool mine,string winner,string loser,string? settlement,string? system,long bond)
    {
        var place=settlement is {Length:>0}?settlement:"the settlement";
        var where=system is {Length:>0}?" ("+system+")":"";
        var amount=bond.ToString("N0",CultureInfo.InvariantCulture);
        return mine
            ?($"{winner} took {place}",
                $"{winner} took {place}{where} with mercenary help. {loser} has lost the settlement."
                +(bond>0?$" Your capture bonus of {amount} CR has been added to your combat bonds with {winner}; redeem it at a station.":""))
            :($"{winner} retook {place}",
                $"{winner} retook {place}{where} from {loser}. The settlement can be won back: it remains a Frontline target while the conflict lasts.");
    }

    private static bool Mail(AccountState account,string subject,string body,long now,ulong system,ulong faction)
    {
        if(account.NativeSave is null)return false;
        try
        {
            var save=NativeStationModel.Current(account);
            var mail=NativeInboxMessage.Create(save.Inbox,Math.Max(0,now),0,subject,body) with{From=Sender,OriginSystemAddress=system==0?null:system,FactionId=faction==0?null:faction};
            NativeInboxMessage.Validate([mail]);
            NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(save.Inbox,mail)});
            return true;
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","combat","settlement.mail.failed","The settlement capture message could not be stored.",exception:error);
            return false;
        }
    }
}
