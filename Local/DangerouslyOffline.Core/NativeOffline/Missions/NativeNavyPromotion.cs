using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Navy promotion missions (docs/v2/NAVY-PROMOTIONS-1220.md). At a full visible bar the commander can take one promotion
/// per navy from an aligned giver in scope (no Cordial requirement since 2026-12-20, owner). Only the promotion's turn-in grants the next rank
/// (<see cref="NativeRanks.Promote"/>).
/// <para>SOURCED (research note 3.3, community wiki): at 100 % progress aligned factions where the commander is Cordial or better offer a promotion
/// mission. Completing it gives +1 rank. The titles read "Federal Navy …" / "Imperial Navy …". INFERRED: the client's _RankFed / _RankEmp mission names
/// (navy duty texts in 334925 and 337337) are those missions. UNKNOWN: the official template and offer shape (never captured). POLICY: every rank is
/// gated; the courier promotion is always offered, freight and a combat strike beside it. Courier 79960, delivery 79966, strikes 79996 / 79936
/// use the respective _RankFed / _RankEmp titles.</para>
/// </summary>
internal static class NativeNavyPromotions
{
    internal static readonly NativeNavyPromotionFamily Family=new();
    internal static readonly NativeNavyDeliveryFamily Delivery=new();
    internal static readonly NativeNavyMassacreFamily Massacre=new();
    internal static readonly NativeNavyAssassinateFamily Assassinate=new();
    internal static bool IsPromotion(NativeMissionFamily family)=>family is NativeNavyPromotionFamily or NativeNavyDeliveryFamily or INativeNavyCombatPromotion;
    internal static bool IsPromotionKey(string key)=>key is NativeNavyPromotionFamily.FamilyKey or NativeNavyDeliveryFamily.FamilyKey
        or NativeNavyMassacreFamily.FamilyKey or NativeNavyAssassinateFamily.FamilyKey;

    // An ordinary trade must not reroll a valid 15-minute board. Only replace an unfit shipment.
    internal static bool UnfitShipment(AccountState account,NativeMissionBoard board,NativeMissionGate gate)
        =>board.Offers.Any(o=>o.Family==NativeNavyDeliveryFamily.FamilyKey
            &&(!gate.Enabled(Delivery)||o.CargoQuantity<=0||o.CargoQuantity>FreeHold(account)));

    internal static long FreeHold(AccountState account)
    {
        if(account.NativeSave is not {} save)return 0;
        var ship=NativeStationModel.CurrentShip(save);
        return Math.Max(0,NativeStationModel.CargoCapacity(ship)-ship.Cargo.Sum(row=>(long)row.Quantity));
    }
    /// <summary>Promotion offers one board may hold besides every other bound: per navy the courier, the freight and a strike.</summary>
    internal const int MaximumOffers=6;

    /// <summary>The superpower whose aligned factions offer a navy's promotion.</summary>
    internal static ulong Superpower(string navy)=>navy=="federation"?FactionIdentity.Federation:FactionIdentity.Empire;

    // Ten awards of 0.1 can leave a one-ULP deficit. Treat only floating-point noise as full, also on old saves.
    internal static bool Full(double progress)=>double.IsFinite(progress)&&progress>=1-1e-12;

    internal static bool Due(AccountState account,NativeRankPolicy policy,string navy,int rank)=>
        policy.Enabled && NativeRankPolicy.Navies.Contains(navy) && policy.Ladders.TryGetValue(navy,out var ladder) &&
        rank>=0 && rank<Math.Min(ladder.Maximum,NativeRankPolicy.AbsoluteMaximumRank) &&
        account.NativeProfile.Ranks.GetValueOrDefault(navy)==rank && Full(account.NativeProfile.RankProgress.GetValueOrDefault(navy));

    private static bool Held(AccountState account,string navy)=>
        account.NativeMissions?.Active.Any(m=>m.Offer.PromotionNavy==navy&&!NativeMissionFailureChain.Done(m))==true;

    /// <summary>OWNER 2026-12-20 (a test system: Imperial stations offered no promotion): no Cordial requirement. Every aligned giver that does not
    /// withhold work offers the promotion; the most trusted first (<see cref="Givers"/>). A configured minimum
    /// (<see cref="NativeRankPolicy.NavyMinimumGiverReputation"/>, default -100: none) can bring a standing requirement back.</summary>
    private static bool Eligible(AccountState account,NativeRankPolicy policy,ulong giver)=>
        NativeReputationServices.Value(account,giver)>=policy.NavyMinimumGiverReputation&&!NativeJusticeSummons.Withholds(account,giver);

    /// <summary>Tabs and accept requests can refer to an older board without a new digest.</summary>
    internal static bool Listed(AccountState account,NativeRankPolicy policy,NativeMissionGate gate,NativeMissionFamily family,NativeMissionOffer offer)
    {
        if(!IsPromotion(family))return true;
        if(family is NativeNavyDeliveryFamily&&(offer.CargoQuantity<=0||offer.CargoQuantity>FreeHold(account)))return false;
        return gate.Enabled(family)&&offer.PromotionNavy is {} navy&&Due(account,policy,navy,offer.PromotionRank)
            &&offer.GiverSuperpower==Superpower(navy)&&Eligible(account,policy,offer.GiverFaction)&&!Held(account,navy);
    }

    /// <summary>
    /// The navies waiting for a promotion mission, with their current rank: rank policy enabled, rank below the ladder maximum, progress at 1, no
    /// active promotion mission for that navy. Pending progress is independent of whether this station has an eligible giver.
    /// </summary>
    internal static IReadOnlyList<(string Navy,int Rank)> Pending(AccountState account,NativeRankPolicy policy)
    {
        if(!policy.Enabled||account.NativeProfile is not {} profile)return [];
        var pending=new List<(string,int)>();
        foreach(var navy in NativeRankPolicy.Navies)
        {
            var rank=profile.Ranks.GetValueOrDefault(navy);
            if(Due(account,policy,navy,rank)&&!Held(account,navy))pending.Add((navy,rank));
        }
        return pending;
    }

    /// <summary>All eligible in-scope minor factions, including those beyond the ordinary giver seats.
    /// Most trusted first, then the lower id. A promotion stays pending if no giver qualifies.</summary>
    internal static IReadOnlyList<StarsystemFaction> Givers(AccountState account,NativeRankPolicy policy,string navy,IEnumerable<StarsystemFaction> givers)=>
        givers.Where(giver=>giver.Superpower==Superpower(navy)&&NativeMissionServices.VisibleGiver(giver)&&Eligible(account,policy,giver.Id))
            .OrderByDescending(giver=>NativeReputationServices.Value(account,giver.Id)).ThenBy(giver=>giver.Id).ToArray();

    /// <summary>
    /// The board's promotion signature: each pending navy, its rank and its eligible givers in scope (the stored "c" suffix is kept for saved boards). Null when nothing is pending (every
    /// board of a commander without a pending navy keeps null, so nothing changes for him). A digest whose signature differs from the held board's
    /// rebuilds it (the cap reached at this station, a giver come into scope, a promotion abandoned or failed, or just accepted). The held promotion
    /// missions (id, failed or running) are part of it, so a promotion accepted and failed between two board reads still changes it.
    /// </summary>
    internal static string? Signature(AccountState account,NativeRankPolicy policy,IEnumerable<StarsystemFaction> givers)
    {
        var pending=Pending(account,policy);
        if(pending.Count==0)return null;
        var all=givers.ToArray();
        var held=account.NativeMissions?.Active.Where(mission=>mission.Offer.PromotionNavy is not null)
            .Select(mission=>mission.MissionId.ToString(CultureInfo.InvariantCulture)+(NativeMissionFailureChain.Done(mission)?"f":"r")).Order(StringComparer.Ordinal)??Enumerable.Empty<string>();
        return string.Join(";",pending.Select(item=>item.Navy+":"+item.Rank.ToString(CultureInfo.InvariantCulture)+":"
            +string.Join(",",Givers(account,policy,item.Navy,all)
                .Select(giver=>giver.Id.ToString(CultureInfo.InvariantCulture)+"c"))))
            +"|"+string.Join(",",held);
    }

    /// <summary>The client's own rank-up label of the rank a promotion from <paramref name="rank"/> gives (rankup_label_&lt;navy&gt;_&lt;n&gt;, 337337 EN/RU).</summary>
    internal static string Label(string navy,int rank,bool russian)
    {
        var next=Math.Clamp(rank+1,1,14);
        if(navy=="federation")
            return russian?"Повышение до звания «"+FederationRu[next]+"» на флоте Федерации":"Federal Navy Promotion to "+FederationEn[next]; // lang-ok: data (client loc rankup_label_federation_n)
        return russian?"Повышение до звания «"+EmpireRu[next]+"» на флоте Империи":"Imperial Navy Promotion to "+EmpireEn[next]; // lang-ok: data (client loc rankup_label_empire_n)
    }
    private static readonly string[] FederationEn=["None","Recruit","Cadet","Midshipman","Petty Officer","Chief Petty Officer","Warrant Officer","Ensign","Lieutenant",
        "Lt. Commander","Post Commander","Post Captain","Rear Admiral","Vice Admiral","Admiral"];
    private static readonly string[] EmpireEn=["None","Outsider","Serf","Master","Squire","Knight","Lord","Baron","Viscount","Count","Earl","Marquis","Duke","Prince","King"];
    // lang-ok: data (client 337337 loc, rankup_label_*_n, Russian)
    private static readonly string[] FederationRu=["","Рекрут","Кадет","Гардемарин","Старшина","Главный старшина","Уорент-офицер","Энсин","Лейтенант",
        "Капитан-лейтенант","Начальник гарнизона","Командир корабля","Контр-адмирал","Вице-адмирал","Адмирал"];
    // lang-ok: data (client 337337 loc, rankup_label_*_n, Russian)
    private static readonly string[] EmpireRu=["","Чужак","Крепостной","Мастер","Оруженосец","Рыцарь","Лорд","Барон","Виконт","Граф","Эрл","Маркиз","Герцог","Принц","Король"];
}

/// <summary>
/// "NavyPromotion": the navy promotion mission on the captured courier 79960 chain (objectives, records, reward and turn-in of <see cref="NativeCourierFamily"/>)
/// under the name Mission_Courier_RankFed / Mission_Courier_RankEmp (the client's 23-key navy courier set). Never generated by a board pass: placed by
/// the board's promotion step (NativeMissionServices.Generate) for a pending navy only, so it is not in <see cref="NativeMissionFamilies.Handlers"/>; the
/// gate offers it unless "-NavyPromotion" withdraws it (<see cref="NativeMissionGate.Enabled"/>).
/// </summary>
internal sealed class NativeNavyPromotionFamily:NativeCourierFamily
{
    internal const string FamilyKey="NavyPromotion",Federal="Mission_Courier_RankFed",Imperial="Mission_Courier_RankEmp";
    /// <summary>INFERRED row: the client's "Rank Progression" label (mission_contract_rankup, a server-sent key the exe does not hold) with the rank the
    /// mission gives, in the shape of the other label rows (type 1, flag 1). Owner test item.</summary>
    internal const string RankUpLabel="$Mission_Contract_RankUp;";
    public override string Key=>FamilyKey;
    public override string Template=>Federal;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.PromotionNavy=="empire"?Imperial:Federal;
    /// <summary>No board pass generates it (the board's promotion step does).</summary>
    public override int BoardPass=>-1;
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];

    /// <summary>The promotion offers of <paramref name="navy"/> from <paramref name="rank"/> for this giver: the courier's offers renamed and marked.</summary>
    internal IEnumerable<NativeMissionOffer> Promotion(NativeMissionContext context,StarsystemFaction giver,int ordinal,string navy,int rank)
    {
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            offer.Family=Key;offer.Variant=navy=="empire"?Imperial:Federal;offer.PromotionNavy=navy;offer.PromotionRank=rank;
            yield return offer;
        }
    }
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var rows=base.OfferParams(offer).ToList();
        if(offer.PromotionNavy is {} navy)
        {
            var at=rows.FindIndex(row=>row.Name.ToString()=="$MISSIONUTIL_CONTRACT_DELIVERTO;");
            rows.Insert(at<0?0:at+1,new(RankUpLabel,NativeNavyPromotions.Label(navy,offer.PromotionRank,NativeMissionDisplay.Russian),1,1));
        }
        return rows;
    }
}
