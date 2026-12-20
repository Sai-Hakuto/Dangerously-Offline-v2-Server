using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

// Compute the edition at read time. Only observed local facts can supply the cast of a political story.
// Territorial outcomes from the offline simulation never enter this path.
internal static class NativeRegistryNews
{
    private static DirectorRegistry Registry=>DirectorRegistry.Bundled;
    internal static WorldEvent Feature(long now,ulong seed)
    {
        ulong day=(ulong)(now/86400);
        var serial=day+NativeDirectorRealised.Mix(seed);
        var category=serial%2==0?"people":"technology";
        var row=Registry.Pick(category,"",serial/2)!;
        return Record(row,0,now,1,person:category=="people"?Registry.People[(int)(serial/2%(ulong)Registry.People.Count)]:"");
    }

    internal static IEnumerable<WorldEvent> Local(SystemEconomy system,long now,ulong seed,NativeThargoidWarPhase? phase,bool encounter)
    {
        var serial=(ulong)(now/86400)+NativeDirectorRealised.Mix(seed^system.Address);
        if(phase!=null||encounter)
        {
            var front=Registry.Pick("alien",phase?.ToString()??"Skirmish",serial);
            if(front!=null)yield return Record(front,system.Address,now,4);
            if(phase is NativeThargoidWarPhase.Controlled or NativeThargoidWarPhase.Invasion)yield break;
        }
        if(system.Population is null or <=0)yield break;
        var bloc=system.ControllingFaction?.Allegiance;
        if(string.IsNullOrEmpty(bloc))bloc=system.Allegiance;
        var wars=system.BgsConflicts.Where(c=>c.Status==BgsModel.Active&&c.Type is BgsModel.War or BgsModel.CivilWar)
            .OrderBy(c=>c.A,StringComparer.Ordinal).ThenBy(c=>c.B,StringComparer.Ordinal).ToArray();
        if(wars.Length>0&&Registry.Pick("war",bloc,serial) is {} war)
        {
            var conflict=wars[(int)(serial%(ulong)wars.Length)];
            yield return Record(war,system.Address,now,3,a:conflict.A,b:conflict.B);
            yield break;
        }

        var leader=Registry.Leader(system.ControllingPower);
        var faction=system.ControllingFaction?.Name??"";
        var rivals=system.Powers.Select(Registry.Leader).OfType<PoliticalLeader>().Where(p=>p!=leader)
            .DistinctBy(p=>p.Id).OrderBy(p=>p.Id).ToArray();
        if(leader!=null&&rivals.Length>0&&faction.Length>0&&serial%3==0)
        {
            var rival=rivals[(int)(serial/3%(ulong)rivals.Length)];
            var domestic=leader.Bloc!="Independent"&&leader.Bloc==rival.Bloc;
            yield return Record(Registry.Pick(domestic?"domestic":"rivalry","",serial/3)!,system.Address,now,2,
                leader:leader.Name,rival:rival.Name,faction:faction);
        }
        else if(leader!=null&&serial%3==1)
            yield return Record(Registry.Pick("leader",leader.Id.ToString(CultureInfo.InvariantCulture),serial/3)!,system.Address,now,2,leader:leader.Name);
        else if(Registry.Pick("civic",bloc,serial/3+serial%3) is {} civic)
            yield return Record(civic,system.Address,now,2);
    }

    private static WorldEvent Record(DirectorBulletin row,ulong system,long now,int priority,string person="",string leader="",
        string rival="",string faction="",string a="",string b="")
    {
        var time=NativeNewsServices.Midnight(now);
        var kind=WorldEventKinds.DirectorOnset;
        var id=WorldEventLog.Id(kind,"registry",system,row.Id,time,leader,rival,faction,a,b,person);
        return new(id,time,kind,system,[],[],"",WorldEventLog.Payload(("story","story.registry"),("article",row.Id),
            ("thread",id),("prio",priority),("gn",system==0?1:null),("leader",leader),("rival",rival),
            ("person",person),("faction",faction),("a",a),("b",b)));
    }

    internal static (string Title,string Text)? Render(WorldEvent item,bool ru,Dictionary<string,string> values)
    {
        if(Registry.Find(item.Value("article")) is not {} entry||item.System!=0&&!values.ContainsKey("system"))return null;
        foreach(var key in new[]{"leader","rival","person"})
            if(item.Value(key) is {Length:>0} value)values[key]=value;
        return entry.Render(ru,values);
    }
}
