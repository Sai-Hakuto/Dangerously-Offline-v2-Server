using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The server-owned Powerplay S1 settings (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D8; GameSettingsRegistry rows). Read once from the
/// environment; an invalid value is logged and its default is used (never a refusal to start). Tests use <see cref="Use"/>.
/// </summary>
internal sealed record NativePowerplayPolicy(int LeaveCooldownHours,int DefectLockDays,int ProbationAssignments,int DefectCarryPercent,double MeritRate,bool Contact)
{
    internal const string LeaveCooldownVariable="EDO_POWERPLAY_LEAVE_COOLDOWN_HOURS",DefectLockVariable="EDO_POWERPLAY_DEFECT_LOCK_DAYS",
        ProbationVariable="EDO_POWERPLAY_PROBATION_ASSIGNMENTS",DefectCarryVariable="EDO_POWERPLAY_DEFECT_CARRY_PERCENT",
        MeritRateVariable="EDO_POWERPLAY_MERIT_RATE",ContactVariable="EDO_POWERPLAY_CONTACT";
    /// <summary>POLICY defaults (§0 D8). The client says nothing about a pause after leaving and shows a refused pledge as a joined power until its menu is
    /// closed, so there is none by default (24 h before 2026-12-29); the defect lock is the client's "$#Value; days" (source untraced).</summary>
    internal static readonly NativePowerplayPolicy Default=new(0,7,2,50,1.0,true);
    internal const string TrialVariable="EDO_POWERPLAY_TEST_ASSIGNMENTS";
    internal bool TrialAssignments { get; init; }
    /// <summary>The accepted merit rates (an enum setting: the settings contract checks whole numbers only).</summary>
    internal static readonly string[] MeritRates=["0.25","0.5","1","1.5","2","3","4"];

    private static readonly Lazy<NativePowerplayPolicy> environment=new(()=>Parse(Environment.GetEnvironmentVariable));
    private static readonly AsyncLocal<NativePowerplayPolicy?> overridden=new();
    /// <summary>The policy in force: a test override of this flow, else the environment's.</summary>
    internal static NativePowerplayPolicy Current=>overridden.Value??environment.Value;
    /// <summary>Test seam: <paramref name="policy"/> applies to this flow until the returned scope is disposed.</summary>
    internal static IDisposable Use(NativePowerplayPolicy policy){var previous=overridden.Value;overridden.Value=policy;return new Scope(()=>overridden.Value=previous);}
    private sealed class Scope(Action restore):IDisposable{public void Dispose()=>restore();}

    internal static NativePowerplayPolicy Parse(Func<string,string?> read)
    {
        var policy=new NativePowerplayPolicy(Whole(read,LeaveCooldownVariable,Default.LeaveCooldownHours,0,720),Whole(read,DefectLockVariable,Default.DefectLockDays,0,60),
            Whole(read,ProbationVariable,Default.ProbationAssignments,0,10),Whole(read,DefectCarryVariable,Default.DefectCarryPercent,0,100),Rate(read(MeritRateVariable)),
            Mode(read(ContactVariable))){TrialAssignments=read(TrialVariable)=="1"};
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.policy","Powerplay settings in force.",policy.Fields());
        return policy;
    }
    internal Dictionary<string,string?> Fields()=>new()
    {
        ["leaveCooldownHours"]=Text(LeaveCooldownHours),["defectLockDays"]=Text(DefectLockDays),["probationAssignments"]=Text(ProbationAssignments),
        ["trialAssignments"]=TrialAssignments?"1":"0",
        ["defectCarryPercent"]=Text(DefectCarryPercent),["meritRate"]=MeritRate.ToString(CultureInfo.InvariantCulture),["contact"]=Contact?"on":"probe",
    };
    private static string Text(int value)=>value.ToString(CultureInfo.InvariantCulture);
    private static int Whole(Func<string,string?> read,string name,int fallback,int minimum,int maximum)
    {
        var text=read(name);
        if(string.IsNullOrWhiteSpace(text))return fallback;
        if(int.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>=minimum&&value<=maximum)return value;
        return Invalid(name,fallback);
    }
    private static double Rate(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return Default.MeritRate;
        var trimmed=text.Trim();
        return MeritRates.Contains(trimmed,StringComparer.Ordinal)?double.Parse(trimmed,CultureInfo.InvariantCulture):Invalid(MeritRateVariable,Default.MeritRate);
    }
    private static bool Mode(string? text)=>(text??"").Trim().ToLowerInvariant() switch{""or"on"=>true,"probe"=>false,_=>Invalid(ContactVariable,true)};
    private static T Invalid<T>(string name,T fallback)
    {
        OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.policy.invalid",$"{name} is invalid; using the default.",
            new Dictionary<string,string?>{["setting"]=name});
        return fallback;
    }
}

/// <summary>
/// What S1 reads from the served powers/list catalogue (game definitions): each power's three Powerplay commodities and the hand-in merits and
/// microresource lists. Lenient: a missing member keeps the captured value (POWERPLAY-PACK.md), so a valid pack is never refused for S1.
/// </summary>
internal sealed record NativePowerplayCatalogue(IReadOnlyDictionary<uint,NativePowerplayCatalogue.Commodities> Powers,long MeritsPerCommodity,long MeritsPerResource,
    IReadOnlySet<uint> CollectionResources,IReadOnlySet<uint> DeliveryResources)
{
    /// <summary>A power's commodity symbols by class (the catalogue's commodities{acquisition, reinforcement, undermining}), lower case as in the hold.</summary>
    internal sealed record Commodities(string Acquisition,string Reinforcement,string Undermining)
    {
        internal string? Of(NativePowerplayMerits.Class type)=>type switch
        {
            NativePowerplayMerits.Class.Acquisition=>Acquisition,NativePowerplayMerits.Class.Reinforcement=>Reinforcement,
            NativePowerplayMerits.Class.Undermining=>Undermining,_=>null,
        };
        internal bool Contains(string symbol)=>symbol==Acquisition||symbol==Reinforcement||symbol==Undermining;
    }
    /// <summary>EVIDENCE: the captured powers/list powerplay.meritsPerCommodityHandIn and meritsPerResourceHandIn.</summary>
    internal const long CapturedMeritsPerCommodity=4,CapturedMeritsPerResource=20;
    /// <summary>EVIDENCE: the captured collectionMicroresources and deliveryMicroresources.</summary>
    internal static readonly IReadOnlySet<uint> CapturedCollection=new HashSet<uint>{129029257,129030048};
    internal static readonly IReadOnlySet<uint> CapturedDelivery=new HashSet<uint>{129029259,129029260,129029517,129029518,129029519,129029520,129029521,
        129029522,129029523,129029524,129029525,129029526,129029527,129029528,129029529,129029530,129029531,129029532,129029533,129029534,129029535};
    internal static readonly NativePowerplayCatalogue Empty=new(new Dictionary<uint,Commodities>(),CapturedMeritsPerCommodity,CapturedMeritsPerResource,CapturedCollection,CapturedDelivery);

    /// <summary>
    /// One rank reward of a power (powers/list <c>perks[]</c>, game definitions): a module (Name = the module symbol, from the "$Symbol_LongName;"
    /// token), a perk (Name, signed percent Value, Availability "occupied" or "uncontrolled") or a cosmetic. Unlocked at <c>unlockRank</c>.
    /// </summary>
    internal sealed record Perk(string Type,string Name,double Value,int UnlockRank,string Availability);
    /// <summary>The perks of each power (S2, NativePowerplayRewards); empty for a catalogue without them.</summary>
    internal IReadOnlyDictionary<uint,IReadOnlyList<Perk>> Perks{get;init;}=new Dictionary<uint,IReadOnlyList<Perk>>();

    /// <summary>"$Hpt_Railgun_Fixed_Medium_Burst_LongName;" → "Hpt_Railgun_Fixed_Medium_Burst"; anything else unchanged.</summary>
    internal static string ModuleSymbol(string token)
    {
        var name=token.Trim();
        if(name.StartsWith('$'))name=name[1..];
        if(name.EndsWith(';'))name=name[..^1];
        return name.EndsWith("_LongName",StringComparison.OrdinalIgnoreCase)?name[..^"_LongName".Length]:name;
    }

    internal static NativePowerplayCatalogue Parse(JsonElement catalogue)
    {
        var powers=new Dictionary<uint,Commodities>();var perks=new Dictionary<uint,IReadOnlyList<Perk>>();
        if(catalogue.ValueKind!=JsonValueKind.Object)return Empty;
        if(catalogue.TryGetProperty("powers",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var power in list.EnumerateArray())
            {
                if(power.ValueKind!=JsonValueKind.Object||!power.TryGetProperty("id",out var idElement)||!idElement.TryGetUInt32(out var id))continue;
                if(power.TryGetProperty("perks",out var rows)&&rows.ValueKind==JsonValueKind.Array)
                {
                    var list2=new List<Perk>();
                    foreach(var row in rows.EnumerateArray())
                    {
                        if(row.ValueKind!=JsonValueKind.Object||!row.TryGetProperty("type",out var type)||type.ValueKind!=JsonValueKind.String
                            ||!row.TryGetProperty("name",out var name)||name.ValueKind!=JsonValueKind.String
                            ||!row.TryGetProperty("unlockRank",out var rank)||!rank.TryGetInt32(out var unlock)||unlock<0)continue;
                        var value=row.TryGetProperty("value",out var number)&&number.ValueKind==JsonValueKind.Number?number.GetDouble():0;
                        var availability=row.TryGetProperty("availability",out var where)&&where.ValueKind==JsonValueKind.String?where.GetString()!:"";
                        var kind=type.GetString()!;
                        list2.Add(new(kind,kind=="module"?ModuleSymbol(name.GetString()!):name.GetString()!,value,unlock,availability));
                    }
                    perks[id]=list2;
                }
                if(!power.TryGetProperty("commodities",out var commodities)||commodities.ValueKind!=JsonValueKind.Object)continue;
                string? Symbol(string name)=>commodities.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0} text
                    ?text.ToLowerInvariant():null;
                if(Symbol("acquisition") is {} acquisition&&Symbol("reinforcement") is {} reinforcement&&Symbol("undermining") is {} undermining)
                    powers[id]=new(acquisition,reinforcement,undermining);
            }
        long Merits(string name,long fallback)=>catalogue.TryGetProperty("powerplay",out var settings)&&settings.ValueKind==JsonValueKind.Object
            &&settings.TryGetProperty(name,out var value)&&value.TryGetInt64(out var merits)&&merits is >0 and <=1000?merits:fallback;
        IReadOnlySet<uint> Ids(string name,IReadOnlySet<uint> fallback)
        {
            if(!catalogue.TryGetProperty(name,out var array)||array.ValueKind!=JsonValueKind.Array)return fallback;
            var ids=new HashSet<uint>();
            foreach(var value in array.EnumerateArray())if(value.TryGetUInt32(out var id)&&id!=0)ids.Add(id);
            return ids;
        }
        return new(powers,Merits("meritsPerCommodityHandIn",CapturedMeritsPerCommodity),Merits("meritsPerResourceHandIn",CapturedMeritsPerResource),
            Ids("collectionMicroresources",CapturedCollection),Ids("deliveryMicroresources",CapturedDelivery)){Perks=perks};
    }
}

/// <summary>
/// Pledge, leave and defect (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D6, D7): one set of rules for the game route (powerplay2/pledge,
/// powerplay2/unpledge), the EDO terminal and the administrator's commands. Each call is one change of the ledger inside the caller's transaction.
/// <para>EVIDENCE (client 334925, static): PUT powerplay2/pledge?…&amp;powerId=N (builder 3433630) and PUT powerplay2/unpledge (builder 340E980); no
/// defect route exists, so a pledge to another power while pledged is a defect (INFERRED). The leave dialog says merits and rank reset; the defect
/// dialog says part of the merits carry over and no power can be joined for a number of days.</para>
/// </summary>
internal static class NativePowerplayPledge
{
    internal const long Hour=3600,Day=86_400;
    internal enum Outcome{Pledged,Defected,Left,Unchanged,Refused}
    internal sealed record Result(Outcome Outcome,string? Reason=null)
    {
        internal bool Changed=>Outcome is Outcome.Pledged or Outcome.Defected or Outcome.Left;
    }

    /// <summary>
    /// When the next pledge is possible (0 or past: now). A pledged commander waits for the end of the stored lock (a defect); an unpledged one for the
    /// leave pause in force, counted from the leave, and never longer than the stored lock: pilots an earlier version locked for a day are free again.
    /// </summary>
    internal static long LockedUntil(NativePowerplayLedger ledger,NativePowerplayPolicy policy)
        =>ledger.PowerId!=0?ledger.CooldownUntil:Math.Min(ledger.CooldownUntil,ledger.LeftTime+policy.LeaveCooldownHours*Hour);

    /// <summary>Brings S1 members of an older or hand-edited ledger into range (never refuses: §0 D5).</summary>
    internal static void Repair(NativePowerplayLedger ledger)
    {
        ledger.Collected??=[];
        ledger.Collected.RemoveAll(row=>row is null||row.Units<=0||string.IsNullOrEmpty(row.Commodity));
        if(ledger.Collected.Count>NativePowerContactServices.MaximumCollectRows)ledger.Collected.RemoveRange(0,ledger.Collected.Count-NativePowerContactServices.MaximumCollectRows);
        ledger.Pledges=Math.Max(0,ledger.Pledges);ledger.CooldownUntil=Math.Max(0,ledger.CooldownUntil);
        ledger.ProbationAssignmentsLeft=Math.Clamp(ledger.ProbationAssignmentsLeft,0,10);
        ledger.CommodityQuotaUsed=Math.Max(0,ledger.CommodityQuotaUsed);ledger.ResourceQuotaUsed=Math.Max(0,ledger.ResourceQuotaUsed);
        ledger.DataHandIns=Math.Max(0,ledger.DataHandIns);
    }

    /// <summary>
    /// Pledge to <paramref name="power"/>: unpledged = a new member (merits 0, probation from the policy); pledged to another served power = a defect
    /// (carry, lock, no probation, claimed packages kept); the same power = unchanged. Refused (nothing changed) for a power the served catalogue lacks
    /// or inside the cooldown or defect lock.
    /// </summary>
    internal static Result Pledge(AccountState account,uint power,long now,Func<uint,bool> served,NativePowerplayPolicy policy,string source)
    {
        var ledger=account.NativePowerplay??=new();Repair(ledger);
        if(power==0||!NativePowerplayAssignments.PowerIds.Contains(power)||!served(power))return Refused(account,"pledge","power_not_served",power,source);
        var pledged=NativePowerplayAssignments.Pledged(account,served);
        if(pledged&&ledger.PowerId==power)return Log(account,new(Outcome.Unchanged,"already_pledged"),"pledge",power,source);
        if(now<LockedUntil(ledger,policy))return Refused(account,"pledge","locked",power,source);
        var turn=NativePowerplayAssignments.Turn(now);
        if(pledged)
        {
            // Defect (§0 D7): carry from TotalMerits, a fresh rank from the carried merits, the claimed packages kept (no package farm).
            var carried=(long)Math.Floor((decimal)ledger.TotalMerits*policy.DefectCarryPercent/100m);
            ledger.LeftPowerId=ledger.PowerId;ledger.LeftTime=now;
            ledger.CooldownUntil=Math.Max(ledger.CooldownUntil,now+policy.DefectLockDays*Day);
            Reset(ledger,power,now,turn,carried);
            ledger.ProbationAssignmentsLeft=0;
            ledger.Pledges++;ledger.InGameChangeAt=now;
            return Log(account,new(Outcome.Defected),"pledge",power,source,("carriedMerits",carried),("lockSeconds",policy.DefectLockDays*Day));
        }
        // The stored lock counts again while pledged: what this pledge was allowed to pass must not refuse the next change of power.
        ledger.CooldownUntil=LockedUntil(ledger,policy);
        Reset(ledger,power,now,turn,0);
        ledger.ClaimedPackages.Clear();ledger.PendingPackages=null;
        ledger.ProbationAssignmentsLeft=policy.ProbationAssignments;
        ledger.Pledges++;ledger.InGameChangeAt=now;
        return Log(account,new(Outcome.Pledged),"pledge",power,source,("probation",policy.ProbationAssignments));
    }

    /// <summary>Leave the pledged power: merits, rank, assignments and claimed packages reset; the leave pause starts. It replaces a running defect lock
    /// (<see cref="LockedUntil"/>): the pilot pays with all merits.</summary>
    internal static Result Leave(AccountState account,long now,Func<uint,bool> served,NativePowerplayPolicy policy,string source)
    {
        var ledger=account.NativePowerplay??=new();Repair(ledger);
        if(!NativePowerplayAssignments.Pledged(account,served))return Log(account,new(Outcome.Unchanged,"not_pledged"),"leave",ledger.PowerId,source);
        var left=ledger.PowerId;
        ledger.LeftPowerId=left;ledger.LeftTime=now;
        ledger.CooldownUntil=Math.Max(ledger.CooldownUntil,now+policy.LeaveCooldownHours*Hour);
        Reset(ledger,0,0,0,0);
        ledger.ClaimedPackages.Clear();ledger.PendingPackages=null;ledger.ProbationAssignmentsLeft=0;ledger.InGameChangeAt=now;
        return Log(account,new(Outcome.Left),"leave",left,source,("lockSeconds",policy.LeaveCooldownHours*Hour));
    }

    /// <summary>The pledge-scoped members of a new pledge (power 0: none). NextId, quotas, the cooldown and the claimed packages are the caller's.</summary>
    private static void Reset(NativePowerplayLedger ledger,uint power,long now,int turn,long merits)
    {
        ledger.PowerId=power;ledger.JoinTime=now;ledger.TotalMerits=merits;ledger.PeakMerits=merits;
        ledger.MeritsThisTurn=0;ledger.MeritsLastTurn=0;ledger.Turn=turn;ledger.Race=null;
        ledger.Assignments.Clear();ledger.KillMerits.Clear();ledger.Collected.Clear();
    }

    private static Result Refused(AccountState account,string action,string reason,uint power,string source)=>Log(account,new(Outcome.Refused,reason),action,power,source);
    private static Result Log(AccountState account,Result result,string action,uint power,string source,params (string Key,long Value)[] extra)
    {
        var ledger=account.NativePowerplay;
        var policy=NativePowerplayPolicy.Current;
        var fields=new Dictionary<string,string?>
        {
            ["action"]=action,["source"]=source,["outcome"]=result.Outcome.ToString(),["reason"]=result.Reason,["powerId"]=power.ToString(CultureInfo.InvariantCulture),
            ["cooldownUntil"]=ledger.CooldownUntil.ToString(CultureInfo.InvariantCulture),["probationLeft"]=ledger.ProbationAssignmentsLeft.ToString(CultureInfo.InvariantCulture),
        };
        foreach(var (key,value) in policy.Fields())fields["policy."+key]=value;
        foreach(var (key,value) in extra)fields[key]=value.ToString(CultureInfo.InvariantCulture);
        var name=result.Outcome==Outcome.Refused?"powerplay."+action+".refused":"powerplay."+action+"."+result.Outcome.ToString().ToLowerInvariant();
        OfflineDiagnostics.Current?.Write(result.Outcome==Outcome.Refused?"warning":"info","business.powerplay",name,"A Powerplay "+action+" was handled.",fields);
        return result;
    }

    // ---------------------------------------------------------------- administrator commands (§0 D10)

    internal static readonly string[] AdminCommands=["end-lock","set-merits","snapshot","restore","pledge","leave"];

    /// <summary>
    /// One administrator command (TEST CONVENIENCE for an owner's private world): end-lock, set-merits N (0..MaximumMerits; the rank follows the new
    /// total), snapshot (saves a copy of the ledger in the account), restore (puts that copy back), pledge N (power id), leave. Throws
    /// InvalidDataException for an unknown command or a bad value (nothing changed). Returns a small summary.
    /// </summary>
    internal static JsonObject Admin(AccountState account,string command,long? value,long now,Func<uint,bool> served,NativePowerplayPolicy policy)
    {
        var ledger=account.NativePowerplay??=new();Repair(ledger);
        string outcome;
        switch(command)
        {
            case "end-lock":ledger.CooldownUntil=Math.Min(ledger.CooldownUntil,now);outcome="lock-ended";break;
            case "set-merits":
                if(value is not {} merits||merits<0||merits>NativePowerplayAssignments.MaximumMerits)throw new InvalidDataException("set-merits needs 0.."+NativePowerplayAssignments.MaximumMerits.ToString(CultureInfo.InvariantCulture)+".");
                if(ledger.PowerId==0)throw new InvalidDataException("set-merits needs a pledged commander.");
                ledger.TotalMerits=merits;ledger.PeakMerits=merits;ledger.ProbationAssignmentsLeft=0;ledger.InGameChangeAt=now;outcome="merits-set";break;
            case "snapshot":account.NativePowerplaySnapshot=Copy(ledger);outcome="saved";break;
            case "restore":
                account.NativePowerplay=Copy(account.NativePowerplaySnapshot??throw new InvalidDataException("No saved Powerplay record to restore."));
                if(!NativePowerplayLedger.Valid(account.NativePowerplay))throw new InvalidDataException("The saved Powerplay record is invalid.");
                account.NativePowerplay.NextId=Math.Max(account.NativePowerplay.NextId,ledger.NextId);   // ids never go back (§0 D7)
                // An operator change counts as in-game (§0 D4): a later non-forced profile import keeps it.
                account.NativePowerplay.InGameChangeAt=now;
                outcome="restored";break;
            case "pledge":
                if(value is not {} power||power is <=0 or >uint.MaxValue)throw new InvalidDataException("pledge needs a power id.");
                outcome=Pledge(account,(uint)power,now,served,policy,"admin") is var pledged&&pledged.Outcome==Outcome.Refused
                    ?throw new InvalidDataException("The pledge was refused: "+pledged.Reason+"."):pledged.Outcome.ToString().ToLowerInvariant();
                break;
            case "leave":outcome=Leave(account,now,served,policy,"admin").Outcome.ToString().ToLowerInvariant();break;
            default:throw new InvalidDataException("Unknown Powerplay command; use "+string.Join(", ",AdminCommands)+".");
        }
        var current=account.NativePowerplay;
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.admin."+command,"A Powerplay administrator command was applied.",
            new Dictionary<string,string?>{["outcome"]=outcome,["powerId"]=current.PowerId.ToString(CultureInfo.InvariantCulture),
                ["totalMerits"]=current.TotalMerits.ToString(CultureInfo.InvariantCulture)});
        return Summary(current,now,outcome);
    }

    internal static JsonObject Summary(NativePowerplayLedger ledger,long now,string? outcome=null)=>new()
    {
        ["outcome"]=outcome,["powerId"]=ledger.PowerId,["totalMerits"]=ledger.TotalMerits,["meritsThisTurn"]=ledger.MeritsThisTurn,
        ["probationAssignmentsLeft"]=ledger.ProbationAssignmentsLeft,["cooldownUntil"]=ledger.CooldownUntil,
        ["lockedSeconds"]=Math.Max(0,LockedUntil(ledger,NativePowerplayPolicy.Current)-now),["leftPowerId"]=ledger.LeftPowerId,
    };

    private static NativePowerplayLedger Copy(NativePowerplayLedger ledger)=>
        JsonSerializer.Deserialize<NativePowerplayLedger>(JsonSerializer.SerializeToUtf8Bytes(ledger,Wire.Json),Wire.Json)!;
}
