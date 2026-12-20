using System.Runtime.InteropServices;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.ReadBusiness;

/// <summary>
/// Save service: hands an uploaded save to the evaluation in Core and returns its verdict. The module writes nothing;
/// the host commits. Contract: docs/contracts/readbusiness/SaveServices.md.
/// </summary>
public static class SaveServices
{
    private static readonly SaveExchange Saves = new();

    [UnmanagedCallersOnly(EntryPoint = "EdoSaveModuleInvoke")]
    public static unsafe int Invoke(byte* input, int length, byte** output, int* outputLength) =>
        ModuleBoundary.Run(Saves, input, length, output, outputLength);

    private sealed class SaveExchange : Exchange<NativeSaveModuleRequest, NativeSaveModuleReply>
    {
        public override JsonTypeInfo<NativeSaveModuleRequest> RequestShape => NativeReadModuleJson.Default.NativeSaveModuleRequest;
        public override JsonTypeInfo<NativeSaveModuleReply> ReplyShape => NativeReadModuleJson.Default.NativeSaveModuleReply;
        public override int RequestBound => ModuleBoundary.LargeBound;
        public override int ReplyBound => ModuleBoundary.LargeBound;
        public override string BadBuffer => "Invalid native save input buffer.";
        public override string Absent => "Missing native save request.";
        public override string Oversize => "Native save reply exceeds its bound.";

        // Every check of the request, the protocol number included, belongs to the adapter.
        public override NativeSaveModuleReply? Serve(NativeSaveModuleRequest upload) => NativeSaveModuleAdapter.Evaluate(upload);

        public override NativeSaveModuleReply Failure(string type, string message, string text) =>
            new(1, 500, "", null, type, message, text);
    }
}
