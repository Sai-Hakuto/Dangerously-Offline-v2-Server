using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>The solo massacre templates built from the wing massacre 80001 (<see cref="NativeMassacreVariantFamily"/>).</summary>
internal enum NativeMassacreVariant
{
    /// <summary>Mission_Massacre_Legal_Military 79996 (category 43, "MassacreLegal"): pirates, 1..9 kills.</summary>
    SoloLegal,
    /// <summary>Mission_Massacre 79991 (category 61, "MassacreIllegal"): clean ships (tag Citizen) of a lawful faction, Anarchy givers.</summary>
    Illegal,
    /// <summary>Mission_Massacre_Illegal_BLOPS 79992 (category 61, "MassacreIllegalBLOPS"): clean ships (tag Citizen), no target block on the offer.</summary>
    IllegalBlops,
}

/// <summary>
/// The solo massacre templates 79996 (opt-in key "MassacreSolo"), 79991 ("MassacreIllegal") and 79992 ("MassacreIllegalBLOPS"). INFERRED families: the
/// private corpus v4 holds 6, 2 and 8 content-unique official board offers (EVIDENCE for the param order, variables, category, short name, kill
/// counts, reputations, q38 = the seconds left and 28..47 h expiries) and no accepted run. Built from the wing massacre 80001 (4 accepted official runs
/// with 26 kill reports, live-verified offline including stacking): the same state chain (arrival, nav beacon detours, kill counting, the INFERRED
/// completion and the turn-in at the giver), the same panel, kill objective and results.
/// <para>EVIDENCE per template. 79996: TargetType Pirate (6/6), alttargettype BountyHunter (5/6) with altkillcount = killcount (6/6), no wing hints, kills
/// 1..9, reputation = influence = 0.66 × (combat rank + 1) (6/6). 79991: TargetType Citizen (2/2), giver an Anarchy faction and the target a lawful
/// faction (2/2), "cb" reputation requirement, Illegal and Authority warnings, Notoriety/MassacreNoAuth tips, kills 4 and 7. 79992: TargetType Citizen
/// (8/8), "fb" requirement, no TARGET_FACTION/Target_Type/Kills_Required records (the target is named only in the variables), the options between the
/// Illegal warning and the tips, kills 2..16.</para>
/// <para>POLICY (no official sample): the #reward fits per kill (79996 100k + 90k per combat rank, 79991 150k + 110k per rank, 79992 245k + 180k per rank;
/// doubled at Cordial or better as the 80001 rule); expiry 36 h; the template names stay the captured base names (79992's s08 "_BLOPS" suffix is not
/// written: the offer writer sends one name in s00/s08/s10). The Citizen targets are spawned by the client from the traffic profile the TrafficOverride
/// record names, as for the 80001 pirates: the full 80001 spawn record with the client's Citizen profile Massacre_Citizen&lt;D&gt;_Maint and the target
/// faction (<see cref="NativeMassacreFamily.SpawnProfileFor"/>), and the nav beacon event massacre_citizen_playerevent
/// (<see cref="NativeMassacreFamily.PlayerEventFor"/>). INFERRED: that those ships answer the kill objective's tag Citizen (live check, the
/// "massacre.spawn" / "massacre.kill" / "massacre.kill-seen" lines). Whether a Citizen kill is a crime is the client's rule for the ship it killed (a
/// clean ship of a lawful faction: crime/commit murder with recordFactionId, bounty and notoriety, as the official illegal massacre); these families give
/// no settlement kill authority (<see cref="NativeMissionFamily.SettlementKills"/> None), so the normal crime pipeline applies.</para>
/// </summary>
internal class NativeMassacreVariantFamily:NativeMassacreFamily
{
    internal const string Citizen="Citizen",BountyHunter="BountyHunter";
    /// <summary>POLICY: 36 hours (official TIME_LEFT 28..47 h after the board, all three templates).</summary>
    internal const long VariantOfferSeconds=36*3600;
    /// <summary>EVIDENCE kill ranges (79996 1..9, 79991 4 and 7, 79992 2..16): POLICY draws inside them.</summary>
    internal static readonly int[] SoloKills=[1,2,3,4,5,6,7,8,9],IllegalKills=[2,3,4,5,6,7,8],BlopsKills=[2,4,6,8,10,12,14,16];
    private static readonly Lazy<int?> ownerKills=new(()=>int.TryParse(Environment.GetEnvironmentVariable(KillCountVariable),NumberStyles.None,CultureInfo.InvariantCulture,out var value)
        &&value is >=1 and <=100?value:null);
    private readonly NativeMassacreVariant variant;
    internal NativeMassacreVariantFamily(NativeMassacreVariant variant){this.variant=variant;}

    public override bool IllegalWork=>variant!=NativeMassacreVariant.SoloLegal;
    public override string Key=>variant switch{NativeMassacreVariant.SoloLegal=>"MassacreSolo",NativeMassacreVariant.Illegal=>"MassacreIllegal",_=>"MassacreIllegalBLOPS"};
    public override string Template=>variant switch
        {NativeMassacreVariant.SoloLegal=>"Mission_Massacre_Legal_Military",NativeMassacreVariant.Illegal=>"Mission_Massacre",_=>"Mission_Massacre_Illegal_BLOPS"};
    public override ulong TemplateId=>variant switch{NativeMassacreVariant.SoloLegal=>79996UL,NativeMassacreVariant.Illegal=>79991UL,_=>79992UL};
    public override uint Category=>variant==NativeMassacreVariant.SoloLegal?43u:61u;
    public override string ShortName=>variant switch{NativeMassacreVariant.SoloLegal=>"MassacreLegal",NativeMassacreVariant.Illegal=>"MassacreIllegal",_=>"MassacreIllegalBLOPS"};
    /// <summary>Board pass 8: the analogy families (spec 2026-11-02 §4.7), after every earlier pass, so their draws move nothing else.</summary>
    public override int BoardPass=>8;
    public override string? InferredFrom=>"Massacre";
    private bool Citizens=>variant!=NativeMassacreVariant.SoloLegal;
    /// <summary>Test mode: pirates in the nearest Anarchy system (79996), a lawful faction of the nearest other system (79991/79992).</summary>
    public override NativeMissionTestTarget TestTarget=>Citizens?NativeMissionTestTarget.System:NativeMissionTestTarget.PirateSystem;

    // ---------------------------------------------------------------- offers
    private int[] KillTable=>variant switch{NativeMassacreVariant.SoloLegal=>SoloKills,NativeMassacreVariant.Illegal=>IllegalKills,_=>BlopsKills};
    /// <summary>POLICY per-kill fit (see the class summary) for the offer's combat requirement tier (NativeMissionDifficulty).</summary>
    internal double PerKill(int rank)=>variant switch
        {NativeMassacreVariant.SoloLegal=>100_000+90_000*rank,NativeMassacreVariant.Illegal=>150_000+110_000*rank,_=>245_000+180_000*rank};
    /// <summary>
    /// The 80001 generation (nearby target systems, the option layout; POLICY one offer per giver, a rare template) with this template's target, kill count, reward
    /// and expiry. Citizen templates target a lawful faction: the controller of the target market when it is not an Anarchy faction, else another
    /// non-Anarchy faction of the target system (none: no offer).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>Adjusted(context,giver,ordinal).Take(1);
    private IEnumerable<NativeMissionOffer> Adjusted(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var cordial=context.Standing is {} standing&&standing(giver.Id)>4;
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            if(Citizens)
            {
                if(Lawful(context,giver,offer) is not {} target)continue;
                offer.DestinationFaction=target.Id;offer.DestinationFactionName=target.Name;offer.DestinationSuperpower=target.Superpower;
                offer.TargetTag=Citizen;
            }
            var table=KillTable;
            var kills=ownerKills.Value??table[BitConverter.ToUInt32(context.Random(4))%(uint)table.Length];
            var reward=Math.Round((PerKill(offer.CombatRank)+BitConverter.ToUInt32(context.Random(4))%4_000)*kills*(cordial?2.0:1.0));
            var commodity=offer.Options[2];
            offer.KillCount=kills;offer.BaseReward=reward;offer.Expiry=context.Now+VariantOfferSeconds;
            offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
            yield return offer;
        }
    }
    /// <summary>A lawful target faction for an offer: the target market's controller when it is not an Anarchy faction, else another non-Anarchy
    /// faction of the target system; never the giver or a superpower; null when none.</summary>
    internal static StarsystemFaction? Lawful(NativeMissionContext context,StarsystemFaction giver,NativeMissionOffer offer)
    {
        var present=context.SystemFactions?.Invoke(offer.DestinationSystem)??[];
        bool Usable(StarsystemFaction faction)=>faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(faction.Id)&&faction.Name.Length is >0 and <=128
            &&!present.Any(value=>value.Faction.Id==faction.Id&&Government(value.Government)=="Anarchy");
        if(context.Destinations.FirstOrDefault(value=>value.Market==offer.DestinationMarket)?.Faction is {} controller&&Usable(controller))return controller;
        return present.Select(value=>value.Faction).FirstOrDefault(Usable);
    }
    /// <summary>EVIDENCE: q38 = the seconds left on the offer (16/16 official offers of the three templates).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    /// <summary>
    /// Test mode: 1..2 kills (derived from the drawn count, so boards still vary) unless <see cref="NativeMassacreFamily.KillCountVariable"/> is set,
    /// and the expiry. The reward is the offer's own drawn per-kill rate times the new count.
    /// </summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(ownerKills.Value is null&&offer.KillCount>0)
        {
            var kills=TestKills(offer.KillCount);
            var reward=Math.Round(offer.BaseReward/offer.KillCount*kills);var commodity=offer.Options[2];
            offer.KillCount=kills;offer.BaseReward=reward;
            offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
        }
        return true;
    }
    internal static int TestKills(int kills)=>1+(int)((uint)kills%2);

    // ---------------------------------------------------------------- params and variables (EVIDENCE: the official order of each template)
    private static bool OptionRecord(EdServerMissionParam value)=>value.Type is 3 or 34 or 35 or 36 or 42 or 43 or 48 or 49;
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        // The 80001 list: target block (1, 0, 4), route (39, 22), time (5), rank (13), warning, tip, 66, the options, 67.
        var all=base.OfferParams(offer);
        var options=all.Where(OptionRecord).ToArray();
        var target=all.Where(value=>value.Type is 0 or 1 or 4).ToArray();
        var route=all.Where(value=>value.Type is 39 or 22 or 5 or 13).ToArray();
        EdServerMissionParam Text(byte type,string value)=>new("",value,type,0);
        return variant switch
        {
            NativeMassacreVariant.SoloLegal=>[..target,..route,Text(41,"Mission_HostileShips_Warning"),Text(40,"Mission_FSDInterdictor_Tip"),..options],
            NativeMassacreVariant.Illegal=>[..target,..route,Reputation("cb"),Text(41,"Mission_Illegal_Warning"),Text(41,"Mission_Authority_Warning"),
                Text(40,"Mission_Notoriety_Tip"),Text(40,"Mission_MassacreNoAuth_Tip"),Text(40,"Mission_DiscoveryScanner_Tip"),Text(40,"Mission_FSDInterdictor_Tip"),..options],
            _=>[..route,Reputation("fb"),Text(41,"Mission_Illegal_Warning"),..options,
                Text(40,"Mission_Notoriety_Tip"),Text(40,"Mission_MassacreNoAuth_Tip"),Text(40,"Mission_DiscoveryScanner_Tip")],
        };
    }
    /// <summary>The reputation requirement record (type 18; EVIDENCE values "cb" on 79991, "fb" on 79992).</summary>
    internal static EdServerMissionParam Reputation(string band)=>new("$MissionUtil_Contract_ReputationRequired;",band,18,0);
    /// <summary>
    /// EVIDENCE variable lists: 79996 and 79991 are the 80001 list with alttargettype/altkillcount after killcount (alt tag BountyHunter 5/6 on 79996,
    /// Pirate 2/2 on 79991; altkillcount = killcount POLICY); 79992 drops the alt keys, altFactionToKill and the alternative station.
    /// </summary>
    public override string Variables(NativeMissionOffer offer)
    {
        var kills=offer.KillCount.ToString(CultureInfo.InvariantCulture);
        if(variant==NativeMassacreVariant.IllegalBlops)
            return $":#targettype=$MissionUtil_FactionTag_{offer.TargetTag};:#killcount={kills}:#minorFaction={offer.GiverName}:#factionToKill={offer.DestinationFactionName}"
                +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
                +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"+Contact(offer);
        var text=base.Variables(offer);var at=text.IndexOf(":#minorFaction=",StringComparison.Ordinal);
        var alt=variant==NativeMassacreVariant.SoloLegal?BountyHunter:Pirate;
        return text[..at]+$":#alttargettype=$MissionUtil_FactionTag_{alt};:#altkillcount={kills}"+text[at..];
    }
}
