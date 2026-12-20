using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// One commander-sponsored intervention (docs/factions/INTERVENTION-SPEC.md 3.1, format <see cref="InterventionModel.Format"/>): a faction sent from its source
/// system into a chosen target system. Only NativeBgsServices writes it, in the same commit as the BGS map. Keys are short; defaults are omitted.
/// </summary>
public sealed class InterventionRecord
{
    [JsonPropertyName("id")]public string Id{get;set;}="";
    [JsonPropertyName("n")]public string Faction{get;set;}="";
    [JsonPropertyName("s")]public ulong Source{get;set;}
    [JsonPropertyName("t")]public ulong Target{get;set;}
    /// <summary>The sponsor's opaque commander key (never an account id or a name); "" for an NPC.</summary>
    [JsonPropertyName("by")]public string Sponsor{get;set;}="";
    [JsonPropertyName("ph")]public string Phase{get;set;}=InterventionModel.Pending;
    /// <summary>Source ticks: the nomination and the end of the current phase (the timer's Until).</summary>
    [JsonPropertyName("st")]public long Start{get;set;}
    [JsonPropertyName("u")]public long Until{get;set;}
    /// <summary>Counted points (5.4).</summary>
    [JsonPropertyName("p")]public int Progress{get;set;}
    /// <summary>Points counted on source tick <see cref="DayTick"/> (at most <see cref="InterventionModel.DayCap"/>).</summary>
    [JsonPropertyName("dp")]public int DayPoints{get;set;}
    [JsonPropertyName("dk")]public long DayTick{get;set;}
    /// <summary>Net points per commander key, and each key's side ("f" forward, "d" defence), fixed at the first hand-in.</summary>
    [JsonPropertyName("cr")]public Dictionary<string,int>? Credits{get;set;}
    [JsonPropertyName("sd")]public Dictionary<string,string>? Sides{get;set;}
    /// <summary>Failure points per commander key on source tick <see cref="FailureTick"/> (at most <see cref="InterventionModel.FailureDayCap"/>).</summary>
    [JsonPropertyName("fp")]public Dictionary<string,int>? Failures{get;set;}
    [JsonPropertyName("fk")]public long FailureTick{get;set;}
    /// <summary>Arrival influence (set when ready, rewritten while ready).</summary>
    [JsonPropertyName("ai")]public double Arrival{get;set;}
    [JsonPropertyName("o")]public string Outcome{get;set;}="";
    /// <summary>Tick of the final phase (news stamp; offers end).</summary>
    [JsonPropertyName("et")]public long Ended{get;set;}
    [JsonPropertyName("b")]public string Backend{get;set;}=InterventionModel.BgsBackend;
    /// <summary>A natural expansion that was directed (spec 4.2.2): it keeps its own pending length and its 15% tax.</summary>
    [JsonPropertyName("dn")]public bool Directed{get;set;}
}
/// <summary>A cooldown: a faction and target pair (after a failure or withdrawal), or the faction alone (<see cref="Target"/> 0, after an arrival), until a tick.</summary>
public sealed class InterventionCooldown
{
    [JsonPropertyName("n")]public string Faction{get;set;}="";
    [JsonPropertyName("t")]public ulong Target{get;set;}
    [JsonPropertyName("u")]public long Until{get;set;}
}
/// <summary>The stored intervention map (DatabaseState.Interventions).</summary>
public sealed class InterventionState
{
    [JsonPropertyName("f")]public string Format{get;set;}=InterventionModel.Format;
    [JsonPropertyName("r")]public List<InterventionRecord> Records{get;set;}=[];
    [JsonPropertyName("cd")]public List<InterventionCooldown> Cooldowns{get;set;}=[];
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(InterventionState))]
internal partial class InterventionJsonContext:JsonSerializerContext;

/// <summary>
/// The pure rules of commander interventions on the plain BGS (docs/factions/INTERVENTION-SPEC.md section 5, every value DECIDED in section 10): points and their
/// caps, the arrival influence, taxes, cooldowns, eligibility and target reasons, pruning and validation. No I/O and no clock.
/// </summary>
public static class InterventionModel
{
    public const string Format="edo-iv/1";
    public const string Pending="pending",Active="active",Ready="ready",Arrived="arrived",Failed="failed",Withdrawn="withdrawn";
    public const string BgsBackend="bgs",FwBackend="fw";
    /// <summary>Outcomes of a final record (spec 3.1).</summary>
    public const string Full="full",Present="present",Locked="locked",Thargoid="thargoid",Colony="colony",Unreadable="unreadable",SourceGone="source",Window="window";
    /// <summary>5.3 / 5.4: threshold, points per source tick day, held missions per commander, failure points per commander and day.</summary>
    public const int Threshold=12,DayCap=6,HeldCap=6,FailureDayCap=3;
    /// <summary>5.3: arrival 5% plus 0.25 points per point above the threshold, capped at 9% on the plain BGS and 12% with faction wars.</summary>
    public const double ArrivalBase=0.05,ArrivalStep=0.0025,ArrivalCap=0.09,ArrivalCapFw=0.12;
    /// <summary>5.5: source tax at the end (arrived, failed or active-withdrawn).</summary>
    public const double ArrivedTax=0.05,FailedTax=0.02;
    /// <summary>5.1 / 5.2: Allied, the source influence, the range and the list page.</summary>
    public const double AlliedReputation=90,SourceInfluence=0.20,RangeLy=20;
    public const int PageSize=10,MaximumFactions=7;
    /// <summary>Cooldowns in days (one BGS tick a day): pair after a failure / a withdrawal, faction after an arrival, commander after any end.</summary>
    public const int FailureCooldownDays=7,WithdrawCooldownDays=14,ArrivalCooldownDays=7,CommanderCooldownDays=1;
    /// <summary>Bounds of the stored map: records, days a final record is kept, cooldowns.</summary>
    public const int MaximumRecords=64,KeepDays=14,MaximumCooldowns=256;
    /// <summary>Why a commander may not nominate, or a target is closed (codes; the host words them).</summary>
    public const string NoReputation="reputation",NotIndexed="index",NotPresent="absent",LowInfluence="influence",Busy="state",FactionRunning="running",
        CommanderRunning="commander",CommanderCooldown="commander-cooldown",FactionCooldown="faction-cooldown",FactionWars="factionwars";
    public const string SameSystem="same",OutOfRange="range",FullSystem="full",AlreadyPresent="present",Reserved="reserved",PairCooldown="cooldown",
        Pinned="pinned",ThargoidTarget="thargoid",ColonyTarget="colony",Unknown="unknown";

    public static bool Running(InterventionRecord record)=>record.Phase is Pending or Active or Ready;
    public static bool Final(string phase)=>phase is Arrived or Failed or Withdrawn;
    /// <summary>Offers of an intervention are listed only while it is active or ready (T11).</summary>
    public static bool Listed(InterventionRecord record)=>record.Phase is Active or Ready;

    /// <summary>Points of one handed-in mission: 1, plus 1 when its option moved +++++ (5 levels).</summary>
    public static int Points(double levels)=>levels>=5?2:1;
    /// <summary>The arrival influence for <paramref name="progress"/> points (5.3).</summary>
    public static double Arrival(int progress,bool factionWars=false)=>
        BgsModel.Round(Math.Min(factionWars?ArrivalCapFw:ArrivalCap,ArrivalBase+ArrivalStep*Math.Max(0,progress-Threshold)));

    /// <summary>
    /// A forward hand-in of <paramref name="points"/> by <paramref name="key"/> on source tick <paramref name="tick"/>: counted up to the day's remaining cap. Returns
    /// the counted points (0 when the record is not active or ready, the day's cap is used, or the key fights for the other side).
    /// </summary>
    public static int Count(InterventionRecord record,string key,int points,long tick)
    {
        if(record.Phase is not(Active or Ready)||points<=0||key.Length==0)return 0;
        var sides=record.Sides??=new(StringComparer.Ordinal);
        if(sides.TryGetValue(key,out var side)&&side!="f")return 0;
        if(record.DayTick!=tick){record.DayTick=tick;record.DayPoints=0;}
        var counted=Math.Min(points,Math.Max(0,DayCap-record.DayPoints));
        sides[key]="f";
        if(counted==0)return 0;
        record.DayPoints+=counted;record.Progress+=counted;
        var credits=record.Credits??=new(StringComparer.Ordinal);
        credits[key]=credits.GetValueOrDefault(key)+counted;
        return counted;
    }
    /// <summary>A failed or abandoned forward mission of <paramref name="key"/>: −1 point (floor 0), at most <see cref="FailureDayCap"/> per key and tick day. Never undoes ready.</summary>
    public static int Fail(InterventionRecord record,string key,long tick)
    {
        if(record.Phase is not(Active or Ready)||key.Length==0)return 0;
        if(record.FailureTick!=tick){record.FailureTick=tick;record.Failures=null;}
        var failures=record.Failures??=new(StringComparer.Ordinal);
        if(failures.GetValueOrDefault(key)>=FailureDayCap)return 0;
        failures[key]=failures.GetValueOrDefault(key)+1;
        if(record.Progress>0)record.Progress--;
        var credits=record.Credits??=new(StringComparer.Ordinal);
        credits[key]=credits.GetValueOrDefault(key)-1;
        return 1;
    }

    /// <summary>A cooldown that still runs at <paramref name="tick"/> for the pair (or, with <paramref name="target"/> 0, for the faction).</summary>
    public static bool Cooling(InterventionState state,string faction,ulong target,long tick)=>state.Cooldowns.Any(c=>c.Faction==faction&&c.Target==target&&c.Until>tick);
    /// <summary>Adds a cooldown (the longest one of a pair or faction wins); the oldest go beyond <see cref="MaximumCooldowns"/>.</summary>
    public static void Cool(InterventionState state,string faction,ulong target,long until)
    {
        if(state.Cooldowns.FirstOrDefault(c=>c.Faction==faction&&c.Target==target) is {} known){known.Until=Math.Max(known.Until,until);return;}
        state.Cooldowns.Add(new(){Faction=faction,Target=target,Until=until});
        while(state.Cooldowns.Count>MaximumCooldowns)state.Cooldowns.Remove(state.Cooldowns.MinBy(c=>c.Until)!);
    }
    /// <summary>Ends a record: phase, outcome, tick, and the cooldowns its end starts (5.1, 5.2).</summary>
    public static void End(InterventionState state,InterventionRecord record,string phase,string outcome,long tick)
    {
        if(!Running(record)||!Final(phase))return;
        record.Phase=phase;record.Outcome=outcome;record.Ended=tick;
        if(phase==Arrived)Cool(state,record.Faction,0,tick+ArrivalCooldownDays);
        else Cool(state,record.Faction,record.Target,tick+(phase==Withdrawn?WithdrawCooldownDays:FailureCooldownDays));
    }

    /// <summary>The source-side refusal of a nomination (5.1), or null. The host passes what the account and the BGS state say.</summary>
    public static string? Eligible(double reputation,bool indexed,BgsSystemState source,string faction,InterventionState state,string sponsor,long tick,bool factionWars=false)
    {
        if(factionWars)return FactionWars;
        if(reputation<AlliedReputation)return NoReputation;
        if(!indexed)return NotIndexed;
        if(source.Factions.FirstOrDefault(f=>f.Name==faction&&!f.Gone) is not {} present)return NotPresent;
        if(present.Influence<SourceInfluence)return LowInfluence;
        if(state.Records.Any(r=>Running(r)&&r.Faction==faction))return FactionRunning;
        if(sponsor.Length>0)
        {
            if(state.Records.Any(r=>Running(r)&&r.Sponsor==sponsor))return CommanderRunning;
            if(state.Records.Any(r=>r.Sponsor==sponsor&&Final(r.Phase)&&r.Ended+CommanderCooldownDays>tick))return CommanderCooldown;
        }
        if(Cooling(state,faction,0,tick))return FactionCooldown;
        // A conflict, a retreat, or an expansion of the faction here that is not a pending natural one (that one may be directed, T18); a recovering one too (one timer a faction).
        if(source.Conflicts.Any(c=>c.Phase!=BgsModel.Recovering&&(c.A==faction||c.B==faction))
            ||source.Timers.Any(t=>t.Faction==faction&&(t.Kind==BgsModel.Retreat&&t.Phase!=BgsModel.Recovering
                ||t.Kind==BgsModel.Expansion&&!(t.Phase==BgsModel.Pending&&t.Target==0&&!t.Seeded))))return Busy;
        return null;
    }
    /// <summary>
    /// The target-side refusal (5.2), or null: <paramref name="target"/> is the target's BGS state when simulated, else null and <paramref name="factions"/> lists the
    /// pack's present faction names (null: unknown, not read yet). Range, pinning, Thargoid and colony facts come from the host.
    /// </summary>
    public static string? Target(ulong source,ulong address,double distanceLy,string faction,BgsSystemState? target,IReadOnlyCollection<string>? factions,InterventionState state,long tick,
        bool pinned=false,bool thargoid=false,bool colony=false)
    {
        if(address==source)return SameSystem;
        if(!double.IsFinite(distanceLy)||distanceLy>RangeLy)return OutOfRange;
        if(pinned)return Pinned;
        if(thargoid)return ThargoidTarget;
        if(colony)return ColonyTarget;
        if(state.Records.Any(r=>Running(r)&&r.Target==address))return Reserved;
        if(Cooling(state,faction,address,tick))return PairCooldown;
        var present=target is not null?target.Factions.Where(f=>!f.Gone).Select(f=>f.Name).ToArray():factions?.ToArray();
        if(present is null)return Unknown;
        if(present.Contains(faction,StringComparer.Ordinal))return AlreadyPresent;
        if(present.Length>=MaximumFactions)return FullSystem;
        return null;
    }
    /// <summary>The faction is present here only as retreated (spec T16: it may come back, shown as a return).</summary>
    public static bool Returning(BgsSystemState? target,string faction)=>target?.Factions.Any(f=>f.Name==faction&&f.Gone)==true;

    /// <summary>Drops final records older than <see cref="KeepDays"/> and expired cooldowns, then the oldest final records beyond <see cref="MaximumRecords"/>. True when anything went.</summary>
    public static bool Prune(InterventionState state,long tick)
    {
        var removed=state.Records.RemoveAll(r=>Final(r.Phase)&&r.Ended+KeepDays<tick)+state.Cooldowns.RemoveAll(c=>c.Until<=tick);
        while(state.Records.Count>MaximumRecords&&state.Records.Where(r=>Final(r.Phase)).MinBy(r=>r.Ended) is {} oldest){state.Records.Remove(oldest);removed++;}
        return removed>0;
    }

    public static byte[] Serialize(InterventionState state)=>JsonSerializer.SerializeToUtf8Bytes(state,InterventionJsonContext.Default.InterventionState);
    /// <summary>Parses and validates the stored map; throws InvalidDataException for anything outside the format.</summary>
    public static InterventionState Deserialize(ReadOnlySpan<byte> json)
    {
        InterventionState? state;
        try{state=JsonSerializer.Deserialize(json,InterventionJsonContext.Default.InterventionState);}
        catch(JsonException error){throw new InvalidDataException("Intervention state is not valid JSON.",error);}
        static bool Name(string? n)=>n is {Length:>0 and <=256};
        static bool Keys<T>(Dictionary<string,T>? map)=>map is null||map.Count<=256&&map.Keys.All(key=>key.Length is >0 and <=64);
        if(state is null||state.Format!=Format||state.Records is not {Count:<=MaximumRecords*2}||state.Cooldowns is not {Count:<=MaximumCooldowns}
            ||state.Records.Any(r=>r is null||!Name(r.Id)||!Name(r.Faction)||r.Source==0||r.Target==0||r.Sponsor is null||r.Outcome is null||r.Backend is not(BgsBackend or FwBackend)
                ||r.Phase is not(Pending or Active or Ready or Arrived or Failed or Withdrawn)||r.Progress<0||r.DayPoints is <0 or >DayCap
                ||!double.IsFinite(r.Arrival)||r.Arrival is <0 or >1||!Keys(r.Credits)||!Keys(r.Sides)||!Keys(r.Failures))
            ||state.Records.Select(r=>r.Id).Distinct(StringComparer.Ordinal).Count()!=state.Records.Count
            ||state.Cooldowns.Any(c=>c is null||!Name(c.Faction)))
            throw new InvalidDataException("Intervention state is outside its bounds.");
        foreach(var r in state.Records)
        {
            if(r.Credits is not null)r.Credits=new(r.Credits,StringComparer.Ordinal);
            if(r.Sides is not null)r.Sides=new(r.Sides,StringComparer.Ordinal);
            if(r.Failures is not null)r.Failures=new(r.Failures,StringComparer.Ordinal);
        }
        return state;
    }
    public static InterventionState Clone(InterventionState state)=>Deserialize(Serialize(state));
}
