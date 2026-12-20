using System.Globalization;
using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's entry to faction interventions (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md 2.1): the "/intervene" chat command, the paged candidate list and
/// the warming of cold targets. It never writes the BGS or the intervention map itself: every change goes through <see cref="NativeBgsServices"/> in the bound dispatch's
/// transaction (<see cref="Begin"/>, the director commands' pattern).
/// <para>POLICY (S1, chat only; the terminal tab is slice S2): the faction a command acts for is the controlling faction of the docked station. The candidate list is every
/// populated system within 20 ly of the docked system from the neighbour index (no shard read), nearest first, then by address, paged by 10; "/intervene n" names the n-th
/// entry of that list. A candidate's faction table is read only from memory (the BGS state, or a pack system already loaded); a cold one shows "details loading" and is warmed.</para>
/// </summary>
internal sealed class NativeInterventions
{
    internal const string Subject="Intervention",SubjectRu="Интервенция";
    internal const int MaximumCandidates=400;
    private readonly NativeBgsServices bgs;
    private readonly NativeInterventionMissions missions;
    private DatabaseState? bound;
    private readonly Lock gate=new();
    private readonly HashSet<ulong> warming=[];

    /// <summary>What the host supplies: the neighbour index (near and coordinates), names, the faction tables of a system, the docked station's controlling faction, the
    /// pack faction names of a system when it is already in memory (null: cold), the faction index, the refusal facts, and the off-store loader of a cold system.</summary>
    internal sealed record Host(Func<ulong,(double X,double Y,double Z),double,int,IReadOnlyList<NativeMissionNeighbour>> Near,Func<ulong,(double X,double Y,double Z)?> Coordinates,
        Func<ulong,string?> Name,Func<ulong,IReadOnlyList<StarsystemFaction>?> Factions,Func<ulong,ulong,string?> StationFaction,Func<ulong,IReadOnlyCollection<string>?> WarmFactions,
        Func<FactionIndex?> Index,Func<ulong,bool> Pinned,Func<ulong,bool> Thargoid,Func<ulong,bool> Colony,Action<ulong> Load,Func<ulong,string?> Controller);
    private readonly Host host;

    internal NativeInterventions(NativeBgsServices bgs,NativeInterventionMissions missions,Host host){this.bgs=bgs;this.missions=missions;this.host=host;}
    internal NativeInterventionMissions Missions=>missions;

    /// <summary>The state the chat command of this dispatch writes to (called by the dispatch pre-pass, inside its transaction); also counts the account's failure notes.</summary>
    internal void Begin(DatabaseState state,AccountState? account)
    {
        bound=state;
        if(account is not null)
            try{missions.DrainFailures(state,account);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","economy","intervention.failures.failed","Intervention failure points could not be counted; the call is unaffected.",exception:error);}
    }

    /// <summary>Where a warm-up runs (default: the thread pool, off the store); tests run it inline so the result does not depend on scheduling.</summary>
    internal Action<Action> Schedule{get;init;}=work=>Task.Run(work);
    /// <summary>Loads a cold system off the store, once at a time per system (T13).</summary>
    internal void Warm(ulong system)
    {
        system&=FactionIdentity.SystemMask;
        lock(gate){if(system==0||warming.Count>=64||!warming.Add(system))return;}
        Schedule(()=>
        {
            try{host.Load(system);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","economy","intervention.warm.failed","A system for an intervention could not be loaded.",exception:error);}
            finally{lock(gate)warming.Remove(system);}
        });
    }

    internal sealed record Candidate(ulong System,double DistanceLy,string? Refusal,int? Factions,string Controller,bool Returning);

    /// <summary>Every candidate of <paramref name="faction"/> from <paramref name="source"/>, nearest first; refusals from memory only (null factions: details loading).</summary>
    internal IReadOnlyList<Candidate> Candidates(ulong source,string faction,long tick)
    {
        if(host.Coordinates(source) is not {} origin)return [];
        var map=bgs.InterventionMap()??new InterventionState();
        return host.Near(source,origin,InterventionModel.RangeLy,MaximumCandidates).OrderBy(n=>n.DistanceLy).ThenBy(n=>n.System).Select(n=>
        {
            var simulated=bgs.Simulated(n.System);
            var names=simulated is null?host.WarmFactions(n.System):null;
            var refusal=InterventionModel.Target(source,n.System,n.DistanceLy,faction,simulated,names,map,tick,host.Pinned(n.System),host.Thargoid(n.System),host.Colony(n.System));
            var count=simulated?.Factions.Count(f=>!f.Gone)??names?.Count;
            var controller=simulated?.Controller is {Length:>0} named?named:host.Controller(n.System)??"";
            return new Candidate(n.System,n.DistanceLy,refusal,count,controller,InterventionModel.Returning(simulated,faction));
        }).ToArray();
    }

    /// <summary>"/intervene ...": status, list [page], &lt;n&gt; (nominate), stop (withdraw). Runs inside the dispatch's transaction.</summary>
    internal (string Subject,string Body,string Outcome) Command(AccountState account,string[] words,long now)
    {
        var russian=NativeGameLanguage.Russian(account);
        var subject=russian?SubjectRu:Subject;
        string T(string en,string ru)=>russian?ru:en;
        var key=NativeInterventionMissions.Key(account.Id);
        if(bound is not {} state)return (subject,T("Interventions are not ready yet; try again in a moment.","Интервенции ещё не готовы; попробуйте чуть позже."),"pending");
        switch(words)
        {
            case [] or ["status"]:return (subject,Status(account,key,now,russian),"status");
            case ["stop" or "withdraw"]:
            {
                var (refusal,record)=bgs.Withdraw(state,key);
                if(refusal is not null)return (subject,refusal=="none"?T("You sponsor no running intervention. Only the sponsor may withdraw one.","У вас нет идущей интервенции. Отозвать её может только тот, кто её начал.")
                    :Reason(refusal,russian),"refused");
                return (subject,T($"Withdrawn: {record!.Faction} will not expand into {SystemName(record.Target)}.",$"Отозвано: фракция {record!.Faction} не пойдёт в систему {SystemName(record.Target)}."),"withdrawn");
            }
            case ["list"]:return List(account,1,now,russian);
            case ["list",var page] when int.TryParse(page,NumberStyles.None,CultureInfo.InvariantCulture,out var number)&&number>0:return List(account,number,now,russian);
            case [var choice] when int.TryParse(choice,NumberStyles.None,CultureInfo.InvariantCulture,out var number)&&number>0:return Nominate(state,account,key,number,now,russian);
            default:return (subject,Help(russian),"usage");
        }
    }
    internal static string Help(bool russian)=>russian
        ?"/intervene - состояние; /intervene list [страница] - системы в 20 св. лет для фракции станции, где вы стоите; /intervene <номер> - начать интервенцию в эту систему; /intervene stop - отозвать свою интервенцию."
        :"/intervene - status; /intervene list [page] - systems within 20 ly for the faction of the station you are docked at; /intervene <number> - start an intervention into that system; /intervene stop - withdraw your intervention.";

    /// <summary>The docked station's controlling faction (its table entry), or the reason there is none.</summary>
    private (StarsystemFaction? Faction,string? Problem) Docked(AccountState account,bool russian)
    {
        var system=account.NativeSave?.Profile.CurrentSystem??0;var market=NativeBank.DockedMarket(account);
        if(system==0||market==0)return (null,russian?"Сначала пристыкуйтесь к станции фракции.":"Dock at a station of the faction first.");
        var name=host.StationFaction(system,market);
        if(name is not {Length:>0}||host.Factions(system)?.FirstOrDefault(f=>f.Name==name&&!FactionIdentity.IsSuperpower(f.Id)) is not {} faction)
            return (null,russian?"У этой станции нет фракции, которая может начать интервенцию.":"This station has no faction that can start an intervention.");
        return (faction,null);
    }
    private (string,string,string) List(AccountState account,int page,long now,bool russian)
    {
        var subject=russian?SubjectRu:Subject;
        var (faction,problem)=Docked(account,russian);
        if(faction is null)return (subject,problem!,"undocked");
        var source=(account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask;
        var candidates=Candidates(source,faction.Name,BgsModel.TickOf(source,now,bgs.Options));
        if(candidates.Count==0)return (subject,russian?"Рядом нет населённых систем (или индекс соседей ещё строится).":"No populated system is near (or the neighbour index is still being built).","empty");
        var pages=(candidates.Count+InterventionModel.PageSize-1)/InterventionModel.PageSize;page=Math.Min(page,pages);
        var text=new StringBuilder();
        text.Append(russian?$"Цели для фракции {faction.Name}, страница {page} из {pages}:":$"Targets for {faction.Name}, page {page} of {pages}:");
        for(var i=(page-1)*InterventionModel.PageSize;i<Math.Min(candidates.Count,page*InterventionModel.PageSize);i++)
        {
            var c=candidates[i];
            if(c.Factions is null)Warm(c.System);
            var state=c.Refusal is null?(c.Returning?(russian?"открыта (возвращение)":"open (return)"):(russian?"открыта":"open"))
                :c.Refusal==InterventionModel.Unknown?(russian?"данные загружаются":"details loading"):(russian?"закрыта: ":"closed: ")+Reason(c.Refusal,russian);
            var count=(c.Factions is {} n?(russian?$", фракций: {n}":$", {n} factions"):"")+(c.Controller.Length>0?(russian?$", контроль: {c.Controller}":$", controller {c.Controller}"):"");
            text.Append('\n').Append((i+1).ToString(CultureInfo.InvariantCulture)).Append(". ").Append(SystemName(c.System)).Append(" - ")
                .Append(c.DistanceLy.ToString("0.0",CultureInfo.InvariantCulture)).Append(russian?" св. лет":" ly").Append(count).Append(" - ").Append(state);
        }
        if(page<pages)text.Append('\n').Append(russian?$"Дальше: /intervene list {page+1}":$"More: /intervene list {page+1}");
        text.Append('\n').Append(russian?"Начать: /intervene <номер>.":"Start one: /intervene <number>.");
        return (subject,text.ToString(),"list");
    }
    private (string,string,string) Nominate(DatabaseState state,AccountState account,string key,int number,long now,bool russian)
    {
        var subject=russian?SubjectRu:Subject;
        var (faction,problem)=Docked(account,russian);
        if(faction is null)return (subject,problem!,"undocked");
        var source=(account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask;
        var candidates=Candidates(source,faction.Name,BgsModel.TickOf(source,now,bgs.Options));
        if(number>candidates.Count)return (subject,russian?"Такого номера нет в списке. /intervene list показывает цели.":"There is no such number. /intervene list shows the targets.","unknown");
        var chosen=candidates[number-1];
        var names=bgs.Simulated(chosen.System) is null?host.WarmFactions(chosen.System):null;
        if(chosen.Factions is null){Warm(chosen.System);return (subject,russian?"Данные этой системы ещё загружаются; попробуйте через минуту.":"This system's details are still loading; try again in a minute.","pending");}
        var request=new NativeBgsServices.Nomination(key,source,faction.Name,chosen.System,chosen.DistanceLy,NativeReputationServices.Value(account,faction.Id),
            host.Index()?.Find(faction.Name) is not null,names,host.Pinned(chosen.System),host.Thargoid(chosen.System),host.Colony(chosen.System));
        var (refusal,record)=bgs.Nominate(state,request);
        if(refusal is not null)return (subject,(russian?"Не начато: ":"Not started: ")+Reason(refusal,russian),"refused");
        Warm(chosen.System);
        return (subject,russian
            ?$"Интервенция начата: фракция {faction.Name} готовит экспансию в систему {SystemName(chosen.System)}. Со следующего тика доски станций фракции в этой системе предлагают миссии туда. Нужно {InterventionModel.Threshold} очков (1 за миссию, 2 за +++++, не больше {InterventionModel.DayCap} в день) за {bgs.Options.ExpansionActiveTicks} дней."
            :$"Intervention started: {faction.Name} is preparing to expand into {SystemName(chosen.System)}. From the next tick the faction's boards here offer missions there. It needs {InterventionModel.Threshold} points (1 a mission, 2 for +++++, at most {InterventionModel.DayCap} a day) within {bgs.Options.ExpansionActiveTicks} days.",
            "nominated");
    }
    private string Status(AccountState account,string key,long now,bool russian)
    {
        var text=new StringBuilder();
        var mine=bgs.InterventionRecords().FirstOrDefault(r=>r.Sponsor==key&&InterventionModel.Running(r));
        if(mine is not null)text.Append(Line(mine,now,russian,own:true));
        var system=(account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask;
        foreach(var other in bgs.InterventionRecords().Where(r=>r!=mine&&InterventionModel.Running(r)&&(r.Source==system||r.Target==system)))
            text.Append(text.Length>0?"\n":"").Append(Line(other,now,russian,own:false));
        if(mine is null)
        {
            var (faction,problem)=Docked(account,russian);
            if(faction is not null)
            {
                var source=bgs.Simulated(system);
                var reason=source is null?"state":InterventionModel.Eligible(NativeReputationServices.Value(account,faction.Id),host.Index()?.Find(faction.Name) is not null,source,faction.Name,
                    bgs.InterventionMap()??new InterventionState(),key,BgsModel.TickOf(system,now,bgs.Options));
                text.Append(text.Length>0?"\n":"").Append(reason is null
                    ?(russian?$"Фракция {faction.Name} может начать интервенцию. /intervene list - цели.":$"{faction.Name} can start an intervention. /intervene list - the targets.")
                    :(russian?$"Фракция {faction.Name} не может начать интервенцию: ":$"{faction.Name} cannot start an intervention: ")+Reason(reason,russian));
            }
            else text.Append(text.Length>0?"\n":"").Append(problem);
        }
        text.Append('\n').Append(Help(russian));
        return text.ToString();
    }
    private string Line(InterventionRecord record,long now,bool russian,bool own)
    {
        var tick=BgsModel.TickOf(record.Source,now,bgs.Options);
        var today=record.DayTick==tick?record.DayPoints:0;
        var left=Math.Max(0,record.Until-tick);
        var phase=record.Phase switch
        {
            InterventionModel.Pending=>russian?"подготовка":"pending",
            InterventionModel.Ready=>russian?"готова, приход на следующем тике":"ready, arrives at the next tick",
            _=>russian?"активна":"active",
        };
        var who=own?(russian?"Ваша интервенция":"Your intervention"):(russian?"Интервенция":"Intervention");
        return russian
            ?$"{who}: {record.Faction} -> {SystemName(record.Target)}; {phase}; очки {record.Progress} из {InterventionModel.Threshold}, сегодня {today} из {InterventionModel.DayCap}; тиков до конца окна: {left}."
            :$"{who}: {record.Faction} -> {SystemName(record.Target)}; {phase}; points {record.Progress} of {InterventionModel.Threshold}, today {today} of {InterventionModel.DayCap}; ticks left in the window: {left}.";
    }
    private string SystemName(ulong system)=>host.Name(system) is {Length:>0} name?name:system.ToString(CultureInfo.InvariantCulture);
    /// <summary>A refusal code in words.</summary>
    internal static string Reason(string code,bool russian)=>(code,russian) switch
    {
        (InterventionModel.NoReputation,false)=>"you must be Allied with the faction",(InterventionModel.NoReputation,true)=>"нужен статус «Союзник» у фракции",
        (InterventionModel.NotIndexed,false)=>"the faction is not in the galaxy faction index",(InterventionModel.NotIndexed,true)=>"фракции нет в галактическом индексе фракций",
        (InterventionModel.NotPresent,false)=>"the faction is not present here",(InterventionModel.NotPresent,true)=>"фракции здесь нет",
        (InterventionModel.LowInfluence,false)=>"the faction needs at least 20% influence here",(InterventionModel.LowInfluence,true)=>"фракции нужно не меньше 20% влияния здесь",
        (InterventionModel.Busy,false)=>"the faction is in a war, election, retreat or expansion here",(InterventionModel.Busy,true)=>"фракция здесь в войне, выборах, отступлении или экспансии",
        (InterventionModel.FactionRunning,false)=>"the faction already runs an intervention",(InterventionModel.FactionRunning,true)=>"у фракции уже идёт интервенция",
        (InterventionModel.CommanderRunning,false)=>"you already sponsor an intervention",(InterventionModel.CommanderRunning,true)=>"у вас уже идёт интервенция",
        (InterventionModel.CommanderCooldown,false)=>"wait a day after your last intervention",(InterventionModel.CommanderCooldown,true)=>"подождите день после прошлой интервенции",
        (InterventionModel.FactionCooldown,false)=>"the faction rests 7 days after an arrival",(InterventionModel.FactionCooldown,true)=>"фракция отдыхает 7 дней после прихода",
        (InterventionModel.FactionWars,false)=>"not with faction wars on (a later slice)",(InterventionModel.FactionWars,true)=>"не при включённых войнах фракций (следующий этап)",
        (InterventionModel.SameSystem,false)=>"the faction's own system",(InterventionModel.SameSystem,true)=>"своя система фракции",
        (InterventionModel.OutOfRange,false)=>"farther than 20 ly",(InterventionModel.OutOfRange,true)=>"дальше 20 св. лет",
        (InterventionModel.FullSystem,false)=>"7 factions already",(InterventionModel.FullSystem,true)=>"уже 7 фракций",
        (InterventionModel.AlreadyPresent,false)=>"the faction is already there",(InterventionModel.AlreadyPresent,true)=>"фракция уже там",
        (InterventionModel.Reserved,false)=>"another intervention goes there",(InterventionModel.Reserved,true)=>"туда уже идёт другая интервенция",
        (InterventionModel.PairCooldown,false)=>"cooldown after a recent attempt",(InterventionModel.PairCooldown,true)=>"пауза после недавней попытки",
        (InterventionModel.Pinned,false)=>"a protected system",(InterventionModel.Pinned,true)=>"защищённая система",
        (InterventionModel.ThargoidTarget,false)=>"Thargoid war zone",(InterventionModel.ThargoidTarget,true)=>"зона войны с таргоидами",
        (InterventionModel.ColonyTarget,false)=>"a colony system",(InterventionModel.ColonyTarget,true)=>"система колонии",
        (InterventionModel.Unknown,false)=>"details loading",(InterventionModel.Unknown,true)=>"данные загружаются",
        ("off",false)=>"interventions are off on this server",("off",true)=>"интервенции выключены на этом сервере",
        (_,false)=>"not possible right now ("+code+")",(_,true)=>"сейчас невозможно ("+code+")",
    };
}
