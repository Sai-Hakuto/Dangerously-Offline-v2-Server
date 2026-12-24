using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>
/// The native data dispatch capture point of the wallet ledger (TerminalConcept CONCEPT.md 9.1, layer 1): maps a route that moved credits to a
/// category, a source id and a Russian label, like <see cref="NativeCommanderStatistics"/> maps routes to its counters. The amount is always the
/// observed balance change of the dispatch (never a request field). A route not listed here records nothing; its change becomes a
/// <c>reconcile</c> row at the end of the transaction, so a missing entry is visible, never silent.
/// </summary>
internal static class NativeWalletRoutes
{
    internal sealed record Entry(string Category,string Source,string Label,bool Transfer=false);

    /// <summary>The wallet entry of a dispatch that changed the balance by <paramref name="delta"/>; null for a route without one.</summary>
    internal static Entry? Classify(string path,IReadOnlyDictionary<string,string> query,long delta)
    {
        var income=delta>0;
        const string E="/2.0/elite/";
        if(path==NativeMarketServices.TradePath)
        {
            var qty=query.GetValueOrDefault("qty");
            var amount=qty is {Length:>0 and <=9}&&qty.All(char.IsAsciiDigit)?": "+qty+" т":""; // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            return new(NativeWallet.Trade,income?"market.sell":"market.buy",(income?"Продажа товара":"Покупка товара")+amount); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        }
        if(path.StartsWith(E+"market/",StringComparison.Ordinal))return new(NativeWallet.Trade,"market",income?"Торговля: доход":"Торговля: расход"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeCombatServices.VoucherRedeem)
            return new(NativeWallet.Combat,"voucher.redeem",query.GetValueOrDefault("type") switch
            {
                "bounty"=>"Награды за головы","bond" or "CombatBond"=>"Боевые облигации",_=>income?"Погашение ваучеров":"Ваучеры: списание", // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            });
        if(path==E+"crime/pay")return new(NativeWallet.Justice,"crime.pay","Оплата штрафов и наград за голову"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==E+"crime/vessel/release")return new(NativeWallet.Justice,"crime.release","Выкуп арестованного корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==E+"crime/handin")return new(NativeWallet.Justice,"crime.handin","Сдача властям"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeCrime2Services.Payoff)return new(NativeWallet.Justice,"crime2.payoff","Погашение штрафов и наград за голову"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeCrime2Services.VesselClean)return new(NativeWallet.Justice,"crime2.clean","Очистка репутации корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        // resurrect type=recover (a wanted death: the criminal debt) and type=handin (a surrender) settle bounties, not insurance.
        if(path==NativeCombatServices.Resurrect&&query.GetValueOrDefault("type") is "recover" or "handin")
            return new(NativeWallet.Justice,"crime.settle","Оплата долга перед законом"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeCombatServices.Resurrect||path==E+"ship/destroyed/vacant")return new(NativeWallet.Upkeep,"insurance.rebuy","Страховка: выкуп корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeStationServices.Repair)return new(NativeWallet.Upkeep,"station.repair","Ремонт"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeStationServices.Refuel||path==E+"fuel/set")return new(NativeWallet.Upkeep,"station.refuel","Заправка"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeStationServices.Restock)return new(NativeWallet.Upkeep,"station.restock","Пополнение боеприпасов"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==E+"service/limpets")return new(NativeWallet.Upkeep,"station.limpets","Дроны-сборщики"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeExplorationSaleServices.Sell||path==NativeExplorationSaleServices.Multisell)
            return new(NativeWallet.Explore,"cartographics.sell","Картографические данные"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeOrganicServices.Sell)return new(NativeWallet.Explore,"vistagenomics.sell","Данные экзобиологии"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeShipyardServices.Buy)return new(NativeWallet.Ships,"shipyard.buy",income?"Обмен корабля":"Покупка корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==E+"shipyard/ships/sell")return new(NativeWallet.Ships,"shipyard.sell","Продажа корабля"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeShipyardServices.ModulesTrade)return new(NativeWallet.Ships,"outfitting.trade",income?"Продажа модулей":"Покупка модулей"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"shipyard/",StringComparison.Ordinal)||path.StartsWith(E+"commander/ship",StringComparison.Ordinal)
            ||path==E+"commander/storedmodules")return new(NativeWallet.Ships,"shipyard",income?"Верфь: возврат":"Верфь: перевозка и хранение"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(NativeOnFootVendorServices.Root,StringComparison.Ordinal))
        {
            var tail=path[NativeOnFootVendorServices.Root.Length..];
            if(tail=="handin")return new(NativeWallet.Explore,"vendor.handin","Сдача данных"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            if(tail.StartsWith("engineers/",StringComparison.Ordinal)||tail.EndsWith("/upgrade",StringComparison.Ordinal))
                return new(NativeWallet.Engineer,"vendor.upgrade","Улучшение снаряжения"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            if(tail.StartsWith("microresources/",StringComparison.Ordinal)&&income)return new(NativeWallet.Trade,"vendor.sell","Продажа предметов"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            return new(NativeWallet.Ships,"vendor."+(income?"sell":"buy"),income?"Продажа снаряжения":"Покупка снаряжения"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        }
        if(path.StartsWith(E+"crafting/",StringComparison.Ordinal))return new(NativeWallet.Engineer,"engineer","Инженер: оплата"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"techbroker/",StringComparison.Ordinal))return new(NativeWallet.Engineer,"techbroker","Техброкер"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path==NativeCarrierManagement.Banking)
            return new(NativeWallet.Carrier,"carrier.bank",income?"Перевод с банка носителя":"Перевод в банк носителя",Transfer:true); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"fleetcarrier/vendor/",StringComparison.Ordinal))return new(NativeWallet.Carrier,"carrier.buy",income?"Носитель: возврат":"Покупка носителя"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"fleetcarrier/",StringComparison.Ordinal))return new(NativeWallet.Carrier,"carrier.service",income?"Носитель: доход":"Носитель: услуги"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"mission/",StringComparison.Ordinal))return new(NativeWallet.Mission,"mission.depot",income?"Миссия: выплата":"Миссия: штраф"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"initiative/",StringComparison.Ordinal))return new(NativeWallet.Mission,"cg.reward","Награда общественной цели"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"npccrew/",StringComparison.Ordinal))return new(NativeWallet.Other,"crew.hire","Экипаж: найм"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        if(path.StartsWith(E+"taxi/",StringComparison.Ordinal))return new(NativeWallet.Other,"taxi","Такси Apex"); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        return null;
    }

    /// <summary>After a dispatch (inside its transaction): records the balance change since <paramref name="mark"/> under the route's entry.</summary>
    internal static void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeWallet.Mark mark,Func<NativeWalletPlace?> place)
    {
        try
        {
            var delta=account.Commander.Credits-mark.Credits;
            if(delta==0||Classify(path,query,delta) is not {} entry)return;
            NativeWallet.Capture(account,mark,entry.Category,entry.Source,entry.Label,null,place(),entry.Transfer);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","route.failed","The wallet route hook failed; reconciliation covers it.",
                new Dictionary<string,string?>{["route"]=path},error);
        }
    }

    /// <summary>
    /// After a mission RPC (inside its transaction): the balance change as one Миссии row. When exactly one mission left the active list, the
    /// row refers to it and carries its server-built title.
    /// </summary>
    /// <param name="failedBefore">Missions already failed before the call: a mission that failed in it stays listed (NativeMissionFailureChain) and is the
    /// row's mission as a removed one is.</param>
    internal static void Mission(AccountState account,NativeWallet.Mark mark,IReadOnlyList<NativeMission> activeBefore,long now,IReadOnlySet<ulong>? failedBefore=null)
    {
        try
        {
            var delta=account.Commander.Credits-mark.Credits;
            if(delta==0)return;
            var active=account.NativeMissions.Active.Select(mission=>mission.MissionId).ToHashSet();
            var removed=activeBefore.Where(mission=>!active.Contains(mission.MissionId)
                ||failedBefore is not null&&!failedBefore.Contains(mission.MissionId)&&NativeMissionFailureChain.Done(mission)).ToList();
            var mission=removed.Count==1?removed[0]:null;
            var title=mission is null?null:TerminalViews.MissionTitle(mission,labelled:true);
            var label=delta>0?(title is null?"Награда за миссию":"Награда: "+title):(title is null?"Миссия: списание":"Списание: "+title); // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
            var place=mission is null?null:new NativeWalletPlace{SystemAddress=mission.Offer.GiverSystem,SystemName=Name(mission.Offer.GiverSystemName),
                MarketId=mission.Offer.GiverMarket,StationName=Name(mission.Offer.GiverMarketName)};
            NativeWallet.Capture(account,mark,NativeWallet.Mission,delta>0?"mission.reward":"mission.charge",label,
                mission is null?null:new NativeWalletRef{Type="mission",Id=TerminalViews.Id(mission.MissionId)},place);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","wallet","mission.failed","The wallet mission hook failed; reconciliation covers it.",exception:error);
        }
    }

    /// <summary>The place of a row: the current system and the market the commander walks at (after a taxi ride the ship is elsewhere), else the docked one.</summary>
    internal static NativeWalletPlace? Place(AccountState account,ITerminalNames? names)
    {
        if(account.NativeSave is not {} save||save.Profile.CurrentSystem==0)return null;
        var system=save.Profile.CurrentSystem;
        var market=save.OnFoot?.MarketId??save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId)?.MarketLocation?.MarketId??0;
        return new NativeWalletPlace{SystemAddress=system,SystemName=Name(names?.System(system)),MarketId=market,StationName=market==0?null:Name(names?.Station(system,market))};
    }
    private static string? Name(string? value)=>string.IsNullOrEmpty(value)?null:value.Length<=NativeWalletPolicy.MaximumNameChars?value:value[..NativeWalletPolicy.MaximumNameChars];
    internal static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
