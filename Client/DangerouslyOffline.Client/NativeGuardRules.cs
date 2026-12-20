using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// The player's AI-mode rules (owner decisions 2026-11-13, navigation spec "Owner decisions" 4-6): stored per account on the server
/// (AccountState.GuardRules), served with the guard poll and the terminal's guard read, edited on the ГАРД tab. The guard machine reads them
/// from the poll; a server that serves none leaves every rule off (the phase-2 behaviour).
/// </summary>
public sealed record GuardRules
{
    public const string HandBack="handBack",Defensive="defensive";
    public const int MinimumDelayMs=500,MaximumDelayMs=30_000,MaximumRadiusKm=100;

    /// <summary>Rule 4: an attack or interdiction hands the helm to the player; no player input for <see cref="AutoDefendDelayMs"/> turns the
    /// guard on with the Defensive order.</summary>
    public bool AutoDefend { get; init; }=true;
    public int AutoDefendDelayMs { get; init; }=2000;
    /// <summary>Rule 5: the radius around a station inside which the combat AI is never switched on (and is switched off inbound). Stored and shown;
    /// the runtime cannot measure it (no distance in the journal or Status.json): it uses the station-instance proxy (GUARD-PROBE.md "Rules").
    /// 0 turns the station rule off.</summary>
    public int StationRadiusKm { get; init; }=10;
    /// <summary>Any player input while the guard was switched on by the rules turns it off.</summary>
    public bool AbortOnInput { get; init; }=true;
    /// <summary>For navigation (later): what the AI does on arrival, <see cref="HandBack"/> or <see cref="Defensive"/>. Not used by the guard.</summary>
    public string ArrivalDefault { get; init; }=HandBack;
    /// <summary>For navigation (later): require Supercruise Assist and an Advanced Docking Computer. Not used by the guard.</summary>
    public bool RequireModules { get; init; }=true;
    /// <summary>Navigator (owner 2026-11-13): "land if possible": a station or settlement target is landed on when a pad fits the ship; else the ship arrives
    /// and the helm comes back. The default of the Navigator tab's checkbox (each run may change it). Optional on the wire: an older body keeps the stored value.</summary>
    public bool LandIfPossible { get; init; }

    public static GuardRules Default { get; }=new();

    /// <summary>The rules with every number clamped and an unknown arrival word replaced by <see cref="HandBack"/>.</summary>
    public GuardRules Normalized()=>this with
    {
        AutoDefendDelayMs=Math.Clamp(AutoDefendDelayMs,MinimumDelayMs,MaximumDelayMs),
        StationRadiusKm=Math.Clamp(StationRadiusKm,0,MaximumRadiusKm),
        ArrivalDefault=ArrivalDefault is HandBack or Defensive?ArrivalDefault:HandBack,
    };

    /// <summary>The wire object (poll answer and terminal read).</summary>
    public Dictionary<string,object> Wire()=>new()
    {
        ["autoDefend"]=AutoDefend,["autoDefendDelayMs"]=AutoDefendDelayMs,["stationRadiusKm"]=StationRadiusKm,["abortOnInput"]=AbortOnInput,
        ["arrivalDefault"]=ArrivalDefault,["requireModules"]=RequireModules,["landIfPossible"]=LandIfPossible,
    };

    /// <summary>The "rules" object of a poll answer, or null when it is missing or not an object of the expected types (then no rule acts).</summary>
    public static GuardRules? Parse(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            return document.RootElement.ValueKind==JsonValueKind.Object&&document.RootElement.TryGetProperty("rules",out var rules)?From(rules):null;
        }
        catch(JsonException){return null;}
    }

    /// <summary>One rules object: every member must be present with its type; else null.</summary>
    public static GuardRules? From(JsonElement rules)
    {
        if(rules.ValueKind!=JsonValueKind.Object)return null;
        bool? Flag(string name)=>rules.TryGetProperty(name,out var value)&&value.ValueKind is JsonValueKind.True or JsonValueKind.False?value.GetBoolean():null;
        int? Number(string name)=>rules.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt32(out var number)?number:null;
        string? Word(string name)=>rules.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
        if(Flag("autoDefend") is not {} auto||Number("autoDefendDelayMs") is not {} delay||Number("stationRadiusKm") is not {} radius||Flag("abortOnInput") is not {} abort
            ||Word("arrivalDefault") is not {} arrival||Flag("requireModules") is not {} modules)return null;
        return new GuardRules{AutoDefend=auto,AutoDefendDelayMs=delay,StationRadiusKm=radius,AbortOnInput=abort,ArrivalDefault=arrival,RequireModules=modules,
            LandIfPossible=Flag("landIfPossible")??false}.Normalized();
    }

    public override string ToString()=>"autoDefend="+(AutoDefend?1:0)+" delayMs="+AutoDefendDelayMs.ToString(CultureInfo.InvariantCulture)+" stationKm="
        +StationRadiusKm.ToString(CultureInfo.InvariantCulture)+" abortOnInput="+(AbortOnInput?1:0)+" arrival="+ArrivalDefault+" modules="+(RequireModules?1:0)+" land="+(LandIfPossible?1:0);
}

/// <summary>Where the ship is relative to a station, as far as the journal tells (<see cref="GuardJournalWatch"/>).</summary>
public enum GuardStation{Unknown=0,Near=1,Far=2}

/// <summary>
/// The journal signals of the AI-mode rules, fed line by line by the runtime's poller (pure: tested without a game).
/// <para>Attack (rule 4): <c>UnderAttack</c> with Target "You" (owner journals: 942 lines; "Mothership" = the ship while the commander flies a fighter,
/// "Fighter" = our fighter: neither counts) and <c>Interdicted</c> (any: player or NPC, submitted or not). Each line increments
/// <see cref="AttackCount"/> and stamps <see cref="LastAttackAt"/>.</para>
/// <para>Station (rule 5): no journal line or Status.json field carries a distance, so the proxy is the station INSTANCE. Near: <c>SupercruiseExit</c>
/// with BodyType "Station" (owner journals: the drop comes 5-30 s before "$STATION_NoFireZone_entered;", i.e. just outside the ~7.5 km no-fire zone),
/// <c>SupercruiseDestinationDrop</c> with a MarketID, the no-fire-zone entered message (also "_entered_deployed"), <c>Undocked</c>, <c>Docked</c>,
/// <c>DockingRequested</c>/<c>DockingGranted</c>, <c>Location</c> with Docked true or BodyType "Station". Far: <c>SupercruiseEntry</c>, <c>StartJump</c>,
/// <c>FSDJump</c>, <c>CarrierJump</c>, <c>Interdicted</c> (a drop in open space), <c>SupercruiseExit</c> at any other body, <c>Location</c> elsewhere.
/// Unknown: at start and after <c>LoadGame</c>/<c>Died</c>/<c>Resurrect</c>/<c>Shutdown</c> until one of the above. The no-fire-zone EXITED message does not
/// clear Near (it fires at ~7.5 km, inside a 10 km radius). Inbound crossings (<see cref="StationCrossings"/>): the supercruise drop at a station and the
/// no-fire-zone entered message.</para>
/// </summary>
public sealed class GuardJournalWatch
{
    public const string NoFireZoneEntered="$STATION_NoFireZone_entered",NoFireZoneExited="$STATION_NoFireZone_exited";
    public long AttackCount { get; private set; }
    public long LastAttackAt { get; private set; }
    public GuardStation Station { get; private set; }=GuardStation.Unknown;
    public long StationCrossings { get; private set; }

    /// <summary>One journal line read at <paramref name="now"/> (the runtime's clock). Returns the event name when the line changed a signal, else null.</summary>
    public string? Feed(string line,long now)
    {
        if(line.Length<10)return null;
        try{
            using var journalRow=JsonDocument.Parse(line);var root=journalRow.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("event",out var nameElement)||nameElement.ValueKind!=JsonValueKind.String)return null;
            var name=nameElement.GetString()??"";
            string? Text(string member)=>root.TryGetProperty(member,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
            bool Flag(string member)=>root.TryGetProperty(member,out var value)&&value.ValueKind==JsonValueKind.True;
            switch(name)
            {
                case "UnderAttack" when Text("Target")=="You":Attack(now);return name;
                case "Interdicted":Attack(now);Station=GuardStation.Far;return name;
                case "SupercruiseExit" when Text("BodyType")=="Station":Inbound();return name;
                case "SupercruiseExit":Station=GuardStation.Far;return name;
                case "SupercruiseDestinationDrop" when root.TryGetProperty("MarketID",out _):Inbound();return name;
                case "ReceiveText" when Text("Message") is {} message&&message.StartsWith(NoFireZoneEntered,StringComparison.Ordinal):Inbound();return name;
                case "Undocked" or "Docked" or "DockingRequested" or "DockingGranted":Station=GuardStation.Near;return name;
                case "Location":Station=Flag("Docked")||Text("BodyType")=="Station"?GuardStation.Near:GuardStation.Far;return name;
                case "SupercruiseEntry" or "StartJump" or "FSDJump" or "CarrierJump":Station=GuardStation.Far;return name;
                case "LoadGame" or "Died" or "Resurrect" or "Shutdown":Station=GuardStation.Unknown;return name;
                default:return null;
            }
        }
        catch(JsonException){return null;}
    }

    private void Attack(long now){AttackCount++;LastAttackAt=now;}
    private void Inbound(){StationCrossings++;Station=GuardStation.Near;}
}

/// <summary>
/// Player-input detection for the rules (pure part). The runtime samples GetLastInputInfo (keyboard and mouse, system-wide) and the winmm joystick
/// API (HOTAS and gamepads) every <see cref="SampleMilliseconds"/> on its own thread; a joystick sample counts as input when a button or the POV changed
/// or an axis moved more than <see cref="AxisThreshold"/> since the last sample that counted. A stick held perfectly still off centre is NOT input
/// (movement only: a throttle lever rests anywhere, so a deflection rule would see a parked throttle as permanent input).
/// </summary>
public static class GuardInput
{
    public const int SampleMilliseconds=100;
    /// <summary>2 % of the 0..65535 winmm axis range.</summary>
    public const uint AxisThreshold=1310;
    /// <summary>Joystick ids are re-scanned this often (polling absent ids is a known source of stalls).</summary>
    public const long RescanMilliseconds=10_000;
    public const int MaximumJoysticks=16;

    /// <summary>One joystick sample: six axes, buttons and POV.</summary>
    public readonly record struct Joystick(uint X,uint Y,uint Z,uint R,uint U,uint V,uint Buttons,uint Pov);

    /// <summary>True when <paramref name="current"/> differs from <paramref name="reference"/> as player input.</summary>
    public static bool Moved(Joystick reference,Joystick current)
    {
        if(reference.Buttons!=current.Buttons||reference.Pov!=current.Pov)return true;
        static bool Axis(uint a,uint b)=>(a>b?a-b:b-a)>AxisThreshold;
        return Axis(reference.X,current.X)||Axis(reference.Y,current.Y)||Axis(reference.Z,current.Z)||Axis(reference.R,current.R)
            ||Axis(reference.U,current.U)||Axis(reference.V,current.V);
    }

    /// <summary>Milliseconds since the last keyboard/mouse input from GetLastInputInfo's 32-bit tick (wrap-safe; an input stamped after
    /// <paramref name="tickNow"/> was read counts as 0).</summary>
    public static long IdleMilliseconds(uint tickNow,uint lastInputTick)
    {
        var idle=unchecked(tickNow-lastInputTick);
        return idle>int.MaxValue?0:idle;
    }
}
