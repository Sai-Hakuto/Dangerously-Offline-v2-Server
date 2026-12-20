using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// OWNER RULE (maintainer, 2026-11-29; plan 2026-11-28-edo-unkeyed-cut-economy.md): in a system served without a system key (<see cref="NativeSystemKeys.HasKey"/>
/// false: the client generates its own bodies there) that is not on the surface keep-list (env <see cref="Variable"/>), surface settlements and ports do
/// not exist. Orbital stations stay (the unkeyed remap places them star-relative). A system that later gets a key (key table) is not cut.
/// <para>Read-side only: the economy pack (<see cref="EconomyPack"/>: every reader of its systems, the route index scan included) and the galaxy store
/// (stations and placements) hand out systems without the cut markets; persisted state (market deltas, BGS, missions, saves) is never touched, so the
/// switch off restores everything. Absent or unreadable keep-list: the rule is off and every reply is byte-identical.</para>
/// <para>Surface = the unkeyed surface rule's classification (<see cref="BodySiteFields.IsSurfaceKind"/> of <see cref="StarsystemDocumentBuilder.StationType"/>:
/// dockable planet stations, Odyssey settlements, gameplay POIs). Never cut: fleet carriers, construction depots and the host's own colonisation markets
/// (<see cref="NativeColonies.IsColonyMarket"/>).</para>
/// <para>POLICY controlling faction: the system's factions stay (the pack faction table is system-level, plan finding 4). When the controller owns none of
/// the remaining markets (and some remain), the controller is the remaining market owner with the highest influence, then by name (the
/// FactionWarPolicy rule); the faction ids keep the snapshot controller (IdentityController, as BgsModel.Apply does).</para>
/// </summary>
public sealed class SurfaceCut
{
    public const string Variable="EDO_SURFACE_KEEP",Format="edo-surface-keep/1";
    public const long MaximumBytes=64L<<20;
    public const int MaximumSystems=2_000_000;

    private readonly IReadOnlySet<ulong> keep;
    private readonly Func<ulong,bool> keyed;
    private readonly ConditionalWeakTable<SystemEconomy,SystemEconomy> filtered=new();

    /// <param name="keep">The keep-list systems (never cut).</param>
    /// <param name="keyed">Whether a system has a key (the workspace: <see cref="NativeSystemKeys.HasKey"/>).</param>
    /// <param name="identity">The rule's identity for caches built from its output (the route index key).</param>
    public SurfaceCut(IEnumerable<ulong> keep,Func<ulong,bool> keyed,string identity)
    {
        this.keep=keep.ToHashSet();this.keyed=keyed;Identity=identity;
    }
    /// <summary>The keep-list hash and the key table identity: a route index built under another list or table is another index.</summary>
    public string Identity{get;}
    public int KeepCount=>keep.Count;

    // ---------------------------------------------------------------- the process rule

    private static readonly Lazy<SurfaceCut?> environment=new(()=>Load(Environment.GetEnvironmentVariable(Variable),NativeSystemKeys.HasKey,NativeSystemKeys.TableIdentity));
    private static readonly AsyncLocal<StrongBox<SurfaceCut?>?> scoped=new();
    /// <summary>The rule in force: a test scope (<see cref="Scope"/>), else the workspace's (env <see cref="Variable"/>, read once); null = off.</summary>
    public static SurfaceCut? Current=>scoped.Value is {} box?box.Value:environment.Value;
    /// <summary>Test seam: <paramref name="cut"/> is the rule for this async flow until the returned scope is disposed (parallel tests never see it).</summary>
    public static IDisposable Scope(SurfaceCut? cut)
    {
        var previous=scoped.Value;scoped.Value=new(cut);
        return new Restore(()=>scoped.Value=previous);
    }
    private sealed class Restore(Action action):IDisposable{public void Dispose()=>action();}

    /// <summary>
    /// The keep-list file at <paramref name="path"/> ({"format":"edo-surface-keep/1","systems":[address,...]}); null (rule off) when the path is
    /// absent or empty, or the file is missing, too large or invalid (logged once: an unreadable list never cuts anything).
    /// </summary>
    public static SurfaceCut? Load(string? path,Func<ulong,bool> keyed,string keyTable)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            var info=new FileInfo(path.Trim());
            if(!info.Exists)throw new FileNotFoundException("The surface keep-list file does not exist.");
            if(info.Length>MaximumBytes)throw new InvalidDataException("The surface keep-list file exceeds its bound.");
            var bytes=File.ReadAllBytes(info.FullName);
            var systems=Parse(bytes);
            var identity=Convert.ToHexStringLower(SHA256.HashData(bytes))[..16]+"-"+keyTable;
            var cut=new SurfaceCut(systems,keyed,identity);
            OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.surface-cut.on",
                "Surface settlements of systems without a system key that are not on the keep-list are cut (orbital stations stay).",
                new Dictionary<string,string?>{["keep"]=cut.KeepCount.ToString(CultureInfo.InvariantCulture),["identity"]=identity,["label"]="POLICY"});
            return cut;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or FormatException or OverflowException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.surface-cut.unreadable",
                Variable+" names a keep-list that cannot be read; the surface cut is off (nothing is cut).",exception:error);
            return null;
        }
    }
    internal static HashSet<ulong> Parse(byte[] bytes)
    {
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
            ||!root.TryGetProperty("systems",out var list)||list.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("The surface keep-list has another format.");
        if(list.GetArrayLength()>MaximumSystems)throw new InvalidDataException("The surface keep-list lists too many systems.");
        var systems=new HashSet<ulong>();
        foreach(var item in list.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Number||!item.TryGetUInt64(out var address)||address is 0 or >Galaxy.GalaxyJson.SystemMask)
                throw new InvalidDataException("The surface keep-list holds an invalid system address.");
            systems.Add(address);
        }
        return systems;
    }

    // ---------------------------------------------------------------- the rule

    /// <summary>True when the surface markets of <paramref name="system"/> are cut: no system key and not on the keep-list.</summary>
    public bool Cuts(ulong system)=>system!=0&&!keep.Contains(system)&&!keyed(system);

    /// <summary>A market the rule cuts in a cut system: a surface port, settlement or POI (never a carrier, a depot or the host's colony market).</summary>
    public static bool SurfaceMarket(EconomyMarket market)
        =>!market.IsFleetCarrier&&!NativeColonies.IsColonyMarket(market.MarketId)
          &&BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType);

    /// <summary>
    /// <paramref name="system"/> without its cut markets (the same object when nothing is cut). One filtered object per source object, so the identity
    /// caches downstream (documents, boards) keep working.
    /// </summary>
    public SystemEconomy Apply(SystemEconomy system)
    {
        if(!Cuts(system.Address))return system;
        if(filtered.TryGetValue(system,out var known))return known;
        var result=Filter(system);
        return filtered.GetValue(system,_=>result);
    }
    /// <summary><see cref="Apply"/> for a nullable read.</summary>
    public static SystemEconomy? Applied(SystemEconomy? system)=>system is not null&&Current is {} cut?cut.Apply(system):system;

    private static SystemEconomy Filter(SystemEconomy system)
    {
        var gone=system.Markets.Where(SurfaceMarket).Select(market=>market.MarketId).ToHashSet();
        if(gone.Count==0)return system;
        var markets=system.Markets.Where(market=>!gone.Contains(market.MarketId)).ToArray();
        var result=system with{Markets=markets,SurfaceCutMarkets=gone.Count};
        var controller=system.ControllingFaction;
        if(Successor(controller?.Name,markets,system.Factions) is not {} next||controller is null)return result;
        return result with
        {
            ControllingFaction=next,
            Allegiance=next.Allegiance.Length>0?next.Allegiance:system.Allegiance,Government=next.Government.Length>0?next.Government:system.Government,
            IdentityController=system.IdentityController??controller.Name,
            IdentityNames=system.IdentityNames.Count>0?system.IdentityNames:system.Factions.Select(faction=>faction.Name).ToArray(),
        };
    }

    /// <summary>
    /// POLICY controller of a cut view: null when <paramref name="controller"/> still owns a remaining market (or none remains, or it is unknown); else the
    /// remaining market owner with the highest influence, then by name (the FactionWarPolicy rule). Shared by the pack view and the BGS overlay
    /// (BgsModel.Apply), so a controller the simulation keeps from the raw seed follows the same rule on every outward read.
    /// </summary>
    public static EconomyFaction? Successor(string? controller,IEnumerable<EconomyMarket> remaining,IEnumerable<EconomyFaction> factions)
    {
        var owners=remaining.Where(market=>!market.IsFleetCarrier&&market.ControllingFaction.Length>0).Select(market=>market.ControllingFaction).ToHashSet(StringComparer.Ordinal);
        if(controller is null||owners.Count==0||owners.Contains(controller))return null;
        return factions.Where(faction=>owners.Contains(faction.Name)).OrderByDescending(faction=>faction.Influence??0).ThenBy(faction=>faction.Name,StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>
    /// Whether the rule cuts this market: a pure function of the rule (no key, not kept) and the market as the uncut sources list it
    /// (<paramref name="uncut"/>: the raw pack market, else the galaxy store's station or sidecar site; null = unknown, never cut).
    /// </summary>
    public bool CutsMarket(ulong system,EconomyMarket? uncut)=>uncut is not null&&Cuts(system)&&SurfaceMarket(uncut);
}
