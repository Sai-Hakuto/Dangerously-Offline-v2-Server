using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY (owner rule, maintainer 2026-11-08; CARRIER-ROUTE.md "Tritium top-up"): whenever the owned carrier's Tritium Depot holds less than
/// <see cref="AutofillThresholdPercent"/> % of its capacity, tritium stored in the carrier's own commodity storage is moved into the depot, up to
/// the full capacity or until the stored tritium runs out. Runs in the lazy carrier pass (<see cref="Advance(AccountState)"/>, before and after
/// the jump pre-pass) and in the route catch-up before every hop request (<see cref="StepRoute"/>), so a route pauses for tritium only when the
/// storage has none left.
/// <para>The storage is the carrier's internal cargo hold (<see cref="NativeOwnedCarrier.CargoHold"/>, POLICY: our own store, served as cargo not
/// for sale), never the Secure Warehouse stock (an NPC exchange visitors buy from; owner: "the bar and the Secure Warehouse are always an
/// exchange"). No official "storage to depot" transfer exists in this code base (the only depot inflow is the ship donation, fuel/deposit), so
/// this is the server's own move: the hold row shrinks (removed at 0) and the depot grows by the same tonnes. The jump mass is unchanged (used
/// space falls by what the depot gains). Tritium is commodity 128961249 (EVIDENCE: the bundled client commodity table,
/// data/native-commodities.json "Tritium", category Chemicals).</para>
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    internal const ulong TritiumCommodityId=128961249;
    internal const int AutofillThresholdPercent=30;

    /// <summary>Tonnes of tritium in the carrier's internal cargo hold.</summary>
    internal static int StoredTritium(NativeOwnedCarrier carrier)=>carrier.CargoHold?.FirstOrDefault(row=>row.Id==TritiumCommodityId)?.Quantity??0;

    /// <summary>True when the depot is below the top-up threshold (fuel &lt; 30 % of the capacity).</summary>
    internal static bool BelowAutofill(int fuel,int capacity)=>capacity>0&&(long)fuel*100<(long)capacity*AutofillThresholdPercent;

    /// <summary>
    /// The top-up (see the class remarks) at virtual time <paramref name="at"/>; returns the tonnes moved (0: at or above the threshold, or nothing
    /// stored). Never throws; logs carrier.tritium.autofill when it moved something.
    /// </summary>
    internal static int AutofillTritium(NativeOwnedCarrier carrier,long at,string trigger)
    {
        if(!BelowAutofill(carrier.Fuel,carrier.FuelCapacity)||carrier.CargoHold is not {} stock)return 0;
        var index=stock.FindIndex(row=>row.Id==TritiumCommodityId);
        if(index<0||stock[index].Quantity<=0)return 0;
        var moved=Math.Min(stock[index].Quantity,carrier.FuelCapacity-carrier.Fuel);
        if(moved<=0)return 0;
        stock[index].Quantity-=moved;
        if(stock[index].Quantity==0)stock.RemoveAt(index);
        if(stock.Count==0)carrier.CargoHold=null;   // an empty stock list is stored as none (NativeCarrierStock.Valid)
        var before=carrier.Fuel;carrier.Fuel+=moved;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.tritium.autofill",
            "Tritium moved from the carrier's storage into its Tritium Depot (POLICY: below 30 % of the depot).",
            new Dictionary<string,string?>{["moved"]=moved.ToString(CultureInfo.InvariantCulture),["fuelBefore"]=before.ToString(CultureInfo.InvariantCulture),
                ["fuel"]=carrier.Fuel.ToString(CultureInfo.InvariantCulture),["capacity"]=carrier.FuelCapacity.ToString(CultureInfo.InvariantCulture),
                ["stored"]=StoredTritium(carrier).ToString(CultureInfo.InvariantCulture),["trigger"]=trigger,["at"]=at.ToString(CultureInfo.InvariantCulture)});
        return moved;
    }
}
