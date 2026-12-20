using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The event offers of a mission board (docs/EVENT-DIRECTOR-SPEC.md 4.4, phase 5; server.json <c>online.director.missions</c>, off: <see cref="INativeMissionWorld.DirectorMissions"/> is null and this class
/// is never reached). Up to <see cref="NativeMissionServices.MaximumEventOffers"/> extra offers for a stored, near-commander event, built by the same family code as any other offer of that family: the
/// family key, gate, objectives, reward options and turn-in are the proven family's, only the good, the destination, the name, the reward scale and the deadline follow the event. Runs after every other
/// board pass with its own byte stream (seeded from the event, the board number, the giver and the slot), so it never draws from the board's random and no earlier offer moves.
/// <para>Only families proven live (owner decision 10; registry MIS-02 Delivery, MIS-05 Assassinate, MIS-06 Massacre, MIS-07 Salvage) and enabled by the gate. Never spawns anything: the client spawns
/// mission targets only for a commander who accepted (spec 0.1). No illegal variant is offered, so an event mission never carries a Wanted consequence.</para>
/// </summary>
internal static class NativeDirectorPass
{
    internal const int Pass=DirectorOptions.EventMissionPass;
    /// <summary>The families event offers may use (kind table column <c>missions</c> intersected with this list).</summary>
    internal static readonly string[] ProvenFamilies=["Delivery","Massacre","Assassinate","Salvage"];
    /// <summary>POLICY: offers one event may put on a board, by tier (spec 2.1, inside the per-board bound).</summary>
    private static readonly int[] TierOffers=[1,2,3,4];
    /// <summary>One offer to place (the board stamps it with its own stream, not the board's random).</summary>
    internal sealed record Placement(NativeMissionOffer Offer,StarsystemFaction Giver,Func<int,byte[]> Random);

    /// <summary>The client mission name for a family and event; null: the family's base name. Only names whose Russian title and debrief fit the event (MISSION-REGISTRY 8.1 screen; T1, LIV-26, allows the name on a proven template).</summary>
    internal static string? Name(string family,DirectorEvent item)=>family=="Delivery"?item.Kind.Id switch{"famine.relief"=>"Mission_Delivery_Famine","medical.emergency"=>"Mission_Delivery_Outbreak",_=>null}:null;

    /// <summary>The offers of this board, in placement order; empty when no stored event is near or no family fits. Nothing here reads a pack shard the board has not read already.</summary>
    internal static IReadOnlyList<Placement> Build(NativeMissionContext board,NativeDirectorMissions source,EconomyMarket station,IReadOnlyList<StarsystemFaction> givers,uint boardNumber,NativeMissionGate gate)
    {
        var placed=new List<Placement>();
        if(givers.Count==0)return placed;
        foreach(var item in source.Events(board.Now).Where(item=>item.System==board.System||board.Destinations.Any(value=>value.System==item.System)))
        {
            var families=item.Kind.Missions.Where(key=>ProvenFamilies.Contains(key)&&NativeMissionFamilies.Find(key) is {} family&&gate.Enabled(family)).Distinct().ToArray();
            var wanted=Math.Min(TierOffers[(int)item.Tier],NativeMissionServices.MaximumEventOffers-placed.Count);
            var made=0;
            // One offer per family in each round, the giver rotating, each family/giver pair tried once: a family a giver cannot build (Delivery to its own station) still gets another giver.
            var tried=new HashSet<int>();
            for(var round=0;round<givers.Count&&made<wanted;round++)
                for(var at=0;at<families.Length&&made<wanted;at++)
                    for(var step=0;step<givers.Count;step++)
                    {
                        var ordinal=(at+round+step)%givers.Count;
                        var slot=at*givers.Count+ordinal;
                        if(!tried.Add(slot))continue;
                        var giver=givers[ordinal];
                        var stream=Stream(NativeDirectorRealised.Mix(item.Seed^NativeDirectorRealised.Mix(boardNumber)^NativeDirectorRealised.Mix(giver.Id)^(ulong)slot*0x9E37_79B9_7F4A_7C15UL));
                        if(Make(families[at],item,source,board with{Random=stream,Test=null,Live=null},station,giver,ordinal) is not {} offer)continue;
                        placed.Add(new(offer,giver,stream));made++;
                        break;
                    }
            if(placed.Count>=NativeMissionServices.MaximumEventOffers)break;
        }
        return placed;
    }

    private static NativeMissionOffer? Make(string key,DirectorEvent item,NativeDirectorMissions source,NativeMissionContext context,EconomyMarket station,StarsystemFaction giver,int ordinal)
    {
        var (offer,need,good)=key=="Delivery"?Delivery(item,source,context,station,giver,ordinal):(Combat(key,item,context,giver,ordinal),1,null);
        if(offer is null)return null;
        offer.Event=item.Id;
        offer.StateName=Name(key,item);
        Scale(offer,item,need,good,context.Now);
        // Massacre and Assassinate tell the client a fixed time limit, so they keep their own deadline (spec 4.4 applies to the two families whose deadline is the offer's expiry).
        if(key is "Delivery" or "Salvage")offer.Expiry=Deadline(item,context);
        return offer;
    }
    /// <summary>A target-system family with its target in the event's system. Outside test mode these families only target another system than the giver's, so the giver stands elsewhere and has the event's system among its destinations.</summary>
    private static NativeMissionOffer? Combat(string key,DirectorEvent item,NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        NativeMissionDestination[] targets=[..context.Destinations.Where(value=>value.System==item.System)];
        var family=NativeMissionFamilies.Find(key)!;
        return targets.Length==0?null:family.Generate(family.Scoped(context with{Destinations=targets}),giver,ordinal).FirstOrDefault();
    }
    /// <summary>A delivery of a good the event moves: to the event's market (a shortage: the giver's station must sell the good, spec 4.4) or, at a glut, from the event's own station to a station that buys it.</summary>
    private static (NativeMissionOffer? Offer,double Need,uint? Good) Delivery(DirectorEvent item,NativeDirectorMissions source,NativeMissionContext context,EconomyMarket station,StarsystemFaction giver,int ordinal)
    {
        if(source.MarketShocks is not {} shocks||context.SystemOf?.Invoke(item.System) is not {} home)return (null,1,null);
        var reference=NativeMissionCommodities.Reference;
        var aimed=item.Kind.Scope==DirectorScope.Market?shocks.Target(item,home,reference):null;
        if(item.Kind.Scope==DirectorScope.Market&&aimed is null)return (null,1,null);
        (uint Good,double Need)? pick=null;NativeMissionDestination? to=null;
        // A shortage: the destination is the event's market, the good one the event moves there and the giver sells.
        // The delivery lands at its destination: only stations with a medium or large pad and a mission board (NativeMissionHandIn.Possible), as every landing family.
        foreach(var destination in context.Destinations.Where(value=>value.System==item.System&&(aimed is null||value.Market==aimed.MarketId)&&value.Faction.Id!=giver.Id&&NativeMissionHandIn.Possible(value)))
            if(home.Market(destination.Market) is {} market&&Pick(shocks,item,market,home,glut:false,reference,good=>Sells(station,good),context.Random) is {} found)
            {pick=found;to=destination;break;}
        // A glut: the giver stands at the event's station and the surplus goes to a station that buys it.
        if(pick is null&&context.System==item.System&&(aimed is null||aimed.MarketId==context.Market))
            foreach(var destination in context.Destinations.Where(value=>value.Faction.Id!=giver.Id&&value.Market!=context.Market&&NativeMissionHandIn.Possible(value)))
                if(context.SystemOf(destination.System)?.Market(destination.Market) is {} buyer&&Pick(shocks,item,station,home,glut:true,reference,good=>Buys(buyer,good),context.Random) is {} surplus)
                {pick=surplus;to=destination;break;}
        if(pick is not {} chosen||to is null)return (null,1,null);
        var symbol=reference.Symbol(chosen.Good);
        return (new NativeEventDeliveryFamily(symbol).Generate(context with{Destinations=[to]},giver,ordinal).FirstOrDefault(),chosen.Need,chosen.Good);
    }
    /// <summary>One good of the event's effects of the given side that passes <paramref name="allowed"/>, by the offer's own draw, with the need of its effect.</summary>
    private static (uint Good,double Need)? Pick(DirectorShocks shocks,DirectorEvent item,EconomyMarket market,SystemEconomy home,bool glut,EconomyReference reference,Func<uint,bool> allowed,Func<int,byte[]> draw)
    {
        var goods=new List<(uint Good,double Need)>();
        for(var index=0;index<item.Kind.Effects.Count;index++)
        {
            var effect=item.Kind.Effects[index];
            if(effect.Supply>0!=glut)continue;
            foreach(var good in shocks.Goods(item,index,market,home,reference))
                if(allowed(good)&&NativeMissionCommodities.Ordinary(good)&&!goods.Any(row=>row.Good==good))goods.Add((good,effect.Need));
        }
        return goods.Count==0?null:goods[(int)(BitConverter.ToUInt32(draw(4))%(uint)goods.Count)];
    }
    private static bool Sells(EconomyMarket market,uint good)=>market.Row(good) is {Supply:>0,BuyPrice:>0};
    private static bool Buys(EconomyMarket market,uint good)=>market.Row(good) is {Demand:>0,SellPrice:>0};
    /// <summary>Spec 4.4: reward × min(cap, scarcity × urgency). Urgency 1 to 1.5 by the event's current curve; scarcity the live board's rule on the effect's need (1 for a combat offer).</summary>
    private static void Scale(NativeMissionOffer offer,DirectorEvent item,double need,uint? good,long now)
    {
        var options=LiveTradeOptions.Default;var reference=NativeMissionCommodities.Reference;
        var high=good is {} id&&StationTradeView.HighValue(id,reference,options);
        var urgency=1+0.5*item.Curve((now-item.Onset)/3600.0);
        var factor=Math.Min(high?options.HighValueCap:options.GeneralCap,StationTradeView.Scarcity(need,high,options)*urgency);
        offer.BaseReward=Math.Round(offer.BaseReward*factor,MidpointRounding.AwayFromZero);
        foreach(var option in offer.Options)option.Credits=Math.Round(option.Credits*factor,MidpointRounding.AwayFromZero);
    }
    /// <summary>Spec 4.4: expiry = clamp(event remaining + 12 h, 2 h, 72 h); a spike-shaped event gets an urgent 2 to 8 hours from the offer's own draw (POLICY).</summary>
    private static long Deadline(DirectorEvent item,NativeMissionContext context)
    {
        const long Hour=3600,Low=2*Hour,High=72*Hour;
        var seconds=Math.Clamp(item.End-context.Now+12*Hour,Low,High);
        if(item.Shape is DirectorShape.Spike or DirectorShape.Double)seconds=Math.Min(seconds,Low+BitConverter.ToUInt32(context.Random(4))%(6*Hour+1));
        return context.Now+seconds;
    }
    /// <summary>A deterministic byte stream (SplitMix64), the pass's only source of draws.</summary>
    internal static Func<int,byte[]> Stream(ulong seed)
    {
        var state=seed;
        return count=>
        {
            var bytes=new byte[count];
            for(var at=0;at<count;at+=8)
            {
                state+=0x9E37_79B9_7F4A_7C15UL;
                var word=BitConverter.GetBytes(NativeDirectorRealised.Mix(state));
                Array.Copy(word,0,bytes,at,Math.Min(8,count-at));
            }
            return bytes;
        };
    }
}

/// <summary>Builds a Delivery offer for an event: the family key, graph and rewards of <see cref="NativeDeliveryFamily"/> with the event's good. Not in the allowlist (the offer's family stays "Delivery"), only ever used to generate.</summary>
internal sealed class NativeEventDeliveryFamily(string commodity):NativeDeliveryFamily
{
    protected override string PickCargo(NativeMissionContext context,uint draw)=>commodity;
}
