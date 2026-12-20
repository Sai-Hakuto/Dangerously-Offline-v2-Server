using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// The two message catalogues (English, Simplified Chinese), the display language of the process and the display
/// language of one request. Contract: docs/contracts/strings/AppText.md. The numeric culture is never changed here.
/// </summary>
public static class AppText {
    private const string English = "en-US";
    private const string Chinese = "zh-CN";
    private const string FollowSystem = "system";
    private const string OptionName = "--language";
    private const string EnvironmentName = "EDO_LANGUAGE";
    private const int HeaderLimit = 1024;
    private const int HeaderEntryLimit = 20;

    // Field order matters: the catalogues and the system language are fixed before anything reads them.
    private static readonly FrozenDictionary<string, string> EnglishTexts = ReadCatalogue(English);
    private static readonly FrozenDictionary<string, string> ChineseTexts = ReadCatalogue(Chinese);
    private static readonly string SystemLanguage = LanguageOfCulture(CultureInfo.CurrentUICulture.Name);
    private static readonly AsyncLocal<string?> FlowLanguage = new AsyncLocal<string?>();
    private static volatile string processLanguage = SystemLanguage;

    /// <summary>The request language of this flow when a scope is open, else the process language.</summary>
    public static string Language => FlowLanguage.Value ?? processLanguage;

    public static CultureInfo DisplayCulture {
        get { return CultureOf(Language); }
    }

    public static IReadOnlyDictionary<string, string> Catalog(string language) =>
        LanguageOfCulture(language) == Chinese ? ChineseTexts : EnglishTexts;

    public static string NormalizePreference(string? language) {
        var word = (language ?? "").Trim().ToLowerInvariant();
        return word switch {
            "" or "system" or "auto" => FollowSystem,
            "en" or "en-us" or "en-gb" => English,
            "zh" or "zh-cn" or "zh-hans" or "zh-hans-cn" => Chinese,
            _ => throw new ArgumentException("Unsupported language. Use system, en-US or zh-CN.", nameof(language))
        };
    }

    public static void Apply(string? preference) {
        var chosen = NormalizePreference(preference);
        if (chosen == FollowSystem) chosen = SystemLanguage;
        processLanguage = chosen;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureOf(chosen);
    }

    public static string[] ConfigureArguments(string[] arguments, string? defaultLanguage = "system") {
        var remaining = new List<string>(arguments.Length);
        var optionsMet = 0;
        string? requested = null;
        for (var position = 0; position < arguments.Length; position++) {
            var argument = arguments[position];
            var separate = argument == OptionName;
            if (!separate && !argument.StartsWith(OptionName + "=", StringComparison.Ordinal)) {
                remaining.Add(argument);
                continue;
            }
            if (optionsMet > 0) throw new ArgumentException("The --language option may be given only once.");
            if (separate && position + 1 >= arguments.Length) throw new ArgumentException("The --language option needs a value: system, en-US or zh-CN.");
            var value = separate ? arguments[++position] : argument[(OptionName.Length + 1)..];
            NormalizePreference(value);
            optionsMet++;
            requested = value;
        }
        Apply(optionsMet > 0 ? requested : Environment.GetEnvironmentVariable("DANGEROUSLYOFFLINE_LANGUAGE") ?? Environment.GetEnvironmentVariable(EnvironmentName) ?? defaultLanguage);
        return [.. remaining];
    }

    public static string Get(string key) {
        if (key is null) throw new ArgumentNullException(nameof(key));
        if (Language == Chinese && ChineseTexts.TryGetValue(key, out var translated)) return translated;
        return EnglishTexts.TryGetValue(key, out var text)
            ? text
            : throw new KeyNotFoundException("No text is defined for the key '" + key + "'.");
    }

    public static string Format(string key, params object?[] values) {
        var template = Get(key);
        return string.Format(DisplayCulture, template, values);
    }

    public static IDisposable UseLanguage(string? acceptLanguage) {
        var scope = new RequestScope(FlowLanguage.Value, CultureInfo.CurrentUICulture);
        var chosen = string.IsNullOrWhiteSpace(acceptLanguage) ? Language : LanguageOfHeader(acceptLanguage);
        FlowLanguage.Value = chosen;
        CultureInfo.CurrentUICulture = CultureOf(chosen);
        return scope;
    }

    /// <summary>Puts back the request language and the UI culture instance that were in force when the scope opened.</summary>
    private sealed class RequestScope(string? outerLanguage, CultureInfo outerCulture) : IDisposable {
        private int closed;

        public void Dispose() {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            FlowLanguage.Value = outerLanguage;
            CultureInfo.CurrentUICulture = outerCulture;
        }
    }

    private static CultureInfo CultureOf(string language) => CultureInfo.GetCultureInfo(language);

    private static string LanguageOfCulture(string name)
        => name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? Chinese : English;

    /// <summary>Accept-Language: the usable entry with the highest weight, the earliest one on a tie, English when none is usable.</summary>
    private static string LanguageOfHeader(string header) {
        if (header.Length > HeaderLimit) return English;
        string? winner = null;
        var winningWeight = 0d;
        var examined = 0;
        foreach (var range in header.AsSpan().Split(',')) {
            if (examined++ == HeaderEntryLimit) break;
            var entry = header.AsSpan(range);
            var tagEnd = entry.IndexOf(';');
            var language = LanguageOfTag(tagEnd < 0 ? entry.Trim() : entry[..tagEnd].Trim());
            if (language is null) continue;
            var weight = 1d;
            if (tagEnd >= 0) {
                var parameter = entry[(tagEnd + 1)..];
                var parameterEnd = parameter.IndexOf(';');
                if (parameterEnd >= 0) parameter = parameter[..parameterEnd];
                if (!TryReadWeight(parameter.Trim(), out weight)) continue;
            }
            if (weight > winningWeight) {
                winner = language;
                winningWeight = weight;
            }
        }
        return winner ?? English;
    }

    private static string? LanguageOfTag(ReadOnlySpan<char> tag) {
        if (tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return Chinese;
        if (tag is "*" || tag.Equals("en", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase)) return English;
        return null;
    }

    /// <summary>"q=" followed by plain digits with at most one decimal point; the weight must lie in (0, 1].</summary>
    private static bool TryReadWeight(ReadOnlySpan<char> parameter, out double weight) {
        weight = 0;
        if (!parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase)) return false;
        var number = parameter[2..];
        var digits = 0;
        var points = 0;
        foreach (var character in number) {
            if (char.IsAsciiDigit(character)) digits++;
            else if (character == '.') points++;
            else return false;
        }
        if (digits == 0 || points > 1) return false;
        return double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out weight)
            && double.IsFinite(weight) && weight > 0 && weight <= 1;
    }

    /// <summary>Reads one embedded catalogue: a flat JSON object of strings. Anything else is a build defect and fails type initialisation.</summary>
    private static FrozenDictionary<string, string> ReadCatalogue(string language) {
        var resource = "Localization." + language + ".json";
        using var stream = typeof(AppText).GetTypeInfo().Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("The embedded catalogue " + resource + " is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        ReadOnlySpan<byte> utf8 = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) utf8 = utf8[3..];

        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException(resource + ": the root must be a JSON object.");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
            var key = reader.GetString()!;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                throw new InvalidDataException(resource + ": the value of '" + key + "' must be a string.");
            if (!texts.TryAdd(key, reader.GetString()!))
                throw new InvalidDataException(resource + ": the key '" + key + "' occurs twice.");
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new InvalidDataException(resource + ": unexpected content after the catalogue object.");
        return texts.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
