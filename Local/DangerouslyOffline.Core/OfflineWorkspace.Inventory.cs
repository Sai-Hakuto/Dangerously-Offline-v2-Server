using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// The inventory editor and the journal import (docs/contracts/core-state/OfflineWorkspace.md, rules 28 to 36).
partial class OfflineWorkspace {
    private const int LargestStack = 1_000_000, MostStacks = 10_000, MostShips = 1_000, MostModules = 128;
    private const string JournalSource = "local-journal-partial";

    /// <summary>Applies one edit to the editable inventory. The caller has done the session, permission and version checks.</summary>
    private static void Mutate(DatabaseState state, AccountState account, InventoryEdit edit, JsonObject arguments) {
        switch (edit) {
            case InventoryEdit.Credits: AdjustCredits(account.Commander, arguments); break;
            case InventoryEdit.Cargo: SetStack(state, account, arguments, materials: false); break;
            case InventoryEdit.Materials: SetStack(state, account, arguments, materials: true); break;
            case InventoryEdit.Modules: TuneModule(account.Commander, arguments); break;
            default: throw new InvalidDataException("Unknown commander operation.");
        }
    }

    private static void AdjustCredits(CommanderState commander, JsonObject arguments) {
        // Overflow-checked: stored credits beyond the editable range must fail loudly, never wrap.
        var balance = checked(commander.Credits + IntegerArgument(arguments, "delta", -CreditCeiling, CreditCeiling));
        if (balance < 0 || balance > CreditCeiling) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Inventory.Text423"));
        commander.Credits = balance;
    }

    private static void SetStack(DatabaseState state, AccountState account, JsonObject arguments, bool materials) {
        var itemId = TextArgument(arguments, "itemId", 160);
        var quantity = (int)IntegerArgument(arguments, "quantity", 0, LargestStack);
        // Cargo has one category. For materials a present member counts as a choice even when it holds JSON null.
        var categoryChosen = materials && arguments.ContainsKey("category");
        var category = materials ? TextArgumentOr(arguments, "category", "materials") : "cargo";
        var owned = materials ? account.Commander.Materials : account.Commander.Cargo;
        static bool Material(CatalogEntry row) => row.Category is not ("cargo" or "module");

        if (materials && !categoryChosen) {
            // Without a category the id alone must decide which material is meant.
            var ownedWithId = owned.Count(stack => stack.Id == itemId);
            var ambiguous = ownedWithId > 1 || ownedWithId == 0 && state.Catalog.Count(row => row.Id == itemId && Material(row)) > 1;
            if (ambiguous) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Inventory.Text424"));
        }

        var current = owned.Find(stack => stack.Id == itemId && (!categoryChosen || stack.Category == category));
        CatalogEntry? definition;
        if (materials) definition = state.Catalog.Find(row => row.Id == itemId && Material(row) && (!categoryChosen || row.Category == category));
        else if (account.NativeSave is { } save) definition = NativeCommanderProjection.CargoDefinition(save.Snapshot, itemId);
        else definition = state.Catalog.Find(row => row.Id == itemId && row.Category == "cargo");

        if (current is not null) {
            if (quantity == 0) owned.Remove(current);
            else current.Quantity = quantity;
            return;
        }
        if (definition is null) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Inventory.Text425"));
        if (quantity > 0) owned.Add(new InventoryStack { Id = itemId, Name = definition.Name, Category = definition.Category, Quantity = quantity });
    }

    private static void TuneModule(CommanderState commander, JsonObject arguments) {
        var shipId = TextArgument(arguments, "shipId", 80);
        var ship = commander.Ships.Find(owned => owned.Id == shipId) ?? throw new InvalidDataException("Ship not owned.");
        var slot = TextArgument(arguments, "slot", 100);
        var module = ship.Modules.Find(fitted => fitted.Slot == slot) ?? throw new InvalidDataException("Module slot not found.");
        // Only the members that were sent change.
        if (arguments.ContainsKey("priority")) module.Priority = (int)IntegerArgument(arguments, "priority", 0, 4);
        if (arguments.ContainsKey("enabled")) module.Enabled = BooleanArgument(arguments, "enabled");
        if (arguments.ContainsKey("health")) {
            if (!Fraction(arguments["health"], out var health)) throw new InvalidDataException("Invalid module health.");
            module.Health = health;
        }
    }

    private static bool Fraction(JsonNode? node, out double fraction) {
        fraction = 0;
        if (node is not JsonValue scalar) return false;
        if (!scalar.TryGetValue(out fraction)) {
            if (scalar.TryGetValue<long>(out var whole)) fraction = whole;
            else if (scalar.TryGetValue<int>(out var small)) fraction = small;
            else return false;
        }
        return double.IsFinite(fraction) && fraction >= 0 && fraction <= 1;
    }

    /// <summary>
    /// Adds a commodity to the hold of a native commander (rule 28). The row must be exactly one cargo row of the item list; its symbol comes
    /// from the workspace's commodity reference document when one exists. The save is committed even when nothing is added; a save whose
    /// current vessel is not one of its vessels is refused untouched.
    /// </summary>
    internal void AddNativeCargo(DatabaseState state, AccountState account, NativeCommanderSave save, JsonObject arguments) {
        var itemId = TextArgument(arguments, "itemId", 160);
        var quantity = (uint)IntegerArgument(arguments, "quantity", 0, ushort.MaxValue);
        var rows = state.Catalog.FindAll(row => row.Id == itemId && row.Category == "cargo");
        if (rows.Count != 1) throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text389"));
        var symbol = rows[0].Name;
        if (new NativeReferenceLibrary(DirectoryPath).Read("/2.0/elite/resources/commodities") is { } reference) {
            string? listed = null;
            if (JsonNode.Parse(reference.Payload)?["commodities"] is JsonArray commodities)
                foreach (var commodity in commodities)
                    if (commodity is JsonObject && commodity["name"] is JsonValue name && name.TryGetValue<string>(out var text)
                        && string.Equals(text, itemId, StringComparison.OrdinalIgnoreCase)) { listed = text; break; }
            symbol = listed ?? throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text390"));
        }
        // No hold to put it in: the same refusal as a fleet command that names an unknown ship.
        var current = save.Snapshot.CurrentVesselId;
        if (!save.Snapshot.Vessels.Any(vessel => vessel.Id == current)) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Fleet.Text406"));
        var exported = save.ExportCurrent(account);
        if (quantity > 0) {
            var row = new NativeCargoSnapshot { Commodity = symbol, Owner = account.NativeUserId, Quantity = quantity, TotalValue = 0 };
            var vessels = exported.Snapshot.Vessels.Select(vessel => vessel.Id == current ? vessel with { Cargo = [.. vessel.Cargo, row] } : vessel).ToArray();
            exported = exported with { Snapshot = exported.Snapshot with { Vessels = vessels } };
        }
        CommitManagedNative(account, exported);
    }

    private static readonly JsonSerializerOptions ImportJson = new(JsonSerializerDefaults.Web) { TypeInfoResolver = CoreJsonContext.Default };

    /// <summary>Replaces the editable commander with one read from a journal summary (rules 34 to 36); the caller has run the administrator preamble.</summary>
    private JsonNode Import(DatabaseState state, AccountState account, JsonObject document) {
        if (account.NativeSave is not null) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Inventory.Text426"));
        // Identity, revision and origin are ours to set, whatever the document says.
        foreach (var owned in (ReadOnlySpan<string>)["source", "id", "revision", "version"]) document.Remove(owned);
        // ImportJson, not Wire.Json: members this version does not know are kept only when they come from a saved state, not from a request.
        var shape = (JsonTypeInfo<CommanderState>)ImportJson.GetTypeInfo(typeof(CommanderState));
        var imported = JsonSerializer.Deserialize(document, shape) ?? throw new InvalidDataException("Empty commander.");
        imported.Id = account.Commander.Id;
        imported.Revision = account.Commander.Revision + 1;
        imported.Source = JournalSource;
        RequireImportable(imported);

        var backup = store.Backup(account.Commander);
        account.Commander = imported;
        NativeProfileImport.KeepName(account);
        foreach (var stack in imported.Cargo.Concat(imported.Materials))
            if (!state.Catalog.Exists(row => row.Id == stack.Id && row.Category == stack.Category))
                state.Catalog.Add(new CatalogEntry(stack.Id, stack.Name, stack.Category));
        return new JsonObject {
            ["imported"] = true, ["backup"] = backup, ["commander"] = Json(account.Commander.Public()), ["gameIntegrationReady"] = false
        };
    }

    private static void RequireImportable(CommanderState commander) {
        if (string.IsNullOrWhiteSpace(commander.Name) || commander.Name.Length > LongestAccountName || commander.Credits < 0 || commander.Credits > CreditCeiling)
            throw new InvalidDataException("Invalid commander identity or balance.");
        if (commander.Cargo is null || commander.Materials is null || commander.Ships is null
            || commander.Cargo.Count > MostStacks || commander.Materials.Count > MostStacks || commander.Ships.Count > MostShips)
            throw new InvalidDataException("Invalid inventory size.");
        RequireStacks(commander.Cargo);
        RequireStacks(commander.Materials);
        foreach (var ship in commander.Ships) RequireShip(ship);
        var ids = new HashSet<string?>();
        if (!commander.Ships.TrueForAll(ship => ids.Add(ship.Id)) || commander.Ships.Count(ship => ship.Active) > 1)
            throw new InvalidDataException("Invalid active ship selection.");
    }

    private static void RequireStacks(List<InventoryStack> stacks) {
        const string invalid = "Invalid inventory stack.";
        if (stacks.Contains(null!)) throw new InvalidDataException(invalid);
        var seen = new HashSet<(string? Category, string? Id)>();
        if (!stacks.TrueForAll(stack => seen.Add((stack.Category, stack.Id)))) throw new InvalidDataException("Duplicate inventory stacks.");
        foreach (var stack in stacks)
            if (!ValidItemId(stack.Id) || string.IsNullOrWhiteSpace(stack.Name) || stack.Name.Length > 200
                || stack.Quantity < 0 || stack.Quantity > LargestStack || string.IsNullOrWhiteSpace(stack.Category) || stack.Category.Length > 40)
                throw new InvalidDataException(invalid);
    }

    private static void RequireShip(ShipState? ship) {
        var slots = new HashSet<string?>();
        if (ship is null || !ValidItemId(ship.Id) || !ValidItemId(ship.ShipType) || ship.Name is null || ship.Name.Length > 200
            || ship.Ident is null || ship.Ident.Length > 64 || ship.Modules is null || ship.Modules.Count > MostModules
            || ship.Modules.Contains(null!) || !ship.Modules.TrueForAll(module => slots.Add(module.Slot)))
            throw new InvalidDataException("Invalid ship.");
        foreach (var module in ship.Modules)
            if (!ValidItemId(module.ItemId) || !ValidItemId(module.Slot) || module.Priority < 0 || module.Priority > 4
                || !double.IsFinite(module.Health) || module.Health < 0 || module.Health > 1 || module.Value < 0)
                throw new InvalidDataException("Invalid module.");
    }
}
