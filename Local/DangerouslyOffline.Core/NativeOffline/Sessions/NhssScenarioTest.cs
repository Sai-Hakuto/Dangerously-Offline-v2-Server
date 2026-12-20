using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID (EDO_NHSS_TEST, default off; testing_tools/AX-OBJECTIVE-PRESET.md, registry THG-16): answers a client scenario request that
/// looks like a non-human (Thargoid) signal source with RPC148 and, after the opener, one RPC150 <c>ScenarioObjectGroups</c> group.
/// THG-17: the shared <c>+&lt;token&gt;</c> suffix adds an allied group as a second event (<see cref="ThargoidEncounterTest.GroupTemplate"/>).
/// <para>EVIDENCE (research 2026-11-05): the official server lists no signal sources; the client generates USS/NHSS itself in supercruise from
/// <c>resources/ussregion/list</c> and, after the drop, sends RPC136 with a scenario name. An unrecorded <c>LUA_</c> name is otherwise left
/// unanswered (<see cref="LocalScenarioAuthority.ScenarioName"/>), so an NHSS drop got no Thargoids.</para>
/// <para>POLICY (unproven): a matching <c>LUA_</c> name is answered with the request name itself (the one recorded LUA_ pair maps to another
/// name, so the real answer is unknown); the group is the shared <see cref="ThargoidEncounterTest"/> table, same switch values; the bag is the
/// recorded megaship shape. A private recorded-start template and the megaship encounter test take precedence.</para>
/// <para>INFERENCE (client scenariodata names, private client-data inventory, lowercase there): a name matches when it starts with
/// <c>LUA_USS_ThargoidWar</c>, contains <c>ambushaxforces</c> or <c>distresscall_thargoidwar</c>, or is NHSS-type: contains <c>saucer</c>
/// (the client's word for Thargoid ships: convoysaucer, artifactwithdestroyedsaucer, saucerskirmish), <c>nonhuman</c>, or the Thargoid hunter
/// variants <c>_glaive</c> / <c>_scythe</c>. A <c>_peaceful</c> variant never matches. All checks ignore case (the recorded wire name is mixed
/// case, the inventory lowercase).</para>
/// </summary>
internal static class NhssScenarioTest
{
    internal const string Variable = "EDO_NHSS_TEST";

    private static readonly string[] Contained = ["ambushaxforces", "distresscall_thargoidwar", "saucer", "nonhuman", "_glaive", "_scythe"];

    /// <summary>Whether a requested scenario name is a Thargoid signal source for this test (see the class summary).</summary>
    internal static bool Matches(string name) =>
        !name.Contains("_peaceful", StringComparison.OrdinalIgnoreCase)
        && (name.StartsWith("LUA_USS_ThargoidWar", StringComparison.OrdinalIgnoreCase)
            || Contained.Any(token => name.Contains(token, StringComparison.OrdinalIgnoreCase)));

    private static readonly Lazy<(string? Group, string? Allies)> environment = new(() => ThargoidEncounterTest.Read(Variable, "nhss", "NHSS scenario test",
        Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's group, read once per process (one diagnostic line when it is on or not recognised).</summary>
    internal static string? FromEnvironment() => environment.Value.Group;
    /// <summary>The environment's allied group (THG-17, the shared <c>+&lt;token&gt;</c> suffix), from the same single read.</summary>
    internal static string? AlliesFromEnvironment() => environment.Value.Allies;

    /// <summary>The group a switch value selects (the <see cref="ThargoidEncounterTest"/> values), or null: off.</summary>
    internal static string? FromValue(string? value) => ThargoidEncounterTest.FromValue(Variable, "nhss", "NHSS scenario test", value);

    /// <summary>The group template for a matching scenario name, or null; <paramref name="allies"/> adds the allied group (THG-17).</summary>
    internal static ScenarioReplayTemplate? For(string scenario, ScenarioPose requestPose, string group, string? allies = null) =>
        Matches(scenario) ? ThargoidEncounterTest.GroupTemplate(scenario, requestPose, group, allies) : null;
}
