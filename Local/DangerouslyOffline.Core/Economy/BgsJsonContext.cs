using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Source-generated metadata for the persisted BGS system state (<see cref="BgsModel.Serialize"/>/<see cref="BgsModel.Deserialize"/>).
/// NativeAOT trims the reflection metadata of generic collection instantiations (Dictionary&lt;string,BgsEffects&gt; lost its constructor and
/// every BGS advance failed in the live game), so this shape must never go through reflection-only options. The options reproduce the former
/// <c>new JsonSerializerOptions{DefaultIgnoreCondition=WhenWritingDefault}</c> byte for byte: no naming policy (every member carries
/// [JsonPropertyName]), case-sensitive reads, default encoder, defaults omitted on write.
/// </summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BgsSystemState))]
internal partial class BgsJsonContext:JsonSerializerContext;
