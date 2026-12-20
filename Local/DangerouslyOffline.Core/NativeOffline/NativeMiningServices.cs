using System.Globalization;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Ring mining on the server (design notes; official capture full-20261119-231024: laser mining,
/// a seismic core crack and a long refinery run in one ring). Weapon type, prospecting, yields, fragment physics and pirates are client-side;
/// the server sees only these routes.
/// <para>
/// GET asteroid/list and GET motherlode/list (cmdrId, bodyAddr; empty body) answer the XML declaration and
/// <c>&lt;data&gt;&lt;asteroids|motherlodes&gt;&lt;item&gt;&lt;cellId/&gt;&lt;asteroidId|motherlodeId/&gt;&lt;/item&gt;…&lt;/…&gt;&lt;/data&gt;</c>.
/// EVIDENCE: they are "already used" lists, not "available" lists: asteroid/list returned exactly the asteroid mined 34 minutes earlier (empty
/// before any mining), and motherlode/list grew from 13 to 14 items after a crack, the cracked core included. The client uses them so a
/// depleted asteroid or a cracked core does not come back.
/// </para>
/// <para>
/// PUT asteroid/mine (cmdrId, bodyAddr, cellId, asteroidId; empty body) is sent on the first laser or abrasion hit on an asteroid (also on a
/// cracked core's fragment: the same cellId and id as the core); PUT motherlode/mine (cmdrId, bodyAddr, cellId, motherlodeId) on a seismic
/// crack. Both answer 204 with an empty body (EVIDENCE: 4 and 2 calls). The second motherlode/mine named the same body, cell and id 23 minutes
/// after the first, 4 s after the journal's StartJump and 1 s before SupercruiseEntry, with no second AsteroidCracked in the journal (only one,
/// at the first call): INFERENCE, the client re-sent its cracked set when leaving the ring; it is not a second crack.
/// It was answered 204 (no list was captured after it). cellId is signed (most captured values are negative). The two kinds are kept apart: a
/// fragment's asteroid record does not list the core as cracked, and the reverse. Static RE (exobiology-mining-protocol-334925.md section 2):
/// the client sends mine with Accept: none/none, adds the pair to its own set without waiting, and never reads the reply. POLICY: a malformed
/// field (bodyAddr, cellId, id) is acknowledged 204 without a change and logged (<c>asteroid|motherlode.mine.invalid</c>); verb and identity
/// keep their usual 405 and 401.
/// </para>
/// <para>
/// POLICY (expiry): a record leaves its list <see cref="NativeMiningLedger.LifetimeSeconds"/> (48 h) after it was first written.
/// INFERENCE: official records expire oldest first (a list of 44 cores lost its first item within 70 minutes with nothing added; 12 of 13
/// items were replaced between two captures 25 days apart); a steady list of about 44 that loses one item per 70 minutes suggests about two
/// days. POLICY: the ledger is per commander (the official motherlode list also held cores this commander never cracked, so the official one
/// is probably shared per body; for a single player the two are the same). The order served is insertion order, oldest first (EVIDENCE: the
/// expired item was the first; the official order is otherwise neither insertion order nor sorted by cellId). A repeated mine call is
/// idempotent (no second record, the first time kept). Bounds: <see cref="NativeMiningLedger.MaximumPerBody"/> records per body and kind and
/// <see cref="NativeMiningLedger.MaximumRecords"/> per kind, oldest dropped first. A list read changes nothing (expired records are skipped,
/// and removed by the next mine call).
/// </para>
/// <para>PUT cargo/refinery/process is answered by <see cref="NativeRefinery"/>.</para>
/// </summary>
internal static class NativeMiningServices
{
    internal const string AsteroidList="/2.0/elite/asteroid/list",MotherlodeList="/2.0/elite/motherlode/list",
        AsteroidMine="/2.0/elite/asteroid/mine",MotherlodeMine="/2.0/elite/motherlode/mine";
    internal const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clockMilliseconds)
    {
        switch(path)
        {
            case AsteroidList or MotherlodeList:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
                var motherlodes=path==MotherlodeList;
                var bodyAddress=ULong(query,"bodyAddr");
                return List(motherlodes,account.NativeMining?.Listed(motherlodes,bodyAddress,clockMilliseconds()/1000)??[]);
            }
            case AsteroidMine or MotherlodeMine:
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
                var motherlodes=path==MotherlodeMine;
                var kind=motherlodes?"motherlode":"asteroid";
                ulong bodyAddress;long cell,id;
                try{bodyAddress=ULong(query,"bodyAddr");cell=Long(query,"cellId");id=Long(query,kind+"Id",0,int.MaxValue);}
                catch(NativeDataException error)when(error.Status==400)
                {
                    // POLICY (core-mining spec draft; static RE: the client sends Accept: none/none and never reads this reply): a malformed
                    // record is acknowledged without a change and logged, never refused.
                    OfflineDiagnostics.Current?.Write("warning","mining",kind+".mine.invalid","A mined-rock record with an invalid field was ignored.",
                        new Dictionary<string,string?>{["reason"]=error.Message});
                    return new(204,"");
                }
                if((account.NativeMining??=new()).Mark(motherlodes,bodyAddress,cell,id,clockMilliseconds()/1000))
                    OfflineDiagnostics.Current?.Write("info","mining",kind+".mine","A mined rock was recorded.",
                        new Dictionary<string,string?>{["bodyAddr"]=bodyAddress.ToString(CultureInfo.InvariantCulture),
                            ["listed"]=account.NativeMining.Count(motherlodes,bodyAddress).ToString(CultureInfo.InvariantCulture)});
                return new(204,"");
            }
            case NativeRefinery.Process:
                return NativeRefinery.Handle(account,method,query,body,clockMilliseconds);
            case NativeRefinery.Vent or NativeRefinery.Convert:
                return NativeRefinery.HandleBin(account,path,method,query,clockMilliseconds);
            case RefineryList or RefineryTrade or CargoTransfer:
                return Unserved(account,method,path,query);
            default:
                return null;
        }
    }

    /// <summary>
    /// Client routes next to mining without a local model, never captured. STATIC RE (client 334925, docs/MINING-REFINERY.md): refinery/list and
    /// refinery/trade (the station Refinery Contact, RefineryContact_* texts) and cargo/transfer (FUN_142e2c520; probably the ship/carrier or SRV
    /// cargo transfer screen).
    /// </summary>
    internal const string RefineryList="/2.0/elite/refinery/list",RefineryTrade="/2.0/elite/refinery/trade",CargoTransfer="/2.0/elite/cargo/transfer";
    /// <summary>The routes already logged, per diagnostic log (a new log, as after a restart, logs each route once again).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OfflineDiagnosticLog,System.Collections.Concurrent.ConcurrentDictionary<string,byte>> Logged=new();

    /// <summary>
    /// 404 for an unserved route of <see cref="RefineryList"/>, <see cref="RefineryTrade"/> and <see cref="CargoTransfer"/>, never the retried 501
    /// (the project's unserved-route convention: the client stops retrying a 4xx). One <c>mining.route.unserved</c> warning per route and log
    /// (route, method and the query field names without identity and token fields), so a polling screen cannot flood the log. Identity keeps its 401.
    /// </summary>
    private static NativeDataReply Unserved(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query)
    {
        NativeProfileData.OwnCommander(account,query);
        if(OfflineDiagnostics.Current is {} log&&Logged.GetValue(log,_=>new()).TryAdd(path,0))
            log.Write("warning","business.mining","mining.route.unserved","Mining-adjacent route without a local model; answered 404 (the client stops retrying a 4xx). Logged once per route.",
                new Dictionary<string,string?>
                {
                    ["route"]=path,["method"]=NativePlanetaryMining.Bounded(method),
                    ["fields"]=string.Join(",",query.Keys.Where(key=>key is not("cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken"))
                        .Order(StringComparer.Ordinal).Take(16).Select(NativePlanetaryMining.Bounded))
                });
        throw new NativeDataException(404,"This route is not served locally.");
    }

    /// <summary>The captured list document. An empty list renders as an open and a close tag (<c>&lt;asteroids&gt;&lt;/asteroids&gt;</c>).</summary>
    internal static NativeDataReply List(bool motherlodes,IEnumerable<NativeMinedRock> records)
    {
        var list=new XElement(motherlodes?"motherlodes":"asteroids","");
        foreach(var record in records)
            list.Add(new XElement("item",new XElement("cellId",record.CellId),new XElement(motherlodes?"motherlodeId":"asteroidId",record.Id)));
        return new(200,XmlHeader+new XElement("data",list).ToString(SaveOptions.DisableFormatting));
    }
}

/// <summary>A commander's ring-mining state (not part of the savegame): the asteroids mined and the cores cracked per body, and the refinery bins per ship (<see cref="NativeRefinery"/>). Null in older state
/// files and until the first mining request; omitted while null.</summary>
public sealed partial class NativeMiningLedger
{
    internal const int MaximumRecords=4096,MaximumPerBody=256;
    /// <summary>POLICY: a mined asteroid or a cracked core is listed for 48 hours (see <see cref="NativeMiningServices"/>).</summary>
    internal const long LifetimeSeconds=48*3600;
    /// <summary>Asteroids hit by a mining tool, oldest first (asteroid/list).</summary>
    public List<NativeMinedRock> Asteroids{get;set;}=[];
    /// <summary>Cracked cores, oldest first (motherlode/list).</summary>
    public List<NativeMinedRock> Motherlodes{get;set;}=[];

    internal IEnumerable<NativeMinedRock> Listed(bool motherlodes,ulong body,long nowUnix)=>
        (motherlodes?Motherlodes:Asteroids).Where(value=>value.BodyAddress==body&&Live(value,nowUnix)).ToArray();
    private static bool Live(NativeMinedRock value,long nowUnix)=>nowUnix-value.Unix<LifetimeSeconds;

    /// <summary>Records a mined rock; false when it is already listed (the first record and its time are kept).</summary>
    internal bool Mark(bool motherlodes,ulong body,long cell,long id,long nowUnix)
    {
        var list=motherlodes?Motherlodes:Asteroids;
        list.RemoveAll(value=>!Live(value,nowUnix));
        if(list.Any(value=>value.BodyAddress==body&&value.CellId==cell&&value.Id==id))return false;
        list.Add(new(){BodyAddress=body,CellId=cell,Id=id,Unix=nowUnix});
        if(list.Count(value=>value.BodyAddress==body)>MaximumPerBody)list.Remove(list.First(value=>value.BodyAddress==body));
        if(list.Count>MaximumRecords)list.RemoveRange(0,list.Count-MaximumRecords);
        return true;
    }
    internal int Count(bool motherlodes,ulong body)=>(motherlodes?Motherlodes:Asteroids).Count(value=>value.BodyAddress==body);

    internal static bool Valid(NativeMiningLedger? ledger)=>ledger is null||ledger.ValidRocks()&&ledger.ValidRefineries()&&ledger.ValidDeposits()&&ledger.ValidHolds();
    private bool ValidRocks()=>Asteroids is {Count:<=MaximumRecords} asteroids&&Motherlodes is {Count:<=MaximumRecords} motherlodes
        &&asteroids.Concat(motherlodes).All(value=>value is {Id:>=0 and <=int.MaxValue,BodyAddress:not 0,Unix:>=0});
}
public sealed class NativeMinedRock
{
    public ulong BodyAddress{get;set;}
    public long CellId{get;set;}
    public long Id{get;set;}
    /// <summary>When it was first mined (Unix seconds).</summary>
    public long Unix{get;set;}
}
