namespace DangerouslyOffline.Core;

// The game's data requests as the in-game hooks see them. Contract: docs/contracts/game-link/NativeGameInterfaces.md
public interface INativeGameData
    : IAsyncDisposable
{
    Task<NativeDataReply> InvokeAsync(
        string method,
        string operation,
        IReadOnlyDictionary<string, string> fields,
        byte[] body);
    INativeWorldAuthority World
    {
        get;
    }
}

// Where the game's datagrams go and come from.
public interface INativeWorldAuthority
{
    bool CanRoute(
        ushort port);
    IReadOnlyList<OfflineLocalPacket> Receive(
        ushort clientPort,
        ushort targetPort,
        ReadOnlySpan<byte> packet);
    IReadOnlyList<OfflineLocalPacket> Poll(
        ushort clientPort);
    Action<string>? Diagnostic
    {
        get;
        set;
    }
}
