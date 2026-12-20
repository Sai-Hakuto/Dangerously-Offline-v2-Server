using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The safety rules of the station looks (docs/STATION-STATES.md, "Safety rules"). Every <c>market_state</c> the server writes, from the war file
/// (EDO_TW_WORLD) or the one-station test (EDO_STATION_STATE_TEST), and every dark value already in a served document passes <see cref="Admit"/>; the
/// starsystem route then applies <see cref="MustGuard"/> for the commander who asks.
/// <para>Dark values (<c>tw_Abandoned</c>, <c>offline</c>): the station has no services and no docking (EVIDENCE: the official Wellington capture of
/// 2026-11-17 for <c>tw_abandoned</c>; INFERRED for <c>offline</c>).</para>
/// <para>CRASH RULE (EVIDENCE: three repros in the official client on 2026-11-17, Ezra Point; public Frontier issue 74139, also Sherrill Orbital): an
/// Ocellus/Bernal starport with <c>tw_abandoned</c> crashes the client on instance join. Never served until the owner tests it offline.</para>
/// </summary>
internal static class NativeStationStateSafety
{
    /// <summary>The served spellings of the dark values (the client decoder 346C050 compares case-insensitively).</summary>
    internal const string Abandoned="tw_Abandoned",Offline="offline";
    /// <summary>
    /// POLICY (owner task 2026-11-17): the pack market types (<see cref="EconomyMarket.Type"/>, the dump vocabulary of GalaxyStore.DisplayType) a dark
    /// value may be served on: Coriolis, Orbis, outposts and planetary ports. Every other type, and an unknown one, is refused: Ocellus/Bernal (the
    /// crash rule), Dodec, asteroid bases, megaships, carriers, settlements. Offline follows the same list out of caution (its look is untested).
    /// </summary>
    internal static readonly IReadOnlyList<string> DarkModels=["Coriolis Starport","Orbis Starport","Outpost","Planetary Outpost","Planetary Port"];

    internal static bool IsDark(string value)=>value.Equals(Abandoned,StringComparison.OrdinalIgnoreCase)||value.Equals(Offline,StringComparison.OrdinalIgnoreCase);
    internal static bool IsAbandoned(string value)=>value.Equals(Abandoned,StringComparison.OrdinalIgnoreCase);
    /// <summary>An Ocellus or Bernal station model (pack "Ocellus Starport"; colony template BernalSphere*).</summary>
    internal static bool CrashModel(string? model)=>model is not null&&(model.Contains("ocellus",StringComparison.OrdinalIgnoreCase)||model.Contains("bernal",StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The value served for a port: <paramref name="value"/> itself, or "" with the reason when a dark value is refused for the station model
    /// (<paramref name="model"/>: the pack market type, null when unknown). Values that are not dark pass unchanged.
    /// </summary>
    internal static (string Served,string? Refusal) Admit(string value,string? model)
    {
        if(!IsDark(value))return (value,null);
        if(IsAbandoned(value)&&CrashModel(model))return ("","crash-rule-ocellus-bernal");
        if(model is null||model.Trim().Length==0)return ("","unknown-model");
        if(!DarkModels.Contains(model.Trim(),StringComparer.OrdinalIgnoreCase))return ("","model-not-allowed");
        return (value,null);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Market,string Reason),byte> refusedLogged=new();
    /// <summary>
    /// The gate of one system's document for <see cref="StarsystemWarPass"/>: <see cref="Admit"/> with the station model from <paramref name="model"/>
    /// (the pack market type by market id; null refuses every dark value). Each refusal is logged once per market and reason (category "missions",
    /// event "station.state.refused"; the crash rule names itself).
    /// </summary>
    internal static Func<ulong,string,string> Gate(ulong system,Func<ulong,string?>? model)=>(market,value)=>
    {
        if(!IsDark(value))return value;
        string? type=null;
        try{type=model?.Invoke(market);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException){type=null;}
        var (served,refusal)=Admit(value,type);
        if(refusal is not null&&refusedLogged.TryAdd((market,refusal),0))
            OfflineDiagnostics.Current?.Write("warning","missions","station.state.refused",
                refusal=="crash-rule-ocellus-bernal"
                    ?"tw_abandoned was refused on an Ocellus/Bernal starport (it crashes the client on instance join); the station is served normal."
                    :"A dark station state (Abandoned or Offline) was refused for this station model; the station is served normal.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),
                    ["state"]=value,["model"]=type??"unknown",["reason"]=refusal});
        return served;
    };

    /// <summary>
    /// Whether the document's dark markets must be served normal to this commander: the commander is at one of them (docked or on foot:
    /// <paramref name="pilotMarket"/>), or is in this system (<paramref name="currentSystem"/>) and no port of it is open.
    /// </summary>
    internal static bool MustGuard(StarsystemDocument document,ulong currentSystem,ulong? pilotMarket)=>
        document.DarkMarkets.Count>0
        &&(pilotMarket is {} market&&document.DarkMarkets.Contains(market)
           ||(currentSystem&FactionIdentity.SystemMask)==(document.Address&FactionIdentity.SystemMask)&&document.OpenPorts==0);

    /// <summary>
    /// Whether this commander must get the document's dark markets served normal (fail closed): <see cref="MustGuard"/> on the save's station (on
    /// foot, else the current ship's dock) and current system; also true without a save, and when reading the save throws anything.
    /// <paramref name="reason"/>: "" (no guard), "at-station", "no-open-port", "no-save" or "unreadable-save". Draws and logs nothing.
    /// </summary>
    internal static bool NeedsGuard(StarsystemDocument document,NativeCommanderSave? save,out string reason)
    {
        reason="";
        if(document.DarkMarkets.Count==0)return false;
        if(save is null){reason="no-save";return true;}
        try
        {
            var market=save.OnFoot?.MarketId??NativeStationModel.DockedMarket(save);
            if(market is {} at&&document.DarkMarkets.Contains(at)){reason="at-station";return true;}
            if(MustGuard(document,save.Profile.CurrentSystem,null)){reason="no-open-port";return true;}
            return false;
        }
        catch(Exception error)when(error is not OutOfMemoryException){reason="unreadable-save";return true;}
    }

    /// <summary>
    /// The document as served to this commander: unchanged unless <see cref="NeedsGuard"/> holds, then its dark markets served normal with the
    /// lastChanged <paramref name="darkStamp"/> + 1 (<see cref="StarsystemWarPass.Guard"/>; <paramref name="darkStamp"/>: the final stamp the dark copy
    /// would be served with, after every per-commander raise), logged. Null only when the guarded copy cannot be made (not served).
    /// </summary>
    internal static StarsystemDocument? ForCommander(StarsystemDocument document,NativeCommanderSave? save,Func<long> darkStamp)
    {
        if(!NeedsGuard(document,save,out var reason))return document;
        StarsystemDocument? guarded;
        try{guarded=StarsystemWarPass.Guard(document,checked(darkStamp()+1));}
        catch(Exception error)when(error is not OutOfMemoryException){guarded=null;}
        OfflineDiagnostics.Current?.Write("warning","missions","station.state.guard",
            "A dark station state (Abandoned or Offline) was served normal: the commander is at that station, has no other open port in the system, or has no readable save.",
            new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture),["markets"]=document.DarkMarkets.Count.ToString(CultureInfo.InvariantCulture),
                ["reason"]=reason,["openPorts"]=document.OpenPorts.ToString(CultureInfo.InvariantCulture),["served"]=guarded is null?"none":"guarded"});
        return guarded;
    }
}

/// <summary>
/// EDO_STATION_STATE_TEST (off by default): one owner-named station shows one look, so the owner can fly there and see it (docs/STATION-STATES.md,
/// owner test). Value <c>&lt;system id64&gt;:&lt;market id&gt;:&lt;State&gt;</c>, State one of UnderAttack, Burning, Repairing, Abandoned, Offline,
/// BurningHuman (any case). It writes only that station's <c>market_state</c> (no system state, no digest row, no mission change) through the same
/// pass and safety rules as the war file (<see cref="NativeThargoidWorld"/>); it needs neither EDO_TW_WAR nor EDO_TW_WORLD. On a station the war file
/// also names, this test wins (logged once). Read once per process; an invalid value is logged once (without the value) and leaves the test off.
/// </summary>
internal sealed class NativeStationStateTest
{
    internal const string Variable="EDO_STATION_STATE_TEST";
    internal ulong System{get;}
    internal ulong Market{get;}
    internal NativeThargoidStationState State{get;}
    private NativeStationStateTest(ulong system,ulong market,NativeThargoidStationState state){System=system;Market=market;State=state;}

    /// <summary>The test of a switch value, or null: off (absent, empty or not recognised).</summary>
    internal static NativeStationStateTest? Parse(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return null;
        var parts=value.Trim().Split(':');
        if(parts.Length!=3||Id(parts[0]) is not {} system||system>FactionIdentity.SystemMask||Id(parts[1]) is not {} market)return null;
        var name=parts[2].Trim();
        if(name.Length==0||!name.All(char.IsAsciiLetter)||!Enum.TryParse<NativeThargoidStationState>(name,true,out var state)||state==NativeThargoidStationState.Normal)return null;
        return new(system,market,state);
    }
    private static ulong? Id(string text)
    {
        var digits=text.Trim();
        return digits.Length is >0 and <=20&&digits.All(char.IsAsciiDigit)&&ulong.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:null;
    }

    private static readonly Lazy<NativeStationStateTest?> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's test, read once per process.</summary>
    internal static NativeStationStateTest? FromEnvironment()=>environment.Value;

    /// <summary><see cref="Parse"/> with one line: the test is on (system, market, state), or the value was refused (its length only).</summary>
    internal static NativeStationStateTest? FromValue(string? value)
    {
        var test=Parse(value);
        if(test is null&&!string.IsNullOrWhiteSpace(value))
            OfflineDiagnostics.Current?.Write("warning","missions","station.state.test.invalid","The station state test value is not recognised; the test stays off.",
                new Dictionary<string,string?>{["variable"]=Variable,["length"]=value.Length.ToString(CultureInfo.InvariantCulture)});
        else if(test is not null)
            OfflineDiagnostics.Current?.Write("warning","missions","station.state.test.on","The station state test is on: one station shows the chosen look.",
                new Dictionary<string,string?>{["system"]=test.System.ToString(CultureInfo.InvariantCulture),["market"]=test.Market.ToString(CultureInfo.InvariantCulture),["state"]=test.State.ToString()});
        return test;
    }
}
