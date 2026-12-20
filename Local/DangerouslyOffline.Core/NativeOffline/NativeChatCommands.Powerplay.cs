using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativePowerplayRace;

namespace DangerouslyOffline.Core;

internal sealed partial class NativeChatCommands
{
    internal Func<AccountState,int>? PowerRank{get;init;}

    private static string RemainingPackages(AccountState account,int rank,bool ru)
    {
        var slots=NativePowerplayCarePackages.Unclaimed(account,rank);
        if(slots.Count==0)return ru?"Доступных пакетов нет.":"No care packages available.";
        return (ru?"Доступны пакеты за ранги ":"Available care package ranks ")+string.Join(", ",slots);
    }

    private (string,string,string) PowerStatus(AccountState account,long now)
    {
        bool ru=NativeGameLanguage.Of(account)=="ru";
        string title=ru?"Powerplay • Снабжение":"Powerplay • Supplies";
        if(account.NativeSave is null||!NativeContentBuild.LawAndDisorder(account)||account.NativePowerplay.PowerId==0)
            return (title,ru?"Нужна присяга в версии 4.5.":"Pledge to a Power in 4.5 first.","unpledged");
        var ledger=account.NativePowerplay;
        int rank=PowerRank?.Invoke(account)??0;
        var ship=NativeStationModel.CurrentShip(NativeStationModel.Current(account));
        long capacity=NativeStationModel.CargoCapacity(ship),used=ship.Cargo.Sum(c=>(long)c.Quantity);
        var quota=NativePowerContactServices.QuotaDocument(account,now);
        var left=quota["commodityQuota"]!.GetValue<int>();
        long free=Math.Max(0,capacity-used);
        var body=ru
            ?$"Ранг {rank} · Заслуги {ledger.RankMerits:N0}\nТрюм {used}/{capacity} т · Свободно {free} т\nКвота на груз {left} т"
            :$"Rank {rank} · Rank merits {ledger.RankMerits:N0}\nCargo {used}/{capacity} t · Free {free} t\nCargo quota {left} t";
        long refresh=quota["commodityQuotaRefresh"]!.GetValue<long>();
        if(refresh>now)
            body+=ru?$" · обновление через {(refresh-now+59)/60} мин":$" · refresh in {(refresh-now+59)/60} min";
        return (title,body+"\n\n"+RemainingPackages(account,rank,ru),"power-status");
    }

    // Store in the same transaction as the reward. The dispatch releases the push only after commit.
    internal void PackageReceipt(AccountState account,long now,int rank,int slot,int granted,int arx,int remainder)
    {
        try
        {
            bool ru=NativeGameLanguage.Of(account)=="ru";
            string subject=ru?$"Powerplay • Пакет за ранг {slot}":$"Powerplay • Rank {slot} care package";
            var lines=new List<string>();
            if(granted>0)lines.Add(ru?$"Материалов получено: {granted}":$"Materials received: {granted}");
            if(arx>0)lines.Add(ru?$"В хранилище не хватило места. Начислено +{arx} ARX.":$"Storage overflow converted to +{arx} ARX.");
            if(remainder>0)lines.Add(ru?$"Осталось получить из пакета: {remainder}":$"Still in this package: {remainder}");
            lines.Add(RemainingPackages(account,rank,ru));
            var save=NativeStationModel.Current(account);
            var keep=save.Inbox.Where(m=>!m.Read||m.MissionId is >0).Select(m=>m.Id).ToHashSet();
            var message=NativeInboxMessage.Create(save.Inbox,now,0,subject,string.Join("\n",lines)) with{From=Sender,MissionId=0};
            var inbox=NativeInboxMessage.Prepend(save.Inbox,message,keep);
            NativeStationModel.Commit(account,save with{Inbox=inbox});
            pending.Add((InboxPush,"{}"));
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.package.receipt.skipped",
                "Unable to store the care package receipt. Reward retained.",exception:error);
        }
    }

    internal static (uint Power,int Turn,long Score) Standing(AccountState account)=>
        account.NativePowerplay is {PowerId:>0} ledger?(ledger.PowerId,ledger.Turn,ledger.MeritsThisTurn):default;

    private static (string,string,string) RacePage(AccountState account,string[] words,long now)
    {
        bool ru=NativeGameLanguage.Of(account)=="ru";
        string title=ru?"Powerplay • Недельная таблица":"Powerplay • Weekly standings";
        if(!NativeContentBuild.LawAndDisorder(account)||account.NativePowerplay.PowerId==0||account.NativeSave is null)
            return (title,ru?"Доступно после присяги в версии 4.5.":"Pledge to a Power in 4.5 to enter the standings.","unpledged");
        var rows=Standings(account,now);
        int rank=Array.FindIndex(rows,r=>r.Owner)+1,focus=rank;
        if(words.Length>2||words.Length==2&&(!int.TryParse(words[1],out focus)||focus<1||focus>rows.Length))
            return (title,"/race [1-201]","usage");
        int start=Math.Clamp(focus-6,0,rows.Length-11);
        var lines=rows.Skip(start).Take(11).Select((r,i)=>$"{(r.Owner?"> ":"")}{start+i+1}. {r.Name} — {r.Merits:N0}");
        return (title,$"{(ru?"Твоё место":"Your place")} {rank}/{rows.Length}\n\n"+string.Join("\n",lines),"standings");
    }

    // Called once at the end of a successful dispatch. A challenger must have lost
    // to this commander first. A retraction of merits never counts as a comeback.
    internal void RivalMail(AccountState account,(uint Power,int Turn,long Score) before,long now)
    {
        if(before.Power==0||account.NativePowerplay is not {} ledger||ledger.PowerId!=before.Power
            ||ledger.Turn!=NativePowerplayAssignments.Turn(now)||account.NativeSave is null
            ||!NativeContentBuild.LawAndDisorder(account))return;
        long previous=before.Turn==ledger.Turn?before.Score:0;
        long score=ledger.MeritsThisTurn;
        int tick=TickAt(now);
        var state=ledger.Race??new NativePowerplayRace(tick);
        if(tick<state.Tick||score==previous&&(tick==state.Tick||state.Passed==0))return;

        ulong passed=state.Passed;
        Pilot chosen=default;
        bool comeback=false;
        int count=0;
        uint roll=Mix(unchecked((uint)ledger.Turn^ledger.PowerId*31u^(uint)tick*7919u^(uint)score^
            (uint)account.NativeUserId));
        foreach(var rival in Roster(ledger.PowerId,ledger.Turn))
        {
            if(rival.Voice<0)continue;
            ulong bit=1UL<<rival.Voice;
            long points=rival.Score(tick);
            bool retained=(passed&bit)!=0;
            bool reclaimed=retained&&points>previous&&rival.Score(state.Tick)<=previous;
            if(points>score)passed&=~bit;
            bool gained=previous<=points&&score>points;
            if(gained)passed|=bit;
            // No letters for a tie, a withdrawn award or an opponent still on zero.
            bool revenge=reclaimed&&points>score&&score>=previous;
            if(!revenge&&(!gained||points==0||retained&&!reclaimed))continue;
            if(Mix(roll^(uint)rival.Slot)%++count==0){chosen=rival;comeback=revenge;}
        }

        // Consume every crossing, even a silent one. Retrying the same dispatch cannot
        // roll again or queue up a burst of delayed messages after a quiet period.
        ledger.Race=state with{Tick=tick,Passed=passed};
        int sent=state.LastMailAt/86400==now/86400?state.SentToday:0;
        if(count==0||sent>=MaxDaily||now-state.LastMailAt<1800||
            Mix(roll^0xa1b235u)%100>=(comeback?65u:45u))return;
        try
        {
            var save=NativeStationModel.Current(account);
            bool ru=NativeGameLanguage.Of(account)=="ru";
            string line=Banter(chosen,comeback,ru,(int)(Mix(roll^0x9b3c1du)%3));
            int position=Array.FindIndex(Standings(account,now),r=>r.Owner)+1;
            var subject=ru?"Powerplay • Недельный рейтинг":"Powerplay • Weekly standings";
            var text=line+$"\n\n{(ru?"Твоё место":"Your place")} {position}/{Opponents+1} · {(ru?"Счёт":"Score")} {score:N0} — {chosen.Score(tick):N0}";
            var message=NativeInboxMessage.Create(save.Inbox,now,0,subject,text) with{From=chosen.Name,MissionId=0};
            var keep=save.Inbox.Where(m=>!m.Read||m.MissionId!=0).Select(m=>m.Id).ToHashSet();
            var inbox=NativeInboxMessage.Prepend(save.Inbox,message,keep);
            NativeStationModel.Commit(account,save with{Inbox=inbox});
            ledger.Race=ledger.Race with{LastMailAt=now,SentToday=sent+1};
            pending.Add((InboxPush,"{}"));
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.rival.mail.skipped",
                "Weekly rival mail could not be stored. The merits remain awarded.",exception:error);
        }
    }

    internal static string Banter(Pilot pilot,bool comeback,bool ru,int pick)
    {
        string End(string male,string female)=>pilot.Female?female:male;
        (string En,string Ru)[] variants=(pilot.Temper,comeback) switch
        {
            (Mood.Salty,false)=>[
                ("One coffee break. ONE.","Да я всего на минуту за кофе!"),
                ("Enjoy my spot. I've already asked for a recount.",End("Я уже запросил пересчёт.","Я уже запросила пересчёт.")),
                ("Hope the view was worth ruining my evening.","Надеюсь, вид оттуда стоит моего испорченного вечера.")],
            (Mood.Salty,true)=>[
                ("Remember my spot? Yeah. Mine.","Помнишь моё место? Вот именно. Моё."),
                ("Thanks for keeping it warm.","Спасибо, что место не остыло. Дальше я."),
                ("Go on. Ask for a recount.","А теперь давай ты требуй пересчёт.")],
            (Mood.Sport,false)=>[
                ("Clean pass, Commander. Well flown.","Чистый обгон, командир. Красивый полёт."),
                ("I tried to hold you off. No chance. o7",End("Пытался удержаться. Куда там. o7","Пыталась удержаться. Куда там. o7")),
                ("That last run was a beauty. You earned it.","Вот это был рейс. Заслуженно.")],
            (Mood.Sport,true)=>[
                ("Caught you at last. Your move, Commander.",End("Наконец-то догнал. Твой ход, командир.","Наконец-то догнала. Твой ход, командир.")),
                ("Back in front. Best race I've had in weeks.","Снова впереди. Давно у меня не было такой гонки."),
                ("My turn to lead. See you at the finish. o7","Теперь я впереди. До встречи на финише. o7")],
            (Mood.Dry,false)=>[
                ("Huh.","Хм."),
                ("Well. That happened.","Ну надо же."),
                ("I preferred the previous arrangement.","Прежний порядок мне нравился больше.")],
            (Mood.Dry,true)=>[
                ("As we were.","Всё вернулось на свои места."),
                ("Huh. Check the standings.","Хм. Глянь на таблицу."),
                ("That was a short reign.","Недолго длилось твоё правление.")],
            (Mood.Menacing,false)=>[
                ("Don't unpack. I'm coming for that spot.","Не располагайся. Скоро заберу своё место."),
                ("I know your callsign now. See you at the next drop.","Теперь я знаю твой позывной. Увидимся на следующей разгрузке."),
                ("Better fly all night if you want to stay ahead.","Хочешь остаться впереди — летай всю ночь.")],
            (Mood.Menacing,true)=>[
                ("Told you not to unpack.","А ведь я предупреждаю заранее."),
                ("Next time I'll leave you a whole system behind.","В следующий раз отстанешь на целую систему."),
                ("Keep chasing. I like seeing you on my six.","Продолжай погоню. Мне нравится видеть тебя в хвосте.")],
            (Mood.Bar,false)=>[
                ("I owe you a drink. Meet me at the bar?","С меня выпивка. Встретимся в баре?"),
                ("I just bet the bartender you'd never catch me.",End("А я поспорил с барменом, что тебе меня не догнать.","А я поспорила с барменом, что тебе меня не догнать.")),
                ("Tell me your route over a pint. First round's mine.","За кружкой расскажешь про свой маршрут? Первый круг за мной.")],
            (Mood.Bar,true)=>[
                ("I got my place back. Your round!","Место снова моё. Теперь ты угощаешь!"),
                ("Rematch at the bar. Darts this time.","Реванш в баре. На этот раз в дартс."),
                ("I'm ahead again. Two seats free by the window.","Я опять впереди. В баре как раз два места у окна.")],
            (Mood.Flirt,false)=>[
                ("Now that you have my attention, dinner?","Моё внимание у тебя. Место тоже. Поужинаем?"),
                ("Is this how you ask someone out in your system?","В вашей системе так приглашают на свидание?"),
                ("Nice moves. Do you dance as well as you fly?","Красивый манёвр. Танцуешь так же хорошо, как летаешь?")],
            (Mood.Flirt,true)=>[
                ("Caught you. Do I get to keep you?","Попались, командир. Можно оставить вас себе?"),
                ("My place is mine again. The seat next to me is yours.","Место снова моё. А кресло рядом — твоё."),
                ("Back in front. Follow me somewhere quieter?","Я снова впереди. Полетим куда-нибудь потише?")],
            (Mood.Chaotic,false)=>[
                ("Oh, screw you. I was winning a bet!","Да чтоб тебя! У меня пари было в кармане!"),
                ("You absolute bastard. That was beautiful.","Вот же зараза. Как же красиво."),
                ("Keep the spot. I'm stealing your parking pad.","Ладно, место твоё. Зато я займу твою площадку.")],
            (Mood.Chaotic,true)=>[
                ("Eat dicks! This time I'm taking the spot.","Хрен тебе! На этот раз место моё!"),
                ("Miss me? Check who's above you now.","Скучаешь? Глянь, кто теперь над тобой."),
                ("Payback, Commander. How's my exhaust taste?","Должок вернулся, командир. Как тебе вкус моих выхлопов?")],
            (Mood.Analyst,false)=>[
                ("The forecast had me ahead until Thursday. Interesting.","По расчётам я лидирую до четверга. Интересно."),
                ("I forgot to factor in your last delivery.",End("Я не учёл твою последнюю поставку.","Я не учла твою последнюю поставку.")),
                ("How much time did you save on that approach?","Сколько времени удалось сэкономить на заходе?")],
            (Mood.Analyst,true)=>[
                ("Recalculated. Back in front.","Пересчёт закончен. Я снова выше."),
                ("Turns out skipping one fuel stop was enough.","Хватило одной пропущенной заправки."),
                ("My spreadsheet says hello.","Моя таблица расчётов передаёт привет.")],
            _=>throw new ArgumentOutOfRangeException(nameof(pilot))
        };
        return ru?variants[pick].Ru:variants[pick].En;
    }
}
