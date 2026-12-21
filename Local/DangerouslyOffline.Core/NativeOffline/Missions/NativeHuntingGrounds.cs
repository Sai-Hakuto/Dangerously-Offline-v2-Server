using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>One hunting ground: a non-human signal region row centred on a system (docs/TW-WAR-BOARDS-SPEC.md section 14).</summary>
/// <param name="System">The centre system's name as the owner or the caller gave it (the served row carries the route catalogue's spelling).</param>
/// <param name="Chance">The row's <c>ChanceMultiplier</c> (client field: how often the client rolls a signal of the region).</param>
/// <param name="RadiusLy">The row's <c>RegionRadius</c> in ly (<c>RegionInnerRadius</c> is always 0).</param>
/// <param name="Presence">POLICY: the probability that the row is served on a given UTC day (1: every day).</param>
/// <param name="Region">The copied <c>Name</c>: one of <see cref="NativeHuntingGrounds.SafeRegions"/>, present in the served base list.</param>
/// <param name="Source">Who asked for it (war, seed, or the caller's tag such as escalation); logged only.</param>
internal sealed record NativeHuntingGround(string System,double Chance,double RadiusLy,double Presence,string Region,string Source);

/// <summary>
/// The persisted hunting grounds (<c>tw-hunting.json</c> in the workspace): the API the war escalation lifecycle (docs/TW-WAR-BOARDS-SPEC.md section 15)
/// drives. <see cref="Add"/> and <see cref="Remove"/> write the file at once (temp file, then rename); the region list a client reads at its next start
/// carries the change (the client reads the list once per start). Bounded (<see cref="MaximumGrounds"/>). Fail closed: an unreadable or invalid file serves
/// no ground, is logged once and is never overwritten (<see cref="Faulted"/>; every write is refused until the owner fixes or removes it).
/// <para>The file is the truth: <see cref="Refresh"/> (called by the composer at every list request and before every write) re-reads it when its size or
/// write time changed, so a hand edit or another writer is seen at the next client start without a server restart, and a write never drops a
/// ground another writer stored.</para>
/// </summary>
internal sealed class NativeHuntingGroundStore
{
    internal const string Format="edo-tw-hunting/1",FileName="tw-hunting.json";
    internal const int MaximumGrounds=8,MaximumFileBytes=64*1024;
    private readonly string path;
    private readonly object gate=new();
    private List<NativeHuntingGround> grounds=[];
    private bool faulted;
    /// <summary>The file's size and write time at the last read or write (size -1: no file); null before the first read.</summary>
    private (long Length,DateTime Written)? stamp;

    internal NativeHuntingGroundStore(string workspace)
    {
        path=Path.Combine(Path.GetFullPath(workspace),FileName);
        Refresh();
    }

    /// <summary>True when the file could not be read: no ground is served and every write is refused.</summary>
    internal bool Faulted{get{lock(gate)return faulted;}}

    /// <summary>Re-reads the file when its size or write time changed since the last read or write. Never throws.</summary>
    internal void Refresh(){lock(gate)RefreshCore();}
    private void RefreshCore()
    {
        var now=Stamp();
        if(stamp==now)return;
        stamp=now;revision++;
        try{grounds=Load(path);faulted=false;loggedFault=null;}
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            // Possibly transient (a sharing violation while another writer renames the file): fail closed now, but read again at the next call.
            grounds=[];faulted=true;stamp=null;
            LogFault("unreadable",error,"The hunting ground file is unreadable right now; it serves no ground and every write is refused until a read succeeds.");
        }
        catch(Exception error)when(error is InvalidDataException or JsonException)
        {
            grounds=[];faulted=true;
            LogFault("invalid",error,"The hunting ground file is invalid; it serves no ground and is not overwritten.");
        }
    }
    /// <summary>The last logged fault kind (null after a good read): one line per kind until a read succeeds.</summary>
    private string? loggedFault;
    private void LogFault(string kind,Exception error,string message)
    {
        if(loggedFault==kind)return;
        loggedFault=kind;
        OfflineDiagnostics.Current?.Write("error","missions","tw.hunting.store."+kind,message,exception:error);
    }
    private (long,DateTime) Stamp()
    {
        try{var info=new FileInfo(path);return info.Exists?(info.Length,info.LastWriteTimeUtc):(-1,DateTime.MinValue);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return (-2,DateTime.MinValue);}
    }
    /// <summary>Moves on every accepted change (the composer's cache key).</summary>
    internal long Revision{get{lock(gate)return revision;}}
    private long revision;
    internal IReadOnlyList<NativeHuntingGround> Grounds{get{lock(gate)return grounds.ToArray();}}

    /// <summary>
    /// Adds a hunting ground for <paramref name="system"/>, or replaces the one already stored for it (names compared case-insensitively). False: the file is
    /// faulted, or the store is full and the system is not in it. <paramref name="presence"/> defaults to 1 (a lifecycle stage must show its signals);
    /// the owner's "not always" rows use <see cref="NativeHuntingGrounds.OwnerPresence"/>.
    /// </summary>
    /// <exception cref="ArgumentException">A value outside the bounds of <see cref="NativeHuntingGrounds.Validate"/>.</exception>
    internal bool Add(string system,double chance=NativeHuntingGrounds.DefaultChance,double radiusLy=NativeHuntingGrounds.DefaultRadiusLy,double presence=1,
        string region=NativeHuntingGrounds.DefaultRegion,string source="api")=>AddCore(system,chance,radiusLy,presence,region,source,ifAbsent:false);

    /// <summary>As <see cref="Add"/>, but only when no ground of any source is stored for <paramref name="system"/> (checked against the file, under the store's
    /// lock): the escalation's add, which never replaces an owner's ground (docs/TW-WAR-BOARDS-SPEC.md section 15.6). False also when one is stored.</summary>
    /// <exception cref="ArgumentException">A value outside the bounds of <see cref="NativeHuntingGrounds.Validate"/>.</exception>
    internal bool AddIfAbsent(string system,string source,double presence=1)=>
        AddCore(system,NativeHuntingGrounds.DefaultChance,NativeHuntingGrounds.DefaultRadiusLy,presence,NativeHuntingGrounds.DefaultRegion,source,ifAbsent:true);

    private bool AddCore(string system,double chance,double radiusLy,double presence,string region,string source,bool ifAbsent)
    {
        var ground=NativeHuntingGrounds.Validate(new(system.Trim(),chance,radiusLy,presence,region,source.Trim()));
        lock(gate)
        {
            RefreshCore();
            if(faulted)return false;
            if(ifAbsent&&grounds.Any(g=>g.System.Equals(ground.System,StringComparison.OrdinalIgnoreCase)))return false;
            var next=grounds.Where(g=>!g.System.Equals(ground.System,StringComparison.OrdinalIgnoreCase)).ToList();
            if(next.Count>=MaximumGrounds)return false;
            next.Add(ground);
            Save(next);grounds=next;revision++;stamp=Stamp();
        }
        OfflineDiagnostics.Current?.Write("info","missions","tw.hunting.store.add","A hunting ground was stored; clients see it from their next start.",
            new Dictionary<string,string?>{["system"]=ground.System,["chance"]=NativeHuntingGrounds.Number(ground.Chance),["source"]=ground.Source});
        return true;
    }

    /// <summary>Removes the ground of <paramref name="system"/>. False: none stored, or the file is faulted.</summary>
    internal bool Remove(string system)=>RemoveCore(system,null);
    /// <summary>Removes the ground of <paramref name="system"/> only when its source is <paramref name="source"/> (checked against the file, under the store's
    /// lock): the escalation's removal, which never touches an owner's ground. False: none stored with that source, or the file is faulted.</summary>
    internal bool RemoveIfSource(string system,string source)=>RemoveCore(system,source);
    private bool RemoveCore(string system,string? source)
    {
        var name=system.Trim();
        lock(gate)
        {
            RefreshCore();
            if(faulted)return false;
            var next=grounds.Where(g=>!g.System.Equals(name,StringComparison.OrdinalIgnoreCase)||source is not null&&!g.Source.Equals(source,StringComparison.Ordinal)).ToList();
            if(next.Count==grounds.Count)return false;
            Save(next);grounds=next;revision++;stamp=Stamp();
        }
        OfflineDiagnostics.Current?.Write("info","missions","tw.hunting.store.remove","A hunting ground was removed; clients lose it from their next start.",
            new Dictionary<string,string?>{["system"]=name});
        return true;
    }

    private static List<NativeHuntingGround> Load(string path)
    {
        try{return LoadCore(path);}
        catch(Exception error)when(error is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("The hunting ground file is invalid.",error);
        }
    }
    private static List<NativeHuntingGround> LoadCore(string path)
    {
        if(!File.Exists(path))return [];
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("The hunting ground file cannot be a link.");
        var bytes=File.ReadAllBytes(path);
        if(bytes.Length>MaximumFileBytes)throw new InvalidDataException("The hunting ground file is too large.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
            ||!root.TryGetProperty("grounds",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumGrounds)
            throw new InvalidDataException("The hunting ground file has an unsupported shape.");
        var loaded=new List<NativeHuntingGround>();
        foreach(var item in list.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("A hunting ground must be an object.");
            NativeHuntingGround ground;
            try
            {
                ground=NativeHuntingGrounds.Validate(new(item.GetProperty("system").GetString()??"",item.GetProperty("chance").GetDouble(),
                    item.GetProperty("radiusLy").GetDouble(),item.GetProperty("presence").GetDouble(),item.GetProperty("region").GetString()??"",
                    item.GetProperty("source").GetString()??""));
            }
            catch(Exception error)when(error is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
            {
                throw new InvalidDataException("A hunting ground is invalid.",error);
            }
            if(loaded.Any(g=>g.System.Equals(ground.System,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("A hunting ground is listed twice.");
            loaded.Add(ground);
        }
        return loaded;
    }

    private void Save(List<NativeHuntingGround> next)
    {
        var node=new JsonObject{["format"]=Format,["grounds"]=new JsonArray(next.Select(g=>(JsonNode)new JsonObject
            {["system"]=g.System,["chance"]=g.Chance,["radiusLy"]=g.RadiusLy,["presence"]=g.Presence,["region"]=g.Region,["source"]=g.Source}).ToArray())};
        var temporary=path+".tmp-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions{WriteIndented=true})));
                stream.Flush(true);
            }
            File.Move(temporary,path,true);
        }
        finally{if(File.Exists(temporary)){File.Delete(temporary);}}
    }
}

/// <summary>The route catalogue's view the composer needs: the client spelling of a system, by name or by id64.</summary>
internal interface INativeHuntingNames
{
    /// <summary>False while the catalogue builds: names cannot be checked yet (nothing is cached, the next client start retries).</summary>
    bool Ready{get;}
    /// <summary>The catalogue's spelling of an exactly matching system name, or null when the catalogue has none.</summary>
    string? Canonical(string name);
    /// <summary>The catalogue's name of a system id64, or null.</summary>
    string? Name(ulong address);
}

/// <summary>
/// Hunting grounds (EDO_TW_HUNTING, off by default; docs/TW-WAR-BOARDS-SPEC.md section 14; owner 2026-11-18: «логично что они не всегда будут появляться -
/// это типа спавна для охоты в местах где нет официально атак таргоидов»). Extra rows of the served <c>resources/ussregion/list</c>, which the client
/// reads once at its start and from which it makes non-human signal sources itself (CAPTURE 2026-11-17, docs/MISSIONS-LIBRARY-AUDIT.md section 3).
/// <para><b>Never an invented region name.</b> The region-to-encounter table is client-side and unresolved, so a row copies the <c>Name</c> of a row
/// the served base list already carries, and only from <see cref="SafeRegions"/>; it changes only <c>CentreSystemName</c>, <c>RegionRadius</c>,
/// <c>RegionInnerRadius</c> (0) and <c>ChanceMultiplier</c>. A base list without the name (the empty startup list) gets no row.</para>
/// <para><b>Byte-identical base.</b> The rows are inserted as text before the base list's last <c>&lt;/regions&gt;</c>; every official byte before it
/// stays as served. No row today: the base reply instance itself.</para>
/// <para>Rows, in order, at most <see cref="MaximumRows"/>: the Alert and Invasion systems of the war file when the Thargoid world is served
/// (EDO_TW_WORLD=1; board-only mode stays board-only), the owner's seeds (the switch value, at most <see cref="MaximumSeeds"/>), then the stored grounds
/// (<see cref="NativeHuntingGroundStore"/>). A system appears once (the first source present today wins). War and seed rows: radius <see cref="DefaultRadiusLy"/> ly,
/// chance <see cref="DefaultChance"/>, served on a UTC day with probability <see cref="OwnerPresence"/> (SHA-256 of system and day: stable for the day).</para>
/// <para>Value: absent, empty, 0, off or false = off; <c>1</c> (on, true) = on without seeds; otherwise system names separated by <c>,</c> or <c>;</c>. Invalid = off, logged.
/// The centre is the route catalogue's spelling (populated systems); a name it lacks is skipped and logged.</para>
/// </summary>
internal sealed class NativeHuntingGrounds
{
    internal const string Variable="EDO_TW_HUNTING",Operation="/2.0/elite/resources/ussregion/list";
    internal const int MaximumSeeds=8,MaximumRows=16,MaximumNameLength=64;
    /// <summary>POLICY (spec 14): the default row: 15 ly around the system, chance 2.0 (above the official 0.01..1.9 range on purpose: a hunting ground
    /// should show signals more often than the official rows; POLICY, tunable per stored ground), served 60 % of the UTC days for war and seed rows.</summary>
    internal const double DefaultRadiusLy=15,DefaultChance=2.0,OwnerPresence=0.6,MinimumChance=0.01,MaximumChance=4,MaximumRadiusLy=100;
    /// <summary>
    /// The default copied name. EVIDENCE: the official list (CAPTURE 2026-11-17, sha256 82a53d869d7d...) serves <c>UnknownSpace</c> twice with
    /// different centres, radii and chances (Merope 40 ly x0.6; Musca Dark Region PJ-P b6-1 60 ly x1.6), so "same name, another centre" is an official
    /// shape. INFERRED: its signals are Thargoid (the Pleiades NHSS region; 37 client playerevents carry the <c>unknownspace</c> suffix).
    /// </summary>
    internal const string DefaultRegion="UnknownSpace";
    /// <summary>
    /// The names a row may copy. Each is (1) a row of the official 48-row list (CAPTURE above) with a radius of at least 15 ly, i.e. an area region,
    /// and (2) a string of the client's resource string pool (library 334925, blob 00fe1fe7...). Left out on purpose: DeepSpace (salvage content),
    /// FedUnknownSpace and EmpUnknownSpace (superpower variants), GuardianEvent*, BlightEvent*, Override_* (an ambient traffic switch, not a signal
    /// region), TW_Hunter_Controlled (tied to the Controlled war state, consumer untraced), UnknownSpace_NoHumans* (client-only, never served), and every
    /// 1..2 ly point row (UnknownSpace04/06/07/09/10, UnknownHuman/7..10, InnerUnknownSpace/04/05/09/10: anchors of scripted sites; copying one elsewhere
    /// is the crash-class risk of an unknown prefab dependency).
    /// </summary>
    internal static readonly IReadOnlySet<string> SafeRegions=new HashSet<string>(StringComparer.Ordinal)
    {
        "UnknownSpace","UnknownSpace02","UnknownSpace03","UnknownSpace05","UnknownSpace08","UnknownSpace_Q","UnknownSpace_HQ","UnknownSpace_NQ",
        "UnknownHuman2","UnknownHuman3","UnknownHuman4","UnknownHuman5","UnknownHuman6",
        "InnerUnknownSpace02","InnerUnknownSpace03","InnerUnknownSpace06","InnerUnknownSpace07","InnerUnknownSpace08",
    };

    private readonly IReadOnlyList<string> seeds;
    private readonly Func<IReadOnlyList<(ulong Address,string Name)>> warSystems;
    private readonly object gate=new();
    private (long Day,long Revision,long War,string Hunted,string Base,NativeDataReply Reply)? cached;
    private string lastLogged="";
    private readonly HashSet<string> reported=new(StringComparer.Ordinal);
    /// <summary>Resolved centres (null: the catalogue lacks it), kept for the process. The online host builds one route catalogue per session and the
    /// client fetches the list right at its start, so a later session serves the names an earlier session's catalogue resolved.</summary>
    private readonly Dictionary<string,string?> byName=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong,string?> byAddress=new();
    private static readonly object sharedGate=new();
    private static (string Workspace,NativeHuntingGrounds? Grounds)? shared;

    internal NativeHuntingGrounds(IReadOnlyList<string> seeds,NativeHuntingGroundStore store,Func<IReadOnlyList<(ulong Address,string Name)>>? warSystems=null,
        Func<long>? warRevision=null,bool escalation=false)
    {this.seeds=seeds;Store=store;this.warSystems=warSystems??(()=>[]);this.warRevision=warRevision??(()=>0);this.escalation=escalation;}
    private readonly Func<long> warRevision;
    /// <summary>True while EDO_TW_ESCALATION is on: the stored grounds of source <see cref="NativeThargoidEscalation.EscalationSource"/> are served. Off, they are
    /// skipped (docs/TW-WAR-BOARDS-SPEC.md section 15.6: removing the switch rolls the fronts' signals back).</summary>
    private readonly bool escalation;

    /// <summary>The persisted grounds (the section 15 API).</summary>
    internal NativeHuntingGroundStore Store{get;}
    internal IReadOnlyList<string> Seeds=>seeds;

    /// <summary>The seeds of a switch value: null = off (absent, empty or invalid; invalid is logged), else the seed names (empty for <c>1</c>).</summary>
    internal static IReadOnlyList<string>? ParseSeeds(string? value,bool warn=true)
    {
        var text=(value??"").Trim();
        if(text.Length==0||text is "0"||text.Equals("off",StringComparison.OrdinalIgnoreCase)||text.Equals("false",StringComparison.OrdinalIgnoreCase))return null;
        if(text=="1"||text.Equals("on",StringComparison.OrdinalIgnoreCase)||text.Equals("true",StringComparison.OrdinalIgnoreCase))return [];
        var names=text.Split([',',';'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(names.Length is 0 or >MaximumSeeds||!names.All(ValidName)||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)
        {
            if(warn)OfflineDiagnostics.Current?.Write("warning","missions","tw.hunting.invalid",
                "EDO_TW_HUNTING accepts 1 or up to 8 distinct system names separated by , or ;. Hunting grounds stay off.");
            return null;
        }
        return names;
    }

    /// <summary>The process's hunting grounds (one instance per workspace for every session, so the store and the name memo are shared), or null when the
    /// switch is off. The switch is read once per process.</summary>
    internal static NativeHuntingGrounds? FromEnvironment(string workspace,NativeThargoidWorld? world)
    {
        var key=Path.GetFullPath(workspace);
        lock(sharedGate)
        {
            if(shared is {} known&&known.Workspace.Equals(key,StringComparison.OrdinalIgnoreCase))return known.Grounds;
            var created=Create(workspace,world);
            shared=(key,created);
            return created;
        }
    }
    private static NativeHuntingGrounds? Create(string workspace,NativeThargoidWorld? world)
    {
        if(ParseSeeds(Environment.GetEnvironmentVariable(Variable)) is not {} seeds)return null;
        var grounds=new NativeHuntingGrounds(seeds,new NativeHuntingGroundStore(workspace),world is null?null:world.HuntingSystems,world is null?null:()=>world.WarRevision,
            NativeThargoidWar.FromEnvironment().Escalating);
        OfflineDiagnostics.Current?.Write("warning","missions","tw.hunting.on","Hunting grounds are on: the region list gains rows from the next client start.",
            new Dictionary<string,string?>{["seeds"]=seeds.Count.ToString(CultureInfo.InvariantCulture),["stored"]=grounds.Store.Grounds.Count.ToString(CultureInfo.InvariantCulture)});
        return grounds;
    }

    /// <summary>A system name the row may carry: 1..64 printable ASCII letters, digits, space and <c>- . ' + ( )</c> (the official centres use these).</summary>
    internal static bool ValidName(string name)=>name.Length is > 0 and <= MaximumNameLength&&name.Trim().Length==name.Length
        &&name.All(c=>char.IsAsciiLetterOrDigit(c)||c is ' ' or '-' or '.' or '\'' or '+' or '(' or ')');

    /// <summary>The ground with every bound checked. <exception cref="ArgumentException">a value out of bounds.</exception></summary>
    internal static NativeHuntingGround Validate(NativeHuntingGround ground)
    {
        if(!ValidName(ground.System))throw new ArgumentException("Invalid hunting ground system name.",nameof(ground));
        if(!double.IsFinite(ground.Chance)||ground.Chance<MinimumChance||ground.Chance>MaximumChance)throw new ArgumentException("Hunting ground chance must be in [0.01, 4].",nameof(ground));
        if(!double.IsFinite(ground.RadiusLy)||ground.RadiusLy<1||ground.RadiusLy>MaximumRadiusLy)throw new ArgumentException("Hunting ground radius must be in [1, 100] ly.",nameof(ground));
        if(!double.IsFinite(ground.Presence)||ground.Presence<0.01||ground.Presence>1)throw new ArgumentException("Hunting ground presence must be in [0.01, 1].",nameof(ground));
        if(!SafeRegions.Contains(ground.Region))throw new ArgumentException("Hunting ground region must be one of the safe official names.",nameof(ground));
        if(ground.Source.Length is 0 or > 32||!ground.Source.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_')
            ||ground.Source.Equals("war",StringComparison.OrdinalIgnoreCase)||ground.Source.Equals("seed",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Hunting ground source must be a short tag other than war or seed (reserved for the switch rows).",nameof(ground));
        return ground;
    }

    /// <summary>True when the row of <paramref name="system"/> is served on UTC <paramref name="day"/> (SHA-256 of the folded name and the day).</summary>
    internal static bool Present(string system,long day,double presence)
    {
        if(presence>=1)return true;
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes("tw-hunting|"+system.ToLowerInvariant()+"|"+day.ToString(CultureInfo.InvariantCulture)));
        return BitConverter.ToUInt64(hash,0)/18446744073709551616.0<presence;
    }

    /// <summary>A number as the official list writes it: invariant, no exponent, no trailing zeros (40, 0.6, 1.75).</summary>
    internal static string Number(double value)=>value.ToString("0.####",CultureInfo.InvariantCulture);

    /// <summary>
    /// The served region list: <paramref name="list"/> with today's rows inserted before its last <c>&lt;/regions&gt;</c>, or <paramref name="list"/>
    /// itself when there is no row (or it is not a 200 XML list). <paramref name="now"/>: Unix seconds (the UTC day of the presence roll).
    /// <para><paramref name="hunted"/> (POLICY, audit E-03; docs/missions REMAINING-2026-11-21 section 6.3 step 5): the target systems (id64) of the commander's
    /// accepted Thargoid hunts that still need kills. A war row of such a system is served every day (presence 1), so its non-human signals, which the
    /// server now serves (ThargoidSignalScript), are there while the hunt lasts. The client reads the list at its start.</para>
    /// </summary>
    internal NativeDataReply Compose(NativeDataReply list,long now,INativeHuntingNames names,IReadOnlyCollection<ulong>? hunted=null)
    {
        if(list.Status!=200)return list;
        var day=(long)Math.Floor(now/86400d);
        Store.Refresh();
        var revision=Store.Revision;var war=warRevision();
        var huntedSet=(hunted??[]).Select(value=>value&FactionIdentity.SystemMask).Where(value=>value!=0).ToHashSet();
        var huntedKey=string.Join(",",huntedSet.Order());
        lock(gate)
        {
            if(cached is {} hit&&hit.Day==day&&hit.Revision==revision&&hit.War==war&&hit.Hunted==huntedKey&&ReferenceEquals(hit.Base,list.Payload))return hit.Reply;
            var reply=Build(list,day,names,huntedSet,out var pending);
            if(!pending)cached=(day,revision,war,huntedKey,list.Payload,reply);
            return reply;
        }
    }

    private NativeDataReply Build(NativeDataReply list,long day,INativeHuntingNames names,IReadOnlySet<ulong> hunted,out bool pending)
    {
        pending=false;
        var payload=list.Payload;
        var close=payload.LastIndexOf("</regions>",StringComparison.Ordinal);
        HashSet<string> available;
        try{available=BaseNames(payload);}
        catch(XmlException){Report("no-base","The region list is not readable XML; no hunting row is added.");return list;}
        if(close<0||available.Count==0){Report("no-source","The region list has no row to copy a name from (no private reference list); no hunting row is added.");return list;}

        // Resolved: a war row's centre is already the catalogue's name (by id64 or name); every other candidate is resolved below.
        var candidates=new List<(NativeHuntingGround Ground,bool Resolved)>();
        foreach(var (address,name) in warSystems())
        {
            if(!Resolve(address,name,names,out var centre)){pending=true;continue;}
            if(centre is null||!ValidName(centre)){Report("unknown:"+(address!=0?address.ToString(CultureInfo.InvariantCulture):name),"A war system has no catalogue name; it gets no hunting row.",address!=0?address.ToString(CultureInfo.InvariantCulture):name);continue;}
            // A hunted war system's row is served every day (POLICY, see Compose).
            var huntedHere=address!=0&&hunted.Contains(address&FactionIdentity.SystemMask);
            candidates.Add((new(centre,DefaultChance,DefaultRadiusLy,huntedHere?1:OwnerPresence,DefaultRegion,huntedHere?"war-hunt":"war"),true));
        }
        foreach(var seed in seeds)candidates.Add((new(seed,DefaultChance,DefaultRadiusLy,OwnerPresence,DefaultRegion,"seed"),false));
        if(!Store.Faulted)candidates.AddRange(Store.Grounds.Where(ground=>escalation||!ground.Source.Equals(NativeThargoidEscalation.EscalationSource,StringComparison.Ordinal))
            .Select(ground=>(ground,false)));

        var rows=new StringBuilder();var served=new List<string>();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (ground,resolved) in candidates)
        {
            if(served.Count>=MaximumRows){Report("full","More hunting grounds than rows; the rest are not served.");break;}
            var centre=ground.System;
            if(!resolved)
            {
                if(!Resolve(0,ground.System,names,out var known)){pending=true;continue;}
                if(known is null||!ValidName(known)){Report("unknown:"+ground.System,"A hunting ground names a system the catalogue lacks; it gets no row.",ground.System);continue;}
                centre=known;
            }
            if(seen.Contains(centre))continue;
            if(!available.Contains(ground.Region)){Report("region:"+ground.Region,"The served region list lacks the copied region name; that ground gets no row.",ground.Region);continue;}
            // A row absent today does not block a later source for the same system (a stored ground with presence 1 still shows).
            if(!Present(centre,day,ground.Presence))continue;
            seen.Add(centre);
            rows.Append("<item><Name>").Append(ground.Region).Append("</Name><CentreSystemName>").Append(centre)   // ValidName admits no &, < or >: the text needs no entity (the official list has none)
                .Append("</CentreSystemName><RegionRadius>").Append(Number(ground.RadiusLy)).Append("</RegionRadius><RegionInnerRadius>0</RegionInnerRadius><ChanceMultiplier>")
                .Append(Number(ground.Chance)).Append("</ChanceMultiplier></item>");
            served.Add(centre+"|"+ground.Region+"|"+ground.Source);
        }
        var summary=string.Join(";",served);
        if(!pending&&summary!=lastLogged)
        {
            lastLogged=summary;
            OfflineDiagnostics.Current?.Write("info","missions","tw.hunting.rows","Hunting ground rows of the region list (a client sees them from its next start).",
                new Dictionary<string,string?>{["day"]=day.ToString(CultureInfo.InvariantCulture),["rows"]=served.Count.ToString(CultureInfo.InvariantCulture),
                    ["candidates"]=candidates.Count.ToString(CultureInfo.InvariantCulture),["centres"]=summary});
        }
        if(pending)OfflineDiagnostics.Current?.Write("info","missions","tw.hunting.pending","The system catalogue is still building; some hunting rows wait for the next client start.");
        if(rows.Length==0)return list;
        return new(list.Status,payload[..close]+rows+payload[close..]);
    }

    /// <summary>The catalogue name of a system (by id64 when nonzero, else by name) through the process memo. False: not known yet (the catalogue builds).</summary>
    private bool Resolve(ulong address,string name,INativeHuntingNames names,out string? centre)
    {
        if(address!=0?byAddress.TryGetValue(address,out centre):byName.TryGetValue(name,out centre))return true;
        if(!names.Ready){centre=null;return false;}
        centre=address!=0?names.Name(address):names.Canonical(name);
        if(address!=0)byAddress[address]=centre;else byName[name]=centre;
        return true;
    }

    /// <summary>The <c>Name</c> of every <c>regions/item</c> of the list (DTD prohibited, no resolver).</summary>
    private static HashSet<string> BaseNames(string payload)
    {
        var found=new HashSet<string>(StringComparer.Ordinal);
        using var reader=XmlReader.Create(new StringReader(payload),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=16*1024*1024});
        var depth=-1;
        reader.Read();
        while(!reader.EOF)
        {
            if(reader.NodeType==XmlNodeType.Element&&reader.Name=="item")depth=reader.Depth;
            else if(reader.NodeType==XmlNodeType.Element&&reader.Name=="Name"&&depth>=0&&reader.Depth==depth+1)
            {
                found.Add(reader.ReadElementContentAsString().Trim());   // leaves the reader on the next node
                continue;
            }
            reader.Read();
        }
        return found;
    }

    private void Report(string key,string message,string? subject=null)
    {
        lock(reported)if(!reported.Add(key))return;
        OfflineDiagnostics.Current?.Write("warning","missions","tw.hunting.skip",message,subject is null?null:new Dictionary<string,string?>{["subject"]=subject});
    }
}
