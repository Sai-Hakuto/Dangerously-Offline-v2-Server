using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>A body of a community body catalogue (a future galaxy body pack): what the carrier pose needs to know about it.</summary>
/// <param name="Kind">Star, planet, or anything else (belt cluster, ring, unknown).</param>
/// <param name="Radius">Metres; null when the catalogue has none.</param>
/// <param name="DistanceLs">Distance from the arrival star in light seconds; null when the catalogue has none.</param>
public readonly record struct BodyCatalogEntry(NativeBodyKind Kind,double? Radius,double? DistanceLs);

/// <summary>
/// HOOK for a future community body pack (public Spansh/EDSM body dumps, built outside Git; not wired yet): the bodies of a system by body index
/// (bodyAddr &gt;&gt; 55, the journal BodyID). <see cref="Find"/> returns null for an unknown system or body and must not throw for missing data.
/// </summary>
public interface IBodyCatalog
{
    BodyCatalogEntry? Find(ulong system,uint body);
}

/// <summary>One body as known for a carrier pose: radius (metres, null unknown), kind, distance from the arrival star (ls) and the source.</summary>
/// <param name="Source">"sidecar" (body-site sidecar: a station's surface body or orbital parent), "scanned" (the commander's own journal Scan,
/// <see cref="NativeExplorationLedger"/>) or "catalog" (<see cref="IBodyCatalog"/>).</param>
internal readonly record struct CarrierBodyFact(double? Radius,NativeBodyKind Kind,double? DistanceLs,string Source);

/// <summary>
/// LOCAL POLICY order of body knowledge for a carrier pose: the body-site sidecar (captured public placement data; kind not recorded, a station
/// body), then the bodies this commander scanned (journal Scan: radius, star or planet, distance), then a community body catalogue, else nothing
/// (the caller's fallbacks: ring parent, nav beacon, star-safe distance). A source without a radius does not stop the search for one.
/// </summary>
internal static class CarrierBodyKnowledge
{
    internal static CarrierBodyFact? Find(SystemBodySites? sites,NativeExplorationLedger? ledger,IBodyCatalog? catalog,ulong system,uint body)
    {
        if(NativeCarrierManagement.KnownRadii(sites).TryGetValue(body,out var known))return new(known.Radius,NativeBodyKind.Other,null,"sidecar");
        var address=((ulong)body<<55)|system;
        CarrierBodyFact? partial=null;
        if(ledger?.Systems.FirstOrDefault(value=>value.SystemAddress==system)?.Physics.FirstOrDefault(value=>value.BodyAddress==address) is {} scanned
            &&scanned.Kind is NativeBodyKind.Star or NativeBodyKind.Planet)
        {
            var fact=new CarrierBodyFact(Usable(scanned.Radius),scanned.Kind,Distance(scanned.DistanceLs),"scanned");
            if(fact.Radius is not null)return fact;
            partial=fact;
        }
        BodyCatalogEntry? entry=null;
        try{entry=catalog?.Find(system,body);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(entry is {} found&&found.Kind is NativeBodyKind.Star or NativeBodyKind.Planet&&(Usable(found.Radius) is not null||partial is null))
            return new(Usable(found.Radius),found.Kind,Distance(found.DistanceLs),"catalog");
        return partial;
    }

    /// <summary>The radius of <paramref name="body"/> from <see cref="Find"/>, or null.</summary>
    internal static double? Radius(SystemBodySites? sites,NativeExplorationLedger? ledger,IBodyCatalog? catalog,ulong system,uint body)
        =>Find(sites,ledger,catalog,system,body)?.Radius;

    private static double? Usable(double? value)=>value is {} v&&double.IsFinite(v)&&v>0?v:null;
    private static double? Distance(double? value)=>value is {} v&&double.IsFinite(v)&&v>=0?v:null;
}
