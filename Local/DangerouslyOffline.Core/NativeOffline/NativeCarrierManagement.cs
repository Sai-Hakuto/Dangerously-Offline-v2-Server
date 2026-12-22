using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Owner management of the commander's own fleet carrier (stable host): crew/jobspecifications, owner/packs/list, owner/banking, crew/activate|
/// deactivate|enabled|replace, owner/taxrate, owner/dockingaccess, owner/theme, owner/vanityname, owner/illegalconsumables, owner/marketprice (GET),
/// owner/bartenderprice (GET, PUT), owner/livery, loadout (GET, the in-world appearance of the owned carrier),
/// destination (+ /cancel) with lazy jump execution (a docked owner rides along), bodysite/state (the client's in-world jump state poll of the owned carrier's instance), and
/// 404 for every other carrier route. Design and evidence: CARRIER-VENDOR.md, section "Owner management" (testing_tools/living-world/backend);
/// in-world jump states: EDO-research/carrier-jump-visuals-334925.md.
/// <para>EVIDENCE (client exe 334925, static RE of the request builders and reply handlers; RVAs in CARRIER-MANAGEMENT.md): every owner PUT reply
/// handler (banking 47A6DD0, crew 47A7B20, taxrate 47B1440, dockingaccess 47B2950, theme inline in 4818630, destination 254A950) acts only on a 2xx
/// JSON object and feeds it to the carrier component's update (vt+0x50 -&gt; 1465820 -&gt; the fleetcarrier/info parser 145BE20, which reads the
/// top-level "fleetcarrier" member); non-2xx replies are dropped silently; 5xx, 411 and 499 are retried (poll 9A3250), every other 4xx stops at once.
/// So every reply is 200 {fleetCarrierId, marketId, fleetcarrier: owner view} (the info callback 1450F40 reads fleetCarrierId at the root) and every
/// refusal a 4xx other than 411/499.</para>
/// <para>Owner view values (finance, crewRoster, capacityUsage) follow 126 official fleetcarrier/info replies of real carriers (private capture
/// full-20261030-045438, shapes and relations only): see <see cref="Details"/>. Service economics: the public 2022 table (install, active and suspended
/// upkeep, space; carrier-mgmt-web-research.md), consistent with the captured roster salaries and crew space (6,620 t for all 11 services).</para>
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    private const string Root="/2.0/elite/fleetcarrier/";
    internal const string JobSpecifications=Root+"crew/jobspecifications",PacksList=Root+"owner/packs/list",Banking=Root+"owner/banking",
        CrewActivate=Root+"crew/activate",CrewDeactivate=Root+"crew/deactivate",CrewEnabled=Root+"crew/enabled",CrewReplace=Root+"crew/replace",
        TaxRate=Root+"owner/taxrate",DockingAccess=Root+"owner/dockingaccess",Theme=Root+"owner/theme",VanityName=Root+"owner/vanityname",
        IllegalConsumables=Root+"owner/illegalconsumables",MarketPrice=Root+"owner/marketprice",Destination=Root+"destination",
        DestinationCancel=Root+"destination/cancel",BartenderPrice=Root+"owner/bartenderprice",Livery=Root+"owner/livery",
        Loadout=Root+"loadout";
    /// <summary>Squadron routes the client may call around carrier management; no local squadron model serves them (404, never 501).</summary>
    internal static readonly string[] RefusedSquadronRoutes=["/2.0/elite/squadron/season/list","/2.0/elite/squadron/configure"];
    internal static IReadOnlyList<string> Routes=>[JobSpecifications,PacksList,Banking,CrewActivate,CrewDeactivate,CrewEnabled,CrewReplace,TaxRate,
        DockingAccess,Theme,VanityName,IllegalConsumables,MarketPrice,Destination,DestinationCancel,BartenderPrice,Livery,Loadout];
    /// <summary>
    /// Loadout slots owner/livery may change (the cosmetic slots of the served loadout; FuelTank, FrameShiftDrive and SocialSpace are refused).
    /// INFERENCE: the live request named "PaintJob" (a served slot key); the other five are the remaining cosmetic slots of the captured catalogue;
    /// ATC (the carrier's ATC voice): EVIDENCE the client's CarrierLiveryModule kinds are 1 Layout, 2 PaintJob, 3 EngineColour, 4 HoloMarker,
    /// 5 ATC, 6 InteriorTheme (30A83B0); the kind-5 setter (vt+0xA8, 1461320) resolves its slot by the constant "ATC" (0x51C109C); the Livery
    /// overview walks kinds 1..6 (484A1D0); every captured carrier record keys the voice "ATC"; extra_type 301 is "carrier ATC". INFERENCE (high):
    /// the screen's sender takes the slot name from the target (vt+0x98, not traced for kind 5) and sends "ATC", as it sent "PaintJob".
    /// </summary>
    internal static readonly string[] LiverySlots=["Nameplate","PaintJob","EngineColour","HoloMarker","Layout","ATC","InteriorTheme"];
    /// <summary>The ATC slot takes only ATC voice packs, and no other slot takes one (POLICY: a voice in a paint slot is a malformed request).</summary>
    internal const string AtcSlot="ATC";
    /// <summary>
    /// Concourse bar bounds. POLICY: at most 64 orders; the purchase orders' quantities share the served microresource capacity (capacityUsage.
    /// microresourceCapacityTotal 1,000); unit prices fit the client's int32 query value (344C600 formats unitPrice and qty with 53C9E0).
    /// </summary>
    internal const int MaximumBartenderOrders=64,MicroresourceCapacity=1000;
    internal const long MaximumBartenderPrice=int.MaxValue;

    /// <summary>
    /// One roster role (captured crewRoster.roster key, served order) with its job specification. EVIDENCE: the 14 roster keys of every captured
    /// fleetcarrier/info; the client parses roster and jobSpecifications keys with one case-insensitive table (115C2B0), so both use these keys
    /// ("blackmarket" = role 9, the Secure Warehouse; not "carrierblackmarket" = 0x1B). Values: public 2022 table (Capacity = space in tonnes,
    /// UpfrontCost = install, Salary = active weekly upkeep, PausedFee = suspended weekly upkeep); core roles cost nothing and take no space.
    /// </summary>
    internal sealed record RoleSpec(string Key,bool Core,int Capacity,long UpfrontCost,long Salary,long PausedFee);
    internal static readonly RoleSpec[] Roles=
    [
        new("captain",true,0,0,0,0),new("commodities",true,0,0,0,0),new("carrierfuel",true,0,0,0,0),
        new("refuel",false,500,40_000_000,1_500_000,750_000),new("repair",false,180,50_000_000,1_500_000,750_000),
        new("rearm",false,250,95_000_000,1_500_000,750_000),new("voucherredemption",false,100,150_000_000,1_850_000,850_000),
        new("shipyard",false,3000,250_000_000,6_500_000,1_800_000),new("outfitting",false,1750,250_000_000,5_000_000,1_500_000),
        new("blackmarket",false,250,165_000_000,2_000_000,1_250_000),new("exploration",false,120,150_000_000,1_850_000,700_000),
        new("bartender",false,150,200_000_000,1_750_000,1_250_000),new("vistagenomics",false,120,150_000_000,1_500_000,700_000),
        new("pioneersupplies",false,200,250_000_000,5_000_000,1_500_000),
    ];
    /// <summary>The role of a roster key or request role= value (the client sends e.g. "BlackMarket"; matched case-insensitively), else null.</summary>
    internal static RoleSpec? Role(string? name)=>name is null?null:Roles.FirstOrDefault(role=>string.Equals(role.Key,name,StringComparison.OrdinalIgnoreCase));
    /// <summary>EVIDENCE: finance.service_taxation members of every captured fleetcarrier/info (an object; the taxrate request body uses the same keys).</summary>
    internal static readonly string[] TaxedServices=["bartender","pioneersupplies","rearm","refuel","repair","shipyard","outfitting"];
    /// <summary>EVIDENCE: the client's theme names (1745260, sent by owner/theme 343FEE0); "None" for a carrier without a theme (captured 49 of 126).</summary>
    internal static readonly string[] Themes=["None","AntiXeno","Mercenary","BountyHunter","Explorer","Pirate","SearchAndRescue","Salvage","Miner","Trader","Smuggler","Powerplay"];
    /// <summary>EVIDENCE: owner/dockingaccess access= values (14144F4E0) = captured docking.accessLevel values.</summary>
    internal static readonly string[] AccessLevels=["all","squadron","friends","squadronfriends","none"];
    /// <summary>EVIDENCE (126 captured carriers): coreCost 5,000,000 and debtThreshold -300,000,000 on every one.</summary>
    internal const long CoreCost=5_000_000,DebtThreshold=-300_000_000;
    /// <summary>
    /// EVIDENCE (23 captured fleetcarrier/info replies of 21 distinct squadron carriers, captures full-20261101-000606 and -072857): coreCost
    /// 10,000,000 on every one; maintenance = coreCost + servicesCost on 21 of 23 (the other two carry a larger amount not modelled).
    /// </summary>
    internal const long SquadronCoreCost=10_000_000;
    /// <summary>The weekly core upkeep of <paramref name="carrier"/>: <see cref="SquadronCoreCost"/> for a squadron carrier, else <see cref="CoreCost"/>.</summary>
    internal static long CoreCostOf(NativeOwnedCarrier carrier)=>carrier.IsSquadron?SquadronCoreCost:CoreCost;
    /// <summary>
    /// The served weekly salary of an installed role of <paramref name="carrier"/> (active upkeep while running, suspended upkeep while suspended).
    /// EVIDENCE (the same 21 squadron carriers): an installed running shipyard has salary 0 on 22 of 22 records (its crew space 3,000 still
    /// counts; a not-installed one shows 6,500,000 like a personal carrier); every other role matches the personal table. POLICY: a suspended
    /// squadron shipyard costs 0 too (no sample; never more than the running one).
    /// </summary>
    internal static long SalaryOf(NativeOwnedCarrier carrier,RoleSpec role,bool enabled)
        =>carrier.IsSquadron&&role.Key=="shipyard"?0:enabled?role.Salary:role.PausedFee;
    /// <summary>
    /// Jump timeline (public sources, carrier-mgmt-web-research.md 3.6): departure about 15 minutes after the request on a whole minute, the jump
    /// takes 72 s, a 290 s cooldown follows it, a cancelled jump blocks a new request for 60 s; maximum range 500 ly; carrier mass 25,000 t.
    /// </summary>
    internal const long PreparationSeconds=14*60,JumpSeconds=72,PostJumpCooldown=290,CancelCooldown=60;
    /// <summary>
    /// In-world departure state edges (seconds before departure), in the client's clock.
    /// <para>EVIDENCE (client 334925): the expected-state buckets of the 5 s tick (34696C0: pending at 540 s or more, confirmed below, processing
    /// below 120 s, 5 below 60 s); the tick polls bodysite/state only while the known state is BEHIND the bucket, so a state ahead of it is final
    /// until the next push or read.</para>
    /// <para>EVIDENCE (official captures 20261025-203347 .. 20261031-103105, every starsystem active-instance departure and fleetcarrier/system
    /// current.departure with a future or recent timestamp; time left = timestamp minus the API reply's Date header): pending at 855 and 858 s;
    /// confirmed at 191-590 s; processed at 138 s and below; no processing. The client's clock is the server's: its fTime query member equals the
    /// reply Date within 10 s on 2,515 of 2,603 replies (run 20261031-083058), while the capture observer's own clock ran 100-110 s behind. The
    /// 236-272 s window of carrier-jump-arming-334925.md was measured in that observer clock; the 145-271 s window of carrier-jump-visuals-334925.md
    /// was in the server clock but from fleetcarrier/system samples only (the starsystem samples add confirmed at 191 s and processed at 136-138 s).
    /// So the official edges are pending-&gt;confirmed in (590, 855] s and confirmed-&gt;processed in (138, 191] s.</para>
    /// <para>EVIDENCE (official ride with plaintext pushes, capture 20261101-000606 + its LogChat netLog; that observer's clock ran 105 s behind the
    /// reply Date, so the times below are converted to server time): the confirmed push came at about T-560 (the starsystem refetch right after it
    /// read confirmed at 560 s left); the processing and processed pushes came together at about T-138 (refetch: processed at 136 s left); no push
    /// at T. The census cluster of processed at 136-138 s is that refetch after the push, so the official flip is about T-138. The interior jump
    /// screen moved to phase 2 (sirens, docks closing) at T-3:00 by its own timer, before that push (carrier-jump-arming-334925.md 8), so the
    /// lockdown is client-timed and keys on the departure timestamp, not on state 5 (INFERENCE).</para>
    /// <para>POLICY: pending while 600 s or more remain, confirmed below that (599 s left; inside the observed 560-590+ s spread and ahead of the
    /// client's 540 s bucket, so no poll is needed), processed at 138 s left and below (the official flip) through the 72 s jump. The same "at or
    /// above = earlier state" convention as the client's buckets. Owner refusals (cancel, a replacing destination, the summon, the taxi hold) key on
    /// <see cref="LockdownLeadSeconds"/> instead.</para>
    /// </summary>
    internal const long ConfirmedLeadSeconds=600,ProcessedLeadSeconds=138;
    /// <summary>
    /// The pad lockdown (seconds before departure): EVIDENCE (maintainer, official interior screen, carrier-jump-arming-334925.md 8) phase 2 "securing
    /// carrier for departure" with sirens and closing docks at T-3:00. POLICY: from here on the owner can no longer cancel, replace or summon away
    /// the jump (it is also before the record can reach state 5 at <see cref="ProcessedLeadSeconds"/>, so a refused cancel never meets a record
    /// that would not see it).
    /// </summary>
    internal const long LockdownLeadSeconds=180;
    /// <summary>
    /// An incoming carrier's arrival state in its destination system (starsystem listing, arrival pushes, bodysite/state of the new instance).
    /// EVIDENCE (capture 20261101-000606, server time; two carriers): the destination starsystem lists the incoming instance from the confirmed phase
    /// (arrival "confirmed" at 524 s left), "processed" from about T-138 (pushes processing then processed, arrival only), and "success" from about
    /// T+45 (processed at T+13 and T+33, success at T+46 and T+48; the success push at T+49). POLICY: success at
    /// <see cref="ArrivalSuccessLagSeconds"/> after the departure. Null while the departure is still pending (not listed).
    /// </summary>
    internal const long ArrivalSuccessLagSeconds=45;
    internal static string? IncomingState(long departure,long now)
        =>DepartureState(departure,now) switch{"pending"=>null,"confirmed"=>"confirmed",_=>now-departure>=ArrivalSuccessLagSeconds?"success":"processed"};
    /// <summary>
    /// The scheduled departure's in-world state at <paramref name="now"/> (fleetcarrier/system, bodysite/state and the push; see the edges above).
    /// The same for every observer, the owner docked aboard included: a docked owner rides along (<see cref="Advance"/>), so the jump always
    /// happens and the record must reach 5 for the carrier to leave (EVIDENCE: selector 34749C0 hides a record at 5 with a passed departure).
    /// The former POLICY ("confirmed" while the owner was docked, because the jump then waited for the owner) is gone with the ride-along.
    /// </summary>
    internal static string DepartureState(long departure,long now)
        =>departure-now>=ConfirmedLeadSeconds?"pending":departure-now>ProcessedLeadSeconds?"confirmed":"processed";
    /// <summary>
    /// The departure state of the owner view (fleetcarrier/info, every owner PUT reply, carrierUpdated) from the in-world state.
    /// EVIDENCE (official captures, the departing carriers' info replies): info is time-staged like fleetcarrier/system ("pending" 854 s before the
    /// departure, "confirmed" 269-501 s before; capture-observer clock, about 100 s less in the client's clock, see the edges above), not a
    /// constant "confirmed". Live v29 (run 447694ab, 10:12 UTC): after PUT destination the client
    /// read no fleetcarrier/system and received no push (every IRC session was refused) until 10:29, so this view was its only departure data and
    /// served "confirmed" from T-14 min, about five minutes before any official carrier is confirmed. POLICY: inside the last 180 s (no official info
    /// sample there) the owner view stays "confirmed", the live-proven panel state; the in-world record alone carries "processed" (state 5).
    /// </summary>
    internal static string OwnerDepartureState(string inWorld)=>inWorld=="processed"?"confirmed":inWorld;
    /// <summary>
    /// GET bodysite/state: EVIDENCE the client's carrier tick 2385920 (every 5 s, current system) requests it for a carrier instance whose known
    /// arrival or departure state is behind its time bucket (builder 238AAE0, url "2.0/elite/bodysite/state", query 3421140
    /// &amp;bodySiteId=&lt;carrier id&gt;&amp;instanceId=&lt;instance&gt;); the reply reader is 237F620 (below).
    /// </summary>
    internal const string BodySiteState="/2.0/elite/bodysite/state";
    internal const double MaximumRange=500,CarrierMass=25_000;
    /// <summary>POLICY (public community formula only, carrier-mgmt-web-research.md: mass 15,000 t for a squadron carrier): the jump fuel mass of a squadron carrier.</summary>
    internal const double SquadronCarrierMass=15_000;
    private const int MaximumBody=16*1024;

    private readonly Func<EconomyPack?> pack;
    private readonly Func<long> clock;
    private readonly Action<ulong> stale;
    private readonly Func<ulong,SystemBodySites?> bodies;
    private readonly Func<AccountState,ulong,bool> permitLocked;
    private readonly Func<string,(string Name,long Id)?> module;
    private readonly Func<AccountState,string,bool?> owned;
    private readonly HyperspaceDestinationResolver? resolveDestination;

    /// <param name="stale">Called with every system whose cached documents are stale after a carrier change (jump, theme, services, livery).</param>
    /// <param name="permitLocked">True for a permit-locked system (no carrier may jump there).</param>
    /// <param name="module">A carrier loadout module by name (case-insensitive; canonical name and game id) beyond the default loadout: the captured
    /// carrier catalogue, then the staged store items; null when no local source names it.</param>
    /// <param name="resolveDestination">The hyperspace destination check (the same resolver commander/hyperspace uses): a docked owner rides along
    /// only into a system whose starsystem document can be served; it also yields the authored metadata to restore. Null: no check, no metadata.</param>
    /// <param name="owned">owner/livery ownership of a module name (NativeCosmetics.OwnsModule): false leaves the slot unapplied (200), null (no store item lists
    /// it: the default loadout, the captured carrier catalogue) and true accept it. Null: nothing is checked.</param>
    internal NativeCarrierManagement(Func<EconomyPack?> pack,Func<long> clock,Action<ulong> stale,Func<ulong,SystemBodySites?>? bodies=null,
        Func<AccountState,ulong,bool>? permitLocked=null,Func<string,(string Name,long Id)?>? module=null,HyperspaceDestinationResolver? resolveDestination=null,
        Func<AccountState,string,bool?>? owned=null)
    {
        this.owned=owned??((_,_)=>null);
        this.pack=pack;this.clock=clock;this.stale=stale;this.bodies=bodies??(_=>null);this.permitLocked=permitLocked??((_,_)=>false);this.module=module??(_=>null);
        this.resolveDestination=resolveDestination;
    }

    /// <param name="marketList">market/list body of (system, market, blackMarket) for the commander (owner/marketprice GET); null without market data.</param>
    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,bool,string?>? marketList=null)
    {
        if(!path.StartsWith(Root,StringComparison.Ordinal)||!Routes.Contains(path))return null;
        Log(path,method,query,body);
        NativeProfileData.OwnCommander(account,query);
        if(path==JobSpecifications)
        {
            NativeProfileData.Verb(method,"GET");
            // Without a carrier (or for another market) the previous 404 stays: the client then installs its 3-role default (254A6F0).
            if(Select(account,query) is not {} owned||query.TryGetValue("marketId",out var text)&&text!=Number(owned.MarketId))
                throw new NativeDataException(404,"No local fleet carrier crew job specifications are available.");
            return new(200,RenderJobSpecifications(owned.IsSquadron));
        }
        var carrier=Select(account,query)??throw Refuse(404,"The commander owns no fleet carrier.","none",path);
        switch(path)
        {
            case PacksList:
                // EVIDENCE: the management loading gate (47ACBC0, +0x380) completes on any terminal reply; packs are not modelled (no packs, empty object).
                NativeProfileData.Verb(method,"GET");RequireCarrier(carrier,query,"marketId",path);
                return new(200,"{}");
            case MarketPrice:
                if(method!="GET")throw Refuse(404,"Carrier trade orders are not modelled locally.","trade-orders",path);
                RequireCarrier(carrier,query,"marketId",path);
                // EVIDENCE: the GET reply is parsed by the shared market/list parser (4818F50 -> 3403D80); market/list's own body is reused verbatim.
                return new(200,marketList?.Invoke(carrier.SystemAddress,carrier.MarketId,Flag(query,"blackMarket"))??"{\"commodities\":{}}");
            case Loadout:
                // EVIDENCE (client 334925): the carrier's appearance step 1458120 sends GET fleetcarrier/loadout?fleetCarrierId= (builder 340AFF0) and
                // reads root "CarrierDockB" -> "modules" (parser 1443AFF30) into the carrier's module container (1449FC0: Layout, EngineColour and
                // PaintJob only); without a 2xx JSON object it seeds a default per slot from the carrier id (14493A0). Official reply (capture
                // full-20261029-213852): {"CarrierDockB":{"Carrier":"CarrierDockB","modules":{the info loadout slots}}}. POLICY: the owned carrier
                // only (another id stays 404, as before: the client keeps its seeded default).
                NativeProfileData.Verb(method,"GET");RequireCarrier(carrier,query,"fleetCarrierId",path);
                return new(200,NativeSyntheticPlayers.RenderLoadout(NativeCarrierVendor.OwnedView(account,carrier,clock())!));
            case BartenderPrice when method=="GET":
                // EVIDENCE: the commodities screen GETs bartenderprice instead of marketprice when its bar flag (+0x11) is set (4827760; query
                // &marketId= by 3410A10); the reply goes to 4888800 -> 34045E0 (see WriteBartender). POLICY: no service check (no orders, empty list).
                RequireCarrier(carrier,query,"marketId",path);
                return new(200,NativeSyntheticPlayers.Render(writer=>{writer.WriteStartObject();WriteBartender(writer,carrier);writer.WriteEndObject();}));
        }
        if(method!="PUT")throw new NativeDataException(405,"Unsupported native endpoint method.");
        // POLICY: only taxrate and livery are known to carry a body; an unexpected one elsewhere is logged (carrier.owner.request) and ignored, not refused.
        var now=clock();
        long? credits=null;
        switch(path)
        {
            case Banking:credits=Bank(account,carrier,query,now);break;
            case CrewActivate:case CrewReplace:Hire(carrier,query,path,now);stale(carrier.SystemAddress);break;
            case CrewDeactivate:Uninstall(carrier,query);stale(carrier.SystemAddress);break;
            case CrewEnabled:Enable(carrier,query);stale(carrier.SystemAddress);break;
            case TaxRate:Tax(carrier,query,body);break;
            case DockingAccess:
            {
                RequireCarrier(carrier,query,"fleetCarrierId",path);
                var access=NativeProfileData.Field(query,"access");
                if(!AccessLevels.Contains(access))throw Refuse(400,"Unknown carrier docking access.","access",path);
                carrier.DockingAccess=access;carrier.AllowNotorious=Bool(query,"allowNotorious");
                break;
            }
            case Theme:
            {
                RequireCarrier(carrier,query,"fleetCarrierId",path);
                var theme=NativeProfileData.Field(query,"theme");
                carrier.Theme=Themes.FirstOrDefault(name=>string.Equals(name,theme,StringComparison.OrdinalIgnoreCase))??throw Refuse(400,"Unknown carrier theme.","theme",path);
                stale(carrier.SystemAddress);   // the starsystem entry's activity_type follows the theme
                break;
            }
            case VanityName:
            {
                RequireCarrier(carrier,query,"fleetCarrierId",path);
                var text=NativeProfileData.Field(query,"vanityName");
                // INFERRED: hex of the ASCII bytes as in the buy's carrierName (same client encoding of every carrier name); plain printable text otherwise.
                carrier.VanityName=NativeCarrierVendor.DecodeName(text)??NativeCarrierVendor.ValidName(text)??throw Refuse(400,"Invalid carrier name.","name",path);
                break;
            }
            case IllegalConsumables:
                RequireCarrier(carrier,query,"fleetCarrierId",path);
                carrier.AllowIllegalConsumables=Bool(query,"allowIllegal");break;
            case Destination:Schedule(account,carrier,query,now);RouteInterrupted(account,carrier,now,"manual_jump");break;
            case Livery:Paint(account,carrier,query,body);stale(carrier.SystemAddress);break;   // every served view carries the loadout
            case BartenderPrice:Bartender(carrier,query);break;
            case DestinationCancel:
                RequireCarrier(carrier,query,"fleetCarrierId",path,required:false);
                if(carrier.Jump is not {} jump)throw Refuse(400,"No carrier jump is scheduled.","no-jump",path);
                if(now>=jump.DepartureUnix)throw Refuse(400,"The carrier jump has already started.","departed",path);
                // EVIDENCE: from ProcessedLeadSeconds the in-world record may already hold state 5 (served "processed"); the client polls only while
                // its known state is behind the time bucket (2385920 / 34696C0), so it would never see the cancel and would still hide the carrier at
                // the departure time. POLICY: no cancel inside the pad lockdown (LockdownLeadSeconds, phase 2 at T-3:00, before state 5); 400 = final for the client.
                if(jump.DepartureUnix-now<=LockdownLeadSeconds)throw Refuse(400,"The carrier jump can no longer be cancelled: the landing pads are locked.","lockdown",path);
                CancelJump(carrier,now);
                RouteJumpCancelled(account,carrier,now);
                break;
        }
        // A carrier bought before the theme names were pinned stored "Unknown": persisted as served ("None") with its first owner change.
        carrier.Theme=ServedTheme(carrier.Theme);
        // The served version (max(arrival, ModifiedUnix)) follows configuration changes, not jump plans. EVIDENCE (official captures): every
        // departing carrier's version predates both its arrival and its scheduling (pending 859 s ahead: version 10 days old, arrival 12 min old),
        // so scheduling or cancelling a jump does not move it. POLICY: the other owner routes keep moving it (no official owner capture).
        if(path is not(Destination or DestinationCancel))carrier.ModifiedUnix=Math.Max(now,carrier.ModifiedUnix+1);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.updated","Owned fleet carrier updated by its owner.",
            new Dictionary<string,string?>{["route"]=path[Root.Length..],["carrierId"]=Number(carrier.Id),["balance"]=Number(carrier.Balance),
                ["reserved"]=Number(carrier.ReservedBalance),["services"]=string.Join(",",carrier.Crew?.Where(p=>Role(p.Key) is {Core:false}).Select(p=>p.Key+(p.Value.Enabled?"":"(paused)"))??[])});
        // EVIDENCE (4818F50, slot +0x190): a bartenderprice PUT reply object feeds the carrier update (vt+0x50) and is then parsed again as the bar
        // list (4888800 -> 34045E0), so it carries the bar's microresources beside the owner view.
        return OwnerReply(account,carrier,credits,path==BartenderPrice?writer=>WriteBartender(writer,carrier):null);
    }

    /// <summary>
    /// The owned carrier an owner request names: by its marketId, else its fleetCarrierId (the field each route's builder sends), else the
    /// personal carrier, else the squadron carrier. An id naming neither falls back to the personal carrier (when there is one), so the route's own
    /// id check (RequireCarrier) refuses it with 404 as before. POLICY: the commander who bought the squadron carrier manages it as its leader
    /// (no squadron rank check; the imported leader rank carries every carrier_* permission).
    /// </summary>
    internal static NativeOwnedCarrier? Select(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        if(account.NativeFleetCarrier is not {} ledger)return null;
        if(query.TryGetValue("marketId",out var market)&&ulong.TryParse(market,NumberStyles.None,CultureInfo.InvariantCulture,out var marketId)
            &&ledger.ByMarket(marketId) is {} byMarket)return byMarket;
        if(query.TryGetValue("fleetCarrierId",out var site)&&ulong.TryParse(site,NumberStyles.None,CultureInfo.InvariantCulture,out var siteId)
            &&ledger.ById(siteId) is {} bySite)return bySite;
        return ledger.Carrier??ledger.SquadronCarrier;
    }

    /// <summary>The owned carrier (personal or squadron) the commander's current vessel is docked at (or was left at, on foot), else null.</summary>
    internal static NativeOwnedCarrier? Aboard(AccountState account)=>account.NativeFleetCarrier?.Owned.FirstOrDefault(carrier=>DockedAtCarrier(account,carrier));

    /// <summary>404 + diagnostic for every other carrier route and the squadron routes the client may call (never the retried 501).</summary>
    internal static NativeDataReply? Fallback(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(!path.StartsWith(Root,StringComparison.Ordinal)&&!RefusedSquadronRoutes.Contains(path))return null;
        Log(path,method,query,body,unserved:true);
        NativeProfileData.OwnCommander(account,query);
        throw new NativeDataException(404,"This fleet carrier operation is not available locally.");
    }

    // ---- owner operations (validate everything, then mutate; a refusal leaves the carrier unchanged) ----

    /// <summary>
    /// owner/banking. EVIDENCE (481CF30/340B410): marketId, transactionType deposit|withdraw, amount, finalBalance = the commander's credits after the
    /// transfer. The reply's credits make the client store the balance absolutely (2591DD0), so a retried request cannot double-apply on the client.
    /// POLICY: a withdrawal may take the carrier balance above the reserve only; finalBalance within the settlement tolerance.
    /// </summary>
    private static long Bank(AccountState account,NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,long now)
    {
        NativeCombatServices.RequireAlive(account);
        RequireCarrier(carrier,query,"marketId",Banking);
        var deposit=NativeProfileData.Field(query,"transactionType") switch{"deposit"=>true,"withdraw"=>false,_=>throw Refuse(400,"Unknown carrier bank transaction.","type",Banking)};
        var amount=Long(query,"amount");
        if(amount<=0)throw Refuse(400,"The carrier bank amount must be positive.","amount",Banking);
        var save=NativeStationModel.Current(account);
        var credits=save.Snapshot.Credits;
        long after,balance;
        if(deposit)
        {
            // Credits held for shipyard contracts (charged at the next main menu, CARRIER-CONTRACTS.md) are not free to deposit.
            if(amount>credits-NativeCarrierContractRules.Held(account)-NativePermitShop.Held(account))throw Refuse(409,"Insufficient credits for this native operation.","credits",Banking);
            after=credits-amount;balance=checked(carrier.Balance+amount);
        }
        else
        {
            if(amount>Available(carrier))throw Refuse(409,"The carrier's available balance is too low.","carrier-balance",Banking);
            after=checked(credits+amount);balance=carrier.Balance-amount;
        }
        if(query.TryGetValue("finalBalance",out var finalText)&&(!long.TryParse(finalText,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var final)
            ||!NativeStationModel.Within(final,after,amount)))
            throw Refuse(409,"Native balance differs from the server price.","finalBalance",Banking);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=after}});
        NativeCarrierWallet.Apply(carrier,deposit?amount:-amount,NativeCarrierWallet.Owner,new Dictionary<string,string>{["d"]=deposit?"in":"out"},now);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.banking","Carrier bank transfer applied once.",
            new Dictionary<string,string?>{["type"]=deposit?"deposit":"withdraw",["amount"]=Number(amount),["creditsBefore"]=Number(credits),["creditsAfter"]=Number(after),
                ["carrierBalance"]=Number(balance)});
        return after;
    }

    /// <summary>
    /// crew/activate (install an optional service and hire its crew member) and crew/replace (a new crew member for an installed or core role).
    /// EVIDENCE (340B8D0/340C170): marketId, role, name, id, faction, isFemale, avatarStr. The client checks the job's upfrontcost against the carrier
    /// balance and its capacity against capacityUsage.freeSpace before offering activation (46EFDE0); the same checks refuse here. POLICY: install
    /// debits upfrontcost from the carrier bank (journal CarrierCrewServices in public samples; EDDiscovery subtracts the install cost); replace is free.
    /// </summary>
    private static void Hire(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,string path,long now)
    {
        RequireCarrier(carrier,query,"marketId",path);
        var role=Role(NativeProfileData.Field(query,"role"))??throw Refuse(400,"Unknown carrier crew role.","role",path);
        var crew=carrier.Crew??=new();
        var installed=role.Core||crew.ContainsKey(role.Key);
        if(path==CrewActivate)
        {
            if(role.Core||installed)throw Refuse(400,"This carrier service is already installed.","installed",path);
            if(role.Capacity>OrderableSpace(carrier))throw Refuse(409,"The carrier has no free space for this service.","space",path);
            if(role.UpfrontCost>Available(carrier))throw Refuse(409,"The carrier's available balance is too low.","carrier-balance",path);
        }
        else if(!installed)throw Refuse(400,"This carrier service is not installed.","not-installed",path);
        var member=UnknownMembers.Carry(crew.GetValueOrDefault(role.Key),new NativeCarrierCrewMember
        {
            // Id 0 marks an inactive role in the served roster (captured), so a missing or zero id is replaced by a generated one.
            Id=query.TryGetValue("id",out var idText)&&uint.TryParse(idText,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:GeneratedId(carrier,role,carrier.ModifiedUnix),
            Name=CrewName(query.GetValueOrDefault("name"))??NativeCarrierVendor.CrewName(carrier.Id,Array.IndexOf(Roles,role)),
            IsFemale=Bool(query,"isFemale"),
            Faction=query.TryGetValue("faction",out var factionText)&&int.TryParse(factionText,NumberStyles.None,CultureInfo.InvariantCulture,out var faction)&&faction is >=0 and <=64?faction:0,
            // A replaced crew member keeps the service's state; an installed service starts running; core roles always run.
            Enabled=path==CrewActivate||role.Core||!crew.TryGetValue(role.Key,out var previous)||previous.Enabled,
        });
        if(path==CrewActivate)NativeCarrierWallet.Apply(carrier,-role.UpfrontCost,NativeCarrierWallet.Modules,new Dictionary<string,string>{["role"]=role.Key},now);
        crew[role.Key]=member;
    }

    /// <summary>crew/deactivate (340BCB0: marketId, role): removes an installed optional service and frees its space. POLICY: no refund (EDDiscovery's state machine credits nothing).</summary>
    private static void Uninstall(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query)
    {
        RequireCarrier(carrier,query,"marketId",CrewDeactivate);
        var role=Role(NativeProfileData.Field(query,"role"))??throw Refuse(400,"Unknown carrier crew role.","role",CrewDeactivate);
        if(role.Core)throw Refuse(400,"A core carrier service cannot be removed.","core",CrewDeactivate);
        if(carrier.Crew?.Remove(role.Key)!=true)throw Refuse(400,"This carrier service is not installed.","not-installed",CrewDeactivate);
    }

    /// <summary>crew/enabled (340BEE0: marketId, role, enabled): suspends (0) or resumes (1) an installed optional service; upkeep follows (salary / pausedfee).</summary>
    private static void Enable(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query)
    {
        RequireCarrier(carrier,query,"marketId",CrewEnabled);
        var role=Role(NativeProfileData.Field(query,"role"))??throw Refuse(400,"Unknown carrier crew role.","role",CrewEnabled);
        var enabled=NativeProfileData.Field(query,"enabled") switch{"1"=>true,"0"=>false,_=>throw Refuse(400,"Invalid carrier service state.","enabled",CrewEnabled)};
        if(role.Core)throw Refuse(400,"A core carrier service cannot be suspended.","core",CrewEnabled);
        if(carrier.Crew?.GetValueOrDefault(role.Key) is not {} member)throw Refuse(400,"This carrier service is not installed.","not-installed",CrewEnabled);
        member.Enabled=enabled;
    }

    /// <summary>
    /// owner/taxrate. EVIDENCE (481CB40/344CA50): marketId, rate, reserved (the edited reserve, absolute credits) and a JSON object body of the edited
    /// per-service rates {"service": int}. POLICY: services among <see cref="TaxedServices"/>, rates 0-100 (public journals show up to 100), reserve
    /// 0..bank balance; "rate" is logged only (meaning not pinned).
    /// </summary>
    private static void Tax(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        RequireCarrier(carrier,query,"marketId",TaxRate);
        var rates=new Dictionary<string,int>(carrier.TaxRates??new());
        if(body.Length>MaximumBody)throw Refuse(400,"The carrier tax body is too large.","body",TaxRate);
        if(body.Length>0)
        {
            JsonDocument json;
            try{json=JsonDocument.Parse(body);}
            catch(JsonException){throw Refuse(400,"The carrier tax body is not JSON.","body",TaxRate);}
            using(json)
            {
                if(json.RootElement.ValueKind!=JsonValueKind.Object)throw Refuse(400,"The carrier tax body is not an object.","body",TaxRate);
                foreach(var member in json.RootElement.EnumerateObject())
                {
                    var service=TaxedServices.FirstOrDefault(name=>string.Equals(name,member.Name,StringComparison.OrdinalIgnoreCase))
                        ??throw Refuse(400,"Unknown taxed carrier service.","service",TaxRate);
                    if(member.Value.ValueKind!=JsonValueKind.Number||!member.Value.TryGetInt32(out var rate)||rate is <0 or >100)
                        throw Refuse(400,"A carrier tax rate must be 0 to 100.","rate",TaxRate);
                    rates[service]=rate;
                }
            }
        }
        var reserved=carrier.ReservedBalance;
        if(query.ContainsKey("reserved"))
        {
            reserved=Long(query,"reserved");
            if(reserved<0||reserved>Math.Max(0,carrier.Balance))throw Refuse(409,"The carrier reserve exceeds its balance.","reserved",TaxRate);
        }
        carrier.TaxRates=rates.Count==0?null:rates;carrier.ReservedBalance=reserved;
    }

    /// <summary>
    /// owner/livery. EVIDENCE (ctor 4788420, builder 344BF70): query &amp;fleetCarrierId= only, the body a serialized JSON object; live v23: a 60-byte
    /// body {"modules":{"PaintJob":"paintjob_carrierdockb_independent"}} after shipyard/livery/categories and shipyard/livery/order; senders 4845320/4846E20
    /// equip the item locally first, then send {"modules":{slot:item name}}. Validation (POLICY):
    /// a JSON object whose "modules" is a non-empty object of <see cref="LiverySlots"/> (case-insensitive) to module names; anything else 400.
    /// The ATC slot takes only an ATCVoicePack_ module and no other slot takes one (400). The
    /// served module needs a game id (loadout.modules.&lt;slot&gt;.module.id): the default loadout and the ATC voice table
    /// (<see cref="NativeCarrierVendor.AtcVoicePacks"/>), then the captured carrier catalogue and the staged
    /// store items name it (served with the canonical spelling; the client sent lower case); a name no local source knows is refused 409 with a
    /// carrier.owner.livery.unknown diagnostic (a well-formed request the local data cannot serve). A module a staged store item sells must be in
    /// the commander's entitlement set (the set the Livery screen's owned flags come from; COSMETICS.md), else that slot is not applied: 200 with the
    /// unchanged loadout and a carrier.owner.livery.unowned warning; defaults and catalogue-only modules have no store sku and pass. INFERENCE: the reply is the standard owner reply (the reply handler is not traced).
    /// </summary>
    private void Paint(AccountState account,NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        RequireCarrier(carrier,query,"fleetCarrierId",Livery);
        if(body.Length is 0 or >MaximumBody)throw Refuse(400,"The carrier livery body is missing or too large.","body",Livery);
        var choices=new Dictionary<string,NativeCarrierModule>(carrier.Livery??new());
        JsonDocument json;
        try{json=JsonDocument.Parse(body);}
        catch(JsonException){throw Refuse(400,"The carrier livery body is not JSON.","body",Livery);}
        using(json)
        {
            if(json.RootElement.ValueKind!=JsonValueKind.Object||!json.RootElement.TryGetProperty("modules",out var modules)||modules.ValueKind!=JsonValueKind.Object
                ||!modules.EnumerateObject().Any())
                throw Refuse(400,"The carrier livery body has no modules object.","body",Livery);
            foreach(var member in modules.EnumerateObject())
            {
                var slot=LiverySlots.FirstOrDefault(name=>string.Equals(name,member.Name,StringComparison.OrdinalIgnoreCase));
                if(slot is null)
                {
                    // The slot name is logged (identifier-shaped, bounded) so a live request naming a slot we do not know shows what the client sent.
                    OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.livery.slot",
                        "The carrier livery request names a slot this server does not accept.",
                        new Dictionary<string,string?>{["slot"]=ValidModuleName(member.Name)?member.Name:"(not an identifier)"});
                    throw Refuse(400,"Unknown carrier livery slot.","slot",Livery);
                }
                // Live v38: the screen sends {"modules":{"PaintJob":null}} to take a slot off; the slot returns to the default loadout.
                if(member.Value.ValueKind==JsonValueKind.Null){choices.Remove(slot);continue;}
                if(member.Value.ValueKind!=JsonValueKind.String||member.Value.GetString() is not {} name||!ValidModuleName(name)
                    ||(slot==AtcSlot)!=NativeCarrierVendor.IsAtcVoicePack(name))
                    throw Refuse(400,"Invalid carrier livery module.","module",Livery);
                // EVIDENCE (carrier census): a squadron carrier only ever wears CarrierDockBSquadron_Layout01, a personal one only CarrierDockB_Layout0N.
                // POLICY: a layout of the other model is refused (409); every other slot takes the same modules on both models (no gate by variant).
                if(slot=="Layout"&&NativeCarrierVendor.IsSquadronLayout(name)!=carrier.IsSquadron)
                    throw Refuse(409,"This layout belongs to the other carrier model.","layout-model",Livery);
                // A resolved entry that would not pass NativeCarrierModule.Valid (state load) is treated as unknown, never stored.
                var style=NativeContentBuild.LawAndDisorder(account)?NativeCarrierVendor.Styles.GetValueOrDefault(name):null;
                if(style is not null&&slot!=style.Slot)
                    throw Refuse(400,"Invalid carrier livery slot for this module.","module",Livery);
                (string Name,long Id)? resolved=style is null?NativeCarrierVendor.KnownModule(name)??module(name):(style.Name,style.Id);
                if(resolved is not {} found||!ValidModuleName(found.Name)||found.Id<0)
                {
                    OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.livery.unknown",
                        "No local catalogue names this carrier livery module; the change is refused.",new Dictionary<string,string?>{["slot"]=slot,["module"]=name});
                    throw Refuse(409,"This carrier livery module is unknown locally.","unknown-module",Livery);
                }
                // Not owned: acknowledged without applying (the slot keeps its stored module), never a 4xx: the screen equipped it locally
                // first and only its 2xx path (483DE30) is traced, as the ship path's Unapplied (NativeShipyardServices.FitCosmetic).
                if(owned(account,found.Name)==false)
                {
                    OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.livery.unowned",
                        "The commander does not own this store cosmetic; the slot is acknowledged unchanged.",new Dictionary<string,string?>{["slot"]=slot,["module"]=found.Name});
                    continue;
                }
                choices[slot]=new(){Name=found.Name,Id=found.Id};
            }
        }
        carrier.Livery=choices;
    }

    /// <summary>A module name as the client sends it and the catalogues spell it: 1-128 ASCII letters, digits and underscores.</summary>
    internal static bool ValidModuleName(string? name)=>name is {Length:>0 and <=128}&&name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_');

    /// <summary>
    /// PUT owner/bartenderprice. EVIDENCE (builder 344C600, disassembled; sender 481B860): &amp;marketId= &amp;microresourceId= then
    /// &amp;transactionType=cancel (quantity argument 0), or purchaseOrder (positive) / offerForSale (negative, sent negated) with &amp;unitPrice= and
    /// &amp;qty= (both int32, positive on the wire); no blackMarket. POLICY: the concourse bar must be installed and running for a purchase order (the
    /// client only opens it then), while a cancel is always accepted; a purchase order replaces the microresource's previous order, needs its unitPrice x qty within the available balance and its qty
    /// within the free microresource capacity (beside the other orders and the bar's stock, <see cref="NativeOwnedCarrier.BartenderStock"/>); a cancel
    /// of an absent order is a no-op (a retried cancel stays 200); offerForSale is refused 409 (the commander's purchase route at a carrier bar,
    /// vendors/microresources/multibuy at vendorType 50, has no sample, so an offer could never be served).
    /// </summary>
    private static void Bartender(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query)
    {
        RequireCarrier(carrier,query,"marketId",BartenderPrice);
        var id=NativeStationModel.ULong(query,"microresourceId");
        if(id is 0 or >uint.MaxValue)throw Refuse(400,"Invalid microresource id.","microresource",BartenderPrice);
        var transaction=NativeProfileData.Field(query,"transactionType");
        if(transaction is not("cancel" or "purchaseOrder" or "offerForSale"))throw Refuse(400,"Unknown carrier bar transaction.","type",BartenderPrice);
        // A cancel is always accepted: orders survive a suspended or uninstalled bar and their allocation must stay releasable.
        if(transaction!="cancel"&&carrier.Crew?.GetValueOrDefault("bartender") is not {Enabled:true})throw Refuse(409,"The carrier's concourse bar is not running.","bartender",BartenderPrice);
        var previous=carrier.BartenderOrders?.FirstOrDefault(order=>order.MicroresourceId==id);
        var orders=(carrier.BartenderOrders??[]).Where(order=>order.MicroresourceId!=id).ToList();
        if(transaction=="offerForSale")throw Refuse(409,"Carrier bar sale offers are not modelled locally (no commander purchase route is known).","no-offer",BartenderPrice);
        if(transaction=="purchaseOrder")
        {
            var price=Long(query,"unitPrice");var quantity=Long(query,"qty");
            if(price is <=0 or >MaximumBartenderPrice)throw Refuse(400,"Invalid carrier bar unit price.","price",BartenderPrice);
            if(quantity is <=0 or >MicroresourceCapacity)throw Refuse(400,"Invalid carrier bar quantity.","qty",BartenderPrice);
            if(previous is null&&orders.Count>=MaximumBartenderOrders)throw Refuse(409,"The carrier bar has too many orders.","orders",BartenderPrice);
            if(orders.Sum(order=>order.Quantity)+quantity+BartenderStocked(carrier)>MicroresourceCapacity)
                throw Refuse(409,"The carrier has no free microresource capacity.","capacity",BartenderPrice);
            if(price*quantity>Available(carrier)+(previous is null?0:previous.UnitPrice*previous.Quantity))
                throw Refuse(409,"The carrier's available balance is too low.","carrier-balance",BartenderPrice);
            orders.Add(new(){MicroresourceId=id,UnitPrice=price,Quantity=(int)quantity});
        }
        carrier.BartenderOrders=orders.Count==0?null:orders;
    }

    /// <summary>
    /// The concourse bar list ("microresources"), as the GET reply and beside the owner view in the PUT reply. EVIDENCE (parser 34045E0, reached
    /// through 4888800 when the screen's bar flag is set): "microresources" is an object read member by member; a row is skipped unless "name" is a
    /// string, "id" an integer and "basePrice" an integer; buyPrice, sellPrice, stock, stockBracket, demand, demandBracket, consumer, producer are
    /// integers or floored floats (absent: 0); the row is resolved by id (vt+0x20), name is read and discarded. The parser clears the list first.
    /// INFERENCE (market/list semantics, no bar reply captured): a purchase order is a row the commander sells into (sellPrice = unitPrice,
    /// demand = qty, demandBracket 2, consumer 1); member key and name = the decimal id (as the captured microresources objects key by id);
    /// basePrice = unitPrice (no local galactic average).
    /// <para>POLICY mod (simulated NPC trade, <see cref="NativeCarrierNpcTrade"/>): a stocked item (<see cref="NativeOwnedCarrier.BartenderStock"/>) is a row
    /// the commander would buy from (buyPrice = the NPC sale price, stock = units, stockBracket 2, producer 1, basePrice = the bar median); an item
    /// with an order and stock is one row (the order members, plus buyPrice and stock); order-only rows are unchanged. One member per id.</para>
    /// </summary>
    internal void WriteBartender(Utf8JsonWriter writer,NativeOwnedCarrier carrier)
    {
        writer.WriteStartObject("microresources");
        var stocked=(carrier.BartenderStock??[]).Where(row=>NativeCarrierNpcTrade.BarMedian(row.Id) is not null).ToDictionary(row=>row.Id,row=>row.Quantity);
        foreach(var order in carrier.BartenderOrders??[])
        {
            var key=Number(order.MicroresourceId);
            var stock=stocked.Remove(order.MicroresourceId,out var units)?units:0;
            writer.WriteStartObject(key);
            writer.WriteNumber("id",order.MicroresourceId);writer.WriteString("name",key);writer.WriteNumber("basePrice",order.UnitPrice);
            writer.WriteNumber("buyPrice",stock>0?BarSalePrice(order.MicroresourceId):0);writer.WriteNumber("sellPrice",order.UnitPrice);writer.WriteNumber("stock",stock);
            writer.WriteNumber("stockBracket",stock>0?2:0);
            writer.WriteNumber("demand",order.Quantity);writer.WriteNumber("demandBracket",2);writer.WriteNumber("consumer",1);writer.WriteNumber("producer",stock>0?1:0);
            writer.WriteEndObject();
        }
        foreach(var (id,stock) in stocked.OrderBy(pair=>pair.Key))
        {
            var key=Number(id);
            writer.WriteStartObject(key);
            writer.WriteNumber("id",id);writer.WriteString("name",key);writer.WriteNumber("basePrice",NativeCarrierNpcTrade.BarMedian(id)!.Value);
            writer.WriteNumber("buyPrice",BarSalePrice(id));writer.WriteNumber("sellPrice",0);writer.WriteNumber("stock",stock);writer.WriteNumber("stockBracket",2);
            writer.WriteNumber("demand",0);writer.WriteNumber("demandBracket",0);writer.WriteNumber("consumer",0);writer.WriteNumber("producer",1);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
    private long BarSalePrice(ulong id)=>NativeCarrierNpcTrade.Price(NativeCarrierNpcTrade.BarMedian(id)!.Value,NpcTradeOptions.SellPercent);

    /// <summary>The NPC trade tuning (<see cref="NativeCarrierNpcTrade"/>; set by OfflineGameData from EDO_CARRIER_NPC_TRADE).</summary>
    internal NativeCarrierNpcTradeOptions NpcTradeOptions{get;set;}=NativeCarrierNpcTradeOptions.Default;
    /// <summary>The weekly upkeep charge (<see cref="NativeCarrierUpkeep"/>; set by OfflineGameData from EDO_CARRIER_UPKEEP; default off).</summary>
    internal bool UpkeepEnabled{get;set;}

    /// <summary>
    /// The visitor economy's view of a system (economy pack): its population and whether a station (not a carrier) of the system offers refuel
    /// ("Refuel"), repair ("Repair") or rearm ("Restock"/"Rearm"), the pack names <see cref="EconomyMappers.DocumentServices"/> maps. No pack loaded or
    /// an unreadable shard: <see cref="CarrierSystemContext.Unknown"/>. A system the loaded pack does not list has no stations: population 0
    /// (a trickle) and no alternative (inelastic, owner rule 2).
    /// </summary>
    internal CarrierSystemContext SystemContext(ulong address)
    {
        try
        {
            if(pack() is not {} economy)return CarrierSystemContext.Unknown;
            // A damaged pack (the manifest lists the shard, the file is missing) is no evidence of an empty system: neutral, as without a pack.
            if(economy.GetSystem(address) is not {} system)return economy.AbsenceIsAuthoritative(address)?new(0,false,false,false):CarrierSystemContext.Unknown;
            var stations=system.Markets.Where(market=>!market.IsFleetCarrier).ToArray();
            return new(system.Population,stations.Any(market=>market.HasService("Refuel")),stations.Any(market=>market.HasService("Repair")),
                stations.Any(market=>market.HasService("Restock")||market.HasService("Rearm")));
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return CarrierSystemContext.Unknown;}
    }

    /// <summary>
    /// The owned carrier's weekly upkeep (<see cref="NativeCarrierUpkeep.Charge"/>, behind EDO_CARRIER_UPKEEP) up to now, with one carrier.upkeep row per
    /// charged week (warning carrier.upkeep.shortfall when the bank could not pay it all). Runs after <see cref="Trade"/> at the top of every dispatch;
    /// never throws (a failure restores the bank and logs carrier.upkeep.failed).
    /// </summary>
    /// <param name="horizon">The pre-pass's inactivity horizon (<see cref="Horizon"/>, the same for every catch-up of the pass); null = read now.</param>
    internal NativeCarrierUpkeep.Result? Upkeep(AccountState account,long? horizon=null)
    {
        NativeCarrierUpkeep.Result? first=null;
        horizon??=NativeCarrierActivity.SimulationHorizon(account,clock());
        foreach(var owned in account.NativeFleetCarrier?.Owned.ToArray()??[])
        {
            var result=Upkeep(owned,horizon);
            first??=result;
        }
        return first;
    }

    /// <summary>One owned carrier's weekly upkeep (see <see cref="Upkeep(AccountState)"/>); <paramref name="horizon"/>: <see cref="NativeCarrierActivity.SimulationHorizon"/>.</summary>
    internal NativeCarrierUpkeep.Result? Upkeep(NativeOwnedCarrier carrier,long? horizon=null)
    {
        var balance=carrier.Balance;var before=(carrier.ReservedBalance,carrier.UpkeepWeek);
        NativeCarrierUpkeep.Result? result;
        var now=clock();
        try{result=NativeCarrierUpkeep.Charge(carrier,now,UpkeepEnabled,horizon);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            NativeCarrierWallet.RestoreUncommitted(carrier,balance);(carrier.ReservedBalance,carrier.UpkeepWeek)=before;
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.upkeep.failed","Carrier upkeep charge failed; nothing was charged.",
                new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id)},error);
            return null;
        }
        if(result is {Suspended:>0}&&horizon is {} limit)NativeCarrierActivity.LogSuspended(carrier.Id,"upkeep",result.Suspended,limit,now);
        if(result is null||!result.Enabled||result.Weeks-result.Dropped-result.Suspended<=0)return result;
        var fields=new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["week"]=Number(carrier.UpkeepWeek),["weeks"]=Number(result.Weeks),
            ["dropped"]=Number(result.Dropped),["charge"]=Number(result.Charge),["paid"]=Number(result.Paid),["shortfall"]=Number(result.Shortfall),
            ["balance"]=Number(carrier.Balance)};
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.upkeep","Weekly fleet carrier upkeep charged (EDO_CARRIER_UPKEEP).",fields);
        if(result.Shortfall>0)OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.upkeep.shortfall",
            "The carrier bank could not pay the weekly upkeep; the bank floors at 0 (LOCAL POLICY: carrier debt is not modelled).",fields);
        return result;
    }

    /// <summary>
    /// POLICY mod: the simulated NPC trade of the owned carrier's bar and Secure Warehouse up to now (<see cref="NativeCarrierNpcTrade.Tick"/>), with one
    /// carrier.npc.trade info row when a period was simulated. Runs at the top of every dispatch after <see cref="Advance"/> (commits with the call);
    /// never throws, never moves the served version and pushes nothing (the next read carries the stock and balance).
    /// </summary>
    /// <param name="horizon">The pre-pass's inactivity horizon (<see cref="Horizon"/>, the same for every catch-up of the pass); null = read now.</param>
    internal NativeCarrierNpcTrade.Result? Trade(AccountState account,long? horizon=null)
    {
        NativeCarrierNpcTrade.Result? first=null;
        horizon??=NativeCarrierActivity.SimulationHorizon(account,clock());
        foreach(var owned in account.NativeFleetCarrier?.Owned.ToArray()??[])
        {
            var result=Trade(owned,horizon,NativeContentBuild.LawAndDisorder(account));
            first??=result;
        }
        return first;
    }

    /// <summary>One owned carrier's simulated NPC trade (see <see cref="Trade(AccountState)"/>); <paramref name="horizon"/>: <see cref="NativeCarrierActivity.SimulationHorizon"/>.</summary>
    internal NativeCarrierNpcTrade.Result? Trade(NativeOwnedCarrier carrier,long? horizon=null,bool splitMarkets=false)
    {
        NativeCarrierNpcTrade.Result? result;
        var now=clock();
        var balance=carrier.Balance;var before=(Copy(carrier.BartenderStock),Copy(carrier.WarehouseStock));
        // The pack lookup only when a period is due (most dispatches fall inside the current hour).
        var due=carrier.NpcTradePeriod>0&&Math.Max(0,now)/NativeCarrierNpcTrade.PeriodSeconds>carrier.NpcTradePeriod;
        try{result=NativeCarrierNpcTrade.Tick(carrier,now,NpcTradeOptions,system:due?SystemContext(carrier.SystemAddress):null,horizon:horizon,splitMarkets:splitMarkets);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // POLICY: a failing tick must never block the dispatch nor repeat on every request: stock and bank are restored and the failed periods
            // are skipped (the clock moves to now), so the failure is logged once per hour at most. The wallet is untouched (rows commit last).
            NativeCarrierWallet.RestoreUncommitted(carrier,balance);(carrier.BartenderStock,carrier.WarehouseStock)=before;
            carrier.NpcTradePeriod=Math.Max(carrier.NpcTradePeriod,Math.Max(0,now)/NativeCarrierNpcTrade.PeriodSeconds);
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.npc.trade.failed","Simulated carrier NPC trade failed; its periods are skipped.",
                new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id)},error);
            return null;
        }
        if(result is {Suspended:>0}&&horizon is {} limit)NativeCarrierActivity.LogSuspended(carrier.Id,"npc",result.Suspended,limit,now);
        // Switched off: the clock moved, nothing traded, nothing to log.
        if(result is null||!NpcTradeOptions.Enabled||result.Periods==0)return result;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.npc.trade","Simulated NPC visitors traded with the owned carrier (POLICY mod).",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["periods"]=Number(result.Periods),["dropped"]=Number(result.Dropped),
                ["enabled"]=NpcTradeOptions.Enabled?"true":"false",
                ["barVisitors"]=Number(result.Bar.Visitors),["barBought"]=Number(result.Bar.Bought),["barSold"]=Number(result.Bar.Sold),
                ["barPaid"]=Number(result.Bar.Paid),["barReceived"]=Number(result.Bar.Received),
                ["warehouseVisitors"]=Number(result.Warehouse.Visitors),["warehouseBought"]=Number(result.Warehouse.Bought),["warehouseSold"]=Number(result.Warehouse.Sold),
                ["warehousePaid"]=Number(result.Warehouse.Paid),["warehouseReceived"]=Number(result.Warehouse.Received),
                ["refused"]=Number(result.Bar.Refused+result.Warehouse.Refused),
                ["serviceVisitors"]=Number(result.Services.Visitors),["servicePurchases"]=Number(result.Services.Purchases),["serviceLost"]=Number(result.Services.Lost),
                ["serviceSpent"]=Number(result.Services.Spent),["serviceMaterial"]=Number(result.Services.Material),["serviceMargin"]=Number(result.Services.Margin),
                ["serviceTax"]=Number(result.Services.Tax),["vouchersRedeemed"]=Number(result.Services.Redeemed),["voucherValue"]=Number(result.Services.VoucherValue),
                ["officeCut"]=Number(result.Services.Cut),
                ["net"]=Number(result.Net),["balance"]=Number(carrier.Balance),
                ["barStock"]=Number(BartenderStocked(carrier)),["warehouseStock"]=Number(WarehouseStocked(carrier))});
        return result;
        static List<NativeCarrierStock>? Copy(List<NativeCarrierStock>? rows)=>rows?.Select(row=>UnknownMembers.Carry(row,new NativeCarrierStock{Id=row.Id,Quantity=row.Quantity})).ToList();
    }

    /// <summary>
    /// destination. EVIDENCE (2556ED0/340D300): fleetCarrierId, systemAddr, optional bodyAddr (systemAddr = bodyAddr &amp; 0x7FFFFFFFFFFFFF) and jumpDelay;
    /// refusal codes as the reply handler 254A950 maps them (409 = Thargoid system, never a generic refusal here): 413 permit locked, 414 out of range,
    /// 415 insufficient fuel, 417 cooldown, 418 prohibited; another 4xx shows a generic failure. Tritium (community formula, public): round(5 +
    /// distance x (used space + depot + 25,000) / 200,000). POLICY: a new request replaces a scheduled jump; jumpDelay is logged only. The owner may
    /// schedule while docked on the carrier (game behaviour, public sources: the docked commander travels with it; <see cref="Advance"/>).
    /// <para>In-system jump. EVIDENCE (live v34): from the system map the client sent PUT destination with systemAddr = the carrier's own system and
    /// bodyAddr = another body of it (index != 0). Public source (Drake-Class Carrier, fandom wiki): a carrier may jump between bodies of its system
    /// from the System Map for a flat 5 t of tritium (= the formula at 0 ly). POLICY: accepted for a real body (index != 0) other than the carrier's
    /// body, with distance 0 and the whole normal lifecycle (preparation, departure states, new instance, ride-along, cooldown); the same system
    /// without a body stays 418 same-system (live v29 sent it without bodyAddr) and the carrier's own body, requested or as the resolved pose
    /// (a body without a known radius resolves to the nav beacon), 418 same-body.</para>
    /// </summary>
    /// <returns>The destination pose's source (Pose: requested-*, commander, body, nav-beacon).</returns>
    /// <param name="arrival">The owner's arrival pick from the terminal (TERMINAL-API.md 11.7; <see cref="ArrivalPose"/>): used when it resolves safely, else the default
    /// arrival with the fallback code kept on the jump; it also allows a move within the carrier's own system without a bodyAddr.</param>
    /// <param name="here">A carrier call within the carrier's own system (<see cref="CallHere"/>): the arrival pose next to the commander, already checked by the
    /// caller. It allows the same system without a bodyAddr and the carrier's own body (the pose is a point near the commander, not a body).</param>
    /// <param name="hidden">The call's jump is not served to the client (<see cref="NativeCarrierJump.Hidden"/>; switch sameSystemJump off).</param>
    /// <param name="planned">A route hop's planned coordinates of <c>systemAddr</c>: used only when <see cref="Coords(ulong)"/> knows none.</param>
    private string Schedule(AccountState account,NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,long now,string route=Destination,bool summon=false,
        NativeCarrierArrivalPoint? arrival=null,SummonPlace? here=null,bool hidden=false,double[]? planned=null)
    {
        RequireCarrier(carrier,query,"fleetCarrierId",route);
        var system=NativeStationModel.ULong(query,"systemAddr");
        ulong body=0;
        if(query.ContainsKey("bodyAddr"))
        {
            body=NativeStationModel.ULong(query,"bodyAddr");
            if((body&NativeOwnedCarrier.SystemMask)!=system)throw Refuse(400,"The destination body is not in the destination system.","body",route);
            // Index 0 (bodyAddr == systemAddr) names no body (body 0 is the barycentre of a multi-star system): no body chosen.
            if(body>>55==0)body=0;
        }
        if(system is 0 or >NativeOwnedCarrier.SystemMask)throw Refuse(418,"The carrier cannot jump to this system.","system",route);
        var inSystem=system==carrier.SystemAddress;
        if(inSystem&&body==0&&arrival is null&&here is null)throw Refuse(418,"Choose a body of the system to move the carrier within it.","same-system",route);
        if(carrier.Jump is {} pending&&now>=pending.DepartureUnix)throw Refuse(418,"The carrier is already jumping.","jumping",route);
        // A new request replaces the scheduled jump, i.e. cancels it: refused inside the pad lockdown like destination/cancel (the client record may
        // already hold state 5 and is not polled again), as the summon does. 418 = prohibited (a generic failure client-side).
        if(carrier.Jump is {} locked&&locked.DepartureUnix-now<=LockdownLeadSeconds)
            throw Refuse(418,"The carrier's current jump can no longer be changed: the landing pads are locked.","lockdown",route);
        if(now<carrier.CooldownUntil)throw Refuse(417,"The carrier jump drive is cooling down.","cooldown",route);
        // POLICY (owned-carrier taxi MOD): refused up front while the taxi state ties the commander to the carrier's system (418 = prohibited,
        // a generic failure client-side), instead of an abandoned jump and its cooldown at T-180.
        if(account.NativeSave is {} rider&&NativeTaxiServices.CarrierHold(rider,carrier.MarketId,DockedAtCarrier(account,carrier)) is {} hold)
            throw Refuse(418,"A taxi ride ties the commander to the carrier's system ("+hold+").","taxi-hold",route);
        // In-system: the carrier's own coordinates (kept as stored), distance exactly 0 (5 t); no permit or resolver check for the system it is in
        // (Carry moves no commander between systems then).
        // A route hop also carries the coordinates it was planned with (<paramref name="planned"/>, the catalogue's own), so a hop requested while
        // the catalogue is still being rebuilt after a restart is measured alike.
        // Blind jump (owner request, TEST 2026-11-25): a system no source has coordinates for is measured by its boxel estimate (JumpCoords), as
        // the FSD reaches it; real coordinates always win.
        var (from,fromEstimated)=CarrierCoords(carrier);
        var (to,toEstimated)=inSystem?(from,fromEstimated):JumpCoords(system,planned);
        if(!inSystem&&permitLocked(account,system))throw Refuse(413,"The destination system is permit locked.","permit",route);
        // The owner may be aboard at the jump (docked now or docking before it) and then rides along, so every scheduled jump must lead to a system
        // the commander can be moved into (the hyperspace resolver); Advance checks again and cancels a jump that became uncarriable.
        if(!inSystem&&!Servable(account,system))throw Refuse(418,"The destination system cannot be served locally.","unservable",route);
        var distance=inSystem?0:Math.Sqrt(from.Zip(to,(a,b)=>(a-b)*(a-b)).Sum());
        if(distance>MaximumRange)throw Refuse(414,"The destination is out of the carrier's range.","range",route);
        // POLICY (review 2026-11-25): a large estimate (mass codes f-h, error above BlindUncertainLimit) cannot tell whether a jump near the limit
        // is in range: refused rather than guessed (414, a range failure client-side).
        if(!inSystem&&EstimateError(carrier.SystemAddress,fromEstimated,system,toEstimated) is var error&&error>BlindUncertainLimit&&distance+error>MaximumRange)
            throw Refuse(414,"The destination is too far to be sure it is in range: its position is only estimated (about "+error.ToString("0",CultureInfo.InvariantCulture)
                +" ly uncertain); visit it or a nearer system first.","blind-range-uncertain",route);
        var fuel=FuelCost(carrier,distance);
        if(fuel>carrier.Fuel)throw Refuse(415,"The carrier has too little tritium for this jump.","fuel",route);
        // No anchor at all (no body site, no nav beacon, not the commander's system): refused like an unservable destination, since the client
        // would not keep the carrier at the stale body-0 pose (live v29).
        // A summon (/carrier come, /carrier support from another system: <paramref name="summon"/>) arrives next to the commander with physical safety only (SummonPose); every other jump by Pose.
        var near=here??(summon&&body==0?SummonPose(account,carrier.Id,system):null);
        // An arrival pick: its own pose when it resolves safely (ArrivalPose), else the default arrival below with the fallback code (never a refusal of its own).
        string? arrivalFallback=null;string unusable=ArrivalUnknown;
        var picked=arrival is not null&&near is null?ArrivalPose(account,carrier.Id,system,arrival,out unusable):null;
        if(arrival is not null&&near is null)arrivalFallback=picked is {} used?used.Moved:unusable;
        var (bodyAddress,position,rotation,fromStar,poseSource)=near is {} called?(called.Pose.Body,called.Pose.Position,called.Pose.Rotation,(double?)null,called.Source)
            :picked is {} chosen?(chosen.Pose.Body,chosen.Pose.Position,chosen.Pose.Rotation,(double?)null,"arrival-"+arrival!.Kind)
            :Pose(account,carrier.Id,system,body)??throw Refuse(418,"The destination system has no local anchor for a carrier pose.","no-anchor",route);
        // POLICY (review 2026-11-25): the blind pose is unproven live (v29: the client did not keep a carrier in the body-0 frame and the aboard owner
        // was left in empty space), so no blind jump while the owner is docked aboard; Advance cancels one the owner boarded later.
        if(poseSource==BlindSource&&!BlindAboard&&DockedAtCarrier(account,carrier))
            throw Refuse(418,BlindAboardMessage,"blind-aboard",route);
        // The resolved pose decides (POLICY): the body the carrier is at again, or a body without a known radius that resolves to the nav beacon the
        // carrier already stands at, is 418 same-body; a carrier at the beacon may move to any body of known radius.
        if(inSystem&&bodyAddress==carrier.BodyAddress&&here is null)throw Refuse(418,"The carrier is already at this body.","same-body",route);
        var ratio=PoseRatio(account,system,bodyAddress,position);
        var instance=1+(int)(BitConverter.ToUInt32(SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-jump/"+Number(carrier.Id)+"/"+Number(carrier.Jumps+1))),0)%200);
        if(instance==carrier.Instance)instance=instance%200+1;
        // Departure on a whole minute 14-15 minutes ahead (the public sample departs 14 min 02 s after its request).
        var departure=DepartureFor(now);
        carrier.Jump=new()
        {
            SystemAddress=system,BodyAddress=bodyAddress,RequestedBody=body,Coords=to,CoordsEstimated=toEstimated,Blind=poseSource==BlindSource,
            Position=position,Rotation=rotation,DistanceFromStar=fromStar,
            Instance=instance,RequestedUnix=now,DepartureUnix=departure,Fuel=fuel,Distance=Math.Round(distance,5),
            Summon=near is not null,Hidden=hidden&&inSystem&&here is not null,
            Arrive=near?.Where??(arrival is not null?ArrivalText(arrival,arrivalFallback,picked is null?ArriveText(system,bodyAddress,poseSource):""):ArriveText(system,bodyAddress,poseSource)),
            ArrivalPoint=near is null?arrival:null,ArrivalFallback=near is null?arrivalFallback:null,
        };
        carrier.JumpPlanUnix=now;
        if(fromEstimated||toEstimated)
        {
            var estimated=toEstimated?system:carrier.SystemAddress;
            var (_,_,_,bound,mass)=NpcCarrierRouteBuilder.BoxelCentre(estimated);
            OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.blind.estimate",
                "A carrier jump is measured with coordinates estimated from the system address (boxel centre).",
                new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["system"]=Number(estimated),
                    ["end"]=toEstimated?(fromEstimated?"both":"destination"):"origin",["massCode"]=((char)('a'+mass)).ToString(),
                    ["errorLy"]=bound.ToString("0.#",CultureInfo.InvariantCulture),["distance"]=distance.ToString("0.###",CultureInfo.InvariantCulture),["pose"]=poseSource});
        }
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.jump.scheduled","Owned fleet carrier jump scheduled.",
            new Dictionary<string,string?>{["from"]=Number(carrier.SystemAddress),["to"]=Number(system),["bodyAddr"]=Number(bodyAddress),["distance"]=distance.ToString("0.###",CultureInfo.InvariantCulture),
                ["fuel"]=Number(fuel),["departure"]=Number(departure),["jumpDelay"]=query.GetValueOrDefault("jumpDelay"),["inSystem"]=inSystem?"true":"false",
                ["arrival"]=arrival?.Id,["arrivalFallback"]=arrivalFallback,["hidden"]=hidden&&inSystem&&here is not null?"true":null,
                ["ownerAboard"]=DockedAtCarrier(account,carrier)?"true":"false",["pose"]=poseSource,
                ["distanceRatio"]=ratio?.ToString("0.###",CultureInfo.InvariantCulture),
                ["position"]=string.Join(",",position.Select(v=>v.ToString("R",CultureInfo.InvariantCulture))),["route"]=route});
        return poseSource;
    }

    /// <summary>Tritium for a jump (public community formula, current constants): round(5 + distance x (used space + depot + 25,000 t) / 200,000).</summary>
    internal static int FuelCost(NativeOwnedCarrier carrier,double distance)=>FuelCost(UsedSpace(carrier),carrier.Fuel,carrier.IsSquadron,distance);
    /// <summary>The same formula for a carrier of <paramref name="usedSpace"/> t used space holding <paramref name="fuel"/> t of tritium (route plans).</summary>
    internal static int FuelCost(int usedSpace,int fuel,bool squadron,double distance)
        =>(int)Math.Round(5+distance*(usedSpace+fuel+(squadron?SquadronCarrierMass:CarrierMass))/200_000,MidpointRounding.AwayFromZero);
    /// <summary>The used space of the jump fuel formula (capacity minus free space: crew, warehouse).</summary>
    internal static int UsedSpace(NativeOwnedCarrier carrier)=>carrier.CargoCapacity-FreeSpace(carrier);
    /// <summary>"departs in 14:37 (12:31:00 UTC)" (owner request 2026-11-13: every reply says when the jump leaves), in the current text language
    /// (<see cref="TerminalLanguage.Tr(string,string)"/>); "departed N s ago" once it has left.</summary>
    internal static string Departs(long departure,long now)
    {
        var at=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(departure,0,253402300799)).UtcDateTime.ToString("HH:mm:ss",CultureInfo.InvariantCulture);
        var left=departure-now;
        return left>0?TerminalLanguage.Tr("вылет через {0} ({1} UTC)","departs in {0} ({1} UTC)",Countdown(left),at)
            :TerminalLanguage.Tr("вылет был {0} с назад ({1} UTC)","departed {0} s ago ({1} UTC)",-left,at);
    }
    /// <summary>A countdown as mm:ss (minutes not wrapped at 60).</summary>
    internal static string Countdown(long seconds)
    {
        seconds=Math.Max(0,seconds);
        return (seconds/60).ToString("00",CultureInfo.InvariantCulture)+":"+(seconds%60).ToString("00",CultureInfo.InvariantCulture);
    }
    /// <summary>The departure of a jump requested at <paramref name="requested"/>: on a whole minute 14-15 minutes ahead (<see cref="Schedule"/>).</summary>
    internal static long DepartureFor(long requested)=>(requested+PreparationSeconds+59)/60*60;

    /// <summary>
    /// Executes a scheduled jump whose departure + <see cref="JumpSeconds"/> has passed (inside the dispatch transaction; commits with the call):
    /// moves the carrier with its pose, deducts the tritium, starts the post-jump cooldown and marks both systems stale (one for an in-system jump:
    /// the commander's system then stays, only the docked places follow the new pose). Returns true when the carrier
    /// moved. Never throws: it runs at the top of every dispatch.
    /// <para>Ride-along (game behaviour, public sources: docked ships travel with their carrier and the docked commander arrives docked at it in the
    /// new system): every place keyed by the carrier market follows the carrier (<see cref="Carry"/>), and when the commander's current vessel is
    /// at the carrier market (docked, or on foot after leaving it there) the commander's current system moves too. POLICY: the commander moves
    /// with the carrier or not at all (a commander left in the old system docked at a market that is no longer there would be unrecoverable):
    /// a due jump that cannot carry the docked owner is cancelled (carrier.owner.jump.abandoned, reason), so the owner is never stranded.</para>
    /// <para>POLICY (owned-carrier taxi MOD, TAXI.md): Schedule refuses a jump the taxi state holds (<see cref="NativeTaxiServices.CarrierHold"/>:
    /// the commander set down on the carrier by taxi, away from their ship docked on it, or riding); as a backstop for a hold that arose after
    /// scheduling, from the processed edge (T-180) on such a jump is cancelled the same way before the carrier leaves, so no taxi passenger is left
    /// at a market that is gone.</para>
    /// </summary>
    /// <param name="horizon">The pre-pass's inactivity horizon (NativeCarrierManagement.Horizon, shared with the NPC trade and the upkeep) for
    /// the route catch-up; null: computed here.</param>
    internal bool Advance(AccountState account,long? horizon=null)
    {
        var moved=false;var now=clock();
        ordersHorizon=horizon;
        try
        {
            foreach(var carrier in account.NativeFleetCarrier?.Owned.ToArray()??[])
            {
                // POLICY (owner rule): the 30 % tritium top-up from the personal carrier's cargo hold (the route scope), before and after a jump.
                var personal=ReferenceEquals(carrier,account.NativeFleetCarrier?.Carrier);
                if(personal)AutofillTritium(carrier,now,"access");
                moved|=Advance(account,carrier,now,early:false);
                if(personal)AutofillTritium(carrier,now,"access");
                // POLICY mod (CARRIER-ROUTE.md): a running route requests its next hops up to now, each at its virtual time (never throws).
                if(carrier.Route is {} route)moved|=StepRoute(account,carrier,route,now,horizon);
                // POLICY mod (CARRIER-ORDERS.md): the deliveries up to now (the route steps them before every hop and jump; never throws).
                if(personal)StepOrders(account,carrier,now);
            }
        }
        finally{ordersHorizon=null;}
        return moved;
    }

    /// <param name="early">A ride-along completed when the client reports the arrival itself (<see cref="HandleHyperspace"/>): from the departure
    /// on, with the arrival at <paramref name="now"/>.</param>
    private bool Advance(AccountState account,NativeOwnedCarrier carrier,long now,bool early)
    {
        if(carrier.Jump is not {} jump)return false;
        if(jump.DepartureUnix-now<=LockdownLeadSeconds&&account.NativeSave is {} rider
            &&NativeTaxiServices.CarrierHold(rider,carrier.MarketId,DockedAtCarrier(account,carrier)) is {} hold)
        {
            // The deliveries see the jump window up to the cancel (CARRIER-ORDERS.md: orders step to every change of the jump).
            StepOrders(account,carrier,now);
            Abandon(account,carrier,jump,now,hold,"A taxi passenger is tied to the owned carrier's system; the jump is cancelled.");
            return false;
        }
        if(jump.Blind&&!BlindAboard&&jump.DepartureUnix-now<=LockdownLeadSeconds&&DockedAtCarrier(account,carrier))
        {
            StepOrders(account,carrier,now);
            Abandon(account,carrier,jump,now,"blind-aboard","The owned carrier's blind jump is due while its owner is docked aboard; the jump is cancelled ("+BlindAboardMessage+").");
            return false;
        }
        // A call jump's arrival pose: settled once from the commander's latest position at the pad lockdown, the last client-visible edge before the jump
        // (SettleCallPose); a hidden jump is never served, so it settles at completion from the freshest report.
        var call=jump.Summon||jump.Support||CallRouteFinal(carrier,jump);   // the final hop of a call route too (owner rule 2026-11-13)
        if(call&&jump.PosedUnix==0&&!jump.Hidden&&jump.DepartureUnix-now<=LockdownLeadSeconds&&now<jump.DepartureUnix)SettleCallPose(account,carrier,jump,now);
        var arrival=jump.DepartureUnix+JumpSeconds;
        if(now<(early?jump.DepartureUnix:arrival))return false;
        arrival=Math.Min(arrival,now);
        // POLICY mod (CARRIER-ORDERS.md): the deliveries run at the old position up to the jump window (pad lockdown) and wait through it; after
        // the move they resume toward the new position. Never throws.
        StepOrders(account,carrier,arrival);
        var aboard=DockedAtCarrier(account,carrier);
        if(jump.Hidden&&aboard)
        {
            // POLICY: a hidden call jump was never served, so a commander who docked meanwhile would be moved under a client that knows nothing of it: cancelled
            // as by the owner (cancel cooldown), said in the arrival mail's place.
            StepOrders(account,carrier,now);
            Abandon(account,carrier,jump,now,"hidden-aboard","The owned carrier's hidden call jump is due while its owner is docked aboard; the jump is cancelled.");
            using(TerminalLanguage.Scope(NativeGameLanguage.Of(account)))
                NativeChatCommands.ServerMail(account,TerminalLanguage.Tr("Вызов носителя","Carrier call"),
                    TerminalLanguage.Tr("Носитель остался на месте: когда пришло время переместиться, вы были в доке на его борту. Вызовите его снова после взлёта.",
                        "The carrier stayed where it was: you were docked aboard when it was due to move. Call it again after undocking."),now);
            return false;
        }
        // Not settled at the lockdown (a hidden jump, or no request inside the lockdown window): settled now, before anything keyed by the carrier market
        // follows the jump's pose.
        if(call&&jump.PosedUnix==0)SettleCallPose(account,carrier,jump,now);
        NativeCommanderSave? carried=null;string? problem=null;
        if(account.NativeSave is {} save&&(aboard||Keyed(save,carrier.MarketId)))
        {
            try{carried=Carry(account,save,carrier.Id,carrier.MarketId,jump,aboard,out problem);}
            catch(Exception error)when(error is not OutOfMemoryException){problem="error:"+error.GetType().Name;}
            // EDO_CARRIER_BLIND_ABOARD: the owner rides a blind jump; his position before the move is kept for /carrier rescue.
            if(carried is not null&&aboard&&jump.Blind)RecordBlindRescue(account,carrier,jump,save,arrival,now);
            if(carried is null&&aboard)
            {
                // POLICY: never strand the docked owner behind a jump that cannot finish (cancel answers 400 once departed, a new destination 418
                // while jumping): the jump is cancelled as by the owner (cancel cooldown) and the cancel is pushed (state "cancelled" reaches the
                // client record, which keeps the carrier visible). Nothing else changes.
                StepOrders(account,carrier,now);
                Abandon(account,carrier,jump,now,problem,"The owned carrier's jump is due but its docked owner cannot be moved with it; the jump is cancelled.");
                return false;
            }
            // Stored vessels only (the commander elsewhere): the carrier never waits for them; a refused move is logged and they stay as stored.
            if(carried is null)OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.jump.stored.failed",
                "Vessels stored on the owned carrier could not be moved with it.",new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["reason"]=problem});
        }
        var from=carrier.SystemAddress;
        carrier.SystemAddress=jump.SystemAddress;carrier.BodyAddress=jump.BodyAddress;carrier.Coords=jump.Coords;carrier.CoordsEstimated=jump.CoordsEstimated&&jump.Coords is not null;
        carrier.BlindPose=jump.Blind;RefineCoords(carrier);carrier.Position=jump.Position;
        carrier.Rotation=jump.Rotation;carrier.DistanceFromStar=jump.DistanceFromStar;carrier.Instance=jump.Instance;
        carrier.ArrivalUnix=arrival;carrier.Fuel=Math.Max(0,carrier.Fuel-jump.Fuel);carrier.CooldownUntil=arrival+PostJumpCooldown;carrier.Jumps++;
        carrier.Summoned=jump.Summon||jump.PoseCode is "commander" or ColonyHubKind;
        carrier.SupportArrival=jump.Support&&carrier.Summoned&&jump.PoseCode!=ColonyHubKind;
        carrier.Jump=null;carrier.ModifiedUnix=Math.Max(now,carrier.ModifiedUnix+1);
        if(carried is not null){account.NativeSave=carried;account.Commander.Revision=checked(account.Commander.Revision+1);}
        // The rescue point is the system before the first blind ride-along: any other completed jump of that carrier ends it.
        if(account.NativeFleetCarrier.BlindRescue is {} rescue&&rescue.CarrierId==carrier.Id&&!(jump.Blind&&aboard&&carried is not null))
            ClearBlindRescue(account,"jump-completed");
        // The rebuy berth (NativeCombatServices.LastDock, offered first on death) is a place keyed by the carrier market too: it follows the carrier
        // whether or not anything else moved (an owner who docked there earlier and flew on keeps it), else a respawn would dock at a market that
        // is no longer in that system.
        if(account.NativeCombat.LastDock is {} dock&&dock.MarketId==carrier.MarketId)dock.Location=Frame(jump);
        stale(from);if(from!=carrier.SystemAddress)stale(carrier.SystemAddress);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.jump.completed","Owned fleet carrier jumped.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["from"]=Number(from),["to"]=Number(carrier.SystemAddress),["bodyAddr"]=Number(carrier.BodyAddress),
                ["fuel"]=Number(carrier.Fuel),["arrival"]=Number(arrival),["early"]=early?"true":"false",["ownerAboard"]=aboard&&carried is not null?"true":"false",
                ["vesselsCarried"]=carried is null?"0":Number(carried.Snapshot.Vessels.Count(ship=>ship.MarketLocation?.MarketId==carrier.MarketId)),
                ["call"]=call?(jump.Support?"support":"summon"):null,["pose"]=jump.PoseCode,["hidden"]=jump.Hidden?"true":null});
        // A hidden call jump: the client was told nothing, so its starsystem document is refreshed (integer systemDataChanged after the commit), besides the
        // arrival pushes the new instance gets (NativeCarrierPushPublisher "arrival").
        if(jump.Hidden&&account.NativeSave?.Profile.CurrentSystem==carrier.SystemAddress)
        {
            try{Refresh?.Invoke(account,carrier.SystemAddress);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.call.refresh.failed","The starsystem refresh after a hidden call jump could not be staged.",exception:error);}
        }
        if(call)CallArrivalMail(account,carrier,jump,now);
        return true;
    }

    /// <summary>Cancels <paramref name="jump"/> as the owner would (cancel cooldown); the cancel reaches the client as state "cancelled" (push, info).</summary>
    /// <remarks>A route hop's jump abandoned this way pauses the route (hop_refused, the reason kept), so the catch-up does not request it again.</remarks>
    private static void Abandon(AccountState account,NativeOwnedCarrier carrier,NativeCarrierJump jump,long now,string? reason,string message)
    {
        var routed=carrier.Route is {Status:"running"} route&&route.HopDepartureUnix==jump.DepartureUnix;
        CancelJump(carrier,now);   // a jump plan does not move the version (Handle)
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.jump.abandoned",message,
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["to"]=Number(jump.SystemAddress),["reason"]=reason});
        if(routed)PauseRoute(account,carrier.Route!,"hop_refused","abandoned:"+(reason??"unknown"),now);
    }

    /// <summary>The cancel of a scheduled jump (destination/cancel, an abandoned jump, a route pause): no jump, the cancel cooldown, a new plan time.</summary>
    private static void CancelJump(NativeOwnedCarrier carrier,long now)
    {
        carrier.Jump=null;carrier.CooldownUntil=now+CancelCooldown;carrier.JumpPlanUnix=now;
    }

    /// <summary>In-memory backoff of <see cref="Reanchor"/> (Unix time of the next attempt; dispatch is serialized by OfflineGameData).</summary>
    private readonly Dictionary<ulong,long> nextReanchor=new();
    internal const long ReanchorRetrySeconds=60;

    /// <summary>
    /// Moves an owned carrier whose stored pose the client does not keep, with everything keyed by its market, as a jump would (<see cref="Carry"/>
    /// within the carrier's own system: vessel Location/LastLocation at the carrier, the commander's frame when aboard; the rebuy berth; validated;
    /// revision +1). Two cases:
    /// <list type="bullet">
    /// <item>source "nav-beacon": a carrier that jumped onto the stale body-0 pose (body address 0 after a jump scheduled before the anchor rules;
    /// live v29 Iota Centauri) goes to the nav beacon anchor of its system (<see cref="NativeCarrierVendor.BeaconPose"/>). In the purchase system the
    /// vendor station body stays the target (NativeCarrierVendor.Replace), so only a carrier whose vendor station is not in its system moves.</item>
    /// <item>reason "radius-floor": a carrier parked at a body (not the main star) whose sidecar radius r puts it closer than
    /// <see cref="NativeCarrierVendor.RadiusFloor"/> - 1 m (a pose made under the former 1.3 r floor; live v36 the client did not keep such a
    /// carrier). Away from its vendor system it goes to the nav beacon anchor (source nav-beacon, the frame proven stable live; see Pose);
    /// otherwise, or without a beacon, it is pushed out radially to the floor (+1 m), same body, direction, rotation and distance from the star
    /// (source radius-floor). Its arrival time is kept (a re-placement, not an arrival). Only sidecar radii count: they do not change during a
    /// session, so this fires for an old pose at the first dispatch of a session, never because a mid-session scan supplied a radius. Never while
    /// a jump is scheduled: that jump sets a new pose, and moving a carrier during its departure sequence would contradict the served departure.</item>
    /// </list>
    /// No anchor, or a save that cannot follow: nothing changes (retried after <see cref="ReanchorRetrySeconds"/>). Returns true when the carrier
    /// moved. Never throws (runs at the top of every dispatch; normally the first dispatch of a session, before the client reads the system).
    /// </summary>
    internal bool Reanchor(AccountState account)
    {
        var moved=false;
        foreach(var carrier in account.NativeFleetCarrier?.Owned.ToArray()??[]){RefineCoords(carrier);moved|=Reanchor(account,carrier);}
        return moved;
    }

    private bool Reanchor(AccountState account,NativeOwnedCarrier carrier)
    {
        var stale0=carrier is {BodyAddress:0,Jumps:>0};
        var index=(uint)(carrier.BodyAddress>>55);
        // Never while a jump is scheduled (the jump sets a new pose). Body 0 frames are checked for the star stand-off only.
        if(!stale0&&carrier.Jump is not null)return false;
        var now=clock();
        if(nextReanchor.TryGetValue(carrier.Id,out var next)&&now<next)return false;
        nextReanchor[carrier.Id]=now+ReanchorRetrySeconds;
        try
        {
            SystemBodySites? sites=null;
            try{sites=bodies(carrier.SystemAddress);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            NativeCarrierJump place;string source,message;double? distance;var arrival=now;
            if(stale0)
            {
                if(pack()?.GetMarket(carrier.SystemAddress,carrier.BoughtAtMarket) is not null)return false;
                if(Beacon(carrier.Id,carrier.SystemAddress,sites,Present(carrier.SystemAddress,carrier.Id)) is not {} anchor)return false;
                place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=anchor.Body,Position=anchor.Position,Rotation=anchor.Rotation};
                (source,message,distance)=("nav-beacon","Owned fleet carrier moved from the body-0 rule to its system's nav beacon anchor.",null);
            }
            else if(carrier.BlindPose&&ChartedPose(carrier,sites) is {} charted)
            {
                // A blind-jump pose (no anchor was known at the jump): the system's first charted anchor (e.g. after the commander's scans) replaces it.
                place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=charted.Body,Position=charted.Position,Rotation=charted.Rotation};
                (source,message,distance)=(charted.Source,"Owned fleet carrier moved from its blind-jump pose to a charted anchor of its system.",charted.Distance);
                arrival=carrier.ArrivalUnix;
            }
            else if(!carrier.Summoned&&carrier.Position is {Length:3} at&&at.All(double.IsFinite)&&Check(carrier.SystemAddress,carrier.BodyAddress,sites) is {} check
                &&!check.Valid(at)&&(check.Star||Beacon(carrier.Id,carrier.SystemAddress,sites,Present(carrier.SystemAddress,carrier.Id)) is not null))
            {
                // POLICY (maintainer, 2026-11-02, live v47 Wolf 397: the commander overheated next to a carrier parked 1.47 star radii from the star's
                // centre, the former beacon pose): a stored pose inside its star's stand-off moves to the beacon parking ring (centred outside the
                // stand-off), else straight out along the star-to-carrier line to the stand-off.
                if(Beacon(carrier.Id,carrier.SystemAddress,sites,Present(carrier.SystemAddress,carrier.Id)) is {} anchor)
                {
                    place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=anchor.Body,Position=anchor.Position,Rotation=anchor.Rotation};
                    (source,message,distance)=("star-standoff","Owned fleet carrier moved out of its star's stand-off to the nav beacon parking ring.",null);
                }
                else if(Settle(carrier.SystemAddress,(carrier.BodyAddress,at,carrier.Rotation),sites) is {} settled)
                {
                    place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=settled.Body,Position=settled.Position,Rotation=settled.Rotation};
                    (source,message,distance)=("star-standoff","Owned fleet carrier moved straight out of its star's stand-off.",carrier.DistanceFromStar);
                }
                else return false;
                if(place.BodyAddress==carrier.BodyAddress&&place.Position.SequenceEqual(at))return false;   // nothing better (logged by Settle)
                arrival=carrier.ArrivalUnix;
            }
            else
            {
                if(index==0||index==sites?.MainStar||!KnownRadii(sites).TryGetValue(index,out var body)||carrier.Position is not {Length:3} p||!p.All(double.IsFinite))return false;
                var floor=carrier.SupportArrival?SupportBodyFloor(body.Radius):NativeCarrierVendor.RadiusFloor(body.Radius);
                var magnitude=Math.Sqrt(p.Sum(v=>v*v));
                // A pose made at the floor is rounded per component to 0.1 m and may sit up to 0.09 m below it: not a pose to move.
                if(magnitude>=floor-1||magnitude<1)return false;
                if(pack()?.GetMarket(carrier.SystemAddress,carrier.BoughtAtMarket) is null
                    &&Beacon(carrier.Id,carrier.SystemAddress,sites,Present(carrier.SystemAddress,carrier.Id)) is {} anchor&&anchor.Body!=carrier.BodyAddress)
                {
                    place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=anchor.Body,Position=anchor.Position,Rotation=anchor.Rotation};
                    (source,message,distance)=("nav-beacon","Owned fleet carrier moved from inside its body's radius floor to its system's nav beacon anchor.",null);
                }
                else
                {
                    var scale=(floor+1)/magnitude;
                    place=new NativeCarrierJump{SystemAddress=carrier.SystemAddress,BodyAddress=carrier.BodyAddress,Position=p.Select(v=>Math.Round(v*scale,1)).ToArray(),
                        Rotation=carrier.Rotation};
                    (source,message,distance)=("radius-floor","Owned fleet carrier moved out to the radius floor of its body.",carrier.DistanceFromStar);
                }
                arrival=carrier.ArrivalUnix;
            }
            // A commander whose ship waits on the carrier while a taxi took him elsewhere stays there.
            var aboard=DockedAtCarrier(account,carrier)&&WithShip(account.NativeSave!,carrier.SystemAddress,carrier.MarketId);
            NativeCommanderSave? carried=null;string? problem=null;
            if(account.NativeSave is {} save&&(aboard||Keyed(save,carrier.MarketId)))
            {
                // The places move with the carrier or the carrier stays (a docked frame left at the old pose would contradict the carrier's).
                carried=Carry(account,save,carrier.Id,carrier.MarketId,place,aboard,out problem);
                if(carried is null)
                {
                    OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owned.reanchor.refused",
                        "The owned carrier's save places could not follow the new anchor; the carrier stays.",new Dictionary<string,string?>{["reason"]=problem,["source"]=source});
                    return false;
                }
            }
            if(carried is not null){account.NativeSave=carried;account.Commander.Revision=checked(account.Commander.Revision+1);}
            Replace(account,carrier,place,distance,arrival,now,source,message,aboard);
            return true;
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException){return false;}
    }
    /// <summary>The carrier's own part of a re-placement: its pose and version, and the rebuy berth at its market (the save's places: <see cref="Carry"/>).</summary>
    private void Replace(AccountState account,NativeOwnedCarrier carrier,NativeCarrierJump place,double? distance,long arrival,long now,string source,string message,bool aboard)
    {
        var (oldPosition,oldBody)=(carrier.Position,carrier.BodyAddress);
        carrier.BodyAddress=place.BodyAddress;carrier.Position=place.Position;carrier.Rotation=place.Rotation;carrier.DistanceFromStar=distance;
        carrier.ArrivalUnix=arrival;carrier.ModifiedUnix=Math.Max(now,carrier.ModifiedUnix+1);carrier.Summoned=false;carrier.SupportArrival=false;carrier.BlindPose=source==BlindSource;
        if(account.NativeCombat.LastDock is {} dock&&dock.MarketId==carrier.MarketId)dock.Location=Frame(place);
        stale(carrier.SystemAddress);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owned.replaced",message,
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["system"]=Number(carrier.SystemAddress),["bodyAddr"]=Number(carrier.BodyAddress),
                ["position"]=string.Join(",",carrier.Position.Select(v=>v.ToString("R",CultureInfo.InvariantCulture))),["oldBodyAddr"]=Number(oldBody),
                ["oldPosition"]=string.Join(",",oldPosition.Select(v=>v.ToString("R",CultureInfo.InvariantCulture))),["source"]=source,
                ["ownerAboard"]=aboard?"true":"false"});
    }

    /// <summary>
    /// The served key of <paramref name="system"/> changed at a login (OfflineGameData.MoveToServedKeys): a pose at a body names the tree of the old
    /// key, so every owned carrier parked there moves to a charted anchor of the system (<see cref="ChartedPose"/>), with every place keyed by its
    /// market (<see cref="Carry"/>). A pose in the system frame, or already at the anchor's body, stays. Without an anchor a carrier with nobody aboard
    /// takes the blind pose until the system is charted. An empty carrier never holds up the commander's key: with a jump scheduled (which sets a new pose),
    /// or when the places keyed by it cannot follow, it stays. Throws, with no carrier changed, when the commander or his ship is on a carrier that is about
    /// to jump, has no charted anchor, or cannot take them along: the caller then keeps the old key and the save as it was.
    /// </summary>
    internal void LeaveOldTree(AccountState account,ulong system)
    {
        var moves=new List<(NativeOwnedCarrier Carrier,NativeCarrierJump Place,double? Distance,string Source,bool Aboard)>();
        var save=account.NativeSave;
        foreach(var carrier in account.NativeFleetCarrier?.Owned.ToArray()??[])
        {
            if(carrier.SystemAddress!=system||carrier.BodyAddress>>55==0)continue;
            SystemBodySites? sites=null;
            try{sites=bodies(system);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            // The other owned carrier still has its old pose, so the places chosen in this loop count as occupied.
            var pose=ChartedPose(carrier,sites,moves.Select(move=>(move.Place.BodyAddress,move.Place.Position)));
            if(pose?.Body==carrier.BodyAddress)continue;
            var aboard=DockedAtCarrier(account,carrier)||save?.OnFoot?.MarketId==carrier.MarketId;
            if(carrier.Jump is not null)
            {
                if(aboard)throw new InvalidOperationException("The owned carrier is about to jump.");
                continue;
            }
            var (body,position,rotation,distance,source)=pose??(aboard?throw new InvalidOperationException("No charted place for the owned carrier."):BlindPose(carrier.Id,system));
            var place=new NativeCarrierJump{SystemAddress=system,BodyAddress=body,Position=position,Rotation=rotation};
            if(save is not null&&(aboard||Keyed(save,carrier.MarketId)))
            {
                var carried=Carry(account,save,carrier.Id,carrier.MarketId,place,DockedAtCarrier(account,carrier)&&WithShip(save,system,carrier.MarketId),out var problem);
                if(carried is null&&aboard)throw new InvalidOperationException("The save cannot follow the owned carrier: "+problem);
                if(carried is null)continue;
                save=carried;
            }
            moves.Add((carrier,place,distance,source,aboard));
        }
        if(moves.Count==0)return;
        if(save!=account.NativeSave){account.NativeSave=save;account.Commander.Revision=checked(account.Commander.Revision+1);}
        var now=clock();
        foreach(var (carrier,place,distance,source,aboard) in moves)
            Replace(account,carrier,place,distance,carrier.ArrivalUnix,now,source,"Owned fleet carrier moved off the body tree of its system's old key.",aboard);
    }

    // ---- "summon my carrier" (POLICY: our mod, the /carrier come chat command; NativeChatCommands, CHAT-COMMANDS.md) ----

    /// <summary>Diagnostic route of the summon refusals (carrier.owner.refused route); never a client path.</summary>
    internal const string SummonRoute="chat/carrier-come";
    /// <summary>
    /// What <see cref="Summon"/> and <see cref="Support"/> did. Kind: "scheduled" (a normal jump to the commander, from another system or within the carrier's own;
    /// Pose its pose source), "en-route" (a call jump there was already scheduled: nothing changed), "in-place" (already at the point a call would choose: nothing
    /// changed, nothing charged), "aboard" (the commander is docked at the carrier: nothing to do), "refused" (Reason says why; nothing changed). Fuel: the tritium
    /// the jump costs. Owner report 2026-11-13: the former instant move within the system ("relocated") did not show in the game, so no call moves the carrier at
    /// once any more; every call is a jump with the panel's countdown.
    /// </summary>
    /// <para>Code: the machine reason of a refusal (the carrier.owner.refused reason, e.g. "cooldown", "fuel", "not-flying"; "off", "no-carrier",
    /// "no-commander" for the checks before any rule), null otherwise. The terminal maps it to its own texts (TerminalApiCarrierCall.cs).</para>
    /// <para>Owner rules 2026-11-13 (NativeCarrierManagement.CallRules.cs): Kind "route" (the commander is more than 500 ly away: a route was plotted and started;
    /// Route its numbers), "en-route" with Route (a call route to that system is under way). A "fuel" refusal carries Needed and Available (depot + hold, t) and
    /// Hops (the route's jumps, 0 for one jump); a "no-route" or "route-loading" refusal carries Detail (the planner's failure code).</para>
    internal sealed record SummonOutcome(string Kind,string? Reason=null,string? Pose=null,int Fuel=0,string? Where=null,string? Code=null,
        int? Needed=null,int? Available=null,string? Detail=null,int Hops=0,CallRouteInfo? Route=null)
    {
        internal SupportDistance? Clearance{get;init;}
    }
    /// <summary>Diagnostic routes of the terminal's carrier calls (POST carrier/come, carrier/support): the same rules, another carrier.owner.refused route.</summary>
    internal const string TerminalSummonRoute="terminal/carrier-come",TerminalSupportRoute="terminal/carrier-support";

    /// <summary>
    /// POLICY (our mod): bring the owned carrier to the commander with the jump the owner would schedule with PUT fleetcarrier/destination (<see cref="Schedule"/>:
    /// every refusal rule, range, tritium, cooldown, taxi hold, servable destination; the normal 14-15 min preparation and departure states, so the jump
    /// sequence plays). Another system: <see cref="Call"/> with the summon pose. The commander's own system (owner rule 2026-11-13, formerly an instant move): the
    /// same jump within the system to a point next to the flying commander (<see cref="SummonPose"/>; a commander docked or on foot is refused
    /// <c>not-flying</c>); the departure is served like an in-system body jump, or kept on the server with <c>sameSystemJump</c> off
    /// (<see cref="NativeCarrierJump.Hidden"/>). Either way the arrival pose is settled again from the commander's latest position at the pad lockdown
    /// (<see cref="SettleCallPose"/>). Refusals are NativeDataExceptions raised before any change; they become a "refused" outcome. Runs inside the dispatch
    /// transaction (commits with the call).
    /// </summary>
    internal SummonOutcome Summon(AccountState account,string route=SummonRoute)
    {
        var now=clock();
        // POLICY: /carrier come summons the personal carrier (the squadron carrier is moved by its owner's jumps only).
        if(account.NativeFleetCarrier?.Carrier is not {} carrier)return new("refused","You do not own a fleet carrier.",Code:"no-carrier");
        if(account.NativeSave is not {} save)return new("refused","No local commander is loaded.",Code:"no-commander");
        var system=save.Profile.CurrentSystem;
        try
        {
            if(carrier.SystemAddress!=system)return Call(account,carrier,system,now,route,support:false);
            if(DockedAtCarrier(account,carrier))return new("aboard");
            if(EnRoute(carrier,system,here:true,support:false,0,now,route) is {} going)return going;
            // Owner request 2026-11-16: docked at the colonisation hub, the carrier comes next to the hub (its place is known server-side).
            var docked=DockedStructurePlace(account,carrier.Id,system);
            if(docked is null)NotFlying(save,route,"summon the carrier again");
            if((docked??SummonPose(account,carrier.Id,system)) is not {} called)
                throw Refuse(418,"Your current position cannot anchor the carrier (a surface frame?); fly into open space and retry.","no-anchor",route);
            // Already at that point (a repeat summon onto the same parking slot): nothing changes, nothing is charged.
            if(called.Pose.Body==carrier.BodyAddress&&carrier.Position is {Length:3}&&called.Pose.Position.SequenceEqual(carrier.Position))
                return new("in-place",Pose:called.Source,Where:called.Where);
            return Call(account,carrier,system,now,route,support:false,here:called);
        }
        catch(NativeDataException error){return new("refused",error.Message,Code:error.Reason);}
    }

    /// <summary>
    /// The call jump (<see cref="Summon"/>, <see cref="Support"/>) to <paramref name="system"/>: a call jump already scheduled there is reported ("en-route",
    /// <see cref="EnRoute"/>) and kept, so a repeated call never pushes the departure back; another jump is replaced unless the pads are locked; otherwise the jump
    /// the owner would schedule (<see cref="Schedule"/>) with the summon pose, or with <paramref name="here"/> within the carrier's own system, a support jump costing
    /// at least <paramref name="minimumFuel"/>. Refusals throw before any change.
    /// </summary>
    private SummonOutcome Call(AccountState account,NativeOwnedCarrier carrier,ulong system,long now,string route,bool support,int minimumFuel=0,SummonPlace? here=null)
    {
        // A call route to this system under way (owner rule 2026-11-13: over 500 ly a call is a route) is kept as a call jump there is.
        if(here is null&&RouteEnRoute(carrier,system,support,minimumFuel,now,route) is {} onRoute)return onRoute;
        if(EnRoute(carrier,system,here is not null,support,minimumFuel,now,route) is {} going)return going;
        if(carrier.Jump is {} pending&&pending.DepartureUnix-now<=LockdownLeadSeconds)
            throw Refuse(418,"The carrier's current jump can no longer be changed: the landing pads are locked.","lockdown",route);
        // Owner rules 2026-11-13 (NativeCarrierManagement.CallRules.cs): short of Tritium (depot + hold, the jump or the whole route) is refused with the numbers;
        // more than 500 ly away starts a route. The cargo-hold top-up runs first, as before every route hop, so the validator sees the depot the check used.
        var check=CheckCall(account,carrier,system,support);
        if(check.Code is not null)return CallBlocked(check,route);
        AutofillTritium(carrier,now,"call");
        if(check.Route)return CallRouteStart(account,carrier,check,now,route,support);
        if(minimumFuel>carrier.Fuel)throw Refuse(415,"The carrier has too little tritium for this jump.","fuel",route);
        var query=new Dictionary<string,string>{["fleetCarrierId"]=Number(carrier.Id),["systemAddr"]=Number(system)};
        var pose=Schedule(account,carrier,query,now,route,summon:true,here:here,hidden:here is not null&&!SupportSettings.SameSystemJump);
        var jump=carrier.Jump!;
        if(support){jump.Support=true;jump.Fuel=Math.Max(jump.Fuel,minimumFuel);}
        RouteInterrupted(account,carrier,now,"manual_jump");
        carrier.Theme=ServedTheme(carrier.Theme);   // a jump plan does not move the version (Handle)
        return new("scheduled",Pose:pose,Fuel:jump.Fuel,Where:jump.Arrive);
    }

    /// <summary>
    /// "en-route" when a jump to <paramref name="system"/> is already scheduled that a call keeps: from another system any jump there; within the carrier's own
    /// system (<paramref name="here"/>) only a call jump (<see cref="NativeCarrierJump.Summon"/> or <see cref="NativeCarrierJump.Support"/>), since a panel jump to a
    /// body of the system goes elsewhere. A support call marks a plain call jump as support and raises its tritium to the support price when the tank allows
    /// (before its pose is settled at the pad lockdown)
    /// (before its departure). Null: no such jump.
    /// </summary>
    private static SummonOutcome? EnRoute(NativeOwnedCarrier carrier,ulong system,bool here,bool support,int minimumFuel,long now,string route)
    {
        if(carrier.Jump is not {} pending||pending.SystemAddress!=system||here&&!pending.Summon&&!pending.Support)return null;
        // Not once its pose is settled (the pad lockdown, SettleCallPose): the support point could no longer be chosen, so it stays a plain jump ("too late").
        if(support&&!pending.Support&&now<pending.DepartureUnix&&pending.PosedUnix==0)
        {
            var raised=Math.Max(pending.Fuel,minimumFuel);
            if(raised>carrier.Fuel)throw Refuse(415,"The carrier has too little tritium for this jump.","fuel",route);
            pending.Support=true;pending.Fuel=raised;
        }
        return new("en-route",Fuel:pending.Fuel,Where:pending.Arrive);
    }

    /// <summary>A call within the carrier's own system needs the commander flying (current ship undocked, not on foot): the arrival point is next to the
    /// commander's flight frame (a docked or on-foot frame is a berth placeholder). Throws <c>not-flying</c>.</summary>
    private static void NotFlying(NativeCommanderSave save,string route,string again)
    {
        if(save.OnFoot is not null||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:null})
            throw Refuse(418,"Launch and fly (not docked, not on foot), then "+again+".","not-flying",route);
    }

    // ---- the call's arrival pose and arrival mail ----

    /// <summary>System names for the arrival mail (OfflineGameData: the pack, else the market data); null: the address.</summary>
    internal Func<ulong,string?>? SystemName{get;set;}
    /// <summary>
    /// Stages a starsystem refresh for a commander's system after the commit (OfflineGameData: NativeStarsystemCatalog.AnnounceChanged, systemDataChanged with an
    /// integer systemAddress, the form the client acts on). Used after a hidden call jump (<see cref="NativeCarrierJump.Hidden"/>), whose move the client was never
    /// told about. Null: nothing (tests, no push channel).
    /// </summary>
    internal Action<AccountState,ulong>? Refresh{get;set;}

    /// <summary>
    /// The arrival pose of a call jump (<see cref="NativeCarrierJump.Summon"/> or <see cref="NativeCarrierJump.Support"/>), settled once from the commander's
    /// latest position report (owner rule 2026-11-13: the position at the jump, not at the call). <see cref="Advance"/> runs it at the first pass inside the pad
    /// lockdown (T-180 s, before the processed push at T-138): the departure the client holds carries the destination pose from the first push on, so a pose
    /// changed after the client's last departure push would not be where the client draws the carrier; the changed pose is pushed again
    /// (NativeCarrierPushPublisher compares it). A jump without a pass in that window, and a hidden jump (never served), settle at completion.
    /// <para>Used when the commander flies in the destination system now (current ship undocked, not on foot, not aboard the carrier) with a report at most
    /// <see cref="CarrierSupportSettings.MaxPositionAgeSeconds"/> old: support <see cref="SupportPose"/> (5-7 km), a summon <see cref="SummonPose"/> (15-30 km).
    /// Otherwise the scheduled pose stays (next to where the commander called from, or the normal destination pose), with the reason in
    /// <see cref="NativeCarrierJump.PoseCode"/> for the arrival mail. Never throws: the jump never fails for this.</para>
    /// </summary>
    /// <para>Owner request 2026-11-16: docked at the colonisation hub (<see cref="DockedStructurePlace"/>; no flight or fresh report needed), or flying near it
    /// (inside <see cref="SummonPose"/> / <see cref="SupportPose"/>), the pose next to the hub instead (<see cref="NativeCarrierJump.PoseCode"/> colony-hub).</para>
    /// <returns>True when the pose next to the commander (or the hub the commander is at) was used.</returns>
    internal bool SettleCallPose(AccountState account,NativeOwnedCarrier carrier,NativeCarrierJump jump,long now)
    {
        string reason;
        var age=account.LastSavegameUploadUnix>0?Math.Max(0,now-account.LastSavegameUploadUnix):long.MaxValue;
        try
        {
            var save=account.NativeSave;
            if(DockedAtCarrier(account,carrier))reason="aboard";
            else if(save is null||save.Profile.CurrentSystem!=jump.SystemAddress)reason="not-in-system";
            else
            {
                // Owner request 2026-11-16: docked at the colonisation hub, next to the hub (its place is known server-side: no flight, no fresh report needed).
                var docked=DockedStructurePlace(account,carrier.Id,jump.SystemAddress);
                string code="no-anchor";
                SummonPlace? place=null;
                if(docked is not null)place=docked;
                else if(save.OnFoot is not null||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:null})code="not-flying";
                else if(age>SupportSettings.MaxPositionAgeSeconds)code="stale-position";
                else place=jump.Support?SupportPose(account,carrier.Id,jump.SystemAddress,age,out code,out _):SummonPose(account,carrier.Id,jump.SystemAddress);
                if(place is null)reason=code;
                else
                {
                    reason=place.Source==ColonyHubKind?ColonyHubKind:"commander";
                    if(place.Pose.Body!=jump.BodyAddress||!place.Pose.Position.SequenceEqual(jump.Position)||!place.Pose.Rotation.SequenceEqual(jump.Rotation))
                    {
                        jump.BodyAddress=place.Pose.Body;jump.Position=place.Pose.Position;jump.Rotation=place.Pose.Rotation;jump.DistanceFromStar=null;
                        // The served documents' lastChanged follows the plan time (NativeCarrierVendor.Site), so a client holding the earlier one re-reads it.
                        carrier.JumpPlanUnix=Math.Max(now,carrier.JumpPlanUnix);
                    }
                    jump.Arrive=place.Where;
                }
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException){reason="error";OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.owner.call.pose.failed",
            "The call jump's arrival pose could not be settled; the scheduled pose stays.",new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id)},error);}
        jump.PosedUnix=Math.Max(1,now);jump.PoseCode=reason;jump.PoseAge=age==long.MaxValue?0:age;
        var used=reason is "commander" or ColonyHubKind;
        OfflineDiagnostics.Current?.Write("info","business.carrier",used?"carrier.owner.call.posed":"carrier.owner.call.fallback",
            !used?"The call jump arrives at its scheduled pose.":reason==ColonyHubKind?"The call jump arrives next to the colonisation hub the commander is at."
                :"The call jump arrives next to the commander's latest reported position.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["system"]=Number(jump.SystemAddress),["bodyAddr"]=Number(jump.BodyAddress),
                ["position"]=string.Join(",",jump.Position.Select(v=>v.ToString("R",CultureInfo.InvariantCulture))),["reason"]=reason,
                ["age"]=age==long.MaxValue?null:Number(age),["support"]=jump.Support?"true":"false",["hidden"]=jump.Hidden?"true":"false",
                ["secondsToDeparture"]=Number(jump.DepartureUnix-now),["pose"]=reason==ColonyHubKind?ColonyHubKind:null});
        return used;
    }

    /// <summary>
    /// The arrival mail of a call jump (owner request 2026-11-13: say what happened), in the game's language (<see cref="NativeGameLanguage"/>; texts by
    /// <see cref="TerminalLanguage.Tr(string,string)"/>): where it arrived, how far from the commander's latest reported position when the commander is in that
    /// frame, else why the scheduled pose was used. Never throws (a mail the save cannot hold is logged by <see cref="NativeChatCommands.ServerMail"/>).
    /// </summary>
    private void CallArrivalMail(AccountState account,NativeOwnedCarrier carrier,NativeCarrierJump jump,long now)
    {
        try
        {
            using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
            var label=carrier.VanityName.Length>0?carrier.VanityName+" ("+carrier.Callsign+")":"Fleet Carrier "+carrier.Callsign;
            string? named=null;
            try{named=SystemName?.Invoke(carrier.SystemAddress);}
            catch(Exception error)when(error is not OutOfMemoryException){}
            var name=string.IsNullOrWhiteSpace(named)?TerminalLanguage.Tr("система {0}","system {0}",Number(carrier.SystemAddress)):named;
            var lines=new List<string>{TerminalLanguage.Tr("{0} прибыл в {1}.","{0} has arrived in {1}.",label,name)};
            var save=account.NativeSave;
            var age=account.LastSavegameUploadUnix>0?Math.Max(0,now-account.LastSavegameUploadUnix):-1;
            // A docked commander's frame is a berth placeholder: no distance from it (the hub pose says where it is instead).
            if(save is {OnFoot:null}&&save.Profile.CurrentSystem==carrier.SystemAddress&&!DockedAtCarrier(account,carrier)&&save.Snapshot.Location.Address==carrier.BodyAddress
                &&carrier.Position is {Length:3}&&age>=0
                &&(jump.PoseCode!=ColonyHubKind||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is {MarketLocation:null}))
            {
                var at=save.Snapshot.Location.Position;
                lines.Add(TerminalLanguage.Tr("Он в {0} км от вашей последней переданной позиции ({1} с назад).","It is {0} km from your last reported position ({1} s ago).",
                    Km1(Distance(carrier.Position,[at.X,at.Y,at.Z])),age));
            }
            lines.Add(jump.PoseCode switch
            {
                "commander"=>TerminalLanguage.Tr("Точку прибытия выбрали по вашей позиции за {0} с до вылета (отчёту было {1} с).",
                    "The arrival point was chosen from your position {0} s before departure (the report was {1} s old).",Math.Max(0,jump.DepartureUnix-jump.PosedUnix),jump.PoseAge),
                "stale-position"=>TerminalLanguage.Tr("Ваша позиция была старше {0} с, поэтому он прибыл к месту, выбранному при вызове.",
                    "Your position report was older than {0} s, so it arrived at the place chosen when you called.",SupportSettings.MaxPositionAgeSeconds),
                "not-in-system"=>TerminalLanguage.Tr("Вас не было в этой системе, поэтому он прибыл к месту, выбранному при вызове.",
                    "You were not in that system, so it arrived at the place chosen when you called."),
                "not-flying"=>TerminalLanguage.Tr("Вы не летели (в доке или пешком), поэтому он прибыл к месту, выбранному при вызове.",
                    "You were not flying (docked or on foot), so it arrived at the place chosen when you called."),
                "aboard"=>TerminalLanguage.Tr("Вы были на борту и прибыли вместе с ним.","You were aboard and arrived with it."),
                ColonyHubKind=>jump.Arrive==NextToColonyDepot
                    ?TerminalLanguage.Tr("Он встал рядом со строительной площадкой колонии ({0}-{1} км от неё), чтобы возить грузы было недалеко.",
                        "It arrived next to the colony construction site ({0}-{1} km from it), so hauling is short.",Km(HubOffsetMin),Km(HubOffsetMax))
                    :jump.Arrive==NextToColonyPort
                    ?TerminalLanguage.Tr("Он встал рядом с портом колонии ({0}-{1} км от него), чтобы возить грузы было недалеко.",
                        "It arrived next to the colony port ({0}-{1} km from it), so hauling is short.",Km(HubOffsetMin),Km(HubOffsetMax))
                    :TerminalLanguage.Tr("Он встал рядом с кораблём колонизации ({0}-{1} км от него), чтобы возить грузы было недалеко.",
                        "It arrived next to the colonisation ship ({0}-{1} km from it), so hauling is short.",Km(HubOffsetMin),Km(HubOffsetMax)),
                _=>TerminalLanguage.Tr("Рядом с вами не нашлось безопасной точки ({0}), поэтому он прибыл к месту, выбранному при вызове.",
                    "No safe point was found next to you ({0}), so it arrived at the place chosen when you called.",jump.PoseCode??"-"),
            });
            if(jump.Hidden)
                lines.Add(TerminalLanguage.Tr("Сцена прыжка не показывалась (online.carrierSupport.sameSystemJump выключен). Если носитель не виден на новом месте, выйдите из суперкруиза или перезайдите.",
                    "No jump sequence was shown (online.carrierSupport.sameSystemJump is off). If the carrier does not show at its new place, drop out of supercruise or relog."));
            NativeChatCommands.ServerMail(account,TerminalLanguage.Tr("Носитель прибыл","Carrier arrived"),string.Join("\n",lines),now);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.call.mail.failed","The call jump's arrival mail could not be written.",exception:error);}
    }

    /// <summary>
    /// A cull-safe pose in space at <paramref name="market"/> of <paramref name="system"/> (commander/resettoorbit at a station): the station's body
    /// from the sidecar with its radius (<see cref="NativeCarrierVendor.BodyPose"/>, hashed by the market id), else the system's nav beacon
    /// (<see cref="NativeCarrierVendor.BeaconPose"/>), else null. Never throws.
    /// </summary>
    internal (ulong Body,double[] Position,double[] Rotation)? SafePlace(ulong system,ulong market)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(sites?.StationBody(market) is {Radius:>0} station&&double.IsFinite(station.Radius!.Value))
            return Settle(system,NativeCarrierVendor.BodyPose(market,system,station.BodyId,station.Radius),sites)??Beacon(market,system,sites,Present(system));
        return Beacon(market,system,sites,Present(system));
    }

    /// <summary>The hyperspace resolver's verdict for <paramref name="system"/> (true without a resolver or for the current system).</summary>
    private bool Servable(AccountState account,ulong system)
    {
        if(resolveDestination is null||account.NativeSave?.Profile.CurrentSystem==system)return true;
        try{return resolveDestination(account,system,out _);}
        catch(NativeDataException){return false;}
    }

    /// <summary>True when a commander whose ship is docked at <paramref name="market"/> of <paramref name="system"/> is there himself: not in another system,
    /// and not on foot at another market (after a taxi ride).</summary>
    internal static bool WithShip(NativeCommanderSave save,ulong system,ulong market)
        =>save.Profile.CurrentSystem==system&&(save.OnFoot?.MarketId is not {} stands||stands==market);
    /// <summary>True when a vessel of the save is at, or last left from, the carrier market, or the commander stands there (after a taxi ride).</summary>
    private static bool Keyed(NativeCommanderSave save,ulong market)
        =>save.OnFoot?.MarketId==market||save.Snapshot.Vessels.Any(ship=>ship.MarketLocation?.MarketId==market||ship.LastMarketLocation?.MarketId==market);

    /// <summary>
    /// The UA frame of a place at the carrier after the jump. POLICY/INFERENCE: the carrier's destination body frame (bodyAddr, else the system
    /// address for body 0) at the carrier's pose, frame flag false (as the captured savegame frames, ",0"). EVIDENCE (official 045438, two uploads
    /// while docked at a visited carrier): a docked vessel's upload location is {market, departing, validLandingPads} with no "ua", so the client
    /// never reports a docked frame; it places the docked ship by the market, and the frame only has to name the right system for the save's
    /// invariants (current vessel and commander in the current system) and the shipyard's same-system rule (stored ship swap).
    /// </summary>
    private static NativeLocationStringValue Frame(NativeCarrierJump jump)
        =>new(jump.BodyAddress!=0?jump.BodyAddress:jump.SystemAddress,new(jump.Position[0],jump.Position[1],jump.Position[2]),
            new(jump.Rotation[0],jump.Rotation[1],jump.Rotation[2]),false);

    /// <summary>
    /// The save after the jump, or null with <paramref name="problem"/> (nothing changed). Invariant: every stored place keyed by the carrier market
    /// follows the carrier (vessel Location for MarketLocation = carrier, LastLocation for LastMarketLocation = carrier; markets unchanged). When
    /// <paramref name="aboard"/> the commander moves as well: current system and key (system^1, the pinned pair rule of commander/hyperspace),
    /// commander location, system metadata (the authored metadata the resolver restores, else none, as hyperspace). Idempotent: a commander already
    /// in the destination keeps the current system and metadata. Validated like a hyperspace commit before it is returned.
    /// </summary>
    /// <remarks>Shared by the owned carrier and the NPC shuttle carriers (NativeNpcCarriers.Advance: <paramref name="carrierId"/> and
    /// <paramref name="market"/> name the carrier whose market the places are keyed by).</remarks>
    internal NativeCommanderSave? Carry(AccountState account,NativeCommanderSave save,ulong carrierId,ulong market,NativeCarrierJump jump,bool aboard,out string? problem)
    {
        problem=null;
        var frame=Frame(jump);var system=jump.SystemAddress;
        var vessels=save.Snapshot.Vessels.Select(ship=>ship with
        {
            Location=ship.MarketLocation?.MarketId==market?frame:ship.Location,
            LastLocation=ship.LastMarketLocation?.MarketId==market?frame:ship.LastLocation
        }).ToArray();
        var candidate=save with{Snapshot=save.Snapshot with{Vessels=vessels}};
        if(aboard)
        {
            var key=NativeSystemKeys.For(system);
            // Pinned native pair check (NativeTravelServices.Hyperspace; NativeFullSavegameDocument.ValidateProfile).
            // Only for a move between systems: a commander already in the destination keeps the saved key below.
            if(save.Profile.CurrentSystem!=system&&(key==system||((key>>51)&0x1FF0UL)!=((key^system)&0x1FF0UL))){problem="system-key";return null;}
            var metadata=save.SystemMetadata;
            if(save.Profile.CurrentSystem!=system)
            {
                metadata=null;
                bool servable;
                try{servable=resolveDestination is null||resolveDestination(account,system,out metadata);}
                catch(NativeDataException){servable=false;}
                if(!servable){problem="destination-unservable";return null;}
            }
            candidate=candidate with
            {
                // A commander on foot at this carrier's market (NativeOnFoot.MarketId, e.g. after a taxi ride with the ship following it) keeps their
                // market frame at the carrier: the save check refuses an on-foot frame outside the current system, so a stale one would cancel the jump.
                OnFoot=save.OnFoot is {MarketId:{} foot,MarketFrame:not null} onFoot&&foot==market?onFoot with{MarketFrame=frame}:save.OnFoot,
                // A commander already in the destination (an in-system jump, a repeated completion) keeps the saved key (pinned pair, SystemKey).
                Profile=save.Profile.CurrentSystem==system?save.Profile:save.Profile with{CurrentSystem=system,CurrentSystemKey=key.ToString(CultureInfo.InvariantCulture)},
                Snapshot=candidate.Snapshot with{Location=frame},
                SystemMetadata=metadata?.Address==system?metadata:null
            };
        }
        else if(save.Profile.CurrentSystem==system&&save.OnFoot is {MarketId:{} stands,MarketFrame:not null} passenger&&stands==market)
            // On the carrier after a taxi ride, his ship elsewhere in the system: a move within the system takes him along.
            candidate=candidate with{OnFoot=passenger with{MarketFrame=frame},Snapshot=candidate.Snapshot with{Location=frame}};
        if(account.Commander.Revision==long.MaxValue){problem="revision";return null;}
        try{candidate.ValidateCurrent(new AccountState{NativeUserId=account.NativeUserId,NativeSave=candidate,Commander=account.Commander});}
        catch(Exception error)when(error is ArgumentException or InvalidOperationException or OverflowException or NativeDataException){problem="inconsistent:"+error.GetType().Name;return null;}
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.jump.ride-along",
            aboard?"The docked commander travels with the carrier.":"Vessels stored on the owned carrier travel with it.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrierId),["from"]=Number(save.Profile.CurrentSystem),["to"]=Number(system),["aboard"]=aboard?"true":"false",
                ["onFoot"]=save.OnFoot is null?"false":"true",["frame"]=Number(frame.Address),
                ["vessels"]=Number(vessels.Count(ship=>ship.MarketLocation?.MarketId==market)),["metadata"]=candidate.SystemMetadata is null?"none":"restored"});
        return candidate;
    }

    /// <summary>
    /// PUT commander/hyperspace while the commander's current vessel is at the owned carrier (INFERENCE guard; whether a carrier jump makes the
    /// client send it is UNKNOWN: the arrival handler 1BFD220 sends commander/hyperspace (builder 342F900) or taxi/hyperspace (345C510) only on
    /// conditions not traced to the carrier case). Without this guard the travel route would clear the docked market (MarketLocation null) and the
    /// next docked upload would be refused 409 (no docking authority). So: a request naming the jump's destination from the departure on completes
    /// the ride-along now (arrival = now); a request naming the system the commander already rode into answers the same reply without change;
    /// anything else is left to the travel route (null). Logged as carrier.owner.jump.hyperspace so a live run shows whether it happens.
    /// </summary>
    internal NativeDataReply? HandleHyperspace(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query)
    {
        if(path!="/2.0/elite/commander/hyperspace"||method!="PUT"||Aboard(account) is not {} carrier)return null;
        if(!ulong.TryParse(query.GetValueOrDefault("systemAddr"),NumberStyles.None,CultureInfo.InvariantCulture,out var system)||system is 0 or >NativeOwnedCarrier.SystemMask)return null;
        NativeProfileData.OwnCommander(account,query);
        if(RideAlong(account,carrier,system,clock()) is not {} outcome)return null;
        OfflineDiagnostics.Current?.Write(outcome=="refused"?"warning":"info","business.carrier","carrier.owner.jump.hyperspace",
            "commander/hyperspace received while the commander is aboard the owned carrier.",
            new Dictionary<string,string?>{["system"]=Number(system),["outcome"]=outcome,["fuelLvl"]=query.GetValueOrDefault("fuelLvl"),["fuelUsed"]=query.GetValueOrDefault("fuelUsed")});
        // A refused ride-along changes nothing (the docked state must not be lost to the travel route's undock).
        if(outcome=="refused")throw new NativeDataException(409,"The carrier jump could not carry the commander.");
        return NativeTravelServices.Reply(system,account.NativeSave!.Profile.CurrentSystemKey);
    }

    /// <summary>
    /// The early ride-along of the owner aboard (the caller checked <see cref="DockedAtCarrier"/>) toward <paramref name="system"/>: "completed"
    /// when a jump to it has passed its departure and now carried the commander (<see cref="Advance"/> early, arrival = now), "refused" when that
    /// jump could not carry them (Advance cancels it), "arrived" when the carrier and the commander are already there, else null (not this jump).
    /// </summary>
    private string? RideAlong(AccountState account,NativeOwnedCarrier carrier,ulong system,long now)
    {
        if(carrier.Jump is {} jump&&jump.SystemAddress==system&&now>=jump.DepartureUnix)
            return Advance(account,carrier,now,early:true)&&account.NativeSave?.Profile.CurrentSystem==system?"completed":"refused";
        return carrier.Jump is null&&carrier.SystemAddress==system&&account.NativeSave?.Profile.CurrentSystem==system?"arrived":null;
    }

    // 337574 Ogmar, 2026-12-16: an owner who respawned aboard after calling support loaded the
    // same system at T+12 without a hyperspace PUT or a cross-system transit. The old instance
    // stayed in the first location document until the next dispatch after T+72.
    internal void EnterSupportLocation(AccountState account,ulong system)
    {
        if(!NativeContentBuild.LawAndDisorder(account)||account.NativeSave?.Profile.CurrentSystem!=system
            ||Aboard(account) is not {Jump:{Support:true,Hidden:false} jump} carrier
            ||carrier.SystemAddress!=system||jump.SystemAddress!=system)return;
        var now=clock();
        if(now<jump.DepartureUnix||now>=jump.DepartureUnix+JumpSeconds)return;
        // SettleCallPose retains the originally requested position for an owner already on board.
        RideAlong(account,carrier,system,now);
    }

    /// <summary>
    /// A replication request (RPC17 instance definitions, RPC2 island) naming <paramref name="system"/> while the session's selected system is
    /// another one (OfflineWorldAuthority transit, inside a bounded store transaction on the UDP path): returns the commander's system when the
    /// owner aboard (docked, or on foot after leaving the ship there) is riding along into it, else null (the request stays refused).
    /// <para>EVIDENCE (live v34, owner on foot aboard, 8.7 ly jump): every interior phase played and the client entered the hyperspace tunnel; from
    /// T+26 s it sent RPC17 (letter 23, 144 bits) for the destination about every 1-3 s, each refused as outside the selected (origin) system, so
    /// its reliable group never passed (replication.rejected, then receive-window-required) until the session reset at T+56 s and the client fell
    /// to the main menu. It sent no commander/hyperspace, and the HTTP calls in that window came before departure + <see cref="JumpSeconds"/>,
    /// so the lazy completion never ran. EVIDENCE (official captures, as recorded in CARRIER-VENDOR.md): a departure's planned.arrival.timestamp
    /// equals its departure time, so the official carrier is in the destination from T; the arrival "success" follows at about T+45
    /// (<see cref="ArrivalSuccessLagSeconds"/>); carrier-jump-arming-334925.md 8: phase 5 "entering hyperspace portal" starts at T-0 aboard.</para>
    /// <para>INFERENCE: the client treats the commander as in the destination from the tunnel on and needs that system's instance definitions and
    /// island before it can arrive, so the server must have moved them by the first such request.</para>
    /// <para>POLICY: the first request naming the jump destination from the departure on completes the ride-along now (the same early path as
    /// <see cref="HandleHyperspace"/> and <see cref="OpenLoadWindow"/>: arrival = now, the commander docked at the carrier in the new system); a
    /// later one finds it "arrived" (re-selects a selection an HTTP call overwrote meanwhile). Before the departure, for any other system, without
    /// a jump or with the owner not aboard nothing changes (null). The store change commits on its own, even if the replication group is later
    /// rolled back for another call (the ride-along was due; a retransmission finds it "arrived"). Stale documents and the owned-carrier pushes
    /// follow at the next data call, as for every lazy jump (OfflineGameData.ObserveOwnedCarrier): the "arrival" push then lands in the new
    /// system, possibly before the official T+45 success (UNKNOWN whether the client minds).</para>
    /// </summary>
    internal ulong? Transit(AccountState account,ulong system)
    {
        if(Aboard(account) is not {} carrier)return null;
        var departure=carrier.Jump?.DepartureUnix;
        if(RideAlong(account,carrier,system,clock()) is not {} outcome)return null;
        OfflineDiagnostics.Current?.Write(outcome=="refused"?"warning":"info","business.carrier","carrier.owner.jump.transit",
            "A replication request named the owned carrier's jump destination while the owner is aboard.",
            new Dictionary<string,string?>{["system"]=Number(system),["outcome"]=outcome,["departureUnix"]=departure is {} at?Number(at):null});
        return outcome=="refused"?null:system;
    }

    /// <summary>
    /// GET bodysite/state for the owned carrier's current instance. EVIDENCE (reply reader 237F620, 2xx only): root bodySiteId (u64) selects the
    /// carrier, instance.arrival.instance_id its record; instance.arrival.state and the optional instance.departure.state replace the record's
    /// states (346CBE0 names) and notify the in-world listeners; no timestamp is read. So: arrival "success" (the carrier is parked, as every
    /// fleetcarrier/system arrival) and the departure's time-staged state. POLICY: with no jump scheduled the departure is "cancelled" (2), which
    /// stops a cancelled jump's record from polling (346CA50 treats 0/2/6 as inactive); any other carrier or instance is 404 (final for the poll
    /// loop 9A3250, nothing changes client-side).
    /// </summary>
    internal NativeDataReply? HandleBodySite(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=BodySiteState)return null;
        Log(path,method,query,body);
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var site=NativeStationModel.ULong(query,"bodySiteId");
        if(!int.TryParse(NativeProfileData.Field(query,"instanceId"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var instance))
            throw new NativeDataException(400,"Invalid native field: instanceId");
        var now=clock();
        // The incoming instance in the destination (listed there from the confirmed phase, NativeCarrierVendor.Site): its arrival state only, the
        // same as the destination starsystem and the arrival pushes (IncomingState). The client's arrival tick (346C990) polls it like a departure.
        // An in-system jump has no incoming listing (NativeCarrierVendor.IncomingSite), so its new instance is not served before it exists.
        if(account.NativeFleetCarrier?.ById(site) is {Jump:{Hidden:false} incoming} owned&&incoming.Instance==instance&&instance!=owned.Instance
            &&incoming.SystemAddress!=owned.SystemAddress
            &&IncomingState(incoming.DepartureUnix,now) is {} arriving)
        {
            OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.bodysite.state","Owned fleet carrier incoming instance state served.",
                new Dictionary<string,string?>{["carrierId"]=Number(owned.Id),["instance"]=instance.ToString(CultureInfo.InvariantCulture),["arrival"]=arriving,
                    ["departureUnix"]=Number(incoming.DepartureUnix)});
            return new(200,NativeSyntheticPlayers.Render(writer=>
            {
                writer.WriteStartObject();
                writer.WriteNumber("bodySiteId",owned.Id);
                writer.WriteStartObject("instance");
                writer.WriteStartObject("arrival");writer.WriteNumber("instance_id",instance);writer.WriteString("state",arriving);writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }));
        }
        if(account.NativeFleetCarrier?.ById(site) is not {} carrier||carrier.Instance!=instance)
            throw Refuse(404,"No local body site instance matches this state request.","bodysite",path);
        // A hidden call jump (NativeCarrierJump.Hidden) is not served: the instance stays parked.
        var state=carrier.Jump is {Hidden:false} jump?DepartureState(jump.DepartureUnix,now):"cancelled";
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.bodysite.state","Owned fleet carrier instance state served.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["instance"]=instance.ToString(CultureInfo.InvariantCulture),["departure"]=state,
                ["departureUnix"]=carrier.Jump is {} pending?Number(pending.DepartureUnix):null});
        return new(200,NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            writer.WriteNumber("bodySiteId",carrier.Id);
            writer.WriteStartObject("instance");
            writer.WriteStartObject("arrival");writer.WriteNumber("instance_id",carrier.Instance);writer.WriteString("state","success");writer.WriteEndObject();
            writer.WriteStartObject("departure");writer.WriteString("state",state);writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }));
    }

    // ---- session load window: no departure in fleetcarrier/info for the owner aboard while the client loads the session ----

    /// <summary>
    /// True from <c>PUT commander/login</c> until the first <c>GET fleetcarrier/system</c> (the in-world record, read at location entry) or
    /// <c>PUT commander/savegame</c> (an in-game upload) of that session. In memory only (never persisted); a new host starts closed.
    /// </summary>
    private bool loadWindow;
    internal bool LoadWindowOpen=>loadWindow;
    internal const string CarrierInfo="/2.0/elite/fleetcarrier/info",CarrierSystem="/2.0/elite/fleetcarrier/system";

    /// <summary>
    /// PUT commander/login: opens the load window. A ride-along already due by the departure time (owner aboard, inside departure..departure+72 s)
    /// completes now (arrival = now, as <see cref="HandleHyperspace"/>): the session then loads docked in the destination with the carrier parked
    /// there, instead of in the old system whose in-world record hides the departing carrier from the departure time on (selector 34749C0).
    /// </summary>
    internal void OpenLoadWindow(AccountState account)
    {
        loadWindow=true;
        // A new session ends the taxi rides of the previous one first, so stale ride markers never hold the ride-along below (or a later jump).
        NativeTaxiServices.EndRides(account,resolveDestination);
        var now=clock();var completed=false;
        if(Aboard(account) is {Jump:{} jump} carrier&&now>=jump.DepartureUnix)completed=Advance(account,carrier,now,early:true);
        if((Aboard(account)??account.NativeFleetCarrier?.Carrier) is {} owned)
            OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.load.window","Session load window opened (commander/login).",
                new Dictionary<string,string?>{["aboard"]=DockedAtCarrier(account,owned)?"true":"false",["onFoot"]=account.NativeSave?.OnFoot is null?"false":"true",
                    ["departure"]=owned.Jump is {} pending?DepartureState(pending.DepartureUnix,now):null,["rideAlongCompleted"]=completed?"true":"false"});
    }
    /// <summary>Closes the load window (the client is in the world); <paramref name="reason"/> is logged when it was open.</summary>
    internal void CloseLoadWindow(string reason)
    {
        if(!loadWindow)return;
        loadWindow=false;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.load.window.closed","Session load window closed.",new Dictionary<string,string?>{["reason"]=reason});
    }

    /// <summary>
    /// GET fleetcarrier/info of the owned carrier during the load window, owner aboard (docked, or on foot after leaving the ship there) and a jump
    /// scheduled: the owner view with <c>location.current.departure</c> null (the parked shape the savegame serves). GET fleetcarrier/system closes
    /// the window and is left to the system writer (null). Everything else: null.
    /// <para>EVIDENCE (live v29 run 447694ab, 10:22 UTC): the failing load requested commander/login, savegame and fleetcarrier/info twice, then the
    /// client entered ResetTerrainOption ("location not supported") 160 ms after the second info reply, before any starsystem or fleetcarrier/system
    /// read; the successful loads (10:07, departure null; 10:29 after the jump, departure null) went on to starsystem and fleetcarrier/system. The
    /// savegame already serves departure null, so info's departure (state "confirmed", future timestamp; read by 145D640 into the carrier record) is
    /// the only jump-dependent input of the check. Control: v23 run 94de21f8 loaded on foot aboard the parked carrier (00:57 UTC) without a
    /// departure, so being on foot alone does not trigger it. INFERENCE: the client's load-location check (MultiplayerLoad state 1D1AA80, reason
    /// string of its location component) rejects a docked location whose carrier has a departure; the exact predicate was not traced.</para>
    /// <para>POLICY: departure is withheld only in this window and only for the owner aboard; fleetcarrier/system (the in-world record that arms the
    /// jump sequence), bodysite/state, the owner PUT replies and every later info read still carry it (145D640 resets the departure fields when
    /// the member is absent, so withholding it permanently would wipe the panel countdown at the next periodic info read).</para>
    /// </summary>
    internal NativeDataReply? HandleLoadWindow(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path==CarrierSystem){CloseLoadWindow("fleetcarrier/system");return null;}
        if(path!=CarrierInfo||!loadWindow||method!="GET"||body.Length!=0)return null;
        if(Aboard(account) is not {Jump:{} jump} carrier)return null;
        if(!query.TryGetValue("fleetCarrierId",out var text)||text!=Number(carrier.Id))return null;
        NativeProfileData.OwnCommander(account,query);
        var now=clock();
        var view=NativeCarrierVendor.OwnedView(account,carrier,now,NpcTradeOptions)!;
        view=view with{Owner=view.Owner! with{Departure=null}};
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owner.load.departure-withheld",
            "fleetcarrier/info served without the departure while the session loads with the owner aboard.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["departure"]=DepartureState(jump.DepartureUnix,now),["onFoot"]=account.NativeSave?.OnFoot is null?"false":"true"});
        return new(200,NativeSyntheticPlayers.RenderInfo(view,SystemKey(account,view.System)));
    }

    /// <summary>
    /// True while the session load window is open, the owner is aboard (docked, or on foot after leaving the ship there) and a jump is scheduled:
    /// the starsystem carrier market is then served without its departure (NativeCarrierVendor.Site) and the push publisher holds departure pushes.
    /// <para>POLICY (narrow relog guard): live v29 showed the docked-owner load failing when fleetcarrier/info carried the departure during this
    /// window (<see cref="HandleLoadWindow"/>). That failure came before any starsystem read, so the starsystem departure is probably not an input
    /// of the same check (INFERENCE), but docked relog during a jump works today and is not risked. The departure returns with the first dispatch
    /// after the window closes (fleetcarrier/system or an in-game savegame upload): later starsystem reads carry it, and the publisher pushes the
    /// current state once (reason "rearm"). The client does not re-read starsystem on its own at that point, so the record is armed only by that
    /// push: a rearm that finds no registered comms session is owed and re-sent once a session exists (NativeCarrierPushPublisher "resend", also
    /// after every comms login). Residual: a commander who never logs in to comms (EDO_PUSH off or a refused hook) stays unarmed.</para>
    /// </summary>
    internal bool WithholdsStarsystemDeparture(AccountState account)
        =>loadWindow&&Aboard(account) is {Jump:{Hidden:false}};
    /// <summary><see cref="WithholdsStarsystemDeparture(AccountState)"/> for one owned carrier: the load window is open and the owner is aboard this one.</summary>
    internal bool WithholdsStarsystemDeparture(AccountState account,NativeOwnedCarrier carrier)
        =>loadWindow&&carrier.Jump is {Hidden:false}&&DockedAtCarrier(account,carrier);

    internal static bool DockedAtCarrier(AccountState account,NativeOwnedCarrier carrier)
        =>account.NativeSave?.Snapshot is {} snapshot&&snapshot.Vessels.FirstOrDefault(ship=>ship.Id==snapshot.CurrentVesselId)?.MarketLocation?.MarketId==carrier.MarketId;

    /// <summary>
    /// The route catalogue's coordinates of a system (<see cref="NativeCarrierRouteCatalogSource.Coords"/>; null: not in it, or not built yet).
    /// OfflineGameData wires it, so every system the route planner offers, or the native galaxy map picks, with catalogue coordinates is measured alike.
    /// </summary>
    internal Func<ulong,double[]?>? CatalogCoords{get;set;}

    /// <summary>
    /// The coordinates a client journal reported for a system (OfflineGameData: the galaxy store's discoveries overlay, FSDJump/Location StarPos,
    /// <see cref="Galaxy.GalaxyStore.ReportedSystem"/>; in memory, no shard read); null: not reported.
    /// </summary>
    internal Func<ulong,double[]?>? ReportedCoords{get;set;}

    /// <summary>
    /// A system's coordinates for the jump validator: the economy pack's market shard, else the route catalogue (the pack's daily digest), else the
    /// coordinates a client journal reported (<see cref="ReportedCoords"/>: a system a commander visited, e.g. an unpopulated system being colonised).
    /// EVIDENCE (economy-20261029b): the shards hold the 143,190 systems of the stations source, the digest the 154,498 populated systems; about
    /// 8 % of the digest (e.g. HIP 60893, 113573448043, population 5,775) has no shard entry, so a shard-only lookup refused galaxy-map jumps and
    /// planned route hops to them (418 unknown-system, live test 2026-11-14). EVIDENCE (TEST 2026-11-16): a carrier call to the commander's
    /// unpopulated colonisation system (in neither pack source; its FSDJump StarPos in the discoveries) was refused 418 unknown-system. Real
    /// coordinates only: a deep-space system no source knows has none here (the jump validator then uses <see cref="JumpCoords"/>' estimate).
    /// </summary>
    private double[]? Coords(ulong system)
    {
        try{if(pack()?.GetSystem(system)?.Coords is {} c)return [c.X,c.Y,c.Z];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(Finite(CatalogCoords?.Invoke(system)) is {} listed)return listed;
        try{return Finite(ReportedCoords?.Invoke(system));}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
    private static double[]? Finite(double[]? coords)=>coords is {Length:3}&&coords.All(double.IsFinite)?coords:null;

    /// <summary>
    /// A system's coordinates for the jump validator, never null (blind jump, owner request TEST 2026-11-25: a carrier reaches any system the FSD
    /// does): <see cref="Coords"/> (real coordinates win), else a route hop's planned coordinates (<paramref name="planned"/>), else the centre of
    /// the boxel the system address encodes (<see cref="NpcCarrierRouteBuilder.BoxelCentre"/>; error bound half the boxel diagonal, 8.7 ly at mass
    /// code a up to 1,108 ly at h), flagged Estimated (a planned hop equal to that estimate is flagged too). Used for range, tritium and the route
    /// planner's last hop only; a carrier's stored estimate is replaced as soon as real coordinates are known (<see cref="RefineCoords"/>).
    /// </summary>
    internal (double[] Coords,bool Estimated) JumpCoords(ulong system,double[]? planned=null)
    {
        if(Coords(system) is {} real)return (real,false);
        var (x,y,z,_,_)=NpcCarrierRouteBuilder.BoxelCentre(system);
        double[] estimate=[x,y,z];
        if(Finite(planned) is {} hop)return (hop,hop.SequenceEqual(estimate));
        return (estimate,true);
    }

    /// <summary>Why a blind jump is refused or cancelled while the owner is docked aboard (the blind pose is not proven live).</summary>
    internal const string BlindAboardMessage="blind jump: the owner must not be aboard until the pose is proven";
    /// <summary>POLICY: estimate errors above this (ly; mass codes f-h: 277, 554, 1,108 ly) refuse a jump whose estimated distance plus the error passes the range.</summary>
    internal const double BlindUncertainLimit=250;

    /// <summary>The summed error bound (ly) of the estimated ends of a jump, 0 when both are real.</summary>
    private static double EstimateError(ulong from,bool fromEstimated,ulong to,bool toEstimated)
        =>(fromEstimated?NpcCarrierRouteBuilder.BoxelCentre(from).Uncertainty:0)+(toEstimated?NpcCarrierRouteBuilder.BoxelCentre(to).Uncertainty:0);

    /// <summary>The carrier's own coordinates for the jump validator: the stored ones unless they are an estimate, else <see cref="JumpCoords"/>.</summary>
    internal (double[] Coords,bool Estimated) CarrierCoords(NativeOwnedCarrier carrier)
        =>carrier.Coords is {} stored&&!carrier.CoordsEstimated?(stored,false):JumpCoords(carrier.SystemAddress);

    /// <summary>
    /// Replaces a carrier's estimated coordinates (blind jump) by real ones once <see cref="Coords"/> knows them (typically the commander's FSDJump
    /// StarPos after arriving, <see cref="ReportedCoords"/>), so later jumps use real distances. Runs at arrival and before every dispatch.
    /// </summary>
    private bool RefineCoords(NativeOwnedCarrier carrier)
    {
        if(!carrier.CoordsEstimated)return false;
        double[]? real;
        try{real=Coords(carrier.SystemAddress);}
        catch(Exception error)when(error is not OutOfMemoryException){return false;}
        if(real is null)return false;
        var old=carrier.Coords;
        carrier.Coords=real;carrier.CoordsEstimated=false;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.blind.refined","The carrier's estimated coordinates were replaced by real ones.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["system"]=Number(carrier.SystemAddress),
                ["errorLy"]=old is {Length:3}?Math.Sqrt(old.Zip(real,(a,b)=>(a-b)*(a-b)).Sum()).ToString("0.#",CultureInfo.InvariantCulture):null});
        return true;
    }

    /// <summary>
    /// LOCAL POLICY destination pose, in this order (cull-safe, see <see cref="NativeCarrierVendor.BodyPose"/>):
    /// 1. a requested body (request bodyAddr; index 0 = none) of known radius (<see cref="CarrierBodyKnowledge"/>: sidecar, else a planet the
    ///    commander scanned or a catalogued planet): its own frame at 2-8 radii, clear of its rings (<see cref="NativeCarrierVendor.ChosenBodyPose"/>;
    ///    source requested-body / requested-scanned-planet / requested-catalog-planet); radius unknown: the system's nav beacon (requested-beacon);
    ///    without a beacon, a sidecar ring parent at <see cref="NativeCarrierVendor.AssumedBodyRadius"/> (requested-planet), else
    ///    <see cref="NativeCarrierVendor.StarSafeDistance"/> or 1.6 radii of a known star (requested-star-safe);
    /// 2. the commander's own last client-reported location when the destination is the commander's current system and the commander is flying
    ///    there (current ship undocked, not on foot; <see cref="NativeCarrierVendor.CommanderAnchor"/>, the reusable "summon my carrier" anchor);
    /// 3. the nav beacon of the destination (captured overlay or the sidecar mainStar rule), source nav-beacon;
    /// 4. a body of the destination with a known sidecar radius (a station's parent or surface body, picked by a hash of the carrier id), with that
    ///    station's distance from the arrival star, source body;
    /// 5. without a beacon and sidecar bodies (deep space, e.g. a system being colonised): <see cref="GalaxyBodyPose"/>, a galaxy store planet with a radius
    ///    (body pack or the commander's scans), else a star other than body 0, source galaxy-planet / galaxy-star;
    /// 6. nothing charted at all (a blind jump, e.g. a deep-space system nobody visited): <see cref="BlindPose"/>, source blind. The body-0 rule
    ///    (<see cref="NativeCarrierVendor.StarPose"/>) is never a destination pose (live v29: the client did not keep a carrier at it).
    /// <para>EVIDENCE (live v36, 2026-11-01): a carrier parked by the former rule in the frame of body 13 of Leesti (a 76.8 Mm moon) at 1.30 r
    /// moved away fast from the commander, on foot and in the commander's ship, also after a relog; the same carrier moved by an in-system jump to
    /// the nav beacon pose (main-star frame) stayed put. Official carriers park in body frames (88%) at d/r &gt;= 1.44 (median 3.0), and v34 poses at
    /// 8.6 r and 17 r stayed put, so a chosen body of known radius keeps its own frame in the official band; a body of unknown radius and the
    /// no-body default use the beacon, the frame proven stable live (also v20).</para>
    /// </summary>
    private (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source)? Pose(AccountState account,ulong id,ulong system,ulong requested)
    {
        // Every pose keeps the star stand-off (NativeCarrierVendor.StarStandOff; beacon rings are centred outside it already).
        if(PoseCore(account,id,system,requested) is not {} pose)return null;
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(Settle(system,(pose.Body,pose.Position,pose.Rotation),sites) is {} settled)
        {
            // A commander-anchor pose that the star clearances moved away is no longer "next to" the commander (ArriveText).
            var source=pose.Source=="commander"&&!settled.Position.SequenceEqual(pose.Position)?CommanderSettled:pose.Source;
            return (settled.Body,settled.Position,settled.Rotation,pose.Distance,source);
        }
        // A planet-frame pose too close to a star: the beacon parking ring instead.
        if(pose.Source!="nav-beacon"&&Beacon(id,system,sites,Present(system,id)) is {} ring)return (ring.Body,ring.Position,ring.Rotation,null,"nav-beacon");
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.pose.standoff.unsatisfied",
            "A carrier pose keeps no star clearance and the system has no beacon ring; the pose is used as is.",
            new Dictionary<string,string?>{["system"]=Number(system),["bodyAddr"]=Number(pose.Body),["source"]=pose.Source});
        return pose;
    }

    private (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source)? PoseCore(AccountState account,ulong id,ulong system,ulong requested)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        var known=KnownRadii(sites);
        var beacon=Beacon(id,system,sites,Present(system,id));
        var index=(uint)(requested>>55);
        if(requested!=0)
        {
            // A chosen body of known radius (sidecar, else a planet the commander scanned or a catalogued planet): its own frame at 2-8 radii, clear
            // of its rings (NativeCarrierVendor.ChosenBodyPose; the client's "celestial body" step: request bodyAddr, builder 340D300).
            var jump=(account.NativeFleetCarrier?.ById(id)?.Jumps??0)+1L;
            double? ringOuter=sites?.Rings.Where(ring=>ring.Parent==index&&double.IsFinite(ring.Outer)&&ring.Outer>0).Select(ring=>(double?)ring.Outer).Max();
            if(known.TryGetValue(index,out var asked))
            {
                var (address,pos,rot,_)=NativeCarrierVendor.ChosenBodyPose(id,jump,system,index,asked.Radius,ringOuter);
                return (address,pos,rot,StationDistance(system,asked.Market),"requested-body");
            }
            var fact=CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,index);
            if(fact is {Kind:NativeBodyKind.Planet,Radius:{} planetRadius})
            {
                var (seen,seenPosition,seenRotation,_)=NativeCarrierVendor.ChosenBodyPose(id,jump,system,index,planetRadius,ringOuter);
                return (seen,seenPosition,seenRotation,fact.Value.DistanceLs,"requested-"+fact.Value.Source+"-planet");
            }
            // Radius unknown: the nav beacon (live v36: the frame proven stable); without one, by what is known about the body.
            if(beacon is {} anchor)return (anchor.Body,anchor.Position,anchor.Rotation,null,"requested-beacon");
            // A known planet without a radius (scanned without one, or the parent of a sidecar ring other than the main star): AssumedBodyRadius.
            // Anything else may be a star (main star, binary companion, any body without data): StarSafeDistance, or 1.6 radii of a known giant.
            if(fact?.Kind==NativeBodyKind.Planet||fact?.Kind!=NativeBodyKind.Star&&index!=sites?.MainStar&&sites?.Rings.Any(ring=>ring.Parent==index)==true)
            {
                var (planet,planetPosition,planetRotation)=NativeCarrierVendor.BodyPose(id,system,index,NativeCarrierVendor.AssumedBodyRadius);
                return (planet,planetPosition,planetRotation,null,"requested-planet");
            }
            var safe=Math.Max(NativeCarrierVendor.StarSafeDistance/NativeCarrierVendor.RadiusFloorFactor,fact?.Radius??0);
            var (chosen,chosenPosition,chosenRotation)=NativeCarrierVendor.BodyPose(id,system,index,safe);
            return (chosen,chosenPosition,chosenRotation,fact?.DistanceLs,"requested-star-safe");
        }
        // Only a flight frame (current ship undocked, commander aboard it): a docked or on-foot commander's saved frame is a berth placeholder.
        if(account.NativeSave is {OnFoot:null} save&&save.Profile.CurrentSystem==system
            &&save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is {MarketLocation:null})
        {
            var frame=save.Snapshot.Location;
            // A planet's radius only (a star's radius would push the anchor far from the commander; the 2e7 m floor applies instead).
            var under=CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,(uint)(frame.Address>>55));
            double? radius=under is {Kind:not NativeBodyKind.Star} fact?fact.Radius:null;
            var frameIndex=(uint)(frame.Address>>55);
            double? ringOuter=sites?.Rings.Where(ring=>ring.Parent==frameIndex&&double.IsFinite(ring.Outer)&&ring.Outer>0).Select(ring=>(double?)ring.Outer).Max();
            if(ringOuter is null)
                try{ringOuter=GalaxyBodies?.Invoke(system)?.FirstOrDefault(b=>b.BodyId==frameIndex)?.Rings?.Select(ring=>ring.OuterRad).Where(o=>o is >0).Max();}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            // The commander's place relative to the body is unknown (not a star, radius unknown): the nearest valid ring slot when there is one.
            var unknown=radius is not >0&&(frame.Address&NativeOwnedCarrier.SystemMask)==system&&Check(system,frame.Address,sites) is not {Star:true};
            // Own instance: 1 ls from other carriers, every marker of the system (the beacon: a commander who dropped at the beacon) and every
            // served space site; only points in the commander's frame are comparable (others are skipped).
            IReadOnlyList<(ulong Body,double[] Position)> served=[];
            try{served=ServedObjects?.Invoke(system)??[];}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            List<(ulong Body,double[] Position)> clear=[..Present(system,id),..served,
                ..NativeCarrierVendor.Markers(system,MarkerSource,sites).Where(m=>double.IsFinite(m.X)&&double.IsFinite(m.Y)&&double.IsFinite(m.Z)).Select(m=>(m.Anchor,new[]{m.X,m.Y,m.Z}))];
            if(!(unknown&&beacon is not null)&&NativeCarrierVendor.CommanderAnchor(id,system,frame,radius,clear,ringOuter) is {} near)
                return (near.Body,near.Position,near.Rotation,null,"commander");
        }
        if(beacon is {} found)return (found.Body,found.Position,found.Rotation,null,"nav-beacon");
        // Deep space (no beacon, no sidecar body; e.g. an unpopulated system being colonised, TEST 2026-11-16): a galaxy store planet, as an NPC stop.
        if(known.Count==0)return GalaxyBodyPose(id,system,id,(account.NativeFleetCarrier?.ById(id)?.Jumps??0)+1L)??BlindPose(id,system);
        var at=(int)(BitConverter.ToUInt32(SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-body/"+Number(id)+"/"+Number(system))),0)%(uint)known.Count);
        var body=known.ElementAt(at);
        var (bodyAddress,bodyPosition,bodyRotation)=NativeCarrierVendor.BodyPose(id,system,body.Key,body.Value.Radius);
        return (bodyAddress,bodyPosition,bodyRotation,StationDistance(system,body.Value.Market),"body");
    }

    /// <summary>
    /// The pose of an NPC shuttle carrier's visit to <paramref name="system"/> (NativeNpcCarriers.Pose; POLICY, the owned carrier's anchors in their
    /// proven order): the system's nav beacon (frame proven stable live, v20/v36) at the carrier's own parking slot <paramref name="slot"/> (its
    /// index among the carriers whose routes touch the system; <see cref="NativeCarrierVendor.BeaconPose"/>: rings from 56 km, at least
    /// <see cref="NativeCarrierVendor.CarrierSeparation"/> from every other carrier, the same point on every visit), else a sidecar body of known
    /// radius in its own frame at 2-8 radii (<see cref="NativeCarrierVendor.ChosenBodyPose"/>, clear of its rings), else a planet of the galaxy
    /// body pack with a radius (same rule; deep-space stops have no beacon), else a star of the body pack other than body 0 at the star-safe
    /// distance; null without any (the stop is skipped). The body poses are hashed per carrier and visit. Never the body-0 rule or the commander
    /// anchor.
    /// </summary>
    internal (ulong Body,double[] Position,double[] Rotation)? VisitorPose(ulong id,ulong system,long visit,int slot=0,int slots=0)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(VisitorPoseCore(id,system,visit,slot,slots,sites) is not {} pose)return null;
        if(Settle(system,pose,sites) is {} settled)return settled;
        // A planet-frame pose too close to a star: the beacon parking ring, else the stop is skipped.
        IReadOnlyList<(ulong Body,double[] Position)> fixedCarriers=[],owned=[];
        try{fixedCarriers=StaticCarriers?.Invoke(system)??[];owned=OwnedCarriers?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return Beacon(NpcRandom.Mix(id,(ulong)visit,0x504F5345UL)%1_000_000_000UL,system,sites,fixedCarriers,slot,slots,owned);
    }

    private (ulong Body,double[] Position,double[] Rotation)? VisitorPoseCore(ulong id,ulong system,long visit,int slot,int slots,SystemBodySites? sites)
    {
        var key=NpcRandom.Mix(id,(ulong)visit,0x504F5345UL)%1_000_000_000UL;
        IReadOnlyList<(ulong Body,double[] Position)> fixedCarriers=[],owned=[];
        try{fixedCarriers=StaticCarriers?.Invoke(system)??[];owned=OwnedCarriers?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(Beacon(key,system,sites,fixedCarriers,slot,slots,owned) is {} beacon)return beacon;
        var known=KnownRadii(sites);
        if(known.Count>0)
        {
            var body=known.ElementAt((int)(key%(ulong)known.Count));
            double? rings=sites?.Rings.Where(ring=>ring.Parent==body.Key&&double.IsFinite(ring.Outer)&&ring.Outer>0).Select(ring=>(double?)ring.Outer).Max();
            var (address,position,rotation,_)=NativeCarrierVendor.ChosenBodyPose(id,visit,system,body.Key,body.Value.Radius,rings);
            return (address,position,rotation);
        }
        return GalaxyBodyPose(id,system,key,visit) is {} galaxy?(galaxy.Body,galaxy.Position,galaxy.Rotation):null;
    }

    /// <summary>
    /// The deep-space anchor (no beacon, no sidecar body): a planet of the galaxy store with a radius (<see cref="GalaxyBodies"/>: body pack and the
    /// commander's own scans), picked by <paramref name="key"/>, in its own frame at 2-8 radii clear of its rings (<see cref="NativeCarrierVendor.ChosenBodyPose"/>,
    /// source galaxy-planet); else a star other than body 0 at the star-safe distance (galaxy-star); null without either. Never the body-0 rule (live v29).
    /// Distance: the body's distance from the arrival star (ls), when known.
    /// </summary>
    private (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source)? GalaxyBodyPose(ulong id,ulong system,ulong key,long visit)
    {
        IReadOnlyList<Galaxy.GalaxyBody> listed=[];
        try{listed=GalaxyBodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        var planets=listed.Where(b=>b.BodyId>0&&b.BodyType=="Planet"&&b.Radius is >0 and var r&&double.IsFinite(r)).OrderBy(b=>b.BodyId).ToArray();
        if(planets.Length>0)
        {
            var planet=planets[(int)(key%(ulong)planets.Length)];
            double? rings=planet.Rings?.Where(ring=>ring.OuterRad is >0).Select(ring=>ring.OuterRad).Max();
            var (address,position,rotation,_)=NativeCarrierVendor.ChosenBodyPose(id,visit,system,planet.BodyId,planet.Radius!.Value,rings);
            return (address,position,rotation,planet.DistanceFromArrivalLS,"galaxy-planet");
        }
        if(listed.Where(b=>b.BodyId>0&&b.BodyType=="Star").OrderBy(b=>b.BodyId).FirstOrDefault() is {} star)
        {
            var (address,position,rotation)=NativeCarrierVendor.BodyPose(key,system,star.BodyId,Math.Max(NativeCarrierVendor.StarSafeDistance/NativeCarrierVendor.RadiusFloorFactor,star.Radius??0));
            return (address,position,rotation,star.DistanceFromArrivalLS,"galaxy-star");
        }
        return null;
    }

    /// <summary>Pose source of <see cref="BlindPose"/>.</summary>
    internal const string BlindSource="blind";
    /// <summary>The blind pose's distance from the system frame's origin (metres): <see cref="NativeCarrierVendor.StarSafeDistance"/>, 2.5e9 m.</summary>
    internal const double BlindDistance=NativeCarrierVendor.StarSafeDistance;

    /// <summary>
    /// The pose of a blind jump: a system without any local anchor (no beacon, no sidecar body, no galaxy store body). INFERENCE/POLICY (no live
    /// test yet): the system frame (body 0, bodyAddr = system address; the main star of a single-star system, the barycentre of a multi-star
    /// one) at <see cref="BlindDistance"/> in a direction hashed by carrier and system, the distance the requested-star-safe rule keeps from a
    /// body that may be a star: outside main-sequence stars up to early B class and at the top of the official beacon band (0.45-2.5e9 m from the
    /// main star). Residual risk (CARRIER-VENDOR.md "Destination pose anchors"): live v29 the client did not keep a carrier at the body-0 rule pose
    /// (body 0, 6.2e9 m) in Iota Centauri, cause not proven; a giant star may enclose the pose. The pose is temporary: once the system's bodies
    /// are known (the commander's scans) <see cref="Reanchor"/> moves the carrier to a charted anchor (<see cref="ChartedPose"/>); a star known by
    /// then gets its clearance from <see cref="Pose"/> (Settle).
    /// </summary>
    private static (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source) BlindPose(ulong id,ulong system)
    {
        var (address,position,rotation)=NativeCarrierVendor.BodyPose(NpcRandom.Mix(id,system,0x424C494EUL),system,0,BlindDistance/NativeCarrierVendor.RadiusFloorFactor);
        return (address,position,rotation,null,BlindSource);
    }

    /// <summary>
    /// The anchor that replaces a blind pose once the system is charted (<see cref="Reanchor"/>): the nav beacon, else a sidecar body of known
    /// radius (hashed, as <see cref="PoseCore"/>), else a galaxy store body (<see cref="GalaxyBodyPose"/>), with the star clearances applied
    /// (<see cref="Settle"/>); null while none is known. <paramref name="taken"/>: places already chosen for other carriers but not stored yet.
    /// </summary>
    private (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source)? ChartedPose(NativeOwnedCarrier carrier,SystemBodySites? sites,
        IEnumerable<(ulong Body,double[] Position)>? taken=null)
    {
        var system=carrier.SystemAddress;
        if(Beacon(carrier.Id,system,sites,[..Present(system,carrier.Id),..taken??[]]) is {} beacon)return (beacon.Body,beacon.Position,beacon.Rotation,null,"nav-beacon");
        var known=KnownRadii(sites);
        (ulong Body,double[] Position,double[] Rotation,double? Distance,string Source)? pose=null;
        if(known.Count>0)
        {
            var at=(int)(BitConverter.ToUInt32(SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-body/"+Number(carrier.Id)+"/"+Number(system))),0)%(uint)known.Count);
            var body=known.ElementAt(at);
            var (bodyAddress,bodyPosition,bodyRotation)=NativeCarrierVendor.BodyPose(carrier.Id,system,body.Key,body.Value.Radius);
            pose=(bodyAddress,bodyPosition,bodyRotation,StationDistance(system,body.Value.Market),"body");
        }
        pose??=GalaxyBodyPose(carrier.Id,system,carrier.Id,carrier.Jumps);
        if(pose is not {} found)return null;
        return Settle(system,(found.Body,found.Position,found.Rotation),sites) is {} settled?(settled.Body,settled.Position,settled.Rotation,found.Distance,found.Source):null;
    }

    /// <summary>Bodies of a system from the galaxy body pack (GalaxyStore.GetBodies); null: none (NPC deep-space stops then have no anchor).</summary>
    internal Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>>? GalaxyBodies{get;set;}

    /// <summary>A summon pose (<see cref="SummonPose"/>): the pose, its source and where it is, as the mails say it.</summary>
    internal sealed record SummonPlace((ulong Body,double[] Position,double[] Rotation) Pose,string Source,string Where);
    /// <summary>"next to you": a summon pose within the commander anchor's offset band.</summary>
    internal const string NextToYou="next to you";
    /// <summary>Pose source of a commander-anchor pose (normal destination into the commander's system) that the star clearances moved away.</summary>
    internal const string CommanderSettled="commander-settled";
    /// <summary>POLICY: radius assumed for a star whose radius is unknown (one solar radius) in the summon's 2-radii rule.</summary>
    internal const double AssumedStarRadius=6.957e8;
    /// <summary>The summon's star clearance: <see cref="SummonStarRadii"/> radii from any star centre.</summary>
    internal const double SummonStarRadii=2;

    /// <summary>
    /// POLICY (maintainer, 2026-11-03): where <c>/carrier come</c> puts the carrier, i.e. where the commander IS: the commander anchor
    /// (<see cref="NativeCarrierVendor.CommanderAnchor"/>, 15-30 km from the last reported position) even next to a nav beacon or station. No
    /// instance spacing and no star stand-off; physical safety only: never inside a body (the body floor max(1.6 r, r + 3,000 km) at a planet,
    /// outside its rings) and at least <see cref="SummonStarRadii"/> radii from every star centre (the frame's star exactly; other stars by their
    /// distance from the arrival star as a shell, direction unknown; unknown radius: <see cref="AssumedStarRadius"/>). The commander's place
    /// relative to a body of unknown radius: the beacon parking ring (said in the mail), else the 2e7 m floor; a surface frame of an unknown
    /// body without a beacon: null. Null when the commander is not flying in <paramref name="system"/>.
    /// <para>First (owner request 2026-11-16): docked at a colonisation hub of the system, or flying within <see cref="HubNearDistance"/> of one, the pose next to
    /// the hub (<see cref="HubPlace"/>, source colony-hub) when one keeps every clearance.</para>
    /// </summary>
    internal SummonPlace? SummonPose(AccountState account,ulong id,ulong system)
    {
        // Owner request 2026-11-16: docked at (or flying near) the colonisation hub, next to the hub (StructurePlace), so hauling is short.
        if(HubPlace(account,id,system) is {} hub)return hub;
        if(account.NativeSave is not {OnFoot:null} save||save.Profile.CurrentSystem!=system
            ||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:null})return null;
        var frame=save.Snapshot.Location;
        if(AnchorFrameOf(account,system,frame) is not {} facts)return null;
        var (sites,listed,index,packed,star,radius,name,ringOuter)=facts;
        if(!star&&radius is null)
        {
            // Where the commander is relative to that body is not known: the nearest valid beacon ring slot, said so in the mail.
            if(Beacon(id,system,sites,Present(system,id)) is {} ring)
                return new(ring,"nav-beacon","moved out to its parking ring by the nav beacon, because your position relative to "+name+" is not known");
            if(frame.FrameFlag)return null;
        }
        if(NativeCarrierVendor.CommanderAnchor(id,system,frame,radius,null,star?null:ringOuter) is not {} near)return null;
        var position=near.Position;
        double[] commander=[frame.Position.X,frame.Position.Y,frame.Position.Z];
        string? reason=null;
        if(Math.Sqrt(position.Zip(commander,(a,b)=>(a-b)*(a-b)).Sum())>NativeCarrierVendor.AnchorOffsetMax+1)
            reason=radius is >0?"moved out to a safe height above "+name+(ringOuter is >0?", outside its rings":"")+", because you are close to it"
                :"moved out to 20,000 km from "+name+", because its size is not known";
        // Stars: 2 radii from every centre.
        var stars=StarClearances(system,facts);
        // A frame the pack does not list at body 0 (a multi-star barycentre) or a star frame: at the arrival point, so every listed star counts.
        var starLike=star||packed is null&&index==0;
        double? frameDistance=packed?.DistanceFromArrivalLS is {} ls&&double.IsFinite(ls)?ls*NativeCarrierVendor.LightSecond
            :starLike&&stars.Count>0?0:null;
        NativeCarrierVendor.BodyHazard[] hazards=[..stars.Select(s=>new NativeCarrierVendor.BodyHazard(s.BodyId,s.Distance,s.Clearance,true))];
        bool Clear(double[] at)=>frameDistance is {} fd?NativeCarrierVendor.ClearOf(Magnitude(at),index,fd,hazards)
            :hazards.Where(h=>h.Body==index).All(h=>Magnitude(at)>=h.Clearance);
        if(!Clear(position))
        {
            // The star whose clearance the pose breaks (the frame's own first).
            var closest=stars.OrderBy(s=>s.BodyId==index?0:1).FirstOrDefault(s=>frameDistance is {} fd
                ?!NativeCarrierVendor.ClearOf(Magnitude(position),index,fd,[new(s.BodyId,s.Distance,s.Clearance,true)])
                :s.BodyId==index&&Magnitude(position)<s.Clearance);
            if(closest==default)closest=stars[0];
            if(starLike)
            {
                var r=Magnitude(position);
                double[] direction=r>1?position.Select(v=>v/r).ToArray():[1,0,0];
                var step=Math.Max(1_000_000,0.01*closest.Clearance);
                var limit=NativeCarrierVendor.StandOffSearchLs*NativeCarrierVendor.LightSecond;
                var found=false;
                for(var d=Math.Max(r,Math.Min(closest.Clearance+1,limit));d<limit;d+=step)
                {
                    var candidate=direction.Select(v=>Math.Round(v*d,1)).ToArray();
                    if(Clear(candidate)){position=candidate;found=true;break;}
                }
                if(found)reason="moved out to "+SummonStarRadii.ToString(CultureInfo.InvariantCulture)+" star radii from "+closest.Name+", because you are close to it";
                else
                {
                    // Nothing within the search limit keeps every star's 2 radii (a hypergiant): the farthest point tried, said so.
                    position=direction.Select(v=>Math.Round(v*limit,1)).ToArray();
                    reason="moved out "+NativeCarrierVendor.StandOffSearchLs.ToString("#,0",CultureInfo.InvariantCulture)+" ls from "+closest.Name
                        +" (as far as allowed), because no point near you keeps "+SummonStarRadii.ToString(CultureInfo.InvariantCulture)+" star radii";
                    OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.summon.star.unsatisfied",
                        "No summon point within the search limit keeps two radii from every star; the farthest point is used.",
                        new Dictionary<string,string?>{["system"]=Number(system),["bodyAddr"]=Number(frame.Address)});
                }
            }
            else OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.summon.star.unsatisfied",
                "A summon pose at a body lies within two radii of a star's possible place; it is used as is.",
                new Dictionary<string,string?>{["system"]=Number(system),["bodyAddr"]=Number(frame.Address)});
        }
        return new((near.Body,position,near.Rotation),reason is null?"commander":"commander-moved",reason??NextToYou);
    }

    /// <summary>What a pose near the commander needs to know about the frame body (<see cref="SummonPose"/>, <see cref="SupportPose"/>).</summary>
    private sealed record AnchorFrame(SystemBodySites? Sites,IReadOnlyList<Galaxy.GalaxyBody> Listed,uint Index,Galaxy.GalaxyBody? Packed,bool Star,double? Radius,string Name,double? RingOuter);

    private static bool IsStarBody(Galaxy.GalaxyBody body)=>body.BodyType=="Star"||body.BodyType is null&&body.StarType is not null;

    /// <summary>The facts of <paramref name="frame"/>'s body in <paramref name="system"/>; null when the frame is in another system.</summary>
    private AnchorFrame? AnchorFrameOf(AccountState account,ulong system,NativeLocationStringValue frame)
    {
        if((frame.Address&NativeOwnedCarrier.SystemMask)!=system)return null;
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        IReadOnlyList<Galaxy.GalaxyBody> listed=[];
        try{listed=GalaxyBodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        var index=(uint)(frame.Address>>55);
        var packed=listed.FirstOrDefault(b=>b.BodyId==index);
        var under=CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,index);
        var star=packed is {} p0?IsStarBody(p0):under?.Kind==NativeBodyKind.Star||Check(system,frame.Address,sites) is {Star:true};
        double? radius=star?null:under?.Radius is >0?under.Value.Radius:packed?.Radius is >0?packed.Radius:null;
        var name=packed?.BodyName is {Length:>0} named?named:index==sites?.MainStar?"the main star":"body "+index.ToString(CultureInfo.InvariantCulture);
        double? ringOuter=sites?.Rings.Where(ring=>ring.Parent==index&&double.IsFinite(ring.Outer)&&ring.Outer>0).Select(ring=>(double?)ring.Outer).Max()
            ??packed?.Rings?.Select(ring=>ring.OuterRad).Where(o=>o is >0).Max();
        return new(sites,listed,index,packed,star,radius,name,ringOuter);
    }

    /// <summary>Every known star of the frame's system with its <see cref="SummonStarRadii"/> clearance; without pack stars the frame star or the sidecar's main star.</summary>
    private List<(uint BodyId,double Distance,double Clearance,string Name)> StarClearances(ulong system,AnchorFrame facts)
    {
        var stars=facts.Listed.Where(IsStarBody).Select(b=>(b.BodyId,Distance:(b.DistanceFromArrivalLS??0)*NativeCarrierVendor.LightSecond,
            Clearance:SummonStarRadii*(b.Radius is >0&&double.IsFinite(b.Radius.Value)?b.Radius.Value:AssumedStarRadius),Name:b.BodyName??"the star")).ToList();
        if(stars.Count==0&&(facts.Star||facts.Sites?.MainStar is not null))
        {
            var main=facts.Star?facts.Index:facts.Sites!.MainStar!.Value;
            double? r=null;
            try{if(BodyCatalog?.Find(system,main) is {Kind:NativeBodyKind.Star} entry)r=entry.Radius;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            if(r is not >0&&KnownRadii(facts.Sites).TryGetValue(main,out var known))r=known.Radius;
            stars.Add((main,0,SummonStarRadii*(r is >0?r.Value:AssumedStarRadius),facts.Star?facts.Name:"the main star"));
        }
        return stars;
    }

    /// <summary>Where a scheduled jump arrives, for countdown news: next to the commander, the beacon parking ring, or near a body.</summary>
    private string ArriveText(ulong system,ulong body,string source)
    {
        if(source=="commander")return NextToYou;
        if(source==CommanderSettled)return "moved out from your position to keep clear of the star";
        if(source.Contains("beacon",StringComparison.Ordinal))return "at its parking ring by the nav beacon";
        if(source==BlindSource)return "at a safe distance from the system's centre (the system is not charted locally yet)";
        var index=(uint)(body>>55);
        string? name=null;
        try{name=GalaxyBodies?.Invoke(system)?.FirstOrDefault(b=>b.BodyId==index)?.BodyName;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return "near "+(name is {Length:>0}?name:"body "+index.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The bodies a carrier keeps clear of in a system (<see cref="NativeCarrierVendor.BodyHazard"/>) and every known body's distance from the
    /// arrival star (metres). From the galaxy body pack: every star (<see cref="NativeCarrierVendor.StarStandOff(string?,double?,double?,string?)"/>
    /// from StarType, StellarMass, Radius, Luminosity) and every planet with a radius (floor max(1.6 r, r + 3e6 m), outer ring edge + max(10 %,
    /// 3e6 m)). Without pack stars: the sidecar's main star at the arrival point (radius from the body catalogue or the sidecar).
    /// </summary>
    private (List<NativeCarrierVendor.BodyHazard> Hazards,Dictionary<uint,double> Distances) Hazards(ulong system,SystemBodySites? sites)
    {
        var hazards=new List<NativeCarrierVendor.BodyHazard>();var distances=new Dictionary<uint,double>();
        IReadOnlyList<Galaxy.GalaxyBody> listed=[];
        try{listed=GalaxyBodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        foreach(var body in listed)
        {
            var distance=body.DistanceFromArrivalLS is {} ls&&double.IsFinite(ls)&&ls>=0?ls*NativeCarrierVendor.LightSecond:(double?)null;
            if(distance is {} known)distances[body.BodyId]=known;
            if(body.BodyType=="Star"||body.BodyType is null&&body.StarType is not null)
                hazards.Add(new(body.BodyId,distance??0,NativeCarrierVendor.StarStandOff(body.StarType,body.StellarMass,body.Radius,body.Luminosity),true));
            else if(body.BodyType=="Planet"&&body.Radius is {} r&&double.IsFinite(r)&&r>0&&distance is {} at)
            {
                var clearance=NativeCarrierVendor.RadiusFloor(r);
                if(body.Rings?.Select(ring=>ring.OuterRad).Where(o=>o is >0).Max() is {} outer)clearance=Math.Max(clearance,outer+Math.Max(0.1*outer,NativeCarrierVendor.BodyDistanceMin));
                hazards.Add(new(body.BodyId,at,clearance,false));
            }
        }
        // A station's own frame (fallback-key rule): its served orbit is its distance from the arrival star, so a pose next to the station keeps
        // the star stand-off like any other frame (a station inside it falls back to the beacon ring).
        foreach(var (market,ls) in sites?.OrbitalDistances??new Dictionary<ulong,double>())
            if(sites!.Orbital.TryGetValue(market,out var frame)&&sites.StationFrames.Contains(frame.BodyId)&&double.IsFinite(ls)&&ls>0)
                distances.TryAdd(frame.BodyId,ls*NativeCarrierVendor.LightSecond);
        if(!hazards.Any(h=>h.Star)&&sites?.MainStar is {} main)
        {
            double? radius=null;
            try{if(BodyCatalog?.Find(system,main) is {Kind:NativeBodyKind.Star} entry)radius=entry.Radius;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            if(radius is not >0&&KnownRadii(sites).TryGetValue(main,out var known))radius=known.Radius;
            hazards.Add(new(main,0,NativeCarrierVendor.StarStandOff(radius),true));
            distances.TryAdd(main,0);
        }
        return (hazards,distances);
    }

    /// <summary>
    /// The clearance check of poses in the frame <paramref name="body"/> (a body address of <paramref name="system"/>; null for another system):
    /// <see cref="NativeCarrierVendor.ClearOf"/> with the system's hazards. The beacon frame (main star, or body 0 when the main star is not public:
    /// possibly a barycentre next to it) counts as a star at the arrival point when the pack does not say otherwise. A frame whose distance from
    /// the arrival star is unknown is checked against its own clearance only. Own: the frame body's own clearance (null: none, not a star).
    /// </summary>
    private (Func<double[],bool> Valid,double? Own,bool Star)? Check(ulong system,ulong body,SystemBodySites? sites)
    {
        if((body&NativeOwnedCarrier.SystemMask)!=system)return null;
        var index=(uint)(body>>55);
        var (hazards,distances)=Hazards(system,sites);
        var own=hazards.FirstOrDefault(h=>h.Body==index);
        var beaconFrame=NativeCarrierVendor.Markers(system,MarkerSource,sites).Any(m=>m.Kind==2&&m.Anchor==body);
        if(own==default&&beaconFrame)
        {
            own=new(index,distances.GetValueOrDefault(index),NativeCarrierVendor.StarStandOff(null),true);
            hazards.Add(own);distances.TryAdd(index,own.Distance);
        }
        if(own==default)
        {
            try{if(BodyCatalog?.Find(system,index) is {Kind:NativeBodyKind.Star} entry){own=new(index,0,NativeCarrierVendor.StarStandOff(entry.Radius),true);hazards.Add(own);}}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        }
        var star=own!=default&&own.Star;
        if(!distances.TryGetValue(index,out var frameDistance))
        {
            var mine=own;
            return (p=>mine==default||Magnitude(p)>=mine.Clearance,own==default?null:own.Clearance,star);
        }
        return (p=>NativeCarrierVendor.ClearOf(Magnitude(p),index,frameDistance,hazards),own==default?null:own.Clearance,star);
    }
    private static double Magnitude(double[] p)=>Math.Sqrt(p.Sum(v=>v*v));

    /// <summary>The frame's own star stand-off (vendor purchase placement at a station orbiting a star), null when the frame is not a star.</summary>
    internal double? FrameStandOff(ulong system,ulong body)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return Check(system,body,sites) is {Star:true,Own:{} own}?own:null;
    }

    /// <summary>
    /// <paramref name="pose"/> when it keeps every clearance (<see cref="Check"/>); in a star frame, else, the first point outward along the
    /// star-to-pose line (from the star's stand-off, 1 ls steps) that does, or the farthest one within
    /// <see cref="NativeCarrierVendor.StandOffSearchLs"/> (logged); in any other frame (a planet too close to a star): null, the caller falls
    /// back to the beacon parking ring.
    /// </summary>
    private (ulong Body,double[] Position,double[] Rotation)? Settle(ulong system,(ulong Body,double[] Position,double[] Rotation) pose,SystemBodySites? sites)
    {
        if(pose.Position is not {Length:3}||!pose.Position.All(double.IsFinite))return pose;
        if(Check(system,pose.Body,sites) is not {} check||check.Valid(pose.Position))return pose;
        if(!check.Star)return null;
        var r=Magnitude(pose.Position);
        double[] direction=r>1?pose.Position.Select(v=>v/r).ToArray():[1,0,0];
        var limit=NativeCarrierVendor.StandOffSearchLs*NativeCarrierVendor.LightSecond;
        var distance=Math.Max(r,(check.Own??0)+1);
        for(;distance<limit;distance+=NativeCarrierVendor.LightSecond)
        {
            var candidate=direction.Select(v=>Math.Round(v*distance,1)).ToArray();
            if(check.Valid(candidate))return (pose.Body,candidate,pose.Rotation);
        }
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.pose.standoff.unsatisfied",
            "No point within the search limit keeps every star and body clearance; the farthest one is used.",
            new Dictionary<string,string?>{["system"]=Number(system),["bodyAddr"]=Number(pose.Body)});
        return (pose.Body,direction.Select(v=>Math.Round(v*limit,1)).ToArray(),pose.Rotation);
    }

    /// <summary>Space sites served in a system (megaships, installations: frame and position), kept 1 ls from every carrier. Null: none.</summary>
    internal Func<ulong,IReadOnlyList<(ulong Body,double[] Position)>>? ServedObjects{get;set;}

    /// <summary>The beacon pose (<see cref="NativeCarrierVendor.BeaconPose"/>): rings around the beacon frame's stand-off point, every slot in its
    /// own instance (1 ls from the beacon, markers, served space sites and other carriers) and clear of every star and body (<see cref="Check"/>).</summary>
    private (ulong Body,double[] Position,double[] Rotation)? Beacon(ulong id,ulong system,SystemBodySites? sites,IReadOnlyCollection<(ulong Body,double[] Position)>? occupied,
        int? visitorSlot=null,int visitorSlots=0,IReadOnlyCollection<(ulong Body,double[] Position)>? avoid=null)
    {
        var markers=NativeCarrierVendor.Markers(system,MarkerSource,sites);
        var anchor=markers.FirstOrDefault(m=>m.Kind==2&&(m.Anchor&NativeOwnedCarrier.SystemMask)==system);
        if(anchor is null)return null;
        var check=Check(system,anchor.Anchor,sites);
        IReadOnlyList<(ulong Body,double[] Position)> served=[];
        try{served=ServedObjects?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return NativeCarrierVendor.BeaconPose(id,system,markers,occupied,visitorSlot,visitorSlots,avoid,check?.Own,served,check?.Valid);
    }

    /// <summary>|pos| over the radius of the pose's body (sidecar, else a scanned or catalogued planet), or null (index 0 or radius unknown).</summary>
    private double? PoseRatio(AccountState account,ulong system,ulong body,double[] position)
    {
        var index=(uint)(body>>55);
        if(index==0||position is not {Length:3})return null;
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        var fact=CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,index);
        return fact is {Kind:not NativeBodyKind.Star,Radius:{} r}?Math.Sqrt(position.Sum(v=>v*v))/r:null;
    }

    private double? StationDistance(ulong system,ulong market)
    {
        try{if(pack()?.GetMarket(system,market) is {} station&&double.IsFinite(station.Distance)&&station.Distance>=0)return station.Distance;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return null;
    }

    /// <summary>
    /// Bodies of a system with a known radius (metres) from the body-site sidecar: surface placements first, then orbital parents; per body the
    /// first market listed (the station whose distance from the star a body pose takes). Empty without a sidecar entry.
    /// </summary>
    internal static SortedDictionary<uint,(double Radius,ulong Market)> KnownRadii(SystemBodySites? sites)
    {
        var known=new SortedDictionary<uint,(double Radius,ulong Market)>();
        foreach(var (market,site) in sites?.Sites??new Dictionary<ulong,BodySite>())
            if(site.Radius>0&&double.IsFinite(site.Radius))known.TryAdd(site.BodyId,(site.Radius,market));
        foreach(var (market,orbital) in sites?.Orbital??new Dictionary<ulong,OrbitalBody>())
            if(orbital.Radius is {} r&&r>0&&double.IsFinite(r))known.TryAdd(orbital.BodyId,(r,market));
        return known;
    }

    /// <summary>
    /// HOOK: a community body catalogue (future galaxy body pack; null until one is wired), the third source of <see cref="CarrierBodyKnowledge"/>
    /// after the body-site sidecar and the commander's own scans.
    /// </summary>
    internal IBodyCatalog? BodyCatalog{get;set;}

    /// <summary>The host's RPC18 markers of a system (NativeSystemPoi.Items, set by OfflineGameData); null: the sidecar rule only.</summary>
    internal Func<ulong,IReadOnlyList<DangerouslyOffline.NativeFormat.Replication.InstanceDefinitionItem>>? MarkerSource{get;set;}
    /// <summary>The other carriers listed in a system now (NPC shuttle carriers and synthetic carriers, never the owned one): body frame and
    /// position, so the owned carrier's beacon slot keeps <see cref="NativeCarrierVendor.CarrierSeparation"/> from them. Null: none.</summary>
    internal Func<ulong,IReadOnlyList<(ulong Body,double[] Position)>>? CarriersPresent{get;set;}
    /// <summary>The static carriers of a system (synthetic carriers: fixed data positions), which NPC beacon slots avoid. Null: none.</summary>
    internal Func<ulong,IReadOnlyList<(ulong Body,double[] Position)>>? StaticCarriers{get;set;}
    /// <summary>The owned carrier's actual positions in a system (parked, or the incoming destination pose; e.g. a summon pose near the
    /// commander), which an NPC beacon slot keeps clear of (<see cref="NativeCarrierVendor.BeaconPose"/> spare slot). Null: none.</summary>
    internal Func<ulong,IReadOnlyList<(ulong Body,double[] Position)>>? OwnedCarriers{get;set;}
    /// <param name="self">The owned carrier being placed: the commander's other owned carrier in <paramref name="system"/> (personal or squadron,
    /// <see cref="OwnedPresent"/>) is an obstacle too, never <paramref name="self"/>. Null: synthetic and NPC carriers only (as before).</param>
    private IReadOnlyList<(ulong Body,double[] Position)> Present(ulong system,ulong? self=null)
    {
        try
        {
            var present=CarriersPresent?.Invoke(system)??[];
            if(self is not {} id||OwnedPresent?.Invoke(system) is not {Count:>0} owned)return present;
            return [..present,..owned.Where(other=>other.Id!=id).Select(other=>(other.Body,other.Position))];
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return [];}
    }
    /// <summary>The commander's owned carriers listed in a system (id, frame, position): set by the host.</summary>
    internal Func<ulong,IReadOnlyList<(ulong Id,ulong Body,double[] Position)>>? OwnedPresent{get;set;}

    // ---- owner view ----

    /// <summary>Theme as served: a stored value outside the client's names (older carriers: "Unknown") is "None".</summary>
    internal static string ServedTheme(string theme)=>Themes.FirstOrDefault(name=>string.Equals(name,theme,StringComparison.Ordinal))??"None";
    /// <summary>servicesCost: the installed services' weekly salaries (active upkeep while running, suspended upkeep while suspended), as <see cref="Details"/> serves it.</summary>
    internal static long ServicesCost(NativeOwnedCarrier carrier)=>Roles.Where(role=>!role.Core)
        .Sum(role=>carrier.Crew?.GetValueOrDefault(role.Key) is {} member?SalaryOf(carrier,role,member.Enabled):0);
    /// <summary>finance.maintenance: the weekly upkeep, <see cref="CoreCostOf"/> + <see cref="ServicesCost"/> (EVIDENCE: exact on 126 captured carriers).</summary>
    internal static long Maintenance(NativeOwnedCarrier carrier)=>CoreCostOf(carrier)+ServicesCost(carrier);
    internal static int CrewSpace(NativeOwnedCarrier carrier)=>Roles.Where(role=>!role.Core&&carrier.Crew?.ContainsKey(role.Key)==true).Sum(role=>role.Capacity);
    /// <summary>Cargo space less the installed services and the Secure Warehouse stock (POLICY mod, <see cref="NativeCarrierNpcTrade"/>).</summary>
    internal static int FreeSpace(NativeOwnedCarrier carrier)=>Math.Max(0,carrier.CargoCapacity-CrewSpace(carrier)-WarehouseStocked(carrier)-HoldStocked(carrier));
    internal static int WarehouseStocked(NativeOwnedCarrier carrier)=>carrier.WarehouseStock?.Sum(row=>row.Quantity)??0;
    /// <summary>Tonnes in the carrier's internal cargo hold (<see cref="NativeOwnedCarrier.CargoHold"/>).</summary>
    internal static int HoldStocked(NativeOwnedCarrier carrier)=>carrier.CargoHold?.Sum(row=>row.Quantity)??0;
    internal static int BartenderStocked(NativeOwnedCarrier carrier)=>carrier.BartenderStock?.Sum(row=>row.Quantity)??0;
    /// <summary>
    /// Bank balance less the reserve and the credits allocated to concourse bar purchase orders (INFERENCE, public sources: AvailableBalance =
    /// balance - reserve - purchase-order allocations; carrier-mgmt-web-research.md 3.4). Commodity trade orders are not modelled.
    /// </summary>
    internal static long Available(NativeOwnedCarrier carrier)=>carrier.Balance-carrier.ReservedBalance-BartenderAllocated(carrier)-OrdersReserved(carrier);
    internal static long BartenderAllocated(NativeOwnedCarrier carrier)=>carrier.BartenderOrders?.Sum(order=>order.UnitPrice*order.Quantity)??0;
    internal static int BartenderReserved(NativeOwnedCarrier carrier)=>carrier.BartenderOrders?.Sum(order=>order.Quantity)??0;

    /// <summary>
    /// The owner-only members of the owned carrier's fleetcarrier/info document. Relations from 126 captured carriers: roster salary = the active
    /// upkeep for an inactive or running service and the suspended upkeep for a suspended one; inactive roles {id 0, name "", faction 0, isFemale null};
    /// servicesCost = sum of the installed services' salaries (official values are within 0.3% of it); maintenance = coreCost + servicesCost exactly;
    /// numServices = installed optional services + 4 (109 of 126; else + 3); numOptionalServices = max(0, numServices - 11) (126 of 126);
    /// capacityUsage.crew = the installed services' space. carrierManagementEnabled 1 (EVIDENCE: the client's management predicate 14595E0 requires it;
    /// the captured visitor views carry 0).
    /// </summary>
    internal static NativeSyntheticPlayers.OwnerDetails Details(AccountState account,NativeOwnedCarrier carrier,long now,NativeCarrierNpcTradeOptions? financeTerms=null)
    {
        var roster=new List<NativeSyntheticPlayers.RosterEntry>();
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-crew/"+carrier.Id.ToString(CultureInfo.InvariantCulture)));
        long services=0;var installed=0;
        for(var i=0;i<Roles.Length;i++)
        {
            var role=Roles[i];var member=carrier.Crew?.GetValueOrDefault(role.Key);
            if(role.Core)
                roster.Add(member is {} replaced?new(role.Key,replaced.Id,replaced.Name,replaced.Faction,replaced.IsFemale,0,true,true)
                    :new(role.Key,(uint)((long)carrier.Id*16+1+i),NativeCarrierVendor.CrewName(carrier.Id,i),0,(hash[i]&1)!=0,0,true,true));
            else if(member is null)roster.Add(new(role.Key,0,"",0,null,role.Salary,false,false));
            else
            {
                var salary=SalaryOf(carrier,role,member.Enabled);services+=salary;installed++;
                roster.Add(new(role.Key,member.Id,member.Name,member.Faction,member.IsFemale,salary,member.Enabled,true));
            }
        }
        var numServices=installed+4;
        NativeSyntheticPlayers.Departure? departure=null;
        if(carrier.Jump is {Hidden:false} jump)
            departure=new(jump.SystemAddress,jump.BodyAddress!=0?jump.BodyAddress:jump.SystemAddress,jump.Instance,jump.Position,jump.Rotation,jump.DepartureUnix,
                SystemKey(account,jump.SystemAddress),DepartureState(jump.DepartureUnix,now));
        return new(roster,carrier.Balance,carrier.ReservedBalance,TaxedServices.Select(name=>(name,carrier.TaxRates?.GetValueOrDefault(name)??0)).ToArray(),
            numServices,Math.Max(0,numServices-11),services,CoreCostOf(carrier)+services,CrewSpace(carrier),carrier.AllowNotorious,carrier.AllowIllegalConsumables,
            departure,carrier.CooldownUntil>now?carrier.CooldownUntil:null,carrier.BartenderOrders?.Count??0,BartenderAllocated(carrier),BartenderReserved(carrier),
            BartenderStocked(carrier),WarehouseStocked(carrier)+HoldStocked(carrier), // total before the 4.5 trading split
            financeTerms is not null&&NativeContentBuild.LawAndDisorder(account)?NativeCarrierFinance.Read(carrier,financeTerms,now):null);
    }

    /// <summary>
    /// The owned carrier's starsystem services (captured key order of the official carrier entries). Values from 126 captured carriers joined with
    /// their rosters (normal operation): a running service "ok" (378 of 384); a suspended one "unmanned" (125 of 133); a service not installed
    /// "unavailable" (434 of 435); shipyard and outfitting "private" unless running (130 of 131 not installed, 28 of 30 suspended); livery "private"
    /// (80 of 105); the core and station members "ok"; registeringcolonisation "faction" ("ok" with <paramref name="colonisationContact"/>:
    /// EDO_COLONISATION_CARRIER, NativeColonisationCarrier.cs).
    /// </summary>
    internal static IReadOnlyList<(string Key,string Value)> SiteServices(NativeOwnedCarrier carrier,bool colonisationContact=false)
    {
        string Service(string key)
        {
            var member=carrier.Crew?.GetValueOrDefault(key);
            if(member is {Enabled:true})return "ok";
            if(key is "shipyard" or "outfitting")return "private";
            return member is null?"unavailable":"unmanned";
        }
        // EVIDENCE: every captured starsystem entry of a squadron carrier (146 of 146, captures full-20261101-000606 and -072857) adds
        // "squadronbank":"ok" between contacts and registeringcolonisation; no personal carrier entry has it (3,457).
        (string,string)[] squadronBank=carrier.IsSquadron?[("squadronbank","ok")]:[];
        return
        [
            ("commodities","ok"),("carrierfuel","ok"),("socialspace","ok"),("shipyard",Service("shipyard")),("refuel",Service("refuel")),("repair",Service("repair")),
            ("rearm",Service("rearm")),("outfitting",Service("outfitting")),("blackmarket",Service("blackmarket")),("voucherredemption",Service("voucherredemption")),
            ("exploration",Service("exploration")),("bartender",Service("bartender")),("vistagenomics",Service("vistagenomics")),("pioneersupplies",Service("pioneersupplies")),
            ("carriermanagement","ok"),("stationmenu","ok"),("autodock","ok"),("dock","ok"),("crewlounge","ok"),("engineer","ok"),("contacts","ok"),
            ..squadronBank,("registeringcolonisation",colonisationContact?"ok":"faction"),("livery","private"),
        ];
    }

    /// <summary>Pinned native key pair (same rule as NativeSyntheticPlayers): the saved key for the current system, else address^1.</summary>
    internal static string SystemKey(AccountState account,ulong system)=>account.NativeSave is {} save&&save.Profile.CurrentSystem==system
        ?save.Profile.CurrentSystemKey:NativeSystemKeys.Text(system);

    /// <summary>The owner reply: {fleetCarrierId, marketId (decimal strings), credits (banking), fleetcarrier: owner view, route extras} (see the class remarks).</summary>
    private NativeDataReply OwnerReply(AccountState account,NativeOwnedCarrier carrier,long? credits,Action<Utf8JsonWriter>? extra=null)
    {
        var view=NativeCarrierVendor.OwnedView(account,carrier,clock(),NpcTradeOptions)!;
        return new(200,NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            WriteIds(writer,view);
            if(credits is {} value)
            {
                writer.WriteNumber("credits",value);
                // EVIDENCE (2591DD0): an absent debt keeps the client's own; it is only sent when the commander has one.
                if(account.NativeSave?.Profile.Debt is >0 and var debt)writer.WriteNumber("debt",debt);
            }
            WriteOwnerView(writer,view,SystemKey(account,carrier.SystemAddress));
            extra?.Invoke(writer);
            writer.WriteEndObject();
        }));
    }
    /// <summary>
    /// Owner PUT replies: fleetCarrierId and marketId as decimal strings (live-proven; their handlers feed vt+0x50 -&gt; 1465820 -&gt; 145BE20).
    /// The carrierUpdated push is a location patch with an integer id instead (NativeCarrierPushPublisher.LocationPatch; EVIDENCE 1450F40 reads
    /// root fleetCarrierId with the numeric getter).
    /// </summary>
    private static void WriteIds(Utf8JsonWriter writer,NativeSyntheticPlayers.CarrierView view)
    {writer.WriteString("fleetCarrierId",Number(view.Id));writer.WriteString("marketId",Number(view.MarketId));}
    private static void WriteOwnerView(Utf8JsonWriter writer,NativeSyntheticPlayers.CarrierView view,string systemKey)
    {writer.WriteStartObject("fleetcarrier");NativeSyntheticPlayers.WriteInfoMembers(writer,view,systemKey);writer.WriteEndObject();}

    /// <summary>
    /// GET crew/jobspecifications: {"jobSpecifications":{role:{iscore, capacity, upfrontcost, salary, pausedfee}}}. EVIDENCE: parser 145E420 (object
    /// keyed by role, case-insensitive 115C2B0; integral int32 values, a missing or non-integral value reads as 1). The owner screen builds its
    /// services list from this map (4810040), so every roster role is listed.
    /// </summary>
    /// <param name="squadron">For a squadron carrier: the shipyard's salary and suspended fee are 0 (<see cref="SalaryOf"/>).</param>
    internal static string RenderJobSpecifications(bool squadron=false)=>NativeSyntheticPlayers.Render(writer=>
    {
        writer.WriteStartObject();writer.WriteStartObject("jobSpecifications");
        foreach(var role in Roles)
        {
            var free=squadron&&role.Key=="shipyard";
            writer.WriteStartObject(role.Key);
            writer.WriteBoolean("iscore",role.Core);writer.WriteNumber("capacity",role.Capacity);writer.WriteNumber("upfrontcost",role.UpfrontCost);
            writer.WriteNumber("salary",free?0:role.Salary);writer.WriteNumber("pausedfee",free?0:role.PausedFee);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();writer.WriteEndObject(); // jobSpecifications, then the document
    });

    // ---- request helpers ----

    /// <summary>The carrier id field (fleetCarrierId or marketId, as the route's builder sends it) must name the owned carrier when present (required by default).</summary>
    private static void RequireCarrier(NativeOwnedCarrier carrier,IReadOnlyDictionary<string,string> query,string field,string path,bool required=true)
    {
        if(!query.TryGetValue(field,out var text)){if(required)throw new NativeDataException(400,"Missing native field: "+field);return;}
        var expected=field=="marketId"?carrier.MarketId:carrier.Id;
        if(text!=Number(expected))throw Refuse(404,"The commander owns no fleet carrier with this id.","carrier",path);
    }
    private static long Long(IReadOnlyDictionary<string,string> query,string field)
        =>long.TryParse(NativeProfileData.Field(query,field),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value
            :throw new NativeDataException(400,"Invalid native number: "+field);
    private static bool Bool(IReadOnlyDictionary<string,string> query,string field)=>query.GetValueOrDefault(field) is "1" or "true" or "True";
    private static bool Flag(IReadOnlyDictionary<string,string> query,string field)
        =>query.FirstOrDefault(pair=>string.Equals(pair.Key,field,StringComparison.OrdinalIgnoreCase)).Value is "1" or "true" or "True";
    /// <summary>A crew name as sent (plain printable text, 1-64 characters; INFERRED: the builder appends it raw), else null (a generated name is used).</summary>
    private static string? CrewName(string? text)=>text is {Length:>0 and <=64}&&text.All(c=>c is >=' ' and <='~')&&!string.IsNullOrWhiteSpace(text)?text:null;
    private static uint GeneratedId(NativeOwnedCarrier carrier,RoleSpec role,long salt)
        =>BitConverter.ToUInt32(SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-hire/"+Number(carrier.Id)+"/"+role.Key+"/"+Number(salt))),0)|1;

    /// <summary>carrier.owner.request / carrier.route.unserved: method, query fields (token-like names are redacted by the log) and the body size and text (bounded).</summary>
    private static void Log(string path,string method,IReadOnlyDictionary<string,string> query,byte[] body,bool unserved=false)
    {
        if(OfflineDiagnostics.Current is not {} log)return;
        var fields=new Dictionary<string,string?>{["path"]=path,["method"]=method,["queryFields"]=string.Join(",",query.Keys),["bodyBytes"]=Number(body.Length)};
        foreach(var (key,value) in query)if(key is not("cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken" or "language"))fields["q."+key]=value.Length<=256?value:value[..256];
        if(body.Length>0)
        {
            try{fields["body"]=new UTF8Encoding(false,true).GetString(body,0,Math.Min(body.Length,2048));}
            catch(DecoderFallbackException){fields["bodyHex"]=Convert.ToHexStringLower(body.AsSpan(0,Math.Min(body.Length,256)));}
        }
        try
        {
            if(unserved)log.Write("warning","business.carrier","carrier.route.unserved","Carrier or squadron route without a local model; answered 404 (the client stops retrying a 4xx).",fields);
            else log.Write("info","business.carrier","carrier.owner.request","Carrier owner request received.",fields);
        }
        catch(ArgumentException){}
    }

    private static NativeDataException Refuse(int status,string message,string reason,string path)
    {
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.refused",message,
            new Dictionary<string,string?>{["route"]=path.StartsWith(Root,StringComparison.Ordinal)?path[Root.Length..]:path,["reason"]=reason,["httpStatus"]=Number(status)});
        return new(status,message,reason);
    }
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
}
