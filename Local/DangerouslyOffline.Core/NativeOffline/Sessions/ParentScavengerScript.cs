using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The settlement states the starsystem documents served (bodysiteId → scenarioCSMState), for the settlement parent script
/// (<see cref="ParentScavengerScript"/>), which runs on the replication thread and has no catalog. Process-wide (as NativeGroundZoneRuns.Shared): a
/// commander's own served documents (NativeStarsystemCatalog.Handle, his pins included) first, then any document this process built.
/// <para>PROVEN+REC (18 of 18 recorded Generate_Encounters RPC136 requests, private captures; one Offline and one Offline_Damaged_Human among them): the
/// request's B field is the settlement's bodysiteId as its starsystem document serves it.</para>
/// </summary>
internal sealed class NativeSettlementStates
{
    internal static NativeSettlementStates Shared{get;}=new();
    /// <summary>Sites remembered per commander (and in the shared set); past it the set starts over (the current system is published again on its next read).</summary>
    internal const int MaximumSites=4096;
    private readonly object gate=new();
    private readonly Dictionary<uint,Dictionary<ulong,string>> byUser=new();
    private readonly Dictionary<ulong,string> any=new();

    /// <summary>Records the settlement states of a document served to commander <paramref name="user"/> (0: built for no commander in particular).</summary>
    internal void Publish(uint user,IReadOnlyDictionary<ulong,ServedSettlement> settlements)
    {
        if(settlements.Count==0)return;
        lock(gate)
        {
            Dictionary<ulong,string> target;
            if(user==0)target=any;
            else if(!byUser.TryGetValue(user,out target!))byUser[user]=target=new();
            if(target.Count+settlements.Count>MaximumSites)target.Clear();
            foreach(var settlement in settlements.Values)target[settlement.Site]=settlement.CsmState;
        }
    }

    /// <summary>The scenarioCSMState last served for <paramref name="site"/> (this commander's documents first), else null: not known.</summary>
    internal string? State(uint user,ulong site)
    {
        if(site is 0 or ulong.MaxValue)return null;
        lock(gate)
        {
            if(user!=0&&byUser.TryGetValue(user,out var own)&&own.TryGetValue(site,out var state))return state;
            return any.TryGetValue(site,out var shared)?shared:null;
        }
    }
}

/// <summary>
/// The scavenger dropship spawner of the settlement parent scenario <c>Generate_Encounters</c> (client 334925 Lua, MissionEncounters chunk
/// Generate_Encounters, InitialiseScavengerDropshipSpawner lines 55-135 and DropshipManagerCoroutine lines 137-175; read with
/// development's luadis.py).
/// <para>PROVEN (script): runs only when the settlement's <c>GetBodysiteInfo().ScenarioCSMState</c> is <c>Offline</c> or <c>Offline_Damaged_Human</c>
/// and it is not in a Thargoid danger state. It sleeps 60 s, counts the objects tagged <c>Scavenger</c> (the level's own scavengers), then every 180 s
/// draws an integer 0..100: at most 7.5 (the chance never grows: increaseDropshipChance 0) it sends the game event <c>ScavReinforcement01</c>, and when
/// no scavenger was there at the count a second draw of at least 50 also sends <c>ScavReinforcement02</c> (line 33: below 50 skips it); then it stops (one dropship call per run).
/// The client's level answers the events with the dropship (team Scavengers, criminality CriminalHere, archetype BecomeHostileOnSight, tag Scavenger).</para>
/// <para>REC (wire): a parameterless Action_SendGameEvent is k16 {Strings 11 the name, Ids 5 the requester, 15 a counter} (the recorded POI
/// EnableScavengerReinforcementSpawn_2, full-20261119-221015).</para>
/// <para>POLICY: the draws come from a hash of the parent's scenario id and the draw number (official: the script's random generator); the scavenger count
/// is the reported humanoids tagged scavenger (the client reports humanoids with their tags); Thargoid danger is never served here, so it is never
/// checked; a settlement whose state this server does not know (<see cref="NativeSettlementStates"/>) is treated as Online (no scavengers called to a
/// populated settlement). Each step rides on the next channel call at or after its time.</para>
/// </summary>
internal static class ParentScavengerScript
{
    internal const long CountAfterMilliseconds=60_000,BetweenMilliseconds=180_000;
    /// <summary>The script's chances (percent): the dropship, the second dropship without an initial population.</summary>
    internal const double DropshipChance=7.5,SecondChance=50;
    internal const string First="ScavReinforcement01",Second="ScavReinforcement02",ScavengerTag="scavenger";

    /// <summary>One parent's spawner state (immutable: the authority forks it with the reliable group).</summary>
    internal sealed record State(string SettlementState)
    {
        /// <summary>The count was taken (60 s after the opener); whether scavengers were there then.</summary>
        internal bool Counted{get;init;}
        internal bool InitialPopulation{get;init;}
        /// <summary>Draws made so far; when the next is due (ms, the authority's clock).</summary>
        internal int Draws{get;init;}
        internal long NextDrawAt{get;init;}
        /// <summary>The dropship was requested (the script ends).</summary>
        internal bool Requested{get;init;}
    }

    /// <summary>The spawner of a parent at a settlement served <paramref name="settlementState"/>, or null: the script does not run (Online, unknown).</summary>
    internal static State? Begin(string? settlementState)=>SettlementStates.IsOffline(settlementState)?new State(settlementState!):null;

    /// <summary>The script's draw number <paramref name="index"/> for the parent <paramref name="scenario"/>: an integer 0..100 (GetRandomInteger(0, 100)).</summary>
    internal static int Draw(ulong scenario,int index)=>(int)(BodySiteFields.Mix(scenario^(0x5CA7_0000_0000_0000UL+(ulong)index))%101);

    /// <summary>The events due now and the new state; <paramref name="happened"/> names what happened for the log ("count", "dropship", "dropship.second", "no-dropship").</summary>
    internal static (State State,IReadOnlyList<ScenarioEvent> Events) Advance(State s,EncounterScenarioScript.Context c,long now,long openedAt,
        EncounterScenarioScript.Settlement settlement,List<string> happened)
    {
        var events=new List<ScenarioEvent>();
        if(s.Requested)return (s,events);
        if(!s.Counted)
        {
            if(now-openedAt<CountAfterMilliseconds)return (s,events);
            var present=settlement.Humanoids.Any(h=>h.Value.Scavenger&&!settlement.Dead.Contains(h.Key));
            s=s with{Counted=true,InitialPopulation=present,NextDrawAt=now+BetweenMilliseconds};
            happened.Add(present?"count.scavengers":"count.none");
            return (s,events);
        }
        if(now<s.NextDrawAt)return (s,events);
        var draw=Draw(c.Values.Scenario,s.Draws);var draws=s.Draws+1;
        if(draw>DropshipChance)
        {
            happened.Add("no-dropship");
            return (s with{Draws=draws,NextDrawAt=now+BetweenMilliseconds},events);
        }
        events.Add(ItemEncounterScript.Counted(c,16,strings:[new(11,First)]));happened.Add("dropship");
        if(!s.InitialPopulation)
        {
            var second=Draw(c.Values.Scenario,draws);draws++;
            if(second>=SecondChance){events.Add(ItemEncounterScript.Counted(c,16,strings:[new(11,Second)]));happened.Add("dropship.second");}
        }
        return (s with{Draws=draws,Requested=true},events);
    }
}
