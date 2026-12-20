namespace DangerouslyOffline.Client;

/// <summary>Reader contract for the system tree adapter.</summary>
public delegate bool NativeMemoryReader(ulong address, Span<byte> destination);
