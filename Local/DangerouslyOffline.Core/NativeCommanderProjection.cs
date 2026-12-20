using System.Globalization;

namespace DangerouslyOffline.Core;

// The editable inventory of an account is a view of its native save. This class makes the view and writes an
// edited view back. Only credits, cargo quantities and a module's switch, priority and health can travel back;
// an edit the save cannot hold is refused, never approximated.
public static class NativeCommanderProjection
{
    private const long MostCredits = 9_000_000_000_000;
    private const int MostNameLength = 64, MostPriority = 4, MostCargoUnits = 65_535;
    private const uint FullHealth = 1_000_000;
    private const string InventorySource = "private-native-save", CargoCategory = "cargo", FixedPrefix = "fixed:";

    private static ArgumentException Refuse(string what) => new("Native inventory: " + what + ".");

    private static string Digits(uint value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Owner(NativeSavegameSnapshot snapshot, uint accountNativeId)
    {
        if (accountNativeId == 0 || snapshot.CommanderNativeId != accountNativeId) throw Refuse("the save belongs to another account");
    }

    private static void Balance(long credits)
    {
        if (credits is < 0 or > MostCredits) throw Refuse("credits are outside 0 to 9 000 000 000 000");
    }

    public static CommanderState CreateInventory(NativeSavegameSnapshot snapshot, NativeSavegameCatalogue catalogue, uint accountNativeId,
        string commanderId, string commanderName, long revision)
    {
        NativeSavegameDocument.Serialize(snapshot, catalogue);
        Owner(snapshot, accountNativeId);
        Balance(snapshot.Credits);
        if (string.IsNullOrWhiteSpace(commanderName) || commanderName.Length > MostNameLength || commanderName.Any(char.IsControl))
            throw Refuse("the commander name is not usable");

        var view = new CommanderState { Id = commanderId, Name = commanderName, Revision = revision, Credits = snapshot.Credits, Source = InventorySource };
        foreach (var vessel in snapshot.Vessels)
        {
            var ship = new ShipState { Id = Digits(vessel.Id), ShipType = vessel.Name, Name = vessel.Name, Active = vessel.Id == snapshot.CurrentVesselId };
            foreach (var (slotName, module) in Fitted(vessel)) ship.Modules.Add(Shown(slotName, module));
            view.Ships.Add(ship);
            if (!ship.Active) continue;
            for (var row = 0; row < vessel.Cargo.Count; row++)
                view.Cargo.Add(new InventoryStack { Id = CargoKey(row), Name = vessel.Cargo[row].Commodity, Quantity = (int)vessel.Cargo[row].Quantity, Category = CargoCategory });
        }
        return view;
    }

    // The filled slots of a vessel under their inventory names: ordinary slots first, then the fixed ones.
    private static IEnumerable<(string Slot, NativeModuleSnapshot Module)> Fitted(NativeShipSnapshot vessel)
    {
        foreach (var slot in vessel.Modules)
            if (slot.Module is not null) yield return (slot.Name, slot.Module);
        foreach (var slot in vessel.FixedModules)
            if (slot.Module is not null) yield return (FixedPrefix + slot.Name, slot.Module);
    }

    private static ModuleState Shown(string slotName, NativeModuleSnapshot module)
    {
        if (module.Value > long.MaxValue || module.Priority > MostPriority || module.HealthMillion > FullHealth)
            throw Refuse("a module has a value, priority or health the inventory cannot show");
        return new ModuleState
        {
            Slot = slotName, ItemId = module.Name, Priority = (int)module.Priority, Enabled = module.On,
            Health = module.HealthMillion / 1_000_000d, Value = (long)module.Value
        };
    }

    public static NativeSavegameSnapshot ApplyInventory(NativeSavegameSnapshot baseline, NativeSavegameCatalogue catalogue, uint accountNativeId,
        CommanderState inventory, bool materialsHandled = false)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(inventory);
        Owner(baseline, accountNativeId);
        if (baseline.Vessels is not { } vessels || inventory.Ships is not { } ships || inventory.Cargo is not { } cargo)
            throw Refuse("ships and cargo must be present");
        if (!materialsHandled && inventory.Materials is not { Count: 0 }) throw Refuse("materials are not part of this save");
        Balance(inventory.Credits);

        // Ship membership is fixed: the same vessels under the same ids, the same one active.
        if (ships.Count != vessels.Count) throw Refuse("ships cannot be added or removed");
        var edited = new Dictionary<string, ShipState>(StringComparer.Ordinal);
        foreach (var ship in ships)
            if (ship?.Id is null || !edited.TryAdd(ship.Id, ship)) throw Refuse("ship identities must be present and distinct");
        if (ships.Count(ship => ship.Active) != 1 || !edited.TryGetValue(Digits(baseline.CurrentVesselId), out var flown) || !flown.Active)
            throw Refuse("the active ship must stay the current vessel");

        var result = new NativeShipSnapshot[vessels.Count];
        for (var position = 0; position < result.Length; position++)
        {
            var vessel = vessels[position] ?? throw Refuse("a vessel of the save is missing");
            if (!edited.TryGetValue(Digits(vessel.Id), out var ship)) throw Refuse("a ship of the save is not in the inventory");
            if (!string.Equals(ship.ShipType, vessel.Name, StringComparison.Ordinal)) throw Refuse("a ship cannot change its hull");
            var changed = Refit(vessel, ship);
            result[position] = vessel.Id == baseline.CurrentVesselId ? changed with { Cargo = Hold(vessel.Cargo, cargo) } : changed;
        }

        var applied = baseline with { Credits = inventory.Credits, Vessels = result };
        NativeSavegameDocument.Serialize(applied, catalogue);
        return applied;
    }

    private static NativeShipSnapshot Refit(NativeShipSnapshot vessel, ShipState ship)
    {
        if (vessel.Modules is null || vessel.FixedModules is null || ship.Modules is null) throw Refuse("module lists must be present");
        var wanted = new Dictionary<string, ModuleState>(StringComparer.Ordinal);
        foreach (var entry in ship.Modules)
            if (entry?.Slot is null || !wanted.TryAdd(entry.Slot, entry)) throw Refuse("every fitted slot is listed once");

        var matched = 0;
        NativeSlotSnapshot[] Row(IReadOnlyList<NativeSlotSnapshot> slots, string prefix)
        {
            var row = new NativeSlotSnapshot[slots.Count];
            for (var position = 0; position < row.Length; position++)
            {
                var slot = slots[position];
                if (slot?.Module is not { } module) { row[position] = slot!; continue; }
                if (!wanted.TryGetValue(prefix + slot.Name, out var entry)) throw Refuse("a fitted module is not in the inventory");
                if (!string.Equals(entry.ItemId, module.Name, StringComparison.Ordinal)) throw Refuse("a module cannot be exchanged here");
                if (entry.Priority is < 0 or > MostPriority) throw Refuse("module priority is outside 0 to 4");
                if (!double.IsFinite(entry.Health) || entry.Health < 0d || entry.Health > 1d) throw Refuse("module health is outside 0 to 1");
                var health = (uint)Math.Round(entry.Health * 1_000_000d, MidpointRounding.AwayFromZero);
                row[position] = slot with { Module = module with { On = entry.Enabled, Priority = (uint)entry.Priority, HealthMillion = health } };
                matched++;
            }
            return row;
        }

        var ordinary = Row(vessel.Modules, string.Empty);
        var fixedRow = Row(vessel.FixedModules, FixedPrefix);
        if (matched != wanted.Count) throw Refuse("the inventory lists a module the ship does not carry");
        return vessel with { Modules = ordinary, FixedModules = fixedRow };
    }

    // Cargo rows are matched by their position key. A row the inventory no longer has, or holds at 0, leaves the save.
    private static NativeCargoSnapshot[] Hold(IReadOnlyList<NativeCargoSnapshot>? rows, List<InventoryStack> cargo)
    {
        if (rows is null) throw Refuse("the cargo of the current vessel is missing");
        var edited = new Dictionary<string, InventoryStack>(StringComparer.Ordinal);
        foreach (var entry in cargo)
            if (entry?.Id is null || !edited.TryAdd(entry.Id, entry)) throw Refuse("every cargo row is listed once");

        var kept = new List<NativeCargoSnapshot>(rows.Count);
        var matched = 0;
        for (var position = 0; position < rows.Count; position++)
        {
            if (!edited.TryGetValue(CargoKey(position), out var entry)) continue;
            matched++;
            var row = rows[position] ?? throw Refuse("a cargo row of the save is missing");
            if (!string.Equals(entry.Name, row.Commodity, StringComparison.Ordinal) || !string.Equals(entry.Category, CargoCategory, StringComparison.Ordinal))
                throw Refuse("a cargo row cannot change its commodity");
            if (entry.Quantity is < 0 or > MostCargoUnits) throw Refuse("a cargo quantity is outside 0 to 65 535");
            if (entry.Quantity == 0) continue;
            var quantity = (uint)entry.Quantity;
            if (quantity == row.Quantity) { kept.Add(row); continue; }
            // Whole-number unit value; the remainder of the old total is given up on purpose.
            long total;
            try { total = row.Quantity == 0 ? 0 : checked(row.TotalValue / row.Quantity * quantity); }
            catch (OverflowException) { throw Refuse("a cargo value is out of range"); }
            kept.Add(row with { Quantity = quantity, TotalValue = total });
        }
        if (matched != edited.Count) throw Refuse("the inventory lists a cargo row the ship does not carry");
        return [.. kept];
    }

    internal static string CargoKey(int index) => "native-cargo-" + index.ToString(CultureInfo.InvariantCulture);

    internal static CatalogEntry? CargoDefinition(NativeSavegameSnapshot snapshot, string rowId)
    {
        if (rowId is null || snapshot?.Vessels is null) return null;
        foreach (var vessel in snapshot.Vessels)
        {
            if (vessel is null || vessel.Id != snapshot.CurrentVesselId || vessel.Cargo is null) continue;
            for (var row = 0; row < vessel.Cargo.Count; row++)
                if (string.Equals(CargoKey(row), rowId, StringComparison.Ordinal) && vessel.Cargo[row] is { } found)
                    return new CatalogEntry(rowId, found.Commodity, CargoCategory);
            return null;
        }
        return null;
    }
}
