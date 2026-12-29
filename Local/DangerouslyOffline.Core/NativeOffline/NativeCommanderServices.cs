using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Five small commander reads: reputation, trade systems, the ARX redeem, the codex discovery summary and the FSS signals. Four of
/// them are fixed documents for a commander without history. Contract: docs/contracts/core-data/NativeCommanderServices.md.
/// </summary>
internal static class NativeCommanderServices
{
    private const string Reputation = "/2.0/elite/commander/reputation", TradeSystems = "/2.0/elite/commander/tradesystems",
        ArxRedeem = "/2.0/elite/user/arcs/redeem", CodexSummary = "/2.0/elite/codex/discovery/summary", FssSignals = "/2.0/elite/fss/signals";

    /// <summary>The rank rows of the reputation document, in served order.</summary>
    internal static readonly string[] RankOrder =
    [
        "combat", "trade", "explore", "crime", "service", "empire", "federation", "power", "cqc", "soldier", "exobiologist", "builder", "learner"
    ];

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> fields,byte[] body,Func<long>? clock=null,Func<uint,bool>? servedPower=null,
        Func<NativePowerplayRanks.Table?>? powerRanks=null)
    {
        if (path is not (Reputation or TradeSystems or ArxRedeem or CodexSummary or FssSignals)) return null;
        NativeProfileData.OwnCommander(account, fields);
        NativeProfileData.NoBody(body);
        if (account.NativeSave is not { } save) throw new NativeDataException(409, "A complete fresh local commander is required.");
        NativeProfileData.Verb(method, path == ArxRedeem ? "PUT" : "GET");

        switch (path)
        {
            case ArxRedeem:
                // Nothing is pending offline, so the redeem only reports the balance.
                // EVIDENCE (official 4.5 captures full-20261209-201817 / -203438 / -205116, client 337337): the balance ends with
                // premium_week_cap 0, premium false and redeemReset null after week_cap; a 337337 commander gets them (docs/v2/STORE2.md).
                // The 334925-era official reply carried them too (full-20261027-024126, CONFORMANCE.md SHAPE row), but the legacy answer
                // stays the short shape it always had (unchanged for 334925).
                if (NativeContentBuild.LawAndDisorder(account))
                    return NativeDataReply.Json(new
                    {
                        balance = new
                        {
                            total_balance = account.NativeArx.TotalBalance,
                            current_week_earnings = 0,
                            earned_delta = 0,
                            earned_delta_combat = 0,
                            earned_delta_trade = 0,
                            earned_delta_exploration = 0,
                            earned_delta_other = 0,
                            week_cap = 400,
                            premium_week_cap = 0,
                            premium = false,
                            redeemReset = (string?)null
                        }
                    });
                return NativeDataReply.Json(new
                {
                    balance = new
                    {
                        total_balance = account.NativeArx.TotalBalance,
                        current_week_earnings = 0,
                        earned_delta = 0,
                        earned_delta_combat = 0,
                        earned_delta_trade = 0,
                        earned_delta_exploration = 0,
                        earned_delta_other = 0,
                        week_cap = 400
                    }
                });
            case FssSignals:
                foreach (var name in (ReadOnlySpan<string>)["systemAddr", "systemAddress"])
                {
                    if (!fields.TryGetValue(name, out var asked)) continue;
                    if (!ulong.TryParse(asked, NumberStyles.None, CultureInfo.InvariantCulture, out var system) || system != save.Profile.CurrentSystem)
                        throw new NativeDataException(404, "This system is outside the selected local world.");
                }
                return NativeDataReply.Json(new { settings = new { fssSignalMode = 3 }, signals = Array.Empty<object>() });
            case CodexSummary:
                return NativeDataReply.Json(new { regions = Array.Empty<object>() });
            case TradeSystems:
                // The systems whose markets the commander knows. The galaxy map asks starsystem/marketdata only for systems of this list, and its Services
                // filter lights only systems with that data (client 337337 FUN_143bba950; official capture: 28 of 30 asked systems were listed).
                return NativeDataReply.Json(new { starsystems = account.NativeExploration.TradeSystems(save.Profile.CurrentSystem) });
            default:
                var now = clock is null ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : clock();
                return NativeReputationServices.Document(account, save, RankOrder, now, servedPower ?? (static _ => false), powerRanks?.Invoke());
        }
    }
}
