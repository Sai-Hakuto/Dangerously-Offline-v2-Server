using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID (EDO_THARGOID_SCENARIO_TEST, default off; docs/THARGOID-SPAWN.md): sends one RPC150 <c>ScenarioObjectGroups</c> group, once per session, into a
/// scenario the client opens by itself at an ordinary place instead of the damaged megaship. Value: <c>&lt;scene&gt;:&lt;group&gt;</c>, for example
/// <c>installation:scouts2</c> or <c>megaship:cyclops</c>. The scene is <c>installation</c> (<c>Installation_Standard</c>, EVIDENCE: RPC136 recorded, 494 official
/// <c>scenarioCSMName</c> entries) or <c>megaship</c> (<c>Megaship_Standard</c>, an undamaged megaship: EVIDENCE in the document only, 257 entries, RPC136 not recorded),
/// or <c>axzone</c> (any requested <c>Warzone_TG_*</c> name, the signal of EDO_AX_ZONE_TEST: UNKNOWN whether the client ever asks for it).
/// The group token takes the fixed values of <see cref="ThargoidEncounterTest"/>; <c>mission</c> and an allied <c>+</c> suffix are refused, because this test is one fixed group.
/// <para>POLICY (unproven): the bag is the recorded megaship shape (<see cref="ThargoidEncounterTest.GroupTemplate"/>); the client accepting it in these scenes is the
/// question this test answers. A private recorded-start template and the two older tests take precedence; this one never changes their output.</para>
/// </summary>
internal static class ThargoidScenarioTest
{
    internal const string Variable = "EDO_THARGOID_SCENARIO_TEST";

    /// <summary>The scene <c>axzone</c> answers any requested <c>Warzone_TG_*</c> name (the AX conflict zone of EDO_AX_ZONE_TEST; the tier is not fixed); the others one fixed name.</summary>
    internal const string AxPattern = "Warzone_TG_*";

    /// <summary>True when the selection answers the (already mapped) requested scenario name.</summary>
    internal static bool Matches(Selection selection, string scenario) => selection.Scenario == AxPattern
        ? scenario.Length > AxPattern.Length - 1 && scenario.StartsWith(AxPattern[..^1], StringComparison.Ordinal)
        : selection.Scenario == scenario;

    /// <summary>The scenario this test answers and the object group it sends.</summary>
    internal sealed record Selection(string Scenario, string Group);

    private static readonly IReadOnlyDictionary<string, string> Scenes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["installation"] = "Installation_Standard",
        ["megaship"] = "Megaship_Standard",
        ["axzone"] = AxPattern,
    };

    /// <summary>The selection of a switch value, or null: off (absent, empty or not recognised).</summary>
    internal static Selection? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Trim().ToLowerInvariant().Split(':');
        if (parts.Length != 2 || !Scenes.TryGetValue(parts[0].Trim(), out var scenario)) return null;
        var token = parts[1].Trim();
        if (token.Contains('+', StringComparison.Ordinal)) return null;
        return ThargoidEncounterTest.Group(token) is { } group && group != ThargoidEncounterTest.FollowMission ? new(scenario, group) : null;
    }

    private static readonly Lazy<Selection?> environment = new(() => FromValue(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's selection, read once per process (one diagnostic line when it is on or not recognised).</summary>
    internal static Selection? FromEnvironment() => environment.Value;

    /// <summary><see cref="Parse"/> with the diagnostic line of the other Thargoid test switches.</summary>
    internal static Selection? FromValue(string? value)
    {
        var selected = Parse(value);
        if (selected is { } on)
            OfflineDiagnostics.Current?.Write("warning", "scenario", "thargoid-scenario.on", "Thargoid scenario test is on (owner test aid).",
                new Dictionary<string, string?> { ["scenario"] = on.Scenario, ["group"] = on.Group });
        else if (!string.IsNullOrWhiteSpace(value))
            OfflineDiagnostics.Current?.Write("warning", "scenario", "thargoid-scenario.invalid", "The Thargoid scenario test value is not recognised; the test stays off.",
                new Dictionary<string, string?> { ["variable"] = Variable, ["length"] = value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        return selected;
    }
}
