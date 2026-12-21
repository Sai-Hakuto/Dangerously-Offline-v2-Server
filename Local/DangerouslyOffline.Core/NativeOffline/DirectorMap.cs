using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

internal static partial class DirectorConsole
{
    // Extra sections are separate from the signed-off economy catalogue and the historical replay.
    // Leave space within the 16 MiB reply for the two base64 archives, live rows, AX and profile header.
    internal const int SurveyByteCap=768*1024;
    private const int SurveyFileCap=4*1024*1024;
    private readonly record struct Survey(string Name,double X,double Y,double Z,bool Local);

    internal static JsonObject MapSurveys(string root,string workspace,ulong current)
    {
        var seen=new Dictionary<ulong,Survey>();
        void Keep(ulong id,string? name,double x,double y,double z,bool local)
        {
            // Reject invalid geometry instead of wrapping it into a spatial index bucket.
            static bool InGrid(double value,int offset)=>value>=-offset&&value<163840-offset;
            if(id is 0 or >FactionIdentity.SystemMask||name is not {Length:>0 and <=128}||string.IsNullOrWhiteSpace(name)||name.Any(char.IsControl)
                ||!InGrid(x,49985)||!InGrid(y,40985)||!InGrid(z,24105))return;
            seen[id]=new(name.Trim(),x,y,z,local);
        }
        static bool Coordinate(JsonElement element,out double value)
        {
            value=0;
            return element.ValueKind==JsonValueKind.Number&&element.TryGetDouble(out value);
        }
        try
        {
            var path=Path.Combine(root,"director-stars.json");
            if(File.Exists(path))
            {
                using var doc=JsonDocument.Parse(Read(path,SurveyFileCap),new JsonDocumentOptions{MaxDepth=8});
                var section=doc.RootElement;
                if(section.ValueKind!=JsonValueKind.Object||!section.TryGetProperty("format",out var format)
                    ||format.ValueKind!=JsonValueKind.Number||!format.TryGetInt32(out var version)||version!=1
                    ||!section.TryGetProperty("rows",out var entries)||entries.ValueKind!=JsonValueKind.Array)
                    throw new InvalidDataException("Expected director-stars format 1.");
                foreach(var entry in entries.EnumerateArray())
                    if(entry.ValueKind==JsonValueKind.Array&&entry.GetArrayLength()==5&&entry[0].ValueKind==JsonValueKind.String
                        &&ulong.TryParse(entry[0].GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var id)
                        &&entry[1].ValueKind==JsonValueKind.String&&Coordinate(entry[2],out var x)&&Coordinate(entry[3],out var y)&&Coordinate(entry[4],out var z))
                        Keep(id,entry[1].GetString(),x,y,z,false);
            }
        }
        catch(Exception e)when(e is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            OfflineDiagnostics.Current?.Write("warning","director","map.surveys","Could not read the supplemental star catalogue.",exception:e);
        }
        var setting=Environment.GetEnvironmentVariable(GalaxyStore.Variable)?.Trim().ToLowerInvariant();
        if(setting is not ("off" or "0" or "false"))
        {
            try
            {
                // Use the same address, generation and StarPos validation as GalaxyStore. No commander,
                // survey record, body, timestamp or source field is passed through this shared map.
                var overlay=new GalaxyOverlay{KeyStates=NativeSystemKeys.KeyState};
                overlay.Read(Path.Combine(workspace,GalaxyStore.DiscoveriesDirectory,"systems.jsonl"),workspace:true);
                foreach(var (id,entry) in overlay.Systems)
                    if(entry.Coords is {} p)Keep(id,entry.Name,p.X,p.Y,p.Z,true);
            }
            catch(Exception e)when(e is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                OfflineDiagnostics.Current?.Write("warning","director","map.discoveries","Could not read system discoveries for the galaxy map.",exception:e);
            }
        }

        var rows=new JsonArray();
        var bytes=0;
        // Keep the current location, then the most recently added local discoveries, before bundled stars.
        foreach(var (id,star) in seen.Reverse().OrderByDescending(pair=>pair.Key==current).ThenByDescending(pair=>pair.Value.Local))
        {
            var row=new JsonArray(Id(id),star.Name,star.X,star.Y,star.Z,star.Local);
            bytes+=Encoding.UTF8.GetByteCount(row.ToJsonString())+1;
            if(bytes>SurveyByteCap)break;
            rows.Add(row);
        }
        return new JsonObject{["format"]=1,["rows"]=rows,["truncated"]=seen.Count-rows.Count};
    }

    // Map-only read. Never convert an AX stage into a pilot scenario or invent a stop token.
    internal static JsonArray MapFronts(NativeThargoidWar war,NativeEscalationSnapshot snapshot)
    {
        var fronts=new JsonArray();
        var ids=new HashSet<ulong>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        JsonObject? Add(ulong address,string name,string stage,bool dynamic)
        {
            address&=FactionIdentity.SystemMask;
            if(address!=0?!ids.Add(address):string.IsNullOrWhiteSpace(name)||!names.Add(name))return null;
            var entry=new JsonObject{["system"]=address==0?"":Id(address),["name"]=name,["stage"]=stage,["dynamic"]=dynamic};
            if(address!=0)
            {
                // A fallback for a configured front outside all three catalogues. The UI identifies the estimate.
                var (x,y,z,uncertainty,_)=NpcCarrierRouteBuilder.BoxelCentre(address);
                entry["xyz"]=new JsonArray(x,y,z);
                entry["est"]=Math.Round(uncertainty,2);
            }
            fronts.Add(entry);
            return entry;
        }
        foreach(var row in war.FileSystems)
            Add(row.Address,row.Name,row.Phase.ToString(),false);
        foreach(var row in snapshot.Fronts)
        {
            if(row.Stage==NativeEscalationStage.Calm||war.FileNames(row.Address,row.System)
                ||Add(row.Address,row.System,row.Stage.ToString(),true) is not {} entry)continue;
            entry["since"]=row.Since;
            entry["due"]=row.Due;
            entry["score"]=row.Score;
            if(row.Threshold is {} threshold)entry["threshold"]=threshold;
        }
        return fronts;
    }
}
