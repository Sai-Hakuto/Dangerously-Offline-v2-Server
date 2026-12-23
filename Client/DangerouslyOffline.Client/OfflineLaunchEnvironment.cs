namespace DangerouslyOffline.Client;

/// <summary>
/// Explicit data/policy settings allowed into an owned offline game. <see cref="Approved"/> is frozen: its exact order is the bootstrapper's --launcher-contract reply, which an
/// already shipped launcher compares element by element. A new gameplay setting goes in Core's GameSettingsRegistry instead (docs/REMOTE-SOLO-CUTOVER.md "Adding a server setting").
/// </summary>
public static class OfflineLaunchEnvironment
{
    public static IReadOnlyList<string> Approved { get; } = Array.AsReadOnly(new[]
    {
        "EDO_ECONOMY_PACK", "EDO_REFERENCE_PRICES", "EDO_ENGINEERING_RECIPES", "EDO_PINNED_STARSYSTEMS",
        "EDO_ENGINEER_ACCESS", "EDO_ENGINEER_OPEN_RANK", "EDO_ENGINEER_INVITE_QTY", "EDO_POWERPLAY_PACK",
        "EDO_SYSTEM_POI_OVERLAY", // optional private captured RPC18 markers per system (edo-system-poi/1)
        "EDO_POSTGEN_OVERRIDES", // optional private RPC67 override pack (edo-postgen-overrides/1); absent = every system answers "[]"
        "EDO_SCENARIO_TEMPLATES", // optional private recorded conflict-zone starts (edo-scenario-templates/1); absent = opener only
        "EDO_CONFLICT_OVERRIDES", // optional war/civil war override list (edo-conflict-overrides/1); absent = the economy pack's faction states
        "EDO_MODULE_CATALOGUE", // optional private module stats (edo-module-catalogue/1): ammunition maxima and rearm prices
        "EDO_LOG_PACKETS", // "full" = one runtime log line per packet event; default aggregates them (OfflineDiagnosticLog)
        // Local policy: "0"/"false"/"off" keeps only the pack's own black markets; absent = every commodity market has one.
        "EDO_BLACKMARKET_EVERYWHERE",
        // Local policy: "0"/"false"/"off" stops black markets selling contraband to the commander; absent = they sell it (expensive, small stock).
        "EDO_BLACKMARKET_BUY",
        // Test policy (TEST-CHEATS.md): technology broker unlocks cost N credits instead of materials; absent = off.
        "EDO_TECHBROKER_PRICE_CREDITS",
        // Owner policy (LOCKED-MODULES.md): "all", "mk2", "powerplay" or "variants" (hidden Enhanced thrusters, not in "all") sells Mk II modules and Powerplay rewards in every outfitting with no rank or pledge gate; absent = off.
        "EDO_LOCKED_MODULES",
        // Test policy (TEST-CHEATS.md, with the price policy): "1" also stores the unlocked modules at the docked market; absent = off.
        "EDO_TECHBROKER_STORE_MODULES",
        // Test policy (TEST-CHEATS.md): "1" counts an imported profile's owned cosmetics as owned in the ARX store; absent = off.
        "EDO_STORE_IMPORTED_COSMETICS",
        // Local policy (NativeMercCoinPolicy): merc coins per pirate-kill mission turn-in, 0..1000; absent = 3.
        "EDO_MERC_COINS_PER_PIRATE_MISSION",
        // Local policy (NativeMercCoinPolicy): "coins" (default) debits engineer coin prices from the coin balance; "credits" converts them (X-157).
        "EDO_ENGINEER_PRICING",
        // Test policy (MISSION-REPLAY.md "Owner opt-in"): comma-separated mission family keys offered although their replay gate is not green; absent = none.
        "EDO_MISSION_OPTIN",
        // Test policy (ONFOOT-VENDORS.md "Inferred ids"): "1" allows on-foot suit purchases/upgrades that write an inferred catalogue id; absent = refused (409).
        "EDO_ONFOOT_INFERRED",
        // Test policy (NativeMassacreFamily): kill count of new massacre offers, 1..100; absent = the official-range draw.
        "EDO_MASSACRE_KILLS",
        // Test policy (NativeMissionTestMode, space-missions design 4.1): "on" near targets, small quantities, 2 h expiries; "expiry" also 10 min expiries; "here" targets the current system; absent/"0" = off.
        "EDO_MISSION_TESTMODE",
        // Test policy (docs/MISSION-TEXT-CONTROL.md section 9, NativeMissionTextProbe, testing_tools/mission-text-probe/): path of an edo-mission-text-probe/1 file; text overrides of new offers, only while EDO_MISSION_TESTMODE is on; absent/invalid = no effect.
        "EDO_MISSION_TEXT_PROBE",
        // Test policy (testing_tools/AX-OBJECTIVE-PRESET.md): "1" answers Megaship_Damaged_Thargoid with the recorded interceptor group; "scouts2".."scouts4" or "cyclops"/"basilisk"/"medusa"/"hydra" select another client group; absent/other = opener only.
        "EDO_THARGOID_ENCOUNTER_TEST",
        // Test policy (testing_tools/AX-OBJECTIVE-PRESET.md, THG-16): an allowlisted Thargoid player event that new salvage offers name in their PlayerEventOverride; absent/other = the captured cargo drop.
        "EDO_THARGOID_SIGNAL_TEST",
        // Test policy (testing_tools/AX-OBJECTIVE-PRESET.md, THG-16): an EDO_THARGOID_ENCOUNTER_TEST value; a Thargoid signal-source scenario request (LUA_USS_ThargoidWar*, *ambushaxforces*, NHSS-type names) is answered and gets that group; absent/other = unrecorded LUA_ names stay unanswered.
        "EDO_NHSS_TEST",
        // Test policy (PUSH-CHANNEL.md): "1" answers the client's comms socket in memory and serves local comms/login credentials; absent = off, unchanged.
        "EDO_PUSH",
        // Test policy (PUSH-CHANNEL.md, with EDO_PUSH): "1" pushes three {"cmd":"refreshLogin"} probes after the comms login; absent = off.
        "EDO_PUSH_PROBE",
        // Test policy (PUSH-CHANNEL.md, with EDO_PUSH): push envelope; only "cmd" (EVIDENCE: the client routes by root "cmd"); absent = cmd, other values are ignored.
        "EDO_PUSH_ENVELOPE",
        // Local policy (RANKS.md, NativeRankPolicy): path of an edo-rank-policy/1 file tuning rank gains; "off" disables progression; absent = defaults.
        "EDO_RANK_POLICY",
        // Local policy (COMMUNITY-GOALS.md): path of a community goal pack replayed weekly; "off" disables goals; absent = generator only.
        "EDO_COMMUNITY_GOALS",
        // Diagnostic (CONFORMANCE.md "RPC13 self lookup ..."): "1" installs the observe-only 1D252F0 capability-query hook (NATIVE_CAPABILITY rows); absent/other = no hook.
        "EDO_CAPABILITY_PROBE",
        // Diagnostic (CARRIER-VENDOR.md "Carrier paint probe"): "1" installs observe-only hooks on the carrier personalisation setters, 1D7D7C0 and the CarrierLiveryModule factory (NATIVE_CARRIER_PAINT rows); absent/other = no hook.
        "EDO_CARRIER_PAINT_PROBE",
        // Local policy (ENGINEERING.md "Easy mode", with EDO_ENGINEER_ACCESS=easy): "commodity" asks 1 food cartridge per engineer; absent/"credits" = 100 credits.
        "EDO_ENGINEER_EASY_QUEST",
        // Local policy (CARRIER-VENDOR.md "Simulated NPC trade", "Simulated service revenue"): "0"/"off" stops the owned carrier's simulated NPC trade and service revenue; "buy=75,sell=125,visitors=4,services=480,vouchers=35" tunes it; absent = on.
        "EDO_CARRIER_NPC_TRADE",
        // Local policy (CARRIER-VENDOR.md "Weekly upkeep"): "1"/"on"/"true" charges the owned carrier's weekly upkeep (core + installed services) from its bank; absent/other = off.
        "EDO_CARRIER_UPKEEP",
        // Local policy (GALAXY-STORE.md): directory holding the galaxy body-pack/, station-pack/ and deep-pack/; "off" disables the galaxy store; absent = {workspace}/native-resources/galaxy.
        "EDO_GALAXY_PACK",
        // Local policy (GALAXY-STORE.md "Deep tier"): "known" counts every community-known body as discovered and mapped; absent/"fresh" = only bodies of populated systems and systems with stations.
        "EDO_DISCOVERY_MODE",
        // Local policy (COSMETICS.md "Product entitlements"): path of a private edo-entitlements/1 pack (the owner's own product SKUs, outside Git); absent = no product SKU.
        "EDO_ENTITLEMENTS",
        // Local policy (NEWS-STATS.md "Feed file"): path of an edo-news/1 file with authored Local News and GalNet items (optional .wem audio beside it); absent = generated news only.
        "EDO_NEWS_FEED",
        // Local policy mod (NPC-CARRIERS.md): NPC fleet-carrier shuttle routes; "on" = routes generated from the economy pack, a path = an edo-npc-carrier-routes/1 file; absent/"off" = none.
        "EDO_NPC_CARRIERS",
        // Local policy (GALAXY-STORE.md "States"): "1" restores the former hand-authored body-tree gate (Withheld/Partial) for a client that builds authored systems procedurally (non-Odyssey); absent/other = off (authored systems placed 1:1).
        "EDO_CLIENTTREE_GATE_AUTHORED",
        // Local policy (ENGINEERING.md "Workshops in the world"): extra engineer-base prefab tokens to serve (comma-separated), or "inferred" for every voice_script token; absent = verified tokens only (an unknown prefab crashes the client).
        "EDO_ENGINEER_PREFABS",
        // Local policy (docs/CUSTOM-ENGINEERING.md, NativeEngineeringPack): path of a private edo-engineering-pack/1 file, or several separated by ';' (custom blueprints on existing engineers); absent = off.
        "EDO_ENGINEERING_PACK",
        // Local policy (same doc): path of a private edo-engineering-client-names/1 file (client modifier and recipe text names a pack may use); absent = only names the recipe catalogue uses.
        "EDO_ENGINEERING_PACK_NAMES",
        // Diagnostic (EDO-research authored-bodies-334925.md section 10, GALAXY-STORE.md): "1" installs the galaxy variant probe (3C42E90 loader, 3C428B0 AuthoredSystemList, 3C44770 query; NATIVE_GALAXY rows); absent/other = no hook.
        "EDO_GALAXY_PROBE",
        // EXPERIMENT (same sections; only with EDO_GALAXY_PROBE=1): "1" makes the galaxy loader see definition+0x1C = 1 for its one call (opens <G>Server), original restored after the call; absent/other = off.
        "EDO_GALAXY_SERVER_VARIANT",
        // Local policy (EDO-research authored-bodies-334925.md section 10.14, NativeSystemKeys): path of a private edo-system-keys/1 file with official per-system keys (hyperspace systemKey, RPC46 tokens); absent = address^1.
        "EDO_SYSTEM_KEYS",
        // Diagnostic (EDO-research authored-bodies-334925.md section 11, NativeAuthoredSystems): "1" logs the client's per-system authored lookups (3C3F950); "dump" / "dump=A,B" also writes the authored trees to the runtime directory; absent/other = no hook.
        "EDO_AUTHORED_PROBE",
        // EXPERIMENT (same section): path of a private edo-authored-inject/1 file; guarded in-place data patches of authored trees (written only when the current bytes equal "expect"); absent = none.
        "EDO_AUTHORED_INJECT",
        // Test policy (docs/TW-MISSIONS-SPEC.md 4.4, NativeThargoidWar): the Thargoid-war board stand-in, an edo-tw-war/1 file path or "here:<Phase>[/<StationState>]"; board-side only (no system data changes); absent = no war system.
        "EDO_TW_WAR",
        // Test policy (docs/COLONISATION-PLAYABLE-SPEC.md, NativeColonisationServices): "1"/"on"/"true" serves playable colonisation (claim, beacon hub, contributions); absent/other = off.
        "EDO_COLONISATION",
        // Test policy (testing_tools/living-world/backend/OPERATIONS.md, NativeOperationsServices): "1"/"on"/"true" serves operation lobbies; the path of a
        // private edo-operations/1 pack also serves the captured template catalogue and the recorded solo starts; absent/other = off.
        "EDO_OPERATIONS"
    });

    public static bool RemoteClientSetting(string name) => name is "EDO_LOG_PACKETS" or "EDO_AUTHORED_PROBE"
        or "EDO_AUTHORED_INJECT" or "EDO_GALAXY_PROBE" or "EDO_GALAXY_SERVER_VARIANT" or "EDO_CARRIER_PAINT_PROBE" or "EDO_CAPABILITY_PROBE"
        or "EDO_GUARD_PROBE" or "EDO_GUARD_LOOKUP_RVA" or "EDO_NAVIGATOR" or "EDO_AUTOPILOT_PROBE" or "EDO_HONK_TREE" or NativeClientValues.Variable;

    /// <summary>Client-only names that are neither in the frozen <see cref="Approved"/> contract nor a server setting: the bootstrapper hands them to
    /// the game, the server and its settings contract never see them.</summary>
    public static IReadOnlyList<string> GameOnly { get; } = Array.AsReadOnly(new[] { NativeClientValues.Variable });

    /// <summary>The shape of a setting name the launcher may hand on. Anything else (PATH, DOTNET_*, COR_*, a lower-case variant) is not a setting at all.</summary>
    public static bool WellFormedName(string? name) => name is { Length: > 4 and <= 64 } && name.StartsWith("EDO_", StringComparison.Ordinal)
        && name.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_');

    /// <summary>Copies the listed names (default: <see cref="Approved"/>) that <paramref name="source"/> has a value for.</summary>
    public static void CopyApproved(IDictionary<string, string> destination, Func<string, string?> source, IEnumerable<string>? names = null)
    {
        foreach (var name in names ?? Approved)
            if (source(name) is { Length: > 0 } value)
            {
                if (value.Contains('\0')) throw new ArgumentException("Invalid offline launch setting: " + name);
                destination[name] = value;
            }
    }
}
