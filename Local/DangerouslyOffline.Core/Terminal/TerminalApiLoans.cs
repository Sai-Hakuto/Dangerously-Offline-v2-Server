using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Phase S3b of the terminal API: loans (API-CONTRACT.md 4.7 loan object and the loan actions; CONCEPT.md 9.7.5–9.7.7). Quotes are signed like
/// the claim quotes (per-process HMAC, 120 s, bound to the terms); taking a loan needs the commander docked at that bank with an account there;
/// paying works from anywhere (+2 %, at least 10,000, away from the bank; none for a sold loan).
/// </summary>
public sealed partial class TerminalApi
{
    private string Mac(string text)=>Convert.ToHexStringLower(HMACSHA256.HashData(quoteKey,Encoding.UTF8.GetBytes(text)))[..32];
    private static string N(long value)=>value.ToString(CultureInfo.InvariantCulture);

    // ---------------- views ----------------

    internal static JsonObject LoanObject(AccountState account,NativeBankLoan loan,long now)
    {
        var remaining=NativeBankLoans.Remaining(loan);var payoff=NativeBankLoans.Payoff(loan,now);
        var next=loan.Schedule.FirstOrDefault(item=>item.Paid<item.Amount);
        var deposit=account.NativeBank?.Accounts.FirstOrDefault(row=>row.BankId==loan.BankId)?.Balance??0;
        var source=loan.Sold?"credits":"deposit";var available=loan.Sold?account.Commander.Credits:deposit;var nextDue=next is null?0:next.Amount-next.Paid;
        return new JsonObject
        {
            ["id"]=loan.Id,["bankId"]=TerminalViews.Id(loan.BankId),["bankName"]=loan.BankName,["station"]=loan.StationName,["system"]=loan.SystemName,
            ["principal"]=loan.Principal,["weeks"]=loan.Weeks,["ratePct"]=loan.RatePct,["interest"]=loan.Interest,["takenUtc"]=TerminalViews.Utc(loan.TakenUtc),
            ["total"]=loan.Principal+loan.Interest,["paid"]=loan.PrincipalPaid+loan.InterestPaid+loan.PenaltyPaid,["remaining"]=remaining,["state"]=loan.State,
            ["sold"]=loan.Sold,["collector"]=loan.Collector,["penalty"]=loan.Penalty,
            ["schedule"]=new JsonArray(loan.Schedule.Select(item=>(JsonNode)new JsonObject{["n"]=item.N,["dueUtc"]=TerminalViews.Utc(item.DueUtc),["gameDate"]=TerminalViews.GameDate(item.DueUtc),
                ["amount"]=item.Amount,["paid"]=item.Paid,["status"]=item.Paid>=item.Amount?"paid":item.Status=="missed"?"missed":next==item?"due":"pending"}).ToArray()),
            ["autopay"]=loan.State==NativeBankLoans.Overdue?null:new JsonObject{["source"]=source,["covered"]=available>=nextDue,["shortfall"]=Math.Max(0,nextDue-available),
                ["nextDueUtc"]=next is null?null:TerminalViews.Utc(next.DueUtc),["amount"]=nextDue},
            ["payoff"]=new JsonObject{["total"]=payoff,["saving"]=Math.Max(0,remaining-payoff),["surcharge"]=NativeBankLoans.Surcharge(account,loan,payoff)},
        };
    }
    private static JsonObject? Overdue(AccountState account,NativeBankLoan? loan)=>loan is not {State:NativeBankLoans.Overdue}?null:new JsonObject
    {
        ["loanId"]=loan.Id,["since"]=loan.OverdueSinceUtc is {} since?TerminalViews.Utc(since):null,["accelerated"]=true,["penalty"]=loan.Penalty,["setOff"]=loan.SetOff,
        ["garnished"]=loan.Garnished,["remaining"]=NativeBankLoans.Remaining(loan),["garnishPct"]=(int)(NativeBankLoans.GarnishShare*100),
        ["missionId"]=account.NativeMissions.Active.FirstOrDefault(mission=>mission.ServerAssigned==NativeServerMissions.Tag(NativeServerMissions.BankDebt,loan.Id)) is {} mission
            ?TerminalViews.Id(mission.MissionId):null,
        ["station"]=loan.StationName,["system"]=loan.SystemName,
    };
    private static JsonObject LimitObject(NativeBankLoans.Limit limit,AccountState account)=>new()
    {
        ["amount"]=limit.Amount,["rankCap"]=limit.RankCap,["rankLabel"]=NativeBankLoans.RankLabel(account),["historyFactor"]=limit.HistoryFactor,["stateFactor"]=limit.StateFactor,
        ["perkFactor"]=limit.PerkFactor,["assetsCap"]=limit.AssetsCap,["available"]=limit.Available,["whyNot"]=limit.WhyNot,
    };
    /// <summary>The loan part of GET /edo/v1/bank: the loan, the limit at the docked bank (or the plain limit), the overdue block.</summary>
    private static void LoanBlock(Context c,JsonObject bank)
    {
        var loan=c.Account.NativeBank?.Loan;
        bank["loan"]=loan is null?null:LoanObject(c.Account,loan,c.Now);
        NativeBank.Terms? terms=null;
        if(NativeBank.DockedBank(c.State!,c.Account,c.Names,c.Now) is {NoBank:null} docked&&(docked.Local is not null||docked.Central is not null))
            terms=NativeBank.TermsFor(c.Account,docked.Local is null?null:NativeBank.WorldBank(c.State!,docked.Local.BankId)??docked.Local,docked.Central);
        bank["limit"]=LimitObject(NativeBankLoans.LimitFor(c.Account,terms,c.Now),c.Account);
        bank["overdue"]=Overdue(c.Account,loan);
        bank["history"]=new JsonArray((c.Account.NativeBank?.History??[]).AsEnumerable().Reverse().Select(item=>(JsonNode)History(item)).ToArray());
    }
    private static JsonObject History(NativeLoanHistory item)=>new()
    {
        ["loanId"]=item.LoanId,["bankId"]=TerminalViews.Id(item.BankId),["bankName"]=item.BankName,["principal"]=item.Principal,["interestPaid"]=item.InterestPaid,
        ["penalty"]=item.Penalty,["garnished"]=item.Garnished,["onTime"]=item.OnTime,["closedUtc"]=TerminalViews.Utc(item.ClosedUtc),["collector"]=item.Collector,
    };
    /// <summary>GET bank/loans (status=closed: the history) and bank/loans/{id} (the loan with its schedule).</summary>
    private static JsonNode? Loans(Context c,string route,IReadOnlyDictionary<string,string> query)
    {
        var ledger=c.Account.NativeBank;
        if(route=="bank/loans")
            return new JsonObject{["loan"]=ledger?.Loan is {} loan&&query.GetValueOrDefault("status")!="closed"?LoanObject(c.Account,loan,c.Now):null,
                ["history"]=new JsonArray((ledger?.History??[]).AsEnumerable().Reverse().Select(item=>(JsonNode)History(item)).ToArray())};
        var id=route["bank/loans/".Length..];
        return ledger?.Loan is {} current&&current.Id==id?LoanObject(c.Account,current,c.Now)
            :ledger?.History.FirstOrDefault(item=>item.LoanId==id) is {} closed?History(closed):null;
    }

    // ---------------- actions ----------------

    private JsonObject LoanQuoteObject(Context c,NativeBankLoans.Offer offer)
    {
        var expires=c.Now+QuoteTtl;var total=offer.Amount+offer.Interest;
        var id="lq-"+TerminalViews.Id(offer.BankId)+"-"+N(offer.Amount)+"-"+offer.Weeks+"-"+N(expires)+"-"+Mac(string.Join('|',c.AccountId,offer.BankId,offer.Amount,offer.Weeks,expires,
            offer.RatePct.ToString(CultureInfo.InvariantCulture),offer.Interest));
        return new JsonObject
        {
            ["quoteId"]=id,["expiresUtc"]=TerminalViews.Utc(expires),["bankId"]=TerminalViews.Id(offer.BankId),["bankName"]=offer.BankName,["amount"]=offer.Amount,["weeks"]=offer.Weeks,
            ["ratePct"]=offer.RatePct,["rateFixed"]=true,["rateParts"]=new JsonArray(offer.RateParts.Select(part=>(JsonNode)new JsonObject{["label"]=part.Label,["pct"]=part.Pct}).ToArray()),
            ["interest"]=offer.Interest,["total"]=total,["weekly"]=offer.Schedule[0].Amount,["creditsAfter"]=c.Account.Commander.Credits+offer.Amount,
            ["schedule"]=new JsonArray(offer.Schedule.Select(item=>(JsonNode)new JsonObject{["n"]=item.N,["dueUtc"]=TerminalViews.Utc(item.DueUtc),["gameDate"]=TerminalViews.GameDate(item.DueUtc),
                ["amount"]=item.Amount,["remainingAfter"]=total-offer.Schedule.Where(other=>other.N<=item.N).Sum(other=>other.Amount)}).ToArray()),
            ["limit"]=LimitObject(offer.Limit,c.Account),
            ["rules"]=new JsonArray(Tr("Платёж спишется сам в срок со счёта в этом банке, даже когда вы не в игре.","Each payment is charged on time from your account at this bank, even when you are not in the game."),
                Tr("Досрочное погашение: остаток долга и проценты только за начатые недели.","Early repayment: the remaining debt and interest only for the weeks begun."),
                Tr("Платить можно откуда угодно: вне банка +2% (не меньше 10 000 cr).","You can pay from anywhere: away from the bank +2% (at least 10 000 cr)."),
                Tr("Если банк закроется, долг перейдёт коллекторам на тех же условиях.","If the bank closes, the debt passes to collectors on the same terms.")),
            ["ifMissed"]=new JsonArray(Tr("весь остаток и штраф 10% (не меньше 50 000 cr) нужно оплатить сразу;","the whole remainder and a 10% penalty (at least 50 000 cr) are due at once;"),
                Tr("вклад в этом банке пойдёт в счёт долга, все вклады заморожены;","your deposit at this bank goes towards the debt, all deposits are frozen;"),
                Tr("банк забирает 50% каждого поступления, пока долг не погашен;","the bank takes 50% of every income until the debt is repaid;"),
                Tr("задание «Долг банку» нельзя отменить, оно ведёт обратно на эту станцию;","the \"Bank debt\" mission cannot be abandoned, it leads back to this station;"),
                Tr("новых кредитов не будет, а после погашения лимит вдвое меньше 4 недели.","no new loans, and after repayment the limit is halved for 4 weeks.")),
        };
    }
    private static (ulong Bank,long Amount,int Weeks) LoanInput(JsonObject input)
    {
        if(Text(input,"bankId") is not {} text||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var bank))throw new TerminalRequestException(400,"bad_request",Tr("Нужен bankId.","bankId is required."));
        if(Number(input,"amount") is not {} amount)throw new TerminalRequestException(400,"amount_invalid",Tr("Нужна сумма (amount).","An amount (amount) is required."));
        if(Number(input,"weeks") is not {} weeks)throw new TerminalRequestException(400,"term_invalid",Tr("Нужен срок (weeks).","A term (weeks) is required."));
        return (bank,amount,(int)Math.Clamp(weeks,int.MinValue,int.MaxValue));
    }
    private JsonObject LoanQuote(Context c,JsonObject input)
    {
        var (bank,amount,weeks)=LoanInput(input);
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        return LoanQuoteObject(c,NativeBankLoans.Quote(c.State!,c.Account,bank,amount,weeks,c.Names,c.Now));
    }
    private JsonObject LoanTake(Context c,JsonObject input)
    {
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        var parts=(Text(input,"quoteId")??"").Split('-');
        if(parts is not ["lq",var bankText,var amountText,var weeksText,var expiresText,var signature]||!ulong.TryParse(bankText,NumberStyles.None,CultureInfo.InvariantCulture,out var bank)
            ||!long.TryParse(amountText,NumberStyles.None,CultureInfo.InvariantCulture,out var amount)||!int.TryParse(weeksText,NumberStyles.None,CultureInfo.InvariantCulture,out var weeks)
            ||!long.TryParse(expiresText,NumberStyles.None,CultureInfo.InvariantCulture,out var expires))
            throw new TerminalRequestException(400,"bad_request",Tr("Нужен quoteId кредита.","A loan quoteId is required."));
        var offer=NativeBankLoans.Quote(c.State!,c.Account,bank,amount,weeks,c.Names,c.Now);
        var expected=Mac(string.Join('|',c.AccountId,bank,amount,weeks,expires,offer.RatePct.ToString(CultureInfo.InvariantCulture),offer.Interest));
        var code=expires<c.Now?"quote_expired":!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature),Encoding.ASCII.GetBytes(expected))?"quote_changed"
            :Number(input,"expectedTotal") is {} total&&total!=offer.Amount+offer.Interest?"quote_changed":null;
        if(code is not null)throw new TerminalRequestException(409,code,code=="quote_expired"?Tr("Предложение устарело: подтвердите новые условия.","The offer expired: confirm the new terms."):Tr("Условия изменились: подтвердите ещё раз.","The terms changed: confirm again."),
            new JsonObject{["quote"]=LoanQuoteObject(c,offer)});
        var loan=NativeBankLoans.Take(c.State!,c.Account,offer,c.Now);
        var start=c.Account.WalletScratch!.Pending.Count-1;
        return new JsonObject{["loan"]=LoanObject(c.Account,loan,c.Now),["credits"]=c.Account.Commander.Credits,["walletSeq"]=Seqs(c,[start])};
    }
    private static NativeBankLoan CurrentLoan(Context c,string id)=>c.Account.NativeBank?.Loan is {} loan&&loan.Id==id?loan
        :throw new TerminalRequestException(404,"loan_not_found",Tr("Кредит не найден.","Loan not found."));
    private JsonObject PayQuoteObject(Context c,NativeBankLoan loan,NativeBankLoans.PayQuote quote,long? amount)
    {
        var expires=c.Now+QuoteTtl;
        var id="pq-"+loan.Id.Replace("-","",StringComparison.Ordinal)+"-"+quote.Kind+"-"+N(amount??0)+"-"+N(expires)+"-"+Mac(string.Join('|',c.AccountId,loan.Id,quote.Kind,amount??0,expires,
            quote.Amount,quote.Surcharge,NativeBankLoans.Remaining(loan)));
        var lines=new JsonArray(new JsonObject{["label"]=quote.Kind=="payoff"?Tr("Досрочное погашение","Early repayment"):quote.Kind=="instalment"?Tr("Платёж по графику","Scheduled payment"):Tr("Платёж","Payment"),["amount"]=quote.Amount});
        if(quote.Surcharge>0)lines.Add(new JsonObject{["label"]=Tr("Платёж не в банке, 2% (не меньше 10 000)","Payment away from the bank, 2% (at least 10 000)"),["amount"]=quote.Surcharge});
        return new JsonObject{["quoteId"]=id,["expiresUtc"]=TerminalViews.Utc(expires),["loanId"]=loan.Id,["kind"]=quote.Kind,["lines"]=lines,["total"]=quote.Total,
            ["remoteSurcharge"]=quote.Surcharge,["saving"]=quote.Saving,["remainingAfter"]=Math.Max(0,NativeBankLoans.Remaining(loan)-quote.Amount-quote.Saving),
            ["balanceAfter"]=c.Account.Commander.Credits-quote.Total,["affordable"]=c.Account.Commander.Credits>=quote.Total};
    }
    private JsonObject LoanPayQuote(Context c,string id,JsonObject input)
    {
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        var loan=CurrentLoan(c,id);var kind=Text(input,"kind")??"";var amount=Number(input,"amount");
        return PayQuoteObject(c,loan,NativeBankLoans.QuotePay(c.Account,loan,kind,amount,c.Now),amount);
    }
    private JsonObject LoanPay(Context c,string id,JsonObject input)
    {
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        var loan=CurrentLoan(c,id);var kind=Text(input,"kind")??"";var amount=Number(input,"amount");
        var quote=NativeBankLoans.QuotePay(c.Account,loan,kind,amount,c.Now);
        var parts=(Text(input,"quoteId")??"").Split('-');
        string? code;
        if(parts is not ["pq",var loanText,var kindText,var amountText,var expiresText,var signature]||loanText!=loan.Id.Replace("-","",StringComparison.Ordinal)||kindText!=kind
            ||amountText!=N(amount??0)||!long.TryParse(expiresText,NumberStyles.None,CultureInfo.InvariantCulture,out var expires))code="quote_changed";
        else if(expires<c.Now)code="quote_expired";
        else if(!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature),Encoding.ASCII.GetBytes(Mac(string.Join('|',c.AccountId,loan.Id,kind,amount??0,expires,quote.Amount,
            quote.Surcharge,NativeBankLoans.Remaining(loan))))))code="quote_changed";
        else code=Number(input,"expectedTotal") is {} total&&total!=quote.Total?"quote_changed":null;
        if(code is not null)throw new TerminalRequestException(409,code,code=="quote_expired"?Tr("Предложение устарело: подтвердите новую сумму.","The offer expired: confirm the new amount."):Tr("Сумма изменилась: подтвердите ещё раз.","The amount changed: confirm again."),
            new JsonObject{["quote"]=PayQuoteObject(c,loan,quote,amount)});
        var start=c.Account.WalletScratch?.Pending.Count??0;
        NativeBankLoans.Pay(c.Account,loan,quote,c.Now,c.PaymentMission);
        var count=(c.Account.WalletScratch?.Pending.Count??0)-start;
        return new JsonObject{["loan"]=c.Account.NativeBank!.Loan is {} after?LoanObject(c.Account,after,c.Now):null,["repaid"]=c.Account.NativeBank.Loan is null,
            ["charged"]=quote.Total,["surcharge"]=quote.Surcharge,["credits"]=c.Account.Commander.Credits,["walletSeq"]=Seqs(c,Enumerable.Range(start,count).ToList())};
    }
}
