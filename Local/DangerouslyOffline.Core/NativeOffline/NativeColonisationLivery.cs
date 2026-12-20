using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Fitting a station livery to the architect's colony port (docs/COLONISATION-PORT-FEATURES.md section 3). No official capture holds the call; the shape
/// is the client's own code (exe 334925):
/// <list type="bullet">
/// <item>The request class 0x4770000 is "2.0/elite/starport/owner/livery", method code 3 (PUT, as fleetcarrier/owner/livery 0x4788420), the same
/// base request class and vtable 0x14511F9D0. Its sender 0x340B6F0 appends <c>&amp;marketId=&lt;id&gt;</c> (the carrier's 0x344BF70 appends
/// &amp;fleetCarrierId=) and posts a JSON body.</item>
/// <item>Fit (sender 0x4845F30, the carrier's twin 0x4845320): body <c>{"modules":{&lt;slot&gt;:&lt;item name&gt;}}</c>; remove (0x4847940): the same object
/// built by 0x4768D00 with a non-string value (the carrier's removal arrives as <c>{"modules":{"PaintJob":null}}</c>, live v38).</item>
/// <item>The slot name comes from the panel's item source (vt+0x98) and is NOT known; the carrier's slots are PaintJob, Layout, etc., and the market
/// document's key is <c>livery_modules.stationlivery</c>. POLICY: the module name decides (any slot is accepted; every slot name is logged).</item>
/// <item>The reply reader was not traced. INFERENCE: 2xx is success (the carrier screen's equal sender proceeds on 2xx); the reply is
/// <c>{"livery_modules":{"stationlivery":name|null}}</c>, the market document's own member.</item>
/// </list>
/// POLICY: only the architect's own established port, only a livery of the port's station family (Economy.ColonyPortLiveries), free (the store lists
/// them owned). The fit is stored on the station record; its time moves the system document's stamp (ColonyPortSite.LiveryStamp) and the document is
/// rebuilt and announced (systemDataChanged), as a rename. The client also listens for a "stationLiveryUpdate" push (0x1C44E10) whose payload is
/// unknown, so it is not sent.
/// </summary>
internal sealed partial class NativeColonisationServices
{
    internal const string StarportLivery="/2.0/elite/starport/owner/livery";
    /// <summary>The slot name the market document uses (livery_modules.stationlivery); another slot is accepted and logged as unexpected.</summary>
    internal const string StationLiverySlot="StationLivery";

    private NativeDataReply FitLivery(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.OwnCommander(account,query);
        var market=RenameMarketId(query);
        void Log(string level,string outcome,string? slot=null,string? livery=null,string? detail=null)=>OfflineDiagnostics.Current?.Write(level,"business.colonisation",
            "colonisation.port.livery","starport/owner/livery: "+outcome,new Dictionary<string,string?>
            {
                ["method"]=method,["marketId"]=market is {} value?Number(value):LogText(query.GetValueOrDefault("marketId")),["outcome"]=outcome,["slot"]=slot,
                ["livery"]=livery,["bodyBytes"]=body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),["detail"]=detail,
                ["queryKeys"]=string.Join(",",query.Keys.Where(key=>key is not("authToken" or "machineToken" or "machineId")).Order(StringComparer.Ordinal).Select(LogText)),
            });
        if(!Enabled){Log("warning","colonisation-off");throw new NativeDataException(404,"Station customisation needs playable colonisation on this server.");}
        if(method is not("PUT" or "POST")){Log("warning","method");throw new NativeDataException(405,"Invalid native method.");}
        if(body.Length is 0 or >MaximumBody){Log("warning","body-size");throw new NativeDataException(400,"The station livery body is missing or too large.");}
        // The architect's own established port (the rename refactor replaced RenamablePort with RenameColonies).
        var claim=market is {} id?RenameColonies(account).LastOrDefault(colony=>colony.Station!.MarketId==id):null;
        if(claim is null){Log("warning","not-the-architects-port");throw new NativeDataException(404,"Only the architect's own colony port can be customised.");}
        var station=claim.Station!;
        var family=ColonyPortLiveries.FamilyOf(claim.TemplateId);
        JsonDocument json;
        try{json=JsonDocument.Parse(body);}
        catch(JsonException){Log("warning","body-not-json",detail:LogText(System.Text.Encoding.UTF8.GetString(body)));throw new NativeDataException(400,"The station livery body is not JSON.");}
        var chosen=station.Livery;
        using(json)
        {
            if(json.RootElement.ValueKind!=JsonValueKind.Object||!json.RootElement.TryGetProperty("modules",out var modules)||modules.ValueKind!=JsonValueKind.Object
                ||!modules.EnumerateObject().Any())
            {
                Log("warning","body-shape",detail:LogText(json.RootElement.GetRawText()));
                throw new NativeDataException(400,"The station livery body has no modules object.");
            }
            if(modules.EnumerateObject().Count()>8){Log("warning","body-shape",detail:"more than 8 slots");throw new NativeDataException(400,"The station livery body names too many slots.");}
            foreach(var member in modules.EnumerateObject())
            {
                var slot=LogText(member.Name);
                // Every slot is logged: the panel's slot name is not known from static evidence (class summary).
                if(!string.Equals(member.Name,StationLiverySlot,StringComparison.OrdinalIgnoreCase))Log("info","slot-name-seen",slot,detail:"the slot is accepted; the module name decides");
                if(member.Value.ValueKind==JsonValueKind.Null){chosen=null;continue;}
                if(member.Value.ValueKind!=JsonValueKind.String){Log("warning","module-not-a-name",slot,detail:LogText(member.Value.GetRawText()));throw new NativeDataException(400,"Invalid station livery module.");}
                var name=member.Value.GetString();
                if(ColonyPortLiveries.Resolve(name) is not {} found){Log("warning","unknown-livery",slot,LogText(name));throw new NativeDataException(409,"This station livery is unknown locally.");}
                if(found.Family!=family){Log("warning","other-station-model",slot,LogText(name),claim.TemplateId);throw new NativeDataException(409,"This livery belongs to another station model.");}
                chosen=ColonyPortLiveries.Name(found.Family,found.Style);
            }
        }
        // A removal on a port never customised also counts: it ends the TEST opt-in's paint (ColonyPortSite.LiveryStamp > 0 turns the switch off).
        if(!string.Equals(chosen,station.Livery,StringComparison.Ordinal)||chosen is null&&station.LiveryUnix is null)
        {
            station.Livery=chosen;station.LiveryUnix=Math.Max(Clock(),(station.LiveryUnix??0)+1);
            // The system's document shows the livery: it is rebuilt and the client is told (systemDataChanged), as for a rename.
            Changed=claim.SystemAddress;
        }
        Log("info",chosen is null?"removed":"fitted",livery:chosen,detail:claim.TemplateId);
        return NativeDataReply.Json(new JsonObject{["livery_modules"]=new JsonObject{["stationlivery"]=chosen}});
    }

    /// <summary>The commander's established colony ports as the store's station-livery scope (their station families; the family of the one at
    /// <paramref name="dockedMarket"/>), null while playable colonisation is off or the commander has no established port.</summary>
    internal NativeStoreServices.StationLiveryScope? LiveryScope(AccountState account,ulong? dockedMarket)
    {
        if(!Enabled)return null;
        var ports=account.NativeColonisation.Claims
            .Where(claim=>claim?.Valid()==true&&!claim.IsFailed&&claim.Established&&claim.Station is not null)
            .Select(claim=>(claim!.Station!.MarketId,Family:ColonyPortLiveries.FamilyOf(claim.TemplateId)))
            .Where(port=>port.Family is not null).ToList();
        if(ports.Count==0)return null;
        return new(ports.Select(port=>port.Family!).Distinct().ToList(),ports.FirstOrDefault(port=>port.MarketId==dockedMarket).Family);
    }

    /// <summary>A client value for the log: printable ASCII only (anything else '?'), at most 160 characters.</summary>
    private static string LogText(string? value)=>value is null?"":new string(value.Take(160).Select(ch=>ch is >=' ' and <='~'?ch:'?').ToArray());
}
