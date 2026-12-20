using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER DECISION (2026-11-22): when a mission fails, its giver faction writes to the commander. The text depends on the kind of faction (its
/// government) and on the commander's standing with it at the moment of the failure (before the failure penalty). POLICY wording, Russian and English;
/// the language is the account's latest observed game language (<see cref="NativeGameLanguage"/>: the English game font has no Cyrillic glyphs).
/// <para>Delivery: the proven server-authored inbox mail (<see cref="NativeInboxMessage"/>, as the reputation-change and settlement-capture mails), with
/// factionId the giver and From the giver's name; stored in the failing call's transaction. No push is sent (the newInboxMessage RPC0 payload was never
/// captured): the client re-reads the inbox after an RPC87 (TEST log 2026-11-22 19:45:00 and 19:45:55: GET inbox at once) and polls it every 300 s.</para>
/// <para>Not sent for an abandon (the commander's own choice), for a mission without a named giver, or for a server-assigned mission.</para>
/// </summary>
internal static class NativeMissionFailureMail
{
    /// <summary>The kind of giver: a lawless faction, a corporation, an authoritarian or military order, a civic one, or unknown.</summary>
    internal enum Kind{Lawless,Corporate,Authority,Civic,Other}
    /// <summary>The commander's standing with the giver: Allied/Friendly, Cordial/Neutral, Unfriendly/Hostile (<see cref="NativeReputationServices.Band"/>).</summary>
    internal enum Standing{Warm,Neutral,Cold}

    internal static Kind KindOf(string government)
    {
        var text=new string(government.Where(char.IsAsciiLetter).ToArray()).ToLowerInvariant();
        if(text.StartsWith("government",StringComparison.Ordinal))text=text[10..];
        return text switch
        {
            "anarchy" or "pirate" or "criminal"=>Kind.Lawless,
            "corporate"=>Kind.Corporate,
            "dictatorship" or "feudal" or "patronage" or "theocracy" or "prisoncolony" or "prison" or "military"=>Kind.Authority,
            "democracy" or "confederacy" or "cooperative" or "communism"=>Kind.Civic,
            _=>Kind.Other,
        };
    }
    internal static Standing StandingOf(double reputation)=>NativeReputationServices.Band(reputation) switch
        {"Allied" or "Friendly"=>Standing.Warm,"Unfriendly" or "Hostile"=>Standing.Cold,_=>Standing.Neutral};

    /// <summary>(Russian, English) bodies per kind and standing; {0} is the commander's name, {1} the mission's giver faction.</summary>
    private static readonly IReadOnlyDictionary<(Kind,Standing),(string Ru,string En)[]> Bodies=new Dictionary<(Kind,Standing),(string,string)[]>
    {
        [(Kind.Lawless,Standing.Warm)]=
        [
            ("{0}, ты нас подвёл. Бывает и с лучшими, но второй раз мы такого не забудем.","{0}, you let us down. It happens to the best of us, but we won't forget a second time."),
            ("Сделка сорвалась, {0}. Мы тебя ценим, поэтому пока просто злимся. Не испытывай нас.","The deal fell through, {0}. We value you, so for now we're only angry. Don't test us."),
        ],
        [(Kind.Lawless,Standing.Neutral)]=
        [
            ("{0}, условия сделки нарушены. В нашем деле за такое платят. Считай это предупреждением.","{0}, you broke the terms of the deal. In our line of work that costs. Consider this a warning."),
            ("Работа провалена, {0}. Кредиты не любят неудачников, и мы тоже.","The job is blown, {0}. Credits don't like losers, and neither do we."),
        ],
        [(Kind.Lawless,Standing.Cold)]=
        [
            ("Мы и не ждали от тебя многого, {0}, но ты умудрился разочаровать даже нас. Держись подальше.","We never expected much from you, {0}, and you still managed to disappoint us. Stay away."),
            ("{0}, ещё один провал, и нам будет проще забыть твоё имя. Навсегда.","{0}, one more failure and it will be easier for us to forget your name. For good."),
        ],
        [(Kind.Corporate,Standing.Warm)]=
        [
            ("Коммандер {0}, контракт не исполнен. Учитывая наше партнёрство, мы надеемся, что это исключение.","Commander {0}, the contract was not fulfilled. Given our partnership, we trust this is an exception."),
            ("Коммандер {0}, сделка сорвана. Совет директоров огорчён, но ваш прежний вклад мы помним.","Commander {0}, the deal has failed. The board is displeased, but we remember your past contributions."),
        ],
        [(Kind.Corporate,Standing.Neutral)]=
        [
            ("Коммандер {0}, условия контракта нарушены. Мы глубоко разочарованы и пересмотрим наше сотрудничество.","Commander {0}, the terms of the contract were violated. We are deeply disappointed and will review our arrangement."),
            ("Коммандер {0}, контракт расторгнут из-за невыполнения обязательств. Это отражено в вашем деле.","Commander {0}, the contract is terminated for non-performance. This has been noted in your file."),
        ],
        [(Kind.Corporate,Standing.Cold)]=
        [
            ("Коммандер {0}, очередной сорванный контракт. Наш отдел рисков рекомендует больше с вами не работать.","Commander {0}, yet another failed contract. Our risk department advises against further business with you."),
            ("Коммандер {0}, вы снова нарушили условия. Мы не намерены терпеть это дальше.","Commander {0}, you have breached the terms again. We do not intend to tolerate this any longer."),
        ],
        [(Kind.Authority,Standing.Warm)]=
        [
            ("Коммандер {0}, задание провалено. Ваша прежняя служба заслуживает снисхождения, но приказ есть приказ.","Commander {0}, the assignment has failed. Your past service earns some leniency, but orders are orders."),
            ("Коммандер {0}, вы не выполнили поручение. Мы ожидали от вас большего.","Commander {0}, you did not carry out your task. We expected more of you."),
        ],
        [(Kind.Authority,Standing.Neutral)]=
        [
            ("Коммандер {0}, условия соглашения нарушены. Мы глубоко разочарованы в вас.","Commander {0}, the terms of the agreement were violated. We are deeply disappointed in you."),
            ("Коммандер {0}, поручение не исполнено. Такое неповиновение будет учтено.","Commander {0}, the task was not carried out. Such failure of duty will be remembered."),
        ],
        [(Kind.Authority,Standing.Cold)]=
        [
            ("Коммандер {0}, вы вновь не справились. Ваше имя внесено в список ненадёжных лиц.","Commander {0}, you have failed again. Your name has been entered on the list of unreliable persons."),
            ("Коммандер {0}, наше терпение исчерпано. Больше не рассчитывайте на наше доверие.","Commander {0}, our patience is exhausted. Do not count on our trust again."),
        ],
        [(Kind.Civic,Standing.Warm)]=
        [
            ("Коммандер {0}, жаль, что всё так вышло. Мы на вас рассчитывали, но верим, что в следующий раз получится.","Commander {0}, we're sorry it turned out this way. We counted on you, and we believe you'll manage next time."),
            ("Коммандер {0}, задание не выполнено. Наши люди огорчены, но мы по-прежнему вам доверяем.","Commander {0}, the mission was not completed. Our people are saddened, but we still trust you."),
        ],
        [(Kind.Civic,Standing.Neutral)]=
        [
            ("Коммандер {0}, условия контракта нарушены. Мы глубоко разочарованы.","Commander {0}, the terms of the contract were violated. We are deeply disappointed."),
            ("Коммандер {0}, вы не выполнили обещанное. Люди, которые на вас надеялись, остались ни с чем.","Commander {0}, you did not deliver what you promised. The people who relied on you were left with nothing."),
        ],
        [(Kind.Civic,Standing.Cold)]=
        [
            ("Коммандер {0}, это уже не первый раз. Наше сообщество больше не хочет иметь с вами дела.","Commander {0}, this is not the first time. Our community no longer wishes to deal with you."),
            ("Коммандер {0}, вы опять подвели нас. Доверие потеряно.","Commander {0}, you let us down again. Trust has been lost."),
        ],
        [(Kind.Other,Standing.Warm)]=
        [
            ("Коммандер {0}, задание провалено. Мы ценим наше сотрудничество, но ждём от вас большего.","Commander {0}, the mission has failed. We value our cooperation, but we expect more from you."),
            ("Коммандер {0}, жаль, что не вышло. Надеемся, это случайность.","Commander {0}, a pity it didn't work out. We hope this was a one-off."),
        ],
        [(Kind.Other,Standing.Neutral)]=
        [
            ("Коммандер {0}, условия контракта нарушены. Мы глубоко разочарованы в вас.","Commander {0}, the terms of the contract were violated. We are deeply disappointed in you."),
            ("Коммандер {0}, задание не выполнено. Это повлияет на наше отношение к вам.","Commander {0}, the mission was not completed. This will affect how we regard you."),
        ],
        [(Kind.Other,Standing.Cold)]=
        [
            ("Коммандер {0}, вы снова нас подвели. Не ждите от нас новых предложений.","Commander {0}, you have failed us again. Do not expect new offers from us."),
            ("Коммандер {0}, ещё одно нарушение. С нас довольно.","Commander {0}, another breach. We have had enough."),
        ],
    };
    private static (string Ru,string En) Subject(Kind kind)=>kind switch
    {
        Kind.Lawless=>("Сделка сорвана","Deal broken"),
        Kind.Corporate=>("Контракт не исполнен","Contract breached"),
        Kind.Authority=>("Поручение провалено","Assignment failed"),
        _=>("Задание провалено","Mission failed"),
    };

    /// <summary>The (subject, body) of the mail: the bucket of the giver's kind and the commander's standing, the variant picked by the mission id (stable
    /// for one mission, varied across missions).</summary>
    internal static (string Subject,string Body) Text(Kind kind,Standing standing,bool russian,string commander,string giver,ulong missionId)
    {
        var variants=Bodies[(kind,standing)];var pick=variants[(int)(missionId%(ulong)variants.Length)];
        var subject=Subject(kind);
        var body=string.Format(CultureInfo.InvariantCulture,russian?pick.Ru:pick.En,commander,giver);
        return ((russian?subject.Ru:subject.En)+": "+giver,body);
    }

    /// <summary>Stores the giver's failure mail in the commander's inbox (inside the caller's transaction). <paramref name="before"/>: the commander's
    /// reputation with the giver before the failure penalty. Never throws; returns whether a mail was stored.</summary>
    internal static bool Send(AccountState account,NativeMission mission,double before,long now)
    {
        var offer=mission.Offer;
        if(account.NativeSave is null||mission.ServerAssigned is not null||offer.GiverFaction is 0 or FactionIdentity.Independent
            ||FactionIdentity.IsSuperpower(offer.GiverFaction)||string.IsNullOrWhiteSpace(offer.GiverName))return false;
        try
        {
            var commander=account.NativeProfile.CommanderName??account.Commander.Name;
            var kind=KindOf(offer.GiverGovernment);var standing=StandingOf(before);
            var (subject,body)=Text(kind,standing,NativeGameLanguage.Russian(account),commander,offer.GiverName,mission.MissionId);
            var save=NativeStationModel.Current(account);
            var mail=NativeInboxMessage.Create(save.Inbox,Math.Max(0,now),0,subject,body) with
                {From=offer.GiverName,MissionId=mission.MissionId,FactionId=offer.GiverFaction,OriginSystemAddress=(offer.GiverSystem&FactionIdentity.SystemMask)==0?null:offer.GiverSystem&FactionIdentity.SystemMask};
            NativeInboxMessage.Validate([mail]);
            NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(save.Inbox,mail)});
            OfflineDiagnostics.Current?.Write("info","missions","failure.mail","The giver's failure mail was stored.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=offer.Family,
                    ["kind"]=kind.ToString(),["standing"]=standing.ToString()});
            return true;
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or InvalidDataException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","failure.mail.failed","The giver's failure mail could not be stored.",exception:error);
            return false;
        }
    }
}
