using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The crime2 web API of client 337337 (docs/v2/CRIME2-SLICE1.md): crime2/config, commander, commit, confirm, payoff, surrender and
/// commander/indanger over <see cref="NativeCrime2Ledger"/>, plus the build gate. Replies follow the official in-world capture
/// full-20261209-205116 (docs/v2/CRIME2-SHAPES.md last section) key for key. Legacy (334925) accounts keep every v1 route and reply; for them only
/// the crime2/* routes are answered here (404, as for any route their client never sends).
/// </summary>
internal static class NativeCrime2Services
{
    internal sealed record Booking(ulong System,string Crime,uint VictimPower)
    {
        internal bool RivalKill(uint pledged)=>Crime=="onFoot_murder"&&VictimPower!=pledged
            &&NativePowerplayAssignments.PowerIds.Contains(VictimPower);
    }
    internal const string Root = "/2.0/elite/crime2/", Config = Root + "config", Commander = Root + "commander", Commit = Root + "commit",
        Confirm = Root + "confirm", Payoff = Root + "payoff", Surrender = Root + "surrender", VesselScan = Root + "vessel/scan", VesselClean = Root + "vessel/clean",
        InDanger = "/2.0/elite/commander/indanger";
    /// <summary>The v1 routes the 337337 client no longer sends (docs/v2/V2-SERVER-ADAPTATION.md section 2); crime/vessel/release stays served.</summary>
    private static readonly HashSet<string> RetiredRoutes = new(StringComparer.Ordinal)
        { NativeCombatServices.Crime, NativeAuxiliaryServices.CrimePay, NativeCombatServices.Handin, NativeAuxiliaryServices.ShipScan };
    private const ulong SystemMask = 0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumToken = 64;

    /// <param name="factions">The served starsystem documents' factions: the jurisdiction faction's government picks its law row.</param>
    /// <param name="justice">Host justice switches: <see cref="JusticeSettings.Crime2PrisonLoan"/> lets a surrender's debt above the credits go to a prison loan.</param>
    internal static NativeDataReply? Handle(AccountState account, string method, string path, IReadOnlyDictionary<string, string> query, byte[] body,
        INativeFactionDirectory factions, Func<long> now, JusticeSettings? justice = null,Func<ulong,ulong,bool>? ownColonySite=null,
        NativeSettlementAlarms? alarms=null)
    {
        var crime2 = NativeCrimeModels.Of(account) == NativeCrimeModel.Crime2;
        if (!path.StartsWith(Root, StringComparison.Ordinal))
        {
            if (!crime2) return null;
            if (RetiredRoutes.Contains(path)) return Unserved(path, "crime2.retired", "A 337337 client sent a v1 crime route it no longer uses; answered 404.");
            return path == InDanger ? Danger(account, method, query, body, now) : null;
        }
        if (!crime2) return Unserved(path, "crime2.legacy", "A legacy (334925) commander asked for a crime2 route; answered 404.");
        NativeProfileData.OwnCommander(account, query);
        switch (path)
        {
            case Config:
                NativeProfileData.Verb(method, "GET"); NativeProfileData.NoBody(body);
                return new(200, NativeCrime2Laws.Config);
            case Commander:
                NativeProfileData.Verb(method, "GET"); NativeProfileData.NoBody(body);
                return NativeDataReply.Json(new JsonObject { ["legalStates"] = Snapshot(account.NativeCrime2) });
            case Commit:
            {
                var time=now();
                var result=CommitCrime(account,method,query,body,factions,time,ownColonySite,alarms);
                if(result.CrimeBooked is {} crime&&account.NativeSave is {} save&&save.Profile.CurrentSystem==crime.System)
                    NativeShadowBroker.Crime(account,save,crime.Crime,null,time);
                return result;
            }
            case Confirm: return ConfirmCrimes(account, method, query, body, now());
            case Payoff: return PayOff(account, method, query, body, factions);
            case Surrender: return SurrenderTo(account, method, query, body, now(), justice);
            case VesselScan: return ScanVessel(account, method, query, body, now());
            case VesselClean: return CleanVessel(account, method, query, body, factions);
            default:
                // Anything else under crime2/: 404, never the retried 501.
                return Unserved(path, "crime2.unserved", "A crime2 route this server does not serve yet was answered 404.");
        }
    }

    private static NativeDataReply Unserved(string path, string code, string message)
    {
        OfflineDiagnostics.Current?.Write("info", "justice", code, message, new Dictionary<string, string?> { ["route"] = path.Length <= 96 ? path : path[..96] });
        throw new NativeDataException(404, "No such crime route on this server.");
    }

    /// <summary>PUT commander/indanger?inDanger=0|1 (CAPTURE: 204, empty body): the flag and its time are stored for a 337337 commander.</summary>
    private static NativeDataReply Danger(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, Func<long> now)
    {
        NativeProfileData.OwnCommander(account, query); NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        var flag = NativeProfileData.Field(query, "inDanger");
        if (flag is not ("0" or "1")) throw new NativeDataException(400, "Invalid native danger flag.");
        var ledger = account.NativeCrime2 ??= new();
        ledger.InDanger = flag == "1"; ledger.InDangerAt = Math.Max(0, now());
        return new(204, "");
    }

    // ------------------------------------------------------------------------------------------------------------------- commit

    /// <summary>
    /// PUT crime2/commit?jurisdictionFactionIds=F[,P]&amp;systemAddress&amp;crime[&amp;victimFactionId][&amp;victimPowerId][&amp;shipScore][&amp;againstAuthority=1].
    /// The crime's law value (<see cref="NativeCrime2Laws.Value"/>) is split between the faction and the Power (<see cref="NativeCrime2Laws.Split"/>)
    /// and added to the system's unconfirmed bounties; a crime against authority, or a station no-fire-zone crime (INFERENCE,
    /// <see cref="NativeCrime2Laws.WitnessedByStation"/>), is confirmed at once (RULES section 2).
    /// </summary>
    private static NativeDataReply CommitCrime(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, INativeFactionDirectory factions,
        long now,Func<ulong,ulong,bool>? ownColonySite,NativeSettlementAlarms? alarms)
    {
        NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        var ids = NativeProfileData.Field(query, "jurisdictionFactionIds").Split(',');
        if (ids.Length is 0 or > 2) throw new NativeDataException(400, "Invalid native jurisdiction list.");
        var faction = Number(ids[0], ulong.MaxValue, "jurisdiction");
        ulong? power = ids.Length == 2 ? Number(ids[1], ulong.MaxValue, "jurisdiction") : null;
        var system = Number(NativeProfileData.Field(query, "systemAddress"), SystemMask, "systemAddress");
        var crime = Token(query, "crime");
        foreach (var optional in (string[])["victimFactionId", "victimPowerId", "victimCmdrId"])
            if (query.TryGetValue(optional, out var value)) _ = Number(value, ulong.MaxValue, optional);
        // A crime against authority, or one the station itself witnesses in its no-fire zone (INFERENCE, NativeCrime2Laws.WitnessedByStation), is
        // confirmed at once (RULES section 2).
        var authority = query.TryGetValue("againstAuthority", out var against) && against == "1" || NativeCrime2Laws.WitnessedByStation(crime);
        var listed = factions.Factions(system);
        var government = listed?.FirstOrDefault(entry => entry.Id == faction)?.Government ?? "";
        var (fine, bounty) = NativeCrime2Laws.Value(crime, government);
        var isBounty = bounty > 0;
        // Unlike v1, crime2 carries no site ID (CAPTURE full-20261213-132738: cmdrId, jurisdictionFactionIds, systemAddress, crime, victimFactionId,
        // againstAuthority, fTime). The site is the scenario's visit: the current one, or one that ended at most EndedVisitMilliseconds ago (the v1 window;
        // OWNER RULE: legal on-foot mission kills at the target settlement are not crimes, also when the kill reaches the server just after the leave).
        // Preserve the usual zero-delta reply and any unrelated pending charges.
        if(crime.StartsWith("onFoot_",StringComparison.Ordinal)&&!query.ContainsKey("victimCmdrId")
            &&account.NativeSave?.Profile.CurrentSystem==system)
        {
            ulong.TryParse(query.GetValueOrDefault("victimFactionId"),out var victim);
            var visits=alarms??NativeSettlementAlarms.Shared;
            var site=visits.JudgingSite(account.NativeUserId);
            if(site!=0)visits.Crime(account.NativeUserId,site);
            var own=site!=0&&NativeCombatServices.AccessCrime(crime)&&ownColonySite?.Invoke(system,site)==true;
            var covered=NativeScanSiteCover.Check(account,system,victim,crime,"bodysite",now).Covered;
            bool Here(NativeMission? mission)=>mission is not null&&(mission.Offer.DestinationSystem&SystemMask)==system;
            if(site==0&&account.NativeMissions?.Active.Count>0
                &&InferredTargetSite(account,system,victim,visits.RecentApproach(account.NativeUserId)) is {} inferred)
            {
                // No visit known yet (the site is learnt only when Generate_Encounters starts): the kill report names the system and the victim
                // faction, and the commander approached the body of exactly one active legal job's settlement whose target is that faction. Only
                // that job's own authority applies (never the broad SiteCover, never an illegal job). The approach counts only for
                // NativeSettlementAlarms.ApproachMilliseconds and only while no visit started or ended since (a kill after leaving, at a concourse or
                // another settlement of the same body, is judged as usual).
                var (rule,job)=NativeMissionServices.SettlementKillAuthority(account,inferred,victim,system,crime,
                    query.ContainsKey("victimPowerId"),authority,id=>listed?.Any(row=>row.Id==id)==true);
                if(rule==NativeSettlementKillAuthority.Legal&&Here(job))
                {
                    covered=true;
                    NativeMissionServices.NoteKillSite(job!,inferred);
                    OfflineDiagnostics.Current?.Write("info","justice","crime2.cover.inferred",
                        "An on-foot crime2 kill before the settlement visit was known was covered by the legal job whose settlement body was approached.",
                        new Dictionary<string,string?>{["crime"]=crime,["missionId"]=job!.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=job.Offer.Family});
                }
            }
            if(site!=0&&account.NativeMissions?.Active.Count>0)
            {
                var (rule,job)=NativeMissionServices.SettlementKillAuthority(account,site,victim,system,crime,
                    query.ContainsKey("victimPowerId"),authority,id=>listed?.Any(row=>row.Id==id)==true);
                if(rule!=NativeSettlementKillAuthority.None&&Here(job))
                {
                    covered=true;
                    NativeMissionServices.NoteKillSite(job!,site);
                    if(rule==NativeSettlementKillAuthority.Illegal)NativeMissionServices.SettlementRaid(account,job!,now);
                }
                else if(crime is not ("onFoot_murder" or "onFoot_assault"))
                {
                    // A mission can cover site work, but cannot excuse violence against unrelated personnel.
                    var cover=NativeMissionServices.SiteCover(account,site);
                    if(cover.Covered&&Here(cover.Mission))
                    {
                        covered=true;
                        if(cover.Illegal)NativeMissionServices.SettlementRaid(account,cover.Mission!,now);
                    }
                }
            }
            // The 4.5 client can still confirm these UCBs on a reinforcement call or scan.
            // The absence of a siren alone is not proof that a crime went undetected.
            if(own||covered)(fine,bounty)=(0,0);
            // OWNER POLICY 2026-12-24: a few accidental bumps from the commander's ship are forgiven (not on foot, not in a deployed vehicle).
            else if(crime==NativeCrime2Laws.DamagingDefences&&account.NativeSave is {OnFoot:null} aboard
                &&NativeSrvCargo.Piloted(aboard) is null)
            {
                var record=account.NativeCrime2??=new();
                if(NativeCrime2Laws.ForgivesShipBump(record,system,now))
                {
                    (fine,bounty)=(0,0);
                    OfflineDiagnostics.Current?.Write("info","justice","crime2.bump.forgiven","Damage to settlement defences from a ship was forgiven.",
                        new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),
                            ["count"]=record.ShipBumps!.Count.ToString(CultureInfo.InvariantCulture)});
                }
            }
        }
        var (factionShare, powerShare) = NativeCrime2Laws.Split(isBounty ? bounty : fine, power is not null);
        // A UCB and its later confirmation are one act. Only a charge actually booked at commit is eligible.
        var booking = factionShare > 0 || powerShare > 0
            ? new Booking(system,crime,uint.TryParse(query.GetValueOrDefault("victimPowerId"),out var target)?target:0)
            : null;
        var ledger = account.NativeCrime2 ??= new();
        var reply = new JsonObject();
        // A crime against another commander (victimCmdrId) is a Pilots' Federation bounty at once (RULES section 3), outside un-policed (uninhabited,
        // no minor faction listed) systems. The faction and Power record below is booked as for any crime.
        // A zero-value crime (every crime under the carrier polity, stolen goods under anarchy; NativeCrime2Laws.Value) books nothing: no empty
        // jurisdiction or UCB entry (they would never be removed and would eat the bounds, after which every commit is 409) and no Pilots' Federation
        // record (whose raise would set the ship's notoriety to the maximum for nothing). The reply keeps its shape (NO CAPTURE of a zero commit):
        // each jurisdiction answers its current total, so the client's pending delta (new - current) is 0.
        var pilotsAmount = NativeCrime2Laws.PilotsFederationBounty(factionShare + powerShare);
        var pilots = query.ContainsKey("victimCmdrId") && listed is { Count: > 0 } && pilotsAmount > 0
            ? PilotsFederationBounty(account, ledger, pilotsAmount, crime, system, now) : null;
        if (authority)
        {
            var factionTotal = factionShare > 0 ? Total(Book(ledger.Factions, faction, isBounty, factionShare, system), isBounty) : Current(ledger.Factions, faction, isBounty);
            ulong powerTotal = power is not { } p ? 0 : powerShare > 0 ? Total(Book(ledger.Powers, p, isBounty, powerShare, system), isBounty) : Current(ledger.Powers, p, isBounty);
            // A crime confirmed at once counts as a confirmation in the 4.5 statistics (as ConfirmSystem).
            if (factionShare > 0) NativeCommanderStatistics.Crime2Confirmed(account, power: false, isBounty ? 0 : factionShare, isBounty ? factionShare : 0, factionTotal);
            if (power is not null && powerShare > 0) NativeCommanderStatistics.Crime2Confirmed(account, power: true, isBounty ? 0 : powerShare, isBounty ? powerShare : 0, powerTotal);
            var slot = RaiseNotoriety(account, ledger, isBounty ? factionShare + powerShare : 0, now);
            reply["faction"] = Entry(null, system, "faction", faction, isBounty, factionTotal);
            if (power is { } pid) reply["power"] = Entry(null, system, "power", pid, isBounty, powerTotal);
            reply["pilotsfed"] = pilots is null ? new JsonArray() : pilots;
            reply["vessels"] = Vessels(ledger);
            Log("crime2.commit.confirmed", crime, system, factionShare, powerShare, slot);
            return NativeDataReply.Json(reply) with { CrimeBooked = booking };
        }
        var bookPower = power is not null && powerShare > 0;
        if (!ledger.Ucb.TryGetValue(system, out var ucb))
        {
            if (factionShare > 0 || bookPower)
            {
                if (ledger.Ucb.Count >= NativeCrime2Ledger.MaximumUcbSystems) throw new NativeDataException(409, "Too many systems hold unconfirmed bounties.");
                ucb = new();
            }
        }
        ulong unconfirmed = 0, unconfirmedPower = 0;
        if (ucb is not null)
        {
            unconfirmed = factionShare > 0 ? Total(Book(ucb.Factions, faction, isBounty, factionShare, null), isBounty) : Current(ucb.Factions, faction, isBounty);
            if (power is { } up) unconfirmedPower = bookPower ? Total(Book(ucb.Powers, up, isBounty, powerShare, null), isBounty) : Current(ucb.Powers, up, isBounty);
            if (factionShare > 0 || bookPower) { ledger.Ucb[system] = ucb; ucb.Crimes = Math.Min(NativeCrime2Ledger.MaximumCounter, ucb.Crimes + 1); }
        }
        reply["faction"] = Entry("ucb", system, "faction", faction, isBounty, unconfirmed);
        if (power is { } pp) reply["power"] = Entry("ucb", system, "power", pp, isBounty, unconfirmedPower);
        // CAPTURE: "pilotsfed":[] and "vessels":[] in every commit reply (PvE). A PF bounty answers {"updatedPenalty":total} and the raised ship
        // (decompile: pilotsfed carries only updatedPenalty; vessels {slot, notoriety}).
        reply["pilotsfed"] = pilots is null ? new JsonArray() : pilots;
        reply["vessels"] = pilots is null ? new JsonArray() : Vessels(ledger);
        Log("crime2.commit", crime, system, factionShare, powerShare, null);
        return NativeDataReply.Json(reply) with { CrimeBooked = booking };
    }

    /// <summary>
    /// The target settlement of the one active legal on-foot job the kill report points at when no visit is known: not server-assigned, its offer names
    /// a settlement (SettlementSite and body), its target faction is <paramref name="victim"/>, its system is <paramref name="system"/>, its family
    /// gives a legal kill authority, and <paramref name="approached"/> (the body approached recently with no visit since,
    /// <see cref="NativeSettlementAlarms.RecentApproach"/>) is that settlement's body. Null when none, or when two jobs name different settlements
    /// (ambiguous). Site-less massacres are not inferred.
    /// </summary>
    private static ulong? InferredTargetSite(AccountState account,ulong system,ulong victim,ulong approached)
    {
        if(victim==0||approached==0||account.NativeMissions is not {} ledger)return null;
        ulong? found=null;
        foreach(var mission in ledger.Active)
        {
            var offer=mission.Offer;
            if(mission.ServerAssigned is not null||offer.SettlementSite==0||offer.SettlementBodyId==0||offer.DestinationFaction!=victim
                ||(offer.DestinationSystem&SystemMask)!=system||NativeOnFootSettlementFamily.BodyAddress(offer)!=approached
                ||NativeMissionFamilies.Find(offer.Family) is not {SettlementKills:NativeSettlementKillAuthority.Legal})continue;
            if(found is {} other&&other!=offer.SettlementSite)return null;
            found=offer.SettlementSite;
        }
        return found;
    }

    /// <summary>Adds an amount to a jurisdiction of <paramref name="map"/> (created when absent; 409 past the bound), listing a confirmed system.</summary>
    private static NativeCrime2Penalty Book(Dictionary<ulong, NativeCrime2Penalty> map, ulong id, bool bounty, ulong amount, ulong? system)
    {
        if (!map.TryGetValue(id, out var entry))
        {
            if (map.Count >= NativeCrime2Ledger.MaximumJurisdictions) throw new NativeDataException(409, "Too many crime jurisdictions are recorded.");
            map[id] = entry = new();
        }
        if (bounty) entry.Bounty = NativeCrime2Ledger.Add(entry.Bounty, amount); else entry.Fine = NativeCrime2Ledger.Add(entry.Fine, amount);
        if (system is { } address && !entry.Systems.Contains(address) && entry.Systems.Count < NativeCrime2Ledger.MaximumSystems) entry.Systems.Add(address);
        return entry;
    }

    private static ulong Total(NativeCrime2Penalty entry, bool bounty) => bounty ? entry.Bounty : entry.Fine;
    /// <summary>The current total of a jurisdiction of <paramref name="map"/> without booking (0 when it holds none).</summary>
    private static ulong Current(Dictionary<ulong, NativeCrime2Penalty> map, ulong id, bool bounty) => map.TryGetValue(id, out var entry) ? Total(entry, bounty) : 0;

    /// <summary>The commit entry E (CAPTURE key order: category, systemAddress, faction|power, type, updatedPenalty); category absent when confirmed.</summary>
    private static JsonObject Entry(string? category, ulong system, string kind, ulong id, bool bounty, ulong total)
    {
        var entry = new JsonObject();
        if (category is not null) entry["category"] = category;
        entry["systemAddress"] = system; entry[kind] = id; entry["type"] = bounty ? "bounty" : "fine"; entry["updatedPenalty"] = total;
        return entry;
    }

    // ------------------------------------------------------------------------------------------------------------------- confirm

    /// <summary>
    /// PUT crime2/confirm?systemAddress&amp;factionId: every unconfirmed amount of the system (all its jurisdictions) becomes confirmed, the system joins
    /// their <c>systems</c>, and the current ship gains notoriety. Reply (CAPTURE): the snapshot at the root plus <c>vessels</c>.
    /// </summary>
    private static NativeDataReply ConfirmCrimes(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, long now)
    {
        NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        var system = Number(NativeProfileData.Field(query, "systemAddress"), SystemMask, "systemAddress");
        _ = Number(NativeProfileData.Field(query, "factionId"), ulong.MaxValue, "factionId");
        var ledger = account.NativeCrime2 ??= new();
        var (moved, slot) = ConfirmSystem(account, ledger, system, now);
        var reply = Snapshot(ledger);
        reply["vessels"] = Vessels(ledger);
        Log("crime2.confirm", "", system, moved, 0, slot);
        return NativeDataReply.Json(reply);
    }

    /// <summary>Moves the unconfirmed amounts of <paramref name="system"/> into the confirmed maps; returns the amount moved and the raised slot.
    /// A confirm that would pass the jurisdiction bound changes nothing (409). <paramref name="raise"/> false (a death): the destroyed ship gains no
    /// notoriety (4.5 client text: ship notoriety is removed on ship destruction; the death route removes what it had).</summary>
    private static (ulong Moved, int? Slot) ConfirmSystem(AccountState account, NativeCrime2Ledger ledger, ulong system, long now, bool raise = true)
    {
        if (!ledger.Ucb.TryGetValue(system, out var ucb)) return (0, null);
        if (ledger.Factions.Keys.Union(ucb.Factions.Keys).Count() > NativeCrime2Ledger.MaximumJurisdictions
            || ledger.Powers.Keys.Union(ucb.Powers.Keys).Count() > NativeCrime2Ledger.MaximumJurisdictions)
            throw new NativeDataException(409, "Too many crime jurisdictions are recorded.");
        ulong moved = 0, movedBounty = 0;
        foreach (var (target, source, power) in new[] { (ledger.Factions, ucb.Factions, false), (ledger.Powers, ucb.Powers, true) })
            foreach (var (id, amount) in source)
            {
                if (amount.Fine > 0) Book(target, id, false, amount.Fine, system);
                if (amount.Bounty > 0) Book(target, id, true, amount.Bounty, system);
                moved = NativeCrime2Ledger.Add(moved, NativeCrime2Ledger.Add(amount.Fine, amount.Bounty));
                movedBounty = NativeCrime2Ledger.Add(movedBounty, amount.Bounty);
                NativeCommanderStatistics.Crime2Confirmed(account, power, amount.Fine, amount.Bounty, target[id].Bounty);
            }
        ledger.Ucb.Remove(system);
        return (moved, raise ? RaiseNotoriety(account, ledger, movedBounty, now) : null);
    }

    /// <summary>INFERENCE (4.5 patch notes: "ship notoriety proportional to bounty"): only the confirmed BOUNTY part counts, a confirmed fine raises
    /// no notoriety (callers pass the bounty part only). The current ship (the save's current vessel id) gains notoriety for <paramref name="confirmed"/> credits (<see cref="NativeCrime2Laws.RaisedNotoriety"/>),
    /// on top of its value decayed to <paramref name="now"/> (<see cref="NativeCrime2Laws.DecayedNotoriety"/>); the decay clock restarts.</summary>
    private static int? RaiseNotoriety(AccountState account, NativeCrime2Ledger ledger, ulong confirmed, long now)
    {
        if (confirmed == 0 || account.NativeSave?.Snapshot.CurrentVesselId is not { } vessel || vessel > int.MaxValue) return null;
        var slot = (int)vessel;
        if (!ledger.ShipNotoriety.ContainsKey(slot) && ledger.ShipNotoriety.Count >= NativeCrime2Ledger.MaximumShips) return null;
        var current = ledger.ShipNotoriety.GetValueOrDefault(slot);
        if (current > 0 && ledger.NotorietyAt.TryGetValue(slot, out var at)) current = NativeCrime2Laws.DecayedNotoriety(current, now - at);
        ledger.ShipNotoriety[slot] = NativeCrime2Laws.RaisedNotoriety(current, confirmed);
        ledger.NotorietyAt[slot] = Math.Max(0, now);
        return slot;
    }

    /// <summary>CAPTURE: <c>[{"slot":13,"notoriety":3}]</c>, every ship with notoriety above 0, in slot order.</summary>
    private static JsonArray Vessels(NativeCrime2Ledger ledger) =>
        new(ledger.ShipNotoriety.Where(ship => ship.Value > 0).OrderBy(ship => ship.Key)
            .Select(ship => (JsonNode)new JsonObject { ["slot"] = ship.Key, ["notoriety"] = ship.Value }).ToArray());

    // ------------------------------------------------------------------------------------------------------------------- payoff

    /// <summary>
    /// PUT crime2/payoff?globalClear&amp;shipscan&amp;marketId&amp;underworld&amp;targetFactionId|pfb=1&amp;crimeTier. The target jurisdiction (a faction or
    /// a Power id; pfb=1: the Pilots' Federation) is paid in full when its tier is at most crimeTier; without a target every such jurisdiction is
    /// (the global form). The credits go through the save (wallet row crime2.payoff); a total the commander cannot pay is refused with 400 and
    /// changes nothing. Reply (CAPTURE): {"legalStates":snapshot,"credits":balance after,"debt":debt}.
    /// </summary>
    private static NativeDataReply PayOff(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, INativeFactionDirectory directory)
    {
        NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        if (account.NativeSave is null) throw new NativeDataException(409, "Native save is not initialized.");
        NativeCombatServices.RequireAlive(account);
        foreach (var flag in (string[])["globalClear", "shipscan", "underworld", "pfb"])
            if (query.TryGetValue(flag, out var value) && value is not ("0" or "1")) throw new NativeDataException(400, "Invalid native payoff flag: " + flag);
        // marketId: a market, 0 (a payment to an authority ship, shipscan=1) or the client's literal Invalid (CRIME2-SHAPES.md crime2/payoff).
        if (query.TryGetValue("marketId", out var market) && market != "Invalid") _ = Number(market, ulong.MaxValue, "marketId", zero: true);
        var tier = (int)Number(NativeProfileData.Field(query, "crimeTier"), 255, "crimeTier", zero: true);
        ulong? target = query.TryGetValue("targetFactionId", out var named) ? Number(named, ulong.MaxValue, "targetFactionId") : null;
        var pilots = query.GetValueOrDefault("pfb") == "1";
        var global = target is null && !pilots;
        // The venue caps the tiers it can clear (NativeCrime2Laws.PayableTier): an authority ship or an Administrative Contact tier 2, a Record Cleaner
        // (underworld=1) tier 5 and the Pilots' Federation bounty. A Record Cleaner exists only in a criminal system (IsRecordCleanerSystem).
        var underworld = query.GetValueOrDefault("underworld") == "1";
        var shipScan = query.GetValueOrDefault("shipscan") == "1";
        if (underworld && !IsRecordCleanerSystem(account, directory))
            throw new NativeDataException(400, "No Record Cleaner serves this system.");
        if (pilots && !underworld) throw new NativeDataException(400, "The Pilots' Federation bounty is paid only at a Record Cleaner.");
        tier = Math.Min(tier, NativeCrime2Laws.PayableTier(underworld, shipScan));
        var ledger = account.NativeCrime2 ??= new();
        bool Payable(NativeCrime2Penalty entry) => NativeCrime2Laws.Tier(entry.Fine, entry.Bounty) <= tier;
        var factions = ledger.Factions.Where(entry => (global || entry.Key == target) && Payable(entry.Value)).Select(entry => entry.Key).ToArray();
        var powers = ledger.Powers.Where(entry => (global || entry.Key == target) && Payable(entry.Value)).Select(entry => entry.Key).ToArray();
        var federation = underworld && (global || pilots) && ledger.PilotsFed > 0;
        var total = factions.Select(id => ledger.Factions[id]).Concat(powers.Select(id => ledger.Powers[id]))
            .Aggregate(federation ? ledger.PilotsFed : 0UL, (sum, entry) => NativeCrime2Ledger.Add(sum, NativeCrime2Ledger.Add(entry.Fine, entry.Bounty)));
        var save = NativeStationModel.Current(account);
        if (total > 0)
        {
            if (save.Snapshot.Credits < 0 || (ulong)save.Snapshot.Credits < total) throw new NativeDataException(400, "Insufficient credits to pay the crime record.");
            save = save with { Snapshot = save.Snapshot with { Credits = save.Snapshot.Credits - (long)total } };
            NativeStationModel.Commit(account, save);
            foreach (var id in factions) ledger.Factions.Remove(id);
            foreach (var id in powers) ledger.Powers.Remove(id);
            if (federation) ledger.PilotsFed = 0;
            NativeCommanderStatistics.Crime2Payoff(account, underworld ? "underworld" : shipScan ? "shipscan" : "contact", total);
            // As v1 crime/pay (NativeCombatServices.ClearCrimeRows): a pending surrender ends once nothing is left to settle.
            if (HandinDebt(ledger) == 0) account.NativeCombat.Handin = null;
        }
        Log("crime2.payoff", global ? "global" : pilots ? "pfb" : "target", 0, total, 0, null);
        return NativeDataReply.Json(new JsonObject { ["legalStates"] = Snapshot(ledger), ["credits"] = save.Snapshot.Credits, ["debt"] = save.Profile.Debt });
    }

    // ------------------------------------------------------------------------------------------------------------------- Pilots' Federation, Record Cleaner

    /// <summary>
    /// Books <paramref name="amount"/> on the Pilots' Federation bounty (confirmed at once, RULES section 3) and pushes the current ship to the top
    /// notoriety level (RULES section 3: "A PFB pushes the ship to the top notoriety level"). Returns the commit reply's pilotsfed entry
    /// {"updatedPenalty": new total}.
    /// </summary>
    private static JsonObject PilotsFederationBounty(AccountState account, NativeCrime2Ledger ledger, ulong amount, string crime, ulong system, long now)
    {
        ledger.PilotsFed = NativeCrime2Ledger.Add(ledger.PilotsFed, amount);
        NativeCommanderStatistics.PilotsFederationBounty(account, amount, ledger.PilotsFed);
        if (account.NativeSave?.Snapshot.CurrentVesselId is { } vessel && vessel <= int.MaxValue
            && (ledger.ShipNotoriety.ContainsKey((int)vessel) || ledger.ShipNotoriety.Count < NativeCrime2Ledger.MaximumShips))
        {
            ledger.ShipNotoriety[(int)vessel] = NativeCrime2Laws.MaximumNotoriety;
            ledger.NotorietyAt[(int)vessel] = Math.Max(0, now);
        }
        Log("crime2.commit.pfb", crime, system, amount, 0, null);
        return new JsonObject { ["updatedPenalty"] = ledger.PilotsFed };
    }

    /// <summary>
    /// Whether the commander's current system has a Record Cleaner (RULES section 5; client text station_services_localwanted_tier_fourfive_desc:
    /// "Record cleaners in High/Med Security criminal systems"): its controlling faction is criminal (government anarchy, shown "Criminal" by 4.5).
    /// PROVISIONAL: the pack does not tell a criminal system's security band (every anarchy system reads "Anarchy"), so the Medium/High condition
    /// is not checked; see <see cref="NativeCrime2Laws.RecordCleanerGovernment"/>.
    /// </summary>
    internal static bool IsRecordCleanerSystem(AccountState account, INativeFactionDirectory directory) =>
        account.NativeSave?.Profile.CurrentSystem is { } system && system != 0
        && directory.Factions(system)?.FirstOrDefault(entry => entry.Controller)?.Government == NativeCrime2Laws.RecordCleanerGovernment;

    // ------------------------------------------------------------------------------------------------------------------- vessel scan and clean

    /// <summary>
    /// PUT crime2/vessel/scan?factionId&amp;locationType&amp;locationId&amp;slotId (decompile 0x34a7930; the in-world capture shows method code 3 = PUT): an
    /// authority scan of the commander's ship. RULES section 2: a scan by an authority ship confirms the unconfirmed bounties, so the current system's
    /// UCBs are confirmed here exactly as crime2/confirm does (idempotent: a later confirm finds nothing left). Reply (decompile 0x37ed8a0/0x37f54d0):
    /// {"legalStates":{"faction":E,"power":E,"pilotsfed":{updatedPenalty}|[],"vessels":[...]},"penaltyType","amountPenalized"}; E is the confirmed
    /// entry of the scanning faction (and of the Power holding a record in this system) with its total; penaltyType/amountPenalized name what this
    /// scan confirmed for the scanning faction and are omitted when it confirmed nothing (the client then shows no notice).
    /// </summary>
    private static NativeDataReply ScanVessel(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, long now)
    {
        NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        var faction = Number(NativeProfileData.Field(query, "factionId"), ulong.MaxValue, "factionId");
        _ = Token(query, "locationType");
        if (query.TryGetValue("locationId", out var location) && location != "Invalid") _ = Number(location, ulong.MaxValue, "locationId", zero: true);
        _ = SlotOf(query, "slotId");
        var ledger = account.NativeCrime2 ??= new();
        var system = account.NativeSave?.Profile.CurrentSystem ?? 0;
        var scanned = ledger.Ucb.TryGetValue(system, out var ucb) && ucb.Factions.TryGetValue(faction, out var pending)
            ? (Fine: pending.Fine, Bounty: pending.Bounty) : (Fine: 0UL, Bounty: 0UL);
        var (moved, slot) = system == 0 ? (0UL, (int?)null) : ConfirmSystem(account, ledger, system, now);
        var legal = new JsonObject();
        if (ledger.Factions.TryGetValue(faction, out var record))
            legal["faction"] = Entry(null, system, "faction", faction, record.Bounty > 0, record.Bounty > 0 ? record.Bounty : record.Fine);
        if (ledger.Powers.FirstOrDefault(entry => entry.Value.Systems.Contains(system)) is { Value: not null } power)
            legal["power"] = Entry(null, system, "power", power.Key, power.Value.Bounty > 0, power.Value.Bounty > 0 ? power.Value.Bounty : power.Value.Fine);
        legal["pilotsfed"] = ledger.PilotsFed > 0 ? new JsonObject { ["updatedPenalty"] = ledger.PilotsFed } : new JsonArray();
        legal["vessels"] = Vessels(ledger);
        var reply = new JsonObject { ["legalStates"] = legal };
        if (scanned.Fine + scanned.Bounty > 0)
        {
            reply["penaltyType"] = scanned.Bounty > 0 ? "bounty" : "fine";
            reply["amountPenalized"] = scanned.Bounty > 0 ? scanned.Bounty : scanned.Fine;
        }
        Log("crime2.scan", "", system, moved, 0, slot);
        return NativeDataReply.Json(reply);
    }

    /// <summary>
    /// crime2/vessel/clean?slot&amp;marketId (decompile 0x3478e40): GET is the quote {"cost","notoriety"} (reader 0x1e3ff80), PUT (method code 3) cleans the
    /// ship's notoriety for that cost (RULES section 6: cleared at a Record Cleaner at a cost that scales with notoriety). The cost is
    /// <see cref="NativeCrime2Laws.CleanCost"/>. The clean is refused (400, no change) outside a Record Cleaner system, for a ship without notoriety or
    /// a commander who cannot pay. Reply (PROVISIONAL: the perform root's keys are not known, the client passes -cost itself): {"cost","notoriety":0}.
    /// </summary>
    private static NativeDataReply CleanVessel(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, INativeFactionDirectory directory)
    {
        NativeProfileData.NoBody(body);
        if (method is not ("GET" or "PUT")) throw new NativeDataException(405, "Native method is not allowed.");
        if (query.TryGetValue("marketId", out var market) && market != "Invalid") _ = Number(market, ulong.MaxValue, "marketId", zero: true);
        var save = account.NativeSave ?? throw new NativeDataException(409, "Native save is not initialized.");
        var slot = SlotOf(query, "slot") ?? (save.Snapshot.CurrentVesselId <= int.MaxValue ? (int)save.Snapshot.CurrentVesselId : -1);
        if (!save.Snapshot.Vessels.Any(vessel => vessel.Id == (uint)slot)) throw new NativeDataException(404, "No owned ship in that slot.");
        var ledger = account.NativeCrime2 ??= new();
        var notoriety = ledger.ShipNotoriety.GetValueOrDefault(slot);
        var cost = NativeCrime2Laws.CleanCost(notoriety);
        if (method == "GET") return NativeDataReply.Json(new JsonObject { ["cost"] = cost, ["notoriety"] = notoriety });
        NativeCombatServices.RequireAlive(account);
        if (!IsRecordCleanerSystem(account, directory)) throw new NativeDataException(400, "No Record Cleaner serves this system.");
        if (notoriety <= 0) throw new NativeDataException(400, "The ship has no notoriety to clean.");
        var current = NativeStationModel.Current(account);
        if (current.Snapshot.Credits < 0 || (ulong)current.Snapshot.Credits < cost) throw new NativeDataException(400, "Insufficient credits to clean the ship.");
        NativeStationModel.Commit(account, current with { Snapshot = current.Snapshot with { Credits = current.Snapshot.Credits - (long)cost } });
        ledger.ShipNotoriety.Remove(slot); ledger.NotorietyAt.Remove(slot);
        Log("crime2.clean", "", save.Profile.CurrentSystem, cost, 0, slot);
        return NativeDataReply.Json(new JsonObject { ["cost"] = cost, ["notoriety"] = 0 });
    }

    /// <summary>A ship slot: a non-negative int, or the client's literal Invalid / absent (null: the current ship).</summary>
    private static int? SlotOf(IReadOnlyDictionary<string, string> query, string field)
    {
        if (!query.TryGetValue(field, out var text) || text == "Invalid") return null;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var slot) ? slot : throw new NativeDataException(400, "Invalid native field: " + field);
    }

    // ------------------------------------------------------------------------------------------------------------------- surrender (detention)

    /// <summary>
    /// PUT crime2/surrender?marketId=&lt;u64|Invalid&gt;&amp;shipScan=0&amp;powerId, or marketId=0&amp;shipScan=1 to an authority ship (decompile 0x34830f0; the body is
    /// not read). RULES section 10 and client text (station_services_authority_surrender_info: "Once you have paid the bounty you will be transported to
    /// the nearest Detention Facility"): the v1 detention path. The current system's UCBs are confirmed (the surrender is the confirmation), and a
    /// pending surrender (<see cref="NativeCombatLedger.Handin"/>) is recorded; the resurrect route then offers "handin" and settles the whole crime2
    /// debt, the Pilots' Federation bounty included (RULES section 3: paid on leaving jail), keeping the active ship (no rebuy). At a contact the ship
    /// must be docked at that market; to an authority ship (marketId 0) the detention berth is the first rebuy berth. Refused (409, no change) without a
    /// record. A debt above the credits is no refusal (4.5 has none): POLICY (owner decision 2026-12-10 for the prison, reused here) the prison loan
    /// covers the shortfall (<see cref="SurrenderLoan"/>), disbursed only by the resurrect PUT that settles the detention. Still refused (409, no change)
    /// when no prison loan can cover it (switch <see cref="JusticeSettings.Crime2PrisonLoan"/> off, a bank loan already running, more than 10,000,000 short).
    /// LIVE-TEST: no capture shows that 337337 calls resurrect after crime2/surrender, as 334925 did after crime/handin.
    /// </summary>
    private static NativeDataReply SurrenderTo(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, long now, JusticeSettings? justice)
    {
        NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body);
        var shipScan = NativeProfileData.Field(query, "shipScan");
        if (shipScan is not ("0" or "1")) throw new NativeDataException(400, "Invalid native surrender flag.");
        var marketText = NativeProfileData.Field(query, "marketId");
        var market = marketText == "Invalid" ? 0 : Number(marketText, ulong.MaxValue, "marketId", zero: true);
        if (query.TryGetValue("powerId", out var power)) _ = Number(power, ulong.MaxValue, "powerId", zero: true);
        var save = account.NativeSave ?? throw new NativeDataException(409, "Native save is not initialized.");
        NativeCombatServices.RequireAlive(account);
        if (shipScan == "0" && (market == 0 || NativeStationModel.DockedMarket(save) != market))
            throw new NativeDataException(409, "The commander is not docked at that market.");
        var ledger = account.NativeCrime2 ??= new();
        if (save.Profile.CurrentSystem is var system && system != 0) _ = ConfirmSystem(account, ledger, system, now);
        var debt = HandinDebt(ledger);
        if (debt == 0) throw new NativeDataException(409, "The commander has no recorded bounty to hand in.");
        // The 409 below is thrown inside the dispatch transaction, so the confirm above is rolled back with it (tested).
        var (loan, refused) = SurrenderLoan(account, justice, save.Snapshot.Credits, debt);
        if (refused is not null)
        {
            OfflineDiagnostics.Current?.Write("info", "justice", "crime2.surrender.refused", "A crime2 surrender was refused: the debt is above the credits and no prison loan covers it.",
                new Dictionary<string, string?> { ["reason"] = refused, ["debt"] = debt.ToString(CultureInfo.InvariantCulture) });
            throw new NativeDataException(409, "Insufficient credits to settle the criminal debt.");
        }
        account.NativeCombat.Handin = new() { MarketId = shipScan == "1" ? 0 : market, VesselId = save.Snapshot.CurrentVesselId };
        OfflineDiagnostics.Current?.Write("info", "justice", "crime2.surrender", "A crime2 surrender is pending; the detention settles the crime debt.",
            new Dictionary<string, string?> { ["marketId"] = Bounded(query, "marketId"), ["shipScan"] = shipScan, ["debt"] = debt.ToString(CultureInfo.InvariantCulture),
                ["loan"] = loan.ToString(CultureInfo.InvariantCulture) });
        return NativeDataReply.Json(new JsonObject());
    }

    /// <summary>
    /// The prison loan a surrender's detention needs (RULES section 10, POLICY owner decision 2026-12-10, the same rules as the prison after a death):
    /// none when the credits cover <paramref name="debt"/>; else <see cref="NativeBankLoans.PrisonLoanFor"/> (the shortfall rounded up to 500,000, at
    /// most 10,000,000, one loan at a time). POLICY: gated by <see cref="JusticeSettings.Crime2PrisonLoan"/> only (a surrender is not a death, so
    /// <see cref="JusticeSettings.Crime2Prison"/> does not apply). Pure: crime2/surrender and the resurrect GET/PUT ask it on the same state.
    /// </summary>
    internal static (long Loan, string? WhyNot) SurrenderLoan(AccountState account, JusticeSettings? justice, long credits, ulong debt)
    {
        var owed = (long)Math.Min((ulong)NativeStationModel.MaximumCredits, debt);
        // Negative credits widen the shortfall (as the death prison's rebuy + debt - credits); saturating.
        var shortfall = (long)Math.Min(long.MaxValue, (decimal)owed - credits);
        if (shortfall <= 0) return (0, null);
        if (justice is { Crime2PrisonLoan: false }) return (0, "loan-off");
        return NativeBankLoans.PrisonLoanFor(account, shortfall);
    }

    /// <summary>The whole crime2 debt a detention settles: every confirmed fine and bounty plus the Pilots' Federation bounty (UCBs excluded).</summary>
    internal static ulong HandinDebt(NativeCrime2Ledger? ledger) => ledger is null ? 0
        : ledger.Factions.Values.Concat(ledger.Powers.Values).Aggregate(ledger.PilotsFed, (sum, entry) => NativeCrime2Ledger.Add(sum, NativeCrime2Ledger.Add(entry.Fine, entry.Bounty)));

    /// <summary>The jurisdiction a detention names (criminalFaction / deathReport jurisdiction): the minor faction with the largest record, else the
    /// Power, else 0 (only the Pilots' Federation bounty).</summary>
    internal static ulong HandinJurisdiction(NativeCrime2Ledger ledger) =>
        ledger.Factions.Concat(ledger.Powers).OrderByDescending(entry => NativeCrime2Ledger.Add(entry.Value.Fine, entry.Value.Bounty)).Select(entry => entry.Key).FirstOrDefault();

    /// <summary>A completed detention: the crime2 record is cleared (confirmed, unconfirmed and the Pilots' Federation bounty); notoriety stays on the ship.</summary>
    internal static void SettleHandin(NativeCrime2Ledger ledger)
    {
        ledger.Factions.Clear(); ledger.Powers.Clear(); ledger.Ucb.Clear(); ledger.PilotsFed = 0;
        Log("crime2.detention", "", 0, 0, 0, null);
    }

    // ------------------------------------------------------------------------------------------------------------------- snapshot and hooks

    /// <summary>
    /// The legalStates snapshot (CAPTURE key order: faction, power, ucb, pilotsfed, trustworthiness). A zero fine or bounty is omitted, systems are
    /// {"addr":addr}, empty maps are {}; ucb is {"system":{"jurisdiction":{fine?,bounty?}}} (decompile form, faction and Power ids side by side);
    /// pilotsfed is {} while 0, else {"value":n} (decompile).
    /// </summary>
    internal static JsonObject Snapshot(NativeCrime2Ledger? ledger)
    {
        ledger ??= new();
        static JsonObject Amounts(NativeCrime2Penalty entry, bool systems)
        {
            var node = new JsonObject();
            if (entry.Fine > 0) node["fine"] = entry.Fine;
            if (entry.Bounty > 0) node["bounty"] = entry.Bounty;
            if (systems)
            {
                var list = new JsonObject();
                foreach (var system in entry.Systems) list[Key(system)] = system;
                node["systems"] = list;
            }
            return node;
        }
        static JsonObject Map(Dictionary<ulong, NativeCrime2Penalty> map)
        {
            var node = new JsonObject();
            foreach (var (id, entry) in map) node[Key(id)] = Amounts(entry, systems: true);
            return node;
        }
        var ucb = new JsonObject();
        foreach (var (system, entries) in ledger.Ucb)
        {
            var node = new JsonObject();
            foreach (var (id, entry) in entries.Factions.Concat(entries.Powers)) node[Key(id)] = Amounts(entry, systems: false);
            ucb[Key(system)] = node;
        }
        return new JsonObject
        {
            ["faction"] = Map(ledger.Factions), ["power"] = Map(ledger.Powers), ["ucb"] = ucb,
            ["pilotsfed"] = ledger.PilotsFed > 0 ? new JsonObject { ["value"] = ledger.PilotsFed } : new JsonObject(),
            ["trustworthiness"] = new JsonObject { ["interactions"] = ledger.Trust.Interactions, ["trustworthyInteractions"] = ledger.Trust.TrustworthyInteractions }
        };
    }

    /// <summary>The telemetry route (POST /2.0/elite/event; CAPTURE: the official server answers every event <see cref="EventLogged"/>, both builds).</summary>
    internal const string EventRoute = "/2.0/elite/event", EventLogged = "{\"logged\":\"ok\"}";
    /// <summary>
    /// CAPTURE (full-20261209-205116, RPC0 in at 19:08:32.475 and 19:12:05.668, 25 wire bytes = 4-byte length + this text): the server's push after it
    /// dropped the commander's unconfirmed bounties. No XML declaration (unlike the legacy RPC0 justice texts, <see cref="NativeJusticeClear"/>); the
    /// client registers <c>ucbClear</c> next to <c>notoriety</c> and <c>crimeUpdate</c> (337337 exe, 0x3810d30).
    /// </summary>
    internal const string UcbClear = "<ucbClear></ucbClear>";

    /// <summary>
    /// The 4.5 ship notoriety push. CAPTURE (19:23:13.100): <c>&lt;notoriety&gt;&lt;ships&gt;&lt;item&gt;&lt;id&gt;13&lt;/id&gt;&lt;notoriety&gt;1.96&lt;/notoriety&gt;&lt;/item&gt;&lt;/ships&gt;&lt;/notoriety&gt;</c>
    /// (no declaration; reader 0x381e842 walks <c>ships</c>). Values with at most two decimals as captured (INFERENCE: an integer prints without
    /// decimals, a ship decayed to 0 is sent as 0).
    /// </summary>
    internal static string NotorietyPush(IEnumerable<(int Slot, double Value)> ships)
    {
        var text = new System.Text.StringBuilder("<notoriety><ships>");
        foreach (var (slot, value) in ships)
            text.Append("<item><id>").Append(slot.ToString(CultureInfo.InvariantCulture)).Append("</id><notoriety>")
                .Append(Math.Round(Math.Max(0, value), 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture)).Append("</notoriety></item>");
        return text.Append("</ships></notoriety>").ToString();
    }

    /// <summary>
    /// After every dispatch of a 337337 commander (inside its transaction; legacy: nothing, no text). Returns the RPC0 texts to push once the
    /// transaction is durable (<see cref="NativeServerAdminMessages"/>).
    /// <list type="bullet">
    /// <item>UCB expiry (spec "UCB expiry"): a committed login drops every UCB; a committed death confirms every UCB (RULES section 2: ship destruction
    /// confirms) without raising notoriety (the destroyed ship's is removed by the death route); a change of the current system (hyperspace, a carrier or
    /// taxi ride) drops the UCBs of every other system (CAPTURE: a new system starts a new count).</item>
    /// <item>Leaving the scene (CAPTURE 19:08:30/19:12:03): the <c>to=supercruise</c> telemetry drops every UCB and pushes <see cref="UcbClear"/>; see
    /// <see cref="Telemetry"/>.</item>
    /// <item>Ship notoriety decay (<see cref="NativeCrime2Laws.DecayedNotoriety"/>): every ship whose value is a decay period old is decayed and pushed
    /// (<see cref="NotorietyPush"/>).</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> Observe(AccountState account, string method, string path, IReadOnlyDictionary<string, string> query, byte[] body,
        int status, ulong? systemBefore, long now)
    {
        if (NativeCrimeModels.Of(account) != NativeCrimeModel.Crime2) return [];
        var texts = new List<string>();
        if (status is >= 200 and < 300)
        {
            if (method == "POST" && path == EventRoute) Telemetry(account, body, texts);
            else if (account.NativeCrime2 is { Ucb.Count: > 0 } ledger) Expire(account, ledger, method, path, systemBefore, now, texts);
        }
        if (account.NativeCrime2 is { } decaying) Decay(decaying, now, texts);
        return texts;
    }

    private static void Expire(AccountState account, NativeCrime2Ledger ledger, string method, string path, ulong? systemBefore, long now, List<string> texts)
    {
        if (method == "PUT" && path == "/2.0/elite/commander/login")
        {
            // INFERENCE: the 4.5 Crime statistics count a login drop as a cleared UCB too (the capture shows only the supercruise clear). No push: the
            // client starts its session without UCBs.
            DropUcbs(account, ledger, ledger.Ucb.Keys.ToArray());
            OfflineDiagnostics.Current?.Write("info", "justice", "crime2.ucb.login", "A login dropped the unconfirmed bounties.");
            return;
        }
        if (method == "PUT" && path == NativeCombatServices.Death)
        {
            foreach (var system in ledger.Ucb.Keys.ToArray())
                try
                {
                    var (moved, _) = ConfirmSystem(account, ledger, system, now, raise: false);
                    Log("crime2.confirm.death", "", system, moved, 0, null);
                }
                catch (NativeDataException)
                {
                    // Past the jurisdiction bound: the UCB is dropped instead (logged), so a death never fails on the crime ledger.
                    ledger.Ucb.Remove(system);
                    OfflineDiagnostics.Current?.Write("warning", "justice", "crime2.confirm.bound", "A death could not confirm a UCB past the jurisdiction bound; it was dropped.");
                }
            return;
        }
        var current = account.NativeSave?.Profile.CurrentSystem;
        if (current is null || current == systemBefore) return;
        var left = ledger.Ucb.Keys.Where(system => system != current).ToArray();
        DropUcbs(account, ledger, left);
        if (left.Length == 0) return;
        // POLICY: the client is told as after a supercruise clear (the official server had already cleared at supercruise entry before every captured
        // jump, so a jump never had anything left to clear there), so a direct jump from the scene cannot leave the client holding a UCB the server dropped.
        texts.Add(UcbClear);
        OfflineDiagnostics.Current?.Write("info", "justice", "crime2.ucb.left", "Leaving a system dropped its unconfirmed bounties.",
            new Dictionary<string, string?> { ["systems"] = left.Length.ToString(CultureInfo.InvariantCulture) });
    }

    /// <summary>Drops the UCBs of <paramref name="systems"/>, counting them in the 4.5 statistics (Total_Cleared_Unclaimed_*). Returns whether any was held.</summary>
    private static bool DropUcbs(AccountState account, NativeCrime2Ledger ledger, IEnumerable<ulong> systems)
    {
        var dropped = false;
        foreach (var system in systems)
        {
            if (!ledger.Ucb.Remove(system, out var ucb)) continue;
            dropped = true;
            var bounty = ucb.Factions.Values.Concat(ucb.Powers.Values).Aggregate(0UL, (sum, entry) => NativeCrime2Ledger.Add(sum, entry.Bounty));
            NativeCommanderStatistics.UcbCleared(account, bounty, ucb.Crimes);
        }
        return dropped;
    }

    /// <summary>
    /// The client telemetry a 337337 commander's server acts on (CAPTURE full-20261209-205116; form bodies, keyed on their fields, never failing the route):
    /// <list type="bullet">
    /// <item>Supercruise entry (event 187789502, <c>system=S&amp;body=B&amp;to=supercruise&amp;...</c>; <c>from=supercruise</c> is the drop and changes
    /// nothing): every UCB is dropped and <see cref="UcbClear"/> pushed when one was held (CAPTURE: the push came 60 ms after that telemetry's reply,
    /// both times; at 19:19:06 nothing was held and nothing was pushed). Every UCB, not only the named system's: the push names none, so the client
    /// clears all (and only one system can hold UCBs: a system change drops the others). The scene is the normal-space instance: the 19:17:49 commit
    /// in the same system started a new count.</item>
    /// <item>A cargo demand (event 3689210923, <c>pirateCmdrID&amp;targetIsNPC&amp;targetSurrendered&amp;isUntrustworthyInteraction&amp;...&amp;demandWasIssued</c>):
    /// Piracy_Demands_Total counts the demands the target surrendered to (CAPTURE: 1 after four demands, one surrendered); Piracy_Demands_Trustworthy
    /// those also not untrustworthy (INFERENCE: the captured one was untrustworthy and the counter stayed 0). GAP: a client retry (fdev-retry) of the
    /// same event would count twice; the event carries no id.</item>
    /// </list>
    /// </summary>
    private static void Telemetry(AccountState account, byte[] body, List<string> texts)
    {
        if (Form(body) is not { } form) return;
        if (form.TryGetValue("to", out var to) && to == "supercruise")
        {
            if (form.TryGetValue("system", out var named) && !ulong.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return;
            if (account.NativeCrime2 is { Ucb.Count: > 0 } ledger && DropUcbs(account, ledger, ledger.Ucb.Keys.ToArray()))
            {
                texts.Add(UcbClear);
                OfflineDiagnostics.Current?.Write("info", "justice", "crime2.ucb.supercruise", "Entering supercruise dropped the unconfirmed bounties.");
            }
            return;
        }
        if (form.GetValueOrDefault("demandWasIssued") == "true" && form.GetValueOrDefault("targetSurrendered") == "true"
            && (!form.TryGetValue("pirateCmdrID", out var pirate) || pirate == account.NativeUserId.ToString(CultureInfo.InvariantCulture)))
            NativeCommanderStatistics.PiracyDemand(account, trustworthy: form.GetValueOrDefault("isUntrustworthyInteraction") == "false");
    }

    /// <summary>A small form body as fields (no decoding: the captured values are plain tokens); null when it is not one (never throws).</summary>
    private static Dictionary<string, string>? Form(byte[] body)
    {
        if (body.Length is 0 or > 4096) return null;
        string text;
        try { text = new System.Text.UTF8Encoding(false, true).GetString(body); }
        catch (System.Text.DecoderFallbackException) { return null; }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in text.Split('&'))
        {
            if (pair.Length == 0) continue;
            var at = pair.IndexOf('=');
            if (at <= 0 || !fields.TryAdd(pair[..at], pair[(at + 1)..])) return null;
        }
        return fields;
    }

    /// <summary>
    /// The decay step: every ship whose notoriety value is at least <see cref="NativeCrime2Laws.NotorietyDecayPeriodSeconds"/> old is decayed to
    /// <paramref name="now"/> and pushed in one <see cref="NotorietyPush"/>; a ship decayed to 0 is removed. A value without a time (older state) starts its
    /// clock now. Times of ships without notoriety (destroyed, cleaned, handed in) are dropped.
    /// </summary>
    private static void Decay(NativeCrime2Ledger ledger, long now, List<string> texts)
    {
        foreach (var slot in ledger.NotorietyAt.Keys.Where(slot => !ledger.ShipNotoriety.ContainsKey(slot)).ToArray()) ledger.NotorietyAt.Remove(slot);
        if (ledger.ShipNotoriety.Count == 0 || now <= 0) return;
        List<(int, double)>? changed = null;
        foreach (var (slot, value) in ledger.ShipNotoriety.OrderBy(ship => ship.Key).ToArray())
        {
            if (!ledger.NotorietyAt.TryGetValue(slot, out var at)) { ledger.NotorietyAt[slot] = now; continue; }
            if (now - at < NativeCrime2Laws.NotorietyDecayPeriodSeconds) continue;
            var decayed = NativeCrime2Laws.DecayedNotoriety(value, now - at);
            // Below the push precision (0.005) the ship is clean: kept, it would be served and pushed as 0 while still listed.
            // The clock moves by whole periods, so a late dispatch keeps the official 300 s phase (the remainder counts toward the next step).
            if (decayed >= 0.005) { ledger.ShipNotoriety[slot] = decayed; ledger.NotorietyAt[slot] = at + NativeCrime2Laws.DecayPeriods(now - at) * NativeCrime2Laws.NotorietyDecayPeriodSeconds; }
            else { decayed = 0; ledger.ShipNotoriety.Remove(slot); ledger.NotorietyAt.Remove(slot); }
            (changed ??= []).Add((slot, decayed));
        }
        if (changed is null) return;
        // At most 100 ships per text: an item is at most 64 bytes, so a text stays inside the RPC0 text bound (8187 bytes) for every ship bound.
        foreach (var chunk in changed.Chunk(100)) texts.Add(NotorietyPush(chunk));
        OfflineDiagnostics.Current?.Write("info", "justice", "crime2.notoriety.decay", "Ship notoriety decayed; the new values are pushed.",
            new Dictionary<string, string?> { ["ships"] = changed.Count.ToString(CultureInfo.InvariantCulture) });
    }

    /// <summary>
    /// The 337337 commander/savegame document: the top-level <c>legalStates</c> is the snapshot and every ship carries its <c>notoriety</c> (CAPTURE:
    /// the official GET savegame of build 337337 serves both; <c>markedWanted</c> stays, the official document carries it too). Legacy documents are
    /// returned unchanged (same string).
    /// </summary>
    internal static string ComposeSavegame(string document, AccountState account)
    {
        if (NativeCrimeModels.Of(account) != NativeCrimeModel.Crime2) return document;
        var root = JsonNode.Parse(document)!.AsObject();
        root["legalStates"] = Snapshot(account.NativeCrime2);
        if (root["vessels"] is JsonArray vessels)
            foreach (var vessel in vessels.OfType<JsonObject>())
                if (vessel["type"]?.GetValue<string>() == "ship" && vessel["id"] is JsonValue id && id.TryGetValue<int>(out var slot))
                    vessel["notoriety"] = account.NativeCrime2?.ShipNotoriety.GetValueOrDefault(slot) ?? 0;
        return root.ToJsonString();
    }

    /// <summary>
    /// A 337337 upload's <c>legalStates</c> (CAPTURE: <c>{"trustworthiness":{"interactions":i,"trustworthyInteractions":t}}</c> in every upload): the
    /// client-owned honour counters, stored as uploaded. Other members are the client's copy of server-owned state and are ignored.
    /// </summary>
    internal static NativeCrime2Trust? UploadedTrust(System.Text.Json.JsonElement legalStates)
    {
        if (legalStates.ValueKind != System.Text.Json.JsonValueKind.Object) throw new InvalidDataException("Expected native legal states.");
        if (!legalStates.TryGetProperty("trustworthiness", out var trust)) return null;
        NativeJson.Fields(trust, "interactions", "trustworthyInteractions");
        static int Count(System.Text.Json.JsonElement value, string name) =>
            value.TryGetProperty(name, out var member) && member.TryGetInt32(out var count) && count is >= 0 and <= NativeCrime2Ledger.MaximumCounter
                ? count : throw new InvalidDataException("Invalid native trust counter.");
        return new() { Interactions = Count(trust, "interactions"), TrustworthyInteractions = Count(trust, "trustworthyInteractions") };
    }

    // ------------------------------------------------------------------------------------------------------------------- parsing

    private static string Key(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>A decimal id within <paramref name="mask"/>; 0 only where <paramref name="zero"/> allows it.</summary>
    private static ulong Number(string text, ulong mask, string field, bool zero = false)
    {
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || (value & ~mask) != 0 || value == 0 && !zero)
            throw new NativeDataException(400, "Invalid native field: " + field);
        return value;
    }

    private static string Token(IReadOnlyDictionary<string, string> query, string field)
    {
        var value = NativeProfileData.Field(query, field);
        if (value.Length is 0 or > MaximumToken || !value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
            throw new NativeDataException(400, "Invalid native field: " + field);
        return value;
    }

    private static string Bounded(IReadOnlyDictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? new string(value.Take(32).Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '?').ToArray()) : "";

    private static void Log(string code, string crime, ulong system, ulong faction, ulong power, int? slot) =>
        OfflineDiagnostics.Current?.Write("info", "justice", code, "A crime2 record changed.", new Dictionary<string, string?>
        {
            ["crime"] = crime, ["system"] = system.ToString(CultureInfo.InvariantCulture), ["faction"] = faction.ToString(CultureInfo.InvariantCulture),
            ["power"] = power.ToString(CultureInfo.InvariantCulture), ["slot"] = slot?.ToString(CultureInfo.InvariantCulture) ?? "none"
        });
}
