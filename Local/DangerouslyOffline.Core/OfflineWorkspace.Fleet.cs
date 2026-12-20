using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// The local owner's session and the fleet editor (docs/contracts/core-state/OfflineWorkspace.md, rules 19 and 39 to 43).
partial class OfflineWorkspace {
    private const string LocalOwnerEmail = "local-owner@offline.invalid";
    private const ulong SystemAddressBits = 0x007F_FFFF_FFFF_FFFFUL;
    private const long HighestShipId = uint.MaxValue - 1L;

    /// <summary>
    /// A session for the machine's own administrator account, created on first use with a password nobody learns. The caller is
    /// trusted already (the local machine, or the server's owner key), so no password and no throttle apply.
    /// </summary>
    public async Task<JsonNode> OpenLocalOwnerSessionAsync() {
        var (id, shown) = await store.Update(state => {
            // A set-aside record with the local-owner address (a hand edit that repeats it in other letter case) is never the owner;
            // the kept lower-case record is. Only when no record has the address at all is one created.
            var owner = SignInAccount(state, LocalOwnerEmail);
            if (owner is null && ByEmail(state, LocalOwnerEmail) is not null) throw new UnauthorizedAccessException(AppText.Get("OfflineWorkspace_Fleet.Text404"));
            owner ??= Register(state, LocalOwnerEmail, AppText.Get("OfflineWorkspace_Fleet.Text403"), Wire.Secret(), AccountRoles.Administrator, localOwner: true);
            if (owner.Disabled || !IsAdministrator(owner)) throw new UnauthorizedAccessException(AppText.Get("OfflineWorkspace_Fleet.Text404"));
            return (owner.Id, Shown(owner));
        }).ConfigureAwait(false);
        return OpenSession(id, shown);
    }

    public Task<JsonNode> FleetAsync(string? session, string? targetId) => store.Read<JsonNode>(state => {
        var account = Target(state, Authenticate(state, session), targetId);
        var commander = Json(account.Commander.Public());
        if (account.NativeSave is not { } stored)
            return new JsonObject {
                ["commander"] = commander, ["native"] = false,
                ["ships"] = Wire.Tree(account.Commander.Ships, typeof(List<ShipState>)), ["stored"] = new JsonArray()
            };
        var save = stored.ExportCurrent(account);
        var ships = new JsonArray();
        foreach (var vessel in save.Snapshot.Vessels) ships.Add(ShipView(save, vessel));
        return new JsonObject {
            ["commander"] = commander, ["native"] = true, ["ships"] = ships,
            ["stored"] = Wire.Tree(save.StoredModules, typeof(IReadOnlyList<NativeStoredModule>))
        };
    });

    internal static JsonNode ShipView(NativeCommanderSave save, NativeShipSnapshot vessel) {
        NativeShipLabel? label = save.ShipLabels.TryGetValue(vessel.Id, out var given) ? given : new NativeShipLabel(vessel.Name, string.Empty);
        var slots = new JsonArray();
        foreach (var slot in vessel.Modules) {
            var compatible = save.Catalogue.Modules.Where(candidate => Fits(vessel.Name, slot, candidate.Id, candidate.Name)).ToArray();
            slots.Add((JsonNode)new JsonObject {
                ["name"] = slot.Name,
                ["module"] = Wire.Tree(slot.Module, typeof(NativeModuleSnapshot)),
                ["removable"] = Removable(slot.Name),
                ["compatible"] = Wire.Tree(compatible, typeof(IReadOnlyList<NativeModuleDefinition>))
            });
        }
        return new JsonObject {
            ["id"] = vessel.Id, ["prototype"] = vessel.Name,
            // A stored entry without a value is shown as it is: JSON null.
            ["label"] = label is null ? null : new JsonObject { ["name"] = label.Name, ["ident"] = label.Ident },
            ["active"] = vessel.Id == save.Snapshot.CurrentVesselId,
            ["fuel"] = Wire.Tree(vessel.Fuel, typeof(NativeShipFuel)), ["health"] = Wire.Tree(vessel.Health, typeof(NativeShipHealth)),
            ["slots"] = slots
        };
    }

    /// <summary>A slot the editor may empty: a hardpoint or a numbered optional slot.</summary>
    private static bool Removable(string slot) => slot.Contains("Hardpoint", StringComparison.Ordinal) || slot.StartsWith("Slot", StringComparison.Ordinal);

    /// <summary>Whether a catalogue module may go into a slot: a real (nonzero) module of the fitted name, or one the shipyard rule accepts.</summary>
    private static bool Fits(string hull, NativeSlotSnapshot slot, uint moduleId, string moduleName) {
        if (slot.Module is { } fitted && fitted.Name == moduleName) return moduleId > 0;
        // The same class table as outfitting: the bundled client classes plus a hull slot mod's declared ones from the price pack.
        var classes = OnboardingPrices()?.HullSlotClasses ?? NativeHullSlotClasses.Bundled;
        return moduleId != 0 && NativeShipyardServices.Fits(classes, hull, slot.Name, slot.Module?.Name, moduleName);
    }

    public Task<JsonNode> EditFleetAsync(string? session, string? targetId, JsonObject command, string version) {
        var request = (JsonObject)command.DeepClone();
        return store.Update(state => {
            var actor = Authenticate(state, session);
            var account = Target(state, actor, targetId);
            if (!IsAdministrator(actor) && !state.Permissions.AllowPlayerShipEditing)
                throw new UnauthorizedAccessException(AppText.Get("FleetPage.Text153"));
            CheckVersion(account.Commander, version);
            var save = RequireSave(account, "OfflineWorkspace_Fleet.Text405").ExportCurrent(account);
            return CommitManagedNative(account, new FleetEdit(save).Apply(request));
        });
    }

    /// <summary>One fleet command applied to a working copy of the save's vessels, labels and storage. Internal for the contract tests:
    /// the state store never writes a save with twin ids, so the "more than one match" refusals can only be asked directly.</summary>
    internal sealed class FleetEdit(NativeCommanderSave original) {
        private NativeCommanderSave save = original;
        private NativeSavegameSnapshot snapshot = original.Snapshot;
        private readonly List<NativeShipSnapshot> vessels = [.. original.Snapshot.Vessels];
        private readonly Dictionary<uint, NativeShipLabel> labels = new(original.ShipLabels);

        private static InvalidDataException Refusal(string textKey) => new(AppText.Get(textKey));

        /// <summary>The position of the one entry that matches, or -1 when none does. Two matches mean a corrupt save: that is an error, not a choice.</summary>
        private static int OnlyIndex<T>(IReadOnlyList<T> entries, Predicate<T> wanted) {
            var found = -1;
            for (var at = 0; at < entries.Count; at++) {
                if (!wanted(entries[at])) continue;
                if (found >= 0) throw new InvalidOperationException("Sequence contains more than one matching element");
                found = at;
            }
            return found;
        }

        internal NativeCommanderSave Apply(JsonObject request) {
            var action = TextArgument(request, "action", 40);
            var shipId = (uint)IntegerArgument(request, action == "clone" ? "templateShipId" : "shipId", 1, HighestShipId);
            var index = OnlyIndex(vessels, vessel => vessel.Id == shipId);
            if (index < 0) throw Refusal("OfflineWorkspace_Fleet.Text406");
            switch (action) {
                case "clone": Clone(vessels[index], request); break;
                case "rename": labels[shipId] = Label(request); break;
                case "remove": Remove(index); break;
                case "select": Select(vessels[index]); break;
                case "store" or "retrieve" or "module": Refit(index, action, request); break;
                default: throw Refusal("OfflineWorkspace_Fleet.Text418");
            }
            return save with { Snapshot = snapshot with { Vessels = vessels.ToArray() }, ShipLabels = labels };
        }

        private static NativeShipLabel Label(JsonObject request) => new(TextArgument(request, "name", 100), TextArgument(request, "ident", 24));

        private void Clone(NativeShipSnapshot template, JsonObject request) {
            var id = checked(HighestVesselId(save) + 1);
            if (id == uint.MaxValue) throw Refusal("OfflineWorkspace_Fleet.Text407");
            static NativeSlotSnapshot Fresh(NativeSlotSnapshot slot) => slot.Module is { } module ? slot with { Module = module with { Uid = null } } : slot;
            var label = Label(request);
            save = save with { VesselIdHighWater = id };
            vessels.Add(template with {
                Id = id, Cargo = [], ParentShipId = null,
                Modules = template.Modules.Select(Fresh).ToArray(), FixedModules = template.FixedModules.Select(Fresh).ToArray()
            });
            labels[id] = label;
        }

        private void Remove(int index) {
            var id = vessels[index].Id;
            if (id == snapshot.CurrentVesselId || id == snapshot.ParentVesselId || vessels.Exists(vessel => vessel.ParentShipId == id)) throw Refusal("OfflineWorkspace_Fleet.Text408");
            vessels.RemoveAt(index);
            labels.Remove(id);
            save = save with {
                // The id is spent for good.
                VesselIdHighWater = Math.Max(save.VesselIdHighWater, id),
                ShipTransits = save.ShipTransits.Where(transit => transit.Key != id).ToDictionary(),
                UploadState = save.UploadState is { } upload
                    ? upload with { VesselExtras = upload.VesselExtras.Where(extra => extra.Key != id).ToDictionary() }
                    : null
            };
        }

        private void Select(NativeShipSnapshot vessel) {
            if ((vessel.Location.Address & SystemAddressBits) != save.Profile.CurrentSystem) throw Refusal("OfflineWorkspace_Fleet.Text409");
            snapshot = snapshot with { CurrentVesselId = vessel.Id, ParentVesselId = vessel.Id, Location = vessel.Location };
            // Boarding as an administrator completes a pending transfer of that ship.
            save = save with { ShipTransits = save.ShipTransits.Where(transit => transit.Key != vessel.Id).ToDictionary() };
        }

        private void Refit(int index, string action, JsonObject request) {
            var vessel = vessels[index];
            var slotName = TextArgument(request, "slot", 100);
            var slots = vessel.Modules.ToArray();
            var position = OnlyIndex(slots, candidate => candidate.Name == slotName);
            if (position < 0) throw Refusal("OfflineWorkspace_Fleet.Text410");
            var slot = slots[position];
            // Read before any entry leaves storage, so a freed id is not handed out again.
            var highWater = NativeStoredModule.HighWater(save);
            var storage = save.StoredModules.ToList();

            NativeModuleSnapshot? incoming;
            if (action == "store") {
                if (!Removable(slotName)) throw Refusal("OfflineWorkspace_Fleet.Text411");
                incoming = null;
            }
            else if (action == "retrieve") {
                var storageId = (uint)IntegerArgument(request, "storageId", 1, HighestShipId);
                var entry = storage.SingleOrDefault(candidate => candidate.SlotId == storageId) ?? throw Refusal("OfflineWorkspace_Fleet.Text412");
                if (entry.Travelling(DateTimeOffset.UtcNow.ToUnixTimeSeconds())) throw Refusal("OfflineWorkspace_Fleet.Text413");
                if (!Fits(vessel.Name, slot, entry.Module.Id, entry.Module.Name)) throw Refusal("OfflineWorkspace_Fleet.Text414");
                storage.Remove(entry);
                incoming = entry.Module;
            }
            else {
                var wanted = TextArgument(request, "module", 160);
                var definition = save.Catalogue.Modules.SingleOrDefault(candidate => !candidate.MercVariant&&candidate.Name == wanted) ?? throw Refusal("OfflineWorkspace_Fleet.Text415");
                if (!Fits(vessel.Name, slot, definition.Id, definition.Name)) throw Refusal("OfflineWorkspace_Fleet.Text416");
                // Prefer a real example from the fleet (module list before fixed list), then one from storage, then a plain new module.
                var example = vessels.SelectMany(ship => ship.Modules.Concat(ship.FixedModules)).Select(fitted => fitted.Module)
                        .FirstOrDefault(module => module is not null && module.Id==definition.Id&&module.Name == wanted)
                    ?? storage.Select(entry => entry.Module).FirstOrDefault(module => module.Id==definition.Id&&module.Name == wanted);
                incoming = example is not null
                    ? example with { Uid = null, Engineering = null }
                    : new NativeModuleSnapshot { Id = definition.Id, Name = definition.Name, Value = 0, Excess = 0, On = true, Priority = 0, HealthMillion = 1_000_000, Free = true };
            }

            if (slot.Module is { } displaced) {
                if (displaced.Id == 0) throw Refusal("OfflineWorkspace_Fleet.Text417");
                uint storageId;
                try { storageId = NativeStoredModule.Allocate(ref highWater, storage); }
                catch (NativeDataException full) { throw new InvalidDataException(full.Message, full); }
                storage.Add(new NativeStoredModule {
                    SlotId = storageId, SystemName = save.SystemMetadata?.Name ?? "Local", MarketId = 0, InTransit = false, TransferTime = 0,
                    Value = checked((long)displaced.Value), Module = displaced
                });
            }

            slots[position] = slot with { Module = incoming };
            vessels[index] = vessel with { Modules = slots };
            // The hull's removable slots may now be empty, so the catalogue must not demand a module there.
            var hulls = save.Catalogue.Ships.Select(hull => hull.Name != vessel.Name ? hull : hull with {
                Modules = hull.Modules.Select(definition => Removable(definition.Name) ? definition with { RequiredModule = false } : definition).ToArray()
            }).ToArray();
            save = save with { StoredModules = storage, StorageSlotHighWater = highWater, Catalogue = save.Catalogue with { Ships = hulls } };
        }
    }

    private static uint HighestVesselId(NativeCommanderSave save) {
        var highest = save.VesselIdHighWater;
        foreach (var vessel in save.Snapshot.Vessels) highest = Math.Max(highest, vessel.Id);
        return highest;
    }

    /// <summary>An account as the save validators need it: the same native identity carrying the candidate save and inventory.</summary>
    private static AccountState Probe(AccountState account, NativeCommanderSave save, CommanderState inventory) =>
        new() { NativeUserId = account.NativeUserId, NativeSave = save, Commander = inventory };

    /// <summary>Stores an edited save (rule 39): bays reconciled, inventory rebuilt at the next revision, validated, the old state backed up first.</summary>
    private JsonNode CommitManagedNative(AccountState account, NativeCommanderSave edited) {
        var save = NativeLaunchbay.Reconcile(edited);
        var inventory = save.CreateInventory(account, checked(account.Commander.Revision + 1));
        save.ValidateCurrent(Probe(account, save, inventory));
        var backup = store.BackupNative(account);
        account.NativeSave = save;
        account.Commander = inventory;
        return new JsonObject {
            ["saved"] = true, ["backup"] = backup, ["commander"] = Json(inventory.Public()), ["requiresReload"] = true
        };
    }

    public Task<JsonNode> PrepareMaterialsAsync(string? session, string? targetId, string version) => store.Update(state => {
        var account = AdministratorOptionalTarget(state, session, targetId, version);
        var save = RequireSave(account, "OfflineWorkspace_Fleet.Text419").ExportCurrent(account);
        var rows = save.Materials.Concat(BundledData.NativeMaterials.Where(bundled => !save.Materials.Any(held => held.Id == bundled.Id))).ToArray();
        ListMaterials(state, rows);
        return CommitManagedNative(account, save with { Materials = rows });
    });

    public Task<JsonNode> InitializeNativeAsync(string? session, string? targetId, string version) => store.Update(state => {
        var account = AdministratorOptionalTarget(state, session, targetId, version);
        if (account.NativeSave is not null) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Fleet.Text420"));
        var commander = account.Commander;
        if (commander.Ships.Count + commander.Cargo.Count + commander.Materials.Count > 0) throw new InvalidDataException(AppText.Get("OfflineWorkspace_Fleet.Text421"));
        // The first commander that knows its star system lends its place and game version; nothing else of it is copied.
        var template = state.Accounts.Values.Select(candidate => candidate.NativeSave).FirstOrDefault(candidate => candidate?.SystemMetadata is not null)
            ?? throw new InvalidDataException(AppText.Get("OfflineWorkspace_Fleet.Text422"));
        var profile = template.Profile with {
            Name = account.DisplayName, LoanCeiling = 0, Debt = 0, StartupState = 0, ProvingGround = new NativeProvingGroundSnapshot(0, 0, 0, 0),
            BattleRating = 0, Avatar = string.Empty, AvatarXml = string.Empty, VehicleDistanceTravelled = 0, AtrLevel = 0, Notoriety = 0, MarkedWanted = false
        };
        var save = NativeSidewinderSaveFactory.Create(account.NativeUserId, 1, commander.Credits, profile, template.Snapshot.Location) with {
            SystemMetadata = template.SystemMetadata, Materials = BundledData.NativeMaterials,
            ShipLabels = new Dictionary<uint, NativeShipLabel> { [1] = new NativeShipLabel("Sidewinder", NativeStarterShipDefinition.DefaultIdent) }
        };
        ListMaterials(state, save.Materials);
        return CommitManagedNative(account, save);
    });

    // Session, administrator, target (own account when none is named), version.
    private AccountState AdministratorOptionalTarget(DatabaseState state, string? session, string? targetId, string version) {
        var account = Target(state, Administrator(state, session), targetId);
        CheckVersion(account.Commander, version);
        return account;
    }

    /// <summary>Makes every material row selectable in the management editors (item-list entry: decimal id, name, type as category).</summary>
    private static void ListMaterials(DatabaseState state, IEnumerable<NativeMaterialStack> rows) {
        foreach (var row in rows) {
            var id = Invariant(row.Id);
            if (!state.Catalog.Exists(listed => listed.Id == id && listed.Category == row.Type)) state.Catalog.Add(new CatalogEntry(id, row.Name, row.Type));
        }
    }
}
