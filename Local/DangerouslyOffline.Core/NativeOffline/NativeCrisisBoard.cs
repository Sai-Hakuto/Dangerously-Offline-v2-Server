using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>What the terminal's crisis list is asked for (TERMINAL-API.md section 12). <see cref="States"/> null: every state; empty: the request named none, so nothing matches.</summary>
internal sealed record NativeCrisisQuery(IReadOnlySet<string>? States,IReadOnlyList<string> UnknownStates,double RadiusLy,int Pad,int Limit)
{
    internal const double DefaultRadiusLy=50,MaximumRadiusLy=100,MinimumRadiusLy=1;
    internal const int DefaultLimit=50,MaximumLimit=100;
    private const int MaximumTokens=32,MaximumUnknownEchoed=8,MaximumTokenLength=40;
    internal static string PadName(int pad)=>pad switch{3=>"L",2=>"M",1=>"S",_=>"any"};

    /// <summary>Reads the request's fields; a malformed radius, pad or limit throws <see cref="ArgumentException"/> naming the field. A state nobody knows is not an error: it is echoed and matches nothing.</summary>
    internal static NativeCrisisQuery Parse(IReadOnlyDictionary<string,string> fields)
    {
        var radius=DefaultRadiusLy;
        if(fields.TryGetValue("radius",out var r)&&r.Length>0)
        {
            if(!double.TryParse(r,NumberStyles.Float,CultureInfo.InvariantCulture,out radius)||!double.IsFinite(radius)||radius<=0)throw new ArgumentException("Bad radius.","radius");
            radius=Math.Clamp(radius,MinimumRadiusLy,MaximumRadiusLy);
        }
        var limit=DefaultLimit;
        if(fields.TryGetValue("limit",out var l)&&l.Length>0)
        {
            if(!int.TryParse(l,NumberStyles.None,CultureInfo.InvariantCulture,out limit)||limit<=0)throw new ArgumentException("Bad limit.","limit");
            limit=Math.Min(limit,MaximumLimit);
        }
        var pad=(fields.GetValueOrDefault("pad")??"").Trim().ToUpperInvariant() switch
        {
            "" or "ANY"=>0,"S"=>1,"M"=>2,"L"=>3,_=>throw new ArgumentException("Bad pad.","pad"),
        };
        if(!fields.TryGetValue("states",out var list))return new(null,[],radius,pad,limit);
        var known=new HashSet<string>(StringComparer.Ordinal);var unknown=new List<string>();
        foreach(var token in list.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Take(MaximumTokens))
        {
            if(NativeCrisisBoard.Code(token) is {} code&&NativeCrisisBoard.Known(code))known.Add(code);
            else if(unknown.Count<MaximumUnknownEchoed)unknown.Add(token.Length>MaximumTokenLength?token[..MaximumTokenLength]:token);
        }
        return new(known,unknown,radius,pad,limit);
    }
}

/// <summary>
/// The terminal's crisis list (Mission Control, TERMINAL-API.md section 12): the systems around the commander whose controlling faction is in a state worth a detour, with what that state enables on this
/// server. The conflict states (War, Civil War, Election) match when ANY faction of the system has them active (owner 2026-12-03, Kinesi and Centralis near Tenjin: minor-faction wars give conflict zones
/// and war missions too), named with their factions; every other state keeps the controlling-faction rule. Cheap on purpose: positions and controllers from the neighbour index (built once from the daily digest), scheduled states from the pure schedule, managed states from the BGS snapshot or the digest,
/// pads and names from memory. No economy shard is ever read here (the reputation read's OOM came from a shard per row: a Bubble shard parses to hundreds of MB). Holds no state and needs no store lock.
/// </summary>
internal sealed class NativeCrisisBoard
{
    /// <summary>POLICY: at most this many systems are read per request (100 ly around the Bubble's core holds a few thousand), and at most this long, well under the terminal's read budget.</summary>
    internal const int MaximumScan=5000;
    internal const long MaximumScanMs=1500;
    /// <summary>Every state the list knows, in the order of the filter chips: disasters, security, the economy, conflicts. Terrorist Attack is the schedule's code (served as "terrorism" on the wire of a document).</summary>
    internal static readonly IReadOnlyList<string> Catalogue=
    [
        "outbreak","famine","naturaldisaster","drought","blight","infrastructurefailure",
        "pirateattack","terroristattack","civilunrest","lockdown","civilliberty",
        "boom","bust","investment","publicholiday",
        "war","civilwar","election","expansion","retreat",
    ];
    private static readonly HashSet<string> catalogue=new(Catalogue,StringComparer.Ordinal);
    internal static bool Known(string code)=>catalogue.Contains(code);
    /// <summary>The list's code of a state as a request, a document or the digest spells it; null when it has no letters.</summary>
    internal static string? Code(string state)=>MarketModel.NormalizeState(state) switch{""=>null,"terrorism"=>"terroristattack",var code=>code};
    private static string Label(string code)=>NativeBankPolicy.StateLabel(code=="terroristattack"?"terrorism":code);

    internal NativeLiveStates? Live{get;init;}
    /// <summary>False while the background index is being built (the answer is "not ready", never "no crises").</summary>
    internal Func<bool> Ready{get;init;}=()=>true;
    /// <summary>True when this pack can never give the list (no usable daily digest).</summary>
    internal Func<bool> Unavailable{get;init;}=()=>false;
    internal Func<ulong,(double X,double Y,double Z)?> Coordinates{get;init;}=_=>null;
    /// <summary>
    /// The coordinates and name a client journal reported for a system outside the populated index (galaxy store discoveries: FSDJump / Location
    /// StarPos, in memory, no shard read); null: not reported. TEST 2026-11-16: docked at his colonisation ship in an unpopulated system, the owner got
    /// "outside populated space" although the list is built around a point; the commander's own system now falls back to them.
    /// </summary>
    internal Func<ulong,(double X,double Y,double Z)?> Reported{get;init;}=_=>null;
    internal Func<ulong,string?> ReportedName{get;init;}=_=>null;
    internal Func<ulong,(double X,double Y,double Z),double,int,IReadOnlyList<NativeMissionNeighbour>> Near{get;init;}=(_,_,_,_)=>[];
    internal Func<ulong,NativeSystemController?> Controller{get;init;}=_=>null;
    internal Func<ulong,string?> Name{get;init;}=_=>null;
    /// <summary>True while the system names are still being built.</summary>
    internal Func<bool> NamesPending{get;init;}=()=>false;
    /// <summary>The BGS view of a simulated system (war, civil war, election, expansion, retreat; at most 1024 systems in memory); null: not simulated or no BGS.</summary>
    internal Func<ulong,BgsSystemView?>? Managed{get;init;}
    /// <summary>The largest pad known from memory (3 L, 2 M, 1 S, 0 no station; null: not known yet).</summary>
    internal Func<ulong,int?> Pad{get;init;}=_=>null;
    /// <summary>Pinned official systems: the schedule never touches them, so the digest's state stands.</summary>
    internal Func<ulong,bool>? Excluded{get;init;}
    /// <summary>Whether a mission family is offered on this server (default: the committed gate with the host's opt-ins).</summary>
    internal Func<string,bool> FamilyEnabled{get;init;}=FamilyOn;
    /// <summary>Milliseconds of the scan so far, for the time bound (tests replace it).</summary>
    internal Func<long>? Elapsed{get;init;}
    /// <summary>
    /// The active wars, civil wars and elections of a system with the factions in each, as the server serves them (live beats the pack: the BGS of a simulated system, conflict overrides); null when
    /// not known (the source is not built yet or does not list the system): then the controller's own conflict state stands, as before. In memory only: the host answers from the mission context
    /// index's faction tables (the daily digest carries the controller's state alone), never from a shard.
    /// </summary>
    internal Func<ulong,long,IReadOnlyList<(string Code,IReadOnlyList<string> Factions)>?>? Conflicts{get;init;}
    /// <summary>Which wording the wounded evacuation is offered under (<see cref="NativeCrisisMissions.ConfiguredWording"/>): the two families exclude each other.</summary>
    internal NativeWoundedWording Wording{get;init;}=NativeCrisisMissions.ConfiguredWording;

    /// <summary>The states matched across every faction of a system (the others are the controller's).</summary>
    internal static readonly IReadOnlySet<string> ConflictCodes=new HashSet<string>(["war","civilwar","election"],StringComparer.Ordinal);
    private static bool FamilyOn(string key)=>NativeMissionFamilies.Find(key) is {} family&&NativeMissionGate.Committed.Enabled(family);

    // ---------------------------------------------------------------- what a state enables (docs/MISSION-REGISTRY.md section 8; the conditions are the families' own)
    private enum Needs{AnyActiveEvacuation,AnyActiveAid,PrimaryState}
    private sealed record Job(string Family,Needs Rule,IReadOnlySet<string> States,NativeWoundedWording? Only=null);
    private static HashSet<string> StatesOf(IEnumerable<string> names)=>new(names.Select(name=>Code(name)!),StringComparer.Ordinal);
    private static HashSet<string> StatesOf(IEnumerable<NativeStateVariants.Variant> variants)=>StatesOf(variants.Where(variant=>variant.By==NativeStateVariants.Selector.State).Select(variant=>variant.Match));
    private static readonly HashSet<string> None=[];
    /// <summary>In the order the list reads: evacuation first. The rule mirrors the family: evacuation and aid read every active state of the system (StateNeeds.Crises), the others the giver's primary state.</summary>
    private static readonly Job[] Jobs=
    [
        new("EvacuationWounded",Needs.AnyActiveEvacuation,None,NativeWoundedWording.Wounded),
        new("EvacuationWoundedRefugee",Needs.AnyActiveEvacuation,None,NativeWoundedWording.Refugee),
        new("EvacuationMedical",Needs.AnyActiveEvacuation,None),
        new("PassengerEvacuation",Needs.AnyActiveEvacuation,None),
        new("EvacuationNames",Needs.AnyActiveEvacuation,None),
        new("Altruism",Needs.AnyActiveAid,None),
        new("Rescue",Needs.AnyActiveAid,None),
        new("RescuePlanet",Needs.AnyActiveAid,None),
        new("CollectCrisis",Needs.PrimaryState,StatesOf(NativeCollectCrisisFamily.Variants)),
        new("DeliveryCrisis",Needs.PrimaryState,StatesOf(NativeDeliveryCrisisFamily.Variants)),
        new("CourierCrisis",Needs.PrimaryState,StatesOf(NativeCourierCrisisFamily.Variants)),
        new("CourierElections",Needs.PrimaryState,StatesOf(["Election"])),
        new("PassengerVIPCrisis",Needs.PrimaryState,StatesOf(NativeVipCrisisFamily.ByState.Keys)),
        new("RescueCrisis",Needs.PrimaryState,StatesOf(NativeRescueCrisisFamily.Variants)),
        new("EvacuationIllegalExtraction",Needs.PrimaryState,StatesOf(NativeIllegalExtractionFamily.Variants)),
        new("EvacuationIllegal",Needs.PrimaryState,StatesOf(NativeIllegalEvacuation.Variants)),
        new("SalvageCrisis",Needs.PrimaryState,StatesOf(NativeSalvageCrisisFamily.Variants)),
        new("SmuggleCrisis",Needs.PrimaryState,StatesOf(NativeSmuggleCrisisFamily.Variants)),
        new("MassacreCrisis",Needs.PrimaryState,StatesOf(NativeMassacreCrisisFamily.Variants)),
        new("MassacreIllegalState",Needs.PrimaryState,StatesOf(NativeMassacreIllegalStateFamily.Variants)),
        new("AssassinateIllegalState",Needs.PrimaryState,StatesOf(NativeAssassinateIllegalStateFamily.Variants)),
    ];
    /// <summary>What a job family enables, in the language of the terminal request (a function: the table above carries no text).</summary>
    private static string JobLabel(string family)=>family switch
    {
        "EvacuationWounded"=>Tr("эвакуация раненых","evacuate the wounded"),
        "EvacuationWoundedRefugee"=>Tr("вывоз в больницы","transport to hospitals"),
        "EvacuationMedical"=>Tr("вывоз в больницы","transport to hospitals"),
        "PassengerEvacuation"=>Tr("эвакуация","evacuation"),
        "EvacuationNames"=>Tr("эвакуация","evacuation"),
        "Altruism"=>Tr("гуманитарная помощь","humanitarian aid"),
        "Rescue"=>Tr("спасательные работы","rescue work"),
        "RescuePlanet"=>Tr("спасательные работы","rescue work"),
        "CollectCrisis"=>Tr("поставка товара","commodity supply"),
        "DeliveryCrisis"=>Tr("доставка груза сюда","cargo delivery here"),
        "CourierCrisis"=>Tr("курьерские задания","courier jobs"),
        "CourierElections"=>Tr("курьерские задания","courier jobs"),
        "PassengerVIPCrisis"=>Tr("VIP-пассажиры","VIP passengers"),
        "RescueCrisis"=>Tr("спасение заложников","hostage rescue"),
        "EvacuationIllegalExtraction"=>Tr("освобождение заложников","hostage release"),
        "EvacuationIllegal"=>Tr("нелегальная эвакуация","illegal evacuation"),
        "SalvageCrisis"=>Tr("подъём груза","cargo salvage"),
        "SmuggleCrisis"=>Tr("контрабанда","smuggling"),
        "MassacreCrisis"=>Tr("уничтожение пиратов","pirate hunting"),
        "MassacreIllegalState"=>Tr("нелегальное уничтожение целей","illegal target elimination"),
        "AssassinateIllegalState"=>Tr("нелегальная ликвидация","illegal assassination"),
        _=>family,
    };
    /// <summary>The family keys the table names (a test checks that each one is a real family).</summary>
    internal static IEnumerable<string> JobFamilies=>Jobs.Select(job=>job.Family);
    /// <summary>A demand category's goods in the language of the terminal request; an unknown category reads as itself.</summary>
    private static string GoodsLabel(string category)=>category switch
    {
        "foods"=>Tr("еда","foods"),"medicines"=>Tr("медикаменты","medicines"),"weapons"=>Tr("оружие","weapons"),"machinery"=>Tr("машины и оборудование","machinery"),
        "chemicals"=>Tr("химикаты","chemicals"),"industrialmaterials"=>Tr("промышленные материалы","industrial materials"),"technology"=>Tr("технологии","technology"),
        "legaldrugs"=>Tr("алкоголь и табак","legal drugs"),"consumeritems"=>Tr("потребительские товары","consumer items"),
        _=>category,
    };
    /// <summary>The goods the state raises the demand for, strongest first. Pending and recovering states have no market effect (markets read active states only).</summary>
    private static string[] GoodsOf(string code)=>[..StateNeeds.NeedsOf(code).Select(need=>GoodsLabel(need.Category))];
    private IEnumerable<string> JobsOf(string code,bool active,bool primary)
    {
        if(!active)yield break;
        var crisis=StateNeeds.Crises.GetValueOrDefault(code);
        foreach(var job in Jobs)
        {
            if(job.Only is {} wording&&wording!=Wording)continue;
            var applies=job.Rule switch{Needs.AnyActiveEvacuation=>crisis.Evacuation>0,Needs.AnyActiveAid=>crisis.Aid,_=>primary&&job.States.Contains(code)};
            if(applies&&FamilyEnabled(job.Family))yield return JobLabel(job.Family);
        }
    }

    // ---------------------------------------------------------------- the read
    private readonly record struct Phase(string Code,string Name,int? Days);
    private sealed record Row(ulong Address,double Ly,string Faction,int? Pad,IReadOnlyList<Phase> Phases,string? Primary,IReadOnlyList<(string Code,IReadOnlyList<string> Factions)> Conflicts);

    /// <summary>The list around <paramref name="here"/>: nearest first, at most the query's limit; never throws for a state it does not know.</summary>
    internal JsonObject Read(ulong here,NativeCrisisQuery query,long now)
    {
        var answer=new JsonObject
        {
            ["query"]=new JsonObject{["states"]=query.States is null?null:new JsonArray(query.States.OrderBy(state=>state,StringComparer.Ordinal).Select(state=>(JsonNode)state).ToArray()),
                ["radiusLy"]=query.RadiusLy,["pad"]=NativeCrisisQuery.PadName(query.Pad),["limit"]=query.Limit},
            ["unknownStates"]=new JsonArray(query.UnknownStates.Select(state=>(JsonNode)state).ToArray()),
        };
        JsonObject Stop(string status,string message,int? retryMs=null)
        {
            answer["status"]=status;answer["message"]=message;answer["retryAfterMs"]=retryMs;answer["items"]=new JsonArray();answer["total"]=0;answer["scanned"]=0;answer["truncated"]=false;
            answer["pads"]=new JsonObject{["known"]=0,["unknown"]=0};answer["catalogue"]=Chips(new Dictionary<string,int>());return answer;
        }
        if(Unavailable())return Stop("unavailable",Tr("Сервер не может построить список: нет сводки населённых систем.","The server cannot build the list: no digest of populated systems."));
        if(!Ready()||NamesPending())return Stop("warming",Tr("Индекс систем ещё строится, список появится через минуту.","The system index is still building; the list will appear in a minute."),2000);
        if(here==0||(Coordinates(here)??Reported(here)) is not {} point)return Stop("no_position",Tr("Вы вне населённого космоса: список строится от населённых систем.","You are outside populated space: the list is built from populated systems."));
        // Only past the gates above: the pack is open from here on, so the schedule's first read cannot race its lazy open.
        answer["live"]=Live?.Source is not null;
        answer["origin"]=new JsonObject{["address"]=TerminalViews.Id(here),["name"]=Name(here)??ReportedName(here)};

        var watch=Stopwatch.StartNew();
        var elapsed=Elapsed??(()=>watch.ElapsedMilliseconds);
        var candidates=new List<(ulong System,double Ly)>{(here,0)};
        candidates.AddRange(Near(here,point,query.RadiusLy,MaximumScan).Select(near=>(near.System,near.DistanceLy)));
        var truncated=candidates.Count>MaximumScan;
        if(truncated)candidates.RemoveRange(MaximumScan,candidates.Count-MaximumScan);
        var counts=new Dictionary<string,int>(StringComparer.Ordinal);var items=new List<Row>();var total=0;var scanned=0;var padsKnown=0;var padsUnknown=0;
        foreach(var (system,ly) in candidates)
        {
            if(elapsed()>MaximumScanMs){truncated=true;break;}
            scanned++;
            if(Controller(system) is not {} controller)continue;
            var view=Managed?.Invoke(system);
            var faction=view is {Controller.Length:>0}?view.Controller:controller.Faction;
            var phases=PhasesOf(system,controller,faction,view,now);
            var conflicts=Conflicts?.Invoke(system,now);
            if(conflicts is not null)phases=WithConflicts(phases,conflicts);
            if(phases.Count==0)continue;
            var pad=Pad(system);
            if(query.Pad>0&&pad<query.Pad)continue;
            foreach(var code in phases.Select(phase=>phase.Code).Distinct())counts[code]=counts.GetValueOrDefault(code)+1;
            if(query.States is {} wanted&&!phases.Any(phase=>wanted.Contains(phase.Code)))continue;
            total++;
            if(pad is null)padsUnknown++;else padsKnown++;
            if(items.Count<query.Limit)items.Add(new(system,ly,faction,pad,phases,PrimaryOf(system,controller,faction,view,now,conflicts is null?phases:OwnPhases(phases,conflicts,faction)),conflicts is null?[]:[..conflicts.Where(conflict=>Code(conflict.Code) is {} code&&ConflictCodes.Contains(code)&&conflict.Factions.Count>0).Select(conflict=>(Code(conflict.Code)!,conflict.Factions))]));
        }
        answer["status"]="ok";
        answer["items"]=new JsonArray(items.Select(row=>(JsonNode)Item(row,now)).ToArray());
        answer["total"]=total;answer["scanned"]=scanned;answer["truncated"]=truncated;
        answer["pads"]=new JsonObject{["known"]=padsKnown,["unknown"]=padsUnknown};
        answer["catalogue"]=Chips(counts);
        if(items.Count==0)
        {
            var (code,message)=query.States switch
            {
                {Count:0} when query.UnknownStates.Count>0=>("unknown_state",Tr("Сервер не знает такого состояния.","The server does not know that state.")),
                {Count:0}=>("no_states",Tr("Не выбрано ни одного состояния.","No state is selected.")),
                _ when truncated=>("scan_cut",Tr("Просмотрена только часть систем, и среди них ничего нет. Уменьшите радиус.","Only part of the systems was scanned and none matched. Reduce the radius.")),
                not null=>("no_match",Tr("В этом радиусе систем с выбранными состояниями сейчас нет.","No system in this radius has the selected states now.")),
                _=>("no_match",Tr("В этом радиусе кризисов сейчас нет.","No crises in this radius now.")),
            };
            answer["reasonCode"]=code;answer["message"]=message;
        }
        if(answer["live"]?.GetValue<bool>()!=true)answer["note"]=Tr("Живая экономика выключена: состояния взяты из снимка галактики, сроки неизвестны.","The live economy is off: states come from the galaxy snapshot, durations are unknown.");
        return answer;
    }

    /// <summary>The controller's states: scheduled (with their days), then the managed ones (BGS view for a simulated system, else the digest's), and without a schedule whatever the digest captured.</summary>
    private List<Phase> PhasesOf(ulong system,NativeSystemController controller,string faction,BgsSystemView? view,long now)
    {
        var phases=new List<Phase>();
        void Add(string state,string name,int? days){if(Code(state) is {} code&&Known(code)&&phases.All(phase=>phase.Code!=code))phases.Add(new(code,name,days));}
        var live=Live is {Source:not null}&&Excluded?.Invoke(system)!=true?Live:null;
        var simulated=view?.Factions.FirstOrDefault(row=>row.Name==faction);
        var captured=Captured(controller,faction,simulated);
        if(live is not null)foreach(var phase in live.ControllerPhases(system,faction,captured,controller.PrimaryEconomy,now))
            if(phase.Faction==faction)Add(phase.Code,phase.Phase,live.DaysLeft(phase,system,now));
        if(simulated is not null)
        {
            foreach(var managed in simulated.Active)Add(managed,"active",null);
            foreach(var managed in simulated.Pending)Add(managed,"pending",null);
            foreach(var managed in simulated.Recovering)Add(managed,"recovering",null);
        }
        // The digest's captured primary state: everything it says without a schedule, and what the schedule does not run with one. A simulated system's managed states are the BGS view's.
        if(Code(captured) is {} state&&Known(state)&&(live is null||!LiveStateSchedule.Scheduled(state)))Add(state,"active",null);
        return phases;
    }
    /// <summary>
    /// The served conflicts replace the controller's active conflict phases (a war that ended live, or that an override removed, no longer shows from the digest) and add the conflicts of every
    /// other faction as active. The controller's pending and recovering conflict phases (BGS) stay unless the same state is active now.
    /// </summary>
    private static List<Phase> WithConflicts(List<Phase> phases,IReadOnlyList<(string Code,IReadOnlyList<string> Factions)> conflicts)
    {
        var active=new List<string>();
        foreach(var conflict in conflicts)if(conflict.Factions.Count>0&&Code(conflict.Code) is {} code&&ConflictCodes.Contains(code)&&!active.Contains(code))active.Add(code);
        var result=phases.Where(phase=>!ConflictCodes.Contains(phase.Code)||phase.Name!="active"&&!active.Contains(phase.Code)).ToList();
        foreach(var code in active)result.Add(new(code,"active",null));
        return result;
    }
    /// <summary>The controller's own phases for its primary state: a served conflict counts only when the controller is a party (a minor faction's war must not
    /// displace the controller's primary state and the families named after it, which the controller's board still offers).</summary>
    private static List<Phase> OwnPhases(List<Phase> phases,IReadOnlyList<(string Code,IReadOnlyList<string> Factions)> conflicts,string faction)=>
        phases.Where(phase=>!ConflictCodes.Contains(phase.Code)||phase.Name!="active"||conflicts.Any(conflict=>Code(conflict.Code)==phase.Code&&conflict.Factions.Contains(faction))).ToList();
    /// <summary>The digest's state as far as it still speaks for this faction: it belongs to the digest's controller (after a BGS change of controller it says nothing about the new one), and for a simulated faction the BGS view decides the managed states.</summary>
    private static string Captured(NativeSystemController controller,string faction,BgsFactionView? simulated)=>
        faction!=controller.Faction||simulated is not null&&!LiveStateSchedule.Scheduled(controller.State)?"None":controller.State;
    /// <summary>The state the mission board reads as the giver's: an active managed state (the BGS overlay and the digest put it first), else the live primary state, else the captured one.</summary>
    private string? PrimaryOf(ulong system,NativeSystemController controller,string faction,BgsSystemView? view,long now,IReadOnlyList<Phase> phases)
    {
        var managed=phases.FirstOrDefault(phase=>phase.Name=="active"&&!LiveStateSchedule.Scheduled(phase.Code)).Code;
        if(managed is not null)return managed;
        var live=Live is {Source:not null}&&Excluded?.Invoke(system)!=true?Live:null;
        var captured=Captured(controller,faction,view?.Factions.FirstOrDefault(row=>row.Name==faction));
        return Code(live?.PrimaryState(system,faction,captured,controller.PrimaryEconomy,now)??captured);
    }

    private JsonObject Item(Row row,long now)
    {
        var states=new JsonArray();var enables=new List<string>();
        foreach(var phase in row.Phases)
        {
            var active=phase.Name=="active";
            // A served conflict is the primary state of the factions in it (a managed active state goes first), so its named families are offered by them even when the controller's primary state is another.
            var jobs=JobsOf(phase.Code,active,phase.Code==row.Primary||row.Conflicts.Any(conflict=>conflict.Code==phase.Code)).Distinct().ToArray();
            var goods=active?GoodsOf(phase.Code):[];
            var strongest=active?StateNeeds.NeedsOf(phase.Code).Select(need=>need.Factor).DefaultIfEmpty(0).Max():0;
            states.Add(new JsonObject
            {
                ["code"]=phase.Code,["label"]=Label(phase.Code),["phase"]=phase.Name,["phaseLabel"]=PhaseLabel(phase.Name,phase.Days),["days"]=phase.Days,
                // POLICY: the intensity is the state's strongest demand factor of StateNeeds (the market effect of an active state); null without one.
                ["intensity"]=strongest>0?strongest:null,["intensityLabel"]=strongest>0?Tr("спрос до ×","demand up to x")+(English?strongest.ToString("0.#",CultureInfo.InvariantCulture):strongest.ToString("0.#",CultureInfo.InvariantCulture).Replace('.',',')):null,
                ["jobs"]=Texts(jobs),["goods"]=Texts(goods),
            });
            enables.AddRange(jobs);enables.AddRange(goods);
        }
        return new JsonObject
        {
            ["system"]=Name(row.Address) is {Length:>0} name?name:row.Address.ToString(CultureInfo.InvariantCulture),["address"]=TerminalViews.Id(row.Address),["here"]=row.Ly==0,
            ["distanceLy"]=Math.Round(row.Ly,1),["faction"]=row.Faction,["pad"]=row.Pad switch{3=>"L",2=>"M",1=>"S",0=>"none",_=>null},
            ["states"]=states,["enables"]=Texts(enables.Distinct()),
            // Who is involved (owner 2026-12-03): every faction with the state active, in the system's table order; "faction" stays the controller for older clients.
            ["conflicts"]=new JsonArray(row.Conflicts.Select(conflict=>(JsonNode)new JsonObject
            {
                ["state"]=conflict.Code,["label"]=Label(conflict.Code),["factions"]=Texts(conflict.Factions),["text"]=string.Join(Tr(" против "," vs "),conflict.Factions),
            }).ToArray()),
        };
    }
    private static JsonArray Texts(IEnumerable<string> texts)=>new(texts.Select(text=>(JsonNode)text).ToArray());
    private static JsonArray Chips(IReadOnlyDictionary<string,int> counts)=>
        new(Catalogue.Select(code=>(JsonNode)new JsonObject{["code"]=code,["label"]=Label(code),["count"]=counts.GetValueOrDefault(code)}).ToArray());
    private static string PhaseLabel(string phase,int? days)=>phase switch
    {
        "pending"=>days is {} left?Tr("начнётся через ","starts in ")+Days(left):Tr("скоро начнётся","starts soon"),
        "active"=>days is {} left?Tr("ещё ","for ")+Days(left):Tr("идёт, срок неизвестен","under way, duration unknown"),
        _=>days is {} left?Tr("спадает, ещё ","recovering for ")+Days(left):Tr("спадает","recovering"),
    };
    /// <summary>"1 день", "2 дня", "5 дней" ("1 day", "2 days" for an English request).</summary>
    internal static string Days(int days)
    {
        if(English)return days.ToString(CultureInfo.InvariantCulture)+(days==1?En(" day"):En(" days"));
        var tens=days%100;var ones=days%10;
        var word=tens is >=11 and <=14?"дней":ones==1?"день":ones is >=2 and <=4?"дня":"дней"; // lang-ok: plural (English above)
        return days.ToString(CultureInfo.InvariantCulture)+" "+word;
    }
}
