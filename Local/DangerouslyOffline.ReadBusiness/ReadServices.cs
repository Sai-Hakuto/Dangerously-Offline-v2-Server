using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.ReadBusiness;

/// <summary>Result codes of the three invoke exports.</summary>
internal static class ModuleResult
{
    public const int Answered = 0;
    public const int NotMine = 1;
    public const int Failed = 2;
}

/// <summary>
/// What one service brings to the shared call sequence: its two JSON shapes, its size limits, its messages and its work.
/// </summary>
internal abstract class Exchange<TRequest, TReply>
    where TRequest : class
    where TReply : class
{
    public abstract JsonTypeInfo<TRequest> RequestShape { get; }
    public abstract JsonTypeInfo<TReply> ReplyShape { get; }
    public abstract int RequestBound { get; }
    public abstract int ReplyBound { get; }
    public abstract string BadBuffer { get; }
    public abstract string Absent { get; }
    public abstract string Oversize { get; }

    /// <summary>The reply, or null when the request is left to the host.</summary>
    public abstract TReply? Serve(TRequest request);

    public abstract TReply Failure(string type, string message, string text);
}

/// <summary>
/// The native side of every export: request bytes in, one reply buffer out. Buffers come from the C allocator and are
/// released by the caller through the free export of the module.
/// </summary>
internal static class ModuleBoundary
{
    public const int SmallBound = 64 * 1024;
    public const int LargeBound = 8 * 1024 * 1024;

    public static unsafe int Run<TRequest, TReply>(Exchange<TRequest, TReply> service, byte* input, int length, byte** output, int* outputLength)
        where TRequest : class
        where TReply : class
    {
        if (output is null || outputLength is null)
        {
            return ModuleResult.Failed;
        }

        *output = null;
        *outputLength = 0;

        try { return Attempt(service, input, length, output, outputLength); }
        catch (Exception problem) { return Report(service, problem, output, outputLength); }
    }

    public static unsafe void Release(byte* buffer)
    {
        if (buffer is not null)
        {
            NativeMemory.Free(buffer);
        }
    }

    private static unsafe int Attempt<TRequest, TReply>(Exchange<TRequest, TReply> service, byte* input, int length, byte** output, int* outputLength)
        where TRequest : class
        where TReply : class
    {
        if (input is null || length < 1 || length > service.RequestBound)
        {
            throw new InvalidDataException(service.BadBuffer);
        }

        var request = JsonSerializer.Deserialize(new ReadOnlySpan<byte>(input, length), service.RequestShape)
            ?? throw new InvalidDataException(service.Absent);
        var reply = service.Serve(request);
        if (reply is null)
        {
            return ModuleResult.NotMine;
        }

        Hand(service, reply, output, outputLength);
        return ModuleResult.Answered;
    }

    private static unsafe int Report<TRequest, TReply>(Exchange<TRequest, TReply> service, Exception problem, byte** output, int* outputLength)
        where TRequest : class
        where TReply : class
    {
        try
        {
            var type = problem.GetType();
            Hand(service, service.Failure(type.FullName ?? type.Name, problem.Message, problem.ToString()), output, outputLength);
        }
        catch
        {
            // Nothing more can be reported; the result code alone tells the host.
        }

        return ModuleResult.Failed;
    }

    private static unsafe void Hand<TRequest, TReply>(Exchange<TRequest, TReply> service, TReply reply, byte** output, int* outputLength)
        where TRequest : class
        where TReply : class
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(reply, service.ReplyShape);
        if (json.Length > service.ReplyBound)
        {
            throw new InvalidDataException(service.Oversize);
        }

        var block = (byte*)NativeMemory.Alloc((nuint)json.Length);
        json.AsSpan().CopyTo(new Span<byte>(block, json.Length));
        *output = block;
        *outputLength = json.Length;
    }
}

/// <summary>
/// Module identity, buffer release and the read service: constant answers for a private single-player world.
/// Contract: docs/contracts/readbusiness/ReadServices.md.
/// </summary>
public static class ReadServices
{
    private const int Abi = 1;
    private const int Protocol = 1;
    private const int RegionCount = 42;
    private const ulong HighestSystemAddress = (1UL << 55) - 1;

    private const string Friends = "/2.0/elite/user/friends";
    private const string Ignored = "/2.0/elite/user/ignore";
    private const string Initiatives = "/2.0/elite/initiative/commander/list";
    private const string ColonyInfo = "/2.0/elite/colonisation/starsystem/info";
    private const string ColonyEfforts = "/2.0/elite/colonisation/starsystem/constructioneffortmaterials";
    private const string CodexSummary = "/2.0/elite/codex/discovery/summary";
    private const string CodexRegion = "/2.0/elite/codex/discovery/region";

    private const string NoUsers = "<data><users /></data>";
    private const string NoInitiatives = "<data><initiatives /></data>";
    private const string NoEfforts = "{\"construction_efforts\":[]}";
    private const string BadSystem = "{\"error\":\"Invalid local colonisation system address.\"}";
    private const string BadRegion = "{\"error\":\"Invalid local codex region.\"}";

    private static readonly ReadExchange Reads = new();

    [UnmanagedCallersOnly(EntryPoint = "EdoReadModuleVersion")]
    public static int Version() => Abi;

    [UnmanagedCallersOnly(EntryPoint = "EdoReadModuleFree")]
    public static unsafe void Free(byte* buffer) => ModuleBoundary.Release(buffer);

    [UnmanagedCallersOnly(EntryPoint = "EdoReadModuleInvoke")]
    public static unsafe int Invoke(byte* input, int length, byte** output, int* outputLength) =>
        ModuleBoundary.Run(Reads, input, length, output, outputLength);

    internal static NativeReadModuleReply? Handle(NativeReadModuleRequest request)
    {
        var operation = request.Operation;
        if (operation is Friends or Ignored)
        {
            return Answer(200, NoUsers);
        }

        if (operation == Initiatives)
        {
            return Answer(200, NoInitiatives);
        }

        if (operation == ColonyInfo)
        {
            return NamesSystem(request, "systemaddress") ? Answer(204, "") : Answer(400, BadSystem);
        }

        if (operation == ColonyEfforts)
        {
            return NamesSystem(request, "systemAddress") ? Answer(200, NoEfforts) : Answer(400, BadSystem);
        }

        if (operation == CodexSummary)
        {
            return Answer(200, Compose(json =>
            {
                json.WriteStartObject();
                json.WriteStartArray("regions");
                for (var region = 1; region <= RegionCount; region++)
                {
                    WriteRegion(json, region, "categories");
                }

                json.WriteEndArray();
                json.WriteEndObject();
            }));
        }

        if (operation == CodexRegion)
        {
            return Digits(request, "regionId") is { } number
                && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var chosen)
                && chosen is >= 1 and <= RegionCount
                    ? Answer(200, Compose(json => WriteRegion(json, chosen, "discoveries")))
                    : Answer(400, BadRegion);
        }

        return null;
    }

    private static NativeReadModuleReply Answer(int status, string payload) => new(Protocol, status, payload);

    /// <summary>The named field when it is present and made of the digits 0 to 9 only.</summary>
    private static string? Digits(NativeReadModuleRequest request, string field)
    {
        if (!request.Fields.TryGetValue(field, out var text) || string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (var symbol in text)
        {
            if (symbol is < '0' or > '9')
            {
                return null;
            }
        }

        return text;
    }

    private static bool NamesSystem(NativeReadModuleRequest request, string field) =>
        Digits(request, field) is { } number
        && ulong.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var address)
        && address is > 0 and <= HighestSystemAddress;

    private static void WriteRegion(Utf8JsonWriter json, int region, string listName)
    {
        json.WriteStartObject();
        json.WriteNumber("id", region);
        json.WriteString("name", "$Codex_RegionName_" + region.ToString(CultureInfo.InvariantCulture) + ";");
        json.WriteNumber("rumoured", 0);
        json.WriteNumber("reported", 0);
        json.WriteNumber("discovered", 0);
        json.WriteStartArray(listName);
        json.WriteEndArray();
        json.WriteNumber("available", 0);
        json.WriteEndObject();
    }

    private static string Compose(Action<Utf8JsonWriter> body)
    {
        var sink = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(sink))
        {
            body(json);
        }

        return System.Text.Encoding.UTF8.GetString(sink.WrittenSpan);
    }

    private sealed class ReadExchange : Exchange<NativeReadModuleRequest, NativeReadModuleReply>
    {
        public override JsonTypeInfo<NativeReadModuleRequest> RequestShape => NativeReadModuleJson.Default.NativeReadModuleRequest;
        public override JsonTypeInfo<NativeReadModuleReply> ReplyShape => NativeReadModuleJson.Default.NativeReadModuleReply;
        public override int RequestBound => ModuleBoundary.SmallBound;
        public override int ReplyBound => ModuleBoundary.LargeBound;
        public override string BadBuffer => "Invalid read request buffer.";
        public override string Absent => "Missing read request.";
        public override string Oversize => "Read reply exceeds its bound.";

        public override NativeReadModuleReply? Serve(NativeReadModuleRequest request) =>
            request.Protocol == Protocol && request.Fields is not null
                ? Handle(request)
                : throw new InvalidDataException("Unsupported read request contract.");

        public override NativeReadModuleReply Failure(string type, string message, string text) =>
            new(Protocol, 500, "", type, message, text);
    }
}
