using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Optional, offline-built POI-title pairs. Only captured space-site labels are projected, after discovery filtering.
/// No changes to cached documents, source overlays, authored systems, markets, geometry or RPC18 prototypes.</summary>
internal sealed class NativePoiLabels(Func<long> clock)
{
    internal const string FileName="poi-labels.json",Format="edo-poi-labels/1";
    private const int MaximumBytes=4<<20,MaximumLabels=4096;
    private sealed record Label(ulong System,ulong Site,string Gameplay,string Source,string Ru,string En);
    private IReadOnlyDictionary<(ulong,ulong),Label> labels=new Dictionary<(ulong,ulong),Label>();
    private (string Path,long Length,DateTime Written)? stamp;
    private long nextCheck=long.MinValue;

    private readonly object gate=new();

    /// <summary>Reloads the sidecar when it changed (at most every 10 s). Called by the starsystem GET and by the mission board
    /// (<see cref="TouristTitle"/>) on different threads, so one refresh runs at a time; readers take the admitted map by reference.</summary>
    internal void Refresh(string? packRoot)
    {
        lock(gate)RefreshLocked(packRoot);
    }
    private void RefreshLocked(string? packRoot)
    {
        if(clock()<nextCheck)return;
        nextCheck=clock()+10;
        if(string.IsNullOrEmpty(packRoot)){labels=new Dictionary<(ulong,ulong),Label>();stamp=null;return;}
        var path=Path.Combine(packRoot,FileName);
        try
        {
            var info=new FileInfo(path);
            if(!info.Exists){labels=new Dictionary<(ulong,ulong),Label>();stamp=null;return;}
            var current=(path,info.Length,info.LastWriteTimeUtc);
            if(stamp==current)return;
            try
            {
                if(info.Length>MaximumBytes)throw new InvalidDataException("POI labels file exceeds its bound.");
                labels=Parse(File.ReadAllBytes(path));stamp=current;
            }
            catch(Exception error)when(error is JsonException or ArgumentException or InvalidDataException)
            {
                labels=new Dictionary<(ulong,ulong),Label>();stamp=current;
                OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.poi-labels.invalid","POI labels rejected; original labels retained.",exception:error);
            }
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            // Transient I/O: retain the last admitted mapping and retry after the normal interval.
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.poi-labels.read","POI labels could not be read; retrying later.",exception:error);
        }
    }

    private static IReadOnlyDictionary<(ulong,ulong),Label> Parse(byte[] bytes)
    {
        if(bytes.Length>MaximumBytes)throw new InvalidDataException("POI labels file exceeds its bound.");
        if(JsonNode.Parse(bytes,documentOptions:new(){MaxDepth=16}) is not JsonObject root||Text(root["format"])!=Format
            ||root["sources"] is not JsonObject sources||root["labels"] is not JsonArray rows||rows.Count>MaximumLabels)
            throw new InvalidDataException("Invalid POI labels format.");
        foreach(var key in new[]{"sites","ru","en"})
            if(Text(sources[key]) is not {Length:64} hash||!hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("POI labels source hash is invalid.");
        var result=new Dictionary<(ulong,ulong),Label>();
        foreach(var node in rows)
        {
            if(node is not JsonObject row||SpaceSites.Id(row["systemAddress"]) is not {} system||system==0||system>0x007F_FFFF_FFFF_FFFFUL
                ||SpaceSites.Id(row["bodysiteId"]) is not {} site||site==0||Text(row["gameplay"]) is not {} gameplay
                ||Title(row["ru"]) is not {} ru||Title(row["en"]) is not {} en
                ||Title(row["sourceName"]) is not {} source||source!=ru&&source!=en)
                throw new InvalidDataException("Invalid POI label binding.");
            ValidateOrigin(row,sources,gameplay);
            if(!result.TryAdd((system,site),new(system,site,gameplay,source,ru,en)))
                throw new InvalidDataException("Duplicate POI label identity.");
        }
        return result;
    }
    private static void ValidateOrigin(JsonObject row,JsonObject sources,string gameplay)
    {
        var origin=row.ContainsKey("origin")?Text(row["origin"]):"dictionary-pair";
        if(origin=="dictionary-pair")
        {
            if(Text(row["key"]) is not {} key||!Domain(key,gameplay)
                ||row.ContainsKey("policyId")||row.ContainsKey("agreementKeys")||row.ContainsKey("reviewSha256"))
                throw new InvalidDataException("Invalid dictionary-pair POI origin.");
            return;
        }
        if(origin is not ("dictionary-value-agreement" or "root-reviewed-display-policy")||row.ContainsKey("key")
            ||!Hash(Text(sources["reviewedOverrides"]))||!Hash(Text(sources["reviewedSelection"]))
            ||Text(row["reviewSha256"])!=Text(sources["reviewedOverrides"])
            ||row["nativeKeyBindingProved"] is not JsonValue flag||!flag.TryGetValue<bool>(out var native)||native)
            throw new InvalidDataException("Invalid reviewed POI origin/provenance.");
        if(origin=="dictionary-value-agreement")
        {
            if(gameplay!="Settlement_Unflattened_WreckedSidewinder_001_LC"||row.ContainsKey("policyId")||row["agreementKeys"] is not JsonArray keys||keys.Count!=2
                ||keys.Any(k=>Text(k) is not {Length:>0 and <=160})||Text(keys[0])==Text(keys[1]))
                throw new InvalidDataException("Invalid POI dictionary-value agreement.");
        }
        else if(gameplay is not ("ListeningPost_Space" or "TouristBeacon_Space" or "TouristBeacon_Planet")
            ||row.ContainsKey("agreementKeys")||Text(row["policyId"]) is not {Length:>0 and <=160})
            throw new InvalidDataException("Invalid reviewed POI display policy.");
    }
    private static bool Hash(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit);
    private static bool Domain(string key,string gameplay)=>gameplay is "TouristBeacon_Space" or "TouristBeacon_Planet"
        ?Regex.IsMatch(key,@"\Atourist_[0-9]+_name\z",RegexOptions.CultureInvariant)
        :gameplay=="ListeningPost_Space"&&key=="tg_sol_memorialbeacon_001_title";
    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
    private static string? Title(JsonNode? node)=>Text(node) is {Length:>0 and <=4096} value&&!value.Contains('$')?value:null;

    /// <summary>The ru/en titles of the tourist beacon <paramref name="site"/> of <paramref name="system"/> when an admitted label binds it with
    /// TouristBeacon gameplay and exactly <paramref name="source"/> as its captured name; else null. Mission texts (NativeMissionDisplay).</summary>
    internal (string Ru,string En)? TouristTitle(ulong system,ulong site,string source)=>
        labels.TryGetValue((system,site),out var label)&&label.Gameplay is "TouristBeacon_Space" or "TouristBeacon_Planet"&&label.Source==source?(label.Ru,label.En):null;

    internal string Apply(string json,ulong system,string? language,SpaceSiteSystem? captured,bool pinned=false)
    {
        if(labels.Count==0||!pinned&&(captured is null||captured.Address!=system))return json;
        var ru=language?.Split('-','_')[0].Equals("ru",StringComparison.OrdinalIgnoreCase)==true;
        // Query language is witnessed in original starsystem requests. Missing/unsupported defaults to English locally.
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer
            ||outer["unownedSettlements"] is not JsonObject sites)return json;
        var changed=false;
        foreach(var (_,node) in sites)
        {
            if(node is not JsonObject site||SpaceSites.Id(site["bodysiteId"]) is not {} id||!labels.TryGetValue((system,id),out var label)
                ||Text(site["gameplay"])!=label.Gameplay||Text(site["name"])!=label.Source)continue;
            // A sidecar cannot turn an unrelated/user-origin row into a captured row solely through a shared name.
            // A hash-verified pinned document is already an admitted captured source; its exact served row still must match above.
            if(!pinned&&!captured!.Sites.Any(original=>SpaceSites.Id(original["bodysiteId"])==id&&Text(original["gameplay"])==label.Gameplay
                &&Text(original["name"])==label.Source))continue;
            var value=ru?label.Ru:label.En;
            if(value==label.Source)continue;
            site["name"]=value;changed=true;
        }
        return changed?root.ToJsonString():json;
    }
}
