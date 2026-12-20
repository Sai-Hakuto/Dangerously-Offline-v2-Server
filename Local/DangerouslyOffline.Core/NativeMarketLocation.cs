using System.Globalization;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>Recorded market identity beside an exact UA frame; not a docking permission.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeMarketLocation(ulong MarketId, string? ValidLandingPads = null, bool Departing = false)
{
    internal void Validate()
    {
        if(MarketId is 0 or ulong.MaxValue)throw new ArgumentException("Market location requires a nonzero, non-sentinel identity.");
        if(ValidLandingPads is null or "")return;
        // Bounded private input policy, not an inferred native pad-count limit.
        if(ValidLandingPads.Length>4096)throw new ArgumentException("Market pad list exceeds its private bound.");
        var seen=new HashSet<uint>();
        foreach(var part in ValidLandingPads.Split(','))
            if(!uint.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var pad)||pad>=1024
                ||pad.ToString(CultureInfo.InvariantCulture)!=part||!seen.Add(pad))
                throw new ArgumentException("Market pad list must contain unique bounded canonical pad indices.");
    }
}
