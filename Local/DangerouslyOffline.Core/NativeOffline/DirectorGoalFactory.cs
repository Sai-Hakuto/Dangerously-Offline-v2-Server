using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Bind an observed need to a native, solo trade initiative. The caller proves a supplier for one
/// of the candidates. Only the ordinary subscribed market sale can advance the goal, even for AX.
/// </summary>
internal static class DirectorGoalFactory
{
    // Native commodity ids. Each manifest lists preferred imports first, independently of pack row order.
    private const uint Water=128049166, Titanium=128049174, Aluminium=128049176, Grain=128049180,
        Food=128049184, Fuel=128049202, Medicines=128049210, Generators=128049217, Purifiers=128049218,
        Components=128049225, Clothing=128049241, Cooling=128672308, Shelters=128672314,
        Oxygen=128673851, Cells=128673861, AdvancedMedicines=128682046, Survival=128682048;
    private static readonly Dictionary<uint,(string En,string Ru)> Names=new()
    {
        [Water]=("Water","Вода"), [Titanium]=("Titanium","Титан"), [Aluminium]=("Aluminium","Алюминий"),
        [Grain]=("Grain","Зерно"), [Food]=("Food Cartridges","Пищевые картриджи"),
        [Fuel]=("Hydrogen Fuel","Водородное топливо"), [Medicines]=("Basic Medicines","Базовые медикаменты"),
        [Generators]=("Power Generators","Электрогенераторы"), [Purifiers]=("Water Purifiers","Очистители воды"),
        [Components]=("Computer Components","Компьютерные компоненты"), [Clothing]=("Clothing","Одежда"),
        [Cooling]=("Thermal Cooling Units","Блоки охлаждения"), [Shelters]=("Evacuation Shelter","Эвакуационное убежище"),
        [Oxygen]=("Liquid Oxygen","Жидкий кислород"), [Cells]=("Emergency Power Cells","Аварийные энергоячейки"),
        [AdvancedMedicines]=("Advanced Medicines","Усовершенствованные медикаменты"),
        [Survival]=("Survival Equipment","Снаряжение для выживания")
    };
    private static readonly Dictionary<DirectorGoalKind,uint[]> Manifests=new()
    {
        [DirectorGoalKind.Procurement]=Names.Keys.ToArray(),
        [DirectorGoalKind.Preparation]=[Generators,Cells,Components,Titanium,Aluminium,Fuel,Food,Water],
        [DirectorGoalKind.FactionAid]=[Cooling,Titanium,Medicines,Generators,Aluminium,Fuel,Food,Water],
        [DirectorGoalKind.CivilianRelief]=[Shelters,Medicines,Survival,Food,Water,Clothing,AdvancedMedicines,Generators,Grain],
        [DirectorGoalKind.AntiXeno]=[Cells,Cooling,AdvancedMedicines,Generators,Medicines,Titanium,Food,Water],
        [DirectorGoalKind.Disaster]=[Purifiers,Generators,Shelters,Medicines,Food,Water,Grain,Survival,AdvancedMedicines],
        [DirectorGoalKind.Expedition]=[Survival,Oxygen,Fuel,Components,Generators,Medicines,Food,Water]
    };

    internal static string GoodsName(uint id,bool russian)=>Names.TryGetValue(id,out var name)?(russian?name.Ru:name.En):"";

    // Use the same category weights as BGS relief. An outbreak accepts medicine, a famine needs food.
    internal static IReadOnlySet<uint> ReliefGoods(DirectorGoalKind kind,string state)=>
        Manifests[kind].Where(id=>StateNeeds.Need([state],NativeMissionCommodities.Reference.Category(id))>1).ToHashSet();

    private static bool Named(string text)=>text.Length is >0 and <=128&&!string.IsNullOrWhiteSpace(text)&&!text.Any(char.IsControl);

    internal static IEnumerable<uint> Candidates(DirectorGoalKind kind,CommunityGoalSite site)
    {
        var market=site.Market;
        var faction=site.Faction;
        if(!Manifests.TryGetValue(kind,out var goods)||market.IsFleetCarrier||market.MarketId is 0 or ulong.MaxValue
            ||site.SystemAddress is 0 or >FactionIdentity.SystemMask||!Named(site.SystemName)||!Named(market.Name)
            ||faction.Hidden||!Named(faction.Name)||faction.Name!=market.ControllingFaction
            ||faction.ListedSystem!=0&&faction.ListedSystem!=site.SystemAddress
            ||faction.Id is 0 or NativeAxBonds.ThargoidFactionId||FactionIdentity.IsSuperpower(faction.Id)
            ||FactionIdentity.Ordinal(faction.Id)>=FactionIdentity.MaximumOrdinals
            ||faction.HomeSystem==0||FactionIdentity.HomeSystem(faction.Id)!=faction.HomeSystem)yield break;

        // The same dock markers and service spellings the client document and mission board use.
        var services=EconomyMappers.DocumentServiceKeys(market);
        if(!services.Contains("dock")||!services.Contains("commodities")||!NativeMissionHandIn.Board(market))yield break;
        foreach(var id in goods)
        {
            // Match StationTradeView's pure import rows. A dumping price is not evidence of demand.
            if(market.Row(id) is not {Supply:0,Demand:>0,SellPrice:>0}||market.IsProhibited(id))continue;
            if(!NativeLiveBoard.MarketGood(id)||!NativeMissionCommodities.Reference.CreatedAnywhere(id)
                ||BlackMarketLaw.ContrabandCategories.Contains(NativeMissionCommodities.Reference.Category(id).Trim(),StringComparer.OrdinalIgnoreCase))continue;
            yield return id;
        }
    }

    internal static CommunityGoal? Create(ulong id,DirectorGoalKind kind,CommunityGoalSite site,long startUnix,long expiryUnix,
        string destination="",uint? commodity=null,long available=128)
    {
        if(id is 0 or >uint.MaxValue||startUnix<=0||expiryUnix<=startUnix||expiryUnix>DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ||expiryUnix-startUnix>CommunityGoalModel.MaximumDurationSeconds)return null;
        if(destination.Length>0&&!Named(destination))return null;
        if(kind==DirectorGoalKind.Expedition&&(destination.Length==0||destination.Trim().Equals(site.SystemName.Trim(),StringComparison.OrdinalIgnoreCase)))return null;
        var selected=Candidates(kind,site).FirstOrDefault(value=>commodity is null||commodity==value);
        if(selected==0||site.Market.Row(selected) is not {} row)return null;

        // A solo request is capped at 128 t and never exceeds the observed demand. The single reward
        // band pays 4,000 CR per tonne of the last reached tier, separately from the market sale.
        var target=Math.Min(128L,Math.Min(row.Demand,available));
        if(target<1)return null;
        var goal=new CommunityGoal
        {
            Id=id,Source="director",GoalType="trade",ActivityType="tradelist",Commodities=[selected],
            StartUnix=startUnix,ExpiryUnix=expiryUnix,SystemAddress=site.SystemAddress,SystemName=site.SystemName,
            MarketId=site.Market.MarketId,MarketName=site.Market.Name,
            Faction=new(){Id=site.Faction.Id,Name=site.Faction.Name,HomeSystem=site.Faction.HomeSystem,
                Government=site.Government,Allegiance=site.Allegiance},
            FinalTotal=0,FinalContributors=0,TopNContributors=0,RewardLevels=[100]
        };
        foreach(var tonnes in new[]{16,8,4,2,1}.Select(divisor=>(target+divisor-1)/divisor).Distinct())
            goal.Tiers.Add(new(){Label=$"Уровень {goal.Tiers.Count+1}",Target=tonnes,Cash=[4_000*tonnes]});

        // GoalEvents uses the primary bulletin for Russian news and the "en" variant for English.
        var ru=Bulletin(kind,goal,destination,true);
        goal.Title=ru.Title;goal.Subtitle=ru.Subtitle;goal.Body=ru.Body;goal.Success=ru.Success;goal.Fail=ru.Fail;
        goal.Texts=new(){["en"]=Bulletin(kind,goal,destination,false)};
        try
        {
            goal.Validate();
            goal.For("en").Validate();
            return goal;
        }
        catch(InvalidDataException){return null;} // Invalid pack text cannot be served as a native bulletin.
    }

    private static CommunityGoalTexts Bulletin(DirectorGoalKind kind,CommunityGoal goal,string destination,bool russian)
    {
        var faction=NativeNewsLanguage.Name(goal.Faction.Name,russian);
        var station=NativeNewsLanguage.Name(goal.MarketName,russian);
        var system=NativeNewsLanguage.Name(goal.SystemName,russian);
        var area=destination.Length==0?system:NativeNewsLanguage.Name(destination,russian);
        var goods=GoodsName(goal.Commodities[0],russian);
        var target=goal.Tiers[^1].Target;
        var (title,reason)=kind switch
        {
            DirectorGoalKind.Procurement=>russian
                ?($"Поставка груза «{goods}» на станцию {station}",$"Местный заказчик — {faction}.")
                :($"Deliver {goods} to {station}",$"{faction} has opened a local procurement contract."),
            DirectorGoalKind.Preparation=>russian
                ?($"Подготовка к конфликту в системе {area}",$"Фракция {faction} пополняет резервы на случай боевых действий.")
                :($"Preparing for Conflict in {area}",$"{faction} is building up reserves in case fighting breaks out."),
            DirectorGoalKind.FactionAid=>russian
                ?($"Снабжение фракции {faction}",$"Фракция {faction} просит доставить припасы для своих сил в системе {area}.")
                :($"Resupply for {faction}",$"{faction} is asking hauliers to supply its forces in {area}."),
            DirectorGoalKind.CivilianRelief=>russian
                ?($"Помощь мирным жителям системы {area}",$"Фракция {faction} собирает помощь для жителей районов, где идут бои.")
                :($"Civilian Relief for {area}",$"{faction} is collecting supplies for civilians caught in the fighting."),
            DirectorGoalKind.AntiXeno=>russian
                ?($"Снабжение обороны от таргоидов в системе {area}",$"Фракция {faction} запрашивает грузы для экипажей, противостоящих таргоидам.")
                :($"Anti-Xeno Supplies for {area}",$"{faction} needs supplies for crews defending against the Thargoids."),
            DirectorGoalKind.Disaster=>russian
                ?($"Помощь пострадавшим в системе {area}",$"Фракция {faction} собирает грузы для экстренной помощи населению.")
                :($"Disaster Relief for {area}",$"{faction} is requesting emergency supplies for residents of {area}."),
            DirectorGoalKind.Expedition=>russian
                ?($"Сбор грузов для экспедиции в {area}",$"Фракция {faction} собирает запасы для дальней экспедиции в {area}.")
                :($"Outfitting the {area} Expedition",$"{faction} is gathering stores in {system} for a long-range expedition to {area}."),
            _=>throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return russian?new()
        {
            Title=title,
            Subtitle=$"Заявка на {target} т груза «{goods}». До продажи запишитесь на доске заданий станции {station}.",
            Body=$"{reason}\n\nНа станции {station} в системе {system} запишитесь на доске заданий, затем продайте товар «{goods}» на местном рынке. Можно привозить груз частями. Продажи до регистрации не засчитываются.",
            Success=$"Станция {station} завершила сбор груза «{goods}».",
            Fail=$"Срок заявки на груз «{goods}» истёк. Первый уровень не достигнут."
        }:new()
        {
            Title=title,
            Subtitle=$"Pilots are asked to deliver {target} t of {goods}. Sign up on the mission board at {station} before selling.",
            Body=$"{reason}\n\nSign up on the mission board at {station} in {system}, then sell {goods} on the station's commodity market. You can deliver in several trips. Earlier sales do not count.",
            Success=$"The appeal for {goods} at {station} has closed.",
            Fail=$"The appeal for {goods} expired before it reached the first tier.",
            Tiers=goal.Tiers.Select((_,i)=>$"Tier {i+1}").ToList()
        };
    }
}
