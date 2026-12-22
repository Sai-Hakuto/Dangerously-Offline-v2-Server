using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The per-system key the server hands the client (PUT commander/hyperspace <c>systemKey</c>, survey/info/lite, RPC46 tokens, the
/// savegame's current-system key). EVIDENCE (research authored-bodies-334925.md section 10.14): the client passes it into the
/// StellarForge level-2 generation job (job+0xA0, generator +0x3A0); official keys are fixed per system (Deciat 7759965156974288827 in
/// three sessions) and pass the client rule ((key &gt;&gt; 51) &amp; 0x1FF0) == ((key ^ address) &amp; 0x1FF0); ours were address ^ 1.
/// Opt-in <see cref="Variable"/> = path of an <c>edo-system-keys/1</c> file ({"format", "keys": {"&lt;address&gt;": entry}}), private, outside Git.
/// An entry is a key string (source "captured": the owner's official captures) or an object {"key": "&lt;key&gt;", "source": "captured" |
/// "client-pack"} (a missing source is "captured"). "client-pack" keys come from the client's own star catalogue
/// (testing_tools/client-data/extract_system_keys.py): 734 of them matched the captured table, 0 conflicts, but none was flown yet. An older
/// build counts such objects as rejected and serves the captured keys only. Absent, unreadable or a key that fails the rule: address ^ 1.
/// <para>Two questions, two answers. SENT: every table key is served (<see cref="For"/>, <see cref="Text"/>, <see cref="HasKey"/>); discoveries
/// lines learned under a pack key are tagged with that key ("pack:&lt;hash&gt;", <see cref="Generation"/>) and read only while it is served. PROOF: only a key that proves the client's body tree is the pack's (<see cref="HasOfficial"/>,
/// <see cref="TreeProven"/>): a captured key, or a client-pack key while <see cref="PackTrustedVariable"/>=1 (POLICY, off until an owner test
/// compares the journal Scan bodies of pack-keyed systems with the body pack). Consumers that trust the pack placements, credit bodies or book
/// frames on the assumed tree ask the PROOF side.</para>
/// </summary>
public static class NativeSystemKeys
{
    public const string Variable="EDO_SYSTEM_KEYS";
    /// <summary>1: client-pack keys also prove the body tree (<see cref="HasOfficial"/>). Anything else: they are sent only.</summary>
    public const string PackTrustedVariable="EDO_SYSTEM_KEYS_PACK_TRUSTED";
    public const string Format="edo-system-keys/1";
    public const string CapturedSource="captured",ClientPackSource="client-pack";

    /// <summary>A loaded table: every valid key, and the addresses whose key came from the client pack.</summary>
    internal sealed record Table(IReadOnlyDictionary<ulong,ulong> Keys,IReadOnlySet<ulong> Pack)
    {
        public static readonly Table Empty=new(new Dictionary<ulong,ulong>(),new HashSet<ulong>());
        /// <summary>True when the key of <paramref name="system"/> proves the client's body tree (captured, or pack while trusted).</summary>
        public bool Proves(ulong system,bool packTrusted)=>Keys.ContainsKey(system)&&(packTrusted||!Pack.Contains(system));
    }

    private static readonly Lazy<Table> table=new(()=>LoadTable(Environment.GetEnvironmentVariable(Variable)));
    private static readonly AsyncLocal<Table?> scoped=new();
    /// <summary>The table in force: a test scope (<see cref="Scope"/>), else the process one (env <see cref="Variable"/>, read once).</summary>
    private static Table Served=>scoped.Value??table.Value;
    /// <summary>Test seam: <paramref name="keys"/> is the key table for this async flow until the returned scope is disposed (as SurfaceCut.Scope).</summary>
    internal static IDisposable Scope(Table keys)
    {
        var previous=scoped.Value;scoped.Value=keys;
        return new Restore(()=>scoped.Value=previous);
    }
    private sealed class Restore(Action action):IDisposable{public void Dispose()=>action();}
    private static readonly Lazy<bool> packTrusted=new(()=>Environment.GetEnvironmentVariable(PackTrustedVariable)=="1");
    private static IReadOnlyDictionary<ulong,ulong> official=>Served.Keys;

    /// <summary>The key for <paramref name="system"/>: the table's key (any source) when it has one, else the pinned pair address ^ 1.</summary>
    public static ulong For(ulong system)=>official.TryGetValue(system,out var key)?key:Fallback(system);
    public static ulong Fallback(ulong system)=>system^1UL;
    /// <summary>SENT: true when the opt-in table has a key of <paramref name="system"/> of any source (it is served with it, <see cref="For"/>).</summary>
    public static bool HasKey(ulong system)=>official.ContainsKey(system);
    /// <summary>A short hash of the keyed system set (which systems have a key, not the keys): caches built from the key-dependent surface cut
    /// (Economy.SurfaceCut, the route index) carry it, so a new table gives a new cache.</summary>
    public static string TableIdentity=>tableIdentity.Value;
    private static readonly Lazy<string> tableIdentity=new(()=>
    {
        var bytes=new byte[official.Count*8];var at=0;
        foreach(var system in official.Keys.Order()){System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at),system);at+=8;}
        return "k"+Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
    });
    /// <summary>
    /// PROOF: true when the system is served with a key that proves the client's body tree is the pack's: a captured official key, or a
    /// client-pack key while <see cref="PackTrustedVariable"/>=1. A pack key that is not trusted is still sent (<see cref="HasKey"/>).
    /// </summary>
    public static bool HasOfficial(ulong system)=>Served.Proves(system,packTrusted.Value);
    /// <summary>True when the key of <paramref name="system"/> came from the client pack (sent; a tree proof only while trusted).</summary>
    public static bool FromClientPack(ulong system)=>Served.Pack.Contains(system);

    /// <summary>Line tag prefix of a client-pack key generation ("pack:" + <see cref="KeyHash"/>) and of a key the table does not hold ("key:").</summary>
    public const string PackGenerationPrefix="pack:",ForeignGenerationPrefix="key:";
    /// <summary>A short, stable hash of a key (8 hex digits of SHA-256 over its decimal text): binds a discoveries line to the key it was learned
    /// under without writing the private key into the workspace files.</summary>
    public static string KeyHash(ulong key)
    {
        // Read once per discoveries line of a keyed system: memoised (bounded; the table holds about 11,000 keys).
        if(hashes.TryGetValue(key,out var known))return known;
        var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(key.ToString(CultureInfo.InvariantCulture))))[..8];
        if(hashes.Count<1<<16)hashes.TryAdd(key,hash);
        return hash;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,string> hashes=new();

    /// <summary>
    /// The key the table serves for <paramref name="system"/> now, as the galaxy store reads discoveries lines (<see cref="Galaxy.SystemKeyState"/>):
    /// "fallback" without a key, "official" for a captured key, "pack:&lt;hash&gt;" for a client-pack key; with the served key's hash.
    /// </summary>
    public static Galaxy.SystemKeyState KeyState(ulong system)=>KeyState(system,Served);
    internal static Galaxy.SystemKeyState KeyState(ulong system,Table keys)
    {
        if(!keys.Keys.TryGetValue(system,out var key))return new(Galaxy.GalaxyOverlay.FallbackGeneration,null);
        var hash=KeyHash(key);
        return new(keys.Pack.Contains(system)?PackGenerationPrefix+hash:Galaxy.GalaxyOverlay.OfficialGeneration,hash);
    }

    /// <summary>
    /// The current-system key a save should carry: the table's key when it has one for <paramref name="system"/> (a save written before
    /// the key was known holds address ^ 1, and the client would generate the fallback tree at login while every other path sends the table's
    /// key), else <paramref name="saved"/> unchanged (an imported official key, or the pinned pair). A client-pack key never replaces a saved
    /// valid key other than the fallback pair (an imported official key outranks an unverified pack key).
    /// </summary>
    public static string CurrentKey(ulong system,string saved)=>CurrentKey(system,saved,Served);
    internal static string CurrentKey(ulong system,string saved,IReadOnlyDictionary<ulong,ulong> keys)=>CurrentKey(system,saved,Captured(keys));
    internal static string CurrentKey(ulong system,string saved,Table keys)
    {
        if(!keys.Keys.TryGetValue(system,out var key)||!Accepted(system,key))return saved;
        if(keys.Pack.Contains(system)&&ulong.TryParse(saved,NumberStyles.None,CultureInfo.InvariantCulture,out var kept)&&kept!=Fallback(system)
            &&Accepted(system,kept))return saved;
        return key.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The systemKey generation the client ran <paramref name="system"/> under (development, GAL-25: the "kg" member of new discoveries
    /// lines), from the key actually sent: the save's key for the current system, else <see cref="For"/>. "fallback" for address ^ 1,
    /// "official" for the table's captured key, "pack:&lt;hash&gt;" for the table's client-pack key (bound to that key: the line is read only while
    /// the same key is served), "key:&lt;hash&gt;" for any other key (an imported official key the table lacks, or a pack key the table no longer
    /// holds after a rollback): such lines are never read as evidence. Not a tree proof by itself: see <see cref="TreeProven"/>.
    /// </summary>
    public static string Generation(ulong system,ulong currentSystem,string? currentKey)=>Generation(system,currentSystem,currentKey,Served);
    internal static string Generation(ulong system,ulong currentSystem,string? currentKey,IReadOnlyDictionary<ulong,ulong> keys)
        =>Generation(system,currentSystem,currentKey,Captured(keys));
    internal static string Generation(ulong system,ulong currentSystem,string? currentKey,Table keys)
    {
        ulong sent;
        if(system==currentSystem&&ulong.TryParse(currentKey,NumberStyles.None,CultureInfo.InvariantCulture,out var saved))sent=saved;
        else sent=keys.Keys.TryGetValue(system,out var served)&&Accepted(system,served)?served:Fallback(system);
        if(sent==Fallback(system))return Galaxy.GalaxyOverlay.FallbackGeneration;
        if(!keys.Keys.TryGetValue(system,out var key)||key!=sent)return ForeignGenerationPrefix+KeyHash(sent);
        return keys.Pack.Contains(system)?PackGenerationPrefix+KeyHash(sent):Galaxy.GalaxyOverlay.OfficialGeneration;
    }

    /// <summary>
    /// PROOF for a journal of <paramref name="system"/>: the client ran it under the table's key (<see cref="Generation"/> equals the served
    /// <see cref="KeyState"/>) and that key proves the body tree (<see cref="Table.Proves"/>: captured, or client-pack while trusted). The honk
    /// reveal credits the pack's bodies (dense rule) only then.
    /// </summary>
    public static bool TreeProven(ulong system,ulong currentSystem,string? currentKey)=>TreeProven(system,currentSystem,currentKey,Served,packTrusted.Value);
    internal static bool TreeProven(ulong system,ulong currentSystem,string? currentKey,Table keys,bool trustPack)
        =>keys.Proves(system,trustPack)&&Generation(system,currentSystem,currentKey,keys)==KeyState(system,keys).Generation;

    /// <summary>
    /// Moves the save's current-system key to the table's one (<see cref="CurrentKey"/>), so the login savegame, hyperspace retries, carrier
    /// and taxi replies all send the key the galaxy store assumes (development: a keyed system trusts the pack placements from entry).
    /// The host runs it in the login transaction only: mid-session the client already generated the current system under the key it was sent.
    /// The key passes the save's pinned pair check (<see cref="Accepted"/> is the same rule). Returns true when the save changed (logged once
    /// per change).
    /// </summary>
    internal static bool MigrateSave(AccountState account)=>MigrateSave(account,Served);
    internal static bool MigrateSave(AccountState account,IReadOnlyDictionary<ulong,ulong> keys)=>MigrateSave(account,Captured(keys));
    internal static bool MigrateSave(AccountState account,Table keys)
    {
        if(account.NativeSave is not {} save)return false;
        var key=CurrentKey(save.Profile.CurrentSystem,save.Profile.CurrentSystemKey,keys);
        if(key==save.Profile.CurrentSystemKey)return false;
        account.NativeSave=save with{Profile=save.Profile with{CurrentSystemKey=key}};
        OfflineDiagnostics.Current?.Write("info","data.authority","system-keys.save.migrated",
            "The save's current-system key was not the table's one; it now carries the table's key (opt-in table).",
            new Dictionary<string,string?>{["system"]=save.Profile.CurrentSystem.ToString(CultureInfo.InvariantCulture),
                ["clientPack"]=keys.Pack.Contains(save.Profile.CurrentSystem).ToString(),["label"]="EVIDENCE"});
        return true;
    }
    /// <summary>A table of captured keys only (the dictionary overloads of tests and callers without sources).</summary>
    private static Table Captured(IReadOnlyDictionary<ulong,ulong> keys)=>new(keys,new HashSet<ulong>());
    public static string Text(ulong system)=>For(system).ToString(CultureInfo.InvariantCulture);
    /// <summary>The client's acceptance rule (3989E80 / 3CDCE30).</summary>
    public static bool Accepted(ulong system,ulong key)=>key!=system&&((key>>51)&0x1FF0UL)==((key^system)&0x1FF0UL);
    /// <summary>Every loaded key, any source.</summary>
    public static int OfficialCount=>official.Count;

    /// <summary>Every valid key of the file (any source); see <see cref="LoadTable"/>.</summary>
    internal static IReadOnlyDictionary<ulong,ulong> Load(string? path)=>LoadTable(path).Keys;

    /// <summary>
    /// Reads an <see cref="Format"/> file. An entry that is neither a key string nor a {"key", "source"} object of a known source, or whose key
    /// fails <see cref="Accepted"/>, is rejected. The same address twice (a hand-merged file): a captured key wins over a client-pack key,
    /// otherwise the later entry wins as before; a different key is counted as a conflict (counts only, never keys in the log).
    /// </summary>
    internal static Table LoadTable(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return Table.Empty;
        var keys=new Dictionary<ulong,ulong>();var pack=new HashSet<ulong>();
        try
        {
            using var document=JsonDocument.Parse(File.ReadAllBytes(path));
            var root=document.RootElement;
            if(!root.TryGetProperty("format",out var format)||format.GetString()!=Format||!root.TryGetProperty("keys",out var entries)
                ||entries.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Not an "+Format+" file.");
            int rejected=0,conflicts=0;
            foreach(var entry in entries.EnumerateObject())
            {
                if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var system)
                    ||Entry(entry.Value) is not {} parsed||!Accepted(system,parsed.Key)){rejected++;continue;}
                var (key,fromPack)=parsed;
                if(keys.TryGetValue(system,out var known))
                {
                    if(known!=key)conflicts++;
                    if(fromPack&&!pack.Contains(system))continue;   // a captured key already holds the address: it wins
                }
                keys[system]=key;
                if(fromPack)pack.Add(system);else pack.Remove(system);
            }
            OfflineDiagnostics.Current?.Write("info","data.authority","system-keys.loaded","Official per-system keys loaded (opt-in).",
                new Dictionary<string,string?>{["keys"]=keys.Count.ToString(CultureInfo.InvariantCulture),
                    ["clientPack"]=pack.Count.ToString(CultureInfo.InvariantCulture),["rejected"]=rejected.ToString(CultureInfo.InvariantCulture),
                    ["conflicts"]=conflicts.ToString(CultureInfo.InvariantCulture)});
        }
        // InvalidOperationException: a root or member of another JSON kind (an array root, a numeric format). Since development the
        // galaxy store asks the table on every mapping, so a malformed file must leave it empty, never fault the Lazy.
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","system-keys.unavailable","Official per-system keys not loaded; address^1 is used.",exception:error);
            return Table.Empty;
        }
        return new Table(keys,pack);
    }

    /// <summary>(key, from the client pack) of one entry; null when it is not an entry of the format.</summary>
    private static (ulong Key,bool FromPack)? Entry(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.String)
            return ulong.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var plain)?(plain,false):null;
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("key",out var keyText)||keyText.ValueKind!=JsonValueKind.String
            ||!ulong.TryParse(keyText.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var key))return null;
        if(!value.TryGetProperty("source",out var source))return (key,false);
        if(source.ValueKind!=JsonValueKind.String)return null;
        return source.GetString() switch{CapturedSource=>(key,false),ClientPackSource=>(key,true),_=>null};
    }
}
