using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>
/// Story items for Local News and GalNet, written only from the world-event log (<see cref="WorldEventLog"/>; NEWS-STATS.md section 5).
/// <list type="bullet">
/// <item>English and Russian template sets, three phrasings per story kind; the phrasing is chosen by SHA-256 of the event id (the same
/// event always reads the same, in both languages).</item>
/// <item>No repetition: one story per event, and only the newest event of a thread (a conflict's pending, active and ended phases, a goal's
/// launch, tiers and end, a carrier's moves) is shown; at most <see cref="LocalPerDay"/> / <see cref="GalnetPerDay"/> stories per day of
/// event time, chosen by priority, then time, then id (deterministic).</item>
/// <item>Templates contain no '$' ':' ';' (localisation syntax in the Local News line; NativeNewsServices.LocalText would replace them) and no
/// commander names: personal events (engineer unlocks) speak of "a pilot".</item>
/// </list>
/// </summary>
internal static class NativeNewsStories
{
    /// <summary>At most this many director stories in one station's Local News per day and in all (4.6), so a station keeps room for war and goal stories.</summary>
    internal const int DirectorPerDay=2,DirectorTotal=3;
    internal const int LocalWindowDays=7,GalnetWindowDays=14,PersistentWindowDays=60,LocalPerDay=4,MaximumLocal=8,GalnetPerDay=3;
    internal sealed record Story(string EventId,long Time,string Title,string Text,string Image,IReadOnlyList<NativeNewsServices.Link> Links,bool Sticky,int Priority);
    /// <summary>Name lookups (packs): a system's name, a market's name in a system. Null when unknown.</summary>
    internal sealed record Names(Func<ulong,string?> System,Func<ulong,ulong,string?> Market);
    private sealed record Template(int Priority,string Image,bool Local,bool Galnet,bool Sticky,int WindowDays,string[] En,string[] Ru);

    internal static bool Russian(string? language)=>NativeNewsLanguage.Normalize(language)=="ru";

    // ------------------------------------------------------------------ selection

    // A goal may close well before its advertised deadline. Even after the result ages out of
    // this feed, the launch and progress must not reopen the order for that account.
    private static IReadOnlyList<WorldEvent> Visible(IReadOnlyList<WorldEvent> events,string account,long now)
    {
        var visible=events.Where(item=>item.Time<=now&&item.VisibleTo(account));
        var closed=visible.Where(item=>item.Kind==WorldEventKinds.GoalConcluded)
            .Select(item=>item.Value("thread")).Where(thread=>thread.Length>0).ToHashSet(StringComparer.Ordinal);
        return visible.Where(item=>item.Kind is not (WorldEventKinds.GoalLaunched or WorldEventKinds.GoalTier or WorldEventKinds.GoalProgress)
            ||!closed.Contains(item.Value("thread"))).ToArray();
    }

    /// <summary>Local News stories of <paramref name="system"/> for <paramref name="account"/>, plus the list of goals running elsewhere.</summary>
    internal static IReadOnlyList<Story> Local(IReadOnlyList<WorldEvent> events,string account,ulong system,long now,bool russian,Names names)
    {
        var candidates=new List<(WorldEvent Event,string Key,Template Template)>();
        var visible=Visible(events,account,now);
        foreach(var item in visible)
        {
            if(item.Kind==WorldEventKinds.CarrierCountdown&&(item.Number("expiry")<=(ulong)Math.Max(0,now)||item.Number("expiry")>253402300799))continue;
            // A persisted director GalNet record is for GalNet only: Local News reads the request-time records (4.6).
            if(WorldEventKinds.Director(item.Kind)&&item.Value("gn")=="1")continue;
            var key=LocalKey(item,system);
            // The carrier's arrival (or commissioning) stays while it is still there: a later move, schedule or cancel replaces it in its thread.
            var stationed=item.System==system&&item.Kind is WorldEventKinds.CarrierJumped or WorldEventKinds.CarrierCommissioned;
            if(key is null||!Templates.TryGetValue(key,out var template)||!template.Local||!stationed&&!InWindow(item,template,now,LocalWindowDays))continue;
            candidates.Add((item,key,template));
        }
        candidates=LimitDirector(candidates);
        candidates=LimitHooks(candidates,NativeNewsHooks.LocalPerDay,NativeNewsHooks.LocalTotal);
        var stories=Choose(candidates,LocalPerDay,MaximumLocal,now,russian,names,system);
        if(GoalsElsewhere(visible,system,now,russian,names) is {} list)stories.Add(list);
        return stories;
    }
    /// <summary>The newest director stories of a feed within the per-day and total quotas (priority, then time, then id); every other story passes untouched.</summary>
    private static List<(WorldEvent Event,string Key,Template Template)> LimitDirector(List<(WorldEvent Event,string Key,Template Template)> candidates)
    {
        if(!candidates.Any(entry=>WorldEventKinds.Director(entry.Event.Kind)))return candidates;
        var kept=new HashSet<string>(StringComparer.Ordinal);var days=new Dictionary<long,int>();
        // One story per event (a phase of the thread supersedes the earlier ones in Choose), so the quota counts threads.
        foreach(var entry in candidates.Where(entry=>WorldEventKinds.Director(entry.Event.Kind)).OrderByDescending(entry=>entry.Event.Number("prio")).ThenByDescending(entry=>entry.Event.Time).ThenBy(entry=>entry.Event.Id,StringComparer.Ordinal))
        {
            var thread=entry.Event.Value("thread");
            if(kept.Contains(thread))continue;
            if(kept.Count>=DirectorTotal)break;
            var day=NativeNewsServices.Midnight(entry.Event.Time);
            if(days.GetValueOrDefault(day)>=DirectorPerDay)continue;
            days[day]=days.GetValueOrDefault(day)+1;kept.Add(thread);
        }
        return candidates.Where(entry=>!WorldEventKinds.Director(entry.Event.Kind)||kept.Contains(entry.Event.Value("thread"))).ToList();
    }
    /// <summary>GalNet stories for <paramref name="account"/>, at most <paramref name="maximum"/>. Faction-war stories pass only through the player's
    /// <paramref name="audience"/> (round 3, FW-D42 Q6); without one, none is shown (the host supplies it from S3 on).</summary>
    internal static IReadOnlyList<Story> Galnet(IReadOnlyList<WorldEvent> events,string account,long now,bool russian,Names names,int maximum,FactionWarAudience? audience=null)
    {
        var candidates=new List<(WorldEvent Event,string Key,Template Template)>();
        IReadOnlySet<string>? factionWar=null;
        foreach(var item in Visible(events,account,now))
        {
            if(FactionWarKind(item.Kind)&&!(factionWar??=FactionWarSelect(events,account,audience,now)).Contains(item.Id))continue;
            var key=Key(item);
            if(key is null||!Templates.TryGetValue(key,out var template)||!template.Galnet||!InWindow(item,template,now,GalnetWindowDays))continue;
            candidates.Add((item,key,template));
        }
        return Choose(LimitHooks(candidates,NativeNewsHooks.GalnetPerDay,NativeNewsHooks.GalnetTotal),GalnetPerDay,maximum,now,russian,names,0);
    }
    /// <summary>The news hook stories of a feed within their own per-day and total quotas (priority, then time, then id; one per thread), so contract news never
    /// crowds out war, goal or carrier stories; every other story passes untouched (EDO_NEWS_HOOKS, NativeNewsHooks).</summary>
    private static List<(WorldEvent Event,string Key,Template Template)> LimitHooks(List<(WorldEvent Event,string Key,Template Template)> candidates,int perDay,int total)
    {
        if(!candidates.Any(entry=>WorldEventKinds.Hook(entry.Event.Kind)))return candidates;
        static string Thread(WorldEvent item)=>item.Value("thread") is {Length:>0} named?named:item.Id;
        // Each thread is charged as Choose shows it: by its newest event (its day and priority), not by an older phase of higher rank.
        var newest=candidates.Where(entry=>WorldEventKinds.Hook(entry.Event.Kind)).OrderByDescending(entry=>entry.Event.Time).ThenBy(entry=>entry.Event.Id,StringComparer.Ordinal)
            .DistinctBy(entry=>Thread(entry.Event),StringComparer.Ordinal);
        var kept=new HashSet<string>(StringComparer.Ordinal);var days=new Dictionary<long,int>();
        foreach(var entry in newest.OrderByDescending(entry=>entry.Template.Priority).ThenByDescending(entry=>entry.Event.Time).ThenBy(entry=>entry.Event.Id,StringComparer.Ordinal))
        {
            var thread=Thread(entry.Event);
            if(kept.Count>=total)break;
            var day=NativeNewsServices.Midnight(entry.Event.Time);
            if(days.GetValueOrDefault(day)>=perDay)continue;
            days[day]=days.GetValueOrDefault(day)+1;kept.Add(thread);
        }
        return candidates.Where(entry=>!WorldEventKinds.Hook(entry.Event.Kind)||kept.Contains(Thread(entry.Event))).ToList();
    }
    // ------------------------------------------------------------------ faction-war audience (round 3, FW-D42 Q6)

    /// <summary>
    /// Who sees which faction-war stories: the galaxy-wide pool (about 900 a day over the 28,333-system study region) is never served whole. A player
    /// gets the stories of systems within <see cref="FactionWarNearLy"/> of their position and of the anchors (hubs, Colonia), at most
    /// <see cref="FactionWarLocalPerDay"/> new ones a day (outcomes first), plus every outcome, ruin or liberation of a faction they fought for.
    /// </summary>
    internal sealed record FactionWarAudience(Func<ulong,double?> DistanceLy,IReadOnlySet<string> FoughtFor,IReadOnlySet<ulong> Anchors);
    internal const double FactionWarNearLy=40;
    internal const int FactionWarLocalPerDay=10;
    /// <summary>Round 4 (FW-D43): the host lists in <see cref="FactionWarAudience.FoughtFor"/> only the factions the player fought for in this many days.</summary>
    internal const int FactionWarFoughtForDays=30;
    internal static bool FactionWarKind(string kind)=>kind is WorldEventKinds.FactionWarStory or WorldEventKinds.FactionWarFootholdStarted
        or WorldEventKinds.FactionWarFootholdArrived or WorldEventKinds.FactionWarRuin or WorldEventKinds.FactionWarLiberation;
    /// <summary>Outcome-like stories rank first in the daily cap: outcomes, commanders, ruin and liberation 3; the peak and arrivals 2; starts 1.</summary>
    internal static int FactionWarRank(WorldEvent item)=>item.Kind switch
    {
        WorldEventKinds.FactionWarRuin or WorldEventKinds.FactionWarLiberation=>3,
        WorldEventKinds.FactionWarFootholdArrived=>2,
        WorldEventKinds.FactionWarFootholdStarted=>1,
        _=>item.Value("stage") is "attacker" or "defender" or "draw" || item.Value("stage").StartsWith("hero.",StringComparison.Ordinal)?3
          :item.Value("stage")=="peak"?2:item.Value("stage") is "start" or "incident"?1:0,
    };
    /// <summary>The ids of the faction-war events <paramref name="audience"/> may see (none without an audience).</summary>
    internal static IReadOnlySet<string> FactionWarSelect(IReadOnlyList<WorldEvent> events,string account,FactionWarAudience? audience,long now)
    {
        var selected=new HashSet<string>(StringComparer.Ordinal);
        if(audience is null)return selected;
        var local=new List<WorldEvent>();
        foreach(var item in events)
        {
            if(!FactionWarKind(item.Kind)||!item.VisibleTo(account)||item.Time>now)continue;
            if(FactionWarRank(item)==3&&item.Factions.Any(audience.FoughtFor.Contains)){selected.Add(item.Id);continue;}
            if(audience.Anchors.Contains(item.System)||audience.DistanceLy(item.System) is double d&&d<=FactionWarNearLy)local.Add(item);
        }
        foreach(var day in local.GroupBy(item=>NativeNewsServices.Midnight(item.Time)))
            foreach(var item in day.OrderByDescending(FactionWarRank).ThenByDescending(item=>item.Time).ThenBy(item=>item.Id,StringComparer.Ordinal).Take(FactionWarLocalPerDay))
                selected.Add(item.Id);
        return selected;
    }

    private static bool InWindow(WorldEvent item,Template template,long now,int days)
    {
        if(item.Kind is WorldEventKinds.GoalLaunched or WorldEventKinds.GoalTier or WorldEventKinds.GoalProgress)return item.Number("expiry") is var expiry&&(long)expiry>now;
        return now-item.Time<=(long)Math.Max(days,template.WindowDays)*86400;
    }
    private static List<Story> Choose(List<(WorldEvent Event,string Key,Template Template)> candidates,int perDay,int maximum,long now,bool russian,Names names,ulong local)
    {
        // Newest event of each thread only (a later phase supersedes the earlier ones; candidates arrive newest first). Round 5: at the same time a
        // faction-war story beat wins over the BGS conflict event of its war (they share the war's thread), never the event id's hash order.
        var threads=new HashSet<string>(StringComparer.Ordinal);var latest=new List<(WorldEvent Event,string Key,Template Template)>();
        foreach(var entry in candidates.OrderByDescending(value=>value.Event.Time).ThenByDescending(value=>value.Event.Kind==WorldEventKinds.FactionWarStory?1:0)
            // Multiple sales can be credited in one second. Prefer the highest accepted volume, including over the opening.
            .ThenByDescending(value=>value.Event.Kind==WorldEventKinds.GoalProgress?value.Event.Number("accepted"):0).ThenBy(value=>value.Event.Id,StringComparer.Ordinal))
        {
            var thread=entry.Event.Value("thread");
            if(threads.Add(thread.Length>0?thread:entry.Event.Id))latest.Add(entry);
        }
        var days=new Dictionary<long,int>();var output=new List<Story>();
        foreach(var (item,key,template) in latest.OrderByDescending(value=>Rank(value.Event,value.Template)).ThenByDescending(value=>value.Event.Time).ThenBy(value=>value.Event.Id,StringComparer.Ordinal))
        {
            if(output.Count>=maximum)break;
            var day=NativeNewsServices.Midnight(item.Time);
            if(days.GetValueOrDefault(day)>=perDay)continue;
            if(Write(item,key,template,russian,names,local) is not {} story)continue;
            days[day]=days.GetValueOrDefault(day)+1;output.Add(story);
        }
        return output.OrderByDescending(story=>story.Sticky).ThenByDescending(story=>story.Time).ThenBy(story=>story.EventId,StringComparer.Ordinal).ToList();
    }
    /// <summary>A story's rank: its template priority, except a director story's own by tier (2-4; every war story is 5 or more, so a director story never pushes one out).</summary>
    private static int Rank(WorldEvent item,Template template)=>WorldEventKinds.Director(item.Kind)&&item.Number("prio") is >0 and var priority?(int)priority:template.Priority;
    /// <summary>One item listing the goals that run in other systems (from their launch events; the goal's own system has its sticky story).</summary>
    private static Story? GoalsElsewhere(IReadOnlyList<WorldEvent> visible,ulong system,long now,bool russian,Names names)
    {
        var running=visible.Where(item=>item.Kind==WorldEventKinds.GoalLaunched&&item.System!=system&&(long)item.Number("expiry")>now)
            .OrderBy(item=>item.Time).ThenBy(item=>item.Id,StringComparer.Ordinal).ToArray();
        if(running.Length==0)return null;
        var lines=running.Select(item=>russian
            ?$"{item.Value("goal")} - {SystemName(item,item.System,names,true)??"неизвестная система"} (до {RussianDate((long)item.Number("expiry"))})"
            :$"{NativeNewsLanguage.Prose(English(item,"goal"),false,"Community goal")} - {SystemName(item,item.System,names,false)??"unknown system"} (until {NativeNewsServices.GameDate((long)item.Number("expiry"))})");
        return new("cg-list",now,russian?"Текущие общие цели":"Community goals in progress",string.Join("\n",lines),"CommunityNewsFeed_9",[],false,0);
    }

    // ------------------------------------------------------------------ template keys

    /// <summary>The template of an event as galaxy news (conflicts split by type and outcome).</summary>
    private static string? Key(WorldEvent item)
    {
        var election=item.Value("type")=="election";
        return item.Kind switch
        {
            WorldEventKinds.ConflictPending=>election?"election.pending":"war.pending",
            WorldEventKinds.ConflictActive=>election?"election.active":"war.active",
            WorldEventKinds.ConflictEnded=>(election?"election.":"war.")+(item.Value("winner").Length>0?"won":"drawn"),
            WorldEventKinds.SettlementCaptured=>"settlement."+item.Value("cause"),
            WorldEventKinds.GoalLaunched or WorldEventKinds.GoalProgress or WorldEventKinds.GoalConcluded
                when item.Value("action").Length>0=>"director."+item.Kind,
            _ when WorldEventKinds.Director(item.Kind)=>item.Value("story"),
            _ when WorldEventKinds.Hook(item.Kind)=>NativeNewsHooks.Key(item),
            _=>item.Kind,
        };
    }
    /// <summary>The template of an event in the Local News of <paramref name="system"/>: its own system, or the origin of a carrier jump.</summary>
    private static string? LocalKey(WorldEvent item,ulong system)
    {
        if(item.System==system&&item.Number("near")==0)return Key(item);
        if(WorldEventKinds.Director(item.Kind)&&item.Number("near")==system)return Key(item);
        if(item.Kind==WorldEventKinds.CarrierCountdown&&item.Number("from")==system)return Key(item);
        if(item.Kind==WorldEventKinds.ColonyClaimed&&item.Number("from")==system)return Key(item);   // the claim is filed at the origin station; the target has nothing to dock at yet
        return item.Kind==WorldEventKinds.CarrierJumped&&item.Number("from")==system?"carrier.departed":null;
    }

    // ------------------------------------------------------------------ writing

    private static Story? Write(WorldEvent item,string key,Template template,bool russian,Names names,ulong local)
    {
        var values=Values(item,russian,names,key=="carrier.departed"?local:item.System);
        // A colony target is often in no pack: a claim with no name anywhere reads its own phrasing, and a named one always names the system.
        if(item.Kind.StartsWith("colony.",StringComparison.Ordinal)&&!values.ContainsKey("system")&&Templates.TryGetValue(key+Unnamed,out var unnamed))template=unnamed;
        var variants=russian?template.Ru:template.En;
        // The seeded phrasing, or the next one whose required values are all known (a story about a system needs its name; a pack without
        // it would print a hole): none fits, no story, as the generator always did for unnamed systems.
        var count=variants.Length/2;var pick=Pick(item.Id,count);
        var chosen=Enumerable.Range(0,count).Select(offset=>(pick+offset)%count).Cast<int?>()
            .FirstOrDefault(index=>Placeholders(variants[index!.Value*2]+variants[index.Value*2+1]).All(name=>Optional.Contains(name)||values.ContainsKey(name)));
        if(chosen is not {} index)return null;
        var title=variants[index*2];var text=variants[index*2+1];
        var links=item.System!=0&&SystemName(item,item.System,names,russian) is {Length:>0} linked?new[]{new NativeNewsServices.Link(linked,item.System)}:[];
        return new(item.Id,item.Time,Fill(title,values),Fill(text,values),template.Image,links,template.Sticky,template.Priority);
    }
    /// <summary>Values a phrasing may leave empty (a goal without a subtitle, a conflict without a stake, a first controller).</summary>
    private static readonly HashSet<string> Optional=new(["subtitle","assetSentence","previousSentence"],StringComparer.Ordinal);
    private static IEnumerable<string> Placeholders(string template)
    {
        for(var start=template.IndexOf('{');start>=0;start=template.IndexOf('{',start+1))
            if(template.IndexOf('}',start) is var end&&end>start)yield return template[(start+1)..end];
    }
    /// <summary>The phrasing index: the first four bytes of SHA-256 of the event id (stable across processes, unlike string hashes).</summary>
    internal static int Pick(string id,int count)=>count<=1?0:(int)(BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes("edo-news-pick:"+id)),0)%(uint)count);
    private static string? SystemName(WorldEvent item,ulong system,Names names,bool russian)
    {
        if(system==0)return null;
        var stored=(item.Kind.StartsWith("cg.",StringComparison.Ordinal)||item.Kind.StartsWith("colony.",StringComparison.Ordinal))&&system==item.System?item.Value("systemName"):"";
        if(stored.Length>0&&(russian||!NativeNewsLanguage.Cyrillic(stored)))return stored;
        try{return names.System(system) is {Length:>0} name?NativeNewsLanguage.Name(name,russian):stored.Length>0?NativeNewsLanguage.Name(stored,russian):null;}
        catch(Exception error)when(error is not OutOfMemoryException){return stored.Length>0?NativeNewsLanguage.Name(stored,russian):null;}
    }
    private static string? Market(ulong system,ulong market,Names names)
    {
        if(system==0||market==0)return null;
        try{return names.Market(system,market) is {Length:>0} name?name:null;}
        catch(Exception error)when(error is not OutOfMemoryException){return null;}
    }
    /// <summary>A community goal text for an English reader: the pack's English wording (<c>goalEn</c>, <c>subtitleEn</c>, <c>successEn</c>) when the
    /// event carries it, else the primary text.</summary>
    private static string English(WorldEvent item,string key)=>item.Value(key+"En") is {Length:>0} english?english:item.Value(key);
    private static Dictionary<string,string> Values(WorldEvent item,bool russian,Names names,ulong system)
    {
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        void Set(string key,string? value){if(!string.IsNullOrWhiteSpace(value))values[key]=value;}
        Set("system",SystemName(item,system,names,russian));
        Set("origin",SystemName(item,item.Number("from"),names,russian)); // unknown (a back-filled position): phrasings without it are used
        Set("destination",SystemName(item,item.Number("to"),names,russian)??(russian?"глубокий космос":"deep space"));
        foreach(var key in new[]{"a","b","faction","winner","engineer"})Set(key,NativeNewsLanguage.Name(item.Value(key),russian));
        foreach(var key in new[]{"tier","tiers","bank","station","percent"})Set(key,item.Value(key));
        Set("goal",NativeNewsLanguage.Prose(russian?item.Value("goal"):English(item,"goal"),russian,"Community goal"));
        // Conflicts: the loser, the winner's prize (the loser's stake), the war word in each case the Russian templates need.
        var winner=item.Value("winner");
        if(winner.Length>0)
        {
            var loser=winner==item.Value("a")?item.Value("b"):item.Value("a");Set("loser",NativeNewsLanguage.Name(loser,russian));
            var asset=Market(item.System,winner==item.Value("a")?item.Number("stakeB"):item.Number("stakeA"),names);
            values["assetSentence"]=asset is null?"":russian?$" Под контролем фракции {winner} теперь находится {asset}.":$" {NativeNewsLanguage.Name(winner,false)} has taken control of {NativeNewsLanguage.Name(asset,false)}.";
        }
        var civil=item.Value("type")=="civilwar";
        if(russian)
        {
            values["war"]=civil?"гражданская война":"война";values["warCap"]=civil?"Гражданская война":"Война";values["warGen"]=civil?"гражданской войны":"войны";
            values["warDat"]=civil?"гражданской войне":"войне";
        }
        else{values["war"]=civil?"civil war":"war";values["warCap"]=civil?"Civil war":"War";}
        // Settlement captures (ONF-20): the settlement (its pack name, else a generic word) and the owner it was taken from.
        if(item.Kind==WorldEventKinds.SettlementCaptured)
        {
            Set("loser",NativeNewsLanguage.Name(item.Value("loser"),russian));
            var settlement=Market(item.System,item.Number("market"),names);
            values["settlement"]=settlement is null?(russian?"поселение":"a settlement"):NativeNewsLanguage.Name(settlement,russian);
        }
        if(WorldEventKinds.Director(item.Kind))Set("what",NativeDirectorNews.WhatText(item.Value("kd"),russian));
        if(item.Value("story")=="story.registry"&&NativeRegistryNews.Render(item,russian,values) is {} report)
        {
            Set("headline",report.Title);
            Set("dispatch",report.Text);
        }
        if(item.Value("story")=="story.chapter"&&DirectorDispatch.Write(item,russian,values) is {} dispatch)
        {
            Set("headline",dispatch.Title);
            Set("dispatch",dispatch.Text);
        }
        if(item.Kind==WorldEventKinds.ThargoidReport)Set("report",NativeWorldNews.ReportText(item,russian,address=>SystemName(item,address,names,russian)));
        // Controller change: the new and the previous controlling faction.
        if(item.Kind==WorldEventKinds.ControllerChanged)
        {
            Set("controller",NativeNewsLanguage.Name(item.Value("to"),russian));
            var previous=item.Value("from");
            values["previousSentence"]=previous.Length==0?"":russian?$" Прежде систему контролировала фракция {previous}.":$" It replaces {NativeNewsLanguage.Name(previous,false)}.";
        }
        // Goals.
        if(item.Kind.StartsWith("cg.",StringComparison.Ordinal))
        {
            var station=item.Value("marketName").Length>0?item.Value("marketName"):Market(item.System,item.Number("market"),names);
            if(!russian&&station is not null&&NativeNewsLanguage.Cyrillic(station)&&Market(item.System,item.Number("market"),names) is {Length:>0} reference&&!NativeNewsLanguage.Cyrillic(reference))station=reference;
            if(station is not null)Set("station",NativeNewsLanguage.Name(station,russian));
            if(!values.ContainsKey("station"))values["station"]=russian?"«без названия»":"the hosting station";
            var expiry=(long)item.Number("expiry");
            values["expiry"]=russian?RussianDate(expiry):NativeNewsServices.GameDate(expiry);
            if(item.Value("action").Length>0&&DirectorActionNews.Render(item,russian,values) is {} order)
            {
                Set("headline",order.Title);
                Set("dispatch",order.Text);
            }
            values["subtitle"]=NativeNewsLanguage.Prose(russian?item.Value("subtitle"):English(item,"subtitle"),russian,NativeNewsLanguage.MissingText);
            var success=russian?item.Value("success"):English(item,"success");
            values["success"]=success.Length>0&&(russian||!NativeNewsLanguage.Cyrillic(success))?success:russian
                ?$"Общая цель на станции {values["station"]} в системе {values.GetValueOrDefault("system","")} завершена."
                :$"The community goal at {values["station"]} in {values.GetValueOrDefault("system","")} has concluded."+(success.Length>0?" "+NativeNewsLanguage.MissingText:"");
        }
        // Carriers: "Name (CALLSIGN)" or the callsign alone (vanity names are what the game shows publicly; never a commander name).
        if(item.Kind.StartsWith("carrier.",StringComparison.Ordinal))
        {
            var callsign=item.Value("callsign");var name=NativeNewsLanguage.Name(item.Value("name"),russian);
            Set("carrier",name.Length>0&&callsign.Length>0?$"{name} ({callsign})":name.Length>0?name:callsign);
            if(!values.ContainsKey("carrier"))values["carrier"]=russian?"без названия":"of unknown registry";
        }
        if(item.Kind==WorldEventKinds.CarrierCountdown)
        {
            Set("minutes",item.Value("minutes"));
            // Clock times without ':' (Local News localisation syntax; LocalText would print "14 -05"): "14h05" / "14 ч 05 мин", always UTC.
            string Clock(ulong unix)=>DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(unix,253402300799UL)).UtcDateTime
                .ToString(russian?"HH' ч 'mm' мин'":"HH'h'mm",CultureInfo.InvariantCulture);
            Set("arrival",Clock(item.Number("expiry")));
            Set("asof",Clock(item.Number("observed")));
            var place=item.Value("where");
            Set("where",!russian?(place.StartsWith("near ",StringComparison.Ordinal)?"near "+NativeNewsLanguage.Name(place[5..],false):place.Length>0?NativeNewsLanguage.Prose(place,false,"in the system"):"in the system"):place switch
            {
                "next to you"=>"рядом с вами",
                NativeCarrierManagement.NextToColonyShip=>"рядом с кораблём колонизации",
                NativeCarrierManagement.NextToColonyDepot=>"рядом со строительной площадкой колонии",
                NativeCarrierManagement.NextToColonyPort=>"рядом с портом колонии",
                "at its parking ring by the nav beacon"=>"на стоянке у навигационного маяка",
                _ when place.StartsWith("near ",StringComparison.Ordinal)=>"рядом с "+place[5..],
                _ when place.StartsWith("moved out",StringComparison.Ordinal)=>"в безопасной точке прибытия",
                _=>"в указанной точке системы",
            });
        }
        // Faction-war stories (docs/faction-wars/SPEC-2026-11-20.md 6.11): the beat comes pre-written in the event (facts and faction names filled by the
        // model); only the system and the contested holding are resolved here. Published only by a faction-war policy (EDO_FACTION_WARS on).
        if(item.Kind==WorldEventKinds.FactionWarStory)
        {
            values["asset"]=Market(item.System,item.Number("asset"),names) is {} held?NativeNewsLanguage.Name(held,russian):"the contested holdings";
            values["title"]=Fill(item.Value("title"),values);values["text"]=Fill(item.Value("text"),values);
        }
        // News hooks (EDO_NEWS_HOOKS): influence points and share, the state word, the voice of the faction's government.
        NativeNewsHooks.Values(item,russian,values);
        return values;    }
    internal static string Fill(string template,IReadOnlyDictionary<string,string> values)
    {
        var output=new StringBuilder(template.Length+64);
        for(var i=0;i<template.Length;i++)
        {
            if(template[i]=='{'&&template.IndexOf('}',i) is var end&&end>i)
            {
                output.Append(values.GetValueOrDefault(template[(i+1)..end],""));i=end;continue;
            }
            output.Append(template[i]);
        }
        // An empty optional part (a goal without a subtitle) leaves no blank paragraph or stray spaces.
        var paragraphs=output.ToString().Split('\n').Select(line=>line.Trim()).ToList();
        var text=string.Join("\n",paragraphs);
        while(text.Contains("\n\n\n",StringComparison.Ordinal))text=text.Replace("\n\n\n","\n\n",StringComparison.Ordinal);
        while(text.Contains("  ",StringComparison.Ordinal))text=text.Replace("  "," ",StringComparison.Ordinal);
        return text.Replace(". .",".",StringComparison.Ordinal).Trim('\n',' ');
    }
    private static readonly string[] RussianMonths=["января","февраля","марта","апреля","мая","июня","июля","августа","сентября","октября","ноября","декабря"];
    /// <summary>"9 ноября 3312" (the game year, Russian month in the genitive).</summary>
    internal static string RussianDate(long unix)
    {
        var day=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;
        return $"{day.Day} {RussianMonths[day.Month-1]} {day.Year+1286}";
    }

    // ------------------------------------------------------------------ templates (title, text pairs)

    /// <summary>Faction-war news (owner FW-D38..FW-D40; English in-game text, the Russian list repeats it until a translation exists). Inert: no
    /// publisher exists while no faction-war policy is attached (EDO_FACTION_WARS off).</summary>
    private static IEnumerable<KeyValuePair<string,Template>> FactionWarTemplates()
    {
        yield return new(WorldEventKinds.FactionWarStory,T(6,War,true,true,["{title}","{text}"],["{title}","{text}"]));
        string[] started=["{faction} Eyes {system}","Agents of {faction} have been seen in {system}. Locals expect the faction to seek a foothold there.",
            "Outsiders Gather Near {system}","{faction} is recruiting pilots for covert work in {system}."];
        yield return new(WorldEventKinds.FactionWarFootholdStarted,T(5,War,true,false,started,started));
        string[] arrived=["{faction} Arrives in {system}","{faction} has established a presence in {system}.",
            "New Faction in {system}","After weeks of covert work, {faction} has opened offices in {system}."];
        yield return new(WorldEventKinds.FactionWarFootholdArrived,T(6,War,true,true,arrived,arrived));
        string[] ruin=["{system} in Ruin","Under the rule of {faction}, trade in {system} has collapsed and lawlessness is spreading.",
            "Economic Collapse in {system}","Markets in {system} are failing. Residents blame {faction}."];
        yield return new(WorldEventKinds.FactionWarRuin,T(6,War,true,true,ruin,ruin));
        string[] liberation=["{system} Rebuilds Under {faction}","After the fall of {loser}, {faction} has begun to rebuild {system}.",
            "Recovery in {system}","Trade is returning to {system} under {faction}."];
        yield return new(WorldEventKinds.FactionWarLiberation,T(7,Sunrise,true,true,liberation,liberation));
    }
    private static Template T(int priority,string image,bool local,bool galnet,string[] en,string[] ru,bool sticky=false,int window=0)=>new(priority,image,local,galnet,sticky,window,en,ru);
    private static Template Order(int priority,string image,bool sticky)=>T(priority,image,true,true,["{headline}","{dispatch}"],["{headline}","{dispatch}"],sticky);
    private const string War="NewsImageWar",Station="NewsImageStation",Sunrise="NewsImageCoriolisGasGiantSunrise",Expand="NewsImage_fleetcarriers1",
        Carrier="NewsImage_fleetcarriers3",Ship="NewsImageAnacondaMKII",GoalEnd="CommunityNewsFeed_9",Report="CommunityNewsFeed_23";
    /// <summary>Suffix of the colony templates used when no pack and no claim knows the system's name.</summary>
    private const string Unnamed=".unnamed";
    /// <summary>Story kinds (template keys) that exist; an event kind outside this set is logged but never shown.</summary>
    internal static IEnumerable<string> Kinds=>Templates.Keys;
    private static readonly IReadOnlyDictionary<string,Template> Templates=new Dictionary<string,Template>(CoreTemplates().Concat(DirectorTemplates()).Concat(WorldTemplates()).Concat(FactionWarTemplates()).Concat(HookTemplates()),StringComparer.Ordinal);
    /// <summary>The news hooks (EDO_NEWS_HOOKS, NativeNewsHooks): inert without their events.</summary>
    private static IEnumerable<KeyValuePair<string,Template>> HookTemplates()=>NativeNewsHooks.Templates.Select(pair=>
        new KeyValuePair<string,Template>(pair.Key,T(pair.Value.Priority,pair.Value.Image,pair.Value.Local,pair.Value.Galnet,pair.Value.En,pair.Value.Ru)));
    private static IEnumerable<KeyValuePair<string,Template>> DirectorTemplates()=>NativeDirectorNews.Templates.Select(pair=>
        new KeyValuePair<string,Template>(pair.Key,T(4,Station,true,pair.Value.Galnet,pair.Value.En,pair.Value.Ru)))
        .Append(new("story.registry",T(2,Station,true,true,["{headline}","{dispatch}"],["{headline}","{dispatch}"])));
    /// <summary>The Thargoid war and colonisation milestones (NativeWorldNews, EDO_NEWS_WORLD): a phase story is Local News of its system, the report GalNet only, colony stories both.</summary>
    private static IEnumerable<KeyValuePair<string,Template>> WorldTemplates()=>new Dictionary<string,Template>(StringComparer.Ordinal)
    {
        [WorldEventKinds.ThargoidAlert]=T(6,War,true,false,
        [
            "Thargoid Alert in {system}","Defence forces in {system} have raised the alert after detecting Thargoid activity. Pilots are asked to stand ready.",
            "Alert over {system}","Scouts report Thargoid vessels approaching the {system} system. Civilian traffic is urged to take care and the alert remains in force.",
            "{system} on Alert","Stations in {system} are laying in supplies under a Thargoid alert. An attack is expected.",
        ],
        [
            "Тревога в системе {system}","Силы обороны системы {system} объявили тревогу, обнаружив активность таргоидов. Пилотов просят быть наготове.",
            "Система {system} поднята по тревоге","Разведчики сообщают о кораблях таргоидов на подходе к системе {system}. Тревога остаётся в силе, гражданским судам советуют быть осторожнее.",
            "Система {system} ждёт нападения","Станции системы {system} делают запасы, объявлена тревога. Ожидается нападение таргоидов.",
        ]),
        [WorldEventKinds.ThargoidInvasion]=T(8,War,true,false,
        [
            "Thargoid Invasion of {system}","Thargoid vessels are attacking the {system} system. Stations are calling on independent pilots to help with defence and evacuation.",
            "{system} Under Attack","Thargoid forces have invaded {system}. Defenders are taking losses and civilians are being evacuated.",
            "Battle for {system}","Heavy fighting against the Thargoids continues in {system}. Pilots are advised to follow station notices.",
        ],
        [
            "Вторжение таргоидов в систему {system}","Корабли таргоидов атакуют систему {system}. Станции просят независимых пилотов помочь с обороной и эвакуацией.",
            "Система {system} под ударом","Силы таргоидов вторглись в систему {system}. Защитники несут потери, идёт эвакуация гражданских.",
            "Бои за систему {system}","В системе {system} продолжаются тяжёлые бои с таргоидами. Пилотам советуют следить за сообщениями станций.",
        ]),
        [WorldEventKinds.ThargoidControlled]=T(8,War,true,false,
        [
            "{system} in Thargoid Hands","The {system} system remains under Thargoid control. Civilian traffic is warned to stay away.",
            "Thargoids Hold {system}","Thargoid forces still hold the {system} system. Military analysts see no sign of a withdrawal.",
            "{system} Lost to the Thargoids","Contact with the stations of {system} has been lost. Authorities now consider the system occupied by Thargoids.",
        ],
        [
            "Система {system} захвачена таргоидами","Система {system} остаётся под контролем таргоидов. Гражданским судам советуют держаться подальше.",
            "Таргоиды удерживают систему {system}","Таргоиды по-прежнему удерживают систему {system}. Военные аналитики не видят признаков отступления.",
            "Система {system} потеряна","Связь со станциями системы {system} потеряна. Власти считают систему занятой таргоидами.",
        ]),
        [WorldEventKinds.ThargoidRecovery]=T(5,Sunrise,true,false,
        [
            "{system} Begins to Recover","The Thargoids have withdrawn from {system}. Repair crews have started work at its stations.",
            "Rebuilding in {system}","Stations in {system} are being repaired after the Thargoid attack. Haulers with supplies are welcome.",
            "Thargoids Gone from {system}","With the Thargoids gone, life in {system} is slowly returning to normal.",
        ],
        [
            "Система {system} восстанавливается","Таргоиды отступили из системы {system}. На её станциях начались ремонтные работы.",
            "Восстановление в системе {system}","Станции системы {system} восстанавливаются после нападения таргоидов. Перевозчикам с грузами здесь рады.",
            "Таргоиды ушли из системы {system}","После ухода таргоидов жизнь в системе {system} постепенно налаживается.",
        ]),
        [WorldEventKinds.ThargoidSighting]=T(5,War,true,true,
        [
            "Thargoid Sightings near {system}","Pilots report unidentified vessels near the {system} system. Analysts believe they are Thargoid scouts.",
            "Strange Signals in {system}","Traffic control in {system} has logged strange signal sources and short sensor blackouts. Thargoid activity has not been ruled out.",
            "{system} Watches the Skies","Several crews have reported Thargoid scouts passing through {system}. Local authorities ask pilots to report any contact.",
        ],
        [
            "Таргоиды замечены у системы {system}","Пилоты сообщают о неопознанных кораблях возле системы {system}. Аналитики считают, что это разведчики таргоидов.",
            "Странные сигналы в системе {system}","Диспетчеры системы {system} фиксируют странные источники сигналов и короткие сбои сенсоров. Активность таргоидов не исключена.",
            "Система {system} настороже","Несколько экипажей видели разведчиков таргоидов в системе {system}. Власти просят пилотов сообщать о любом контакте.",
        ]),
        [WorldEventKinds.ThargoidIncursion]=T(6,War,true,true,
        [
            "Ships Attacked near {system}","Thargoid vessels have attacked ships near {system}. Non-human signal sources are reported across the area, and pilots able to fight are asked to respond.",
            "Thargoid Raids around {system}","Thargoid raids are under way around {system}. If they are not driven back, an attack on the system itself is expected.",
            "{system} Calls for Defenders","Authorities in {system} ask combat pilots to hunt the Thargoids now appearing at non-human signal sources nearby.",
        ],
        [
            "Нападения на корабли у системы {system}","Корабли таргоидов атакуют суда возле системы {system}. В округе фиксируют нечеловеческие сигналы, пилотов, способных сражаться, просят откликнуться.",
            "Набеги таргоидов у системы {system}","Вокруг системы {system} идут набеги таргоидов. Если их не отбить, ожидается нападение на саму систему.",
            "Система {system} зовёт защитников","Власти системы {system} просят боевых пилотов охотиться на таргоидов, которые появляются у нечеловеческих сигналов поблизости.",
        ]),
        [WorldEventKinds.ThargoidRepelled]=T(6,Sunrise,true,true,
        [
            "Thargoids Driven Back from {system}","Independent pilots have driven the Thargoids back from {system}. The threat to the system has passed for now.",
            "{system} Holds","Thanks to local defenders and independent pilots, {system} has repelled the Thargoid advance.",
            "Victory at {system}","The Thargoid raids around {system} have been broken. Authorities thank every pilot who took part.",
        ],
        [
            "Таргоиды отброшены от системы {system}","Независимые пилоты отбросили таргоидов от системы {system}. Угроза системе пока миновала.",
            "Система {system} выстояла","Благодаря местным защитникам и независимым пилотам система {system} отразила наступление таргоидов.",
            "Победа у системы {system}","Набеги таргоидов у системы {system} отбиты. Власти благодарят всех пилотов, принявших участие.",
        ]),
        [WorldEventKinds.ThargoidFrontAlert]=T(7,War,false,true,
        [
            "Alert Declared in {system}","Thargoid forces are gathering at {system} and the system has been placed on alert. Combat zones are reported in the system.",
            "{system} on Alert","After days of attacks on shipping, the {system} system is on Thargoid alert. Pilots can join the anti-xeno combat zones there.",
        ],
        [
            "Тревога объявлена в системе {system}","У системы {system} собираются силы таргоидов, объявлена тревога. В системе отмечены зоны боевых действий.",
            "Система {system} поднята по тревоге","После нескольких дней нападений на суда в системе {system} объявлена тревога. Пилоты могут вступить в бой в зонах боевых действий против таргоидов.",
        ]),
        [WorldEventKinds.ThargoidFrontInvasion]=T(8,War,false,true,
        [
            "Invasion of {system}","The Thargoids have invaded {system}. Its stations are under attack and need evacuation and supplies.",
            "{system} Under Thargoid Attack","Defenders could not stop the Thargoid advance, and {system} is now under attack. Every pilot is needed.",
        ],
        [
            "Вторжение в систему {system}","Таргоиды вторглись в систему {system}. Станции под ударом, нужны эвакуация и снабжение.",
            "Система {system} атакована таргоидами","Защитникам не удалось остановить таргоидов, система {system} атакована. Нужен каждый пилот.",
        ]),
        [WorldEventKinds.ThargoidFrontControlled]=T(8,War,false,true,
        [
            "{system} Falls to the Thargoids","The Thargoids have taken control of {system}. Its burning stations still hold out, and a counter-attack could win the system back.",
            "Thargoids Take {system}","Resistance in {system} has collapsed. Authorities hope independent pilots can still reclaim the system.",
        ],
        [
            "Система {system} пала","Таргоиды захватили систему {system}. Горящие станции ещё держатся, и контратака может вернуть систему.",
            "Таргоиды захватили систему {system}","Сопротивление в системе {system} сломлено. Власти надеются, что независимые пилоты ещё смогут отбить систему.",
        ]),
        [WorldEventKinds.ThargoidFrontRecovery]=T(6,Sunrise,false,true,
        [
            "{system} Begins to Rebuild","The Thargoids are gone from {system}. Repair crews are at work and supplies are welcome.",
            "Recovery in {system}","With the Thargoids gone, the stations of {system} have started repairs.",
        ],
        [
            "Система {system} начинает восстановление","Таргоиды ушли из системы {system}. Ремонтные бригады за работой, поставки приветствуются.",
            "Восстановление в системе {system}","После ухода таргоидов станции системы {system} начали ремонт.",
        ]),
        [WorldEventKinds.ThargoidReport]=T(7,War,false,true,
        [
            "Thargoid War Report","The war against the Thargoids continues this week. {report}",
            "Situation on the Thargoid Front","Military analysts have published their weekly picture of the Thargoid front. {report}",
            "Thargoid Front This Week","Pilots are asked to check station notices before entering a combat zone. {report}",
        ],
        [
            "Сводка с фронта таргоидов","Война с таргоидами продолжается. {report}",
            "Положение на фронте таргоидов","Военные аналитики опубликовали недельную сводку о войне с таргоидами. {report}",
            "Фронт таргоидов на этой неделе","Пилотов просят следить за сообщениями станций перед входом в зону боевых действий. {report}",
        ]),
        [WorldEventKinds.ColonyClaimed]=T(5,Expand,true,true,
        [
            "Claim Filed on {system}","An independent pilot has filed a colonisation claim on the {system} system. Construction can begin once the beacon is deployed.",
            "New Colony Planned in {system}","The colonisation registry has accepted a claim on the {system} system. The first construction hub will follow once the beacon is in place.",
            "Uninhabited {system} Claimed","An independent pilot has staked a claim on the uninhabited {system} system. Building can start as soon as the beacon is up.",
        ],
        [
            "Заявка на систему {system}","Независимый пилот подал заявку на колонизацию системы {system}. Строительство начнётся после установки маяка.",
            "В системе {system} готовится колония","Реестр колонизации принял заявку на систему {system}. Первая строительная площадка появится, когда будет установлен маяк.",
            "Заявка на необитаемую систему {system}","Независимый пилот заявил права на необитаемую систему {system}. Стройка начнётся, как только заработает маяк.",
        ]),
        [WorldEventKinds.ColonyClaimed+Unnamed]=T(5,Expand,true,true,
        ["Colonisation Claim Filed","An independent pilot has filed a claim on an uninhabited system. Construction can begin once the beacon is deployed."],
        ["Подана заявка на колонизацию","Независимый пилот подал заявку на колонизацию необитаемой системы. Строительство начнётся после установки маяка."]),
        [WorldEventKinds.ColonyDeployed]=T(6,Expand,true,true,
        [
            "Colonisation Begins in {system}","A colonisation beacon has gone live in the {system} system and the first construction hub is open for deliveries.",
            "Construction Hub Opens in {system}","Haulers are being called to {system}, where a new construction hub is waiting for building materials.",
            "Beacon Lit in {system}","Traffic control in {system} reports a new colonisation beacon. Materials for the first construction hub can now be delivered.",
        ],
        [
            "В системе {system} началась колонизация","В системе {system} заработал колонизационный маяк, и первая строительная площадка принимает грузы.",
            "Стройка в системе {system}","Перевозчиков зовут в систему {system}, где новая строительная площадка ждёт стройматериалы.",
            "Маяк в системе {system}","Диспетчеры системы {system} сообщают о новом колонизационном маяке. Материалы для первой площадки уже можно доставлять.",
        ]),
        [WorldEventKinds.ColonyDeployed+Unnamed]=T(6,Expand,true,true,
        ["Beacon Lit in a New Colony","A colonisation beacon has gone live and the first construction hub is open for deliveries."],
        ["Маяк новой колонии","Заработал колонизационный маяк, и первая строительная площадка принимает грузы."]),
        [WorldEventKinds.ColonyComplete]=T(8,Sunrise,true,true,
        [
            "Construction Finished in {system}","The last shipment has reached the construction hub in the {system} system. The first building project is complete.",
            "Materials Delivered to {system}","Work crews in {system} have accepted the final delivery and closed the first stage of construction.",
            "Hub Finished in {system}","Builders report that the first construction hub in {system} has received everything it needed.",
        ],
        [
            "Стройка в системе {system} завершена","Последняя партия грузов доставлена на строительную площадку в системе {system}. Первый строительный этап завершён.",
            "Материалы для системы {system} доставлены","Бригады в системе {system} приняли последнюю партию материалов и закрыли первый этап строительства.",
            "Площадка в системе {system} достроена","Строители сообщают, что первая площадка в системе {system} получила всё необходимое.",
        ],window:PersistentWindowDays),
        [WorldEventKinds.ColonyComplete+Unnamed]=T(8,Sunrise,true,true,
        ["A Colony Hub Is Finished","Builders report that the first construction hub of a new colony has received everything it needed."],
        ["Площадка новой колонии достроена","Строители сообщают, что первая площадка новой колонии получила всё необходимое."],window:PersistentWindowDays),
        [WorldEventKinds.ColonyEstablished]=T(9,Sunrise,true,true,
        [
            "{station} Opens in {system}","The station {station} has opened in the {system} system, the first permanent port of a new colony.",
            "New Port in {system}","The colony in {system} has its first permanent port. The station {station} is now open to pilots.",
            "{station} Opens for Business","The station {station} in {system} is now the first permanent port of a new colony.",
        ],
        [
            "Станция {station} открыта в системе {system}","В системе {system} открылась станция {station} - первый постоянный порт новой колонии.",
            "Новый порт в системе {system}","У колонии в системе {system} появился первый постоянный порт. Станция {station} открыта для пилотов.",
            "Станция {station} приняла первых пилотов","Станция {station} в системе {system} стала первым постоянным портом новой колонии.",
        ],window:PersistentWindowDays),
        [WorldEventKinds.ColonyEstablished+Unnamed]=T(9,Sunrise,true,true,
        ["A New Colony Opens for Business","The station {station} has opened as the first permanent port of a new colony."],
        ["Новая колония открыта для пилотов","Станция {station} стала первым постоянным портом новой колонии."],window:PersistentWindowDays),
    };
    private static IReadOnlyDictionary<string,Template> CoreTemplates()=>new Dictionary<string,Template>(StringComparer.Ordinal)
    {
        // The bank's weekly roll (NativeBank, TerminalConcept CONCEPT.md 9.7.4): Local News of the bank's system only.
        ["bank.freeze"]=T(6,Station,true,false,
        [
            "{bank} Freezes Deposits","{bank} at {station} has frozen all deposits until its next weekly review. Customers queued at the branch in {system} today.",
            "Run on {bank}","Depositors of {bank} found their accounts frozen this morning. The bank in {system} says withdrawals resume after the weekly review.",
        ],
        [
            "{bank} заморозил вклады","Банк {bank} на станции {station} заморозил все вклады до следующей недельной проверки. У отделения в системе {system} выстроились очереди.",
            "Паника вокруг {bank}","Вкладчики банка {bank} утром обнаружили, что их счета заморожены. Банк в системе {system} обещает возобновить выдачу после недельной проверки.",
        ]),
        ["bank.haircut"]=T(6,Station,true,false,
        [
            "{bank} Writes Down Deposits","{bank} at {station} has cut deposits above the insured million credits by {percent} percent. Analysts in {system} expect more trouble.",
        ],
        [
            "{bank} списал часть вкладов","Банк {bank} на станции {station} списал {percent}% вкладов сверх застрахованного миллиона кредитов. Аналитики в системе {system} ждут новых проблем.",
        ]),
        ["bank.closure"]=T(7,Station,true,false,
        [
            "{bank} Collapses","{bank} at {station} has closed its doors. Insured deposits are being paid out; creditors in {system} expect to recover {percent} percent of the rest.",
        ],
        [
            "Банк {bank} закрылся","Банк {bank} на станции {station} прекратил работу. Застрахованные вклады выплачены; кредиторы в системе {system} рассчитывают вернуть {percent}% остального.",
        ]),
        ["war.pending"]=T(5,War,true,true,
        [
            "Tensions Mount in {system}","Relations between {a} and {b} have collapsed in the {system} system. Both sides are mobilising, and observers expect open {war} within days.",
            "{a} and {b} on the Brink","Diplomatic channels between {a} and {b} have gone quiet. Security analysts in {system} warn that a {war} is now all but certain.",
            "Storm Clouds over {system}","Military traffic is building up around {system} as {a} and {b} prepare for a {war}. Traders are advised to plan alternative routes.",
        ],
        [
            "Напряжённость в системе {system}","Отношения между фракциями {a} и {b} в системе {system} окончательно испорчены. Обе стороны мобилизуют силы, и наблюдатели ждут начала {warGen} в ближайшие дни.",
            "{a} и {b} на грани конфликта","Дипломатические каналы между фракциями {a} и {b} замолчали. Аналитики в системе {system} предупреждают, что {war} практически неизбежна.",
            "Над системой {system} сгущаются тучи","Вокруг системы {system} растёт военный трафик - фракции {a} и {b} готовятся к {warDat}. Торговцам советуют прокладывать обходные маршруты.",
        ]),
        ["war.active"]=T(7,War,true,true,
        [
            "Conflict Erupts in {system}","Fighting has broken out in the {system} system as {a} and {b} enter a {war}. Authorities have advised civilian traffic to exercise caution near the conflict zones.",
            "War Comes to {system}","Open hostilities between {a} and {b} were confirmed today in {system}. Both factions are offering bonds to independent pilots willing to join the fight.",
            "{system} Becomes a Battleground","Conflict zones have been reported across the {system} system as the {war} between {a} and {b} begins in earnest. Local stations remain open but on high alert.",
        ],
        [
            "Конфликт в системе {system}","В системе {system} начались боевые действия - между фракциями {a} и {b} идёт {war}. Гражданским судам рекомендовано держаться подальше от зон конфликта.",
            "Война пришла в систему {system}","Сегодня в системе {system} подтверждено начало открытых столкновений между фракциями {a} и {b}. Обе стороны выплачивают военные облигации независимым пилотам.",
            "Система {system} стала полем боя","По всей системе {system} отмечены зоны конфликта - {war} между фракциями {a} и {b} в самом разгаре. Местные станции открыты, но переведены в режим повышенной готовности.",
        ]),
        ["war.won"]=T(8,Sunrise,true,true,
        [
            "{winner} Prevails in {system}","The {war} in the {system} system has ended. {winner} emerged victorious over {loser}.{assetSentence}",
            "Victory for {winner}","After decisive fighting, {winner} has defeated {loser} in {system}.{assetSentence} Reconstruction crews are already on their way.",
            "Guns Fall Silent in {system}","A ceasefire has been signed in {system}. The {war} ended in favour of {winner}, while {loser} has withdrawn its forces.{assetSentence}",
        ],
        [
            "Победа фракции {winner} в системе {system}","{warCap} в системе {system} завершилась. Фракция {winner} одержала победу над фракцией {loser}.{assetSentence}",
            "Победа за фракцией {winner}","После решающих боёв фракция {winner} разгромила фракцию {loser} в системе {system}.{assetSentence} Ремонтные бригады уже в пути.",
            "В системе {system} умолкли орудия","В системе {system} подписано перемирие. {warCap} завершилась в пользу фракции {winner}, а фракция {loser} отвела свои силы.{assetSentence}",
        ]),
        ["war.drawn"]=T(6,Sunrise,true,true,
        [
            "Stalemate in {system}","The {war} between {a} and {b} in the {system} system has ended without a clear victor. Both factions keep their holdings.",
            "No Winner in {system}","Exhausted by the fighting, {a} and {b} have agreed to a ceasefire in {system}. Neither side gained ground.",
            "{system} Conflict Ends in a Draw","Mediators announced today that the {war} in {system} is over. Analysts describe the outcome as a draw between {a} and {b}.",
        ],
        [
            "Ничья в системе {system}","{warCap} между фракциями {a} и {b} в системе {system} закончилась без явного победителя. Обе стороны сохранили свои владения.",
            "В системе {system} нет победителя","Измотанные боями фракции {a} и {b} согласились на перемирие в системе {system}. Ни одна из сторон не добилась преимущества.",
            "Конфликт в системе {system} завершился вничью","Посредники сегодня объявили об окончании конфликта в системе {system}. Аналитики называют итог ничьей между фракциями {a} и {b}.",
        ]),
        ["election.pending"]=T(4,Station,true,true,
        [
            "Election Called in {system}","{a} and {b} have formally called an election in the {system} system. Campaigning is expected to begin shortly.",
            "{system} Prepares to Vote","Citizens of {system} will soon choose between {a} and {b}. Both campaigns are recruiting pilots to spread their message.",
            "Political Contest Looms in {system}","A leadership contest between {a} and {b} has been announced in {system}. Commentators predict a close race.",
        ],
        [
            "Выборы назначены в системе {system}","Фракции {a} и {b} официально назначили выборы в системе {system}. Предвыборная кампания скоро начнётся.",
            "Система {system} готовится к голосованию","Жителям системы {system} вскоре предстоит выбрать между фракциями {a} и {b}. Обе кампании набирают пилотов для агитации.",
            "Политическая борьба в системе {system}","В системе {system} объявлено соперничество за власть между фракциями {a} и {b}. Комментаторы ожидают напряжённой борьбы.",
        ]),
        ["election.active"]=T(5,Station,true,true,
        [
            "Election Campaign Under Way in {system}","Voters in the {system} system are choosing between {a} and {b}. Independent pilots are reported to be running missions for both campaigns.",
            "Polls Open in {system}","Voting has begun in {system}. {a} and {b} are making their final appeals to the population.",
            "{system} Goes to the Polls","The election between {a} and {b} is now in full swing in {system}. Turnout is reported to be high.",
        ],
        [
            "Предвыборная кампания в системе {system}","Жители системы {system} выбирают между фракциями {a} и {b}. Независимые пилоты выполняют задания для обеих кампаний.",
            "В системе {system} открылись избирательные участки","В системе {system} началось голосование. Фракции {a} и {b} обращаются к избирателям с последними призывами.",
            "Система {system} голосует","Выборы между фракциями {a} и {b} в системе {system} в самом разгаре. Сообщается о высокой явке.",
        ]),
        ["election.won"]=T(7,Sunrise,true,true,
        [
            "{winner} Wins the Election in {system}","The votes have been counted in {system}. {winner} has defeated {loser}.{assetSentence}",
            "Landslide for {winner}","{winner} has secured a clear mandate in the {system} election, leaving {loser} to regroup.{assetSentence}",
            "New Mandate in {system}","Election officials in {system} have declared {winner} the winner over {loser}.{assetSentence} The transition is expected to be peaceful.",
        ],
        [
            "Фракция {winner} победила на выборах в системе {system}","В системе {system} подсчитаны голоса. Фракция {winner} одержала победу над фракцией {loser}.{assetSentence}",
            "Убедительная победа фракции {winner}","Фракция {winner} получила уверенный мандат на выборах в системе {system}, а фракции {loser} придётся перегруппироваться.{assetSentence}",
            "Новый мандат в системе {system}","Избирательная комиссия системы {system} объявила фракцию {winner} победителем над фракцией {loser}.{assetSentence} Передача власти пройдёт мирно.",
        ]),
        ["election.drawn"]=T(5,Station,true,true,
        [
            "Hung Result in {system}","The election between {a} and {b} in {system} has ended in a tie. Both factions keep their positions.",
            "No Clear Winner in {system}","Neither {a} nor {b} secured a majority in the {system} election.",
            "{system} Election Inconclusive","Officials in {system} have declared the election between {a} and {b} inconclusive. A new contest may follow.",
        ],
        [
            "Выборы в системе {system} без победителя","Выборы между фракциями {a} и {b} в системе {system} завершились вничью. Обе фракции сохранили свои позиции.",
            "Нет явного победителя в системе {system}","Ни фракция {a}, ни фракция {b} не набрали большинства на выборах в системе {system}.",
            "Неопределённый итог выборов в системе {system}","Власти системы {system} признали итог выборов между фракциями {a} и {b} неопределённым. Возможно новое голосование.",
        ]),
        [WorldEventKinds.ExpansionPending]=T(3,Expand,true,false,
        [
            "{faction} Plans to Expand","Sources close to {faction} say the faction is preparing to extend its influence beyond the {system} system.",
            "Expansion Talks in {system}","{faction} has begun preparations to establish a presence in a neighbouring system.",
            "{faction} Looks Outward","Logistics convoys are gathering in {system} as {faction} readies an expansion effort.",
        ],
        [
            "Фракция {faction} готовит экспансию","Источники, близкие к фракции {faction}, сообщают о подготовке к расширению влияния за пределы системы {system}.",
            "Планы экспансии в системе {system}","Фракция {faction} начала подготовку к закреплению в соседней системе.",
            "Фракция {faction} смотрит за горизонт","В системе {system} собираются конвои снабжения - фракция {faction} готовит экспансию.",
        ]),
        [WorldEventKinds.ExpansionActive]=T(5,Expand,true,true,
        [
            "{faction} Expands Beyond {system}","Analysts report that {faction} is extending its influence beyond the {system} system, seeking a foothold in a neighbouring system.",
            "{faction} on the Move","{faction} has launched an expansion campaign from {system}. Colonial administrators are said to be scouting nearby worlds.",
            "Expansion Under Way from {system}","Ships bearing the colours of {faction} have been seen leaving {system} as the faction pushes into new territory.",
        ],
        [
            "Фракция {faction} расширяется за пределы системы {system}","По данным аналитиков, фракция {faction} распространяет влияние за пределы системы {system} и ищет опору в соседней системе.",
            "Фракция {faction} в движении","Фракция {faction} начала экспансию из системы {system}. Колониальные администраторы уже изучают соседние миры.",
            "Экспансия из системы {system}","Корабли под флагом фракции {faction} покидают систему {system} - фракция продвигается на новые территории.",
        ]),
        [WorldEventKinds.RetreatPending]=T(3,Station,true,false,
        [
            "{faction} Under Pressure in {system}","Dwindling support has left {faction} struggling to hold on in the {system} system.",
            "Doubts over {faction}","Observers in {system} question whether {faction} can maintain its presence much longer.",
            "{faction} Losing Ground","The influence of {faction} in {system} has fallen to a critical level.",
        ],
        [
            "Фракция {faction} под давлением в системе {system}","Из-за падения поддержки фракции {faction} всё труднее удерживаться в системе {system}.",
            "Сомнения в будущем фракции {faction}","Наблюдатели в системе {system} сомневаются, что фракция {faction} сможет долго сохранять присутствие.",
            "Фракция {faction} теряет позиции","Влияние фракции {faction} в системе {system} упало до критического уровня.",
        ]),
        [WorldEventKinds.RetreatActive]=T(4,Station,true,true,
        [
            "{faction} in Retreat from {system}","{faction} has begun withdrawing from the {system} system after a sustained loss of influence.",
            "Withdrawal in {system}","Supporters of {faction} are leaving {system} as the faction's position becomes untenable.",
            "{faction} Pulls Back","{faction} is scaling down its operations in {system}. Pilots who back the faction can still reverse its fortunes.",
        ],
        [
            "Фракция {faction} отступает из системы {system}","После продолжительной потери влияния фракция {faction} начала уходить из системы {system}.",
            "Отступление в системе {system}","Сторонники фракции {faction} покидают систему {system} - положение фракции стало безнадёжным.",
            "Фракция {faction} сворачивает деятельность","Фракция {faction} сокращает операции в системе {system}. Поддерживающие её пилоты ещё могут переломить ситуацию.",
        ]),
        [WorldEventKinds.FactionArrived]=T(5,Expand,true,true,
        [
            "{faction} Arrives in {system}","{faction} has established a presence in the {system} system following a successful expansion.",
            "New Faction in {system}","Residents of {system} have welcomed the arrival of {faction}, which opened offices at local stations.",
            "{system} Gains a Newcomer","{faction} has completed its expansion into {system}. Local factions are watching the newcomer closely.",
        ],
        [
            "Фракция {faction} прибыла в систему {system}","После успешной экспансии фракция {faction} закрепилась в системе {system}.",
            "Новая фракция в системе {system}","Жители системы {system} встретили прибытие фракции {faction}, открывшей представительства на местных станциях.",
            "Новичок в системе {system}","Фракция {faction} завершила экспансию в систему {system}. Местные фракции внимательно следят за новичком.",
        ]),
        [WorldEventKinds.FactionRetreated]=T(5,Station,true,true,
        [
            "{faction} Leaves {system}","{faction} has completed its withdrawal from the {system} system.",
            "End of an Era in {system}","The last offices of {faction} in {system} have closed their doors.",
            "{faction} Gone from {system}","After a long decline, {faction} no longer has any presence in {system}.",
        ],
        [
            "Фракция {faction} покинула систему {system}","Фракция {faction} завершила уход из системы {system}.",
            "Конец эпохи в системе {system}","Последние представительства фракции {faction} в системе {system} закрыты.",
            "Фракции {faction} больше нет в системе {system}","После долгого упадка у фракции {faction} не осталось присутствия в системе {system}.",
        ]),
        // ONF-20 (owner MOD): settlements taken by capture points. Local News only; {loser} is the owner before.
        ["settlement.mercenary"]=T(7,War,true,false,
        [
            "{faction} Takes {settlement}","{faction} took {settlement} in the {system} system with mercenary help. Frontline Solutions contractors were seen leaving the settlement after the fighting.",
            "Mercenaries Turn the Tide at {settlement}","With the help of independent contractors, {faction} has driven {loser} out of {settlement} in {system}.",
            "{settlement} Changes Hands","{settlement} in {system} is now held by {faction}. Local sources credit hired mercenaries for the victory over {loser}.",
        ],
        [
            "Фракция {faction} взяла поселение {settlement}","Фракция {faction} при поддержке наёмников взяла поселение {settlement} в системе {system}. После боя контрактники Frontline Solutions покинули поселение.",
            "Наёмники решили исход боя за {settlement}","С помощью независимых контрактников фракция {faction} выбила фракцию {loser} из поселения {settlement} в системе {system}.",
            "Поселение {settlement} сменило владельца","Поселение {settlement} в системе {system} теперь удерживает фракция {faction}. Местные источники приписывают победу над фракцией {loser} нанятым наёмникам.",
        ]),
        ["settlement.retaken"]=T(7,War,true,false,
        [
            "{faction} Retakes {settlement}","{faction} retook {settlement} in the {system} system. The defenders of {loser} could not hold the settlement despite mercenary support.",
            "{settlement} Lost to {faction}","Forces of {faction} have retaken {settlement} in {system} from {loser}.",
            "Setback for {loser} at {settlement}","{settlement} in {system} has fallen to {faction}. Frontline Solutions reports heavy losses among its contractors.",
        ],
        [
            "Фракция {faction} отбила поселение {settlement}","Фракция {faction} отбила поселение {settlement} в системе {system}. Защитники фракции {loser} не удержали поселение, несмотря на помощь наёмников.",
            "Поселение {settlement} потеряно","Силы фракции {faction} отбили поселение {settlement} в системе {system} у фракции {loser}.",
            "Неудача фракции {loser} у поселения {settlement}","Поселение {settlement} в системе {system} перешло к фракции {faction}. Frontline Solutions сообщает о тяжёлых потерях среди своих контрактников.",
        ]),
        ["settlement.background"]=T(4,War,true,false,
        [
            "{faction} Seizes {settlement}","{faction} has seized {settlement} in the {system} system from {loser} as the fighting goes on.",
            "Ground War in {system}","{settlement} in {system} has changed hands. It is now held by {faction}.",
        ],
        [
            "Фракция {faction} захватила поселение {settlement}","В ходе продолжающихся боёв фракция {faction} захватила поселение {settlement} в системе {system} у фракции {loser}.",
            "Наземная война в системе {system}","Поселение {settlement} в системе {system} сменило владельца. Теперь его удерживает фракция {faction}.",
        ]),
        [WorldEventKinds.ControllerChanged]=T(8,Sunrise,true,true,
        [
            "{controller} Takes Control of {system}","{controller} is now the controlling faction of the {system} system.{previousSentence}",
            "Change of Power in {system}","Authority in {system} has passed to {controller}.{previousSentence}",
            "New Rulers for {system}","{controller} has assumed control of {system}.{previousSentence} Station services continue as normal.",
        ],
        [
            "Фракция {controller} взяла под контроль систему {system}","Фракция {controller} стала контролирующей фракцией системы {system}.{previousSentence}",
            "Смена власти в системе {system}","Власть в системе {system} перешла к фракции {controller}.{previousSentence}",
            "Новые правители системы {system}","Фракция {controller} приняла управление системой {system}.{previousSentence} Станции работают в обычном режиме.",
        ]),
        ["director."+WorldEventKinds.GoalLaunched]=Order(9,Station,true),
        ["director."+WorldEventKinds.GoalProgress]=Order(6,Report,true),
        ["director."+WorldEventKinds.GoalConcluded]=Order(8,GoalEnd,false),
        [WorldEventKinds.GoalLaunched]=T(9,Station,true,true,
        [
            "Community Goal - {goal}","{subtitle}\n\nContributions are accepted at {station} in {system} until {expiry}.",
            "Call for Pilots in {system}","{goal}. {subtitle}\n\nThe initiative is based at {station} and closes on {expiry}.",
            "New Initiative - {goal}","{faction} has launched a community initiative at {station} in {system}. {subtitle}\n\nThe initiative runs until {expiry}.",
        ],
        [
            "Общая цель - {goal}","{subtitle}\n\nВклад принимается на станции {station} в системе {system} до {expiry}.",
            "Призыв к пилотам в системе {system}","{goal}. {subtitle}\n\nИнициатива проводится на станции {station} и завершится {expiry}.",
            "Новая инициатива - {goal}","Фракция {faction} объявила общую инициативу на станции {station} в системе {system}. {subtitle}\n\nИнициатива продлится до {expiry}.",
        ],sticky:true),
        [WorldEventKinds.GoalTier]=T(6,Report,true,true,
        [
            "{goal} Reaches Tier {tier}","The community initiative at {station} in {system} has reached tier {tier} of {tiers}. Contributions remain open until {expiry}.",
            "Progress Report - {goal}","Pilots supporting {goal} have pushed it to tier {tier} of {tiers}.",
            "Milestone for {goal}","Organisers at {station} report that {goal} now stands at tier {tier} of {tiers}.",
        ],
        [
            "{goal} - достигнут уровень {tier}","Общая инициатива на станции {station} в системе {system} достигла уровня {tier} из {tiers}. Вклад принимается до {expiry}.",
            "Ход инициативы - {goal}","Пилоты, поддерживающие инициативу {goal}, вывели её на уровень {tier} из {tiers}.",
            "Новый рубеж инициативы {goal}","Организаторы на станции {station} сообщают, что инициатива {goal} достигла уровня {tier} из {tiers}.",
        ],sticky:true),
        [WorldEventKinds.GoalConcluded]=T(8,GoalEnd,true,true,
        [
            "Community Goal Concluded - {goal}","{success}\n\nParticipants may collect their rewards at {station}.",
            "{goal} Comes to a Close","The initiative at {station} in {system} has ended at tier {tier} of {tiers}. {success}",
            "Results In - {goal}","{success}\n\nThe initiative finished at tier {tier} of {tiers}. Rewards are waiting at {station}.",
        ],
        [
            "Общая цель завершена - {goal}","{success}\n\nУчастники могут получить награды на станции {station}.",
            "Инициатива {goal} подошла к концу","Инициатива на станции {station} в системе {system} завершилась на уровне {tier} из {tiers}. {success}",
            "Итоги - {goal}","{success}\n\nИнициатива завершилась на уровне {tier} из {tiers}. Награды ждут на станции {station}.",
        ]),
        [WorldEventKinds.CarrierCommissioned]=T(4,Carrier,true,true,
        [
            "New Fleet Carrier Commissioned","The fleet carrier {carrier} has entered service in the {system} system.",
            "{carrier} Joins the Fleet","Shipyard crews in {system} have handed over the fleet carrier {carrier} to its new owner.",
            "Carrier Launch in {system}","A new fleet carrier, {carrier}, was commissioned today in {system}.",
        ],
        [
            "Введён в строй новый флотоносец","Флотоносец {carrier} поступил на службу в системе {system}.",
            "{carrier} пополняет флот","Верфь в системе {system} передала флотоносец {carrier} новому владельцу.",
            "Спуск флотоносца в системе {system}","Сегодня в системе {system} введён в строй новый флотоносец {carrier}.",
        ],window:PersistentWindowDays),
        [WorldEventKinds.CarrierJumped]=T(2,Carrier,true,true,
        [
            "Fleet Carrier Arrives in {system}","The fleet carrier {carrier} has arrived in the {system} system from {origin}. Its services are open to visiting pilots.",
            "{carrier} Drops In","Traffic control in {system} reports the arrival of the fleet carrier {carrier}, now holding station in the system.",
            "Carrier Sighted over {system}","The fleet carrier {carrier} completed a hyperspace jump from {origin} and is now stationed in {system}.",
        ],
        [
            "Флотоносец прибыл в систему {system}","Флотоносец {carrier} прибыл в систему {system} из системы {origin}. Его службы открыты для пилотов.",
            "{carrier} выходит из прыжка","Диспетчерская системы {system} сообщает о прибытии флотоносца {carrier}, который занял позицию в системе.",
            "Флотоносец над системой {system}","Флотоносец {carrier} совершил гиперпрыжок из системы {origin} и теперь находится в системе {system}.",
        ],window:PersistentWindowDays),
        ["carrier.departed"]=T(3,Carrier,true,false,
        [
            "Fleet Carrier Departs","The fleet carrier {carrier} has left {origin} for {destination}.",
            "{carrier} Jumps Out","Traffic control in {origin} reports that the fleet carrier {carrier} has jumped to {destination}.",
            "Carrier Leaves {origin}","The fleet carrier {carrier} is no longer stationed in {origin}. Its next port of call is {destination}.",
        ],
        [
            "Флотоносец покинул систему","Флотоносец {carrier} покинул систему {origin} и направился в систему {destination}.",
            "{carrier} уходит в прыжок","Диспетчерская системы {origin} сообщает, что флотоносец {carrier} совершил прыжок в систему {destination}.",
            "Флотоносец покидает систему {origin}","Флотоносец {carrier} больше не находится в системе {origin}. Следующая остановка - система {destination}.",
        ]),
        [WorldEventKinds.CarrierCountdown]=T(20,Carrier,true,false,
        ["Carrier arrival countdown","Fleet carrier {carrier} arrives in {destination} in {minutes} min, {where}. Expected arrival {arrival} UTC, status as of {asof} UTC."],
        ["Отсчёт до прибытия флотоносца","Флотоносец {carrier} прибудет в систему {destination} через {minutes} мин, {where}. Ожидаемое прибытие в {arrival} UTC, статус на {asof} UTC."],sticky:true),
        [WorldEventKinds.CarrierScheduled]=T(6,Carrier,true,false,
        [
            "Fleet Carrier Jump Scheduled","The fleet carrier {carrier} has filed a hyperspace jump from {system} to {destination}. Pilots aboard should prepare for departure.",
            "{carrier} Prepares to Jump","The fleet carrier {carrier} is preparing to leave {system} for {destination}.",
            "Departure Notice - {carrier}","The fleet carrier {carrier} will soon jump to {destination}. Docked pilots are advised to settle their business in {system}.",
        ],
        [
            "Запланирован прыжок флотоносца","Флотоносец {carrier} запланировал гиперпрыжок из системы {system} в систему {destination}. Пилотам на борту следует подготовиться к отправлению.",
            "{carrier} готовится к прыжку","Флотоносец {carrier} готовится покинуть систему {system} и направиться в систему {destination}.",
            "Уведомление об отправлении - {carrier}","Флотоносец {carrier} скоро совершит прыжок в систему {destination}. Пилотам рекомендуется завершить дела в системе {system}.",
        ]),
        [WorldEventKinds.CarrierCancelled]=T(5,Carrier,true,false,
        [
            "Fleet Carrier Jump Cancelled","The planned hyperspace jump of the fleet carrier {carrier} has been cancelled. It remains in {system}.",
            "{carrier} Stays Put","The fleet carrier {carrier} has called off its departure and will remain in {system} for now.",
            "Change of Plans for {carrier}","The fleet carrier {carrier} has cancelled its scheduled jump.",
        ],
        [
            "Прыжок флотоносца отменён","Запланированный гиперпрыжок флотоносца {carrier} отменён. Он остаётся в системе {system}.",
            "{carrier} остаётся на месте","Флотоносец {carrier} отменил отправление и пока остаётся в системе {system}.",
            "Изменение планов - {carrier}","Флотоносец {carrier} отменил запланированный прыжок.",
        ]),
        [WorldEventKinds.NpcCarrierArrived]=T(3,Carrier,true,false,
        [
            "Visiting Carrier in {system}","The fleet carrier {carrier} has arrived in {system} from {origin} and is offering its services to local pilots.",
            "{carrier} Arrives","Traffic control in {system} has cleared the fleet carrier {carrier} to hold station in the system.",
            "Carrier Traffic in {system}","The independent fleet carrier {carrier} is stopping over in {system}.",
        ],
        [
            "Флотоносец в системе {system}","Флотоносец {carrier} прибыл в систему {system} из системы {origin} и предлагает свои услуги местным пилотам.",
            "Прибытие флотоносца {carrier}","Диспетчерская системы {system} разрешила флотоносцу {carrier} встать на позицию в системе.",
            "Флотоносцы в системе {system}","Независимый флотоносец {carrier} делает остановку в системе {system}.",
        ]),
        [WorldEventKinds.NpcCarrierDeparted]=T(2,Carrier,true,false,
        [
            "Visiting Carrier Departs","The fleet carrier {carrier} has left {system} for {destination}.",
            "{carrier} Moves On","The fleet carrier {carrier} has completed its stay in {system} and jumped to {destination}.",
            "Carrier Leaves {system}","The independent fleet carrier {carrier} has departed {system}.",
        ],
        [
            "Флотоносец покинул систему {system}","Флотоносец {carrier} покинул систему {system} и направился в систему {destination}.",
            "{carrier} продолжает путь","Флотоносец {carrier} завершил стоянку в системе {system} и совершил прыжок в систему {destination}.",
            "Флотоносец уходит из системы {system}","Независимый флотоносец {carrier} покинул систему {system}.",
        ]),
        [WorldEventKinds.EngineerUnlocked]=T(6,Ship,true,true,
        [
            "{engineer} Accepts a New Client","Engineer {engineer} has opened the workshop doors to a new independent pilot. Word is the invitation was earned the hard way.",
            "Workshop Access Granted","Sources at the workshop of {engineer} confirm that a new pilot has been granted access to its services.",
            "{engineer} Takes On Work","Engineer {engineer} has agreed to modify ships for another independent pilot.",
        ],
        [
            "Новый клиент у инженера {engineer}","Мастерская инженера {engineer} открыта для нового независимого пилота. Говорят, приглашение было заслужено нелегко.",
            "Доступ к мастерской открыт","Источники в мастерской инженера {engineer} подтверждают, что новый пилот получил доступ к её услугам.",
            "Инженер {engineer} берёт заказы","Мастерская инженера {engineer} берёт в работу корабли ещё одного независимого пилота.",
        ],window:GalnetWindowDays),
        [WorldEventKinds.PowerplaySnapshot]=T(3,Report,false,true,
        [
            "Powerplay Standings Updated","A new assessment of Powerplay territories has been published. Pilots can review the current balance of power on the galaxy map.",
            "Galactic Powers Reassessed","Analysts have released updated figures on the reach of the galactic powers. The galaxy map now reflects the latest standings.",
            "Balance of Power Report","The latest Powerplay report is in. Control, fortification and undermining figures across inhabited space have been refreshed.",
        ],
        [
            "Обновлено положение держав","Опубликована новая оценка территорий Powerplay. Текущий баланс сил можно изучить на карте галактики.",
            "Переоценка галактических держав","Аналитики опубликовали обновлённые данные о влиянии галактических держав. Карта галактики отражает последнее положение дел.",
            "Доклад о балансе сил","Вышел свежий доклад Powerplay. Данные о контроле, укреплении и подрыве по всему обитаемому космосу обновлены.",
        ]),
    };
}
