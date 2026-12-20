using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The AX conflict zone tiers of a war system (docs/TW-WAR-BOARDS-SPEC.md section 7). Tier names are the client's own Lua scenario suffixes
/// (CLIENT: <c>Warzone_TG_{Low,Med,High,VeryHigh}</c>, titled by <c>warzone_tg_{low,med,high,veryhigh}</c>).
/// <para>Phase default (POLICY from CLIENT evidence): the client's state guides <c>factionstate_thargoid_probing_guide</c> (Alert) and
/// <c>factionstate_thargoid_harvest_guide</c> (Invasion) both tell the player to "engage in AX conflict zones"; the Controlled and Recovery guides do not. So
/// Alert gets Low and Med, Invasion all four, Controlled and Recovery none.</para>
/// </summary>
internal static class NativeAxZones
{
    internal static readonly string[] Tiers=["Low","Med","High","VeryHigh"];
    internal const int MaximumZones=4;

    /// <summary>The phase's default tiers.</summary>
    internal static IReadOnlyList<string> Default(NativeThargoidWarPhase phase)=>phase switch
    {
        NativeThargoidWarPhase.Alert=>["Low","Med"],
        NativeThargoidWarPhase.Invasion=>Tiers,
        _=>[],
    };
    /// <summary>The tiers of a listed system: its file override, else the phase default.</summary>
    internal static IReadOnlyList<string> Of(NativeThargoidWar.WarSystem system)=>system.AxZones??Default(system.Phase);
    /// <summary>A tier name in any case, as the client spells it, or null.</summary>
    internal static string? Tier(string? value)=>Tiers.FirstOrDefault(tier=>tier.Equals(value?.Trim(),StringComparison.OrdinalIgnoreCase));
    /// <summary>The war file's "axZones" array: 0..4 distinct tier names (any case). Null on any defect.</summary>
    internal static List<string>? ParseTiers(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>MaximumZones)return null;
        var list=new List<string>();
        foreach(var item in value.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.String||Tier(item.GetString()) is not {} tier||list.Contains(tier))return null;
            list.Add(tier);
        }
        return list;
    }
}
