using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Weapon cosmetics (paint jobs) through PUT vendors/personafittables/equip?weaponUid&amp;weaponSlot[&amp;moduleId] (ONFOOT-VENDORS.md, "Weapon cosmetics").
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    /// <summary>EVIDENCE (every captured savegame weapon, full-20261113-012159): the one cosmetic slot of a weapon's modules.</summary>
    internal const string WeaponPaintSlot="PaintJob";
    private const string PaintPrefix="PaintJob_";

    /// <summary>
    /// PUT vendors/personafittables/equip?cmdrId&amp;weaponUid&amp;weaponSlot[&amp;moduleId] (empty body).
    /// <para>RE (client 334925, no official capture of this form): the serializer 341F470 writes weaponUid (the literal "Invalid" for no weapon:
    /// 400 here), weaponSlot, and moduleId only when its flag is set. Its two callers are the weapon cosmetics screen: 4845B70 sends a module
    /// (equip), 48475B0 sends none (INFERENCE: back to the weapon's own paint). The reply reader 483E2A0 reads weapon.module and hands it to
    /// 4895C10, which reads its "modules": the reply is {weapon: the savegame weaponRack entry, i.e. {module: the weapon}} after the change.</para>
    /// <para>EVIDENCE (captured savegames): every weapon carries modules.PaintJob.module {id, uid 0, name, value 0, free true, health 1000000, on true,
    /// priority 1, excess 0, default {id, name, cost 0}} naming its factory paint "PaintJob_&lt;family&gt;_Default_Paintjob_01"; staged store paints are
    /// "PaintJob_&lt;family&gt;_&lt;style&gt;" (module_type_category weaponpaintjob). INFERENCE (as the captured suit cosmetics): a fitted paint's
    /// default names the fitted paint itself.</para>
    /// <para>POLICY: only the captured PaintJob slot is accepted (another slot is 400 and its name is logged); the module's name comes from a paint the
    /// rack already shows, the factory paints (<see cref="WeaponTemplates"/>), then the staged store; an unknown id is 404 (no invented name); a paint
    /// of another weapon family is 409. Ownership is not checked (as the suit cosmetics: the local server records no free cosmetics). Loadout
    /// copies of the weapon follow the rack. Re-equipping the worn paint changes nothing (a retry is idempotent).</para>
    /// </summary>
    private static JsonObject EquipWeaponCosmetic(AccountState account,IReadOnlyDictionary<string,string> query,Func<uint,string?>? cosmeticName)
    {
        NativeCombatServices.RequireAlive(account);
        var uid=ULong(query,"weaponUid");var slot=NativeProfileData.Field(query,"weaponSlot");
        uint? moduleId=null;
        if(query.ContainsKey("moduleId"))
        {
            if(!uint.TryParse(NativeProfileData.Field(query,"moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
                throw new NativeDataException(400,"Invalid native field: moduleId");
            moduleId=id;
        }
        // The slot name is logged: no capture shows the client's spelling for a weapon (only the savegame's PaintJob key).
        if(slot!=WeaponPaintSlot)throw Refuse(400,"Invalid native field: weaponSlot","weapon-slot",("weaponSlot",slot));
        var onFoot=Inventory(account);
        var rack=Array(onFoot.WeaponRack);
        var weapon=Weapon(rack,uid)??throw Refuse(404,"Weapon not found.","weapon");
        if(weapon["modules"] is not JsonObject modules||!modules.ContainsKey(slot))throw Refuse(409,"This weapon has no paint slot.","slot");
        var factory=FactoryPaint(weapon);
        var family=PaintFamily(factory?.Name)??PaintFamily(Text(modules[slot]?["module"]?["default"]?["name"]))
            ??throw Refuse(409,"This weapon's paint family is not known locally.","family");
        (uint Id,string Name) paint;
        if(moduleId is {} wanted)paint=(wanted,PaintName(rack,wanted,cosmeticName)??throw Refuse(404,"Unknown weapon cosmetic.","module",("moduleId",Number(wanted))));
        else paint=factory??throw Refuse(409,"This weapon's own paint is not known locally.","default");
        if(!string.Equals(PaintFamily(paint.Name),family,StringComparison.OrdinalIgnoreCase))
            throw Refuse(409,"That cosmetic does not fit this weapon.","fit",("moduleId",Number(paint.Id)));
        // The rack entry form {module: weapon}, built from a copy (a node cannot have two parents).
        JsonObject Reply()=>new(){["weapon"]=new JsonObject{["module"]=weapon.DeepClone()}};
        if(modules[slot]?["module"] is JsonObject worn&&worn["id"] is JsonValue wornId&&wornId.TryGetValue<uint>(out var current)&&current==paint.Id)
            return Reply();
        // The captured PaintJob module shape (no "unloaded" member, unlike the suit cosmetic modules).
        modules[slot]=new JsonObject{["module"]=new JsonObject
        {
            ["id"]=paint.Id,["uid"]=0,["name"]=paint.Name,["value"]=0,["free"]=true,["health"]=1_000_000,["on"]=true,["priority"]=1,["excess"]=0,
            ["default"]=new JsonObject{["id"]=paint.Id,["name"]=paint.Name,["cost"]=0}
        }};
        var loadouts=onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList();
        ReplaceWeaponInLoadouts(loadouts,weapon);
        Assign(onFoot,Validate(onFoot,rack:rack,loadouts:loadouts));
        OfflineDiagnostics.Current?.Write("info","business.onfoot","vendor.equip","Weapon cosmetic equipped.",
            new Dictionary<string,string?>{["slot"]=slot,["moduleId"]=Number(paint.Id),["reset"]=(moduleId is null).ToString()});
        return Reply();
    }
    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
    /// <summary>The "&lt;family&gt;" of "PaintJob_&lt;family&gt;_…", else null.</summary>
    private static string? PaintFamily(string? name)
    {
        if(name is null||!name.StartsWith(PaintPrefix,StringComparison.Ordinal))return null;
        var end=name.IndexOf('_',PaintPrefix.Length);
        return end>PaintPrefix.Length?name[PaintPrefix.Length..end]:null;
    }
    /// <summary>The factory paint of a weapon by its catalogue id (<see cref="WeaponTemplates"/>), else null.</summary>
    private static (uint Id,string Name)? FactoryPaint(JsonObject weapon)
    {
        if(weapon["id"] is not JsonValue value||!value.TryGetValue<uint>(out var id)||!WeaponTemplates.TryGetValue(id,out var template))return null;
        foreach(var slot in template)
        {
            var fields=slot.Split(':');
            if(fields.Length==3&&fields[0]==WeaponPaintSlot)return (uint.Parse(fields[1],CultureInfo.InvariantCulture),fields[2]);
        }
        return null;
    }
    /// <summary>The name of a paint id: a paint the rack shows (fitted or default), a factory paint, then the staged store; only "PaintJob_" names.</summary>
    private static string? PaintName(JsonArray rack,uint id,Func<uint,string?>? cosmeticName)
    {
        static string? Named(JsonNode? entry,uint id)=>entry is JsonObject paint&&paint["id"] is JsonValue value&&value.TryGetValue<uint>(out var found)&&found==id
            &&paint["name"] is JsonValue name&&name.TryGetValue<string>(out var text)&&text.StartsWith(PaintPrefix,StringComparison.Ordinal)?text:null;
        foreach(var module in rack.OfType<JsonObject>().Select(entry=>entry["module"]).OfType<JsonObject>())
            if(module["modules"]?[WeaponPaintSlot]?["module"] is JsonObject fitted&&(Named(fitted,id)??Named(fitted["default"],id)) is {} known)return known;
        foreach(var template in WeaponTemplates.Values)
            foreach(var slot in template)
            {
                var fields=slot.Split(':');
                if(fields.Length==3&&fields[0]==WeaponPaintSlot&&fields[1]==Number(id))return fields[2];
            }
        return cosmeticName?.Invoke(id) is {} staged&&staged.StartsWith(PaintPrefix,StringComparison.Ordinal)?staged:null;
    }
}
