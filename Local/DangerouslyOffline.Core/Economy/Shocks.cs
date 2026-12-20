namespace DangerouslyOffline.Core.Economy;

/// <summary>What events do to one market row: multipliers on supply, demand and the two prices. <see cref="CombinedMax"/>: the bound of state × event on the row (spec 6.3).</summary>
public readonly record struct ShockFactor(double Supply,double Demand,double Buy,double Sell,double CombinedMax=12)
{
    public static ShockFactor None{get;}=new(1,1,1,1);
}

/// <summary>What the running events do to one market at one re-price window.</summary>
/// <param name="Rows">Factors of the commodities an event touches, clamped.</param>
/// <param name="BlackMarket">Multiplier on the black-market price of illegal goods.</param>
/// <param name="StateBorne">A state the director set is active here; the state table moves the rows (no commodity factor), and every row keeps the combined clamp.</param>
public sealed record MarketShock(IReadOnlyDictionary<uint,ShockFactor> Rows,double BlackMarket,bool StateBorne,double CombinedMax=12)
{
    /// <summary>The factor of a commodity (null: untouched and no state-borne event: the row is scaled exactly as without the director).</summary>
    public ShockFactor? Factor(uint commodity)=>Rows.TryGetValue(commodity,out var factor)?factor:StateBorne?ShockFactor.None with{CombinedMax=CombinedMax}:null;
}

/// <summary>The director's market term X (docs/EVENT-DIRECTOR-SPEC.md 4.1). Read inside <see cref="MarketModel"/> at the market's re-price window start, so X is constant inside one window.</summary>
public interface IShockSource
{
    /// <summary>What the events do to <paramref name="market"/> at the window starting at <paramref name="windowStartUnixMs"/> (null: nothing touches it).</summary>
    MarketShock? At(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs,EconomyReference reference);
    /// <summary>False when the route finder may price this system's rows from its estimate (the exact path decodes the whole record). True is always safe. A source that only nudges rows a little and has its own <see cref="CategoryRatio"/> answers false.</summary>
    bool Affects(ulong system,long windowStartUnixMs)=>true;
    /// <summary>For the route finder's estimate (docs/ECONOMY-ROUTES.md): the per-category factor this source puts on the market at this window, as <see cref="MarketShock.Factor"/> would for a row of that category; null when nothing touches the market. The estimate only decides which pairs get priced exactly: a listed number always comes from <see cref="At"/>.</summary>
    Func<string,MarketModel.StateEffect?>? CategoryRatio(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs)=>null;
}

/// <summary>A state an event set on a faction (spec 4.2): the state code, its faction, the event's onset and end, and the event's id.</summary>
public sealed record DirectorStateMark(string EventId,string Faction,string Code,string Label,long Onset,long End);

/// <summary>An event that reaches a system at a given strength (1 at its target; less for a region-scope neighbour).</summary>
public readonly record struct DirectorHit(DirectorEvent Event,double Strength);

/// <summary>The stored and in-memory event layers (phase 4 persisted layer, developer spawns), composed by <see cref="DirectorEventView"/> with the pure background. Every layer must be pure given its stored state.</summary>
public interface IDirectorEventLayer
{
    /// <summary>The events of <paramref name="cell"/> running at <paramref name="unix"/>.</summary>
    IEnumerable<DirectorEvent> Running(DirectorCell cell,long unix);
    /// <summary>A token that changes whenever <see cref="Running"/> may change (0: never).</summary>
    long Revision{get;}
    /// <summary>True when this layer owns the event <paramref name="id"/>, running or not: the pure background's copy is dropped (a promoted event that ended early stays ended).</summary>
    bool Holds(string id)=>false;
}

/// <summary>The merged event list (background + layers) by system. A later layer's event with the same id wins (spec 3.2: "the stored entry wins").</summary>
public sealed class DirectorEventView(DirectorBackground background,IReadOnlyList<IDirectorEventLayer> layers,Func<ulong,bool>? excluded=null)
{
    public DirectorBackground Background{get;}=background;
    public long Revision=>layers.Sum(layer=>layer.Revision);
    /// <summary>The events running at <paramref name="unix"/> in one cell, background first; deduplicated by id; excluded systems left out.</summary>
    public IReadOnlyList<DirectorEvent> Running(DirectorCell cell,long unix)
    {
        var merged=new Dictionary<string,DirectorEvent>(StringComparer.Ordinal);
        foreach(var item in Background.Running(cell,unix))if(!layers.Any(layer=>layer.Holds(item.Id)))merged[item.Id]=item;
        foreach(var layer in layers)foreach(var item in layer.Running(cell,unix))merged[item.Id]=item;
        return merged.Values.Where(item=>excluded?.Invoke(item.System)!=true).OrderBy(item=>item.Onset).ThenBy(item=>item.Id,StringComparer.Ordinal).ToArray();
    }
    /// <summary>The events reaching a system at <paramref name="unix"/>. Unknown system (not in the digest): none.</summary>
    public IReadOnlyList<DirectorHit> Hits(ulong system,long unix)
    {
        var galaxy=Background.Galaxy;
        if(galaxy.Find(system) is not {} here||excluded?.Invoke(here.Address)==true)return [];
        var spread=Background.Options.SpreadLy;var strength=Background.Options.SpreadStrength;
        var hits=new List<DirectorHit>();
        foreach(var cell in galaxy.CellsNear(here.X,here.Y,here.Z,spread))
            foreach(var item in Running(cell,unix))
            {
                if(item.System==here.Address){hits.Add(new(item,1));continue;}
                if(item.Kind.Scope!=DirectorScope.Region)continue;
                double dx=item.X-here.X,dy=item.Y-here.Y,dz=item.Z-here.Z;var distance=Math.Sqrt(dx*dx+dy*dy+dz*dz);
                if(distance<spread)hits.Add(new(item,(1-distance/spread)*strength));
            }
        return hits;
    }
}

/// <summary>
/// The market effect of the director (spec 4.1): one more term in <see cref="MarketModel.Equilibrium"/>. Pure given the event list: the goods are picked from the event's own seed and the
/// pack rows (their quantities as captured, so the picks do not move with states or trades). Factors are clamped to the fairness caps (6.3); the shocks never touch fleet carriers,
/// settlements, construction depots, megaships or pinned systems.
/// </summary>
public sealed class DirectorShocks:IShockSource
{
    private const int MaxCached=4096;
    private const double BaseIntensity=0.25,QuantityCap=100_000;
    private readonly DirectorEventView events;
    private readonly DirectorOptions options;
    private readonly Func<uint,bool> tradable;
    private readonly Lock gate=new();
    private readonly Dictionary<(ulong Market,long Window,long Revision),MarketShock?> cache=new();
    /// <param name="tradable">Goods an event may name (the live board's rule: ordinary marketable goods). Null: every row.</param>
    public DirectorShocks(DirectorEventView events,DirectorOptions? options=null,Func<uint,bool>? tradable=null)
    {
        this.events=events;this.options=options??DirectorOptions.Default;this.options.Validate();this.tradable=tradable??(_=>true);
    }
    /// <summary>A trade-grade market (the economy table's rule: not a settlement, fleet carrier, construction depot or megaship), with commodity rows.</summary>
    public static bool TradeGrade(EconomyMarket market)=>market.Commodities.Count>0&&TradeGradeType(market);
    /// <summary>The market kind half of <see cref="TradeGrade"/>: a head read without its rows can be asked this (the route finder's scan).</summary>
    public static bool TradeGradeType(EconomyMarket market)=>!market.IsFleetCarrier
        &&!market.Type.Contains("Settlement",StringComparison.OrdinalIgnoreCase)&&!market.Type.Contains("Construction",StringComparison.OrdinalIgnoreCase)&&!market.Type.Contains("Mega ship",StringComparison.OrdinalIgnoreCase);
    public bool Affects(ulong system,long windowStartUnixMs)=>events.Hits(system,windowStartUnixMs/1000).Count>0;
    public MarketShock? At(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs,EconomyReference reference)
    {
        if(system is null||market.IsFleetCarrier)return null;
        // A settlement or depot is never shocked, but when a state the director set covers it the combined clamp still applies (6.3), so it is read like any other view with a mark.
        if(!TradeGrade(market)&&system.DirectorStates.Count==0)return null;
        var revision=events.Revision;
        // A view with a state the director set is not cached: the mark list belongs to that view.
        var cacheable=system.DirectorStates.Count==0;
        if(cacheable)lock(gate)if(cache.TryGetValue((market.MarketId,windowStartUnixMs,revision),out var known))return known;
        var shock=Compute(market,system,windowStartUnixMs/1000,reference,TradeGrade(market));
        if(cacheable)lock(gate)
        {
            if(cache.Count>=MaxCached)cache.Clear();
            cache[(market.MarketId,windowStartUnixMs,revision)]=shock;
        }
        return shock;
    }
    private MarketShock? Compute(EconomyMarket market,SystemEconomy system,long unix,EconomyReference reference,bool tradeGrade)
    {
        var hits=events.Hits(system.Address,unix);
        if(hits.Count==0)return null;
        var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name??"";
        var product=new Dictionary<uint,(double Supply,double Demand,double Buy,double Sell)>();
        double black=1;var borne=false;var touched=false;
        foreach(var hit in hits)
        {
            var item=hit.Event;var force=item.Force(unix)*hit.Strength;
            if(!(force>0))continue;
            if(item.Kind.Scope==DirectorScope.Market&&(item.System!=system.Address||Target(item,system,reference)?.MarketId!=market.MarketId))continue;
            // A state-borne event moves this market through the measured state table only: no commodity factor on top (2.3 notes).
            if(system.DirectorStates.Any(mark=>mark.EventId==item.Id&&mark.Faction==owner)){borne=true;touched=true;continue;}
            if(!tradeGrade)continue;
            black*=1+item.Kind.BlackMarket*force;
            if(item.Kind.BlackMarket>0)touched=true;
            for(var index=0;index<item.Kind.Effects.Count;index++)
            {
                var effect=item.Kind.Effects[index];
                foreach(var good in Goods(item,index,market,system,reference))
                {
                    var now=product.GetValueOrDefault(good,(1,1,1,1));
                    product[good]=(now.Item1*(1+effect.Supply*force),now.Item2*(1+effect.Demand*force),now.Item3*(1+effect.Buy*force),now.Item4*(1+effect.Sell*force));
                    touched=true;
                }
            }
        }
        if(!touched)return null;
        var rows=new Dictionary<uint,ShockFactor>(product.Count);
        foreach(var (good,value) in product)
            rows[good]=new(Math.Clamp(value.Supply,options.SupplyMin,options.SupplyMax),Math.Clamp(value.Demand,options.DemandMin,options.DemandMax),
                Math.Clamp(value.Buy,options.PriceMin,options.PriceMax),Math.Clamp(value.Sell,options.PriceMin,options.PriceMax),options.CombinedMax);
        return new(rows,Math.Clamp(black,options.PriceMin,options.PriceMax),borne,options.CombinedMax);
    }
    /// <summary>The station a market-scope event hits: a hashed pick among the system's trade-grade markets that hold enough of the first effect's goods (null: none qualifies; the event is market-neutral here).</summary>
    public EconomyMarket? Target(DirectorEvent item,SystemEconomy system,EconomyReference reference)
    {
        var first=item.Kind.Effects.Count>0?item.Kind.Effects[0]:null;
        if(item.TargetMarket!=0&&system.Market(item.TargetMarket) is {} aimed&&TradeGrade(aimed)&&(first is null||Candidates(first,aimed,reference).Count>=Math.Max(1,first.CountMin)))return aimed;
        var markets=system.Markets.Where(TradeGrade).Where(market=>first is null||Candidates(first,market,reference).Count>=Math.Max(1,first.CountMax)).OrderBy(market=>market.MarketId).ToArray();
        return markets.Length==0?null:markets[(int)(LiveStateSchedule.Unit(item.Seed,3,0x7A_46E7UL)*markets.Length)];
    }
    /// <summary>The goods one effect of an event touches at a market (none when it has no matching row), in commodity id order.</summary>
    public IReadOnlyList<uint> Goods(DirectorEvent item,int effectIndex,EconomyMarket market,SystemEconomy system,EconomyReference reference)
    {
        var effect=item.Kind.Effects[effectIndex];
        var candidates=Candidates(effect,market,reference);
        if(candidates.Count==0)return [];
        if(effect.CountMax==0)return candidates.Select(row=>row.CommodityId).ToArray();
        var key=item.Seed^(ulong)effectIndex*0x9E37_79B9_7F4A_7C15UL^market.MarketId;
        var wanted=Math.Min(candidates.Count,effect.CountMin+(int)(LiveStateSchedule.Unit(key,0,0x6D_6F6FUL)*(effect.CountMax-effect.CountMin+1)));
        var mix=EconomyIntensity.Mix(market,system);
        var weights=candidates.Select(row=>Weight(row,effect.From,EconomyIntensity.Bundled.Of(mix,row.CommodityId))).ToArray();
        var picked=new List<uint>(wanted);
        for(var round=0;round<wanted;round++)
        {
            var total=weights.Sum();
            if(!(total>0))break;
            var draw=LiveStateSchedule.Unit(key,round+1,0x6D_6F6FUL)*total;
            var at=weights.Length-1;
            for(var i=0;i<weights.Length;i++)
            {
                if(weights[i]<=0)continue;
                if(draw<weights[i]){at=i;break;}
                draw-=weights[i];
            }
            if(weights[at]<=0)break;
            picked.Add(candidates[at].CommodityId);weights[at]=0;
        }
        picked.Sort();
        return picked;
    }
    private static double Weight(EconomyMarketRow row,DirectorGoodsFrom from,Intensity intensity)=>from switch
    {
        DirectorGoodsFrom.Buys=>(BaseIntensity+intensity.Consume)*Math.Sqrt(Math.Min(row.Demand,QuantityCap)),
        DirectorGoodsFrom.Sells=>(BaseIntensity+intensity.Produce)*Math.Sqrt(Math.Min(row.Supply,QuantityCap)),
        _=>(BaseIntensity+Math.Max(intensity.Consume,intensity.Produce))*Math.Sqrt(Math.Min(Math.Max(row.Demand,row.Supply),QuantityCap)),
    };
    private List<EconomyMarketRow> Candidates(DirectorEffect effect,EconomyMarket market,EconomyReference reference)
    {
        var rows=new List<EconomyMarketRow>();
        foreach(var row in market.Commodities.OrderBy(value=>value.CommodityId))
        {
            if(row.CommodityId==MarketModel.DronesId||market.IsProhibited(row.CommodityId)||!tradable(row.CommodityId))continue;
            var side=effect.From switch
            {
                DirectorGoodsFrom.Buys=>row.Demand>0&&row.Supply==0&&row.SellPrice>0,
                DirectorGoodsFrom.Sells=>row.Supply>0&&row.BuyPrice>0,
                _=>row.Demand>0&&row.SellPrice>0||row.Supply>0&&row.BuyPrice>0,
            };
            if(!side)continue;
            if(effect.Symbols.Count>0&&!effect.Symbols.Contains(reference.Symbol(row.CommodityId),StringComparer.OrdinalIgnoreCase))continue;
            if(effect.Categories.Count>0&&!effect.Categories.Contains(MarketModel.NormalizeCategory(reference.Category(row.CommodityId))))continue;
            rows.Add(row);
        }
        return rows;
    }
}

/// <summary>
/// The neighbour field stacked on the director (docs/ECONOMY-LIVE.md section 11). The director owns a row it names: the field never multiplies it, and a market a state-borne director event
/// touches stays with the measured table. Other rows take the field's factor. Director events are never a source of the field (spec 4.1 defers that; the director's region spread is its own).
/// </summary>
public sealed class ComposedShocks(IShockSource director,IShockSource field):IShockSource
{
    /// <summary>The source to install: the director alone when the field is off, the field alone without a director, the two stacked otherwise (null when both are off: the market model's path is untouched).</summary>
    public static IShockSource? Compose(IShockSource? director,IShockSource? field)=>field is null?director:director is null?field:new ComposedShocks(director,field);
    public MarketShock? At(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs,EconomyReference reference)
    {
        var shock=director.At(market,system,windowStartUnixMs,reference);
        if(shock is {StateBorne:true})return shock;
        var near=field.At(market,system,windowStartUnixMs,reference);
        if(near is null)return shock;
        if(shock is null)return near;
        var rows=new Dictionary<uint,ShockFactor>(near.Rows.Count+shock.Rows.Count);
        foreach(var (id,factor) in near.Rows)rows[id]=factor;
        foreach(var (id,factor) in shock.Rows)rows[id]=factor;
        return new(rows,shock.BlackMarket,false,shock.CombinedMax);
    }
    /// <summary>Only the director can send a system to the route finder's exact path; the field is folded into the estimate.</summary>
    public bool Affects(ulong system,long windowStartUnixMs)=>director.Affects(system,windowStartUnixMs);
    public Func<string,MarketModel.StateEffect?>? CategoryRatio(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs)=>field.CategoryRatio(market,system,windowStartUnixMs);
}
