using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Colonisation reads and refusals owned by the stable host.
/// <para>GET colonisation/starsystem/constructioneffortmaterials?systemAddress (official full-20261029-213852 18:54–18:57Z, one per system
/// hovered on the map, all 200): <c>{"construction_efforts":[]}</c> for most systems, else one entry per active construction effort
/// <c>{market_name, market_id, construction_commodities:{commodities:{Symbol:{required, provided[, complete:true]}}}, template_id, planetary}</c>
/// with market_name the planned station name (the pack's "Orbital Construction Site: X" is X) and the commodities in the catalogue order
/// of the template's materials. Required amounts were within ±7 % of the staged colonisation/resources/optionsfulllist materials of the
/// template (identical for 4 of 10 efforts).</para>
/// <para>Local model: an active effort is a pack market whose type contains "Construction Depot" and whose services list "Construction
/// Services" (a built station keeps the depot type but drops the service). Required amounts are the catalogue materials of the template.
/// LOCAL POLICY: the pack does not name the template, so one is chosen deterministically from the catalogue templates of the depot's kind
/// (space or planet) by market id; provided is 0 (no contribution route is modelled). No staged catalogue or no pack system: the empty list.
/// Status resolves that same effort in the saved current system. Its creditsPerUnit is an explicit zero-price policy until a contribution
/// contract is admitted; placement/owner/backend identities retain their existing empty defaults.</para>
/// <para>Playable colonisation (opt-in <see cref="OptInVariable"/>, off by default; docs/COLONISATION-PLAYABLE-SPEC.md): claim/claimsystem
/// debits the claim and plans the first construction hub, launchcolonisationbeacon creates it, constructioneffort/contribute moves cargo into it
/// and status/materials read its real progress; claim/cancel is a test aid. Off: claim/claimsystem and claim/cancel are refused with 409 and the
/// other routes are not served here (nothing is changed).</para>
/// </summary>
internal sealed partial class NativeColonisationServices
{
    internal const string Materials="/2.0/elite/colonisation/starsystem/constructioneffortmaterials",Catalogue="/2.0/elite/colonisation/resources/optionsfulllist",
        ClaimSystem="/2.0/elite/colonisation/claim/claimsystem",ClaimCancel="/2.0/elite/colonisation/claim/cancel",
        Status="/2.0/elite/colonisation/constructioneffort/status",Contribute="/2.0/elite/colonisation/constructioneffort/contribute",
        Beacon="/2.0/elite/colonisation/launchcolonisationbeacon",Prefix="/2.0/elite/colonisation/",Info="/2.0/elite/colonisation/starsystem/info",
        InitialOptions="/2.0/elite/colonisation/constructioneffort/initialconstructionoptions",ColonisedSystems="/2.0/elite/colonisation/management/architect/colonised_systems",
        Purchase="/2.0/elite/colonisation/constructioneffort/purchase",ConstructionOptions="/2.0/elite/colonisation/constructioneffort/getconstructionoptions";
    /// <summary>Launcher test opt-in: "1", "on" or "true" (any case) enables playable colonisation; anything else (or absent) keeps it off.</summary>
    internal const string OptInVariable="EDO_COLONISATION";
    /// <summary>A repeated claim of the same system from the same market within this many seconds is answered again without a second debit.</summary>
    internal const long ReplaySeconds=120;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumTemplates=4096,MaximumMaterials=64,MaximumRecipes=64,MaximumRows=64,MaximumBody=64*1024;
    private const long MaximumAmount=100_000_000;
    private const int MaximumDelta=50;
    private static readonly Regex Symbol=new(@"^\$([A-Za-z0-9_]{1,64})_Name;$",RegexOptions.CultureInvariant);

    internal sealed record Template(string Id,bool Planetary,IReadOnlyList<(string Commodity,long Amount)> Materials)
    {
        /// <summary>The template's primaryStarportRecipe (Outpost, Tier2, Tier3, Dodec), null when it names none.</summary>
        public string? PrimaryRecipe{get;init;}
        /// <summary>The template's marketEffects: market economy (raw catalogue token) and initial population, 0 when the catalogue names none.</summary>
        public string MarketEconomy{get;init;}="";
        public long InitialPopulation{get;init;}
        /// <summary>The template's other marketEffects (docs COLONY-LEVELS-PIRACY-BRIEF A1): the system level deltas (null or absent: 0), the maximum population
        /// increase (null or absent: 0) and the economy influence token of an installation ("$market_effects_economy_Contraband;"; "" when none). Read by the
        /// colony levels (<see cref="Economy.ColonySystemLevels"/>) and links only.</summary>
        public int SecurityChange{get;init;}
        public int TechLevelChange{get;init;}
        public int WealthChange{get;init;}
        public int StandardOfLiving{get;init;}
        public int DevelopmentLevel{get;init;}
        public long MaxPopulation{get;init;}
        public string EconomyInfluence{get;init;}="";
        /// <summary>The option's display keys, cost and award as the catalogue names them (initialconstructionoptions); "" or null when absent.</summary>
        public string Name{get;init;}="";
        public string ConstructionType{get;init;}="";
        public (long? Points,string? Economy)? Cost{get;init;}
        public (long? Points,string? Economy)? Award{get;init;}
        /// <summary>restrictions_any_one_of as strings; null when the catalogue has none (null or absent).</summary>
        public IReadOnlyList<string>? Restrictions{get;init;}
    }
    internal sealed record CatalogueData(IReadOnlyList<Template> Templates,IReadOnlyDictionary<string,IReadOnlyList<(string Commodity,long Amount)>> Recipes)
    {
        /// <summary>The categories priced in ARX (<see cref="ArxOffer"/>); empty when the catalogue names none.</summary>
        public IReadOnlyList<ArxOffer> Offers{get;init;}=[];
    }
    /// <summary>A catalogue category priced in ARX (docs/COLONISATION-ARX-STATION.md): its freeBuildSku (the deployment token the client buys), its skuCost
    /// (the price the client shows and checks against the ARX balance, reader 0x11A3E70 +0x78) and the template keys of its children.</summary>
    internal sealed record ArxOffer(string Sku,int Cost,IReadOnlyList<string> Templates);
    private readonly Func<ulong,SystemEconomy?> systems;
    private readonly Func<string,NativeDataReply?> references;
    private (string Payload,CatalogueData Data)? parsed;

    internal NativeColonisationServices(Func<ulong,SystemEconomy?> systems,Func<string,NativeDataReply?> references)
    {
        this.systems=systems;this.references=references;
    }

    /// <summary>Playable colonisation (<see cref="OptInVariable"/>). Off: the earlier read-only behaviour.</summary>
    internal bool Enabled{get;set;}
    internal Func<long> Clock{get;init;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>True when the system has no station anywhere the host knows (economy pack absence, galaxy store); null: nothing is claimable.</summary>
    internal Func<ulong,bool>? Claimable{get;init;}
    internal Func<AccountState,ulong,bool>? PermitLocked{get;init;}
    internal Func<ulong,string?>? SystemName{get;init;}
    /// <summary>The faction table of a system's served document (the supporting faction's id).</summary>
    internal Func<ulong,IReadOnlyList<StarsystemFaction>?>? Factions{get;init;}
    /// <summary>The hub's anchor (market id, system) → frame body address and position; null: the body-0 fallback.</summary>
    internal Func<ulong,ulong,(ulong Body,double[] Position)?>? Pose{get;init;}
    /// <summary>The system whose served document the last handled request changed (a hub created or removed), else null.</summary>
    internal ulong? Changed{get;private set;}

    // ---- colonisationUpdate push ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The claim's row pushed as <c>{"cmd":"colonisationUpdate","update":[row]}</c>, row = <see cref="DigestRow"/> (same 13 members and order).
    /// EVIDENCE (capture full-20261113-212536, 29 of 29 colonisationUpdate messages): the official server sent them as the ServerAdmin RPC0 text
    /// message (native RPC object descriptor 0x5133818, method 0; <see cref="DangerouslyOffline.NativeFormat.Replication.EdServerAdminTextMessageCodec"/>),
    /// never over the comms IRC channel, so they go through <see cref="NativeServerAdminMessages"/> (no EDO_PUSH needed); both channels reach the
    /// same JSON dispatcher (1D9CAC0, root "cmd"). The commander's own rows: STATUS_INITIAL 0.5 s before the claim reply, STATUS_DEPLOYED at the beacon
    /// (megaship market id; the client polled status for it at once), STATUS_FAILED at the cancel and a second STATUS_FAILED 405 s later with
    /// beacon_body_site_ua null. Known differences: the RPC0 outbox delays a message 100 ms (it lands after the reply, not before); the second
    /// FAILED is sent at the first data call at least <see cref="CleanupPushSeconds"/> after the cancel (no timer).
    /// POLICY: staged inside the data call, published only after its transaction committed (<see cref="FlushPushes"/>), dropped otherwise.
    /// </summary>
    internal const string UpdateName="colonisationUpdate";
    /// <summary>EVIDENCE: the second STATUS_FAILED came 405 s after the first (one sample).</summary>
    internal const long CleanupPushSeconds=405;
    /// <summary>The ServerAdmin outbox (test seam; the process-wide one by default).</summary>
    internal NativeServerAdminMessages Messages{get;init;}=NativeServerAdminMessages.Shared;
    private readonly List<(uint User,string Status,string Text)> staged=[];
    /// <summary>Test seam: the texts staged by this data call, in order.</summary>
    internal IReadOnlyList<string> StagedPushes=>staged.Select(push=>push.Text).ToArray();

    /// <summary>Drops what a data call staged (called at the start of every data-call transaction, so a retried or failed one leaves nothing).</summary>
    internal void DiscardPushes()=>staged.Clear();

    /// <summary>After the data call committed: hands the staged rows to the ServerAdmin outbox (never throws).</summary>
    internal void FlushPushes()
    {
        if(staged.Count==0)return;
        var queued=staged.ToArray();staged.Clear();
        foreach(var (user,status,text) in queued)
        {
            try{Messages.Publish(user,text);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.push.failed","A colonisationUpdate push could not be queued.",
                    new Dictionary<string,string?>{["status"]=status,["bytes"]=Number((long)text.Length)},error);
                continue;
            }
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.push.queued","colonisationUpdate queued for the ServerAdmin channel.",
                new Dictionary<string,string?>{["status"]=status,["bytes"]=Number((long)Encoding.UTF8.GetByteCount(text))});
        }
    }

    /// <summary>Stages the claim's row; false when the account has no native commander id (nothing to address the push to).</summary>
    private bool Stage(AccountState account,NativeColonyClaim claim,bool beaconGone=false)
    {
        if(account.NativeUserId==0)return false;
        var row=DigestRow(claim,account.NativeUserId,account.NativeSave?.Profile.Name??"",beaconGone);
        staged.Add((account.NativeUserId,row["status"]!.GetValue<string>(),PushText(new JsonObject{["cmd"]=UpdateName,["update"]=new JsonArray(row)})));
        return true;
    }
    /// <summary>Compact JSON with raw UTF-8 (the RPC0 text is UTF-8; names are not \u-escaped). A writer, not serializer options (NativeAOT metadata rule).</summary>
    private static string PushText(JsonNode node)
    {
        var buffer=new System.Buffers.ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))node.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Inside every data call (opt-in only): a failed claim whose cancel is at least <see cref="CleanupPushSeconds"/> old and not yet announced gets its
    /// second STATUS_FAILED row (beacon_body_site_ua null), once (<see cref="NativeColonyClaim.CleanupAnnounced"/>, committed with the call). The host calls it only
    /// while a game session is selected, so the row is not queued at the main menu where no replication session takes it before the outbox's 60 s expiry.
    /// </summary>
    internal void Observe(AccountState account)
    {
        if(!Enabled)return;
        var now=Clock();
        foreach(var claim in account.NativeColonisation.Claims)
            if(claim?.Valid()==true&&claim.IsFailed&&!claim.CleanupAnnounced&&now-claim.FailedUnix>=CleanupPushSeconds)
            {
                if(Stage(account,claim,beaconGone:true))claim.CleanupAnnounced=true;
            }
    }

    internal static bool EnabledFromEnvironment()=>Environment.GetEnvironmentVariable(OptInVariable)?.Trim().ToLowerInvariant() is "1" or "on" or "true";

    /// <summary>Server switch (settings registry): which first hub a beacon brings. "megaship" (default, also when absent): the captured colonisation megaship
    /// and its beacon object; "depot": the earlier orbital construction depot (the owner's fallback if the client misbehaves at the megaship). Read at serve time.</summary>
    internal const string HubVariable="EDO_COLONISATION_HUB";
    /// <summary>The first hub is served as the colonisation megaship with its beacon object (<see cref="HubVariable"/>); false: the orbital depot.</summary>
    internal bool Megaship{get;set;}=true;
    internal static bool MegashipFromEnvironment()
    {
        var value=Environment.GetEnvironmentVariable(HubVariable)?.Trim().ToLowerInvariant();
        if(value is null or "" or "megaship")return true;
        if(value=="depot")return false;
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.hub.invalid","The colonisation hub switch is not recognised; the megaship is served.",
            new Dictionary<string,string?>{["variable"]=HubVariable,["length"]=value.Length.ToString(CultureInfo.InvariantCulture)});
        return true;
    }
    /// <summary>The hub's served name: the megaship's generated name, or the persisted depot name ("Orbital Construction Site: ...").</summary>
    internal string HubName(NativeColonyDepot depot)=>Megaship?ColonyDepots.ShipName(NativeColonies.IdentitySeed(depot.MarketId)):depot.Name;

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        Changed=null;
        if(path is ClaimSystem or ClaimCancel)
        {
            NativeProfileData.OwnCommander(account,query);
            if(!Enabled)throw new NativeDataException(409,"Colonisation claims are not available on this private server.");
            Request(path,method,query,body);
            return path==ClaimSystem?Claim(account,method,query):Cancel(account,method,query);
        }
        if(Enabled&&path is Beacon or Contribute)
        {
            NativeProfileData.OwnCommander(account,query);
            Request(path,method,query,body);
            return path==Beacon?Deploy(account,method,query):Deliver(account,method,query,body);
        }
        // The established colony's own read (slice 2); every other system falls through to the existing 204 (POLICY: a claimed or deployed system keeps it,
        // the captured no-port replies are not claimed systems; 2 of 2 not in any captured digest).
        if(Enabled&&Secondary&&path is SpaceCreate or PlanetaryCreate)
        {
            NativeProfileData.OwnCommander(account,query);
            return Create(account,method,path,query,body);
        }
        if(Enabled&&path==Info&&ColonyInfo(account,method,query,body) is {} info)return info;
        if(Enabled&&path==InitialOptions&&InitialConstructionOptions(account,method,query,body) is {} options)return options;
        if(Enabled&&path==ColonisedSystems)return Architect(account,method,query,body);
        if(Enabled&&path==Purchase)
        {
            NativeProfileData.OwnCommander(account,query);
            return PurchaseToken(account,method,query,body);
        }
        if(Enabled&&path is RenameOptions or RenameMarket or RenameRights)return Rename(account,method,path,query,body);
        if(path==StarportLivery)return FitLivery(account,method,query,body);
        if(Enabled&&path==ConstructionOptions)return GetConstructionOptions(account,method,query,body);
        if(path==Status)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            var market=ulong.TryParse(NativeProfileData.Field(query,"marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0
                ?id:throw new NativeDataException(400,"Invalid local construction market.");
            // COMPLETION-SPEC 2 (client 0x11A1080): a bill whose summed required is not above the summed provided reads as DONE even without a done status, so an
            // empty required_resources would finish the effort in the client. A hub without rows fails NativeColonyClaim.Valid (never served); the check below
            // keeps that rule local to this reply too. Opt-in on, an effort without rows is answered 204 ("no data", 0x118BA40), never an empty bill.
            if(Enabled&&Effort(account,market) is {Depot:{CreatedUnix:>0,Required.Count:>0}} colony)
                return NativeDataReply.Json(colony.Facility is {} built?FacilityStatus(colony.Claim,built,account.NativeUserId):ColonyStatus(colony.Claim,account.NativeUserId));
            var document=StatusDocument(account,market,out var known);
            // EVIDENCE (capture full-20261113-212536 19:10:50.948Z): status for the megaship market the DEPLOYED push named, asked before the server had
            // registered the effort, answered 204 with an empty body. Opt-in on: a market that is neither the commander's live hub nor a pack depot of
            // the current system (a cancelled hub included) is answered the same; off, the earlier idle document stays.
            if(Enabled&&(!known||document["required_resources"]?["commodities"] is not JsonObject{Count:>0}))return new NativeDataReply(204,"");
            // Opt-in off keeps the earlier idle document (its empty bill included) unchanged: the off behaviour is frozen (spec 4.1).
            return NativeDataReply.Json(document);
        }
        if(path!=Materials)
        {
            // Every other colonisation route the client sends while the opt-in is on is logged (method, path, field names) so one live attempt
            // shows what the client asked for instead (spec section 10); it falls through to the existing handlers.
            if(Enabled&&path.StartsWith(Prefix,StringComparison.Ordinal)&&path!=Prefix+"starsystem/info")
                OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.request.unhandled","A colonisation route this host does not serve here.",
                    new Dictionary<string,string?>{["method"]=method,["path"]=path,["fields"]=string.Join(",",query.Keys.Where(k=>k!="cmdrId").Order(StringComparer.Ordinal)),
                        ["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)});
            return null;
        }
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var address=ulong.TryParse(NativeProfileData.Field(query,"systemAddress"),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is not 0&&value<=SystemMask
            ?value:throw new NativeDataException(400,"Invalid local colonisation system address.");
        var efforts=new JsonArray();
        var hubs=Enabled?account.NativeColonisation.Claims.Where(claim=>claim?.SystemAddress==address&&claim.Valid()&&!claim.IsFailed&&claim.Depot!.CreatedUnix>0&&!claim.Established).ToArray():[];
        foreach(var claim in hubs)
            efforts.Add(new JsonObject
            {
                // EVIDENCE (capture full-20261113-212536, 3 replies): the commander's own effort is listed with market_name null.
                ["market_name"]=null,["market_id"]=claim.Depot!.MarketId,
                ["construction_commodities"]=new JsonObject{["commodities"]=ColonyRows(claim.Depot,includeCredits:false)},["template_id"]=claim.TemplateId,["planetary"]=0,
            });
        // The commander's own secondary efforts of this system (the same row shape; planetary 1 for a surface construction, EVIDENCE: 350 captured replies).
        if(Enabled&&account.NativeColonisation.ForSystem(address) is {Established:true} settled)
            foreach(var facility in settled.Facilities.Where(facility=>!facility.IsBuilt))
                efforts.Add(new JsonObject
                {
                    ["market_name"]=null,["market_id"]=facility.Depot!.MarketId,
                    ["construction_commodities"]=new JsonObject{["commodities"]=ColonyRows(facility.Depot,includeCredits:false)},["template_id"]=facility.TemplateId,
                    ["planetary"]=facility.Planetary?1:0,
                });
        if(systems(address) is {} system)
            foreach(var (market,template) in Efforts(system))
            {
                if(hubs.Any(claim=>claim.Depot!.MarketId==market.MarketId))continue;
                var planetary=market.IsSurface;
                var commodities=Commodities(template,includeCredits:false);
                efforts.Add(new JsonObject
                {
                    ["market_name"]=PlannedName(market.Name),["market_id"]=market.MarketId,
                    ["construction_commodities"]=new JsonObject{["commodities"]=commodities},["template_id"]=template.Id,["planetary"]=planetary?1:0,
                });
            }
        return NativeDataReply.Json(new JsonObject{["construction_efforts"]=efforts});
    }

    // ---- playable colonisation ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The commander's hubs as served starsystem markets: every deployed or complete claim's hub, also through an established colony's build period until
    /// the hub has left (<see cref="NativeColonyStation.HubServed"/>, with its jump-out record once due), and an established colony's construction site
    /// (<see cref="NativeColonyStation.SiteServed"/>, megaship mode only). Empty while the opt-in is off.
    /// </summary>
    internal IReadOnlyList<(ulong System,ColonyDepotSite Site)> Sites(AccountState account)
    {
        if(!Enabled)return [];
        var current=account.NativeSave?.Profile.CurrentSystem??0;var key=account.NativeSave?.Profile.CurrentSystemKey??"";
        var now=Clock();
        var sites=new List<(ulong,ColonyDepotSite)>();
        // A snapshot: the terminal (navigator, carrier structures) reads this outside the call gate.
        var claims=account.NativeColonisation.Claims.ToArray();
        foreach(var claim in claims)
            if(claim?.Valid()==true&&claim.State is NativeColonyClaim.Deployed or NativeColonyClaim.Complete&&claim.Depot is {CreatedUnix:>0} depot
                &&(!claim.Established||claim.Station!.HubServed))
            {
                var systemKey=claim.SystemAddress==current&&key.Length>0?key:NativeSystemKeys.Text(claim.SystemAddress);
                // Megaship (MEGASHIP-SPEC 3.1-3.4): the beacon object at the claim's address (the claim reply's body_site_universal_address, as officially), the ship
                // offset outward in the same frame. Depot: the earlier entry at the claim's address, unchanged.
                if(Megaship)
                {
                    var departure=claim.Established?HubDeparture(account,claim,now):null;
                    sites.Add((claim.SystemAddress,new ColonyDepotSite(depot.MarketId,depot.SiteId,HubName(depot),claim.TemplateId,depot.BodyAddress,ColonyDepots.ShipPosition(depot.Position),
                        depot.Rotation,depot.DistanceLs,depot.CreatedUnix,systemKey){Megaship=true,Beacon=new(ColonyDepots.BeaconSiteId(NativeColonies.IdentitySeed(depot.MarketId),depot.SiteId),depot.Position),
                        FlightSeconds=claim.ArrivalDelay,Moved=claim.MarketMovedUnix??0,Departure=departure,Stamp=departure is null?0:DepartureEdge(claim.Station!.HubDepartureUnix!.Value,now)}));
                }
                else sites.Add((claim.SystemAddress,new ColonyDepotSite(depot.MarketId,depot.SiteId,depot.Name,claim.TemplateId,depot.BodyAddress,depot.Position,depot.Rotation,
                        depot.DistanceLs,depot.CreatedUnix,systemKey){Moved=claim.MarketMovedUnix??0,Stamp=depot.RenamedUnix??0}));
            }
        // The "station under construction" object (owner, 2026-11-16): the orbital construction depot shape next to the megaship, from publication until the
        // next client run. EVIDENCE (NativeColonyPostGeneration): the orbital port itself reaches a running client only through RPC67, which the client asks
        // once per system key and run, so the port cannot appear in the session that finished the build; this object stands in for it there.
        if(Megaship)
            foreach(var claim in claims)
                if(claim?.Valid()==true&&claim.Established&&claim.Station is {SiteServed:true} station&&claim.Depot is {CreatedUnix:>0} depot)
                {
                    var systemKey=claim.SystemAddress==current&&key.Length>0?key:NativeSystemKeys.Text(claim.SystemAddress);
                    var siteId=SiteBodySite(station.SiteMarketId,depot.SiteId);
                    sites.Add((claim.SystemAddress,new ColonyDepotSite(station.SiteMarketId,siteId,depot.Name,claim.TemplateId,depot.BodyAddress,ColonyDepots.SitePosition(depot.Position),
                        depot.Rotation,depot.DistanceLs,station.EstablishedUnix,systemKey){ConstructionSite=true,Stamp=depot.RenamedUnix??0}));
                }
        // Secondary constructions: the depot while building and, finished, until the next client run; then the facility itself. Served whatever the
        // secondary switch says (a world object that exists stays).
        foreach(var claim in claims)
            if(claim?.Valid()==true&&claim.Established)
                foreach(var facility in claim.Facilities.ToArray())
                {
                    var systemKey=claim.SystemAddress==current&&key.Length>0?key:NativeSystemKeys.Text(claim.SystemAddress);
                    // A pirate colony turned Anarchy (online.economy.colonyPiracyAnarchy): its finished facilities belong to the same faction, so the settlement
                    // rules (black market on, search and rescue off) follow its government as the port's do.
                    var anarchy=AnarchyOn&&claim.Piracy?.Valid()==true&&claim.Piracy.AnarchySinceDay is not null;
                    foreach(var built in FacilitySites(claim,facility,systemKey))
                    {
                        var site=anarchy&&built.Facility is not null&&built.Owner is not null?built with{OwnerGovernment="anarchy"}:built;
                        // A finished Odyssey settlement: its family economy by its host body, computed on read (phase (d); nothing persisted).
                        sites.Add((claim.SystemAddress,site.Facility is {Kind:ColonyFacilityKind.OdysseySettlement}
                            ?site with{Economies=SettlementEconomies(claim.SystemAddress,site.Template,site.BodyAddress)}:site));
                    }
                }
        return sites;
    }

    /// <summary>The construction site's body site id: the host's synthetic id of its market id, never the hub's or the beacon object's.</summary>
    private static ulong SiteBodySite(ulong market,ulong hubSiteId)
    {
        var id=(ulong)BodySiteFields.SyntheticSiteId(market);
        var beacon=ColonyDepots.BeaconSiteId(NativeColonies.IdentitySeed(market),hubSiteId);
        while(id==hubSiteId||id==beacon)id^=2;
        return id;
    }

    // ---- the build period: operational delay, the megaship's jump-out, the construction site (docs/COLONISATION-PUBLISH-CRASH.md) ------------------------

    /// <summary>
    /// Server setting (settings registry): how long a published port stays "under construction" before it is operational and the megaship jumps out.
    /// "&lt;n&gt;s|m|h|d" or a bare number of seconds, 0 .. 30 days. Default 7 days (owner, 2026-11-16: players report about a week). A TEST host sets
    /// minutes. Absent or invalid: the default.
    /// </summary>
    internal const string BuildDelayVariable="EDO_COLONISATION_BUILD_DELAY";
    internal const long DefaultBuildDelaySeconds=7*86_400,MaximumBuildDelaySeconds=30*86_400;
    /// <summary>The build period in seconds (<see cref="BuildDelayVariable"/>); read at publication only (a published colony keeps its time).</summary>
    internal long BuildDelaySeconds{get;set;}=DefaultBuildDelaySeconds;
    internal static long BuildDelayFromEnvironment()=>ParseBuildDelay(Environment.GetEnvironmentVariable(BuildDelayVariable))??DefaultBuildDelaySeconds;
    internal static long? ParseBuildDelay(string? text)
    {
        var value=text?.Trim().ToLowerInvariant();
        if(string.IsNullOrEmpty(value))return null;
        var unit=value[^1] switch{'s'=>1L,'m'=>60L,'h'=>3_600L,'d'=>86_400L,_=>0L};
        var digits=unit==0?value:value[..^1];
        if(unit==0)unit=1;
        if(!long.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var count)||count>MaximumBuildDelaySeconds)return null;
        var seconds=count*unit;
        return seconds<=MaximumBuildDelaySeconds?seconds:null;
    }

    /// <summary>
    /// POLICY: the departure is fixed when its window opens, this long before the port is operational (the carrier's 15-minute preparation,
    /// NativeCarrierManagement.PreparationSeconds plus one minute), so the record walks the official staged states (pending, confirmed, processed).
    /// A window opened late (the host was down, the commander was docked aboard) moves the departure to <see cref="LateLeadSeconds"/> from then.
    /// </summary>
    internal const long DepartureWindowSeconds=15*60,LateLeadSeconds=NativeCarrierManagement.ConfirmedLeadSeconds+60;
    /// <summary>POLICY: the hub leaves the documents no sooner than this after its departure (the carrier's 72 s jump and 45 s arrival lag), and only while
    /// the commander is in another system or at a new client run, so no client holds a live megaship whose record vanished.</summary>
    internal const long HubRetireSeconds=NativeCarrierManagement.JumpSeconds+NativeCarrierManagement.ArrivalSuccessLagSeconds;

    /// <summary>The megaship's served departure at <paramref name="now"/>: from the confirmed state on (the carrier rule: the origin document has no departure
    /// while pending), in the carrier shape with the claim's origin system as the destination (POLICY: the colonisation ship goes back where it came from;
    /// only the timestamp and state drive the client's tick, carrier-jump-arming-334925.md). Null before.</summary>
    private static CarrierSiteDeparture? HubDeparture(AccountState account,NativeColonyClaim claim,long now)
    {
        if(claim.Station?.HubDepartureUnix is not {} at)return null;
        var state=NativeCarrierManagement.DepartureState(at,now);
        if(state=="pending")return null;
        var destination=claim.OriginSystem is not 0 and <=NativeColonyClaim.SystemMask?claim.OriginSystem:claim.SystemAddress;
        var depot=claim.Depot!;
        return new(destination,destination,1,ColonyDepots.ShipPosition(depot.Position),depot.Rotation,at,state,NativeCarrierManagement.OwnerDepartureState(state),
            NativeCarrierManagement.SystemKey(account,destination));
    }

    /// <summary>The latest passed departure edge (confirmed, processed), the entry's document stamp.</summary>
    private static long DepartureEdge(long departure,long now)
        =>new[]{departure-NativeCarrierManagement.ConfirmedLeadSeconds+1,departure-NativeCarrierManagement.ProcessedLeadSeconds}.Where(edge=>edge<=now).DefaultIfEmpty(0).Max();

    /// <summary>The departure state last announced per system (in memory: a restarted host announces again, harmless).</summary>
    private readonly Dictionary<ulong,string> departureAnnounced=[];

    /// <summary>
    /// The build period's clock, once per dispatch while logged in (docs/COLONISATION-PUBLISH-CRASH.md). Per established colony with its hub still served:
    /// <list type="bullet">
    /// <item>opens the departure window (<see cref="DepartureWindowSeconds"/> before the port is operational, never while the commander is docked aboard);</item>
    /// <item>announces the system (systemDataChanged) when the served departure state changes, so a client in the system re-reads the document and its
    /// record arms; the later states also reach it through bodysite/state (<see cref="HandleBodySite"/>);</item>
    /// <item>retires the hub after its departure (<see cref="HubRetireSeconds"/>) once the commander is in another system.</item>
    /// </list>
    /// The depot hub (EDO_COLONISATION_HUB=depot) has no jump-out: it is retired once the port is operational, on the same condition. Returns the systems to
    /// announce. Idempotent.
    /// </summary>
    internal IReadOnlyList<ulong> Advance(AccountState account)
    {
        if(!Enabled||account.NativeSave is not {} save)return [];
        var now=Clock();
        ulong? docked;
        try{docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){docked=null;}
        var current=save.Profile.CurrentSystem;
        var changed=new List<ulong>();
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established||claim.Station is not {HubServed:true} station||claim.Depot is not {} depot)continue;
            var operational=station.OperationalUnix!.Value;
            if(!Megaship)
            {
                if(now>=operational&&current!=claim.SystemAddress&&Retire(claim,station,now))changed.Add(claim.SystemAddress);
                continue;
            }
            if(station.HubDepartureUnix is null&&now>=operational-DepartureWindowSeconds&&docked!=depot.MarketId)
            {
                station.HubDepartureUnix=Math.Max(operational,now+LateLeadSeconds);
                OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.hub.departure.scheduled","The finished colony's megaship will jump out.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["departureUnix"]=Number(station.HubDepartureUnix.Value),["operationalUnix"]=Number(operational)});
            }
            if(station.HubDepartureUnix is not {} departure)continue;
            var state=NativeCarrierManagement.DepartureState(departure,now);
            if(state!="pending"&&departureAnnounced.GetValueOrDefault(claim.SystemAddress)!=state)
            {
                departureAnnounced[claim.SystemAddress]=state;
                if(current==claim.SystemAddress)changed.Add(claim.SystemAddress);
            }
            if(now>=departure+HubRetireSeconds&&current!=claim.SystemAddress&&Retire(claim,station,now))changed.Add(claim.SystemAddress);
        }
        return changed.Distinct().ToArray();
    }

    private bool Retire(NativeColonyClaim claim,NativeColonyStation station,long now)
    {
        if(!station.HubServed)return false;
        station.HubGoneUnix=now;departureAnnounced.Remove(claim.SystemAddress);
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.hub.retired","The finished colony's hub left the system documents.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["departureUnix"]=station.HubDepartureUnix is {} at?Number(at):null});
        return true;
    }

    /// <summary>
    /// A new client run (GET user/login, the game's first call of a launch: no instance is loaded): every construction site leaves (the post-generated port
    /// appears in this run instead), and every hub whose departure has passed, or whose port is operational without a departure yet (the commander was away
    /// when the window opened), leaves too. Returns the systems whose documents changed.
    /// </summary>
    internal IReadOnlyList<ulong> ClientStarted(AccountState account)
    {
        if(!Enabled)return [];
        var now=Clock();
        // The save may say "docked" at the hub or the site: that one stays (the session would load docked at a market the document no longer lists).
        ulong? docked=null;
        try{if(account.NativeSave is {} save)docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){docked=null;}
        var changed=new List<ulong>();
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established||claim.Station is not {} station)continue;
            if(station.SiteServed&&docked!=station.SiteMarketId)
            {
                station.SiteGoneUnix=now;changed.Add(claim.SystemAddress);
                OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.site.retired","A new client run: the construction site gives way to the port.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress)});
            }
            if(station.HubServed&&docked!=claim.Depot?.MarketId&&(station.HubDepartureUnix is {} departure?now>=departure:now>=station.OperationalUnix!.Value)
                &&Retire(claim,station,now))
                changed.Add(claim.SystemAddress);
            // A finished secondary depot gives way to its facility (the same rule: never the one the save is docked at).
            foreach(var facility in claim.Facilities)
                if(facility.IsBuilt&&facility.DepotServed&&docked!=facility.Depot?.MarketId)
                {
                    RetireDepot(account,claim,facility,now,"client-start");changed.Add(claim.SystemAddress);
                }
        }
        return changed.Distinct().ToArray();
    }

    /// <summary>
    /// GET bodysite/state for a megaship hub of the commander (the client's 5 s tick polls a record whose departure state is behind its time bucket):
    /// the carrier reply shape (NativeCarrierManagement.HandleBodySite), arrival "success" and the departure's time-staged state ("cancelled" while none is
    /// scheduled: inactive for 0x346CA50). Null for any other body site, so the carrier handlers answer.
    /// </summary>
    internal NativeDataReply? HandleBodySite(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(!Enabled||path!=NativeCarrierManagement.BodySiteState||!query.TryGetValue("bodySiteId",out var text)
            ||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||query.GetValueOrDefault("instanceId")!="0")return null;
        if(Sites(account).FirstOrDefault(entry=>entry.Site.Megaship&&entry.Site.SiteId==id) is not {Site:{} site})return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var claim=account.NativeColonisation.ForMarket(site.MarketId);
        var state=claim?.Station?.HubDepartureUnix is {} at?NativeCarrierManagement.DepartureState(at,Clock()):"cancelled";
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.hub.bodysite.state","The megaship's instance state served.",
            new Dictionary<string,string?>{["bodySiteId"]=Number(id),["departure"]=state});
        var payload=new JsonObject{["bodySiteId"]=id,["instance"]=new JsonObject{["arrival"]=new JsonObject{["instance_id"]=0,["state"]="success"},
            ["departure"]=new JsonObject{["state"]=state}}};
        return NativeDataReply.Json(payload);
    }

    /// <summary>The systems of the commander's cancelled claims (candidate_filters.cleanup_systems); empty while the opt-in is off.</summary>
    internal IReadOnlyList<ulong> CleanupSystems(AccountState account)=>Enabled?account.NativeColonisation.CleanupSystems:[];

    /// <summary>The commander's established colony ports (slice 2); empty while the opt-in is off.</summary>
    internal IReadOnlyList<ColonyPortSite> Ports(AccountState account)
    {
        if(!Enabled)return [];
        var ports=new List<ColonyPortSite>();
        foreach(var claim in account.NativeColonisation.Claims)
            if(claim?.Valid()==true&&claim.Established&&claim.Station is {} station&&claim.Depot is {} depot)
                ports.Add(WithLevels(new(claim.SystemAddress,station.MarketId,station.Name,station.SystemName,claim.TemplateId,depot.BodyAddress,depot.DistanceLs,station.EstablishedUnix,
                    station.Faction,station.Government,station.Allegiance,station.Economy,station.Population)
                    // The document stamp also moves when the hub or the construction site left, so a client holding the copy with them refetches (also after a restart).
                    {Moved=Math.Max(Math.Max(Math.Max(claim.MarketMovedUnix??0,station.RenamedUnix??0),Math.Max(station.HubGoneUnix??0,station.SiteGoneUnix??0)),station.LiveryUnix??0),
                     Economies=PortEconomies(claim.SystemAddress,claim.TemplateId,depot.BodyAddress),
                     // The fitted livery (starport/owner/livery); its fit or removal time moves the document stamp (ColonyChange).
                     Livery=station.Livery,LiveryStamp=station.LiveryUnix??0},claim));
        return ports;
    }

    /// <summary>How long a port's computed economies are reused before the body data is read again (the host asks for the ports on every dispatch).</summary>
    internal const long PortEconomySeconds=60;
    private readonly Dictionary<(ulong System,string Template,ulong Body),(long At,IReadOnlyList<(string Economy,double Proportion)> Economies)> portEconomies=[];
    private readonly object portEconomyGate=new();

    /// <summary>
    /// The primary port's economies by its host body (<see cref="ColonyPortEconomy.Of"/>; docs/COLONISATION-LIBRARY-AUDIT.md section 3): the template's catalogue
    /// economy and the body the port orbits (the depot's frame body) from the galaxy store. Computed on read, nothing persisted, so an existing colony takes the
    /// rule (and newer body data) without a migration. No body data: Colony, as before.
    /// </summary>
    internal IReadOnlyList<(string Economy,double Proportion)> PortEconomies(ulong system,string templateId,ulong bodyAddress)
    {
        var key=(system,templateId,bodyAddress);var now=Clock();
        lock(portEconomyGate)if(portEconomies.TryGetValue(key,out var cached)&&now-cached.At is >=0 and <PortEconomySeconds)return cached.Economies;
        IReadOnlyList<Galaxy.GalaxyBody> bodies;
        try{bodies=Bodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){bodies=[];}
        var bodyId=(uint)(bodyAddress>>55);
        var host=bodies.FirstOrDefault(body=>body is not null&&body.BodyId==bodyId);
        var economies=ColonyPortEconomy.Of(Data()?.Templates.FirstOrDefault(value=>value.Id==templateId)?.MarketEconomy??"",host,bodies.Where(body=>body is not null).ToArray());
        lock(portEconomyGate)portEconomies[key]=(now,economies);
        return economies;
    }

    /// <summary>A finished Odyssey settlement's economies (<see cref="ColonySettlementProfile.Economies"/>): the port rule for its fixed-economy template
    /// on its host body, never below 1.0. A template the catalogue does not name (or no catalogue): empty, i.e. Colony as before.</summary>
    internal IReadOnlyList<(string Economy,double Proportion)> SettlementEconomies(ulong system,string templateId,ulong bodyAddress)
    {
        var computed=PortEconomies(system,templateId,bodyAddress);
        return computed.Count==1&&computed[0].Economy=="Colony"?[]:ColonySettlementProfile.Economies(computed);
    }

    /// <summary>
    /// Publication (docs/COLONISATION-PLAYABLE-SPEC.md section 9): every finished hub the commander is no longer docked at becomes the system's primary port. POLICY: never while
    /// docked at the hub, because the depot would disappear under the docked ship (the last delivery happens docked), so the first dispatch after undocking, a jump or a login
    /// publishes it. Idempotent. Returns the systems whose document changed (announced by the host). A new station id is minted (depots and ports never share an id, EVIDENCE).
    /// </summary>
    internal IReadOnlyList<ulong> Publish(AccountState account)
    {
        if(!Enabled||account.NativeSave is not {} save)return [];
        var ledger=account.NativeColonisation;
        if(ledger.Claims.Count==0)return [];
        ulong? docked;
        try{docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){return [];}
        var changed=new List<ulong>();
        foreach(var claim in ledger.Claims)
        {
            if(claim?.Valid()!=true||claim.State!=NativeColonyClaim.Complete||claim.Depot is not {} depot||docked==depot.MarketId)continue;
            if(claim.Station is not null)
            {
                // Already published, or a hand-edited Station that fails validation: never repaired silently (the hub stays served), reported once.
                if(claim.Station.Valid()!=true&&publishWarned.Add(claim.SystemAddress))OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.publish.invalid",
                    "A finished colony holds an invalid station record; the hub stays served.",new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress)});
                continue;
            }
            if(ledger.Serial is <0 or >NativeColonisationLedger.MaximumSerial
                ||NativeColonies.MarketId(account.NativeUserId,ledger.Serial) is var market&&ledger.Claims.Any(other=>other?.Depot?.MarketId==market||other?.Station?.MarketId==market))
            {
                if(publishWarned.Add(claim.SystemAddress))OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.publish.refused","No local market id is available for a finished colony.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["serial"]=Number((long)ledger.Serial)});
                continue;
            }
            var now=Clock();
            var template=Data()?.Templates.FirstOrDefault(value=>value.Id==claim.TemplateId);
            var faction=claim.SupportingFaction.Length>0?claim.SupportingFaction:StarsystemDocumentBuilder.UnaffiliatedFaction;
            var origin=Factions?.Invoke(claim.OriginSystem)?.FirstOrDefault(value=>value.Name==claim.SupportingFaction);
            var name=PortName(claim);
            var station=new NativeColonyStation
            {
                MarketId=market,Name=name,SystemName=SystemName?.Invoke(claim.SystemAddress)??"",EstablishedUnix=now,Faction=faction,
                Government=origin?.Government is {Length:>0} government?government:"democracy",Allegiance=origin?.Allegiance is {Length:>0} allegiance?allegiance:"independent",
                Economy=PortEconomy(template?.MarketEconomy??""),Population=template?.InitialPopulation is >0 and var population?population:5_000,
            };
            if(!station.Valid())
            {
                if(publishWarned.Add(claim.SystemAddress))OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.publish.refused","A finished colony failed validation.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress)});
                continue;
            }
            // The build period (docs/COLONISATION-PUBLISH-CRASH.md): the hub stays served (the commander is next to it; removing a live station's record crashed the
            // client, 2026-11-16) until its jump-out once the port is operational; megaship mode adds the construction site next to it.
            station.OperationalUnix=now+Math.Clamp(BuildDelaySeconds,0,MaximumBuildDelaySeconds);
            ledger.Serial++;
            if(Megaship&&ledger.Serial<=NativeColonisationLedger.MaximumSerial
                &&NativeColonies.MarketId(account.NativeUserId,ledger.Serial) is var site&&site!=market
                &&!ledger.Claims.Any(other=>other?.Depot?.MarketId==site||other?.Station?.MarketId==site||other?.Station?.SiteMarketId==site))
            {station.SiteMarketId=site;ledger.Serial++;}
            claim.Station=station;changed.Add(claim.SystemAddress);
            // The claim leaves the claimed digest for the established one: its STATUS_ESTABLISHED row is pushed (staged, sent after the commit). INFERRED: no
            // official establishment push was captured (COMPLETION-SPEC U4); the row is the established digest row (146,942 captured rows) and the client
            // upserts any non-FAILED row with a commander id (0x11A6C70), so the system's map entry moves to its established form without a digest refresh.
            Stage(account,claim);
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.publish.completed","A finished hub became the system's primary port.",
                new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=Number(market),["template"]=claim.TemplateId,["economy"]=station.Economy,
                    ["population"]=Number(station.Population),["faction"]=faction,["operationalUnix"]=Number(station.OperationalUnix!.Value),
                    ["site"]=station.SiteMarketId!=0?Number(station.SiteMarketId):null});
        }
        return changed;
    }

    /// <summary>Publication warnings already logged (per claim, in memory), so a refused colony logs once and not on every dispatch.</summary>
    private readonly HashSet<ulong> publishWarned=[];

    /// <summary>
    /// The primary port's name: the published station's, else the planned one (the persisted hub name without its "Orbital Construction Site: " prefix, POLICY
    /// "&lt;system&gt; Colony Hub"), else "Colony Hub". One source for <c>constructed_market_name</c> at completion and the station published later, so the fanfare names
    /// the port the document then serves. The persisted <see cref="NativeColonyDepot.Name"/> keeps the depot form whatever hub the host serves (megaship or depot).
    /// </summary>
    internal static string PortName(NativeColonyClaim claim)=>claim.Station?.Name is {Length:>0} published?published
        :PlannedName(claim.Depot!.Name) is {Length:>0 and <=128} planned?planned:"Colony Hub";

    /// <summary>The effort is done (every requirement provided): the one transition shared by the last delivery and the test aid.</summary>
    private static void Complete(NativeColonyClaim claim,long now){claim.State=NativeColonyClaim.Complete;claim.CompletedUnix=now;}

    /// <summary>"$market_effects_economy_HighTech;" → the pack economy name (<see cref="ColonyPortEconomy.PackEconomy"/>): every economy the market generator
    /// has a table for; Contraband → Service (EVIDENCE: captured Criminal outposts), an unknown token → Colony. The port's served economies come from its host
    /// body at read time (<see cref="PortEconomies"/>); this single value is the publication record and the fallback.</summary>
    internal static string PortEconomy(string token)=>ColonyPortEconomy.PackEconomy(token);

    /// <summary>POLICY slot model of the port's body: SlotsSpace 2 (the modal value of 11 young captured colonies); the primary port takes one of them.</summary>
    internal const int PortBodySlotsSpace=2,PortSlotsTaken=1;

    /// <summary>The established colony's colonisation/starsystem/info (EVIDENCE: 57 captured established replies, member order; slot and body counts POLICY: the initial body only; SlotsSpace 2,
    /// the modal value of 11 young colonies). Null for every other system.</summary>
    private NativeDataReply? ColonyInfo(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(method!="GET"||body.Length>0||!query.TryGetValue("systemaddress",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var address)
            ||address is 0 or >SystemMask||account.NativeColonisation.ForSystem(address) is not {Established:true,Depot:{} depot,Station:{} station} claim)return null;
        NativeProfileData.OwnCommander(account,query);
        if(Secondary||claim.Facilities.Count>0)return SecondaryInfo(account,claim);
        var key=Number(depot.BodyAddress);
        static JsonObject Pair(int space=0)=>new(){["planetary"]=0,["space"]=space};
        // The primary port counts. EVIDENCE (58 distinct captured established replies): taken slots = completed + active constructions in 58 of 58, and
        // construction slots = active constructions in 58 of 58; 46 of 58 count something, 40 of 58 at least one completed construction. Ours: one finished
        // space port, no construction under way, so 1 taken, 1 completed, 0 active on its body and system-wide. INFERRED: the port is counted on the hub's body
        // (the captured initial_station_body_address body showed a completed construction in only 23 of 57 replies, so official ports are not always there;
        // 12 of 58 replies count nothing at all, perhaps colonies older than the slot model).
        var result=new JsonObject
        {
            ["slots"]=new JsonObject{[key]=new JsonObject{["SlotsSpace"]=PortBodySlotsSpace,["SlotsPlanetary"]=0,["SlotsSpaceTaken"]=PortSlotsTaken,["SlotsPlanetaryTaken"]=0,
                ["SlotsSpaceConstruction"]=0,["SlotsPlanetaryConstruction"]=0}},
            ["system"]=new JsonObject
            {
                ["initial_station_body_address"]=depot.BodyAddress,["economy_points_available_by_economy_tier"]=PointsAvailable(claim),
                ["active_constructions"]=Pair(),["completed_constructions"]=Pair(PortSlotsTaken),
                ["bodies"]=new JsonObject{[key]=new JsonObject{["active_constructions"]=Pair(),["completed_constructions"]=Pair(PortSlotsTaken)}},
            },
            ["origin_system_address"]=Number(claim.OriginSystem),["origin_system_name"]=claim.OriginSystemName,["colonising_faction_id"]=Number(FactionId(claim)),
            ["markets"]=new JsonObject(),["next_demolition_time"]=NextDemolition(Clock()),["primary_port_market_id"]=station.MarketId,
        };
        return NativeDataReply.Json(result);
    }

    /// <summary>
    /// The first-station options the claim screen lists. EVIDENCE (capture full-20261113-212536, 4 of 4 replies byte-identical for 4 different
    /// systems): GET constructioneffort/initialconstructionoptions?systemaddress → 200 {"options":{key:{name, construction_type,
    /// PRIMARY_STARPORT_RECIPE_FILE, size, type, cost{points, economy_type}, award{points, economy_type}, system_score, restrictions, dev_name,
    /// template, category}}} with the 15 space templates that have a primaryStarportRecipe, in <see cref="FirstStations"/> order (the six outposts
    /// first; the catalogue walk lists them last). From the staged catalogue: name, construction_type, the recipe, type, cost and award (absent:
    /// both members null) and restrictions (restrictions_any_one_of; null → []). The rest is the captured constant table. A template the
    /// catalogue lacks is left out. No catalogue: null (the route stays unserved, nothing is invented).
    /// </summary>
    private NativeDataReply? InitialConstructionOptions(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        _=Address(query,"systemaddress");
        if(Data() is not {Templates.Count:>0} catalogue)return null;
        var options=new JsonObject();
        foreach(var (key,size,score,devName,templateName,category) in FirstStations)
        {
            if(catalogue.Templates.FirstOrDefault(value=>value.Id==key&&!value.Planetary&&value.PrimaryRecipe is not null) is not {} template)continue;
            static JsonObject Pair((long? Points,string? Economy)? value)=>new(){["points"]=value?.Points,["economy_type"]=value?.Economy};
            options[key]=new JsonObject
            {
                ["name"]=template.Name,["construction_type"]=template.ConstructionType,["PRIMARY_STARPORT_RECIPE_FILE"]=template.PrimaryRecipe,["size"]=size,["type"]="space",
                ["cost"]=Pair(template.Cost),["award"]=Pair(template.Award),["system_score"]=score,
                ["restrictions"]=new JsonArray((template.Restrictions??[]).Select(value=>(JsonNode?)JsonValue.Create(value)).ToArray()),
                ["dev_name"]=devName,["template"]=templateName,["category"]=category,
            };
        }
        return NativeDataReply.Json(new JsonObject{["options"]=options});
    }

    /// <summary>
    /// management/architect/colonised_systems. EVIDENCE (capture full-20261113-212536, 2 replies, each right after a claim, before its beacon):
    /// [{system_name, system_address (number), faction_name (the supporting faction), system_score 0}]; a cancelled claim was no longer listed
    /// (the read after the second claim held only that one); {} when the commander architects nothing (every earlier capture). POLICY: claimed,
    /// deployed, complete and established claims are listed, failed ones are not; system_score <see cref="SystemScore"/> (0 until established).
    /// </summary>
    private NativeDataReply Architect(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var rows=new JsonArray();
        foreach(var claim in account.NativeColonisation.Claims)
            if(claim?.Valid()==true&&!claim.IsFailed)
                rows.Add(new JsonObject
                {
                    ["system_name"]=SystemName?.Invoke(claim.SystemAddress) is {Length:>0} name?name:claim.Station?.SystemName??"",["system_address"]=claim.SystemAddress,
                    ["faction_name"]=claim.Established?claim.Station!.Faction:claim.SupportingFaction,["system_score"]=SystemScore(claim),
                });
        return rows.Count==0?new NativeDataReply(200,"{}"):NativeDataReply.Json(rows);
    }

    /// <summary>
    /// constructioneffort/getconstructionoptions?starsystem_address, the minimal valid reply (MEGASHIP-SPEC 2.4 and 3.7; COMPLETION-SPEC route 15). EVIDENCE (capture
    /// full-20261113-212536, 4 replies, one before a claim and three after): {"options":{primaryStarPortTemplateId, builtFacilities [],
    /// costIncreaseSusceptibleFacilities {template:points}, accumulatedEconomyPointsByEconomyTier {tier_2, tier_3}, unlockedFacilitiesByBodyAddress {body:{space,
    /// planet}}, lockedFacilities {space, planet, asteroid}, marketLinks {body:{template:{...}}}}}; primaryStarPortTemplateId "" before the beacon and the claim's
    /// template after it; tier_2 0 before and 1 after the beacon of an outpost claim (its catalogue award {1, tier_2}). Served for every system while the opt-in is
    /// on (the client also asked before any claim; 501 would be an error).
    /// POLICY: the commander's own live claim on the system names its template from the beacon on, and adds its template's catalogue award to the tier points
    /// (EVIDENCE timing: at the beacon, not at completion); builtFacilities stays [] (no element was ever captured); unlockedFacilitiesByBodyAddress,
    /// lockedFacilities and marketLinks are empty objects, because space/create and planetary/create (secondary construction, SECONDARY-SPEC) are not served:
    /// nothing is offered that the server would then refuse. The client reads every member null-safely (COMPLETION-SPEC 1).
    /// </summary>
    private NativeDataReply GetConstructionOptions(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var address=Address(query,"starsystem_address");
        var claim=account.NativeColonisation.ForSystem(address) is {State:not NativeColonyClaim.Claimed} live?live:null;
        if(Secondary&&claim is {Established:true}&&Data() is {Templates.Count:>0} catalogue)return SecondaryOptions(account,claim,catalogue);
        long tier2=0,tier3=0;
        if(claim is not null&&Data()?.Templates.FirstOrDefault(value=>value.Id==claim.TemplateId)?.Award is ({} points,{} economy))
        {
            if(economy=="tier_2")tier2+=points;else if(economy=="tier_3")tier3+=points;
        }
        var susceptible=new JsonObject();
        foreach(var (template,increase) in CostIncreaseSusceptible)susceptible[template]=increase;
        return NativeDataReply.Json(new JsonObject{["options"]=new JsonObject
        {
            ["primaryStarPortTemplateId"]=claim?.TemplateId??"",["builtFacilities"]=new JsonArray(),["costIncreaseSusceptibleFacilities"]=susceptible,
            ["accumulatedEconomyPointsByEconomyTier"]=new JsonObject{["tier_2"]=tier2,["tier_3"]=tier3},
            ["unlockedFacilitiesByBodyAddress"]=new JsonObject(),["lockedFacilities"]=new JsonObject(),["marketLinks"]=new JsonObject(),
        }});
    }

    /// <summary>EVIDENCE: costIncreaseSusceptibleFacilities, identical in all 4 captured getconstructionoptions replies (capture full-20261113-212536), in captured order.</summary>
    internal static readonly IReadOnlyList<(string Template,int Points)> CostIncreaseSusceptible=
    [
        ("Coriolis",3),("Coriolis_Dual",3),("Coriolis_Quad",3),("Asteroid_Station",3),("BernalSphere_IndustrialSmall",6),("ONeillOrbis_IndustrialSmall",6),
        ("ONeillCylinder_IndustrialSmall",6),("PlanetPortA",6),("PlanetPortB",6),("PlanetPortC",6),("PlanetPortD",6),("Dodec",6),("Dodec_Quint",6),("Dodec_Dec",6),
    ];

    /// <summary>
    /// constructioneffort/purchase (route string 0x56086E8) that names no ARX offer of the staged catalogue (<see cref="PurchaseToken"/>; the deployment token
    /// is the only purchase this host knows, docs/COLONISATION-ARX-STATION.md). Refused 409 with a clear message, never a guessed success shape. The request's
    /// contract is logged: method, each field's name with the kind of its value (number/text/empty, never the value: it may carry ids), the body's length and,
    /// for a JSON object body, its member names and value kinds.
    /// </summary>
    private static NativeDataException RefusePurchase(string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        static string Kind(string value)=>value.Length==0?"empty":value.All(char.IsAsciiDigit)?"number":"text";
        string members="";
        if(body.Length is >0 and <=MaximumBody)
            try
            {
                members=JsonNode.Parse(body) switch
                {
                    JsonObject root=>string.Join(",",root.Select(pair=>pair.Key+":"+(pair.Value?.GetValueKind().ToString().ToLowerInvariant()??"null"))),
                    JsonArray array=>"array["+array.Count.ToString(CultureInfo.InvariantCulture)+"]",
                    _=>"scalar",
                };
            }
            catch(JsonException){members="(non-json)";}
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.purchase.refused","An ARX construction purchase names no ARX offer of the staged catalogue; refused.",
            new Dictionary<string,string?>
            {
                ["method"]=method,["fields"]=string.Join(",",query.Where(pair=>pair.Key!="cmdrId").OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>pair.Key+":"+Kind(pair.Value))),
                ["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture),["bodyMembers"]=members,
            });
        return new(409,"This ARX purchase is not available on this private server.");
    }

    /// <summary>colonised_systems.system_score (an integer, 0x118C3C0): 0 until the colony is established (EVIDENCE: 0 in both captured replies after a claim); then
    /// POLICY (COMPLETION-SPEC 3.2; the value after completion was never captured, U9) the primary port's system_score of initialconstructionoptions (3 outposts,
    /// 8 Coriolis, 15 tier-3 ports, <see cref="FirstStations"/>), else 0.</summary>
    internal static int SystemScore(NativeColonyClaim claim)=>claim.Established&&FirstStations.FirstOrDefault(row=>row.Key==claim.TemplateId) is {Key:not null} row?row.SystemScore:0;

    /// <summary>EVIDENCE (capture full-20261113-212536, initialconstructionoptions, 4 of 4 replies): the first-station keys in the served order with the
    /// members the catalogue does not carry. Copied as values only; no captured file is shipped.</summary>
    internal static readonly IReadOnlyList<(string Key,string Size,int SystemScore,string DevName,string Template,string Category)> FirstStations=
    [
        ("Outpost_Commercial_001","M",3,"OutpostCommercial","OutpostCommercial001","stationOutpostCommercial"),
        ("Outpost_Industrial_001","M",3,"OutpostIndustrial","OutpostIndustrial001","stationOutpostIndustrial"),
        ("Outpost_Criminal_001","M",3,"OutpostCriminal","OutpostCriminal001","stationOutpostCriminal"),
        ("Outpost_Civilian_001","M",3,"OutpostCivilian","OutpostCivilian001","stationOutpostCivilian"),
        ("Outpost_Scientific_001","M",3,"OutpostScientific","OutpostScientific001","stationOutpostScientific"),
        ("Outpost_Military_001","M",3,"OutpostMilitary","OutpostMilitary001","stationOutpostMilitary"),
        ("Coriolis","L",8,"Coriolis","Coriolis","stationCoriolis"),
        ("Coriolis_Dual","L",8,"Coriolis_Dual","Coriolis_Dual","stationCoriolis"),
        ("Coriolis_Quad","L",8,"Coriolis_Quad","Coriolis_Quad","stationCoriolis"),
        ("BernalSphere_IndustrialSmall","L",15,"BernalSphere_IndustrialSmall","BernalSphere_IndustrialSmall","stationOcellus"),
        ("ONeillOrbis_IndustrialSmall","L",15,"ONeillOrbis_IndustrialSmall","ONeillOrbis_IndustrialSmall","stationOrbis"),
        ("ONeillCylinder_IndustrialSmall","L",15,"ONeillCylinder_IndustrialSmall","ONeillCylinder_IndustrialSmall","stationOrbis"),
        ("Dodec","L",15,"Dodec","Dodec","stationDodec"),
        ("Dodec_Quint","L",15,"Dodec_Quint","Dodec_Quint","stationDodec"),
        ("Dodec_Dec","L",15,"Dodec_Dec","Dodec_Dec","stationDodec"),
    ];

    /// <summary>EVIDENCE: next_demolition_time is the coming Thursday 07:00 UTC (64 of 64 replies on three successive Thursdays).</summary>
    internal static long NextDemolition(long now)
    {
        var day=DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        var thursday=new DateTimeOffset(day.Date.AddHours(7),TimeSpan.Zero);
        while(thursday.DayOfWeek!=DayOfWeek.Thursday||thursday.ToUnixTimeSeconds()<=now)thursday=thursday.AddDays(1);
        return thursday.ToUnixTimeSeconds();
    }

    /// <summary>The supporting faction's id as the colony's own document lists it (the id the info reply and status must agree on), else the claim's recorded one, else 0.</summary>
    private ulong FactionId(NativeColonyClaim claim)=>Factions?.Invoke(claim.SystemAddress)?.FirstOrDefault(faction=>faction.Name==claim.Station?.Faction)?.Id??claim.SupportingFactionId;

    /// <summary>The commander's own row(s) of colonisation/galaxydigest_*_part: served as the page right after the synthetic pages (nothing else moves). Claimed digest: a claim not yet
    /// established (STATUS_INITIAL / STATUS_DEPLOYED, EVIDENCE members and rules, spec section 9); established digest: an established colony (STATUS_ESTABLISHED). A colony is in exactly one digest. Null: not this page.</summary>
    internal NativeDataReply? OwnDigest(AccountState account,string path,IReadOnlyDictionary<string,string> query,int pages)
    {
        if(!Enabled||path is not(NativeSyntheticPlayers.Claimed or NativeSyntheticPlayers.Established))return null;
        var page=query.TryGetValue("pageNumber",out var text)&&int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:0;
        if(page!=pages)return null;
        var established=path==NativeSyntheticPlayers.Established;
        var name=account.NativeSave?.Profile.Name??"";
        var rows=new JsonArray();
        foreach(var claim in account.NativeColonisation.Claims)
            if(claim?.Valid()==true&&!claim.IsFailed&&claim.Established==established)rows.Add(DigestRow(claim,account.NativeUserId,name));
        return rows.Count==0?null:new NativeDataReply(200,rows.ToJsonString());
    }

    /// <summary>EVIDENCE (capture full-20261113-212536, the commander's INITIAL, DEPLOYED and FAILED colonisationUpdate rows; REPORT #41): both deadlines count from the
    /// claim, not the beacon, and never move: the beacon drop = claim + 86,400 s, the first station = claim + 28 days (2,419,200 s). The digest/push rows carry
    /// them (the client builds its own deadline mails from them, COMPLETION-SPEC T2b) and <see cref="Expire"/> enforces them: one source for both.</summary>
    internal const long BeaconDeadlineSeconds=86_400,ConstructionDeadlineSeconds=28*86_400;
    internal static long BeaconDeadline(NativeColonyClaim claim)=>claim.ClaimedUnix+BeaconDeadlineSeconds;
    internal static long ConstructionDeadline(NativeColonyClaim claim)=>claim.ClaimedUnix+ConstructionDeadlineSeconds;
    /// <summary>The deadline in force: a claim waiting for its beacon has the beacon deadline, a deployed hub the construction deadline; a complete, established or
    /// failed claim has none (a finished hub never fails).</summary>
    internal static long? Deadline(NativeColonyClaim claim)=>claim.State switch
        {NativeColonyClaim.Claimed=>BeaconDeadline(claim),NativeColonyClaim.Deployed=>ConstructionDeadline(claim),_=>null};
    /// <summary>The claim's deadline has passed (COMPLETION-SPEC step 6: now &gt; deadline).</summary>
    internal static bool Overdue(NativeColonyClaim claim,long now)=>Deadline(claim) is {} deadline&&now>deadline;

    /// <summary>
    /// Deadline failure, evaluated lazily at the start of every data call (like <see cref="Publish"/>; COMPLETION-SPEC T2b/T7, step 6). An open claim past its
    /// deadline fails the way a cancel does: STATUS_FAILED pushed now and again <see cref="CleanupPushSeconds"/> later with the beacon gone (<see cref="Observe"/>),
    /// the hub (megaship or depot) and its beacon object leave the documents, the system enters cleanup_systems, and nothing is refunded (the claim cost and the
    /// delivered cargo are lost). The client writes its own notification from the row (its deadline mail disappears with the row; INFERRED from 0x11AC4E0).
    /// POLICY: a deployed hub whose deadline passes while the commander is docked at it fails at the first dispatch after undocking (the megaship never vanishes
    /// under a docked ship, the publication rule); meanwhile its status reads "failed" (the client's failed flag, 0x11A34D0: the Failed notification and the
    /// journal's ConstructionFailed) and contributions are refused. Returns the systems whose served document changed. Never throws for a single claim.
    /// </summary>
    internal IReadOnlyList<ulong> Expire(AccountState account)
    {
        if(!Enabled||account.NativeSave is not {} save||account.NativeColonisation.Claims.Count==0)return [];
        ulong? docked;
        try{docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){return [];}
        var now=Clock();
        var changed=new List<ulong>();
        foreach(var claim in account.NativeColonisation.Claims.ToArray())
        {
            if(claim?.Valid()!=true)continue;
            // TEST scale (RequirementScale below 1): a deployed hub whose deliveries already cover the scaled bill (made before the switch was set) completes here,
            // as the last delivery would; otherwise the client reads the bill as done while every further contribution is refused as fully provided.
            if(claim.State==NativeColonyClaim.Deployed&&RequirementScale<1m&&!Overdue(claim,now)&&Provided(claim.Depot!))
            {
                Complete(claim,now);
                OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.testscale.completed",
                    "Colonisation test scale: the hub's deliveries cover the scaled requirement; the construction is complete.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=Number(claim.Depot!.MarketId),
                        ["scale"]=RequirementScale.ToString(CultureInfo.InvariantCulture)});
                continue;
            }
            if(!Overdue(claim,now))continue;
            if(claim.State==NativeColonyClaim.Deployed&&docked==claim.Depot!.MarketId)
            {
                if(expiryDeferred.Add(claim.SystemAddress))OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.expire.deferred",
                    "A colonisation hub's deadline passed while the commander is docked at it; it fails after undocking.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["deadline"]=Number(ConstructionDeadline(claim))});
                continue;
            }
            var reason=claim.State==NativeColonyClaim.Claimed?NativeColonyClaim.BeaconTimeout:NativeColonyClaim.ConstructionTimeout;
            var deadline=Deadline(claim)!.Value;
            if(Fail(account,claim,now,reason))changed.Add(claim.SystemAddress);
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.expire.completed","A colonisation claim missed its deadline and failed; no refund, the system is in cleanup.",
                new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["reason"]=reason,["deadline"]=Number(deadline),["late"]=Number(now-deadline),
                    ["hubRemoved"]=changed.Contains(claim.SystemAddress)?"true":"false"});
        }
        return changed;
    }
    /// <summary>Deferred expiries already logged (per system, in memory).</summary>
    private readonly HashSet<ulong> expiryDeferred=[];

    /// <summary>The one failure transition (cancel and both deadlines): failed now, the first STATUS_FAILED row staged. True when a hub had been deployed (its system's
    /// served document changes).</summary>
    private bool Fail(AccountState account,NativeColonyClaim claim,long now,string reason)
    {
        var hub=claim.Depot?.CreatedUnix>0;
        claim.State=NativeColonyClaim.Failed;claim.FailedUnix=now;claim.FailReason=reason;
        Stage(account,claim);
        return hub;
    }

    /// <summary>The claim's 13-member row (digests and the colonisationUpdate push). A failed claim (EVIDENCE, the two captured STATUS_FAILED pushes):
    /// status_updated = the cancel, deadlines unchanged, no megaship, has_inprogress_construction_slots 1, beacon_body_site_ua kept on the first push
    /// and null on the second (<paramref name="beaconGone"/>).</summary>
    internal static JsonObject DigestRow(NativeColonyClaim claim,uint commander,string architect,bool beaconGone=false)
    {
        var depot=claim.Depot!;
        var established=claim.Established;var initial=claim.State==NativeColonyClaim.Claimed;var failed=claim.IsFailed;
        var updated=established?claim.Station!.EstablishedUnix:initial?claim.ClaimedUnix:failed?claim.FailedUnix!.Value:claim.DeployedUnix??depot.CreatedUnix;
        var noShip=established||initial||failed;
        return new JsonObject
        {
            ["commander_id"]=commander,["architect_name"]=architect,["starsystem_address"]=claim.SystemAddress,
            ["status"]=established?"STATUS_ESTABLISHED":initial?"STATUS_INITIAL":failed?"STATUS_FAILED":"STATUS_DEPLOYED",["status_updated"]=updated,
            ["beacon_body_site_ua"]=established||failed&&beaconGone?null:ColonyDepots.UniversalAddress(depot.BodyAddress,depot.Position),
            ["initial_station_body_address"]=established?0:depot.BodyAddress,
            // EVIDENCE: both deadlines count from the claim and never move (BeaconDeadlineSeconds); the same helpers decide Expire.
            ["initial_station_construction_timeout"]=established?null:ConstructionDeadline(claim),
            ["beacon_drop_timeout"]=established?null:BeaconDeadline(claim),
            ["colonisation_megaship_market_id"]=noShip?null:depot.MarketId,
            ["colonisation_megaship_arrival"]=noShip?null:depot.CreatedUnix+claim.ArrivalDelay,
            // An integer count, never a boolean (the client reads a number and tests it against 0). Established: the port body's free slots (POLICY, COMPLETION-SPEC
            // step 4, the info reply's SlotsSpace - SlotsSpaceTaken); earlier states: 1 (EVIDENCE, the commander's captured INITIAL/DEPLOYED/FAILED rows).
            ["has_unused_construction_slots"]=established?PortBodySlotsSpace-PortSlotsTaken:1,["has_inprogress_construction_slots"]=!established&&!initial?1:0,
        };
    }

    /// <summary>TEST server only switch (settings registry, default off, needs <see cref="OptInVariable"/>): "1" enables the chat test aids <c>/colony fill</c> and
    /// <c>/colony expire</c>. The live server never sets it, so the aids are unreachable there whatever EDO_COLONISATION says.</summary>
    internal const string TestAidVariable="EDO_COLONISATION_TESTAID";
    /// <summary>The chat test aids answer (<see cref="TestAidVariable"/>); false: they refuse and change nothing.</summary>
    internal bool TestAid{get;set;}
    internal static bool TestAidFromEnvironment()=>Environment.GetEnvironmentVariable(TestAidVariable)?.Trim()=="1";

    /// <summary>TEST server only switch (internal, owner request 2026-11-16; spec section 10.1): a decimal in (0, 1] that multiplies every construction's required
    /// tonnage while the test aids are on (<see cref="TestAid"/>), each row rounded up to at least 1 t. Absent, invalid or out of range: 1 (unchanged).</summary>
    internal const string TestScaleVariable="EDO_COLONISATION_TESTSCALE";
    /// <summary>The parsed <see cref="TestScaleVariable"/> (1 by default); in force only through <see cref="RequirementScale"/>.</summary>
    internal decimal TestScale{get;set;}=1;
    internal static decimal TestScaleFromEnvironment()=>ParseTestScale(Environment.GetEnvironmentVariable(TestScaleVariable));
    internal static decimal ParseTestScale(string? text)=>decimal.TryParse(text?.Trim(),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var value)
        &&value>0m&&value<=1m?value:1m;
    /// <summary>The requirement scale in force: <see cref="TestScale"/> while the opt-in and the test aids are on, else 1 (the live server).</summary>
    internal decimal RequirementScale=>Enabled&&TestAid?TestScale:1m;
    /// <summary>One requirement row under <paramref name="scale"/>: unchanged at 1, else rounded up to at least 1 t (decimal: 0.07 x 100 is exactly 7).</summary>
    internal static long ScaledRequirement(long required,decimal scale)=>scale>=1m?required:Math.Max(1L,(long)Math.Ceiling(required*scale));
    /// <summary>The hub's bill in requirement order under <see cref="RequirementScale"/>, applied at read time: the stored requirement never changes, so an
    /// existing hub shrinks with the switch and returns to its full bill without it. Delivered amounts stay as delivered.</summary>
    private IEnumerable<(string Symbol,long Required)> Bill(NativeColonyDepot depot)
    {
        var scale=RequirementScale;
        return depot.Required.Select(row=>(row.Key,ScaledRequirement(row.Value,scale)));
    }
    /// <summary>Every row of the scaled bill is provided (<see cref="NativeColonyDepot.Done"/> under <see cref="RequirementScale"/>).</summary>
    private bool Provided(NativeColonyDepot depot)=>depot.Required.Count>0&&Bill(depot).All(row=>depot.Provided.GetValueOrDefault(row.Symbol)>=row.Required);

    private static string TestAidOff()=>TerminalLanguage.Tr("Тестовые команды колонизации есть только на тестовом сервере.","The colonisation test commands are available on the test server only.");

    /// <summary>
    /// TEST server test aid (a primary port needs tens of thousands of tons; spec section 10.1): "/colony fill" marks the commander's deployed hub as fully provided,
    /// through the same completion transition as the last delivery. Opt-in and <see cref="TestAid"/> only, logged; no credits or cargo move. Null: the opt-in is off
    /// (the line stays an unknown command). The reply is a player-visible mail in the game's language.
    /// </summary>
    internal string? FillHub(AccountState account)
    {
        if(!Enabled)return null;
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        if(!TestAid)return TestAidOff();
        if(TestFacility(account) is {} secondary)return FillFacility(secondary.Claim,secondary.Facility);
        var claim=account.NativeColonisation.Open;
        if(claim?.Depot is not {CreatedUnix:>0} depot)return TerminalLanguage.Tr("Нет развёрнутого узла колонизации, который можно заполнить.","No deployed colonisation hub to fill.");
        if(Overdue(claim,Clock()))return TerminalLanguage.Tr("Срок строительства этого узла истёк; заполнить его нельзя.","This hub's construction deadline has passed; it cannot be filled.");
        ProvideAll(claim,null,Clock());
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.testaid.filled","Colonisation test aid: the hub was filled.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=Number(depot.MarketId)});
        return TerminalLanguage.Tr("Строительство узла колонизации завершено. Если вы пристыкованы к нему, откройте вклад в строительство, затем отстыкуйтесь: станция появится.",
            "The colony hub's construction is complete. If you are docked at it, open the construction contribution screen, then undock: the station appears.");
    }

    /// <summary>
    /// TEST server test aid for the failure path: "/colony expire" moves the commander's open claim back in time so its deadline in force (24 h before the beacon,
    /// 28 days after it) passed one second ago; the next data call fails it the way the deadline does (<see cref="Expire"/>), after the undock when docked at the
    /// hub. Opt-in and <see cref="TestAid"/> only, logged. Null: the opt-in is off.
    /// </summary>
    internal string? ExpireHub(AccountState account)
    {
        if(!Enabled)return null;
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        if(!TestAid)return TestAidOff();
        var claim=account.NativeColonisation.Open;
        if(claim is null||Deadline(claim) is not {} deadline)return TerminalLanguage.Tr("Нет открытой заявки на колонизацию.","No open colonisation claim.");
        var now=Clock();
        var shift=deadline-now+1;
        if(shift>0)
        {
            claim.ClaimedUnix-=shift;
            if(claim.DeployedUnix is {} deployed)claim.DeployedUnix=deployed-shift;
            if(claim.Depot is {CreatedUnix:>0} depot)depot.CreatedUnix-=shift;
        }
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.testaid.expired","Colonisation test aid: the open claim's deadline was moved into the past.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["state"]=claim.State,["shift"]=Number(Math.Max(shift,0))});
        return TerminalLanguage.Tr("Срок заявки истёк. Она провалится при следующем действии (у узла — после отстыковки).",
            "The claim's deadline has passed. It fails at your next action (at the hub: after you undock).");
    }

    /// <summary>
    /// TEST server test aid for the hauling path (owner request 2026-11-16): "/colony stock" puts what the commander's deployed hub still needs into the
    /// personal fleet carrier's internal cargo hold (<see cref="NativeOwnedCarrier.CargoHold"/>), so the commander hauls it from the carrier to the hub and
    /// delivers it normally. Per commodity: scaled bill (<see cref="Bill"/>) - provided - already in the hold - already in the current ship. When the carrier's
    /// orderable space (<see cref="NativeCarrierManagement.OrderableSpace"/>, the delivery orders keep their space) holds less than all of it, the space is
    /// shared out in proportion to each commodity's need (<see cref="Apportion"/>), so one carrier load carries every commodity; a commodity that would need a
    /// new hold row past the row bound gets none and its share goes to the others. Under the test scale (<see cref="RequirementScale"/> below 1) the hold
    /// rows of the hub's commodities are first trimmed to what the scaled bill still needs (goods stocked for the full bill would otherwise fill the hold).
    /// What does not fit is reported; running it again after a delivery stocks the rest. The hold is offered to the commander in the carrier's own
    /// commodity market only while the test aids are on (NativeMarketServices hold sale). Opt-in and <see cref="TestAid"/> only, logged; no credits move.
    /// Null: the opt-in is off.
    /// </summary>
    internal string? StockCarrier(AccountState account)
    {
        if(!Enabled)return null;
        using var language=TerminalLanguage.Scope(NativeGameLanguage.Of(account));
        if(!TestAid)return TestAidOff();
        // Every construction still under way takes the aid at once (owner report 2026-11-17: with two secondary builds the second one got only the goods
        // the first had not already put in the hold, because the hold was counted against one build): every unbuilt secondary facility of an established
        // colony, plus the open claim's hub while it is neither complete nor overdue. The bills are summed per commodity, then compared with ship + hold.
        var builds=new List<(NativeColonyClaim Claim,NativeColonyDepot Depot)>();
        foreach(var colony in account.NativeColonisation.Claims.Where(claim=>claim?.Valid()==true&&claim.Established))
            foreach(var facility in colony.Facilities.Where(facility=>!facility.IsBuilt&&facility.Depot is {CreatedUnix:>0}))
                if(!Provided(facility.Depot!))builds.Add((colony,facility.Depot!));
        if(account.NativeColonisation.Open is {Depot:{CreatedUnix:>0} hub} openClaim&&openClaim.State!=NativeColonyClaim.Complete&&!Provided(hub)&&!Overdue(openClaim,Clock()))
            builds.Add((openClaim,hub));
        if(builds.Count==0)return TerminalLanguage.Tr("Нет строек колонизации, которым ещё нужны товары.","No colonisation construction still needs goods.");
        var (claim,depot)=builds[0];
        if(NativeCarrierManagement.OrderCarrier(account) is not {} carrier)
            return TerminalLanguage.Tr("У вас нет собственного флотоносца.","You have no fleet carrier of your own.");
        var ship=account.NativeSave is {} save?save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId):null;
        long InShip(string symbol)=>ship?.Cargo.Where(row=>!NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,symbol,StringComparison.OrdinalIgnoreCase)).Sum(row=>(long)row.Quantity)??0;
        long InHold(ulong id)=>carrier.CargoHold?.FirstOrDefault(row=>row.Id==id)?.Quantity??0;
        var scaled=RequirementScale<1m;
        var trimmed=new List<(string Name,long Tonnes)>();var unknown=new List<string>();
        var outstanding=new List<(string Symbol,ulong Id,long Need)>();
        var bills=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);var order=new List<string>();
        foreach(var (_,build) in builds)
            foreach(var (symbol,required) in Bill(build))
            {
                var left=Math.Max(0,required-build.Provided.GetValueOrDefault(symbol));
                if(!bills.ContainsKey(symbol)){bills[symbol]=0;order.Add(symbol);}
                bills[symbol]+=left;
            }
        foreach(var symbol in order)
        {
            var open=bills[symbol];
            if(CommodityId(symbol) is not {} id)
            {
                if(open>0)unknown.Add(symbol);
                continue;
            }
            // Still needed after what the ship already carries (never below 0).
            var need=Math.Max(0,open-InShip(symbol));
            if(scaled&&InHold(id) is var held&&held>need)
            {
                RemoveFromHold(carrier,id,(int)(held-need));
                trimmed.Add((symbol,held-need));
            }
            need-=InHold(id);
            if(need>0)outstanding.Add((symbol,id,need));
        }
        // The row bound: a commodity without a hold row gets one only while rows are free (bill order); the rest of the space goes to the others.
        var freeRows=NativeCarrierStock.MaximumRows-(carrier.CargoHold?.Count??0);
        var stockable=new bool[outstanding.Count];
        for(var index=0;index<outstanding.Count;index++)
            stockable[index]=carrier.CargoHold?.Any(stock=>stock.Id==outstanding[index].Id)==true||freeRows-->0;
        var rowless=stockable.Count(can=>!can);
        var space=(long)NativeCarrierManagement.OrderableSpace(carrier);
        var shares=Apportion(outstanding.Select((row,index)=>stockable[index]?row.Need:0).ToArray(),space);
        var stocked=new List<(string Name,long Tonnes)>();var missing=new List<(string Name,long Tonnes)>();
        for(var index=0;index<outstanding.Count;index++)
        {
            var (symbol,id,need)=outstanding[index];var take=shares[index];
            if(take>0){NativeCarrierManagement.AddToHold(carrier,id,(int)take);space-=take;stocked.Add((symbol,take));}
            if(need>take)missing.Add((symbol,need-take));
        }
        if(stocked.Count>0||trimmed.Count>0)carrier.ModifiedUnix=Math.Max(Clock(),carrier.ModifiedUnix+1);
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.testaid.stocked","Colonisation test aid: the hub's outstanding goods were put into the carrier's cargo hold.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=string.Join(",",builds.Select(build=>Number(build.Depot.MarketId))),["carrierMarket"]=Number(carrier.MarketId),
                ["stocked"]=string.Join(",",stocked.Select(row=>row.Name+"="+Number(row.Tonnes))),["missing"]=string.Join(",",missing.Select(row=>row.Name+"="+Number(row.Tonnes))),
                ["trimmed"]=string.Join(",",trimmed.Select(row=>row.Name+"="+Number(row.Tonnes))),["unknown"]=string.Join(",",unknown),["freeAfter"]=Number(space),
                ["rowless"]=Number(rowless),["scale"]=RequirementScale.ToString(CultureInfo.InvariantCulture)});
        static string Rows(IEnumerable<(string Name,long Tonnes)> rows)=>string.Join("\n",rows.Select(row=>"  "+row.Name+": "+row.Tonnes.ToString("N0",CultureInfo.InvariantCulture)+" t"));
        var text=new StringBuilder();
        if(trimmed.Count>0)
            text.Append(TerminalLanguage.Tr("Из трюма флотоносца убрано то, что сверх уменьшенной тестовой потребности узла:\n",
                    "Removed from the carrier's cargo hold (more than the hub's reduced test requirement needs):\n"))
                .Append(Rows(trimmed)).Append("\n\n");
        if(stocked.Count>0)
            text.Append(TerminalLanguage.Tr("В трюм вашего флотоносца "+carrier.Callsign+" загружено:\n","Loaded into your fleet carrier "+carrier.Callsign+"'s cargo hold:\n"))
                .Append(Rows(stocked)).Append("\n\n")
                .Append(TerminalLanguage.Tr("Пристыкуйтесь к флотоносцу и откройте его товарный рынок: груз продаётся вам по "+HoldPriceText+" кр/т. Затем доставьте его на узел.",
                    "Dock at the carrier and open its commodity market: the goods sell to you at "+HoldPriceText+" Cr/t. Then deliver them to the hub."));
        else if(missing.Count==0&&unknown.Count==0)
            text.Append(TerminalLanguage.Tr("Всё, что ещё нужно узлу, уже есть в трюме флотоносца или в вашем корабле.","Everything the hub still needs is already in the carrier's hold or your ship."));
        else if(space>0&&rowless>0)
            text.Append(TerminalLanguage.Tr("В трюме флотоносца нет свободных строк для новых товаров.","The carrier's cargo hold has no free row for another commodity."));
        else text.Append(TerminalLanguage.Tr("В трюме флотоносца нет свободного места.","The carrier's cargo hold has no free space."));
        if(missing.Count>0)
            text.Append("\n\n").Append(TerminalLanguage.Tr("Не поместилось (повторите команду после доставки):\n","Did not fit (run the command again after a delivery):\n")).Append(Rows(missing));
        if(unknown.Count>0)
            text.Append("\n\n").Append(TerminalLanguage.Tr("Неизвестные товары (не загружены): ","Unknown commodities (not loaded): ")).Append(string.Join(", ",unknown));
        return text.ToString();
    }

    /// <summary>
    /// Shares <paramref name="space"/> tonnes out over <paramref name="needs"/> (the /colony stock load): everything when it fits; otherwise each need gets
    /// floor(space x need / total) and the tonnes the rounding left go one each to the largest remainders (ties: the earlier row). Every share is at most its
    /// need and the shares sum to min(space, total). Non-positive needs get 0.
    /// </summary>
    internal static long[] Apportion(IReadOnlyList<long> needs,long space)
    {
        var shares=new long[needs.Count];
        long total=0;
        foreach(var need in needs)if(need>0)total=checked(total+need);
        if(space<=0||total<=0)return shares;
        if(total<=space)
        {
            for(var index=0;index<needs.Count;index++)shares[index]=Math.Max(0,needs[index]);
            return shares;
        }
        var remainders=new Int128[needs.Count];
        long given=0;
        for(var index=0;index<needs.Count;index++)
        {
            if(needs[index]<=0)continue;
            var product=(Int128)space*needs[index];
            shares[index]=(long)(product/total);remainders[index]=product%total;given+=shares[index];
        }
        // space < total, so every floor share is below its need: one more tonne never passes it, and fewer tonnes are left than positive needs.
        foreach(var index in Enumerable.Range(0,needs.Count).Where(index=>needs[index]>0).OrderByDescending(index=>remainders[index]).ThenBy(index=>index).Take((int)(space-given)))
            shares[index]++;
        return shares;
    }

    /// <summary>Takes <paramref name="tonnes"/> of commodity <paramref name="id"/> out of the carrier's cargo hold (an emptied row is dropped; an empty hold is null,
    /// as <see cref="NativeCarrierStock.Valid"/> refuses an empty list).</summary>
    private static void RemoveFromHold(NativeOwnedCarrier carrier,ulong id,int tonnes)
    {
        if(carrier.CargoHold is not {} rows)return;
        var index=rows.FindIndex(row=>row.Id==id);
        if(index<0)return;
        rows[index].Quantity-=Math.Min(tonnes,rows[index].Quantity);
        if(rows[index].Quantity<=0)rows.RemoveAt(index);
        carrier.CargoHold=rows.Count>0?rows:null;
    }
    /// <summary>The unit price of the hold sale (NativeMarketServices): a nominal credit, as the market refuses a zero price.</summary>
    internal const long HoldUnitPrice=1;
    private static readonly string HoldPriceText=HoldUnitPrice.ToString(CultureInfo.InvariantCulture);
    /// <summary>The client commodity id of a depot symbol (the bundled commodity table's name, case-insensitive), or null.</summary>
    internal static uint? CommodityId(string symbol)=>EconomyReference.BundledNative.Values.Where(info=>string.Equals(info.Name,symbol,StringComparison.OrdinalIgnoreCase))
        .Select(info=>(uint?)info.Id).Min();

    private NativeDataReply Claim(AccountState account,string method,IReadOnlyDictionary<string,string> query)
    {
        Writing(method);
        NativeCombatServices.RequireAlive(account);
        var save=NativeStationModel.Current(account);
        var docked=NativeStationModel.RequireDockedAt(save,Id(query,"market_id"));
        var target=Address(query,"starsystem_address");
        var origin=save.Profile.CurrentSystem;
        var ledger=account.NativeColonisation;var now=Clock();
        var templateText=query.GetValueOrDefault("template_id");
        var quoted=query.GetValueOrDefault("cost_to_colonise");
        NativeDataException Refuse(string reason,string message)
        {
            OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.claim.refused",message,new Dictionary<string,string?>
            {
                ["reason"]=reason,["target"]=Number(target),["origin"]=Number(origin),["market"]=Number(docked),["template"]=templateText,["quotedCost"]=quoted,
                ["credits"]=Number(save.Snapshot.Credits),
            });
            return new(409,message);
        }
        if(ledger.ForSystem(target) is {} prior)
        {
            if(prior.State==NativeColonyClaim.Claimed&&prior.OriginMarket==docked&&now-prior.ClaimedUnix is >=0 and <=ReplaySeconds)
            {
                OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.claim.replay","Colonisation claim repeated; answered without a second debit.",
                    new Dictionary<string,string?>{["target"]=Number(target),["credits"]=Number(save.Snapshot.Credits)});
                return ClaimReply(save.Snapshot.Credits,prior);
            }
            throw Refuse("claimed","This system is already claimed by the commander.");
        }
        // POLICY (owner: the claim cost is a non-refundable deposit): a cancelled claim leaves its system in cleanup (EVIDENCE: candidate_filters listed it
        // from the cancel on), and the commander cannot claim it again. 409 like every other claim refusal; how long official cleanup lasts is not captured.
        if(ledger.Cleanup(target) is not null)throw Refuse("cleanup","This system is in cleanup after a cancelled colonisation claim.");
        // EDO_COLONISATION_CARRIER (NativeColonisationCarrier.cs): at the commander's own carrier the uninhabited system it is parked in may be
        // claimed too (the Claimable check below still refuses a system with stations).
        var carrier=ClaimCarrier(account,docked);
        if(target==origin&&carrier is null)throw Refuse("current-system","The commander's current system cannot be claimed.");
        if(ledger.Open is not null)throw Refuse("open-claim","The commander already holds an open colonisation claim.");
        if(Claimable?.Invoke(target)!=true)throw Refuse("not-claimable","This system has stations or is unknown to the private server.");
        if(PermitLocked?.Invoke(account,target)==true)throw Refuse("permit","This system needs a permit.");
        double carrierDistance=double.NaN;var carrierVerified=false;var radius=0;
        if(carrier is not null)
        {
            if(carrier.SystemAddress!=origin)throw Refuse("carrier-system","The commander's carrier is not in the commander's current system.");
            radius=NativeAuxiliaryServices.ServedClaimRadius();
            if(CarrierRange(carrier,target,radius,out carrierDistance,out carrierVerified) is {} reason)
                throw Refuse(reason,reason=="carrier-range"?"This system is out of colonisation range of the carrier.":"The carrier's or the system's position is unknown.");
        }
        if(Data() is not {} catalogue)throw Refuse("catalogue","The colonisation catalogue is not staged.");
        var template=templateText is {Length:>0}?catalogue.Templates.FirstOrDefault(value=>value.Id==templateText)
            :catalogue.Templates.FirstOrDefault(value=>!value.Planetary&&value.PrimaryRecipe=="Outpost");
        if(template is not {Planetary:false,PrimaryRecipe:{} recipeName}||!catalogue.Recipes.TryGetValue(recipeName,out var recipe)||recipe.Count==0)
            throw Refuse("template","The requested template cannot be a first (primary) station.");
        var delivery=carrier is null?DeliveryAt(0):CarrierDelivery(account,carrier);
        var cost=delivery.Cost;
        if(carrier is not null&&quoted is {Length:>0}&&quoted!=Number(cost))
            throw Refuse("price","The carrier delivery price has changed. Reopen the colonisation contact.");
        var after=save.Snapshot.Credits-cost;
        if(after<0)throw Refuse("credits","Insufficient credits for a colonisation claim.");
        if(ledger.Serial is <0 or >NativeColonisationLedger.MaximumSerial)throw Refuse("identity","No local colony identity is available for this commander.");
        // Bounded history: invalid entries leave first, then the oldest failed (cancelled) claims (their systems leave cleanup); a hub (deployed or
        // complete) is a world object and is never dropped.
        while(ledger.Claims.Count>=NativeColonisationLedger.MaximumClaims&&ledger.Claims.FindIndex(claim=>claim?.Valid()!=true) is var stale and >=0)
            ledger.Claims.RemoveAt(stale);
        while(ledger.Claims.Count>=NativeColonisationLedger.MaximumClaims&&ledger.Claims.Where(claim=>claim!.IsFailed).MinBy(claim=>claim!.FailedUnix) is {} oldest)
            ledger.Claims.Remove(oldest);
        if(ledger.Claims.Count>=NativeColonisationLedger.MaximumClaims)throw Refuse("ledger-full","The colonisation ledger is full.");
        var marketId=NativeColonies.MarketId(account.NativeUserId,ledger.Serial);
        if(ledger.Claims.Any(claim=>claim?.Depot?.MarketId==marketId))throw Refuse("identity","The local colony market id is taken.");
        var (body,position)=Pose?.Invoke(marketId,target) is {} anchor&&(anchor.Body&SystemMask)==target&&anchor.Position is {Length:3}&&anchor.Position.All(double.IsFinite)
            ?anchor:(target,NativeColonies.FallbackPosition(marketId));
        var originSystem=systems(origin);
        // A carrier claim has no supporting faction (the carrier's hidden FleetCarrier faction must not become the colony's faction).
        var supporting=carrier is null?originSystem?.Market(docked)?.ControllingFaction??"":"";
        var originName=originSystem?.Name??(carrier is null?"":SystemName?.Invoke(origin)??"");
        var name=SystemName?.Invoke(target) is {Length:>0} known?known+" Colony Hub":"Colony Hub";
        var claim=new NativeColonyClaim
        {
            SystemAddress=target,State=NativeColonyClaim.Claimed,ClaimedUnix=now,OriginMarket=docked,OriginSystem=origin,OriginSystemName=originName,
            SupportingFaction=supporting,SupportingFactionId=supporting.Length>0?Factions?.Invoke(origin)?.FirstOrDefault(f=>f.Name==supporting)?.Id??0:0,
            TemplateId=template.Id,Recipe=recipeName,Cost=cost,CarrierFlightSeconds=carrier is null?0:delivery.Seconds,
            Depot=new NativeColonyDepot
            {
                MarketId=marketId,SiteId=(ulong)BodySiteFields.SyntheticSiteId(marketId),Name="Orbital Construction Site: "+name,BodyAddress=body,
                Position=position.Select(v=>Math.Round(v,5)).ToArray(),Rotation=[0,0,0],DistanceLs=Math.Round(Math.Sqrt(position.Sum(v=>v*v))/299_792_458.0,6),
                Required=recipe.ToDictionary(row=>row.Commodity,row=>row.Amount,StringComparer.Ordinal),
            },
        };
        if(!claim.Valid())throw Refuse("invalid","The planned colony failed validation.");
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=after}});
        NativeWallet.Record(account,after-save.Snapshot.Credits,NativeWallet.Other,"colonisation.claim","Колонизация: заявка на систему");
        ledger.Claims.Add(claim);ledger.Serial++;
        Stage(account,claim);
        var completed=new Dictionary<string,string?>
            {
                ["target"]=Number(target),["origin"]=Number(origin),["market"]=Number(docked),["template"]=template.Id,["recipe"]=recipeName,
                ["requestedTemplate"]=templateText,["quotedCost"]=quoted,["cost"]=Number(cost),["creditsBefore"]=Number(save.Snapshot.Credits),["creditsAfter"]=Number(after),
                ["hubMarket"]=Number(marketId),["hubBody"]=Number(body),["supportingFaction"]=supporting,["anchor"]=Pose is null?"none":body==target&&position.SequenceEqual(NativeColonies.FallbackPosition(marketId))?"fallback":"pose",
            };
        if(carrier is not null)
        {
            completed["carrier"]=Number(carrier.Id);completed["carrierDistanceLy"]=Ly(carrierDistance);
            completed["supplyDistanceLy"]=Ly(delivery.Distance);completed["flightSeconds"]=Number(delivery.Seconds);
            completed["carrierRange"]=carrierVerified?"verified":"boxel";completed["carrierRadiusLy"]=Number((ulong)radius);
        }
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.claim.completed","Colonisation claim bought; credits debited once.",completed);
        return ClaimReply(after,claim);
    }

    private static NativeDataReply ClaimReply(long credits,NativeColonyClaim claim)=>NativeDataReply.Json(new JsonObject
    {
        ["credits_after"]=credits,["body_site_universal_address"]=ColonyDepots.UniversalAddress(claim.Depot!.BodyAddress,claim.Depot.Position),
    });

    private NativeDataReply Deploy(AccountState account,string method,IReadOnlyDictionary<string,string> query)
    {
        Writing(method);
        var target=Address(query,"starsystem_address");
        var claim=account.NativeColonisation.ForSystem(target);
        var current=account.NativeSave?.Profile.CurrentSystem??0;
        NativeDataException Refuse(string reason,string message)
        {
            OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.beacon.refused",message,
                new Dictionary<string,string?>{["reason"]=reason,["target"]=Number(target),["current"]=Number(current),["state"]=claim?.State});
            return new(409,message);
        }
        if(claim is null)throw Refuse("no-claim","The commander holds no claim on this system.");
        if(claim.State!=NativeColonyClaim.Claimed)
        {
            if(claim.Depot!.CreatedUnix>0)
            {
                OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.beacon.replay","Colonisation beacon repeated; the hub already exists.",
                    new Dictionary<string,string?>{["target"]=Number(target),["state"]=claim.State});
                return BeaconReply();
            }
            throw Refuse("state","The claim is not waiting for its beacon.");
        }
        if(current!=target)throw Refuse("not-in-system","The beacon must be launched in the claimed system.");
        var now=Clock();
        // The beacon deadline (claim + 24 h): Expire fails such a claim at the start of the data call; this keeps the rule when the route runs alone.
        if(Overdue(claim,now))throw Refuse("deadline","The claim's beacon deadline has passed.");
        claim.State=NativeColonyClaim.Deployed;claim.DeployedUnix=now;claim.Depot!.CreatedUnix=now;
        Stage(account,claim);
        Changed=target;
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.beacon.deployed","Colonisation beacon launched; the construction hub is published.",
            new Dictionary<string,string?>{["target"]=Number(target),["hubMarket"]=Number(claim.Depot.MarketId),["hubSite"]=Number(claim.Depot.SiteId),
                ["hubBody"]=Number(claim.Depot.BodyAddress),["template"]=claim.TemplateId,["rows"]=Number(claim.Depot.Required.Count),
                ["units"]=Number(claim.Depot.Required.Values.Sum())});
        RedeemTokens(account,now);
        return BeaconReply();
    }

    /// <summary>EVIDENCE (capture full-20261113-212536 19:10:51Z, one reply): launchcolonisationbeacon answers {"change_timestamp":1}. The client does not parse it
    /// (C187); the same reply for a repeated beacon (POLICY).</summary>
    private static NativeDataReply BeaconReply()=>NativeDataReply.Json(new JsonObject{["change_timestamp"]=1});

    private NativeDataReply Deliver(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        Writing(method);
        NativeCombatServices.RequireAlive(account);
        var market=Id(query,"marketId");
        var save=NativeStationModel.Current(account);
        var effort=Effort(account,market);
        var claim=effort?.Claim;var facility=effort?.Facility;
        NativeDataException Refuse(int status,string reason,string message,string? commodity=null)
        {
            OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.contribute.refused",message,
                new Dictionary<string,string?>{["reason"]=reason,["market"]=Number(market),["state"]=claim?.State,["commodity"]=commodity,
                    ["autoComplete"]=query.GetValueOrDefault("autoComplete")});
            return new(status,message);
        }
        NativeStationModel.RequireDockedAt(save,market);
        if(claim is null||effort?.Depot is not {CreatedUnix:>0} depot)throw Refuse(404,"unknown-effort","This market is not one of the commander's construction efforts.");
        if(facility is null&&Megaship&&claim.CarrierFlightSeconds>ColonyDepots.ShipArrivalSeconds&&Clock()-depot.CreatedUnix<claim.ArrivalDelay)
            throw Refuse(409,"in-transit","The colonisation ship has not arrived yet.");
        if(facility is null?claim.State==NativeColonyClaim.Complete:facility.IsBuilt)throw Refuse(409,"complete","This construction effort is complete.");
        if(facility is null&&Overdue(claim,Clock()))throw Refuse(409,"deadline","This construction effort missed its deadline.");
        if(Contributions(body) is not {} rows)throw Refuse(400,"body","The contribution request has no readable contributions.");
        // Rows of one commodity are summed; the requested symbol matches a required one case-insensitively.
        var wanted=new List<(string Symbol,long Quantity)>();
        foreach(var (type,name,quantity) in rows)
        {
            var symbol=depot.Required.Keys.FirstOrDefault(key=>string.Equals(key,Bare(name),StringComparison.OrdinalIgnoreCase));
            if(symbol is null)throw Refuse(409,"commodity","This construction effort does not need that commodity.",name);
            if(quantity is <=0 or >MaximumAmount)throw Refuse(400,"quantity","Invalid contribution quantity.",name);
            var index=wanted.FindIndex(row=>row.Symbol==symbol);
            if(index<0)wanted.Add((symbol,quantity));else wanted[index]=(symbol,checked(wanted[index].Quantity+quantity));
            _=type;
        }
        var ship=NativeStationModel.CurrentShip(save);
        static bool Deliverable(NativeCargoSnapshot row,string symbol)=>!NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,symbol,StringComparison.OrdinalIgnoreCase);
        var moves=new List<(string Symbol,long Moved)>();
        foreach(var (symbol,quantity) in wanted)
        {
            var held=ship.Cargo.Where(row=>Deliverable(row,symbol)).Sum(row=>(long)row.Quantity);
            if(held<quantity)throw Refuse(409,"cargo","The ship holds less of that commodity than the contribution.",symbol);
            var moved=Math.Min(quantity,ScaledRequirement(depot.Required[symbol],RequirementScale)-depot.Provided.GetValueOrDefault(symbol));
            if(moved>0)moves.Add((symbol,moved));
        }
        if(moves.Count==0)throw Refuse(409,"provided","Every contributed commodity is already fully provided.");
        // Validate everything, then one commit of hold and credits (the market/trade save path), then the effort.
        var cargo=ship.Cargo.ToList();
        foreach(var (symbol,moved) in moves)
        {
            var remaining=moved;
            for(var index=0;index<cargo.Count&&remaining>0;)
            {
                var row=cargo[index];
                if(!Deliverable(row,symbol)||row.Quantity==0){index++;continue;}
                var take=Math.Min(row.Quantity,(uint)remaining);remaining-=take;
                var left=row.Quantity-take;
                if(left==0){cargo.RemoveAt(index);continue;}
                cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
                index++;
            }
        }
        var payout=moves.Sum(move=>checked(move.Moved*NativeColonies.CreditsPerUnit(move.Symbol)));
        var credits=checked(save.Snapshot.Credits+payout);
        NativeStationModel.Commit(account,NativeStationModel.WithShip(save,ship with{Cargo=cargo.ToArray()},credits));
        foreach(var (symbol,moved) in moves)depot.Provided[symbol]=depot.Provided.GetValueOrDefault(symbol)+moved;
        depot.Revision++;
        var now=Clock();
        if(Provided(depot))
        {
            if(facility is null)Complete(claim,now);else CompleteFacility(claim,facility,now);
        }
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.contribute.completed","Commodities delivered to a construction effort.",
            new Dictionary<string,string?>
            {
                ["market"]=Number(market),["moved"]=string.Join(",",moves.Select(move=>move.Symbol+"="+Number(move.Moved))),["payout"]=Number(payout),
                ["creditsAfter"]=Number(credits),["provided"]=Number(depot.Provided.Values.Sum()),["required"]=Number(Bill(depot).Sum(row=>row.Required)),
                ["state"]=facility?.State??claim.State,["autoComplete"]=query.GetValueOrDefault("autoComplete"),["facility"]=facility?.TemplateId,
                ["rowTypes"]=string.Join(",",rows.Select(row=>row.Type).Distinct(StringComparer.Ordinal)),
            });
        var heldBefore=ship.Cargo.Sum(row=>(long)row.Quantity);
        return NativeDataReply.Json(new JsonObject
        {
            ["constructionEffortProgress"]=facility is null?ColonyStatus(claim,account.NativeUserId):FacilityStatus(claim,facility,account.NativeUserId),
            ["cargo"]=ContributionCargo(account,NativeStationModel.CargoCapacity(ship),heldBefore,depot.Revision,now),
            ["credits"]=credits,["debt"]=save.Profile.Debt,["purchases"]=new JsonArray(),
        });
    }

    /// <summary>
    /// The contribute reply's hold object (EVIDENCE: 4 of 4 official contribute replies, capture full-20261113-212536 19:53:55-19:55:04Z):
    /// {capacity, qty, items, lock, ts{$date{$numberLong}}}. items are the hold rows AFTER the delivery in the official item shape
    /// (<see cref="NativeCargoDocuments"/>; the save has no xyz source, so it is omitted as everywhere else). EVIDENCE quirk, 4 of 4 samples:
    /// qty is the hold total BEFORE this delivery (1104/992/742/500 while the items summed 992/742/500/0), and ts is the server time of the
    /// previous hold change (the earlier purchase, then each earlier contribution; server clock = capture + 139 s), i.e. both describe the hold
    /// as it was before the call. Reproduced for qty. POLICY: ts is the reply time (the save keeps no hold-change stamp); lock is a stable
    /// synthetic 31-bit number per commander and effort revision (the official 31-bit values look random).
    /// </summary>
    private static JsonObject ContributionCargo(AccountState account,long capacity,long heldBefore,long revision,long now)
    {
        using var inventory=NativeMarketServices.Inventory(account);
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-colony-cargo-lock/"+account.NativeUserId.ToString(CultureInfo.InvariantCulture)+"/"+revision.ToString(CultureInfo.InvariantCulture)));
        return new JsonObject
        {
            ["capacity"]=capacity,["qty"]=heldBefore,["items"]=JsonNode.Parse(inventory.RootElement.GetRawText()),
            ["lock"]=(long)(BitConverter.ToUInt32(hash,0)&0x7FFF_FFFF),
            ["ts"]=new JsonObject{["$date"]=new JsonObject{["$numberLong"]=checked(now*1000).ToString(CultureInfo.InvariantCulture)}},
        };
    }

    /// <summary>
    /// claim/cancel. EVIDENCE (capture full-20261113-212536, 19:01:58Z): PUT claim/cancel?systemAddress → 200 {}; the balance did not move (owner
    /// confirmed: the 25,000,000 is a non-refundable deposit); the next candidate_filters listed the system in cleanup_systems. The older
    /// starsystem_address field is still read (POLICY). The claim stays in the ledger as failed (its hub, if deployed, leaves the documents);
    /// the commander cannot claim that system again (POLICY, <see cref="Claim"/>).
    /// </summary>
    private NativeDataReply Cancel(AccountState account,string method,IReadOnlyDictionary<string,string> query)
    {
        Writing(method);
        var ledger=account.NativeColonisation;
        var claim=ledger.Open;
        var named=query.TryGetValue("systemAddress",out var text)||query.TryGetValue("starsystem_address",out text)?text:null;
        if(claim is null||named is not null&&named!=Number(claim.SystemAddress))
        {
            OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.cancel.refused","No matching open colonisation claim.",
                new Dictionary<string,string?>{["open"]=claim is null?"none":Number(claim.SystemAddress),["named"]=named});
            throw new NativeDataException(409,"The commander holds no matching open colonisation claim.");
        }
        var now=Clock();
        var state=claim.State;
        if(Fail(account,claim,now,NativeColonyClaim.Cancelled))Changed=claim.SystemAddress;
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.cancel.completed","Colonisation claim cancelled; no refund, the system is in cleanup.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["state"]=state,["hubRemoved"]=Changed is null?"false":"true"});
        return NativeDataReply.Json(new JsonObject());
    }

    /// <summary>The 19-member status document of a hub (spec section 4.3; captured member order). The commander's own effort (EVIDENCE: 58 status and 4
    /// contribute replies of the own effort, capture full-20261113-212536) carries colonisation_claim_id and commander_id as numbers (null on every other
    /// commander's effort) and market_image <see cref="MarketImage"/>.</summary>
    internal JsonObject ColonyStatus(NativeColonyClaim claim,uint commander)
    {
        var depot=claim.Depot!;
        // The done value: INFERRED spelling. The client compares the status case-insensitively with "built" and "complete" (0x11A34D0, 0x118E510; either sets
        // the done flag, progress 1.0, every row provided = required); no completed effort was ever captured (127 STARTED/INPROGRESS replies), so the official
        // spelling is unknown (COMPLETION-SPEC U1). "COMPLETE" is kept (COMPLETION-SPEC step 1). STARTED/INPROGRESS are the captured values and mean "not done".
        var done=claim.State==NativeColonyClaim.Complete;
        // "failed" (the client's failed flag, case-insensitive, 0x11A34D0): a hub past its deadline whose failure waits for the docked commander to undock (Expire).
        var status=done?"COMPLETE":Overdue(claim,Clock())?"failed":depot.Provided.Values.Any(value=>value>0)?"INPROGRESS":"STARTED";
        var document=new JsonObject
        {
            ["colonisation_claim_id"]=ClaimId(depot),["body_address"]=Number(depot.BodyAddress),["place_order_id"]=0,
            ["required_resources"]=new JsonObject{["commodities"]=ColonyRows(depot,includeCredits:true)},["status"]=status,
            ["effort_market_id"]=depot.MarketId,["effort_body_site_id"]=depot.SiteId,["constructed_market_id"]=claim.Station?.MarketId??0,["constructed_body_site_id"]=0,
            ["constructed_place_template_id"]=claim.TemplateId,["market_image"]=MarketImage(claim.TemplateId),["starsystem_id"]=claim.SystemAddress,["commander_id"]=commander,
            ["effort_market_name"]=HubName(depot),["address"]=claim.SystemAddress,["starsystem_colonised_from_address"]=Number(claim.OriginSystem),
            ["starsystem_colonised_from_name"]=claim.OriginSystemName,["colonisation_supporting_faction"]=claim.Established?FactionId(claim):claim.SupportingFactionId,
            ["colonisation_supporting_faction_name"]=claim.SupportingFaction,
        };
        // EVIDENCE (survey of 127 captured STARTED/INPROGRESS status and contribute replies): constructed_market_name is never present before done. At done the
        // client's fanfare reads it as NewMarketName (0x11A34D0); when it is empty the client cuts effort_market_name after ':' instead, and the megaship name
        // "$EXT_PANEL_ColonisationShip; X" has no ':' (COMPLETION-SPEC 3.1), so it is REQUIRED then. POLICY: the planned port name, the same one Publish serves.
        // Member position: never captured; the client reads by name, so it follows the captured 19.
        if(done)document["constructed_market_name"]=PortName(claim);
        return document;
    }

    /// <summary>POLICY: the official claim id is a server serial (one sample, 6 digits); ours is the hub's offset in the local market band plus one, unique per
    /// commander and stable (the hub id never changes).</summary>
    internal static long ClaimId(NativeColonyDepot depot)=>(long)(depot.MarketId-NativeColonies.MarketBase)+1;

    /// <summary>
    /// INFERRED market_image: "Outpost_&lt;Kind&gt;_001" → "Outpost&lt;Kind&gt;_Schematic" (EVIDENCE for Industrial: the commander's own effort and another
    /// commander's; Scientific: another commander's; capture full-20261113-212536), "" for every other template (EVIDENCE "" for Coriolis, installations,
    /// settlements and planetary ports; the one Asteroid_Station showed "AsteroidBase_Schematic", not a first-station template).
    /// </summary>
    internal static string MarketImage(string template)=>Regex.Match(template,@"^Outpost_([A-Za-z]+)_001$") is {Success:true} match?"Outpost"+match.Groups[1].Value+"_Schematic":"";

    /// <summary>Rows in requirement order: required, provided, complete (only when fully provided; EVIDENCE 124/124), creditsPerUnit (status only). Required is the
    /// scaled bill (<see cref="Bill"/>); provided is shown at most at it (a delivery made before the test scale was set never reads as more than the bill).</summary>
    private JsonObject ColonyRows(NativeColonyDepot depot,bool includeCredits)
    {
        var rows=new JsonObject();
        foreach(var (symbol,required) in Bill(depot))
        {
            var provided=Math.Min(depot.Provided.GetValueOrDefault(symbol),required);
            var row=new JsonObject{["required"]=required,["provided"]=provided};
            if(provided>=required)row["complete"]=true;
            if(includeCredits)row["creditsPerUnit"]=NativeColonies.CreditsPerUnit(symbol);
            rows[symbol]=row;
        }
        return rows;
    }

    /// <summary>contributions rows (type, name, quantity) of a JSON body: an array, or a Frontier-style object keyed "0", "1", ...; null when
    /// the body holds none.</summary>
    internal static IReadOnlyList<(string Type,string Name,long Quantity)>? Contributions(byte[] body)
    {
        if(body.Length is 0 or >MaximumBody)return null;
        JsonNode? root;
        try{root=JsonNode.Parse(body);}
        catch(JsonException){return null;}
        var container=root is JsonObject wrapper?wrapper["contributions"]:root;
        IEnumerable<JsonNode?> items=container switch{JsonArray array=>array,JsonObject keyed=>keyed.Select(pair=>pair.Value),_=>[]};
        var rows=new List<(string,string,long)>();
        foreach(var item in items)
        {
            if(item is not JsonObject row||rows.Count>=MaximumRows)return null;
            var name=Text(row["name"]);var type=Text(row["type"])??"";
            if(name is not {Length:>0 and <=128}||Quantity(row["quantity"]) is not {} quantity)return null;
            rows.Add((type.Length<=64?type:type[..64],name,quantity));
        }
        return rows.Count>0?rows:null;
        static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
        static long? Quantity(JsonNode? node)=>node is JsonValue value&&(value.TryGetValue<long>(out var number)
            ||value.TryGetValue<string>(out var text)&&long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out number))?number:null;
    }

    /// <summary>"$Steel_Name;" → "Steel"; other names unchanged.</summary>
    private static string Bare(string name)=>Symbol.Match(name) is {Success:true} match?match.Groups[1].Value:name.Trim();

    private static void Writing(string method){if(method is not("POST" or "PUT"))throw new NativeDataException(405,"Unsupported native endpoint method.");}
    private static ulong Id(IReadOnlyDictionary<string,string> query,string field)
        =>ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static ulong Address(IReadOnlyDictionary<string,string> query,string field)
        =>Id(query,field) is var value&&value<=SystemMask?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Logs one write request so a single live attempt recovers its contract (spec section 10): method, path, every field except the
    /// commander id, and the body's length and, for JSON, its text (commodity rows; no credentials travel in these routes).</summary>
    private static void Request(string path,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var text=body.Length is >0 and <=4096?Encoding.UTF8.GetString(body):"";
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.request",path[Prefix.Length..],new Dictionary<string,string?>
        {
            ["method"]=method,["fields"]=string.Join("&",query.Where(pair=>pair.Key!="cmdrId").OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>pair.Key+"="+pair.Value)),
            ["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture),["body"]=text.TrimStart().StartsWith('{')||text.TrimStart().StartsWith('[')?text:text.Length>0?"(non-json)":"",
        });
    }

    // ---- read model over the pack's depots (C177) --------------------------------------------------------------------------------------------

    private IEnumerable<(EconomyMarket Market,Template Template)> Efforts(SystemEconomy system)
    {
        var templates=Templates();
        if(templates is null)yield break;
        foreach(var market in system.Markets.Where(Active))
        {
            var candidates=templates.Where(t=>t.Planetary==market.IsSurface).ToArray();
            if(candidates.Length>0)yield return (market,candidates[(int)(market.MarketId%(ulong)candidates.Length)]);
        }
    }

    private static JsonObject Commodities(Template template,bool includeCredits)
    {
        var result=new JsonObject();
        foreach(var (commodity,amount) in template.Materials)
        {
            var row=new JsonObject{["required"]=amount,["provided"]=0};
            // Authored read-only policy. No admitted contribution/payment contract exists.
            if(includeCredits)row["creditsPerUnit"]=0;
            result[commodity]=row;
        }
        return result;
    }

    /// <param name="found">The market is a pack construction depot of the commander's current system (an effort the host knows).</param>
    private JsonObject StatusDocument(AccountState account,ulong marketId,out bool found)
    {
        found=false;
        // Captured member order/kinds. Unknown ownership, placement and backend identities
        // keep the existing empty-policy defaults rather than being derived from market IDs.
        var result=new JsonObject
        {
            ["colonisation_claim_id"]=null,["body_address"]="0",["place_order_id"]=0,
            ["required_resources"]=new JsonObject{["commodities"]=new JsonObject()},["status"]="STARTED",
            ["effort_market_id"]=marketId,["effort_body_site_id"]=0,["constructed_market_id"]=0,["constructed_body_site_id"]=0,
            ["constructed_place_template_id"]="",["market_image"]="",["starsystem_id"]=0,["commander_id"]=null,["effort_market_name"]="",
            ["address"]=0,["starsystem_colonised_from_address"]="0",["starsystem_colonised_from_name"]="",
            ["colonisation_supporting_faction"]=0,["colonisation_supporting_faction_name"]="",
        };
        if(account.NativeSave?.Profile.CurrentSystem is ulong address && address>0 && systems(address) is {} system)
            foreach(var (market,template) in Efforts(system))
                if(market.MarketId==marketId)
                {
                    result["required_resources"]!["commodities"]=Commodities(template,includeCredits:true);
                    result["effort_market_name"]=market.Name;
                    result["constructed_place_template_id"]=template.Id;
                    result["address"]=system.Address;
                    found=true;
                    break;
                }
        return result;
    }

    internal static bool Active(EconomyMarket market)=>market.Type.Contains("Construction Depot",StringComparison.OrdinalIgnoreCase)&&market.HasService("Construction Services")
        &&!NativeColonies.IsHub(market.MarketId);
    /// <summary>"Orbital Construction Site: Watson Beacon" → "Watson Beacon" (any "... Construction Site: " prefix); other names unchanged.</summary>
    internal static string PlannedName(string name)
    {
        const string marker="Construction Site: ";
        var index=name.IndexOf(marker,StringComparison.OrdinalIgnoreCase);
        return index<0||index+marker.Length>=name.Length?name:name[(index+marker.Length)..];
    }
    private IReadOnlyList<Template>? Templates()=>Data()?.Templates;
    private CatalogueData? Data()
    {
        if(references(Catalogue) is not {} document)return null;
        if(parsed is {} cached&&ReferenceEquals(cached.Payload,document.Payload))return cached.Data;
        CatalogueData data;
        try{data=ParseCatalogue(document.Payload);}
        catch(Exception error) when(error is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","colonisation","catalogue.invalid","The staged colonisation catalogue is unreadable; no construction effort is served.",exception:error);
            data=new([],new Dictionary<string,IReadOnlyList<(string,long)>>());
        }
        parsed=(document.Payload,data);
        return data;
    }
    /// <summary>Every option node with a "materials" object (captured tree: options → space|planet → category → children → template).</summary>
    internal static IReadOnlyList<Template> Parse(string payload)=>ParseCatalogue(payload).Templates;
    /// <summary>The templates and the primaryStarportRecipes bills (the first station's materials per recipe name).</summary>
    internal static CatalogueData ParseCatalogue(string payload)
    {
        var document=JsonNode.Parse(payload);
        var root=document?["options"] as JsonObject??throw new InvalidDataException("The colonisation catalogue has no options.");
        var templates=new List<Template>();
        foreach(var (kind,node) in root)
            if(kind is "space" or "planet"&&node is JsonObject branch)Walk(branch,kind=="planet",templates);
        var recipes=new Dictionary<string,IReadOnlyList<(string,long)>>(StringComparer.Ordinal);
        if(document!["primaryStarportRecipes"] is JsonObject bills)
            foreach(var (name,bill) in bills)
            {
                if(recipes.Count>=MaximumRecipes||name.Length is 0 or >64||bill is not JsonObject materials)throw new InvalidDataException("The colonisation catalogue holds an invalid recipe.");
                recipes[name]=MaterialRows(materials);
            }
        var offers=new List<ArxOffer>();
        foreach(var (kind,node) in root)
            if(kind is "space" or "planet"&&node is JsonObject branch)Offers(branch,offers,0);
        return new(templates,recipes){Offers=offers};
    }
    /// <summary>
    /// Every category with a freeBuildSku string and a positive skuCost (captured: options.space.starport.children.dodec, FORC_FDEV_V_DODEC_BUILD_1000,
    /// 50,000). A malformed or out-of-bound offer is skipped, never fatal: the catalogue's templates stay served either way. A category whose children name
    /// no template (no "materials") offers nothing. A SKU listed twice keeps its first offer.
    /// </summary>
    private static void Offers(JsonObject node,List<ArxOffer> offers,int depth)
    {
        if(depth>8)return;
        foreach(var (_,child) in node)
        {
            if(child is not JsonObject item||item["materials"] is not null)continue;
            if(item["children"] is JsonObject children&&Bounded(item["freeBuildSku"]) is {Length:>0} sku&&NativeStoreServices.ValidSku(sku)
                &&item["skuCost"] is JsonValue cost&&cost.TryGetValue<int>(out var price)&&price is >0 and <=NativeArxLedger.MaximumBalance
                &&offers.Count<MaximumTemplates&&offers.All(offer=>offer.Sku!=sku))
            {
                var keys=children.Where(pair=>pair.Value is JsonObject leaf&&leaf["materials"] is JsonObject&&pair.Key.Length is >0 and <=128)
                    .Select(pair=>pair.Key).ToArray();
                if(keys.Length>0)offers.Add(new(sku,price,keys));
            }
            Offers(item,offers,depth+1);
        }
    }
    private static void Walk(JsonObject node,bool planetary,List<Template> templates)
    {
        foreach(var (key,child) in node)
        {
            if(child is not JsonObject item)continue;
            if(item["materials"] is JsonObject materials)
            {
                if(templates.Count>=MaximumTemplates)throw new InvalidDataException("The colonisation catalogue exceeds its bound.");
                templates.Add(new(key,planetary,MaterialRows(materials))
                {
                    PrimaryRecipe=item["primaryStarportRecipe"] is JsonValue recipe&&recipe.TryGetValue<string>(out var text)&&text.Length>0?text:null,
                    MarketEconomy=item["marketEffects"]?["marketEconomy"] is JsonValue economy&&economy.TryGetValue<string>(out var economyText)?economyText:"",
                    InitialPopulation=item["marketEffects"]?["initialPopulationIncrease"] is JsonValue increase&&increase.TryGetValue<long>(out var people)&&people is >0 and <=100_000_000_000?people:0,
                    SecurityChange=Delta(item["marketEffects"]?["securityChange"]),TechLevelChange=Delta(item["marketEffects"]?["techLevelChange"]),
                    WealthChange=Delta(item["marketEffects"]?["wealthChange"]),StandardOfLiving=Delta(item["marketEffects"]?["standardOfLiving"]),
                    DevelopmentLevel=Delta(item["marketEffects"]?["developmentLevel"]),MaxPopulation=MaximumPopulation(item["marketEffects"]?["maxPopulationIncrease"]),
                    EconomyInfluence=Bounded(item["marketEffects"]?["economyInfluence"]),
                    Name=Bounded(item["name"]),ConstructionType=Bounded(item["construction_type"]),Cost=Points(item["cost"]),Award=Points(item["award"]),
                    Restrictions=item["restrictions_any_one_of"] is JsonArray any&&any.Count<=MaximumMaterials?any.Select(Bounded).Where(value=>value.Length>0).ToArray():null,
                });
            }
            else Walk(item,planetary,templates);
        }
    }
    /// <summary>A marketEffects level delta: null, absent or not a number reads as 0; a number outside [-<see cref="MaximumDelta"/>, <see cref="MaximumDelta"/>]
    /// rejects the catalogue (the other bound checks' rule); a fraction is rounded (the staged catalogue holds whole numbers, VERIFIED).</summary>
    private static int Delta(JsonNode? node)
    {
        if(node is not JsonValue value||!value.TryGetValue<double>(out var number))return 0;
        if(!double.IsFinite(number)||Math.Abs(number)>MaximumDelta)throw new InvalidDataException("The colonisation catalogue holds an invalid market effect.");
        return (int)Math.Round(number,MidpointRounding.AwayFromZero);
    }
    /// <summary>maxPopulationIncrease: null, absent or not a number reads as 0; a number outside [0, 1e11] rejects the catalogue.</summary>
    private static long MaximumPopulation(JsonNode? node)
    {
        if(node is not JsonValue value||!value.TryGetValue<double>(out var number))return 0;
        if(!double.IsFinite(number)||number is <0 or >100_000_000_000)throw new InvalidDataException("The colonisation catalogue holds an invalid market effect.");
        return (long)Math.Round(number,MidpointRounding.AwayFromZero);
    }
    private static string Bounded(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)&&text.Length<=128?text:"";
    /// <summary>A catalogue {points, economy_type} object; null when absent. A member that is missing or out of bound reads as null.</summary>
    private static (long? Points,string? Economy)? Points(JsonNode? node)=>node is JsonObject value
        ?(value["points"] is JsonValue points&&points.TryGetValue<long>(out var number)&&number is >=0 and <=1000?number:null,
          Bounded(value["economy_type"]) is {Length:>0} economy?economy:null)
        :null;
    private static IReadOnlyList<(string,long)> MaterialRows(JsonObject materials)
    {
        if(materials.Count is 0 or >MaximumMaterials)throw new InvalidDataException("The colonisation catalogue exceeds its bound.");
        var rows=new List<(string,long)>();
        foreach(var (name,amount) in materials)
        {
            var match=Symbol.Match(name);
            if(!match.Success||amount is not JsonValue number||!number.TryGetValue<long>(out var value)||value is <=0 or >MaximumAmount)
                throw new InvalidDataException("The colonisation catalogue holds an invalid material.");
            rows.Add((match.Groups[1].Value,value));
        }
        return rows;
    }
}

/// <summary>Identity and price rules of colonisation hubs (docs/COLONISATION-PLAYABLE-SPEC.md sections 4.3 and 5).</summary>
internal static class NativeColonies
{
    /// <summary>LOCAL POLICY market id band 3,850,000,000 + (commander id mod 4096) × 1024 + serial: outside the client's fleet carrier band
    /// (<see cref="ClientCarrierMarketMin"/>) and every other band in use (NpcCarrierRoutes: real carriers 3.70–3.72e9, NPC 3.77e9, owned 3.78e9,
    /// synthetic 3.79e9, colonisation-era official stations ≥ 3.9e9).
    /// <para>Until 2026-11-16 the band started at <see cref="LegacyMarketBase"/> (3.76e9), inside the client's carrier band: the system map then took the
    /// colonisation ship for a fleet carrier, asked fleetcarrier/info for it, got 404 and stayed on "LOADING SYSTEM DATA". Saved ids of the old band are
    /// moved by <see cref="NativeSaveRepair"/> on store open (<see cref="Migrate"/>; the offset is kept, so serials and claim ids stay).</para></summary>
    internal const ulong MarketBase=3_850_000_000,MarketLimit=MarketBase+4096UL*1024;
    /// <summary>The previous band (3,760,000,000 + 4096 × 1024), read only by the store-open migration.</summary>
    internal const ulong LegacyMarketBase=3_760_000_000,LegacyMarketLimit=LegacyMarketBase+4096UL*1024;
    /// <summary>
    /// EVIDENCE (static, EliteDangerous64.exe 334925, RVA 0x3AE9BAE): the system map's market walk subtracts 3,700,000,000 from each market id of the
    /// current system and treats the market as a fleet carrier when the difference is at most 0x5572FFF (the constant's only uses are this loop): a
    /// market id in [<see cref="ClientCarrierMarketMin"/>, <see cref="ClientCarrierMarketLimit"/>) gets a carrier record and a fleetcarrier/info read.
    /// No market that is not a served carrier may use an id in this band.
    /// </summary>
    internal const ulong ClientCarrierMarketMin=3_700_000_000,ClientCarrierMarketLimit=ClientCarrierMarketMin+0x5573000UL;
    /// <summary>The end of the carrier market ids: the client's own band, the owned and NPC carriers in it, and the simulated players' carriers from 3,790,000,000.</summary>
    internal const ulong CarrierMarketLimit=3_800_000_000;
    /// <summary>A fleet carrier's market (real, NPC, owned or simulated), by its id band.</summary>
    internal static bool IsCarrierMarket(ulong market)=>market is >=ClientCarrierMarketMin and <CarrierMarketLimit;
    internal static ulong MarketId(uint commander,int serial)=>MarketBase+(commander%4096UL)*1024+(ulong)serial;
    internal static bool IsHub(ulong market)=>market is >=MarketBase and <MarketLimit;
    /// <summary>The id the hub's derived identities (megaship name, beacon object site id) are hashed from: the legacy-band equivalent of a current-band
    /// id, so a hub keeps its name and beacon id across the band move (ColonyDepots.ShipName, ColonyDepots.BeaconSiteId).</summary>
    internal static ulong IdentitySeed(ulong market)=>IsHub(market)?market-MarketBase+LegacyMarketBase:market;
    /// <summary>A market id of the legacy band moved to the same offset in the current band; any other id unchanged.</summary>
    internal static ulong Migrate(ulong market)=>market is >=LegacyMarketBase and <LegacyMarketLimit?market-LegacyMarketBase+MarketBase:market;
    /// <summary>
    /// A market id this host mints for colonisation (the current band, or the legacy band used before 2026-11-16): a hub, a construction site or a
    /// primary port. The host serves these itself from the colonisation ledger, so a station the galaxy store learned from a journal Docked or
    /// ApproachSettlement line under such an id is never a station of its own. 2026-11-16 live: the megaship was learned as a "SurfaceStation" under both
    /// ids, and the ghost rows outlived the hub (docs/COLONISATION-PUBLISH-CRASH.md).
    /// </summary>
    internal static bool IsColonyMarket(ulong market)=>IsHub(market)||market is >=LegacyMarketBase and <LegacyMarketLimit;

    /// <summary>POLICY anchor when the host knows none: the body-0 frame at a hashed 1.0–4.0 Gm (EVIDENCE: 3 of 12 captured space depots sit in
    /// the body-0 frame at 1.05–3.9 Gm).</summary>
    internal static double[] FallbackPosition(ulong market)
    {
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-colony-hub/"+market.ToString(CultureInfo.InvariantCulture)));
        double Unit(int at)=>BitConverter.ToUInt32(hash,at)/(double)uint.MaxValue;
        var z=Unit(0)*2-1;var angle=Unit(4)*2*Math.PI;var ring=Math.Sqrt(Math.Max(0,1-z*z));
        var magnitude=1.0e9+Unit(8)*3.0e9;
        return [Math.Round(magnitude*ring*Math.Cos(angle),5),Math.Round(magnitude*z,5),Math.Round(magnitude*ring*Math.Sin(angle),5)];
    }

    /// <summary>EVIDENCE: creditsPerUnit of every captured constructioneffort/status row (27 replies, 38 commodities, one value each; capture
    /// full-20261113-212536 added 7 more, one value each across its status replies, and matched every earlier one). A commodity outside the table is
    /// paid 0 (POLICY).</summary>
    private static readonly Dictionary<string,long> Rates=new(StringComparer.OrdinalIgnoreCase)
    {
        ["AgriculturalMedicines"]=1655,["Aluminium"]=3239,["AutoFabricators"]=4510,["BasicMedicines"]=865,["BattleWeapons"]=7850,["Beer"]=705,["BioReducingLichen"]=1589,["Biowaste"]=667,
        ["BuildingFabricators"]=2916,["CMMComposite"]=6788,["CeramicComposites"]=724,["CombatStabilisers"]=3731,["ComputerComponents"]=1112,
        ["Copper"]=1050,["CropHarvesters"]=2916,["EmergencyPowerCells"]=2916,["EvacuationShelter"]=865,["FoodCartridges"]=673,["FruitAndVegetables"]=865,
        ["GeologicalEquipment"]=2503,["Grain"]=740,["HazardousEnvironmentSuits"]=818,["InsulatingMembrane"]=11788,["LiquidOxygen"]=2260,["Liquor"]=1224,
        ["MedicalDiagnosticEquipment"]=3609,["MilitaryGradeFabrics"]=1412,["MuTomImager"]=7209,["NonLethalWeapons"]=2503,["Pesticides"]=818,["Polymers"]=682,
        ["PowerGenerators"]=3072,["ReactiveArmour"]=2769,["ResonatingSeparators"]=6788,["Robotics"]=2503,["Semiconductors"]=1526,["Steel"]=5057,["StructuralRegulators"]=2503,
        ["Superconductors"]=7657,["SurfaceStabilisers"]=1112,["SurvivalEquipment"]=1112,["TerrainEnrichmentSystems"]=5682,["Titanium"]=5360,["Water"]=662,["WaterPurifiers"]=849,
    };
    internal static long CreditsPerUnit(string symbol)=>Rates.GetValueOrDefault(symbol);
}
