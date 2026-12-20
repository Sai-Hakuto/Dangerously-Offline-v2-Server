using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Local war simulation input (format edo-conflict-overrides/1, env <see cref="Variable"/>): per system, conflicts to serve in place of (or in
/// addition to) the economy pack's faction states. Format:
/// <c>{"format":"edo-conflict-overrides/1","systems":{"&lt;address&gt;":{"replacePack":bool,"conflicts":[{"type":"war"|"civilwar"|"election",
/// "factions":["attacker name","other name"]}]}}}</c>.
/// Applied to the pack system before the document is built: both factions get the conflict as their active state (other war/civil
/// war/election states of the two are removed), and the pair is written as an explicit conflictDetails entry (attacker = first name, status
/// active). <c>replacePack</c> first clears every war/civil war/election state of the system (an empty list then means peace). Names must be
/// factions the pack lists in that system; an entry naming another faction is ignored (reported once). Everything downstream (conflict zones,
/// battlesites, factionconflicts, market states) follows the document. Invalid files refuse the whole override (reported; pack states only).
/// With the background simulation on (BGS.md) the override is applied after it and stays a fixed override: its pairs win over simulated ones.
/// </summary>
public sealed class ConflictOverrides
{
    public const string Variable="EDO_CONFLICT_OVERRIDES",Format="edo-conflict-overrides/1";
    private const long MaximumBytes=4L*1024*1024;
    private const int MaximumConflicts=16;
    private const ulong SystemMask=(1UL<<55)-1;
    /// <summary>Pack state labels of the conflict codes (MarketModel.NormalizeState maps them back).</summary>
    private static readonly IReadOnlyDictionary<string,string> Labels=new Dictionary<string,string>(StringComparer.Ordinal)
        {["war"]="War",["civilwar"]="Civil War",["election"]="Election"};
    public sealed record Conflict(string Type,string Attacker,string Other);
    public sealed record SystemOverride(bool ReplacePack,IReadOnlyList<Conflict> Conflicts);
    private readonly IReadOnlyDictionary<ulong,SystemOverride> systems;
    private readonly HashSet<string> reported=[];
    private readonly Lock gate=new();
    private ConflictOverrides(IReadOnlyDictionary<ulong,SystemOverride> systems)=>this.systems=systems;

    public int Count=>systems.Count;
    public SystemOverride? Find(ulong address)=>systems.GetValueOrDefault(address);

    /// <summary>The file named by <see cref="Variable"/>; null when unset or invalid (reported).</summary>
    public static ConflictOverrides? FromEnvironment()
    {
        var path=Environment.GetEnvironmentVariable(Variable);
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            var overrides=Load(Path.GetFullPath(path.Trim()));
            OfflineDiagnostics.Current?.Write("info","data.authority","conflict.overrides.activated","Conflict overrides verified.",
                new Dictionary<string,string?>{["systems"]=overrides.Count.ToString(CultureInfo.InvariantCulture)});
            return overrides;
        }
        catch(Exception error)when(error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","conflict.overrides.invalid","Conflict overrides are unusable; pack faction states only.",exception:error);
            return null;
        }
    }

    public static ConflictOverrides Load(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new FileNotFoundException("Conflict override file not found.",path);
        if(info.Length>MaximumBytes)throw new InvalidDataException("Conflict override file exceeds its bound.");
        using var document=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(document.RootElement);
    }

    public static ConflictOverrides Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("Conflict override file has an unsupported format.");
        if(!root.TryGetProperty("systems",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Conflict override file lacks systems.");
        var systems=new Dictionary<ulong,SystemOverride>();
        foreach(var entry in map.EnumerateObject())
        {
            if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||address>SystemMask||entry.Value.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Conflict override file has an invalid system entry.");
            var replace=entry.Value.TryGetProperty("replacePack",out var r)&&r.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,
                _=>throw new InvalidDataException("Conflict override replacePack must be a boolean.")};
            if(!entry.Value.TryGetProperty("conflicts",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumConflicts)
                throw new InvalidDataException("Conflict override conflicts must be a short list.");
            var conflicts=new List<Conflict>();var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var c in list.EnumerateArray())
            {
                if(c.ValueKind!=JsonValueKind.Object||!c.TryGetProperty("type",out var t)||t.ValueKind!=JsonValueKind.String||!Labels.ContainsKey(t.GetString()!)
                    ||!c.TryGetProperty("factions",out var f)||f.ValueKind!=JsonValueKind.Array||f.GetArrayLength()!=2
                    ||f.EnumerateArray().Any(n=>n.ValueKind!=JsonValueKind.String||n.GetString() is not {Length:>0 and <=256}))
                    throw new InvalidDataException("Conflict override entry needs a type (war, civilwar, election) and two faction names.");
                var attacker=f[0].GetString()!;var other=f[1].GetString()!;
                if(attacker==other||!names.Add(attacker)||!names.Add(other))throw new InvalidDataException("A faction can take part in one overridden conflict per system.");
                conflicts.Add(new(t.GetString()!,attacker,other));
            }
            if(!systems.TryAdd(address,new(replace,conflicts)))throw new InvalidDataException("Conflict override file lists a system twice.");
        }
        return new(systems);
    }

    /// <summary>The pack system with the override applied (unchanged when the system has none).</summary>
    public SystemEconomy Apply(SystemEconomy system)
    {
        ArgumentNullException.ThrowIfNull(system);
        if(Find(system.Address) is not {} entry)return system;
        var codes=Labels.Keys.ToHashSet(StringComparer.Ordinal);
        var known=system.Factions.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal);
        var conflicts=new List<Conflict>();
        foreach(var c in entry.Conflicts)
        {
            if(known.Contains(c.Attacker)&&known.Contains(c.Other)){conflicts.Add(c);continue;}
            var key=system.Address.ToString(CultureInfo.InvariantCulture)+"|"+c.Attacker+"|"+c.Other;
            lock(gate)
                if(reported.Add(key))
                    OfflineDiagnostics.Current?.Write("warning","data.authority","conflict.overrides.unknown-faction",
                        "Conflict override names a faction the pack does not list in this system; ignored.",
                        new Dictionary<string,string?>{["system"]=system.Address.ToString(CultureInfo.InvariantCulture),["type"]=c.Type});
        }
        bool Conflicting(string state)=>codes.Contains(MarketModel.NormalizeState(state));
        IReadOnlyList<string> Clean(IReadOnlyList<string> states)=>states.Where(s=>!Conflicting(s)).ToArray();
        EconomyFaction Map(EconomyFaction faction)
        {
            var part=conflicts.FirstOrDefault(c=>c.Attacker==faction.Name||c.Other==faction.Name);
            if(part is null&&!entry.ReplacePack)return faction;
            var active=Clean(faction.ActiveStates);var pending=Clean(faction.PendingStates);
            if(part is not null)active=active.Prepend(Labels[part.Type]).ToArray();
            var state=part is not null?Labels[part.Type]:Conflicting(faction.State)?(active.FirstOrDefault()??"None"):faction.State;
            return faction with{State=state,ActiveStates=active,PendingStates=pending};
        }
        var factions=system.Factions.Select(Map).ToArray();
        // Markets owned by an overridden faction carry its conflict as their controlling-faction state (market bgs_state, price rules).
        EconomyMarket MapMarket(EconomyMarket market)
        {
            var part=conflicts.FirstOrDefault(c=>c.Attacker==market.ControllingFaction||c.Other==market.ControllingFaction);
            if(part is not null)return market with{ControllingFactionState=Labels[part.Type]};
            return entry.ReplacePack&&Conflicting(market.ControllingFactionState)
                ?market with{ControllingFactionState="None"}:market;
        }
        var markets=system.Markets.Select(MapMarket).ToArray();
        var controller=system.ControllingFaction is {} cf?factions.FirstOrDefault(f=>f.Name==cf.Name)??cf:null;
        // Background-simulation conflicts (BgsModel) yield to the override: replacePack drops them all, otherwise those of an overridden faction.
        var named=conflicts.SelectMany(c=>new[]{c.Attacker,c.Other}).ToHashSet(StringComparer.Ordinal);
        var simulated=entry.ReplacePack?[]:system.BgsConflicts.Where(c=>!named.Contains(c.A)&&!named.Contains(c.B)).ToArray();
        return system with{Factions=factions,ControllingFaction=controller,Markets=markets,ConflictPairs=conflicts.Select(c=>(c.Type,c.Attacker,c.Other)).ToArray(),
            BgsConflicts=simulated};
    }
}
