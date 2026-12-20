using System.IO.Compression;
using System.Text;

namespace DangerouslyOffline.Server;

/// <summary>
/// gzip for large replies of the game listener (/game/*), only when the request offers it (Accept-Encoding).
/// <para>EVIDENCE (TEST 2026-12-01, 39 Herculis login hang): every login downloads about 134 MB of digests through /game/invoke (daily digest
/// 58.9 MB, Powerplay score 24.2 MB, colonisation established 50.6 MB), and the client's location-ready wait (~130 s, then
/// WaitForLocationReadyActivity-timeout) includes the colonisation digest. Over a ~2.7 Mbit/s link the digests took 7.5 + 3.6 + 13.6 minutes and the
/// login hung before the instance request (RPC17). A daily digest page in its reply envelope shrinks 1,411,251 -> 210,540 bytes at the fastest gzip
/// level (6.7x). Launchers without the header (older builds) keep plain replies.</para>
/// </summary>
internal static class ReplyCompression
{
    /// <summary>POLICY: replies smaller than this stay plain (errors, leases, polls); a gzip header costs more than it saves on them.</summary>
    internal const int MinimumBytes=4096;

    /// <summary>True when <paramref name="acceptEncoding"/> lists gzip (or *) with a non-zero quality.</summary>
    internal static bool Accepts(string? acceptEncoding)
    {
        if(string.IsNullOrWhiteSpace(acceptEncoding))return false;
        foreach(var item in acceptEncoding.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var parts=item.Split(';',StringSplitOptions.TrimEntries);
            if(!parts[0].Equals("gzip",StringComparison.OrdinalIgnoreCase)&&parts[0]!="*")continue;
            var quality=1.0;
            foreach(var parameter in parts.Skip(1))
                if(parameter.StartsWith("q=",StringComparison.OrdinalIgnoreCase)
                   &&!double.TryParse(parameter.AsSpan(2),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out quality))
                    quality=0;
            if(quality>0)return true;
        }
        return false;
    }

    /// <summary>The UTF-8 reply gzip-compressed (fastest level: the host is a mini PC), or null when it stays plain (too small).</summary>
    internal static byte[]? Compress(string reply)
    {
        var plain=Encoding.UTF8.GetBytes(reply);
        if(plain.Length<MinimumBytes)return null;
        using var output=new MemoryStream(plain.Length/4+64);
        using(var gzip=new GZipStream(output,CompressionLevel.Fastest,leaveOpen:true))gzip.Write(plain);
        return output.Length<plain.Length?output.ToArray():null;
    }
}
