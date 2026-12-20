using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY tuning of the live mission hooks (docs/ECONOMY-LIVE.md section 5; server.json <c>online.economy.liveBoard</c>, default off). A world that
/// returns null from <see cref="INativeMissionWorld.LiveBoard"/> builds every board exactly as before (no draw, no field changes).
/// </summary>
internal sealed record NativeLiveBoardOptions
{
    internal static NativeLiveBoardOptions Default{get;}=new();
    internal LiveTradeOptions Trade{get;init;}=LiveTradeOptions.Default;
    /// <summary>The evacuation reward factor is the largest crisis factor of the giver system (<see cref="StateNeeds.Crises"/>), at most this.</summary>
    internal double EvacuationCap{get;init;}=4;
    /// <summary>A destination that lists the cargo as a pure consumer row weighs this much more than one that does not.</summary>
    internal double ListedDemandBonus{get;init;}=2;
}

/// <summary>
/// The live economy as one board build sees it (phase 2 of docs/ECONOMY-LIVE.md): the giver station's demand/supply view, the destinations'
/// views, the crisis states of the giver system. The systems come from the mission world, which serves the simulated states (BGS overlay and,
/// with liveStates, the state schedule: OfflineGameData's market view). Pure and per board: views are built on first use and cached for the board.
/// Every choice is a weighted pick driven by a draw the family already makes, so a hook never adds a draw of its own.
/// </summary>
internal sealed class NativeLiveBoard
{
    private readonly Func<ulong,SystemEconomy?> system;
    private readonly Dictionary<ulong,StationTradeView?> views=[];
    private readonly Dictionary<ulong,SystemEconomy?> systems=[];
    private readonly Dictionary<ulong,double[]> scores=[];
    private double[]? supplyWeights;
    internal NativeLiveBoardOptions Options{get;}
    internal SystemEconomy Here{get;}
    internal ulong Market{get;}
    internal NativeLiveBoard(NativeLiveBoardOptions options,Func<ulong,SystemEconomy?> system,SystemEconomy here,ulong market)
    {
        Options=options;this.system=system;Here=here;Market=market;
        systems[here.Address&FactionIdentity.SystemMask]=here;
    }
    private static EconomyReference Reference=>NativeMissionCommodities.Reference;
    private static bool Tradable(uint id)=>NativeMissionCommodities.Ordinary(id);
    /// <summary>
    /// The goods a hook may ask for or send from a station's rows: ordinary marketable goods, not salvage or powerplay, that some economy type
    /// sells (<see cref="EconomyIntensity.MaxProduce"/>; rare goods sold at one station and escape pods are left out, they cannot be bought).
    /// </summary>
    internal static bool MarketGood(uint id)=>Tradable(id)&&Reference.Category(id).Trim() is not("Salvage" or "PowerPlay" or "NonMarketable")
        &&EconomyIntensity.Bundled.MaxProduce(id)>=EconomyIntensity.ProducedThreshold;

    private SystemEconomy? SystemOf(ulong address)
    {
        address&=FactionIdentity.SystemMask;
        if(!systems.TryGetValue(address,out var found))systems[address]=found=system(address);
        return found;
    }
    /// <summary>The view of a market of a system (null: no such market or system).</summary>
    internal StationTradeView? View(ulong systemAddress,ulong market)
    {
        if(views.TryGetValue(market,out var cached))return cached;
        var owner=SystemOf(systemAddress);
        var view=owner?.Market(market) is {} found?StationTradeView.Of(found,owner,Reference,null,Options.Trade,MarketGood):null;
        views[market]=view;
        return view;
    }
    internal StationTradeView? Giver=>View(Here.Address,Market);

    // ---------------------------------------------------------------- crises
    /// <summary>The evacuation factor of the giver system (0: no evacuation crisis), at most <see cref="NativeLiveBoardOptions.EvacuationCap"/>.</summary>
    internal double Evacuation=>Math.Min(Options.EvacuationCap,StateNeeds.Evacuation(Here));
    /// <summary>True when the giver system calls for aid (donations, rescues).</summary>
    internal bool Aid=>StateNeeds.Aid(Here);
    /// <summary>Destinations outside any evacuation crisis (refugees go to calm systems); every destination when none is calm.</summary>
    internal IReadOnlyList<NativeMissionDestination> Calm(IReadOnlyList<NativeMissionDestination> destinations)
    {
        var calm=destinations.Where(value=>StateNeeds.Evacuation(SystemOf(value.System))<=0).ToArray();
        return calm.Length>0?calm:destinations;
    }

    // ---------------------------------------------------------------- goods
    private static uint? IdOf(string symbol)=>Reference.IdForSymbol(symbol) is {} id&&Tradable(id)?id:null;
    /// <summary>Source and return (Collect): a good the giver only BUYS, weighted by its need, economy consume intensity and demand; null when the
    /// giver market has no such row (the family keeps its own list).</summary>
    internal string? Bring(uint draw)=>Giver is {Buys.Count:>0} giver&&StationTradeView.Pick(giver.Buys,giver.DemandWeight,draw) is {} good?good.Symbol:null;
    /// <summary>A good of <paramref name="list"/> weighted by the giver's need and economy consume intensity (Mining keeps its official list: EVIDENCE,
    /// official mining offers ask for goods the giver does not trade); null when no listed good has a weight.</summary>
    internal string? FromList(IReadOnlyList<string> list,uint draw)
    {
        var giver=Giver;
        var items=list.Where(symbol=>IdOf(symbol) is not null&&NativeMissionCommodities.Mean(symbol)>0).ToArray();
        if(giver is null||items.Length==0)return null;
        // Equal weights (no state need, no economy data) carry no information: the family's own uniform pick stands.
        var weights=items.Select(symbol=>giver.NeedWeight(IdOf(symbol)!.Value)).ToArray();
        return weights.Distinct().Count()<2?null:StationTradeView.Pick(items,symbol=>weights[Array.IndexOf(items,symbol)],draw);
    }
    /// <summary>Aid (Altruism): a good the giver buys whose category its states make it need, else null (the family keeps its own list).</summary>
    internal string? Relief(uint draw)=>Giver is {} giver&&giver.Buys.Where(good=>good.Need>1).ToArray() is {Length:>0} needed
        &&StationTradeView.Pick(needed,giver.DemandWeight,draw) is {} good?good.Symbol:null;

    /// <summary>
    /// Delivery towards a deficit: a destination and a cargo the giver SELLS (EVIDENCE: 50 of 50 official delivery cargoes were sold by the giver).
    /// score(d, c) = supplyWeight_giver(c) × need_d(c)^k × netNeed_d(c), netNeed = bonus × (base + consume) for a listed pure-buy row, else
    /// max(0, consume − produce), 0 when d sells c. The destination is drawn by its summed score with <paramref name="destinationDraw"/>, the cargo
    /// by its score there with <paramref name="cargoDraw"/>. Null when no pair scores (the family keeps its own table and destination rule).
    /// </summary>
    internal (NativeMissionDestination Destination,string Cargo,double Scarcity)? Delivery(IReadOnlyList<NativeMissionDestination> candidates,uint destinationDraw,uint cargoDraw)
    {
        if(Giver is not {Sells.Count:>0} giver||candidates.Count==0)return null;
        var trade=Options.Trade;
        // Net need at the destination: a listed pure-buy row counts fully (bonus × (base + consume)), an unlisted good only by how much more its
        // economy consumes than makes it, and a good the destination sells itself or a destination without a view not at all. So goods every
        // station makes (hydrogen fuel, biowaste) are no delivery cargo unless a destination lists them as a need.
        var sells=giver.Sells;
        var supply=supplyWeights??=sells.Select(giver.SupplyWeight).ToArray();
        double Score(StationTradeView? at,int index)
        {
            var good=sells[index];
            if(at is null||at.SellsGood(good.Commodity))return 0;
            var intensity=at.IntensityOf(good.Commodity);
            var demand=at.BuysGood(good.Commodity)?Options.ListedDemandBonus*(trade.BaseIntensity+intensity.Consume):Math.Max(0,intensity.Consume-intensity.Produce);
            if(demand<=0)return 0;
            var need=at.Need(good.Commodity);
            return supply[index]*(need==1?1:Math.Pow(need,trade.NeedExponent))*demand;
        }
        // One score row per destination market, cached for the board (both offers of every giver read the same rows).
        double[] Row(NativeMissionDestination d)
        {
            if(scores.TryGetValue(d.Market,out var row))return row;
            var view=View(d.System,d.Market);
            row=new double[sells.Count];
            for(var i=0;i<row.Length;i++)row[i]=Score(view,i);
            return scores[d.Market]=row;
        }
        var totals=new double[candidates.Count];
        for(var i=0;i<candidates.Count;i++)totals[i]=Row(candidates[i]).Sum();
        var indices=Enumerable.Range(0,candidates.Count).Select(i=>new Box<int>(i)).ToArray();
        if(StationTradeView.Pick(indices,box=>totals[box.Value],destinationDraw) is not {} chosen)return null;
        var destination=candidates[chosen.Value];var scored=Row(destination);
        var goods=Enumerable.Range(0,sells.Count).Select(i=>new Box<int>(i)).ToArray();
        if(StationTradeView.Pick(goods,box=>scored[box.Value],cargoDraw) is not {} cargo)return null;
        var good=sells[cargo.Value];
        return (destination,good.Symbol,View(destination.System,destination.Market)?.Scarcity(good.Commodity)??1);
    }
    /// <summary>
    /// A delivery cargo when no destination asks for anything the giver sells (<see cref="Delivery"/> null): still a good the giver SELLS, weighted
    /// by its supply weight × (1 − ubiquity), so goods every station makes are rare cargo; null when the giver sells nothing a mission may name.
    /// </summary>
    internal string? SoldCargo(uint draw)=>Giver is {Sells.Count:>0} giver
        &&StationTradeView.Pick(giver.Sells,good=>giver.SupplyWeight(good)*(1-EconomyIntensity.Bundled.Ubiquity(good.Commodity)),draw) is {} cargo?cargo.Symbol:null;
    /// <summary>The scarcity reward multiplier of a good at the giver station (Collect, Mining): 1 without a view.</summary>
    internal double GiverScarcity(string symbol)=>IdOf(symbol) is {} id&&Giver is {} giver?giver.Scarcity(id):1;
    /// <summary>The scarcity reward multiplier of a good at a destination station: 1 without a view.</summary>
    internal double DestinationScarcity(NativeMissionDestination destination,string symbol)=>
        IdOf(symbol) is {} id&&View(destination.System,destination.Market) is {} view?view.Scarcity(id):1;
    /// <summary>The scarcity multiplier an offer was priced with (1 for an offer without one), for test mode's re-pricing.</summary>
    internal static double Factor(NativeMissionOffer offer)=>offer.Scarcity>1?offer.Scarcity:1;
    /// <summary>A reward with a scarcity multiplier, in whole credits (a factor of 1 leaves the reward exactly as the family priced it).</summary>
    internal static double Scaled(double reward,double scarcity)=>scarcity>1?Math.Round(reward*scarcity,MidpointRounding.AwayFromZero):reward;
    private sealed record Box<T>(T Value);
}
