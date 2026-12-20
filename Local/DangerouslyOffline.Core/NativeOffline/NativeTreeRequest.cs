using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Single-use local request for a dedicated research world. No remote command, travel,
/// simulated fallback answer or exploration credit. A result belongs to this request only.</summary>
public sealed class NativeTreeRequest
{
    public const string Input="tree-request.json",Output="tree-result.json",Prior="tree-prior.json";
    private ushort[]? known;
    private readonly string root;
    private readonly Guid id;
    private readonly uint build;
    private readonly ulong system;
    private readonly string generation;

    private NativeTreeRequest(string root,Guid id,uint build,ulong system,string generation)
        =>(this.root,this.id,this.build,this.system,this.generation)=(root,id,build,system,generation);

    private static string Fingerprint(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));

    public static Guid Create(string root,NativeFullSavegameProfile profile)
    {
        var address=profile.CurrentSystem;
        var version=profile.GameVersion.Version;
        if(address is 0 or >NativeHonkTree.SystemMask || NativeHonkTree.ForBuild(version) is null
            || !ulong.TryParse(profile.CurrentSystemKey,NumberStyles.None,CultureInfo.InvariantCulture,out var seed)
            || !NativeSystemKeys.Accepted(address,seed))
            throw new InvalidDataException("Invalid tree request profile.");
        if(File.Exists(Path.Combine(root,Output)))throw new IOException("Tree workspace already has a result.");
        var request=new NativeTreeRequest(root,Guid.NewGuid(),version,address,Fingerprint(profile.CurrentSystemKey));
        request.Write(Input,null);
        return request.id;
    }

    internal static NativeTreeRequest? Open(string root)
    {
        var path=Path.Combine(root,Input);
        if(!File.Exists(path))return null;
        using var file=File.OpenRead(path);
        if(file.Length>1024)throw new InvalidDataException("Tree request is too large.");
        using var doc=JsonDocument.Parse(file);
        var r=doc.RootElement;
        var id=r.GetProperty("request").GetGuid();
        var build=r.GetProperty("build").GetUInt32();
        var system=r.GetProperty("system").GetUInt64();
        var generation=r.GetProperty("generation").GetString();
        if(r.GetProperty("schema").GetInt32()!=1||id==Guid.Empty||NativeHonkTree.ForBuild(build) is null
           ||system is 0 or >NativeHonkTree.SystemMask||generation is not {Length:64})
            throw new InvalidDataException("Invalid tree request identity.");
        var request=new NativeTreeRequest(root,id,build,system,generation);
        var prior=Path.Combine(root,Prior);
        if(File.Exists(prior))request.LoadPrior(prior);
        return request;
    }

    private void LoadPrior(string path)
    {
        using var file=File.OpenRead(path);
        if(file.Length>65536)throw new InvalidDataException("Prior tree is too large.");
        using var doc=JsonDocument.Parse(file);
        var r=doc.RootElement;
        var previous=r.GetProperty("request").GetGuid();
        if(r.GetProperty("schema").GetInt32()!=1||r.GetProperty("build").GetUInt32()!=build
           ||r.GetProperty("system").GetUInt64()!=system||r.GetProperty("generation").GetString()!=generation
           ||previous==Guid.Empty||previous==id)
            throw new InvalidDataException("The previous report is not for this build, system and generation.");
        var rows=r.GetProperty("bodies").EnumerateArray().Select(p=>new NativeHonkTree.Body(
            p.GetProperty("index").GetInt32(),p.GetProperty("kind").GetInt32())).ToArray();
        if(rows.Length>NativeHonkTree.MaximumBodies||NativeHonkTree.Decode(NativeHonkTree.Encode(new(system,rows))) is not {} bodies
            ||!bodies.Any(b=>b.Kind==1))throw new InvalidDataException("Invalid prior body list.");
        known=SurveyIndices(bodies);
    }

    private static ushort[] SurveyIndices(IReadOnlyList<NativeHonkTree.Body> bodies)=>
        bodies.Where(b=>NativeHonkTree.SurveyKinds.Contains(b.Kind)).Select(b=>(ushort)b.Index).ToArray();

    internal IReadOnlyList<ushort>? Observed(NativeFullSavegameProfile? profile,ulong address)
        =>address==system&&profile?.CurrentSystem==system&&profile.GameVersion.Version==build
          &&Fingerprint(profile.CurrentSystemKey)==generation?Volatile.Read(ref known):null;

    // The report sender polls after a journal upload even before a first successful report.
    // A research workspace must not disable it with a 404 or issue discovery credit.
    internal NativeDataReply Revision(IReadOnlyDictionary<string,string> fields)=>
        fields.GetValueOrDefault("systemAddr")==system.ToString(CultureInfo.InvariantCulture)
            ?new(200,"{\"schema\":1,\"rev\":0}"):new(409,"{}");

    internal NativeDataReply Receive(NativeFullSavegameProfile? profile,string method,IReadOnlyDictionary<string,string> fields,byte[] body)
    {
        if(method!="PUT")return new(405,"{}");
        if(profile is null||profile.CurrentSystem!=system||profile.GameVersion.Version!=build
            ||Fingerprint(profile.CurrentSystemKey)!=generation
            ||fields.GetValueOrDefault("systemAddr")!=system.ToString(CultureInfo.InvariantCulture)
            ||fields.GetValueOrDefault("clientBuild")!=build.ToString(CultureInfo.InvariantCulture))
            return new(409,"{}");
        if(NativeHonkTree.Decode(body) is not {} bodies||!bodies.Any(b=>b.Kind==1))
            return new(400,"{}");
        var tree=new NativeHonkTree.Tree(system,bodies);
        try{Write(Output,tree);}
        catch(IOException) when(File.Exists(Path.Combine(root,Output)))
        {
            // A retry must never overwrite the first report or accept a different one.
            var path=Path.Combine(root,Output);
            using var prior=File.OpenRead(path);
            if(prior.Length>65536)return new(409,"{}");
            using var old=JsonDocument.Parse(prior);
            var r=old.RootElement;
            if(r.GetProperty("request").GetGuid()!=id||r.GetProperty("generation").GetString()!=generation
               ||r.GetProperty("build").GetUInt32()!=build||r.GetProperty("system").GetUInt64()!=system
               ||!r.GetProperty("bodies").EnumerateArray().Select(p=>new NativeHonkTree.Body(
                   p.GetProperty("index").GetInt32(),p.GetProperty("kind").GetInt32())).SequenceEqual(bodies))
                return new(409,"{}");
        }
        Volatile.Write(ref known,SurveyIndices(bodies));
        return new(200,"{\"schema\":1,\"rev\":0}");
    }

    private void Write(string name,NativeHonkTree.Tree? tree)
    {
        var temp=Path.Combine(root,$".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var w=new Utf8JsonWriter(file))
            {
                w.WriteStartObject();
                w.WriteNumber("schema",1);
                w.WriteString("request",id);
                w.WriteNumber("system",system);
                w.WriteNumber("build",build);
                w.WriteString("generation",generation);
                if(tree is not null)
                {
                    w.WriteStartArray("bodies");
                    foreach(var b in tree.Bodies)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("index",b.Index);
                        w.WriteNumber("kind",b.Kind);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            File.Move(temp,Path.Combine(root,name));
        }
        finally{File.Delete(temp);}
    }
}
