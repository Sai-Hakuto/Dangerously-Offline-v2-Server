using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID (EDO_THARGOID_ENCOUNTER_TEST, default off; testing_tools/AX-OBJECTIVE-PRESET.md): answers the client's
/// <c>Megaship_Damaged_Thargoid</c> scenario request with one RPC150 <c>ScenarioObjectGroups</c> group. The switch value selects the group:
/// "1" keeps the recorded <c>Interceptors_NoHydra</c>; "scouts2"/"scouts3"/"scouts4" and "cyclops"/"basilisk"/"medusa"/"hydra" select a
/// weaker or single-ship client object group (client data names, CONFIRMED to exist; their spawn effect is INFERRED). "mission" follows the
/// commander's accepted interceptor test mission (<see cref="FollowMission"/>): a Cyclops target spawns <c>interceptor_cyclops</c>, and so on.
/// Every group uses the recorded bag shape; only bag string 3 changes (POLICY). Any other non-empty value leaves the test off and is logged.
/// THG-17: a <c>+&lt;token&gt;</c> suffix (<see cref="AllyGroups"/>) adds an allied group as a second event in the same batch.
/// </summary>
internal static class ThargoidEncounterTest
{
    internal const string Variable = "EDO_THARGOID_ENCOUNTER_TEST";
    private const string Encounter = "Megaship_Damaged_Thargoid";
    /// <summary>The recorded group (official RPC150 2026-11-04 22:58:22 UTC, spelling as recorded).</summary>
    internal const string RecordedGroup = "Interceptors_NoHydra";
    /// <summary>
    /// Marker for the switch value "mission" (never sent: the angle brackets keep it apart from every client object group name). The group is
    /// resolved when the client asks for the scenario, from the target tag of the commander's accepted interceptor test mission
    /// (<see cref="GroupForTarget"/>). Evidence (THG-16 live, v68 2026-11-05): two Scouts from <c>scouts_x2</c> were destroyed under an accepted
    /// ax-cyclops Massacre and the client sent no RPC85 kill objective after either kill (the stored mission stayed at 0 kills). INFERRED: the
    /// client's PlayerKillsFactionShip tag predicate did not match a Scout against the Cyclops tag (AX48: <c>interceptor_cyclops</c> appends the
    /// Cyclops tag; the selected <c>scouts</c> resource has no tag record). Spawning the mission's own target type is the matching test.
    /// </summary>
    internal const string FollowMission = "<mission>";
    /// <summary>
    /// Marker of the implicit follow (never sent): <see cref="Variable"/> is unset and the Thargoid-war massacre is on (opted in with an EDO_TW_WAR list,
    /// <see cref="EffectiveFromEnvironment"/>). It resolves like <see cref="FollowMission"/>, but an unresolved request stays silent: no group, no log, the
    /// scenario behaves exactly as it does without the test (so a player with no hunting mission sees nothing change).
    /// </summary>
    internal const string FollowTwMission = "<tw-mission>";

    /// <summary>
    /// Switch value → bag string 3. The selectable names are the client's objectgroup resource names exactly as listed in the private client-data
    /// inventory (all lowercase there). INFERRED: the client resolves object group names case-insensitively. Direct: this test sent the mixed-case
    /// <c>Interceptors_NoHydra</c> (client resource <c>interceptors_nohydra</c> only) and the client spawned interceptors (THG-16 live,
    /// 2026-11-05). Supporting (official capture): after <c>RescueTeam</c> the client reported rescuers, after <c>Hydra</c> a Hydra interceptor,
    /// after <c>Interceptors_NoHydra</c> a Medusa; all three exist only as lowercase objectgroup resources.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Groups = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["1"] = RecordedGroup,
        ["scouts2"] = "scouts_x2", ["scouts3"] = "scouts_x3", ["scouts4"] = "scouts_x4",
        ["cyclops"] = "interceptor_cyclops", ["basilisk"] = "interceptor_basilisk", ["medusa"] = "interceptor_medusa", ["hydra"] = "interceptor_hydra",
        ["mission"] = FollowMission,
    };

    /// <summary>
    /// The single-interceptor group for an interceptor mission target tag (the four canonical tags of <see cref="NativeMissionTestMode.InterceptorTag"/>),
    /// or null. CONFIRMED: each group exists in the client data and appends exactly this tag (AX48). INFERRED: the spawned ship's kill then
    /// satisfies the mission's PlayerKillsFactionShip objective (to be shown by the live test: an RPC85 after the kill). There is no Scout entry:
    /// no Scout tag is proven, so no Scout mission exists (<c>ax-scout</c> stays rejected).
    /// </summary>
    internal static string? GroupForTarget(string? tag) => tag switch
    {
        "Cyclops" => "interceptor_cyclops", "Basilisk" => "interceptor_basilisk", "Medusa" => "interceptor_medusa", "Hydra" => "interceptor_hydra",
        _ => null,
    };

    /// <summary>The group to send for a configured switch group: itself, or for <see cref="FollowMission"/> the accepted mission's target group (null: none).</summary>
    internal static string? Resolve(string? configured, Func<string?>? missionTarget) =>
        configured is FollowMission or FollowTwMission ? GroupForTarget(missionTarget?.Invoke()) : configured;

    /// <summary>The encounter group: an explicit selection wins; else the implicit follow when the variable is unset and the Thargoid-war massacre is on.</summary>
    internal static string? Effective(string? value, string? group, bool warMassacreOn) =>
        group ?? (string.IsNullOrWhiteSpace(value) && warMassacreOn ? FollowTwMission : null);
    private static readonly Lazy<bool> warMassacreOn = new(() =>
    {
        var on = NativeMissionGate.Committed.Enabled(NativeMissionFamilies.Find("TWMassacre")!) && NativeThargoidWar.FromEnvironment().Configured;
        if (on && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            OfflineDiagnostics.Current?.Write("info", "scenario", "thargoid.tw-follow", "The damaged-megaship encounter follows accepted Thargoid-war massacres.", null);
        return on;
    });
    /// <summary>The damaged-megaship group for this process: <see cref="FromEnvironment"/>, or the implicit Thargoid-war follow (see <see cref="FollowTwMission"/>).</summary>
    internal static string? EffectiveFromEnvironment() => Effective(Environment.GetEnvironmentVariable(Variable), FromEnvironment(), warMassacreOn.Value);
    /// <summary>True in the implicit Thargoid-war follow: the encounter follows accepted Thargoid-war massacres only, not interceptor test presets.</summary>
    internal static bool FollowsWarMassacresOnly => EffectiveFromEnvironment() == FollowTwMission;

    /// <summary>
    /// THG-17 (owner idea, maintainer 2026-11-05: allied AI ships join the Thargoid fight). Optional switch suffix <c>+&lt;token&gt;</c> → the allied object
    /// group sent as a second RPC150 after the Thargoid group (for example <c>scouts2+allies</c>, <c>mission+allies</c>). CONFIRMED (private
    /// client-data inventory): each name is an <c>objectgroup</c> file entry of the client's object-group OVL (inventory lowercase), and its record
    /// there carries this spelling (the client-data record name, the casing the official server used for <c>RescueTeam</c>, <c>Hydra</c> and
    /// <c>Interceptors_NoHydra</c>). The records: the four <c>*MilitaryAX</c> groups hold <c>MilitaryAX_Hard</c> ships with AX military chatter;
    /// the escort groups add <c>ViperWing_AX</c> / <c>AnacondaWing_AX</c>; the capital-ship groups are <c>Military</c> capital ships on the
    /// <c>War</c> / <c>Human</c> side. INFERRED until the owner's live test (testing_tools/AX-OBJECTIVE-PRESET.md, "THG-17 allies"): that they spawn
    /// at the megaship, are friendly to the commander and fight the Thargoids. Not offered: the <c>_Harvest</c>, <c>_Titan</c> and damaged-convoy
    /// variants (scripted for other scenes).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AllyGroups = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["allies"] = "MilitaryAX",
        ["fed"] = "Federation_MilitaryAX", ["empire"] = "Empire_MilitaryAX", ["alliance"] = "Alliance_MilitaryAX",
        ["vipers"] = "MilitaryAX_WithViperEscorts", ["anacondas"] = "MilitaryAX_WithAnacondaEscorts",
        ["fedcapital"] = "Federation_CapitalShip_AX_01", ["empirecapital"] = "Empire_CapitalShip_AX_01",
    };

    /// <summary>
    /// The switch grammar: <c>&lt;group value&gt;</c> or <c>&lt;group value&gt;+&lt;ally token&gt;</c> (whole value trimmed, each part trimmed,
    /// case-insensitive). Null when the value is absent or not recognised; an unknown ally token or a second <c>+</c> rejects the whole value.
    /// </summary>
    private static (string Group, string? Allies)? Parse(string? value)
    {
        if (value is null) return null;
        var parts = value.Trim().ToLowerInvariant().Split('+');
        if (parts.Length > 2 || !Groups.TryGetValue(parts[0].Trim(), out var group)) return null;
        if (parts.Length == 1) return (group, null);
        return AllyGroups.TryGetValue(parts[1].Trim(), out var allies) ? (group, allies) : null;
    }

    /// <summary>The group a switch value selects (trimmed, case-insensitive), or null: off. An allied suffix does not change it.</summary>
    internal static string? Group(string? value) => Parse(value)?.Group;

    /// <summary>The allied group a switch value adds (THG-17), or null: none (no suffix, or the value is not recognised).</summary>
    internal static string? Allies(string? value) => Parse(value)?.Allies;

    private static readonly Lazy<(string? Group, string? Allies)> environment = new(() => Read(Variable, "thargoid", "Thargoid encounter test",
        Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's group, read once per process (one diagnostic line when it is on or not recognised).</summary>
    internal static string? FromEnvironment() => environment.Value.Group;
    /// <summary>The environment's allied group (THG-17), from the same single read.</summary>
    internal static string? AlliesFromEnvironment() => environment.Value.Allies;

    internal static string? FromValue(string? value) => FromValue(Variable, "thargoid", "Thargoid encounter test", value);

    /// <summary>The selected group of <see cref="Read"/>.</summary>
    internal static string? FromValue(string variable, string kind, string label, string? value) => Read(variable, kind, label, value).Group;

    /// <summary>
    /// Shared switch reader (<see cref="Variable"/> and <see cref="NhssScenarioTest.Variable"/> take the same values): the selected group and allied
    /// group, or nulls. One diagnostic line: <c>scenario/{kind}.on</c> naming the group (and <c>allies</c> only when an allied group is selected),
    /// or <c>scenario/{kind}.invalid</c> with the value length only.
    /// </summary>
    internal static (string? Group, string? Allies) Read(string variable, string kind, string label, string? value)
    {
        var parsed = Parse(value);
        if (parsed is null && !string.IsNullOrWhiteSpace(value))
            OfflineDiagnostics.Current?.Write("warning", "scenario", kind + ".invalid", "The " + label + " value is not recognised; the test stays off.",
                new Dictionary<string, string?> { ["variable"] = variable, ["length"] = value.Length.ToString(CultureInfo.InvariantCulture) });
        else if (parsed is { } on)
        {
            var fields = new Dictionary<string, string?> { ["group"] = on.Group };
            if (on.Allies is not null) fields["allies"] = on.Allies;
            OfflineDiagnostics.Current?.Write("warning", "scenario", kind + ".on", label + " is on (owner test aid).", fields);
        }
        return (parsed?.Group, parsed?.Allies);
    }

    /// <summary>The group template for the damaged-megaship scenario only (null for any other name); <paramref name="allies"/> adds the allied group.</summary>
    internal static ScenarioReplayTemplate? For(string scenario, ScenarioPose requestPose, string group, string? allies = null) =>
        IsEncounter(scenario) ? GroupTemplate(scenario, requestPose, group, allies) : null;

    /// <summary>True for the damaged-megaship scenario this test answers.</summary>
    internal static bool IsEncounter(string scenario) => scenario == Encounter;

    /// <summary>
    /// One batch-0 RPC150 <c>ScenarioObjectGroups</c> event naming <paramref name="group"/>, for any scenario name. The recorded megaship bag shape;
    /// reusing it for another scenario (<see cref="NhssScenarioTest"/>) is POLICY.
    /// <para>THG-17: <paramref name="allies"/> adds a second event in the same batch, after the Thargoid group, with the next message counter.
    /// One group per event: bag string 3 is a single string (no list form), and the official ground conflict zone start sent two k1
    /// <c>ScenarioObjectGroups</c> events in one batch, one group each (EVIDENCE, GROUND-CONFLICT-ZONES.md). That the client accepts a second
    /// group at a megaship or signal source in this shape is INFERRED. Without allies the batch is the single event, byte for byte as before.</para>
    /// </summary>
    internal static ScenarioReplayTemplate GroupTemplate(string scenario, ScenarioPose requestPose, string group, string? allies = null)
    {
        ScenarioReplayBatch batch = allies is null
            ? new(0, [GroupEvent(requestPose, group, 0)])
            : new(0, [GroupEvent(requestPose, group, 0), GroupEvent(requestPose, allies, 1)]);
        return new ScenarioReplayTemplate(scenario, [batch]);
    }

    private static ScenarioEventTemplate GroupEvent(ScenarioPose requestPose, string group, ulong counter)
    {
        // Recorded RPC150 fields. Test policy sends the group with the opener at the full request pose; only the group name varies.
        var bag = new ScenarioBagTemplate(
            Strings: [(2, "ScenarioObjectGroups"), (3, group), (26, "JumpInPoint")],
            Bytes: [(17, 1)], Ids: [(5, new ScenarioToken(TokenName.Requester, 0))],
            Poses: [(0, new ScenarioPoseTemplate(null, null, null, requestPose.Flag))],
            Numbers: [], Signed: [], StringLists: [], NumberLists: [], SignedLists: [], ByteLists: [], IdLists: [], Triples: []);
        return new ScenarioEventTemplate(1, new ScenarioToken(TokenName.Counter, counter), bag,
            ScenarioEventPayload.None, References: [], Objects: []);
    }
}
