using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// TEST-ONLY background simulation (EDO_BGS_BACKGROUND, default off; docs/universe-sim/REPORT-2026-11-20.md). The BGS simulates only systems a commander
/// touched (testing_tools/living-world/backend/BGS.md section 1); every other system serves the frozen pack snapshot, so its wars never end and no new one
/// starts. This keeps the populated systems around a few owner-named anchors simulated although nobody visits them (the Colonia region, a hub).
/// <para>Value: up to <see cref="MaximumAnchors"/> entries <c>id64:radius</c> separated by "," (radius 0..<see cref="MaximumRadiusLy"/> ly), e.g.
/// <c>3238296097059:100</c> for the Colonia region. Absent, empty, 0, off or false: off. Anything else is off and logged.</para>
/// <para>Bounds (POLICY): at most <see cref="MaximumSystems"/> systems, each anchor's own system first, then its neighbours nearest first, from the mission
/// neighbour index (no shard). Their pack baselines are streamed on a background thread, shard by shard with <see cref="Pause"/> between shards, by a
/// reader that touches neither the pack's cache nor its parse gate (EconomyPack.ScanSystems over the listed systems), so no request ever waits for it.
/// The BGS seeds a system only once its baseline is here (<see cref="NativeBgsServices.Background"/>). Commodity rows are dropped: the BGS reads none.</para>
/// </summary>
internal sealed class NativeBgsBackground
{
    internal const string Variable="EDO_BGS_BACKGROUND";
    internal const int MaximumAnchors=8,MaximumSystems=256;
    internal const double MaximumRadiusLy=100;
    internal static readonly TimeSpan DefaultPause=TimeSpan.FromSeconds(2);
    internal sealed record Anchor(ulong Address,double RadiusLy);

    internal IReadOnlyList<Anchor> Anchors{get;}
    internal TimeSpan Pause{get;}
    private readonly Func<NativeMissionNeighbourIndex?> neighbours;
    private readonly Action<IReadOnlyList<ulong>,TimeSpan,Action<SystemEconomy>> scan;
    private (ulong Address,SystemEconomy Baseline)[] ready=[];
    private HashSet<ulong>? members;
    private int started;

    /// <param name="neighbours">The mission neighbour index, or null while it builds (nothing is resolved or read until it is ready).</param>
    /// <param name="scan">Streams the listed pack systems to the callback, with the pause between shards (called on the background thread only).</param>
    /// <param name="unavailable">True when the neighbour index can never be built (logged once); null: unknown.</param>
    internal NativeBgsBackground(IReadOnlyList<Anchor> anchors,Func<NativeMissionNeighbourIndex?> neighbours,Action<IReadOnlyList<ulong>,TimeSpan,Action<SystemEconomy>> scan,TimeSpan? pause=null,
        Func<bool>? unavailable=null)
    {Anchors=anchors;this.neighbours=neighbours;this.scan=scan;Pause=pause??DefaultPause;this.unavailable=unavailable;}

    /// <summary>The anchors of a switch value; null: off (an invalid value is logged).</summary>
    internal static IReadOnlyList<Anchor>? Parse(string? value)
    {
        var text=(value??"").Trim();
        if(text.Length==0||text is "0"||text.Equals("off",StringComparison.OrdinalIgnoreCase)||text.Equals("false",StringComparison.OrdinalIgnoreCase))return null;
        var anchors=new List<Anchor>();
        foreach(var entry in text.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var parts=entry.Split(':');
            if(parts.Length!=2||!ulong.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||address>FactionIdentity.SystemMask
                ||!double.TryParse(parts[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var radius)||!double.IsFinite(radius)||radius is <0 or >MaximumRadiusLy
                ||anchors.Count>=MaximumAnchors||anchors.Any(a=>a.Address==address))
            {
                OfflineDiagnostics.Current?.Write("warning","economy","bgs.background.invalid",
                    "EDO_BGS_BACKGROUND takes up to 8 distinct entries id64:radius (radius 0..100 ly) separated by ','; the background simulation stays off.");
                return null;
            }
            anchors.Add(new(address,radius));
        }
        return anchors.Count==0?null:anchors;
    }

    /// <summary>The process's switch (null: off).</summary>
    internal static NativeBgsBackground? FromEnvironment(Func<NativeMissionNeighbourIndex?> neighbours,Action<IReadOnlyList<ulong>,TimeSpan,Action<SystemEconomy>> scan,
        Func<string,string?>? variable=null,Func<bool>? unavailable=null)
    {
        if(Parse((variable??Environment.GetEnvironmentVariable)(Variable)) is not {} anchors)return null;
        OfflineDiagnostics.Current?.Write("warning","economy","bgs.background.on","The background simulation is on (EDO_BGS_BACKGROUND, a TEST switch): systems around its anchors are simulated without a visit.",
            new Dictionary<string,string?>{["anchors"]=anchors.Count.ToString(CultureInfo.InvariantCulture)});
        return new(anchors,neighbours,scan,unavailable:unavailable);
    }

    /// <summary>The systems the anchors name, at most <see cref="MaximumSystems"/>: each anchor itself, then its populated neighbours within its radius,
    /// nearest first; an anchor the index does not know adds only itself.</summary>
    internal static IReadOnlyList<ulong> Systems(IReadOnlyList<Anchor> anchors,NativeMissionNeighbourIndex index)
    {
        var list=new List<ulong>();
        void Add(ulong address){address&=FactionIdentity.SystemMask;if(list.Count<MaximumSystems&&!list.Contains(address))list.Add(address);}
        foreach(var anchor in anchors)
        {
            Add(anchor.Address);
            if(index.Coordinates(anchor.Address) is {} centre)
                foreach(var near in index.Near(centre,anchor.Address,anchor.RadiusLy,MaximumSystems))Add(near.System);
        }
        return list;
    }

    /// <summary>The warm systems so far, in <see cref="Systems"/> order. The first call after the neighbour index is ready resolves the systems and starts the
    /// reading thread.</summary>
    internal IReadOnlyList<(ulong Address,SystemEconomy Baseline)> Ready()
    {
        if(Volatile.Read(ref started)!=0)return Volatile.Read(ref ready);
        // A failed resolution (the index read or the systems) changes nothing and is retried by the next call; only a success starts the reader, once.
        try
        {
            if(neighbours() is not {} index){if(unavailable?.Invoke()==true)Unresolved(null);return Volatile.Read(ref ready);}
            var systems=Systems(Anchors,index);
            if(Interlocked.CompareExchange(ref started,1,0)==0)
            {
                Volatile.Write(ref members,systems.ToHashSet());
                _=Task.Run(()=>Warm(systems));
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException){Unresolved(error);}
        return Volatile.Read(ref ready);
    }
    /// <summary>Logs once that the switch's systems cannot be resolved (yet): only the anchors themselves count as members meanwhile.</summary>
    private void Unresolved(Exception? error)
    {
        if(Interlocked.Exchange(ref unresolvedLogged,1)!=0)return;
        OfflineDiagnostics.Current?.Write("warning","economy","bgs.background.unresolved",
            "The background simulation's systems cannot be resolved (the neighbour index is unavailable or failed); only the anchor systems count as background, every other system keeps its normal baseline.",
            exception:error);
    }
    private int unresolvedLogged;
    private readonly Func<bool>? unavailable;
    /// <summary>
    /// True for a system of the switch. While the switch's systems are not resolved (the neighbour index still builds, or never will) only the anchors count:
    /// every other system keeps its normal baseline, so a permanently missing index never starves the commander's own systems (NativeBgsServices.Place, Gate).
    /// </summary>
    internal bool Member(ulong address)
    {
        address&=FactionIdentity.SystemMask;
        return Volatile.Read(ref members) is {} known?known.Contains(address):Anchors.Any(anchor=>anchor.Address==address);
    }

    /// <summary>Reads the systems' baselines (synchronous; tests call it directly) and publishes them as they arrive, in <paramref name="systems"/> order.</summary>
    internal void Warm(IReadOnlyList<ulong> systems)
    {
        Volatile.Write(ref members,systems.ToHashSet());
        var rank=systems.Select((address,i)=>(address,i)).ToDictionary(x=>x.address,x=>x.i);
        var done=new SortedDictionary<int,(ulong,SystemEconomy)>();
        try
        {
            scan(systems,Pause,system=>
            {
                if(!rank.TryGetValue(system.Address&FactionIdentity.SystemMask,out var i))return;
                done[i]=(system.Address&FactionIdentity.SystemMask,Slim(system));
                Volatile.Write(ref ready,done.Values.ToArray());
            });
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.background.failed","The background simulation's systems could not all be read; the read ones are simulated.",exception:error);}
        OfflineDiagnostics.Current?.Write("info","economy","bgs.background.ready","The background simulation's systems are read.",new Dictionary<string,string?>
            {["systems"]=done.Count.ToString(CultureInfo.InvariantCulture),["wanted"]=systems.Count.ToString(CultureInfo.InvariantCulture)});
    }

    /// <summary>The source the BGS takes (<see cref="NativeBgsServices.Background"/>).</summary>
    internal NativeBgsServices.BackgroundSource Source=>new(Ready,Member);

    /// <summary>The system without commodity rows (the BGS reads none; a warm baseline then costs a few kilobytes).</summary>
    internal static SystemEconomy Slim(SystemEconomy system)=>system with{Markets=system.Markets.Select(m=>m.Commodities.Count==0?m:m with{Commodities=[]}).ToArray()};
}
