using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

// Generated JSON metadata for the NativeAOT builds (docs/contracts/core-state/CoreJsonContext.md). Metadata mode only: a fast-path
// writer would bypass the options of Wire.Json. Every root below is needed by a typed call; removing one breaks only the AOT binaries.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
// Stored documents: the workspace state and the shared galaxy.
[JsonSerializable(typeof(DatabaseState)), JsonSerializable(typeof(SharedGalaxyState))]
[JsonSerializable(typeof(OfflineWorkspace.LocalAccessIndex))]
// Commander saves: import, export, the save module; the bundled starter slot table; the tutorial member of a native backup.
[JsonSerializable(typeof(NativeCommanderSave)), JsonSerializable(typeof(NativeSidewinderSaveFactory.Metadata)), JsonSerializable(typeof(NativeTutorialSelection))]
// Bundled and packed lists.
[JsonSerializable(typeof(CatalogEntry[])), JsonSerializable(typeof(NativeMaterialStack[])), JsonSerializable(typeof(NativeSystemMetadata[]))]
// Management arguments and free-form JSON.
[JsonSerializable(typeof(Permissions)), JsonSerializable(typeof(JsonNode)), JsonSerializable(typeof(JsonObject)), JsonSerializable(typeof(JsonElement))]
internal partial class CoreJsonContext : JsonSerializerContext
{
}
