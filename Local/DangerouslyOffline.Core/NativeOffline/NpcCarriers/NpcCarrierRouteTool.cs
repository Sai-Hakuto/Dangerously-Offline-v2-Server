using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Tool's entry to the route builder (DangerouslyOffline.Tool build-npc-carrier-routes): generates the default NPC carrier routes from an economy
/// pack and a galaxy pack directory into a private route file and returns its report (NPC-CARRIERS.md "Route file").
/// </summary>
public static class NpcCarrierRouteTool
{
    /// <param name="permits">Optional permit catalogue ({"permits":{"id":{"systems":[address]}}}, the resources/permits shape); its systems are never stops.</param>
    public static string Build(string packDirectory,string? galaxyDirectory,string? permits,string output,ulong? seed=null,string? corpus=null)
    {
        var locked=new HashSet<ulong>();
        if(permits is not null)
        {
            using var json=JsonDocument.Parse(File.ReadAllBytes(permits));
            var root=json.RootElement.TryGetProperty("permitDefinitions",out var nested)?nested:json.RootElement;
            foreach(var permit in root.GetProperty("permits").EnumerateObject())
                if(permit.Value.TryGetProperty("systems",out var systems))
                    foreach(var value in systems.EnumerateArray())if(value.TryGetUInt64(out var address))locked.Add(address);
        }
        var set=NativeNpcCarriers.Generate(packDirectory,galaxyDirectory,locked,new HashSet<string>(),output,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            seed??NativeNpcCarriers.DefaultSeed,corpus);
        return "permit systems excluded: "+locked.Count.ToString(CultureInfo.InvariantCulture)+"\nsource: "+set.Source+"\n"+NpcCarrierRoutes.Report(set);
    }
}
