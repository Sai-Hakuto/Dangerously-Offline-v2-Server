namespace DangerouslyOffline.Core;

/// <summary>A simulated fuel contractor, independent of ordinary market stock and cargo contacts.</summary>
internal sealed record CacsFuelOffer(string Source,double DistanceLy,long BasePrice,int MultiplierBps,long UnitPrice,int Tonnes,int EtaSeconds)
{
    internal long Total=>checked(UnitPrice*Tonnes);
}

internal sealed partial class NativeCarrierManagement
{
    internal const double FuelDeliveryRadiusLy=200;
    internal const string FuelQuoteKey="cacs-tritium";
    private const int TankerRangeLy=25;
    internal static bool HasTanker(NativeOwnedCarrier c)=>c.Orders?.Items.Any(o=>o.FuelDelivery&&o.IsOpen)==true;
    internal static int FuelMultiplier(double distanceLy)=>
        10_000+(int)Math.Round(90_000*Math.Clamp(distanceLy/FuelDeliveryRadiusLy,0,1),MidpointRounding.AwayFromZero);

    internal CacsFuelOffer? FuelOffer(AccountState account, bool automatic)
    {
        if(!NativeContentBuild.LawAndDisorder(account)||OrderCarrier(account) is not {} c||c.State!="normalOperation"
            ||c.Jump is not null||c.Route is {Status:"running" or "scheduled"}||c.Fuel>=c.FuelCapacity
            ||c.Orders?.Items.Any(o=>o.IsOpen&&o.CommodityId==TritiumCommodityId)==true
            ||c.Orders?.Open.Count()>=NativeCarrierOrders.MaximumOpen||OrderWorld is not {} world)return null;
        if(automatic&&(!BelowAutofill(c.Fuel,c.FuelCapacity)||c.Orders?.FuelDeclinedAt==c.SystemAddress||!NpcTradeOptions.Enabled))return null;
        if(NativeCarrierNpcTrade.WarehouseGood(TritiumCommodityId) is not {Median:>0} good||Available(c)<good.Median)return null;

        // A nearby address may even have the same coordinates. Only the local population lookup can spend automatically.
        var source=automatic?world.LocalPopulation(c.SystemAddress):world.NearestPopulated(c.SystemAddress,c.Coords);
        if(source is null||!double.IsFinite(source.DistanceLy)||source.DistanceLy is <0 or >FuelDeliveryRadiusLy
            ||automatic&&source.DistanceLy!=0)return null;
        var bps=FuelMultiplier(source.DistanceLy);
        long price=checked((good.Median*bps+9_999)/10_000);
        int tonnes=(int)Math.Min(c.FuelCapacity-c.Fuel,Available(c)/price);
        return tonnes<=0?null:new(Clip(source.Name)??"",source.DistanceLy,good.Median,bps,price,tonnes,
            (int)NativeCarrierOrderRules.LegSeconds(source.DistanceLy,TankerRangeLy));
    }

    // Called after regular cargo transfers, upkeep and billing. Never debit a pilot or spend the maintenance reserve.
    internal void RequestLocalTritium(AccountState account)
    {
        if(OrderCarrier(account) is not {} c||!NativeContentBuild.LawAndDisorder(account))return;
        if(c.Orders is {FuelDeclinedAt:>0} orders&&orders.FuelDeclinedAt!=c.SystemAddress)orders.FuelDeclinedAt=0;
        if(!BelowAutofill(c.Fuel,c.FuelCapacity)||StoredTritium(c)>0||c.Orders?.ClockUnix>clock())return;
        if(FuelOffer(account,automatic:true) is {} offer)OrderPlace(account,c,TankerDraft(offer));
    }

    internal static OrderDraft TankerDraft(CacsFuelOffer offer)=>new(
        new((uint)TritiumCommodityId,"Tritium","Tritium","Chemicals",false),offer.Tonnes,0,offer.BasePrice,1,offer.UnitPrice,offer.Total,
        [new(){Pad="L",Station="C.A.C.S.",SystemName=offer.Source,DistanceLy=offer.DistanceLy,Price=offer.BasePrice}],FuelDelivery:true);

    private static void DispatchTanker(NativeOwnedCarrier carrier,NativeCarrierOrder order,long now)
    {
        order.FuelDelivery=true;
        order.Status="delivering";
        order.Contractor=new(){Name="C.A.C.S.",Class="tanker",Ship="Tanker",Ships=1,PerTrip=order.Tonnes,RangeLy=TankerRangeLy,Pad="L"};
        order.InFlight=order.Tonnes;
        order.LegSystem=carrier.SystemAddress;
        order.LegSeconds=NativeCarrierOrderRules.LegSeconds(order.Sources[0].DistanceLy,TankerRangeLy);
        order.RoundTripSeconds=2*order.LegSeconds;
        order.DueUnix=now+order.LegSeconds;
        carrier.Orders!.FuelDeclinedAt=0;
    }

    // Direct depot delivery is not subject to the 50 ly ordinary freight pause or hold space.
    // Payment uses the normal order pipeline. A changed berth, lockdown or a donation cannot create fuel or a double charge.
    private static long? StepTanker(NativeOwnedCarrier c,NativeCarrierOrders orders,long until)
    {
        if(orders.Items.FirstOrDefault(o=>o.FuelDelivery&&o.Status=="delivering") is not {} tanker)return null;
        var lockAt=c.Jump is {} jump?jump.DepartureUnix-LockdownLeadSeconds:long.MaxValue;
        bool moved=c.SystemAddress!=tanker.LegSystem||c.ArrivalUnix>tanker.PlacedUnix;
        bool blocked=lockAt<=until&&lockAt<=tanker.DueUnix;
        if(!moved&&!blocked&&until<tanker.DueUnix&&c.Fuel<c.FuelCapacity)return null;
        var at=Math.Max(tanker.PlacedUnix,Math.Min(until,tanker.DueUnix));
        int amount=moved||blocked?0:Math.Min(tanker.InFlight,c.FuelCapacity-c.Fuel);
        tanker.ClosedUnix=at;tanker.DueUnix=0;tanker.InFlight=0;
        if(amount<=0)
        {
            tanker.Status="cancelled";Event(tanker,at,"cancelled");
            return null;
        }
        c.Fuel+=amount;tanker.Delivered=amount;tanker.TripsDone=1;tanker.Status="done";
        tanker.Unbilled=[new(){Utc=at,Tonnes=amount}];
        Event(tanker,at,"depot",q:amount);
        return at;
    }
}
