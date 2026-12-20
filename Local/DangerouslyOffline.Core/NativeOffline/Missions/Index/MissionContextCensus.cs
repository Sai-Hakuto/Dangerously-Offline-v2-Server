using System.Globalization;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The board census (docs/MISSION-LOGIC-SPEC.md slice 0 tool, testing_tools/mission-logic/board_census): the context vector of N stations as a
/// table, plus the distribution of the station role scores over the whole index (the input slice 3 needs to set P1, P0 and C1). Later slices add
/// the planned board per station. Pure: reads the index and the names it is given.
/// </summary>
internal static class MissionContextCensus
{
    internal static readonly string[] Columns=["system","station","class","pad","ls","economy","P/C","role","security","gov","pop","flags","factions (states)",
        "systems 0/1/2","stations 0/1/2","settlements 0/1/2","far-star","hubs","top surplus","top shortage","stack goods (source band, price / pack median)"];

    /// <summary>One census row per station (markets the index does not hold are listed as such).</summary>
    internal static string Table(MissionContextIndex index,IEnumerable<(ulong System,ulong Market)> stations,long now,Func<ulong,string?> systemName,Func<ulong,ulong,string?> stationName,
        EconomyReference reference)
    {
        var text=new StringBuilder();
        text.Append("| ").AppendJoin(" | ",Columns).AppendLine(" |");
        text.Append('|').Append(string.Concat(Enumerable.Repeat("---|",Columns.Length))).AppendLine();
        foreach(var (system,market) in stations)
        {
            var context=index.Context(system,market,now);
            var name=systemName(system)??system.ToString(CultureInfo.InvariantCulture);
            var station=stationName(system,market)??market.ToString(CultureInfo.InvariantCulture);
            if(context is null){text.Append("| ").Append(name).Append(" | ").Append(station).AppendLine(" | not indexed |");continue;}
            text.Append("| ").AppendJoin(" | ",Row(context,name,station,reference)).AppendLine(" |");
        }
        return text.ToString();
    }

    internal static IEnumerable<string> Row(MissionBoardContext c,string system,string station,EconomyReference reference)
    {
        // Stack goods: the cheapest sources first.
        var stack=c.Stack.OrderBy(s=>s.PriceRatio).ThenBy(s=>s.Symbol,StringComparer.Ordinal).Take(6);
        string Goods(IEnumerable<uint> ids)=>string.Join(", ",ids.Take(3).Select(reference.Symbol));
        yield return system;
        yield return station;
        yield return c.Class.ToString();
        yield return c.Pad.ToString(CultureInfo.InvariantCulture);
        yield return Math.Round(c.Ls).ToString(CultureInfo.InvariantCulture);
        yield return string.Join(" ",c.Economies.Select(e=>e.Economy+" "+e.Share));
        yield return c.Production+"/"+c.Consumption;
        yield return c.Role.ToString();
        yield return c.Security.ToString();
        yield return c.Government;
        yield return c.Population.ToString();
        yield return c.Flags==MissionSystemFlags.None?"-":c.Flags.ToString().Replace(", ","+",StringComparison.Ordinal);
        yield return string.Join("; ",c.Factions.Select(f=>(f.Controller?"*":"")+f.Name+" "+Math.Round(f.Influence*100)+"% "+f.Government
            +(f.States.Count>0?" ["+string.Join(",",f.States)+"]":"")));
        yield return string.Join("/",c.SystemsByBand);
        yield return string.Join("/",c.StationsByBand);
        yield return string.Join("/",c.SettlementsByBand);
        yield return c.FarStarStations.ToString(CultureInfo.InvariantCulture);
        yield return c.Hubs.ToString(CultureInfo.InvariantCulture);
        yield return Goods(c.Surpluses.Select(s=>s.Commodity));
        yield return Goods(c.Shortages.Select(s=>s.Commodity));
        yield return c.Stack.Count==0?"-":string.Join(", ",stack.Select(s=>s.Symbol+" (b"+s.Band+", "+s.PriceRatio.ToString("0.00",CultureInfo.InvariantCulture)+(s.Generated?", generated":"")+")"));
    }

    /// <summary>The role score distribution over every space station with a mission board (P1/P0/C1 for slice 3) and the role counts at the provisional thresholds.</summary>
    internal static string Distribution(MissionContextIndex index)
    {
        var production=new List<int>();var roles=new Dictionary<MissionStationRole,int>();
        for(var t=0;t<index.StationCount;t++)
        {
            var stationClass=index.StationClass(t);
            if(MissionContextCodes.Ground(stationClass))continue;
            var p=index.StationProduction(t);var c=index.StationConsumption(t);
            if(p==0&&c==0)continue;
            production.Add(p);
            var role=MissionContextIndex.Role(index.StationEconomy(t),p,c);
            roles[role]=roles.GetValueOrDefault(role)+1;
        }
        production.Sort();
        string At(double q)=>production.Count==0?"-":production[(int)Math.Min(production.Count-1,Math.Floor(q*production.Count))].ToString(CultureInfo.InvariantCulture);
        var text=new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,$"Space stations with rows: {production.Count}. Production score (0..255, share of row value sold) percentiles: p10 {At(0.1)}, p25 {At(0.25)}, p33 {At(1/3.0)}, p50 {At(0.5)}, p67 {At(2/3.0)}, p75 {At(0.75)}, p90 {At(0.9)}.");
        text.AppendLine("Roles at the PROVISIONAL thresholds (producer: production ≥ "+MissionContextIndex.ProducerAt+", consumer: production ≤ "+MissionContextIndex.ConsumerAtMost+"): "
            +string.Join(", ",roles.OrderBy(pair=>pair.Key).Select(pair=>pair.Key+" "+pair.Value))+".");
        text.AppendLine("Station classes: "+string.Join(", ",index.Classes().OrderBy(pair=>pair.Key).Select(pair=>pair.Key+" "+pair.Value))+".");
        return text.ToString();
    }
}

/// <summary>"/missions context": the docked station's context vector, as the census prints one row (docs/MISSION-LOGIC-SPEC.md slice 0 acceptance).</summary>
internal sealed class MissionContextCommands(Func<MissionContextIndex?> index,Func<bool> refused,Func<ulong,string?> systemName,EconomyReference reference)
{
    internal const string Subject="Mission context";
    internal (string Subject,string Body,string Outcome) Run(AccountState account,string[] words,long now)
    {
        if(words is not ["context",..])return (Subject,"Usage: /missions context - what the mission generator sees around the docked station.","usage");
        if(index() is not {} ready)return (Subject,refused()?"The mission context index is not available on this server.":"The mission context index is still being built; try again in a few minutes.","pending");
        var system=account.NativeSave?.Profile.CurrentSystem??0;var market=NativeBank.DockedMarket(account);
        if(system==0||market==0)return (Subject,"Dock at a station first.","undocked");
        if(ready.Context(system,market,now) is not {} context)return (Subject,"This station is not in the mission context index (a fleet carrier, a construction site or a market without rows).","absent");
        var cells=MissionContextCensus.Row(context,systemName(system)??system.ToString(CultureInfo.InvariantCulture),market.ToString(CultureInfo.InvariantCulture),reference).ToArray();
        var lines=MissionContextCensus.Columns.Zip(cells,(column,cell)=>column+": "+cell);
        return (Subject,string.Join("\n",lines),"context");
    }
}
