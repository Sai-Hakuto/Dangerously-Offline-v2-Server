namespace DangerouslyOffline.Core;

/// <summary>
/// THG-07 anti-xeno (AX) combat bonds: what a Thargoid ship kill reported by PUT npc/kill pays. Shapes, evidence and gaps:
/// testing_tools/living-world/backend/COMBAT-ROUTES.md, section "Anti-xeno combat bonds (THG-07)".
/// <para>EVIDENCE: a Thargoid kill reaches the server only as PUT npc/kill (v68 live runtime log 2026-11-05: two Scout kills, query fields
/// authToken, factionId, fTime, machineId, machineToken, otherCmdrId, prototype, rank, uid, vesselType, warzone; empty body). The faction is the
/// Thargoid superpower id 9: the v68 session state kept the last kill's victim faction 9, the Thargoid ship death of capture full-20261105-015004
/// carried npcKillerFactionId=9, and the daily digest names 9 Thargoid. EVIDENCE (derived from the v68 bounty row: 2 kills, both valued at the
/// rank-8 bounty): vesselType=ship, warzone=0, rank=8.</para>
/// <para>INFERRED: the prototype value is the killed object's prototype name. The v68 values were not logged; at both kill instants the engine
/// log destroyed UnknownSaucer_E and UnknownSaucer, inside the scouts_x2 encounter the owner saw as two Scouts.</para>
/// <para>POLICY: every amount below. These are the public post-2023 figures as given by the owner, not captured server values.</para>
/// </summary>
internal static class NativeAxBonds
{
    /// <summary>EVIDENCE: the Thargoid superpower id carried as npc/kill factionId (and npcKillerFactionId on a Thargoid death).</summary>
    internal const ulong ThargoidFactionId=9;
    /// <summary>POLICY: voucher-row qty added per AX kill (ship conflict-zone bonds add 2, captured; no AX kill was captured).</summary>
    internal const long Quantity=1;
    /// <summary>POLICY: the ship type paid for a Thargoid prototype that <see cref="Prototypes"/> does not name (the lowest value: underpaying is the safe failure).</summary>
    internal const string Fallback="Scout";

    /// <summary>
    /// POLICY (the one table of AX values). Interceptors: Cyclops 8M, Basilisk 24M, Medusa 40M, Hydra 60M, Orthrus 40M (owner figures, public
    /// post-2023 values). Scouts: POLICY-approximate about 80k each (Scout, Marauder, Inciter, Regenerator, Berserker; the public figures vary by
    /// variant). Glaive and Scythe: POLICY-approximate 4.5M, unverified. Tune here only.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,long> Values=new Dictionary<string,long>(StringComparer.Ordinal)
    {
        ["Scout"]=80_000,["Marauder"]=80_000,["Inciter"]=80_000,["Regenerator"]=80_000,["Berserker"]=80_000,
        ["Glaive"]=4_500_000,["Scythe"]=4_500_000,
        ["Cyclops"]=8_000_000,["Basilisk"]=24_000_000,["Medusa"]=40_000_000,["Hydra"]=60_000_000,["Orthrus"]=8_000_000, // Orthrus: POLICY, owner decision 2026-11-09: priced as a Cyclops until a live kill shows the real value.
    };

    /// <summary>
    /// npc/kill prototype token (case-insensitive; the client's ship prototype name) to ship type. The client's own names (build 334925 localisation, read-only:
    /// "scout_type" = Cyclops, "scout_q_type" = Basilisk, "scout_hq_type" = Medusa, "scout_nq_type" = Hydra, "scout_cargo_type"/"scout_seed_type" = Orthrus, display name
    /// "Thargoid Interceptor"; "unknownsaucer*_type" = Marauder/Inciter/Berserker/Regenerator, display name "Thargoid Scout"): the prototype called "Scout" is the
    /// CYCLOPS INTERCEPTOR, not a Thargoid Scout.
    /// <para>EVIDENCE (live 2026-11-08 16:37 UTC, rs98): a Cyclops from interceptor_cyclops reported prototype "Scout" (raw query value, the ax.kill log field "prototype"; the classified type is
    /// the field "shipType"), and the client's own FactionKillBond for that kill was 8,000,000. The other tokens are INFERRED from the same localisation pattern. An unnamed token still
    /// pays <see cref="Fallback"/> and is logged (business.combat ax.kill, mapped=false) so a live kill can name it.</para>
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,string> Prototypes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Scout"]="Cyclops",["Scout_Q"]="Basilisk",["Scout_HQ"]="Medusa",["Scout_NQ"]="Hydra",["Scout_Cargo"]="Orthrus",["Scout_Seed"]="Orthrus",
        ["UnknownSaucer"]="Marauder",["UnknownSaucer_E"]="Inciter",["UnknownSaucer_F"]="Berserker",["UnknownSaucer_H"]="Regenerator",
    };

    /// <summary>
    /// A Thargoid ship kill: a ship victim of the Thargoid faction (9), or a ship the client reported without any faction
    /// (<paramref name="factionless"/>: the factionId literal <c>Invalid</c>, see <see cref="NativeCombatServices.NativeFactionId"/>) whose prototype
    /// is a Thargoid token (<see cref="IsThargoidPrototype"/>). INFERRED (TEST 2026-11-17 22:00Z, Deciat war world): the Thargoids of the client's own
    /// interdiction spawn (resource claim ThargoidInterdictor_%u) carry no faction, so their kills arrived as factionId=Invalid.
    /// </summary>
    internal static bool IsThargoidKill(string vesselType,ulong factionId,bool factionless=false,string prototype="")
        =>vesselType=="ship"&&(factionId==ThargoidFactionId||factionless&&IsThargoidPrototype(prototype));

    /// <summary>
    /// A Thargoid ship prototype token: a <see cref="Prototypes"/> key, or the families those keys come from (<c>Scout_*</c> interceptors,
    /// <c>UnknownSaucer*</c> scouts), or any token naming Thargoid. Human ship tokens never match ("Asp_Scout" does not start with "Scout").
    /// POLICY: the prefix rule is how a faction-less kill is recognised; an unnamed Thargoid token found this way pays <see cref="Fallback"/>.
    /// </summary>
    internal static bool IsThargoidPrototype(string prototype)
        =>Prototypes.ContainsKey(prototype)||prototype.StartsWith("Scout_",StringComparison.OrdinalIgnoreCase)
            ||prototype.StartsWith("UnknownSaucer",StringComparison.OrdinalIgnoreCase)||prototype.Contains("Thargoid",StringComparison.OrdinalIgnoreCase);

    /// <summary>The ship type and bond value of a prototype; Mapped is false when the fallback was used.</summary>
    internal static (string Type,long Value,bool Mapped) Classify(string prototype)
    {
        var mapped=Prototypes.TryGetValue(prototype,out var type);
        type=mapped?type!:Fallback;
        return (type,Values[type],mapped);
    }
}
