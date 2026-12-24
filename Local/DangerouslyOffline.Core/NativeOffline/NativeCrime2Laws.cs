using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The numbers of the crime2 model (client 337337, "Law and Disorder"). Every value names its source: CAPTURE = the official in-world capture
/// full-20261209-205116 (docs/v2/CRIME2-SHAPES.md last section), RULES = docs/v2/LAW-AND-DISORDER-RULES.md, PROVISIONAL = a local rule until a
/// capture shows the official one.
/// </summary>
internal static class NativeCrime2Laws
{
    /// <summary>
    /// GET crime2/config, byte for byte (CAPTURE 2026-12-09 18:51:51Z, docs/v2/CRIME2-SHAPES.md "Official capture check"): only criminalTiers is sent;
    /// the client defaults the rest (per-kind tables, multipliers, PF penalties) and forces tier1FineThreshold to 1.
    /// </summary>
    internal const string Config = "{\"criminalTiers\":{\"tier2FineThreshold\":50000,\"tier2BountyThreshold\":1,\"tier3BountyThreshold\":500000,\"tier4BountyThreshold\":15000000,\"tier5BountyThreshold\":40000000}}";
    /// <summary>The tier thresholds of <see cref="Config"/> (CAPTURE); tier 1 starts at a fine of 1 (client rule, docs/v2/CRIME2-WIRE-NOTES.md).</summary>
    internal const ulong Tier1Fine = 1, Tier2Fine = 50_000, Tier2Bounty = 1, Tier3Bounty = 500_000, Tier4Bounty = 15_000_000, Tier5Bounty = 40_000_000;

    /// <summary>The crime tier of a jurisdiction's amounts under <see cref="Config"/> (RULES section 1: 0 clean, 1 fines only, 2..5 bounties).
    /// The capture's 24000 bounty was paid with crimeTier=2.</summary>
    internal static int Tier(ulong fine, ulong bounty) =>
        bounty >= Tier5Bounty ? 5 : bounty >= Tier4Bounty ? 4 : bounty >= Tier3Bounty ? 3 : bounty >= Tier2Bounty || fine >= Tier2Fine ? 2 : fine >= Tier1Fine ? 1 : 0;

    /// <summary>
    /// The Power's share of a crime's law value, in fifths. CAPTURE: piracy (law bounty 25000) gave faction 20000 + power 5000, assault (law 5000)
    /// faction 4000 + power 1000: the Power gets one fifth, the faction the rest.
    /// </summary>
    internal const ulong PowerShareFifths = 1;

    /// <summary>
    /// Notoriety rule: a confirm raises the current ship's notoriety by confirmed total / <see cref="NotorietyStep"/> (not rounded), at most
    /// <see cref="MaximumNotoriety"/>. CAPTURE full-20261209-205116: 30000 confirmed (faction 24000 + power 6000) gave 3. CAPTURE full-20261213-132738
    /// (11:26:02, 11:27:10): piracy against authority, faction 20000 + power 5000, gave vessels[{slot:25,notoriety:2.5}]; then assault, +8000 +2000, gave 3.5.
    /// </summary>
    internal const ulong NotorietyStep = 10_000;
    /// <summary>PROVISIONAL cap of ship notoriety (the legacy notoriety scale tops at 10, NativeNotoriety).</summary>
    internal const double MaximumNotoriety = 10;
    internal static double RaisedNotoriety(double current, ulong confirmed) =>
        confirmed == 0 ? current : Math.Min(MaximumNotoriety, current + (double)confirmed / NotorietyStep);

    /// <summary>
    /// Ship notoriety decay per hour. CAPTURE (full-20261209-205116, 19:23:13): 300 s after the 19:18:13 confirm (notoriety 3) the server pushed 1.96 for
    /// that ship, with no squadron perk of the notorietyDecay type equipped; official data (the same capture's squadron/perks): the notorietyDecay
    /// perk effect is {"value":-12.5,"tickTime":3600}. 3 - 12.5 x 300 / 3600 = 1.958 -> 1.96: the captured point is this rate. INFERENCE: linear and
    /// pro rata (a whole -12.5 tick per hour would not give 1.96 at 300 s). GAP: what the perk adds when it is equipped (no capture with the perk).
    /// POLICY: wall-clock time (the official server decays a commander who is not playing too; ours applies the elapsed time at the next dispatch).
    /// </summary>
    internal const double NotorietyDecayPerHour = 12.5;
    /// <summary>The decay step and push period. CAPTURE: one push, exactly 300 s after the confirm reply. INFERENCE: later pushes every 300 s (the capture
    /// ends 50 s after the first). Ours: the first dispatch of the commander at or after the period (the outbox cannot schedule ahead).</summary>
    internal const long NotorietyDecayPeriodSeconds = 300;
    /// <summary>
    /// The decay of one whole period. CAPTURE full-20261213-132738: pushes at 11:32:11, 11:37:10, 11:42:11 (every 300 s after the 11:27:10 commit)
    /// carried 3.5 -> 2.46 -> 1.42 -> 0.38, and the savegame then served 0.3799999999999999 = 3.5 - 1.04 - 1.04 - 1.04 in doubles: the server subtracts
    /// 1.04 per period (12.5 x 300 / 3600 rounded to 0.01), not a pro-rata amount. Also 1.96 -> 0.92 at 10:41:40 and the earlier 3 -> 1.96.
    /// </summary>
    internal const double NotorietyDecayPerPeriod = 1.04;
    /// <summary>Whole decay periods in <paramref name="seconds"/>.</summary>
    internal static long DecayPeriods(long seconds) => seconds <= 0 ? 0 : seconds / NotorietyDecayPeriodSeconds;
    /// <summary><paramref name="current"/> notoriety after the whole periods in <paramref name="seconds"/>, 1.04 each, not below 0.</summary>
    internal static double DecayedNotoriety(double current, long seconds)
    {
        var periods = DecayPeriods(seconds);
        for (var i = 0L; i < periods && current > 0; i++) current -= NotorietyDecayPerPeriod;
        return Math.Max(0, current);
    }

    /// <summary>The 45 crimes of polities.N.laws.crimes in the order the 4.5 starsystem documents list them (CAPTURE).</summary>
    private static readonly string[] CrimeNames = ["assault", "murder", "piracy", "stolen", "illegalCommodities", "disobeyPolice", "fireInNoFireZone", "fireInStation", "dumpingDangerous", "dumpingNearStation", "dockingMinorBlockingAirlock", "dockingMajorBlockingAirlock", "dockingMinorBlockingLandingPad", "dockingMajorBlockingLandingPad", "dockingMinorTresspass", "dockingMajorTresspass", "interdiction", "collidedAtSpeedInNoFireZone", "collidedAtSpeedInNoFireZone_hulldamage", "passengerWanted", "recklessWeaponsDischarge", "onFoot_murder", "onFoot_assault", "onFoot_damagingDefences", "onFoot_trespass", "onFoot_breakingAndEntering", "onFoot_theft", "onFoot_detectionOfWeapon", "onFoot_failureToSubmitToPolice", "onFoot_recklessEndangerment", "onFoot_carryingIllegalGoods", "onFoot_carryingStolenGoods", "onFoot_carryingIllegalData", "onFoot_propertyTheft", "onFoot_identityTheft", "onFoot_eBreachUse", "onFoot_arcCutterUse", "onFoot_overchargedPort", "onFoot_overchargeIntent", "onFoot_profileCloningIntent", "onFoot_murderCommander", "shuttleDestruction", "onFoot_dataTransfer", "stationTamperingMinor", "stationTamperingMajor"];
    /// <summary>
    /// fine/bounty per <see cref="CrimeNames"/> entry. CAPTURE (every starsystem document of full-20261209-205116: Seginus, Ceri, Ikatere, HR 5630,
    /// Herculis Sector GB-X b1-4): one table for every polity seen (alliance, federation and independent; communism, corporate, democracy,
    /// dictatorship, megaconstruction), unlike the per-government tables of 334925 (Economy.PolityLaws, which keeps serving v1 documents).
    /// </summary>
    private const string Table = "0/5000 0/100000 0/25000 1/0 1/0 3000/0 1000/0 5000/0 2000/0 1000/0 1000/0 0/5000 1000/0 0/5000 1000/0 0/5000 3000/0 1000/0 5000/0 0/40000 3000/0 0/25000 0/3000 0/10000 1000/0 5000/0 2000/0 1000/0 2000/0 1000/0 1/0 1/0 1/0 3000/0 4000/0 5000/0 3000/0 2000/0 500/0 500/0 0/300000 0/150000 5000/0 5000/0 10000/0";
    /// <summary>CAPTURE: the anarchy polity differs only in stolen (0/0); the carrier polity is all zero.</summary>
    private const string AnarchyStolen = "stolen", Anarchy = "anarchy", Carrier = "carrier";
    private static readonly Dictionary<string, (ulong Fine, ulong Bounty)> Rows = Parse();

    /// <summary>
    /// PROVISIONAL: the law value of the client's crime type <c>generic</c> and of any type without a row (client types such as ScannedWithBounty):
    /// the assault row (CAPTURE: bounty 5000).
    /// </summary>
    internal static readonly (ulong Fine, ulong Bounty) Generic = (0, 5_000);

    private static Dictionary<string, (ulong, ulong)> Parse()
    {
        var cells = Table.Split(' ');
        if (cells.Length != CrimeNames.Length) throw new InvalidOperationException("The crime2 law table does not match its crime names.");
        var rows = new Dictionary<string, (ulong, ulong)>(StringComparer.Ordinal);
        for (var i = 0; i < cells.Length; i++)
        {
            var slash = cells[i].IndexOf('/', StringComparison.Ordinal);
            rows[CrimeNames[i]] = (ulong.Parse(cells[i].AsSpan(0, slash), CultureInfo.InvariantCulture), ulong.Parse(cells[i].AsSpan(slash + 1), CultureInfo.InvariantCulture));
        }
        return rows;
    }

    /// <summary>
    /// The law value (fine, bounty) of <paramref name="crime"/> under a jurisdiction whose government code is <paramref name="government"/>
    /// ("" when unknown). The client's <c>illegalCargo</c> is the documents' <c>illegalCommodities</c> (INFERENCE: the 337337 crime-type table
    /// names illegalCargo and no illegalCommodities, CRIME2-WIRE-NOTES.md). A per-unit fine (value 1) is booked once: the commit carries no quantity.
    /// </summary>
    internal static (ulong Fine, ulong Bounty) Value(string crime, string government)
    {
        if (government == Carrier) return (0, 0);
        var name = crime == "illegalCargo" ? "illegalCommodities" : crime;
        if (government == Anarchy && name == AnarchyStolen) return (0, 0);
        return Rows.TryGetValue(name, out var row) ? row : Generic;
    }

    /// <summary>
    /// The crimes that by definition happen inside a station's (or surface port's) no-fire zone: firing there or at the station, the docking
    /// offences (airlock or landing-pad blocking, loitering / trespass on the pads) and collisions at speed in the zone. RULES section 2: "a crime inside
    /// a no-fire zone" confirms the UCB. INFERENCE (no 337337 capture holds one of these crimes: full-20261209-201817/-203438/-205116 commit only
    /// piracy and assault, and the decompiles do not show which client path sets againstAuthority): the station is the authority and witnesses the
    /// crime itself, so <c>crime2/commit</c> confirms these at once, as a crime against authority. Left out on purpose (they do not have to happen in
    /// the zone): dumpingNearStation ("near" the station, maybe outside the zone), recklessWeaponsDischarge (anywhere), stationTamperingMinor/Major and
    /// every onFoot_* type (on-foot crimes keep Odyssey's rules, RULES section 2), interdiction (supercruise).
    /// </summary>
    private static readonly HashSet<string> StationZoneCrimes = new(StringComparer.Ordinal)
    {
        "fireInNoFireZone", "fireInStation", "dockingMinorBlockingAirlock", "dockingMajorBlockingAirlock", "dockingMinorBlockingLandingPad",
        "dockingMajorBlockingLandingPad", "dockingMinorTresspass", "dockingMajorTresspass", "collidedAtSpeedInNoFireZone", "collidedAtSpeedInNoFireZone_hulldamage",
    };
    /// <summary>Whether <paramref name="crime"/> is confirmed at once by <c>crime2/commit</c> because the station witnesses it (<see cref="StationZoneCrimes"/>).</summary>
    internal static bool WitnessedByStation(string crime) => StationZoneCrimes.Contains(crime);

    /// <summary>The crime the client reports for damage to a settlement's defences, on foot and from a ship alike.</summary>
    internal const string DamagingDefences = "onFoot_damagingDefences";
    /// <summary>OWNER POLICY 2026-12-24: this many reports of a series are forgiven.</summary>
    internal const int ForgivenShipBumps = 3;
    /// <summary>OWNER POLICY 2026-12-24 ("close in time"; the length is ours): a series ends after this many quiet seconds.</summary>
    internal const long ShipBumpQuietSeconds = 600;

    /// <summary>
    /// OWNER POLICY 2026-12-24 (docs/v2/LAW-AND-DISORDER-RULES.md section 2): counts one <see cref="DamagingDefences"/> report from a ship and says
    /// whether it is forgiven. The client reports a bump and a shot alike, so only the number tells them apart: the first
    /// <see cref="ForgivenShipBumps"/> of a series in one system are forgiven, the rest are charged. Every report, also a charged one, keeps the series
    /// alive, so sustained fire never earns a new allowance. A clock set back does not end a series.
    /// </summary>
    internal static bool ForgivesShipBump(NativeCrime2Ledger ledger, ulong system, long now)
    {
        now = Math.Max(0, now);
        if (ledger.ShipBumps is not { } series || series.System != system || now - series.LastAt >= ShipBumpQuietSeconds)
            ledger.ShipBumps = series = new() { System = system };
        series.Count = Math.Min(NativeCrime2Ledger.MaximumCounter, series.Count + 1);
        series.LastAt = now;
        return series.Count <= ForgivenShipBumps;
    }

    /// <summary>
    /// fineModifier of a per-unit fine (fine 1) in the 4.5 documents (CAPTURE, every polity of full-20261209-205116): 0.005 for stolen and
    /// illegalCommodities, 0.05 for the three on-foot carrying crimes (334925 served 0.25 / 0.5, Economy.PolityLaws).
    /// </summary>
    internal const double CargoFineModifier = 0.005, OnFootCarryingFineModifier = 0.05;

    /// <summary>
    /// The 4.5 <c>polities.N.laws.crimes</c> object of a polity whose government code is <paramref name="government"/> (CAPTURE: every crime is
    /// {fine, bounty, growthMultiplier 0[, fineModifier]} in the 334925 order; one table for every government seen, anarchy differs in stolen 0/0, carrier
    /// is all zero). The same rows <see cref="Value"/> books, so the served law and the commit amounts never drift apart.
    /// </summary>
    internal static System.Text.Json.Nodes.JsonObject Crimes(string government)
    {
        var crimes = new System.Text.Json.Nodes.JsonObject();
        foreach (var name in CrimeNames)
        {
            var (fine, bounty) = government == Carrier ? (0UL, 0UL) : government == Anarchy && name == AnarchyStolen ? (0UL, 0UL) : Rows[name];
            var crime = new System.Text.Json.Nodes.JsonObject { ["fine"] = fine, ["bounty"] = bounty, ["growthMultiplier"] = 0 };
            if (fine == 1) crime["fineModifier"] = name.StartsWith("onFoot_carrying", StringComparison.Ordinal) ? OnFootCarryingFineModifier : CargoFineModifier;
            crimes[name] = crime;
        }
        return crimes;
    }

    /// <summary>
    /// A GET starsystem reply served to a 337337 commander carries the 4.5 law table (<see cref="Crimes"/>) in every polity, whatever document source
    /// built it (pack builder, shared galaxy, captured document); <c>modifiers</c> and the rest of the document are kept. Legacy commanders, other
    /// routes, non-JSON and failed replies are returned unchanged (the same instance). With <paramref name="security"/> an anarchy-controlled system
    /// built with the band rule's security 0 is served its 4.5 level (<see cref="ProjectSecurity"/>).
    /// </summary>
    internal static NativeDataReply ProjectStarsystem(AccountState account, string operation, NativeDataReply reply,
        Func<NativeSecurityLevels>? security = null, long nowUnixSeconds = 0, Func<ulong,Economy.SystemEconomy?>? marketSystem = null)
    {
        if (operation != StarsystemRoute || reply.Status != 200 || reply.Binary is not null || !reply.Payload.StartsWith('{')
            || NativeCrimeModels.Of(account) != NativeCrimeModel.Crime2) return reply;
        System.Text.Json.Nodes.JsonNode? parsed;
        try { parsed = System.Text.Json.Nodes.JsonNode.Parse(reply.Payload); }
        catch (System.Text.Json.JsonException) { return reply; }
        if (parsed is not System.Text.Json.Nodes.JsonObject root || root["starsystem"] is not System.Text.Json.Nodes.JsonObject outer
            || outer["polities"] is not System.Text.Json.Nodes.JsonObject polities) return reply;
        var changed = false;
        // Match PlacedBlackMarkets. Outside Criminal, only original catalog services survive.
        // The carrier polity owns its Secure Warehouse independently.
        var criminal = outer["starsystem"]?["government"] is System.Text.Json.Nodes.JsonValue governed && governed.TryGetValue<string>(out var systemGovernment)
            && systemGovernment == Economy.EconomyTrade.CriminalGovernment;
        if (criminal && security is not null && outer["starsystem"] is System.Text.Json.Nodes.JsonObject system
            && ProjectSecurity(system, security(), nowUnixSeconds)) changed = true;
        var catalog = !criminal && outer["starsystem"]?["address"] is System.Text.Json.Nodes.JsonValue addressValue &&
            addressValue.TryGetValue<ulong>(out var address) ? marketSystem?.Invoke(address) : null;
        bool CatalogMarket(System.Text.Json.Nodes.JsonNode? entry) => catalog is not null &&
            entry?["id"] is System.Text.Json.Nodes.JsonValue raw && raw.TryGetValue<ulong>(out var id) &&
            catalog.Market(id) is { CatalogBlackMarket:true, HasBlackMarket:true };
        foreach (var (_, node) in polities)
        {
            if (node is not System.Text.Json.Nodes.JsonObject polity) continue;
            var government = polity["government"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
            // 4.5 has no Interstellar Factors (CAPTURE: no 4.5 starsystem document lists "facilitator", 4.4 ones did; marketdata dropped its
            // facilitator flag): every station's "facilitator" service is withdrawn, criminal system or not. The Redemption Office stays, and the
            // voucher routes keep their facilitator rule (they read the pack, not this reply).
            if (polity["markets"] is System.Text.Json.Nodes.JsonObject served)
                foreach (var (_, entry) in served)
                    if (entry?["services"] is System.Text.Json.Nodes.JsonObject services && services.Remove("facilitator")) changed = true;
            if (!criminal && government != Carrier && polity["markets"] is System.Text.Json.Nodes.JsonObject markets)
                foreach (var (_, entry) in markets)
                {
                    if (entry?["services"] is not System.Text.Json.Nodes.JsonObject services) continue;
                    if (CatalogMarket(entry))
                    {
                        if (!services.ContainsKey("blackmarket"))
                        {
                            services["blackmarket"]="ok";
                            changed=true;
                        }
                        if (services["blackmarket"] is System.Text.Json.Nodes.JsonValue flag && flag.TryGetValue<string>(out var status) && status=="ok"
                            && entry["activity_type"] is System.Text.Json.Nodes.JsonObject tags
                            && !tags.Any(item => item.Value is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) && text=="Smuggler"))
                        {
                            var slot=tags.Count;
                            while(tags.ContainsKey(slot.ToString(System.Globalization.CultureInfo.InvariantCulture)))slot++;
                            tags[slot.ToString(System.Globalization.CultureInfo.InvariantCulture)]="Smuggler";
                            changed=true;
                        }
                        continue;
                    }
                    if (services.Remove("blackmarket"))
                    {
                        changed = true;
                        // The "Smuggler" activity marks an open black market (StarsystemOverlay); it goes with it, the rest renumbered from 0.
                        if (entry["activity_type"] is System.Text.Json.Nodes.JsonObject activity
                            && activity.Any(item => item.Value is System.Text.Json.Nodes.JsonValue tag && tag.TryGetValue<string>(out var name) && name == "Smuggler"))
                        {
                            var kept = activity.Select(item => item.Value?.DeepClone())
                                .Where(item => !(item is System.Text.Json.Nodes.JsonValue tag && tag.TryGetValue<string>(out var name) && name == "Smuggler")).ToArray();
                            activity.Clear();
                            for (var index = 0; index < kept.Length; index++) activity[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = kept[index];
                        }
                    }
                }
            if (polity["laws"] is not System.Text.Json.Nodes.JsonObject laws) continue;
            laws["crimes"] = Crimes(government);
            changed = true;
        }
        return changed ? reply with { Payload = root.ToJsonString(Economy.ConflictZones.Options) } : reply;
    }

    /// <summary>
    /// POLICY (owner 2026-12-10, <see cref="NativeSecurityLevels"/>): the inner starsystem object of an anarchy-controlled system's document, as served to a
    /// 337337 commander, carries the system's 4.5 security level instead of the band rule's 0 (StarsystemProfile.Levels). Applied only where the
    /// shared builder used that rule: population &gt; 0, security 0 and base security 0 (spStateThresholds civilliberty end 0); a captured or pinned
    /// document and a colony already carry a computed level and are left alone. The level is both the served and the base security (no state
    /// modifier: the digest serves the same number, INFERENCE in NativeSecurityLevels), so spStateThresholds move with it: every anchor is base
    /// security S plus a fixed part (S, S+L, S+L+D and their mirrors), min = -1.15 * (S+L+D), max = 1.15 * (S+L), the shared builder's own formulas
    /// (StarsystemProfile.WriteThresholds). epStateThresholds do not depend on security. lastChanged moves one second (never beyond now) so a client
    /// that cached the document with security 0 refetches it. True when the object changed.
    /// </summary>
    internal static bool ProjectSecurity(System.Text.Json.Nodes.JsonObject system, NativeSecurityLevels security, long nowUnixSeconds)
    {
        static double? Number(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is not System.Text.Json.Nodes.JsonValue value) return null;
            try { return value.GetValue<double>(); }
            catch (Exception error) when (error is InvalidOperationException or FormatException) { return null; }
        }
        static double Round(double value) => Math.Round(value, 2) + 0.0;   // as StarsystemProfile: +0.0 turns -0 into 0
        if (Number(system["population"]) is not > 0 || Number(system["security"]) is not 0.0
            || system["address"] is not System.Text.Json.Nodes.JsonValue addressValue || !addressValue.TryGetValue<ulong>(out var address)
            || system["spStateThresholds"] is not System.Text.Json.Nodes.JsonObject thresholds || thresholds["states"] is not System.Text.Json.Nodes.JsonObject states
            || states["civilliberty"] is not System.Text.Json.Nodes.JsonObject liberty || states["civilunrest"] is not System.Text.Json.Nodes.JsonObject unrest
            || states["lockdown"] is not System.Text.Json.Nodes.JsonObject lockdown || Number(liberty["end"]) is not 0.0
            || Number(liberty["trigger"]) is not { } libertyTrigger || Number(lockdown["trigger"]) is not { } lockdownTrigger) return false;
        var level = security.Level(address);
        if (level == 0) return false;
        var (s1, s2) = (libertyTrigger + level, -lockdownTrigger + level);   // S+L and S+L+D at the new base S
        system["security"] = level;
        thresholds["min"] = Round(-1.15 * s2);
        lockdown["trigger"] = Round(-s2); lockdown["end"] = Round(-s1);
        unrest["trigger"] = Round(-s1); unrest["end"] = Round(-level);
        liberty["trigger"] = Round(s1); liberty["end"] = Round(level);
        thresholds["max"] = Round(1.15 * s1);
        if (Number(system["lastChanged"]) is { } last && last + 1 <= nowUnixSeconds) system["lastChanged"] = (long)last + 1;
        return true;
    }

    private const string StarsystemRoute = "/2.0/elite/starsystem";

    /// <summary>
    /// The highest tier a payoff venue clears. CLIENT TEXT (337337 localisation): station_services_localwanted_tier_one_desc / _tier_two_desc "paid off
    /// at the administrative contact", _tier_three_desc "Hand yourself in" (crime2/surrender), _tier_fourfive_desc and ext_panel_bounty_*_longdescription
    /// "Tier 4-5 bounties can be paid off via any station with a Record Cleaner service". RULES section 1: an authority ship's scan offers to pay tiers 1
    /// and 2 on the spot (shipscan=1).
    /// </summary>
    internal const int ContactMaximumTier = 2, ShipScanMaximumTier = 2, RecordCleanerMaximumTier = 5;
    internal static int PayableTier(bool underworld, bool shipScan) => underworld ? RecordCleanerMaximumTier : shipScan ? ShipScanMaximumTier : ContactMaximumTier;

    /// <summary>The government of a Record Cleaner system's controlling faction (RULES section 8: Anarchy is shown as "Criminal"; the 4.5 documents still
    /// carry the code "anarchy", CAPTURE). POLICY (owner 2026-12-10, criminal system = anarchy-controlled): every criminal system has a Record Cleaner,
    /// the same systems that keep a black market (Economy.EconomyTrade.CriminalSystem) and serve marketdata underworld=true. The client's "High/Med
    /// Security criminal systems" condition is not applied by the server. Since 2026-12-10 (POLICY owner) a 337337 commander is served each anarchy's
    /// official 4.5 security level in starsystem and the digest (<see cref="NativeSecurityLevels"/>, <see cref="ProjectSecurity"/>), so the client's own
    /// band check sees real levels; a legacy commander keeps the local values (starsystem 0, digest 20). docs/v2 CRIME2-SHAPES.md.</summary>
    internal const string RecordCleanerGovernment = Anarchy;

    /// <summary>
    /// PROVISIONAL (no numbers in RULES section 3 or any capture): a Pilots' Federation bounty is the crime's PvE law value (faction + Power share)
    /// times this multiplier. RULES: "Assault and piracy PFBs are close to the PvE values"; the murder scaling by combat rank and ship power is not modelled.
    /// </summary>
    internal const ulong PilotsFederationMultiplier = 1;
    internal static ulong PilotsFederationBounty(ulong lawValue) => lawValue * PilotsFederationMultiplier;

    /// <summary>
    /// PROVISIONAL (no source: RULES section 6 says only that the Clean Ship cost scales with notoriety; no capture of crime2/vessel/clean): the cost is
    /// this many credits per notoriety point, rounded up.
    /// </summary>
    internal const ulong CleanCostPerNotoriety = 10_000;
    internal static ulong CleanCost(double notoriety) =>
        notoriety <= 0 || !double.IsFinite(notoriety) ? 0 : (ulong)Math.Ceiling(Math.Min(notoriety, MaximumNotoriety) * CleanCostPerNotoriety);

    /// <summary>The faction and Power parts of a law value (see <see cref="PowerShareFifths"/>). PROVISIONAL: a commit that names no Power (a system
    /// without Power control) books the whole law value on the faction; the capture only shows commits with a Power.</summary>
    internal static (ulong Faction, ulong Power) Split(ulong value, bool withPower)
    {
        if (!withPower) return (value, 0);
        var power = value * PowerShareFifths / 5;
        return (value - power, power);
    }
}
