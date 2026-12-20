using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The security level a 337337 ("Law and Disorder") commander is served for an anarchy-controlled (criminal) system, in GET starsystem
/// (<see cref="NativeCrime2Laws.ProjectStarsystem"/>) and in the daily digest (<see cref="NativeDailyDigestServices"/>), the same number in both for a band-rule document (a pinned or colony-built
/// starsystem document keeps its own computed level, so it can differ from the digest's 4.5 value: CRIME2-SHAPES.md).
/// POLICY (owner 2026-12-10): the 4.5 client shows a Record Cleaner only in Medium/High security criminal systems, and colours the galaxy map's
/// Low/Medium/High Criminal bands from the same level, so an anarchy is served its real level instead of the local band values (starsystem 0,
/// digest 20), which put every anarchy at Low.
/// <list type="bullet">
/// <item>Source (EDO_SECURITY_LEVELS_337337, format edo-security-levels/1, built by testing_tools/client-data/build_v2_security.py, kept outside
/// Git): the official 4.5 digest's securityLevel of every populated system (CAPTURE full-20261209-201817/-203438/-205116, identical in all three).
/// CAPTURE (4.4 starsystem documents of 7 anarchies): the official starsystem security equals the digest securityLevel, so one number serves both.
/// INFERENCE: it is the served (effective) level; the projection does not apply state modifiers to it.</item>
/// <item>A system the table does not list (or no table configured) is served <see cref="Fallback"/>: POLICY, the digest's existing anarchy value
/// (<see cref="DailyDigestDocument.LowSecurity"/>), now in the starsystem document too.</item>
/// <item>A legacy (334925) commander is never served these levels: the starsystem document keeps 0 and the digest 20.</item>
/// </list>
/// </summary>
internal sealed class NativeSecurityLevels
{
    internal const string Format="edo-security-levels/1";
    /// <summary>POLICY: the level of an anarchy the table does not list (the digest's band value for anarchy, Low).</summary>
    internal const int Fallback=DailyDigestDocument.LowSecurity;
    /// <summary>The client keeps the digest level in one byte (CRIME2-SHAPES.md); official values seen 0..165.</summary>
    internal const int MaximumLevel=255;
    internal const int MaximumSystems=1_000_000;
    internal static readonly NativeSecurityLevels Empty=new(new Dictionary<ulong,int>(),"none");

    private readonly IReadOnlyDictionary<ulong,int> levels;
    /// <summary>"none" for <see cref="Empty"/>, else the file's sha256 (part of the digest cache key).</summary>
    internal string Key{get;}
    internal int Count=>levels.Count;
    private NativeSecurityLevels(IReadOnlyDictionary<ulong,int> levels,string key){this.levels=levels;Key=key;}

    /// <summary>The level served for an anarchy-controlled system: the table's, else <see cref="Fallback"/>.</summary>
    internal int Level(ulong address)=>levels.TryGetValue(address,out var level)?level:Fallback;
    internal bool Lists(ulong address)=>levels.ContainsKey(address);

    internal static NativeSecurityLevels Parse(ReadOnlySpan<byte> bytes)
    {
        using var document=JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("The security level file is not "+Format+".");
        if(!root.TryGetProperty("systems",out var systems)||systems.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("The security level file has no systems object.");
        var levels=new Dictionary<ulong,int>();
        foreach(var entry in systems.EnumerateObject())
        {
            if(levels.Count>=MaximumSystems)throw new InvalidDataException("The security level file lists too many systems.");
            if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0
                ||entry.Value.ValueKind!=JsonValueKind.Number||!entry.Value.TryGetInt32(out var level)||level is <0 or >MaximumLevel
                ||!levels.TryAdd(address,level))
                throw new InvalidDataException("The security level file has an invalid or repeated system entry.");
        }
        return new(levels,Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}

/// <summary>
/// Lazily loads <see cref="NativeSecurityLevels"/> from EDO_SECURITY_LEVELS_337337. No setting: <see cref="NativeSecurityLevels.Empty"/> (every
/// anarchy at the fallback). A missing or invalid file is logged, served as Empty, and retried after 30 s.
/// </summary>
internal sealed class NativeSecurityLevelSource
{
    internal const string Variable="EDO_SECURITY_LEVELS_337337";
    internal const long RetryMilliseconds=30_000;
    private readonly object gate=new();
    private readonly string? path;
    private readonly Func<long> clock;
    private long nextAttempt=long.MinValue;
    private NativeSecurityLevels? loaded;
    internal NativeSecurityLevelSource(string? path,Func<long>? clock=null)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    internal static NativeSecurityLevelSource FromEnvironment(Func<string,string?>? variables=null)=>new((variables??Environment.GetEnvironmentVariable)(Variable));
    internal NativeSecurityLevels Get()
    {
        lock(gate)
        {
            if(loaded is not null)return loaded;
            if(path is null)return NativeSecurityLevels.Empty;
            var now=clock();
            if(now<nextAttempt)return NativeSecurityLevels.Empty;
            try{loaded=NativeSecurityLevels.Parse(File.ReadAllBytes(path));}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                nextAttempt=now+RetryMilliseconds;
                OfflineDiagnostics.Current?.Write("warning","data.authority","security.levels.unavailable",
                    "The 4.5 security level file is invalid; anarchy systems are served the fallback level.",exception:error);
                return NativeSecurityLevels.Empty;
            }
            return loaded;
        }
    }
}
