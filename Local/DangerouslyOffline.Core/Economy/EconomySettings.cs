namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Host-level economy switches read from server.json <c>online.economy</c> (docs/ECONOMY-DYNAMIC.md §5, docs/ECONOMY-LIVE.md §6). Deliberately
/// not an EDO_* variable: these are host-level switches of server.json, each with a row in <see cref="Settings.GameSettingsRegistry"/>.
/// Absent block or member = off.
/// </summary>
/// <param name="StateMarketEffects">The INFERRED state-consequence layer (<see cref="EconomyModelOptions.StateConsequences"/>); default off.</param>
/// <param name="LiveStates">Live economy phase 1: the seeded state schedule (<see cref="LiveStateSchedule"/>) over documents, markets, news and
/// mission giver states; default off.</param>
/// <param name="LiveBoard">Live economy phase 2: mission hooks that read each station's demand/supply view (<see cref="StationTradeView"/>):
/// goods asked for and offered, scarcity rewards, state-gated evacuations; default off. Independent of <paramref name="LiveStates"/> (without it
/// the hooks see the pack and BGS states only).</param>
/// <param name="PassengerRoutes">The passenger route network (testing_tools/living-world/backend/PASSENGER-ROUTES.md): at a route hub, bulk and VIP lounge offers go to linked hubs and named
/// route endpoints (capitals, Powerplay headquarters, tourist systems, the Robigo and Sothis runs) as well as nearby systems; default off.</param>
/// <param name="PassengerLongRange">The official long-distance expedition template 80093 (PASSENGER-ROUTES.md section 6): lounge offers to far populated systems, a round trip back to the giver; default off. The family also needs its EDO_MISSION_OPTIN key LongDistanceExpedition.</param>
/// <param name="LiveImpact">Live economy phase 3: completed missions move each faction's economy and security levels; crossing a threshold starts Boom, Bust, Civil Unrest and the like as
/// real states; deliveries shorten crises; reward options name the official state effect (docs/ECONOMY-LIVE.md section 10); default off. Needs <paramref name="LiveStates"/> for the states
/// (the host warns and leaves the layer off otherwise).</param>
/// <param name="NeighbourField">Live economy phase 4, first slice: shortages and gluts spread to systems within 20 ly as bounded factors on their rows (docs/ECONOMY-LIVE.md section 11); default off. Needs <paramref name="LiveStates"/>.</param>
/// <param name="ColonyLevels">A colony's security, wealth, standard of living, development, tech level, population and links follow its finished facilities'
/// catalogue effects (docs COLONY-LEVELS-PIRACY-BRIEF slice A, decisions D51-D53); default off. TEST server only until the owner test.</param>
/// <param name="ColonyPiracy">Pirate Base installations pay the architect a daily kickback of 25 % of the simulated goods losses within 20 ly and show Pirate Attack
/// (slice B, D54); default off; needs <paramref name="ColonyLevels"/>.</param>
/// <param name="ColonyPiracyAnarchy">A colony whose catalogue security sum stays at -8 or below for 7 days turns Anarchy, and back after 7 days at 0 or above
/// (slice B5, D55); default off; needs <paramref name="ColonyPiracy"/>.</param>
/// <param name="OpportunisticSellPercent">The bottom buy price in percent of the galactic mean (<see cref="EconomyModelOptions.OpportunisticSellRate"/>): a full station
/// market buys every legal good it does not trade at that price, and a buy-only row sells back at it (owner decision 2026-11-24); default 10, 0 turns it off, at most 100.</param>
public sealed record EconomySettings(bool StateMarketEffects=false,bool LiveStates=false,bool LiveBoard=false,bool PassengerRoutes=false,bool PassengerLongRange=false,bool LiveImpact=false,bool NeighbourField=false,
    bool ColonyLevels=false,bool ColonyPiracy=false,bool ColonyPiracyAnarchy=false,int OpportunisticSellPercent=EconomySettings.DefaultOpportunisticSellPercent)
{
    public const int DefaultOpportunisticSellPercent=10;
    /// <summary>The market options with these switches applied over <paramref name="options"/>.</summary>
    public EconomyModelOptions Apply(EconomyModelOptions options)
    {
        if(OpportunisticSellPercent is <0 or >100)throw new InvalidDataException("online.economy.opportunisticSellPercent must be 0..100.");
        return options with{StateConsequences=StateMarketEffects,OpportunisticSellRate=OpportunisticSellPercent/100.0};
    }
}
