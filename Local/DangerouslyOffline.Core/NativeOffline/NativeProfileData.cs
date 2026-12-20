using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The request guards shared by the route handlers (right commander, right verb, no body, required query field) and the
/// handler of the commander settings and tutorial progress routes. Contract: docs/contracts/core-data/NativeProfileData.md.
/// </summary>
internal static class NativeProfileData
{
    private const string SettingsRoute = "/2.0/elite/commander/settings";
    private const string TutorialRoute = "/2.0/elite/commander/tutorial";
    private const string TutorialCompleteRoute = "/2.0/elite/commander/tutorial/complete";
    private const string InvitesSetting = "accepting_squadron_invites";
    private const string PrivacySetting = "privacy_mode";
    private static readonly JsonDocumentOptions SettingsJson = new() { MaxDepth = 8 };

    internal static NativeDataReply? Handle(AccountState account, string method, string path, IReadOnlyDictionary<string, string> query, byte[] body)
    {
        switch (path)
        {
            case SettingsRoute:
                OwnCommander(account, query);
                return Settings(account, method, body);
            case TutorialRoute:
            case TutorialCompleteRoute:
                OwnCommander(account, query);
                return Tutorial(account, method, query, body, completes: path == TutorialCompleteRoute);
            default:
                return null;
        }
    }

    /// <summary>A request that names a commander must name this account's; a request without cmdrId is not judged.</summary>
    internal static void OwnCommander(AccountState account, IReadOnlyDictionary<string, string> query)
    {
        if (!query.TryGetValue("cmdrId", out var named)) return;
        var own = Digits(named, out var commander) && commander == account.NativeUserId;
        if (!own) throw new NativeDataException(401, "Native commander identity mismatch.");
    }

    internal static void NoBody(byte[] body)
    {
        if (body.Length > 0) throw new NativeDataException(400, "Native endpoint requires an empty request body.");
    }

    internal static void Verb(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal)) throw new NativeDataException(405, "Unsupported native endpoint method.");
    }

    internal static string Field(IReadOnlyDictionary<string, string> query, string field)
    {
        if (query.TryGetValue(field, out var value)) return value;
        throw new NativeDataException(400, "Missing native field: " + field);
    }

    private static bool Digits(string text, out ulong number) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static NativeDataReply Settings(AccountState account, string method, byte[] body)
    {
        var preferences = account.NativePreferences;
        if (method == "GET")
        {
            NoBody(body);
            return NativeDataReply.Json(preferences.Public());
        }
        Verb(method, "PUT");
        bool? invites = null;
        string? privacy = null;
        using (var document = JsonDocument.Parse(body, SettingsJson))
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Refused("Native settings require a JSON object.");
            foreach (var member in root.EnumerateObject())
            {
                var value = member.Value;
                if (member.NameEquals(InvitesSetting))
                {
                    if (invites.HasValue) throw Refused("Duplicate native setting.");
                    invites = value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw Refused("Invalid native invitation setting.")
                    };
                }
                else if (member.NameEquals(PrivacySetting))
                {
                    if (privacy is not null) throw Refused("Duplicate native setting.");
                    privacy = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (privacy is not ("PRIVATE" or "SQUADRON")) throw Refused("Invalid native privacy mode.");
                }
                else throw Refused("Unsupported native setting.");
            }
        }
        if (invites is null && privacy is null) throw Refused("At least one native setting is required.");
        // The whole body was accepted: only now is the account touched.
        if (invites is { } accepting) preferences.AcceptingSquadronInvites = accepting;
        if (privacy is not null) preferences.PrivacyMode = privacy;
        return new NativeDataReply(200, "{}");
    }

    private static NativeDataReply Tutorial(AccountState account, string method, IReadOnlyDictionary<string, string> query, byte[] body, bool completes)
    {
        NoBody(body);
        var tutorial = account.NativeTutorial;
        if (!completes && method == "GET") return NativeDataReply.Json(tutorial.Public());
        Verb(method, "PUT");
        var onFoot = Field(query, "type") switch
        {
            "flight" => false,
            "on_foot" => true,
            _ => throw Refused("Unsupported native tutorial type.")
        };
        var progress = onFoot ? tutorial.OnFoot : tutorial.Flight;
        bool active;
        if (completes)
        {
            progress.Complete = true;
            active = false;
        }
        else
        {
            var checkpointText = Field(query, "checkpoint");
            var activeText = Field(query, "active");
            if (!uint.TryParse(checkpointText, NumberStyles.None, CultureInfo.InvariantCulture, out var checkpoint) || activeText is not ("0" or "1"))
                throw Refused("Invalid native tutorial progress.");
            progress.CurrentCheckpoint = checkpoint;
            active = activeText == "1";
        }
        if (onFoot) tutorial.OnFootActive = active;
        else tutorial.FlightActive = active;
        return new NativeDataReply(200, "{}");
    }

    private static NativeDataException Refused(string message) => new(400, message);
}
