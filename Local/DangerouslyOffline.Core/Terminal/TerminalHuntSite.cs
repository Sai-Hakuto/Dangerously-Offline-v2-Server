using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Read-only F10 projection of active settlements in one served system.</summary>
internal sealed record TerminalHuntSite(ulong Market, string Name, string Body, string Owner)
{
    internal static TerminalHuntSite[] From(SystemEconomy system, SystemBodySites? sites,
        IReadOnlyDictionary<ulong, ServedSettlement> served)
    {
        if (sites is null || sites.Address != system.Address || served.Count == 0) return [];
        var result = new List<TerminalHuntSite>();
        foreach (var market in system.Markets)
        {
            if (!served.TryGetValue(market.MarketId, out var state) || !state.MissionTarget || state.Offline ||
                !sites.Sites.TryGetValue(market.MarketId, out var body) || body.Secret ||
                string.IsNullOrWhiteSpace(body.BodyName) || string.IsNullOrWhiteSpace(market.Name) ||
                string.IsNullOrWhiteSpace(market.ControllingFaction)) continue;
            result.Add(new(market.MarketId, market.Name, body.BodyName, market.ControllingFaction));
        }
        return result.ToArray();
    }

    internal static IEnumerable<TerminalHuntSite> Examples(IReadOnlyList<TerminalHuntSite> sites, NativeMissionOffer offer)
    {
        var choices = sites.Where(s => string.Equals(s.Owner, offer.DestinationFactionName, StringComparison.OrdinalIgnoreCase)
            && (offer.SettlementSite == 0 || s.Market == offer.DestinationMarket))
            .OrderByDescending(s => s.Market == offer.DestinationMarket).ThenBy(s => s.Market).ToArray();
        if (choices.Length == 0) yield break;
        var first = choices[0];
        yield return first;
        var second = choices.Where(s => s.Market != first.Market && (s.Body != first.Body || s.Name != first.Name))
            .OrderByDescending(s => s.Body != first.Body).FirstOrDefault();
        if (second is not null) yield return second;
    }
}
