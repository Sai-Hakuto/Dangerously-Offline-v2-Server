using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// State-borne events (docs/EVENT-DIRECTOR-SPEC.md 4.2): decorates the live state schedule. The director may set Pirate Attack, Outbreak, Infrastructure Failure, Public Holiday and, at crisis tier
/// only, Natural Disaster (owner decision 8) on the controlling faction, for the event's window, when the faction's event lane is free for the whole window and its recovery. No pending
/// phase (S5: no warning). The state applies at once in documents and news; a market counts it from its own next re-price window (<see cref="MarketModel.PricedStates"/>).
/// A busy lane, or a tier below the kind's minimum, leaves the event commodity-borne (<see cref="DirectorShocks"/> applies its market effect). Enabled by <c>online.director.states</c> with
/// <c>online.economy.liveStates</c>. Never writes a BGS-managed state, a slider or an influence.
/// </summary>
internal sealed class DirectorStateSource(ILiveStateSource inner,NativeDirector director,BgsOptions? bgs=null):ILiveStateSource
{
    private readonly BgsOptions bgs=bgs??BgsOptions.Default;
    /// <summary>The window a market may lag behind a state's end (the longest re-price period, hours).</summary>
    private const int WindowTailHours=7;
    /// <summary>The state an event sets on this system, or null (commodity-borne). Reads the undecorated schedule only (no self-reading, 4.2).</summary>
    private DirectorStateMark? Mark(DirectorEvent item,SystemEconomy system)
    {
        if(item.Kind.State.Length==0||!DirectorKindTable.MaySetState(item.Kind.State,item.Kind.StateMinTier,item.Tier)||system.ControllingFaction is not {} controller)return null;
        var kind=LiveStateSchedule.Kind(item.Kind.State);
        if(kind is null)return null;
        var until=item.End+director.Options.RecoveringHours*3600L;
        for(var at=item.Onset;;at+=12*3600)
        {
            var probe=Math.Min(at,until);
            if(inner.Phases(system,probe).Any(phase=>phase.Faction==controller.Name&&phase.Lane==LiveLane.Event))return null;
            if(probe>=until)break;
        }
        return new(item.Id,controller.Name,kind.Code,kind.Label,item.Onset,item.End);
    }
    private List<(DirectorEvent Event,DirectorStateMark Mark)> Borne(SystemEconomy system,long now)
    {
        var tail=director.Options.RecoveringHours+WindowTailHours;
        var found=new List<(DirectorEvent,DirectorStateMark)>();
        foreach(var item in director.OfSystem(system.Address,now,tail))
            if(item.Kind.State.Length>0&&Mark(item,system) is {} mark)found.Add((item,mark));
        return found;
    }
    public SystemEconomy Apply(SystemEconomy system,long nowUnix)
    {
        var applied=inner.Apply(system,nowUnix);
        var borne=Borne(system,nowUnix);
        if(borne.Count==0||applied.ControllingFaction is not {} controller)return applied;
        var marks=borne.Where(entry=>nowUnix<entry.Mark.End+WindowTailHours*3600L).Select(entry=>entry.Mark).ToArray();
        var active=borne.Where(entry=>nowUnix>=entry.Mark.Onset&&nowUnix<entry.Mark.End).Select(entry=>entry.Mark.Label).Distinct(StringComparer.Ordinal).ToArray();
        var recovering=borne.Where(entry=>nowUnix>=entry.Mark.End&&nowUnix<entry.Mark.End+director.Options.RecoveringHours*3600L).Select(entry=>entry.Mark.Label).Distinct(StringComparer.Ordinal).ToArray();
        if(marks.Length==0&&active.Length==0&&recovering.Length==0)return applied;
        var primary=MarketModel.NormalizeState(controller.State) is "" or "none"&&active.Length>0?active[0]:controller.State;
        var next=controller with{State=primary,ActiveStates=Append(controller.ActiveStates,active),RecoveringStates=Append(controller.RecoveringStates,recovering)};
        var markets=applied.Markets.Select(market=>(market.ControllingFaction.Length>0?market.ControllingFaction:controller.Name)==controller.Name
            &&!string.Equals(market.ControllingFactionState,primary,StringComparison.Ordinal)?market with{ControllingFactionState=primary}:market).ToArray();
        var stamp=Math.Max(applied.BgsStamp,borne.Select(entry=>entry.Mark).SelectMany(mark=>new[]{mark.Onset,mark.End}).Where(at=>at<=nowUnix).DefaultIfEmpty(0).Max());
        return applied with{Factions=applied.Factions.Select(faction=>faction.Name==controller.Name?next:faction).ToArray(),ControllingFaction=next,Markets=markets,BgsStamp=stamp,DirectorStates=marks};
    }
    private static string[] Append(IReadOnlyList<string> list,string[] extra)=>[..list,..extra.Where(value=>!list.Contains(value,StringComparer.OrdinalIgnoreCase))];
    public IReadOnlyList<LiveStatePhase> Phases(SystemEconomy system,long nowUnix)
    {
        var phases=inner.Phases(system,nowUnix).ToList();
        foreach(var (_,mark) in Borne(system,nowUnix))
        {
            var kind=LiveStateSchedule.Kind(mark.Code)!;
            if(nowUnix>=mark.Onset&&nowUnix<mark.End)phases.Add(new(mark.Faction,kind.Code,kind.Label,kind.Lane,"active",BgsModel.TickOf(system.Address,mark.Onset,bgs),BgsModel.TickOf(system.Address,mark.End,bgs)+1));
            else if(nowUnix>=mark.End&&nowUnix<mark.End+director.Options.RecoveringHours*3600L)
                phases.Add(new(mark.Faction,kind.Code,kind.Label,kind.Lane,"recovering",BgsModel.TickOf(system.Address,mark.End,bgs),BgsModel.TickOf(system.Address,mark.End+director.Options.RecoveringHours*3600L,bgs)+1));
        }
        return phases;
    }
    /// <summary>The schedule's rule, and a state-borne event holds its lane through its recovery: a live impact state (online.economy.liveImpact) does not start under it.</summary>
    public bool LaneFree(SystemEconomy system,string faction,LiveLane lane,long tick)
    {
        if(!inner.LaneFree(system,faction,lane,tick))return false;
        var at=BgsModel.TickUnix(system.Address,tick,bgs);
        return Borne(system,at).All(entry=>entry.Mark.Faction!=faction||LiveStateSchedule.Kind(entry.Mark.Code)?.Lane!=lane||at>=entry.Mark.End+director.Options.RecoveringHours*3600L);
    }
    /// <summary>The schedule's key, combined with the hour of the last director transition of this system (0: none, the schedule's own key): a built document is rebuilt at onset and end, never before (8.6).</summary>
    public long Signature(ulong address,long nowUnix)
    {
        var last=0L;
        foreach(var item in director.OfSystem(address,nowUnix,director.Options.RecoveringHours+WindowTailHours))
        {
            if(item.Kind.State.Length==0||!DirectorKindTable.MaySetState(item.Kind.State,item.Kind.StateMinTier,item.Tier))continue;
            foreach(var at in new[]{item.Onset,item.End,item.End+director.Options.RecoveringHours*3600L})if(at<=nowUnix&&at>last)last=at;
        }
        return last==0?inner.Signature(address,nowUnix):inner.Signature(address,nowUnix)^(last/3600L<<32);
    }
}
