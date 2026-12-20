namespace DangerouslyOffline.Core;

/// <summary>
/// The shipyard contracts of this host (CARRIER-CONTRACTS.md): the TEST-only switch, the shipyard catalogue (prices, module catalogue, unlocks) and the staged
/// technology broker list the contract catalogue is built from. Off (the default): the terminal's contract endpoints answer 404 and no contract can be
/// ordered; a contract already ordered on a TEST host is still charged, delivered and sold, so nothing a commander paid for is stranded.
/// </summary>
internal sealed class NativeCarrierContractService(ShipyardCatalogue shop,Func<IReadOnlyCollection<string>> brokerSymbols)
{
    internal const string Variable="EDO_CARRIER_CONTRACTS";
    internal bool Enabled{get;set;}
    internal ShipyardCatalogue Shop=>shop;
    internal IReadOnlyCollection<string> BrokerSymbols()=>brokerSymbols();
    internal IReadOnlyList<ContractOffer> Catalogue(AccountState account)=>NativeCarrierContractRules.Catalogue(account,shop,brokerSymbols());

    /// <summary>1, on or true (case-insensitive) turns the contracts on; anything else, or unset, leaves them off.</summary>
    internal static bool EnabledFromValue(string? value)=>value?.Trim().ToLowerInvariant() is "1" or "on" or "true";
    internal static bool EnabledFromEnvironment()=>EnabledFromValue(Environment.GetEnvironmentVariable(Variable));
}
