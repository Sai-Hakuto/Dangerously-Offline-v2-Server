using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// News hooks (EDO_NEWS_HOOKS, off by default; docs/news/NEWS-HOOKS.md): ties Local News and GalNet to what the commander's contracts do to the world.
/// <list type="bullet">
/// <item>Faction momentum (logged at the BGS tick): one tick's contract share of a faction's influence change (<see cref="Momentum"/>), aggregated per faction,
/// system and tick, at most <see cref="MomentumPerTick"/> per system and tick. A big swing or a new controller also reaches GalNet.</item>
/// <item>Notable mission outcomes (logged in the mission transaction): a high-value completion as Local News of the giver's system (<see cref="Completed"/>), at
/// most <see cref="PerSystemDay"/> per system and day (<see cref="Publish"/>).</item>
/// <item>Faction states (derived per read, never logged): the states our model moves from player work (live impact: Boom, Bust, Investment, Famine, Civil
/// Liberty, Civil Unrest, Lockdown) and the crises the reader witnesses at a controlling faction (<see cref="States"/>), voiced by the faction's government.</item>
/// <item>Hooks for other modules, inert until a caller exists: a contract breach (<see cref="Breach"/>) and an intervention step (<see cref="InterventionStep"/>).</item>
/// </list>
/// No story names a commander: personal work reads "independent pilots". Every event is public (Scope ""): the stories are world news without a name in them.
/// </summary>
internal sealed class NativeNewsHooks
{
    internal const string Variable="EDO_NEWS_HOOKS";
    internal static bool EnabledFromValue(string? value)=>(value??"").Trim()=="1";

    /// <summary>POLICY: a faction's contract share of one tick must reach this many influence points for a story, and this many for a GalNet one. The BGS damps
    /// player work by population (BgsModel.PopulationFactor): about six +++ missions give 0.5 points in a system of a billion and 1.1 in one of ten million.</summary>
    internal const double MomentumPp=0.5,SurgePp=2;
    internal const int MomentumPerTick=2,PerSystemDay=2;
    /// <summary>At most this many hook stories per day and in all in one Local News reply, and in GalNet (outcomes rank first; war and goal stories keep their room).</summary>
    internal const int LocalPerDay=2,LocalTotal=3,GalnetPerDay=1,GalnetTotal=2;
    private const int MaximumStaged=64;

    // ------------------------------------------------------------------ staging (the mission transaction)

    private readonly Lock gate=new();
    private readonly List<WorldEvent> staged=[];
    /// <summary>Stages an event of the current mission call (<see cref="INativeMissionWorld.News"/>); published by <see cref="Drain"/> in its transaction.</summary>
    internal void Stage(WorldEvent item){lock(gate)if(staged.Count<MaximumStaged)staged.Add(item);}
    /// <summary>A retried store attempt drops what the failed one staged.</summary>
    internal void Discard(){lock(gate)staged.Clear();}
    /// <summary>Publishes the staged events into the mission transaction's state (never throws: the log is derived).</summary>
    internal void Drain(DatabaseState state)
    {
        WorldEvent[] items;
        lock(gate){items=staged.ToArray();staged.Clear();}
        if(items.Length==0)return;
        try{var sink=WorldEventLog.Sink(state);foreach(var item in items)Publish(sink,item);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","news","world.event.hooks.failed","News hook events could not be published.",exception:error);}
    }
    /// <summary>
    /// The mission host's store hooks with the news staging joined in: every store attempt first drops what a failed attempt staged, and the end of the
    /// transaction publishes after the host's own committing work (the BGS and director drains). Without hooks the given ones are returned unchanged.
    /// OfflineGameData wires its mission host through this.
    /// </summary>
    internal static (Action? Attempting,Action<DatabaseState>? Committing) Join(NativeNewsHooks? hooks,Action? attempting,Action<DatabaseState>? committing)
        =>hooks is null?(attempting,committing):(()=>{attempting?.Invoke();hooks.Discard();},state=>{committing?.Invoke(state);hooks.Drain(state);});
    /// <summary>
    /// Publishes a hook event. A mission outcome or breach takes one of <see cref="PerSystemDay"/> slots of its system and day (its id names the slot, so the log
    /// never holds more and a retried transaction takes the same slot); every other event is published as built.
    /// </summary>
    internal static bool Publish(IWorldEventSink sink,WorldEvent item)
    {
        if(item.Kind is not(WorldEventKinds.MissionOutcome or WorldEventKinds.MissionBreach)){if(sink.Contains(item.Id))return false;sink.Publish(item);return true;}
        var day=NativeNewsServices.Midnight(item.Time);
        for(var slot=0;slot<PerSystemDay;slot++)
        {
            if(sink.Contains(WorldEventLog.Id(WorldEventKinds.MissionOutcome,item.System,day,slot))||sink.Contains(WorldEventLog.Id(WorldEventKinds.MissionBreach,item.System,day,slot)))continue;
            var id=WorldEventLog.Id(item.Kind,item.System,day,slot);
            sink.Publish(item with{Id=id});
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ 1. faction momentum (BGS tick)

    /// <summary>
    /// The momentum of one tick: <paramref name="prior"/> still holds the effects the tick consumed. A faction whose contract effects alone (missions, combat
    /// missions, failures; <see cref="BgsModel.PlayerPp"/>) move it by <see cref="MomentumPp"/> points or more, and whose influence did move that way by at least
    /// half of it, has a story; the strongest swings first.
    /// </summary>
    internal static IEnumerable<WorldEvent> Momentum(BgsSystemState prior,BgsSystemState after,BgsOptions options)
    {
        var rows=new List<(BgsFaction Faction,double Delta)>();
        foreach(var (name,effects) in prior.Effects)
        {
            if(effects is null||effects.Missions+effects.CombatMissions+effects.Failed<=0)continue;
            if(prior.Factions.FirstOrDefault(f=>f.Name==name&&!f.Gone) is not {} before||after.Factions.FirstOrDefault(f=>f.Name==name&&!f.Gone) is not {} now)continue;
            var contracts=BgsModel.PlayerPp(new BgsEffects{Missions=effects.Missions,CombatMissions=effects.CombatMissions,Failed=effects.Failed},before,prior.Population,options);
            var delta=(now.Influence-before.Influence)*100;
            if(Math.Abs(contracts)<MomentumPp||Math.Sign(delta)!=Math.Sign(contracts)||Math.Abs(delta)<MomentumPp/2)continue;
            rows.Add((now,delta));
        }
        var time=BgsModel.TickUnix(after.Address,after.Tick,options);
        foreach(var (faction,delta) in rows.OrderByDescending(row=>Math.Abs(row.Delta)).ThenBy(row=>row.Faction.Name,StringComparer.Ordinal).Take(MomentumPerTick))
        {
            var up=delta>0;
            var big=Math.Abs(delta)>=SurgePp||up&&after.Controller==faction.Name&&prior.Controller!=faction.Name;
            yield return new(WorldEventLog.Id(WorldEventKinds.FactionMomentum,after.Address,faction.Name,after.Tick),time,WorldEventKinds.FactionMomentum,after.Address,[faction.Name],[],"",
                WorldEventLog.Payload(("faction",faction.Name),("dir",up?"up":"down"),("big",big?"1":null),("pp",Points(Math.Abs(delta))),("share",Points(faction.Influence*100)),
                    ("voice",Voice(faction.Government)),("thread",WorldEventLog.Id("thread",after.Address,"momentum",faction.Name))));
        }
    }
    private static string Points(double value)=>Math.Round(value,1,MidpointRounding.AwayFromZero).ToString("0.0",CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ 2. notable mission outcomes (the mission transaction)

    /// <summary>POLICY: the story group of a family (null: no outcome story, e.g. illegal, covert, Powerplay, courier and tourist work).</summary>
    internal static string? Group(string family)
    {
        if(family.Contains("Illegal",StringComparison.Ordinal)||family.Contains("Covert",StringComparison.Ordinal)||family.Contains("Smuggle",StringComparison.Ordinal)
            ||family.Contains("Heist",StringComparison.Ordinal)||family.Contains("Sabotage",StringComparison.Ordinal)||family.Contains("BLOPS",StringComparison.Ordinal)
            ||family.StartsWith("Power",StringComparison.Ordinal))return null;
        if(family.StartsWith("TW",StringComparison.Ordinal))return "thargoid";
        if(family is "HackMegaship" or "DisableMegaship")return "megaship";
        if(family.Contains("Massacre",StringComparison.Ordinal))return "massacre";
        if(family.Contains("Assassinat",StringComparison.Ordinal))return "assassination";
        if(family is "OnFootOnslaught" or "OnFootOnslaughtOffline" or "OnFootDefence" or "OnFootDefenceCanister")return "ground";
        // Evacuations and rescues only: ordinary passengers, tourists and VIPs are no news.
        if(family is "PassengerEvacuation" or "PassengerVIPCrisis"||family.StartsWith("Rescue",StringComparison.Ordinal))return "evacuation";
        if(family.StartsWith("Delivery",StringComparison.Ordinal)||family.StartsWith("Collect",StringComparison.Ordinal)||family.StartsWith("Mining",StringComparison.Ordinal)
            ||family.StartsWith("Altruism",StringComparison.Ordinal))return "delivery";
        return null;
    }
    /// <summary>POLICY: a completion is notable when its group's size or reward bar is met (credits as paid, before squadron and crew shares).</summary>
    internal static bool Notable(string group,long credits,int kills,int units)=>group switch
    {
        "megaship"=>true,
        "massacre"=>kills>=20||credits>=8_000_000,
        "thargoid"=>kills>=3||units>=50||credits>=5_000_000,
        "assassination" or "ground"=>credits>=3_000_000,
        "evacuation"=>units>=20||credits>=5_000_000,
        "delivery"=>units>=150||credits>=8_000_000,
        _=>false,
    };
    /// <summary>The outcome event of a turned-in mission, or null when it is not notable. The id is provisional (account and mission): <see cref="Publish"/> gives it its slot.</summary>
    internal static WorldEvent? Completed(string account,ulong missionId,NativeMissionOffer offer,string family,long credits,int kills,long now)
    {
        // Called inline in the turn-in: the news is derived and must never fail the action (an offer from an older ledger is read defensively).
        try{return Outcome(account,missionId,offer,family,credits,kills,now);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","news","world.event.hooks.failed","A mission outcome could not be written as news; the turn-in is unaffected.",exception:error);return null;}
    }
    private static WorldEvent? Outcome(string account,ulong missionId,NativeMissionOffer offer,string family,long credits,int kills,long now)
    {
        if(Group(family) is not {} group||offer.GiverSystem==0||offer.GiverName.Length==0)return null;
        var units=Math.Max(0,offer.CargoQuantity);var killed=Math.Max(kills,Math.Max(0,offer.KillCount));
        if(!Notable(group,credits,killed,units))return null;
        var system=offer.GiverSystem&FactionIdentity.SystemMask;
        var state=MarketModel.NormalizeState(offer.GiverState);
        return new(WorldEventLog.Id(WorldEventKinds.MissionOutcome,account,missionId),now,WorldEventKinds.MissionOutcome,system,[offer.GiverName],[],"",
            WorldEventLog.Payload(("faction",offer.GiverName),("group",group),("kills",killed>0?killed:null),("units",units>0?units:null),
                ("state",StateWord.TryGetValue(state,out var during)&&!during.Good?state:null),("voice",Voice(offer.GiverGovernment)),("thread",WorldEventLog.Id("thread",system,"outcome",offer.GiverName,group))));
    }

    // ------------------------------------------------------------------ 4. hooks for other modules (inert until a caller exists)

    /// <summary>
    /// A contract breach (a failed mission; an abandon publishes none) for the giver's Local News: the mission penalty (NativeMissionServices.Penalty) hands it
    /// to <see cref="INativeMissionWorld.News"/> for every failure of a mission call (client Fail, the expiry sweep of a mission call). It shares the outcome
    /// slots of its system and day.
    /// </summary>
    internal static WorldEvent? Breach(string account,ulong missionId,NativeMissionOffer offer,string family,long now)
    {
        if(offer.GiverSystem==0||offer.GiverName.Length==0)return null;
        var system=offer.GiverSystem&FactionIdentity.SystemMask;
        return new(WorldEventLog.Id(WorldEventKinds.MissionBreach,account,missionId),now,WorldEventKinds.MissionBreach,system,[offer.GiverName],[],"",
            WorldEventLog.Payload(("faction",offer.GiverName),("group",Group(family)??"contract"),("voice",Voice(offer.GiverGovernment)),("thread",WorldEventLog.Id("thread",system,"breach",offer.GiverName))));
    }
    /// <summary>The steps an intervention story knows (templates intervention.&lt;step&gt;).</summary>
    internal static readonly IReadOnlyList<string> InterventionSteps=["call","progress","resolved","failed","announced","arrived","abandoned"];
    /// <summary>
    /// One step of an intervention (docs: development) as a world event: <paramref name="intervention"/> is the caller's stable occurrence key (one
    /// thread per intervention, a later step supersedes the earlier one), <paramref name="step"/> one of <see cref="InterventionSteps"/>. Local News of
    /// <paramref name="system"/>; resolved, failed and arrived steps also reach GalNet when <paramref name="galnet"/>. Null for an unknown step.
    /// <para>A faction intervention (docs/factions/INTERVENTION-SPEC.md 6, steps announced, arrived, abandoned) names its <paramref name="target"/> system ({destination} in
    /// the story) and tells the same step in more than one system: an event with a target carries the system in its id, one without keeps the earlier id.</para>
    /// </summary>
    internal static WorldEvent? InterventionStep(string intervention,string step,ulong system,string faction,long time,bool galnet=false,ulong target=0)
    {
        if(!InterventionSteps.Contains(step)||intervention.Length==0||system==0||faction.Length==0||time<=0)return null;
        var address=system&FactionIdentity.SystemMask;
        var id=target==0?WorldEventLog.Id(WorldEventKinds.InterventionStep,intervention,step):WorldEventLog.Id(WorldEventKinds.InterventionStep,intervention,step,address);
        return new(id,time,WorldEventKinds.InterventionStep,address,[faction],[],"",
            WorldEventLog.Payload(("faction",faction),("step",step),("galnet",galnet?"1":null),("to",target==0?null:target&FactionIdentity.SystemMask),
                ("thread",WorldEventLog.Id("thread",address,"intervention",intervention))));
    }

    // ------------------------------------------------------------------ 3. faction states (derived per read)

    /// <summary>State codes with a story, the word for each (EN, RU) and its tone (true: good news for the faction).</summary>
    internal static readonly IReadOnlyDictionary<string,(string En,string Ru,bool Good)> StateWord=new Dictionary<string,(string,string,bool)>(StringComparer.Ordinal)
    {
        ["boom"]=("an economic boom","экономический бум",true),["investment"]=("a wave of investment","волна инвестиций",true),["civilliberty"]=("a period of civil liberty","период гражданских свобод",true),
        ["bust"]=("an economic bust","экономический спад",false),["famine"]=("famine","голод",false),["civilunrest"]=("civil unrest","гражданские беспорядки",false),
        ["lockdown"]=("a lockdown","режим изоляции",false),["outbreak"]=("an outbreak of disease","эпидемия",false),["infrastructurefailure"]=("an infrastructure failure","отказ инфраструктуры",false),
        ["drought"]=("a drought","засуха",false),["blight"]=("a crop blight","болезнь посевов",false),["naturaldisaster"]=("a natural disaster","стихийное бедствие",false),
        ["terroristattack"]=("a terrorist attack","теракт",false),["pirateattack"]=("a wave of pirate attacks","волна пиратских нападений",false),
    };
    /// <summary>The states the live impact layer starts from player work (they get their own stories; the rest only when witnessed at a controller).</summary>
    private static readonly HashSet<string> Caused=new(["boom","investment","civilliberty","bust","famine","civilunrest","lockdown"],StringComparer.Ordinal);
    /// <summary>Crises worth GalNet when player work caused them.</summary>
    private static readonly HashSet<string> Deep=new(["investment","famine","lockdown"],StringComparer.Ordinal);

    /// <summary>
    /// The state stories of one system for one Local News read: each faction's started or ended state in the live state phases, a state that player work started
    /// (<paramref name="system"/>'s faction impact record names it) with its own story, a witnessed crisis only at the controlling faction. Dated at the state's tick.
    /// </summary>
    internal static IReadOnlyList<WorldEvent> States(SystemEconomy system,IReadOnlyList<LiveStatePhase> phases,BgsOptions options)
    {
        var output=new List<WorldEvent>();
        foreach(var phase in phases)
        {
            if(phase.Phase is not("active" or "recovering")||!StateWord.TryGetValue(phase.Code,out var word))continue;
            var faction=system.Factions.FirstOrDefault(f=>f.Name==phase.Faction);
            var caused=Caused.Contains(phase.Code)&&faction?.Impact?.States?.Any(state=>state.Code==phase.Code)==true;
            if(!caused&&(phase.Faction!=system.ControllingFaction?.Name||word.Good))continue;
            // An ended good state is no news; an ended crisis is (an outcome).
            if(phase.Phase=="recovering"&&word.Good)continue;
            output.Add(State(system.Address,phase.Faction,phase.Code,phase.Phase=="active",phase.FromTick,caused,faction?.Government??"",options));
        }
        return output;
    }
    /// <summary>The GalNet state stories: deep crises and investments that player work started in a simulated system (<paramref name="hot"/>), while active.</summary>
    internal static IReadOnlyList<WorldEvent> GalnetStates(IEnumerable<(ulong Address,string Faction,string Government,BgsHotState State)> hot,long now,BgsOptions options)
    {
        var output=new List<WorldEvent>();
        foreach(var (address,faction,government,state) in hot)
        {
            if(!Deep.Contains(state.Code))continue;
            var tick=BgsModel.TickOf(address,now,options);
            if(tick<state.Active||tick>=state.Ended)continue;
            output.Add(State(address,faction,state.Code,true,state.Active,true,government,options,galnet:true));
        }
        return output;
    }
    private static WorldEvent State(ulong address,string faction,string code,bool started,long tick,bool caused,string government,BgsOptions options,bool galnet=false)
    {
        var kind=started?WorldEventKinds.StateStarted:WorldEventKinds.StateEnded;
        var time=Math.Max(1,BgsModel.TickUnix(address,tick,options));
        return new(WorldEventLog.Id(kind,address,faction,code,tick),time,kind,address,[faction],[],"",
            WorldEventLog.Payload(("faction",faction),("code",code),("caused",caused?"1":null),("gn",galnet?"1":null),("voice",Voice(government)),
                ("thread",WorldEventLog.Id("thread",address,"state",faction,code))));
    }

    // ------------------------------------------------------------------ voice and story keys

    /// <summary>The government voice of a faction (corp, dem, auth, anarchy; "" none), from the pack's government text or token.</summary>
    internal static string Voice(string? government)
    {
        var text=(government??"").ToLowerInvariant();
        if(text.Contains("corporate",StringComparison.Ordinal))return "corp";
        if(text.Contains("democracy",StringComparison.Ordinal)||text.Contains("confederacy",StringComparison.Ordinal)||text.Contains("cooperative",StringComparison.Ordinal)
            ||text.Contains("communism",StringComparison.Ordinal))return "dem";
        if(text.Contains("dictatorship",StringComparison.Ordinal)||text.Contains("patronage",StringComparison.Ordinal)||text.Contains("feudal",StringComparison.Ordinal)
            ||text.Contains("theocracy",StringComparison.Ordinal)||text.Contains("prison",StringComparison.Ordinal))return "auth";
        return text.Contains("anarchy",StringComparison.Ordinal)?"anarchy":"";
    }
    /// <summary>The template key of a hook event (null: not a hook kind).</summary>
    internal static string? Key(WorldEvent item)=>item.Kind switch
    {
        WorldEventKinds.FactionMomentum=>"momentum."+(item.Value("dir")=="down"?"down":"up")+(item.Value("big")=="1"?".big":""),
        WorldEventKinds.MissionOutcome=>"outcome."+item.Value("group"),
        WorldEventKinds.MissionBreach=>"breach",
        WorldEventKinds.InterventionStep=>"intervention."+item.Value("step")+(item.Value("galnet")=="1"&&item.Value("step") is "resolved" or "failed" or "arrived"?".big":""),
        WorldEventKinds.StateStarted=>item.Value("caused")=="1"?"state."+item.Value("code"):"state.crisis",
        WorldEventKinds.StateEnded=>"state.ended",
        _=>null,
    };
    /// <summary>The values hook templates read beyond the shared ones (faction, system): points, share, the state word, the voice sentence.</summary>
    internal static void Values(WorldEvent item,bool russian,Dictionary<string,string> values)
    {
        if(!WorldEventKinds.Hook(item.Kind))return;
        foreach(var key in new[]{"pp","share"})
            if(item.Value(key) is {Length:>0} number)values[key]=russian?number.Replace('.',','):number;
        foreach(var key in new[]{"kills","units"})if(item.Value(key) is {Length:>0} count)values[key]=count;
        var code=item.Value(item.Kind==WorldEventKinds.MissionOutcome?"state":"code");
        if(StateWord.TryGetValue(code,out var word))values["what"]=russian?word.Ru:word.En;
        values["stateSentence"]=item.Kind==WorldEventKinds.MissionOutcome&&StateWord.TryGetValue(code,out var during)
            ?russian?$" Груз пришёл вовремя - в системе {values.GetValueOrDefault("system","")} сейчас {during.Ru}.":$" The cargo arrives as {values.GetValueOrDefault("system","the system")} faces {during.En}.":"";
        var good=item.Kind switch
        {
            WorldEventKinds.FactionMomentum=>item.Value("dir")!="down",
            WorldEventKinds.MissionBreach=>false,
            WorldEventKinds.StateStarted=>StateWord.TryGetValue(item.Value("code"),out var tone)&&tone.Good,
            _=>true,
        };
        var faction=values.GetValueOrDefault("faction","");
        values["voiceSentence"]=faction.Length==0?"":VoiceSentence(item.Value("voice"),good,russian,faction);
    }
    private static string VoiceSentence(string voice,bool good,bool russian,string faction)=>(voice,good,russian) switch
    {
        ("corp",true,false)=>$" The board of {faction} has promised shareholders a larger dividend.",
        ("corp",false,false)=>$" Analysts expect the board of {faction} to announce cost cuts.",
        ("dem",true,false)=>$" Elected officials of {faction} credit the result to public support.",
        ("dem",false,false)=>$" Opposition voices within {faction} are demanding answers.",
        ("auth",true,false)=>$" Officials of {faction} call it proof that order brings prosperity.",
        ("auth",false,false)=>$" Officials of {faction} blame outside agitators.",
        ("anarchy",true,false)=>$" Nobody in {faction} admits to having planned it.",
        ("anarchy",false,false)=>$" Nobody in {faction} has claimed responsibility.",
        ("corp",true,true)=>$" Совет директоров фракции {faction} пообещал акционерам повышенные дивиденды.",
        ("corp",false,true)=>$" Аналитики ждут, что совет директоров фракции {faction} объявит о сокращении расходов.",
        ("dem",true,true)=>$" Выборные представители фракции {faction} благодарят избирателей за поддержку.",
        ("dem",false,true)=>$" Оппозиция внутри фракции {faction} требует объяснений.",
        ("auth",true,true)=>$" Официальные лица фракции {faction} называют это доказательством того, что порядок приносит процветание.",
        ("auth",false,true)=>$" Официальные лица фракции {faction} винят во всём внешних подстрекателей.",
        ("anarchy",true,true)=>$" Во фракции {faction} никто не признаётся, что это было задумано.",
        ("anarchy",false,true)=>$" Во фракции {faction} никто не взял на себя ответственность.",
        _=>"",
    };

    // ------------------------------------------------------------------ templates (title, text pairs; no '$' ':' ';', no names of commanders)

    /// <summary>The hook templates: priority, Local, GalNet, English and Russian phrasings. Every hook priority is at most <see cref="MaximumPriority"/>, strictly below
    /// every war, election, goal and controller story (the lowest, election.pending, is 4), so hook news never displaces one; among hooks outcomes, ends and big
    /// swings (3) rank above starts and momentum (2), and a witnessed crisis (1) last.</summary>
    internal const int MaximumPriority=3;
    internal static readonly IReadOnlyDictionary<string,(int Priority,string Image,bool Local,bool Galnet,string[] En,string[] Ru)> Templates=
        new Dictionary<string,(int,string,bool,bool,string[],string[])>(StringComparer.Ordinal)
    {
        ["momentum.up"]=(2,"NewsImageStation",true,false,
        [
            "{faction} Gains Support in {system}","A series of contracts completed by independent pilots has strengthened {faction} in {system}. Its influence rose by {pp} points to {share} percent.{voiceSentence}",
            "Contracts Pay Off for {faction}","Work done for {faction} by independent pilots is showing results. The faction now holds {share} percent of the influence in {system}.{voiceSentence}",
            "{faction} on the Rise","Observers in {system} note growing support for {faction} after a run of successful contracts, a gain of {pp} points in one day.{voiceSentence}",
        ],
        [
            "Фракция {faction} набирает поддержку в системе {system}","Серия контрактов, выполненных независимыми пилотами, укрепила фракцию {faction} в системе {system}. Её влияние выросло на {pp} пункта, до {share}%.{voiceSentence}",
            "Контракты принесли плоды фракции {faction}","Работа независимых пилотов на фракцию {faction} даёт результат. Теперь у фракции {share}% влияния в системе {system}.{voiceSentence}",
            "Фракция {faction} на подъёме","Наблюдатели в системе {system} отмечают рост поддержки фракции {faction} после череды успешных контрактов - плюс {pp} пункта за сутки.{voiceSentence}",
        ]),
        ["momentum.down"]=(2,"NewsImageStation",true,false,
        [
            "{faction} Loses Ground in {system}","Failed and hostile contracts have cost {faction} support in {system}. Its influence fell by {pp} points to {share} percent.{voiceSentence}",
            "Setback for {faction}","Independent pilots working against {faction} have weakened its position in {system}. The faction now holds {share} percent of the influence.{voiceSentence}",
            "{faction} Under Strain","Support for {faction} in {system} dropped by {pp} points in a single day after a string of contracts went against it.{voiceSentence}",
        ],
        [
            "Фракция {faction} теряет позиции в системе {system}","Сорванные и враждебные контракты стоили фракции {faction} поддержки в системе {system}. Её влияние упало на {pp} пункта, до {share}%.{voiceSentence}",
            "Неудача фракции {faction}","Независимые пилоты, работающие против фракции {faction}, ослабили её позиции в системе {system}. Теперь у фракции {share}% влияния.{voiceSentence}",
            "Фракция {faction} под давлением","За одни сутки поддержка фракции {faction} в системе {system} упала на {pp} пункта после череды неудачных для неё контрактов.{voiceSentence}",
        ]),
        ["momentum.up.big"]=(3,"NewsImageCoriolisGasGiantSunrise",true,true,
        [
            "Surge of Support for {faction}","{faction} gained {pp} points of influence in {system} in a single day, carried by contracts from independent pilots. It now holds {share} percent.{voiceSentence}",
            "{faction} Sweeps {system}","A wave of completed contracts has transformed the standing of {faction} in {system}, which now holds {share} percent of the influence.{voiceSentence}",
            "Dramatic Gains in {system}","Analysts call the rise of {faction} in {system} one of the sharpest this season, {pp} points in a day.{voiceSentence}",
        ],
        [
            "Взлёт поддержки фракции {faction}","За одни сутки фракция {faction} прибавила {pp} пункта влияния в системе {system} благодаря контрактам независимых пилотов. Теперь у неё {share}%.{voiceSentence}",
            "Фракция {faction} укрепляется в системе {system}","Волна выполненных контрактов изменила положение фракции {faction} в системе {system} - теперь у неё {share}% влияния.{voiceSentence}",
            "Резкий рост в системе {system}","Аналитики называют подъём фракции {faction} в системе {system} одним из самых резких в этом сезоне - {pp} пункта за сутки.{voiceSentence}",
        ]),
        ["momentum.down.big"]=(3,"NewsImageWar",true,true,
        [
            "Collapse of Support for {faction}","{faction} lost {pp} points of influence in {system} in a single day as contracts turned against it. It now holds {share} percent.{voiceSentence}",
            "{faction} Reels in {system}","A run of hostile and failed contracts has left {faction} badly weakened in {system}, down to {share} percent of the influence.{voiceSentence}",
            "Sharp Decline in {system}","Analysts are watching the fall of {faction} in {system}, {pp} points in one day.{voiceSentence}",
        ],
        [
            "Обвал поддержки фракции {faction}","За одни сутки фракция {faction} потеряла {pp} пункта влияния в системе {system} - контракты обернулись против неё. Теперь у неё {share}%.{voiceSentence}",
            "Фракция {faction} пошатнулась в системе {system}","Череда враждебных и сорванных контрактов сильно ослабила фракцию {faction} в системе {system} - у неё осталось {share}% влияния.{voiceSentence}",
            "Резкое падение в системе {system}","Аналитики следят за падением фракции {faction} в системе {system} - минус {pp} пункта за сутки.{voiceSentence}",
        ]),
        ["outcome.massacre"]=(3,"NewsImageWar",true,false,
        [
            "Pirate Threat Broken in {system}","{faction} reports that an independent pilot destroyed {kills} hostile ships under contract. Traffic lanes in {system} are safer tonight.{voiceSentence}",
            "Bounty Contract Completed","A pilot working for {faction} has finished a contract to clear {kills} hostile ships from {system}.{voiceSentence}",
            "Hostiles Cleared from {system}","Security officials of {faction} thank an independent pilot who cleared a nest of hostile ships around {system}.{voiceSentence}",
        ],
        [
            "Угроза пиратов в системе {system} устранена","Фракция {faction} сообщает, что независимый пилот по контракту уничтожил {kills} враждебных кораблей. Трассы системы {system} стали безопаснее.{voiceSentence}",
            "Боевой контракт выполнен","Пилот, работавший на фракцию {faction}, завершил контракт на уничтожение враждебных кораблей в системе {system} - всего {kills}.{voiceSentence}",
            "Система {system} очищена от врагов","Служба безопасности фракции {faction} благодарит независимого пилота, разгромившего врагов у системы {system}.{voiceSentence}",
        ]),
        ["outcome.assassination"]=(3,"NewsImageWar",true,false,
        [
            "Wanted Target Eliminated","{faction} confirms that a notorious target has been eliminated by an independent pilot near {system}.{voiceSentence}",
            "Contract Closed in {system}","A high-value contract issued by {faction} has been completed. Its target will trouble {system} no more.{voiceSentence}",
            "Justice Served for {faction}","An independent pilot has tracked down and destroyed a target named by {faction} in {system}.{voiceSentence}",
        ],
        [
            "Разыскиваемая цель уничтожена","Фракция {faction} подтверждает, что независимый пилот уничтожил опасную цель у системы {system}.{voiceSentence}",
            "Контракт в системе {system} закрыт","Дорогой контракт фракции {faction} выполнен. Его цель больше не потревожит систему {system}.{voiceSentence}",
            "Возмездие для фракции {faction}","Независимый пилот выследил и уничтожил цель, названную фракцией {faction} в системе {system}.{voiceSentence}",
        ]),
        ["outcome.megaship"]=(3,"NewsImageAnacondaMKII",true,false,
        [
            "Megaship Operation in {system}","Sources close to {faction} say an independent pilot carried out a daring operation against a megaship in {system}.{voiceSentence}",
            "Megaship Systems Compromised","A megaship near {system} has had its systems breached by a pilot under contract to {faction}.{voiceSentence}",
            "Bold Strike on a Megaship","{faction} is said to be pleased with the work of a pilot who targeted a megaship in {system}.{voiceSentence}",
        ],
        [
            "Операция против мегакорабля в системе {system}","Источники, близкие к фракции {faction}, сообщают о дерзкой операции независимого пилота против мегакорабля в системе {system}.{voiceSentence}",
            "Системы мегакорабля взломаны","Пилот по контракту фракции {faction} проник в системы мегакорабля у системы {system}.{voiceSentence}",
            "Дерзкий удар по мегакораблю","Говорят, фракция {faction} довольна работой пилота, атаковавшего мегакорабль в системе {system}.{voiceSentence}",
        ]),
        ["outcome.delivery"]=(3,"NewsImageStation",true,false,
        [
            "Large Shipment Reaches {system}","An independent pilot has delivered {units} tons of goods for {faction}.{stateSentence}{voiceSentence}",
            "Supply Run Completed for {faction}","Stations of {faction} in {system} report a major delivery of {units} tons.{stateSentence}{voiceSentence}",
            "Cargo Contract Fulfilled","{faction} has received a large cargo from a single independent hauler in {system}.{stateSentence}{voiceSentence}",
        ],
        [
            "Крупная партия груза прибыла в систему {system}","Независимый пилот доставил для фракции {faction} {units} т груза.{stateSentence}{voiceSentence}",
            "Рейс снабжения для фракции {faction} завершён","Станции фракции {faction} в системе {system} сообщают о крупной поставке - {units} т.{stateSentence}{voiceSentence}",
            "Грузовой контракт выполнен","Фракция {faction} получила крупную партию груза от одного независимого перевозчика в системе {system}.{stateSentence}{voiceSentence}",
        ]),
        ["outcome.evacuation"]=(3,"NewsImageStation",true,false,
        [
            "Passengers Brought to Safety","An independent pilot has completed a passenger contract for {faction} in {system}.{voiceSentence}",
            "Rescue Flight Completes","{faction} thanks the crew of an independent ship that carried people out of danger near {system}.{voiceSentence}",
            "Safe Passage from {system}","A large passenger contract issued by {faction} has been fulfilled without loss.{voiceSentence}",
        ],
        [
            "Пассажиры в безопасности","Независимый пилот выполнил пассажирский контракт фракции {faction} в системе {system}.{voiceSentence}",
            "Спасательный рейс завершён","Фракция {faction} благодарит экипаж независимого корабля, вывезшего людей из опасной зоны у системы {system}.{voiceSentence}",
            "Безопасный путь из системы {system}","Крупный пассажирский контракт фракции {faction} выполнен без потерь.{voiceSentence}",
        ]),
        ["outcome.ground"]=(3,"NewsImageWar",true,false,
        [
            "Ground Operation Succeeds in {system}","An independent operative has completed a dangerous ground contract for {faction} in {system}.{voiceSentence}",
            "Settlement Secured","{faction} reports that a hired operative cleared a hostile settlement in {system}.{voiceSentence}",
            "Boots on the Ground for {faction}","A ground assault contracted by {faction} in {system} has ended in success.{voiceSentence}",
        ],
        [
            "Наземная операция в системе {system} удалась","Независимый боец выполнил опасный наземный контракт фракции {faction} в системе {system}.{voiceSentence}",
            "Поселение под контролем","Фракция {faction} сообщает, что нанятый боец зачистил враждебное поселение в системе {system}.{voiceSentence}",
            "Наземный успех фракции {faction}","Наземный штурм по контракту фракции {faction} в системе {system} завершился успешно.{voiceSentence}",
        ]),
        ["outcome.thargoid"]=(3,"NewsImageWar",true,false,
        [
            "Anti-Xeno Contract Completed","An independent pilot has completed a contract against the Thargoid threat for {faction} in {system}.{voiceSentence}",
            "Help Arrives in {system}","{faction} thanks an independent pilot for vital work in the fight against the Thargoids.{voiceSentence}",
            "{system} Fights Back","A war contract issued by {faction} has been completed, a small victory in the struggle against the Thargoids.{voiceSentence}",
        ],
        [
            "Контракт против таргоидов выполнен","Независимый пилот выполнил для фракции {faction} контракт против угрозы таргоидов в системе {system}.{voiceSentence}",
            "Помощь пришла в систему {system}","Фракция {faction} благодарит независимого пилота за важную работу в войне с таргоидами.{voiceSentence}",
            "Система {system} даёт отпор","Военный контракт фракции {faction} выполнен - небольшая победа в борьбе с таргоидами.{voiceSentence}",
        ]),
        ["breach"]=(2,"NewsImageStation",true,false,
        [
            "Contract Broken in {system}","{faction} reports that a contract it issued in {system} has not been honoured.{voiceSentence}",
            "{faction} Left Waiting","A pilot hired by {faction} has failed to deliver on an agreed contract.{voiceSentence}",
            "Broken Promise for {faction}","Officials of {faction} in {system} complain that contracted work was abandoned.{voiceSentence}",
        ],
        [
            "Контракт в системе {system} сорван","Фракция {faction} сообщает, что выданный ею контракт в системе {system} не выполнен.{voiceSentence}",
            "Фракция {faction} осталась ни с чем","Пилот, нанятый фракцией {faction}, не выполнил согласованный контракт.{voiceSentence}",
            "Нарушенное обещание","Представители фракции {faction} в системе {system} жалуются, что заказанная работа брошена.{voiceSentence}",
        ]),
        ["intervention.call"]=(2,"NewsImageStation",true,false,
        [
            "{faction} Calls for Help","{faction} is asking independent pilots for help in {system}.",
            "Appeal from {faction}","Stations in {system} carry an urgent appeal from {faction} for pilots willing to act.",
            "Pilots Wanted in {system}","{faction} has put out a call for capable pilots in {system}.",
        ],
        [
            "Фракция {faction} просит помощи","Фракция {faction} просит независимых пилотов о помощи в системе {system}.",
            "Обращение фракции {faction}","Станции системы {system} передают срочное обращение фракции {faction} к пилотам.",
            "В системе {system} нужны пилоты","Фракция {faction} ищет опытных пилотов в системе {system}.",
        ]),
        ["intervention.progress"]=(2,"NewsImageStation",true,false,
        [
            "Progress Reported in {system}","{faction} reports progress in {system} thanks to independent pilots.",
            "Work Goes On in {system}","Pilots answering the call of {faction} are making headway in {system}.",
            "{faction} Sees Results","The effort led by {faction} in {system} is moving forward.",
        ],
        [
            "Успехи в системе {system}","Фракция {faction} сообщает об успехах в системе {system} благодаря независимым пилотам.",
            "Работа в системе {system} продолжается","Пилоты, откликнувшиеся на призыв фракции {faction}, продвигаются в системе {system}.",
            "Фракция {faction} видит результаты","Операция фракции {faction} в системе {system} идёт вперёд.",
        ]),
        ["intervention.resolved"]=(3,"NewsImageCoriolisGasGiantSunrise",true,false,
        [
            "Success for {faction} in {system}","{faction} declares its effort in {system} a success and thanks every pilot who took part.",
            "{system} Breathes Again","The crisis {faction} faced in {system} is over.",
            "Mission Accomplished in {system}","{faction} reports that its goals in {system} have been met.",
        ],
        [
            "Успех фракции {faction} в системе {system}","Фракция {faction} объявила свою операцию в системе {system} успешной и благодарит всех пилотов.",
            "Система {system} вздохнула свободно","Кризис, с которым столкнулась фракция {faction} в системе {system}, позади.",
            "Задача в системе {system} выполнена","Фракция {faction} сообщает, что её цели в системе {system} достигнуты.",
        ]),
        ["intervention.failed"]=(3,"NewsImageWar",true,false,
        [
            "Effort Fails in {system}","The effort of {faction} in {system} has failed.",
            "Bad News for {faction}","{faction} admits that it could not reach its goals in {system}.",
            "{system} Left to Its Fate","Without enough help, {faction} has given up its effort in {system}.",
        ],
        [
            "Провал в системе {system}","Операция фракции {faction} в системе {system} провалилась.",
            "Плохие новости для фракции {faction}","Фракция {faction} признаёт, что не смогла достичь своих целей в системе {system}.",
            "Система {system} предоставлена своей судьбе","Не получив достаточной помощи, фракция {faction} свернула операцию в системе {system}.",
        ]),
        ["intervention.resolved.big"]=(3,"NewsImageCoriolisGasGiantSunrise",true,true,
        [
            "Success for {faction} in {system}","{faction} declares its effort in {system} a success and thanks every pilot who took part.",
            "{system} Breathes Again","The crisis {faction} faced in {system} is over, thanks to independent pilots.",
            "Mission Accomplished in {system}","{faction} reports that its goals in {system} have been met.",
        ],
        [
            "Успех фракции {faction} в системе {system}","Фракция {faction} объявила свою операцию в системе {system} успешной и благодарит всех пилотов.",
            "Система {system} вздохнула свободно","Кризис, с которым столкнулась фракция {faction} в системе {system}, позади - благодаря независимым пилотам.",
            "Задача в системе {system} выполнена","Фракция {faction} сообщает, что её цели в системе {system} достигнуты.",
        ]),
        ["intervention.failed.big"]=(3,"NewsImageWar",true,true,
        [
            "Effort Fails in {system}","The effort of {faction} in {system} has failed.",
            "Bad News for {faction}","{faction} admits that it could not reach its goals in {system}.",
            "{system} Left to Its Fate","Without enough help, {faction} has given up its effort in {system}.",
        ],
        [
            "Провал в системе {system}","Операция фракции {faction} в системе {system} провалилась.",
            "Плохие новости для фракции {faction}","Фракция {faction} признаёт, что не смогла достичь своих целей в системе {system}.",
            "Система {system} предоставлена своей судьбе","Не получив достаточной помощи, фракция {faction} свернула операцию в системе {system}.",
        ]),
        // Faction interventions (docs/factions/INTERVENTION-SPEC.md 6): a faction a commander sends into a chosen system ({destination}); no commander is named.
        ["intervention.announced"]=(2,"NewsImage_fleetcarriers1",true,false,
        [
            "{faction} Eyes {destination}","Agents of {faction} are preparing to expand into {destination}.",
            "Expansion Plans for {faction}","{faction} has announced that it intends to establish a presence in {destination}.",
            "{faction} Looks to {destination}","Pilots report that {faction} is gathering support for a move into {destination}.",
        ],
        [
            "Фракция {faction} присматривается к системе {destination}","Агенты фракции {faction} готовят экспансию в систему {destination}.",
            "Планы экспансии фракции {faction}","Фракция {faction} объявила, что намерена закрепиться в системе {destination}.",
            "Фракция {faction} смотрит на {destination}","Пилоты сообщают, что фракция {faction} собирает поддержку для перехода в систему {destination}.",
        ]),
        ["intervention.arrived"]=(3,"NewsImage_fleetcarriers1",true,false,
        [
            "{faction} Arrives in {destination}","{faction} has established a presence in {destination} with the help of independent pilots.",
            "New Faction in {destination}","{faction} has opened offices in {destination}.",
            "{faction} Expands to {destination}","The expansion of {faction} into {destination} is complete.",
        ],
        [
            "Фракция {faction} пришла в систему {destination}","Фракция {faction} закрепилась в системе {destination} при поддержке независимых пилотов.",
            "Новая фракция в системе {destination}","Фракция {faction} открыла представительства в системе {destination}.",
            "Экспансия фракции {faction} в систему {destination}","Экспансия фракции {faction} в систему {destination} завершена.",
        ]),
        ["intervention.arrived.big"]=(3,"NewsImage_fleetcarriers1",true,true,
        [
            "{faction} Arrives in {destination}","{faction} has established a presence in {destination} with the help of independent pilots.",
            "New Faction in {destination}","{faction} has opened offices in {destination} after a campaign backed by independent pilots.",
            "{faction} Expands to {destination}","The expansion of {faction} into {destination} is complete.",
        ],
        [
            "Фракция {faction} пришла в систему {destination}","Фракция {faction} закрепилась в системе {destination} при поддержке независимых пилотов.",
            "Новая фракция в системе {destination}","Фракция {faction} открыла представительства в системе {destination} после кампании, которую поддержали независимые пилоты.",
            "Экспансия фракции {faction} в систему {destination}","Экспансия фракции {faction} в систему {destination} завершена.",
        ]),
        ["intervention.abandoned"]=(3,"NewsImageStation",true,false,
        [
            "{faction} Abandons Its Plans for {destination}","{faction} has given up its attempt to expand into {destination}.",
            "No Expansion into {destination}","The planned move of {faction} into {destination} will not go ahead.",
            "Setback for {faction}","{faction} has called off its expansion into {destination}.",
        ],
        [
            "Фракция {faction} отказалась от планов на систему {destination}","Фракция {faction} прекратила попытку экспансии в систему {destination}.",
            "Экспансии в систему {destination} не будет","Запланированный переход фракции {faction} в систему {destination} не состоится.",
            "Неудача фракции {faction}","Фракция {faction} отменила экспансию в систему {destination}.",
        ]),
        ["state.boom"]=(2,"NewsImageCoriolisGasGiantSunrise",true,false,
        [
            "Boom Times in {system}","Steady contract work by independent pilots has pushed the economy of {faction} in {system} into a boom.{voiceSentence}",
            "{system} Prospers","Trade is flourishing under {faction} in {system} after weeks of busy contract boards.{voiceSentence}",
            "Economic Boom for {faction}","Markets in {system} are buoyant as {faction} enters a boom.{voiceSentence}",
        ],
        [
            "Бум в системе {system}","Постоянная работа независимых пилотов по контрактам вывела экономику фракции {faction} в системе {system} в состояние бума.{voiceSentence}",
            "Процветание в системе {system}","После недель оживлённой работы по контрактам торговля фракции {faction} в системе {system} процветает.{voiceSentence}",
            "Экономический бум фракции {faction}","Рынки системы {system} на подъёме - у фракции {faction} начался бум.{voiceSentence}",
        ]),
        ["state.investment"]=(3,"NewsImageCoriolisGasGiantSunrise",true,true,
        [
            "Investors Flock to {system}","A long run of successful contracts has made {faction} the target of a wave of investment in {system}.{voiceSentence}",
            "Investment Pours into {system}","Investors are backing {faction} in {system} after its sustained boom.{voiceSentence}",
            "{faction} Attracts Capital","New money is arriving in {system} as {faction} enjoys a wave of investment.{voiceSentence}",
        ],
        [
            "Инвесторы спешат в систему {system}","Долгая серия успешных контрактов сделала фракцию {faction} в системе {system} целью волны инвестиций.{voiceSentence}",
            "Инвестиции текут в систему {system}","После затяжного бума инвесторы вкладываются во фракцию {faction} в системе {system}.{voiceSentence}",
            "Фракция {faction} привлекает капитал","В систему {system} приходят новые деньги - у фракции {faction} волна инвестиций.{voiceSentence}",
        ]),
        ["state.civilliberty"]=(2,"NewsImageCoriolisGasGiantSunrise",true,false,
        [
            "Freedom Blooms in {system}","With the space lanes safer than in years, {faction} has eased restrictions in {system}.{voiceSentence}",
            "Civil Liberty in {system}","Residents under {faction} in {system} enjoy new freedoms after a long run of security contracts.{voiceSentence}",
            "{system} Relaxes","Patrols are thinner and checkpoints fewer as {faction} declares a period of civil liberty.{voiceSentence}",
        ],
        [
            "Свобода в системе {system}","Трассы безопаснее, чем когда-либо за последние годы, и фракция {faction} смягчила ограничения в системе {system}.{voiceSentence}",
            "Гражданские свободы в системе {system}","После долгой серии контрактов на безопасность жители системы {system} под властью фракции {faction} получили новые свободы.{voiceSentence}",
            "Система {system} расслабилась","Патрулей меньше, постов меньше - фракция {faction} объявила период гражданских свобод.{voiceSentence}",
        ]),
        ["state.bust"]=(2,"NewsImageStation",true,false,
        [
            "Bust in {system}","Contracts working against {faction} have tipped its economy in {system} into a bust.{voiceSentence}",
            "Hard Times for {faction}","Markets under {faction} in {system} are slumping after a run of damaging contracts.{voiceSentence}",
            "{system} Economy Falters","Traders report falling demand in {system} as {faction} enters an economic bust.{voiceSentence}",
        ],
        [
            "Спад в системе {system}","Контракты против фракции {faction} обрушили её экономику в системе {system} в спад.{voiceSentence}",
            "Тяжёлые времена для фракции {faction}","Рынки фракции {faction} в системе {system} падают после череды вредящих ей контрактов.{voiceSentence}",
            "Экономика системы {system} буксует","Торговцы сообщают о падении спроса в системе {system} - у фракции {faction} экономический спад.{voiceSentence}",
        ]),
        ["state.famine"]=(3,"NewsImageStation",true,true,
        [
            "Famine Strikes {system}","After a long economic decline, the people under {faction} in {system} face famine. Food deliveries are urgently needed.{voiceSentence}",
            "Hunger in {system}","Food stocks under {faction} in {system} have run out. Aid convoys are being organised.{voiceSentence}",
            "{system} Starves","Famine has gripped {system}. {faction} is appealing for haulers to bring food.{voiceSentence}",
        ],
        [
            "Голод в системе {system}","После долгого экономического спада жителям системы {system} под властью фракции {faction} грозит голод. Срочно нужны поставки продовольствия.{voiceSentence}",
            "Голод в системе {system}","Запасы продовольствия фракции {faction} в системе {system} закончились. Формируются конвои с помощью.{voiceSentence}",
            "Система {system} голодает","Систему {system} охватил голод. Фракция {faction} просит перевозчиков доставить продовольствие.{voiceSentence}",
        ]),
        ["state.civilunrest"]=(2,"NewsImageWar",true,false,
        [
            "Unrest in {system}","Rising lawlessness has sparked civil unrest under {faction} in {system}.{voiceSentence}",
            "Streets Restless in {system}","Protests and clashes are reported at stations of {faction} in {system}.{voiceSentence}",
            "{faction} Faces Unrest","Security in {system} has slipped and residents under {faction} are taking to the concourses.{voiceSentence}",
        ],
        [
            "Беспорядки в системе {system}","Рост беззакония вызвал гражданские беспорядки на территории фракции {faction} в системе {system}.{voiceSentence}",
            "Неспокойно в системе {system}","На станциях фракции {faction} в системе {system} сообщают о протестах и стычках.{voiceSentence}",
            "Фракция {faction} столкнулась с беспорядками","Безопасность в системе {system} ослабла, и жители под властью фракции {faction} вышли на улицы.{voiceSentence}",
        ]),
        ["state.lockdown"]=(3,"NewsImageWar",true,true,
        [
            "Lockdown in {system}","After a collapse of security, {faction} has placed {system} under lockdown.{voiceSentence}",
            "{system} Sealed Off","Stations of {faction} in {system} are under lockdown. Expect checks and closed services.{voiceSentence}",
            "{faction} Imposes Lockdown","Citing spiralling crime, {faction} has locked down its stations in {system}.{voiceSentence}",
        ],
        [
            "Режим изоляции в системе {system}","После обвала безопасности фракция {faction} ввела в системе {system} режим изоляции.{voiceSentence}",
            "Система {system} закрыта","Станции фракции {faction} в системе {system} в режиме изоляции. Ожидайте проверок и закрытых служб.{voiceSentence}",
            "Фракция {faction} вводит изоляцию","Ссылаясь на рост преступности, фракция {faction} закрыла свои станции в системе {system}.{voiceSentence}",
        ]),
        ["state.crisis"]=(1,"NewsImageStation",true,false,
        [
            "Crisis in {system}","{faction}, the controlling faction of {system}, is dealing with {what}.",
            "{system} Struggles","Authorities of {faction} in {system} report {what}. Pilots who can help are welcome.",
            "Hard News from {system}","Residents of {system} face {what}. {faction} has asked for patience.",
        ],
        [
            "Кризис в системе {system}","Фракция {faction}, контролирующая систему {system}, столкнулась с бедой - {what}.",
            "Система {system} в трудном положении","Власти фракции {faction} в системе {system} сообщают - {what}. Пилотам, готовым помочь, здесь рады.",
            "Тревожные вести из системы {system}","Жители системы {system} переживают тяжёлое время - {what}. Фракция {faction} просит потерпеть.",
        ]),
        ["state.ended"]=(3,"NewsImageCoriolisGasGiantSunrise",true,false,
        [
            "{system} Recovers","{faction} reports that {what} in {system} is over. Recovery has begun.",
            "Relief in {system}","The worst has passed for {faction} in {system}, where {what} has come to an end.",
            "Better Days for {faction}","With {what} behind it, {faction} is rebuilding in {system}.",
        ],
        [
            "Система {system} восстанавливается","Фракция {faction} сообщает, что в системе {system} закончилась беда - {what}. Началось восстановление.",
            "Облегчение в системе {system}","Худшее позади - фракция {faction} в системе {system} справилась с бедой ({what}).",
            "Лучшие дни для фракции {faction}","Пережив тяжёлое время ({what}), фракция {faction} восстанавливается в системе {system}.",
        ]),
    };
}
