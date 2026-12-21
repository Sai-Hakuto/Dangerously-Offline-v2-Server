using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace DangerouslyOffline.Core;

/// <summary>
/// Small stable-host routes found by the route-coverage inventory (testing_tools/living-world/backend/ROUTE-COVERAGE.md).
/// Each reply has the captured shape. Nothing here invents a success for a state change the private world does not model:
/// acknowledgements are either side-effect free on the official server too (presence, chat log, comms), or are documented
/// local no-ops whose reply carries no award. The one route that changes the save (commander/avatar) validates first and
/// leaves the save untouched on any rejection; crime/pay settles the bounties crime/commit recorded (NativeCombatServices).
/// </summary>
internal static class NativeAuxiliaryServices
{
    internal const string Presence="/2.0/elite/commander/presence",TextChatLog="/2.0/elite/user/textchatlog",
        CommsLogin="/2.0/elite/comms/login",CommsLogout="/2.0/elite/comms/logout",Limpets="/2.0/elite/service/limpets",
        ActiveDeposits="/2.0/elite/mining/planetary/activedeposits",BeaconScan="/2.0/elite/survey/beacon/scan",
        AvatarSlots="/2.0/elite/commander/avatarslots",Avatar="/2.0/elite/commander/avatar",CrimePay="/2.0/elite/crime/pay",
        ShipScan="/2.0/elite/ship/scan",TradeDataPrices="/2.0/elite/survey/trade/list/buy",
        ClaimFilters="/2.0/elite/colonisation/claim/candidate_filters",
        Assignments="/2.0/elite/powerplay2/commander/assignments",AssignmentProgress="/2.0/elite/powerplay2/commander/assignments/progress",
        Leaderboard="/2.0/elite/powerplay2/leaderboard/commander",Quota="/2.0/elite/powerplay2/commander/quota",
        CodexArchive="/2.0/elite/codex/archive",Matchmaking="/2.0/elite/multicrew/matchmaking/status",
        VolatileSpawn="/2.0/elite/ship/volatilespawn";
    /// <summary>Every planetary (Rhino rig) mining route; checkdeposit, extract and activedeposits are served by NativePlanetaryMining (docs/srv/RHINO.md, slice R2).</summary>
    internal const string PlanetaryMining="/2.0/elite/mining/planetary/";
    /// <summary>
    /// Any other planetary mining route (none is known: STATIC, exe 334925 names only checkdeposit, extract and activedeposits): 404 and a
    /// mining.planetary.unserved log naming the route, the method, the rig fields (bodyAddr, depositId, chunks), every other query field name
    /// (identity and token fields dropped) and the body size, so a live test shows exactly what the client asks. 404, not the terminal 501: the
    /// client retries a 501 and not a 4xx (the project's unserved-route convention).
    /// </summary>
    private static NativeDataReply UnservedPlanetaryMining(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.OwnCommander(account,query);
        static string Bounded(string value)=>new(value.Take(32).Select(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '.' or '-' or '_'?ch:'?').ToArray());
        var fields=new Dictionary<string,string?>{["method"]=Bounded(method),["route"]=Bounded(path[PlanetaryMining.Length..]),["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)};
        foreach(var key in new[]{"bodyAddr","depositId","chunks"})
            if(query.TryGetValue(key,out var value))fields[key]=Bounded(value);
        fields["otherFields"]=string.Join(",",query.Keys.Where(key=>key is not("bodyAddr" or "depositId" or "chunks" or "cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken"))
            .Order(StringComparer.Ordinal).Take(16).Select(Bounded));
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.mining","mining.planetary.unserved",
            "Planetary (Rhino rig) mining route without a local model; answered 404 (the client stops retrying a 4xx).",fields);
        throw new NativeDataException(404,"Planetary mining is not served locally yet.");
    }
    /// <summary>development categories as captured (id, name, priority, localisation symbol), captured order. Game definitions only.</summary>
    private static readonly (int Id,string Name,int Priority,string Symbol)[] CodexCategories=
    [
        (1,"abandonedsettlement",1,"$Codex_Archive_Category_AbandonedSettlements_Name;"),
        (2,"generationship",2,"$Codex_Archive_Category_GenerationShips_Name;"),
        (3,"thargoid",3,"$Codex_Archive_Category_Thargoid_Name;"),
        (5,"tourist",5,"$Codex_Archive_Category_Tourist_Name;"),
        (0,"other",99,"$Codex_Archive_Category_Other_Name;"),
    ];
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumAvatarBody=512*1024,MaximumIds=64,MaximumTradeSystems=256,MaximumChatBytes=16*1024;
    // 337337 sent 5,076 bytes twice on TEST. Allow up to 1,024 addresses (17 decimal digits plus separator).
    private const int MaximumTradeSystems45=1024,MaximumTradeBytes45=18*MaximumTradeSystems45;
    /// <summary>Captured colonisation claim constants (candidate_filters, all official samples).</summary>
    internal const int ClaimRadius=15;internal const long ClaimCost=25_000_000;
    /// <summary>LOCAL POLICY (owner request 2026-11-14): EDO_COLONISATION_RADIUS overrides the advertised colonisation_radius (1..200 ly); absent or
    /// invalid: the captured <see cref="ClaimRadius"/>. Read at serve time, nothing persisted. Whether the client honours a larger value is a live test.</summary>
    internal const string RadiusVariable="EDO_COLONISATION_RADIUS";
    internal static int ServedClaimRadius()=>ParseClaimRadius(Environment.GetEnvironmentVariable(RadiusVariable));
    internal static int ParseClaimRadius(string? value)
        =>int.TryParse(value?.Trim(),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var radius)
            &&radius is >=1 and <=200?radius:ClaimRadius;

    /// <param name="cleanupSystems">The commander's systems in colonisation cleanup (failed claims, EDO_COLONISATION); null: none.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> now,
        Func<uint,bool>? servedPower=null,Func<AccountState,IReadOnlyList<ulong>>? cleanupSystems=null,Func<NativePowerplayCatalogue?>? powerCatalogue=null,
        Func<NativePowerplayRanks.Table?>? powerRanks=null,Func<AccountState,long>? claimCost=null,NativeSurveyServices? survey=null)
    {
        var served=servedPower??(_=>false);
        if(path.StartsWith(PlanetaryMining,StringComparison.Ordinal))
            return NativePlanetaryMining.Handle(account,method,path,query,body,now)??UnservedPlanetaryMining(account,method,path,query,body);
        if(path is not(Presence or TextChatLog or CommsLogin or CommsLogout or Limpets or BeaconScan or AvatarSlots or Avatar
            or CrimePay or ShipScan or TradeDataPrices or ClaimFilters or Assignments or AssignmentProgress or Leaderboard or Quota
            or CodexArchive or Matchmaking or VolatileSpawn))return null;
        NativeProfileData.OwnCommander(account,query);
        switch(path)
        {
            case Presence:
                // Captured: 204 with an empty body (e.g. location=main_menu). Presence is only shown to friends; none exist locally.
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);Token(query,"location");
                return new(204,"");
            case TextChatLog:
            {
                // Captured: 204. The private server keeps no chat history; the text is bounded and discarded.
                NativeProfileData.Verb(method,"POST");
                if(body.Length>MaximumChatBytes)throw new NativeDataException(413,"Native chat log entry exceeds its bound.");
                Token(query,"type");
                foreach(var field in new[]{"fromUser","toUser"})
                    if(query.TryGetValue(field,out var user)&&!ulong.TryParse(user,NumberStyles.None,CultureInfo.InvariantCulture,out _))
                        throw new NativeDataException(400,"Invalid native chat user: "+field);
                return new(204,"");
            }
            case CommsLogin when method=="GET":
                // The official reply names a chat host and a per-user token. Offline there is no chat host: every member is empty.
                NativeProfileData.NoBody(body);
                // EDO_PUSH (PUSH-CHANNEL.md): only once the runtime's comms socket shims are installed and self-tested (OfflinePushHub.Current live)
                // are a local username and token served. EVIDENCE (reader 824200): the client reads only username and token and then registers
                // over the socket; server is never read. POLICY (fail closed): otherwise the reply stays empty, exactly as before.
                if(OfflinePushHub.Current?.Credentials(account.NativeUserId) is {} push)
                    return NativeDataReply.Json(new{server="",username=push.Username,token=push.Token,list=Array.Empty<string>()});
                return NativeDataReply.Json(new{server="",username="",token="",list=Array.Empty<string>()});
            case CommsLogin:
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
                // EDO_PUSH: the PUT that LoggedIn(true) (82C9D0) and a routed refreshLogin (824C30) send; the refreshLogin probe watches for it.
                OfflinePushHub.Current?.ObserveLoginPut(query.GetValueOrDefault("serverAddr"));
                return NativeDataReply.Json(new{result="OK"});
            case VolatileSpawn:
                // Captured (5 official replies in 4 captures): GET ?cmdrId&fTime[&insideOperation], empty body, 200 {"volatileSpawn":{"isVolatile":bool}}.
                // The client asks at the main menu after the save read and on every operation quit (OPERATIONS.md 2d: 3 of 3 quits, false each time).
                // EVIDENCE (owner run on the remote server, 2026-11-13): a 501 here makes the client disconnect with reason SaveIsVolatile and drop to
                // the main menu instead of returning from the operation. The one official true came at a main menu after a session that ended aboard
                // another player's fleet carrier (a spawn place that may be gone). POLICY: the private world has no such place (no other player's
                // carrier; the save keeps the origin while inside an operation), so the spawn is never volatile.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return NativeDataReply.Json(new JsonObject{["volatileSpawn"]=new JsonObject{["isVolatile"]=false}});
            case CommsLogout:
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
                return NativeDataReply.Json(new{result="OK"});
            case Limpets:
            {
                // Repair limpets on another commander's ship. Solo has no other commanders: the captured zero-ranking reply.
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);Token(query,"svcType");
                foreach(var field in new[]{"qtyHullRepair","qtyCausticDamageRepair","qtyCockpitBreachRepair"})
                    if(query.TryGetValue(field,out var text)&&(!double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var amount)||!double.IsFinite(amount)||amount<0))
                        throw new NativeDataException(400,"Invalid native limpet quantity: "+field);
                return NativeDataReply.Json(new{rankService=0,skillService=0});
            }
            case BeaconScan:
                // Fallback acknowledgement only: OfflineGameData answers this route first (NativeStarsystemCatalog.HandleBeaconScan: the
                // surface-site reveal); the bodies are revealed by PUT survey/trade/buy (NativeSurveyServices.TradeBuy).
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);Address(query,"systemAddr",SystemMask);
                return NativeDataReply.Json(new{result="Success"});
            case AvatarSlots:
            {
                // Every stored Holo-Me slot, the active one mirroring the save profile (NativeAvatarSlots).
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return NativeDataReply.Json(NativeAvatarSlots.Document(Save(account)));
            }
            case Avatar when method=="GET":
            {
                // EVIDENCE (official captures full-20261101-000606, full-20261101-072857, full-20261107-105116; 334925 era; 8 replies): GET ?cmdrIds=<id>[,<id>...]
                // (plural, comma-separated; no cmdrId) with an empty body answers 200 {"avatars":[{"user_id":"<id>","commander_id":"<id>","avatar":"\"<hex>\""}]}:
                // one entry per requested commander in request order, ids as decimal strings, the active avatar only (no avatarXML). The 337337/337764
                // client asks once at startup (REQUEST-CONTRACTS-337337.md; it got 405 before). LOCAL POLICY: solo knows only its own commander's look
                // (user_id = commander_id = the native user id, as the operations wing documents serve it); any other requested id is left out
                // (no official miss was captured). The active avatar is the save profile's (NativeAvatarSlots). A commander without a saved look (the
                // starter, before any Holo-Me save) is left out the same way: no official reply carries an empty avatar, and serving one could let the
                // client store its default look and bypass the starter-identity guard (NativeSavegameUpload, c8cbd960).
                NativeProfileData.NoBody(body);
                var requested=Ids(NativeProfileData.Field(query,"cmdrIds"),ulong.MaxValue);
                if(requested.Count==0)throw new NativeDataException(400,"Native avatar read names no commander.");
                var own=account.NativeUserId.ToString(CultureInfo.InvariantCulture);var avatars=new JsonArray();var look=Save(account).Profile.Avatar;
                foreach(var id in requested)
                    if(id==account.NativeUserId&&look.Length>0)avatars.Add(new JsonObject{["user_id"]=own,["commander_id"]=own,["avatar"]=look});
                return NativeDataReply.Json(new JsonObject{["avatars"]=avatars});
            }
            case Avatar:
            {
                NativeProfileData.Verb(method,"PUT");var save=Save(account);
                var slotText=NativeProfileData.Field(query,"slotId");var activeText=NativeProfileData.Field(query,"active");
                if(!int.TryParse(slotText,NumberStyles.None,CultureInfo.InvariantCulture,out var slotId)||slotId.ToString(CultureInfo.InvariantCulture)!=slotText)
                    throw new NativeDataException(400,"Invalid native avatar slot.");
                if(activeText is not("0" or "1"))throw new NativeDataException(400,"Invalid native avatar activation flag.");
                var (avatar,xml)=AvatarForm(body);
                NativeStationModel.Commit(account,NativeAvatarSlots.Store(save,slotId,activeText=="1",avatar,xml,checked(now()*1000)));
                return NativeDataReply.Json(new{result="OK"});
            }
            case CrimePay:
            {
                // Captured: <total/><credits/><debt/><results><result><faction/><value/><result>OK</result></result></results>.
                // Each requested faction's recorded row is paid (0 when none) and cleared. EVIDENCE (full-20261108-114451, Interstellar Factors at Castle Enterprise, one PUT per
                // faction, on foot): facilitator=1 charges the row plus the 25% broker tithe, fines and bounties alike: an activefine row of 400 charged 500, an activebounty row of
                // 450 charged 563 (562.5 rounded up; the client wrote 562 in its journal). Without the flag the face value is charged.
                // The commander may stand on foot at the station (the ship stays docked), or at another market after a taxi ride (NativeOnFoot.MarketId). POLICY: otherwise payment
                // needs a docked commander, and a total the commander cannot pay is refused with 409 and changes nothing (no captured refusal shape). Paying every bounty
                // also ends a pending surrender (crime/handin), so a commander who left the surrender station is never stranded.
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Save(account);NativeCombatServices.RequireAlive(account);
                var factions=Ids(NativeProfileData.Field(query,"factionIds"),ulong.MaxValue);
                if(factions.Count==0)throw new NativeDataException(400,"Native fine payment names no faction.");
                var ledger=account.NativeCombat;
                NativeShadowBroker.Sweep(account,now());
                var brokered=query.GetValueOrDefault("facilitator")=="1";
                var paid=factions.Select(id=>
                {
                    // The shadow identity's row counts while its ship is in use (docs/SHADOW-BROKER-SPEC.md 5.3): the debt is paid off here too.
                    var value=NativeShadowBroker.Held(account).Where(row=>row.FactionId==id).Sum(row=>row.Value);
                    return (Id:id,Value:brokered?NativeCombatServices.BrokeredFine(value):value);
                }).ToArray();
                var total=paid.Aggregate(0L,(sum,row)=>checked(sum+row.Value));
                if(total>0)
                {
                    if(save.OnFoot?.MarketId is null)NativeStationModel.RequireDockedAt(save,null);
                    if(save.Snapshot.Credits<total)throw new NativeDataException(409,"Insufficient credits to pay the bounties.");
                    save=save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-total}};
                    NativeStationModel.Commit(account,save);
                    NativeCombatServices.ClearCrimeRows(account,factions);
                }
                var results=new XElement("results",paid.Select(row=>new XElement("result",new XElement("faction",row.Id),new XElement("value",row.Value),new XElement("result","OK"))));
                return Xml(new XElement("data",new XElement("total",total),new XElement("credits",save.Snapshot.Credits),new XElement("debt",save.Profile.Debt),results));
            }
            case ShipScan:
            {
                // Authority cargo scan. Captured: newFines, newBounties, legalStates, inventory. The local legal model raises no fines
                // or bounties on a scan, so the reply reports zero, legalStates empty as in every per-ship document (the official reply
                // carries the live rows and the client rebuilds a ship's legal map from it: FRONTIER-JUSTICE-DESIGN.md L5), and the current cargo in the official item shape
                // (captured full-20261027-024126 00:26:15Z: mission cargo carries <mission>; stolen 0; xyz has no save source).
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);var save=Save(account);
                // Captured variants: locationType+locationId (market, bodysite) or neither (10 of 14 official scans, e.g. after a
                // settlement landing); the reply does not depend on them. A half pair is refused.
                if(query.ContainsKey("locationType")||query.ContainsKey("locationId")){Token(query,"locationType");_=Address(query,"locationId",ulong.MaxValue);}
                if(NativeProfileData.Field(query,"factionId") is var faction&&faction!="-1")_=Address(query,"factionId",ulong.MaxValue);
                if(query.TryGetValue("clientSupportsMarking",out var marking)&&marking is not("0" or "1"))throw new NativeDataException(400,"Invalid native marking flag.");
                var inventory=new XElement("inventory","");
                foreach(var row in NativeStationModel.CurrentShip(save).Cargo)inventory.Add(NativeCargoDocuments.Xml(row));
                return Xml(new XElement("data",new XElement("newFines",0),new XElement("newBounties",0),new XElement("legalStates",""),inventory));
            }
            case TradeDataPrices:
            {
                // Galaxy-map trade data offer. Body: CSV of system addresses. Captured: <pricelist><item><systemAddr/><bodies/><price/></item>.
                NativeProfileData.Verb(method,"POST");var marketId=Address(query,"marketId",ulong.MaxValue);
                var v2=NativeContentBuild.LawAndDisorder(account);
                if(body.Length>(v2?MaximumTradeBytes45:4096))throw new NativeDataException(413,"Native trade data request exceeds its bound.");
                var systems=Ids(Encoding.ASCII.GetString(body),SystemMask,v2?MaximumTradeSystems45:MaximumTradeSystems);
                if(v2&&survey is not null)return survey.QuoteTradeData(account,marketId,systems);
                return Xml(new XElement("data",new XElement("pricelist","")));
            }
            case ClaimFilters:
                // Captured (every official sample, 2026-10-25..29, any starsystemAddress): null cooldown lists, colonisation_radius 15,
                // claim_cost 25000000, other_denied_systems []. cleanup_systems named one or two galaxy-wide systems that changed over
                // time independently of the requested system; LOCAL POLICY: only the commander's own cancelled claims are in cleanup locally
                // (EVIDENCE capture 2026-11-13: after claim/cancel the next replies listed the released system), so the list is empty unless
                // EDO_COLONISATION is on and a claim was cancelled (NativeColonisationServices).
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);Address(query,"starsystemAddress",SystemMask);
                return NativeDataReply.Json(new{commander_cooldown_systems=(object?)null,initial_cooldown_systems=(object?)null,colonisation_radius=ServedClaimRadius(),
                    claim_cost=claimCost?.Invoke(account)??ClaimCost,cleanup_systems=cleanupSystems?.Invoke(account)??Array.Empty<ulong>(),other_denied_systems=Array.Empty<ulong>()});
            case Assignments:
                // Personal assignments of a pledged commander (NativePowerplayAssignments); an unpledged one gets the captured empty form.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return NativePowerplayAssignments.Assignments(account,now(),served,powerCatalogue?.Invoke());
            case AssignmentProgress:
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return NativePowerplayAssignments.Progress(account,now(),served);
            case Leaderboard:
                // Only the player's actual score contributes to rewards.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return NativePowerplayAssignments.Leaderboard(account,now(),served,powerRanks?.Invoke());
            case CodexArchive:
            {
                // Captured (2 of 2): {total, categories[{id,name,priority,localised,total,archives}]}: the category catalogue plus the
                // commander's own archive entries. Locally only tourist-beacon scans archive anything (NativeScannableServices): the
                // "tourist" category lists them oldest first as captured {id, time, subject, body (hex), originSystemAddress,
                // originSystemName} (full-20261029-213852 19:51Z); every other category is empty.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);Token(query,"language");
                var categories=new JsonArray();var total=0;
                foreach(var (id,name,priority,symbol) in CodexCategories)
                {
                    var archives=new JsonArray();
                    if(name=="tourist")
                        foreach(var entry in account.NativeScannables.Archives)
                            archives.Add(new JsonObject{["id"]=entry.Id,["time"]=entry.Time,["subject"]=NativeInboxMessage.Hex(entry.Subject),
                                ["body"]=NativeInboxMessage.Hex(entry.Body),["originSystemAddress"]=entry.OriginSystemAddress,["originSystemName"]=entry.OriginSystemName});
                    total+=archives.Count;
                    categories.Add(new JsonObject{["id"]=id,["name"]=name,["priority"]=priority,["localised"]=symbol,["total"]=archives.Count,["archives"]=archives});
                }
                return NativeDataReply.Json(new JsonObject{["total"]=total,["categories"]=categories});
            }
            case Matchmaking:
                // Captured (6 of 6, identical): status online, count 0, maxCount 99, and a server-localised activity catalogue. Multicrew
                // has no other crew offline: the idle answer keeps the status members and lists no activity (the localised catalogue
                // text is not reproduced). protocolVersion is checked as a number only.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);Token(query,"language");
                if(!uint.TryParse(NativeProfileData.Field(query,"protocolVersion"),NumberStyles.None,CultureInfo.InvariantCulture,out _))
                    throw new NativeDataException(400,"Invalid native protocol version.");
                return Xml(new XElement("data",new XElement("status","online"),new XElement("count",0),new XElement("maxCount",99),new XElement("activities","")));

            default: // Quota
                // The Power Contact quotas (NativePowerContactServices, POLICY numbers): the units left in the current window and when it refreshes
                // (EVIDENCE: the parser 1F3E0E0 reads an absolute unix time; 0 = no running window). An unpledged commander keeps the captured zeros.
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                if(!NativePowerplayAssignments.Pledged(account,served))
                    return NativeDataReply.Json(new{commodityQuota=0,commodityQuotaRefresh=0,resourceQuota=0,resourceQuotaRefresh=0});
                return NativeDataReply.Json(NativePowerContactServices.QuotaDocument(account,now()));
        }
    }
    /// <summary>The save with the editable inventory applied (credits, cargo), as every other station service reads it.</summary>
    private static NativeCommanderSave Save(AccountState account)=>NativeStationModel.Current(account);
    private static void Token(IReadOnlyDictionary<string,string> query,string field)
    {
        var text=NativeProfileData.Field(query,field);
        if(text.Length is 0 or >64||text.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('_' or '-')))throw new NativeDataException(400,"Invalid native token: "+field);
    }
    private static ulong Address(IReadOnlyDictionary<string,string> query,string field,ulong mask)=>
        ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0&&(value&~mask)==0
            ?value:throw new NativeDataException(400,"Invalid native identifier: "+field);
    /// <summary>Comma-separated decimal ids (at most <paramref name="maximum"/> distinct, nonzero); an empty list is allowed.</summary>
    internal static List<ulong> Ids(string text,ulong mask,int maximum=MaximumIds)
    {
        var ids=new List<ulong>();
        if(text.Trim().Length==0)return ids;
        HashSet<ulong>? seen=maximum>MaximumTradeSystems?new():null;
        foreach(var part in text.Split(','))
        {
            if(!ulong.TryParse(part.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0||(id&~mask)!=0)throw new NativeDataException(400,"Invalid native id list.");
            if(seen?.Add(id)??!ids.Contains(id))ids.Add(id);
            if(ids.Count>maximum)throw new NativeDataException(400,"Native id list exceeds its bound.");
        }
        return ids;
    }
    /// <summary>
    /// Captured body: <c>avatar="&lt;hex&gt;"&amp;avatarXML="&lt;xml&gt;"</c>, not URL-encoded; the official server stores and returns
    /// both values verbatim, quotes included. The XML can itself contain '&amp;', so the split is at the literal second key.
    /// </summary>
    private static (string Avatar,string Xml) AvatarForm(byte[] body)
    {
        if(body.Length is 0 or >MaximumAvatarBody)throw new NativeDataException(400,"Invalid native avatar body length.");
        var text=Encoding.UTF8.GetString(body);
        const string first="avatar=",second="&avatarXML=";
        var split=text.IndexOf(second,StringComparison.Ordinal);
        if(!text.StartsWith(first,StringComparison.Ordinal)||split<first.Length)throw new NativeDataException(400,"Native avatar body requires avatar and avatarXML.");
        var avatar=text[first.Length..split];var xml=text[(split+second.Length)..];
        if(avatar.Length<2||avatar[0]!='"'||avatar[^1]!='"'||avatar[1..^1].Any(c=>!char.IsAsciiHexDigit(c)))throw new NativeDataException(400,"Native avatar must be quoted hexadecimal.");
        if(xml.Length<2||xml[0]!='"'||xml[^1]!='"')throw new NativeDataException(400,"Native avatar XML must be quoted.");
        return (avatar,xml);
    }
    private static NativeDataReply Xml(XElement root)=>new(200,XmlHeader+root.ToString(SaveOptions.DisableFormatting));
}
