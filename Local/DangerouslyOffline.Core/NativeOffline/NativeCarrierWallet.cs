using System.Globalization;
using System.Text.Json.Serialization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The owned carrier's finance ledger (CARRIER-WALLET.md, testing_tools/living-world/backend): every change of
/// <see cref="NativeOwnedCarrier.Balance"/> goes through this class (<see cref="Apply"/> or a <see cref="Journal"/>), which moves the balance and
/// appends the row in the same state transaction. POLICY (owner request 2026-11-08; not official behaviour). Persisted with the carrier; older state
/// loads null (an empty wallet starts on the first row). Rows hold a category code and small structured params only; the Russian display text
/// is rendered at read time (<see cref="NativeCarrierWalletText"/>), so wording can change without migrating state.
/// <para>Retention: rows of the last <see cref="RetentionDays"/> UTC days (and at most <see cref="MaximumRows"/>, oldest dropped first); the
/// per-category <see cref="Lifetime"/> totals keep counting every row ever written, dropped ones included.</para>
/// <para>Order: rows are appended in <see cref="NativeCarrierWalletRow.Seq"/> order, <see cref="NativeCarrierWalletRow.BalanceAfter"/> chains in that
/// order, and <see cref="NativeCarrierWalletRow.Utc"/> never decreases along it (a <see cref="Journal"/> lifts an earlier time to the last row's).</para>
/// </summary>
public sealed class NativeCarrierWallet
{
    /// <summary>Detailed rows, oldest first (seq ascending).</summary>
    public List<NativeCarrierWalletRow> Rows{get;set;}=[];
    /// <summary>Totals per category code over every row ever written (retention never drops them).</summary>
    public Dictionary<string,NativeCarrierWalletTotal> Lifetime{get;set;}=new();
    /// <summary>The last row's sequence number (0 before the first row).</summary>
    public long Sequence{get;set;}
    /// <summary>Unix time the lifetime totals start at: the carrier's purchase when bought with a wallet, else the first row (older carriers).</summary>
    public long SinceUnix{get;set;}

    /// <summary>POLICY (owner 2026-11-08): detailed rows for 60 UTC days; a generous hard cap as a safety net only.</summary>
    internal const int RetentionDays=60,MaximumRows=50_000;
    internal const long DaySeconds=86_400;
    internal static long DayStart(long unix)=>unix>=0?unix-unix%DaySeconds:unix-((unix%DaySeconds)+DaySeconds)%DaySeconds;

    /// <summary>
    /// Structure only (a wallet bug must never make the state file unloadable, StateStore refuses an invalid carrier): no null rows or totals. The
    /// chain, the order and the cap are not checked here; the next commit applies retention and the cap again.
    /// </summary>
    internal static bool Valid(NativeCarrierWallet? wallet)=>wallet is null||wallet.Rows is not null&&wallet.Lifetime is not null&&wallet.Sequence>=0
        &&wallet.Rows.All(row=>row is not null&&row.Code is not null)&&wallet.Lifetime.Values.All(total=>total is not null);

    internal enum Kind{Income,Expense,Transfer}
    /// <summary>A category: code (persisted), Russian label, English label (chat mail; the terminal's English requests), kind, and whether its rows move the balance.</summary>
    internal sealed record Category(string Code,string Russian,string English,Kind Kind,bool Moves=true)
    {
        /// <summary>The label in the language of the current terminal request (Russian outside one).</summary>
        internal string Label=>Tr(Russian,English);
        internal string KindName=>Kind switch{Kind.Income=>"income",Kind.Expense=>"expense",_=>"transfer"};
    }
    internal const string Services="svc",Redemption="red",BarSales="barS",WarehouseSales="whS",MarketSales="mktS",Upkeep="upk",BarPurchases="barB",
        WarehousePurchases="whB",Orders="ord",MarketPurchases="mktB",Modules="mod",Owner="own",Reserve="res",Contracts="ctr";
    /// <summary>The categories in display order (the terminal concept's WCAT_ORDER). "res" rows record an order reserve and never move the balance.</summary>
    internal static readonly Category[] Categories=
    [
        new(Services,"Услуги пилотам","Pilot services",Kind.Income), // lang-ok: paired ru/en, Label picks per request
        new(Redemption,"Обналичивание","Redemption Office",Kind.Income), // lang-ok: paired ru/en, Label picks per request
        new(BarSales,"Бар: продажи","Bar sales",Kind.Income), // lang-ok: paired ru/en, Label picks per request
        new(WarehouseSales,"Тайный склад: продажи","Secure Warehouse sales",Kind.Income), // lang-ok: paired ru/en, Label picks per request
        new(MarketSales,"Рынок: продажи","Market sales",Kind.Income), // lang-ok: paired ru/en, Label picks per request
        new(Upkeep,"Содержание","Upkeep",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(BarPurchases,"Бар: закупки","Bar purchases",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(WarehousePurchases,"Тайный склад: закупки","Secure Warehouse purchases",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(Orders,"Заказы доставки","Delivery orders",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(MarketPurchases,"Рынок: закупки","Market purchases",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(Modules,"Модули и оформление","Modules and livery",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(Contracts,"Контракты верфи","Shipyard contracts",Kind.Expense), // lang-ok: paired ru/en, Label picks per request
        new(Owner,"Переводы командира","Owner transfers",Kind.Transfer), // lang-ok: paired ru/en, Label picks per request
        new(Reserve,"Резерв под заказы","Order reserve",Kind.Transfer,Moves:false), // lang-ok: paired ru/en, Label picks per request
    ];
    private static readonly Dictionary<string,(Category Category,int Order)> ByCode=Categories.Select((category,index)=>(category,index))
        .ToDictionary(pair=>pair.category.Code,pair=>(pair.category,pair.index),StringComparer.Ordinal);
    /// <summary>The category of <paramref name="code"/>; an unknown code (a newer server's row) reads as a transfer that moved the balance.</summary>
    internal static Category Of(string code)=>ByCode.TryGetValue(code,out var found)?found.Category:new(code,code,code,Kind.Transfer);
    internal static bool Known(string code)=>ByCode.ContainsKey(code);

    /// <summary>
    /// The choke point for one operation: moves the balance by <paramref name="amount"/> (checked) and appends one <paramref name="code"/> row at
    /// <paramref name="utc"/>. A "res" row records <paramref name="amount"/> without moving the balance.
    /// </summary>
    /// <param name="frequent">A frequent operation (the commander's own bar purchases, <see cref="NativeCarrierWalletRow.Frequent"/>): kept one by
    /// one for 48 h, then rolled up per UTC day like the simulated rows. Owner transfers, upkeep, installs and orders are never frequent.</param>
    internal static NativeCarrierWalletRow Apply(NativeOwnedCarrier carrier,long amount,string code,IReadOnlyDictionary<string,string>? parameters,long utc,
        bool frequent=false)
    {
        var journal=new Journal(carrier,frequent:frequent);
        if(Of(code).Moves)journal.Move(code,amount);else journal.Note(code,amount);
        if(parameters is not null)foreach(var (key,value) in parameters)journal.Set(code,key,value);
        journal.Close(utc,force:true);
        return journal.Commit(utc)[^1];
    }

    /// <summary>
    /// Undoes balance moves of a <see cref="Journal"/> that was never committed (a failed catch-up restores the balance it started from). The
    /// wallet itself is untouched: a journal appends only on <see cref="Journal.Commit"/>.
    /// </summary>
    internal static void RestoreUncommitted(NativeOwnedCarrier carrier,long balance)=>carrier.Balance=balance;

    /// <summary>
    /// Staged wallet writes of one catch-up or operation. <see cref="Move"/> changes the balance at once (same arithmetic as before the wallet, so
    /// simulation outcomes are unchanged) and sums the amount per category; <see cref="Close"/> stages one row per category with a non-zero amount,
    /// in display order, at one time; <see cref="Commit"/> appends the staged rows, adds the lifetime totals and applies retention. Nothing reaches
    /// the wallet before Commit, so a catch-up that throws leaves it unchanged (<see cref="RestoreUncommitted"/> undoes the balance).
    /// </summary>
    /// <param name="simulated">The rows are simulated NPC activity (<see cref="NativeCarrierWalletRow.SimulatedHourly"/>): hourly for 48 h, then
    /// rolled up per UTC day (<see cref="RollUp"/>). Owner operations, upkeep and orders are never simulated rows.</param>
    /// <param name="frequent">The rows are frequent operations (see <see cref="Apply"/>).</param>
    internal sealed class Journal(NativeOwnedCarrier carrier,bool simulated=false,bool frequent=false)
    {
        private readonly int roll=simulated?NativeCarrierWalletRow.SimulatedHourly:frequent?NativeCarrierWalletRow.Frequent:NativeCarrierWalletRow.Individual;
        private readonly Dictionary<string,(long Amount,Dictionary<string,string>? Parameters)> open=new(StringComparer.Ordinal);
        private readonly List<NativeCarrierWalletRow> staged=[];
        private long chained=carrier.Balance;
        private long lastUtc=carrier.Wallet?.Rows is {Count:>0} rows?rows[^1].Utc:long.MinValue;
        internal NativeOwnedCarrier Carrier=>carrier;
        internal int Staged=>staged.Count;

        /// <summary>Moves the balance by <paramref name="amount"/> (checked) under <paramref name="code"/>.</summary>
        internal void Move(string code,long amount)
        {
            if(!Of(code).Moves)throw new InvalidOperationException("A non-moving wallet category cannot move the balance.");
            carrier.Balance=checked(carrier.Balance+amount);
            Add(code,amount);
        }
        /// <summary>Records <paramref name="amount"/> under a non-moving category (an order reserve) without touching the balance.</summary>
        internal void Note(string code,long amount)
        {
            if(Of(code).Moves)throw new InvalidOperationException("A moving wallet category must move the balance.");
            Add(code,amount);
        }
        private void Add(string code,long amount)
        {
            var entry=open.GetValueOrDefault(code);
            open[code]=(checked(entry.Amount+amount),entry.Parameters);
        }
        /// <summary>Adds <paramref name="count"/> to the numeric param <paramref name="key"/> of the open <paramref name="code"/> row.</summary>
        internal void Count(string code,string key,long count)
        {
            var entry=open.GetValueOrDefault(code);
            var parameters=entry.Parameters??new(StringComparer.Ordinal);
            var before=parameters.TryGetValue(key,out var text)&&long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:0;
            parameters[key]=checked(before+count).ToString(CultureInfo.InvariantCulture);
            open[code]=(entry.Amount,parameters);
        }
        internal void Set(string code,string key,string value)
        {
            var entry=open.GetValueOrDefault(code);
            var parameters=entry.Parameters??new(StringComparer.Ordinal);
            parameters[key]=value;
            open[code]=(entry.Amount,parameters);
        }
        /// <summary>
        /// Stages the open categories as rows at <paramref name="utc"/> (lifted to the last row's time if earlier): one row per category with a
        /// non-zero amount, all of them with <paramref name="force"/>. Throws when the staged chain differs from the balance (a move bypassed the journal).
        /// </summary>
        internal void Close(long utc,bool force=false)
        {
            utc=Math.Max(utc,lastUtc);
            foreach(var (code,(amount,parameters)) in open.OrderBy(pair=>ByCode.TryGetValue(pair.Key,out var known)?known.Order:int.MaxValue).ThenBy(pair=>pair.Key,StringComparer.Ordinal))
            {
                if(amount==0&&!force)continue;
                if(Of(code).Moves)chained=checked(chained+amount);
                staged.Add(new(){Utc=utc,Code=code,Amount=amount,BalanceAfter=chained,System=carrier.SystemAddress,
                    Roll=roll,
                    Params=parameters is {Count:>0}?new(parameters,StringComparer.Ordinal):null});
                lastUtc=utc;
            }
            open.Clear();
            if(chained!=carrier.Balance)throw new InvalidOperationException("The carrier balance moved outside the wallet.");
        }
        /// <summary>
        /// Appends the staged rows (numbered), adds them to the lifetime totals, rolls up rows older than 48 h (<see cref="RollUp"/>;
        /// <paramref name="rollUp"/> false: test seam only) and applies retention at <paramref name="now"/>; returns the appended rows.
        /// All or nothing: the new rows, totals and sequence are built on copies and swapped in at the end, so a throw anywhere (checked
        /// arithmetic of the roll-up included) leaves the wallet exactly as it was.
        /// </summary>
        internal IReadOnlyList<NativeCarrierWalletRow> Commit(long now,bool rollUp=true)
        {
            if(open.Count>0)throw new InvalidOperationException("A wallet journal was committed with an open period.");
            if(staged.Count==0)return [];
            var wallet=carrier.Wallet;
            var rows=new List<NativeCarrierWalletRow>((wallet?.Rows.Count??0)+staged.Count);
            if(wallet is not null)rows.AddRange(wallet.Rows);
            var lifetime=wallet?.Lifetime.ToDictionary(pair=>pair.Key,pair=>UnknownMembers.Carry(pair.Value,new NativeCarrierWalletTotal{Income=pair.Value.Income,Expense=pair.Value.Expense,Count=pair.Value.Count}))
                ??new Dictionary<string,NativeCarrierWalletTotal>();
            var sequence=wallet?.Sequence??0;
            var numbered=staged.Select(row=>new NativeCarrierWalletRow{Seq=checked(++sequence),Utc=row.Utc,Code=row.Code,Amount=row.Amount,BalanceAfter=row.BalanceAfter,
                System=row.System,Roll=row.Roll,Params=row.Params}).ToArray();
            foreach(var row in numbered)
            {
                rows.Add(row);
                if(!lifetime.TryGetValue(row.Code,out var total))lifetime[row.Code]=total=new();
                if(row.Amount>0)total.Income=Saturate(total.Income,row.Amount);else total.Expense=Saturate(total.Expense,row.Amount);
                total.Count=Saturate(total.Count,1);
            }
            if(rollUp)rows=RollUp(rows,now);
            Prune(rows,now);
            // Swap in: nothing above touched the wallet.
            wallet=carrier.Wallet??=new(){SinceUnix=staged[0].Utc};
            wallet.Rows=rows;wallet.Lifetime=lifetime;wallet.Sequence=sequence;
            var committed=numbered;
            staged.Clear();
            return committed;
        }
    }

    /// <summary>Drops rows older than <see cref="RetentionDays"/> UTC days before <paramref name="now"/>'s day, then the oldest beyond <see cref="MaximumRows"/>.</summary>
    internal static void Prune(NativeCarrierWallet wallet,long now)=>Prune(wallet.Rows,now);
    private static void Prune(List<NativeCarrierWalletRow> rows,long now)
    {
        var cutoff=DayStart(now)-RetentionDays*DaySeconds;
        var old=0;
        while(old<rows.Count&&rows[old].Utc<cutoff)old++;
        old=Math.Max(old,rows.Count-MaximumRows);
        if(old>0)rows.RemoveRange(0,old);
    }

    /// <summary>POLICY (owner 2026-11-08, state-size budget): simulated rows stay hourly for this long, then fold into daily rows.</summary>
    internal const long HourlySeconds=48*3_600;

    /// <summary>
    /// Folds simulated rows older than <see cref="HourlySeconds"/> before <paramref name="now"/> into daily rows. A run = the maximal contiguous
    /// (seq order) simulated rows of one UTC day older than the cutoff; owner operations, upkeep and orders end a run and are never touched, so
    /// their balanceAfter stays exact. A run with any hourly row becomes one row per category (display order): amount and every numeric param
    /// summed, "h" = the hourly rows folded, the time and system of the run's last row, the seqs of the run's last rows, balanceAfter chained from
    /// the balance before the run, so the last one equals the balance after the last folded row. Normally one row per (UTC day, category); a day
    /// with an owner operation between simulated hours keeps one per run. Deterministic and idempotent: the result depends only on the rows and
    /// the cutoff, and a day folded in parts (the cutoff crossing it over several commits) ends as if folded at once. Lifetime totals, day sums
    /// and every day's closing balance are unchanged.
    /// </summary>
    internal static void RollUp(NativeCarrierWallet wallet,long now)=>wallet.Rows=RollUp(wallet.Rows,now);

    /// <summary>The rows after the roll-up at <paramref name="now"/>: <paramref name="rows"/> itself when nothing folds, else a new list (the input is not changed).</summary>
    private static List<NativeCarrierWalletRow> RollUp(List<NativeCarrierWalletRow> rows,long now)
    {
        var cutoff=now-HourlySeconds;
        var end=0;var due=false;
        while(end<rows.Count&&rows[end].Utc<cutoff){due|=Folds(rows[end]);end++;}
        if(!due)return rows;
        var result=new List<NativeCarrierWalletRow>(rows.Count);
        for(var i=0;i<end;)
        {
            if(rows[i].Roll==NativeCarrierWalletRow.Individual){result.Add(rows[i++]);continue;}
            var day=DayStart(rows[i].Utc);var j=i;var fold=false;
            while(j<end&&rows[j].Roll!=NativeCarrierWalletRow.Individual&&DayStart(rows[j].Utc)==day){fold|=Folds(rows[j]);j++;}
            if(fold&&Fold(rows,i,j) is {} folded)result.AddRange(folded);else for(var k=i;k<j;k++)result.Add(rows[k]);
            i=j;
        }
        for(var k=end;k<rows.Count;k++)result.Add(rows[k]);
        return result;
    }
    /// <summary>A row the roll-up still has to fold (a simulated hour or a frequent operation; a daily total is already folded).</summary>
    private static bool Folds(NativeCarrierWalletRow row)=>row.Roll is NativeCarrierWalletRow.SimulatedHourly or NativeCarrierWalletRow.Frequent;

    /// <summary>The daily rows of the run rows[start..end) (see <see cref="RollUp"/>); null (left as it is) when its chain is inconsistent.</summary>
    private static List<NativeCarrierWalletRow>? Fold(List<NativeCarrierWalletRow> rows,int start,int end)
    {
        var first=rows[start];var last=rows[end-1];
        var balance=Of(first.Code).Moves?first.BalanceAfter-first.Amount:first.BalanceAfter;
        // Group = category + the non-numeric params (labels such as who=cmdr stay apart); numeric params are summed, "h" counts the folded entries.
        var sums=new Dictionary<string,(string Code,long Amount,SortedDictionary<string,long> Counts,SortedDictionary<string,string> Labels)>(StringComparer.Ordinal);
        for(var k=start;k<end;k++)
        {
            var row=rows[k];
            var labels=new SortedDictionary<string,string>(StringComparer.Ordinal);
            foreach(var (key,text) in row.Params??[])
                if(!long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _))labels[key]=text;
            var group=row.Code+"\u0001"+string.Join("\u0001",labels.Select(pair=>pair.Key+"="+pair.Value));
            if(!sums.TryGetValue(group,out var sum))sums[group]=sum=(row.Code,0,new(StringComparer.Ordinal),labels);
            foreach(var (key,text) in row.Params??[])
                if(key!="h"&&long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value))sum.Counts[key]=checked(sum.Counts.GetValueOrDefault(key)+value);
            sum.Counts["h"]=checked(sum.Counts.GetValueOrDefault("h")+(row.Roll==NativeCarrierWalletRow.DailyTotal?Math.Max(1,row.Number("h")):1));
            sums[group]=(sum.Code,checked(sum.Amount+row.Amount),sum.Counts,sum.Labels);
        }
        var folded=new List<NativeCarrierWalletRow>(sums.Count);
        var seq=end-sums.Count;
        foreach(var (_,(code,amount,counts,labels)) in sums.OrderBy(pair=>ByCode.TryGetValue(pair.Value.Code,out var known)?known.Order:int.MaxValue).ThenBy(pair=>pair.Key,StringComparer.Ordinal))
        {
            if(Of(code).Moves)balance=checked(balance+amount);
            var parameters=counts.ToDictionary(pair=>pair.Key,pair=>pair.Value.ToString(CultureInfo.InvariantCulture),StringComparer.Ordinal);
            foreach(var (key,text) in labels)parameters[key]=text;
            folded.Add(new(){Seq=rows[seq++].Seq,Utc=last.Utc,Code=code,Amount=amount,BalanceAfter=balance,System=last.System,Roll=NativeCarrierWalletRow.DailyTotal,
                Params=parameters});
        }
        return balance==last.BalanceAfter?folded:null;
    }

    private static long Saturate(long total,long add)
    {
        var sum=unchecked(total+add);
        if(((total^sum)&(add^sum))<0)return add>0?long.MaxValue:long.MinValue;
        return sum;
    }
}

/// <summary>One wallet row (compact persisted names; Params small structured fields, decimal numbers as invariant strings).</summary>
public sealed class NativeCarrierWalletRow
{
    [JsonPropertyName("s")]public long Seq{get;set;}
    /// <summary>Unix seconds (a simulated NPC period: its start; the weekly upkeep: its Thursday 07:00 UTC boundary, lifted to the last row's time).</summary>
    [JsonPropertyName("t")]public long Utc{get;set;}
    [JsonPropertyName("c")]public string Code{get;set;}="";
    /// <summary>Signed credits: + into the carrier bank, - out of it ("res": the reserved amount, the balance does not move).</summary>
    [JsonPropertyName("a")]public long Amount{get;set;}
    [JsonPropertyName("b")]public long BalanceAfter{get;set;}
    /// <summary>The carrier's system when the row was written (the row's place); 0 unknown.</summary>
    [JsonPropertyName("y")][JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong System{get;set;}
    [JsonPropertyName("p")][JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public Dictionary<string,string>? Params{get;set;}
    /// <summary>
    /// <see cref="Individual"/> (omitted): an operation kept as it is for 60 days; <see cref="SimulatedHourly"/>: one simulated NPC period;
    /// <see cref="DailyTotal"/>: simulated periods and frequent operations of one UTC day rolled up (<see cref="NativeCarrierWallet.RollUp"/>; param
    /// "h" = entries folded); <see cref="Frequent"/>: an operation kept one by one for 48 h, then rolled up (the commander's own bar purchases).
    /// </summary>
    [JsonPropertyName("r")][JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int Roll{get;set;}
    internal const int Individual=0,SimulatedHourly=1,DailyTotal=2,Frequent=3;

    internal long Number(string key)=>Params?.GetValueOrDefault(key) is {} text&&long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:0;
    internal string? Text(string key)=>Params?.GetValueOrDefault(key);
}

/// <summary>Lifetime totals of one category: the sum of positive amounts, the sum of negative ones, and the number of rows.</summary>
public sealed class NativeCarrierWalletTotal
{
    [JsonPropertyName("i")]public long Income{get;set;}
    [JsonPropertyName("e")]public long Expense{get;set;}
    [JsonPropertyName("n")]public long Count{get;set;}
}
