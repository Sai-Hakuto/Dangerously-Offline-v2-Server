namespace DangerouslyOffline.Client;

/// <summary>
/// The game's interface language, as the official launcher selects it. Evidence (build 334925 install):
/// ClientSupport.dll <c>Run</c> appends <c>"/language " + m_runLanguage</c> to the game's target options, unquoted, before
/// <c>/steam</c> and <c>/vr|/novr</c>; EDLaunch's CBViewModel sets it from <c>Resources.GameLanguage</c> of the launcher's UI-culture
/// satellite (LocalResources.resources.dll), whose raw bytes are e.g. <c>Russian\\RU</c> (two backslashes). The game binary lists
/// <c>language</c> beside <c>novr</c>/<c>steam</c> among its switches, and official Russian journals report <c>"language":"Russian/RU"</c>.
/// Only these exact values are accepted: the value is spliced into a CreateProcess command line.
/// </summary>
public static class GameLanguage
{
    /// <summary>Launcher culture folder name to the official run value (en is the main assembly, the others the satellites).</summary>
    public static IReadOnlyDictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["en"] = @"English\\UK", ["de"] = @"German\\DE", ["es"] = @"Spanish\\ES",
        ["fr"] = @"French\\FR", ["pt-BR"] = @"Portuguese\\BR", ["ru"] = @"Russian\\RU"
    };

    /// <summary>True for "" (the game's own default: no switch) and the known culture codes.</summary>
    public static bool IsValid(string? code) => string.IsNullOrEmpty(code) || Values.ContainsKey(code);

    /// <summary>The official switch for a culture code, or null for the default. Unknown codes are rejected.</summary>
    public static string? Switch(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        return Values.TryGetValue(code, out var value) ? "/language " + value : throw new ArgumentException("Unsupported game language: " + code);
    }

    /// <summary>
    /// The owned offline game's command line. Without a language it is byte-identical to the historical line
    /// (<c>"EXE" "ServerToken 0.. 0.. " /novr</c>); with one, the official switch precedes <c>/novr</c> as in the launcher.
    /// </summary>
    public static string CommandLine(string executable, string? code)
    {
        var zeros = new string('0', 64);
        var language = Switch(code);
        return '"' + executable + "\" \"ServerToken " + zeros + " " + zeros + " \"" + (language is null ? "" : " " + language) + " /novr";
    }
}
