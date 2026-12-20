using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's mission guide (owner request 2026-11-21: on foot the game shows no mission panel, and with many missions it is unclear what to do).
/// For one active mission: the current task (one line), the steps with their state, the game's own panel text for the current state (the brief), hints
/// and the conditions that fail it. Server-built from the mission data, never from the client's journal.
/// <para>DERIVED, not hand-written per family: every family's state machine is its objective table (<see cref="NativeMissionFamily.Objectives"/>).
/// A state's role comes from its objective classes (<see cref="RoleOf"/>): the failure panel means failed; a turn-in (VisitStation /
/// MissionGiverConversation TurnIn) the hand-in, unless the state also holds work that leads to a hand-in state (collect: source the goods first);
/// a work class (kills, the target, an item or cargo check, a job event, a beacon) the job; a settlement or POI distance the trip there when work
/// lies ahead, else leaving the area; a state with none of these (an instant step, a briefing timer, an inbox message) takes the role of the
/// state its progress leads to. The steps are the roles the family's states take, in trip order; the counters (kills, depot units, sightseeing
/// stops) refine them. The fail conditions come from the same table (death, the target escaping, a cargo scan, a war system, a job event, leaving
/// the area, the time limit). A new family is covered without an entry here.</para>
/// <para>The hint catalogue (<see cref="Kind"/>, <see cref="Step"/>, <see cref="Hints"/>) is the one place for the texts: the step and hint wording
/// per job kind, in the request's language (TerminalLanguage, Russian and English; lt/et through the catalogue). The brief is the client's own text
/// (<see cref="TerminalMissionTexts"/>): the description key of the current state's panel objective, as the game would show it, else the
/// template's description.</para>
/// </summary>
internal static class TerminalMissionGuide
{
    internal enum Role{Travel,Work,Leave,HandIn,Failed}
    /// <summary>A step of the guide: the roles plus the cargo-depot steps (pick up at the depot, deliver to the depot).</summary>
    internal enum StepId{Travel,Pickup,Work,Deliver,Leave,HandIn}
    /// <summary>The job kinds of the hint catalogue (from the template name, <see cref="KindOf"/>).</summary>
    internal enum Kind
    {
        OnFootAssassination,OnFootMassacre,OnFootOnslaught,OnFootDefence,OnFootCollect,OnFootHeist,OnFootDownload,OnFootUpload,OnFootSabotage,OnFootSalvage,
        OnFootContact,OnFoot,Courier,Delivery,Smuggle,Collect,Mining,Donation,Massacre,Assassination,Passenger,Sightseeing,Salvage,RescuePlanet,Scan,Megaship,
        Summons,BankDebt,Steward,Broker,Other,
    }

    private const string Distance=NativeOnFootSettlementFamily.Distance,PoiDistance="ProgressOnDistanceFromPOI",FailedPanel=NativeOnFootSettlementFamily.FailedPanel;
    /// <summary>Objective classes that are the job itself when they progress the mission.</summary>
    private static readonly HashSet<string> WorkClasses=new(StringComparer.Ordinal)
    {
        "PlayerKillsFactionShip","PlayerAssassinatesShip","CheckPlayerMicroResources","CheckPlayerCargo","ProgressOnEventRecieved","NavBeaconInterrogated",
        "TouristBeaconInterrogated","AcquireBodyData","MissionBackpackItemsOnDisembark","PlayerEventOverride",
    };
    /// <summary>POLICY: how far a role follows progress edges (the longest captured chain of instant states is 3).</summary>
    private const int MaximumHops=8;
    private static readonly ConcurrentDictionary<(string Family,uint State),Role?> roles=new();
    private static readonly ConcurrentDictionary<string,IReadOnlyList<Role>> paths=new(StringComparer.Ordinal);

    // ================================================================ state roles (derived)

    /// <summary>The role of <paramref name="state"/> in the family's objective table, or null for a state without one (an abandon step).</summary>
    internal static Role? RoleOf(NativeMissionFamily family,uint state)=>roles.GetOrAdd((family.Key,state),_=>Classify(family,state,tie:true,0));

    private static IEnumerable<NativeMissionObjectiveSpec> In(NativeMissionFamily family,uint state)=>family.Objectives.Where(spec=>spec.State==state);
    private static bool IsFailed(NativeMissionFamily family,uint state)=>In(family,state).Any(spec=>spec.Class==FailedPanel);
    private static bool IsWork(NativeMissionObjectiveSpec spec)=>spec.Action==NativeMissionTransition.Progress&&WorkClasses.Contains(spec.Class);
    private static IEnumerable<uint> Next(NativeMissionFamily family,uint state)=>In(family,state)
        .Where(spec=>spec.Action==NativeMissionTransition.Progress&&spec.Next is {} next&&next!=state).Select(spec=>spec.Next!.Value).Distinct();

    private static Role? Classify(NativeMissionFamily family,uint state,bool tie,int hops)
    {
        var specs=In(family,state).ToList();
        if(specs.Count==0||hops>MaximumHops)return null;
        if(specs.Any(spec=>spec.Class==FailedPanel))return Role.Failed;
        var work=specs.Where(IsWork).ToList();
        if(specs.Any(spec=>spec.Action==NativeMissionTransition.TurnIn))
        {
            // A hand-in state that also holds work leading to a hand-in state is the work (collect, mining: source the goods, then hand in).
            // Work that only toggles between two hand-in states (collect: the hold has the goods, then lost them) is no job step.
            if(tie&&work.Any(spec=>spec.Next is {} next&&next!=state&&Classify(family,next,tie:false,hops+1)==Role.HandIn
                &&!In(family,next).Any(back=>IsWork(back)&&back.Next==state)))return Role.Work;
            return Role.HandIn;
        }
        if(work.Count>0)return Role.Work;
        if(specs.Any(spec=>spec.Action==NativeMissionTransition.Progress&&spec.Class is Distance or PoiDistance))return WorkAhead(family,state)?Role.Travel:Role.Leave;
        // An instant or briefing state: the role of the first decided state its progress leads to.
        foreach(var next in Next(family,state))
            if(!IsFailed(family,next)&&Classify(family,next,tie,hops+1) is {} role)return role;
        return null;
    }
    /// <summary>Whether a job state lies ahead of <paramref name="state"/> along its progress edges (stopping at hand-in states).</summary>
    private static bool WorkAhead(NativeMissionFamily family,uint state)
    {
        var seen=new HashSet<uint>{state};var queue=new Queue<uint>(Next(family,state));
        while(queue.Count>0&&seen.Count<=32)
        {
            var at=queue.Dequeue();
            if(!seen.Add(at)||IsFailed(family,at))continue;
            var specs=In(family,at).ToList();
            if(specs.Any(IsWork))return true;
            if(specs.Any(spec=>spec.Action==NativeMissionTransition.TurnIn))continue;
            foreach(var next in Next(family,at))queue.Enqueue(next);
        }
        return false;
    }
    /// <summary>The roles the family's states take, in trip order (Travel, Work, Leave, HandIn), failure and abandon states left out.</summary>
    /// <param name="legacy">A mission still in a <see cref="NativeMissionFamily.LegacyStates"/> state: its path keeps those states (the old return trip).</param>
    internal static IReadOnlyList<Role> Path(NativeMissionFamily family,bool legacy=false)=>paths.GetOrAdd(legacy?family.Key+"|legacy":family.Key,_=>family.Objectives.Select(spec=>spec.State).Distinct().Where(state=>legacy||!family.LegacyStates.Contains(state))
        .Select(state=>RoleOf(family,state)).OfType<Role>().Where(role=>role!=Role.Failed).Distinct().Order().ToArray());

    // ================================================================ the guide

    internal sealed record Guide(string Task,string Status,IReadOnlyList<(string Text,string State)> Steps,IReadOnlyList<string> Brief,IReadOnlyList<string> Hints,
        IReadOnlyList<string> Fails,int Done,int Total)
    {
        /// <summary>The step the commander is on (null for a failed job): where its next action is (TerminalMissionGroups).</summary>
        internal StepId? Current{get;init;}
        internal string? WreckageItem{get;init;}
    }

    /// <summary>The facts the texts are filled with (display names in the request's language).</summary>
    private sealed record Facts(NativeMission Mission,NativeMissionFamily? Family,string Template,IReadOnlyDictionary<string,string> Variables,bool Russian)
    {
        internal NativeMissionOffer Offer=>Mission.Offer;
        internal string Settlement=>Offer.DestinationMarketName;
        internal string System=>Offer.DestinationSystemName;
        internal string Body=>Offer.SettlementBody;
        internal string Faction=>Offer.DestinationFactionName.Length>0?Offer.DestinationFactionName:Var("factionToKill");
        internal string Var(string name)=>Variables.TryGetValue(name,out var value)&&!value.Contains("SeedEnd",StringComparison.Ordinal)
            ?(value.Length>2&&value[0]=='$'&&value[^1]==';'?TerminalMissionTexts.Inline(TerminalMissionTexts.Name(value[1..^1]),Variables,Russian)??TerminalMissionTexts.Humanise(TerminalMissionTexts.Name(value[1..^1])):value):"";
        /// <summary>The job's item (the on-foot goods or data, the variables' CommodityName), else the cargo commodity.</summary>
        internal string Item=>Family is NativeOnFootStationDeliveryFamily?TerminalMissionTexts.ItemName(NativeDeliveryData.For(Offer).Symbol,Russian)
            :Var("CommodityName") is {Length:>0} item?item:Cargo;
        internal string Cargo=>TerminalMissionTexts.ItemName(Offer.CargoCommodity,Russian);
        internal string Target=>Var("TargetType");
        internal (string Station,string System) HandIn{get;init;}=("","");
        /// <summary>The cargo depot the units go to (<see cref="INativeCargoDepotFamily.DepotDropOff"/>), else the destination.</summary>
        internal (string Station,string System) Drop{get;init;}=("","");
        /// <summary>The spawned target's name as the client reported it (<see cref="NativeScenarioFeeds.TargetName"/>), or null.</summary>
        internal string? SpawnedTarget{get;init;}
    }

    /// <summary>The guide of one active mission (a family this build does not know gets the generic hand-in step and no brief). Never throws: it runs
    /// in terminal reads and inside the state store's event diff (a throw there would drop the whole commit's events); a family whose code throws
    /// gets <see cref="Minimal"/>.</summary>
    /// <param name="user">The commander's native user id (0: unknown, no spawned-target name).</param>
    internal static Guide Of(NativeMission mission,long now,uint user=0,ITerminalNames? names=null)
    {
        try{return Build(mission,now,user,names);}
        catch(Exception error)when(error is not OutOfMemoryException){return Minimal(mission);}
    }
    /// <summary>The fallback guide: one step, the hand-in at the giver.</summary>
    internal static Guide Minimal(NativeMission mission)
    {
        var place=Place(mission.Offer.GiverMarketName,mission.Offer.GiverSystemName);
        var task=Tr("Выполните задание и сдайте его в {0}.","Do the job and hand it in at {0}.",place);
        return new Guide(task,"active",[(task,"current")],[],[],[],0,1){Current=StepId.HandIn};
    }
    private static Guide Build(NativeMission mission,long now,uint user,ITerminalNames? names)
    {
        var offer=mission.Offer;var family=NativeMissionFamilies.Find(offer.Family);
        var template=family is null?"":Safe(()=>family.TemplateFor(offer))??family.Template;
        var variables=TerminalMissionTexts.Variables(family is null?null:Safe(()=>family.Variables(offer)));
        var facts=new Facts(mission,family,template,variables,!English){HandIn=HandInPlace(family,mission),Drop=DropPlace(family,mission),
            SpawnedTarget=user==0||offer.PilotSeeds.Count==0?null:NativeScenarioFeeds.Shared.TargetName(user,mission.MissionId,offer.PilotSeeds[0])};
        var kind=KindOf(mission,family,template);
        var failed=family is not null&&(RoleOf(family,mission.State)==Role.Failed||Safe(()=>family.PenaltyApplied(mission))==true);

        var steps=StepsOf(family,mission,kind);
        var current=CurrentStep(family,mission,kind,steps);
        var items=new List<(string,string)>();
        for(var i=0;i<steps.Count;i++)
            // A failed job: the step it failed on is not known (a death ends any of them), so no step is marked; the task line says it failed.
            items.Add((Step(kind,steps[i],facts),failed?"todo":i<current?"done":i==current?"current":"todo"));
        var task=failed?Tr("Миссия провалена: она закроется сама, штраф к репутации уже применён.","Mission failed: it closes by itself; the reputation penalty is already applied.")
            :items.Count>0?items[Math.Clamp(current,0,items.Count-1)].Item1:Tr("Выполните задание (подробности ниже).","Do the job (details below).");
        var status=failed?"failed":current>=0&&current<steps.Count&&steps[current]==StepId.HandIn&&steps.Count>1?"ready":"active";
        return new Guide(task,status,items,Brief(family,mission,facts),Hints(kind,facts,names),Fails(family,mission,kind,facts,now),failed?0:Math.Max(0,current),steps.Count)
            {Current=failed||steps.Count==0?null:steps[Math.Clamp(current,0,steps.Count-1)],
                WreckageItem=family is NativeOnFootSalvageFamily?facts.Item:null};
    }

    /// <summary>The guide as the mission item's "guide" object (API-CONTRACT.md section 4: additive, an older add-on ignores it).</summary>
    internal static JsonObject Json(Guide guide)=>new()
    {
        ["status"]=guide.Status,
        ["steps"]=new JsonArray(guide.Steps.Select(step=>(JsonNode)new JsonObject{["text"]=step.Text,["state"]=step.State}).ToArray()),
        ["brief"]=new JsonArray(guide.Brief.Select(line=>(JsonNode)JsonValue.Create(line)!).ToArray()),
        ["hints"]=new JsonArray(guide.Hints.Select(line=>(JsonNode)JsonValue.Create(line)!).ToArray()),
        ["fails"]=new JsonArray(guide.Fails.Select(line=>(JsonNode)JsonValue.Create(line)!).ToArray()),
    };

    private static T? Safe<T>(Func<T> read)
    {
        try{return read();}
        catch(Exception error)when(error is not OutOfMemoryException){return default;}
    }
    private static (string Station,string System) HandInPlace(NativeMissionFamily? family,NativeMission mission)=>
        Named(mission.Offer,family is null?mission.Offer.GiverMarket:Safe(()=>family.HandInPlace(mission)).Market,mission.Offer.GiverMarket);
    private static (string Station,string System) DropPlace(NativeMissionFamily? family,NativeMission mission)=>
        Named(mission.Offer,family is INativeCargoDepotFamily depot?Safe(()=>depot.DepotDropOff(mission)).Market:mission.Offer.DestinationMarket,mission.Offer.DestinationMarket);
    /// <summary>The names of one of the offer's markets (giver, destination, alternative); <paramref name="fallback"/>'s when the market is none of them.</summary>
    private static (string Station,string System) Named(NativeMissionOffer offer,ulong market,ulong fallback)
    {
        if(market==0)market=fallback;
        if(market==offer.GiverMarket)return (offer.GiverMarketName,offer.GiverSystemName);
        if(market==offer.DestinationMarket)return (offer.DestinationMarketName,offer.DestinationSystemName);
        if(market==offer.AltMarket)return (offer.AltMarketName,offer.AltSystemName);
        return fallback==offer.DestinationMarket?(offer.DestinationMarketName,offer.DestinationSystemName):(offer.GiverMarketName,offer.GiverSystemName);
    }

    // ---------------------------------------------------------------- steps

    private static bool Legacy(NativeMissionFamily family,NativeMission mission)=>Safe(()=>family.LegacyStates.Contains(mission.State));
    private static IReadOnlyList<StepId> StepsOf(NativeMissionFamily? family,NativeMission mission,Kind kind)
    {
        if(kind is Kind.Summons or Kind.BankDebt or Kind.Steward or Kind.Broker||family is null)return [StepId.HandIn];
        if(family is INativeCargoDepotFamily depot&&mission.Offer.CargoQuantity>0)
            return depot.DepotCollects?[StepId.Pickup,StepId.Deliver,StepId.HandIn]:[StepId.Deliver,StepId.HandIn];
        var path=Path(family,Legacy(family,mission));
        var steps=path.Select(role=>role switch{Role.Travel=>StepId.Travel,Role.Work=>StepId.Work,Role.Leave=>StepId.Leave,_=>StepId.HandIn}).ToList();
        // A sightseeing trip whose outbound leg is one waiting state (the long-distance expedition: the client fires its progress on arrival) still has the trip.
        if(kind==Kind.Sightseeing&&!steps.Contains(StepId.Work))steps.Insert(0,StepId.Work);
        if(steps.Count==0)steps.Add(StepId.HandIn);
        return steps;
    }
    private static int CurrentStep(NativeMissionFamily? family,NativeMission mission,Kind kind,IReadOnlyList<StepId> steps)
    {
        var offer=mission.Offer;
        int Index(StepId step)=>steps.ToList().IndexOf(step) is var at and >=0?at:0;
        if(family is INativeCargoDepotFamily depot&&offer.CargoQuantity>0)
        {
            if(mission.Delivered>=offer.CargoQuantity)return Index(StepId.HandIn);
            return depot.DepotCollects&&mission.Collected<=mission.Delivered?Index(StepId.Pickup):Index(StepId.Deliver);
        }
        if(family is null)return 0;
        if(offer.KillCount>0&&mission.Kills>=offer.KillCount&&steps.Contains(StepId.HandIn))return Index(StepId.HandIn);
        var role=RoleOf(family,mission.State);
        // The outbound leg of such a trip is the accept state (the first state of the objective table).
        if(kind==Kind.Sightseeing&&!Path(family,Legacy(family,mission)).Contains(Role.Work)&&family.Objectives.Count>0&&mission.State==family.Objectives[0].State)role=Role.Work;
        return role switch
        {
            Role.Travel=>Index(StepId.Travel),Role.Work=>Index(StepId.Work),Role.Leave=>Index(StepId.Leave),Role.HandIn=>Index(StepId.HandIn),
            // Failed: the step the mission was on is unknown; the first one not yet reached by the counters.
            _=>0,
        };
    }

    // ---------------------------------------------------------------- the catalogue: kinds

    /// <summary>The job kind of a mission: a server-assigned mission by its owner, else by the template name (one table; the first rule wins).</summary>
    internal static Kind KindOf(NativeMission mission,NativeMissionFamily? family,string template)
    {
        var owner=NativeServerMissions.Kind(mission);
        if(owner==NativeJusticeSummons.MissionKind)return Kind.Summons;
        if(owner==NativeServerMissions.BankDebt)return Kind.BankDebt;
        if(owner==NativeServerMissions.ColonySteward)return Kind.Steward;
        // A family on another job's template takes its own wording where that template's would be false (the broker charges on the donation template).
        if(family is NativeShadowBrokerFamily)return Kind.Broker;
        var t=(template.Length>0?template:family?.Template??mission.Offer.Family).ToLowerInvariant();
        if(t.Contains("onfoot",StringComparison.Ordinal))
        {
            foreach(var (part,kind) in OnFootKinds)if(t.Contains(part,StringComparison.Ordinal))return kind;
            return Kind.OnFoot;
        }
        foreach(var (part,kind) in ShipKinds)if(t.Contains(part,StringComparison.Ordinal))return kind;
        return Kind.Other;
    }
    private static readonly (string Part,Kind Kind)[] OnFootKinds=
    [
        ("assassination",Kind.OnFootAssassination),("massacre",Kind.OnFootMassacre),("onslaught",Kind.OnFootOnslaught),("defence",Kind.OnFootDefence),
        ("collect",Kind.OnFootCollect),("heist",Kind.OnFootHeist),("hack_download",Kind.OnFootDownload),("hack_upload",Kind.OnFootUpload),
        ("sabotage",Kind.OnFootSabotage),("salvage",Kind.OnFootSalvage),("contact",Kind.OnFootContact),
    ];
    private static readonly (string Part,Kind Kind)[] ShipKinds=
    [
        ("massacre",Kind.Massacre),("assassinat",Kind.Assassination),("sightseeing",Kind.Sightseeing),("longdistance",Kind.Sightseeing),
        ("passenger",Kind.Passenger),("refugee",Kind.Passenger),("courier",Kind.Courier),("smuggle",Kind.Smuggle),("delivery_scoop",Kind.Salvage),("delivery",Kind.Delivery),
        ("tw_rescue",Kind.Delivery),("altruismcredits",Kind.Donation),("mining",Kind.Mining),("collect",Kind.Collect),("altruism",Kind.Collect),
        ("rescue_planet",Kind.RescuePlanet),("rescue",Kind.Salvage),("salvage",Kind.Salvage),("scan",Kind.Scan),("megaship",Kind.Megaship),
    ];
    private static bool OnFoot(Kind kind)=>kind<=Kind.OnFoot;

    // ---------------------------------------------------------------- the catalogue: step texts

    private static string Place(string station,string system)=>(station,system) switch
    {
        ({Length:>0},{Length:>0})=>station+" ("+system+")",({Length:>0},_)=>station,(_,{Length:>0})=>system,_=>Tr("место задания","the mission location"),
    };
    private static string Count(int value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The text of one step for a job kind (the step catalogue).</summary>
    private static string Step(Kind kind,StepId step,Facts f)
    {
        var o=f.Offer;var m=f.Mission;
        var handIn=Place(f.HandIn.Station,f.HandIn.System);
        if(f.Family is NativeOnFootSalvageFamily && step is StepId.Travel or StepId.Work or StepId.Leave or StepId.HandIn)
            return WreckageStep(step,f,handIn);
        if(f.Family is NativeOnFootStationDeliveryFamily&&step is StepId.Travel or StepId.HandIn)
            return Tr("Доставьте «{0}» в {1} и сдайте задание в терминале вестибюля.","Deliver the {0} to {1} and hand in at the concourse terminal.",f.Item,Place(f.Settlement,f.System));
        switch(step)
        {
            case StepId.Travel when OnFoot(kind):
                if(f.Settlement.Length==0)return Tr("Летите в систему {0} и найдите место задания (сигнал на поверхности).","Fly to the {0} system and find the job location (a signal on the surface).",f.System);
                return f.Body.Length>0?Tr("Летите к поселению {0} на {1} (система {2}).","Fly to the settlement {0} on {1} ({2} system).",f.Settlement,f.Body,f.System)
                    :Tr("Летите к поселению {0} (система {1}).","Fly to the settlement {0} ({1} system).",f.Settlement,f.System);
            case StepId.Travel:return Tr("Летите в {0}.","Fly to {0}.",Place(f.Settlement,f.System));
            case StepId.Leave:return Tr("Отойдите от поселения (несколько км) или улетите.","Move away from the settlement (a few km) or fly off.");
            case StepId.Pickup:
                return Tr("Заберите {0} т груза «{1}» на складе миссий (Cargo depot) станции {2} ({3}/{4}).","Pick up {0} t of {1} at the cargo depot of {2} ({3}/{4}).",
                    Count(o.CargoQuantity-m.Collected),f.Cargo,Place(o.GiverMarketName,o.GiverSystemName),Count(m.Collected),Count(o.CargoQuantity));
            case StepId.Deliver when kind==Kind.Mining:
                return Tr("Добудьте «{0}» и сдайте на склад миссий станции {1} ({2}/{3} т).","Mine {0} and deliver it to the cargo depot of {1} ({2}/{3} t).",
                    f.Cargo,Place(f.Drop.Station,f.Drop.System),Count(m.Delivered),Count(o.CargoQuantity));
            case StepId.Deliver when f.Family is INativeCargoDepotFamily{DepotCollects:false}:
                return Tr("Найдите «{0}» (купите или добудьте) и сдайте на склад миссий станции {1} ({2}/{3} т).","Get {0} (buy or mine it) and deliver it to the cargo depot of {1} ({2}/{3} t).",
                    f.Cargo,Place(f.Drop.Station,f.Drop.System),Count(m.Delivered),Count(o.CargoQuantity));
            case StepId.Deliver:
                return Tr("Доставьте груз на склад миссий станции {0} ({1}/{2} т).","Deliver the cargo to the cargo depot of {0} ({1}/{2} t).",
                    Place(f.Drop.Station,f.Drop.System),Count(m.Delivered),Count(o.CargoQuantity));
            case StepId.HandIn:return HandIn(kind,f,handIn);
            default:return Work(kind,f);
        }
    }
    // Adjacent contracts often share a scene and an item. Keep the wording stable across
    // list refreshes, detail views and mission.changed pushes, without changing the objectives.
    private static string WreckageStep(StepId step,Facts f,string handIn)
    {
        var variant=f.Mission.MissionId%4;
        if(step==StepId.Travel)return variant switch
        {
            0=>Tr("В системе {0} отследите сигнал с поверхности.","Track the surface signal in {0}.",f.System),
            1=>Tr("Найдите место падения спутника в системе {0}.","Locate the satellite crash site in {0}.",f.System),
            2=>Tr("Летите к сигналу задания в системе {0}.","Head for the mission signal in {0}.",f.System),
            _=>Tr("Разыщите обломки спутника в системе {0}.","Find the satellite wreckage in {0}.",f.System)
        };
        if(step==StepId.Work)return variant switch
        {
            0=>Tr("Обыщите место крушения. Вам нужен предмет «{0}».","Search the crash site for the {0}.",f.Item),
            1=>Tr("Среди обломков найдите предмет «{0}».","Look among the debris for the {0}.",f.Item),
            2=>Tr("Заберите предмет «{0}» с места падения.","Retrieve the {0} from the crash site.",f.Item),
            _=>Tr("Осмотрите обломки спутника и заберите предмет «{0}».","Recover the {0} from the satellite wreckage.",f.Item)
        };
        if(step==StepId.Leave)return Tr("Покиньте место крушения.","Leave the crash site.");
        return variant%2==0
            ?Tr("Сдайте находку через терминал миссий в {0}.","Hand in the recovered item at a mission terminal in {0}.",handIn)
            :Tr("Вернитесь в {0} и сдайте находку через терминал миссий.","Return to {0} and deliver the item at a mission terminal.",handIn);
    }

    private static string HandIn(Kind kind,Facts f,string place)
    {
        var o=f.Offer;
        // The board delivery contact pays on the hand-over itself (NativeMissionFamily.TurnInAway): no return trip.
        if(f.Family is {} away&&Safe(()=>away.TurnInAway(f.Mission)))
        {
            if(f.SpawnedTarget is {} recipient)return Tr("Передайте «{0}» в {1}. Получатель: {2}. Оплата при передаче.",
                "Hand over the {0} to {2} at {1}. You are paid on the spot.",f.Item,Place(f.Settlement,f.System),recipient);
            return Tr("Встретьтесь со связным в {0} и передайте «{1}»: оплата сразу при передаче.","Meet the contact at {0} and hand over the {1}: you are paid on the spot.",Place(f.Settlement,f.System),f.Item);
        }
        if(OnFoot(kind))return f.Family?.NpcGiver==true
            ?Tr("Вернитесь к заказчику в {0} и поговорите с ним.","Return to the contact at {0} and talk to them.",place)
            :Tr("Вернитесь в {0} и сдайте задание в терминале миссий.","Return to {0} and hand in at a mission terminal.",place);
        return kind switch
        {
            Kind.Courier=>Tr("Летите в {0} и сдайте данные на доске миссий.","Fly to {0} and hand in the data at the mission board.",place),
            Kind.Delivery=>Tr("Сдайте задание на доске миссий в {0}.","Hand in at the mission board in {0}.",place),
            Kind.Smuggle=>Tr("Доставьте {0} т груза «{1}» в {2} и сдайте на доске миссий.","Carry {0} t of {1} to {2} and hand in at the mission board.",Count(o.CargoQuantity),f.Cargo,place),
            Kind.Collect=>Tr("Найдите {0} т груза «{1}» (купите или добудьте) и сдайте в {2}.","Get {0} t of {1} (buy or mine it) and hand it in at {2}.",Count(o.CargoQuantity),f.Cargo,place),
            Kind.Donation=>Tr("Пожертвуйте {0} cr на доске миссий в {1}.","Donate {0} cr at the mission board in {1}.",TerminalViews.Credits((long)Math.Round(o.BaseReward)),place),
            Kind.Passenger=>Tr("Довезите пассажиров ({0} чел.) в {1} и сдайте задание.","Fly the passengers ({0}) to {1} and hand in.",Count(Math.Max(1,o.PassengerCount)),place),
            Kind.Summons=>Tr("Явитесь в {0} и уладьте иски (вкладка ИСКИ или доска миссий).","Go to {0} and settle the claims (CLAIMS tab or the mission board).",place),
            Kind.BankDebt=>Tr("Погасите долг банку в {0} (доска миссий) или на вкладке БАНК.","Repay the bank debt at {0} (mission board) or on the BANK tab.",place),
            Kind.Steward=>Tr("Ничего делать не нужно: эта запись даёт доступ ко всем зданиям вашего поселения.","Nothing to do: this entry gives you access to all buildings of your own settlement."),
            Kind.Broker=>Tr("Заплатите {0} cr на доске миссий в {1}; брокер передаст материалы.","Pay {0} cr at the mission board in {1}; the broker hands over the materials.",TerminalViews.Credits((long)Math.Round(o.BaseReward)),place),
            _=>f.HandIn==(o.GiverMarketName,o.GiverSystemName)?Tr("Вернитесь в {0} и сдайте задание на доске миссий.","Return to {0} and hand in at the mission board.",place)
                :Tr("Летите в {0} и сдайте задание на доске миссий.","Fly to {0} and hand in at the mission board.",place),
        };
    }
    private static string Work(Kind kind,Facts f)
    {
        var o=f.Offer;var m=f.Mission;
        var at=f.Settlement.Length>0?f.Settlement:f.System;
        string Kills()=>Count(m.Kills)+"/"+Count(o.KillCount);
        switch(kind)
        {
            case Kind.OnFootAssassination:return Tr("Найдите и устраните цель в {0}.","Find and eliminate the target at {0}.",at);
            case Kind.OnFootMassacre:
                // The client counts the target faction's members at its settlements (its brief: "search settlements controlled by ..."); the offer names one.
                return o.KillCount>0?Tr("Устраните членов фракции {0} в её поселениях, например {1} ({2}).","Eliminate members of {0} at their settlements, e.g. {1} ({2}).",f.Faction,at,Kills())
                    :Tr("Устраните членов фракции {0} в её поселениях, например {1}.","Eliminate members of {0} at their settlements, e.g. {1}.",f.Faction,at);
            case Kind.OnFootOnslaught:return Tr("Зачистите {0}: устраните бойцов фракции {1}.","Clear {0}: eliminate the fighters of {1}.",at,f.Faction);
            case Kind.OnFootDefence:return Tr("Защищайте груз в {0}, пока атака не закончится.","Defend the cargo at {0} until the attack is over.",at);
            case Kind.OnFootCollect:return Tr("Заберите «{0}» в {1}.","Collect the {0} at {1}.",f.Item,at);
            case Kind.OnFootHeist:return Tr("Добудьте «{0}» в {1}.","Obtain the {0} at {1}.",f.Item,at);
            case Kind.OnFootDownload:return Tr("Скачайте «{0}» с порта данных в {1}.","Download the {0} from a data port at {1}.",f.Item,at);
            case Kind.OnFootUpload:return Tr("Загрузите «{0}» в указанный порт данных в {1}.","Upload the {0} to the specified data port at {1}.",f.Item,at);
            case Kind.OnFootSabotage:return Tr("Отключите реактор в {0} и заберите «{1}».","Shut down the reactor at {0} and take the {1}.",at,f.Item);
            case Kind.OnFootSalvage:return Tr("Найдите и спасите «{0}» в {1}.","Find and salvage the {0} at {1}.",f.Item,at);
            case Kind.OnFootContact:return f.SpawnedTarget is {} recipient
                ?Tr("Встретьтесь с {1} в {0} и передайте «{2}».","Meet {1} at {0} and hand over the {2}.",at,recipient,f.Item)
                :Tr("Встретьтесь со связным в {0} и передайте «{1}».","Meet the contact at {0} and hand over the {1}.",at,f.Item);
            case Kind.Massacre when f.Family is NativeTwMassacreFamily:
                return Tr("Уничтожьте перехватчики таргоидов класса {0} в системе {1} ({2}).",
                    "Destroy Thargoid {0} interceptors in {1} ({2}).",o.TargetTag,f.System,Kills());
            case Kind.Massacre when f.Family is NativeMassacreConflictFamily:
                return Tr("В зоне конфликта системы {0} уничтожьте корабли фракции {1} ({2}).",
                    "Destroy ships of {1} in a conflict zone in {0} ({2}).",f.System,f.Faction,Kills());
            case Kind.Massacre:
                var target=f.Target.Length>0?f.Target:Tr("корабли","ships");
                return Tr("Уничтожьте цели ({0}) фракции {1} в системе {2} ({3}).","Destroy {0} of {1} in the {2} system ({3}).",target,f.Faction,f.System,Kills());
            case Kind.Assassination:return Tr("Найдите и уничтожьте цель в системе {0} (фракция {1}).","Find and destroy the target in the {0} system ({1}).",f.System,f.Faction);
            case Kind.Sightseeing:
                if(o.Stops is {Count:>0} stops)
                {
                    var stop=stops[Math.Clamp(m.Stop,0,stops.Count-1)];
                    return Tr("Остановка {0} из {1}: {2} (система {3}).","Stop {0} of {1}: {2} ({3} system).",Count(Math.Clamp(m.Stop,0,stops.Count-1)+1),Count(stops.Count),
                        NativeMissionDisplay.TouristSiteName(stop),stop.SystemName);
                }
                return Tr("Покажите пассажирам {0}.","Show the passengers {0}.",Place(f.Settlement,f.System));
            case Kind.Salvage:
                return Tr("Найдите «{0}» ({1} т) в источнике сигнала в системе {2} и подберите грузозаборником.","Find the {0} ({1} t) at a signal source in the {2} system and scoop it up.",
                    f.Cargo,Count(Math.Max(1,o.CargoQuantity)),f.System);
            case Kind.RescuePlanet:
                return Tr("Найдите «{0}» на месте крушения на планете в системе {1} и заберите.","Find the {0} at the crash site on a planet in the {1} system and pick it up.",
                    o.CargoCommodity.Length>0?f.Cargo:Tr("выживших","survivors"),f.System);
            case Kind.Scan:return Tr("Летите в систему {0}, отсканируйте навигационный маяк и найдите точку сканирования.","Fly to the {0} system, scan the nav beacon and find the scan point.",f.System);
            case Kind.Megaship:
                var ship=o.MegashipName is {Length:>0} name&&NativeMissionDisplay.Readable(name)?name:Tr("мегакорабль","the megaship");
                var giver=Place(o.GiverMarketName,o.GiverSystemName);
                // Each family's own objective (client localisation 334925): Hack = #hacktarget Datalink, shown "Ship Log Uplink", scanned with the Data Link
                // Scanner (the scan fires DatapointScanned, capture full-20261107-152316); Disable = #disabletarget Turret, N turrets shot down as subsystems.
                if(o.Family=="DisableMegaship")
                    return Tr("Летите к {0} в системе {1}, отключите турели ({2} шт.), стреляя по ним как по модулям, затем вернитесь в {3}.",
                        "Fly to {0} in the {1} system, disable {2} of its turrets (shoot them as subsystems), then return to {3}.",ship,f.System,Count(Math.Max(1,o.KillCount)),giver);
                return Tr("Летите к {0} в системе {1}, найдите «Подключение к корабельному журналу» и просканируйте его сканером канала данных, затем вернитесь в {2}.",
                    "Fly to {0} in the {1} system, find its Ship Log Uplink and scan it with a Data Link Scanner, then return to {2}.",ship,f.System,giver);
            case Kind.Collect or Kind.Mining or Kind.Donation or Kind.Courier or Kind.Delivery or Kind.Smuggle or Kind.Passenger:
                return HandIn(kind,f,Place(f.HandIn.Station,f.HandIn.System));
            default:return Tr("Выполните задание в {0} (описание ниже).","Do the job at {0} (see the brief below).",Place(f.Settlement,f.System));
        }
    }

    // ---------------------------------------------------------------- the catalogue: hints

    /// <summary>Where the target's name is shown. The server sends only the name seed (pilotName1 "...NameSeed+n+SeedEnd", as the official server);
    /// the client generates the name from it for the title ("Eliminate &lt;name&gt;") and the mission panels, and the spawned target carries the same
    /// name (docs/missions/BRIEFING-PARAMETERS.md). The terminal cannot know it, so it says where to read it.</summary>
    /// <summary>The target line when the client has spawned and named the target (<see cref="NativeScenarioFeeds.NoteTarget"/>): the name the game shows.</summary>
    internal static string TargetNamed(string name)=>Tr("Цель: {0} (это имя показывает игра в задании и на цели).","Target: {0} (the name the game shows in the mission and on the target).",name);
    internal static string TargetNameHint(bool onFoot)=>onFoot
        ?Tr("Имя цели - в заголовке задания и на панели задания в игре (вкладка «Транзакции»); человек в поселении носит это же имя.",
            "The target's name is in the mission title and the mission panel in the game (Transactions tab); the person at the settlement has that same name.")
        :Tr("Имя цели - в заголовке задания и на панели задания в игре (вкладка «Транзакции»); корабль цели носит это же имя.",
            "The target's name is in the mission title and the mission panel in the game (Transactions tab); the target ship's pilot has that same name.");
    /// <summary>Practical hints per job kind (what the game does not say on foot): how to find the place and the thing, and what to avoid.</summary>
    private static IReadOnlyList<string> Hints(Kind kind,Facts f,ITerminalNames? names)
    {
        var hints=new List<string>();
        if(f.Family is NativeOnFootSalvageFamily)
        {
            hints.Add(Tr("В системе {0} выберите на панели навигации сигнал задания и подлетите к обломкам спутника.",
                "In {0}, select the mission signal in the navigation panel and approach the satellite wreckage.",f.System));
            hints.Add(Tr("Сядьте рядом с обломками и выйдите из корабля. Ищите предмет «{0}» для {1}.",
                "Land near the wreck and disembark. Look for the {0} requested by {1}.",f.Item,f.Offer.GiverName));
            if(f.Family is NativeOnFootSalvageIllegalFamily)
                hints.Add(Tr("Это незаконное задание.","This is an illegal contract."));
            return hints;
        }
        var t=f.Template.ToLowerInvariant();
        if(OnFoot(kind))
        {
            if(kind==Kind.OnFootMassacre && f.Mission.State is NativeOnFootMassacreFamily.Hunting or NativeOnFootMassacreFamily.Killed)
            {
                var sites=Safe(()=>names?.HuntSites(f.Offer.DestinationSystem));
                if(sites is not null)
                    foreach(var site in TerminalHuntSite.Examples(sites,f.Offer))
                        hints.Add(Tr("Ищите цели в {0} на {1}.","Look for targets at {0} on {1}.",site.Name,site.Body));
                else if(f.Body.Length>0&&f.Settlement.Length>0)
                    hints.Add(Tr("Ищите цели в {0} на {1}.","Look for targets at {0} on {1}.",f.Settlement,f.Body));
                if(hints.Count==0)hints.Add(Tr("В системе {0} ищите действующие поселения фракции {1}.",
                    "In {0}, look for active settlements controlled by {1}.",f.System,f.Faction));
            }
            else if(f.Settlement.Length>0)hints.Add(Tr("Маршрут: выберите систему {0} на карте галактики, затем на карте системы выберите {1} - так поселение станет целью.",
                "Route: select the {0} system in the galaxy map, then select {1} in the system map to target the settlement.",f.System,f.Settlement));
            hints.Add(Tr("Сядьте на площадку поселения или рядом и выйдите из корабля: задание продолжится, когда вы будете ближе 2.5 км.",
                "Land on a settlement pad or nearby and disembark: the job goes on once you are within 2.5 km."));
            hints.Add(Tr("Терминалы поселения показывают, где персонал, предметы и важные места.","Settlement terminals show where staff, items and points of interest are."));
        }
        if(kind==Kind.OnFootContact||f.Family is NativeOnFootStationDeliveryFamily)
            hints.Add(Tr("Доставьте «{0}», 1 единицу данных.","Deliver one data record ({0}).",f.Item));
        switch(kind)
        {
            case Kind.OnFootAssassination:
                hints.Add(Tr("Найдите цель через терминал поселения (поиск персонала). Бейте наверняка: раненая цель убегает.","Locate the target with a settlement terminal (staff search). Strike hard: a wounded target flees."));
                hints.Add(f.SpawnedTarget is {} onFootTarget?TargetNamed(onFootTarget):TargetNameHint(onFoot:true));
                break;
            case Kind.OnFootDownload or Kind.OnFootUpload:
                hints.Add(Tr("Порты данных - настенные терминалы, обычно в командном или административном здании.","Data ports are wall terminals, usually in the command or admin building."));
                hints.Add(Tr("Закрытые зоны требуют уровня доступа: клонируйте профиль анализатором профилей или вскройте замок взломщиком (E-Breach).","Restricted areas need an access level: clone a profile with the Profile Analyser or open the lock with an E-Breach."));
                break;
            case Kind.OnFootHeist or Kind.OnFootCollect or Kind.OnFootSalvage:
                hints.Add(Tr("Предметы лежат в контейнерах и шкафчиках; запертые открывает взломщик (E-Breach), закрытые зоны - клон профиля.","Items are in containers and lockers; an E-Breach opens locked ones, a cloned profile opens restricted areas."));
                break;
            case Kind.OnFootSabotage:
                hints.Add(Tr("Реактор и его регулятор мощности - в энергетическом здании поселения.","The reactor and its power regulator are in the settlement's power building."));
                break;
            case Kind.OnFootDefence:
                hints.Add(Tr("Оставайтесь у поселения: если улететь далеко, задание провалится.","Stay at the settlement: going far away fails the job."));
                break;
            case Kind.OnFootMassacre or Kind.OnFootOnslaught:
                hints.Add(Tr("Засчитываются только члены фракции {0}.","Only members of {0} count.",f.Faction));
                break;
            case Kind.Courier:
                hints.Add(Tr("Данные уже на борту, место в трюме не нужно.","The data is already aboard; no cargo space is needed."));
                break;
            case Kind.Delivery:
                hints.Add(Tr("Склад миссий (Cargo depot) - в услугах станции; груз можно возить частями.","The cargo depot is in the station services; you can carry the cargo in parts."));
                break;
            case Kind.Smuggle:
                hints.Add(Tr("Груз незаконный: избегайте сканирования, садитесь быстро, с тихим ходом или ночью.","The cargo is illegal: avoid scans, dock quickly, run silent if you can."));
                break;
            case Kind.Massacre when f.Family is NativeTwMassacreFamily:
                hints.Add(Tr("В системе {0} ищите перехватчики в зонах AX и сигналах нечеловеческого происхождения. Засчитывается только класс {1}.",
                    "Look for interceptors in AX conflict zones and non-human signal sources in {0}. Only {1} kills count.",f.System,f.Offer.TargetTag));
                break;
            case Kind.Massacre when f.Family is NativeMassacreConflictFamily:
                hints.Add(Tr("В зоне конфликта выберите сторону, которая воюет против {0}. Проверьте фракцию цели перед атакой.",
                    "Join the side fighting against {0} in the conflict zone. Check the target's faction before firing.",f.Faction));
                break;
            case Kind.Massacre:
                hints.Add(Tr("Ищите цели в зонах добычи ресурсов, у навигационных маяков и в источниках сигналов системы {0}; засчитываются только корабли фракции {1}.",
                    "Search the resource extraction sites, nav beacons and signal sources of the {0} system; only ships of {1} count.",f.System,f.Faction));
                break;
            case Kind.Assassination:
                hints.Add(Tr("Отсканируйте навигационный маяк системы {0}: он покажет, где цель.","Scan the nav beacon of the {0} system: it shows where the target is.",f.System));
                hints.Add(TargetNameHint(onFoot:false));
                break;
            case Kind.Passenger:
                hints.Add(Tr("Пассажирам нужны свободные каюты нужного класса; не дайте уничтожить корабль.","Passengers need free cabins of the right class; do not let your ship be destroyed."));
                break;
            case Kind.Sightseeing:
                hints.Add(Tr("У туристического маяка выйдите из суперкруиза и отсканируйте маяк (держите его в цели рядом).","At the tourist beacon drop out of supercruise and scan it (keep it targeted, close by)."));
                break;
            case Kind.Salvage:
                hints.Add(Tr("Источники сигнала появляются в системе цели; выпустите грузозаборник или дрон-сборщик.","Signal sources appear in the target system; deploy the cargo scoop or a collector limpet."));
                break;
            // Defended scan (online.missions.scanDefenders, docs/missions/SCAN-DEFENDERS.md): the client's offer has no skimmer text, so the warning is here.
            case Kind.Scan when NativePlanetaryScanFamily.Defended(f.Offer):
                hints.Add(Tr("Точку сканирования охраняют скиммеры: возьмите вооружённый SRV или расчистите место с корабля. Бой с охраной на месте задания не считается преступлением.",
                    "The scan site is guarded by skimmers: bring an armed SRV or clear the site from your ship. Fighting the guards at the job site is not a crime."));
                if(f.Offer.ScanPirateFaction!=0)hints.Add(Tr("На обратном пути вас могут перехватить пираты.","Pirates may interdict you on the way back."));
                break;
        }
        if(t.Contains("covert",StringComparison.Ordinal))hints.Add(Tr("Скрытное задание: не попадайтесь, тревога в поселении проваливает контракт.","Covert job: stay unseen; a settlement alarm fails the contract."));
        if(f.Family is {} family)
            switch(family.SettlementKills)
            {
                case NativeSettlementKillAuthority.Legal:
                    hints.Add(f.Settlement.Length>0?Tr("Убийства бойцов фракции {0} в поселении {1} разрешены заданием: без штрафов и розыска.","Killing {0} fighters at {1} is authorised by the job: no bounty or wanted status.",f.Faction,f.Settlement)
                        :Tr("Убийства бойцов фракции {0} разрешены заданием: без штрафов и розыска.","Killing {0} fighters is authorised by the job: no bounty or wanted status.",f.Faction));
                    break;
                case NativeSettlementKillAuthority.Illegal:
                    hints.Add(Tr("Работа незаконная: без розыска, но репутация с владельцем поселения немного упадёт.","This is illegal work: no wanted status, but your reputation with the settlement owner drops a little."));
                    break;
            }
        return hints;
    }

    // ---------------------------------------------------------------- fail conditions (derived)

    private static IReadOnlyList<string> Fails(NativeMissionFamily? family,NativeMission mission,Kind kind,Facts f,long now)
    {
        var fails=new List<string>();
        var offer=mission.Offer;
        // A server-assigned entry keeps its own clock (the summons: played time on the CLAIMS tab; the bank debt and the steward: none).
        var expiry=kind is Kind.Summons or Kind.BankDebt or Kind.Steward?null:family is null?offer.Expiry:Safe(()=>family.ExpiryOf(mission));
        if(expiry is >0 and var at)
            // The date only: an event carries this text until the mission next changes, so a countdown would go stale (the item's expiry.leftSeconds does not).
            fails.Add(at>now?Tr("Срок: до {0}.","Deadline: {0}.",TerminalViews.GameDate(at))
                :Tr("Срок истёк: {0}.","Deadline passed: {0}.",TerminalViews.GameDate(at)));
        if(family is null)return fails;
        var specs=family.Objectives.Where(spec=>!IsFailed(family,spec.State)).ToList();
        bool Can(string name)=>specs.Any(spec=>spec.Class==name&&spec.Action is NativeMissionTransition.Fail or NativeMissionTransition.Expire);
        if(Can("PlayerDies"))fails.Add(Tr("Гибель проваливает задание.","Dying fails the mission."));
        if(Can("PlayerFailsToAssassinateShip"))fails.Add(Tr("Если цель сбежит, задание провалено.","If the target escapes, the mission fails."));
        if(Can("PlayerScanned"))fails.Add(Tr("Сканирование груза службой безопасности проваливает задание.","A cargo scan by security fails the mission."));
        if(Can("PlayerArrivedInSystem2"))fails.Add(Tr("Нельзя входить с пассажирами в систему под атакой таргоидов.","Do not enter a system under Thargoid attack with the passengers aboard."));
        if(Can("ProgressOnEventRecieved"))
            fails.Add(kind==Kind.OnFootDefence?Tr("Если груз уничтожат, задание провалено.","If the cargo is destroyed, the mission fails.")
                :f.Template.Contains("covert",StringComparison.OrdinalIgnoreCase)?Tr("Тревога в поселении проваливает задание.","A settlement alarm fails the mission.")
                :kind==Kind.OnFootContact?Tr("Гибель получателя до передачи груза проваливает задание.","The mission fails if the recipient dies before the handover.")
                :Tr("Задание провалится, если выполнить основную задачу станет невозможно.","The mission fails if the main objective can no longer be completed."));
        if(Can(Distance))fails.Add(Tr("Уход далеко от поселения во время задания проваливает его.","Going far from the settlement during the job fails it."));
        if(f.Template.Contains("_ncd",StringComparison.OrdinalIgnoreCase))fails.Add(Tr("Без жертв: любое убийство проваливает задание.","No casualties: any kill fails the mission."));
        if(family is INativeCargoDepotFamily&&offer.CashFine>0)
            fails.Add(Tr("Провал или отказ с полученным грузом: штраф до {0} cr.","Failing or abandoning with collected cargo: a fine of up to {0} cr.",TerminalViews.Credits(offer.CashFine)));
        if(specs.Any(spec=>spec.Action==NativeMissionTransition.Abandon)&&kind is not (Kind.Summons or Kind.BankDebt or Kind.Steward))
            fails.Add(Tr("Отказ от задания снижает репутацию с {0}.","Abandoning it lowers your reputation with {0}.",offer.GiverName.Length>0?offer.GiverName:Tr("заказчиком","the client")));
        return fails;
    }

    // ---------------------------------------------------------------- the brief (client text)

    /// <summary>The game's own text for the current state: the description key of the state's panel objective (as the client would show it), else the
    /// template's description, rendered with the mission's variables. Empty for a server-assigned mission (its template text is not about it).</summary>
    private static IReadOnlyList<string> Brief(NativeMissionFamily? family,NativeMission mission,Facts f)
    {
        if(family is null||mission.ServerAssigned is not null)return [];
        string? Seeded(string name)=>name.Contains("pilot",StringComparison.OrdinalIgnoreCase)?Tr("цель","the target")
            :name.Contains("passenger",StringComparison.OrdinalIgnoreCase)||name.Contains("contact",StringComparison.OrdinalIgnoreCase)?Tr("связной","the contact")
            :name.Equals("CommanderName",StringComparison.OrdinalIgnoreCase)?Tr("коммандер","Commander"):null;
        var variables=new Dictionary<string,string>(f.Variables,StringComparer.OrdinalIgnoreCase);
        void Default(string name,string value){if(value.Length>0&&!variables.ContainsKey(name))variables[name]=value;}
        var o=mission.Offer;
        Default("DestinationSettlementName",o.DestinationMarketName);Default("DestinationSystemName",o.DestinationSystemName);
        Default("DestinationStationName",o.DestinationMarketName);Default("DestinationStationSystemName",o.DestinationSystemName);
        Default("StartStationName",o.GiverMarketName);Default("StartStationSystemName",o.GiverSystemName);Default("StartSystemName",o.GiverSystemName);
        foreach(var key in new[]{PanelKey(family,mission),f.Template+"_description"})
            if(key is not null&&TerminalMissionTexts.Lines(key,variables,f.Russian,Seeded) is {Count:>0} lines)return lines.Take(8).ToList();
        return [];
    }
    /// <summary>The description key of the current state's panel objective (its payload's second string, after the name), or null.</summary>
    internal static string? PanelKey(NativeMissionFamily family,NativeMission mission)
    {
        var spec=In(family,mission.State).FirstOrDefault(value=>value.Class is EdServerMissionObjectiveCodec.Panel or FailedPanel);
        if(spec is null)return null;
        var payload=Safe(()=>family.Objective(mission,spec));
        return payload.BitLength==0?null:SecondText(payload.Span);
    }
    /// <summary>The second length-prefixed string (U32 little-endian length, bytes) of an objective payload that starts with two strings.</summary>
    internal static string? SecondText(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length<8)return null;
        var first=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if(first>(uint)bytes.Length-8)return null;
        var at=4+(int)first;
        var second=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
        if(second is 0 or >256||at+4+(int)second>bytes.Length)return null;
        var text=bytes.Slice(at+4,(int)second);
        foreach(var b in text)if(b is <(byte)'0' or >(byte)'z')return null;   // a key: ASCII letters, digits, underscores
        return System.Text.Encoding.ASCII.GetString(text);
    }
}
