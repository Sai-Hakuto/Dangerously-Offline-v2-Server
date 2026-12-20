using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Tuning of the simulated NPC trade (<see cref="NativeCarrierNpcTrade"/>). POLICY: on by default (owner request); the launcher test opt-in
/// <see cref="Variable"/> turns it off ("0", "off", "false"), back to the defaults ("1", "on", "true") or tunes it ("buy=75,sell=125,visitors=4",
/// any subset, ',' or ';' separated): the percent of the median the department pays a visitor (1..99) and asks from one (101..1000), and the
/// mean visitors per hour and department (0..20).
/// </summary>
/// <para>The same opt-in tunes the simulated service revenue (<see cref="CarrierVisitorEconomy"/>): "services=N" service visitors per real day and
/// "vouchers=N" Redemption Office visitors per real day, both at the median populated system with full docking access (0..5000 and 0..500;
/// defaults <see cref="DefaultServiceVisitors"/> and <see cref="DefaultVoucherVisitors"/>, calibrated in CARRIER-VENDOR.md). "0"/"off" turns the
/// whole simulation off.</para>
internal sealed record NativeCarrierNpcTradeOptions(bool Enabled=true,int BuyPercent=75,int SellPercent=125,int Visitors=4,
    int ServiceVisitors=NativeCarrierNpcTradeOptions.DefaultServiceVisitors,int VoucherVisitors=NativeCarrierNpcTradeOptions.DefaultVoucherVisitors)
{
    /// <summary>POLICY calibration (CARRIER-VENDOR.md, "Calibration"): service visitors and voucher holders per real day at the median population.</summary>
    internal const int DefaultServiceVisitors=480,DefaultVoucherVisitors=35;
    internal const string Variable="EDO_CARRIER_NPC_TRADE";
    internal static NativeCarrierNpcTradeOptions Default{get;}=new();
    internal static NativeCarrierNpcTradeOptions Off{get;}=new(Enabled:false);
    internal bool Valid=>BuyPercent is >=1 and <=99&&SellPercent is >=101 and <=1000&&Visitors is >=0 and <=20
        &&ServiceVisitors is >=0 and <=5000&&VoucherVisitors is >=0 and <=500;

    /// <summary>The options of <see cref="Variable"/> (read through <paramref name="variable"/>, default the process environment); an invalid value keeps the defaults (warning logged).</summary>
    internal static NativeCarrierNpcTradeOptions FromEnvironment(Func<string,string?>? variable=null)
    {
        var text=(variable??Environment.GetEnvironmentVariable)(Variable);
        if(Parse(text) is {} options)return options;
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.npc.trade.options","Invalid carrier NPC trade options; the defaults apply.",
            new Dictionary<string,string?>{["value"]=text});
        return Default;
    }

    /// <summary>Null/empty = the defaults; null when <paramref name="text"/> is invalid.</summary>
    internal static NativeCarrierNpcTradeOptions? Parse(string? text)
    {
        var value=text?.Trim().ToLowerInvariant();
        if(string.IsNullOrEmpty(value)||value is "1" or "on" or "true")return Default;
        if(value is "0" or "off" or "false")return Off;
        var options=Default;
        foreach(var part in value.Split([',',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var pair=part.Split('=',2,StringSplitOptions.TrimEntries);
            if(pair.Length!=2||!int.TryParse(pair[1],NumberStyles.None,CultureInfo.InvariantCulture,out var number))return null;
            options=pair[0] switch
            {
                "buy"=>options with{BuyPercent=number},"sell"=>options with{SellPercent=number},"visitors"=>options with{Visitors=number},
                "services"=>options with{ServiceVisitors=number},"vouchers"=>options with{VoucherVisitors=number},_=>null
            };
            if(options is null)return null;
        }
        return options.Valid?options:null;
    }
}

/// <summary>
/// What the NPC simulation needs to know about the carrier's current system (economy pack): its population (null = unknown, neutral) and whether a
/// station of the system offers refuel, repair or rearm (the local alternative price of <see cref="CarrierVisitorEconomy.Demand(int,bool)"/>).
/// </summary>
internal sealed record CarrierSystemContext(long? Population,bool RefuelAlternative,bool RepairAlternative,bool RearmAlternative)
{
    /// <summary>No pack data: neutral population, every alternative assumed (elastic, the conservative side for the owner).</summary>
    internal static CarrierSystemContext Unknown{get;}=new(null,true,true,true);
    internal bool Alternative(CarrierVisitorService service)=>service switch
        {CarrierVisitorService.Refuel=>RefuelAlternative,CarrierVisitorService.Repair=>RepairAlternative,_=>RearmAlternative};
}

/// <summary>
/// POLICY mod (owner request, 2026-11-01; not official behaviour): simulated visitors trade with the owned carrier's concourse bar and Secure
/// Warehouse, so neither department runs at a loss. They sell goods to a department at <see cref="NativeCarrierNpcTradeOptions.BuyPercent"/> of
/// the median price (paid from the carrier bank) and buy its stock at <see cref="NativeCarrierNpcTradeOptions.SellPercent"/> (paid into it).
/// Design, numbers and the served documents: CARRIER-VENDOR.md, section "Simulated NPC trade" (testing_tools/living-world/backend).
/// <para>Lazy and deterministic like the jump pre-pass (<see cref="NativeCarrierManagement.Advance"/>): <see cref="Tick"/> runs at the top of
/// every dispatch inside the store transaction and simulates the whole hours elapsed since <see cref="NativeOwnedCarrier.NpcTradePeriod"/>
/// (at most <see cref="MaximumCatchUp"/>), each from a splitmix64 stream seeded by (carrier id, period, department). A dispatch that throws
/// commits nothing, so the next one replays the same periods from the same state with the same result.</para>
/// <para>EVIDENCE for the medians only: the bar's are the captured station bartender's credits_sell_baseprice
/// (<see cref="NativeOnFootVendorServices.BartenderRows"/>), the warehouse's the galactic averages (cost_mean) of the bundled commodity
/// catalogue (<see cref="EconomyReference.BundledNative"/>). Everything else here is POLICY.</para>
/// </summary>
internal static class NativeCarrierNpcTrade
{
    internal const long PeriodSeconds=3600;
    /// <summary>
    /// POLICY: catch-up cap, the 30 days of the inactivity rule (<see cref="NativeCarrierActivity"/>: an absence simulates up to 30 days, owner
    /// 2026-11-08; was 168 = 7 days); older elapsed periods are dropped.
    /// </summary>
    internal const int MaximumCatchUp=(int)(NativeCarrierActivity.SuspendAfterSeconds/PeriodSeconds);
    /// <summary>POLICY: soft stock ceilings (the department stops buying from visitors there); the buy chance of a visitor rises with the fill.</summary>
    internal const int BarCeiling=200,WarehouseCeiling=500;
    internal const string BarRole="bartender",WarehouseRole="blackmarket";

    /// <summary>A tradable good: id, median price, the most units one visitor trades, and its selling-visitor weight.</summary>
    internal sealed record Good(uint Id,long Median,int MaxUnits,int Weight);

    /// <summary>
    /// The bar's goods by category with the category's share (percent) of selling visitors. POLICY: goods (Item) 30, assets (Component: chemicals,
    /// circuits, tech) 45, data 25; at most 3 / 10 / 5 units per visitor; weight 1,000,000 / median (cheap goods are common).
    /// </summary>
    private static readonly (int Share,Good[] Goods)[] BarCategories=
    [
        (30,BarGoods("Item",3)),(45,BarGoods("Component",10)),(25,BarGoods("Data",5)),
    ];
    private static Good[] BarGoods(string category,int maxUnits)=>NativeOnFootVendorServices.BartenderRows.Where(row=>row.Category==category&&row.Sell>0)
        .OrderBy(row=>row.Id).Select(row=>new Good(row.Id,row.Sell,maxUnits,(int)Math.Max(1,1_000_000/row.Sell))).ToArray();
    private static readonly Dictionary<ulong,Good> BarById=BarCategories.SelectMany(category=>category.Goods).ToDictionary(good=>(ulong)good.Id);

    private static readonly string[] ExcludedCategories=["Salvage","PowerPlay","NonMarketable","Waste"];
    private static readonly string[] ContrabandCategories=["Narcotics","Weapons","Slaves"];
    private static bool Restricted(string category)=>ContrabandCategories.Contains(category.Trim(),StringComparer.OrdinalIgnoreCase);
    internal static bool SecureGood(uint id)=>EconomyReference.BundledNative.TryGetValue(id,out var info)&&Restricted(info.Category);
    /// <summary>
    /// The warehouse's goods. POLICY: bundled catalogue commodities with a galactic average, made anywhere (no rares), outside Salvage, PowerPlay,
    /// NonMarketable and Waste; contraband categories weigh 4, the rest 1; at most 8 t per visitor.
    /// </summary>
    internal static IReadOnlyList<Good> WarehouseGoods(IReadOnlyDictionary<uint,NativeCommodityInfo> catalogue)=>catalogue.Values
        .Where(info=>info.CreatedAnywhere&&info.MeanPrice is >0&&!ExcludedCategories.Contains(info.Category.Trim(),StringComparer.OrdinalIgnoreCase))
        .OrderBy(info=>info.Id)
        .Select(info=>new Good(info.Id,info.MeanPrice!.Value,8,Restricted(info.Category)?4:1)).ToArray();
    private static readonly Lazy<Catalogue> BundledWarehouse=new(()=>new(WarehouseGoods(EconomyReference.BundledNative)));
    /// <summary>The warehouse goods in id order and by id.</summary>
    private sealed class Catalogue(IReadOnlyList<Good> goods)
    {
        internal IReadOnlyList<Good> Goods{get;}=goods;
        internal Dictionary<ulong,Good> ById{get;}=goods.ToDictionary(good=>(ulong)good.Id);
    }

    /// <summary>The warehouse goods the simulation trades (the bundled catalogue's, <see cref="WarehouseGoods"/>), in id order.</summary>
    internal static IReadOnlyList<Good> WarehouseCatalogue=>BundledWarehouse.Value.Goods;
    /// <summary>The warehouse good <paramref name="id"/> of <see cref="WarehouseCatalogue"/>, else null.</summary>
    internal static Good? WarehouseGood(ulong id)=>BundledWarehouse.Value.ById.GetValueOrDefault(id);
    /// <summary>
    /// Tonnes of <paramref name="id"/> the Secure Warehouse takes now at <paramref name="price"/> per tonne: the rule a selling visitor meets in
    /// <see cref="Buy"/> (soft ceiling <see cref="WarehouseCeiling"/>, the orderable free space, what the available balance pays, and no new row
    /// past <see cref="NativeCarrierStock.MaximumRows"/>). 0 while the warehouse service is not installed and running.
    /// </summary>
    internal static long WarehouseRoom(NativeOwnedCarrier carrier,ulong id,long price)
    {
        if(carrier.Crew?.GetValueOrDefault(WarehouseRole) is not {Enabled:true}||price<=0)return 0;
        var stock=carrier.WarehouseStock??[];
        if(stock.Count>=NativeCarrierStock.MaximumRows&&Stocked(carrier,false,id)==0)return 0;
        var held=stock.Sum(row=>(long)row.Quantity);
        return Math.Max(0,Math.Min(WarehouseCeiling-held,Math.Min(NativeCarrierManagement.OrderableSpace(carrier),Math.Max(0,NativeCarrierManagement.Available(carrier))/price)));
    }
    /// <summary>Adds <paramref name="delta"/> tonnes of <paramref name="id"/> to the Secure Warehouse stock (<see cref="Store"/>: id order, emptied rows removed).</summary>
    internal static void StoreWarehouse(NativeOwnedCarrier carrier,ulong id,int delta)=>Store(carrier,false,id,delta);

    /// <summary>A department's price for <paramref name="percent"/> of <paramref name="median"/>: integer, half up, at least 1.</summary>
    internal static long Price(long median,int percent)=>Math.Max(1,(median*percent+50)/100);
    /// <summary>The bar median of a microresource (station bartender credits_sell_baseprice), else null.</summary>
    internal static long? BarMedian(ulong id)=>BarById.TryGetValue(id,out var good)?good.Median:null;

    /// <summary>One department's tally of a tick.</summary>
    internal sealed class Tally
    {
        public int Visitors,Bought,Sold,Refused;
        public long Paid,Received;
        internal void Add(Tally other){Visitors+=other.Visitors;Bought+=other.Bought;Sold+=other.Sold;Refused+=other.Refused;Paid+=other.Paid;Received+=other.Received;}
    }
    /// <summary>A tick's outcome: simulated and dropped periods, both department tallies, the services and Redemption Office (<see cref="CarrierVisitorEconomy"/>).</summary>
    internal sealed record Result(long Periods,long Dropped,Tally Bar,Tally Warehouse,CarrierVisitorEconomy.Tally Services)
    {
        internal Result(long periods,long dropped,Tally bar,Tally warehouse):this(periods,dropped,bar,warehouse,new()){}
        internal long Net=>Bar.Received+Warehouse.Received-Bar.Paid-Warehouse.Paid+Services.Income;
        /// <summary>Elapsed periods after the inactivity horizon: skipped, not simulated (<see cref="NativeCarrierActivity"/>).</summary>
        internal long Suspended{get;init;}
    }

    /// <summary>
    /// Simulates the periods elapsed since the carrier's last one up to <paramref name="now"/> and moves its clock; null when no period elapsed
    /// (or on the first sight of the carrier, which only starts the clock). With <paramref name="options"/> disabled the clock moves and nothing trades.
    /// </summary>
    /// <param name="warehouse">The warehouse goods (<see cref="WarehouseGoods"/>); null = the bundled catalogue's.</param>
    /// <param name="system">The carrier's current system (population, local alternatives); null = <see cref="CarrierSystemContext.Unknown"/>. Every
    /// catch-up period uses it (POLICY: a jump inside the catch-up window is not replayed system by system).</param>
    /// <param name="horizon">The inactivity horizon (<see cref="NativeCarrierActivity.SimulationHorizon"/>; null = <paramref name="now"/>): periods
    /// after its period are skipped (<see cref="Result.Suspended"/>) and the clock still moves to now.</param>
    /// <remarks>Wallet (<see cref="NativeCarrierWallet"/>): one row per (period, category) with a non-zero amount, timestamped at the period start,
    /// committed after the last period (a throwing tick writes none).</remarks>
    internal static Result? Tick(NativeOwnedCarrier carrier,long now,NativeCarrierNpcTradeOptions options,IReadOnlyList<Good>? warehouse=null,CarrierSystemContext? system=null,
        long? horizon=null,bool splitMarkets=false)
    {
        var current=Math.Max(0,now)/PeriodSeconds;
        if(carrier.NpcTradePeriod<=0){carrier.NpcTradePeriod=current;return null;}
        if(current<=carrier.NpcTradePeriod)return null;   // same hour, or a clock that went back: nothing until it passes the stored period
        // The last period the inactivity rule lets run; the ones after it are skipped (the clock moves past them below).
        var last=horizon is {} limit&&limit<now?Math.Max(carrier.NpcTradePeriod,Math.Max(0,limit)/PeriodSeconds):current;
        var first=carrier.NpcTradePeriod+1;long dropped=0;
        if(last-first+1>MaximumCatchUp){dropped=last-first+1-MaximumCatchUp;first=last-MaximumCatchUp+1;}
        var result=new Result(Math.Max(0,last-first+1),dropped,new(),new()){Suspended=current-last};
        if(options.Enabled&&options.Valid&&last>=first)
        {
            var goods=warehouse is null?BundledWarehouse.Value:new Catalogue(warehouse);
            system??=CarrierSystemContext.Unknown;
            var factor=CarrierVisitorEconomy.PopulationFactor(system.Population);
            var journal=new NativeCarrierWallet.Journal(carrier,simulated:true);
            for(var period=first;period<=last;period++)
            {
                // Edge case (spec 3): nobody docks while the carrier is locked down or jumping.
                if(InTransit(carrier,period))continue;
                Tally bar=new(),store=new();
                Department(carrier,period,0,options,bar,goods,journal,factor);
                Department(carrier,period,1,options,store,goods,journal,factor,splitMarkets);
                var services=CarrierVisitorEconomy.Hour(Input(carrier,system),period,options.ServiceVisitors,options.VoucherVisitors);
                Book(journal,services);
                journal.Close(period*PeriodSeconds);
                result.Bar.Add(bar);result.Warehouse.Add(store);result.Services.Add(services);
            }
            journal.Commit(now);
        }
        carrier.NpcTradePeriod=current;
        return result;
    }

    /// <summary>The services' carrier income of one period: margin + tax as "svc", the Redemption Office cut as "red", with their counts.</summary>
    private static void Book(NativeCarrierWallet.Journal journal,CarrierVisitorEconomy.Tally services)
    {
        var income=checked(services.Margin+services.Tax);
        if(income!=0)
        {
            journal.Move(NativeCarrierWallet.Services,income);
            journal.Count(NativeCarrierWallet.Services,"v",services.Visitors);journal.Count(NativeCarrierWallet.Services,"n",services.Purchases);
            journal.Count(NativeCarrierWallet.Services,"tax",services.Tax);
        }
        if(services.Cut!=0)
        {
            journal.Move(NativeCarrierWallet.Redemption,services.Cut);
            journal.Count(NativeCarrierWallet.Redemption,"n",services.Redeemed);journal.Count(NativeCarrierWallet.Redemption,"val",services.VoucherValue);
        }
    }

    /// <summary>
    /// The visitor-economy input of the owned carrier (the adapter; <see cref="CarrierVisitorEconomy"/> itself knows no owner): refuel, repair and rearm
    /// as installed / running with their owner/taxrate rates, the Redemption Office, the docking access and the system's population and alternatives.
    /// </summary>
    internal static CarrierEconomyInput Input(NativeOwnedCarrier carrier,CarrierSystemContext system)
    {
        var services=new Dictionary<CarrierVisitorService,CarrierServiceOffer>();
        foreach(var (service,role) in ServiceRoles)
            if(carrier.Crew?.GetValueOrDefault(role) is {} member)
                services[service]=new(member.Enabled,carrier.TaxRates?.GetValueOrDefault(role)??0,system.Alternative(service));
        return new(carrier.Id,system.Population,carrier.DockingAccess,services,carrier.Crew?.GetValueOrDefault(RedemptionRole) is {Enabled:true});
    }
    internal const string RedemptionRole="voucherredemption";
    internal static readonly (CarrierVisitorService Service,string Role)[] ServiceRoles=
        [(CarrierVisitorService.Refuel,"refuel"),(CarrierVisitorService.Repair,"repair"),(CarrierVisitorService.Rearm,"rearm")];
    /// <summary>
    /// POLICY: a period overlapping the scheduled jump's pad lockdown through its end (departure - <see cref="NativeCarrierManagement.LockdownLeadSeconds"/>
    /// .. departure + <see cref="NativeCarrierManagement.JumpSeconds"/>) has no visitors. A jump already executed (<see cref="NativeCarrierManagement.Advance"/>
    /// runs first) is not replayed.
    /// </summary>
    internal static bool InTransit(NativeOwnedCarrier carrier,long period)
        =>carrier.Jump is {} jump&&jump.DepartureUnix-NativeCarrierManagement.LockdownLeadSeconds<(period+1)*PeriodSeconds
            &&jump.DepartureUnix+NativeCarrierManagement.JumpSeconds>=period*PeriodSeconds;

    /// <summary>
    /// One period of one department (0 = bar, 1 = warehouse): its visitors, each buying from the stock or selling to it. Visitors scale with the
    /// population factor f (<see cref="CarrierVisitorEconomy.PopulationFactor"/>): 2 x visitors x ceil(f) draws of 50 % x access x f / ceil(f), which are
    /// the former draws exactly at f = 1 (unknown population). Outcomes can still differ from before: periods inside a jump window are skipped
    /// (<see cref="InTransit"/>), and the service income booked each period can lift a bank-capped purchase.
    /// </summary>
    private static void Department(NativeOwnedCarrier carrier,long period,int department,NativeCarrierNpcTradeOptions options,Tally tally,Catalogue warehouse,
        NativeCarrierWallet.Journal journal,double factor=1,bool splitMarkets=false)
    {
        var bar=department==0;
        if(carrier.Crew?.GetValueOrDefault(bar?BarRole:WarehouseRole) is not {Enabled:true})return;
        var access=CarrierVisitorEconomy.AccessPercent(carrier.DockingAccess);
        if(!bar&&!carrier.AllowNotorious)access/=2;
        if(access==0||options.Visitors==0)return;
        var random=new CarrierSplitMix(CarrierSplitMix.Seed(carrier.Id,period,department));
        var multiple=Math.Max(1,(int)Math.Ceiling(factor));
        var threshold=(long)Math.Round(50*access*factor/multiple);
        var visitors=0;
        for(var slot=0;slot<2*options.Visitors*multiple;slot++)if(random.Below(10_000)<threshold)visitors++;
        for(var visitor=0;visitor<visitors;visitor++)
        {
            tally.Visitors++;
            var stock=(bar?carrier.BartenderStock:carrier.WarehouseStock)??[];
            var held=stock.Sum(row=>(long)row.Quantity);
            var ceiling=bar?BarCeiling:WarehouseCeiling;
            var fill=Math.Min(1000,held*1000/ceiling);
            if(random.Below(1000)<250+600*fill/1000)Sell(carrier,bar,stock,options,tally,bar?BarById:warehouse.ById,journal,ref random,splitMarkets);
            else Buy(carrier,bar,held,ceiling,options,tally,warehouse,journal,ref random,splitMarkets);
        }
    }

    /// <summary>A visitor buys from the department's stock (an item weighted by its units; the bar keeps items the owner has a purchase order for).</summary>
    private static void Sell(NativeOwnedCarrier carrier,bool bar,List<NativeCarrierStock> stock,NativeCarrierNpcTradeOptions options,Tally tally,
        IReadOnlyDictionary<ulong,Good> catalogue,NativeCarrierWallet.Journal journal,ref CarrierSplitMix random,bool splitMarkets)
    {
        var ordered=bar?carrier.BartenderOrders?.Select(order=>order.MicroresourceId).ToHashSet():null;
        var offered=stock.Where(row=>ordered?.Contains(row.Id)!=true&&catalogue.ContainsKey(row.Id)).ToList();
        var units=offered.Sum(row=>(long)row.Quantity);
        if(units==0)return;
        var pick=random.Below(units);
        var chosen=offered[^1];
        foreach(var row in offered){if(pick<row.Quantity){chosen=row;break;}pick-=row.Quantity;}
        var good=catalogue[chosen.Id];
        var quantity=1+(int)random.Below(Math.Min(good.MaxUnits,chosen.Quantity));
        var amount=checked(Price(good.Median,options.SellPercent)*quantity);
        if(carrier.Balance>long.MaxValue-amount){tally.Refused++;return;}
        var code=bar?NativeCarrierWallet.BarSales:splitMarkets&&!SecureGood(good.Id)?NativeCarrierWallet.MarketSales:NativeCarrierWallet.WarehouseSales;
        journal.Move(code,amount);journal.Count(code,"n",quantity);tally.Received+=amount;tally.Sold+=quantity;
        Store(carrier,bar,chosen.Id,-quantity);
    }

    /// <summary>A visitor sells to the department: a good of its catalogue, cut to the free space and to what the available balance pays.</summary>
    private static void Buy(NativeOwnedCarrier carrier,bool bar,long held,int ceiling,NativeCarrierNpcTradeOptions options,Tally tally,Catalogue warehouse,
        NativeCarrierWallet.Journal journal,ref CarrierSplitMix random,bool splitMarkets)
    {
        IReadOnlyList<Good> goods=warehouse.Goods;
        if(bar)
        {
            var share=random.Below(100);
            goods=BarCategories[^1].Goods;
            foreach(var (categoryShare,categoryGoods) in BarCategories){if(share<categoryShare){goods=categoryGoods;break;}share-=categoryShare;}
            // An item the owner has a purchase order for is never sold to visitors (Sell), so it is never bought from them either: it would only pile up.
            if(carrier.BartenderOrders is {Count:>0} orders)
            {
                var ordered=orders.Select(order=>order.MicroresourceId).ToHashSet();
                goods=goods.Where(good=>!ordered.Contains(good.Id)).ToArray();
            }
        }
        if(goods.Count==0){tally.Refused++;return;}
        var total=goods.Sum(good=>(long)good.Weight);
        var pick=random.Below(total);
        var chosen=goods[^1];
        foreach(var good in goods){if(pick<good.Weight){chosen=good;break;}pick-=good.Weight;}
        long quantity=1+random.Below(chosen.MaxUnits);
        var free=bar?Math.Min(ceiling-held,NativeCarrierManagement.MicroresourceCapacity-held-NativeCarrierManagement.BartenderReserved(carrier))
            :Math.Min(ceiling-held,NativeCarrierManagement.OrderableSpace(carrier));
        var price=Price(chosen.Median,options.BuyPercent);
        quantity=Math.Min(quantity,Math.Min(free,Math.Max(0,NativeCarrierManagement.Available(carrier))/price));
        if(quantity<=0||(bar?carrier.BartenderStock:carrier.WarehouseStock)?.Count>=NativeCarrierStock.MaximumRows&&Stocked(carrier,bar,chosen.Id)==0)
        {tally.Refused++;return;}
        var amount=price*quantity;
        var code=bar?NativeCarrierWallet.BarPurchases:splitMarkets&&!SecureGood(chosen.Id)?NativeCarrierWallet.MarketPurchases:NativeCarrierWallet.WarehousePurchases;
        journal.Move(code,-amount);journal.Count(code,"n",quantity);tally.Paid+=amount;tally.Bought+=(int)quantity;
        Store(carrier,bar,chosen.Id,(int)quantity);
    }

    private static int Stocked(NativeOwnedCarrier carrier,bool bar,ulong id)=>((bar?carrier.BartenderStock:carrier.WarehouseStock)??[]).FirstOrDefault(row=>row.Id==id)?.Quantity??0;

    /// <summary>Adds <paramref name="delta"/> units of <paramref name="id"/> to a department's stock (rows kept in id order; an emptied row and an empty list are removed).</summary>
    private static void Store(NativeOwnedCarrier carrier,bool bar,ulong id,int delta)
    {
        var rows=(bar?carrier.BartenderStock:carrier.WarehouseStock)??[];
        var index=rows.FindIndex(row=>row.Id>=id);
        if(index>=0&&rows[index].Id==id)
        {
            rows[index].Quantity+=delta;
            if(rows[index].Quantity<=0)rows.RemoveAt(index);
        }
        else if(delta>0)rows.Insert(index<0?rows.Count:index,new(){Id=id,Quantity=delta});
        if(bar)carrier.BartenderStock=rows.Count==0?null:rows;else carrier.WarehouseStock=rows.Count==0?null:rows;
    }
}
