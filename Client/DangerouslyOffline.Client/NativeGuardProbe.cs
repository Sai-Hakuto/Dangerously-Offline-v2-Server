using System.Globalization;
using System.Text;

namespace DangerouslyOffline.Client;

/// <summary>
/// Guard-mode probe (spec design notes; client build 334925 only), PHASE 1.
/// Phase 0 (kept): the thread ledger answers "does the per-frame Update hook (334925 0x2157460, NativeGameProbe.Update) run on the same
/// thread as the engine's own vessel-manager code?". The reference is 0x2556830 ("CPV", vessel-manager interface vtable 0x5294CD8 slot
/// +0xA0), which itself calls AddAIPilot 0x2555DA0 (slot +0x1D0); RemoveAIPilot 0x2589740 (slot +0x1D8) and IssueOrder 0x2DE4210 are
/// observed as well (entry observers through NativeHook.Observe; the original always runs unchanged afterwards).
/// Phase 1 (<see cref="GuardMachine"/>): on the TEST server's request (/guard on|off, polled through the launcher bridge) the runtime calls
/// AddAIPilot / RemoveAIPilot on the commander's own ship from the Update hook, only on the thread the CPV observer ran on, holding its own
/// references to the vessel, the player pilot and the AI pilot (<see cref="CalledPins"/>). Phase 2: while On, /guard order &lt;name&gt; calls
/// IssueOrder 0x2DE4210 (pinned as the observed site "issue-order") with fresh copies of the vessel handle as issuer and ordered vessel and a
/// null ctx (EDO-guard-scratch/P2-ORDERS.md; <see cref="GuardProtocol.Orders"/>). Rows carry names, states, booleans, thread ids and
/// RVAs, never pointers. This type holds the pure parts (gate, pins, ledger, Status.json and intent parsing, row text) so they are tested
/// without a game process; the in-process adapter is OfflineRuntime NativeGuardHooks.
/// </summary>
public static class NativeGuardProbe
{
    /// <summary>"1" installs the probe; absent or any other value installs nothing. Only the TEST-server launch profile carries it. The server
    /// setting of the same name makes the TEST server answer <see cref="Route"/> (gate 5: no answer, no native call).</summary>
    public const string Variable="EDO_GUARD_PROBE";
    public const string RowTag="NATIVE_GUARD";
    public const string Component="native.guard";
    public const string Phase="phase2";
    /// <summary>Vessel-manager interface vtable (334925 RVA) and the three slots that must point at the pinned functions.</summary>
    public const int ManagerTableRva=0x5294CD8;
    public const long WindowMilliseconds=10_000;
    /// <summary>Distinct (site, thread) pairs kept; more threads than this on one site are counted under thread 0 ("other").</summary>
    public const int MaximumThreadsPerSite=16;
    /// <summary>Own rows sent to native-game-flow.tsv (its file cap is shared with every other probe); the JSONL log has every row.</summary>
    public const int MaximumTableRows=400;

    public enum SiteKind{Update,Cpv,AddAiPilot,RemoveAiPilot,IssueOrder}

    /// <summary>A pinned function entry. <paramref name="TableSlot"/> is the vessel-manager vtable slot that must hold it, or null.</summary>
    public sealed record Site(SiteKind Kind,string Label,int Rva,string Prologue,int? TableSlot)
    {
        public byte[] ExpectedBytes()=>Convert.FromHexString(Prologue);
    }

    /// <summary>The per-frame Update itself is hooked by NativeGameProbe (through native-build-334925.json); it is listed for the ledger only.</summary>
    public const int UpdateRva=0x2157460;

    /// <summary>Prologues (32 bytes) read 2026-11-12 from the hash-verified offline copy game-library/2026.10.23.334925 (spec 4.2).</summary>
    public static IReadOnlyList<Site> ObservedSites { get; }=
    [
        new(SiteKind.Cpv,"cpv",0x2556830,"44884c24204c89442418488954241048894c2408555356574154415541564157",0xA0),
        new(SiteKind.AddAiPilot,"add-ai-pilot",0x2555DA0,"48895c241048896c24184889742420574883ec20488d69a8488bfa4869857009",0x1D0),
        new(SiteKind.RemoveAiPilot,"remove-ai-pilot",0x2589740,"4053574883ec2848698118090000c0010000488bfa488bd9488b912009000048",0x1D8),
        new(SiteKind.IssueOrder,"issue-order",0x2DE4210,"4c894c24204c89442418555341544155488d6c24c14881ec98000000448be949",null),
    ];

    public static string Label(SiteKind kind)=>kind==SiteKind.Update?"update":ObservedSites.Single(site=>site.Kind==kind).Label;

    /// <summary>
    /// Phase 1: functions the runtime CALLS that carry no observer. Prologues (32 bytes) read 2026-11-12 from <RE work folder>/
    /// EliteDangerous64-334925.exe and verified equal in game-library/2026.10.23.334925 (SHA ed5a8f8c...). The decompiles they rest on:
    /// 0x2561290 = manager vtable +0x68 (iface, &amp;outHandle, kind): copies (addref) the handle of the table entry 0x2561310 picks (kind 3: the
    /// entry in state 2, else the first live one); 0x2AC2BB0(&amp;vessel) vessel class (1 ship, 3 fighter); 0x62D0A0(&amp;dst,&amp;src) handle copy with
    /// addref (+0x30 refcount); 0x62F3A0(&amp;slot) handle release, nulls the slot; 0x62FA40(&amp;dst,&amp;src) handle assign (addref new, release old);
    /// 0x658470(obj) seat notify (obj = *(seat+0x40)); 0x647E90 handle to entity (*(handle+0xC8)): not called, its bytes pin the +0xC8 offset
    /// the runtime reads directly.
    /// </summary>
    public static IReadOnlyList<Site> CalledPins { get; }=
    [
        new(SiteKind.Update,"current-vessel",0x2561290,"40534883ec20488bda4883c1a8410fb6d0e86a000000488bcb4885c07415488d",0x68),
        new(SiteKind.Update,"vessel-class",0x2AC2BB0,"40534883ec20488bd9e8d252b8fd4885c07435488bcbe8c552b8fd488d480848",null),
        new(SiteKind.Update,"handle-copy",0x62D0A0,"488b024889014885c07404f0ff4030488bc1c3cccccccccccccccccccccccccc",null),
        new(SiteKind.Update,"handle-release",0x62F3A0,"40534883ec20488bd9e8f2a700004c8b034d85c07473498d4830b8fffffffff0",null),
        new(SiteKind.Update,"handle-assign",0x62FA40,"488b024c8bc9488b11483bd00f84910000004885c07407f0ff4030488b114889",null),
        new(SiteKind.Update,"seat-notify",0x658470,"40534883ec30488b5910c6413001488d4b28e8a910feff84c0743c80bb400200",null),
        new(SiteKind.Update,"handle-entity",0x647E90,"488b014885c07408488b80c8000000c3c3cccccccccccccccccccccccccccccc",null),
    ];
    /// <summary>Every pinned prologue and vtable slot (observed and called); <see cref="Decide"/> checks all of them before anything is installed.</summary>
    public static IReadOnlyList<Site> AllPins { get; }=[..ObservedSites,..CalledPins];
    public static Site Pin(string label)=>AllPins.Single(site=>site.Label==label);

    /// <summary>Data cell (BSS: zero in the file, set by the engine at start) holding the seat component's type id. Read at use time and required
    /// non-zero, never at install.</summary>
    public const int SeatComponentIdRva=0x5F306B0;
    /// <summary>Entity offsets (decompiles of 0x2555DA0, 0x2589740, 0xB89EA0): handle -&gt; entity at +0xC8; the entity's component container at +8
    /// (vtbl[0](container, typeId) -&gt; component); seat: +0x38 pilot handle, +0x40 notify object, +0x51 "not the local player" byte.</summary>
    public const int HandleEntityOffset=0xC8,EntityContainerOffset=8,SeatPilotOffset=0x38,SeatNotifyOffset=0x40,SeatRemoteOffset=0x51;
    /// <summary>The image's .text section (RVA and virtual size, 334925); an indirect call target outside it is refused.</summary>
    public const int TextRva=0x1000,TextSize=0x4DB498E;
    public static bool InText(long rva)=>rva>=TextRva&&rva<TextRva+(long)TextSize;

    /// <summary>
    /// The seat lookup is the one call that is not a fixed RVA: slot 0 of the vtable of the vessel entity's component container (entity+8),
    /// called as (container, typeId) by every decompiled call site (0x2555DA0, 0x2589740, 0xB89EA0). Statically unresolved (all 7619 type-id
    /// lookups in the exe are virtual; no devirtualised copy exists to pin). A wrong slot 0 (for example a scalar-deleting destructor, where
    /// typeId would act as delete flags) would free the container, so the runtime NEVER calls an unpinned target: the first sight logs
    /// lookup-target (RVA + 32 prologue bytes) and refuses lookup-unpinned. After maintainer has read that RVA in the exe and confirmed it is the
    /// lookup, the TEST profile carries <see cref="LookupVariable"/>="0x&lt;rva&gt;:&lt;64 hex prologue&gt;"; any other target or prologue is refused.
    /// </summary>
    public const string LookupVariable="EDO_GUARD_LOOKUP_RVA";
    public sealed record LookupPin(long Rva,string Prologue);

    /// <summary>"0x&lt;rva&gt;:&lt;64 lower-case hex&gt;" (the RVA inside .text, exactly 32 bytes), else null (unpinned).</summary>
    public static LookupPin? ParseLookupPin(string? value)
    {
        if(value is null)return null;
        var parts=value.Trim().Split(':');
        if(parts.Length!=2||!parts[0].StartsWith("0x",StringComparison.OrdinalIgnoreCase)
            ||!long.TryParse(parts[0].AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var rva)||!InText(rva))return null;
        var prologue=parts[1].ToLowerInvariant();
        return prologue.Length==64&&prologue.All(Uri.IsHexDigit)?new(rva,prologue):null;
    }

    /// <summary>Null when the lookup target may be called: inside .text, 32 bytes readable, and equal to the pin (RVA and prologue).</summary>
    public static string? LookupRefusal(LookupPin? pin,long targetRva,byte[]? prologue)
    {
        if(!InText(targetRva))return "lookup-outside-text";
        if(prologue is not {Length:32})return "lookup-unreadable";
        if(pin is null)return "lookup-unpinned";
        if(pin.Rva!=targetRva)return "lookup-mismatch";
        return Convert.ToHexStringLower(prologue)==pin.Prologue?null:"lookup-prologue";
    }

    /// <summary>The row of a lookup target sighting: the RVA and its prologue (code bytes of the exe, not a pointer), and the decision.</summary>
    public static string LookupTargetRow(long rva,byte[]? prologue,string? refusal)=>RowTag+"\tlookup-target\trva=0x"+rva.ToString("X",CultureInfo.InvariantCulture)
        +"\tprologue="+(prologue is null?"-":Convert.ToHexStringLower(prologue))+"\t"+(refusal??"pinned");

    /// <summary>Installation decision. <see cref="Install"/> false and <see cref="Refusal"/> null: the switch is off (no row at all).</summary>
    public sealed record Plan(bool Install,string? Refusal,IReadOnlyList<Site> Sites)
    {
        public static Plan Off { get; }=new(false,null,[]);
        public static Plan Refused(string reason)=>new(false,reason,[]);
    }

    public static bool Enabled(string? value)=>value=="1";

    /// <summary>
    /// Gates, in order (all must hold): the switch is exactly "1"; the running exe hash is the 334925 hash; a remote-solo (online bridge) session;
    /// every pinned prologue (<see cref="AllPins"/>) equals its pin; every vtable slot points at its pinned function. Any mismatch refuses the whole
    /// probe: nothing is installed. The readers are not called when the switch is off. Called before any hook is enabled (the observers patch the
    /// entries of the observed sites; later checks read the vtable slots only).
    /// </summary>
    public static Plan Decide(string? switchValue,string? executableSha256,bool online,Func<int,int,byte[]?> readCode,Func<int,long?> readPointerRva)
    {
        ArgumentNullException.ThrowIfNull(readCode);ArgumentNullException.ThrowIfNull(readPointerRva);
        if(!Enabled(switchValue))return Plan.Off;
        if(!string.Equals(executableSha256,NativeClientBuild.CurrentHash,StringComparison.Ordinal))return Plan.Refused("build");
        if(!online)return Plan.Refused("offline-session");
        foreach(var site in AllPins)
        {
            var expected=site.ExpectedBytes();
            byte[]? actual;
            try{actual=readCode(site.Rva,expected.Length);}
            catch{return Plan.Refused("unreadable\t"+site.Label);}
            if(actual is null||actual.Length!=expected.Length)return Plan.Refused("unreadable\t"+site.Label);
            if(!actual.AsSpan().SequenceEqual(expected))return Plan.Refused("prologue\t"+site.Label);
        }
        foreach(var site in AllPins)
        {
            if(site.TableSlot is not {} slot)continue;
            long? target;
            try{target=readPointerRva(ManagerTableRva+slot);}
            catch{return Plan.Refused("vtable\t"+site.Label);}
            if(target!=site.Rva)return Plan.Refused("vtable\t"+site.Label);
        }
        return new(true,null,ObservedSites);
    }

    public static string ArmedRow(IEnumerable<string> labels)=>RowTag+"\tarmed\t"+Phase+"\tupdate,"+string.Join(",",labels);
    public static string SkipRow(string reason)=>RowTag+"\tskip\t"+reason;
    public static string SiteSkipRow(string label,string reason)=>RowTag+"\tskip\t"+label+"\t"+reason;

    /// <summary>
    /// Thread ledger: per site, per native thread id, the first sighting and the number of calls in each 10 s window. Thread-safe; observers call
    /// <see cref="Observe"/> from any thread, the Update tick calls <see cref="Flush"/>.
    /// </summary>
    public sealed class ThreadLedger
    {
        private readonly object gate=new();
        private readonly Dictionary<(SiteKind Site,uint Thread),long> counts=[];
        private readonly HashSet<(SiteKind Site,uint Thread)> seen=[];
        private readonly Dictionary<SiteKind,int> threadsPerSite=[];
        private readonly SortedSet<uint> updateThreads=[];
        private long windowStart;
        private int windowIndex;

        public ThreadLedger(long now)=>windowStart=now;

        public int WindowIndex{get{lock(gate)return windowIndex;}}

        /// <summary>The distinct native thread ids seen for <paramref name="site"/> (0 = "more than the bound"), ascending.</summary>
        public IReadOnlyList<uint> ThreadsOf(SiteKind site){lock(gate)return seen.Where(key=>key.Site==site).Select(key=>key.Thread).Order().ToArray();}

        /// <summary>Counts one call. Returns the "thread" row when this (site, thread) pair is new, else null.</summary>
        public Sighting? Observe(SiteKind site,uint thread,string flow)=>Observe(site,thread,flow,1);

        /// <summary>Adds <paramref name="calls"/> calls (the Update fast path batches its own count per thread).</summary>
        public Sighting? Observe(SiteKind site,uint thread,string flow,long calls)
        {
            lock(gate)
            {
                var key=(site,thread);
                Sighting? sighting=null;
                if(!seen.Contains(key))
                {
                    var known=threadsPerSite.GetValueOrDefault(site);
                    if(known>=MaximumThreadsPerSite)key=(site,0u);
                    if(seen.Add(key))
                    {
                        threadsPerSite[site]=known+1;
                        if(site==SiteKind.Update&&key.Item2!=0)updateThreads.Add(thread);
                        sighting=new(site,key.Item2,flow,Relation(site,key.Item2),UpdateThreadsText());
                    }
                }
                counts[key]=counts.GetValueOrDefault(key)+calls;
                return sighting;
            }
        }

        /// <summary>"self" for Update; "same" when the thread already ran Update; "different" when Update ran on other threads only;
        /// "unknown" before any Update was seen. Call under the gate.</summary>
        private string Relation(SiteKind site,uint thread)=>site==SiteKind.Update?"self"
            :updateThreads.Count==0?"unknown":updateThreads.Contains(thread)?"same":"different";
        private string UpdateThreadsText()=>updateThreads.Count==0?"-":string.Join(",",updateThreads.Select(id=>id.ToString(CultureInfo.InvariantCulture)));

        /// <summary>Window rows for every (site, thread) with calls once the 10 s window is over; empty otherwise. Restarts the window.</summary>
        public IReadOnlyList<Window> Flush(long now)
        {
            lock(gate)
            {
                if(now-windowStart<WindowMilliseconds)return [];
                var index=windowIndex++;
                var seconds=(now-windowStart)/1000.0;
                windowStart=now;
                var rows=counts.Where(pair=>pair.Value>0).OrderBy(pair=>pair.Key.Site).ThenBy(pair=>pair.Key.Thread)
                    .Select(pair=>new Window(index,seconds,pair.Key.Site,pair.Key.Thread,pair.Value,Relation(pair.Key.Site,pair.Key.Thread),UpdateThreadsText()))
                    .ToArray();
                counts.Clear();
                return rows;
            }
        }
    }

    /// <param name="Thread">Native (Win32) thread id; 0 = "other" once a site saw more than <see cref="MaximumThreadsPerSite"/> threads.</param>
    /// <param name="Relation">self / same / different / unknown (see ThreadLedger).</param>
    public sealed record Sighting(SiteKind Site,uint Thread,string Flow,string Relation,string UpdateThreads)
    {
        public string Row=>RowTag+"\tthread\t"+Label(Site)+"\ttid="+Thread.ToString(CultureInfo.InvariantCulture)+"\tfirst\tflow="+Clean(Flow)
            +"\tsameAsUpdate="+Relation+"\tupdateTids="+UpdateThreads;
    }

    public sealed record Window(int Index,double Seconds,SiteKind Site,uint Thread,long Calls,string Relation,string UpdateThreads)
    {
        public string Row=>RowTag+"\twindow\t"+Index.ToString(CultureInfo.InvariantCulture)+"\t"+Label(Site)+"\ttid="+Thread.ToString(CultureInfo.InvariantCulture)
            +"\tcalls="+Calls.ToString(CultureInfo.InvariantCulture)+"\tseconds="+Seconds.ToString("F1",CultureInfo.InvariantCulture)
            +"\tsameAsUpdate="+Relation+"\tupdateTids="+UpdateThreads;
    }

    /// <summary>Flow names are native identifiers (letters, digits, '_', ' '); anything else is replaced so a row stays one TSV line.</summary>
    public static string Clean(string? flow)
    {
        if(string.IsNullOrEmpty(flow))return "-";
        var text=new StringBuilder(Math.Min(flow.Length,64));
        foreach(var c in flow.Take(64))text.Append(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_'?c:'_');
        return text.ToString();
    }
}
