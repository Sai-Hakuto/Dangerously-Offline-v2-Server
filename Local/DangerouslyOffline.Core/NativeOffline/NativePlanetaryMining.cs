using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Rhino rig (planetary surface) mining, slice R2 (docs/srv/RHINO.md). Deposit placement, scanner pulses, rig drilling, efficiency and the HUD
/// are client-side; the server sees three routes (STATIC, exe 334925, RHINO-MINING-FEASIBILITY.md section 2):
/// <list type="bullet">
/// <item><c>GET mining/planetary/checkdeposit?bodyAddr&amp;depositId</c> when a rig starts or continues drilling (FUN_14201f850). While it is
/// pending the rig keeps drilling; a failed request takes that progress back and finishes the rig (FUN_141fe01b0). No reply-body parser was found
/// on that path (INFERENCE: a 2xx is enough). POLICY: 200 <c>{}</c>, also for a depleted deposit while <see cref="RefuseDepleted"/> is false
/// (the client learns the depletion from activedeposits); a log line <c>mining.planetary.checkdeposit</c> per call.</item>
/// <item><c>PUT mining/planetary/extract?bodyAddr&amp;depositId&amp;chunks</c> after progress, chunks = (progress - lastReported) × chunksPerLoad
/// (FUN_14202cdc0). No reader of the reply was found (INFERENCE: acknowledge only). POLICY: 204, the deposit loses chunks / <see cref="DepositChunks"/>
/// of its remaining fraction (never below 0); a malformed field is acknowledged 204 without a change and logged
/// (<c>mining.planetary.extract.invalid</c>), like asteroid/mine: a deferred report is never refused.</item>
/// <item><c>PUT mining/planetary/activedeposits</c> (CSV body of body addresses, about every 10 minutes). EVIDENCE (full-20261107-105116): one
/// object per requested body, <c>{depositIndex: remaining fraction 0..1}</c>, <c>{}</c> for a body with no worked deposit. Served from the ledger:
/// only deposits below full are listed (a depleted one as 0). INFERENCE: the depositId of checkdeposit/extract is that depositIndex.</item>
/// </list>
/// POLICY (regeneration): a worked deposit returns to full <see cref="RegenSeconds"/> (24 real hours) after its last extraction; the record is
/// then skipped on read and pruned on the next write. POLICY (scope): per commander (the official map is shared by all players; for a single
/// player the two are the same). Bounds: <see cref="NativeMiningLedger.MaximumDeposits"/> records, the least recently worked dropped first.
/// </summary>
internal static class NativePlanetaryMining
{
    internal const string CheckDeposit="/2.0/elite/mining/planetary/checkdeposit",Extract="/2.0/elite/mining/planetary/extract";
    /// <summary>
    /// The chunks a full deposit yields before it is depleted: the served PlanetaryDepositMediumAverageCapacity (1400, <see cref="SavegameConstants"/>),
    /// one capacity unit per chunk. EVIDENCE (every captured activedeposits reply; docs/srv/RHINO.md "Depletion"): 546 of 2,390 distinct captured
    /// fractions below full are exactly 1 - k/C with an integer C inside the served capacity ranges (Low 600, Medium 1400, High 2200, ±25%), k mostly
    /// a multiple of PlanetaryMining_ChunksPerFullLoad 12 (k = 12 in 228 of them); a random fraction never fits. So one rig load (12 chunks) takes
    /// 12/C of a deposit. POLICY: the client rolls each deposit's density class and capacity and never sends them, so every deposit has the Medium
    /// average: one load takes 12/1400 (0.86 %), a deposit lasts 116 full loads.
    /// </summary>
    internal static double DepositChunks=>depositChunks;
    /// <summary>POLICY: a worked deposit is full again 24 real hours after its last extraction.</summary>
    internal const long RegenSeconds=24*3600;
    /// <summary>POLICY (live-test item): false = a depleted deposit's checkdeposit is still 200 (lenient); true = 409, which (STATIC control flow)
    /// should stop the rig at once with no minerals. Switch only after a live test shows the client keeps drilling a depleted deposit.</summary>
    internal const bool RefuseDepleted=false;
    /// <summary>Upper bound of one extract's chunks (a report above it is treated as malformed).</summary>
    internal const double MaximumChunks=10_000;

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> unixNow)
    {
        switch(path)
        {
            case CheckDeposit:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.OwnCommander(account,query);
                ulong bodyAddress;uint deposit;
                try{NativeProfileData.NoBody(body);bodyAddress=NativeStationModel.ULong(query,"bodyAddr");deposit=DepositId(query);}
                catch(NativeDataException error)when(error.Status==400)
                {
                    // POLICY: a failed check stops the rig (STATIC), so a malformed check is answered like a full deposit and logged.
                    Log("warning","mining.planetary.checkdeposit.invalid","A planetary deposit check with an invalid field was answered 200.",query,
                        new(){["reason"]=error.Message});
                    return NativeDataReply.Json(new JsonObject());
                }
                var remaining=account.NativeMining?.Remaining(bodyAddress,deposit,unixNow())??1;
                var depleted=remaining<=0;
                Log("info","mining.planetary.checkdeposit","A rig checked a planetary deposit.",query,new()
                    {["remaining"]=Fraction(remaining),["answer"]=depleted&&RefuseDepleted?"409":"200"});
                if(depleted&&RefuseDepleted)throw new NativeDataException(409,"The planetary deposit is depleted.");
                return NativeDataReply.Json(new JsonObject());
            }
            case Extract:
            {
                NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
                ulong bodyAddress;uint deposit;double chunks;
                try
                {
                    NativeProfileData.NoBody(body);
                    bodyAddress=NativeStationModel.ULong(query,"bodyAddr");deposit=DepositId(query);
                    if(!double.TryParse(NativeProfileData.Field(query,"chunks"),NumberStyles.Float,CultureInfo.InvariantCulture,out chunks)
                        ||!double.IsFinite(chunks)||chunks is <0 or >MaximumChunks)throw new NativeDataException(400,"Invalid native field: chunks");
                }
                catch(NativeDataException error)when(error.Status==400)
                {
                    Log("warning","mining.planetary.extract.invalid","A planetary extract report with an invalid field was ignored (answered 204).",query,
                        new(){["reason"]=error.Message});
                    return new(204,"");
                }
                var record=(account.NativeMining??=new()).ExtractDeposit(bodyAddress,deposit,chunks,unixNow());
                Log("info","mining.planetary.extract","A rig extracted from a planetary deposit.",query,new()
                {
                    ["remaining"]=Fraction(record.Remaining),
                    ["totalChunks"]=record.Chunks.ToString("0.######",CultureInfo.InvariantCulture),
                    ["depositCapacity"]=DepositChunks.ToString(CultureInfo.InvariantCulture)
                });
                return new(204,"");
            }
            case NativeAuxiliaryServices.ActiveDeposits:
            {
                // Body: CSV of body addresses; one object per requested body (first occurrence order), {} when no deposit is worked.
                NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
                var reply=new JsonObject();var now=unixNow();
                foreach(var id in NativeAuxiliaryServices.Ids(Encoding.ASCII.GetString(body),ulong.MaxValue))
                {
                    var deposits=new JsonObject();
                    foreach(var record in account.NativeMining?.Worked(id,now)??[])deposits[record.DepositId.ToString(CultureInfo.InvariantCulture)]=Math.Round(record.Remaining,6);
                    reply[id.ToString(CultureInfo.InvariantCulture)]=deposits;
                }
                return NativeDataReply.Json(reply);
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// The planetary mining game constants of GET commander/savegame (top-level <c>constants</c>), in the captured order and as quoted strings.
    /// EVIDENCE: full-20261213-132738 body 130 (semver 4.5.0.0) and full-20261107-105116 body 14560 (4.4.2.1) hold the same 235 constants;
    /// these 43 are their PlanetaryDeposit* and PlanetaryMining_* members. The client takes deposit capacity, rig base time, chunks per full
    /// load and the efficiency curves from them: without them (the served <c>constants</c> was empty) a Rhino deposit showed "0 of 0" and a
    /// rig efficiency 0 and progress 0 (owner report 2026-12-19, client 337764). POLICY: only this subset is served; the other 192 captured
    /// constants (loans, insurance, Thargoid scouts, DamagedMarketsEnable, ...) stay absent until the owner decides, because they change
    /// other features. ChunksPerFullLoad 12 is the client's chunks per rig load; MediumAverageCapacity is <see cref="DepositChunks"/>.
    /// </summary>
    internal static readonly (string Key,string Value)[] SavegameConstants=
    [
        ("PlanetaryDepositReplenishmentDelaySeconds","300"),("PlanetaryDepositReplenishmentCurveRootCoefficient","3"),
        ("PlanetaryDepositReplenishmentDurationCapacityMultiplier","2.4"),("PlanetaryDepositMaximumReplenishmentDelaySeconds","3024000"),
        ("PlanetaryDepositLowAverageReplenishmentDelaySeconds","1209600"),("PlanetaryDepositLowReplenishmentDelayRangeProportion","0.25"),
        ("PlanetaryDepositMediumAverageReplenishmentDelaySeconds","1814400"),("PlanetaryDepositMediumReplenishmentDelayRangeProportion","0.25"),
        ("PlanetaryDepositHighAverageReplenishmentDelaySeconds","2419200"),("PlanetaryDepositHighReplenishmentDelayRangeProportion","0.3"),
        ("PlanetaryDepositLowAverageCapacity","600"),("PlanetaryDepositLowCapacityRangeProportion","0.25"),
        ("PlanetaryDepositMediumAverageCapacity","1400"),("PlanetaryDepositMediumCapacityRangeProportion","0.25"),
        ("PlanetaryDepositHighAverageCapacity","2200"),("PlanetaryDepositHighCapacityRangeProportion","0.25"),
        ("PlanetaryMining_MiningBaseTime","300"),("PlanetaryMining_ChunksPerFullLoad","12"),
        ("PlanetaryMining_MinUnitPropPerChunk","0.9"),("PlanetaryMining_MaxUnitPropPerChunk","0.99"),
        ("PlanetaryMining_MicroresourceChancePerChunk","0.65"),("PlanetaryMining_EnergyForFullRigCharge","5"),
        ("PlanetaryMining_OverchargeBleedDelay","10"),("PlanetaryMining_OverchargeBleedRate","5"),
        ("PlanetaryMining_DensityEfficiency_High","1"),("PlanetaryMining_DensityEfficiency_Medium","1"),("PlanetaryMining_DensityEfficiency_Low","1"),
        ("PlanetaryMining_TempEfficiency_Low_PessimalThreshold","10"),("PlanetaryMining_TempEfficiency_Low_OptimalThreshold","55"),
        ("PlanetaryMining_TempEfficiency_Low_PessimalValue","0.5"),("PlanetaryMining_TempEfficiency_Low_ScalingPower","0.8"),
        ("PlanetaryMining_TempEfficiency_High_PessimalThreshold","750"),("PlanetaryMining_TempEfficiency_High_OptimalThreshold","550"),
        ("PlanetaryMining_TempEfficiency_High_PessimalValue","0.6"),("PlanetaryMining_TempEfficiency_High_ScalingPower","0.8"),
        ("PlanetaryMining_OverchargeEfficiency_OptimalThreshold","1.01"),("PlanetaryMining_OverchargeEfficiency_PessimalThreshold","3"),
        ("PlanetaryMining_OverchargeEfficiency_PessimalValue","0.01"),("PlanetaryMining_OverchargeEfficiency_ScalingPower","0.9"),
        ("PlanetaryMining_HealthEfficiency_OptimalThreshold","1"),("PlanetaryMining_HealthEfficiency_PessimalThreshold","0.01"),
        ("PlanetaryMining_HealthEfficiency_PessimalValue","1"),("PlanetaryMining_HealthEfficiency_ScalingPower","1"),
    ];
    // After SavegameConstants: static fields initialise in text order.
    private static readonly double depositChunks=double.Parse(SavegameConstants.Single(value=>value.Key=="PlanetaryDepositMediumAverageCapacity").Value,
        NumberStyles.Float,CultureInfo.InvariantCulture);

    /// <summary>The served savegame with <see cref="SavegameConstants"/> in its top-level <c>constants</c> (created when absent; a member already
    /// present is kept). A document that is not a JSON object, or whose <c>constants</c> is not an object, is returned unchanged.</summary>
    internal static string ComposeConstants(string document)
    {
        if(JsonNode.Parse(document) is not JsonObject root)return document;
        if(root["constants"] is not JsonObject constants)
        {
            if(root.ContainsKey("constants"))return document;
            root["constants"]=constants=new JsonObject();
        }
        foreach(var (key,value) in SavegameConstants)
            if(!constants.ContainsKey(key))constants[key]=value;
        return root.ToJsonString();
    }

    private static uint DepositId(IReadOnlyDictionary<string,string> query)=>
        uint.TryParse(NativeProfileData.Field(query,"depositId"),NumberStyles.None,CultureInfo.InvariantCulture,out var value)
            ?value:throw new NativeDataException(400,"Invalid native field: depositId");
    private static string Fraction(double value)=>value.ToString("0.######",CultureInfo.InvariantCulture);

    /// <summary>A bounded log line naming the rig fields and every other query field name (identity and token fields dropped).</summary>
    private static void Log(string level,string name,string message,IReadOnlyDictionary<string,string> query,Dictionary<string,string?> fields)
    {
        if(OfflineDiagnostics.Current is not {} log)return;
        foreach(var key in new[]{"bodyAddr","depositId","chunks"})
            if(query.TryGetValue(key,out var value))fields[key]=Bounded(value);
        fields["otherFields"]=string.Join(",",query.Keys.Where(key=>key is not("bodyAddr" or "depositId" or "chunks" or "cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken"))
            .Order(StringComparer.Ordinal).Take(16).Select(Bounded));
        log.Write(level,"business.mining",name,message,fields);
    }
    internal static string Bounded(string value)=>new(value.Take(32).Select(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '.' or '-' or '_'?ch:'?').ToArray());
}

public sealed partial class NativeMiningLedger
{
    internal const int MaximumDeposits=1024;
    /// <summary>Worked Rhino-rig deposits (<see cref="NativePlanetaryMining"/>), the least recently worked first. Null (omitted) until the first extract.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public List<NativePlanetaryDeposit>? Deposits{get;set;}

    private static bool Live(NativePlanetaryDeposit record,long nowUnix)=>nowUnix-record.Unix<NativePlanetaryMining.RegenSeconds;
    /// <summary>The deposit's remaining fraction now: 1 when never worked or regenerated.</summary>
    internal double Remaining(ulong body,uint deposit,long nowUnix)=>
        Deposits?.FirstOrDefault(value=>value.BodyAddress==body&&value.DepositId==deposit) is {} record&&Live(record,nowUnix)?record.Remaining:1;
    /// <summary>The body's worked deposits (below full, not regenerated), by deposit id.</summary>
    internal IEnumerable<NativePlanetaryDeposit> Worked(ulong body,long nowUnix)=>
        (Deposits??[]).Where(value=>value.BodyAddress==body&&Live(value,nowUnix)&&value.Remaining<1).OrderBy(value=>value.DepositId).ToArray();

    /// <summary>Takes <paramref name="chunks"/> from the deposit (a regenerated record starts full again) and returns its record.</summary>
    internal NativePlanetaryDeposit ExtractDeposit(ulong body,uint deposit,double chunks,long nowUnix)
    {
        var list=Deposits??=[];
        list.RemoveAll(value=>!Live(value,nowUnix));
        var record=list.FirstOrDefault(value=>value.BodyAddress==body&&value.DepositId==deposit);
        if(record is null)record=new(){BodyAddress=body,DepositId=deposit,Remaining=1};
        else list.Remove(record);
        record.Remaining=Math.Clamp(record.Remaining-chunks/NativePlanetaryMining.DepositChunks,0,1);
        record.Chunks=Math.Min(record.Chunks+chunks,1e9);
        record.Unix=Math.Max(record.Unix,nowUnix);
        list.Add(record);
        if(list.Count>MaximumDeposits)list.RemoveRange(0,list.Count-MaximumDeposits);
        return record;
    }

    private bool ValidDeposits()=>Deposits is null||Deposits is {Count:<=MaximumDeposits} deposits
        &&deposits.All(value=>value is {BodyAddress:not 0}&&double.IsFinite(value.Remaining)&&value.Remaining is >=0 and <=1
            &&double.IsFinite(value.Chunks)&&value.Chunks is >=0 and <=1e9&&value.Unix>=0)
        &&deposits.Select(value=>(value.BodyAddress,value.DepositId)).Distinct().Count()==deposits.Count;
}
public sealed class NativePlanetaryDeposit
{
    public ulong BodyAddress{get;set;}
    public uint DepositId{get;set;}
    /// <summary>Remaining fraction 0..1 (1 = full).</summary>
    public double Remaining{get;set;}
    /// <summary>The chunks reported since the record was (re)created; diagnostics only.</summary>
    public double Chunks{get;set;}
    /// <summary>The last extraction (Unix seconds); the deposit is full again <see cref="NativePlanetaryMining.RegenSeconds"/> later.</summary>
    public long Unix{get;set;}
}
