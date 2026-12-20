using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Client;

// Replays the documented events of a local journal folder into a partial, credential-free picture of the newest
// commander. Only the members named in this file ever reach the result; nothing is copied wholesale and nothing
// in the folder is changed.
public sealed class JournalSnapshotReader {
    private static readonly string[] Sidecars =
        ["Cargo.json", "ShipLocker.json", "Backpack.json", "ModulesInfo.json", "Outfitting.json", "Shipyard.json"];
    private static readonly string[] ShopCatalogues = ["Outfitting.json", "Shipyard.json"];
    private static readonly string[] NotOwnedShipWords = ["buggy", "fighter", "srv", "suit", "taxi"];
    private static readonly string[] ShipMaterialGroups = ["Raw", "Manufactured", "Encoded"];
    private static readonly string[] FootMaterialGroups = ["Items", "Components", "Consumables", "Data"];
    private static readonly string[] StoredShipLists = ["ShipsHere", "ShipsRemote"];
    private static readonly string[] EngineeringMembers =
        ["Engineer", "EngineerID", "BlueprintID", "BlueprintName", "Level", "Quality", "ExperimentalEffect", "ExperimentalEffect_Localised"];
    private static readonly string[] ModifierMembers = ["Label", "Value", "ValueStr", "OriginalValue", "LessIsGood"];

    public static string DefaultDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games", "Frontier Developments", "Elite Dangerous");

    public async Task<CommanderSnapshot> ReadAsync(
        string journalDirectory, CancellationToken cancellationToken = default) {
        var cancel = cancellationToken;
        var folder = LocalPaths.Directory(journalDirectory);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(AppText.Get("JournalSnapshotReader.Text024"));

        List<SourceFile> filesRead = [];
        List<string> notes = [];
        List<Line> lines = [];
        var owner = "";

        var journals = Directory.GetFiles(folder, "Journal.*.log")
            .Where(path => !Path.GetFileName(path).Equals("Journal.log", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        foreach (var journal in journals) {
            cancel.ThrowIfCancellationRequested();
            var label = Path.GetFileName(journal);
            await using (var content = GameInstallationInspector.OpenRead(journal))
            using (var text = new StreamReader(content)) {
                for (var number = 1; await text.ReadLineAsync(cancel).ConfigureAwait(false) is { } raw; number++) {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    if (ParseOrNull(raw) is not { } data) {
                        notes.Add(AppText.Format("JournalSnapshotReader.Text026", label, number));
                        continue;
                    }
                    if (Stamp(data) is not { } at) {
                        notes.Add(AppText.Format("JournalSnapshotReader.Text025", label, number));
                        continue;
                    }
                    var kind = Text(data, "event");
                    // The event that names a commander already belongs to that commander.
                    var named = kind switch {
                        "Commander" or "NewCommander" => Text(data, "Name"),
                        "LoadGame" => Text(data, "Commander"),
                        _ => null
                    };
                    if (named is not null) owner = named;
                    lines.Add(new Line(at, lines.Count, owner, kind, data));
                }
            }
            filesRead.Add(Seen(await GameInstallationInspector.InspectFileAsync(journal, cancel).ConfigureAwait(false)));
        }

        lines.Sort(Line.InTimeThenReadOrder);
        var login = lines.FindLast(line => line.Kind == "LoadGame" && !string.IsNullOrWhiteSpace(line.Owner))
            ?? throw new InvalidDataException(AppText.Get("JournalSnapshotReader.Text027"));
        var commander = login.Owner;
        var replay = lines.Where(line => string.Equals(line.Owner, commander, StringComparison.Ordinal)).ToList();

        var nextOrder = lines.Count;
        foreach (var sidecar in Sidecars.Where(name => File.Exists(Path.Combine(folder, name)))) {
            var path = Path.Combine(folder, sidecar);
            if (await ParseFileOrNullAsync(path, cancel).ConfigureAwait(false) is not { } data) {
                notes.Add(AppText.Format("JournalSnapshotReader.Text031", sidecar));
                continue;
            }
            filesRead.Add(Seen(await GameInstallationInspector.InspectFileAsync(path, cancel).ConfigureAwait(false)));
            if (Stamp(data) is not { } at) notes.Add(AppText.Format("JournalSnapshotReader.Text028", sidecar));
            else if (at < login.At) notes.Add(AppText.Format("JournalSnapshotReader.Text029", sidecar));
            else if (ShopCatalogues.Contains(sidecar)) notes.Add(AppText.Format("JournalSnapshotReader.Text030", sidecar));
            else replay.Add(new Line(at, nextOrder++, commander, Text(data, "event"), data));
        }
        replay.Sort(Line.InTimeThenReadOrder);

        var state = new Replay();
        foreach (var line in replay) {
            cancel.ThrowIfCancellationRequested();
            state.Apply(line);
        }
        notes.AddRange(state.Notes);
        notes.Add(AppText.Get("JournalSnapshotReader.Text032")); // the standing disclaimer closes every list

        var header = lines.FindLast(line => line.Kind == "Fileheader");
        var source = new SnapshotSource("elite-journal", DateTimeOffset.UtcNow, replay[^1].At,
            header is null ? null : Text(header.Data, "gameversion"), filesRead, notes.Distinct().ToList());
        return new CommanderSnapshot(commander, state.Balance, state.CargoRows(), state.MaterialRows(), state.ShipRows(), source);
    }

    // The text of a string member, or null when there is no such string.
    internal static string? Text(JsonElement data, string property) {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var member)) return null;
        return member.ValueKind == JsonValueKind.String ? member.GetString() : null;
    }

    private static SourceFile Seen(FileEvidence file) => new(file.Name, file.Sha256, file.Length);

    private static JsonElement? ParseOrNull(string json) {
        try {
            using var parsed = JsonDocument.Parse(json);
            return parsed.RootElement.Clone();
        } catch (JsonException) {
            return null;
        }
    }

    private static async Task<JsonElement?> ParseFileOrNullAsync(string path, CancellationToken cancel) {
        await using var content = GameInstallationInspector.OpenRead(path);
        try {
            using var parsed = await JsonDocument.ParseAsync(content, default, cancel).ConfigureAwait(false);
            return parsed.RootElement.Clone();
        } catch (JsonException) {
            return null;
        }
    }

    // An object with a parsable "timestamp"; text without a zone counts as UTC.
    private static DateTimeOffset? Stamp(JsonElement data)
        => DateTimeOffset.TryParse(Text(data, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private sealed record Line(DateTimeOffset At, int Order, string Owner, string? Kind, JsonElement Data) {
        public static readonly Comparison<Line> InTimeThenReadOrder = (left, right) => {
            var byTime = left.At.CompareTo(right.At);
            return byTime != 0 ? byTime : left.Order.CompareTo(right.Order);
        };
    }

    private sealed class Module {
        public required string Slot;
        public required string Item;
        public int Priority;
        public bool Enabled = true;
        public double Health = 1;
        public long Value;
        public JsonObject? Engineering;
    }

    private sealed class Ship {
        public string Type = "";
        public string Name = "";
        public string Ident = "";
        public readonly Dictionary<string, Module> Modules = new(StringComparer.OrdinalIgnoreCase);
    }

    // Everything one replay remembers between events.
    private sealed class Replay {
        private readonly Dictionary<string, InventoryItem> hold = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MaterialItem> stock = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Ship> fleet = new(StringComparer.Ordinal);
        private string flying = "";
        private bool balanceKnown;
        private DateTimeOffset? cargoListedAt;
        private DateTimeOffset? loadoutAt;

        public long Balance { get; private set; }
        public List<string> Notes { get; } = [];

        public void Apply(Line line) {
            var data = line.Data;
            var kind = line.Kind;
            if (kind == "LoadGame") {
                // A login states the balance; it never moves it.
                if (data.TryGetProperty("Credits", out _)) {
                    Balance = Whole(data, "Credits");
                    balanceKnown = true;
                }
                Board(data, "ShipID", "Ship");
                return;
            }
            switch (kind) {
                case "NewCommander": StartOver(); break;
                case "Loadout": Refit(data, line.At); break;
                case "StoredShips": KeepOnlyStored(data); break;
                case "ShipyardNew": Board(data, "NewShipID", "ShipType"); break;
                case "ShipyardSwap": Board(data, "ShipID", "ShipType"); break;
                case "ShipyardSell": fleet.Remove(Identifier(data, "SellShipID")); break;
                case "ShipyardBuy" when Identifier(data, "SellShipID") is { Length: > 0 } traded: fleet.Remove(traded); break;
                case "SellShipOnRebuy": fleet.Remove(Identifier(data, "SellShipId")); break;
                case "SetUserShipName": Rename(data); break;
                case "ModuleInfo": Reprioritise(data, line.At); break;
                case "ModuleBuy": FitBought(data, "BuyItem"); break;
                case "ModuleRetrieve": FitBought(data, "RetrievedItem"); break;
                case "ModuleSell" or "ModuleStore": Unfit(data); break;
                case "ModuleSwap": Exchange(data); break;
                case "MassModuleStore": UnfitMany(data); break;
                case "Cargo": ListCargo(data, line.At); break;
                case "CollectCargo" when AfterCargoListing(line): MoveCargo(Text(data, "Type"), Whole(data, "Count", 1), Text(data, "Type_Localised")); break;
                case "MarketBuy" when AfterCargoListing(line): MoveCargo(Text(data, "Type"), Whole(data, "Count"), Text(data, "Type_Localised")); break;
                case "EjectCargo" or "MarketSell" when AfterCargoListing(line): MoveCargo(Text(data, "Type"), -Whole(data, "Count"), null); break;
                case "Materials": ReplaceGroups(data, ShipMaterialGroups, ""); break;
                case "ShipLocker" or "Backpack": ReplaceGroups(data, FootMaterialGroups, kind + "."); break;
                case "MaterialCollected": MoveMaterial(Text(data, "Category") ?? "Unknown", Text(data, "Name"), Whole(data, "Count"), Text(data, "Name_Localised")); break;
                case "MaterialDiscarded": MoveMaterial(Text(data, "Category") ?? "Unknown", Text(data, "Name"), -Whole(data, "Count"), null); break;
                case "MaterialTrade": Trade(data); break;
                case "EngineerCraft": Consume(data, "Ingredients"); Reengineer(data); break;
                case "Synthesis": Consume(data, "Materials"); break;
            }
            if (balanceKnown) Settle(kind, data);
        }

        public List<InventoryItem> CargoRows() => hold.Values.OrderBy(item => item.Id, StringComparer.Ordinal).ToList();

        public List<MaterialItem> MaterialRows()
            => stock.Values.OrderBy(item => item.Category, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal).ToList();

        public List<ShipSnapshot> ShipRows()
            => fleet.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new ShipSnapshot(entry.Key, entry.Value.Type, entry.Value.Name, entry.Value.Ident, entry.Key == flying,
                    entry.Value.Modules.Values.OrderBy(module => module.Slot, StringComparer.Ordinal)
                        .Select(module => new ModuleSnapshot(module.Slot, module.Item, module.Priority, module.Enabled, module.Health, module.Value, module.Engineering))
                        .ToList()))
                .ToList();

        // ---- member readers ----

        private static string Symbol(JsonElement data, string member) => Symbol(Text(data, member));

        private static string Symbol(string? raw) {
            var symbol = (raw ?? "").Trim().TrimStart('$').TrimEnd(';');
            if (symbol.EndsWith("_name", StringComparison.OrdinalIgnoreCase)) symbol = symbol[..^"_name".Length];
            return symbol.ToLowerInvariant();
        }

        private static long Whole(JsonElement data, string member, long fallback = 0)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(member, out var found) && found.TryGetInt64Safe(out var number)
                ? number
                : fallback;

        private static string Identifier(JsonElement data, string member) {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(member, out var found)) return "";
            return found.ValueKind switch {
                JsonValueKind.Number => found.GetRawText(),
                JsonValueKind.String => found.GetString() ?? "",
                _ => ""
            };
        }

        private static bool Switch(JsonElement data, string member, bool fallback) {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(member, out var found)) return fallback;
            return found.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback };
        }

        private static double Fraction(JsonElement data, string member, double fallback)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(member, out var found) && found.ValueKind == JsonValueKind.Number
               && found.TryGetDouble(out var number) && double.IsFinite(number)
                ? number
                : fallback;

        private static IEnumerable<JsonElement> Each(JsonElement data, string member)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(member, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                : [];

        // ---- ships and modules ----

        private void StartOver() {
            hold.Clear();
            stock.Clear();
            fleet.Clear();
            flying = "";
            Balance = 0;
            balanceKnown = false;
        }

        private Ship? Find(JsonElement data, string idMember, string typeMember) => Find(data, idMember, typeMember, out _);

        // Suits, vehicles, fighters and taxis are never owned ships.
        private Ship? Find(JsonElement data, string idMember, string typeMember, out string id) {
            id = Identifier(data, idMember);
            var type = Symbol(data, typeMember);
            if (id.Length == 0 || type.Length == 0 || type == "unknown" || Switch(data, "Taxi", false)) return null;
            foreach (var word in NotOwnedShipWords)
                if (type.Contains(word, StringComparison.OrdinalIgnoreCase)) return null;
            if (!fleet.TryGetValue(id, out var vessel)) fleet[id] = vessel = new Ship();
            vessel.Type = type;
            if (Text(data, "ShipName") is { } givenName) vessel.Name = givenName;
            if (Text(data, "ShipIdent") is { } givenIdent) vessel.Ident = givenIdent;
            return vessel;
        }

        private Ship? Board(JsonElement data, string idMember, string typeMember) {
            var vessel = Find(data, idMember, typeMember, out var id);
            if (vessel is not null) flying = id;
            return vessel;
        }

        private void Rename(JsonElement data) {
            if (Find(data, "ShipID", "Ship") is not { } vessel) return;
            vessel.Name = Text(data, "UserShipName") ?? vessel.Name;
            vessel.Ident = Text(data, "UserShipId") ?? vessel.Ident;
        }

        private static void Fit(Ship vessel, Module module) {
            if (module.Slot.Length == 0 || module.Item.Length == 0 || module.Item == "null") return;
            vessel.Modules[module.Slot] = module;
        }

        private void FitBought(JsonElement data, string itemMember) {
            if (Find(data, "ShipID", "Ship") is { } vessel)
                Fit(vessel, new Module { Slot = Text(data, "Slot") ?? "", Item = Symbol(data, itemMember), Value = Whole(data, "BuyPrice") });
        }

        private void Unfit(JsonElement data) {
            if (Find(data, "ShipID", "Ship") is not { } vessel) return;
            var emptied = Text(data, "Slot") ?? "";
            vessel.Modules.Remove(emptied);
            if (!string.IsNullOrEmpty(Text(data, "ReplacementItem")))
                Fit(vessel, new Module { Slot = emptied, Item = Symbol(data, "ReplacementItem"), Value = Whole(data, "BuyPrice") });
        }

        private void UnfitMany(JsonElement data) {
            if (Find(data, "ShipID", "Ship") is not { } vessel) return;
            foreach (var stored in Each(data, "Items")) vessel.Modules.Remove(Text(stored, "Slot") ?? "");
        }

        private void Refit(JsonElement data, DateTimeOffset at) {
            if (Board(data, "ShipID", "Ship") is not { } vessel) return;
            vessel.Modules.Clear();
            foreach (var fitted in Each(data, "Modules")) {
                Fit(vessel, new Module {
                    Slot = Text(fitted, "Slot") ?? "",
                    Item = Symbol(fitted, "Item"),
                    Priority = unchecked((int)Whole(fitted, "Priority")),
                    Enabled = Switch(fitted, "On", true),
                    Health = Fraction(fitted, "Health", 1),
                    Value = Whole(fitted, "Value"),
                    Engineering = fitted.ValueKind == JsonValueKind.Object && fitted.TryGetProperty("Engineering", out var work) ? Engineering(work) : null
                });
            }
            loadoutAt = at;
        }

        private void KeepOnlyStored(JsonElement data) {
            HashSet<string> keep = new(StringComparer.Ordinal);
            if (flying.Length > 0) keep.Add(flying);
            foreach (var parked in StoredShipLists.SelectMany(list => Each(data, list))) {
                if (Find(parked, "ShipID", "ShipType", out var id) is not { } vessel) continue;
                keep.Add(id);
                vessel.Name = Text(parked, "Name") ?? vessel.Name;
            }
            foreach (var gone in fleet.Keys.Where(id => !keep.Contains(id)).ToArray()) fleet.Remove(gone);
        }

        private void Reprioritise(JsonElement data, DateTimeOffset at) {
            if (at < loadoutAt || flying.Length == 0 || !fleet.TryGetValue(flying, out var vessel)) return;
            foreach (var listed in Each(data, "Modules")) {
                if (Text(listed, "Slot") is { } slot && vessel.Modules.TryGetValue(slot, out var module) && module.Item == Symbol(listed, "Item"))
                    module.Priority = unchecked((int)Whole(listed, "Priority", module.Priority));
            }
        }

        private void Exchange(JsonElement data) {
            if (Find(data, "ShipID", "Ship") is not { } vessel) return;
            var from = Text(data, "FromSlot") ?? "";
            var to = Text(data, "ToSlot") ?? "";
            vessel.Modules.Remove(from, out var leaving);
            vessel.Modules.Remove(to, out var arriving);
            if (leaving is not null) { leaving.Slot = to; Fit(vessel, leaving); }
            if (arriving is not null) { arriving.Slot = from; Fit(vessel, arriving); }
        }

        private void Reengineer(JsonElement data) {
            if (flying.Length == 0 || !fleet.TryGetValue(flying, out var vessel)) return;
            if (Text(data, "Slot") is not { } slot || !vessel.Modules.TryGetValue(slot, out var module) || module.Item != Symbol(data, "Module")) return;
            var work = module.Engineering ??= new JsonObject();
            if (Engineering(data) is { } crafted) {
                foreach (var (name, value) in crafted.ToArray()) {
                    crafted.Remove(name);
                    work[name] = value;
                }
            }
            if (Text(data, "ApplyExperimentalEffect") is { } effect) work["ExperimentalEffect"] = effect;
        }

        // Whitelist copy: only the listed scalar members, and of each modifier only its listed scalar members.
        private static JsonObject? Engineering(JsonElement work) {
            if (work.ValueKind != JsonValueKind.Object) return null;
            var kept = new JsonObject();
            CopyScalars(work, EngineeringMembers, kept);
            if (work.TryGetProperty("Modifiers", out var tweaks) && tweaks.ValueKind == JsonValueKind.Array) {
                var list = new JsonArray();
                foreach (var tweak in tweaks.EnumerateArray().Where(element => element.ValueKind == JsonValueKind.Object)) {
                    var entry = new JsonObject();
                    CopyScalars(tweak, ModifierMembers, entry);
                    list.Add((JsonNode)entry);
                }
                kept["Modifiers"] = list;
            }
            return kept.Count == 0 ? null : kept;
        }

        private static void CopyScalars(JsonElement from, string[] members, JsonObject to) {
            foreach (var member in members) {
                if (!from.TryGetProperty(member, out var value)) continue;
                if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    to[member] = JsonNode.Parse(value.GetRawText());
            }
        }

        // ---- cargo and materials ----

        private bool AfterCargoListing(Line line) => cargoListedAt is not { } listed || line.At > listed;

        // A cargo inventory replaces the whole hold, whichever vessel it was written for.
        private void ListCargo(JsonElement data, DateTimeOffset at) {
            if (!data.TryGetProperty("Inventory", out var inventory) || inventory.ValueKind != JsonValueKind.Array) return;
            hold.Clear();
            foreach (var row in inventory.EnumerateArray()) MoveCargo(Text(row, "Name"), Whole(row, "Count"), Text(row, "Name_Localised"));
            cargoListedAt = at;
        }

        private void MoveCargo(string? rawName, long amount, string? display) {
            var id = Symbol(rawName);
            if (id.Length == 0) return;
            hold.TryGetValue(id, out var held);
            var quantity = Math.Max(0, (held?.Quantity ?? 0) + amount);
            if (quantity == 0) hold.Remove(id);
            else hold[id] = new InventoryItem(id, display ?? held?.Name ?? rawName!, quantity);
        }

        private void MoveMaterial(string category, string? rawName, long amount, string? display) {
            var id = Symbol(rawName);
            if (id.Length == 0) return;
            var place = $"{category}:{id}";
            stock.TryGetValue(place, out var held);
            var quantity = Math.Max(0, (held?.Quantity ?? 0) + amount);
            if (quantity == 0) stock.Remove(place);
            else stock[place] = new MaterialItem(id, display ?? held?.Name ?? rawName!, quantity, category);
        }

        // Each listed array that is present replaces its whole category; absent ones are left alone.
        private void ReplaceGroups(JsonElement data, string[] groups, string categoryPrefix) {
            foreach (var group in groups) {
                if (!data.TryGetProperty(group, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                var category = categoryPrefix + group;
                foreach (var stale in stock.Where(entry => entry.Value.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Key).ToArray())
                    stock.Remove(stale);
                foreach (var row in list.EnumerateArray()) MoveMaterial(category, Text(row, "Name"), Whole(row, "Count"), Text(row, "Name_Localised"));
            }
        }

        private void Trade(JsonElement data) {
            if (data.TryGetProperty("Paid", out var paid) && paid.ValueKind == JsonValueKind.Object)
                MoveMaterial(Text(paid, "Category") ?? "Unknown", Text(paid, "Material"), -Whole(paid, "Quantity"), null);
            if (data.TryGetProperty("Received", out var received) && received.ValueKind == JsonValueKind.Object)
                MoveMaterial(Text(received, "Category") ?? "Unknown", Text(received, "Material"), Whole(received, "Quantity"), Text(received, "Material_Localised"));
        }

        // Recipes name a material without its category; on-foot categories (the dotted ones) are never touched.
        private void Consume(JsonElement data, string member) {
            foreach (var ingredient in Each(data, member)) {
                var id = Symbol(ingredient, "Name");
                var held = stock.Values.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && !item.Category.Contains('.'));
                if (held is not null) MoveMaterial(held.Category, held.Id, -Whole(ingredient, "Count"), null);
            }
        }

        // ---- credits ----

        private void Settle(string? kind, JsonElement data) {
            long Amount(string member) => Whole(data, member);
            switch (kind) {
                case "MarketBuy" or "BuyDrones": Move(-1, Amount("TotalCost")); break;
                case "MarketSell" or "SellDrones": Move(+1, Amount("TotalSale")); break;
                case "ModuleBuy": Move(-1, Amount("BuyPrice"), +1, Amount("SellPrice")); break;
                case "ModuleSell" or "ModuleSellRemote": Move(+1, Amount("SellPrice")); break;
                case "ShipyardBuy": Move(-1, Amount("ShipPrice"), +1, Amount("SellPrice")); break;
                case "ShipyardSell" or "SellShipOnRebuy": Move(+1, Amount("ShipPrice")); break;
                case "BuySuit" or "BuyWeapon" or "BuyMicroResources": Move(-1, Amount("Price")); break;
                case "SellSuit" or "SellWeapon" or "SellMicroResources": Move(+1, Amount("Price")); break;
                case "MissionCompleted": Move(+1, Amount("Reward"), -1, Amount("Donated")); break;
                case "RedeemVoucher": Move(+1, Amount("Amount")); break;
                case "PayFines" or "PayBounties" or "PayLegacyFines": Move(-1, Amount("Amount")); break;
                case "SellExplorationData" or "MultiSellExplorationData": Move(+1, Amount("TotalEarnings")); break;
                case "Resurrect" or "Repair" or "RepairAll" or "RefuelAll" or "RefuelPartial" or "BuyAmmo" or "BuyTradeData"
                    or "BuyExplorationData" or "FetchRemoteModule" or "ModuleStore" or "ModuleRetrieve" or "MassModuleStore"
                    or "ShipyardTransfer" or "RestockVehicle" or "BookTaxi" or "BookDropship":
                    Move(-1, Amount("Cost")); break;
                case "CancelTaxi" or "CancelDropship": Move(+1, Amount("Refund")); break;
            }
        }

        // A change that does not fit the balance is dropped as a whole and reported.
        private void Move(int firstSign, long first, int secondSign = 0, long second = 0) {
            var result = (Int128)Balance + firstSign * (Int128)first;
            var fits = result >= long.MinValue && result <= long.MaxValue;
            result += secondSign * (Int128)second;
            if (fits && result >= long.MinValue && result <= long.MaxValue) Balance = (long)result;
            else Notes.Add(AppText.Get("JournalSnapshotReader.Text033"));
        }
    }
}

internal static class JournalNumbers {
    // True only for a JSON number that is a whole signed 64-bit value.
    public static bool TryGetInt64Safe(this JsonElement element, out long value) {
        if (element.ValueKind is JsonValueKind.Number && element.TryGetInt64(out var whole)) {
            value = whole;
            return true;
        }
        value = default;
        return false;
    }
}
