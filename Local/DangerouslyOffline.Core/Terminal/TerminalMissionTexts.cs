using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The client's own mission texts for the terminal's mission guide (<see cref="TerminalMissionGuide"/>): the embedded edo-mission-texts/1 table
/// (Local/data/mission-texts.json, built from the client 334925 localisation by testing_tools/mission-guide/build_mission_texts.py; client facts
/// only). A key reads in English or Russian (the client has no Lithuanian or Estonian mission texts: those terminals read English).
/// <para>Rendering follows the client's own grammar (NativeMissionText): <c>$#name;</c> / <c>$#name:args;</c> is a mission variable (names without
/// case), <c>$Key;</c> / <c>$Key:#arg=value;</c> a nested key, and a text whose lines are keys (ship descriptions) is those keys' texts. A variable
/// whose value is a key token reads as that key; a seeded name (the client generates it from "...NameSeed+n+SeedEnd") reads as the caller's
/// placeholder. Markup (<c>[hint]</c>, <c>&lt;font&gt;</c>) is removed and the text is kept inside the terminal's glyph budget (Basic Latin,
/// Latin-1, Cyrillic; no dashes, ellipses, arrows or curly quotes). The output is plain display text: it is never used as a format string.</para>
/// </summary>
internal static class TerminalMissionTexts
{
    internal const string Format="edo-mission-texts/1";
    /// <summary>POLICY: nesting depth of key references (the deepest client chain is 3: description, content, tip).</summary>
    private const int MaximumDepth=6;
    /// <summary>POLICY: the longest rendered line (the client's longest panel line is about 200 characters).</summary>
    internal const int MaximumLine=300;
    private static readonly Lazy<IReadOnlyDictionary<string,(string En,string Ru)>> bundled=new(Load);

    /// <summary>The embedded table (empty when the resource is missing or malformed: the guide then shows its own texts only).</summary>
    internal static IReadOnlyDictionary<string,(string En,string Ru)> Table=>bundled.Value;

    private static IReadOnlyDictionary<string,(string En,string Ru)> Load()
    {
        var table=new Dictionary<string,(string,string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var assembly=typeof(TerminalMissionTexts).Assembly;
            var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith(".mission-texts.json",StringComparison.Ordinal));
            if(name is null)return table;
            using Stream stream=assembly.GetManifestResourceStream(name)!;
            using var document=JsonDocument.Parse(stream);
            if(document.RootElement.GetProperty("schema").GetString()!=Format)return table;
            foreach(var entry in document.RootElement.GetProperty("texts").EnumerateObject())
            {
                var value=entry.Value;
                if(value.ValueKind==JsonValueKind.String)table[entry.Name]=(value.GetString()!,value.GetString()!);
                else if(value.ValueKind==JsonValueKind.Array&&value.GetArrayLength()==2)table[entry.Name]=(value[0].GetString()??"",value[1].GetString()??"");
            }
        }
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or IOException){table.Clear();}
        return table;
    }

    /// <summary>The raw text of a client key in the request's language, or null when the table has no such key.</summary>
    internal static string? Raw(string key,bool russian)=>Table.TryGetValue(key,out var text)?(russian?text.Ru:text.En):null;

    /// <summary>
    /// The mission variables of a variables string (":#name=value:#name=value", the offer's variables as the client reads them), by name without
    /// case. A value that opens a nested key (<c>$Key:#arg=v;</c>) keeps its own ":#" parts.
    /// </summary>
    internal static Dictionary<string,string> Variables(string? variables)
    {
        var map=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(string.IsNullOrEmpty(variables))return map;
        var parts=variables.Split(":#");
        string? pending=null;
        foreach(var part in parts.Skip(variables.StartsWith(":#",StringComparison.Ordinal)?1:0))
        {
            var entry=pending is null?part:pending+":#"+part;
            // A key token opened ("$" and a letter) but not closed by ";" belongs to a nested key token: join it with the next part (a "$" before a
            // digit, a price, opens nothing).
            var open=entry.LastIndexOf('$');
            if(open>=0&&open+1<entry.Length&&char.IsAsciiLetter(entry[open+1])&&open>entry.LastIndexOf(';')){pending=entry;continue;}
            pending=null;
            var equals=entry.IndexOf('=');
            if(equals<=0)continue;
            map[entry[..equals]]=entry[(equals+1)..];
        }
        return map;
    }

    /// <summary>
    /// The display lines of a client key: its text with the variables filled, nested keys read and markup removed; empty when the key is unknown.
    /// <paramref name="seeded"/> names a seeded person (the variable name); null drops the name.
    /// </summary>
    internal static IReadOnlyList<string> Lines(string key,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded=null)
    {
        var lines=new List<string>();
        Expand(key,variables,russian,seeded,lines,0);
        return lines.Select(Clean).Where(line=>line.Length>0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>A key's text as one line (a nested key token, a variable value that is a key): its lines joined with a space.</summary>
    internal static string? Inline(string key,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded=null)=>Inline(key,variables,russian,seeded,0);
    /// <summary><see cref="Inline(string,IReadOnlyDictionary{string,string},bool,Func{string,string?}?)"/> at a nesting depth: a variable whose key reads
    /// that variable again ends at <see cref="MaximumDepth"/> instead of recursing for ever.</summary>
    private static string? Inline(string key,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded,int depth)
    {
        if(depth>MaximumDepth||!Table.ContainsKey(key))return null;
        var lines=new List<string>();
        Expand(key,variables,russian,seeded,lines,depth);
        return Clean(string.Join(" ",lines));
    }

    private static void Expand(string key,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded,List<string> lines,int depth)
    {
        if(depth>MaximumDepth||Raw(key,russian) is not {} text)return;
        foreach(var raw in text.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n'))
        {
            var line=raw.Trim();
            // A line that is a whole key (ship descriptions "Mission_Courier\nMission_Payment", the "_Description_Content" indirection).
            if(IsKey(line)&&Table.ContainsKey(line)){Expand(line,variables,russian,seeded,lines,depth+1);continue;}
            lines.Add(Fill(line,variables,russian,seeded,depth));
        }
    }

    /// <summary>Fills the <c>$#var;</c> and <c>$Key;</c> tokens of one line; an unknown token is dropped.</summary>
    private static string Fill(string line,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded,int depth)
    {
        if(depth>MaximumDepth)return "";
        var builder=new StringBuilder(line.Length);
        var i=0;
        while(i<line.Length)
        {
            var c=line[i];
            if(c!='$'){builder.Append(c);i++;continue;}
            var end=TokenEnd(line,i);
            if(end<0){i++;continue;}   // a stray "$": dropped
            var token=line[(i+1)..end];i=end+1;
            if(token.StartsWith('#'))
            {
                var name=Name(token[1..]);
                builder.Append(Value(name,variables,russian,seeded,depth));
            }
            else
            {
                var name=Name(token);
                // Arguments of a nested key ("$Key:#arg=value;") add to the variables it reads.
                var local=variables;
                var colon=token.IndexOf(":#",StringComparison.Ordinal);
                if(colon>0)
                {
                    var extra=Variables(token[colon..]);
                    if(extra.Count>0){var merged=new Dictionary<string,string>(variables,StringComparer.OrdinalIgnoreCase);foreach(var (k,v) in extra)merged[k]=v;local=merged;}
                }
                if(depth<MaximumDepth&&Table.ContainsKey(name))
                {
                    var nested=new List<string>();Expand(name,local,russian,seeded,nested,depth+1);
                    builder.Append(string.Join(" ",nested));
                }
            }
        }
        return builder.ToString();
    }
    /// <summary>The ";" that closes the token starting at <paramref name="start"/> (nested "$...;" inside arguments counted), or -1.</summary>
    private static int TokenEnd(string line,int start)
    {
        var level=0;
        for(var i=start+1;i<line.Length;i++)
        {
            if(line[i]=='$')level++;
            else if(line[i]==';'){if(level==0)return i;level--;}
        }
        return -1;
    }
    internal static string Name(string token)
    {
        var colon=token.IndexOf(':');
        return (colon<0?token:token[..colon]).Trim();
    }
    private static string Value(string name,IReadOnlyDictionary<string,string> variables,bool russian,Func<string,string?>? seeded,int depth)
    {
        if(!variables.TryGetValue(name,out var value))return seeded?.Invoke(name)??"";
        if(value.Contains("SeedEnd",StringComparison.Ordinal))return seeded?.Invoke(name)??"";
        // A key token value ("$Wine_Name;", "$MissionUtil_FactionTag_Pirate;"): the key's text.
        if(value.Length>2&&value[0]=='$'&&value[^1]==';')
        {
            var key=Name(value[1..^1]);
            return Inline(key,variables,russian,seeded,depth+1) is {} text?text:Humanise(key);
        }
        return value.Contains('$')?Fill(value,variables,russian,seeded,depth+1):value;
    }
    private static bool IsKey(string text)=>text.Length is >0 and <=160&&char.IsAsciiLetter(text[0])&&text.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_');

    /// <summary>A readable name for a symbol the table does not know ("PerformanceEnhancers_Name" reads "Performance Enhancers").</summary>
    internal static string Humanise(string key)
    {
        var text=key.EndsWith("_Name",StringComparison.OrdinalIgnoreCase)?key[..^5]:key;
        // A client utility key ("MissionUtil_FactionTag_Pirate", "MissionUtil_PassengerType_VIP"): its last part names the thing.
        if(text.StartsWith("MissionUtil_",StringComparison.OrdinalIgnoreCase))text=text[(text.LastIndexOf('_')+1)..];
        var builder=new StringBuilder(text.Length+8);
        for(var i=0;i<text.Length;i++)
        {
            var c=text[i];
            if(c=='_'){builder.Append(' ');continue;}
            if(i>0&&char.IsUpper(c)&&char.IsLower(text[i-1]))builder.Append(' ');
            builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    /// <summary>The display name of a commodity or item symbol ("Wine", "InternalCorrespondence"): the client's name, else <see cref="Humanise"/>.</summary>
    internal static string ItemName(string symbol,bool russian)=>symbol.Length==0?"":Raw(symbol+"_name",russian) is {Length:>0} name?Clean(name):Humanise(symbol);

    /// <summary>Markup removed (<c>[hint]</c>-style tags, HTML-like tags), white space collapsed, kept inside the glyph budget, bounded.</summary>
    internal static string Clean(string text)
    {
        var builder=new StringBuilder(text.Length);
        for(var i=0;i<text.Length;i++)
        {
            var c=text[i];
            if(c=='<'&&text.IndexOf('>',i) is var close and >0){i=close;continue;}
            if(c=='['&&text.IndexOf(']',i) is var shut and >0&&shut-i<=24&&text[(i+1)..shut].All(char.IsAsciiLetter)){i=shut;continue;}
            builder.Append(Glyph(c));
        }
        // An empty variable leaves "()" behind (a passenger type the offer does not name).
        var clean=string.Join(' ',builder.ToString().Replace("()","",StringComparison.Ordinal).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        clean=clean.Replace("( )","",StringComparison.Ordinal).Replace("  "," ",StringComparison.Ordinal).Replace(" .",".",StringComparison.Ordinal).Replace(" ,",",",StringComparison.Ordinal);
        return clean.Length<=MaximumLine?clean:clean[..MaximumLine].TrimEnd()+"...";
    }
    /// <summary>One character inside the terminal's glyph budget (TerminalViews: Basic Latin, Latin-1, Cyrillic): typographic marks become ASCII,
    /// anything else outside the budget is dropped.</summary>
    internal static string Glyph(char c)=>c switch
    {
        '‘' or '’' or '‚' or '′'=>"'",
        '“' or '”' or '„'=>"\"",
        '‐' or '‑' or '‒' or '–' or '—' or '―' or '−'=>"-",
        '…'=>"...",
        ' ' or ' ' or ' ' or '\t'=>" ",
        _ when c is >=' ' and <='~' or >='¡' and <='ÿ' and not '­' or >='Ѐ' and <='ӿ'=>c.ToString(),
        _=>"",
    };
}
