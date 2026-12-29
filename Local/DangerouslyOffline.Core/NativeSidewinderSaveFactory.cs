using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Builds the complete save a new commander starts with: one Sidewinder whose slots come from a pinned table taken
/// from the game client, carrying the starter fit (contract: docs/contracts/core-save/NativeSidewinderSaveFactory.md).
/// Callers: the administrator native/initialize path and onboarding (OnboardingStarter: self-registration
/// and native/initialize-starter, which build a NEW account's first save only). Never called by a native read.
/// </summary>
public static class NativeSidewinderSaveFactory
{
    private const string MetadataHash = "5cb6911be0ff7f3d639089d505f2dad91e40a466d790b4210b8c4d83109e2aa4";

    // The embedded slot table: one row per slot of the hull, and the build it was extracted from.
    internal sealed record Slot(
        string Name, bool FixedModule, string ResourceDefault);
    internal sealed record Metadata(
        string Version, string NativeSha256, string SourceContract, Slot[] Slots);

    // The two pins of the slot table's content (version of the client build and hash of its executable).
    private const string PinnedVersion = "2026.10.23.334925", PinnedNativeSha256 = "ed5a8f8cd10f9a80d3bda5badd7ba1d4fcfc15996c8c7e018852cb170e264b63";

    private const string TableSuffix = ".native-sidewinder-slots.json", Hull = "SideWinder";
    private const int TableSlots = 64, TableFixedSlots = 21;
    private const string CatalogueSource = "Pinned native64-slot defaults overlaid by sourced15-module private gift; uncatalogued built-ins id0; gameplay acceptance pending";

    private static readonly Lazy<Metadata> Table = new(ReadTable);

    internal static IReadOnlyList<string> NativeSlotNames
    {
        get
        {
            var names = new List<string>(TableSlots);
            foreach (var slot in Table.Value.Slots) names.Add(slot.Name);
            return names;
        }
    }

    /// <summary>The module the client's own slot table puts into a fixed slot of the starter hull; null for another hull or slot.
    /// The starter save's hull definition does not name these modules, so this is the only record of them once no such ship is owned.</summary>
    internal static string? FixedDefault(string hull, string slot)
    {
        if (!string.Equals(hull, Hull, StringComparison.Ordinal)) return null;
        foreach (var row in Table.Value.Slots)
            if (row.FixedModule && string.Equals(row.Name, slot, StringComparison.Ordinal)) return row.ResourceDefault;
        return null;
    }

    private static InvalidDataException Unusable(string what) => new("The embedded Sidewinder slot table " + what + ".");

    // The table is trusted only as the exact bytes that were pinned, and only in the shape that was pinned.
    private static Metadata ReadTable()
    {
        var owner = typeof(NativeSidewinderSaveFactory).Assembly;
        string? resource = null;
        foreach (var candidate in owner.GetManifestResourceNames())
            if (candidate.EndsWith(TableSuffix, StringComparison.Ordinal)) { resource = candidate; break; }
        using Stream content = (resource is null ? null : owner.GetManifestResourceStream(resource)) ?? throw Unusable("is missing");
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        var bytes = copy.ToArray();
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), MetadataHash, StringComparison.Ordinal)) throw Unusable("is not the pinned file");

        var table = JsonSerializer.Deserialize(bytes, (JsonTypeInfo<Metadata>)Wire.Json.GetTypeInfo(typeof(Metadata))) ?? throw Unusable("is empty");
        if (table.Version != PinnedVersion || table.NativeSha256 != PinnedNativeSha256) throw Unusable("names another client build");
        if (table.Slots is not { Length: TableSlots }) throw Unusable("does not list 64 slots");
        HashSet<string> distinct = new(StringComparer.Ordinal);
        var fixedSlots = 0;
        foreach (var slot in table.Slots)
        {
            if (slot is null || string.IsNullOrWhiteSpace(slot.Name) || !distinct.Add(slot.Name)) throw Unusable("has a slot without a name of its own");
            if (!slot.FixedModule) continue;
            fixedSlots++;
            if (string.IsNullOrWhiteSpace(slot.ResourceDefault)) throw Unusable("has a fixed slot without its default");
        }
        if (fixedSlots != TableFixedSlots) throw Unusable("does not list 21 fixed slots");
        return table;
    }

    // Everything on the first ship is a gift: no price, full health, switched on.
    private static NativeModuleSnapshot Gift(uint id, string name) =>
        new() { Id = id, Name = name, Value = 0, Excess = 0, On = true, Priority = 0, HealthMillion = 1_000_000, Free = true };

    public static NativeCommanderSave Create(uint commanderId, uint vesselId, long credits, NativeFullSavegameProfile profile, NativeLocationStringValue location)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfZero(commanderId);
        var fit = NativeStarterShipDefinition.Sidewinder(vesselId, profile.Name);
        var table = Table.Value;

        var gifts = new Dictionary<string, NativeStarterModuleBinding>(StringComparer.Ordinal);
        foreach (var binding in fit.Modules) gifts[binding.Slot] = binding;
        var open = 0;
        foreach (var slot in table.Slots)
            if (!slot.FixedModule && gifts.ContainsKey(slot.Name)) open++;
        if (open != gifts.Count) throw new InvalidDataException("The starter fit names a slot the Sidewinder does not offer.");

        var ordinary = new List<NativeSlotSnapshot>();
        var built = new List<NativeSlotSnapshot>();
        var ordinaryDefinitions = new List<NativeSlotDefinition>();
        var builtDefinitions = new List<NativeSlotDefinition>();
        foreach (var slot in table.Slots)
        {
            if (slot.FixedModule)
            {
                built.Add(new NativeSlotSnapshot(slot.Name, Gift(0, slot.ResourceDefault)));
                builtDefinitions.Add(new NativeSlotDefinition(slot.Name, true));
                continue;
            }
            NativeModuleSnapshot? module = null;
            if (gifts.TryGetValue(slot.Name, out var gift)) module = Gift(gift.CatalogueId, gift.Symbol);
            else if (!string.IsNullOrEmpty(slot.ResourceDefault)) module = Gift(0, slot.ResourceDefault);
            ordinary.Add(new NativeSlotSnapshot(slot.Name, module));
            ordinaryDefinitions.Add(new NativeSlotDefinition(slot.Name, module is not null, module is { Id: 0 } ? module.Name : null));
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<NativeModuleDefinition>();
        foreach (var slot in ordinary.Concat(built))
            if (slot.Module is { } module && listed.Add(module.Name)) definitions.Add(new NativeModuleDefinition(module.Id, module.Name));

        var ship = new NativeShipSnapshot
        {
            Id = vesselId, Name = Hull, Alive = true, CockpitBreached = false, Excess = 0,
            OxygenRemainingMilliseconds = fit.Physical.OxygenMilliseconds, RadarRangeSelection = 0, WeaponMode = 3,
            Fuel = new NativeShipFuel(fit.Physical.FuelCapacity, fit.Physical.FuelLevel, fit.Physical.ReserveLevel),
            Value = new NativeShipValues(0, 0, 0),
            // Integrity and paintwork count wear: a new hull has none.
            Health = new NativeShipHealth(1_000_000, 1_000_000, true, 0, 0),
            Location = location, LastLocation = location,
            Modules = ordinary, FixedModules = built, Firegroups = [],
            Capacitors = [new(0, 4, 1_000_000), new(1, 4, 1_000_000), new(2, 4, 1_000_000)],
            Cargo = []
        };
        var save = new NativeCommanderSave
        {
            Snapshot = new NativeSavegameSnapshot
            {
                CommanderNativeId = commanderId, Credits = credits, Alive = true, Location = location,
                CurrentVesselId = vesselId, ParentVesselId = vesselId, Vessels = [ship]
            },
            Catalogue = new NativeSavegameCatalogue
            {
                Source = CatalogueSource, PinnedVersion = table.Version, ValidationPending = true,
                Ships = [new NativeShipDefinition(Hull, ordinaryDefinitions, builtDefinitions)], Modules = definitions
            },
            Profile = profile
        };
        // The same proof every imported save has to give.
        save.CreateInventory(new AccountState { NativeUserId = commanderId }, 0);
        return save;
    }
}
