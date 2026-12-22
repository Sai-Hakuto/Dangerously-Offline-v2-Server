using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Suit loadouts (ONFOOT-VENDORS.md, "Loadouts"): PUT commander/inventory/changeloadout, modifyloadout and createloadout over the imported on-foot
/// inventory, and 404 + log for the other commander/inventory/* routes the client can send (deleteloadout, renameloadout; transferbackpack,
/// updatebackpack, downloaddata and uploaddata are NativeMicroresourceServices).
/// <para>EVIDENCE (official carrier capture, 6 exchanges, all 200; empty bodies except modify/create):</para>
/// <para>changeloadout?loadout=&lt;id&gt; → {currentLoadout: the loadout vessel as the savegame serves it (location, lastMarketId, volatileSpawn)}.</para>
/// <para>modifyloadout?suitLoadoutSlotId=&lt;id&gt;, body {&lt;slot&gt;: {uid, name (lower case), modifyAction: "fit"}} → {loadout: the vessel without
/// volatileSpawn, location, lastMarketId and lastSystemAddress}, the slot holding the rack weapon of that uid.</para>
/// <para>createloadout?uid=&lt;suit uid&gt;&amp;newLoadoutName=&lt;UTF-8 hex&gt;, body {&lt;slot&gt;: {uid, name}} → XML
/// &lt;data&gt;&lt;newSuitLoadoutSlotId&gt;id&lt;/newSuitLoadoutSlotId&gt;&lt;/data&gt; (the next loadout id); the new vessel (captured on the next
/// changeloadout) has the suit's uid, name and class, its fixed modules as fixedModules, the weapons in their slots and every other suit slot empty.</para>
/// </summary>
internal static class NativeOnFootLoadoutServices
{
    internal const string Root="/2.0/elite/commander/inventory/",Change=Root+"changeloadout",Modify=Root+"modifyloadout",Create=Root+"createloadout";
    private const int MaximumBody=16*1024,MaximumName=64;
    /// <summary>EVIDENCE: the weapon slots a loadout fits (captured modify/create bodies use PrimaryWeapon1 and SecondaryWeapon; PrimaryWeapon2 on the tactical suit).</summary>
    private static readonly HashSet<string> WeaponSlots=new(StringComparer.Ordinal){"PrimaryWeapon1","PrimaryWeapon2","SecondaryWeapon"};

    internal static NativeDataReply? Handle(AccountState account,string method,string path,
        IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(!path.StartsWith(Root,StringComparison.Ordinal)||path is NativeMicroresourceServices.TransferBackpack or NativeMicroresourceServices.UpdateBackpack
            or NativeMicroresourceServices.DownloadData or NativeMicroresourceServices.UploadData)return null;
        if(path is not(Change or Modify or Create))
        {
            OfflineDiagnostics.Current?.Write("warning","business.onfoot","loadout.route.unserved","On-foot inventory route without a local model; answered 404 (the client stops retrying a 4xx).",
                new Dictionary<string,string?>{["path"]=path,["method"]=method,["queryFields"]=string.Join(",",query.Keys),["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)});
            NativeProfileData.OwnCommander(account,query);
            throw new NativeDataException(404,"This on-foot inventory operation is not available locally.");
        }
        NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
        if(path==Change)NativeProfileData.NoBody(body);
        NativeCombatServices.RequireAlive(account);
        var onFoot=NativeOnFootLocker.Equipment(account)??throw Refuse(409,"No on-foot equipment is available.","no-inventory");
        return path switch{Change=>ChangeLoadout(account,onFoot,query),Modify=>ModifyLoadout(account,onFoot,query,body),_=>CreateLoadout(account,onFoot,query,body)};
    }

    /// <summary>changeloadout: the worn loadout becomes the named one (the save's on-foot state when on foot, and the imported current loadout).</summary>
    private static NativeDataReply ChangeLoadout(AccountState account,NativeOnFootInventory onFoot,IReadOnlyDictionary<string,string> query)
    {
        var id=Id(query,"loadout");
        if(!onFoot.Loadouts.Any(loadout=>loadout.GetProperty("id").GetUInt64()==id))throw Refuse(404,"Suit loadout not found.","loadout");
        var validated=Validate(onFoot,null,id);
        var save=NativeStationModel.Current(account);
        if(save.OnFoot is {} worn&&worn.LoadoutId!=id)NativeStationModel.Commit(account,save with{OnFoot=worn with{LoadoutId=id}});
        onFoot.CurrentLoadout=validated.CurrentLoadout;
        return NativeDataReply.Json(new JsonObject{["currentLoadout"]=Served(account,id)});
    }

    /// <summary>
    /// modifyloadout. EVIDENCE: modifyAction "fit" puts the rack weapon (uid, catalogue name in lower case) into the slot. POLICY: any other action
    /// is refused (400: its shape is unknown); the weapon must be in the rack and fit the slot class (a pistol in SecondaryWeapon, a primary
    /// weapon in a PrimaryWeapon slot the suit has); a weapon already worn in another slot of the loadout moves.
    /// </summary>
    private static NativeDataReply ModifyLoadout(AccountState account,NativeOnFootInventory onFoot,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var id=Id(query,"suitLoadoutSlotId");
        var loadouts=onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList();
        var loadout=loadouts.FirstOrDefault(value=>Number(value,"id")==id)??throw Refuse(404,"Suit loadout not found.","loadout");
        var modules=loadout["modules"] as JsonObject??throw Refuse(409,"The suit loadout has no slots.","slots");
        foreach(var (slot,uid,_,action) in Slots(body,requireAction:true))
        {
            if(action!="fit")throw new NativeDataException(400,"Unsupported native loadout action.");
            Fit(modules,slot,Weapon(onFoot,uid,slot));
        }
        var validated=Validate(onFoot,loadouts,onFoot.CurrentLoadout);
        onFoot.Loadouts=validated.Loadouts;
        var served=Served(account,id);
        foreach(var key in new[]{"volatileSpawn","location","lastMarketId","lastSystemAddress"})served.Remove(key);
        return NativeDataReply.Json(new JsonObject{["loadout"]=served});
    }

    /// <summary>createloadout: a new loadout of the named suit with the body's weapons; the name is UTF-8 hex (captured), at most 64 characters (POLICY).</summary>
    private static NativeDataReply CreateLoadout(AccountState account,NativeOnFootInventory onFoot,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var suitUid=Id(query,"uid");
        var name=LoadoutName(NativeProfileData.Field(query,"newLoadoutName"));
        if(onFoot.Loadouts.Count>=NativeProfileImport.MaximumLoadouts)throw Refuse(409,"No more suit loadouts can be created.","full");
        var suit=onFoot.Suits.ValueKind==JsonValueKind.Array?onFoot.Suits.EnumerateArray().FirstOrDefault(value=>value.TryGetProperty("uid",out var uid)&&uid.TryGetUInt64(out var found)&&found==suitUid)
            :default;
        if(suit.ValueKind!=JsonValueKind.Object)throw Refuse(404,"Suit not found.","suit");
        var entry=JsonNode.Parse(suit.GetRawText())!.AsObject();
        if(entry["fixedSlots"] is not JsonObject fixedSlots||entry["slotsConfig"] is not JsonObject config)throw Refuse(409,"This suit cannot carry a loadout locally.","suit-shape");
        var id=Math.Max(NativeProfileImport.MinimumLoadoutId+2999999,onFoot.Loadouts.Select(loadout=>loadout.GetProperty("id").GetUInt64()).DefaultIfEmpty(0UL).Max())+1;
        if(id>uint.MaxValue)throw Refuse(409,"No more suit loadouts can be created.","full");
        var modules=new JsonObject();
        if(entry["name"]?.GetValue<string>()=="FlightSuit"&&entry["slots"] is JsonObject flight)
        {
            foreach(var (slot,part) in flight)
                modules[slot]=NativeFlightSuit.ClothingSlot(slot)?NativeFlightSuit.ClothingModule(part):new JsonObject();
        }
        else foreach(var (slot,_) in config)modules[slot]=new JsonObject();
        var loadout=NewLoadout(entry,id,name,modules,fixedSlots);
        foreach(var (slot,uid,_,_) in Slots(body,requireAction:false))Fit(modules,slot,Weapon(onFoot,uid,slot));
        var loadouts=onFoot.Loadouts.Select(value=>JsonNode.Parse(value.GetRawText())!.AsObject()).Append(loadout).ToList();
        var validated=Validate(onFoot,loadouts,onFoot.CurrentLoadout);
        onFoot.Loadouts=validated.Loadouts;
        OfflineDiagnostics.Current?.Write("info","business.onfoot","loadout.created","Suit loadout created.",new Dictionary<string,string?>{["loadout"]=id.ToString(CultureInfo.InvariantCulture)});
        return new(200,new XDeclaration("1.0","utf-8",null)+new XElement("data",new XElement("newSuitLoadoutSlotId",id)).ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>
    /// A new loadout vessel in the captured shape (key order of the captured new loadout; owner 0 as every imported loadout; the savegame
    /// fills owner and location at serve time). INFERENCE: oxygenRemaining 300000, the value block and the empty backpack as captured for a class-1 suit.
    /// </summary>
    private static JsonObject NewLoadout(JsonObject suit,ulong id,string name,JsonObject modules,JsonObject fixedSlots)
    {
        var fixedModules=new JsonObject();
        foreach(var (slot,fixedValue) in fixedSlots)
        {
            if(fixedValue is not JsonObject module)continue;
            var copy=new JsonObject();
            foreach(var key in new[]{"id","name","value","free","health","on","priority","excess","uid","class","modules","ammo"})
                if(key=="excess")copy[key]=0;else if(key=="modules")copy[key]=new JsonObject();else if(module[key] is {} field)copy[key]=field.DeepClone();
            fixedModules[slot]=new JsonObject{["module"]=copy};
        }
        var capacitors=new JsonObject();
        for(var index=0;index<3;index++)capacitors[index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["energy"]=1_000_000,["pips"]=2};
        var value=suit["value"] is JsonValue worth&&worth.TryGetValue<long>(out var total)?total:0;
        return new JsonObject
        {
            ["id"]=id,["uid"]=suit["uid"]!.DeepClone(),["owner"]=0,["type"]="humanoid",["name"]=suit["name"]!.DeepClone(),["class"]=suit["class"]!.DeepClone(),["loadoutName"]=name,
            ["alive"]=true,["cockpitBreached"]=false,["oxygenRemaining"]=300_000,
            ["health"]=new JsonObject{["hull"]=1_000_000,["shield"]=0,["shieldup"]=false,["paintwork"]=0,["integrity"]=0,["caustic"]=0,["scorch"]=0,["shielddamagetimer"]=0},
            ["modules"]=modules,["modifications"]=new JsonObject(),
            ["humanoid"]=new JsonObject{["environmentType"]=2,["forceLoadAtSpawnPoint"]=true,
                ["backpack"]=new JsonObject{["items"]=new JsonArray(),["components"]=new JsonArray(),["consumables"]=new JsonArray(),["datas"]=new JsonArray()}},
            ["value"]=new JsonObject{["hull"]=value,["cargo"]=0,["unloaned"]=0,["modules"]=0,["total"]=value},["excess"]=0,
            ["fuel"]=new JsonObject{["main"]=new JsonObject{["capacity"]=0,["level"]=0},["reserve"]=new JsonObject{["capacity"]=0.45,["level"]=0.45},["lvl"]=1,["capacity"]=1},
            ["radarRangeSelection"]=0,["reserve"]=new JsonObject{["lvl"]=1},["weaponMode"]=3,["firegroups"]=new JsonObject(),["cargo"]=new JsonArray(),
            ["volatileSpawn"]=new JsonObject{["isVolatile"]=true},["fixedModules"]=fixedModules,["capacitors"]=capacitors
        };
    }

    private static IEnumerable<(string Slot,ulong Uid,string Name,string? Action)> Slots(byte[] body,bool requireAction)
    {
        if(body.Length is 0 or >MaximumBody)throw new NativeDataException(400,"Invalid native loadout body.");
        JsonObject root;
        try{root=JsonNode.Parse(body)?.AsObject()??throw new NativeDataException(400,"Invalid native loadout body.");}
        catch(Exception error)when(error is JsonException or InvalidOperationException){throw new NativeDataException(400,"Invalid native loadout body.");}
        var slots=new List<(string,ulong,string,string?)>();
        foreach(var (slot,value) in root)
        {
            if(!WeaponSlots.Contains(slot)||value is not JsonObject entry||entry["uid"] is not JsonValue uidNode||!uidNode.TryGetValue<ulong>(out var uid)||uid==0
                ||entry["name"]?.GetValueKind()!=JsonValueKind.String)throw new NativeDataException(400,"Invalid native loadout slot.");
            string? action=entry["modifyAction"]?.GetValueKind()==JsonValueKind.String?entry["modifyAction"]!.GetValue<string>():null;
            if(requireAction&&action is null)throw new NativeDataException(400,"Invalid native loadout slot.");
            slots.Add((slot,uid,entry["name"]!.GetValue<string>(),action));
        }
        return slots;
    }
    /// <summary>The rack weapon of that uid for a slot (EVIDENCE: rack weapon modules are what loadouts carry); pistols (Wpn_S_) fit SecondaryWeapon only.</summary>
    private static JsonObject Weapon(NativeOnFootInventory onFoot,ulong uid,string slot)
    {
        foreach(var entry in onFoot.WeaponRack.ValueKind==JsonValueKind.Array?onFoot.WeaponRack.EnumerateArray().ToArray():[])
            if(entry.TryGetProperty("module",out var module)&&module.ValueKind==JsonValueKind.Object&&module.TryGetProperty("uid",out var id)&&id.TryGetUInt64(out var found)&&found==uid
                &&module.TryGetProperty("ammo",out _)&&module.TryGetProperty("name",out var name)&&name.ValueKind==JsonValueKind.String&&name.GetString()!.StartsWith("Wpn_",StringComparison.Ordinal))
            {
                var secondary=name.GetString()!.StartsWith("Wpn_S_",StringComparison.Ordinal);
                if(secondary!=(slot=="SecondaryWeapon"))throw Refuse(409,"That weapon does not fit this slot.","fit");
                return JsonNode.Parse(module.GetRawText())!.AsObject();
            }
        throw Refuse(404,"Weapon not found.","weapon");
    }
    private static void Fit(JsonObject modules,string slot,JsonObject weapon)
    {
        if(!modules.ContainsKey(slot))throw Refuse(409,"This suit has no such weapon slot.","slot");
        var uid=Number(weapon,"uid");
        foreach(var other in modules.Select(pair=>pair.Key).ToArray())
            if(other!=slot&&modules[other]?["module"] is JsonObject fitted&&Number(fitted,"uid")==uid)modules[other]=new JsonObject();
        modules[slot]=new JsonObject{["module"]=weapon};
    }
    /// <summary>The loadout vessel as GET commander/savegame serves it (owner, location and lastMarketId of the current place).</summary>
    internal static JsonObject Served(AccountState account,ulong id)
    {
        var save=account.NativeSave??throw Refuse(409,"No complete local native save is installed.","save");
        var root=JsonNode.Parse(save.SerializeCurrent(account))!.AsObject();
        return (root["vessels"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(vessel=>Number(vessel,"id")==id)?.DeepClone().AsObject()
            ??throw Refuse(409,"The suit loadout is not served by the savegame.","served");
    }
    private static NativeOnFootInventory Validate(NativeOnFootInventory onFoot,List<JsonObject>? loadouts,ulong? current)
    {
        static JsonArray Array(JsonElement element)=>element.ValueKind==JsonValueKind.Array?JsonNode.Parse(element.GetRawText())!.AsArray():new JsonArray();
        try
        {
            return NativeProfileImport.ValidateOnFoot(Array(onFoot.Suits),Array(onFoot.WeaponRack),JsonNode.Parse(onFoot.ShipLocker.GetRawText())!.AsObject(),
                loadouts??onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList(),current);
        }
        catch(Exception error)when(error is InvalidDataException or InvalidOperationException or JsonException){throw Refuse(409,"The on-foot inventory would not be valid.","inventory");}
    }
    private static string LoadoutName(string hex)
    {
        try
        {
            var text=new UTF8Encoding(false,true).GetString(Convert.FromHexString(hex));
            if(text.Length is 0 or >MaximumName||text.Any(char.IsControl))throw new NativeDataException(400,"Invalid native field: newLoadoutName");
            return text;
        }
        catch(Exception error)when(error is FormatException or DecoderFallbackException){throw new NativeDataException(400,"Invalid native field: newLoadoutName");}
    }
    private static ulong Id(IReadOnlyDictionary<string,string> query,string field)
        =>ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static ulong Number(JsonObject entry,string field)=>entry[field] is JsonValue value&&value.TryGetValue<ulong>(out var number)?number:0;
    private static NativeDataException Refuse(int status,string message,string reason)
    {
        OfflineDiagnostics.Current?.Write("warning","business.onfoot","loadout.refused",message,
            new Dictionary<string,string?>{["reason"]=reason,["httpStatus"]=status.ToString(CultureInfo.InvariantCulture)});
        return new(status,message);
    }
}
