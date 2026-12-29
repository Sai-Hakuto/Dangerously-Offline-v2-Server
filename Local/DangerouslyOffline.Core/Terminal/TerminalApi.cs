using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>Where the terminal reads the commander's state: a session's store (inside its lock) and its name catalogs.</summary>
internal interface ITerminalSource
{
    Task<T> ReadAsync<T>(Func<DatabaseState,T> read);
    Task<T> ReadColonyAsync<T>(Func<DatabaseState,T> read)=>ReadAsync(read);
    /// <summary>One state transaction for an action (serialized with the game's data calls; a throw writes nothing).</summary>
    Task<T> UpdateAsync<T>(Func<DatabaseState,T> update);
    ITerminalNames Names{get;}
    /// <summary>The faction table of one system (the reputation read's current system); null when the system has none. Runs outside the store transaction and loads one shard at most.
    /// Throws <see cref="TimeoutException"/> when it cannot be read now, which the read answers state_busy: null must never stand for "busy".</summary>
    Task<IReadOnlyList<Economy.StarsystemFaction>?> SystemFactionsAsync(ulong system)=>Task.FromResult<IReadOnlyList<Economy.StarsystemFaction>?>(null);
    /// <summary>The wallet's monthly journal (rows older than the newest 500); null: state rows only.</summary>
    NativeWalletJournal? Journal{get;}
    /// <summary>server.json online.bank.paymentMission of this session (default on).</summary>
    bool PaymentMission=>true;
    /// <summary>The carrier services exist on this source (false in tools and tests without a game host: the carrier endpoints answer 404 <c>not_found</c>).</summary>
    bool CarrierServed=>false;
    /// <summary>One carrier call (contract 4.8-4.10) in the commander's store transaction, serialized with the game's data calls: the carrier pre-pass,
    /// the call, the pre-pass again; a throw writes nothing. Only called when <see cref="CarrierServed"/>.</summary>
    Task<T> CarrierAsync<T>(Func<DatabaseState,AccountState,TerminalCarrierServices,T> call)=>throw new NotSupportedException();
    /// <summary>The crisis list (Mission Control; null: not served on this source, the endpoint answers 404 <c>not_found</c>). Read outside the store transaction: it holds no state and opens no shard.</summary>
    NativeCrisisBoard? CrisisBoard=>null;
    NativeRouteFinder? RouteFinder=>null;
    /// <summary>The guard probe of this session (TEST server only; null or not enabled: the guard endpoints answer 404 <c>not_found</c>).</summary>
    NativeGuardProbeServices? Guard=>null;
    /// <summary>One guard request from the terminal: <paramref name="call"/> runs under the session's call gate, so no game data call can discard what it
    /// staged or take its seq before the commit (the chat command stages inside a dispatch and commits after it, under the same gate). Memory only:
    /// no store transaction. Only called when <see cref="Guard"/> is enabled.</summary>
    Task<T> GuardAsync<T>(Func<NativeGuardProbeServices,T> call)=>throw new NotSupportedException();
    /// <summary>The navigator of this session (TEST server only; null or not enabled: the nav endpoints answer 404 <c>not_found</c>).</summary>
    NativeNavigatorServices? Navigator=>null;
    /// <summary>Playable colonisation of this session (null or not enabled: the colony endpoints answer 404 <c>not_found</c>; TERMINAL-API.md section 17).</summary>
    NativeColonisationServices? Colonisation=>null;
    /// <summary>One colony action in the commander's store transaction, serialized with the game's data calls; the source refreshes its colony sites and
    /// announces the changed system after the commit. A throw writes nothing. Only called when <see cref="Colonisation"/> is enabled.</summary>
    Task<T> ColonyAsync<T>(Func<DatabaseState,AccountState,T> call)=>throw new NotSupportedException();
    /// <summary>The commanders' last journal places of this session (the Missions tab's groups); null: the groups use the save only.</summary>
    NativeCommanderPlaces? Places=>null;
    /// <summary>Whether the served Powerplay catalogue names a power (null: no Powerplay on this source; the powerplay actions answer 404 <c>not_found</c>).</summary>
    Func<uint,bool>? PowerServed=>null;
    /// <summary>The served Powerplay rank table (null: no pack; the reputation read shows no power rank).</summary>
    NativePowerplayRanks.Table? PowerRanks=>null;
    /// <summary>The served permit catalogue of an account (id to listed system count; NativePermitShop.Catalogue). Null: no permit shop on this
    /// source (the permit endpoints answer 404 <c>not_found</c>).</summary>
    Func<AccountState,IReadOnlyDictionary<uint,int>>? PermitCatalogue=>null;
}

/// <summary>
/// The personal terminal's read API, phase S1 (testing_tools/TerminalConcept/API-CONTRACT.md section 4, TERMINAL-API.md): logical paths under
/// <c>/edo/v1/</c> carried by the game link's <c>/game/invoke</c> with Kind <c>overlay</c>. The account is always the caller's session account
/// (the lease of the bearer); any account, commander or FID in a request is ignored. Reads are rate-limited per account (2/s, burst 10);
/// actions (POST) are limited to 10/min and answer <c>action_unavailable</c> in S1. One instance per server process.
/// </summary>
public sealed partial class TerminalApi
{
    public const string Prefix="/edo/v1/";
    public const double ReadsPerSecond=2,ActionsPerMinute=10;
    public const int ReadBurst=10,ActionBurst=10;
    internal const int TransactionPage=50,TransactionMax=100,ClaimPage=50,RecentRows=6;
    /// <summary>A claim is "due soon" below this many played seconds (CONCEPT.md 3.1: 3 h).</summary>
    internal const long DueSoonPlayed=3*3600;
    private readonly TerminalEventBus? bus;
    private readonly Func<long> clock,millis;
    private readonly string server;
    private readonly object gate=new();
    private readonly Dictionary<string,(Bucket Reads,Bucket Actions)> buckets=new(StringComparer.Ordinal);
    /// <summary>The longest a read answers for, below the launcher relay's 10 s: past it the caller gets state_busy and the read goes on in-flight.</summary>
    internal static readonly TimeSpan DefaultReadBudget=TimeSpan.FromSeconds(8);
    private readonly TimeSpan readBudget;
    private readonly Dictionary<(string Account,string Route),(string Query,Task<GameLinkReply> Read)> inFlight=[];
    private sealed class Bucket
    {
        private readonly double capacity,perMillisecond;private double tokens;private long last;
        internal Bucket(double capacity,double perMillisecond,long now){this.capacity=capacity;this.perMillisecond=perMillisecond;tokens=capacity;last=now;}
        /// <summary>Takes one token, or returns the milliseconds until one is available.</summary>
        internal long Take(long now)
        {
            tokens=Math.Min(capacity,tokens+Math.Max(0,now-last)*perMillisecond);last=Math.Max(last,now);
            if(tokens>=1){tokens-=1;return 0;}
            return (long)Math.Ceiling((1-tokens)/perMillisecond);
        }
    }

    /// <param name="clock">Unix seconds (dates, played-time fallbacks).</param>
    /// <param name="millis">Monotonic milliseconds for the rate limits.</param>
    /// <param name="readBudget">How long a read may take before its caller is answered state_busy (default <see cref="DefaultReadBudget"/>).</param>
    public TerminalApi(TerminalEventBus? bus=null,string server="rs77",Func<long>? clock=null,Func<long>? millis=null,TimeSpan? readBudget=null)
    {
        this.bus=bus;this.server=server;this.readBudget=readBudget??DefaultReadBudget;
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        this.millis=millis??(()=>Environment.TickCount64);
    }

    internal async Task<GameLinkReply> HandleAsync(string? accountId,GameLinkRequest request,ITerminalSource source)
    {
        // The texts of this request follow the terminal's language (TerminalLanguage: uiLanguage, else language; absent: English). The in-flight
        // read key holds every field, so callers in two languages never share one read.
        TerminalLanguage.Set(TerminalLanguage.FromFields(request.Fields));
        if(string.IsNullOrEmpty(accountId))return Error(401,"unauthorized",Tr("Сессия недействительна.","Invalid session."));
        TerminalLanguage.Remember(accountId,TerminalLanguage.Code);   // this account's event stream follows its terminal
        if(request.Method is not("GET" or "POST")||request.Path is not {} path||!path.StartsWith(Prefix,StringComparison.Ordinal)||path.Length>256)
            return Error(400,"bad_request",Tr("Неверный запрос.","Bad request."));
        var fields=request.Fields??new Dictionary<string,string>();
        var route=path[Prefix.Length..].TrimEnd('/');
        // The navigator's STOP is never rate-limited (neither bucket): it must get through after a burst of other buttons or reads. It only queues an
        // abort intent in memory (one per request), so it costs nothing to serve.
        var navStop=request.Method=="POST"&&route=="nav/stop";
        var retry=navStop?0:Limit(accountId,request.Method=="POST");
        if(retry>0)return Error(429,"rate_limited",Tr("Слишком много запросов.","Too many requests."),retryAfterMs:retry);
        // Actions (phase S2: claim pay, pay all, dispute; the bank is S3): TerminalApiActions.cs.
        if(request.Method=="POST")return await ActionAsync(accountId,route,fields,request.Body,source).ConfigureAwait(false);
        return await GuardedReadAsync(accountId,route,fields,source).ConfigureAwait(false);
    }

    private static GameLinkReply Busy()=>Error(423,"state_busy",Tr("Сервер занят, повторите.","Server busy, retry."),retryAfterMs:500);

    /// <summary>
    /// At most one read per account and route runs at a time, and a caller waits at most the read budget. The same request again joins the running read; the same route with other
    /// fields is refused with state_busy. A read past the budget keeps running and stays in-flight, so a client that retries every few seconds cannot pile reads up behind the gates.
    /// </summary>
    private async Task<GameLinkReply> GuardedReadAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        var query=string.Join("\n",fields.OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>pair.Key+"="+pair.Value));
        var key=(accountId,route);
        Task<GameLinkReply> read;
        lock(gate)
        {
            if(inFlight.TryGetValue(key,out var running))
            {
                if(running.Query!=query)return Busy();
                read=running.Read;
            }
            else
            {
                read=Task.Run(()=>ReadAsync(accountId,route,fields,source));
                inFlight[key]=(query,read);
                _=read.ContinueWith(_=>{lock(gate)inFlight.Remove(key);},CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            }
        }
        try{return await read.WaitAsync(readBudget).ConfigureAwait(false);}
        catch(TimeoutException){return Busy();}
    }

    private async Task<GameLinkReply> ReadAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        if(route=="reputation")return await ReputationReadAsync(accountId,source).ConfigureAwait(false);
        if(route=="crises")return await CrisisReadAsync(accountId,fields,source).ConfigureAwait(false);
        if(route=="guard")return await GuardReadAsync(accountId,source).ConfigureAwait(false);
        if(route=="colony")return await ColonyReadAsync(accountId,source).ConfigureAwait(false);
        if(route=="nav"||route.StartsWith("nav/",StringComparison.Ordinal))return await NavReadAsync(accountId,route,fields,source).ConfigureAwait(false);
        if(route is "routes" or "market")return await RouteReadAsync(accountId,route,fields,source).ConfigureAwait(false);
        // The bank read applies the bank's weekly step first, so it is a (usually empty) transaction: TerminalApiBank.cs.
        if(route=="bank")return await BankReadAsync(accountId,source).ConfigureAwait(false);
        // The carrier reads run the carrier catch-up first, in the commander's transaction: TerminalApiCarrier.cs.
        if(route.StartsWith("carrier/",StringComparison.Ordinal))return await CarrierReadAsync(accountId,route,fields,source).ConfigureAwait(false);
        // The justice ledger's deadline rules are lazy (NativeJustice.Sweep): the reads that show claims apply them first, in a (usually empty) transaction.
        var sweep=route is "overview"||route=="broker"&&BrokerOn||route.StartsWith("justice/",StringComparison.Ordinal);
        try
        {
            GameLinkReply Build(DatabaseState state)
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
                if(sweep)NativeJustice.Sweep(account,clock());
                if(route=="broker"&&sweep)NativeShadowBroker.Sweep(account,clock()); // the identity's lifetime is lazy too (docs/SHADOW-BROKER-SPEC.md 5.5)
                var context=new Context(account,source.Names,clock(),NativeNotoriety.Played(account),accountId,source.Journal,state){Places=source.Places,PowerServed=source.PowerServed,PowerRanks=source.PowerRanks,PermitCatalogue=source.PermitCatalogue};
                // The position is read under the store lock: every event newer than it describes a change this snapshot does not contain.
                var seq=bus?.Position(accountId)??"e0:0";
                JsonNode? data;
                try{data=Route(route,fields,context);}
                catch(TerminalRequestException error){return Error(error.Status,error.Code,error.Message,error.Details);}
                return data is null?Error(404,route.StartsWith("justice/claims/",StringComparison.Ordinal)?"claim_not_found":"not_found",Tr("Не найдено.","Not found."))
                    :Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(context.Now),["seq"]=seq},["data"]=data});
            }
            return await (sweep?source.UpdateAsync(Build):source.ReadAsync(Build)).ConfigureAwait(false);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Error(423,"state_busy",Tr("Сервер занят, повторите.","Server busy, retry."),retryAfterMs:500);}
    }

    private long Limit(string account,bool action)
    {
        var now=millis();
        lock(gate)
        {
            if(!buckets.TryGetValue(account,out var pair))
                buckets[account]=pair=(new Bucket(ReadBurst,ReadsPerSecond/1000,now),new Bucket(ActionBurst,ActionsPerMinute/60_000,now));
            return (action?pair.Actions:pair.Reads).Take(now);
        }
    }

    private sealed record Context(AccountState Account,ITerminalNames Names,long Now,long Played,string AccountId="",NativeWalletJournal? Journal=null,DatabaseState? State=null,
        bool PaymentMission=true)
    {
        /// <summary>The commanders' last journal places (the Missions tab's groups); null: the save only.</summary>
        internal NativeCommanderPlaces? Places{get;init;}
        /// <summary>The source's Powerplay catalogue check and rank table (null: no Powerplay).</summary>
        internal Func<uint,bool>? PowerServed{get;init;}
        internal NativePowerplayRanks.Table? PowerRanks{get;init;}
        /// <summary>The source's served permit catalogue (null: no permit shop).</summary>
        internal Func<AccountState,IReadOnlyDictionary<uint,int>>? PermitCatalogue{get;init;}
        internal NativeWalletLedger? Wallet=>Account.NativeWallet;
        /// <summary>Docked by the same rule the payment uses (NativeJusticeActions.Docked), so a verified quote total is the charged total.</summary>
        internal bool Docked=>NativeJusticeActions.Docked(Account);
        internal ulong System=>Account.NativeSave?.Profile.CurrentSystem??0;
        internal ulong Market=>Account.NativeSave?.Snapshot is {} s?s.Vessels.FirstOrDefault(v=>v.Id==s.CurrentVesselId)?.MarketLocation?.MarketId??0:0;
    }
    private sealed class TerminalRequestException(int status,string code,string message,JsonObject? details=null) : Exception(message)
    {
        internal int Status{get;}=status;internal string Code{get;}=code;internal JsonObject? Details{get;}=details;
    }
    private static TerminalRequestException Bad(string message)=>new(400,"bad_request",message);

    private JsonNode? Route(string route,IReadOnlyDictionary<string,string> query,Context c)
    {
        switch(route)
        {
            case "meta":return Meta();
            case "overview":return Overview(c);
            case "wallet/summary":return WalletSummary(c,query.GetValueOrDefault("period")??"7d");
            case "wallet/series":return WalletSeries(c,query.GetValueOrDefault("period")??"7d");
            case "wallet/transactions":return Transactions(c,query);
            case "missions":return Missions(c);
            case "justice/account":return JusticeAccount(c);
            case "justice/claims":return Claims(c,query);
            case "justice/standing":return new JsonObject{["factions"]=Standing(c)};
            case "justice/wanted":return WantedRead(c);   // TerminalApiFines.cs
            case "justice/rules":return Rules();
            case "bank/loans":return Loans(c,route,query);
            case "broker":return Broker(c);
            case "permits":return PermitsRead(c);   // TerminalApiPermits.cs; null without a permit shop (404)
        }
        if(route.StartsWith("bank/loans/",StringComparison.Ordinal))return Loans(c,route,query);
        if(route.StartsWith("justice/claims/",StringComparison.Ordinal))
        {
            var id=route["justice/claims/".Length..];
            if(!ulong.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out var claimId))return null;
            return Claim(c,claimId);
        }
        return null;
    }

    // ---------------- meta, overview ----------------

    private JsonObject Meta()=>new()
    {
        ["api"]=TerminalEventBus.Api,["server"]=server,["phase"]="S3",
        // "justice" shows the Иски tab (API-CONTRACT 4.6); "justice.actions" (S2): pay, lawyer, pay all and dispute are served. "bank" is absent (S3).
        ["features"]=new JsonArray("wallet","missions","reputation","justice","justice.read","justice.actions","justice.wanted.pay","bank","events.ws","carrier.route","carrier.wallet","carrier.orders","carrier.call","carrier.favourites","carrier.jump","carrier.arrival","crises","routes","permits"),
        ["limits"]=new JsonObject{["readsPerSecond"]=ReadsPerSecond,["readBurst"]=ReadBurst,["actionsPerMinute"]=ActionsPerMinute},
        ["heartbeatSeconds"]=15,["events"]=new JsonObject{["transport"]="websocket",["path"]="/game/events"},
    };

    private JsonObject Overview(Context c)
    {
        var a=c.Account;var save=a.NativeSave!;
        var ship=save.Snapshot.Vessels.FirstOrDefault(v=>v.Id==save.Snapshot.CurrentVesselId);
        var today=Totals(c.Wallet,NativeWallet.Day(c.Now));
        var open=OpenClaims(a);
        var next=open.OrderBy(claim=>claim.DuePlayed).FirstOrDefault();
        var notoriety=NativeNotoriety.Effective(a);
        var pledge=a.NativePowerplay is {PowerId:>0} pp?new JsonObject{["power"]=PowerName(pp.PowerId),["powerId"]=pp.PowerId.ToString(CultureInfo.InvariantCulture),["rank"]=null}:null;
        return new JsonObject
        {
            ["commander"]=new JsonObject{["name"]=CommanderName(a),["gameDate"]=TerminalViews.GameDate(c.Now),["pledge"]=pledge},
            ["ship"]=ship is null?null:new JsonObject{["label"]=ship.Name,["rebuy"]=(long)Math.Min(ship.Excess,(ulong)long.MaxValue)},
            ["location"]=TerminalViews.Location(c.System,c.Market,c.Names),
            ["credits"]=a.Commander.Credits,["carrierBank"]=a.NativeFleetCarrier?.Carrier?.Balance,
            ["today"]=new JsonObject{["income"]=today.Income,["expense"]=today.Expense,["transfers"]=today.Transfers},
            ["justice"]=new JsonObject{["owed"]=Owed(open),["open"]=open.Count,["queued"]=QueuedClaims(a),
                ["nextDue"]=next is null?null:new JsonObject{["claimId"]=TerminalViews.Id(next.Id),["leftPlayed"]=Math.Max(0,next.DuePlayed-c.Played)},
                ["summonses"]=Summonses(a),["pursuitLevel"]=0,["pfMutual"]=null},
            ["wanted"]=Wanted(c),
            ["notoriety"]=Notoriety(c,notoriety),
            ["alerts"]=Alerts(c,open,notoriety),
            ["recent"]=new JsonArray((c.Wallet?.Rows??[]).AsEnumerable().Reverse().Take(RecentRows).Select(row=>(JsonNode)new JsonObject
                {["seq"]=TerminalViews.Id(row.Seq),["utc"]=TerminalViews.Utc(row.Utc),["amount"]=row.Amount,["label"]=TerminalViews.RowLabel(row),["kind"]=row.Kind,["category"]=row.Category}).ToArray()),
        };
    }
    private static string CommanderName(AccountState a)=>a.NativeProfile?.CommanderName is {Length:>0} name?name:a.Commander.Name is {Length:>0} commander?commander:a.DisplayName;
    private static JsonObject Notoriety(Context c,int value)=>TerminalViews.ShipNotoriety(c.Account) is double ship
        ? TerminalViews.ShipRating(ship) : new()
    {
        ["value"]=value,["max"]=NativeNotoriety.Maximum,["decayEveryPlayed"]=NativeNotoriety.DecaySeconds,
        ["nextDecayPlayed"]=TerminalViews.NextDecay(value,c.Account.NativeCombat?.NotorietyPlayedAt,c.Played),
        // FJ 3.2 (+10 % per point) is not applied by justice slice 1: claims carry no notoriety factor yet.
        ["claimMultiplier"]=1.0,
    };
    private JsonArray Alerts(Context c,List<NativeClaim> open,int notoriety)
    {
        var alerts=new List<(int Order,JsonObject Item)>();
        foreach(var claim in open)
        {
            var left=claim.DuePlayed-c.Played;
            if(left<=DueSoonPlayed)
                alerts.Add((1,new JsonObject{["severity"]="warning",["code"]=left>0?"due_soon":"overdue",["title"]=left>0?Tr("СКОРО СРОК","DUE SOON"):Tr("СРОК ИСТЁК","OVERDUE"),
                    ["text"]=Tr("Иск #","Claim #")+claim.Id+" ("+claim.ClaimantName+", "+TerminalViews.Credits(NativeJusticeActions.Owed(claim))+" cr): "
                        +(left>0?Tr("осталось ","")+TerminalViews.Played(left)+Tr(" игрового времени."," of play time left."):Tr("списывается по правилу.","written off by the rule.")),
                    ["target"]=new JsonObject{["tab"]="claims",["claimId"]=TerminalViews.Id(claim.Id)}}));
        }
        // The game's own rows (what crime/pay settles); the button leads to the fines section of the justice tab, where they can be paid remotely.
        foreach(var bounty in FineRows(c))
            alerts.Add((2,new JsonObject{["severity"]="warning",["code"]="wanted",["title"]=bounty.Value>bounty.Fines?Tr("РОЗЫСК","WANTED"):Tr("ШТРАФ","FINE"),
                ["text"]=bounty.FactionName+": "+TerminalViews.Credits(bounty.Value)+(bounty.Crime2Scope=="pf"?Tr(" кр. Нужен чистильщик досье."," cr. Visit a Record Cleaner."):NativeFinePayments.Queued(c.Account,bounty) is not null
                    ?(NativeCombatServices.Wanted(bounty)?Tr(" cr. Оплата в очереди: оплатится при следующей стыковке или скане навигационного маяка (или в главном меню); до этого охрана считает вас разыскиваемым."," cr. Payment queued: paid at your next docking or nav beacon scan (or at the main menu); until then security treats you as wanted.")
                        :Tr(" cr. Оплата в очереди: оплатится при следующей стыковке или скане навигационного маяка (или в главном меню), штраф снимется тогда же."," cr. Payment queued: paid at your next docking or nav beacon scan (or at the main menu); the fine clears then."))
                    :Tr(" cr. Оплатить: служба безопасности, Interstellar Factors или терминал (+25%)."," cr. Pay at security, Interstellar Factors or in the terminal (+25%).")),
                ["target"]=new JsonObject{["tab"]="claims",["sub"]="fines",["factionId"]=NativeFinePayments.Key(bounty)}}));
        if(TerminalViews.ShipNotoriety(c.Account) is double ship)
        {
            if(ship>0)
                alerts.Add((3,new JsonObject{["severity"]="info",["code"]="notoriety",
                    ["title"]=Tr("ИЗВЕСТНОСТЬ ","NOTORIETY ")+ship.ToString("0.##",CultureInfo.InvariantCulture)+" / "+NativeCrime2Laws.MaximumNotoriety,
                    ["text"]=TerminalViews.ShipRating(ship)["text"]!.GetValue<string>(),["target"]=null}));
        }
        else if(notoriety>0)
            alerts.Add((3,new JsonObject{["severity"]="info",["code"]="notoriety",["title"]=Tr("ИЗВЕСТНОСТЬ ","NOTORIETY ")+notoriety+" / "+NativeNotoriety.Maximum,
                ["text"]=Tr("Одна единица снимается за 2 ч игрового времени.","One point decays per 2 h of play time."),["target"]=null}));
        return new JsonArray(alerts.OrderBy(alert=>alert.Order).Select(alert=>(JsonNode)alert.Item).ToArray());
    }

    // ---------------- wallet ----------------

    private sealed record Sums(long Income,long Expense,long Transfers,Dictionary<string,long> CategoryIncome,Dictionary<string,long> CategoryExpense);
    private static Sums Totals(NativeWalletLedger? wallet,int fromDay)
    {
        var income=new Dictionary<string,long>(StringComparer.Ordinal);var expense=new Dictionary<string,long>(StringComparer.Ordinal);long transfers=0;
        foreach(var day in wallet?.Days??[])
        {
            if(day.Day<fromDay)continue;
            foreach(var (key,value) in day.Income)income[key]=NativeWallet.Saturate(income.GetValueOrDefault(key),value);
            foreach(var (key,value) in day.Expense)expense[key]=NativeWallet.Saturate(expense.GetValueOrDefault(key),value);
            transfers=NativeWallet.Saturate(transfers,day.Transfers);
        }
        return new(income.Values.Aggregate(0L,NativeWallet.Saturate),expense.Values.Aggregate(0L,NativeWallet.Saturate),transfers,income,expense);
    }
    private static int PeriodStart(string period,long now)
    {
        var today=DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.Date;
        var start=period switch{"today"=>today,"7d"=>today.AddDays(-6),"30d"=>today.AddDays(-29),"all"=>DateTime.MinValue,_=>throw Bad(Tr("Неизвестный период.","Unknown period."))};
        return start==DateTime.MinValue?0:start.Year*10000+start.Month*100+start.Day;
    }
    private static JsonObject WalletSummary(Context c,string period)
    {
        var from=PeriodStart(period,c.Now);var wallet=c.Wallet;
        Sums sums;
        if(period=="all")
        {
            var income=new Dictionary<string,long>(wallet?.LifetimeIncome??[],StringComparer.Ordinal);
            var expense=new Dictionary<string,long>(wallet?.LifetimeExpense??[],StringComparer.Ordinal);
            sums=new(income.Values.Aggregate(0L,NativeWallet.Saturate),expense.Values.Aggregate(0L,NativeWallet.Saturate),wallet?.LifetimeTransfers??0,income,expense);
        }
        else sums=Totals(wallet,from);
        return new JsonObject
        {
            ["period"]=period,["from"]=from==0?(wallet is null?null:TerminalViews.Utc(wallet.Since)):DayUtc(from),
            ["income"]=sums.Income,["expense"]=sums.Expense,["net"]=NativeWallet.Saturate(sums.Income,sums.Expense),["transfers"]=sums.Transfers,
            ["balance"]=c.Account.Commander.Credits,
            ["categories"]=new JsonArray(NativeWallet.Categories.Select(category=>(JsonNode)new JsonObject{["category"]=category,["label"]=NativeWallet.CategoryLabel(category),
                ["income"]=sums.CategoryIncome.GetValueOrDefault(category),["expense"]=sums.CategoryExpense.GetValueOrDefault(category)}).ToArray()),
            ["lifetimeSince"]=wallet is null?null:TerminalViews.Utc(wallet.Since),
        };
    }
    private static string DayUtc(int day)=>new DateTime(day/10000,day/100%100,day%100,0,0,0,DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);
    private static string DayText(DateTime day)=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private static JsonObject WalletSeries(Context c,string period)
    {
        var wallet=c.Wallet;var today=DateTimeOffset.FromUnixTimeSeconds(c.Now).UtcDateTime.Date;
        var points=new JsonArray();
        if(period=="today")
        {
            var start=new DateTimeOffset(today).ToUnixTimeSeconds();var rows=(wallet?.Rows??[]).Where(row=>row.Utc>=start).ToList();
            long? balance=(wallet?.Rows??[]).LastOrDefault(row=>row.Utc<start)?.BalanceAfter??(rows.Count>0?rows[0].BalanceAfter-rows[0].Amount:wallet?.LastBalance);
            var hours=(int)Math.Min(23,(c.Now-start)/3600);
            for(var hour=0;hour<=hours;hour++)
            {
                var inHour=rows.Where(row=>(row.Utc-start)/3600==hour).ToList();
                if(inHour.Count>0)balance=inHour[^1].BalanceAfter;
                points.Add(new JsonObject{["start"]=TerminalViews.Utc(start+hour*3600L),
                    ["income"]=inHour.Where(row=>row.Kind!=NativeWallet.Transfer&&row.Amount>0).Aggregate(0L,(s,row)=>NativeWallet.Saturate(s,row.Amount)),
                    ["expense"]=inHour.Where(row=>row.Kind!=NativeWallet.Transfer&&row.Amount<0).Aggregate(0L,(s,row)=>NativeWallet.Saturate(s,row.Amount)),
                    ["balanceEnd"]=balance});
            }
            return new JsonObject{["bucket"]="hour",["points"]=points};
        }
        var days=period switch{"7d"=>7,"30d" or "all"=>30,_=>throw Bad(Tr("Неизвестный период.","Unknown period."))};
        long? carry=null;var started=false;
        var first=today.AddDays(1-days);var firstKey=first.Year*10000+first.Month*100+first.Day;
        if(wallet is not null){var before=wallet.Days.LastOrDefault(day=>day.Day<firstKey);carry=before?.BalanceEnd;started=before is not null;}
        for(var i=0;i<days;i++)
        {
            var date=first.AddDays(i);var key=date.Year*10000+date.Month*100+date.Day;
            var day=wallet?.Days.FirstOrDefault(value=>value.Day==key);
            if(day is not null){carry=day.BalanceEnd;started=true;}
            points.Add(new JsonObject{["start"]=DayText(date),["income"]=day?.Income.Values.Aggregate(0L,NativeWallet.Saturate)??0,
                ["expense"]=day?.Expense.Values.Aggregate(0L,NativeWallet.Saturate)??0,["transfers"]=day?.Transfers??0,["balanceEnd"]=started?carry:null});
        }
        return new JsonObject{["bucket"]="day",["points"]=points};
    }
    private static JsonObject Transactions(Context c,IReadOnlyDictionary<string,string> query)
    {
        var limit=TransactionPage;
        if(query.GetValueOrDefault("limit") is {Length:>0} text&&(!int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out limit)||limit<1))throw Bad(Tr("Неверный limit.","Bad limit."));
        limit=Math.Min(limit,TransactionMax);
        ulong? cursor=null;
        if(query.GetValueOrDefault("cursor") is {Length:>0} cursorText)
            cursor=ulong.TryParse(cursorText,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:throw Bad(Tr("Неверный cursor.","Bad cursor."));
        var category=query.GetValueOrDefault("category") is {Length:>0} cat?NativeWallet.Categories.Contains(cat)?cat:throw Bad(Tr("Неизвестная категория.","Unknown category.")):null;
        var kind=query.GetValueOrDefault("kind") is {Length:>0} k?NativeWallet.Kinds.Contains(k)?k:throw Bad(Tr("Неизвестный вид операции.","Unknown transaction kind.")):null;
        var from=Time(query.GetValueOrDefault("from"));var to=Time(query.GetValueOrDefault("to"));
        var rows=c.Wallet?.Rows??[];
        // Newest first: the state's rows, then (seamlessly, by seq) the monthly journal's older rows (phase S2).
        var oldest=rows.Count>0?rows[0].Seq:(c.Wallet?.Sequence??0)+1;
        // Rows run newest first and their time follows their seq, so the journal read stops at the first row older than "from".
        var journal=c.Journal is {} j&&c.Wallet is not null?j.ReadNewestFirst(c.AccountId,Math.Min(oldest,cursor??ulong.MaxValue)).TakeWhile(row=>from is null||row.Utc>=from):[];
        var matches=rows.AsEnumerable().Reverse().Concat(journal).Where(row=>(cursor is null||row.Seq<cursor)&&(category is null||row.Category==category)&&(kind is null||row.Kind==kind)
            &&(from is null||row.Utc>=from)&&(to is null||row.Utc<=to)).Take(limit+1).ToList();
        var page=matches.Take(limit).ToList();
        return new JsonObject{["items"]=new JsonArray(page.Select(row=>(JsonNode)TerminalViews.WalletRow(row)).ToArray()),
            ["nextCursor"]=matches.Count>limit?TerminalViews.Id(page[^1].Seq):null,["retained"]=rows.Count,["journal"]=c.Journal is not null};
    }
    private static long? Time(string? text)
    {
        if(string.IsNullOrEmpty(text))return null;
        return DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var value)
            ?value.ToUnixTimeSeconds():throw Bad(Tr("Неверное время.","Bad time."));
    }

    // ---------------- reputation, missions ----------------

    /// <summary>The superpowers in display order; the name is looked up per request (<see cref="SuperpowerName"/>).</summary>
    private static readonly ulong[] Superpowers=[3,2,5];
    private static string SuperpowerName(ulong id)=>id switch{3=>Tr("Федерация","Federation"),2=>Tr("Империя","Empire"),_=>Tr("Альянс","Alliance")};
    private static readonly Dictionary<uint,string> PowerNames=Economy.StarsystemProfile.PowerIds.GroupBy(pair=>pair.Value).ToDictionary(group=>group.Key,group=>group.First().Key);
    private static string PowerName(uint id)=>PowerNames.GetValueOrDefault(id)??Tr("Сила ","Power ")+id.ToString(CultureInfo.InvariantCulture);
    private static bool IsPower(ulong id)=>id<=uint.MaxValue&&NativePowerplayAssignments.PowerIds.Contains((uint)id);
    // The commander's own records first: a name from the session catalogs may cost a shard.
    private static string FactionName(Context c,ulong id)
    {
        if((c.Account.NativeJustice?.Claims??[]).FirstOrDefault(claim=>claim.ClaimantId==id)?.ClaimantName is {Length:>0} claimant)return claimant;
        if((c.Account.NativeCombat?.Bounties??[]).FirstOrDefault(bounty=>bounty.FactionId==id)?.FactionName is {Length:>0} bounty)return bounty;
        if((c.Account.NativeMissions?.Active??[]).FirstOrDefault(mission=>mission.Offer.GiverFaction==id)?.Offer.GiverName is {Length:>0} giver)return giver;
        if(c.Names.Faction(id) is {Length:>0} name)return name;
        return Tr("Фракция ","Faction ")+TerminalViews.Id(id);
    }
    /// <summary>The navy ranks 0..14 (functions, not tables: a table would freeze one language).</summary>
    private const int NavyRanks=15;
    private static string FederationRank(int number)=>number switch
    {
        0=>Tr("Нет ранга","None"),1=>Tr("Рекрут","Recruit"),2=>Tr("Кадет","Cadet"),3=>Tr("Мичман","Midshipman"),4=>Tr("Старшина","Petty Officer"),
        5=>Tr("Главный старшина","Chief Petty Officer"),6=>Tr("Уорент-офицер","Warrant Officer"),7=>Tr("Энсин","Ensign"),8=>Tr("Лейтенант","Lieutenant"),
        9=>Tr("Лейтенант-коммандер","Lieutenant Commander"),10=>Tr("Пост-коммандер","Post Commander"),11=>Tr("Пост-капитан","Post Captain"),
        12=>Tr("Контр-адмирал","Rear Admiral"),13=>Tr("Вице-адмирал","Vice Admiral"),_=>Tr("Адмирал","Admiral"),
    };
    private static string EmpireRank(int number)=>number switch
    {
        0=>Tr("Нет ранга","None"),1=>Tr("Чужак","Outsider"),2=>Tr("Серв","Serf"),3=>Tr("Мастер","Master"),4=>Tr("Оруженосец","Squire"),5=>Tr("Рыцарь","Knight"),
        6=>Tr("Лорд","Lord"),7=>Tr("Барон","Baron"),8=>Tr("Виконт","Viscount"),9=>Tr("Граф","Count"),10=>Tr("Эрл","Earl"),11=>Tr("Маркиз","Marquis"),
        12=>Tr("Герцог","Duke"),13=>Tr("Принц","Prince"),_=>Tr("Король","King"),
    };
    /// <summary>A navy rank from the save: number, label and the percent towards the next rank (null at the top or when the save holds none).</summary>
    private static JsonObject NavyRank(AccountState account,string ladder,Func<int,string> label)
    {
        var number=Math.Clamp(account.NativeProfile?.Ranks.GetValueOrDefault(ladder)??0,0,NavyRanks-1);
        double? progress=number<NavyRanks-1&&account.NativeProfile?.RankProgress.TryGetValue(ladder,out var value)==true?Math.Round(Math.Clamp(value,0,1)*100,1):null;
        return new JsonObject{["number"]=number,["label"]=label(number),["progressPct"]=progress};
    }
    /// <summary>The account-only part of GET reputation; <c>factions</c> and <c>system</c> are added by <see cref="ReputationReadAsync"/> after the transaction.</summary>
    private JsonObject Reputation(Context c,Dictionary<ulong,JsonObject> standing)
    {
        var entries=(c.Account.NativeReputation?.Entries??[]).Where(entry=>entry is not null).ToList();
        var superpowers=new JsonArray(Superpowers.Select(sp=>
        {
            var value=entries.FirstOrDefault(entry=>entry.FactionId==sp)?.Value??0;var (band,label)=TerminalViews.Band(value);
            var rank=sp switch{Economy.FactionIdentity.Federation=>NavyRank(c.Account,"federation",FederationRank),Economy.FactionIdentity.Empire=>NavyRank(c.Account,"empire",EmpireRank),_=>null};
            return (JsonNode)new JsonObject{["id"]=TerminalViews.Id(sp),["name"]=SuperpowerName(sp),["value"]=Math.Round(value,2),["band"]=band,["bandLabel"]=label,["rank"]=rank};
        }).ToArray());
        var pp=c.Account.NativePowerplay;
        var powers=new JsonArray(NativePowerplayAssignments.PowerIds.Order().Select(id=>(JsonNode)new JsonObject{["id"]=id.ToString(CultureInfo.InvariantCulture),["name"]=PowerName(id),
            ["pledged"]=pp?.PowerId==id,["rank"]=null,["justice"]=standing.GetValueOrDefault(id)?.DeepClone()??Clear()}).ToArray());
        return new JsonObject
        {
            ["system"]=null,["factions"]=new JsonArray(),["superpowers"]=superpowers,
            ["powerplay"]=new JsonObject{["pledged"]=pp is {PowerId:>0}?new JsonObject{["power"]=PowerName(pp.PowerId),["powerId"]=pp.PowerId.ToString(CultureInfo.InvariantCulture),
                ["rank"]=c.PowerServed is {} served?NativePowerplayRanks.Served(c.Account,served,c.PowerRanks):null,["meritsCycle"]=pp.MeritsThisTurn,["meritsTotal"]=pp.TotalMerits,
                ["probationAssignmentsLeft"]=pp.ProbationAssignmentsLeft}:null,
                // S1 (§0): why a pledge would be refused now, and the lock's end (the game shows only a generic failure popup).
                ["lockedUntilUtc"]=pp is {} held&&NativePowerplayPledge.LockedUntil(held,NativePowerplayPolicy.Current) is var locked&&locked>c.Now?TerminalViews.Utc(locked):null,
                ["canPledge"]=c.PowerServed is not null&&(pp is null||NativePowerplayPledge.LockedUntil(pp,NativePowerplayPolicy.Current)<=c.Now),
                ["claimsFromPowers"]=OpenClaims(c.Account).Count(claim=>IsPower(claim.ClaimantId))},
            ["powers"]=powers,
            ["notoriety"]=Notoriety(c,NativeNotoriety.Effective(c.Account)),
        };
    }
    /// <summary>
    /// GET reputation: the commander's half (the justice sweep, ranks, powers) in one transaction, then the factions of the current system only: one table lookup for one system,
    /// after the transaction, so a cold shard never holds the store. The number of reputation entries costs nothing here.
    /// </summary>
    private sealed record ReputationSnapshot(GameLinkReply? Error,JsonObject Data,string Seq,long Now,ulong System,string? SystemName,Dictionary<ulong,double> Values,Dictionary<ulong,JsonObject> Standing);
    private static string? GovernmentLabel(string code)=>code switch
    {
        ""=>null,"anarchy"=>Tr("Анархия","Anarchy"),"communism"=>Tr("Коммунизм","Communism"),"confederacy"=>Tr("Конфедерация","Confederacy"),
        "cooperative"=>Tr("Кооператив","Cooperative"),"corporate"=>Tr("Корпорация","Corporate"),"democracy"=>Tr("Демократия","Democracy"),
        "dictatorship"=>Tr("Диктатура","Dictatorship"),"feudal"=>Tr("Феодализм","Feudal"),"patronage"=>Tr("Патронат","Patronage"),"prison"=>Tr("Тюрьма","Prison"),
        "prisoncolony"=>Tr("Колония-тюрьма","Prison colony"),"theocracy"=>Tr("Теократия","Theocracy"),_=>code,
    };
    private async Task<GameLinkReply> ReputationReadAsync(string accountId,ITerminalSource source)
    {
        try
        {
            var snapshot=await source.UpdateAsync(state=>
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)
                    return new ReputationSnapshot(Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable.")),new JsonObject(),"",0,0,null,[],[]);
                NativeJustice.Sweep(account,clock());
                var c=new Context(account,source.Names,clock(),NativeNotoriety.Played(account),accountId,source.Journal,state){PowerServed=source.PowerServed,PowerRanks=source.PowerRanks};
                var seq=bus?.Position(accountId)??"e0:0";
                var standing=StandingMap(c);
                var data=Reputation(c,standing);
                var values=new Dictionary<ulong,double>();
                foreach(var entry in account.NativeReputation?.Entries??[])if(entry is not null)values[entry.FactionId]=entry.Value;
                return new ReputationSnapshot(null,data,seq,c.Now,c.System,c.System==0?null:source.Names.System(c.System),values,standing);
            }).ConfigureAwait(false);
            if(snapshot.Error is not null)return snapshot.Error;
            var data=snapshot.Data;
            var table=snapshot.System==0?null:await source.SystemFactionsAsync(snapshot.System).ConfigureAwait(false);
            // A large shard was not loaded for the name inside the transaction; it is loaded now, and the table names the system.
            var systemName=snapshot.SystemName??table?.FirstOrDefault(faction=>faction.ListedSystemName.Length>0)?.ListedSystemName
                ??(snapshot.System==0?null:source.Names.System(snapshot.System));
            if(snapshot.System!=0)data["system"]=new JsonObject{["address"]=TerminalViews.Id(snapshot.System),["name"]=systemName};
            data["factions"]=new JsonArray((table??[]).Where(faction=>!faction.Hidden).OrderByDescending(faction=>faction.Influence).Select(faction=>
            {
                var value=snapshot.Values.GetValueOrDefault(faction.Id);var (band,label)=TerminalViews.Band(value);
                return (JsonNode)new JsonObject{["id"]=TerminalViews.Id(faction.Id),["name"]=faction.Name,
                    ["government"]=faction.Government.Length>0?faction.Government:null,["governmentLabel"]=GovernmentLabel(faction.Government),
                    ["allegiance"]=faction.Allegiance.Length>0?faction.Allegiance:null,["system"]=systemName,
                    ["influencePct"]=Math.Round(faction.Influence*100,1),
                    ["states"]=new JsonArray(faction.States.Select(state=>(JsonNode)new JsonObject{["code"]=state,["label"]=NativeBankPolicy.StateLabel(NativeBankPolicy.Normalize(state))}).ToArray()),
                    ["value"]=Math.Round(value,2),["band"]=band,["bandLabel"]=label,
                    ["justice"]=snapshot.Standing.GetValueOrDefault(faction.Id)?.DeepClone()??Clear()};
            }).ToArray());
            return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(snapshot.Now),["seq"]=snapshot.Seq},["data"]=data});
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
    }
    private static JsonObject Missions(Context c)
    {
        var active=c.Account.NativeMissions?.Active??[];
        var user=c.Account.NativeUserId;
        // T-124 (owner 2026-11-22): grouped by where the next action is (TerminalMissionGroups): here, in this system, elsewhere by time left.
        var where=TerminalMissionGroups.Of(c.Account,c.Places,c.Names);
        var placed=TerminalMissionGroups.Sort(active.OrderBy(mission=>mission.Accepted).Select(mission=>
        {
            var guide=TerminalMissionGuide.Of(mission,c.Now,user,c.Names);
            return (mission,guide,TerminalMissionGroups.Place(mission,guide,where,c.Now,c.Places,user,c.Names));
        }));
        return new JsonObject{["active"]=active.Count,["cap"]=NativeMissionServices.MaximumActive,
            ["items"]=new JsonArray(placed.Select(item=>(JsonNode)TerminalViews.MissionItem(item.Mission,c.Now,user,item.Guide,item.Placement)).ToArray()),
            ["groups"]=TerminalMissionGroups.Groups(placed.Select(item=>item.Placement),where),["position"]=TerminalMissionGroups.Position(where)};
    }

    // ---------------- justice (slice 1: civil claims M and D) ----------------

    private static List<NativeClaim> OpenClaims(AccountState a)=>(a.NativeJustice?.Claims??[]).Where(claim=>IsOpenForPlayer(a.NativeJustice!,claim)).ToList();
    /// <summary>What the commander still has to act on: open and not already paid. A queued payment is decided (the money moves at the main menu), so it shows in the history.</summary>
    private static bool IsOpenForPlayer(NativeJusticeLedger ledger,NativeClaim claim)=>claim.Status==NativeJustice.Open&&!NativeJustice.Queued(ledger,claim.Id);
    /// <summary>The running release for the terminal footer: the staged native generation ("rs100-&lt;hash&gt;" gives "rs100"); "unknown" when it cannot be read.</summary>
    public static string ReleaseLabel(string workspace)
    {
        try
        {
            var generation=JsonNode.Parse(File.ReadAllBytes(Path.Combine(workspace,"native-business","active.json")))?["generation"]?.GetValue<string>();
            return generation is {Length:>0}?generation.Split('-')[0]:"unknown";
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException){return "unknown";}
    }
    /// <summary>Open claims whose payment is queued for the main menu (not in <see cref="OpenClaims"/>): the terminal's grey "queued" hint on ЮСТИЦИЯ.</summary>
    private static int QueuedClaims(AccountState a)=>(a.NativeJustice?.Claims??[]).Count(claim=>claim.Status==NativeJustice.Open&&NativeJustice.Queued(a.NativeJustice!,claim.Id));
    private static long Owed(IEnumerable<NativeClaim> claims)=>claims.Aggregate(0L,(sum,claim)=>NativeWallet.Saturate(sum,NativeJusticeActions.Owed(claim)));
    private static int Summonses(AccountState a)=>(a.NativeJustice?.Summonses??[]).Count(value=>value.Status==NativeJusticeSummons.Active);
    private static JsonObject Clear()=>new(){["state"]="clear",["label"]=Tr("Чисто","Clean"),["severity"]="ok",["clear"]=""};
    private Dictionary<ulong,JsonObject> StandingMap(Context c)
    {
        var map=new Dictionary<ulong,JsonObject>();
        foreach(var group in OpenClaims(c.Account).GroupBy(claim=>claim.ClaimantId))
        {
            var left=group.Min(claim=>claim.DuePlayed)-c.Played;var owed=Owed(group);
            var (state,label,severity)=left<=0?("overdue",Tr("Срок истёк","Overdue"),"warning"):left<=DueSoonPlayed?("due_soon",Tr("Скоро срок","Due soon"),"warning"):("claim",Tr("Иск","Claim"),"info");
            map[group.Key]=new JsonObject{["state"]=state,["label"]=label,["severity"]=severity,
                ["clear"]=left>0?Tr("иск ","claim ")+TerminalViews.Credits(owed)+Tr(" cr; списывается по правилу через "," cr; written off by the rule in ")+TerminalViews.Played(left)+Tr(" игр."," played")
                    :Tr("иск ","claim ")+TerminalViews.Credits(owed)+Tr(" cr; списывается по правилу"," cr; written off by the rule")};
        }
        foreach(var bounty in NativeFinePayments.Rows(c.Account).Where(b=>b.Crime2Scope is null or "faction"))
            map[bounty.FactionId]=new JsonObject{["state"]="wanted",["label"]=Tr("Розыск","Wanted"),["severity"]="danger",
                ["clear"]=Tr("оплатить ","pay ")+TerminalViews.Credits(bounty.Value)+Tr(" cr у службы безопасности"," cr at security")};
        return map;
    }
    private JsonArray Standing(Context c)=>new(StandingMap(c).Select(pair=>(JsonNode)new JsonObject{["factionId"]=TerminalViews.Id(pair.Key),
        ["name"]=IsPower(pair.Key)?PowerName((uint)pair.Key):FactionName(c,pair.Key),["power"]=IsPower(pair.Key),["justice"]=pair.Value}).ToArray());
    private JsonObject JusticeAccount(Context c)
    {
        var claims=c.Account.NativeJustice?.Claims??[];var open=OpenClaims(c.Account);
        var next=open.OrderBy(claim=>claim.DuePlayed).FirstOrDefault();
        return new JsonObject
        {
            ["owed"]=Owed(open),["open"]=open.Count,["queued"]=QueuedClaims(c.Account),["closed"]=claims.Count-open.Count,
            ["nextDue"]=next is null?null:new JsonObject{["claimId"]=TerminalViews.Id(next.Id),["leftPlayed"]=Math.Max(0,next.DuePlayed-c.Played)},
            ["summonses"]=Summonses(c.Account),["pursuitLevel"]=0,["pursuit"]=new JsonArray(),["pfMutual"]=null,
            ["notoriety"]=Notoriety(c,NativeNotoriety.Effective(c.Account)),
            ["payable"]=open.Count>0&&NativeJusticeActions.Alive(c.Account),
            ["note"]=Tr("Иски за случайный огонь никогда не ведут к розыску; неоплаченные списываются по правилу в срок.","Claims for accidental fire never make you wanted; unpaid ones are written off by the rule when due."),
        };
    }
    private JsonObject Claims(Context c,IReadOnlyDictionary<string,string> query)
    {
        var status=query.GetValueOrDefault("status") is {Length:>0} s?s is "open" or "closed"?s:throw Bad(Tr("Неизвестный статус.","Unknown status.")):"open";
        var limit=ClaimPage;
        if(query.GetValueOrDefault("limit") is {Length:>0} text&&(!int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out limit)||limit<1))throw Bad(Tr("Неверный limit.","Bad limit."));
        limit=Math.Min(limit,ClaimPage);
        ulong? cursor=null;
        if(query.GetValueOrDefault("cursor") is {Length:>0} cursorText)
            cursor=ulong.TryParse(cursorText,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:throw Bad(Tr("Неверный cursor.","Bad cursor."));
        var all=(c.Account.NativeJustice?.Claims??[]).Where(claim=>IsOpenForPlayer(c.Account.NativeJustice!,claim)==(status=="open")).OrderByDescending(claim=>claim.Id).ToList();
        var matches=all.Where(claim=>cursor is null||claim.Id<cursor).Take(limit+1).ToList();
        var page=matches.Take(limit).ToList();
        return new JsonObject{["status"]=status,["total"]=all.Count,["items"]=new JsonArray(page.Select(claim=>(JsonNode)ListItem(c,claim)).ToArray()),
            ["nextCursor"]=matches.Count>limit?TerminalViews.Id(page[^1].Id):null};
    }
    private static JsonObject Rules()=>new()
    {
        ["slice"]=1,["phase"]="S2",["misfireClaimPerEvent"]=NativeJusticePolicy.MisfireClaimPerEvent,["misfireClaimCap"]=NativeJusticePolicy.MisfireClaimCap,
        ["misfireDuePlayed"]=NativeJusticePolicy.MisfireDuePlayed,["incidentGapSeconds"]=NativeJusticePolicy.IncidentGapSeconds,
        ["misfireEventLimit"]=NativeJusticePolicy.MisfireEventLimit,["misfireEventLimitCombat"]=NativeJusticePolicy.MisfireEventLimitCombat,
        ["sustainedMinSpanSeconds"]=NativeJusticePolicy.SustainedMinSpanSeconds,["combatLookbackSeconds"]=NativeJusticePolicy.CombatLookbackSeconds,
        ["lawyerMarkup"]=(double)NativeJusticeActions.LawyerMarkup,["lawyerFee"]=NativeJusticeActions.LawyerFee,["lawyerNotorietyStep"]=NativeJusticeActions.LawyerNotorietyStep,["lawyerNotorietyMinA"]=NativeJusticeActions.LawyerNotorietyMinKill,["lawyerNotorietyMax"]=NativeJusticeActions.LawyerNotorietyMax,
        ["quoteTtlSeconds"]=QuoteTtl,["feudalDisputeWindowPlayed"]=NativeJusticeActions.FeudalWindowPlayed,["theocracyWaiverWindowPlayed"]=NativeJusticeActions.TheocracyWindowPlayed,
        ["remotePaymentFee"]=(double)NativeJusticeActions.RemotePaymentFee,["notorietyDecayPlayed"]=NativeNotoriety.DecaySeconds,["notorietyMax"]=NativeNotoriety.Maximum,
    };

    // ---------------- replies ----------------

    private static GameLinkReply Reply(JsonObject body,int status=200)=>new(status,body.ToJsonString(TerminalViews.Json),ContentType:"application/json; charset=utf-8");
    internal static GameLinkReply Error(int status,string code,string message,JsonObject? details=null,long? retryAfterMs=null)=>Reply(new JsonObject
    {
        ["api"]=TerminalEventBus.Api,["error"]=new JsonObject{["code"]=code,["message"]=message,["details"]=details,["retryAfterMs"]=retryAfterMs},
    },status);
}
