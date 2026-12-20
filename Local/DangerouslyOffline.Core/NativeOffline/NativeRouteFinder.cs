using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>What a route search is asked for (TERMINAL-API.md section 13). Parse throws <see cref="ArgumentException"/> naming the field for a malformed value.</summary>
internal sealed record NativeRouteQuery(double RadiusLy,int Pad,long? Cargo,long? Budget,bool RoundTrip,string? Commodity,bool ByTrip,int Limit,string? From)
{
    internal const double DefaultRadiusLy=30,MaximumRadiusLy=100,MinimumRadiusLy=1;
    internal const int DefaultLimit=20,MaximumLimit=50;
    internal const long MaximumQuantity=1_000_000_000_000;
    internal static string PadName(int pad)=>NativeCrisisQuery.PadName(pad);
    private static string? Trimmed(IReadOnlyDictionary<string,string> fields,string name)=>fields.TryGetValue(name,out var value)&&value.Trim() is {Length:>0} text?(text.Length>64?text[..64]:text):null;
    private static long? Quantity(IReadOnlyDictionary<string,string> fields,string name)
    {
        if(Trimmed(fields,name) is not {} text)return null;
        if(!long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value))throw new ArgumentException("Bad number.",name);
        return Math.Min(value,MaximumQuantity);
    }
    internal static NativeRouteQuery Parse(IReadOnlyDictionary<string,string> fields)
    {
        var radius=DefaultRadiusLy;
        if(fields.TryGetValue("radius",out var r)&&r.Length>0)
        {
            if(!double.TryParse(r,NumberStyles.Float,CultureInfo.InvariantCulture,out radius)||!double.IsFinite(radius)||radius<=0)throw new ArgumentException("Bad radius.","radius");
            radius=Math.Clamp(radius,MinimumRadiusLy,MaximumRadiusLy);
        }
        var limit=DefaultLimit;
        if(fields.TryGetValue("limit",out var l)&&l.Length>0)
        {
            if(!int.TryParse(l,NumberStyles.None,CultureInfo.InvariantCulture,out limit)||limit<=0)throw new ArgumentException("Bad limit.","limit");
            limit=Math.Min(limit,MaximumLimit);
        }
        var pad=(fields.GetValueOrDefault("pad")??"").Trim().ToUpperInvariant() switch{""or"ANY"=>0,"S"=>1,"M"=>2,"L"=>3,_=>throw new ArgumentException("Bad pad.","pad")};
        var round=(fields.GetValueOrDefault("mode")??"").Trim().ToLowerInvariant() switch{""or"oneway"=>false,"round"or"roundtrip"=>true,_=>throw new ArgumentException("Bad mode.","mode")};
        var byTrip=(fields.GetValueOrDefault("sort")??"").Trim().ToLowerInvariant() switch{""or"ton"=>false,"trip"=>true,_=>throw new ArgumentException("Bad sort.","sort")};
        return new(radius,pad,Quantity(fields,"cargo"),Quantity(fields,"budget"),round,Trimmed(fields,"commodity"),byTrip,limit,Trimmed(fields,"from"));
    }
}

/// <summary>What the commander's short store read gives a route search or a station read.</summary>
internal sealed record NativeRouteContext(ulong System,long FreeCargo,long Credits,IReadOnlyDictionary<string,System.Text.Json.JsonElement>? Deltas);

/// <summary>
/// The terminal's market reads and route finder (TERMINAL-API.md section 13, docs/ECONOMY-ROUTES.md). Reads only the route index (<see cref="EconomyRouteIndex"/>), a few KB per system, never a shard.
/// Prices are the market/list prices by construction: the index gives the pack rows back as they were, <see cref="NativeMarketServices.PricedSystem"/> applies the host's own overlays (BGS, live states,
/// conflicts, the generator) and <see cref="NativeMarketServices.ListedRows"/> is MarketModel.Evaluate and Listing with the commander's deltas: the route answer and market/list are the same numbers.
/// </summary>
internal sealed class NativeRouteFinder(NativeMarketServices markets,Func<EconomyRouteIndex?> index,NativeRouteConcurrency? concurrency=null)
{
    /// <summary>POLICY. Systems and markets read per request, bytes of records read, and the time bound; each one cuts the search and marks it truncated. 100 ly around the Bubble is about 5,000 systems and 22,000 stations (see docs/ECONOMY-ROUTES.md).</summary>
    internal const int MaximumScan=5000,MaximumMarkets=80_000;
    internal const long MaximumBytes=64L<<20,MaximumScanMs=1500,MaximumTotalMs=3000;
    /// <summary>POLICY: best sources and sinks kept per commodity, pairs priced exactly, return legs tried.</summary>
    internal const int SourcesPerCommodity=12,PairsPriced=256,RoundPairs=512;
    /// <summary>POLICY: at most this many listed routes per source station and commodity, so the list is not one purchase with twenty buyers.</summary>
    internal const int PerSource=3;
    /// <summary>POLICY: a listed route fills at least this share of what the hold and budget could take (a good sold 1 unit at a time is not a route); off when a commodity is asked for by name.</summary>
    internal const double MinimumFill=0.25;
    private readonly NativeRouteConcurrency running=concurrency??new();
    internal NativeLiveStates? Live{get;init;}
    /// <summary>False while the populated-system index is still being built (the search is then "not ready", never "no routes").</summary>
    internal Func<bool> Ready{get;init;}=()=>true;
    /// <summary>True when the index cannot be built on this pack (no pack, or a refused build): the tab greys, it does not wait.</summary>
    internal Func<bool> Unavailable{get;init;}=()=>false;
    internal Func<ulong,(double X,double Y,double Z)?> Coordinates{get;init;}=_=>null;
    /// <summary>The coordinates and name a client journal reported (galaxy store discoveries, in memory); used for the commander's own system only, so a
    /// search from an unpopulated system (a colony being built, TEST 2026-11-16) starts from where he is. Null: not reported.</summary>
    internal Func<ulong,(double X,double Y,double Z)?> Reported{get;init;}=_=>null;
    internal Func<ulong,string?> ReportedName{get;init;}=_=>null;
    internal Func<ulong,(double X,double Y,double Z),double,int,IReadOnlyList<NativeMissionNeighbour>> Near{get;init;}=(_,_,_,_)=>[];
    /// <summary>A system address for a name typed by the commander (the carrier route catalogue); null: not known.</summary>
    internal Func<string,ulong?> Find{get;init;}=_=>null;
    internal Func<ulong,string?> Name{get;init;}=_=>null;
    /// <summary>Milliseconds of the scan so far, for the time bound (tests replace it).</summary>
    internal Func<long>? Elapsed{get;init;}
    internal bool TryEnter()=>running.TryEnter();
    internal void Leave()=>running.Leave();

    private static string Label(string code)=>NativeBankPolicy.StateLabel(code=="terroristattack"?"terrorism":code);
    private JsonObject Status(string status,string message,int? retryMs=null)=>new()
    {
        ["status"]=status,["message"]=message,["retryAfterMs"]=retryMs,["items"]=new JsonArray(),["total"]=0,["scanned"]=0,["truncated"]=false,["catalogue"]=new JsonArray(),
    };
    /// <summary>The origin of a read: a system by name or address, else the commander's own; the answer's status when there is none.</summary>
    private (ulong Address,(double X,double Y,double Z) Point)? Origin(EconomyRouteIndex ready,NativeRouteContext context,string? from,out JsonObject? refusal)
    {
        refusal=null;
        var address=context.System;
        if(from is not null)
        {
            address=ulong.TryParse(from,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)&&parsed!=0?parsed:Find(from)??0;
            if(address==0){refusal=Status("no_position",Tr("Система «","System \"")+from+Tr("» не найдена.","\" not found."));refusal["reasonCode"]="unknown_system";return null;}
        }
        if(address!=0&&Coordinates(address) is {} point)return (address,point);
        if(address!=0&&ready.ReadHead(address)?.System.Coords is {} coords)return (address,coords);
        if(address!=0&&from is null&&Reported(address) is {} reported)return (address,reported);   // the commander's own unpopulated system
        refusal=Status("no_position",from is null?Tr("Вы вне населённого космоса: маршруты строятся от населённых систем.","You are outside populated space: routes are built from populated systems.")
            :Tr("Система вне индекса населённых систем.","The system is outside the index of populated systems."));
        return null;
    }
    private bool Gate(out EconomyRouteIndex? ready,out JsonObject? refusal)
    {
        ready=index();refusal=null;
        if(ready is not null)return true;
        refusal=Unavailable()?Status("unavailable",Tr("Сервер не может построить индекс рынков.","The server cannot build the market index."))
            :Status("warming",Tr("Индекс рынков ещё строится (первый запуск с новым пакетом, пара минут). Список появится сам.","The market index is still building (first start with a new pack, a couple of minutes). The list will appear by itself."),5000);
        return false;
    }

    // ---------------------------------------------------------------- market of a station
    /// <summary>The stations of a system and, with <paramref name="marketId"/>, one station's rows: its listing as the docked commander would get it, read from the index and not from a shard.</summary>
    internal JsonObject Market(NativeRouteContext context,string? system,ulong marketId,long now)
    {
        if(!Gate(out var ready,out var refusal))return refusal!;
        var address=context.System;
        if(system is not null)address=ulong.TryParse(system,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)&&parsed!=0?parsed:Find(system)??0;
        if(address==0)return Status("no_position",system is null?Tr("Вы вне населённого космоса.","You are outside populated space."):Tr("Система не найдена.","System not found."));
        if(ready!.ReadHead(address) is not {} head||ready.Materialize(head) is not {} stored)return Status("not_indexed",Tr("В индексе рынков нет этой системы (колонии, носители и системы вне пакета сюда не попадают).","The market index does not have this system (colonies, carriers and systems outside the pack are not in it)."));
        if(markets.Reference is not {} reference)return Status("unavailable",Tr("Сервер не может открыть пакет экономики.","The server cannot open the economy pack."));
        var viewed=markets.PricedSystem(markets.Options.GenerateMissingMarkets?stored:stored with{Markets=stored.Markets.Where((_,i)=>!head.Generated[i]).ToArray()},reference);
        var answer=Status("ok","");answer.Remove("message");answer.Remove("items");answer.Remove("total");answer.Remove("scanned");answer.Remove("truncated");answer.Remove("catalogue");answer.Remove("retryAfterMs");
        answer["system"]=new JsonObject{["name"]=viewed.Name,["address"]=TerminalViews.Id(address)};
        var rows=new JsonArray();
        foreach(var market in viewed.Markets)rows.Add(StationHead(market,viewed,now));
        answer["markets"]=rows;
        answer["live"]=Live?.Source is not null;
        if(marketId==0)return answer;
        if(viewed.Market(marketId) is not {} chosen)
        {
            answer["status"]="no_market";answer["message"]=Tr("На этой станции нет рынка в индексе.","This station has no market in the index.");return answer;
        }
        var trade=StationTradeView.Of(chosen,viewed,reference);
        var listed=markets.ListedRows(viewed,chosen,DeltaOf(context,chosen.MarketId),now,reference);
        var items=new JsonArray();
        foreach(var row in listed)
        {
            if(!Tradable(chosen,row)||row.Stock<=0&&row.Demand<=0)continue;
            var pack=chosen.Row(row.Id);
            items.Add(new JsonObject
            {
                ["commodity"]=Commodity(row.Id,reference),["buyPrice"]=row.BuyPrice,["sellPrice"]=row.SellPrice,["stock"]=row.Stock,["demand"]=row.Demand,
                ["stockBracket"]=row.StockBracket,["demandBracket"]=row.DemandBracket,["meanPrice"]=row.MeanPrice,
                ["role"]=trade.SellsGood(row.Id)?"exports":trade.BuysGood(row.Id)?"imports":"other",
                ["need"]=trade.Need(row.Id)>1?Math.Round(trade.Need(row.Id),2):null,
                ["captured"]=pack is null?null:new JsonObject{["buyPrice"]=pack.BuyPrice,["sellPrice"]=pack.SellPrice,["stock"]=pack.Supply,["demand"]=pack.Demand},
            });
        }
        answer["market"]=new JsonObject{["head"]=StationHead(chosen,viewed,now),["items"]=items,["states"]=StateList(chosen,viewed,now)};
        return answer;
    }
    private JsonObject StationHead(EconomyMarket market,SystemEconomy system,long now)=>new()
    {
        ["marketId"]=TerminalViews.Id(market.MarketId),["name"]=market.Name,["type"]=market.Type,["distanceLs"]=Math.Round(market.Distance,1),["pad"]=PadOf(market),
        ["faction"]=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name,["states"]=StateList(market,system,now),
        ["rows"]=market.Commodities.Count,
    };
    private JsonArray StateList(EconomyMarket market,SystemEconomy system,long now)
    {
        var states=new JsonArray();
        foreach(var state in MarketModel.PricedStates(market,system,now,markets.Options))states.Add(new JsonObject{["code"]=state,["label"]=Label(state)});
        return states;
    }
    private static string? PadOf(EconomyMarket market)=>market.Pads.Large>0?"L":market.Pads.Medium>0?"M":market.Pads.Small>0?"S":null;
    private static int PadRank(EconomyMarket market)=>market.Pads.Large>0?3:market.Pads.Medium>0?2:market.Pads.Small>0?1:0;
    private static bool Tradable(EconomyMarket market,MarketCommodity row)=>row.Legality!=MarketModel.IllegalLegality&&!market.IsProhibited(row.Id)&&!MarketModel.IsSearchRescueGood(row.Id)&&row.Id!=MarketModel.DronesId;
    private static JsonObject Commodity(uint id,EconomyReference reference)=>new(){["id"]=id,["symbol"]=reference.Symbol(id),["name"]=reference.Name(id),["category"]=reference.Category(id).Trim(),["meanPrice"]=reference.MeanPrice(id)};
    private static MarketDeltaState? DeltaOf(NativeRouteContext context,ulong marketId)=>
        context.Deltas is {} deltas&&deltas.Count>0?NativeMarketServices.LoadDelta(deltas,marketId).State:null;

    // ---------------------------------------------------------------- route search
    private sealed class Station(EconomyRouteIndex.IndexedSystem record,int position,SystemEconomy view,EconomyMarket market,double ly)
    {
        internal readonly EconomyRouteIndex.IndexedSystem Record=record;internal readonly int Position=position;internal readonly SystemEconomy View=view;internal readonly EconomyMarket Market=market;internal readonly double Ly=ly;
        internal Dictionary<uint,MarketCommodity>? Rows;
    }
    private readonly record struct Offer(int Station,long Price,long Quantity);
    private sealed class Goods
    {
        internal Offer[] Sources=new Offer[SourcesPerCommodity],Sinks=new Offer[SourcesPerCommodity];
        internal int SourceCount,SinkCount,SourcesSeen,SinksSeen;
    }
    private readonly record struct Pair(uint Id,int Source,int Sink,long Score);
    private sealed record Leg(uint Id,int Source,int Sink,long Buy,long Sell,long Stock,long Demand,long Units)
    {
        internal long Profit=>(Sell-Buy)*Units;
    }
    private sealed record Route(Leg Out,Leg? Back,double HopLy)
    {
        internal long Trip=>Out.Profit+(Back?.Profit??0);
        internal long PerTon=>(Out.Sell-Out.Buy)+(Back is null?0:Back.Sell-Back.Buy);
        internal long Key(bool byTrip)=>byTrip?Trip:PerTon;
    }

    /// <summary>The best routes around the origin: both ends within the radius, sorted by profit per ton or per trip.</summary>
    internal JsonObject Routes(NativeRouteContext context,NativeRouteQuery query,long now)
    {
        var answer=Status("ok","");answer.Remove("message");answer.Remove("retryAfterMs");
        if(!Gate(out var ready,out var refusal))return refusal!;
        if(!Ready())return Status("warming",Tr("Индекс систем ещё строится, список появится через минуту.","The system index is still building; the list will appear in a minute."),2000);
        if(markets.Reference is not {} reference)return Status("unavailable",Tr("Сервер не может открыть пакет экономики.","The server cannot open the economy pack."));
        var cargo=query.Cargo??context.FreeCargo;var budget=query.Budget??context.Credits;
        answer["query"]=new JsonObject
        {
            ["radiusLy"]=query.RadiusLy,["pad"]=NativeRouteQuery.PadName(query.Pad),["cargo"]=cargo,["budget"]=budget,["mode"]=query.RoundTrip?"round":"oneway",["sort"]=query.ByTrip?"trip":"ton",
            ["commodity"]=query.Commodity,["limit"]=query.Limit,
        };
        answer["live"]=Live?.Source is not null;
        if(Origin(ready!,context,query.From,out refusal) is not {} origin){Merge(refusal!,answer);return refusal!;}
        answer["origin"]=new JsonObject{["address"]=TerminalViews.Id(origin.Address),["name"]=Name(origin.Address)??ReportedName(origin.Address)};
        answer["pack"]=new JsonObject{["builtUnix"]=markets.PackBuiltUnix};
        if(cargo<=0)return Empty(answer,"no_capacity",Tr("В трюме нет места: укажите вместимость или разгрузите корабль.","No room in the hold: set the capacity or unload the ship."));
        if(budget<=0)return Empty(answer,"no_budget",Tr("Нет кредитов: укажите бюджет.","No credits: set a budget."));
        uint? wanted=null;
        if(query.Commodity is {} text)
        {
            wanted=uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&reference.Name(id)!=text?id:reference.IdForSymbol(text);
            if(wanted is null||reference.Category(wanted.Value).Length==0)return Empty(answer,"unknown_commodity",Tr("Сервер не знает такого товара.","The server does not know that commodity."));
        }
        var watch=Stopwatch.StartNew();
        var elapsed=Elapsed??(()=>watch.ElapsedMilliseconds);
        var candidates=new List<(ulong System,double Ly)>{(origin.Address,0)};
        candidates.AddRange(Near(origin.Address,origin.Point,query.RadiusLy,MaximumScan).Select(near=>(near.System,near.DistanceLy)));
        var truncated=candidates.Count>MaximumScan;
        if(truncated)candidates.RemoveRange(MaximumScan,candidates.Count-MaximumScan);
        var stations=new List<Station>();var goods=new Dictionary<uint,Goods>();
        var scanned=0;long bytes=0;
        foreach(var (system,ly) in candidates)
        {
            if(elapsed()>MaximumScanMs||stations.Count>=MaximumMarkets||bytes>=MaximumBytes){truncated=true;break;}
            var length=ready!.RecordLength(system);
            if(length==0||ready.LargestPad(system) is {} largest&&largest<query.Pad&&query.Pad>0)continue;
            scanned++;bytes+=length;
            if(ready.ReadHead(system,services:false) is not {} record)continue;
            var view=markets.PricingView?.Invoke(record.System)??record.System;
            if(view.Markets.Count!=record.System.Markets.Count)continue;   // the pricing view keeps the market order (no carriers are added): anything else is unusable here
            // Once per system: whether an event reaches it (checked with the request's own time; a market whose window started earlier still gets its exact number at the pricing step) and, when
            // a market here needs the exact path, the one full decode of this record.
            var shocked=markets.Options.Shocks is {} shocks&&shocks.Affects(system,now);
            (EconomyRouteIndex.IndexedSystem Record,SystemEconomy View)? exact=null;
            (EconomyRouteIndex.IndexedSystem,SystemEconomy) Exact()
            {
                if(exact is null)
                {
                    bytes+=length;
                    var full=ready.Full(record);
                    exact=(full,markets.PricingView?.Invoke(full.System)??full.System);
                }
                return exact.Value;
            }
            for(var position=0;position<view.Markets.Count;position++)
            {
                var market=view.Markets[position];
                if(market.IsFleetCarrier||query.Pad>0&&PadRank(market)<query.Pad||record.Generated[position]&&!markets.Options.GenerateMissingMarkets)continue;
                var station=stations.Count;
                void Offer(uint id,long stock,long buy,long demand,long sell)
                {
                    if(wanted is {} target&&id!=target)return;
                    if(stock>0&&buy>0)
                    {
                        var need=Math.Max(1,(long)Math.Ceiling(MinimumFillFor(wanted)*Math.Min(cargo,budget/buy)));
                        if(stock>=need)
                        {
                            var row=goods.TryGetValue(id,out var known)?known:goods[id]=new();
                            row.SourcesSeen++;
                            Insert(row.Sources,ref row.SourceCount,new(station,buy,stock),lowest:true);
                        }
                    }
                    if(demand>0&&sell>0&&demand>=Math.Max(1,(long)Math.Ceiling(MinimumFillFor(wanted)*Math.Min(cargo,budget/Math.Max(1,reference.MeanPrice(id))))))
                    {
                        var row=goods.TryGetValue(id,out var known)?known:goods[id]=new();
                        row.SinksSeen++;
                        Insert(row.Sinks,ref row.SinkCount,new(station,sell,demand),lowest:false);
                    }
                }
                Scan(ready,record,view,position,context,now,reference,shocked,Exact,Offer);
                stations.Add(new(record,position,view,market,ly));
            }
        }
        return Finish(answer,context,query,now,reference,stations,goods,scanned,truncated,cargo,budget,wanted,origin,elapsed);
    }
    private static double MinimumFillFor(uint? wanted)=>wanted is null?MinimumFill:0;
    private static void Merge(JsonObject into,JsonObject from){foreach(var name in new[]{"query","live"})if(from[name] is {} value)into[name]=value.DeepClone();}

    /// <summary>The rows of one station for the search: the pack row as-is while the states and the player have changed nothing, otherwise the same numbers the exact path gives without creating rows.</summary>
    private void Scan(EconomyRouteIndex ready,EconomyRouteIndex.IndexedSystem record,SystemEconomy view,int position,NativeRouteContext context,long now,EconomyReference reference,bool shocked,Func<(EconomyRouteIndex.IndexedSystem Record,SystemEconomy View)> exactSystem,Action<uint,long,long,long,long> offer)
    {
        var options=markets.Options;
        var market=view.Markets[position];
        var states=options.ApplyBgsModifiers?MarketModel.PricedStates(market,view,now,options):[];
        var delta=DeltaOf(context,market.MarketId);
        if(shocked||delta is not null)
        {
            // Traded here, or an event names this system: nothing here is estimated (the full record: market/list reads services and economies).
            var (full,fullView)=exactSystem();
            if(fullView.Markets.Count!=view.Markets.Count)return;
            var priced=fullView.Markets[position] with{Commodities=ready.RowsOf(full,position).Commodities};
            foreach(var row in markets.ListedRows(fullView,priced,delta,now,reference))
                if(Tradable(priced,row))offer(row.Id,row.Stock,row.BuyPrice,row.Demand,row.SellPrice);
            return;
        }
        var ratios=new Dictionary<string,MarketModel.StateEffect>(StringComparer.Ordinal);
        // A source that only nudges rows (the neighbour field) is folded into this estimate per category; the numbers a route shows always come from Evaluate.
        var nearby=options.Shocks?.CategoryRatio(market,view,MarketModel.WindowStart(now,market.MarketId,options)??now);
        var stateUnchanged=!options.ApplyBgsModifiers||(states.Count==market.SnapshotStates.Count&&states.All(market.SnapshotStates.Contains)&&!(options.StateConsequences&&states.Any(s=>s is "war" or "civilwar")));
        var unchanged=nearby is null&&stateUnchanged;
        var war=options.StateConsequences&&options.ApplyBgsModifiers?MarketModel.WarProgress(market,view,states,now,options):0;
        ready.VisitRows(record,position,(id,supply,demand,buy,sell)=>
        {
            if(id==MarketModel.DronesId||market.IsProhibited(id)||MarketModel.IsSearchRescueGood(id))return;
            if(unchanged){offer(id,supply,buy,demand,sell);return;}
            // The ratio is one per category and market; the rest is a few multiplications (the same MarketModel.ApplyRatio market/list goes through).
            var category=reference.Category(id);
            if(!ratios.TryGetValue(category,out var ratio))
            {
                ratio=!stateUnchanged&&options.ApplyBgsModifiers&&!market.IsFleetCarrier?MarketModel.EquilibriumRatio(market,states,category,options.StateConsequences,war):MarketModel.StateEffect.None;
                if(nearby?.Invoke(category) is {} near)ratio=ratio.Times(near);
                ratios[category]=ratio;
            }
            var eq=MarketModel.ApplyRatio(supply,demand,buy,sell,ratio);
            var buyNow=buy<=0?0:Math.Max(1,(long)Math.Round(eq.BuyPrice,MidpointRounding.AwayFromZero));
            var sellNow=sell<=0?0:Math.Max(1,(long)Math.Round(eq.SellPrice,MidpointRounding.AwayFromZero));
            // The spread guard of Evaluate: a row with both prices keeps its captured sell/buy ratio.
            if(buy>0&&sell>0&&buyNow>0)sellNow=Math.Min(sellNow,Math.Max(1,(long)Math.Round(buyNow*(double)sell/buy,MidpointRounding.AwayFromZero)));
            offer(id,eq.Stock,buyNow,eq.Demand,sellNow);
        });
    }
    private static void Insert(Offer[] list,ref int count,Offer offer,bool lowest)
    {
        if(count<list.Length){list[count++]=offer;return;}
        var worst=0;
        for(var i=1;i<count;i++)if(lowest?list[i].Price>list[worst].Price:list[i].Price<list[worst].Price)worst=i;
        if(lowest?offer.Price<list[worst].Price:offer.Price>list[worst].Price)list[worst]=offer;
    }

    private JsonObject Finish(JsonObject answer,NativeRouteContext context,NativeRouteQuery query,long now,EconomyReference reference,List<Station> stations,Dictionary<uint,Goods> goods,int scanned,bool truncated,long cargo,long budget,uint? wanted,
        (ulong Address,(double X,double Y,double Z) Point) origin,Func<long> elapsed)
    {
        var pairs=new List<Pair>();
        foreach(var (id,row) in goods)
            for(var s=0;s<row.SourceCount;s++)
                for(var t=0;t<row.SinkCount;t++)
                {
                    var source=row.Sources[s];var sink=row.Sinks[t];
                    if(source.Station==sink.Station||sink.Price<=source.Price)continue;
                    var units=Units(cargo,budget,source.Price,source.Quantity,sink.Quantity);
                    if(units<=0)continue;
                    var profit=sink.Price-source.Price;
                    pairs.Add(new(id,source.Station,sink.Station,query.ByTrip?profit*units:profit));
                }
        pairs.Sort((a,b)=>b.Score!=a.Score?b.Score.CompareTo(a.Score):a.Id!=b.Id?a.Id.CompareTo(b.Id):a.Source!=b.Source?a.Source.CompareTo(b.Source):a.Sink.CompareTo(b.Sink));
        var legs=new List<Route>();
        var candidates=query.RoundTrip?RoundCandidates(pairs):pairs.Take(PairsPriced);
        foreach(var pair in candidates)
        {
            if(elapsed()>MaximumTotalMs){truncated=true;break;}
            if(ExactLeg(pair.Id,pair.Source,pair.Sink,stations,context,now,reference,cargo,budget,wanted,out var outward) is not {} leg)continue;
            if(Hop(stations[pair.Source],stations[pair.Sink],origin.Address) is not {} hop)continue;
            var back=query.RoundTrip?BestReturn(leg.Sink,leg.Source,stations,context,now,reference,cargo,budget+leg.Profit,query.ByTrip):null;
            legs.Add(new Route(leg,back,hop));
        }
        // Preserve useful one-way suggestions when no feasible return exists.
        // Never let a high outbound margin displace all actual round trips.
        var routes=legs.Any(r=>r.Back is not null)?legs.Where(r=>r.Back is not null):legs;
        var ordered=routes.OrderByDescending(route=>route.Key(query.ByTrip)).ThenBy(route=>route.Out.Id).ThenBy(route=>route.Out.Source).ThenBy(route=>route.Out.Sink).ToList();
        var perSource=new Dictionary<(int,uint),int>();var items=new JsonArray();var total=0;
        foreach(var route in ordered)
        {
            var key=(route.Out.Source,route.Out.Id);
            var seen=perSource.GetValueOrDefault(key);
            if(seen>=PerSource)continue;
            perSource[key]=seen+1;
            total++;
            if(items.Count<query.Limit)items.Add(RouteJson(route,stations,reference,now));
        }
        answer["items"]=items;answer["total"]=total;answer["scanned"]=scanned;answer["truncated"]=truncated;
        answer["catalogue"]=new JsonArray(goods.Where(item=>item.Value.SourcesSeen>0&&item.Value.SinksSeen>0).OrderByDescending(item=>item.Value.SinksSeen).ThenBy(item=>item.Key).Take(256)
            .Select(item=>(JsonNode)new JsonObject{["symbol"]=reference.Symbol(item.Key),["name"]=reference.Name(item.Key),["category"]=reference.Category(item.Key).Trim(),["sources"]=item.Value.SourcesSeen,["sinks"]=item.Value.SinksSeen}).ToArray());
        if(items.Count==0)
        {
            var (code,message)=truncated?("scan_cut",Tr("Просмотрена только часть систем, и выгодных маршрутов среди них нет. Уменьшите радиус.","Only part of the systems was scanned and no profitable route was found. Reduce the radius.")):
                wanted is not null?("no_match",Tr("В этом радиусе нет выгодного маршрута для этого товара.","No profitable route for this commodity in this radius.")):("no_match",Tr("В этом радиусе нет выгодных маршрутов с такими условиями.","No profitable routes with these conditions in this radius."));
            answer["reasonCode"]=code;answer["message"]=message;
        }
        if(answer["live"]?.GetValue<bool>()!=true)answer["note"]=Tr("Живая экономика выключена: цены взяты из снимка галактики и сделок командира.","The live economy is off: prices come from the galaxy snapshot and the commander's trades.");
        return answer;
    }
    private static JsonObject Empty(JsonObject answer,string code,string message)
    {
        answer["items"]=new JsonArray();answer["total"]=0;answer["scanned"]=0;answer["truncated"]=false;answer["catalogue"]=new JsonArray();answer["reasonCode"]=code;answer["message"]=message;
        return answer;
    }
    private static long Units(long cargo,long budget,long buy,long stock,long demand)=>buy<=0?0:Math.Min(Math.Min(cargo,budget/buy),Math.Min(stock,demand));
    // A single lucrative commodity can occupy the entire top of the outbound list.
    // Include complementary pairs and the strongest example of each good in the same time budget.
    private static IEnumerable<Pair> RoundCandidates(List<Pair> sorted)
    {
        var directions=sorted.Select(p=>(p.Source,p.Sink)).ToHashSet();
        return sorted.Take(64)
            .Concat(sorted.Where(p=>directions.Contains((p.Sink,p.Source))).Take(144))
            .Concat(sorted.DistinctBy(p=>p.Id).Take(192))
            .Concat(sorted).Distinct().Take(RoundPairs);
    }
    private double? Hop(Station a,Station b,ulong origin)
    {
        var left=a.Record.System;var right=b.Record.System;
        if(left.Address==right.Address)return 0;
        var p=Coordinates(left.Address)??left.Coords??Reported(left.Address);
        var q=Coordinates(right.Address)??right.Coords??Reported(right.Address);
        // Both endpoints entered through the same origin and neighbour grid.
        // A missing index coordinate must not turn a remote station into a local one.
        if(left.Address==origin)return Math.Round(b.Ly,1);
        if(right.Address==origin)return Math.Round(a.Ly,1);
        if(p is not {} from||q is not {} to)return null;
        return Math.Round(Math.Sqrt(Math.Pow(from.X-to.X,2)+Math.Pow(from.Y-to.Y,2)+Math.Pow(from.Z-to.Z,2)),1);
    }
    /// <summary>The station's rows exactly as market/list lists them, once per request.</summary>
    private Dictionary<uint,MarketCommodity> Listed(Station station,NativeRouteContext context,long now,EconomyReference reference)
    {
        if(station.Rows is {} known)return known;
        var ready=index()!;
        // Everything market/list reads, from a full decode of this station's record (the scan left services and economies out; the bytes are already in memory).
        var full=ready.Full(station.Record);
        var view=markets.PricingView?.Invoke(full.System)??full.System;
        if(view.Markets.Count<=station.Position)return station.Rows=[];
        var filled=view.Markets[station.Position] with{Commodities=ready.RowsOf(full,station.Position).Commodities};
        var rows=markets.ListedRows(view,filled,DeltaOf(context,filled.MarketId),now,reference).Where(row=>Tradable(filled,row)).ToDictionary(row=>row.Id);
        station.Rows=rows;
        return rows;
    }
    private Leg? ExactLeg(uint id,int source,int sink,List<Station> stations,NativeRouteContext context,long now,EconomyReference reference,long cargo,long budget,uint? wanted,out long units)
    {
        units=0;
        var seller=Listed(stations[source],context,now,reference);var buyer=Listed(stations[sink],context,now,reference);
        if(!seller.TryGetValue(id,out var buying)||!buyer.TryGetValue(id,out var selling))return null;
        if(buying.Stock<=0||buying.BuyPrice<=0||selling.Demand<=0||selling.SellPrice<=0||selling.SellPrice<=buying.BuyPrice)return null;
        units=Units(cargo,budget,buying.BuyPrice,buying.Stock,selling.Demand);
        var fill=wanted is not null?1:(long)Math.Ceiling(MinimumFill*Math.Min(cargo,budget/Math.Max(1,buying.BuyPrice)));
        if(units<=0||units<fill)return null;
        return new(id,source,sink,buying.BuyPrice,selling.SellPrice,buying.Stock,selling.Demand,units);
    }
    private Leg? BestReturn(int source,int sink,List<Station> stations,NativeRouteContext context,long now,EconomyReference reference,long cargo,long budget,bool byTrip)
    {
        var seller=Listed(stations[source],context,now,reference);var buyer=Listed(stations[sink],context,now,reference);
        Leg? best=null;
        foreach(var (id,row) in seller.OrderBy(pair=>pair.Key))
        {
            if(row.Stock<=0||row.BuyPrice<=0||!buyer.TryGetValue(id,out var target)||target.Demand<=0||target.SellPrice<=row.BuyPrice)continue;
            var units=Units(cargo,budget,row.BuyPrice,row.Stock,target.Demand);
            // Same rule as an outbound leg: a return of a few tons is not a return (it would top the per-ton list with dust).
            if(units<=0||units<(long)Math.Ceiling(MinimumFill*Math.Min(cargo,budget/row.BuyPrice)))continue;
            var leg=new Leg(id,source,sink,row.BuyPrice,target.SellPrice,row.Stock,target.Demand,units);
            if(best is null||(byTrip?leg.Profit>best.Profit:leg.Sell-leg.Buy>best.Sell-best.Buy))best=leg;
        }
        return best;
    }
    private JsonObject RouteJson(Route route,List<Station> stations,EconomyReference reference,long now)
    {
        var result=new JsonObject
        {
            ["commodity"]=Commodity(route.Out.Id,reference),["buy"]=End(stations[route.Out.Source],route.Out.Id,true,now,reference),["sell"]=End(stations[route.Out.Sink],route.Out.Id,false,now,reference),
            ["hopLy"]=route.HopLy,["buyPrice"]=route.Out.Buy,["sellPrice"]=route.Out.Sell,["stock"]=route.Out.Stock,["demand"]=route.Out.Demand,["units"]=route.Out.Units,
            ["cost"]=route.Out.Buy*route.Out.Units,["revenue"]=route.Out.Sell*route.Out.Units,["profit"]=route.Out.Profit,["profitPerTon"]=route.Out.Sell-route.Out.Buy,["tripProfit"]=route.Trip,["tripPerTon"]=route.PerTon,
        };
        if(route.Back is {} back)result["returnLeg"]=new JsonObject
        {
            ["commodity"]=Commodity(back.Id,reference),["buyPrice"]=back.Buy,["sellPrice"]=back.Sell,["stock"]=back.Stock,["demand"]=back.Demand,["units"]=back.Units,["profit"]=back.Profit,["profitPerTon"]=back.Sell-back.Buy,
            ["buy"]=End(stations[back.Source],back.Id,true,now,reference),["sell"]=End(stations[back.Sink],back.Id,false,now,reference),
        };
        return result;
    }
    private JsonObject End(Station station,uint id,bool buying,long now,EconomyReference reference)
    {
        var row=station.Rows!.GetValueOrDefault(id);
        var pack=station.Market.Row(id)??index()!.RowsOf(station.Record,station.Position).Row(id);
        var system=station.View;
        var result=new JsonObject
        {
            ["system"]=system.Name.Length>0?system.Name:system.Address.ToString(CultureInfo.InvariantCulture),["address"]=TerminalViews.Id(system.Address),["distanceLy"]=Math.Round(station.Ly,1),
            ["market"]=station.Market.Name,["marketId"]=TerminalViews.Id(station.Market.MarketId),["type"]=station.Market.Type,["pad"]=PadOf(station.Market),["distanceLs"]=Math.Round(station.Market.Distance,1),
            ["states"]=StateList(station.Market,station.View,now),
        };
        if(pack is not null&&row is not null)
        {
            result["captured"]=buying?new JsonObject{["price"]=pack.BuyPrice,["quantity"]=pack.Supply}:new JsonObject{["price"]=pack.SellPrice,["quantity"]=pack.Demand};
            if(StateEffect(buying?(double)row.BuyPrice:row.SellPrice,buying?(double)pack.BuyPrice:pack.SellPrice,buying?(double)row.Stock:row.Demand,buying?(double)pack.Supply:pack.Demand,buying?Tr("цена","price"):Tr("цена сбыта","sell price")) is {} effect)result["effect"]=effect;
        }
        return result;
    }
    /// <summary>What the states of the moment do to this end against the capture, in plain words; null when nothing changed.</summary>
    private static string? StateEffect(double price,double capturedPrice,double quantity,double capturedQuantity,string priceWord)
    {
        static string X(double value)=>English?"x"+value.ToString("0.##",CultureInfo.InvariantCulture):"×"+value.ToString("0.##",CultureInfo.InvariantCulture).Replace('.',',');
        var parts=new List<string>();
        if(capturedPrice>0&&Math.Abs(price/capturedPrice-1)>=0.01)parts.Add(priceWord+" "+X(price/capturedPrice));
        if(capturedQuantity>0&&Math.Abs(quantity/capturedQuantity-1)>=0.01)parts.Add(Tr("объём ","volume ")+X(quantity/capturedQuantity));
        return parts.Count==0?null:string.Join(", ",parts);
    }
}
