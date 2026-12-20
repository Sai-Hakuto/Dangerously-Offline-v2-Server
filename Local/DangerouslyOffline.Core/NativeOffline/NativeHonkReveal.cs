using System.Globalization;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>The honk reveal switch (EDO_HONK_REVEAL, docs/HONK-REVEAL.md).</summary>
public enum HonkRevealMode
{
    /// <summary>Default: the FSS discovery scan behaves as before.</summary>
    Off,
    /// <summary>The honk reveals every provable body as the commander's own discovery when the current ship carries an engineered Detailed
    /// Surface Scanner (<see cref="NativeHonkReveal.ScannerQualifies"/>), or always with the test override EDO_HONK_REVEAL_UNGATED=1.</summary>
    Dss,
}

/// <summary>
/// The honk reveal (owner request 2026-11-16, docs/HONK-REVEAL.md): the commander's FSS discovery scan ("honk", journal FSSDiscoveryScan)
/// credits the system's bodies to the commander (<see cref="NativeSurveyServices.HonkReveal"/>); signals stay as they are.
/// <para>Gate (owner, 2026-11-16: an in-game engineering modification, not a global rule): the current ship has a Detailed Surface Scanner
/// (module name Int_DetailedSurfaceScanner_Tiny) carrying the "Expanded Probe Scanning Radius" blueprint (recipe name Sensor_Expanded,
/// grades 1-5) or the pack's DetailedSurfaceScanner_LongRange recipe (both raise mod_dss_patchRadius). Any grade reveals the whole provable
/// set (grade scaling is a documented option). The test override EDO_HONK_REVEAL_UNGATED=1 (internal, TEST server only) skips the gate.</para>
/// <para>Trigger: the journal upload (PUT journal, new receipt, not inside an operation) holding FSSDiscoveryScan; no route is called for the
/// honk (GALAXY-STORE.md section 11), so the journal is its only signal.</para>
/// </summary>
internal sealed class NativeHonkReveal
{
    internal const string Variable="EDO_HONK_REVEAL",UngatedVariable="EDO_HONK_REVEAL_UNGATED";
    /// <summary>Detailed Surface Scanner module (the only DSS module; class 1 size 1).</summary>
    internal const string ScannerModule="Int_DetailedSurfaceScanner_Tiny";
    /// <summary>Recipe names that qualify the scanner: the "Expanded Probe Scanning Radius" blueprint (engineering-recipes: 128740147-128740151,
    /// moduletag eTag_SurfaceScanner) and the pack's DetailedSurfaceScanner_LongRange (129045532-129045533), both raising mod_dss_patchRadius.</summary>
    internal static readonly IReadOnlySet<string> Blueprints=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"Sensor_Expanded","DetailedSurfaceScanner_LongRange"};
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    internal HonkRevealMode Mode{get;}
    internal bool Ungated{get;}
    internal NativeHonkReveal(HonkRevealMode mode,bool ungated){Mode=mode;Ungated=ungated;}

    internal static NativeHonkReveal FromEnvironment()=>new(Parse(Environment.GetEnvironmentVariable(Variable)),
        UngatedFromValue(Environment.GetEnvironmentVariable(UngatedVariable)));

    /// <summary>"dss" (or "on"/"1"/"true", same meaning) = <see cref="HonkRevealMode.Dss"/>; absent, empty, "off"/"0"/"false" = off; another value is
    /// off and reported once.</summary>
    internal static HonkRevealMode Parse(string? value)
    {
        switch(value?.Trim().ToLowerInvariant())
        {
            case "dss" or "on" or "1" or "true":return HonkRevealMode.Dss;
            case null or "" or "off" or "0" or "false":return HonkRevealMode.Off;
            default:
                OfflineDiagnostics.Current?.Write("warning","data.authority","survey.honk.mode",Variable+" is neither off nor dss; off is used.",
                    new Dictionary<string,string?>{["value"]=value});
                return HonkRevealMode.Off;
        }
    }
    internal static bool UngatedFromValue(string? value)=>value?.Trim() is "1";

    /// <summary>True when the current ship's fitted Detailed Surface Scanner carries a qualifying blueprint (any grade).</summary>
    internal static bool ScannerQualifies(AccountState account)
    {
        // The stored snapshot: fitted modules and their engineering are server-owned there (the inventory projection only edits on/priority/health).
        if(account.NativeSave?.Snapshot is not {} snapshot)return false;
        var ship=snapshot.Vessels.FirstOrDefault(value=>value.Id==snapshot.CurrentVesselId);
        return ship is not null&&ship.Modules.Concat(ship.FixedModules).Any(slot=>slot?.Module is {} module
            &&string.Equals(module.Name,ScannerModule,StringComparison.OrdinalIgnoreCase)
            &&module.Engineering is {} engineering&&Blueprints.Contains(engineering.RecipeName));
    }

    /// <summary>
    /// Applies the honk reveal for every FSSDiscoveryScan line of an uploaded journal (<paramref name="journal"/>): one reveal per system and
    /// upload, with the largest BodyCount of its lines. <paramref name="trustPack"/> tells whether the client ran a system under its official
    /// key. Returns the systems whose reveal credited new bodies. Never throws for content; unparseable lines are skipped.
    /// </summary>
    internal IReadOnlyCollection<ulong> Apply(AccountState account,ReadOnlySpan<byte> journal,NativeSurveyServices survey,Func<ulong,bool> trustPack)
    {
        var changed=new List<ulong>();
        if(Mode==HonkRevealMode.Off||journal.Length==0)return changed;
        var honks=new Dictionary<ulong,int>();
        foreach(var line in Encoding.UTF8.GetString(journal).Split('\n'))
        {
            if(line.Length is 0 or >65536||!line.Contains("\"FSSDiscoveryScan\"",StringComparison.Ordinal))continue;
            try
            {
                using var parsed=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=8});
                var e=parsed.RootElement;
                if(e.ValueKind!=JsonValueKind.Object||!e.TryGetProperty("event",out var name)||!name.ValueEquals("FSSDiscoveryScan")
                    ||!e.TryGetProperty("SystemAddress",out var a)||!a.TryGetUInt64(out var system)||system is 0 or >SystemMask)continue;
                var count=e.TryGetProperty("BodyCount",out var b)&&b.TryGetInt32(out var value)?Math.Clamp(value,0,NativeSurveyServices.MaximumBodyIndex+1):0;
                honks[system]=Math.Max(count,honks.GetValueOrDefault(system));
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
        }
        if(honks.Count==0)return changed;
        if(!Ungated&&!ScannerQualifies(account))
        {
            OfflineDiagnostics.Current?.Write("info","data.authority","survey.honk.gated",
                "FSS discovery scan without an engineered Detailed Surface Scanner: no honk reveal.",
                new Dictionary<string,string?>{["systems"]=honks.Count.ToString(CultureInfo.InvariantCulture)});
            return changed;
        }
        foreach(var (system,count) in honks)
        {
            var trusted=trustPack(system);
            var tree=Trees.Find(system);
            var revealed=survey.HonkReveal(account,system,count,trusted,tree);
            Trees.Honked(system);
            // A settled system (NativeSurveyServices.SettledPolicy): the bodies are revealed as known data (3), never as the commander's discovery.
            OfflineDiagnostics.Current?.Write("info","data.authority","survey.honk.revealed","The FSS discovery scan revealed the system's provable bodies (the commander's discovery unless the system is settled).",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodyCount"]=count.ToString(CultureInfo.InvariantCulture),
                    ["frame"]=tree is not null?"client-tree":trusted?"official-key":"client-evidence",["bodies"]=revealed.Count.ToString(CultureInfo.InvariantCulture),
                    ["ungated"]=Ungated.ToString(),["settled"]=survey.Settled(system).ToString()});
            if(revealed.Count>0){changed.Add(system);Trees.Bump(system);}
        }
        return changed;
    }

    /// <summary>The client body trees the TEST runtime reported (EDO_HONK_TREE) and the per-system credit revisions it polls.</summary>
    internal NativeHonkTrees Trees{get;}=new();

    /// <summary>
    /// PUT <see cref="NativeHonkTree.Route"/>?systemAddr (body: the client's generated tree, <see cref="NativeHonkTree.Encode"/>): stores the tree
    /// for the next honk of the system; when the system was already honked in this server process (the tree came late), the reveal is extended at
    /// once with the tree (only when the scanner gate passes now, or the test override is on). Answers {"schema":1,"rev":n}. 404 unless the
    /// switch is on. Storing the tree needs no gate: it only names bodies, a credit still needs a gated honk. A late tree is additive: what the
    /// BodyCount rule credited at the honk (possibly a barycentre index) stays, as every credit does.
    /// </summary>
    internal NativeDataReply Report(AccountState account,string method,IReadOnlyDictionary<string,string> fields,byte[] body,NativeSurveyServices survey,Func<ulong,bool> trustPack)
    {
        if(Mode==HonkRevealMode.Off)return new(404,"{}");
        if(method!="PUT")return new(405,"{}");
        if(!fields.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var system)||system is 0 or >SystemMask)
            return new(400,"{}");
        if(NativeHonkTree.Decode(body) is not {} bodies)return new(400,"{}");
        var tree=new NativeHonkTree.Tree(system,bodies);
        var current=account.NativeSave?.Profile?.CurrentSystem;
        // A re-sent tree must not raise the revision again for bodies an earlier tree of this process already named (the runtime re-reads on a
        // rise and may re-send its tree: that would loop).
        var earlier=Trees.Find(system)?.Bodies.Select(item=>item.Index).ToHashSet();
        Trees.Store(tree);
        var extended=0;
        // A settled system (NativeSurveyServices.SettledPolicy): survey/info lists the tree's survey-kind bodies as known from now on; when the tree names
        // one the pack does not, the revision rises so the TEST runtime re-reads survey/info (the arrival read came before the tree).
        var settled=survey.Settled(system);
        var added=0;
        if(settled)
        {
            var pack=survey.PackBodies(system)??[];
            added=bodies.Count(body=>NativeHonkTree.SurveyKinds.Contains(body.Kind)&&!pack.Contains((ushort)body.Index)&&earlier?.Contains(body.Index)!=true);
        }
        // A honk of this system earlier in this process, or a credit stored by an earlier visit (the ledger), is extended with the tree.
        var honkedBefore=Trees.WasHonked(system)||account.NativeExploration.Systems.Any(value=>value.SystemAddress==system&&value.Honked.Count>0);
        if(honkedBefore&&(Ungated||ScannerQualifies(account)))
        {
            var revealed=survey.HonkReveal(account,system,0,trustPack(system),tree);
            extended=revealed.Count;
            if(revealed.Count>0)Trees.Bump(system);
        }
        if(added>0&&extended==0)Trees.Bump(system);
        OfflineDiagnostics.Current?.Write("info","data.authority","survey.honk.tree","The client reported its generated body tree of a system.",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodies"]=bodies.Count.ToString(CultureInfo.InvariantCulture),
                ["credited"]=tree.Count(NativeHonkTree.SurveyKinds.Contains).ToString(CultureInfo.InvariantCulture),["kinds"]=NativeHonkTree.Kinds(tree),
                ["currentSystem"]=(current==system).ToString(),["extended"]=extended.ToString(CultureInfo.InvariantCulture),
                ["settled"]=settled.ToString(),["beyondPack"]=added.ToString(CultureInfo.InvariantCulture)});
        return RevisionReply(system);
    }

    private NativeDataReply RevisionReply(ulong system)=>new(200,"{\"schema\":"+NativeHonkTree.Schema.ToString(CultureInfo.InvariantCulture)
        +",\"rev\":"+Trees.Revision(system).ToString(CultureInfo.InvariantCulture)+"}");

    /// <summary>GET <see cref="NativeHonkTree.Route"/>?systemAddr: the system's credit revision, memory only (answered before the call gate, like the
    /// guard's poll). 404 unless the switch is on.</summary>
    internal NativeDataReply Answer(string method,IReadOnlyDictionary<string,string> fields)
    {
        if(Mode==HonkRevealMode.Off)return new(404,"{}");
        if(method!="GET")return new(405,"{}");
        if(!fields.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var system)||system is 0 or >SystemMask)
            return new(400,"{}");
        return RevisionReply(system);
    }
}

/// <summary>
/// The client body trees reported by the TEST runtime (EDO_HONK_TREE; process memory, the newest <see cref="Capacity"/> systems) and per-system
/// credit revisions: the number of honk reveals that credited new bodies there in this server process (the runtime's refresh signal).
/// </summary>
internal sealed class NativeHonkTrees
{
    internal const int Capacity=256;
    private readonly object gate=new();
    private readonly Dictionary<ulong,NativeHonkTree.Tree> trees=[];
    private readonly LinkedList<ulong> order=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,long> revisions=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> honked=new();

    internal void Store(NativeHonkTree.Tree tree)
    {
        lock(gate)
        {
            if(trees.ContainsKey(tree.System))order.Remove(tree.System);
            trees[tree.System]=tree;order.AddFirst(tree.System);
            while(order.Count>Capacity){trees.Remove(order.Last!.Value);order.RemoveLast();}
        }
    }
    internal NativeHonkTree.Tree? Find(ulong system){lock(gate)return trees.GetValueOrDefault(system);}
    internal long Revision(ulong system)=>revisions.GetValueOrDefault(system);
    internal void Bump(ulong system){if(revisions.Count<4096||revisions.ContainsKey(system))revisions.AddOrUpdate(system,1,(_,value)=>value+1);}
    /// <summary>A gated honk of the system was seen in this process (a late tree then extends the credit).</summary>
    internal void Honked(ulong system){if(honked.Count<4096)honked.TryAdd(system,0);}
    internal bool WasHonked(ulong system)=>honked.ContainsKey(system);
}
