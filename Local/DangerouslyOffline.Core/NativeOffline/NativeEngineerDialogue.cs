using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>Request-local dialogue projection. Asset/identity fields and the cached reference document are never edited.</summary>
/// <remarks>
/// ENG-15: every captured engineer list was requested with language=ru, and the official server resolves ship-engineer dialogue on its
/// side (its ASCII "MISSING STRING engineer_&lt;slug&gt;_&lt;field&gt;" values name a key namespace the client localisation does not have).
/// An English client renders that Cyrillic as squares, so a non-Russian request never receives Cyrillic display text: an explicit
/// language snapshot wins, then the one authored Elvira line, then the English table (<see cref="NativeEngineerTexts"/>: client localisation
/// text or EDO translation of the captured Russian text, source-hash guarded), then the INFERRED role fallbacks below. Russian requests are unchanged.
/// </remarks>
internal static class NativeEngineerDialogue
{
    // AUTHORED EN fallback approved for this one observed public definition, not an official localisation claim.
    private const string ElviraRu="Конечно, я могу добавить экспериментальный эффект. Стоимость в материалах зависит от того, какой именно эффект тебе нужен.";
    private const string ElviraEn="Of course, I can add an experimental effect. The material cost depends on which effect you need.";
    internal static string Language(string? language)=>language?.Trim().Split(['-','_'],2)[0].ToLowerInvariant()=="ru"?"ru":"en";
    internal static string Key(string language)=>NativeReferenceLibrary.EngineerList+"|"+language;
    private const string Ship="engineers",OnFoot="onfootengineers";
    private static readonly HashSet<string> Fields=DialogueFields();
    /// <summary>Display text a language snapshot may change per section. Identities, assets, markets and numbers must match the base.</summary>
    private static readonly Dictionary<string,HashSet<string>> TextFields=new(StringComparer.Ordinal)
    {
        [Ship]=new(Fields.Concat(["Allegiance","Homeworld"]),StringComparer.Ordinal),
        [OnFoot]=new(["Name","Desc","History","History_UnlockedBy","History_Invited","History_InitialContract","InitialContract","InvitationTitle",
            "InvitationMessage","Prerequisite","ReferralComplete","Specialisation_Primary","Specialisation_Secondary","Allegiance","Homeworld"],StringComparer.Ordinal)
    };
    /// <summary>Identity and asset references the client resolves by value; never rewritten, whatever their script.</summary>
    private static readonly HashSet<string> Identity=new(["name","market_name","conversation_graph","voice_script","face","body","callout_line"],StringComparer.Ordinal);
    private static HashSet<string> DialogueFields()
    {
        var fields=new HashSet<string>(["History","History_UnlockedBy","History_Invited","History_InitialContract",
            "Prerequisite","InitialContract","InvitationTitle","InvitationMessage","Greeting_First_Blocked","Greeting_First_Access","Greeting_Blocked",
            "Greeting_NewStuff","ImproveRelationship","SaveToInventory","ChooseModule","CostModification","Results","Apply","Discard","TryAgain",
            "Specialisation_Primary","Specialisation_Secondary","ChooseClass","AdjustSpecial"],StringComparer.Ordinal);
        for(var i=1;i<=5;i++)
        {
            fields.Add("Greeting_Access_Level"+i);
            foreach(var role in new[]{"Intro","Outro","Quality","PotentialOutcome"})fields.Add($"Level{i}_Blueprint_{role}");
            fields.Add($"Complete_General_{i:00}");fields.Add($"Complete_Special_{i:00}");
        }
        return fields;
    }
    internal static void ValidateSnapshots(IReadOnlyDictionary<string,NativeDataReply> documents)
    {
        foreach(var language in new[]{"en","ru"})
        {
            if(!documents.TryGetValue(Key(language),out var translated))continue;
            if(!documents.TryGetValue(NativeReferenceLibrary.EngineerList,out var original))throw new InvalidDataException("An engineer language snapshot requires the base document.");
            var a=JsonNode.Parse(original.Payload)!.AsObject();var b=JsonNode.Parse(translated.Payload)!.AsObject();
            foreach(var doc in new[]{a,b})
                foreach(var (section,fields) in TextFields)
                    foreach(var row in doc[section]!.AsObject().Select(p=>p.Value!.AsObject()))
                    {
                        foreach(var field in fields)
                        {
                            if(row.TryGetPropertyValue(field,out var value)&&value is not JsonValue)
                                throw new InvalidDataException("Engineer dialogue must be text.");
                            if(value is JsonValue text&&!text.TryGetValue<string>(out _))throw new InvalidDataException("Engineer dialogue must be text.");
                            row.Remove(field);
                        }
                        if(section==Ship&&row.TryGetPropertyValue(TextList,out var list))
                        {
                            if(!TextArray(list))throw new InvalidDataException("Engineer notable recipe names must be a text list.");
                            row.Remove(TextList);
                        }
                    }
            if(!JsonNode.DeepEquals(a,b))throw new InvalidDataException("Engineer language snapshots may differ only in engineer display text fields.");
        }
    }
    private static bool Token(string value)=>value.StartsWith('$')&&value.EndsWith(';');
    internal static NativeDataReply Project(NativeDataReply original,NativeDataReply? translated,string language,NativeEngineerTexts? texts=null)
    {
        var document=JsonNode.Parse(original.Payload)!.AsObject();var changed=false;
        if(translated is not null)
        {
            var localizedDocument=JsonNode.Parse(translated.Payload)!.AsObject();
            foreach(var (section,fields) in TextFields)
            {
                if(document[section] is not JsonObject rows||localizedDocument[section] is not JsonObject localized)continue;
                foreach(var (id,value) in localized)
                {
                    if(rows[id] is not JsonObject row)continue;
                    foreach(var field in fields)
                    {
                        if(row[field] is JsonValue previous&&previous.TryGetValue<string>(out var current)&&Token(current))continue;
                        if(value![field] is not JsonValue text||!text.TryGetValue<string>(out var replacement))continue;
                        row[field]=replacement;changed=true;
                    }
                    if(section==Ship&&value![TextList] is JsonArray names&&TextArray(names)){row[TextList]=names.DeepClone();changed=true;}
                }
            }
        }
        if(language!="ru")
        {
            if(document[Ship] is JsonObject ships&&ships["300160"] is JsonObject elvira&&elvira["AdjustSpecial"] is JsonValue quote
                &&quote.TryGetValue<string>(out var source)&&source==ElviraRu)
            {elvira["AdjustSpecial"]=ElviraEn;changed=true;}
            changed|=English(document,texts??NativeEngineerTexts.Bundled);
            changed|=Latin(document);
        }
        // Written as the staged document is (NativeStoreServices.Unescaped: UTF-8 text and HTML characters unescaped), not with the default escaping that
        // turns every non-ASCII character and <>&'+ into \uXXXX (Fable audit 2026-11-12).
        return changed?original with{Payload=NativeStoreServices.Unescaped(document).Payload}:original;
    }
    /// <summary>English table text (<see cref="NativeEngineerTexts"/>) for each top-level display field still in Russian, when the table entry was
    /// written for exactly that Russian text. Runs after the language snapshot and the Elvira line, before the <see cref="Latin"/> sweep.</summary>
    private static bool English(JsonObject document,NativeEngineerTexts texts)
    {
        if(texts.Count==0)return false;
        var changed=false;
        foreach(var section in new[]{Ship,OnFoot})
        {
            if(document[section] is not JsonObject rows)continue;
            foreach(var (id,node) in rows)
            {
                if(node is not JsonObject row)continue;
                foreach(var field in row.Select(p=>p.Key).ToArray())
                {
                    if(Identity.Contains(field)||row[field] is not JsonValue value||!value.TryGetValue<string>(out var text)
                        ||Token(text)||!NativeNewsLanguage.Cyrillic(text))continue;
                    if(texts.TryGet(section,id,field,text,out var english)){row[field]=english;changed=true;}
                }
            }
        }
        return changed;
    }
    /// <summary>Replaces remaining Cyrillic display text of a non-Russian answer (the English font has no Cyrillic glyphs).</summary>
    private static bool Latin(JsonObject document)
    {
        var changed=false;
        foreach(var section in new[]{Ship,OnFoot})
        {
            if(document[section] is not JsonObject rows)continue;
            foreach(var (_,node) in rows)
            {
                if(node is not JsonObject row)continue;
                foreach(var field in row.Select(p=>p.Key).ToArray())
                {
                    if(Identity.Contains(field))continue;
                    if(row[field] is JsonValue value)
                    {
                        if(!value.TryGetValue<string>(out var text)||Token(text)||!NativeNewsLanguage.Cyrillic(text))continue;
                        row[field]=Fallback(row,field,text);changed=true;
                    }
                    else changed|=Nested(row[field],field==TextList?MercRecipe:_=>MissingText);
                }
            }
        }
        return changed;
    }
    /// <summary>Nested display strings (the captured list has only notablemerccoinrecipes: recipe display names, <see cref="MercRecipe"/>).</summary>
    private static bool Nested(JsonNode? node,Func<string,string> english)
    {
        var changed=false;
        IEnumerable<(JsonNode? Child,Action<JsonNode> Set)> children=node switch
        {
            JsonArray array=>array.Select((child,index)=>(child,(Action<JsonNode>)(value=>array[index]=value))).ToArray(),
            JsonObject obj=>obj.Select(p=>(p.Value,(Action<JsonNode>)(value=>obj[p.Key]=value))).ToArray(),
            _=>[]
        };
        foreach(var (child,set) in children)
        {
            if(child is JsonValue value)
            {
                if(!value.TryGetValue<string>(out var text)||Token(text)||!NativeNewsLanguage.Cyrillic(text))continue;
                set(JsonValue.Create(english(text)));changed=true;
            }
            else changed|=Nested(child,english);
        }
        return changed;
    }
    private const string TextList="notablemerccoinrecipes";
    // December 13 4.5 engineer list matched to the three new factory offers. Display each plant family once.
    internal static NativeDataReply FactoryOffers(NativeDataReply source,string? language,IReadOnlySet<uint> stock)
    {
        bool plasma=stock.Contains(129055876),plant=stock.Contains(129055873)||stock.Contains(129055874);
        if(!plasma&&!plant)return source;
        var doc=JsonNode.Parse(source.Payload);
        if(doc?[Ship] is not JsonObject rows)return source;
        bool ru=Language(language)=="ru",changed=false;
        void Add(string id,string english,string russian)
        {
            if(rows[id] is not JsonObject row||row[TextList] is not JsonArray items||!TextArray(items))return;
            if(items.Any(x=>x!.GetValue<string>()==english||x.GetValue<string>()==russian))return;
            items.Add(ru?russian:english);changed=true;
        }
        if(plasma)foreach(var id in new[]{"300010","300050","300290"})
            Add(id,"Rapid Plasma Accelerator (Plasma Accelerators)","Быстродействующий ускоритель плазмы (Ускорители плазмы)");
        if(plant)foreach(var id in new[]{"300090","300200","300290"})
            Add(id,"Heat Efficient Power Plant (Power Plants)","Термоэффективная силовая установка (Силовые установки)");
        return changed?source with{Payload=NativeStoreServices.Unescaped(doc!).Payload}:source;
    }
    private static bool TextArray(JsonNode? node)=>node is JsonArray array&&array.All(item=>item is JsonValue text&&text.TryGetValue<string>(out _));
    // INFERRED English fallbacks for display text with no English source (no English capture, no client localisation key). They are
    // short role lines, not translations of any engineer's wording; replace them with captured English text when one is staged.
    internal const string MissingText="English text is not available for this engineer.";
    private static string Fallback(JsonObject row,string field,string text)
    {
        switch(field)
        {
            case "Allegiance":
                // The four captured values; the client's own English localisation names them (faction_* keys).
                return text switch{"Альянс"=>"Alliance","Империя"=>"Empire","Независимые"=>"Independent","Федерация"=>"Federation",_=>NativeNewsLanguage.Name(text,false)};
            case "Homeworld":return NativeNewsLanguage.Name(text,false);
            case "Name":
                // On-foot display name: the row's own Latin identity name, else the root-approved display transliteration.
                return row["name"] is JsonValue name&&name.TryGetValue<string>(out var latin)&&latin.Length>0&&!NativeNewsLanguage.Cyrillic(latin)
                    ?latin:NativeNewsLanguage.Name(text,false);
            case "AdjustSpecial":return "I can add an experimental effect to this module.";
            case "ChooseModule":return "Which module do you want me to work on?";
            case "ChooseClass":return "Which grade of modification do you want?";
            case "InvitationTitle":return "Engineer invitation";
            case "Specialisation_Primary" or "Specialisation_Secondary":return Specialisation(text);
        }
        if(field.StartsWith("Greeting_",StringComparison.Ordinal))return "Welcome, Commander.";
        if(field.StartsWith("Level",StringComparison.Ordinal)&&field.EndsWith("_Blueprint_Intro",StringComparison.Ordinal))return "Let us see what I can do with this module.";
        if(field.StartsWith("Level",StringComparison.Ordinal)&&field.EndsWith("_Blueprint_Outro",StringComparison.Ordinal))return "Bring me the materials and I will get to work.";
        return MissingText;
    }

    // ---- specialisations and merc coin recipes (owner report 2026-11-13: "NOT AVAILABLE IN ENGLISH" on the Known Engineers screen) ----
    /// <summary>Matching form of a captured value: non-breaking spaces as spaces (one captured value has one), a trailing "@@@" (one captured
    /// value, Tiana Fortune) dropped, trimmed.</summary>
    private static string Plain(string text)=>text.Replace('\u00a0',' ').TrimEnd().TrimEnd('@').Trim();
    /// <summary>
    /// English for every Specialisation_Primary/Secondary value of the captured (language=ru) list: 25 ship and 13 on-foot engineers, 36 distinct
    /// values. EVIDENCE (client localisation, build 334925): the on-foot values are the exact humanoidengineer_*_specialisation_* texts; the
    /// single-category ship values are the client's own module category names (module_category_*_title, or module_category_* where the title is
    /// abbreviated, e.g. "Frame Shift Drives"). INFERRED: the combined ship values (no client key) are authored in the same wording, and
    /// "Магнитные снаряды" is limpets (The Sarge, Ram Tah, Tiana Fortune and Marsha Hicks are the limpet engineers); the client calls limpets
    /// "Дроны", so this is the server's own word for them.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,string> Specialisations=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        // On-foot (humanoidengineer_*_specialisation_*).
        ["Комбинезоны и снаряжение"]="Suits and Equipment",["Сила"]="Force",["Стратегия"]="Strategic",["Динамика"]="Dynamic",["Гибриды"]="Hybrid",
        // Ship, one module category (module_category_*).
        ["Усилители щита"]="Shield Boosters",["Щитогенераторы"]="Shield Generators",["Ускорители плазмы"]="Plasma Accelerators",
        ["Импульсные лазеры"]="Pulse Lasers",["Пульсирующие лазеры"]="Burst Lasers",["Орудия"]="Cannons",["Залповые орудия"]="Fragment Cannons",
        ["Ракеты"]="Missiles",["Мины"]="Mines",["Силовые установки"]="Power Plants",["Распределители питания"]="Power Distributors",
        ["Двигатели FSD"]="Frame Shift Drives",["FSD-перехватчики"]="FSD Interdictors",["Броня"]="Armour",["Усилитель корпуса"]="Hull Reinforcement",
        ["Многоствольные пушки"]="Multi-cannons",
        // Ship, INFERRED wording (no client key).
        ["Магнитные снаряды"]="Limpets",["Снаряжение общего назначения"]="Utility Modules",["Системы защиты"]="Defence Systems",["Сканеры"]="Scanners",
        ["Обычные и маневровые двигатели"]="Thrusters",["Баллистическое вооружение"]="Ballistic Weapons",["Вооружение взрывного типа"]="Explosive Weapons",
        ["Высокоэнергетическое вооружение"]="High-Energy Weapons",["Лазерное вооружение"]="Laser Weapons",["Мины и ракеты"]="Mines and Missiles",
        ["Броня и средства противодействия"]="Armour and Countermeasures",["Щиты, FSD и двигатели"]="Shields, FSD and Thrusters",
        ["Топливозаборники, устройства переработки и магнитные снаряды"]="Fuel Scoops, Refineries and Limpets",
        ["Сенсоры, сканеры, энергосистемы и система жизнеобеспечения"]="Sensors, Scanners, Power Systems and Life Support",
    };
    /// <summary>INFERRED neutral label for a Russian specialisation outside <see cref="Specialisations"/> (a newer capture).</summary>
    internal const string SpecialisationFallback="Engineering";
    internal static string Specialisation(string text)=>Specialisations.TryGetValue(Plain(text),out var english)?english:SpecialisationFallback;

    /// <summary>
    /// English for the 22 distinct notablemerccoinrecipes names of the captured list ("Recipe (Category)"). EVIDENCE (client localisation, build
    /// 334925): each part is a client text, the recipe from recipe_*_name and the category from module_category_*_title (e.g.
    /// recipe_railgun_longshot_name "Enduring Feedback Rail Gun" + module_category_railguns_title "Rail Guns"); only the composition is ours.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,string> MercRecipeNames=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["Абразивный бластер с увеличенной дальностью"]="Far-Reaching Abrasion Blaster",
        ["Блок ракет с самонаведением и блокировкой"]="Lockdown Seeker Missile Rack",
        ["Блок ракет с самонаведением и замедляющими боеприпасами"]="Drag Seeker Missile Rack",
        ["Блок энзимных ракет высокой мощности"]="High-Yield Enzyme Missile Rack",
        ["Вспомогательный распределитель питания"]="Support Focused Power Distributor",
        ["Залповое орудие «Двойной вой»"]="Double Screaming Fragment Cannon",
        ["Легкий блок тепловых ракет с самонаведением"]="Lightweight Thermal Seeker Missile Rack",
        ["Орудие силового воздействия"]="Force Impact Cannon",
        ["Подробный сканер поверхностей с увеличенной дальностью"]="Long Range Detailed Surface Scanner",
        ["Преобразование в плазму"]="Plasma Conversion",
        ["Проходочный лазер с увеличенной дальностью"]="Long Range Mining Laser",
        ["Разогнанный пучковый лазер"]="Overloaded Beam laser",
        ["Ракеты обнаружения"]="Exposing Missiles",
        ["Регенеративный пульсирующий лазер"]="Regenerative Burst Laser",
        ["Сбалансированный распределитель энергии"]="Balanced Power Distributor",
        ["Скорострельное фазовое многоствольное орудие"]="Rapid Phase Multi-Cannon",
        ["Увеличенный грузовой стеллаж"]="Extended Cargo Rack",
        ["Укрепленный набор для усиления модуля"]="Heavy Duty Module Reinforcement Package",
        ["Улучшенная интенсивность забора"]="Scoop Rate Enhanced",
        ["Электромагнитная пушка с постоянным откликом"]="Enduring Feedback Rail Gun",
    };
    /// <summary>The category part of a merc coin recipe name (module_category_*_title; EVIDENCE as <see cref="MercRecipeNames"/>).</summary>
    internal static readonly IReadOnlyDictionary<string,string> MercCategories=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["Инструменты для добычи ресурсов"]="Mining Tools",["Ракеты с самонаведением"]="Seeker Missiles",["Экспериментальное"]="Experimental",
        ["Распределители питания"]="Power Distributors",["Залповые орудия"]="Fragment Cannons",["Орудия"]="Cannons",["Сканеры поверхностей"]="Surface Scanners",
        ["Импульсные лазеры"]="Pulse Lasers",["Пульсирующие лазеры"]="Burst Lasers",["Пучковые лазеры"]="Beam Lasers",["Многоствольные орудия"]="Multi-cannons",
        ["Грузовые стеллажи"]="Cargo Racks",["Усилители для модулей"]="Module Reinforcements",["Топливозаборники"]="Fuel Scoops",["Рельсотрон"]="Rail Guns",
    };
    /// <summary>INFERRED neutral name for a merc coin recipe outside <see cref="MercRecipeNames"/> (client text comm_notablemerccoinrecipes is
    /// "Merc Coin Modifications").</summary>
    internal const string MercRecipeFallback="Merc Coin Modification";
    /// <summary>"Recipe (Category)" in English: each known part translated; an unknown recipe part becomes <see cref="MercRecipeFallback"/>, an unknown
    /// category is dropped. Never Cyrillic.</summary>
    internal static string MercRecipe(string text)
    {
        var plain=Plain(text);
        string name=plain,category="";
        if(plain.EndsWith(')')&&plain.LastIndexOf(" (",StringComparison.Ordinal) is var open and >0){name=plain[..open];category=plain[(open+2)..^1];}
        var english=MercRecipeNames.TryGetValue(name,out var known)?known:MercRecipeFallback;
        return MercCategories.TryGetValue(category,out var group)?english+" ("+group+")":english;
    }
}
