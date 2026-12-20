using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// ARX store text for a non-Russian client (owner report 2026-11-10: the English client showed Cyrillic store names, subtitles and
/// descriptions as squares). The staged store documents (shipyard/livery/categories, both featured pages and the commander/dlc
/// catalogue) are captured answers of a client that asked with language=ru, so their display texts are Russian. So is resources/loadouts,
/// whose locStrings and receipt are the pre-built ship panel's titles, descriptions and contents (owner report 2026-11-17).
/// <para>Same rule as the news and the loading tips (LIV-15, <see cref="NativeNewsLanguage"/>): a client asking with language=ru gets
/// the staged document unchanged; every other client gets a projection in which no string carries Cyrillic. Per string containing
/// Cyrillic: the English text of the staged sidecar <see cref="Texts"/> (exact Russian string → English string); without one, a
/// <c>description</c> becomes "" (the value every POLICY-synthesized module already serves) and any other display string is
/// transliterated with the root-approved name transliteration (<see cref="NativeNewsLanguage.Name"/>), so a name stays recognisable.
/// Identity fields (skus, item_name, attribute_code) are never touched, and ownership, prices and orders keep reading the staged
/// documents: only the reply text changes.</para>
/// </summary>
internal static class NativeStoreLanguage
{
    /// <summary>Reference-library key of the staged English store texts. Not a client route.</summary>
    internal const string Texts="/edo/store/texts";
    internal const string Format="edo-store-texts/1";
    internal const int MaximumEntries=16384,MaximumText=8192;
    private static readonly HashSet<string> Identity=new(StringComparer.Ordinal){"sku","purchase_sku","item_name","attribute_code","module_type_category"};
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string,IReadOnlyDictionary<string,string>> Parsed=new();

    /// <summary>
    /// The sidecar: <c>{"format":"edo-store-texts/1","en":{"&lt;Russian text exactly as staged&gt;":"&lt;English text&gt;"}}</c>.
    /// Keys must contain Cyrillic; values must not (they are what an English client renders).
    /// </summary>
    internal static IReadOnlyDictionary<string,string> ParseTexts(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Any(member=>member.Name is not("format" or "en"))
            ||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
            ||!root.TryGetProperty("en",out var english)||english.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Invalid local store texts.");
        var texts=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var entry in english.EnumerateObject())
        {
            if(texts.Count>=MaximumEntries||entry.Value.ValueKind!=JsonValueKind.String||entry.Name.Length is 0 or >MaximumText
                ||!NativeNewsLanguage.Cyrillic(entry.Name)||entry.Value.GetString() is not {Length:<=MaximumText} value||NativeNewsLanguage.Cyrillic(value)
                ||!texts.TryAdd(entry.Name,value))
                throw new InvalidDataException("Invalid local store text entry.");
        }
        return texts;
    }

    /// <summary>The reply for the client's <paramref name="language"/>: unchanged for ru, a no-Cyrillic projection otherwise.</summary>
    internal static NativeDataReply Project(NativeDataReply reply,string? language,Func<string,NativeDataReply?> reference)
    {
        if(NativeNewsLanguage.Normalize(language)=="ru"||reply.Status!=200||reply.Binary is not null
            ||!(NativeNewsLanguage.Cyrillic(reply.Payload)||reply.Payload.Contains("\\u04",StringComparison.OrdinalIgnoreCase)))return reply;
        JsonNode? document;
        try{document=JsonNode.Parse(reply.Payload);}
        catch(JsonException){return reply;}
        if(document is null)return reply;
        var texts=TextsOf(reference);var stats=new int[3];
        if(document is JsonValue)return reply;
        Walk(document,null,texts,stats,0);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.cosmetics","store.text.projected","Store text projected for a non-Russian client.",
            new Dictionary<string,string?>{["english"]=stats[0].ToString(),["omitted"]=stats[1].ToString(),["transliterated"]=stats[2].ToString()});
        // Same writer as the staged store pages: raw UTF-8, so the 1.38 MB ship-store page is not inflated by escapes (d8f37313).
        return NativeStoreServices.Unescaped(document!);
    }
    private static IReadOnlyDictionary<string,string> TextsOf(Func<string,NativeDataReply?> reference)
    {
        if(reference(Texts) is not {} staged)return new Dictionary<string,string>();
        return Parsed.GetValue(staged.Payload,payload=>{using var parsed=JsonDocument.Parse(payload);return ParseTexts(parsed.RootElement);});
    }
    /// <summary>Rewrites the string values inside <paramref name="node"/> in place (a container is never re-parented).</summary>
    private static void Walk(JsonNode? node,string? name,IReadOnlyDictionary<string,string> texts,int[] stats,int depth)
    {
        if(depth>32)throw new InvalidDataException("Store document is too deeply nested.");
        if(node is JsonObject value)
        {
            foreach(var key in value.Select(pair=>pair.Key).ToArray())
                if(value[key] is JsonValue text&&text.GetValueKind()==JsonValueKind.String)value[key]=English(text.GetValue<string>(),key,texts,stats);
                else Walk(value[key],key,texts,stats,depth+1);
        }
        else if(node is JsonArray list)
        {
            for(var index=0;index<list.Count;index++)
                if(list[index] is JsonValue text&&text.GetValueKind()==JsonValueKind.String)list[index]=English(text.GetValue<string>(),name,texts,stats);
                else Walk(list[index],name,texts,stats,depth+1);
        }
    }
    /// <summary>One display string for a non-Russian client (see the class summary).</summary>
    internal static string English(string text,string? field,IReadOnlyDictionary<string,string> texts)=>English(text,field,texts,new int[3]);
    private static string English(string text,string? field,IReadOnlyDictionary<string,string> texts,int[] stats)
    {
        if(!NativeNewsLanguage.Cyrillic(text)||field is not null&&Identity.Contains(field))return text;
        if(texts.TryGetValue(text,out var english)){stats[0]++;return english;}
        if(field=="description"){stats[1]++;return "";}
        stats[2]++;return NativeNewsLanguage.Name(text,false);
    }
}
