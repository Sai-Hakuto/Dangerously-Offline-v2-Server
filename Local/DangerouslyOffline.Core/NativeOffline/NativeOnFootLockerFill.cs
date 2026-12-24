using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// One ship-locker list after an owner fill-locker grant (TEST-CHEATS.md section 6): the catalogue rows of the list, its POLICY capacity (null:
/// no category total), units before and after (every row of the list, mission rows included), rows raised by the fill and catalogue rows left
/// below the requested quantity (capacity, or held mission rows only).
/// </summary>
public sealed record LockerFillCategory(string List,int CatalogueRows,int? Capacity,long UnitsBefore,long UnitsAfter,int RowsRaised,int RowsBelowQuantity);

/// <summary>
/// fill-locker (TEST CONVENIENCE for an owner's private world, TEST-CHEATS.md section 6): tops every on-foot microresource of the local catalogue up
/// to a requested quantity in the imported ship locker (NativeOnFootInventory.ShipLocker, served verbatim by commander/savegame).
/// <list type="bullet">
/// <item>Catalogue: the 200 bartender rows (54 items, 33 components, 113 data; <see cref="BartenderRows"/>) and the 6 Pioneer Supplies consumables
/// (<see cref="Consumables"/>). New rows have the captured locker row shape {id, quantity, value: string}: value = the untaxed Pioneer base for a
/// consumable (EVIDENCE: the consumable buy reply), else the bartender sell price (EVIDENCE: the settlement loot table of GROUND-MISSIONS-STATUS.md:
/// every captured locker value equals credits_sell_baseprice).</item>
/// <item>Top-up only: a row already holding the quantity or more is never lowered. Rows that carry a missionId are never merged into (a plain row is
/// added beside them) and are never changed.</item>
/// <item>POLICY capacity, unverified (<see cref="LockerCapacity"/>): each of items, components and data is kept at or under 1000 units in total,
/// counting every row already held. No capture and no exe string carries the ship-locker limits (they live in the encrypted game data; the exe only
/// has the "$MicroResourceFull" texts); the figure is an assumption to change in that one table when evidence shows the real limit. Consumables
/// have no category total; each row stays at or under <see cref="MaximumFillQuantity"/>.</item>
/// <item>Order within a list: every material of a grade upgrade (<see cref="UpgradeSets"/>) or an on-foot engineer modification
/// (<see cref="ModificationCosts"/>) first, then the rest of the catalogue. Each tier is raised to the highest common level (water filling, at most the
/// quantity) that the remaining capacity allows, so a clamped fill still spreads evenly and the engineering materials are served first.</item>
/// </list>
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    /// <summary>POLICY: the largest quantity one fill may set a row to (also the per-row bound of the consumables).</summary>
    internal const int MaximumFillQuantity=100;
    /// <summary>POLICY (see the class remarks): the category totals of the ship locker; consumables have no total.</summary>
    internal static readonly IReadOnlyDictionary<string,int> LockerCapacity=new Dictionary<string,int>(StringComparer.Ordinal){["items"]=1000,["components"]=1000,["datas"]=1000};
    /// <summary>The ship-locker lists in their captured savegame order.</summary>
    internal static readonly string[] LockerLists=["items","components","consumables","datas"];

    internal sealed record FillRow(uint Id,string List,string Value,bool Engineering);
    /// <summary>Every material a grade upgrade or an on-foot engineer modification consumes.</summary>
    internal static IReadOnlySet<uint> EngineeringMaterials=>FillTables.Engineering;
    /// <summary>The fill catalogue in catalogue order: the bartender rows, then the Pioneer consumables.</summary>
    internal static IReadOnlyList<FillRow> FillCatalogue=>FillTables.Catalogue;
    /// <summary>
    /// Built on first use: the source tables are static fields of other parts of this partial class, whose initialization order relative to this
    /// file is unspecified, so they are never read from a field initializer here.
    /// </summary>
    private static class FillTables
    {
        internal static readonly IReadOnlySet<uint> Engineering=UpgradeSets.SelectMany(set=>set.Materials)
            .Concat(ModificationCosts.SelectMany(cost=>cost.Materials.Keys)).ToHashSet();
        internal static readonly IReadOnlyList<FillRow> Catalogue=BartenderRows
            .Select(row=>new FillRow(row.Id,row.Locker,row.Sell.ToString(CultureInfo.InvariantCulture),Engineering.Contains(row.Id)))
            .Concat(Consumables.Select(item=>new FillRow(item.Id,"consumables",item.Base.ToString(CultureInfo.InvariantCulture),false))).ToArray();
    }

    /// <summary>A quantity must be 1..<see cref="MaximumFillQuantity"/>.</summary>
    internal static void RequireFillQuantity(long quantity)
    {
        if(quantity is <1 or >MaximumFillQuantity)
            throw new InvalidDataException("The fill-locker quantity must be 1.."+MaximumFillQuantity.ToString(CultureInfo.InvariantCulture)+".");
    }

    /// <summary>
    /// Plans the fill on a copy of the locker (nothing is assigned). Returns the candidate locker, the per-list summary and whether any row changed.
    /// </summary>
    internal static (JsonObject Locker,IReadOnlyList<LockerFillCategory> Categories,bool Changed) PlanLockerFill(NativeOnFootInventory onFoot,int quantity)
    {
        RequireFillQuantity(quantity);
        var locker=Locker(onFoot);
        var categories=new List<LockerFillCategory>();var changed=false;
        foreach(var name in LockerLists)
        {
            var list=locker[name]!.AsArray();
            long before=0;foreach(var entry in list.OfType<JsonObject>())before+=Count(entry);
            int? capacity=LockerCapacity.TryGetValue(name,out var cap)?cap:null;
            var room=capacity is {} total?Math.Max(0,total-before):long.MaxValue;
            var rows=FillCatalogue.Where(row=>row.List==name).ToArray();
            // The plain (non-mission) row of each catalogue id, if held.
            JsonObject? Plain(uint id)=>list.OfType<JsonObject>().FirstOrDefault(entry=>Id(entry)==id&&entry["missionId"] is null);
            var raised=0;
            foreach(var tier in new[]{rows.Where(row=>row.Engineering).ToArray(),rows.Where(row=>!row.Engineering).ToArray()})
            {
                if(tier.Length==0)continue;
                var held=tier.Select(row=>Plain(row.Id) is {} entry?Count(entry):0).ToArray();
                long Need(int level){long sum=0;foreach(var count in held)if(count<level)sum+=level-count;return sum;}
                var level=quantity;
                while(level>0&&Need(level)>room)level--;
                if(level==0)continue;
                for(var index=0;index<tier.Length;index++)
                {
                    if(held[index]>=level)continue;
                    if(Plain(tier[index].Id) is {} entry)entry["quantity"]=level;
                    else list.Add(new JsonObject{["id"]=tier[index].Id,["quantity"]=level,["value"]=tier[index].Value});
                    raised++;
                }
                room-=Need(level);
            }
            long after=0;foreach(var entry in list.OfType<JsonObject>())after+=Count(entry);
            var below=rows.Count(row=>(Plain(row.Id) is {} entry?Count(entry):0)<quantity);
            categories.Add(new(name,rows.Length,capacity,before,after,raised,below));
            changed|=raised>0;
        }
        return (locker,categories,changed);
    }

    /// <summary>
    /// The inventory with <paramref name="locker"/> through the import validator (the same check every on-foot change passes). Throws
    /// InvalidDataException when it would not be valid; nothing is assigned.
    /// </summary>
    internal static JsonElement ValidatedLocker(NativeOnFootInventory onFoot,JsonObject locker)
        =>NativeProfileImport.ValidateOnFoot(Array(onFoot.Suits),Array(onFoot.WeaponRack),locker,
            onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList(),onFoot.CurrentLoadout).ShipLocker;
}
