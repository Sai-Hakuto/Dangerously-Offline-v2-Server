using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The INFERRED ship-board name variants of board pass 19 (SPACE-MISSIONS-REGISTRY.md section 4c): template names the client knows (build 334925, the
/// complete key set the analogue's chain emits, EN and RU) that no captured board offered, each served as its own opt-in family from the closest served
/// family (<see cref="NativeMissionFamily.InferredFrom"/>) and that family's captured template id (POLICY, as the Thargoid-war families,
/// docs/TW-MISSIONS-SPEC.md 4.2). Pass 19 has its own bound (<see cref="NativeMissionServices.MaximumInferredOffers"/>) after every other pass, so no
/// earlier family's draws or places move; the golden seeded board leaves it out (MissionTestModeTests.PreAnalogyGate).
/// <para>POLICY shared: a family offers only for a giver whose state, government or station economy names one of its variants (the name is stored on the
/// offer, <see cref="NativeMissionOffer.Variant"/>, so a later state change never renames an offer or a mission); in the mission test mode every giver
/// offers the family's first name, so the owner can try it at any station.</para>
/// </summary>
internal static class NativeStateVariants
{
    internal const int Pass=19;
    /// <summary>Whether a family belongs to pass 19 (the golden-board and pass tests read it).</summary>
    internal static bool Member(NativeMissionFamily family)=>family.BoardPass==Pass;

    /// <summary>One variant: the template name and the pack value that selects it (letters only, any case); never for a giver whose state is one of
    /// <paramref name="UnlessStates"/> (a state name takes precedence).</summary>
    internal sealed record Variant(string Name,string Match,Selector By,IReadOnlyList<string>? UnlessStates=null);
    /// <summary>What selects a variant. Allegiance: the superpower of the giver ("Federation", "Empire").</summary>
    internal enum Selector{State,Government,Economy,Allegiance}

    // Allegiance controls who offers the job. Only a real NavyPromotion may use the client's rank-up text.
    internal static Variant[] Aligned(string template)=>
        [new(template,"Federation",Selector.Allegiance),new(template,"Empire",Selector.Allegiance)];

    /// <summary>
    /// The variant for <paramref name="giver"/>: the first one whose state (the giver's pack state), government (the giver's pack government) or economy
    /// (the giver station's primary economy) matches; in test mode the first variant when none matches; null otherwise (no offer).
    /// </summary>
    internal static string? Pick(NativeMissionContext context,StarsystemFaction giver,IReadOnlyList<Variant> variants)
    {
        var pack=context.Economy?.Factions.FirstOrDefault(value=>value.Name==giver.Name);
        var state=Letters(pack?.State??"");
        // An empty pack government stays empty (NativeMissionFamily.Government would read it as Democracy).
        var government=pack is null||Letters(pack.Government).Length==0?"":NativeMissionFamily.Government(pack.Government);
        var economy=Letters(context.Economy?.Market(context.Market)?.PrimaryEconomy??"");
        if(economy.StartsWith("economy",StringComparison.OrdinalIgnoreCase))economy=economy[7..];
        foreach(var variant in variants)
        {
            var value=variant.By switch{Selector.State=>state,Selector.Government=>government,Selector.Allegiance=>NativeMissionFamily.Allegiance(giver.Superpower),_=>economy};
            if(value.Equals(variant.Match,StringComparison.OrdinalIgnoreCase)
                &&variant.UnlessStates?.Any(value=>value.Equals(state,StringComparison.OrdinalIgnoreCase))!=true)return variant.Name;
        }
        return context.Test is {Enabled:true}&&variants.Count>0?variants[0].Name:null;
    }
    private static string Letters(string text)=>new(text.Where(char.IsAsciiLetter).ToArray());
}

/// <summary>
/// The courier 79960 under three more names, each its own opt-in family on pass 19 (INFERRED from Courier, captured end to end: graph, options,
/// far-station bonus, results):
/// <list type="bullet">
/// <item>"CourierDemocracy": Mission_Courier_Democracy. EVIDENCE (the private boards of 2026-11-07, 20 offer records): template id 79960, the base
/// courier's record shapes, every giver a Democracy (its contact title GovernmentRankContactDemocracy); Democracy givers in a state with a courier state
/// name were offered that name instead (_CivilWar, _Expansion). POLICY: a Democracy giver whose state has no courier state name.</item>
/// <item>"CourierElections": Mission_Courier_Elections. EVIDENCE (143 offer records): template id 79960, the base record shapes, givers of every
/// government (Communism, Confederacy, Cooperative, Corporate). INFERENCE: the giver state Election (the offers carry no giver state). POLICY: a giver in
/// Election.</item>
/// <item>"CourierService": Mission_Courier_Service. EVIDENCE (the private boards of 2026-11-08, 8 offer records, all at one station): template id 79960,
/// category 54, short name Courier and the base courier's variable list and record shapes. That station's primary economy is Refinery with Service 5%
/// of its economies, so the rule is not the primary economy alone, and the eight destination stations have no Service economy in common (Industrial, Extraction,
/// High Tech, Terraforming, Military): UNKNOWN (the pack keeps only each market's primary economy). POLICY: a station whose primary economy is Service.</item>
/// </list>
/// <para>Each name has the 28-key client localisation set of the served Mission_Courier_Expansion (build 334925, EN and RU). The base Courier keeps its
/// own names and its green gate; these families add one offer per matching giver (any giver in test mode) beside it.</para>
/// </summary>
internal sealed class NativeCourierVariantFamily(string key,NativeStateVariants.Variant variant):NativeCourierFamily
{
    internal static readonly NativeStateVariants.Variant Democracy=new("Mission_Courier_Democracy","Democracy",NativeStateVariants.Selector.Government,
        [..StateNames,"Election"]);
    internal static readonly NativeStateVariants.Variant Elections=new("Mission_Courier_Elections","Election",NativeStateVariants.Selector.State);
    internal static readonly NativeStateVariants.Variant Service=new("Mission_Courier_Service","Service",NativeStateVariants.Selector.Economy);
    internal NativeStateVariants.Variant[] Variants{get;}=[variant];
    public override string Key=>key;
    public override string Template=>variant.Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>variant.Name;
    public override int BoardPass=>NativeStateVariants.Pass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal).Take(1)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>
/// Mission_Massacre_Illegal_CivilUnrest / _Retreat / _Elections ("MassacreIllegalState", opt-in): the illegal Citizen massacre for a giver in civil
/// unrest, retreat or an election. INFERRED from MassacreIllegal (79991, itself built from the wing massacre 80001): target choice, kill counting,
/// offer records, variables, results; the template id 79991 and short name "MassacreIllegal" (POLICY).
/// <para>EVIDENCE: the client localisation holds each name's _name, _description, _NavBeaconScanned(_Title) and _FailedPanel_description (EN and RU),
/// every key the 80001 chain emits. No board offered these names: the only non-BLOPS illegal massacre seen (2026-11-07) is
/// Mission_Massacre_Illegal_InSpace, template 79995, another template.</para>
/// </summary>
internal sealed class NativeMassacreIllegalStateFamily():NativeMassacreVariantFamily(NativeMassacreVariant.Illegal)
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        new("Mission_Massacre_Illegal_CivilUnrest","CivilUnrest",NativeStateVariants.Selector.State),
        new("Mission_Massacre_Illegal_Retreat","Retreat",NativeStateVariants.Selector.State),
        new("Mission_Massacre_Illegal_Elections","Election",NativeStateVariants.Selector.State),
    ];
    public override string Key=>"MassacreIllegalState";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>Variants.Any(value=>value.Name==offer.Variant)?offer.Variant:Template;
    public override int BoardPass=>NativeStateVariants.Pass;
    public override string? InferredFrom=>"MassacreIllegal";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>
/// Mission_Assassinate_Illegal_CivilUnrest / _Elections / _Lockdown / _Outbreak / _Dictatorship ("AssassinateIllegalState", opt-in): the non-BLOPS
/// illegal assassination for a giver in civil unrest, an election, lockdown or outbreak, or a Dictatorship giver. INFERRED from AssassinateIllegal (79941,
/// itself built from Assassinate 79936): target choice, spawn, offer records, variables, results; the template id 79941 (POLICY) and short name
/// "AssassinationIllegal" (POLICY: the analogue's without "BLOPS").
/// <para>EVIDENCE: the client localisation holds each name's _name, _description, _Beacon_description, _CollectReward_description,
/// _CollectRewardInbox_001(_Title) and _FailedPanel_description (EN and RU): the served BLOPS key set without its three BLOPS keys. No board offered these
/// names. Not served: the _Founder, _InSpace, _Scoop and _DynamicScan names (a founder requirement or another target chain) and _Financial (its
/// selector is UNKNOWN).</para>
/// </summary>
internal sealed class NativeAssassinateIllegalStateFamily:NativeIllegalAssassinationFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        new("Mission_Assassinate_Illegal_CivilUnrest","CivilUnrest",NativeStateVariants.Selector.State),
        new("Mission_Assassinate_Illegal_Elections","Election",NativeStateVariants.Selector.State),
        new("Mission_Assassinate_Illegal_Lockdown","Lockdown",NativeStateVariants.Selector.State),
        new("Mission_Assassinate_Illegal_Outbreak","Outbreak",NativeStateVariants.Selector.State),
        new("Mission_Assassinate_Illegal_Dictatorship","Dictatorship",NativeStateVariants.Selector.Government),
    ];
    public override string Key=>"AssassinateIllegalState";
    public override string Template=>Variants[0].Name;
    public override string ShortName=>"AssassinationIllegal";
    public override string TemplateFor(NativeMissionOffer offer)=>Variants.Any(value=>value.Name==offer.Variant)?offer.Variant:Template;
    public override int BoardPass=>NativeStateVariants.Pass;
    public override string? InferredFrom=>"AssassinateIllegal";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.Variant=name;yield return offer;}
    }
}
