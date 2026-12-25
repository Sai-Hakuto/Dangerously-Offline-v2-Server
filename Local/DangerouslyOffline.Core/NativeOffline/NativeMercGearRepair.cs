using System.Globalization;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Merc Gear bought in the first public version (alpha f059f1a7). That version sold it as a plain module: no blueprint, no load, and an ordinary definition under the
/// vendor's id, whose name then blocks the ordinary module of the same symbol (<see cref="NativeSavegameCatalogue"/>: ordinary names are unique). This gives every such
/// item, fitted on any ship, stored or in transfer, what a purchase gives now: the vendor's blueprint and a full load. A recorded load stays, but not above the new maximum.
/// The definition becomes a vendor variant in the same commit, also when the item was sold again and only its definition is left.
/// <para>Changed in the save, not when it is read: only a save with the variant definition may hold the ordinary module too. The members are those the first version already
/// reads, so a repaired save still loads there.</para>
/// <para>POLICY (when): the main-menu window, as NativeKillWarrantRefund: the client reads its ships again after it. No marker: a repaired item needs nothing, so a second
/// run changes nothing, and an item bought after going back to the first version is repaired later. That version cannot sell an id again once it is a variant.</para>
/// <para>An item the pilot had a workshop change keeps that blueprint and gets the full load for it, if none is recorded: a module without a load has no rearm row. It stays
/// without one when the blueprint changes the ammunition, which this server does not compute for an official blueprint. While such an item exists its definition stays
/// ordinary, as the save checks require.</para>
/// </summary>
internal static class NativeMercGearRepair
{
    /// <summary>What a run changed: definitions made variants, modules given a blueprint or a load.</summary>
    internal sealed record Result(int Definitions,int Modules);

    /// <summary>Repairs the commander's Merc Gear; null when there was nothing to do, for a legacy commander, or when the price list has no blueprints (its correction file
    /// is missing). Throws on a refused commit, with the account unchanged.</summary>
    internal static Result? Apply(AccountState account,NativeReferencePrices? prices,NativeModuleCatalogue? catalogue)
    {
        if(prices is null||account.NativeSave is not {} held||!NativeContentBuild.LawAndDisorder(account))return null;
        NativeModuleEngineering? Factory(uint id,string name)=>prices.CoinStock.Contains(id)&&prices.Modules[id] is {PreEngineering:{IsMerc:true} gear} row&&row.Name==name?gear:null;
        // Every module of a save has a definition there, so a save without a vendor's id holds no Merc Gear.
        if(held.Catalogue.Modules.All(definition=>Factory(definition.Id,definition.Name) is null))return null;
        var save=Current(account);var modules=0;var workshop=new HashSet<uint>();
        NativeModuleSnapshot Fix(NativeModuleSnapshot module)
        {
            if(module.Default is {} standard)workshop.Add(standard.Id);   // a plain reference: it may not name a variant either
            if(Factory(module.Id,module.Name) is not {} gear)return module;
            if(module.Engineering is {IsMerc:false} own)
            {
                workshop.Add(module.Id);
                if(module.Ammo is not null||FullAmmo(catalogue,module.Id,module.Name,own) is not {} loaded)return module;
                modules++;return module with{Ammo=loaded};
            }
            if(module is {Engineering:not null,Ammo:not null})return module;
            var full=FullAmmo(catalogue,module.Id,module.Name,gear);
            var load=full is null||module.Ammo is not {} old?module.Ammo??full:new(Math.Min(old.Clip,full.Clip),Math.Min(old.Hopper,full.Hopper));
            if(module.Engineering is not null&&load is null)return module;
            modules++;return module with{Engineering=module.Engineering??gear,Ammo=load};
        }
        NativeSlotSnapshot[] Slots(IReadOnlyList<NativeSlotSnapshot> slots)=>slots.Select(slot=>slot.Module is {} module&&Fix(module) is var changed&&!ReferenceEquals(changed,module)
            ?slot with{Module=changed}:slot).ToArray();
        var vessels=save.Snapshot.Vessels.Select(ship=>ship with{Modules=Slots(ship.Modules),FixedModules=Slots(ship.FixedModules)}).ToArray();
        var stored=save.StoredModules.Select(entry=>Fix(entry.Module) is var changed&&!ReferenceEquals(changed,entry.Module)?entry with{Module=changed}:entry).ToArray();
        var definitions=0;
        var names=save.Catalogue.Modules.Select(definition=>
        {
            if(definition.MercVariant||workshop.Contains(definition.Id)||Factory(definition.Id,definition.Name) is null)return definition;
            definitions++;return definition with{MercVariant=true};
        }).ToArray();
        if(modules==0&&definitions==0)return null;
        Commit(account,save with{Snapshot=save.Snapshot with{Vessels=vessels},StoredModules=stored,Catalogue=save.Catalogue with{Modules=names}});
        OfflineDiagnostics.Current?.Write("info","business.shipyard","merc.repair","Merc Gear of the first version got its blueprint and load.",new Dictionary<string,string?>
        {
            ["modules"]=modules.ToString(CultureInfo.InvariantCulture),["definitions"]=definitions.ToString(CultureInfo.InvariantCulture),
        });
        return new(definitions,modules);
    }
}
