using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Server-side clear of a commander's legal state (owner request 2026-11-22: cancel violations from the server without waiting for a relog):
/// the game's bounty and fine rows (all, or those of named factions), the civil claims still open (all, of those factions, or by claim id),
/// the terminal's queued payments of what was cleared, and optionally notoriety. Used by the management op <c>native/justice-clear</c>
/// (<see cref="OfflineWorkspace.ClearJusticeAsync"/>) and available to justice code as one call.
/// <para><b>Live notify</b> (<see cref="Messages"/>, published after the commit through <see cref="NativeServerAdminMessages"/>, never IRC).
/// EVIDENCE (client 334925, read-only Ghidra): the legal manager registers <c>crimeUpdate</c> and <c>notoriety</c> at 3797D50 through the
/// base subscriber 966700 (vtable 51336B8, JSON slot 39F0 a bare return), so only the ServerAdmin RPC0 XML path reaches them, as for
/// <c>engineerUpdate</c> (ENGINEERING.md). The <c>crimeUpdate</c> handler 3787690 ignores the payload and arms manager+0x258 to 1.0 s; the
/// manager tick 3782A70 counts it down and then sends <c>GET 2.0/elite/commander/ship</c> for the current ship and replaces that ship's legal
/// map from the reply's <c>ship.legalStates</c> (FUN_1423ff890; skipped when the reply carries parentShipId). The <c>notoriety</c> handler
/// 37876B0 reads the root node's text as an unsigned number (strtoul) into manager+0x1fc (INFERENCE: the node value at +0x38 is the element
/// text). No official capture holds either message (the RPC0 XML roots of 128 captures: progressUpdate, newInboxMessage, engineerUpdate, ...).
/// UNKNOWN until a live test: whether the HUD and security follow that per-ship map.</para>
/// <para>Shadow identity (docs/SHADOW-BROKER-SPEC.md): its debts are cleared whether in force or dormant, with the same faction filter.</para>
/// <para>POLICY: credits and the wallet are never touched (nothing is refunded or charged); closed claims stay as history (open ones become
/// waived); a dead commander or a pending surrender is refused (the detention needs the held rows, NativeCombatServices.HandinBerth).
/// A refused summons whose bounty row is cleared is cleared by the next dispatch (NativeJusticeSummons.Step, outcome "game").</para>
/// </summary>
internal static class NativeJusticeClear
{
    /// <param name="Factions">Bounty and fine rows of these factions, and the open claims whose jurisdiction or claimant is one of them.</param>
    /// <param name="Claims">Open claims with these ids. With neither list everything is cleared.</param>
    /// <param name="Notoriety">Also reset notoriety to 0.</param>
    internal sealed record Request(IReadOnlyCollection<ulong>? Factions,IReadOnlyCollection<ulong>? Claims,bool Notoriety)
    {
        internal bool All=>Factions is null&&Claims is null;
    }
    internal sealed record Result(int BountyRows,long BountyValue,int QueuedFines,int Claims,int QueuedClaimPayments,int NotorietyBefore,int NotorietyAfter,
        bool NotorietyRequested,int RowsLeft,bool MarkedWantedCleared=false)
    {
        internal bool LegalChanged=>BountyRows>0||Claims>0||QueuedFines>0||MarkedWantedCleared;
        internal bool Changed=>LegalChanged||NotorietyBefore!=NotorietyAfter;
    }

    internal const string Declaration="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    /// <summary>The crimeUpdate push (its handler reads no payload: the root alone).</summary>
    internal const string CrimeUpdate=Declaration+"<crimeUpdate/>";
    internal static string NotorietyUpdate(int value)=>Declaration+"<notoriety>"+value.ToString(CultureInfo.InvariantCulture)+"</notoriety>";

    /// <summary>Applies <paramref name="request"/> to <paramref name="account"/> (inside the caller's transaction). Throws without change when refused.</summary>
    internal static Result Apply(AccountState account,Request request,long now)
    {
        var combat=account.NativeCombat;
        if(combat.Death is not null||account.NativeSave?.Snapshot.Alive==false)
            throw new InvalidOperationException("The commander is dead: clear the legal state after the resurrect.");
        if(combat.Handin is not null)throw new InvalidOperationException("A surrender is pending: the detention settles the bounties.");

        // Game rows: the pilot's and every shadow-identity debt, in force or dormant (Held only merges the identity's rows while its ship is in
        // use, so the identity's own list is filtered directly). The same faction filter applies to both.
        bool Matches(NativeBounty row)=>request.All||request.Factions?.Contains(row.FactionId)==true;
        var pilot=combat.Bounties.Where(Matches).ToList();
        var identity=account.NativeShadowBroker?.Identity;
        var debts=identity?.Debts.Where(Matches).ToList()??[];
        var factions=pilot.Concat(debts).Select(row=>row.FactionId).Distinct().ToArray();
        var value=NativeCombatServices.CriminalDebt(pilot.Concat(debts));
        if(factions.Length>0)NativeCombatServices.ClearCrimeRows(account,factions);
        if(identity is not null&&debts.Count>0)identity.Debts=identity.Debts.Where(row=>!Matches(row)).ToList();

        // Queued terminal payments of the cleared rows (they would only be skipped at the settlement).
        var ledger=account.NativeJustice;
        var queuedFines=0;var claims=0;var queuedClaims=0;
        if(ledger is not null)
        {
            queuedFines=ledger.PendingFines.RemoveAll(fine=>fine.Crime2Scope is null&&(request.All||factions.Contains(fine.FactionId)||request.Factions?.Contains(fine.FactionId)==true));
            foreach(var claim in ledger.Claims.Where(claim=>claim.Status==NativeJustice.Open&&Selected(request,claim)).ToList())
            {
                NativeJustice.Close(claim,NativeJustice.Waived,now);
                NativeJusticeSummons.ClaimClosed(account,claim,now);
                queuedClaims+=ledger.PendingPayments.RemoveAll(payment=>payment.ClaimId==claim.Id);
                claims++;
            }
        }

        var before=NativeNotoriety.Effective(account);
        if(request.Notoriety&&before>0)NativeNotoriety.Reduce(account,NativeNotoriety.Maximum);
        var after=NativeNotoriety.Effective(account);
        // Rows left: the pilot's plus every identity debt (in force or dormant).
        var left=combat.Bounties.Count+(account.NativeShadowBroker?.Identity?.Debts.Count??0);
        // The client uploads markedWanted with every save; with nothing left the stored copy follows the cleared state (a change the client is told).
        var wantedCleared=false;
        if(left==0&&account.NativeSave is {Profile.MarkedWanted:true} save)
        {
            account.NativeSave=save with{Profile=save.Profile with{MarkedWanted=false}};wantedCleared=true;
        }
        return new(factions.Length,value,queuedFines,claims,queuedClaims,before,after,request.Notoriety,left,wantedCleared);
    }

    private static bool Selected(Request request,NativeClaim claim)=>request.All
        ||request.Claims?.Contains(claim.Id)==true
        ||request.Factions is {} named&&(named.Contains(claim.JurisdictionId)||named.Contains(claim.ClaimantId));

    /// <summary>The RPC0 texts that tell the running client (none when nothing changed): crimeUpdate for a legal change, notoriety when it was reset.</summary>
    internal static IReadOnlyList<string> Messages(Result result)
    {
        var texts=new List<string>();
        if(result.LegalChanged)texts.Add(CrimeUpdate);
        if(result.NotorietyRequested&&result.NotorietyBefore!=result.NotorietyAfter)texts.Add(NotorietyUpdate(result.NotorietyAfter));
        return texts;
    }

    /// <summary>After the commit: publishes <see cref="Messages"/> to the commander's ServerAdmin outbox (delivered by the missions-role
    /// replication poll within 60 s, else dropped) and logs the counts (no identifiers). Returns the number of messages published.</summary>
    internal static int Notify(NativeServerAdminMessages outbox,uint nativeUserId,Result result,string source)
    {
        IReadOnlyList<string> texts=nativeUserId==0?[]:Messages(result);
        foreach(var text in texts)outbox.Publish(nativeUserId,text);
        OfflineDiagnostics.Current?.Write("info","business.combat","justice.clear","The commander's legal state was cleared by the server.",new Dictionary<string,string?>
        {
            ["source"]=source,["bountyRows"]=result.BountyRows.ToString(CultureInfo.InvariantCulture),["bountyValue"]=result.BountyValue.ToString(CultureInfo.InvariantCulture),
            ["queuedFines"]=result.QueuedFines.ToString(CultureInfo.InvariantCulture),["claims"]=result.Claims.ToString(CultureInfo.InvariantCulture),
            ["queuedClaimPayments"]=result.QueuedClaimPayments.ToString(CultureInfo.InvariantCulture),
            ["notoriety"]=result.NotorietyBefore.ToString(CultureInfo.InvariantCulture)+"->"+result.NotorietyAfter.ToString(CultureInfo.InvariantCulture),
            ["rowsLeft"]=result.RowsLeft.ToString(CultureInfo.InvariantCulture),["pushed"]=texts.Count.ToString(CultureInfo.InvariantCulture),
        });
        return texts.Count;
    }
}
