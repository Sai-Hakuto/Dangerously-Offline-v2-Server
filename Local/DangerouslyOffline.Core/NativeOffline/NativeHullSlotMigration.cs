using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core;

/// <summary>One hull slot a mod changed in a save (<see cref="NativeCommanderSave.ModHullSlots"/>). Kind is "added" or "resized".</summary>
public sealed record NativeModHullSlot([property: JsonRequired] string Hull,[property: JsonRequired] string Slot,[property: JsonRequired] string Kind) : StateRecord;

/// <summary>
/// Keeps a pilot's stored hull definitions in step with the hull slot mods of the running price pack (ships.md F3: Build uses the save's
/// definition before the pack, and the save validation requires every vessel to carry exactly its definition's slots, so a pilot who
/// already owned the hull kept the stock slots while the modded client showed more). <see cref="MigrateSave"/> runs in the login
/// transaction; <see cref="Record"/> runs after every data call and only writes the ledger. Both are idempotent.
///
/// POLICY (testing_tools/mod-manager/RECIPES.md "Hull slot mods and pilot saves"):
/// <list type="bullet">
/// <item>Ledger: a mod slot a definition holds while the pack lists it (a SlotNN/MilitaryNN/CargoNN/PassengerNN slot the client's own
/// table lacks for that hull) is recorded as "added"; a stock slot whose class the pack declares (slotClasses) as "resized". This happens
/// at login and right after any call that created or refitted a hull (a purchase under the mod), so a mod disabled before the next login
/// is still reverted.</item>
/// <item>Removed: a recorded added slot the pack no longer lists (the mod was disabled, or another mod replaced it) leaves the
/// definition and every vessel. A module fitted in it moves to storage, unlocated (MarketId 0: offered at the next outfitting, no
/// transfer fee), as the same module instance (engineering, ammunition and hot state kept); the ship's module value drops by its value.</item>
/// <item>Added: a mod slot the pack lists and the definition lacks is inserted empty and optional, in pack order, into the definition and
/// every vessel of that hull, when the definition's remaining slots appear in the pack's list in the same order; otherwise the insertion
/// for that hull is skipped and logged (removals still run).</item>
/// <item>Resized: a module larger than a recorded resized slot's current class (declared, else the client table, else the name) moves to
/// storage the same way. The entry is dropped once the declaration is gone.</item>
/// <item>Per hull, all or nothing: a storage that cannot take the hull's displaced modules, or a displaced module without identity,
/// leaves that hull (definition, vessels, ledger entries) unchanged and is logged; other hulls still migrate.</item>
/// <item>Never touched: slots the ledger does not name, hulls the client table does not know (clones), core slots.
/// EVIDENCE (2026-11-20, test StockPackLeavesEveryHullAlone): every SlotNN/MilitaryNN/CargoNN/PassengerNN slot of all 49 hulls of the
/// stock TEST price pack is a row of the client table, so a stock pack inserts nothing and an unmodded pilot's save is never changed.</item>
/// </list>
/// </summary>
internal static class NativeHullSlotMigration
{
    internal const string Added="added",Resized="resized";
    private const int MostEntries=4096;
    private static readonly Regex Addable=new("^(?:Slot[0-9]{2}_Size[0-9]+|(?:Military|Cargo|Passenger)[0-9]+)\\z",RegexOptions.CultureInvariant);
    private static readonly string[] MountSizes=["tiny","small","medium","large","huge"];

    /// <summary>What a migration changed (Save null when nothing changes) and the hulls it had to leave as they were.</summary>
    internal sealed record Outcome(NativeCommanderSave? Save,int Added,int Removed,int Stored,IReadOnlyList<string> Refusals)
    {
        internal bool Unchanged=>Save is null&&Refusals.Count==0;
    }

    /// <summary>Applies <see cref="Migrate"/> to the account's current save through the station commit. Returns true when the save changed.</summary>
    internal static bool MigrateSave(AccountState account,NativeReferencePrices? prices)
    {
        if(prices is null||account.NativeSave is null)return false;
        var outcome=Migrate(account.NativeSave.ExportCurrent(account),prices,NativeHullSlotClasses.Bundled);
        foreach(var reason in outcome.Refusals)
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard","hullslots.migration.refused",
                "Hull slot mod migration left one hull unchanged: "+reason);
        if(outcome.Save is null)return false;
        NativeStationModel.Commit(account,outcome.Save);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","hullslots.migrated",
            "Hull slot mods changed stored hull definitions.",new Dictionary<string,string?>{["added"]=outcome.Added.ToString(CultureInfo.InvariantCulture),
                ["removed"]=outcome.Removed.ToString(CultureInfo.InvariantCulture),["stored"]=outcome.Stored.ToString(CultureInfo.InvariantCulture)});
        return true;
    }

    /// <summary>
    /// Records the mod slots and declared classes the save's definitions hold now (ledger only: nothing is inserted, removed or stored).
    /// Run after each data call, so a hull bought or refitted under a mod is reverted correctly even if the mod goes before the next login.
    /// </summary>
    internal static bool Record(AccountState account,NativeReferencePrices? prices)
    {
        if(prices is null||account.NativeSave is not {} save)return false;
        var before=Clean(save);
        var ledger=before.ToList();
        foreach(var definition in save.Catalogue.Ships)
            if(NativeHullSlotClasses.Bundled.HasStockHull(definition.Name))
                Adopt(definition,definition.Modules.Select(slot=>slot.Name).ToList(),prices,NativeHullSlotClasses.Bundled,ledger);
        if(ledger.Count==before.Count&&(save.ModHullSlots?.Count??0)==before.Count)return false;
        account.NativeSave=save with{ModHullSlots=ledger.Count==0?null:ledger.ToArray()};
        return true;
    }

    /// <summary>The migrated save. <paramref name="stock"/> is the client's own table.</summary>
    internal static Outcome Migrate(NativeCommanderSave save,NativeReferencePrices prices,NativeHullSlotClasses stock)
    {
        if((save.ModHullSlots?.Count??0)>MostEntries)return new(null,0,0,0,["the hull slot ledger is too long"]);
        var classes=prices.HullSlotClasses;
        var original=Clean(save);
        var ledger=original.ToList();
        var ships=save.Catalogue.Ships.ToList();
        var vessels=save.Snapshot.Vessels.ToList();
        var storage=save.StoredModules.ToList();var highWater=NativeStoredModule.HighWater(save);
        var refusals=new List<string>();
        int added=0,removed=0,stored=0;
        for(var index=0;index<ships.Count;index++)
        {
            var definition=ships[index];
            if(!stock.HasStockHull(definition.Name))continue;
            var hull=definition.Name;
            var pack=prices.Ship(hull)?.Slots;
            var names=definition.Modules.Select(slot=>slot.Name).ToList();
            var hullLedger=ledger.Where(entry=>entry.Hull==hull).ToList();
            // Slots to remove first: recorded additions the pack no longer lists. Their modules are taken before any rebuild.
            var gone=hullLedger.Where(entry=>entry.Kind==Added&&pack?.Contains(entry.Slot)!=true&&names.Contains(entry.Slot)).Select(entry=>entry.Slot).ToHashSet();
            hullLedger.RemoveAll(entry=>entry.Kind==Added&&pack?.Contains(entry.Slot)!=true);
            var kept=names.Where(name=>!gone.Contains(name)).ToList();
            Adopt(definition,kept,prices,stock,hullLedger);
            var modded=pack?.Where(slot=>Addable.IsMatch(slot)&&stock.Stock(hull,slot) is null).ToList()??[];
            var missing=modded.Where(slot=>!kept.Contains(slot)&&definition.FixedModules.All(fixedSlot=>fixedSlot.Name!=slot)).ToList();
            if(missing.Count>0&&!InOrder(kept,pack!))
            {
                refusals.Add(hull+": the stored slot order is not the price pack's; added slots were not inserted");
                missing.Clear();
            }
            var takes=new List<(int Vessel,string Slot,NativeModuleSnapshot Module,bool Remove)>();
            var newVessels=new Dictionary<int,NativeShipSnapshot>();
            for(var v=0;v<vessels.Count;v++)
                if(vessels[v].Name==hull)
                    foreach(var slot in vessels[v].Modules.Where(slot=>gone.Contains(slot.Name)&&slot.Module is not null))
                        takes.Add((v,slot.Name,slot.Module!,true));
            var slots=missing.Count>0
                ?pack!.Where(slot=>kept.Contains(slot)||missing.Contains(slot)).Select(slot=>definition.Modules.FirstOrDefault(value=>value.Name==slot)??new NativeSlotDefinition(slot,false)).ToArray()
                :definition.Modules.Where(slot=>!gone.Contains(slot.Name)).ToArray();
            for(var v=0;v<vessels.Count;v++)
                if(vessels[v].Name==hull)
                {
                    var vessel=vessels[v];
                    newVessels[v]=vessel with{Modules=slots.Select(slot=>vessel.Modules.FirstOrDefault(value=>value.Name==slot.Name)??new NativeSlotSnapshot(slot.Name,null)).ToArray()};
                }
            foreach(var slot in missing.Where(slot=>!hullLedger.Any(entry=>entry.Slot==slot&&entry.Kind==Added)))hullLedger.Add(new(hull,slot,Added));
            // Resized slots: anything above the current class leaves; the entry goes once the declaration is gone.
            foreach(var entry in hullLedger.Where(entry=>entry.Kind==Resized).ToArray())
            {
                var capacity=Capacity(classes,hull,entry.Slot);
                foreach(var (v,vessel) in newVessels)
                    if(vessel.Modules.FirstOrDefault(slot=>slot.Name==entry.Slot)?.Module is {} module&&Size(module.Name)>capacity)
                        takes.Add((v,entry.Slot,module,false));
                if(classes.Override(hull,entry.Slot) is null)hullLedger.Remove(entry);
            }
            // All or nothing for this hull.
            if(takes.Any(take=>take.Module.Id==0))
            {
                refusals.Add(hull+": a displaced module has no identity and cannot be stored");
                continue;
            }
            if(storage.Count+takes.Count>NativeShipyardServices.StorageCapacity)
            {
                refusals.Add(hull+": module storage cannot take every displaced module");
                continue;
            }
            foreach(var take in takes)
            {
                highWater=NativeShipyardServices.Store(save,storage,take.Module,0,highWater);
                var vessel=newVessels[take.Vessel];
                newVessels[take.Vessel]=vessel with
                {
                    Modules=take.Remove?vessel.Modules:vessel.Modules.Select(slot=>slot.Name==take.Slot?slot with{Module=null}:slot).ToArray(),
                    Value=vessel.Value with{Modules=vessel.Value.Modules>take.Module.Value?vessel.Value.Modules-take.Module.Value:0}
                };
            }
            // An emptied slot is optional from now on (as after outfitting).
            var emptied=takes.Where(take=>!take.Remove).Select(take=>take.Slot).ToHashSet();
            ships[index]=definition with{Modules=slots.Select(slot=>emptied.Contains(slot.Name)?slot with{RequiredModule=false}:slot).ToArray()};
            foreach(var (v,vessel) in newVessels)vessels[v]=vessel;
            ledger.RemoveAll(entry=>entry.Hull==hull);
            ledger.AddRange(hullLedger);
            added+=missing.Count;removed+=gone.Count;stored+=takes.Count;
        }
        var sameLedger=ledger.Count==original.Count&&ledger.All(original.Contains)&&(save.ModHullSlots?.Count??0)==original.Count;
        if(added==0&&removed==0&&stored==0&&sameLedger)return new(null,0,0,0,refusals);
        var migrated=save with
        {
            Catalogue=save.Catalogue with{Ships=ships},
            Snapshot=save.Snapshot with{Vessels=vessels},
            StoredModules=storage,StorageSlotHighWater=highWater,
            ModHullSlots=ledger.Count==0?null:ledger.ToArray()
        };
        return new(migrated,added,removed,stored,refusals);
    }

    /// <summary>The ledger without nulls, duplicates and entries of hulls the save no longer defines.</summary>
    private static IReadOnlyList<NativeModHullSlot> Clean(NativeCommanderSave save)=>(save.ModHullSlots??[])
        .Where(entry=>entry is not null&&save.Catalogue.Ships.Any(ship=>ship.Name==entry.Hull)).Distinct().ToArray();

    /// <summary>Records the mod slots and declared stock classes of one definition (<paramref name="names"/>: the slots it keeps).</summary>
    private static void Adopt(NativeShipDefinition definition,IReadOnlyList<string> names,NativeReferencePrices prices,NativeHullSlotClasses stock,List<NativeModHullSlot> ledger)
    {
        var hull=definition.Name;var pack=prices.Ship(hull)?.Slots;var classes=prices.HullSlotClasses;
        bool Recorded(string slot,string kind)=>ledger.Any(entry=>entry.Hull==hull&&entry.Slot==slot&&entry.Kind==kind);
        if(pack is not null)
            foreach(var slot in names.Where(slot=>Addable.IsMatch(slot)&&stock.Stock(hull,slot) is null&&pack.Contains(slot)&&!Recorded(slot,Added)).ToArray())
                ledger.Add(new(hull,slot,Added));
        foreach(var slot in names.Where(slot=>classes.Override(hull,slot) is not null&&stock.Stock(hull,slot) is not null&&!Recorded(slot,Resized)).ToArray())
            ledger.Add(new(hull,slot,Resized));
    }

    /// <summary>Whether <paramref name="stored"/> appears in <paramref name="pack"/> in the same order (gaps allowed).</summary>
    private static bool InOrder(IReadOnlyList<string> stored,IReadOnlyList<string> pack)
    {
        var at=0;
        foreach(var slot in stored)
        {
            while(at<pack.Count&&pack[at]!=slot)at++;
            if(at==pack.Count)return false;
            at++;
        }
        return true;
    }

    /// <summary>The largest module size a slot takes now: a declared or table class, else the size in the name (hardpoint mount word).</summary>
    internal static int Capacity(NativeHullSlotClasses classes,string hull,string slot)
    {
        var mount=Array.FindIndex(MountSizes,size=>slot.StartsWith(size,StringComparison.OrdinalIgnoreCase));
        if(slot.Contains("Hardpoint",StringComparison.Ordinal))return classes.Override(hull,slot) is {} declared and >0?declared:mount;
        return classes.Class(hull,slot)??(Regex.Match(slot,"_Size([0-9]+)$") is {Success:true} match?int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture):int.MaxValue);
    }

    /// <summary>A module's size: the mount word of a weapon or utility (utility 0), else the _sizeN segment, else 0.</summary>
    internal static int Size(string module)
    {
        var name=module.ToLowerInvariant();var segments=name.Split('_');
        if(name.StartsWith("hpt_",StringComparison.Ordinal))
            return segments.Contains("size0")?0:Math.Max(0,Array.FindLastIndex(MountSizes,size=>segments.Contains(size)));
        return Regex.Match(name,"_size([0-9]+)") is {Success:true} match?int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture):0;
    }
}
