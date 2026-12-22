using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Economy.DirectorV2;

namespace DangerouslyOffline.Core;

internal enum DirectorGoalKind { Preparation, FactionAid, CivilianRelief, AntiXeno, Disaster, Expedition, Procurement }

// Compact, non-localized decisions. The goal owns the immutable site, faction, tiers and dates.
// An action remains observable after the commander changes ships, systems or language.
public sealed record DirectorAction : StateRecord
{
    public string Key {get;init;}="";
    public string Trigger {get;init;}="";
    public string Incident {get;init;}="";
    public string SponsorPower {get;init;}="";
    public string Kind {get;init;}="";
    public long At {get;init;}
    public ulong GoalId {get;init;}
    public string Destination {get;init;}="";
    public ulong SourceId {get;init;}
    public string SourceSystem {get;init;}="";
    public string SourceMarket {get;init;}="";
    public string Commodity {get;init;}="";
    public string CommodityRu {get;init;}="";
    public long Target {get;init;}
    public long LastContributionUnix {get;set;}
    public long LastSaleRevision {get;set;}
    public long Reserved {get;init;}
    public long SettledUnix {get;set;}
    public long Released {get;set;}
    public string Outcome {get;set;}="";

    internal bool Valid(CommunityGoal goal)=>
        Key is {Length:>0 and <=128}&&Enum.TryParse<DirectorGoalKind>(Kind,out var kind)&&Enum.IsDefined(kind)
        &&GoalId==goal.Id&&At==goal.StartUnix&&SourceId!=0&&SourceId!=goal.MarketId
        &&SourceMarket is {Length:>0 and <=128}&&SourceSystem is {Length:>0 and <=128}
        &&Target is >0 and <=128&&Target==goal.Tiers[^1].Target&&Reserved==goal.Tiers[^1].Cash.Max()
        &&Released>=0&&Released<=Reserved&&LastSaleRevision>=0
        &&(LastContributionUnix==0||LastContributionUnix>=At&&LastContributionUnix<goal.ExpiryUnix)
        &&(SettledUnix==0?Outcome==""&&Released==0:SettledUnix>=At&&Outcome is "full" or "partial" or "expired");
}

// Facts have no spending authority. An order needs a willing local sponsor and an executable route.
internal sealed record DirectorNeed(DirectorGoalKind Kind,string Trigger,string Incident,string Sponsor="",
    ulong Market=0,string Destination="",long Until=long.MaxValue,IReadOnlySet<uint>? Goods=null,string SponsorPower="")
{
    // The strategy lab passes a committed week. A proposal alone conveys no authority to spend,
    // and a claim never makes its executor the owner of a local port.
    internal static IEnumerable<DirectorNeed> FromCampaign(Week week,SystemEconomy here,long epoch,long now)
    {
        if(week.Start<0||week.End-week.Start!=7||now<epoch+week.Start*86400L||now>=epoch+week.End*86400L)yield break;
        var system=here.Address.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach(var petition in week.Goals.Where(g=>g.System==system).Distinct())
        {
            if(petition.Power.Length==0||petition.Executor.Length==0
                ||week.Claims.FirstOrDefault(c=>c.System==system&&c.Power==petition.Power&&c.Executor==petition.Executor
                    &&c.Kind is "defend" or "attack"&&c.Cost>0&&c.Effort>0) is not {} mandate
                ||!week.Budgets.Any(b=>b.Power==petition.Power&&b.Spent>=mandate.Cost&&b.Reserve>=0))continue;
            var purpose=petition.Kind switch
            {
                "evacuation" when here.BgsConflicts.Any(c=>c.Status==BgsModel.Active&&c.Type is BgsModel.War or BgsModel.CivilWar)
                    =>DirectorGoalKind.CivilianRelief,
                "supply" when mandate.Kind=="defend"=>DirectorGoalKind.Preparation,
                "convoy" when mandate.Kind=="attack"=>DirectorGoalKind.Preparation,
                _=>(DirectorGoalKind?)null
            };
            if(purpose is null)continue;
            yield return new(purpose.Value,"campaign."+petition.Kind,
                WorldEventLog.Id("mandate",epoch,week.Start,system,petition.Power,mandate.Kind,petition.Executor),
                petition.Executor,Until:epoch+week.End*86400L,SponsorPower:petition.Power);
        }
    }

    internal static IEnumerable<DirectorNeed> Local(SystemEconomy system,NativeThargoidWar.WarSystem? front,
        IEnumerable<NativeMission> missions,long now)
    {
        if(front is {Phase:NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion or NativeThargoidWarPhase.Controlled})
            yield return new(DirectorGoalKind.AntiXeno,"ax."+front.Phase,WorldEventLog.Id("front",system.Address,front.Phase,front.Modified));

        foreach(var mission in missions.OrderBy(value=>value.MissionId))
        {
            var offer=mission.Offer;
            if(offer.Family!="LongDistanceExpedition"||mission.State!=0||mission.MissionId==0
                ||mission.Accepted<=0||mission.Accepted>now||now-mission.Accepted>=86400||offer.Expiry<=now
                ||offer.GiverSystem!=system.Address||offer.GiverMarket==0||!double.IsFinite(offer.DistanceLy)||offer.DistanceLy<1000
                ||string.IsNullOrWhiteSpace(offer.DestinationSystemName)||NativeMissionFailureChain.Done(mission))continue;
            yield return new(DirectorGoalKind.Expedition,"expedition.accepted",WorldEventLog.Id("mission",mission.MissionId,mission.Accepted),
                Market:offer.GiverMarket,Destination:offer.DestinationSystemName,Until:offer.Expiry);
        }

        foreach(var faction in system.Factions.OrderBy(value=>value.Name,StringComparer.Ordinal))
        foreach(var state in faction.ActiveStates.Append(faction.State).Select(MarketModel.NormalizeState).Distinct().Order(StringComparer.Ordinal))
        {
            var kind=state switch
            {
                "naturaldisaster" or "famine" or "outbreak" or "blight" or "drought" or "infrastructurefailure"=>DirectorGoalKind.Disaster,
                "pirateattack" or "terroristattack"=>DirectorGoalKind.CivilianRelief,
                _=>(DirectorGoalKind?)null
            };
            if(kind.HasValue)yield return new(kind.Value,"bgs."+state,WorldEventLog.Id("state",system.Address,state,faction.Name),faction.Name,
                Goods:DirectorGoalFactory.ReliefGoods(kind.Value,state));
        }

        foreach(var war in system.BgsConflicts.Where(c=>c.Type is BgsModel.War or BgsModel.CivilWar
            &&c.Status is BgsModel.Pending or BgsModel.Active&&c.A!=c.B&&!string.IsNullOrWhiteSpace(c.A)&&!string.IsNullOrWhiteSpace(c.B)))
        {
            var sides=new[]{war.A,war.B}.Order(StringComparer.Ordinal).ToArray();
            var incident=WorldEventLog.Id("conflict",system.Address,war.Type,sides[0],sides[1],war.ActiveSinceUnix);
            if(war.Status==BgsModel.Active)
                yield return new(DirectorGoalKind.CivilianRelief,"war.civilians",incident);
            foreach(var side in sides)
                yield return war.Status==BgsModel.Active
                    ?new(DirectorGoalKind.FactionAid,"war.active",incident,side)
                    :new(DirectorGoalKind.Preparation,"war.pending",incident,side);
        }
    }
}
