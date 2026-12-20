namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY mod (CARRIER-ORDERS.md, testing_tools/living-world/backend): the owned carrier's delivery orders and the lazy delivery clock. Persisted
/// with the carrier (<see cref="NativeOwnedCarrier.Orders"/>, null in older state and before the first order); an older server skips the member.
/// Every derived time comes from these fields and the carrier, so a dispatch that throws (nothing committed) replays identically.
/// </summary>
public sealed class NativeCarrierOrders
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ulong FuelDeclinedAt{get;set;}
    internal const int MaximumOpen=8,LegacyClosed=16;
    internal const long HistorySeconds=30L*24*60*60;
    /// <summary>Open orders and the last closed ones, oldest first.</summary>
    public List<NativeCarrierOrder> Items{get;set;}=[];
    /// <summary>The last order number (ids "ord-N"; a persisted counter, never the clock: a replayed dispatch draws the same seeds).</summary>
    public long Sequence{get;set;}
    /// <summary>The virtual time the delivery simulation has reached (0 before the first order).</summary>
    public long ClockUnix{get;set;}
    /// <summary>The carrier-level delivery pause (jumping | far_from_populated | suspended); null while deliveries run.</summary>
    public string? PauseCode{get;set;}
    /// <summary>When the pause began (the remaining times of the orders were frozen then).</summary>
    public long PausedUnix{get;set;}
    /// <summary>The carrier's system when the pause began (a resume elsewhere sends the contractors to the new position).</summary>
    public ulong PausedSystem{get;set;}
    /// <summary>The nearest populated system as seen from <see cref="NearOf"/> (cached per carrier system, so a replay reads the same value).</summary>
    public ulong NearOf{get;set;}
    public string NearName{get;set;}="";
    /// <summary>Light years to the nearest populated system from <see cref="NearOf"/>; negative: unknown (treated as within range).</summary>
    public double NearLy{get;set;}=-1;

    internal IEnumerable<NativeCarrierOrder> Open=>Items.Where(order=>order.IsOpen);
    // A month of settled history can exceed the old whole-list bound. Keep that guard for unsettled records.
    internal static bool Valid(NativeCarrierOrders? orders)=>orders is null||orders.Items is not null
        &&orders.Items.All(order=>order is not null&&order.Valid())&&orders.Sequence>=0&&orders.ClockUnix>=0&&orders.PausedUnix>=0
        &&orders.Items.Count(order=>order.IsOpen||order.Reserved!=0||order.Unbilled is not null)<=256
        &&(orders.PauseCode is null||orders.PauseCode.Length<=32)&&orders.NearName is {Length:<=NativeCarrierRoute.MaximumText}&&double.IsFinite(orders.NearLy);
}

/// <summary>One delivery order (contract 4.10 Order; see CARRIER-ORDERS.md for every field's rule).</summary>
public sealed class NativeCarrierOrder
{
    // A tanker is billed as a delivery order, but unloads into the depot and never reserves cargo space.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FuelDelivery{get;set;}
    internal const int MaximumLog=32,MaximumBatches=4096;
    internal static readonly string[] Statuses=["searching","delivering","done","cancelled"];
    public string Id{get;set;}="";
    public uint CommodityId{get;set;}
    /// <summary>The display name at placement (the pack's commodity name, else the symbol spelled out).</summary>
    public string Name{get;set;}="";
    public string Symbol{get;set;}="";
    public bool Illegal{get;set;}
    public int Tonnes{get;set;}
    public int PremiumPct{get;set;}
    /// <summary>The average sell price of the nearest markets selling it at placement (or the last premium change) and how many were counted.</summary>
    public long AvgPrice{get;set;}
    public int MarketsCounted{get;set;}
    /// <summary>avg x (100 + premium) / 100, half up: what every delivered tonne costs.</summary>
    public long UnitPrice{get;set;}
    /// <summary>The nearest seller by landing pad (S, M, L), fixed at placement: the contractor buys at the one its ship can land at.</summary>
    public List<NativeCarrierOrderSource> Sources{get;set;}=[];
    public long PlacedUnix{get;set;}
    public long SearchingSinceUnix{get;set;}
    /// <summary>The search attempt (0 at placement, +1 on every premium change); part of every draw's seed.</summary>
    public int Attempt{get;set;}
    /// <summary>searching | delivering | done | cancelled ("paused" is derived from the carrier-level pause).</summary>
    public string Status{get;set;}="searching";
    /// <summary>The next event's virtual time (searching: the acceptance; delivering or a cancelled order's last batch: the landing); 0 while held by a pause.</summary>
    public long DueUnix{get;set;}
    /// <summary>The seconds left to the next event, frozen while the deliveries are paused.</summary>
    public long HeldSeconds{get;set;}
    public NativeCarrierOrderContractor? Contractor{get;set;}
    /// <summary>The laden leg (source to carrier) and the round trip of the contractor at the carrier's current position, seconds.</summary>
    public long LegSeconds{get;set;}
    public long RoundTripSeconds{get;set;}
    /// <summary>The system the trip times were computed for.</summary>
    public ulong LegSystem{get;set;}
    /// <summary>Tonnes of the batch under way (or about to be loaded); 0 when none.</summary>
    public int InFlight{get;set;}
    public int Delivered{get;set;}
    /// <summary>Credits paid from the reserve (billed batches).</summary>
    public long Paid{get;set;}
    /// <summary>Credits still reserved for this order (total - paid; landed batches not yet billed stay inside it).</summary>
    public long Reserved{get;set;}
    public int TripsDone{get;set;}
    /// <summary>Landed batches whose payment is not booked yet (the wallet rows are written after the NPC trade of the pass).</summary>
    public List<NativeCarrierOrderBatch>? Unbilled{get;set;}
    public long ClosedUnix{get;set;}
    internal bool Expired(long now)=>!IsOpen&&Reserved==0&&Unbilled is null
        &&(ClosedUnix>0?ClosedUnix:PlacedUnix)<=now-NativeCarrierOrders.HistorySeconds;
    /// <summary>Events, oldest first, at most <see cref="MaximumLog"/> (the oldest dropped). Codes and numbers only: text is rendered at read time.</summary>
    public List<NativeCarrierOrderEvent> Log{get;set;}=[];

    internal bool IsOpen=>Status is "searching" or "delivering"||Status=="cancelled"&&InFlight>0;
    /// <summary>Tonnes still to arrive (they keep their space free).</summary>
    internal int Pending=>Status is "searching" or "delivering"?Math.Max(0,Tonnes-Delivered):Status=="cancelled"?InFlight:0;
    internal int TripsTotal=>Contractor is {PerTrip:>0} contractor?TripsDone+(Math.Max(0,Tonnes-Delivered)+contractor.PerTrip-1)/contractor.PerTrip:0;
    internal NativeCarrierOrderSource? Source(string pad)=>Sources.FirstOrDefault(source=>source.Pad==pad)??Sources.FirstOrDefault();
    internal bool Valid()=>Id is {Length:>0 and <=32}&&Name is {Length:<=NativeCarrierRoute.MaximumText}&&Symbol is {Length:<=NativeCarrierRoute.MaximumText}
        &&(!FuelDelivery||CommodityId==NativeCarrierManagement.TritiumCommodityId&&Status!="searching"&&Contractor is not null&&Sources is {Count:1})
        &&Statuses.Contains(Status)&&Tonnes>0&&PremiumPct is >=0 and <=100&&AvgPrice>=0&&UnitPrice>=0&&Sources is {Count:<=3}&&Sources.All(source=>source is not null&&source.Valid())
        &&PlacedUnix>=0&&SearchingSinceUnix>=0&&Attempt>=0&&DueUnix>=0&&HeldSeconds>=0&&(Contractor is null||Contractor.Valid())&&LegSeconds>=0&&RoundTripSeconds>=0
        &&InFlight>=0&&Delivered>=0&&Delivered<=Tonnes&&Paid>=0&&Reserved>=0&&TripsDone>=0&&ClosedUnix>=0
        &&(Unbilled is null||Unbilled.Count<=MaximumBatches&&Unbilled.All(batch=>batch is not null&&batch.Tonnes>0&&batch.Utc>=0))
        &&Log is {Count:<=MaximumLog}&&Log.All(entry=>entry is not null&&entry.Code is {Length:>0 and <=32});
}

/// <summary>A seller the contractor buys at: the pad class it serves (S any ship, M medium and small, L every ship), its market and place.</summary>
public sealed class NativeCarrierOrderSource
{
    public string Pad{get;set;}="S";
    public ulong MarketId{get;set;}
    public string Station{get;set;}="";
    public ulong SystemAddress{get;set;}
    public string SystemName{get;set;}="";
    public double[] Coords{get;set;}=[0,0,0];
    /// <summary>Light years from the carrier at placement (the fallback when the carrier's coordinates are unknown).</summary>
    public double DistanceLy{get;set;}
    public long Price{get;set;}
    internal bool Valid()=>Pad is "S" or "M" or "L"&&Station is {Length:<=NativeCarrierRoute.MaximumText}&&SystemName is {Length:<=NativeCarrierRoute.MaximumText}
        &&Coords is {Length:3}&&Coords.All(double.IsFinite)&&double.IsFinite(DistanceLy)&&DistanceLy>=0&&Price>=0;
}

/// <summary>The contractor that accepted: company, class (small | medium | large | wing), ship type, ships, tonnes per trip, laden range, pad.</summary>
public sealed class NativeCarrierOrderContractor
{
    public string Name{get;set;}="";
    public string Class{get;set;}="";
    public string Ship{get;set;}="";
    public int Ships{get;set;}=1;
    public int PerTrip{get;set;}
    public double RangeLy{get;set;}
    public string Pad{get;set;}="S";
    internal bool Valid()=>Name is {Length:<=64}&&Class is {Length:<=16}&&Ship is {Length:<=64}&&Ships is >=1 and <=8&&PerTrip>0&&double.IsFinite(RangeLy)&&RangeLy>0
        &&Pad is "S" or "M" or "L";
}

/// <summary>A landed batch not yet booked: its landing time and tonnes.</summary>
public sealed class NativeCarrierOrderBatch
{
    public long Utc{get;set;}
    public int Tonnes{get;set;}
}

/// <summary>
/// One order log event: code (placed, accepted, batch, paused, resumed, premium, completed, cancelled, refunded, hold_full), time and numbers
/// (tonnes, credits, percent) or a reason code. Rendered in Russian at read time (<see cref="NativeCarrierOrderService"/>).
/// </summary>
public sealed class NativeCarrierOrderEvent
{
    public long Utc{get;set;}
    public string Code{get;set;}="";
    public long N{get;set;}
    public long Q{get;set;}
    public string? R{get;set;}
}
