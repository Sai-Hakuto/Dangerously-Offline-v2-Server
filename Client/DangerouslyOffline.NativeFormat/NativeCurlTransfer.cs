using System.Text;

namespace DangerouslyOffline.NativeFormat;

/// <summary>
/// Size bounds and callback delivery rules for the offline CURL adapter. Official bodies reach
/// 4.3 MB on the wire (shipyard/livery/featured) and ~632 KB (starsystem); every bound below stays
/// fixed and well inside <see cref="int"/> so no copy path can overflow.
/// </summary>
public static class NativeCurlTransfer
{
    /// <summary>libcurl CURL_MAX_WRITE_SIZE: the largest chunk official libcurl hands to a write/header callback.</summary>
    public const int MaximumWriteChunkBytes = 16 * 1024;
    /// <summary>Plaintext bound (query plus body) of one encrypted native request.</summary>
    public const int MaximumRequestPlaintextBytes = 16 * 1024 * 1024;
    /// <summary>Wire bound of the Base64 request body (POSTFIELDS or upload) that carries that plaintext.</summary>
    public const int MaximumRequestBodyBytes = 4 * ((MaximumRequestPlaintextBytes + 2) / 3) + 4;
    /// <summary>Request or response bodies above this size are reported at info level.</summary>
    public const int LargeBodyLogBytes = 1024 * 1024;

    public delegate nuint WriteChunk(ReadOnlySpan<byte> chunk);

    /// <summary>
    /// The adapter's curl_multi_timeout answer for a multi handle it owns. The adapter completes a
    /// transfer synchronously in curl_multi_add_handle and never hands the easy handle to libcurl, so
    /// libcurl's own timer tree is empty and would answer -1 ("no timeout set"). The pinned HTTP
    /// worker maps -1 to a fixed 1000 ms wait on its idle worker event before it reads the finished
    /// message. While completions are queued for curl_multi_info_read this returns 0 ("act now",
    /// libcurl's documented meaning); with nothing queued it returns null and libcurl answers.
    /// </summary>
    public static int? MultiTimeoutMilliseconds(int queuedCompletions)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(queuedCompletions);
        return queuedCompletions > 0 ? 0 : null;
    }

    /// <summary>
    /// Validates a CURL <c>long</c> size option (POSTFIELDSIZE 60, INFILESIZE 14). A C <c>long</c> is
    /// 32-bit on Win64, so only the low half of the stored register value is meaningful.
    /// Returns -1 when the caller asked CURL to measure the body itself (libcurl's "unknown size").
    /// </summary>
    public static int DeclaredBodyLength(nint optionValue, string option)
    {
        var declared = unchecked((int)optionValue);
        if (declared == -1) return -1;
        if (declared < 0) throw new InvalidDataException($"Native {option} size {declared} is invalid.");
        if (declared > MaximumRequestBodyBytes)
            throw new InvalidDataException($"Native {option} size {declared} exceeds the {MaximumRequestBodyBytes}-byte bound.");
        return declared;
    }

    /// <summary>
    /// The fields of one decrypted native query: split on "&amp;" (empty entries skipped) and at the first "=", name and value percent-unescaped as UTF-8.
    /// A field may repeat only with the same value: the client's crew/replace builder (334925 340C170, seen live on 337764) appends avatarStr twice from one
    /// variable. The same name with another value is refused, so an identity or token field can never be overridden by a second one.
    /// </summary>
    public static Dictionary<string, string> ParseQuery(ReadOnlySpan<byte> plain)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Encoding.UTF8.GetString(plain).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals < 1) throw new InvalidDataException("A native query field has no name or no value separator.");
            var name = Uri.UnescapeDataString(pair[..equals]);
            var value = Uri.UnescapeDataString(pair[(equals + 1)..]);
            if (!fields.TryAdd(name, value) && !string.Equals(fields[name], value, StringComparison.Ordinal))
                throw new InvalidDataException("A native query field is repeated with another value: " + name);
        }
        return fields;
    }

    /// <summary>
    /// Delivers <paramref name="bytes"/> the way libcurl does: consecutive calls of at most
    /// <see cref="MaximumWriteChunkBytes"/>, each of which must be fully accepted.
    /// </summary>
    public static void Write(ReadOnlySpan<byte> bytes, WriteChunk write)
    {
        ArgumentNullException.ThrowIfNull(write);
        for (var offset = 0; offset < bytes.Length;)
        {
            var chunk = bytes.Slice(offset, Math.Min(MaximumWriteChunkBytes, bytes.Length - offset));
            if (write(chunk) != (nuint)chunk.Length) throw new IOException("Native data callback rejected the completion.");
            offset += chunk.Length;
        }
    }
}
