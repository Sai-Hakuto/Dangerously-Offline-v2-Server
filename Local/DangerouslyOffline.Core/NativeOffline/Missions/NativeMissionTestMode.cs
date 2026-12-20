using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Which test-mode destination list a family's <see cref="NativeMissionFamily.Generate"/> sees (<see cref="NativeMissionTestMode"/>).</summary>
internal enum NativeMissionTestTarget
{
    /// <summary>Station destinations (courier, delivery, passengers): other markets of the current system first, else the nearest systems.</summary>
    Station,
    /// <summary>A target system (assassinate, salvage): the nearest other system; the current system in <see cref="NativeMissionTestMode.TargetsHere"/>.</summary>
    System,
    /// <summary>A pirate target system (massacre): the nearest other system with an Anarchy faction; the current system in "here" mode.</summary>
    PirateSystem,
}

/// <summary>
/// OWNER TEST AID, mission test mode (EDO_MISSION_TESTMODE, default off; space-missions design 4.1, POLICY): every space family verifiable end to end
/// in minutes. Values: absent or "0" off; "on" fast parameters; "expiry" fast parameters and short expiries; "here" fast parameters with the
/// target-system families targeting the current system. The explicit ax-cyclops/basilisk/medusa/hydra compatibility presets inherit "here";
/// only base Massacre offers gain the selected interceptor predicate. Any other value is off (logged).
/// <para>Test mode changes parameters only: destinations close by (<see cref="Plan"/>), small quantities (each family's
/// <see cref="NativeMissionFamily.TestParameters"/>, which re-applies the family's own reward formula to them), 2 h expiries, a board (normal lifetime; a board
/// built without test mode is replaced at once) with at least one offer of every enabled family. Captured semantic timers (courier kind-2 120 s, massacre arrival 128 s,
/// passenger failure at expiry − 1400 s) and every reward, reputation and influence formula are unchanged. Each test-mode offer is marked
/// (<see cref="NativeMissionOffer.TestMode"/>); an accepted one keeps its stored parameters when the mode is turned off. The mission replay and
/// the synthetic drive always run with <see cref="Off"/>. Independent of <see cref="NativeMissionGate.OptInVariable"/> (which chooses families).</para>
/// </summary>
internal sealed class NativeMissionTestMode
{
    internal enum Kind{Off,On,Expiry,Here,AxCyclops,AxBasilisk,AxMedusa,AxHydra}
    internal const string Variable="EDO_MISSION_TESTMODE";
    /// <summary>Offer and mission expiry; "expiry" mode: 10 min, passengers 30 min (their failure timer at expiry − 1400 s stays in the future).</summary>
    internal const long MissionSeconds=2*3600,ShortSeconds=10*60,ShortPassengerSeconds=30*60;
    /// <summary>Near station destinations: at most this many other systems, within this distance.</summary>
    internal const int NearSystems=2;
    internal const double NearLy=20;
    internal const int MassacreKills=2,WingCargoUnits=6,SalvageUnits=1,VipPassengers=1,EvacuationPassengers=2;

    internal Kind Mode{get;}
    private NativeMissionTestMode(Kind mode){Mode=mode;}
    internal static NativeMissionTestMode Off{get;}=new(Kind.Off);
    internal static NativeMissionTestMode On{get;}=new(Kind.On);
    internal static NativeMissionTestMode ShortExpiries{get;}=new(Kind.Expiry);
    internal static NativeMissionTestMode Here{get;}=new(Kind.Here);
    private static NativeMissionTestMode AxCyclops{get;}=new(Kind.AxCyclops);
    private static NativeMissionTestMode AxBasilisk{get;}=new(Kind.AxBasilisk);
    private static NativeMissionTestMode AxMedusa{get;}=new(Kind.AxMedusa);
    private static NativeMissionTestMode AxHydra{get;}=new(Kind.AxHydra);
    /// <summary>Source-backed additional tags; compatibility presets, not official TW mission families.</summary>
    internal string? InterceptorTag=>Mode switch{Kind.AxCyclops=>"Cyclops",Kind.AxBasilisk=>"Basilisk",Kind.AxMedusa=>"Medusa",Kind.AxHydra=>"Hydra",_=>null};
    internal static bool IsInterceptorTag(string tag)=>tag is "Cyclops" or "Basilisk" or "Medusa" or "Hydra";
    /// <summary>Persisted existing fields identify accepted presets even after the process mode changes. Variants are excluded.</summary>
    internal static bool IsInterceptorOffer(NativeMissionOffer offer)=>offer.TestMode&&offer.Family=="Massacre"&&IsInterceptorTag(offer.TargetTag);
    /// <summary>No new save field: rebuild only when an affected base Massacre offer differs from the requested preset. Other legacy mode transitions retain their rules.</summary>
    internal bool ReplacesInterceptorBoard(IEnumerable<NativeMissionOffer> offers)=>offers.Where(o=>o.Family=="Massacre")
        .Any(o=>InterceptorTag is {} tag? !o.TestMode||o.TargetTag!=tag:IsInterceptorOffer(o));
    internal bool Enabled=>Mode!=Kind.Off;
    internal bool ShortExpiry=>Mode==Kind.Expiry;
    /// <summary>"here": the target-system families target the current system (open question 2 of the design: does arrival progress fire there?).</summary>
    internal bool TargetsHere=>Mode==Kind.Here||InterceptorTag is not null;
    public override string ToString()=>InterceptorTag is {} tag?"ax-"+tag.ToLowerInvariant():Mode switch{Kind.On=>"on",Kind.Expiry=>"expiry",Kind.Here=>"here",_=>"off"};

    /// <summary>The switch value as parsed: null for an unknown value.</summary>
    internal static NativeMissionTestMode? Parse(string? value)=>(value??"").Trim().ToLowerInvariant() switch
        {""or"0"=>Off,"on"=>On,"expiry"=>ShortExpiries,"here"=>Here,
            "ax-cyclops"=>AxCyclops,"ax-basilisk"=>AxBasilisk,"ax-medusa"=>AxMedusa,"ax-hydra"=>AxHydra,_=>null};
    private static readonly Lazy<NativeMissionTestMode> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's mode, read once per process; the first read logs one "missions/testmode.on" warning when it is on.</summary>
    internal static NativeMissionTestMode FromEnvironment()=>environment.Value;
    internal static NativeMissionTestMode FromValue(string? value)
    {
        var mode=Parse(value);
        if(mode is null)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.invalid","The mission test mode value is not recognised; test mode stays off.",
                new Dictionary<string,string?>{["variable"]=Variable,["length"]=(value?.Length??0).ToString(CultureInfo.InvariantCulture)});
            return Off;
        }
        if(mode.Enabled)
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.on","Mission test mode is on: near destinations, small quantities and short expiries (owner test aid).",
                new Dictionary<string,string?>{["mode"]=mode.ToString()});
        return mode;
    }

    // ---------------------------------------------------------------- clamp rules (design 4.1 table)
    /// <summary>The test-mode expiry of an offer generated at <paramref name="now"/> (never later than the family's own).</summary>
    internal long Expiry(long now,long current,bool passengers=false)=>
        Math.Min(current,now+(ShortExpiry?(passengers?ShortPassengerSeconds:ShortSeconds):MissionSeconds));
    /// <summary>Cargo tonnes of delivery, mining and commodity altruism: 1..4, derived from the drawn quantity so boards still vary.</summary>
    internal static int CargoUnits(int units)=>1+(int)((uint)units%4);
    /// <summary>Bulk passengers: 1..2, derived from the drawn count.</summary>
    internal static int BulkPassengers(int count)=>1+(int)((uint)count%2);

    // ---------------------------------------------------------------- destinations
    /// <summary>The test-mode destination lists of one board, each null when nothing near qualifies (the family then keeps the normal list and the
    /// board logs "missions/testmode.no-near-destination").</summary>
    internal sealed record Plan(IReadOnlyList<NativeMissionDestination>? Near,IReadOnlyList<NativeMissionDestination>? Target,IReadOnlyList<NativeMissionDestination>? PirateTarget)
    {
        internal IReadOnlyList<NativeMissionDestination>? For(NativeMissionTestTarget kind)=>kind switch
            {NativeMissionTestTarget.System=>Target,NativeMissionTestTarget.PirateSystem=>PirateTarget,_=>Near};
    }
    /// <summary>
    /// Reorders and bounds the normal destination candidates (<paramref name="normal"/>: the current system's other markets and the markets of the
    /// candidate systems within 50 ly) and adds the nearest neighbour systems (<paramref name="nearest"/>: the destinations of the nearest
    /// populated pack system that yields one, and of the nearest within 50 ly with an Anarchy faction, both among the pack shards the board already
    /// reads; both null without a neighbour source or without a neighbour in those shards, and then "nearest" is among the normal candidates only). Near: the other markets of the current system, else the markets of the nearest
    /// <see cref="NearSystems"/> systems within <see cref="NearLy"/>. Target: the markets of the nearest other system (the current system in "here"
    /// mode). Pirate target: the nearest other system whose pack lists an Anarchy faction, else the target (logged "missions/testmode.no-pirate-system").
    /// </summary>
    internal Plan Destinations(IReadOnlyList<NativeMissionDestination> normal,ulong system,Func<ulong,SystemEconomy?> pack,
        (IReadOnlyList<NativeMissionDestination>? Target,IReadOnlyList<NativeMissionDestination>? Pirate) nearest=default)
    {
        var here=system&FactionIdentity.SystemMask;
        var local=normal.Where(value=>(value.System&FactionIdentity.SystemMask)==here).ToArray();
        var others=normal.Where(value=>(value.System&FactionIdentity.SystemMask)!=here).GroupBy(value=>value.System)
            .OrderBy(group=>group.First().DistanceLy).ThenBy(group=>group.Key).Select(group=>group.ToArray()).ToArray();
        // Owner rule (v58): station families prefer orbital destinations; landing at a surface port or settlement is slow to test. Orbital
        // markets of this system first, then of the near systems; only without any orbital one the surface markets as before. A family
        // that needs a settlement (on-foot) yields nothing here and keeps its normal destinations (FillTest).
        static bool Orbital(NativeMissionDestination value)=>!value.Surface&&!value.Settlement;
        var nearSystems=others.Where(group=>group[0].DistanceLy<=NearLy).Take(NearSystems).ToArray();
        var near=local.Where(Orbital).ToArray() is {Length:>0} localOrbital?localOrbital
            :nearSystems.SelectMany(group=>group).Where(Orbital).ToArray() is {Length:>0} nearOrbital?nearOrbital
            :local.Length>0?local:nearSystems.SelectMany(group=>group).ToArray();
        if(near.Length==0)
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-near-destination","No other market in this system and none within 20 ly: station families keep the normal destinations.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["kind"]="station"});
        var target=TargetsHere?null:Nearer(others.Length>0?others[0]:null,Other(nearest.Target));
        // "here" needs another market in this system (the docked one is never a destination); without one the target families keep the normal list.
        if(TargetsHere&&local.Length==0||!TargetsHere&&target is null)
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-near-destination","No test-mode target system: the target-system families keep the normal destinations.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["kind"]="target"});
        if(TargetsHere)return new(near.Length>0?near:null,local.Length>0?local:null,local.Length>0?local:null);
        var pirate=Nearer(others.FirstOrDefault(group=>pack(group[0].System)?.Factions.Any(faction=>NativeMissionFamily.Government(faction.Government)=="Anarchy")==true),
            Other(nearest.Pirate));
        if(pirate is null&&target is not null)
            OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-pirate-system","No nearby system lists an Anarchy faction: the massacre targets the nearest other system.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture)});
        return new(near.Length>0?near:null,target,pirate??target);
        // A neighbour list of one other system (never this one), else null.
        IReadOnlyList<NativeMissionDestination>? Other(IReadOnlyList<NativeMissionDestination>? list)=>
            list is {Count:>0}&&list.All(value=>(value.System&FactionIdentity.SystemMask)!=here)?list:null;
    }
    /// <summary>The nearer of two one-system destination lists (ties: the lower system address; the first when equal), null when both are.</summary>
    private static IReadOnlyList<NativeMissionDestination>? Nearer(IReadOnlyList<NativeMissionDestination>? a,IReadOnlyList<NativeMissionDestination>? b)
    {
        if(a is null||b is null)return a??b;
        return b[0].DistanceLy<a[0].DistanceLy||b[0].DistanceLy==a[0].DistanceLy&&b[0].System<a[0].System?b:a;
    }
}
