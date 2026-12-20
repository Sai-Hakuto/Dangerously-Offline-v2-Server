using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The tourist beacons a served starsystem document really lists (unownedSettlements, TouristBeacon_Space / _Planet), as the sightseeing stops
/// must use them: the space-sites set can hold a beacon the document withholds (SpaceSitePass: a body the client tree does not confirm, an orbit too
/// close to a known body radius), and a stop on it could never be completed. Owner rule: nothing unservable enters mission generation. The same
/// served check as the megaship targets (NativeMegashipFamily.Served). Parsed beacons are cached per document instance.
/// </summary>
internal static class NativeServedTouristBeacons
{
    private static readonly ConditionalWeakTable<string,Dictionary<ulong,(ulong Body,string Name)>> cache=new();

    /// <summary>The beacon <paramref name="site"/> as the served document <paramref name="json"/> of <paramref name="system"/> lists it (its
    /// client-frame arrival body and served name), else null.</summary>
    internal static NativeTouristBeacon? Served(string json,ulong system,string systemName,ulong site)
    {
        var beacons=cache.GetValue(json,text=>
        {
            var map=new Dictionary<ulong,(ulong,string)>();
            try
            {
                if(JsonNode.Parse(text) is JsonObject root&&root["starsystem"]?["unownedSettlements"] is JsonObject unowned)
                    foreach(var (_,node) in unowned)
                        if(node is JsonObject entry&&SpaceSites.Text(entry["gameplay"]) is "TouristBeacon_Space" or "TouristBeacon_Planet"
                            &&SpaceSites.Id(entry["bodysiteId"]) is {} id&&SpaceSites.Text(entry["name"]) is {Length:>0} name
                            &&entry["instances"]?["0"]?["arrival"] is JsonObject arrival&&SpaceSites.Id(arrival["bodyAddr"]) is {} body)
                            map.TryAdd(id,(body,name));
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
            return map;
        });
        return beacons.TryGetValue(site,out var served)?new(system,systemName,site,served.Name,served.Body):null;
    }
}
