using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER TEST AID, no reputation requirement on the boards (EDO_MISSION_NO_REP_REQUIREMENT=1, default off; maintainer 2026-11-18, test server only: "убрать требования
/// к репутации"). On: every served offer drops its reputation requirement record (type 18 <c>$MissionUtil_Contract_ReputationRequired;</c>), so the client
/// shows no "Locked due to reputation requirements" row. Applied once, where every offer record is built (<see cref="NativeMissionServices"/> Offer:
/// the mission board, the passenger lounge, the on-foot terminal and the NPC concourse/settlement givers), so every family is covered.
/// <para>EVIDENCE for omission as the "no requirement" form: of 1141 official board offers of the private corpus v4, 841 carry no type-18 record and 300 carry
/// one ("fb" 172, "cb" 127, "ab" 1; SPACE-MISSIONS-REGISTRY.md dimension G). The meaning of the letters is UNKNOWN: "ab" is the least strict code seen but
/// nothing proves it is below every standing (one offer, no lock state on the wire), while a missing record is the official shape of most offers and the shape
/// our boards served, unlocked, before the inferred families added the record (b1a6b397, 98db08b0).</para>
/// <para>Only the served board record changes: the stored offer, its accept payload (the commander reputations of BlobB), the accept itself (the server
/// has no reputation gate) and every reputation effect of accept, turn-in, abandon and failure stay as they are. Off: the rows are returned unchanged
/// (the same list instance), so the boards are byte-identical.</para>
/// </summary>
internal static class NativeMissionNoRepRequirement
{
    internal const string Variable="EDO_MISSION_NO_REP_REQUIREMENT";
    /// <summary>The record type of <c>$MissionUtil_Contract_ReputationRequired;</c> (<see cref="NativeMassacreVariantFamily.Reputation"/>).</summary>
    internal const byte RecordType=18;

    private static readonly Lazy<bool> fromEnvironment=new(()=>
    {
        var on=Environment.GetEnvironmentVariable(Variable)?.Trim()=="1";
        if(on)OfflineDiagnostics.Current?.Write("warning","missions","norep.on","Mission reputation requirements are not served: no offer is locked by reputation (owner test aid).");
        return on;
    });
    private static readonly AsyncLocal<bool?> scoped=new();
    /// <summary>The switch, read once per process (a change needs a restart).</summary>
    internal static bool Enabled=>scoped.Value??fromEnvironment.Value;
    /// <summary>TEST SEAM: the setting of this execution flow until the scope is disposed.</summary>
    internal static IDisposable Scoped(bool enabled){var before=scoped.Value;scoped.Value=enabled;return new Scope(before);}
    private sealed class Scope(bool? before):IDisposable{public void Dispose()=>scoped.Value=before;}

    /// <summary>The served board rows of an offer: <paramref name="rows"/> itself while off or without a requirement record, else the rows without it
    /// (every other row keeps its value and order).</summary>
    internal static IReadOnlyList<EdServerMissionParam> Served(IReadOnlyList<EdServerMissionParam> rows)=>
        Enabled&&rows.Any(row=>row.Type==RecordType)?rows.Where(row=>row.Type!=RecordType).ToArray():rows;
}
