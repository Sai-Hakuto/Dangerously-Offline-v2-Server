using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// POW-01, Power-aligned contracts (docs/MISSION-REGISTRY.md section 11): work for the commander's pledged Power on the ship board. Pledge gate and pack control only (<see cref="NativePowerplayAssignments.Pledged"/>, <see cref="NativePowerplayMerits.Classify"/>: the system is Reinforcement or Acquisition for the pledged Power),
/// the giver must match the pledged Federal or Imperial Power. The client has no Power-specific wording (registry 1.4), so the contract uses the ordinary title of its chain.
/// <para>EVIDENCE: the Power's allegiance (pack powers/list, faction_id), the pack's control. Chain of the analogue (Courier, Delivery). INFERRED: both families. POLICY: rule of the condition; the drop-off prefers a system in the Power's space and falls back to any destination; the Fleet offer (COU-02 and DEL-03) steps aside at the same giver so one board never shows the same title twice; no merit bonus (POWERPLAY-PACK.md: these turn-ins earned none in a pledged system).</para>
/// <para>Power rank, tiers and Powerplay news are not touched. Opt-in (group key <see cref="GroupKey"/>), on board pass <see cref="Pass"/> after every other pass, so a default board and a board without the key never change.</para>
/// </summary>
internal static class NativePowerContracts
{
    internal const int Pass=28;
    /// <summary>Group opt-in key (any case): both families.</summary>
    internal const string GroupKey="PowerContracts";
    internal static bool Member(NativeMissionFamily family)=>family.BoardPass==Pass;
    /// <summary>EVIDENCE (powers/list, faction_id): the allegiance of the Federation and Empire Powers; 0 for unsupported Powers (Alliance, Independent).</summary>
    internal static ulong SuperpowerOf(uint power)=>power switch{200010 or 200020 or 200050 or 200120=>FactionIdentity.Empire,200070 or 200140=>FactionIdentity.Federation,_=>0};
    private static bool Works(NativeMissionContext context,ulong system)=>context.PledgedPower!=0&&context.PowerControl is {} control
        &&NativePowerplayMerits.Classify(context.PledgedPower,control(system)) is NativePowerplayMerits.Class.Reinforcement or NativePowerplayMerits.Class.Acquisition;
    /// <summary>Whether this giver offers a contract for the pledged Power: its allegiance is the Power's and its system is one the Power holds or is present in.</summary>
    internal static bool Offers(NativeMissionContext context,StarsystemFaction giver)=>context.PledgedPower!=0&&SuperpowerOf(context.PledgedPower)==giver.Superpower&&giver.Superpower!=0&&Works(context,context.System);
    /// <summary>The family's condition, or the mission test mode (any giver).</summary>
    internal static bool Offered(NativeMissionContext context,StarsystemFaction giver)=>NativeCrisisMissions.Test(context)||Offers(context,giver);
    /// <summary>Whether the Power family named <paramref name="key"/> is enabled and takes this giver, so the Fleet family must not offer the same title (<see cref="NativeCourierFleetFamily"/>).</summary>
    internal static bool Takes(NativeMissionContext context,StarsystemFaction giver,string key)=>context.PowerFamilies?.Contains(key)==true&&Offers(context,giver);
    /// <summary>The destinations restricted to the Power's space when any is there, else all of them (POLICY).</summary>
    internal static NativeMissionContext Routed(NativeMissionContext context)
    {
        if(context.PledgedPower==0)return context;
        var own=context.Destinations.Where(value=>Works(context,value.System)).ToArray();
        return own.Length>0?context with{Destinations=own}:context;
    }
}

/// <summary>"PowerCourier": Mission_Courier for a pledged commander in the Power's space (INFERRED from Courier, the 79960 chain and reward).</summary>
internal sealed class NativePowerCourierFamily:NativeCourierFamily
{
    public override string Key=>"PowerCourier";
    public override string Template=>NativeCourierFleetFamily.Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(NativeCourierFleetFamily.Variants,offer);
    public override int BoardPass=>NativePowerContracts.Pass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>
        NativePowerContracts.Offered(context,giver)?NativeCrisisMissions2.Named(context,giver,NativeCourierFleetFamily.Variants,()=>base.Generate(NativePowerContracts.Routed(context),giver,ordinal)):[];
}

/// <summary>"PowerDelivery": Mission_Delivery for a pledged commander in the Power's space (INFERRED from Delivery, the 79966 chain and fit).</summary>
internal sealed class NativePowerDeliveryFamily:NativeDeliveryFamily
{
    public override string Key=>"PowerDelivery";
    public override string Template=>NativeDeliveryFleetFamily.Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(NativeDeliveryFleetFamily.Variants,offer);
    public override int BoardPass=>NativePowerContracts.Pass;
    public override string? InferredFrom=>"Delivery";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>
        NativePowerContracts.Offered(context,giver)?NativeCrisisMissions2.Named(context,giver,NativeDeliveryFleetFamily.Variants,()=>base.Generate(NativePowerContracts.Routed(context),giver,ordinal)):[];
}
