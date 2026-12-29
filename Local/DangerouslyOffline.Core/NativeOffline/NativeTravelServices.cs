using System.Globalization;
using DangerouslyOffline.Client;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>Resolves a hyperspace destination before commit; see NativeStarsystemCatalog.ResolveDestination.</summary>
internal delegate bool HyperspaceDestinationResolver(AccountState account,ulong destination,out NativeSystemMetadata? restore);

/// <summary>
/// Movement/travel acknowledgements. Hyperspace and fuel scooping mutate the private save;
/// multiscan records scanned ids and the surface-mapping scan (DSS) its bits in the account's exploration ledger; the other
/// routes acknowledge without a
/// trade-route or danger model.
/// </summary>
internal static class NativeTravelServices
{
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>
    /// Absolute fuel tolerance in tonnes for client-reported fuel arithmetic (hyperspace
    /// fuelLvl-previous, scoop fuelQty-previous-fuelDelta). It only absorbs float32 rounding of
    /// the client's values. It never raises the committed level: the server bound (previous for
    /// hyperspace, previous+max(fuelDelta,0) for scoop) caps what is stored. A jump to the current
    /// system whose level is within the tolerance above the stored one is a retry of an already
    /// committed (possibly clamped) jump and is answered without a second debit. It is NOT a
    /// minimum scoop step: captured scoop steps go down to 0.0088 t and are credited.
    /// </summary>
    internal const float FuelTolerance=0.01f;

    /// <param name="settled">The settled rule of NativeSurveyServices.Settled (SettledPolicy): the multiscan reply names no own discoverer there. Null: none settled.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver resolveDestination,Func<ulong,bool>? settled=null)
    {
        if(path is not("/2.0/elite/commander/hyperspace" or "/2.0/elite/commander/indanger" or "/2.0/elite/commander/approachbody"
            or "/2.0/elite/starsystem/traderoutes" or "/2.0/elite/survey/info/lite"
            or "/2.0/elite/survey/body/multiscan" or "/2.0/elite/survey/body/scan" or "/2.0/elite/powerplay2/ship/scan"))return null;
        NativeProfileData.OwnCommander(account,query);
        switch(path)
        {
            case "/2.0/elite/powerplay2/ship/scan":
            {
                // The captured reply is {}. NativePowerplayAssignments.Observe credits a matching assignment after success.
                // The body is client scan data this server does not model. Only its size is bounded.
                // (PUT ship/scan is the unrelated authority cargo scan, see NativeAuxiliaryServices.)
                NativeProfileData.Verb(method,"POST");_=Address(query,"systemAddr",SystemMask);
                if(body.Length>1<<20)throw new NativeDataException(400,"Native ship scan body is too large.");
                return NativeDataReply.Json(new System.Text.Json.Nodes.JsonObject());
            }
            case "/2.0/elite/commander/hyperspace":
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeCombatServices.RequireAlive(account);
                {
                    var jumped=Hyperspace(account,query,resolveDestination);
                    // A committed jump leaves the approached body behind (the defended scan site's body gate, NativeScanSiteCover).
                    if(account.NativeMissions is {} missions)missions.ApproachedBody=0;
                    NativeSettlementAlarms.Shared.Approach(account.NativeUserId,0);
                    return jumped;
                }
            case "/2.0/elite/commander/indanger":
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
                // Acknowledged only; no local rule consumes the danger flag.
                if(NativeProfileData.Field(query,"inDanger") is not("0" or "1"))throw new NativeDataException(400,"Invalid native danger flag.");
                return new(204,"");
            case "/2.0/elite/commander/approachbody":
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                {
                    // The approached body is remembered for the defended scan site's body gate (NativeScanSiteCover), and with its time for the
                    // crime2 pre-script mission cover (NativeSettlementAlarms.RecentApproach: a few minutes, until a settlement visit starts or ends).
                    var approached=Address(query,"bodyAddr",ulong.MaxValue);
                    if(account.NativeMissions is {} missions)missions.ApproachedBody=approached;
                    NativeSettlementAlarms.Shared.Approach(account.NativeUserId,approached);
                    return NativeDataReply.Json(new{status="OK"});
                }
            case "/2.0/elite/starsystem/traderoutes":
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
                _=Address(query,"systemAddr",SystemMask);
                // No local trade-route model exists, so nothing is sold by this route. Queued terminal payments may have settled just before
                // (OfflineGameData.SettleInFlight, at a docking or nav beacon scan).
                if(NativeProfileData.Field(query,"cost")!="0")throw new NativeDataException(409,"Local trade-route data has no price.");
                if(!long.TryParse(NativeProfileData.Field(query,"finalBalance"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _))
                    throw new NativeDataException(400,"Invalid native trade-route balance.");
                // The official shape {traderoutes, credits, debt} (members in this order, as captured): the client stores credits and debt as its absolute
                // balance (client 334925 3B358B0 -> balance component +0xA0; PAYMENT-SETTLE-MOMENTS.md section 2), so an in-flight settlement reaches the
                // cockpit at once and a drifted client re-syncs. debt is the save's profile debt, as in the station service replies. No save: routes only.
                if(account.NativeSave is null)return NativeDataReply.Json(new{traderoutes=Array.Empty<object>()});
                var save=NativeStationModel.Current(account);
                return NativeDataReply.Json(new System.Text.Json.Nodes.JsonObject{["traderoutes"]=new System.Text.Json.Nodes.JsonArray(),
                    ["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt});
            }
            case "/2.0/elite/survey/info/lite":
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                var system=Address(query,"systemAddr",SystemMask);
                // PROVEN (official timelines, e.g. two systems answered 202 before the commander's first jump into them and 200 after):
                // a system this commander has been in answers 200 with its system key (the pinned pair rule of fleetcarrier/system
                // and starsystem/key). Visited = the current system or one in the exploration ledger (the arrival multiscan records it).
                if(account.NativeSave is {} save&&(save.Profile.CurrentSystem==system||account.NativeExploration.Systems.Any(value=>value.SystemAddress==system)))
                {
                    var key=save.Profile.CurrentSystem==system?save.Profile.CurrentSystemKey:NativeSystemKeys.Text(system);
                    return new(200,XmlHeader+"<data><status>200</status><message>OK</message><systemKey>"+key+"</systemKey></data>");
                }
                // Not visited: the official 202 with a 13-character base-36 tag, derived locally so repeated requests are stable.
                var hash=BitConverter.ToUInt64(SHA256.HashData(Encoding.ASCII.GetBytes("survey-lite:"+system.ToString(CultureInfo.InvariantCulture))),0);
                var tag=new StringBuilder();
                for(var i=0;i<13;i++){tag.Insert(0,"0123456789abcdefghijklmnopqrstuvwxyz"[(int)(hash%36)]);hash/=36;}
                return new(202,XmlHeader+"<data><status>202</status><message>Not found</message><tag>"+tag+"</tag></data>");
            }
            case "/2.0/elite/survey/body/scan":
                return SurfaceScan(account,method,query,body);
            default:
            {
                NativeProfileData.Verb(method,"POST");
                var system=Address(query,"systemAddr",SystemMask);
                if(!ulong.TryParse(NativeProfileData.Field(query,"bitmaskOverlay"),NumberStyles.None,CultureInfo.InvariantCulture,out _))
                    throw new NativeDataException(400,"Invalid native scan overlay.");
                // Captured bodies are a comma-separated list of the system address and/or its body ids
                // ((bodyIndex << 55) | systemAddress), up to several per request.
                var ids=body.Length is 0 or >4096?[]:Encoding.ASCII.GetString(body).Trim().Split(',');
                if(ids.Length is 0 or >64||ids.Any(text=>!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||(id&SystemMask)!=system))
                    throw new NativeDataException(400,"Native multiscan body must list the system address or its body ids.");
                // Durable exploration write: the shared dead-commander gate (409, nothing recorded) applies as on every
                // other state-changing route.
                NativeCombatServices.RequireAlive(account);
                // Captured replies (31 pairs) echo EVERY requested id in knownSystems/starSystem (always exactly one),
                // together with the ids this commander sent earlier for the same system; without the echo the client
                // re-sends every ~5 s. Ids are recorded only after the whole request validated.
                var known=account.NativeExploration.Record(system,ids.Select(text=>ulong.Parse(text,NumberStyles.None,CultureInfo.InvariantCulture)),
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return new(200,XmlHeader+MultiscanReply(account,system,known,settled?.Invoke(system)==true));
            }
        }
    }

    private static NativeDataReply Hyperspace(AccountState account,IReadOnlyDictionary<string,string> query,HyperspaceDestinationResolver resolveDestination)
    {
        // Order: request shape (400) -> idempotent retry -> fuel arithmetic (409) -> destination (409) -> commit.
        var system=Address(query,"systemAddr",SystemMask);
        var level=Quantity(query,"fuelLvl");_=Quantity(query,"fuelUsed"); // shape-checked (400) only, see below
        if(account.NativeSave is not{} baseline)throw new NativeDataException(409,"Native vessel is not initialized.");
        var current=NativeStationModel.Current(account);
        var ship=NativeStationModel.CurrentShip(current);
        if(level>ship.Fuel.Capacity)throw new NativeDataException(409,"Native fuel exceeds the recorded tank bound.");
        var key=NativeSystemKeys.For(system);
        // Pinned native pair check (see NativeFullSavegameDocument.ValidateProfile).
        if(key==system||((key>>51)&0x1FF0UL)!=((key^system)&0x1FF0UL))throw new NativeDataException(400,"Native system address fails the key pair check.");
        var keyText=key.ToString(CultureInfo.InvariantCulture);
        // A retry of an already committed jump (same destination and resulting fuel) answers the same
        // result without debiting fuel again; it must precede the fuel arithmetic below. The committed
        // level may have been clamped to the server bound, so the reported level can sit up to
        // FuelTolerance above the stored one.
        if(system==baseline.Profile.CurrentSystem&&baseline.Profile.CurrentSystemKey==keyText&&IsRetry(level,ship.Fuel.Level))return Reply(system,keyText);
        // A jump never adds fuel: the reported level may not exceed the stored one (plus rounding).
        // LOCAL POLICY (owner test 2026-11-25 01:00Z): a fuel scoop 1 s before the jump is not reported yet (the client sends
        // fuel/set later), and refusing the jump drops the commander to the menu. A gain up to the tank bound (checked above) is
        // therefore accepted and committed; it is logged. Single-player server: no anti-cheat value in refusing it.
        // fuelUsed is NOT checked against the stored level: official accepted jumps whose fuelLvl equals the previous
        // level although fuelUsed > 0 (capture 203347), so level - fuelUsed is no server-side bound. A lower level is fuel
        // burned between client reports.
        if(level-ship.Fuel.Level>FuelTolerance)
            OfflineDiagnostics.Current?.Write("warning","data.authority","hyperspace.fuel.unreported-gain",
                "The jump reported more fuel than stored (an unreported scoop or refuel); the reported level is kept.",
                new Dictionary<string,string?>{["stored"]=ship.Fuel.Level.ToString("0.###",CultureInfo.InvariantCulture),
                    ["reported"]=level.ToString("0.###",CultureInfo.InvariantCulture)});
        var committed=level-ship.Fuel.Level>FuelTolerance?level:Math.Min(level,ship.Fuel.Level);
        // The destination's starsystem document must be servable before the jump is committed;
        // otherwise the very next starsystem request would fail. Nothing is changed on rejection.
        NativeSystemMetadata? metadata;
        if(system==baseline.Profile.CurrentSystem)metadata=baseline.SystemMetadata;
        else if(!resolveDestination(account,system,out metadata))
            throw new NativeDataException(409,"No starsystem document is available for the hyperspace destination.");
        // TEMPORARY AUTHORED POSE POLICY (not the official arrival algorithm): the saved state requires
        // commander/vessel UA frames and system metadata to reference the current system, so only the
        // address is moved and the old local pose is kept until the client's savegame upload replaces it.
        var vessels=baseline.Snapshot.Vessels.Select(value=>value.Id!=ship.Id?value:value with
        {
            Fuel=value.Fuel with{Level=committed},
            Location=value.Location with{Address=system},MarketLocation=null,
            LastLocation=value.Location,LastMarketLocation=value.MarketLocation
        }).ToArray();
        var candidate=baseline with
        {
            Profile=baseline.Profile with{CurrentSystem=system,CurrentSystemKey=keyText},
            Snapshot=baseline.Snapshot with{Vessels=vessels,Location=baseline.Snapshot.Location with{Address=system}},
            // Authored metadata is restored when returning to its system; none is fabricated for pack systems.
            SystemMetadata=metadata?.Address==system?metadata:null
        };
        Commit(account,candidate,"hyperspace");
        var arrival=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        account.NativeExploration.Visit(baseline.Profile.CurrentSystem,arrival);
        account.NativeExploration.Visit(system,arrival);
        return Reply(system,keyText);
    }

    /// <summary>
    /// Captured scoop shape: PUT /2.0/elite/fuel/set?fuelQty=&lt;float&gt;&amp;fuelDelta=&lt;float&gt; (official 204, empty body).
    /// Distinct from the refuel shape (level/reserve/finalCredits) handled by NativeShipData, which delegates here.
    /// fuelQty is the absolute new level; fuelDelta is the signed change since the previous report (captured official
    /// requests carry negative deltas, e.g. -0.91, answered 204). Accepts fuelQty in [0, capacity], |fuelDelta| &lt;= capacity
    /// and fuelQty &lt;= previous + max(fuelDelta, 0) + <see cref="FuelTolerance"/> (a burn never creates fuel), and commits
    /// min(fuelQty, previous + max(fuelDelta, 0)). Because the request sets an absolute level, a retry re-sets the same value
    /// and needs no special case; scoop steps smaller than the tolerance (captured: 0.0088 t) are credited.
    /// </summary>
    internal static NativeDataReply Scoop(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
        var quantity=Quantity(query,"fuelQty");var delta=SignedQuantity(query,"fuelDelta");
        if(account.NativeSave is not{} baseline)throw new NativeDataException(409,"Native vessel is not initialized.");
        var current=NativeStationModel.Current(account);
        var ship=NativeStationModel.CurrentShip(current);
        if(quantity>ship.Fuel.Capacity||Math.Abs(delta)>ship.Fuel.Capacity)throw new NativeDataException(409,"Native fuel exceeds the recorded tank bound.");
        // One-sided like hyperspace: fuel burned while scooping (or a negative delta) lowers fuelQty; only a gain beyond
        // previous+fuelDelta is rejected.
        var bound=ship.Fuel.Level+Math.Max(0f,delta);
        if(quantity-bound>FuelTolerance)throw new NativeDataException(409,"Native scoop fuel exceeds the previous level plus the scooped amount.");
        // The tolerance only accepts rounding; it never commits more than previous+fuelDelta.
        var committed=Math.Min(quantity,bound);
        // Absolute set: a repeated request leaves the level unchanged and commits nothing.
        if(committed==ship.Fuel.Level)return new(204,"");
        // Keep the inventory's original cargo row keys (see NativeShipData refuel).
        var vessels=baseline.Snapshot.Vessels.Select(value=>value.Id==ship.Id?value with{Fuel=value.Fuel with{Level=committed}}:value).ToArray();
        Commit(account,baseline with{Snapshot=baseline.Snapshot with{Vessels=vessels}},"scoop");
        return new(204,"");
    }

    private static void Commit(AccountState account,NativeCommanderSave candidate,string operation)
    {
        if(account.Commander.Revision is long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");
        try{candidate.ValidateCurrent(new AccountState{NativeUserId=account.NativeUserId,NativeSave=candidate,Commander=account.Commander});}
        catch(Exception error)when(error is OverflowException or ArgumentException or InvalidOperationException)
        {throw new NativeDataException(409,"Native "+operation+" result is inconsistent with the private state.");}
        account.NativeSave=candidate;account.Commander.Revision=checked(account.Commander.Revision+1);
    }
    /// <summary>The reported level equals the stored one or exceeds it by at most the tolerance the commit clamped away.</summary>
    private static bool IsRetry(float reported,float stored)=>reported>=stored&&reported-stored<=FuelTolerance;
    internal static NativeDataReply Reply(ulong system,string key)=>new(200,XmlHeader+"<data><systemKey>"+key+"</systemKey><systemaddress>"
        +system.ToString(CultureInfo.InvariantCulture)+"</systemaddress><nextEnc></nextEnc></data>");
    /// <summary>
    /// Captured element order: newDiscoveries, survey, knownSystems/starSystem{systemAddr, bodies/item*}. Each item is
    /// bitmask, bodyAddr, commanderName (hex UTF-8), discovererNames/item, discoverers/item{id,xuid,name}.
    /// newDiscoveries carries codex records (never body ids) in the captures, so it stays empty: there is no local codex.
    /// bitmask is 7 in every captured item regardless of bitmaskOverlay. LOCAL POLICY: no capture shows the requester as
    /// discoverer, so every recorded id is attributed to this commander in the captured non-legacy form (real id + names).
    /// </summary>
    /// <summary>Highest accepted mapping bit index (the captured requests send 1 and 3; the reply bitmask is a 32-bit field).</summary>
    internal const int MaximumMappingBit=31;

    /// <summary>
    /// PUT survey/body/scan?cmdrId&amp;bodyAddr&amp;systemAddr&amp;bit&amp;efficient (empty body), sent when a surface mapping (DSS
    /// probes) completes. Captured (2 of 2, 200): <c>&lt;data&gt;&lt;bitmask/&gt;[&lt;organics&gt;&lt;totalExpected/&gt;&lt;unlogged/&gt;&lt;/organics&gt;]
    /// &lt;survey&gt;OK&lt;/survey&gt;&lt;bodyAddr/&gt;&lt;/data&gt;</c>, bodyAddr echoing the request. bit=1 answered bitmask 3, bit=3 answered 8.
    /// <para>Official full-20261119-211907 calls 381 and 467: FSS replies 7, then DSS replies 15. A standalone DSS can
    /// reply 8 (full-20261026-204051 call 1067). Bit 1 also carries bit 0. <c>organics</c> is sent as 0/0 because no
    /// local biology model exists (no expected or unlogged organics are ever claimed). The bits and the efficient flag are recorded in the exploration ledger
    /// (durable write: the dead-commander gate applies, nothing is recorded on any refusal). No credits are awarded here (the
    /// mapping value is paid through Universal Cartographics, not this route).</para>
    /// </summary>
    private static NativeDataReply SurfaceScan(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
        var system=Address(query,"systemAddr",SystemMask);
        var bodyAddress=Address(query,"bodyAddr",ulong.MaxValue);
        if((bodyAddress&SystemMask)!=system)throw new NativeDataException(400,"Native scanned body is not in the named system.");
        if(!int.TryParse(NativeProfileData.Field(query,"bit"),NumberStyles.None,CultureInfo.InvariantCulture,out var bit)||bit>MaximumMappingBit)
            throw new NativeDataException(400,"Invalid native mapping bit.");
        var efficient=NativeProfileData.Field(query,"efficient") is var flag&&flag is not("0" or "1")
            ?throw new NativeDataException(400,"Invalid native mapping efficiency flag."):flag=="1";
        NativeCombatServices.RequireAlive(account);
        var bits=(1u<<bit)|(bit==1?1u:0u);
        // The efficient flag feeds the ×1.25 mapping bonus of the cartographics sale (EXPLORATION-PAYOUTS.md).
        var bitmask=account.NativeExploration.RecordMapping(system,bodyAddress,bits,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),efficient);
        // A full scan carries the lower data bits on the wire only. Keep the raw ledger bits for credit and payouts.
        if((bitmask&NativeSurveyServices.DetailedScanBit)!=0||
            (bitmask&NativeSurveyServices.SurfaceScanBit)!=0&&account.NativeExploration.Systems.Any(entry=>
                entry.SystemAddress==system&&entry.Bodies.Contains(bodyAddress)))bitmask|=7;
        return new(200,XmlHeader+"<data><bitmask>"+bitmask.ToString(CultureInfo.InvariantCulture)
            +"</bitmask><organics><totalExpected>0</totalExpected><unlogged>0</unlogged></organics><survey>OK</survey><bodyAddr>"
            +bodyAddress.ToString(CultureInfo.InvariantCulture)+"</bodyAddr></data>");
    }

    /// <param name="settled">A settled system (NativeSurveyServices.SettledPolicy): each item keeps bitmask 7 (15 with DSS) with an empty
    /// discoverers block, the official form of a body someone else discovered (here: nobody named, as official bubble systems answer); a honk reveal there
    /// is beacon-like known data (3).</param>
    internal static string MultiscanReply(AccountState account,ulong system,IReadOnlyList<ulong> known,bool settled=false)
    {
        var name=Convert.ToHexStringLower(Encoding.UTF8.GetBytes(string.IsNullOrEmpty(account.Commander.Name)?account.DisplayName:account.Commander.Name));
        var commander=account.NativeUserId.ToString(CultureInfo.InvariantCulture);
        var text=new StringBuilder("<data><newDiscoveries></newDiscoveries><survey>OK</survey><knownSystems><starSystem><systemAddr>")
            .Append(system.ToString(CultureInfo.InvariantCulture)).Append("</systemAddr><bodies>");
        var entry=account.NativeExploration.Systems.FirstOrDefault(value=>value.SystemAddress==system);
        var dss=NativeSurveyServices.DssBodies(entry);
        foreach(var id in known)
        {
            text.Append("<item><bitmask>").Append(dss.Contains(id)?"15":"7").Append("</bitmask><bodyAddr>").Append(id.ToString(CultureInfo.InvariantCulture)).Append("</bodyAddr>");
            if(settled)text.Append("<discoverers></discoverers></item>");
            else text.Append("<commanderName>").Append(name).Append("</commanderName><discovererNames><item>").Append(name)
                .Append("</item></discovererNames><discoverers><item><id>").Append(commander).Append("</id><xuid>0</xuid><name>").Append(name)
                .Append("</name></item></discoverers></item>");
        }
        // CAPTURED (official multiscan replies after PUT survey/trade/buy, 2026-11-13): the system's nav beacon bodies are listed too, with
        // bitmask 3, until the commander's own scan turns them to 7 (a honk-revealed one is no longer beacon data: survey/info serves it as 7; unrequested items are ignored by the client anyway, docs/HONK-REVEAL.md). INFERRED: the bare item (official ones carry the other discoverer's
        // credit, which survey/info serves here).
        if(entry is not null)
        {
            var own=known.ToHashSet();
            own.UnionWith(dss);
            // An own FSS scan is an own discovery too (survey/info serves it as 7, NativeSurveyServices.SystemView.Detailed): never listed as beacon data.
            foreach(var record in entry.Mapped)if((record.Bitmask&NativeSurveyServices.DetailedScanBit)!=0)own.Add(record.BodyAddress);
            foreach(var id in settled?entry.Purchased.Union(entry.Honked):entry.Purchased)
                if(!own.Contains(id)&&(settled||!entry.Honked.Contains(id)))text.Append("<item><bitmask>3</bitmask><bodyAddr>").Append(id.ToString(CultureInfo.InvariantCulture)).Append("</bodyAddr></item>");
        }
        return text.Append("</bodies></starSystem></knownSystems></data>").ToString();
    }
    private static ulong Address(IReadOnlyDictionary<string,string> query,string field,ulong maximum)
        =>ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0&&value<=maximum
            ?value:throw new NativeDataException(400,"Invalid native address: "+field);
    private static float SignedQuantity(IReadOnlyDictionary<string,string> query,string field)
    {
        var text=NativeProfileData.Field(query,field);
        if(float.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var value)&&float.IsFinite(value))return value;
        throw new NativeDataException(400,"Invalid native quantity: "+field);
    }
    private static float Quantity(IReadOnlyDictionary<string,string> query,string field)
    {
        return NativeStationModel.Quantity(query,field);
    }
}
