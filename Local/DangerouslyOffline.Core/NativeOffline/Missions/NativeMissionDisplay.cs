namespace DangerouslyOffline.Core;

/// <summary>
/// The game language of the mission call being answered, for the few mission texts the server composes from captured data in the capture language
/// (owner report 2026-11-17, English client: sightseeing destinations showed "CD-33 8748 — маяк для посетителей" as boxes). Captured tourist beacon
/// names (space-sites.json) are Russian; the optional poi-labels.json sidecar holds their ru/en pairs (<see cref="NativePoiLabels"/>), which the
/// starsystem GET already projects but the mission board never read.
/// <para><see cref="NativeMissionServices.Handle"/> opens a <see cref="Scope"/> with the account's game language (<see cref="NativeGameLanguage"/>) and
/// the call's world for the whole call (board, accept, transition, record and variables maps), so offers and accepted missions are rendered in the
/// language of the game reading them, also for stops stored before this rule (the stop keeps its captured name; only the served text changes).
/// Outside a scope (board warm-up, direct family calls in tests) the language is English (as <see cref="NativeGameLanguage.Of"/> for an account never
/// seen) with no labels.</para>
/// <para>POLICY: Russian serves the captured name (or the label's ru title for a non-Russian source); English serves the label's en title, else the
/// captured name when it has no Cyrillic, else the client's English text of the beacon's tourist key when the captured name proves that key
/// (<see cref="NativeSightseeingCatalogue.Match"/>, 2026-11-18), else the stop's system name (no authored translation, docs T8). New English boards do
/// not draw a beacon that would need the system-name fallback (<see cref="NativeSightseeingFamily.Candidates"/>).</para>
/// </summary>
internal static class NativeMissionDisplay
{
    private sealed record State(bool Russian,INativeMissionWorld? World);
    private static readonly AsyncLocal<State?> current=new();

    /// <summary>True when the mission call being answered comes from a game last seen in Russian.</summary>
    internal static bool Russian=>current.Value?.Russian==true;

    /// <summary>Sets the game language and world of a mission call for the current flow; the previous value comes back on dispose.</summary>
    internal static IDisposable Scope(bool russian,INativeMissionWorld? world)
    {
        var previous=current.Value;current.Value=new(russian,world);
        return new Restore(previous);
    }
    private sealed class Restore(State? previous):IDisposable{public void Dispose()=>current.Value=previous;}

    /// <summary>The served name of a tourist beacon (captured <paramref name="name"/> at <paramref name="site"/> of <paramref name="system"/>) in the
    /// current language, or null when English has no readable name for it (no label and Cyrillic in the captured name).</summary>
    /// <param name="world">The labels' source; null: the current call's world.</param>
    internal static string? TouristSiteName(INativeMissionWorld? world,ulong system,ulong site,string name)
    {
        var state=current.Value;
        var russian=state?.Russian==true;
        var label=(world??state?.World)?.TouristTitle(system,site,name);
        // An English title that is itself Cyrillic (a label whose en side repeats the Russian source) is no English name.
        if(label is var (ru,en)&&Usable(russian?ru:en) is {} title&&(russian||!NativeNewsLanguage.Cyrillic(title)))return title;
        if(russian||!NativeNewsLanguage.Cyrillic(name))return name;
        // The client's own English text of this beacon's tourist key, when the captured name (or its label) proves the key (NativeSightseeingCatalogue).
        return NativeSightseeingCatalogue.Bundled.Match(site,name,label)?.En is {} english&&Usable(english) is {} fallback&&!NativeNewsLanguage.Cyrillic(fallback)?fallback:null;
    }
    /// <summary>The served name of a stored sightseeing stop: <see cref="TouristSiteName"/> with the call's world, else the stop's system name.</summary>
    internal static string TouristSiteName(NativeTouristStop stop)=>TouristSiteName(null,stop.System,stop.Site,stop.Name)??stop.SystemName;
    /// <summary>A captured proper name (megaship) the current language can show: any name for Russian, a name without Cyrillic for English.</summary>
    internal static bool Readable(string name)=>Russian||!NativeNewsLanguage.Cyrillic(name);

    /// <summary>A label title fit for the mission texts that carry stop names (variables "#key=value", lists joined with ", "): bounded, no control
    /// character and none of the variable separators; else null (the caller falls back).</summary>
    private static string? Usable(string? title)=>title is {Length:>0 and <=128}&&!title.Any(c=>char.IsControl(c)||c is ':' or ';' or '#' or '$' or '|' or '£')?title:null;
}
