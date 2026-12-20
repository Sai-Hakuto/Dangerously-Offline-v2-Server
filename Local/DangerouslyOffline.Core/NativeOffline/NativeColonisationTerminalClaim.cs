using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

internal sealed partial class NativeColonisationServices
{
    // Discovery is personal. Purchased maps, bookmarks and plotted routes alone do not qualify.
    internal static bool Surveyed(NativeScannedSystem system)=>system.Honked.Count>0||system.Physics.Count>0||
        system.Mapped.Count>0||system.FssBodies>0||system.Bodies.Any(body=>!system.Purchased.Contains(body))||
        system.Sold.Any(body=>!system.Purchased.Contains(body));

    internal Func<ulong,(string? Name,(double X,double Y,double Z)? Coords)>? ReportedTarget{get;init;}

    internal JsonObject? TerminalRegistration(AccountState account)
    {
        if(!CarrierContactServed||account.NativeSave is not {} save)return null;
        static JsonObject Note(string message)=>new(){["note"]=message};
        if(account.NativeColonisation.Open is {} active)
        {
            var name=ReportedTarget?.Invoke(active.SystemAddress).Name??SystemName?.Invoke(active.SystemAddress)??Number(active.SystemAddress);
            return Note(active.State==NativeColonyClaim.Claimed
                ?Tr("Заявка принята · {0}. Установите маяк в целевой системе.","Claim accepted · {0}. Deploy the beacon in the target system.",name)
                :Tr("Строительство уже начато · {0}.","Construction in progress · {0}.",name));
        }
        // Ordinary disembarkation inherits the ship's market. A taxi can leave
        // the pilot elsewhere while the personal ship stays at this berth.
        if(!save.Snapshot.Alive||save.TaxiBooking is {Boarded:true}||
            NativeStationModel.CurrentShip(save).MarketLocation is not {Departing:false} dock||
            save.OnFoot is {} foot&&(foot.VesselId!=save.Snapshot.CurrentVesselId||foot.MarketId is {} other&&other!=dock.MarketId)||
            ClaimCarrier(account,dock.MarketId) is not {} carrier||carrier.SystemAddress!=save.Profile.CurrentSystem)
            return Note(Tr("Для заявки вы и ваш корабль должны быть на своём носителе.","You and your ship must both be aboard your carrier to claim a system."));
        if(carrier.Jump is not null)return Note(Tr("Дождитесь окончания прыжка носителя.","Wait for the carrier jump to finish."));
        Delivery delivery;
        try{delivery=CarrierDelivery(account,carrier);}
        catch(NativeDataException){return Note(Tr("Нет данных для расчёта доставки. Откройте терминал чуть позже.","Supply data unavailable. Reopen the terminal shortly."));}
        if(Data() is not {} catalogue)return Note(Tr("Каталог строительства недоступен.","Construction catalogue unavailable."));
        var ports=new JsonArray();
        foreach(var (key,size,_,_,_,_) in FirstStations)
            if(catalogue.Templates.FirstOrDefault(t=>t.Id==key&&!t.Planetary)?.PrimaryRecipe is {} recipe&&
                catalogue.Recipes.TryGetValue(recipe,out var bill)&&bill.Count>0)
                ports.Add(new JsonObject{["id"]=key,["label"]=PortLabel(key)+" · "+size});
        if(ports.Count==0)return Note(Tr("Нет доступных первичных станций.","No primary ports available."));
        var radius=NativeAuxiliaryServices.ServedClaimRadius();
        var targets=new JsonArray();
        var visited=account.NativeExploration.Systems.Where(Surveyed).Select(s=>s.SystemAddress).Distinct();
        var here=carrier.SystemAddress;
        var from=(CarrierPosition?.Invoke(carrier)??SystemPosition?.Invoke(here));
        var matches=new List<(ulong Id,string Name,double Distance)>();
        foreach(var target in visited)
        {
            if(target is 0 or >NativeOwnedCarrier.SystemMask)continue;
            var entry=ReportedTarget?.Invoke(target);
            var distance=0d;
            if(target!=here)
            {
                // Cheap journal lookup before touching the economy shards. Do not approve a
                // paid remote claim using an uncertain boxel centre.
                if(ReportedTarget is not null&&entry?.Coords is null)continue;
                if(entry?.Coords is {} p&&from is {Coords:{Length:3} at}&&
                    (Math.Abs(at[0]-p.X)>radius+0.032||Math.Abs(at[1]-p.Y)>radius+0.032||Math.Abs(at[2]-p.Z)>radius+0.032))continue;
                if(CarrierRange(carrier,target,radius,out distance,out var exact)!=null||!exact)continue;
            }
            if(account.NativeColonisation.ForSystem(target)!=null||account.NativeColonisation.Cleanup(target)!=null||
                Claimable?.Invoke(target)!=true||PermitLocked?.Invoke(account,target)==true)continue;
            var name=entry?.Name??SystemName?.Invoke(target);
            matches.Add((target,string.IsNullOrWhiteSpace(name)?Number(target):name,distance));
        }
        foreach(var match in matches.OrderBy(m=>m.Distance).ThenBy(m=>m.Id).Take(128))
            targets.Add(new JsonObject{["id"]=Number(match.Id),["name"]=match.Name,
                ["distance"]=match.Distance.ToString("0.00",CultureInfo.InvariantCulture)});
        return new JsonObject{["targets"]=targets,["ports"]=ports,["radius"]=radius,["cost"]=delivery.Cost,
            ["seconds"]=delivery.Seconds,["supply"]=delivery.Distance.ToString("0.00",CultureInfo.InvariantCulture),
            ["market"]=Number(dock.MarketId),["origin"]=Number(carrier.SystemAddress),["credits"]=save.Snapshot.Credits};
    }

    private static string PortLabel(string key)=>key switch
    {
        "Outpost_Commercial_001"=>Tr("Торговый аванпост","Commercial Outpost"),
        "Outpost_Industrial_001"=>Tr("Промышленный аванпост","Industrial Outpost"),
        "Outpost_Criminal_001"=>Tr("Пиратский аванпост","Criminal Outpost"),
        "Outpost_Civilian_001"=>Tr("Гражданский аванпост","Civilian Outpost"),
        "Outpost_Scientific_001"=>Tr("Научный аванпост","Scientific Outpost"),
        "Outpost_Military_001"=>Tr("Военный аванпост","Military Outpost"),
        "BernalSphere_IndustrialSmall"=>"Ocellus",
        "ONeillOrbis_IndustrialSmall"=>"Orbis",
        "ONeillCylinder_IndustrialSmall"=>"O'Neill Cylinder",
        _=>key.Replace('_',' ')
    };

    internal JsonObject SubmitTerminalClaim(AccountState account,JsonObject request)
    {
        static string Field(JsonObject obj,string key)=>obj[key] is JsonValue v&&v.TryGetValue<string>(out var s)?s:"";
        static long Value(JsonObject obj,string key)=>obj[key] is JsonValue v&&v.TryGetValue<long>(out var n)?n:-1;
        static bool Has(JsonObject obj,string key,string id)=>obj[key] is JsonArray rows&&rows.OfType<JsonObject>().Any(r=>Field(r,"id")==id);
        var target=Field(request,"target");var port=Field(request,"port");
        if(request["confirm"] is not JsonValue check||!check.TryGetValue<bool>(out var confirmed)||!confirmed)
            throw new NativeDataException(400,Tr("Подтвердите заявку.","Confirm the claim."));
        if(TerminalRegistration(account) is not {} current||
            !Has(current,"targets",target)||!Has(current,"ports",port)||
            Field(request,"market")!=Field(current,"market")||Field(request,"origin")!=Field(current,"origin")||
            Value(request,"cost")!=Value(current,"cost")||Value(request,"seconds")!=Value(current,"seconds"))
            throw new NativeDataException(409,Tr("Условия изменились. Откройте вкладку заново.","The offer changed. Reopen the tab."));
        var fields=new Dictionary<string,string>{{"cmdrId",Number(account.NativeUserId)},{"market_id",Field(current,"market")},
            {"starsystem_address",target},{"cost_to_colonise",Number(Value(current,"cost"))},{"template_id",port}};
        var reply=Handle(account,"POST",ClaimSystem,fields,[]);
        if(reply?.Status!=200)throw new NativeDataException(409,Tr("Заявка отклонена.","Claim refused."));
        var name=Field(current["targets"]!.AsArray().OfType<JsonObject>().First(t=>Field(t,"id")==target),"name");
        return new JsonObject{["name"]=name,["credits"]=account.NativeSave!.Snapshot.Credits,
            ["text"]=Tr("Заявка принята · {0}. Установите маяк в целевой системе. Если задание не появилось, перезайдите через главное меню.",
                "Claim accepted · {0}. Deploy the beacon in the target system. If missing, re-enter from the main menu.",name)};
    }
}
