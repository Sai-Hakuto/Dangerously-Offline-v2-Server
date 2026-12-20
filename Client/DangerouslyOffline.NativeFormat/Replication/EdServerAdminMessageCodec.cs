using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.NativeFormat.Replication;

public enum EdServerAdminLetter : byte { StartServerAdmin = 26, ServerAdminReady = 27 }

/// <summary>
/// The four credential strings of letter 26 and its flag; owns its copies and shows only their lengths.
/// Contract: docs/contracts/protocol/EdServerAdminMessageCodec.md.
/// </summary>
[JsonConverter(typeof(EdServerStartServerAdminJsonConverter))]
public sealed class EdServerStartServerAdmin : IDisposable
{
    // In wire order: machine identifier, machine token, authentication token, alternate authentication bytes.
    private const int MachineId = 0, MachineToken = 1, AuthToken = 2, Alternate = 3;
    internal const int CredentialCount = 4;

    private readonly byte[][] credentials;
    private readonly Lock gate = new();
    private bool wiped;

    public bool Missions { get; }
    public int MachineIdLength => LengthOf(MachineId);
    public int MachineTokenLength => LengthOf(MachineToken);
    public int AuthTokenLength => LengthOf(AuthToken);
    public int NeutralAlternateAuthenticationBytesLength => LengthOf(Alternate);

    public EdServerStartServerAdmin(ReadOnlySpan<byte> machineId, ReadOnlySpan<byte> machineToken,
        ReadOnlySpan<byte> authToken, ReadOnlySpan<byte> neutralAlternateAuthenticationBytes, bool missions)
    {
        var longest = Math.Max(Math.Max(machineId.Length, machineToken.Length), Math.Max(authToken.Length, neutralAlternateAuthenticationBytes.Length));
        // One parameter name for all four: the contract pins it.
        if (longest > EdServerAdminMessageCodec.HardMaximumCredentialBytes)
            throw new ArgumentOutOfRangeException(nameof(machineId), "A credential exceeds the local allocation ceiling.");
        credentials = [machineId.ToArray(), machineToken.ToArray(), authToken.ToArray(), neutralAlternateAuthenticationBytes.ToArray()];
        Missions = missions;
    }

    // For the reader of the codec: takes over four arrays nobody else holds, without copying them again.
    private EdServerStartServerAdmin(byte[][] owned, bool missions)
    {
        credentials = owned;
        Missions = missions;
    }

    internal static EdServerStartServerAdmin Adopt(byte[][] owned, bool missions) => new(owned, missions);

    public byte[] CopyMachineIdBytes() => CopyOf(MachineId);
    public byte[] CopyMachineTokenBytes() => CopyOf(MachineToken);
    public byte[] CopyAuthTokenBytes() => CopyOf(AuthToken);
    public byte[] CopyNeutralAlternateAuthenticationBytes() => CopyOf(Alternate);

    /// <summary>All four strings as they are at one moment, for the writers of the codec. The caller wipes the copies.</summary>
    internal byte[][] CopyAll()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(wiped, this);
            var copies = new byte[CredentialCount][];
            for (var i = 0; i < copies.Length; i++) copies[i] = credentials[i].AsSpan().ToArray();
            return copies;
        }
    }

    public override string ToString() => $"EdServerStartServerAdmin {{ Credentials = [redacted], Missions = {Missions} }}";

    public void Dispose()
    {
        lock (gate)
        {
            if (wiped) return;
            foreach (var credential in credentials) CryptographicOperations.ZeroMemory(credential);
            wiped = true;
        }
    }

    private int LengthOf(int which)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(wiped, this);
            return credentials[which].Length;
        }
    }

    private byte[] CopyOf(int which)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(wiped, this);
            return credentials[which].AsSpan().ToArray();
        }
    }
}

/// <summary>JSON for diagnostics: lengths and the flag only. Contract: docs/contracts/protocol/EdServerAdminMessageCodec.md.</summary>
public sealed class EdServerStartServerAdminJsonConverter : JsonConverter<EdServerStartServerAdmin>
{
    public override EdServerStartServerAdmin Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("Server-admin credentials require the bounded native binary codec.");

    // Written member by member, so no serializer has to look into the class.
    public override void Write(Utf8JsonWriter writer, EdServerStartServerAdmin value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("machineIdLength", value.MachineIdLength);
        writer.WriteNumber("machineTokenLength", value.MachineTokenLength);
        writer.WriteNumber("authTokenLength", value.AuthTokenLength);
        writer.WriteNumber("neutralAlternateAuthenticationBytesLength", value.NeutralAlternateAuthenticationBytesLength);
        writer.WriteBoolean("missions", value.Missions);
        writer.WriteEndObject();
    }
}

/// <summary>Letter 27: a 64-bit session number and a flag, carried as they are.</summary>
public readonly record struct EdServerServerAdminReady(ulong SessionId, bool Missions)
{
    public override string ToString() => $"EdServerServerAdminReady {{ SessionId = [redacted], Missions = {Missions} }}";
}

/// <summary>The bodies of letters 26 and 27. Contract: docs/contracts/protocol/EdServerAdminMessageCodec.md.</summary>
public static class EdServerAdminMessageCodec
{
    public const int DefaultMaximumCredentialBytes = 4096;
    public const int HardMaximumCredentialBytes = 65536;
    public const int DefaultMaximumBodyBytes = 4 * DefaultMaximumCredentialBytes + 17;
    public const int HardMaximumBodyBytes = 4 * HardMaximumCredentialBytes + 17;
    public const int MinimumStartBodyBits = 129;
    public const int ReadyBodyBits = 65;

    public static EdServerStartServerAdmin ReadStartBody(ReadOnlySpan<byte> bytes, ref int bitOffset,
        int maximumCredentialBytes = DefaultMaximumCredentialBytes, int maximumBodyBytes = DefaultMaximumBodyBytes)
    {
        CheckLimits(maximumCredentialBytes, maximumBodyBytes);
        var at = bitOffset;
        // First pass: only measure. Each credential is judged completely before the next length is read.
        Span<int> lengths = stackalloc int[EdServerStartServerAdmin.CredentialCount];
        Span<int> places = stackalloc int[EdServerStartServerAdmin.CredentialCount];
        var bodyBytes = EmptyBodyBytes;
        for (var i = 0; i < lengths.Length; i++)
        {
            NeedRoom(bytes.Length, at, LengthBits);
            var length = NativeBitRow.Take(bytes, ref at, LengthBits);
            if (length > (ulong)maximumCredentialBytes) throw new InvalidDataException("A native credential exceeds the configured local bound.");
            bodyBytes += (int)length;
            if (bodyBytes > maximumBodyBytes) throw new InvalidDataException("The native body exceeds the configured local byte bound.");
            NeedRoom(bytes.Length, at, 8 * (int)length);
            lengths[i] = (int)length;
            places[i] = at;
            at += 8 * (int)length;
        }
        NeedRoom(bytes.Length, at, 1);
        var missions = NativeBitRow.Take(bytes, ref at, 1) != 0;

        // Second pass: the whole body is in order, so the copies can be made.
        var credentials = new byte[lengths.Length][];
        try
        {
            for (var i = 0; i < credentials.Length; i++)
            {
                credentials[i] = new byte[lengths[i]];
                var from = places[i];
                NativeBitRow.TakeRun(bytes, ref from, credentials[i], 8 * lengths[i]);
            }
        }
        catch
        {
            // A copy that cannot be finished leaves no credential bytes behind in the ones already made.
            foreach (var made in credentials)
                if (made is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(made);
            throw;
        }
        bitOffset = at;
        return EdServerStartServerAdmin.Adopt(credentials, missions);
    }

    public static int GetStartBodyBitLength(EdServerStartServerAdmin message,
        int maximumCredentialBytes = DefaultMaximumCredentialBytes, int maximumBodyBytes = DefaultMaximumBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckLimits(maximumCredentialBytes, maximumBodyBytes);
        var snapshot = message.CopyAll();
        try { return BodyBits(snapshot, maximumCredentialBytes, maximumBodyBytes); }
        finally { Wipe(snapshot); }
    }

    public static void WriteStartBody(Span<byte> bytes, ref int bitOffset, EdServerStartServerAdmin message,
        int maximumCredentialBytes = DefaultMaximumCredentialBytes, int maximumBodyBytes = DefaultMaximumBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckLimits(maximumCredentialBytes, maximumBodyBytes);
        // A disposed message is reported here, before the bounds and before the room.
        var snapshot = message.CopyAll();
        try
        {
            var bits = BodyBits(snapshot, maximumCredentialBytes, maximumBodyBytes);
            var at = bitOffset;
            NeedRoom(bytes.Length, at, bits);
            foreach (var credential in snapshot)
            {
                NativeBitRow.Put(bytes, ref at, (ulong)credential.Length, LengthBits);
                NativeBitRow.PutRun(bytes, ref at, credential, 8 * credential.Length);
            }
            NativeBitRow.Put(bytes, ref at, message.Missions ? 1UL : 0UL, 1);
            bitOffset = at;
        }
        finally { Wipe(snapshot); }
    }

    public static EdServerServerAdminReady ReadReadyBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        NeedRoom(bytes.Length, bitOffset, ReadyBodyBits);
        var session = NativeBitRow.Take(bytes, ref bitOffset, SessionBits);
        return new EdServerServerAdminReady(session, NativeBitRow.Take(bytes, ref bitOffset, 1) != 0);
    }

    public static void WriteReadyBody(Span<byte> bytes, ref int bitOffset, EdServerServerAdminReady message)
    {
        NeedRoom(bytes.Length, bitOffset, ReadyBodyBits);
        NativeBitRow.Put(bytes, ref bitOffset, message.SessionId, SessionBits);
        NativeBitRow.Put(bytes, ref bitOffset, message.Missions ? 1UL : 0UL, 1);
    }

    private const int LengthBits = 32, SessionBits = 64;
    // Four length fields and the flag, rounded up: the size in bytes of a body without credential bytes.
    private const int EmptyBodyBytes = 17;

    private static void CheckLimits(int maximumCredentialBytes, int maximumBodyBytes)
    {
        if (maximumCredentialBytes < 0 || maximumCredentialBytes > HardMaximumCredentialBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumCredentialBytes));
        if (maximumBodyBytes < EmptyBodyBytes || maximumBodyBytes > HardMaximumBodyBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBodyBytes));
    }

    // Also refuses a position that would leave the range of an int behind the field.
    private static void NeedRoom(int byteLength, int at, int bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits) || (long)at + bits > int.MaxValue)
            throw new InvalidDataException("Native server-admin body is truncated or has an invalid bit offset.");
    }

    // The size of the body a snapshot gives, after the two bounds of the caller. "snapshot" as parameter name is pinned by the contract.
    private static int BodyBits(byte[][] snapshot, int maximumCredentialBytes, int maximumBodyBytes)
    {
        var total = 0;
        foreach (var credential in snapshot)
        {
            if (credential.Length > maximumCredentialBytes)
                throw new ArgumentOutOfRangeException(nameof(snapshot), "A credential exceeds the configured local bound.");
            total += credential.Length;
        }
        if (EmptyBodyBytes + total > maximumBodyBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBodyBytes), "The body exceeds the configured local byte bound.");
        return MinimumStartBodyBits + 8 * total;
    }

    private static void Wipe(byte[][] snapshot)
    {
        foreach (var credential in snapshot) CryptographicOperations.ZeroMemory(credential);
    }
}
