using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// PUT vessel/disembark and PUT vessel/embark (testing_tools/living-world/backend/LAUNCHBAY.md, "On foot").
/// <para>Captured order (owned capture, 7 exchanges, all 200): a savegame PUT about 0.5 s before every disembark, embark and
/// player launch; no RPC precedes them (the missions session reacts afterwards with 89/90 and 85/86).</para>
/// <para>The vessel left or boarded is the current ship or one of its deployed bay vehicles (the ship stays the current vessel:
/// bay vehicles are not owned vessels locally). Disembark records <see cref="NativeOnFoot"/> and answers
/// {exploration, currentLoadout}; embark clears it, marks the boarded vehicle as piloted (or none for the ship) and answers {}.
/// Both are idempotent: a retry that changes nothing commits nothing. A stale state (lost reply) never blocks: boarding or
/// leaving any valid vessel is accepted and corrects the state.</para>
/// </summary>
internal static class NativeVesselServices
{
    internal const string Embark="/2.0/elite/vessel/embark",Disembark="/2.0/elite/vessel/disembark";
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <param name="clock">Unix seconds for the owned carrier's taxi guard (<see cref="NativeTaxiServices.EmbarkProblem"/>); null: the wall clock.</param>
    /// <param name="follow">B0 test aid (EDO_TAXI_MOVES_SHIP, <see cref="NativeTaxiServices.ShipFollows"/>): the ship follows a taxi or dropship ride to a
    /// padded market; null (the default): off, the ship stays where it is docked.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long>? clock=null,
        NativeTaxiServices.ShipFollow? follow=null,bool longRange=false)
    {
        if(path is not(Embark or Disembark))return null;
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        NativeCombatServices.RequireAlive(account);
        // Taxi (TAXI.md): embark names no vessel, disembark names the destination market; the ship stays where it is docked.
        if(Flag(query,"taxi",required:false))return Taxi(account,path,query,(clock??NativeTaxiServices.WallClock)(),follow,longRange);
        var vesselId=ShipId(query,"vesselId");
        // The owner is the commander (captured: vesselOwnerId = cmdrId). Another commander's vessel (multicrew) is not held here.
        if(ULong(query,"vesselOwnerId")!=account.NativeUserId)throw new NativeDataException(404,"Private vessel not found.");
        var save=NativeLaunchbay.Reconcile(Current(account));var ship=CurrentShip(save);
        // A long-range taxi ride left the ship docked in another system (TAXI.md): it cannot be boarded or left from here.
        if((ship.Location.Address&SystemMask)!=save.Profile.CurrentSystem)throw new NativeDataException(409,"The ship is in another system.");
        uint? vehicle=null;
        if(vesselId!=ship.Id)
        {
            var entry=NativeLaunchbay.Entries(save,ship.Id).FirstOrDefault(value=>value.VehicleId==vesselId);
            if(entry is null)
            {
                if(save.Snapshot.Vessels.Any(value=>value.Id==vesselId))throw new NativeDataException(409,"Only the current ship or its deployed vehicle can be boarded or left.");
                throw new NativeDataException(404,"Private vessel not found.");
            }
            if(!entry.Deployed)throw new NativeDataException(409,"That vehicle is in its bay.");
            vehicle=vesselId;
        }
        if(path==Embark)
        {
            // POLICY (COMBAT-ROUTES.md "Ship destroyed while vacant"): a ship destroyed while the commander was away is replaced only by a rebuy.
            if(vehicle is null&&NativeCombatServices.ShipGone(account.NativeCombat,ship))throw new NativeDataException(409,"The ship was destroyed; only a rebuy replaces it.");
            var boarded=NativeLaunchbay.Pilot(save,vehicle);
            if(boarded.OnFoot is not null)boarded=boarded with{OnFoot=null};
            // The key kept for a ship left in another system (a long-range ride) is spent: the boarded ship is in the current system. It stays set when the
            // commander took another ship there (a purchase or a swap at the destination), and a kept pin stops AlignSurfaceDocked at the next login.
            if(boarded.ShipSystemKey is not null)boarded=boarded with{ShipSystemKey=null};
            // POLICY: boarding an owned vessel ends any taxi ride still marked boarded (TAXI.md); an unflown booking is kept.
            if(boarded.TaxiBooking is {Boarded:true})boarded=boarded with{TaxiBooking=null};
            CommitIfChanged(account,boarded);
            // OWNER POLICY (NativeOnFootConsumables): the ship takes back the suit consumables it served that the client never reported (its embark
            // transfer, sent just before, returned what it holds).
            if(vehicle is null)NativeOnFootConsumables.Return(account,"embark");
            return NativeDataReply.Json(new JsonObject());
        }
        var loadout=ULong(query,"loadout");var commanderFrame=Frame(query,"cmdrLocation");
        // Captured docked form (official fleet carrier, 2 samples, both 200): marketId replaces vesselLocation, cmdrEnvironmentType 1,
        // cmdrLocation in the thirteen-token packed form. The planetary form carries vesselLocation and no marketId.
        NativeMarketLocation? market=null;
        // A stale docked state never blocks (a refused disembark disconnects the client): the named market is used when it differs.
        if(!query.ContainsKey("vesselLocation")&&query.ContainsKey("marketId"))
            market=ULong(query,"marketId") is var id&&ship.MarketLocation is {} place&&place.MarketId==id?place:new(id);
        if(market is null&&(Frame(query,"vesselLocation").Address&SystemMask)!=save.Profile.CurrentSystem||(commanderFrame.Address&SystemMask)!=save.Profile.CurrentSystem)
            throw new NativeDataException(409,"The disembark location is in another system.");
        // Planetary (0) and docked (1) disembarks were captured; any other environment is accepted and echoed, never refused.
        if(!uint.TryParse(NativeProfileData.Field(query,"cmdrEnvironmentType"),NumberStyles.None,CultureInfo.InvariantCulture,out var environment))
            throw new NativeDataException(400,"Invalid native field: cmdrEnvironmentType");
        var left=NativeLaunchbay.Pilot(save,vehicle);
        var foot=new NativeOnFoot(vesselId,loadout);
        // Docked form: the commander walks at the market beside the docked ship; the next login resumes there (docs/v2/LOGIN-RESUME-1220.md).
        // EVIDENCE: the captured docked disembarks name environment 1 (hangar); later suit uploads move it (NativeLaunchbay EnvironmentPatch).
        if(market is not null)foot=foot with{DockedMarket=market.MarketId,Environment=environment<=NativeLaunchbay.MaximumEnvironment?environment:null};
        if(market is null && NativeSurfaceResume.Matches(save,commanderFrame))
        {
            foot=foot with{SurfaceFrame=commanderFrame};
            var anchor=Frame(query,"vesselLocation");
            if(vehicle is {} roverId && NativeLaunchbay.Entries(left,ship.Id).FirstOrDefault(v=>v.VehicleId==roverId) is {} rover
                && NativeSurfaceResume.Rover(rover) && NativeSurfaceResume.Matches(save,anchor))
                left=NativeLaunchbay.With(left,ship.Id,rover with{SurfaceFrame=anchor});
        }
        if(left.OnFoot!=foot)left=left with{OnFoot=foot};
        if(left.TaxiBooking is {Boarded:true})left=left with{TaxiBooking=null};
        CommitIfChanged(account,left);
        // OWNER POLICY (NativeOnFootConsumables): leaving the ship (not a bay vehicle) fills the suit's consumables the client's own transfer left out.
        var restock=vehicle is null?NativeOnFootConsumables.Grant(account,loadout):null;
        if(market is not null)return DockedReply(account,left,loadout,commanderFrame,market,environment,restock);
        var worn=NativeOnFootLocker.WithBackpack(account,NativeProfileImport.DisembarkLoadout(account,loadout,left.Snapshot.CommanderNativeId,NativeLaunchbay.UaPlace(left,commanderFrame),
            commanderFrame.Address&SystemMask,environment)??Suit(left,loadout,commanderFrame,environment));
        NativeOnFootConsumables.Serve(worn,restock);
        // An imported suit loadout (PROFILE-IMPORT.md, on-foot inventory) is answered as captured; any other id gets the default suit.
        return NativeDataReply.Json(new JsonObject{["exploration"]=Exploration(account,commanderFrame.Address),["currentLoadout"]=worn});
    }

    /// <summary>
    /// Captured docked reply: {currentLoadout, escapePodDestination}, no exploration; the suit location is the market
    /// {type market, market, name, ua, system, systemAddress, systemName, validLandingPads} and lastMarketId is the market.
    /// POLICY: escapePodDestination (a station other than the carrier in both samples) is omitted, as in the planetary reply.
    /// EVIDENCE (taxi disembark, 1 sample): the same shape without escapePodDestination, located at the destination market.
    /// </summary>
    private static NativeDataReply DockedReply(AccountState account,NativeCommanderSave save,ulong loadout,NativeLocationStringValue frame,NativeMarketLocation market,uint environment,
        JsonArray? restock=null)
    {
        var place=NativeCombatServices.Location(save,frame,market,false);
        var suit=NativeProfileImport.DisembarkLoadout(account,loadout,save.Snapshot.CommanderNativeId,place,frame.Address&SystemMask,environment)
            ??Suit(save,loadout,frame,environment,place);
        suit["lastMarketId"]=market.MarketId;
        var worn=NativeOnFootLocker.WithBackpack(account,suit);
        NativeOnFootConsumables.Serve(worn,restock);
        return NativeDataReply.Json(new JsonObject{["currentLoadout"]=worn});
    }

    /// <summary>
    /// vessel/embark?taxi=1 and vessel/disembark?loadout&amp;taxi=1&amp;marketId&amp;cmdrLocation&amp;cmdrEnvironmentType (EVIDENCE: one ride, both 200,
    /// no vessel id or owner). The state change is <see cref="NativeTaxiServices.Embark"/>/<see cref="NativeTaxiServices.Disembark"/>; the
    /// disembark answers the docked form at the destination. Both are idempotent and never refused for a stale booking; the one exception is the
    /// owned-carrier MOD's embark guard (<see cref="NativeTaxiServices.EmbarkProblem"/>: 409, nothing changes, the booking stays refundable).
    /// </summary>
    private static NativeDataReply Taxi(AccountState account,string path,IReadOnlyDictionary<string,string> query,long now,NativeTaxiServices.ShipFollow? follow,bool longRange)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));
        if(path==Embark)
        {
            if(NativeTaxiServices.EmbarkProblem(account,save,now,longRange) is {} problem)throw new NativeDataException(409,problem);
            CommitIfChanged(account,NativeTaxiServices.Embark(save));return NativeDataReply.Json(new JsonObject());
        }
        var loadout=ULong(query,"loadout");var commanderFrame=Frame(query,"cmdrLocation");
        if((commanderFrame.Address&SystemMask)!=save.Profile.CurrentSystem)throw new NativeDataException(409,"The disembark location is in another system.");
        if(!uint.TryParse(NativeProfileData.Field(query,"cmdrEnvironmentType"),NumberStyles.None,CultureInfo.InvariantCulture,out var environment))
            throw new NativeDataException(400,"Invalid native field: cmdrEnvironmentType");
        // Dropship set-down at a ground conflict zone (GROUND-CONFLICT-ZONES.md): vesselLocation, no marketId. EVIDENCE: reply {currentLoadout} only,
        // located by ua (landed false), no exploration and no lastMarketId.
        if(!query.ContainsKey("marketId")&&query.ContainsKey("vesselLocation"))
        {
            if((Frame(query,"vesselLocation").Address&SystemMask)!=save.Profile.CurrentSystem)throw new NativeDataException(409,"The disembark location is in another system.");
            var down=NativeTaxiServices.DropshipDisembark(save,loadout);
            if(follow is not null)NativeTaxiServices.ShipStaysAtZone(save);
            CommitIfChanged(account,down);
            var surface=NativeLaunchbay.UaPlace(down,commanderFrame);
            return NativeDataReply.Json(new JsonObject{["currentLoadout"]=NativeOnFootLocker.WithBackpack(account,NativeProfileImport.DisembarkLoadout(account,loadout,down.Snapshot.CommanderNativeId,surface,
                commanderFrame.Address&SystemMask,environment)??Suit(down,loadout,commanderFrame,environment,surface))});
        }
        var market=ULong(query,"marketId");
        // POLICY (owned-carrier MOD, defensive): a ride never ends at the owned carrier once it has left the current system (Advance holds the jump
        // while a ride to it is under way, so only a stale state gets here). The commander is set down beside the current ship instead of at a
        // market that is no longer there (never refused: a refused disembark disconnects the client).
        if(account.NativeFleetCarrier?.ByMarket(market) is {} carrier&&carrier.SystemAddress!=save.Profile.CurrentSystem
            &&CurrentShip(save).MarketLocation?.MarketId is {} home)
        {
            OfflineDiagnostics.Current?.Write("warning","business.taxi","taxi.disembark.carrier-gone","Taxi disembark at the owned carrier after it left the system; set down beside the ship.",
                new Dictionary<string,string?>{["carrierMarket"]=market.ToString(CultureInfo.InvariantCulture),["market"]=home.ToString(CultureInfo.InvariantCulture)});
            market=home;
        }
        var left=NativeTaxiServices.Disembark(save,market,loadout);
        if(left.OnFoot?.MarketId is not null)left=left with{OnFoot=left.OnFoot with{MarketFrame=commanderFrame}};
        // Long-range (TAXI.md): the ship stayed docked in the source system; the commander's own location is where they step out.
        if((CurrentShip(left).Location.Address&SystemMask)!=left.Profile.CurrentSystem&&left.Snapshot.Location!=commanderFrame)
            left=left with{Snapshot=left.Snapshot with{Location=commanderFrame}};
        // A long-range ride back to the ship's own market: the commander is with the ship again, so their location is the ship's (as before any ride).
        else if(save.TaxiBooking is {DestinationSystem:not 0}&&left.OnFoot?.MarketId is null&&left.Snapshot.Location!=CurrentShip(left).Location)
            left=left with{Snapshot=left.Snapshot with{Location=CurrentShip(left).Location}};
        // B0 (switch on): the ship follows to the destination, placed from the frame just recorded; the held booking is read before Disembark cleared it.
        if(follow is not null)left=NativeTaxiServices.ShipFollows(account,save.TaxiBooking,left,market,follow,now);
        // The ship is in the commander's system again (it followed): the pinned key of its old system is spent.
        if(left.ShipSystemKey is not null&&(CurrentShip(left).Location.Address&SystemMask)==left.Profile.CurrentSystem)left=left with{ShipSystemKey=null};
        // The ride ended at the market where the ship is docked (a ride back, or the ship followed): the commander walks beside the docked ship,
        // the docked resume of the next login (docs/v2/LOGIN-RESUME-1220.md). The taxi's cmdrEnvironmentType is not stored (the captured ride
        // named 0 at a station); a suit upload sets it, else the hangar is served.
        if(left.OnFoot is {MarketId:null} beside&&beside.DockedMarket!=market&&CurrentShip(left).MarketLocation is {Departing:false} own&&own.MarketId==market)
            left=left with{OnFoot=beside with{DockedMarket=market}};
        CommitIfChanged(account,left);
        // The ship's own market keeps its pad metadata; any other market is a bare location (captured validLandingPads "").
        var ship=CurrentShip(left);
        return DockedReply(account,left,loadout,commanderFrame,ship.MarketLocation is {} place&&place.MarketId==market?place:new(market),environment);
    }

    private static NativeLocationStringValue Frame(IReadOnlyDictionary<string,string> query,string field)=>
        NativeLocationStringCodec.TryParse(NativeProfileData.Field(query,field),out var frame)?frame:throw new NativeDataException(400,"Invalid native field: "+field);

    private static void CommitIfChanged(AccountState account,NativeCommanderSave candidate)
    {
        // Reconcile may also have a pending first tree to persist; an unchanged save is never committed (no revision bump).
        if(System.Text.Json.JsonSerializer.Serialize(candidate,Wire.Json)!=System.Text.Json.JsonSerializer.Serialize(Current(account),Wire.Json))Commit(account,candidate);
    }

    /// <summary>
    /// Captured: one entry keyed by the body under the commander (cmdrLocation's body address) with
    /// {bodyAddress, bodyName, discoverers, mapperNames, mappers, mapperName, visitors}. POLICY: no name or other commander is
    /// invented or copied: bodyName is empty, mappers and visitors are empty, and the commander is the discoverer only when the
    /// local exploration ledger holds the body (the multiscan rule). A position with no body (index 0) answers an empty map.
    /// </summary>
    internal static JsonObject Exploration(AccountState account,ulong body)
    {
        var map=new JsonObject();
        if(body>>55==0)return map;
        var discoverers=new JsonArray();
        if(account.NativeExploration.Systems.FirstOrDefault(value=>value.SystemAddress==(body&SystemMask))?.Bodies.Contains(body)==true)
        {
            var name=Convert.ToHexStringLower(Encoding.UTF8.GetBytes(string.IsNullOrEmpty(account.Commander.Name)?account.DisplayName:account.Commander.Name));
            discoverers.Add(new JsonObject{["id"]=account.NativeUserId.ToString(CultureInfo.InvariantCulture),["xuid"]=0,["name"]=name});
        }
        map[body.ToString(CultureInfo.InvariantCulture)]=new JsonObject
        {
            ["bodyAddress"]=body,["bodyName"]="",["discoverers"]=discoverers,["mapperNames"]=new JsonArray(),["mappers"]=new JsonArray(),
            ["mapperName"]="",["visitors"]=new JsonArray()
        };
        return map;
    }

    private sealed record SuitModule(string Slot,uint Id,string Name,bool On=true,bool Ammo=false);
    /// <summary>Default FlightSuit fixed modules (PROVEN: the official savegame's FlightSuit loadout, catalogue ids only).</summary>
    private static readonly SuitModule[] FlightSuitFixed=
    [
        new("SuitUI",128938101,"SuitUI"),new("Backpack",128958385,"Humanoid_Backpack_Flight"),new("UtilityWeapon1",128943315,"Humanoid_RechargeTool"),
        new("UtilityWeapon2",128961246,"Humanoid_CompAnalyser"),new("JumpBooster",128962668,"Humanoid_JumpBooster_Flight"),
        new("Flashlight",128937297,"Humanoid_VisionMode_Flashlight",On:false),new("LifeSupport",128962666,"Humanoid_LifeSupport_Flight"),
        new("Battery",128957879,"Humanoid_Battery_Flight"),new("ShieldGenerator",128957880,"Humanoid_ShieldGenerator_Flight",On:false),
        new("Grenade",128937314,"Humanoid_Grenade",Ammo:true),new("Sensors",128951168,"Humanoid_Sensors"),new("Feet",128962744,"Humanoid_Feet"),
    ];
    /// <summary>
    /// The suit loadout document (captured key order). For an older save without an issued or imported outfit, a loadout id
    /// the client names is answered with the default FlightSuit (PROVEN module table and constants; the free default base suit and
    /// helmet, no weapon: the local weapon rack is empty). POLICY: uids derive from the loadout id; the loadout name is the
    /// captured default "&lt;Default&gt;"; the commander's own names, cosmetics and backpack contents are never copied.
    /// </summary>
    internal static JsonObject Suit(NativeCommanderSave save,ulong loadout,NativeLocationStringValue frame,uint environment,JsonObject? location=null)
    {
        var uid=0UL;ulong Uid()=>unchecked(loadout*64UL+(++uid));
        JsonObject Wrapped(SuitModule module)
        {
            var item=new JsonObject{["id"]=module.Id,["name"]=module.Name,["value"]=1000,["free"]=false,["health"]=FullHealth,["on"]=module.On,["priority"]=1,
                ["excess"]=0,["uid"]=Uid(),["class"]=1,["modules"]=new JsonObject()};
            if(module.Ammo)item["ammo"]=new JsonObject();
            return new JsonObject{["module"]=item};
        }
        var suitUid=Uid();
        var modules=new JsonObject
        {
            ["SecondaryWeapon"]=new JsonObject(),["NightVision"]=new JsonObject(),["BaseSuit"]=NativeFlightSuit.ClothingModule(NativeFlightSuit.BaseSuit,"Humanoid_BaseSuit_FreePack01Black"),
            ["EVA_Helmet"]=NativeFlightSuit.ClothingModule(NativeFlightSuit.Helmet,"Humanoid_FlightSuit_Helmet"),["OuterClothingTorso"]=new JsonObject(),["OuterClothingArms"]=new JsonObject(),
            ["OuterClothingLegs"]=new JsonObject(),["SuitDecal_Left"]=new JsonObject(),["SuitDecal_Right"]=new JsonObject()
        };
        var fixedModules=new JsonObject();
        foreach(var module in FlightSuitFixed)fixedModules[module.Slot]=Wrapped(module);
        var capacitors=new JsonObject();
        for(var index=0;index<3;index++)capacitors[index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["energy"]=FullHealth,["pips"]=2};
        return new JsonObject
        {
            ["id"]=loadout,["uid"]=suitUid,["owner"]=save.Snapshot.CommanderNativeId,["type"]="humanoid",["name"]="FlightSuit",["class"]=1,["loadoutName"]="<Default>",
            ["alive"]=true,["cockpitBreached"]=false,["oxygenRemaining"]=60_000,
            ["health"]=new JsonObject{["hull"]=FullHealth,["shield"]=0,["shieldup"]=false,["paintwork"]=0,["integrity"]=0,["caustic"]=0,["scorch"]=0,["shielddamagetimer"]=0},
            ["modules"]=modules,["modifications"]=new JsonObject(),
            ["humanoid"]=new JsonObject{["pitch"]=0,["environmentType"]=environment,["forceLoadAtSpawnPoint"]=false,
                ["backpack"]=new JsonObject{["items"]=new JsonArray(),["components"]=new JsonArray(),["consumables"]=new JsonArray(),["datas"]=new JsonArray()}},
            ["value"]=new JsonObject{["hull"]=1000,["cargo"]=0,["unloaned"]=0,["modules"]=0,["total"]=1000},["excess"]=0,
            ["fuel"]=new JsonObject{["main"]=new JsonObject{["capacity"]=0,["level"]=0},["reserve"]=new JsonObject{["capacity"]=0.45,["level"]=0.45},["lvl"]=1,["capacity"]=1},
            ["radarRangeSelection"]=0,["reserve"]=new JsonObject{["lvl"]=1},["weaponMode"]=3,["firegroups"]=new JsonObject(),["cargo"]=new JsonArray(),
            ["volatileSpawn"]=new JsonObject{["isVolatile"]=false},["location"]=location??NativeLaunchbay.UaPlace(save,frame),["lastSystemAddress"]=frame.Address&SystemMask,
            ["fixedModules"]=fixedModules,["capacitors"]=capacitors
        };
    }
}
