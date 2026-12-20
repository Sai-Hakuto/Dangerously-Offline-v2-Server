using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// The ship routes that read or adjust the current save directly: fuel/set (refuel; the scoop shape is passed on to the travel
/// services), commander/ship and commander/storedmodules. Contract: docs/contracts/core-data/NativeShipData.md.
/// </summary>
internal static class NativeShipData
{
    private const string FuelRoute="/2.0/elite/fuel/set",ShipRoute="/2.0/elite/commander/ship",StoredModulesRoute="/2.0/elite/commander/storedmodules";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        ShipyardCatalogue? shop=null)
    {
        if(path is not(FuelRoute or ShipRoute or StoredModulesRoute))return null;
        NativeProfileData.OwnCommander(account,query);
        if(path==StoredModulesRoute)return StoredModules(account,method,body,shop);
        if(path==ShipRoute)return ShipDocument(account,method,query,body);

        NativeCombatServices.RequireAlive(account);
        if(!query.ContainsKey("fuelQty")&&!query.ContainsKey("fuelDelta"))return Refuel(account,method,query,body);
        // The scoop shape sets an absolute level and carries none of the refuel fields.
        if(query.ContainsKey("level")||query.ContainsKey("reserve")||query.ContainsKey("finalCredits"))
            throw new NativeDataException(400,"Native fuel request mixes the refuel and scoop shapes.");
        return NativeTravelServices.Scoop(account,method,query,body);
    }

    private static NativeDataReply StoredModules(AccountState account,string method,byte[] body,ShipyardCatalogue? shop)
    {
        NativeProfileData.Verb(method,"GET");
        NativeProfileData.NoBody(body);
        var save=account.NativeSave;
        var now=shop is null?DateTimeOffset.UtcNow.ToUnixTimeSeconds():shop.Now();
        var storage=new JsonArray();
        if(save is not null)
            foreach(var entry in save.StoredModules)storage.Add((JsonNode)NativeShipyardServices.StoredEntry(save,entry,shop,now));
        var slots=new JsonArray();
        foreach(var slot in NativeShipyardServices.FreeStorageSlots(save))slots.Add((JsonNode)slot);
        return NativeDataReply.Json(new JsonObject{["storage"]=storage,["storageSlots"]=slots,["storageCapacity"]=NativeShipyardServices.StorageCapacity});
    }

    private static NativeDataReply ShipDocument(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");
        NativeProfileData.NoBody(body);
        var named=NativeProfileData.Field(query,"shipId");
        uint? asked=null;
        if(named!="Invalid")
        {
            if(!uint.TryParse(named,NumberStyles.None,CultureInfo.InvariantCulture,out var number)||number==uint.MaxValue)throw new NativeDataException(400,"Invalid native vessel identity.");
            asked=number;
        }
        var withBay=false;
        if(query.TryGetValue("includeLaunchbay",out var selection))
            withBay=selection switch{"1"=>true,"0"=>false,_=>throw new NativeDataException(400,"Invalid launchbay selection.")};

        var exported=NativeStationModel.Current(account);
        var target=asked??exported.Snapshot.CurrentVesselId;
        NativeShipSnapshot? vessel=null;
        foreach(var candidate in exported.Snapshot.Vessels)
            if(candidate.Id==target){vessel=candidate;break;}
        if(vessel is null)throw new NativeDataException(404,"Private vessel not found.");
        if(withBay&&exported.Snapshot.Vessels.Any(child=>child.ParentShipId==target))
            throw new NativeDataException(501,"Native launchable vessel composition is not implemented.");

        // The served vessel is the one of the savegame document, so the two routes can never disagree about a member.
        var saved=JsonNode.Parse(account.NativeSave!.SerializeCurrent(account))?["vessels"] as JsonArray;
        var source=saved?.OfType<JsonObject>().FirstOrDefault(entry=>entry["id"] is JsonValue id&&id.TryGetValue<uint>(out var key)&&key==target)
            ??throw new NativeDataException(404,"Private vessel not found.");
        var sale=NativeStationModel.SaleValue(vessel);
        var knowsSale=source.ContainsKey("saleValue");
        var ship=new JsonObject();
        foreach(var (name,member) in source)
        {
            if(name=="launchbay"&&!withBay)continue;
            if(name=="saleValue"){ship[name]=sale;continue;}
            ship[name]=member?.DeepClone();
            if(name=="value"&&!knowsSale)ship["saleValue"]=sale;
        }
        if(!ship.ContainsKey("saleValue"))ship["saleValue"]=sale;
        // EVIDENCE (client 334925): after a crimeUpdate push the legal manager (tick 3782A70) re-reads this route for the current ship and
        // replaces that ship's legal map from ship.legalStates (NativeJusticeClear). So the current ship carries the rows that answer for the
        // commander now (one per faction, as every reply that serves them); a cleared faction is left out, never sent as 0 (a row with value 0
        // or no faction id stops the client's parse). Other ships keep the savegame's empty list (the ledger is per commander).
        if(target==exported.Snapshot.CurrentVesselId)ship["legalStates"]=NativeCombatServices.LegalStates(account,"ship");
        return NativeDataReply.Json(new JsonObject{["ship"]=ship});
    }

    private static NativeDataReply Refuel(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"PUT");
        NativeProfileData.NoBody(body);
        var main=Quantity(query,"level");
        var reserve=Quantity(query,"reserve");
        if(!long.TryParse(NativeProfileData.Field(query,"finalCredits"),NumberStyles.None,CultureInfo.InvariantCulture,out var reported))
            throw new NativeDataException(400,"Invalid native refuel balance.");
        var exported=NativeStationModel.Current(account);
        var ship=NativeStationModel.CurrentShip(exported);
        var tank=ship.Fuel;
        if(main>tank.Capacity||reserve>tank.Capacity)throw new NativeDataException(409,"Native fuel exceeds the recorded tank bound.");

        long cost=0;
        float held=tank.Level+tank.ReserveLevel;
        // The stored total is single precision; the reported amounts are summed in double precision against it
        // (contract rule 9), so a float rounding of the total can show up as a tiny drift.
        var gain=(double)main+reserve-held;
        if(gain>NativeTravelServices.FuelTolerance)
        {
            // Fuel was bought: only a docked ship can buy, at the station price.
            NativeStationModel.RequireDockedAt(exported,null);
            cost=NativeStationModel.FuelCost(tank,main,reserve);
        }
        else if(gain>0)
        {
            // Rounding drift between client and save: free, but the recorded amount of fuel must not grow.
            if(reserve>held){reserve=held;main=0;}
            else main=Math.Max(0f,held-reserve);
        }
        // Otherwise fuel was burned or moved into the reserve: the reported levels are taken as they are.

        var balance=NativeStationModel.Settle(exported.Snapshot.Credits,cost,reported);
        var unchanged=main==tank.Level&&reserve==tank.ReserveLevel&&balance==exported.Snapshot.Credits;
        if(unchanged)return new NativeDataReply(200,"{}");

        // The stored save is edited, not the exported copy: its cargo rows keep the keys the inventory knows.
        var stored=account.NativeSave!;
        var vessels=new NativeShipSnapshot[stored.Snapshot.Vessels.Count];
        for(var index=0;index<vessels.Length;index++)
        {
            var entry=stored.Snapshot.Vessels[index];
            vessels[index]=entry.Id==ship.Id?entry with{Fuel=entry.Fuel with{Level=main,ReserveLevel=reserve}}:entry;
        }
        var candidate=stored with{Snapshot=stored.Snapshot with{Credits=balance,Vessels=vessels}};
        _=NativeFullSavegameDocument.SerializeComplete(candidate.Snapshot,candidate.Catalogue,candidate.Profile);
        var commander=account.Commander;
        if(commander.Revision==long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");
        account.NativeSave=candidate;
        commander.Credits=balance;
        commander.Revision++;
        return new NativeDataReply(200,"{}");
    }
    private static float Quantity(IReadOnlyDictionary<string,string> query,string field)
    {
        return NativeStationModel.Quantity(query,field);
    }
}
