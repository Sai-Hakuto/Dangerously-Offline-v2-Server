namespace DangerouslyOffline.Core.Economy.DirectorV2;

// One obligation per (market, commodity). Edition memory belongs to the caller and is restored independently.
internal sealed record Obligation(string Id,long Opened,long Due,int Target,bool Export,string Node)
{
    public int Done {get;init;}
    public int Ordinal {get;init;}
    public bool Extension {get;init;}
    public bool RestartApproved {get;init;}
    public bool SupplyReported {get;init;}
    public bool ProgressReported {get;init;}
    public bool ShutdownReported {get;init;}
    public bool Recovered {get;init;}
    public CargoReceipt[] Receipts {get;init;}=[];
    public int Remaining=>Target-Done;
}
internal sealed record MarketArc(MarketSite Site)
{
    public MarketReading? Last {get;init;}
    public Obligation? Active {get;init;}
    // Closing procurement does not establish that the line restarted.
    public Obligation? AwaitingOutput {get;init;}
    public long QuietUntil {get;init;}
    public bool LastWasExport {get;init;}
}
internal sealed record MarketStep(MarketArc State,StoryChange[] Changes,int Accepted,bool Replay=false);

// The engine matches an explicit need only. It cannot count an unrelated trade or mint a second claim.
internal static class MarketStories
{
    internal const long Day=86400;
    private const int MaximumReceipts=256;

    // Conditions, consequences and news are separate. The first matching guard owns the transition.
    internal sealed record Edge(string Name,Func<Context,bool> When,string Next,Beat? Report,ActionKind Action);
    internal readonly record struct Context(MarketReading Reading,MarketSite Site,Obligation Order)
    {
        internal bool Due=>Reading.At>=Order.Due;
        internal bool Full=>Order.Done==Order.Target;
        internal bool Partial=>4L*Order.Done>=Order.Target;
        internal bool CanRestart=>5L*Order.Done>=3L*Order.Target&&Site.Industrial&&!Order.Export;
    }
    internal static readonly Edge[] Outcomes=
    [
        new("output.restored",c=>c.Order.ShutdownReported&&!c.Order.Recovered&&!c.Reading.Halted&&c.Reading.Output>0,
            "recovery",Beat.Recovered,ActionKind.Observe),
        new("plant.stopped",c=>!c.Due&&!c.Order.ShutdownReported&&c.Reading.Halted,
            "shutdown",Beat.Collapse,ActionKind.Observe),
        new("line.authorised",c=>!c.Due&&c.CanRestart&&c.Reading.Halted&&!c.Order.RestartApproved,
            "restart",Beat.Restart,ActionKind.RestartLine),
        new("order.filled",c=>c.Full&&!c.Order.SupplyReported,
            "verification",Beat.Supplied,ActionKind.VerifyOutput),
        new("order.settled",c=>c.Full&&(!c.Reading.Halted||c.Due),
            "closed",null,ActionKind.StandDown),
        new("stock.balanced",c=>!c.Full&&!c.Reading.Halted&&
            (c.Order.Export?c.Reading.StockDelta is <=0:c.Reading.StockDelta is >=0),
            "closed",Beat.Balanced,ActionKind.StandDown),
        new("order.partial",c=>!c.Due&&!c.Full&&c.Partial&&!c.Order.ProgressReported,
            "in-progress",Beat.Partial,ActionKind.Observe),
        new("appeal.extended",c=>!c.Full&&c.Due&&c.Partial&&!c.Order.Extension&&!c.Order.Export&&c.Reading.At<c.Order.Due+2*Day,
            "extension",Beat.Rationing,ActionKind.Extend),
        new("appeal.expired",c=>!c.Full&&c.Due,
            "closed",Beat.Unresolved,ActionKind.StandDown)
    ];

    internal static ActionBlock? OrderFor(MarketArc state,long at)
    {
        if(state.Active is not {} order||at>=order.Due||at<=state.Last?.At||order.Remaining==0)return null;
        return new(order.Export?ActionKind.Collect:ActionKind.Deliver,order.Id,state.Site.Market,state.Site.Goods,order.Remaining,order.Due);
    }

    internal static MarketStep Observe(MarketArc state,MarketReading input)
    {
        if(input.At<0||input.At>long.MaxValue-32*Day||input.Shortage<0||input.Surplus<0||input.Output<0||
           input.Shortage>0&&input.Surplus>0||input.Halted&&input.Output!=0)
            throw new InvalidDataException("Inconsistent market observation.");
        if(state.Last is {} last&&input.At<=last.At)
            return input==last?new(state,[],0,true):throw new InvalidDataException("Late or conflicting market observation.");

        var site=state.Site;
        var order=state.Active;
        int accepted=0;
        var changes=new List<StoryChange>();
        if(state.AwaitingOutput is {} watch&&!input.Halted&&input.Output>0)
        {
            var voice=site.Spokesperson;
            var news=new Bulletin(watch.Id,watch.Ordinal+1,input.At,Beat.Recovered,site.SystemName,site.Venue,
                "","",site.Goods,site.GoodsRu,0,0,voice.Name,voice.Female,voice.Character);
            changes.Add(new(watch.Id,watch.Ordinal+1,input.At,"monitor","output.confirmed","closed","measured.output",
                watch.Target,watch.Done,watch.Done,news));
            state=state with{AwaitingOutput=null};
        }
        void Transition(Obligation current,string edge,string node,long at,string cause,int done,Beat? beat)
        {
            var next=current with{Node=node,Ordinal=current.Ordinal+1,Done=done};
            var voice=site.Spokesperson;
            var report=beat is {} b?new Bulletin(next.Id,next.Ordinal,at,b,site.SystemName,site.Venue,"","",site.Goods,
                site.GoodsRu,next.Target,done,voice.Name,voice.Female,voice.Character,Export:next.Export):null;
            changes.Add(new(next.Id,next.Ordinal,at,current.Node,edge,node,cause,next.Target,current.Done,done,report));
            order=next;
        }
        if(input.Receipt is {} r)
        {
            if(r.Tonnes<=0||string.IsNullOrWhiteSpace(r.Id)||r.Id.Length>128||r.Market!=site.Market||r.Goods!=site.Goods)
                throw new InvalidDataException("Invalid cargo receipt.");
            if(order!=null&&r.NeedId==order.Id)
            {
                if(order.Receipts.FirstOrDefault(o=>o.Id==r.Id) is {} older)
                {
                    if(older!=r)throw new InvalidDataException("Changed cargo receipt.");
                }
                else if(input.At<order.Due&&r.Export==order.Export&&order.Done<order.Target)
                {
                    if(order.Receipts.Length>=MaximumReceipts)throw new InvalidDataException("Receipt limit exceeded.");
                    accepted=Math.Min(order.Remaining,r.Tonnes);
                    Transition(order with{Receipts=[..order.Receipts,r]},order.Export?"cargo.collected":"cargo.accepted",
                        order.Node,input.At,r.Id,order.Done+accepted,null);
                }
            }
        }

        var export=input.Surplus>0;
        var pressure=Math.Max(input.Shortage,input.Surplus);
        if(order is null&&state.AwaitingOutput is null&&pressure>0&&(input.At>=state.QuietUntil||state.LastWasExport!=export))
        {
            var id=WorldEventLog.Id("need",site.SystemId,site.Market,site.Goods,input.At);
            var root=new Obligation(id,input.At,input.At+3*Day,pressure,export,"market");
            Transition(root,export?"surplus.open":"shortage.open",export?"collection":"supply",input.At,input.Trigger,0,
                export?Beat.Surplus:Beat.Shortage);
        }

        // A fully supplied but halted plant needs fresh evidence of output. A timeout never implies a restart.
        for(int guard=0;order!=null;guard++)
        {
            if(guard>=Outcomes.Length)throw new InvalidDataException("Cyclic market transitions.");
            var c=new Context(input,site,order);
            var edge=Outcomes.FirstOrDefault(e=>e.When(c));
            if(edge is null)break;
            var updated=edge.Action switch
            {
                ActionKind.RestartLine=>order with{RestartApproved=true},
                ActionKind.VerifyOutput=>order with{SupplyReported=true},
                ActionKind.Extend=>order with{Extension=true,Due=order.Due+2*Day},
                ActionKind.Observe when edge.Report==Beat.Partial=>order with{ProgressReported=true},
                ActionKind.Observe when edge.Report==Beat.Collapse=>order with{ShutdownReported=true},
                ActionKind.Observe when edge.Report==Beat.Recovered=>order with{Recovered=true},
                _=>order
            };
            var watchOutput=edge.Action==ActionKind.StandDown&&updated.ShutdownReported&&!updated.Recovered;
            Transition(updated,edge.Name,watchOutput?"monitor":edge.Next,input.At,edge.Action.ToString(),updated.Done,edge.Report);
            if(edge.Action==ActionKind.StandDown)
            {
                state=state with{QuietUntil=input.At+7*Day,LastWasExport=updated.Export,
                    AwaitingOutput=watchOutput?order! with{Receipts=[]}:null};
                order=null;
            }
        }
        return new(state with{Active=order,Last=input},changes.ToArray(),accepted);
    }
}
