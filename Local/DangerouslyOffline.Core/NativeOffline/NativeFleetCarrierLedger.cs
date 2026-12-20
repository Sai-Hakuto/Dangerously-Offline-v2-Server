namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's own fleet carrier, bought through fleetcarrier/vendor/buy (<see cref="NativeCarrierVendor"/>). Server-owned state, not part
/// of the savegame upload; served as the savegame's top-level "fleetCarrier" member, in fleetcarrier/system, fleetcarrier/info (owner view),
/// fleetcarrier/galaxymap and as a market of its system's starsystem document. Older state files load an empty ledger (no carrier).
/// </summary>
public sealed class NativeFleetCarrierLedger
{
    /// <summary>The commander's personal carrier (variant CarrierDockB); the savegame "fleetCarrier" member names this one only.</summary>
    public NativeOwnedCarrier? Carrier{get;set;}
    /// <summary>
    /// The squadron carrier (variant CarrierDockB_Squadron) the commander bought for their squadron as its leader (CARRIER-VENDOR.md "Squadron
    /// carrier"); null in older state and until one is bought. EVIDENCE: officially a commander may own a personal carrier while their squadron owns
    /// another, so both slots coexist; the squadron one is managed through the same owner routes, selected by its marketId/fleetCarrierId.
    /// </summary>
    public NativeOwnedCarrier? SquadronCarrier{get;set;}
    /// <summary>The owner's rescue point of the last blind jump he rode (NativeCarrierManagement.BlindRescue); null: none, omitted.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeBlindRescue? BlindRescue{get;set;}

    /// <summary>Every owned carrier, the personal one first.</summary>
    internal IEnumerable<NativeOwnedCarrier> Owned
    {
        get
        {
            if(Carrier is {} personal)yield return personal;
            if(SquadronCarrier is {} squadron)yield return squadron;
        }
    }
    /// <summary>The owned carrier whose market is <paramref name="market"/>, else null.</summary>
    internal NativeOwnedCarrier? ByMarket(ulong? market)=>market is {} id?Owned.FirstOrDefault(carrier=>carrier.MarketId==id):null;
    /// <summary>The owned carrier whose body site id (fleetCarrierId) is <paramref name="id"/>, else null.</summary>
    internal NativeOwnedCarrier? ById(ulong id)=>Owned.FirstOrDefault(carrier=>carrier.Id==id);

    internal static bool Valid(NativeFleetCarrierLedger? ledger)=>ledger is not null&&(ledger.Carrier is null||ledger.Carrier.Valid()&&!ledger.Carrier.IsSquadron)
        &&(ledger.SquadronCarrier is null||ledger.SquadronCarrier.Valid()&&ledger.SquadronCarrier.IsSquadron)
        &&(ledger.Carrier is null||ledger.SquadronCarrier is null||ledger.Carrier.Id!=ledger.SquadronCarrier.Id&&ledger.Carrier.MarketId!=ledger.SquadronCarrier.MarketId
            &&!string.Equals(ledger.Carrier.Callsign,ledger.SquadronCarrier.Callsign,StringComparison.OrdinalIgnoreCase));
}

/// <summary>One owned carrier (LOCAL POLICY values documented in NativeCarrierVendor; offer values as captured in vendor/list).</summary>
public sealed class NativeOwnedCarrier
{
    public ulong Id{get;set;}
    public ulong MarketId{get;set;}
    public string Callsign{get;set;}="";
    /// <summary>
    /// Plain text; served hex-encoded like every carrier vanity name. Empty: the client shows its default carrier name ("Fleet Carrier" + callsign).
    /// Set from the buy request's carrierName (<see cref="NativeCarrierVendor.DecodeName"/>) or offline by the Tool (set-carrier-name). Carriers bought
    /// before the name was kept load with the member absent (or null): "".
    /// </summary>
    public string VanityName{get;set=>field=value??"";}="";
    public string Variant{get;set;}="";
    public long Price{get;set;}
    public ulong BoughtAtMarket{get;set;}
    public ulong SystemAddress{get;set;}
    /// <summary>Pack (Sol-relative) coordinates of the system, for galaxymap; null when the pack had none.</summary>
    public double[]? Coords{get;set;}
    /// <summary>
    /// <see cref="Coords"/> is the blind-jump estimate (the centre of the boxel the system address encodes, NativeCarrierManagement.JumpCoords), not
    /// real coordinates: replaced by real ones as soon as any source knows them (NativeCarrierManagement.RefineCoords). False in older state.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CoordsEstimated{get;set;}
    /// <summary>
    /// The current pose is the blind-jump pose (source blind: the system had no local anchor); moved to a charted anchor once the system's bodies
    /// become known (NativeCarrierManagement.Reanchor). False in older state.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BlindPose{get;set;}
    public int Instance{get;set;}
    public double[] Position{get;set;}=[0,0,0];
    public double[] Rotation{get;set;}=[0,0,0];
    public long PurchasedUnix{get;set;}
    /// <summary>
    /// The body <see cref="Position"/> is relative to: system address | body index &lt;&lt; 55 (the vendor station's body). 0 = parked by the body-0 rule
    /// (bought before body placement, or the vendor's body was unknown): re-placed once the body is known (<see cref="NativeCarrierVendor.Replace"/>).
    /// </summary>
    public ulong BodyAddress{get;set;}
    /// <summary>Light seconds from the arrival star (the vendor station's distance) when placed at a body; null by the body-0 rule.</summary>
    public double? DistanceFromStar{get;set;}
    /// <summary>Unix time of the current placement (arrival timestamp, version); 0 in older state: the purchase time.</summary>
    public long ArrivalUnix{get;set;}
    internal long Arrival=>ArrivalUnix>0?ArrivalUnix:PurchasedUnix;
    public int Fuel{get;set;}
    public int FuelCapacity{get;set;}
    public int CargoCapacity{get;set;}
    public int JumpRange{get;set;}
    public long Balance{get;set;}
    public string Theme{get;set;}="";
    public string DockingAccess{get;set;}="";
    public string State{get;set;}="";
    /// <summary>
    /// Owner-managed crew (NativeCarrierManagement): optional services by roster role (present = installed), and core roles whose crew member was
    /// replaced (absent core role = the generated crew member). Null in state saved before carrier management: core services only.
    /// </summary>
    public Dictionary<string,NativeCarrierCrewMember>? Crew{get;set;}
    /// <summary>finance.bankReservedBalance (credits the owner set aside for upkeep; owner/taxrate "reserved"); 0 in older state.</summary>
    public long ReservedBalance{get;set;}
    /// <summary>finance.service_taxation by service (percent, 0-100; owner/taxrate body); null/absent services are 0.</summary>
    public Dictionary<string,int>? TaxRates{get;set;}
    /// <summary>docking.notoriousAccess (owner/dockingaccess allowNotorious); false in older state.</summary>
    public bool AllowNotorious{get;set;}
    /// <summary>illegalConsumables (owner/illegalconsumables allowIllegal); false in older state.</summary>
    public bool AllowIllegalConsumables{get;set;}
    /// <summary>The scheduled jump (fleetcarrier/destination), executed lazily once its departure + jump time has passed; null when none.</summary>
    public NativeCarrierJump? Jump{get;set;}
    /// <summary>The current pose is a summon pose (<c>/carrier come</c>: next to the commander, physical safety only; CARRIER-VENDOR.md "Summon
    /// next to the commander"): the stored-pose re-anchor leaves its star and instance spacing alone. Older state files load false.</summary>
    public bool Summoned{get;set;}
    /// <summary>Only a parked support call uses the closer body clearance across reloads.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportArrival{get;set;}
    /// <summary>Unix time before which no new jump can be scheduled (post-jump or post-cancel cooldown); 0 = none.</summary>
    public long CooldownUntil{get;set;}
    /// <summary>Unix time before which <c>/carrier support</c> cannot be used again (CARRIER-SUPPORT.md, POLICY); 0 in older state.</summary>
    public long SupportCooldownUntil{get;set;}
    /// <summary>Completed jumps (stats.crewTotals.captain); 0 in older state.</summary>
    public int Jumps{get;set;}
    /// <summary>Unix time of the last owner change (served version = max(arrival, this)); 0 in older state.</summary>
    public long ModifiedUnix{get;set;}
    /// <summary>
    /// Unix time of the last jump schedule or cancel (also an abandoned jump); 0 in older state and before the first plan. Moves the starsystem
    /// document's lastChanged (NativeCarrierVendor.Site), never the carrier version (official departing carriers keep an old version).
    /// </summary>
    public long JumpPlanUnix{get;set;}
    /// <summary>
    /// Owner livery choices (owner/livery) by loadout slot (<see cref="NativeCarrierManagement.LiverySlots"/>), laid over the default loadout in
    /// every served view; null in older state and until the first change (the default loadout, byte-identical replies).
    /// </summary>
    public Dictionary<string,NativeCarrierModule>? Livery{get;set;}
    /// <summary>Concourse bar purchase orders (owner/bartenderprice), one per microresource id; null in older state and when there are none.</summary>
    public List<NativeCarrierBartenderOrder>? BartenderOrders{get;set;}
    /// <summary>
    /// POLICY mod (simulated NPC trade, <see cref="NativeCarrierNpcTrade"/>): the concourse bar's microresource stock, one row per id in id order;
    /// null when empty and in older state.
    /// </summary>
    public List<NativeCarrierStock>? BartenderStock{get;set;}
    /// <summary>POLICY mod (<see cref="NativeCarrierNpcTrade"/>): the Secure Warehouse's commodity stock in tonnes, one row per id in id order; null when empty.</summary>
    public List<NativeCarrierStock>? WarehouseStock{get;set;}
    /// <summary>
    /// POLICY (CARRIER-ROUTE.md "Tritium top-up"): the carrier's internal cargo hold, commodity tonnes by id in id order; null when empty and in
    /// older state. Our own store (the owned carrier's commodity market is still empty and owner market orders are not implemented): deliveries
    /// fill it, the tritium top-up takes from it; never touched by the NPC trade (the bar and the Secure Warehouse are always an exchange,
    /// owner's words). Served as cargo not for sale beside the warehouse stock; used space with it never exceeds the capacity.
    /// </summary>
    public List<NativeCarrierStock>? CargoHold{get;set;}
    /// <summary>POLICY mod (<see cref="NativeCarrierNpcTrade"/>): the last simulated NPC trade period (Unix time / 3600); 0 in older state.</summary>
    public long NpcTradePeriod{get;set;}
    /// <summary>The last upkeep week (<see cref="NativeCarrierUpkeep.Week"/>: weeks since the first Thursday 07:00 UTC); 0 in older state (the clock starts).</summary>
    public long UpkeepWeek{get;set;}
    /// <summary>The owning squadron's id (squadron carrier only, the buyer's squadron at purchase); 0 for a personal carrier and in older state.</summary>
    public uint SquadronId{get;set;}
    /// <summary>
    /// POLICY mod (CARRIER-ROUTE.md): the owner's multi-jump route (the last one, terminal statuses included, until a new one starts); null in older
    /// state and before the first route. An older server ignores the member (unmapped members are skipped) and drops it on its next save.
    /// </summary>
    public NativeCarrierRoute? Route{get;set;}
    /// <summary>The carrier's finance ledger (<see cref="NativeCarrierWallet"/>): every balance change since the wallet existed; null in older state.</summary>
    public NativeCarrierWallet? Wallet{get;set;}
    /// <summary>
    /// POLICY mod (CARRIER-ORDERS.md): the personal carrier's delivery orders and their clock; null in older state and before the first order. An older
    /// server skips the member and drops it on its next save (the reserved credits then simply stay in the balance).
    /// </summary>
    public NativeCarrierOrders? Orders{get;set;}
    /// <summary>
    /// POLICY mod (CARRIER-CONTRACTS.md): the shipyard contracts ordered for this carrier; null in older state and before the first order. An older server
    /// skips the member and drops it on its next save.
    /// </summary>
    public NativeCarrierContracts? Contracts{get;set;}

    /// <summary>A squadron carrier (variant CarrierDockB_Squadron): served with the squadron flag, its own loadout model, core cost and capacity.</summary>
    internal bool IsSquadron=>Variant==NativeCarrierVendor.SquadronVariant;

    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    internal bool Valid()=>Id is >0 and <=uint.MaxValue&&MarketId is >0 and <=uint.MaxValue&&SystemAddress is >0 and <=SystemMask&&BoughtAtMarket!=0
        &&NativeCarrierVendor.ValidCallsign(Callsign)&&VanityName.Length<=NativeCarrierVendor.MaximumVanityName&&Variant is {Length:>0 and <=64}&&Price>=0
        &&Position is {Length:3}&&Rotation is {Length:3}&&Position.Concat(Rotation).All(double.IsFinite)&&(Coords is null||Coords.Length==3&&Coords.All(double.IsFinite))
        &&(BodyAddress==0||(BodyAddress&SystemMask)==SystemAddress)&&(DistanceFromStar is null||double.IsFinite(DistanceFromStar.Value)&&DistanceFromStar>=0)
        &&ArrivalUnix>=0&&Instance is >=0 and <=1024&&PurchasedUnix>=0&&Fuel>=0&&Fuel<=FuelCapacity&&CargoCapacity>=0&&JumpRange>=0
        &&Theme is {Length:>0 and <=64}&&DockingAccess is {Length:>0 and <=64}&&State is {Length:>0 and <=64}
        &&ReservedBalance>=0&&CooldownUntil>=0&&SupportCooldownUntil>=0&&Jumps>=0&&ModifiedUnix>=0&&JumpPlanUnix>=0
        &&(Crew is null||Crew.Count<=64&&Crew.All(pair=>NativeCarrierManagement.Role(pair.Key) is {} role&&role.Key==pair.Key&&pair.Value is not null&&pair.Value.Valid()))
        &&(TaxRates is null||TaxRates.Count<=16&&TaxRates.All(pair=>NativeCarrierManagement.TaxedServices.Contains(pair.Key)&&pair.Value is >=0 and <=100))
        &&(Jump is null||Jump.Valid())
        &&(Livery is null||Livery.Count<=NativeCarrierManagement.LiverySlots.Length&&Livery.All(pair=>NativeCarrierManagement.LiverySlots.Contains(pair.Key)&&pair.Value is not null&&pair.Value.Valid()))
        &&(BartenderOrders is null||BartenderOrders.Count<=NativeCarrierManagement.MaximumBartenderOrders&&BartenderOrders.All(order=>order is not null&&order.Valid())
            &&BartenderOrders.Select(order=>order.MicroresourceId).Distinct().Count()==BartenderOrders.Count)
        &&NpcTradePeriod>=0&&UpkeepWeek>=0&&NativeCarrierStock.Valid(BartenderStock,NativeCarrierManagement.MicroresourceCapacity)&&NativeCarrierStock.Valid(WarehouseStock,CargoCapacity)
        &&NativeCarrierStock.Valid(CargoHold,CargoCapacity)
        &&(WarehouseStock?.Sum(row=>(long)row.Quantity)??0)+(CargoHold?.Sum(row=>(long)row.Quantity)??0)<=CargoCapacity
        &&(Route is null||Route.Valid())
        &&NativeCarrierWallet.Valid(Wallet)&&NativeCarrierOrders.Valid(Orders)&&NativeCarrierContracts.Valid(Contracts);
}

/// <summary>
/// POLICY mod (CARRIER-ROUTE.md): a multi-jump route of an owned carrier. Every hop is requested through the normal jump path
/// (NativeCarrierManagement.Schedule) by the lazy catch-up (NativeCarrierManagement.StepRoute); this record keeps only what cannot be derived from
/// the carrier: the plan, the statuses and the requested hop's departure marker. Hop phases, the next departure and the ETA are derived at read time.
/// </summary>
public sealed class NativeCarrierRoute
{
    internal const int MaximumHops=1024,MaximumText=128;
    internal static readonly string[] Statuses=["scheduled","running","paused","completed","cancelled","stopped"];
    public string Id{get;set;}="";
    /// <summary>scheduled | running | paused | completed | cancelled | stopped.</summary>
    public string Status{get;set;}="";
    /// <summary>A pause asked while the requested hop could no longer be cancelled (pad lockdown or jumping): the route pauses on that arrival.</summary>
    public bool Pausing{get;set;}
    /// <summary>Why the route paused or stopped (owner, jump_cancelled, manual_jump, tritium, hop_refused, error); null otherwise.</summary>
    public string? StopCode{get;set;}
    /// <summary>The machine detail of <see cref="StopCode"/> (the jump validator's refusal reason, an error type); null when none.</summary>
    public string? StopDetail{get;set;}
    public long CreatedUnix{get;set;}
    /// <summary>The (scheduled) start: the virtual time the first hop may be requested at.</summary>
    public long StartUnix{get;set;}
    /// <summary>No hop is requested before this time (the start, or the last resume); the carrier's own cooldown applies on top.</summary>
    public long NotBeforeUnix{get;set;}
    /// <summary>When the route reached a terminal status (completed, cancelled, stopped); 0 while active.</summary>
    public long EndedUnix{get;set;}
    public ulong StartSystem{get;set;}
    public string StartName{get;set;}="";
    public double[] StartCoords{get;set;}=[0,0,0];
    /// <summary><see cref="StartCoords"/> is the blind-jump estimate (boxel centre), not real coordinates; false otherwise and in older state.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool StartCoordsEstimated{get;set;}
    /// <summary>Index of the hop being executed or next to request; = Hops.Count once completed.</summary>
    public int Current{get;set;}
    /// <summary>The departure of the requested hop's jump (the marker that the carrier's jump is this hop); 0 while no hop is requested.</summary>
    public long HopDepartureUnix{get;set;}
    public List<NativeCarrierRouteHop> Hops{get;set;}=[];
    /// <summary>The arrival point of the final stop (TERMINAL-API.md 11.7), null: the default arrival (and in routes stored before it existed).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeCarrierArrivalPoint? Arrival{get;set;}
    /// <summary>
    /// A route started by a carrier call (owner rule 2026-11-13: a call to a system more than 500 ly away plots a route and starts it; CARRIER-SUPPORT.md 5.0):
    /// "come" (<c>/carrier come</c>, the terminal's "to my system") or "support" (<c>/carrier support</c>, "to my position"). Its final hop is a call jump: the
    /// arrival next to the commander, settled from the latest position at the pad lockdown (NativeCarrierManagement.SettleCallPose). Null for every other route and
    /// for routes stored before it existed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Call{get;set;}

    internal bool Active=>Status is "scheduled" or "running" or "paused";
    internal NativeCarrierRouteHop? CurrentHop=>Current>=0&&Current<Hops.Count?Hops[Current]:null;
    internal bool Valid()=>Id is {Length:>0 and <=64}&&Statuses.Contains(Status)&&(StopCode is null||StopCode.Length<=MaximumText)
        &&(StopDetail is null||StopDetail.Length<=MaximumText)&&CreatedUnix>=0&&StartUnix>=0&&NotBeforeUnix>=0&&EndedUnix>=0
        &&StartSystem is >0 and <=NativeOwnedCarrier.SystemMask&&StartName is {Length:<=MaximumText}&&StartCoords is {Length:3}&&StartCoords.All(double.IsFinite)
        &&Hops is {Count:>0 and <=MaximumHops}&&Hops.All(hop=>hop is not null&&hop.Valid())&&Current>=0&&Current<=Hops.Count&&HopDepartureUnix>=0
        &&(Status!="completed"||Current==Hops.Count)&&(Arrival is null||Arrival.Valid())&&Call is null or "come" or "support";
}

/// <summary>One hop of a <see cref="NativeCarrierRoute"/>: the target system as planned, its planned distance and tritium, done with its arrival.</summary>
public sealed class NativeCarrierRouteHop
{
    public ulong SystemAddress{get;set;}
    public string Name{get;set;}="";
    public double[] Coords{get;set;}=[0,0,0];
    public double Distance{get;set;}
    public int Tritium{get;set;}
    public bool Done{get;set;}
    /// <summary>The carrier's arrival in the hop's system (virtual time); 0 until done.</summary>
    public long ArrivalUnix{get;set;}
    internal bool Valid()=>SystemAddress is >0 and <=NativeOwnedCarrier.SystemMask&&Name is {Length:<=NativeCarrierRoute.MaximumText}&&Coords is {Length:3}
        &&Coords.All(double.IsFinite)&&double.IsFinite(Distance)&&Distance>=0&&Tritium>=0&&ArrivalUnix>=0;
}

/// <summary>One stock row of an owned carrier department (POLICY mod, <see cref="NativeCarrierNpcTrade"/>): a microresource or commodity id and its units.</summary>
public sealed class NativeCarrierStock
{
    public ulong Id{get;set;}
    public int Quantity{get;set;}
    internal const int MaximumRows=1024;
    /// <summary>Null, or at most <see cref="MaximumRows"/> rows with ids strictly ascending in 1..2^32-1, positive units, at most <paramref name="capacity"/> in all.</summary>
    internal static bool Valid(List<NativeCarrierStock>? rows,int capacity)
    {
        if(rows is null)return true;
        if(rows.Count is 0 or >MaximumRows)return false;
        long total=0;ulong previous=0;
        foreach(var row in rows)
        {
            if(row is null||row.Id<=previous||row.Id>uint.MaxValue||row.Quantity<=0)return false;
            previous=row.Id;total+=row.Quantity;
        }
        return total<=capacity;
    }
}

/// <summary>A loadout module of an owned carrier's livery (served loadout.modules.&lt;slot&gt;.module {id, name}).</summary>
public sealed class NativeCarrierModule
{
    public string Name{get;set;}="";
    /// <summary>The game module id; 0 when no local catalogue names it (as the captured Carrier01HubSocialSpace).</summary>
    public long Id{get;set;}
    internal bool Valid()=>NativeCarrierManagement.ValidModuleName(Name)&&Id>=0;
}

/// <summary>One concourse bar purchase order: the owner buys up to Quantity units of a microresource for UnitPrice credits each.</summary>
public sealed class NativeCarrierBartenderOrder
{
    public ulong MicroresourceId{get;set;}
    public long UnitPrice{get;set;}
    public int Quantity{get;set;}
    internal bool Valid()=>MicroresourceId is >0 and <=uint.MaxValue&&UnitPrice is >0 and <=NativeCarrierManagement.MaximumBartenderPrice
        &&Quantity is >0 and <=NativeCarrierManagement.MicroresourceCapacity;
}

/// <summary>One crew member of an owned carrier's roster (crewRoster.roster.&lt;role&gt;; names plain text, as served).</summary>
public sealed class NativeCarrierCrewMember
{
    public uint Id{get;set;}
    public string Name{get;set;}="";
    public bool IsFemale{get;set;}
    public int Faction{get;set;}
    /// <summary>Running (true) or suspended (false); an installed optional service only (core roles are always enabled).</summary>
    public bool Enabled{get;set;}=true;
    internal bool Valid()=>Name is {Length:<=64}&&Name.All(c=>c>=' ')&&Faction is >=0 and <=64;
}

/// <summary>A scheduled jump: destination system and pose (computed when scheduled), departure time and tritium cost (both fixed when scheduled).</summary>
public sealed class NativeCarrierJump
{
    public ulong SystemAddress{get;set;}
    /// <summary>The destination body the pose is relative to (system address | index &lt;&lt; 55), 0 = body 0 (StarPose).</summary>
    public ulong BodyAddress{get;set;}
    /// <summary>
    /// The body the owner asked for (request bodyAddr), else 0; kept for the log and diagnosis. The served destination is <see cref="BodyAddress"/>
    /// (the pose's body; it differs from the request when the requested body's radius is unknown, POLICY: never a pose the client may cull).
    /// </summary>
    public ulong RequestedBody{get;set;}
    public double[]? Coords{get;set;}
    /// <summary><see cref="Coords"/> is the blind-jump estimate (boxel centre), not real coordinates; false for every other jump.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CoordsEstimated{get;set;}
    /// <summary>The pose is the blind-jump pose (source blind); false for every other jump.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Blind{get;set;}
    public double[] Position{get;set;}=[0,0,0];
    public double[] Rotation{get;set;}=[0,0,0];
    public double? DistanceFromStar{get;set;}
    public int Instance{get;set;}
    public long RequestedUnix{get;set;}
    public long DepartureUnix{get;set;}
    public int Fuel{get;set;}
    public double Distance{get;set;}
    /// <summary>A summon jump (<c>/carrier come</c>, any system, and the support call's jump): the pose is next to the commander (physical safety only),
    /// settled again from the latest position at the pad lockdown (<see cref="NativeCarrierManagement.SettleCallPose"/>).</summary>
    public bool Summon{get;set;}
    /// <summary>A support jump (<c>/carrier support</c> or the terminal's support call, CARRIER-SUPPORT.md 5): from the pad lockdown on the pose is recomputed
    /// 5-7 km from the commander (<see cref="NativeCarrierManagement.SettleCallPose"/>) when the commander flies there with a fresh position; else the scheduled
    /// pose stays. False for every other jump and for jumps stored before it existed.</summary>
    public bool Support{get;set;}
    /// <summary>Where the carrier arrives, for arrival countdown news ("next to you", "at its parking ring by the nav beacon", "near
    /// &lt;body&gt;", or a summon's "moved out to ..., because ..."); null for jumps scheduled before it existed.</summary>
    public string? Arrive{get;set;}
    /// <summary>Legacy mail-countdown mask, retained for save compatibility. Request-time Local News does not read or change it.</summary>
    public int Countdown{get;set;}
    /// <summary>The owner's arrival pick from the terminal (TERMINAL-API.md 11.7), null for every other jump and for jumps stored before it existed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeCarrierArrivalPoint? ArrivalPoint{get;set;}
    /// <summary>Null: the pick was used as chosen; "moved": used, moved out from a star; otherwise why the default arrival was used instead
    /// (<see cref="NativeCarrierManagement.ArrivalNoRadius"/> and the other codes).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ArrivalFallback{get;set;}
    /// <summary>
    /// A carrier call within the carrier's own system with the server switch <c>online.carrierSupport.sameSystemJump</c> off (CARRIER-SUPPORT.md 5): the countdown
    /// runs on the server only, the departure is never served to the client (fleetcarrier/info, fleetcarrier/system, starsystem, bodysite/state, pushes), and at
    /// completion the carrier moves with a new instance and a starsystem refresh. False for every other jump and for jumps stored before it existed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden{get;set;}
    /// <summary>A call jump (<see cref="Summon"/> or <see cref="Support"/>): when its arrival pose was settled from the commander's latest position
    /// (<see cref="NativeCarrierManagement.SettleCallPose"/>); 0 = not yet (and for every jump stored before it existed).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long PosedUnix{get;set;}
    /// <summary>How the call's arrival pose was settled: "commander" (next to the position reported then) or the reason the scheduled pose stayed
    /// ("stale-position", "not-in-system", "not-flying", "aboard", or a refusal code of the pose rules); null before it was settled.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PoseCode{get;set;}
    /// <summary>The age in seconds of the commander's position report the settled pose used (or found too old); 0 when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long PoseAge{get;set;}
    internal bool Valid()=>SystemAddress is >0 and <=NativeOwnedCarrier.SystemMask&&(BodyAddress==0||(BodyAddress&NativeOwnedCarrier.SystemMask)==SystemAddress)
        &&PosedUnix>=0&&PoseAge>=0&&(PoseCode is null||PoseCode.Length is >0 and <=32)&&(!Hidden||Summon||Support)
        &&(ArrivalPoint is null||ArrivalPoint.Valid())&&(ArrivalFallback is null||ArrivalFallback.Length is >0 and <=32)
        &&(Arrive is null||Arrive.Length<=512)&&Countdown is >=0 and <=7
        &&(RequestedBody==0||(RequestedBody&NativeOwnedCarrier.SystemMask)==SystemAddress)
        &&(Coords is null||Coords.Length==3&&Coords.All(double.IsFinite))&&Position is {Length:3}&&Rotation is {Length:3}&&Position.Concat(Rotation).All(double.IsFinite)
        &&(DistanceFromStar is null||double.IsFinite(DistanceFromStar.Value)&&DistanceFromStar>=0)&&Instance is >=0 and <=1024
        &&RequestedUnix>=0&&DepartureUnix>=RequestedUnix&&Fuel>=0&&double.IsFinite(Distance)&&Distance>=0;
}
