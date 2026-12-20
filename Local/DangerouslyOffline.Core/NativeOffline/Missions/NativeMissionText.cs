using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>
/// Server-authored mission text (docs/MISSION-TEXT-CONTROL.md sections 2 and 5). A mission text is a client localisation template; the server fills
/// its <c>$#name;</c> tokens from one variables string <c>:#name=value:#name=value…</c> and adds detail rows. In that grammar <c>$</c> starts a
/// localisation key, <c>;</c> ends a token, <c>:</c> adds style arguments and <c>:#</c> starts the next variable, so free text must never carry them.
/// <see cref="Free"/> is the one cleaner for every free-text value (the test probe now, campaign text later); it follows the Local News rule
/// (<see cref="NativeNewsServices.LocalText"/>). <see cref="KeyToken"/> is the one form of a client key in a value (<c>$Key;</c>, no arguments).
/// </summary>
internal static class NativeMissionText
{
    /// <summary>POLICY: the longest free-text value in characters (UTF-8 Cyrillic costs 2 bytes per letter; the codec bound is 32 KiB per string).
    /// Where the client truncates on screen is UNKNOWN (test T4).</summary>
    internal const int MaximumFreeText=500;
    /// <summary>POLICY: the longest client key name.</summary>
    internal const int MaximumKey=160;

    /// <summary>
    /// Free text for a mission value: CRLF becomes LF, control characters other than LF are removed, <c>$</c> is dropped, <c>:</c> becomes " -"
    /// and <c>;</c> a comma (so <c>:#</c> cannot occur), surrounding white space is trimmed, and the result is cut to <paramref name="maximum"/>
    /// characters (never inside a surrogate pair). Idempotent.
    /// </summary>
    internal static string Free(string? text,int maximum=MaximumFreeText)
    {
        if(string.IsNullOrEmpty(text)||maximum<=0)return "";
        var builder=new StringBuilder(text.Length);
        foreach(var c in text.Replace("\r\n","\n",StringComparison.Ordinal))
        {
            if(c=='$')continue;
            if(c==':'){builder.Append(" -");continue;}
            if(c==';'){builder.Append(',');continue;}
            if(c!='\n'&&char.IsControl(c))continue;
            builder.Append(c);
        }
        var clean=builder.ToString().Trim();
        if(clean.Length<=maximum)return clean;
        var cut=char.IsHighSurrogate(clean[maximum-1])?maximum-1:maximum;
        return clean[..cut].TrimEnd();
    }

    /// <summary>Whether <paramref name="text"/> is already clean free text (<see cref="Free"/> leaves it unchanged).</summary>
    internal static bool IsFree(string text)=>text.Length>0&&Free(text)==text;

    /// <summary>A client localisation key name: letters, digits and underscores, starting with a letter, at most <see cref="MaximumKey"/>.</summary>
    internal static bool IsKey(string? name)=>name is {Length:>0 and <=MaximumKey}&&Identifier(name);

    /// <summary>The value form of a client key: <c>$Key;</c> (no arguments; EVIDENCE: TargetType, passenger1Type, CommodityName).</summary>
    internal static string KeyToken(string name)=>IsKey(name)?"$"+name+";":throw new ArgumentException("Invalid localisation key name.",nameof(name));

    /// <summary>Whether a value is exactly one argument-free key token.</summary>
    internal static bool IsKeyToken(string value)=>value.Length>2&&value[0]=='$'&&value[^1]==';'&&IsKey(value[1..^1]);

    /// <summary>A variable name of the variables string.</summary>
    internal static bool IsVariableName(string? name)=>name is {Length:>0 and <=64}&&Identifier(name);

    /// <summary>
    /// The board request's client language (RPC80 <c>Language</c>): "ru" for any value starting with "ru" (ru, ru-RU, ru_RU, Russian…), else "en".
    /// INFERENCE: the captured form of the field is not recorded in this repository; tests send "en".
    /// </summary>
    internal static string Language(string? language)=>(language??"").Trim().StartsWith("ru",StringComparison.OrdinalIgnoreCase)?"ru":"en";

    /// <summary>
    /// Splits a variables string into its (name, value) entries in order, or null when it does not round-trip exactly, a name is outside
    /// <see cref="IsVariableName"/> or a value opens a key (<c>$</c>) it does not close (<c>;</c>), the sign of a nested <c>$Key:#arg=…;</c> that
    /// the split cut apart: such a string is never rewritten.
    /// </summary>
    internal static IReadOnlyList<(string Name,string Value)>? Split(string variables)
    {
        if(variables.Length==0)return [];
        if(!variables.StartsWith(":#",StringComparison.Ordinal))return null;
        var entries=new List<(string,string)>();
        var start=0;
        while(start<variables.Length)
        {
            var next=variables.IndexOf(":#",start+2,StringComparison.Ordinal);
            var entry=variables[(start+2)..(next<0?variables.Length:next)];
            var equals=entry.IndexOf('=');
            if(equals<=0||!IsVariableName(entry[..equals]))return null;
            var value=entry[(equals+1)..];
            if(value.LastIndexOf('$')>value.LastIndexOf(';'))return null;
            entries.Add((entry[..equals],entry[(equals+1)..]));
            start=next<0?variables.Length:next;
        }
        return Join(entries)==variables?entries:null;
    }

    internal static string Join(IEnumerable<(string Name,string Value)> entries)=>string.Concat(entries.Select(entry=>":#"+entry.Name+"="+entry.Value));

    private static bool Identifier(string name)=>char.IsAsciiLetter(name[0])&&name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_');
}
