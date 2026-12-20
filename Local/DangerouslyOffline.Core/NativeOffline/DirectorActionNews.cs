namespace DangerouslyOffline.Core;

/// <summary>News from a committed procurement order and its own CG ledger. Plans and simulated
/// community totals are never evidence of a sale. The feed retains facts, not translated articles.</summary>
internal static class DirectorActionNews
{
    internal static IEnumerable<WorldEvent> Events(DirectorAction action,CommunityGoal goal,CommunityGoalState state,long end,string scope,long now)
    {
        if(string.IsNullOrWhiteSpace(scope)||string.IsNullOrWhiteSpace(action.Key)||action.GoalId!=goal.Id||goal.Id==0
           ||action.At<=0||action.At>now||goal.StartUnix>now||goal.ExpiryUnix<=goal.StartUnix
           ||goal.Source!="director"||goal.GoalType!="trade"||goal.MarketId==0||goal.SystemAddress==0||goal.Tiers.Count==0
           ||goal.Commodities.Count!=1||goal.FinalTotal!=0||goal.FinalContributors!=0||action.Reserved<=0
           ||action.Target<=0||action.Target!=goal.Tiers[^1].Target||string.IsNullOrWhiteSpace(action.Commodity)
           ||Operation(action.Kind,false,"") is null)yield break;

        // Even identical initiatives in two solo ledgers must not deduplicate each other's entries.
        var thread=WorldEventLog.Id("cg",scope,action.Key,goal.Id,goal.StartUnix);
        var english=goal.Texts?.GetValueOrDefault("en")?.Title;
        WorldEvent Record(string kind,string phase,long time,long accepted=0,string? result=null)=>new(
            thread+":"+phase,time,kind,goal.SystemAddress,goal.Faction.Name.Length>0?[goal.Faction.Name]:[],[],scope,
            WorldEventLog.Payload(("thread",thread),("action",action.Key),("operation",action.Kind),("goalId",goal.Id),
                ("trigger",action.Trigger),("patron",action.SponsorPower),
                ("goal",goal.Title),("goalEn",english),("market",goal.MarketId),("marketName",goal.MarketName),
                ("systemName",goal.SystemName),("faction",goal.Faction.Name),("expiry",goal.ExpiryUnix),
                ("sourceMarket",action.SourceMarket),("sourceSystem",action.SourceSystem),("destination",action.Destination),
                ("commodity",action.Commodity),("commodityRu",action.CommodityRu),("target",action.Target),
                ("accepted",accepted),("first",goal.Tiers[0].Target),("reserved",action.Reserved),
                ("result",result),("released",result is null?null:action.Released)));

        var start=Math.Max(action.At,goal.StartUnix);
        if(start>=goal.ExpiryUnix)yield break;
        yield return Record(WorldEventKinds.GoalLaunched,"launched",start);
        var volume=state.Contribution;
        var credited=action.LastContributionUnix;
        if(volume>0&&(credited<start||credited>now||credited>=goal.ExpiryUnix))yield break;
        if(!state.Complete)
        {
            if(volume>0&&volume<action.Target&&now<goal.ExpiryUnix)
                yield return Record(WorldEventKinds.GoalProgress,"progress:"+volume,credited,volume);
            yield break;
        }
        // Expiry alone is never a successful outcome. Only a filled order can close early.
        var full=volume>=action.Target;
        var close=full&&end>=start&&end<goal.ExpiryUnix?end:goal.ExpiryUnix;
        if(close>now||close<credited||volume<0||action.SettledUnix<close||action.SettledUnix>now
           ||action.Outcome!=(full?"full":volume>0?"partial":"expired"))yield break;
        yield return Record(WorldEventKinds.GoalConcluded,"concluded",close,volume,action.Outcome);
    }

    private static (string Headline,string Authorised)? Operation(string kind,bool ru,string system)=>kind switch
    {
        nameof(DirectorGoalKind.Procurement)=>ru
            ?($"Новый заказ на снабжение в системе {system}","Весь объём передан заказчику.")
            :($"Local supply contract in {system}","The full shipment is available to the buyer."),
        nameof(DirectorGoalKind.Preparation)=>ru
            ?($"В системе {system} пополняют оборонные резервы","Можно приступать к сборке оборудования.")
            :($"Defence stores sought in {system}","Equipment assembly has been authorised."),
        nameof(DirectorGoalKind.FactionAid)=>ru
            ?($"В системе {system} собирают припасы для фракции","Фракция разрешила выдать припасы своим подразделениям.")
            :($"Faction supply drive opens in {system}","The faction has cleared the supplies for issue to its units."),
        nameof(DirectorGoalKind.CivilianRelief)=>ru
            ?($"В системе {system} собирают помощь для жителей","Груз разрешили передать гражданским службам помощи.")
            :($"Civilian relief appeal opens in {system}","The cargo has been cleared for civilian relief."),
        nameof(DirectorGoalKind.AntiXeno)=>ru
            ?($"В системе {system} собирают груз для защиты от таргоидов","Снабженцы получили разрешение выдать груз силам AX.")
            :($"AX supply call goes out in {system}","The cargo has been cleared for anti-xeno operations."),
        nameof(DirectorGoalKind.Disaster)=>ru
            ?($"В системе {system} открыт срочный сбор помощи","Груз разрешили выдать для ликвидации последствий бедствия.")
            :($"Emergency supplies requested in {system}","The cargo has been cleared for disaster relief."),
        nameof(DirectorGoalKind.Expedition)=>ru
            ?($"В системе {system} снаряжают экспедицию","Экспедиция получила разрешение на вылет.")
            :($"Expedition seeks supplies in {system}","The expedition has clearance to depart."),
        _=>null,
    };

    // Each line describes the cause that was recorded at authorisation. The current system
    // state may already have changed when the pilot opens the article.
    internal static string Cause(string trigger,string sponsor,bool ru)
    {
        var patron=NativeNewsLanguage.Name(sponsor,ru);
        return trigger switch
        {
            "bgs.outbreak"=>ru?"Из-за вспышки болезни станции понадобились медикаменты.":"An outbreak prompted the station to call for medical supplies.",
            "medical.emergency"=>ru?"Местные медики запросили срочную поставку.":"Local medics have requested an emergency shipment.",
            "bgs.famine" or "famine.relief"=>ru?"Из-за нехватки продовольствия открыта экстренная закупка.":"Food shortages prompted an emergency purchase.",
            "bgs.drought"=>ru?"Станция открыла закупку на время засухи.":"The station opened the order in response to a drought.",
            "bgs.blight"=>ru?"Болезнь поразила местные посевы.":"Blight has struck local crops.",
            "bgs.infrastructurefailure"=>ru?"Снабжение потребовалось после аварии на инфраструктуре.":"An infrastructure failure prompted the appeal.",
            "bgs.naturaldisaster"=>ru?"Груз предназначен для пострадавших от стихийного бедствия.":"The cargo is for residents hit by a natural disaster.",
            "bgs.terroristattack"=>ru?"Груз запрашивают после теракта.":"The order follows a terrorist attack.",
            "bgs.pirateattack"=>ru?"Запасы понадобились после нападения пиратов.":"A pirate attack prompted the order.",
            "convoy.raided"=>ru?"После нападения на конвой станция ищет замену грузу.":"The station is seeking replacement supplies after a convoy raid.",
            "refinery.fire"=>ru?"Поставки потребовались после пожара на перерабатывающем предприятии.":"The request follows a refinery fire.",
            "war.pending"=>ru?"Стороны готовятся к возможному столкновению.":"Preparations began as the factions edged towards conflict.",
            "war.active"=>ru?"С началом боёв фракция открыла закупки для своих подразделений.":"The faction opened a supply line for its units after fighting broke out.",
            "war.civilians"=>ru?"Груз пойдёт гражданским службам в зоне боёв.":"The supplies are earmarked for civilian services in the combat zone.",
            "ax.Alert"=>ru?"Заказ поступил после предупреждения об угрозе таргоидов.":"A Thargoid alert prompted the order.",
            "ax.Invasion"=>ru?"Снабжение запросили в ответ на вторжение таргоидов.":"The order is a response to a Thargoid invasion.",
            "ax.Controlled"=>ru?"Заказ предназначен для сопротивления на занятой таргоидами территории.":"The order is for resistance crews inside Thargoid territory.",
            "campaign.convoy"=>ru?$"Инициатор снабжения конвоя — {patron}.":$"{patron} has commissioned supplies for a convoy.",
            "campaign.supply"=>ru?$"Заказ на пополнение оборонных резервов поддерживает {patron}.":$"{patron} is backing the effort to restock local defences.",
            "campaign.evacuation"=>ru?$"Сбор запасов для эвакуации поддерживает {patron}.":$"{patron} is backing the collection of evacuation supplies.",
            _=>""
        };
    }

    internal static (string Title,string Text)? Render(WorldEvent item,bool ru,IReadOnlyDictionary<string,string> values)
    {
        if(!values.TryGetValue("system",out var system)||!values.TryGetValue("faction",out var faction)
           ||Operation(item.Value("operation"),ru,system) is not {} operation)return null;
        var station=values["station"];
        var goal=values["goal"];
        var accepted=item.Number("accepted");
        var target=item.Number("target");
        var goods=ru&&item.Value("commodityRu").Length>0?item.Value("commodityRu"):NativeNewsLanguage.Name(item.Value("commodity"),ru);
        if(target==0||goods.Length==0)return null;

        if(item.Kind is WorldEventKinds.GoalLaunched or WorldEventKinds.GoalProgress)
        {
            if(accepted>=target)return null;
            var expiry=values["expiry"];
            var source=NativeNewsLanguage.Name(item.Value("sourceMarket"),ru);
            var region=NativeNewsLanguage.Name(item.Value("sourceSystem"),ru);
            var tip=source.Length==0||region.Length==0?"":ru
                ?$" На момент открытия заказа товар продавался на станции {source} в системе {region}."
                :$" When the order opened, {source} in {region} listed the cargo for sale.";
            var instructions=ru
                ?$"На доске заданий запишитесь на общую цель «{goal}». До {expiry} продайте товар «{goods}» на товарном рынке станции {station} в системе {system}.{tip}"
                :$"Sign up for the community goal “{goal}” on the mission board before selling {goods} on the commodity market at {station} in {system} by {expiry}.{tip}";
            if(accepted==0)
            {
                var reserved=item.Number("reserved");
                var opening=ru
                    ?$"Фракция {faction} заказала {target} т товара «{goods}» и зарезервировала {reserved} кр. на вознаграждения."
                    :$"{faction} placed an order for {target} t of {goods} and set aside {reserved} CR in rewards.";
                var cause=Cause(item.Value("trigger"),item.Value("patron"),ru);
                var headline=item.Value("trigger") switch
                {
                    "campaign.convoy"=>ru?$"В системе {system} собирают груз для конвоя":$"Convoy needs supplies in {system}",
                    "campaign.evacuation"=>ru?$"В системе {system} собирают припасы для эвакуации":$"Evacuation crews seek supplies in {system}",
                    "war.active"=>ru?$"Заказ на снабжение от фракции {faction}":$"{faction} seeks supplies in {system}",
                    _=>operation.Headline
                };
                return (headline,(cause.Length==0?"":cause+" ")+opening+"\n\n"+instructions);
            }
            return ru
                ?($"До закрытия заказа в системе {system} осталось {target-accepted} т",
                    $"Станция {station} приняла {accepted} т из {target} т по заказу фракции {faction}.\n\n{instructions}")
                :($"{system} needs another {target-accepted} t",
                    $"{station} has logged {accepted} t against the {target} t order from {faction}.\n\n{instructions}");
        }

        var authorised=operation.Authorised;
        if(item.Value("operation")==nameof(DirectorGoalKind.Expedition)&&item.Value("destination") is {Length:>0} destination)
            authorised=ru?$"Экспедиция в систему {destination} получила разрешение на вылет."
                :$"The expedition has clearance to depart for {NativeNewsLanguage.Name(destination,false)}.";
        var released=item.Number("released");
        var refund=released==0?"":ru?$" В бюджет фракции вернулось {released} кр.":$" The faction returned {released} CR to its budget.";
        var tally=ru
            ?$"По итогам общей цели «{goal}» на станции {station} в системе {system} приняли {accepted} т товара «{goods}» при заказе на {target} т."
            :$"The final tally for “{goal}” at {station} in {system} was {accepted} t of {goods} against a {target} t order.";
        return item.Value("result") switch
        {
            "full" when accepted>=target=>ru
                ?($"Заказ фракции {faction} выполнен",tally+" "+authorised)
                :($"{faction} receives its full order",tally+" "+authorised),
            "partial" when accepted>0&&accepted<target=>ru
                ?($"В системе {system} собрали лишь часть груза",tally+" Снабжение ограничено полученным грузом."
                    +(accepted<item.Number("first")?" До первого уровня вознаграждений не хватило поставок.":"")+refund)
                :($"{system} closes its books {target-accepted} t short",tally+" Only the supplies received can be issued."
                    +(accepted<item.Number("first")?" Deliveries fell below the first reward tier.":"")+refund),
            "expired" when accepted==0=>ru
                ?($"Заказ в системе {system} закрыт без поставок",tally+refund)
                :($"No deliveries for the {system} order",tally+refund),
            _=>null,
        };
    }
}
