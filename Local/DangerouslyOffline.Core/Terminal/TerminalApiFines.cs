using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The game's own fines and bounties in the terminal (TERMINAL-API.md section 16): <c>GET justice/wanted</c> lists them with the price of paying each
/// one remotely, <c>POST justice/wanted/{factionId}/pay</c> and <c>POST justice/wanted/pay</c> (all) queue the payment by the Interstellar Factors rules
/// <c>crime/pay</c> applies (the row plus 25 %), settled at the next main-menu call (<see cref="NativeFinePayments"/>). Same action pipeline as the
/// claims: idempotency key, stored reply, refusals write nothing.
/// </summary>
public sealed partial class TerminalApi
{
    /// <summary>The terminal's text of a fine refusal code; <paramref name="wanted"/>: the row holds a bounty (<see cref="NativeCombatServices.Wanted"/>), not fines alone.</summary>
    private static string FineReason(string code,bool wanted=true)=>code switch
    {
        "not_alive"=>Tr("Оплата невозможна, пока вы мертвы.","You cannot pay while dead."),
        "surrender_pending"=>Tr("Вы сдались властям: задержание само погасит розыск.","You surrendered: the detention settles every bounty."),
        "nothing_owed"=>Tr("Платить не нужно.","Nothing to pay."),
        "payment_queued"=>FineQueued(wanted),
        "record_cleaner"=>Tr("Обратитесь к чистильщику досье.","Visit a Record Cleaner."),
        _=>Tr("Сейчас это недоступно.","Not available now."),
    };
    /// <summary>A queued row (owner 2026-11-16): the money and the game's state move only at Save and Exit; a bounty keeps the commander wanted till
    /// then; paying in the game clears it at once (the queued payment is then skipped: <see cref="NativeFinePayments.Settle"/>).</summary>
    private static string FineQueued(bool wanted)=>wanted
        ?Tr("Оплата в очереди: оплатится при следующей стыковке или скане навигационного маяка (или в главном меню), розыск снимется только тогда. До этого охрана считает вас разыскиваемым; снять сразу: оплатите в игре у Authority Contact или в Interstellar Factors.",
            "Payment queued: paid at your next docking or nav beacon scan (or at the main menu), and the wanted status clears only then. Until then security treats you as wanted; to clear it now, pay at the in-game Authority Contact or Interstellar Factors.")
        :Tr("Оплата в очереди: оплатится при следующей стыковке или скане навигационного маяка (или в главном меню), штраф снимется только тогда. Снять сразу: оплатите в игре у Authority Contact или в Interstellar Factors.",
            "Payment queued: paid at your next docking or nav beacon scan (or at the main menu), and the fine clears only then. To clear it now, pay at the in-game Authority Contact or Interstellar Factors.");
    private static JsonArray FineLines(NativeFinePayments.Item item)=>item.Row.Crime2Scope is not null?Crime2Lines(item):new(
        new JsonObject{["label"]=NativeCombatServices.Wanted(item.Row)?Tr("Розыск и штрафы фракции","The faction's bounty and fines"):Tr("Штрафы фракции","The faction's fines"),["amount"]=item.Row.Value},
        new JsonObject{["label"]=Tr("Комиссия Interstellar Factors, 25%","Interstellar Factors fee, 25%"),["amount"]=item.Fee});
    private static JsonArray Crime2Lines(NativeFinePayments.Item item)
    {
        var lines=new JsonArray();
        if(item.Row.Value>item.Row.Fines)lines.Add(new JsonObject{["label"]=Tr("Награда за голову","Bounty"),["amount"]=item.Row.Value-item.Row.Fines});
        if(item.Row.Fines>0)lines.Add(new JsonObject{["label"]=Tr("Штрафы","Fines"),["amount"]=item.Row.Fines});
        if(item.Row.Crime2Scope!="pf")lines.Add(new JsonObject{["label"]=Tr("Комиссия терминала, 25%","Terminal fee, 25%"),["amount"]=item.Fee});
        return lines;
    }
    /// <summary>What a confirmation says will happen; <paramref name="wanted"/>: a bounty is among the rows paid (fines alone are not wanted).</summary>
    private static JsonArray FineEffects(bool wanted,bool crime2)=>crime2?new JsonArray(
        Tr("Подтверждённая сумма спишется при стыковке, скане маяка или в главном меню.","The confirmed amount is charged at docking, a nav beacon scan or the main menu."),
        Tr("Новые нарушения оплачиваются отдельно. Пока долг не погашен, розыск может сохраняться.","New offences are separate. You may remain wanted while there is an outstanding balance."),
        Tr("Если погасить долг в игре до списания, терминал не возьмёт деньги повторно.","If you clear the debt in game first, the terminal will not charge it again.")):new([
        Tr("Деньги спишутся при следующей стыковке или скане навигационного маяка (или в главном меню), не посреди полёта.","The money is charged at your next docking or nav beacon scan (or at the main menu), never mid-flight."),
        wanted?Tr("Розыск снимется только после оплаты (стыковка, скан маяка или главное меню). До этого игра считает вас разыскиваемым: охрана может атаковать.","The wanted status clears only once paid (docking, nav beacon scan or main menu). Until then the game still treats you as wanted: security may attack you.")
            :Tr("Штраф снимется только после оплаты (стыковка, скан маяка или главное меню): до этого игра его показывает.","The fine clears only once paid (docking, nav beacon scan or main menu): until then the game still shows it."),
        Tr("Чтобы снять сразу, оплатите в игре у Authority Contact (по номиналу) или в Interstellar Factors: тогда платёж из очереди не спишется.","To clear it right away, pay in the game at the Authority Contact (face value) or Interstellar Factors: the queued payment is then not charged."),
        Tr("Если сумма до тех пор вырастет (новое нарушение), платёж не пройдёт и придёт письмо.","If the amount grows meanwhile (a new offence), the payment is not made and a mail says so.")]);

    private static IReadOnlyList<NativeBounty> FineRows(Context c,bool split=true)
    {
        var rows=split?NativeFinePayments.DisplayRows(c.Account):NativeFinePayments.Rows(c.Account);
        foreach(var row in rows)
        {
            if(row.Crime2Scope=="faction")row.FactionName=FactionName(c,row.FactionId);
            else if(row.Crime2Scope=="power"&&row.FactionId<=uint.MaxValue)row.FactionName=PowerName((uint)row.FactionId);
            else if(row.Crime2Scope=="pf")row.FactionName=Tr("Федерация пилотов","Pilots' Federation");
            if(row.AdditionalTo!=null)row.FactionName+=Tr(" (новые нарушения)"," (new offences)");
            if(row.ReservedPart)row.FactionName+=Tr(" (в очереди)"," (queued)");
        }
        return rows;
    }

    /// <summary>The row of the game's wanted list (the shape of S1, plus the system of the last crime against that faction when the server knows it).</summary>
    private static JsonObject WantedItem(Context c,NativeBounty row)
    {
        var item=new JsonObject{["jurisdiction"]=row.FactionName,["factionId"]=NativeFinePayments.Key(row),["amount"]=row.Value,["fines"]=row.Fines,
            ["kind"]=row.Value>row.Fines?"bounty":"fine",["murder"]=row.Murder,
            ["payAt"]=row.Crime2Scope=="pf"||row.Crime2Scope!=null&&NativeCrime2Laws.Tier((ulong)row.Fines,(ulong)(row.Value-row.Fines))>NativeCrime2Laws.ContactMaximumTier?"record_cleaner":"security",
            // Paid from the terminal and waiting for the main menu: nothing left to act on, so the terminal's red ЮСТИЦИЯ badge leaves it out.
            ["queued"]=NativeFinePayments.Queued(c.Account,row) is not null};
        // The row's own system (its latest crime, recorded since 2026-11-28); an older row falls back to the last crime when it was against this faction.
        var system=row.SystemAddress is ulong own&&own>0?own
            :row.Crime2Scope is null&&c.Account.NativeCombat?.LastCrime is {System:>0} mark&&mark.FactionId==row.FactionId?mark.System:0;
        item["system"]=system>0?new JsonObject{["address"]=TerminalViews.Id(system),["name"]=c.Names.System(system)}:null;
        return item;
    }
    private static JsonArray Wanted(Context c)=>new(FineRows(c).Select(row=>(JsonNode)WantedItem(c,row)).ToArray());

    /// <summary>GET justice/wanted: every row with its remote price, the totals of what can be paid now, and notoriety with its decay.</summary>
    private static JsonObject WantedRead(Context c)
    {
        var available=NativeJusticeActions.Available(c.Account);
        var items=new JsonArray();long total=0,face=0;var payable=0;var wantedPayable=false;
        var rows=FineRows(c);
        foreach(var row in rows)
        {
            var item=WantedItem(c,row);var price=NativeFinePayments.ItemOf(row);
            var reason=NativeFinePayments.Unavailable(c.Account,row);var queued=NativeFinePayments.Queued(c.Account,row);
            item["pay"]=new JsonObject{["available"]=reason is null,["reasonCode"]=reason?.Code,["reason"]=reason is {} why?FineReason(why.Code,NativeCombatServices.Wanted(row)):null,
                ["lines"]=FineLines(price),["effects"]=FineEffects(NativeCombatServices.Wanted(row),row.Crime2Scope!=null),["faceValue"]=row.Value,["fee"]=price.Fee,["total"]=price.Total,["affordable"]=available>=price.Total,
                ["balanceAfter"]=available-price.Total,["shortfall"]=Math.Max(0,price.Total-available),
                ["queued"]=queued is null?null:new JsonObject{["total"]=queued.Value+queued.Fee,["utc"]=TerminalViews.Utc(queued.QueuedUtc)}};
            if(reason is null){total+=price.Total;face+=row.Value;payable++;wantedPayable|=NativeCombatServices.Wanted(row);}
            items.Add(item);
        }
        var blocked=NativeFinePayments.Blocked(c.Account);
        var crime2=NativeCrimeModels.Of(c.Account)==NativeCrimeModel.Crime2;
        var notoriety=NativeNotoriety.Effective(c.Account);
        var known=Notoriety(c,notoriety);
        var next=TerminalViews.NextDecay(notoriety,c.Account.NativeCombat?.NotorietyPlayedAt,c.Played);
        if (!known.ContainsKey("scope"))
            known["text"]=notoriety==0?Tr("Известность 0: розыск за убийства не растёт.","Notoriety 0: no extra for murders.")
            :Tr("Одна единица снимается за 2 ч игрового времени","One point decays per 2 h of play time")
                +(next is long left?Tr("; следующая через ","; the next in ")+TerminalViews.Played(left):"")+".";
        return new JsonObject
        {
            ["items"]=items,
            ["note"]=crime2?Tr("Подтверждённые нарушения. Комиссия терминала 25%. Для розыска Федерации пилотов нужен чистильщик досье.",
                "Confirmed offences. The terminal charges 25%. Pilots' Federation bounties require a Record Cleaner."):
                Tr("Розыск и штрафы самой игры. В игре их снимает служба безопасности (по номиналу) или Interstellar Factors (+25%); здесь — по правилам Interstellar Factors.",
                "The game's own bounties and fines. In the game, security clears them at face value or Interstellar Factors with 25% on top; here, by the Interstellar Factors rules."),
            ["payment"]=new JsonObject
            {
                ["broker"]="interstellar_factors",["feePercent"]=(int)(NativeCombatServices.FacilitatorTithe*100),["settles"]="dock",
                ["payable"]=payable,["total"]=total,["faceValue"]=face,["credits"]=c.Account.Commander.Credits,["available"]=available,
                ["affordable"]=available>=total,["balanceAfter"]=available-total,["shortfall"]=Math.Max(0,total-available),
                ["reasonCode"]=blocked?.Code,["reason"]=blocked is {} stop?FineReason(stop.Code):null,
                ["effects"]=FineEffects(payable>0?wantedPayable:rows.Any(NativeCombatServices.Wanted),crime2),
                ["inPerson"]=crime2?Tr("До 2-го уровня обратитесь к властям, с 3-го — к чистильщику досье.","Use an authority contact up to tier 2 or a Record Cleaner for higher tiers."):
                    Tr("У службы безопасности в игре — без комиссии, по номиналу: ","At a security contact in the game, at face value with no fee: ")+TerminalViews.Credits(face)+" cr.",
            },
            ["notoriety"]=known,
        };
    }

    /// <summary>POST justice/wanted/{factionId}/pay and justice/wanted/pay: <c>{expectedTotal}</c> must equal today's remote price, else
    /// <c>quote_changed</c> with <c>details.quote {total, factions}</c>; then the payment is queued (<see cref="NativeFinePayments.Queue"/>).</summary>
    private static JsonObject PayFines(Context c,string? factionId,JsonObject input)
    {
        var rows=FineRows(c);
        List<NativeBounty> chosen;
        if(factionId is null)
        {
            chosen=rows.Where(row=>NativeFinePayments.Unavailable(c.Account,row) is null).ToList();
            if(chosen.Count==0)
            {
                if(NativeFinePayments.Blocked(c.Account) is var (code,_))throw new TerminalRequestException(409,code,FineReason(code));
                throw new TerminalRequestException(409,"nothing_owed",Tr("Розыска и штрафов к оплате нет.","No bounty or fine to pay."));
            }
        }
        else
        {
            if(rows.FirstOrDefault(row=>NativeFinePayments.Key(row)==factionId) is not {} row)
                throw new TerminalRequestException(404,"not_found",Tr("Розыск этой фракции не найден.","No bounty or fine of this faction."));
            if(NativeFinePayments.Unavailable(c.Account,row) is var (code,_))throw new TerminalRequestException(409,code,FineReason(code,NativeCombatServices.Wanted(row)));
            chosen=[row];
        }
        var total=chosen.Aggregate(0L,(sum,row)=>checked(sum+NativeFinePayments.ItemOf(row).Total));
        if(Number(input,"expectedTotal") is not {} expected||expected!=total)
        {
            // The credits already held by queued payments count, as in the read, so the dialog's balance after is the server's.
            var available=NativeJusticeActions.Available(c.Account);
            throw new TerminalRequestException(409,"quote_changed",Tr("Сумма изменилась: подтвердите ещё раз.","The amount changed: confirm again."),
                new JsonObject{["quote"]=new JsonObject{["total"]=total,["factions"]=chosen.Count,["available"]=true,["affordable"]=available>=total,
                    ["balanceAfter"]=available-total,["shortfall"]=Math.Max(0,total-available)}});
        }
        var queued=NativeFinePayments.Queue(c.Account,chosen,c.Now);
        var wanted=queued.Items.Any(item=>NativeCombatServices.Wanted(item.Row));
        return new JsonObject
        {
            ["queued"]=true,["settles"]="dock",["total"]=queued.Total,["credits"]=c.Account.Commander.Credits,["available"]=queued.Available,
            ["text"]=NativeCrimeModels.Of(c.Account)==NativeCrimeModel.Crime2
                ?Tr("В очереди {0} кр. Деньги ещё не списаны. Расчёт при стыковке, скане маяка или в главном меню. Новые нарушения оплачиваются отдельно.",
                    "{0} cr queued. No credits deducted yet. Settlement occurs at docking, a nav beacon scan or the main menu. New offences are separate.",TerminalViews.Credits(queued.Total))
                :(queued.Items.Count==1?(wanted?Tr("Оплата розыска (","Payment of the bounty ("):Tr("Оплата штрафа (","Payment of the fine ("))+queued.Items[0].Row.FactionName+")"
                    :Tr("Оплата розыска и штрафов (","Payment of the bounties and fines (")+queued.Items.Count+")")
                +Tr(" поставлена в очередь: "," queued: ")+TerminalViews.Credits(queued.Total)
                +(wanted?Tr(" cr спишутся при следующей стыковке или скане навигационного маяка (или в главном меню), розыск снимется только тогда. До этого охрана считает вас разыскиваемым; снять сразу: оплатите в игре у Authority Contact или в Interstellar Factors.",
                        " cr will be charged at your next docking or nav beacon scan (or at the main menu), and the wanted status clears only then. Until then security treats you as wanted; to clear it now, pay at the in-game Authority Contact or Interstellar Factors.")
                    :Tr(" cr спишутся при следующей стыковке или скане навигационного маяка (или в главном меню), штраф снимется только тогда. Снять сразу: оплатите в игре у Authority Contact или в Interstellar Factors.",
                        " cr will be charged at your next docking or nav beacon scan (or at the main menu), and the fine clears only then. To clear it now, pay at the in-game Authority Contact or Interstellar Factors.")),
            ["items"]=new JsonArray(queued.Items.Select(item=>(JsonNode)new JsonObject{["factionId"]=NativeFinePayments.Key(item.Row),["jurisdiction"]=item.Row.FactionName,
                ["faceValue"]=item.Row.Value,["fee"]=item.Fee,["total"]=item.Total}).ToArray()),
            ["walletSeq"]=new JsonArray(),
        };
    }
}
