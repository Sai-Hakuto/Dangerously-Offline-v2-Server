using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Combat routes: npc/kill, crime/commit, voucher list/redeem, commander death and resurrect.
/// Shapes and rules: testing_tools/living-world/backend/COMBAT-ROUTES.md. Every amount is decided here;
/// no route accepts a client reward, fine or rebuy price. The one exception is a bounty, which only the client knows: it reports it on the session
/// channel (NativeKillRewards), and the amount is taken within MaximumKillBounty. The ledger lives on AccountState.NativeCombat,
/// so it commits in the same StateStore transaction as the credits it changes, and a rejected request
/// (thrown NativeDataException) writes nothing. Bond redemption applies the faction-reputation rule
/// (NativeReputationServices, REPUTATION.md). Crimes the client records against a jurisdiction (recordFactionId) become bounties
/// on the commander (<see cref="NativeBounty"/>), paid by crime/pay or settled by surrender (crime/handin then resurrect type=handin).
/// NPC crew shares on voucher redemption come from an imported profile (NativeProfileImport). The free resurrect option is offered only when the rebuy is unaffordable. Not modelled: cargo insurance, the bundle options and loans outside a prison.
/// </summary>
/// <summary>Display name of a market from the economy pack; null when the pack or market is absent.</summary>
internal delegate string? MarketNameResolver(ulong systemAddress,ulong marketId);

internal static class NativeCombatServices
{
    internal const string Kill="/2.0/elite/npc/kill",Crime="/2.0/elite/crime/commit",VoucherList="/2.0/elite/voucher/list",
        VoucherRedeem="/2.0/elite/voucher/redeem",Death="/2.0/elite/commander/death",Resurrect="/2.0/elite/commander/resurrect",
        Handin="/2.0/elite/crime/handin",VesselRelease="/2.0/elite/crime/vessel/release",Vacant="/2.0/elite/ship/destroyed/vacant";
    /// <summary>Bounty rows kept per commander (one per jurisdiction faction).</summary>
    internal const int MaximumBounties=64;
    /// <summary>
    /// Amount per crime recorded against a jurisdiction, and whether it is a fine (reply punishType 2 "misdemeanour", legalStates "activefine") or a
    /// bounty (punishType 1 "crime"). EVIDENCE (official crime/commit replies and journal CommitCrime, settlement captures 2026-10-31): fines
    /// dockingMinorTresspass 400, dockingMinorBlockingLandingPad 300, fireInNoFireZone 50, onFoot_trespass 250, onFoot_dataTransfer 500,
    /// onFoot_failureToSubmitToPolice 500, onFoot_damagingDefences 100, onFoot_overchargedPort 250, onFoot_detectionOfWeapon 250, onFoot_arcCutterUse 250;
    /// bounties onFoot_murder 1000 and assault (400 in the first adjudicated capture; one later againstAuthority assault was 100, the constant is kept).
    /// POLICY: ship murder 4000 and any other crime type a 400 bounty, until captured.
    /// onFoot_carryingIllegalGoods (TEST 2026-11-29, it hit justice.unknown-crime): REC official polity laws (<see cref="Economy.PolityLaws"/>, 124 documents)
    /// list it as a fine, never a bounty: fine 1 per unit with fineModifier 0.5, i.e. a share of the goods' value. The server does not know that value,
    /// so POLICY: a flat 250 per unit, the same as onFoot_detectionOfWeapon.
    /// </summary>
    internal static long CrimeBounty(string crime)=>crime switch{"assault"=>400,"murder"=>4000,"onFoot_murder"=>1000,"onFoot_failureToSubmitToPolice"=>500,
        "onFoot_damagingDefences"=>100,"dockingMinorTresspass"=>400,"dockingMinorBlockingLandingPad"=>300,"fireInNoFireZone"=>50,"onFoot_trespass"=>250,
        "onFoot_dataTransfer"=>500,"onFoot_overchargedPort"=>250,"onFoot_detectionOfWeapon"=>250,"onFoot_arcCutterUse"=>250,"onFoot_carryingIllegalGoods"=>250,_=>400};
    /// <summary>EVIDENCE: the crimes adjudicated as fines (misdemeanours); every other crime is a bounty (see <see cref="CrimeBounty"/>). onFoot_carryingIllegalGoods:
    /// REC polity laws (a fine in every table), see <see cref="CrimeBounty"/>.</summary>
    internal static bool CrimeIsFine(string crime)=>crime is "dockingMinorTresspass" or "dockingMinorBlockingLandingPad" or "fireInNoFireZone" or "onFoot_trespass"
        or "onFoot_dataTransfer" or "onFoot_failureToSubmitToPolice" or "onFoot_damagingDefences" or "onFoot_overchargedPort" or "onFoot_detectionOfWeapon" or "onFoot_arcCutterUse"
        or "onFoot_carryingIllegalGoods";
    /// <summary>INFERENCE + owner rule (2026-10-31): a crime committed with the ship (any type without the "onFoot_" prefix, e.g. the docking trespass of
    /// landing at a settlement without permission) flags the ship, so a detention for that faction impounds it (<see cref="RecoverDebt"/>).</summary>
    internal static bool ShipCrime(string crime)=>!crime.StartsWith("onFoot_",StringComparison.Ordinal);
    /// <summary>
    /// OWNER RULE (2026-11-17, colonisation phase (d)): the architect has full access to his own colony settlements. The access crimes the client reports
    /// at one of them (locationType bodysite, the settlement's body site) are never adjudicated: trespass, breaking and entering, the door tools (e-breach,
    /// arc cutter), a cloned or stolen identity, data transfer at its terminals and a weapon in its no-weapon area. Violence and theft stay crimes.
    /// The client still judges access itself (doors, guards' warnings): only a mission objective (GrantAuthorisationLevel) is known to change that
    /// (docs/COLONISATION-SECONDARY-TEST-MATRIX.md 12.4).
    /// </summary>
    internal static bool AccessCrime(string crime)=>crime is "onFoot_trespass" or "onFoot_breakingAndEntering" or "onFoot_eBreachUse" or "onFoot_arcCutterUse"
        or "onFoot_identityTheft" or "onFoot_profileCloningIntent" or "onFoot_dataTransfer" or "onFoot_detectionOfWeapon";
    /// <summary>Voucher rows of one type: a safety bound far above what a pilot collects between two redemptions. voucher/list offers at most
    /// <see cref="MaximumIds"/> of a type at once, what one voucher/redeem takes; the rest follow once those are redeemed.</summary>
    internal const int MaximumVouchers=4096;
    internal const int MaximumRecent=256,MaximumCrimeRows=256,MaximumFormBytes=16*1024,MaximumIds=64,MaximumVictims=16;
    internal const long MaximumQuantity=1_000_000;
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>
    /// LOCAL POLICY per-kill voucher value per rank unit. The server sends no reward and the request carries none; captures show
    /// identical (ship, rank) kills earn identical amounts and one ship at ranks 5 and 7 earning in the ratio 4:3, i.e. (rank+1).
    /// The base is a local choice, not a captured value.
    /// </summary>
    internal const long KillValuePerRank=25_000;
    /// <summary>
    /// Facilitator cut of a voucher redeemed outside its issuing system. EVIDENCE: the client reads each starsystem market's "facilitatorTithe"
    /// (parser 3469AE0, default 0.25f when absent; this server never sends it) and 11,702 of 11,702 captured market entries carry 0.25; the live v23
    /// test showed the client's own 25% deduction at the owned carrier's Redemption Office. POLICY: the cut is truncated to whole credits.
    /// </summary>
    internal const decimal FacilitatorTithe=0.25m;
    internal static long Tithe(long value)=>value<=0?0:(long)decimal.Truncate(value*FacilitatorTithe);
    /// <summary>
    /// crime/pay facilitator=1: the amount plus the broker tithe. EVIDENCE (1 of 1 each, full-20261108-114451): 400 charged 500, 450 charged 563 (journal BrokerPercentage 25).
    /// INFERRED: rounding up (562.5 to 563 is also a half-up rounding).
    /// </summary>
    internal static long BrokeredFine(long value)=>value<=0?0:(long)decimal.Ceiling(value*(1+FacilitatorTithe));
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,INativeFactionDirectory? factions=null,MarketNameResolver? marketName=null,
        Func<ulong,ulong,bool>? facilitatorMarket=null,NativeRankPolicy? ranks=null,Func<long>? clock=null,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? battlesites=null,NativeGroundZoneRuns? zones=null,NativeServerAdminMessages? messages=null,
        JusticeSettings? justice=null,Func<ulong,bool>? axEncounter=null,Func<ulong,ulong,bool>? ownColonySite=null,Action<ulong,string,bool>? axKilled=null,
        Func<ulong,NativeThargoidWarPhase?>? warPhase=null,NativeAxZoneRuns? axZones=null,NativeOrganicsTable? organics=null,NativeSettlementAlarms? alarms=null,
        Func<AccountState,double>? rebuyMultiplier=null,bool sirenRule=false,bool bountyReported=false)
    {
        factions??=NoFactionDirectory.Instance;zones??=NativeGroundZoneRuns.Shared;messages??=NativeServerAdminMessages.Shared;axZones??=NativeAxZoneRuns.Shared;
        var now=(clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()))();
        if(path is not(Kill or Crime or VoucherList or VoucherRedeem or Death or Resurrect or Handin or VesselRelease or Vacant))return null;
        NativeProfileData.OwnCommander(account,query);
        var ledger=account.NativeCombat;
        switch(path)
        {
            case Kill:
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);
                var killers=Ids(NativeProfileData.Field(query,"otherCmdrId"),1);
                if(!killers.Contains(account.NativeUserId))throw new NativeDataException(401,"Native kill is not credited to this commander.");
                var uid=ULong(query,"uid");var prototype=Token(query,"prototype");var rank=(int)Long(query,"rank",0,8);
                var warzone=Flag(query,"warzone");var vessel=Token(query,"vesselType");
                // factionId=Invalid: the victim has no faction (NativeFactionId); 0 keeps it out of every minor-faction rule below.
                var (faction,factionless)=NativeFactionId(query,"factionId",acceptMinusOne:true);
                var key=uid.ToString(CultureInfo.InvariantCulture);
                // A retransmitted kill is answered like the first and credits nothing; a uid from an earlier game session is a new kill (KillReplay).
                if(KillReplay(ledger,query))return new(200,"{}");
                RequireAlive(ledger,save);RequireFactionIds(factions);
                // Awarding faction (see Awarding): bond = the victim's conflict opponent when derivable, else the current system's
                // controller; bounty = the controller. A kill of the awarding faction's own side, a non-ship victim (an on-foot conflict-zone kill excepted) or an absent
                // faction awards nothing. No reputation changes at kill time (captured: two unchanged snapshots after five kills).
                // THG-07 (NativeAxBonds, COMBAT-ROUTES.md): a ship kill of the Thargoid faction (9) pays one AX combat bond to the current system's
                // controller (POLICY issuer: the proven bond-row shape), in place of the bounty and bond rules below, whatever the warzone flag.
                // A faction-less ship (factionId=Invalid) is a Thargoid kill only by its prototype token (NativeAxBonds.IsThargoidPrototype).
                var ax=NativeAxBonds.IsThargoidKill(vessel,faction,factionless,prototype);
                var (issuer,issuerName)=Awarding(factions,save,faction,warzone&&!ax);
                var vouchers=ledger.Vouchers.Select(Copy).ToList();
                // Bounty (warzone=0): the client reports what the victim's own bounties pay on the session channel (bountyReported, NativeKillRewards); that is
                // credited there, in a ship and on foot, and nothing here. The rest of this comment is the price list without a live session:
                // every ship kill pays the controller, its own wanted ships included (captured: each controller-ship kill
                // raised the controller's bounty row by 1), unless the client marks the victim clean with a recordFactionId murder for this
                // victim faction; that murder is sent with the kill (same fTime) and may arrive before it (PendingClean) or after it (LastKill).
                // Bond (warzone=1): a kill of the awarding faction's own side awards nothing (REPUTATION.md section 3).
                var time=FTime(query);var pending=ledger.PendingClean;NativeKillMark? last=null;
                var clean=!warzone&&pending is not null&&pending.VictimFactionId==faction&&Near(pending.FTime,time);
                // On foot (GROUND-CONFLICT-ZONES.md): a humanoid kill pays a bond only in a ground conflict zone (warzone=1), valued by
                // NativeGroundConflict (EVIDENCE per prototype and rank), qty +1; other humanoid kills award nothing here.
                var humanoid=vessel=="humanoid";
                // A ground conflict zone run (NativeGroundZone): the commander on foot at a battlesite of a live Warzone_Settlement run.
                var zone=warzone&&humanoid?NativeGroundZone.Locate(account,save,zones,battlesites):null;
                NativeGroundZoneRecord? zoneRecord=null;NativeAxZoneRecord? axRecord=null;ulong? axRefund=null;var pushes=0;var credited=false;
                if(ax)
                {
                    // No bounty row, no clean-kill mark (a following murder withdraws nothing) and no bond victim (no victim reputation).
                    // The AX part is kept apart (AxValue) so the redemption reputation figure ignores it.
                    var (shipType,value,mapped)=NativeAxBonds.Classify(prototype);
                    var row=vouchers.SingleOrDefault(entry=>entry.FactionId==issuer&&entry.Type=="bond");
                    if(row is null)
                    {
                        if(Full(vouchers,"bond"))throw new NativeDataException(409,"The native voucher ledger is full.");
                        vouchers.Add(row=new(){FactionId=issuer,FactionName=issuerName,Type="bond",IssuerSystem=save.Profile.CurrentSystem});
                    }
                    row.Value=checked(row.Value+value);row.AxValue=checked(row.AxValue+value);row.Quantity=checked(row.Quantity+NativeAxBonds.Quantity);
                    // An AX conflict zone run (NativeAxZone, TW-WAR-BOARDS-SPEC 13): the kill scores; a reached stage pays its bonus, the boss its extra,
                    // into the same row (one voucherUpdate per bonus, as the ground zone's bonds). The client sends these kills with warzone=0.
                    var axRun=axZones.Current(account.NativeUserId);
                    if(axRun is not null)
                    {
                        axRecord=NativeAxZone.Record(ledger,axRun,save.Profile.CurrentSystem&SystemMask);
                        var (roundBefore,scoreBefore,stageBefore)=(axRecord.Round,axRecord.Score,axRecord.Stage);
                        // Reconciliation: an object the channel already counted as an ally kill is the commander's own (uid = the reported object id):
                        // its ally points leave the total once this call commits (refunded below), so the kill scores once.
                        // TakeOwnKill marks the uid as the commander's under the registry's gate first (a later ally count of it is skipped) and returns the
                        // points an earlier ally count gave it in this round (refunded once this call commits).
                        var counted=axZones.TakeOwnKill(account.NativeUserId,axRun.Scenario,uid,axRecord.Round);
                        axRefund=counted>0?uid:null;
                        var allyTotal=axZones.AllyTotal(account.NativeUserId,axRun.Scenario)-counted;
                        var step=NativeAxZone.Kill(axRecord,shipType,value,account.NativeUserId,now,
                            axZones.BossLive(account.NativeUserId,axRun.Scenario,axRecord.Round),allyTotal,
                            axZones.BossDown(account.NativeUserId,axRun.Scenario,axRecord.Round),uid,axZones.BossObject(account.NativeUserId,axRun.Scenario,axRecord.Round),
                            mixedWaves:axRun.MixedWaves);
                        if(step.Extra>0){row.Value=checked(row.Value+step.Extra);row.AxValue=checked(row.AxValue+step.Extra);row.Quantity=checked(row.Quantity+step.Bonuses);pushes+=step.Bonuses;}
                        NativeAxZone.LogScore(axRecord,shipType,roundBefore,scoreBefore,stageBefore,step,refunded:axRefund is not null,mixedWaves:axRun.MixedWaves);
                    }
                    if(row.Value>MaximumCredits||row.Quantity>MaximumQuantity)throw new NativeDataException(409,"The native voucher exceeds its bound.");
                    credited=true;
                    // The war escalation's effort (docs/TW-WAR-BOARDS-SPEC.md section 15.3): staged by the host, counted only once this call committed.
                    axKilled?.Invoke(save.Profile.CurrentSystem,shipType,mapped);
                    // Thargoid hunts (audit E-02): the server's own count of the hunted type, and the per-commander kill feed of the signal source's
                    // hunt respawn (ThargoidSignalScript).
                    if(mapped)NativeMassacreFamily.ServerKill(account,shipType,save.Profile.CurrentSystem);
                    // Every credited AX kill's uid (the AX zone's own-kill check of reported deaths); only mapped types count for the hunt feed.
                    NativeScenarioFeeds.Shared.NoteAxKill(account.NativeUserId,shipType,uid,count:mapped,time:FTime(query));
                    // One line per credited AX kill (a resent uid returned above): the prototype token is what the live check reads. No ids.
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","ax.kill","Thargoid kill credited as an AX combat bond.",
                        new Dictionary<string,string?>{["prototype"]=prototype.Length<=64?prototype:prototype[..64],["shipType"]=shipType,["mapped"]=mapped?"true":"false",
                            ["value"]=Number(value),["rank"]=Number(rank),["warzone"]=warzone?"1":"0",["factionless"]=factionless?"true":"false",
                            ["axZone"]=axRun is null?"none":axRun.Tier});
                }
                else if(!warzone&&bountyReported)
                {
                    // No clean-kill mark: the client has already decided, so a following murder withdraws nothing. The combat context stays as it was: a
                    // ship not known to be clean.
                    credited=vessel=="ship"&&faction!=0&&!clean;
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","kill.reported","Kill recorded; the client reports its bounty separately.",
                        new Dictionary<string,string?>{["prototype"]=prototype,["vesselType"]=vessel,["rank"]=Number(rank)});
                }
                else if((vessel=="ship"||warzone&&humanoid)&&faction!=0&&(warzone?faction!=issuer:!clean))
                {
                    var type=warzone?"bond":"bounty";
                    var row=vouchers.SingleOrDefault(value=>value.FactionId==issuer&&value.Type==type);
                    if(row is null)
                    {
                        if(Full(vouchers,type))throw new NativeDataException(409,"The native voucher ledger is full.");
                        vouchers.Add(row=new(){FactionId=issuer,FactionName=issuerName,Type=type,IssuerSystem=save.Profile.CurrentSystem});
                    }
                    // Captured: a bond row's qty rises by 2 per ship kill and 1 per on-foot kill, a bounty row's by 1.
                    row.Value=checked(row.Value+(humanoid?NativeGroundConflict.Bond(prototype,rank):Reward(rank)));
                    row.Quantity=checked(row.Quantity+NativeGroundConflict.Quantity(warzone,humanoid));
                    if(row.Value>MaximumCredits||row.Quantity>MaximumQuantity)throw new NativeDataException(409,"The native voucher exceeds its bound.");
                    credited=true;
                    // Zone progress, objective and victory bonds (same row; EVIDENCE: one bond row grew by kills, objectives and the victory).
                    if(zone is {} z){zoneRecord=NativeGroundZone.Record(ledger,z.Run,z.Site,save.Profile.CurrentSystem);
                        pushes=NativeGroundZone.Kill(zoneRecord,row,issuer,faction,now,MaximumCredits,MaximumQuantity,zones.Tally(account.NativeUserId,z.Run.Scenario));}
                    else if(humanoid)pushes=1;
                    // Bond victims are kept (bounded) for the redemption reputation rule; a victim beyond the bound changes no reputation.
                    if(warzone)
                    {
                        var victim=row.Victims.SingleOrDefault(value=>value.FactionId==faction);
                        if(victim is null&&row.Victims.Count<MaximumVictims)row.Victims.Add(victim=new(){FactionId=faction,SuperpowerId=VictimSuperpower(factions,faction,save.Profile.CurrentSystem)});
                        if(victim is not null)victim.Kills=Math.Min(MaximumQuantity,victim.Kills+1);
                    }
                    else last=new(){Uid=key,VictimFactionId=faction,IssuerId=issuer,Value=Reward(rank),FTime=time};
                }
                else if(factionless)
                {
                    // A faction-less victim that is not a Thargoid token pays nothing (no minor faction to pay or to lose reputation with). One line so a
                    // live kill names the token: the prototype (already a bounded [A-Za-z0-9_] token of at most 64 characters) and the kill kind. No ids.
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","kill.factionless","Kill of a victim without a faction acknowledged without a reward.",
                        new Dictionary<string,string?>{["prototype"]=prototype,["vesselType"]=vessel,["rank"]=Number(rank),["warzone"]=warzone?"1":"0"});
                }
                // Every kill consumes the pending clean marker: a stale one never suppresses a later bounty.
                ledger.Vouchers=vouchers;ledger.RecentKills=Recent(ledger.RecentKills.Where(value=>value!=key).ToList(),key);
                ledger.KillStamps=Stamp(ledger.KillStamps,ledger.RecentKills,key,KillKind(query),0,FTime(query));ledger.PendingClean=null;ledger.LastKill=last;
                // Frontier justice (combat context, FRONTIER-JUSTICE-DESIGN.md 5.1): a credited kill of any kind (bounty, bond or AX) marks combat.
                if(credited)NativeJustice.NoteCombat(account,time,now);
                // The shadow identity's meter (docs/SHADOW-BROKER-SPEC.md 5.4), after the uid check, so a retransmitted kill does not grow it.
                NativeShadowBroker.Kill(account,save,vessel,warzone,ax,now);
                // Kill experience (combat; on-foot kills also soldier) is credited per kill, after the replay check (EVIDENCE, RANKS.md).
                NativeRanks.Kill(account,ranks??NativeRankPolicy.Disabled,rank,vessel);
                // LOCAL POLICY (player design rule, NPC-MISSIONS.md): a humanoid kill matching an NPC mission's giver fails that mission, in this transaction.
                if(humanoid&&faction!=0)NativeMissionServices.GiverKilled(account,prototype,rank,faction,now);
                // The live check of the untraced massacre tags (Citizen, Skimmer): diagnostics only.
                if(!humanoid&&faction!=0)NativeMissionServices.MassacreKillSeen(account,faction,vessel,prototype,save.Profile.CurrentSystem);
                // EVIDENCE (31/31 on-foot zone kills, 15 objective bonds, the victory): every bond credit is followed by an RPC0 <voucherUpdate>.
                if(zoneRecord is not null)zones.Publish(account.NativeUserId,NativeGroundZone.Progress(zoneRecord,now));
                if(axRecord is not null)
                {
                    if(axRefund is {} refunded)axZones.Refund(account.NativeUserId,axRecord.Scenario,refunded,axRecord.Round);
                    axZones.Publish(account.NativeUserId,NativeAxZone.Progress(axRecord));
                }
                for(var i=0;i<pushes;i++)messages.Publish(account.NativeUserId,NativeGroundZone.VoucherUpdate);
                return new(200,"{}");
            }
            case Crime:
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);
                // EVIDENCE: a docking trespass at a settlement carries no victimFactionId (recordFactionId and lawsFactionId only).
                var victim=query.ContainsKey("victimFactionId")?ULong(query,"victimFactionId"):0;var crime=Token(query,"crimeType");
                if(query.ContainsKey("lawsFactionId"))ULong(query,"lawsFactionId");
                var locationType=query.ContainsKey("locationType")?Token(query,"locationType"):"";
                var location=query.ContainsKey("locationId")?ULong(query,"locationId"):0;var uid=ULong(query,"uid");
                var quantity=Long(query,"qty",1,1000);var cause=Token(query,"cause");
                bool? affectsNotoriety=query.ContainsKey("affectsNotoriety")?Flag(query,"affectsNotoriety"):null;
                var againstAuthority=query.ContainsKey("againstAuthority")&&Flag(query,"againstAuthority");
                if(query.ContainsKey("powerId"))ULong(query,"powerId");
                // Captured: the client adds recordFactionId (the jurisdiction) only when its own scan judged the victim clean; without it the
                // server records nothing, even for the murder of a wanted ship.
                var record=query.ContainsKey("recordFactionId")?ULong(query,"recordFactionId"):0;
                RequireAlive(ledger,save);
                var key=uid.ToString(CultureInfo.InvariantCulture);var time=FTime(query);
                // OWNER RULE (2026-11-10, NativeMissionServices.SettlementKillAuthority): a crime against the target faction at the target settlement of an
                // active on-foot combat mission is the job, not a crime: a legal job's is never adjudicated (empty reply, no bounty, notoriety or justice
                // record; the tally row stays), an illegal job's neither, but costs the settlement owner's reputation once per mission. The client's
                // recordFactionId is kept for the kill-time murder rule below (a clean victim's kill bounty is still withdrawn).
                var system0=save.Profile.CurrentSystem&SystemMask;
                var (authority,authorising)=locationType=="bodysite"?NativeMissionServices.SettlementKillAuthority(account,location,victim,save.Profile.CurrentSystem,crime,
                        query.ContainsKey("powerId"),againstAuthority,faction=>factions.Factions(system0)?.Any(value=>value.Id==faction)==true)
                    :(NativeSettlementKillAuthority.None,null);
                // A retransmitted uid keeps its first answer: excused if the job excused it (ExcusedCrimes), even after the mission moved on or was handed in,
                // and not excused if it was first booked (review 2026-11-22: the current authority does not change a retransmission's reply).
                var replayed=CrimeReplay(ledger,query);
                // A uid recorded for another crime (the client's uid counter restarts with each game session, TEST 2026-11-28) is a new crime: its stale
                // entries are dropped when this one is recorded, so neither its old answer nor its old excused or civil mark applies.
                var stale=!replayed&&ledger.RecentCrimes.Contains(key);
                var excusedBefore=replayed&&ledger.ExcusedCrimes?.Contains(key)==true;
                // OWNER RULE (2026-11-22, interim, NativeMissionServices.SiteCover): any other crime at the settlement of a running on-foot job of his is covered
                // by the job (no bounty, fine, civil claim, notoriety, Wanted or BGS crime effect); an illegal job keeps its one reputation loss.
                var (covered,coverIllegal,cover)=locationType=="bodysite"&&authority==NativeSettlementKillAuthority.None
                    ?NativeMissionServices.SiteCover(account,location):(false,false,null);
                // OWNER RULE (2026-11-23, NativeScanSiteCover, docs/missions/SCAN-DEFENDERS.md): a crime against the site owner (or a victimless access crime) at
                // the site of a running defended planetary scan, on its body, is covered like SiteCover. Not tied to locationType bodysite (a scan POI is not a
                // settlement); a station crime never is.
                var scan=authority==NativeSettlementKillAuthority.None&&!covered
                    ?NativeScanSiteCover.Check(account,save.Profile.CurrentSystem,victim,crime,locationType,now):default;
                // OWNER RULE (2026-11-17, AccessCrime): an access crime at the commander's own colony settlement is never adjudicated either.
                var ownAccess=locationType=="bodysite"&&AccessCrime(crime)&&ownColonySite?.Invoke(save.Profile.CurrentSystem&SystemMask,location)==true;
                // What the scenario channel reported about the settlement alarm (docs/justice/SETTLEMENT-ALARM.md), read once: the siren rule below and the
                // alarm.probe line use the same answer; a retransmitted uid is not counted again.
                var alarmProbe=locationType=="bodysite"||crime.StartsWith("onFoot",StringComparison.Ordinal)
                    ?(alarms??NativeSettlementAlarms.Shared).Crime(account.NativeUserId,location,count:!replayed):null;
                // OWNER RULE (2026-11-29, siren rule step 2, simple variant; switch EDO_SETTLEMENT_SIREN_RULE, default on): an on-foot crime at a settlement
                // counts against the pilot only if the settlement alarm is on when it comes (or went off at most NativeSettlementAlarms.SirenGraceMilliseconds
                // ago). Only a judged crime is masked: a visit at that site is known (current, or ended at most EndedVisitMilliseconds ago); with no visit
                // known for this commander and site the crime is decided as before (review 2026-11-29). Judged without the alarm on, it is masked: the excused path
                // (empty reply; no bounty, fine, civil claim, notoriety, Wanted, identity meter or BGS murder;
                // the tally row stays; ExcusedCrimes keeps the answer for a retransmission). A crime before the alarm rose is never promoted later. The job
                // (authority), the site covers and the own-colony rule decide first; ship crimes, stations and other location types are unchanged.
                var masked=!replayed&&sirenRule&&locationType=="bodysite"&&crime.StartsWith("onFoot_",StringComparison.Ordinal)
                    &&authority==NativeSettlementKillAuthority.None&&!covered&&!scan.Covered&&!ownAccess&&alarmProbe is {Judged:true,SirenOn:false};
                var excused=replayed?excusedBefore:authority!=NativeSettlementKillAuthority.None||covered||scan.Covered||masked;
                var jurisdiction=record==0||excused||ownAccess?null:Jurisdiction(factions,save,record);
                // OWNER RULE (2026-11-18, docs/TW-WAR-BOARDS-SPEC.md 16.5): in a Thargoid war system (Alert, Invasion, Controlled) everyone is in a panic and a
                // crime is often not recorded: undetected (a draw from the crime uid, so a retransmission gets the same reply), it is recorded like a crime
                // without a jurisdiction (empty reply; no bounty, fine, notoriety, justice claim or identity meter; the tally row stays).
                // The decision is remembered per uid (UndetectedCrimes): a retransmission gets the first answer even after the commander left the war system.
                var undetected=false;
                if(jurisdiction is not null)
                {
                    if(replayed)undetected=ledger.UndetectedCrimes?.Contains(key)==true;
                    else if(warPhase?.Invoke(save.Profile.CurrentSystem&SystemMask) is {} phase&&!NativeWarAdapt.Detected(key,phase))
                    {
                        undetected=true;
                        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","justice","war.undetected","A crime in a Thargoid war system was not recorded.",
                            new Dictionary<string,string?>{["system"]=(save.Profile.CurrentSystem&SystemMask).ToString(CultureInfo.InvariantCulture),["phase"]=phase.ToString(),["crime"]=crime});
                    }
                    if(undetected)jurisdiction=null;
                }
                if(jurisdiction is not null)RequireFactionIds(factions);
                var bounty=jurisdiction is null?0:checked(CrimeBounty(crime)*quantity);var fine=CrimeIsFine(crime);
                // Frontier justice (FRONTIER-JUSTICE-DESIGN.md section 10, COMBAT-ROUTES.md 4f). Slice 1: an assault against a resolved jurisdiction is
                // classified per incident; a misfire (M) or doubtful (D) event is a civil claim with no bounty, LastCrime or notoriety, an attack (A,
                // including harassment) takes the existing path below unchanged. Slice 2: every other type except the murders (the fines, fireInNoFireZone
                // and unknown types) is a civil claim too (O for a fine, M otherwise) with the same empty reply. Murders are untouched.
                var assault=crime=="assault"&&jurisdiction is not null;
                var ledgerCrime=jurisdiction is not null&&crime is not("assault" or "murder" or "onFoot_murder");
                bool civil;var replay=replayed;
                if(!replay)
                {
                    if(stale)
                    {
                        ledger.RecentCrimes=ledger.RecentCrimes.Where(value=>value!=key).ToList();
                        ledger.ExcusedCrimes=ledger.ExcusedCrimes?.Where(value=>value!=key).ToList();
                        ledger.UndetectedCrimes=ledger.UndetectedCrimes?.Where(value=>value!=key).ToList();
                        account.NativeJustice?.RecentCivil.RemoveAll(value=>value==key);
                    }
                    // An identity past its lifetime ends here, before this crime can be booked on it (it may open a claim, so before the verdict's copy of the justice ledger).
                    NativeShadowBroker.Sweep(account,now);
                    if(authority==NativeSettlementKillAuthority.Illegal)NativeMissionServices.SettlementRaid(account,authorising!,now);
                    if(authorising is not null)NativeMissionServices.NoteKillSite(authorising,location);
                    else if(covered&&coverIllegal)NativeMissionServices.SettlementRaid(account,cover!,now);
                    var system=save.Profile.CurrentSystem&SystemMask;
                    var verdict=assault?NativeJustice.Assess(account,factions,system,victim,jurisdiction!.Id,key,time,now,againstAuthority,axEncounter,justice?.HarassmentEnabled??true)
                        :ledgerCrime?NativeJustice.Record(account,factions,system,victim,jurisdiction!.Id,crime,quantity,key,time,now,againstAuthority,axEncounter):null;
                    civil=verdict is {Civil:true};
                    if(jurisdiction is {} legal&&!civil)
                    {
                        // Under a cover the debt is the identity's, not the pilot's (docs/SHADOW-BROKER-SPEC.md 5.3); the reply and the client's Wanted state are the same either way.
                        if(NativeShadowBroker.Covering(account,save) is {} covering)
                            NativeShadowBroker.Debt(account,covering,legal.Id,legal.Name,legal.Superpower,bounty,crime is "murder" or "onFoot_murder",fine,ShipCrime(crime),save.Profile.CurrentSystem&SystemMask);
                        else
                        {
                            var bounties=ledger.Bounties.Select(value=>UnknownMembers.Carry(value,new NativeBounty{FactionId=value.FactionId,FactionName=value.FactionName,Superpower=value.Superpower,Value=value.Value,
                                Murder=value.Murder,Fines=value.Fines,ShipCrime=value.ShipCrime,SystemAddress=value.SystemAddress})).ToList();
                            var entry=bounties.SingleOrDefault(value=>value.FactionId==legal.Id);
                            if(entry is null)
                            {
                                if(bounties.Count+NativeShadowBroker.IdentityRows(account)>=MaximumBounties)throw new NativeDataException(409,"The native bounty ledger is full.");
                                bounties.Add(entry=new(){FactionId=legal.Id,FactionName=legal.Name,Superpower=legal.Superpower});
                            }
                            entry.Value=Math.Min(MaximumCredits,checked(entry.Value+bounty));entry.Murder|=crime is "murder" or "onFoot_murder";
                            if(fine)entry.Fines=Math.Min(entry.Value,checked(entry.Fines+bounty));
                            entry.ShipCrime|=ShipCrime(crime);entry.SystemAddress=save.Profile.CurrentSystem&SystemMask;
                            ledger.Bounties=bounties;
                        }
                        ledger.LastCrime=new(){FactionId=legal.Id,System=save.Profile.CurrentSystem&SystemMask};
                        // POLICY (CMB-04, NativeNotoriety): a clean murder (the client's recordFactionId, resolved to a jurisdiction) raises notoriety;
                        // inside the uid check, so a retransmission counts once.
                        if(crime is "murder" or "onFoot_murder")NativeNotoriety.Murder(account,quantity);
                    }
                    // Captured crimes left no fine, bounty or legal state; only a tally is kept (no invented amounts).
                    var rows=ledger.Crimes.Select(value=>UnknownMembers.Carry(value,new NativeCrimeTally{VictimFactionId=value.VictimFactionId,CrimeType=value.CrimeType,Count=value.Count})).ToList();
                    var row=rows.SingleOrDefault(value=>value.VictimFactionId==victim&&value.CrimeType==crime);
                    if(row is null)
                    {
                        if(rows.Count>=MaximumCrimeRows)rows.RemoveAt(0);
                        rows.Add(row=new(){VictimFactionId=victim,CrimeType=crime});
                    }
                    row.Count=Math.Min(MaximumQuantity,row.Count+quantity);
                    // The murder sent with a kill (its own uid, the kill's victim faction) settles that kill's bounty: with recordFactionId the
                    // victim was clean and the bounty is withdrawn; without it the bounty stands. A clean murder with no matching kill yet is
                    // kept for the next kill (the reverse ordering).
                    var vouchers=ledger.Vouchers;var last=ledger.LastKill;var pending=ledger.PendingClean;
                    if(crime=="murder")
                    {
                        if(last is not null&&last.VictimFactionId==victim&&Near(last.FTime,time))
                        {
                            if(record!=0)vouchers=Withdraw(vouchers,last);
                            last=null;
                        }
                        else if(record!=0)pending=new(){VictimFactionId=victim,FTime=time};
                    }
                    if(undetected)ledger.UndetectedCrimes=Recent(ledger.UndetectedCrimes??[],key);
                    if(excused)ledger.ExcusedCrimes=Recent(ledger.ExcusedCrimes??[],key);
                    ledger.Crimes=rows;ledger.RecentCrimes=Recent(ledger.RecentCrimes,key);ledger.CrimeStamps=Stamp(ledger.CrimeStamps,ledger.RecentCrimes,key,crime,victim,time);ledger.Vouchers=vouchers;ledger.LastKill=last;ledger.PendingClean=pending;
                    if(verdict is not null)
                    {
                        account.NativeJustice=verdict.Next;
                        NativeJustice.Log(verdict,!civil?"bounty":justice?.MisfireZeroFine==true?"fine0":"empty",ledgerCrime&&!fine?crime:null);
                    }
                    // Combat context: a crime the client recorded without a jurisdiction was fire at a wanted target (an unresolved one is lawless, not combat).
                    else if(record==0)NativeJustice.NoteCombat(account,time,now);
                    // The shadow identity's meter, last: an exposure opens a claim in the justice ledger assigned just above. Fire without a jurisdiction was at a wanted target: not a crime.
                    if(jurisdiction is not null)NativeShadowBroker.Crime(account,save,crime,assault?verdict?.Class:null,now);
                }
                // A retransmitted uid gets the same reply without a second record: a civil uid stays civil, an older or attack uid keeps the bounty (or,
                // for a fine recorded before slice 2, the fine) reply.
                else civil=(assault||ledgerCrime)&&(account.NativeJustice?.RecentCivil.Contains(key)??false);
                var decision=excused?masked?"masked.no-alarm":(authority==NativeSettlementKillAuthority.None?covered?coverIllegal?"covered.site.illegal":"covered.site":scan.Covered?"covered.scan-site":"excused"
                        :authority==NativeSettlementKillAuthority.Illegal?"excused.illegal":"excused.legal"):ownAccess?"excused.ownColony":record==0?"unrecorded"
                    :undetected?"war.undetected":jurisdiction is null?"no.jurisdiction":civil?"civil":fine?"fine":"bounty";
                LogCrime(crime,cause,affectsNotoriety,record!=0,locationType,againstAuthority,query.ContainsKey("powerId"),
                    locationType=="bodysite"?NativeMissionServices.SiteRelation(account,location,victim,save.Profile.CurrentSystem):"none",quantity,replay,
                    decision,authorising??(excused?cover??(scan.Covered?scan.Mission:null):null),bounty);
                NativeScanSiteCover.Log(scan,account,query,crime,cause,locationType,location,victim,record!=0,againstAuthority,affectsNotoriety,quantity,replay,decision,now);
                // DIAGNOSTIC (docs/justice/SETTLEMENT-ALARM.md): what was known about the settlement alarm for an on-foot crime (sirenOn: the siren rule's answer).
                if(alarmProbe is not null)LogAlarmProbe(alarmProbe,query,crime,locationType,record!=0,replay);
                if(jurisdiction is not {} adjudicated)return new(200,XmlHeader+"<data><status>ok</status><type></type></data>");
                // A civil crime: the empty reply (L3), or with online.justice.misfireZeroFine a fine of value 0 (L2), never a bounty row.
                if(civil)return justice?.MisfireZeroFine==true
                    ?Xml(new XElement("data",new XElement("status","ok"),new XElement("type",new XElement("item",FactionData(adjudicated),
                        new XElement("punishType",2),new XElement("punishName","misdemeanour"),new XElement("value",0)))))
                    :new(200,XmlHeader+"<data><status>ok</status><type></type></data>");
                return Xml(new XElement("data",new XElement("status","ok"),new XElement("type",new XElement("item",FactionData(adjudicated),
                    new XElement("punishType",fine?2:1),new XElement("punishName",fine?"misdemeanour":"crime"),new XElement("value",bounty)))));
            }
            case Handin:
            {
                // Captured surrender: PUT crime/handin?marketId (docked) → 200 <data></data>; the resurrect GET then offers "handin".
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);
                var market=ULong(query,"marketId");
                RequireAlive(ledger,save);RequireDockedAt(save,market);
                NativeShadowBroker.Sweep(account,now);
                if(NativeShadowBroker.Held(account).Count==0)throw new NativeDataException(409,"The commander has no recorded bounty to hand in.");
                // Bankruptcy is not modelled: a surrender the commander could not settle would leave the rescue screen with no way out.
                if(save.Snapshot.Credits<CriminalDebt(NativeShadowBroker.Held(account)))throw new NativeDataException(409,"Insufficient credits to settle the criminal debt.");
                ledger.Handin=new(){MarketId=market,VesselId=save.Snapshot.CurrentVesselId};
                return Xml(new XElement("data",""));
            }
            case VoucherList:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);var save=Current(account);
                if(ULong(query,"awardedTo")!=account.NativeUserId)throw new NativeDataException(401,"Native voucher owner mismatch.");
                // POLICY (owner rule 2026-11-03: a clickable action must work, or the client must not offer it). STATIC (client 334925): the
                // list parser 1E3F0C0 reads only type, faction_id, id and redeemValue (never "active"), and in the plain contacts mode (+0x144
                // == 0) it keeps a minor faction's voucher wherever it was issued (0x1E3F4B7 -> 0x1E3F46A); only the facilitator mode 1 drops
                // local factions. Omission is therefore the one way to stop the contacts screen offering a voucher the redeem would refuse:
                // docked, a row is listed only where it redeems (issuing system, or a confirmed facilitator market: the owned carrier's running
                // Redemption Office, or a pack station with Interstellar Factors); an AX-only bond row (AxOnly) is listed at every docked market.
                // Undocked, every row is listed (other list consumers).
                // The commander's market: after a taxi ride the ship is docked elsewhere (NativeStationModel.RequireCommanderAt).
                var docked=NativeTaxiServices.CommanderMarket(save);
                var venue=docked is {} here?FacilitatorVenue(account,save.Profile.CurrentSystem,here,facilitatorMarket):null;
                // 4.5 (docs/v2 LAW-AND-DISORDER-RULES.md section 5): a 337337 commander redeems every voucher at any Administrative Contact.
                var anyContact=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
                var list=new XElement("vouchers","");
                // Frontier justice slice 4 (L14): after a refused summons the claimant's vouchers are withheld (voucher/redeem refuses them too).
                foreach(var row in ledger.Vouchers.Where(row=>(docked is null||Redeemable(row,save.Profile.CurrentSystem,venue,anyContact))&&!NativeJusticeSummons.WithholdsVouchers(account,row.FactionId))
                    .GroupBy(row=>row.Type).SelectMany(type=>type.Take(MaximumIds)))
                    list.Add(new XElement("voucher",new XElement("id",row.FactionId),new XElement("faction_id",row.FactionId),new XElement("type",row.Type),
                        new XElement("value",row.Value),new XElement("qty",row.Quantity),new XElement("active",1),new XElement("redeemValue",row.Value),
                        new XElement("faction",new XElement("id",row.FactionId),new XElement("name",Hex(row.FactionName)))));
                return Xml(new XElement("data",list));
            }
            case VoucherRedeem:
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);
                // STATIC (builder 3441270): "&id=" + the ids joined by ',' (1DF3A20 collects every row of one type), an optional "&factionId=" (the
                // callers seen pass -1, so it is never sent; logged, ignored), "&type=", then the literal "&facilitator=1" when the contact screen's
                // mode (+0x144) is 1 or 2 (callers 1DF36F0, 1DF3A20); never "=0". Captured: one id, no facilitator (6 of 6).
                var idText=NativeProfileData.Field(query,"id");Ids(idText,1);
                var ids=idText.Split(',',StringSplitOptions.RemoveEmptyEntries).Select(part=>ulong.Parse(part,NumberStyles.None,CultureInfo.InvariantCulture)).ToArray();
                var type=Token(query,"type");
                RequireAlive(ledger,save);var market=RequireCommanderAt(save,null);
                var facilitatorText=query.GetValueOrDefault("facilitator");
                // Both contacts screens show voucher/list at this venue. Honour the listed action even when the ordinary screen omits
                // facilitator=1; the confirmed venue, not the UI flag, determines nonlocal redemption and its existing tithe.
                var marketVenue=FacilitatorVenue(account,save.Profile.CurrentSystem,market,facilitatorMarket);
                var venue=marketVenue;
                // 4.5 (section 5): a 337337 commander redeems every voucher docked at any Administrative Contact (station or fleet carrier), with no
                // Interstellar Factors venue, no tithe and no home-system bonus; facilitator=1 and FacilitatorVenue decide nothing for it.
                var anyContact=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
                var log=new Dictionary<string,string?>{["ids"]=idText.Length<=256?idText:idText[..256],["type"]=type,["facilitator"]=facilitatorText??"(absent)",
                    ["factionId"]=query.GetValueOrDefault("factionId"),["system"]=Number(save.Profile.CurrentSystem),["market"]=Number(market),["venue"]=venue??"none"};
                if(anyContact)log["model"]="crime2";
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","voucher.redeem.request","Voucher redemption requested.",log);
                // EVIDENCE (1 of 1, full-20261108-114451): redeeming an id already redeemed answers 200 with all zero (the client logs RedeemVoucher Amount 0), no <crew>, an
                // empty <reputation> and empty <ids>. Only an id that is held is redeemable; a mix of held and unknown ids stays refused.
                if(!ids.Any(id=>ledger.Vouchers.Any(value=>value.FactionId==id&&value.Type==type)))
                {
                    log["reason"]="none-held";
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","voucher.redeem.empty","Nothing to redeem; answered the official empty reply.",log);
                    return Xml(new XElement("data",new XElement("earnings",0),new XElement("credits",save.Snapshot.Credits),new XElement("debt",save.Profile.Debt),
                        new XElement("reputation",""),new XElement("originalValue",0),new XElement("total",0),new XElement("ids","")));
                }
                var rows=ids.Select(id=>ledger.Vouchers.SingleOrDefault(value=>value.FactionId==id&&value.Type==type)
                    ??throw new NativeDataException(404,"No local voucher exists with that identity.")).ToArray();
                // Backstop of the slice 4 omission (L14): voucher/list does not offer a refused claimant's vouchers.
                if(rows.Any(row=>NativeJusticeSummons.WithholdsVouchers(account,row.FactionId)))
                {
                    log["reason"]="summons-refused";
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","voucher.redeem.refused",
                        "A refused summons withholds this faction's vouchers; voucher/list should have hidden them.",log);
                    throw new NativeDataException(409,"This faction withholds your vouchers until the refused summons is cleared.");
                }
                // Captured redemption happened in the issuing system, without a fee. Rows from older state have no IssuerSystem: their FactionId was
                // the system address. Elsewhere only a confirmed facilitator (FacilitatorVenue) redeems, for its tithe; otherwise the voucher stays held.
                // The AX part of a bond row (AxValue, Pilots' Federation work: see AxOnly) is never tithed, and an AX-only row redeems at any docked market.
                long original=0,fee=0,paid=0,axPart=0;
                foreach(var row in rows)
                {
                    var local=IssuedHere(row,save.Profile.CurrentSystem);
                    if(!Redeemable(row,save.Profile.CurrentSystem,venue,anyContact))
                    {
                        // Backstop: voucher/list omits this row at a market without a confirmed facilitator.
                        log["reason"]=facilitatorText=="1"?"facilitator-unconfirmed":"jurisdiction";log["listed"]=marketVenue is null?"false":"true";
                        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","voucher.redeem.refused",
                            "A voucher outside its issuing system needs a confirmed facilitator at the docked market; voucher/list should have hidden it here.",log);
                        throw new NativeDataException(409,"This voucher is redeemable only in its issuing system or at a facilitator.");
                    }
                    var cut=local||anyContact?0:Tithe(Math.Max(0,row.Value-row.AxValue));
                    original=checked(original+row.Value);fee=checked(fee+cut);paid=checked(paid+row.Value-cut);axPart=checked(axPart+Math.Min(row.Value,row.AxValue));
                }
                // Imported NPC crew take floor(share × value) each (PROVEN); earnings = total = value − Σ wages. POLICY (coordinator): at a facilitator
                // the wages are taken from the amount after the tithe.
                var settlement=NativeProfileImport.Voucher(account,paid);
                var credits=checked(save.Snapshot.Credits+settlement.Credited);
                var bond=type=="bond";
                if(bond)RequireFactionIds(factions);
                // Captured: reputation changes at bond redemption, not per kill. EVIDENCE (1 of 1, full-20261108-114451): a bounty redemption adds a flat +15 to the issuer
                // and 0.3 x that to the issuer's aligned superpower (BountyAwardingDelta; the victim side of a bond has no bounty analogue). POLICY: a bond
                // redeemed at a facilitator changes the awarding faction's reputation as one redeemed in its system.
                // POLICY (THG-07): the AX part of a bond row (AxValue) earns no faction reputation; a row of AX bonds only changes no table entry.
                Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
                NativeProfileImport.Pay(account,settlement);
                // Reputation only after the commit: a refused commit leaves the voucher held, and a retry must not apply it twice.
                if(bond)foreach(var row in rows.Where(row=>row.Value>row.AxValue))NativeReputationServices.ApplyBondRedemption(account,row.FactionId,row.Victims);
                // 4.5 (section 5): the issuer need not be present where a 337337 commander redeems, so its superpower is read in its own system.
                if(type=="bounty")foreach(var row in rows.Where(row=>BountyReputation(row.FactionId)))NativeReputationServices.ApplyBountyRedemption(account,row.FactionId,
                    factions.Factions(anyContact?IssuerSystem(row):save.Profile.CurrentSystem)?.FirstOrDefault(value=>value.Id==row.FactionId)?.Superpower??0);
                ledger.Vouchers=ledger.Vouchers.Where(value=>!rows.Any(row=>ReferenceEquals(value,row))).ToList();
                log["originalValue"]=Number(original);log["axValue"]=Number(axPart);log["tithe"]=Number(fee);log["credited"]=Number(settlement.Credited);
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","voucher.redeem.settled","Voucher redemption settled once.",log);
                // Without crew: earnings == total == originalValue and crew is empty. Bonds and bounties: <reputation> with rep = originalValue/20000
                // (PROVEN, four samples incl. one bounty; it is neither the table value nor the delta). INFERENCE (no multi-id or facilitator redemption captured): one
                // reputation item per bond row, originalValue = the vouchers' full value, earnings/total = the credited amount, ids joined by ','.
                var reputation=bond||type=="bounty"?new XElement("reputation",rows.Where(row=>bond||BountyReputation(row.FactionId)).Select(row=>new XElement("item",new XElement("faction",row.FactionId),
                    new XElement("rep",NativeReputationServices.Format(Math.Max(0,row.Value-row.AxValue)/NativeReputationPolicy.Default.RedeemRepDivisor))))):null;
                var crew=new XElement("crew","");
                foreach(var wage in settlement.Wages)
                    crew.Add(new XElement("item",new XElement("id",wage.Member.Id),new XElement("wage",wage.Amount),new XElement("total",wage.Member.TotalWages)));
                return Xml(new XElement("data",new XElement("earnings",settlement.Credited),new XElement("credits",credits),new XElement("debt",save.Profile.Debt),
                    crew,reputation,new XElement("originalValue",original),new XElement("total",settlement.Credited),
                    new XElement("ids",string.Join(",",rows.Select(row=>row.FactionId.ToString(CultureInfo.InvariantCulture))))));
            }
            case Death:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
                // STATIC (client 334925, request builder 3419160): vesselType is ship (1), vehicle (2), humanoid (4) or empty (any other
                // vessel kind); vesselId and vesselOwnerId are omitted when unset; taxi=1 is appended for a taxi. Captured: ship only.
                var vesselType=NativeProfileData.Field(query,"vesselType");
                if(vesselType.Length!=0)vesselType=Token(query,"vesselType");
                if(vesselType is not("ship" or "vehicle" or "humanoid" or ""))throw new NativeDataException(501,"That vessel type is not modelled locally.");
                if(vesselType!="ship")return OffShipDeath(account,ledger,query,body,vesselType,zones,battlesites,now,resolveDestination,organics);
                var vessel=ShipId(query,"vesselId");
                if(ULong(query,"vesselOwnerId")!=account.NativeUserId)throw new NativeDataException(409,"The destroyed vessel is not owned by this commander.");
                var reason=(int)Long(query,"reason",0,1000);
                var killer=query.TryGetValue("npcKillerName",out var name)?HexText(name,"npcKillerName"):"";
                var (killerFaction,killerFactionOmitted)=KillerFaction(query);
                var jurisdiction=query.ContainsKey("jurisdiction")?ULong(query,"jurisdiction"):0;
                var form=Form(body,"factionIds","hostileCmdrIds","friendlyCmdrIds");
                foreach(var value in form.Values)Ids(value,0);
                if(ledger.Death is {} dead)
                {
                    if(dead.VesselType!="ship"||dead.VesselId!=vessel)throw new NativeDataException(409,"The commander is already dead in another vessel.");
                    return DeathReply(save,ship);
                }
                if(vessel!=ship.Id)throw new NativeDataException(409,"The destroyed vessel is not the current vessel.");
                var record=new NativeDeathRecord{VesselId=vessel,Reason=reason,KillerName=killer,KillerFactionId=killerFaction,Jurisdiction=jurisdiction,
                    KillerFactionOmitted=killerFactionOmitted,InventoryLost=BackpackLost(account),LostBounty=Lost(ledger,"bounty"),
                    CargoLost=ship.Cargo.Select(value=>new NativeLostCargo{Commodity=value.Commodity,Quantity=value.Quantity,Value=value.TotalValue}).ToList()};
                Commit(account,save with{Snapshot=save.Snapshot with{Alive=false}});
                // Captured deathReport.vouchersLost: unredeemed vouchers are forfeited on death; so are the active organic sample and unsold analyses.
                // The same value source as trade/list and trade/sell (NativeOrganicServices.Price): the species table, else the stored analyse value.
                record.LostOrganic=NativeOrganicServices.Died(account,organics);
                ledger.Vouchers=[];ledger.Death=record;ledger.Handin=null;ledger.EscapeReceipt=null;
                // 4.5 client text: "ship notoriety is removed automatically upon ship destruction" (crime2 only; the v1 ledger has no notoriety).
                // The crime2 death hook (NativeCrime2Services.Observe) confirms the UCBs after this without raising notoriety on the destroyed ship.
                if(account.NativeCrime2 is {} crime2){crime2.ShipNotoriety.Remove((int)vessel);crime2.NotorietyAt.Remove((int)vessel);}
                var backpack=NativeOnFootLocker.Backpack(account);
                NativeOnFootLocker.ClearBackpack(account); // the suit backpack is gone with the commander
                ledger.LastKill=null;ledger.PendingClean=null;
                // The shadow identity (spec 5.5): destroyed by the system's authority under a cover. On the first report only (a retry returned above); it never throws.
                NativeShadowBroker.Died(account,save,killerFaction,()=>Controller(factions,save),now);
                // OWNER RULE (THG-16): a first death fails the commander's interceptor test missions, in this transaction (a retry returned above).
                NativeMissionServices.CommanderDied(account,now);
                // OWNER RULE (2026-11-21): the destroyed ship's hold and the backpack are lost, and the missions that needed them fail.
                NativeMissionServices.MissionHoldLost(account,ship,now,"ship",death:true);
                NativeMissionServices.MissionItemsLost(account,backpack,now);
                // The balance after a failure penalty (a depot fine for collected units in the lost hold).
                return DeathReply(Current(account),ship);
            }
            case VesselRelease:return Release(account,ledger,method,query,body);
            case Vacant:return VacantLoss(account,ledger,method,query,body,now);
            default:
                // Death confirms pending claims in the observer. Evaluate the same terms on GET and PUT
                // afterwards, while retaining the free rejoin if a detention berth or funds are missing.
                if(ledger.Death is {VesselType:"humanoid",Rejoin:true,Recover:false} walker
                    &&OnFootDetention(account,ledger,walker,justice,resolveDestination) is {} terms)
                    return method=="GET"?RecoverOptions(account,ledger,walker,body,resolveDestination,marketName,terms,factions)
                        :Recover(account,ledger,walker,method,query,body,resolveDestination,terms);
                if(ledger.Death is {Recover:true} detained)
                {
                    if(RecoverBerth(account,ledger,detained,resolveDestination) is not null)
                        return method=="GET"?RecoverOptions(account,ledger,detained,body,resolveDestination,marketName):Recover(account,ledger,detained,method,query,body,resolveDestination);
                    // POLICY: no servable detention berth (or no longer affordable): the death falls back to the rebuy path rather than a 409 dead end.
                    detained.Recover=false;
                }
                // A pending surrender (and no death) is resolved by the handin option of the same resurrect route.
                // A 337337 commander's surrender (crime2/surrender) settles the crime2 record through the same option (Crime2Handin*).
                if(ledger.Death is null&&ledger.Handin is not null&&NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2)
                    return method=="GET"?Crime2HandinOptions(account,ledger,body,marketName,factions,resolveDestination)
                        :Crime2HandinResurrect(account,ledger,method,query,body,resolveDestination,justice,marketName,now);
                if(ledger.Death is null&&ledger.Handin is not null)
                    return method=="GET"?HandinOptions(account,ledger,body,marketName):HandinResurrect(account,ledger,method,query,body);
                if(ledger.Death is null&&ledger.EscapeReceipt is {} receipt&&now>=receipt.Unix&&now-receipt.Unix<=180)
                {
                    var save=Current(account);var ship=CurrentShip(save);
                    if(save.Snapshot.Alive&&save.OnFoot is null&&ship.Id==receipt.ShipId&&ship.Location.Address==receipt.Address
                        &&Docked(ship)==receipt.MarketId&&ship.MarketLocation?.Departing!=true&&save.Snapshot.Location==ship.Location)
                    {
                        // The pod already returned the living commander aboard. Only render the existing free
                        // rejoin wire format. Repeated GET/PUT must never create a death or clear a backpack.
                        var view=new NativeDeathRecord{VesselId=ship.Id,VesselType="humanoid",ReportedVesselId=receipt.LoadoutId,Rejoin=true};
                        if(method!="GET")return Rejoin(account,ledger,view,method,query,body,escaped:true);
                        NativeProfileData.NoBody(body);
                        return RejoinOptions(account,save,ship,view,marketName);
                    }
                }
                // 4.5 prison after a ship death (docs/v2 LAW-AND-DISORDER-RULES.md section 10): a 337337 commander only (legacy never reaches it),
                // decided here at resurrect time (after the death hook confirmed the death system's UCBs), the same pure check for GET and PUT.
                if(Crime2Prison(account,ledger,justice,resolveDestination,rebuyMultiplier) is {} prison)
                    return method=="GET"?ResurrectOptions(account,ledger,query,body,resolveDestination,marketName,rebuyMultiplier,prison,factions)
                        :Rebuy(account,ledger,method,query,body,resolveDestination,now,rebuyMultiplier,prison,marketName);
                return method=="GET"?ResurrectOptions(account,ledger,query,body,resolveDestination,marketName,rebuyMultiplier):Rebuy(account,ledger,method,query,body,resolveDestination,now,rebuyMultiplier);
        }
    }

    /// <summary>
    /// PUT commander/death for a commander who dies outside the ship: in a bay vehicle (vesselType=vehicle), on foot (humanoid) or in
    /// another vessel kind (empty vesselType); taxi=1 is accepted. No off-ship death was captured; the request grammar is STATIC
    /// (builder 3419160) and every consequence is POLICY (COMBAT-ROUTES.md "Death outside the ship"):
    /// <list type="bullet">
    /// <item>The commander dies exactly as in a ship death: Alive=false, a pending death record, vouchers forfeited, a pending surrender
    /// ended. The record names the CURRENT SHIP (it is the vessel resurrect restores), plus the reported type and id for retries.</item>
    /// <item>The ship is not destroyed here, but resurrect is the captured ship-death rebuy unchanged (same options, cost, restored
    /// ship with empty cargo, embarked:true): the client resurrect path is only proven for that shape, and suits are not modelled.</item>
    /// <item>vehicle: the named bay vehicle is lost (not deployed, not piloted; its rebuild was taken at launch and is not refunded).
    /// humanoid / empty: every deployed vehicle of the current ship is stranded and lost the same way. The on-foot state ends.</item>
    /// <item>Never refused for local bookkeeping gaps (an untracked vehicle id, a missing vesselId): a refused death leaves the client
    /// dead while the server says alive, and the following resurrect would be refused. Only another commander's vessel (409) is.</item>
    /// <item>EVIDENCE (official settlement capture 2026-10-31, one on-foot death): a humanoid death while the ship waits outside a station
    /// is answered with shipExcess 0 and empty loadouts, and resurrect offers only "rejoin" (the commander respawns aboard the ship, cost 0,
    /// nothing lost). That death is a <see cref="NativeDeathRecord.Rejoin"/> record (<see cref="RejoinOptions"/>, <see cref="Rejoin"/>).
    /// <item>POLICY (owner decision 2026-10-31, not captured): a humanoid death while the ship is DOCKED at a market (e.g. after a taxi ride to
    /// a settlement), a taxi death included, is a rejoin too: free, ship and cargo unchanged, the commander back aboard at the ship's market, in
    /// the ship's system (the save holds the current vessel in the current system, so it is the commander's system). STATIC (client 334925) for the docked form: the option parser 1D6EFA0 reads "rejoin" and
    /// "rebuy" with the same locations parser 1D3CBE0 (kind 1 / 2; only kind 2 adds a rebuy cost); a location without "ua" must carry "marketId" and
    /// then takes the option's marketId; the reply parser 1D276C0 skips the orbital lift (1D53A70) when that market id is set and docks the ship
    /// there, as for a rebuy. Not exercised live.</item>
    /// <item>EVIDENCE (official capture 2026-11-04, one SRV death): PUT fighter/death for the SRV, then commander/death vesselType=vehicle; the reply had
    /// shipExcess 0 and empty loadouts and resurrect offered only "rejoin" with the waiting ship's ua (the rejoin above, ship unchanged). So a vehicle death
    /// is a rejoin under the same conditions as an on-foot death (POLICY for the docked form, as above); its deathReport.vessel is the vehicle
    /// {type (buggy), name (the hull), id, parent_id (the ship)}.</item>
    /// <item>EVIDENCE (the same capture, one sample): after <c>PUT ship/destroyed/vacant</c> (<see cref="VacantLoss"/>) a humanoid death (reason 14, suit
    /// depletion, no killer fields) was answered shipExcess 0 / empty loadouts and resurrect offered rebuy (free and bundle too, not modelled: POLICY rebuy
    /// only), deathReport.inventoryLost the backpack. POLICY: with the current ship destroyed, an off-ship death never rejoins and never recovers.</item>
    /// <item>EVIDENCE (two samples): the acknowledgement of a vehicle or humanoid death is shipExcess 0 with empty loadouts, the ship lost or not.</item>
    /// <item>POLICY: an empty-type death, a landed ship in another system than the commander, a taxi death with the ship not docked,
    /// and a departing (undocking) ship keep the rebuy path above.</item>
    /// </list>
    /// </summary>
    private static NativeDataReply OffShipDeath(AccountState account,NativeCombatLedger ledger,IReadOnlyDictionary<string,string> query,byte[] body,string vesselType,
        NativeGroundZoneRuns zones,Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? battlesites,long now,HyperspaceDestinationResolver? resolveDestination=null,NativeOrganicsTable? organics=null)
    {
        uint? reported=query.ContainsKey("vesselId")?ShipId(query,"vesselId"):null;
        if(query.ContainsKey("vesselOwnerId")&&ULong(query,"vesselOwnerId")!=account.NativeUserId)
            throw new NativeDataException(409,"The destroyed vessel is not owned by this commander.");
        var taxi=Flag(query,"taxi",required:false);
        var reason=(int)Long(query,"reason",0,1000);
        var killer=query.TryGetValue("npcKillerName",out var name)?HexText(name,"npcKillerName"):"";
        var (killerFaction,killerFactionOmitted)=KillerFaction(query);
        var jurisdiction=query.ContainsKey("jurisdiction")?ULong(query,"jurisdiction"):0;
        var form=Form(body,"factionIds","hostileCmdrIds","friendlyCmdrIds");
        foreach(var value in form.Values)Ids(value,0);
        var save=NativeLaunchbay.Reconcile(Current(account));var ship=CurrentShip(save);
        if(ledger.Death is {} dead)
        {
            // A retry of the same death is answered unchanged; a different death while dead is refused.
            if(dead.VesselType!=vesselType||dead.ReportedVesselId!=reported||dead.VesselId!=ship.Id)
                throw new NativeDataException(409,"The commander is already dead in another vessel.");
            return DeathReply(save,ship,shipLost:vesselType.Length==0&&!dead.Rejoin&&!dead.Recover);
        }
        var gone=ShipGone(ledger,ship);
        // EVIDENCE (settlement captures 2026-10-31, two official cases): an on-foot death while wanted by the settlement's jurisdiction resurrects by
        // "recover" only (detention), not by rejoin; the detaining faction (criminalFaction, deathReport jurisdiction) is the jurisdiction even when the
        // killer belongs to another faction (npcKillerFactionId 200020 in one case). POLICY: it needs a recorded berth to detain the commander at and the
        // credits for the debt (bankruptcy is not modelled); otherwise the death keeps the rejoin/rebuy path, so a commander is never left without an option.
        var crime2=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
        var criminal=vesselType=="humanoid"&&!gone&&(!crime2||account.NativeCrime2 is null)?CriminalFaction(ledger,killerFaction,save.Profile.CurrentSystem):0;
        var recover=criminal!=0&&ledger.LastDock is not null&&save.Snapshot.Credits>=RecoverDebt(ledger,new NativeDeathRecord{CriminalFactionId=criminal},NativeContentBuild.LawAndDisorder(account));
        // POLICY (long-range taxi, TAXI.md): a death away from a ship left in another system puts the commander back with it (NativeTaxiServices.Reunite
        // below), so the rejoin is judged in the ship's system.
        var shipSystem=ship.Location.Address&SystemMask;
        var judged=shipSystem!=save.Profile.CurrentSystem?save with{Profile=save.Profile with{CurrentSystem=shipSystem}}:save;
        var rejoin=!recover&&!gone&&(vesselType=="humanoid"&&RejoinPossible(judged,ship,taxi)||vesselType=="vehicle"&&RejoinPossible(judged,ship,false));
        // INFERENCE (one sample): a death without killer fields after the ship's vacant loss reported the loss's killer name (not its faction).
        // Only a query without the field borrows the name (the one sample had no killer fields); npcKillerFactionId=Invalid is not that case.
        var noKillerFields=!query.ContainsKey("npcKillerFactionId");
        if(killer.Length==0&&noKillerFields&&gone&&ledger.VacantLoss is {} loss)killer=loss.KillerName;
        var inventory=BackpackLost(account);
        var lost=NativeLaunchbay.Entries(save,ship.Id).Where(value=>value.Deployed&&(vesselType!="vehicle"||value.VehicleId==reported)).ToArray();
        // POLICY (GROUND-CONFLICT-ZONES.md "Death in the zone"): a humanoid death on foot at the battlesite of a live zone run forfeits no voucher
        // (EVIDENCE: the official zone death sent no HTTP and the bond row kept growing) and costs the side a death (NativeGroundZone.Death).
        var zone=vesselType=="humanoid"?NativeGroundZone.Locate(account,save,zones,battlesites):null;
        NativeGroundZoneRecord? zoneRecord=null;
        if(zone is {} z){zoneRecord=NativeGroundZone.Record(ledger,z.Run,z.Site,save.Profile.CurrentSystem);NativeGroundZone.Death(zoneRecord,now,zones.Tally(account.NativeUserId,z.Run.Scenario));}
        var candidate=NativeLaunchbay.Pilot(save,null);
        foreach(var entry in lost)candidate=NativeLaunchbay.With(candidate,ship.Id,entry with{Deployed=false,PlayerControlled=false});
        // POLICY: a death aboard a taxi ends the ride (a boarded booking is spent, not refunded); an unboarded booking stays cancellable.
        candidate=candidate with{OnFoot=null,TaxiBooking=candidate.TaxiBooking is {Boarded:true}?null:candidate.TaxiBooking,Snapshot=candidate.Snapshot with{Alive=false}};
        candidate=NativeTaxiServices.Reunite(account,candidate,resolveDestination);
        // A rejoin keeps the ship and its cargo (captured: the respawned ship carried its cargo list and fit unchanged).
        var record=new NativeDeathRecord{VesselId=ship.Id,VesselType=vesselType,ReportedVesselId=reported,Taxi=taxi,Reason=reason,KillerName=killer,
            OnFootCrimeSystem=crime2&&rejoin&&zoneRecord is null?(save.Profile.CurrentSystem&SystemMask):0,
            KillerFactionId=killerFaction,KillerFactionOmitted=killerFactionOmitted,InventoryLost=inventory,Jurisdiction=jurisdiction,LostBounty=zoneRecord is null?Lost(ledger,"bounty"):0,Rejoin=rejoin,Recover=recover,CriminalFactionId=recover?criminal:0,
            CargoLost=rejoin||recover?[]:ship.Cargo.Select(value=>new NativeLostCargo{Commodity=value.Commodity,Quantity=value.Quantity,Value=value.TotalValue}).ToList()};
        Commit(account,candidate);
        // Slice R3 (NativeSrvCargo): a lost SRV's hold and refinery bins go with it.
        foreach(var entry in lost)account.NativeMining?.ForgetVehicle(entry.VehicleId);
        // POLICY: vouchers are forfeited as in a ship death (the captured on-foot death held none: vouchersLost all 0), except in a zone (above).
        // POLICY: unsold organic data goes with the vouchers (exobiology is mostly on foot; a rejoin keeps the ship, not the data).
        if(zoneRecord is null){ledger.Vouchers=[];record.LostOrganic=NativeOrganicServices.Died(account,organics);}
        else zones.Publish(account.NativeUserId,NativeGroundZone.Progress(zoneRecord,now));
        ledger.Death=record;ledger.Handin=null;ledger.EscapeReceipt=null;
        var backpack=NativeOnFootLocker.Backpack(account);
        NativeOnFootLocker.ClearBackpack(account); // the suit backpack is gone with the commander
        ledger.LastKill=null;ledger.PendingClean=null;
        // OWNER RULE (THG-16): an off-ship death fails the interceptor test missions as a ship death does (a retry returned above).
        NativeMissionServices.CommanderDied(account,now);
        // OWNER RULE (2026-11-21): the hold is lost unless the commander rejoins or is recovered with the ship (CargoLost above); a lost hold fails
        // every mission that needed it. A rejoin keeps the ship, its cargo, its passengers and those missions. The backpack is lost on every death.
        if(!rejoin&&!recover)NativeMissionServices.MissionHoldLost(account,ship,now,vesselType.Length==0?"other":vesselType,death:true);
        NativeMissionServices.MissionItemsLost(account,backpack,now);
        // The balance after a failure penalty (a depot fine for collected units in the lost hold).
        return DeathReply(Current(account),ship,shipLost:vesselType.Length==0&&!rejoin&&!recover);
    }

    // ---------------------------------------------------------------- the parked ship destroyed while the commander lives (ship/destroyed/vacant)
    /// <summary>The current ship was destroyed while the commander was away from it (<see cref="VacantLoss"/>): it can only be replaced by a rebuy.</summary>
    internal static bool ShipGone(NativeCombatLedger ledger,NativeShipSnapshot ship)=>!ship.Alive||ledger.VacantLoss is {} loss&&loss.VesselId==ship.Id;
    /// <summary>
    /// PUT ship/destroyed/vacant?cmdrId&amp;vesselId&amp;npcKillerName(hex)&amp;npcKillerFactionId&amp;reason&amp;jurisdiction, no body. EVIDENCE (official capture
    /// 2026-11-04, one sample: the empty ship destroyed by system security while the commander was on foot at a settlement; reason 6, killer the game
    /// constant <c>$ShipName_Military_Independent;</c>): 200 {deathReport:{vessel{type ship,name,id}, location{starsystem{address,name},
    /// jurisdiction{id,name,super}}, deathReason, npcKillerName, killers[{type npc,name,notoriety}], vouchersLost{the nine types, all 0}}}: no deathType,
    /// no npcKillerFactionId (though the query carried one), no cargoLost. The following savegame served the vessel alive:false while the commander stayed
    /// alive on foot; the commander's next death (on foot) offered the rebuy of that ship at the same cost as a ship death.
    /// <para>Local: the ship is marked destroyed (Alive=false) and a <see cref="NativeVacantLoss"/> is recorded; the commander, vouchers, cargo record and
    /// backpack are unchanged (POLICY: vouchers are held by the living commander; the cargo is lost with the ship at the rebuy, which serves it empty). A
    /// retry of the same loss is answered unchanged. Refused (409, nothing changes): a dead commander, or a vessel that is not the current ship. POLICY:
    /// jurisdiction is echoed as the report's id (officially it named the controlling faction of the settlement the query's market id names; no local
    /// map), with name "" and super 0, as in every local deathReport.</para>
    /// </summary>
    private static NativeDataReply VacantLoss(AccountState account,NativeCombatLedger ledger,string method,IReadOnlyDictionary<string,string> query,byte[] body,long now)
    {
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);
        var vessel=ShipId(query,"vesselId");
        var reason=(int)Long(query,"reason",0,1000);
        var killer=query.TryGetValue("npcKillerName",out var name)?HexText(name,"npcKillerName"):"";
        var (killerFaction,_)=KillerFaction(query); // the vacant report never carries the killer faction (EVIDENCE)
        var jurisdiction=query.ContainsKey("jurisdiction")?ULong(query,"jurisdiction"):0;
        RequireAlive(ledger,save);
        var ship=CurrentShip(save);
        if(vessel!=ship.Id)throw new NativeDataException(409,"The destroyed vessel is not the current ship.");
        if(ledger.VacantLoss is {} known&&known.VesselId==vessel&&!ship.Alive)return VacantReply(save,ship,known);
        var loss=new NativeVacantLoss{VesselId=vessel,Reason=reason,KillerName=killer,KillerFactionId=killerFaction,Jurisdiction=jurisdiction};
        var destroyed=ship with{Alive=false};
        var candidate=save with{Snapshot=save.Snapshot with{Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?destroyed:value).ToArray()}};
        Commit(account,candidate);
        ledger.VacantLoss=loss;
        // OWNER RULE (2026-11-21): the destroyed ship's hold and cabins are lost (the rebuy serves it empty): every mission that needed them fails. No
        // PlayerDies follows a vacant loss (the commander lives), so passenger missions fail here too.
        NativeMissionServices.MissionHoldLost(account,ship,now,"vacant",death:false);
        return VacantReply(candidate,destroyed,loss);
    }
    private static NativeDataReply VacantReply(NativeCommanderSave save,NativeShipSnapshot ship,NativeVacantLoss loss)
    {
        var name=Hex(loss.KillerName).ToUpperInvariant();
        return NativeDataReply.Json(new JsonObject{["deathReport"]=new JsonObject
        {
            ["vessel"]=new JsonObject{["type"]="ship",["name"]=ship.Name,["id"]=ship.Id},
            ["location"]=ReportLocation(save,loss.Jurisdiction),["deathReason"]=loss.Reason,["npcKillerName"]=name,
            ["killers"]=loss.KillerName.Length==0?new JsonArray():new JsonArray(new JsonObject{["type"]="npc",["name"]=name,["notoriety"]=0}),
            ["vouchersLost"]=VouchersLost(0,0),
        }});
    }
    /// <summary>The captured vouchersLost object: the nine voucher types; bounties and organic data are held locally.</summary>
    private static JsonObject VouchersLost(long bounty,long organic)=>new(){["survey"]=0,["organic"]=organic,["bounty"]=bounty,["trade"]=0,["salary"]=0,["settlement"]=0,["codex"]=0,
        ["powerplay"]=0,["scannable"]=0};
    private static JsonObject ReportLocation(NativeCommanderSave save,ulong jurisdiction)=>new()
    {
        ["starsystem"]=new JsonObject{["address"]=save.Profile.CurrentSystem,["name"]=SystemName(save)},
        ["jurisdiction"]=new JsonObject{["id"]=jurisdiction,["name"]="",["super"]=0},
    };
    internal const int MaximumInventoryLost=256;
    /// <summary>
    /// deathReport.inventoryLost: what the suit backpack held when the commander died. EVIDENCE (one on-foot death): [{id, quantity}] of the backpack
    /// consumables with a quantity above 0 (a row the client had reported used up to 0 was not listed), absent when nothing was held (two deaths with an
    /// empty backpack). POLICY: every backpack list (items, components, consumables, datas, in that order) contributes, bounded.
    /// </summary>
    private static List<NativeLostItem> BackpackLost(AccountState account)
    {
        var pack=NativeOnFootLocker.Backpack(account);var output=new List<NativeLostItem>();
        foreach(var list in NativeOnFootLocker.Lists)
            foreach(var row in pack[list]!.AsArray().OfType<JsonObject>())
            {
                var id=NativeOnFootLocker.Id(row);var quantity=NativeOnFootLocker.Quantity(row);
                if(id!=0&&quantity>0&&output.Count<MaximumInventoryLost)output.Add(new(){Id=id,Quantity=quantity});
            }
        return output;
    }

    // ---------------------------------------------------------------- detention after a wanted on-foot death (recover, impound)
    /// <summary>
    /// The recover cost. EVIDENCE (two official recovers, settlement captures 2026-10-31; criminalDebt of the GET option = journal Resurrect Cost = the
    /// credits taken by the PUT): on-foot crimes only: exactly the jurisdiction's outstanding fines + bounties (500+250+500+100+250+250+250+2x1000 =
    /// 4100), the ship not impounded but delivered to the detention station (isHot false, lastMarketId the detention megaship, the commander embarked
    /// there); with a ship crime (the docking trespass) among them: those fines + bounties (5000) + <see cref="ImpoundedRecoverFee"/> (55000), the ship
    /// impounded (isHot true; its release a separate crime/vessel/release of <see cref="ImpoundFee"/>). Other factions' rows are neither charged nor settled.
    /// </summary>
    /// <param name="lawAndDisorder">A 337337 commander (<see cref="NativeContentBuild.LawAndDisorder(AccountState)"/>): 4.5 has no impound fee
    /// (docs/v2 LAW-AND-DISORDER-RULES.md section 10), so the ship is never impounded and the fee is never added. Legacy (default) unchanged.</param>
    internal static long RecoverDebt(NativeCombatLedger ledger,NativeDeathRecord dead,bool lawAndDisorder=false)=>
        CriminalRow(ledger,dead) is {} row?Math.Min(MaximumCredits,row.Value+(RecoverImpounds(ledger,dead,lawAndDisorder)?ImpoundedRecoverFee:0)):0;
    /// <summary>EVIDENCE amount (one sample: 55000 - 5000 of crimes). INFERENCE: a fixed fee, charged only when the detention impounds the ship (owner
    /// rule: the ship carries a crime flag). It is not the release fee and has no ratio to the impounded ship's value, sale
    /// value or rebuy, so it is not derived from the ship.</summary>
    internal const long ImpoundedRecoverFee=50_000;
    /// <summary>Whether the detention impounds the ship: a ship crime is recorded against the detaining faction (owner rule, INFERENCE from two cases).
    /// A 337337 commander's ship is never impounded (4.5: "no impound fee any more").</summary>
    internal static bool RecoverImpounds(NativeCombatLedger ledger,NativeDeathRecord dead,bool lawAndDisorder=false)=>!lawAndDisorder&&CriminalRow(ledger,dead) is {ShipCrime:true};
    /// <summary>The detaining faction of a recover record: <see cref="NativeDeathRecord.CriminalFactionId"/>, or the killer faction in older records.</summary>
    internal static ulong Criminal(NativeDeathRecord dead)=>dead.CriminalFactionId!=0?dead.CriminalFactionId:dead.KillerFactionId;
    private static NativeBounty? CriminalRow(NativeCombatLedger ledger,NativeDeathRecord dead)
    {
        var id=Criminal(dead);
        return id==0?null:ledger.Bounties.FirstOrDefault(value=>value.FactionId==id);
    }
    /// <summary>A row the commander is wanted on: a bounty is recorded (fines alone are not "wanted"; older rows count as bounties).</summary>
    internal static bool Wanted(NativeBounty row)=>row.Value>row.Fines;
    /// <summary>
    /// The faction that detains the commander after an on-foot death, or 0 (no recover). The official server resolved it from the death's
    /// "jurisdiction" (EVIDENCE: the settlement's MarketID, 3878720512 / 3868052224 in the two cases), which the local data cannot map to an owner.
    /// POLICY: the killer's faction when the commander is wanted by it (the first case), else the jurisdiction of the latest adjudicated crime when it was
    /// committed in the current system and the commander is still wanted by it (the second case's killer, 200020, held no row). Fines only: no detention (POLICY).
    /// </summary>
    internal static ulong CriminalFaction(NativeCombatLedger ledger,ulong killerFaction,ulong currentSystem)
    {
        bool WantedBy(ulong id)=>id!=0&&ledger.Bounties.Any(value=>value.FactionId==id&&Wanted(value));
        if(WantedBy(killerFaction))return killerFaction;
        return ledger.LastCrime is {} last&&last.System==(currentSystem&SystemMask)&&WantedBy(last.FactionId)?last.FactionId:0;
    }
    private sealed record FootTerms(RebuyBerth Berth,ulong Jurisdiction,bool Power,long Debt,ulong System);

    private static FootTerms? OnFootDetention(AccountState account,NativeCombatLedger ledger,NativeDeathRecord dead,
        JusticeSettings? justice,HyperspaceDestinationResolver resolveDestination)
    {
        if(justice is {Crime2Prison:false}||dead.OnFootCrimeSystem==0||ledger.LastDock is null||
            NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2||account.NativeCrime2 is not {} laws)return null;
        // The request's jurisdiction is a market id. Prefer a wanted killer faction, then the largest
        // local bounty. A fine alone cannot detain. Keep faction and Power namespaces separate.
        var here=dead.OnFootCrimeSystem;
        var first=laws.Factions.Select(pair=>(Id:pair.Key,Entry:pair.Value,Power:false))
            .Concat(laws.Powers.Select(pair=>(Id:pair.Key,Entry:pair.Value,Power:true)))
            .Where(x=>x.Id!=0&&x.Entry.Bounty>0&&(x.Entry.Systems.Contains(here)||!x.Power&&x.Id==dead.KillerFactionId))
            .OrderByDescending(x=>!x.Power&&x.Id==dead.KillerFactionId).ThenByDescending(x=>x.Entry.Bounty)
            .ThenBy(x=>x.Power).ThenBy(x=>x.Id).FirstOrDefault();
        if(first.Entry is null)return null;
        var debt=checked(first.Entry.Fine+first.Entry.Bounty+laws.PilotsFed);
        var save=Current(account);
        if(save.Snapshot.Credits<0||debt>(ulong)save.Snapshot.Credits||save.Snapshot.CurrentVesselId!=dead.VesselId)return null;
        var berth=RebuyBerths(account,save,ledger,CurrentShip(save),resolveDestination).FirstOrDefault();
        if(berth is null||!BerthServable(account,save,berth,resolveDestination))return null;
        return new(berth,first.Id,first.Power,(long)debt,here);
    }

    /// <summary>The detention berth when recover can still complete: the first rebuy berth, its system servable, the debt affordable; else null.</summary>
    private static RebuyBerth? RecoverBerth(AccountState account,NativeCombatLedger ledger,NativeDeathRecord dead,HyperspaceDestinationResolver resolveDestination)
    {
        var save=Current(account);
        if(save.Snapshot.Credits<RecoverDebt(ledger,dead,NativeContentBuild.LawAndDisorder(account))||save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==dead.VesselId) is not {} ship)return null;
        var berth=RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault();
        if(berth is null)return null;
        if(berth.System==save.Profile.CurrentSystem)return berth;
        try{return resolveDestination(account,berth.System,out _)?berth:null;}
        catch(NativeDataException){return null;}
    }
    /// <summary>POLICY impound release fee: 10 % of the ship's value (hull and modules). EVIDENCE: the official fee was a tenth of the ship type's full
    /// list price (the bundle-owned hull is valued 0 in its document, so the official base is not the served value).</summary>
    internal static long ImpoundFee(NativeShipSnapshot ship)=>Math.Max(1,(long)Math.Min((ulong)MaximumCredits,NativeStationModel.ShipValue(ship)/10));
    /// <summary>
    /// GET resurrect after a wanted on-foot death. EVIDENCE shape: options holds only "recover" {name, cause "", locations [the detention station: name,
    /// criminalDebt, marketId, factionId, systemAddress, systemKey, multipliers 1], ship null, loadout (the suit), detained true, criminalFaction {id, name},
    /// criminalDebt, systemAddress, systemKey, marketId}; reason "death"; deathReport crime {wanted, detained}, deathType 3. POLICY: the detention station is
    /// the first rebuy berth (the official one was a detention facility in a nearby system; pack stations carry no docked frame to place one), the suit
    /// loadout null (suits are not modelled), factionId the system address as for the rebuy locations.
    /// </summary>
    private static NativeDataReply RecoverOptions(AccountState account,NativeCombatLedger ledger,NativeDeathRecord dead,byte[] body,HyperspaceDestinationResolver resolveDestination,
        MarketNameResolver? marketName,FootTerms? terms=null,INativeFactionDirectory? factions=null)
    {
        NativeProfileData.NoBody(body);var save=Current(account);var ship=CurrentShip(save);RequireDeathVessel(dead,ship);
        var berth=terms?.Berth??RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault()??throw new NativeDataException(409,"No detention location is known.");
        var system=berth.System;var key=SystemKey(save,system);var debt=terms?.Debt??RecoverDebt(ledger,dead,NativeContentBuild.LawAndDisorder(account));var criminal=terms?.Jurisdiction??Criminal(dead);
        var faction=terms is null?ledger.Bounties.FirstOrDefault(value=>value.FactionId==criminal):null;
        var native=terms is {Power:false}?factions?.Factions(terms.System)?.FirstOrDefault(f=>f.Id==criminal):null;
        var name=faction?.FactionName??native?.Name??"";
        var options=new JsonObject{["recover"]=new JsonObject
        {
            ["name"]="recover",["cause"]="",
            ["locations"]=new JsonArray(new JsonObject{["name"]=MarketName(marketName,system,berth.MarketId),["criminalDebt"]=debt,["marketId"]=berth.MarketId,["factionId"]=system,
                ["systemAddress"]=system,["systemKey"]=key,["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=1,["newCommanderMultiplier"]=1,
                ["discountMultiplier"]=1}),
            ["ship"]=null,["loadout"]=null,["detained"]=true,["criminalFaction"]=new JsonObject{["id"]=criminal,["name"]=name},
            ["criminalDebt"]=debt,["systemAddress"]=system,["systemKey"]=key,["marketId"]=berth.MarketId,
        }};
        var report=new JsonObject
        {
            ["vessel"]=new JsonObject{["type"]=dead.VesselType,["name"]="",["id"]=dead.ReportedVesselId},
            ["location"]=new JsonObject{["starsystem"]=new JsonObject{["address"]=save.Profile.CurrentSystem,["name"]=SystemName(save)},
                ["jurisdiction"]=new JsonObject{["id"]=criminal,["name"]=name,["super"]=faction?.Superpower??native?.Superpower}},
            ["crime"]=new JsonObject{["wanted"]=true,["detained"]=true},["deathType"]=3,["deathReason"]=dead.Reason,
            ["vouchersLost"]=VouchersLost(dead.LostBounty,dead.LostOrganic),
        };
        return NativeDataReply.Json(new JsonObject{["cargoInsurancePayout"]=0,["cargoInsuranceQuantity"]=0,["options"]=options,["npccrew"]=new JsonArray(),
            ["loanCeiling"]=save.Profile.LoanCeiling,["storedShips"]=new JsonArray(),["reason"]="death",["deathReport"]=report,["commanderAlive"]=false});
    }
    /// <summary>
    /// PUT resurrect?type=recover&amp;marketId (body &amp;modules=&amp;npcCrew=&amp;activeNpcCrew=). EVIDENCE (two official recovers): 200 {result OK, bankrupt
    /// false, credits (minus the criminalDebt), debt, location (the detention station frame), lastStationId, lastSystemAddress, factionId, systemKey,
    /// legalStates (the rows left: the detaining faction's fines and bounties are settled), legacyFines [], embarked false, ship (isImpounded false)}.
    /// After a ship crime the ship document is isHot true and the transfer list then shows it impounded with an impoundReleaseFee, cleared by
    /// crime/vessel/release; after on-foot crimes only it is isHot false, lastMarketId the detention station, and the commander later embarked it there
    /// (no impound, no fee). POLICY: the commander stands on foot at the detention station and the ship is berthed there in both cases (officially an
    /// impounded ship stayed where it landed: the save keeps the commander with the current vessel, so a ship stranded elsewhere is not representable);
    /// the release fee is <see cref="ImpoundFee"/>. Unaffordable: 409 without change.
    /// </summary>
    private static NativeDataReply Recover(AccountState account,NativeCombatLedger ledger,NativeDeathRecord dead,string method,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,FootTerms? terms=null)
    {
        NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);RequireDeathVessel(dead,ship);
        if(Token(query,"type")!="recover")throw new NativeDataException(409,"Only the recover option is offered after a wanted death.");
        var market=ULong(query,"marketId");
        var form=Form(body,"modules","npcCrew","activeNpcCrew");
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var berth=terms?.Berth??RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault();
        if(berth is null||berth.MarketId!=market)throw new NativeDataException(409,"The recover market is not the offered detention location.");
        var debt=terms?.Debt??RecoverDebt(ledger,dead,NativeContentBuild.LawAndDisorder(account));
        if(save.Snapshot.Credits<debt)throw new NativeDataException(409,"Insufficient credits to settle the criminal debt.");
        var system=berth.System;var key=SystemKey(save,system);
        NativeSystemMetadata? metadata=save.SystemMetadata;
        if(system!=save.Profile.CurrentSystem&&!resolveDestination(account,system,out metadata))
            throw new NativeDataException(409,"No starsystem document is available for the detention location.");
        var credits=save.Snapshot.Credits-debt;var impound=RecoverImpounds(ledger,dead,NativeContentBuild.LawAndDisorder(account));var criminal=Criminal(dead);
        var kept=ship with{Location=berth.Location,MarketLocation=new(market),LastLocation=berth.Location,LastMarketLocation=new(market)};
        var impounds=save.Impounds.Where(pair=>pair.Key!=ship.Id).ToDictionary();
        if(impound)impounds[ship.Id]=ImpoundFee(ship);
        var candidate=save with
        {
            Snapshot=save.Snapshot with{Alive=true,Credits=credits,Location=berth.Location,Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?kept:value).ToArray()},
            Profile=save.Profile with{CurrentSystem=system,CurrentSystemKey=key},SystemMetadata=metadata?.Address==system?metadata:null,
            // The commander stands on foot in the suit it died in; a death request without vesselId names no suit, so no on-foot state is written
            // (a loadout id 0 is invalid) and the commander is served aboard state at the berth.
            OnFoot=dead.ReportedVesselId is {} suit and not 0?new NativeOnFoot(ship.Id,suit):null,Impounds=impounds,
        };
        Commit(account,candidate);
        if(terms is not null&&account.NativeCrime2 is {} crime2)
        {
            (terms.Power?crime2.Powers:crime2.Factions).Remove(terms.Jurisdiction);
            crime2.PilotsFed=0;
        }
        else ledger.Bounties=ledger.Bounties.Where(value=>value.FactionId!=criminal).ToList();
        ledger.Death=null;NativeOnFootLocker.ClearBackpack(account);
        // S14 (docs/v2/V2-CONTENT.md): 4.5 has no hot ships; a 337337 commander's ship document never reads hot.
        var document=ShipDocument(candidate,kept);document["isHot"]=impound&&!NativeContentBuild.LawAndDisorder(account);document["isImpounded"]=false;
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=credits,["debt"]=candidate.Profile.Debt,["location"]=NativeLocationStringCodec.Format(berth.Location),
            ["lastStationId"]=market,["lastSystemAddress"]=system,["factionId"]=system,["systemKey"]=key,["legalStates"]=LegalStates(account,"recover"),
            ["legacyFines"]=new JsonArray(),["embarked"]=false,["ship"]=document,["loadout"]=null,
        });
    }
    /// <summary>
    /// PUT crime/vessel/release?vesselId&amp;cost (no body). EVIDENCE: 200 &lt;data&gt;&lt;credits/&gt;&lt;debt/&gt;&lt;/data&gt;, the balance down by exactly the cost,
    /// which equals the ship's impoundReleaseFee; the ship is released (the following transfer and ship documents show isImpounded false). A cost
    /// that differs from the fee, a ship that is not impounded or an unaffordable fee is 409 without change.
    /// </summary>
    private static NativeDataReply Release(AccountState account,NativeCombatLedger ledger,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Current(account);RequireAlive(ledger,save);
        var vessel=ShipId(query,"vesselId");var cost=Long(query,"cost",0,MaximumCredits);
        if(!save.Impounds.TryGetValue(vessel,out var fee))throw new NativeDataException(409,"The vessel is not impounded.");
        if(cost!=fee)throw new NativeDataException(409,"The release cost differs from the impound fee.");
        if(save.Snapshot.Credits<fee)throw new NativeDataException(409,"Insufficient credits to release the vessel.");
        var candidate=save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-fee},Impounds=save.Impounds.Where(pair=>pair.Key!=vessel).ToDictionary()};
        Commit(account,candidate);
        return Xml(new XElement("data",new XElement("credits",candidate.Snapshot.Credits),new XElement("debt",candidate.Profile.Debt)));
    }

    /// <summary>
    /// Whether an on-foot death resurrects by rejoin: a landed (undocked) ship in the commander's system and no taxi (EVIDENCE), or a ship docked at
    /// a market, taxi or not (POLICY, see <see cref="OffShipDeath"/>). The save invariant keeps the current vessel in the current system; the system
    /// test only guards older or imported states.
    /// </summary>
    private static bool RejoinPossible(NativeCommanderSave save,NativeShipSnapshot ship,bool taxi)
    {
        var system=ship.Location.Address&SystemMask;var here=save.Profile.CurrentSystem&SystemMask;
        return ship.MarketLocation switch
        {
            null=>!taxi&&system==here,
            {Departing:false}=>system==here,
            _=>false,
        };
    }

    /// <summary>Records the last market the current vessel is docked at, so a later death has a rebuy location. Never throws.</summary>
    internal static void Observe(AccountState account)
    {
        if(account.NativeSave?.Snapshot is not {} snapshot)return;
        // A save installed alive (e.g. an import) ends any pending death; the death route commits Alive=false.
        if(snapshot.Alive&&account.NativeCombat.Death is not null)account.NativeCombat.Death=null;
        var ship=snapshot.Vessels.FirstOrDefault(value=>value.Id==snapshot.CurrentVesselId);
        // Only a confirmed docked record is a berth: a departing one carries the undock pose, and a dead commander keeps the old berth.
        if(ship?.MarketLocation is not {Departing:false} market||account.NativeCombat.Death is not null)return;
        if(account.NativeCombat.LastDock is {} dock&&dock.MarketId==market.MarketId&&dock.Location==ship.Location)return;
        account.NativeCombat.LastDock=new(){MarketId=market.MarketId,Location=ship.Location};
    }

    /// <summary>
    /// Captured: rebuy cost == ship.excess + each fitted non-fixed module's excess (5 % of hull and module value, rounded up per item).
    /// Fixed slots (cockpit, cargo hatch) carry no excess in the capture and are excluded, as from the modules= list and death loadouts.
    /// </summary>
    internal static long RebuyCost(NativeShipSnapshot ship)=>checked((long)(ship.Excess+ship.Modules.Aggregate(0UL,(sum,slot)=>checked(sum+(slot.Module?.Excess??0)))));
    /// <summary>Local policy: <see cref="KillValuePerRank"/> × (rank+1), for bounties and bonds alike.</summary>
    internal static long Reward(int rank)=>KillValuePerRank*(Math.Clamp(rank,0,8)+1);

    private static NativeDataReply ResurrectOptions(AccountState account,NativeCombatLedger ledger,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,MarketNameResolver? marketName,Func<AccountState,double>? rebuyMultiplier=null,PrisonTerms? prison=null,
        INativeFactionDirectory? factions=null)
    {
        NativeProfileData.NoBody(body);var save=Current(account);var ship=CurrentShip(save);
        var dead=ledger.Death??throw new NativeDataException(409,"The commander is alive.");
        RequireDeathVessel(dead,ship);
        if(dead.Rejoin)return RejoinOptions(account,save,ship,dead,marketName);
        // A prison offers exactly one location, the detention berth: the first rebuy berth (Crime2Prison), so a client that ignores the detention
        // members sees a plain rebuy of the same ship at the same market.
        var berths=prison is null?RebuyBerths(account,save,ledger,ship,resolveDestination):[prison.Berth];
        // An options object without a rebuy entry makes the client log out of the rescue screen (observed live).
        if(berths.Count==0)throw new NativeDataException(409,"No local rebuy location is known: no recorded berth, docked vessel or previous market.");
        // Powerplay S2 controlled_rebuy (NativePowerplayRewards): EVIDENCE the captured location rows carry powerMultiplier (1 in every capture);
        // INFERRED the client multiplies the rebuy by it. The same multiplier prices the charge (Rebuy), so shown and charged agree.
        var power=Math.Round(rebuyMultiplier?.Invoke(account)??1,4);
        var cost=NativePowerplayRewards.Apply(RebuyCost(ship),power);var options=new JsonObject();
        var debt=prison?.Debt??0;
        var locations=new JsonArray();
        foreach(var berth in berths)
        {
            var system=berth.System;
            locations.Add(new JsonObject{["name"]=MarketName(marketName,system,berth.MarketId),["criminalDebt"]=debt,["marketId"]=berth.MarketId,["factionId"]=system,
                ["systemAddress"]=system,["systemKey"]=SystemKey(save,system),["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=power,
                // A prison loan (PrisonTerms.Loan) covers the shortfall in the PUT: not bankrupt (INFERENCE, LIVE-TEST: the client then offers the rebuy).
                ["newCommanderMultiplier"]=1,["discountMultiplier"]=1,["bankrupt"]=(prison is null?save.Snapshot.Credits:SaturatingAdd(save.Snapshot.Credits,prison.Loan))
                    <(prison is null?cost:SaturatingAdd(cost,debt))});
        }
        var first=berths[0];
        // EVIDENCE: after a vacant loss the option's ship (the replacement) is alive:true although the save holds the vessel destroyed.
        var replacement=ShipDocument(save,ship);replacement["alive"]=true;
        var rebuy=new JsonObject{["name"]="rebuy",["cause"]="",["locations"]=locations,["ship"]=replacement,["loadout"]=null};
        JsonObject? crime=null;
        if(prison is not null)
        {
            // INFERENCE (no 337337 death captured; LIVE-TEST): the detention members of the captured on-foot recover option (detained, criminalFaction,
            // criminalDebt; deathReport crime {wanted, detained}) on the rebuy option, which carries the ship. The client texts resurrect_detentionfacility*
            // ("Criminal warrants were detected on your ship before its destruction") show the 4.5 rebuy screen has a detention form.
            var named=factions?.Factions(save.Profile.CurrentSystem)?.FirstOrDefault(value=>value.Id==prison.Jurisdiction);
            rebuy["detained"]=true;rebuy["criminalFaction"]=new JsonObject{["id"]=prison.Jurisdiction,["name"]=named?.Name??""};
            crime=new JsonObject{["wanted"]=true,["detained"]=true};
            PrisonLog("crime2.prison.offer","A 337337 death is detained: the rebuy is offered at the detention berth with the crime debt.",prison,dead);
        }
        rebuy["criminalDebt"]=debt;rebuy["systemAddress"]=first.System;rebuy["systemKey"]=SystemKey(save,first.System);rebuy["marketId"]=first.MarketId;
        options["rebuy"]=rebuy;
        if(prison is null&&save.Snapshot.Credits<cost&&FreeShipCandidate(account,save,ship,first,save.SystemMetadata) is {} candidate)
        {
            // EVIDENCE: options.free has the rebuy option's shape and holds a zero-value starter ship. Offered at the same stations as the rebuy.
            var free=rebuy.DeepClone().AsObject();free["name"]="free";
            foreach(var row in free["locations"]!.AsArray())row!["bankrupt"]=false;
            free["ship"]=ShipDocument(candidate,CurrentShip(candidate));
            options["free"]=free;
        }
        return NativeDataReply.Json(new JsonObject{["cargoInsurancePayout"]=0,["cargoInsuranceQuantity"]=0,["options"]=options,["npccrew"]=new JsonArray(),
            ["loanCeiling"]=save.Profile.LoanCeiling,["storedShips"]=StoredShips(save,ship,marketName),["reason"]="death",
            ["deathReport"]=DeathReport(save,dead,ReportVessel(account,save,ship,dead),crime),["commanderAlive"]=false});
    }
    private static long SaturatingAdd(long a,long b)=>a>=MaximumCredits-b?MaximumCredits:a+b;
    /// <summary>
    /// deathReport.vessel. EVIDENCE: a ship death names the ship {type ship, name, id}; an on-foot death the suit loadout {humanoid, suit name, loadout id};
    /// a vehicle death the vehicle {type (its document type, buggy for an SRV), name (the hull), id, parent_id (the ship)}. An untracked vehicle id keeps
    /// the shape with type "buggy" and name "" (POLICY: fighters report as the pilot's ship death, so a commander/death vehicle is an SRV). Older
    /// records and an empty-type death name the ship.
    /// </summary>
    private static JsonObject ReportVessel(AccountState account,NativeCommanderSave save,NativeShipSnapshot ship,NativeDeathRecord dead)
    {
        switch(dead.VesselType)
        {
            case "humanoid":
                var suit=SuitLoadout(account,save,dead,ship);
                return new JsonObject{["type"]="humanoid",["name"]=suit?["name"]?.GetValue<string>()??"",["id"]=dead.ReportedVesselId??0};
            case "vehicle":
                var entry=NativeLaunchbay.Entries(save,ship.Id).FirstOrDefault(value=>value.VehicleId==dead.ReportedVesselId);
                var loadout=entry is null?null:NativeLaunchbay.Find(entry.Template,entry.Variant);
                return new JsonObject{["type"]=loadout?.Kind??NativeLaunchbay.Buggy,["name"]=loadout?.Hull??"",["id"]=dead.ReportedVesselId??0,["parent_id"]=ship.Id};
            default:return new JsonObject{["type"]="ship",["name"]=ship.Name,["id"]=ship.Id};
        }
    }

    private static JsonArray StoredShips(NativeCommanderSave save,NativeShipSnapshot ship,MarketNameResolver? marketName)
    {
        var stored=new JsonArray();
        foreach(var other in save.Snapshot.Vessels.Where(value=>value.Id!=ship.Id&&value.MarketLocation is not null))
            stored.Add(new JsonObject{["id"]=other.Id,["name"]=other.Name,["value"]=SaleValue(other),["marketId"]=other.MarketLocation!.MarketId,
                ["market"]=MarketName(marketName,other.Location.Address&SystemMask,other.MarketLocation.MarketId),
                ["starSystem"]=Name(save,other.Location.Address),["liveryName"]="",["isHot"]=false,["bundleId"]=null});
        return stored;
    }

    /// <summary>
    /// The GET resurrect deathReport. EVIDENCE key order (three official deaths 2026-11-04): vessel, location, deathType (3), deathReason, npcKillerName,
    /// npcKillerFactionId (only when the death query carried one: absent after the on-foot death without killer fields), killers, vouchersLost, then
    /// inventoryLost (<see cref="BackpackLost"/>) when the backpack held anything. cargoLost (an earlier capture, with cargo aboard) sits before
    /// vouchersLost; INFERENCE: it is left out when nothing was lost (all three 2026-11-04 reports had no key and no cargo).
    /// </summary>
    /// <param name="crime">A 337337 prison (<see cref="Crime2Prison"/>): the recover report's crime member, after location as captured there; null otherwise.</param>
    private static JsonObject DeathReport(NativeCommanderSave save,NativeDeathRecord dead,JsonObject vessel,JsonObject? crime=null)
    {
        var name=Hex(dead.KillerName).ToUpperInvariant();
        var report=new JsonObject{["vessel"]=vessel,["location"]=ReportLocation(save,dead.Jurisdiction)};
        if(crime is not null)report["crime"]=crime;
        report["deathType"]=3;report["deathReason"]=dead.Reason;report["npcKillerName"]=name;
        if(!dead.KillerFactionOmitted)report["npcKillerFactionId"]=dead.KillerFactionId;
        report["killers"]=dead.KillerName.Length==0?new JsonArray():new JsonArray(new JsonObject{["type"]="npc",["name"]=name,["notoriety"]=0});
        if(dead.CargoLost.Count!=0)
        {
            var cargo=new JsonArray();
            foreach(var row in dead.CargoLost)cargo.Add(new JsonObject{["commodity"]=row.Commodity,["qty"]=row.Quantity,["value"]=row.Value,["cargoInsurance"]=0});
            report["cargoLost"]=cargo;
        }
        report["vouchersLost"]=VouchersLost(dead.LostBounty,dead.LostOrganic);
        if(dead.InventoryLost.Count!=0)
            report["inventoryLost"]=new JsonArray(dead.InventoryLost.Select(row=>(JsonNode)new JsonObject{["id"]=row.Id,["quantity"]=row.Quantity}).ToArray());
        return report;
    }

    // ---------------------------------------------------------------- on-foot death: rejoin (respawn aboard the ship)
    /// <summary>
    /// GET resurrect after a <see cref="NativeDeathRecord.Rejoin"/> death. EVIDENCE (one official on-foot death, 2026-10-31): options holds only
    /// "rejoin" {name, cause "", locations [{name (system name), criminalDebt, factionId 0, ua (the ship's frame), systemAddress, systemKey, the five
    /// multipliers}] (no marketId, no bankrupt), ship (the full ship, location {type ua, ua, landed, system, systemName}), loadout null, criminalDebt,
    /// systemAddress, systemKey, ua}; deathReport.vessel is the suit loadout {humanoid, suit name, loadout id}.
    /// <para>Respawn place: the official reply named the ship's own landed touchdown frame with landed:true, yet the client respawned the
    /// commander aboard the ship in ORBIT of that body: it sent the touchdown point pushed out to ~1.19x its distance from the body centre as the
    /// PUT ua, and its post-resurrect journal Location had no latitude/longitude, followed by ApproachBody. STATIC (client 334925): the resurrect
    /// reply parser 1D276C0 sends a ship (not loadout) respawn whose selected location has no marketId through 1D53A70, which asks a world
    /// service (vtable +0xC0) to move the frame with factor 1.2f before spawning. So the orbital placement is the client's own; the local
    /// design wish (stay landed at the touchdown spot) cannot be served by any reply field: the landed frame is served exactly as official.</para>
    /// </summary>
    private static NativeDataReply RejoinOptions(AccountState account,NativeCommanderSave save,NativeShipSnapshot ship,NativeDeathRecord dead,MarketNameResolver? marketName)
    {
        var system=ship.Location.Address&SystemMask;var ua=NativeLocationStringCodec.Format(ship.Location);var key=SystemKey(save,system);
        JsonObject options;
        if(Docked(ship) is {} market)
        {
            // POLICY docked form (static, see OffShipDeath): the rebuy location shape without bankrupt, and the option's marketId instead of ua.
            var location=new JsonObject{["name"]=MarketName(marketName,system,market),["criminalDebt"]=0,["marketId"]=market,["factionId"]=0,["systemAddress"]=system,
                ["systemKey"]=key,["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=1,["newCommanderMultiplier"]=1,["discountMultiplier"]=1};
            options=new JsonObject{["rejoin"]=new JsonObject{["name"]="rejoin",["cause"]="",["locations"]=new JsonArray(location),
                ["ship"]=ShipDocument(save,ship),["loadout"]=null,["criminalDebt"]=0,["systemAddress"]=system,["systemKey"]=key,["marketId"]=market}};
        }
        else
        {
            var location=new JsonObject{["name"]=Name(save,system),["criminalDebt"]=0,["factionId"]=0,["ua"]=ua,["systemAddress"]=system,["systemKey"]=key,
                ["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=1,["newCommanderMultiplier"]=1,["discountMultiplier"]=1};
            options=new JsonObject{["rejoin"]=new JsonObject{["name"]="rejoin",["cause"]="",["locations"]=new JsonArray(location),
                ["ship"]=RejoinShip(save,ship),["loadout"]=null,["criminalDebt"]=0,["systemAddress"]=system,["systemKey"]=key,["ua"]=ua}};
        }
        var vessel=ReportVessel(account,save,ship,dead);
        return NativeDataReply.Json(new JsonObject{["cargoInsurancePayout"]=0,["cargoInsuranceQuantity"]=0,["options"]=options,["npccrew"]=new JsonArray(),
            ["loanCeiling"]=save.Profile.LoanCeiling,["storedShips"]=StoredShips(save,ship,marketName),["reason"]="death",
            ["deathReport"]=DeathReport(save,dead,vessel),["commanderAlive"]=false});
    }

    /// <summary>
    /// PUT resurrect?type=rejoin&amp;ua=&lt;frame&gt; (body &amp;modules=&amp;npcCrew=&amp;activeNpcCrew=, all empty in the capture). EVIDENCE: 200
    /// {result OK, bankrupt false, credits (unchanged: journal Resurrect Cost 0), debt, location (the ship's frame, not the client's ua),
    /// lastStationId (= the death's jurisdiction value: for an on-foot death it named the settlement), lastSystemAddress, factionId (1 in the
    /// only sample, meaning unknown; the parser 1D276C0 does not read it), systemKey, legalStates, legacyFines, embarked true, ship (unchanged),
    /// loadout (the suit loadout, located at the ship)}. The client's ua is its own orbital spawn point (see <see cref="RejoinOptions"/>): it must
    /// parse (400) and is otherwise ignored, as the official server did (another system is only logged). Nothing is charged, repaired or emptied.
    /// </summary>
    /// <para>POLICY docked form: the client names the market (marketId, as for a rebuy; its request shape for a docked rejoin is not captured, so a
    /// ua is accepted as well and either is only checked for form). The commander is placed aboard at the ship's market; lastStationId and the
    /// suit name the market.</para>
    private static NativeDataReply Rejoin(AccountState account,NativeCombatLedger ledger,NativeDeathRecord dead,string method,IReadOnlyDictionary<string,string> query,byte[] body,bool escaped=false)
    {
        NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
        var type=Token(query,"type");var market=Docked(ship);
        NativeLocationStringValue? requested=null;ulong? named=null;
        if(query.ContainsKey("ua"))
            requested=NativeLocationStringCodec.TryParse(NativeProfileData.Field(query,"ua"),out var frame)?frame:throw new NativeDataException(400,"Invalid native field: ua");
        if(query.ContainsKey("marketId"))named=ULong(query,"marketId");
        if(requested is null&&named is null)throw new NativeDataException(400,market is null?"Missing native field: ua":"Missing native field: marketId");
        var form=Form(body,"modules","npcCrew","activeNpcCrew");
        RequireDeathVessel(dead,ship);
        if(type!="rejoin")throw new NativeDataException(409,"Only the rejoin option is offered after this death.");
        // The official server ignored the client's ua; a refusal would leave the client dead (POLICY: logged, never refused).
        if(requested is {} ua&&(ua.Address&SystemMask)!=(ship.Location.Address&SystemMask)||named is {} id&&id!=market)
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","resurrect.rejoin.elsewhere",
                "The rejoin location names another place than the ship; the ship's own place is served.");
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var system=ship.Location.Address&SystemMask;
        var candidate=save;
        if(!escaped)
        {
            candidate=save with{Snapshot=save.Snapshot with{Alive=true,Location=ship.Location},OnFoot=null};
            Commit(account,candidate);
            ledger.Death=null;NativeOnFootLocker.ClearBackpack(account);
        }
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=candidate.Snapshot.Credits,["debt"]=candidate.Profile.Debt,
            ["location"]=NativeLocationStringCodec.Format(ship.Location),["lastStationId"]=market??dead.Jurisdiction,["lastSystemAddress"]=system,["factionId"]=1,
            ["systemKey"]=SystemKey(candidate,system),["legalStates"]=LegalStates(account,"rejoin"),["legacyFines"]=new JsonArray(),["embarked"]=true,
            ["ship"]=market is null?RejoinShip(candidate,ship):ShipDocument(candidate,ship),["loadout"]=SuitLoadout(account,candidate,dead,ship)
        });
    }
    /// <summary>The market a ship is docked at (not departing), or null.</summary>
    private static ulong? Docked(NativeShipSnapshot ship)=>ship.MarketLocation is {Departing:false} market?market.MarketId:null;

    /// <summary>The ship document with the captured ua location member {type ua, ua, landed, system, systemName}; landed is the client's last uploaded flag.</summary>
    private static JsonObject RejoinShip(NativeCommanderSave save,NativeShipSnapshot ship)
    {
        var document=ShipDocument(save,ship);
        var place=NativeLaunchbay.UaPlace(save,ship.Location);
        place["landed"]=save.UploadState?.VesselExtras.TryGetValue(ship.Id,out var extra)==true&&extra.ValueKind==System.Text.Json.JsonValueKind.Object
            &&extra.TryGetProperty("landed",out var landed)&&landed.ValueKind==System.Text.Json.JsonValueKind.True;
        document["location"]=place;
        return document;
    }

    /// <summary>
    /// The suit loadout the commander died in (the death's vesselId), as disembark serves it, placed at the ship; null without an id. After a vehicle
    /// death the reported id is the vehicle's: EVIDENCE (one SRV rejoin) the reply's loadout was the commander's suit loadout, so the on-foot inventory's
    /// current loadout is served (null when none is known, POLICY).
    /// </summary>
    private static JsonObject? SuitLoadout(AccountState account,NativeCommanderSave save,NativeDeathRecord dead,NativeShipSnapshot ship)
    {
        ulong? reported=dead.VesselType=="vehicle"?account.NativeProfile.OnFoot?.CurrentLoadout:dead.ReportedVesselId;
        if(reported is not {} id||id==0)return null;
        var system=ship.Location.Address&SystemMask;
        // Docked: the suit stands at the market (the captured docked disembark form); otherwise next to the ship.
        var place=Docked(ship) is {} market?Location(save,ship.Location,new(market),false):NativeLaunchbay.UaPlace(save,ship.Location);
        return NativeProfileImport.DisembarkLoadout(account,id,save.Snapshot.CommanderNativeId,place,system,0)??NativeVesselServices.Suit(save,id,ship.Location,0,place);
    }

    private static NativeDataReply Rebuy(AccountState account,NativeCombatLedger ledger,string method,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,long now,Func<AccountState,double>? rebuyMultiplier=null,PrisonTerms? prison=null,MarketNameResolver? marketName=null)
    {
        if(ledger.Death is {Rejoin:true} rejoin)return Rejoin(account,ledger,rejoin,method,query,body);
        NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
        // A resurrect retried after success (either option, with or without marketId) is 409 alive, not a field error.
        if(ledger.Death is not {} dead)throw new NativeDataException(409,"The commander is alive.");
        var type=Token(query,"type");var market=ULong(query,"marketId");
        var form=Form(body,"modules","npcCrew","activeNpcCrew");
        RequireDeathVessel(dead,ship);
        if(type=="free"&&prison is null&&save.Snapshot.Credits<NativePowerplayRewards.Apply(RebuyCost(ship),Math.Round(rebuyMultiplier?.Invoke(account)??1,4)))
            return FreeShip(account,save,ledger,ship,market,form,resolveDestination,now);
        if(type!="rebuy")throw new NativeDataException(409,"Only the rebuy option is offered locally.");
        // The chosen station must be one of the locations the GET offered (same derivation, same order); a prison offered only the detention berth.
        var dock=prison is not null?(prison.Berth.MarketId==market?prison.Berth:throw new NativeDataException(409,"The rebuy market is not the offered detention location."))
            :RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault(value=>value.MarketId==market)
            ??throw new NativeDataException(409,"The rebuy market is not one of the offered locations.");
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var requested=form.GetValueOrDefault("modules","").Split(',',StringSplitOptions.RemoveEmptyEntries);
        var fitted=ship.Modules.Where(slot=>slot.Module is not null).Select(slot=>slot.Name).ToHashSet(StringComparer.Ordinal);
        if(requested.Length!=fitted.Count||!requested.All(fitted.Contains)||requested.Distinct(StringComparer.Ordinal).Count()!=requested.Length)
            throw new NativeDataException(409,"The rebuy loadout differs from the destroyed vessel.");
        var base0=RebuyCost(ship);var power=Math.Round(rebuyMultiplier?.Invoke(account)??1,4);
        var cost=NativePowerplayRewards.Apply(base0,power);
        if(cost!=base0)NativePowerplayRewards.Log("rebuy",base0,cost,power);
        // A prison charges the rebuy plus the detaining jurisdictions' crime debt in one payment (RULES section 10; Crime2Prison checked it is affordable,
        // with its prison loan when the credits are short).
        if(prison is not null)cost=SaturatingAdd(cost,prison.Debt);
        var loan=prison?.Loan??0;
        // Outside a prison an unaffordable rebuy is refused without change; the free starter ship (FreeShip) is then offered beside it.
        if(SaturatingAdd(save.Snapshot.Credits,loan)<cost)throw new NativeDataException(409,"Insufficient credits for the rebuy.");
        var system=dock.System;var key=SystemKey(save,system);
        NativeSystemMetadata? metadata=save.SystemMetadata;
        if(system!=save.Profile.CurrentSystem&&!resolveDestination(account,system,out metadata))
            throw new NativeDataException(409,"No starsystem document is available for the rebuy location.");
        // The prison loan is disbursed last, after every check that can refuse, so a refused PUT leaves no loan; a retried PUT after success is 409 alive.
        if(loan>0)
        {
            NativeBankLoans.TakePrisonLoan(account,loan,dock.MarketId,MarketName(marketName,system,dock.MarketId),system,metadata?.Address==system?metadata.Name:"",now);
            save=Current(account);
        }
        var credits=save.Snapshot.Credits-cost;
        NativeSlotSnapshot Fix(NativeSlotSnapshot slot)=>slot.Module is {} module?slot with{Module=module with{HealthMillion=FullHealth}}:slot;
        // Captured replacement: same id and fit, full hull/shield and main fuel, empty cargo, docked at the rebuy market.
        // Integrity and paintwork are wear: the captured replacement carries 0 (new), as every captured new ship does (NewHealth).
        var restored=ship with
        {
            Alive=true,CockpitBreached=false,Health=NewHealth,Fuel=ship.Fuel with{Level=ship.Fuel.Capacity},
            Cargo=[],Modules=ship.Modules.Select(Fix).ToArray(),FixedModules=ship.FixedModules.Select(Fix).ToArray(),
            Location=dock.Location,MarketLocation=new(dock.MarketId),LastLocation=dock.Location,LastMarketLocation=new(dock.MarketId)
        };
        var candidate=save with
        {
            Snapshot=save.Snapshot with{Alive=true,Credits=credits,Location=dock.Location,Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?restored:value).ToArray()},
            Profile=save.Profile with{CurrentSystem=system,CurrentSystemKey=key},
            SystemMetadata=metadata?.Address==system?metadata:null
        };
        Commit(account,candidate);
        ledger.Death=null;NativeOnFootLocker.ClearBackpack(account); // a resurrect starts from an empty backpack report
        if(prison is not null)
        {
            // The crime debt is an explicit row (SettlePrison) and the route capture books the rest (the rebuy) as insurance. With a prison loan the
            // rebuy is explicit too: a loan that balances the charge exactly (a shortfall of 500,000 or more) leaves no balance change, and the capture then writes nothing.
            if(loan>0)NativeWallet.Record(account,-(cost-prison.Debt),NativeWallet.Upkeep,"insurance.rebuy","Страховка: выкуп корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            SettlePrison(account,ledger,prison,dead);
        }
        if(ledger.VacantLoss?.VesselId==ship.Id)ledger.VacantLoss=null; // the destroyed ship is replaced
        // OWNER RULE (2026-11-21): the replacement comes with an empty hold and empty cabins. A mission that still needed the old ship's cargo or
        // passengers fails now (the death left it to the client's PlayerDies, which never came).
        if(NativeMissionServices.MissionHoldLost(account,ship,now,"rebuy",death:false)>0)credits=Current(account).Snapshot.Credits; // after a failure penalty
        // POLICY: the replacement's refinery is empty like its hold (captured: empty cargo), so the savegame serves empty bins after a rebuy.
        account.NativeMining?.Forget(ship.Id);
        // Rhino slice R3: SRV cargo left in the server's SRV holds after an overflow is lost with the rebought ship's bay vehicles.
        foreach(var bay in NativeLaunchbay.Entries(save,ship.Id))account.NativeMining?.ForgetVehicle(bay.VehicleId);
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=credits,["debt"]=candidate.Profile.Debt,["location"]=NativeLocationStringCodec.Format(dock.Location),
            ["lastStationId"]=dock.MarketId,["lastSystemAddress"]=system,["factionId"]=system,["systemKey"]=key,["legalStates"]=new JsonArray(),
            ["legacyFines"]=new JsonArray(),["embarked"]=true,["ship"]=ShipDocument(candidate,restored),
            // The suit loadout is not modelled by this save; the GET options also carried null.
            ["loadout"]=null
        });
    }

    /// <summary>
    /// PUT resurrect?type=free&amp;marketId: the commander who cannot pay the rebuy continues in a free starter Sidewinder; without it the death would
    /// have no way out. EVIDENCE: the official GET offers "free" beside "rebuy" (COMBAT-ROUTES.md). INFERENCE (no free PUT captured, LIVE-TEST): the PUT
    /// names the option as the captured rebuy, rejoin, recover and handin do, and its reply has the rebuy's shape. POLICY: offered only while the rebuy is
    /// unaffordable; nothing is charged; the destroyed ship leaves the fleet with its fit and hold; stored ships and credits stay. The client's
    /// modules list is not checked: which ship it describes is unknown and nothing of it is charged.
    /// </summary>
    private static NativeDataReply FreeShip(AccountState account,NativeCommanderSave save,NativeCombatLedger ledger,NativeShipSnapshot lost,ulong market,
        IReadOnlyDictionary<string,string> form,HyperspaceDestinationResolver resolveDestination,long now)
    {
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var dock=RebuyBerths(account,save,ledger,lost,resolveDestination).FirstOrDefault(value=>value.MarketId==market)
            ??throw new NativeDataException(409,"The resurrect market is not one of the offered locations.");
        var system=dock.System;NativeSystemMetadata? metadata=save.SystemMetadata;
        if(system!=save.Profile.CurrentSystem&&!resolveDestination(account,system,out metadata))
            throw new NativeDataException(409,"No starsystem document is available for the resurrect location.");
        var bays=NativeLaunchbay.Entries(save,lost.Id).ToArray();
        var candidate=FreeShipCandidate(account,save,lost,dock,metadata)??throw new NativeDataException(409,"The free ship does not fit the private save.");
        Commit(account,candidate);
        ledger.Death=null;ledger.VacantLoss=null;NativeOnFootLocker.ClearBackpack(account);
        // As after a rebuy: missions that needed the lost hold fail, and the lost ship's refinery and vehicles go with it.
        NativeMissionServices.MissionHoldLost(account,lost,now,"rebuy",death:false);
        account.NativeMining?.Forget(lost.Id);
        foreach(var bay in bays)account.NativeMining?.ForgetVehicle(bay.VehicleId);
        var current=Current(account);var ship=CurrentShip(current);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.combat","resurrect.free",
            "The commander could not pay the rebuy and continues in a free starter ship.",
            new Dictionary<string,string?>{["lostShip"]=lost.Name,["marketId"]=market.ToString(CultureInfo.InvariantCulture)});
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=current.Snapshot.Credits,["debt"]=current.Profile.Debt,["location"]=NativeLocationStringCodec.Format(dock.Location),
            ["lastStationId"]=dock.MarketId,["lastSystemAddress"]=system,["factionId"]=system,["systemKey"]=SystemKey(current,system),["legalStates"]=new JsonArray(),
            ["legacyFines"]=new JsonArray(),["embarked"]=true,["ship"]=ShipDocument(current,ship),["loadout"]=null
        });
    }
    /// <summary>The save of the free resurrect option after the checks of <see cref="Commit"/>, or null (logged) when they refuse it: GET offers only what
    /// the PUT can commit. Changes nothing.</summary>
    private static NativeCommanderSave? FreeShipCandidate(AccountState account,NativeCommanderSave save,NativeShipSnapshot lost,RebuyBerth dock,NativeSystemMetadata? metadata)
    {
        try{return NativeStationModel.Validate(account,WithFreeShip(save,lost,dock) with{SystemMetadata=metadata?.Address==dock.System?metadata:null}).Save;}
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.combat","resurrect.free.unavailable",
                "The free starter ship does not fit this save; the option is not offered.",new Dictionary<string,string?>{["lostShip"]=lost.Name},error);
            return null;
        }
    }
    /// <summary>The save with <paramref name="lost"/> replaced by a free starter Sidewinder docked at <paramref name="dock"/>, current and alive. Pure.</summary>
    private static NativeCommanderSave WithFreeShip(NativeCommanderSave save,NativeShipSnapshot lost,RebuyBerth dock)
    {
        var floor=Math.Max(save.VesselIdHighWater,save.Snapshot.Vessels.Max(value=>value.Id));
        if(floor>=uint.MaxValue-1)throw new NativeDataException(409,"Native vessel identities are exhausted.");
        var id=floor+1;
        var profile=save.Profile with{CurrentSystem=dock.System,CurrentSystemKey=SystemKey(save,dock.System)};
        var (ship,catalogue)=NativeAlarmRescue.GiftSidewinder(save,id,profile,dock.Location,new(dock.MarketId));
        var kept=NativeShipyardServices.WithoutVessel(save,lost.Id);
        return NativeLaunchbay.Reconcile(kept with
        {
            Snapshot=save.Snapshot with{Alive=true,CurrentVesselId=id,ParentVesselId=id,Location=dock.Location,
                Vessels=[..save.Snapshot.Vessels.Where(value=>value.Id!=lost.Id&&value.ParentShipId!=lost.Id),ship]},
            Catalogue=catalogue,Profile=profile,VesselIdHighWater=id,OnFoot=null
        });
    }

    // ---------------------------------------------------------------- legal state (bounties, surrender)
    /// <summary>The jurisdiction a crime is recorded against: a faction of the current system's document, else null (no record).</summary>
    private static StarsystemFaction? Jurisdiction(INativeFactionDirectory factions,NativeCommanderSave save,ulong record)=>
        FactionIdentity.IsSuperpower(record)?null:factions.Factions(save.Profile.CurrentSystem)?.FirstOrDefault(value=>value.Id==record);
    /// <summary>
    /// The captured faction &lt;data&gt; of an adjudication: id, name, homesystem_id, type, parent_id, government_id, faction_group, player_faction,
    /// hidden, issuesBounties, immuneToSim, isFindable. The local faction model has no internal home-system id, faction type, government id or
    /// player-faction flag: those are written 0/"" (documented defaults); parent_id is the superpower, hidden the document's flag.
    /// </summary>
    private static XElement FactionData(StarsystemFaction faction)=>new("data",new XElement("id",faction.Id),new XElement("name",faction.Name),
        new XElement("homesystem_id",0),new XElement("type",""),new XElement("parent_id",faction.Superpower),new XElement("government_id",0),
        new XElement("faction_group",""),new XElement("player_faction",0),new XElement("hidden",faction.Hidden?1:0),new XElement("issuesBounties",1),
        new XElement("immuneToSim",0),new XElement("isFindable",1));
    /// <summary>
    /// The clearing step of a fine or bounty payment (crime/pay, and the terminal's queued payment, NativeFinePayments.Settle): the named factions'
    /// rows go, the active identity's rows of them that are in force too, and a pending surrender ends once nothing is held.
    /// </summary>
    internal static void ClearCrimeRows(AccountState account,IReadOnlyCollection<ulong> factions)
    {
        var ledger=account.NativeCombat;
        ledger.Bounties=ledger.Bounties.Where(row=>!factions.Contains(row.FactionId)).ToList();
        NativeShadowBroker.TakeHeld(account,factions);
        if(NativeShadowBroker.Held(account).Count==0)ledger.Handin=null;
    }
    internal static long CriminalDebt(NativeCombatLedger ledger)=>CriminalDebt(ledger.Bounties);
    internal static long CriminalDebt(IEnumerable<NativeBounty> rows)=>rows.Aggregate(0L,(sum,value)=>Math.Min(MaximumCredits,sum+value.Value));
    /// <summary>Captured legalStates rows: {faction{id,name,super}, type "activebounty" (any bounty recorded; value includes the fines) or "activefine"
    /// (fines only), isPowerBounty, value, murder}. A row without a faction id or with value 0 is never served (it stops the client's parse,
    /// research TERMINAL-API.md "Clearing Wanted mid-session").</summary>
    internal static JsonArray LegalStates(NativeCombatLedger ledger)=>LegalStates(ledger.Bounties);
    /// <summary>The rows that answer for the commander right now (the shadow identity's while its ship is in use; docs/SHADOW-BROKER-SPEC.md 5.3).</summary>
    internal static JsonArray LegalStates(AccountState account,string reply)
    {
        var rows=NativeShadowBroker.Held(account);
        NativeShadowBroker.NoteLegalStates(account,reply,rows.Count);
        return LegalStates(rows);
    }
    private static JsonArray LegalStates(IEnumerable<NativeBounty> rows)=>new(rows.Where(value=>value.FactionId!=0&&value.Value>0).Select(value=>(JsonNode)new JsonObject
    {
        ["faction"]=new JsonObject{["id"]=value.FactionId,["name"]=value.FactionName,["super"]=value.Superpower},["type"]=Wanted(value)?"activebounty":"activefine",
        ["isPowerBounty"]=false,["value"]=value.Value,["murder"]=value.Murder,
    }).ToArray());
    /// <summary>
    /// The handin option (captured shape). POLICY: the detention location is the station where the commander surrendered, the only station
    /// with a known docked frame (pack stations carry none, so the official detention megaship in another system cannot be placed); its
    /// criminalDebt is the sum of the recorded bounties. Vouchers are kept (none were held in the capture).
    /// </summary>
    private static NativeDataReply HandinOptions(AccountState account,NativeCombatLedger ledger,byte[] body,MarketNameResolver? marketName)
    {
        NativeProfileData.NoBody(body);var save=Current(account);var ship=CurrentShip(save);
        var (market,location)=HandinBerth(account,ledger,save,ship);
        var held=NativeShadowBroker.Held(account);
        var system=location.Address&SystemMask;var debt=CriminalDebt(held);var key=SystemKey(save,system);
        var worst=held.OrderByDescending(value=>value.Value).First();
        var document=ShipDocument(save,ship);document["legalStates"]=LegalStates(account,"handin");document["isHot"]=true;
        var options=new JsonObject{["handin"]=new JsonObject
        {
            ["name"]="handin",["cause"]="handin",
            ["locations"]=new JsonArray(new JsonObject{["name"]=MarketName(marketName,system,market),["criminalDebt"]=debt,["marketId"]=market,["factionId"]=system,
                ["systemAddress"]=system,["systemKey"]=key,["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=1,["newCommanderMultiplier"]=1,
                ["discountMultiplier"]=1}),
            ["ship"]=document,["loadout"]=null,["detained"]=true,["criminalFaction"]=new JsonObject{["id"]=worst.FactionId,["name"]=worst.FactionName},
            ["criminalDebt"]=debt,["systemAddress"]=system,["systemKey"]=key,["marketId"]=market,
        }};
        var stored=new JsonArray();
        foreach(var other in save.Snapshot.Vessels.Where(value=>value.Id!=ship.Id&&value.MarketLocation is not null))
            stored.Add(new JsonObject{["id"]=other.Id,["name"]=other.Name,["value"]=SaleValue(other),["marketId"]=other.MarketLocation!.MarketId,
                ["market"]=MarketName(marketName,other.Location.Address&SystemMask,other.MarketLocation.MarketId),
                ["starSystem"]=Name(save,other.Location.Address),["liveryName"]="",["isHot"]=false,["bundleId"]=null});
        var report=new JsonObject
        {
            ["vessel"]=new JsonObject{["type"]="ship",["name"]=ship.Name,["id"]=ship.Id},
            ["location"]=new JsonObject{["starsystem"]=new JsonObject{["address"]=save.Profile.CurrentSystem,["name"]=SystemName(save)},
                ["jurisdiction"]=new JsonObject{["id"]=worst.FactionId,["name"]=worst.FactionName,["super"]=worst.Superpower}},
            ["crime"]=new JsonObject{["detained"]=true},
            ["vouchersLost"]=new JsonObject{["survey"]=0,["organic"]=0,["bounty"]=0,["trade"]=0,["salary"]=0,["settlement"]=0,["codex"]=0,["powerplay"]=0,["scannable"]=0}
        };
        return NativeDataReply.Json(new JsonObject{["cargoInsurancePayout"]=0,["cargoInsuranceQuantity"]=0,["options"]=options,["npccrew"]=new JsonArray(),
            ["loanCeiling"]=save.Profile.LoanCeiling,["storedShips"]=stored,["reason"]="handin",["deathReport"]=report,["commanderAlive"]=false});
    }
    /// <summary>
    /// PUT resurrect type=handin: cost = the criminal debt (captured journal Resurrect Cost), the bounties are cleared and the SAME ship is
    /// kept (not destroyed or repaired), docked at the offered detention location. Unaffordable: 409 without change (bankruptcy not modelled).
    /// </summary>
    private static NativeDataReply HandinResurrect(AccountState account,NativeCombatLedger ledger,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
        if(Token(query,"type")!="handin")throw new NativeDataException(409,"Only the handin option is offered while the commander is detained.");
        var market=ULong(query,"marketId");
        var form=Form(body,"modules","npcCrew","activeNpcCrew");
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var (offered,location)=HandinBerth(account,ledger,save,ship);
        if(market!=offered)throw new NativeDataException(409,"The handin market is not the offered detention location.");
        var debt=CriminalDebt(NativeShadowBroker.Held(account));
        if(save.Snapshot.Credits<debt)throw new NativeDataException(409,"Insufficient credits to settle the criminal debt.");
        var credits=save.Snapshot.Credits-debt;var system=location.Address&SystemMask;
        var kept=ship with{Location=location,MarketLocation=new(market),LastLocation=location,LastMarketLocation=new(market)};
        var candidate=save with{Snapshot=save.Snapshot with{Credits=credits,Location=location,Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?kept:value).ToArray()}};
        Commit(account,candidate);
        NativeShadowBroker.TakeHeld(account,null);
        ledger.Bounties=[];ledger.Handin=null;
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=credits,["debt"]=candidate.Profile.Debt,["location"]=NativeLocationStringCodec.Format(location),
            ["lastStationId"]=market,["lastSystemAddress"]=system,["factionId"]=system,["systemKey"]=SystemKey(candidate,system),["legalStates"]=new JsonArray(),
            ["legacyFines"]=new JsonArray(),["embarked"]=true,["ship"]=ShipDocument(candidate,kept),["loadout"]=null
        });
    }
    /// <summary>The detention berth: the surrender station, where the surrendering vessel is still docked.</summary>
    private static (ulong Market,NativeLocationStringValue Location) HandinBerth(AccountState account,NativeCombatLedger ledger,NativeCommanderSave save,NativeShipSnapshot ship)
    {
        var handin=ledger.Handin!;
        if(ship.Id!=handin.VesselId||ship.MarketLocation?.MarketId!=handin.MarketId||NativeShadowBroker.Held(account).Count==0)
            throw new NativeDataException(409,"The surrender no longer matches the docked vessel or its bounties.");
        return (handin.MarketId,ship.Location);
    }

    /// <summary>
    /// The handin option of a 337337 commander's pending surrender (crime2/surrender; docs/v2 LAW-AND-DISORDER-RULES.md section 10): the v1 captured
    /// shape (<see cref="HandinOptions"/>) with the crime2 debt (<see cref="NativeCrime2Services.HandinDebt"/>: every confirmed fine and bounty and the
    /// Pilots' Federation bounty) and its largest jurisdiction. The ship's legalStates stay the v1 rows (empty for a 337337 commander: the official
    /// 337337 savegame serves "legalStates":[] on every vessel, CAPTURE full-20261209-205116).
    /// </summary>
    private static NativeDataReply Crime2HandinOptions(AccountState account,NativeCombatLedger ledger,byte[] body,MarketNameResolver? marketName,
        INativeFactionDirectory factions,HyperspaceDestinationResolver resolveDestination)
    {
        NativeProfileData.NoBody(body);var save=Current(account);var ship=CurrentShip(save);
        var (market,location)=Crime2HandinBerth(account,ledger,save,ship,resolveDestination);
        var system=location.Address&SystemMask;var key=SystemKey(save,system);
        var debt=(long)Math.Min((ulong)MaximumCredits,NativeCrime2Services.HandinDebt(account.NativeCrime2));
        var worstId=NativeCrime2Services.HandinJurisdiction(account.NativeCrime2!);
        var worst=factions.Factions(save.Profile.CurrentSystem)?.FirstOrDefault(value=>value.Id==worstId);
        var document=ShipDocument(save,ship);document["legalStates"]=LegalStates(account,"handin");document["isHot"]=false;
        var options=new JsonObject{["handin"]=new JsonObject
        {
            ["name"]="handin",["cause"]="handin",
            ["locations"]=new JsonArray(new JsonObject{["name"]=MarketName(marketName,system,market),["criminalDebt"]=debt,["marketId"]=market,["factionId"]=system,
                ["systemAddress"]=system,["systemKey"]=key,["notorietyMultiplier"]=1,["crewMultiplier"]=1,["powerMultiplier"]=1,["newCommanderMultiplier"]=1,
                ["discountMultiplier"]=1}),
            ["ship"]=document,["loadout"]=null,["detained"]=true,["criminalFaction"]=new JsonObject{["id"]=worstId,["name"]=worst?.Name??""},
            ["criminalDebt"]=debt,["systemAddress"]=system,["systemKey"]=key,["marketId"]=market,
        }};
        var stored=new JsonArray();
        foreach(var other in save.Snapshot.Vessels.Where(value=>value.Id!=ship.Id&&value.MarketLocation is not null))
            stored.Add(new JsonObject{["id"]=other.Id,["name"]=other.Name,["value"]=SaleValue(other),["marketId"]=other.MarketLocation!.MarketId,
                ["market"]=MarketName(marketName,other.Location.Address&SystemMask,other.MarketLocation.MarketId),
                ["starSystem"]=Name(save,other.Location.Address),["liveryName"]="",["isHot"]=false,["bundleId"]=null});
        var report=new JsonObject
        {
            ["vessel"]=new JsonObject{["type"]="ship",["name"]=ship.Name,["id"]=ship.Id},
            ["location"]=new JsonObject{["starsystem"]=new JsonObject{["address"]=save.Profile.CurrentSystem,["name"]=SystemName(save)},
                ["jurisdiction"]=new JsonObject{["id"]=worstId,["name"]=worst?.Name??"",["super"]=worst?.Superpower??0}},
            ["crime"]=new JsonObject{["detained"]=true},
            ["vouchersLost"]=new JsonObject{["survey"]=0,["organic"]=0,["bounty"]=0,["trade"]=0,["salary"]=0,["settlement"]=0,["codex"]=0,["powerplay"]=0,["scannable"]=0}
        };
        return NativeDataReply.Json(new JsonObject{["cargoInsurancePayout"]=0,["cargoInsuranceQuantity"]=0,["options"]=options,["npccrew"]=new JsonArray(),
            ["loanCeiling"]=save.Profile.LoanCeiling,["storedShips"]=stored,["reason"]="handin",["deathReport"]=report,["commanderAlive"]=false});
    }
    /// <summary>PUT resurrect type=handin of a 337337 commander: the crime2 debt is charged (wallet row of the resurrect route), the crime2 record cleared
    /// (<see cref="NativeCrime2Services.SettleHandin"/>) and the SAME ship kept, docked at the offered detention location (v1 <see cref="HandinResurrect"/>).
    /// A debt above the credits is covered by the prison loan (<see cref="NativeCrime2Services.SurrenderLoan"/>, POLICY as the prison after a death),
    /// decided again here on the current state (409, no change, when none is possible any more, e.g. a bank loan taken since the surrender) and
    /// disbursed after every check that can refuse; a retried PUT after success finds no pending surrender (the normal resurrect path answers it).</summary>
    private static NativeDataReply Crime2HandinResurrect(AccountState account,NativeCombatLedger ledger,string method,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,JusticeSettings? justice,MarketNameResolver? marketName,long now)
    {
        NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
        if(Token(query,"type")!="handin")throw new NativeDataException(409,"Only the handin option is offered while the commander is detained.");
        var market=ULong(query,"marketId");
        var form=Form(body,"modules","npcCrew","activeNpcCrew");
        if(form.GetValueOrDefault("npcCrew","").Length!=0||form.GetValueOrDefault("activeNpcCrew","").Length!=0)
            throw new NativeDataException(404,"No local crew member is employed with that identity.");
        var (offered,location)=Crime2HandinBerth(account,ledger,save,ship,resolveDestination);
        if(market!=offered)throw new NativeDataException(409,"The handin market is not the offered detention location.");
        var debt=(long)Math.Min((ulong)MaximumCredits,NativeCrime2Services.HandinDebt(account.NativeCrime2));
        var (loan,refused)=NativeCrime2Services.SurrenderLoan(account,justice,save.Snapshot.Credits,(ulong)debt);
        if(refused is not null||SaturatingAdd(save.Snapshot.Credits,loan)<debt)throw new NativeDataException(409,"Insufficient credits to settle the criminal debt.");
        var system=location.Address&SystemMask;
        // The prison loan is disbursed last, after every check that can refuse, so a refused PUT leaves no loan; the candidate is built on the save after it.
        if(loan>0)
        {
            NativeBankLoans.TakePrisonLoan(account,loan,market,MarketName(marketName,system,market),system,system==save.Profile.CurrentSystem?SystemName(save):"",now);
            save=Current(account);ship=CurrentShip(save);
            // The crime debt is an explicit row: a loan that balances the charge exactly leaves no balance change, and the route capture then writes nothing.
            NativeWallet.Record(account,-debt,NativeWallet.Justice,"crime.settle","Оплата долга перед законом"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        }
        var credits=save.Snapshot.Credits-debt;
        var kept=ship with{Location=location,MarketLocation=new(market),LastLocation=location,LastMarketLocation=new(market)};
        var candidate=save with{Snapshot=save.Snapshot with{Credits=credits,Location=location,Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?kept:value).ToArray()}};
        Commit(account,candidate);
        NativeCrime2Services.SettleHandin(account.NativeCrime2!);
        // 4.5 client text: "ship notoriety is removed automatically upon ... handing yourself in to the authorities".
        account.NativeCrime2!.ShipNotoriety.Remove((int)ship.Id);
        ledger.Handin=null;
        return NativeDataReply.Json(new JsonObject
        {
            ["result"]="OK",["bankrupt"]=false,["credits"]=credits,["debt"]=candidate.Profile.Debt,["location"]=NativeLocationStringCodec.Format(location),
            ["lastStationId"]=market,["lastSystemAddress"]=system,["factionId"]=system,["systemKey"]=SystemKey(candidate,system),["legalStates"]=new JsonArray(),
            ["legacyFines"]=new JsonArray(),["embarked"]=true,["ship"]=ShipDocument(candidate,kept),["loadout"]=null
        });
    }
    /// <summary>
    /// The detention berth of a crime2 surrender: at a contact (marketId) the surrender station, where the vessel is still docked (v1 <see cref="HandinBerth"/>);
    /// to an authority ship (marketId 0, shipScan=1) the first rebuy berth (POLICY, as the v1 detention after an on-foot death: a pack station carries no
    /// docked frame, so the official prison ship cannot be placed). 409 when the vessel, the berth or the debt no longer match.
    /// </summary>
    private static (ulong Market,NativeLocationStringValue Location) Crime2HandinBerth(AccountState account,NativeCombatLedger ledger,NativeCommanderSave save,
        NativeShipSnapshot ship,HyperspaceDestinationResolver resolveDestination)
    {
        var handin=ledger.Handin!;
        if(ship.Id!=handin.VesselId||NativeCrime2Services.HandinDebt(account.NativeCrime2)==0)
            throw new NativeDataException(409,"The surrender no longer matches the vessel or its crime record.");
        if(handin.MarketId!=0)
        {
            if(ship.MarketLocation?.MarketId!=handin.MarketId)throw new NativeDataException(409,"The surrender no longer matches the docked vessel.");
            return (handin.MarketId,ship.Location);
        }
        var berth=RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault()??throw new NativeDataException(409,"No detention location is known.");
        return (berth.MarketId,berth.Location);
    }

    // ---------------------------------------------------------------- 4.5 prison after a ship death (337337 only)
    /// <summary>
    /// The terms of a 337337 prison (<see cref="Crime2Prison"/>): the detention berth, the rebuy (Powerplay multiplier applied as in <see cref="Rebuy"/>),
    /// the crime debt, the jurisdiction the detention names, and the crime2 records it settles.
    /// </summary>
    /// <param name="Loan">The prison loan the PUT disburses before the charge (<see cref="NativeBankLoans.TakePrisonLoan"/>): the shortfall of
    /// rebuy + debt over the credits rounded up to the bank's minimum loan, at most 10,000,000; 0 when the credits cover it.</param>
    internal sealed record PrisonTerms(RebuyBerth Berth,long Rebuy,long Debt,ulong Jurisdiction,ulong[] Factions,ulong[] Powers,long Loan=0);
    /// <summary>
    /// Whether a 337337 commander's ship death resurrects through the 4.5 prison (docs/v2 LAW-AND-DISORDER-RULES.md section 10: "Killed by security or
    /// bounty hunters: prison ship, plus rebuy and crime debt. If the rebuy is affordable, the active ship comes too"; 4.5 handbook
    /// codex_pilotshandbook_crime_finesbounties_description_7: "defeated in combat with any fines or bounties issued against you, you are transferred to
    /// the nearest detention centre"). Pure: GET and PUT resurrect call it on the same state and get the same answer; nothing is written.
    /// <list type="bullet">
    /// <item>Gate: crime2 model, server switch <see cref="JusticeSettings.Crime2Prison"/> on, a ship death (not rejoin, not recover, not after a
    /// vacant loss) of the current ship. Legacy 334925 never gets here.</item>
    /// <item>INFERENCE (trigger): the death request carries no killer type the server can read (reason, npcKillerFactionId and jurisdiction only; the
    /// 4.5 kill reasons Bounty/Crime/... are not mapped to the reason number, no 337337 death is captured). So a death detains when a confirmed crime2
    /// record (fine or bounty) is held by a minor faction or Power for a crime in the death system (its <c>systems</c> list it), or by the killer's
    /// faction. The death hook has already confirmed the death system's UCBs (RULES section 2) before any resurrect.</item>
    /// <item>INFERENCE (debt): "pay off all outstanding fines and bounties in that jurisdiction" (handbook detention text): the detaining
    /// jurisdictions' fines and bounties, plus the Pilots' Federation bounty (RULES section 3: paid on leaving jail). Other jurisdictions stay.
    /// GAP: RULES section 5 "being killed costs the full (modified) value": no death multiplier is known (crime2/config serves none), so the stored
    /// (base) amounts are charged.</item>
    /// <item>POLICY (location): the detention berth is the first rebuy berth, as for a crime2 surrender to an authority ship (pack stations carry no
    /// docked frame, so a prison megaship cannot be placed).</item>
    /// <item>4.5 loan (owner decision 2026-12-10, by analogy with the terminal bank's loans): credits below rebuy + debt are covered by a prison loan
    /// of the shortfall rounded up to the bank's minimum loan (500,000), at most 10,000,000 (<see cref="NativeBankLoans.PrisonLoanFor"/>; switch <see cref="JusticeSettings.Crime2PrisonLoan"/>).
    /// The terms carry it, so the GET (bankrupt false) and the PUT (which disburses it, then charges) agree. Ship selling and the stock Sidewinder are
    /// not served: the pilot buys a ship with the loan if he wants one.</item>
    /// <item>POLICY (never strand): no berth, a berth whose system cannot be served, or a shortfall no prison loan covers (loan switch off, a bank loan
    /// already running, more than 10,000,000 short): null, and the death keeps the normal 337337 rebuy (the crime record is not settled and stays).</item>
    /// </list>
    /// </summary>
    internal static PrisonTerms? Crime2Prison(AccountState account,NativeCombatLedger ledger,JusticeSettings? justice,HyperspaceDestinationResolver resolveDestination,
        Func<AccountState,double>? rebuyMultiplier)
    {
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2||justice is {Crime2Prison:false})return null;
        if(ledger.Death is not {VesselType:"ship",Rejoin:false,Recover:false} dead||account.NativeCrime2 is not {} crime2)return null;
        var save=Current(account);
        if(save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId) is not {} ship||ship.Id!=dead.VesselId)return null;
        if(ledger.VacantLoss is {} loss&&loss.VesselId==ship.Id)return null;
        var here=save.Profile.CurrentSystem&SystemMask;
        bool Detains(ulong id,NativeCrime2Penalty entry,bool faction)=>(entry.Fine>0||entry.Bounty>0)
            &&(entry.Systems.Contains(here)||faction&&id!=0&&id==dead.KillerFactionId);
        var factions=crime2.Factions.Where(entry=>Detains(entry.Key,entry.Value,true)).Select(entry=>entry.Key).Order().ToArray();
        var powers=crime2.Powers.Where(entry=>Detains(entry.Key,entry.Value,false)).Select(entry=>entry.Key).Order().ToArray();
        if(factions.Length==0&&powers.Length==0)return null;
        var rows=factions.Select(id=>(Id:id,Entry:crime2.Factions[id])).Concat(powers.Select(id=>(Id:id,Entry:crime2.Powers[id]))).ToArray();
        var total=rows.Aggregate(crime2.PilotsFed,(sum,row)=>NativeCrime2Ledger.Add(sum,NativeCrime2Ledger.Add(row.Entry.Fine,row.Entry.Bounty)));
        var debt=(long)Math.Min((ulong)MaximumCredits,total);
        // The detention names the detaining jurisdiction with the largest record (as NativeCrime2Services.HandinJurisdiction), factions first on a tie.
        var jurisdiction=rows.OrderByDescending(row=>NativeCrime2Ledger.Add(row.Entry.Fine,row.Entry.Bounty)).First().Id;
        var rebuy=NativePowerplayRewards.Apply(RebuyCost(ship),Math.Round(rebuyMultiplier?.Invoke(account)??1,4));
        var berth=RebuyBerths(account,save,ledger,ship,resolveDestination).FirstOrDefault();
        var shortfall=Math.Max(0,SaturatingAdd(rebuy,debt)-save.Snapshot.Credits);
        var (loan,refused)=shortfall==0?(0L,null):justice is {Crime2PrisonLoan:false}?(0L,"loan-off"):NativeBankLoans.PrisonLoanFor(account,shortfall);
        string? fallback=berth is null?"no-berth":!BerthServable(account,save,berth,resolveDestination)?"berth-unservable"
            :refused is not null?"unaffordable, "+refused:null;
        var terms=new PrisonTerms(berth??new(0,default),rebuy,debt,jurisdiction,factions,powers,loan);
        if(fallback is null)return terms;
        PrisonLog("crime2.prison.fallback","A detaining 337337 death keeps the normal rebuy: "+fallback+"; the crime record stays.",terms,dead);
        return null;
    }
    private static bool BerthServable(AccountState account,NativeCommanderSave save,RebuyBerth berth,HyperspaceDestinationResolver resolveDestination)
    {
        if(berth.System==save.Profile.CurrentSystem)return true;
        try{return resolveDestination(account,berth.System,out _);}
        catch(NativeDataException){return false;}
    }
    /// <summary>A completed prison: the detaining jurisdictions' records and the Pilots' Federation bounty are cleared (paid in the resurrect charge);
    /// ship notoriety was already removed by the death. Other jurisdictions' records stay.</summary>
    private static void SettlePrison(AccountState account,NativeCombatLedger ledger,PrisonTerms prison,NativeDeathRecord dead)
    {
        if(account.NativeCrime2 is not {} crime2)return;
        foreach(var id in prison.Factions)crime2.Factions.Remove(id);
        foreach(var id in prison.Powers)crime2.Powers.Remove(id);
        crime2.PilotsFed=0;ledger.Handin=null;
        // The crime debt part of the charge is its own wallet row (as resurrect type=recover/handin book it); the route's capture books the rest
        // (the rebuy) as insurance, and the prison loan wrote its own transfer row.
        NativeWallet.Record(account,-prison.Debt,NativeWallet.Justice,"crime.settle","Оплата долга перед законом"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        PrisonLog("crime2.prison.settled","A 337337 prison resurrect paid the rebuy and the crime debt; the detaining records are cleared.",prison,dead);
    }
    /// <summary>The prison decision with the death's killer fields (LIVE-TEST aid: one owner death by system security maps the reason number).</summary>
    private static void PrisonLog(string code,string message,PrisonTerms prison,NativeDeathRecord dead)=>
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","justice",code,message,new Dictionary<string,string?>
        {
            ["reason"]=dead.Reason.ToString(CultureInfo.InvariantCulture),["npcKillerFactionId"]=dead.KillerFactionId.ToString(CultureInfo.InvariantCulture),
            ["jurisdiction"]=dead.Jurisdiction.ToString(CultureInfo.InvariantCulture),["detainedBy"]=prison.Jurisdiction.ToString(CultureInfo.InvariantCulture),
            ["debt"]=prison.Debt.ToString(CultureInfo.InvariantCulture),["rebuy"]=prison.Rebuy.ToString(CultureInfo.InvariantCulture),
            ["marketId"]=prison.Berth.MarketId.ToString(CultureInfo.InvariantCulture),["loan"]=prison.Loan.ToString(CultureInfo.InvariantCulture),
        });

    internal const int MaximumRebuyLocations=16;
    internal sealed record RebuyBerth(ulong MarketId,NativeLocationStringValue Location){internal ulong System=>Location.Address&SystemMask;}
    /// <summary>
    /// The rebuy stations offered by GET and accepted by PUT, in order, distinct by market, never more than
    /// <see cref="MaximumRebuyLocations"/>. Only markets with a known docked frame can be offered: the PUT places the ship
    /// at that frame (the captured reply location is the station frame address with a zero pose). Economy-pack markets
    /// carry no frame, so unvisited pack stations are never offered; the pack only supplies display names.
    /// 1. the recorded last berth (always kept first, even when its system cannot be served; the PUT then refuses);
    /// 2. when no berth was ever recorded (e.g. an imported save), the destroyed ship's confirmed market or previous market;
    /// 3. every other owned vessel's docked market (stored ships), when its system can be served;
    /// 4. only if nothing else exists, the destroyed ship's departing market pose.
    /// </summary>
    internal static List<RebuyBerth> RebuyBerths(AccountState account,NativeCommanderSave save,NativeCombatLedger ledger,NativeShipSnapshot ship,
        HyperspaceDestinationResolver resolveDestination)
    {
        var output=new List<RebuyBerth>();
        void Add(ulong market,NativeLocationStringValue? location,bool requireServable)
        {
            if(market==0||location is not {} frame||output.Count>=MaximumRebuyLocations||output.Any(value=>value.MarketId==market))return;
            var berth=new RebuyBerth(market,frame);
            if(requireServable&&!Servable(berth.System))return;
            output.Add(berth);
        }
        bool Servable(ulong system)
        {
            if(system==save.Profile.CurrentSystem)return true;
            try{return resolveDestination(account,system,out _);}
            catch(NativeDataException){return false;}
        }
        if(ledger.LastDock is {} dock)Add(dock.MarketId,dock.Location,false);
        else
        {
            if(ship.MarketLocation is {Departing:false} market)Add(market.MarketId,ship.Location,true);
            if(ship.LastMarketLocation is {Departing:false} previous)Add(previous.MarketId,ship.LastLocation,true);
        }
        foreach(var other in save.Snapshot.Vessels.Where(value=>value.Id!=ship.Id).OrderBy(value=>value.Id))
            if(other.MarketLocation is {} stored)Add(stored.MarketId,other.Location,true);
        if(output.Count==0)
        {
            if(ship.MarketLocation is {} departing)Add(departing.MarketId,ship.Location,false);
            if(ship.LastMarketLocation is {} previous)Add(previous.MarketId,ship.LastLocation,false);
        }
        return output;
    }
    private static string MarketName(MarketNameResolver? resolver,ulong system,ulong market)
    {
        if(resolver is null)return "";
        try{return resolver(system,market)??"";}
        catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","data.authority","rebuy.name.unavailable","Rebuy location name could not be resolved; served without a name.",exception:error);
            return "";
        }
    }

    /// <summary>The death acknowledgement. A death that does not lose the ship (rejoin) has shipExcess 0 and an empty loadouts element (EVIDENCE: the on-foot death).</summary>
    private static NativeDataReply DeathReply(NativeCommanderSave save,NativeShipSnapshot ship,bool shipLost=true)
    {
        var loadouts=new XElement("loadouts","");
        foreach(var slot in ship.Modules.Where(value=>shipLost&&value.Module is not null))
        {
            var module=slot.Module!;
            loadouts.Add(new XElement(slot.Name,new XElement("module",new XElement("id",module.Id),new XElement("name",module.Name),new XElement("value",module.Value),
                new XElement("unloaned",module.Value),new XElement("free",module.Free==true?1:0),new XElement("health",module.HealthMillion),new XElement("on",module.On?1:0),
                new XElement("priority",module.Priority),new XElement("excess",module.Excess))));
        }
        // shipExcess: the captured value is not derivable from the save; the server rebuy cost is reported instead.
        return Xml(new XElement("data",new XElement("credits",save.Snapshot.Credits),new XElement("debt",save.Profile.Debt),new XElement("alive",0),
            new XElement("shipExcess",shipLost?RebuyCost(ship):0),loadouts,new XElement("cargoInsurancePayout",0)));
    }

    /// <summary>
    /// The ship member of the resurrect documents (GET options, PUT replies). STATIC (client 334925): the option parser 1D3CBE0 reads it with
    /// the ship parser 2400CC0, which REQUIRES fuel.capacity, fuel.lvl, health.{hull,shield,shieldup,integrity,paintwork}, reserve.lvl,
    /// value.{unloaned,hull,modules}, weaponMode and location.{type,ua}; one missing member fails the ship, the option is dropped, and an
    /// options object left empty disconnects the client with ResurrectShipDataSeemsWrong (live v65, maintainer's ship death). EVIDENCE: every
    /// captured resurrect ship carries reserve {lvl}. POLICY: lvl is the reserve level the savegame document serves for the same ship.
    /// </summary>
    private static JsonObject ShipDocument(NativeCommanderSave save,NativeShipSnapshot ship)
    {
        var document=Ship(save,ship);
        document["location"]=Location(save,ship.Location,ship.MarketLocation,true);
        if(ship.LastLocation is {} last)document["lastLocation"]=Location(save,last,ship.LastMarketLocation,false);
        document["reserve"]=new JsonObject{["lvl"]=ship.Fuel.ReserveLevel};
        var cargo=new JsonArray();
        foreach(var row in ship.Cargo)cargo.Add(NativeCargoDocuments.Node(row));
        document["cargo"]=cargo;
        document["lastMarketId"]=ship.LastMarketLocation?.MarketId??ship.MarketLocation?.MarketId??0;
        document["lastSystemAddress"]=(ship.LastLocation??ship.Location).Address&SystemMask;
        return document;
    }
    internal static JsonObject Location(NativeCommanderSave save,NativeLocationStringValue frame,NativeMarketLocation? market,bool state)
    {
        var system=frame.Address&SystemMask;
        var output=new JsonObject{["type"]=market is null?"ua":"market"};
        if(market is not null){output["market"]=market.MarketId;output["name"]="";}
        output["ua"]=NativeLocationStringCodec.Format(frame);output["system"]=system;output["systemAddress"]=system;output["systemName"]=Name(save,frame.Address);
        if(market is not null){output["validLandingPads"]=market.ValidLandingPads??"";if(state)output["marketState"]="";}
        return output;
    }

    /// <summary>
    /// While a required pack faction index is unavailable no awarding faction, victim superpower or bond reputation is decided:
    /// fallback ids would be phantom factions in stored state. Systems with no pack data at all are unaffected.
    /// </summary>
    /// <summary>The row was issued in <paramref name="system"/>. Rows from older state have no IssuerSystem: their FactionId was the system address.</summary>
    private static bool IssuedHere(NativeVoucher row,ulong system)=>IssuerSystem(row)==system;
    /// <summary>The system <paramref name="row"/> was issued in: <see cref="NativeVoucher.IssuerSystem"/>, or its FactionId in older state.</summary>
    internal static ulong IssuerSystem(NativeVoucher row)=>row.IssuerSystem!=0?row.IssuerSystem:row.FactionId;
    /// <summary>
    /// Shared by voucher/list (omission) and voucher/redeem (backstop refusal) so they cannot drift: a row redeems docked in its issuing system,
    /// anywhere at a confirmed facilitator venue (<see cref="FacilitatorVenue"/>), which takes the tithe on its non-AX part, and an AX-only row
    /// (<see cref="AxOnly"/>) at any docked market without a fee.
    /// </summary>
    /// <param name="anyContact">A 337337 commander (docs/v2 LAW-AND-DISORDER-RULES.md section 5): every row redeems at any docked market, without a venue.</param>
    private static bool Redeemable(NativeVoucher row,ulong system,string? venue,bool anyContact=false)=>anyContact||venue is not null||IssuedHere(row,system)||AxOnly(row);
    /// <summary>
    /// A bond row made only of AX combat bonds (THG-07: <see cref="NativeVoucher.AxValue"/> covers the whole value). The AX part is Pilots' Federation
    /// work, redeemable at any station without a facilitator fee:
    /// <list type="bullet">
    /// <item>EVIDENCE (TEST journal uploads 2026-11-17/20, client 334925): the client books every Thargoid kill bond to the Pilots' Federation
    /// (FactionKillBond AwardingFaction <c>$faction_PilotsFederation;</c>), and its RedeemVoucher for such a bond at a station with Interstellar
    /// Factors, sent without <c>facilitator</c> from the on-foot Frontline Solutions contact, carries no BrokerPercentage (an Interstellar
    /// Factors redemption on 2026-11-13 carried BrokerPercentage 25).</item>
    /// <item>CLIENT TEXT (localisation, build 334925): <c>codex_pilotshandbook_xenohunter_thargoids_description_6</c> says a Thargoid kill's
    /// voucher "can be cashed in at any station"; STATIC: the contacts list parser 1E27E60 counts the Pilots' Federation as local at every station
    /// (COMBAT-ROUTES.md, voucher/list).</item>
    /// <item>POLICY: the row keeps its controller issuer (moving AX rows to the Pilots' Federation id 10 is an open item: the contacts parser filters
    /// rows by faction record kind). A mixed row (ordinary bonds plus AX bonds) keeps the ordinary jurisdiction rule as a whole; at a facilitator
    /// only its non-AX part is tithed. Whether the official Redemption Office or Interstellar Factors charge anything on AX bonds is NEEDS CAPTURE.</item>
    /// </list>
    /// </summary>
    internal static bool AxOnly(NativeVoucher row)=>row.Type=="bond"&&row.AxValue>0&&row.AxValue>=row.Value;
    /// <summary>
    /// The docked market's facilitator, independent of the contacts screen's facilitator flag: "carrier" for the commander's own carrier with its Redemption Office
    /// (voucherredemption) installed and running, "factors" for a pack station with an Interstellar Factors contact, else null (no out-of-jurisdiction
    /// redemption; voucher/list omits such rows at this market). INFERENCE: client modes 1 and 2 (+0x144) are these two contacts; the live v23
    /// request at the owned carrier carried the flag.
    /// </summary>
    private static string? FacilitatorVenue(AccountState account,ulong system,ulong market,Func<ulong,ulong,bool>? facilitatorMarket)
    {
        if(account.NativeFleetCarrier?.ByMarket(market) is {} carrier)
            return carrier.Crew?.GetValueOrDefault("voucherredemption") is {Enabled:true}?"carrier":null;
        return facilitatorMarket?.Invoke(system,market)==true?"factors":null;
    }
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static void RequireFactionIds(INativeFactionDirectory factions)
    {if(factions.FactionIdsUnavailable)throw new NativeDataException(409,"The faction index is unavailable; retry later.");}
    private static void RequireAlive(NativeCombatLedger ledger,NativeCommanderSave save)
    {if(ledger.Death is not null||!save.Snapshot.Alive)throw new NativeDataException(409,"The commander is dead; resurrect first.");}
    /// <summary>Pending-death gate for routes that change the current vessel, its fit, cargo, fuel or position: only resurrect may follow a death.</summary>
    internal static void RequireAlive(AccountState account)
    {if(IsDead(account))throw new NativeDataException(409,"The commander is dead; resurrect first.");}
    /// <summary>The shared dead test (pending death record, or a save with Alive=false): HTTP routes refuse through <see cref="RequireAlive(AccountState)"/>,
    /// the missions session answers its captured refusal shapes (<see cref="NativeMissionServices"/>).</summary>
    internal static bool IsDead(AccountState account)=>account.NativeCombat.Death is not null||account.NativeSave?.Snapshot.Alive==false;
    /// <summary>Resurrect replaces only the destroyed vessel: a death record naming another vessel than the current one is refused.</summary>
    private static void RequireDeathVessel(NativeDeathRecord dead,NativeShipSnapshot ship)
    {if(dead.VesselId!=ship.Id)throw new NativeDataException(409,"The death record names another vessel than the current one.");}
    private static long Lost(NativeCombatLedger ledger,string type)=>ledger.Vouchers.Where(value=>value.Type==type).Aggregate(0L,(sum,value)=>Math.Min(MaximumCredits,sum+value.Value));
    /// <summary>Seconds between a kill and the murder that settles it. First sends share the kill's fTime; a client retry was captured
    /// with a later fTime (+34 s), so the window covers the retry budget. Without fTime on either side only adjacency is used.</summary>
    internal const long CleanWindowSeconds=120;
    /// <summary>The client's optional fTime (seconds); 0 when absent or unparsable, which disables the time window.</summary>
    private static long FTime(IReadOnlyDictionary<string,string> query)
        =>query.TryGetValue("fTime",out var text)&&long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:0;
    private static bool Near(long first,long second)=>first==0||second==0||Math.Abs(first-second)<=CleanWindowSeconds;
    /// <summary>Removes one kill's contribution from its bounty row; a row already redeemed or forfeited is skipped, an emptied row is dropped.</summary>
    private static List<NativeVoucher> Withdraw(List<NativeVoucher> vouchers,NativeKillMark kill)
    {
        var output=vouchers.Select(Copy).ToList();
        var row=output.SingleOrDefault(value=>value.FactionId==kill.IssuerId&&value.Type=="bounty");
        if(row is null)return output;
        row.Value=Math.Max(0,row.Value-kill.Value);row.Quantity=Math.Max(0,row.Quantity-1);
        if(row.Quantity==0||row.Value==0)output.Remove(row);
        return output;
    }
    private static NativeVoucher Copy(NativeVoucher value)=>UnknownMembers.Carry(value,new NativeVoucher{FactionId=value.FactionId,FactionName=value.FactionName,Type=value.Type,Value=value.Value,Quantity=value.Quantity,
        AxValue=value.AxValue,IssuerSystem=value.IssuerSystem,Victims=value.Victims.Select(victim=>UnknownMembers.Carry(victim,new NativeVoucherVictim{FactionId=victim.FactionId,SuperpowerId=victim.SuperpowerId,Kills=victim.Kills})).ToList()});
    /// <summary>
    /// The AX zone settle step (<see cref="NativeAxZoneRuns.RequestSettle"/>; docs/TW-WAR-BOARDS-SPEC.md section 13.5): inside one data transaction, the ally
    /// points and a boss end the channel saw join the commander's stored run without a kill of his own: stage changes, and their bonuses into the AX bond
    /// row of the current system's controller (the row every AX kill pays), one voucherUpdate each. False: nothing to do (no live run, nothing changed).
    /// </summary>
    internal static bool SettleAxZone(AccountState account,INativeFactionDirectory? factions,long now,NativeAxZoneRuns? axZones=null,NativeServerAdminMessages? messages=null)
    {
        axZones??=NativeAxZoneRuns.Shared;messages??=NativeServerAdminMessages.Shared;factions??=NoFactionDirectory.Instance;
        if(account.NativeSave is not {} save||axZones.Current(account.NativeUserId) is not {} run)return false;
        var ledger=account.NativeCombat;
        // Ally points can come before the commander's first kill of the run: the record starts here then.
        var record=NativeAxZone.Record(ledger,run,save.Profile.CurrentSystem&SystemMask);
        var (roundBefore,scoreBefore,stageBefore)=(record.Round,record.Score,record.Stage);
        var step=NativeAxZone.Kill(record,null,0,account.NativeUserId,now,axZones.BossLive(account.NativeUserId,run.Scenario,record.Round),
            axZones.AllyTotal(account.NativeUserId,run.Scenario),axZones.BossDown(account.NativeUserId,run.Scenario,record.Round),mixedWaves:run.MixedWaves);
        if(!step.Scored)return false;
        if(step.Extra>0)
        {
            var (issuer,issuerName)=Awarding(factions,save,NativeAxBonds.ThargoidFactionId,false);
            var vouchers=ledger.Vouchers.Select(Copy).ToList();
            var row=vouchers.SingleOrDefault(entry=>entry.FactionId==issuer&&entry.Type=="bond");
            if(row is null)
            {
                if(Full(vouchers,"bond"))throw new NativeDataException(409,"The native voucher ledger is full.");
                vouchers.Add(row=new(){FactionId=issuer,FactionName=issuerName,Type="bond",IssuerSystem=save.Profile.CurrentSystem});
            }
            row.Value=checked(row.Value+step.Extra);row.AxValue=checked(row.AxValue+step.Extra);row.Quantity=checked(row.Quantity+step.Bonuses);
            if(row.Value>MaximumCredits||row.Quantity>MaximumQuantity)throw new NativeDataException(409,"The native voucher exceeds its bound.");
            ledger.Vouchers=vouchers;
        }
        NativeAxZone.LogScore(record,"settle",roundBefore,scoreBefore,stageBefore,step,mixedWaves:run.MixedWaves);
        axZones.Publish(account.NativeUserId,NativeAxZone.Progress(record));
        for(var i=0;i<step.Bonuses;i++)messages.Publish(account.NativeUserId,NativeGroundZone.VoucherUpdate);
        return true;
    }
    /// <summary>
    /// The ground zone settle step (<see cref="NativeGroundZoneRuns.RequestSettle"/>, the dropship booking): inside one data transaction, the deaths and
    /// captures the scenario channel counted score the commander's stored run without a kill of his own: objective bonds per capture of his side and the
    /// victory bond into his side's bond row (one voucherUpdate each), the loss. False: nothing to do (no live run, sides unknown, nothing new).
    /// </summary>
    internal static bool SettleGroundZone(AccountState account,INativeFactionDirectory? factions,Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? battlesites,
        long now,NativeGroundZoneRuns? zones=null,NativeServerAdminMessages? messages=null)
    {
        zones??=NativeGroundZoneRuns.Shared;messages??=NativeServerAdminMessages.Shared;factions??=NoFactionDirectory.Instance;
        if(account.NativeSave is not {} save||zones.Current(account.NativeUserId) is not {} run)return false;
        var ledger=account.NativeCombat;
        // The record starts with the commander's first kill or death at the site; the channel's counts before that wait for it (or for him at the site).
        NativeGroundZoneRecord record;
        if(ledger.GroundZone is {} known&&known.Run==NativeGroundZone.Key(run)){record=known;NativeGroundZone.Sides(record,run);}
        else if(NativeGroundZone.Locate(account,save,zones,battlesites) is {} zone)record=NativeGroundZone.Record(ledger,zone.Run,zone.Site,save.Profile.CurrentSystem);
        else return false;
        var field=zones.Tally(account.NativeUserId,run.Scenario);
        if(record.PlayerFaction==0||!NativeGroundZone.Due(record,field))return false;
        var vouchers=ledger.Vouchers.Select(Copy).ToList();
        var row=vouchers.SingleOrDefault(entry=>entry.FactionId==record.PlayerFaction&&entry.Type=="bond");
        if(row is null)
        {
            if(Full(vouchers,"bond"))throw new NativeDataException(409,"The native voucher ledger is full.");
            var name=factions.Factions(record.System)?.FirstOrDefault(value=>value.Id==record.PlayerFaction)?.Name??"";
            vouchers.Add(row=new(){FactionId=record.PlayerFaction,FactionName=name,Type="bond",IssuerSystem=record.System});
        }
        var pushes=NativeGroundZone.Score(record,field,row,now,MaximumCredits,MaximumQuantity);
        // A row made here and left unpaid is not kept (a bond row without credit would show an empty voucher).
        if(pushes>0||ledger.Vouchers.Any(entry=>entry.FactionId==record.PlayerFaction&&entry.Type=="bond"))ledger.Vouchers=vouchers;
        zones.Publish(account.NativeUserId,NativeGroundZone.Progress(record,now));
        for(var i=0;i<pushes;i++)messages.Publish(account.NativeUserId,NativeGroundZone.VoucherUpdate);
        return true;
    }
    /// <summary>
    /// Awarding faction for a kill in the current system (LOCAL POLICY, REPUTATION.md). The pack has no conflict pairs, so a bond's
    /// opponent is derived only when unambiguous: the victim is in a war/civil-war state and exactly one other listed faction of the
    /// system shares that state. Otherwise (and for bounties) the system controller, whose id is the system address (ordinal 0);
    /// without a local document the id is the system address as before and the name is the system name.
    /// </summary>
    private static (ulong Id,string Name) Awarding(INativeFactionDirectory factions,NativeCommanderSave save,ulong victim,bool warzone)
    {
        var system=save.Profile.CurrentSystem;
        if(factions.Factions(system) is {} table)
        {
            if(warzone&&table.FirstOrDefault(value=>value.Id==victim) is {} target)
            {
                var conflicts=target.States.Where(state=>state is "war" or "civilwar").ToArray();
                var opponents=conflicts.Length==0?[]:table.Where(value=>value.Id!=victim&&!value.Hidden&&value.States.Intersect(conflicts).Any()).ToArray();
                if(opponents.Length==1)return (opponents[0].Id,opponents[0].Name);
            }
            if(table.FirstOrDefault(value=>value.Controller) is {} controller)return (controller.Id,controller.Name);
        }
        return (system,SystemName(save));
    }
    /// <summary>
    /// Adds the shares the client reported for one kill to the bounty rows, one row per issuer (captured: qty +1 each), and returns their sum. A share
    /// above <see cref="MaximumKillBounty"/> or without an issuer is no plausible bounty and is left out, as one that no row can take. A share is only ever
    /// credited to its own issuer. Never refuses a kill for one bad share.
    /// </summary>
    internal static long CreditBounties(AccountState account,INativeFactionDirectory factions,DangerouslyOffline.NativeFormat.Replication.KillRewardCall call)
    {
        var save=Current(account);var ledger=account.NativeCombat;var vouchers=ledger.Vouchers.Select(Copy).ToList();var total=0L;var refused=0;
        foreach(var share in call.Shares)
        {
            if(share.Faction==0||share.Credits is 0 or >(ulong)MaximumKillBounty){refused++;continue;}
            var row=vouchers.SingleOrDefault(value=>value.FactionId==share.Faction&&value.Type=="bounty");
            if(row is null?Full(vouchers,"bounty"):row.Value+(long)share.Credits>MaximumCredits||row.Quantity>=MaximumQuantity){refused++;continue;}
            if(row is null)
            {
                var (name,system)=BountyIssuer(factions,save,share.Faction);
                vouchers.Add(row=new(){FactionId=share.Faction,FactionName=name,Type="bounty",IssuerSystem=system});
            }
            row.Value+=(long)share.Credits;row.Quantity++;total+=(long)share.Credits;
        }
        ledger.Vouchers=vouchers;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(refused>0?"warning":"info","business.combat","bounty.credited","Bounties of a kill credited as the client reported them.",
            new Dictionary<string,string?>{["rank"]=Number(call.Rank),["issuers"]=Number(call.Shares.Count),["refused"]=Number(refused),["value"]=Number(total)});
        return total;
    }
    /// <summary>No row for another faction fits: counted per type, so many bounties never refuse a bond.</summary>
    internal static bool Full(IEnumerable<NativeVoucher> vouchers,string type)=>vouchers.Count(value=>value.Type==type)>=MaximumVouchers;
    /// <summary>POLICY bound of one issuer's bounty on one victim (the largest seen is under a million).</summary>
    internal const long MaximumKillBounty=10_000_000;
    /// <summary>Only a minor faction's bounty changes its reputation: a power has no reputation row, and none was captured for a superpower's or the Pilots'
    /// Federation's own voucher (POLICY: no change).</summary>
    private static bool BountyReputation(ulong issuer)=>PowerName(issuer) is null&&!FactionIdentity.IsSuperpower(issuer);
    /// <summary>An issuer's name and the system its row belongs to: the current system when it lists the faction, else the faction's own.</summary>
    private static (string Name,ulong System) BountyIssuer(INativeFactionDirectory factions,NativeCommanderSave save,ulong id)
    {
        var current=save.Profile.CurrentSystem;
        if((factions.Factions(current)?.FirstOrDefault(value=>value.Id==id)?.Name??PowerName(id)) is {} known)return (known,current);
        if(FactionIdentity.IsSuperpower(id))return (FactionIdentity.SuperpowerName(id),current);
        foreach(var system in factions.PinnedListings(id).Prepend(FactionIdentity.HomeSystem(id)))
            if(system!=0&&factions.Factions(system)?.FirstOrDefault(value=>value.Id==id) is {} faction)return (faction.Name,system);
        return (id==current?SystemName(save):"",current);
    }
    /// <summary>The Powerplay power with this id, null for any other faction.</summary>
    private static string? PowerName(ulong id)=>Economy.StarsystemProfile.PowerIds.FirstOrDefault(value=>value.Value==id).Key;
    /// <summary>The current system's controlling faction, 0 when unknown (the shadow identity's "security" proxy).</summary>
    private static ulong Controller(INativeFactionDirectory factions,NativeCommanderSave save)=>factions.Factions(save.Profile.CurrentSystem)?.FirstOrDefault(value=>value.Controller)?.Id??0;
    /// <summary>The victim faction's superpower from the current system's document, else its home system's (0 when unknown).</summary>
    private static ulong VictimSuperpower(INativeFactionDirectory factions,ulong victim,ulong currentSystem)=>FactionIdentity.IsSuperpower(victim)?0
        :(factions.Factions(currentSystem)?.FirstOrDefault(value=>value.Id==victim)
          ??factions.Factions(FactionIdentity.HomeSystem(victim))?.FirstOrDefault(value=>value.Id==victim))?.Superpower??0;
    /// <summary>
    /// One info line per crime/commit (owner test readability, 2026-11-22): the client's crime type, cause, affectsNotoriety (value or absent), whether it
    /// sent recordFactionId (a bool, never the id), the location type, the server's decision and the on-foot mission that decided it (family, state, id).
    /// Decisions: excused.legal / excused.illegal (the job, NativeMissionServices.SettlementKillAuthority), masked.no-alarm (the siren rule: no settlement
    /// alarm, docs/justice/SETTLEMENT-ALARM.md), excused.ownColony, unrecorded (no
    /// recordFactionId: the client records nothing), war.undetected, no.jurisdiction, civil, fine, bounty. power: the client sent powerId (a Powerplay
    /// guard); siteMission: the victim's relation to an active on-foot job at that site (target, other faction, none). No commander name or id.
    /// </summary>
    private static void LogCrime(string crime,string cause,bool? affectsNotoriety,bool recorded,string locationType,bool againstAuthority,bool power,string siteMission,long quantity,bool replay,
        string decision,NativeMission? mission,long bounty)=>
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","justice","crime.commit","A crime report was decided.",new Dictionary<string,string?>
        {
            ["crimeType"]=crime,["cause"]=cause,["affectsNotoriety"]=affectsNotoriety switch{true=>"1",false=>"0",null=>"absent"},["recordFaction"]=recorded?"1":"0",
            ["locationType"]=locationType.Length>0?locationType:"absent",["againstAuthority"]=againstAuthority?"1":"0",["power"]=power?"1":"0",["siteMission"]=siteMission,["qty"]=quantity.ToString(CultureInfo.InvariantCulture),
            ["replay"]=replay?"1":"0",["decision"]=decision,["value"]=bounty.ToString(CultureInfo.InvariantCulture),
            ["missionFamily"]=mission?.Offer.Family,["missionState"]=mission?.State.ToString(CultureInfo.InvariantCulture),
            ["missionId"]=mission?.MissionId.ToString(CultureInfo.InvariantCulture),
        });
    /// <summary>The crime/commit query keys this server reads (COMBAT-ROUTES.md, PROVEN from the captured crimes); any other key is named by the probe.</summary>
    internal static readonly IReadOnlySet<string> KnownCrimeKeys=new HashSet<string>(StringComparer.Ordinal)
        {"cmdrId","victimFactionId","crimeType","lawsFactionId","locationType","locationId","uid","qty","cause","affectsNotoriety","againstAuthority","powerId",
         "recordFactionId","fTime"};
    /// <summary>The names (never the values) of the query keys outside <see cref="KnownCrimeKeys"/>, sorted, as bounded tokens; "none" when there are none.</summary>
    internal static string ExtraCrimeKeys(IReadOnlyDictionary<string,string> query)
    {
        List<string>? extra=null;
        foreach(var key in query.Keys)
            if(!KnownCrimeKeys.Contains(key))(extra??=[]).Add(NativeSettlementAlarms.Token(key)??"other");
        if(extra is null)return "none";
        extra.Sort(StringComparer.Ordinal);
        return string.Join(",",extra.Distinct().Take(16));
    }
    /// <summary>
    /// One <c>justice alarm.probe</c> line per on-foot crime (DIAGNOSTIC, docs/justice/SETTLEMENT-ALARM.md): the alarm the scenario channel reported in this
    /// settlement visit (<see cref="NativeSettlementAlarms.Probe"/>), whether the client sent recordFactionId, and the names of any unknown query keys.
    /// No commander, site, faction or mission id.
    /// </summary>
    private static void LogAlarmProbe(NativeSettlementAlarms.Probe probe,IReadOnlyDictionary<string,string> query,string crime,string locationType,bool recorded,bool replay)
    {
        if(DangerouslyOffline.Client.OfflineDiagnostics.Current is not {} diagnostics)return;
        var fields=NativeSettlementAlarms.Fields(probe);
        fields["crimeType"]=crime;fields["locationType"]=locationType.Length>0?locationType:"absent";fields["recordFaction"]=recorded?"1":"0";
        fields["replay"]=replay?"1":"0";fields["extraKeys"]=ExtraCrimeKeys(query);
        diagnostics.Write("info","justice","alarm.probe","What the server knew about the settlement alarm when an on-foot crime came (diagnostic).",fields);
    }
    /// <summary>How far apart a client retransmission can be (COMBAT-ROUTES.md: a crime retry came 34 s later with a later fTime and the same uid).</summary>
    internal const long RetrySeconds=600;
    /// <summary>
    /// Whether this crime/commit retransmits a crime already recorded: its uid is in <see cref="NativeCombatLedger.RecentCrimes"/> with a stamp of the same
    /// crime type and victim faction, at most <see cref="RetrySeconds"/> apart (fTime 0 on either side: type and victim only). EVIDENCE (TEST
    /// 2026-11-28): the uid is 2^33 plus a counter that restarts with each game session, so a uid alone recurs across sessions; a new crime with a
    /// recurring uid was answered with an older crime's bounty and recorded nothing. A uid without a stamp (recorded before the stamps) is a new crime.
    /// Read before the route by the hooks too (BGS, statistics, Powerplay), so all of them agree with the route.
    /// </summary>
    internal static bool CrimeReplay(NativeCombatLedger ledger,IReadOnlyDictionary<string,string>? query)=>query is not null
        &&Retransmission(ledger.RecentCrimes,ledger.CrimeStamps,query,query.GetValueOrDefault("crimeType")??"",
            ulong.TryParse(query.GetValueOrDefault("victimFactionId"),NumberStyles.None,CultureInfo.InvariantCulture,out var victim)?victim:0);
    /// <summary>Whether this npc/kill retransmits a kill already credited: as <see cref="CrimeReplay"/> (the kill uid comes from the same session
    /// counter), keyed by the victim's prototype, vessel type, rank and faction field (<see cref="KillKind"/>). A recurring uid used to pay no voucher.</summary>
    internal static bool KillReplay(NativeCombatLedger ledger,IReadOnlyDictionary<string,string>? query)=>query is not null
        &&Retransmission(ledger.RecentKills,ledger.KillStamps,query,KillKind(query),0);
    /// <summary>What identifies a kill besides its uid: the query's prototype, vesselType, rank and factionId as sent.</summary>
    internal static string KillKind(IReadOnlyDictionary<string,string> query)=>string.Join("|",query.GetValueOrDefault("prototype")??"",
        query.GetValueOrDefault("vesselType")??"",query.GetValueOrDefault("rank")??"",query.GetValueOrDefault("factionId")??"");
    private static bool Retransmission(List<string> recent,List<NativeUidStamp>? stamps,IReadOnlyDictionary<string,string> query,string kind,ulong faction)
    {
        if(!ulong.TryParse(query.GetValueOrDefault("uid"),NumberStyles.None,CultureInfo.InvariantCulture,out var uid))return false;
        var key=uid.ToString(CultureInfo.InvariantCulture);
        if(!recent.Contains(key)||stamps?.LastOrDefault(value=>value.Uid==key) is not {} stamp)return false;
        var time=FTime(query);
        return stamp.Kind==kind&&stamp.FactionId==faction&&(stamp.FTime==0||time==0||Math.Abs(time-stamp.FTime)<=RetrySeconds);
    }
    /// <summary>The stamps after recording <paramref name="key"/>: its old stamp replaced, stamps of uids no longer in <paramref name="recent"/> dropped.</summary>
    private static List<NativeUidStamp> Stamp(List<NativeUidStamp>? stamps,List<string> recent,string key,string kind,ulong faction,long time)
    {
        var output=(stamps??[]).Where(value=>value.Uid!=key&&recent.Contains(value.Uid)).ToList();
        output.Add(new(){Uid=key,Kind=kind,FactionId=faction,FTime=time});
        if(output.Count>MaximumRecent)output.RemoveRange(0,output.Count-MaximumRecent);
        return output;
    }
    private static List<string> Recent(List<string> values,string key){var output=values.Append(key).ToList();if(output.Count>MaximumRecent)output.RemoveRange(0,output.Count-MaximumRecent);return output;}
    private static string SystemName(NativeCommanderSave save)=>Name(save,save.Profile.CurrentSystem);
    private static string Name(NativeCommanderSave save,ulong address)=>save.SystemMetadata is {} metadata&&metadata.Address==(address&SystemMask)?metadata.Name:"";
    /// <summary>Pinned native key pair (see NativeTravelServices.Hyperspace): the recorded key for the current system, else address^1.</summary>
    private static string SystemKey(NativeCommanderSave save,ulong system)=>
        system==save.Profile.CurrentSystem?save.Profile.CurrentSystemKey:NativeSystemKeys.Text(system);
    private static string Hex(string text)=>Convert.ToHexStringLower(Encoding.UTF8.GetBytes(text));
    private static string HexText(string hex,string field)
    {
        if(hex.Length>512||hex.Length%2!=0)throw new NativeDataException(400,"Invalid native hex field: "+field);
        try{var text=Encoding.UTF8.GetString(Convert.FromHexString(hex));return text.Any(char.IsControl)?throw new NativeDataException(400,"Invalid native hex field: "+field):text;}
        catch(FormatException){throw new NativeDataException(400,"Invalid native hex field: "+field);}
    }
    /// <summary>The client's literal for a faction id it does not have (all-ones internally), written in place of the number.</summary>
    internal const string InvalidFactionLiteral="Invalid";
    /// <summary>
    /// A victim or killer faction id field: the id, or 0 with <c>Factionless</c> true when the client wrote <see cref="InvalidFactionLiteral"/> (exact,
    /// case-sensitive). STATIC (client 334925): the npc/kill builder 34343C0 and the death builder 33FCE00 append the literal "Invalid" when the
    /// faction id is -1 (all-ones), otherwise the id as %llu (formatter 53CDD0, format string at RVA 4E33F8C), so these builders never send "-1".
    /// <paramref name="acceptMinusOne"/> keeps npc/kill's older acceptance of "-1" (the same meaning); the killer fields never accepted it.
    /// Every other value stays a strict non-zero unsigned id ("Invalid native identity: &lt;field&gt;").
    /// </summary>
    internal static (ulong Id,bool Factionless) NativeFactionId(IReadOnlyDictionary<string,string> query,string field,bool acceptMinusOne=false)
    {
        var text=NativeProfileData.Field(query,field);
        return text==InvalidFactionLiteral||acceptMinusOne&&text=="-1"?(0,true):(ULong(query,field),false);
    }
    /// <summary>An optional killer faction (npcKillerFactionId): absent or faction-less both give 0 and leave the death report's key out.</summary>
    private static (ulong Id,bool Omitted) KillerFaction(IReadOnlyDictionary<string,string> query)
        =>query.ContainsKey("npcKillerFactionId")?NativeFactionId(query,"npcKillerFactionId"):(0,true);
    private static string Token(IReadOnlyDictionary<string,string> query,string field)
    {
        var text=NativeProfileData.Field(query,field);
        return text.Length is >0 and <=64&&text.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')?text:throw new NativeDataException(400,"Invalid native field: "+field);
    }
    private static HashSet<ulong> Ids(string text,int minimum)
    {
        var parts=text.Split(',',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length<minimum||parts.Length>MaximumIds)throw new NativeDataException(400,"Invalid native identity list.");
        var output=new HashSet<ulong>();
        foreach(var part in parts)
            if(!ulong.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var value)||value==0||!output.Add(value))throw new NativeDataException(400,"Invalid native identity list.");
        return output;
    }
    /// <summary>Bounded <c>key=value&amp;...</c> form with exactly the allowed keys (each at most once); empty segments are ignored.</summary>
    private static Dictionary<string,string> Form(byte[] body,params string[] allowed)
    {
        if(body.Length>MaximumFormBytes)throw new NativeDataException(413,"Native form exceeds its bound.");
        var output=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var pair in Encoding.UTF8.GetString(body).Split('&',StringSplitOptions.RemoveEmptyEntries))
        {
            var separator=pair.IndexOf('=');
            var name=separator<0?pair:pair[..separator];
            if(!allowed.Contains(name)||!output.TryAdd(name,Uri.UnescapeDataString(separator<0?"":pair[(separator+1)..])))
                throw new NativeDataException(400,"Invalid native form field.");
        }
        return output;
    }
    private static NativeDataReply Xml(XElement root)=>new(200,XmlHeader+root.ToString(SaveOptions.DisableFormatting));
}

/// <summary>Per-account combat ledger (AccountState.NativeCombat). Absent in older state files, which load as empty.</summary>
public sealed class NativeCombatLedger
{
    public List<NativeVoucher> Vouchers{get;set;}=[];
    public List<string> RecentKills{get;set;}=[];
    public List<string> RecentCrimes{get;set;}=[];
    /// <summary>The uids of recent crimes the war left unrecorded (docs/TW-WAR-BOARDS-SPEC.md 16.5), at most as many as <see cref="RecentCrimes"/>, so a retransmission
    /// gets the same reply wherever the commander is by then. Null (not written) before the first one and in older state.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UndetectedCrimes{get;set;}
    /// <summary>The uids of recent crimes an on-foot job excused (NativeMissionServices.SettlementKillAuthority: legal work, illegal work, the defence's
    /// raiders), at most as many as <see cref="RecentCrimes"/>: a retransmission gets the same empty reply after the mission moved on, and the BGS hook
    /// books no Murder for them (NativeBgsServices.RecordedMurder). Null (not written) before the first one and in older state.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExcusedCrimes{get;set;}
    /// <summary>What each recorded crime uid was (<see cref="NativeCombatServices.CrimeReplay"/>: a uid recurs across game sessions), at most as many as
    /// <see cref="RecentCrimes"/>. Null (not written) before the first one and in older state.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<NativeUidStamp>? CrimeStamps{get;set;}
    /// <summary>What each credited kill uid was (<see cref="NativeCombatServices.KillReplay"/>), at most as many as <see cref="RecentKills"/>. Null (not
    /// written) before the first one and in older state.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<NativeUidStamp>? KillStamps{get;set;}
    public List<NativeCrimeTally> Crimes{get;set;}=[];
    public NativeDockRecord? LastDock{get;set;}
    public NativeDeathRecord? Death{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeEscapeReceipt? EscapeReceipt{get;set;}
    /// <summary>Bounties recorded against the commander (one row per jurisdiction faction); empty in older state.</summary>
    public List<NativeBounty> Bounties{get;set;}=[];
    /// <summary>A surrender awaiting its resurrect (crime/handin); null otherwise.</summary>
    public NativeHandinRecord? Handin{get;set;}
    /// <summary>The latest bounty-paying kill not yet settled by its murder crime; null otherwise and in older state.</summary>
    public NativeKillMark? LastKill{get;set;}
    /// <summary>A clean (recordFactionId) murder that arrived before its kill; the next kill consumes it. Null otherwise.</summary>
    public NativeCleanMark? PendingClean{get;set;}
    /// <summary>The latest adjudicated crime's jurisdiction; null in older state.</summary>
    public NativeCrimeMark? LastCrime{get;set;}
    /// <summary>The latest ground conflict-zone run (NativeGroundZone); null otherwise and in older state.</summary>
    public NativeGroundZoneRecord? GroundZone{get;set;}
    /// <summary>The latest AX conflict zone run (NativeAxZone, docs/TW-WAR-BOARDS-SPEC.md section 13); null otherwise and in older state.</summary>
    public NativeAxZoneRecord? AxZone{get;set;}
    /// <summary>The current ship destroyed while the commander lived (ship/destroyed/vacant) and not yet replaced by a rebuy; null otherwise and in older state.</summary>
    public NativeVacantLoss? VacantLoss{get;set;}
    /// <summary>Played seconds (Statistics Exploration/Time_Played) from which notoriety decays (<see cref="NativeNotoriety"/>); null in older state.</summary>
    public long? NotorietyPlayedAt{get;set;}
}
/// <summary>A ship destroyed without the commander aboard (<see cref="NativeCombatServices.VacantLoss"/>): its report fields.</summary>
public sealed class NativeVacantLoss
{
    public uint VesselId{get;set;}
    public int Reason{get;set;}
    public string KillerName{get;set;}="";
    public ulong KillerFactionId{get;set;}
    public ulong Jurisdiction{get;set;}
}
/// <summary>One deathReport.inventoryLost row: a backpack item id and its quantity.</summary>
public sealed class NativeLostItem
{
    public uint Id{get;set;}
    public int Quantity{get;set;}
}
public sealed class NativeKillMark
{
    public string Uid{get;set;}="";
    public ulong VictimFactionId{get;set;}
    public ulong IssuerId{get;set;}
    public long Value{get;set;}
    /// <summary>The kill's fTime, 0 when the client sent none.</summary>
    public long FTime{get;set;}
}
public sealed class NativeCleanMark
{
    public ulong VictimFactionId{get;set;}
    public long FTime{get;set;}
}
public sealed class NativeBounty
{
    // Transient projection for the terminal. Legacy bounty rows carry no scope.
    internal string? Crime2Scope{get;init;}
    internal NativeFinePayment? AdditionalTo{get;init;}
    internal bool ReservedPart{get;init;}
    public ulong FactionId{get;set;}
    public string FactionName{get;set;}="";
    public ulong Superpower{get;set;}
    /// <summary>Fines plus bounties (what crime/pay and a detention settle).</summary>
    public long Value{get;set;}
    public bool Murder{get;set;}
    /// <summary>The fine part of <see cref="Value"/> (EVIDENCE: legalStates show one row per faction, "activefine" while only fines are recorded, else
    /// "activebounty" with the fines included: 300 + 50 of fines and a 100 bounty were one activebounty 450). 0 in older state (a bounty row).</summary>
    public long Fines{get;set;}
    /// <summary>A crime committed with the ship is recorded (<see cref="NativeCombatServices.ShipCrime"/>). False in older state.</summary>
    public bool ShipCrime{get;set;}
    /// <summary>The system of the latest crime booked on this row (the terminal's wanted list); null in older state and for a summons refusal row.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ulong? SystemAddress{get;set;}
}
/// <summary>The jurisdiction of the latest adjudicated crime and the system it was committed in.</summary>
public sealed class NativeCrimeMark
{
    public ulong FactionId{get;set;}
    public ulong System{get;set;}
}
public sealed class NativeHandinRecord
{
    public ulong MarketId{get;set;}
    public uint VesselId{get;set;}
}
/// <summary>One row per (awarding faction, type), aggregated as captured.</summary>
public sealed class NativeVoucher
{
    public ulong FactionId{get;set;}
    public string FactionName{get;set;}="";
    public string Type{get;set;}="";
    public long Value{get;set;}
    public long Quantity{get;set;}
    /// <summary>The part of <see cref="Value"/> earned by Thargoid kills (THG-07 AX bonds; POLICY: no faction reputation). 0 in older state.</summary>
    public long AxValue{get;set;}
    /// <summary>System the row was earned in (redeemable there). 0 in older state, where FactionId was that system address.</summary>
    public ulong IssuerSystem{get;set;}
    /// <summary>Bond victim factions (bounded by MaximumVictims) for the redemption reputation rule; empty in older state.</summary>
    public List<NativeVoucherVictim> Victims{get;set;}=[];
}
public sealed class NativeVoucherVictim
{
    public ulong FactionId{get;set;}
    /// <summary>The victim's superpower id at kill time (0 = unknown or none).</summary>
    public ulong SuperpowerId{get;set;}
    public long Kills{get;set;}
}
/// <summary>One recorded crime/commit or credited npc/kill (<see cref="NativeCombatLedger.CrimeStamps"/>, <see cref="NativeCombatLedger.KillStamps"/>):
/// its uid, what it was (the crime type; for a kill <see cref="NativeCombatServices.KillKind"/>), the victim faction (crimes; 0 for kills) and the client's fTime.</summary>
public sealed class NativeUidStamp
{
    public string Uid{get;set;}="";
    public string Kind{get;set;}="";
    public ulong FactionId{get;set;}
    public long FTime{get;set;}
}
public sealed class NativeCrimeTally
{
    public ulong VictimFactionId{get;set;}
    public string CrimeType{get;set;}="";
    public long Count{get;set;}
}
public sealed class NativeDockRecord
{
    public ulong MarketId{get;set;}
    public NativeLocationStringValue Location{get;set;}
}
public sealed class NativeDeathRecord
{
    /// <summary>The ship resurrect restores: the destroyed ship, or the current ship for a death outside it.</summary>
    public uint VesselId{get;set;}
    /// <summary>The reported vesselType (ship, vehicle, humanoid or empty). Older records are ship deaths.</summary>
    public string VesselType{get;set;}="ship";
    /// <summary>The reported vesselId of a death outside the ship (null when the client omitted it).</summary>
    public uint? ReportedVesselId{get;set;}
    public bool Taxi{get;set;}
    public int Reason{get;set;}
    public string KillerName{get;set;}="";
    public ulong KillerFactionId{get;set;}
    /// <summary>The death query carried no npcKillerFactionId, so the report leaves the key out (EVIDENCE). False in older records.</summary>
    public bool KillerFactionOmitted{get;set;}
    public ulong Jurisdiction{get;set;}
    public long LostBounty{get;set;}
    /// <summary>What the suit backpack held at the death (deathReport.inventoryLost); empty in older records.</summary>
    public List<NativeLostItem> InventoryLost{get;set;}=[];
    public List<NativeLostCargo> CargoLost{get;set;}=[];
    /// <summary>An on-foot death that resurrects by "rejoin" (aboard the unchanged ship, free) instead of the rebuy. Older records are false.</summary>
    public bool Rejoin{get;set;}
    /// <summary>An on-foot death while wanted by the jurisdiction: resurrects by "recover" (detention; the ship impounded only after a ship crime). Older records are false.</summary>
    public bool Recover{get;set;}
    /// <summary>The detaining faction of a recover death (the jurisdiction the commander is wanted by). 0 in older records: the killer faction.</summary>
    public ulong CriminalFactionId{get;set;}
    /// <summary>Crime2 on-foot death system before taxi reunion. Zero for legacy, ship loss and battle respawns.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ulong OnFootCrimeSystem{get;set;}
    /// <summary>The value of the organic data lost at the death (deathReport vouchersLost.organic); 0 in older records.</summary>
    public long LostOrganic{get;set;}
}
public sealed class NativeLostCargo
{
    public string Commodity{get;set;}="";
    public uint Quantity{get;set;}
    public long Value{get;set;}
}
