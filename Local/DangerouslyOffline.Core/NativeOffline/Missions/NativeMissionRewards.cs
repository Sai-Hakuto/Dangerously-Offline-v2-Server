using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The material (ship microresource) reward option of one template: how often the official board offered it and with which quantities and
/// material kinds. EVIDENCE counts from corpus v4 (8 board files, 778 content-unique offers; SPACE-MISSIONS-REGISTRY.md §3 O). Offers: the
/// template's offers; MaterialOffers: those with a material option; Offset: credits the material option pays below option 1 besides the
/// material's value (10000, or 1000 for 79966: 291 + 15 of 306 offers); Quantities: (offered quantity, offers); Raw/Manufactured/Encoded: offers
/// per material kind.
/// </summary>
internal sealed record NativeMissionRewardLayout(ulong TemplateId,int Offers,int MaterialOffers,int Offset,(int Quantity,int Count)[] Quantities,int Raw,int Manufactured,int Encoded);

/// <summary>
/// Mission material rewards (W1-rewards, spec 2026-11-02 §4.4): the space families' material reward option of an offer (the RewardLayout hook). The
/// hand-in goes through the one grant path every family shares (NativeOnFootRewards.Prepare credits it, NativeOnFootRewards.Write answers S50 with the
/// S38/S28/S30 documents).
/// <para><b>Offer layout (EVIDENCE, 306 of 306 corpus v4 material options).</b> The material option is a whole reward option like the commodity
/// one: <c>42 $MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_REWARD; = "$&lt;Mat&gt;_Name;+&lt;n&gt;+1"</c>, <c>48 "" = "&lt;qty&gt;+&lt;n&gt;+1+&lt;Mat&gt;"</c>
/// (both flag 0), then the option's credits, state, reputation and influence records, none boosted; its reputation and influence equal option 1's.
/// It is option 2 or 3, never option 1, beside a commodity, a reputation or an influence option.</para>
/// <para><b>Credits (EVIDENCE fit, 306 of 306).</b> material option credits = option 1 credits − (Offset + quantity × unit value), unit value by tier
/// <see cref="UnitValue"/>: Manufactured/Encoded grade g → tier g, Raw grade 4 → tier 5 (every Raw reward seen is grade 4).</para>
/// <para><b>Grade (EVIDENCE fit, 302 of 306).</b> The highest tier whose value fits option 1: Offset + quantity × unit value ≤ option 1 credits. The
/// 4 others chose one tier lower (POLICY: always the highest).</para>
/// <para><b>Hand-in (EVIDENCE, 3 ship + 3 on-foot official hand-ins).</b> RPC87 u70 1, S50 "&lt;Mat&gt;,&lt;offered qty&gt;;", S38 the whole ship
/// material inventory after the reward, S28 the ship locker, S30 the backpack. The stack grows by round(offered × 1.075) (the squadron perk, as the
/// commodity reward; 3/3: 8 → 9, 5 → 5, 12 → 13 in the journal Materials counts), capped by the material's capacity.</para>
/// <para>80113 (planetary scan) is not in this table: its family draws its material from the offer's exploration tier (NativeOnFootRewards.ScanMaterial,
/// EVIDENCE 22/22 over 44 offers of every capture).</para>
/// <para>POLICY: whether an offer gets the option, its slot, quantity, kind and material are drawn from the offer's own key and hash (no board
/// draw), so the other offers of a board and the replay's seeded boards draw exactly as before.</para>
/// </summary>
internal static class NativeMissionRewards
{
    internal const string MaterialRewardName="$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_REWARD;";
    /// <summary>NativeMissionOption.Boost of a material option (0 credits, 1 reputation, 2 influence, 3 commodity).</summary>
    internal const int MaterialBoost=NativeOnFootRewards.Boost;
    /// <summary>EVIDENCE fit (306/306): credits per material unit by tier 1..5.</summary>
    internal static readonly long[] UnitValue=[0,25_000,75_000,150_000,250_000,400_000];

    /// <summary>POLICY table, EVIDENCE counts (corpus v4): one row per template with material options and a handler (served, opt-in or analogy).</summary>
    internal static readonly NativeMissionRewardLayout[] Layouts=
    [
        new(79936,32,18,10_000,[(4,5),(6,2),(8,1),(10,8),(12,2)],0,6,12),        // Assassinate
        new(79953,20,9,10_000,[(20,9)],0,3,6),                                   // AssassinationWing
        new(79966,43,15,1_000,[(9,2),(10,1),(11,1),(12,11)],0,4,11),             // Delivery
        new(79969,23,3,10_000,[(12,3)],0,1,2),                                   // DeliveryFounder
        new(79973,51,31,10_000,[(12,31)],9,18,4),                                // DeliveryWing (51 offers of corpus v4 and the 2026-11-07/08 boards)
        new(80001,30,25,10_000,[(12,16),(14,4),(16,3),(18,2)],3,13,9),           // Massacre (wing)
        new(80007,51,25,10_000,[(9,4),(10,4),(11,4),(12,13)],2,11,12),           // Mining
        new(80008,32,19,10_000,[(9,4),(11,3),(12,12)],2,8,9),                    // MiningWing
        new(80094,62,29,10_000,[(13,2),(14,7),(15,1),(16,19)],0,15,14),          // PassengerBulk
        new(80095,2,1,10_000,[(16,1)],0,0,1),                                    // PassengerEvacuation
        new(80099,6,2,10_000,[(16,2)],0,2,0),                                    // PassengerVIP
        new(80101,7,3,10_000,[(14,1),(16,2)],0,0,3),                             // PassengerVIPConflict
        // Sightseeing (official boards 2026-11-05 and 2026-11-07, not corpus v4): Offset 10000 fits 42/44 and 23/25 material options.
        new(80097,79,44,10_000,[(4,6),(5,6),(7,5),(9,3),(11,5),(13,6),(14,3),(15,5),(16,5)],0,28,16), // Sightseeing
        new(80098,50,25,10_000,[(1,9),(2,4),(3,5),(4,6),(5,1)],3,14,8),          // SightseeingConflict
        // LongDistanceExpedition (official boards 2026-11-07, 57 offers, 23 with a material option; Offset 10000).
        new(80093,57,23,10_000,[(8,10),(10,2),(12,4),(14,2),(16,2),(18,2),(20,1)],3,10,10), // LongDistanceExpedition
        new(80130,47,10,10_000,[(8,7),(10,1),(11,1),(12,1)],0,4,6),              // Salvage
        // Analogy templates without a handler yet (W1-analogy): 79941, 79991, 79992, 79996, 80132.
        new(79941,15,6,10_000,[(4,2),(8,3),(10,1)],0,3,3),
        new(79991,2,1,10_000,[(6,1)],0,0,1),
        new(79992,8,2,10_000,[(4,2)],0,0,2),
        new(79996,6,4,10_000,[(8,1),(10,1),(12,2)],0,3,1),
        new(80132,6,1,10_000,[(8,1)],0,0,1),
    ];
    internal static NativeMissionRewardLayout? Layout(ulong templateId)=>Layouts.FirstOrDefault(row=>row.TemplateId==templateId);

    /// <summary>Material rewards seen per (kind, tier) with their offers (EVIDENCE names and counts, corpus v4, 306 options). A drawn material comes
    /// from this list, weighted by its count.</summary>
    internal static readonly (string Kind,int Tier,string Name,int Count)[] Materials=
    [
        ("Encoded",1,"BulkScanData",16),("Encoded",1,"DisruptedWakeEchoes",24),("Encoded",1,"LegacyFirmware",15),("Encoded",1,"ScrambledEmissionData",14),
        ("Encoded",2,"ArchivedEmissionData",14),("Encoded",2,"ConsumerFirmware",11),("Encoded",2,"FSDTelemetry",14),
        ("Encoded",3,"EmissionData",4),("Encoded",3,"IndustrialFirmware",3),("Encoded",3,"ScanDatabanks",5),("Encoded",3,"WakeSolutions",7),
        ("Encoded",4,"EncodedScanData",2),("Encoded",4,"SecurityFirmware",9),
        ("Encoded",5,"AdaptiveEncryptors",2),("Encoded",5,"ClassifiedScanData",2),("Encoded",5,"CompactEmissionsData",3),("Encoded",5,"DataminedWake",5),
        ("Encoded",5,"EmbeddedFirmware",2),("Encoded",5,"ShieldFrequencyData",3),
        ("Manufactured",1,"GridResistors",20),("Manufactured",1,"MechanicalScrap",13),
        ("Manufactured",2,"ConductiveComponents",11),("Manufactured",2,"HybridCapacitors",8),("Manufactured",2,"MechanicalEquipment",9),("Manufactured",2,"UncutFocusCrystals",12),
        ("Manufactured",3,"ConductiveCeramics",5),("Manufactured",3,"ElectrochemicalArrays",3),("Manufactured",3,"FocusCrystals",5),("Manufactured",3,"MechanicalComponents",2),
        ("Manufactured",3,"PrecipitatedAlloys",7),
        ("Manufactured",4,"ConductivePolymers",1),("Manufactured",4,"RefinedFocusCrystals",4),("Manufactured",4,"ThermicAlloys",6),
        ("Manufactured",5,"BiotechConductors",5),("Manufactured",5,"ExquisiteFocusCrystals",2),("Manufactured",5,"FedCoreComposites",7),("Manufactured",5,"ImperialShielding",2),
        ("Manufactured",5,"ImprovisedComponents",4),("Manufactured",5,"MilitaryGradeAlloys",4),("Manufactured",5,"MilitarySupercapacitors",3),("Manufactured",5,"PharmaceuticalIsolators",3),
        ("Raw",5,"Antimony",2),("Raw",5,"Ruthenium",2),("Raw",5,"Selenium",2),("Raw",5,"Technetium",3),("Raw",5,"Tellurium",3),("Raw",5,"Yttrium",3),
    ];

    // ================================================================ offer
    /// <summary>
    /// Gives <paramref name="offer"/> its material option when the family's <see cref="NativeMissionFamily.RewardLayout"/> draws one (called once per
    /// offer, after the family's own generation and test parameters, once the offer key and hash are set). The option replaces one non-credit option
    /// (2 or 3) of a three-option offer (EVIDENCE: 306 of 306 material options sit in three-option offers; none of the 33 two-option offers has one).
    /// Returns whether the offer changed. An offer whose option 1 cannot pay even one tier-1 unit keeps its options.
    /// </summary>
    internal static bool Apply(NativeMissionFamily family,NativeMissionOffer offer)
    {
        if(!suspended.Value&&family.WarMaterial(offer) is {} war)return ApplyWar(family,offer,war);
        if(suspended.Value||family.RewardLayout is not {} layout||offer.Options.Count!=3||layout.Offers<=0||layout.MaterialOffers<=0)return false;
        if(offer.Options.Any(option=>option.Boost==MaterialBoost))return false;
        var draw=new Draws(offer,layout.TemplateId);
        if(draw.Next(layout.Offers)>=layout.MaterialOffers)return false;
        var first=offer.Options[0];
        var quantity=Weighted(layout.Quantities.Select(q=>(q.Quantity,q.Count)).ToArray(),draw);
        var tier=0;
        for(var t=5;t>=1;t--)if(layout.Offset+quantity*UnitValue[t]<=first.Credits){tier=t;break;}
        if(tier==0)
        {
            // Option 1 cannot pay the drawn quantity of the cheapest tier: the quantity shrinks to what it pays (EVIDENCE: 80094, 13 units when 16 did not fit).
            quantity=(int)Math.Floor((first.Credits-layout.Offset)/UnitValue[1]);
            if(quantity<1)return false;
            tier=1;
        }
        var name=Material(layout,tier,draw);
        var slot=1+(int)draw.Next((uint)(offer.Options.Count-1));
        offer.Options[slot]=new NativeMissionOption
        {
            Credits=Math.Round(first.Credits-(layout.Offset+quantity*UnitValue[tier]),6),Reputation=first.Reputation,Influence=first.Influence,Boost=MaterialBoost,
            Microresource=name,MicroresourceQuantity=quantity,
        };
        return true;
    }
    /// <summary>
    /// POLICY (docs/TW-WAR-BOARDS-SPEC.md section 6; owner 2026-11-18: evacuations pay less credits «но значительно больше материалов для инжениринга»): the
    /// Thargoid-war families (every one since 2026-11-22, section 6.4: owner, Thargoid missions pay well and give engineering resources) always carry a material
    /// option in slot 3 of a three-option offer, of the given tier and a quantity in the range, and it is not deducted from the credits (option 1's credits,
    /// reputation and influence). The material is one the official boards offered at that tier (any kind; <see cref="Materials"/>), or for the hunt also an AX
    /// salvage material (<see cref="WarPool"/>), drawn from the offer's own key and hash, so no board draw moves.
    /// </summary>
    private static bool ApplyWar(NativeMissionFamily family,NativeMissionOffer offer,(int Tier,int Minimum,int Maximum) war)
    {
        if(offer.Options.Count!=3||offer.Options.Any(option=>option.Boost==MaterialBoost)||war.Tier is <1 or >5||war.Minimum<1||war.Maximum<war.Minimum)return false;
        var draw=new Draws(offer,family.TemplateId);
        var quantity=war.Minimum+(int)draw.Next((uint)(war.Maximum-war.Minimum+1));
        var name=Weighted(WarPool(family,offer,war.Tier),draw);
        var first=offer.Options[0];var replaced=offer.Options[2];
        // A family that keeps its influence lever (TW_Reinforcements) carries the replaced influence option's boosted influence on the material option.
        var influence=family.WarMaterialKeepsInfluence&&replaced.Boost==2?replaced.Influence:first.Influence;
        offer.Options[2]=new NativeMissionOption{Credits=first.Credits,Reputation=first.Reputation,Influence=influence,Boost=MaterialBoost,Microresource=name,MicroresourceQuantity=quantity};
        return true;
    }
    /// <summary>
    /// POLICY (owner 2026-11-22: the Thargoid hunt is endgame and gives engineering resources; docs/TW-WAR-BOARDS-SPEC.md section 6.4): the AX salvage materials a
    /// Thargoid hunt may pay, by tier, with their draw weight against the official materials of that tier (<see cref="Materials"/>, tier 5 total 62). No official
    /// Thargoid-war offer exists any more, so none of this is EVIDENCE. Each one is a served ship material (Local/data/native-materials.json; the client grade
    /// is 5, capacity 100) with its <c>_Name</c> key in the client (EN and RU).
    /// </summary>
    internal static readonly (string Name,int Tier,int Weight)[] WarSalvage=
        [("UnknownEnergySource",5,10),("Guardian_WeaponBlueprint",5,6),("Guardian_ModuleBlueprint",5,6)];
    /// <summary>
    /// CLIENT (334925, read-only from the client library client-reference/334925: the ship item database blob ac954620287b84ef171727f6e542e653d8b20f74,
    /// item resources under Items/MicroResourceUnits/, material component kind and grade; testing_tools/local-data-gen): the client's 28 Thargoid ship materials
    /// with their kind and grade. All are served (Local/data/native-materials.json since 2026-11-22, capacity by grade) and have their <c>_Name</c> key in
    /// the client (EN and RU). Every Thargoid-war family may pay them (owner 2026-11-22: Thargoid missions give engineering resources); weights
    /// <see cref="ThargoidWeight"/>.
    /// </summary>
    internal static readonly (string Name,string Kind,int Grade)[] ThargoidMaterials=
    [
        ("UnknownShipSignature","Encoded",3),("UnknownWakeData","Encoded",4),("TG_CompositionData","Encoded",3),("TG_ResidueData","Encoded",4),
        ("TG_StructuralData","Encoded",2),("TG_ShipFlightData","Encoded",3),("TG_ShipSystemsData","Encoded",4),("TG_InterdictionData","Encoded",3),
        ("TG_ShutdownData","Encoded",3),("TG_StructuralData02","Encoded",5),
        ("UnknownCarapace","Manufactured",2),("UnknownEnergyCell","Manufactured",3),("UnknownOrganicCircuitry","Manufactured",5),
        ("UnknownTechnologyComponents","Manufactured",4),("TG_BioMechanicalConduits","Manufactured",3),("TG_PropulsionElement","Manufactured",5),
        ("TG_WeaponParts","Manufactured",4),("TG_WreckageComponents","Manufactured",3),("TG_CausticShard","Manufactured",2),("TG_CausticCrystal","Manufactured",4),
        ("TG_CausticGeneratorParts","Manufactured",3),("TG_Abrasion01","Manufactured",5),("TG_Abrasion02","Manufactured",3),("TG_Abrasion03","Manufactured",1),
        ("UnknownCoreChip","Manufactured",2),("TG_Aftermath_Abrasion01","Manufactured",5),("TG_Aftermath_Abrasion02","Manufactured",3),
        ("TG_Aftermath_Abrasion03","Manufactured",1),
    ];
    /// <summary>
    /// POLICY: the draw weight of a Thargoid material of <paramref name="grade"/> in a war option of <paramref name="tier"/>: 12 at the tier, then 6, 3 and 1
    /// per grade below it, none above it. A harder job (higher tier) therefore pays higher grades: tier 5 draws grade 5 or 4 in 96 of its 135 Thargoid weight,
    /// and Thargoid materials are about two thirds of a tier-5 pool (135 against 62 official, plus 22 AX salvage on the hunt) and most of a tier-3 or tier-4 one.
    /// The overflow refund stays at the option's tier (<see cref="OverflowRefund"/>), so a lower-grade unit is never refunded below the tier's value.
    /// </summary>
    /// <summary>Whether <paramref name="name"/> is one of <see cref="ThargoidMaterials"/> (any case): served for Thargoid-war rewards, kept out of the
    /// catalogue-wide picks that predate them (Powerplay care packages).</summary>
    internal static bool IsThargoidMaterial(string name)=>ThargoidNames.Contains(name);
    private static readonly HashSet<string> ThargoidNames=new(ThargoidMaterials.Select(row=>row.Name),StringComparer.OrdinalIgnoreCase);
    internal static int ThargoidWeight(int grade,int tier)=>(tier-grade) switch{0=>12,1=>6,2=>3,>=3=>1,_=>0};
    /// <summary>The materials a war option of <paramref name="tier"/> draws from: the official ones of that tier (weighted by their offers), the client's
    /// Thargoid materials up to that grade (<see cref="ThargoidWeight"/>), and for a family with <see cref="NativeMissionFamily.WarSalvage"/> the AX salvage
    /// of that tier after them.</summary>
    internal static (string Name,int Weight)[] WarPool(NativeMissionFamily family,NativeMissionOffer offer,int tier)=>
    [
        ..Materials.Where(row=>row.Tier==tier).Select(row=>(row.Name,row.Count)),
        ..ThargoidMaterials.Where(row=>ThargoidWeight(row.Grade,tier)>0).Select(row=>(row.Name,ThargoidWeight(row.Grade,tier))),
        ..(family.WarSalvage(offer)?WarSalvage.Where(row=>row.Tier==tier).Select(row=>(row.Name,row.Weight)):[]),
    ];
    /// <summary>
    /// POLICY (the shadow broker's overflow rule, docs/SHADOW-BROKER-SPEC.md 5.6, applied to a reward; owner 2026-11-22 for the war boards, 2026-12-22 for
    /// every mission): the credits a ship-material option adds at the hand-in for the units that do not fit the commander's material stack: the delivered
    /// round(offered × 1.075) less the free room, each worth the official credit value of a unit of its tier (<see cref="UnitValue"/>, the EVIDENCE fit
    /// official material options are priced with; <see cref="OverflowTier"/>). An official-priced option already deducts those units from its credits, so a
    /// full stack pays at most option 1. Zero for any other option, for an on-foot item or a material outside the catalogue, and when everything fits. Read from the save before the hand-in, so it pays
    /// exactly what <see cref="NativeOnFootRewards.Prepare"/> cannot credit. POLICY (coordinator review 2026-11-22): at most the mission's option-1 credits per
    /// hand-in (<see cref="RefundCapShare"/>), so a full stack at most doubles the pay; a capped refund is logged at debug.
    /// </summary>
    internal static long OverflowRefund(NativeMissionFamily family,NativeCommanderSave save,NativeMission mission,NativeMissionOption option,AccountState? account=null)
    {
        if(option.Boost!=MaterialBoost||option.Microresource.Length==0||option.MicroresourceQuantity<1)return 0;
        var stack=NativeMicroresourceServices.Rows(save.Materials,BundledData.NativeMaterials).FirstOrDefault(row=>row.Name.Equals(option.Microresource,StringComparison.OrdinalIgnoreCase));
        if(stack is null)return 0;
        var tier=OverflowTier(family,mission.Offer,stack);
        var delivered=NativeMissionServices.RewardQuantity(option.MicroresourceQuantity,account);
        var converted=delivered-Math.Clamp(stack.Capacity-stack.Quantity,0,delivered);
        var value=converted*UnitValue[tier];
        // An option whose credits were reduced for its materials gets back at most that reduction, so it never pays more than option 1.
        var first=mission.Offer.Options.Count>0?Math.Max(0,mission.Offer.Options[0].Credits):0;
        var cap=(long)Math.Truncate(option.Credits<first?first-Math.Max(0,option.Credits):RefundCapShare*first);
        if(value<=cap)return value;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","reward.material.refund-capped","A material overflow refund was capped at the mission's option-1 credits.",
            new Dictionary<string,string?>{["family"]=family.Key,["symbol"]=option.Microresource,["converted"]=converted.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["value"]=value.ToString(System.Globalization.CultureInfo.InvariantCulture),["cap"]=cap.ToString(System.Globalization.CultureInfo.InvariantCulture)});
        return cap;
    }
    /// <summary>The tier 1..5 a unit that does not fit is paid at: a guaranteed war option's own tier; else the tier the official boards price the material at
    /// (<see cref="Materials"/>); else the client grade its capacity stands for (300, 250, 200, 150, 100).</summary>
    internal static int OverflowTier(NativeMissionFamily family,NativeMissionOffer offer,NativeMaterialStack stack)
    {
        if(family.WarMaterial(offer) is {Tier:>=1 and <=5} war)return war.Tier;
        var priced=Materials.FirstOrDefault(row=>row.Name.Equals(stack.Name,StringComparison.OrdinalIgnoreCase)).Tier;
        return priced!=0?priced:stack.Capacity switch{>=300=>1,>=250=>2,>=200=>3,>=150=>4,_=>5};
    }
    /// <summary>POLICY: the overflow refund of one hand-in is at most this share of the mission's option-1 credits.</summary>
    internal const double RefundCapShare=1.0;
    private static readonly AsyncLocal<bool> suspended=new();
    /// <summary>
    /// TEST SEAM: boards generated by this execution flow until the scope is disposed get no material option, so a test can check a family's own
    /// layout, or that the material options change nothing else of a seeded board. Production never calls it.
    /// </summary>
    internal static IDisposable Suspend(){var before=suspended.Value;suspended.Value=true;return new Scope(before);}
    private sealed class Scope(bool before):IDisposable{public void Dispose()=>suspended.Value=before;}
    /// <summary>The material of a tier: the kind by the template's kind counts (Raw only at tier 5, where every official Raw reward sits), then a
    /// material of that kind and tier by its count.</summary>
    private static string Material(NativeMissionRewardLayout layout,int tier,Draws draw)
    {
        var kinds=new List<(string Kind,int Weight)>();
        if(tier==5&&layout.Raw>0)kinds.Add(("Raw",layout.Raw));
        if(layout.Manufactured>0)kinds.Add(("Manufactured",layout.Manufactured));
        if(layout.Encoded>0)kinds.Add(("Encoded",layout.Encoded));
        if(kinds.Count==0)kinds.AddRange([("Manufactured",1),("Encoded",1)]);
        var kind=Weighted(kinds.ToArray(),draw);
        return Weighted(Materials.Where(row=>row.Kind==kind&&row.Tier==tier).Select(row=>(row.Name,row.Count)).ToArray(),draw);
    }
    private static T Weighted<T>((T Value,int Weight)[] rows,Draws draw)
    {
        var pick=draw.Next((uint)rows.Sum(row=>row.Weight));
        foreach(var (value,weight) in rows){if(pick<weight)return value;pick-=(uint)weight;}
        return rows[^1].Value;
    }
    /// <summary>Uniform draws from SHA-256(offer key id, hash, template id, counter): fixed per offer, independent of the board's random source.</summary>
    private sealed class Draws(NativeMissionOffer offer,ulong templateId)
    {
        private uint counter;
        internal uint Next(uint bound)
        {
            Span<byte> input=stackalloc byte[24];
            BitConverter.TryWriteBytes(input,offer.KeyId);BitConverter.TryWriteBytes(input[4..],offer.Hash);BitConverter.TryWriteBytes(input[8..],templateId);
            BitConverter.TryWriteBytes(input[16..],counter++);"MATR"u8.CopyTo(input[20..]);
            Span<byte> hash=stackalloc byte[32];SHA256.HashData(input,hash);
            return bound==0?0:(uint)(BitConverter.ToUInt64(hash)%bound);
        }
        internal uint Next(int bound)=>Next((uint)Math.Max(0,bound));
    }

    /// <summary>The material option's own records 42/48, before its credits/state/reputation/influence (EVIDENCE order and flags): the shared writer
    /// <see cref="NativeOnFootRewards.Records"/>, so its reduced form (<see cref="NativeOnFootRewards.Compact"/>) applies to every family alike.</summary>
    internal static IEnumerable<EdServerMissionParam> MaterialRecords(NativeMissionOption option,int n)=>NativeOnFootRewards.Records(option,n);

    // ================================================================ hand-in
    // One grant path for every family: NativeOnFootRewards.Prepare credits the option's microresource at the hand-in (a ship material to the save's
    // materials, an on-foot item to the ship locker) and NativeOnFootRewards.Write answers S50 with the S38/S28/S30 documents.
}
