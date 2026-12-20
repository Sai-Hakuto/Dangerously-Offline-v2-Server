using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Last answer for GET starsystem: the current system's metadata as the commander save recorded it, when neither a shared galaxy nor
/// an economy pack answered. Contract: docs/contracts/core-data/NativeSystemData.md.
/// </summary>
internal static class NativeSystemData
{
    private const string Route = "/2.0/elite/starsystem";

    internal static NativeDataReply? Handle(AccountState account, string method, string path, IReadOnlyDictionary<string, string> query, byte[] body)
    {
        if (path != Route) return null;
        NativeProfileData.OwnCommander(account, query);
        NativeProfileData.Verb(method, "GET");
        NativeProfileData.NoBody(body);
        if (!query.TryGetValue("systemAddr", out var addressText) || !Number(addressText, out var address))
            throw new NativeDataException(400, "Native system address required.");
        if (query.TryGetValue("cachedTimeStamp", out var stamp) && !Number(stamp, out _))
            throw new NativeDataException(400, "Invalid native system cache timestamp.");

        var save = account.NativeSave;
        if (save?.SystemMetadata is not { } metadata)
            return NativeDataReply.Json(new { error = "NativeSystemMetadataNotInitialized", gameIntegrationReady = false }, 501);
        var current = save.Profile.CurrentSystem;
        if (address != current)
            throw new NativeDataException(404, "Private system metadata is not recorded for that address.");
        // The cache timestamp never shortens the answer: the whole current document is served every time.
        return new NativeDataReply(200, metadata.Serialize(current));
    }

    private static bool Number(string text, out ulong value) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
