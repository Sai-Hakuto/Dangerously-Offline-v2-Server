namespace DangerouslyOffline.Client;

/// <summary>Recognized immutable client images. Recognition is not gameplay acceptance.</summary>
public sealed record NativeClientBuild(string Build, uint Version, string Semver, string Sha256, long ImageLength, ushort NetworkProtocol)
{
    public const string LegacyHash = "e6be8bbe04e6a7ae226d4318945af7f367de13dc5a007a261964d9ba8144e988";
    public const string CurrentHash = "ed5a8f8cd10f9a80d3bda5badd7ba1d4fcfc15996c8c7e018852cb170e264b63";
    /// <summary>Build 337337 ("Law and Disorder", 2026.12.08). Each 4.5 patch uses its own verified profile.</summary>
    public const string V2Hash = "acfbf3b2e497bb93390756dbb8c8e763982a22b14e790574a0f249bb1cbb18fd";

    public const string V2Patch1Hash = "ab682e9ac14c595729e260b7ee952b396672b0865a4a841f6782c51ed26d229e";
    private static readonly NativeClientBuild V2Patch1 = new("2026.12.14.337574", 337574, "4.5.0.1", V2Patch1Hash, 104332800, 33836);
    public const string V2Patch2Hash = "b1e9c86ca6c3d7ea693cc86972562cedd6251702b19d1e1565b37108378ae8ae";
    private static readonly NativeClientBuild V2Patch2 = new("2026.12.17.337764", 337764, "4.5.0.2", V2Patch2Hash, 104334336, 33837);
    public static bool IsLawAndDisorder(uint version) => version is 337337 or 337574 or 337764;

    private static readonly NativeClientBuild Legacy = new("2026.09.03.332841", 332841, "4.4.1.1", LegacyHash, 103469056, 33837);
    private static readonly NativeClientBuild Current = new("2026.10.23.334925", 334925, "4.4.2.1", CurrentHash, 103481344, 33839);
    private static readonly NativeClientBuild V2 = new("2026.12.08.337337", 337337, "4.5.0.0", V2Hash, 104330752, 33835);

    /// <summary>Every recognized image, oldest first. Build 334925 stays first-class while 337337 is added next to it.</summary>
    public static IReadOnlyList<NativeClientBuild> Supported { get; } = [Legacy, Current, V2, V2Patch1, V2Patch2];

    public static NativeClientBuild FromHash(string? hash) => TryFromHash(hash)
        ?? throw new InvalidDataException("The game image is not a recognized exact client build.");

    public static NativeClientBuild? TryFromHash(string? hash) => hash switch {
        LegacyHash => Legacy,
        CurrentHash => Current,
        V2Hash => V2,
        V2Patch1Hash => V2Patch1,
        V2Patch2Hash => V2Patch2,
        _ => null,
    };

    public static NativeClientBuild? TryFromVersion(uint version) => Supported.FirstOrDefault(build => build.Version == version);

    public static NativeClientBuild FromVersion(uint version) => TryFromVersion(version)
        ?? throw new InvalidDataException("The saved client revision is not a recognized exact client build.");

    public static bool IsRecognizedHash(string? hash) => TryFromHash(hash) is not null;

    public static bool IsRecognizedBuild(string? build) => Supported.Any(candidate => candidate.Build == build);
}
