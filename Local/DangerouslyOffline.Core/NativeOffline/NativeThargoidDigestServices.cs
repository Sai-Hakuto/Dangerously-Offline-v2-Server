using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// GET /2.0/elite/starsystem/thargoiddailydigest (stable host): the galaxy map's Thargoid war overlay (Titan systems), served from the
/// optional economy-pack file <see cref="FileName"/> (see DAILY-DIGEST.md; extract_thargoid_digest.py writes it from a capture).
/// EVIDENCE (captures 2026-10-25..31, 2 distinct 200 bodies, 1827 B each, about 140 replies 304):
/// - body {"systems":{"&lt;systemAddress&gt;":{health_hearts, est_state_change_time, active_spires, stronghold_controlled_systems,
///   stronghold_attacked_systems, progress, complete, titan_system, tick_time}},"lastModified":&lt;unix&gt;}: 8 Titan systems, all
///   complete (destroyed); lastModified equals the Last-Modified header (the generation, Thu 22 Oct 07:24:20 / Thu 29 Oct 07:38:50);
/// - the weekly bodies differ only in tick_time and lastModified; tick_time is the NEXT weekly tick (Thu 07:00 UTC, strictly after the
///   request): Thu 29 Oct 07:00 in the first, Thu 5 Nov 07:00 in the second; est_state_change_time is the historical (2024) state
///   change and stays byte-identical across both weeks;
/// - query language, fTime, machineId, machineToken, authToken; the client revalidates with If-Modified-Since = the previous
///   Last-Modified and receives 304 when equal (no etag, cache-control or expires).
/// Served answer:
/// - no pack, no file, or an unusable file → {"systems":{}} (the previous fixed answer), without Last-Modified;
/// - else the file's systems map in file order, unknown members verbatim, rolled forward at serve time: a row's tick_time becomes the
///   first tick of its own weekly phase strictly after now (EVIDENCE above); est_state_change_time moves by the same whole weeks only
///   when it lies after the row's source generation (tick_time − 1 week), i.e. a live estimate. POLICY: a past state change (every
///   captured row) is kept, since the official body keeps it. lastModified (body member and header) = the file's lastModified moved by
///   the whole weeks of the latest tick_time (keeping the official generation offset), else that rolled tick − 1 week; absent when no
///   row has a tick_time and the file has no lastModified. The path is not forwarded by <see cref="NativeConditionalRequest"/>, so
///   every read is a 200 (valid for the client; the official 304 only saves the body).
/// The file is re-read when its size or write time changes (it can be deployed without a restart; a UTF-8 BOM is accepted). Invalid
/// content is refused until the file changes; a transient read failure (e.g. a sharing violation while the file is being copied) is
/// retried after <see cref="RetrySeconds"/>. Either way the last good digest keeps being served; only a missing pack or file clears it.
/// Dispatch is serialized by OfflineGameData.
/// </summary>
internal sealed class NativeThargoidDigestServices(Func<string?> packRoot,Func<long> clock)
{
    internal const string Operation="/2.0/elite/starsystem/thargoiddailydigest";
    internal const string FileName="thargoid-digest.json";
    internal const long Week=7*24*3600;
    internal const long RetrySeconds=30;
    internal const int MaximumBytes=4*1024*1024,MaximumSystems=100_000;
    private const string Empty="{\"systems\":{}}";
    private (string Path,long Length,DateTime Written)? source;
    private (JsonObject Systems,long? LastModified)? digest;
    /// <summary>True when <see cref="digest"/> was loaded from the current <see cref="source"/> (else it is the last good one, or null).</summary>
    private bool current;
    private bool refused;private long nextAttempt=long.MinValue;private string? reported;
    internal int FileLoads{get;private set;}
    /// <summary>EDO_TW_WORLD (null: off, the reply is unchanged): the rows of the listed systems, in addition to the pack file's (a listed system's row replaces its file row).</summary>
    internal Func<long,IReadOnlyList<(ulong Address,JsonObject Row)>>? War{get;init;}
    /// <summary>EDO_TW_ESCALATION (null: off): the latest front change (Unix seconds, 0: none). The reply's lastModified is at least this, so a client holding
    /// an older digest re-reads it after a front changed stage (docs/TW-WAR-BOARDS-SPEC.md section 15.6; that the client compares it: INFERRED).</summary>
    internal Func<long>? WarModified{get;init;}

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=Operation)return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(Digest() is not {} loaded)
        {
            var only=new JsonObject();
            var added=War is null?0:Merge(only);
            // A front's change (also the end of the last one) keeps lastModified moving, so a client holding a copy with a front re-reads it.
            if(WarModified?.Invoke() is {} changed and >0)return new(200,new JsonObject{["systems"]=only,["lastModified"]=changed}.ToJsonString(),changed);
            if(added==0)return new(200,Empty);
            return new(200,new JsonObject{["systems"]=only}.ToJsonString());
        }
        var (systems,generation)=loaded;
        var now=clock();long? latest=null,latestShift=null;
        var rolled=(JsonObject)systems.DeepClone();
        foreach(var (_,node) in rolled)
        {
            var row=(JsonObject)node!;
            if(Integer(row,"tick_time") is not {} tick||tick<=0)continue;
            var shift=Shift(tick,now);
            row["tick_time"]=tick+shift;
            if(Integer(row,"est_state_change_time") is {} change&&change>tick-Week)row["est_state_change_time"]=change+shift;
            if(latest is null||tick>latest){latest=tick;latestShift=shift;}
        }
        var lastModified=generation is {} captured?captured+(latestShift??0):latest+latestShift-Week;
        if(WarModified?.Invoke() is {} front and >0&&front>(lastModified??0))lastModified=front;
        Merge(rolled);
        var answer=new JsonObject{["systems"]=rolled};
        if(lastModified is {} value)answer["lastModified"]=value;
        return new(200,answer.ToJsonString(),lastModified);
    }

    /// <summary>Adds the war rows (a listed system's row replaces a file row); returns how many it added.</summary>
    private int Merge(JsonObject systems)
    {
        if(War is null)return 0;
        var rows=War(clock());
        foreach(var (address,row) in rows)systems[address.ToString(CultureInfo.InvariantCulture)]=row;
        return rows.Count;
    }

    /// <summary>Whole weeks that move <paramref name="tick"/> to the first tick of its phase strictly after <paramref name="now"/>.</summary>
    internal static long Shift(long tick,long now)=>checked((FloorDivide(now-tick,Week)+1)*Week);

    private static long FloorDivide(long value,long divisor)=>value/divisor-(value%divisor<0?1:0);
    private static long? Integer(JsonObject row,string name)=>row[name] is JsonValue value&&value.TryGetValue(out long number)?number:null;

    private (JsonObject Systems,long? LastModified)? Digest()
    {
        if(packRoot() is not {Length:>0} root){Forget();return null;}
        var file=Path.Combine(root,FileName);
        FileInfo info;
        try{info=new FileInfo(file);info.Refresh();}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {Report("Thargoid digest file could not be inspected; the last good digest (if any) stays served.",error);return digest;}
        if(!info.Exists){Forget();return null;}
        var key=(file,info.Length,info.LastWriteTimeUtc);
        if(source!=key){source=key;current=false;refused=false;nextAttempt=long.MinValue;}
        if(current||refused||clock()<nextAttempt)return digest;
        FileLoads++;
        try
        {
            digest=Load(file);current=true;
            OfflineDiagnostics.Current?.Write("info","data.authority","thargoid.digest.loaded","Thargoid digest loaded from the economy pack.",
                new Dictionary<string,string?>{["systems"]=digest.Value.Systems.Count.ToString(CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {nextAttempt=clock()+RetrySeconds;Report("Thargoid digest file could not be read; retried after a backoff (the last good digest stays served).",error);}
        catch(Exception error)when(error is InvalidDataException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {refused=true;Report("Thargoid digest file is invalid until it changes; the last good digest (if any) stays served.",error,"error");}
        return digest;
    }

    private void Forget(){source=null;digest=null;current=false;refused=false;nextAttempt=long.MinValue;}

    /// <summary>
    /// Reads and validates the pack file: an object whose "systems" member maps canonical decimal nonzero UInt64 system addresses to row
    /// objects whose tick_time / est_state_change_time, when present, are integers, plus an optional positive integer "lastModified"
    /// (the source generation). Other top-level members are ignored (not served).
    /// </summary>
    internal static (JsonObject Systems,long? LastModified) Load(string file)
    {
        byte[] bytes;
        using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(stream.Length>MaximumBytes)throw new InvalidDataException("The Thargoid digest file exceeds its size bound.");
            bytes=new byte[stream.Length];stream.ReadExactly(bytes);
        }
        ReadOnlySpan<byte> json=bytes;
        if(json.StartsWith("\uFEFF"u8))json=json[3..];   // a UTF-8 BOM (e.g. a file saved by a Windows editor)
        if(JsonNode.Parse(json,documentOptions:new JsonDocumentOptions{MaxDepth=16}) is not JsonObject document
           ||document["systems"] is not JsonObject map)throw new InvalidDataException("The Thargoid digest file must be an object with a systems object.");
        long? generation=null;
        if(document.ContainsKey("lastModified"))
            generation=Integer(document,"lastModified") is {} value and >0?value:throw new InvalidDataException("Thargoid digest lastModified must be a positive integer.");
        if(map.Count>MaximumSystems)throw new InvalidDataException("The Thargoid digest lists too many systems.");
        var parsed=new JsonObject();
        foreach(var (name,node) in map)
        {
            if(!ulong.TryParse(name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0
               ||address.ToString(CultureInfo.InvariantCulture)!=name)throw new InvalidDataException("Invalid Thargoid digest system address.");
            if(node is not JsonObject row)throw new InvalidDataException("A Thargoid digest system row must be an object.");
            foreach(var field in new[]{"tick_time","est_state_change_time"})
                if(row.ContainsKey(field)&&Integer(row,field) is null)throw new InvalidDataException("Thargoid digest "+field+" must be an integer.");
            parsed[name]=row.DeepClone();
        }
        return (parsed,generation);
    }

    private void Report(string message,Exception? error,string level="warning")
    {
        if(reported==message+error?.Message)return;
        reported=message+error?.Message;
        OfflineDiagnostics.Current?.Write(level,"data.authority","thargoid.digest.unavailable",message,exception:error);
    }
}
