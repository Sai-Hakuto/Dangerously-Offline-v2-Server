using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The language of the terminal request being answered (owner report 2026-11-10: the terminal must follow the game's language; 2026-11-13:
/// EDO's own UI also speaks Lithuanian and Estonian; 2026-12-06: Latvian). Codes: <c>ru</c>, <c>en</c>, <c>lt</c>, <c>et</c>, <c>lv</c> (<see cref="Codes"/>).
/// <para>The add-on sends <c>language=en</c> on every request of a non-Russian terminal and, since the four-language add-on, also
/// <c>uiLanguage=ru|en|lt|et|lv</c> (since the English-default add-on on every request, Russian included); <see cref="FromFields"/> prefers
/// <c>uiLanguage</c>, then <c>language</c>. TerminalApi.HandleAsync sets it for the whole request (an AsyncLocal: it flows into the read task and
/// the store transaction). Owner 2026-11-13: English is the main language. Absent or unknown: English (<see cref="Default"/>), so an older
/// add-on of a Russian game, which sends no field, now gets English texts (wanted: Russian only when chosen).</para>
/// <para>Outside a terminal request (no language set: the game's own routes, background refreshes) <see cref="Code"/> stays Russian: that is the
/// canonical language of persisted texts (wallet rows, carrier ledger notes, rumours), which the terminal translates when it reads them for a
/// non-Russian request. Game-facing texts follow the account's game language instead (NativeGameLanguage).</para>
/// <para>Every display text the terminal API returns is written as <c>Tr("Russian", "English")</c> (or <c>Tr(ru, en, args)</c> for a composite
/// format); codes, ids and parsed values are not. The English text is ASCII and is the catalogue key: <c>lt</c>/<c>et</c> look it up in
/// <see cref="TerminalCatalogue"/> (Resources/i18n/{lt,et,lv}.json) and fall back to English. Code that only builds English text (a branch on
/// <see cref="English"/>) wraps its literals in <see cref="En(string)"/> so they translate too. <see cref="English"/> means "not Russian":
/// every English-side path also serves lt/et/lv.</para>
/// <para>The event stream of an account (TerminalEventBus) follows the language of that account's latest terminal request
/// (<see cref="ViewerLanguage"/>), whoever made the update.</para>
/// </summary>
internal static class TerminalLanguage
{
    internal const string Russian="ru";
    /// <summary>The language of a terminal request when nothing names one (an absent or unknown field) and of an account whose terminal never asked.</summary>
    internal const string Default="en";
    /// <summary>Every language EDO's own UI speaks.</summary>
    internal static readonly IReadOnlyList<string> Codes=["ru","en","lt","et","lv"];
    private static readonly AsyncLocal<string?> current=new();

    /// <summary>The current request's language code (ru, the canonical language of persisted texts, when no terminal request is being answered).</summary>
    internal static string Code=>current.Value??Russian;
    /// <summary>True while a non-Russian terminal request is being answered: en, lt, et and lv all take the English-side code paths.</summary>
    internal static bool English=>Code!=Russian;

    /// <summary>The text in the language of the current terminal request: Russian, English, or the catalogue's lt/et/lv text of the English one.</summary>
    internal static string Tr(string ru,string en)=>current.Value switch{null or Russian=>ru,"en"=>en,var code=>TerminalCatalogue.Text(code,en)};
    /// <summary>A composite format (<c>{0}</c>, <c>{1:N0}</c>) in the language of the request, filled with <paramref name="args"/> (invariant culture).
    /// The English format is the catalogue key; a translation whose placeholders differ from it is never loaded.</summary>
    internal static string Tr(string ru,string en,params object?[] args)=>string.Format(CultureInfo.InvariantCulture,Tr(ru,en),args);
    /// <summary>English-only display text (a branch that already runs only when <see cref="English"/>): the English text, or its lt/et/lv translation.</summary>
    internal static string En(string en)=>current.Value is null or Russian or "en"?en:TerminalCatalogue.Text(current.Value,en);
    /// <summary>English-only composite format, see <see cref="En(string)"/>.</summary>
    internal static string En(string en,params object?[] args)=>string.Format(CultureInfo.InvariantCulture,En(en),args);

    /// <summary>A supported code for a field value (a regional form such as en-GB or lt-LT too), or null.</summary>
    internal static string? Parse(string? field)=>field?.Split('-','_')[0].Trim().ToLowerInvariant() switch{"ru"=>"ru","en"=>"en","lt"=>"lt","et"=>"et","lv"=>"lv",_=>null};
    /// <summary>True only for the field value "en" (a regional form such as en-GB too): the <c>language</c> field of every add-on.</summary>
    internal static bool IsEnglish(string? field)=>NativeNewsLanguage.Known(field)=="en";
    /// <summary>The request's language from its fields: <c>uiLanguage</c> when it names a supported code, else <c>language</c> when it does
    /// (ru, en; a regional form too), else <see cref="Default"/> (English).</summary>
    internal static string FromFields(IReadOnlyDictionary<string,string>? fields)
        =>Parse(fields?.GetValueOrDefault("uiLanguage"))??Parse(fields?.GetValueOrDefault("language"))??Default;

    /// <summary>Sets the request's language for the current async flow (TerminalApi.HandleAsync; the caller's flow is restored when it returns).</summary>
    internal static void Set(string code)=>current.Value=Parse(code)??Default;
    /// <summary>For a synchronous caller that is not an async method (tests, a Russian-only refresh): the previous value comes back on dispose.</summary>
    internal static IDisposable Scope(string code){var previous=current.Value;current.Value=Parse(code)??Default;return new Restore(previous);}
    /// <summary>English (true) or Russian (false), see <see cref="Scope(string)"/>.</summary>
    internal static IDisposable Scope(bool english)=>Scope(english?"en":Russian);
    private sealed class Restore(string? previous):IDisposable{public void Dispose()=>current.Value=previous;}

    /// <summary>Accounts whose last terminal request asked for a language other than <see cref="Default"/> (English), with that language. Each
    /// account has its own event stream (TerminalEventBus, read only by that commander's terminal), so its events are rendered in the language of
    /// its terminal; every other account is English.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> viewers=new(StringComparer.Ordinal);
    /// <summary>TerminalApi.HandleAsync: the language of this account's terminal (its latest request).</summary>
    internal static void Remember(string account,string code){var known=Parse(code)??Default;if(known!=Default)viewers[account]=known;else viewers.TryRemove(account,out _);}
    /// <summary>English (true) or Russian (false), see <see cref="Remember(string,string)"/>.</summary>
    internal static void Remember(string account,bool english)=>Remember(account,english?"en":Russian);
    /// <summary>The language of the account's terminal (its latest request); <see cref="Default"/> when it never asked for another one.</summary>
    internal static string ViewerLanguage(string account)=>viewers.TryGetValue(account,out var code)?code:Default;
    /// <summary>True when the account's terminal last asked for a language other than <see cref="Default"/> (English).</summary>
    internal static bool Viewer(string account)=>viewers.ContainsKey(account);
}
