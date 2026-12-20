using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Director news (docs/EVENT-DIRECTOR-SPEC.md 4.6). Every event publishes <see cref="WorldEvent"/> records and the existing news layer writes the stories. Local News records are derived at
/// request time for the reader's system (the target system and neighbours within <see cref="DirectorOptions.NewsRegionLy"/>), so the 512-entry log is not flooded; only a major or crisis
/// event near an active commander is persisted, as a GalNet story, within the daily quota and the log cap. Nothing is served before onset except a rumour inside its lead window.
/// </summary>
internal sealed class NativeDirectorNews(NativeDirector director)
{
    private const int ResolvedHours=48,RetentionDays=15,TwistStoryHours=24;
    private long scannedHour=long.MinValue;private DirectorCell scannedCell;
    internal const string StoryPrefix="story";
    private static readonly IReadOnlyDictionary<string,(string En,string Ru)> What=new Dictionary<string,(string,string)>(StringComparer.Ordinal)
    {
        ["convoy.raided"]=("a convoy lost to pirates","нападение пиратов на конвой"),["pirate.blockade"]=("a pirate blockade","пиратская блокада"),
        ["mine.collapse"]=("a mine collapse","обрушение шахты"),["refinery.fire"]=("an industrial accident","промышленная авария"),
        ["deposit.found"]=("a rich new deposit","открытие богатого месторождения"),["harvest.bumper"]=("a bumper harvest","рекордный урожай"),
        ["order.megacorp"]=("a megacorp bulk order","крупный заказ мегакорпорации"),["order.military"]=("a military procurement order","военный заказ"),
        ["medical.emergency"]=("a medical emergency","чрезвычайная медицинская ситуация"),["famine.relief"]=("a food shortage","нехватка продовольствия"),
        ["evacuation.surge"]=("a mass evacuation","массовая эвакуация"),["crackdown.smuggling"]=("a smuggling crackdown","борьба с контрабандой"),
        ["labour.strike"]=("a labour strike","забастовка"),["tech.breakthrough"]=("a technology breakthrough","технологический прорыв"),
        ["festival"]=("a trade festival","торговый фестиваль"),["fuel.shortage"]=("a fuel shortage","нехватка топлива"),
    };
    /// <summary>The phrase naming an event kind in a story (empty for an unknown kind: the story is not written).</summary>
    internal static string WhatText(string kind,bool russian)=>What.TryGetValue(kind,out var text)?russian?text.Ru:text.En:"";

    private static string TierName(DirectorTier tier)=>tier.ToString().ToLowerInvariant();
    /// <summary>The world-event kind of an event's onset (4.6).</summary>
    private static string OnsetKind(DirectorKind kind)=>kind.Story.StartsWith("shortage",StringComparison.Ordinal)?WorldEventKinds.MarketShortage:kind.Story.StartsWith("glut",StringComparison.Ordinal)?WorldEventKinds.MarketGlut:WorldEventKinds.DirectorOnset;
    private static int Priority(DirectorTier tier)=>tier switch{DirectorTier.Minor or DirectorTier.Notable=>2,DirectorTier.Major=>3,_=>4};
    private static WorldEvent Record(string kind,DirectorEvent item,long time,string story,ulong reader,params (string Key,object? Value)[] extra)
    {
        var near=reader!=0&&reader!=item.System;
        // A GalNet record is its own occurrence: Local News never reads it, so an ended event's story cannot resurface from the log after its resolution.
        object[] key=reader==0?[item.Id,kind,"galnet"]:near?[item.Id,kind,"near",reader]:[item.Id,kind];
        return new(WorldEventLog.Id(kind,key),time,kind,item.System,[],[],"",
            WorldEventLog.Payload([("story",story),("kd",item.Kind.Id),("tier",TierName(item.Tier)),("thread",item.Id),("prio",Priority(item.Tier)),("near",near?reader:null),..extra]));
    }
    /// <summary>The Local News records of <paramref name="system"/> at <paramref name="now"/> (none before an event's onset, except its rumour in the lead window; a false rumour stops at the date it named).</summary>
    internal IReadOnlyList<WorldEvent> Local(ulong system,long now)
    {
        if(!director.Settings.News||director.Point(system) is not {} point)return [];
        var hour=Math.DivRem(now,3600).Quotient;
        var seen=new List<WorldEvent>();
        var ly=director.Options.NewsRegionLy;
        // Every candidate whose news window may contain now: a rumour starts at most RumourLeadHoursMax before onset, an event ended at most ResolvedHours ago.
        foreach(var (item,_) in director.Candidates(point,ly,hour-DirectorKindTable.MaxDurationHours-ResolvedHours-1,hour+director.Options.RumourLeadHoursMax+1))
        {
            // A promoted event's news comes from the stored row below: it may have ended early.
            if(director.Realised?.Holds(item.Id)==true)continue;
            if(item.RumourLeadHours>0&&now>=item.Onset-item.RumourLeadHours*3600L&&now<item.Onset)
                seen.Add(Record(WorldEventKinds.DirectorRumour,item,item.Onset-item.RumourLeadHours*3600L,"rumour",system,("false",item.IsFalse?1:null)));
            if(item.IsFalse)continue;
            if(now>=item.Onset&&now<item.End)seen.Add(Record(OnsetKind(item.Kind),item,item.Onset,item.Kind.Story,system));
            else if(now>=item.End&&now<item.End+ResolvedHours*3600L)seen.Add(Record(WorldEventKinds.DirectorResolved,item,item.End,"resolved.natural",system));
        }
        foreach(var item in director.DevEvents)
            if(director.Point(item.System) is {} at&&Math.Sqrt(Math.Pow(at.X-point.X,2)+Math.Pow(at.Y-point.Y,2)+Math.Pow(at.Z-point.Z,2))<=ly&&now>=item.Onset&&now<item.End)
                seen.Add(Record(OnsetKind(item.Kind),item,item.Onset,item.Kind.Story,system));
        foreach(var row in director.Realised?.Rows??[])
            if(Math.Sqrt(Math.Pow(row.Event.X-point.X,2)+Math.Pow(row.Event.Y-point.Y,2)+Math.Pow(row.Event.Z-point.Z,2))<=ly)StoredRecords(row,system,now,seen);
        return seen;
    }
    /// <summary>The records of one stored event, derived at request time like the background's (as built: nothing is persisted for it but its GalNet story, so the log is not flooded).</summary>
    private void StoredRecords(DirectorStored row,ulong reader,long now,List<WorldEvent> seen)
    {
        var item=row.Event;
        if(row.Chapter is {} chapter)
        {
            if(now<item.Onset||chapter.Finish=="next")return;
            if(item.Running(now))seen.Add(ChapterRecord(row,reader,false));
            else if(now<item.End+ResolvedHours*3600L)seen.Add(ChapterRecord(row,reader,true));
            return;
        }
        if(now>=item.Onset&&now<item.End)seen.Add(Record(OnsetKind(item.Kind),item,item.Onset,item.Kind.Story,reader));
        else if(now>=item.End&&now<item.End+ResolvedHours*3600L)seen.Add(Record(WorldEventKinds.DirectorResolved,item,item.End,row.How=='p'?"resolved.players":"resolved.natural",reader));
        if(row.Twist>0&&row.TwistAt<=now&&now<row.TwistAt+TwistStoryHours*3600L&&TwistStory((DirectorTwistKind)(row.Twist-1)) is {} story)
            seen.Add(Record(WorldEventKinds.DirectorTwist,item,row.TwistAt,story,reader,("outcome",story)));
    }
    private static string? TwistStory(DirectorTwistKind kind)=>kind switch
    {
        DirectorTwistKind.Escalate or DirectorTwistKind.Aftershock=>"twist.escalate",DirectorTwistKind.Reverse=>"twist.reverse",DirectorTwistKind.Spread=>"twist.spread",_=>null,
    };
    private WorldEvent ChapterRecord(DirectorStored row,ulong reader,bool closed)
    {
        var chapter=row.Chapter!;
        var item=row.Event;
        var path=chapter.Path.Split(',');
        var finish=closed?(row.How=='p'?"supplied":chapter.Finish.Length>0?chapter.Finish:"expired"):"";
        return Record(closed?WorldEventKinds.DirectorResolved:OnsetKind(item.Kind),item,closed?item.End:item.Onset,
            "story.chapter",reader,("thread",chapter.Root),("a",chapter.A),("b",chapter.B),("cause",chapter.Cause),
            ("previous",path.Length>=2?path[^2]:null),("finish",finish),("gn",reader==0?1:null),
            ("priorPct",chapter.PriorPercent),("progress",row.Progress(director.Options.ResolveShare)));
    }

    // Keep the single published GalNet slot. Resolve it from the current chapter, including same-hour
    // mission relief, without consuming a second slot or leaving an appeal on screen after its expiry.
    internal IReadOnlyList<WorldEvent> CurrentChapters(IReadOnlyList<WorldEvent> stored,long now)
    {
        if(!stored.Any(item=>OwnGalnet(item)&&item.Value("story")=="story.chapter"))return stored;
        var output=new List<WorldEvent>(stored.Count);
        var rows=director.Realised?.Rows??[];
        foreach(var item in stored)
        {
            if(!OwnGalnet(item)||item.Value("story")!="story.chapter"){output.Add(item);continue;}
            var row=rows.FirstOrDefault(r=>r.Chapter?.Root==item.Value("thread")&&r.Event.Onset==item.Time);
            if(row?.Chapter is not {} chapter||chapter.Finish=="next"||now>=row.Event.End+ResolvedHours*3600L)continue;
            output.Add(ChapterRecord(row,0,now>=row.Event.End));
        }
        return output;
    }

    private static bool OwnGalnet(WorldEvent item)=>item.Value("gn")=="1";
    /// <summary>
    /// Publishes the major and crisis events near the commander as GalNet stories (persisted world events): at most <see cref="DirectorOptions.GalnetPerDay"/> per UTC day of event time, at most
    /// <see cref="DirectorOptions.MaxLogEntries"/> director entries in the log, the oldest of its own pruned first; the rest stays a Local News story only. Runs once per hour and commander cell.
    /// </summary>
    internal void PublishGalnet(DatabaseState state,AccountState account,long now)=>PublishGalnet(state,account.NativeSave?.Profile.CurrentSystem??0,now);
    internal void PublishGalnet(DatabaseState state,ulong here,long now)
    {
        if(!director.Settings.News)return;
        try
        {
            if(here==0||director.Point(here) is not {} point)return;
            var hour=Math.DivRem(now,3600).Quotient;var cell=DirectorCell.At(point.X,point.Y,point.Z,director.Options.CellLy);
            if(scannedHour==hour&&scannedCell==cell)return;
            scannedHour=hour;scannedCell=cell;
            var sink=WorldEventLog.Sink(state);
            var own=new List<WorldEvent>();var list=state.WorldEvents??=[];
            var keep=new List<JsonElement>(list.Count);
            foreach(var entry in list)
            {
                var item=WorldEventLog.Decode(entry);
                if(item is not null&&OwnGalnet(item))
                {
                    if(item.Time<now-RetentionDays*86400L)continue; // older than every GalNet window: its slot is free again
                    own.Add(item);
                }
                keep.Add(entry);
            }
            if(keep.Count!=list.Count)state.WorldEvents=keep;
            foreach(var (item,_) in director.Running(point,director.Options.NewsRadiusLy,now).Where(entry=>entry.Event.Tier>=DirectorTier.Major).OrderByDescending(entry=>entry.Event.Severity).ThenBy(entry=>entry.Event.Id,StringComparer.Ordinal))
            {
                var record=director.Realised?.Rows.FirstOrDefault(row=>row.Event.Id==item.Id&&row.Chapter!=null) is {} chapter
                    ?ChapterRecord(chapter,0,false):Record(OnsetKind(item.Kind),item,item.Onset,item.Kind.Story,0,("gn",1));
                if(sink.Contains(record.Id))continue;
                var day=NativeNewsServices.Midnight(item.Onset);
                if(own.Count>=director.Options.MaxLogEntries||own.Count(known=>NativeNewsServices.Midnight(known.Time)==day)>=director.Options.GalnetPerDay)continue;
                sink.Publish(record);own.Add(record);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","director","news.publish.failed","Director GalNet stories could not be published.",exception:error);
        }
    }
    /// <summary>The story templates (title, text pairs: three phrasings per key, English then Russian; no '$', ':' or ';' and no commander names).</summary>
    internal static readonly IReadOnlyDictionary<string,(bool Galnet,string[] En,string[] Ru)> Templates=new Dictionary<string,(bool,string[],string[])>(StringComparer.Ordinal)
    {
        ["story.chapter"]=(true,
        [
            "{system} — {headline}","{dispatch}",
            "{headline} in {system}","{dispatch}",
            "{system} report — {headline}","{dispatch}"
        ],
        [
            "{system} — {headline}","{dispatch}",
            "{headline} в системе {system}","{dispatch}",
            "Сводка из системы {system} — {headline}","{dispatch}"
        ]),
        ["shortage.onset"]=(true,
        [
            "Supply Shock in {system}","Traders in {system} report sudden shortages. The cause is {what}. Stations are paying well above their usual rates for replacement cargo.",
            "Shortages Hit {system}","Markets in {system} are short of key goods after {what}. Haulers are being asked to bring in whatever they can.",
            "Empty Holds in {system}","Following {what}, warehouses in {system} are running low and local brokers have raised what they pay for imports.",
        ],
        [
            "Перебои с поставками в системе {system}","Торговцы системы {system} сообщают о внезапной нехватке товаров. Причина - {what}. Станции платят за новые партии заметно больше обычного.",
            "Дефицит в системе {system}","На рынках системы {system} не хватает важных товаров. Причина - {what}. Перевозчиков просят доставить всё, что они могут.",
            "Пустые склады в системе {system}","Склады системы {system} пустеют, и местные брокеры подняли закупочные цены. Причина - {what}.",
        ]),
        ["glut.onset"]=(true,
        [
            "Surplus in {system}","{system} is reporting a sudden surplus. The cause is {what}. Prices at local stations have fallen and haulers are in demand.",
            "Glut on the Markets of {system}","Warehouses in {system} are overflowing after {what}, and brokers are offering cargo below their usual rates.",
            "Plenty in {system}","Following {what}, stations in {system} have more goods than they can move. Traders are advised to fill their holds.",
        ],
        [
            "Избыток товаров в системе {system}","В системе {system} неожиданный избыток товаров. Причина - {what}. Цены на местных станциях упали, перевозчики нарасхват.",
            "Затоваривание в системе {system}","Склады системы {system} переполнены, брокеры предлагают грузы ниже обычной цены. Причина - {what}.",
            "Изобилие в системе {system}","Станции системы {system} не успевают вывозить товары. Причина - {what}. Торговцам советуют заполнять трюмы.",
        ]),
        ["blockade.onset"]=(true,
        [
            "Pirates Choke Traffic in {system}","Shipping through {system} has slowed sharply because of {what}. Local authorities are offering work to pilots willing to fight back.",
            "Trouble on the Lanes of {system}","Merchants in {system} are reporting losses to {what}. Supplies are thinning at local stations.",
            "{system} Under Siege","Traders are avoiding {system} after {what}, and stations there are short of weapons and medicines.",
        ],
        [
            "Пираты перекрыли пути в системе {system}","Движение через систему {system} резко замедлилось. Причина - {what}. Власти предлагают работу пилотам, готовым дать отпор.",
            "Неспокойно в системе {system}","Торговцы системы {system} несут потери. Причина - {what}. На местных станциях заканчиваются запасы.",
            "Система {system} в осаде","Торговцы обходят систему {system} стороной, на станциях не хватает оружия и медикаментов. Причина - {what}.",
        ]),
        ["emergency.onset"]=(true,
        [
            "Emergency in {system}","Authorities in {system} have declared an emergency. The cause is {what}. Stations are calling for food and medicine.",
            "Crisis Grips {system}","Relief workers in {system} are stretched thin by {what}. Local markets are paying a premium for essential supplies.",
            "Help Needed in {system}","Following {what}, the people of {system} are asking independent pilots for urgent deliveries.",
        ],
        [
            "Чрезвычайное положение в системе {system}","Власти системы {system} объявили чрезвычайное положение. Причина - {what}. Станции просят доставить продовольствие и медикаменты.",
            "Кризис в системе {system}","Спасатели системы {system} работают на пределе. Причина - {what}. Местные рынки платят надбавку за самое необходимое.",
            "Системе {system} нужна помощь","Жители системы {system} просят независимых пилотов о срочных поставках. Причина - {what}.",
        ]),
        ["strike.onset"]=(true,
        [
            "Workers Walk Out in {system}","Production in {system} has stalled because of {what}. Station markets are running short of local goods.",
            "Strike Halts {system}","Factories across {system} have fallen silent after {what}. Brokers warn of thin supplies in the coming days.",
            "Picket Lines in {system}","Following {what}, output in {system} has fallen and traders are looking elsewhere for cargo.",
        ],
        [
            "Рабочие бастуют в системе {system}","Производство в системе {system} остановилось. Причина - {what}. На рынках станций заканчиваются местные товары.",
            "Стачка парализовала систему {system}","Заводы системы {system} замолчали. Причина - {what}. Брокеры предупреждают о скудных поставках в ближайшие дни.",
            "Пикеты в системе {system}","Выпуск продукции в системе {system} упал, торговцы ищут грузы в других местах. Причина - {what}.",
        ]),
        ["order.onset"]=(true,
        [
            "Big Order in {system}","Buyers in {system} are paying over the odds because of {what}. Station markets want more than they can get.",
            "Demand Surge in {system}","Brokers in {system} report a rush of buying after {what}. Haulers with the right cargo can expect a good price.",
            "{system} Is Buying","Following {what}, stations in {system} have raised what they pay for several goods.",
        ],
        [
            "Крупный заказ в системе {system}","Покупатели системы {system} платят сверх обычного. Причина - {what}. Рынкам станций нужно больше, чем они могут получить.",
            "Всплеск спроса в системе {system}","Брокеры системы {system} сообщают о наплыве покупателей. Причина - {what}. Перевозчиков с нужным грузом ждёт хорошая цена.",
            "Система {system} закупает","Станции системы {system} подняли закупочные цены на ряд товаров. Причина - {what}.",
        ]),
        ["resolved.natural"]=(false,
        [
            "Calm Returns to {system}","Markets in {system} are settling down after {what}. Prices are returning to their usual levels.",
            "{system} Back to Normal","Brokers in {system} say the disruption from {what} has run its course.",
            "Business as Usual in {system}","The effects of {what} have faded, and trade in {system} has picked up its normal pace.",
        ],
        [
            "Система {system} успокаивается","Рынки системы {system} приходят в норму. Причиной перебоев было событие - {what}. Цены возвращаются к обычным.",
            "В системе {system} всё спокойно","Брокеры системы {system} говорят, что последствия прошли. Причиной было событие - {what}.",
            "Обычный день в системе {system}","Последствия события улеглись, торговля в системе {system} вошла в обычный ритм. Причиной было событие - {what}.",
        ]),
        ["resolved.players"]=(false,
        [
            "Pilots Save {system}","Independent pilots have ended the trouble in {system}. The disruption from {what} is over and markets are recovering.",
            "Supply Line Restored in {system}","Cargo brought in by commanders has eased the effects of {what}. Stations in {system} report normal trade again.",
            "{system} Thanks Its Haulers","Thanks to deliveries by independent pilots, {system} has put {what} behind it, ahead of every forecast.",
        ],
        [
            "Пилоты выручили систему {system}","Независимые пилоты положили конец трудностям в системе {system}. Последствия преодолены, рынки восстанавливаются. Причиной было событие - {what}.",
            "Поставки в систему {system} восстановлены","Грузы, доставленные пилотами, смягчили последствия. Станции системы {system} снова работают в обычном режиме. Причиной было событие - {what}.",
            "Система {system} благодарит перевозчиков","Благодаря поставкам независимых пилотов система {system} справилась раньше всех прогнозов. Причиной было событие - {what}.",
        ]),
        ["twist.escalate"]=(false,
        [
            "Situation Worsens in {system}","What began as {what} has grown worse in {system}. Local brokers expect further trouble.",
            "New Blow for {system}","Traders in {system} say the effects of {what} have flared up again.",
            "{system} Faces More Trouble","Conditions in {system} deteriorated today after {what}. Officials ask for patience.",
        ],
        [
            "Обстановка в системе {system} ухудшается","В системе {system} всё стало хуже. Брокеры ждут новых трудностей. Причиной было событие - {what}.",
            "Новый удар по системе {system}","Торговцы системы {system} говорят, что последствия вспыхнули снова. Причиной было событие - {what}.",
            "Новые трудности в системе {system}","Положение в системе {system} сегодня ухудшилось. Власти просят сохранять терпение. Причиной было событие - {what}.",
        ]),
        ["twist.reverse"]=(false,
        [
            "Sudden Turn in {system}","Markets in {system} have reversed course after {what}. What was scarce is now plentiful, and the other way round.",
            "{system} Sees a Reversal","Brokers in {system} were caught out today as the effects of {what} swung the other way.",
            "Surprise on the Markets of {system}","Nobody in {system} expected this turn after {what}. Prices are moving against yesterday's trend.",
        ],
        [
            "Неожиданный поворот в системе {system}","Рынки системы {system} резко развернулись. Причиной было событие - {what}. Чего не хватало, того теперь в избытке, и наоборот.",
            "Разворот в системе {system}","Брокеров системы {system} застал врасплох разворот цен. Причиной было событие - {what}.",
            "Сюрприз на рынках системы {system}","В системе {system} никто не ждал такого поворота. Цены идут против вчерашнего тренда. Причиной было событие - {what}.",
        ]),
        ["twist.spread"]=(false,
        [
            "Trouble Spreads from {system}","Traders report that {what} in {system} is now being felt in neighbouring systems.",
            "Ripples from {system}","The effects of {what} have reached beyond {system}, brokers say.",
            "{system} Is Not Alone","Neighbours of {system} are beginning to feel the effects of {what}.",
        ],
        [
            "Беда расходится из системы {system}","Торговцы сообщают, что последствия ощущаются уже в соседних с {system} системах. Причиной было событие - {what}.",
            "Круги от системы {system}","По словам брокеров, последствия вышли за пределы системы {system}. Причиной было событие - {what}.",
            "Система {system} не одна","Соседи системы {system} начинают ощущать последствия. Причиной было событие - {what}.",
        ]),
        ["rumour"]=(false,
        [
            "Rumours in {system}","Unconfirmed reports speak of {what} in {system}. Nothing has been officially announced.",
            "Word on the Docks of {system}","Dock workers in {system} are talking about {what}. Station officials decline to comment.",
            "Whispers from {system}","Some traders claim that {what} is coming to {system}. The reports cannot be verified.",
        ],
        [
            "Слухи в системе {system}","По неподтверждённым сообщениям в системе {system} возможно - {what}. Официальных заявлений не было.",
            "Разговоры в доках системы {system}","Портовые рабочие системы {system} обсуждают слухи. Говорят - {what}. Представители станции от комментариев отказываются.",
            "Шёпот из системы {system}","Некоторые торговцы утверждают, что в системе {system} намечается событие - {what}. Подтвердить это не удаётся.",
        ]),
    };
}
