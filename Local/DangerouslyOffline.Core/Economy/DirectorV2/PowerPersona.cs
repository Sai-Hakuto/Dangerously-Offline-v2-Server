namespace DangerouslyOffline.Core.Economy.DirectorV2;

/// <summary>
/// Authored preferences for the strategic simulation, on a 0 to 100 scale.
/// A neutral profile keeps synthetic and modded patrons usable. Native Power IDs stay unchanged.
/// </summary>
internal sealed record PowerPersona(string Ru,string En,int Attack,int Disruption,int Relief,int Diplomacy,int Research)
{
    private static readonly PowerPersona Neutral=new("Региональные интересы","Regional interests",50,50,50,50,0);
    private static readonly Dictionary<string,PowerPersona> Profiles=new(StringComparer.Ordinal)
    {
        ["A. Lavigny-Duval"]=new("Порядок и безопасность. Защищает опорные системы, давит на нарушителей.",
            "Law and security. Defends established systems and disrupts opposition.",63,72,46,45,12),
        ["Aisling Duval"]=new("Общественная поддержка. Бережёт население, ищет союзников для помощи гражданским.",
            "Popular support. Protects civilians and seeks allies for relief.",31,25,98,88,18),
        ["Archon Delaine"]=new("Набеги и вымогательство. Бьёт по снабжению, редко помогает мирным жителям.",
            "Raids and extortion. Cuts supply routes and rarely offers civilian aid.",82,99,6,16,3),
        ["Denton Patreus"]=new("Военное превосходство. Стремится захватить стратегические базы силой.",
            "Military supremacy. Favours direct assaults on strategic bases.",98,61,19,38,13),
        ["Edmund Mahon"]=new("Торговые связи. Ищет партнёров и защищает аграрные миры.",
            "Trade ties. Pursues partnerships and protects agricultural worlds.",35,34,68,96,26),
        ["Felicia Winters"]=new("Гражданское снабжение. При угрозе населению ставит помощь выше наступления.",
            "Civilian supplies. Prioritises relief over expansion when residents are at risk.",27,46,95,74,34),
        ["Li Yong-Rui"]=new("Прикладные исследования. Ищет производственные центры и технологических партнёров.",
            "Applied research. Seeks industrial centres and technology partners.",48,49,42,82,88),
        ["Pranav Antal"]=new("Научные сообщества. Развивает передовые технологии и защищает исследовательские миры.",
            "Scientific communities. Prioritises advanced technology and defence of research worlds.",36,36,76,65,100),
        ["Yuri Grom"]=new("Военная дисциплина. Укрепляет оборону и нарушает снабжение соперников.",
            "Military discipline. Reinforces defences and disrupts rival logistics.",71,87,33,26,9),
        ["Zemina Torval"]=new("Добыча и контроль ресурсов. Готова к жёстким мерам ради сырьевых рынков.",
            "Extraction and resource control. Uses coercion to secure raw materials.",69,84,15,52,11),
        ["Nakato Kaine"]=new("Местная автономия. Защищает независимость добывающих систем от внешнего влияния.",
            "Local autonomy. Shields extraction systems from outside control.",51,65,66,57,19),
        ["Jerome Archer"]=new("Федеральная безопасность. Развивает силовое присутствие в ключевых системах.",
            "Federal security. Expands military influence in key systems.",85,70,38,54,32)
    };

    internal static PowerPersona For(string name)=>Profiles.GetValueOrDefault(name,Neutral);

    internal double Industry(Circle site)=>site.Economy switch
    {
        "High Tech" or "HighTech"=>Research*.028,
        "Industrial"=>Research*.011,
        _=>0
    };

    internal double Interest(string kind,bool war)
    {
        // An aggressive patron accepts greater risk. Relief-minded patrons prefer protecting
        // a population under fire and avoid disruptive operations during an existing conflict.
        var bias=kind switch
        {
            "attack"=>(Attack-50)*.038,
            "undermine"=>(Disruption-50)*.043,
            _=>(50-Attack)*.012
        };
        return bias+(war?(Relief-50)*(kind=="defend"?.048:-.022):0);
    }
}
