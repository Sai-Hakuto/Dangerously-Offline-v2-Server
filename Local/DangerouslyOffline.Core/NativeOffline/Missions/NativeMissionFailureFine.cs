using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The mission-failure fine held by the server. EVIDENCE (captured delivery abandon, NativeDeliveryFamily.PenaltyResult): the abandon/failure RPC87
/// carries i150 = trunc(1.1 × the depot cash fine), q158 = the giver faction, s160 = its name. EVIDENCE (TEST 2026-11-22 19:45:55 UTC, smuggle failed on
/// a scan, 1 t PersonalWeapons, cost_mean 4508): the game then showed a fine of 4958 = i150 on the HUD; the client sent no crime/commit and its journal
/// has no CommitCrime (only "Scanned", ScanType Cargo). So the HUD fine is the client's own record of i150, not a scan crime.
/// <para>Before this the server held nothing: the terminal could not show the fine, crime/pay could not settle it, and the next legalStates the server
/// served (commander/ship of the current ship) could drop it. Now i150 is added as a fine to the bounty/fine row of q158 (the same row crime/commit fines
/// use: <see cref="NativeBounty.Fines"/>, legalStates "activefine" while the row holds fines only). INFERRED: the client keys its fine to q158 (the
/// giver), as the reply names no other faction. Not a ship crime (no impound), no notoriety, no LastCrime.</para>
/// </summary>
internal static class NativeMissionFailureFine
{
    /// <summary>Adds <paramref name="amount"/> (i150) as a fine of faction <paramref name="faction"/> (q158). No-op for 0, no faction or the "none" marker.</summary>
    internal static bool Record(AccountState account,NativeMission mission,long amount,ulong faction,string name)
    {
        if(amount<=0||faction is 0 or ulong.MaxValue||faction==FactionIdentity.Independent)return false;
        if(NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2)return RecordCrime2(account,mission,amount,faction);
        var rows=account.NativeCombat.Bounties;
        var row=rows.SingleOrDefault(value=>value.FactionId==faction);
        if(row is null)
        {
            // The crime/commit bound (NativeCombatServices): the shadow identity's rows count too. A full ledger only skips the fine, never fails the failure.
            if(rows.Count+NativeShadowBroker.IdentityRows(account)>=NativeCombatServices.MaximumBounties)
            {
                OfflineDiagnostics.Current?.Write("warning","missions","failure.fine.full","The mission-failure fine could not be held: the bounty ledger is full.",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture)});
                return false;
            }
            var superpower=faction==mission.Offer.GiverFaction?mission.Offer.GiverSuperpower:faction==mission.Offer.DestinationFaction?mission.Offer.DestinationSuperpower:0;
            rows.Add(row=new(){FactionId=faction,FactionName=name,Superpower=superpower});
        }
        row.Value=Math.Min(NativeStationModel.MaximumCredits,checked(row.Value+amount));
        row.Fines=Math.Min(row.Value,checked(row.Fines+amount));
        OfflineDiagnostics.Current?.Write("info","missions","failure.fine","The mission-failure fine is held by the server.",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["amount"]=amount.ToString(CultureInfo.InvariantCulture)});
        return true;
    }

    /// <summary>
    /// A 337337 commander (crime2 model, docs/v2/CRIME2-SLICE1.md): the fine joins the crime2 ledger as a confirmed fine of the giver faction q158 in the
    /// current system (crime2/commander then serves it; the client rebuilds its whole legal table from that snapshot, CRIME2-SHAPES.md "Snapshot risk").
    /// INFERRED, as v1: no 4.5 capture of a mission-failure fine; not a ship crime (no notoriety). A full ledger skips the fine, never fails the failure.
    /// </summary>
    private static bool RecordCrime2(AccountState account,NativeMission mission,long amount,ulong faction)
    {
        var ledger=account.NativeCrime2??=new();
        if(!ledger.Factions.TryGetValue(faction,out var row))
        {
            if(ledger.Factions.Count>=NativeCrime2Ledger.MaximumJurisdictions)
            {
                OfflineDiagnostics.Current?.Write("warning","missions","failure.fine.full","The mission-failure fine could not be held: the crime2 ledger is full.",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture)});
                return false;
            }
            ledger.Factions[faction]=row=new();
        }
        row.Fine=NativeCrime2Ledger.Add(row.Fine,(ulong)amount);
        if(account.NativeSave?.Profile.CurrentSystem is {} system&&system!=0&&!row.Systems.Contains(system)&&row.Systems.Count<NativeCrime2Ledger.MaximumSystems)row.Systems.Add(system);
        OfflineDiagnostics.Current?.Write("info","missions","failure.fine","The mission-failure fine is held by the server (crime2).",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["amount"]=amount.ToString(CultureInfo.InvariantCulture)});
        return true;
    }
}
