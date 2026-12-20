using System.Globalization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>A refused justice action: the HTTP-style status, a stable code and a message (the terminal's API-CONTRACT.md 5 codes).</summary>
internal sealed class JusticeActionException(int status,string code,string message,IReadOnlyDictionary<string,long>? details=null) : Exception(message)
{
    internal int Status{get;}=status;
    internal string Code{get;}=code;
    internal IReadOnlyDictionary<string,long>? Details{get;}=details;
}

/// <summary>
/// Frontier justice slice 2 actions (FRONTIER-JUSTICE-DESIGN.md 3.5, 3.6, 9.2): claim payment, disputes and /justice convert. Same names and shapes as
/// the terminal branch's NativeJusticeActions (development), merged here in rs93: the terminal's claim actions queue through the same <see cref="Queue"/>.
/// <para>Payment is queued, never applied in flight (EVIDENCE, TEST-CHEATS.md "Why credits wait", the /squadron rule of CHAT-COMMANDS.md): the client
/// sends its own finalCredits with every purchase and the server compares them with its balance, so a balance changed while the commander flies makes
/// later purchases 409 until the client reloads the commander. <see cref="Queue"/> checks and records the payment; <see cref="Settle"/> moves the
/// credits at the first data call made from the main menu (the window the squadron bank transfer uses), in that call's transaction.</para>
/// Every check happens before the first change, and a refusal throws <see cref="JusticeActionException"/>, so the caller's transaction writes nothing.
/// </summary>
internal static class NativeJusticeActions
{
    internal const string Damages="damages",Lawyer="lawyer";
    /// <summary>Slice 4 payment modes of a summons (NativeJusticePayment.Mode): bail, and the payment that clears a refusal.</summary>
    internal const string Bail="bail",Refusal="refusal";
    /// <summary>POLICY: 5 % transfer fee for a payment queued while not docked (design 3.5).</summary>
    internal const decimal RemotePaymentFee=0.05m;
    /// <summary>The lawyer (owner override of design 6.2, the terminal branch's names): owed x 1.25 + 10,000, no transfer fee; notoriety -1 per full
    /// 25,000 of the premium (0.25 x owed + 10,000), at most 3 (development CONCEPT.md 6).</summary>
    internal const decimal LawyerMarkup=0.25m;
    internal const long LawyerFee=10_000,LawyerNotorietyStep=25_000;
    internal const int LawyerNotorietyMax=3,LawyerNotorietyMinKill=1;
    internal static long Fee(long amount)=>Round(amount*RemotePaymentFee);
    internal static bool ValidMode(string? mode)=>mode is null or Damages or Bail or Lawyer or Refusal;
    /// <summary>POLICY (design 3.6): Feudal/Patronage halve an M claim disputed within this many played seconds of opening; Theocracy waives one M
    /// claim per this many played seconds.</summary>
    internal const long FeudalWindowPlayed=2*3600,TheocracyWindowPlayed=24*3600;

    /// <summary>One line of a price, for the terminal's dialog (label in the language of the terminal request, wallet source).</summary>
    internal sealed record Line(string Label,long Amount,string Source);
    /// <summary>A price: <paramref name="Fee"/> is the transfer fee (damages) or the premium (lawyer); <paramref name="NotorietyReduction"/> only for the lawyer.</summary>
    internal sealed record Quote(string Mode,long Owed,long Fee,long Total,int NotorietyReduction=0)
    {
        internal IReadOnlyList<Line> Lines=>Mode==Lawyer
            ?[new(Tr("Сумма иска","Claim amount"),Owed,"claim.pay"),new(Tr("Наценка юриста, 25%","Lawyer markup, 25%"),Fee-LawyerFee,"claim.lawyer"),
                new(Tr("Гонорар юриста","Lawyer fee"),LawyerFee,"claim.lawyer")]
            :Fee>0?[new(Tr("Сумма иска","Claim amount"),Owed,"claim.pay"),new(Tr("Перевод из космоса, 5%","Remote transfer, 5%"),Fee,"claim.fee")]
            :[new(Tr("Сумма иска","Claim amount"),Owed,"claim.pay")];
    }
    internal sealed record QueuedPayments(IReadOnlyList<(NativeClaim Claim,Quote Quote)> Items,long Total,long Available);
    internal sealed record Settlement(IReadOnlyList<(NativeClaim Claim,long Charged)> Paid,IReadOnlyList<(ulong ClaimId,string Reason)> Skipped,long Charged,long Balance);
    /// <summary>A dispute's outcome by the claimant's government: available or the reason, the amount after, and the rule text.</summary>
    internal sealed record DisputeRule(bool Available,string? ReasonCode,string? Reason,long Before,long After,bool Waived,string? Rule);
    internal sealed record Conversion(int Converted,long Total,int Kept,bool HandinCleared,bool LastCrimeCleared,IReadOnlyList<NativeClaim> Claims);

    internal static long Owed(NativeClaim claim)=>NativeJustice.Owed(claim);
    /// <summary>The stored ledger (an absent one, from older state, starts empty).</summary>
    internal static NativeJusticeLedger Ledger(AccountState account)=>account.NativeJustice??=new();
    private static long Round(decimal value)=>(long)Math.Round(value,MidpointRounding.AwayFromZero);
    internal static bool Docked(AccountState account)=>account.NativeSave?.Snapshot is {} s&&s.Vessels.FirstOrDefault(v=>v.Id==s.CurrentVesselId)?.MarketLocation is not null;
    internal static bool Alive(AccountState account)=>account.NativeSave?.Snapshot.Alive==true&&account.NativeCombat?.Death is null;

    internal static Quote QuoteFor(NativeClaim claim,string mode,bool docked)
    {
        if(mode is not(Damages or Lawyer))throw new JusticeActionException(400,"mode_unsupported","Only damages or lawyer payment is available here.");
        var owed=Owed(claim);
        if(mode==Lawyer)
        {
            var premium=checked(Round(owed*LawyerMarkup)+LawyerFee);
            var reduction=(int)Math.Min(LawyerNotorietyMax,premium/LawyerNotorietyStep);
            if(claim.Class==NativeJustice.Attack&&claim.CrimeType.Contains("murder",StringComparison.OrdinalIgnoreCase))reduction=Math.Max(reduction,LawyerNotorietyMinKill);
            return new(Lawyer,owed,premium,checked(owed+premium),reduction);
        }
        var fee=docked?0:Round(owed*RemotePaymentFee);
        return new(Damages,owed,fee,owed+fee);
    }

    /// <summary>Why <paramref name="claim"/> cannot be paid now, or null (the terminal's reason codes, plus <c>payment_queued</c>).</summary>
    internal static (string Code,string Reason)? PayUnavailable(AccountState account,NativeClaim claim)=>
        claim.Status!=NativeJustice.Open?("claim_not_open","the claim is closed")
        :Owed(claim)<=0?("nothing_owed","nothing is owed")
        :!Alive(account)?("not_alive","you are dead; resurrect first")
        :NativeJustice.Queued(Ledger(account),claim.Id)?("payment_queued","its payment is already queued"):null;

    /// <summary>
    /// /pay: checks every claim (open, owed, alive, not queued yet) and that the credits cover the total together with the payments and the squadron
    /// deposit already queued, then queues one payment per claim with the fee decided now (docked: none; in space: 5 %). Moves no credits.
    /// The lawyer (rs93, the terminal's dialog and /pay &lt;id&gt; lawyer) is queued per claim, not on a claim a summons holds: there the lawyer pays the whole
    /// summons (<see cref="QueueSummons"/>).
    /// </summary>
    internal static QueuedPayments Queue(AccountState account,IReadOnlyList<NativeClaim> claims,string mode,long now,string source="chat")
    {
        if(claims.Count==0)throw new JusticeActionException(409,"nothing_owed","you have no open claim to pay");
        foreach(var claim in claims)
            if(PayUnavailable(account,claim) is var (code,reason))
                throw new JusticeActionException(409,code,"claim #"+claim.Id.ToString(CultureInfo.InvariantCulture)+": "+reason);
        var docked=Docked(account);var ledger=Ledger(account);
        if(mode==Lawyer&&claims.FirstOrDefault(claim=>NativeJusticeSummons.Pinned(ledger,claim.Id)) is {} held)
            throw new JusticeActionException(409,"summons_open","claim #"+held.Id.ToString(CultureInfo.InvariantCulture)+" is held by a summons: the lawyer pays the whole summons (/pay lawyer)");
        var items=claims.Select(claim=>(Claim:claim,Quote:QuoteFor(claim,mode,docked))).ToList();
        var total=items.Aggregate(0L,(sum,item)=>checked(sum+item.Quote.Total));
        var available=Available(account);
        if(available<total)throw new JusticeActionException(409,"insufficient_credits","not enough credits",
            new Dictionary<string,long>{["needed"]=total,["have"]=available,["shortfall"]=total-available});
        foreach(var (claim,quote) in items)
            ledger.PendingPayments.Add(new(){ClaimId=claim.Id,Amount=quote.Owed,Fee=quote.Fee,Remote=!docked,QueuedUtc=now,Source=source,Mode=mode==Lawyer?Lawyer:null,PerClaim=mode==Lawyer});
        return new(items,total,available-total);
    }
    /// <summary>The credits left for a new payment: the balance less the queued claim payments, the queued game fine payments
    /// (<see cref="NativeFinePayments"/>), a queued squadron deposit and the shipyard contracts awaiting their charge.</summary>
    internal static long Available(AccountState account)
    {
        if(account.NativeSave is null)return 0;
        var credits=NativeStationModel.Current(account).Snapshot.Credits;
        var ledger=Ledger(account);
        var queued=checked(ledger.PendingPayments.Aggregate(0L,(sum,value)=>checked(sum+value.Amount+value.Fee))+NativeFinePayments.Held(account,ledger));
        var squadron=Math.Max(0,account.NativeProfile?.Squadron?.PendingBankTransfer??0);
        // Shipyard contracts awaiting their charge at the main menu (CARRIER-CONTRACTS.md) and queued permit purchases (docs/PERMITS.md) hold their price the same way.
        return credits-queued-squadron-NativeCarrierContractRules.Held(account)-NativePermitShop.Held(account);
    }

    /// <summary>/pay cancel: drops the queued payments, the claim payments and the game fine payments queued from the terminal; returns how many were queued.</summary>
    internal static int Cancel(AccountState account)
    {
        var ledger=Ledger(account);var count=ledger.PendingPayments.Count+ledger.PendingFines.Count;
        ledger.PendingPayments.Clear();ledger.PendingFines.Clear();return count;
    }

    /// <summary>
    /// Slice 4: /pay bail, /pay lawyer (an active summons) or /pay summons on a refused one. Checks alive, the mode against the summons' state, bail
    /// once per claim, nothing of it queued yet, and the credits (with everything already queued); then queues one entry per claim of the summons
    /// (refusal: one entry), the whole price fixed now (docked: no transfer fee), all settled together at the main menu. Moves no credits.
    /// </summary>
    internal static QueuedPayments QueueSummons(AccountState account,NativeSummons summons,string mode,long now)
    {
        var ledger=Ledger(account);
        if(!Alive(account))throw new JusticeActionException(409,"not_alive","you are dead; resurrect first");
        var claims=mode==Refusal?ledger.Claims.Where(claim=>summons.ClaimIds.Contains(claim.Id)).Take(1).ToList():NativeJusticeSummons.Claims(ledger,summons);
        if(claims.Any(claim=>NativeJustice.Queued(ledger,claim.Id)))throw new JusticeActionException(409,"payment_queued","a payment of this summons is already queued");
        if(mode==Bail&&claims.Any(claim=>claim.Bailed))throw new JusticeActionException(409,"bail_used","bail was already paid on these claims once");
        var docked=Docked(account);
        if(claims.Count==0||NativeJusticeSummons.PriceOf(ledger,summons,mode,!docked) is not {} price)
            throw new JusticeActionException(409,"action_unavailable",summons.Status==NativeJusticeSummons.Refused?"a refused summons is cleared with /pay summons":"this summons is not open for that payment");
        var available=Available(account);
        if(available<price.Total)throw new JusticeActionException(409,"insufficient_credits","not enough credits",
            new Dictionary<string,long>{["needed"]=price.Total,["have"]=available,["shortfall"]=price.Total-available});
        // The entries carry the whole price (amount on the claims, the fee or premium on the first) so Available counts it once.
        var items=new List<(NativeClaim,Quote)>();var left=price.Amount;var owedTotal=Math.Max(1,NativeJusticeSummons.Owed(ledger,summons));
        for(var i=0;i<claims.Count;i++)
        {
            var claim=claims[i];var amount=i==claims.Count-1?left:Math.Min(left,mode==Lawyer?Owed(claim):Round(price.Amount*(decimal)Owed(claim)/owedTotal));
            left-=amount;var fee=i==0?price.Fee:0;
            ledger.PendingPayments.Add(new(){ClaimId=claim.Id,Amount=amount,Fee=fee,Remote=!docked,QueuedUtc=now,Source="chat",Mode=mode});
            items.Add((claim,new(mode,amount,fee,amount+fee)));
        }
        return new(items,price.Total,available-price.Total);
    }

    /// <summary>
    /// The queued payments (the caller runs it only while no game session is selected: the main menu or the launch, see <see cref="Queue"/>). The queue
    /// is dropped first, so a fault never retries. Each claim is paid all or nothing, in queue order, at today's state: a claim closed meanwhile is
    /// skipped; what it owes now (a dispute may have lowered it) plus the fee rule of its queue time is charged when the credits cover it, else it is
    /// skipped and stays open. Slice 4: the entries of one summons paid by bail, lawyer or refusal settle together, all or nothing, at today's price
    /// (<see cref="NativeJusticeSummons.PriceOf"/>, the transfer fee rule of their queue time). A per-claim lawyer entry (rs93) is charged at today's
    /// lawyer price and closes its claim with settlement <c>lawyer</c> and the notoriety cut. The credits move in one commit with the claims; one
    /// payment row per paid claim. Null when nothing was queued.
    /// </summary>
    internal static Settlement? Settle(AccountState account,long now)
    {
        var ledger=Ledger(account);
        if(ledger.PendingPayments.Count==0)return null;
        var queue=ledger.PendingPayments.ToList();ledger.PendingPayments.Clear();
        if(account.NativeSave is null)return new([],queue.Select(value=>(value.ClaimId,"no local commander")).ToList(),0,0);
        var save=NativeStationModel.Current(account);var credits=save.Snapshot.Credits;
        var plan=new List<(NativeClaim Claim,long Owed,long Fee,NativeJusticePayment Queued)>();var skipped=new List<(ulong,string)>();
        var cases=new List<(NativeSummons Summons,string Mode,NativeJusticeSummons.Price Price,NativeJusticePayment First)>();
        foreach(var group in queue.Where(value=>value.Mode is not(null or Damages)&&!value.PerClaim).GroupBy(value=>(value.Mode!,NativeJusticeSummons.Of(ledger,value.ClaimId)?.Id??0)))
        {
            var first=group.First();
            var summons=ledger.Summonses.FirstOrDefault(value=>value.Id==group.Key.Item2);
            var price=summons is null?null:NativeJusticeSummons.PriceOf(ledger,summons,group.Key.Item1,first.Remote);
            if(summons is null||price is null){skipped.AddRange(group.Select(value=>(value.ClaimId,"the summons is closed")));continue;}
            if(credits<price.Total){skipped.AddRange(group.Select(value=>(value.ClaimId,"not enough credits")));continue;}
            credits-=price.Total;cases.Add((summons,group.Key.Item1,price,first));
        }
        foreach(var queued in queue.Where(value=>value.Mode is null or Damages||value.PerClaim))
        {
            var claim=ledger.Claims.FirstOrDefault(value=>value.Id==queued.ClaimId);
            var owed=claim is null?0:Owed(claim);
            if(claim is null||owed<=0){skipped.Add((queued.ClaimId,"the claim is closed"));continue;}
            var fee=queued.PerClaim?QuoteFor(claim,Lawyer,false).Fee:queued.Remote?Round(owed*RemotePaymentFee):0;
            if(credits<owed+fee){skipped.Add((queued.ClaimId,"not enough credits"));continue;}
            credits-=owed+fee;plan.Add((claim,owed,fee,queued));
        }
        if(plan.Count>0||cases.Count>0)NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        var paid=new List<(NativeClaim,long)>();
        foreach(var (summons,mode,price,first) in cases)paid.AddRange(NativeJusticeSummons.Apply(account,summons,mode,price,first.Remote,first.QueuedUtc,now));
        var notoriety=0;
        foreach(var (claim,owed,fee,queued) in plan)
        {
            // The lawyer notoriety cut reads the claim as it stands before it closes.
            if(queued.PerClaim)notoriety+=QuoteFor(claim,Lawyer,false).NotorietyReduction;
            claim.Paid=checked(claim.Paid+owed);claim.Settlement=queued.PerClaim?Lawyer:Damages;NativeJustice.Close(claim,NativeJustice.Paid,now);
            WalletRow(account,new(){ClaimId=claim.Id,Amount=owed,Fee=fee,Remote=queued.Remote,QueuedUtc=queued.QueuedUtc,SettledUtc=now,Source=queued.Source,Mode=queued.PerClaim?Lawyer:null,PerClaim=queued.PerClaim});
            paid.Add((claim,owed+fee));
            CloseSummons(account,claim,now);
        }
        if(notoriety>0)NativeNotoriety.Reduce(account,Math.Min(notoriety,NativeNotoriety.Maximum));
        return new(paid,skipped,save.Snapshot.Credits-credits,credits);
    }

    /// <summary>
    /// The payment's rows (one seam, every settled claim payment passes here): the justice ledger's own payment history (bounded), a
    /// <c>justice.payment</c> log line, and the terminal wallet (one explicit row per quote line, in «Штрафы и иски», ref claim): the amount
    /// (<c>claim.pay</c>), the transfer fee (<c>claim.fee</c>), or the lawyer's premium split into markup and fee (<c>claim.lawyer</c>).
    /// </summary>
    internal static void WalletRow(AccountState account,NativeJusticePayment row)
    {
        var id=row.ClaimId.ToString(CultureInfo.InvariantCulture);
        var name=Ledger(account).Claims.FirstOrDefault(value=>value.Id==row.ClaimId)?.ClaimantName;
        var of=": иск #"+id+(string.IsNullOrEmpty(name)?"":" ("+name+")"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        void Wallet(long amount,string source,string label)=>NativeWallet.Record(account,-amount,NativeWallet.Justice,source,label+of,new NativeWalletRef{Type="claim",Id=id});
        Wallet(row.Amount,"claim.pay",row.Mode==Bail?"Залог":row.Mode==Refusal?"Снятие отказа":"Сумма иска"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(row.Fee>0)
        {
            if(row.Mode==Lawyer&&row.Fee>=LawyerFee)
            {
                Wallet(row.Fee-LawyerFee,"claim.lawyer","Наценка юриста, 25%"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
                Wallet(LawyerFee,"claim.lawyer","Гонорар юриста"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            }
            else Wallet(row.Fee,"claim.fee","Перевод из космоса, 5%"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        }
        var payments=Ledger(account).Payments;payments.Add(row);
        if(payments.Count>NativeJusticePolicy.MaximumPayments)payments.RemoveRange(0,payments.Count-NativeJusticePolicy.MaximumPayments);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","justice.payment","Claim paid from the commander's credits.",
            new Dictionary<string,string?>{["amount"]=row.Amount.ToString(CultureInfo.InvariantCulture),["fee"]=row.Fee.ToString(CultureInfo.InvariantCulture),["source"]=row.Source});
    }

    /// <summary>The summons hook (design 6.2, slice 4): a settled or waived claim ends the summons that holds it once nothing is owed.</summary>
    private static void CloseSummons(AccountState account,NativeClaim claim,long now)=>NativeJusticeSummons.ClaimClosed(account,claim,now);

    // ---------------- disputes (design 3.6) ----------------

    /// <summary>The claimant's government for the appeal rules: stored with the claim when known; design 4.1: unknown means Corporate.</summary>
    internal static string Government(NativeClaim claim)=>string.IsNullOrEmpty(claim.Government)?"corporate":claim.Government.ToLowerInvariant();

    /// <summary>
    /// The dispute outcome by rule (no court, no randomness: the same claim, government and played time always give the same result). One dispute
    /// per claim; a refused dispute does not use it. D claims are never reduced (no rule names them) and A claims are not in the ledger.
    /// Democracy waives M and halves O; Cooperative takes 50 % off M and O; Corporate (and unknown, and powers) and Confederacy 25 % off M;
    /// Feudal and Patronage halve M within 2 h played of opening; Theocracy waives one M claim per 24 h played; Dictatorship, Communism and Prison
    /// colony hear no appeal. An O claim under a government with no O rule is refused.
    /// </summary>
    internal static DisputeRule Dispute(NativeJusticeLedger ledger,NativeClaim claim,long played)
    {
        var owed=Owed(claim);
        DisputeRule No(string code,string reason)=>new(false,code,reason,owed,owed,false,null);
        if(claim.Status!=NativeJustice.Open)return No("claim_not_open","the claim is closed");
        if(claim.Disputed)return No("dispute_used","the claim was already disputed");
        if(NativeJustice.Queued(ledger,claim.Id))return No("payment_queued","the payment is already queued; it is charged at the main menu");
        if(owed<=0)return No("nothing_owed","nothing is owed");
        if(claim.Class is not(NativeJustice.Misfire or NativeJustice.Offence))return No("class_not_disputable","doubtful fire is not disputable: no rule lowers it");
        DisputeRule Cut(decimal share,string rule){var after=owed-Round(owed*share);return new(true,null,null,owed,after,after==0,rule);}
        var misfire=claim.Class==NativeJustice.Misfire;
        DisputeRule NoOffence(string name)=>No("class_not_disputable",name+" courts lower only misfire claims, not fines");
        switch(Government(claim))
        {
            case "democracy":return misfire?Cut(1m,"Democracy: a misfire claim is waived."):Cut(0.5m,"Democracy: a fine is halved.");
            case "cooperative":return Cut(0.5m,"Cooperative: the claim is halved.");
            case "confederacy":return misfire?Cut(0.25m,"Confederacy: 25% off a misfire claim."):NoOffence("Confederacy");
            case "feudal" or "patronage":
                if(!misfire)return NoOffence(claim.Government=="patronage"?"Patronage":"Feudal");
                return played-claim.OpenedPlayed<=FeudalWindowPlayed?Cut(0.5m,"Feudal law: a misfire claim is halved within 2 h of play of opening.")
                    :No("window_passed","the dispute window closed 2 h of play after the claim opened");
            case "theocracy":
                if(!misfire)return NoOffence("Theocracy");
                return ledger.Waivers.Any(value=>value.ClaimantId==claim.ClaimantId&&played>=value.Played&&played-value.Played<TheocracyWindowPlayed)
                    ?No("waiver_used","this Theocracy forgives one misfire claim per 24 h of play")
                    :Cut(1m,"Theocracy: the first misfire claim to this faction in 24 h of play is forgiven.");
            case "dictatorship" or "communism" or "prisoncolony" or "prison colony":return No("no_appeal_government","this government hears no appeal");
            case "anarchy":return No("no_appeal_government","anarchies keep no claims");
            default:return misfire?Cut(0.25m,"Corporate: 25% off a misfire claim."):NoOffence("Corporate");
        }
    }

    /// <summary>Applies a dispute (checked by <see cref="Dispute"/> first): the claim is marked disputed and lowered (fees first, then the principal);
    /// waived at 0.</summary>
    internal static DisputeRule ApplyDispute(AccountState account,NativeClaim claim,long played,long now)
    {
        var ledger=Ledger(account);
        var rule=Dispute(ledger,claim,played);
        if(!rule.Available)throw new JusticeActionException(409,rule.ReasonCode is "claim_not_open" or "dispute_used" or "payment_queued"?rule.ReasonCode:"action_unavailable",rule.Reason!);
        var cut=rule.Before-rule.After;
        claim.Disputed=true;claim.DisputedFrom=claim.Principal;
        var fees=Math.Min(claim.Fees,cut);claim.Fees-=fees;claim.Principal=Math.Max(0,claim.Principal-(cut-fees));claim.UpdatedUtc=now;
        if(rule.Waived)
        {
            NativeJustice.Close(claim,NativeJustice.Waived,now);CloseSummons(account,claim,now);
            ledger.PendingPayments.RemoveAll(value=>value.ClaimId==claim.Id);
            if(Government(claim)=="theocracy")
            {
                ledger.LastWaivePlayed=played;
                ledger.Waivers.RemoveAll(value=>value.ClaimantId==claim.ClaimantId);
                ledger.Waivers.Add(new(){ClaimantId=claim.ClaimantId,Played=played});
                if(ledger.Waivers.Count>NativeJusticePolicy.MaximumWaivers)ledger.Waivers.RemoveRange(0,ledger.Waivers.Count-NativeJusticePolicy.MaximumWaivers);
            }
        }
        return rule;
    }

    // ---------------- /justice convert (design 9.2) ----------------

    /// <summary>
    /// Converts the game bounty rows that look like misfire assaults from before slice 1 (no murder, no fines, value at most 1,200) into one M claim
    /// of 100 cr each, due in 10 h played; removes those rows, clears a pending surrender (<c>Handin</c>) when any row was converted, and clears
    /// <c>LastCrime</c> when it names a converted faction. Runs once per commander once it converted something (a second run would turn later attack bounties into claims); a run that found nothing is not counted.
    /// Rows the full claims list cannot hold stay game bounties. Refusals: dead, or already run.
    /// </summary>
    internal static Conversion Convert(AccountState account,long now)
    {
        var ledger=Ledger(account);var combat=account.NativeCombat;
        if(ledger.ConvertedUtc is not null)throw new JusticeActionException(409,"already_converted","it already ran once");
        if(!Alive(account))throw new JusticeActionException(409,"not_alive","you are dead; resurrect first");
        var played=NativeNotoriety.Played(account);
        NativeJustice.Sweep(ledger,played,now);
        var rows=combat.Bounties.Where(row=>!row.Murder&&row.Fines==0&&row.Value is >0 and <=NativeJusticePolicy.ConvertMaximumValue).ToList();
        var converted=new List<NativeBounty>();var claims=new List<NativeClaim>();
        foreach(var row in rows)
        {
            if(ledger.Claims.Count>=NativeJusticePolicy.MaximumClaims)
            {
                var evict=ledger.Claims.FindIndex(value=>value.Status!=NativeJustice.Open&&!NativeJustice.Queued(ledger,value.Id)&&!NativeJusticeSummons.Pinned(ledger,value.Id));
                if(evict<0)break;
                ledger.Claims.RemoveAt(evict);
            }
            ledger.Sequence=checked(ledger.Sequence+1);
            var claim=new NativeClaim{Id=ledger.Sequence,Class=NativeJustice.Misfire,ClaimantId=row.FactionId,
                ClaimantName=NativeJustice.ClipName(row.FactionName.Length>0?row.FactionName:"Faction "+row.FactionId.ToString(CultureInfo.InvariantCulture)),
                JurisdictionId=row.FactionId,System=combat.LastCrime?.FactionId==row.FactionId?combat.LastCrime.System:0,CrimeType="converted",Events=1,
                OpenedPlayed=played,OpenedUtc=now,UpdatedUtc=now,DuePlayed=checked(played+NativeJusticePolicy.MisfireDuePlayed),Principal=NativeJusticePolicy.ConvertClaim,
                Status=NativeJustice.Open};
            ledger.Claims.Add(claim);claims.Add(claim);converted.Add(row);
        }
        combat.Bounties=combat.Bounties.Where(row=>!converted.Contains(row)).ToList();
        var handin=converted.Count>0&&combat.Handin is not null;if(handin)combat.Handin=null;
        var lastCrime=combat.LastCrime is {} mark&&converted.Any(row=>row.FactionId==mark.FactionId);if(lastCrime)combat.LastCrime=null;
        // Used up only when something converted (lead decision 2026-11-07): a run that finds nothing can be repeated.
        if(converted.Count>0)ledger.ConvertedUtc=now;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","justice.convert","Old misfire bounty rows converted to claims.",
            new Dictionary<string,string?>{["converted"]=converted.Count.ToString(CultureInfo.InvariantCulture),["kept"]=(rows.Count-converted.Count).ToString(CultureInfo.InvariantCulture),
                ["handin"]=handin?"cleared":"kept",["lastCrime"]=lastCrime?"cleared":"kept"});
        return new(converted.Count,converted.Aggregate(0L,(sum,row)=>checked(sum+row.Value)),rows.Count-converted.Count,handin,lastCrime,claims);
    }
}
