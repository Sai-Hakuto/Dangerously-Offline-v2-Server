namespace DangerouslyOffline.Core.Economy.DirectorV2;

internal sealed record NewsText(string Key, string English, string Russian);

/// <summary>Public copy only. The caller passes the committed facts and keys of earlier
/// publications in chronological order. Reading either language consumes no choices.</summary>
internal static class StoryNews
{
    private readonly record struct Pair(string En, string Ru);

    internal static NewsText Render(Bulletin item, IReadOnlyList<string> recent)
    {
        // Stable slot IDs within this catalogue version. Keep the same slot for both languages.
        var family = $"v1.{item.Beat}.";
        var seed = FormattableString.Invariant($"{family}{item.RootId}/{item.Ordinal}/{item.Speaker}");
        var variants = item.Beat is Beat.WarStarted or Beat.WarUpdate or Beat.Ceasefire ? 8 : 4;
        var slot = NativeNewsStories.Pick(seed, variants);
        var key = family + slot;
        for (var i = 1; i < variants && recent.TakeLast(variants - 1).Any(k => k.StartsWith(key + "|", StringComparison.Ordinal)); i++)
        {
            slot = (slot + 1) % variants;
            key = family + slot;
        }

        var article = item.Beat switch
        {
            Beat.WarStarted or Beat.WarUpdate or Beat.Ceasefire or Beat.ControlChanged => Politics(item, slot),
            Beat.FrontChanged => Front(item, slot),
            Beat.VoyageHeld or Beat.CargoArrived => throw new NotSupportedException("Voyage news requires a voyage record."),
            _ => Freight(item, slot)
        };
        var quote = Witness(item, recent, seed, out var motif);
        if (quote is not { } line)
            return new(key + "|", article.En, article.Ru);

        return new(key + motif,
            $"{article.En}\n“{line.En}” — {English(item.Speaker)}",
            $"{article.Ru}\n«{line.Ru.TrimEnd('.')}» — {item.Speaker}");
    }

    private static string English(string name) => NativeNewsLanguage.Name(name, russian: false);

    private static Pair Politics(Bulletin b, int slot)
    {
        var system = English(b.SystemName);
        var a = English(b.Actor);
        var other = English(b.Other);
        var ru = $"в системе {b.SystemName}";
        var leader = b.ScoreA > b.ScoreB ? b.Actor : b.Other;
        Pair report = (b.Beat, slot) switch
        {
            (Beat.WarStarted, 0) => new(
                $"War has broken out in {system} between {a} and {other}.",
                $"В системе {b.SystemName} началась война между фракциями {b.Actor} и {b.Other}."),
            (Beat.WarStarted, 1) => new(
                $"{a} and {other} are now at war in {system}.",
                $"Фракции {b.Actor} и {b.Other} теперь воюют {ru}."),
            (Beat.WarStarted, 2) => new(
                $"Fighting has begun in {system}. The two sides are {a} and {other}.",
                $"В системе {b.SystemName} начались бои. Друг другу противостоят {b.Actor} и {b.Other}."),
            (Beat.WarStarted, 3) => new(
                $"A new conflict pits {a} against {other} in the {system} system.",
                $"Новый вооружённый конфликт {ru}. В бой вступили {b.Actor} и {b.Other}."),
            (Beat.WarStarted, 4) => new(
                $"The first reports of fighting in {system} name two factions — {a} and {other}.",
                $"В первых сообщениях о боях {ru} названы две фракции — {b.Actor} и {b.Other}."),
            (Beat.WarStarted, 5) => new(
                $"A new front has opened in {system} between {a} and {other}.",
                $"В системе {b.SystemName} открылся новый фронт. По разные стороны оказались {b.Actor} и {b.Other}."),
            (Beat.WarStarted, 6) => new(
                $"Hostilities between {other} and {a} have begun in {system}.",
                $"Боевые действия между фракциями {b.Other} и {b.Actor} начались {ru}."),
            (Beat.WarStarted, _) => new(
                $"War bulletin from {system}. {a} and {other} have taken up arms against each other.",
                $"Военная сводка из системы {b.SystemName}. Фракции {b.Actor} и {b.Other} начали войну друг с другом."),

            (Beat.WarUpdate, 0) => new(
                $"Fighting continues in {system}.",
                $"В системе {b.SystemName} продолжаются бои."),
            (Beat.WarUpdate, 1) when b.ScoreA == b.ScoreB => new(
                $"Neither faction leads in the latest count from {system}.",
                $"В последней военной сводке из системы {b.SystemName} ни у одной из сторон нет перевеса."),
            (Beat.WarUpdate, 1) => new(
                $"{English(leader)} holds the lead in {system}. The fighting continues.",
                $"В системе {b.SystemName} лидирует фракция {leader}. Бои продолжаются."),
            (Beat.WarUpdate, 2) when b.ScoreA == b.ScoreB => new(
                $"The two sides are level in {system}. Fighting continues.",
                $"В системе {b.SystemName} счёт равный. Бои продолжаются."),
            (Beat.WarUpdate, 2) => new(
                $"The latest war bulletin from {system} puts {English(leader)} ahead.",
                $"По последней сводке {ru} впереди фракция {leader}."),
            (Beat.WarUpdate, 3) => new(
                $"The war in {system} remains undecided.",
                $"Исход войны {ru} пока не решён."),
            (Beat.WarUpdate, 4) when b.ScoreA == b.ScoreB => new(
                $"The latest reports from the {system} front put both sides level.",
                $"По последним данным с фронта {ru}, у обеих сторон равный счёт."),
            (Beat.WarUpdate, 4) => new(
                $"The tally in {system} favours {English(leader)}. The war continues.",
                $"Пока перевес на стороне фракции {leader}. Война {ru} продолжается."),
            (Beat.WarUpdate, 5) => new(
                $"The two factions in {system} are still at war.",
                $"Противостояние двух фракций {ru} продолжается."),
            (Beat.WarUpdate, 6) when b.ScoreA == b.ScoreB => new(
                $"The war in {system} continues with the two sides tied.",
                $"Война {ru} продолжается. Пока ничья."),
            (Beat.WarUpdate, 6) => new(
                $"Fighting continues in {system} with {English(leader)} in the lead.",
                $"Из системы {b.SystemName} сообщают о продолжающихся боях. Впереди фракция {leader}."),
            (Beat.WarUpdate, _) => new(
                $"A new count is in from the fighting in {system}.",
                $"Из системы {b.SystemName} поступили свежие данные о ходе войны."),

            (Beat.Ceasefire, 0) => new(
                $"The war between {a} and {other} in {system} is over.",
                $"Война между фракциями {b.Actor} и {b.Other} {ru} закончилась."),
            (Beat.Ceasefire, 1) => new(
                $"{a} and {other} have stopped fighting in {system}.",
                $"Фракции {b.Actor} и {b.Other} прекратили боевые действия {ru}."),
            (Beat.Ceasefire, 2) => new(
                $"Fighting has ended in {system} between {a} and {other}.",
                $"В системе {b.SystemName} завершились бои между фракциями {b.Actor} и {b.Other}."),
            (Beat.Ceasefire, 3) => new(
                $"{system} reports an end to the conflict between {a} and {other}.",
                $"Из системы {b.SystemName} сообщили об окончании конфликта между фракциями {b.Actor} и {b.Other}."),
            (Beat.Ceasefire, 4) => new(
                $"The front between {other} and {a} has fallen quiet in {system}. Their war is over.",
                $"На фронте между фракциями {b.Other} и {b.Actor} {ru} затихли бои. Война окончена."),
            (Beat.Ceasefire, 5) => new(
                $"A final dispatch from {system} confirms the end of the war between {a} and {other}.",
                $"В итоговой сводке из системы {b.SystemName} подтвердили окончание войны между фракциями {b.Actor} и {b.Other}."),
            (Beat.Ceasefire, 6) => new(
                $"{other} and {a} are no longer at war in {system}.",
                $"Фракции {b.Other} и {b.Actor} больше не воюют {ru}."),
            (Beat.Ceasefire, _) => new(
                $"The conflict in {system} has ended " + (b.ScoreA == b.ScoreB
                    ? "with both sides level in the final count."
                    : $"with {English(leader)} ahead in the final count."),
                $"Бои {ru} закончились. " + (b.ScoreA == b.ScoreB
                    ? "Итоговый счёт равный."
                    : $"По итогам боёв впереди фракция {leader}.")),

            (Beat.ControlChanged, 0) => new(
                $"{a} has taken control of {system} from {other}.",
                $"Контроль над системой {b.SystemName} перешёл от фракции {b.Other} к фракции {b.Actor}."),
            (Beat.ControlChanged, 1) => new(
                $"{other} has lost control of {system}. {a} now governs the system.",
                $"Фракция {b.Other} утратила контроль над системой {b.SystemName}. Теперь ею управляет {b.Actor}."),
            (Beat.ControlChanged, 2) => new(
                $"{system} has changed hands. {a} replaces {other} as the controlling faction.",
                $"В системе {b.SystemName} сменилась власть. Место фракции {b.Other} заняла фракция {b.Actor}."),
            _ => new(
                $"The new authority in {system} is {a}. The system was under the control of {other}.",
                $"Системой {b.SystemName} теперь управляет фракция {b.Actor}. Прежде система была под контролем {b.Other}.")
        };
        if (b.Beat == Beat.Ceasefire)
            return new($"{report.En} Final tally of days won — {a} {b.ScoreA}, {other} {b.ScoreB}.",
                $"{report.Ru} Итог по выигранным дням — {b.Actor} {b.ScoreA}, {b.Other} {b.ScoreB}.");
        if (b.Beat != Beat.WarUpdate) return report;

        return new($"{report.En} Days won — {a} {b.ScoreA}, {other} {b.ScoreB}.",
            $"{report.Ru} Выигранные дни — {b.Actor} {b.ScoreA}, {b.Other} {b.ScoreB}.");
    }

    private static Pair Front(Bulletin b, int slot) => slot switch
    {
        0 => new($"Thargoid front in {English(b.SystemName)} — {b.Actor}.",
            $"Таргоидский фронт в системе {b.SystemName} — {b.Other}."),
        1 => new($"{English(b.SystemName)} · Thargoid war. Current phase — {b.Actor}.",
            $"Система {b.SystemName} · Война с таргоидами. Текущая фаза — {b.Other}."),
        2 => new($"The latest Thargoid war report lists {English(b.SystemName)} under “{b.Actor}”.",
            $"В сводке о войне с таргоидами у системы {b.SystemName} теперь отметка «{b.Other}»."),
        _ => new($"{b.Actor} — new status for {English(b.SystemName)} on the Thargoid front.",
            $"Новый статус системы {b.SystemName} на таргоидском фронте — {b.Other}.")
    };

    private static Pair Freight(Bulletin b, int slot)
    {
        var place = $"{English(b.Venue)} in {English(b.SystemName)}";
        var ru = $"на станции {b.Venue} в системе {b.SystemName}";
        var outwards = b.Export || b.Beat == Beat.Surplus;

        // Commodity names are catalogue labels, often opaque or in the nominative.
        // Keep them out of Russian clauses that would require inflection.
        var remaining = b.Target - b.Done;
        if(b.Beat==Beat.Balanced)
        {
            var credited=outwards?"collected":"delivered";
            var action=outwards?"вывезли":"доставили";
            return slot switch
            {
                0=>new($"The stock count at {place} cleared the alert for {b.Goods}. Crews {credited} {b.Done} t on this order.",
                    $"После пересчёта запасов {ru} закрыли заявку на груз «{b.GoodsRu}». По ней {action} {b.Done} т."),
                1=>new($"{place} has cancelled the outstanding freight request for {b.Goods}. The inventory no longer warrants it. Crews {credited} {b.Done} t.",
                    $"Запасы {ru} больше не требуют срочных перевозок. Заявку «{b.GoodsRu}» сняли, по ней {action} {b.Done} т."),
                2=>new($"Freight desk, {place}. Take {b.Goods} off the emergency list. The tally stands at {b.Done} t {credited}.",
                    $"Грузовая служба станции {b.Venue} в системе {b.SystemName} убрала из срочных заявок позицию «{b.GoodsRu}». По ней {action} {b.Done} т."),
                _=>new($"The warehouse at {place} has called off the appeal for {b.Goods} after a fresh stock check. Total {credited} — {b.Done} t.",
                    $"Склад {ru} сверил остатки и отозвал заявку «{b.GoodsRu}». Всего {action} {b.Done} т.")
            };
        }
        if (b.Beat == Beat.Shortage && b.Done == 0)
            return slot switch
            {
                0 => new($"{place} is short of {b.Goods}. The station needs {b.Target} t.",
                    $"На станции {b.Venue} в системе {b.SystemName} дефицит. В заявке — {b.GoodsRu}, {b.Target} т."),
                1 => new($"A shortage of {b.Goods} has prompted a {b.Target} t order at {place}.",
                    $"Станции {b.Venue} в системе {b.SystemName} не хватает груза. Заказали {b.Target} т по позиции «{b.GoodsRu}»."),
                2 => new($"Supply shortfall at {place} — {b.Target} t of {b.Goods}.",
                    $"В системе {b.SystemName} на станции {b.Venue} не хватает {b.Target} т по заявке «{b.GoodsRu}»."),
                _ => new($"The freight desk at {place} reports a shortage. Inbound requirement — {b.Target} t of {b.Goods}.",
                    $"Дефицит {ru}. В грузовой службе ждут поставку по заявке «{b.GoodsRu}» объёмом {b.Target} т.")
            };
        if (b.Beat == Beat.Surplus && b.Done == 0)
            return slot switch
            {
                0 => new($"{place} has {b.Target} t of surplus {b.Goods} to ship out.",
                    $"На станции {b.Venue} в системе {b.SystemName} скопились излишки. На вывоз — {b.GoodsRu}, {b.Target} т."),
                1 => new($"Outbound freight is piling up at {place}. The surplus amounts to {b.Target} t of {b.Goods}.",
                    $"В системе {b.SystemName} на станции {b.Venue} скопился груз на вывоз. В заявке — {b.GoodsRu}, {b.Target} т."),
                2 => new($"Stocks of {b.Goods} at {place} exceed local needs by {b.Target} t.",
                    $"Запасы {ru} выше потребности на {b.Target} т. На вывоз заявлен товар «{b.GoodsRu}»."),
                _ => new($"The freight desk at {place} has listed {b.Target} t of surplus {b.Goods} for collection.",
                    $"Станции {b.Venue} в системе {b.SystemName} нужно вывезти излишки товара «{b.GoodsRu}». Объём партии — {b.Target} т.")
            };

        Pair lead = (b.Beat, slot) switch
        {
            (Beat.Shortage, _) => new($"Supplies are still short at {place}.",
                $"На станции {b.Venue} в системе {b.SystemName} сохраняется дефицит."),
            (Beat.Surplus, _) => new($"Part of the surplus is still awaiting collection at {place}.",
                $"Со станции {b.Venue} в системе {b.SystemName} ещё предстоит вывезти часть излишков."),

            (Beat.Partial, 0) when outwards => new($"At least a quarter of the surplus at {place} has been collected.",
                $"Со станции {b.Venue} в системе {b.SystemName} вывезли уже не меньше четверти излишков."),
            (Beat.Partial, 1) when outwards => new($"The outbound order at {place} is partly filled.",
                $"Заявку на вывоз {ru} выполнили частично."),
            (Beat.Partial, 2) when outwards => new($"Some of the surplus at {place} is still awaiting pickup.",
                $"На станции {b.Venue} в системе {b.SystemName} забрали часть излишков. Остаток ждёт вывоза."),
            (Beat.Partial, _) when outwards => new($"The freight desk at {place} reports progress on clearing the surplus.",
                $"В системе {b.SystemName} со станции {b.Venue} вывезли часть лишнего груза."),
            (Beat.Partial, 0) => new($"At least a quarter of the freight ordered by {place} has arrived.",
                $"На станцию {b.Venue} в системе {b.SystemName} доставили уже не меньше четверти заказа."),
            (Beat.Partial, 1) => new($"Deliveries to {place} have narrowed the shortfall.",
                $"Дефицит {ru} сократился благодаря поставкам."),
            (Beat.Partial, 2) => new($"The freight desk at {place} confirms receipt of part of the order.",
                $"На станции {b.Venue} в системе {b.SystemName} подтвердили получение части заказа."),
            (Beat.Partial, _) => new($"Part of the shipment has reached {place}. The order is still short.",
                $"В системе {b.SystemName} на станцию {b.Venue} поступил груз. Пока заказ выполнен лишь частично."),

            (Beat.Rationing, 0) => new($"Only part of the order reached {place} in time. The deadline has been extended.",
                $"К концу срока {ru} приняли лишь часть заказа. Срок поставки продлили."),
            (Beat.Rationing, 1) => new($"{place} has given hauliers more time to cover the shortfall.",
                $"На станции {b.Venue} в системе {b.SystemName} дали больше времени на доставку недостающего груза."),
            (Beat.Rationing, 2) => new($"The order at {place} has a new deadline. Earlier deliveries still count.",
                $"Для заказа {ru} назначили новый срок. Всё, что доставили раньше, уже зачтено."),
            (Beat.Rationing, _) => new($"The first delivery window closed at {place}. The order stays open for the balance.",
                $"Первый срок поставки {ru} истёк. Заявку на остаток груза продлили."),

            (Beat.Restart, 0) => new($"One production line at {place} has clearance to restart.",
                $"На станции {b.Venue} в системе {b.SystemName} разрешили пуск одной производственной линии."),
            (Beat.Restart, 1) => new($"The plant at {place} has the go-ahead to bring one line back on stream.",
                $"Завод {ru} получил разрешение вновь запустить одну линию."),
            (Beat.Restart, 2) => new($"Deliveries to {place} have cleared the threshold for a restart. Approval covers one line.",
                $"На завод {ru} поступило достаточно груза для пуска. Разрешение выдали на одну линию."),
            (Beat.Restart, _) => new($"The restart permit at {place} covers a single production line.",
                $"Пуск одобрен. Разрешение для завода {ru} выдано на одну линию."),

            (Beat.Supplied, 0) when outwards => new($"The entire consignment at {place} has been collected.",
                $"Со станции {b.Venue} в системе {b.SystemName} вывезли всю партию."),
            (Beat.Supplied, 1) when outwards => new($"The last of the surplus at {place} has been collected.",
                $"В системе {b.SystemName} со станции {b.Venue} забрали последнюю часть груза на вывоз."),
            (Beat.Supplied, 2) when outwards => new($"The outbound order at {place} is complete.",
                $"Заявка на вывоз {ru} выполнена полностью."),
            (Beat.Supplied, _) when outwards => new($"The freight desk at {place} confirms pickup in full.",
                $"На станции {b.Venue} в системе {b.SystemName} подтвердили вывоз всей партии."),

            (Beat.Supplied, 0) => new($"The last of the order has reached {place}.",
                $"На станцию {b.Venue} в системе {b.SystemName} доставили остаток заказа."),
            (Beat.Supplied, 1) => new($"{place} has taken delivery in full.",
                $"На станции {b.Venue} в системе {b.SystemName} приняли всю партию."),
            (Beat.Supplied, 2) => new($"Deliveries to {place} have covered the shortfall.",
                $"Поставки на станцию {b.Venue} в системе {b.SystemName} покрыли недостачу."),
            (Beat.Supplied, _) => new($"The freight desk at {place} has accounted for every tonne on the order.",
                $"Заказ {ru} выполнен до последней тонны."),

            (Beat.Collapse, 0) => new($"One production line has stopped at {place}.",
                $"На станции {b.Venue} в системе {b.SystemName} остановилась одна производственная линия."),
            (Beat.Collapse, 1) => new($"The latest figures from {place} show zero output on one line.",
                $"По последним данным, выпуск на одной из линий {ru} упал до нуля."),
            (Beat.Collapse, 2) => new($"{place} reports a stoppage on one production line.",
                $"Со станции {b.Venue} в системе {b.SystemName} сообщили об остановке одной производственной линии."),
            (Beat.Collapse, _) => new($"A production line at {place} has fallen idle.",
                $"В системе {b.SystemName} на станции {b.Venue} встала одна из производственных линий."),

            (Beat.Recovered, 0) => new($"Production has resumed on the idle line at {place}.",
                $"На станции {b.Venue} в системе {b.SystemName} после простоя заработала производственная линия."),
            (Beat.Recovered, 1) => new($"The latest figures from {place} confirm fresh output on the affected line.",
                $"Последние замеры подтвердили возобновление выпуска на остановленной ранее линии {ru}."),
            (Beat.Recovered, 2) => new($"The line that went idle at {place} is turning out goods again.",
                $"На станции {b.Venue} в системе {b.SystemName} с простаивавшей линии снова сходит продукция."),
            (Beat.Recovered, _) => new($"The stoppage on one production line at {place} is over.",
                $"Простой одной из производственных линий {ru} закончился."),

            (Beat.Unresolved, 0) => new($"The freight order at {place} expired with {remaining} t outstanding.",
                $"Срок заявки {ru} истёк. До выполнения заказа не хватило {remaining} т."),
            (Beat.Unresolved, 1) => new($"{place} closed its books short of the freight target.",
                $"На станции {b.Venue} в системе {b.SystemName} закрыли заявку. План перевозок не выполнен."),
            (Beat.Unresolved, 2) => new($"The deadline at {place} has passed. The freight target was missed.",
                $"К назначенному сроку {ru} выполнить заявку не удалось."),
            (Beat.Unresolved, _) => new($"A shortfall of {remaining} t remained when the order closed at {place}.",
                $"К моменту закрытия заявки {ru} оставалось перевезти {remaining} т."),

            (Beat.GoalReached, 0) => new($"The community goal at {place} has reached its freight target.",
                $"Цель сообщества по перевозке грузов {ru} достигнута."),
            (Beat.GoalReached, 1) => new($"Contributions at {place} have met the community goal.",
                $"На станции {b.Venue} в системе {b.SystemName} набрали нужный для цели сообщества объём груза."),
            (Beat.GoalReached, 2) => new($"The tally at {place} confirms the community freight target has been met.",
                $"Итоги перевозок {ru} подтверждают достижение цели сообщества."),
            (Beat.GoalReached, _) => new($"Hauliers at {place} have met the community freight target.",
                $"В системе {b.SystemName} перевозчики выполнили цель сообщества на станции {b.Venue}."),

            _ => throw new ArgumentOutOfRangeException(nameof(b), b.Beat, "Missing freight report")
        };

        if (b.Target <= 0) return lead;
        // A qualifying shipment may push the total past the goal. The target is not a cap.
        if (b.Beat == Beat.GoalReached)
            return new($"{lead.En} {b.Goods} — {b.Done} t credited against a target of {b.Target} t.",
                $"{lead.Ru} {b.GoodsRu} — зачтено {b.Done} т при цели {b.Target} т.");
        var label = outwards ? "collected" : "received";
        var labelRu = outwards ? "вывезено" : "принято";
        var en = $"{lead.En} {b.Goods} — {b.Done} t {label} out of {b.Target} t.";
        var russian = $"{lead.Ru} {b.GoodsRu} — {labelRu} {b.Done} т из {b.Target} т.";
        if (remaining <= 0 || b.Beat == Beat.Recovered || (b.Beat == Beat.Unresolved && slot is 0 or 3)) return new(en, russian);
        return b.Beat == Beat.Unresolved
            ? new($"{en} The order closed {remaining} t short.", $"{russian} До полной партии не хватило {remaining} т.")
            : new($"{en} Still outstanding — {remaining} t.", $"{russian} До полной партии — ещё {remaining} т.");
    }

    // Public witness, never private relationship history. A callback requires the exact
    // earlier published motif, thread and speaker. A missed publication earns no callback.
    private static Pair? Witness(Bulletin b, IReadOnlyList<string> recent, string seed, out string motif)
    {
        motif = "";
        if (string.IsNullOrWhiteSpace(b.Speaker) || b.Character is not ("dry" or "blunt" or "warm" or "formal"))
            return null;

        var identity = FormattableString.Invariant($"{b.Speaker.Length}.{b.Speaker}{b.RootId}");
        var voice = $"|{b.Character}.";
        var callback = b.Beat == Beat.Supplied && !b.Export && b.Character == "dry" &&
            recent.TakeLast(16).Any(k => k.EndsWith(voice + "Shortage|" + identity, StringComparison.Ordinal));
        var correspondent = b.Beat is Beat.WarStarted or Beat.WarUpdate or Beat.Ceasefire;
        var dispatch = correspondent ? NativeNewsStories.Pick(seed + "/correspondent", 4) : -1;
        var act = callback ? "box" : b.Beat.ToString();
        var block = voice + act + (correspondent ? "." + dispatch : "") + "|";
        motif = block + identity;
        if (recent.TakeLast(8).Any(k => k.Contains(block, StringComparison.Ordinal)) ||
            recent.TakeLast(16).Any(k => k.EndsWith(block + identity, StringComparison.Ordinal))) return null;

        if (callback)
            return new("That last box on my form? I can tick it now.",
                "Помните последнюю клетку в моей ведомости? Теперь и там галочка.");
        if (correspondent) return WarDesk(b, dispatch);

        // Keep gender agreement inside whole clauses. The cast determines tone independently.
        return (b.Beat, b.Character) switch
        {
            (Beat.Shortage, "dry") => new("I leave the last box on my form blank until the last tonne is in.",
                "В моей ведомости последняя клетка пустует до последней тонны."),
            (Beat.Shortage, "blunt") => new("I count freight when it comes off the ship. A flight plan weighs nothing.",
                "Считаю груз после выгрузки. У полётного плана вес нулевой."),
            (Beat.Shortage, "warm") => new("Even a small load makes that number a little easier to look at.",
                "Даже после маленькой партии на эту цифру смотреть полегче."),
            (Beat.Shortage, "formal") => new("I can confirm the quantity we need. Arrival estimates are separate.",
                "Объём заявки подтверждаю. Сроки прибытия грузов учитываем отдельно."),

            (Beat.Surplus, "dry") => new("Space is plentiful. Floor space is another matter.",
                "Космоса у нас сколько угодно. А вот места на складе…"),
            (Beat.Surplus, "blunt") => new("The useful number here is how much a ship can take away.",
                "Меня сейчас интересует одно. Сколько корабль может отсюда увезти?"),
            (Beat.Surplus, "warm") => new("I'd love to see a little daylight between the stacks again.",
                "Вот бы снова увидеть просвет между штабелями."),
            (Beat.Surplus, "formal") => new("We measure progress here by the tonnage collected.",
                "В этой заявке мы учитываем вес вывезенной партии."),

            (Beat.Partial, "dry") => new("I read the balance first. It's getting smaller.",
                "Первым делом смотрю на остаток. Цифра поменьше стала."),
            (Beat.Partial, "blunt") => new("That's the running total. Count it once.",
                "Это за всё время. Дважды не считайте."),
            (Beat.Partial, "warm") => new("It feels good to see that first chunk come off the total.",
                "Приятно видеть, как уменьшается остаток."),
            (Beat.Partial, "formal") => new("That total includes all freight credited since the order opened.",
                "В итог вошёл весь груз, зачтённый с момента открытия заявки."),

            (Beat.Rationing, "dry") => new("I can change the date on the form. The arithmetic stays the same.",
                "Дату в ведомости я поправлю. Арифметика останется прежней."),
            (Beat.Rationing, "blunt") => new("Extra time buys us a chance. It doesn't fill a hold.",
                "Дали время. Теперь бы чем трюмы набить."),
            (Beat.Rationing, "warm") => new("I'm glad we could count what came in before the deadline.",
                b.Female ? "Я рада, что успевший к сроку груз пошёл в зачёт." : "Я рад, что успевший к сроку груз пошёл в зачёт."),
            (Beat.Rationing, "formal") => new("The original deliveries still count against this order.",
                "Всё принятое в первый срок остаётся в зачёте по этой заявке."),

            (Beat.Restart, "dry") => new("I can put a tick next to ‘authorised’. The output column can wait.",
                "В графе „пуск разрешён“ ставлю галочку. С графой „выпуск“ повременю."),
            (Beat.Restart, "blunt") => new("One line. That's all the permit covers.",
                "Одна линия. На большее разрешения нет."),
            (Beat.Restart, "warm") => new("I've been wanting to take that piece of news down to the floor.",
                b.Female ? "Давно хотела принести в цех такую новость." : "Давно хотел принести в цех такую новость."),
            (Beat.Restart, "formal") => new("The permit covers the start procedure. Output requires a separate reading.",
                "Разрешение касается процедуры пуска. Выпуск продукции подтверждается отдельно."),

            (Beat.Supplied, "dry") => new("My favourite entry in the balance column. Zero.",
                "Моя любимая цифра в графе остатка. Ноль."),
            (Beat.Supplied, "blunt") => new("Every tonne accounted for. That's the lot.",
                "Всё до тонны. На этом закончили."),
            (Beat.Supplied, "warm") => new("I can finally give the next shift some good news.",
                "Наконец-то есть чем порадовать следующую смену."),
            (Beat.Supplied, "formal") => new("We have accounted for the full tonnage under this order.",
                "Подтверждаю выполнение заявки в полном объёме."),

            (Beat.Collapse, "dry") => new("That's a zero in the output column. A blank would mean we didn't know.",
                b.Female ? "В графе выпуска ноль. Без данных я бы оставила её пустой." : "В графе выпуска ноль. Без данных я бы оставил её пустой."),
            (Beat.Collapse, "blunt") => new("Nothing coming off the line. That's where we stand.",
                "С линии ничего не сходит. Вот такие дела."),
            (Beat.Recovered, "dry") => new("I get to write something other than a zero in the output column.",
                "Наконец в графе выпуска можно написать что-то кроме нуля."),
            (Beat.Recovered, "warm") => new("That first reading above zero is the one I like best.",
                "Больше всего люблю эту первую цифру после нуля."),

            (Beat.Unresolved, "dry") when b.Done == 0 => new("I can close the file. There's very little to add up.",
                "Ведомость можно закрывать. Складывать здесь нечего."),
            (Beat.Unresolved, "blunt") => new("Time's up. That's the final count.",
                "Время вышло. Больше к этой цифре ничего не прибавится."),
            (Beat.Unresolved, "warm") when b.Done > 0 => new("I'm glad for every tonne we did get through.",
                b.Female ? "Я рада каждой тонне, которую удалось перевезти." : "Я рад каждой тонне, которую удалось перевезти."),
            (Beat.Unresolved, "formal") => new("The closing figures include only freight credited before the deadline.",
                "В итоговую сводку вошёл только груз, зачтённый до истечения срока."),

            _ => null
        };
    }

    // Correspondents have the public result, never a combat log, a casualty list or permission
    // to declare a route safe. Keep interpretation personal and explicitly short of those claims.
    private static Pair WarDesk(Bulletin b, int dispatch) => (b.Beat, b.Character, dispatch) switch
    {
        (Beat.WarStarted, "dry", 0) => new("Two names and a start date. The end date is the one I'd like to have.",
            "Два названия, одна дата. Мне бы ещё дату окончания."),
        (Beat.WarStarted, "dry", 1) => new("I keep a column for the cause. It can stay blank for now.",
            "У меня есть графа для причины. Пусть пока пустует."),
        (Beat.WarStarted, "dry", 2) => new("There's a field for duration on this form. I admire the optimism.",
            "В бланке есть графа для продолжительности войны. Завидую чужому оптимизму."),
        (Beat.WarStarted, "dry", _) => new("There's room for a whole war on a single line of the wire.",
            "Для целой войны в ленте хватает одной строки."),
        (Beat.WarStarted, "blunt", 0) => new("I can name the two sides. I won't guess who fired first.",
            "Назвать обе стороны могу. Гадать, кто выстрелил первым, не стану."),
        (Beat.WarStarted, "blunt", 1) => new("Hell of a word to put in a headline. I'd be happy never to type it again.",
            "Паршивое слово для заголовка. Век бы его больше не печатать."),
        (Beat.WarStarted, "blunt", 2) => new("I won't put a pin on the map until I know where to stick it.",
            "Пока не узнаю, где именно бой, метку на карте не поставлю."),
        (Beat.WarStarted, "blunt", _) => new("Spare me the speeches. I want to know where the shooting is.",
            "Речи оставьте при себе. Мне бы знать, где стреляют."),
        (Beat.WarStarted, "warm", 0) => new("I keep thinking about the people halfway through an ordinary shift.",
            "Всё думаю о тех, у кого сейчас середина самой обычной смены."),
        (Beat.WarStarted, "warm", 1) => new("I hope anyone far from home gets a chance to call.",
            "Надеюсь, у тех, кто сейчас далеко, будет возможность связаться с домом."),
        (Beat.WarStarted, "warm", 2) => new("I wish I could tell people what this means for the trip home.",
            "Хочется уже сказать людям, как теперь добираться домой."),
        (Beat.WarStarted, "warm", _) => new("Somebody is going to see the name of their home system in this headline.",
            "Кто-то сейчас прочтёт в заголовке название родной системы."),
        (Beat.WarStarted, "formal", 0) => new("I can confirm the outbreak of hostilities. I cannot assign responsibility.",
            "Начало боевых действий подтверждаю. Судить об ответственности сторон пока не берусь."),
        (Beat.WarStarted, "formal", 1) => new("The order in which we name the parties implies no judgement about who began the fighting.",
            "Порядок упоминания сторон ничего не говорит о том, кто начал боевые действия."),
        (Beat.WarStarted, "formal", 2) => new("I would need a separate notice before reporting any restrictions on civilian flights.",
            "Чтобы сообщить об ограничениях для гражданских рейсов, мне нужно отдельное уведомление."),
        (Beat.WarStarted, "formal", _) => new("I can identify the system. A precise location would require a second source.",
            "Систему я назвать могу. Для точных координат нужен второй источник."),

        (Beat.WarUpdate, "dry", 0) => new("I can count the days behind us. The ones ahead are a little trickier.",
            "Прошедшие дни считать легко. С оставшимися сложнее."),
        (Beat.WarUpdate, "dry", 1) => new("A day takes up remarkably little space once you put it in a table.",
            "Удивительно, как мало места занимает день, если вписать его в таблицу."),
        (Beat.WarUpdate, "dry", 2) => new("The table has two columns. Nobody seems to need a third one for the cost.",
            "Две графы. Третья, для цены всего этого, почему-то никому не понадобилась."),
        (Beat.WarUpdate, "dry", _) => new("I can give you the tally to the last digit. My forecast is considerably less precise.",
            "За каждую цифру в сводке ручаюсь. С прогнозом точность заметно хуже."),
        (Beat.WarUpdate, "blunt", 0) => new("I'm tired of counting days. I'd like to be counting down.",
            b.Female ? "Устала считать дни с начала войны. Вот бы считать до конца." : "Устал считать дни с начала войны. Вот бы считать до конца."),
        (Beat.WarUpdate, "blunt", 1) => new("Don't try to read a damn casualty list into those figures.",
            "Не надо, чёрт возьми, высчитывать по этим цифрам потери."),
        (Beat.WarUpdate, "blunt", 2) => new("Give me the position of one live gun over a page of figures.",
            "Мне бы вместо страницы цифр координаты хоть одной действующей огневой точки."),
        (Beat.WarUpdate, "blunt", _) => new("A tally like this won't tell you which approach is safe. I wouldn't bet a ship on it.",
            b.Female ? "По этой сводке безопасный заход не выберешь. Я бы кораблём не рисковала." : "По этой сводке безопасный заход не выберешь. Я бы кораблём не рисковал."),
        (Beat.WarUpdate, "warm", 0) => new("If you're waiting to hear from someone, I know how little these figures tell you.",
            "Если вы ждёте от кого-то вестей, я понимаю, как мало вам говорят эти цифры."),
        (Beat.WarUpdate, "warm", 1) => new("I wish I could put a date on the last of these bulletins.",
            "Как бы мне хотелось знать дату последней такой сводки."),
        (Beat.WarUpdate, "warm", 2) => new("I hope the next message you get is from someone you know.",
            "Надеюсь, следующее сообщение вам пришлёт кто-то из близких."),
        (Beat.WarUpdate, "warm", _) => new("A day is a long time to wait for a call from home.",
            "Когда ждёшь звонка из дома, сутки тянутся долго."),
        (Beat.WarUpdate, "formal", 0) => new("I keep separate figures for each conflict, even when the same factions meet again.",
            "Каждый конфликт я учитываю отдельно, даже если стороны уже воевали друг с другом."),
        (Beat.WarUpdate, "formal", 1) => new("A day without a clear winner adds nothing to either total.",
            "День без явного победителя не идёт в зачёт ни одной из сторон."),
        (Beat.WarUpdate, "formal", 2) => new("Adding the two figures gives you the number of decisive days. The war may have lasted longer.",
            "Сложив эти числа, вы получите только дни с ясным исходом. Сама война может идти дольше."),
        (Beat.WarUpdate, "formal", _) => new("Control of the system is a separate matter. I would wait for confirmation.",
            "Контроль над системой — отдельный вопрос. Здесь стоит дождаться подтверждения."),

        (Beat.Ceasefire, "dry", 0) => new("For once the date I want is the one I can print.",
            "Наконец-то можно напечатать ту самую дату, которую хотелось узнать."),
        (Beat.Ceasefire, "dry", 1) => new("I like a total that will still be right tomorrow.",
            "Люблю итоги, которые и завтра будут верны."),
        (Beat.Ceasefire, "dry", 2) => new("I do enjoy deleting the word ‘provisional’.",
            "С каким удовольствием я вычёркиваю слово „предварительный“."),
        (Beat.Ceasefire, "dry", _) => new("I can stop leaving space at the bottom of this page.",
            "Можно больше не оставлять внизу страницы место для продолжения."),
        (Beat.Ceasefire, "blunt", 0) => new("That's the end of this fight. I won't speak for the rest of the system.",
            "Здесь бои закончились. За всю систему не ручаюсь."),
        (Beat.Ceasefire, "blunt", 1) => new("It's over. God, I hope I never have to put those two names together again.",
            "Кончилась. Господи, хоть бы больше не пришлось писать эти два названия рядом."),
        (Beat.Ceasefire, "blunt", 2) => new("I can print ‘over’. Don't ask me to print ‘for good’.",
            "Написать „закончилась“ могу. Написать „навсегда“ не просите."),
        (Beat.Ceasefire, "blunt", _) => new("I'm keeping the word ‘safe’ out of the headline. That's a different report.",
            "Слово „безопасно“ в заголовок не поставлю. Это уже другая сводка."),
        (Beat.Ceasefire, "warm", 0) => new("I'm glad I got to write that last line.",
            b.Female ? "Я рада, что довелось написать эту последнюю строчку." : "Я рад, что довелось написать эту последнюю строчку."),
        (Beat.Ceasefire, "warm", 1) => new("I hope this reaches the people waiting for news before they turn in.",
            "Надеюсь, те, кто ждал этой новости, успеют прочесть её перед сном."),
        (Beat.Ceasefire, "warm", 2) => new("I'd like everyone who has to pass this on to start with the good part. It's over.",
            "Если будете передавать дальше, начните с хорошего. Война закончилась."),
        (Beat.Ceasefire, "warm", _) => new("I hope we get to write about ordinary things here for a while.",
            "Надеюсь, теперь хоть какое-то время мы будем писать о здешних мирных делах."),
        (Beat.Ceasefire, "formal", 0) => new("I would check route clearances separately before filing a flight plan.",
            "Перед подачей полётного плана рекомендую отдельно проверить допуск на маршрут."),
        (Beat.Ceasefire, "formal", 1) => new("We record changes of government separately from the military result.",
            "Смену власти мы фиксируем отдельно от исхода боевых действий."),
        (Beat.Ceasefire, "formal", 2) => new("I can confirm the end of hostilities. I cannot speak to the terms.",
            "Окончание боевых действий подтверждаю. Об условиях судить не берусь."),
        (Beat.Ceasefire, "formal", _) => new("The final tally excludes days on which neither side prevailed.",
            "В итоговый счёт не вошли дни, когда ни одна сторона не одержала верх."),
        _ => throw new ArgumentOutOfRangeException(nameof(b), b.Beat, "Missing correspondent line")
    };
}
