using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Fleet carrier vendor (stable host): GET fleetcarrier/vendor/list?marketId and fleetcarrier/vendor/buy (PUT or POST), plus the projections of the
/// bought carrier (savegame "fleetCarrier", owner view for fleetcarrier/info|system, starsystem market). Design and evidence: CARRIER-VENDOR.md
/// (testing_tools/living-world/backend).
/// <para>EVIDENCE (official capture, Kruger 60 vendor, 4 identical list replies): the list shape, both offers and their values, one pre-rolled
/// callSign shared by both offers and stable across reopenings. Client exe 334925: the route literals 2.0/elite/fleetcarrier/vendor/list and
/// .../vendor/buy (constructor 1E847B0); the buy result consumer 1EADD10 reads reply fleetcarrier.location.current.systemAddress, debits the
/// selected offer's price locally (personal branch) and journals CarrierBuy {CarrierID (from the fleet-carrier component, reply-derived), Location,
/// SystemAddress, Price, BoughtAtMarket, Variant, Callsign}; the savegame reader 2406920/23FD9A0 reads a top-level "fleetCarrier" object with
/// string fleetCarrierId and marketId (decimal, parsed as unsigned 32-bit) and location.current.arrival {bodyAddr, posX..rotZ}.</para>
/// <para>UNKNOWN (no official purchase captured): the buy request's fields and the buy reply's shape. Every buy request is therefore logged in full
/// (event carrier.vendor.buy) before validation, and the reply is a superset (LOCAL POLICY): an info-shaped "fleetcarrier" object (owner view)
/// carrying the savegame-style string ids too, plus credits, debt and the ids at top level.</para>
/// </summary>
internal sealed class NativeCarrierVendor
{
    internal const string List="/2.0/elite/fleetcarrier/vendor/list",Buy="/2.0/elite/fleetcarrier/vendor/buy";
    /// <summary>
    /// POLICY bound of a carrier vanity name in characters (= the saved-state bound and the synthetic-carrier loader bound). No client maximum is
    /// documented in the repository; the client enforces its own entry limit, so this bound only rejects malformed requests.
    /// </summary>
    internal const int MaximumVanityName=64;
    /// <summary>Pack (Spansh) station service of a carrier vendor; the starsystem document maps it to "carriervendor".</summary>
    internal const string VendorService="Fleet Carrier Vendor";
    internal const string PersonalVariant="CarrierDockB",SquadronVariant="CarrierDockB_Squadron";
    internal sealed record Offer(string Variant,long Price,int JumpRange,int FuelCapacity,int CargoCapacity,int LargePads,int MediumPads,int SmallPads,bool Squadron);
    /// <summary>EVIDENCE: the two captured offers (game constants; also savegame constants CarrierPrice 5000000000, CarrierFuelCapacity 1000).</summary>
    internal static readonly Offer[] Offers=
    [
        new(PersonalVariant,5_000_000_000,500,1000,25000,8,4,4,false),
        new(SquadronVariant,25_000_000_000,500,5000,60000,8,4,4,true),
    ];
    /// <summary>
    /// LOCAL POLICY id bands. Carrier id (= body_site_id = fleetCarrierId) 8,000,000 + native user id: below the synthetic band (9,000,000+), above
    /// every captured real id (about 1.7 M), and below 2^32 as the savegame reader requires. Market id 3,780,000,000 + 256 x native user id: below the
    /// synthetic band (3,790,000,000+), above the captured real carrier band (3.70-3.72e9), below 2^32.
    /// </summary>
    internal const ulong OwnedIdBase=8_000_000,OwnedIdLimit=9_000_000,OwnedMarketBase=3_780_000_000,OwnedMarketStride=256,OwnedMarketLimit=3_790_000_000;
    /// <summary>
    /// LOCAL POLICY bands of a squadron carrier: id 6,000,000 + native user id (below the NPC shuttle carriers' 7,000,000 band and the personal
    /// band, still above every captured real id of about 1.7 M); market = the personal market + 1 (the personal band's stride leaves 255 free ids
    /// per commander, and it stays below the synthetic market band), so no two bands collide.
    /// </summary>
    internal const ulong SquadronIdBase=6_000_000,SquadronIdLimit=7_000_000,SquadronMarketOffset=1;
    /// <summary>
    /// LOCAL POLICY defaults of a new carrier (no official purchase captured): normal operation, docking for all, theme "None" (EVIDENCE: one of the
    /// client's theme names, 1745260, and the commonest captured theme; carriers bought before carry "Unknown", served as "None").
    /// </summary>
    internal const string NewState="normalOperation",NewDockingAccess="all",NewTheme="None";
    private const int MaximumLoggedBody=64*1024;
    /// <summary>LOCAL POLICY: a repeated buy this soon after the purchase is the client's retry (answered again); later it is a second purchase (409).</summary>
    internal const long ReplaySeconds=300;
    /// <summary>Default loadout (first option of every slot in the captured catalogue; no nameplate): game module names and ids.</summary>
    private static readonly (string Name,long Id)?[] DefaultLoadout=
    [
        null,("PaintJob_CarrierDockB_Default",128962310),("Carrier_EngineColour_Default",128962311),("Carrier_HoloMarker_HoloOrange",128962312),
        ("CarrierDockB_Layout03",128961791),("ATCVoicePack_VoxATC_FC_05",128961794),("Carrier_FuelTank_Class1",128961792),("Carrier_Hyperdrive_Class1",128961793),
        ("Carrier_InteriorTheme_02",129008465),("Carrier01HubSocialSpace",0),
    ];
    private static readonly string[] Syllables=["ka","ve","lo","mir","ta","sen","dor","il","ra","vu","nek","sa","tor","bel","oza","rin","ul","mae","quo","zan"];
    /// <summary>The default loadout in served slot order (NPC shuttle carriers wear it).</summary>
    internal static (string Name,long Id)?[] DefaultLoadoutModules=>DefaultLoadout;
    /// <summary>
    /// The squadron carrier's own loadout modules. EVIDENCE (every captured fleetcarrier/system and info record with squadron true, 22 distinct
    /// carriers, 295 slot records): Layout CarrierDockBSquadron_Layout01 id 128961791 (the same id as CarrierDockB_Layout03) and SocialSpace
    /// Carrier01SquadronHubSocialSpace id 0 on every one; FuelTank Carrier_FuelTank_Class1 and FrameShiftDrive Carrier_Hyperdrive_Class1 as a
    /// personal carrier; the cosmetic slots wear the personal carrier's paints, engine colours, holo markers, interior themes, nameplates and all
    /// six ATC voices (no Squadron* paint was seen on a squadron carrier; those paints sit on hundreds of personal carriers).
    /// </summary>
    internal static readonly (string Name,long Id) SquadronLayout=("CarrierDockBSquadron_Layout01",128961791),SquadronSocialSpace=("Carrier01SquadronHubSocialSpace",0);
    /// <summary>The squadron carrier's default loadout: the personal default with the squadron Layout and SocialSpace.</summary>
    private static readonly (string Name,long Id)?[] SquadronDefaultLoadout=
        DefaultLoadout.Select((module,slot)=>slot switch{4=>SquadronLayout,9=>SquadronSocialSpace,_=>module}).ToArray();
    /// <summary>A default-loadout module by name (case-insensitive), with its canonical spelling and id; null when the default loadout has none.</summary>
    internal static (string Name,long Id)? DefaultModule(string name)=>DefaultLoadout.FirstOrDefault(module=>module is var (known,_)&&string.Equals(known,name,StringComparison.OrdinalIgnoreCase));
    /// <summary>True for a squadron carrier layout module name (the CarrierDockBSquadron_ family, case-insensitive).</summary>
    internal static bool IsSquadronLayout(string name)=>name.StartsWith("CarrierDockBSquadron_",StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// The carrier ATC voices (loadout slot "ATC"): game module names and ids. EVIDENCE (capture census 2026-11-02 of every captured
    /// fleetcarrier/info|system body, 23,675 "ATC":{"module":{id,name}} records): exactly these six pairs, FC_05 (the default) 15,470, FC_02
    /// 3,799, FC_01 3,128, FC_03 1,689, FC_04 1,322, FC_06 267; one id per name. The synthetic carrier catalogue keeps only the first three,
    /// so the table is the owner/livery source for the rest. No store module for them was ever captured (extra_type 301 has no item).
    /// </summary>
    internal static readonly IReadOnlyList<(string Name,long Id)> AtcVoicePacks=
    [
        ("ATCVoicePack_VoxATC_FC_01",128961595),("ATCVoicePack_VoxATC_FC_02",128961596),("ATCVoicePack_VoxATC_FC_03",128961597),
        ("ATCVoicePack_VoxATC_FC_04",128961598),("ATCVoicePack_VoxATC_FC_05",128961794),("ATCVoicePack_VoxATC_FC_06",128961599),
    ];
    // Observed in fleetcarrier/system and fleetcarrier/info (full-20261029-213852).
    // Store2 supplies the SKU, price and section, but not the fitted module ID.
    internal sealed record CarrierStyle(string Name,uint Id,string Slot,ulong Section);
    internal static readonly IReadOnlyDictionary<string,CarrierStyle> Styles=BuildStyles();
    private static Dictionary<string,CarrierStyle> BuildStyles()
    {
        var styles=new Dictionary<string,CarrierStyle>(StringComparer.OrdinalIgnoreCase);
        void Add(string name,uint id,string slot,ulong section)=>styles.Add(name,new(name,id,slot,section));
        Add("CarrierDockB_Layout01",128961652,"Layout",298);
        Add("CarrierDockB_Layout02",128961653,"Layout",298);
        Add("CarrierDockB_Layout04",128961654,"Layout",298);
        foreach(var voice in AtcVoicePacks)
            if(DefaultModule(voice.Name) is null)Add(voice.Name,checked((uint)voice.Id),"ATC",301);
        string[] colours=["Blue","Cyan","Green","Orange","Pink","Purple","Red","White"];
        for(int i=0;i<colours.Length;i++)
        {
            Add("Carrier_EngineColour_"+colours[i],128961600u+(uint)i,"EngineColour",300);
            // Orange is the default marker. The fourth purchasable marker is yellow.
            Add("Carrier_HoloMarker_Holo"+(i==3?"Yellow":colours[i]),128961655u+(uint)i,"HoloMarker",300);
        }
        return styles;
    }

    /// <summary>True for a carrier ATC voice module name (the ATCVoicePack_ family, case-insensitive), known or not.</summary>
    internal static bool IsAtcVoicePack(string name)=>name.StartsWith("ATCVoicePack_",StringComparison.OrdinalIgnoreCase);
    /// <summary>A module the vendor itself knows (default loadout, then the ATC voice table), canonical spelling and id; null otherwise.</summary>
    internal static (string Name,long Id)? KnownModule(string name)
        =>DefaultModule(name)??AtcVoicePacks.Where(voice=>string.Equals(voice.Name,name,StringComparison.OrdinalIgnoreCase))
            .Select(voice=>((string Name,long Id)?)voice).FirstOrDefault()
            ??(string.Equals(name,SquadronLayout.Name,StringComparison.OrdinalIgnoreCase)?SquadronLayout:null);
    /// <summary>The served loadout: the default loadout with the owner's livery choices (owner/livery) laid over it, slot by slot.</summary>
    internal static (string Name,long Id)?[] Loadout(NativeOwnedCarrier carrier)
    {
        var defaults=carrier.IsSquadron?SquadronDefaultLoadout:DefaultLoadout;
        return carrier.Livery is not {Count:>0} livery?defaults
            :NativeSyntheticPlayers.Slots.Select((slot,index)=>livery.TryGetValue(slot,out var module)?((string,long)?)(module.Name,module.Id):defaults[index]).ToArray();
    }
    private const string CallsignAlphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private readonly Func<EconomyPack?> pack;
    private readonly Func<string,bool> callsignInUse;
    private readonly Func<long> clock;
    private readonly Action<ulong> placed;
    private readonly Func<ulong,SystemBodySites?> bodies;
    /// <summary>In-memory backoff of <see cref="Replace"/> per carrier id (dispatch is serialized by OfflineGameData).</summary>
    private readonly Dictionary<ulong,long> nextReplaceAttempt=new();
    internal Func<NativeCarrierNpcTradeOptions>? TradeOptions{get;set;}
    internal const long ReplaceRetrySeconds=60;

    /// <param name="pack">The host's economy pack (vendor service, system coordinates, pack carriers).</param>
    /// <param name="callsignInUse">True for a callsign a synthetic carrier uses.</param>
    /// <param name="placed">Called with the system address after a carrier was bought or re-placed there (cached documents of that system are stale).</param>
    /// <param name="bodies">The body-site sidecar of a system (the vendor station's parent body); null without one.</param>
    internal NativeCarrierVendor(Func<EconomyPack?> pack,Func<string,bool> callsignInUse,Func<long> clock,Action<ulong> placed,Func<ulong,SystemBodySites?>? bodies=null)
    {
        this.pack=pack;this.callsignInUse=callsignInUse;this.clock=clock;this.placed=placed;this.bodies=bodies??(_=>null);
    }

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path==List)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            var save=NativeStationModel.Current(account);
            var market=NativeStationModel.RequireDockedAt(save,NativeStationModel.ULong(query,"marketId"));
            var system=save.Profile.CurrentSystem;
            RequireVendor(system,market);
            return new(200,RenderList(Callsign(account,system)));
        }
        if(path!=Buy)return null;
        // Logged before any check: the request's fields are not captured yet (the commander's own request; the local log stays out of Git).
        LogRequest("carrier.vendor.buy","Fleet carrier buy request received (full request logged; fields not captured officially).",method,query,body);
        if(method is not("PUT" or "POST"))throw new NativeDataException(405,"Unsupported native endpoint method.");
        NativeProfileData.OwnCommander(account,query);
        return BuyCarrier(account,query,body);
    }

    private NativeDataReply BuyCarrier(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeCombatServices.RequireAlive(account);
        var fields=Fields(query,body);
        var save=NativeStationModel.Current(account);var current=NativeStationModel.CurrentShip(save);
        var market=NativeStationModel.RequireDockedAt(save,Find(fields,"marketId") is {} text?ParseId(text,"marketId"):null);
        if(save.Snapshot.ParentVesselId!=current.Id)throw Refuse(409,"A launched vehicle cannot buy a fleet carrier.","launched");
        var system=save.Profile.CurrentSystem;
        RequireVendor(system,market);
        // EVIDENCE (client 334925, buy builder 34073D0 called from 1EC2750): the query is marketId, type (the offer's variant), squadronId (only
        // when the client has one), finalCredits, vendorName, vendorAvatar, spawnAddr (only when non-zero; the caller passes 0) and carrierName.
        var squadron=fields.Values.Any(value=>string.Equals(value,SquadronVariant,StringComparison.OrdinalIgnoreCase))
            ||Find(fields,"squadron") is "1" or "true" or "True";
        var offer=squadron?Offers[1]:Offers[0];
        NativeSquadronMembership? membership=null;
        if(squadron)
        {
            // POLICY: a squadron carrier belongs to the buyer's squadron (the client sends squadronId only when it has one); none: 409.
            membership=account.NativeProfile.Squadron??throw Refuse(409,"A squadron carrier needs a squadron: the commander is not in one.","no-squadron");
            if(Find(fields,"squadronId") is {} squadronText&&squadronText!=membership.Id.ToString(CultureInfo.InvariantCulture))
                throw Refuse(409,"The requested squadron is not the commander's squadron.","squadron-id");
            if(Find(fields,"spawnAddr") is {} spawn)
                OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.vendor.buy.spawn","The buy named a spawn address; the carrier is placed at the vendor (POLICY).",
                    new Dictionary<string,string?>{["spawnAddr"]=spawn});
        }
        if(Find(fields,"price") is {} priceText&&(!long.TryParse(priceText,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var price)||price!=offer.Price))
            throw Refuse(409,"The requested price differs from the vendor's offer.","price");
        var callsign=squadron?SquadronCallsign(account,system):Callsign(account,system);
        if(Find(fields,"callSign") is {} requested&&!string.Equals(requested,callsign,StringComparison.OrdinalIgnoreCase))
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.vendor.buy.callsign","The requested callsign differs from the offered one; the offered one is used.",
                new Dictionary<string,string?>{["requested"]=requested,["offered"]=callsign});
        var name=RequestedName(Find(fields,"carrierName"));
        var credits=save.Snapshot.Credits;
        if((squadron?account.NativeFleetCarrier.SquadronCarrier:account.NativeFleetCarrier.Carrier) is {} owned)
        {
            // A retry of the completed purchase (same vendor, same variant, within ReplaySeconds) is answered again without a second debit.
            if(owned.BoughtAtMarket==market&&owned.Variant==offer.Variant&&clock()-owned.PurchasedUnix is >=0 and <=ReplaySeconds)
            {
                // POLICY: the retry may carry the name a first request lacked; an existing name is never replaced by a retry.
                if(owned.VanityName.Length==0&&name is not null)owned.VanityName=name;
                OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.vendor.buy.replay","Fleet carrier purchase repeated; answered without a second debit.",
                    new Dictionary<string,string?>{["carrierId"]=Number(owned.Id),["credits"]=Number(credits)});
                return Reply(account,owned,credits,save.Profile.Debt);
            }
            throw Refuse(409,squadron?"The commander's squadron already owns a squadron carrier.":"The commander already owns a fleet carrier.","owned");
        }
        // EVIDENCE (client 334925): for the squadron offer (offer flag +0x28 = 1) the caller 1EC2750 computes finalCredits from the squadron
        // component's balance (1D76F70 vt+0x160) minus the price, and the result consumer 1EADD10 debits that component (vt+0x198), never the
        // commander; the personal branch uses the commander's credits (191F480). So the squadron carrier is paid from the squadron bank
        // (NativeSquadronBank), and the commander's credits do not move.
        var funds=squadron?NativeSquadronBank.Balance(account)??0:credits;
        var after=funds-offer.Price;
        if(after<0)throw Refuse(409,squadron?"Insufficient squadron bank credits for a squadron carrier.":"Insufficient credits for this native operation.",
            squadron?"squadron-credits":"credits");
        if(Find(fields,"finalCredits") is {} finalText
            &&(!long.TryParse(finalText,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var final)||!NativeStationModel.Within(final,after,offer.Price)))
            throw Refuse(409,"Native balance differs from the server price.","finalCredits");
        var carrier=Create(account,system,market,callsign,offer);
        carrier.VanityName=name??"";
        if(squadron)
        {
            carrier.SquadronId=membership!.Id;
            NativeSquadronBank.Set(account,after);
            account.NativeFleetCarrier.SquadronCarrier=carrier;
        }
        else
        {
            NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=after}});
            account.NativeFleetCarrier.Carrier=carrier;
            // A new personal carrier: a rescue point of the old one no longer applies.
            if(account.NativeFleetCarrier.BlindRescue is {} rescue&&rescue.CarrierId!=carrier.Id)account.NativeFleetCarrier.BlindRescue=null;
        }
        placed(system);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.vendor.buy.completed",squadron?"Squadron carrier bought; the squadron bank debited once.":"Fleet carrier bought; credits debited once.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["marketId"]=Number(carrier.MarketId),["callsign"]=carrier.Callsign,["vanityName"]=carrier.VanityName,
                ["variant"]=carrier.Variant,["price"]=Number(carrier.Price),["system"]=Number(system),["fundedBy"]=squadron?"squadron-bank":"commander",
                ["creditsBefore"]=Number(funds),["creditsAfter"]=Number(after)});
        return Reply(account,carrier,squadron?credits:after,save.Profile.Debt);
    }

    private NativeOwnedCarrier Create(AccountState account,ulong system,ulong market,string callsign,Offer offer)
    {
        var user=(ulong)account.NativeUserId;
        if(user==0||OwnedIdBase+user>=OwnedIdLimit||OwnedMarketBase+OwnedMarketStride*user+SquadronMarketOffset>=OwnedMarketLimit)
            throw Refuse(409,"No local fleet carrier identity is available for this commander.","identity");
        if(offer.Squadron&&SquadronIdBase+user>=SquadronIdLimit)throw Refuse(409,"No local fleet carrier identity is available for this commander.","identity");
        var id=offer.Squadron?SquadronIdBase+user:OwnedIdBase+user;var marketId=OwnedMarketBase+OwnedMarketStride*user+(offer.Squadron?SquadronMarketOffset:0);
        SystemEconomy? economy=null;
        try{economy=pack()?.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(economy?.Market(marketId) is not null)throw Refuse(409,"The local fleet carrier market id is taken in this system.","identity");
        // LOCAL POLICY: instance 1-200 (hashed); pose at the vendor station's body (BodyPose), else the body-0 rule (StarPose).
        var (position,rotation)=StarPose(id);
        var now=clock();
        var carrier=new NativeOwnedCarrier
        {
            Id=id,MarketId=marketId,Callsign=callsign,VanityName="",Variant=offer.Variant,Price=offer.Price,BoughtAtMarket=market,SystemAddress=system,
            Coords=economy?.Coords is {} coords?[coords.X,coords.Y,coords.Z]:null,Instance=1+(int)(BitConverter.ToUInt32(Hash(id),16)%200),
            Position=position,Rotation=rotation,PurchasedUnix=now,ArrivalUnix=now,
            Fuel=offer.FuelCapacity,FuelCapacity=offer.FuelCapacity,CargoCapacity=offer.CargoCapacity,JumpRange=offer.JumpRange,Balance=0,
            Theme=NewTheme,DockingAccess=NewDockingAccess,State=NewState,
            // The carrier wallet (CARRIER-WALLET.md) starts empty with the purchase: its lifetime totals run "since purchase".
            Wallet=new(){SinceUnix=now},
        };
        switch(PlaceAtStationBody(carrier,now))
        {
            case Placement.BodyUnknown:
                OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owned.placement.fallback",
                    "The vendor station's body is unknown (no body-site sidecar entry); the carrier is parked by the body-0 rule and re-placed once the body is known.",
                    new Dictionary<string,string?>{["carrierId"]=Number(id),["system"]=Number(system),["market"]=Number(market)});
                break;
            case Placement.RadiusUnknown:
                OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owned.placement.radius-unknown",
                    "The vendor station's body has no known radius; the carrier is parked by the body-0 rule (a pose inside 1.2 radii would be culled by the client).",
                    new Dictionary<string,string?>{["carrierId"]=Number(id),["system"]=Number(system),["market"]=Number(market)});
                break;
        }
        return carrier;
    }

    private static byte[] Hash(ulong id)=>SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier/"+id.ToString(CultureInfo.InvariantCulture)));
    private static double Unit(byte[] hash,int at)=>BitConverter.ToUInt32(hash,at)/(double)uint.MaxValue;
    /// <summary>Hashed unit direction, flattened towards the system plane (z scaled by 0.2), as the synthetic-carrier rule.</summary>
    private static double[] Direction(byte[] hash)
    {
        var direction=new[]{Unit(hash,0)*2-1,Unit(hash,4)*2-1,(Unit(hash,8)*2-1)*0.2};
        var norm=Math.Sqrt(direction.Sum(v=>v*v));
        return norm<1e-6?[1,0,0]:direction.Select(v=>v/norm).ToArray();
    }

    /// <summary>
    /// LOCAL POLICY fallback pose (the synthetic-carrier rule; also the pose of carriers bought before body placement): body 0 (bodyAddr = system
    /// address), 2.5-10 Gm from the star in a hashed direction, hashed heading, rotZ 0.42.
    /// </summary>
    internal static (double[] Position,double[] Rotation) StarPose(ulong id)
    {
        var hash=Hash(id);
        var magnitude=2.5e9+Unit(hash,12)*7.5e9;
        return (Direction(hash).Select(v=>Math.Round(magnitude*v,5)).ToArray(),[Math.Round((Unit(hash,20)*2-1)*Math.PI,13),Math.Round((Unit(hash,24)*2-1)*Math.PI,13),0.42]);
    }

    /// <summary>EVIDENCE range of the official body-relative distance (13,467 carriers of fleetcarrier/system captures: p10 3.9e6 m, median 1.7e7 m).</summary>
    internal const double BodyDistanceMin=3e6,BodyDistanceMax=2e7;
    /// <summary>
    /// EVIDENCE (client 334925, Ghidra, 0x1C28060): a site with dbname flag 0, a planet body and bodyrotInSpace 0 (the owned carrier's starsystem entry:
    /// bodyrot and bodyrotInSpace 0) is silently skipped when |pos|^2 &lt; (1.2 r)^2. POLICY floor (<see cref="RadiusFloor"/>): max(<see cref="RadiusFloorFactor"/> r,
    /// r + <see cref="BodyDistanceMin"/>).
    /// <para>EVIDENCE for the factor 1.6 (live v36, 2026-11-01): a carrier parked at 1.30 r of a 76.8 Mm body (the former factor 1.3, the first pose
    /// where that floor decided the distance) did not stay put: the owner on foot was left in space as it moved away, after a relog too, and the
    /// owner's ship saw it rush away on undocking; poses at 8.6 r and 17 r of small bodies (v34) stayed put. Official placement never goes that
    /// close: 1,142 official carriers at a body of known radius (fleetcarrier/system captures, body-site sidecar radii) have d/r &gt;= 1.44 (p1 1.47,
    /// p5 1.56, p10 1.64; minimum by radius: 2.09 below 1 Mm, 1.75 at 1-3 Mm, 1.53 at 3-10 Mm, 1.46 at 10-30 Mm, 1.44 above), with a tight
    /// cluster at 1.44-1.47 around 20-77 Mm bodies (the same 76.8 Mm body among them); all 30,240 official carrier markets of
    /// 273 starsystem documents have bodyrot 0 and bodyrotInSpace 0, as ours, so the distance is the difference. INFERENCE (mechanism not traced in
    /// the client): inside about 1.4 r the client handles the frame differently (co-rotation or a frame change of the commander), so a carrier
    /// held in the non-rotating body frame moves away from the commander. 1.6 (with r + 3e6 m for small bodies) sits above the official minimum of every
    /// radius bucket and near the official p10.</para>
    /// </summary>
    internal const double ClientCullFactor=1.2,RadiusFloorFactor=1.6;
    /// <summary>The closest a carrier is parked to a body of radius <paramref name="radius"/> (metres): max(<see cref="RadiusFloorFactor"/> r, r + <see cref="BodyDistanceMin"/>).</summary>
    internal static double RadiusFloor(double radius)=>Math.Max(RadiusFloorFactor*radius,radius+BodyDistanceMin);
    /// <summary>
    /// POLICY back-dating of the owned carrier's arrival timestamp. EVIDENCE (client 334925, Ghidra, 0x34749C0): an instance is active only when its
    /// arrival timestamp is before now and its state is success; a timestamp at or after now is an in-progress arrival (no active pose, position NaN).
    /// The placement time itself (version, starsystem lastChanged) is not back-dated. One day: official arrivals are older than 1.7 h for 99% of
    /// 13,467 captured carriers (median 161 days), so a younger arrival would be an outlier.
    /// </summary>
    internal const long ArrivalLeadSeconds=86_400;

    /// <summary>
    /// Pose at a body. EVIDENCE (13,467 carriers in fleetcarrier/system captures, 58 systems): bodyAddr = system address | body index &lt;&lt; 55, the
    /// position is metres relative to that body (88% at a non-zero body, |pos| p10 3.9e6 m, median 1.7e7 m), rotX/rotY are angles in [-pi, pi], rotZ
    /// is always 0.30-0.50. LOCAL POLICY: |pos| hashed in [<see cref="BodyDistanceMin"/>, <see cref="BodyDistanceMax"/>] in the hashed direction of
    /// <see cref="StarPose"/>; POLICY floor <see cref="RadiusFloor"/> (max(1.6 r, r + <see cref="BodyDistanceMin"/>)) when the body's radius r is known and that is larger (the client
    /// culls a carrier inside 1.2 r, see <see cref="ClientCullFactor"/>; an orbital vendor's parent is often a gas giant of 2e7-7e7 m); rotZ hashed in [0.30, 0.50].
    /// </summary>
    internal static (ulong BodyAddress,double[] Position,double[] Rotation) BodyPose(ulong id,ulong system,uint body,double? radius)
    {
        var hash=Hash(id);
        var magnitude=Math.Max(BodyDistanceMin+Unit(hash,12)*(BodyDistanceMax-BodyDistanceMin),radius is {} r&&double.IsFinite(r)&&r>0?RadiusFloor(r):0);
        return (BodyAddress(system,body),Direction(hash).Select(v=>Math.Round(magnitude*v,1)).ToArray(),
            [Math.Round((Unit(hash,20)*2-1)*Math.PI,13),Math.Round((Unit(hash,24)*2-1)*Math.PI,13),Math.Round(0.30+Unit(hash,28)*0.20,3)]);
    }

    /// <summary>POLICY band of a chosen body's pose, in body radii (d/r), see <see cref="ChosenBodyPose"/>.</summary>
    internal const double ChosenRatioMin=2,ChosenRatioMax=8;

    /// <summary>
    /// Pose in the frame of a body the owner chose for a jump (request bodyAddr) whose radius r is known. POLICY: |pos| = r x a ratio drawn
    /// uniformly in [<see cref="ChosenRatioMin"/>, <see cref="ChosenRatioMax"/>] by a hash of the carrier id and its jump number (a new draw per
    /// jump), then at least <see cref="RadiusFloor"/> (r + 3e6 m decides for small bodies) and, for a ringed body, at least the outer ring edge
    /// plus max(10%, 3e6 m); hashed direction, rotX/rotY in [-pi, pi], rotZ in [0.30, 0.50] as <see cref="BodyPose"/>.
    /// <para>EVIDENCE for the band: official carriers at a body of known radius (1,142 in fleetcarrier/system captures, sidecar radii) have d/r
    /// median 3.0, p10 1.64, p90 5.8, never below 1.44; live v34 poses at 8.6 r and 17 r stayed put; live v36 a pose at 1.30 r of a 76.8 Mm
    /// moon did not (the client moved the carrier away from the commander).</para>
    /// </summary>
    /// <param name="ringOuter">The largest outer radius (metres) of the body's rings, or null without rings.</param>
    internal static (ulong BodyAddress,double[] Position,double[] Rotation,double Ratio) ChosenBodyPose(ulong id,long jump,ulong system,uint body,double radius,double? ringOuter)
    {
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-chosen-body/"+id.ToString(CultureInfo.InvariantCulture)+"/"+jump.ToString(CultureInfo.InvariantCulture)));
        var magnitude=Math.Max(radius*(ChosenRatioMin+Unit(hash,12)*(ChosenRatioMax-ChosenRatioMin)),RadiusFloor(radius));
        if(ringOuter is {} outer&&double.IsFinite(outer)&&outer>0)magnitude=Math.Max(magnitude,outer+Math.Max(0.1*outer,BodyDistanceMin));
        var position=Direction(hash).Select(v=>Math.Round(magnitude*v,1)).ToArray();
        return (BodyAddress(system,body),position,
            [Math.Round((Unit(hash,20)*2-1)*Math.PI,13),Math.Round((Unit(hash,24)*2-1)*Math.PI,13),Math.Round(0.30+Unit(hash,28)*0.20,3)],
            Math.Round(Math.Sqrt(position.Sum(v=>v*v))/radius,3));
    }

    /// <summary>EVIDENCE: bodyAddr = system address | body index &lt;&lt; 55 (body 0 = the system address itself).</summary>
    internal static ulong BodyAddress(ulong system,uint body)=>((ulong)body<<55)|system;

    // ---- anchors for a system without a verified body site (jump destinations, re-placement after a jump) ----

    /// <summary>
    /// POLICY offset of a carrier from the commander anchor: 15-30 km in a hashed direction (a carrier is about 1.5 km long), never around the
    /// commander. The nav beacon uses parking slots instead (<see cref="BeaconPose"/>).
    /// </summary>
    internal const double AnchorOffsetMin=15_000,AnchorOffsetMax=30_000;
    /// <summary>Metres per light second.</summary>
    internal const double LightSecond=299_792_458;
    /// <summary>
    /// POLICY (maintainer, 2026-11-02) carrier parking slots: rings of radius <see cref="BeaconRingFirst"/> + n x <see cref="BeaconRingStep"/>
    /// (1.1, 2.2, 3.3 ... ls) around the ring centre (<see cref="RingCentre"/>: the star stand-off point on the star-to-beacon line), in the plane
    /// perpendicular to the star-to-centre line, each with as many evenly spaced slots as keep neighbours at least <see cref="BeaconSlotChord"/>
    /// apart (1.1 ls: 6, 2.2 ls: 12, 3.3 ls: 18 ...). Rings lie 1.1 ls apart and the per-slot lift is outward along the plane normal (it can only
    /// lengthen a distance and moves away from the star), so any two slots are at least <see cref="CarrierSeparation"/> apart.
    /// <para>Live (maintainer, 2026-11-02): a carrier in the same supercruise drop instance as the nav beacon was merged with it in the system map and
    /// navigation list (one of the two shown). So every carrier is kept in its own instance: <see cref="CarrierSeparation"/> = 1 ls from the
    /// beacon (on the rings' axis, so at least the first ring's radius away), from every served marker or space site of the frame, and from every
    /// other carrier. Ring 0 is the owned carriers' ring; NPC shuttle carriers use rings 1.., one fixed slot per carrier and system.</para>
    /// </summary>
    internal const double BeaconRingFirst=1.1*LightSecond,BeaconRingStep=1.1*LightSecond,BeaconSlotChord=1.1*LightSecond,CarrierSeparation=LightSecond;
    /// <summary>Largest outward lift of a slot along the ring plane's normal (POLICY: the carriers do not sit on one flat circle).</summary>
    internal const double BeaconSlotLift=0.05*LightSecond;
    /// <summary>Most rings tried before giving up on separation (1.1 to 17.6 ls; about 800 slots).</summary>
    internal const int BeaconRingLimit=16;
    /// <summary>
    /// POLICY (maintainer, 2026-11-02, live v47 Wolf 397: the commander overheated next to a carrier parked 1.47 star radii from the K star's centre):
    /// every carrier pose keeps at least max(<see cref="StarStandOffLs"/> ls, <see cref="StarStandOffRadii"/> x the star's radius) from the
    /// centre of a star it is posed against (unknown radius: <see cref="StarStandOffLs"/> ls). <see cref="StarStandOff"/>.
    /// </summary>
    internal const double StarStandOffLs=15,StarStandOffRadii=30;
    /// <summary>The stand-off distance from a star's centre for a star of radius <paramref name="radius"/> (metres; null or invalid: unknown),
    /// type unknown: max(15 ls, 30 radii).</summary>
    internal static double StarStandOff(double? radius)=>StarStandOff(null,null,radius,null);
    /// <summary>Compact remnants (neutron stars N, white dwarfs D*, black holes H and the supermassive one): at least this many ls.</summary>
    internal const double CompactStandOffLs=30;
    /// <summary>Bright stars: 15 ls x sqrt(L/Lsun), clamped to [15 ls, this]; L/Lsun estimated as mass^3.5, capped at <see cref="LuminosityCap"/>.</summary>
    internal const double BrightStandOffMaxLs=2000,LuminosityCap=1e6;
    /// <summary>How far out (from the frame's star) a pose is searched for before the farthest one is used with a warning.</summary>
    internal const double StandOffSearchLs=5000;
    /// <summary>
    /// POLICY (maintainer, 2026-11-02) star-type aware stand-off from a star's centre (pack data: journal StarType, StellarMass in solar masses,
    /// Radius in metres, Luminosity class string; no luminosity value or axial tilt in the deep pack):
    /// base max(15 ls, 30 radii); compact remnants (N, D*, H, SupermassiveBlackHole): max(base, 30 ls) (jet cones and exclusion zones are far
    /// smaller, so the position on the sphere does not matter); bright stars (O, B, A, Wolf-Rayet W*, carbon C*/S/MS, giants and supergiants by
    /// type or luminosity class 0/I/II/III): max(base, clamp(15 ls x sqrt(min(mass^3.5, 1e6)), 15 ls, 2,000 ls)) (INFERENCE: main-sequence
    /// mass-luminosity relation; a giant's 30 radii usually decides); any other type: base.
    /// </summary>
    internal static double StarStandOff(string? starType,double? mass,double? radius,string? luminosity)
    {
        var floor=Math.Max(StarStandOffLs*LightSecond,radius is {} r&&double.IsFinite(r)&&r>0?StarStandOffRadii*r:0);
        var type=starType?.Trim()??"";
        if(type is "N" or "H" or "SupermassiveBlackHole"||type.StartsWith('D'))return Math.Max(floor,CompactStandOffLs*LightSecond);
        var cls=luminosity?.Trim()??"";
        var giant=type.Contains("Giant",StringComparison.OrdinalIgnoreCase)||cls.StartsWith('0')||cls.StartsWith('I')&&!cls.StartsWith("IV",StringComparison.Ordinal);
        var bright=giant||type is "O" or "B" or "A" or "S" or "MS" or "C" or "CN" or "CJ" or "CH" or "CHd" or "CS"||type.StartsWith('W');
        if(bright&&mass is {} m&&double.IsFinite(m)&&m>0)
        {
            var luminous=Math.Min(Math.Pow(m,3.5),LuminosityCap);
            return Math.Max(floor,Math.Clamp(StarStandOffLs*LightSecond*Math.Sqrt(luminous),StarStandOffLs*LightSecond,BrightStandOffMaxLs*LightSecond));
        }
        return floor;
    }

    /// <summary>One body a carrier keeps clear of: its distance from the arrival star (metres, pack DistanceFromArrivalLS) and the clearance from
    /// its centre (a star's stand-off, a planet's floor and ring edge).</summary>
    internal readonly record struct BodyHazard(uint Body,double Distance,double Clearance,bool Star);

    /// <summary>
    /// Whether a point <paramref name="r"/> metres from the centre of its frame body <paramref name="frame"/> (itself
    /// <paramref name="frameDistance"/> from the arrival star) keeps every clearance. The frame body's own: r &gt;= clearance. Any other body:
    /// only its distance from the arrival star is known (INFERENCE: direction unknown), so its centre lies |d - d_frame| .. d + d_frame from the
    /// frame body and the point must lie wholly inside or outside that shell by the clearance.
    /// </summary>
    internal static bool ClearOf(double r,uint frame,double frameDistance,IReadOnlyList<BodyHazard> hazards)
    {
        foreach(var hazard in hazards)
        {
            if(hazard.Body==frame){if(r<hazard.Clearance)return false;continue;}
            var near=Math.Abs(hazard.Distance-frameDistance);var far=hazard.Distance+frameDistance;
            if(!(r<=near-hazard.Clearance||r>=far+hazard.Clearance))return false;
        }
        return true;
    }
    /// <summary>
    /// <paramref name="position"/> pushed out along the frame-origin to position direction to <paramref name="distance"/> + 1 m when it is
    /// closer to the origin (a star's centre); unchanged otherwise. A position at the origin goes along +x. Rounded to 0.1 m.
    /// </summary>
    internal static double[] PushOut(double[] position,double distance)
    {
        var magnitude=Math.Sqrt(position.Sum(v=>v*v));
        if(magnitude>=distance)return position;
        double[] direction=magnitude>1?position.Select(v=>v/magnitude).ToArray():[1,0,0];
        return direction.Select(v=>Math.Round(v*(distance+1),1)).ToArray();
    }

    /// <summary>Slots of ring <paramref name="ring"/>: the most that keep the chord between neighbours at least <see cref="BeaconSlotChord"/>.</summary>
    internal static int BeaconRingSlots(int ring)
    {
        var radius=BeaconRingFirst+ring*BeaconRingStep;
        return (int)Math.Floor(Math.PI/Math.Asin(Math.Min(1,BeaconSlotChord/2/radius))+1e-9);
    }
    /// <summary>
    /// POLICY radius assumed for a chosen jump-target body known to be a planet (a sidecar ring parent other than the main star) whose radius the
    /// sidecar does not know: 1.5e8 m, above the largest gas giants (about 1e8 m), so the <see cref="BodyPose"/> floor max(1.6 r, r + 3e6) =
    /// 2.4e8 m (0.8 ls) clears the client's cull sphere (1.2 r) and the official minimum (1.44 r, <see cref="RadiusFloorFactor"/>). Never used for a body that may be a star (see <see cref="StarSafeDistance"/>).
    /// </summary>
    internal const double AssumedBodyRadius=1.5e8;
    /// <summary>
    /// POLICY distance from a chosen body that may be a star (radius unknown, no nav beacon in the system): 2.5e9 m, outside main-sequence stars up
    /// to early B class (about 2-3e9 m radius); a giant would still enclose the carrier (residual risk, logged as source requested-star-safe).
    /// </summary>
    internal const double StarSafeDistance=2.5e9;
    /// <summary>POLICY distance floor from an anchor body of unknown radius (commander anchor): the official median body distance, 2e7 m.</summary>
    internal const double UnknownRadiusDistance=BodyDistanceMax;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>
    /// The carrier pose next to the system's nav beacon, or null when <paramref name="markers"/> holds no beacon of <paramref name="system"/>.
    /// EVIDENCE (SystemPoi remarks, 45 captured systems): the beacon (RPC18 kind 2) is anchored to the system's main star (43/45: the public
    /// mainStar index), 0.45-2.5e9 m from it, zero rotation, pose flag false; live v20 a beacon served by this rule was found and scanned, so the
    /// client renders that frame as stationary. The markers are the captured overlay's (official poses) or the <see cref="SystemPoi.Plan"/> rule's
    /// (sidecar mainStar). POLICY (maintainer, 2026-11-02): the beacon's frame and a parking slot on the rings around the stand-off point
    /// (<see cref="RingCentre"/>, <see cref="BeaconRingFirst"/>), in its own supercruise instance: at least <see cref="CarrierSeparation"/> (1 ls)
    /// from the beacon, from every marker of the frame (<paramref name="markers"/>: beacon and resource sites), from every position in
    /// <paramref name="served"/> (space sites: megaships, installations) and from every other carrier; carrier rotation as <see cref="BodyPose"/>.
    /// <para>Owned carriers (<paramref name="visitorSlot"/> null): ring 0, the slot hashed by <paramref name="id"/>, the next free one when a carrier
    /// in <paramref name="occupied"/> (same frame) is closer than <see cref="CarrierSeparation"/>, then the outer rings. The pose is stored when the
    /// carrier arrives, so a later arrival or departure never moves it. NPC shuttle carriers (<paramref name="visitorSlot"/> = the carrier's index
    /// among the carriers whose routes touch the system, NativeNpcCarriers): slot number visitorSlot of rings 1.. (rotated per system), skipping
    /// slots near a carrier in <paramref name="occupied"/> (the static synthetic carriers), so every NPC carrier of a system has its own fixed point
    /// whatever else is present. When that point is closer than <see cref="CarrierSeparation"/> to a carrier in <paramref name="avoid"/> (the
    /// owned carrier's actual position, e.g. a summon pose near the commander), only this carrier moves: to the first free spare slot, past the
    /// <paramref name="visitorSlots"/> slots assigned to the system's NPC carriers, that is clear of it. Slot geometry depends only on the system
    /// and the beacon, so the same inputs give the same points.</para>
    /// <para>The stale body-0 rule (<see cref="StarPose"/>: body 0, 2.5-10 Gm, the same pose in every system) is never a destination pose: live
    /// v29 (Iota Centauri) the client did not keep the carrier there (disembark into empty space) and v23 it drifted. INFERENCE (not proven): body
    /// 0 is the barycentre of a multi-star system rather than the main star, and 2.5-10 Gm lies beyond the 0.45-2.5 Gm of the official beacons;
    /// the beacon frame avoids both.</para>
    /// </summary>
    internal static (ulong Body,double[] Position,double[] Rotation)? BeaconPose(ulong id,ulong system,IReadOnlyList<InstanceDefinitionItem>? markers,
        IReadOnlyCollection<(ulong Body,double[] Position)>? occupied=null,int? visitorSlot=null,int visitorSlots=0,
        IReadOnlyCollection<(ulong Body,double[] Position)>? avoid=null,double? standOff=null,IReadOnlyCollection<(ulong Body,double[] Position)>? served=null,
        Func<double[],bool>? valid=null)
    {
        var beacon=markers?.FirstOrDefault(item=>item.Kind==2&&(item.Anchor&SystemMask)==system&&double.IsFinite(item.X)&&double.IsFinite(item.Y)&&double.IsFinite(item.Z));
        if(beacon is null)return null;
        var hash=AnchorHash("beacon",id,system);
        double[][] Frame(IReadOnlyCollection<(ulong Body,double[] Position)>? list)
            =>(list??[]).Where(o=>o.Body==beacon.Anchor&&o.Position is {Length:3}&&o.Position.All(double.IsFinite)).Select(o=>o.Position).ToArray();
        static bool Clear(double[][] carriers,double[] point)
            =>carriers.All(o=>Math.Sqrt((o[0]-point[0])*(o[0]-point[0])+(o[1]-point[1])*(o[1]-point[1])+(o[2]-point[2])*(o[2]-point[2]))>=CarrierSeparation);
        // Other carriers, every marker of the frame (beacon, resource sites) and the served space sites: each in its own instance.
        var others=Frame([..occupied??[],..served??[],..markers!.Where(m=>double.IsFinite(m.X)&&double.IsFinite(m.Y)&&double.IsFinite(m.Z)).Select(m=>(m.Anchor,new[]{m.X,m.Y,m.Z}))]);
        bool Free(double[] point)=>Clear(others,point)&&(valid?.Invoke(point)??true);
        var owned=Frame(avoid);
        double[]? Pick(double[] centre)
        {
            if(visitorSlot is {} wanted)
            {
                // NPC: the wanted-th free slot of rings 1.. (each carrier of the system has its own index, so its own slot); next to the owned
                // carrier, the first spare slot (free index >= every assigned one) clear of it.
                var spareFrom=Math.Max(Math.Max(0,wanted)+1,visitorSlots);
                var free=-1;
                for(var ring=1;ring<BeaconRingLimit;ring++)
                    for(var j=0;j<BeaconRingSlots(ring);j++)
                    {
                        var point=BeaconSlot(beacon,system,ring,j,centre);
                        if(!Free(point))continue;
                        free++;
                        if((free==Math.Max(0,wanted)||free>=spareFrom)&&Clear(owned,point))return point;
                    }
                return null;
            }
            // Owned: the hashed slot of ring 0, the next free one on conflict, then the outer rings (past the NPC rings 1-7, about 170 slots).
            for(var ring=0;ring<BeaconRingLimit;ring=ring==0?BeaconRingLimit/2:ring+1)
            {
                var count=BeaconRingSlots(ring);
                var first=ring==0?(int)(BitConverter.ToUInt32(hash,12)%(uint)count):0;
                for(var i=0;i<count;i++){var point=BeaconSlot(beacon,system,ring,(first+i)%count,centre);if(Free(point))return point;}
            }
            return null;
        }
        // The ring centre: the stand-off point on the star-to-beacon line, moved outward (1 ls steps) until the centre and a slot satisfy every
        // star and body clearance (valid); none within StandOffSearchLs: the farthest centre tried, logged.
        var start=RingCentre(beacon,standOff);
        var startDistance=Math.Sqrt(start.Sum(v=>v*v));
        double[] axis=startDistance>1?start.Select(v=>v/startDistance).ToArray():[0,0,1];
        var limit=StandOffSearchLs*LightSecond;
        double[] centre=start;double[]? chosen=null;
        for(var distance=Math.Min(startDistance,limit);;distance+=LightSecond)
        {
            centre=distance==startDistance?start:axis.Select(v=>v*distance).ToArray();
            if(valid is null||valid(centre))chosen=Pick(centre);
            if(chosen is not null||valid is null)break;
            if(distance+LightSecond>limit)
            {
                OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.pose.standoff.unsatisfied",
                    "No beacon parking slot within the search limit keeps every star and body clearance; the farthest slot is used.",
                    new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["carrierId"]=id.ToString(CultureInfo.InvariantCulture),
                        ["limitLs"]=StandOffSearchLs.ToString(CultureInfo.InvariantCulture)});
                break;
            }
        }
        // Every slot taken or no valid one (not reachable with the fleet sizes in use): the preferred slot of the carrier's own rings.
        chosen??=visitorSlot is {} last?BeaconSlot(beacon,system,1,Math.Max(0,last)%BeaconRingSlots(1),centre)
            :BeaconSlot(beacon,system,0,(int)(BitConverter.ToUInt32(hash,12)%(uint)BeaconRingSlots(0)),centre);
        return (beacon.Anchor,[Math.Round(chosen[0],1),Math.Round(chosen[1],1),Math.Round(chosen[2],1)],AnchorRotation(hash));
    }

    /// <summary>
    /// Slot <paramref name="slot"/> of ring <paramref name="ring"/> around <paramref name="centre"/> (default: the beacon; beacon frame, metres).
    /// The ring plane is perpendicular to the frame-origin (star) to centre line, so every slot is at least as far from the star as the centre and
    /// the beacon (on that line) is at least the ring's radius away; each ring starts at its own angle hashed per system; each slot is lifted
    /// outward along the line by up to <see cref="BeaconSlotLift"/> (hashed per slot), which can only lengthen distances.
    /// </summary>
    internal static double[] BeaconSlot(InstanceDefinitionItem beacon,ulong system,int ring,int slot,double[]? centre=null)
    {
        var c=centre??[beacon.X,beacon.Y,beacon.Z];
        var length=Math.Sqrt(c.Sum(v=>v*v));
        double[] u=length>1?c.Select(v=>v/length).ToArray():[0,0,1];
        double[] a=Math.Abs(u[2])<0.9?[0,0,1]:[1,0,0];
        var v=Normal(Cross(a,u));var w=Cross(u,v);
        var ringHash=AnchorHash("beacon-ring",(ulong)ring,system);
        var slotHash=AnchorHash("beacon-slot",((ulong)ring<<32)|(uint)slot,system);
        var radius=BeaconRingFirst+ring*BeaconRingStep;
        var angle=Unit(ringHash,0)*2*Math.PI+2*Math.PI*slot/BeaconRingSlots(ring);
        var lift=Unit(slotHash,0)*BeaconSlotLift;
        return Enumerable.Range(0,3).Select(k=>c[k]+radius*(Math.Cos(angle)*v[k]+Math.Sin(angle)*w[k])+lift*u[k]).ToArray();
    }
    private static double[] Cross(double[] a,double[] b)=>[a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]];
    private static double[] Normal(double[] a){var n=Math.Sqrt(a.Sum(x=>x*x));return a.Select(x=>x/n).ToArray();}

    /// <summary>
    /// The centre of the parking rings (POLICY, maintainer, 2026-11-02): the star stand-off point on the star-to-beacon line, i.e. the beacon pushed out
    /// to <paramref name="standOff"/> from its frame's origin (the main star's centre; official beacons sit 0.45-2.5e9 m from it, inside every
    /// stand-off), the beacon itself when it already lies outside. Null stand-off: the beacon.
    /// </summary>
    internal static double[] RingCentre(InstanceDefinitionItem beacon,double? standOff)
    {
        double[] at=[beacon.X,beacon.Y,beacon.Z];
        return standOff is {} d&&d>0?PushOut(at,d):at;
    }

    /// <summary>
    /// The carrier pose near the commander's latest client-reported location in <paramref name="system"/> (the save's commander frame from the
    /// savegame upload's ua: body address + body-frame position, a frame the client computed), or null when that location is in another system,
    /// uses the body's rotating frame (frame flag true: surface frame, not a free-space pose) or is not finite. POLICY: the commander's position plus
    /// a hashed 15-30 km offset, then kept outside the body: |pos| &gt;= <see cref="RadiusFloor"/> (max(1.6 r, r + 3e6 m)) when the anchor body's radius r is known (the client
    /// culls a carrier inside 1.2 r, <see cref="ClientCullFactor"/>), else &gt;= <see cref="UnknownRadiusDistance"/>; a closer pose is pushed out
    /// radially on the commander's side. Stations are not avoided (no local station poses in body frames).
    /// <para>"Summon my carrier" (POLICY): a jump whose destination is the commander's current system takes this pose (Schedule). The
    /// <c>/carrier come</c> chat command (user/textchatlog, NativeCarrierManagement.Summon) calls Schedule with the commander's current system, the
    /// same as a <c>PUT fleetcarrier/destination</c> naming it, or moves a carrier already in that system to this pose (Relocate; CHAT-COMMANDS.md).</para>
    /// <para>A star frame's stand-off (<see cref="StarStandOff"/>) is applied by the caller (NativeCarrierManagement.Pose: <see cref="PushOut"/>).</para>
    /// <para>Near a planet (on the surface, in glide or low orbit): the pose is pushed out along the body-to-commander line to the body floor
    /// max(<see cref="RadiusFloor"/>, outer ring edge + max(10 %, 3,000 km)) (<paramref name="ringOuter"/>). A surface (rotating) frame is used
    /// only with a known radius (INFERENCE: its direction is the commander's, in the rotating frame; the carrier pose is non-rotating, so its
    /// longitude may differ, at a safe height); without a radius it is null (the caller falls back to the beacon ring).</para>
    /// <para><paramref name="occupied"/>: other carriers listed in the system (NPC, synthetic); a pose closer than <see cref="CarrierSeparation"/>
    /// (1 ls, own instance) to one in the same frame takes the next hashed offset (up to 32 tries); none clear: null (the caller falls back to
    /// the beacon ring).</para>
    /// </summary>
    internal static (ulong Body,double[] Position,double[] Rotation)? CommanderAnchor(ulong id,ulong system,NativeLocationStringValue location,double? radius,
        IReadOnlyCollection<(ulong Body,double[] Position)>? occupied=null,double? ringOuter=null)
    {
        var p=location.Position;
        var known=radius is {} kr&&double.IsFinite(kr)&&kr>0;
        if((location.Address&SystemMask)!=system||location.FrameFlag&&!known||!double.IsFinite(p.X)||!double.IsFinite(p.Y)||!double.IsFinite(p.Z))return null;
        var others=(occupied??[]).Where(o=>o.Body==location.Address&&o.Position is {Length:3}&&o.Position.All(double.IsFinite)).Select(o=>o.Position).ToArray();
        (ulong Body,double[] Position,double[] Rotation)? first=null;
        for(var attempt=0;attempt<32;attempt++)
        {
            var hash=AnchorHash(attempt==0?"commander":"commander/"+attempt.ToString(CultureInfo.InvariantCulture),id,location.Address);var offset=Offset(hash);
            var position=new[]{p.X+offset[0],p.Y+offset[1],p.Z+offset[2]};
            var floor=radius is {} r&&double.IsFinite(r)&&r>0?RadiusFloor(r):UnknownRadiusDistance;
            if(ringOuter is {} outer&&double.IsFinite(outer)&&outer>0)floor=Math.Max(floor,outer+Math.Max(0.1*outer,BodyDistanceMin));
            var magnitude=Math.Sqrt(position.Sum(v=>v*v));
            if(magnitude<floor)
            {
                var direction=magnitude>1?position.Select(v=>v/magnitude).ToArray():Direction(hash);
                position=direction.Select(v=>v*floor).ToArray();
            }
            var pose=(location.Address,position.Select(v=>Math.Round(v,1)).ToArray(),AnchorRotation(hash));
            first??=pose;
            if(others.All(o=>Math.Sqrt((o[0]-pose.Item2[0])*(o[0]-pose.Item2[0])+(o[1]-pose.Item2[1])*(o[1]-pose.Item2[1])+(o[2]-pose.Item2[2])*(o[2]-pose.Item2[2]))>=CarrierSeparation))
                return pose;
        }
        return null;
    }

    /// <summary>
    /// The <paramref name="attempt"/>-th hashed arrival offset of <c>/carrier support</c> (POLICY, CARRIER-SUPPORT.md): a direction and a length of
    /// <paramref name="minimum"/> to <paramref name="maximum"/> metres, and the rotation of the anchor poses. Stable for a carrier and a frame.
    /// </summary>
    internal static (double[] Offset,double[] Rotation) SupportOffset(ulong id,ulong frame,int attempt,double minimum,double maximum)
    {
        var hash=AnchorHash("support/"+attempt.ToString(CultureInfo.InvariantCulture),id,frame);
        var magnitude=minimum+Unit(hash,12)*(maximum-minimum);
        return (Direction(hash).Select(v=>v*magnitude).ToArray(),AnchorRotation(hash));
    }

    private static byte[] AnchorHash(string kind,ulong id,ulong frame)
        =>SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-anchor/"+kind+"/"+id.ToString(CultureInfo.InvariantCulture)+"/"+frame.ToString(CultureInfo.InvariantCulture)));
    private static double[] Offset(byte[] hash)
    {
        var magnitude=AnchorOffsetMin+Unit(hash,12)*(AnchorOffsetMax-AnchorOffsetMin);
        return Direction(hash).Select(v=>v*magnitude).ToArray();
    }
    private static double[] AnchorRotation(byte[] hash)
        =>[Math.Round((Unit(hash,20)*2-1)*Math.PI,13),Math.Round((Unit(hash,24)*2-1)*Math.PI,13),Math.Round(0.30+Unit(hash,28)*0.20,3)];

    /// <summary>
    /// The markers of a system for <see cref="BeaconPose"/>: the host's RPC18 markers (captured overlay, else the rule) when wired, else the
    /// <see cref="SystemPoi.Plan"/> rule from the body-site sidecar (no sidecar entry: no markers).
    /// </summary>
    internal static IReadOnlyList<InstanceDefinitionItem> Markers(ulong system,Func<ulong,IReadOnlyList<InstanceDefinitionItem>>? source,SystemBodySites? sites)
    {
        try{if(source?.Invoke(system) is {Count:>0} served)return served;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return SystemPoi.Plan(system,sites,"");
    }

    private enum Placement{Placed,BodyUnknown,RadiusUnknown}
    /// <summary>
    /// Parks <paramref name="carrier"/> at the parent body of the station it was bought at (body-site sidecar: surface placement or orbital parent),
    /// with that station's distance from the arrival star; the carrier is unchanged when the body is unknown or has no known radius.
    /// <para>POLICY for an unknown radius (115 of 244,470 orbital parents in the 2026-10-25 sidecar): the body-0 rule rather than the 3e6-2e7 m range.
    /// A pose inside 1.2 radii of a planet is silently culled by the client (0x1C28060), so a carrier that cannot be seen or docked at is worse than
    /// one parked far out; a later sidecar with the radius re-places it (<see cref="Replace"/>).</para>
    /// </summary>
    /// <summary>The star stand-off of a pose frame (system, body address; NativeCarrierManagement.FrameStandOff), null in a frame that is not a
    /// star. Set by the host; null: none applied.</summary>
    internal Func<ulong,ulong,double?>? FrameStandOff{get;set;}

    private Placement PlaceAtStationBody(NativeOwnedCarrier carrier,long now)
    {
        SystemBodySites? sites=null;EconomyMarket? station=null;
        try{sites=bodies(carrier.SystemAddress);station=pack()?.GetMarket(carrier.SystemAddress,carrier.BoughtAtMarket);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(sites?.StationBody(carrier.BoughtAtMarket) is not {} body)return Placement.BodyUnknown;
        if(body.Radius is not >0)return Placement.RadiusUnknown;
        var (address,position,rotation)=BodyPose(carrier.Id,carrier.SystemAddress,body.BodyId,body.Radius);
        // A station orbiting a star: the carrier keeps the star stand-off (POLICY, maintainer, 2026-11-02; StarStandOff).
        if(FrameStandOff?.Invoke(carrier.SystemAddress,address) is {} standOff)position=PushOut(position,standOff);
        carrier.BodyAddress=address;carrier.Position=position;carrier.Rotation=rotation;carrier.ArrivalUnix=now;
        carrier.DistanceFromStar=station is {} found&&double.IsFinite(found.Distance)&&found.Distance>=0?found.Distance:null;
        return Placement.Placed;
    }

    /// <summary>
    /// Re-places a carrier still parked by the body-0 rule (bought before body placement, or while its vendor's body was unknown) once the vendor
    /// station's body is known; the arrival time moves to now so cached documents and positions are refreshed. Runs inside the dispatch transaction
    /// (commits with the call; a rejected call redoes it on the next one). Returns the system whose documents are stale, else null. The previous pose
    /// is logged (it is also reproducible: <see cref="StarPose"/>).
    /// </summary>
    internal ulong? Replace(AccountState account)
    {
        ulong? first=null;
        foreach(var owned in account.NativeFleetCarrier?.Owned.ToArray()??[])if(Replace(owned) is {} system)first??=system;
        return first;
    }

    private ulong? Replace(NativeOwnedCarrier carrier)
    {
        if(carrier.BodyAddress!=0)return null;
        // Runs before every dispatch inside the store lock: an unknown body (or an unreadable pack/sidecar shard, whose loads are not cached) is
        // retried at most once per ReplaceRetrySeconds per carrier, not on every request.
        var now=clock();
        if(nextReplaceAttempt.TryGetValue(carrier.Id,out var next)&&now<next)return null;
        var (oldPosition,oldRotation)=(carrier.Position,carrier.Rotation);
        if(PlaceAtStationBody(carrier,now)!=Placement.Placed){nextReplaceAttempt[carrier.Id]=now+ReplaceRetrySeconds;return null;}
        nextReplaceAttempt.Remove(carrier.Id);
        static string Join(double[] values)=>string.Join(",",values.Select(v=>v.ToString("R",CultureInfo.InvariantCulture)));
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.owned.replaced","Owned fleet carrier re-placed at its vendor station's body.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["system"]=Number(carrier.SystemAddress),["bodyAddr"]=Number(carrier.BodyAddress),
                ["position"]=Join(carrier.Position),["rotation"]=Join(carrier.Rotation),["oldBodyAddr"]=Number(carrier.SystemAddress),
                ["oldPosition"]=Join(oldPosition),["oldRotation"]=Join(oldRotation)});
        return carrier.SystemAddress;
    }

    private void RequireVendor(ulong system,ulong market)
    {
        EconomyMarket? found=null;
        try{found=pack()?.GetMarket(system,market);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        // LOCAL POLICY: only a pack station listing the vendor service sells carriers (the same flag yields the document's carriervendor service).
        if(found is null||!found.HasService(VendorService))throw Refuse(409,"No fleet carrier vendor at this market.","vendor");
    }

    /// <summary>
    /// The pre-rolled callsign offered to this commander (LOCAL POLICY): the owned carrier's, else a deterministic XXX-XXX from the native user id,
    /// rerolled while a synthetic carrier or a pack carrier of the system uses it. Stable across reopenings, as captured.
    /// </summary>
    internal string Callsign(AccountState account,ulong system)
    {
        if(account.NativeFleetCarrier.Carrier is {} owned)return owned.Callsign;
        HashSet<string> taken=new(StringComparer.OrdinalIgnoreCase);
        if(account.NativeFleetCarrier.SquadronCarrier is {} squadron)taken.Add(squadron.Callsign);
        try{if(pack()?.GetSystem(system) is {} economy)foreach(var market in economy.Markets.Where(m=>m.IsFleetCarrier))taken.Add(market.Name);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        for(var attempt=0;;attempt++)
        {
            var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-carrier-callsign/"+account.NativeUserId.ToString(CultureInfo.InvariantCulture)+"/"+attempt.ToString(CultureInfo.InvariantCulture)));
            var text=new StringBuilder(7);
            for(var i=0;i<6;i++){if(i==3)text.Append('-');text.Append(CallsignAlphabet[hash[i]%CallsignAlphabet.Length]);}
            var callsign=text.ToString();
            // Never the squadron carrier's callsign (the ledger refuses two carriers with one callsign), whatever the attempt count.
            if(attempt>=64&&!string.Equals(callsign,account.NativeFleetCarrier.SquadronCarrier?.Callsign,StringComparison.OrdinalIgnoreCase)
                ||!taken.Contains(callsign)&&!callsignInUse(callsign))return callsign;
        }
    }

    /// <summary>
    /// The squadron carrier's callsign (LOCAL POLICY): the owned squadron carrier's, else a deterministic XXX-XXX from the native user id under its
    /// own seed, rerolled while a synthetic carrier, a pack carrier of the system or the commander's personal carrier uses it.
    /// </summary>
    internal string SquadronCallsign(AccountState account,ulong system)
    {
        if(account.NativeFleetCarrier.SquadronCarrier is {} owned)return owned.Callsign;
        HashSet<string> taken=new(StringComparer.OrdinalIgnoreCase);
        if(account.NativeFleetCarrier.Carrier is {} personal)taken.Add(personal.Callsign);
        try{if(pack()?.GetSystem(system) is {} economy)foreach(var market in economy.Markets.Where(m=>m.IsFleetCarrier))taken.Add(market.Name);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        for(var attempt=0;;attempt++)
        {
            var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-squadron-carrier-callsign/"+account.NativeUserId.ToString(CultureInfo.InvariantCulture)+"/"+attempt.ToString(CultureInfo.InvariantCulture)));
            var text=new StringBuilder(7);
            for(var i=0;i<6;i++){if(i==3)text.Append('-');text.Append(CallsignAlphabet[hash[i]%CallsignAlphabet.Length]);}
            var callsign=text.ToString();
            // Never the personal carrier's callsign (the ledger refuses two carriers with one callsign), whatever the attempt count.
            if(!taken.Contains(callsign)&&(attempt>=64||!callsignInUse(callsign)))return callsign;
        }
    }

    internal static bool ValidCallsign(string? text)=>text is {Length:7}&&text[3]=='-'&&text.Where((c,i)=>i!=3).All(c=>char.IsAsciiLetterUpper(c)||char.IsAsciiDigit(c));

    /// <summary>
    /// A plain-text vanity name as kept (POLICY): 1..<see cref="MaximumVanityName"/> printable ASCII characters (0x20-0x7E), not only spaces; kept
    /// exactly as given (no trimming or case change). Null when not acceptable.
    /// </summary>
    internal static string? ValidName(string? text)=>text is {Length:>0}&&text.Length<=MaximumVanityName&&text.All(c=>c is >=' ' and <='~')&&!string.IsNullOrWhiteSpace(text)
        ?text:null;

    /// <summary>
    /// The buy request's carrierName decoded. EVIDENCE: client exe 334925 query literal "&amp;carrierName=" (next to "&amp;vendorName=",
    /// "&amp;vendorAvatar="); the live buy sent the typed name as hex of its ASCII bytes (upper-case digits), the same encoding every served carrier
    /// name uses. Hex of either case, even length, decoding to a <see cref="ValidName"/>; null otherwise.
    /// </summary>
    internal static string? DecodeName(string? hex)
    {
        if(hex is not {Length:>0}||hex.Length%2!=0||hex.Length>2*MaximumVanityName||!hex.All(char.IsAsciiHexDigit))return null;
        // Bytes are checked before decoding: Encoding.ASCII would turn a non-ASCII byte into "?".
        var bytes=Convert.FromHexString(hex);
        return bytes.All(b=>b is >=0x20 and <=0x7E)?ValidName(Encoding.ASCII.GetString(bytes)):null;
    }

    /// <summary>The requested vanity name, or null (absent, or malformed: logged, and the carrier keeps the client's default name).</summary>
    private static string? RequestedName(string? hex)
    {
        if(hex is null)return null;
        if(DecodeName(hex) is {} name)return name;
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.vendor.buy.name","The requested carrier name is not valid hex of printable ASCII; the carrier keeps the default name.",
            new Dictionary<string,string?>{["length"]=Number(hex.Length),["value"]=hex.Length<=2*MaximumVanityName?hex:hex[..(2*MaximumVanityName)]});
        return null;
    }

    /// <summary>EVIDENCE shape (captured key order): {"carriers":[offer...],"modulePacks":[[]],"shipPacks":[[]]}; both offers carry the same callSign.</summary>
    internal static string RenderList(string callsign)=>NativeSyntheticPlayers.Render(writer=>
    {
        writer.WriteStartObject();writer.WriteStartArray("carriers");
        foreach(var offer in Offers)
        {
            writer.WriteStartObject();
            writer.WriteString("variant",offer.Variant);writer.WriteNumber("price",offer.Price);writer.WriteNumber("jumpRange",offer.JumpRange);
            writer.WriteNumber("fuelCapacity",offer.FuelCapacity);writer.WriteNumber("cargoCapacity",offer.CargoCapacity);writer.WriteNumber("largePads",offer.LargePads);
            writer.WriteNumber("medPads",offer.MediumPads);writer.WriteNumber("smallPads",offer.SmallPads);writer.WriteBoolean("squadron",offer.Squadron);
            writer.WriteString("callSign",callsign);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        foreach(var name in new[]{"modulePacks","shipPacks"}){writer.WriteStartArray(name);writer.WriteStartArray();writer.WriteEndArray();writer.WriteEndArray();}
        writer.WriteEndObject();
    });

    /// <summary>
    /// LOCAL POLICY buy reply (superset; the official reply is not captured): "fleetcarrier" = the owner view of fleetcarrier/info's carrier object plus
    /// the savegame-style string ids, then credits, debt and the ids at top level. The client reads fleetcarrier.location.current.systemAddress (1EADD10).
    /// </summary>
    private NativeDataReply Reply(AccountState account,NativeOwnedCarrier carrier,long credits,long debt)
    {
        var view=OwnedView(account,carrier,clock(),TradeOptions?.Invoke()??NativeCarrierNpcTradeOptions.Default)!;var key=SystemKey(account,carrier.SystemAddress);
        return new(200,NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("fleetcarrier");
            NativeSyntheticPlayers.WriteInfoMembers(writer,view,key);
            writer.WriteString("fleetCarrierId",carrier.Id.ToString(CultureInfo.InvariantCulture));writer.WriteString("marketId",carrier.MarketId.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndObject();
            writer.WriteNumber("credits",credits);writer.WriteNumber("debt",debt);
            writer.WriteString("fleetCarrierId",carrier.Id.ToString(CultureInfo.InvariantCulture));writer.WriteString("marketId",carrier.MarketId.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }));
    }

    /// <summary>The commander's carrier as fleetcarrier/system and fleetcarrier/info serve it (owner = this commander); null when none is owned.</summary>
    /// <param name="now">Unix time for the owner view's cooldown (movementCooldown); null = the wall clock.</param>
    /// <param name="financeTerms">Only full owner info reads need the sales prices and wallet history. System, loadout and push readers omit them.</param>
    internal static NativeSyntheticPlayers.CarrierView? OwnedView(AccountState account,NativeOwnedCarrier carrier,long? now=null,NativeCarrierNpcTradeOptions? financeTerms=null)
    {
        var squadron=account.NativeProfile?.Squadron;
        var crew=Enumerable.Range(0,NativeSyntheticPlayers.Roles.Count).Select(role=>CrewName(carrier.Id,role)).ToArray();
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-crew/"+carrier.Id.ToString(CultureInfo.InvariantCulture)));
        return new(carrier.Id,carrier.MarketId,carrier.SystemAddress,account.NativeUserId,account.NativeUserId,
            account.NativeSave?.Profile.Name is {Length:>0} name?name:account.DisplayName,squadron?.Id??0,squadron?.Name??"",squadron?.Tag??"",
            carrier.Callsign,carrier.VanityName,carrier.State,carrier.Arrival-ArrivalLeadSeconds,Math.Max(carrier.Arrival,carrier.ModifiedUnix),carrier.Instance,carrier.Position,
            carrier.Rotation,carrier.Fuel,carrier.Balance,NativeCarrierManagement.ServedTheme(carrier.Theme),carrier.DockingAccess,carrier.Jumps,Loadout(carrier),crew,
            [(long)carrier.Id*16+1,(long)carrier.Id*16+2,(long)carrier.Id*16+3],[(hash[0]&1)!=0,(hash[1]&1)!=0,(hash[2]&1)!=0],
            NativeCarrierManagement.FreeSpace(carrier),carrier.BodyAddress,
            NativeCarrierManagement.Details(account,carrier,now??DateTimeOffset.UtcNow.ToUnixTimeSeconds(),financeTerms),Squadron:carrier.IsSquadron);
    }

    /// <summary>Every owned carrier's view (personal first, then the squadron carrier).</summary>
    internal static IEnumerable<NativeSyntheticPlayers.CarrierView> OwnedViews(AccountState account,long? now=null)
    {
        foreach(var carrier in account.NativeFleetCarrier?.Owned.ToArray()??[])
            if(OwnedView(account,carrier,now) is {} view)yield return view;
    }

    /// <summary>
    /// The owned carrier as a starsystem market of <paramref name="system"/> (same pose as fleetcarrier/system); null when not there.
    /// A scheduled jump is the active instance's departure with its in-world state at <paramref name="now"/> (NativeCarrierManagement.DepartureState,
    /// the same bucket as fleetcarrier/system, bodysite/state and the push), unless <paramref name="withholdDeparture"/> (the docked owner's session
    /// load window, NativeCarrierManagement.WithholdsStarsystemDeparture). Placed (the document's lastChanged) also follows jump schedules and cancels
    /// (<see cref="NativeOwnedCarrier.JumpPlanUnix"/>), so a client holding the earlier document sees it changed.
    /// </summary>
    /// <param name="colonisationContact">The carrier offers the colonisation contact (EDO_COLONISATION_CARRIER); <paramref name="contactStamp"/>: the
    /// host start while it does, a floor for the entry's stamp so a client holding the document without the contact refetches it (0: unchanged).</param>
    internal static SyntheticCarrierSite? Site(AccountState account,NativeOwnedCarrier carrier,ulong system,long now,bool withholdDeparture=false,
        bool colonisationContact=false,long contactStamp=0)
    {
        if(carrier.SystemAddress!=system)return null;
        CarrierSiteDeparture? departure=null;
        // EVIDENCE (official ride, capture 20261101-000606): the origin document has departureTime null and no instance departure while the plan is
        // pending; both appear at confirmed (the push arms the client record during pending).
        // A hidden call jump (NativeCarrierJump.Hidden, sameSystemJump off) is never served: the carrier stays parked in the document.
        if(carrier.Jump is {Hidden:false} jump&&!withholdDeparture&&NativeCarrierManagement.DepartureState(jump.DepartureUnix,now) is not "pending")
            departure=Destination(account,jump,NativeCarrierManagement.DepartureState(jump.DepartureUnix,now));
        var site=new SyntheticCarrierSite(carrier.Id,carrier.MarketId,carrier.Callsign,carrier.Instance,carrier.Position,carrier.Rotation,carrier.Arrival-ArrivalLeadSeconds,carrier.BodyAddress,
            carrier.DistanceFromStar,Math.Max(Math.Max(Math.Max(carrier.Arrival,carrier.ModifiedUnix),carrier.JumpPlanUnix),carrier.Jump is {Hidden:false} plan?EdgeStamp(plan.DepartureUnix,now):0),
            SiteOwner(carrier,colonisationContact),departure);
        return colonisationContact&&contactStamp>(site.Placed??site.Arrival)?site with{Placed=contactStamp}:site;
    }

    /// <summary>The owner-managed starsystem members: services, theme, and the station model (CarrierDockB_Squadron for a squadron carrier).</summary>
    private static CarrierSiteOwner SiteOwner(NativeOwnedCarrier carrier,bool colonisationContact=false)
        =>new(NativeCarrierManagement.SiteServices(carrier,colonisationContact),NativeCarrierManagement.ServedTheme(carrier.Theme),carrier.IsSquadron?SquadronVariant:PersonalVariant);

    /// <summary>
    /// The owned carrier as the INCOMING market of its jump's destination system (official parity, see StarsystemOverlay.CarrierMarket): from the
    /// confirmed phase until the jump executes; null otherwise. Same identity and services; pose = the destination pose; activeInstance = the current
    /// (old) instance; Incoming = the new instance's arrival with <see cref="NativeCarrierManagement.IncomingState"/>.
    /// POLICY (in-system jump, no official sample): none. The one starsystem document already lists the carrier with its departing instance, whose
    /// departure names the destination body; a second (incoming) entry for the same market would replace or duplicate it.
    /// </summary>
    internal static (ulong System,SyntheticCarrierSite Site)? IncomingSite(AccountState account,NativeOwnedCarrier carrier,long now)
    {
        if(carrier.Jump is not {Hidden:false} jump||jump.SystemAddress==carrier.SystemAddress
            ||NativeCarrierManagement.IncomingState(jump.DepartureUnix,now) is not {} state)return null;
        var incoming=Destination(account,jump,state);
        return (jump.SystemAddress,new(carrier.Id,carrier.MarketId,carrier.Callsign,carrier.Instance,jump.Position,jump.Rotation,jump.DepartureUnix,jump.BodyAddress,
            jump.DistanceFromStar,Math.Max(carrier.JumpPlanUnix,EdgeStamp(jump.DepartureUnix,now)),
            SiteOwner(carrier),Incoming:incoming));
    }

    /// <summary>The jump's destination record (system, body, new instance, pose, departure time, key) with <paramref name="state"/>; planned state = owner view.</summary>
    private static CarrierSiteDeparture Destination(AccountState account,NativeCarrierJump jump,string state)
        =>new(jump.SystemAddress,jump.BodyAddress!=0?jump.BodyAddress:jump.SystemAddress,jump.Instance,jump.Position,jump.Rotation,jump.DepartureUnix,
            state,NativeCarrierManagement.OwnerDepartureState(state is "success"?"processed":state),NativeCarrierManagement.SystemKey(account,jump.SystemAddress));

    /// <summary>The latest passed edge at which a served listing changes (confirmed, processed, arrival success): the documents' lastChanged follows it.</summary>
    private static long EdgeStamp(long departure,long now)
        =>new[]{departure-NativeCarrierManagement.ConfirmedLeadSeconds+1,departure-NativeCarrierManagement.ProcessedLeadSeconds,
            departure+NativeCarrierManagement.ArrivalSuccessLagSeconds}.Where(edge=>edge<=now).DefaultIfEmpty(0).Max();

    /// <summary>
    /// EVIDENCE (savegame reader 2406920 -> 23FD9A0): top-level "fleetCarrier" {fleetCarrierId and marketId as decimal strings, location.current.arrival
    /// {bodyAddr, posX..rotZ}}; the location is written as fleetcarrier/info writes it. A commander without a carrier gets no member (as captured).
    /// </summary>
    internal static string ComposeSavegame(string document,AccountState account)
    {
        // The personal carrier only: the client's savegame reader fills its own fleet-carrier component from this member, while a squadron carrier
        // reaches it through the squadron (member/info squadron_carrier) and the buy reply's squadron branch (INFERENCE, see CARRIER-VENDOR.md).
        if(account.NativeFleetCarrier?.Carrier is not {} personal||OwnedView(account,personal) is not {} view)return document;
        // POLICY: the savegame keeps the proven parked shape (departure null) during a scheduled jump; info and system carry the plan.
        if(view.Owner is {Departure:not null} owner)view=view with{Owner=owner with{Departure=null}};
        var root=JsonNode.Parse(document)!.AsObject();
        var member=JsonNode.Parse(NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            writer.WriteString("fleetCarrierId",view.Id.ToString(CultureInfo.InvariantCulture));writer.WriteString("marketId",view.MarketId.ToString(CultureInfo.InvariantCulture));
            NativeSyntheticPlayers.WriteLocation(writer,view,SystemKey(account,view.System));
            writer.WriteEndObject();
        }));
        root.Remove("fleetCarrier");
        var index=root.Select((pair,i)=>(pair.Key,i)).FirstOrDefault(pair=>pair.Key=="commander").i;
        if(root.ContainsKey("commander"))root.Insert(index,"fleetCarrier",member);else root["fleetCarrier"]=member;
        return root.ToJsonString();
    }

    internal static string CrewName(ulong id,int role)
    {
        var hash=SHA256.HashData(Encoding.ASCII.GetBytes("edo-owned-carrier-crew/"+id.ToString(CultureInfo.InvariantCulture)+"/"+role.ToString(CultureInfo.InvariantCulture)));
        string Word(int at)=>string.Concat(Syllables[hash[at]%Syllables.Length],Syllables[hash[at+1]%Syllables.Length]) is var w?char.ToUpperInvariant(w[0])+w[1..]:"";
        return Word(0)+" "+Word(2);
    }

    /// <summary>Pinned native key pair (same rule as NativeSyntheticPlayers): the saved key for the current system, else address^1.</summary>
    private static string SystemKey(AccountState account,ulong system)=>account.NativeSave is {} save&&save.Profile.CurrentSystem==system
        ?save.Profile.CurrentSystemKey:NativeSystemKeys.Text(system);

    // ---- request fields and logging ----

    /// <summary>Query fields, then the members of a JSON object body or the pairs of a form body (names as sent; body values do not override the query).</summary>
    private static Dictionary<string,string> Fields(IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var fields=new Dictionary<string,string>(query,StringComparer.Ordinal);
        if(body.Length==0||body.Length>MaximumLoggedBody)return fields;
        var text=Encoding.UTF8.GetString(body).Trim();
        if(text.StartsWith('{'))
        {
            try
            {
                using var json=JsonDocument.Parse(text);
                if(json.RootElement.ValueKind==JsonValueKind.Object)
                    foreach(var member in json.RootElement.EnumerateObject())
                        fields.TryAdd(member.Name,member.Value.ValueKind==JsonValueKind.String?member.Value.GetString()??"":member.Value.GetRawText());
            }
            catch(JsonException){}
        }
        else if(text.Contains('='))
            foreach(var pair in text.Split('&',StringSplitOptions.RemoveEmptyEntries))
            {
                var at=pair.IndexOf('=');if(at<=0)continue;
                fields.TryAdd(Uri.UnescapeDataString(pair[..at].Replace('+',' ')),Uri.UnescapeDataString(pair[(at+1)..].Replace('+',' ')));
            }
        return fields;
    }

    /// <summary>The value of the first field whose name equals <paramref name="name"/> ignoring case.</summary>
    private static string? Find(IReadOnlyDictionary<string,string> fields,string name)
        =>fields.FirstOrDefault(pair=>string.Equals(pair.Key,name,StringComparison.OrdinalIgnoreCase)).Value;

    private static ulong ParseId(string text,string field)=>ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is not(0 or ulong.MaxValue)
        ?value:throw new NativeDataException(400,"Invalid native identity: "+field);

    /// <summary>
    /// carrier.vendor.buy, carrier.crew.jobspecifications: method, every query field (q.&lt;name&gt;; token-like names are redacted by the log) and
    /// the body (UTF-8 text, or hex for a binary body). Values the log would redact as long hex/encoded runs are also written split ("|" every 24
    /// characters) so they stay readable.
    /// </summary>
    private static void LogRequest(string @event,string message,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(OfflineDiagnostics.Current is not {} log)return;
        var fields=new Dictionary<string,string?>{["method"]=method,["queryFields"]=string.Join(",",query.Keys),["bodyBytes"]=Number(body.Length)};
        foreach(var (key,value) in query)
        {
            fields["q."+key]=value;
            if(LongRun(value))fields["q."+key+".split"]=Split(value);
        }
        if(body.Length>0)
        {
            var slice=body.AsSpan(0,Math.Min(body.Length,MaximumLoggedBody));
            string text;
            try{text=new UTF8Encoding(false,true).GetString(slice);fields["bodyEncoding"]="utf8";}
            catch(DecoderFallbackException){text=Convert.ToHexStringLower(slice);fields["bodyEncoding"]="hex";}
            for(int part=0,at=0;at<text.Length;part++)
            {
                // Never cut a surrogate pair (the log's JSON writer rejects a lone surrogate).
                var length=Math.Min(3500,text.Length-at);
                if(at+length<text.Length&&char.IsHighSurrogate(text[at+length-1]))length--;
                var chunk=text.Substring(at,length);at+=length;
                fields["body."+part.ToString(CultureInfo.InvariantCulture)]=chunk;
                if(LongRun(chunk))fields["body."+part.ToString(CultureInfo.InvariantCulture)+".split"]=Split(chunk);
            }
        }
        // Logging never fails the request.
        try{log.Write("info","business.carrier",@event,message,fields);}
        catch(ArgumentException){}
    }

    private static bool LongRun(string value)
    {
        var run=0;
        foreach(var c in value){run=char.IsAsciiLetterOrDigit(c)||c is '+' or '/' or '='?run+1:0;if(run>=32)return true;}
        return false;
    }
    private static string Split(string value)=>string.Join("|",value.Chunk(24).Select(chunk=>new string(chunk)));

    private static NativeDataException Refuse(int status,string message,string reason)
    {
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.vendor.refused",message,new Dictionary<string,string?>{["reason"]=reason,["httpStatus"]=Number(status)});
        return new(status,message);
    }
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
}
