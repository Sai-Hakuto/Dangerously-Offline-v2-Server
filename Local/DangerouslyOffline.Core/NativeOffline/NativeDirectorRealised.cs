using System.Runtime.InteropServices;
using System.Globalization;
using System.Security.Cryptography;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The stored near-commander layer of the event director (docs/EVENT-DIRECTOR-SPEC.md 3.3, 3.4, 4.5, 5; server.json <c>online.director.realised</c>, needs <c>enabled</c> and <c>markets</c>; off: this
/// object does not exist). Events near active commanders, player relief, early end and twists. It writes <see cref="DatabaseState.Director"/> inside the transaction that caused the change, so relief
/// commits with the sale that earned it. Reads outside a transaction use an immutable snapshot; as for the BGS, a snapshot published before a commit that then fails is reparsed from the state's token.
/// Never spawns ships or signal sources (spec 0.1) and never sets a faction state: a stored event is not read by <see cref="DirectorStateSource"/>, so it stays a commodity shock (owner decision 10).
/// </summary>
internal sealed partial class NativeDirectorRealised(NativeDirector owner):IDirectorEventLayer
{
    /// <summary>A market window is at most six hours by default; one commit per hour keeps every window's reading.</summary>
    internal const int MaxCommits=8;
    private const double EscalateScale=1.5,TwistStartShare=0.25,TwistSpanShare=0.5;
    private const long RetainSeconds=86_400;
    private const ulong DrawSalt=0x46_4F43_5553UL,SeveritySalt=0x46_5345_56UL,RingSalt=0x46_5249_4EUL,SystemSalt=0x46_5359_53UL,ShapeSalt=0x46_5348_50UL,DurationSalt=0x46_4455_52UL,TwistSalt=0x54_5749_53UL,TwistTimeSalt=0x54_5449_4DUL,SeedSalt=0x46_5345_44UL;

    private sealed record Snapshot(string Token,long Hour,DirectorStored[] Rows,HashSet<string> Held,DirectorPaceEntry[] History,string[] StartedWars);
    private sealed class Work(Snapshot from)
    {
        public long Hour=from.Hour;
        public readonly List<DirectorStored> Rows=[..from.Rows];
        public readonly List<DirectorPaceEntry> History=[..from.History];
        public readonly SortedSet<string> StartedWars=new(from.StartedWars,StringComparer.Ordinal);
        public List<(DirectorSystem Here,char Kind)> Anchors=[];
        public List<DirectorSystem> Commanders=[];
        public bool Dirty;
    }
    private volatile Snapshot snapshot=new("",0,[],new(StringComparer.Ordinal),[],[]);
    private long revision;
    private DatabaseState? bound;
    private DirectorOptions Options=>owner.Options;

    // ------------------------------------------------------------------ the event layer

    public long Revision=>Interlocked.Read(ref revision);
    public bool Holds(string id)=>snapshot.Held.Contains(id);
    public IEnumerable<DirectorEvent> Running(DirectorCell cell,long unix)
    {
        foreach(var row in snapshot.Rows)if(row.Event.Cell==cell&&row.Event.Running(unix))yield return row.Event;
    }
    /// <summary>Every stored event, oldest first (news reads the ended ones too).</summary>
    internal IReadOnlyList<DirectorStored> Rows=>snapshot.Rows;

    // ------------------------------------------------------------------ transactions

    private Snapshot Sync(DatabaseState state,DirectorEventView view)
    {
        var current=snapshot;var token=state.DirectorRevision??"";
        if(current.Token==token)return current;
        var background=view.Background;
        var data=state.Director is {} element?DirectorStoreCodec.Read(element,background.Table,background.Galaxy.Find,background.TierOf,Options.CellLy):DirectorStoreData.Empty;
        Interlocked.Increment(ref revision);
        return snapshot=new(token,data.Hour,data.Rows.ToArray(),data.Rows.Select(row=>row.Event.Id).ToHashSet(StringComparer.Ordinal),data.History.ToArray(),data.StartedWars.ToArray());
    }
    private void Commit(DatabaseState state,Work work)
    {
        var rows=work.Rows.Select(row=>row.Scheduled()).ToArray();
        var history=work.History.TakeLast(Options.HistoryRing).ToArray();
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var wars=work.StartedWars.ToArray();
        state.Director=DirectorStoreCodec.Write(new(work.Hour,rows,history){StartedWars=wars});state.DirectorRevision=token;
        if(work.Dirty)Interlocked.Increment(ref revision);
        snapshot=new(token,work.Hour,rows,rows.Select(row=>row.Event.Id).ToHashSet(StringComparer.Ordinal),history,wars);
    }
    /// <summary>The first step of each game-data transaction: binds <paramref name="state"/> for the chat commands and runs the hourly tick (only the current hour: skipped hours are not back-filled, spec 3.3). Never throws.</summary>
    internal void Begin(DatabaseState state,long now,Func<IEnumerable<DirectorWar>>? wars=null,Func<ulong,bool>? observes=null)
    {
        bound=state;
        if(owner.View is not {} view)return;
        try
        {
            var current=Sync(state,view);
            var hour=Math.DivRem(now,3600).Quotient;
            if(hour<=current.Hour)return;
            var work=new Work(current){Hour=hour};
            Collect(work,state,view.Background.Galaxy,now);
            // Resolve pending chapters before retention cleanup. Never replay an entire missed campaign.
            if(wars is not null)AdvanceStories(work,view,now,wars(),observes);
            Prune(work,now);
            Twists(work,view,now,hour);
            Focus(work,view,now,hour);
            Commit(state,work);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","director","realised.tick.failed","The director's stored layer could not run its hour; retried with the next call.",exception:error);}
    }
    private static long NaturalEnd(DirectorEvent item)=>item.EarlyEnd>0?(item with{EarlyEnd=0}).End:item.End;
    private static void Prune(Work work,long now)
    {
        // A background event held here is pruned only after its natural end: earlier, the pure layer would serve it again.
        if(work.Rows.RemoveAll(row=>(row.Event.Origin=='b'?NaturalEnd(row.Event):row.Event.End)+RetainSeconds<=now)>0)work.Dirty=true;
    }
    /// <summary>The oldest row that may go: one that has ended and, for a background event, is past its natural end (-1: none). A row that has not started is never evicted.</summary>
    private static int Evictable(Work work,long now)=>work.Rows.FindIndex(row=>row.Event.End<=now&&(row.Event.Origin!='b'||NaturalEnd(row.Event)<=now));
    /// <summary>True when one more row can be stored (<see cref="Add"/> makes the room). Reads only: the row list keeps its order and indices until something is really added.</summary>
    private bool HasRoom(Work work,long now)=>work.Rows.Count<Options.MaxRealised||Evictable(work,now)>=0;
    private void Add(Work work,DirectorStored row,long now,bool pace=true)
    {
        if(work.Rows.Count>=Options.MaxRealised&&Evictable(work,now) is >=0 and var evicted)work.Rows.RemoveAt(evicted);
        work.Rows.Add(row);
        if(!pace){work.Dirty=true;return;}
        work.History.Add(new(row.Event.Kind.Id,row.Event.System,row.Event.Onset,row.Event.Tier));
        work.Dirty=true;
    }
    internal static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }
    private static double Unit(ulong key,long tick,ulong salt)=>LiveStateSchedule.Unit(key,tick,salt);

    // ------------------------------------------------------------------ near-commander events (3.3)

    private void Collect(Work work,DatabaseState state,DirectorGalaxy galaxy,long now)
    {
        foreach(var (_,account) in state.Accounts.OrderBy(pair=>pair.Key,StringComparer.Ordinal))
        {
            var last=NativeCarrierActivity.LastActivity(account);
            if(last<=0||now-last>Options.FocusActiveHours*3600L)continue;
            if(account.NativeSave is {} save&&galaxy.Find(save.Profile.CurrentSystem) is {} here){work.Anchors.Add((here,'c'));work.Commanders.Add(here);}
            foreach(var carrier in account.NativeFleetCarrier?.Owned.OrderBy(item=>item.Id).ToArray()??[])
                if(galaxy.Find(carrier.SystemAddress) is {} parked)work.Anchors.Add((parked,'k'));
        }
    }
    private void Focus(Work work,DirectorEventView view,long now,long hour)
    {
        // Anchors in one cell share one draw (3.3: co-op commanders in a cell count once).
        var cells=new SortedDictionary<long,(DirectorSystem Here,char Kind)>();
        foreach(var (here,kind) in work.Anchors)cells.TryAdd(DirectorCell.At(here.X,here.Y,here.Z,Options.CellLy).Key,(here,kind));
        foreach(var (here,kind) in cells.Values)Draw(work,view,here,kind,now,hour);
    }
    private void Draw(Work work,DirectorEventView view,DirectorSystem here,char anchor,long now,long hour)
    {
        var background=view.Background;
        var cell=DirectorCell.At(here.X,here.Y,here.Z,Options.CellLy);
        var key=background.FocusKey(cell);
        if(Unit(key,hour,DrawSalt)>=Options.FocusRatePerDay*background.Mood(cell,hour)/24)return;
        var severity=background.SeverityOf(Unit(key,hour,SeveritySalt));var tier=background.TierOf(severity);
        var ring=Unit(key,hour,RingSalt);
        var (low,high)=ring<Options.FocusRingHere?(-1.0,0.0):ring<Options.FocusRingHere+Options.FocusRingNear?(0.0,Options.FocusNearLy):(Options.FocusNearLy,Options.FocusRadiusLy);
        var members=RingMembers(work,view,here,low,high,now);
        if(members.Count==0)return;
        var span=CollectionsMarshal.AsSpan(members);
        var first=background.Picks(key,hour,tier,span).First;
        if(first<0)return;
        var kind=background.Table.Kinds[first];
        if(DirectorBackground.PickSystem(kind,tier,span,Unit(key,hour,SystemSalt)) is not {} target)return;
        var seed=Mix(key^Mix((ulong)hour)^SeedSalt^anchor);
        var item=Build("dir:"+seed.ToString("x16",CultureInfo.InvariantCulture),kind,target,(hour+1)*3600,severity,tier,seed,'f');
        if(!HasRoom(work,now)||!Fits(work,item,now)||!Paced(work,item,view.Background.Galaxy))return;
        Add(work,new DirectorStored{Event=item},now);
    }
    private DirectorEvent Build(string id,DirectorKind kind,DirectorSystem target,long onset,double severity,DirectorTier tier,ulong seed,char origin)
    {
        var hours=DirectorBackground.DurationOf(kind,Unit(seed,0,DurationSalt));
        var shape=DirectorBackground.PickShape(kind,Unit(seed,0,ShapeSalt));
        return new(id,kind,DirectorCell.At(target.X,target.Y,target.Z,Options.CellLy),target.Address,target.X,target.Y,target.Z,onset,hours,severity,tier,shape,seed,origin);
    }
    private List<DirectorSystem> RingMembers(Work work,DirectorEventView view,DirectorSystem here,double low,double high,long now)
    {
        var galaxy=view.Background.Galaxy;
        // The shared view still describes the previous commit while this hour adds chapters.
        var busy=work.Rows.Where(row=>row.Chapter!=null&&row.Event.End>now).Select(row=>row.Event.System).ToHashSet();
        foreach(var cell in galaxy.CellsNear(here.X,here.Y,here.Z,Options.FocusRadiusLy))
            foreach(var item in view.Running(cell,now))busy.Add(item.System);
        var members=new List<DirectorSystem>();
        if(low<0)
        {
            if(!busy.Contains(here.Address)&&!owner.Excludes(here.Address))members.Add(here);
            return members;
        }
        foreach(var cell in galaxy.CellsNear(here.X,here.Y,here.Z,high))
            foreach(ref readonly var member in galaxy.Members(cell))
            {
                if(member.Address==here.Address||busy.Contains(member.Address)||owner.Excludes(member.Address))continue;
                var distance=Distance(here.X,here.Y,here.Z,member.X,member.Y,member.Z);
                if(distance>low&&distance<=high)members.Add(member);
            }
        return members;
    }
    private static double Distance(float ax,float ay,float az,float bx,float by,float bz)
    {
        double dx=ax-bx,dy=ay-by,dz=az-bz;
        return Math.Sqrt(dx*dx+dy*dy+dz*dz);
    }
    /// <summary>S10: a cell's stored events that run or ended in the last day have not yet used up its realised budget (a candidate is not counted against itself, as in the background layer).</summary>
    private bool Fits(Work work,DirectorEvent item,long now)
    {
        var spent=work.Rows.Where(row=>row.Event.Cell==item.Cell&&row.Event.End+RetainSeconds>now).Sum(row=>Options.TierCost[(int)row.Event.Tier]);
        return spent<Options.CellBudgetPerDay*Options.FocusBudgetBonus;
    }
    /// <summary>The pace caps of 6.4, for every active commander the event would be near.</summary>
    private bool Paced(Work work,DirectorEvent item,DirectorGalaxy galaxy)
    {
        foreach(var commander in work.Commanders)
        {
            if(item.System==commander.Address&&work.History.Any(entry=>entry.System==item.System&&item.Onset-entry.Onset<Options.HerePaceHours*3600L))return false;
            if(item.Tier<DirectorTier.Notable||Distance(item.X,item.Y,item.Z,commander.X,commander.Y,commander.Z)>Options.PaceRadiusLy)continue;
            foreach(var entry in work.History)
            {
                if(entry.Tier<DirectorTier.Notable||galaxy.Find(entry.System) is not {} at||Distance(at.X,at.Y,at.Z,commander.X,commander.Y,commander.Z)>Options.PaceRadiusLy)continue;
                if(item.Onset-entry.Onset<Options.NotablePaceHours*3600L)return false;
                if(item.Tier>=DirectorTier.Major&&entry.Tier>=DirectorTier.Major&&item.Onset-entry.Onset<Options.MajorPaceHours*3600L)return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ player relief (4.5)

    /// <summary>A committed market trade: counts as relief of every event it answers (spec 4.5), in the transaction of the trade. Never throws; the trade itself is unaffected.</summary>
    internal void Relieve(DatabaseState state,NativeMarketServices.TradeFact trade)
    {
        if(trade.BlackMarket||trade.SearchRescue||trade.Units<=0||owner.View is not {} view||owner.MarketShocks is not {} shocks||!DirectorShocks.TradeGrade(trade.Market))return;
        try
        {
            var current=Sync(state,view);
            var now=trade.NowMs/1000;var window=trade.WindowMs/1000;
            Work? work=null;
            foreach(var hit in view.Hits(trade.System.Address,window))
            {
                var item=hit.Event;
                if(item.Force(window)<=0||now>=item.End)continue;
                if(item.Kind.Scope==DirectorScope.Market&&(item.System!=trade.System.Address||shocks.Target(item,trade.System,trade.Reference)?.MarketId!=trade.Market.MarketId))continue;
                if(!Answers(item,trade,shocks))continue;
                work??=new Work(current);
                AddRelief(work,item,trade,shocks,now);
            }
            if(work is {Dirty:true})Commit(state,work);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","director","relief.failed","A trade could not be counted as event relief; the trade itself is unaffected.",exception:error);}
    }
    /// <summary>A sale answers a shortage, a purchase a glut, and only for the goods the event moves at this market.</summary>
    private static bool Answers(DirectorEvent item,NativeMarketServices.TradeFact trade,DirectorShocks shocks)
    {
        for(var index=0;index<item.Kind.Effects.Count;index++)
        {
            var glut=item.Kind.Effects[index].Supply>0;
            if(glut==(trade.Kind==TradeKind.Buy)&&shocks.Goods(item,index,trade.Market,trade.System,trade.Reference).Contains(trade.Commodity))return true;
        }
        return false;
    }
    private void AddRelief(Work work,DirectorEvent item,NativeMarketServices.TradeFact trade,DirectorShocks shocks,long now)
    {
        var index=work.Rows.FindIndex(row=>row.Event.Id==item.Id);
        if(index<0)
        {
            // Promotion (3.3): the id and seed stay the pure candidate's. An event that may carry a faction state is not promoted: its relief waits for the live test of the state lever.
            if(item.Origin!='b'||owner.StateBorne(item)||!HasRoom(work,now))return;
            Add(work,new DirectorStored{Event=item},now,pace:false); // a promotion is not a new surprise: it does not count against the pace caps
            index=work.Rows.Count-1;
        }
        var row=work.Rows[index];
        AddUnits(work,index,row.Gap>0?row.Gap:GapOf(item,trade.Market,trade.System,trade.Reference,shocks),trade.Units,now);
    }
    /// <summary>One relief commit: adds <paramref name="units"/> to the event's counter, and ends it at the next window once relief reaches the owner's share (decision 6).</summary>
    private void AddUnits(Work work,int index,int gap,int units,long now)
    {
        var row=work.Rows[index];var item=row.Event;
        var total=(int)Math.Min(int.MaxValue-1L,(long)row.Units+units);
        var hour=Math.DivRem(now,3600).Quotient;
        var commits=row.Commits.ToList();
        if(commits.Count>0&&commits[^1].Hour==hour)commits[^1]=new(hour,total);else commits.Add(new(hour,total));
        if(commits.Count>MaxCommits)commits.RemoveRange(0,commits.Count-MaxCommits);
        var next=row with{Gap=gap,Commits=commits};
        // The early end takes effect at each market's next window (Force reads the window start).
        if(next.Relief>=Options.ResolveShare&&next.Event.EarlyEnd==0)next=next with{Event=next.Event with{EarlyEnd=Math.Max(item.Onset+1,now+1)},How='p'};
        work.Rows[index]=next.Scheduled();work.Dirty=true;
    }
    /// <summary>Spec 7: the relief target in tonnes, clamp(deficit × factor, min × tier scale, max × tier scale). The deficit is what the event moves at this market at full force.</summary>
    private int GapOf(DirectorEvent item,EconomyMarket market,SystemEconomy system,EconomyReference reference,DirectorShocks shocks)
    {
        var deficit=0.0;
        for(var index=0;index<item.Kind.Effects.Count;index++)
        {
            var effect=item.Kind.Effects[index];
            foreach(var good in shocks.Goods(item,index,market,system,reference))
                if(market.Row(good) is {} row)deficit+=(row.Supply*Math.Abs(effect.Supply)+row.Demand*Math.Max(0,effect.Demand))*item.Severity;
        }
        var scale=1<<(int)item.Tier;
        return (int)Math.Ceiling(Math.Clamp(deficit*Options.GapFactor,(double)Options.GapMin*scale,(double)Options.GapMax*scale));
    }
    /// <summary>The relief of a completed event mission (spec 4.5; phase 5): tonnes of a delivery, or mission kills as their share of the kill gap of the event's tier. Inside the turn-in's transaction. An event that has ended or been pruned takes nothing (the mission still pays). Never throws; the turn-in is unaffected.</summary>
    internal void RelieveByMission(DatabaseState state,string id,int tonnes,int kills,long now,Func<ulong,SystemEconomy?> systems)
    {
        if(owner.View is not {} view||owner.MarketShocks is not {} shocks)return;
        try
        {
            var work=new Work(Sync(state,view));
            var index=work.Rows.FindIndex(row=>row.Event.Id==id);
            if(index<0||!work.Rows[index].Event.Running(now))return;
            var row=work.Rows[index];var item=row.Event;
            var gap=row.Gap>0?row.Gap:MissionGap(item,shocks,systems);
            var units=tonnes>0?tonnes:(int)Math.Ceiling(gap*(double)kills/Options.MissionKillGap[(int)item.Tier]);
            if(units<=0)return;
            AddUnits(work,index,gap,units,now);
            Commit(state,work);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","director","mission.relief.failed","A completed event mission could not be counted as relief; the turn-in itself is unaffected.",exception:error);}
    }
    private int MissionGap(DirectorEvent item,DirectorShocks shocks,Func<ulong,SystemEconomy?> systems)
    {
        var reference=NativeMissionCommodities.Reference;
        var floor=Options.GapMin*(1<<(int)item.Tier);
        if(systems(item.System) is not {} system)return floor;
        var market=item.Kind.Scope==DirectorScope.Market?shocks.Target(item,system,reference):system.Markets.FirstOrDefault(DirectorShocks.TradeGrade);
        return market is null?floor:GapOf(item,market,system,reference,shocks);
    }

    // ------------------------------------------------------------------ twists (S8, 3.4)

    private void Twists(Work work,DirectorEventView view,long now,long hour)
    {
        // By id: an eviction made room for a child in this loop moves the list. A child added here twists in a later hour.
        foreach(var id in work.Rows.Select(row=>row.Event.Id).ToArray())
        {
            var index=work.Rows.FindIndex(row=>row.Event.Id==id);
            if(index<0)continue;
            var row=work.Rows[index];var item=row.Event;
            if(row.Chapter is not null||row.Twist!=0||row.Reversed||row.Depth>=Options.ChainDepthMax||item.Origin=='d'||item.Kind.Twists.Count==0||!item.Running(now))continue;
            if(now<item.Onset+(long)(item.DurationHours*3600*(TwistStartShare+TwistSpanShare*Unit(item.Seed,0,TwistTimeSalt))))continue;
            var relief=row.Relief;
            var draw=Unit(item.Seed,1,TwistSalt);
            var reach=0.0;
            foreach(var twist in item.Kind.Twists)
            {
                reach+=twist.Chance;
                if(draw<reach*(1-relief)){Apply(work,index,twist,view,now,hour,forced:false);break;}
            }
        }
    }
    /// <summary>
    /// Applies a twist from the next hour boundary (never inside a running window). A twist that needs a new event but does not fit the budget, the pace caps, the storage bound or the kind's preconditions
    /// degrades to an aftershock (3.4). <paramref name="forced"/>: a developer twist, which bypasses the budget and the pace caps. Returns the outcome that happened.
    /// </summary>
    private DirectorTwistKind Apply(Work work,int index,DirectorTwist twist,DirectorEventView view,long now,long hour,bool forced)
    {
        var row=work.Rows[index];var item=row.Event;
        var from=(hour+1)*3600;
        var outcome=twist.Kind;
        var child=outcome is DirectorTwistKind.Escalate or DirectorTwistKind.Reverse or DirectorTwistKind.Spread?Child(row,twist,from,view):null;
        if(outcome is DirectorTwistKind.Escalate or DirectorTwistKind.Reverse or DirectorTwistKind.Spread&&(child is null||!HasRoom(work,now)||!forced&&(!Fits(work,child.Event,now)||!Paced(work,child.Event,view.Background.Galaxy))))
        {outcome=DirectorTwistKind.Aftershock;child=null;}
        var next=row with{Twist=1+(int)outcome,TwistAt=from};
        switch(outcome)
        {
            case DirectorTwistKind.Reverse or DirectorTwistKind.Resolve:
                next=next with{Event=item with{EarlyEnd=Math.Max(item.Onset+1,from)},How='t'};break;
            case DirectorTwistKind.Aftershock:
                next=next with{Event=item with{Aftershock=from}};break;
        }
        // The parent first, while its index holds; the add below may evict an older, ended row.
        work.Rows[index]=next;work.Dirty=true;
        if(child is not null)Add(work,child,now,pace:!forced);
        return outcome;
    }
    private DirectorStored? Child(DirectorStored row,DirectorTwist twist,long onset,DirectorEventView view)
    {
        var parent=row.Event;var background=view.Background;
        if(background.Galaxy.Find(parent.System) is not {} here)return null;
        var seed=Mix(parent.Seed^Mix((ulong)twist.Kind+1)^TwistSalt);
        var severity=parent.Severity;var kind=parent.Kind;var target=here;var goodsSeed=seed;
        switch(twist.Kind)
        {
            case DirectorTwistKind.Escalate:
                if(twist.Into.Length==0)severity=Math.Min(1,severity*EscalateScale);
                else if(background.Table.Find(twist.Into) is {} into)kind=into;else return null;
                break;
            case DirectorTwistKind.Reverse:
                if(background.Table.Reversed(parent.Kind.Id) is not {} flipped)return null;
                kind=flipped;goodsSeed=parent.Seed;
                break;
            case DirectorTwistKind.Spread:
                if(Neighbour(view,here,kind,parent.Tier,seed) is not {} neighbour)return null;
                target=neighbour;
                break;
        }
        var tier=background.TierOf(severity);
        if(!DirectorBackground.Eligible(kind,target,tier)&&twist.Kind!=DirectorTwistKind.Reverse)return null;
        var built=Build("dir:"+seed.ToString("x16",CultureInfo.InvariantCulture),kind,target,onset,severity,tier,goodsSeed,'t');
        // In the same system the follow-up stays at the parent's station; a spread names none and takes its own hashed pick.
        if(target.Address==parent.System)built=built with{TargetMarket=parent.TargetMarket};
        return new DirectorStored{Event=built,Depth=row.Depth+1,Parent=parent.Id,Reversed=twist.Kind==DirectorTwistKind.Reverse};
    }
    private DirectorSystem? Neighbour(DirectorEventView view,DirectorSystem here,DirectorKind kind,DirectorTier tier,ulong seed)
    {
        var galaxy=view.Background.Galaxy;
        var near=new List<DirectorSystem>();
        foreach(var cell in galaxy.CellsNear(here.X,here.Y,here.Z,Options.SpreadLy))
            foreach(ref readonly var member in galaxy.Members(cell))
                if(member.Address!=here.Address&&!owner.Excludes(member.Address)&&Distance(here.X,here.Y,here.Z,member.X,member.Y,member.Z)<=Options.SpreadLy)near.Add(member);
        return DirectorBackground.PickSystem(kind,tier,CollectionsMarshal.AsSpan(near),Unit(seed,0,SystemSalt));
    }

    // ------------------------------------------------------------------ developer commands (inside the chat command's transaction)

    /// <summary>Stores a developer spawn in the state bound by <see cref="Begin"/>; false: no transaction is bound or the bound is full.</summary>
    internal bool Store(DirectorEvent item,long now)
    {
        if(bound is not {} state||owner.View is not {} view)return false;
        var work=new Work(Sync(state,view));
        if(!HasRoom(work,now))return false;
        Add(work,new DirectorStored{Event=item},now,pace:false); // a developer spawn is a test aid: it does not hold back the player's surprises
        Commit(state,work);
        return true;
    }
    private int Find(List<DirectorStored> rows,string id)=>rows.FindIndex(row=>row.Event.Id==id||row.Event.Id.EndsWith(id,StringComparison.Ordinal));
    /// <summary>Ends a stored event (its id or last characters) at the next window of each market. False: no such event.</summary>
    internal bool End(string id,long now)
    {
        if(bound is not {} state||owner.View is not {} view)return false;
        var work=new Work(Sync(state,view));
        var index=Find(work.Rows,id);
        if(index<0)return false;
        var row=work.Rows[index];
        work.Rows[index]=row with{Event=row.Event with{EarlyEnd=Math.Max(row.Event.Onset+1,now)},How='d'};work.Dirty=true;
        Commit(state,work);
        return true;
    }
    /// <summary>A developer twist: the kind's first row (or the named outcome, even one the kind's table lacks). Null: no such event, or it has already twisted, is a reversal, or is at the depth bound; otherwise the outcome that happened (an aftershock if it could not be built).</summary>
    internal DirectorTwistKind? ForceTwist(string id,DirectorTwistKind? wanted,long now)
    {
        if(bound is not {} state||owner.View is not {} view)return null;
        var work=new Work(Sync(state,view));
        var index=Find(work.Rows,id);
        if(index<0)return null;
        var row=work.Rows[index];
        if(row.Chapter is not null||row.Twist!=0||row.Reversed||row.Depth>=Options.ChainDepthMax||!row.Event.Running(now))return null;
        var twist=wanted is {} kind?row.Event.Kind.Twists.FirstOrDefault(item=>item.Kind==kind)??new DirectorTwist(kind,1):row.Event.Kind.Twists.FirstOrDefault()??new DirectorTwist(DirectorTwistKind.Aftershock,1);
        var outcome=Apply(work,index,twist,view,now,Math.DivRem(now,3600).Quotient,forced:true);
        Commit(state,work);
        return outcome;
    }
}
