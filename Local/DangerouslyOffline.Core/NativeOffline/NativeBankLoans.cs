using System.Globalization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Loans, phase S3b (TerminalConcept CONCEPT.md 9.7.5–9.7.7; API-CONTRACT.md 4.7 loan object and the loan actions). Pure over one
/// <see cref="AccountState"/> (and the state for the bank records); callers run it inside a StateStore transaction. Every number is POLICY.
/// <list type="bullet">
/// <item>Limit = min(rank cap × history × state factor, 30 % of assets), at least 500,000. One loan at a time, 1–4 weeks, equal weekly
/// instalments, simple interest fixed when taken.</item>
/// <item>Autopay at each due time from the lending bank's deposit only (the timer runs it while nobody plays); short → the loan is overdue.</item>
/// <item>Overdue: everything due at once plus a one-time 10 % penalty (at least 50,000), no further interest; the lending deposit is set off;
/// every deposit is frozen; 50 % of every income row is garnished (<see cref="Garnish"/>, from the wallet's settle step); no new loans; the limit
/// is halved for 4 weeks after clearing; the payment mission is assigned (<see cref="NativeServerMissions"/>).</item>
/// <item>Repayment from anywhere: +2 % (at least 10,000) when not docked at the bank, none at the bank or for a sold loan.</item>
/// <item>A loan at a closed bank is sold to a collection agency: same schedule, autopay from ship credits, no remote surcharge.</item>
/// </list>
/// </summary>
internal static class NativeBankLoans
{
    internal const long MinLoan=500_000;
    internal const int MaxWeeks=4,MaxHistory=16;
    internal const double HistoryStep=0.10,HistoryMax=0.50,AssetShare=0.30,PostOverdueLimitFactor=0.5,GarnishShare=0.50,OverduePenaltyShare=0.10,RemoteSurchargeShare=0.02;
    internal const long OverduePenaltyMinimum=50_000,RemoteSurchargeMinimum=10_000,PostOverdueSeconds=4*7*86_400,WeekSeconds=7*86_400;
    internal const string Active="active",Overdue="overdue",Repaid="repaid";

    // ---------------- limit ----------------

    /// <summary>The rank cap by the highest pilot rank (combat, trade, explore): Harmless–Mostly Harmless 1 M … Elite 100 M.</summary>
    internal static long RankCap(AccountState account)
    {
        var rank=new[]{"combat","trade","explore"}.Max(ladder=>NativeBank.Rank(account,ladder));
        return rank switch{>=8=>100_000_000,>=6=>50_000_000,>=4=>20_000_000,>=2=>5_000_000,_=>1_000_000};
    }
    internal static string RankLabel(AccountState account)
    {
        var rank=new[]{"combat","trade","explore"}.Max(ladder=>NativeBank.Rank(account,ladder));
        return rank switch{>=8=>Tr("Элита","Elite"),>=6=>Tr("Опасный","Dangerous"),>=4=>Tr("Эксперт","Expert"),>=2=>Tr("Новичок","Novice"),_=>Tr("Безвредный","Harmless")};
    }
    /// <summary>Assets = ship credits + every deposit + fleet value (hulls and modules); the carrier is excluded.</summary>
    internal static long Assets(AccountState account)
    {
        var fleet=account.NativeSave?.Snapshot.Vessels.Aggregate(0L,(sum,ship)=>NativeWallet.Saturate(sum,(long)Math.Min(long.MaxValue/4,ship.Value.Hull+ship.Value.Modules)))??0;
        var deposits=(account.NativeBank?.Accounts??[]).Aggregate(0L,(sum,row)=>NativeWallet.Saturate(sum,row.Balance));
        return NativeWallet.Saturate(NativeWallet.Saturate(account.Commander.Credits,deposits),fleet);
    }
    internal sealed record Limit(long Amount,long RankCap,double HistoryFactor,double StateFactor,double PerkFactor,long AssetsCap,bool Available,string? WhyNot);
    internal static Limit LimitFor(AccountState account,NativeBank.Terms? terms,long now)
    {
        var ledger=account.NativeBank;
        var history=Math.Min(1+HistoryMax,1+HistoryStep*(ledger?.RepaidOnTime??0));
        if(ledger?.LastOverdueClearedUtc is {} cleared&&now-cleared<PostOverdueSeconds)history*=PostOverdueLimitFactor;
        if(ledger?.Loan is {State:Overdue})history=0;
        var cap=RankCap(account);var perk=terms?.Perks.Select(value=>value.Limit).DefaultIfEmpty(1).Max()??1;var state=terms?.LimitFactor??1;
        var assets=(long)Math.Floor(Assets(account)*AssetShare);
        var amount=(long)Math.Min(Math.Floor(cap*perk*history*state),assets);
        string? why=ledger?.Loan is {State:Overdue}?Tr("Кредит просрочен: новые кредиты недоступны.","The loan is overdue: no new loans.")
            :ledger?.Loan is not null?Tr("Сначала погасите текущий кредит.","Repay the current loan first.")
            :state<=0?Tr("Банк не выдаёт кредиты: в системе война.","The bank gives no loans: the system is at war.")
            :amount<MinLoan?Tr("Лимит ниже 500 000 cr.","The limit is below 500 000 cr."):null;
        return new(Math.Max(0,amount),cap,Math.Round(history,4),state,perk,assets,why is null,why);
    }

    // ---------------- loan arithmetic ----------------

    internal static long Interest(long principal,double ratePct,int weeks)=>(long)Math.Round(principal*ratePct/100*weeks,MidpointRounding.AwayFromZero);
    internal static List<NativeLoanInstalment> Schedule(long principal,long interest,int weeks,long taken)
    {
        var total=principal+interest;var weekly=total/weeks;
        return Enumerable.Range(1,weeks).Select(n=>new NativeLoanInstalment{N=n,DueUtc=taken+n*WeekSeconds,Amount=n<weeks?weekly:total-weekly*(weeks-1)}).ToList();
    }
    internal static long Scheduled(NativeBankLoan loan)=>loan.Schedule.Sum(item=>item.Amount-item.Paid);
    /// <summary>What is owed now: the unpaid schedule, plus the penalty once overdue.</summary>
    internal static long Remaining(NativeBankLoan loan)=>Scheduled(loan)+(loan.State==Overdue?loan.Penalty-loan.PenaltyPaid:0);
    /// <summary>Early payoff (not overdue): the remaining principal plus the interest of the weeks already started, less the interest paid.</summary>
    internal static long Payoff(NativeBankLoan loan,long now)
    {
        if(loan.State==Overdue)return Remaining(loan);
        var started=(int)Math.Clamp((now-loan.TakenUtc+WeekSeconds-1)/WeekSeconds,1,loan.Weeks);
        var interest=(long)Math.Round((double)loan.Interest*started/loan.Weeks,MidpointRounding.AwayFromZero);
        return Math.Min(Remaining(loan),loan.Principal-loan.PrincipalPaid+Math.Max(0,interest-loan.InterestPaid));
    }
    internal static long NextInstalment(NativeBankLoan loan)=>loan.Schedule.FirstOrDefault(item=>item.Paid<item.Amount) is {} next?next.Amount-next.Paid:0;
    internal static bool DockedAtBank(AccountState account,NativeBankLoan loan)=>NativeBank.DockedMarket(account)==loan.BankId;
    internal static long Surcharge(AccountState account,NativeBankLoan loan,long amount)=>loan.Sold||DockedAtBank(account,loan)?0
        :Math.Max(RemoteSurchargeMinimum,(long)Math.Round(amount*RemoteSurchargeShare,MidpointRounding.AwayFromZero));

    /// <summary>Splits a payment: the penalty first, then the instalments in order (each instalment's interest share in proportion). Returns the
    /// penalty, interest and principal parts.</summary>
    internal static (long Penalty,long Interest,long Principal) Apply(NativeBankLoan loan,long amount)
    {
        long penalty=0,interest=0,principal=0;
        if(loan.State==Overdue&&loan.Penalty>loan.PenaltyPaid){penalty=Math.Min(amount,loan.Penalty-loan.PenaltyPaid);loan.PenaltyPaid+=penalty;amount-=penalty;}
        var total=loan.Principal+loan.Interest;long applied=0;
        foreach(var item in loan.Schedule.Where(item=>item.Paid<item.Amount))
        {
            if(amount<=0)break;
            var part=Math.Min(amount,item.Amount-item.Paid);item.Paid+=part;amount-=part;applied+=part;
            if(item.Paid==item.Amount&&item.Status!="missed")item.Status="paid";
        }
        // The interest share is cumulative (the share of everything paid so far), so rounding never drifts: once the schedule is paid the
        // interest paid is exactly the interest and the principal paid exactly the principal.
        var paid=loan.Schedule.Sum(item=>item.Paid);
        var target=Scheduled(loan)==0||total==0?loan.Interest:(long)Math.Round((double)paid*loan.Interest/total,MidpointRounding.AwayFromZero);
        interest=Math.Clamp(target-loan.InterestPaid,0,Math.Min(applied,loan.Interest-loan.InterestPaid));
        principal=applied-interest;
        loan.InterestPaid+=interest;loan.PrincipalPaid+=principal;
        return (penalty,interest,principal);
    }
    /// <summary>The wallet rows of a payment made from ship credits (penalty, interest and surcharge: expenses; principal: a transfer).</summary>
    private static void Rows(AccountState account,NativeBankLoan loan,(long Penalty,long Interest,long Principal) parts,long surcharge)
    {
        var reference=new NativeWalletRef{Type="loan",Id=loan.Id};
        if(parts.Principal>0)NativeWallet.Record(account,-parts.Principal,NativeWallet.Bank,"loan.principal","Кредит "+loan.Id+": погашение основного долга",reference,transfer:true); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(parts.Interest>0)NativeWallet.Record(account,-parts.Interest,NativeWallet.Bank,"loan.interest","Кредит "+loan.Id+": проценты",reference); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(parts.Penalty>0)NativeWallet.Record(account,-parts.Penalty,NativeWallet.Bank,"loan.penalty","Кредит "+loan.Id+": штраф за просрочку",reference); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(surcharge>0)NativeWallet.Record(account,-surcharge,NativeWallet.Bank,"loan.surcharge","Кредит "+loan.Id+": комиссия за платёж не в банке",reference); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
    }
    private static void Debit(AccountState account,long amount)
    {
        var save=account.NativeSave!.ExportCurrent(account);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-amount}});
    }

    // ---------------- take ----------------

    /// <summary>The loan terms at the docked bank: the bank, its terms and the commander's account there; refuses with the reason otherwise.</summary>
    internal static (NativeBankRecord? Local,NativeBankPolicy.CentralBank? Central,NativeBank.Terms Terms,NativeBankAccount Account) LoanBank(DatabaseState state,AccountState account,
        ulong bankId,ITerminalNames? names,long now)
    {
        if(!NativeJusticeActions.Alive(account))throw new BankActionException(409,"not_alive",Tr("Банк недоступен, пока вы мертвы.","The bank is unavailable while you are dead."));
        if(NativeBank.DockedMarket(account)!=bankId)throw new BankActionException(409,"not_docked_at_bank",NativeBank.NotDocked(state,bankId));
        var docked=NativeBank.DockedBank(state,account,names,now)??throw new BankActionException(409,"not_docked_at_bank",NativeBank.NotDocked(state,bankId));
        if(docked.NoBank is {} none)throw new BankActionException(404,"no_bank_here",none);
        var stored=docked.Local is null?null:NativeBank.WorldBank(state,bankId)??docked.Local;
        if(stored is {Status:NativeBank.Closed})throw new BankActionException(409,"bank_closed",Tr("Банк закрыт.","The bank is closed."));
        if(stored is {Status:NativeBank.Frozen})throw new BankActionException(409,"account_frozen",Tr("Банк заморожен до следующей недельной проверки.","The bank is frozen until the next weekly review."));
        var terms=NativeBank.TermsFor(account,stored,docked.Central);
        if(terms.Refuses)throw new BankActionException(409,"bank_refuses",Tr("Банк отказывает: фракция враждебна к вам.","The bank refuses: the faction is hostile to you."));
        var row=account.NativeBank?.Accounts.FirstOrDefault(value=>value.BankId==bankId)??throw new BankActionException(409,"no_account",Tr("Сначала откройте счёт в этом банке.","Open an account at this bank first."));
        if(account.NativeBank!.Loan is {State:Overdue})throw new BankActionException(409,"loan_overdue",Tr("Кредит просрочен: новые кредиты недоступны.","The loan is overdue: no new loans."));
        if(account.NativeBank.Loan is not null)throw new BankActionException(409,"loan_active",Tr("Сначала погасите текущий кредит.","Repay the current loan first."));
        return (stored,docked.Central,terms,row);
    }
    internal sealed record Offer(ulong BankId,string BankName,long Amount,int Weeks,double RatePct,long Interest,List<NativeLoanInstalment> Schedule,Limit Limit,
        IReadOnlyList<(string Label,double Pct)> RateParts);
    internal static Offer Quote(DatabaseState state,AccountState account,ulong bankId,long amount,int weeks,ITerminalNames? names,long now)
    {
        var (local,central,terms,_)=LoanBank(state,account,bankId,names,now);
        if(weeks is <1 or >MaxWeeks)throw new BankActionException(400,"term_invalid",Tr("Срок: от 1 до 4 недель.","Term: 1 to 4 weeks."));
        if(amount<MinLoan)throw new BankActionException(400,"amount_invalid",Tr("Сумма кредита от 500 000 cr.","The loan amount starts at 500 000 cr."));
        var limit=LimitFor(account,terms,now);
        if(!limit.Available)throw new BankActionException(409,"limit_exceeded",limit.WhyNot!,new Dictionary<string,long>{["limit"]=limit.Amount});
        if(amount>limit.Amount)throw new BankActionException(409,"limit_exceeded",Tr("Лимит: ","Limit: ")+TerminalViews.Credits(limit.Amount)+" cr.",new Dictionary<string,long>{["limit"]=limit.Amount});
        var interest=Interest(amount,terms.LoanRatePct,weeks);
        return new(bankId,central?.Name??local!.Name,amount,weeks,terms.LoanRatePct,interest,Schedule(amount,interest,weeks,now),limit,terms.RateParts);
    }
    /// <summary>Disburses a quoted loan: the principal to ship credits (a transfer), the loan with its fixed rate and schedule.</summary>
    internal static NativeBankLoan Take(DatabaseState state,AccountState account,Offer offer,long now)
    {
        var central=NativeBankPolicy.CentralAt(offer.BankId);var local=NativeBank.WorldBank(state,offer.BankId);
        return Disburse(account,new NativeBankLoan{BankId=offer.BankId,BankName=offer.BankName,
            StationName=central?.Station??local?.StationName??"",SystemName=central?.SystemName??local?.SystemName??"",System=central?.System??local?.System??0,
            FactionId=local?.FactionId??0,FactionName=local?.FactionName??central?.Name??"",Principal=offer.Amount,Weeks=offer.Weeks,RatePct=offer.RatePct,TakenUtc=now,
            Interest=offer.Interest,Schedule=Schedule(offer.Amount,offer.Interest,offer.Weeks,now),State=Active,LastEvent="taken"});
    }
    /// <summary>The disbursement shared by every loan: the next loan number, the loan on the ledger, the principal to ship credits and its wallet transfer row.</summary>
    private static NativeBankLoan Disburse(AccountState account,NativeBankLoan loan)
    {
        var ledger=account.NativeBank!;
        var save=account.NativeSave!.ExportCurrent(account);
        if(save.Snapshot.Credits+loan.Principal>NativeStationModel.MaximumCredits)throw new BankActionException(409,"amount_invalid",Tr("Слишком много кредитов на борту.","Too many credits on board."));
        ledger.NextLoanNo++;
        loan.Id="L-"+ledger.NextLoanNo.ToString(CultureInfo.InvariantCulture);
        ledger.Loan=loan;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits+loan.Principal}});
        NativeWallet.Record(account,loan.Principal,NativeWallet.Bank,"loan.disburse","Кредит "+loan.Id+": выдача ("+loan.BankName+")",new NativeWalletRef{Type="loan",Id=loan.Id},transfer:true); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        return loan;
    }

    // ---------------- the 4.5 prison creditor loan ----------------

    /// <summary>The 4.5 prison loan cap (patch notes: "a loan of up to 10,000,000 Cr" when the rebuy cannot be paid).</summary>
    internal const long PrisonLoanCap=10_000_000;
    /// <summary>POLICY: the prison loan's term and weekly rate: the longest bank term at the central banks' basic loan rate (no bank, so no state,
    /// reputation or perk modifier).</summary>
    internal const int PrisonLoanWeeks=MaxWeeks;
    internal const double PrisonLoanRatePct=NativeBankPolicy.CentralBaseLoan;
    /// <summary>The creditor's name on the loan (persisted; a proper name, so the same in every language).</summary>
    internal const string PrisonCreditor="Pilots' Federation Creditor";
    /// <summary>
    /// The prison loan a 337337 commander would get for <paramref name="shortfall"/> (NativeCombatServices.Crime2Prison), or the reason there is none.
    /// Pure. POLICY (owner decision 2026-12-10): the principal is the shortfall rounded up to the bank's minimum loan (<see cref="MinLoan"/>; the bank
    /// has no amount step), so the pilot leaves prison with some credits (fuel, a Sidewinder); at most <see cref="PrisonLoanCap"/> (a shortfall that
    /// fits under the cap gets the cap when the rounding would pass it). The bank limit (rank cap, history, 30 % of assets) is not applied, the
    /// 4.5 rule replaces it. The one rule kept is one loan at a time: an active or overdue bank loan refuses it.
    /// </summary>
    internal static (long Principal,string? WhyNot) PrisonLoanFor(AccountState account,long shortfall)=>
        shortfall<=0?(0,"no-shortfall")
        :account.NativeBank?.Loan is not null?(0,"loan-exists")
        :shortfall>PrisonLoanCap?(0,"over-cap")
        :(Math.Min(PrisonLoanCap,Math.Max(shortfall,MinLoan)),null);
    /// <summary>
    /// Disburses the prison loan through the bank's loan machinery (the same record, schedule, autopay, overdue, garnish, payment mission, wallet rows
    /// and terminal views as a bank loan). POLICY: it is a creditor loan from the start (<see cref="NativeBankLoan.Sold"/> true, collector
    /// <see cref="PrisonCreditor"/>): autopay from ship credits, repayment from anywhere without the remote surcharge, the creditor sitting at the
    /// detention station (the payment mission's giver when it goes overdue).
    /// </summary>
    internal static NativeBankLoan TakePrisonLoan(AccountState account,long principal,ulong market,string stationName,ulong system,string systemName,long now)
    {
        account.NativeBank??=new();
        var interest=Interest(principal,PrisonLoanRatePct,PrisonLoanWeeks);
        return Disburse(account,new NativeBankLoan{BankId=market,BankName=PrisonCreditor,StationName=stationName,SystemName=systemName,System=system,
            FactionName=PrisonCreditor,Principal=principal,Weeks=PrisonLoanWeeks,RatePct=PrisonLoanRatePct,TakenUtc=now,Interest=interest,
            Schedule=Schedule(principal,interest,PrisonLoanWeeks,now),State=Active,Sold=true,Collector=PrisonCreditor,LastEvent="taken"});
    }

    // ---------------- pay ----------------

    internal sealed record PayQuote(string Kind,long Amount,long Surcharge,long Total,long Saving);
    internal static PayQuote QuotePay(AccountState account,NativeBankLoan loan,string kind,long? amount,long now)
    {
        var remaining=Remaining(loan);
        var basePart=kind switch
        {
            "instalment"=>loan.State==Overdue?remaining:NextInstalment(loan),
            "payoff"=>Payoff(loan,now),
            "amount"=>amount is {} value&&value>0?Math.Min(value,remaining):throw new BankActionException(400,"amount_invalid",Tr("Неверная сумма.","Invalid amount.")),
            _=>throw new BankActionException(400,"bad_request",Tr("Вид платежа: instalment, payoff или amount.","Payment kind: instalment, payoff or amount.")),
        };
        if(basePart<=0)throw new BankActionException(409,"nothing_owed",Tr("Платить не нужно.","Nothing is owed."));
        var surcharge=Surcharge(account,loan,basePart);
        return new(kind,basePart,surcharge,basePart+surcharge,kind=="payoff"?Math.Max(0,remaining-basePart):0);
    }
    /// <summary>A manual payment from ship credits (the terminal, or the payment mission's turn-in with <paramref name="mission"/> true: no surcharge).</summary>
    internal static void Pay(AccountState account,NativeBankLoan loan,PayQuote quote,long now,bool paymentMissionEnabled)
    {
        if(!NativeJusticeActions.Alive(account))throw new BankActionException(409,"not_alive",Tr("Банк недоступен, пока вы мертвы.","The bank is unavailable while you are dead."));
        var credits=account.NativeSave!.ExportCurrent(account).Snapshot.Credits;
        if(credits<quote.Total)throw new BankActionException(409,"insufficient_credits",Tr("Не хватает ","Short by ")+TerminalViews.Credits(quote.Total-credits)+" cr.",
            new Dictionary<string,long>{["needed"]=quote.Total,["have"]=credits,["shortfall"]=quote.Total-credits});
        Debit(account,quote.Total);
        if(quote.Kind=="payoff"&&loan.State!=Overdue)
        {
            // Early payoff: the schedule closes; the interest of the weeks not started is forgiven.
            var principal=Math.Clamp(loan.Principal-loan.PrincipalPaid,0,quote.Amount);var interest=quote.Amount-principal;
            loan.PrincipalPaid=loan.Principal;loan.InterestPaid+=Math.Max(0,interest);
            foreach(var item in loan.Schedule){item.Paid=item.Amount;if(item.Status!="missed")item.Status="paid";}
            Rows(account,loan,(0,Math.Max(0,interest),principal),quote.Surcharge);
        }
        else Rows(account,loan,Apply(loan,quote.Amount),quote.Surcharge);
        loan.LastEvent="paid";
        Settle(account,now,paymentMissionEnabled);
    }

    /// <summary>
    /// Garnish (CONCEPT 9.7.6), called by the wallet's settle step for each income row: while a loan is overdue, 50 % of the income (capped at the
    /// debt) leaves ship credits at once and pays the loan. Returns the amount taken (the caller writes the linked garnish row).
    /// </summary>
    internal static long Garnish(AccountState account,long income,long now)
    {
        if(account.NativeBank?.Loan is not {State:Overdue} loan||income<=0||account.NativeSave is null)return 0;
        var take=Math.Min((long)Math.Floor(income*GarnishShare),Remaining(loan));
        var credits=account.NativeSave.ExportCurrent(account).Snapshot.Credits;
        take=Math.Min(take,credits);
        if(take<=0)return 0;
        Debit(account,take);
        Apply(loan,take);loan.Garnished+=take;loan.LastEvent="garnish";
        // The payment mission follows the debt in the same transaction (only an existing one: the switch is the step's to apply).
        if(Remaining(loan)<=0){Close(account,loan,now);NativeServerMissions.Sync(account,NativeServerMissions.BankDebt,null,null,now);}
        else NativeServerMissions.Update(account,NativeServerMissions.Tag(NativeServerMissions.BankDebt,loan.Id),Remaining(loan));
        return take;
    }

    // ---------------- the timed step (autopay, overdue) ----------------

    /// <summary>
    /// Autopay at each due instalment (at its due time, also while nobody plays: the host timer): from the lending bank's deposit (a sold loan:
    /// from ship credits). A short deposit pays what it holds and makes the loan overdue. Runs inside <see cref="NativeBank.Advance"/>.
    /// </summary>
    internal static bool Step(AccountState account,long now,bool paymentMission)
    {
        if(account.NativeBank?.Loan is not {} loan)return false;
        var changed=false;
        if(loan.State==Active)
            foreach(var item in loan.Schedule.Where(item=>item.Paid<item.Amount&&item.DueUtc<=now).ToList())
            {
                var due=item.Amount-item.Paid;
                long paid;
                if(loan.Sold)
                {
                    var credits=account.NativeSave?.ExportCurrent(account).Snapshot.Credits??0;
                    paid=Math.Min(due,credits);
                    if(paid>0){Debit(account,paid);Rows(account,loan,Apply(loan,paid),0);}
                }
                else
                {
                    var deposit=account.NativeBank.Accounts.FirstOrDefault(row=>row.BankId==loan.BankId);
                    paid=Math.Min(due,deposit?.Balance??0);
                    if(paid>0){deposit!.Balance-=paid;deposit.LastChange="autopay";if(deposit.Balance==0)deposit.ZeroSinceUtc=now;Apply(loan,paid);}
                }
                loan.LastEvent="autopay";loan.LastAuto=true;changed=true;
                if(paid<due){item.Status="missed";MakeOverdue(account,loan,item.DueUtc);break;}
            }
        changed|=Settle(account,now,paymentMission);
        return changed;
    }
    /// <summary>The overdue transition (maintainer's design): acceleration, a one-time penalty, set-off of the lending deposit, frozen deposits.</summary>
    internal static void MakeOverdue(AccountState account,NativeBankLoan loan,long when)
    {
        loan.State=Overdue;loan.OverdueSinceUtc=when;loan.WasOverdue=true;loan.LastEvent="overdue";
        loan.Penalty=Math.Max(OverduePenaltyMinimum,(long)Math.Round(Scheduled(loan)*OverduePenaltyShare,MidpointRounding.AwayFromZero));
        if(!loan.Sold&&account.NativeBank!.Accounts.FirstOrDefault(row=>row.BankId==loan.BankId) is {Balance:>0} deposit)
        {
            var take=Math.Min(deposit.Balance,Remaining(loan));
            deposit.Balance-=take;deposit.LastChange="setoff";if(deposit.Balance==0)deposit.ZeroSinceUtc=when;
            Apply(loan,take);loan.SetOff+=take;
        }
    }
    /// <summary>After any loan change: a cleared loan closes (history, limit rules); the payment mission follows the debt.</summary>
    internal static bool Settle(AccountState account,long now,bool paymentMission)
    {
        if(account.NativeBank?.Loan is not {} loan)return NativeServerMissions.Sync(account,NativeServerMissions.BankDebt,null,null,now);
        if(Remaining(loan)<=0){Close(account,loan,now);return NativeServerMissions.Sync(account,NativeServerMissions.BankDebt,null,null,now)|true;}
        if(loan.State!=Overdue||!paymentMission)return NativeServerMissions.Sync(account,NativeServerMissions.BankDebt,null,null,now);
        return NativeServerMissions.Sync(account,NativeServerMissions.BankDebt,loan.Id,new NativeServerMissions.Giver(loan.System,loan.SystemName,loan.BankId,loan.StationName,
            loan.FactionId,loan.FactionName.Length>0?loan.FactionName:loan.BankName),now,Remaining(loan));
    }
    private static void Close(AccountState account,NativeBankLoan loan,long now)
    {
        var ledger=account.NativeBank!;
        if(ledger.Loan!=loan)return;
        var onTime=!loan.WasOverdue;
        if(onTime)ledger.RepaidOnTime=Math.Min(5,ledger.RepaidOnTime+1);else ledger.LastOverdueClearedUtc=now;
        ledger.History.Add(new NativeLoanHistory{LoanId=loan.Id,BankId=loan.BankId,BankName=loan.BankName,Principal=loan.Principal,InterestPaid=loan.InterestPaid,
            Early=now<loan.Schedule.Max(item=>item.DueUtc),
            Penalty=loan.PenaltyPaid,Garnished=loan.Garnished,OnTime=onTime,ClosedUtc=now,Collector=loan.Collector});
        if(ledger.History.Count>MaxHistory)ledger.History.RemoveRange(0,ledger.History.Count-MaxHistory);
        ledger.Loan=null;
    }
    /// <summary>The bank closed: a collection agency buys the loan (same schedule; autopay from ship credits; no remote surcharge).</summary>
    internal static void Sell(AccountState account,NativeBankRecord bank)
    {
        if(account.NativeBank?.Loan is not {Sold:false} loan||loan.BankId!=bank.BankId)return;
        loan.Sold=true;loan.LastEvent="sold";
        var root=bank.Name.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()??"Frontier";
        loan.Collector=(Convert.ToByte(bank.Seed.Length>=2?bank.Seed[..2]:"00",16)%3) switch{0=>root+" Recovery Agency",1=>root+" Debt Collectors",_=>"Frontier Credit Recovery"};
    }

    internal static bool Valid(NativeBankLedger ledger)=>(ledger.Loan is null||ledger.Loan is {} loan&&loan.Id is {Length:>0 and <=16}&&loan.Principal>0&&loan.Weeks is >=1 and <=MaxWeeks
            &&loan.Schedule is {} schedule&&schedule.Count==loan.Weeks&&schedule.All(item=>item is not null&&item.Paid>=0&&item.Paid<=item.Amount)&&loan.State is Active or Overdue
            &&loan.PenaltyPaid<=loan.Penalty&&double.IsFinite(loan.RatePct))
        &&ledger.History is {} history&&history.Count<=MaxHistory&&history.All(item=>item is not null);
}

/// <summary>The commander's loan (one at a time; CONCEPT.md 9.7.2).</summary>
public sealed class NativeBankLoan
{
    public string Id{get;set;}="";
    public ulong BankId{get;set;}
    public string BankName{get;set;}="";
    public string StationName{get;set;}="";
    public string SystemName{get;set;}="";
    public ulong System{get;set;}
    public ulong FactionId{get;set;}
    public string FactionName{get;set;}="";
    public long Principal{get;set;}
    public int Weeks{get;set;}
    public double RatePct{get;set;}
    public long TakenUtc{get;set;}
    public long Interest{get;set;}
    public List<NativeLoanInstalment> Schedule{get;set;}=[];
    public string State{get;set;}=NativeBankLoans.Active;
    public bool Sold{get;set;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Collector{get;set;}
    public long Penalty{get;set;}
    public long PenaltyPaid{get;set;}
    public long InterestPaid{get;set;}
    public long PrincipalPaid{get;set;}
    public long SetOff{get;set;}
    public long Garnished{get;set;}
    public long? OverdueSinceUtc{get;set;}
    public bool WasOverdue{get;set;}
    /// <summary>The last change (taken, autopay, paid, garnish, overdue, sold): the loan event's cause.</summary>
    public string LastEvent{get;set;}="";
    public bool LastAuto{get;set;}
}
public sealed class NativeLoanInstalment
{
    public int N{get;set;}
    public long DueUtc{get;set;}
    public long Amount{get;set;}
    public long Paid{get;set;}
    /// <summary>pending, paid or missed.</summary>
    public string Status{get;set;}="pending";
}
public sealed class NativeLoanHistory
{
    public string LoanId{get;set;}="";
    public ulong BankId{get;set;}
    public string BankName{get;set;}="";
    public long Principal{get;set;}
    public long InterestPaid{get;set;}
    public long Penalty{get;set;}
    public long Garnished{get;set;}
    public bool OnTime{get;set;}
    /// <summary>Repaid before the last scheduled due date.</summary>
    public bool Early{get;set;}
    public long ClosedUtc{get;set;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Collector{get;set;}
}
