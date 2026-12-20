using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// Opt-in authored-system probe and guarded data patch (client build 334925 only; research authored-bodies-334925.md section 11).
/// EVIDENCE (static, Ghidra ed334925 read-only):
/// <list type="bullet">
/// <item>On the first step of every generation job, 3CF9DF0 resolves the system's name (3C41820) into job+0x10 and calls
/// <c>[job+0xC8]-&gt;vt+0x50(&amp;name)</c>. job+0xC8 is the GalaxySystem interface of type id 0x5F05C60 at GalaxySystem object+0x270
/// (QueryInterface 3C43020; vtable 0x5539DF8, slot +0x50 = 3C3F950).</item>
/// <item>3C3F950 (this = object+0x270) binary-searches the sorted <c>char*</c> AuthoredSystemList at [this+0x88] (object+0x2F8, count u32
/// at +8) with _stricmp; on a hit it loads the "StarSystem" resource of that name from the StarSystems package group [this+0x78]
/// (object+0x2E8) and returns the record pointer (no reference kept), else 0. 3CF9DF0 stores a non-zero result in generator+0x390.</item>
/// <item>Record: +0x00 char* name, +0x08 u32 mode (39A4690 runs procedural fill and the authored merge 3975BC0 only when it is 0),
/// +0x28 root tree node. Tree node (3965E20 / 3975BC0 / 3965D50): byte kind +0; kind 0 = body: descriptor +0x08, orbiters +0x10 (array of
/// pointers), count byte +0x18; kind 1 = pair (barycentre): children +0x40 / +0x48, orbiters +0x50, count byte +0x58. Orbiter (3968AC0):
/// kind 2 = orbiting tree nodes +0x40 (required), +0x48, +0x50 (optional), orbit quantity at +0x04; kind 3 = ring/belt, clusters +0x80,
/// count byte +0x88 (3969CC0). Body descriptor (3966420): kind byte 0..3 at +0, quantities from +0x10.</item>
/// <item>Quantity fields are {f32 value, u16 unit index, u16 set flag}; a clear flag lets StellarForge generate the value. Unit tables:
/// doubles 0x5E8D8A0 (divisor at 0x5E8D8B0), 0x5E8D9A0, 0x5E8DA80; floats 0x5E8DA30 (divisors 0x5E8DA38 / 0x5E8DA3C).</item>
/// </list>
/// This type holds the pure parts (site, options, inject file, tree walker, dump text, patch decision, rows) so they are tested without a game
/// process; the in-process adapter is OfflineRuntime NativeAuthoredHooks. Rows carry system names and node paths, never pointers.
/// </summary>
public static class NativeAuthoredSystems
{
    public const string ProbeVariable="EDO_AUTHORED_PROBE";
    public const string InjectVariable="EDO_AUTHORED_INJECT";
    public const string InjectSchema="edo-authored-inject/1";
    public const string RowTag="NATIVE_AUTHORED";
    public const int LookupRva=0x3C3F950,LookupTableRva=0x5539DF8,LookupTableSlot=0x50;
    /// <summary>mov r11,rsp; mov [r11+20h],rbx; mov [r11+8],rcx; push rbp/rsi/rdi/r12/r15; sub rsp,0A0h; mov rax,[rcx+88h]
    /// (no RIP-relative instruction in the relocated window).</summary>
    public const string LookupPrefix="4c8bdc49895b2049894b08555657415441574881eca0000000488b8188000000";
    /// <summary>The lookup interface inside the GalaxySystem object and the authored list relative to it.</summary>
    public const int InterfaceOffset=0x270,ListOffset=0x88;
    public const int RecordNameOffset=0x00,RecordModeOffset=0x08,RecordRootOffset=0x28;
    public const int MaximumNameLength=64,MaximumRows=1024,MaximumLoggedNames=512,MaximumDumps=16;
    public const int MaximumDepth=16,MaximumNodes=512,MaximumPatches=64,MaximumPatchWidth=16;
    /// <summary>Unit tables in .data (values are filled at static initialisation; read at run time).</summary>
    public static readonly IReadOnlyList<(string Label,int Rva,int Count,bool Double)> UnitTables=
    [
        ("units.a",0x5E8D8A0,8,true),("units.b",0x5E8D9A0,8,true),("units.c",0x5E8DA80,8,true),("units.f",0x5E8DA30,8,false),
    ];

    /// <summary>Null when the lookup may be hooked: build 334925, the pinned prologue bytes, and vtable 0x5539DF8 slot +0x50 pointing at it;
    /// else the refusal reason ("build", "unreadable", "prefix", "table").</summary>
    public static string? LookupRefusal(bool currentBuild,Func<int,int,byte[]?> readCode,Func<int,long?> readPointerRva)
    {
        ArgumentNullException.ThrowIfNull(readCode);ArgumentNullException.ThrowIfNull(readPointerRva);
        if(!currentBuild)return "build";
        var expected=Convert.FromHexString(LookupPrefix);
        try
        {
            var actual=readCode(LookupRva,expected.Length);
            if(actual is null||actual.Length!=expected.Length)return "unreadable";
            if(!actual.AsSpan().SequenceEqual(expected))return "prefix";
            return readPointerRva(LookupTableRva+LookupTableSlot)==LookupRva?null:"table";
        }
        catch{return "unreadable";}
    }

    public enum Role{Record,Node,Orbiter,Body,Cluster}
    /// <summary>Bytes read per role (the patch window). Reads that fail at full size are retried at 0x40.</summary>
    public static int Window(Role role)=>role switch{Role.Record=>0x40,Role.Node=>0x60,Role.Orbiter=>0x90,Role.Body=>0x100,_=>0x60};

    // ---- options ----
    public enum ProbeMode{Off,Rows,DumpAll,DumpNamed}
    public sealed record ProbeOptions(ProbeMode Mode,IReadOnlySet<string> DumpNames);
    /// <summary>"1" = lookup rows; "dump" = rows and a tree dump of every authored hit (at most <see cref="MaximumDumps"/>);
    /// "dump=A,B" = rows and dumps of the named systems only (case-insensitive, like the client's _stricmp); anything else = off.</summary>
    public static ProbeOptions Probe(string? value)
    {
        var none=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(value=="1")return new(ProbeMode.Rows,none);
        if(value=="dump")return new(ProbeMode.DumpAll,none);
        if(value is not null&&value.StartsWith("dump=",StringComparison.Ordinal))
        {
            var names=value[5..].Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
            if(names.Length is >0 and <=32&&names.All(ValidSystemName))return new(ProbeMode.DumpNamed,new HashSet<string>(names,StringComparer.OrdinalIgnoreCase));
        }
        return new(ProbeMode.Off,none);
    }
    public static bool ShouldDump(ProbeOptions options,string name)
        =>options.Mode==ProbeMode.DumpAll||options.Mode==ProbeMode.DumpNamed&&options.DumpNames.Contains(name);
    public static bool ValidSystemName(string? name)=>name is {Length:>0 and <=MaximumNameLength}&&name.All(c=>c is >=' ' and <='~');

    // ---- inject file ----
    public sealed record Patch(string System,string Path,int Offset,byte[] Expect,byte[] Value,string? Note);
    /// <summary>Parses an edo-authored-inject/1 document:
    /// <c>{"schema":"edo-authored-inject/1","patches":[{"system":"Leesti","path":"root/orbit[3]/node/body","offset":"0x18",
    /// "expect":"&lt;hex&gt;","value":"&lt;hex&gt;"}]}</c>; "expectF32"/"valueF32" (numbers) may replace the hex pair for one f32 field.
    /// Returns the patches or the first reason the document is refused (then nothing is patched).</summary>
    public static (IReadOnlyList<Patch> Patches,string? Error) ParseInject(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||(schema.ValueKind!=JsonValueKind.String||schema.GetString()!=InjectSchema))return ([],"schema");
            if(!root.TryGetProperty("patches",out var list)||list.ValueKind!=JsonValueKind.Array)return ([],"patches");
            if(list.GetArrayLength() is 0 or >MaximumPatches)return ([],"patch-count");
            var result=new List<Patch>();
            var index=0;
            foreach(var item in list.EnumerateArray())
            {
                var where="patch["+index.ToString(CultureInfo.InvariantCulture)+"]";index++;
                if(item.ValueKind!=JsonValueKind.Object)return ([],where);
                var system=Text(item,"system");
                if(!ValidSystemName(system))return ([],where+".system");
                var path=Text(item,"path");
                if(path is null||ParsePath(path) is null)return ([],where+".path");
                var offsetText=Text(item,"offset");
                if(offsetText is null||!TryOffset(offsetText,out var offset))return ([],where+".offset");
                byte[]? expect,value;
                var floats=item.TryGetProperty("expectF32",out _)||item.TryGetProperty("valueF32",out _);
                if(floats&&(item.TryGetProperty("expect",out _)||item.TryGetProperty("value",out _)))return ([],where+".mixed");
                if(floats)
                {
                    if(!item.TryGetProperty("expectF32",out var ef)||!item.TryGetProperty("valueF32",out var vf)
                        ||ef.ValueKind!=JsonValueKind.Number||vf.ValueKind!=JsonValueKind.Number
                        ||!ef.TryGetSingle(out var e)||!vf.TryGetSingle(out var v)||!float.IsFinite(e)||!float.IsFinite(v))return ([],where+".f32");
                    expect=F32(e);value=F32(v);
                }
                else{expect=Hex(Text(item,"expect"));value=Hex(Text(item,"value"));}
                if(expect is null||value is null||expect.Length!=value.Length||expect.Length is 0 or >MaximumPatchWidth)return ([],where+".bytes");
                var role=RoleOf(ParsePath(path)!);
                if(offset+expect.Length>Window(role))return ([],where+".window");
                result.Add(new(system!,path,offset,expect,value,Text(item,"note")));
            }
            return (result,null);
        }
        catch(JsonException){return ([],"json");}
    }
    private static string? Text(JsonElement item,string name)=>item.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    private static bool TryOffset(string text,out int offset)
    {
        offset=0;
        var ok=text.StartsWith("0x",StringComparison.OrdinalIgnoreCase)
            ?int.TryParse(text.AsSpan(2),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out offset)
            :int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out offset);
        return ok&&offset is >=0 and <0x100;
    }
    private static byte[]? Hex(string? text)
    {
        if(text is null||text.Length==0||text.Length%2!=0)return null;
        try{return Convert.FromHexString(text);}catch(FormatException){return null;}
    }
    public static byte[] F32(float value){var bytes=new byte[4];BinaryPrimitives.WriteSingleLittleEndian(bytes,value);return bytes;}

    // ---- paths ----
    /// <summary>A step from a node to a child: the field name and, for array fields, the index.</summary>
    public readonly record struct Step(string Field,int Index);
    /// <summary>"system" (the record), "root" and "root/..." with steps a, b, body, node, node2, node3, orbit[i], cluster[i].
    /// Returns null for anything else.</summary>
    public static IReadOnlyList<Step>? ParsePath(string path)
    {
        if(path=="system")return [];
        var parts=path.Split('/');
        if(parts.Length==0||parts[0]!="root"||parts.Length>MaximumDepth*2)return null;
        var steps=new List<Step>{new("root",0)};
        foreach(var part in parts.Skip(1))
        {
            if(part is "a" or "b" or "body" or "node" or "node2" or "node3"){steps.Add(new(part,0));continue;}
            var open=part.IndexOf('[');
            if(open<0||!part.EndsWith(']'))return null;
            var field=part[..open];
            if(field is not("orbit" or "cluster"))return null;
            if(!int.TryParse(part.AsSpan(open+1,part.Length-open-2),NumberStyles.None,CultureInfo.InvariantCulture,out var index)||index>255
                ||part[(open+1)..^1]!=index.ToString(CultureInfo.InvariantCulture))return null;
            steps.Add(new(field,index));
        }
        // Each step must be legal after the previous role.
        var role=Role.Record;
        foreach(var step in steps){var next=Next(role,step.Field);if(next is null)return null;role=next.Value;}
        return steps;
    }
    private static Role? Next(Role role,string field)=>(role,field) switch
    {
        (Role.Record,"root")=>Role.Node,
        (Role.Node,"a" or "b")=>Role.Node,
        (Role.Node,"body")=>Role.Body,
        (Role.Node,"orbit")=>Role.Orbiter,
        (Role.Orbiter,"node" or "node2" or "node3")=>Role.Node,
        (Role.Orbiter,"cluster")=>Role.Cluster,
        _=>null,
    };
    public static Role RoleOf(IReadOnlyList<Step> steps){var role=Role.Record;foreach(var step in steps)role=Next(role,step.Field)!.Value;return role;}
    private static string Join(string parent,Step step)
        =>(parent=="system"?"":parent+"/")+(step.Field is "orbit" or "cluster"?step.Field+"["+step.Index.ToString(CultureInfo.InvariantCulture)+"]":step.Field);

    // ---- walker ----
    public sealed record Node(string Path,Role Role,ulong Address,byte[] Bytes)
    {
        public byte Kind=>Bytes.Length>0?Bytes[0]:(byte)0;
    }
    public sealed record Tree(IReadOnlyList<Node> Nodes,uint? Mode,string? Name,bool Truncated);

    /// <summary>Walks the authored tree of <paramref name="record"/> through <paramref name="read"/>, following only the pointer fields the
    /// generator itself follows (see the type remarks). Bounded by depth, node count and cycle detection; unknown kinds are kept as raw
    /// leaves.</summary>
    public static Tree Walk(ulong record,NativeMemoryReader read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var nodes=new List<Node>();
        var seen=new HashSet<ulong>();
        var truncated=false;
        var first=ReadNode(record,Role.Record,"system",read);
        if(first is null)return new([],null,null,false);
        nodes.Add(first);seen.Add(record);
        var mode=U32(first.Bytes,RecordModeOffset);
        var name=Pointer(first.Bytes,RecordNameOffset) is {} p?ReadCString(p,read):null;
        void Visit(Node parent,int depth)
        {
            foreach(var (step,child) in Children(parent,read))
            {
                if(nodes.Count>=MaximumNodes||depth>=MaximumDepth){truncated=true;return;}
                if(!seen.Add(child))continue;
                var role=Next(parent.Role,step.Field)!.Value;
                var node=ReadNode(child,role,Join(parent.Path,step),read);
                if(node is null)continue;
                nodes.Add(node);
                Visit(node,depth+1);
            }
        }
        Visit(first,0);
        return new(nodes,mode,name,truncated);
    }
    /// <summary>The pointer fields of one node, in a fixed order.</summary>
    public static IEnumerable<(Step Step,ulong Child)> Children(Node node,NativeMemoryReader read)
    {
        var bytes=node.Bytes;
        IEnumerable<(Step,ulong)> One(string field,int offset)
            =>Pointer(bytes,offset) is {} child?[(new Step(field,0),child)]:[];
        List<(Step,ulong)> Array(string field,int dataOffset,int countOffset)
        {
            var items=new List<(Step,ulong)>();
            if(Pointer(bytes,dataOffset) is not {} data||countOffset>=bytes.Length)return items;
            int count=bytes[countOffset];
            Span<byte> slot=stackalloc byte[8];
            for(var index=0;index<count;index++)
            {
                if(!read(data+(ulong)(index*8),slot))break;
                var child=BinaryPrimitives.ReadUInt64LittleEndian(slot);
                if(Plausible(child))items.Add((new Step(field,index),child));
            }
            return items;
        }
        return (node.Role,node.Kind) switch
        {
            (Role.Record,_)=>One("root",RecordRootOffset),
            (Role.Node,0)=>One("body",0x08).Concat(Array("orbit",0x10,0x18)),
            (Role.Node,1)=>One("a",0x40).Concat(One("b",0x48)).Concat(Array("orbit",0x50,0x58)),
            (Role.Orbiter,2)=>One("node",0x40).Concat(One("node2",0x48)).Concat(One("node3",0x50)),
            (Role.Orbiter,3)=>Array("cluster",0x80,0x88),
            _=>Enumerable.Empty<(Step,ulong)>(),
        };
    }
    /// <summary>Resolves a parsed path to a node of the tree (null when a step does not exist).</summary>
    public static Node? Resolve(Tree tree,string path)=>tree.Nodes.FirstOrDefault(node=>node.Path==path);

    private static Node? ReadNode(ulong address,Role role,string path,NativeMemoryReader read)
    {
        foreach(var size in new[]{Window(role),0x40})
        {
            var bytes=new byte[size];
            if(read(address,bytes))return new(path,role,address,bytes);
        }
        return null;
    }
    public static bool Plausible(ulong pointer)=>pointer>=0x10000&&pointer<0x0000_8000_0000_0000UL&&(pointer&7)==0;
    private static ulong? Pointer(byte[] bytes,int offset)
    {
        if(offset+8>bytes.Length)return null;
        var value=BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));
        return Plausible(value)?value:null;
    }
    private static uint? U32(byte[] bytes,int offset)=>offset+4<=bytes.Length?BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)):null;
    /// <summary>A printable C string of 1..64 characters, else null.</summary>
    public static string? ReadCString(ulong pointer,NativeMemoryReader read)
    {
        var buffer=new byte[MaximumNameLength+1];
        // Read byte-wise up to the terminator so a string near the end of a page is still readable.
        Span<byte> one=stackalloc byte[1];
        for(var index=0;index<buffer.Length;index++)
        {
            if(!read(pointer+(ulong)index,one))return null;
            if(one[0]==0)return index==0?null:Encoding.ASCII.GetString(buffer,0,index);
            if(one[0] is <0x20 or >0x7E)return null;
            buffer[index]=one[0];
        }
        return null;
    }
    /// <summary>An engine counted string (u64 length 1..64 at +0, characters at +0x14), else null.</summary>
    public static string? ReadCounted(ulong pointer,NativeMemoryReader read)
    {
        Span<byte> header=stackalloc byte[8];
        if(!read(pointer,header))return null;
        var length=BinaryPrimitives.ReadUInt64LittleEndian(header);
        if(length is 0 or >MaximumNameLength)return null;
        var chars=new byte[(int)length];
        if(!read(pointer+0x14,chars)||chars.Any(c=>c is <0x20 or >0x7E))return null;
        return Encoding.ASCII.GetString(chars);
    }

    // ---- decoding helpers (labelled candidates) ----
    /// <summary>Candidate quantity fields: at every 4-byte offset, {f32 finite non-zero, u16 unit &lt; 32, u16 set == 1}.</summary>
    public static IEnumerable<(int Offset,float Value,ushort Unit)> Quantities(byte[] bytes)
    {
        for(var offset=4;offset+8<=bytes.Length;offset+=4)
        {
            var value=BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset));
            var unit=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset+4));
            var set=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset+6));
            if(set==1&&unit<32&&float.IsFinite(value)&&value!=0)yield return (offset,value,unit);
        }
    }

    /// <summary>The private dump text of one tree: header, unit tables, then per node its path, role, kind, the raw bytes in 16-byte rows
    /// (qwords that look like pointers are masked as "*" so dumps of two runs diff cleanly), candidate quantities and strings.</summary>
    public static string DumpText(string system,Tree tree,NativeMemoryReader read,IReadOnlyList<(string Label,IReadOnlyList<double>? Values)> units)
    {
        ArgumentNullException.ThrowIfNull(read);
        var text=new StringBuilder();
        text.Append("# edo-authored-dump/1 system=").Append(system).Append(" name=").Append(tree.Name??"-")
            .Append(" mode=").Append(tree.Mode?.ToString(CultureInfo.InvariantCulture)??"-")
            .Append(" nodes=").Append(tree.Nodes.Count.ToString(CultureInfo.InvariantCulture)).Append(tree.Truncated?" truncated":"").Append('\n');
        text.Append("# build 334925; layout per authored-bodies-334925.md section 11; field meanings are INFERENCE until matched with scans\n");
        foreach(var (label,values) in units)
            text.Append("# ").Append(label).Append(' ').Append(values is null?"unreadable":string.Join(',',values.Select(v=>v.ToString("R",CultureInfo.InvariantCulture)))).Append('\n');
        foreach(var node in tree.Nodes)
        {
            text.Append("node ").Append(node.Path).Append(" role=").Append(node.Role.ToString().ToLowerInvariant())
                .Append(" kind=").Append(node.Kind.ToString(CultureInfo.InvariantCulture)).Append(" size=0x").Append(node.Bytes.Length.ToString("X",CultureInfo.InvariantCulture)).Append('\n');
            for(var row=0;row<node.Bytes.Length;row+=16)
            {
                text.Append("  +").Append(row.ToString("X2",CultureInfo.InvariantCulture)).Append(' ');
                for(var word=row;word<Math.Min(row+16,node.Bytes.Length);word+=8)
                {
                    var span=node.Bytes.AsSpan(word,Math.Min(8,node.Bytes.Length-word));
                    var value=span.Length==8?BinaryPrimitives.ReadUInt64LittleEndian(span):0;
                    text.Append(' ').Append(span.Length==8&&Plausible(value)&&Readable(value,read)?"****************":Convert.ToHexString(span).ToLowerInvariant());
                }
                text.Append('\n');
            }
            foreach(var (offset,value,unit) in Quantities(node.Bytes))
                text.Append("  q +").Append(offset.ToString("X2",CultureInfo.InvariantCulture)).Append(" f32=").Append(value.ToString("R",CultureInfo.InvariantCulture))
                    .Append(" unit=").Append(unit.ToString(CultureInfo.InvariantCulture)).Append('\n');
            for(var offset=0;offset+8<=node.Bytes.Length;offset+=8)
            {
                if(Pointer(node.Bytes,offset) is not {} pointer)continue;
                if(ReadCounted(pointer,read) is {} counted)text.Append("  s +").Append(offset.ToString("X2",CultureInfo.InvariantCulture)).Append(" counted=\"").Append(counted).Append("\"\n");
                else if(ReadCString(pointer,read) is {} plain)text.Append("  s +").Append(offset.ToString("X2",CultureInfo.InvariantCulture)).Append(" cstring=\"").Append(plain).Append("\"\n");
            }
        }
        return text.ToString();
    }
    private static bool Readable(ulong pointer,NativeMemoryReader read){Span<byte> one=stackalloc byte[1];return read(pointer,one);}

    // ---- patch decision ----
    public enum PatchState{Applied,Already,Mismatch,Unresolved,Refused,WriteFailed}
    /// <summary>Applied, Already and Mismatch are final for one record object; the other states are retried at most this often per patch.</summary>
    public const int MaximumPatchAttempts=4;
    public static bool Final(PatchState state)=>state is PatchState.Applied or PatchState.Already or PatchState.Mismatch;
    /// <summary>Decides one patch against the current tree: Unresolved (no such node), Refused (the target lies in the image or outside the
    /// node window), Already (current == value; the resource is cached, so a later lookup sees the patched bytes), Mismatch (current is
    /// neither expect nor value: nothing is written), else Applied when <paramref name="write"/> succeeds (WriteFailed otherwise).</summary>
    public static (PatchState State,string? Current) Apply(Patch patch,Tree tree,Func<ulong,bool> inImage,Func<ulong,byte[],bool> write)
    {
        ArgumentNullException.ThrowIfNull(patch);ArgumentNullException.ThrowIfNull(tree);ArgumentNullException.ThrowIfNull(inImage);ArgumentNullException.ThrowIfNull(write);
        if(Resolve(tree,patch.Path) is not {} node)return (PatchState.Unresolved,null);
        if(patch.Offset+patch.Expect.Length>node.Bytes.Length)return (PatchState.Refused,null);
        var target=node.Address+(ulong)patch.Offset;
        if(inImage(target)||inImage(target+(ulong)patch.Expect.Length-1))return (PatchState.Refused,null);
        var current=node.Bytes.AsSpan(patch.Offset,patch.Expect.Length);
        var hex=Convert.ToHexString(current).ToLowerInvariant();
        if(current.SequenceEqual(patch.Value))return (PatchState.Already,hex);
        if(!current.SequenceEqual(patch.Expect))return (PatchState.Mismatch,hex);
        if(!write(target,patch.Value))return (PatchState.WriteFailed,hex);
        patch.Value.CopyTo(node.Bytes,patch.Offset);
        return (PatchState.Applied,hex);
    }

    // ---- rows ----
    public static string ArmedRow(ProbeOptions probe,int patches)=>"PROBE\tauthored\tprobe="+probe.Mode.ToString().ToLowerInvariant()+"\tpatches="+patches.ToString(CultureInfo.InvariantCulture);
    public static string SkipRow(string reason)=>"PROBE_SKIP\tauthored\t"+reason;
    public static string CapRow=>"PROBE\tauthored\tcap="+MaximumRows.ToString(CultureInfo.InvariantCulture);
    public static string LookupRow(string name,bool hit,uint? mode,int? nodes)
        =>string.Join('\t',RowTag,"lookup","name="+name,"hit="+(hit?"1":"0"),"mode="+(mode?.ToString(CultureInfo.InvariantCulture)??"-"),
            "nodes="+(nodes?.ToString(CultureInfo.InvariantCulture)??"-"));
    public static string DumpRow(string name,string file,int nodes,bool truncated)
        =>string.Join('\t',RowTag,"dump","name="+name,"file="+file,"nodes="+nodes.ToString(CultureInfo.InvariantCulture),"truncated="+(truncated?"1":"0"));
    public static string PatchRow(Patch patch,PatchState state,string? current)
        =>string.Join('\t',RowTag,"patch","name="+patch.System,"path="+patch.Path,"offset=0x"+patch.Offset.ToString("X",CultureInfo.InvariantCulture),
            "state="+state.ToString().ToLowerInvariant(),"current="+(current??"-"),"value="+Convert.ToHexString(patch.Value).ToLowerInvariant());
    /// <summary>A file-system-safe dump file name for a system: authored-&lt;name with [^A-Za-z0-9-] replaced by '_'&gt;.txt. A name with
    /// characters other than letters, digits, space and '-' also gets a stable 8-hex FNV-1a suffix, so "A B" and "A_B" differ.</summary>
    public static string DumpFileName(string system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var safe=new string(system.Select(c=>char.IsAsciiLetterOrDigit(c)||c=='-'?c:'_').ToArray());
        if(system.All(c=>char.IsAsciiLetterOrDigit(c)||c is ' ' or '-'))return "authored-"+safe+".txt";
        var hash=2166136261u;
        foreach(var c in system){hash^=c;hash*=16777619u;}
        return "authored-"+safe+"-"+hash.ToString("x8",CultureInfo.InvariantCulture)+".txt";
    }
}
