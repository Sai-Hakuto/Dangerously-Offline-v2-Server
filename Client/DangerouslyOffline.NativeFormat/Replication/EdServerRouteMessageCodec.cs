using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

public sealed class EdServerRouteSchemaException(string kind,uint nameBytes,int depth):NotSupportedException("Unsupported bounded route schema.")
{
    public string Kind{get;}=kind;
    public uint NameBytes{get;}=nameBytes;
    public int Depth{get;}=depth;
}

/// <summary>What one route letter said, without any address. Contract: docs/contracts/protocol/EdServerRouteMessageCodec.md.</summary>
public sealed class EdServerRouteMetadata
{
    private readonly byte[] digest;

    internal EdServerRouteMetadata(ulong machine, bool isRequest, int endpoints, string[] names, byte[] bodyDigest)
    {
        MachineRunId = machine;
        IsRequest = isRequest;
        EndpointCount = endpoints;
        Schemes = Array.AsReadOnly(names);
        digest = bodyDigest;
    }

    public ulong MachineRunId { get; }
    public bool IsRequest { get; }
    public int EndpointCount { get; }
    public IReadOnlyList<string> Schemes { get; }
    public byte[] CopyIdentityDigest() => digest.AsSpan().ToArray();
    public override string ToString() => $"Route metadata: request={IsRequest}, endpoints={EndpointCount}";
}

/// <summary>Letter 5: the route of this server and the shape of a received one. Contract: docs/contracts/protocol/EdServerRouteMessageCodec.md.</summary>
public static class EdServerRouteMessageCodec
{
    public static byte[] EncodeIp4Update(ulong machine, EdServerIp4Endpoint endpoint, int typeBits = 16)
    {
        var routeIsOurs = machine != 0 && machine <= NativeBitRow.WidestReference && endpoint.Address == Loopback
            && endpoint.Port != 0 && endpoint.Mtu >= SmallestMtu && endpoint.Mtu <= LargestMtu;
        if (!routeIsOurs) throw new ArgumentException("A private logical IPv4 route is required.");
        // The width is judged here, before the letter is sized; the name of the parameter is the one the type writer reports.
        if (typeBits < RouteTypeMinimumBits || typeBits > EdServerControlMessageCodec.InitialLetterTypeBits)
            throw new ArgumentOutOfRangeException("letterTypeBits");
        var letter = new byte[NativeBitRow.ByteCount(typeBits + HeadBits + NameLengthBits + 8 * Ip4.Length + Ip4Bits)];
        var at = 0;
        EdServerControlMessageCodec.WriteLetterType(letter, ref at, (byte)EdServerBuiltInLetter.Route, typeBits);
        NativeBitRow.Put(letter, ref at, machine, MachineBits);
        NativeBitRow.Put(letter, ref at, 0, 1); // an update, not a request
        NativeBitRow.Put(letter, ref at, (ulong)Ip4.Length, NameLengthBits);
        foreach (var character in Ip4) NativeBitRow.Put(letter, ref at, character, 8);
        NativeBitRow.Put(letter, ref at, endpoint.Address, 32);
        NativeBitRow.Put(letter, ref at, endpoint.Port, 16);
        NativeBitRow.Put(letter, ref at, endpoint.Mtu, 16);
        return letter;
    }

    public static EdServerRouteMetadata ReadBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        var start = bitOffset;
        var at = start;
        var machine = Field(bytes, ref at, MachineBits);
        var isRequest = Field(bytes, ref at, 1) != 0;
        var names = new List<string>();
        var endpoints = 0;
        if (!isRequest) WalkRoute(bytes, ref at, 0, names, ref endpoints);

        // The fingerprint is taken of the body bits moved to bit 0, so it does not depend on the place of the body.
        var bodyBits = at - start;
        var body = new byte[NativeBitRow.ByteCount(bodyBits)];
        try
        {
            var from = start;
            NativeBitRow.TakeRun(bytes, ref from, body, bodyBits);
            var metadata = new EdServerRouteMetadata(machine, isRequest, endpoints, names.ToArray(), SHA256.HashData(body));
            bitOffset = at;
            return metadata;
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private const int MachineBits = 48, HeadBits = MachineBits + 1, NameLengthBits = 32, Ip4Bits = 64;
    private const uint Loopback = 0x7F000001;
    private const int SmallestMtu = 576, LargestMtu = 1472;
    // Type 5 does not fit in fewer than three bits.
    private const int RouteTypeMinimumBits = 3;
    // Bounds of this project for a received route.
    private const int DeepestLevel = 4, MostNames = 16, MostMembers = 4, LongestName = 8;
    private const string Ip4 = "IP4", Collection = "Comp";

    // Every form with a fixed size: its name and the bits behind the name.
    private static readonly (string Name, int Bits)[] FixedForms =
        [(Ip4, Ip4Bits), ("IP6", 160), ("Turn6", 48), ("Relay", 0), ("IP4NAT", 234)];

    private static ulong Field(ReadOnlySpan<byte> bytes, ref int at, int width)
    {
        NeedBits(bytes.Length, at, width);
        return NativeBitRow.Take(bytes, ref at, width);
    }

    private static void NeedBits(int byteLength, int at, int bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits)) throw new InvalidDataException("Route metadata is truncated.");
    }

    private static void WalkRoute(ReadOnlySpan<byte> bytes, ref int at, int level, List<string> names, ref int endpoints)
    {
        if (level > DeepestLevel || names.Count >= MostNames) throw new InvalidDataException("Route nesting exceeds the local bound.");
        var length = (uint)Field(bytes, ref at, NameLengthBits);
        if (length > LongestName) throw new EdServerRouteSchemaException("name-length", length, level);
        NeedBits(bytes.Length, at, 8 * (int)length);
        Span<char> spelled = stackalloc char[(int)length];
        for (var i = 0; i < spelled.Length; i++) spelled[i] = (char)NativeBitRow.Take(bytes, ref at, 8);

        if (length == 0) { names.Add(string.Empty); return; }
        if (spelled.SequenceEqual(Collection))
        {
            names.Add(Collection);
            var members = Field(bytes, ref at, 16);
            if (members > MostMembers) throw new InvalidDataException("Route collection exceeds the local bound.");
            for (var member = 0UL; member < members; member++) WalkRoute(bytes, ref at, level + 1, names, ref endpoints);
            return;
        }
        foreach (var (name, bits) in FixedForms)
        {
            if (!spelled.SequenceEqual(name)) continue;
            names.Add(name);
            endpoints++;
            // The fields of an address form are only stepped over: this project follows no address.
            NeedBits(bytes.Length, at, bits);
            at += bits;
            return;
        }
        throw new EdServerRouteSchemaException("unknown-name", length, level);
    }
}
