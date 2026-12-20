using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>Presentation policy only. Never changes stored identities or pretends to translate prose.</summary>
internal static class NativeNewsLanguage
{
    internal const string MissingText="English text is not available for this update.";
    internal static string? Known(string? language)=>language?.Split('-','_')[0].ToLowerInvariant() switch{"ru"=>"ru","en"=>"en",_=>null};
    internal static string Normalize(string? language)=>Known(language)??"en";
    internal static string Audience(string? language)=>Known(language)??language??"en";
    internal static bool Cyrillic(string text)=>text.Any(Cyrillic);
    private static bool Cyrillic(char c)=>c is >= '\u0400' and <= '\u052f' or >= '\u1c80' and <= '\u1c8f' or >= '\ua640' and <= '\ua69f';
    internal static string Prose(string text,bool russian,string fallback)=>russian||!Cyrillic(text)?text:fallback;
    /// <summary>Root-approved deterministic display transliteration of proper/user names, not an official name mapping.</summary>
    internal static string Name(string text,bool russian)
    {
        if(russian||!Cyrillic(text))return text;
        const string letters="абвгдеёжзийклмнопрстуфхцчшщъыьэюяіїєґў";
        string[] latin=["a","b","v","g","d","e","yo","zh","z","i","y","k","l","m","n","o","p","r","s","t","u","f","kh","ts","ch","sh","shch","","y","","e","yu","ya","i","yi","ye","g","w"];
        var output=new StringBuilder(text.Length);
        for(var i=0;i<text.Length;i++)
        {
            // Native localisation references are identities, not name text to rewrite.
            if(text[i]=='$'&&text.IndexOf(';',i) is var end&&end>i)
            {
                var token=text[(i+1)..end];
                if(token.All(c=>c<=127))output.Append(text.AsSpan(i,end-i+1));
                else output.Append(Name(token.Replace("$","",StringComparison.Ordinal),false)); // Literal display, never a fabricated localisation key.
                i=end;continue;
            }
            var c=text[i];var index=letters.IndexOf(char.ToLowerInvariant(c));
            if(index>=0)
            {
                var value=latin[index];output.Append(char.IsUpper(c)&&value.Length>0?char.ToUpperInvariant(value[0])+value[1..]:value);
            }
            else if(Cyrillic(c))output.Append("[U+").Append(((int)c).ToString("X4",System.Globalization.CultureInfo.InvariantCulture)).Append(']');
            else output.Append(c);
        }
        return output.ToString();
    }
}
