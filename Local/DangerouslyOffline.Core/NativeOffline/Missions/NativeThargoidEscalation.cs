using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>The stage of a front (docs/TW-WAR-BOARDS-SPEC.md section 15.1). Calm is a retired front. New values are appended.</summary>
internal enum NativeEscalationStage{Calm,Rumour,Incursion,Alert,Invasion,Controlled,Recovery}

/// <summary>
/// POLICY tunables of the war escalation lifecycle (docs/TW-WAR-BOARDS-SPEC.md section 15.4). Durations are escalation days; an escalation day is
/// <see cref="DayMinutes"/> real minutes (EDO_TW_ESCALATION_DAY_MINUTES, a TEST aid; default a day).
/// </summary>
internal sealed record NativeEscalationPolicy
{
    internal const string DayVariable="EDO_TW_ESCALATION_DAY_MINUTES";
    internal const long MinimumDayMinutes=1,MaximumDayMinutes=1440;
    internal static NativeEscalationPolicy Default{get;}=new();

    internal long DayMinutes{get;init;}=1440;
    internal long DaySeconds=>DayMinutes*60;
    internal int RumourDays{get;init;}=2;
    internal int IncursionDays{get;init;}=2;
    internal int AlertDays{get;init;}=3;
    internal int InvasionDays{get;init;}=5;
    internal int ControlledDays{get;init;}=7;
    internal int RecoveryDays{get;init;}=4;
    internal int CooldownDays{get;init;}=14;
    internal int SeedEveryDays{get;init;}=3;
    internal int HorizonDays{get;init;}=2;
    internal int MaximumFronts{get;init;}=3;
    internal double SeedRadiusLy{get;init;}=25;
    internal double EffortRadiusLy{get;init;}=15;
    internal int IncursionHold{get;init;}=8;
    internal int AlertHold{get;init;}=16;
    internal int InvasionRepel{get;init;}=30;
    internal int ControlledReclaim{get;init;}=30;
    /// <summary>Points of one Thargoid-war mission turned in for a front (15.3).</summary>
    internal int TurnInPoints{get;init;}=3;

    /// <summary>Seconds a stage lasts when no effort ends it (Calm: never).</summary>
    internal long Duration(NativeEscalationStage stage)=>checked(stage switch
    {
        NativeEscalationStage.Rumour=>RumourDays,
        NativeEscalationStage.Incursion=>IncursionDays,
        NativeEscalationStage.Alert=>AlertDays,
        NativeEscalationStage.Invasion=>InvasionDays,
        NativeEscalationStage.Controlled=>ControlledDays,
        NativeEscalationStage.Recovery=>RecoveryDays,
        _=>long.MaxValue/DaySeconds/2,
    }*DaySeconds);
    /// <summary>The score that ends a stage by effort, or null when the stage counts no effort (Rumour, Recovery, Calm).</summary>
    internal int? Threshold(NativeEscalationStage stage)=>stage switch
    {
        NativeEscalationStage.Incursion=>IncursionHold,
        NativeEscalationStage.Alert=>AlertHold,
        NativeEscalationStage.Invasion=>InvasionRepel,
        NativeEscalationStage.Controlled=>ControlledReclaim,
        _=>null,
    };
    /// <summary>Points of one AX kill by the classified ship type (<see cref="NativeAxBonds.Classify"/>): interceptor 4, hunter 2, scout 1 (an unmapped
    /// token is classified as the Scout fallback, which is the Cyclops interceptor's token family: it pays as a scout here on purpose, see the spec 15.3).</summary>
    internal static int KillPoints(string shipType,bool mapped)=>!mapped?1:shipType switch
    {
        "Cyclops" or "Basilisk" or "Medusa" or "Hydra" or "Orthrus"=>4,
        "Glaive" or "Scythe"=>2,
        _=>1,
    };

    /// <summary>The policy with the environment's day length (an invalid value is logged and the default kept).</summary>
    internal static NativeEscalationPolicy FromEnvironment()=>WithDayMinutes(Environment.GetEnvironmentVariable(DayVariable));
    internal static NativeEscalationPolicy WithDayMinutes(string? value)
    {
        var text=(value??"").Trim();
        if(text.Length==0)return Default;
        if(long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var minutes)&&minutes is >=MinimumDayMinutes and <=MaximumDayMinutes)
        {
            if(minutes!=Default.DayMinutes)OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.day","The escalation day is shortened (EDO_TW_ESCALATION_DAY_MINUTES, a TEST aid).",
                new Dictionary<string,string?>{["minutes"]=minutes.ToString(CultureInfo.InvariantCulture)});
            return Default with{DayMinutes=minutes};
        }
        OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.day.invalid","EDO_TW_ESCALATION_DAY_MINUTES accepts a whole number 1..1440; a normal day is used.");
        return Default;
    }
}

/// <summary>One active front (persisted, mutable under the engine's lock only).</summary>
internal sealed class NativeEscalationFront
{
    internal string System{get;set;}="";
    internal ulong Address{get;set;}
    internal (double X,double Y,double Z)? Coords{get;set;}
    internal NativeEscalationStage Stage{get;set;}
    /// <summary>Logical stage start (Unix seconds): the stage durations count from here (moved forward by the catch-up horizon).</summary>
    internal long Since{get;set;}
    /// <summary>The real time the server applied the last change of this front (the document stamp; never moves backwards for a system).</summary>
    internal long Changed{get;set;}
    internal int Score{get;set;}
    /// <summary>True when this front stored its system's hunting ground (removed again only if its source is still escalation).</summary>
    internal bool Hunting{get;set;}
    internal NativeEscalationFront Copy()=>(NativeEscalationFront)MemberwiseClone();
}

/// <summary>A retired front: it keeps the system's document stamp (so a client holding the war copy refetches) and the cooldown.</summary>
internal sealed class NativeEscalationRetired
{
    internal string System{get;set;}="";
    internal ulong Address{get;set;}
    internal long Changed{get;set;}
    /// <summary>End of the cooldown (Unix seconds): the system is not seeded again before.</summary>
    internal long Until{get;set;}
    /// <summary>repelled (effort in Incursion or Alert), recovered (after Recovery) or static (the war file named the system).</summary>
    internal string Outcome{get;set;}="";
    internal NativeEscalationRetired Copy()=>(NativeEscalationRetired)MemberwiseClone();
}

/// <summary>The whole persisted state (<c>tw-escalation.json</c>).</summary>
internal sealed class NativeEscalationState
{
    internal long LastSeen{get;set;}
    internal long NextSeedAt{get;set;}
    internal List<NativeEscalationFront> Fronts{get;set;}=[];
    internal List<NativeEscalationRetired> Retired{get;set;}=[];
    internal NativeEscalationState Copy()=>new(){LastSeen=LastSeen,NextSeedAt=NextSeedAt,Fronts=Fronts.Select(f=>f.Copy()).ToList(),Retired=Retired.Select(r=>r.Copy()).ToList()};
}

/// <summary>A system the seeding may choose (built by the host: resolved id64, the catalogue's name, the pack coordinates when known).</summary>
internal readonly record struct NativeEscalationCandidate(ulong Address,string Name,(double X,double Y,double Z)? Coords);

/// <summary>One change of a front: from, to, why (seed, time, effort, static, withdrawn) and the score at the change.</summary>
internal sealed record NativeEscalationChange(string System,ulong Address,NativeEscalationStage From,NativeEscalationStage To,string Reason,int Score,long At);

/// <summary>One observed effort (15.3): the systems it was made in or for, whether a nearby front may take it (a kill: the hunting radius) and the points.</summary>
internal readonly record struct NativeEscalationEffort(IReadOnlyList<ulong> Systems,bool Nearby,int Points,string Kind);

/// <summary>
/// The pure stage machine of the war escalation (docs/TW-WAR-BOARDS-SPEC.md section 15): time transitions, effort transitions, the catch-up horizon and
/// the deterministic seeding. No I/O, no clock, no log: the engine (<see cref="NativeThargoidEscalation"/>) persists and reports what it returns.
/// </summary>
internal static class NativeEscalationMachine
{
    /// <summary>Retired fronts kept (each keeps its system's document stamp): about a year at the default seeding pace.</summary>
    internal const int MaximumRetired=128;
    internal sealed record Result(IReadOnlyList<NativeEscalationChange> Changes,long Paused,bool NoCandidates);

    /// <summary>The stage a front reaches when its stage runs out (Recovery ends in Calm).</summary>
    internal static NativeEscalationStage AfterTime(NativeEscalationStage stage)=>stage switch
    {
        NativeEscalationStage.Rumour=>NativeEscalationStage.Incursion,
        NativeEscalationStage.Incursion=>NativeEscalationStage.Alert,
        NativeEscalationStage.Alert=>NativeEscalationStage.Invasion,
        NativeEscalationStage.Invasion=>NativeEscalationStage.Controlled,
        NativeEscalationStage.Controlled=>NativeEscalationStage.Recovery,
        _=>NativeEscalationStage.Calm,
    };
    /// <summary>The stage a front reaches when the player's score meets the threshold: Incursion and Alert are repelled (Calm), Invasion and Controlled recover.</summary>
    internal static NativeEscalationStage AfterEffort(NativeEscalationStage stage)=>stage is NativeEscalationStage.Invasion or NativeEscalationStage.Controlled
        ?NativeEscalationStage.Recovery:NativeEscalationStage.Calm;
    /// <summary>The war phase a stage serves through the war list, or null (Rumour, Incursion, Calm: not listed).</summary>
    internal static NativeThargoidWarPhase? Phase(NativeEscalationStage stage)=>stage switch
    {
        NativeEscalationStage.Alert=>NativeThargoidWarPhase.Alert,
        NativeEscalationStage.Invasion=>NativeThargoidWarPhase.Invasion,
        NativeEscalationStage.Controlled=>NativeThargoidWarPhase.Controlled,
        NativeEscalationStage.Recovery=>NativeThargoidWarPhase.Recovery,
        _=>null,
    };

    /// <summary>
    /// Moves <paramref name="state"/> to <paramref name="now"/>: the catch-up horizon first (a longer gap since <see cref="NativeEscalationState.LastSeen"/>
    /// moves every clock forward by the excess), then the fronts the static war file names are retired, then every due time transition in due order
    /// (each applied at its own due time), then at most one new front. A clock that went back by at most the horizon changes nothing; one that went back further
    /// was wrong before and is corrected now, so every clock moves back with it (else the war would stand still until the wrong time comes round again).
    /// </summary>
    /// <param name="candidates">The seeding candidates, or null while they cannot be known yet (nothing is seeded; the next call retries).</param>
    /// <param name="staticNamed">True for a system the static war file names (id64, name).</param>
    internal static Result Advance(NativeEscalationState state,long now,NativeEscalationPolicy policy,Func<IReadOnlyList<NativeEscalationCandidate>?> candidates,
        Func<ulong,string,bool> staticNamed,bool campaign=false)
    {
        var changes=new List<NativeEscalationChange>();long paused=0;var none=false;
        var horizon=checked(policy.HorizonDays*policy.DaySeconds);
        if(now>0&&state.LastSeen-now>horizon)
        {
            var back=state.LastSeen-now;
            foreach(var front in state.Fronts)front.Since=Math.Max(0,front.Since-back);
            foreach(var retired in state.Retired)retired.Until=Math.Max(0,retired.Until-back);
            if(state.NextSeedAt>0)state.NextSeedAt=Math.Max(1,state.NextSeedAt-back);
            state.LastSeen=now;
        }
        if(now<=0||now<state.LastSeen)return new(changes,0,false);
        if(campaign&&NativeThargoidCampaign.Fresh(state))
        {
            foreach(var front in NativeThargoidCampaign.Opening(now,policy))
            {
                state.Fronts.Add(front);
                changes.Add(new(front.System,front.Address,NativeEscalationStage.Calm,front.Stage,"seed",0,now));
            }
            state.NextSeedAt=checked(now+policy.SeedEveryDays*policy.DaySeconds);
        }
        if(state.LastSeen>0&&now-state.LastSeen>horizon)
        {
            paused=now-state.LastSeen-horizon;
            foreach(var front in state.Fronts)front.Since=checked(front.Since+paused);
            foreach(var retired in state.Retired)retired.Until=checked(retired.Until+paused);
            if(state.NextSeedAt>0)state.NextSeedAt=checked(state.NextSeedAt+paused);
        }
        foreach(var front in state.Fronts.Where(front=>staticNamed(front.Address,front.System)).ToArray())
        {
            changes.Add(new(front.System,front.Address,front.Stage,NativeEscalationStage.Calm,"static",front.Score,now));
            Retire(state,front,now,now,"static",policy);
        }
        while(state.Fronts.Select(front=>(Front:front,Due:Due(front,policy))).Where(entry=>entry.Due<=now).OrderBy(entry=>entry.Due).ThenBy(entry=>entry.Front.Address)
            .FirstOrDefault() is {Front:{} due,Due:var at})
        {
            var to=AfterTime(due.Stage);
            changes.Add(new(due.System,due.Address,due.Stage,to,due.Stage==NativeEscalationStage.Controlled?"withdrawn":"time",due.Score,at));
            Move(state,due,to,at,now,due.Stage==NativeEscalationStage.Recovery?"recovered":"",policy);
        }
        if(state.Fronts.Count<policy.MaximumFronts&&now>=state.NextSeedAt&&candidates() is {} list)
        {
            var eligible=list.Where(candidate=>candidate.Address!=0&&candidate.Name.Length>0&&!staticNamed(candidate.Address,candidate.Name)
                    &&(!campaign||NativeThargoidCampaign.Available(candidate,state,policy.SeedRadiusLy))
                    &&!state.Fronts.Any(front=>Same(front.Address,candidate.Address))
                    &&!state.Retired.Any(retired=>Same(retired.Address,candidate.Address)&&retired.Until>now))
                .GroupBy(candidate=>candidate.Address&FactionIdentity.SystemMask).Select(group=>group.First())
                .OrderBy(candidate=>candidate.Address&FactionIdentity.SystemMask).ToArray();
            if(eligible.Length==0)
            {
                // Nothing to seed today: look again one escalation day later (deterministic; a log line per empty day at most).
                none=true;state.NextSeedAt=checked(now+policy.DaySeconds);
            }
            else
            {
                var pick=eligible[(int)(Hash("tw-escalation|"+Day(now,policy).ToString(CultureInfo.InvariantCulture))%(ulong)eligible.Length)];
                var stamp=state.Retired.FirstOrDefault(retired=>Same(retired.Address,pick.Address)) is {} earlier?Math.Max(now,earlier.Changed+1):now;
                state.Fronts.Add(new(){System=pick.Name,Address=pick.Address&FactionIdentity.SystemMask,Coords=pick.Coords,Stage=NativeEscalationStage.Rumour,Since=now,Changed=stamp});
                state.Retired.RemoveAll(retired=>Same(retired.Address,pick.Address));
                changes.Add(new(pick.Name,pick.Address&FactionIdentity.SystemMask,NativeEscalationStage.Calm,NativeEscalationStage.Rumour,"seed",0,now));
                state.NextSeedAt=checked(now+policy.SeedEveryDays*policy.DaySeconds);
            }
        }
        state.LastSeen=now;
        return new(changes,paused,none);
    }

    /// <summary>
    /// Adds one effort to the front it belongs to (15.3): a front of one of <paramref name="effort"/>'s systems whose stage counts effort, else (a kill,
    /// <see cref="NativeEscalationEffort.Nearby"/>) the nearest such front within <see cref="NativeEscalationPolicy.EffortRadiusLy"/> of
    /// <paramref name="coords"/>. A met threshold changes the stage at <paramref name="now"/>. Returns the front credited (null: none) and the change.
    /// Call <see cref="Advance"/> for <paramref name="now"/> first.
    /// </summary>
    internal static (NativeEscalationFront? Front,NativeEscalationChange? Change) Effort(NativeEscalationState state,NativeEscalationEffort effort,(double X,double Y,double Z)? coords,
        long now,NativeEscalationPolicy policy)
    {
        if(effort.Points<=0)return (null,null);
        var counting=state.Fronts.Where(front=>policy.Threshold(front.Stage) is not null).ToArray();
        var front=counting.FirstOrDefault(candidate=>effort.Systems.Any(system=>Same(system,candidate.Address)));
        if(front is null&&effort.Nearby&&coords is {} at)
            front=counting.Where(candidate=>candidate.Coords is not null).Select(candidate=>(Front:candidate,Distance:Distance(at,candidate.Coords!.Value)))
                .Where(entry=>entry.Distance<=policy.EffortRadiusLy).OrderBy(entry=>entry.Distance).ThenBy(entry=>entry.Front.Address).Select(entry=>entry.Front).FirstOrDefault();
        if(front is null)return (null,null);
        front.Score=(int)Math.Min(1_000_000L,(long)front.Score+effort.Points);
        if(front.Score<policy.Threshold(front.Stage)!.Value)return (front,null);
        var to=AfterEffort(front.Stage);
        var change=new NativeEscalationChange(front.System,front.Address,front.Stage,to,"effort",front.Score,now);
        Move(state,front,to,now,now,"repelled",policy);
        return (front,change);
    }

    /// <summary>When the front's stage runs out (Unix seconds).</summary>
    internal static long Due(NativeEscalationFront front,NativeEscalationPolicy policy)=>front.Since>long.MaxValue-policy.Duration(front.Stage)?long.MaxValue:front.Since+policy.Duration(front.Stage);
    /// <summary>The escalation day of a time (floor of seconds over the day length).</summary>
    internal static long Day(long now,NativeEscalationPolicy policy)=>now/policy.DaySeconds;

    private static void Move(NativeEscalationState state,NativeEscalationFront front,NativeEscalationStage to,long at,long now,string outcome,NativeEscalationPolicy policy)
    {
        if(to==NativeEscalationStage.Calm){Retire(state,front,at,now,outcome,policy);return;}
        front.Stage=to;front.Since=at;front.Score=0;front.Changed=Math.Max(now,front.Changed+1);
    }
    private static void Retire(NativeEscalationState state,NativeEscalationFront front,long at,long now,string outcome,NativeEscalationPolicy policy)
    {
        state.Fronts.Remove(front);
        state.Retired.RemoveAll(retired=>Same(retired.Address,front.Address));
        state.Retired.Add(new(){System=front.System,Address=front.Address,Changed=Math.Max(now,front.Changed+1),Until=checked(at+policy.CooldownDays*policy.DaySeconds),Outcome=outcome});
        if(state.Retired.Count>MaximumRetired)
            foreach(var oldest in state.Retired.OrderBy(retired=>retired.Changed).ThenBy(retired=>retired.Address).Take(state.Retired.Count-MaximumRetired).ToArray())
                state.Retired.Remove(oldest);
    }
    internal static bool Same(ulong a,ulong b)=>(a&FactionIdentity.SystemMask)==(b&FactionIdentity.SystemMask);
    private static double Distance((double X,double Y,double Z) a,(double X,double Y,double Z) b)
    {
        var (x,y,z)=(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        return Math.Sqrt(x*x+y*y+z*z);
    }
    private static ulong Hash(string text)=>BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(text)),0);
}

/// <summary>
/// The persisted state file <c>tw-escalation.json</c> (format <c>edo-tw-escalation/1</c>, docs/TW-WAR-BOARDS-SPEC.md section 15.5). Strict: every member is
/// checked and an invalid file throws <see cref="InvalidDataException"/>; the engine then fails closed (no front, never overwritten).
/// </summary>
internal static class NativeEscalationFile
{
    internal const string Format="edo-tw-escalation/1",FileName="tw-escalation.json";
    internal const int MaximumFileBytes=64*1024,MaximumFronts=8,MaximumNameLength=64,MaximumScore=1_000_000;

    internal static NativeEscalationState Parse(byte[] bytes)
    {
        if(bytes.Length is 0 or >MaximumFileBytes)throw new InvalidDataException("The escalation file is empty or too large.");
        try{return ParseCore(bytes);}
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {throw new InvalidDataException("The escalation file is invalid.",error);}
    }
    private static NativeEscalationState ParseCore(byte[] bytes)
    {
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||Text(root,"format")!=Format)throw new InvalidDataException("The escalation file has an unsupported format.");
        var state=new NativeEscalationState{LastSeen=Time(root,"lastSeen"),NextSeedAt=Time(root,"nextSeedAt")};
        var fronts=root.GetProperty("fronts");var retired=root.GetProperty("retired");
        if(fronts.ValueKind!=JsonValueKind.Array||fronts.GetArrayLength()>MaximumFronts||retired.ValueKind!=JsonValueKind.Array||retired.GetArrayLength()>NativeEscalationMachine.MaximumRetired)
            throw new InvalidDataException("The escalation file lists too many systems.");
        foreach(var item in fronts.EnumerateArray())
        {
            var stage=Enum.TryParse<NativeEscalationStage>(Text(item,"stage"),false,out var parsed)&&Text(item,"stage").All(char.IsAsciiLetter)&&parsed!=NativeEscalationStage.Calm
                ?parsed:throw new InvalidDataException("A front has an invalid stage.");
            (double,double,double)? coords=null;
            if(item.TryGetProperty("coords",out var c))
            {
                if(c.ValueKind!=JsonValueKind.Array||c.GetArrayLength()!=3)throw new InvalidDataException("A front has invalid coordinates.");
                var values=c.EnumerateArray().Select(value=>value.GetDouble()).ToArray();
                if(!values.All(double.IsFinite))throw new InvalidDataException("A front has invalid coordinates.");
                coords=(values[0],values[1],values[2]);
            }
            var score=item.GetProperty("score").GetInt32();
            if(score is <0 or >MaximumScore)throw new InvalidDataException("A front has an invalid score.");
            var hunting=item.GetProperty("hunting");
            if(hunting.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("A front has an invalid hunting flag.");
            var front=new NativeEscalationFront{System=Name(item),Address=Address(item),Coords=coords,Stage=stage,Since=Time(item,"since"),Changed=Time(item,"changed"),Score=score,Hunting=hunting.GetBoolean()};
            if(state.Fronts.Any(other=>NativeEscalationMachine.Same(other.Address,front.Address)))throw new InvalidDataException("A front is listed twice.");
            state.Fronts.Add(front);
        }
        foreach(var item in retired.EnumerateArray())
        {
            var outcome=Text(item,"outcome");
            if(outcome is not ("repelled" or "recovered" or "static"))throw new InvalidDataException("A retired front has an invalid outcome.");
            var record=new NativeEscalationRetired{System=Name(item),Address=Address(item),Changed=Time(item,"changed"),Until=Time(item,"until"),Outcome=outcome};
            if(state.Retired.Any(other=>NativeEscalationMachine.Same(other.Address,record.Address)))throw new InvalidDataException("A retired front is listed twice.");
            state.Retired.Add(record);
        }
        return state;
    }
    private static string Text(JsonElement item,string name)=>item.GetProperty(name) is {ValueKind:JsonValueKind.String} value?value.GetString()??"":throw new InvalidDataException("Invalid member "+name+".");
    /// <summary>The latest time the file may carry (2100-01-01 UTC): a hand-edited time beyond it would overflow the clock arithmetic.</summary>
    internal const long MaximumTime=4_102_444_800;
    private static long Time(JsonElement item,string name)=>item.GetProperty(name).GetInt64() is var value and >=0 and <=MaximumTime?value:throw new InvalidDataException("Invalid member "+name+".");
    private static ulong Address(JsonElement item)=>item.GetProperty("address").GetUInt64() is var value and >0 and <=FactionIdentity.SystemMask?value:throw new InvalidDataException("Invalid member address.");
    private static string Name(JsonElement item)=>ValidName(Text(item,"system"))?Text(item,"system"):throw new InvalidDataException("Invalid member system.");
    /// <summary>A system name the file may carry: 1..64 characters, no control character, no leading or trailing space.</summary>
    internal static bool ValidName(string name)=>name.Length is >0 and <=MaximumNameLength&&name.Trim().Length==name.Length&&!name.Any(char.IsControl);

    internal static byte[] Write(NativeEscalationState state)
    {
        var node=new JsonObject
        {
            ["format"]=Format,["lastSeen"]=state.LastSeen,["nextSeedAt"]=state.NextSeedAt,
            ["fronts"]=new JsonArray(state.Fronts.Select(front=>
            {
                var item=new JsonObject{["system"]=front.System,["address"]=front.Address,["stage"]=front.Stage.ToString(),["since"]=front.Since,["changed"]=front.Changed,
                    ["score"]=front.Score,["hunting"]=front.Hunting};
                if(front.Coords is {} c)item["coords"]=new JsonArray(c.X,c.Y,c.Z);
                return (JsonNode)item;
            }).ToArray()),
            ["retired"]=new JsonArray(state.Retired.Select(retired=>(JsonNode)new JsonObject
                {["system"]=retired.System,["address"]=retired.Address,["changed"]=retired.Changed,["until"]=retired.Until,["outcome"]=retired.Outcome}).ToArray()),
        };
        return Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
    }
}

/// <summary>What the host gives the engine: the seeding candidates and the pack coordinates of a system (the neighbour index; null: unknown).</summary>
internal interface INativeEscalationWorld
{
    /// <summary>The candidates for <paramref name="seeds"/> (null: next to the static war file's systems, <paramref name="file"/>), with the host's exclusions
    /// (colonies, permit locks) applied. Null while the catalogue or the neighbour index is still building.</summary>
    IReadOnlyList<NativeEscalationCandidate>? Candidates(IReadOnlyList<string>? seeds,IReadOnlyList<NativeThargoidWar.WarSystem> file,double radiusLy);
    (double X,double Y,double Z)? Coordinates(ulong address);
}

/// <summary>What the readers see of the escalation: immutable, swapped whole after every change (docs/TW-WAR-BOARDS-SPEC.md section 15.5).</summary>
internal sealed record NativeEscalationSnapshot(IReadOnlyList<NativeEscalationSnapshot.Front> Fronts,IReadOnlyList<NativeEscalationSnapshot.Retired> Ended,long Revision)
{
    internal sealed record Front(string System,ulong Address,NativeEscalationStage Stage,long Since,long Changed,int Score,int? Threshold,long Due);
    internal sealed record Retired(string System,ulong Address,long Changed,string Outcome);
    internal static NativeEscalationSnapshot Empty{get;}=new([],[],0);
    private readonly Dictionary<ulong,long> stamps=Stamps(Fronts,Ended);
    /// <summary>The served-document stamp of a system the escalation touched (its last change), else 0.</summary>
    internal long Stamp(ulong address)=>stamps.GetValueOrDefault(address&FactionIdentity.SystemMask);
    /// <summary>The latest change of any front or retired front (0: none).</summary>
    internal long Latest=>stamps.Count==0?0:stamps.Values.Max();
    internal Front? Find(ulong address)=>Fronts.FirstOrDefault(front=>NativeEscalationMachine.Same(front.Address,address));
    private static Dictionary<ulong,long> Stamps(IReadOnlyList<Front> fronts,IReadOnlyList<Retired> ended)
    {
        var map=new Dictionary<ulong,long>();
        foreach(var retired in ended)map[retired.Address&FactionIdentity.SystemMask]=Math.Max(map.GetValueOrDefault(retired.Address&FactionIdentity.SystemMask),retired.Changed);
        foreach(var front in fronts)map[front.Address&FactionIdentity.SystemMask]=Math.Max(map.GetValueOrDefault(front.Address&FactionIdentity.SystemMask),front.Changed);
        return map;
    }
}

/// <summary>
/// The war escalation lifecycle (EDO_TW_ESCALATION, off by default; docs/TW-WAR-BOARDS-SPEC.md section 15; owner 2026-11-18). One engine per workspace and
/// process: it owns <c>tw-escalation.json</c>, advances the fronts on read (<see cref="Advance"/>, called at the start of each data call), counts the
/// player's effort after a committed call (<see cref="Record"/>), stores and removes the fronts' hunting grounds, and pushes the war-stage fronts into the
/// escalatable war list every reader shares (<see cref="NativeThargoidWar.SetEscalated"/>). Its lock is a leaf: file I/O and the hunting store only.
/// </summary>
internal sealed class NativeThargoidEscalation
{
    internal const string Variable="EDO_TW_ESCALATION";
    internal const int MaximumSeeds=8;
    /// <summary>Seconds between two evaluations when nothing is due (a file re-read and the last-seen stamp).</summary>
    internal const long CheckSeconds=30;

    private readonly object gate=new();
    private readonly string path;
    private NativeEscalationState state=new();
    private bool faulted;private string? loggedFault;
    private (long Length,DateTime Written)? stamp;
    private long nextCheck=long.MinValue,persistedSeen,revision;
    private bool loggedNoHunting,loggedNoCandidates;
    private NativeEscalationSnapshot snapshot=NativeEscalationSnapshot.Empty;

    internal NativeThargoidEscalation(string workspace,NativeThargoidWar war,IReadOnlyList<string>? seeds,NativeEscalationPolicy? policy=null)
    {
        if(!war.Escalating)throw new ArgumentException("The war list is not escalatable.",nameof(war));
        path=Path.Combine(Path.GetFullPath(workspace),NativeEscalationFile.FileName);
        War=war;Seeds=seeds;Policy=policy??NativeEscalationPolicy.Default;
        lock(gate){Load();Publish();}
    }

    internal NativeThargoidWar War{get;}
    /// <summary>The owner's seed names, or null: seeds next to the static war file's systems.</summary>
    internal IReadOnlyList<string>? Seeds{get;}
    internal NativeEscalationPolicy Policy{get;}
    /// <summary>The hunting ground store (EDO_TW_HUNTING on), else null: Incursion then serves no signal row (logged once).</summary>
    internal NativeHuntingGroundStore? Hunting{get;set;}
    internal NativeEscalationSnapshot Snapshot=>Volatile.Read(ref snapshot);
    internal bool Faulted{get{lock(gate)return faulted;}}

    // ---------------------------------------------------------------- the switch
    /// <summary>The switch value: null = off (absent, empty, 0, off, false, or invalid); empty = seeds next to the war file (1, on, true); else the seed names.
    /// <paramref name="invalid"/> is true for a value that is neither.</summary>
    internal static IReadOnlyList<string>? ParseSeeds(string? value,out bool invalid)
    {
        invalid=false;
        var text=(value??"").Trim();
        if(text.Length==0||text is "0"||text.Equals("off",StringComparison.OrdinalIgnoreCase)||text.Equals("false",StringComparison.OrdinalIgnoreCase))return null;
        if(text=="1"||text.Equals("on",StringComparison.OrdinalIgnoreCase)||text.Equals("true",StringComparison.OrdinalIgnoreCase)
            ||text.Equals(NativeThargoidCampaign.Setting,StringComparison.OrdinalIgnoreCase))return [];
        var names=text.Split([',',';'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(names.Length is 0 or >MaximumSeeds||!names.All(NativeEscalationFile.ValidName)||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)
        {invalid=true;return null;}
        return names;
    }
    /// <summary>
    /// The war list every reader shares: <paramref name="war"/> itself (the same instance) when the switch is off, invalid, or the war is the <c>here:</c>
    /// form; else an escalatable copy (<see cref="NativeThargoidWar.Escalatable"/>). Logs the decision once (the caller reads it once per process).
    /// </summary>
    internal static NativeThargoidWar Wrap(NativeThargoidWar war,string? value)
    {
        var seeds=ParseSeeds(value,out var invalid);
        if(invalid)OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.invalid",
            "EDO_TW_ESCALATION accepts campaign, 1 or up to 8 distinct system names separated by , or ;. The escalation stays off.");
        if(seeds is null)return war;
        if(war.Here is not null)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.here","EDO_TW_WAR is the here: test form, which names no system; the escalation stays off.");
            return war;
        }
        var campaign=NativeThargoidCampaign.Setting.Equals(value?.Trim(),StringComparison.OrdinalIgnoreCase);
        if(campaign&&!NativeThargoidCampaign.Stock(war))
        {
            OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.custom",
                "The campaign requires the stock Deciat war file. Custom listings are unchanged. Use 1 or a list of names for other fronts.");
            return war;
        }
        OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.on","The Thargoid war escalation is on: fronts start, grow and recede over the days.",
            new Dictionary<string,string?>{["seeds"]=campaign?NativeThargoidCampaign.Setting:seeds.Count==0?"near-war-file":string.Join(";",seeds),["staticSystems"]=(campaign?0:war.Systems.Count).ToString(CultureInfo.InvariantCulture)});
        return war.Escalatable(campaign);
    }

    private static readonly object sharedGate=new();
    private static (string Workspace,NativeThargoidEscalation? Engine)? shared;
    /// <summary>The process's engine for the environment's war list (null: the switch is off). One per workspace; the first workspace drives the shared
    /// war list (a second workspace in one process, only in tests, gets none and is logged).</summary>
    internal static NativeThargoidEscalation? FromEnvironment(string workspace,NativeThargoidWar war)
    {
        if(!war.Escalating)return null;
        var key=Path.GetFullPath(workspace);
        lock(sharedGate)
        {
            if(shared is {} known)
            {
                if(known.Workspace.Equals(key,StringComparison.OrdinalIgnoreCase))return known.Engine;
                OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.workspace","A second workspace in one process: only the first drives the war escalation.");
                return null;
            }
            var seeds=ParseSeeds(Environment.GetEnvironmentVariable(Variable),out _);
            var engine=new NativeThargoidEscalation(workspace,war,seeds??[],NativeEscalationPolicy.FromEnvironment());
            shared=(key,engine);
            return engine;
        }
    }

    /// <summary>Read-only launcher view. No manual scenario, save write, hunting signal or real-time clock is started by looking at the map.</summary>
    internal static NativeEscalationSnapshot MapSnapshot(string workspace,long now)=>
        Environment.GetEnvironmentVariable(NativeThargoidWorld.Variable)?.Trim()=="1"
            ?FromEnvironment(workspace,NativeThargoidWar.FromEnvironment())?.MapView(now)??NativeEscalationSnapshot.Empty
            :NativeEscalationSnapshot.Empty;

    internal NativeEscalationSnapshot MapView(long now)
    {
        lock(gate)
        {
            Refresh();
            if(faulted)return NativeEscalationSnapshot.Empty;
            if(War.Campaign&&NativeThargoidCampaign.Fresh(state))
            {
                // A zero deadline marks the preview. The first game call starts the clocks.
                return new(NativeThargoidCampaign.Opening(0,Policy).Select(front=>
                    new NativeEscalationSnapshot.Front(front.System,front.Address,front.Stage,0,0,0,Policy.Threshold(front.Stage),0)).ToArray(),[],revision);
            }
            if(now<NextDue()&&now-state.LastSeen<=Policy.HorizonDays*Policy.DaySeconds)return Snapshot;
            var copy=state.Copy();
            NativeEscalationMachine.Advance(copy,now,Policy,()=>null,War.FileNames,War.Campaign);
            return Describe(copy,revision);
        }
    }

    // ---------------------------------------------------------------- reads and writes
    /// <summary>
    /// Advances the fronts to <paramref name="now"/> (15.5) when something is due or <see cref="CheckSeconds"/> passed; persists and publishes a change.
    /// Never throws for I/O; a faulted file keeps every front off. The host's candidate lookup runs outside the engine's lock (the lock stays a leaf).
    /// </summary>
    internal void Advance(long now,INativeEscalationWorld world)
    {
        bool seedDue;
        lock(gate)
        {
            if(now<nextCheck&&nextCheck-now<=CheckSeconds)return; // a check further away was set by a clock that has gone back since
            Refresh();
            if(faulted){nextCheck=now+CheckSeconds;return;}
            // A seed may be due once the due transitions ran: a free slot now, or a front whose stage runs out (it may retire).
            seedDue=now>=state.NextSeedAt&&(!War.Campaign||!NativeThargoidCampaign.Fresh(state))
                &&(state.Fronts.Count<Policy.MaximumFronts||state.Fronts.Any(front=>NativeEscalationMachine.Due(front,Policy)<=now));
        }
        var candidates=seedDue?world.Candidates(Seeds,War.Campaign?NativeThargoidCampaign.Centres:War.FileSystems,Policy.SeedRadiusLy):null;
        Step(now,candidates,[],null);
    }

    /// <summary>Counts the efforts of one committed data call (15.3), after advancing to <paramref name="now"/>.</summary>
    internal void Record(IReadOnlyList<NativeEscalationEffort> efforts,long now,INativeEscalationWorld world)
    {
        if(efforts.Count==0)return;
        lock(gate)nextCheck=long.MinValue;
        Advance(now,world);
        var coords=efforts.Select(effort=>effort.Nearby&&effort.Systems.Count>0?world.Coordinates(effort.Systems[0]):null).ToArray();
        Step(now,null,efforts,coords);
    }

    /// <summary>One evaluation under the lock: the machine (with <paramref name="candidates"/>, null: no seed now), then the efforts, the hunting grounds, the
    /// file and the snapshot; the log lines after the lock. An arithmetic fault (a hand-edited time out of range) faults the engine instead of failing the call.</summary>
    private void Step(long now,IReadOnlyList<NativeEscalationCandidate>? candidates,IReadOnlyList<NativeEscalationEffort> efforts,IReadOnlyList<(double X,double Y,double Z)?>? coords)
    {
        var changes=new List<NativeEscalationChange>();long paused=0;var noCandidates=false;
        var credited=new List<(NativeEscalationEffort Effort,string System,int Score,int? Threshold)>();
        lock(gate)
        {
            if(faulted)return;
            var before=Structure(state);var seen=state.LastSeen;
            try
            {
                var result=NativeEscalationMachine.Advance(state,now,Policy,()=>candidates,War.FileNames,War.Campaign);
                changes.AddRange(result.Changes);paused=result.Paused;noCandidates=result.NoCandidates;
                for(var i=0;i<efforts.Count;i++)
                {
                    var (front,change)=NativeEscalationMachine.Effort(state,efforts[i],coords?[i],now,Policy);
                    if(front is null)continue;
                    credited.Add((efforts[i],front.System,change?.Score??front.Score,change is null?Policy.Threshold(front.Stage):Policy.Threshold(change.From)));
                    if(change is not null)changes.Add(change);
                }
            }
            catch(OverflowException error)
            {
                faulted=true;Publish();
                Fault("invalid",error,"The escalation file holds a time the clock cannot reach; no front is served and it is not overwritten.");
                return;
            }
            Hunt(changes);
            var horizon=Policy.HorizonDays*Policy.DaySeconds;
            // Written on a change of the fronts, the seeding clock or the retired list; the last-seen stamp alone at most every horizon/8 (at least a minute).
            if(!Structure(state).AsSpan().SequenceEqual(before)||now-persistedSeen>=Math.Max(60,horizon/8))Save();
            if(changes.Count>0||paused>0||credited.Count>0||state.LastSeen<seen)Publish();
            // After the machine every front is due later than now; a due time at or before now is a seed that waits (no candidate yet, or none today):
            // looked at again after the check interval, not at every call.
            var due=NextDue();
            nextCheck=Math.Min(now+CheckSeconds,due<=now?now+CheckSeconds:due);
        }
        foreach(var (effort,system,score,threshold) in credited)
            OfflineDiagnostics.Current?.Write("info","missions","tw.escalation.effort","Player effort counted for a Thargoid front.",
                new Dictionary<string,string?>{["system"]=system,["kind"]=effort.Kind,["points"]=effort.Points.ToString(CultureInfo.InvariantCulture),
                    ["score"]=score.ToString(CultureInfo.InvariantCulture),["threshold"]=threshold?.ToString(CultureInfo.InvariantCulture)});
        Report(changes,paused,noCandidates);
    }
    /// <summary>The state's bytes without the last-seen stamp (what a write must keep).</summary>
    private static byte[] Structure(NativeEscalationState value){var copy=value.Copy();copy.LastSeen=0;return NativeEscalationFile.Write(copy);}

    /// <summary>The hunting grounds of the changes (15.6): a front in Incursion or later stores one only when the store has none for the system (the owner's own
    /// ground is never replaced; <see cref="NativeHuntingGroundStore.AddIfAbsent"/> checks under the store's lock); leaving for Recovery or Calm removes the
    /// system's ground only when its source is <see cref="EscalationSource"/> (<see cref="NativeHuntingGroundStore.RemoveIfSource"/>). A store fault is logged and
    /// never stops the engine.</summary>
    private void Hunt(IReadOnlyList<NativeEscalationChange> changes)
    {
        foreach(var change in changes)
        {
            var front=state.Fronts.FirstOrDefault(candidate=>NativeEscalationMachine.Same(candidate.Address,change.Address));
            try
            {
                if(change.To==NativeEscalationStage.Incursion||change is {From:NativeEscalationStage.Calm,To:NativeEscalationStage.Alert or NativeEscalationStage.Invasion})
                {
                    // A catch-up that passed through Incursion and out again in this call stores nothing.
                    if(front is not {Stage:NativeEscalationStage.Incursion or NativeEscalationStage.Alert or NativeEscalationStage.Invasion or NativeEscalationStage.Controlled})continue;
                    if(Hunting is not {} store)
                    {
                        if(!loggedNoHunting){loggedNoHunting=true;OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.no-hunting",
                            "A front entered Incursion but EDO_TW_HUNTING is off: no non-human signal row is served for it.",new Dictionary<string,string?>{["system"]=change.System});}
                        continue;
                    }
                    front.Hunting=store.AddIfAbsent(front.System,EscalationSource);
                    if(!front.Hunting)OfflineDiagnostics.Current?.Write("info","missions","tw.escalation.hunting.kept",
                        "The front stores no hunting ground: the system already has one, or the store is full or faulted.",new Dictionary<string,string?>{["system"]=front.System});
                }
                else if(change.To is NativeEscalationStage.Recovery or NativeEscalationStage.Calm)
                {
                    if(front is not null)front.Hunting=false;
                    Hunting?.RemoveIfSource(change.System,EscalationSource);
                }
            }
            catch(ArgumentException)
            {
                OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.hunting.name","The front's name cannot be a hunting row centre.",new Dictionary<string,string?>{["system"]=change.System});
            }
            catch(Exception error)when(error is UnauthorizedAccessException or IOException)
            {
                OfflineDiagnostics.Current?.Write("error","missions","tw.escalation.hunting.write","The hunting store could not be written for a front.",
                    new Dictionary<string,string?>{["system"]=change.System},exception:error);
            }
        }
    }
    /// <summary>The source tag of the fronts' hunting grounds (the composer skips it while the switch is off).</summary>
    internal const string EscalationSource="escalation";

    private long NextDue()
    {
        var due=state.Fronts.Count==0?long.MaxValue:state.Fronts.Min(front=>NativeEscalationMachine.Due(front,Policy));
        if(state.Fronts.Count<Policy.MaximumFronts)due=Math.Min(due,state.NextSeedAt);
        return due;
    }

    private void Report(IReadOnlyList<NativeEscalationChange> changes,long paused,bool noCandidates)
    {
        if(paused>0)OfflineDiagnostics.Current?.Write("info","missions","tw.escalation.paused","The server was off beyond the horizon; the fronts' clocks moved forward by the excess.",
            new Dictionary<string,string?>{["seconds"]=paused.ToString(CultureInfo.InvariantCulture)});
        if(noCandidates)
        {
            if(!loggedNoCandidates){loggedNoCandidates=true;OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.no-candidates",
                "No system can start a front today (no seed resolves, or no populated system near the war file); retried after an escalation day.");}
        }
        else if(changes.Any(change=>change.Reason=="seed"))loggedNoCandidates=false;
        foreach(var change in changes)
            OfflineDiagnostics.Current?.Write("warning","missions","tw.escalation.stage","A Thargoid front changed stage.",
                new Dictionary<string,string?>{["system"]=change.System,["from"]=change.From.ToString(),["to"]=change.To.ToString(),["reason"]=change.Reason,
                    ["score"]=change.Score.ToString(CultureInfo.InvariantCulture),["at"]=change.At.ToString(CultureInfo.InvariantCulture)});
        if(changes.Count>0)
        {
            var view=Snapshot;
            OfflineDiagnostics.Current?.Write("info","missions","tw.escalation.fronts","The Thargoid fronts now.",
                new Dictionary<string,string?>{["fronts"]=string.Join(";",view.Fronts.Select(front=>front.System+"|"+front.Stage+"|"+front.Score.ToString(CultureInfo.InvariantCulture)+"/"
                    +(front.Threshold?.ToString(CultureInfo.InvariantCulture)??"-")+"|"+front.Due.ToString(CultureInfo.InvariantCulture))),
                    ["count"]=view.Fronts.Count.ToString(CultureInfo.InvariantCulture)});
        }
    }

    private NativeEscalationSnapshot Describe(NativeEscalationState source,long version)
    {
        var fronts=faulted?[]:source.Fronts.Select(front=>new NativeEscalationSnapshot.Front(front.System,front.Address,front.Stage,front.Since,front.Changed,front.Score,
            Policy.Threshold(front.Stage),NativeEscalationMachine.Due(front,Policy))).ToArray();
        var ended=faulted?[]:source.Retired.Select(retired=>new NativeEscalationSnapshot.Retired(retired.System,retired.Address,retired.Changed,retired.Outcome)).ToArray();
        return new(fronts,ended,version);
    }

    /// <summary>Builds the readers' snapshot and the war list's fronts from the state (under the lock).</summary>
    private void Publish()
    {
        var next=Describe(state,++revision);
        if(next.Fronts.SequenceEqual(Snapshot.Fronts)&&next.Ended.SequenceEqual(Snapshot.Ended))return;
        // The war list first, then the snapshot (whose stamps key the document caches): a reader that sees the new stamp also sees the new list, so a
        // document is never cached under a new stamp with the old phase (at worst one extra rebuild).
        War.SetEscalated(next.Fronts.Where(front=>NativeEscalationMachine.Phase(front.Stage) is not null).Select(front=>
            new NativeThargoidWar.WarSystem(front.Address,front.System,NativeEscalationMachine.Phase(front.Stage)!.Value,new Dictionary<string,NativeThargoidStationState>())
            {
                Modified=front.Changed,Escalated=true,
                StageDue=front.Due,
                Progress=front.Threshold is >0?Math.Clamp((double)front.Score/front.Threshold.Value,0,1):null,
                // Escalated Controlled serves Burning: never a dark look (15.1; docs/STATION-STATES.md).
                StationDefault=front.Stage==NativeEscalationStage.Controlled?NativeThargoidStationState.Burning:null,
            }).ToArray());
        Volatile.Write(ref snapshot,next);
    }

    // ---------------------------------------------------------------- the file
    private void Load()
    {
        stamp=FileStamp();
        try
        {
            if(!File.Exists(path)){state=new();faulted=false;return;}
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("The escalation file cannot be a link.");
            state=NativeEscalationFile.Parse(File.ReadAllBytes(path));faulted=false;loggedFault=null;
            persistedSeen=state.LastSeen;
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            state=new();faulted=true;stamp=null;   // possibly transient: read again at the next check
            Fault("unreadable",error,"The escalation file is unreadable right now; no front is served and nothing is written until a read succeeds.");
        }
        catch(InvalidDataException error)
        {
            state=new();faulted=true;
            Fault("invalid",error,"The escalation file is invalid; no front is served and it is not overwritten.");
        }
    }
    /// <summary>Re-reads the file when its size or write time changed (a hand edit), else nothing.</summary>
    private void Refresh()
    {
        if(stamp==FileStamp())return;
        Load();
        Publish();
    }
    private void Fault(string kind,Exception error,string message)
    {
        if(loggedFault==kind)return;
        loggedFault=kind;
        OfflineDiagnostics.Current?.Write("error","missions","tw.escalation.store."+kind,message,exception:error);
    }
    private (long,DateTime) FileStamp()
    {
        try{var info=new FileInfo(path);return info.Exists?(info.Length,info.LastWriteTimeUtc):(-1,DateTime.MinValue);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return (-2,DateTime.MinValue);}
    }
    private void Save()
    {
        if(faulted)return;
        var temporary=path+".tmp-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                stream.Write(NativeEscalationFile.Write(state));
                stream.Flush(true);
            }
            File.Move(temporary,path,true);
            stamp=FileStamp();persistedSeen=state.LastSeen;
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("error","missions","tw.escalation.store.write","The escalation file could not be written; the change is kept in memory and written again later.",exception:error);
        }
        finally{try{if(File.Exists(temporary))File.Delete(temporary);}catch(Exception error)when(error is IOException or UnauthorizedAccessException){}}
    }
}

/// <summary>The efforts one data call staged (15.3): cleared at the start of each store transaction attempt, read after the commit.</summary>
internal sealed class NativeEscalationEffortBuffer
{
    private readonly List<NativeEscalationEffort> pending=[];
    internal void Discard()=>pending.Clear();
    internal void Stage(NativeEscalationEffort effort){if(pending.Count<64)pending.Add(effort);}
    internal IReadOnlyList<NativeEscalationEffort> Drain(){var drained=pending.ToArray();pending.Clear();return drained;}
}
