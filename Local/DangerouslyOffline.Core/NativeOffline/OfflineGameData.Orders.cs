using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineGameData
{
    private Action<CommunityGoal,BgsEffect,double>? OutcomeEffect(DatabaseState state)=>
        bgs is null?null:(goal,effect,amount)=>bgs.Record(state,goal.SystemAddress,goal.Faction.Name,effect,amount);

    // Inside the dispatch transaction. A news read projects the ledger, it cannot commission a job.
    private void AdvanceOrders(DatabaseState state,AccountState account,bool issue)
    {
        try
        {
            var now=UnixNow();
            if(account.NativeCommunityGoals.Generated.Any(g=>g.Action is {SettledUnix:0}&&g.ExpiryUnix<=now))
                communityGoals.SettleDue(account,now,WorldEventLog.Sink(state),OutcomeEffect(state));
            if(!issue||!communityGoals.CanIssue(account,now)||director is null||account.NativeSave?.Profile.CurrentSystem is not {} address
                ||address==0||director.Excludes(address))return;
            if(markets.SystemInfo(address) is not {} here||markets.Reference is not {} reference)return;
            var war=SessionWar;
            var local=DirectorNeed.Local(here,war.Listed(here.Address,here.Name),account.NativeMissions?.Active??[],now);
            var needs=IncidentNeeds(director,here,reference,now).Concat(local).Take(64).ToArray();
            if(needs.Length==0)return;
            IEnumerable<SystemEconomy> Nearby()
            {
                if(piracyNeighbours is null||here.Coords is not {} point)yield break;
                foreach(var candidate in piracyNeighbours.Near(address,point,NativeCommunityGoalServices.SiteRadiusLy,8))
                {
                    if(director.Excludes(candidate.System)||PermitLocked(account,candidate.System))continue;
                    if(markets.SystemInfo(candidate.System) is {} other)yield return other;
                }
            }
            bool Accessible(SystemEconomy system,EconomyMarket port)=>
                !starsystems.DarkStation(port.MarketId)&&!ColonyWithoutMissionBoard(port.MarketId)
                &&EngineerListWorkshops()?.ContainsKey(port.MarketId)!=true
                &&war.StationState(system.Address,system.Name,port.MarketId,port.Name,system.Address)?.Station
                    is not (NativeThargoidStationState.Abandoned or NativeThargoidStationState.Offline
                        or NativeThargoidStationState.Burning or NativeThargoidStationState.BurningHuman);
            IReadOnlyList<MarketCommodity> Prices(SystemEconomy system,EconomyMarket port)
            {
                var delta=NativeMarketServices.LoadDelta(state,port.MarketId);
                return delta.Invalid?[]:markets.ListedRows(system,port,delta.State,now*1000,reference);
            }
            communityGoals.Commission(account,here,needs,Nearby(),Accessible,Prices,now,WorldEventLog.Sink(state));
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","community.goals","order.advance.failed","Could not advance local supply orders.",exception:error);
        }
    }

    internal static IEnumerable<DirectorNeed> IncidentNeeds(NativeDirector engine,SystemEconomy here,EconomyReference reference,long now)
    {
        if(engine.Realised is not {} realised||engine.MarketShocks is not {} shocks)yield break;
        foreach(var stored in realised.Rows)
        {
            var item=stored.Event;
            if(item.System!=here.Address||!item.Running(now)||item.Force(now)<=0||item.Kind.Goal!="trade/tradelist")continue;
            var kind=item.Kind.Id switch
            {
                "convoy.raided"=>DirectorGoalKind.CivilianRelief,
                "medical.emergency" or "famine.relief" or "refinery.fire"=>DirectorGoalKind.Disaster,
                "order.military"=>DirectorGoalKind.Preparation,
                _=>(DirectorGoalKind?)null
            };
            if(kind is null)continue;
            var target=item.Kind.Scope==DirectorScope.Market?shocks.Target(item,here,reference)?.MarketId:0UL;
            if(target is null)continue;
            foreach(var market in here.Markets.Where(port=>DirectorShocks.TradeGrade(port)&&(target==0||port.MarketId==target)))
            {
                var goods=new HashSet<uint>();
                for(int index=0;index<item.Kind.Effects.Count;index++)
                    if(item.Kind.Effects[index].Supply<=0)goods.UnionWith(shocks.Goods(item,index,market,here,reference));
                if(goods.Count>0)yield return new(kind.Value,item.Kind.Id,item.Id,Market:market.MarketId,Until:item.End,Goods:goods);
            }
        }
    }

    private void ReceiveOrder(DatabaseState state,AccountState account)
    {
        if(!account.NativeCommunityGoals.Generated.Any(goal=>goal.Action is {SettledUnix:0}))return;
        try
        {
            communityGoals.Receive(account,markets.LastTrade,markets.LastSale,UnixNow(),WorldEventLog.Sink(state),OutcomeEffect(state));
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","community.goals","order.receipt.failed","Order receipt could not be processed.",exception:error);
        }
    }
}
