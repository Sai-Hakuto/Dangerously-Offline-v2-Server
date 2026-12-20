using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Who a passenger offer carries, for the destination rules of <see cref="NativePassengerDestinationPolicy"/> (docs/MISSION-LOGIC-SPEC.md section 17).</summary>
internal enum NativePassengerGroup
{
    /// <summary>People fleeing: refugees, prisoners of war, and every passenger of an evacuation family whatever the profession.</summary>
    Evacuee,
    /// <summary>Travel for pleasure or fame: tourists, minor celebrities, explorers.</summary>
    Leisure,
    /// <summary>Other civilians: business people, politicians, heads of state, prisoners, criminals, protesters, rebels, and any type not listed (fail closed).</summary>
    Civic,
    /// <summary>Relief and research: medical professionals, aid workers, scientists (the client has no engineer or journalist type).</summary>
    Relief,
    /// <summary>Armed staff: security workers, soldiers.</summary>
    Security,
}

/// <summary>
/// Owner rule 2026-11-21 (docs/MISSION-LOGIC-SPEC.md section 17): nobody flees into, holidays in or does business in a system under Thargoid attack; evacuations
/// leave a troubled system for a calm one. Pure, no draw: the families ask it whether a destination suits the passengers they already drew.
/// <para>CAPTURE grounding: every official passenger mission (bulk 80094 and its names, VIP, evacuation, Sightseeing, the expedition) carries
/// <c>PlayerArrivedInSystem2</c> → Fail with the system-state mask 0x1E00000000 (Thargoid states 33..36: Alert, Invasion, Controlled, Titan; Recovery 37 is
/// outside) and the <c>Mission_ThargoidWar_AvoidWarStates_Tip</c>: official passengers never travel into those systems. We serve that mask as 0 (the war adapts
/// missions, docs/TW-WAR-BOARDS-SPEC.md 16.2), so the offers themselves must keep away. Evacuation offers: 33 of 33 captured in a War or Civil War system, none
/// elsewhere (<see cref="StateNeeds.Crises"/>). POLICY (owner): relief and armed staff may still go into an attacked system (TW_Reinforcements and the bulk
/// MEDICAL, AIDWORKER, SECURITY names).</para>
/// </summary>
internal static class NativePassengerDestinationPolicy
{
    /// <summary>
    /// The group of a client passenger type (the 18 types of the client's passenger-types.json, build 334925; case-insensitive). A family whose
    /// passengers are evacuated (<paramref name="evacuation"/>) makes every type an evacuee. An unknown type is <see cref="NativePassengerGroup.Civic"/>,
    /// so it never enters an attacked system.
    /// </summary>
    internal static NativePassengerGroup GroupOf(string type,bool evacuation=false)
    {
        if(evacuation)return NativePassengerGroup.Evacuee;
        return type.ToLowerInvariant() switch
        {
            "refugee" or "pow"=>NativePassengerGroup.Evacuee,
            "tourist" or "minorcelebrity" or "explorer"=>NativePassengerGroup.Leisure,
            "medical" or "aidworker" or "scientist"=>NativePassengerGroup.Relief,
            "security" or "soldier"=>NativePassengerGroup.Security,
            _=>NativePassengerGroup.Civic,
        };
    }
    /// <summary>The 18 client passenger types (CLIENT passenger-types.json, build 334925): the tests check every served variant against this list.</summary>
    internal static readonly IReadOnlyList<string> ClientTypes=["AidWorker","Business","Criminal","Explorer","HeadOfState","Medical","MinorCelebrity","PoliticalPrisoner",
        "Politician","POW","Prisoner","Protester","Refugee","Scientist","Security","Soldier","Terrorist","Tourist"];

    /// <summary>Controlling-faction states a leisure trip avoids (POLICY): fighting, disease, disaster, terror, broken infrastructure, hunger.</summary>
    private static readonly HashSet<string> LeisureAvoids=new(StringComparer.OrdinalIgnoreCase)
        {"War","CivilWar","Outbreak","NaturalDisaster","TerroristAttack","InfrastructureFailure","Famine"};

    /// <summary>The Thargoid-war phase of a destination's system (null: not a listed system, or no war list). The "here:" form makes the board system a war system.</summary>
    internal static NativeThargoidWarPhase? Phase(NativeMissionContext context,ulong system,string systemName)=>
        context.War is {Configured:true} war?war.PhaseOf(system,systemName,context.System):null;
    /// <summary>Whether no landing family has its turn-in in this system: a Thargoid-controlled system (no human port works there) other than the giver's own
    /// (the docked station evidently works). TW families keep their own rules.</summary>
    internal static bool Overrun(NativeMissionContext context,ulong system,string systemName)=>
        (system&FactionIdentity.SystemMask)!=(context.System&FactionIdentity.SystemMask)&&Phase(context,system,systemName)==NativeThargoidWarPhase.Controlled;
    /// <summary>Whether a system is under active Thargoid attack (Alert, Invasion, Controlled: the official objective-41 states).</summary>
    internal static bool UnderAttack(NativeThargoidWarPhase? phase)=>phase is NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion or NativeThargoidWarPhase.Controlled;
    /// <summary>The BGS evacuation crisis of a destination's system (any faction: <see cref="StateNeeds.Evacuation"/>); without the system's pack row, the
    /// controlling faction's state alone.</summary>
    internal static bool Crisis(NativeMissionContext context,NativeMissionDestination destination)
    {
        if(context.SystemOf?.Invoke(destination.System) is {} system)return StateNeeds.Evacuation(system)>0;
        var state=MarketModel.NormalizeState(destination.State);
        return StateNeeds.Crises.TryGetValue(state,out var crisis)&&crisis.Evacuation>0;
    }

    /// <summary>
    /// Whether passengers of <paramref name="group"/> may be carried to <paramref name="destination"/> (docs/MISSION-LOGIC-SPEC.md section 17, the matrix):
    /// <list type="bullet">
    /// <item>Thargoid Controlled: nobody (no working human port); in the giver's own Controlled system, as Alert or Invasion.</item>
    /// <item>Thargoid Alert or Invasion: relief and armed staff only.</item>
    /// <item>Evacuees: never into a war system of any phase, never into a BGS evacuation crisis (so never within a troubled giver's own system).</item>
    /// <item>Leisure: never to a destination whose controlling faction is in war, civil war, outbreak, natural disaster, terrorist attack, infrastructure failure or famine.</item>
    /// </list>
    /// </summary>
    internal static bool Allows(NativeMissionContext context,NativePassengerGroup group,NativeMissionDestination destination)
    {
        var phase=Phase(context,destination.System,destination.SystemName);
        if(Overrun(context,destination.System,destination.SystemName))return false;
        if(UnderAttack(phase))return group is NativePassengerGroup.Relief or NativePassengerGroup.Security;
        switch(group)
        {
            case NativePassengerGroup.Evacuee:
                // A troubled giver system is itself a war or crisis system, so this also keeps an evacuation from staying in it.
                return phase is null&&!Crisis(context,destination);
            case NativePassengerGroup.Leisure:
                return !ControllerStates(context,destination).Any(LeisureAvoids.Contains);
            default:
                return true;
        }
    }
    /// <summary>
    /// Whether an accepted passenger mission may be redirected to a stored war fallback (<see cref="NativeWarAdapt.AfterProgress"/>): the matrix of
    /// <see cref="Allows"/> on what the fallback recorded (its system's war phase now, its controlling faction's state at placement). A Recovery system closes it
    /// to evacuees; an evacuation-crisis or leisure-avoided state of the controller closes it to evacuees or leisure travellers.
    /// </summary>
    internal static bool AllowsFallback(NativeThargoidWar? war,NativePassengerGroup group,NativeMissionFallback fallback,ulong giverSystem)
    {
        var phase=war is {Configured:true}?war.PhaseOf(fallback.System,fallback.SystemName,giverSystem):null;
        if(phase==NativeThargoidWarPhase.Controlled)return false;
        if(UnderAttack(phase))return group is NativePassengerGroup.Relief or NativePassengerGroup.Security;
        var state=new string(fallback.State.Where(char.IsAsciiLetter).ToArray());
        return group switch
        {
            NativePassengerGroup.Evacuee=>phase is null&&!(StateNeeds.Crises.TryGetValue(MarketModel.NormalizeState(state),out var crisis)&&crisis.Evacuation>0),
            NativePassengerGroup.Leisure=>!LeisureAvoids.Contains(state),
            _=>true,
        };
    }
    /// <summary>Whether a war redirect leaves this mission where it is (owner 2026-11-21): relief and armed staff carried into an Alert or Invasion system on
    /// purpose stay bound there; a Controlled system still redirects them.</summary>
    internal static bool StaysInTheWar(NativePassengerGroup group,NativeThargoidWarPhase phase)=>
        group is NativePassengerGroup.Relief or NativePassengerGroup.Security&&phase is NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion;
    /// <summary>Every state of the destination's controlling faction, letters only: its primary state and its active states from the system's pack row; without that
    /// row (or the faction in it), the destination's recorded state alone.</summary>
    internal static IEnumerable<string> ControllerStates(NativeMissionContext context,NativeMissionDestination destination)
    {
        static string Letters(string state)=>new(state.Where(char.IsAsciiLetter).ToArray());
        if(context.SystemOf?.Invoke(destination.System)?.Factions.FirstOrDefault(value=>value.Name==destination.Faction.Name) is {} faction)
            return faction.ActiveStates.Prepend(faction.State).Select(Letters);
        return [Letters(destination.State)];
    }
    /// <summary>A sightseeing or expedition stop in this system: never in a system under Thargoid attack (the official objective-41 states).</summary>
    internal static bool TourStop(NativeMissionContext context,ulong system,string systemName)=>!UnderAttack(Phase(context,system,systemName));
    /// <summary>Whether an evacuation may start at this board's giver: a BGS evacuation crisis in the giver system or a Thargoid war there (any phase), or the test mode.</summary>
    internal static bool EvacuationOrigin(NativeMissionContext context)=>NativeCrisisMissions.Test(context)||NativeCrisisMissions.Crisis(context)>0
        ||Phase(context,context.System,context.SystemName) is not null;
}
