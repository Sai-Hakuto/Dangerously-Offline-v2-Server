using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The launcher's time-limited scenarios belong to a single solo commander. The scenario list is
/// snapshotted on session creation, when ownership is known. Time moves even when the board is
/// closed. Projection never seeds a simulated war, mutates the economy pack or grants a victory.
/// </summary>
internal sealed class ManualWorld
{
    private readonly Func<long> clock;
    private readonly Dictionary<ulong,DirectorScenario> orders;
    private readonly DirectorScenario[] invasions;
    private readonly (DirectorScenario Row,string Key)[] digestTargets;
    internal bool HasInvasions=>invasions.Length>0;

    internal static ManualWorld? For(AccountState account,bool shared,Func<long> clock)
    {
        if(shared||!NativeContentBuild.LawAndDisorder(account)||account.DirectorScenarios is not {Count:>0} rows)return null;
        var scenario=new ManualWorld(rows,clock);
        return scenario.orders.Count==0?null:scenario;
    }

    internal ManualWorld(IEnumerable<DirectorScenario> rows,Func<long> clock)
    {
        this.clock=clock;
        orders=rows.Where(row=>row is {Kind:"disaster" or "war" or "invasion",System:>0 and <=FactionIdentity.SystemMask,
            Name:{Length:>0 and <=128},Start:>0,Id:{Length:>0}}&&row.End>=row.Start)
            .GroupBy(row=>row.System).ToDictionary(group=>group.Key,group=>group.MaxBy(row=>row.Start)!);
        invasions=orders.Values.Where(row=>row.Kind=="invasion").OrderBy(row=>row.System).ToArray();
        digestTargets=orders.Values.Where(row=>row.Kind is "war" or "disaster")
            .Select(row=>(row,"\"starsystem_id\":\""+row.System.ToString(System.Globalization.CultureInfo.InvariantCulture)+"\"")).ToArray();
    }

    private static long Changed(DirectorScenario row,long now)=>now<row.Start?0:now<row.End?row.Start:row.End;
    internal long Stamp(ulong system,long now)=>orders.TryGetValue(system,out var row)?Changed(row,now):0;
    internal long FrontStamp
    {
        get
        {
            long now=clock(),stamp=0;
            foreach(var row in invasions)stamp=Math.Max(stamp,Changed(row,now));
            return stamp;
        }
    }

    internal SystemEconomy View(SystemEconomy system,long now)=>orders.TryGetValue(system.Address,out var row)
        &&row.Start<=now&&now<row.End?Apply(system,row):system;

    // The digest only describes the controlling faction. A war between two other factions
    // does not change its state. AX has its own digest and no human allegiance is changed.
    internal bool IncludesPage(string json,long now)
    {
        foreach(var (row,key) in digestTargets)
            if(row.Start<=now&&now<row.End&&json.Contains(key,StringComparison.Ordinal))return true;
        return false;
    }
    internal DailyDigestRow Digest(DailyDigestRow entry,long now)
    {
        var owner=entry.ControllingFaction;
        if(owner.Length==0||!orders.TryGetValue(entry.Address,out var row)||row.Start>now||now>=row.End)return entry;
        return row.Kind switch
        {
            "war" when row.A!=row.B&&!string.IsNullOrWhiteSpace(row.A)&&!string.IsNullOrWhiteSpace(row.B)
                &&(row.A==owner||row.B==owner)=>entry with{State="War"},
            "disaster" when string.IsNullOrWhiteSpace(row.A)||row.A==owner=>entry with{State="Natural Disaster"},
            _=>entry
        };
    }

    internal static SystemEconomy Apply(SystemEconomy system,DirectorScenario row)
    {
        if(row.System!=system.Address||row.Kind is not ("war" or "disaster"))return system;
        var war=row.Kind=="war";
        var state=war?"War":"Natural Disaster";
        var primary=!war&&string.IsNullOrWhiteSpace(row.A)?system.ControllingFaction?.Name:row.A;
        if(string.IsNullOrWhiteSpace(primary)||!system.Factions.Any(f=>f.Name==primary)
            ||war&&(string.IsNullOrWhiteSpace(row.B)||row.B==primary||!system.Factions.Any(f=>f.Name==row.B)))return system;
        bool Affected(string faction)=>faction==primary||war&&faction==row.B;
        bool Keep(string label)
        {
            var key=MarketModel.NormalizeState(label);
            return key is not ("none" or "")&&(war?key is not (BgsModel.War or BgsModel.CivilWar or BgsModel.Election):key!="naturaldisaster");
        }
        var factions=system.Factions.Select(f=>!Affected(f.Name)?f:f with
        {
            State=state,
            ActiveStates=[state,..f.ActiveStates.Append(f.State).Where(Keep).Distinct(StringComparer.OrdinalIgnoreCase)],
            PendingStates=[..f.PendingStates.Where(Keep)],RecoveringStates=[..f.RecoveringStates.Where(Keep)]
        }).ToArray();
        var overlay=system with
        {
            Factions=factions,
            ControllingFaction=factions.FirstOrDefault(f=>f.Name==system.ControllingFaction?.Name)??system.ControllingFaction,
            Markets=system.Markets.Select(m=>!m.IsFleetCarrier&&Affected(m.ControllingFaction)
                ?m with{ControllingFactionState=state}:m).ToArray()
        };
        if(!war)return overlay;
        // Preserve unrelated conflicts. Project only the active pair, with no fictitious battles,
        // winner or ownership stakes. Normal battlesites, conflict scripts and supply requests
        // all read the same pair from the resulting system view.
        return overlay with
        {
            ConflictPairs=[..system.ConflictPairs.Where(c=>!Affected(c.Attacker)&&!Affected(c.Other))],
            BgsConflicts=[new(BgsModel.War,primary,row.B,BgsModel.Active,0,0,0,"",0,0,row.Start),
                ..system.BgsConflicts.Where(c=>!Affected(c.A)&&!Affected(c.B))]
        };
    }

    // The small front list is projected over the current environment each time its source
    // changes. No scenario entry ever reaches the process-wide escalation or hunting store.
    internal IReadOnlyList<NativeThargoidWar.WarSystem> Fronts(IReadOnlyList<NativeThargoidWar.WarSystem> baseline)
    {
        long now=clock();
        List<NativeThargoidWar.WarSystem>? result=null;
        foreach(var row in invasions)
        {
            if(now<row.Start||now>=row.End)continue;
            result??=[..baseline];
            result.RemoveAll(front=>front.Address==row.System||front.Address==0&&string.Equals(row.Name,front.Name,StringComparison.OrdinalIgnoreCase));
            result.Add(new(row.System,row.Name,NativeThargoidWarPhase.Invasion,
                new Dictionary<string,NativeThargoidStationState>()){Modified=row.Start});
        }
        return result??baseline;
    }
}
