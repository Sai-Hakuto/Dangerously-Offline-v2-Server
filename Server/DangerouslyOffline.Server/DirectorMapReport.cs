using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace DangerouslyOffline.Server;

/// <summary>Optional historical simulation report. No live game state, writes or request-supplied paths.</summary>
internal static class DirectorMapReport
{
    private const int MaxBytes = 48 * 1024 * 1024;
    private const string Marker = "__DIRECTOR_DATA__";
    private static readonly Lazy<(string Start, string End)> Template = new(LoadTemplate);
    // Bound peak memory even when the local client refreshes a large snapshot repeatedly.
    private static readonly SemaphoreSlim Reading = new(1, 1);

    private static (string, string) LoadTemplate()
    {
        using var stream = typeof(DirectorMapReport).Assembly.GetManifestResourceStream("Director.SectorMap.html")
            ?? throw new InvalidOperationException("Missing embedded sector map template.");
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        var parts = html.Split(Marker, StringSplitOptions.None);
        if (parts.Length != 2 || !parts[0].EndsWith("<script id=\"payload\" type=\"application/json\">", StringComparison.Ordinal)
            || !parts[1].StartsWith("</script>", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid embedded sector map template.");
        return (parts[0], parts[1]);
    }

    internal static async Task SendAsync(HttpContext context, string workspace)
    {
        var response = context.Response;
        if (!Reading.Wait(0)) { response.StatusCode = 503; return; }
        try
        {
            var file = new FileInfo(Path.Combine(workspace, "director-map.json"));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                response.StatusCode = 404;
                return;
            }
            var ct = context.RequestAborted;
            byte[] bytes;
            await using (var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                var length = input.Length;
                if (length > MaxBytes) { response.StatusCode = 413; return; }
                bytes = new byte[(int)length];
                await input.ReadExactlyAsync(bytes, ct);
            }
            var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
            using var data = JsonDocument.Parse(bytes.AsMemory(offset), new() { MaxDepth = 32, AllowDuplicateProperties = false });
            if (!ValidEnvelope(data.RootElement)) { response.StatusCode = 422; return; }

            var (start, end) = Template.Value;
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
            string Authorize(string html) => html.Replace("<script>", $"<script nonce=\"{nonce}\">", StringComparison.Ordinal);
            response.Headers["Content-Security-Policy"] = $"sandbox allow-scripts; default-src 'none'; script-src 'nonce-{nonce}'; "
                + "style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.ContentType = "text/html; charset=utf-8";
            await response.WriteAsync(Authorize(start), ct);
            // Default JSON encoding escapes angle brackets even inside strings and property names.
            // Never splice raw workspace text into the script element.
            await JsonSerializer.SerializeAsync(response.Body, data.RootElement, cancellationToken: ct);
            await response.WriteAsync(Authorize(end), ct);
        }
        catch (JsonException) when (!response.HasStarted) { response.StatusCode = 422; }
        catch (FileNotFoundException) when (!response.HasStarted) { response.StatusCode = 404; }
        catch (Exception e) when (!response.HasStarted && e is UnauthorizedAccessException or IOException)
        {
            response.StatusCode = 503;
        }
        finally { Reading.Release(); }
    }

    private static bool ValidEnvelope(JsonElement root)
    {
        bool Has(string field, JsonValueKind kind) => root.TryGetProperty(field, out var value) && value.ValueKind == kind;
        return root.ValueKind == JsonValueKind.Object &&
            Has("version", JsonValueKind.Number) && root.GetProperty("version").TryGetInt32(out var version) && version == 1 &&
            Has("days", JsonValueKind.Number) && root.GetProperty("days").TryGetInt32(out var days) && days is >= 1 and <= 36_500 &&
            Has("systems", JsonValueKind.Array) && root.GetProperty("systems").GetArrayLength() > 0 &&
            Has("deltas", JsonValueKind.Array) && Has("wars", JsonValueKind.Array) && Has("news", JsonValueKind.Array) &&
            Has("bubble", JsonValueKind.Array) && Has("ax", JsonValueKind.Array) && Has("stats", JsonValueKind.Object);
    }
}
