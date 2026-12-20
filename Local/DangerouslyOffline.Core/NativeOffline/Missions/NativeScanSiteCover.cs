using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER RULE (2026-11-23, docs/missions/SCAN-DEFENDERS.md): killing the skimmers that guard a defended planetary scan site gives the commander no bounty, crime,
/// Wanted state or notoriety. A narrow crime excuse on the crime/commit excuse path (beside NativeMissionServices.SettlementKillAuthority and SiteCover):
/// every gate must hold, so it is never a licence for free crimes in the whole system.
/// <list type="bullet">
/// <item>an active, not server-assigned planetary scan of a defended offer (<see cref="NativePlanetaryScanFamily.Defended"/>);</item>
/// <item>the commander is in its target system and not at a station (locationType station: a docking or concourse crime is never covered);</item>
/// <item>the site is placed and the job runs: state 7 (survey) or 5 (scanned), or 4 / 1 within <see cref="GraceSeconds"/> of the upload
/// (<see cref="NativeMission.ScanUploaded"/>);</item>
/// <item>body gate: the body the commander last approached (commander/approachbody, <see cref="NativeMissionLedger.ApproachedBody"/>) is the body the client
/// placed the point of interest on (<see cref="NativeMission.BodyAddress"/>); an unknown body on either side is not covered;</item>
/// <item>the victim is the site owner (the offer's target faction), or there is no victim and the crime is an access crime
/// (<see cref="NativeCombatServices.AccessCrime"/>).</item>
/// </list>
/// INFERRED / unknown until the first live run: which crime a POI skimmer kill reports, its locationType and victim faction. The <c>justice crime.scan-site</c>
/// line names every field and the gate that refused, so that run tells.
/// </summary>
internal static class NativeScanSiteCover
{
    /// <summary>POLICY: the grace window after the upload (the return state has no timer, so an open-ended cover would last for ever).</summary>
    internal const long GraceSeconds=600;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>The decision: <paramref name="Mission"/> is the defended scan in the current system (null: none, nothing to log); <paramref name="Gate"/> is
    /// "covered" or the first gate that refused.</summary>
    internal readonly record struct Verdict(bool Covered,NativeMission? Mission,string Gate);

    internal static Verdict Check(AccountState account,ulong currentSystem,ulong victim,string crime,string locationType,long now)
    {
        if(account.NativeMissions is not {} ledger)return default;
        Verdict? first=null;
        foreach(var mission in ledger.Active)
        {
            if(mission.ServerAssigned is not null||!NativePlanetaryScanFamily.Defended(mission.Offer)
                ||(mission.Offer.DestinationSystem&SystemMask)!=(currentSystem&SystemMask))continue;
            var gate=Gate(ledger,mission,victim,crime,locationType,now);
            if(gate=="covered")return new(true,mission,gate);
            first??=new(false,mission,gate);
        }
        return first??default;
    }

    private static string Gate(NativeMissionLedger ledger,NativeMission mission,ulong victim,string crime,string locationType,long now)
    {
        if(locationType=="station")return "station";
        var running=mission.State switch
        {
            NativePlanetaryScanFamily.Survey or NativePlanetaryScanFamily.Scanned=>"ok",
            NativePlanetaryScanFamily.Uploaded or NativePlanetaryScanFamily.Return=>mission.ScanUploaded==0?"state.noUpload":now>mission.ScanUploaded+GraceSeconds?"state.graceOver":"ok",
            _=>"state",
        };
        if(running!="ok")return running;
        if(mission.BodyAddress==0)return "body.unknown";
        if(ledger.ApproachedBody==0)return "body.notApproached";
        if(ledger.ApproachedBody!=mission.BodyAddress)return "body.other";
        if(victim==mission.Offer.DestinationFaction&&victim!=0)return "covered";
        if(victim==0&&NativeCombatServices.AccessCrime(crime))return "covered";
        return victim==0?"victim.noneNotAccess":"victim.notOwner";
    }

    /// <summary>One <c>justice crime.scan-site</c> line per crime report while a defended scan runs in the current system: every crime field, the gate and the
    /// body pair (DIAGNOSTIC for the first live run; no decision reads it).</summary>
    internal static void Log(Verdict verdict,AccountState account,IReadOnlyDictionary<string,string> query,string crime,string cause,string locationType,ulong location,
        ulong victim,bool recorded,bool againstAuthority,bool? affectsNotoriety,long quantity,bool replay,string decision,long now)
    {
        if(verdict.Mission is not {} mission)return;
        static string N(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
        OfflineDiagnostics.Current?.Write("info","justice","crime.scan-site","A crime report while a defended planetary scan runs in this system.",new Dictionary<string,string?>
        {
            ["crimeType"]=crime,["cause"]=cause,["locationType"]=locationType.Length>0?locationType:"absent",["locationId"]=N(location),
            ["victim"]=victim==0?"none":victim==mission.Offer.DestinationFaction?"owner":"other",["victimFaction"]=N(victim),["recordFaction"]=recorded?"1":"0",
            ["againstAuthority"]=againstAuthority?"1":"0",["power"]=query.ContainsKey("powerId")?"1":"0",
            ["affectsNotoriety"]=affectsNotoriety switch{true=>"1",false=>"0",null=>"absent"},["qty"]=quantity.ToString(CultureInfo.InvariantCulture),
            ["replay"]=replay?"1":"0",["gate"]=verdict.Gate,["covered"]=verdict.Covered?"1":"0",["decision"]=decision,
            ["missionId"]=N(mission.MissionId),["missionState"]=mission.State.ToString(CultureInfo.InvariantCulture),["scene"]=mission.Offer.PoiScene,
            ["missionBody"]=N(mission.BodyAddress),["approachedBody"]=N(account.NativeMissions.ApproachedBody),
            ["uploadedAgo"]=mission.ScanUploaded==0?"none":(now-mission.ScanUploaded).ToString(CultureInfo.InvariantCulture),
            ["extraKeys"]=NativeCombatServices.ExtraCrimeKeys(query),
        });
    }
}
