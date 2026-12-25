using System.Globalization;
using System.Text.Json.Serialization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The wallet ledger tunables (testing_tools/TerminalConcept/CONCEPT.md section 9.1). Every value is POLICY.
/// </summary>
internal static class NativeWalletPolicy
{
    /// <summary>Hard bound of the rows held in state.json (the newest; the oldest is evicted first). Reached only when the monthly journal cannot
    /// be written (or without one, as in a bare ledger); S1 ledgers held up to this many.</summary>
    internal const int RowCap=2_000;
    /// <summary>Rows kept in state.json when the journal is available (phase S2, owner decision: about 150 KB); older rows go to the monthly journal
    /// (<see cref="NativeWalletJournal"/>) once the state holds more than StateRows + SpillSlack, so a spill rewrites a month file only every
    /// SpillSlack rows.</summary>
    internal const int StateRows=500,SpillSlack=20;
    /// <summary>UTC day rollups kept.</summary>
    internal const int DayCap=400;
    internal const int MaximumLabelChars=160,MaximumSourceChars=64,MaximumNameChars=128,MaximumRefChars=64;
}

/// <summary>
/// The commander's wallet ledger (CONCEPT.md 9.1, TERMINAL-API.md): one row per change of <see cref="CommanderState.Credits"/>, written in the same
/// StateStore transaction as the change. Two layers: explicit rows from the capture points that know the details (the native data dispatch, the
/// mission host, live grants, workspace writers), and a reconciliation step at the end of every committed transaction
/// (<see cref="Settle"/>, called by <see cref="StateStore"/>) that writes one <c>adjustment</c> row for any balance change no capture point
/// explained. The rows therefore always sum to the balance change; a missed hook shows up as a <c>reconcile</c> row, never as silent drift.
/// <para>Bank, loans and garnish (CONCEPT 9.7) plug in as further explicit rows: category <c>bank</c>, kinds <c>transfer</c>/<c>expense</c>, and
/// <see cref="NativeWalletRef.Of"/> for a garnish row linked to its income row.</para>
/// </summary>
internal static class NativeWallet
{
    internal const string Income="income",Expense="expense",Transfer="transfer",Adjustment="adjustment";
    internal static readonly string[] Kinds=[Income,Expense,Transfer,Adjustment];
    internal const string Mission="mission",Trade="trade",Combat="combat",Explore="explore",Engineer="engineer",Upkeep="upkeep",Ships="ships",
        Justice="justice",Carrier="carrier",Bank="bank",Other="other";
    /// <summary>The 11 categories in display order (CONCEPT 3.2, API-CONTRACT 4.2). New ones are additive.</summary>
    internal static readonly string[] Categories=[Mission,Trade,Combat,Explore,Engineer,Upkeep,Ships,Justice,Carrier,Bank,Other];
    /// <summary>The display name of a category in the language of the terminal request (Russian outside one).</summary>
    internal static string CategoryLabel(string category)=>category switch
    {
        Mission=>Tr("Миссии","Missions"),Trade=>Tr("Торговля","Trade"),Combat=>Tr("Награды и облигации","Bounties and bonds"),Explore=>Tr("Исследования","Exploration"),
        Engineer=>Tr("Инженеры","Engineers"),Upkeep=>Tr("Ремонт и страховка","Repairs and insurance"),Ships=>Tr("Корабли и снаряжение","Ships and outfitting"),
        Justice=>Tr("Штрафы и иски","Fines and claims"),Carrier=>Tr("Носитель","Carrier"),Bank=>Tr("Банк и кредиты","Bank and loans"),_=>Tr("Прочее","Other"),
    };
    internal const string ReconcileSource="reconcile";
    internal const string ReconcileLabel="Сверка баланса: неучтённое изменение"; // lang-ok: persisted (stored row label; RowLabel renders English from the source)

    /// <summary>
    /// The label of a stored row in the language of the terminal request. Rows store a Russian label (every later reader shares it), so a Russian
    /// request gets it as it is; an English one gets a label rebuilt from the row's source code, amount sign and reference (names and numbers kept
    /// only when they carry no Cyrillic). An unknown source reads as its category. The terminal's row views call this instead of reading Label.
    /// </summary>
    internal static string RowLabel(NativeWalletRow row)
    {
        if(!English)return row.Label;
        var income=row.Amount>0;var id=row.Ref?.Id??"";
        return row.Source switch
        {
            "market.sell"=>En("Commodity sale")+Tonnes(row.Label),
            "market.buy"=>En("Commodity purchase")+Tonnes(row.Label),
            "market"=>income?En("Trade: income"):En("Trade: expense"),
            "voucher.redeem"=>row.Label.StartsWith("Награды за головы",StringComparison.Ordinal)?En("Bounties") // lang-ok: compares the stored Russian label
                :row.Label.StartsWith("Боевые облигации",StringComparison.Ordinal)?En("Combat bonds") // lang-ok: compares the stored Russian label
                :income?En("Voucher redemption"):En("Vouchers: charge"),
            "crime.pay"=>En("Fines and bounties paid"),
            "crime.broker"=>En("Interstellar Factors fee, 25%"),
            "crime.release"=>En("Impounded ship released"),
            "crime.handin"=>En("Surrender to the authorities"),
            "crime.settle"=>En("Debt to the law paid"),
            "crime2.payoff"=>En("Fines and bounties paid off"),
            "crime2.clean"=>En("Ship notoriety cleaned"),
            "insurance.rebuy"=>En("Insurance: ship rebuy"),
            "station.repair"=>En("Repair"),
            "station.refuel"=>En("Refuel"),
            "station.restock"=>En("Rearm"),
            "station.limpets"=>En("Limpets"),
            "cartographics.sell"=>En("Cartographic data"),
            "vistagenomics.sell"=>En("Exobiology data"),
            "shipyard.buy"=>income?En("Ship trade-in"):En("Ship purchase"),
            "shipyard.sell"=>En("Ship sale"),
            "outfitting.trade"=>income?En("Module sale"):En("Module purchase"),
            "shipyard"=>income?En("Shipyard: refund"):En("Shipyard: transfer and storage"),
            "vendor.handin"=>En("Data handed in"),
            "vendor.upgrade"=>En("Equipment upgrade"),
            "vendor.sell"=>row.Category==Trade?En("Goods sale"):En("Equipment sale"),
            "vendor.buy"=>En("Equipment purchase"),
            "engineer"=>En("Engineer: payment"),
            "techbroker"=>En("Tech Broker"),
            NativeKillWarrantRefund.WalletSource=>En("Kill Warrant Scanner refund (withdrawn in 4.5)"),
            "carrier.bank"=>income?En("Transfer from carrier bank"):En("Transfer to carrier bank"),
            "carrier.buy"=>income?En("Carrier: refund"):En("Carrier purchase"),
            "carrier.service"=>income?En("Carrier: income"):En("Carrier: services"),
            NativeCarrierContractRules.WalletSource=>income?En("Shipyard contract {0}: refund",id):En("Shipyard contract {0}",id),
            "mission.depot"=>income?En("Mission: payout"):En("Mission: fine"),
            "mission.reward"=>Tail(row.Label) is {} reward?En("Reward: {0}",reward):En("Mission reward"),
            "mission.charge"=>Tail(row.Label) is {} charge?En("Charge: {0}",charge):En("Mission: charge"),
            "cg.reward"=>En("Community goal reward"),
            NativeOperationRewards.WalletSource=>En("Operation reward"),
            NativePermitShop.WalletSource=>En("System permit {0}",NativePermitShop.FindOffer(uint.TryParse(id,out var permit)?permit:0)?.Name??id),
            "crew.hire"=>En("Crew: hire"),
            "crew.wages"=>En("Crew wages"),
            "taxi"=>En("Apex taxi"),
            "colonisation.claim"=>En("Colonisation: system claim"),
            "colonisation.refund"=>En("Colonisation: refund for a cancelled claim"),
            NativeColonisationServices.PiracySource=>En("Colonisation: pirate base kickback"),
            "squadron.bank"=>income?En("Transfer from squadron bank"):En("Transfer to squadron bank"),
            "admin.workspace"=>En("Server-side change"),
            OfflineWorkspace.EditorWalletSource=>En("Changed in the pilot editor"),
            ReconcileSource=>En("Balance reconciliation: unrecorded change"),
            "bank.deposit"=>En("Deposit (account {0})",id),
            "bank.withdraw"=>En("Withdrawal (account {0})",id),
            "bank.recovery"=>Tail(row.Label) is {} recovered?En("Closed bank recovery: {0}",recovered):En("Closed bank recovery"),
            "bank.insured"=>Tail(row.Label) is {} insured?En("Bank closed, insurance payout: {0}",insured):En("Bank closed, insurance payout"),
            "bank.garnish"=>En("-50% held by the bank (loan {0})",id),
            "loan.disburse"=>En("Loan {0}: disbursed",id),
            "loan.principal"=>En("Loan {0}: principal repayment",id),
            "loan.interest"=>En("Loan {0}: interest",id),
            "loan.penalty"=>En("Loan {0}: overdue penalty",id),
            "loan.surcharge"=>En("Loan {0}: fee for paying away from the bank",id),
            "claim.pay"=>(row.Label.StartsWith("Залог",StringComparison.Ordinal)?En("Bail") // lang-ok: compares the stored Russian label
                :row.Label.StartsWith("Снятие отказа",StringComparison.Ordinal)?En("Refusal lifted") // lang-ok: compares the stored Russian label
                :En("Claim amount"))+Claim(id,row.Label),
            "claim.lawyer"=>(row.Label.StartsWith("Гонорар",StringComparison.Ordinal)?En("Lawyer fee"):En("Lawyer markup, 25%"))+Claim(id,row.Label), // lang-ok: compares the stored Russian label
            "claim.fee"=>En("Remote transfer, 5%")+Claim(id,row.Label),
            _=>CategoryLabel(row.Category),
        };
    }
    /// <summary>": 12 t" from a stored "...: 12 т" label (the traded quantity), else "".</summary>
    private static string Tonnes(string label)
    {
        var at=label.LastIndexOf(": ",StringComparison.Ordinal);
        if(at<0||!label.EndsWith(" т",StringComparison.Ordinal))return ""; // lang-ok: parses the stored Russian unit
        var number=label[(at+2)..^2];
        return number.Length>0&&number.All(char.IsAsciiDigit)?En(": {0} t",number):"";
    }
    /// <summary>The stored label's tail after its first ": " (a name or a title), or null when it has none or it is Cyrillic.</summary>
    private static string? Tail(string label)
    {
        var at=label.IndexOf(": ",StringComparison.Ordinal);
        var tail=at<0?"":label[(at+2)..];
        return tail.Length>0&&!NativeNewsLanguage.Cyrillic(tail)?tail:null;
    }
    /// <summary>": claim #12 (Claimant)" for a claim payment row (the claimant's name kept when it carries no Cyrillic).</summary>
    private static string Claim(string id,string label)
    {
        if(id.Length==0)return "";
        var open=label.LastIndexOf(" (",StringComparison.Ordinal);
        var name=open>=0&&label.EndsWith(')')?label[(open+2)..^1]:"";
        return En(": claim #{0}",id)+(name.Length>0&&!NativeNewsLanguage.Cyrillic(name)?" ("+name+")":"");
    }

    /// <summary>The balance and the explicit rows already pending when a capture began.</summary>
    internal readonly record struct Mark(long Credits,int Pending,long PendingSum);

    internal static Mark Begin(AccountState account)
    {
        var pending=account.WalletScratch?.Pending;
        return new(account.Commander.Credits,pending?.Count??0,pending?.Sum(row=>row.Amount)??0);
    }

    /// <summary>
    /// Records the balance change since <paramref name="mark"/> that no explicit row recorded since the mark explains, as one row. Zero writes
    /// nothing. Never throws (a capture point must never fail its route).
    /// </summary>
    internal static void Capture(AccountState account,Mark mark,string category,string source,string label,NativeWalletRef? reference=null,
        NativeWalletPlace? place=null,bool transfer=false)
    {
        try
        {
            var pending=account.WalletScratch?.Pending;
            var inner=(pending?.Sum(row=>row.Amount)??0)-mark.PendingSum;
            var amount=account.Commander.Credits-mark.Credits-inner;
            if(amount==0)return;
            Record(account,amount,category,source,label,reference,place,transfer);
            // The captured amount happened first; the rows recorded inside the capture (crew wages, later garnish) are deductions from it.
            var rows=account.WalletScratch!.Pending;
            if(rows.Count-1>mark.Pending){var row=rows[^1];rows.RemoveAt(rows.Count-1);rows.Insert(Math.Min(mark.Pending,rows.Count),row);}
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","capture.failed","A wallet capture failed; the reconciliation row covers it.",
                new Dictionary<string,string?>{["source"]=source},error);
        }
    }

    /// <summary>An explicit row of a known signed amount (the credits already moved, or move in this transaction).</summary>
    internal static void Record(AccountState account,long amount,string category,string source,string label,NativeWalletRef? reference=null,
        NativeWalletPlace? place=null,bool transfer=false)
    {
        if(amount==0)return;
        var scratch=account.WalletScratch??=new();
        scratch.Pending.Add(new NativeWalletRow{Amount=amount,Kind=transfer?Transfer:amount>0?Income:Expense,Category=Valid(category),
            Source=Clip(source,NativeWalletPolicy.MaximumSourceChars),Label=Clip(label,NativeWalletPolicy.MaximumLabelChars),Ref=reference,Place=place});
    }

    /// <summary>
    /// Names the writer of this transaction for the balance change no row explains (live grants, workspace edits, onboarding): the residue is
    /// written as this row instead of a <c>reconcile</c> row.
    /// </summary>
    internal static void Attribute(AccountState account,string category,string source,string label)
    {
        var scratch=account.WalletScratch??=new();
        scratch.Default=(Valid(category),Clip(source,NativeWalletPolicy.MaximumSourceChars),Clip(label,NativeWalletPolicy.MaximumLabelChars));
    }

    /// <summary>The route or RPC of this transaction, logged with a reconciliation row (diagnostics only).</summary>
    internal static void Origin(AccountState account,string origin)=>(account.WalletScratch??=new()).Origin=Clip(origin,NativeWalletPolicy.MaximumSourceChars);

    /// <summary>
    /// The end-of-transaction step (StateStore, after the operation, before the encode): for every account with a commander, appends the
    /// pending explicit rows and, when <c>Credits != LastBalance + sum(rows)</c>, one row for the difference (the attributed writer's, else a
    /// <c>reconcile</c> adjustment). An account without a ledger starts one only when its balance changed or a row is pending, anchored at the
    /// balance before the transaction, so loading older state or a transaction that moved no credits writes nothing.
    /// Returns the rows appended per account (for the terminal events).
    /// </summary>
    internal static Dictionary<string,List<NativeWalletRow>>? Settle(DatabaseState state,IReadOnlyDictionary<string,long> before,long now,
        (string Category,string Source,string Label)? writer=null,NativeWalletJournal? journal=null)
    {
        Dictionary<string,List<NativeWalletRow>>? appended=null;
        foreach(var (id,account) in state.Accounts)
        {
            var scratch=account.WalletScratch;account.WalletScratch=null;
            if(account.NativeSave is null&&account.NativeWallet is null)continue;
            var pending=scratch?.Pending??[];
            var after=account.Commander.Credits;
            var known=before.TryGetValue(id,out var start);
            if(account.NativeWallet is null)
            {
                if(pending.Count==0&&(known?start:0)==after)continue;
                account.NativeWallet=new NativeWalletLedger{LastBalance=known?start:0,Since=now};
            }
            var wallet=account.NativeWallet;wallet.Running=wallet.LastBalance;
            var residue=after-wallet.LastBalance-pending.Sum(row=>row.Amount);
            var played=NativeNotoriety.Played(account);
            List<NativeWalletRow>? rows=null;
            foreach(var row in pending)
            {
                if(row.Amount==0)continue;
                var added=Append(wallet,row,now,played);
                (rows??=[]).Add(added);
                // Garnish (CONCEPT 9.7.6): while a loan is overdue, 50 % of every income row leaves at once, as its own linked row.
                // The loan number is read before the garnish: one that clears the debt closes the loan (Fable audit 2026-11-12: the row named none).
                var loanId=account.NativeBank?.Loan?.Id;
                if(row.Kind==Income&&NativeBankLoans.Garnish(account,row.Amount,now) is var taken and >0)
                    rows.Add(Append(wallet,new NativeWalletRow{Amount=-taken,Kind=Expense,Category=Bank,Source="bank.garnish",
                        Label="-50% удержано банком (кредит "+loanId+")", // lang-ok: persisted (stored row label; RowLabel renders English)
                        Ref=new NativeWalletRef{Type="garnish",Id=loanId??"loan",
                            Of=added.Seq.ToString(CultureInfo.InvariantCulture)}},now,played));
            }
            if(residue!=0)
            {
                var attributed=scratch?.Default??writer;
                var row=attributed is var (category,source,label)
                    ?new NativeWalletRow{Amount=residue,Kind=residue>0?Income:Expense,Category=category,Source=source,Label=label}
                    :new NativeWalletRow{Amount=residue,Kind=Adjustment,Category=Other,Source=ReconcileSource,Label=ReconcileLabel};
                (rows??=[]).Add(Append(wallet,row,now,played));
                if(attributed is null)
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","reconcile","A balance change no capture point recorded was reconciled.",
                        new Dictionary<string,string?>{["account"]=id,["amount"]=residue.ToString(CultureInfo.InvariantCulture),["origin"]=scratch?.Origin??"unknown"});
            }
            // Rows were appended from LastBalance; the last one's BalanceAfter is the commander's balance (after any garnish).
            wallet.LastBalance=account.Commander.Credits;wallet.Running=null;
            Spill(id,wallet,journal);
            if(rows is not null)(appended??=new(StringComparer.Ordinal))[id]=rows;
        }
        return appended;
    }

    /// <summary>
    /// The reply of a committed call whose income <see cref="Settle"/> garnished (rows after <paramref name="since"/>), with the balance that is left in
    /// place of the one the route wrote. EVIDENCE (TEST-CHEATS.md "Why credits wait"): the client stores the credits of every reply as its balance
    /// and sends them back in finalCredits, so the ungarnished balance made its next trade or purchase fail with 409. Any other reply is unchanged.
    /// </summary>
    internal static NativeDataReply AfterGarnish(AccountState account,ulong since,NativeDataReply reply)
    {
        if(reply.Status!=200||account.NativeWallet is not {} wallet||wallet.Sequence==since)return reply;
        var taken=wallet.Rows.Where(row=>row.Seq>since&&row.Source=="bank.garnish").Sum(row=>-row.Amount);
        if(taken<=0)return reply;
        var left=account.Commander.Credits;
        var written=Saturate(left,taken).ToString(CultureInfo.InvariantCulture);
        // <credits>N</credits> or "credits": N, only where N is exactly the balance before the garnish.
        return reply with{Payload=System.Text.RegularExpressions.Regex.Replace(reply.Payload,"(<credits>|\"credits\":\\s*)"+written+"(?![0-9.])",
            match=>match.Groups[1].Value+left.ToString(CultureInfo.InvariantCulture))};
    }

    /// <summary>
    /// A stored first reply answered again to a repeated sale, with the balance of now: the garnish (<see cref="AfterGarnish"/>) came off after the reply was
    /// stored. Only the first credits member (the reply's own balance) is replaced; a reply without one is unchanged.
    /// </summary>
    internal static string WithBalance(string reply,long credits)=>
        new System.Text.RegularExpressions.Regex("(<credits>|\"credits\":\\s*)-?[0-9]+").Replace(reply,
            match=>match.Groups[1].Value+credits.ToString(CultureInfo.InvariantCulture),1);

    /// <summary>
    /// Moves the oldest rows beyond <see cref="NativeWalletPolicy.StateRows"/> to the monthly journal (written before the state commit that drops
    /// them; a failed write keeps them in state, up to <see cref="NativeWalletPolicy.RowCap"/>). Also migrates an S1 ledger of up to 2,000 rows on
    /// its first commit.
    /// </summary>
    internal static void Spill(string account,NativeWalletLedger wallet,NativeWalletJournal? journal)
    {
        if(journal is null||wallet.Rows.Count<=NativeWalletPolicy.StateRows+NativeWalletPolicy.SpillSlack)return;
        var spill=wallet.Rows.Take(wallet.Rows.Count-NativeWalletPolicy.StateRows).ToList();
        try{journal.Append(account,spill);wallet.Rows.RemoveRange(0,spill.Count);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","journal.write.failed","Wallet rows could not be moved to the journal; they stay in state.",
                new Dictionary<string,string?>{["account"]=account,["rows"]=spill.Count.ToString(CultureInfo.InvariantCulture)},error);
        }
    }

    /// <summary>Appends one row: sequence, time, balance after, retention and the rollups. Pure ledger arithmetic (a test seam).</summary>
    internal static NativeWalletRow Append(NativeWalletLedger wallet,NativeWalletRow row,long now,long played)
    {
        wallet.Sequence=checked(wallet.Sequence+1);
        row.Seq=wallet.Sequence;row.Utc=now;row.Played=played;
        row.BalanceAfter=Saturate(wallet.Running??wallet.LastBalance,row.Amount);
        wallet.Rows.Add(row);
        if(wallet.Rows.Count>NativeWalletPolicy.RowCap)wallet.Rows.RemoveRange(0,wallet.Rows.Count-NativeWalletPolicy.RowCap);
        var day=Day(now);
        var rollup=wallet.Days.Count>0&&wallet.Days[^1].Day==day?wallet.Days[^1]:wallet.Days.FirstOrDefault(value=>value.Day==day);
        if(rollup is null)
        {
            rollup=new NativeWalletDay{Day=day};
            wallet.Days.Add(rollup);wallet.Days.Sort((a,b)=>a.Day.CompareTo(b.Day));
            if(wallet.Days.Count>NativeWalletPolicy.DayCap)wallet.Days.RemoveRange(0,wallet.Days.Count-NativeWalletPolicy.DayCap);
        }
        if(row.Kind==Transfer)rollup.Transfers=Saturate(rollup.Transfers,row.Amount);
        else if(row.Amount>0)rollup.Income[row.Category]=Saturate(rollup.Income.GetValueOrDefault(row.Category),row.Amount);
        else rollup.Expense[row.Category]=Saturate(rollup.Expense.GetValueOrDefault(row.Category),row.Amount);
        if(rollup.Day==wallet.Days[^1].Day)rollup.BalanceEnd=row.BalanceAfter;
        if(row.Kind==Transfer)wallet.LifetimeTransfers=Saturate(wallet.LifetimeTransfers,row.Amount);
        else if(row.Amount>0)wallet.LifetimeIncome[row.Category]=Saturate(wallet.LifetimeIncome.GetValueOrDefault(row.Category),row.Amount);
        else wallet.LifetimeExpense[row.Category]=Saturate(wallet.LifetimeExpense.GetValueOrDefault(row.Category),row.Amount);
        wallet.Running=row.BalanceAfter;
        return row;
    }

    /// <summary>UTC day as yyyymmdd.</summary>
    internal static int Day(long unix){var d=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;return d.Year*10000+d.Month*100+d.Day;}
    internal static long Saturate(long a,long b){var sum=a+b;return ((a^sum)&(b^sum))<0?(a<0?long.MinValue:long.MaxValue):sum;}
    private static string Valid(string category)=>Categories.Contains(category)?category:Other;
    private static string Clip(string? text,int max)
    {
        text??="";
        text=new string(text.Where(ch=>!char.IsControl(ch)).ToArray());
        return text.Length<=max?text:text[..(char.IsHighSurrogate(text[max-1])?max-1:max)];
    }

    /// <summary>Load-time validation (StateStore), as for the other server-side ledgers. Null is an absent ledger.</summary>
    internal static bool Valid(NativeWalletLedger? ledger)
    {
        if(ledger is null)return true;
        if(ledger.Version!=NativeWalletLedger.CurrentVersion||ledger.Rows is not {} rows||ledger.Days is not {} days
            ||ledger.LifetimeIncome is not {} income||ledger.LifetimeExpense is not {} expense)return false;
        if(rows.Count>NativeWalletPolicy.RowCap||days.Count>NativeWalletPolicy.DayCap)return false;
        ulong previous=0;
        foreach(var row in rows)
        {
            if(row is null||row.Seq==0||row.Seq<=previous||row.Seq>ledger.Sequence||row.Amount==0||!Kinds.Contains(row.Kind)||!Categories.Contains(row.Category)
                ||row.Source is not {Length:>0 and <=NativeWalletPolicy.MaximumSourceChars}||row.Label is null||row.Label.Length>NativeWalletPolicy.MaximumLabelChars
                ||row.Ref is {} r&&(r.Type is not {Length:>0 and <=32}||r.Id is not {Length:>0 and <=NativeWalletPolicy.MaximumRefChars}||r.Of is {Length:>NativeWalletPolicy.MaximumRefChars})
                ||row.Place is {} p&&(p.SystemName is {Length:>NativeWalletPolicy.MaximumNameChars}||p.StationName is {Length:>NativeWalletPolicy.MaximumNameChars}))return false;
            previous=row.Seq;
        }
        var lastDay=0;
        foreach(var day in days)
        {
            if(day?.Income is null||day.Expense is null||day.Day<=lastDay||day.Day is <19700101 or >99991231)return false;
            if(day.Income.Keys.Any(key=>!Categories.Contains(key))||day.Expense.Keys.Any(key=>!Categories.Contains(key)))return false;
            if(day.Income.Values.Any(value=>value<0)||day.Expense.Values.Any(value=>value>0))return false;
            lastDay=day.Day;
        }
        return income.Keys.All(Categories.Contains)&&expense.Keys.All(Categories.Contains)&&income.Values.All(value=>value>=0)&&expense.Values.All(value=>value<=0);
    }
}

/// <summary>Per-transaction wallet notes of one account (never stored): the explicit rows recorded so far, the attributed writer, the origin.</summary>
internal sealed class NativeWalletScratch
{
    internal List<NativeWalletRow> Pending{get;}=[];
    internal (string Category,string Source,string Label)? Default{get;set;}
    internal string? Origin{get;set;}
}

/// <summary>
/// AccountState.NativeWallet (CONCEPT.md 9.1). Absent (null) in older state files and until the first credit change after this version, when
/// it starts at the balance before that change. Bounded: <see cref="NativeWalletPolicy.RowCap"/> rows, <see cref="NativeWalletPolicy.DayCap"/>
/// day rollups, lifetime totals per category. Compact JSON names keep a row near 120 bytes.
/// </summary>
public sealed class NativeWalletLedger
{
    internal const int CurrentVersion=1;
    public int Version{get;set;}=CurrentVersion;
    /// <summary>The last row id (monotonic per account).</summary>
    public ulong Sequence{get;set;}
    /// <summary>The balance after the newest row: the reconciliation anchor.</summary>
    public long LastBalance{get;set;}
    /// <summary>When the ledger started (unix seconds): the start of "all time".</summary>
    public long Since{get;set;}
    public List<NativeWalletRow> Rows{get;set;}=[];
    public List<NativeWalletDay> Days{get;set;}=[];
    public Dictionary<string,long> LifetimeIncome{get;set;}=new(StringComparer.Ordinal);
    public Dictionary<string,long> LifetimeExpense{get;set;}=new(StringComparer.Ordinal);
    public long LifetimeTransfers{get;set;}
    /// <summary>Running balance while a transaction appends rows (never stored).</summary>
    [JsonIgnore]internal long? Running{get;set;}
}

/// <summary>One wallet row (API-CONTRACT 4.2 shape when served).</summary>
public sealed class NativeWalletRow
{
    [JsonPropertyName("s")]public ulong Seq{get;set;}
    /// <summary>Server UTC, unix seconds.</summary>
    [JsonPropertyName("u")]public long Utc{get;set;}
    /// <summary>Played seconds (Exploration/Time_Played) at the row.</summary>
    [JsonPropertyName("p")]public long Played{get;set;}
    [JsonPropertyName("a")]public long Amount{get;set;}
    [JsonPropertyName("b")]public long BalanceAfter{get;set;}
    [JsonPropertyName("k")]public string Kind{get;set;}=NativeWallet.Income;
    [JsonPropertyName("c")]public string Category{get;set;}=NativeWallet.Other;
    [JsonPropertyName("o")]public string Source{get;set;}="";
    [JsonPropertyName("l")]public string Label{get;set;}="";
    [JsonPropertyName("r"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public NativeWalletRef? Ref{get;set;}
    [JsonPropertyName("w"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public NativeWalletPlace? Place{get;set;}
}
/// <summary>What a row refers to: mission, claim, commodity, module, ship, voucher, carrier, garnish (with <see cref="Of"/> = the income row's seq).</summary>
public sealed class NativeWalletRef
{
    [JsonPropertyName("t")]public string Type{get;set;}="";
    [JsonPropertyName("i")]public string Id{get;set;}="";
    [JsonPropertyName("q"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public long? Qty{get;set;}
    [JsonPropertyName("f"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? Of{get;set;}
}
/// <summary>Where the row happened (names as resolved at the time).</summary>
public sealed class NativeWalletPlace
{
    [JsonPropertyName("y")]public ulong SystemAddress{get;set;}
    [JsonPropertyName("n"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? SystemName{get;set;}
    [JsonPropertyName("m"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong MarketId{get;set;}
    [JsonPropertyName("t"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? StationName{get;set;}
}
/// <summary>One UTC day: income (≥ 0) and expense (≤ 0) per category, net transfers, and the balance at the day's last row.</summary>
public sealed class NativeWalletDay
{
    [JsonPropertyName("d")]public int Day{get;set;}
    [JsonPropertyName("i")]public Dictionary<string,long> Income{get;set;}=new(StringComparer.Ordinal);
    [JsonPropertyName("e")]public Dictionary<string,long> Expense{get;set;}=new(StringComparer.Ordinal);
    [JsonPropertyName("t")]public long Transfers{get;set;}
    [JsonPropertyName("b")]public long BalanceEnd{get;set;}
}
