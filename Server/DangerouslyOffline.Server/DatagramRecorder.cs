using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

/// <summary>Limits of one recorder; the environment gives megabytes and a file count, tests give small numbers.</summary>
internal sealed record DatagramRecorderOptions(long MaxFileBytes = DatagramRecorderOptions.DefaultFileMegabytes * 1024L * 1024L,
    int MaxFiles = DatagramRecorderOptions.DefaultFiles, int QueueCapacity = 65_536, long MaxQueuedBytes = 64L * 1024 * 1024)
{
    internal const int DefaultFileMegabytes = 64, DefaultFiles = 16;
    /// <summary>Test seam: runs on the writer task before it takes each record (a test holds the writer here to fill the queue).</summary>
    internal Action? WriterGate { get; init; }
}

/// <summary>
/// The TEST-only game datagram recorder (docs/PACKET-RECORDER-SPEC.md): the wire bytes of every datagram the game link tunnels, plus the
/// keys that decrypt them, as JSON Lines under {workspace}/recordings/datagrams. It exists only when EDO_RECORD_DATAGRAMS=1; otherwise the
/// host holds null. Callers never wait and never see an exception: records go through a bounded queue to one writer task, a full queue
/// drops the record and counts it, and any file fault ends recording for the run with one warning. Nothing recorded is ever logged.
/// </summary>
internal sealed class DatagramRecorder : IAsyncDisposable
{
    internal const string Variable = "EDO_RECORD_DATAGRAMS", FileMegabytesVariable = "EDO_RECORD_DATAGRAMS_MAX_MB", FilesVariable = "EDO_RECORD_DATAGRAMS_FILES";
    internal const string Format = "edo-datagrams/1", FilePrefix = "datagrams-", FileSuffix = ".jsonl";
    internal enum Direction : byte { In, Out, Route }
    /// <summary>Where an outgoing datagram came from: the answer to a received one, a due retransmission, or a peer's routed packet.</summary>
    internal enum Source : byte { None, Receive, Poll, Drain }
    private enum Kind : byte { Datagram, Keys, SessionOpen, SessionClose }
    private sealed class Entry
    {
        internal Kind Kind; internal Direction Direction; internal Source Source;
        internal ushort ClientPort, Port;
        internal long Mono, UtcTicks;
        internal ulong Session;
        internal string Account = "";
        internal byte[]? Bytes;
        internal string? Document;
    }
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1), ReportInterval = TimeSpan.FromMinutes(1), DrainLimit = TimeSpan.FromSeconds(5);
    private readonly string folder, runStamp;
    private readonly DatagramRecorderOptions options;
    private readonly Channel<Entry> queue;
    private readonly Task writer;
    /// <summary>The log of the moment the recorder was made: the server clears the ambient reference before it disposes the host, and the
    /// last report is written after that.</summary>
    private readonly OfflineDiagnosticLog? log = OfflineDiagnostics.Current;
    private readonly ArrayBufferWriter<byte> line = new(4096);
    /// <summary>The keys of the sessions that are open, written again at the head of every later file so each file decodes on its own.</summary>
    private readonly Dictionary<ulong, Entry> openKeys = [];
    private FileStream? file;
    private string fileName = "";
    private long queuedBytes, dropped, reportedDropped, sequence, written, reportedWritten, fileBytes, lastFlush, lastReport;
    private int part, recordsInFile, disposing;
    private bool dirty;
    /// <summary>The time of the record being written; the records the writer adds on its own (file header, repeated keys, dropped) carry it too,
    /// so the times in a file never run backwards.</summary>
    private long stampMono, stampUtc;
    private volatile bool disabled, abandon;

    /// <summary>Datagrams lost because the queue was full (or recording had ended).</summary>
    internal long Dropped => Interlocked.Read(ref dropped);
    /// <summary>False once a file fault ended recording for this run.</summary>
    internal bool Active => !disabled;
    internal string Folder => folder;

    private DatagramRecorder(string folder, DatagramRecorderOptions options)
    {
        this.folder = folder; this.options = options;
        runStamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(options.QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        lastFlush = lastReport = Stopwatch.GetTimestamp();
        writer = Task.Run(WriteAsync);
    }

    /// <summary>The recorder the environment asks for; null (nothing created, nothing written) unless EDO_RECORD_DATAGRAMS is 1.</summary>
    internal static DatagramRecorder? FromEnvironment(string workspace) => FromSettings(workspace, Environment.GetEnvironmentVariable(Variable),
        Environment.GetEnvironmentVariable(FileMegabytesVariable), Environment.GetEnvironmentVariable(FilesVariable));

    internal static DatagramRecorder? FromSettings(string workspace, string? enabled, string? fileMegabytes, string? files)
    {
        if (enabled?.Trim() != "1") return null;
        var megabytes = int.TryParse(fileMegabytes, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size is >= 1 and <= 1024 ? size : DatagramRecorderOptions.DefaultFileMegabytes;
        var count = int.TryParse(files, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 64 ? number : DatagramRecorderOptions.DefaultFiles;
        var recorder = Create(workspace, new(megabytes * 1024L * 1024L, count));
        if (recorder is not null)
            OfflineDiagnostics.Current?.Write("warning", "online.recorder", "recorder.started", "Game datagram recording is on (test servers only).",
                new Dictionary<string, string?> { ["fileMegabytes"] = megabytes.ToString(CultureInfo.InvariantCulture), ["files"] = count.ToString(CultureInfo.InvariantCulture) });
        return recorder;
    }

    /// <summary>Prepares {workspace}/recordings/datagrams (owner-only on Unix, never through a link) and starts the writer; null with one warning when that fails.</summary>
    internal static DatagramRecorder? Create(string workspace, DatagramRecorderOptions options)
    {
        try
        {
            if (options.MaxFileBytes < 1 || options.MaxFiles < 1 || options.QueueCapacity < 1) throw new ArgumentOutOfRangeException(nameof(options));
            if (!Directory.Exists(workspace)) throw new DirectoryNotFoundException("The workspace folder does not exist.");
            var recordings = Path.Combine(Path.GetFullPath(workspace), "recordings");
            var target = Path.Combine(recordings, "datagrams");
            foreach (var path in new[] { recordings, target })
            {
                var entry = new DirectoryInfo(path);
                if (entry.LinkTarget is not null || File.Exists(path)) throw new IOException("The recordings folder is not a real directory.");
                if (!entry.Exists)
                {
                    if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
                    else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    entry.Refresh();
                }
                if (!entry.Exists || (entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("The recordings folder is not a real directory.");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return new DatagramRecorder(target, options);
        }
        catch (Exception error)
        {
            Warn(OfflineDiagnostics.Current, "recorder.unavailable", "Game datagram recording could not start; nothing is recorded in this run.", error);
            return null;
        }
    }

    // ---------------------------------------------------------------- callers (the game link): never wait, never throw

    /// <summary>Queues one datagram; the payload is copied here because callers reuse or clear their buffers.</summary>
    internal void Datagram(ulong session, string account, Direction direction, Source source, ushort clientPort, ushort port, ReadOnlySpan<byte> payload)
    {
        if (disabled) return;
        try
        {
            Enqueue(new Entry { Kind = Kind.Datagram, Direction = direction, Source = source, ClientPort = clientPort, Port = port, Session = session,
                Account = account, Bytes = payload.ToArray(), Mono = Stopwatch.GetTimestamp(), UtcTicks = DateTime.UtcNow.Ticks });
        }
        catch (Exception) { Interlocked.Increment(ref dropped); }
    }
    internal void Datagram(OnlineGameLease lease, Direction direction, Source source, ushort clientPort, ushort port, ReadOnlySpan<byte> payload) =>
        Datagram(lease.RunId, lease.AccountId, direction, source, clientPort, port, payload);

    /// <summary>Queues the session's keys from the directory document its world hands the client. False while the document does not exist yet
    /// (before the game's user login), so the caller asks again with the next exchange.</summary>
    internal bool Keys(OnlineGameLease lease, OfflineGameData data)
    {
        if (disabled) return true;
        try { return data.DatagramDirectoryDocument() is { } document && Keys(lease.RunId, lease.AccountId, document); }
        catch (Exception) { return false; }
    }
    internal bool Keys(ulong session, string account, string directoryDocument)
    {
        if (disabled) return true;
        try
        {
            return Enqueue(new Entry { Kind = Kind.Keys, Session = session, Account = account, Document = directoryDocument,
                Mono = Stopwatch.GetTimestamp(), UtcTicks = DateTime.UtcNow.Ticks });
        }
        catch (Exception) { return false; }
    }

    /// <summary>Queues a session marker: true when the session opens, false when it closes.</summary>
    internal void Session(OnlineGameLease lease, bool opened)
    {
        if (disabled) return;
        try
        {
            Enqueue(new Entry { Kind = opened ? Kind.SessionOpen : Kind.SessionClose, Session = lease.RunId, Account = lease.AccountId,
                Mono = Stopwatch.GetTimestamp(), UtcTicks = DateTime.UtcNow.Ticks });
        }
        catch (Exception) { }
    }

    private bool Enqueue(Entry entry)
    {
        var size = entry.Bytes?.Length ?? 0;
        if (Interlocked.Read(ref queuedBytes) + size > options.MaxQueuedBytes) { Interlocked.Increment(ref dropped); return false; }
        Interlocked.Add(ref queuedBytes, size);
        if (queue.Writer.TryWrite(entry)) return true;
        Interlocked.Add(ref queuedBytes, -size);
        Interlocked.Increment(ref dropped);
        return false;
    }

    // ---------------------------------------------------------------- the writer task

    private async Task WriteAsync()
    {
        try
        {
            var reader = queue.Reader;
            while (!abandon)
            {
                while (!abandon && reader.TryRead(out var entry))
                {
                    options.WriterGate?.Invoke();
                    Interlocked.Add(ref queuedBytes, -(entry.Bytes?.Length ?? 0));
                    Write(entry);
                    if (Stopwatch.GetElapsedTime(lastFlush) >= FlushInterval) Flush();
                    Report(false);
                }
                var more = reader.WaitToReadAsync().AsTask();
                while (!more.IsCompleted && !abandon)
                {
                    await Task.WhenAny(more, Task.Delay(FlushInterval)).ConfigureAwait(false);
                    if (dirty) Flush();
                    Report(false);
                }
                if (abandon || !await more.ConfigureAwait(false)) break;
            }
            (stampMono, stampUtc) = (Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks);
            NoteDropped();
        }
        catch (Exception error)
        {
            disabled = true;
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out _)) { }
            Interlocked.Exchange(ref queuedBytes, 0);
            Warn(log, "recorder.failed", "Game datagram recording stopped after a file fault; nothing more is recorded in this run.", error);
        }
        finally
        {
            try { file?.Flush(); } catch (Exception) { }
            try { file?.Dispose(); } catch (Exception) { }
            file = null;
            Report(true);
        }
    }

    private void Write(Entry entry)
    {
        if (entry.Kind == Kind.Keys && openKeys.TryGetValue(entry.Session, out var known) && known.Document == entry.Document) return;   // unchanged
        (stampMono, stampUtc) = (entry.Mono, entry.UtcTicks);
        NoteDropped();
        // An upper bound of the line, so a file never grows past its limit.
        var estimate = 320 + entry.Account.Length * 6 + ((entry.Bytes?.Length ?? 0) + 2) / 3 * 4 + (entry.Document?.Length ?? 0) * 6;
        if (file is null || recordsInFile > 0 && fileBytes + estimate > options.MaxFileBytes) OpenNextFile();
        switch (entry.Kind)
        {
            case Kind.Keys: openKeys[entry.Session] = entry; WriteKeys(entry, false); break;
            case Kind.SessionOpen: WriteSession(entry, "open"); break;
            case Kind.SessionClose: openKeys.Remove(entry.Session); WriteSession(entry, "close"); break;
            default: WriteDatagram(entry); break;
        }
        recordsInFile++;
    }

    /// <summary>A "dropped" record whenever the count of lost datagrams moved, so a reader knows where the stream has holes.</summary>
    private void NoteDropped()
    {
        var total = Interlocked.Read(ref dropped);
        if (total == reportedDropped || disabled) return;
        if (file is null) OpenNextFile();
        reportedDropped = total;
        using (var json = Begin("dropped", stampMono, stampUtc)) { json.WriteNumber("total", total); json.WriteEndObject(); }
        Commit();
    }

    private void OpenNextFile()
    {
        if (file is not null) { file.Flush(); file.Dispose(); file = null; }
        // The limit counts every recording in the folder, earlier runs included; the oldest go first.
        var existing = Directory.GetFiles(folder, FilePrefix + "*" + FileSuffix).Order(StringComparer.Ordinal).ToList();
        while (existing.Count >= options.MaxFiles) { File.Delete(existing[0]); existing.RemoveAt(0); }
        part++;
        fileName = FilePrefix + runStamp + "-" + part.ToString("0000", CultureInfo.InvariantCulture) + FileSuffix;
        var open = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read, BufferSize = 1 << 16 };
        if (!OperatingSystem.IsWindows()) open.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        file = new FileStream(Path.Combine(folder, fileName), open);
        fileBytes = 0; recordsInFile = 0;
        using (var json = Begin("file", stampMono, stampUtc))
        {
            json.WriteString("format", Format);
            json.WriteNumber("freq", Stopwatch.Frequency);
            json.WriteNumber("pid", Environment.ProcessId);
            json.WriteNumber("part", part);
            json.WriteEndObject();
        }
        Commit();
        foreach (var keys in openKeys.Values) WriteKeys(keys, true);
    }

    /// <summary>Starts a line with the members every record has: seq, kind, utc, mono.</summary>
    private Utf8JsonWriter Begin(string kind, long mono, long utcTicks)
    {
        line.Clear();
        var json = new Utf8JsonWriter(line);
        json.WriteStartObject();
        json.WriteNumber("seq", ++sequence);
        json.WriteString("kind", kind);
        json.WriteString("utc", new DateTime(utcTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        json.WriteNumber("mono", mono);
        return json;
    }

    private void Commit()
    {
        line.Write("\n"u8);
        file!.Write(line.WrittenSpan);
        fileBytes += line.WrittenCount; written++; dirty = true;
    }

    private void WriteDatagram(Entry entry)
    {
        using (var json = Begin("datagram", entry.Mono, entry.UtcTicks))
        {
            json.WriteString("session", entry.Session.ToString(CultureInfo.InvariantCulture));
            json.WriteString("account", entry.Account);
            json.WriteString("dir", entry.Direction switch { Direction.In => "in", Direction.Out => "out", _ => "route" });
            if (entry.Source != Source.None) json.WriteString("via", entry.Source switch { Source.Receive => "receive", Source.Poll => "poll", _ => "drain" });
            json.WriteNumber("clientPort", entry.ClientPort);
            json.WriteNumber("port", entry.Port);
            json.WriteBase64String("bytes", entry.Bytes);
            json.WriteEndObject();
        }
        Commit();
    }

    private void WriteSession(Entry entry, string what)
    {
        using (var json = Begin("session", entry.Mono, entry.UtcTicks))
        {
            json.WriteString("event", what);
            json.WriteString("session", entry.Session.ToString(CultureInfo.InvariantCulture));
            json.WriteString("account", entry.Account);
            json.WriteEndObject();
        }
        Commit();
    }

    private sealed record RoleKeys(string Role, int Id, int Port, string RunId, string Key, string Connection);

    private void WriteKeys(Entry entry, bool repeat)
    {
        // The document is read whole first: a shape this code does not know is stored as it is instead of a half-written record.
        List<RoleKeys>? roles = null;
        try
        {
            using var document = JsonDocument.Parse(entry.Document!);
            var read = new List<RoleKeys>();
            foreach (var (member, role) in new[] { ("servers", "primary"), ("missionsservers", "missions") })
                foreach (var server in document.RootElement.GetProperty(member).EnumerateArray())
                {
                    var connection = server.GetProperty("connectionDetails").GetString()!;
                    read.Add(new(role, server.GetProperty("id").GetInt32(), PortOf(connection), server.GetProperty("runId").GetString()!,
                        server.GetProperty("encryptionKey").GetString()!, connection));
                }
            roles = read;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or NullReferenceException) { }
        using (var json = Begin("keys", repeat ? stampMono : entry.Mono, repeat ? stampUtc : entry.UtcTicks))
        {
            json.WriteString("session", entry.Session.ToString(CultureInfo.InvariantCulture));
            json.WriteString("account", entry.Account);
            json.WriteString("clientRunId", entry.Session.ToString(CultureInfo.InvariantCulture));
            if (repeat) json.WriteBoolean("repeat", true);
            if (roles is null) json.WriteString("directory", entry.Document);
            else
            {
                json.WriteStartArray("roles");
                foreach (var role in roles)
                {
                    json.WriteStartObject();
                    json.WriteString("role", role.Role);
                    json.WriteNumber("id", role.Id);
                    json.WriteNumber("port", role.Port);
                    json.WriteString("runId", role.RunId);
                    json.WriteString("key", role.Key);
                    json.WriteString("connectionDetails", role.Connection);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        Commit();
    }

    /// <summary>The port of "IP4:127.0.0.1:46001,1360"; 0 when the text has another shape.</summary>
    private static int PortOf(string connection)
    {
        var colon = connection.LastIndexOf(':');
        var comma = connection.IndexOf(',', colon + 1);
        return colon >= 0 && ushort.TryParse(comma < 0 ? connection.AsSpan(colon + 1) : connection.AsSpan(colon + 1, comma - colon - 1),
            NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0;
    }

    private void Flush()
    {
        file?.Flush();
        dirty = false; lastFlush = Stopwatch.GetTimestamp();
    }

    /// <summary>Counts and the file name only, once a minute while something happened and once at the end. Never a byte of a recording.</summary>
    private void Report(bool final)
    {
        try
        {
            if (!final && Stopwatch.GetElapsedTime(lastReport) < ReportInterval) return;
            lastReport = Stopwatch.GetTimestamp();
            var lost = Interlocked.Read(ref dropped);
            if (!final && written == reportedWritten && lost == reportedDroppedInLog) return;
            reportedWritten = written; reportedDroppedInLog = lost;
            log?.Write(lost > 0 ? "warning" : "info", "online.recorder", final ? "recorder.stopped" : "recorder.status",
                final ? "Game datagram recording ended." : "Game datagram recording is running.",
                new Dictionary<string, string?> { ["records"] = written.ToString(CultureInfo.InvariantCulture), ["dropped"] = lost.ToString(CultureInfo.InvariantCulture),
                    ["files"] = part.ToString(CultureInfo.InvariantCulture), ["file"] = fileName });
        }
        catch (Exception) { }
    }
    private long reportedDroppedInLog;

    private static void Warn(OfflineDiagnosticLog? log, string code, string message, Exception error)
    {
        // The exception's type only: its message can carry a path, and nothing of a recording is in it either way.
        try { log?.Write("warning", "online.recorder", code, message, new Dictionary<string, string?> { ["error"] = error.GetType().Name }); }
        catch (Exception) { }
    }

    /// <summary>Lets the writer finish what is queued (at most five seconds), then closes the file.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) != 0) return;
        queue.Writer.TryComplete();
        try { await writer.WaitAsync(DrainLimit).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Give up on the rest: the writer stops at its next record and closes the file itself.
            disabled = true; abandon = true;
        }
        catch (Exception) { }
    }
}
