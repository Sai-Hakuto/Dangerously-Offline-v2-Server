using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Learned settlement anchors (F2, owner decision 2026-11-28; testing_tools/living-world/backend/GROUND-CONFLICT-ZONES.md "Settlement height").
/// <para>EVIDENCE (TEST 2026-11-28, a settlement in a keyed system): the client puts a settlement base on its own terrain. Its RPC136 scenario
/// request pose (Generate_Encounters / Warzone_Settlement: pose anchor = the body address, X/Y/Z = the base origin in the body frame; B = the
/// served bodysiteId) stood 1,873.4 m above the served arrival on the body sphere and 1.5 m from the official arrival; officially the request
/// pose equals the served arrival within 1.7 m (Barnard's Star). The Frontline dropship and the Apex taxi fly to the booking <c>ua</c>, which is
/// the served arrival, so a settlement served at the nominal radius can put that target inside the ground.</para>
/// <para>This store keeps, per (system, bodysiteId), the last base origin a client reported, shared by every commander (the terrain is the
/// same for all) and persisted in <see cref="FileName"/> (galaxy discoveries directory, format <see cref="Format"/>), bounded to
/// <see cref="MaximumAnchors"/> (the oldest learned go first). The served document uses it for a placed settlement without a captured official
/// arrival (<see cref="Economy.StarsystemContent.Apply"/>; an official arrival always wins). Thread-safe; written with a temporary file and an
/// atomic replace; a write failure is logged and the memory state serves.</para>
/// </summary>
public sealed class NativeSettlementAnchors
{
    public const string FileName="settlement-anchors.json",Format="edo-settlement-anchors/1";
    public const int MaximumAnchors=4096;
    public const long MaximumBytes=8L<<20;
    /// <summary>A report that moves a known anchor by less than this (metres) changes nothing (no write, no document rebuild).</summary>
    public const double Tolerance=1.0;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>One learned base origin: the body (client index), the position in the body frame (metres) and when it was learned (Unix seconds).</summary>
    internal readonly record struct Anchor(uint Body,double X,double Y,double Z,long Learned);

    /// <summary>The process's store (production: the host attaches its workspace directory, <see cref="Attach"/>); tests construct their own.</summary>
    internal static readonly NativeSettlementAnchors Shared=new(null);

    private readonly object gate=new();
    private string? path;
    private Dictionary<(ulong,ulong),Anchor>? anchors;
    private readonly Dictionary<ulong,long> versions=[];

    /// <param name="directory">The galaxy discoveries directory; null keeps the anchors in memory only.</param>
    internal NativeSettlementAnchors(string? directory){path=directory is null?null:Path.Combine(directory,FileName);}

    /// <summary>The server host's start (OnlineGameHost): the shared store persists in {workspace}/galaxy-discoveries. Without it (tests, the local
    /// runtime) the shared store keeps its anchors in memory only.</summary>
    public static void AttachWorkspace(string workspace)=>Shared.Attach(Path.Combine(Path.GetFullPath(workspace),Galaxy.GalaxyStore.DiscoveriesDirectory));

    /// <summary>Points the store at <paramref name="directory"/> (the workspace's galaxy discoveries directory) and drops the memory state, so the
    /// next use reads that directory's file. Called once by the host at startup.</summary>
    internal void Attach(string? directory)
    {
        lock(gate){path=directory is null?null:Path.Combine(directory,FileName);anchors=null;versions.Clear();}
    }

    /// <summary>Changes of <paramref name="system"/>'s anchors since the start (0: none); the starsystem catalog rebuilds a document when it moves.</summary>
    internal long Version(ulong system){lock(gate){Load();return versions.GetValueOrDefault(system&SystemMask);}}

    /// <summary>The learned anchor of a served bodysiteId, or null.</summary>
    internal Anchor? Find(ulong system,ulong site)
    {
        lock(gate){return Load().TryGetValue((system&SystemMask,site),out var anchor)?anchor:null;}
    }

    /// <summary>
    /// Records a client's report of a settlement base origin. <paramref name="bodyAddress"/> is the request pose anchor (body index &lt;&lt; 55 | system).
    /// Returns whether the store changed: false for a site id 0, a system-level anchor (body 0), a non-finite or implausible position (|pos| under
    /// 1 km or over 1e9 m), or a report within <see cref="Tolerance"/> of the known anchor.
    /// </summary>
    internal bool Learn(ulong bodyAddress,ulong site,double x,double y,double z,long nowUnix)
    {
        var system=bodyAddress&SystemMask;var body=(uint)(bodyAddress>>55);
        if(site==0||system==0||body==0||!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(z))return false;
        var radius=Math.Sqrt(x*x+y*y+z*z);
        if(radius<1_000||radius>1e9)return false;
        lock(gate)
        {
            var all=Load();
            if(all.TryGetValue((system,site),out var known)&&known.Body==body
                &&Math.Sqrt((known.X-x)*(known.X-x)+(known.Y-y)*(known.Y-y)+(known.Z-z)*(known.Z-z))<Tolerance)return false;
            all[(system,site)]=new(body,x,y,z,nowUnix);
            if(all.Count>MaximumAnchors)
                foreach(var old in all.OrderBy(e=>e.Value.Learned).ThenBy(e=>e.Key.Item1).ThenBy(e=>e.Key.Item2).Take(all.Count-MaximumAnchors).ToArray())
                {all.Remove(old.Key);versions[old.Key.Item1]=versions.GetValueOrDefault(old.Key.Item1)+1;}
            versions[system]=versions.GetValueOrDefault(system)+1;
            Save();
        }
        OfflineDiagnostics.Current?.Write("info","data.authority","settlement.anchor.learned",
            "A client reported a settlement base origin; documents serve it for that site (no captured official arrival).",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["site"]=site.ToString(CultureInfo.InvariantCulture),
                ["body"]=body.ToString(CultureInfo.InvariantCulture),["radius"]=radius.ToString("F1",CultureInfo.InvariantCulture)});
        return true;
    }

    internal int Count{get{lock(gate){return Load().Count;}}}

    // ---------------------------------------------------------------- file (callers hold the gate)

    private Dictionary<(ulong,ulong),Anchor> Load()
    {
        if(anchors is not null)return anchors;
        if(path is null||!File.Exists(path))return anchors=[];
        byte[] bytes;
        try
        {
            if(new FileInfo(path).Length>MaximumBytes)throw new InvalidDataException("The settlement anchor file exceeds its bound.");
            bytes=File.ReadAllBytes(path);
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            // Transient (a scanner holding the file): an empty state for this call only, never cached and never written over the file.
            OfflineDiagnostics.Current?.Write("warning","data.authority","settlement.anchor.unreadable","The settlement anchor file could not be read; it is read again at the next use.",exception:error);
            return [];
        }
        catch(InvalidDataException error){return SetAside(error);}
        try{anchors=Parse(bytes);}
        catch(Exception error)when(error is InvalidDataException or JsonException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {return SetAside(error);}
        return anchors;
    }

    private Dictionary<(ulong,ulong),Anchor> SetAside(Exception error)
    {
        anchors=[];
        try{File.Move(path!,path+".invalid",true);}catch(Exception moveError)when(moveError is IOException or UnauthorizedAccessException){}
        OfflineDiagnostics.Current?.Write("warning","data.authority","settlement.anchor.invalid","The settlement anchor file is invalid; it was set aside and the store starts empty.",exception:error);
        return anchors;
    }

    internal static Dictionary<(ulong,ulong),Anchor> Parse(byte[] bytes)
    {
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format
            ||!root.TryGetProperty("anchors",out var list)||list.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("The settlement anchor file has another format.");
        var result=new Dictionary<(ulong,ulong),Anchor>();
        foreach(var e in list.EnumerateArray())
        {
            if(result.Count>=MaximumAnchors)throw new InvalidDataException("The settlement anchor file lists too many anchors.");
            var system=e.GetProperty("system").GetUInt64();var site=e.GetProperty("site").GetUInt64();var body=e.GetProperty("body").GetUInt32();
            double x=e.GetProperty("x").GetDouble(),y=e.GetProperty("y").GetDouble(),z=e.GetProperty("z").GetDouble();
            if(system==0||system>SystemMask||site==0||body==0||body>511||!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(z))
                throw new InvalidDataException("The settlement anchor file has an invalid entry.");
            result[(system,site)]=new(body,x,y,z,e.GetProperty("learned").GetInt64());
        }
        return result;
    }

    private void Save()
    {
        if(path is null||anchors is null)return;
        var temporary=path+".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var stream=File.Create(temporary))
            using(var writer=new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();writer.WriteString("format",Format);writer.WriteStartArray("anchors");
                foreach(var ((system,site),a) in anchors.OrderBy(e=>e.Key.Item1).ThenBy(e=>e.Key.Item2).Select(e=>(e.Key,e.Value)))
                {
                    writer.WriteStartObject();writer.WriteNumber("system",system);writer.WriteNumber("site",site);writer.WriteNumber("body",a.Body);
                    writer.WriteNumber("x",a.X);writer.WriteNumber("y",a.Y);writer.WriteNumber("z",a.Z);writer.WriteNumber("learned",a.Learned);writer.WriteEndObject();
                }
                writer.WriteEndArray();writer.WriteEndObject();
            }
            File.Move(temporary,path,true);
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            try{if(File.Exists(temporary))File.Delete(temporary);}catch(Exception cleanup)when(cleanup is IOException or UnauthorizedAccessException){}
            OfflineDiagnostics.Current?.Write("warning","data.authority","settlement.anchor.write-failed","The settlement anchor file could not be written; the store serves from memory.",exception:error);
        }
    }
}
