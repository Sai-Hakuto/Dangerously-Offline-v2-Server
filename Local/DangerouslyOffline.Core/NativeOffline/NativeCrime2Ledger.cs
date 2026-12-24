namespace DangerouslyOffline.Core;

/// <summary>The crime web API an account's client speaks: the save's game version decides (docs/v2/CRIME2-SLICE1.md "Build gating").</summary>
internal enum NativeCrimeModel
{
    /// <summary>Client 334925 and older: crime/commit, crime/pay, crime/handin, ship/scan and the <see cref="NativeCombatLedger"/> model.</summary>
    Legacy,
    /// <summary>Client 337337 ("Law and Disorder"): crime2/* and the <see cref="NativeCrime2Ledger"/> model.</summary>
    Crime2
}

/// <summary>Build gating of the two crime models.</summary>
internal static class NativeCrimeModels
{
    /// <summary>The first client build with the crime2 web API (client 337337, docs/v2/V2-SERVER-ADAPTATION.md).</summary>
    internal const uint Crime2Build = 337337;

    /// <summary>The crime model of <paramref name="account"/>: <see cref="NativeCrimeModel.Crime2"/> when its save is build 337337 or later, else
    /// <see cref="NativeCrimeModel.Legacy"/> (no save included). Read per request, so a save imported from the other build switches at once.</summary>
    internal static NativeCrimeModel Of(AccountState account) =>
        account.NativeSave?.Profile.GameVersion.Version >= Crime2Build ? NativeCrimeModel.Crime2 : NativeCrimeModel.Legacy;
}

/// <summary>One jurisdiction's penalty: fine and bounty in credits and, once confirmed, the systems the crimes were committed in.</summary>
public sealed class NativeCrime2Penalty
{
    // Local only. Recreating a paid jurisdiction starts a new debt without the original approval.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TerminalReservation{get;set;}
    public ulong Fine { get; set; }
    public ulong Bounty { get; set; }
    /// <summary>Systems of the confirmed crimes, in first-seen order (snapshot member <c>systems</c>); empty for an unconfirmed (UCB) entry.</summary>
    public List<ulong> Systems { get; set; } = [];
}

/// <summary>The unconfirmed bounties (UCB) of one system, faction and power jurisdictions kept apart (their ids may collide).</summary>
public sealed class NativeCrime2Ucb
{
    public Dictionary<ulong, NativeCrime2Penalty> Factions { get; set; } = [];
    public Dictionary<ulong, NativeCrime2Penalty> Powers { get; set; } = [];
    /// <summary>The crimes (commits that booked an amount) this UCB holds, for the 4.5 statistic Total_Cleared_Unclaimed_Crimes; 0 in older state.</summary>
    public int Crimes { get; set; }
}

/// <summary>The piracy honour counters (rules section 11, snapshot member <c>trustworthiness</c>). CAPTURE (full-20261209-205116): the client
/// owns them and uploads them with every commander/savegame (<c>legalStates.trustworthiness</c>); the server stores and serves them.</summary>
public sealed class NativeCrime2Trust
{
    public int Interactions { get; set; }
    public int TrustworthyInteractions { get; set; }
}

/// <summary>The recent damage a ship did to settlement defences in one system: how many reports the current series holds and when the last one came.
/// Judged by <see cref="NativeCrime2Laws.ForgivesShipBump"/>. Server-owned, never served to the client.</summary>
public sealed class NativeCrime2ShipBumps
{
    public ulong System { get; set; }
    public int Count { get; set; }
    public long LastAt { get; set; }
}

/// <summary>
/// The crime2 legal state of a 337337 commander (docs/v2/CRIME2-SLICE1.md "State"): confirmed fines and bounties per minor faction and per
/// Power, unconfirmed bounties per system, the Pilots' Federation bounty, the honour counters, ship notoriety per slot and the danger flag.
/// Null on <see cref="AccountState.NativeCrime2"/> for legacy accounts and until the first crime2 use.
/// </summary>
public sealed class NativeCrime2Ledger
{
    /// <summary>Storage bound: jurisdictions per map (spec "Bounds").</summary>
    public const int MaximumJurisdictions = 512;
    /// <summary>Storage bound: systems holding unconfirmed bounties (spec "Bounds").</summary>
    public const int MaximumUcbSystems = 64;
    /// <summary>Storage bound: systems listed per confirmed jurisdiction (local bound, same as the UCB systems).</summary>
    public const int MaximumSystems = 64;
    /// <summary>Storage bound: ship slots with notoriety (local bound, one per jurisdiction bound).</summary>
    public const int MaximumShips = 512;
    /// <summary>Amounts saturate here (spec "Bounds": 10^12 credits).</summary>
    public const ulong MaximumAmount = 1_000_000_000_000;
    /// <summary>Upper bound of the honour counters (local bound).</summary>
    public const int MaximumCounter = 1_000_000;

    public Dictionary<ulong, NativeCrime2Penalty> Factions { get; set; } = [];
    public Dictionary<ulong, NativeCrime2Penalty> Powers { get; set; } = [];
    /// <summary>Unconfirmed bounties per system address.</summary>
    public Dictionary<ulong, NativeCrime2Ucb> Ucb { get; set; } = [];
    /// <summary>The Pilots' Federation bounty (always 0 in slice 1: PvP bounties are a later slice).</summary>
    public ulong PilotsFed { get; set; }
    public NativeCrime2Trust Trust { get; set; } = new();
    /// <summary>Ship notoriety per ship slot (the save's vessel id); a slot at 0 is removed.</summary>
    public Dictionary<int, double> ShipNotoriety { get; set; } = [];
    /// <summary>Per ship slot, the Unix time its <see cref="ShipNotoriety"/> value applies from (the last raise or decay step); empty in older state,
    /// where the decay clock starts at the next dispatch (<see cref="NativeCrime2Laws.DecayedNotoriety"/>).</summary>
    public Dictionary<int, long> NotorietyAt { get; set; } = [];
    /// <summary>The last commander/indanger flag and its Unix time (0: never sent).</summary>
    public bool InDanger { get; set; }
    public long InDangerAt { get; set; }
    /// <summary>The current series of damage to settlement defences from a ship; null until the first one (and in older state).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeCrime2ShipBumps? ShipBumps { get; set; }

    /// <summary>The bounds checked when state.json loads (null is valid: no crime2 state yet).</summary>
    public static bool Valid(NativeCrime2Ledger? ledger) => ledger is null
        || ledger.Factions is not null && ledger.Powers is not null && ledger.Ucb is not null && ledger.Trust is not null && ledger.ShipNotoriety is not null
        && Map(ledger.Factions, confirmed: true) && Map(ledger.Powers, confirmed: true)
        && ledger.Ucb.Count <= MaximumUcbSystems
        && ledger.Ucb.Values.All(ucb => ucb is not null && Map(ucb.Factions, false) && Map(ucb.Powers, false) && ucb.Crimes is >= 0 and <= MaximumCounter)
        && ledger.PilotsFed <= MaximumAmount
        && ledger.Trust.Interactions is >= 0 and <= MaximumCounter && ledger.Trust.TrustworthyInteractions is >= 0 and <= MaximumCounter
        && ledger.ShipNotoriety.Count <= MaximumShips
        && ledger.ShipNotoriety.All(ship => ship.Key >= 0 && double.IsFinite(ship.Value) && ship.Value is > 0 and <= NativeCrime2Laws.MaximumNotoriety)
        && ledger.NotorietyAt is not null && ledger.NotorietyAt.Count <= MaximumShips && ledger.NotorietyAt.All(ship => ship.Key >= 0 && ship.Value >= 0)
        && ledger.InDangerAt >= 0
        && (ledger.ShipBumps is null || ledger.ShipBumps.Count is >= 0 and <= MaximumCounter && ledger.ShipBumps.LastAt >= 0);

    private static bool Map(Dictionary<ulong, NativeCrime2Penalty>? map, bool confirmed) => map is not null && map.Count <= MaximumJurisdictions
        && map.Values.All(entry => entry is not null && entry.Fine <= MaximumAmount && entry.Bounty <= MaximumAmount && entry.Systems is not null
            && entry.Systems.Count <= (confirmed ? MaximumSystems : 0) && entry.Systems.Distinct().Count() == entry.Systems.Count);

    /// <summary>a + b, saturated at <see cref="MaximumAmount"/>.</summary>
    internal static ulong Add(ulong a, ulong b) => a >= MaximumAmount || b >= MaximumAmount - a ? MaximumAmount : a + b;
}
