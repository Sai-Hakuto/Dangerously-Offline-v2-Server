using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The registry's authored tourist beacons (docs/SIGHTS-SPAWN.md): the private pack file <see cref="FileName"/> (format <see cref="Format"/>, the
/// space-sites shape, written by testing_tools/sights-spawn/build_sights_spawn.py), served through the space-sites path
/// (<see cref="SpaceSites.WithSights"/>, <see cref="SpaceSitePass"/>) when the server switch <see cref="Variable"/> is on. Default off: nothing is
/// read and every document is byte-identical to a server without this file.
/// <para>Every entry must be a space tourist beacon exactly as the official ones are written (CAPTURE: gameplay <c>TouristBeacon_Space</c>,
/// bodysiteprototype <c>BodySite</c>, fssSignalType <c>Body_Human_Wreck</c>; CLIENT: <c>touristbeacon_space</c> is an item and a level of the
/// 334925 library), every other member at the captured value (a closed schema, <see cref="Fixed"/>), with the tourist key's site id (CAPTURE:
/// 700000 + NNNN of <c>tourist_NNNN_name</c>), anchored to a body index above 0 of the same system (so the sightseeing stop has a body), at a finite
/// position <see cref="MinimumDistance"/>..<see cref="MaximumDistance"/> metres from that body's centre. The loader cannot see the body's radius or
/// type: the builder chooses a planet and keeps 2.0-4.0 of its radii and 1.25 x its outer ring (docs/SIGHTS-SPAWN.md section 2). Any other entry
/// makes the whole file invalid: no surface beacon is ever authored (a surface point the builder cannot verify would be underground or floating),
/// and no other name or value reaches the client from this file.</para>
/// </summary>
public static class SightsBeacons
{
    public const string Format="edo-sights-beacons/1",FileName="sights-beacons.json",Variable="EDO_SIGHTS_BEACONS";
    public const string Gameplay="TouristBeacon_Space",Prototype="BodySite",Signal="Body_Human_Wreck";
    public const ulong SiteBase=700_000,FirstSite=SiteBase+1,LastSite=SiteBase+9_999;
    /// <summary>A coarse floor (the builder's own floor is 2 body radii): a beacon closer than this to the body centre is refused.</summary>
    public const double MinimumDistance=300_000;
    private const int MaximumName=128;

    /// <summary>
    /// The file the switch names, or null when off: <c>1</c>, <c>on</c> or <c>true</c> (the setting's values, GameSettingsRegistry) is the economy
    /// pack's <see cref="FileName"/>; anything else (absent, empty, <c>0</c>, <c>off</c>, another word), or no pack, is off.
    /// </summary>
    public static string? FilePath(string? value,string? packRoot)
    {
        var text=value?.Trim();
        var on=text is "1"||string.Equals(text,"on",StringComparison.OrdinalIgnoreCase)||string.Equals(text,"true",StringComparison.OrdinalIgnoreCase);
        return on&&!string.IsNullOrWhiteSpace(packRoot)?Path.Combine(packRoot,FileName):null;
    }

    /// <summary>Parses and validates the file (see the class remarks); any invalid entry throws <see cref="InvalidDataException"/>.</summary>
    public static SpaceSites Parse(ReadOnlySpan<byte> bytes)
    {
        var parsed=SpaceSites.Parse(bytes,Format);
        // One beacon per tourist key in the whole file (a key is one sight; two systems with the same id would race in WithSights).
        var ids=new HashSet<ulong>();
        foreach(var system in parsed.Systems)
        {
            if(system.Installations.Count>0)throw new InvalidDataException("Sights-beacons file lists installations.");
            foreach(var site in system.Sites)
                if(!Valid(site,system.Address)||!ids.Add(SpaceSites.Id(site["bodysiteId"])!.Value))
                    throw new InvalidDataException("Sights-beacons file has an entry that is not an authored space tourist beacon.");
        }
        return parsed;
    }

    /// <summary>The farthest a beacon may be from its body's centre (100 light seconds; the builder's farthest is 4 radii of the largest gas giant or
    /// 1.25 x its outer ring).</summary>
    public const double MaximumDistance=3e10;
    /// <summary>Tag words of the captured tourist beacons (CAPTURE); an authored beacon carries one or more of them.</summary>
    private static readonly HashSet<string> TagWords=["Historical","Geological","Earthlike","Water","TourismEconomy","Permit","BinaryPlanets","BattleSite","Stations","Asteroids","Dust"];
    /// <summary>
    /// Every member of an entry and its fixed value (CAPTURE: a captured TouristBeacon_Space, in its order). The schema is closed: an entry must carry
    /// exactly these members (plus <c>bodysiteId</c>, <c>distFromSystem</c>, <c>tags</c>, <c>instances</c>, <c>name</c>, checked below), so no other name
    /// or value can reach the client from this file.
    /// </summary>
    private static readonly (string Member,string Value)[] Fixed=
    [
        ("bodyrot","0"),("bodyrotInSpace","0"),("hidden","0"),("station","\"\""),("gameplay","\""+Gameplay+"\""),("interiorGameplay","\"\""),("decoration","\"\""),
        ("cruiseDecoration","\"\""),("extraDecoration","\"\""),("levels","{}"),("bodysiteprototype","\""+Prototype+"\""),("fssSignalType","\""+Signal+"\""),
        ("overrides","\"\""),("scenarioCSMName","\"\""),("scenarioCSMState","\"\""),("dbname","\"\""),("dust","\"\""),("difficulty","\"\""),("audioLayer","\"\""),
        ("audioMessage","\"\""),("audioStart","null"),("audioInterval","null"),("audioRepeatCount","null"),("flatteningTextureOverride","\"\""),
        ("flatteningTextureWidth","null"),("flatteningTextureHeight","null"),("encounters","{}"),("movePlayerOnLogin","0"),("safeDropDistance","0"),
        ("scriptName","\"\""),("scriptStartDistance","null"),("scriptParameters","{}"),("generated","false"),("activity_type","{\"0\":\"Explorer\"}"),("activeInstance","0"),
    ];
    private static readonly HashSet<string> Members=[..Fixed.Select(f=>f.Member),"bodysiteId","distFromSystem","tags","instances","name"];
    private static readonly HashSet<string> ArrivalMembers=["starsystem_id","systemAddress","bodyAddr","posX","posY","posZ","rotX","rotY","rotZ","timestamp","state"];

    private static bool Valid(JsonObject site,ulong address)
    {
        if(site.Count!=Members.Count||!site.All(p=>Members.Contains(p.Key)))return false;
        foreach(var (member,value) in Fixed)if((site[member]?.ToJsonString()??"null")!=value)return false;
        if(SpaceSites.Id(site["bodysiteId"]) is not (>=FirstSite and <=LastSite))return false;
        if(Number(site["distFromSystem"]) is not (>=0 and <1e9))return false;
        if(site["tags"] is not JsonObject {Count:>=1 and <=4} tags||tags.Any(p=>SpaceSites.Text(p.Value) is not {} word||!TagWords.Contains(word)))return false;
        if(SpaceSites.Text(site["name"]) is not {Length:>0 and <=MaximumName} name||name.Any(char.IsControl))return false;
        if(site["instances"] is not JsonObject {Count:1} instances||instances["0"] is not JsonObject {Count:1} instance||instance["arrival"] is not JsonObject arrival)return false;
        if(arrival.Count!=ArrivalMembers.Count||!arrival.All(p=>ArrivalMembers.Contains(p.Key)))return false;
        if(SpaceSites.Id(arrival["systemAddress"])!=address||SpaceSites.Id(arrival["starsystem_id"]) is not 0||arrival["timestamp"] is not null
            ||SpaceSites.Text(arrival["state"])!="success")return false;
        if(Number(arrival["rotX"]) is not 0.0||Number(arrival["rotY"]) is not 0.0||Number(arrival["rotZ"]) is not 0.0)return false;
        if(SpaceSites.Id(arrival["bodyAddr"]) is not {} body||(body&FactionIdentity.SystemMask)!=address||body>>55==0)return false;
        if(Number(arrival["posX"]) is not {} x||Number(arrival["posY"]) is not {} y||Number(arrival["posZ"]) is not {} z)return false;
        var distance=Math.Sqrt(x*x+y*y+z*z);
        return double.IsFinite(distance)&&distance>=MinimumDistance&&distance<=MaximumDistance;
    }

    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==System.Text.Json.JsonValueKind.Number&&value.TryGetValue<double>(out var number)
        &&double.IsFinite(number)?number:null;
}
