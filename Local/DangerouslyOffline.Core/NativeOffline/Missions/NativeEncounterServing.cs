using System.Collections.Concurrent;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Which RPC145 mission encounters this server can serve (docs/ENCOUNTER-TEMPLATES.md "Served encounters"). A family whose RequestEncounter names an
/// encounter this server cannot serve is not offered (<see cref="NativeMissionGate.Served"/>): at the settlement nothing would happen (owner report
/// 2026-11-20 on TEST: a defence job's ME_Defence_Cargo started with the opener only, no cargo, no raiders).
/// <para>EVIDENCE (private captures 2026-10-31 and 2026-11-10, one run of each name): the official server answered every captured mission encounter with
/// script events beyond the opener. ME_SpawnAssTarget, ME_Delivery_Contact and Encounter_RespawnMissionGiver spawned their person (k146; the recorded
/// shapes live in the private template); ME_Onslaught counted kills; ME_Defence_Cargo ran its raid (<see cref="DefenceEncounterScript"/>); the item
/// encounters ME_SpawnCollectItem, ME_SpawnHeistItem_Covert, ME_SpawnHackData_Covert, ME_SabotagePower and ME_SpawnSalvageItem put the mission item into a
/// settlement container (k81 {Strings 39 the item, Ids 8 the container, 11 the mission}) and sent k108/k109 and their objectives. Client Lua (build 334925,
/// MissionEncounters/*.lua) agrees: the item scripts call Action_SetLoot.</para>
/// <para>Served here: ME_Onslaught, ME_Defence_Cargo and the item scripts (<see cref="ItemEncounterScript.Specs"/>: collect, heist plain / covert / NCD,
/// power sabotage plain / covert, hack download plain / covert / offline, settlement salvage, hack upload plain / covert) from code alone; ME_SpawnAssTarget,
/// ME_Delivery_Contact and Encounter_RespawnMissionGiver only with their private template entry (<see cref="ScenarioReplayTemplates"/>: spawn candidates).
/// Not served: the production heist / sabotage, the no-collateral sabotage and the offline onslaught (ME_Onslaught_Offline) scripts. The offline download
/// runs only at a settlement served offline (Economy.SettlementStates; the family's offer filter). The crash-site salvage needs no RPC145: its POI script
/// runs on the site's own RPC136 scenario (LocalScenarioAuthority, <see cref="ItemEncounterScript.PoiSpec"/>).</para>
/// </summary>
internal static class NativeEncounterServing
{
    private static ScenarioReplayTemplates? templates;
    private static int bound;
    private static readonly ConcurrentDictionary<string,bool> logged=new(StringComparer.Ordinal);

    /// <summary>Binds the server's loaded private templates (null: none) at the start of the first <c>OfflineGameData</c> of the process. The first call
    /// wins: every host of one process reads the same EDO_SCENARIO_TEMPLATES, and a later host (or a test constructing one in parallel) can never flip the
    /// committed gate's answer. Tests of the rule use <see cref="Served(string,ScenarioReplayTemplates?)"/> and <see cref="Unserved"/> with their own templates.</summary>
    internal static void Bind(ScenarioReplayTemplates? loaded)
    {
        if(Interlocked.CompareExchange(ref bound,1,0)!=0)return;
        Volatile.Write(ref templates,loaded);
    }

    /// <summary>Whether <paramref name="encounter"/> is served with <paramref name="loaded"/> templates.</summary>
    internal static bool Served(string encounter,ScenarioReplayTemplates? loaded)=>encounter switch
    {
        EncounterScenarioScript.Onslaught or DefenceEncounterScript.Name=>true,
        _ when ItemEncounterScript.Served(encounter)=>true,
        EncounterScenarioScript.Assassination or EncounterScenarioScript.Contact or EncounterScenarioScript.Respawn=>loaded?.FindEncounter(encounter) is {Spawns.Count:>0},
        _=>false,
    };

    /// <summary>The encounters of <paramref name="family"/> that are not served with the bound templates (empty: the family is servable).</summary>
    internal static IReadOnlyList<string> Unserved(NativeMissionFamily family,ScenarioReplayTemplates? loaded)=>family.Encounters.Where(name=>!Served(name,loaded)).ToArray();

    /// <summary>The gate check (<see cref="NativeMissionGate.Served"/>): every encounter of the family is served; the first refusal per family is logged.</summary>
    internal static bool Served(NativeMissionFamily family)
    {
        if(family.Encounters.Count==0)return true;
        var missing=Unserved(family,Volatile.Read(ref templates));
        if(missing.Count==0)return true;
        if(logged.TryAdd(family.Key,true))
            OfflineDiagnostics.Current?.Write("warning","missions","gate.encounter-unserved",
                "A mission family is not offered: its scenario encounter is not served here (the opt-in token UnservedEncounters offers it anyway).",
                new Dictionary<string,string?>{["family"]=family.Key,["encounters"]=string.Join(",",missing)});
        return false;
    }
}
