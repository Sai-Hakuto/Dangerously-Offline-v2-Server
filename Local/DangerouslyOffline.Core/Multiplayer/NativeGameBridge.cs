using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// Contract: docs/contracts/game-link/NativeGameBridge.md
public sealed unsafe class NativeGameBridge
    : IDisposable
{
    private const int SharedMagic=0x31474658,SoloMagic=0x32474658,Header=64;

    // Header fields (little-endian; every platform this runs on is little-endian).
    private const int MagicAt = 0, ModeAt = 4, AskedAt = 8, AskedLengthAt = 16, AnsweredAt = 24, AnsweredLengthAt = 32;
    private const int SharedMode = 0, SoloMode = 1;
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);

    private readonly object turn = new();
    private readonly object serving = new();   // TryRead/Reply use the view under it; Dispose releases the view under it
    private readonly int areaSize;
    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor window;
    private byte* start;   // cleared on Dispose under `serving`: the serving end never reads a released view
    private long asked;   // number of the newest request this end has sent
    private long taken;   // number of the newest request this end has handed out
    private bool severed; // a reply was missed or malformed in its length: the asking end is finished
    private bool closed;

    public bool RemoteSolo { get; }
    private NativeGameBridge(string path,int capacity,bool create,bool remoteSolo)
    {
        areaSize = capacity;
        long total = Header + 2L * capacity;
        using (var file = new FileStream(path, create ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            if (create) file.SetLength(total);
            else if (file.Length != total) throw new InvalidDataException("Game bridge size differs.");
            map = MemoryMappedFile.CreateFromFile(file, null, total, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            try
            {
                window = map.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            }
            catch
            {
                map.Dispose();
                throw;
            }
        }
        // From here on the mapping alone keeps the file; the handle above is closed.
        byte* origin = null;
        window.SafeMemoryMappedViewHandle.AcquirePointer(ref origin);
        start = origin + window.PointerOffset;

        if (create)
        {
            new Span<byte>(start, Header).Clear();
            Int32At(ModeAt) = remoteSolo ? SoloMode : SharedMode;
            Volatile.Write(ref Int32At(MagicAt), remoteSolo ? SoloMagic : SharedMagic);
        }
        int magic = Volatile.Read(ref Int32At(MagicAt)), mode = Int32At(ModeAt);
        bool shared = magic == SharedMagic && mode == SharedMode, solo = magic == SoloMagic && mode == SoloMode;
        if (!shared && !solo)
        {
            Release();
            throw new InvalidDataException("Game bridge version or mode differs.");
        }
        RemoteSolo = solo;
    }
    public static NativeGameBridge Create(string path,bool world=false,bool remoteSolo=false)=>new(path,world?512*1024:16*1024*1024,true,remoteSolo);
    public static NativeGameBridge Open(string path,bool world=false)=>new(path,world?512*1024:16*1024*1024,false,false);

    public GameLinkReply Call(
        GameLinkRequest request,
        TimeSpan? timeout = null)
    {
        lock (turn)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (severed) throw new IOException("Game bridge is disconnected.");
            byte[] document = JsonSerializer.SerializeToUtf8Bytes(request, GameLinkJson.Default.GameLinkRequest);
            if (document.Length > areaSize) throw new InvalidDataException("Game bridge request exceeds its bound.");

            // Bytes, then length, then the number: the peer looks at the number first.
            document.CopyTo(RequestArea);
            Int32At(AskedLengthAt) = document.Length;
            long mine = checked(asked + 1);
            asked = mine;
            Volatile.Write(ref Int64At(AskedAt), mine);

            TimeSpan limit = timeout ?? DefaultWait;
            long began = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref Int64At(AnsweredAt)) != mine)
            {
                if (Stopwatch.GetElapsedTime(began) > limit)
                {
                    severed = true;
                    throw new TimeoutException(AppText.Get("NativeGameBridge.Text359"));
                }
                Thread.Sleep(1);
            }

            int length = Int32At(AnsweredLengthAt);
            if (length < 1 || length > areaSize)
            {
                severed = true;
                throw new InvalidDataException("Game bridge reply exceeds its bound.");
            }
            return JsonSerializer.Deserialize(ReplyArea[..length], GameLinkJson.Default.GameLinkReply)
                ?? throw new InvalidDataException("Game bridge reply is empty.");
        }
    }

    public bool TryRead(
        out long id,
        out GameLinkRequest? request)
    {
        lock (serving) return TryReadServing(out id, out request);
    }

    private bool TryReadServing(
        out long id,
        out GameLinkRequest? request)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        request = null;
        id = Volatile.Read(ref Int64At(AskedAt));
        if (id == taken) return false;
        if (id != unchecked(taken + 1)) throw new InvalidDataException("Game bridge sequence differs.");
        int length = Int32At(AskedLengthAt);
        if (length < 1 || length > areaSize) throw new InvalidDataException("Game bridge request exceeds its bound.");
        request = JsonSerializer.Deserialize(RequestArea[..length], GameLinkJson.Default.GameLinkRequest)
            ?? throw new InvalidDataException("Game bridge request is empty.");
        taken = id;
        return true;
    }

    public void Reply(
        long id,
        GameLinkReply response)
    {
        lock (serving) ReplyServing(id, response);
    }

    private void ReplyServing(
        long id,
        GameLinkReply response)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (id != taken) throw new InvalidDataException("Game bridge reply correlation differs.");
        byte[] document = JsonSerializer.SerializeToUtf8Bytes(response, GameLinkJson.Default.GameLinkReply);
        if (document.Length > areaSize) throw new InvalidDataException("Game bridge response exceeds its bound.");
        document.CopyTo(ReplyArea);
        Int32At(AnsweredLengthAt) = document.Length;
        Volatile.Write(ref Int64At(AnsweredAt), id);
    }

    public void Dispose()
    {
        lock (turn)
        {
            if (closed) return;
            closed = true;
            lock (serving)
            {
                start = null;
                Release();
            }
        }
    }

    private Span<byte> RequestArea => new(start + Header, areaSize);
    private Span<byte> ReplyArea => new(start + Header + areaSize, areaSize);
    private ref int Int32At(int offset) => ref Unsafe.AsRef<int>(start + offset);
    private ref long Int64At(int offset) => ref Unsafe.AsRef<long>(start + offset);

    private void Release()
    {
        window.SafeMemoryMappedViewHandle.ReleasePointer();
        window.Dispose();
        map.Dispose();
    }
}
