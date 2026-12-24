using System.Buffers.Binary;
using System.Text;

namespace DangerouslyOffline.Client;

/// <summary>One device open that the game's DirectInput was refused inside its container (docs/v2/GAME-CONTROLLERS.md).</summary>
public readonly record struct GameInputRequest(string Path, uint Access, uint Share, uint Disposition, uint Flags);

/// <summary>
/// The fixed-size messages between the runtime in the game and the process that owns the game, and the rules for what may be asked.
/// The game side is not trusted: every rule is applied by the owner before anything is opened.
/// </summary>
public static class GameInputProtocol
{
    public const int MaximumPathUnits = 512;
    public const int RequestBytes = 20 + MaximumPathUnits * 2;
    public const int ReplyBytes = 12;
    public const uint AccessDenied = 5;

    private const string DevicePrefix = @"\\?\hid#";
    private const string HidInterface = "#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareReadWrite = 3, OpenExisting = 3, Overlapped = 0x40000000;
    private const ushort GenericDesktopPage = 1, SimulationPage = 2;

    /// <summary>A device interface path of the HID class, and nothing else a file name could mean.</summary>
    public static bool IsHidDevice(string? path)
        => path is not null && path.Length < MaximumPathUnits && path.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(HidInterface, StringComparison.OrdinalIgnoreCase)
            && path.AsSpan(DevicePrefix.Length).IndexOfAny('\\', '/', '\0') < 0;

    /// <summary>Only the way DirectInput opens a device: read and write of an existing one, optionally overlapped.</summary>
    public static bool IsAllowed(GameInputRequest request)
        => IsHidDevice(request.Path) && (request.Access & ~(GenericRead | GenericWrite)) == 0 && (request.Share & ~ShareReadWrite) == 0
            && request.Disposition == OpenExisting && (request.Flags & ~Overlapped) == 0;

    /// <summary>Joystick, gamepad and multi-axis controller, and the simulation controls (some throttles and pedals). Never a keyboard, a mouse
    /// or a vendor-defined device.</summary>
    public static bool IsGameController(ushort usagePage, ushort usage)
        => usagePage == GenericDesktopPage ? usage is 4 or 5 or 8 : usagePage == SimulationPage && usage != 0;

    /// <summary>The vendor and product part of a device path for the log: the rest may hold a serial number.</summary>
    public static string Model(string path)
    {
        var start = path.IndexOf("vid_", StringComparison.OrdinalIgnoreCase);
        return start >= 0 && path.Length >= start + 17 && path.AsSpan(start + 8, 5).Equals("&pid_", StringComparison.OrdinalIgnoreCase)
            ? path.Substring(start, 17).ToLowerInvariant() : "unknown";
    }

    public static void Write(GameInputRequest request, Span<byte> message)
    {
        if (message.Length != RequestBytes || request.Path.Length >= MaximumPathUnits) throw new ArgumentException("The device request does not fit.");
        message.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(message, request.Access);
        BinaryPrimitives.WriteUInt32LittleEndian(message[4..], request.Share);
        BinaryPrimitives.WriteUInt32LittleEndian(message[8..], request.Disposition);
        BinaryPrimitives.WriteUInt32LittleEndian(message[12..], request.Flags);
        BinaryPrimitives.WriteInt32LittleEndian(message[16..], request.Path.Length);
        Encoding.Unicode.GetBytes(request.Path, message[20..]);
    }

    /// <summary>The request, or false for a length no writer of this protocol produces.</summary>
    public static bool TryRead(ReadOnlySpan<byte> message, out GameInputRequest request)
    {
        request = default;
        if (message.Length != RequestBytes) return false;
        var length = BinaryPrimitives.ReadInt32LittleEndian(message[16..]);
        if (length is <= 0 or >= MaximumPathUnits) return false;
        request = new(Encoding.Unicode.GetString(message.Slice(20, length * 2)), BinaryPrimitives.ReadUInt32LittleEndian(message),
            BinaryPrimitives.ReadUInt32LittleEndian(message[4..]), BinaryPrimitives.ReadUInt32LittleEndian(message[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(message[12..]));
        return true;
    }

    public static void WriteReply(uint error, long handle, Span<byte> message)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(message, error);
        BinaryPrimitives.WriteInt64LittleEndian(message[4..], error == 0 ? handle : 0);
    }

    public static (uint Error, long Handle) ReadReply(ReadOnlySpan<byte> message)
        => (BinaryPrimitives.ReadUInt32LittleEndian(message), BinaryPrimitives.ReadInt64LittleEndian(message[4..]));
}
