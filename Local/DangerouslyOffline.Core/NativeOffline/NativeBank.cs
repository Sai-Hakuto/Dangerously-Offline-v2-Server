using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>The live facts a bank is computed from (the session's catalogs): the station, its controlling faction and that faction's states.</summary>
public sealed record NativeBankStation(ulong System,string SystemName,ulong MarketId,string Name,string Type,ulong FactionId,string FactionName,string Government,
    string Economy,IReadOnlyList<string> States,IReadOnlyList<string> Pending);

/// <summary>A refused bank action (API-CONTRACT.md bank error codes).</summary>
internal sealed class BankActionException(int status,string code,string message,IReadOnlyDictionary<string,long>? details=null) : Exception(message)
{
    internal int Status{get;}=status;
    internal string Code{get;}=code;
    internal IReadOnlyDictionary<string,long>? Details{get;}=details;
}

/// <summary>
/// The bank, phase S3a (TerminalConcept CONCEPT.md 3.7, 5.4, 9.7; API-CONTRACT.md 4.7/bank actions; TERMINAL-API.md section 8). Pure over one
/// <see cref="DatabaseState"/>; callers run it inside a StateStore transaction.
/// <list type="bullet">
/// <item>Local banks are a pure function of a seed (market, controlling faction, economy); a bank is stored in the shared world record only while an
/// account references it; an account at 0 is dropped after 14 days. Central banks come from the embedded registry and are never stored.</item>
/// <item>The weekly roll (Thursday 07:00 UTC, <see cref="NativeCarrierUpkeep.Week"/>) runs in <see cref="Advance"/> for stored local banks:
/// interest first, then u = SHA-256("edo.bank.risk.v1"|bank|week|policy) decides closure, haircut or freeze from the bank's risk snapshot (refreshed
/// from the current state whenever the session's catalogs are at hand). At most 8 weeks are caught up. The outcome is written once to the world
/// record, so co-op commanders share it.</item>
/// <item>Wallet rows only for ship-credit changes (deposits and withdrawals, insured payouts and recoveries: transfers in «Банк и кредиты»).
/// Interest, haircuts and closure losses move deposits, not credits: they are bank account changes (events), not wallet rows.</item>
/// </list>
/// </summary>
internal static class NativeBank
{
    internal const string Local="local",Central="central",Open="open",Frozen="frozen",Closed="closed";
    internal static long Week(long now)=>NativeCarrierUpkeep.Week(now);
    /// <summary>The start of week <paramref name="week"/> (Thursday 07:00 UTC).</summary>
    internal static long WeekStart(long week)=>week*NativeCarrierUpkeep.WeekSeconds+NativeCarrierUpkeep.WeekOffsetSeconds;

    // ---------------- materialisation (9.7.1) ----------------

    internal static byte[] Seed(ulong market,ulong faction,string economy)=>SHA256.HashData(Encoding.UTF8.GetBytes(
        "edo.bank.v1|"+market.ToString(CultureInfo.InvariantCulture)+"|"+faction.ToString(CultureInfo.InvariantCulture)+"|"+NativeBankPolicy.Normalize(economy)));

    /// <summary>Why <paramref name="station"/> has no bank (fleet carrier, Anarchy), or null.</summary>
    internal static string? NoBank(NativeBankStation station)=>station.Type.Contains("Carrier",StringComparison.OrdinalIgnoreCase)?Tr("Здесь нет банка: это носитель.","No bank here: this is a carrier.")
        :NativeBankPolicy.Normalize(station.Government)=="anarchy"?Tr("Здесь нет банка: станцию контролирует анархия.","No bank here: the station is controlled by an anarchy."):null;

    /// <summary>The bank a station would have now (deterministic; nothing is stored).</summary>
    internal static NativeBankRecord Materialise(NativeBankStation station,long now)
    {
        var hash=Seed(station.MarketId,station.FactionId,station.Economy);
        var government=NativeBankPolicy.Normalize(station.Government);
        var root=Root(station.Name,station.SystemName);
        var name=government is "dictatorship" or "feudal" or "patronage"&&station.FactionName.Length>0?station.FactionName+" Treasury"
            :government is "cooperative" or "communism"?root+" Workers' Credit"
            :(hash[0]%5) switch{0=>root+" Commercial Bank",1=>root+" Savings",2=>root+" Credit House",3=>root+" Mutual",_=>"Bank of "+(station.SystemName.Length>0?station.SystemName:root)};
        var record=new NativeBankRecord{BankId=station.MarketId,System=station.System,Kind=Local,Seed=Convert.ToHexStringLower(hash[..8]),Name=Clip(name),
            Code=Code(name,hash),Colour=hash[1]%6,Trait=hash[2]<64?"conservative":hash[2]<192?"ordinary":"aggressive",MaterialisedUtc=now,Status=Open,
            LastRolledWeek=Week(now),StationName=Clip(station.Name),SystemName=Clip(station.SystemName)};
        Refresh(record,station,[]);
        return record;
    }
    private static string Clip(string text)=>text.Length<=96?text:text[..96];
    private static string Root(string station,string system)
    {
        var word=station.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(part=>part is not("The" or "Rescue" or "Ship" or "-"));
        return word is {Length:>1}?word:system.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()??"Frontier";
    }
    private static string Code(string name,byte[] hash)
    {
        var letters=new string(name.Split(' ',StringSplitOptions.RemoveEmptyEntries).Where(word=>word is not("of" or "Bank")).Select(word=>char.ToUpperInvariant(word[0]))
            .Where(char.IsAsciiLetterUpper).ToArray());
        var pad=0;
        while(letters.Length<3)letters+=(char)('A'+hash[3+pad++]%26);
        return letters[..3];
    }

    /// <summary>Refreshes a local bank's terms snapshot (rates, risk, rumour) from the station's current state ("the current BGS state").</summary>
    internal static void Refresh(NativeBankRecord bank,NativeBankStation station,IEnumerable<NativeBankRecord> world)
    {
        var rows=station.States.Select(NativeBankPolicy.Normalize).Where(NativeBankPolicy.States.ContainsKey).Select(key=>NativeBankPolicy.States[key]).ToList();
        if(rows.Count==0)rows.Add(NativeBankPolicy.None);
        var economy=NativeBankPolicy.Economy(station.Economy);var trait=NativeBankPolicy.Trait(bank.Trait);var risk=economy.Risk*trait.Risk;
        var worst=rows.MaxBy(row=>(row.Badge,row.Closure+row.Haircut+row.Freeze))!;
        bank.DepositRatePct=rows.Max(row=>row.Deposit);
        bank.LoanRatePct=Math.Round(rows.Max(row=>row.Loan)+economy.Loan+trait.Loan,4);
        bank.LimitFactor=rows.Min(row=>row.Limit);
        bank.FreezeP=Math.Min(1,rows.Max(row=>row.Freeze)*risk);bank.HaircutP=Math.Min(1,rows.Max(row=>row.Haircut)*risk);
        bank.ClosureP=Math.Min(1,rows.Max(row=>row.Closure)*risk);bank.HaircutLoss=rows.Max(row=>row.HaircutLoss);
        bank.Badge=rows.Max(row=>row.Badge);bank.War=rows.Any(row=>row.Key is "war" or "civilwar");
        bank.StateKey=worst.Key;
        // The label and the rumour are stored in the shared world record (and compared by Snapshot and the terminal events): always Russian, even
        // when an English terminal request runs this refresh. The terminal renders the label from StateKey at read time.
        using(TerminalLanguage.Scope(false))bank.StateLabel=NativeBankPolicy.StateLabel(worst.Key);
        bank.FactionId=station.FactionId;bank.FactionName=Clip(station.FactionName);bank.Economy=Clip(station.Economy);
        if(station.Name.Length>0)bank.StationName=Clip(station.Name);
        if(station.SystemName.Length>0)bank.SystemName=Clip(station.SystemName);
        // Rumours (deterministic text by seed): a pending decline state of the controlling faction, or a freeze at another stored bank in the system.
        var pending=station.Pending.Select(NativeBankPolicy.Normalize).Where(key=>NativeBankPolicy.States.TryGetValue(key,out var row)&&row.Badge>=NativeBankPolicy.Moderate).ToList();
        var nearby=world.Where(other=>other.BankId!=bank.BankId&&other.System==bank.System&&other.Status==Frozen).Select(other=>other.Name).FirstOrDefault();
        var pick=Convert.ToByte(bank.Seed[..2],16)%3;
        using(TerminalLanguage.Scope(false))
            bank.Rumour=pending.Count>0?(pick switch
                {
                    0=>"Слухи: у отделения очереди, вкладчики забирают деньги. Возможна заморозка снятия.", // lang-ok: persisted (world record rumour, no code)
                    1=>"Слухи: фракция "+station.FactionName+" готовится к трудным временам ("+NativeBankPolicy.StateLabel(pending[0])+"). Банк может ограничить выдачу.", // lang-ok: persisted
                    _=>"Слухи: аналитики ждут, что "+NativeBankPolicy.StateLabel(pending[0]).ToLowerInvariant()+" ударит по вкладам в "+bank.Name+".", // lang-ok: persisted
                })
                :nearby is not null?"Слухи: "+nearby+" в этой системе заморозил вклады. Вкладчики "+bank.Name+" тоже нервничают.":null; // lang-ok: persisted
    }

    // ---------------- terms per commander ----------------

    /// <summary>A bank's terms for one commander: rates, limit factor, risk, and the central gate and perks.</summary>
    internal sealed record Terms(double DepositRatePct,double LoanRatePct,double LimitFactor,bool Refuses,string? GateLabel,bool GateMet,IReadOnlyList<(string Label,double Loan,double Deposit,double Limit)> Perks,
        IReadOnlyList<(string Label,double Pct)> RateParts);

    internal static Terms TermsFor(AccountState account,NativeBankRecord? local,NativeBankPolicy.CentralBank? central)
    {
        if(central is not null)return CentralTerms(account,central);
        var bank=local!;
        var reputation=NativeBankPolicy.Reputation(ReputationOf(account,bank.FactionId));
        var loan=bank.LoanRatePct+(reputation??0);
        var state=English&&bank.StateKey.Length>0?NativeBankPolicy.StateLabel(bank.StateKey):bank.StateLabel;   // stored label: Russian
        var parts=new List<(string,double)>{(Tr("Состояние системы: ","System state: ")+state,bank.LoanRatePct)};
        if(reputation is {} delta&&delta!=0)parts.Add((delta<0?Tr("Репутация: союзник","Reputation: allied"):Tr("Репутация: неприязнь","Reputation: unfriendly"),delta));
        return new(bank.DepositRatePct,Math.Round(loan,4),bank.LimitFactor,reputation is null,null,false,[],parts);
    }
    internal static double ReputationOf(AccountState account,ulong faction)=>account.NativeReputation?.Entries.FirstOrDefault(entry=>entry?.FactionId==faction)?.Value??0;
    internal static int Rank(AccountState account,string ladder)=>account.NativeProfile?.Ranks.GetValueOrDefault(ladder)??0;
    private static bool GateMet(AccountState account,NativeBankPolicy.CentralGate gate)=>gate.Kind switch
    {
        "navy"=>Rank(account,gate.Ladder!)>=gate.Minimum,
        "reputation"=>ReputationOf(account,gate.Faction)>=gate.Minimum,
        "elite"=>new[]{"combat","trade","explore","soldier","exobiologist"}.Any(ladder=>Rank(account,ladder)>=gate.Minimum),
        _=>false,
    };
    private static Terms CentralTerms(AccountState account,NativeBankPolicy.CentralBank bank)
    {
        var met=GateMet(account,bank.Gate);
        double deposit=met?bank.PremiumDeposit??NativeBankPolicy.CentralPremiumDeposit:NativeBankPolicy.CentralBaseDeposit;
        double loan=met?NativeBankPolicy.CentralPremiumLoan:NativeBankPolicy.CentralBaseLoan;
        var limit=met?NativeBankPolicy.CentralPremiumLimit:NativeBankPolicy.CentralBaseLimit;
        var parts=new List<(string,double)>{(met?Tr("Центральный банк, премиальные условия","Central bank, premium terms"):Tr("Центральный банк, базовые условия","Central bank, basic terms"),loan)};
        var perks=new List<(string,double,double,double)>();
        (double Loan,double Deposit,double Limit,int Band)? perk=bank.Perks switch
        {
            "navy:federation"=>NativeBankPolicy.NavyPerk(Rank(account,"federation")),
            "navy:empire"=>NativeBankPolicy.NavyPerk(Rank(account,"empire")),
            "reputation:alliance"=>NativeBankPolicy.AlliancePerk(ReputationOf(account,Economy.FactionIdentity.Alliance)),
            _=>null,
        };
        if(perk is {Band:>0} p)
        {
            var label=bank.Perks switch{"navy:federation"=>Tr("Федеральный флот: ранг ","Federal Navy: rank ")+Rank(account,"federation"),
                "navy:empire"=>Tr("Имперский флот: ранг ","Imperial Navy: rank ")+Rank(account,"empire"),
                _=>Tr("Репутация у Альянса","Alliance reputation")};
            perks.Add((label,p.Loan,p.Deposit,p.Limit));parts.Add((label,p.Loan));
            loan+=p.Loan;deposit+=p.Deposit;
        }
        deposit=Math.Min(deposit,NativeBankPolicy.CentralDepositCap);loan=Math.Max(loan,NativeBankPolicy.CentralLoanFloor);
        return new(Math.Round(deposit,4),Math.Round(loan,4),limit,false,NativeBankPolicy.GateLabel(bank.Gate),met,perks,parts);
    }

    // ---------------- records ----------------

    internal static NativeBankRecord? WorldBank(DatabaseState state,ulong bankId)=>state.NativeBanks?.Banks.FirstOrDefault(bank=>bank.BankId==bankId);
    /// <summary>The bank where the commander is docked now: (station, local record or central, reason none), or null when not docked.</summary>
    internal static (NativeBankStation? Station,NativeBankRecord? Local,NativeBankPolicy.CentralBank? Central,string? NoBank)? DockedBank(DatabaseState state,AccountState account,
        ITerminalNames? names,long now)
    {
        if(account.NativeSave?.Snapshot is not {} snapshot||snapshot.Vessels.FirstOrDefault(v=>v.Id==snapshot.CurrentVesselId)?.MarketLocation?.MarketId is not {} market)return null;
        var system=account.NativeSave.Profile.CurrentSystem;
        if(NativeBankPolicy.CentralAt(market) is {} central)return (null,null,central,null);
        var station=names?.BankStation(system,market);
        if(station is null)return (null,WorldBank(state,market),null,WorldBank(state,market) is null?Tr("Нет данных о станции.","No station data."):null);
        if(NoBank(station) is {} reason)return (station,null,null,reason);
        var stored=WorldBank(state,market);
        if(stored is not null){Refresh(stored,station,state.NativeBanks!.Banks);return (station,stored,null,null);}
        var fresh=Materialise(station,now);Refresh(fresh,station,state.NativeBanks?.Banks??[]);
        return (station,fresh,null,null);
    }
    internal static ulong DockedMarket(AccountState account)=>account.NativeSave?.Snapshot is {} s?s.Vessels.FirstOrDefault(v=>v.Id==s.CurrentVesselId)?.MarketLocation?.MarketId??0:0;

    // ---------------- actions (5.4) ----------------

    private static NativeBankAccount FindAccount(AccountState account,string accountNo)=>account.NativeBank?.Accounts.FirstOrDefault(row=>row.AccountNo==accountNo)
        ??throw new BankActionException(404,"account_not_found",Tr("Счёт не найден.","Account not found."));
    private static string BankName(DatabaseState state,ulong bankId)=>NativeBankPolicy.CentralAt(bankId)?.Name??WorldBank(state,bankId)?.Name??"банк"; // lang-ok: persisted (only the stored wallet label of Move uses it)
    private static (string Station,string System) Where(DatabaseState state,ulong bankId)=>NativeBankPolicy.CentralAt(bankId) is {} central?(central.Station,central.SystemName)
        :WorldBank(state,bankId) is {} bank?(bank.StationName,bank.SystemName):("","");
    /// <summary>The refusal text for an action that needs the commander docked at the bank's station.</summary>
    internal static string NotDocked(DatabaseState state,ulong bankId)
    {
        var (station,system)=Where(state,bankId);
        return station.Length>0?Tr("Только в доке ","Only when docked at ")+station+(system.Length>0?" ("+system+")":"")+"."
            :Tr("Только в доке станции этого банка.","Only when docked at this bank's station.");
    }
    private static void RequireAlive(AccountState account)
    {
        if(!NativeJusticeActions.Alive(account))throw new BankActionException(409,"not_alive",Tr("Банк недоступен, пока вы мертвы.","The bank is unavailable while you are dead."));
    }

    /// <summary>Opens an account at the bank of the station the commander is docked at (<paramref name="bankId"/> must be that station).</summary>
    internal static NativeBankAccount OpenAccount(DatabaseState state,AccountState account,ulong bankId,ITerminalNames? names,long now)
    {
        RequireAlive(account);
        if(DockedMarket(account)!=bankId)throw new BankActionException(409,"not_docked_at_bank",NotDocked(state,bankId));
        var docked=DockedBank(state,account,names,now)??throw new BankActionException(409,"not_docked_at_bank",NotDocked(state,bankId));
        if(docked.NoBank is {} none)throw new BankActionException(404,"no_bank_here",none);
        if(docked.Local is {} local&&TermsFor(account,local,null).Refuses)throw new BankActionException(409,"bank_refuses",Tr("Банк отказывает: фракция ","The bank refuses: the faction ")+local.FactionName+Tr(" враждебна к вам."," is hostile to you."));
        if(docked.Local is {Status:Closed})throw new BankActionException(409,"bank_closed",Tr("Банк закрыт.","The bank is closed."));
        var ledger=account.NativeBank??=new();
        if(ledger.Accounts.Any(row=>row.BankId==bankId))throw new BankActionException(409,"account_exists",Tr("Счёт в этом банке уже открыт.","You already have an account at this bank."));
        if(ledger.Accounts.Count>=NativeBankPolicy.MaxAccounts)throw new BankActionException(409,"account_limit",Tr("Не больше ","No more than ")+NativeBankPolicy.MaxAccounts+Tr(" счетов."," accounts."));
        if(docked.Local is {} fresh&&WorldBank(state,bankId) is null)
        {
            var world=state.NativeBanks??=new();
            if(world.Banks.Count>=NativeBankPolicy.MaxWorldBanks)throw new BankActionException(409,"bank_limit",Tr("Сервер ведёт слишком много банков; попробуйте позже.","The server keeps too many banks; try again later."));
            world.Banks.Add(fresh);
        }
        ledger.NextAccountNo=Math.Max(ledger.NextAccountNo,1000)+1;
        var created=new NativeBankAccount{BankId=bankId,AccountNo=ledger.NextAccountNo.ToString("D4",CultureInfo.InvariantCulture),Balance=0,OpenedUtc=now,ZeroSinceUtc=now,
            InterestWeek=Week(now),LastChange="opened"};
        ledger.Accounts.Add(created);
        return created;
    }

    /// <summary>Deposit (<paramref name="amount"/> &gt; 0) or withdrawal (&lt; 0): docked at the bank, the bank open (not frozen or closed); a wallet
    /// transfer row in «Банк и кредиты».</summary>
    internal static NativeBankAccount Move(DatabaseState state,AccountState account,string accountNo,long amount,bool deposit,long now)
    {
        RequireAlive(account);
        var row=FindAccount(account,accountNo);
        if(amount<=0||amount>NativeStationModel.MaximumCredits)throw new BankActionException(400,"amount_invalid",Tr("Неверная сумма.","Invalid amount."));
        if(DockedMarket(account)!=row.BankId)throw new BankActionException(409,"not_docked_at_bank",NotDocked(state,row.BankId));
        if(WorldBank(state,row.BankId) is {Status:Frozen})throw new BankActionException(409,"account_frozen",Tr("Банк заморозил вклады до следующей недельной проверки.","The bank has frozen deposits until the next weekly review."));
        if(WorldBank(state,row.BankId) is {Status:Closed})throw new BankActionException(409,"bank_closed",Tr("Банк закрыт.","The bank is closed."));
        if(account.NativeBank!.FrozenByOverdue)throw new BankActionException(409,"account_frozen",Tr("Вклады заморожены, пока кредит просрочен.","Deposits are frozen while the loan is overdue."));
        var save=account.NativeSave!.ExportCurrent(account);var credits=save.Snapshot.Credits;
        if(deposit&&amount>credits)throw new BankActionException(409,"insufficient_credits",Tr("Не хватает ","Short by ")+TerminalViews.Credits(amount-credits)+" cr.",
            new Dictionary<string,long>{["needed"]=amount,["have"]=credits,["shortfall"]=amount-credits});
        if(!deposit&&amount>row.Balance)throw new BankActionException(409,"insufficient_deposit",Tr("На счёте только ","The account holds only ")+TerminalViews.Credits(row.Balance)+" cr.",
            new Dictionary<string,long>{["needed"]=amount,["have"]=row.Balance,["shortfall"]=amount-row.Balance});
        // The deposit is bounded as the saved ledger is (Valid: at most MaximumCredits); a deposit past it is refused, never clipped (Fable audit 2026-11-12).
        if(deposit&&row.Balance>NativeStationModel.MaximumCredits-amount)throw new BankActionException(409,"amount_invalid",Tr("Вклад не может быть больше ","A deposit cannot exceed ")+TerminalViews.Credits(NativeStationModel.MaximumCredits)+" cr.");
        if(!deposit&&credits+amount>NativeStationModel.MaximumCredits)throw new BankActionException(409,"amount_invalid",Tr("Слишком много кредитов на борту.","Too many credits on board."));
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=deposit?credits-amount:credits+amount}});
        row.Balance=deposit?checked(row.Balance+amount):row.Balance-amount;
        row.ZeroSinceUtc=row.Balance==0?now:null;row.LastChange=deposit?"deposit":"withdraw";
        var name=BankName(state,row.BankId);
        NativeWallet.Record(account,deposit?-amount:amount,NativeWallet.Bank,deposit?"bank.deposit":"bank.withdraw",(deposit?"Вклад: ":"Снятие со вклада: ")+name+" (счёт "+row.AccountNo+")", // lang-ok: persisted (wallet row label)
            new NativeWalletRef{Type="bank",Id=row.AccountNo},transfer:true);
        return row;
    }

    // ---------------- the weekly step (9.7.4) ----------------

    /// <summary>
    /// Brings every bank and account up to <paramref name="now"/>: per missed week (at most <see cref="NativeBankPolicy.CatchUpWeeks"/>), interest on
    /// every account, then the roll of each stored local bank; due closure recoveries; dormant accounts; unreferenced bank records. With
    /// <paramref name="names"/> the stored banks' terms are first refreshed from the current state; without them (the host's timer while nobody
    /// plays) the last snapshot is used. Returns whether anything changed.
    /// </summary>
    internal static bool Advance(DatabaseState state,long now,ITerminalNames? names,bool paymentMission=true)
    {
        var week=Week(now);var changed=false;
        // Without the catalogs (the host timer while nobody plays) local banks wait: their interest and rolls depend on the system's state, and
        // CONCEPT 9.7.4 catches up at most 8 weeks "using the current state" when a session next has it. Central banks need no state.
        var live=names is not null;
        var holders=state.Accounts.Values.Where(account=>account.NativeBank is {} ledger&&(ledger.Accounts.Count>0||ledger.Recoveries.Count>0||ledger.Loan is not null)).ToList();
        var world=state.NativeBanks;
        if(world is not null&&names is not null)
            foreach(var bank in world.Banks.Where(bank=>bank.Kind==Local&&bank.Status!=Closed))
                if(names.BankStationIfCheap(bank.System,bank.BankId) is {} station){var before=Snapshot(bank);Refresh(bank,station,world.Banks);changed|=before!=Snapshot(bank);}
        // Week by week (at most CatchUpWeeks): interest on every account (it accrues while frozen; nothing at a closed bank), then the roll of
        // every stored local bank, so a closure stops the interest of the weeks after it.
        var accounts=holders.SelectMany(holder=>holder.NativeBank!.Accounts.Select(row=>(Holder:holder,Row:row))).ToList();
        var oldest=Math.Min(accounts.Count>0?accounts.Min(item=>item.Row.InterestWeek):week,world?.Banks.Where(bank=>bank.Kind==Local).Select(bank=>bank.LastRolledWeek).DefaultIfEmpty(week).Min()??week);
        for(var w=Math.Max(oldest+1,week-NativeBankPolicy.CatchUpWeeks+1);w<=week;w++)
        {
            foreach(var (holder,row) in holders.SelectMany(holder=>holder.NativeBank!.Accounts.Select(row=>(holder,row))).ToList())
            {
                if(row.InterestWeek>=w)continue;
                var local=WorldBank(state,row.BankId);var central=NativeBankPolicy.CentralAt(row.BankId);
                if(!live&&central is null)continue;
                row.InterestWeek=w;changed=true;
                if(local is {Status:Closed}||local is null&&central is null)continue;
                var interest=(long)Math.Floor(Math.Min(row.Balance,NativeBankPolicy.DepositInterestCap)*TermsFor(holder,local,central).DepositRatePct/100);
                if(interest>0&&row.Balance<NativeStationModel.MaximumCredits){row.Balance=Math.Min(NativeStationModel.MaximumCredits,row.Balance+interest); // bounded as the saved ledger is
                    row.LastChange="interest";row.ZeroSinceUtc=null;}
            }
            if(live)
                foreach(var bank in world?.Banks.Where(bank=>bank.Kind==Local&&bank.LastRolledWeek<w).ToList()??[])
                {Roll(state,bank,w,holders);bank.LastRolledWeek=w;changed=true;}
        }
        foreach(var (_,row) in holders.SelectMany(holder=>holder.NativeBank!.Accounts.Select(row=>(holder,row))))
            if(row.InterestWeek<week&&(live||NativeBankPolicy.CentralAt(row.BankId) is not null)){row.InterestWeek=week;changed=true;}
        if(live)foreach(var bank in world?.Banks.Where(bank=>bank.Kind==Local&&bank.LastRolledWeek<week)??[]){bank.LastRolledWeek=week;changed=true;}
        // Loans (S3b): autopay at each due time, the overdue transition, the payment mission. Time only: it also runs on the host timer.
        foreach(var holder in holders)changed|=NativeBankLoans.Step(holder,now,paymentMission);
        // A commander without a loan keeps no payment mission (the switch turned off, or the debt cleared by another path).
        foreach(var holder in state.Accounts.Values.Where(account=>account.NativeBank?.Loan is null&&account.NativeMissions.Active.Any(mission=>mission.ServerAssigned is not null)))
            changed|=NativeServerMissions.Sync(holder,NativeServerMissions.BankDebt,null,null,now);
        // Closure recoveries due, dormant accounts, unreferenced records.
        foreach(var holder in holders)
        {
            var ledger=holder.NativeBank!;
            foreach(var recovery in ledger.Recoveries.Where(value=>value.DueWeek<=week).ToList())
            {
                if(recovery.Amount>0)Credit(holder,recovery.Amount,"bank.recovery","Возврат средств закрытого банка: "+recovery.BankName); // lang-ok: persisted (wallet row label)
                ledger.Recoveries.Remove(recovery);changed=true;
            }
            foreach(var row in ledger.Accounts.Where(row=>row.Balance==0&&row.ZeroSinceUtc is {} since&&now-since>=NativeBankPolicy.DormantDropSeconds&&!ledger.HasLoanAt(row.BankId)).ToList())
            {ledger.Accounts.Remove(row);changed=true;}
        }
        if(world is not null)
        {
            var referenced=state.Accounts.Values.Where(account=>account.NativeBank is not null)
                .SelectMany(account=>account.NativeBank!.Accounts.Select(row=>row.BankId).Concat(account.NativeBank.Recoveries.Select(value=>value.BankId))
                    .Concat(account.NativeBank.LoanBankIds())).ToHashSet();
            // A closed bank's record stays until its recovery week (CONCEPT 9.7.2), so its closure stays visible even when nothing is recovered.
            changed|=world.Banks.RemoveAll(bank=>!referenced.Contains(bank.BankId)&&!(bank.Status==Closed&&week<(bank.RecoveryWeek??0)))>0;
        }
        return changed;
    }
    private static string Snapshot(NativeBankRecord bank)=>string.Join('|',bank.DepositRatePct,bank.LoanRatePct,bank.FreezeP,bank.HaircutP,bank.ClosureP,bank.StateKey,bank.Rumour,bank.FactionId);

    /// <summary>u in [0,1) for a bank and week (9.7.4): the first 8 bytes of SHA-256("edo.bank.risk.v1"|bank|week|policy version).</summary>
    internal static double Draw(ulong bankId,long week)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes("edo.bank.risk.v1|"+bankId.ToString(CultureInfo.InvariantCulture)+"|"+week.ToString(CultureInfo.InvariantCulture)
            +"|"+NativeBankPolicy.Version.ToString(CultureInfo.InvariantCulture)));
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash)>>11)*(1.0/(1UL<<53));
    }
    /// <summary>The outcome of week <paramref name="week"/> for a bank with its risk snapshot: closure, haircut, freeze or nothing.</summary>
    internal static string? Outcome(NativeBankRecord bank,long week)
    {
        var u=Draw(bank.BankId,week);
        return u<bank.ClosureP?"closure":u<bank.ClosureP+bank.HaircutP?"haircut":u<bank.ClosureP+bank.HaircutP+bank.FreezeP?"freeze":null;
    }
    private static void Roll(DatabaseState state,NativeBankRecord bank,long week,List<AccountState> holders)
    {
        if(bank.Status==Closed)return;
        if(bank.Status==Frozen)bank.Status=Open; // a freeze lasts until the next roll
        var outcome=Outcome(bank,week);
        if(outcome is null)return;
        var accounts=holders.SelectMany(holder=>holder.NativeBank!.Accounts.Where(row=>row.BankId==bank.BankId).Select(row=>(Holder:holder,Row:row))).ToList();
        double fraction=0;
        switch(outcome)
        {
            case "freeze":bank.Status=Frozen;bank.FrozenWeek=week;break;
            case "haircut":
                fraction=bank.HaircutLoss;
                foreach(var (_,row) in accounts)
                {
                    var loss=(long)Math.Round(Math.Max(0,row.Balance-NativeBankPolicy.InsuredPerAccount)*fraction,MidpointRounding.AwayFromZero);
                    if(loss>0){row.Balance-=loss;row.LastChange="haircut";}
                }
                break;
            case "closure":
                fraction=bank.War?NativeBankPolicy.ClosureRecoveryWar:NativeBankPolicy.ClosureRecovery;
                bank.Status=Closed;bank.ClosedWeek=week;bank.RecoveryWeek=week+NativeBankPolicy.RecoveryDelayWeeks;bank.RecoveryFraction=fraction;
                foreach(var (holder,row) in accounts)
                {
                    var insured=Math.Min(row.Balance,NativeBankPolicy.InsuredPerAccount);
                    var recovered=(long)Math.Floor((row.Balance-insured)*fraction);
                    if(insured>0)Credit(holder,insured,"bank.insured","Банк закрыт, страховая выплата: "+bank.Name); // lang-ok: persisted (wallet row label)
                    var ledger=holder.NativeBank!;
                    if(recovered>0&&ledger.Recoveries.Count<NativeBankPolicy.MaxRecoveries)
                        ledger.Recoveries.Add(new NativeBankRecovery{BankId=bank.BankId,BankName=bank.Name,Amount=recovered,DueWeek=week+NativeBankPolicy.RecoveryDelayWeeks});
                    ledger.Accounts.Remove(row);
                }
                // A loan at the closed bank is sold to a collection agency (same schedule; autopay from ship credits; no remote surcharge).
                foreach(var holder in holders)NativeBankLoans.Sell(holder,bank);
                break;
        }
        bank.Events.Add(new NativeBankEvent{Week=week,Kind=outcome,Fraction=fraction});
        if(bank.Events.Count>NativeBankPolicy.MaxBankEvents)bank.Events.RemoveRange(0,bank.Events.Count-NativeBankPolicy.MaxBankEvents);
        Announce(state,bank,outcome,fraction,week,accounts.Select(item=>item.Holder).Distinct().ToList());
    }
    /// <summary>Credits a payout to ship credits (a wallet transfer in «Банк и кредиты»).</summary>
    private static void Credit(AccountState account,long amount,string source,string label)
    {
        if(account.NativeSave is null)return;
        var save=account.NativeSave.ExportCurrent(account);
        var credits=Math.Min(NativeStationModel.MaximumCredits,save.Snapshot.Credits+amount);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        NativeWallet.Record(account,credits-save.Snapshot.Credits,NativeWallet.Bank,source,label,transfer:true);
    }
    /// <summary>The Local News story (world event, public) and one inbox mail per account holder.</summary>
    private static void Announce(DatabaseState state,NativeBankRecord bank,string outcome,double fraction,long week,List<AccountState> holders)
    {
        var percent=((int)Math.Round(fraction*100)).ToString(CultureInfo.InvariantCulture);
        try
        {
            WorldEventLog.Publish(state,new WorldEvent(WorldEventLog.Id("bank."+outcome,bank.BankId,week),WeekStart(week),"bank."+outcome,bank.System,
                bank.FactionName.Length>0?[bank.FactionName]:[],[],"",WorldEventLog.Payload(("bank",bank.Name),("station",bank.StationName),("percent",percent),("market",bank.BankId))));
        }
        catch(Exception error)when(error is ArgumentException or InvalidOperationException)
        {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","bank","news.failed","A bank news event was not published.",exception:error);}
        var (subject,body)=outcome switch
        {
            "freeze"=>(bank.Name+": deposits frozen",bank.Name+" at "+bank.StationName+" has frozen all deposits until the next weekly review (Thursday 07:00 UTC). Interest still accrues."),
            "haircut"=>(bank.Name+": deposit haircut",bank.Name+" at "+bank.StationName+" has written down deposits above the insured 1,000,000 CR by "+percent+"%."),
            _=>(bank.Name+": bank closed",bank.Name+" at "+bank.StationName+" has closed. The insured 1,000,000 CR per account was paid to your ship credits; "
                +percent+"% of the rest will be paid back in "+NativeBankPolicy.RecoveryDelayWeeks+" weeks."),
        };
        foreach(var holder in holders)
        {
            if(holder.NativeSave is null)continue;
            try
            {
                var save=NativeStationModel.Current(holder);
                var mail=NativeInboxMessage.Create(save.Inbox,WeekStart(week),0,subject,body) with{From=bank.Name};
                NativeStationModel.Commit(holder,save with{Inbox=NativeInboxMessage.Prepend(save.Inbox,mail)});
            }
            catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException)
            {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","bank","mail.failed","A bank mail could not be added.",exception:error);}
        }
    }

    // ---------------- validation ----------------

    internal static bool Valid(NativeBankWorld? world)=>world is null||world.Banks is {} banks&&banks.Count<=NativeBankPolicy.MaxWorldBanks
        &&banks.All(bank=>bank is not null&&bank.BankId!=0&&bank.Kind==Local&&bank.Status is Open or Frozen or Closed&&bank.Name is {Length:>0 and <=96}
            &&bank.Events is {} events&&events.Count<=NativeBankPolicy.MaxBankEvents&&double.IsFinite(bank.DepositRatePct)&&double.IsFinite(bank.LoanRatePct)
            &&bank.FreezeP is >=0 and <=1&&bank.HaircutP is >=0 and <=1&&bank.ClosureP is >=0 and <=1)
        &&banks.Select(bank=>bank.BankId).Distinct().Count()==banks.Count;
    internal static bool Valid(NativeBankLedger? ledger)=>ledger is null||ledger.Accounts is {} accounts&&accounts.Count<=NativeBankPolicy.MaxAccounts
        &&accounts.All(row=>row is not null&&row.BankId!=0&&row.AccountNo is {Length:>0 and <=8}&&row.Balance is >=0 and <=NativeStationModel.MaximumCredits)
        &&accounts.Select(row=>row.BankId).Distinct().Count()==accounts.Count&&accounts.Select(row=>row.AccountNo).Distinct().Count()==accounts.Count
        &&ledger.Recoveries is {} recoveries&&recoveries.Count<=NativeBankPolicy.MaxRecoveries&&recoveries.All(value=>value is not null&&value.Amount>=0)
        &&NativeBankLoans.Valid(ledger);
}

/// <summary>The shared bank world record (DatabaseState.NativeBanks): the stored local banks, at most 64. Null in older state.</summary>
public sealed class NativeBankWorld
{
    public int Version{get;set;}=1;
    public List<NativeBankRecord> Banks{get;set;}=[];
}
/// <summary>One stored local bank: its materialised identity, its fate (status, events) and its current terms snapshot.</summary>
public sealed class NativeBankRecord
{
    public ulong BankId{get;set;}
    public ulong System{get;set;}
    public string Kind{get;set;}=NativeBank.Local;
    public string Seed{get;set;}="";
    public string Name{get;set;}="";
    public string Code{get;set;}="";
    public int Colour{get;set;}
    public string Trait{get;set;}="ordinary";
    public long MaterialisedUtc{get;set;}
    public string Status{get;set;}=NativeBank.Open;
    public long? FrozenWeek{get;set;}
    public long? ClosedWeek{get;set;}
    public long? RecoveryWeek{get;set;}
    public double RecoveryFraction{get;set;}
    public long LastRolledWeek{get;set;}
    public List<NativeBankEvent> Events{get;set;}=[];
    // The terms snapshot (refreshed from the current state; used by the timer and by reads without the catalogs).
    public string StationName{get;set;}="";
    public string SystemName{get;set;}="";
    public ulong FactionId{get;set;}
    public string FactionName{get;set;}="";
    public string Economy{get;set;}="";
    public string StateKey{get;set;}="none";
    public string StateLabel{get;set;}="";
    public double DepositRatePct{get;set;}
    public double LoanRatePct{get;set;}
    public double LimitFactor{get;set;}=1;
    public double FreezeP{get;set;}
    public double HaircutP{get;set;}
    public double HaircutLoss{get;set;}
    public double ClosureP{get;set;}
    public int Badge{get;set;}
    public bool War{get;set;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Rumour{get;set;}
}
public sealed class NativeBankEvent
{
    public long Week{get;set;}
    public string Kind{get;set;}="";
    public double Fraction{get;set;}
}
/// <summary>The commander's bank ledger (AccountState.NativeBank): accounts (at most 16) and pending closure recoveries. Null in older state.</summary>
public sealed class NativeBankLedger
{
    public List<NativeBankAccount> Accounts{get;set;}=[];
    public int NextAccountNo{get;set;}
    public List<NativeBankRecovery> Recoveries{get;set;}=[];
    /// <summary>S3b: deposits at every bank are frozen while a loan is overdue.</summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    internal bool FrozenByOverdue=>Loan is {State:NativeBankLoans.Overdue};
    internal bool HasLoanAt(ulong bankId)=>Loan is {} loan&&loan.BankId==bankId&&!loan.Sold;
    internal IEnumerable<ulong> LoanBankIds()=>Loan is {} loan?[loan.BankId]:[];
    /// <summary>The loan (S3b; one at a time); null without one.</summary>
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeBankLoan? Loan{get;set;}
    public List<NativeLoanHistory> History{get;set;}=[];
    public int NextLoanNo{get;set;}
    /// <summary>Loans repaid without ever being overdue (the limit's history factor, +10 % each, at most +50 %).</summary>
    public int RepaidOnTime{get;set;}
    [global::System.Text.Json.Serialization.JsonIgnore(Condition=global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? LastOverdueClearedUtc{get;set;}
}
public sealed class NativeBankAccount
{
    public ulong BankId{get;set;}
    public string AccountNo{get;set;}="";
    public long Balance{get;set;}
    public long OpenedUtc{get;set;}
    public long? ZeroSinceUtc{get;set;}
    /// <summary>The last week whose interest was paid.</summary>
    public long InterestWeek{get;set;}
    /// <summary>What last changed the balance (deposit, withdraw, interest, haircut, opened): the bank.account.changed reason.</summary>
    public string LastChange{get;set;}="";
}
/// <summary>A closure recovery owed to the commander: paid to ship credits at <see cref="DueWeek"/>.</summary>
public sealed class NativeBankRecovery
{
    public ulong BankId{get;set;}
    public string BankName{get;set;}="";
    public long Amount{get;set;}
    public long DueWeek{get;set;}
}
