using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>One applied blueprint modifier. Type 1 = recipe modifier (captured craft replies); other types (3 = experimental
/// special in the captured savegame) are carried verbatim and never computed locally.</summary>
public sealed record NativeModuleModifier(string Name,double Value,uint Type) : StateRecord;

/// <summary>
/// Engineering applied to one fitted or stored module, in the captured savegame module shape:
/// <c>modifiers{modifiers[{name,value,type}],progress,recipeID,engineerID}, craftCount, recipeName, recipeLevel, recipeVersion</c>.
/// Server-owned: only crafting/engineer/craft writes it; the save module can never change it (NativeSaveModuleAdapter).
/// See testing_tools/living-world/backend/ENGINEERING.md.
/// </summary>
public sealed record NativeModuleEngineering : StateRecord
{
    public required uint RecipeId{get;init;}
    public required uint EngineerId{get;init;}
    public required string RecipeName{get;init;}
    public required uint RecipeLevel{get;init;}
    public required uint RecipeVersion{get;init;}
    public required uint CraftCount{get;init;}
    public required double Progress{get;init;}
    public required IReadOnlyList<NativeModuleModifier> Modifiers{get;init;}
    // The vendor supplies a locked blueprint by recipe name. It has no engineer or craft IDs.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MercName{get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MercTags{get;init;}
    internal bool IsMerc=>MercName is not null;
    internal const string LockReason="preengineered-mercgear";

    private const int MaximumModifiers=64;
    internal void Validate()
    {
        if(IsMerc?(RecipeId!=0||EngineerId!=0||RecipeVersion!=0||CraftCount!=0||RecipeLevel!=1||Progress!=1
            ||string.IsNullOrWhiteSpace(MercName)||MercName.Length>160||MercName.Any(char.IsControl)
            ||string.IsNullOrWhiteSpace(MercTags)||MercTags.Length>160||MercTags.Any(char.IsControl)
            ||Modifiers is not {Count:>0}||Modifiers.Any(m=>m is null||m.Type is not(1 or 3))):
            RecipeId==0||EngineerId==0||MercTags is not null)
            throw new ArgumentException("Invalid native engineering identity.");
        if(RecipeLevel is <1 or >5||CraftCount>64||!double.IsFinite(Progress)||Progress is <0 or >1
            ||string.IsNullOrWhiteSpace(RecipeName)||RecipeName.Length>160||RecipeName.Any(char.IsControl)
            ||Modifiers is null||Modifiers.Count>MaximumModifiers||Modifiers.Any(modifier=>modifier is null||string.IsNullOrWhiteSpace(modifier.Name)
                ||modifier.Name.Length>160||modifier.Name.Any(char.IsControl)||!double.IsFinite(modifier.Value)||modifier.Type>16)
            ||Modifiers.Select(modifier=>modifier.Name).Distinct(StringComparer.Ordinal).Count()!=Modifiers.Count)
            throw new ArgumentException("Invalid native module engineering.");
    }
    /// <summary>Writes the captured members after the module's own fields (savegame and stored-module documents).</summary>
    internal void Write(Utf8JsonWriter writer)
    {
        if(IsMerc)
        {
            var data=new JsonObject();Write(data);
            foreach(var field in data){writer.WritePropertyName(field.Key);field.Value!.WriteTo(writer);}
            return;
        }
        writer.WriteStartObject("modifiers");
        writer.WriteStartArray("modifiers");
        foreach(var modifier in Modifiers)
        {writer.WriteStartObject();writer.WriteString("name",modifier.Name);writer.WriteNumber("value",modifier.Value);writer.WriteNumber("type",modifier.Type);writer.WriteEndObject();}
        writer.WriteEndArray();
        writer.WriteNumber("progress",Progress);writer.WriteNumber("recipeID",RecipeId);writer.WriteNumber("engineerID",EngineerId);
        writer.WriteEndObject();
        writer.WriteNumber("craftCount",CraftCount);writer.WriteString("recipeName",RecipeName);
        writer.WriteNumber("recipeLevel",RecipeLevel);writer.WriteNumber("recipeVersion",RecipeVersion);
    }
    /// <summary>Same members for the JSON ship projections (NativeStationModel.Module).</summary>
    internal void Write(JsonObject output)
    {
        var modifiers=new JsonArray();
        foreach(var modifier in Modifiers)modifiers.Add(new JsonObject{["name"]=modifier.Name,["value"]=modifier.Value,["type"]=modifier.Type});
        if(IsMerc)
        {
            // The savegame parser of the client (337337 4437FE0 through 24479C0, the same in 337764) requires recipeID and engineerID: without them it refuses the
            // whole savegame ("No such value", the pilot cannot be loaded; player report 2026-12-28). 0 is what its shop parser (44385E0) takes for
            // the ids the shop listing leaves out, so the module keeps the values it had when it was bought.
            output["nameEngineered"]=MercName;output["tags"]=MercTags;
            output["recipeName"]=RecipeName;output["recipeLevel"]=RecipeLevel;
            output["modifiers"]=new JsonObject{["modifiers"]=modifiers,["type"]="merc",["progress"]=Progress,["recipeID"]=RecipeId,["engineerID"]=EngineerId};
            output["restrictions"]=new JsonObject{["removal"]=LockReason,["experimental"]=LockReason};
            return;
        }
        output["modifiers"]=new JsonObject{["modifiers"]=modifiers,["progress"]=Progress,["recipeID"]=RecipeId,["engineerID"]=EngineerId};
        output["craftCount"]=CraftCount;output["recipeName"]=RecipeName;output["recipeLevel"]=RecipeLevel;output["recipeVersion"]=RecipeVersion;
    }
    /// <summary>
    /// Host-owned restore: an older replaceable save module deserializes the save without this member (and the hot flag, NativeModuleSnapshot.Hot) and would drop it.
    /// Every module that is the same instance (vessel/slot/module id, or storage slot/module id) keeps the host value.
    /// </summary>
    internal static NativeCommanderSave Restore(NativeCommanderSave before,NativeCommanderSave candidate)
    {
        NativeSlotSnapshot[] Slots(IReadOnlyList<NativeSlotSnapshot> slots,IReadOnlyList<NativeSlotSnapshot>? original)=>slots.Select(slot=>
            slot?.Module is {} module&&original?.FirstOrDefault(value=>value?.Name==slot.Name)?.Module is {} old&&old.Id==module.Id&&old.Name==module.Name
                ?slot with{Module=module with{Engineering=old.Engineering,Hot=old.Hot,CleanCost=old.CleanCost}}:slot).ToArray();
        if(candidate.Snapshot?.Vessels is null||candidate.StoredModules is null)return candidate;
        var vessels=candidate.Snapshot.Vessels.Select(ship=>
        {
            if(ship?.Modules is null||ship.FixedModules is null)return ship!;
            var original=before.Snapshot.Vessels.FirstOrDefault(value=>value.Id==ship.Id);
            return ship with{Modules=Slots(ship.Modules,original?.Modules),FixedModules=Slots(ship.FixedModules,original?.FixedModules)};
        }).ToArray();
        // Malformed entries are left for NativeStoredModule.Validate to reject.
        var stored=candidate.StoredModules.Select(entry=>entry?.Module is not null&&before.StoredModules.FirstOrDefault(value=>value.SlotId==entry.SlotId)?.Module is {} old
            &&old.Id==entry.Module.Id&&old.Name==entry.Module.Name?entry with{Module=entry.Module with{Engineering=old.Engineering,Hot=old.Hot,CleanCost=old.CleanCost}}:entry).ToArray();
        return candidate with{Snapshot=candidate.Snapshot with{Vessels=vessels},StoredModules=stored};
    }
}
