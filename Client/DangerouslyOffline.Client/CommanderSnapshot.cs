using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Client;

// What a local journal replay could establish about one commander. Partial by design, never a game save.
public sealed record CommanderSnapshot(
    string Name, long Credits,
    IReadOnlyList<InventoryItem> Cargo, IReadOnlyList<MaterialItem> Materials, IReadOnlyList<ShipSnapshot> Ships,
    SnapshotSource Source);

// One cargo row.
public sealed record InventoryItem(
    string Id, string Name, long Quantity);

// One material row; the category keeps equal ids of different kinds apart.
public sealed record MaterialItem(
    string Id, string Name, long Quantity, string Category);

// One fitted module. Engineering holds only whitelisted journal members.
public sealed record ModuleSnapshot(
    string Slot, string ItemId,
    int Priority, bool Enabled, double Health, long Value, JsonObject? Engineering = null);

// One owned ship with its last known loadout.
public sealed record ShipSnapshot(
    string Id, string ShipType, string Name, string Ident,
    bool Active, IReadOnlyList<ModuleSnapshot> Modules);

// Identity of one file that was read.
public sealed record SourceFile(
    string Name, string Sha256, long Length);

// Where a snapshot came from and how far it can be trusted.
public sealed record SnapshotSource(
    string Kind, DateTimeOffset ExportedAt, DateTimeOffset? LastEventAt, string? GameVersion,
    IReadOnlyList<SourceFile> Files, IReadOnlyList<string> Warnings, string Completeness = "local-journal-partial");

// The JSON settings every client tool prints and reads human-facing documents with.
public static class ClientJson {
    private static readonly JsonSerializerOptions Shared = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static JsonSerializerOptions Options => Shared;
}
