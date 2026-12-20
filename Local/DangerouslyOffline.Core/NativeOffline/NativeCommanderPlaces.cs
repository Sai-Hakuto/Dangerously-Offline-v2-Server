using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// Where the commander is inside the current system, as the game's own journal last said (owner idea 2026-11-22, T-124: the terminal groups the missions
/// by what is near). The save knows the system, the docked market and whether the commander is on foot, but its ship position (<c>ua</c>) arrives only
/// with the launch upload (CARRIER-VENDOR.md: docked uploads carry no <c>ua</c>), so it is stale in supercruise and on a planet. The journal upload
/// (<c>PUT journal</c>) comes a few seconds after each event, so it is the fresh source.
/// <para>Read from these events (field names checked against the client's own journal files, build 334925): Location and Docked (DistFromStarLS, MarketID),
/// FSDJump and CarrierJump (the arrival star: 0 ls), SupercruiseEntry (distance unknown while flying), SupercruiseExit, ApproachBody, LeaveBody (BodyID),
/// Touchdown and Liftoff (BodyID, Latitude, Longitude), Disembark and Embark (OnPlanet, BodyID, MarketID), Undocked, ApproachSettlement (a settlement's
/// MarketID, BodyID and coordinates, kept per commander so an on-foot target can be measured). A body's distance from the star comes from the galaxy
/// store when the host has one (<c>bodyDistance</c>); otherwise the place has none.</para>
/// <para>Memory only (never in state.json: a restart starts empty and the terminal falls back to the save). Keyed by the native user id, one instance per
/// game session host (tests construct their own). An event older than the stored one (a re-sent upload) is ignored. Never throws for content.</para>
/// </summary>
internal sealed class NativeCommanderPlaces
{
    /// <summary>POLICY: approached settlements kept per commander (newest first out when full).</summary>
    internal const int MaximumSettlements=64;

    /// <summary>The commander's place: <see cref="Body"/> is the client's body index (the journal BodyID, the same index as a save address's bits 55+ and an
    /// offer's SettlementBodyId), <see cref="DistanceLs"/> the distance from the system's main star in light seconds.</summary>
    internal sealed record Place(ulong System,string Stamp,uint? Body,string? BodyName,double? DistanceLs,bool OnPlanet,bool Landed,double? Latitude,double? Longitude,ulong Market);
    /// <summary>A settlement the commander approached (journal ApproachSettlement).</summary>
    internal sealed record Settlement(ulong System,uint Body,string BodyName,double Latitude,double Longitude);

    private ImmutableDictionary<uint,(Place Place,long Version)> places=ImmutableDictionary<uint,(Place,long)>.Empty;
    private ImmutableDictionary<uint,ImmutableDictionary<ulong,(Settlement Site,long Seen)>> settlements=ImmutableDictionary<uint,ImmutableDictionary<ulong,(Settlement,long)>>.Empty;
    private long sequence;
    private readonly object gate=new();

    private static readonly string[] Events=["\"Location\"","\"FSDJump\"","\"CarrierJump\"","\"SupercruiseEntry\"","\"SupercruiseExit\"","\"ApproachBody\"","\"LeaveBody\"",
        "\"Touchdown\"","\"Liftoff\"","\"Disembark\"","\"Embark\"","\"Docked\"","\"Undocked\"","\"ApproachSettlement\""];
    private const int MaximumLine=65_536;

    /// <summary>The commander's last journal place, or null (none since this host started).</summary>
    internal Place? Of(uint user)=>user!=0&&Volatile.Read(ref places).TryGetValue(user,out var entry)?entry.Place:null;
    /// <summary>A counter that moves whenever the commander's place changes (0: none known): the terminal projection's fingerprint.</summary>
    internal long Version(uint user)=>user!=0&&Volatile.Read(ref places).TryGetValue(user,out var entry)?entry.Version:0;
    /// <summary>A settlement the commander approached, by its market id, or null.</summary>
    internal Settlement? SettlementOf(uint user,ulong market)=>user!=0&&market!=0&&Volatile.Read(ref settlements).TryGetValue(user,out var mine)&&mine.TryGetValue(market,out var entry)?entry.Site:null;

    /// <summary>Folds one journal upload into the commander's place. Returns true when the place changed.</summary>
    /// <param name="bodyDistance">The distance of (system, body index) from the main star in ls, or null when unknown (no galaxy store).</param>
    internal bool Ingest(uint user,ReadOnlySpan<byte> journal,Func<ulong,uint,double?>? bodyDistance=null)
    {
        if(user==0||journal.Length==0)return false;
        string text;
        try{text=Encoding.UTF8.GetString(journal);}
        catch(ArgumentException){return false;}
        lock(gate)
        {
            var known=places.TryGetValue(user,out var entry)?entry.Place:null;
            var place=known;
            var sites=settlements.TryGetValue(user,out var mine)?mine:ImmutableDictionary<ulong,(Settlement,long)>.Empty;
            var sitesBefore=sites;
            foreach(var line in text.Split('\n'))
            {
                if(line.Length is 0 or >MaximumLine||!Events.Any(e=>line.Contains(e,StringComparison.Ordinal)))continue;
                try
                {
                    using var document=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
                    var e=document.RootElement;
                    if(e.ValueKind!=JsonValueKind.Object||Text(e,"event") is not {} name)continue;
                    var stamp=Text(e,"timestamp")??"";
                    if(place is not null&&stamp.Length>0&&place.Stamp.Length>0&&string.CompareOrdinal(stamp,place.Stamp)<0)continue;   // a re-sent older upload
                    place=Apply(place,name,e,stamp,bodyDistance,ref sites);
                }
                catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException){}
            }
            var changed=place is not null&&!Same(place,known);
            if(changed)places=places.SetItem(user,(place!,++sequence));
            else if(place is not null&&known is not null&&place.Stamp!=known.Stamp)places=places.SetItem(user,(place,entry.Version));
            if(!ReferenceEquals(sites,sitesBefore))
            {
                // Bounded: the settlements seen longest ago go first.
                if(sites.Count>MaximumSettlements)foreach(var old in sites.OrderBy(pair=>pair.Value.Item2).Take(sites.Count-MaximumSettlements).ToArray())sites=sites.Remove(old.Key);
                settlements=settlements.SetItem(user,sites);
            }
            return changed;
        }
    }

    /// <summary>Equal places, the event time aside.</summary>
    private static bool Same(Place a,Place? b)=>b is not null&&a with{Stamp=""}==b with{Stamp=""};

    private Place? Apply(Place? place,string name,JsonElement e,string stamp,Func<ulong,uint,double?>? bodyDistance,ref ImmutableDictionary<ulong,(Settlement,long)> sites)
    {
        var system=Unsigned(e,"SystemAddress");
        // Undocked and Embark aboard name no system: they keep the current one.
        if(system is null or 0)
        {
            if(place is null)return null;
            return name switch
            {
                "Undocked"=>place with{Stamp=stamp,Market=0},
                "Embark"=>place with{Stamp=stamp},
                _=>place,
            };
        }
        var id=Body(e,"BodyID");
        double? Lookup(uint? body){if(body is not {} index||bodyDistance is null)return null;try{return bodyDistance(system.Value,index) is {} ls&&double.IsFinite(ls)&&ls>=0?ls:null;}catch(Exception error)when(error is not OutOfMemoryException){return null;}}
        // A system the place does not know: something (a jump) was missed; nothing of the old place holds there.
        var here=place is not null&&place.System==system?place:new Place(system.Value,stamp,null,null,null,false,false,null,null,0);
        here=here with{Stamp=stamp};
        switch(name)
        {
            case "FSDJump" or "CarrierJump":
            {
                var star=Text(e,"BodyType") is null or "Star";
                return new Place(system.Value,stamp,id,Text(e,"Body"),Number(e,"DistFromStarLS")??(star?0:Lookup(id)),false,false,null,null,
                    name=="CarrierJump"&&Flag(e,"Docked")==true?Unsigned(e,"MarketID")??0:0);
            }
            case "Location":
            {
                var lat=Number(e,"Latitude");var lon=Number(e,"Longitude");
                var surface=lat is not null&&lon is not null&&Text(e,"BodyType")=="Planet";
                return new Place(system.Value,stamp,Text(e,"BodyType")=="Station"?null:id,Text(e,"BodyType")=="Station"?null:Text(e,"Body"),Number(e,"DistFromStarLS")??Lookup(id),
                    surface,surface,lat,lon,Flag(e,"Docked")==true?Unsigned(e,"MarketID")??0:0);
            }
            case "SupercruiseEntry":
                return here with{Body=null,BodyName=null,DistanceLs=null,OnPlanet=false,Landed=false,Latitude=null,Longitude=null,Market=0};
            case "SupercruiseExit":
            {
                // At a station the BodyID is the station's own entry, not a body; its distance comes with Docked.
                var station=Text(e,"BodyType")=="Station";
                return here with{Body=station?null:id,BodyName=station?null:Text(e,"Body"),DistanceLs=station?null:Lookup(id),OnPlanet=false,Landed=false,Latitude=null,Longitude=null,Market=0};
            }
            case "ApproachBody":
                return here with{Body=id,BodyName=Text(e,"Body"),DistanceLs=Lookup(id)??here.DistanceLs,OnPlanet=false,Landed=false};
            case "LeaveBody":
                // Still about where the body is; no longer at it.
                return here with{Body=null,BodyName=null,OnPlanet=false,Landed=false,Latitude=null,Longitude=null};
            case "Touchdown" or "Liftoff":
            {
                var touch=name=="Touchdown";
                if(Flag(e,"OnPlanet")==false)return here with{Landed=false};
                return here with{Body=id??here.Body,BodyName=Text(e,"Body")??here.BodyName,DistanceLs=Lookup(id)??here.DistanceLs,OnPlanet=true,Landed=touch,
                    Latitude=Number(e,"Latitude")??here.Latitude,Longitude=Number(e,"Longitude")??here.Longitude};
            }
            case "Disembark" or "Embark":
            {
                var planet=Flag(e,"OnPlanet")==true;var market=Flag(e,"OnStation")==true?Unsigned(e,"MarketID")??0:0;
                return here with{Body=planet?id??here.Body:here.Body,BodyName=planet?Text(e,"Body")??here.BodyName:here.BodyName,OnPlanet=planet,Market=market,
                    DistanceLs=(planet?Lookup(id):null)??here.DistanceLs};
            }
            case "Docked":
                return here with{Market=Unsigned(e,"MarketID")??0,DistanceLs=Number(e,"DistFromStarLS")??here.DistanceLs};
            case "Undocked":
                return here with{Market=0};
            case "ApproachSettlement":
            {
                var market=Unsigned(e,"MarketID");var lat=Number(e,"Latitude");var lon=Number(e,"Longitude");
                if(market is {} m&&m!=0&&id is {} body&&lat is {} la&&lon is {} lo)sites=sites.SetItem(m,(new Settlement(system.Value,body,Text(e,"BodyName")??"",la,lo),Interlocked.Increment(ref sequence)));
                // The commander is near this settlement: its coordinates stand in for his until a touchdown says where he is.
                var same=here.Body==id;
                return here with{Body=id??here.Body,BodyName=Text(e,"BodyName")??here.BodyName,DistanceLs=Lookup(id)??here.DistanceLs,
                    Latitude=same&&here.Latitude is not null?here.Latitude:lat,Longitude=same&&here.Longitude is not null?here.Longitude:lon};
            }
            default:return place;
        }
    }

    private static string? Text(JsonElement e,string name)=>e.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0 and <=256} text?text:null;
    private static ulong? Unsigned(JsonElement e,string name)=>e.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetUInt64(out var number)?number:null;
    private static uint? Body(JsonElement e,string name)=>e.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetUInt32(out var number)&&number<=511?number:null;
    private static double? Number(JsonElement e,string name)=>e.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetDouble(out var number)&&double.IsFinite(number)?number:null;
    private static bool? Flag(JsonElement e,string name)=>e.TryGetProperty(name,out var value)?value.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null}:null;
}
