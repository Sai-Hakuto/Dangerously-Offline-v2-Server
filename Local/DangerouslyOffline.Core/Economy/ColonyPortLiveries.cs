using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The station liveries of client 334925 (docs/COLONISATION-PORT-FEATURES.md section 3) and the store items that offer them at the architect's colony port.
/// <para>STATIC (client library 334925, blob ac954620…, STATIC strings): 228 items <c>Items/PortLivery/Modules/{Stations,Outposts}/&lt;Family&gt;StationLivery_&lt;Style&gt;</c>,
/// six families (Asteroid, Bernal, Coriolis, Dodec, ONeill, Outpost) times the same 38 styles; each is a named <c>fittable</c> and <c>item</c> with an
/// <c>_icon</c> texture and <c>_name</c>/<c>_longname</c> localisation (en: "Orbis Starport Extraction Yellow"). The two names seen fitted in captured
/// official documents (<see cref="ColonyDepots.CapturedLiveries"/>) are among them, spelled the same way.</para>
/// <para>STATIC (localisation): oneillcylinder_name / oneillorbis "Orbis Starport", bernalsphere_name "Ocellus Starport", so ONeill = Orbis and Bernal = Ocellus;
/// the captured shipyard/livery/categories port_model filter (id 411) names 696 Orbis, 698 Coriolis, 699 Ocellus, 700 Asteroid base, 701 Outpost, 702 Dodec.</para>
/// <para>STATIC (client 0x1E3DD50 / 0x1DEEA10, the commander/dlc item reader): an item needs title, item_name, description, sku (strings), server_id
/// (a non-zero number) and attribute_list; module_type_category is optional (only "loadout" changes the path). The item is resolved by its item_name
/// against the client's own items; server_id is only stored. The official cosmetic ids are not in the executable (21 of 6,418 catalogue server_ids occur
/// as 4-byte values in 103 MB, chance level), so the client cannot tell a station livery's id from its own data. The panel's category ("General",
/// $LIVERY_CATEGORY_stationLivery;) is the client's own tab state (0x48949D0), not a server field.</para>
/// <para>POLICY (no official station livery store item was ever captured: no SKU, server id, price or attribute set is known): every livery of the
/// architect's port family is served free and owned; SKUs <see cref="SkuPrefix"/>+NAME and server ids from <see cref="ServerIdBase"/> are private to this
/// server (never an FDev id: the library's OVL file hashes are not used); attribute_list = Port customisation 695, Stations 710 and the port_model id
/// (INFERENCE: the filter ids of the captured categories).</para>
/// </summary>
public static class ColonyPortLiveries
{
    /// <summary>A station family: the livery name prefix, its port_model attribute id (captured categories, filter 411) and the English station type.</summary>
    public sealed record Family(string Prefix,ulong PortModel,string Display);

    /// <summary>The six families in the client's item order.</summary>
    public static readonly IReadOnlyList<Family> Families=
    [
        new("Asteroid",700,"Asteroid Base Starport"),new("Bernal",699,"Ocellus Starport"),new("Coriolis",698,"Coriolis Starport"),
        new("Dodec",702,"Dodec Starport"),new("ONeill",696,"Orbis Starport"),new("Outpost",701,"Outpost"),
    ];

    /// <summary>The 38 styles (item suffix, English _name of the client localisation), the same for every family.</summary>
    public static readonly IReadOnlyList<(string Style,string Title)> Styles=
    [
        ("Basic_01","Blue"),("Basic_02","Brown"),("Basic_03","Dark Grey"),("Basic_04","Green"),("Basic_05","Light Grey"),
        ("Basic_06","Orange"),("Basic_07","Purple"),("Basic_08","Red"),("Basic_09","Light Brown"),("Basic_10","Teal"),
        ("Contrast_01","Extraction Blue"),("Contrast_02","Extraction Red"),("Contrast_03","Extraction Yellow"),("Contrast_04","Extraction Green"),
        ("Contrast_05","Extraction Purple"),("Contrast_06","Clinical Blue"),("Contrast_07","Clinical Red"),("Contrast_08","Clinical Yellow"),
        ("Contrast_09","Clinical Green"),("Contrast_10","Clinical Purple"),
        ("Metallic_Chrome","Chrome"),("Metallic_Chromed","Chromed"),("Metallic_CopperGrey","Copper Grey"),("Metallic_Gold","Gold"),
        ("Metallic_Golden","Golden"),("Metallic_GoldRed","Golden Red"),("Metallic_GoldSilverBlue","Electrum Blue"),("Metallic_SilverBlue","Silver Blue"),
        ("Varied_01","Tactical Blue"),("Varied_02","Tactical Brown"),("Varied_03","Tactical Black"),("Varied_04","Tactical Green"),("Varied_05","Tactical Grey"),
        ("Varied_06","Tactical Orange"),("Varied_07","Tactical Purple"),("Varied_08","Tactical Red"),("Varied_09","Tactical Yellow"),("Varied_10","Tactical Teal"),
    ];

    public const string Infix="StationLivery_";
    /// <summary>POLICY: the private store SKU of a livery is this prefix and the upper-case item name.</summary>
    public const string SkuPrefix="LOCAL_STATIONLIVERY_";
    /// <summary>POLICY: private server ids, family index * 100 + style + 1 above this base (far from the official 128/129 million cosmetic range, inside int32).</summary>
    public const int ServerIdBase=1_900_000_000;
    /// <summary>extra_type ids of the captured categories: 695 Port customisation ("Настройка порта"), 710 Stations.</summary>
    public const ulong PortCustomisation=695,Stations=710;
    /// <summary>The attribute_code of the station-model filter (captured categories, filter id 411).</summary>
    public const string PortModelCode="port_model";

    private static readonly Dictionary<string,(Family Family,int Style)> ByName=Build();
    private static Dictionary<string,(Family,int)> Build()
    {
        var names=new Dictionary<string,(Family,int)>(StringComparer.OrdinalIgnoreCase);
        foreach(var family in Families)
            for(var style=0;style<Styles.Count;style++)names.Add(family.Prefix+Infix+Styles[style].Style,(family,style));
        return names;
    }

    /// <summary>Every livery name in the client's spelling (228).</summary>
    public static IEnumerable<string> All=>Families.SelectMany(Names);
    /// <summary>The 38 livery names of <paramref name="family"/>.</summary>
    public static IEnumerable<string> Names(Family family)=>Styles.Select(style=>family.Prefix+Infix+style.Style);

    /// <summary>The station family of a colony port template (ONeillOrbis/ONeillCylinder = Orbis, BernalSphere = Ocellus, Coriolis*, Dodec*, Outpost*,
    /// Asteroid*), else null.</summary>
    public static Family? FamilyOf(string? template)
    {
        if(template is null)return null;
        var prefix=template.StartsWith("ONeill",StringComparison.Ordinal)?"ONeill":template.StartsWith("BernalSphere",StringComparison.Ordinal)?"Bernal"
            :Families.FirstOrDefault(family=>family.Prefix is "Asteroid" or "Coriolis" or "Dodec" or "Outpost"&&template.StartsWith(family.Prefix,StringComparison.Ordinal))?.Prefix;
        return prefix is null?null:Families.First(family=>family.Prefix==prefix);
    }
    /// <summary>The family whose port_model attribute id is <paramref name="id"/>, else null.</summary>
    public static Family? FamilyOfModel(ulong id)=>Families.FirstOrDefault(family=>family.PortModel==id);

    /// <summary>A livery name (case and surrounding spaces ignored) as (family, style), else null.</summary>
    public static (Family Family,int Style)? Resolve(string? name)=>name?.Trim() is {Length:>0 and <=128} value&&ByName.TryGetValue(value,out var found)?found:null;
    /// <summary>The client's spelling of a livery name, else null.</summary>
    public static string? Canonical(string? name)=>Resolve(name) is {} found?Name(found.Family,found.Style):null;
    /// <summary>The livery a port of <paramref name="template"/> serves for the stored <paramref name="livery"/>: its client spelling when it is of the port's
    /// family, else null (a livery of another station model is never served).</summary>
    public static string? Fitted(string template,string? livery)=>Resolve(livery) is {} found&&FamilyOf(template)==found.Family?Name(found.Family,found.Style):null;

    public static string Name(Family family,int style)=>family.Prefix+Infix+Styles[style].Style;
    public static string Title(Family family,int style)=>family.Display+" "+Styles[style].Title;
    public static string Sku(Family family,int style)=>SkuPrefix+Name(family,style).ToUpperInvariant();
    public static int ServerId(Family family,int style)=>checked(ServerIdBase+IndexOf(family)*100+style+1);
    private static int IndexOf(Family family)=>Families.ToList().IndexOf(family);
    /// <summary>The livery a private SKU names, else null.</summary>
    public static (Family Family,int Style)? FromSku(string sku)=>sku.StartsWith(SkuPrefix,StringComparison.Ordinal)&&Resolve(sku[SkuPrefix.Length..]) is {} found
        &&Sku(found.Family,found.Style)==sku?found:null;

    /// <summary>
    /// The commander/dlc module of one livery, in the captured module shape (name, shop_name, purchase_sku, prices, available, owned, itemslist,
    /// attribute_list, position, requires_odyssey) with one item (sku, attribute_list, title, description, server_id, item_name). POLICY: free and owned;
    /// description "" (the value every POLICY-synthesized store module serves); no module_type_* (optional for the client, value unknown).
    /// </summary>
    public static JsonObject Module(Family family,int style)
    {
        JsonArray Attributes()=>[PortCustomisation,Stations,family.PortModel];
        var sku=Sku(family,style);var title=Title(family,style);
        return new JsonObject
        {
            ["name"]=title,["shop_name"]="TBC",["purchase_sku"]=sku,["current_price"]=0,["original_price"]=0,["available"]=true,["owned"]=true,
            ["itemslist"]=new JsonArray(new JsonObject
            {
                ["sku"]=sku,["attribute_list"]=Attributes(),["title"]=title,["description"]="",["server_id"]=ServerId(family,style),["item_name"]=Name(family,style),
            }),
            ["attribute_list"]=Attributes(),["position"]=style,["requires_odyssey"]=false,
        };
    }
}
