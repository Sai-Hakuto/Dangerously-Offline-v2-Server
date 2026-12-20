using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The game's own fines and bounties (<see cref="NativeCombatLedger.Bounties"/>, with the shadow identity's rows while its ship is in use:
/// <see cref="NativeShadowBroker.Held"/>) paid from the commander terminal, by the rules <c>crime/pay</c> already applies at an Interstellar Factors
/// contact (<c>facilitator=1</c>, NativeAuxiliaryServices): the whole row of a faction, fines and bounties alike, plus the 25 % broker tithe
/// (<see cref="NativeCombatServices.BrokeredFine"/>; EVIDENCE full-20261108-114451: an activefine 400 charged 500, an activebounty 450 charged 563).
/// The terminal is a remote broker, so the presence rule of the contact (docked, or on foot at a market) is not asked; the tithe is what remote costs.
/// <para>Like the claim payments (<see cref="NativeJusticeActions.Queue"/>) nothing moves in flight: the game compares its own finalCredits with the
/// server's, so a balance changed while the commander flies makes later purchases 409 (TEST-CHEATS.md "Why credits wait"). <see cref="Queue"/> checks
/// and records; <see cref="Settle"/> pays at the first data call made from the main menu, in that call's transaction, through the same clearing step
/// as <c>crime/pay</c> (<see cref="NativeCombatServices.ClearCrimeRows"/>).</para>
/// <para>NOT applied (as at the in-game contacts, COMBAT-ROUTES.md 4d, FRONTIER-JUSTICE-DESIGN.md 8.1): the Interstellar Factors refusal of bounties while
/// notoriety is above 0 and any notoriety scaling (INFERRED from the public game, never captured); <c>crime/pay</c> has no jurisdiction rule either.</para>
/// </summary>
internal static class NativeFinePayments
{
    internal const string TerminalSource="terminal";
    /// <summary>The wallet sources: the row's face value (the <c>crime/pay</c> route's own source) and the broker's tithe.</summary>
    internal const string PaySource="crime.pay",FeeSource="crime.broker";
    internal const string BrokerLabel="Комиссия Interstellar Factors, 25%"; // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)

    /// <summary>One payable row: the game row, the broker's fee and the total charged.</summary>
    internal sealed record Item(NativeBounty Row,long Fee,long Total);
    internal sealed record QueuedFines(IReadOnlyList<Item> Items,long Total,long Available);
    internal sealed record Settlement(IReadOnlyList<(NativeBounty Row,long Charged)> Paid,IReadOnlyList<(ulong FactionId,string Name,string Reason)> Skipped,long Charged,long Balance);

    // Only confirmed penalties belong here. Preserve the original numeric route for factions.
    internal static string Key(NativeBounty row)=>(row.ReservedPart?"queued-":"")+(row.Crime2Scope switch
    {
        "power"=>"power-"+row.FactionId.ToString(CultureInfo.InvariantCulture),
        "pf"=>"pf",
        _=>row.FactionId.ToString(CultureInfo.InvariantCulture)
    });
    internal static IReadOnlyList<NativeBounty> Rows(AccountState account)
    {
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return NativeShadowBroker.Held(account);
        if(account.NativeCrime2 is not {} ledger)return [];
        List<NativeBounty> rows=[];
        void Add(string scope,ulong id,NativeCrime2Penalty penalty)
        {
            if(penalty.Fine==0&&penalty.Bounty==0)return;
            rows.Add(new NativeBounty{Crime2Scope=scope,FactionId=id,Fines=checked((long)penalty.Fine),
                Value=checked((long)penalty.Fine+(long)penalty.Bounty),SystemAddress=penalty.Systems.LastOrDefault(),
                FactionName=(scope=="power"?"Power ":"Faction ")+id.ToString(CultureInfo.InvariantCulture)});
        }
        foreach(var (id,penalty) in ledger.Factions)Add("faction",id,penalty);
        foreach(var (id,penalty) in ledger.Powers)Add("power",id,penalty);
        if(ledger.PilotsFed>0)rows.Add(new NativeBounty{Crime2Scope="pf",FactionName="Pilots' Federation",Value=checked((long)ledger.PilotsFed)});
        return rows;
    }
    internal static long Fee(long value)=>Math.Max(0,NativeCombatServices.BrokeredFine(value)-value);
    internal static Item ItemOf(NativeBounty row)
    {
        // A top-up costs the difference between the two quotes. Round the fee only once per jurisdiction.
        var fee=row.Crime2Scope=="pf"?0:Fee(row.Value+(row.AdditionalTo?.Value??0))-(row.AdditionalTo?.Fee??0);
        return new(row,fee,row.Value+fee);
    }
    private static NativeCrime2Penalty? Penalty(AccountState account,string? scope,ulong id)=>scope switch
    {
        "faction"=>account.NativeCrime2?.Factions.GetValueOrDefault(id),
        "power"=>account.NativeCrime2?.Powers.GetValueOrDefault(id),
        _=>null
    };
    private static bool CurrentApproval(AccountState account,NativeFinePayment payment)
    {
        if(payment.Crime2Scope is null)return NativeCrimeModels.Of(account)==NativeCrimeModel.Legacy;
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2||payment.QuotedFine is not {} fine||
            Penalty(account,payment.Crime2Scope,payment.FactionId) is not {} record||payment.Fee!=Fee(payment.Value))return false;
        var bounty=payment.Value-fine;
        // Pre-upgrade orders were approved only for an exact match.
        if(payment.Reservation is null)return record.Fine==(ulong)fine&&record.Bounty==(ulong)bounty;
        return payment.Reservation==record.TerminalReservation&&record.Fine>=(ulong)fine&&record.Bounty>=(ulong)bounty;
    }

    // Keep a full legal row for the game. F10 has separate actions for the reserved and the new amount.
    internal static IReadOnlyList<NativeBounty> DisplayRows(AccountState account)
    {
        var rows=Rows(account);
        if(account.NativeJustice is not {PendingFines.Count:>0}||NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return rows;
        var result=new List<NativeBounty>();
        foreach(var row in rows)
        {
            if(Queued(account,row) is not {QuotedFine:{} fine} held||row.Value<=held.Value){result.Add(row);continue;}
            result.Add(new(){FactionId=row.FactionId,FactionName=row.FactionName,Crime2Scope=row.Crime2Scope,SystemAddress=row.SystemAddress,
                Value=row.Value-held.Value,Fines=row.Fines-fine,AdditionalTo=held});
            result.Add(new(){FactionId=row.FactionId,FactionName=row.FactionName,Crime2Scope=row.Crime2Scope,SystemAddress=row.SystemAddress,
                Value=held.Value,Fines=fine,ReservedPart=true});
        }
        return result;
    }
    internal static List<NativeFinePayment> Pending(AccountState account)=>NativeJusticeActions.Ledger(account).PendingFines;
    internal static NativeFinePayment? Queued(AccountState account,NativeBounty row)=>row.AdditionalTo!=null?null:account.NativeJustice?.PendingFines
        .FirstOrDefault(value=>value.FactionId==row.FactionId&&value.Crime2Scope==row.Crime2Scope&&CurrentApproval(account,value));
    /// <summary>The credits the queued fine payments hold (counted by <see cref="NativeJusticeActions.Available"/>).</summary>
    internal static long Held(AccountState account,NativeJusticeLedger ledger)=>ledger.PendingFines.Where(p=>CurrentApproval(account,p))
        .Aggregate(0L,(sum,value)=>checked(sum+value.Value+value.Fee));

    /// <summary>Why the commander cannot pay now, whatever the row (English reason for the chat and the log), or null.</summary>
    internal static (string Code,string Reason)? Blocked(AccountState account)=>
        !NativeJusticeActions.Alive(account)?("not_alive","you are dead; resurrect first")
        :account.NativeCombat.Handin is not null?("surrender_pending","you surrendered: the detention settles every bounty")
        :null;
    /// <summary>Why <paramref name="row"/> cannot be paid now, or null.</summary>
    internal static (string Code,string Reason)? Unavailable(AccountState account,NativeBounty? row)=>
        Blocked(account) is {} blocked?blocked
        :row is null||row.Value<=0?("nothing_owed","nothing is owed to this faction")
        :row.Crime2Scope=="pf"?("record_cleaner","visit a Record Cleaner")
        :Queued(account,row) is not null?("payment_queued","its payment is already queued"):null;

    /// <summary>
    /// Queues the payment of these factions' rows: every row must be payable (alive, no surrender pending, owed, not queued yet) and the credits must
    /// cover the total together with everything already queued (claims, fines, a squadron deposit). The fee is fixed now. Moves no credits.
    /// </summary>
    internal static QueuedFines Queue(AccountState account,IReadOnlyList<NativeBounty> factions,long now,string source=TerminalSource)
    {
        if(factions.Count==0)throw new JusticeActionException(409,"nothing_owed","you are not fined or wanted");
        var items=new List<Item>();
        foreach(var row in factions.DistinctBy(Key))
        {
            if(Unavailable(account,row) is var (code,reason))
                throw new JusticeActionException(409,code,row.FactionName+": "+reason);
            items.Add(ItemOf(row));
        }
        var total=items.Aggregate(0L,(sum,item)=>checked(sum+item.Total));
        var available=NativeJusticeActions.Available(account);
        if(available<total)throw new JusticeActionException(409,"insufficient_credits","not enough credits",
            new Dictionary<string,long>{["needed"]=total,["have"]=available,["shortfall"]=total-available});
        var pending=Pending(account);
        var limit=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2?2*NativeCrime2Ledger.MaximumJurisdictions:NativeCombatServices.MaximumBounties;
        var keep=pending.Where(p=>CurrentApproval(account,p)&&!items.Any(i=>i.Row.AdditionalTo==p)).ToList();
        if(keep.Count+items.Count>limit)throw new JusticeActionException(409,"action_unavailable","too many payments are queued");
        pending.Clear();pending.AddRange(keep);
        foreach(var item in items)
        {
            var row=item.Row;
            var approval=new NativeFinePayment{FactionId=row.FactionId,Value=row.Value+(row.AdditionalTo?.Value??0),
                Fee=item.Fee+(row.AdditionalTo?.Fee??0),QueuedUtc=now,Source=source,Crime2Scope=row.Crime2Scope};
            if(Penalty(account,row.Crime2Scope,row.FactionId) is {} record)
            {
                approval.QuotedFine=row.Fines+(row.AdditionalTo?.QuotedFine??0);
                record.TerminalReservation=approval.Reservation=Guid.NewGuid();
            }
            pending.Add(approval);
        }
        return new(items,total,available-total);
    }

    /// <summary>
    /// The queued fine payments, at a data call with no game session selected (beside <see cref="NativeJusticeActions.Settle"/>). The queue is dropped
    /// first, so a fault never retries. Legacy rows require the quoted value. Bound Crime2 approvals settle the confirmed
    /// components only. A paid or replaced debt is skipped. The credits move in one commit with two wallet rows per jurisdiction.
    /// </summary>
    internal static Settlement? Settle(AccountState account,long now)
    {
        var ledger=NativeJusticeActions.Ledger(account);
        if(ledger.PendingFines.Count==0)return null;
        var queue=ledger.PendingFines.ToList();ledger.PendingFines.Clear();
        List<(ulong,string,string)> SkipAll(string reason)=>queue.Select(value=>(value.FactionId,"",reason)).ToList();
        if(account.NativeSave is null)return new([],SkipAll("no local commander"),0,0);
        if(Blocked(account) is var (_,blocked))return new([],SkipAll(blocked),0,account.Commander.Credits);
        NativeShadowBroker.Sweep(account,now);   // an identity past its lifetime ends first, as at crime/pay
        var save=NativeStationModel.Current(account);var credits=save.Snapshot.Credits;
        var rows=Rows(account);
        var plan=new List<(NativeBounty Row,long Total,NativeFinePayment Queued)>();var skipped=new List<(ulong,string,string)>();
        foreach(var queued in queue)
        {
            var row=rows.FirstOrDefault(value=>value.FactionId==queued.FactionId&&value.Crime2Scope==queued.Crime2Scope);
            if(row is null||row.Value<=0){skipped.Add((queued.FactionId,"","it was already paid or cleared"));continue;}
            if(!CurrentApproval(account,queued)||queued.Crime2Scope is null&&(row.Value!=queued.Value||queued.Fee!=Fee(row.Value)))
            {skipped.Add((row.FactionId,row.FactionName,"the amount changed to "+NativeJustice.Credits(row.Value)+" since you queued it"));continue;}
            // Rows() produces detached projections for Crime2. Never change the underlying debt until the debit commits.
            if(queued.Crime2Scope!=null){row.Value=queued.Value;row.Fines=queued.QuotedFine!.Value;}
            var total=NativeCombatServices.BrokeredFine(row.Value);
            if(credits<total){skipped.Add((row.FactionId,row.FactionName,"not enough credits"));continue;}
            credits-=total;plan.Add((row,total,queued));
        }
        if(plan.Count==0)return new([],skipped,0,credits);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        var crime2=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
        if(!crime2)NativeCombatServices.ClearCrimeRows(account,plan.Select(item=>item.Row.FactionId).ToList());
        foreach(var (row,total,queued) in plan)
        {
            var id=row.FactionId.ToString(CultureInfo.InvariantCulture);
            var of=row.FactionName.Length>0?": "+row.FactionName:"";
            var reference=new NativeWalletRef{Type=row.Crime2Scope??"faction",Id=id};
            NativeWallet.Record(account,-row.Value,NativeWallet.Justice,PaySource,"Оплата штрафов и наград за голову"+of,reference); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            NativeWallet.Record(account,-(total-row.Value),NativeWallet.Justice,FeeSource,BrokerLabel+of,new NativeWalletRef{Type=reference.Type,Id=id});
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","justice.fine.payment","Game fine or bounty paid from the terminal queue.",
                new Dictionary<string,string?>{["value"]=row.Value.ToString(CultureInfo.InvariantCulture),["fee"]=(total-row.Value).ToString(CultureInfo.InvariantCulture),
                    ["kind"]=row.Value>row.Fines?"bounty":"fine",["source"]=queued.Source});
        }
        var result=new Settlement(plan.Select(item=>(item.Row,item.Total)).ToList(),skipped,save.Snapshot.Credits-credits,credits);
        if(crime2)
        {
            // Mutate the confirmed maps only after the fallible commit and wallet work.
            var crime=account.NativeCrime2!;
            foreach(var (row,_,_) in plan)
            {
                var map=row.Crime2Scope=="power"?crime.Powers:crime.Factions;
                var record=map[row.FactionId];
                record.Fine-=(ulong)row.Fines;
                record.Bounty-=(ulong)(row.Value-row.Fines);
                record.TerminalReservation=null;
                if(record.Fine==0&&record.Bounty==0)map.Remove(row.FactionId);
            }
        }
        return result;
    }
}

/// <summary>A game fine or bounty payment queued from the terminal (<see cref="NativeFinePayments"/>), settled at the next main-menu call.</summary>
public sealed class NativeFinePayment
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Reservation{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Crime2Scope{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? QuotedFine{get;set;}
    /// <summary>The jurisdiction faction whose whole row is paid.</summary>
    public ulong FactionId{get;set;}
    /// <summary>Approved face value. A bound Crime2 payment can settle this portion of a larger debt.</summary>
    public long Value{get;set;}
    /// <summary>Broker fee fixed on confirmation, rounded once for the combined approved amount.</summary>
    public long Fee{get;set;}
    public long QueuedUtc{get;set;}
    /// <summary>Where it came from: "terminal".</summary>
    public string Source{get;set;}=NativeFinePayments.TerminalSource;
}
