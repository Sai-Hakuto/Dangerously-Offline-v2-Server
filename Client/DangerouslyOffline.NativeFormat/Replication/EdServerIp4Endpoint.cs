using System.Globalization;
using System.Net;

namespace DangerouslyOffline.NativeFormat.Replication;

// Contract: docs/contracts/protocol/EdServerIp4Endpoint.md
//
// The IPv4 form of the game's "connectionDetails" text, IP4:a.b.c.d:port,mtu, as a value.
// It only describes an address; nothing here opens a socket.
public readonly record struct EdServerIp4Endpoint
{
    private const string Scheme = "IP4:";
    private const int MaximumDigits = 5;

    public EdServerIp4Endpoint(uint address, ushort port, ushort mtu)
    {
        Address = address;
        Port = port;
        Mtu = mtu;
    }

    public uint Address { get; }

    public ushort Port { get; }

    public ushort Mtu { get; }

    public IPAddress IPAddress =>
        new([(byte)(Address >> 24), (byte)(Address >> 16), (byte)(Address >> 8), (byte)Address]);

    public IPEndPoint ToIPEndPoint() => new(IPAddress, Port);

    public static EdServerIp4Endpoint Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!TryParse(value, out EdServerIp4Endpoint endpoint))
        {
            throw new FormatException("Expected IP4:a.b.c.d:port,mtu with IPv4 octets and UInt16 port/MTU.");
        }

        return endpoint;
    }

    public static bool TryParse(string? value, out EdServerIp4Endpoint endpoint)
    {
        endpoint = default;
        if (value is null || !value.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> rest = value.AsSpan(Scheme.Length);
        uint address = 0;
        for (int octet = 0; octet < 4; octet++)
        {
            char separator = octet < 3 ? '.' : ':';
            if (!TakeNumber(ref rest, byte.MaxValue, out uint part) || !TakeSeparator(ref rest, separator))
            {
                return false;
            }

            address = (address << 8) | part;
        }

        if (!TakeNumber(ref rest, ushort.MaxValue, out uint port)
            || !TakeSeparator(ref rest, ',')
            || !TakeNumber(ref rest, ushort.MaxValue, out uint mtu)
            || !rest.IsEmpty)
        {
            return false;
        }

        endpoint = new EdServerIp4Endpoint(address, (ushort)port, (ushort)mtu);
        return true;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Scheme}{(byte)(Address >> 24)}.{(byte)(Address >> 16)}.{(byte)(Address >> 8)}.{(byte)Address}:{Port},{Mtu}");

    // Takes one to five ASCII digits off the front of 'text'; the value may not exceed 'maximum'.
    private static bool TakeNumber(ref ReadOnlySpan<char> text, uint maximum, out uint number)
    {
        number = 0;
        int digits = 0;
        while (digits < text.Length && text[digits] is >= '0' and <= '9')
        {
            if (digits == MaximumDigits)
            {
                return false;
            }

            number = (number * 10) + (uint)(text[digits] - '0');
            digits++;
        }

        text = text[digits..];
        return digits > 0 && number <= maximum;
    }

    private static bool TakeSeparator(ref ReadOnlySpan<char> text, char separator)
    {
        if (text.IsEmpty || text[0] != separator)
        {
            return false;
        }

        text = text[1..];
        return true;
    }
}
