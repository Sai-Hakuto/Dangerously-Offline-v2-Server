using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Carrier colonisation contact (<see cref="CarrierVariable"/>, opt-in on a bare server, enabled by the Windows alpha; needs <see cref="OptInVariable"/>):
/// the commander's own fleet carrier (personal or squadron, the ones in <see cref="NativeFleetCarrierLedger.Owned"/>) offers the System Colonisation
/// contact, so a claim can be bought anywhere the carrier is parked.
/// <para>EVIDENCE (client 334925, static): the starsystem services parser (EliteDangerous64.exe 0x1BF6320) maps "registeringcolonisation" to service
/// id 0x28 for every market alike, and the status parser (0x1C40F20) reads "ok" as 0 and "faction" as 2 (localisation
/// station_services_service_status_faction "Political Change"). Every captured personal carrier entry serves "faction" (NativeCarrierManagement.SiteServices),
/// so the client already holds the contact slot on carriers, blocked. With the switch on the owned carrier serves "ok". Whether the carrier's
/// contacts panel then opens the contact is a LIVE-TEST (no carrier-specific gate was found in the parser; the panel itself was not traced).</para>
/// <para>Claim rules (POLICY): docked at the commander's own carrier, the target must lie within the served colonisation_radius
/// (<see cref="NativeAuxiliaryServices.ServedClaimRadius"/>, the same radius the client filters with) of the carrier's current system. Real
/// coordinates where the server knows them (pack, route catalogue, a journal-reported StarPos); otherwise the id64 boxel estimate, and the claim is
/// refused only when even the nearest point of the boxel is out of range (the client's own filter, which knows every star, stays the precise one).
/// The carrier's own (uninhabited) system may be claimed. No supporting faction: the carrier's hidden FleetCarrier faction never becomes the colony's
/// faction (the existing unaffiliated fallback applies). Every other claim rule is unchanged.</para>
/// </summary>
internal sealed partial class NativeColonisationServices
{
    internal const string CarrierVariable="EDO_COLONISATION_CARRIER";
    /// <summary>The owned carrier offers the colonisation contact and accepts claims (<see cref="CarrierVariable"/>; effective only with <see cref="Enabled"/>).</summary>
    internal bool CarrierContact{get;init;}
    internal static bool CarrierFromValue(string? value)=>value?.Trim().ToLowerInvariant() is "1" or "on" or "true";
    internal static bool CarrierFromEnvironment()=>CarrierFromValue(Environment.GetEnvironmentVariable(CarrierVariable));
    /// <summary>Whether owned carriers serve the contact: the opt-in and the carrier switch both on.</summary>
    internal bool CarrierContactServed=>Enabled&&CarrierContact;

    // candidate_filters quotes one price before a target is chosen. Both the quote and
    // the debit therefore use the docked carrier's system as the delivery destination.
    internal Func<NativeCarrierRouteCatalog?>? PopulatedSystems{get;init;}
    internal readonly record struct Delivery(long Cost,long Seconds,double Distance);
    internal static Delivery DeliveryAt(double ly)
    {
        if(!double.IsFinite(ly)||ly<0||ly>1_000_000)throw new NativeDataException(409,"Invalid colonisation delivery distance.");
        var jumps=(long)Math.Ceiling(ly/500);
        return new(NativeAuxiliaryServices.ClaimCost+(long)(ly/100)*10_000_000L,
            jumps==0?ColonyDepots.ShipArrivalSeconds:jumps*900+(jumps-1)*600,ly);
    }

    internal long Quote(AccountState account)
    {
        if(!CarrierContactServed||account.NativeSave is not {} save||
            NativeStationModel.DockedMarket(save) is not {} market||ClaimCarrier(account,market) is not {} carrier)
            return NativeAuxiliaryServices.ClaimCost;
        return CarrierDelivery(account,carrier).Cost;
    }

    private Delivery CarrierDelivery(AccountState account,NativeOwnedCarrier carrier)
    {
        var source=carrier.SystemAddress;
        var colonies=account.NativeColonisation.Claims.Where(c=>c?.Established==true).Select(c=>c!.SystemAddress).ToArray();
        if(colonies.Contains(source))return DeliveryAt(0);
        if(PopulatedSystems?.Invoke() is not {Count:>0} systems)
            throw new NativeDataException(409,"The populated systems catalogue is loading. Reopen the colonisation contact.");
        if(systems.Row(source) is not null)return DeliveryAt(0);
        if((CarrierPosition?.Invoke(carrier)??SystemPosition?.Invoke(source)) is not {Coords:{Length:3} at}||!at.All(double.IsFinite))
            throw new NativeDataException(409,"The carrier's position is unknown.");
        var nearest=double.PositiveInfinity;
        void Consider(double x,double y,double z)
        {
            var dx=x-at[0];var dy=y-at[1];var dz=z-at[2];
            var squared=dx*dx+dy*dy+dz*dz;
            if(squared<nearest)nearest=squared;
        }
        // Carrier orders search only adjacent 500 ly cells. A remote expedition needs the full digest.
        for(int i=0;i<systems.Count;i++)
        {
            var (x,y,z)=systems.Coords(i);
            Consider(x,y,z);
        }
        foreach(var system in colonies)
            if(SystemPosition?.Invoke(system) is {Coords:{Length:3} p})Consider(p[0],p[1],p[2]);
        return DeliveryAt(Math.Sqrt(nearest));
    }

    /// <summary>A system's position in light years and its uncertainty (0: real coordinates; else the boxel half diagonal); null: unknown.</summary>
    internal Func<ulong,(double[] Coords,double Uncertainty)?>? SystemPosition{get;init;}
    /// <summary>The carrier's own position (its stored coordinates when real, else its system's <see cref="SystemPosition"/>); null: the system's.</summary>
    internal Func<NativeOwnedCarrier,(double[] Coords,double Uncertainty)?>? CarrierPosition{get;init;}

    /// <summary>The commander's own carrier at <paramref name="market"/> when the carrier contact is served, else null (stations, other carriers).</summary>
    private NativeOwnedCarrier? ClaimCarrier(AccountState account,ulong market)=>CarrierContactServed?account.NativeFleetCarrier?.ByMarket(market):null;

    /// <summary>
    /// The refusal reason of a carrier claim's range check, else null. <paramref name="distance"/>: the measured centre distance (ly), NaN when no
    /// position is known; <paramref name="verified"/>: both positions are real coordinates.
    /// </summary>
    internal string? CarrierRange(NativeOwnedCarrier carrier,ulong target,int radius,out double distance,out bool verified)
    {
        distance=double.NaN;verified=false;
        if((CarrierPosition?.Invoke(carrier)??SystemPosition?.Invoke(carrier.SystemAddress)) is not {Coords:{Length:3} from} start
            ||SystemPosition?.Invoke(target) is not {Coords:{Length:3} to} end
            ||!from.All(double.IsFinite)||!to.All(double.IsFinite))return "carrier-position";
        distance=Math.Sqrt(from.Zip(to,(a,b)=>(a-b)*(a-b)).Sum());
        verified=start.Uncertainty==0&&end.Uncertainty==0;
        // A small tolerance for rounding of published coordinates (1/32 ly is the pack's precision).
        return distance-start.Uncertainty-end.Uncertainty>radius+1.0/32?"carrier-range":null;
    }

    private static string Ly(double value)=>double.IsFinite(value)?value.ToString("0.###",CultureInfo.InvariantCulture):"";
}
