using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>One answer of the data authority in the shape the game's own parser reads. It is handed over inside the process; nothing is sent.</summary>
/// <param name="LastModified">Optional unix seconds emitted as the HTTP Last-Modified response header (conditional Powerplay digests).</param>
/// <param name="Binary">Optional binary body (store thumbnails, media/image). When set it is the body the transport delivers instead of
/// the UTF-8 <paramref name="Payload"/> (which stays empty), with <paramref name="ContentType"/> as the Content-Type.</param>
/// <param name="ContentType">Content-Type of a <paramref name="Binary"/> body (e.g. image/dds); null for text replies.</param>
public sealed record NativeDataReply(int Status, string Payload, long? LastModified = null, byte[]? Binary = null, string? ContentType = null)
{
    // Transaction-local evidence. Do not serialize a private booking into the client reply.
    internal NativeCrime2Services.Booking? CrimeBooked { get; init; }
    public static NativeDataReply Json(object value, int status = 200) => new NativeDataReply(status, NativeDataJson.Serialize(value));
    public static NativeDataReply Bytes(byte[] body, string contentType) => new(200, "", null, body, contentType);
    /// <summary>The response body the transport delivers: the binary body byte for byte, else the UTF-8 payload.</summary>
    public byte[] Body() => Binary ?? System.Text.Encoding.UTF8.GetBytes(Payload);
    /// <summary>The response Content-Type: the binary body's type, else XML for a payload starting with '&lt;', else JSON.</summary>
    public string ResponseContentType => ContentType ?? (Payload.StartsWith('<') ? "application/xml" : "application/json");
}
internal sealed class NativeDataException(int status, string message, string? reason = null) : InvalidOperationException(message)
{
    internal int Status => status;
    /// <summary>A stable machine reason of the refusal when the thrower names one (carrier owner refusals: the carrier.owner.refused reason); else null.</summary>
    internal string? Reason { get; } = reason;
}
/// <summary>The HTTP validators the in-process transport forwards (only for routes that revalidate officially).</summary>
public static class NativeConditionalRequest
{
    /// <summary>Pseudo query field carrying If-Modified-Since (a hyphenated name no client query uses).</summary>
    public const string IfModifiedSinceField = "If-Modified-Since";
    /// <summary>Captured: only the Powerplay digests' page reads carry a nonempty If-Modified-Since and receive 304.</summary>
    public static bool Forwards(string path) => path is "/2.0/elite/powerplay2/galaxydigest_systemdata_part" or "/2.0/elite/powerplay2/galaxydigest_score_part";
    /// <summary>RFC 1123 Last-Modified value, e.g. "Thu, 22 Oct 2026 07:59:53 GMT".</summary>
    public static string HttpDate(long unixSeconds) => DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToString("r", System.Globalization.CultureInfo.InvariantCulture);
}
