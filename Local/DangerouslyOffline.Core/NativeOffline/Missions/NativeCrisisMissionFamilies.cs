using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Which wording the "evacuate the wounded" family WND-01 uses (<see cref="NativeCrisisMissions.WordingVariable"/>).</summary>
internal enum NativeWoundedWording{Wounded,Refugee}

/// <summary>
/// The first batch of docs/MISSION-REGISTRY.md (section 5): new wording and two new shapes on proven chains, each its own opt-in family (group key <see cref="GroupKey"/>).
/// Every family is INFERRED (none has a live run; test T1 gates the unseen names), carries the analogue's captured template id, and sits on two board passes after every
/// other one (<see cref="ShipPass"/>, <see cref="LoungePass"/>) with the shared offer bound, so a default board and every earlier family's draws do not change.
/// Each name is chosen once and stored on the offer (<see cref="NativeMissionOffer.Variant"/>); a later state change never renames an offer or an accepted mission.
/// <para>POLICY shared: at most one offer per giver and family; a family with several names offers only for a giver (or destination) the registry's condition names; in the
/// mission test mode the giver condition is skipped so a tester can try the family at any station.</para>
/// </summary>
internal static class NativeCrisisMissions
{
    /// <summary>Own board passes after every earlier one: the ship-board families and the lounge families (the ledger's board bound counts both).</summary>
    internal const int ShipPass=22,LoungePass=23,LastPass=LoungePass;
    /// <summary>Group opt-in key (any case): every family of the batch.</summary>
    internal const string GroupKey="CrisisMissions";
    internal static bool Member(NativeMissionFamily family)=>family.BoardPass is ShipPass or LoungePass;
    /// <summary>Owner switch for WND-01 (owner decision 6, 2026-11-09): "wounded" (default) offers the wounded cargo job; "refugee" stops it and offers the refugee passenger wording under the same conditions (for when the client turns out to show the Thargoid _spawn line).</summary>
    internal const string WordingVariable="EDO_MISSION_WOUNDED_WORDING";
    private static readonly Lazy<NativeWoundedWording> wording=new(()=>ParseWording(Environment.GetEnvironmentVariable(WordingVariable)));
    internal static NativeWoundedWording ConfiguredWording=>wording.Value;
    internal static NativeWoundedWording ParseWording(string? value)=>string.Equals(value?.Trim(),"refugee",StringComparison.OrdinalIgnoreCase)?NativeWoundedWording.Refugee:NativeWoundedWording.Wounded;

    /// <summary>Companion families that a key opts in or out with it (the same chain, split by the wire shape).</summary>
    internal static IEnumerable<string> Companions(string key)=>key switch
    {
        NativeWoundedEvacuationFamily.FamilyKey=>[NativeWoundedRefugeeFallbackFamily.FamilyKey],
        NativeIllegalEvacuation.Key=>[NativeIllegalEvacuation.ReturnKey],
        NativeIllegalEvacuation.ReturnKey=>[NativeIllegalEvacuation.Key],
        _=>[],
    };

    internal static bool Test(NativeMissionContext context)=>context.Test is {Enabled:true};
    /// <summary>The stored name when it is one of <paramref name="variants"/>, else the fallback.</summary>
    internal static string Stored(IReadOnlyList<NativeStateVariants.Variant> variants,NativeMissionOffer offer,string fallback)=>variants.Any(value=>value.Name==offer.Variant)?offer.Variant:fallback;
    /// <summary>The first variant whose state selector is <paramref name="state"/> (pack spelling, letters only, any case), else null.</summary>
    internal static string? ForState(IReadOnlyList<NativeStateVariants.Variant> variants,string state)
    {
        var letters=new string(state.Where(char.IsAsciiLetter).ToArray());
        return variants.FirstOrDefault(value=>value.By==NativeStateVariants.Selector.State&&value.Match.Equals(letters,StringComparison.OrdinalIgnoreCase))?.Name;
    }
    private static NativeStateVariants.Variant[] Rows(string prefix,NativeStateVariants.Selector by,params string[] matches)=>
        [..matches.Select(value=>new NativeStateVariants.Variant(prefix+"_"+value,value,by))];
    /// <summary>The state-selected rows of a template name (the name spelt as the state, title case as captured).</summary>
    internal static NativeStateVariants.Variant[] StateRows(string prefix,params string[] states)=>Rows(prefix,NativeStateVariants.Selector.State,states);

    // ---------------------------------------------------------------- crisis conditions (docs/MISSION-REGISTRY.md 4.1, POLICY)
    /// <summary>POLICY: a major system (no crisis) shows the job on a low share of boards, so most large systems keep ordinary boards.</summary>
    internal const long MajorPopulation=1_000_000_000;
    internal const uint MajorOneIn=8;
    /// <summary>The evacuation factor of the giver system: the liveBoard value when it is on (cap included), else the same factor from the pack's own states (0: no crisis).</summary>
    internal static double Crisis(NativeMissionContext context)=>context.Live?.Evacuation??Math.Min(NativeLiveBoardOptions.Default.EvacuationCap,StateNeeds.Evacuation(context.Economy));
    /// <summary>Whether the evacuation shows on this board: a crisis, or a major system on a low share of boards. The share is decided once per board and system (a hash of the system and the board time bucket), never per giver, and draws nothing.</summary>
    internal static bool Appears(NativeMissionContext context)=>Test(context)||Crisis(context)>0
        ||context.Economy?.Population>=MajorPopulation&&BoardShare(context)%MajorOneIn==0;
    // Local crisis opportunities still change every half hour. Reopening a station or refreshing ordinary offers does not advance the crisis.
    internal const long CrisisWindowSeconds=1800;
    internal static ulong BoardShare(NativeMissionContext context)=>unchecked(context.System*2654435761UL^(ulong)(context.Now/CrisisWindowSeconds)*11400714819323198485UL)>>32;
    /// <summary>The evacuation reward of a medical job: the crisis factor (1 in a calm major system) and the medical premium.</summary>
    internal const double MedicalPremium=1.15;
    internal static double MedicalReward(NativeMissionContext context,double reward)=>Math.Round(reward*Math.Max(1,Crisis(context))*MedicalPremium);
    /// <summary>POLICY: destinations in no evacuation crisis themselves (the system reads only already loaded data); empty when none is calm.</summary>
    internal static NativeMissionDestination[] Calm(NativeMissionContext context,IEnumerable<NativeMissionDestination> destinations)=>
        [..destinations.Where(value=>StateNeeds.Evacuation(context.SystemOf?.Invoke(value.System))<=0)];

    // ---------------------------------------------------------------- the medical destination ranker (owner decision 2, shared by WND-01 and PAX-03)
    internal const int MedicalTop=3;
    internal const string AdvancedMedicines="AdvancedMedicines",ProgenitorCells="ProgenitorCells";
    /// <summary>
    /// The medical destinations of the board's own pool (owner decision 2026-11-09: the 8 nearest systems, a station selling Advanced Medicines or Progenitor Cells, High Tech preferred): calm stations
    /// other than the giver's, the top <see cref="MedicalTop"/> by <see cref="MedicalScore"/>. Empty when none qualifies (no offer; the ordinary evacuation stays). In test mode the calm list instead,
    /// so a tester can try the family anywhere.
    /// </summary>
    internal static IReadOnlyList<NativeMissionDestination> MedicalDestinations(NativeMissionContext context,IEnumerable<NativeMissionDestination> destinations)
    {
        var calm=Calm(context,destinations.Where(value=>value.Market!=context.Market));
        NativeMissionDestination[] ranked=[..calm.Select(value=>(Destination:value,Score:MedicalScore(context,value))).Where(row=>row.Score>0)
            .OrderByDescending(row=>row.Score).ThenBy(row=>row.Destination.Market).Take(MedicalTop).Select(row=>row.Destination)];
        return ranked.Length==0&&Test(context)?calm:ranked;
    }
    /// <summary>0 for a station that sells neither good; else the goods it sells, High Tech first (POLICY), with a small factor for population and a Security that is not Low.</summary>
    internal static double MedicalScore(NativeMissionContext context,NativeMissionDestination destination)
    {
        if(context.SystemOf?.Invoke(destination.System) is not {} system||system.Market(destination.Market) is not {} market)return 0;
        bool Sells(string symbol)=>NativeMissionCommodities.Reference.IdForSymbol(symbol) is {} id&&market.Commodities.Any(row=>row.CommodityId==id&&row.Supply>0&&row.BuyPrice>0);
        var goods=(Sells(AdvancedMedicines)?1:0)+(Sells(ProgenitorCells)?1:0);
        if(goods==0)return 0;
        var high=new string(market.PrimaryEconomy.Where(char.IsAsciiLetter).ToArray()).EndsWith("HighTech",StringComparison.OrdinalIgnoreCase);
        return goods+(high?2:0)+(system.Population>=MajorPopulation?0.25:0)+(system.Security.Contains("Low",StringComparison.OrdinalIgnoreCase)?0:0.25);
    }

    // ---------------------------------------------------------------- shortage rule (docs/ECONOMY-LIVE.md section 5, StateNeeds)
    /// <summary>Whether a good fits a crisis wording: a state that lists needs takes only a good of those needs; a state without a row (Retreat) any good.</summary>
    internal static bool GoodFits(string state,string symbol)=>!StateNeeds.Lists(state)||NativeMissionCommodities.Crisis(MarketModel.NormalizeState(state),symbol);
}

/// <summary>
/// COU-01 "CourierCrisis": Mission_Courier_CivilUnrest / _Famine / _Outbreak / _Investment for a giver in that state (_Bust passed test T1 and was dropped for its Russian title), beside the base courier 79960 (owner rule: additive only). INFERRED from Courier
/// (captured end to end: graph, options, far-station bonus, results); each name has the 28-key set of the served Mission_Courier_Expansion (build 334925, EN and RU). Reward: the base courier.
/// </summary>
internal sealed class NativeCourierCrisisFamily:NativeCourierFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=NativeCrisisMissions.StateRows("Mission_Courier","CivilUnrest","Famine","Outbreak","Investment");
    public override string Key=>"CourierCrisis";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,Template);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        // The base generation's second offer: no extra draw, and a different destination from the first offer when the pool allows.
        foreach(var offer in base.Generate(context,giver,ordinal).TakeLast(1)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>
/// DEL-01 "DeliveryCrisis": Mission_Delivery_Famine / _Outbreak / _CivilUnrest / _Investment / _Retreat for a destination in that state with a cargo it needs, beside the base delivery 79966 (owner decision 1:
/// additive offers only). INFERRED from Delivery (captured end to end). Conditions: the destination faction's state names the offer (the wing rule); with liveBoard the same scored pick as the base
/// (<see cref="NativeLiveBoard.Delivery"/>) chooses the cargo and scarcity; the cargo must fit the state's needs (<see cref="NativeCrisisMissions.GoodFits"/>), so a board without such a load offers nothing.
/// </summary>
internal sealed class NativeDeliveryCrisisFamily:NativeDeliveryFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=NativeCrisisMissions.StateRows("Mission_Delivery","Famine","Outbreak","CivilUnrest","Investment","Retreat");
    public override string Key=>"DeliveryCrisis";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,Template);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Delivery";
    public override bool EngineerInvite=>false;
    /// <summary>Non-live cargo: a table row that fits the one destination's state (the whole table when none fits).</summary>
    protected override string PickCargo(NativeMissionContext context,uint draw)
    {
        var state=context.Destinations.Count==1?context.Destinations[0].State:"";
        var fits=CargoTable.Where(symbol=>NativeCrisisMissions.GoodFits(state,symbol)).ToArray();
        return fits.Length>0?fits[draw%(uint)fits.Length]:base.PickCargo(context,draw);
    }
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var test=NativeCrisisMissions.Test(context);
        NativeMissionDestination[] candidates=[..context.Destinations.Where(value=>value.Market!=context.Market&&value.Faction.Id!=giver.Id&&(test||NativeCrisisMissions.ForState(Variants,value.State) is not null))];
        if(candidates.Length==0)yield break;
        var destination=candidates[BitConverter.ToUInt32(context.Random(4))%(uint)candidates.Length];
        var name=NativeCrisisMissions.ForState(Variants,destination.State)??Template;
        foreach(var offer in base.Generate(context with{Destinations=[destination]},giver,ordinal).Take(1))
        {
            if(!test&&!NativeCrisisMissions.GoodFits(destination.State,offer.CargoCommodity))yield break;
            offer.Variant=name;yield return offer;
        }
    }
}

/// <summary>
/// COL-01 "CollectCrisis": Mission_Collect_Bust / _CivilUnrest / _Famine / _Outbreak / _Investment / _Retreat for a giver in that state, on the Collect 79954 chain (INFERRED from Mining; each name has the key
/// set of the served Mission_Collect_CivilWar and _CivilLiberty). Conditions: the giver's state; the good follows the crisis (with liveBoard <see cref="NativeLiveBoard.Bring"/> and the scarcity; without it a
/// row of the official list that fits); Famine and Outbreak take only a fitting good, so a board without one offers nothing. Civil Unrest, Bust, Investment and Retreat keep any good (EVIDENCE: official Civil Unrest collects carried goods outside the need table).
/// </summary>
internal sealed class NativeCollectCrisisFamily():NativeCollectFamily(wing:false)
{
    internal static readonly NativeStateVariants.Variant[] Variants=NativeCrisisMissions.StateRows("Mission_Collect","Bust","CivilUnrest","Famine","Outbreak","Investment","Retreat");
    private static bool Strict(string state)=>state.Equals("Famine",StringComparison.OrdinalIgnoreCase)||state.Equals("Outbreak",StringComparison.OrdinalIgnoreCase);
    public override string Key=>"CollectCrisis";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,Template);
    protected override string HandInTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Collect";
    public override bool EngineerInvite=>false;
    protected override string[] Commodities(NativeMissionContext context,StarsystemFaction giver)
    {
        var state=NativePassengerFamily.GiverState(context,giver);var all=base.Commodities(context,giver);
        if(!Strict(state))return all;
        var fits=all.Where(symbol=>NativeCrisisMissions.GoodFits(state,symbol)).ToArray();
        return fits.Length>0?fits:all;
    }
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        var state=NativePassengerFamily.GiverState(context,giver);
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            if(!NativeCrisisMissions.Test(context)&&Strict(state)&&!NativeCrisisMissions.GoodFits(state,offer.CargoCommodity))yield break;
            offer.Variant=name;yield return offer;
        }
    }
}

/// <summary>
/// RES-01 "RescueCrisis": Mission_Rescue_Elections for a giver in that state and _Cooperative for a Cooperative giver, on the
/// Rescue 80127 chain (INFERRED; each name has the rescue keys the handler composes). The other crisis names were dropped for their Russian titles (docs/MISSION-REGISTRY.md section 8). Mission_Rescue_Elections carries the official "_Elections" cargo (DiplomaticBag ×6 or PoliticalPrisoner ×3, <see cref="NativeRescueFamily.ElectionCargo"/>; EVIDENCE 30/30 offers, never Hostage), _Cooperative the base Hostage ×6 (POLICY, no offer seen); the name's own panels and inboxes;
/// the rescue's liveBoard aid gate does not apply (the wording's own state decides).
/// </summary>
internal sealed class NativeRescueCrisisFamily:NativeRescueFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        new("Mission_Rescue_Elections","Election",NativeStateVariants.Selector.State),
        new("Mission_Rescue_Cooperative","Cooperative",NativeStateVariants.Selector.Government),
    ];
    public override string Key=>"RescueCrisis";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,Template);
    protected override string ObjectiveTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Rescue";
    public override bool EngineerInvite=>false;
    protected override bool Offered(NativeMissionContext context)=>true;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in GenerateRescue(context,giver,elections:name==Variants[0].Name)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>
/// ILL-03 "EvacuationIllegalExtraction" (owner decision 3, the cheap variant): Mission_Rescue_Elections with hostages from a signal source, for a giver in Lockdown, Civil Unrest, War or Civil War, on the Rescue 80127 chain.
/// A separate key from RES-01 (which serves the same name at an Election giver) because the condition and the reward differ. POLICY: #reward +20%; Hostage ×6 by the owner decision (the official "_Elections" cargo is served by RES-01 only); consequence reputation only (owner decision 4; the base chain has no fine and this server never sets Wanted).
/// </summary>
internal sealed class NativeIllegalExtractionFamily:NativeRescueFamily
{
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    internal const string Name="Mission_Rescue_Elections";
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        new(Name,"Lockdown",NativeStateVariants.Selector.State),new(Name,"CivilUnrest",NativeStateVariants.Selector.State),
        new(Name,"War",NativeStateVariants.Selector.State),new(Name,"CivilWar",NativeStateVariants.Selector.State),
    ];
    public override string Key=>"EvacuationIllegalExtraction";
    public override string Template=>Name;
    public override string TemplateFor(NativeMissionOffer offer)=>Name;
    protected override string ObjectiveTemplate(NativeMissionOffer offer)=>Name;
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Rescue";
    public override bool EngineerInvite=>false;
    protected override bool Offered(NativeMissionContext context)=>true;
    protected override double RewardScale=>1.2;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is null)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.Variant=Name;yield return offer;}
    }
}

/// <summary>
/// SMU-01 "SmuggleCrisis": Mission_Smuggle_Boom / _Bust / _Famine / _Outbreak / _Retreat / _CivilLiberty for a giver in that state and the base smuggling wording for an Empire or Federation giver,
/// on the Smuggle 80142 chain (INFERRED from Delivery; each name has the 30-key set of the served Mission_Smuggle_Anarchy). POLICY (owner decision 4): an abandon, failure or scan costs reputation only, so no cash fine, no fine warning. Not served: the _BLOPS names (they need a #blopsdestination this chain never sends and describe another job)
/// and _Construction (no selector known), and _Lockdown (its Russian title, docs/MISSION-REGISTRY.md section 8).
/// </summary>
internal sealed class NativeSmuggleCrisisFamily:NativeSmuggleWordingFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_Smuggle","Boom","Bust","Famine","Outbreak","Retreat","CivilLiberty"),
        ..NativeStateVariants.Aligned("Mission_Smuggle_Anarchy"),
    ];
    protected override IReadOnlyList<NativeStateVariants.Variant> Names=>Variants;
    public override string Key=>"SmuggleCrisis";
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
}

/// <summary>Shared by the smuggling name families (SMU-01 and its covert names): the giver selects a stored name on the Smuggle 80142 chain, reputation-only consequences (owner decision 4: no cash fine and no fine warning).</summary>
internal abstract class NativeSmuggleWordingFamily:NativeSmuggleFamily
{
    protected abstract IReadOnlyList<NativeStateVariants.Variant> Names{get;}
    public override string Template=>Names[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Names,offer,base.Template);
    public override string? InferredFrom=>"Smuggle";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Names) is not {} name)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.Variant=name;offer.CashFine=0;yield return offer;}
    }
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        var applied=base.TestParameters(offer,settings,context);
        offer.CashFine=0;
        return applied;
    }
    /// <summary>The 80142 records without the fine warning (the chain has no fine record of its own).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>[..base.OfferParams(offer).Where(value=>value.Value.ToString()!=NativeTwRescueFamily.FineWarning)];
}

/// <summary>
/// SAL-01 "SalvageCrisis": Mission_Salvage_CivilWar / _Expansion / _Famine / _Outbreak / _Retreat / _War for a giver in that state, _Colony for that station economy (_CivilUnrest and _Refinery dropped for their Russian titles), the base recovery wording for an
/// Empire or Federation giver, on the Salvage 80130 chain (the 27-key set of the served base name). The commodity table stays, except _Expansion, which carries its
/// official cargo and reward factor (<see cref="NativeSalvageFamily.ExpansionCargo"/>; EVIDENCE: never a black box on 47 official offers).
/// </summary>
internal sealed class NativeSalvageCrisisFamily:NativeSalvageFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_Salvage","CivilWar","Expansion","Famine","Outbreak","Retreat","War"),
        new("Mission_Salvage_Colony","Colony",NativeStateVariants.Selector.Economy),
        ..NativeStateVariants.Aligned("Mission_Salvage"),
    ];
    /// <summary>The name with its own official cargo (<see cref="NativeSalvageFamily.ExpansionCargo"/>).</summary>
    internal const string ExpansionName="Mission_Salvage_Expansion";
    public override string Key=>"SalvageCrisis";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,base.Template);
    protected override string ObjectiveTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Salvage";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in GenerateSalvage(context,giver,expansion:name==ExpansionName)){offer.Variant=name;yield return offer;}
    }
    /// <summary>The "_Expansion" name whatever the giver's state (an intervention offer, NativeInterventionPass): its official cargo and reward factor.</summary>
    internal IEnumerable<NativeMissionOffer> Expansion(NativeMissionContext context,StarsystemFaction giver)
    {
        foreach(var offer in GenerateSalvage(context,giver,expansion:true)){offer.Variant=ExpansionName;yield return offer;}
    }
}

/// <summary>
/// MAS-01 "MassacreCrisis": Mission_Massacre_Legal_Bust / _CivilUnrest / _Outbreak / _Expansion for a giver in that state (_Famine dropped for its Russian title), _PrisonColony for that government, and the base legal military wording for an Empire or Federation giver, on the MassacreSolo 79996 chain (INFERRED from 80001; each name has the 37-key set of the served Mission_Massacre_Legal_Military). Reward: the 79996 fit.
/// </summary>
internal sealed class NativeMassacreCrisisFamily():NativeMassacreVariantFamily(NativeMassacreVariant.SoloLegal)
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_Massacre_Legal","Bust","CivilUnrest","Outbreak","Expansion"),
        new("Mission_Massacre_Legal_PrisonColony","PrisonColony",NativeStateVariants.Selector.Government),
        ..NativeStateVariants.Aligned("Mission_Massacre_Legal_Military"),
    ];
    public override string Key=>"MassacreCrisis";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(Variants,offer,base.Template);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"MassacreSolo";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>
/// WND-01 "EvacuationWounded" (docs/MISSION-REGISTRY.md 4.1, owner decision 6): Mission_TW_Rescue_Alert / _UnderAttack / _Burning outside the war: carry escape pods to a station selling medicine. A small family on the Delivery 79966 shape
/// (INFERRED from Delivery: depot at the giver, drop-off and turn-in at the destination), category 55, built on <see cref="NativeDeliveryFamily"/> and not on the Thargoid-war family (no war file, no EDO_TW_WAR, no group key, no war tip row, no war-file reward scale).
/// Conditions: a crisis in the giver system or, rarely, a major system; a medical destination from the 8-system pool (<see cref="NativeCrisisMissions.MedicalDestinations"/>). Reward: the 79966 fit × crisis factor × 1.15 (POLICY); no cash fine (pods are mission cargo).
/// The name follows the crisis factor (POLICY): at least 2 Burning, at least 1.5 UnderAttack, else Alert. The _spawn line of these names mentions Thargoids; the server never emits it (UNPROVEN whether the client shows it: <see cref="NativeCrisisMissions.WordingVariable"/>).
/// </summary>
internal sealed class NativeWoundedEvacuationFamily:NativeDeliveryFamily
{
    internal const string FamilyKey="EvacuationWounded";
    internal const string Alert=NativeTwRescueFamily.Stem+"Alert",UnderAttack=NativeTwRescueFamily.Stem+"UnderAttack",Burning=NativeTwRescueFamily.Stem+"Burning";
    private static readonly string[] names=[Alert,UnderAttack,Burning];
    private static readonly string[] pods=[NativeTwRescueFamily.Pod];
    internal static IReadOnlyList<string> Names=>names;
    internal static string NameFor(double crisis)=>crisis>=2?Burning:crisis>=1.5?UnderAttack:Alert;
    public override string Key=>FamilyKey;
    public override string Template=>Alert;
    public override string ShortName=>"Delivery";
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Delivery";
    public override bool EngineerInvite=>false;
    public override NativeMissionRewardLayout? RewardLayout=>null;
    protected override bool LiveTrade=>false;
    protected override (int Units,double Reputation,int RepFine,int Weight)[] TierTable=>NativeTwRescueFamily.PodTiers;
    protected override string[] CargoTable=>pods;
    protected override int TestUnits(int units)=>1+(int)((uint)units%2);
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>names.Contains(offer.Variant)?offer.Variant:Template;
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeCrisisMissions.MedicalReward(context,reward);
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.Wounded!=NativeWoundedWording.Wounded||!NativeCrisisMissions.Appears(context))yield break;
        var ranked=NativeCrisisMissions.MedicalDestinations(context,context.Destinations.Where(value=>value.Faction.Id!=giver.Id));
        if(ranked.Count==0)yield break;
        var name=NameFor(NativeCrisisMissions.Crisis(context));
        foreach(var offer in base.Generate(context with{Destinations=ranked},giver,ordinal).Take(1)){offer.Variant=name;offer.CashFine=0;yield return offer;}
    }
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        var applied=base.TestParameters(offer,settings,context);
        offer.CashFine=0;
        return applied;
    }
    /// <summary>The 79966 params without the fine record and fine warning (no war tip: this is not the war family).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>[..base.OfferParams(offer).Where(value=>value.Type!=44&&value.Value.ToString()!=NativeTwRescueFamily.FineWarning)];
}

/// <summary>
/// PAX-02 "EvacuationNames": Mission_PassengerBulk_Evacuation_REFUGEE_LEAVING / _PRISONEROFWAR_LEAVING / _TOURIST_LEAVING on the evacuation 80095 (INFERRED from PassengerBulk 80094; each name has the served evacuation key set; _TOURIST_LEAVING lacks only the
/// unused _spawn line). Condition: a crisis in the giver system from the pack's own states, on and off liveBoard (stricter than the base family, which offers anywhere without liveBoard); destinations calm when any is. Reward: the 80095 fit × crisis factor.
/// </summary>
internal class NativeEvacuationNamesFamily:NativePassengerEvacuationFamily
{
    private static PassengerVariant Row(string name,string type)=>new(name,type,1,60,120,false,NativeMissionServices.InteractionUp,false,true,[(1,4),(2,7)],MinimumLevel:5,MaximumLevel:6);
    internal const string RefugeeName="Mission_PassengerBulk_Evacuation_REFUGEE_LEAVING";
    internal static readonly PassengerVariant[] Names=[Row(RefugeeName,"Refugee"),Row("Mission_PassengerBulk_Evacuation_PRISONEROFWAR_LEAVING","POW"),Row("Mission_PassengerBulk_Evacuation_TOURIST_LEAVING","Tourist")];
    public override string Key=>"EvacuationNames";
    public override string Template=>Names[0].Name;
    public override int BoardPass=>NativeCrisisMissions.LoungePass;
    public override string? InferredFrom=>"PassengerEvacuation";
    public override bool EngineerInvite=>false;
    protected override PassengerVariant[] VariantTable=>Names;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        // A crisis or a Thargoid war in the giver system (docs/MISSION-LOGIC-SPEC.md section 17); the destination rules of the base generation keep war and crisis systems out.
        if(!NativePassengerDestinationPolicy.EvacuationOrigin(context))yield break;
        NativeMissionDestination[] calm=NativeCrisisMissions.Calm(context,context.Destinations);
        foreach(var offer in BaseGenerate(context with{Destinations=calm.Length>0?calm:context.Destinations},giver,ordinal).Take(1))yield return offer;
    }
    protected override double ScaledReward(NativeMissionContext context,double reward)=>Math.Round(reward*Math.Max(1,NativeCrisisMissions.Crisis(context)));
    /// <summary>Calm stations when any is, as <see cref="Generate"/> draws them.</summary>
    internal override IReadOnlyList<NativeMissionDestination> WarFallbackPool(NativeMissionContext context,IReadOnlyList<NativeMissionDestination> pool)
    {
        var calm=NativeCrisisMissions.Calm(context,pool);
        return calm.Length>0?calm:pool;
    }
}

/// <summary>
/// PAX-03 "EvacuationMedical": the refugee evacuation of <see cref="NativeEvacuationNamesFamily"/> routed to a medical destination (<see cref="NativeCrisisMissions.MedicalDestinations"/>). Conditions: a crisis or a major system (POLICY). Reward: the 80095 fit × crisis factor × 1.15.
/// </summary>
internal class NativeMedicalEvacuationFamily:NativeEvacuationNamesFamily
{
    internal const string FamilyKey="EvacuationMedical";
    internal static readonly PassengerVariant[] Medical=[Names[0]];
    public override string Key=>FamilyKey;
    public override string Template=>Names[0].Name;
    protected override PassengerVariant[] VariantTable=>Medical;
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeCrisisMissions.MedicalReward(context,reward);
    /// <summary>Only the medical destinations (the ranker of <see cref="Generate"/>): a medical evacuation is never redirected to a station without medicines.</summary>
    internal override IReadOnlyList<NativeMissionDestination> WarFallbackPool(NativeMissionContext context,IReadOnlyList<NativeMissionDestination> pool)=>
        NativeCrisisMissions.MedicalDestinations(context,pool);
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeCrisisMissions.Appears(context))yield break;
        var ranked=NativeCrisisMissions.MedicalDestinations(context,context.Destinations);
        if(ranked.Count==0)yield break;
        foreach(var offer in BaseGenerate(context with{Destinations=ranked},giver,ordinal).Take(1))yield return offer;
    }
}

/// <summary>The fallback of WND-01 (owner decision 6): the same passenger job as <see cref="NativeMedicalEvacuationFamily"/>, offered only while <see cref="NativeWoundedWording.Refugee"/> is set, so the one setting switches the wounded job to the refugee wording. Not offered while "EvacuationMedical" itself is opted in (the job would be listed twice).</summary>
internal sealed class NativeWoundedRefugeeFallbackFamily:NativeMedicalEvacuationFamily
{
    internal const string FamilyKey="EvacuationWoundedRefugee";
    public override string Key=>FamilyKey;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>context.Wounded==NativeWoundedWording.Refugee&&!context.MedicalEvacuationEnabled?base.Generate(context,giver,ordinal):[];
}

/// <summary>
/// PAX-05 "PassengerVIPCrisis": 24 Mission_PassengerVIP_&lt;role&gt;_&lt;STATE&gt; names selected by the giver's state, additive on the VIP 80099 chain (INFERRED; each name has the 83-key set of the served _CEO_BOOM, some without the unused _spawn line). The cabin classes follow the captured role (POLICY where a role has none).
/// Not served: _Whistleblower_CIVILUNREST (its only captured sibling is the wanted record form, and the owner forbids Wanted from mission text) and _Whistleblower_ELECTION (the same).
/// </summary>
internal sealed class NativeVipCrisisFamily():NativePassengerVipFamily(conflict:false)
{
    private static PassengerVariant Row(string suffix,string type,int cabin)=>VipVariants[0] with{Name="Mission_PassengerVIP_"+suffix,Type=type,CabinClass=cabin};
    internal static readonly IReadOnlyDictionary<string,PassengerVariant[]> ByState=new Dictionary<string,PassengerVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Outbreak"]=[Row("Doctor_OUTBREAK","Medical",1),Row("HeadofState_OUTBREAK","HeadOfState",3),Row("Criminal_OUTBREAK","Criminal",2),Row("Scientist_OUTBREAK","Scientist",1),Row("Terrorist_OUTBREAK","Terrorist",1)],
        ["Famine"]=[Row("Doctor_FAMINE","Medical",1),Row("HeadofState_FAMINE","HeadOfState",3),Row("Criminal_FAMINE","Criminal",2),Row("Scientist_FAMINE","Scientist",1)],
        ["Bust"]=[Row("Doctor_BUST","Medical",1),Row("HeadofState_BUST","HeadOfState",3),Row("Criminal_BUST","Criminal",2),Row("General_BUST","Soldier",2),Row("CEO_BUST","Business",3)],
        ["CivilUnrest"]=[Row("Doctor_CIVILUNREST","Medical",1),Row("HeadofState_CIVILUNREST","HeadOfState",3),Row("Criminal_CIVILUNREST","Criminal",2),Row("Terrorist_CIVILUNREST","Terrorist",1)],
        ["War"]=[Row("HeadofState_WAR","HeadOfState",3)],
        ["CivilWar"]=[Row("Criminal_CIVILWAR","Criminal",2),Row("General_CIVILWAR","Soldier",2)],
        ["Election"]=[Row("Tourist_ELECTION","Tourist",2),Row("Politician_ELECTION","Politician",3),Row("Celebrity_ELECTION","MinorCelebrity",3)],
    };
    internal static readonly PassengerVariant[] All=[..ByState.Values.SelectMany(value=>value)];
    public override string Key=>"PassengerVIPCrisis";
    public override string Template=>All[0].Name;
    public override int BoardPass=>NativeCrisisMissions.LoungePass;
    public override string? InferredFrom=>"PassengerVIP";
    public override bool EngineerInvite=>false;
    protected override bool Routed=>false;
    protected override PassengerVariant[] VariantTable=>All;
    protected override PassengerVariant[] VariantsFor(string state)=>ByState.TryGetValue(state,out var variants)?variants:[All[0]];
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeCrisisMissions.Test(context)&&!ByState.ContainsKey(GiverState(context,giver)))yield break;
        foreach(var offer in base.Generate(context,giver,ordinal).Take(1))yield return offer;
    }
}

/// <summary>
/// ILL-01 (docs/MISSION-REGISTRY.md 4.2, design A, owner decision 3): the two-step illegal evacuation. Leg 1 is a courier to station B (<see cref="NativeIllegalEvacuationFamily"/>); its turn-in reserves a passenger offer on the commander's lounge at B back to the giver
/// (<see cref="NativeIllegalEvacuationReturnFamily"/>, persisted in <see cref="NativeMissionLedger.Reservations"/>); leg 2 is an ordinary VIP passenger mission with a shared deadline.
/// <para>POLICY: most of the pay (80%) on leg 2; leg 1 is priced as a quarter of leg 2. No Wanted status (owner decision 4): the return offer uses the plain VIP record "+1+0", never the wanted form, and the only illegal mark is the Mission_Illegal_Warning row.</para>
/// </summary>
internal static class NativeIllegalEvacuation
{
    internal const string Key="EvacuationIllegal",ReturnKey="EvacuationIllegalReturn";
    /// <summary>POLICY: station B is within this many light years (the same or a nearby system of the pool).</summary>
    internal const double NearLy=20;
    /// <summary>POLICY: leg 2 has at least this long after the leg-1 turn-in.</summary>
    internal const long MinimumReturnSeconds=3*3600;
    internal const double ReputationBase=2.97;
    /// <summary>The leg-1 giver states and their courier names (the one new name, _CivilUnrest, is the COU-01 name; the others are served).</summary>
    internal static readonly NativeStateVariants.Variant[] Variants=NativeCrisisMissions.StateRows("Mission_Courier","Lockdown","CivilUnrest","War","CivilWar");
    /// <summary>The criminal VIP name of leg 2 for the leg-1 giver's state (POLICY: civil war for a war, civil unrest otherwise).</summary>
    internal static string ReturnName(string state)=>new string(state.Where(char.IsAsciiLetter).ToArray()).ToLowerInvariant() is "war" or "civilwar"?NativeIllegalEvacuationReturnFamily.CivilWar:NativeIllegalEvacuationReturnFamily.CivilUnrest;
    /// <summary>The leg-2 credits: the VIP price of the return run (16 × the bulk fit with the far-station bonus).</summary>
    internal static double ReturnReward(int count,int cabin,double ly,double ls,bool vanillaLike=false)
    {
        var fit=Math.Round(16*NativePassengerFamily.Reward(count,cabin,ly,ls));
        return vanillaLike?fit:NativeFarStationReward.Scale(fit,ls);
    }

    /// <summary>The reserved return offer of a completed leg 1, not yet stamped (<see cref="NativeMissionServices"/> stamps it when placing it on B's board).</summary>
    internal static NativeMissionOffer Reserve(NativeMission mission,long now)
    {
        var o=mission.Offer;
        var expiry=Math.Max(mission.Offer.Expiry,now+MinimumReturnSeconds);
        var reward=ReturnReward(o.PassengerCount,o.CabinClass,o.DistanceLy,o.GiverMarketDistance,o.VanillaReturn);
        var offer=new NativeMissionOffer
        {
            Family=ReturnKey,Expiry=expiry,ListedUntil=expiry-NativePassengerFamily.FailLeadSeconds-300,BaseReward=reward,ReservedFrom=mission.MissionId,TradeRank=o.TradeRank,
            PremiumFactor=o.VanillaReturn?1:0,
            GiverFaction=o.DestinationFaction,GiverName=o.DestinationFactionName,GiverSuperpower=o.DestinationSuperpower,
            GiverMarket=o.DestinationMarket,GiverMarketName=o.DestinationMarketName,GiverMarketDistance=o.DestinationDistance,GiverSystem=o.DestinationSystem,GiverSystemName=o.DestinationSystemName,GiverDestinationKind=o.DestinationKind,
            // The return lands at leg 1's giver: its pads (NativeMissionPads) swap with leg 1's destination's.
            GiverPad=o.DestinationPad,DestinationPad=o.GiverPad,
            DestinationMarket=o.GiverMarket,DestinationMarketName=o.GiverMarketName,DestinationDistance=o.GiverMarketDistance,DestinationSystem=o.GiverSystem,DestinationSystemName=o.GiverSystemName,DestinationKind=o.GiverDestinationKind,
            DestinationFaction=o.GiverFaction,DestinationFactionName=o.GiverName,DestinationSuperpower=o.GiverSuperpower,DistanceLy=o.DistanceLy,
            AltMarket=o.GiverMarket,AltMarketName=o.GiverMarketName,AltDistance=o.GiverMarketDistance,AltSystem=o.GiverSystem,AltSystemName=o.GiverSystemName,AlternateDestinationKind=o.GiverDestinationKind,
            SlaveryMarketName=o.GiverMarketName,SlaverySystemName=o.GiverSystemName,
            Variant=ReturnName(o.GiverState),PassengerType="Criminal",PassengerCount=o.PassengerCount,CabinClass=o.CabinClass,PassengerSeed=o.PassengerSeed,PortForm=o.GiverDestinationKind is NativeMissionDestinationKind.Port or NativeMissionDestinationKind.Settlement,
            Options=NativePassengerFamily.Options(reward,ReputationBase,false,static _=>new byte[4]),RedirectBonus=Math.Round(0.145*reward),
        };
        return offer;
    }
    /// <summary>Removes the reservation of a leg 1 (its return offer was accepted).</summary>
    internal static void Release(NativeMissionLedger ledger,ulong from)
    {
        ledger.Reservations?.RemoveAll(offer=>offer.ReservedFrom==from);
        if(ledger.Reservations is {Count:0})ledger.Reservations=null;
    }
}

/// <summary>
/// ILL-01 leg 1 "EvacuationIllegal": a courier to station B for a giver in Lockdown, Civil Unrest, War or Civil War (<see cref="NativeIllegalEvacuation.Variants"/>), B within <see cref="NativeIllegalEvacuation.NearLy"/> of the giver and not a settlement. INFERRED from Courier (captured end to end).
/// The turn-in at B reserves leg 2 (<see cref="TurnedIn"/>); abandon and expiry cost reputation only, and no return offer appears.
/// </summary>
internal sealed class NativeIllegalEvacuationFamily:NativeCourierFamily
{
    /// <summary>A quarter of the return leg's price (NativeIllegalEvacuation.ReturnReward): the far-star bonus of the giver's station (the return's destination), no planetary premium.</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>NativeFarStationReward.Multiplier(offer.GiverMarketDistance);
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    public override string Key=>NativeIllegalEvacuation.Key;
    public override string Template=>NativeIllegalEvacuation.Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions.Stored(NativeIllegalEvacuation.Variants,offer,Template);
    public override int BoardPass=>NativeCrisisMissions.ShipPass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    /// <summary>POLICY VIP party of leg 2, decided when the offer is drawn so the priced reward is exact: 2..4 passengers in economy class (accessible to a basic cabin).</summary>
    internal const int MinimumParty=2,MaximumParty=4,PartyCabin=1;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,NativeIllegalEvacuation.Variants) is not {} name)yield break;
        // The return leg (Reserve) lands at this giver: no leg 1 where the pack gives the giver no medium or large pad (NativeMissionPads; no draw).
        if(context.Economy?.Market(context.Market) is {} here&&NativeMissionPads.Rank(here)<NativeMissionPads.Medium)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        NativeMissionDestination[] near=[..context.Destinations.Where(value=>value.Market!=context.Market&&value.Faction.Id!=giver.Id&&!value.Settlement&&value.DistanceLy<=NativeIllegalEvacuation.NearLy)];
        if(near.Length==0)yield break;
        var party=MinimumParty+(int)Draw(MaximumParty-MinimumParty+1);var seed=1+Draw(3_000_000);
        foreach(var offer in base.Generate(context with{Destinations=near},giver,ordinal).Take(1))
        {
            // POLICY: leg 1 pays a quarter of the leg-2 credits (80/20 over the two legs), computed for the destination the courier drew.
            offer.VanillaReturn=context.VanillaLike;
            var reward=Math.Round(0.25*NativeIllegalEvacuation.ReturnReward(party,PartyCabin,offer.DistanceLy,context.MarketDistance,context.VanillaLike));
            offer.Variant=name;offer.BaseReward=reward;offer.Options=Options(reward);offer.PassengerCount=party;offer.CabinClass=PartyCabin;offer.PassengerSeed=seed;
            yield return offer;
        }
    }
    public override void TurnedIn(NativeMissionLedger ledger,NativeMission mission,long now)
    {
        // No return to a leg-1 giver known to have no medium or large pad (NativeMissionPads; 0 is a leg 1 placed before the pad rule, kept).
        if(mission.Offer.GiverPad is NativeMissionPads.Small)return;
        var reservations=ledger.Reservations??[];
        if(reservations.Count>=NativeMissionServices.MaximumReservations)
        {
            // POLICY: the bound is a safety net; the one nearest its deadline gives way, and leaves the board with it.
            var evicted=reservations.MinBy(value=>value.Expiry)!;
            reservations.Remove(evicted);
            ledger.Board?.Offers.RemoveAll(value=>value.ReservedFrom==evicted.ReservedFrom);
        }
        reservations.Add(NativeIllegalEvacuation.Reserve(mission,now));
        ledger.Reservations=reservations;
    }
}

/// <summary>
/// ILL-01 leg 2 "EvacuationIllegalReturn": the reserved VIP passenger offer on the lounge at station B back to the giver (Mission_PassengerVIP_Criminal_CIVILUNREST or _CIVILWAR, INFERRED from the VIP 80099 chain). Offered only through <see cref="NativeMissionLedger.Reservations"/>, never by a board pass
/// draw. Giver: B's controlling faction (in the client's scope ids at B). The plain VIP record "+1+0" and the Mission_Illegal_Warning row; never the wanted form (owner decision 4). Abandon and failure cost reputation only.
/// </summary>
internal sealed class NativeIllegalEvacuationReturnFamily():NativePassengerVipFamily(conflict:false)
{
    /// <summary>NativeIllegalEvacuation.ReturnReward: the far-star bonus of its destination, no planetary premium.</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>NativeFarStationReward.Multiplier(offer.DestinationDistance);
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    internal const string CivilUnrest="Mission_PassengerVIP_Criminal_CIVILUNREST",CivilWar="Mission_PassengerVIP_Criminal_CIVILWAR";
    private static readonly PassengerVariant[] variants=[VipVariants[0] with{Name=CivilUnrest,Type="Criminal"},VipVariants[0] with{Name=CivilWar,Type="Criminal"}];
    internal static IReadOnlyList<PassengerVariant> Variants=>variants;
    public override string Key=>NativeIllegalEvacuation.ReturnKey;
    public override string Template=>CivilUnrest;
    public override int BoardPass=>NativeCrisisMissions.LoungePass;
    public override string? InferredFrom=>"PassengerVIP";
    public override bool EngineerInvite=>false;
    protected override bool Routed=>false;
    protected override PassengerVariant[] VariantTable=>variants;
    /// <summary>A reserved offer only: the board pass draws nothing.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];
    /// <summary>The 80099 records with the illegal warning after the passenger records (the wanted warning's place); the wanted form itself is never sent.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var list=base.OfferParams(offer).ToList();
        list.Insert(3+offer.Options.Sum(option=>option.Boost==3?6:4),new("","Mission_Illegal_Warning",41,0));
        return list;
    }
    /// <summary>The usual cabin allocation; a successful accept takes the offer out of the reservation.</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        var refusal=base.Accepting(account,ledger,mission,accept,now);
        if(refusal is null)NativeIllegalEvacuation.Release(ledger,mission.Offer.ReservedFrom);
        return refusal;
    }
}
