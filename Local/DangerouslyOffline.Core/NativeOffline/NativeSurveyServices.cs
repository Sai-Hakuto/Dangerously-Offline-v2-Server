using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// GET /2.0/elite/survey/info, survey/info/discoveredby and fleetcarrier/systemmap ?systemAddr (stable host only; HotNativeReadModule
/// refuses survey/info, and the hot module's operations.json lists neither of the others). Official answers 200 for every valid system.
/// <para>Bodies of a system, one item per body address ((bodyIndex &lt;&lt; 55) | systemAddress):
/// 1. the commander's own multiscans and surface mappings (<see cref="NativeExplorationLedger"/>);
/// 2. the economy pack's survey/ part (build_survey_bodies.py, public body ids only), named by the pack manifest key "surveyBodiesSha256";
/// 3. body ids are dense in the generated galaxy, so every index from 1 up to the largest known index (pack or ledger) exists; index 0 is
///    listed only when the pack lists it (otherwise it is the system barycentre). PROVEN: official discoveredby lists every index up to
///    the system's largest, and index 0 exactly when the public body list has it (13 systems);
/// 4. without pack data, the authored local Sol start keeps its primary star.</para>
/// <para>Credit (SYNTHETIC-PLAYERS.md, "Exploration credit"): the commander's own scan (discoverer) and DSS mapping (mapper) always win;
/// every other credit names a SYNTHETIC commander (the carrier-owner pool: invented names, reserved ids), drawn deterministically from
/// the body address, so every route names the same commander for a body. No real discoverer or mapper is ever served. Without
/// synthetic players (no pack, EDO_SYNTHETIC_PLAYERS=0, unreadable data) only the commander's own credit is served.</para>
/// <para>Discovery switch (EDO_DISCOVERY_MODE fresh, GALAXY-STORE.md "Deep tier"): in a system that is <see cref="Unclaimed"/> (neither populated
/// nor with a station) survey/info and discoveredby serve the commander's own records only: no public body (bitmask 1) and no synthetic credit,
/// so the client tags its Scan of such a body as a first discovery. fleetcarrier/systemmap keeps the pack bodies (carrier locations).</para>
/// <para>Pack data is verified (manifest sha256 named by the pack manifest, every shard file against survey/manifest.json);
/// unreadable or invalid data serves sources 1 and 4 only and is retried after <see cref="RetrySeconds"/>. Shards are an
/// LRU of <see cref="ShardCapacity"/>. Dispatch is serialized by OfflineGameData, so no locking is needed.</para>
/// </summary>
internal sealed partial class NativeSurveyServices
{
    internal const string Operation="/2.0/elite/survey/info",DiscoveredBy="/2.0/elite/survey/info/discoveredby",SystemMap="/2.0/elite/fleetcarrier/systemmap",
        TradeBuy="/2.0/elite/survey/trade/buy";
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    internal const string ManifestKey="surveyBodiesSha256",Format="edo-survey-bodies/1",ShardFormat="edo-survey-bodies-shard/1";
    internal const int Shards=256,ShardCapacity=8,MaximumBodyIndex=511;
    /// <summary>LOCAL POLICY: a location holding this many synthetic carriers is not offered in availableLocations.</summary>
    internal const int CarriersPerLocation=16;
    internal const long RetrySeconds=30;
    internal const ulong SolAddress=10477373803UL;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const long MaximumManifest=1<<20,MaximumCompressed=32L<<20,MaximumShard=64L<<20;

    private readonly string? directory;
    private readonly Func<long> clock;
    private (string Root,string Sha256,IReadOnlyDictionary<string,string> Files)? source;
    private long nextAttempt=long.MinValue;
    private string? reported;
    private readonly Dictionary<int,LinkedListNode<(int Shard,Dictionary<ulong,ushort[]> Systems)>> cache=new();
    private readonly LinkedList<(int Shard,Dictionary<ulong,ushort[]> Systems)> order=new();
    internal int ShardLoads{get;private set;}
    /// <summary>MissionReveal memo per (commander, system): the system's purchased-body count and the mission bodies' signature when the last reveal
    /// found nothing new or was refused, so later reads of an unchanged system build no beacon view and log nothing (cleared past <see cref="MemoCapacity"/>).</summary>
    private readonly Dictionary<(uint User,ulong System),(int Purchased,long Extra)> missionRevealed=new();
    /// <summary>(commander, system) pairs already warned that the exploration ledger had no room: one warning each until a reveal is recorded there.</summary>
    private readonly HashSet<(uint User,ulong System)> unrecordedWarned=new();
    private const int MemoCapacity=4096;
    /// <summary>The synthetic commander pool (null: no synthetic credit).</summary>
    internal Func<IReadOnlyList<NativeSyntheticPlayers.Owner>?> Commanders{get;init;}=()=>null;
    /// <summary>True when the system's bodies carry first-discoverer credit: colonisation era or unpopulated (OfflineGameData).</summary>
    internal Func<ulong,bool> Discoverable{get;init;}=_=>false;
    /// <summary>Synthetic carriers parked in a system (all at body 0).</summary>
    internal Func<ulong,int> CarrierCount{get;init;}=_=>0;
    /// <summary>True when the system's bodies count as undiscovered by others (EDO_DISCOVERY_MODE fresh and the system is not settled; OfflineGameData).</summary>
    internal Func<ulong,bool> Unclaimed{get;init;}=_=>false;
    /// <summary>True when the system needs a hyperspace permit (official Shinrarta Dezhra offers no carrier location).</summary>
    internal Func<AccountState,ulong,bool> PermitLocked{get;init;}=(_,_)=>false;
    /// <summary>EXTENSION POINT (owner rule 2026-11-14, secret POIs): a body address the nav beacon data does not reveal (PUT survey/trade/buy).
    /// TODO: secret bodies (none are marked yet; surface sites already have StarsystemDocument.SecretBodySites).</summary>
    internal Func<ulong,bool> HiddenBody{get;init;}=_=>false;
    /// <summary>True when the system was settled independently of the commander (OfflineGameData.PreexistingSettlement: Galaxy.GalaxyDiscovery.Settled,
    /// the rule GalaxyStore.Physics uses, and not a colony or unpopulated system by the economy pack): its bodies are already discovered, so the
    /// commander's own records there never carry his discoverer or mapper credit (<see cref="SettledPolicy"/>). A colony keeps his credit.</summary>
    internal Func<ulong,bool> Settled{get;init;}=_=>false;
    /// <summary>The client's generated body tree of a system (EDO_HONK_TREE, NativeHonkReveal.Trees; process memory), null when none was reported.</summary>
    internal Func<ulong,NativeHonkTree.Tree?> ClientTree{get;init;}=_=>null;
    // A dedicated offline request can have a prior client observation for this exact generation.
    // Pack indices may belong to an entirely different planet tree.
    internal Func<AccountState,ulong,IReadOnlyList<ushort>?>? ObservedBodies{get;init;}

    /// <summary>
    /// POLICY (owner 2026-11-29, settled-system discovery): a system settled before the commander (<see cref="Settled"/>: the GalaxyStore.Physics
    /// settled rule in both discovery modes, minus colonies and pack-unpopulated systems; a colony, his own included, keeps his credit) is already
    /// discovered. EVIDENCE for the official form: the official discoveredby / survey/info answers of 13 systems name
    /// no first discoverer in any pre-colonisation bubble system (empty discoverers block, SYNTHETIC-PLAYERS.md); a body known with data but not
    /// scanned by the commander is bitmask 3 (the captured nav beacon form, BEACON-REVEAL.md), and official items carry another commander's credit
    /// independently of the bitmask. So, at read time (no ledger migration):
    /// <list type="bullet">
    /// <item>a honk reveal there (<see cref="NativeScannedSystem.Honked"/>, new or recorded before this rule) is served as bitmask 3, never as the
    /// commander's discovery (7);</item>
    /// <item>the commander's own multiscans and FSS scans keep bitmask 7 (15 with DSS), but no route names him as discoverer or mapper there
    /// (survey/info, discoveredby, the multiscan reply); synthetic credit is unchanged (a colony system keeps its synthetic discoverer);</item>
    /// <item>the sale pays no first-discovery or first-mapping multiplier and no full-scan bonus there (NativeExplorationSaleServices.Values),
    /// whatever the journal flags say;</item>
    /// <item>the client's reported body tree (<see cref="ClientTree"/>) lists every Star, Planet, ring and belt cluster index of the system as a known
    /// body (at least bitmask 1; the nav beacon and the honk reveal cover them too), so the client never "discovers" a body the pack lacks.</item>
    /// </list>
    /// Unsettled systems are unchanged.
    /// </summary>
    internal const string SettledPolicy="settled-already-discovered";

    /// <summary>The known public body indexes of <paramref name="system"/>: the pack's, plus, in a settled system, the survey-kind indexes of the client's
    /// reported tree (<see cref="SettledPolicy"/>). Null without pack data and without such a tree.</summary>
    internal IReadOnlyList<ushort>? SurveyBodies(ulong system,bool settled)
    {
        var pack=PackBodies(system);
        if(!settled||ClientTree(system) is not {} tree||tree.System!=system)return pack;
        var merged=new SortedSet<ushort>(pack??[]);
        foreach(var body in tree.Bodies)if(NativeHonkTree.SurveyKinds.Contains(body.Kind)&&body.Index is >=0 and <=MaximumBodyIndex)merged.Add((ushort)body.Index);
        return merged.ToArray();
    }

    /// <param name="packDirectory">Economy pack root; null reads EDO_ECONOMY_PACK, "" disables pack bodies.</param>
    internal NativeSurveyServices(string? packDirectory,Func<long> clock)
    {
        directory=packDirectory??Environment.GetEnvironmentVariable(NativeStarsystemCatalog.PackVariable);
        this.clock=clock;
    }

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path is not(Operation or DiscoveredBy or SystemMap or TradeBuy))return null;
        NativeProfileData.Verb(method,path==TradeBuy?"PUT":"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(!query.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var system)
            ||system==0||system>SystemMask)
            throw new NativeDataException(400,"Invalid local survey address.");
        if(path==TradeBuy&&NativeContentBuild.LawAndDisorder(account)&&account.NativeSave?.Profile.CurrentSystem!=system)
            return BuyTradeData(account,system);
        var settled=Settled(system);
        if(path==TradeBuy)return BeaconData(account,system,settled);
        var observed=settled?ObservedBodies?.Invoke(account,system):null;
        var known=observed??SurveyBodies(system,settled);
        // A mission bound for this system: its giver's nav data (bitmask 3, like the beacon), recorded before the view is built (MissionReveal).
        MissionReveal(account,system,known);
        // Fresh discovery mode: an unclaimed system's survey lists the commander's own records only (the carrier system map keeps the pack bodies;
        // the authored Sol start below is not pack data).
        var unclaimed=known is not null&&path!=SystemMap&&!settled&&Unclaimed(system);
        if(unclaimed)known=[];
        if(known is null&&system==SolAddress)known=[0];
        // Synthetic credit needs the public body list: without pack data only the commander's own credit is served.
        // A matched tree is an exhaustive list of surveyable bodies. Synthetic credit
        // would fill gaps such as Motilone's barycentres and assign maps to secondary stars.
        var pool=known is null||unclaimed||observed is not null?null:Commanders();
        var view=View(account,system,known??[],pool,pool is not null&&Discoverable(system),settled);
        // Public navigation data only. Do not insert journal events or exploration credit.
        if(observed is not null)
            foreach(var index in observed)view.Purchased.Add(system|((ulong)index<<55));
        if(path==SystemMap)return new(200,RenderSystemMap(view,PermitLocked(account,system),CarrierCount(system)));
        if(path==DiscoveredBy)return new(200,XmlHeader+RenderDiscoveredBy(view));
        // Official answers a system it knows no bodies of with an empty knownSystems (2 of 65 captured).
        return new(200,XmlHeader+(Render(view)??"<data><knownSystems></knownSystems></data>"));
    }

    /// <summary>
    /// PUT survey/trade/buy?cmdrId&amp;systemAddr (empty body): the nav beacon's system data. The client sends it around its PUT
    /// survey/beacon/scan (before or after it: captures 2026-11-13 18:32:11 after, 19:10:56 before) and marks every listed body as known with
    /// data (system map and nav panel: the bodies and the settlements on them stop being "unexplored"); the next GET survey/info serves them with
    /// bitmask 3.
    /// <para>CAPTURED (official, conformance full-20261108-114451 and full-20261113-212536, 3 replies, 9 to 42 items):
    /// <c>&lt;data&gt;&lt;newData&gt;&lt;item&gt;&lt;bodyAddr/&gt;&lt;bitmask&gt;3&lt;/bitmask&gt;&lt;purchased&gt;1&lt;/purchased&gt;&lt;/item&gt;...&lt;/newData&gt;&lt;credits/&gt;&lt;/data&gt;</c>
    /// with the XML declaration; credits = the commander's unchanged balance (equal to the starsystem/traderoutes balance around it: the beacon
    /// data is free); newData = the system's bodies except the commander's own multiscans (bitmask 7 in the following survey/info); the
    /// following survey/info lists every newData body with bitmask 3. Official item order is unordered; ascending here.</para>
    /// <para>INFERRED: the body set. Official lists every real body of the system (non-public ones too) and no barycentre; here = the pack's
    /// public bodies plus every index from 1 to the largest known index (the dense rule of survey/info/discoveredby, which may name a barycentre
    /// index, already served by discoveredby and fleetcarrier/systemmap), index 0 only when the pack lists it. A body above the largest known
    /// index is not revealed. INFERRED: a repeated buy (already revealed, or a client retry) and a system without known bodies answer an empty
    /// newData; the Unclaimed (fresh discovery) switch does not hide the beacon reveal (owner rule: a beacon scan reveals every body).</para>
    /// <para>POLICY (maintainer 2026-11-14): a beacon scan reveals every planet, settlement and station of the system, except POIs marked secret.
    /// Bodies: <see cref="HiddenBody"/> (none yet; TODO: secret bodies). Surface sites: <see cref="NativeBodySiteDiscovery.SystemScanned"/>
    /// (StarsystemDocument.SecretBodySites). The revealed bodies persist in the exploration ledger (<see cref="NativeScannedSystem.Purchased"/>),
    /// never as sellable exploration data.</para>
    /// </summary>
    private NativeDataReply BeaconData(AccountState account,ulong system,bool settled)
    {
        account.NativeExploration.Visit(system,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var credits=NativeStationModel.Current(account).Snapshot.Credits;
        var revealed=BeaconBodies(account,system,SurveyBodies(system,settled),[],settled);
        // Dropped only when the ledger has no room without evicting unsold data: the client still learns the bodies now.
        if(!account.NativeExploration.RecordPurchase(system,revealed))
            OfflineDiagnostics.Current?.Write("warning","data.authority","survey.beacon.unrecorded","Nav beacon data was served but not recorded (exploration ledger full).",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodies"]=revealed.Count.ToString(CultureInfo.InvariantCulture)});
        return PurchaseReply(revealed,credits);
    }

    private static NativeDataReply PurchaseReply(IEnumerable<ulong> revealed,long credits)
    {
        var text=new StringBuilder(XmlHeader).Append("<data><newData>");
        foreach(var id in revealed)
            text.Append("<item><bodyAddr>").Append(id.ToString(CultureInfo.InvariantCulture)).Append("</bodyAddr><bitmask>3</bitmask><purchased>1</purchased></item>");
        return new(200,text.Append("</newData><credits>").Append(credits.ToString(CultureInfo.InvariantCulture)).Append("</credits></data>").ToString());
    }

    /// <summary>The nav beacon's body set of <paramref name="system"/> not yet known with data: the pack's public bodies and every index from 1 up to the
    /// largest known index (index 0 only when the pack lists it: otherwise the barycentre), plus <paramref name="extra"/> body indexes; own discoveries,
    /// bodies already revealed and hidden bodies left out, ascending.</summary>
    private List<ulong> BeaconBodies(AccountState account,ulong system,IReadOnlyList<ushort>? pack,IReadOnlyCollection<uint> extra,bool settled)
    {
        if(pack is null&&system==SolAddress)pack=[0];
        var view=View(account,system,pack??[],null,false,settled);
        var indexes=new SortedSet<int>();
        for(var index=0;index<=Math.Min(view.Max,MaximumBodyIndex);index++)
            // Index 0 outside the public list is the barycentre (survey/info's rule).
            if(index!=0||view.Pack.Contains((ushort)0))indexes.Add(index);
        foreach(var index in extra)if(index is >0 and <=MaximumBodyIndex)indexes.Add((int)index);
        var revealed=new List<ulong>();
        foreach(var index in indexes)
        {
            var id=((ulong)index<<55)|system;
            if(view.Own(id)||view.Known(id)||HiddenBody(id))continue;
            revealed.Add(id);
        }
        return revealed;
    }

    /// <summary>
    /// POLICY (owner 2026-11-21, "раз задача на эту планету и поселение - нам были обязаны передать информацию"): while the commander holds an active mission whose
    /// destination is a station or settlement of <paramref name="system"/> (DestinationMarket, or a settlement-bound ground mission's SettlementSite; a family
    /// whose <see cref="NativeMissionFamily.FarStar"/> rule names a place to travel to), every
    /// survey read of that system first records the system's nav beacon body set (<see cref="BeaconBodies"/>, plus the settlement's own body index) as
    /// nav data from the mission giver: <see cref="NativeScannedSystem.Purchased"/>, bitmask 3, exactly what a beacon scan stores. It is not the
    /// commander's discovery (never <see cref="SystemView.Own"/>: no discoverer credit, the client still tags his own Scan as his) and never sellable.
    /// Recorded, so it persists after the mission ends. Applied at the read, not at the accept: the client reads survey/info at every arrival and at
    /// login (docs/HONK-REVEAL.md), so the first arrival already sees the bodies, missions accepted before this rule are covered, and the accept never
    /// reads a pack shard. Returns the newly recorded ids (empty: no such mission, nothing new, or the ledger is full).
    /// </summary>
    internal IReadOnlyList<ulong> MissionReveal(AccountState account,ulong system,IReadOnlyList<ushort>? pack)
    {
        if(account.NativeMissions?.Active is not {Count:>0} active)return [];
        var bound=false;var extra=new List<uint>();
        foreach(var mission in active)
        {
            if(mission?.Offer is not {} offer||(offer.DestinationSystem&SystemMask)!=system||offer.DestinationMarket==0&&offer.SettlementSite==0)continue;
            // A failed mission (kept listed until discarded, NativeMissionFailureChain) reveals nothing.
            if(NativeMissionFailureChain.Done(mission))continue;
            // Only a place the commander must travel to (the far-star rule's families): a massacre or assassination target system, a signal job or a giver hand-in reveals nothing.
            if(NativeMissionFamilies.Find(offer.Family) is not {FarStar:not NativeFarStarRule.None})continue;
            bound=true;
            if(offer.SettlementSite!=0&&offer.SettlementBodyId!=0)extra.Add(offer.SettlementBodyId);
        }
        if(!bound)return [];
        var key=((uint)account.NativeUserId,system);
        var signature=extra.Aggregate(17L,(hash,index)=>hash*31+index);
        int Purchased()=>account.NativeExploration.Systems.FirstOrDefault(value=>value.SystemAddress==system)?.Purchased.Count??0;
        // Nothing changed since the last read that found nothing new (or was refused): no beacon view, no log line.
        if(missionRevealed.TryGetValue(key,out var seen)&&seen==(Purchased(),signature))return [];
        if(missionRevealed.Count>=MemoCapacity)missionRevealed.Clear();
        if(unrecordedWarned.Count>=MemoCapacity)unrecordedWarned.Clear();
        var revealed=BeaconBodies(account,system,pack,extra,Settled(system));
        if(revealed.Count==0){missionRevealed[key]=(Purchased(),signature);return [];}
        if(!account.NativeExploration.RecordPurchase(system,revealed))
        {
            missionRevealed[key]=(Purchased(),signature);
            if(unrecordedWarned.Add(key))
                OfflineDiagnostics.Current?.Write("warning","data.authority","survey.mission.unrecorded","Mission target nav data was not recorded (exploration ledger full).",
                    new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodies"]=revealed.Count.ToString(CultureInfo.InvariantCulture)});
            return [];
        }
        missionRevealed[key]=(Purchased(),signature);unrecordedWarned.Remove(key);
        OfflineDiagnostics.Current?.Write("info","data.authority","survey.mission.revealed","A mission target system's bodies became known as nav data.",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodies"]=revealed.Count.ToString(CultureInfo.InvariantCulture)});
        return revealed;
    }

    /// <summary>
    /// The honk reveal (EDO_HONK_REVEAL, docs/HONK-REVEAL.md): the commander's FSS discovery scan of <paramref name="system"/> credits every
    /// body index this server can prove in the client's body tree to the commander (<see cref="NativeScannedSystem.Honked"/>; survey/info,
    /// discoveredby serve them as an own discovery: bitmask 7, own discoverer; not the multiscan reply, whose unrequested items the client ignores). Returns the newly credited ids.
    /// <para>Body set (the client's frame only; a body id the client tree lacks is never named):
    /// <list type="bullet">
    /// <item><paramref name="trustPack"/> (the client ran the system under its official key, so its tree is the pack's): the pack's public
    /// bodies and every index from 1 up to the largest known index (<see cref="BeaconData"/>'s dense rule);</item>
    /// <item>always: every index from 1 to <paramref name="bodyCount"/> - 1 (FSSDiscoveryScan BodyCount: body ids are dense, so a tree with N
    /// bodies has the indexes 0..N-1 at least; barycentres and belt clusters push the real largest index higher, which this lower bound
    /// cannot see), and up to the largest index of the commander's own records in the client frame (multiscans, mappings, journal physics);</item>
    /// <item>index 0 only when the pack (trusted) or the commander's journal names it as a body (otherwise it is the barycentre).</item>
    /// </list>
    /// Left out: own multiscans (already 7), <see cref="HiddenBody"/>. Nav beacon reveals (bitmask 3) are upgraded to the own discovery.
    /// Signals (fss/signals, USS, carriers, megaships, surface and organic signals) are not touched: this writes body ids only.</para>
    /// </summary>
    internal IReadOnlyList<ulong> HonkReveal(AccountState account,ulong system,int bodyCount,bool trustPack,NativeHonkTree.Tree? tree=null)
    {
        var pack=trustPack?PackBodies(system):null;
        if(trustPack&&pack is null&&system==SolAddress)pack=[0];
        // A settled system (SettledPolicy): the reveal is recorded the same way, but served as known data (3) without the commander's credit.
        var settled=Settled(system);
        var view=View(account,system,pack??[],null,false,settled);
        var revealed=new List<ulong>();
        IEnumerable<int> indexes;
        if(tree is not null&&tree.System==system)
        {
            // The client's own generated tree (EDO_HONK_TREE runtime report): exactly the bodies it keeps survey state for (Star, Planet,
            // PlanetaryRing, AsteroidCluster); barycentres (Null), stellar rings, small bodies and stations are never credited.
            indexes=tree.Bodies.Where(body=>NativeHonkTree.SurveyKinds.Contains(body.Kind)).Select(body=>body.Index);
        }
        else
        {
            var entry=account.NativeExploration.Systems.FirstOrDefault(value=>value.SystemAddress==system);
            var journal=entry?.Physics.Select(value=>value.BodyAddress).Where(id=>(id&SystemMask)==system).Select(id=>(int)(id>>55)).ToHashSet()??[];
            // Client-frame evidence only: a nav beacon reveal of an untrusted system came from the pack frame, so it does not raise the bound.
            var own=view.Scanned.Concat(view.Mapped).Concat(view.Detailed).Concat(view.Honked).Select(id=>(int)(id>>55)).Concat(journal);
            var max=Math.Max(Math.Max(trustPack?view.Max:-1,bodyCount-1),own.DefaultIfEmpty(-1).Max());
            indexes=Enumerable.Range(0,Math.Max(0,Math.Min(max,MaximumBodyIndex)+1))
                .Where(index=>index!=0||view.Pack.Contains((ushort)0)||journal.Contains(0));
        }
        foreach(var index in indexes)
        {
            if(index is <0 or >MaximumBodyIndex)continue;
            var id=((ulong)index<<55)|system;
            // In a settled system a beacon body (3) has nothing to upgrade: not re-credited, so a honk there adds (and bumps) only what is new.
            if(view.Own(id)||view.Honked.Contains(id)||settled&&view.Known(id)||HiddenBody(id))continue;
            revealed.Add(id);
        }
        account.NativeExploration.Visit(system,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if(!account.NativeExploration.RecordHonk(system,revealed))
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","survey.honk.unrecorded","The honk reveal was not recorded (exploration ledger full).",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["bodies"]=revealed.Count.ToString(CultureInfo.InvariantCulture)});
            return [];
        }
        return revealed;
    }

    /// <summary>What this server knows about one system's bodies, and the credit policy inputs.</summary>
    internal sealed class SystemView
    {
        internal required AccountState Account{get;init;}
        internal required ulong System{get;init;}
        /// <summary>Public body indexes (pack), ascending.</summary>
        internal required IReadOnlyList<ushort> Pack{get;init;}
        internal required HashSet<ulong> Scanned{get;init;}
        internal required HashSet<ulong> Mapped{get;init;}
        /// <summary>Only PUT bit=3 proves the pilot has a surface map. Legacy mapper credit also accepts other bits.</summary>
        internal required HashSet<ulong> Dss{get;init;}
        /// <summary>Bodies revealed by the system's nav beacon data (PUT survey/trade/buy; bitmask 3).</summary>
        internal HashSet<ulong> Purchased{get;init;}=[];
        /// <summary>Bodies the honk reveal credited to the commander (EDO_HONK_REVEAL, <see cref="HonkReveal"/>; bitmask 7, own discoverer).</summary>
        internal HashSet<ulong> Honked{get;init;}=[];
        internal required IReadOnlyList<NativeSyntheticPlayers.Owner>? Pool{get;init;}
        internal required bool Discoverable{get;init;}
        /// <summary>The system is settled (<see cref="SettledPolicy"/>): honk reveals are served as known data (3), and no own record carries the
        /// commander's discoverer or mapper credit.</summary>
        internal bool Settled{get;init;}
        internal int PackMax=>Pack.Count==0?-1:Pack[^1];
        /// <summary>
        /// Bodies the commander resolved with the full spectrum scanner. EVIDENCE (TEST 2026-11-17, the owner's FSS pass over a colony system: ledger and
        /// request log): the client reports each resolved body with PUT survey/body/scan <c>bit=2</c> (recorded bits 4), not with survey/body/multiscan
        /// (only the 3 bodies he also targeted are in the multiscan list); a surface mapping adds bit 3 (the one mapped planet holds 12). Served as bitmask 1
        /// these 8 planets came back as "unexplored" after a relog although he had scanned them.
        /// </summary>
        internal HashSet<ulong> Detailed{get;init;}=[];
        /// <summary>The commander's own discovery: an own multiscan, an own FSS scan (<see cref="Detailed"/>) or a honk reveal (bitmask 7, own
        /// discoverer credit). INFERRED for the FSS scan: 7 is the only captured "scanned by this commander" value, and officially an FSS scan is a
        /// full discovery.</summary>
        internal bool Own(ulong id)=>Scanned.Contains(id)||Detailed.Contains(id)||!Settled&&Honked.Contains(id);
        /// <summary>Known with data but not the commander's discovery (bitmask 3): nav beacon or mission data, and in a settled system a honk reveal
        /// (<see cref="SettledPolicy"/>).</summary>
        internal bool Known(ulong id)=>Purchased.Contains(id)||Settled&&Honked.Contains(id);
        /// <summary>The commander is served as the body's discoverer: an own discovery outside a settled system (<see cref="SettledPolicy"/>).</summary>
        internal bool OwnDiscoverer(ulong id)=>!Settled&&Own(id);
        /// <summary>The commander is served as the body's mapper: an own surface mapping outside a settled system (<see cref="SettledPolicy"/>).</summary>
        internal bool OwnMapper(ulong id)=>!Settled&&Mapped.Contains(id);
        /// <summary>Largest body index known from the pack or the ledger (-1: none). The system address itself is index 0.</summary>
        internal int Max=>Math.Max(PackMax,Scanned.Concat(Mapped).Concat(Detailed).Concat(Purchased).Concat(Honked).Select(id=>(int)(id>>55)).DefaultIfEmpty(-1).Max());
    }

    /// <summary>The recorded bit of an FSS scan (PUT survey/body/scan bit=2): see <see cref="SystemView.Detailed"/>.</summary>
    internal const uint DetailedScanBit=NativeMappedBody.DetailedScanBit;
    internal const uint SurfaceScanBit=1u<<3;
    internal static HashSet<ulong> DssBodies(NativeScannedSystem? entry)=>entry?.Mapped
        .Where(value=>(value.Bitmask&SurfaceScanBit)!=0&&(value.BodyAddress&SystemMask)==entry.SystemAddress)
        .Select(value=>value.BodyAddress).ToHashSet()??[];

    internal static SystemView View(AccountState account,ulong system,IReadOnlyList<ushort> pack,IReadOnlyList<NativeSyntheticPlayers.Owner>? pool,bool discoverable,
        bool settled=false)
    {
        var entry=account.NativeExploration.Systems.FirstOrDefault(value=>value.SystemAddress==system);
        return new()
        {
            Account=account,System=system,Pack=pack,Pool=pool,Discoverable=pool is not null&&discoverable,Settled=settled,
            Scanned=entry?.Bodies.Where(id=>(id&SystemMask)==system).ToHashSet()??[],
            Dss=DssBodies(entry),
            // A surface mapping: any recorded bit besides the FSS scan's (which alone is a discovery, not a mapping: no mapper credit).
            Mapped=entry?.Mapped.Where(value=>(value.Bitmask&~DetailedScanBit)!=0).Select(value=>value.BodyAddress).Where(id=>(id&SystemMask)==system).ToHashSet()??[],
            Detailed=entry?.Mapped.Where(value=>(value.Bitmask&DetailedScanBit)!=0&&(value.BodyAddress&SystemMask)==system).Select(value=>value.BodyAddress).ToHashSet()??[],
            Purchased=entry?.Purchased.Where(id=>(id&SystemMask)==system).ToHashSet()??[],
            Honked=entry?.Honked.Where(id=>(id&SystemMask)==system).ToHashSet()??[]
        };
    }

    internal readonly record struct Person(ulong Id,string Hex);
    internal readonly record struct Credit(Person? Discoverer,Person? Mapper,Person? Visitor)
    {
        internal bool Any=>Discoverer is not null||Mapper is not null||Visitor is not null;
    }

    // LOCAL POLICY rates, fitted to the official discoveredby answers of 13 systems (private captures; counts only, distinct bodies):
    // mapped 169/199 public bodies and 21/122 other bodies up to the largest public index; first-discoverer id 0 on 53/62; first footfall
    // on 17/51 public bodies of discoverable systems; one commander maps most bodies of a system.
    private const double MappedPublic=0.85,MappedOther=0.17,LegacyDiscoverer=0.85,Visited=0.33,SystemMapper=0.65,SystemDiscoverer=0.85;

    /// <summary>The credit for body <paramref name="index"/>: own records first, then synthetic (deterministic in the body address).</summary>
    internal static Credit CreditFor(SystemView view,int index)
    {
        var id=((ulong)index<<55)|view.System;
        Person? own=null;
        if(view.OwnDiscoverer(id)||view.OwnMapper(id))
        {
            var account=view.Account;
            var name=string.IsNullOrEmpty(account.Commander.Name)?account.DisplayName:account.Commander.Name;
            if(!string.IsNullOrEmpty(name))own=new(account.NativeUserId,Hex(name));
        }
        // A honk reveal is the commander's own discovery (docs/HONK-REVEAL.md): it wins over a synthetic discoverer like an own multiscan.
        // Not in a settled system (SettledPolicy): its bodies were discovered before him, so only synthetic credit is named there.
        Person? discoverer=view.OwnDiscoverer(id)?own:null,mapper=view.OwnMapper(id)?own:null,visitor=null;
        if(view.Pool is {Count:>0} pool)
        {
            var publicBody=view.Pack.Contains((ushort)index);
            if(discoverer is null&&view.Discoverable)
            {
                var who=Unit(id,1)<SystemDiscoverer?Pick(pool,view.System,2):Pick(pool,id,3);
                discoverer=new(Unit(id,4)<LegacyDiscoverer?0:who.CommanderId,Hex(who.Name));
            }
            // Stars cannot be surface-mapped: the primary (index 0) never carries a mapper.
            var rate=index==0?0:publicBody?MappedPublic:index<=view.PackMax?MappedOther:0;
            if(mapper is null&&Unit(id,5)<rate)
            {
                var who=Unit(id,6)<SystemMapper?Pick(pool,view.System,7):Pick(pool,id,8);
                mapper=new(who.CommanderId,Hex(who.Name));
            }
            if(view.Discoverable&&publicBody&&index>0&&Unit(id,9)<Visited){var who=Pick(pool,id,10);visitor=new(who.CommanderId,Hex(who.Name));}
        }
        return new(discoverer,mapper,visitor);
    }

    /// <summary>survey/info: DSS maps (15), own scans and honk reveals (bitmask 7), nav beacon data (bitmask 3, CAPTURED: official survey/info after PUT
    /// survey/trade/buy, 2026-11-13, where the same bodies were 1 before), public bodies (bitmask 1) and credited bodies up to the largest known
    /// index, ascending, in the official survey/info item order (bitmask, bodyAddr, discoverer, mapper and visitor blocks). Null: no body to list.</summary>
    internal static string? Render(SystemView view)
    {
        var text=new StringBuilder("<data><knownSystems><starSystem><systemAddr>").Append(view.System.ToString(CultureInfo.InvariantCulture)).Append("</systemAddr><bodies>");
        var any=false;
        for(var index=0;index<=Math.Min(view.Max,MaximumBodyIndex);index++)
        {
            var id=((ulong)index<<55)|view.System;
            // INFERRED (docs/HONK-REVEAL.md): a honk reveal takes the own-multiscan form (7 with the own discoverer), the only captured
            // "discovered by this commander" shape.
            // Official full-20261119-221015, survey/info 331: a DSS map survives login as 15. A settled system may
            // have only the pilot's bit 3, without an FSS or multiscan. Restore the data independently of credit.
            var dss=view.Dss.Contains(id);
            var scanned=dss||view.Own(id);
            // A settled system's honk reveal is known data (3), like the nav beacon's (SettledPolicy).
            var purchased=view.Known(id);
            // Index 0 outside the public list is the barycentre: only the commander's own multiscan of the system address lists it.
            if(index==0&&!scanned&&!purchased&&!view.Pack.Contains((ushort)0))continue;
            var credit=CreditFor(view,index);
            if(!scanned&&!purchased&&!view.Pack.Contains((ushort)index)&&!credit.Any)continue;
            text.Append("<item><bitmask>").Append(dss?"15":scanned?"7":purchased?"3":"1").Append("</bitmask><bodyAddr>").Append(id.ToString(CultureInfo.InvariantCulture)).Append("</bodyAddr>");
            Blocks(text,credit);
            text.Append("</item>");any=true;
        }
        return any?text.Append("</bodies></starSystem></knownSystems></data>").ToString():null;
    }

    /// <summary>
    /// survey/info/discoveredby: one item per body (index 0 when the pack lists it, every index from 1 to the largest known), ascending, in
    /// the captured item form: bodyAddr, discoverer block, mapper block, visitor block, organics{totalExpected, unlogged}. The official list
    /// repeats some items and is unordered; each body is listed once here. Organic (exobiology) credit is not modelled (no species data).
    /// </summary>
    internal static string RenderDiscoveredBy(SystemView view)
    {
        var text=new StringBuilder("<data><systemAddr>").Append(view.System.ToString(CultureInfo.InvariantCulture)).Append("</systemAddr><bodies>");
        for(var index=view.Pack.Contains((ushort)0)?0:1;index<=Math.Min(view.Max,MaximumBodyIndex);index++)
        {
            text.Append("<item><bodyAddr>").Append((((ulong)index<<55)|view.System).ToString(CultureInfo.InvariantCulture)).Append("</bodyAddr>");
            Blocks(text,CreditFor(view,index));
            text.Append("<organics><totalExpected>0</totalExpected><unlogged>0</unlogged></organics></item>");
        }
        return text.Append("</bodies></data>").ToString();
    }

    /// <summary>
    /// fleetcarrier/systemmap: viableLocations = the body addresses of indexes 0..largest known (PROVEN: 13 official answers list exactly
    /// 0..N). availableLocations (LOCAL POLICY; the official rule is not derivable) = none in a permit system (official Shinrarta: []),
    /// else the viable locations except one holding <see cref="CarriersPerLocation"/> or more synthetic carriers (they park at body 0).
    /// A system with no known body answers empty lists, as before.
    /// </summary>
    internal static string RenderSystemMap(SystemView view,bool permitLocked,int carriers)
    {
        var max=Math.Min(view.Max,MaximumBodyIndex);
        var system=view.System.ToString(CultureInfo.InvariantCulture);
        var text=new StringBuilder("{\"systemAddress\":").Append(system).Append(",\"availableLocations\":[");
        var first=true;
        if(!permitLocked)
            for(var index=0;index<=max;index++)
            {
                if(index==0&&carriers>=CarriersPerLocation)continue;
                text.Append(first?"":",").Append((((ulong)index<<55)|view.System).ToString(CultureInfo.InvariantCulture));first=false;
            }
        text.Append("],\"viableLocations\":[");
        for(var index=0;index<=max;index++)text.Append(index==0?"":",").Append((((ulong)index<<55)|view.System).ToString(CultureInfo.InvariantCulture));
        return text.Append("]}").ToString();
    }

    private static void Blocks(StringBuilder text,Credit credit)
    {
        if(credit.Discoverer is {} d)
            text.Append("<discovererNames><item>").Append(d.Hex).Append("</item></discovererNames><discoverers>").Append(Item(d))
                .Append("</discoverers><commanderName>").Append(d.Hex).Append("</commanderName>");
        else text.Append("<discoverers></discoverers>");
        if(credit.Mapper is {} m)
            text.Append("<mapperNames><item>").Append(m.Hex).Append("</item></mapperNames><mappers>").Append(Item(m))
                .Append("</mappers><mapperName>").Append(m.Hex).Append("</mapperName>");
        else text.Append("<mappers></mappers>");
        if(credit.Visitor is {} v)
            text.Append("<visitorNames><item>").Append(v.Hex).Append("</item></visitorNames><visitors>").Append(Item(v))
                .Append("</visitors><visitorName>").Append(v.Hex).Append("</visitorName>");
        else text.Append("<visitors></visitors>");
    }
    private static string Item(Person person)=>"<item><id>"+person.Id.ToString(CultureInfo.InvariantCulture)+"</id><xuid>0</xuid><name>"+person.Hex+"</name></item>";
    private static string Hex(string text)=>Convert.ToHexStringLower(Encoding.UTF8.GetBytes(text));
    private static NativeSyntheticPlayers.Owner Pick(IReadOnlyList<NativeSyntheticPlayers.Owner> pool,ulong key,ulong salt)=>pool[(int)(Mix(key,salt)%(ulong)pool.Count)];
    /// <summary>Uniform [0,1) from an address and a salt (SplitMix64 finaliser): stable across runs and platforms.</summary>
    private static double Unit(ulong key,ulong salt)=>(Mix(key,salt)>>11)*(1.0/(1UL<<53));
    private static ulong Mix(ulong key,ulong salt)
    {
        var z=unchecked(key*0x9E3779B97F4A7C15UL+salt*0xBF58476D1CE4E5B9UL+0x5EED5EEDUL);
        z=unchecked((z^(z>>30))*0xBF58476D1CE4E5B9UL);z=unchecked((z^(z>>27))*0x94D049BB133111EBUL);return z^(z>>31);
    }

    /// <summary>The pack's body indexes for <paramref name="system"/> (ascending), [] when the pack lists none, null without usable pack data.</summary>
    internal IReadOnlyList<ushort>? PackBodies(ulong system)
    {
        if(Open() is not {} open)return null;
        var shard=(int)(system&(Shards-1));
        try
        {
            if(!cache.TryGetValue(shard,out var node))
            {
                node=order.AddFirst((shard,LoadShard(open.Root,open.Files,shard)));cache[shard]=node;ShardLoads++;
                while(cache.Count>ShardCapacity){var last=order.Last!;order.RemoveLast();cache.Remove(last.Value.Shard);}
            }
            else{order.Remove(node);order.AddFirst(node);}
            return node.Value.Systems.TryGetValue(system,out var bodies)?bodies:[];
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException)
        {
            // A rebuild may replace survey/ while the server runs: drop this generation and reopen after the backoff.
            source=null;cache.Clear();order.Clear();nextAttempt=clock()+RetrySeconds;
            Report("Survey body shard could not be read; pack bodies are withheld and the open is retried.",error);
            return null;
        }
    }

    internal static string ShardName(int shard)=>"bodies-"+shard.ToString("x2",CultureInfo.InvariantCulture)+".json.gz";

    private (string Root,string Sha256,IReadOnlyDictionary<string,string> Files)? Open()
    {
        if(string.IsNullOrEmpty(directory))return null;
        if(source is not null)return source;
        if(clock()<nextAttempt)return null;
        try
        {
            string? expected;
            using(var pack=JsonDocument.Parse(ReadBounded(Path.Combine(directory,"manifest.json"),MaximumManifest)))
                expected=pack.RootElement.TryGetProperty(ManifestKey,out var key)&&key.ValueKind==JsonValueKind.String?key.GetString()?.ToLowerInvariant():null;
            if(expected is null){nextAttempt=clock()+RetrySeconds;Report("The economy pack names no survey bodies; only local knowledge is served.",null);return null;}
            var root=Path.Combine(directory,"survey");
            var bytes=ReadBounded(Path.Combine(root,"manifest.json"),MaximumManifest);
            if(Convert.ToHexStringLower(SHA256.HashData(bytes))!=expected)throw new InvalidDataException("survey/manifest.json does not match the pack's "+ManifestKey+".");
            using var manifest=JsonDocument.Parse(bytes);var value=manifest.RootElement;
            if(value.GetProperty("format").GetString()!=Format||value.GetProperty("shards").GetInt32()!=Shards)throw new InvalidDataException("Unsupported survey bodies manifest.");
            var files=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var file in value.GetProperty("files").EnumerateObject())
            {
                var hash=file.Value.GetString()??"";
                if(hash.Length!=64||!hash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Invalid survey file entry.");
                files[file.Name]=hash.ToLowerInvariant();
            }
            for(var shard=0;shard<Shards;shard++)if(!files.ContainsKey(ShardName(shard)))throw new InvalidDataException("The survey manifest lacks a shard.");
            source=(root,expected,files);reported=null;
            return source;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            nextAttempt=clock()+RetrySeconds;Report("Survey bodies are unavailable; only local knowledge is served.",error);
            return null;
        }
    }

    private static Dictionary<ulong,ushort[]> LoadShard(string root,IReadOnlyDictionary<string,string> files,int shard)
    {
        var name=ShardName(shard);
        var compressed=ReadBounded(Path.Combine(root,name),MaximumCompressed);
        if(Convert.ToHexStringLower(SHA256.HashData(compressed))!=files[name])throw new InvalidDataException(name+" does not match the survey manifest.");
        byte[] bytes;
        using(var input=new GZipStream(new MemoryStream(compressed,false),CompressionMode.Decompress))using(var output=new MemoryStream())
        {
            var buffer=new byte[81920];int read;
            while((read=input.Read(buffer,0,buffer.Length))>0)
            {
                if(output.Length+read>MaximumShard)throw new InvalidDataException(name+" exceeds its decompressed bound.");
                output.Write(buffer,0,read);
            }
            bytes=output.ToArray();
        }
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var value=document.RootElement;
        if(value.GetProperty("format").GetString()!=ShardFormat||value.GetProperty("shard").GetInt32()!=shard)throw new InvalidDataException(name+" is not its survey shard.");
        var systems=new Dictionary<ulong,ushort[]>();
        foreach(var item in value.GetProperty("systems").EnumerateObject())
        {
            if(!ulong.TryParse(item.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||address>SystemMask
                ||(int)(address&(Shards-1))!=shard||item.Value.ValueKind!=JsonValueKind.Array||item.Value.GetArrayLength()>MaximumBodyIndex+1)
                throw new InvalidDataException(name+" has an invalid system entry.");
            var bodies=new ushort[item.Value.GetArrayLength()];var i=0;var previous=-1;
            foreach(var entry in item.Value.EnumerateArray())
            {
                var index=entry.GetInt32();
                if(index<=previous||index>MaximumBodyIndex)throw new InvalidDataException(name+" has an invalid body index.");
                bodies[i++]=(ushort)index;previous=index;
            }
            systems[address]=bodies;
        }
        return systems;
    }

    private static byte[] ReadBounded(string path,long maximum)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(file.Length is <=0||file.Length>maximum)throw new InvalidDataException(Path.GetFileName(path)+" has an invalid length.");
        var bytes=new byte[(int)file.Length];file.ReadExactly(bytes);return bytes;
    }

    private void Report(string message,Exception? error)
    {
        if(reported==message+error?.Message)return;
        reported=message+error?.Message;
        OfflineDiagnostics.Current?.Write(error is null?"info":"warning","data.authority","survey.unavailable",message,exception:error);
    }
}
