namespace DangerouslyOffline.Core;

/// <summary>POLICY: an on-foot mission belongs to one concrete tab (All remains an aggregate).
/// EVIDENCE: official 334925 queries include category43 in BOTH Combat and Support and returned
/// template80055 in both (2026-10-31 044401 and083058). Keep the real category, resolve the overlap here.</summary>
internal static class NativeOnFootBoardTabs
{
    internal enum Tab{Combat,Support,Salvage,Disruption,Infiltration,Transportation}
    private static readonly IReadOnlyDictionary<Tab,uint[]> Categories=new Dictionary<Tab,uint[]>
    {
        [Tab.Combat]=[59,41,61,43,62,44,45,71,72],
        [Tab.Support]=[64,49,43],
        [Tab.Salvage]=[66,51],
        [Tab.Disruption]=[65,50,63,48],
        [Tab.Infiltration]=[67,68,69,70],
        [Tab.Transportation]=[46,52,53,55,54]
    };
    internal static Tab? Of(NativeMissionFamily family)=>family.OnFootBoard?OfCategory(family.Category):null;
    private static Tab? OfCategory(uint category)
    {
        if(category==43)return Tab.Combat; // Support's category43 is the native overlap.
        foreach(var pair in Categories)if(pair.Value.Contains(category))return pair.Key;
        return null;
    }
    /// <summary>
    /// POLICY (digest, RPC82): the category an on-foot offer is counted under in the digest. The client sums each tab's categories from the digest, so
    /// a category listed by two tabs (43, Combat and Support) would show a count in both while only one tab lists the offer (<see cref="Includes"/>).
    /// An offer whose own category is shared is counted under the first category of its tab that no other tab lists (43 in Combat: 59); every
    /// other offer keeps its own category. The offer message itself keeps the captured category. LIVE CHECK: if the client misbehaves, the
    /// fallback is the official behaviour (the offer listed and counted in both tabs).
    /// </summary>
    internal static uint DigestCategory(NativeMissionFamily family)
    {
        if(!family.OnFootBoard||Of(family) is not {} tab||Categories.Count(pair=>pair.Value.Contains(family.Category))<2)return family.Category;
        foreach(var category in Categories[tab])
            if(Categories.All(pair=>pair.Key==tab||!pair.Value.Contains(category)))return category;
        return family.Category;
    }
    internal static bool Includes(NativeMissionFamily family,IReadOnlyList<uint> requested)
    {
        var set=requested.ToHashSet();
        foreach(var pair in Categories)
            if(set.SetEquals(pair.Value))return Of(family)==pair.Key;
        // All and bounded direct category queries preserve their original category semantics.
        return true;
    }
}
