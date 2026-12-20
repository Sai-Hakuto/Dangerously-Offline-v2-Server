using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core;

/// <summary>
/// Request-local English projection of captured documents that carry Russian display text (captured with language=ru) and are otherwise
/// served unchanged for any language (owner report 2026-11-13: with an English game every text must be readable; the English game font has
/// no Cyrillic glyphs). A Russian request, a document without Cyrillic, and every non-string value are left exactly as they are.
/// <list type="bullet">
/// <item><c>powerplay2/powers/list</c>: the ethos lists (<c>powers[].ethos.*[]</c>, 271 strings, 21 distinct) are
/// <c>$PP2_Action_*; (Бонус за идеалы)</c>; the token stays and the suffix becomes " (Ethos Bonus)" (the client says "Ethos" for "Идеалы",
/// powerdetails_ethos; the phrase is INFERRED).</item>
/// <item><c>techbroker/list</c>: <c>techBroker.recipes[].unlockedModuleDescriptions</c> (11 distinct captured values) are
/// "Module (Mount)"; both parts are client texts (EVIDENCE, localisation of build 334925: int_guardian*_longname / hpt_guardian_*_longname
/// and outfittingweaponmode_*), tokens such as <c>$TECH_BROKER_ForAllClasses;</c> stay.</item>
/// </list>
/// Any other Cyrillic string of these documents becomes the root-approved display transliteration (<see cref="NativeNewsLanguage.Name"/>).
/// </summary>
internal static class NativeDisplayLanguage
{
    internal const string Powers="/2.0/elite/powerplay2/powers/list",TechBroker="/2.0/elite/techbroker/list";
    private const string EthosRussian="(Бонус за идеалы)",EthosEnglish="(Ethos Bonus)";
    private static readonly IReadOnlyDictionary<string,string> Modules=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["Гибридная силовая установка Стражей"]="Guardian Hybrid Power Plant",["Гибридный распределитель питания Стражей"]="Guardian Hybrid Power Distributor",
        ["Набор для усиления корпуса Стражей"]="Guardian Hull Reinforcement Package",["Набор для усиления модуля Стражей"]="Guardian Module Reinforcement Package",
        ["Набор для усиления щита Стражей"]="Guardian Shield Reinforcement Package",["Осколочное орудие Стражей"]="Guardian Shard Cannon",
        ["Плазменная пушка Стражей"]="Guardian Plasma Charger",["Пушка Гаусса Стражей"]="Guardian Gauss Cannon",
        ["Ускоритель FSD Стражей"]="Guardian Frame Shift Drive Booster",
    };
    private static readonly IReadOnlyDictionary<string,string> Mounts=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["Турельная уст."]="Turreted",["Фиксированное"]="Fixed",["Кард. подвес"]="Gimballed",["Турель"]="Turret",["Для всех классов"]="For All Classes",
    };
    private static readonly Regex Parenthesised=new(@"^(?<name>.*?)\s*\((?<mount>[^()]*)\)$",RegexOptions.CultureInvariant|RegexOptions.Singleline);

    /// <summary>The reply for the client's <paramref name="language"/>: unchanged unless <paramref name="path"/> is one of the projected routes, the
    /// request is not Russian and the 200 JSON body has (raw or escaped) Cyrillic.</summary>
    internal static NativeDataReply Project(string path,NativeDataReply reply,string? language)
    {
        if(path is not(Powers or TechBroker)||NativeNewsLanguage.Normalize(language)=="ru"||reply.Status!=200||reply.Binary is not null
            ||!(NativeNewsLanguage.Cyrillic(reply.Payload)||reply.Payload.Contains("\\u04",StringComparison.OrdinalIgnoreCase)))return reply;
        JsonNode? document;
        try{document=JsonNode.Parse(reply.Payload);}
        catch(JsonException){return reply;}
        if(document is null||!Walk(document))return reply;
        return reply with{Payload=NativeStoreServices.Unescaped(document).Payload};
    }

    /// <summary>English for one display string (its leading and trailing white space kept).</summary>
    internal static string English(string text)
    {
        if(!NativeNewsLanguage.Cyrillic(text))return text;
        var core=text.Trim();var lead=text[..text.IndexOf(core,StringComparison.Ordinal)];var tail=text[(lead.Length+core.Length)..];
        string result;
        if(core.EndsWith(EthosRussian,StringComparison.Ordinal))result=core[..^EthosRussian.Length].TrimEnd()+" "+EthosEnglish;
        else if(Parenthesised.Match(core) is {Success:true} match)result=Part(match.Groups["name"].Value)+" ("+Part(match.Groups["mount"].Value)+")";
        else result=Part(core);
        return lead+result+tail;
    }
    private static string Part(string text)
        =>!NativeNewsLanguage.Cyrillic(text)?text:Modules.TryGetValue(text,out var module)?module:Mounts.TryGetValue(text,out var mount)?mount:NativeNewsLanguage.Name(text,false);

    private static bool Walk(JsonNode node)
    {
        var changed=false;
        switch(node)
        {
            case JsonObject obj:
                foreach(var (key,child) in obj.ToArray())
                {
                    if(child is JsonValue value&&value.TryGetValue<string>(out var text)&&NativeNewsLanguage.Cyrillic(text)){obj[key]=English(text);changed=true;}
                    else if(child is not null)changed|=Walk(child);
                }
                break;
            case JsonArray array:
                for(var i=0;i<array.Count;i++)
                {
                    if(array[i] is JsonValue value&&value.TryGetValue<string>(out var text)&&NativeNewsLanguage.Cyrillic(text)){array[i]=English(text);changed=true;}
                    else if(array[i] is {} child)changed|=Walk(child);
                }
                break;
        }
        return changed;
    }
}
