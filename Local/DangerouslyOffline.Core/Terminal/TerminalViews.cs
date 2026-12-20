using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's JSON shapes and Russian display texts (API-CONTRACT.md sections 3-4). Shared by the reads (<see cref="TerminalApi"/>) and the
/// events (<see cref="TerminalProjection"/>), so an event item and the read item it updates have the same shape. Display strings stay inside the
/// glyph budget (Basic Latin, Latin-1, Cyrillic): no em dash, ellipsis or arrows.
/// </summary>
internal static class TerminalViews
{
    // The 4.5 ledger already includes decay applied by game dispatches. Never tick it from a UI read.
    internal static double? ShipNotoriety(AccountState account)
    {
        if (NativeCrimeModels.Of(account) != NativeCrimeModel.Crime2) return null;
        var slot = account.NativeSave!.Snapshot.CurrentVesselId;
        return slot <= int.MaxValue ? account.NativeCrime2?.ShipNotoriety.GetValueOrDefault((int)slot) ?? 0 : 0;
    }

    internal static JsonObject ShipRating(double value) => new()
    {
        ["scope"]="ship", ["value"]=value, ["max"]=(int)NativeCrime2Laws.MaximumNotoriety,
        ["nextDecayPlayed"]=null, ["claimMultiplier"]=1.0,
        ["text"]=Tr("Известность текущего корабля. Для каждого корабля она учитывается отдельно.",
                    "Current ship notoriety. Each ship has a separate rating.")
    };
    /// <summary>The short month of a game date in the request's language (a function, not a table: a table would freeze one language).</summary>
    private static string Month(int month)=>month switch
    {
        1=>Tr("ЯНВ","JAN"),2=>Tr("ФЕВ","FEB"),3=>Tr("МАР","MAR"),4=>Tr("АПР","APR"),5=>Tr("МАЙ","MAY"),6=>Tr("ИЮН","JUN"),
        7=>Tr("ИЮЛ","JUL"),8=>Tr("АВГ","AUG"),9=>Tr("СЕН","SEP"),10=>Tr("ОКТ","OCT"),11=>Tr("НОЯ","NOV"),_=>Tr("ДЕК","DEC"),
    };
    /// <summary>Galactic years run 1286 years ahead of the UTC calendar (3312 = 2026).</summary>
    internal const int GameYearOffset=1286;
    /// <summary>UTF-8 JSON with Cyrillic left unescaped (a third of the escaped size; the output is never embedded in HTML).</summary>
    internal static readonly System.Text.Json.JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    internal static string Utc(long unix)=>DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);
    /// <summary>"07 НОЯ 3312, 14:21" (with the year) or "07 НОЯ 14:19" (wallet rows); English "07 NOV 3312, 14:21", the same structure (the add-on parses it).</summary>
    internal static string GameDate(long unix,bool year=true)
    {
        var d=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;
        return d.Day.ToString("00",CultureInfo.InvariantCulture)+" "+Month(d.Month)+" "
            +(year?(d.Year+GameYearOffset).ToString(CultureInfo.InvariantCulture)+", ":"")+d.ToString("HH:mm",CultureInfo.InvariantCulture);
    }
    /// <summary>64-bit ids are strings on the wire (API-CONTRACT.md 3).</summary>
    internal static string Id(ulong id)=>id.ToString(CultureInfo.InvariantCulture);
    internal static string Credits(long value)=>value.ToString("#,0",CultureInfo.InvariantCulture).Replace(',',' ');

    internal static JsonObject WalletRow(NativeWalletRow row)
    {
        var item=new JsonObject{["seq"]=Id(row.Seq),["utc"]=Utc(row.Utc),["gameDate"]=GameDate(row.Utc,year:false),["amount"]=row.Amount,["balanceAfter"]=row.BalanceAfter,
            ["kind"]=row.Kind,["category"]=row.Category,["source"]=row.Source,["label"]=RowLabel(row)};
        item["place"]=row.Place is {} place?new JsonObject{["system"]=place.SystemName,["systemAddress"]=place.SystemAddress==0?null:Id(place.SystemAddress),["station"]=place.StationName}:null;
        item["ref"]=row.Ref is {} reference?Ref(reference):null;
        return item;
    }
    /// <summary>A wallet row's label: the stored label is Russian (persisted); an English request names the row by its stable source code at read time
    /// (NativeWallet.RowLabel; Russian: the stored label unchanged).</summary>
    internal static string RowLabel(NativeWalletRow row)=>NativeWallet.RowLabel(row);
    private static JsonObject Ref(NativeWalletRef reference)
    {
        var item=new JsonObject{["type"]=reference.Type,["id"]=reference.Id};
        if(reference.Qty is {} qty)item["qty"]=qty;
        if(reference.Of is {} of)item["of"]=of;
        return item;
    }

    internal static JsonObject Location(ulong system,ulong market,ITerminalNames? names)
    {
        var systemName=system==0?null:names?.System(system);
        var station=market==0?null:names?.Station(system,market);
        var state=market!=0?"docked":"space";
        var label=(systemName??(system==0?Tr("неизвестно","unknown"):Id(system)))+", "+(market!=0?station??Tr("в доке","docked"):Tr("в космосе","in space"));
        return new JsonObject{["systemAddress"]=system==0?null:Id(system),["system"]=systemName,["station"]=station,["marketId"]=market==0?null:Id(market),
            ["state"]=state,["label"]=label};
    }

    // ---- justice (slice 1: classes M and D only; FRONTIER-JUSTICE-DESIGN.md) ----

    internal static string ClassLabel(string type)=>type switch{NativeJustice.Misfire=>Tr("Случайное попадание","Accidental hit"),NativeJustice.Doubtful=>Tr("Сомнительный огонь","Doubtful fire"),
        NativeJustice.Offence=>Tr("Нарушение","Offence"),NativeJustice.Attack=>Tr("Нападение","Assault"),_=>type};
    internal static string StatusLabel(string status)=>status switch
    {
        "open"=>Tr("Открыт","Open"),"paid"=>Tr("Оплачен","Paid"),"covered"=>Tr("Покрыт страховкой","Covered by insurance"),"writtenOff"=>Tr("Списан","Written off"),
        "disputed"=>Tr("Оспорен","Disputed"),"waived"=>Tr("Отменён","Waived"),"refused"=>Tr("Отказ от явки","Refused to appear"),_=>status,
    };
    /// <summary>claim.closed "how" (API-CONTRACT.md 6.2).</summary>
    internal static string ClosedHow(NativeClaim claim)=>claim.Status switch
    {
        "paid"=>claim.Settlement==NativeJusticeActions.Lawyer?"lawyer":"paid","covered"=>"covered","writtenOff"=>"written_off","waived" or "disputed"=>"disputed_waived","refused"=>"refused",_=>claim.Status,
    };
    internal static string Played(long seconds)
    {
        seconds=Math.Max(0,seconds);var hours=seconds/3600;var minutes=seconds%3600/60;
        return (hours>0?hours.ToString(CultureInfo.InvariantCulture)+Tr(" ч "," h "):"")+minutes.ToString(CultureInfo.InvariantCulture)+Tr(" мин"," min");
    }
    /// <summary>The claim list item (API-CONTRACT.md 4.3 list fields; the detail adds to it). <paramref name="ledger"/> adds the queued payment and the summons;
    /// <paramref name="names"/> the system's display name (null when unknown: the terminal then shows the address), the same for the list, the detail,
    /// action replies and claim events.</summary>
    /// <summary>A claim whose payment is queued (owner 2026-11-23: a calm label, not a red state): the money moves at the next main menu.</summary>
    internal static string QueuedLabel()=>Tr("Оплата в очереди: оплатится при следующей стыковке или скане навигационного маяка (или в главном меню)","Payment queued: paid at your next docking or nav beacon scan (or at the main menu)");
    internal static JsonObject ClaimItem(NativeClaim claim,long played,NativeJusticeLedger? ledger=null,ITerminalNames? names=null)
    {
        var open=claim.Status==NativeJustice.Open;var left=claim.DuePlayed-played;
        var queued=ledger?.PendingPayments.FirstOrDefault(value=>value.ClaimId==claim.Id);
        // A disputed claim stays open (API-CONTRACT 5: payable at the lowered amount); "disputed" is a flag with its own label. A queued payment has its own label.
        var label=open&&queued is not null?QueuedLabel():open&&claim.Disputed?Tr("Оспорен","Disputed")
            :claim.Status=="paid"&&claim.Settlement==NativeJusticeActions.Lawyer?Tr("Оплачен через юриста","Paid via lawyer"):StatusLabel(claim.Status);
        return new JsonObject{["id"]=Id(claim.Id),["class"]=claim.Class,["classLabel"]=ClassLabel(claim.Class),["status"]=claim.Status,["statusLabel"]=label,
            ["disputed"]=claim.Disputed,["settlement"]=claim.Settlement,["closed"]=claim.ClosedUtc is {} closed?new JsonObject{["utc"]=Utc(closed),["gameDate"]=GameDate(closed),["how"]=ClosedHow(claim)}
                // A queued payment lists in the history; the client prints an unknown "how" as it is, so this text needs no client release.
                :open&&queued is not null?new JsonObject{["utc"]=Utc(queued.QueuedUtc),["gameDate"]=GameDate(queued.QueuedUtc),["how"]=QueuedLabel()}:null,
            ["claimant"]=new JsonObject{["id"]=Id(claim.ClaimantId),["name"]=claim.ClaimantName,["government"]=claim.Government,["governmentLabel"]=null},
            ["system"]=new JsonObject{["address"]=Id(claim.System),["name"]=claim.System==0?null:names?.System(claim.System)},
            ["owed"]=NativeJusticeActions.Owed(claim),["principal"]=claim.Principal,["fees"]=claim.Fees,["surcharge"]=0,["paid"]=claim.Paid,["insurerShare"]=claim.InsurerShare,
            ["events"]=claim.Events,["context"]=claim.Context,
            ["opened"]=new JsonObject{["utc"]=Utc(claim.OpenedUtc),["gameDate"]=GameDate(claim.OpenedUtc)},
            ["due"]=open?new JsonObject{["leftPlayed"]=Math.Max(0,left),["overdue"]=left<=0,
                ["label"]=left>0?Tr("срок: ","due in: ")+Played(left)+Tr(" игрового времени"," of play time"):Tr("срок истёк: списывается по правилу","overdue: written off by the rule")}:null,
            ["queued"]=queued is null?null:new JsonObject{["amount"]=queued.Amount,["fee"]=queued.Fee,["total"]=queued.Amount+queued.Fee,["mode"]=queued.Mode??NativeJusticeActions.Damages,["utc"]=Utc(queued.QueuedUtc)},
            ["summonsId"]=ledger is not null&&NativeJusticeSummons.Of(ledger,claim.Id) is {} held?Id(held.Id):null};
    }

    // ---- reputation ----

    /// <summary>Bands as the terminal shows them (CONCEPT.md 3.4): the server sends the band so the client never computes it.</summary>
    internal static (string Band,string Label) Band(double value)=>value switch
    {
        <=-90=>("hostile",Tr("Враждебно","Hostile")),<=-35=>("unfriendly",Tr("Неприязнь","Unfriendly")),<4=>("neutral",Tr("Нейтрально","Neutral")),
        <35=>("cordial",Tr("Сердечно","Cordial")),<90=>("friendly",Tr("Дружелюбно","Friendly")),_=>("allied",Tr("Союзник","Allied")),
    };
    /// <summary>Played seconds until the next notoriety point decays; null at 0 or without a decay mark.</summary>
    internal static long? NextDecay(int value,long? mark,long played)
    {
        if(value<=0||mark is not {} since)return null;
        var into=Math.Max(0,played-since)%NativeNotoriety.DecaySeconds;
        return NativeNotoriety.DecaySeconds-into;
    }

    // ---- missions (CONCEPT.md 9.5: server-built Russian summaries, never the client's localisation) ----

    internal static (string Kind,string Label) MissionKind(string family)
    {
        // Offers store the family key ("Courier"); the template name ("Mission_Courier") carries the kind.
        var f=(family is null?null:NativeMissionFamilies.Find(family)?.Template)??family??"";
        if(f.Contains("OnFoot",StringComparison.OrdinalIgnoreCase))return ("onfoot",Tr("Наземная операция","On-foot operation"));
        if(f.StartsWith("Mission_Courier",StringComparison.Ordinal))return ("courier",Tr("Курьер","Courier"));
        if(f.StartsWith("Mission_Delivery",StringComparison.Ordinal))return ("delivery",Tr("Доставка","Delivery"));
        if(f.StartsWith("Mission_Collect",StringComparison.Ordinal))return ("collect",Tr("Поставка","Source"));
        if(f.StartsWith("Mission_Altruism",StringComparison.Ordinal))return ("donation",Tr("Пожертвование","Donation"));
        if(f.StartsWith("Mission_Massacre",StringComparison.Ordinal))return ("massacre",Tr("Уничтожение","Massacre"));
        if(f.StartsWith("Mission_Assassinat",StringComparison.Ordinal))return ("assassination",Tr("Ликвидация","Assassination"));
        if(f.Contains("Passenger",StringComparison.OrdinalIgnoreCase)||f.StartsWith("Mission_Sightseeing",StringComparison.Ordinal)||f.Contains("Longdistance",StringComparison.OrdinalIgnoreCase))
            return ("passenger",Tr("Пассажиры","Passengers"));
        if(f.StartsWith("Mission_Salvage",StringComparison.Ordinal))return ("salvage",Tr("Спасение груза","Salvage"));
        if(f.StartsWith("Mission_Mining",StringComparison.Ordinal))return ("mining",Tr("Добыча","Mining"));
        if(f.StartsWith("Mission_Scan",StringComparison.Ordinal)||f.Contains("PlanetaryScan",StringComparison.OrdinalIgnoreCase))return ("scan",Tr("Сканирование","Scan"));
        if(f.StartsWith("Mission_Smuggle",StringComparison.Ordinal))return ("smuggle",Tr("Контрабанда","Smuggling"));
        if(f.StartsWith("Mission_Rescue",StringComparison.Ordinal))return ("rescue",Tr("Спасение","Rescue"));
        return ("other",Tr("Задание","Mission"));
    }
    private static string Where(string? station,string? system)=>(station,system) switch
    {
        ({Length:>0} s,{Length:>0} y)=>s+" ("+y+")",({Length:>0} s,_)=>s,(_,{Length:>0} y)=>y,_=>"",
    };
    /// <summary>
    /// The mission's title without its type label (owner report 2026-11-21: the add-on shows "typeLabel: title", so a title that carried the label read
    /// "On-foot operation: On-foot operation: ..."); the label alone when nothing else names the mission. <paramref name="labelled"/>: "label: title",
    /// the persisted wallet row form (NativeWalletRoutes).
    /// </summary>
    internal static string MissionTitle(NativeMission mission,bool labelled=false)
    {
        var offer=mission.Offer;var (kind,label)=MissionKind(offer.Family);
        var destination=Where(offer.DestinationMarketName,offer.DestinationSystemName);
        // Preserve the existing wallet description. Only the live list gets the localized commodity name.
        var commodity=labelled?offer.CargoCommodity:TerminalMissionTexts.ItemName(offer.CargoCommodity,!English);
        var cargo=offer.CargoQuantity>0&&commodity.Length>0?offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)+Tr(" т "," t ")+commodity:"";
        var body=kind switch
        {
            "delivery" or "courier" or "smuggle"=>(cargo.Length>0?cargo+" ":"")+(destination.Length>0?Tr("в ","to ")+destination:""),
            "collect" or "mining" or "donation"=>(cargo.Length>0?cargo:"")+(destination.Length>0?(cargo.Length>0?", ":"")+Tr("сдать на ","hand in at ")+destination:""),
            "massacre"=>offer.KillCount.ToString(CultureInfo.InvariantCulture)+(English?(offer.KillCount==1?En(" target"):En(" targets")):" целей") // lang-ok: plural
                +(destination.Length>0?", "+destination:""),
            "passenger"=>Math.Max(1,offer.PassengerCount).ToString(CultureInfo.InvariantCulture)+(English?(Math.Max(1,offer.PassengerCount)==1?En(" passenger"):En(" passengers")):" чел.") // lang-ok: plural
                +(destination.Length>0?Tr(" в "," to ")+destination:""),
            _=>destination,
        };
        body=body.Trim().TrimEnd(':',',').Trim();
        return body.Length==0?label:labelled?label+": "+body:body;
    }
    /// <summary>Use the accepted variant even after a faction changes state.</summary>
    private static string? MissionContext(string variant)=>variant[(variant.LastIndexOf('_')+1)..] switch
    {
        "Famine"=>Tr("Помощь голодающим","Famine relief"),
        "Outbreak"=>Tr("Борьба с эпидемией","Outbreak response"),
        "Bust"=>Tr("Экономический спад","Economic downturn"),
        "CivilUnrest"=>Tr("Гражданские волнения","Civil unrest"),
        "Investment"=>Tr("Инвестиции","Investment"),
        "Educational"=>Tr("Образование","Education"),
        "Theocracy"=>Tr("Религиозная община","Religious community"),
        _=>null,
    };

    /// <param name="guide">The mission's guide when the caller has it (the missions read builds it for the grouping); else it is built here.</param>
    /// <param name="placement">The mission's group, sort key and urgent mark (TerminalMissionGroups); null leaves the fields out.</param>
    internal static JsonObject MissionItem(NativeMission mission,long now,uint user=0,TerminalMissionGuide.Guide? guide=null,TerminalMissionGroups.Placement? placement=null)
    {
        var offer=mission.Offer;var (kind,label)=MissionKind(offer.Family);
        var destination=Where(offer.DestinationMarketName,offer.DestinationSystemName);
        guide??=TerminalMissionGuide.Of(mission,now,user);   // never throws (a family that does falls back to the minimal guide)
        string progress;double? ratio=null;
        if(offer.KillCount>0){progress=mission.Kills+Tr(" из "," of ")+offer.KillCount+Tr(" уничтожено"," destroyed");ratio=Math.Clamp((double)mission.Kills/offer.KillCount,0,1);}
        else if(offer.CargoQuantity>0&&kind is "delivery" or "collect" or "mining" or "salvage")
        {progress=mission.Delivered+Tr(" из "," of ")+offer.CargoQuantity+Tr(" т доставлено"," t delivered");ratio=Math.Clamp((double)mission.Delivered/offer.CargoQuantity,0,1);}
        // No counter: the guide's step (owner 2026-11-21: "in progress" said nothing on foot).
        else if(guide.Status=="failed")progress=Tr("провалена","failed");
        else if(guide.Status=="ready")progress=Tr("можно сдавать","ready to hand in");
        else if(guide.Total>1)progress=Tr("шаг {0} из {1}","step {0} of {1}",guide.Done+1,guide.Total);
        else progress=mission.State==0?Tr("не выполнено","not done"):Tr("в процессе","in progress");
        var reward=offer.Options.Count>0?(long)Math.Round(offer.Options[0].Credits):(long)Math.Round(offer.BaseReward);
        // The family's own expiry (the on-foot deliver states run a day longer; a failed job has none), else the offer's.
        var family=NativeMissionFamilies.Find(offer.Family);
        long? expiry=offer.Expiry;
        try{if(family is not null)expiry=family.ExpiryOf(mission);}
        catch(Exception error)when(error is not OutOfMemoryException){expiry=offer.Expiry;}
        var title=MissionTitle(mission);
        if(family is NativeTwCollectFamily)
        {
            label=Tr("Снабжение AX","AX supply");
            var goods=TerminalMissionTexts.ItemName(offer.CargoCommodity,!English);
            var place=Where(offer.GiverMarketName,offer.GiverSystemName);
            title=Tr("{0} т · {1}","{0} t · {1}",offer.CargoQuantity,goods);
            if(place.Length>0)title+=" · "+place;
            if(offer.Family=="TWCollectWing")title=Tr("Звено · ","Wing · ")+title;
        }
        else if(family is NativeTwMassacreFamily)
        {
            label=Tr("Перехватчики","Interceptors");
            title=offer.TargetTag+" · "+offer.DestinationSystemName;
        }
        else if(family is NativeMassacreConflictFamily)
        {
            label=Tr("Зона боя","Conflict zone");
            title=offer.DestinationFactionName+" · "+offer.DestinationSystemName;
        }
        else if(mission.ServerAssigned is null && family is not null && NativeNavyPromotions.IsPromotion(family) && offer.PromotionNavy is "federation" or "empire")
        {
            label=Tr("Повышение","Promotion");
            title=NativeNavyPromotions.Label(offer.PromotionNavy,offer.PromotionRank,!English);
        }
        else if(mission.ServerAssigned is null && family is NativeCourierFamily)
        {
            var dispatch=offer.Family switch
            {
                "CourierFleet"=>Tr("Депеша фракции","Faction dispatch"),
                "CourierElections"=>Tr("Выборы","Election dispatch"),
                "CourierBlockade"=>Tr("Блокада","Blockade dispatch"),
                "CourierService"=>Tr("Служебная почта","Service dispatch"),
                "CourierDemocracy"=>Tr("Гражданская почта","Civil dispatch"),
                "CourierCrisis"=>MissionContext(offer.Variant)??Tr("Срочная почта","Urgent dispatch"),
                _=>null,
            };
            if(dispatch is not null && destination.Length>0)title=dispatch+" · "+destination;
        }
        else if(mission.ServerAssigned is null && (offer.Family is "AltruismCredits" or "AltruismCreditsState") && offer.BaseReward>0)
        {
            var cause=MissionContext(offer.Variant)??offer.GiverName;
            title=Credits((long)Math.Round(offer.BaseReward))+" cr"+(cause.Length>0?" · "+cause:"");
        }
        else if(mission.ServerAssigned is null && offer.Family=="AltruismState" && MissionContext(offer.Variant) is {} causeName)
            title=causeName+" · "+title;
        else if(guide.WreckageItem is {Length:>0} recovered)
        {
            label=Tr("Обломки","Wreckage");
            title=destination.Length==0?recovered:destination+" · "+recovered;
            if(family is NativeOnFootSalvageIllegalFamily)title=Tr("Кража · ","Theft · ")+title;
        }
        var item=new JsonObject{["id"]=Id(mission.MissionId),["kind"]=kind,["typeLabel"]=label,["title"]=title,["giver"]=offer.GiverName,
            ["giverFactionId"]=offer.GiverFaction==0?null:Id(offer.GiverFaction),["progress"]=progress,["progressRatio"]=ratio,["reward"]=reward,
            ["expiry"]=expiry is >0 and var at?new JsonObject{["utc"]=Utc(at),["leftSeconds"]=Math.Max(0,at-now),["clock"]="real"}:null,
            ["where"]=destination.Length>0?destination:null,["handIn"]=MissionHandIn(family,mission) is {Length:>0} handIn?handIn:null,
            ["family"]=offer.Family,["task"]=guide.Task,["guide"]=TerminalMissionGuide.Json(guide)};
        if(placement is not null)TerminalMissionGroups.Annotate(item,placement);
        return item;
    }
    /// <summary>Where the mission is handed in (<see cref="NativeMissionFamily.HandInPlace"/>: the destination for courier, delivery and passenger jobs and the
    /// hand-over delivery contact, else the giver).</summary>
    private static string MissionHandIn(NativeMissionFamily? family,NativeMission mission)
    {
        var offer=mission.Offer;ulong market=offer.GiverMarket;
        try{if(family is not null)market=family.HandInPlace(mission).Market;}
        catch(Exception error)when(error is not OutOfMemoryException){market=offer.GiverMarket;}
        if(market!=0&&market!=offer.GiverMarket&&market==offer.DestinationMarket)return Where(offer.DestinationMarketName,offer.DestinationSystemName);
        if(market!=0&&market!=offer.GiverMarket&&market==offer.AltMarket)return Where(offer.AltMarketName,offer.AltSystemName);
        return Where(offer.GiverMarketName,offer.GiverSystemName);
    }
}
