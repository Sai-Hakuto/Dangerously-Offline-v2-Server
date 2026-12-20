using System.Globalization;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The live-economy chat commands (docs/ECONOMY-LIVE.md section 8; owner live-test helper):
/// <list type="bullet">
/// <item><c>/economy near [state] [ly]</c>: up to 10 systems around the commander (default 30 ly, at most 100 ly) whose controlling faction has a live
/// state (active, pending or recovering), nearest first; a state word ("outbreak", "boom", "civil unrest") keeps only that state. Read from the
/// daily digest rows (controller, captured state, economy), so no economy-pack shard is opened.</item>
/// <item><c>/economy system [name]</c>: one system (default the current one): every faction's live states and the largest market's top shortages and
/// surpluses (<see cref="StationTradeView"/>). Reads that system's pack shard.</item>
/// </list>
/// Plain-English replies; only when the live states are on. Never changes state.
/// </summary>
internal sealed class NativeEconomyCommands
{
    internal const string Subject="Live economy";
    internal const int MaximumListed=10,MaximumCandidates=400;
    internal const double DefaultLy=30,MaximumLy=100;
    internal NativeLiveStates? Live{get;init;}
    /// <summary>Pack coordinates of a populated system (the mission neighbour index).</summary>
    internal Func<ulong,(double X,double Y,double Z)?> Coordinates{get;init;}=_=>null;
    /// <summary>The nearest populated systems around a point (system, point, radius, maximum), nearest first.</summary>
    internal Func<ulong,(double X,double Y,double Z),double,int,IReadOnlyList<NativeMissionNeighbour>> Near{get;init;}=(_,_,_,_)=>[];
    /// <summary>The daily-digest row of a system (controller, captured state, primary economy).</summary>
    internal Func<ulong,DailyDigestRow?> Row{get;init;}=_=>null;
    internal Func<ulong,string?> Name{get;init;}=_=>null;
    /// <summary>A system by name near a point (null: not found).</summary>
    internal Func<string,(double X,double Y,double Z)?,ulong?> Find{get;init;}=(_,_)=>null;
    /// <summary>The pack system without any overlay (the schedule's input).</summary>
    internal Func<ulong,SystemEconomy?> Raw{get;init;}=_=>null;
    /// <summary>The system as the market view serves it (BGS and live states applied).</summary>
    internal Func<ulong,SystemEconomy?> View{get;init;}=_=>null;
    /// <summary>The BGS overlay of a raw pack system (with liveImpact: started states and relief reach the schedule's input); null: the raw system.</summary>
    internal Func<SystemEconomy,SystemEconomy>? Overlay{get;init;}
    /// <summary>The live impact record of a faction of a system (the levels shown by <c>/economy system</c>); null without liveImpact.</summary>
    internal Func<ulong,string,BgsFactionImpact?>? Levels{get;init;}

    internal (string Subject,string Body,string Outcome) Run(AccountState account,string[] words,long now)
    {
        if(Live?.Source is not {} source)return (Subject,"Live states are off on this server (server.json online.economy.liveStates).","off");
        var here=account.NativeSave?.Profile.CurrentSystem??0;
        return words switch
        {
            ["near",..]=>NearText(source,here,words[1..],now),
            ["system"]=>SystemText(source,here,now),
            ["system",..]=>Find(string.Join(' ',words[1..]),Coordinates(here)) is {} found?SystemText(source,found,now)
                :(Subject,"No system named \""+Clip(string.Join(' ',words[1..]))+"\" is known here.","unknown-system"),
            _=>(Subject,"Usage: /economy near [state] [ly] - live states around you; /economy system [name] - one system's states, shortages and surpluses.","usage"),
        };
    }

    private (string,string,string) NearText(ILiveStateSource source,ulong here,string[] args,long now)
    {
        var ly=DefaultLy;var filter=new List<string>();
        foreach(var arg in args)
        {
            if(double.TryParse(arg.TrimEnd('l','y'),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)&&double.IsFinite(value)&&value>0)ly=Math.Min(MaximumLy,value);
            else filter.Add(arg);
        }
        var wanted=MarketModel.NormalizeState(string.Concat(filter));
        if(wanted.Length>0&&!LiveStateSchedule.Kinds.Any(kind=>kind.Code.StartsWith(wanted,StringComparison.Ordinal)))
            return (Subject,"Unknown state \""+Clip(string.Join(' ',filter))+"\". States: "+string.Join(", ",LiveStateSchedule.Kinds.Select(kind=>kind.Label))+".","usage");
        if(here==0||Coordinates(here) is not {} point)return (Subject,"Your position is not known in the populated-system index yet; try again in a minute.","no-position");
        var candidates=new List<(ulong System,double Ly)>{(here,0)};
        candidates.AddRange(Near(here,point,ly,MaximumCandidates).Select(n=>(n.System,n.DistanceLy)));
        var lines=new List<string>();var listed=0;var withStates=0;
        foreach(var (system,distance) in candidates)
        {
            if(Row(system) is not {ControllingFaction.Length:>0} row)continue;
            var phases=Live!.ControllerPhases(system,row.ControllingFaction,row.State,row.PrimaryEconomy,now)
                .Where(p=>wanted.Length==0||p.Code.StartsWith(wanted,StringComparison.Ordinal)).ToArray();
            if(phases.Length==0)continue;
            withStates++;
            if(listed>=MaximumListed)continue;
            listed++;
            lines.Add("- "+(Name(system) is {Length:>0} name?name:system.ToString(CultureInfo.InvariantCulture))+" ("+distance.ToString("0.0",CultureInfo.InvariantCulture)+" ly): "
                +row.ControllingFaction+" - "+string.Join("; ",phases.Select(p=>Describe(p,system,now))));
        }
        var title="Live states within "+ly.ToString("0",CultureInfo.InvariantCulture)+" ly of "+(Name(here)??"you")+(wanted.Length>0?" ("+string.Join(' ',filter)+")":"")
            +": "+withStates+" of "+candidates.Count+" systems (controlling factions)"+(withStates>listed?", nearest "+listed+" listed":"")+".";
        return (Subject,lines.Count==0?title+"\nNone right now.":title+"\n"+string.Join("\n",lines),"near");
    }

    private (string,string,string) SystemText(ILiveStateSource source,ulong address,long now)
    {
        if(Raw(address) is not {} raw)return (Subject,"No market data for that system.","no-system");
        var text=new StringBuilder();
        text.Append(Name(address) is {Length:>0} name?name:raw.Name.Length>0?raw.Name:address.ToString(CultureInfo.InvariantCulture)).Append(" - live states:\n");
        var phases=source.Phases(Overlay?.Invoke(raw)??raw,now);
        if(phases.Count==0)text.Append("- none (every faction is calm or in a state the BGS runs)\n");
        foreach(var group in phases.GroupBy(p=>p.Faction))text.Append("- ").Append(group.Key).Append(": ").Append(string.Join("; ",group.Select(p=>Describe(p,address,now)))).Append('\n');
        if(Levels is {} levels)
        {
            var rows=raw.Factions.Select(f=>(f.Name,Impact:levels(address,f.Name))).Where(row=>row.Impact is {} impact&&(impact.Economy!=0||impact.Security!=0)).ToArray();
            var o=LiveImpactOptions.Default;
            text.Append("Levels (-1..+1; Boom at ").Append(Signed(o.BoomAt)).Append(", Bust at ").Append(Signed(o.BustAt)).Append(", Civil Unrest at ").Append(Signed(o.CivilUnrestAt)).Append("):\n");
            if(rows.Length==0)text.Append("- all neutral\n");
            foreach(var (factionName,impact) in rows)text.Append("- ").Append(factionName).Append(": economy ").Append(Signed(impact!.Economy)).Append(", security ").Append(Signed(impact.Security)).Append('\n');
        }
        if(View(address) is {} view&&view.Markets.Where(m=>!m.IsFleetCarrier&&m.Commodities.Count>0).OrderByDescending(m=>m.Commodities.Count).FirstOrDefault() is {} market)
        {
            var trade=StationTradeView.Of(market,view,NativeMissionCommodities.Reference,tradable:NativeLiveBoard.MarketGood);
            var short_=trade.Buys.Where(g=>g.Need>1).OrderByDescending(trade.DemandWeight).Take(5).ToArray();
            var wanted=short_.Length>0?short_:trade.Buys.OrderByDescending(trade.DemandWeight).Take(5).ToArray();
            var surplus=trade.Sells.OrderByDescending(g=>trade.SupplyWeight(g)*(1-EconomyIntensity.Bundled.Ubiquity(g.Commodity))).Take(5).ToArray();
            text.Append(market.Name).Append(" (").Append(market.Type).Append("): ").Append(short_.Length>0?"shortages: ":"buys most: ")
                .Append(wanted.Length==0?"nothing":string.Join(", ",wanted.Select(g=>g.Symbol+(g.Need>1?" (need x"+g.Need.ToString("0.#",CultureInfo.InvariantCulture)+", pays up to x"
                    +trade.Scarcity(g.Commodity).ToString("0.#",CultureInfo.InvariantCulture)+")":""))))
                .Append("\nSurpluses: ").Append(surplus.Length==0?"nothing":string.Join(", ",surplus.Select(g=>g.Symbol))).Append('\n');
        }
        return (Subject,text.ToString().TrimEnd(),"system");
    }

    private string Describe(LiveStatePhase phase,ulong system,long now)
    {
        var days=Live?.DaysLeft(phase,system,now)??1;
        var span=days<=1?"1 day":days.ToString(CultureInfo.InvariantCulture)+" days";
        return phase.Phase switch
        {
            "pending"=>phase.Label+" pending, starts in "+span,
            "active"=>phase.Label+" active, ends in "+span,
            _=>phase.Label+" recovering, "+span+" left",
        };
    }
    private static string Signed(double value)=>value.ToString("+0.00;-0.00;0.00",CultureInfo.InvariantCulture);
    private static string Clip(string text){text=new string(text.Where(c=>!char.IsControl(c)).ToArray());return text.Length>40?text[..(char.IsHighSurrogate(text[39])?39:40)]:text;}
}
