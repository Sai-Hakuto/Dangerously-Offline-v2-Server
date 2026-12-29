using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// Reads the exploration inputs out of the client's journal upload (PUT /2.0/elite/journal) into the exploration ledger.
/// <para>EVIDENCE (private captures 2026-10-28/29): the upload body is the client's journal as newline-delimited JSON events; 136 Scan,
/// 10 FSSAllBodiesFound and 1 SAAScanComplete events across the captured uploads, uploaded during the session that scanned them. The
/// official server takes body physics from its own galaxy database (the multiscan request carries body ids only); this server has no
/// galaxy database, so the client's own Scan event is the only local source of a body's class and mass.</para>
/// Read: Scan (StarType + StellarMass, or PlanetClass + MassEM + TerraformState, else a body without value such as a belt cluster;
/// DistanceFromArrivalLS 0 marks the arrival star; Radius in metres and DistanceFromArrivalLS are kept for a star or planet, the body
/// knowledge of carrier poses, CarrierBodyKnowledge) and FSSAllBodiesFound (Count). The surface-mapping efficiency comes from the
/// survey/body/scan route itself, not from SAAScanComplete. Malformed lines, foreign events and out-of-range values are skipped; ingest
/// never fails the upload, and re-reading an upload is idempotent (a later Scan of a body replaces its physics).
/// </summary>
internal static class NativeExplorationJournal
{
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumLine=256*1024;

    /// <summary>Returns the number of physics and FSS records written. Locations only update the Services map history.</summary>
    internal static int Ingest(NativeExplorationLedger ledger,ReadOnlySpan<byte> body)
    {
        var written=0;
        foreach(var line in Encoding.UTF8.GetString(body).Split('\n'))
        {
            if(line.Length is 0 or >MaximumLine||!(line.Contains("\"Scan\"",StringComparison.Ordinal)||line.Contains("\"FSSAllBodiesFound\"",StringComparison.Ordinal)
                ||line.Contains("\"Location\"",StringComparison.Ordinal)||line.Contains("\"FSDJump\"",StringComparison.Ordinal)||line.Contains("\"CarrierJump\"",StringComparison.Ordinal)))continue;
            try
            {
                using var document=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
                var e=document.RootElement;
                if(e.ValueKind!=JsonValueKind.Object||!e.TryGetProperty("event",out var name)||name.ValueKind!=JsonValueKind.String)continue;
                if(!e.TryGetProperty("SystemAddress",out var address)||!address.TryGetUInt64(out var system)||system is 0||system>SystemMask)continue;
                var when=e.TryGetProperty("timestamp",out var time)&&time.ValueKind==JsonValueKind.String&&time.TryGetDateTimeOffset(out var stamp)
                    ?stamp.ToUnixTimeSeconds():0;
                if(name.ValueEquals("Location")||name.ValueEquals("FSDJump")||name.ValueEquals("CarrierJump"))
                {
                    ledger.Visit(system,when);
                    continue;
                }
                if(name.ValueEquals("FSSAllBodiesFound"))
                {
                    if(e.TryGetProperty("Count",out var count)&&count.TryGetInt32(out var bodies)&&bodies is >0 and <=NativeExplorationLedger.BodyCapacity)
                    {
                        if(ledger.RecordFssComplete(system,bodies))written++;
                        ledger.Visit(system,when);
                    }
                    continue;
                }
                if(!name.ValueEquals("Scan")||!e.TryGetProperty("BodyID",out var id)||!id.TryGetInt32(out var index)||index is <0 or >511)continue;
                if(Physics(e,((ulong)index<<55)|system) is {} physics&&NativeExplorationLedger.ValidPhysics(physics,system))
                {
                    if(ledger.RecordPhysics(system,physics))written++;
                    ledger.Visit(system,when);
                }
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
        }
        return written;
    }

    private static NativeBodyPhysics? Physics(JsonElement e,ulong body)
    {
        var arrival=e.TryGetProperty("DistanceFromArrivalLS",out var distance)&&distance.TryGetDouble(out var ls)&&ls==0;
        // INFERENCE: the offline client derives WasDiscovered/WasMapped from this server's survey/info and discoveredby replies, so the flags are
        // the tags it showed at scan time. A missing flag counts as true (no first-discovery or first-mapping multiplier).
        var discovered=Flag(e,"WasDiscovered");var mapped=Flag(e,"WasMapped");
        double? radius=e.TryGetProperty("Radius",out var r)&&r.TryGetDouble(out var metres)&&double.IsFinite(metres)&&metres is >0 and <=NativeExplorationLedger.MaximumRadius?metres:null;
        double? fromStar=e.TryGetProperty("DistanceFromArrivalLS",out var d)&&d.TryGetDouble(out var seconds)&&double.IsFinite(seconds)&&seconds is >=0 and <=NativeExplorationLedger.MaximumDistanceLs?seconds:null;
        if(Text(e,"StarType") is {} star)
            return Mass(e,"StellarMass") is {} solar?new(){BodyAddress=body,Kind=NativeBodyKind.Star,Class=star,Mass=solar,Arrival=arrival,WasDiscovered=discovered,WasMapped=mapped,
                Radius=radius,DistanceLs=fromStar}:null;
        if(Text(e,"PlanetClass") is {} planet)
            return Mass(e,"MassEM") is {} earth?new(){BodyAddress=body,Kind=NativeBodyKind.Planet,Class=planet,Mass=earth,
                HasAtmosphere=e.TryGetProperty("Atmosphere",out var air)&&air.ValueKind==JsonValueKind.String
                    ? !string.IsNullOrWhiteSpace(air.GetString()):null,
                Terraformable=Text(e,"TerraformState") is "Terraformable",WasDiscovered=discovered,WasMapped=mapped,Radius=radius,DistanceLs=fromStar}:null;
        // EVIDENCE: belt clusters (Scan without StarType or PlanetClass) are listed at value 0.
        return new(){BodyAddress=body,Kind=NativeBodyKind.Other,WasDiscovered=discovered,WasMapped=mapped};
    }
    private static bool Flag(JsonElement e,string field)=>!e.TryGetProperty(field,out var value)||value.ValueKind!=JsonValueKind.False;
    private static string? Text(JsonElement e,string field)=>e.TryGetProperty(field,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0} text?text:null;
    private static double? Mass(JsonElement e,string field)=>e.TryGetProperty(field,out var value)&&value.TryGetDouble(out var mass)&&double.IsFinite(mass)&&mass>=0?mass:null;
}
