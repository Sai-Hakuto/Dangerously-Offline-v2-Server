using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The economy pack's optional space-sites file (<see cref="FileName"/>, format <see cref="Format"/>, written by extract_space_sites.py
/// from private captures; SPACE-SITES.md): per system the official <c>unownedSettlements</c> entries without conflict zones (megaships,
/// tourist beacons, listening posts, number stations, unowned installations, wrecks, Titan wrecks) and the official owned orbital
/// installations (gameplayPOI markets without docking) the pack lacks, by owner faction NAME.
/// <c>{"format","systems":{"&lt;address&gt;":{"name","sites":[entry...],"installations":[{"owner":name,"market":{...}}]}}}</c>; other members
/// are ignored. Any invalid content throws <see cref="InvalidDataException"/> (the caller serves documents without it).
/// EVIDENCE (captures 2026-10-25..31, 66 systems): unowned entries carry their own pose (instances.0.arrival: bodyAddr, pos, rot), prefab,
/// prototype, signal type and script; none names a faction; RPC18 replies of the 18 megaship systems carry only nav beacons and resource
/// sites, so the document entry is the only server data of these sites.
/// </summary>
public sealed class SpaceSites
{
    public const string Format="edo-space-sites/1",FileName="space-sites.json",Variable="EDO_SPACE_SITES";
    public const long MaximumBytes=32L<<20;
    public const int MaximumSystems=100_000,MaximumPerSystem=4096;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private readonly Dictionary<ulong,SpaceSiteSystem> systems;

    private SpaceSites(Dictionary<ulong,SpaceSiteSystem> systems)=>this.systems=systems;

    public SpaceSiteSystem? Find(ulong address)=>systems.GetValueOrDefault(address);
    /// <summary>Every system of the file (sightseeing stop candidates read its tourist beacons).</summary>
    public IEnumerable<SpaceSiteSystem> Systems=>systems.Values;
    public int SystemCount=>systems.Count;
    public int SiteCount=>systems.Values.Sum(s=>s.Sites.Count);
    public int InstallationCount=>systems.Values.Sum(s=>s.Installations.Count);

    /// <summary>Parses and validates the file content (UTF-8, a BOM accepted).</summary>
    public static SpaceSites Parse(ReadOnlySpan<byte> bytes)=>Parse(bytes,Format);
    /// <summary>Parses a file of the same shape under another format name (<see cref="SightsBeacons.Format"/>).</summary>
    internal static SpaceSites Parse(ReadOnlySpan<byte> bytes,string format)
    {
        if(bytes.Length>MaximumBytes)throw new InvalidDataException("Space-sites file exceeds its bound.");
        if(bytes.StartsWith("﻿"u8))bytes=bytes[3..];
        JsonNode? node;
        try{node=JsonNode.Parse(bytes,documentOptions:new JsonDocumentOptions{MaxDepth=64});}
        catch(JsonException error){throw new InvalidDataException("Space-sites file is not valid JSON.",error);}
        if(node is not JsonObject root||Text(root["format"])!=format||root["systems"] is not JsonObject list)
            throw new InvalidDataException($"Space-sites file is not {format}.");
        if(list.Count>MaximumSystems)throw new InvalidDataException("Space-sites file lists too many systems.");
        var map=new Dictionary<ulong,SpaceSiteSystem>();
        foreach(var (key,value) in list)
        {
            if(!ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||address>SystemMask||value is not JsonObject system)
                throw new InvalidDataException("Space-sites file has an invalid system entry.");
            var sites=new List<JsonObject>();var installations=new List<(string,JsonObject)>();
            if(system["sites"] is JsonArray siteList)
                foreach(var item in siteList)
                {
                    if(item is not JsonObject site||Id(site["bodysiteId"]) is not >0||!ArrivalsIn(site,address))
                        throw new InvalidDataException("Space-sites file has an invalid site entry.");
                    sites.Add(site);
                }
            else if(system.ContainsKey("sites"))throw new InvalidDataException("Space-sites sites is not an array.");
            if(system["installations"] is JsonArray installationList)
                foreach(var item in installationList)
                {
                    if(item is not JsonObject entry||Text(entry["owner"]) is not {Length:>0} owner||entry["market"] is not JsonObject market
                        ||Id(market["id"]) is not >0||Text(market["poiType"]) is null)
                        throw new InvalidDataException("Space-sites file has an invalid installation entry.");
                    installations.Add((owner,market));
                }
            else if(system.ContainsKey("installations"))throw new InvalidDataException("Space-sites installations is not an array.");
            if(sites.Count+installations.Count>MaximumPerSystem)throw new InvalidDataException("Space-sites file lists too many sites for one system.");
            map[address]=new(address,Text(system["name"])??"",sites,installations){TouristCoords=ReadCoords(system["coords"])};
        }
        return new(map);
    }

    // Optional survey coordinates are only a fallback for tour stops outside the populated digest.
    // Bad optional metadata must neither invalidate captured sites nor create a stop at the origin.
    private static (double X,double Y,double Z)? ReadCoords(JsonNode? node)
    {
        static bool Axis(JsonNode? value,out double axis)
        {
            axis=0;
            return value is JsonValue number&&number.TryGetValue(out axis)&&Math.Abs(axis)<=100_000;
        }
        return node is JsonArray {Count:3} a&&Axis(a[0],out var x)&&Axis(a[1],out var y)&&Axis(a[2],out var z)?(x,y,z):null;
    }

    /// <summary>Every instance arrival names this system (a site of another system would be placed in the wrong frame).</summary>
    private static bool ArrivalsIn(JsonObject site,ulong address)
    {
        if(site["instances"] is not JsonObject instances||instances.Count==0)return false;
        foreach(var (_,instance) in instances)
            if(instance?["arrival"] is not JsonObject arrival||Id(arrival["systemAddress"])!=address)return false;
        return true;
    }

    /// <summary>
    /// The captured sites plus the registry's authored tourist beacons (EDO_SIGHTS_BEACONS, docs/SIGHTS-SPAWN.md). POLICY: a captured site always
    /// wins: an authored beacon whose bodysiteId any captured system already lists is dropped (one beacon per tourist key, at its official place),
    /// and inside a system the captured entries come first. Every system of the result serves space beacons with the orbital same-body rule
    /// (<see cref="SpaceSiteSystem.OrbitalSpaceBeacons"/>).
    /// </summary>
    internal static SpaceSites WithSights(SpaceSites? captured,SpaceSites sights)
    {
        var map=new Dictionary<ulong,SpaceSiteSystem>();
        var taken=new HashSet<ulong>();
        foreach(var system in captured?.systems.Values??Enumerable.Empty<SpaceSiteSystem>())
        {
            map[system.Address]=system with{OrbitalSpaceBeacons=true};
            foreach(var site in system.Sites)if(Id(site["bodysiteId"]) is {} id)taken.Add(id);
        }
        foreach(var system in sights.systems.Values)
        {
            var added=system.Sites.Where(site=>Id(site["bodysiteId"]) is {} id&&taken.Add(id)).ToArray();
            if(added.Length==0)continue;
            map[system.Address]=map.TryGetValue(system.Address,out var existing)
                ?existing with{Sites=[..existing.Sites,..added],TouristCoords=existing.TouristCoords??system.TouristCoords}
                :system with{Sites=added,Installations=[],OrbitalSpaceBeacons=true};
        }
        return new(map);
    }

    /// <summary>The systems <paramref name="keep"/> accepts (the same instance when it accepts all).</summary>
    internal SpaceSites Where(Func<SpaceSiteSystem,bool> keep)
    {
        var kept=systems.Where(pair=>keep(pair.Value)).ToDictionary();
        return kept.Count==systems.Count?this:new(kept);
    }

    internal static ulong? Id(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<ulong>(out var id)?id
        :node is JsonValue other&&other.GetValueKind()==JsonValueKind.Number&&ulong.TryParse(other.ToJsonString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
    internal static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
}

/// <summary>The space sites of one system: verbatim unowned entries and owned installations (owner faction name, verbatim market).</summary>
public sealed record SpaceSiteSystem(ulong Address,string Name,IReadOnlyList<JsonObject> Sites,IReadOnlyList<(string Owner,JsonObject Market)> Installations)
{
    internal (double X,double Y,double Z)? TouristCoords{get;init;}
    /// <summary>
    /// EDO_SIGHTS_BEACONS on (<see cref="SpaceSites.WithSights"/>): a <c>TouristBeacon_Space</c> entry takes the orbital same-body rule (its pose is an
    /// orbit of the body: CAPTURE bodyrot 0, |pos| 1.55-4.27 body radii over 24 planet-orbit beacons, docs/SIGHTS-SPAWN.md) instead of the strict surface rule, which withholds a beacon
    /// over a body that is not landable (a water world). False (switch off): every entry keeps the surface rule, exactly as before.
    /// </summary>
    public bool OrbitalSpaceBeacons{get;init;}
}

/// <summary>
/// Merges a system's space sites into a built GET starsystem document (run after the overlay, before the war pass, so war-zone ids avoid
/// them). POLICY: entries are served exactly as captured (names in the capture language; megaships at their captured position although
/// official megaships move weekly); a site whose bodysiteId the document already serves (overlay copy, synthetic carrier or site id) is
/// skipped, so the pass is idempotent and the overlay wins; an installation joins the polity of its owner faction (resolved by name
/// through the document's own minorFactions, so ids stay the host's), gets the host's synthetic site id like overlay added markets,
/// and is skipped when its market id is already served, its owner has no polity here, or its synthetic site id is taken.
/// When anything was added, lastChanged moves forward deterministically (never past now) so a client's cached copy is refetched.
/// </summary>
public static class SpaceSitePass
{
    private static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    /// <summary>The closest a space tourist beacon may be to its body's centre, in body radii, when the radius is known (POLICY; the captured
    /// planet-orbit beacons are at 1.55-4.27 radii, the builder writes 2.0-4.0).</summary>
    public const double MinimumOrbitRadii=1.5;

    /// <summary>The client-frame body radii a document's placements know (surface placements and orbital stations' parents), or null when none.</summary>
    public static Func<uint,double?>? Radii(SystemBodySites? sites)
    {
        if(sites is null)return null;
        var radii=new Dictionary<uint,double>();
        foreach(var site in sites.Sites.Values)if(double.IsFinite(site.Radius)&&site.Radius>0)radii.TryAdd(site.BodyId,site.Radius);
        foreach(var body in sites.Orbital.Values)if(body.Radius is {} r&&double.IsFinite(r)&&r>0)radii.TryAdd(body.BodyId,r);
        return radii.Count==0?null:body=>radii.TryGetValue(body,out var r)?r:null;
    }

    /// <summary>POLICY: the lastChanged floor of a document whose megaship copy was collapsed (2026-11-22 21:00 UTC, after every build that served
    /// both copies; docs/missions/MEGASHIP-DUPLICATE.md).</summary>
    public const long MegashipCollapseStamp=1_795_381_200;

    /// <summary>The identity of a megaship entry (bodysiteprototype MegaShipBodySite): its name and arrival body, else null.</summary>
    internal static (string Name,ulong Body)? MegashipKey(JsonObject site)=>
        SpaceSites.Text(site["bodysiteprototype"])=="MegaShipBodySite"&&SpaceSites.Text(site["name"]) is {Length:>0} name
            &&site["instances"]?["0"]?["arrival"] is JsonObject arrival&&SpaceSites.Id(arrival["bodyAddr"]) is {} body?(name,body):null;

    /// <summary>The entry's arrival is on a body of known radius and closer than <see cref="MinimumOrbitRadii"/> radii to its centre (or unreadable).</summary>
    private static bool TooClose(JsonObject site,Func<uint,double?> bodyRadius)
    {
        if(site["instances"]?["0"]?["arrival"] is not JsonObject arrival||SpaceSites.Id(arrival["bodyAddr"]) is not {} body||body>>55==0
            ||bodyRadius((uint)(body>>55)) is not {} radius)return false;
        try
        {
            double x=arrival["posX"]!.GetValue<double>(),y=arrival["posY"]!.GetValue<double>(),z=arrival["posZ"]!.GetValue<double>();
            var distance=Math.Sqrt(x*x+y*y+z*z);
            return !double.IsFinite(distance)||distance<MinimumOrbitRadii*radius;
        }
        catch(Exception error)when(error is NullReferenceException or InvalidOperationException or FormatException){return true;}
    }

    /// <param name="placed">Receives the synthetic site ids of added installations (the document's placed body sites).</param>
    /// <param name="lastChanged">The document's stamp after the pass when it changed, else null.</param>
    /// <param name="sameBody">SystemBodySites.SameBody (null = 1:1): captured sites and installations are served only when every body their poses
    /// name has a client counterpart (moved to its index); otherwise withheld (GALAXY-STORE.md "Confirmed bodies").</param>
    /// <param name="bodyRadius">The served radius (metres) of a client-frame body index when the document's placements know it (<see cref="Radii"/>);
    /// with <see cref="SpaceSiteSystem.OrbitalSpaceBeacons"/> a space tourist beacon closer than <see cref="MinimumOrbitRadii"/> radii to its body's
    /// centre is withheld (captured or authored; POLICY: the captured planet-orbit beacons are at 1.55 radii or more).</param>
    public static string Apply(string json,SpaceSiteSystem? sites,long nowUnixSeconds,List<ulong> placed,out long? lastChanged,Func<uint,bool,uint?>? sameBody=null,
        Func<uint,double?>? bodyRadius=null)
    {
        lastChanged=null;
        if(sites is null||sites.Sites.Count+sites.Installations.Count==0)return json;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        var used=new HashSet<ulong>();var markets=new HashSet<ulong>();
        var polities=outer["polities"] as JsonObject;
        foreach(var (_,node) in polities??[])
            if(node?["markets"] is JsonObject list)
                foreach(var (_,market) in list)
                {
                    if(SpaceSites.Id(market?["id"]) is {} id)markets.Add(id);
                    if(SpaceSites.Id(market?["bodysiteId"]) is {} site)used.Add(site);
                }
        if(outer["unownedSettlements"] is not JsonObject unowned)outer["unownedSettlements"]=unowned=new JsonObject();
        var ships=new HashSet<(string Name,ulong Body)>();
        foreach(var (_,node) in unowned)
        {
            if(SpaceSites.Id(node?["bodysiteId"]) is {} site)used.Add(site);
            if(node is JsonObject entry&&MegashipKey(entry) is {} key)ships.Add(key);
        }
        var fingerprint=BodySiteFields.Mix(sites.Address);var changed=false;var collapsed=false;
        foreach(var site in sites.Sites)
        {
            var id=SpaceSites.Id(site["bodysiteId"])!.Value;
            if(used.Contains(id))continue;
            var copy=(JsonObject)site.DeepClone();
            // An unowned settlement is a body site: a surface pose (strict same-body rule); with EDO_SIGHTS_BEACONS a space tourist beacon is an orbit.
            var surface=!(sites.OrbitalSpaceBeacons&&SpaceSites.Text(site["gameplay"])==SightsBeacons.Gameplay);
            if(sameBody is not null&&!StarsystemContent.ToClientFrame(copy,sites.Address,body=>sameBody(body,surface)))continue;
            if(!surface&&bodyRadius is not null&&TooClose(copy,bodyRadius))continue;
            // The same megaship captured on another day under another bodysiteId (official ids change; TEST 2026-11-22, LFT 926 Banner-class Hauler:
            // overlay id N, space-sites id N+1) is one ship: the overlay copy is kept, this one is not added (docs/missions/MEGASHIP-DUPLICATE.md). The
            // overlay keeps its captured body, so the captured body of this entry matches it as well as its client-frame body.
            if(MegashipKey(copy) is {} ship&&(MegashipKey(site) is {} captured&&ships.Contains(captured)||!ships.Add(ship))){collapsed=true;continue;}
            used.Add(id);
            unowned[unowned.Count.ToString(CultureInfo.InvariantCulture)]=copy;
            fingerprint=BodySiteFields.Mix(fingerprint^id);changed=true;
        }
        if(sites.Installations.Count>0&&polities is not null)
        {
            var owners=new Dictionary<string,ulong>(StringComparer.Ordinal);
            if(inner["minorFactions"] is JsonObject factions)
                foreach(var (_,node) in factions)
                    if(SpaceSites.Text(node?["name"]) is {} name&&SpaceSites.Id(node?["id"]) is {} fid)owners.TryAdd(name,fid);
            foreach(var (owner,official) in sites.Installations)
            {
                var id=SpaceSites.Id(official["id"])!.Value;
                if(markets.Contains(id)||!owners.TryGetValue(owner,out var faction))continue;
                var polity=polities.Select(p=>p.Value).OfType<JsonObject>().FirstOrDefault(p=>SpaceSites.Id(p["controllingMinorFaction"])==faction);
                if(polity?["markets"] is not JsonObject list)continue;
                if(official.ContainsKey("bodysiteId")&&used.Contains((ulong)BodySiteFields.SyntheticSiteId(id)))continue;
                var frame=(JsonObject)official.DeepClone();
                var pose=official.ContainsKey("bodysiteId");
                if(sameBody is not null&&!StarsystemContent.ToClientFrame(frame,sites.Address,body=>sameBody(body,pose)))continue;
                var added=StarsystemContent.AddedMarket(frame,id,placed);
                if(SpaceSites.Id(added["bodysiteId"]) is {} site)used.Add(site);
                list[id.ToString(CultureInfo.InvariantCulture)]=added;markets.Add(id);
                fingerprint=BodySiteFields.Mix(fingerprint^~id);changed=true;
            }
        }
        if(!changed&&!collapsed)return json;
        if(changed&&SpaceSites.Id(inner["lastChanged"]) is {} last)
        {
            // Same deterministic rule as the war pass: last + 1 + (hash mod 1 h), else last + 1, never beyond now.
            var bumped=(long)last+1+(long)(fingerprint%3600);
            if(bumped>nowUnixSeconds)bumped=(long)last+1;
            if(bumped<=nowUnixSeconds){inner["lastChanged"]=bumped;lastChanged=bumped;}
        }
        // A collapsed megaship copy: earlier builds served both copies under a stamp a client may still hold, so the stamp moves to at least
        // MegashipCollapseStamp (idempotent; never beyond now) and the client refetches the one-copy document.
        if(collapsed&&MegashipCollapseStamp<=nowUnixSeconds&&SpaceSites.Id(inner["lastChanged"]) is {} current&&(long)current<MegashipCollapseStamp)
        {
            inner["lastChanged"]=MegashipCollapseStamp;lastChanged=MegashipCollapseStamp;changed=true;
        }
        return changed?root.ToJsonString(Options):json;
    }
}
