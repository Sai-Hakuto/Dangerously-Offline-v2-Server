namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY mod (owner 2026-11-17, testing_tools/living-world/backend/CARRIER-CONTRACTS.md): the shipyard contracts of one owned carrier. Persisted with the
/// carrier (<see cref="NativeOwnedCarrier.Contracts"/>, null in older state and before the first order); an older server skips the member and drops it on
/// its next save (an unpaid contract then simply never charges; a paid undelivered one is lost with its price, which is why the switch is TEST-only).
/// </summary>
public sealed class NativeCarrierContracts
{
    /// <summary>POLICY: at most this many open contracts over both carriers (awaiting payment, paid and not yet fully bought), and closed ones kept per carrier.</summary>
    internal const int MaximumOpen=20,MaximumClosed=20;
    /// <summary>POLICY (owner 2026-11-17): units per contract, and ship units ordered and not yet bought per carrier.</summary>
    internal const int MaximumQuantity=100,MaximumShips=40;
    /// <summary>Contracts of this carrier, oldest first.</summary>
    public List<NativeCarrierContract> Items{get;set;}=[];
    /// <summary>The last contract number used by this carrier ("ctr-N"; ids are unique over both carriers: a new one takes the larger counter + 1).</summary>
    public long Sequence{get;set;}

    internal static bool Valid(NativeCarrierContracts? book)=>book is null||book.Items is {Count:<=MaximumOpen+MaximumClosed}
        &&book.Items.All(item=>item is not null&&item.Valid())&&book.Sequence>=0&&book.Items.Select(item=>item.Id).Distinct(StringComparer.Ordinal).Count()==book.Items.Count;
}

/// <summary>
/// One shipyard contract: <see cref="Quantity"/> units of a ship or a module ordered for a carrier, paid from the carrier's bank at the order (contracts of the
/// first version: from the commander's credits at the next main menu, <see cref="Payment"/> null), delivered by the clock, then bought there for 1 Cr each until
/// every unit is taken.
/// </summary>
public sealed class NativeCarrierContract
{
    internal const string Ship="ship",Module="module";
    /// <summary>unpaid (the price waits for the next main menu) | paid | collected (bought at the carrier) | cancelled | failed (not enough credits at the charge).</summary>
    internal const string Unpaid="unpaid",Paid="paid",Collected="collected",Cancelled="cancelled",Failed="failed";
    internal static readonly string[] Statuses=[Unpaid,Paid,Collected,Cancelled,Failed];
    public string Id{get;set;}="";
    public string Kind{get;set;}="";
    public uint ItemId{get;set;}
    /// <summary>The client symbol (shipyard name or module symbol) the purchase serves.</summary>
    public string Symbol{get;set;}="";
    /// <summary>The display name at order time (English game name).</summary>
    public string Name{get;set;}="";
    public string Category{get;set;}="";
    public int? Size{get;set;}
    public string? Rating{get;set;}
    /// <summary>The ordinary price (the price list, else the module catalogue or public base cost): the value the bought item carries.</summary>
    public long BasePrice{get;set;}
    /// <summary>What the whole contract costs: <see cref="Quantity"/> x the unit price (the base price, x5 for a black-market ship, x10 for a module).</summary>
    public long Price{get;set;}
    /// <summary>Units ordered (1 in contracts of the first version, which have no member).</summary>
    public int Quantity{get;set;}=1;
    /// <summary>Units bought at the carrier so far.</summary>
    public int Bought{get;set;}
    /// <summary>"carrier": paid from the carrier's bank at the order and refunded there at a cancel; null: the first version (commander credits at the main menu).</summary>
    public string? Payment{get;set;}
    public bool BlackMarket{get;set;}
    /// <summary>Why the item is black market (a reason code, see NativeCarrierContractRules); null for an ordinary item.</summary>
    public string? Reason{get;set;}
    /// <summary>A black-market module arrives "hot" with this cleaning fee (the captured stored-module isHot/cleanCost); 0 otherwise.</summary>
    public long CleanCost{get;set;}
    public long OrderedUnix{get;set;}
    /// <summary>When the delivery completes (order time + the delivery rule); the item is in the carrier's stock from then on, once paid.</summary>
    public long DeliverUnix{get;set;}
    public string Status{get;set;}=Unpaid;
    public long PaidUnix{get;set;}
    public long ClosedUnix{get;set;}
    /// <summary>A refund owed for a contract cancelled after its charge: paid back at the next main menu, then 0.</summary>
    public long RefundDue{get;set;}
    /// <summary>A short note code (failed: "credits"); null otherwise.</summary>
    public string? Note{get;set;}

    internal const string CarrierPayment="carrier";
    internal bool IsOpen=>Status is Unpaid or Paid;
    internal bool CarrierPaid=>Payment==CarrierPayment;
    /// <summary>Units still to be bought; a collected contract has none (a version 1 contract was collected without counting units).</summary>
    internal int Remaining=>Status==Collected?0:Math.Max(0,Quantity-Bought);
    /// <summary>Units bought: every unit of a collected contract.</summary>
    internal int UnitsBought=>Status==Collected?Quantity:Bought;
    internal long UnitPrice=>Price/Math.Max(1,Quantity);
    /// <summary>In the carrier's stock now: paid, delivered, a unit left.</summary>
    internal bool InStock(long now)=>Status==Paid&&now>=DeliverUnix&&Remaining>0;

    internal bool Valid()=>Id is {Length:>0 and <=32}&&Kind is Ship or Module&&ItemId!=0&&NativeCarrierManagement.ValidModuleName(Symbol)&&Name is {Length:<=160}
        &&Category is {Length:<=32}&&Size is null or (>=0 and <=8)&&Rating is null or {Length:1}&&BasePrice>0&&Quantity is >=1 and <=NativeCarrierContracts.MaximumQuantity&&Bought>=0&&Bought<=Quantity
        &&Price>=BasePrice*Quantity&&Price%Quantity==0&&CleanCost>=0&&(Payment is null or CarrierPayment)
        &&(Reason is null||Reason.Length<=64)&&OrderedUnix>=0&&DeliverUnix>=OrderedUnix&&Statuses.Contains(Status)&&PaidUnix>=0&&ClosedUnix>=0
        &&RefundDue>=0&&RefundDue<=Price&&(Note is null||Note.Length<=32);
}
