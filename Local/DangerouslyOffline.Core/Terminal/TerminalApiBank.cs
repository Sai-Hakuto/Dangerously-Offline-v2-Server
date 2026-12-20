using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Phase S3a of the terminal API: the bank read and the account actions (API-CONTRACT.md 4.7 and the bank actions; CONCEPT.md 3.7, 5.4, 9.7).
/// The read runs as a transaction so the bank's weekly step (<see cref="NativeBank.Advance"/>) is applied first; it commits only when something
/// was due. Opening, depositing and withdrawing need the commander docked at that bank's station; reads work from anywhere.
/// </summary>
public sealed partial class TerminalApi
{
    private async Task<GameLinkReply> BankReadAsync(string accountId,ITerminalSource source)
    {
        try
        {
            return await source.UpdateAsync(state=>
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
                var now=clock();
                NativeBank.Advance(state,now,source.Names,source.PaymentMission);
                var c=new Context(account,source.Names,now,NativeNotoriety.Played(account),accountId,source.Journal,state);
                var seq=bus?.Position(accountId)??"e0:0";
                return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(now),["seq"]=seq},["data"]=Bank(c)});
            }).ConfigureAwait(false);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Error(423,"state_busy",Tr("Сервер занят, повторите.","Server busy, retry."),retryAfterMs:500);}
    }

    private static string NextRoll(long now)=>TerminalViews.Utc(NativeBank.WeekStart(NativeBank.Week(now)+1));
    private static JsonObject Risk(int badge,NativeBankRecord? bank)=>bank is null
        ?new JsonObject{["level"]="none",["label"]=Tr("ЦЕНТРАЛЬНЫЙ","CENTRAL"),["freezeP"]=0,["haircutP"]=0,["closureP"]=0}
        :new JsonObject{["level"]=NativeBankPolicy.BadgeCodes[badge],["label"]=NativeBankPolicy.BadgeLabels[badge],["freezeP"]=Math.Round(bank.FreezeP,6),
            ["haircutP"]=Math.Round(bank.HaircutP,6),["closureP"]=Math.Round(bank.ClosureP,6),["haircutLoss"]=bank.HaircutLoss};

    /// <summary>A bank object (API-CONTRACT 4.7): local (with risk and rumours) or central (with the gate and perks).</summary>
    private static JsonObject BankObject(Context c,NativeBankRecord? local,NativeBankPolicy.CentralBank? central)
    {
        var terms=NativeBank.TermsFor(c.Account,local,central);
        var parts=new JsonArray(terms.RateParts.Select(part=>(JsonNode)new JsonObject{["label"]=part.Label,["pct"]=Math.Round(part.Pct,4)}).ToArray());
        if(central is not null)
            return new JsonObject{["bankId"]=TerminalViews.Id(central.MarketId),["kind"]=NativeBank.Central,["centralId"]=central.Id,["name"]=central.Name,["code"]=central.Code,
                ["station"]=central.Station,["system"]=central.SystemName,["status"]=NativeBank.Open,["depositRatePct"]=terms.DepositRatePct,["loanRatePct"]=terms.LoanRatePct,
                ["limitFactor"]=terms.LimitFactor,["rateParts"]=parts,["risk"]=Risk(0,null),["rumours"]=new JsonArray(),
                ["gate"]=new JsonObject{["met"]=terms.GateMet,["label"]=terms.GateLabel},
                ["perks"]=new JsonArray(terms.Perks.Select(perk=>(JsonNode)new JsonObject{["label"]=perk.Label,["loanRateDelta"]=perk.Loan,["depositRateDelta"]=perk.Deposit,
                    ["limitFactor"]=perk.Limit}).ToArray())};
        var bank=local!;
        return new JsonObject{["bankId"]=TerminalViews.Id(bank.BankId),["kind"]=NativeBank.Local,["name"]=bank.Name,["code"]=bank.Code,["colour"]=bank.Colour,["trait"]=bank.Trait,
            ["persisted"]=NativeBank.WorldBank(c.State!,bank.BankId) is not null,["station"]=bank.StationName,["system"]=bank.SystemName,["faction"]=bank.FactionName,
            ["states"]=new JsonArray(bank.StateKey),["stateLabel"]=English?NativeBankPolicy.StateLabel(bank.StateKey):bank.StateLabel,["depositRatePct"]=terms.DepositRatePct,["loanRatePct"]=terms.LoanRatePct,
            ["limitFactor"]=terms.LimitFactor,["rateParts"]=parts,["risk"]=Risk(bank.Badge,bank),
            ["rumours"]=bank.Rumour is {} rumour&&!English?new JsonArray(rumour):new JsonArray(),["status"]=bank.Status,["refuses"]=terms.Refuses,["nextRollUtc"]=NextRoll(c.Now)};
    }
    private static JsonObject AccountObject(Context c,NativeBankAccount row)
    {
        var central=NativeBankPolicy.CentralAt(row.BankId);var local=NativeBank.WorldBank(c.State!,row.BankId);
        var terms=NativeBank.TermsFor(c.Account,local,central);
        var docked=NativeBank.DockedMarket(c.Account)==row.BankId;
        var status=local?.Status??NativeBank.Open;
        var whyNot=!docked?NativeBank.NotDocked(c.State!,row.BankId)+(c.Docked?"":Tr(" Сейчас: в космосе."," Now: in space."))
            :status==NativeBank.Frozen?Tr("ЗАМОРОЖЕН: до следующей недельной проверки.","FROZEN: until the next weekly check."):status==NativeBank.Closed?Tr("Банк закрыт.","The bank is closed."):null;
        var item=new JsonObject{["accountNo"]=row.AccountNo,["bankId"]=TerminalViews.Id(row.BankId),["kind"]=central is null?NativeBank.Local:NativeBank.Central,
            ["bankName"]=central?.Name??local?.Name??"",["station"]=central?.Station??local?.StationName??"",["system"]=central?.SystemName??local?.SystemName??"",
            ["balance"]=row.Balance,["insured"]=Math.Min(row.Balance,NativeBankPolicy.InsuredPerAccount),["status"]=status,["depositRatePct"]=terms.DepositRatePct,
            ["nextInterest"]=(long)Math.Floor(Math.Min(row.Balance,NativeBankPolicy.DepositInterestCap)*terms.DepositRatePct/100),["nextInterestUtc"]=NextRoll(c.Now),
            ["stateLabel"]=local is null?null:English?NativeBankPolicy.StateLabel(local.StateKey):local.StateLabel,["risk"]=Risk(local?.Badge??0,local) is var risk&&central is null?new JsonObject{["level"]=risk["level"]?.DeepClone(),["label"]=risk["label"]?.DeepClone()}:Risk(0,null),
            ["rumours"]=local?.Rumour is {} rumour&&!English?new JsonArray(rumour):new JsonArray(),["canAct"]=whyNot is null,["whyNot"]=whyNot,["opened"]=TerminalViews.Utc(row.OpenedUtc)};
        if(central is not null){item["centralId"]=central.Id;item["gate"]=new JsonObject{["met"]=terms.GateMet,["label"]=terms.GateLabel};}
        return item;
    }
    private static JsonObject Bank(Context c)
    {
        var state=c.State!;
        JsonObject local;
        var docked=NativeBank.DockedBank(state,c.Account,c.Names,c.Now);
        if(docked is null)local=new JsonObject{["docked"]=false,["label"]=Tr("Банк доступен только в доке станции.","The bank is available only when docked at a station."),["bank"]=null};
        else
        {
            var market=NativeBank.DockedMarket(c.Account);var (station,bank,central,none)=docked.Value;
            local=new JsonObject{["docked"]=true,["stationId"]=TerminalViews.Id(market),["station"]=central?.Station??station?.Name??bank?.StationName,
                ["system"]=central?.SystemName??station?.SystemName??bank?.SystemName,["bank"]=none is null&&(bank is not null||central is not null)?BankObject(c,bank,central):null,["noBank"]=none,
                ["hasAccount"]=c.Account.NativeBank?.Accounts.Any(row=>row.BankId==market)==true};
        }
        var ledger=c.Account.NativeBank;
        var result=new JsonObject
        {
            ["frozenByOverdue"]=ledger?.FrozenByOverdue==true,
            ["local"]=local,
            ["accounts"]=new JsonArray((ledger?.Accounts??[]).Select(row=>(JsonNode)AccountObject(c,row)).ToArray()),
            ["recoveries"]=new JsonArray((ledger?.Recoveries??[]).Select(value=>(JsonNode)new JsonObject{["bankId"]=TerminalViews.Id(value.BankId),["bankName"]=value.BankName,
                ["amount"]=value.Amount,["dueUtc"]=TerminalViews.Utc(NativeBank.WeekStart(value.DueWeek))}).ToArray()),
            ["totalDeposits"]=(ledger?.Accounts??[]).Aggregate(0L,(sum,row)=>NativeWallet.Saturate(sum,row.Balance)),
            ["insuredPerAccount"]=NativeBankPolicy.InsuredPerAccount,["accountLimit"]=NativeBankPolicy.MaxAccounts,["nextRollUtc"]=NextRoll(c.Now),
        };
        LoanBlock(c,result);
        return result;
    }

    // ---------------- actions ----------------

    private static JsonObject BankOpen(Context c,JsonObject input)
    {
        if(Text(input,"bankId") is not {} text||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var bankId))
            throw new TerminalRequestException(400,"bad_request",Tr("Нужен bankId.","bankId is required."));
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        var account=NativeBank.OpenAccount(c.State!,c.Account,bankId,c.Names,c.Now);
        return new JsonObject{["account"]=AccountObject(c,account)};
    }
    private static JsonObject BankMove(Context c,string accountNo,JsonObject input,bool deposit)
    {
        if(Number(input,"amount") is not {} amount)throw new TerminalRequestException(400,"amount_invalid",Tr("Нужна сумма (amount).","An amount (amount) is required."));
        NativeBank.Advance(c.State!,c.Now,c.Names,c.PaymentMission);
        var start=c.Account.WalletScratch?.Pending.Count??0;
        var row=NativeBank.Move(c.State!,c.Account,accountNo,amount,deposit,c.Now);
        var credits=c.Account.Commander.Credits;
        return new JsonObject{["account"]=AccountObject(c,row),["credits"]=credits,["walletSeq"]=Seqs(c,[start])};
    }
}
