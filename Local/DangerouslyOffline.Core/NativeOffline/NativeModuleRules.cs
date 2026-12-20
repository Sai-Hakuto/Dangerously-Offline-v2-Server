namespace DangerouslyOffline.Core;

/// <summary>
/// Rules for client module clones (testing_tools/mod-manager module.clone), carried by the reference price list as optional members:
/// moduleCargoCapacity (symbol → tons: a clone rack holds this instead of its donor's 2^N) and moduleHulls (symbol → the hull symbols
/// that may fit it, the client's fittable hull list). Both are keyed by the module symbol, case-insensitive. A file without the
/// members has no rules, so every official module answers exactly as before.
/// </summary>
internal sealed class NativeModuleRules
{
    /// <summary>
    /// POLICY: the private id block of module clones (mod manager module.clone). A clone is sold only where its package lists it (the price list's
    /// ordinaryOutfitting supplement), never by a rule that stocks every priced module (colony ports, carrier shipyard contracts).
    /// </summary>
    internal const uint FirstCloneId=1_900_300_000,LastCloneId=1_900_399_999;
    internal static bool IsClone(uint id)=>id is >=FirstCloneId and <=LastCloneId;
    internal static readonly NativeModuleRules Empty=new(new Dictionary<string,long>(),new Dictionary<string,IReadOnlyList<string>>());
    internal IReadOnlyDictionary<string,long> CargoCapacity{get;}
    internal IReadOnlyDictionary<string,IReadOnlyList<string>> Hulls{get;}
    internal NativeModuleRules(IReadOnlyDictionary<string,long> cargoCapacity,IReadOnlyDictionary<string,IReadOnlyList<string>> hulls)
    {
        CargoCapacity=new Dictionary<string,long>(cargoCapacity,StringComparer.OrdinalIgnoreCase);
        Hulls=new Dictionary<string,IReadOnlyList<string>>(hulls,StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>Whether <paramref name="module"/> may be fitted to <paramref name="hull"/>: unrestricted modules always, a restricted one only
    /// on a listed hull (case-insensitive) and never without a known hull.</summary>
    internal bool AllowsHull(string module,string? hull)=>!Hulls.TryGetValue(module,out var hulls)
        ||hull is not null&&hulls.Any(value=>string.Equals(value,hull,StringComparison.OrdinalIgnoreCase));
    /// <summary>The explicit capacity of a clone rack, or null for every other module.</summary>
    internal long? Capacity(string module)=>CargoCapacity.TryGetValue(module,out var tons)?tons:null;

    private static readonly AsyncLocal<NativeModuleRules?> scoped=new();
    private static readonly Lazy<NativeReferencePriceSource> environment=new(NativeReferencePriceSource.FromEnvironment);
    /// <summary>
    /// The rules of the running server: the price list at EDO_REFERENCE_PRICES (loaded and retried like the shipyard's), or a scoped table
    /// (<see cref="Use"/>, tests). Static so the static slot and capacity rules (<see cref="NativeShipyardServices.Fits(string?,string,string?,string)"/>,
    /// <see cref="NativeStationModel.CargoCapacity(NativeShipSnapshot)"/>) and their callers all see the same table. Without a price list a clone
    /// rack counts as its donor (less than the client shows, so buys are refused rather than overfilled) and nothing is restricted; purchases
    /// are refused anyway while the price list is missing.
    /// </summary>
    internal static NativeModuleRules Current=>scoped.Value??environment.Value.Get()?.ModuleRules??Empty;
    /// <summary>Uses <paramref name="rules"/> in this async flow until the result is disposed.</summary>
    internal static IDisposable Use(NativeModuleRules rules)
    {
        var previous=scoped.Value;scoped.Value=rules;
        return new Restore(()=>scoped.Value=previous);
    }
    private sealed class Restore(Action action):IDisposable{public void Dispose()=>action();}
}
