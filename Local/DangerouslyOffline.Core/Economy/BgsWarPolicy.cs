namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Optional faction-wars hooks of the BGS tick (docs/faction-wars/SPEC-2026-11-20.md 8.1 T1; the implementation is
/// <see cref="FactionWars.FactionWarPolicy"/>). <see cref="BgsModel.Advance"/> and <see cref="BgsModel.Seed"/> take one as an optional last
/// argument; without one (null, the default and every server path today) the BGS is byte-identical to the code before this class existed
/// (FW-R13, pinned by FactionWarsOffPinTests). The server passes its own copy per write only with EDO_FACTION_WARS on (NativeFactionWars); the harness and tests pass theirs.
/// </summary>
public abstract class BgsWarPolicy
{
    /// <summary>The start of one system's tick <paramref name="k"/>, before any other hook of it (S3, spec 10.1 point 2: the idempotency key of the tick's effects).</summary>
    internal virtual void BeginTick(BgsSystemState s,long k){}
    /// <summary>Step 1, a war or civil war conflict (any phase). True when the policy ran it this tick (the flat rules are skipped).</summary>
    internal abstract bool Step(BgsSystemState s,BgsConflict c,long k,BgsOptions o,BgsEffects a,BgsEffects b);
    /// <summary>Step 1, a conflict removed because a side is gone (its fronts are freed).</summary>
    internal abstract void Removed(BgsSystemState s,BgsConflict c,long k);
    /// <summary>Step 3, after drift and before the floor: zero-sum influence moves among the unlocked factions and occupation asset hand-overs (6.7).
    /// True when it changed anything a document shows (an owner or the controller can change even when no influence moved).</summary>
    internal abstract bool Influence(BgsSystemState s,long k,BgsOptions o,List<BgsFaction> free);
    /// <summary>Step 4: whether the influence trigger may start this conflict (relations, cooldowns).</summary>
    internal abstract bool Allow(BgsSystemState s,BgsFaction attacker,BgsFaction defender,string type,long k);
    /// <summary>Step 4: a conflict the influence trigger just started.</summary>
    internal abstract void Started(BgsSystemState s,BgsConflict c,long k);
    /// <summary>Step 4, after the trigger: wars declared by intervention and foothold arrivals for this system. True when anything changed.</summary>
    internal abstract bool Declare(BgsSystemState s,long k,BgsOptions o,HashSet<string> busy);
    /// <summary>Steps 2 and 4: whether a faction may retreat (a faction's last system never retreats, FW-R12).</summary>
    internal abstract bool MayRetreat(BgsSystemState s,BgsFaction f);
    /// <summary>A BGS expansion found no simulated target (under a policy expansions never seed new systems, coordinator Q6): the strategic layer may carry
    /// it to one of the candidate systems (nearest first). True when it did.</summary>
    internal abstract bool PlaceStrategic(BgsExpansion expansion,IReadOnlyList<ulong> candidates);
    /// <summary>Step 2, an expansion turning active: the policy may pay the expansion tax itself (round 4: an occupier's tax never flows to the factions
    /// it pushes out). False: the flat rule shares it among all unlocked factions.</summary>
    internal virtual bool ExpansionTax(BgsSystemState s,BgsFaction f,double take,BgsOptions o)=>false;
    /// <summary>A new state seeded from the pack: strategic owner deltas and the hand-over of a strategic war (6.8).</summary>
    internal abstract void Seeded(BgsSystemState s,long nowUnix,BgsOptions o);
}
