using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The mission side of the event director (docs/EVENT-DIRECTOR-SPEC.md 4.4 and 4.5, phase 5; server.json <c>online.director.missions</c>, needs <c>realised</c>; off: this object does not exist and every path is as before).
/// Lists the stored events boards may offer for and takes the relief of a completed event mission. Only events of the realised layer (near commanders, twists, developer spawns): a promoted background event is not offered.
/// </summary>
internal sealed class NativeDirectorMissions(NativeDirector owner,NativeDirectorRealised realised)
{
    private const int MaximumQueued=64;
    private readonly Lock gate=new();
    private readonly List<(string Id,int Tonnes,int Kills)> queued=[];
    internal DirectorShocks? MarketShocks=>owner.MarketShocks;

    /// <summary>The realised events running at <paramref name="now"/>, oldest first.</summary>
    internal IReadOnlyList<DirectorEvent> Events(long now)=>realised.Rows.Where(row=>row.Event.Origin!='b'&&row.Event.Running(now)).Select(row=>row.Event).ToArray();
    /// <summary>True while the event an offer was made for still runs (an ended event's offers leave the board; an accepted mission keeps its terms).</summary>
    internal bool Running(string id,long now)=>realised.Rows.Any(row=>row.Event.Id==id&&row.Event.Running(now));
    /// <summary>A completed event mission, inside the turn-in (spec 4.5). A delivery counts its tonnes; mission kills count against the spec's kill gap (POLICY: an assassination or a salvage counts as <see cref="DirectorOptions.MissionTargetKills"/> kills). Applied by <see cref="Drain"/>.</summary>
    internal void HandedIn(NativeMissionOffer offer)
    {
        if(offer.Event is not {Length:>0} id)return;
        var tonnes=offer.Family=="Delivery"?offer.CargoQuantity:0;
        var kills=offer.Family switch{"Massacre"=>offer.KillCount,"Assassinate" or "Salvage"=>owner.Options.MissionTargetKills,_=>0};
        if(tonnes<=0&&kills<=0)return;
        lock(gate)if(queued.Count<MaximumQueued)queued.Add((id,tonnes,kills));
    }
    /// <summary>Applies the queued hand-ins to the event layer at the end of the mission's transaction (a throwing call discards the state, and the queue is emptied either way), so relief commits with the turn-in's credits.</summary>
    internal void Drain(DatabaseState state,long now,Func<ulong,SystemEconomy?> systems)
    {
        (string Id,int Tonnes,int Kills)[] items;
        lock(gate){items=queued.ToArray();queued.Clear();}
        foreach(var (id,tonnes,kills) in items)realised.RelieveByMission(state,id,tonnes,kills,now,systems);
    }
}
