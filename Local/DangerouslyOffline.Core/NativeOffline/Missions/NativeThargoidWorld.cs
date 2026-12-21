using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The station looks served to the client, from two owner-set sources through one pass (<see cref="StarsystemWarPass"/>) and one set of safety rules
/// (<see cref="NativeStationStateSafety"/>, docs/STATION-STATES.md):
/// <list type="bullet">
/// <item>EDO_TW_WORLD (off by default): makes the systems of the EDO_TW_WAR <b>file</b> look under Thargoid attack to the client (docs/THARGOID-SPAWN.md
/// section 7). The war list is the one the mission board reads, so a station's state on the board and its <c>market_state</c> come from the same place
/// (<see cref="NativeThargoidWar.StationState"/>).</item>
/// <item>EDO_STATION_STATE_TEST (off by default, <see cref="NativeStationStateTest"/>): one named station shows one look; nothing else changes.</item>
/// </list>
/// Nothing here changes a system or station that is not named, and both off means no output change at all.
/// <para>The <c>here:</c> test form stays a board-only aid: it names no system, so it gives no world and logs a note.</para>
/// </summary>
internal sealed class NativeThargoidWorld
{
    internal const string Variable="EDO_TW_WORLD";
    /// <summary>The weekly war tick (EVIDENCE: captured digests, tick_time = Thu 07:00 UTC): Thu 2026-10-29 07:00 UTC, moved forward by whole weeks.</summary>
    internal const long TickAnchor=1793257200;

    private readonly NativeThargoidWar war;
    /// <summary>True when the war file is served (EDO_TW_WORLD=1 with a war file); false for a world that carries only the one-station test.</summary>
    private readonly bool warOn;
    private readonly NativeStationStateTest? test;
    private readonly Dictionary<string,ulong> resolved=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong,int> ports=new();
    private readonly HashSet<string> unresolved=new(StringComparer.OrdinalIgnoreCase);
    private int reportedRows=-1,overlapLogged;
    private NativeThargoidWorld(NativeThargoidWar war,bool warOn,NativeStationStateTest? test){this.war=war;this.warOn=warOn;this.test=test;}

    private static readonly Lazy<NativeThargoidWorld?> environment=new(()=>From(Environment.GetEnvironmentVariable(Variable),NativeThargoidWar.FromEnvironment(),
        NativeStationStateTest.FromEnvironment()));
    /// <summary>The process's switches, read once. Null: both off.</summary>
    internal static NativeThargoidWorld? FromEnvironment()=>environment.Value;

    // Respect board-only war files. When world rendering is disabled only the selected manual
    // invasions add station visuals, AX zones and map markers.
    internal static NativeThargoidWorld? WithScenarios(NativeThargoidWorld? baseline,ManualWorld? world)=>
        world is {HasInvasions:true}
            ?new((baseline?.war??NativeThargoidWar.None).WithScenarios(world),true,baseline?.test)
            :baseline;

    /// <summary>The war file is served only when <paramref name="value"/> is "1" and the war comes from a file (an invalid war file was already refused,
    /// and logged, by <see cref="NativeThargoidWar.FromValue"/>). The one-station <paramref name="test"/> is served on its own. Null: neither.</summary>
    internal static NativeThargoidWorld? From(string? value,NativeThargoidWar war,NativeStationStateTest? test=null)
    {
        var on=WarOn(value,war);
        if(!on&&test is null)return null;
        if(on)OfflineDiagnostics.Current?.Write("warning","missions","tw.world.on","The Thargoid world is on: listed systems show their war state to the client.",
            new Dictionary<string,string?>{["systems"]=war.Systems.Count.ToString(CultureInfo.InvariantCulture)});
        return new(on?war:NativeThargoidWar.None,on,test);
    }
    private static bool WarOn(string? value,NativeThargoidWar war)
    {
        var text=(value??"").Trim();
        if(text.Length==0)return false;
        if(text!="1")
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.world.invalid","EDO_TW_WORLD accepts only 1; the Thargoid world stays off.");
            return false;
        }
        if(war.Here is not null)
        {
            OfflineDiagnostics.Current?.Write("info","missions","tw.world.board-only","EDO_TW_WAR is the here: test form, which stays board-only; EDO_TW_WORLD has nothing to show.");
            return false;
        }
        // The escalation (EDO_TW_ESCALATION, docs/TW-WAR-BOARDS-SPEC.md section 15.6) may run fronts without a war file: the world is on for them.
        if(war.Systems.Count==0&&!war.Escalating)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.world.no-war","EDO_TW_WORLD is on but EDO_TW_WAR gives no war file; the Thargoid world stays off.");
            return false;
        }
        return true;
    }

    // ---------------------------------------------------------------- the served names
    /// <summary>The client's name of a phase (EVIDENCE: decoder 14203C0, values 33, 34, 35, 37; which phase is which state: INFERRED, see the doc).</summary>
    internal static string SystemState(NativeThargoidWarPhase phase)=>phase switch
    {
        NativeThargoidWarPhase.Alert=>"system_state_thargoid_probing",
        NativeThargoidWarPhase.Invasion=>"system_state_thargoid_harvest",
        NativeThargoidWarPhase.Controlled=>"system_state_thargoid_controlled",
        _=>"system_state_thargoid_recovery",
    };
    /// <summary>
    /// The client's market_state value of a station (spellings: the client's own reverse table 34739B0; EVIDENCE of the names and of the decoder
    /// 346C050 mapping; the look is EVIDENCE only for tw_abandoned, from the official capture of 2026-11-17). A station with no state, or a Normal
    /// station outside Alert (<paramref name="phase"/> null: no war phase, the one-station test), stays empty.
    /// </summary>
    internal static string MarketState(NativeThargoidWarPhase? phase,NativeThargoidStationState? station)=>station switch
    {
        NativeThargoidStationState.UnderAttack=>"tw_UnderAttack",
        NativeThargoidStationState.Burning=>"Burning",
        NativeThargoidStationState.Repairing=>"Repairing",
        NativeThargoidStationState.Abandoned=>NativeStationStateSafety.Abandoned,
        NativeThargoidStationState.Offline=>NativeStationStateSafety.Offline,
        NativeThargoidStationState.BurningHuman=>"BurningHuman",
        NativeThargoidStationState.Normal when phase==NativeThargoidWarPhase.Alert=>"tw_Alert",
        _=>"",
    };

    /// <summary>Use exactly the war listing projected into the world. A manual invasion can coexist with a board-only war file.</summary>
    internal bool IsBeaconFront(ulong address,string name)=>warOn&&war.PhaseOf(address,name,0) is
        NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion or NativeThargoidWarPhase.Controlled;

    /// <summary>
    /// The AX conflict zone tiers a listed system shows (docs/TW-WAR-BOARDS-SPEC.md section 7): the file's "axZones" member, else the phase default
    /// (<see cref="NativeAxZones.Default"/>: Alert Low+Med, Invasion all four, Controlled and Recovery none). Empty when the war file is not served (the one-station
    /// test alone, or EDO_TW_WORLD off) or the system is not listed.
    /// </summary>
    internal IReadOnlyList<string> AxZoneTiers(ulong address,string name)=>warOn&&war.Listed(address,name) is {} listed?NativeAxZones.Of(listed):[];

    /// <summary>
    /// The systems that get a hunting ground row (docs/TW-WAR-BOARDS-SPEC.md section 14, <see cref="NativeHuntingGrounds"/>): the war file's Alert and
    /// Invasion systems (id64, or 0 and the name), in file order. Empty when the war file is not served (EDO_TW_WORLD off: board-only stays board-only).
    /// </summary>
    internal IReadOnlyList<(ulong Address,string Name)> HuntingSystems()=>warOn
        ?war.Systems.Where(listed=>listed.Phase is NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion).Select(listed=>(listed.Address,listed.Name)).ToArray()
        :[];

    // ---------------------------------------------------------------- the starsystem document
    /// <summary>
    /// The view of a system's document, or null when no source names the system. <paramref name="model"/>: the pack market type of a market id (the
    /// station model for the safety gate; null, or null for an id, refuses every dark value there).
    /// </summary>
    internal StarsystemWarView? View(ulong address,string name,Func<ulong,string?>? model=null)
    {
        var phase=warOn?war.PhaseOf(address,name,0):null;
        var tested=test is {} t&&Same(t.System,address);
        if(phase is null&&!tested)return null;
        // An escalation front's entry carries its own change time (section 15.6): its stage change moves the stamp, as an edited war file does.
        var modified=warOn?Math.Max(war.FileWritten,war.Listed(address,name)?.Modified??0):0;
        return new(phase is {} p?SystemState(p):null,phase==NativeThargoidWarPhase.Controlled,(market,marketName)=>Wanted(address,name,market,marketName),
            modified){Gate=NativeStationStateSafety.Gate(address,model)};
    }
    /// <summary>The value one market of a named system should show before the safety gate: the one-station test wins over the war file.</summary>
    private string Wanted(ulong address,string name,ulong market,string marketName)
    {
        var listed=warOn?war.StationState(address,name,market,marketName,0):null;
        if(test is {} t&&Same(t.System,address)&&t.Market==market)
        {
            if(listed is {Station:not null}&&Interlocked.Exchange(ref overlapLogged,1)==0)
                OfflineDiagnostics.Current?.Write("info","missions","station.state.test.overlap","The war file also names the test station; the station state test wins.",
                    new Dictionary<string,string?>{["market"]=market.ToString(CultureInfo.InvariantCulture)});
            return MarketState(null,t.State);
        }
        return listed is {} found?MarketState(found.Phase,found.Station):"";
    }

    /// <summary>The document as it is served: the states written in for a named system, unchanged (the same instance) otherwise. Logs what it wrote.</summary>
    internal StarsystemDocument Apply(StarsystemDocument document,string name,long now,Func<ulong,string?>? model=null)
    {
        if(View(document.Address,name,model) is not {} view)return document;
        var served=StarsystemWarPass.Apply(document,view,now,out var markets);
        OfflineDiagnostics.Current?.Write("info","missions","tw.world.document","A named system's document carries its station states.",
            new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture),["state"]=view.SystemState??"",["uss"]=view.ControlledUss?"1":"0",
                ["markets"]=markets.ToString(CultureInfo.InvariantCulture),["dark"]=served.DarkMarkets.Count.ToString(CultureInfo.InvariantCulture),
                ["lastChanged"]=served.LastChanged.ToString(CultureInfo.InvariantCulture)});
        return served;
    }

    /// <summary>
    /// Whether this world asks for a dark state (Abandoned or Offline) by market id, before the model gate: the one-station test's market or a war-file
    /// station named by id. Every dark market a served document actually carries (a station named by name, a pinned official document) is
    /// recorded by NativeStarsystemCatalog.DarkStation, which also asks this.
    /// </summary>
    internal bool DarkStation(ulong market)
    {
        if(test is {} t&&t.Market==market&&NativeThargoidWar.Dark(t.State))return true;
        if(!warOn)return false;
        var key=market.ToString(CultureInfo.InvariantCulture);
        return war.Systems.Any(listed=>listed.Stations.TryGetValue(key,out var state)&&NativeThargoidWar.Dark(state));
    }
    private static bool Same(ulong a,ulong b)=>(a&FactionIdentity.SystemMask)==(b&FactionIdentity.SystemMask);
    /// <summary>The war list's revision (moves when the escalation changes the list; 0 for a fixed file): the hunting composer's cache key.</summary>
    internal long WarRevision=>warOn?war.Revision:0;

    // ---------------------------------------------------------------- the digest
    /// <summary>
    /// The digest rows of the listed systems (the fields parser 3A6E340 reads). A system named in the file needs <paramref name="resolve"/> to find its id;
    /// one that cannot be found has no row and is logged once (its document still shows the state).
    /// </summary>
    /// <param name="portCount">The number of ports of a system, or null when unknown.</param>
    internal IReadOnlyList<(ulong Address,JsonObject Row)> DigestRows(long now,Func<string,ulong?>? resolve,Func<ulong,int?>? portCount)
    {
        if(!warOn)return [];   // the one-station test writes no digest row
        var rows=new List<(ulong,JsonObject)>();
        var tick=TickAnchor+NativeThargoidDigestServices.Shift(TickAnchor,now);
        var seen=new HashSet<ulong>();
        foreach(var listed in war.Systems)
        {
            var address=listed.Address!=0?listed.Address:Resolve(listed.Name,resolve);
            if(address==0||!seen.Add(address))continue;   // the first listing of a system wins, as in NativeThargoidWar.Find
            rows.Add((address,Row(listed,tick,address,portCount)));
        }
        if(rows.Count!=reportedRows)
        {
            reportedRows=rows.Count;
            OfflineDiagnostics.Current?.Write("info","missions","tw.world.digest","The Thargoid digest carries the listed systems.",
                new Dictionary<string,string?>{["rows"]=rows.Count.ToString(CultureInfo.InvariantCulture)});
        }
        return rows;
    }

    private ulong Resolve(string name,Func<string,ulong?>? resolve)
    {
        if(resolved.TryGetValue(name,out var address))return address;
        if(resolve?.Invoke(name) is {} found&&found!=0){resolved[name]=found;return found;}
        if(unresolved.Add(name))OfflineDiagnostics.Current?.Write("warning","missions","tw.world.no-address",
            "A system named in the war file has no known id64, so it has no digest row (put the id64 in the file).",new Dictionary<string,string?>{["system"]=name});
        return 0;
    }

    private JsonObject Row(NativeThargoidWar.WarSystem listed,long tick,ulong address,Func<ulong,int?>? portCount)
    {
        var (success,failure,progress)=listed.Phase switch
        {
            NativeThargoidWarPhase.Alert=>((string?)null,"system_state_thargoid_harvest",0.3),
            NativeThargoidWarPhase.Invasion=>("system_state_thargoid_recovery","system_state_thargoid_controlled",0.45),
            NativeThargoidWarPhase.Controlled=>("system_state_thargoid_recovery","system_state_thargoid_controlled",0.2),
            _=>((string?)null,(string?)null,0.6),
        };
        var row=new JsonObject{["state"]=SystemState(listed.Phase)};
        if(success is not null)row["success_state"]=success;
        if(failure is not null)row["failure_state"]=failure;
        row["should_be_populated"]=true;   // keeps the system with its human owner on the map (false in a Controlled row makes the client mark it Thargoid-owned)
        row["progress"]=listed.Progress??progress;
        row["complete"]=0;
        row["remaining_ports"]=listed.Phase==NativeThargoidWarPhase.Invasion?Ports(address,portCount):0;
        row["est_state_change_time"]=listed.StageDue??tick;
        row["tick_time"]=tick;
        if(listed.Phase==NativeThargoidWarPhase.Controlled)row["thargoidControlledUSS"]=true;
        if(listed.Titan)row["titan_system"]=true;
        return row;
    }

    private int Ports(ulong address,Func<ulong,int?>? portCount)
    {
        if(ports.TryGetValue(address,out var known))return known;
        var count=Math.Max(0,portCount?.Invoke(address)??0);
        ports[address]=count;
        return count;
    }

    /// <summary>The ports of a pack system (the same kinds <see cref="StarsystemWarPass"/> writes a state on).</summary>
    internal static int PortCount(SystemEconomy system)=>system.Markets.Count(market=>
        StarsystemWarPass.IsPort(StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType));
}
