using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Lithuanian, Estonian and Latvian texts of the terminal API (TerminalLanguage): the embedded catalogues Resources/i18n/{lt,et,lv}.json, keyed by the
/// English source text. testing_tools/i18n/extract.py writes them from the source (every <c>Tr</c>/<c>En</c> literal) and keeps the
/// translations; a translator fills only the field named after the language. A missing, empty or unsafe translation falls back to English.
/// <para>Loaded once per language. An entry is rejected (English is used) when its leading/trailing whitespace, line breaks or composite
/// placeholders (<c>{0}</c>, <c>{1:N0}</c>) differ from the key's, or when its braces do not form a valid format: a fragment such as
/// <c>"trip "</c> is concatenated with a number, and a broken format would throw inside the request.</para>
/// </summary>
internal static partial class TerminalCatalogue
{
    private static readonly Lazy<FrozenDictionary<string,string>> lithuanian=new(()=>Load("lt"));
    private static readonly Lazy<FrozenDictionary<string,string>> estonian=new(()=>Load("et"));
    private static readonly Lazy<FrozenDictionary<string,string>> latvian=new(()=>Load("lv"));

    /// <summary>The translation of <paramref name="english"/> for <paramref name="code"/> (lt, et, lv), or the English text.</summary>
    internal static string Text(string code,string english)=>Of(code) is {} table&&table.TryGetValue(english,out var text)?text:english;
    /// <summary>The loaded (accepted) translations of a language; null for a language without a catalogue.</summary>
    internal static FrozenDictionary<string,string>? Of(string code)=>overrides.Value is {} test&&test.Code==code?test.Table
        :code switch{"lt"=>lithuanian.Value,"et"=>estonian.Value,"lv"=>latvian.Value,_=>null};

    /// <summary>Test seam: the current async flow reads <paramref name="table"/> (parsed like a catalogue) for <paramref name="code"/> until disposed.</summary>
    internal static IDisposable Use(string code,FrozenDictionary<string,string> table)
    {var previous=overrides.Value;overrides.Value=(code,table);return new Restore(previous);}
    private static readonly AsyncLocal<(string Code,FrozenDictionary<string,string> Table)?> overrides=new();
    private sealed class Restore((string Code,FrozenDictionary<string,string> Table)? previous):IDisposable{public void Dispose()=>overrides.Value=previous;}

    internal static FrozenDictionary<string,string> Load(string code)
    {
        using var stream=typeof(TerminalCatalogue).Assembly.GetManifestResourceStream(ResourceName(code));
        if(stream is null)return FrozenDictionary<string,string>.Empty;
        return Parse(stream,code);
    }
    internal static string ResourceName(string code)=>"DangerouslyOffline.Core.i18n."+code+".json";

    /// <summary>The accepted entries of a catalogue document (see the class summary); a malformed document loads as empty, never fails a request.</summary>
    internal static FrozenDictionary<string,string> Parse(Stream json,string code)
    {
        var table=new Dictionary<string,string>(StringComparer.Ordinal);
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});
            if(!document.RootElement.TryGetProperty("entries",out var entries)||entries.ValueKind!=JsonValueKind.Array)return table.ToFrozenDictionary(StringComparer.Ordinal);
            foreach(var entry in entries.EnumerateArray())
            {
                if(entry.ValueKind!=JsonValueKind.Object||!entry.TryGetProperty("key",out var key)||key.ValueKind!=JsonValueKind.String
                   ||!entry.TryGetProperty(code,out var value)||value.ValueKind!=JsonValueKind.String)continue;
                var english=key.GetString()!;var text=value.GetString()!;
                if(Accepted(english,text))table[english]=text;
            }
        }
        catch(JsonException){table.Clear();}
        return table.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>True when <paramref name="text"/> may replace <paramref name="english"/> (the same rules as extract.py's check).</summary>
    internal static bool Accepted(string english,string text)
    {
        if(english.Length==0||text.Length==0||text.Trim().Length==0)return false;
        if(char.IsWhiteSpace(english[0])!=char.IsWhiteSpace(text[0])||char.IsWhiteSpace(english[^1])!=char.IsWhiteSpace(text[^1]))return false;
        if(english.Count(c=>c=='\n')!=text.Count(c=>c=='\n'))return false;
        var expected=Holes(english);
        if(!expected.SequenceEqual(Holes(text).Order(StringComparer.Ordinal)))return false;
        // A text with braces must stay a valid composite format when the key is one (Tr(ru,en,args) formats the translation), and literal
        // braces in a key without placeholders must stay as they are.
        if(expected.Count>0)
        {
            try{_=string.Format(System.Globalization.CultureInfo.InvariantCulture,text,new object?[64]);}
            catch(FormatException){return false;}
        }
        else if(text.Count(c=>c is '{' or '}')!=english.Count(c=>c is '{' or '}'))return false;
        return true;
    }
    private static List<string> Holes(string text)=>Placeholder().Matches(text.Replace("{{","",StringComparison.Ordinal).Replace("}}","",StringComparison.Ordinal))
        .Select(match=>match.Value).Order(StringComparer.Ordinal).ToList();
    [GeneratedRegex(@"\{\d+(,-?\d+)?(:[^{}]*)?\}")]
    private static partial Regex Placeholder();
}
