using System.Globalization;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>
/// The systemKey a system is served with now, as discoveries lines are read and tagged (development).
/// </summary>
/// <param name="Generation">The tag a line learned now carries: "fallback" (no table key), "official" (captured key) or "pack:&lt;hash&gt;"
/// (client-pack key, <see cref="NativeSystemKeys.Generation(ulong,ulong,string?)"/>).</param>
/// <param name="KeyHash">The served table key's short hash (<see cref="NativeSystemKeys.KeyHash"/>); null without a key.</param>
public readonly record struct SystemKeyState(string Generation,string? KeyHash)
{
    public static readonly SystemKeyState Fallback=new(GalaxyOverlay.FallbackGeneration,null);
    public static readonly SystemKeyState Official=new(GalaxyOverlay.OfficialGeneration,null);
}

/// <summary>
/// Append-only overlay lines of the galaxy store (GALAXY-STORE.md section 4): edo-body-overlay/1 (BodyID, upsert/delete), edo-station-overlay/1
/// (MarketID, upsert/delete) and the LOCAL edo-system-overlay/1 (StarSystem, StarPos). Lines are not kept: each one is folded at read time into
/// one collapsed patch per record, rank (player, official) and layer (pack overlay, workspace discoveries), so a lookup never replays a file and
/// memory grows with the number of distinct records, not lines. Folding is the merge rule of BODY-PACK.md: within a slot an upsert overwrites
/// non-null fields and a delete drops what came before it. Merge order: rank, then layer (pack lines precede workspace lines, whichever file was
/// read first), so the result equals replaying every line by (rank, file order). A torn or malformed line is skipped and counted; a file beyond
/// <see cref="MaximumFile"/> is read up to the cap. Not thread-safe: <see cref="GalaxyStore"/> holds its gate around every call.
/// </summary>
internal sealed class GalaxyOverlay
{
    internal const string BodyFormat="edo-body-overlay/1",StationFormat="edo-station-overlay/1",SystemFormat="edo-system-overlay/1",ClientTreeFormat="edo-client-tree/1";
    internal const long MaximumFile=64L<<20;
    internal const int MaximumLine=256*1024;
    /// <summary>One folded slot: a delete seen (drops everything below it) and the patch folded from the upserts after it.</summary>
    internal sealed class Slot<T> where T:class{internal bool Deleted;internal T? Patch;}
    /// <summary>Systems whose player station rows under a host colonisation id were ignored on load (<see cref="NativeColonies.IsColonyMarket"/>): a
    /// document a client cached while those rows were served must be refetched (NativeStarsystemCatalog.ColonyChange).</summary>
    internal readonly HashSet<ulong> ColonyGhosts=[];
    /// <summary>Slot index: (official ? 2 : 0) + (workspace ? 1 : 0); merge order is the index order.</summary>
    internal static int Index(int rank,bool workspace)=>(rank>=GalaxyRank.Official?2:0)+(workspace?1:0);
    internal static int RankOf(int index)=>index>=2?GalaxyRank.Official:GalaxyRank.Player;
    internal readonly Dictionary<ulong,Dictionary<uint,Slot<GalaxyBody>?[]>> Bodies=new();
    internal readonly Dictionary<ulong,Dictionary<ulong,Slot<GalaxyStation>?[]>> Stations=new();
    /// <summary>Name and coordinates per system from edo-system-overlay/1 lines (last line wins per field).</summary>
    internal readonly Dictionary<ulong,(string? Name,(double X,double Y,double Z)? Coords)> Systems=new();
    /// <summary>StarSystem names carried by body/station overlay lines (last wins).</summary>
    internal readonly Dictionary<ulong,string> Names=new();
    internal int SkippedLines{get;private set;}
    /// <summary>
    /// The client tree (GALAXY-STORE.md section 11): workspace journal body lines are the client's own bodies (slot 1). Each system has a re-learn
    /// epoch (line member "epoch", absent = 0; edo-client-tree/1 "reset" lines): a line of a newer epoch drops slot 1 and the facts of the system,
    /// a line of an older epoch is ignored, so the result does not depend on which discoveries file is read first.
    /// </summary>
    internal readonly Dictionary<ulong,int> Epochs=new();
    /// <summary>Client-tree facts per system (current epoch): NumBodies, FSS counts, named location bodies, stations, newest line.</summary>
    internal readonly Dictionary<ulong,ClientTreeFacts> Facts=new();
    /// <summary>Bumped on every change of a system's client layer (cache key of the body mapping).</summary>
    internal readonly Dictionary<ulong,long> ClientVersions=new();
    /// <summary>Line member "kg": the systemKey generation a workspace line was learned under (development, GAL-25).</summary>
    internal const string KeyGenerationMember="kg",OfficialGeneration="official",FallbackGeneration="fallback";
    /// <summary>
    /// The key a system is served with now (<see cref="GalaxyStore.KeyStates"/>, the raw table; null: no system is keyed). A line learned under
    /// another key was learned on a different body tree (the key seeds the client's generation) and is ignored: "fallback" in a keyed system,
    /// "official" unless the system is served with its captured key now, "pack:&lt;hash&gt;" unless the served key (any source) has that hash
    /// (the key changed, was replaced or dropped), "key:&lt;hash&gt;" (a key the table did not hold) and any other tag always. Untagged (legacy,
    /// before GAL-25) lines are accepted.
    /// </summary>
    internal Func<ulong,SystemKeyState>? KeyStates{get;set;}
    /// <summary>Lines ignored by <see cref="KeyStates"/> per system (fallback-, official-, other-tagged), reported once per system per run.</summary>
    internal readonly Dictionary<ulong,(int Fallback,int Official,int Other)> KeySkipped=new();
    private readonly HashSet<ulong> keySkipsReported=new();

    /// <summary>The current epoch's client bodies of a system (slot 1 patches).</summary>
    internal IReadOnlyList<GalaxyBody> ClientBodies(ulong system)
        =>Bodies.GetValueOrDefault(system) is {} records?records.Values.Select(slots=>slots[1]?.Patch).OfType<GalaxyBody>().OrderBy(b=>b.BodyId).ToArray():[];
    internal ClientTreeFacts FactsOf(ulong system)=>Facts.GetValueOrDefault(system)??new ClientTreeFacts{Epoch=Epochs.GetValueOrDefault(system)};

    /// <summary>Reads one overlay file (absent = nothing) into the pack (<paramref name="workspace"/> false) or workspace layer.</summary>
    internal void Read(string path,bool workspace)
    {
        if(!File.Exists(path))return;
        long consumed=0;
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var reader=new StreamReader(stream,Encoding.UTF8);
        while(reader.ReadLine() is {} line)
        {
            consumed+=line.Length+1;
            if(consumed>MaximumFile)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.overlay.capped","Galaxy overlay exceeds its cap; later lines are ignored.",
                    new Dictionary<string,string?>{["path"]=Path.GetFileName(path)});
                break;
            }
            if(!Apply(line,workspace))SkippedLines++;
        }
    }

    /// <summary>Folds one line already written to a workspace file. False for a malformed or foreign line.</summary>
    internal bool ApplyAppended(string line)=>Apply(line,workspace:true);

    /// <summary>True when an official line names this body (a player line then cannot change it).</summary>
    internal bool Official(ulong system,uint body)=>Bodies.GetValueOrDefault(system)?.GetValueOrDefault(body) is {} slots&&(slots[2] is not null||slots[3] is not null);

    private bool Apply(string line,bool workspace)
    {
        if(line.Length is 0 or >MaximumLine)return false;
        try
        {
            using var document=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
            var e=document.RootElement;
            if(e.ValueKind!=JsonValueKind.Object||GalaxyJson.Address(e,"SystemAddress") is not {} system)return false;
            var format=GalaxyJson.Text(e,"format");var source=GalaxyJson.Text(e,"source")??"overlay";var stamp=GalaxyJson.Text(e,"timestamp")??"";
            var delete=GalaxyJson.Text(e,"op")=="delete";var rank=GalaxyRank.Of(source);
            if(GalaxyJson.Text(e,KeyGenerationMember) is {} generation&&OtherGeneration(system,generation))return true;
            if(GalaxyJson.Text(e,"StarSystem") is {Length:>0} carried&&format is BodyFormat or StationFormat)Names[system]=carried;
            switch(format)
            {
                case BodyFormat:
                {
                    if(!e.TryGetProperty("BodyID",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt32(out var body)||body>GalaxyJson.MaximumBodyId)return false;
                    var record=(e.TryGetProperty("body",out var b)&&b.ValueKind==JsonValueKind.Object?GalaxyBody.Read(b,body,source,stamp):new GalaxyBody(body))
                        with{Source=source,Updated=stamp};
                    if(workspace&&rank<GalaxyRank.Official&&!Current(system,EpochOf(e),stamp))return true;
                    var slot=SlotOf(Bodies,system,body,Index(rank,workspace));
                    if(delete){slot.Deleted=true;slot.Patch=null;}
                    else slot.Patch=slot.Patch is null?record:slot.Patch.Patch(record);
                    return true;
                }
                case StationFormat:
                {
                    if(!e.TryGetProperty("MarketID",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt64(out var market)||market==0)return false;
                    // A player line under a colonisation id of this host (an older build learned the hub from a journal Docked) is ignored on load: the
                    // ledger serves hubs, sites and ports, and such a ghost row outlived its hub (NativeColonies.IsColonyMarket). Consumed, not malformed.
                    if(rank<GalaxyRank.Official&&NativeColonies.IsColonyMarket(market)){ColonyGhosts.Add(system);return true;}
                    var record=(e.TryGetProperty("station",out var s)&&s.ValueKind==JsonValueKind.Object?GalaxyStation.Read(s,market,source,stamp):new GalaxyStation(market))
                        with{Source=source,Updated=stamp};
                    // A player's ApproachSettlement in the workspace names a client-frame body index (of the epoch it was written in).
                    if(workspace&&rank<GalaxyRank.Official&&record.BodyId is not null)record=record with{ClientEpoch=EpochOf(e)};
                    var slot=SlotOf(Stations,system,market,Index(rank,workspace));
                    if(delete){slot.Deleted=true;slot.Patch=null;}
                    else slot.Patch=slot.Patch is null?record:slot.Patch.Patch(record,rank);
                    return true;
                }
                case SystemFormat:
                {
                    var known=Systems.GetValueOrDefault(system);
                    var name=GalaxyJson.Text(e,"StarSystem") is {Length:>0} n?n:known.Name;
                    Systems[system]=(name,Coords(e)??known.Coords);
                    return true;
                }
                case ClientTreeFormat:
                {
                    if(!workspace)return false;
                    var epoch=EpochOf(e);
                    switch(GalaxyJson.Text(e,"op"))
                    {
                        case "reset":
                            if(epoch>Epochs.GetValueOrDefault(system))Current(system,epoch,stamp);
                            return true;
                        case "facts":
                        {
                            if(!Current(system,epoch,stamp))return true;
                            var facts=FactsOf(system);
                            Facts[system]=facts with
                            {
                                NumBodies=Count(e,"NumBodies")??facts.NumBodies,FssBodyCount=Count(e,"BodyCount")??facts.FssBodyCount,
                                AllFound=facts.AllFound||GalaxyJson.Flag(e,"AllBodiesFound")==true,
                            };
                            return true;
                        }
                        case "body":
                        {
                            if(!e.TryGetProperty("BodyID",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt32(out var body)||body>GalaxyJson.MaximumBodyId)return false;
                            var name=GalaxyJson.Text(e,"BodyName")??"";var type=GalaxyJson.Text(e,"BodyType")??"";
                            if(!Current(system,epoch,stamp))return true;
                            var facts=FactsOf(system);
                            if(type=="Station")Facts[system]=facts with{Stations=new Dictionary<uint,string>(facts.Stations){[body]=name}};
                            else Facts[system]=facts with{Named=new Dictionary<uint,ClientBodyName>(facts.Named){[body]=new(name,type)}};
                            return true;
                        }
                        default:return false;
                    }
                }
                default:return false;
            }
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return false;}
    }

    /// <summary>The served key state of a system (<see cref="KeyStates"/>; none: the fallback pair).</summary>
    private SystemKeyState StateOf(ulong system)=>KeyStates?.Invoke(system)??SystemKeyState.Fallback;

    /// <summary>True when a line was learned under another key than the system is served with now (<see cref="KeyStates"/>); counted for
    /// <see cref="ReportKeySkips"/>.</summary>
    private bool OtherGeneration(ulong system,string generation)
    {
        var state=StateOf(system);
        bool same;
        if(generation==FallbackGeneration)same=state.Generation==FallbackGeneration;
        else if(generation==OfficialGeneration)same=state.Generation==OfficialGeneration;
        else if(generation.StartsWith(NativeSystemKeys.PackGenerationPrefix,StringComparison.Ordinal))
            same=state.KeyHash is {} hash&&generation.AsSpan(NativeSystemKeys.PackGenerationPrefix.Length).SequenceEqual(hash);
        else same=false;   // "key:<hash>" (a key the table did not hold) or an unknown tag: never evidence
        if(same)return false;
        var counts=KeySkipped.GetValueOrDefault(system);
        KeySkipped[system]=generation==FallbackGeneration?(counts.Fallback+1,counts.Official,counts.Other)
            :generation==OfficialGeneration?(counts.Fallback,counts.Official+1,counts.Other):(counts.Fallback,counts.Official,counts.Other+1);
        return true;
    }

    /// <summary>Logs galaxy.overlay.key-generation-skipped once per system per run (counts so far) for systems not reported yet.</summary>
    internal void ReportKeySkips()
    {
        foreach(var (system,(fallback,official,other)) in KeySkipped)
        {
            if(!keySkipsReported.Add(system))continue;
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.overlay.key-generation-skipped",
                "Discoveries lines learned under another systemKey generation than the system is served with are ignored (another body tree).",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),
                    ["keyed"]=(StateOf(system).Generation!=FallbackGeneration).ToString(),["served"]=StateOf(system).Generation,
                    ["fallbackLines"]=fallback.ToString(CultureInfo.InvariantCulture),["officialLines"]=official.ToString(CultureInfo.InvariantCulture),
                    ["otherLines"]=other.ToString(CultureInfo.InvariantCulture),["label"]="POLICY"});
        }
    }

    /// <summary>Adds the "kg" member to one overlay line built by <see cref="GalaxyJson.Write"/> (a single-line object); null leaves it untagged.</summary>
    internal static string Tag(string line,string? generation)
        =>generation is null||line.Length<2||line[^1]!='}'?line:line[..^1]+(line.Length>2?",":"")+"\""+KeyGenerationMember+"\":\""+generation+"\"}";

    internal static int EpochOf(JsonElement e)=>e.TryGetProperty("epoch",out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n is >=0 and <=1_000_000?n:0;
    private static int? Count(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n is >=0 and <=4096?n:null;

    /// <summary>
    /// Client-layer epoch gate of one workspace line: false for a line of an older epoch (ignored); a newer epoch drops the system's slot-1 bodies
    /// and facts first. Records the line's timestamp as the newest client line and bumps the system's client version.
    /// </summary>
    private bool Current(ulong system,int epoch,string stamp)
    {
        var current=Epochs.GetValueOrDefault(system);
        if(epoch<current)return false;
        if(epoch>current)
        {
            Epochs[system]=epoch;
            if(Bodies.TryGetValue(system,out var records))foreach(var slots in records.Values)slots[1]=null;
            Facts[system]=new ClientTreeFacts{Epoch=epoch};
        }
        var facts=FactsOf(system);
        var at=DateTimeOffset.TryParse(stamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var parsed)?parsed.ToUnixTimeSeconds():0;
        // The epoch starts at its oldest line (the reset and the record that triggered it carry the same timestamp; files may be read in any order).
        var start=epoch==0?0:at>0&&(facts.EpochStart==0||at<facts.EpochStart)?at:facts.EpochStart;
        Facts[system]=facts with{Epoch=epoch,Stamp=Math.Max(facts.Stamp,at),EpochStart=start};
        ClientVersions[system]=ClientVersions.GetValueOrDefault(system)+1;
        return true;
    }

    private static Slot<T> SlotOf<TKey,T>(Dictionary<ulong,Dictionary<TKey,Slot<T>?[]>> map,ulong system,TKey key,int index) where TKey:notnull where T:class
    {
        if(!map.TryGetValue(system,out var records))map[system]=records=new();
        if(!records.TryGetValue(key,out var slots))records[key]=slots=new Slot<T>?[4];
        return slots[index]??=new Slot<T>();
    }

    internal static (double X,double Y,double Z)? Coords(JsonElement e)
    {
        if(!e.TryGetProperty("StarPos",out var p)||p.ValueKind!=JsonValueKind.Array||p.GetArrayLength()!=3)return null;
        var values=p.EnumerateArray().Select(v=>v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out var d)&&double.IsFinite(d)&&Math.Abs(d)<=1e6?d:double.NaN).ToArray();
        return values.All(double.IsFinite)?(values[0],values[1],values[2]):null;
    }

    /// <summary>
    /// Appends <paramref name="lines"/> to <paramref name="path"/> with one write and a durable flush (FileShare.ReadWrite so a co-op friend's
    /// process may hold it open). A file whose last byte is not a newline (a torn line after a crash mid-append) gets one first, so the batch
    /// never glues onto the fragment (which stays a skipped line). False when the cap would be exceeded or the write failed (reported); the
    /// caller then folds nothing into memory.
    /// </summary>
    internal static bool Append(string path,IReadOnlyList<string> lines,long cap=MaximumFile)
    {
        if(lines.Count==0)return true;
        var bytes=Encoding.UTF8.GetBytes(string.Concat(lines.Select(line=>line+"\n")));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite);
            var torn=false;
            if(stream.Length>0){stream.Seek(-1,SeekOrigin.End);torn=stream.ReadByte()!='\n';}
            if(stream.Length+bytes.Length+(torn?1:0)>cap)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.discoveries.full","Galaxy discoveries file reached its cap; new discoveries are not recorded.",
                    new Dictionary<string,string?>{["path"]=Path.GetFileName(path)});
                return false;
            }
            stream.Seek(0,SeekOrigin.End);
            if(torn)stream.WriteByte((byte)'\n');
            stream.Write(bytes);stream.Flush(flushToDisk:true);
            return true;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.discoveries.write","Galaxy discoveries could not be appended; the journal upload is unaffected.",exception:error);
            return false;
        }
    }
}
