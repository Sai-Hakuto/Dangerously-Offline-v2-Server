namespace DangerouslyOffline.Core;

/// <summary>One derivable field the store repaired on open: the account (empty for workspace-level fields), the field and its old and new value.</summary>
public sealed record NativeSaveRepairRecord(string AccountId,string Field,string OldValue,string NewValue)
{
    public override string ToString()=>(AccountId.Length==0?"":AccountId+": ")+Field+" "+OldValue+" -> "+NewValue;
}

/// <summary>
/// Repairs, in place, only saved fields that <see cref="StateStore"/> validation rejects AND that have exactly one correct value
/// derivable from other saved data (counters and high-water marks below the ids they must cover, negative revision counters).
/// Everything else (missing objects, duplicate identities, bad roles, unknown schema, out-of-catalogue resources...) is left
/// untouched so validation still refuses the file. It runs on unvalidated data: anything unexpected (nulls, empty lists) is
/// skipped, never thrown. Idempotent; a save that already validates is never changed.
/// <para>
/// Unvalidated counters are deliberately NOT touched even when they look low, because the save loads today and the rule is
/// "no change to a valid save": NativeMissionLedger.LastMissionId (accept allocates past it) and
/// NativeCommanderSave.StorageSlotHighWater (allocation already takes the max present slot id).
/// </para>
/// </summary>
public static class NativeSaveRepair
{
    /// <param name="now">Unix seconds stamped on a claim whose market id moved (<see cref="NativeColonyClaim.MarketMovedUnix"/>); null = the wall clock.</param>
    public static IReadOnlyList<NativeSaveRepairRecord> Repair(DatabaseState state,long? now=null)
    {
        var repairs=new List<NativeSaveRepairRecord>();
        if(state is null||state.Schema is <1 or >DatabaseState.CurrentSchema)return repairs;
        // Validation: NativeResourceRevision>=0. A revision only has to move for readers to refresh; 0 is the initial value.
        if(state.NativeResourceRevision<0)
        {
            repairs.Add(new("","nativeResourceRevision",Text(state.NativeResourceRevision),"0"));
            state.NativeResourceRevision=0;
        }
        if(state.Accounts is null)return repairs;
        foreach(var (id,account) in state.Accounts.OrderBy(pair=>pair.Key,StringComparer.Ordinal))
        {
            if(account is null)continue;
            VesselHighWater(id??"",account,repairs);
            Powerplay(id??"",account,repairs);
            ColonyMarkets(id??"",account,repairs,now??DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            VehiclePaint(id??"",account,repairs);
            // Validation: NativeArx.Revision>=0 (NativeArxLedger.Valid); 0 is the value older files load.
            if(account.NativeArx is {Revision:<0} arx)
            {
                repairs.Add(new(id??"","nativeArx.revision",Text(arx.Revision),"0"));
                arx.Revision=0;
            }
        }
        return repairs;
    }

    /// <summary>
    /// NativeLaunchbay.Validate: a non-zero VesselIdHighWater must cover every launch-bay vehicle id (0 is the legacy "no mark" value
    /// and is accepted as is). The mark is "highest vessel or vehicle id ever allocated", so it is raised to the highest id present.
    /// </summary>
    private static void VesselHighWater(string id,AccountState account,List<NativeSaveRepairRecord> repairs)
    {
        if(account.NativeSave is not {} save||save.VesselIdHighWater==0||save.LaunchBays is not {} bays)return;
        var vehicles=bays.Values.Where(entries=>entries is not null).SelectMany(entries=>entries).Where(entry=>entry is not null)
            .Select(entry=>entry.VehicleId).Where(vehicle=>vehicle!=uint.MaxValue).DefaultIfEmpty(0u).Max();
        if(vehicles<=save.VesselIdHighWater)return;
        var vessels=save.Snapshot?.Vessels is {} list?list.Where(ship=>ship is not null).Select(ship=>ship.Id).Where(vessel=>vessel!=uint.MaxValue).DefaultIfEmpty(0u).Max():0u;
        var mark=Math.Max(vehicles,vessels);
        repairs.Add(new(id,"nativeSave.vesselIdHighWater",Text(save.VesselIdHighWater),Text(mark)));
        account.NativeSave=save with{VesselIdHighWater=mark};
    }

    /// <summary>NativePowerplayLedger.Valid: NextId (the last issued assignment id) must be >=0 and cover every assignment id.</summary>
    private static void Powerplay(string id,AccountState account,List<NativeSaveRepairRecord> repairs)
    {
        if(account.NativePowerplay is not {Assignments:{} rows} ledger)return;
        var highest=rows.Where(row=>row is not null).Select(row=>row.Id).DefaultIfEmpty(0L).Max();
        var next=Math.Max(Math.Max(ledger.NextId,highest),0L);
        if(next==ledger.NextId)return;
        repairs.Add(new(id,"nativePowerplay.nextId",Text(ledger.NextId),Text(next)));
        ledger.NextId=next;
    }

    /// <summary>
    /// Colonisation hub and port market ids of the legacy band (<see cref="NativeColonies.LegacyMarketBase"/>, inside the client's fleet carrier band, which
    /// hung the system map) move to the same offset of the current band (<see cref="NativeColonies.Migrate"/>): the claim's hub and port, the last dock
    /// and every ship's market location. An exception to "validation-rejected fields only": a legacy claim would otherwise fail
    /// <see cref="NativeColonyClaim.Valid"/> and be skipped (never a load failure), and the new id is the one derivable value. Wallet history rows keep
    /// the id the commander saw at the time.
    /// </summary>
    private static void ColonyMarkets(string id,AccountState account,List<NativeSaveRepairRecord> repairs,long now)
    {
        void Move(string field,ulong value,Action<ulong> set)
        {
            var moved=NativeColonies.Migrate(value);
            if(moved==value)return;
            repairs.Add(new(id,field,Text((long)value),Text((long)moved)));
            set(moved);
        }
        if(account.NativeColonisation?.Claims is {} claims)
            for(var i=0;i<claims.Count;i++)
            {
                if(claims[i] is not {} claim)continue;
                var before=repairs.Count;
                if(claim.Depot is {} depot)Move($"nativeColonisation.claims[{i}].depot.marketId",depot.MarketId,value=>depot.MarketId=value);
                if(claim.Station is {} station)Move($"nativeColonisation.claims[{i}].station.marketId",station.MarketId,value=>station.MarketId=value);
                // The document stamp must move past what the client cached (NativeStarsystemCatalog.ColonyChange); the old stamp was at most now.
                if(repairs.Count>before)claim.MarketMovedUnix=Math.Max(now,1);
            }
        if(account.NativeCombat?.LastDock is {} dock)Move("nativeCombat.lastDock.marketId",dock.MarketId,value=>dock.MarketId=value);
        if(account.NativeSave is not {Snapshot.Vessels:{} vessels} save)return;
        NativeMarketLocation? Moved(NativeMarketLocation? location,string field)
        {
            if(location is null)return null;
            var result=location;
            Move(field,location.MarketId,value=>result=location with{MarketId=value});
            return result;
        }
        var changed=false;
        var ships=vessels.Select((ship,index)=>
        {
            if(ship is null)return ship!;
            var market=Moved(ship.MarketLocation,$"nativeSave.snapshot.vessels[{index}].marketLocation.marketId");
            var last=Moved(ship.LastMarketLocation,$"nativeSave.snapshot.vessels[{index}].lastMarketLocation.marketId");
            if(ReferenceEquals(market,ship.MarketLocation)&&ReferenceEquals(last,ship.LastMarketLocation))return ship;
            changed=true;
            return ship with{MarketLocation=market,LastMarketLocation=last};
        }).ToList();
        if(changed)account.NativeSave=save with{Snapshot=save.Snapshot with{Vessels=ships}};
    }

    /// <summary>
    /// A launch-bay vehicle's cosmetic in a ship's cosmetic slot: servers up to alpha-fc5ff7ee wrote a Livery fit of an SRV or fighter into the current ship
    /// (<see cref="NativeShipyardServices"/>, modules/trade vesselId), and the client crashes or drops the session when it shows that ship. The slot is emptied
    /// (the hull's stock look) in the save and in its inventory mirror; the overwritten item is not recorded anywhere and stays owned. An exception to
    /// "validation-rejected fields only", like <see cref="ColonyMarkets"/>: such a save validates but cannot be played. Generic items (decals, colours) fit any hull.
    /// </summary>
    private static void VehiclePaint(string id,AccountState account,List<NativeSaveRepairRecord> repairs)
    {
        if(account.NativeSave is not {Snapshot.Vessels:{} vessels} save)return;
        var changed=false;
        var ships=vessels.Select((ship,index)=>
        {
            if(ship?.Modules is not {} modules||!modules.Any(Foreign))return ship!;
            var definition=save.Catalogue?.Ships?.FirstOrDefault(value=>value?.Name==ship.Name)?.Modules;
            var mirror=account.Commander?.Ships?.FirstOrDefault(value=>value?.Id==Text(ship.Id))?.Modules;
            return ship with{Modules=modules.Select(slot=>
            {
                // A slot the hull may not leave empty stays as it is: the repair must never make a readable save unreadable.
                if(!Foreign(slot)||definition?.FirstOrDefault(value=>value?.Name==slot.Name) is {RequiredModule:true})return slot;
                repairs.Add(new(id,$"nativeSave.snapshot.vessels[{index}].modules.{slot.Name}",slot.Module!.Name,"empty"));
                mirror?.RemoveAll(value=>value?.Slot==slot.Name);changed=true;
                return slot with{Module=null};
            }).ToArray()};
        }).ToList();
        if(changed)account.NativeSave=save with{Snapshot=save.Snapshot with{Vessels=ships}};
        static bool Foreign(NativeSlotSnapshot? slot)=>slot is {Name:{} name,Module.Name:{} module}&&NativeShipyardServices.CosmeticSlot(name)&&NativeLaunchbay.CosmeticHull(module) is not null;
    }

    private static string Text(long value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
