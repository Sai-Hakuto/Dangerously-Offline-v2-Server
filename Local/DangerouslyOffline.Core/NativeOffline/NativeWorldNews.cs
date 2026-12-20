using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Thargoid war and colonisation milestones as world events (EDO_NEWS_WORLD, off by default; NEWS-STATS.md section 5.5). Like the director's Local News and the NPC carriers these are
/// <b>derived for one read and never stored</b>: the owner's war file allows 256 systems and the log holds 512 entries, and a cancelled claim must not leave a story behind.
/// <para>War: the reader's listed system gets one phase story, and GalNet gets one report per week and war state; both are dated by the last weekly tick (the digest's Thursday 07:00 UTC),
/// so an old war file still shows and the news renews every week. The <c>here:</c> test form names no system and stays board-only.</para>
/// <para>Colonies: one thread per claim, its stages read straight from the claim's own timestamps, scoped to the owner because the hubs exist only in that commander's documents.
/// The last stage, <see cref="WorldEventKinds.ColonyEstablished"/>, is the published primary port of colonisation slice 2.</para>
/// </summary>
internal sealed class NativeWorldNews(NativeThargoidWar war,Func<ulong,string?> systemName,Func<ulong,string?> colonyName)
{
    internal const string Variable="EDO_NEWS_WORLD";
    /// <summary>At most this many systems named per phase in the report; the rest read "and several more".</summary>
    internal const int MaximumNamesPerPhase=6;
    private const long Week=7*86400;
    private static readonly (NativeThargoidWarPhase Phase,string Key)[] ReportPhases=[(NativeThargoidWarPhase.Invasion,"invasion"),(NativeThargoidWarPhase.Controlled,"controlled"),(NativeThargoidWarPhase.Alert,"alert"),(NativeThargoidWarPhase.Recovery,"recovery")];

    internal static bool EnabledFromValue(string? value)=>(value??"").Trim()=="1";
    /// <summary>A repelled front's story stays this long after the front ended (real seconds; POLICY).</summary>
    internal const long RepelledNewsSeconds=7*86400;

    /// <summary>True when EDO_NEWS_WORLD is on (the war file's stories, the weekly report, the colony stories). False with the escalation on alone: only the
    /// fronts' stories and the phase stories of the fronts' systems (docs/TW-WAR-BOARDS-SPEC.md section 15.6).</summary>
    internal bool Base{get;init;}=true;
    /// <summary>The war escalation's snapshot (EDO_TW_ESCALATION; null: off).</summary>
    internal Func<NativeEscalationSnapshot>? Escalation{get;init;}

    /// <summary>The events of one Local News read: the reader's war phase, the fronts' stories of the reader's system, and the commander's colony milestones
    /// (<paramref name="colonies"/>: EDO_COLONISATION is on).</summary>
    internal IReadOnlyList<WorldEvent> Local(AccountState account,ulong system,long now,bool colonies)
    {
        var output=Base?Colonies(account,colonies).ToList():[];
        var name=systemName(system)??"";
        if(Listed&&war.PhaseOf(system,name,0) is {} phase&&war.Listed(system,name) is var listed&&(Base||listed?.Escalated==true))
            output.Add(WarStory(system,phase,now,listed?.Escalated==true?listed.Modified:0));
        if(Escalation?.Invoke() is {} view)output.AddRange(FrontStories(view,now,system));
        return output;
    }
    /// <summary>The events of one GalNet read: at most one war report, the fronts' stories, and the commander's colony milestones.</summary>
    internal IReadOnlyList<WorldEvent> Galnet(AccountState account,long now,bool colonies)
    {
        var output=Base?Colonies(account,colonies).ToList():[];
        if(Base&&Listed&&Report(now) is {} report)output.Add(report);
        if(Escalation?.Invoke() is {} view)output.AddRange(FrontStories(view,now,null));
        return output;
    }

    /// <summary>
    /// The fronts' stories (section 15.6), dated at the stage change: Rumour a sighting, Incursion ships attacked (both Local News of the front's system and
    /// GalNet), a war stage one GalNet item, a repelled front a story for <see cref="RepelledNewsSeconds"/>. <paramref name="system"/>: the Local News reader's
    /// system (only its own stories, and no GalNet-only one); null for GalNet. Ids are stable per kind, system and stage start.
    /// </summary>
    private static IEnumerable<WorldEvent> FrontStories(NativeEscalationSnapshot view,long now,ulong? system)
    {
        foreach(var front in view.Fronts)
        {
            if(system is {} reader&&!NativeEscalationMachine.Same(reader,front.Address))continue;
            var kind=front.Stage switch
            {
                NativeEscalationStage.Rumour=>WorldEventKinds.ThargoidSighting,
                NativeEscalationStage.Incursion=>WorldEventKinds.ThargoidIncursion,
                NativeEscalationStage.Alert when system is null=>WorldEventKinds.ThargoidFrontAlert,
                NativeEscalationStage.Invasion when system is null=>WorldEventKinds.ThargoidFrontInvasion,
                NativeEscalationStage.Controlled when system is null=>WorldEventKinds.ThargoidFrontControlled,
                NativeEscalationStage.Recovery when system is null=>WorldEventKinds.ThargoidFrontRecovery,
                _=>null,
            };
            if(kind is not null)yield return FrontStory(kind,front.Address,front.Since,Math.Min(front.Changed,now));
        }
        foreach(var ended in view.Ended)
        {
            if(ended.Outcome!="repelled"||now-ended.Changed>=RepelledNewsSeconds||system is {} reader&&!NativeEscalationMachine.Same(reader,ended.Address))continue;
            yield return FrontStory(WorldEventKinds.ThargoidRepelled,ended.Address,ended.Changed,Math.Min(ended.Changed,now));
        }
    }
    private static WorldEvent FrontStory(string kind,ulong address,long since,long time)
    {
        var system=address&FactionIdentity.SystemMask;
        return new(WorldEventLog.Id(kind,system,since),time,kind,system,[],[],"",WorldEventLog.Payload(("thread","thargoid:"+system.ToString(CultureInfo.InvariantCulture))));
    }

    private bool Listed=>war.Here is null&&war.Systems.Count>0;
    /// <summary>The last weekly war tick at or before <paramref name="now"/>.</summary>
    private static long LastTick(long now)=>NativeThargoidWorld.TickAnchor+NativeThargoidDigestServices.Shift(NativeThargoidWorld.TickAnchor,now)-Week;

    private static string PhaseKind(NativeThargoidWarPhase phase)=>phase switch
    {
        NativeThargoidWarPhase.Alert=>WorldEventKinds.ThargoidAlert,
        NativeThargoidWarPhase.Invasion=>WorldEventKinds.ThargoidInvasion,
        NativeThargoidWarPhase.Controlled=>WorldEventKinds.ThargoidControlled,
        _=>WorldEventKinds.ThargoidRecovery,
    };
    /// <param name="modified">An escalation front's change time (0: a war-file system, dated by the last weekly tick): its phase story is dated by its stage change.</param>
    private static WorldEvent WarStory(ulong system,NativeThargoidWarPhase phase,long now,long modified=0)
    {
        var tick=modified>0?Math.Min(modified,now):LastTick(now);var kind=PhaseKind(phase);
        return new(WorldEventLog.Id(kind,system,tick),tick,kind,system,[],[],"",WorldEventLog.Payload(("thread","thargoid:"+system.ToString(CultureInfo.InvariantCulture))));
    }

    /// <summary>The week's report: the listed systems per phase in file order (the first listing of a system wins), at most <see cref="MaximumNamesPerPhase"/> each. Null when nothing is listed.</summary>
    private WorldEvent? Report(long now)
    {
        var tick=LastTick(now);var pairs=new List<(string Key,object? Value)>{("thread","thargoid:report")};
        var key=new List<object>{tick};
        var systems=Unique();
        foreach(var (phase,name) in ReportPhases)
        {
            var tokens=systems.Where(listed=>listed.Phase==phase).Select(Token).ToArray();
            if(tokens.Length==0)continue;
            key.Add(name);key.AddRange(tokens);
            pairs.Add((name,string.Join('\n',tokens.Take(MaximumNamesPerPhase))));
            if(tokens.Length>MaximumNamesPerPhase)pairs.Add((name+"More","1"));
        }
        return pairs.Count==1?null:new(WorldEventLog.Id(WorldEventKinds.ThargoidReport,key.ToArray()),tick,WorldEventKinds.ThargoidReport,0,[],[],"",WorldEventLog.Payload(pairs.ToArray()));
    }
    /// <summary>One row per system, the first listing winning as in <see cref="NativeThargoidWar.PhaseOf"/>, so the report and Local News agree. An id and a name of one system are merged through the name lookup.</summary>
    private IReadOnlyList<NativeThargoidWar.WarSystem> Unique()
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The war file's systems only: an escalation front has its own GalNet item per stage, dated at its change (docs/TW-WAR-BOARDS-SPEC.md section 15.6).
        return war.Systems.Where(listed=>!listed.Escalated&&seen.Add(listed.Address==0?listed.Name:systemName(listed.Address&FactionIdentity.SystemMask) is {Length:>0} name?name:"#"+(listed.Address&FactionIdentity.SystemMask).ToString(CultureInfo.InvariantCulture))).ToArray();
    }
    private static string Token(NativeThargoidWar.WarSystem listed)=>listed.Address!=0?(listed.Address&FactionIdentity.SystemMask).ToString(CultureInfo.InvariantCulture):listed.Name;

    /// <summary>The report's sentences, one per phase, names in file order. Unknown ids are left out; empty when no listed system has a name.</summary>
    internal static string ReportText(WorldEvent report,bool russian,Func<ulong,string?> nameOf)
    {
        var sentences=new List<string>();
        foreach(var (phase,key) in ReportPhases)
        {
            var names=report.Value(key).Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(token=>TokenName(token,russian,nameOf)).OfType<string>().ToArray();
            if(names.Length>0)sentences.Add(Sentence(phase,names,report.Value(key+"More")=="1",russian));
        }
        return string.Join(" ",sentences);
    }
    private static string? TokenName(string token,bool russian,Func<ulong,string?> nameOf)
    {
        if(!token.All(char.IsAsciiDigit)||!ulong.TryParse(token,NumberStyles.None,CultureInfo.InvariantCulture,out var address))return NativeNewsLanguage.Name(token,russian);
        return nameOf(address) is {Length:>0} name?name:null;
    }
    private static string Sentence(NativeThargoidWarPhase phase,string[] names,bool more,bool russian)
    {
        var single=names.Length==1&&!more;
        if(russian)
        {
            var list=Join(names,more,"ещё в нескольких"," и ");
            return phase switch
            {
                NativeThargoidWarPhase.Invasion=>$"Вторжение идёт в {(single?"системе":"системах")} {list}.",
                NativeThargoidWarPhase.Alert=>$"Тревога объявлена в {(single?"системе":"системах")} {list}.",
                NativeThargoidWarPhase.Controlled=>single?$"Под контролем таргоидов находится система {list}.":$"Под контролем таргоидов находятся системы {Join(names,more,"ещё несколько других"," и ")}.",
                _=>$"Восстановление идёт в {(single?"системе":"системах")} {list}.",
            };
        }
        var text=Join(names,more,"several other systems"," and ");
        return phase switch
        {
            NativeThargoidWarPhase.Invasion=>$"Invasion under way in {text}.",
            NativeThargoidWarPhase.Alert=>$"Alert declared in {text}.",
            NativeThargoidWarPhase.Controlled=>single?$"{text} remains under Thargoid control.":$"{text} remain under Thargoid control.",
            _=>$"Recovery under way in {text}.",
        };
    }
    /// <summary>"A, B and C" / "A, B and several more".</summary>
    private static string Join(string[] names,bool more,string tail,string and)
    {
        if(more)return string.Join(", ",names)+and+tail;
        return names.Length==1?names[0]:string.Join(", ",names[..^1])+and+names[^1];
    }

    /// <summary>Each stage of a valid claim, as its own timestamp says (a cancelled claim is kept as failed but tells no story, so its stories are gone too).</summary>
    private IEnumerable<WorldEvent> Colonies(AccountState account,bool colonies)
    {
        if(!colonies)yield break;
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||claim.IsFailed)continue;
            foreach(var (kind,time,station) in Milestones(claim))
                if(time>0)yield return Milestone(account,claim,kind,time,station);
        }
    }
    /// <summary>One stage of a claim as a world event (the id names the claim and the stage, so a read repeats it exactly).</summary>
    internal WorldEvent Milestone(AccountState account,NativeColonyClaim claim,string kind,long time,string? station=null)=>new(WorldEventLog.Id(kind,account.Id,claim.SystemAddress,claim.ClaimedUnix),time,kind,claim.SystemAddress,[],[],account.Id,
        WorldEventLog.Payload(("thread",WorldEventLog.Id("thread",account.Id,claim.SystemAddress,claim.ClaimedUnix)),("systemName",colonyName(claim.SystemAddress)),("from",claim.OriginSystem),("station",station)));
    /// <summary>The stages this claim has reached. The established stage needs a valid published port (<see cref="NativeColonyClaim.Established"/>): its stories name the station.</summary>
    private static IEnumerable<(string Kind,long Time,string? Station)> Milestones(NativeColonyClaim claim)
    {
        yield return (WorldEventKinds.ColonyClaimed,claim.ClaimedUnix,null);
        yield return (WorldEventKinds.ColonyDeployed,claim.DeployedUnix??0,null);
        yield return (WorldEventKinds.ColonyComplete,claim.CompletedUnix??0,null);
        yield return (WorldEventKinds.ColonyEstablished,claim.Established?claim.Station!.EstablishedUnix:0,claim.Established?claim.Station!.Name:null);
    }
}
