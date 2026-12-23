namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Local 4.5 policy for contraband supply and demand (docs/v2/BLACK-MARKETS.md; owner 2026-12-23). Criminal systems are the source: their black
/// markets carry the whole smuggler catalogue in bulk near the mean price, plus a few rare lots. Lawful systems are the sink: few goods, small
/// lots that security often intercepts, and high bids, highest in High Security.
/// <para>Everything is a pure function of market, good and time, read at the start of the market's re-price window, so a list and the trade after it
/// agree and the world moves while the server is off. Only the commander's own trades are stored (<see cref="MarketDeltaState"/>).</para>
/// </summary>
internal sealed class ContrabandFlow
{
    private const int Unrestricted=4,RareLines=4;
    private const double HourMs=3_600_000,EpochHours=72,DemandKnotHours=96;
    // POLICY coefficients.
    private const double HubLotValue=3_000_000,HubFloor=0.35,HubBid=0.8,HubAsk=1.22,HouseAsk=1.12,HubScarcity=0.3,HouseVolume=1.6,RareAsk=1.8;
    private readonly EconomyMarket market;
    private readonly MarketDeltaState? state;
    private readonly EconomyReference reference;
    private readonly EconomyModelOptions options;
    private readonly IReadOnlyList<string> states;
    private readonly double slowdown,factor;
    private readonly long now,clock;
    private readonly bool hub;
    private readonly int lots;
    private readonly BlackMarketLaw law;
    private readonly Lazy<HashSet<uint>> lines,rares,house;

    /// <param name="factor">The event director's black-market multiplier (a crackdown is above 1: dearer and scarcer).</param>
    public ContrabandFlow(SystemEconomy system,EconomyMarket market,MarketDeltaState? state,long now,EconomyReference reference,EconomyModelOptions options,
        IReadOnlyList<string> states,double slowdown,double factor)
    {
        this.market=market;this.state=state;this.now=now;this.reference=reference;this.options=options;this.states=states;
        this.slowdown=slowdown;this.factor=Math.Max(0.1,factor);
        clock=Window(now);hub=EconomyTrade.CriminalSystem(system);law=new(market,system,reference);
        lots=hub?Unrestricted:DailyDigestDocument.SecurityLevel(system.Security) switch
        {
            DailyDigestDocument.HighSecurity=>1,
            DailyDigestDocument.MediumSecurity=>2,
            _=>3
        };
        lines=new(PickLines);rares=new(PickRares);house=new(PickHouse);
    }

    private long Window(long at)=>MarketModel.WindowStart(at,market.MarketId,options)??at;
    /// <summary>A stable draw in [0,1) for this market, a good, a purpose and a period number.</summary>
    private double Roll(uint id,ulong purpose,long period=0)=>
        (MarketModel.Mix(MarketModel.Mix(market.MarketId^((ulong)id<<32)^purpose)^unchecked((ulong)period))>>11)/(double)(1UL<<53);
    private long Epoch(long at)=>(long)Math.Floor(at/(EpochHours*HourMs)+Roll(0,0xE90C));

    // What a station deals in follows its economy: the weighted draw keeps the smallest -ln(roll)/weight.
    private double Rank(uint id,ulong purpose,long period=0)=>-Math.Log(1-Roll(id,purpose,period))/Weight(id);
    private double Weight(uint id)
    {
        var category=MarketModel.NormalizeCategory(reference.Category(id));
        return StarsystemDocumentBuilder.Code(market.PrimaryEconomy) switch
        {
            "military" or "industrial" or "refinery" or "extraction"=>category=="weapons"?3:1,
            "agriculture" or "agri" or "terraforming" or "tourism" or "service"=>category=="legaldrugs"?3:1,
            "hightech"=>category is "medicines" or "chemicals"?3:1,
            _=>1,
        };
    }
    private HashSet<uint> PickLines()
    {
        var goods=reference.SmugglerGoods.Where(law.Offers).ToArray();
        var steady=goods.OrderBy(id=>Rank(id,0x57EAD)).ThenBy(id=>id).Take(lots-1).ToHashSet();
        // One slot changes every epoch, so even a High Security station has something new now and then.
        foreach(var guest in goods.Where(id=>!steady.Contains(id)).OrderBy(id=>Rank(id,0x60E57,Epoch(clock))).ThenBy(id=>id).Take(1).ToArray())steady.Add(guest);
        return steady;
    }
    private HashSet<uint> PickRares()=>reference.RareContraband.Where(law.IsIllegal).OrderBy(id=>Roll(id,0x4A4E,Epoch(clock))).ThenBy(id=>id).Take(RareLines).ToHashSet();
    private HashSet<uint> PickHouse()=>reference.SmugglerGoods.Where(law.Offers).OrderBy(id=>Rank(id,0x4005E)).ThenBy(id=>id).Take(3).ToHashSet();

    /// <summary>Whether the station deals in the good at present (its lot may still be sold out or intercepted).</summary>
    public bool Carries(uint id)=>law.Offers(id)?hub||lines.Value.Contains(id):hub&&rares.Value.Contains(id);

    /// <summary>A normal full lot in tonnes, the base of the stock bracket and of the scarcity price.</summary>
    public long Nominal(uint id)
    {
        var scale=options.BlackMarketStock/25.0;
        if(!law.Offers(id))return (long)Math.Round((4+Math.Floor(Roll(id,0x512E)*12))*scale);
        if(!hub)return lots*options.BlackMarketStock;
        var size=Math.Clamp(HubLotValue/Math.Max(1,reference.MeanPrice(id)),100,800)*(MarketModel.OpportunisticBuyerTypes.Contains(market.Type.Trim(),StringComparer.OrdinalIgnoreCase)?1:0.5);
        return (long)Math.Round(size*(house.Value.Contains(id)?HouseVolume:1)*scale);
    }

    // The delivery a time belongs to and how far it has run (0 fresh .. 1 the next lot is due).
    private (long Number,double Age) Lot(uint id,long at)
    {
        var rare=!law.Offers(id);
        var period=(rare?EpochHours:24+Math.Floor(Roll(id,0x9E410D)*49))*HourMs;
        var position=Window(at)/period+(rare?Roll(0,0xE90C):Roll(id,0x9A5E));
        var number=Math.Floor(position);
        return ((long)number,position-number);
    }
    /// <summary>What has arrived and is not yet bought by the locals.</summary>
    public long Supply(uint id)
    {
        if(!Carries(id))return 0;
        var (number,age)=Lot(id,clock);
        if(!law.Offers(id))return Math.Max(Math.Min(1,Nominal(id)),(long)Math.Round(Nominal(id)*(1-0.7*age)/Math.Max(1,factor)));
        var intercepted=Roll(id,0x1C7E,number)<lots switch{1=>0.4,2=>0.25,3=>0.12,_=>0.05};
        var lot=intercepted?0:0.6+0.8*Roll(id,0x517E,number);
        var left=hub?HubFloor+(1-HubFloor)*lot*(1-age):lot*Math.Max(0,1-age/0.85);
        var event_=Math.Clamp(MarketModel.StateMultipliers(states,reference.Category(id)).Supply/factor,hub?0.4:0.1,2);
        return (long)Math.Round(Nominal(id)*left*event_);
    }

    // Local consumption: stable per station and good, drifting by a quarter over days, moved by the owner's state.
    public long Capacity(uint id)
    {
        var local=128+(long)(MarketModel.Mix(market.MarketId^((ulong)id<<32))%193);
        var position=clock/(DemandKnotHours*HourMs)+Roll(id,0xD3A5);var knot=Math.Floor(position);var t=position-knot;t=t*t*(3-2*t);
        var drift=0.75+0.5*(Roll(id,0xD41F7,(long)knot)*(1-t)+Roll(id,0xD41F7,(long)knot+1)*t);
        var event_=Math.Clamp(MarketModel.StateMultipliers(states,reference.Category(id)).Demand,0.5,2.5);
        return Math.Max(1,(long)Math.Round(local*(Unrestricted+1-lots)/(double)Unrestricted*drift*event_));
    }

    /// <summary>The stored-trade key of the good's black-market side: the good itself, or a separate key while the commodity market trades it openly too.</summary>
    public uint Key(uint id)=>law.IsIllegal(id)?id:id|UnderTheCounter;
    /// <summary>Marks a stored trade as the black market's alone. Commodity ids stay far below it; readers that do not know it find no such good and let it expire.</summary>
    public const uint UnderTheCounter=0x8000_0000;

    // A purchase belongs to its lot: the next delivery starts full. Unsold demand returns linearly (S5).
    private CommodityDelta Recovered(uint id,long at)
    {
        if(state?.Commodities.TryGetValue(Key(id),out var delta)!=true)return new(0,0,at);
        var demand=MarketModel.Restock(delta!,Math.Max(at,delta!.UpdatedUnixMs),0,Capacity(id),reference.MeanPrice(id),options,slowdown).Demand;
        return new(Lot(id,delta.UpdatedUnixMs).Number==Lot(id,clock).Number?delta.Stock:0,demand,at);
    }
    /// <summary>The commander's effect as this price window quotes it: a trade shows at once, recovery once per window.</summary>
    public CommodityDelta Current(uint id)=>Recovered(id,clock);
    /// <summary>The commander's effect at this moment, the base of the next stored trade.</summary>
    public CommodityDelta Settled(uint id)=>Recovered(id,now);

    public long Stock(uint id)=>Math.Max(0,Supply(id)+Current(id).Stock);
    public long Demand(uint id)=>Math.Max(0,Capacity(id)+Current(id).Demand);

    public long Bid(uint id,long baseline,bool full=false)
    {
        var capacity=Capacity(id);
        var deviation=full?0:Current(id).Demand;
        var demand=Math.Max(0,capacity+deviation);
        // Normal sell curves only discount gluts. Derive the starting price from unmet local
        // demand per inbound tonne, with diminishing returns. Purchases cannot raise the bid.
        var shortfall=(double)(Unrestricted-lots)/Unrestricted;
        var pressure=Math.Sqrt(1+shortfall*demand/(2*lots*Math.Max(1,options.BlackMarketStock)));
        // A hub is swimming in its own goods and pays little for more of them.
        return MarketModel.SellPrice(baseline*pressure*(hub&&law.Offers(id)?HubBid:1),demand,capacity,reference.MeanPrice(id),options,
            MarketModel.GlutFactor(deviation,capacity,options));
    }

    public long Ask(uint id,long peakBid)
    {
        var mean=reference.MeanPrice(id);
        double price;
        if(!law.Offers(id))price=mean*RareAsk*factor;
        else if(hub)price=mean*factor*(house.Value.Contains(id)?HouseAsk:HubAsk)*(1+HubScarcity*(1-Math.Min(1,Stock(id)/(double)Math.Max(1,Nominal(id)))));
        // Normal wholesale volume is two lots. BuyPrice applies the common low-stock curve.
        else price=MarketModel.BuyPrice(mean*options.BlackMarketBuyPremium*Math.Sqrt(2d/lots),Stock(id),Nominal(id),mean,options);
        return Math.Max(checked(peakBid+1),(long)Math.Ceiling(price));
    }
}
