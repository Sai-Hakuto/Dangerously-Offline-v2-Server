using System.Text.Json.Serialization;

namespace DangerouslyOffline.Client;

// Wire records between the fixed host and the replaceable business module. The two sides are separate
// runtimes and may be built from different sources, so names, order and defaults below are a format.

// A query sent to the module.
public sealed record NativeReadModuleRequest(
    int Protocol,
    string Operation,
    Dictionary<string, string> Fields,
    ulong CurrentSystem,
    long LoanCeiling);

// The module's answer to a query; the three error members describe a failure inside the module.
public sealed record NativeReadModuleReply(
    int Protocol,
    int Status,
    string Payload,
    string? ErrorType = null,
    string? Error = null,
    string? StackTrace = null);

// One received letter together with the session context it arrived in.
public sealed record NativeRpcModuleRequest(
    int Protocol,
    string Role,
    byte LetterType,
    bool Flag,
    bool AlignedValues,
    int PayloadBits,
    byte[] Payload,
    ulong CurrentSystem,
    ulong ClientMachine,
    ulong IslandId,
    ulong WakeId);

// A letter the module wants sent back.
public sealed record NativeRpcEmission(
    byte LetterType,
    bool Flag,
    int PayloadBits,
    byte[] Payload,
    bool Reliable = true);

// Whether the module consumed the letter, and what to send in return.
public sealed record NativeRpcModuleReply(
    int Protocol,
    bool Handled,
    NativeRpcEmission[] Emissions,
    string? ErrorType = null,
    string? Error = null,
    string? StackTrace = null);

// An uploaded save body with the save it applies to.
public sealed record NativeSaveModuleRequest(
    int Protocol,
    uint NativeUserId,
    string CommanderId,
    long Revision,
    bool Selected,
    string SaveJson,
    byte[] Body,
    ulong[]? DockingMarkets = null);

// The module's verdict on an upload, with an optional candidate save and diagnostics.
public sealed record NativeSaveModuleReply(
    int Protocol,
    int Status,
    string Payload,
    string? SaveJson = null,
    string? ErrorType = null,
    string? Error = null,
    string? StackTrace = null,
    NativeSaveModuleNote[]? Notes = null) {
    // Full type name behind a rejected upload body. Left off the wire when there is none.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UploadErrorCategory { get; init; }
}

// One bounded upload diagnostic.
public sealed record NativeSaveModuleNote(
    string Event,
    string Message,
    Dictionary<string, string?> Fields);

// Source-generated serialization for the six exchange roots (default options).
[JsonSerializable(typeof(NativeReadModuleRequest)), JsonSerializable(typeof(NativeReadModuleReply))]
[JsonSerializable(typeof(NativeRpcModuleRequest)), JsonSerializable(typeof(NativeRpcModuleReply))]
[JsonSerializable(typeof(NativeSaveModuleRequest)), JsonSerializable(typeof(NativeSaveModuleReply))]
public partial class NativeReadModuleJson
    : JsonSerializerContext;
