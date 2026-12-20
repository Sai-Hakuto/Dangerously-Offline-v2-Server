using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

internal sealed partial class NativeCommunityGoalServices
{
    // Funding is per solo economy. Reserve the maximum award, release unused headroom at settlement.
    // A new mission or a visit to a different port cannot reset this rolling allowance.
    internal const long WeekSeconds=7*86400,Fund=2_048_000;
    internal const int ConcurrentOrders=3,OrdersPerWeek=8;
    internal Func<AccountState,bool> OrdersEnabled{get;init;}=_=>false;
    internal bool OrderNews{get;init;}=true;

    internal bool CanIssue(AccountState account,long now)
    {
        if(disabled||!OrdersEnabled(account)||!Generator.Enabled||packPath is not null&&pack is null)return false;
        var generated=account.NativeCommunityGoals.Generated;
        return generated.Count<NativeCommunityGoalLedger.MaximumGenerated
            &&generated.Count(g=>g.Action is {SettledUnix:0})<ConcurrentOrders
            &&generated.Count(g=>g.Action is not null&&g.StartUnix>now-WeekSeconds)<OrdersPerWeek;
    }

    internal int Commission(AccountState account,SystemEconomy here,IEnumerable<DirectorNeed> needs,
        IEnumerable<SystemEconomy> neighbours,Func<SystemEconomy,EconomyMarket,bool> accessible,
        Func<SystemEconomy,EconomyMarket,IReadOnlyList<MarketCommodity>> quotes,long now,IWorldEventSink sink)
    {
        if(!CanIssue(account,now)||here.Address==0||here.Name.Length is 0 or >128)return 0;
        var ledger=account.NativeCommunityGoals;
        var existing=(Pack()?.Instances(now,RetentionSeconds)??[]).Concat(ledger.Generated).ToList();
        var remaining=Fund-ledger.Generated.Where(g=>g.Action is not null&&g.StartUnix>now-WeekSeconds)
            .Sum(g=>g.Action!.Reserved-g.Action.Released);
        var owners=factions(here.Address);
        if(owners is null||remaining<4000)return 0;
        var prices=new Dictionary<ulong,IReadOnlyList<MarketCommodity>>();
        var usable=new Dictionary<ulong,bool>();
        bool Open(SystemEconomy system,EconomyMarket port)
        {
            if(!usable.TryGetValue(port.MarketId,out var open))
            {
                var services=EconomyMappers.DocumentServiceKeys(port);
                usable[port.MarketId]=open=port.MarketId is >0 and <ulong.MaxValue&&!port.IsFleetCarrier
                    &&port.Name.Length is >0 and <=128&&services.Contains("dock")&&services.Contains("commodities")
                    &&accessible(system,port);
            }
            return open;
        }
        MarketCommodity? Price(SystemEconomy system,EconomyMarket port,uint id)
        {
            if(!prices.TryGetValue(port.MarketId,out var rows))
            {
                if(prices.Count>=32)return null;
                prices.Add(port.MarketId,rows=quotes(system,port));
            }
            return rows.FirstOrDefault(row=>row.Id==id&&row.Legality!=MarketModel.IllegalLegality);
        }
        var sources=new List<SystemEconomy>{here};
        using var candidates=neighbours.Take(MaximumSiteSystems)
            .Where(other=>other.Address!=here.Address&&other.Name.Length is >0 and <=128).GetEnumerator();
        (SystemEconomy System,EconomyMarket Port,long Available)? Supplier(uint id,ulong target,long bid)
        {
            // Prefer local stock. Touch neighbouring shards only on a confirmed shortage.
            for(int i=0;;i++)
            {
                if(i==sources.Count)
                {
                    if(prices.Count>=32||!candidates.MoveNext())return null;
                    sources.Add(candidates.Current);
                }
                var system=sources[i];
                foreach(var port in system.Markets.OrderBy(m=>m.Distance).ThenBy(m=>m.MarketId))
                {
                    if(port.MarketId==target||port.Row(id) is not {Supply:>0}||port.IsProhibited(id)||!Open(system,port))continue;
                    if(Price(system,port,id) is not {Stock:>0,BuyPrice:>0} offer||offer.BuyPrice>=bid)continue;
                    // One stock observation can underwrite several routes only up to its free balance.
                    // These are planning reservations. Normal market purchases still consume stock.
                    var promised=existing.Where(g=>g.Action is {SettledUnix:0} a&&a.SourceId==port.MarketId&&g.Counts(id))
                        .Sum(g=>Math.Max(0,g.Action!.Target-(Entry(ledger,g.Id)?.Contribution??0)));
                    if(offer.Stock>promised)return (system,port,offer.Stock-promised);
                }
            }
        }

        var count=0;
        foreach(var need in needs.Take(64))
        {
            if(!CanIssue(account,now)||remaining<4000)break;
            var expiry=Math.Min(now+3*86400,need.Until);
            if(expiry-now<3600)continue;
            var key=WorldEventLog.Id("need",here.Address,need.Kind,need.Incident,need.Sponsor);
            if(existing.Any(g=>g.Action is {} action&&action.Key==key&&(g.StartUnix>now-WeekSeconds||need.Kind==DirectorGoalKind.Expedition)))continue;
            foreach(var port in here.Markets.OrderBy(m=>m.Distance).ThenBy(m=>m.MarketId))
            {
                if(need.Market!=0&&port.MarketId!=need.Market||need.Sponsor!=""&&need.Sponsor!=port.ControllingFaction
                    ||owners.FirstOrDefault(f=>f.Name==port.ControllingFaction) is not {} actor||!Open(here,port))continue;
                var faction=here.Factions.FirstOrDefault(f=>f.Name==actor.Name);
                if(faction is null)continue;
                var site=new CommunityGoalSite(here.Address,here.Name,port,actor,faction.Government,
                    faction.Allegiance.Length>0?faction.Allegiance:actor.Allegiance);
                CommunityGoal? order=null;
                foreach(var id in DirectorGoalFactory.Candidates(need.Kind,site))
                {
                    if(need.Goods is not null&&!need.Goods.Contains(id)
                        ||existing.Any(g=>g.ExpiryUnix>now&&g.MarketId==port.MarketId&&g.GoalType is "trade" or "mining"&&g.Counts(id))
                        ||Price(here,port,id) is not {Demand:>0,SellPrice:>0} bid
                        ||Supplier(id,port.MarketId,bid.SellPrice) is not {} source)continue;
                    var hash=WorldEventLog.Id("order",account.Id,key,now);
                    var number=2_050_000_000UL+Convert.ToUInt64(hash[^12..],16)%90_000_000UL;
                    if(existing.Any(goal=>goal.Id==number)||Entry(ledger,number)!=null)continue;
                    var amount=Math.Min(Math.Min(bid.Demand,source.Available),remaining/4000);
                    order=DirectorGoalFactory.Create(number,need.Kind,site,now,expiry,need.Destination,id,amount);
                    if(order is null)continue;
                    var action=new DirectorAction
                    {
                        Key=key,Trigger=need.Trigger,Incident=need.Incident,SponsorPower=need.SponsorPower,
                        At=now,GoalId=number,Kind=need.Kind.ToString(),
                        Destination=need.Destination,SourceId=source.Port.MarketId,SourceSystem=source.System.Name,SourceMarket=source.Port.Name,
                        Commodity=DirectorGoalFactory.GoodsName(id,false),CommodityRu=DirectorGoalFactory.GoodsName(id,true),
                        Target=order.Tiers[^1].Target,Reserved=order.Tiers[^1].Cash.Max()
                    };
                    order.Action=action;
                    remaining-=action.Reserved;
                    ledger.Generated.Add(order);
                    existing.Add(order);
                    count++;
                    PublishOrder(account,order,action,null,now,sink);
                    break;
                }
                if(order!=null)break;
            }
        }
        return count;
    }

    private void PublishOrder(AccountState account,CommunityGoal goal,DirectorAction action,NativeCommunityGoalEntry? entry,
        long now,IWorldEventSink sink)
    {
        if(!OrderNews)return;
        foreach(var item in DirectorActionNews.Events(action,goal,State(goal,entry,now),End(goal,entry),account.Id,now))
            if(!sink.Contains(item.Id))sink.Publish(item);
    }

    internal void Receive(AccountState account,NativeMarketServices.TradeFact? trade,NativeBgsServices.Sale? sale,
        long now,IWorldEventSink sink,Action<CommunityGoal,BgsEffect,double>? effect)
    {
        if(disabled||trade is not {Kind:TradeKind.Sell,BlackMarket:false,SearchRescue:false,Units:>0}
            ||sale is not {BlackMarket:false,Stolen:false,Bottom:false,SearchRescue:false}
            ||sale.Market!=trade.Market.MarketId||sale.System!=trade.System.Address||sale.Units!=trade.Units)return;
        var ledger=account.NativeCommunityGoals;
        foreach(var goal in ledger.Generated)
        {
            if(goal.Action is not {SettledUnix:0} action||goal.MarketId!=sale.Market||goal.SystemAddress!=sale.System
                ||!goal.Counts(trade.Commodity)||now<goal.StartUnix||now>=goal.ExpiryUnix
                ||action.LastSaleRevision>=account.Commander.Revision
                ||Entry(ledger,goal.Id) is not {Subscribed:true,Redeemed:false} entry||entry.SubscribedUnix>now)continue;
            action.LastSaleRevision=account.Commander.Revision;
            action.LastContributionUnix=now;
            entry.Contribution=Math.Min(action.Target,entry.Contribution+trade.Units);
            if(entry.Contribution==action.Target)entry.CompletedUnix=now;
            Resolve(account,goal,action,entry,now,sink,effect);
            return;
        }
    }

    internal void SettleDue(AccountState account,long now,IWorldEventSink sink,Action<CommunityGoal,BgsEffect,double>? effect)
    {
        if(disabled)return;
        var ledger=account.NativeCommunityGoals;
        foreach(var goal in ledger.Generated)
            if(goal.Action is {SettledUnix:0} action&&now>=goal.ExpiryUnix)
                Resolve(account,goal,action,Entry(ledger,goal.Id),now,sink,effect);
    }

    private void Resolve(AccountState account,CommunityGoal goal,DirectorAction action,NativeCommunityGoalEntry? entry,
        long now,IWorldEventSink sink,Action<CommunityGoal,BgsEffect,double>? effect)
    {
        var state=State(goal,entry,now);
        if(state.Complete&&action.SettledUnix==0)
        {
            action.SettledUnix=now;
            action.Released=action.Reserved-(entry is {Subscribed:true}?state.Reward:0);
            action.Outcome=state.Total>=action.Target?"full":state.Total>0?"partial":"expired";
            if(state.Total>0&&effect!=null)
            {
                var security=action.Kind is nameof(DirectorGoalKind.Preparation) or nameof(DirectorGoalKind.FactionAid) or nameof(DirectorGoalKind.AntiXeno);
                effect(goal,security?BgsEffect.SecurityUp:BgsEffect.EconomyUp,(double)state.Total/action.Target);
            }
        }
        PublishOrder(account,goal,action,entry,now,sink);
    }
}
