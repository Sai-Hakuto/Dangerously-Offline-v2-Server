using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Frontier justice slice 4: the court summons (testing_tools/living-world/backend/FRONTIER-JUSTICE-DESIGN.md 6.1-6.4, section 10 "Slice 4"). Off unless
/// server.json <c>online.justice.summons</c> is true (<see cref="JusticeSettings.Summons"/>). Everything here is POLICY unless tagged.
/// <para><b>Trigger (design 6.1).</b> An offence (O) claim past its due mark (5 h played, the late fee already added), open, owed, not queued for
/// payment. One summons per claimant collects all its overdue O claims (at most 16); at most 3 summonses are active at once. Misfire (M) and
/// doubtful (D) claims never summon (Principle #1). Attack (A) compensation claims are not in the ledger yet (slices 1-2 record none), so "an A
/// claim at once" has nothing to collect: an open question for the owner, not invented here.</para>
/// <para><b>Mission (L20).</b> A server-assigned <c>Mission_AltruismCredits</c> (<see cref="NativeServerMissions"/>, the client's own donation
/// template and texts, verified in the 334925 EN/RU localisation) given by the claimant at its court station: the lowest-id non-carrier market of
/// the claim's system that the claimant controls, has a mission board and renders. No such station (a power claimant, an unknown faction): the
/// summons waits (logged), it never borrows another faction's station. The amount is what the claims owe now. The panel adds the type-13 rank
/// param at 7 (the skull, INFERRED from the offer-level evidence of SERVER-DRIVEN-SPAWN.md B.0) and the type-41 hostile-ships warning (INFERRED on
/// a donation panel); both are removable in <see cref="NativeDonationFamily"/> if the live panel breaks.</para>
/// <para><b>Clock.</b> The summons runs <see cref="NativeJusticePolicy.SummonsDurationPlayed"/> (5 h under a Dictatorship or Prison colony) of played
/// time from the first RPC79/RPC90 that serves its mission (<see cref="Served"/>): a summons the commander cannot see never runs toward a refusal,
/// nor does one waiting for a free slot in a full mission log. The mission's own expiry follows the played deadline, so the panel counts down.</para>
/// <para><b>Ways out.</b> Turn-in at the court (the donation debit; +3 reputation flat to the claimant, settled in person); /pay summons (damages,
/// +5 % in space, no reputation); /pay bail (25 %, once per claim: the summons ends, the rest is due again 10 h played later); /pay lawyer (owed x
/// 1.25 + 10,000, the owner's override of 6.2; no transfer fee; notoriety -1 per full 25,000 of premium, at most 3, the terminal branch's rule).
/// Chat payments are queued and settle at the main menu (<see cref="NativeJusticeActions.Settle"/>).</para>
/// <para><b>Refusal (design 6.4, T1 and T4).</b> Abandoning the mission, or outliving the clock, hands the debt plus 50 % to the game: a bounty row
/// of the jurisdiction (never <c>LastCrime</c>; the client sees it only once slice 5 serves <c>legalStates</c>), the claimant's reputation set to
/// -100 with the prior value stored (Hostile: KOS and docking refusal INFERRED), and its ports closed (its board offers and its vouchers withheld,
/// L13/L14). Cleared by /pay summons on the refused case (debt plus 50 %), or when the game settles the bounty row (crime/pay, surrender,
/// detention); the reputation then returns to min(prior, -35).</para>
/// <para><b>Pursuit (design 6.3).</b> No working server spawn lever exists (SERVER-DRIVEN-SPAWN.md: the client spawns every NPC; the
/// <c>TrafficOverride</c> objective is layout-only evidence and AltruismCredits has no ambush texts). The level P1-P3 is computed and logged
/// (<c>justice.pursuit</c>) as the hook; nothing spawns.</para>
/// </summary>
internal static class NativeJusticeSummons
{
    internal const string MissionKind="justice.summons";
    internal const string Active="active",Settled="settled",Bailed="bailed",Refused="refused",Cleared="cleared",Withdrawn="withdrawn";
    private static readonly string[] Statuses=[Active,Settled,Bailed,Refused,Cleared,Withdrawn];
    /// <summary>A refused client-side timeout renews the mission expiry by this much; the next step sets the played deadline again.</summary>
    internal const long RenewalSeconds=600;
    internal const string MailSubject="Summons";

    internal static string MissionTag(NativeSummons summons)=>NativeServerMissions.Tag(MissionKind,summons.Id.ToString(CultureInfo.InvariantCulture));
    private static NativeJusticeLedger? Ledger(AccountState account)=>account.NativeJustice;
    private static NativeSummons? Find(AccountState account,string reference)=>ulong.TryParse(reference,NumberStyles.None,CultureInfo.InvariantCulture,out var id)
        ?Ledger(account)?.Summonses.FirstOrDefault(value=>value.Id==id):null;

    /// <summary>True when an active summons holds <paramref name="claimId"/> (the statute then waits; the claim joins no other summons).</summary>
    internal static bool Holds(NativeJusticeLedger ledger,ulong claimId)=>ledger.Summonses.Any(value=>value.Status==Active&&value.ClaimIds.Contains(claimId));
    /// <summary>True when an active or refused summons holds <paramref name="claimId"/>: the claim is never evicted from the full claims list (the
    /// refusal payment and the switch-off release need it).</summary>
    internal static bool Pinned(NativeJusticeLedger ledger,ulong claimId)=>ledger.Summonses.Any(value=>value.Status is Active or Refused&&value.ClaimIds.Contains(claimId));
    /// <summary>The summons (active or refused) that holds <paramref name="claimId"/>, else null.</summary>
    internal static NativeSummons? Of(NativeJusticeLedger ledger,ulong claimId)=>ledger.Summonses.LastOrDefault(value=>value.Status is Active or Refused&&value.ClaimIds.Contains(claimId));
    /// <summary>L13: the claimant withholds its mission board offers while it summons the commander or after a refusal.</summary>
    internal static bool Withholds(AccountState account,ulong faction)=>faction!=0&&Ledger(account)?.Summonses.Any(value=>value.ClaimantId==faction&&value.Status is Active or Refused)==true;
    /// <summary>L14: after a refusal the claimant's vouchers are withheld (omitted from voucher/list, refused by voucher/redeem).</summary>
    internal static bool WithholdsVouchers(AccountState account,ulong faction)=>faction!=0&&Ledger(account)?.Summonses.Any(value=>value.ClaimantId==faction&&value.Status==Refused)==true;
    internal static long Duration(NativeSummons summons)=>summons.Government is "dictatorship" or "prisoncolony"?NativeJusticePolicy.SummonsDurationStrictPlayed:NativeJusticePolicy.SummonsDurationPlayed;
    /// <summary>What the summons' claims owe now (open claims only).</summary>
    internal static long Owed(NativeJusticeLedger ledger,NativeSummons summons)=>Claims(ledger,summons).Aggregate(0L,(sum,claim)=>Math.Min(NativeStationModel.MaximumCredits,sum+NativeJustice.Owed(claim)));
    internal static List<NativeClaim> Claims(NativeJusticeLedger ledger,NativeSummons summons)=>
        summons.ClaimIds.Select(id=>ledger.Claims.FirstOrDefault(claim=>claim.Id==id)).Where(claim=>claim is {Status:NativeJustice.Open}).Select(claim=>claim!).ToList();
    private static long Percent(long amount,long percent)=>(long)Math.Round(amount*(decimal)percent/100m,MidpointRounding.AwayFromZero);

    // ---------------- the step (every data call: OfflineGameData) ----------------

    /// <summary>
    /// The summons rules at this data call, in its transaction: with the switch off, everything is released (<see cref="Release"/>); with it on, the
    /// deadlines run, settled summonses close, refusals the game settled clear, outlived summonses are refused, overdue offence claims are summoned
    /// or join their claimant's summons, and each active summons keeps its mission (amount and played deadline) and pursuit level. Never throws for
    /// world data it lacks (a missing court only waits).
    /// </summary>
    internal static void Step(AccountState account,JusticeSettings settings,INativeMissionWorld? world,long now)
    {
        if(!settings.Summons){Release(account,now);return;}
        if(account.NativeSave is null||Ledger(account) is not {} ledger)return;
        if(ledger.Claims.Count==0&&ledger.Summonses.Count==0)return;
        NativeJustice.Sweep(account,now);
        var played=NativeNotoriety.Played(account);
        foreach(var summons in ledger.Summonses.Where(value=>value.Status==Active).ToList())
            if(Owed(ledger,summons)<=0)Close(account,summons,Settled,"paid",now);
        foreach(var summons in ledger.Summonses.Where(value=>value.Status==Refused&&value.RefusalBounty>0).ToList())
            if(!BountyStands(account,summons))Clear(account,summons,"game",now);
        foreach(var summons in ledger.Summonses.Where(value=>value.Status==Active).ToList())
            if(summons.StartedPlayed is {} started&&played>=checked(started+Duration(summons))&&!summons.ClaimIds.Any(id=>NativeJustice.Queued(ledger,id)))
                Refuse(account,summons,world,"expired",now);
        // Trigger: overdue offence claims, one summons per claimant.
        var due=ledger.Claims.Where(claim=>claim.Class==NativeJustice.Offence&&claim.Status==NativeJustice.Open&&played>=claim.DuePlayed&&NativeJustice.Owed(claim)>0
            &&!NativeJustice.Queued(ledger,claim.Id)&&!Holds(ledger,claim.Id)).GroupBy(claim=>claim.ClaimantId).ToList();
        foreach(var group in due)
        {
            if(ledger.Summonses.Any(value=>value.ClaimantId==group.Key&&value.Status==Refused))continue; // refused: no new summons until cleared
            if(ledger.Summonses.FirstOrDefault(value=>value.ClaimantId==group.Key&&value.Status==Active) is {} open)
            {
                // A summons with a queued bail or lawyer payment keeps its quoted claims: a new claim joins after that payment settles (or is dropped).
                if(open.ClaimIds.Any(id=>NativeJustice.Queued(ledger,id)))continue;
                foreach(var claim in group.OrderBy(value=>value.Id))if(open.ClaimIds.Count<NativeJusticePolicy.MaximumSummonsClaims)open.ClaimIds.Add(claim.Id);
                continue;
            }
            if(ledger.Summonses.Count(value=>value.Status==Active)>=NativeJusticePolicy.MaximumSummons)
            {
                Diagnostic("debug","justice.summons.waiting","An overdue claim waits for a summons slot (3 active).",null);
                continue;
            }
            Issue(account,ledger,group.OrderBy(value=>value.Id).Take(NativeJusticePolicy.MaximumSummonsClaims).ToList(),world,played,now);
        }
        foreach(var summons in ledger.Summonses.Where(value=>value.Status==Active).ToList())
        {
            var owed=Owed(ledger,summons);summons.Amount=owed;
            var left=summons.StartedPlayed is {} started?Math.Max(0,started+Duration(summons)-played):Duration(summons);
            var giver=new NativeServerMissions.Giver(summons.System,summons.SystemName,summons.Market,summons.MarketName,summons.ClaimantId,summons.ClaimantName);
            NativeServerMissions.Keep(account,MissionTag(summons),giver,now,owed,now+Math.Max(RenewalSeconds,left));
            Pursuit(summons,owed,played);
        }
    }

    /// <summary>The court station: the lowest-id non-carrier market of <paramref name="system"/> the claimant controls, with a mission board, that the
    /// client can render; null when there is none (a power claimant, a faction outside the system's table, no data).</summary>
    internal static (ulong Market,string Name,string SystemName)? Court(INativeMissionWorld? world,ulong system,ulong claimant)
    {
        if(world?.Factions(system)?.FirstOrDefault(value=>value.Id==claimant)?.Name is not {Length:>0} name||world.System(system) is not {} economy)return null;
        var market=economy.Markets.Where(value=>!value.IsFleetCarrier&&value.ControllingFaction==name&&value.Name.Length is >0 and <=128
            &&world.MissionStation(value.MarketId)&&NativeMissionServices.MissionUsable(world,system,value)).OrderBy(value=>value.MarketId).FirstOrDefault();
        return market is null?null:(market.MarketId,market.Name,economy.Name);
    }

    private static void Issue(AccountState account,NativeJusticeLedger ledger,List<NativeClaim> claims,INativeMissionWorld? world,long played,long now)
    {
        var first=claims[0];
        if(Court(world,first.System,first.ClaimantId) is not var (market,marketName,systemName))
        {
            Diagnostic("debug","justice.summons.no-court","An overdue claim has no court station (no market of the claimant in its system); no summons yet.",
                new(){["government"]=first.Government??"unknown"});
            return;
        }
        if(ledger.Summonses.Count>=NativeJusticePolicy.MaximumSummonsRows)
        {
            var evict=ledger.Summonses.FindIndex(value=>value.Status is not(Active or Refused));
            if(evict<0)return;
            ledger.Summonses.RemoveAt(evict);
        }
        ledger.SummonsSequence=checked(ledger.SummonsSequence+1);
        var summons=new NativeSummons
        {
            Id=ledger.SummonsSequence,ClaimantId=first.ClaimantId,ClaimantName=first.ClaimantName,JurisdictionId=first.JurisdictionId,System=first.System,
            SystemName=NativeJustice.ClipName(systemName),Market=market,MarketName=NativeJustice.ClipName(marketName),Government=first.Government,
            ClaimIds=claims.Select(value=>value.Id).ToList(),Amount=claims.Aggregate(0L,(sum,claim)=>Math.Min(NativeStationModel.MaximumCredits,sum+NativeJustice.Owed(claim))),
            IssuedPlayed=played,IssuedUtc=now,Status=Active,
        };
        ledger.Summonses.Add(summons);
        Mail(account,MailSubject,summons.ClaimantName+" summons you to "+summons.MarketName+" in "+summons.SystemName+" to settle "+NativeJustice.Credits(summons.Amount)
            +" ("+claims.Count+(claims.Count==1?" overdue claim":" overdue claims")+"). The case is in your mission log as a donation to them.\n"
            +"You have "+Hours(Duration(summons))+" from the moment it appears in the log.\n"
            +"Settle in person: turn the mission in at "+summons.MarketName+" (+"+NativeJusticePolicy.SummonsRep.ToString(CultureInfo.InvariantCulture)+" reputation with them).\n"
            +"Or by chat (paid at your next Save and Exit): /pay summons, /pay bail, /pay lawyer. /summons shows the case.\n"
            +"Abandoning the mission, or letting the time run out, makes you Wanted (the debt plus "+NativeJusticePolicy.RefusalSurchargePercent+"% as a bounty) and Hostile to "
            +summons.ClaimantName+", and closes their missions and vouchers to you.",now);
        Diagnostic("info","justice.summons.issued","An overdue offence claim summoned the commander.",new(){["claims"]=claims.Count.ToString(CultureInfo.InvariantCulture),
            ["amount"]=summons.Amount.ToString(CultureInfo.InvariantCulture),["government"]=summons.Government??"unknown"});
    }

    /// <summary>RPC79/RPC90 served the summons mission: its clock starts now (once).</summary>
    internal static void Served(AccountState account,string reference,long now)
    {
        if(Find(account,reference) is not {Status:Active,StartedPlayed:null} summons)return;
        summons.StartedPlayed=NativeNotoriety.Played(account);
        Diagnostic("info","justice.summons.served","The summons mission reached the client; its clock starts.",new(){["duration"]=Duration(summons).ToString(CultureInfo.InvariantCulture)});
    }

    // ---------------- the mission's turn-in and abandon (NativeServerMissions) ----------------

    /// <summary>
    /// The turn-in at the court (donation-style): charges what the claims owe now, closes them as paid (damages), closes the summons and adds the flat
    /// <see cref="NativeJusticePolicy.SummonsRep"/> to the claimant. A queued chat payment for the same claims is dropped (the turn-in supersedes
    /// it). Null (refused, the mission stays): not active, nothing owed, or not enough credits.
    /// </summary>
    internal static NativeServerMissions.Settled? TurnIn(AccountState account,string reference,long now)
    {
        if(Find(account,reference) is not {Status:Active} summons||account.NativeSave is null)return null;
        var ledger=Ledger(account)!;var claims=Claims(ledger,summons);
        var owed=claims.Aggregate(0L,(sum,claim)=>checked(sum+NativeJustice.Owed(claim)));
        if(owed<=0)return null;
        var save=NativeStationModel.Current(account);
        if(save.Snapshot.Credits<owed)return null;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-owed}});
        ledger.PendingPayments.RemoveAll(value=>summons.ClaimIds.Contains(value.ClaimId));
        foreach(var claim in claims)
        {
            var amount=NativeJustice.Owed(claim);
            claim.Paid=checked(claim.Paid+amount);claim.Settlement=NativeJusticeActions.Damages;NativeJustice.Close(claim,NativeJustice.Paid,now);
            NativeJusticeActions.WalletRow(account,new(){ClaimId=claim.Id,Amount=amount,QueuedUtc=now,SettledUtc=now,Source="summons"});
        }
        var before=NativeReputationServices.Value(account,summons.ClaimantId);
        var delta=NativeReputationServices.Adjust(account,summons.ClaimantId,NativeJusticePolicy.SummonsRep);
        NativeReputationServices.BandMail(account,summons.ClaimantId,summons.ClaimantName,before,NativeReputationServices.Value(account,summons.ClaimantId),now);
        summons.Status=Settled;summons.Outcome="turnin";summons.ClosedUtc=now;summons.Pursuit=0;summons.Amount=owed;
        Diagnostic("info","justice.summons.settled","The summons was settled in person at the court.",new(){["amount"]=owed.ToString(CultureInfo.InvariantCulture),
            ["reputation"]=NativeReputationServices.Format(delta)});
        return new(owed,delta==0?[]:[(summons.ClaimantId,summons.System,delta)]);
    }

    /// <summary>The mission was abandoned: the refusal (once; a retried abandon finds no mission). Always accepted.</summary>
    internal static bool Abandoned(AccountState account,string reference,INativeMissionWorld? world,long now)
    {
        if(Find(account,reference) is {Status:Active} summons)Refuse(account,summons,world,"abandoned",now);
        return true;
    }

    // ---------------- refusal and its clearing (design 6.4) ----------------

    /// <summary>
    /// The refusal: the open claims close as refused; the debt plus <see cref="NativeJusticePolicy.RefusalSurchargePercent"/> becomes a bounty row of
    /// the jurisdiction (T1; no LastCrime, no ship crime, so no impound or quiet recover path; skipped and logged when the bounty table is full); the
    /// claimant's reputation goes to -100 with the prior value stored (T4); its ports close (L13, L14); the mission is removed; one mail.
    /// </summary>
    internal static void Refuse(AccountState account,NativeSummons summons,INativeMissionWorld? world,string reason,long now)
    {
        var ledger=Ledger(account)!;var claims=Claims(ledger,summons);
        var owed=claims.Aggregate(0L,(sum,claim)=>Math.Min(NativeStationModel.MaximumCredits,sum+NativeJustice.Owed(claim)));
        NativeServerMissions.Remove(account,MissionTag(summons));
        if(owed<=0){Close(account,summons,Settled,"paid",now);return;}
        var amount=Math.Min(NativeStationModel.MaximumCredits,checked(owed+Percent(owed,NativeJusticePolicy.RefusalSurchargePercent)));
        foreach(var claim in claims)NativeJustice.Close(claim,NativeJustice.Refused,now);
        ledger.PendingPayments.RemoveAll(value=>summons.ClaimIds.Contains(value.ClaimId));
        // T1: the bounty row (the game's own record; crime/pay, surrender and detention settle it).
        var combat=account.NativeCombat;var bounty=0L;
        var row=combat.Bounties.FirstOrDefault(value=>value.FactionId==summons.JurisdictionId);
        if(row is null&&combat.Bounties.Count<NativeCombatServices.MaximumBounties)
        {
            var name=summons.JurisdictionId==summons.ClaimantId?summons.ClaimantName
                :world?.Factions(summons.System)?.FirstOrDefault(value=>value.Id==summons.JurisdictionId)?.Name??"Faction "+summons.JurisdictionId.ToString(CultureInfo.InvariantCulture);
            row=new NativeBounty{FactionId=summons.JurisdictionId,FactionName=name,
                Superpower=world?.Factions(summons.System)?.FirstOrDefault(value=>value.Id==summons.JurisdictionId)?.Superpower??0};
            combat.Bounties=[..combat.Bounties,row];
        }
        if(row is not null){var before=row.Value;row.Value=Math.Min(NativeStationModel.MaximumCredits,checked(row.Value+amount));bounty=row.Value-before;}
        else Diagnostic("warning","justice.summons.bounty-full","The refusal bounty row was not recorded: the bounty table is full.",null);
        // T4: Hostile.
        var prior=NativeReputationServices.Value(account,summons.ClaimantId);
        if(prior>NativeJusticePolicy.HostileReputation)NativeReputationServices.Adjust(account,summons.ClaimantId,NativeJusticePolicy.HostileReputation-prior);
        NativeReputationServices.BandMail(account,summons.ClaimantId,summons.ClaimantName,prior,NativeReputationServices.Value(account,summons.ClaimantId),now);
        summons.ReputationBefore=prior;summons.RefusalBounty=bounty;summons.Amount=amount;summons.Status=Refused;summons.Outcome=reason;
        summons.RefusedPlayed=NativeNotoriety.Played(account);summons.ClosedUtc=now;summons.Pursuit=0;
        Mail(account,MailSubject,"You refused the summons of "+summons.ClaimantName+" ("+(reason=="expired"?"the time ran out":"you abandoned it")+").\n"
            +"The case is now the game's: you are Wanted by "+(row?.FactionName??summons.ClaimantName)+" (bounty "+NativeJustice.Credits(amount)+", the debt plus "
            +NativeJusticePolicy.RefusalSurchargePercent+"%), "+summons.ClaimantName+" is Hostile to you, and their missions and vouchers are closed to you.\n"
            +"Clear it: /pay summons "+summons.Id.ToString(CultureInfo.InvariantCulture)+" ("+NativeJustice.Credits(amount)+", paid at your next Save and Exit), or pay the bounty at a security contact.",now);
        Diagnostic("info","justice.summons.refused","The summons was refused; the case passed to the game.",new(){["reason"]=reason,["amount"]=amount.ToString(CultureInfo.InvariantCulture),
            ["bounty"]=bounty>0?"recorded":"none",["government"]=summons.Government??"unknown"});
    }

    /// <summary>The refusal's bounty row still stands (the game has not settled it). A refusal with no recorded row only clears by payment.</summary>
    private static bool BountyStands(AccountState account,NativeSummons summons)=>
        summons.RefusalBounty<=0||account.NativeCombat.Bounties.Any(value=>value.FactionId==summons.JurisdictionId&&value.Value>0);

    /// <summary>
    /// Clears a refusal: paid by chat (<paramref name="how"/> "paid": the refusal's part of the bounty row is removed) or settled by the game ("game":
    /// the row is already gone). The reputation returns to min(prior, -35) (never lowered here); ports reopen.
    /// </summary>
    internal static void Clear(AccountState account,NativeSummons summons,string how,long now)
    {
        if(how!="game"&&summons.RefusalBounty>0)RemoveBounty(account,summons);
        RestoreReputation(account,summons,now);
        summons.Status=Cleared;summons.Outcome=how;summons.ClosedUtc=now;
        Diagnostic("info","justice.summons.cleared","A refused summons was cleared.",new(){["how"]=how});
    }
    private static void RemoveBounty(AccountState account,NativeSummons summons)
    {
        var combat=account.NativeCombat;
        if(combat.Bounties.FirstOrDefault(value=>value.FactionId==summons.JurisdictionId) is not {} row)return;
        row.Value=Math.Max(row.Fines,row.Value-summons.RefusalBounty);
        if(row.Value<=0){combat.Bounties=combat.Bounties.Where(value=>!ReferenceEquals(value,row)).ToList();if(combat.Bounties.Count==0)combat.Handin=null;}
        summons.RefusalBounty=0;
    }
    private static void RestoreReputation(AccountState account,NativeSummons summons,long now)
    {
        if(summons.ReputationBefore is not {} prior)return;
        var target=Math.Min(prior,NativeJusticePolicy.HostileRestoreCeiling);var current=NativeReputationServices.Value(account,summons.ClaimantId);
        if(current<target)
        {
            NativeReputationServices.Adjust(account,summons.ClaimantId,target-current);
            NativeReputationServices.BandMail(account,summons.ClaimantId,summons.ClaimantName,current,NativeReputationServices.Value(account,summons.ClaimantId),now);
        }
    }

    /// <summary>Ends a summons without a refusal (paid by any channel, bailed, waived) and removes its mission.</summary>
    internal static void Close(AccountState account,NativeSummons summons,string status,string outcome,long now)
    {
        NativeServerMissions.Remove(account,MissionTag(summons));
        summons.Status=status;summons.Outcome=outcome;summons.ClosedUtc=now;summons.Pursuit=0;
        Diagnostic("info","justice.summons.closed","A summons ended.",new(){["status"]=status,["outcome"]=outcome});
    }

    /// <summary>A claim of an active summons closed (paid by chat, waived by a dispute): the summons ends when nothing is owed any more.</summary>
    internal static void ClaimClosed(AccountState account,NativeClaim claim,long now)
    {
        if(Ledger(account) is not {} ledger||ledger.Summonses.FirstOrDefault(value=>value.Status==Active&&value.ClaimIds.Contains(claim.Id)) is not {} summons)return;
        if(Owed(ledger,summons)<=0)Close(account,summons,Settled,claim.Status==NativeJustice.Waived?"waived":"paid",now);
    }

    /// <summary>
    /// The switch is off: every summons is released. An active one is withdrawn and its mission removed; a refused one is lifted (its bounty part
    /// removed, the reputation restored, its claims reopened as plain slice 2 offence claims). Any stray summons mission is removed.
    /// </summary>
    internal static void Release(AccountState account,long now)
    {
        var stray=account.NativeMissions.Active.Where(mission=>NativeServerMissions.Kind(mission)==MissionKind).Select(mission=>mission.ServerAssigned!).ToList();
        if(Ledger(account) is not {} ledger||!ledger.Summonses.Any(value=>value.Status is Active or Refused))
        {
            foreach(var tag in stray)NativeServerMissions.Remove(account,tag);
            return;
        }
        foreach(var summons in ledger.Summonses.Where(value=>value.Status is Active or Refused))
        {
            // The game already settled the refusal's bounty row (crime/pay, surrender, detention): it is cleared, never reopened (no double charge).
            if(summons.Status==Refused&&summons.RefusalBounty>0&&!BountyStands(account,summons))
            {
                RestoreReputation(account,summons,now);
                ledger.PendingPayments.RemoveAll(value=>value.Mode==NativeJusticeActions.Refusal&&summons.ClaimIds.Contains(value.ClaimId));
                summons.Status=Cleared;summons.Outcome="game";summons.ClosedUtc=now;summons.Pursuit=0;
                continue;
            }
            if(summons.Status==Refused)
            {
                if(summons.RefusalBounty>0)RemoveBounty(account,summons);
                RestoreReputation(account,summons,now);
                foreach(var claim in ledger.Claims.Where(value=>summons.ClaimIds.Contains(value.Id)&&value.Status==NativeJustice.Refused)){claim.Status=NativeJustice.Open;claim.ClosedUtc=null;claim.UpdatedUtc=now;}
                ledger.PendingPayments.RemoveAll(value=>value.Mode==NativeJusticeActions.Refusal&&summons.ClaimIds.Contains(value.ClaimId));
            }
            else ledger.PendingPayments.RemoveAll(value=>value.Mode is NativeJusticeActions.Bail or NativeJusticeActions.Lawyer&&summons.ClaimIds.Contains(value.ClaimId));
            summons.Status=Withdrawn;summons.Outcome="switch-off";summons.ClosedUtc=now;summons.Pursuit=0;
        }
        foreach(var tag in stray)NativeServerMissions.Remove(account,tag);
        Diagnostic("info","justice.summons.released","online.justice.summons is off: every summons and refusal was released.",null);
    }

    // ---------------- chat payments (bail, lawyer, refusal; settled at the main menu) ----------------

    internal sealed record Price(long Total,long Amount,long Fee,int Notoriety);
    /// <summary>
    /// The price of paying <paramref name="summons"/> by <paramref name="mode"/> now, or null when that mode does not apply to its state: bail (25 % of
    /// what is owed, +5 % in space) and lawyer (owed x 1.25 + 10,000, no transfer fee; the notoriety reduction) for an active summons; refusal (the
    /// refused amount, +5 % in space) for a refused one.
    /// </summary>
    internal static Price? PriceOf(NativeJusticeLedger ledger,NativeSummons summons,string mode,bool remote)
    {
        switch(mode)
        {
            case NativeJusticeActions.Bail when summons.Status==Active:
            {
                var bail=Percent(Owed(ledger,summons),NativeJusticePolicy.BailPercent);var fee=remote?NativeJusticeActions.Fee(bail):0;
                return bail<=0?null:new(bail+fee,bail,fee,0);
            }
            case NativeJusticeActions.Lawyer when summons.Status==Active:
            {
                var owed=Owed(ledger,summons);
                if(owed<=0)return null;
                var premium=checked((long)Math.Round(owed*NativeJusticeActions.LawyerMarkup,MidpointRounding.AwayFromZero)+NativeJusticeActions.LawyerFee);
                return new(checked(owed+premium),owed,premium,(int)Math.Min(NativeJusticeActions.LawyerNotorietyMax,premium/NativeJusticeActions.LawyerNotorietyStep));
            }
            case NativeJusticeActions.Refusal when summons.Status==Refused:
            {
                var fee=remote?NativeJusticeActions.Fee(summons.Amount):0;
                return summons.Amount<=0?null:new(summons.Amount+fee,summons.Amount,fee,0);
            }
            default:return null;
        }
    }

    /// <summary>
    /// Applies a settled chat payment of <paramref name="summons"/> (the credits already moved): bail pays 25 % across the claims (once per claim),
    /// moves their due mark 10 h played on and ends the summons; the lawyer pays the claims in full (settlement "lawyer"), lowers notoriety and ends
    /// the summons; a refusal payment clears the refusal. Returns the claims and what each was charged.
    /// </summary>
    internal static List<(NativeClaim Claim,long Charged)> Apply(AccountState account,NativeSummons summons,string mode,Price price,bool remote,long queuedUtc,long now)
    {
        var ledger=Ledger(account)!;var played=NativeNotoriety.Played(account);var paid=new List<(NativeClaim,long)>();
        void Row(NativeClaim claim,long amount,long fee)
        {
            NativeJusticeActions.WalletRow(account,new(){ClaimId=claim.Id,Amount=amount,Fee=fee,Remote=remote,QueuedUtc=queuedUtc,SettledUtc=now,Source="chat",Mode=mode});
            paid.Add((claim,amount+fee));
        }
        switch(mode)
        {
            case NativeJusticeActions.Bail:
            {
                var claims=Claims(ledger,summons);var owed=claims.Aggregate(0L,(sum,claim)=>sum+NativeJustice.Owed(claim));var left=price.Amount;
                for(var i=0;i<claims.Count;i++)
                {
                    var claim=claims[i];
                    var share=i==claims.Count-1?left:Math.Min(left,(long)Math.Round(price.Amount*(decimal)NativeJustice.Owed(claim)/Math.Max(1,owed),MidpointRounding.AwayFromZero));
                    left-=share;
                    claim.Paid=checked(claim.Paid+share);claim.Bailed=true;claim.DuePlayed=checked(played+NativeJusticePolicy.BailDuePlayed);claim.UpdatedUtc=now;
                    Row(claim,share,i==0?price.Fee:0);
                }
                Close(account,summons,Bailed,"bail",now);
                break;
            }
            case NativeJusticeActions.Lawyer:
            {
                var claims=Claims(ledger,summons);
                for(var i=0;i<claims.Count;i++)
                {
                    var claim=claims[i];var owed=NativeJustice.Owed(claim);
                    claim.Paid=checked(claim.Paid+owed);claim.Settlement=NativeJusticeActions.Lawyer;NativeJustice.Close(claim,NativeJustice.Paid,now);
                    Row(claim,owed,i==0?price.Fee:0);
                }
                if(price.Notoriety>0)NativeNotoriety.Reduce(account,price.Notoriety);
                Close(account,summons,Settled,"lawyer",now);
                break;
            }
            case NativeJusticeActions.Refusal:
            {
                var claim=ledger.Claims.FirstOrDefault(value=>summons.ClaimIds.Contains(value.Id));
                if(claim is not null)Row(claim,price.Amount,price.Fee);
                Clear(account,summons,"paid",now);
                break;
            }
        }
        return paid;
    }

    // ---------------- pursuit hook (design 6.3; no spawn lever) ----------------

    /// <summary>P1 while active and served; P2 after 5 h played or from 20,000 owed; P3 from 100,000 owed; below 5,000 owed never past P1. Logged on
    /// change as the hook a future spawn lever will read (SERVER-DRIVEN-SPAWN.md: none works today, so nothing spawns).</summary>
    internal static int PursuitLevel(NativeSummons summons,long owed,long played)
    {
        if(summons.Status!=Active||summons.StartedPlayed is not {} started||owed<=0)return 0;
        if(owed<NativeJusticePolicy.PursuitP1Cap)return 1;
        if(owed>=NativeJusticePolicy.PursuitP3Owed)return 3;
        return played-started>=NativeJusticePolicy.PursuitP2Played||owed>=NativeJusticePolicy.PursuitP2Owed?2:1;
    }
    private static void Pursuit(NativeSummons summons,long owed,long played)
    {
        var level=PursuitLevel(summons,owed,played);
        if(level==summons.Pursuit)return;
        summons.Pursuit=level;
        Diagnostic("info","justice.pursuit","Summons pursuit level changed; no server spawn lever exists, so nothing is spawned (SERVER-DRIVEN-SPAWN.md).",
            new(){["level"]="P"+level.ToString(CultureInfo.InvariantCulture),["lever"]="none",["government"]=summons.Government??"unknown"});
    }

    // ---------------- texts ----------------

    /// <summary>The /account and /summons lines of the active and refused summonses (empty when none).</summary>
    internal static string AccountLines(AccountState account)
    {
        if(Ledger(account) is not {} ledger)return "";
        var played=NativeNotoriety.Played(account);var text=new StringBuilder();
        foreach(var summons in ledger.Summonses.Where(value=>value.Status is Active or Refused))
        {
            if(text.Length>0)text.Append('\n');
            var id=summons.Id.ToString(CultureInfo.InvariantCulture);
            if(summons.Status==Refused)
            {
                text.Append("Refused summons ").Append(id).Append(": ").Append(summons.ClaimantName).Append(" - Wanted (bounty ").Append(NativeJustice.Credits(summons.Amount))
                    .Append("), Hostile, their missions and vouchers closed. Clear: /pay summons ").Append(id).Append(" (+5% in space) or pay the bounty at a security contact.");
                continue;
            }
            var owed=Owed(ledger,summons);
            var bail=PriceOf(ledger,summons,NativeJusticeActions.Bail,false);var lawyer=PriceOf(ledger,summons,NativeJusticeActions.Lawyer,false);
            var bailUsed=Claims(ledger,summons).Any(claim=>claim.Bailed);
            text.Append("SUMMONS ").Append(id).Append(": ").Append(summons.ClaimantName).Append(" summons you to ").Append(summons.MarketName).Append(" (")
                .Append(summons.SystemName).Append(") to settle ").Append(NativeJustice.Credits(owed)).Append(". ")
                .Append(summons.StartedPlayed is {} started?"Refused in "+Hours(Math.Max(0,started+Duration(summons)-played))+"."
                    :"The clock ("+Hours(Duration(summons))+") starts when the mission appears in your log.")
                .Append(summons.Pursuit>0?" Pursuit P"+summons.Pursuit.ToString(CultureInfo.InvariantCulture)+".":"")
                .Append("\n  In person: turn the mission in there (+").Append(NativeJusticePolicy.SummonsRep.ToString(CultureInfo.InvariantCulture)).Append(" reputation).")
                .Append("\n  /pay summons ").Append(id).Append(": ").Append(NativeJustice.Credits(owed)).Append(" (+5% in space).");
            if(bail is not null&&!bailUsed)text.Append("\n  /pay bail ").Append(id).Append(": ").Append(NativeJustice.Credits(bail.Amount))
                .Append(" (+5% in space); ends the summons, the rest is due again in ").Append(Hours(NativeJusticePolicy.BailDuePlayed)).Append('.');
            if(lawyer is not null)text.Append("\n  /pay lawyer ").Append(id).Append(": ").Append(NativeJustice.Credits(lawyer.Total)).Append(" (x1.25 + 10,000)")
                .Append(lawyer.Notoriety>0?", notoriety -"+lawyer.Notoriety.ToString(CultureInfo.InvariantCulture):", notoriety unchanged (-1 per 25,000 of the lawyer's premium)").Append('.');
        }
        return text.ToString();
    }
    private static string Hours(long seconds){seconds=Math.Max(0,seconds);return (seconds/3600>0?seconds/3600+" h ":"")+seconds%3600/60+" min of play";}

    /// <summary>A server mail from EDO (the chat-command sender), replacing an older unread one of the same subject. Never throws.</summary>
    private static void Mail(AccountState account,string subject,string body,long now)
    {
        if(account.NativeSave is null)return;
        try
        {
            var save=NativeStationModel.Current(account);
            var inbox=save.Inbox.Where(old=>!(old.From==NativeChatCommands.Sender&&!old.Read&&old.Subject==subject)).ToArray();
            var mail=NativeInboxMessage.Create(inbox,Math.Max(0,now),0,subject,body) with{From=NativeChatCommands.Sender};
            NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(inbox,mail)});
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {Diagnostic("warning","justice.summons.mail-failed","A summons mail could not be stored.",null,error);}
    }
    private static void Diagnostic(string level,string name,string message,Dictionary<string,string?>? fields,Exception? error=null)=>
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(level,"business.combat",name,message,fields,error);

    // ---------------- copies and validation ----------------

    internal static NativeSummons Copy(NativeSummons value)=>UnknownMembers.Carry(value,new NativeSummons
    {
        Id=value.Id,ClaimantId=value.ClaimantId,ClaimantName=value.ClaimantName,JurisdictionId=value.JurisdictionId,System=value.System,SystemName=value.SystemName,
        Market=value.Market,MarketName=value.MarketName,Government=value.Government,ClaimIds=value.ClaimIds.ToList(),Amount=value.Amount,IssuedPlayed=value.IssuedPlayed,
        IssuedUtc=value.IssuedUtc,StartedPlayed=value.StartedPlayed,Status=value.Status,Outcome=value.Outcome,ClosedUtc=value.ClosedUtc,RefusedPlayed=value.RefusedPlayed,
        RefusalBounty=value.RefusalBounty,ReputationBefore=value.ReputationBefore,Pursuit=value.Pursuit,
    });
    /// <summary>Load-time validation of the summons rows (part of <see cref="NativeJustice.Valid"/>).</summary>
    internal static bool Valid(NativeJusticeLedger ledger)
    {
        var rows=ledger.Summonses;
        if(rows is null)return false;
        if(rows.Count>NativeJusticePolicy.MaximumSummonsRows||rows.Any(value=>value is null))return false;
        static bool Credit(long value)=>value is >=0 and <=NativeStationModel.MaximumCredits;
        static bool Name(string? value)=>value is not null&&value.Length<=NativeJusticePolicy.MaximumNameChars;
        if(rows.Any(value=>value.Id==0||value.Id>ledger.SummonsSequence||value.Status is null||!Statuses.Contains(value.Status)||value.ClaimIds is null
            ||value.ClaimIds.Count is 0 or >NativeJusticePolicy.MaximumSummonsClaims||value.ClaimIds.Any(id=>id==0||id>ledger.Sequence)
            ||!Name(value.ClaimantName)||!Name(value.SystemName)||!Name(value.MarketName)||!Credit(value.Amount)||!Credit(value.RefusalBounty)
            ||value.Government is {Length:>NativeJusticePolicy.MaximumGovernmentChars}||value.Outcome is {Length:>32}||value.Pursuit is <0 or >3
            ||value.ReputationBefore is {} rep&&!(double.IsFinite(rep)&&rep is >=NativeReputationServices.Minimum and <=NativeReputationServices.Maximum)))return false;
        if(rows.Select(value=>value.Id).Distinct().Count()!=rows.Count)return false;
        return rows.Count(value=>value.Status==Active)<=NativeJusticePolicy.MaximumSummons;
    }
}

/// <summary>One court summons (FRONTIER-JUSTICE-DESIGN.md 9.1 <c>Summonses</c>; slice 4). Server-side, in the justice ledger.</summary>
public sealed class NativeSummons
{
    public ulong Id{get;set;}
    /// <summary>The claimant (the jurisdiction for an offence claim): the mission's giver, Hostile after a refusal.</summary>
    public ulong ClaimantId{get;set;}
    public string ClaimantName{get;set;}="";
    /// <summary>The jurisdiction that records the refusal bounty row.</summary>
    public ulong JurisdictionId{get;set;}
    /// <summary>The court: the claim's system and the claimant's station there.</summary>
    public ulong System{get;set;}
    public string SystemName{get;set;}="";
    public ulong Market{get;set;}
    public string MarketName{get;set;}="";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Government{get;set;}
    /// <summary>The claims it collects (at most 16).</summary>
    public List<ulong> ClaimIds{get;set;}=[];
    /// <summary>Active: what the claims owed at the last step; refused: the refusal amount (debt plus 50 %).</summary>
    public long Amount{get;set;}
    public long IssuedPlayed{get;set;}
    public long IssuedUtc{get;set;}
    /// <summary>Played seconds when RPC79/RPC90 first served the mission (the clock); null until then.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? StartedPlayed{get;set;}
    /// <summary>active, settled, bailed, refused, cleared (a refusal paid or settled by the game) or withdrawn (the switch turned off).</summary>
    public string Status{get;set;}=NativeJusticeSummons.Active;
    /// <summary>How it ended: turnin, paid, waived, bail, lawyer, abandoned, expired, game, switch-off.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? ClosedUtc{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? RefusedPlayed{get;set;}
    /// <summary>The part of the jurisdiction's bounty row this refusal added (0: none recorded, or already removed).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long RefusalBounty{get;set;}
    /// <summary>The claimant's reputation before the refusal set it to -100.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public double? ReputationBefore{get;set;}
    /// <summary>The pursuit level last logged (0-3; design 6.3).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int Pursuit{get;set;}
}
