using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Client;

// Append-only local diagnostics: one JSON object per line in numbered segment files. Every value written is a
// string or number chosen here (no object is ever serialized), text is scrubbed of registered secrets and of
// long hexadecimal or encoded runs, and very frequent per-packet debug events are folded into summary rows.
public sealed class OfflineDiagnosticLog : IDisposable {
    public const string PacketLoggingVariable = "EDO_LOG_PACKETS";

    private const int MessageLimit = 16 * 1024;
    private const int FieldLimit = 4 * 1024;
    private const int DetailLimit = 128 * 1024;
    private const int ShortestSecret = 4;
    private const int LongestSecret = 8192;
    private const int MostSecrets = 256;
    private const int HexRunThreshold = 32;
    private const int EncodedRunThreshold = 64;
    private const string Redacted = "[redacted]";
    private const string SummaryEvent = "packets.summary";
    private const string SummaryMessage = "Aggregated per-packet events (EDO_LOG_PACKETS=full logs each one).";

    private static readonly string[] SensitiveKeyParts =
        ["password", "token", "secret", "authorization", "cookie", "nonce", "encryptionkey", "ticket"];
    private static readonly HashSet<string> PacketComponents = new(StringComparer.Ordinal)
        { "native.channel", "protocol.datagram", "protocol.session" };
    private static readonly HashSet<string> PacketEvents = new(StringComparer.Ordinal)
        { "datagram.reply", "receive.deliver.begin", "receive.deliver.complete", "session.receive", "operation.begin", "operation.end" };
    private static readonly UTF8Encoding Utf8NoMark = new(false);

    private readonly Lock sync = new();
    private readonly string folder;
    private readonly string baseName;
    private readonly string run;
    private readonly long segmentLimit;
    private readonly TimeSpan summaryEvery;
    private readonly AsyncLocal<Scope?> flowOperation = new();
    private readonly List<string> secrets = [];
    private readonly Dictionary<PacketKey, PacketTally> tallies = [];
    private readonly ArrayBufferWriter<byte> rowBuffer = new(1024);

    private FileStream segment;
    private int segmentNumber;
    private long segmentLength;
    private long rowsWritten;
    private long operationsStarted;
    private long failureCount;
    private long windowStartedAt;
    private bool closed;

    public OfflineDiagnosticLog(string directory, string name, string runId, long segmentBytes = 16 * 1024 * 1024,
        bool? fullPacketLogging = null, TimeSpan? packetSummaryInterval = null) {
        if (!UsableName(name)) throw new ArgumentException("Invalid diagnostic file name.", nameof(name));
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentBytes, 1024);
        var interval = packetSummaryInterval ?? TimeSpan.FromSeconds(10);
        if (interval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(packetSummaryInterval));

        folder = Path.GetFullPath(directory);
        baseName = name;
        run = runId;
        segmentLimit = segmentBytes;
        summaryEvery = interval;
        FullPacketLogging = fullPacketLogging
            ?? string.Equals(Environment.GetEnvironmentVariable(PacketLoggingVariable), "full", StringComparison.OrdinalIgnoreCase);

        Directory.CreateDirectory(folder);
        FirstFile = SegmentPath(0);
        segment = CreateSegment(0);
        windowStartedAt = Stopwatch.GetTimestamp();
    }

    public long WriteFailures => Volatile.Read(ref failureCount);
    public string LastWriteFailure { get; private set; } = string.Empty;
    public string? CurrentTraceId => flowOperation.Value?.Trace;
    public string? CurrentOperationId => flowOperation.Value?.Id;
    public string FirstFile { get; }
    public bool FullPacketLogging { get; }

    // Writes the pending per-packet summaries now and starts a new counting window.
    public void FlushPacketSummaries() {
        lock (sync) {
            if (closed) return;
            Guarded(WriteSummaries);
        }
    }

    // Makes a value unprintable: every later row has it replaced. Too short, too long or surplus values are ignored.
    public void RegisterSecret(string value) {
        if (value is null || value.Length < ShortestSecret || value.Length > LongestSecret) return;
        lock (sync) {
            if (closed || secrets.Count >= MostSecrets || secrets.Contains(value)) return;
            secrets.Add(value);
        }
    }

    // Starts a nested operation for the calling flow and logs its beginning. Dispose the result to log its end.
    public Operation Begin(
        string component, string operation,
        IReadOnlyDictionary<string, string?>? fields = null,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0,
        [CallerMemberName] string member = "") {
        var id = "op-" + Interlocked.Increment(ref operationsStarted).ToString("D8", CultureInfo.InvariantCulture);
        var outer = flowOperation.Value;
        var scope = new Scope(id, outer?.Trace ?? id, outer);
        flowOperation.Value = scope;
        Record("debug", component, "operation.begin", operation, fields, null, new Origin(file, line, member), scope);
        return new Operation(this, scope, component, operation, new Origin(file, line, member));
    }

    public void Write(
        string level, string component, string eventName,
        string message = "",
        IReadOnlyDictionary<string, string?>? fields = null,
        Exception? exception = null,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0,
        [CallerMemberName] string member = "")
        => Record(level, component, eventName, message, fields, exception, new Origin(file, line, member), flowOperation.Value);

    public void Dispose() {
        lock (sync) {
            if (closed) return;
            Guarded(WriteSummaries);
            closed = true;
            secrets.Clear();
            Guarded(segment.Dispose);
        }
    }

    // A running operation. Ending it logs the outcome and the elapsed time.
    public sealed class Operation : IDisposable {
        private readonly OfflineDiagnosticLog log;
        private readonly Scope scope;
        private readonly string component;
        private readonly string name;
        private readonly Origin origin;
        private readonly long startedAt = Stopwatch.GetTimestamp();
        private string verdict = "completed";
        private int ended;
        private List<KeyValuePair<string, string?>>? annotations;

        internal Operation(OfflineDiagnosticLog log, Scope scope, string component, string name, Origin origin) {
            this.log = log;
            this.scope = scope;
            this.component = component;
            this.name = name;
            this.origin = origin;
        }

        public void Complete(string result) {
            verdict = result;
        }

        /// <summary>An extra field of the closing row, written after <c>durationMs</c> in the order given (a repeated name keeps its last value).
        /// Ignored once the operation ended.</summary>
        public void Annotate(string field, string? value) {
            ArgumentException.ThrowIfNullOrEmpty(field);
            lock (this) {
                if (Volatile.Read(ref ended) != 0) return;
                annotations ??= [];
                var at = annotations.FindIndex(entry => entry.Key == field);
                if (at >= 0) annotations[at] = new(field, value); else annotations.Add(new(field, value));
            }
        }

        /// <summary><see cref="Annotate(string,string?)"/> of a millisecond value (invariant culture, exactly three decimals, as <c>durationMs</c>).</summary>
        public void AnnotateMilliseconds(string field, double milliseconds) =>
            Annotate(field, milliseconds.ToString("F3", CultureInfo.InvariantCulture));

        public void Dispose() {
            if (Interlocked.Exchange(ref ended, 1) != 0) return;
            var result = verdict;
            var elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            KeyValuePair<string, string?>[] extra;
            lock (this) extra = annotations?.ToArray() ?? [];
            KeyValuePair<string, string?>[] closing =
            [
                new("outcome", result),
                new("durationMs", elapsed.ToString("F3", CultureInfo.InvariantCulture)),
                .. extra
            ];
            log.Record(result is "failed" or "rejected" ? "warning" : "debug", component, "operation.end", name, closing, null, origin, scope);
            if (ReferenceEquals(log.flowOperation.Value, scope)) log.flowOperation.Value = scope.Parent;
        }
    }

    // One operation in a chain: its own id, the id of the outermost operation, and the operation around it.
    internal sealed record Scope(string Id, string Trace, Scope? Parent);

    internal readonly record struct Origin(string File, int Line, string Member);

    private readonly record struct PacketKey(string Component, string Event, string Operation);

    private sealed class PacketTally {
        public long Count;
        public long Bytes;
        public double? LongestMs;
    }

    private static bool UsableName(string? name) {
        if (name is null || name.Length is < 1 or > 64) return false;
        foreach (var symbol in name)
            if (!char.IsAsciiLetterOrDigit(symbol) && symbol != '-') return false;
        return true;
    }

    private string SegmentPath(int number) => Path.Combine(folder, baseName + "." + number.ToString("D4", CultureInfo.InvariantCulture) + ".jsonl");

    // Never replaces an existing file; readers may follow the segment while it grows.
    private FileStream CreateSegment(int number) => new(SegmentPath(number), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);

    // Runs one file action; the three expected file-system failures are counted, everything else propagates.
    private void Guarded(Action action) {
        try { action(); }
        catch (Exception problem) when (IsFileTrouble(problem)) { CountFailure(problem); }
    }

    private static bool IsFileTrouble(Exception problem)
        => problem is IOException or UnauthorizedAccessException or ObjectDisposedException;

    private void CountFailure(Exception problem) {
        Interlocked.Increment(ref failureCount);
        LastWriteFailure = problem.GetType().Name + ": " + problem.Message;
    }

    private void Record(string level, string component, string eventName, string message,
        IEnumerable<KeyValuePair<string, string?>>? fields, Exception? exception, Origin origin, Scope? scope) {
        lock (sync) {
            if (closed) return;
            try {
                if (IsPacketNoise(level, component, eventName, fields, exception)) Tally(component, eventName, message, fields);
                else Append(level, component, eventName, message, fields, exception, origin, scope);
            }
            catch (Exception problem) when (IsFileTrouble(problem)) { CountFailure(problem); }
        }
    }

    private bool IsPacketNoise(string level, string component, string eventName,
        IEnumerable<KeyValuePair<string, string?>>? fields, Exception? exception) {
        if (FullPacketLogging || exception is not null || level != "debug") return false;
        if (!PacketComponents.Contains(component) || !PacketEvents.Contains(eventName)) return false;
        return Lookup(fields, "outcome") is null or "completed";
    }

    private void Tally(string component, string eventName, string message, IEnumerable<KeyValuePair<string, string?>>? fields) {
        if (Stopwatch.GetElapsedTime(windowStartedAt) >= summaryEvery) WriteSummaries();
        var key = new PacketKey(component, eventName, eventName.StartsWith("operation.", StringComparison.Ordinal) ? message : "");
        if (!tallies.TryGetValue(key, out var tally)) tallies[key] = tally = new PacketTally();
        tally.Count++;
        if (Number(fields, "packetBytes") is { } packetBytes) tally.Bytes += (long)packetBytes;
        else if (Number(fields, "letterBytes") is { } letterBytes) tally.Bytes += (long)letterBytes;
        else if (Number(fields, "packetBits") is { } packetBits) tally.Bytes += (long)Math.Ceiling(packetBits / 8);
        if (Number(fields, "durationMs") is { } duration && (tally.LongestMs is not { } seen || duration > seen)) tally.LongestMs = duration;
    }

    private void WriteSummaries() {
        var window = (long)Stopwatch.GetElapsedTime(windowStartedAt).TotalMilliseconds;
        var pending = tallies.OrderBy(entry => entry.Key.Component).ThenBy(entry => entry.Key.Event).ThenBy(entry => entry.Key.Operation).ToArray();
        tallies.Clear();
        windowStartedAt = Stopwatch.GetTimestamp();
        foreach (var (key, tally) in pending) {
            var summary = new List<KeyValuePair<string, string?>>(6) {
                new("aggregatedEvent", key.Event),
                new("count", tally.Count.ToString(CultureInfo.InvariantCulture)),
                new("bytes", tally.Bytes.ToString(CultureInfo.InvariantCulture)),
                new("windowMs", window.ToString(CultureInfo.InvariantCulture))
            };
            if (key.Operation.Length > 0) summary.Add(new("operation", key.Operation));
            if (tally.LongestMs is { } longest) summary.Add(new("maxDurationMs", longest.ToString("F3", CultureInfo.InvariantCulture)));
            Append("debug", key.Component, SummaryEvent, SummaryMessage, summary, null, new Origin("", 0, ""), null);
        }
    }

    private static string? Lookup(IEnumerable<KeyValuePair<string, string?>>? fields, string name) {
        if (fields is null) return null;
        if (fields is IReadOnlyDictionary<string, string?> map) return map.TryGetValue(name, out var direct) ? direct : null;
        foreach (var (key, value) in fields)
            if (key == name) return value;
        return null;
    }

    private static double? Number(IEnumerable<KeyValuePair<string, string?>>? fields, string name)
        => double.TryParse(Lookup(fields, name), CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    // Builds one row and puts it into the current segment, moving to a new segment first when it would not fit.
    private void Append(string level, string component, string eventName, string message,
        IEnumerable<KeyValuePair<string, string?>>? fields, Exception? exception, Origin origin, Scope? scope) {
        rowBuffer.Clear();
        using (var row = new Utf8JsonWriter(rowBuffer)) {
            row.WriteStartObject();
            row.WriteNumber("sequence", rowsWritten + 1);
            row.WriteString("utc", DateTimeOffset.UtcNow.ToOffset(TimeSpan.Zero));
            row.WriteNumber("monotonicTicks", Stopwatch.GetTimestamp());
            row.WriteNumber("timestampFrequency", Stopwatch.Frequency);
            row.WriteString("runId", run);
            row.WriteNumber("pid", Environment.ProcessId);
            row.WriteNumber("managedThreadId", Environment.CurrentManagedThreadId);
            row.WriteString("level", level);
            row.WriteString("component", component);
            row.WriteString("event", eventName);
            if (scope is not null) {
                row.WriteString("traceId", scope.Trace);
                row.WriteString("operationId", scope.Id);
                if (scope.Parent is { } outer) row.WriteString("parentOperationId", outer.Id);
            }
            row.WriteString("message", Scrub(message, MessageLimit));
            row.WriteStartObject("source");
            row.WriteString("file", origin.File);
            row.WriteNumber("line", origin.Line);
            row.WriteString("member", origin.Member);
            row.WriteEndObject();
            if (fields is not null) {
                row.WriteStartObject("fields");
                foreach (var (key, value) in fields)
                    row.WriteString(key, IsSensitive(key) ? Redacted : Scrub(value, FieldLimit));
                row.WriteEndObject();
            }
            if (exception is not null) {
                row.WriteStartObject("exception");
                row.WriteString("type", exception.GetType().FullName ?? exception.GetType().Name);
                row.WriteNumber("hresult", exception.HResult);
                row.WriteString("message", Scrub(exception.Message, MessageLimit));
                row.WriteString("detail", Scrub(exception.ToString(), DetailLimit));
                row.WriteEndObject();
            }
            var failedBefore = Interlocked.Read(ref failureCount);
            if (failedBefore > 0) row.WriteNumber("priorWriteFailures", failedBefore);
            row.WriteEndObject();
        }
        rowBuffer.GetSpan(1)[0] = (byte)'\n';
        rowBuffer.Advance(1);
        var bytes = rowBuffer.WrittenSpan;

        if (segmentLength > 0 && segmentLength + bytes.Length > segmentLimit) {
            // The old segment is closed before the next one exists; when the next cannot be created the log stays shut.
            segment.Dispose();
            segment = CreateSegment(segmentNumber + 1);
            segmentNumber++;
            segmentLength = 0;
        }
        segment.Write(bytes);
        segment.Flush();
        segmentLength += bytes.Length;
        rowsWritten++;
    }

    private static bool IsSensitive(string key) {
        foreach (var part in SensitiveKeyParts)
            if (key.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Secrets first, then a single left-to-right pass that swallows long hexadecimal and encoded runs.
    private string Scrub(string? text, int limit) {
        if (string.IsNullOrEmpty(text)) return "";
        foreach (var secret in secrets)
            text = text.Replace(secret, Redacted, StringComparison.Ordinal);

        var clean = new StringBuilder(Math.Min(text.Length, limit) + 16);
        var at = 0;
        while (at < text.Length && clean.Length < limit) {
            var hex = RunLength(text, at, char.IsAsciiHexDigit);
            if (hex >= HexRunThreshold) {
                clean.Append("[redacted-hex]");
                at += hex;
                continue;
            }
            var encoded = RunLength(text, at, IsEncodedSymbol);
            if (encoded >= EncodedRunThreshold) {
                clean.Append("[redacted-encoded]");
                at += encoded;
                continue;
            }
            // A run this short cannot hide a redactable run further in, so it is kept in one go.
            var keep = encoded < HexRunThreshold ? Math.Clamp(encoded, 1, limit - clean.Length) : 1;
            clean.Append(text, at, keep);
            at += keep;
        }
        if (text.Length > limit) clean.Append(" [truncated]");
        return clean.ToString();
    }

    private static bool IsEncodedSymbol(char symbol) => char.IsAsciiLetterOrDigit(symbol) || symbol is '+' or '/' or '=';

    private static int RunLength(string text, int from, Func<char, bool> belongs) {
        var end = from;
        while (end < text.Length && belongs(text[end])) end++;
        return end - from;
    }
}

// The one ambient log of the process. Whoever creates a log decides whether to publish it here.
public static class OfflineDiagnostics {
    public static OfflineDiagnosticLog? Current {
        get;
        set;
    }
}
