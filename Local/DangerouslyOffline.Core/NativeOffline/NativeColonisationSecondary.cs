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
/// Secondary constructions of an established colony (docs/COLONISATION-SECONDARY-TEST-MATRIX.md): orbital installations and Odyssey surface settlements built
/// after the primary port. Behind <see cref="SecondaryVariable"/> (TEST only, off by default): off, nothing is offered and the create routes stay unserved,
/// exactly as before; facilities that already exist stay served either way.
/// <para>EVIDENCE for the wire: the create requests (builders 0x3412030 space, 0x34113C0 planetary; form text in the request body), the create reply
/// handlers (0x118EB00 space, 0x118E910 planetary: only the transport result is read unless autoComplete was sent), the options and info replies
/// (capture full-20261113-212536 and 72 established systems) and the served depot and facility entries (captured starsystem documents).</para>
/// </summary>
internal sealed partial class NativeColonisationServices
{
    internal const string SpaceCreate=Prefix+"constructioneffort/space/create",PlanetaryCreate=Prefix+"constructioneffort/planetary/create";
    /// <summary>TEST server switch (settings registry, internal, default off; needs <see cref="OptInVariable"/>): "1", "on" or "true" offers secondary
    /// constructions in an established colony of the commander and serves space/create and planetary/create.</summary>
    internal const string SecondaryVariable="EDO_COLONISATION_SECONDARY";
    /// <summary>Secondary constructions are offered and can be created (<see cref="SecondaryVariable"/>).</summary>
    internal bool Secondary{get;set;}
    internal static bool SecondaryFromEnvironment()=>Environment.GetEnvironmentVariable(SecondaryVariable)?.Trim().ToLowerInvariant() is "1" or "on" or "true";

    /// <summary>POLICY bounds of the slot model: bodies listed, and the surface position a planetary request may name (metres from the body centre).</summary>
    internal const int MaximumSlotBodies=40;
    /// <summary>The longest facility name (the depot name adds a 29-character prefix; the ledger keeps 128).</summary>
    internal const int MaximumFacilityName=96;
    private const double MinimumSurface=1.0e4,MaximumSurface=1.0e9;

    /// <summary>A construction effort of the commander: the claim's hub (<see cref="Facility"/> null) or a secondary construction's depot.</summary>
    internal readonly record struct ColonyEffort(NativeColonyClaim Claim,NativeColonyDepot Depot,NativeColonyFacility? Facility);

    /// <summary>The effort whose depot is <paramref name="market"/>: a live claim's hub, else a secondary depot of an established colony, else null.</summary>
    internal ColonyEffort? Effort(AccountState account,ulong market)
    {
        if(account.NativeColonisation.ForMarket(market) is {Depot:{} hub} claim)return new(claim,hub,null);
        foreach(var owner in account.NativeColonisation.Claims)
            if(owner?.Valid()==true&&owner.Established)
                foreach(var facility in owner.Facilities)
                    if(facility.Depot!.MarketId==market)return new(owner,facility.Depot,facility);
        return null;
    }

    // ---- the slot and point model ---------------------------------------------------------------------------------------------------------------

    /// <summary>One body of the slot model: capacities and what the host knows of the body (radius in metres, distance from the arrival star in ls, a star,
    /// the outer radius of its widest ring in metres).</summary>
    internal sealed record SlotBody(ulong Address,int Space,int Planetary,double? Radius,double? DistanceLs)
    {
        public bool Star{get;init;}
        public double? OuterRing{get;init;}
    }

    /// <summary>The bodies of a system as the galaxy store knows them (body packs and the players' journal Scans, client body indexes): class, radius,
    /// landable, temperature, atmosphere, volcanism, parents, rings. Null: only the commander's exploration ledger is read.</summary>
    internal Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>>? Bodies{get;set;}

    /// <summary>A landable body hotter than this has no surface slots. EVIDENCE: 10 of 10 landable bodies at 727 K and above have none; 272 of 272 at 673 K
    /// and below have at least one.</summary>
    internal const double MaximumSurfaceTemperature=700;

    /// <summary>
    /// Surface (planetary) slots of a body. EVIDENCE: 476 planets and moons of 58 established colonies (captured colonisation/starsystem/info slots joined with
    /// the public body data of the same systems): 0 for every body that is not landable (194 of 194) and for a landable one hotter than
    /// <see cref="MaximumSurfaceTemperature"/>; else a base by radius (below 1,500 km 1, below 3,600 km 2, below 5,900 km 3, else 4), plus 2 with an
    /// atmosphere, plus 1 with volcanism. The rule gives the captured value for 463 of 476 bodies (97 %) and is within 1 for 475. INFERRED: the thresholds are
    /// fitted, the 13 misses are all +1 or -1 (an unseen input, perhaps signals).
    /// </summary>
    internal static int PlanetarySlots(bool landable,double radius,double? temperature,bool atmosphere,bool volcanism)
    {
        if(!landable||!double.IsFinite(radius)||radius<=0||temperature>MaximumSurfaceTemperature)return 0;
        var kilometres=radius/1000;
        return (kilometres<1500?1:kilometres<3600?2:kilometres<5900?3:4)+(atmosphere?2:0)+(volcanism?1:0);
    }

    /// <summary>EVIDENCE: the captured space-slot counts (0, 1, 2, 3) of 110 stars, 311 planets and 165 moons of the same 58 colonies.</summary>
    private static readonly int[][] SpaceSlotCounts=[[5,43,35,27],[28,146,101,36],[34,83,41,7]];

    /// <summary>
    /// Orbital (space) slots of a body: 0..3. EVIDENCE (586 bodies): the count follows no body property the public data holds (class, radius, mass, gravity,
    /// rings, landable, orbit, rotation, parents, distance were all tried); only the mix differs between stars (mean 1.76), planets (1.47) and moons (1.13).
    /// INFERRED: the official count is drawn per body. Ours is drawn from the captured mix of the body's kind by a stable hash of its address, so a body
    /// keeps its count and a system has the official spread. <paramref name="kind"/>: 0 star, 1 planet, 2 moon. The hash is one quantile for every kind, so
    /// a body the host first knows as a planet and later as a moon (its parents arrive with a later scan) keeps its count or loses one, never jumps.
    /// </summary>
    internal static int SpaceSlots(ulong address,int kind)
    {
        var counts=SpaceSlotCounts[Math.Clamp(kind,0,2)];
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-colony-slots/"+address.ToString(CultureInfo.InvariantCulture)));
        var draw=(uint)((ulong)BitConverter.ToUInt32(hash,0)*(ulong)counts.Sum()>>32);
        for(var slots=0;slots<counts.Length;slots++)
        {
            if(draw<(uint)counts[slots])return slots;
            draw-=(uint)counts[slots];
        }
        return 1;
    }

    private static bool Named(string? value)=>value is {Length:>0}&&!value.Equals("None",StringComparison.OrdinalIgnoreCase)
        &&!value.StartsWith("No ",StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The slot model of a colony (<see cref="PlanetarySlots"/>, <see cref="SpaceSlots"/>): every star, planet and moon the host knows with a radius — the
    /// galaxy store's bodies (<see cref="Bodies"/>), then the commander's own scans (the exploration ledger: class and radius only, no Landable flag, so
    /// orbital slots only: surface slots need a body known to be landable, EVIDENCE 194 of 194 non-landable bodies have none). A body the host knows
    /// nothing about gets no slots: nothing can be placed there. The port's body always has room for the port (POLICY <see cref="PortBodySlotsSpace"/>
    /// when the host does not know it), and a body that already carries a construction is always listed with room for it. Ordered by body index, at most
    /// <see cref="MaximumSlotBodies"/> (the port's body and every body with a construction among them).
    /// </summary>
    internal IReadOnlyList<SlotBody> SlotBodies(AccountState account,NativeColonyClaim claim)
    {
        var port=claim.Depot!.BodyAddress;var system=claim.SystemAddress;
        var bodies=new Dictionary<ulong,SlotBody>();
        static double? Distance(double? value)=>value is {} ls&&double.IsFinite(ls)&&ls>=0?ls:null;
        IReadOnlyList<Galaxy.GalaxyBody> known=[];
        try{known=Bodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){known=[];}
        foreach(var body in known)
        {
            if(body is null||body.BodyId>511||body.Kind is not(NativeBodyKind.Star or NativeBodyKind.Planet)||body.Radius is not {} radius||!double.IsFinite(radius)||radius<=0)continue;
            var address=((ulong)body.BodyId<<55)|system;
            if(body.Kind==NativeBodyKind.Star)
            {
                if(radius<=NativeExplorationLedger.MaximumRadius)bodies[address]=new(address,SpaceSlots(address,0),0,radius,Distance(body.DistanceFromArrivalLS)){Star=true};
                continue;
            }
            if(radius is <MinimumSurface or >MaximumSurface)continue;
            var moon=body.Parents is {Count:>0} parents&&parents[0].Kind=="Planet";
            var landable=body.Landable==true;
            var ring=body.Rings?.Where(value=>value?.OuterRad is {} outer&&double.IsFinite(outer)&&outer>radius&&outer<=MaximumSurface*10).Select(value=>value.OuterRad).Max();
            bodies[address]=new(address,SpaceSlots(address,moon?2:1),
                PlanetarySlots(landable,radius,body.SurfaceTemperature,Named(body.AtmosphereType)||Named(body.Atmosphere),Named(body.Volcanism)),radius,
                Distance(body.DistanceFromArrivalLS)){OuterRing=ring};
        }
        foreach(var body in account.NativeExploration?.Systems?.FirstOrDefault(value=>value.SystemAddress==system)?.Physics??[])
        {
            if(body is null||(body.BodyAddress&SystemMask)!=system||bodies.ContainsKey(body.BodyAddress)||body.Radius is not {} radius||!double.IsFinite(radius)||radius<=0)continue;
            if(body.Kind==NativeBodyKind.Star&&radius<=NativeExplorationLedger.MaximumRadius)
                bodies[body.BodyAddress]=new(body.BodyAddress,SpaceSlots(body.BodyAddress,0),0,radius,Distance(body.DistanceLs)){Star=true};
            else if(body.Kind==NativeBodyKind.Planet&&radius is >=MinimumSurface and <=MaximumSurface)
                bodies[body.BodyAddress]=new(body.BodyAddress,SpaceSlots(body.BodyAddress,1),0,radius,Distance(body.DistanceLs));
        }
        // The port stands at its body: at least one space slot there; POLICY two when the host does not know the body.
        bodies[port]=bodies.TryGetValue(port,out var home)?home with{Space=Math.Max(home.Space,PortSlotsTaken)}:new(port,PortBodySlotsSpace,0,null,null);
        // A body that carries a construction stays listed with room for what stands there (its data may have changed since, or an earlier rule gave it).
        var built=claim.Facilities.Select(facility=>facility.Depot!.BodyAddress).ToHashSet();
        foreach(var address in built)
        {
            var (spaceTaken,_,planetTaken,_)=Usage(claim,address);
            bodies[address]=bodies.TryGetValue(address,out var known2)?known2 with{Space=Math.Max(known2.Space,spaceTaken),Planetary=Math.Max(known2.Planetary,planetTaken)}
                :new(address,spaceTaken,planetTaken,null,null);
        }
        // The port's body and the bodies with constructions survive the bound; then the lowest body indexes.
        return bodies.Values.OrderBy(body=>body.Address!=port&&!built.Contains(body.Address)).ThenBy(body=>body.Address>>55).Take(MaximumSlotBodies)
            .OrderBy(body=>body.Address>>55).ToArray();
    }

    /// <summary>(taken, under construction) per kind on <paramref name="body"/>. EVIDENCE (SECONDARY-SPEC 3, 37 of 37 body rows): taken = completed + active,
    /// construction = active; the primary port is a completed space construction on its body.</summary>
    private static (int SpaceTaken,int SpaceActive,int PlanetTaken,int PlanetActive) Usage(NativeColonyClaim claim,ulong body)
    {
        var here=claim.Facilities.Where(facility=>facility.Depot!.BodyAddress==body).ToArray();
        var port=body==claim.Depot!.BodyAddress?PortSlotsTaken:0;
        return (port+here.Count(facility=>!facility.Planetary),here.Count(facility=>!facility.Planetary&&!facility.IsBuilt),
            here.Count(facility=>facility.Planetary),here.Count(facility=>facility.Planetary&&!facility.IsBuilt));
    }

    /// <summary>
    /// The colony's construction points. EVIDENCE: the primary port's catalogue award is in the budget from the beacon on (tier_2 1 after an outpost's beacon).
    /// POLICY (never captured): a secondary construction's cost is spent when it is created and its award arrives when it is completed; never below 0.
    /// </summary>
    internal (long Tier2,long Tier3) Points(NativeColonyClaim claim,CatalogueData catalogue)
    {
        long tier2=0,tier3=0;
        void Add((long? Points,string? Economy)? value,int sign)
        {
            if(value is not ({} points,{} economy))return;
            if(economy=="tier_2")tier2+=sign*points;else if(economy=="tier_3")tier3+=sign*points;
        }
        Template? Find(string id)=>catalogue.Templates.FirstOrDefault(value=>value.Id==id);
        Add(Find(claim.TemplateId)?.Award,1);
        foreach(var facility in claim.Facilities)
        {
            var template=catalogue.Templates.FirstOrDefault(value=>value.Id==facility.TemplateId&&value.Planetary==facility.Planetary);
            Add(template?.Cost,-1);
            if(facility.IsBuilt)Add(template?.Award,1);
        }
        return (Math.Max(0,tier2),Math.Max(0,tier3));
    }

    /// <summary>EVIDENCE (client 334925, info reader 0x11A1900): <c>system.max_concurrent_constructions</c> is read with the default 5 and no captured reply
    /// carries the member.</summary>
    internal const int MaximumConcurrent=5;

    /// <summary>
    /// <c>system.economy_points_available_by_economy_tier</c> of colonisation/starsystem/info: the two numbers of the architect panel's "SYSTEM CONSTRUCTION
    /// POINTS". EVIDENCE (client 334925, info reader 0x11A1900): the member is optional; when present the client reads its <c>tier_2</c> and <c>tier_3</c>
    /// numbers (default 0). Every captured reply (72 systems, all other commanders' colonies) holds <c>{}</c>, which reads as 0 and 0; TEST 2026-11-17: the
    /// owner's panel showed 0 and 0 after a finished tier-1 installation because the host sent <c>{}</c> too. INFERRED: the architect's own reply carries
    /// the budget that getconstructionoptions calls accumulatedEconomyPointsByEconomyTier. Without a staged catalogue: <c>{}</c>, as before.
    /// </summary>
    private JsonObject PointsAvailable(NativeColonyClaim claim)
    {
        if(Data() is not {Templates.Count:>0} catalogue)return new JsonObject();
        var (tier2,tier3)=Points(claim,catalogue);
        return new JsonObject{["tier_2"]=tier2,["tier_3"]=tier3};
    }

    /// <summary>The template's lock state. EVIDENCE (206 captured locked rows): has_enough_economy_points = available[tier] >= required. POLICY: a
    /// prerequisite is met by any finished construction of the colony, the primary port included.</summary>
    private static (bool Affordable,bool Prerequisite) Lock(NativeColonyClaim claim,Template template,(long Tier2,long Tier3) points)
    {
        var affordable=template.Cost is not ({} cost,{} economy)||(economy=="tier_3"?points.Tier3:points.Tier2)>=cost;
        var prerequisite=template.Restrictions is not {Count:>0} any
            ||any.Any(id=>id==claim.TemplateId||claim.Facilities.Any(facility=>facility.IsBuilt&&facility.TemplateId==id));
        return (affordable,prerequisite);
    }

    /// <summary>A template this host can build and serve finished (<see cref="ColonyDepots.FacilityShape"/>): nothing else is offered, so nothing offered is refused.</summary>
    private static bool Supported(Template template)=>ColonyDepots.FacilityShape(template.Id,template.Planetary) is not null;

    // ---- the reads -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// colonisation/starsystem/info of an established colony with the slot model (<see cref="SlotBodies"/>); the captured member order of
    /// <see cref="ColonyInfo"/>. EVIDENCE (72 established systems): slots and system.bodies carry the same body keys (58 of 72), markets {} and
    /// economy_points_available_by_economy_tier {} in every reply.
    /// </summary>
    private NativeDataReply SecondaryInfo(AccountState account,NativeColonyClaim claim)
    {
        var depot=claim.Depot!;var station=claim.Station!;
        static JsonObject Pair(int planetary,int space)=>new(){["planetary"]=planetary,["space"]=space};
        var slots=new JsonObject();var bodies=new JsonObject();
        int activeSpace=0,activePlanet=0,doneSpace=0,donePlanet=0;
        foreach(var body in SlotBodies(account,claim))
        {
            var (spaceTaken,spaceActive,planetTaken,planetActive)=Usage(claim,body.Address);
            var key=Number(body.Address);
            // A body never reads as over capacity (a facility built before a capacity changed still counts).
            slots[key]=new JsonObject{["SlotsSpace"]=Math.Max(body.Space,spaceTaken),["SlotsPlanetary"]=Math.Max(body.Planetary,planetTaken),["SlotsSpaceTaken"]=spaceTaken,
                ["SlotsPlanetaryTaken"]=planetTaken,["SlotsSpaceConstruction"]=spaceActive,["SlotsPlanetaryConstruction"]=planetActive};
            bodies[key]=new JsonObject{["active_constructions"]=Pair(planetActive,spaceActive),["completed_constructions"]=Pair(planetTaken-planetActive,spaceTaken-spaceActive)};
            activeSpace+=spaceActive;activePlanet+=planetActive;doneSpace+=spaceTaken-spaceActive;donePlanet+=planetTaken-planetActive;
        }
        return NativeDataReply.Json(new JsonObject
        {
            ["slots"]=slots,
            ["system"]=new JsonObject
            {
                ["initial_station_body_address"]=depot.BodyAddress,["economy_points_available_by_economy_tier"]=PointsAvailable(claim),
                ["active_constructions"]=Pair(activePlanet,activeSpace),["completed_constructions"]=Pair(donePlanet,doneSpace),["bodies"]=bodies,
            },
            ["origin_system_address"]=Number(claim.OriginSystem),["origin_system_name"]=claim.OriginSystemName,["colonising_faction_id"]=Number(FactionId(claim)),
            ["markets"]=new JsonObject(),["next_demolition_time"]=NextDemolition(Clock()),["primary_port_market_id"]=station.MarketId,
        });
    }

    /// <summary>
    /// getconstructionoptions of an established colony. EVIDENCE (capture full-20261113-212536, 4 replies; reader 0x118C030): the seven members and their
    /// order; unlockedFacilitiesByBodyAddress {body:{space?:[template],planet?:[template]}} lists only bodies with something to build (3 of 15 bodies);
    /// lockedFacilities {space, planet, asteroid} each an array (read without an existence check: always present) of rows {key, required_economy_points,
    /// required_economy_type, required_constructions_any_one_of null|[...], has_enough_economy_points 0|1, required_constructions_built 0|1}; marketLinks
    /// {body:{template:{primary [], secondary [], transferFrom null, linkTo null}}} for every body and catalogue template (never captured populated).
    /// POLICY: a body is listed while it has a free slot of the kind; only templates the host can serve finished are unlocked (<see cref="Supported"/>); a
    /// template whose rules are met but which the host cannot serve is left out of both lists; builtFacilities stays [] (no element was ever captured).
    /// </summary>
    private NativeDataReply SecondaryOptions(AccountState account,NativeColonyClaim claim,CatalogueData catalogue)
    {
        var points=Points(claim,catalogue);
        var unlockedSpace=new List<string>();var unlockedPlanet=new List<string>();
        var locked=new JsonObject{["space"]=new JsonArray(),["planet"]=new JsonArray(),["asteroid"]=new JsonArray()};
        foreach(var template in catalogue.Templates)
        {
            var (affordable,prerequisite)=Lock(claim,template,points);
            if(affordable&&prerequisite)
            {
                if(Supported(template))(template.Planetary?unlockedPlanet:unlockedSpace).Add(template.Id);
                continue;
            }
            var category=template.Planetary?"planet":template.Id=="Asteroid_Station"?"asteroid":"space";
            ((JsonArray)locked[category]!).Add(new JsonObject
            {
                ["key"]=template.Id,["required_economy_points"]=template.Cost?.Points??0,["required_economy_type"]=template.Cost?.Economy??"tier_2",
                ["required_constructions_any_one_of"]=template.Restrictions is {Count:>0} any?new JsonArray(any.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray()):null,
                ["has_enough_economy_points"]=affordable?1:0,["required_constructions_built"]=prerequisite?1:0,
            });
        }
        var unlocked=new JsonObject();var links=new JsonObject();
        foreach(var body in SlotBodies(account,claim))
        {
            var (spaceTaken,_,planetTaken,_)=Usage(claim,body.Address);
            var entry=new JsonObject();
            if(body.Space>spaceTaken&&unlockedSpace.Count>0&&(body.Address==claim.Depot!.BodyAddress||body.Radius is not null))
                entry["space"]=new JsonArray(unlockedSpace.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray());
            if(body.Planetary>planetTaken&&unlockedPlanet.Count>0)entry["planet"]=new JsonArray(unlockedPlanet.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray());
            if(entry.Count>0)unlocked[Number(body.Address)]=entry;
            var rows=new JsonObject();
            foreach(var template in catalogue.Templates)
                rows[template.Id]=new JsonObject{["primary"]=new JsonArray(),["secondary"]=new JsonArray(),["transferFrom"]=null,["linkTo"]=null};
            links[Number(body.Address)]=rows;
        }
        var susceptible=new JsonObject();
        foreach(var (template,increase) in CostIncreaseSusceptible)susceptible[template]=increase;
        return NativeDataReply.Json(new JsonObject{["options"]=new JsonObject
        {
            ["primaryStarPortTemplateId"]=claim.TemplateId,["builtFacilities"]=new JsonArray(),["costIncreaseSusceptibleFacilities"]=susceptible,
            ["accumulatedEconomyPointsByEconomyTier"]=new JsonObject{["tier_2"]=points.Tier2,["tier_3"]=points.Tier3},
            ["unlockedFacilitiesByBodyAddress"]=unlocked,["lockedFacilities"]=locked,["marketLinks"]=links,
        }});
    }

    /// <summary>The 19-member status document of a secondary effort (the member order and kinds of <see cref="ColonyStatus"/>; EVIDENCE for the shape: the same
    /// route answered other commanders' installation and settlement efforts with these members). No deadline (POLICY: none is known for secondary efforts).</summary>
    internal JsonObject FacilityStatus(NativeColonyClaim claim,NativeColonyFacility facility,uint commander)
    {
        var depot=facility.Depot!;
        var status=facility.IsBuilt?"COMPLETE":depot.Provided.Values.Any(value=>value>0)?"INPROGRESS":"STARTED";
        var document=new JsonObject
        {
            ["colonisation_claim_id"]=ClaimId(depot),["body_address"]=Number(depot.BodyAddress),["place_order_id"]=0,
            ["required_resources"]=new JsonObject{["commodities"]=ColonyRows(depot,includeCredits:true)},["status"]=status,
            ["effort_market_id"]=depot.MarketId,["effort_body_site_id"]=depot.SiteId,["constructed_market_id"]=facility.FacilityServed?facility.BuiltMarketId:0,["constructed_body_site_id"]=0,
            ["constructed_place_template_id"]=facility.TemplateId,["market_image"]=MarketImage(facility.TemplateId),["starsystem_id"]=claim.SystemAddress,["commander_id"]=commander,
            ["effort_market_name"]=depot.Name,["address"]=claim.SystemAddress,["starsystem_colonised_from_address"]=Number(claim.OriginSystem),
            ["starsystem_colonised_from_name"]=claim.OriginSystemName,["colonisation_supporting_faction"]=FactionId(claim),
            ["colonisation_supporting_faction_name"]=claim.SupportingFaction,
        };
        // The fanfare name at done (0x11A34D0, as for the hub): the facility's own name.
        if(facility.IsBuilt)document["constructed_market_name"]=facility.Name;
        return document;
    }

    /// <summary>
    /// The served sites of a secondary construction. Owner, 2026-11-17 (live): the orbital construction site already is the installation's structure (he
    /// landed on the sensor array being built); finishing it must rename and re-type that object in place, never add a second one. So the finished
    /// facility takes its depot's exact place, orbital and surface alike, at the first moment the client cannot hold the live depot
    /// (<see cref="RetireDepot"/>: the commander is in another system, a session starts from the main menu, or the game starts): until then the depot is
    /// served unchanged (a live station's record must not be removed or re-typed under the client, docs/COLONISATION-PUBLISH-CRASH.md; only a rename changes
    /// its name, as the port's, with its own stamp: docs/COLONISATION-PORT-FEATURES.md section 2). The facility belongs to the colony's
    /// controlling faction (the depot stays Brewer Corporation's, EVIDENCE). <see cref="NativeColonyFacility.BuiltPosition"/> is a migration only.
    /// </summary>
    private static IEnumerable<ColonyDepotSite> FacilitySites(NativeColonyClaim claim,NativeColonyFacility facility,string systemKey)
    {
        var depot=facility.Depot!;
        var shape=facility.FacilityServed?ColonyDepots.FacilityShape(facility.TemplateId,facility.Planetary):null;
        // A finished construction whose template the host cannot serve (a hand-edited ledger): its depot stays.
        if(facility.DepotServed||shape is null)
            yield return new(depot.MarketId,depot.SiteId,depot.Name,facility.TemplateId,depot.BodyAddress,depot.Position,depot.Rotation,depot.DistanceLs,depot.CreatedUnix,systemKey)
                {Planetary=facility.Planetary,Stamp=depot.RenamedUnix??0};
        if(shape is null)yield break;
        // The depot's place from the depot's departure on. A place of its own exists only as a migration (BuiltPosition): the 2026-11-17 build's facility
        // beside its still-served depot (from completion on), or a corrected orbit.
        var since=facility.DepotGoneUnix??facility.CompletedUnix!.Value;
        var place=facility.BuiltPosition??depot.Position;
        // A corrected orbit in the arrival star's frame: its distance from that star is its own range, not the hub's.
        var distance=facility.BuiltPosition is not null&&depot.BodyAddress>>55==0?Math.Round(Math.Sqrt(place.Sum(value=>value*value))/299_792_458.0,6):depot.DistanceLs;
        yield return new(facility.BuiltMarketId,BuiltSiteId(facility),facility.Name,facility.TemplateId,depot.BodyAddress,place,depot.Rotation,distance,since,systemKey)
            {Planetary=facility.Planetary,Facility=shape,Stamp=Math.Max(facility.DepotGoneUnix??0,facility.RenamedUnix??0),Owner=claim.Station?.Faction is {Length:>0} faction?faction:null,
                OwnerGovernment=claim.Station?.Government is {Length:>0} government?government:null};
    }

    /// <summary>Systems whose document changed by a secondary construction outside a colonisation route (the chat fill aid): announced by the next
    /// <see cref="AdvanceSecondary"/>.</summary>
    private readonly HashSet<ulong> secondaryChanged=[];

    /// <summary>
    /// The finished depot gives way to its facility, in the depot's own place. Two migrations ride on it, both safe here because no client holds the
    /// system's objects at this moment: a facility the 2026-11-17 build served 20 km beside its depot moves into the depot's place; and a facility whose
    /// depot the first build put on the hub's ray although its body is known (TEST 2026-11-17: the slot was at the star, the site appeared at the hub's
    /// place next to the carrier) is served on the orbit of its body instead (<see cref="SpacePosition"/>).
    /// </summary>
    private void RetireDepot(AccountState account,NativeColonyClaim claim,NativeColonyFacility facility,long now,string reason)
    {
        facility.DepotGoneUnix=now;
        var depot=facility.Depot!;string? moved=null;
        if(!facility.Planetary)
        {
            if(facility.BuiltPosition is {} beside&&beside.SequenceEqual(ColonyDepots.BuiltPosition(depot.Position))){facility.BuiltPosition=null;moved="into-depot-place";}
            // After the first migration too: a duplicate of a depot that itself stood on the hub's ray goes to the body's orbit. A fault in the body
            // lookup means no correction, never a half-done retirement.
            try
            {
                if(facility.BuiltPosition is null&&depot.BodyAddress==claim.Depot!.BodyAddress
                    &&Enumerable.Range(1,8).Any(ordinal=>ColonyDepots.FacilityPosition(claim.Depot.Position,ordinal).SequenceEqual(depot.Position))
                    &&SlotBodies(account,claim).FirstOrDefault(body=>body.Address==depot.BodyAddress) is {Radius:not null} known
                    &&SpacePosition(claim,known,depot.MarketId,1) is {} orbit&&!orbit.SequenceEqual(depot.Position))
                {facility.BuiltPosition=orbit;moved="to-body-orbit";}
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.secondary.orbit.failed","A finished facility's orbit could not be corrected; it keeps its depot's place.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=Number(facility.BuiltMarketId)},error);
            }
        }
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.secondary.served","A finished construction depot gave way to its facility.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["template"]=facility.TemplateId,["market"]=Number(facility.BuiltMarketId),
                ["reason"]=reason,["moved"]=moved});
    }

    /// <summary>
    /// A game session starts from the main menu (PUT commander/login: no instance is loaded, the client reads the system's document anew): every finished
    /// depot the save is not docked at gives way to its facility. TEST 2026-11-17: the owner finished an installation, went through the main menu and still
    /// saw the construction site. Returns the systems whose documents changed.
    /// </summary>
    internal IReadOnlyList<ulong> SessionStarted(AccountState account)
    {
        if(!Enabled)return [];
        ulong? docked=null;
        try{if(account.NativeSave is {} save)docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){return [];}
        var now=Clock();var changed=new List<ulong>();
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established)continue;
            foreach(var facility in claim.Facilities)
                if(facility.IsBuilt&&facility.DepotServed&&docked!=facility.Depot!.MarketId){RetireDepot(account,claim,facility,now,"session-start");changed.Add(claim.SystemAddress);}
        }
        return changed.Distinct().ToArray();
    }

    /// <summary>
    /// Every dispatch (opt-in only): retires every finished depot whose colony the commander has left (another system, not docked at it): the depot leaves
    /// the documents there, so on the way back the system holds the facility in its place. Never while a client may hold the live depot
    /// (docs/COLONISATION-PUBLISH-CRASH.md). Also announces systems queued by a completion outside a colonisation route. Returns the systems to announce.
    /// </summary>
    internal IReadOnlyList<ulong> AdvanceSecondary(AccountState account)
    {
        if(!Enabled){secondaryChanged.Clear();return [];}
        var changed=secondaryChanged.ToList();secondaryChanged.Clear();
        if(account.NativeSave is not {} save)return changed;
        ulong? docked;
        try{docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){return changed;}
        var current=save.Profile.CurrentSystem;var now=Clock();
        if(current==0)return changed;   // no known place: nothing is retired
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established||claim.SystemAddress==current)continue;
            foreach(var facility in claim.Facilities)
                if(facility.IsBuilt&&facility.DepotServed&&docked!=facility.Depot!.MarketId)
                {
                    RetireDepot(account,claim,facility,now,"left-system");changed.Add(claim.SystemAddress);
                }
        }
        return changed.Distinct().ToArray();
    }

    /// <summary>The finished facility's body site id: the host's synthetic id of its market id, never its depot's.</summary>
    private static ulong BuiltSiteId(NativeColonyFacility facility)
    {
        var id=(ulong)BodySiteFields.SyntheticSiteId(facility.BuiltMarketId);
        return id!=facility.Depot!.SiteId?id:id^2;
    }

    // ---- space/create and planetary/create -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// constructioneffort/space/create and planetary/create.
    /// <para>EVIDENCE (static, client 334925; never captured). Request: POST, the fields as form text in the request body (builders 0x3412030 and 0x34113C0):
    /// <c>body_address</c> (space; the 64-bit body address) or <c>universal_address</c> (planetary; <see cref="ParseUniversalAddress"/>), then
    /// <c>template_id</c>, <c>autoComplete</c> true|false, <c>current_facility_count</c>, <c>final_facility_count</c> (current + 1) and <c>timestamp</c>.
    /// Reply (handlers 0x118EB00 and 0x118E910): only the transport result is read; success shows "$Info_Space_Colony_Creation_Success;" and refreshes the
    /// system's colonisation data, failure shows "$Info_Space_Colony_Creation_Failure;". The reply body is read only when autoComplete was sent (the ARX
    /// balance), so any body is safe otherwise; the beacon route's captured <c>{"change_timestamp":1}</c> is answered.</para>
    /// <para>POLICY: the counts and the timestamp are logged and never trusted; autoComplete is refused (409, as the purchase route); a repeated request for
    /// the same template and body within <see cref="ReplaySeconds"/> of an untouched depot is answered again without a second depot.</para>
    /// </summary>
    private NativeDataReply Create(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        Writing(method);
        NativeCombatServices.RequireAlive(account);
        var planetary=path==PlanetaryCreate;
        var fields=CreateFields(query,body);
        var templateText=fields.GetValueOrDefault("template_id")??"";
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.request",path[Prefix.Length..],new Dictionary<string,string?>
        {
            ["method"]=method,["fields"]=string.Join("&",fields.Where(pair=>pair.Key is not("cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken"))
                .OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>pair.Key+"="+(pair.Value.Length<=160?pair.Value:pair.Value[..160]))),
            ["bodyBytes"]=Number((long)body.Length),["bodyKind"]=body.Length==0?"empty":Encoding.UTF8.GetString(body,0,Math.Min(body.Length,1)) is "{"?"json":"form",
        });
        NativeDataException Refuse(int status,string reason,string message)
        {
            OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.secondary.refused",message,new Dictionary<string,string?>
                {["reason"]=reason,["route"]=planetary?"planetary":"space",["template"]=templateText.Length<=128?templateText:templateText[..128]});
            return new(status,message);
        }
        ulong bodyAddress;double[]? surface=null;double[] rotation=[0,0,0];
        if(planetary)
        {
            if(ParseUniversalAddress(fields.GetValueOrDefault("universal_address")) is not {} placed)throw Refuse(400,"address","The planetary construction request has no readable surface address.");
            var owner=account.NativeColonisation.Claims.LastOrDefault(value=>value?.Valid()==true&&!value.IsFailed
                &&AddressComponents(value.SystemAddress).Take(5).SequenceEqual(placed.Components.Take(5)));
            if(owner is null)throw Refuse(409,"no-colony","The commander has no established colony in this system.");
            bodyAddress=((ulong)placed.Components[5]<<55)|owner.SystemAddress;surface=placed.Position;rotation=placed.Rotation;
        }
        else if(!ulong.TryParse(fields.GetValueOrDefault("body_address"),NumberStyles.None,CultureInfo.InvariantCulture,out bodyAddress)||(bodyAddress&SystemMask)==0)
            throw Refuse(400,"address","The construction request has no readable body address.");
        var system=bodyAddress&SystemMask;
        var ledger=account.NativeColonisation;
        if(ledger.ForSystem(system) is not {Established:true} claim)throw Refuse(409,"no-colony","The commander has no established colony in this system.");
        if(string.Equals(fields.GetValueOrDefault("autoComplete"),"true",StringComparison.OrdinalIgnoreCase))
            throw Refuse(409,"arx","Completing a construction with ARX is not available on this private server; deliver the commodities instead.");
        if(Data() is not {} catalogue)throw Refuse(409,"catalogue","The colonisation catalogue is not staged.");
        if(catalogue.Templates.FirstOrDefault(value=>value.Id==templateText&&value.Planetary==planetary) is not {} template||!Supported(template)
            ||template.Materials.Count is 0 or >NativeColonyDepot.MaximumRows)
            throw Refuse(409,"template","This construction is not available on this private server.");
        var now=Clock();
        // A retried request (same template and body, for a surface construction the same point; the depot untouched, within the replay window): the same
        // answer, no second depot. A second surface construction of the same template at another point of the body is a new one.
        var point=surface?.Select(value=>Math.Round(value,5)).ToArray();
        if(claim.Facilities.Any(facility=>facility.TemplateId==template.Id&&facility.Planetary==planetary&&facility.Depot!.BodyAddress==bodyAddress&&!facility.IsBuilt
            &&(point is null||facility.Depot.Position.SequenceEqual(point))
            &&facility.Depot.Provided.Values.All(value=>value==0)&&now-facility.CreatedUnix is >=0 and <=ReplaySeconds))
        {
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.secondary.replay","A construction request was repeated; answered without a second depot.",
                new Dictionary<string,string?>{["target"]=Number(system),["template"]=template.Id});
            return BeaconReply();
        }
        var (affordable,prerequisite)=Lock(claim,template,Points(claim,catalogue));
        if(!affordable)throw Refuse(409,"points","The colony has too few construction points for this construction.");
        if(!prerequisite)throw Refuse(409,"prerequisite","This construction needs another construction first.");
        if(SlotBodies(account,claim).FirstOrDefault(value=>value.Address==bodyAddress) is not {} slot)throw Refuse(409,"body","This body has no construction slots.");
        var (spaceTaken,_,planetTaken,_)=Usage(claim,bodyAddress);
        if(planetary?slot.Planetary<=planetTaken:slot.Space<=spaceTaken)throw Refuse(409,"slot","This body has no free construction slot of that kind.");
        if(claim.Facilities.Count>=NativeColonyClaim.MaximumFacilities)throw Refuse(409,"ledger-full","This colony holds the most constructions this private server keeps.");
        // EVIDENCE (info reader 0x11A1900): the client reads system.max_concurrent_constructions with the default 5; the member was never captured, so 5 it is.
        if(claim.Facilities.Count(facility=>!facility.IsBuilt)>=MaximumConcurrent)throw Refuse(409,"concurrent","This colony already has the most constructions under way.");
        if(ledger.Serial<0||ledger.Serial+1>NativeColonisationLedger.MaximumSerial)throw Refuse(409,"identity","No local market id is available for this construction.");
        var depotMarket=NativeColonies.MarketId(account.NativeUserId,ledger.Serial);var builtMarket=NativeColonies.MarketId(account.NativeUserId,ledger.Serial+1);
        bool Taken(ulong id)=>ledger.Claims.Any(other=>other is not null&&(other.Depot?.MarketId==id||other.Station?.MarketId==id||other.Station?.SiteMarketId==id
            ||other.Facilities.Any(facility=>facility.MarketIds.Contains(id))));
        if(Taken(depotMarket)||Taken(builtMarket))throw Refuse(409,"identity","The local construction market id is taken.");
        double[] position;
        if(planetary)
        {
            var height=Math.Sqrt(surface!.Sum(value=>value*value));
            // The request's point must lie on the body the host knows (20 %: terrain and an unknown rounding of the scanned radius).
            if(slot.Radius is not {} radius||Math.Abs(height-radius)>radius*0.2)throw Refuse(409,"surface","The requested surface position does not lie on this body.");
            position=surface!;
        }
        else if(SpacePosition(claim,slot,depotMarket,spaceTaken) is {} orbit)position=orbit;
        else throw Refuse(409,"body","The private server cannot place a construction at this body.");
        var kind=FacilityKind(template.Id);
        var known=SystemName?.Invoke(system) is {Length:>0 and <=64} systemName?systemName:claim.Station!.SystemName is {Length:>0 and <=64} stored?stored:"Colony";
        var ordinal=claim.Facilities.Count(facility=>FacilityKind(facility.TemplateId)==kind)+1;
        var name=known+" "+kind+(ordinal>1?" "+ordinal.ToString(CultureInfo.InvariantCulture):"");
        // The depot name ("Planetary Construction Site: " + name) must fit the ledger's 128 characters: a long name is cut, never refused.
        if(name.Length>MaximumFacilityName)name=name[..MaximumFacilityName].TrimEnd();
        var facilityRecord=new NativeColonyFacility
        {
            TemplateId=template.Id,Planetary=planetary,Name=name,CreatedUnix=now,BuiltMarketId=builtMarket,
            Depot=new NativeColonyDepot
            {
                MarketId=depotMarket,SiteId=(ulong)BodySiteFields.SyntheticSiteId(depotMarket),Name=(planetary?"Planetary":"Orbital")+" Construction Site: "+name,BodyAddress=bodyAddress,
                Position=position.Select(value=>Math.Round(value,5)).ToArray(),Rotation=rotation.Select(value=>Math.Round(value,6)).ToArray(),
                // From the arrival star: the body's distance; in the arrival star's own frame (body 0) the orbit's own range.
                DistanceLs=Math.Round(bodyAddress>>55==0&&slot.Radius is not null?Math.Sqrt(position.Sum(value=>value*value))/299_792_458.0:slot.DistanceLs??claim.Depot!.DistanceLs,6),
                CreatedUnix=now,
                Required=template.Materials.ToDictionary(row=>row.Commodity,row=>row.Amount,StringComparer.Ordinal),
            },
        };
        if(!facilityRecord.Valid(system))throw Refuse(409,"invalid","The planned construction failed validation.");
        claim.Facilities.Add(facilityRecord);ledger.Serial+=2;
        Changed=system;
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.secondary.created","A secondary construction was started; its depot is published.",
            new Dictionary<string,string?>
            {
                ["target"]=Number(system),["route"]=planetary?"planetary":"space",["template"]=template.Id,["body"]=Number(bodyAddress>>55),["depotMarket"]=Number(depotMarket),
                ["builtMarket"]=Number(builtMarket),["rows"]=Number((long)template.Materials.Count),["units"]=Number(template.Materials.Sum(row=>row.Amount)),
                ["scale"]=RequirementScale.ToString(CultureInfo.InvariantCulture),["clientCurrentCount"]=fields.GetValueOrDefault("current_facility_count"),
                ["clientFinalCount"]=fields.GetValueOrDefault("final_facility_count"),["name"]=name,
            });
        return BeaconReply();
    }

    /// <summary>"Installation_Space_Farm_001" → "Space Farm", "Settlement_Research_Bio_L_001" → "Research Bio Settlement",
    /// "Horizon_Settlement_High_Tech_S_001" → "High Tech Hub" (the facility's kind for its name; "Hub" is the client's own construction type word,
    /// e.g. $Colonisation_Architect_Option_Horizon_Settlement_Refinery_M_001_Type; = "Refinery Hub").</summary>
    internal static string FacilityKind(string template)
    {
        var hub=template.StartsWith("Horizon_Settlement_",StringComparison.Ordinal);
        var settlement=!hub&&template.StartsWith("Settlement_",StringComparison.Ordinal);
        var core=Regex.Replace(Regex.Replace(template,@"^(Installation|Settlement|Horizon_Settlement)_",""),@"(_[SML])?_\d{3}$","").Replace('_',' ').Trim();
        if(core.Length is 0 or >48)core="Facility";
        return hub?core+" Hub":settlement?core+" Settlement":core;
    }

    /// <summary>
    /// POLICY (LIVE-TEST) orbital position in the frame of the body whose slot was chosen: a circular orbit at twice its radius plus 500 km (a ringed body:
    /// at least 1.2 times its widest ring; a star: 8 radii, clear of its exclusion zone and heat), plus 150 km per construction, at an angle hashed from
    /// the depot's market id (EVIDENCE for the range: captured installations sit 10^6..10^9 m from their frame body). TEST 2026-11-17: the first build put
    /// every construction at the hub's body on the hub's ray, so a slot at the star (body 0, also the hub's frame) appeared at the megaship's old place
    /// 50 ls from the station; the body's own orbit comes first now. Only a hub body the host knows nothing about keeps the hub's ray (150 km further
    /// out per construction). Null: another body without a radius.
    /// </summary>
    private static double[]? SpacePosition(NativeColonyClaim claim,SlotBody body,ulong market,int ordinal)
    {
        if(body.Radius is not {} radius)return body.Address==claim.Depot!.BodyAddress?ColonyDepots.FacilityPosition(claim.Depot.Position,Math.Max(1,ordinal)):null;
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-colony-facility/"+market.ToString(CultureInfo.InvariantCulture)));
        var angle=BitConverter.ToUInt32(hash,0)/(double)uint.MaxValue*2*Math.PI;
        var distance=(body.Star?radius*8:Math.Max(radius*2+500_000,(body.OuterRing??0)*1.2))+150_000.0*ordinal;
        return [Math.Round(distance*Math.Cos(angle),5),0,Math.Round(distance*Math.Sin(angle),5)];
    }

    /// <summary>The request's fields: the query, then the body's (form text "a=b&amp;c=d", or a JSON object), the body winning. Bounded; an unreadable body adds nothing.</summary>
    internal static IReadOnlyDictionary<string,string> CreateFields(IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var (key,value) in query)fields[key]=value;
        if(body.Length is 0 or >MaximumBody)return fields;
        string text;
        try{text=new UTF8Encoding(false,true).GetString(body).Trim();}
        catch(DecoderFallbackException){return fields;}
        if(text.StartsWith('{'))
        {
            try
            {
                if(JsonNode.Parse(text) is JsonObject root)
                    foreach(var (key,node) in root)
                        if(key.Length<=64&&node is JsonValue value&&fields.Count<64)
                            fields[key]=value.GetValueKind() switch{JsonValueKind.String=>value.GetValue<string>(),JsonValueKind.True=>"true",JsonValueKind.False=>"false",_=>value.ToJsonString()};
            }
            catch(JsonException){}
            return fields;
        }
        foreach(var pair in text.Split('&',StringSplitOptions.RemoveEmptyEntries))
        {
            var at=pair.IndexOf('=');
            if(at is <=0 or >64||fields.Count>=64)continue;
            string Decode(string value)
            {
                try{return Uri.UnescapeDataString(value.Replace('+',' '));}
                catch(UriFormatException){return value;}
            }
            fields[Decode(pair[..at])]=Decode(pair[(at+1)..]);
        }
        return fields;
    }

    /// <summary>
    /// The six leading components of a universal address for <paramref name="address"/> (a system or body address). EVIDENCE (formatter 0x1C60180): with
    /// m = address &amp; 7 and low = the address's low 44 - 3m bits: (low >> (30 - 2m)) &lt;&lt; m &amp; 0x3FFF, (low >> (17 - m)) &lt;&lt; m &amp; 0x1FFF,
    /// (low >> 3) &lt;&lt; m &amp; 0x3FFF, m, the bits above them up to bit 55 (3m + 11 wide) and the body index (address >> 55).
    /// </summary>
    internal static uint[] AddressComponents(ulong address)
    {
        var mass=(int)(address&7);
        var low=address&((1UL<<(44-3*mass))-1);
        return
        [
            (uint)((low>>(30-2*mass))<<mass)&0x3FFF,(uint)((low>>(17-mass))<<mass)&0x1FFF,(uint)((low>>3)<<mass)&0x3FFF,(uint)mass,
            (uint)(((address&SystemMask)>>(44-3*mass))&((1UL<<(3*mass+11))-1)),(uint)(address>>55),
        ];
    }

    /// <summary>
    /// planetary/create's universal_address. EVIDENCE (formatter 0x1C60180, "%u, %u, %u, %u, %u, %u, %lf, %lf, %lf, %lf, %lf, %lf, %u"): the six
    /// <see cref="AddressComponents"/> of the body, the surface position (three doubles, metres in the body's frame; captured surface depots sit at the body
    /// radius), three orientation values and a flag. INFERRED: the orientation is the arrival record's rotX/rotY/rotZ. Null when unreadable or out of bound.
    /// </summary>
    internal static (uint[] Components,double[] Position,double[] Rotation,bool Flag)? ParseUniversalAddress(string? text)
    {
        if(text is not {Length:>0 and <=512})return null;
        var parts=text.Split(',');
        if(parts.Length!=13)return null;
        var components=new uint[6];
        for(var index=0;index<6;index++)
            if(!uint.TryParse(parts[index].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out components[index]))return null;
        var values=new double[6];
        for(var index=0;index<6;index++)
            if(!double.TryParse(parts[6+index].Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out values[index])||!double.IsFinite(values[index]))return null;
        var flag=parts[12].Trim();
        if(flag is not("0" or "1")||components[3]>7||components[5]>511)return null;
        var height=Math.Sqrt(values[0]*values[0]+values[1]*values[1]+values[2]*values[2]);
        if(height is <MinimumSurface or >MaximumSurface||values.Skip(3).Any(value=>Math.Abs(value)>1000))return null;
        return (components,values[..3],values[3..],flag=="1");
    }

    // ---- completion and the test aids ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The secondary effort is done. The depot's document entry does not change (the commander is docked at it; a live station's record must not change
    /// under the client, docs/COLONISATION-PUBLISH-CRASH.md): the status reads COMPLETE and deliveries are refused. The facility takes the depot's place
    /// (<see cref="RetireDepot"/>) once the commander left the system, starts a session from the main menu or starts the game. The award joins the
    /// colony's points now (<see cref="Points"/>).
    /// </summary>
    private void CompleteFacility(NativeColonyClaim claim,NativeColonyFacility facility,long now)
    {
        facility.State=NativeColonyFacility.Built;facility.CompletedUnix=now;
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.secondary.completed","A secondary construction is complete.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["template"]=facility.TemplateId,["depotMarket"]=Number(facility.Depot!.MarketId),
                ["builtMarket"]=Number(facility.BuiltMarketId),["planetary"]=facility.Planetary?"true":"false"});
    }

    /// <summary>The secondary construction the test aids act on: the unfinished one the commander is docked at; else, only while no claim is open (an open
    /// claim's hub keeps the aids, as before), the oldest unfinished one; null: none.</summary>
    private (NativeColonyClaim Claim,NativeColonyFacility Facility)? TestFacility(AccountState account)
    {
        ulong? docked=null;
        try{if(account.NativeSave is {} save)docked=NativeStationModel.DockedMarket(save);}
        catch(NativeDataException){docked=null;}
        var open=account.NativeColonisation.Claims.Where(claim=>claim?.Valid()==true&&claim.Established)
            .SelectMany(claim=>claim.Facilities.Where(facility=>!facility.IsBuilt).Select(facility=>(Claim:claim,Facility:facility))).ToArray();
        if(open.Length==0)return null;
        var here=open.FirstOrDefault(entry=>entry.Facility.Depot!.MarketId==docked);
        if(here.Facility is not null)return here;
        return account.NativeColonisation.Open is null?open.MinBy(entry=>entry.Facility.CreatedUnix):null;
    }

    /// <summary>Every row of the effort provided, then the same completion as the last delivery (the hub: Complete; a secondary facility:
    /// <see cref="CompleteFacility"/>). Shared by "/colony fill" and the ARX deployment token (docs/COLONISATION-ARX-STATION.md); callers check the effort is open.</summary>
    private void ProvideAll(NativeColonyClaim claim,NativeColonyFacility? facility,long now)
    {
        var depot=facility?.Depot??claim.Depot!;
        foreach(var (symbol,required) in Bill(depot))depot.Provided[symbol]=Math.Max(required,depot.Provided.GetValueOrDefault(symbol));
        depot.Revision++;
        if(facility is null)Complete(claim,now);else CompleteFacility(claim,facility,now);
    }

    /// <summary>"/colony fill" for a secondary construction: every row provided, through the same completion as the last delivery. Logged.</summary>
    private string FillFacility(NativeColonyClaim claim,NativeColonyFacility facility)
    {
        var depot=facility.Depot!;
        ProvideAll(claim,facility,Clock());
        OfflineDiagnostics.Current?.Write("warning","business.colonisation","colonisation.testaid.filled","Colonisation test aid: a secondary construction was filled.",
            new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["market"]=Number(depot.MarketId),["template"]=facility.TemplateId});
        return TerminalLanguage.Tr("Строительство «"+facility.Name+"» завершено. Стройплощадка станет готовым объектом, когда вы покинете систему и вернётесь или войдёте в игру через главное меню.",
            "The construction of \""+facility.Name+"\" is complete. The construction site becomes the finished facility once you leave the system and come back, or enter the game through the main menu.");
    }
}
