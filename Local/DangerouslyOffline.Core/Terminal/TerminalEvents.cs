using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>One serialized terminal event (API-CONTRACT.md 6.2): the envelope <c>{seq, type, utc, data}</c> as one JSON text frame.</summary>
public sealed record TerminalEvent(ulong Seq,string Type,string Json)
{
    internal int Bytes=>Encoding.UTF8.GetByteCount(Json);
}

/// <summary>
/// The per-account terminal event log (API-CONTRACT.md 6.3, TERMINAL-API.md). Events are published by <see cref="StateStore"/> right after a
/// commit, inside the store's lock, so their order is the commit order and a read (which takes the same lock) never sees a state whose events
/// are not yet numbered. Each account has a monotonic sequence; a token is <c>"&lt;epoch&gt;:&lt;seq&gt;"</c>, the epoch changes with the process
/// (the log lives in memory). The last <see cref="Retained"/> events per account are kept for resume. Publishing only enqueues: it never blocks
/// (the mission host publishes from the UDP path).
/// </summary>
public sealed class TerminalEventBus
{
    /// <summary>The bus the server process publishes to; null (no events, no projection cost) in tools and tests unless set on a store.</summary>
    public static TerminalEventBus? Current{get;set;}
    public const int Retained=1024,QueueEvents=256,QueueBytes=512*1024;
    public const string Api="1.0";
    public string Epoch{get;}
    private readonly object gate=new();
    private readonly Dictionary<string,Stream> streams=new(StringComparer.Ordinal);
    private readonly Func<long> clock;
    private sealed class Stream
    {
        internal ulong Seq;
        internal readonly LinkedList<TerminalEvent> Log=new();
        internal TerminalSubscription? Live;
    }
    public TerminalEventBus(string? epoch=null,Func<long>? clock=null)
    {
        Epoch=epoch??"e"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        if(Epoch.Length is 0 or >32||Epoch.Contains(':'))throw new ArgumentException("Invalid terminal event epoch.",nameof(epoch));
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    /// <summary>The account's current position token (the asOf.seq of a read).</summary>
    public string Position(string account){lock(gate)return Token(streams.TryGetValue(account,out var stream)?stream.Seq:0);}
    internal string Token(ulong seq)=>Epoch+":"+seq.ToString(CultureInfo.InvariantCulture);

    /// <summary>Numbers and stores the events of one commit and hands them to the live subscription. Enqueue only.</summary>
    internal void Publish(string account,IReadOnlyList<(string Type,JsonNode Data)> events)
    {
        if(events.Count==0)return;
        var utc=TerminalViews.Utc(clock());
        lock(gate)
        {
            if(!streams.TryGetValue(account,out var stream))streams[account]=stream=new();
            foreach(var (type,data) in events)
            {
                stream.Seq++;
                var item=new TerminalEvent(stream.Seq,type,new JsonObject{["seq"]=Token(stream.Seq),["type"]=type,["utc"]=utc,["data"]=data}.ToJsonString(TerminalViews.Json));
                stream.Log.AddLast(item);
                if(stream.Log.Count>Retained)stream.Log.RemoveFirst();
                stream.Live?.Enqueue(item);
            }
        }
    }

    /// <summary>
    /// Opens the account's live subscription after the client's <c>hello {after}</c>: a <c>hello</c> frame, then the retained events newer than
    /// <paramref name="after"/> (or one <c>resync</c> when that is impossible: another epoch, a token older than the retained log or newer than the
    /// account's position), then live events. One subscription per account: a newer one replaces the older (<see cref="TerminalSubscription.Replaced"/>,
    /// close code 4409). A null or empty <paramref name="after"/> replays nothing (the client reads snapshots first).
    /// </summary>
    public TerminalSubscription Subscribe(string account,string? after)
    {
        lock(gate)
        {
            if(!streams.TryGetValue(account,out var stream))streams[account]=stream=new();
            if(stream.Live is {} old){old.Replace();stream.Live=null;}
            var subscription=new TerminalSubscription(this,account);
            var replay=new List<TerminalEvent>();string? resync=null;
            if(!string.IsNullOrEmpty(after))
            {
                var colon=after.IndexOf(':');
                if(colon<=0||after[..colon]!=Epoch)resync="epoch";
                else if(!ulong.TryParse(after[(colon+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out var seen)||seen>stream.Seq)resync="gap";
                else if(seen<stream.Seq)
                {
                    var oldest=stream.Log.First?.Value.Seq??stream.Seq+1;
                    if(seen+1<oldest)resync="gap";
                    else replay.AddRange(stream.Log.Where(item=>item.Seq>seen));
                }
            }
            // A replay that would not fit one send queue is not started: the client refetches its snapshots instead.
            if(replay.Count+2>QueueEvents||replay.Sum(item=>(long)item.Bytes)>QueueBytes/2){replay.Clear();resync="overflow";}
            subscription.EnqueueRaw(Frame("hello",stream.Seq,new JsonObject{["api"]=Api,["epoch"]=Epoch,["seq"]=Token(stream.Seq),["replayed"]=replay.Count}));
            if(resync is not null)subscription.EnqueueRaw(Resync(stream.Seq,resync));
            foreach(var item in replay)subscription.EnqueueRaw(item);
            stream.Live=subscription;
            return subscription;
        }
    }
    internal void Unsubscribe(TerminalSubscription subscription)
    {
        lock(gate)if(streams.TryGetValue(subscription.Account,out var stream)&&ReferenceEquals(stream.Live,subscription))stream.Live=null;
    }
    /// <summary>A heartbeat frame at the account's current position (sent by the transport every 15 s).</summary>
    public TerminalEvent Heartbeat(string account)
    {
        lock(gate){var seq=streams.TryGetValue(account,out var stream)?stream.Seq:0;return Frame("heartbeat",seq,new JsonObject{["seq"]=Token(seq)});}
    }
    internal TerminalEvent Resync(ulong seq,string reason)=>Frame("resync",seq,new JsonObject{["reason"]=reason,["tabs"]=new JsonArray("all")});
    internal ulong Seq(string account){lock(gate)return streams.TryGetValue(account,out var stream)?stream.Seq:0;}
    private TerminalEvent Frame(string type,ulong seq,JsonObject data)=>new(seq,type,
        new JsonObject{["seq"]=Token(seq),["type"]=type,["utc"]=TerminalViews.Utc(clock()),["data"]=data}.ToJsonString(TerminalViews.Json));
}

/// <summary>
/// One live subscription: a bounded send queue (<see cref="TerminalEventBus.QueueEvents"/> events or <see cref="TerminalEventBus.QueueBytes"/>
/// bytes). <c>wallet.balance</c> and <c>location.changed</c> are coalesced: a newer one replaces an unsent older one. On overflow the queue is
/// dropped and one <c>resync {reason: overflow}</c> is queued; live delivery continues. The transport drains it with <see cref="NextAsync"/>.
/// </summary>
public sealed class TerminalSubscription : IDisposable
{
    private readonly TerminalEventBus bus;
    private readonly object gate=new();
    private readonly LinkedList<TerminalEvent> queue=new();
    private readonly SemaphoreSlim signal=new(0,int.MaxValue);
    private int bytes;
    private volatile bool replaced,disposed;
    internal string Account{get;}
    internal TerminalSubscription(TerminalEventBus bus,string account){this.bus=bus;Account=account;}
    /// <summary>A newer subscription of the same account took over: the transport closes with 4409.</summary>
    public bool Replaced=>replaced;
    public int Pending{get{lock(gate)return queue.Count;}}

    internal void Enqueue(TerminalEvent item)
    {
        if(disposed)return;
        lock(gate)
        {
            if(item.Type is "wallet.balance" or "location.changed")
                for(var node=queue.First;node is not null;node=node.Next)
                    if(node.Value.Type==item.Type){bytes-=node.Value.Bytes;queue.Remove(node);break;}
            queue.AddLast(item);bytes+=item.Bytes;
            if(queue.Count>TerminalEventBus.QueueEvents||bytes>TerminalEventBus.QueueBytes)
            {
                queue.Clear();
                var resync=bus.Resync(item.Seq,"overflow");
                queue.AddLast(resync);bytes=resync.Bytes;
            }
        }
        signal.Release();
    }
    /// <summary>The opening frames (hello, resync, replay): queued as they are, without coalescing (the subscription is not yet live).</summary>
    internal void EnqueueRaw(TerminalEvent item)
    {
        lock(gate){queue.AddLast(item);bytes+=item.Bytes;}
        signal.Release();
    }
    internal void Replace(){replaced=true;signal.Release();}

    /// <summary>The next frame, or null when <paramref name="wait"/> passed without one (send a heartbeat) or the subscription was replaced.</summary>
    public async Task<TerminalEvent?> NextAsync(TimeSpan wait,CancellationToken cancel)
    {
        while(true)
        {
            lock(gate)
            {
                if(queue.First is {} first){queue.RemoveFirst();bytes-=first.Value.Bytes;return first.Value;}
            }
            if(replaced||disposed)return null;
            if(!await signal.WaitAsync(wait,cancel).ConfigureAwait(false))return null;
        }
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;bus.Unsubscribe(this);signal.Release();
    }
}

/// <summary>Resolves display names for the terminal (system, station, faction); null when unknown.</summary>
internal interface ITerminalNames
{
    /// <summary>Null means the destination is cold. An empty snapshot means no eligible settlement.</summary>
    IReadOnlyList<TerminalHuntSite>? HuntSites(ulong system)=>null;
    string? System(ulong address);
    string? Station(ulong system,ulong market);
    string? Faction(ulong id);
    /// <summary>The station a bank is computed from (NativeBank); null when unknown (tools and tests without catalogs).</summary>
    NativeBankStation? BankStation(ulong system,ulong market)=>null;
    /// <summary><see cref="BankStation"/> when it costs no large shard, else null: the bank's weekly pass over every stored bank uses the last snapshot for the others.</summary>
    NativeBankStation? BankStationIfCheap(ulong system,ulong market)=>BankStation(system,market);
    /// <summary>Whether the station has the Black Market service (the shadow broker's tab); false when unknown.</summary>
    bool HasBlackMarket(ulong system,ulong market)=>false;
    /// <summary>As <see cref="HasBlackMarket(ulong,ulong)"/>; a 337337 commander (<paramref name="lawAndDisorder"/>) finds one only in a criminal system (Economy.EconomyTrade.CriminalSystem).</summary>
    bool HasBlackMarket(ulong system,ulong market,bool lawAndDisorder)=>HasBlackMarket(system,market);
    /// <summary>A market's distance from the main star in ls, when it costs no large shard (the Missions tab's groups); null when unknown.</summary>
    double? MarketDistanceLs(ulong system,ulong market)=>null;
}

/// <summary>
/// The small per-account projection the terminal events are derived from (API-CONTRACT.md 6.2). <see cref="StateStore"/> takes it before and
/// after every transaction and publishes the difference after the commit, so every write path emits events without per-route code.
/// </summary>
internal sealed record TerminalProjection(long Credits,long? CarrierBank,ulong System,ulong Market,bool Docked,int Notoriety,long? NotorietyMark,
    IReadOnlyDictionary<ulong,string> Claims,IReadOnlyDictionary<ulong,string> Missions,IReadOnlyDictionary<ulong,double> Reputation,
    IReadOnlyDictionary<string,(ulong Bank,long Balance,string Change)>? BankAccounts=null,IReadOnlyDictionary<ulong,(string Status,string Rates,string? Rumour)>? Banks=null,
    (string Id,string State,long Remaining,int PaidInstalments,bool Sold,string LastEvent)? Loan=null,
    string? CarrierRoute=null,IReadOnlyDictionary<string,string>? CarrierOrders=null,(long Balance,long Sequence)? CarrierWallet=null,string? Place=null,
    double? ShipNotoriety=null,string? Crime2Debts=null)
{
    /// <summary>The projection with the commander's bank accounts and the stored banks they use (phase S3a).</summary>
    internal static TerminalProjection Take(AccountState account,NativeBankWorld? world,NativeCommanderPlaces? places)=>Take(account,world) with{Place=PlaceKey(account,places)};
    /// <summary>The commander's place inside the system (T-124: the Missions tab's groups): on foot or aboard, and the journal place's version.</summary>
    internal static string PlaceKey(AccountState account,NativeCommanderPlaces? places)=>
        (account.NativeSave?.OnFoot is null?"s":"f")+"|"+(places?.Version(account.NativeUserId)??0).ToString(CultureInfo.InvariantCulture);
    internal static TerminalProjection Take(AccountState account,NativeBankWorld? world)
    {
        var accounts=(account.NativeBank?.Accounts??[]).ToDictionary(row=>row.AccountNo,row=>(row.BankId,row.Balance,row.LastChange),StringComparer.Ordinal);
        var used=accounts.Values.Select(row=>row.BankId).Concat((account.NativeBank?.Recoveries??[]).Select(value=>value.BankId)).ToHashSet();
        // Closed banks are always projected (at most 64 records), so a closure that recovered nothing still names its reason.
        var banks=(world?.Banks??[]).Where(bank=>used.Contains(bank.BankId)||bank.Status==NativeBank.Closed).ToDictionary(bank=>bank.BankId,bank=>(bank.Status,
            string.Join('|',bank.DepositRatePct.ToString(CultureInfo.InvariantCulture),bank.LoanRatePct.ToString(CultureInfo.InvariantCulture),bank.Badge.ToString(CultureInfo.InvariantCulture),bank.StateKey),
            bank.Rumour));
        var loan=account.NativeBank?.Loan is {} current?(current.Id,current.State,NativeBankLoans.Remaining(current),current.Schedule.Count(item=>item.Paid>=item.Amount),current.Sold,current.LastEvent)
            :((string,string,long,int,bool,string)?)null;
        return Take(account) with{BankAccounts=accounts,Banks=banks,Loan=loan};
    }
    internal static TerminalProjection Take(AccountState account)
    {
        var market=account.NativeSave?.Snapshot is {} snapshot?snapshot.Vessels.FirstOrDefault(ship=>ship.Id==snapshot.CurrentVesselId)?.MarketLocation?.MarketId??0:0;
        var carrier=account.NativeFleetCarrier?.Carrier;
        // Fingerprints only (this runs for every account at every commit); the Route and Order payloads are rendered by Diff when one changed.
        var route=carrier?.Route is {} current?string.Join('|',current.Id,current.Status,current.Pausing?"p":"",current.StopCode??"",current.Current.ToString(CultureInfo.InvariantCulture),
            current.HopDepartureUnix.ToString(CultureInfo.InvariantCulture),current.StartUnix.ToString(CultureInfo.InvariantCulture),current.NotBeforeUnix.ToString(CultureInfo.InvariantCulture),
            current.Hops.Count(hop=>hop.Done).ToString(CultureInfo.InvariantCulture)):null;
        // Route-tab sync (TERMINAL-API.md 11.5): the carrier's own jump and system too, so a jump ordered without a route (the game panel, chat, the terminal)
        // and its arrival also raise carrier.route.changed, and the terminal re-reads the carrier.
        if(carrier is not null)
            route=(route??"-")+"|j:"+(carrier.Jump is {} jump?string.Join('/',jump.SystemAddress.ToString(CultureInfo.InvariantCulture),jump.DepartureUnix.ToString(CultureInfo.InvariantCulture),
                jump.ArrivalPoint?.Id??"",jump.Support?"s":""):"")+"@"+carrier.SystemAddress.ToString(CultureInfo.InvariantCulture);
        var orders=carrier?.Orders is {} book?book.Items.GroupBy(order=>order.Id).ToDictionary(group=>group.Key,group=>OrderKey(group.First(),book.PauseCode),StringComparer.Ordinal):null;
        var wallet=(carrier??account.NativeFleetCarrier?.SquadronCarrier) is {} owned?(owned.Balance,owned.Wallet?.Sequence??0):((long,long)?)null;
        return new TerminalProjection(account.Commander.Credits,account.NativeFleetCarrier?.Carrier?.Balance,account.NativeSave?.Profile.CurrentSystem??0,market,market!=0,
            NativeNotoriety.Effective(account),account.NativeCombat?.NotorietyPlayedAt,
            (account.NativeJustice?.Claims??[]).GroupBy(claim=>claim.Id).ToDictionary(group=>group.Key,group=>ClaimKey(group.First())+(account.NativeJustice is {} ledger&&NativeJustice.Queued(ledger,group.Key)?"|q":"")),
            (account.NativeMissions?.Active??[]).GroupBy(mission=>mission.MissionId).ToDictionary(group=>group.Key,group=>MissionKey(group.First())),
            (account.NativeReputation?.Entries??[]).Where(entry=>entry is not null).GroupBy(entry=>entry.FactionId).ToDictionary(group=>group.Key,group=>group.First().Value))
            with{CarrierRoute=route,CarrierOrders=orders,CarrierWallet=wallet,ShipNotoriety=TerminalViews.ShipNotoriety(account),Crime2Debts=Crime2Key(account)};
    }
    // The installed bridge invalidates overview and justice/wanted for claim.* events. A canceled payment
    // can change the queued flag without changing the balance, the legal record, or a civil claim.
    private static string? Crime2Key(AccountState account)
    {
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2||account.NativeCrime2 is not {} c)return null;
        var state=new StringBuilder();
        foreach(var (id,row) in c.Factions)state.Append(CultureInfo.InvariantCulture,$"f{id}/{row.Fine}/{row.Bounty}/{row.Systems.LastOrDefault()};");
        foreach(var (id,row) in c.Powers)state.Append(CultureInfo.InvariantCulture,$"p{id}/{row.Fine}/{row.Bounty}/{row.Systems.LastOrDefault()};");
        if(c.PilotsFed!=0)state.Append(CultureInfo.InvariantCulture,$"pf{c.PilotsFed};");
        foreach(var q in account.NativeJustice?.PendingFines??[])
        {
            var record=q.Crime2Scope=="power"?c.Powers.GetValueOrDefault(q.FactionId):c.Factions.GetValueOrDefault(q.FactionId);
            state.Append(CultureInfo.InvariantCulture,$"q{q.Crime2Scope}/{q.FactionId}/{q.Value}/{q.QuotedFine}/{q.QueuedUtc}/{record?.TerminalReservation==q.Reservation};");
        }
        return state.Length==0?null:state.ToString();
    }
    private static string OrderKey(NativeCarrierOrder order,string? pause)=>string.Join('|',order.Status,order.Delivered.ToString(CultureInfo.InvariantCulture),
        (order.Paid+(order.Unbilled?.Sum(batch=>(long)batch.Tonnes*order.UnitPrice)??0)).ToString(CultureInfo.InvariantCulture),order.PremiumPct.ToString(CultureInfo.InvariantCulture),
        order.InFlight.ToString(CultureInfo.InvariantCulture),order.Contractor is null?"":"c",pause??"");
    private static string ClaimKey(NativeClaim claim)=>string.Join('|',claim.Status,claim.Class,claim.Principal.ToString(CultureInfo.InvariantCulture),
        claim.Paid.ToString(CultureInfo.InvariantCulture),claim.Fees.ToString(CultureInfo.InvariantCulture),claim.InsurerShare.ToString(CultureInfo.InvariantCulture),claim.Disputed?"d":"",
        claim.Events.ToString(CultureInfo.InvariantCulture),claim.DuePlayed.ToString(CultureInfo.InvariantCulture));
    /// <summary>What the mission item and its guide read (TerminalMissionGuide): the state, the counters, the sightseeing stop, the war redirect.</summary>
    private static string MissionKey(NativeMission mission)=>string.Join('|',mission.State.ToString(CultureInfo.InvariantCulture),
        mission.Collected.ToString(CultureInfo.InvariantCulture),mission.Delivered.ToString(CultureInfo.InvariantCulture),mission.Kills.ToString(CultureInfo.InvariantCulture),
        mission.Offer.Expiry.ToString(CultureInfo.InvariantCulture),mission.Stop.ToString(CultureInfo.InvariantCulture),mission.WarRedirect is null?"":"w");

    /// <summary>The events of one committed transaction for one account, in a fixed order: wallet rows, balance, location, claims, missions,
    /// reputation, notoriety.</summary>
    internal static List<(string Type,JsonNode Data)> Diff(TerminalProjection? before,TerminalProjection after,AccountState account,
        IReadOnlyList<NativeWalletRow>? rows,ITerminalNames? names,long now,NativeCommanderPlaces? places=null)
    {
        var events=new List<(string,JsonNode)>();
        foreach(var row in rows??[])events.Add(("wallet.tx",TerminalViews.WalletRow(row)));
        if(before is null||before.Credits!=after.Credits||before.CarrierBank!=after.CarrierBank)
            events.Add(("wallet.balance",new JsonObject{["credits"]=after.Credits,["carrierBank"]=after.CarrierBank}));
        if(before is not null&&(before.System!=after.System||before.Market!=after.Market))
            events.Add(("location.changed",TerminalViews.Location(after.System,after.Market,names)));
        // T-124: a move inside the system (on foot, aboard, a body, the journal's distance) regroups the Missions tab; a system or dock change already
        // says so with location.changed. Additive: an older add-on ignores the type.
        else if(before is not null&&after.Place is not null&&before.Place is not null&&before.Place!=after.Place)
            events.Add(("position.changed",TerminalMissionGroups.Position(TerminalMissionGroups.Of(account,places,names))));
        var played=NativeNotoriety.Played(account);
        if(before is not null&&after.Crime2Debts!=before.Crime2Debts)
            events.Add(("claim.wanted.changed",new JsonObject()));
        var claims=(account.NativeJustice?.Claims??[]).ToDictionary(claim=>claim.Id);
        foreach(var (id,key) in after.Claims)
        {
            if(!claims.TryGetValue(id,out var claim))continue;
            var was=before?.Claims.GetValueOrDefault(id);
            if(was==key)continue;
            var open=claim.Status==NativeJustice.Open;
            var wasOpen=was is not null&&was.StartsWith(NativeJustice.Open+"|",StringComparison.Ordinal);
            var item=TerminalViews.ClaimItem(claim,played,account.NativeJustice,names);
            if(was is null)events.Add((open?"claim.opened":"claim.closed",open?item:With(item,"how",TerminalViews.ClosedHow(claim))));
            else if(wasOpen&&!open)events.Add(("claim.closed",With(item,"how",TerminalViews.ClosedHow(claim))));
            else events.Add(("claim.updated",item));
        }
        var missions=(account.NativeMissions?.Active??[]).GroupBy(mission=>mission.MissionId).ToDictionary(group=>group.Key,group=>group.First());
        TerminalMissionGroups.Where? where=null;
        foreach(var (id,key) in after.Missions)
        {
            var was=before?.Missions.GetValueOrDefault(id);
            if(was==key||!missions.TryGetValue(id,out var mission))continue;
            var guide=TerminalMissionGuide.Of(mission,now,account.NativeUserId,names);
            where??=TerminalMissionGroups.Of(account,places,names);
            events.Add(("mission.changed",new JsonObject{["op"]=was is null?"added":"updated",["mission"]=TerminalViews.MissionItem(mission,now,account.NativeUserId,guide,
                TerminalMissionGroups.Place(mission,guide,where,now,places,account.NativeUserId,names))}));
        }
        if(before is not null)
            foreach(var id in before.Missions.Keys.Where(id=>!after.Missions.ContainsKey(id)))
                events.Add(("mission.changed",new JsonObject{["op"]="removed",["mission"]=new JsonObject{["id"]=TerminalViews.Id(id)}}));
        foreach(var (id,value) in after.Reputation)
        {
            var was=before?.Reputation.GetValueOrDefault(id,double.NaN)??double.NaN;
            if(before is null||was==value)continue;
            var (band,label)=TerminalViews.Band(value);
            events.Add(("reputation.changed",new JsonObject{["factionId"]=TerminalViews.Id(id),["value"]=Math.Round(value,2),["band"]=band,["bandLabel"]=label,
                ["delta"]=double.IsNaN(was)?Math.Round(value,2):Math.Round(value-was,2)}));
        }
        if(before is not null && after.ShipNotoriety is double ship)
        {
            if(before.ShipNotoriety!=ship) events.Add(("notoriety.changed",TerminalViews.ShipRating(ship)));
        }
        else if(before is not null&&(before.Notoriety!=after.Notoriety||before.ShipNotoriety.HasValue))
            events.Add(("notoriety.changed",new JsonObject{["value"]=after.Notoriety,["nextDecayPlayed"]=TerminalViews.NextDecay(after.Notoriety,after.NotorietyMark,played)}));
        Bank(events,before,after);
        Loans(events,before,after,account,rows,now);
        Carrier(events,before,after,account,now);
        return events;
    }
    /// <summary>The loan events (API-CONTRACT.md 6.2): taken, instalment paid, overdue, updated, repaid, sold, and garnish.applied per garnish row.</summary>
    private static void Loans(List<(string,JsonNode)> events,TerminalProjection? before,TerminalProjection after,AccountState account,IReadOnlyList<NativeWalletRow>? rows,long clock)
    {
        var loan=account.NativeBank?.Loan;var was=before?.Loan;var current=after.Loan;
        if(current is {} taken&&(was is null||was.Value.Id!=taken.Id)&&loan is not null)
            events.Add(("loan.taken",TerminalApi.LoanObject(account,loan,clock)));
        else if(current is {} same&&was is {} old&&loan is not null)
        {
            if(same.PaidInstalments>old.PaidInstalments)
            {
                var item=loan.Schedule.Where(value=>value.Paid>=value.Amount).Last();
                events.Add(("loan.instalment.paid",new JsonObject{["loanId"]=loan.Id,["n"]=item.N,["amount"]=item.Amount,["auto"]=loan.LastAuto&&same.LastEvent=="autopay",["remaining"]=same.Remaining}));
            }
            if(old.State!=NativeBankLoans.Overdue&&same.State==NativeBankLoans.Overdue)
                events.Add(("loan.overdue",new JsonObject{["loanId"]=loan.Id,["missedN"]=loan.Schedule.FirstOrDefault(value=>value.Status=="missed")?.N,["accelerated"]=true,
                    ["penalty"]=loan.Penalty,["setOff"]=loan.SetOff,["remaining"]=same.Remaining,
                    ["missionId"]=account.NativeMissions.Active.FirstOrDefault(value=>value.ServerAssigned==NativeServerMissions.Tag(NativeServerMissions.BankDebt,loan.Id)) is {} mission
                        ?TerminalViews.Id(mission.MissionId):null}));
            if(!old.Sold&&same.Sold)events.Add(("loan.sold",new JsonObject{["loanId"]=loan.Id,["collector"]=loan.Collector,["autopay"]="credits"}));
            if(old.Remaining!=same.Remaining)
                events.Add(("loan.updated",new JsonObject{["loanId"]=loan.Id,["remaining"]=same.Remaining,["paid"]=loan.PrincipalPaid+loan.InterestPaid+loan.PenaltyPaid,["state"]=same.State}));
        }
        if(was is {} closed&&(current is null||current.Value.Id!=closed.Id)&&account.NativeBank?.History.LastOrDefault(item=>item.LoanId==closed.Id) is {} history)
            events.Add(("loan.repaid",new JsonObject{["loanId"]=history.LoanId,["onTime"]=history.OnTime,["interestPaid"]=history.InterestPaid,["early"]=history.Early}));
        foreach(var row in rows??[])
            if(row.Source=="bank.garnish")
                events.Add(("garnish.applied",new JsonObject{["incomeSeq"]=row.Ref?.Of,["income"]=rows!.FirstOrDefault(value=>value.Seq.ToString(CultureInfo.InvariantCulture)==row.Ref?.Of)?.Amount,
                    ["amount"]=-row.Amount,["remaining"]=loan is null?0:NativeBankLoans.Remaining(loan),["loanId"]=row.Ref?.Id}));
    }
    /// <summary>The bank events (API-CONTRACT.md 6.2): accounts opened, closed and changed; a stored bank's status, rates and rumour.</summary>
    private static void Bank(List<(string,JsonNode)> events,TerminalProjection? before,TerminalProjection after)
    {
        if(after.BankAccounts is not {} accounts)return;
        var old=before?.BankAccounts??new Dictionary<string,(ulong,long,string)>();
        var oldBanks=before?.Banks??new Dictionary<ulong,(string,string,string?)>();
        foreach(var (number,(bank,balance,change)) in accounts)
        {
            if(!old.TryGetValue(number,out var was))
            {
                if(before is not null)events.Add(("bank.account.opened",new JsonObject{["accountNo"]=number,["bankId"]=TerminalViews.Id(bank),["reason"]="user"}));
                continue;
            }
            if(was.Balance!=balance)
                events.Add(("bank.account.changed",new JsonObject{["accountNo"]=number,["bankId"]=TerminalViews.Id(bank),["balance"]=balance,["delta"]=balance-was.Balance,["reason"]=change}));
        }
        foreach(var (number,(bank,_,_)) in old.Where(pair=>!accounts.ContainsKey(pair.Key)))
        {
            var closed=after.Banks?.TryGetValue(bank,out var now)==true&&now.Status==NativeBank.Closed;
            events.Add(("bank.account.closed",new JsonObject{["accountNo"]=number,["bankId"]=TerminalViews.Id(bank),["reason"]=closed?"bank_closed":"dormant"}));
        }
        foreach(var (bank,(status,rates,rumour)) in after.Banks??new Dictionary<ulong,(string,string,string?)>())
        {
            if(!oldBanks.TryGetValue(bank,out var was))continue;
            if(was.Status!=status)events.Add(("bank.status.changed",new JsonObject{["bankId"]=TerminalViews.Id(bank),["status"]=status,
                ["outcome"]=status switch{NativeBank.Frozen=>"freeze",NativeBank.Closed=>"closure",_=>was.Status==NativeBank.Frozen?"unfreeze":"none"}}));
            if(was.Rates!=rates)
            {
                var parts=rates.Split('|');
                events.Add(("bank.rates.changed",new JsonObject{["bankId"]=TerminalViews.Id(bank),["depositRatePct"]=double.Parse(parts[0],CultureInfo.InvariantCulture),
                    ["loanRatePct"]=double.Parse(parts[1],CultureInfo.InvariantCulture),["risk"]=new JsonObject{["level"]=NativeBankPolicy.BadgeCodes[int.Parse(parts[2],CultureInfo.InvariantCulture)],
                        ["label"]=NativeBankPolicy.BadgeLabels[int.Parse(parts[2],CultureInfo.InvariantCulture)]},["stateLabel"]=NativeBankPolicy.StateLabel(parts[3])}));
            }
            if(rumour is not null&&was.Rumour!=rumour)events.Add(("bank.rumour",new JsonObject{["bankId"]=TerminalViews.Id(bank),["text"]=rumour}));
        }
    }
    /// <summary>The carrier events (API-CONTRACT.md 6.2): every change of the route, of an order, and appended wallet rows. Also for what a game data call's
    /// catch-up resolved: the projection sees any commit. None for an account's first projection.</summary>
    private static void Carrier(List<(string,JsonNode)> events,TerminalProjection? before,TerminalProjection after,AccountState account,long now)
    {
        if(before is null)return;
        var carrier=account.NativeFleetCarrier?.Carrier;
        if(before.CarrierRoute!=after.CarrierRoute)
            events.Add(("carrier.route.changed",new JsonObject{["route"]=carrier?.Route is {} route?TerminalCarrierViews.Route(NativeCarrierRouteService.RouteView(carrier,route,now)):null}));
        foreach(var (id,key) in after.CarrierOrders??new Dictionary<string,string>())
        {
            if(before.CarrierOrders?.GetValueOrDefault(id)==key||carrier?.Orders?.Items.FirstOrDefault(order=>order.Id==id) is not {} order)continue;
            events.Add(("carrier.orders.changed",new JsonObject{["order"]=TerminalCarrierViews.Order(NativeCarrierOrderService.View(carrier,order,now))}));
        }
        if(after.CarrierWallet is {} wallet&&before.CarrierWallet?.Sequence!=wallet.Sequence&&(before.CarrierWallet is not null||wallet.Sequence>0))
            events.Add(("carrier.wallet.changed",new JsonObject{["balance"]=wallet.Balance,["lastSeq"]=wallet.Sequence.ToString(CultureInfo.InvariantCulture)}));
    }
    private static JsonObject With(JsonObject item,string key,string value){item[key]=value;return item;}
}
