using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// A refused delivery-order operation (CARRIER-ORDERS.md, contract 4.10 codes): <see cref="Code"/> is the stable machine code, <see cref="Details"/>
/// its details. Thrown before anything changes.
/// </summary>
internal sealed class NativeCarrierOrderException(string code,string message,IReadOnlyDictionary<string,string>? details=null):InvalidOperationException(message)
{
    internal string Code{get;}=code;
    internal IReadOnlyDictionary<string,string> Details{get;}=details??new Dictionary<string,string>();
    /// <summary>The HTTP-style status for the terminal envelope: 404 not found, 400 bad input, 503 loading, else 409.</summary>
    internal int Status=>Code switch
    {
        "no_carrier" or "order_not_found"=>404,"premium_invalid" or "tonnes_invalid" or "commodity_invalid"=>400,"catalog_loading"=>503,_=>409,
    };
}

/// <summary>
/// POLICY mod (CARRIER-ORDERS.md): delivery orders of the personal carrier, executed by simulated NPC contractors. The engine is a lazy deterministic
/// catch-up like the route (<see cref="StepOrders"/>): acceptances and batch landings happen at their virtual times, in time order over all orders;
/// deliveries pause during the jump window. Beyond 50 ly from populated space freight cancels on 337337 and pauses on legacy. Activity pauses
/// beyond the 30-day inactivity horizon. Landed batches go into the cargo hold at once (tritium then follows the 30 % top-up) and are billed
/// later in the same pass (<see cref="BillOrders(AccountState)"/>, after the NPC trade), so the wallet's hourly NPC rows keep their times.
/// <para>Money: the order total is reserved at placement (a "res" row, no balance change); <see cref="Available"/> excludes the reserve, so no
/// other spending can use it; each billed batch pays from it ("ord", balance falls); a cancel or a closed order refunds the rest ("res", negative).
/// Invariant: Balance &gt;= the sum of the order reserves.</para>
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    /// <summary>The galaxy view of the orders (pack + system catalogue; OfflineGameData sets it); null: unknown (no 50 ly pause, no new orders).</summary>
    internal ICarrierOrderWorld? OrderWorld{get;set;}
    /// <summary>The inactivity horizon of the running pre-pass (<see cref="Advance(AccountState,long?)"/>); null outside it.</summary>
    private long? ordersHorizon;
    internal const string OrderBatchTrigger="order-batch";
    /// <summary>POLICY: a batch that finds the hold full waits at the carrier and tries again after this long.</summary>
    internal const long HoldFullRetrySeconds=3600;

    /// <summary>The carrier delivery orders act on (POLICY: the personal carrier, as routes and the tritium top-up).</summary>
    internal static NativeOwnedCarrier? OrderCarrier(AccountState account)=>account.NativeFleetCarrier?.Carrier;
    /// <summary>Credits reserved for the carrier's delivery orders.</summary>
    internal static long OrdersReserved(NativeOwnedCarrier carrier)=>carrier.Orders?.Items.Sum(order=>order.Reserved)??0;
    /// <summary>Tonnes still to arrive for the carrier's orders.</summary>
    internal static int OrdersPending(NativeOwnedCarrier carrier)=>carrier.Orders?.Items.Sum(order=>order.FuelDelivery?0:order.Pending)??0;
    /// <summary>Free space less the tonnes still to arrive: what a new order, the NPC warehouse and a service install may still take.</summary>
    internal static int OrderableSpace(NativeOwnedCarrier carrier)=>Math.Max(0,FreeSpace(carrier)-OrdersPending(carrier));
    private static bool HasOpenOrders(NativeOwnedCarrier carrier)=>carrier.Orders?.Items.Any(order=>order.IsOpen)==true;
    internal static long OrderNumber(NativeCarrierOrder order)=>long.TryParse(order.Id.AsSpan(4),NumberStyles.None,CultureInfo.InvariantCulture,out var n)?n:0;

    // ---- the catch-up ----

    /// <summary>
    /// Runs the deliveries of <paramref name="carrier"/> up to <paramref name="until"/> (virtual time, never past the inactivity horizon of the pass).
    /// With <paramref name="stopOnTritium"/> it stops right after the first batch of tritium and returns its landing time (the route's tritium
    /// resume); else null. Never throws: a fault restores the orders, the hold and the depot as they were (logged carrier.order.failed).
    /// </summary>
    internal long? StepOrders(AccountState account,NativeOwnedCarrier carrier,long until,bool stopOnTritium=false)
    {
        if(carrier.Orders is not {} orders||!ReferenceEquals(carrier,OrderCarrier(account)))return null;
        if(until<orders.ClockUnix)return null;   // a clock that went back: nothing until it passes the stored time
        if(!orders.Items.Any(order=>order.IsOpen))
        {
            if(orders.PauseCode is not null)orders.PauseCode=null;
            return null;
        }
        var snapshot=JsonSerializer.Serialize(orders);
        var hold=carrier.CargoHold?.Select(row=>new NativeCarrierStock{Id=row.Id,Quantity=row.Quantity}).ToList();var fuel=carrier.Fuel;
        try
        {
            var landed=StepTanker(carrier,orders,until);
            if(stopOnTritium&&landed.HasValue)return landed;
            if(!orders.Items.Any(o=>o.IsOpen&&!o.FuelDelivery)){orders.PauseCode=null;return null;}
            if(NativeContentBuild.LawAndDisorder(account)&&until>=carrier.ArrivalUnix)
            {
                if(FarFromPopulated(carrier,orders))
                {
                    CancelDistantFreight(carrier,orders,until);
                    return null;
                }
                // Wait for a real distance after a jump. Do not land or cancel on a loading catalogue.
                if(orders.NearLy<0&&orders.PauseCode is "jumping" or "far_from_populated")return null;
            }
            return RunOrders(account,carrier,orders,until,stopOnTritium);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            carrier.Orders=JsonSerializer.Deserialize<NativeCarrierOrders>(snapshot);carrier.CargoHold=hold;carrier.Fuel=fuel;
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.order.failed","The delivery-order catch-up failed; nothing of it was kept.",
                new Dictionary<string,string?>{["until"]=Number(until)},error);
            return null;
        }
    }

    // The landing clock stopped at lockdown. Nothing still in flight can be delivered outside the service area,
    // including a last batch retained by a manual cancellation. BillOrders settles landed batches before release.
    private static void CancelDistantFreight(NativeOwnedCarrier carrier,NativeCarrierOrders orders,long until)
    {
        foreach(var order in orders.Open.Where(o=>!o.FuelDelivery))
        {
            var at=Math.Max(order.PlacedUnix,Math.Max(orders.ClockUnix,carrier.ArrivalUnix));
            if(carrier.ArrivalUnix==0)at=until;
            order.Status="cancelled";
            order.ClosedUnix=at;
            order.InFlight=0;
            order.HeldSeconds=order.DueUnix=0;
            Event(order,at,"cancelled",reason:"far_from_populated");
            OrderLog("info","carrier.order.cancelled","The carrier left the freight service area.",order,at,("code","far_from_populated"));
        }
        orders.PauseCode=null;
    }

    private long? RunOrders(AccountState account,NativeOwnedCarrier carrier,NativeCarrierOrders orders,long until,bool stopOnTritium)
    {
        var now=clock();
        var horizon=Math.Min(now,ordersHorizon??NativeCarrierActivity.SimulationHorizon(account,now));
        // The clock moves only to event and transition times (a pass with nothing to do leaves the state unchanged, so the dispatch skips its write);
        // each loop pass resolves a block, a resume or the events up to the next block edge. The bound only guards against a bug looping forever.
        for(var guard=0;guard<1_000_000;guard++)
        {
            var t=orders.ClockUnix;
            if(Block(carrier,orders,t,horizon,now) is {} code)
            {
                if(orders.PauseCode is null)PauseOrders(carrier,orders,code,t);
                else if(orders.PauseCode!=code)
                {
                    orders.PauseCode=code;
                    OrderLog("info","carrier.order.paused","Delivery orders stay paused for another reason.",null,t,("code",code));
                }
                // The suspension ends at the return (now, evaluated in this pass); the jump window when the jump executes and the 50 ly pause when the
                // carrier moves (both resumed at the arrival, see ResumeAt).
                if(code=="suspended"&&until>=now){orders.ClockUnix=now;continue;}
                return null;
            }
            if(orders.PauseCode is not null)
            {
                var resume=ResumeAt(carrier,orders,t);
                if(resume>until)return null;
                // The pause may end inside another block (an arrival after the inactivity horizon): the pause goes on from there.
                if(resume>t&&Block(carrier,orders,resume,horizon,now) is not null){orders.ClockUnix=resume;continue;}
                orders.ClockUnix=t=resume;
                ResumeOrders(account,carrier,orders,t);
            }
            var edge=until;
            if(horizon<now&&t<horizon)edge=Math.Min(edge,horizon);
            if(carrier.Jump is {} jump)edge=Math.Min(edge,Math.Max(t,jump.DepartureUnix-LockdownLeadSeconds));
            while(NextEvent(orders) is {} next&&next.DueUnix<=edge)
            {
                var at=Math.Max(orders.ClockUnix,next.DueUnix);
                orders.ClockUnix=at;
                if(FireOrder(account,carrier,next,at)&&stopOnTritium)return at;
            }
            if(edge>=until)return null;
            orders.ClockUnix=edge;   // a block starts here (the inactivity horizon or the pad lockdown): paused in the next loop pass
        }
        throw new InvalidOperationException("The delivery-order catch-up did not converge.");
    }

    /// <summary>
    /// When a pause that no longer blocks at <paramref name="t"/> ended: the suspension at <paramref name="t"/> (the return); the jump window and the
    /// 50 ly pause at the carrier's last arrival after the pause began, else (a jump cancelled inside the lockdown) at the cancel.
    /// </summary>
    private static long ResumeAt(NativeOwnedCarrier carrier,NativeCarrierOrders orders,long t)
    {
        if(orders.PauseCode=="suspended")return t;
        return Math.Max(t,carrier.ArrivalUnix>orders.PausedUnix?carrier.ArrivalUnix:carrier.JumpPlanUnix);
    }

    /// <summary>Why deliveries cannot run at <paramref name="t"/>: suspended (inactivity), jumping (pad lockdown to arrival), far_from_populated; null: they run.</summary>
    private string? Block(NativeOwnedCarrier carrier,NativeCarrierOrders orders,long t,long horizon,long now)
    {
        if(horizon<now&&t>=horizon&&t<now)return "suspended";
        if(carrier.Jump is {} jump&&t>=jump.DepartureUnix-LockdownLeadSeconds)return "jumping";
        return FarFromPopulated(carrier,orders)?"far_from_populated":null;
    }

    /// <summary>True when the carrier is more than 50 ly from a populated system (cached per carrier system in the orders state; unknown = within range).</summary>
    internal bool FarFromPopulated(NativeOwnedCarrier carrier,NativeCarrierOrders orders)
    {
        if(orders.NearOf!=carrier.SystemAddress||orders.NearLy<0)   // unknown (catalogue loading): asked again until known
        {
            CarrierOrderPlace? place=null;
            try{place=OrderWorld?.NearestPopulated(carrier.SystemAddress,carrier.Coords);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            orders.NearOf=carrier.SystemAddress;orders.NearName=Clip(place?.Name)??"";
            orders.NearLy=place is null||!double.IsFinite(place.DistanceLy)?-1:Math.Min(place.DistanceLy,1e7);
        }
        return orders.NearLy>NativeCarrierOrderRules.PopulatedLimitLy;
    }

    private static NativeCarrierOrder? NextEvent(NativeCarrierOrders orders)
    {
        NativeCarrierOrder? best=null;
        foreach(var order in orders.Items)
            if(order.IsOpen&&!order.FuelDelivery&&order.DueUnix>0&&(best is null||order.DueUnix<best.DueUnix))best=order;
        return best;
    }

    /// <summary>The pause of every open order at <paramref name="t"/>: the time left to its next event is frozen.</summary>
    private static void PauseOrders(NativeOwnedCarrier carrier,NativeCarrierOrders orders,string code,long t)
    {
        orders.PauseCode=code;orders.PausedUnix=t;orders.PausedSystem=carrier.SystemAddress;
        foreach(var order in orders.Items.Where(order=>order.IsOpen&&!order.FuelDelivery))
        {
            if(order.DueUnix>0){order.HeldSeconds=Math.Max(0,order.DueUnix-t);order.DueUnix=0;}
            Event(order,t,"paused",reason:code);
            OrderLog("info","carrier.order.paused","Delivery orders paused.",order,t,("code",code));
        }
    }

    /// <summary>
    /// The resume at <paramref name="t"/>: a search continues where it stopped; a contractor whose carrier moved meanwhile flies its laden leg to the
    /// new position (the part of its trip before loading is kept), else its trip continues where it stopped.
    /// </summary>
    private static void ResumeOrders(AccountState account,NativeOwnedCarrier carrier,NativeCarrierOrders orders,long t)
    {
        var code=orders.PauseCode;
        orders.PauseCode=null;
        foreach(var order in orders.Items.Where(order=>order.IsOpen&&!order.FuelDelivery))
        {
            if(order.Status=="searching"||order.LegSystem==carrier.SystemAddress)order.DueUnix=t+order.HeldSeconds;
            else
            {
                var before=order.LegSeconds;
                Legs(order,carrier);
                order.DueUnix=t+Math.Max(0,order.HeldSeconds-before)+order.LegSeconds;
            }
            order.HeldSeconds=0;
            Event(order,t,"resumed",reason:code);
            OrderLog("info","carrier.order.resumed","Delivery orders resumed.",order,t,("code",code),("system",Number(carrier.SystemAddress)));
        }
    }

    /// <summary>The contractor's legs at the carrier's current position (from its pad's seller).</summary>
    private static void Legs(NativeCarrierOrder order,NativeOwnedCarrier carrier)
    {
        if(order.Contractor is not {} contractor)return;
        var source=order.Source(contractor.Pad);
        var distance=source is null?0:carrier.Coords is {Length:3} at?NativeCarrierOrderRules.Distance(source.Coords,at):source.DistanceLy;
        order.LegSeconds=NativeCarrierOrderRules.LegSeconds(distance,contractor.RangeLy);order.RoundTripSeconds=2*order.LegSeconds;order.LegSystem=carrier.SystemAddress;
    }

    /// <summary>One event of <paramref name="order"/> at <paramref name="t"/>: an acceptance or a landing. True when tritium landed.</summary>
    private bool FireOrder(AccountState account,NativeOwnedCarrier carrier,NativeCarrierOrder order,long t)
    {
        if(order.Status=="searching")
        {
            var contractor=NativeCarrierOrderRules.Contractor(carrier.Id,OrderNumber(order),order.Attempt,order.PremiumPct,
                pad=>order.Sources.Any(source=>source.Pad==pad));
            order.Status="delivering";order.Contractor=contractor;
            Legs(order,carrier);
            order.InFlight=Math.Min(contractor.PerTrip,order.Tonnes-order.Delivered);
            order.DueUnix=t+order.LegSeconds;
            Event(order,t,"accepted",reason:contractor.Name);
            OrderLog("info","carrier.order.accepted","A contractor accepted a delivery order.",order,t,("class",contractor.Class),("ship",contractor.Ship),
                ("ships",Number(contractor.Ships)),("perTrip",Number(contractor.PerTrip)),("legSeconds",Number(order.LegSeconds)));
            OrderMail(account,order,contractor.Name+" accepted your order for "+Tonnes(order.Tonnes)+" of "+order.Name+": "
                +(contractor.Ships>1?contractor.Ships+" x ":"")+contractor.Ship+", "+Tonnes(contractor.PerTrip)+" per trip, about "+order.TripsTotal+" trips. "
                +"The first batch arrives in about "+Minutes(order.LegSeconds)+".",t);
            return false;
        }
        if(order.LegSystem!=carrier.SystemAddress)Legs(order,carrier);   // defensive: every move passes through a pause
        var free=FreeSpace(carrier);
        var land=Math.Min(order.InFlight,free);
        if(land>0&&carrier.CargoHold?.Count>=NativeCarrierStock.MaximumRows&&carrier.CargoHold.All(row=>row.Id!=order.CommodityId))land=0;
        var tritium=false;
        if(land>0)
        {
            AddToHold(carrier,order.CommodityId,land);
            order.Delivered+=land;order.InFlight-=land;order.TripsDone++;
            (order.Unbilled??=[]).Add(new(){Utc=t,Tonnes=land});
            Event(order,t,"batch",n:order.TripsDone,q:land);
            OrderLog("info","carrier.order.batch","A delivery batch landed in the carrier's cargo hold.",order,t,("tonnes",Number(land)),
                ("trip",Number(order.TripsDone)),("delivered",Number(order.Delivered)));
            if(order.CommodityId==TritiumCommodityId){tritium=true;AutofillTritium(carrier,t,OrderBatchTrigger);}
        }
        if(order.InFlight>0)
        {
            // Defensive (the pending tonnes keep their space free): the rest waits at the carrier and tries again later.
            Event(order,t,"hold_full",q:order.InFlight);
            OrderLog("warning","carrier.order.batch","A delivery batch found the carrier's hold full; the rest waits.",order,t,("waiting",Number(order.InFlight)));
            order.DueUnix=t+HoldFullRetrySeconds;
            return tritium;
        }
        if(order.Status=="cancelled")
        {
            order.DueUnix=0;order.ClosedUnix=t;
            return tritium;
        }
        if(order.Delivered>=order.Tonnes)
        {
            order.Status="done";order.DueUnix=0;order.ClosedUnix=t;
            Event(order,t,"completed",q:order.Delivered);
            OrderLog("info","carrier.order.completed","A delivery order is complete.",order,t,("trips",Number(order.TripsDone)));
            OrderMail(account,order,"Your order for "+Tonnes(order.Tonnes)+" of "+order.Name+" is complete: "+order.TripsDone+" trips by "
                +(order.Contractor?.Name??"the contractor")+", "+Credits(order.Tonnes*order.UnitPrice)+" paid from the carrier's reserve. Everything is in the carrier's cargo hold.",t);
            return tritium;
        }
        order.InFlight=Math.Min(order.Contractor!.PerTrip,order.Tonnes-order.Delivered);
        order.DueUnix=t+order.RoundTripSeconds;
        return tritium;
    }

    internal static void AddToHold(NativeOwnedCarrier carrier,ulong id,int tonnes)
    {
        var rows=carrier.CargoHold??[];
        var index=rows.FindIndex(row=>row.Id>=id);
        if(index>=0&&rows[index].Id==id)rows[index].Quantity=checked(rows[index].Quantity+tonnes);
        else rows.Insert(index<0?rows.Count:index,new(){Id=id,Quantity=tonnes});
        carrier.CargoHold=rows;
    }

    // ---- billing (after the NPC trade of the pass) ----

    /// <summary>Books the landed batches of the account's personal carrier and the refunds of closed orders (see <see cref="BillOrders(NativeOwnedCarrier)"/>).</summary>
    internal void BillOrders(AccountState account)
    {
        if(OrderCarrier(account) is not {} carrier)return;
        BillOrders(carrier);
        if(carrier.Orders is {} orders&&NativeContentBuild.LawAndDisorder(account))
        {
            var now=clock();
            orders.Items.RemoveAll(order=>order.Expired(now));
        }
    }

    /// <summary>
    /// One "ord" wallet row per landed batch (its landing time, paid from the order's reserve; frequent: rolled up per UTC day after 48 h), in time
    /// order over all orders, then a "res" refund row for every closed order still holding a reserve. Never throws (each row is atomic).
    /// </summary>
    internal void BillOrders(NativeOwnedCarrier carrier)
    {
        if(carrier.Orders is not {} orders)return;
        try
        {
            var due=orders.Items.SelectMany((order,index)=>(order.Unbilled??[]).Select(batch=>(Order:order,Index:index,Batch:batch)))
                .OrderBy(entry=>entry.Batch.Utc).ThenBy(entry=>entry.Index).ToArray();
            foreach(var (order,_,batch) in due)
            {
                var cost=Math.Min(checked(batch.Tonnes*order.UnitPrice),order.Reserved);
                var before=carrier.Balance;
                try{NativeCarrierWallet.Apply(carrier,-cost,NativeCarrierWallet.Orders,OrderParams(order,batch.Tonnes),batch.Utc,frequent:true);}
                catch(Exception)when(carrier.Balance!=before){NativeCarrierWallet.RestoreUncommitted(carrier,before);throw;}   // the row did not commit: the balance neither
                order.Paid+=cost;order.Reserved-=cost;
                order.Unbilled!.Remove(batch);
                if(order.Unbilled.Count==0)order.Unbilled=null;
            }
            foreach(var order in orders.Items.Where(order=>!order.IsOpen&&order.Reserved>0&&order.Unbilled is null))
            {
                var refund=order.Reserved;
                NativeCarrierWallet.Apply(carrier,-refund,NativeCarrierWallet.Reserve,OrderParams(order,0),order.ClosedUnix>0?order.ClosedUnix:clock());
                order.Reserved=0;
                Event(order,order.ClosedUnix,"refunded",q:refund);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.order.failed","Delivery-order billing failed; the rest is billed later.",exception:error);
        }
    }

    private static Dictionary<string,string> OrderParams(NativeCarrierOrder order,int tonnes)
    {
        var parameters=new Dictionary<string,string>{["o"]=order.Id,["g"]=order.Symbol};
        if(tonnes>0)parameters["q"]=Number(tonnes);
        return parameters;
    }

    // ---- owner operations (inside the dispatch transaction after the pre-pass; validated by the order service first) ----

    /// <summary>What a placement needs (from a valid quote): the good, tonnes, premium, prices and the sellers by pad.</summary>
    internal sealed record OrderDraft(CarrierOrderGood Good,int Tonnes,int PremiumPct,long AvgPrice,int MarketsCounted,long UnitPrice,long Total,
        IReadOnlyList<NativeCarrierOrderSource> Sources,bool FuelDelivery=false);

    /// <summary>Places an order: reserved in full (a "res" row), searching from now (held while the deliveries are paused).</summary>
    internal NativeCarrierOrder OrderPlace(AccountState account,NativeOwnedCarrier carrier,OrderDraft draft)
    {
        var now=clock();
        StepOrders(account,carrier,now);
        var orders=carrier.Orders??=new(){ClockUnix=now};
        if(orders.ClockUnix<now&&!HasOpenOrders(carrier))orders.ClockUnix=now;
        var number=orders.Sequence+1;
        var order=new NativeCarrierOrder
        {
            Id="ord-"+Number(number),CommodityId=draft.Good.Id,Name=Clip(draft.Good.Name)??"",Symbol=Clip(draft.Good.Symbol)??"",Illegal=draft.Good.Illegal,
            Tonnes=draft.Tonnes,PremiumPct=draft.PremiumPct,AvgPrice=draft.AvgPrice,MarketsCounted=draft.MarketsCounted,UnitPrice=draft.UnitPrice,
            Sources=draft.Sources.ToList(),PlacedUnix=now,SearchingSinceUnix=now,Reserved=draft.Total,
        };
        if(draft.FuelDelivery)DispatchTanker(carrier,order,now);
        else StartSearch(carrier,orders,order,now);
        NativeCarrierWallet.Apply(carrier,draft.Total,NativeCarrierWallet.Reserve,OrderParams(order,draft.Tonnes),now);
        orders.Sequence=number;orders.Items.Add(order);
        if(!NativeContentBuild.LawAndDisorder(account))TrimLegacyOrders(orders);
        Event(order,now,draft.FuelDelivery?"tanker":"placed",n:draft.PremiumPct,q:draft.Tonnes,reason:draft.FuelDelivery?order.Sources[0].SystemName:null);
        OrderLog("info","carrier.order.placed","A delivery order was placed.",order,now,("total",Number(draft.Total)),("unitPrice",Number(draft.UnitPrice)),
            ("markets",Number(draft.MarketsCounted)),("waitSeconds",Number(order.DueUnix>0?order.DueUnix-now:order.HeldSeconds)));
        StepOrders(account,carrier,now);
        BillOrders(carrier);
        return order;
    }

    /// <summary>A new premium for a searching order (from a quote at it): the reserve follows the new total, the search starts again (attempt + 1).</summary>
    internal NativeCarrierOrder OrderPremium(AccountState account,NativeOwnedCarrier carrier,NativeCarrierOrder order,OrderDraft draft)
    {
        var now=clock();
        var delta=checked(draft.Total-order.Reserved);
        order.PremiumPct=draft.PremiumPct;order.AvgPrice=draft.AvgPrice;order.MarketsCounted=draft.MarketsCounted;order.UnitPrice=draft.UnitPrice;
        order.Sources=draft.Sources.ToList();order.Reserved=draft.Total;order.Attempt++;order.SearchingSinceUnix=now;
        StartSearch(carrier,carrier.Orders!,order,now);
        if(delta!=0)NativeCarrierWallet.Apply(carrier,delta,NativeCarrierWallet.Reserve,OrderParams(order,0),now);
        Event(order,now,"premium",n:draft.PremiumPct);
        OrderLog("info","carrier.order.premium","A searching delivery order got a new premium; the search starts again.",order,now,("total",Number(draft.Total)),
            ("attempt",Number(order.Attempt)));
        StepOrders(account,carrier,now);
        BillOrders(carrier);
        return order;
    }

    /// <summary>
    /// Cancels an order: nothing more is searched or loaded; a batch already under way (on its laden leg) is still delivered and paid; the rest of the
    /// reserve is refunded now. Returns the refunded credits.
    /// </summary>
    internal long OrderCancel(AccountState account,NativeOwnedCarrier carrier,NativeCarrierOrder order)
    {
        var now=clock();
        var orders=carrier.Orders!;
        if(order.FuelDelivery)orders.FuelDeclinedAt=carrier.SystemAddress;
        var underWay=!order.FuelDelivery&&order.Status=="delivering"&&order.InFlight>0
            &&(orders.PauseCode is null?order.DueUnix-now<=order.LegSeconds:order.HeldSeconds<=order.LegSeconds);
        order.Status="cancelled";
        if(!underWay){order.InFlight=0;order.DueUnix=0;order.HeldSeconds=0;order.ClosedUnix=now;}
        var unbilled=(order.Unbilled??[]).Sum(batch=>(long)batch.Tonnes*order.UnitPrice);
        var refund=Math.Max(0,order.Reserved-unbilled-(underWay?(long)order.InFlight*order.UnitPrice:0));
        if(refund>0)
        {
            NativeCarrierWallet.Apply(carrier,-refund,NativeCarrierWallet.Reserve,OrderParams(order,0),now);
            order.Reserved-=refund;
            Event(order,now,"refunded",q:refund);
        }
        Event(order,now,"cancelled",n:underWay?order.InFlight:0);
        OrderLog("info","carrier.order.cancelled","A delivery order was cancelled by its owner.",order,now,("refunded",Number(refund)),
            ("underWay",Number(underWay?order.InFlight:0)));
        OrderMail(account,order,"Your order for "+Tonnes(order.Tonnes)+" of "+order.Name+" is cancelled after "+Tonnes(order.Delivered)+". "
            +Credits(refund)+" returned to the carrier's balance."+(underWay?" The batch already under way ("+Tonnes(order.InFlight)+") is still delivered and paid.":""),now);
        BillOrders(carrier);
        return refund;
    }

    /// <summary>The search of <paramref name="order"/> from <paramref name="now"/>: the drawn wait (held while the deliveries are paused).</summary>
    private static void StartSearch(NativeOwnedCarrier carrier,NativeCarrierOrders orders,NativeCarrierOrder order,long now)
    {
        var wait=NativeCarrierOrderRules.Wait(carrier.Id,OrderNumber(order) is >0 and var n?n:orders.Sequence+1,order.Attempt,order.PremiumPct);
        order.Status="searching";order.Contractor=null;order.InFlight=0;order.LegSeconds=0;order.RoundTripSeconds=0;order.LegSystem=0;
        if(orders.PauseCode is null){order.DueUnix=now+wait;order.HeldSeconds=0;}
        else{order.DueUnix=0;order.HeldSeconds=wait;}
    }

    /// <summary>Keeps every open order and the last closed ones (a closed order still holding a reserve or unbilled batches is kept too).</summary>
    private static void TrimLegacyOrders(NativeCarrierOrders orders)
    {
        var closed=orders.Items.Where(order=>!order.IsOpen&&order.Reserved==0&&order.Unbilled is null).ToList();
        foreach(var old in closed.Take(Math.Max(0,closed.Count-NativeCarrierOrders.LegacyClosed)))orders.Items.Remove(old);
    }

    // ---- log, mail, diagnostics ----

    private static void Event(NativeCarrierOrder order,long t,string code,long n=0,long q=0,string? reason=null)
    {
        order.Log.Add(new(){Utc=t,Code=code,N=n,Q=q,R=Clip(reason)});
        if(order.Log.Count>NativeCarrierOrder.MaximumLog)order.Log.RemoveRange(0,order.Log.Count-NativeCarrierOrder.MaximumLog);
    }

    private static void OrderMail(AccountState account,NativeCarrierOrder order,string body,long at)
        =>NativeChatCommands.ServerMail(account,"Carrier order "+order.Id,body,at);

    /// <summary>carrier.order.* rows: the order id, commodity, tonnes and status; never the commander's name or id (the carrier id derives from it).</summary>
    private static void OrderLog(string level,string name,string message,NativeCarrierOrder? order,long at,params (string Key,string? Value)[] extra)
    {
        var fields=new Dictionary<string,string?>{["at"]=Number(at)};
        if(order is not null)
        {
            fields["orderId"]=order.Id;fields["commodityId"]=order.CommodityId.ToString(CultureInfo.InvariantCulture);fields["tonnes"]=Number(order.Tonnes);
            fields["premium"]=Number(order.PremiumPct);fields["status"]=order.Status;
        }
        foreach(var (key,value) in extra)fields[key]=value;
        OfflineDiagnostics.Current?.Write(level,"business.carrier",name,message,fields);
    }

    private static string Tonnes(long tonnes)=>tonnes.ToString("#,0",CultureInfo.InvariantCulture)+" t";
    private static string Credits(long credits)=>credits.ToString("#,0",CultureInfo.InvariantCulture)+" CR";
    private static string Minutes(long seconds)=>seconds>=5400?(seconds/3600.0).ToString("0.#",CultureInfo.InvariantCulture)+" h":Math.Max(1,(seconds+59)/60)+" min";
}
