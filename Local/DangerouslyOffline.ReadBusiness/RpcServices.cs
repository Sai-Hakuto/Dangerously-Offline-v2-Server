using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.ReadBusiness;

/// <summary>
/// RPC service: answers the five call letters that need no host state in a single-player world.
/// Contract: docs/contracts/readbusiness/RpcServices.md.
/// </summary>
public static class RpcServices
{
    private const byte OneWay = 22;
    private const byte Query = 23;

    private const byte IslandMethod = 2;
    private const byte ScalarMethod = 9;
    private const byte InstanceMethod = 17;
    private const byte ExitMethod = 32;
    private const byte RecordMethod = 89;
    private const byte RecordAnswerMethod = 90;

    private const int RecordHeader = 9;
    private const int LongestRecordName = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly RpcExchange Letters = new();

    [UnmanagedCallersOnly(EntryPoint = "EdoRpcModuleInvoke")]
    public static unsafe int Invoke(byte* input, int length, byte** output, int* outputLength) =>
        ModuleBoundary.Run(Letters, input, length, output, outputLength);

    /// <summary>The letters to send back, or null when the letter belongs to the host.</summary>
    private static NativeRpcEmission[]? Serve(NativeRpcModuleRequest letter)
    {
        var missions = letter.Role == "missions";
        if (!missions && letter.Role != "primary")
        {
            return null;
        }

        var kind = (letter.LetterType, Method: letter.Payload[0]);
        if (kind == (Query, RecordMethod))
        {
            return [EmptyRecordMap(letter)];
        }

        if (missions)
        {
            return null;
        }

        switch (kind)
        {
            case (OneWay, ScalarMethod):
                RequireBareNotification(letter, "Invalid local scalar notification (method 9).");
                return [];

            case (OneWay, ExitMethod):
                RequireBareNotification(letter, "Invalid local exit notification.");
                return [];

            case (Query, InstanceMethod):
            {
                var asked = EdServerInstanceDefinitionMessageCodec.ReadRequest(letter.Payload, letter.PayloadBits, letter.AlignedValues);
                using var none = EdServerInstanceDefinitionMessageCodec.CreateEmptyReply(0, asked.Target);
                return [Emit(none, none.CopyPayload())];
            }

            case (OneWay, IslandMethod):
            {
                var asked = EdServerIslandMessageCodec.ReadRequest(letter.Payload, letter.PayloadBits, letter.AlignedValues);
                if (asked.Claims.Count > 0)
                {
                    throw new NotSupportedException("Resource claims belong to the stable host.");
                }

                using var solo = EdServerIslandMessageCodec.CreateSoloAssignment(0, asked.Correlation, letter.IslandId, letter.WakeId);
                return [Emit(solo, solo.CopyPayload())];
            }

            default:
                return null;
        }
    }

    private static NativeRpcEmission Emit(EdServerCallEnvelope envelope, byte[] payload) =>
        new(Query, envelope.Flag, envelope.PayloadBits, payload);

    /// <summary>A one-way notification is the method byte plus four value bytes, byte aligned, flag clear.</summary>
    private static void RequireBareNotification(NativeRpcModuleRequest letter, string complaint)
    {
        if (letter.Flag || !letter.AlignedValues || letter.PayloadBits != 40 || letter.Payload.Length != 5)
        {
            throw new InvalidDataException(complaint);
        }
    }

    /// <summary>Method byte, correlation (u32 LE), name length (u32 LE), name. The answer is a record map with no entries.</summary>
    private static NativeRpcEmission EmptyRecordMap(NativeRpcModuleRequest letter)
    {
        ReadOnlySpan<byte> body = letter.Payload;
        if (!letter.AlignedValues || body.Length < RecordHeader || letter.PayloadBits != 8L * body.Length)
        {
            throw new InvalidDataException("Invalid local named record request.");
        }

        var correlation = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
        var declared = BinaryPrimitives.ReadUInt32LittleEndian(body[5..]);
        var name = body[RecordHeader..];
        if (declared is 0 or > LongestRecordName || declared != (uint)name.Length || name.Contains((byte)0))
        {
            throw new InvalidDataException("Invalid local record namespace.");
        }

        _ = StrictUtf8.GetCharCount(name);

        using var empty = EdServerPersistentRecordMapMessageCodec.CreateEmptyReply(0, correlation);
        var answer = empty.CopyPayload();
        answer[0] = RecordAnswerMethod;
        return Emit(empty, answer);
    }

    private sealed class RpcExchange : Exchange<NativeRpcModuleRequest, NativeRpcModuleReply>
    {
        public override JsonTypeInfo<NativeRpcModuleRequest> RequestShape => NativeReadModuleJson.Default.NativeRpcModuleRequest;
        public override JsonTypeInfo<NativeRpcModuleReply> ReplyShape => NativeReadModuleJson.Default.NativeRpcModuleReply;
        public override int RequestBound => ModuleBoundary.SmallBound;
        public override int ReplyBound => ModuleBoundary.SmallBound;
        public override string BadBuffer => "Invalid RPC request buffer.";
        public override string Absent => "Missing RPC request.";
        public override string Oversize => "RPC reply exceeds its bound.";

        public override NativeRpcModuleReply? Serve(NativeRpcModuleRequest letter)
        {
            if (letter.Protocol != 1 || letter.Payload is null || letter.PayloadBits < 8)
            {
                throw new InvalidDataException("Invalid RPC request contract.");
            }

            return RpcServices.Serve(letter) is { } emissions ? new NativeRpcModuleReply(1, true, emissions) : null;
        }

        public override NativeRpcModuleReply Failure(string type, string message, string text) =>
            new(1, false, [], type, message, text);
    }
}
