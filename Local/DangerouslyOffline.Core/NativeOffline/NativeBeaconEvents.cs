using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>The system facts a beacon visit is decided on, read on the HTTP path when the visit starts (never under the replication gate).</summary>
/// <param name="Anarchy">The system (or its controlling faction) has the Anarchy government: the police-free beacon machines.</param>
/// <param name="Security">The pack security word ("Anarchy", "Low", "Medium", "High"; "" unknown).</param>
/// <param name="States">The controlling faction's normalized active states (<see cref="MarketModel.NormalizeState"/>).</param>
/// <param name="ThargoidFront">The system is a Thargoid front in Alert, Invasion or Controlled (the war world is on).</param>
internal sealed record BeaconFacts(bool Anarchy,string Security,IReadOnlyList<string> States,bool ThargoidFront);

/// <summary>
/// Solo incidents on existing navigation beacons (POLICY; the client's beacon state machines are listed at <see cref="SystemPoi.AnarchyTraffic"/>).
/// The marker provider determines whether a normal beacon exists. The first actual marker request fixes the visit's traffic so the traffic and
/// the marker cannot disagree. No store, pack or lazy director view is opened under the replication gate: the system facts are read on the HTTP
/// path when the visit starts (<see cref="ObserveSystem"/>) and only read here.
/// <para>Order of the decision: a Thargoid front (Alert, Invasion, Controlled) gives the AX-military beacon and never a pirate one; a Lockdown
/// keeps the beacon in police hands; a running local pirate.blockade or convoy.raided director event or a Pirate Attack state compromises it;
/// otherwise a roll per system-specific six-hour window at <see cref="Chance"/>, which follows the security level and the controlling
/// faction's unrest (<see cref="BaseChance"/>). One unit per window and seed: a higher chance only adds compromised windows to a lower one.</para>
/// </summary>
internal sealed class NativeBeaconEvents(Func<long> clock,NativeDirector? director=null)
{
    // Local policy, independent of the economy schedule. Stagger systems so the whole bubble never changes at once.
    internal const long WindowSeconds=6*3600;
    /// <summary>The chance of a system with unknown facts (Medium security, no state): the 2026-12-20 flat rate.</summary>
    internal const double BaseChance=0.08;
    /// <summary>Upper bound of the rolled chance, so even the worst anarchy keeps quiet windows.</summary>
    internal const double MaximumChance=0.5;
    private const ulong PhaseSalt=0x4245_4143_5048_4153UL,RollSalt=0x4245_4143_5241_4944UL;
    private sealed record Visit(ulong System,BeaconFacts? Facts,BeaconVisit? Traffic);
    private Visit? visit;

    /// <summary>
    /// Only a committed jump, departure or a fresh solo login starts a new visit. <paramref name="facts"/> is asked once per new visit, on the
    /// caller's (HTTP) thread; a throwing or null source leaves the facts unknown (base chance, no Anarchy machine, no Thargoid beacon).
    /// </summary>
    internal void ObserveSystem(ulong address,bool newVisit=false,Func<ulong,BeaconFacts?>? facts=null)
    {
        var system=address&FactionIdentity.SystemMask;
        if(!newVisit&&Volatile.Read(ref visit)?.System==system)return;
        if(system==0){Volatile.Write(ref visit,null);return;}
        BeaconFacts? read=null;
        try{read=facts?.Invoke(system);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.world","beacon.facts.failed","The system facts of a beacon visit could not be read; the base policy applies.",
                new Dictionary<string,string?>{["system"]=system.ToString(System.Globalization.CultureInfo.InvariantCulture)},error);
        }
        Volatile.Write(ref visit,new Visit(system,read,null));
    }

    /// <summary>The rolled chance of a compromised beacon for the facts (null: <see cref="BaseChance"/>).</summary>
    internal static double Chance(BeaconFacts? facts)
    {
        if(facts is null)return BaseChance;
        var chance=MarketModel.NormalizeState(facts.Security) switch
        {
            "anarchy" or "lawless"=>0.16,"low"=>0.12,"high"=>0.04,_=>BaseChance,
        };
        if(facts.Anarchy)chance=Math.Max(chance,0.16);
        // Unrest and war pull the security forces away; civil liberty is a well policed peace.
        if(facts.States.Contains("civilunrest"))chance*=1.5;
        if(facts.States.Contains("war")||facts.States.Contains("civilwar"))chance*=1.5; // once, whichever war
        if(facts.States.Contains("civilliberty"))chance*=0.5;
        return Math.Min(chance,MaximumChance);
    }

    /// <summary>The time window is system-specific. Reconnecting does not reroll the random incident.</summary>
    internal static bool Background(ulong system,long now,ulong seed)=>Background(system,now,seed,BaseChance);
    internal static bool Background(ulong system,long now,ulong seed,double chance)
    {
        var phase=(long)(LiveStateSchedule.Unit(system,0,PhaseSalt)*WindowSeconds);
        var window=now/WindowSeconds+(now%WindowSeconds+phase)/WindowSeconds;
        return LiveStateSchedule.Unit(system,window,RollSalt^seed)<chance;
    }

    private BeaconVisit Select(ulong system,BeaconFacts? facts,bool captured=false)
    {
        var anarchy=facts?.Anarchy==true;
        if(facts?.ThargoidFront==true)return new(BeaconIncident.Thargoid,anarchy);
        if(facts?.States.Contains("lockdown")==true)return new(BeaconIncident.None,anarchy);
        if(captured||facts?.States.Contains("pirateattack")==true)return new(BeaconIncident.Compromised,anarchy);
        var now=clock();
        // Realised.Rows reads the director's published immutable snapshot. View would start an index build.
        if(director?.Realised is {} realised)
            foreach(var row in realised.Rows)
                if(row.Event is {Kind.Id:"pirate.blockade" or "convoy.raided"} item&&item.System==system&&item.Running(now))return new(BeaconIncident.Compromised,anarchy);
        return new(Background(system,now,director?.Options.Seed??0,Chance(facts))?BeaconIncident.Compromised:BeaconIncident.None,anarchy);
    }

    /// <summary>The traffic of the visit of <paramref name="address"/>: pinned at its first marker request; another system (a remote preview) is
    /// decided without facts and never displaces the active system's choice.</summary>
    internal BeaconVisit Traffic(ulong address)
    {
        var system=address&FactionIdentity.SystemMask;
        if(system==0)return default;
        while(true)
        {
            var seen=Volatile.Read(ref visit);
            if(seen is not null&&seen.System!=system)return Select(system,null);
            if(seen?.Traffic is {} pinned)return pinned;
            var traffic=Select(system,seen?.Facts);
            if(ReferenceEquals(Interlocked.CompareExchange(ref visit,new Visit(system,seen?.Facts,traffic),seen),seen))return traffic;
        }
    }

    /// <summary>A recorded compromise keeps its threat without any roll. Only the immutable visit facts can override it.</summary>
    internal BeaconVisit CapturedTraffic(ulong address)
    {
        var system=address&FactionIdentity.SystemMask;
        var current=Volatile.Read(ref visit);
        return Select(system,current?.System==system?current.Facts:null,captured:true);
    }

    /// <summary>Whether the visit's beacon is held by pirates (<see cref="Traffic"/>).</summary>
    internal bool Compromised(ulong address)=>Traffic(address).Incident==BeaconIncident.Compromised;
}
