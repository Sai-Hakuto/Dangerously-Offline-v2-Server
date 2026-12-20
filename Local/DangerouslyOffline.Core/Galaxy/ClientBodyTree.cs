using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>A body the client named in a journal event (Location, FSDJump, CarrierJump, SupercruiseExit, ApproachBody, Touchdown, Liftoff,
/// LeaveBody, Embark/Disembark on a planet, ApproachSettlement, FSSBodySignals, SAASignalsFound, SAAScanComplete): its journal Body/BodyName and
/// BodyType ("Star", "Planet", "PlanetaryRing", "StellarRing", "Station", "Null").</summary>
public readonly record struct ClientBodyName(string Name,string Type);

/// <summary>
/// What the client told us about one system's tree beyond its Scan records (current epoch, GALAXY-STORE.md section 11): the body count of
/// NavBeaconScan (NumBodies), of FSSDiscoveryScan / FSSAllBodiesFound (BodyCount / Count), named location bodies and the newest client line.
/// </summary>
public sealed record ClientTreeFacts
{
    public static readonly ClientTreeFacts Empty=new();
    /// <summary>Re-learn generation (0 = the first tree learned; each fingerprint change starts the next one).</summary>
    public int Epoch{get;init;}
    /// <summary>NavBeaconScan NumBodies (EVIDENCE Leesti: 27 = 30 client records minus 3 barycentres).</summary>
    public int? NumBodies{get;init;}
    /// <summary>FSSDiscoveryScan BodyCount (completeness only; FSSAllBodiesFound sets <see cref="AllFound"/>).</summary>
    public int? FssBodyCount{get;init;}
    /// <summary>FSSAllBodiesFound was seen in this epoch.</summary>
    public bool AllFound{get;init;}
    /// <summary>Bodies named by location events (stations excluded: they are not part of the natural tree).</summary>
    public IReadOnlyDictionary<uint,ClientBodyName> Named{get;init;}=new Dictionary<uint,ClientBodyName>();
    /// <summary>Body indices the client reported as stations (George Lucas = 47 in Leesti); never placement targets, not in the client max.</summary>
    public IReadOnlyDictionary<uint,string> Stations{get;init;}=new Dictionary<uint,string>();
    /// <summary>Unix seconds of the newest client line of this epoch (body scans and facts); 0 unknown.</summary>
    public long Stamp{get;init;}
    /// <summary>Unix seconds of the record that started this epoch (0 for epoch 0): an older record belongs to an earlier tree (a re-sent old
    /// journal, a co-op friend's file) and is neither applied nor a reset basis.</summary>
    public long EpochStart{get;init;}
}

/// <summary>
/// How the server's dump body indices relate to the client's own tree for one system (GALAXY-STORE.md section 11, "Confirmed bodies"):
/// Unknown = nothing learned, not hand-authored (1:1, as before); Identity = consistent with the dump (1:1): a procedural system, or a
/// hand-authored system whose client tree is complete and consistent; Partial = hand-authored, tree not learned yet (incomplete, no
/// contradiction; also nothing learned at all): only bodies the client confirmed by name are served (EVIDENCE Wolf 397: the client tree is a
/// hybrid, only the proper-named bodies are authored, so a dump index is a guess); Mapped = the client tree contradicts the dump (every
/// placement is remapped; while the tree is incomplete only by name, <see cref="ClientBodyMap.Provisional"/>). Only with the opt-in gate
/// (<see cref="GalaxyStore.GateAuthored"/>, non-Odyssey client): Withheld = hand-authored and nothing learned yet (body-bound objects are not
/// served), and the former Partial/Identity fast paths (witness, beacon).
/// </summary>
public enum ClientTreeState{Unknown,Identity,Partial,Mapped,Withheld}

/// <summary>What a placement needs from its body: a surface (landable planet), an orbital parent (star or planet) or the arrival star.</summary>
public enum BodyPurpose{Surface,Orbital,Star}

/// <summary>Where a dump body lands in the client tree: the client index (null = not served), the rule that chose it and its label.</summary>
/// <param name="Rule">identity, name, class (a sibling under the name-matched parent), class-window (same class within the distance window, no
/// parent anchor), substituted, substitute-withheld / class-withheld (a surface object whose own body is missing, in a system served without a
/// table key, or in a keyed system without any landable client body: not served), withheld, pending (not confirmed by the client yet), unlandable
/// (the target is a star, ring, belt, barycentre, gas giant or known as not landable: a surface object is never placed there), unmatched.</param>
/// <param name="Label">EVIDENCE (client journal name or a consistent tree), INFERENCE (class/distance, or any choice on an incomplete tree), POLICY.</param>
public readonly record struct BodyResolution(uint? ClientId,string Rule,string Label)
{
    /// <summary>The keyed surface substitute's route (<see cref="ClientBodyMap.Apply"/>, owner 2026-12-04): "class-window" (same class within the
    /// distance window), "same-class" (same class, nearest by ls), "any-landable" (any landable body, nearest by ls), "no-space" (withheld: no free
    /// spot on the chosen body); null otherwise.</summary>
    public string? Route{get;init;}
}

/// <summary>
/// The dump → client body mapping of one system (GALAXY-STORE.md section 11). Pure: built from the dump bodies (body pack + its overlay +
/// official lines), extra dump names (sidecar sites, station pack), the client tree (workspace journal Scans of the current epoch) and its facts.
/// EVIDENCE (authored-bodies-334925.md): the offline client builds its own tree for hand-authored systems (Leesti: ELW at 5 instead of 11,
/// Leesti 4 at 30 instead of 13, dump body 9 "Leesti 1 a" is a client barycentre); ordinary procedural systems agree 1:1.
/// Rules (POLICY unless noted): a placement is served on the client body with the same name and kind (EVIDENCE: the client's own name), else the
/// same class nearest in distance from arrival (a sibling under the remapped parent, else within max(10 ls, 5 %): INFERENCE), else — the dump body
/// has no counterpart — a substitute (surface: the nearest landable rocky body; orbital: the nearest star or planet). A client barycentre is never
/// chosen; a surface target must not be known as non-landable. Radii come from the client body (the arrival pose sits on the client sphere).
/// Surface placements on another body than their own (<see cref="Apply"/>): served in a keyed system (<see cref="Keyed"/>, owner 2026-12-04, on the
/// best landable client body, <see cref="KeyedSurface"/>), withheld without a key (TEST 2026-11-18 Herfang rule).
/// </summary>
public sealed class ClientBodyMap
{
    private enum Kind{Unknown,Star,Planet,Belt,Barycentre,Ring}
    private sealed record Body(uint Id,string? Name,Kind Kind,string? Class,double? Distance,bool? Landable,double? Radius,IReadOnlyList<GalaxyParent>? Parents,
        IReadOnlyList<GalaxyRing>? Rings,bool Scanned);
    /// <summary>Distance window of the class fallback without a remapped parent: max(10 ls, 5 % of the distance), the sidecar's nearest-body rule.</summary>
    public const double WindowLs=10,WindowShare=0.05;
    /// <summary>Surface substitutes are taken from these classes first (the "rocky" bodies a settlement layout is built for).</summary>
    public static readonly IReadOnlySet<string> RockyClasses=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {"Rocky body","High metal content body","Metal rich body","Rocky ice body"};

    private readonly Dictionary<uint,Body> client,dump;
    public ulong Address{get;}
    public ClientTreeState State{get;}
    /// <summary>The client tree is complete (NavBeaconScan NumBodies / FSS count reached, or FSSAllBodiesFound).</summary>
    public bool Complete{get;}
    /// <summary>
    /// The tree is complete by a body count the client gave (NavBeaconScan NumBodies reached by the scanned natural bodies, or the FSSDiscoveryScan
    /// BodyCount reached by the scanned stars and planets): a stronger proof than <see cref="Complete"/>, which FSSAllBodiesFound alone also sets
    /// (its Scan lines may arrive later). The fallback-key remap freezes a body set only on this (UnkeyedSurface: the first set is kept for good).
    /// </summary>
    public bool CountComplete{get;private init;}
    /// <summary>Hand-authored risk (INFERENCE, see <see cref="AuthoredRisk"/>); a re-learn alone never sets it.</summary>
    public bool Authored{get;}
    public int Conflicts{get;}
    public int Epoch{get;}
    /// <summary>Count of client bodies, the NumBodies hint and a hash of the first named bodies (id, name, class); diagnostics.</summary>
    public string Fingerprint{get;}
    /// <summary>The newest client line (unix seconds); the document's lastChanged floor when the mapping matters (<see cref="SystemBodySites.ClientTreeStamp"/>).</summary>
    public long Stamp{get;}
    /// <summary>Highest natural client body index (scans, barycentres, named bodies; stations excluded); null when nothing is known.</summary>
    public uint? ClientMax{get;}
    /// <summary>
    /// INFERENCE (fast path to Identity): the client named a witness body — a dump body that makes the system hand-authored (<see cref="AuthoredRisk"/>:
    /// the ELW "Leesti" at 11, "Founders World") — at the dump index with the same name and a compatible kind and class. A procedural client
    /// tree cannot reproduce a hand-authored name at the authored index, so a consistent tree with a witness is the authored tree.
    /// </summary>
    public bool Witnessed{get;}
    /// <summary>The client scanned the system's nav beacon in this epoch (NavBeaconScan).</summary>
    public bool Beacon{get;private init;}
    /// <summary>
    /// POLICY (maintainer, 2026-11-02, branch development): the client tree is not learned yet (incomplete) and the dump frame cannot be
    /// trusted (hand-authored, or the tree already contradicts the dump): a placement is served only on a body the client confirmed by name
    /// (<see cref="Resolve"/>: never class, substitute or a guessed index). True in Partial and in an incomplete Mapped tree.
    /// </summary>
    public bool Provisional{get;private init;}
    /// <summary>The system name the mapping was built with (proper-name rule, <see cref="AuthoredRisk"/>); null when unknown.</summary>
    public string? SystemName{get;private init;}
    /// <summary>
    /// The system is served with an official per-system key that proves the tree (<see cref="NativeSystemKeys.HasOfficial"/>, opt-in
    /// EDO_SYSTEM_KEYS: a captured key, or a client-pack key only while EDO_SYSTEM_KEYS_PACK_TRUSTED=1). EVIDENCE (research
    /// authored-bodies-334925.md 10.14; live Deciat 40/40 and Leesti 16/16 bodies, 0 conflicts): the key seeds the client's StellarForge
    /// generation, so with the official key the client's tree is the official one and the pack's (Spansh, official) body ids are the client's.
    /// </summary>
    public bool OfficialKey{get;private init;}
    /// <summary>
    /// The system is served with any table key (captured, client-pack, generated or fallback-derived: <see cref="GalaxyStore.KeyStateOf"/> generation
    /// other than "fallback", the address^1 pair). POLICY (owner 2026-12-04: «если у нас есть хоть какой-то ключ — логично что мы можем ставить; если
    /// нет ключа — правило сохраняется»): in a keyed system a surface placement whose own body has no client counterpart is served on the best
    /// landable client body (<see cref="KeyedSurface"/>) instead of being withheld; EVIDENCE (2026-11-28, owner Colonia 2026-12-04): the client
    /// builds a base on its own ground and flattens the terrain under every served site, so a settlement on another body stands fine. Without a key
    /// the Herfang rule (other-body-withheld) and the no-key rule (no surface settlements, owner 2026-11-29) stay.
    /// </summary>
    public bool Keyed{get;private init;}
    /// <summary>The current epoch's client Scan records the mapping was built from (journal Scan physics: radius, mass, orbit, rings, parents);
    /// Galaxy.UnkeyedStationPlanets picks the planets a fallback-key station orbits from them.</summary>
    public IReadOnlyList<GalaxyBody> ClientScans{get;private init;}=[];
    /// <summary>Relative radius tolerance of a captured surface pose kept on a client body (<see cref="SameBody"/>): the pose's distance from the
    /// body centre is the official radius plus terrain, so another radius puts it inside the body or in the air (EVIDENCE Wolf 397: client
    /// "Wolf 397 2" 6,466 km vs Spansh 5,125 km).</summary>
    public const double PoseRadiusTolerance=0.01;

    private ClientBodyMap(ulong address,Dictionary<uint,Body> client,Dictionary<uint,Body> dump,ClientTreeState state,bool complete,bool authored,int conflicts,int epoch,
        string fingerprint,long stamp,uint? max,bool witnessed)
    {
        Address=address;this.client=client;this.dump=dump;State=state;Complete=complete;Authored=authored;Conflicts=conflicts;Epoch=epoch;
        Fingerprint=fingerprint;Stamp=stamp;ClientMax=max;Witnessed=witnessed;
    }

    /// <summary>
    /// A hand-authored system whose mapping is not computed yet (the replication path may not read a shard) under the opt-in gate
    /// (<see cref="GalaxyStore.GateAuthored"/>): Withheld until it is computed off that path (<see cref="GalaxyStore.PostGenerationMap"/>).
    /// </summary>
    public static ClientBodyMap Pending(ulong address)=>new(address,new(),new(),ClientTreeState.Withheld,false,true,0,0,"0/?/pending",0,null,false);

    /// <summary>True when a placement can change at all (the mapping is not 1:1, or a hand-authored system's serving depends on the client tree).</summary>
    public bool Matters=>State is ClientTreeState.Mapped or ClientTreeState.Partial or ClientTreeState.Withheld||State==ClientTreeState.Identity&&Authored;

    /// <summary>Builds the mapping. <paramref name="dumpNames"/>: extra dump-frame names by index (sidecar sites, station pack) for indices the
    /// body pack lacks. <paramref name="clientBodies"/>: the current epoch's client Scan records. <paramref name="gateAuthored"/>: opt-in former
    /// policy for a non-Odyssey client (hand-authored systems Withheld until the client tree is learned, Partial while it is incomplete).</summary>
    /// <param name="officialKey">The system is served with its official key (<see cref="OfficialKey"/>): without a contradiction the dump frame is
    /// the client frame from the start (Identity, EVIDENCE), complete or not.</param>
    /// <param name="keyed">The system is served with any table key (<see cref="Keyed"/>): surface placements are substituted, not withheld.</param>
    public static ClientBodyMap Build(ulong address,string? systemName,IReadOnlyList<GalaxyBody> dumpBodies,IReadOnlyDictionary<uint,string>? dumpNames,
        IReadOnlyList<GalaxyBody> clientBodies,ClientTreeFacts? facts,bool gateAuthored=false,bool officialKey=false,bool keyed=false)
    {
        facts??=ClientTreeFacts.Empty;
        var dump=dumpBodies.ToDictionary(b=>b.BodyId,From);
        foreach(var (id,name) in dumpNames??new Dictionary<uint,string>())
            if(name.Length>0&&(!dump.TryGetValue(id,out var known)||known.Name is null))
                dump[id]=known is null?new Body(id,name,Kind.Unknown,null,null,null,null,null,null,false):known with{Name=name};
        var client=clientBodies.ToDictionary(b=>b.BodyId,From);
        foreach(var (id,label) in facts.Named)
        {
            var kind=KindOf(label.Type);
            if(client.TryGetValue(id,out var scanned)){if(scanned.Name is null&&label.Name.Length>0)client[id]=scanned with{Name=label.Name};}
            else client[id]=new Body(id,label.Name.Length>0?label.Name:null,kind,null,null,null,null,null,null,false);
        }
        foreach(var id in facts.Stations.Keys)if(client.TryGetValue(id,out var station)&&!station.Scanned)client.Remove(id);   // a scanned body wins
        // Contradictions: both sides know a value and they differ (a missing name is not a contradiction).
        var conflicts=0;
        foreach(var c in client.Values)
        {
            if(dump.TryGetValue(c.Id,out var d))
            {
                if(c.Name is {} cn&&d.Name is {} dn&&!Same(cn,dn))conflicts++;
                else if(c.Kind!=Kind.Unknown&&d.Kind!=Kind.Unknown&&c.Kind!=d.Kind)conflicts++;
                else if(c.Class is {} cc&&d.Class is {} dc&&!Same(cc,dc))conflicts++;
            }
            if(c.Name is {} name&&dump.Values.Any(other=>other.Id!=c.Id&&other.Name is {} on&&Same(on,name)&&Compatible(c.Kind,other.Kind)))conflicts++;
        }
        var scannedNatural=client.Values.Count(b=>b.Scanned&&b.Kind!=Kind.Barycentre);
        var starsAndPlanets=client.Values.Count(b=>b.Scanned&&b.Kind is Kind.Star or Kind.Planet);
        // FSSAllBodiesFound counts only with scans behind it (a fact whose scan lines were refused or not uploaded proves no tree).
        var counted=facts.NumBodies is >0 and var n&&scannedNatural>=n||facts.FssBodyCount is >0 and var f&&starsAndPlanets>=f;
        var complete=facts.AllFound&&scannedNatural>0||counted;
        // A re-learn (epoch > 0) alone does not make a system hand-authored: a procedural system stays 1:1 after any reset.
        var witnesses=dump.Values.Where(b=>Witness(systemName,b.Name,b.Kind==Kind.Star)).ToArray();
        var authored=witnesses.Length>0;
        var witnessed=witnesses.Any(w=>client.TryGetValue(w.Id,out var c)&&c.Name is {} cn&&Same(cn,w.Name!)&&c.Kind!=Kind.Barycentre&&Compatible(c.Kind,w.Kind)
            &&!(c.Class is {} cc&&w.Class is {} wc&&!Same(cc,wc)));
        var beacon=facts.NumBodies is not null;
        ClientTreeState state;bool provisional;
        if(gateAuthored)
        {
            // Opt-in former gate (a client that still builds authored systems procedurally, GalaxyStore.GateAuthored): Withheld until the tree
            // is learned, Partial while incomplete, a witness or a beacon scan confirms the authored tree at once.
            var gate=authored&&!beacon;
            state=client.Count==0?(gate?ClientTreeState.Withheld:authored||beacon?ClientTreeState.Identity:ClientTreeState.Unknown)
                :conflicts>0?ClientTreeState.Mapped:gate&&!complete&&!witnessed?ClientTreeState.Partial:ClientTreeState.Identity;
            provisional=state==ClientTreeState.Partial;
        }
        else
        {
            // POLICY (maintainer, 2026-11-02, development; replaces "a hand-authored system starts Identity"): EVIDENCE Wolf 397 (journal
            // NavBeaconScan, 19 records): the client tree of a hand-authored system is a hybrid — the proper-named bodies (Rhodius, Trus Madi) are
            // authored with Spansh's physics, the rest is generated by the client, so indices shift (Trus Madi: client 6, Spansh 7) and planets
            // differ. A dump index is therefore a guess until the tree is learned (complete): until then only bodies the client named are served.
            // A witness or a beacon fact alone is no longer a shortcut (a hybrid tree can put one authored name at the dump index). Procedural
            // systems keep 1:1 (EVIDENCE: ordinary procedural systems agree), until a contradiction (Mapped, name-only while incomplete).
            // POLICY (maintainer, 2026-11-03, development): a system served with its official key renders the official tree (EVIDENCE, see
            // OfficialKey), so the confirmed-bodies gate does not apply: Identity from the start (surface sites placed on entry; the landability
            // rule still withholds a site on a body known as not landable). A contradiction still wins (Mapped, the client's own tree: the poses
            // follow the body the client renders) and is logged (galaxy.clienttree.keyed-conflict): with the official key it is unexpected (a
            // tree recorded under another key, a pack error).
            state=conflicts>0?ClientTreeState.Mapped:officialKey?ClientTreeState.Identity:authored&&!complete?ClientTreeState.Partial
                :client.Count==0&&!authored&&!beacon?ClientTreeState.Unknown:ClientTreeState.Identity;
            provisional=!complete&&(state==ClientTreeState.Partial||state==ClientTreeState.Mapped);
        }
        var named=client.Values.Where(b=>b.Name is not null).OrderBy(b=>b.Id).Take(4).Select(b=>$"{b.Id}:{b.Name}:{b.Class}");
        var hash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|",named))))[..8];
        var fingerprint=$"{client.Count}/{facts.NumBodies?.ToString(CultureInfo.InvariantCulture)??"?"}/{hash}";
        uint? max=client.Count==0?null:client.Keys.Max();
        return new(address,client,dump,state,complete,authored,conflicts,facts.Epoch,fingerprint,facts.Stamp,max,witnessed){Beacon=beacon,Provisional=provisional,CountComplete=counted,
            SystemName=systemName,OfficialKey=officialKey,Keyed=keyed,ClientScans=clientBodies};
    }

    /// <summary>
    /// INFERENCE (hand-authored risk, kept narrow): a non-star body named exactly like its system (the Leesti ELW "Leesti"), or a body with a
    /// proper name — not "&lt;system&gt; …" and without any digit, like "Founders World", "Earth" (procedural designations always carry a number;
    /// a procedural system's single star alone has the bare system name). False without a system name.
    /// </summary>
    public static bool AuthoredRisk(string? systemName,IEnumerable<(string? Name,bool Star)> bodies)=>bodies.Any(b=>Witness(systemName,b.Name,b.Star));

    /// <summary>One body that makes a system hand-authored (<see cref="AuthoredRisk"/>).</summary>
    private static bool Witness(string? systemName,string? name,bool star)
    {
        if(string.IsNullOrWhiteSpace(systemName)||string.IsNullOrWhiteSpace(name))return false;
        var system=systemName.Trim();var trimmed=name.Trim();
        if(Same(trimmed,system))return !star;
        return !trimmed.StartsWith(system+" ",StringComparison.OrdinalIgnoreCase)&&!trimmed.Any(char.IsAsciiDigit);
    }

    /// <summary>Client facts of a body index (for carrier and exploration lookups): name, radius, landable; null when the client does not know it.</summary>
    public (string? Name,double? Radius,bool? Landable,bool Barycentre)? Client(uint id)=>client.TryGetValue(id,out var b)?(b.Name,b.Radius,b.Landable,b.Kind==Kind.Barycentre):null;

    /// <summary>The dump (pack) name of a body index; null when the dump does not name it (diagnostics).</summary>
    public string? Dump(uint id)=>dump.TryGetValue(id,out var b)?b.Name:null;

    /// <summary>The client's own arrival star (a scanned star at distance 0, lowest index) with its type and radius; null when not scanned
    /// (Galaxy.UnkeyedStations anchor).</summary>
    public GalaxyBody? ClientArrivalStar()=>client.Values.Where(c=>c.Scanned&&c.Kind==Kind.Star&&c.Distance==0).OrderBy(c=>c.Id).FirstOrDefault() is {} star
        ?new GalaxyBody(star.Id){BodyName=star.Name,BodyType="Star",StarType=star.Class,Radius=star.Radius,DistanceFromArrivalLS=0}:null;

    /// <summary>Where the dump body <paramref name="dumpId"/> is served. <paramref name="distanceHint"/>: the placed object's distance from arrival
    /// (the market's), used when the dump body has none. <paramref name="nameHint"/>: the dump name a placement carries (sidecar BodyName).</summary>
    public BodyResolution Resolve(uint dumpId,BodyPurpose purpose,double? distanceHint=null,string? nameHint=null)
    {
        switch(State)
        {
            case ClientTreeState.Unknown:return new(dumpId,"identity","POLICY");
            case ClientTreeState.Identity:return new(dumpId,"identity",Authored&&!Complete&&!OfficialKey?"INFERENCE":"EVIDENCE");
            case ClientTreeState.Withheld:return new(null,"withheld","POLICY");
        }
        dump.TryGetValue(dumpId,out var d);
        var name=d?.Name??(string.IsNullOrWhiteSpace(nameHint)?null:nameHint);
        // A name-only dump body (sidecar/station-pack name, kind unknown) takes the kind its purpose implies.
        var kind=d is {Kind:not Kind.Unknown}?d.Kind:purpose==BodyPurpose.Star?Kind.Star:purpose==BodyPurpose.Surface?Kind.Planet:Kind.Unknown;
        var label=Complete?"EVIDENCE":"INFERENCE";
        if(kind!=Kind.Barycentre&&name is not null&&NameMatch(name,kind,dumpId,purpose) is {} named)
        {
            if(purpose!=BodyPurpose.Surface)return new(named.Id,"name",label);
            var confirmed=SurfaceConfirmed(named,d,name);
            if(confirmed==true)return new(named.Id,"name",label);
            // Known not to carry a surface object: withheld while the tree is provisional, else the rules below find another body.
            if(confirmed==false&&(Provisional||State==ClientTreeState.Partial))return new(null,"unlandable","POLICY");
        }
        // Not learned yet (Partial, or an incomplete contradicted tree): no class match, no substitute, no guessed index (POLICY, maintainer).
        if(Provisional||State==ClientTreeState.Partial)return new(null,"pending","POLICY");
        var distance=d?.Distance??distanceHint;
        if(kind is Kind.Star or Kind.Planet&&d?.Class is {} cls&&distance is {} at)
        {
            var pool=client.Values.Where(c=>c.Scanned&&c.Kind==kind&&c.Class is {} cc&&Same(cc,cls)&&(purpose!=BodyPurpose.Surface||c.Landable==true&&!GasGiant(c.Class))).ToArray();
            Body? pick=null;
            if(d.Parents?.FirstOrDefault(p=>p.Kind!="Null") is {Kind.Length:>0} parent&&dump.TryGetValue(parent.BodyId,out var dp)&&dp.Name is {} pn
                &&NameMatch(pn,dp.Kind,dp.Id) is {} clientParent)
                pick=Nearest(pool.Where(c=>c.Parents?.Any(p=>p.Kind!="Null"&&p.BodyId==clientParent.Id)==true),at);
            if(pick is not null)return new(pick.Id,"class","INFERENCE");
            // Without a name-matched parent: same class within the distance window only (rule class-window, a weaker guess).
            pick=Nearest(pool.Where(c=>c.Distance is {} cd&&Math.Abs(cd-at)<=Math.Max(WindowLs,WindowShare*at)),at);
            if(pick is not null)return new(pick.Id,"class-window","INFERENCE");
        }
        Body? substitute=purpose switch
        {
            BodyPurpose.Surface=>Surface(distance),
            BodyPurpose.Star=>Nearest(client.Values.Where(c=>c.Kind==Kind.Star),0)??client.Values.Where(c=>c.Kind==Kind.Star).OrderBy(c=>c.Id).FirstOrDefault(),
            _=>distance is {} target?Nearest(client.Values.Where(c=>c.Scanned&&c.Kind is Kind.Star or Kind.Planet),target)
                :client.Values.Where(c=>c.Kind==Kind.Star).OrderBy(c=>c.Id).FirstOrDefault(),
        };
        if(substitute is null)return new(null,"unmatched","POLICY");
        return new(substitute.Id,"substituted","POLICY");
    }

    /// <summary>
    /// Whether a surface object may sit on the client body the dump body's name matched (null: not confirmed enough to decide, keep looking;
    /// false: the body is known not to carry a surface object). A scanned client body is confirmed by its own scan: landable and not a gas
    /// giant (class and radius may differ from the dump: client "Leesti 4 a" is a 2,055 km icy moon, Spansh's a 401 km rocky one; the client
    /// radius is served). A body the client only named (location event, no Scan) is confirmed for a surface object only when its name is a
    /// proper name (<see cref="Witness"/>: EVIDENCE Wolf 397, the proper-named bodies keep Spansh's physics) and the dump knows it as a landable
    /// planet (its radius is then served); a designation such as "Wolf 397 2" waits for the client's scan (client 6,466 km, Spansh 5,125 km).
    /// </summary>
    private bool? SurfaceConfirmed(Body named,Body? dumpBody,string name)
    {
        if(named.Scanned)return named.Kind==Kind.Planet&&named.Landable==true&&!GasGiant(named.Class);
        if(named.Kind is Kind.Star or Kind.Ring or Kind.Belt or Kind.Barycentre)return false;
        if(dumpBody is null||!Witness(SystemName,name,false))return null;
        if(dumpBody.Kind is Kind.Star or Kind.Ring or Kind.Belt or Kind.Barycentre||dumpBody.Landable==false||GasGiant(dumpBody.Class))return false;
        return dumpBody.Landable==true&&dumpBody.Radius is >0?true:null;
    }

    private static bool GasGiant(string? cls)=>cls is not null&&(cls.Contains("gas giant",StringComparison.OrdinalIgnoreCase)||cls.StartsWith("Sudarsky",StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// POLICY (maintainer, 2026-11-02): a surface object is never placed on a star, ring, belt, barycentre, gas giant or a body known as not landable, in
    /// any state; it is withheld (and logged) instead. The client's own scan of the index decides when there is one; otherwise, for a dump-frame
    /// index (1:1 placement), the dump body. An unknown landable flag is allowed.
    /// </summary>
    public bool Unlandable(uint id,bool dumpFrame)
    {
        if(client.TryGetValue(id,out var c))
        {
            if(c.Kind is Kind.Star or Kind.Ring or Kind.Belt or Kind.Barycentre)return true;
            if(c.Scanned&&(c.Landable==false||GasGiant(c.Class)))return true;
            if(c.Scanned&&c.Landable==true)return false;
        }
        if(!dumpFrame||!dump.TryGetValue(id,out var d))return false;
        return d.Kind is Kind.Star or Kind.Ring or Kind.Belt or Kind.Barycentre||d.Landable==false||GasGiant(d.Class);
    }

    /// <summary>
    /// The client index of the same body as dump (official) index <paramref name="dumpId"/> for an object kept verbatim with captured poses (rule
    /// identity or name; never a ring, belt or barycentre), else null (<see cref="SystemBodySites.SameBody"/>): a captured pose is valid only on
    /// that very body. <paramref name="surface"/> (the object carries a bodysiteId: a surface pose, posX/Y/Z on the official sphere): the body must
    /// also be confirmed for a surface object (<see cref="SurfaceConfirmed"/>: the client's scan says landable, or a proper name the dump knows as
    /// landable) and the client radius must equal the dump radius within <see cref="PoseRadiusTolerance"/> (a body the client only named under a
    /// proper name keeps Spansh's physics, EVIDENCE Wolf 397); otherwise the pose would sit inside or above the client's body. Pure orbital
    /// objects keep the name check.
    /// </summary>
    private uint? SameBody(uint dumpId,bool surface)
    {
        if(Resolve(dumpId,BodyPurpose.Orbital) is not {Rule:"name" or "identity",ClientId:{} id})return null;
        if(!surface)return id;
        dump.TryGetValue(dumpId,out var d);
        if(!client.TryGetValue(id,out var named)||d?.Name is not {} name||SurfaceConfirmed(named,d,name)!=true)return null;
        if(!named.Scanned)return id;
        return named.Radius is {} own&&d.Radius is {} official&&official>0&&Math.Abs(own-official)<=PoseRadiusTolerance*official?id:null;
    }

    private Body? Surface(double? distance)
    {
        var landable=client.Values.Where(c=>c.Scanned&&c.Kind==Kind.Planet&&c.Landable==true&&!GasGiant(c.Class)).ToArray();
        var rocky=landable.Where(c=>c.Class is {} cls&&RockyClasses.Contains(cls)).ToArray();
        var pool=rocky.Length>0?rocky:landable;
        // No landable body: not placed (POLICY, maintainer 2026-11-02; replaces the beacon rule's non-landable "fallback" placement).
        return distance is {} at?Nearest(pool,at):pool.OrderBy(c=>c.Id).FirstOrDefault();
    }

    /// <summary>The client body with this name and a compatible kind; a surface target is never a star, ring, belt or barycentre, an orbital
    /// parent never a ring, belt or barycentre.</summary>
    private Body? NameMatch(string name,Kind kind,uint dumpId,BodyPurpose? purpose=null)=>client.Values
        .Where(c=>c.Kind!=Kind.Barycentre&&c.Name is {} cn&&Same(cn,name)&&Compatible(c.Kind,kind)
            &&!(purpose==BodyPurpose.Surface&&c.Kind is Kind.Star or Kind.Ring or Kind.Belt)&&!(purpose==BodyPurpose.Orbital&&c.Kind is Kind.Ring or Kind.Belt))
        .OrderByDescending(c=>c.Kind==kind).ThenByDescending(c=>c.Id==dumpId).ThenBy(c=>c.Id).FirstOrDefault();

    /// <summary>Nearest in distance from arrival; ties (and bodies without a distance, last) by the lower index.</summary>
    private static Body? Nearest(IEnumerable<Body> pool,double at)
        =>pool.OrderBy(c=>c.Distance is {} cd?Math.Abs(cd-at):double.PositiveInfinity).ThenBy(c=>c.Id).FirstOrDefault();

    /// <summary>
    /// The placements of one system in the client frame. <paramref name="clientFrame"/>: markets whose placement already names a client index
    /// (a player's ApproachSettlement of this epoch): kept unless the client knows that index as a barycentre or not landable. <paramref name="marketDistance"/>:
    /// a market's distance from arrival. <paramref name="decisions"/> receives every remapped or dropped placement (diagnostics). In every state a
    /// surface placement on a star, ring, belt, barycentre, gas giant or a body known as not landable is withheld (<see cref="Unlandable"/>).
    /// Withheld surface placements are listed in <see cref="SystemBodySites.Pending"/> (dump frame), so a system scan can mark them known before
    /// their body is confirmed (POLICY, maintainer: they become visible as soon as it is).
    /// </summary>
    public SystemBodySites? Apply(SystemBodySites? sites,IReadOnlySet<ulong>? clientFrame=null,Func<ulong,double?>? marketDistance=null,
        List<(ulong Market,uint DumpBody,BodyResolution Resolution)>? decisions=null)
    {
        if(sites is null)return null;
        if(State==ClientTreeState.Withheld)
        {
            foreach(var (market,site) in sites.Sites)decisions?.Add((market,site.BodyId,new(null,"withheld","POLICY")));
            foreach(var (market,parent) in sites.Orbital)decisions?.Add((market,parent.BodyId,new(null,"withheld","POLICY")));
            return new SystemBodySites(sites.Address,sites.MainStar,[],new Dictionary<ulong,BodySite>()){Orbital=new Dictionary<ulong,OrbitalBody>(),ClientTreeWithheld=true,
                Pending=sites.Sites,SameBody=(_,_)=>null};
        }
        if(State is ClientTreeState.Unknown or ClientTreeState.Identity)
        {
            // 1:1: the dump index is the client index; only the landability rule applies.
            Dictionary<ulong,BodySite>? kept=null,held=null;
            foreach(var (market,site) in sites.Sites)
            {
                if(!Unlandable(site.BodyId,dumpFrame:true))continue;
                (kept??=new(sites.Sites)).Remove(market);(held??=new())[market]=site;
                decisions?.Add((market,site.BodyId,new(null,"unlandable","POLICY")));
            }
            var served=kept is null?sites:sites with{Sites=kept,Pending=held!,UnlandableWithheld=true};
            return Matters?served with{ClientTreeStamp=Stamp,ClientTreeAuthored=Authored&&Stamp<=0}:served;
        }
        var placed=new Dictionary<ulong,BodySite>();var pending=new Dictionary<ulong,BodySite>();var otherBody=new HashSet<ulong>();
        // Keyed systems (owner 2026-12-04): one choice per pack body (all its sites stay together), placed after every other site (spacing).
        var keyedChoice=new Dictionary<uint,BodyResolution>();var groupResolution=new Dictionary<uint,BodyResolution>();var deferred=new List<(ulong Market,BodySite Site,BodyResolution Resolution)>();
        var source=new Dictionary<ulong,uint>();
        double? GroupDistance(uint dumpId)
        {
            if(dump.TryGetValue(dumpId,out var known)&&known.Distance is {} own)return own;
            double? best=null;
            foreach(var (market,site) in sites.Sites)
                if(site.BodyId==dumpId&&marketDistance?.Invoke(market) is {} hint&&double.IsFinite(hint)&&(best is null||hint<best))best=hint;
            return best;
        }
        foreach(var (market,site) in sites.Sites.OrderBy(pair=>pair.Key))
        {
            if(clientFrame?.Contains(market)==true)
            {
                if(client.TryGetValue(site.BodyId,out var known)&&known.Kind==Kind.Barycentre){decisions?.Add((market,site.BodyId,new(null,"barycentre","POLICY")));pending[market]=site;continue;}
                if(Unlandable(site.BodyId,dumpFrame:false)){decisions?.Add((market,site.BodyId,new(null,"unlandable","POLICY")));pending[market]=site;continue;}
                placed[market]=known?.Radius is {} own&&own>0?site with{Radius=own}:site;source[market]=site.BodyId;
                continue;
            }
            // Keyed: one resolution per pack body (its distance, else its nearest market distance), so every site of one pack body lands on
            // one client body whichever route decides; without a key: per site, as before.
            BodyResolution resolution;
            if(Keyed)
            {
                if(!groupResolution.TryGetValue(site.BodyId,out resolution))
                    groupResolution[site.BodyId]=resolution=Resolve(site.BodyId,BodyPurpose.Surface,GroupDistance(site.BodyId),site.BodyName);
            }
            else resolution=Resolve(site.BodyId,BodyPurpose.Surface,marketDistance?.Invoke(market),site.BodyName);
            if(resolution.ClientId is {} target&&Unlandable(target,dumpFrame:false))resolution=new(null,"unlandable","POLICY");
            if(resolution.Rule is "substituted" or "class-window"||Keyed&&resolution.Rule=="unmatched")
            {
                if(Keyed)
                {
                    // POLICY (owner 2026-12-04, Keyed): the client builds the base on its own ground and flattens the terrain under it (EVIDENCE
                    // 2026-11-28; owner Colonia 2026-12-04: settlements placed by name on client planets of another size stand fine), so in a keyed
                    // system the site goes to the best landable client body (KeyedSurface) instead of being withheld.
                    if(!keyedChoice.TryGetValue(site.BodyId,out var choice))keyedChoice[site.BodyId]=choice=KeyedChoice(site.BodyId,GroupDistance(site.BodyId),resolution);
                    if(choice.ClientId is not null){deferred.Add((market,site,choice));continue;}
                    resolution=choice;
                }
                // Without a key (TEST 2026-11-18 Herfang rule): a surface object is served only on its own body (name or identity), never on
                // another body of the client's tree. EVIDENCE (TEST 2026-11-18 20:29, Herfang, no official key, 22 conflicts): 33 settlements of
                // dump bodies 22-36 were substituted onto client body 24 "Herfang A 8 c"; the owner's defence-mission settlement (Romero
                // Deposits, officially on "Herfang A 1 a") stood half under hills, roads included, and could not be landed at. A class match
                // found only by the distance window is as weak a guess; a class match under the name-matched parent is kept (the parent anchors
                // it). Withheld like an unconfirmed body (Pending): missions and passenger hubs skip them (Renderable). Superseded for keyed
                // systems by the owner 2026-12-04 (above): the client flattens the terrain under every served site.
                else resolution=new(null,resolution.Rule=="substituted"?"substitute-withheld":"class-withheld","POLICY");
            }
            if(resolution.Rule!="name"||resolution.ClientId!=site.BodyId)decisions?.Add((market,site.BodyId,resolution));
            if(resolution.ClientId is not {} id){pending[market]=site;if(resolution.Rule.EndsWith("-withheld",StringComparison.Ordinal))otherBody.Add(market);continue;}
            placed[market]=Placed(site,id,resolution);source[market]=site.BodyId;
        }
        // Keyed substitutes: no two sites of different pack bodies closer than UnkeyedSurfaceRemap.MinimumSpacing on the chosen body (the fallback
        // remap's rule, EVIDENCE R6/R9 2026-11-28); the pack coordinates first, then the remap's hashed alternates. All or nothing per pack body
        // (groups in the order of their lowest market): a group is placed whole, or withheld whole (no-space) when any of its sites finds no spot.
        var keyedPlaced=false;
        foreach(var group in deferred.GroupBy(entry=>entry.Site.BodyId).OrderBy(g=>g.Min(entry=>entry.Market)))
        {
            var spots=new List<(ulong Market,BodySite Site,BodyResolution Choice,double Lat,double Lon)>();
            foreach(var (market,site,choice) in group.OrderBy(entry=>entry.Market))
            {
                var id=choice.ClientId!.Value;var radius=client[id].Radius is {} r&&r>0?r:site.Radius;
                var taken=placed.Where(pair=>pair.Value.BodyId==id&&source[pair.Key]!=site.BodyId).Select(pair=>(pair.Value.Latitude,pair.Value.Longitude)).ToArray();
                for(var attempt=0;attempt<UnkeyedSurfaceRemap.Attempts;attempt++)
                {
                    var (lat,lon)=attempt==0?(site.Latitude,site.Longitude):UnkeyedSurfaceRemap.Alternate(Address,market,attempt);
                    if(taken.All(p=>UnkeyedSurfaceRemap.Distance(radius,lat,lon,p.Latitude,p.Longitude)>=UnkeyedSurfaceRemap.MinimumSpacing)){spots.Add((market,site,choice,lat,lon));break;}
                }
            }
            if(spots.Count<group.Count())
            {
                foreach(var (market,site,_) in group.OrderBy(entry=>entry.Market))
                {
                    decisions?.Add((market,site.BodyId,new BodyResolution(null,"substitute-withheld","POLICY"){Route="no-space"}));
                    pending[market]=site;otherBody.Add(market);
                }
                continue;
            }
            foreach(var (market,site,choice,lat,lon) in spots)
            {
                decisions?.Add((market,site.BodyId,choice));
                placed[market]=Placed(site with{Latitude=lat,Longitude=lon},choice.ClientId!.Value,choice);source[market]=site.BodyId;keyedPlaced=true;
            }
        }
        var orbital=new Dictionary<ulong,OrbitalBody>();
        foreach(var (market,parent) in sites.Orbital)
        {
            var resolution=Resolve(parent.BodyId,BodyPurpose.Orbital,marketDistance?.Invoke(market));
            if(resolution.Rule!="name"||resolution.ClientId!=parent.BodyId)decisions?.Add((market,parent.BodyId,resolution));
            if(resolution.ClientId is not {} id)continue;
            // A body the client only named has no client radius: a proper-named (authored) body keeps the dump's (EVIDENCE Wolf 397), else the
            // dump radius only at the same index.
            var own=client[id].Radius is >0?client[id].Radius:id==parent.BodyId||client[id].Name is {} n&&Witness(SystemName,n,false)?parent.Radius:null;
            orbital[market]=new OrbitalBody(id,own);
        }
        uint? main=sites.MainStar is {} star?Resolve(star,BodyPurpose.Star).ClientId??star:null;
        return new SystemBodySites(sites.Address,main,ClientRings(),placed){Orbital=orbital,ClientTreeStamp=Stamp,Pending=pending,
            ClientTreeProvisional=Provisional||State==ClientTreeState.Partial,SameBody=SameBody,OtherBodyWithheld=otherBody.Count>0,OtherBodyMarkets=otherBody,
            KeyedSubstituted=keyedPlaced};
    }

    /// <summary>A dump-frame surface site served on client body <paramref name="id"/>: the client's name and radius; another body serves its own
    /// distance from arrival (a name or identity match keeps the market's).</summary>
    private BodySite Placed(BodySite site,uint id,BodyResolution resolution)
    {
        var body=client[id];
        return new BodySite(id,body.Name??site.BodyName,body.Radius is >0?body.Radius.Value:site.Radius,site.Latitude,site.Longitude)
            {Inferred=site.Inferred,Refined=site.Refined||id!=site.BodyId||resolution.Route is not null,Secret=site.Secret,
             Distance=resolution.Rule is "name" or "identity"?site.Distance:body.Distance is {} at&&double.IsFinite(at)&&at>=0?at:site.Distance};
    }

    /// <summary>
    /// Where a keyed system serves the surface sites of dump body <paramref name="dumpId"/> whose own body has no client counterpart (name and
    /// parent-anchored class routes failed; <see cref="Keyed"/>, owner 2026-12-04): the same-class match within the distance window when there is one
    /// (rule class-window), else <see cref="KeyedSurface"/> (rule substituted, its route); none landable: substitute-withheld.
    /// <paramref name="distance"/>: the dump body's distance from arrival, else the nearest of its markets'; <paramref name="resolution"/>: the
    /// pack body's group resolution at that distance.
    /// </summary>
    private BodyResolution KeyedChoice(uint dumpId,double? distance,BodyResolution resolution)
    {
        if(resolution is {Rule:"class-window",ClientId:{} window}&&!Unlandable(window,dumpFrame:false))return resolution with{Route="class-window"};
        dump.TryGetValue(dumpId,out var d);
        return KeyedSurface(d?.Kind is Kind.Planet or Kind.Unknown?d?.Class:null,distance) is var (body,route)
            ?new BodyResolution(body.Id,"substituted","POLICY"){Route=route}:new BodyResolution(null,"substitute-withheld","POLICY"){Route="no-landable"};
    }

    /// <summary>
    /// POLICY (owner 2026-12-04): the best landable client body for a keyed surface substitute. Candidates: scanned planets the client marks
    /// landable, not a gas giant, with a valid radius (GalaxyStore.UnkeyedCandidates' filters; never a star, belt, ring, barycentre or a body not
    /// landable). Distance beats class (decision 2026-12-04, owner-delegated: never a far same-class body over a near landable one; a same-class
    /// body inside the class window is taken before this, <see cref="KeyedChoice"/>): the candidate nearest by distance from arrival (ls) to
    /// <paramref name="distance"/>; ties: the same planet class first, then the lower body id (an unknown distance: same class first, then id).
    /// Route "same-class" when the chosen body has the pack body's class, else "any-landable". Null when the tree has no candidate.
    /// </summary>
    private (Body Body,string Route)? KeyedSurface(string? cls,double? distance)
    {
        var pick=client.Values.Where(c=>c.Scanned&&c.Kind==Kind.Planet&&c.Landable==true&&!GasGiant(c.Class)&&c.Radius is >0 and <=GalaxyStore.MaximumRadius)
            .OrderBy(c=>distance is {} at&&c.Distance is {} cd?Math.Abs(cd-at):distance is null?0:double.PositiveInfinity)
            .ThenByDescending(c=>cls is not null&&c.Class is {} cc&&Same(cc,cls)).ThenBy(c=>c.Id).FirstOrDefault();
        return pick is null?null:(pick,cls is not null&&pick.Class is {} pc&&Same(pc,cls)?"same-class":"any-landable");
    }

    /// <summary>
    /// Planet rings in the client frame (dump ring indices have no client evidence and are dropped). A ring named by a location event keeps its
    /// index (EVIDENCE); otherwise ring k of a planet takes index planet+1+k when that index is otherwise unused (INFERENCE: Leesti 4 = 30 with two
    /// rings and its first moon at 33). The guess is for server-side geometry only: RPC18 ring anchors use <see cref="ConfirmedRings"/>
    /// (the guess put markers on body 31 of Leesti, a body the client did not have: authored-bodies-334925.md 11.9).
    /// </summary>
    private IReadOnlyList<RingBody> ClientRings()
    {
        var rings=new List<RingBody>();
        foreach(var planet in client.Values.Where(c=>c.Scanned&&c.Kind==Kind.Planet&&c.Rings is {Count:>0}).OrderBy(c=>c.Id))
            for(var k=0;k<planet.Rings!.Count;k++)
            {
                var ring=planet.Rings[k];
                if(ring.InnerRad is not {} inner||ring.OuterRad is not {} outer||!(outer>inner&&inner>0))continue;
                uint? id=client.Values.FirstOrDefault(c=>c.Kind==Kind.Ring&&c.Name is {} rn&&Same(rn,ring.Name))?.Id;
                if(id is null)
                {
                    var guess=planet.Id+1+(uint)k;
                    if(guess>GalaxyJson.MaximumBodyId||client.ContainsKey(guess))continue;
                    id=guess;
                }
                rings.Add(new RingBody(id.Value,planet.Id,RingType(ring.RingClass),inner,outer));
            }
        return rings;
    }

    /// <summary>
    /// Planet rings the client itself confirmed, in the client frame: the only ring anchors RPC18 resource sites may use where the dump frame is
    /// not trusted (NativeSystemPoi; an unknown ring body is a client null dereference, authored-bodies-334925.md 11.9, Smei Ti 2026-11-10).
    /// A ring is confirmed when (a) the client named a ring at a client BodyID — journal SupercruiseExit / Location / FSDJump / CarrierJump with
    /// BodyType PlanetaryRing, SAASignalsFound of a ring, or a Scan of the ring itself (EVIDENCE: the client's own index) — and (b) exactly one
    /// planet the client scanned in this epoch lists a ring of that name with finite radii in its Scan "Rings" (EVIDENCE: the client's InnerRad /
    /// OuterRad and RingClass). Never <see cref="ClientRings"/>' guessed planet+1+k index, never a dump index. A ring named without its parent's
    /// Scan has no client radii and is left out (POLICY: the sidecar's radii describe the dump's ring, which differs without the official key).
    /// A star's belts are not planet rings and are left out. Computed once per mapping.
    /// </summary>
    public IReadOnlyList<RingBody> ConfirmedRings=>confirmedRings??=ConfirmedRingsOf();
    private IReadOnlyList<RingBody>? confirmedRings;

    private RingBody[] ConfirmedRingsOf()
    {
        var named=client.Values.Where(c=>c.Kind==Kind.Ring&&c.Name is not null).ToArray();
        if(named.Length==0)return [];
        // A ring name recorded at two different ids in one epoch is ambiguous evidence: neither id is used (review 2026-11-11).
        var ambiguous=named.GroupBy(c=>c.Name!.Trim(),StringComparer.OrdinalIgnoreCase).Where(g=>g.Select(c=>c.Id).Distinct().Count()>1)
            .Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(ambiguous.Count>0)named=named.Where(c=>!ambiguous.Contains(c.Name!.Trim())).ToArray();
        if(named.Length==0)return [];
        var parents=client.Values.Where(c=>c.Scanned&&c.Kind==Kind.Planet&&c.Rings is {Count:>0}).ToArray();
        var rings=new List<RingBody>();
        foreach(var ring in named.OrderBy(c=>c.Id))
        {
            var listed=parents.SelectMany(p=>p.Rings!.Where(r=>r.Name is not null&&Same(r.Name,ring.Name!)).Select(r=>(Parent:p,Ring:r))).ToArray();
            if(listed.Length!=1||listed[0].Parent.Id==ring.Id)continue;
            var (parent,entry)=listed[0];
            if(entry.InnerRad is not {} inner||entry.OuterRad is not {} outer||!double.IsFinite(inner)||!double.IsFinite(outer)||!(outer>inner&&inner>0))continue;
            rings.Add(new RingBody(ring.Id,parent.Id,RingType(entry.RingClass),inner,outer));
        }
        return rings.ToArray();
    }

    private static string RingType(string ringClass)=>ringClass switch
    {
        "eRingClass_Rocky"=>"Rocky","eRingClass_Icy"=>"Icy","eRingClass_MetalRich"=>"Metal Rich","eRingClass_Metalic"=>"Metallic",_=>ringClass,
    };

    private static Body From(GalaxyBody b)
    {
        var kind=b.BodyType switch
        {
            "Barycentre"=>Kind.Barycentre,"BeltCluster"=>Kind.Belt,"Star"=>Kind.Star,"Planet"=>Kind.Planet,
            _=>b.StarType is not null?Kind.Star:b.PlanetClass is not null?Kind.Planet:b.BodyName?.Contains("Belt Cluster",StringComparison.Ordinal)==true?Kind.Belt
                :b.BodyName?.EndsWith(" Ring",StringComparison.Ordinal)==true?Kind.Ring:Kind.Unknown,
        };
        return new(b.BodyId,string.IsNullOrWhiteSpace(b.BodyName)?null:b.BodyName,kind,kind==Kind.Star?b.StarType:kind==Kind.Planet?b.PlanetClass:null,
            b.DistanceFromArrivalLS,b.Landable,b.Radius,b.Parents,b.Rings,true);
    }
    private static Kind KindOf(string type)=>type switch
    {
        "Star"=>Kind.Star,"Planet"=>Kind.Planet,"PlanetaryRing" or "StellarRing"=>Kind.Ring,"Null" or "Barycentre"=>Kind.Barycentre,_=>Kind.Unknown,
    };
    private static bool Compatible(Kind a,Kind b)=>a==Kind.Unknown||b==Kind.Unknown||a==b;
    private static bool Same(string a,string b)=>string.Equals(a.Trim(),b.Trim(),StringComparison.OrdinalIgnoreCase);
}
