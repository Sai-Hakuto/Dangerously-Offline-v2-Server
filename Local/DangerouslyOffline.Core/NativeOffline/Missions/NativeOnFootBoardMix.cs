namespace DangerouslyOffline.Core;

/// <summary>
/// The concourse terminal's family mix (rule D13 of <see cref="NativeMissionDiversity"/>, docs/v2/MISSION-FAMILY-REVIEW-1220.md): the weight of each
/// on-foot family on the ground surface of a board.
/// <para>EVIDENCE (private captures 2026-10-31 to 2026-11-19, client 334925; aggregates only): 48 terminal queries (RPC80 byte 20 = 8) in 10 concourse
/// visits, 503 offers once each visit's tab queries are merged (a template's count in a visit is its largest count in any query of the visit). The
/// weight of a family is its template's mean offers per visit. 88 of the 503 official offers (17%) use templates no family serves (ProductionHeist,
/// Sabotage_Production, Collect_Contact, Heist_POI); they are left out, so the served families share the surface in the official proportions among
/// themselves. No 4.5 capture holds a terminal board, so the mix is the 334925 one.</para>
/// <para>POLICY: <see cref="Floor"/> for a family the visits hardly show (the escape-pod defence, 1 of 14 defence offers) and for any family without a row
/// (a new family is never shut out); the station delivery (owner request 2026-12-03, a courier template no official terminal listed: 0 of 503) keeps
/// <see cref="StationDelivery"/>.</para>
/// </summary>
internal static class NativeOnFootBoardMix
{
    /// <summary>POLICY: the least weight of an enabled on-foot family.</summary>
    internal const double Floor=0.3;
    /// <summary>POLICY: the station delivery's weight (no official terminal evidence; about a median family).</summary>
    internal const double StationDelivery=1.0;
    /// <summary>EVIDENCE: mean offers per official terminal visit, by family key (template in the comment).</summary>
    private static readonly Dictionary<string,double> PerVisit=new(StringComparer.Ordinal)
    {
        ["OnFootSalvage"]=5.4,                      // Salvage_MB 80083
        ["OnFootAssassination"]=5.1,                // Assassination_MB 80009
        ["OnFootSalvageIllegal"]=2.2,               // SalvageIllegal_MB 80084
        ["OnFootCollect"]=2.1,                      // Collect_MB 80023
        ["OnFootHackDownloadOvert"]=2.0,            // Hack_Download_MB 80031
        ["OnFootMassacre"]=1.9,                     // Massacre_MB 80055
        ["OnFootHeistOvert"]=1.6,                   // Heist_MB 80041
        ["OnFootAssassinationIllegalCovert"]=1.4,   // AssassinationIllegal_Covert_MB 80011
        ["OnFootAssassinationIllegal"]=1.3,         // AssassinationIllegal_MB 80010
        ["OnFootHackUpload"]=1.3,                   // Hack_Upload_Covert_MB 80035
        ["OnFootHackDownload"]=1.2,                 // Hack_Download_Covert_MB 80032
        ["OnFootHackUploadOvert"]=1.2,              // Hack_Upload_MB 80034
        ["OnFootDeliveryContact"]=1.2,              // Delivery_Contact_MB 80029
        ["OnFootOnslaughtIllegal"]=1.1,             // OnslaughtIllegal_MB 80060
        ["OnFootSabotage"]=1.1,                     // Sabotage_Power_MB 80071
        ["OnFootSmuggleContact"]=1.1,               // Smuggle_Contact_MB 80091
        ["OnFootAssassinationCovert"]=1.0,          // Assassination_Covert_MB 80014
        ["OnFootHeist"]=0.9,                        // Heist_Covert_MB 80042
        ["OnFootOnslaught"]=0.9,                    // Onslaught_MB 80059
        ["OnFootAssassinationIllegalNCD"]=0.9,      // AssassinationIllegal_NCD_MB 80013
        ["OnFootHeistNCD"]=0.9,                     // Heist_NCD_MB 80043
        ["OnFootAssassinationHard"]=0.8,            // Assassination_Hard_MB 80015
        ["OnFootAssassinationIllegalHard"]=0.8,     // AssassinationIllegal_Hard_MB 80012
        ["OnFootSalvageIllegalAbandoned"]=0.8,      // SalvageIllegal_BS_MB 80085
        ["OnFootDefenceCanister"]=0.75,             // Defence_MacGuffin_MB_*Canister 80027 (13 of the 14 defence offers)
        ["OnFootMassacreIllegal"]=0.7,              // MassacreIllegal_MB 80056
        ["OnFootHackDownloadOffline"]=0.6,          // Hack_Download_Offline_MB 80033
        ["OnFootSabotageCovert"]=0.5,               // Sabotage_Power_Covert_MB 80072
        ["OnFootOnslaughtOffline"]=0.4,             // Onslaught_Offline_MB 80061
        ["OnFootSalvageAbandoned"]=0.3,             // Salvage_BS_MB 80086
    };
    /// <summary>The family keys of the evidence table (tests: each names a family).</summary>
    internal static IEnumerable<string> EvidenceKeys=>PerVisit.Keys;
    private static readonly AsyncLocal<bool> suspended=new();
    /// <summary>TEST SEAM (the review harness's before/after and the tests): D13 is skipped in this execution flow until the scope is disposed.</summary>
    internal static bool Suspended=>suspended.Value;
    internal static IDisposable Suspend(){var before=suspended.Value;suspended.Value=true;return new Scope(before);}
    private sealed class Scope(bool before):IDisposable{public void Dispose()=>suspended.Value=before;}
    /// <summary>The family's weight on the ground surface (never below <see cref="Floor"/>).</summary>
    internal static double Weight(NativeMissionFamily family)=>family.Key==NativeOnFootStationDeliveryFamily.FamilyKey?StationDelivery
        :Math.Max(Floor,PerVisit.GetValueOrDefault(family.Key));
}
