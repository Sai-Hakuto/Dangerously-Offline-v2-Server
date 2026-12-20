namespace DangerouslyOffline.Core;

/// <summary>
/// The game's language per account, for server texts the game renders outside a request that names it (owner report 2026-11-13: English is the
/// primary language; with an English game every server text must be readable, the English font has no Cyrillic glyphs).
/// <para>EVIDENCE: the game sends its language only as the <c>language</c> query of some native reads (the login set: loadingscreentips,
/// engineer list, news, powers list; RouteCoverageTests); <c>user/textchatlog</c>, which carries the chat commands, has none. So
/// <see cref="Observe"/> stores the code of the account's latest native request that carried one (commander/login too, when it does) in
/// <see cref="AccountState.GameLanguage"/>, which the state file keeps across a host restart; a mail written later (a chat command answer) or a
/// scan without <c>language</c> reads it with <see cref="Of"/>. Same rule as the news (<see cref="NativeNewsLanguage.Normalize"/>): ru (any regional
/// form) is Russian, every other value (en, de, fr, es, pt-BR...) is English, and an account never seen with a language is English.</para>
/// <para>Native game routes only: the terminal add-on sends <c>language=en</c> for an English terminal whatever the game's language, and its
/// requests never reach the native dispatch (TerminalApi); the guard poll route (<c>/2.0/elite/edo/</c>) is ours, not the game's.</para>
/// </summary>
internal static class NativeGameLanguage
{
    /// <summary>Stores the request's <c>language</c> on <paramref name="account"/> (inside the caller's transaction) when <paramref name="path"/> is a
    /// native game route carrying one. Writes only on a change.</summary>
    internal static void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> fields)
    {
        if(!path.StartsWith("/2.0/elite/",StringComparison.Ordinal)||path.StartsWith("/2.0/elite/edo/",StringComparison.Ordinal))return;
        if(fields.TryGetValue("language",out var language)&&!string.IsNullOrWhiteSpace(language)&&NativeNewsLanguage.Normalize(language) is var code&&account.GameLanguage!=code)
            account.GameLanguage=code;
    }
    /// <summary>ru or en: the account's latest observed game language; en when none was observed (or the stored value is not ru).</summary>
    internal static string Of(AccountState account)=>account.GameLanguage=="ru"?"ru":"en";
    /// <summary>True only when the account's game was last seen in Russian.</summary>
    internal static bool Russian(AccountState account)=>Of(account)=="ru";
}
