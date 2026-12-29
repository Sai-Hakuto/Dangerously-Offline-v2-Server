using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Phase S2 of the terminal API: the claim actions (API-CONTRACT.md 4.3 and 5; FRONTIER-JUSTICE-DESIGN.md 3.5–3.6; CONCEPT.md 6).
/// <para>Quotes: every claim read carries server-signed quote ids (HMAC-SHA-256 with a per-process key; nothing stored). A quote binds the
/// account, the claim, the mode, the total and the claim's state, and lives <see cref="QuoteTtl"/> seconds; a server restart invalidates it
/// (<c>quote_expired</c>, with a fresh quote).</para>
/// <para>Idempotency: every action needs <c>fields.idempotencyKey</c>; the success reply is stored with the key in the same transaction
/// (<see cref="NativeTerminalLedger"/>), replayed for the same request (<c>idempotentReplay: true</c>), refused for another
/// (<c>422 idempotency_key_reused</c>). A refusal writes nothing and stores nothing, so the same key may be retried.</para>
/// </summary>
public sealed partial class TerminalApi
{
    public const int QuoteTtl=120;
    private const int MaximumActionBody=4096;
    private readonly byte[] quoteKey=RandomNumberGenerator.GetBytes(32);

    // ---------------- quotes ----------------

    private static string ModeLetter(string mode)=>mode switch{NativeJusticeActions.Damages=>"d",NativeJusticeActions.Lawyer=>"l",_=>"x"};
    private static string ClaimState(NativeClaim claim)=>string.Join('|',claim.Status,claim.Class,claim.Principal.ToString(CultureInfo.InvariantCulture),
        claim.Paid.ToString(CultureInfo.InvariantCulture),claim.Fees.ToString(CultureInfo.InvariantCulture),claim.InsurerShare.ToString(CultureInfo.InvariantCulture),claim.Disputed?"1":"0");
    private string Sign(string account,NativeClaim claim,string mode,long total,long expires)
    {
        var text=string.Join('|',account,claim.Id.ToString(CultureInfo.InvariantCulture),ModeLetter(mode),expires.ToString(CultureInfo.InvariantCulture),
            total.ToString(CultureInfo.InvariantCulture),ClaimState(claim));
        return Convert.ToHexStringLower(HMACSHA256.HashData(quoteKey,Encoding.UTF8.GetBytes(text)))[..32];
    }
    private string QuoteId(string account,NativeClaim claim,string mode,long total,long expires)=>
        "q-"+claim.Id.ToString(CultureInfo.InvariantCulture)+"-"+ModeLetter(mode)+"-"+expires.ToString(CultureInfo.InvariantCulture)+"-"+Sign(account,claim,mode,total,expires);

    /// <summary>Checks a quote against the claim now: <c>quote_expired</c> past its time, <c>quote_changed</c> when the claim, the mode or the total
    /// differ, or the client's expected total does not match. Both carry the fresh quote in <c>details.quote</c>.</summary>
    private void VerifyQuote(Context c,NativeClaim claim,string mode,string? quoteId,long? expectedTotal,long total,Func<JsonObject> fresh)
    {
        var parts=(quoteId??"").Split('-');
        string? code=null;
        if(parts is not ["q",var id,var letter,var expiresText,var signature]||id!=claim.Id.ToString(CultureInfo.InvariantCulture)||letter!=ModeLetter(mode)
            ||!long.TryParse(expiresText,NumberStyles.None,CultureInfo.InvariantCulture,out var expires))code="quote_changed";
        else if(expires<c.Now)code="quote_expired";
        else if(!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature),Encoding.ASCII.GetBytes(Sign(c.AccountId,claim,mode,total,expires))))code="quote_changed";
        else if(expectedTotal is {} expected&&expected!=total)code="quote_changed";
        if(code is null)return;
        throw new TerminalRequestException(409,code,code=="quote_expired"?Tr("Предложение устарело: подтвердите новую сумму.","The offer expired: confirm the new amount."):Tr("Сумма изменилась: подтвердите ещё раз.","The amount changed: confirm again."),
            new JsonObject{["quote"]=fresh()});
    }

    // ---------------- claim reads ----------------

    /// <summary>The terminal's Russian text of a justice refusal code (the shared rules keep English reasons for the chat).</summary>
    private static string Ru(string? code,string? fallback)=>code switch
    {
        "claim_not_open"=>Tr("Иск уже закрыт.","The claim is already closed."),"nothing_owed"=>Tr("Платить не нужно.","Nothing to pay."),
        "not_alive"=>Tr("Оплата невозможна, пока вы мертвы.","You cannot pay while dead."),
        "payment_queued"=>Tr("Оплата уже в очереди: спишется при выходе в главное меню.","The payment is already queued: it is charged at the main menu."),
        "summons_open"=>Tr("Иск в повестке: юрист оплачивает всю повестку (/pay lawyer).","The claim is in a summons: the lawyer pays the whole summons (/pay lawyer)."),
        "dispute_used"=>Tr("Иск уже оспорен.","The claim is already disputed."),
        "class_not_disputable"=>Tr("Этот иск оспорить нельзя: правило власти не снижает такие иски.","This claim cannot be disputed: the government's rule does not lower such claims."),
        "window_passed"=>Tr("Срок для спора прошёл: 2 ч игрового времени после открытия иска.","The dispute window has passed: 2 h of play time after the claim opened."),
        "waiver_used"=>Tr("Теократия прощает один иск этой фракции за 24 ч игрового времени.","A theocracy waives one claim of this faction per 24 h of play time."),
        "no_appeal_government"=>Tr("Эта власть не принимает споров.","This government accepts no disputes."),"bail_used"=>Tr("Залог по этим искам уже внесён.","Bail for these claims is already paid."),
        "mode_unsupported"=>Tr("Такой способ оплаты не поддерживается.","This payment method is not supported."),
        "action_unavailable"=>Tr("Сейчас это недоступно.","Not available now."),_=>fallback??Tr("Сейчас это недоступно.","Not available now."),
    };
    /// <summary>The Russian rule text of an available dispute (by the claimant's government and the claim's class).</summary>
    private static string RuRule(NativeClaim claim)
    {
        var misfire=claim.Class==NativeJustice.Misfire;
        return NativeJusticeActions.Government(claim) switch
        {
            "democracy"=>misfire?Tr("Демократия: иск за случайное попадание отменяется.","Democracy: a claim for an accidental hit is waived."):Tr("Демократия: штраф снижается вдвое.","Democracy: the fine is halved."),
            "cooperative"=>Tr("Кооператив: иск снижается вдвое.","Cooperative: the claim is halved."),
            "confederacy"=>Tr("Конфедерация: иск снижается на 25%.","Confederacy: the claim is lowered by 25%."),
            "feudal" or "patronage"=>Tr("Феодалы: иск вдвое меньше, если уладить в первые 2 ч игрового времени.","Feudal: the claim is halved if settled in the first 2 h of play time."),
            "theocracy"=>Tr("Теократия: первый иск этой фракции за 24 ч игрового времени прощается.","Theocracy: the first claim of this faction per 24 h of play time is waived."),
            _=>Tr("Корпорация: иск снижается на 25%.","Corporate: the claim is lowered by 25%."),
        };
    }
    /// <summary>The effects of a damages payment (a function, not a table: a table would freeze one language).</summary>
    private static string[] DamagesEffects()=>[Tr("закроется при выходе в главное меню: деньги спишутся там.","closes at the main menu: the money is charged there."),
        Tr("Случай остаётся в вашем деле.","The case stays on your record."),Tr("Репутация у истца не меняется.","Your reputation with the claimant does not change.")];
    private JsonObject PayAction(Context c,NativeClaim claim,string mode)
    {
        var quote=NativeJusticeActions.QuoteFor(claim,mode,c.Docked);
        var credits=NativeJusticeActions.Available(c.Account);var expires=c.Now+QuoteTtl;
        var blocked=Blocked(c,claim,mode);var damages=DamagesEffects();
        var effects=mode==NativeJusticeActions.Lawyer
            ?new[]{Tr("Иск #","Claim #")+claim.Id+Tr(" закроется при выходе в главное меню: деньги спишутся там."," closes at the main menu: the money is charged there."),
                Tr("Случай не попадает в ваше дело.","The case stays off your record."),Tr("Без комиссии за перевод.","No transfer fee.")}
            :new[]{Tr("Иск #","Claim #")+claim.Id+" "+damages[0],damages[1],damages[2]};
        var action=new JsonObject{["available"]=blocked is null,["reasonCode"]=blocked?.Code,["reason"]=blocked?.Reason,["affordable"]=credits>=quote.Total,
            ["quoteId"]=blocked is null?QuoteId(c.AccountId,claim,mode,quote.Total,expires):null,["expiresUtc"]=blocked is null?TerminalViews.Utc(expires):null,
            ["lines"]=new JsonArray(quote.Lines.Select(line=>(JsonNode)new JsonObject{["label"]=line.Label,["amount"]=line.Amount}).ToArray()),
            ["total"]=quote.Total,["balanceAfter"]=credits-quote.Total,["effects"]=new JsonArray(effects.Select(text=>(JsonNode)JsonValue.Create(text)!).ToArray())};
        if(credits<quote.Total)action["shortfall"]=quote.Total-credits;
        if(mode==NativeJusticeActions.Lawyer)
        {
            var before=NativeNotoriety.Effective(c.Account);
            action["notoriety"]=new JsonObject{["before"]=before,["after"]=Math.Max(0,before-quote.NotorietyReduction)};
        }
        return action;
    }
    /// <summary>Why a claim cannot be paid by <paramref name="mode"/> now (Russian reason), or null. The lawyer never takes one claim out of a summons.</summary>
    private static (string Code,string Reason)? Blocked(Context c,NativeClaim claim,string mode)
    {
        if(NativeJusticeActions.PayUnavailable(c.Account,claim) is var (code,reason))return (code,Ru(code,reason));
        if(mode==NativeJusticeActions.Lawyer&&NativeJusticeSummons.Pinned(c.Account.NativeJustice,claim.Id))return ("summons_open",Ru("summons_open",null));
        return null;
    }
    private JsonObject DisputeAction(Context c,NativeClaim claim)
    {
        var rule=NativeJusticeActions.Dispute(c.Account.NativeJustice,claim,c.Played);
        if(!rule.Available)return new JsonObject{["available"]=false,["reasonCode"]=rule.ReasonCode,["reason"]=Ru(rule.ReasonCode,rule.Reason)};
        var expires=c.Now+QuoteTtl;
        return new JsonObject{["available"]=true,["quoteId"]=QuoteId(c.AccountId,claim,"dispute",rule.After,expires),["expiresUtc"]=TerminalViews.Utc(expires),
            ["before"]=rule.Before,["after"]=rule.After,["waived"]=rule.Waived,["rule"]=RuRule(claim),
            ["effects"]=new JsonArray(Tr("Оспорить можно один раз.","A claim can be disputed once."),Tr("Деньги сейчас не списываются.","No money is charged now."),
                rule.Waived?Tr("Иск закрывается.","The claim closes."):Tr("Срок оплаты не меняется.","The payment deadline does not change."))};
    }
    /// <summary>A claim list item: the shared item plus, while payable, the damages quote (the one-tap PAY).</summary>
    private JsonObject ListItem(Context c,NativeClaim claim)
    {
        var item=TerminalViews.ClaimItem(claim,c.Played,c.Account.NativeJustice,c.Names);
        if(NativeJusticeActions.PayUnavailable(c.Account,claim) is null)
        {
            var quote=NativeJusticeActions.QuoteFor(claim,NativeJusticeActions.Damages,c.Docked);var expires=c.Now+QuoteTtl;
            item["quote"]=new JsonObject{["mode"]=NativeJusticeActions.Damages,["quoteId"]=QuoteId(c.AccountId,claim,NativeJusticeActions.Damages,quote.Total,expires),
                ["total"]=quote.Total,["expiresUtc"]=TerminalViews.Utc(expires)};
        }
        return item;
    }
    /// <summary>The claim detail: the list item plus what happened, the calculation and the actions block with live quotes.</summary>
    private JsonObject? Claim(Context c,ulong id)
    {
        if((c.Account.NativeJustice?.Claims??[]).FirstOrDefault(claim=>claim.Id==id) is not {} claim)return null;
        var item=ListItem(c,claim);
        item["what"]=(claim.Class==NativeJustice.Offence?Tr("Штраф за нарушение","Fine for an offence"):claim.Class==NativeJustice.Doubtful?Tr("Повторный огонь по чистой цели","Repeated fire on a clean target")
                :Tr("Случайное попадание по чистой цели","Accidental hit on a clean target"))
            +" ("+claim.ClaimantName+"): "+claim.Events+(English?(claim.Events==1?En(" event"):En(" events")):claim.Events==1?" событие":" событий")+(claim.Context?Tr(", в бою",", in combat"):"")+"."; // lang-ok: plural
        item["calc"]=Tr("Сумма иска ","Claim amount ")+TerminalViews.Credits(claim.DisputedFrom??claim.Principal)+" cr"
            +(claim.FactorPercent is >0 and not 100?Tr(" (множитель власти "," (government factor ")+claim.FactorPercent+"%)":"")
            +(claim.Disputed?Tr("; после спора ","; after dispute ")+TerminalViews.Credits(claim.Principal)+" cr":"")
            +(claim.Fees>0?Tr("; пеня ","; late fee ")+TerminalViews.Credits(claim.Fees)+" cr":"")
            +(claim.InsurerShare>0?Tr("; страховка PF Mutual покрыла ","; PF Mutual insurance covered ")+TerminalViews.Credits(claim.InsurerShare)+" cr":"")
            +(claim.Paid>0?Tr("; оплачено ","; paid ")+TerminalViews.Credits(claim.Paid)+" cr":"");
        item["summons"]=NativeJusticeSummons.Of(c.Account.NativeJustice,claim.Id) is {} held?new JsonObject{["id"]=TerminalViews.Id(held.Id),["status"]=held.Status}:null;
        item["gameBounty"]=FineRows(c,split:false).FirstOrDefault(b=>b.Crime2Scope is null or "faction"&&b.FactionId==claim.JurisdictionId) is {} game
            ?new JsonObject{["jurisdiction"]=game.FactionName,["amount"]=game.Value}:null;
        item["actions"]=new JsonObject
        {
            ["credits"]=c.Account.Commander.Credits,["inSpace"]=!c.Docked,
            ["damages"]=PayAction(c,claim,NativeJusticeActions.Damages),
            ["lawyer"]=PayAction(c,claim,NativeJusticeActions.Lawyer),
            ["dispute"]=DisputeAction(c,claim),
        };
        return item;
    }

    // ---------------- actions ----------------

    private async Task<GameLinkReply> ActionAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,byte[]? body,ITerminalSource source)
    {
        var segments=route.Split('/');
        var kind=segments switch
        {
            ["justice","claims","pay"]=>"payAll",
            ["justice","claims",_,"pay"]=>"pay",
            ["justice","claims",_,"dispute"]=>"dispute",
            ["justice","wanted","pay"]=>"finesPay",
            ["justice","wanted",_,"pay"]=>"finePay",
            ["bank","accounts"]=>"bankOpen",
            ["bank","accounts",_,"deposit"]=>"bankDeposit",
            ["bank","accounts",_,"withdraw"]=>"bankWithdraw",
            ["bank","loans","quote"]=>"loanQuote",
            ["bank","loans"]=>"loanTake",
            ["bank","loans",_,"pay","quote"]=>"loanPayQuote",
            ["bank","loans",_,"pay"]=>"loanPay",
            ["carrier","route","plan"]=>"carrierPlan",
            ["carrier","route"]=>"carrierStart",
            ["carrier","route","schedule"]=>"carrierSchedule",
            ["carrier","route","pause"]=>"carrierPause",
            ["carrier","route","resume"]=>"carrierResume",
            ["carrier","route","cancel"]=>"carrierCancel",
            ["carrier","come"]=>"carrierCome",
            ["carrier","support"]=>"carrierSupport",
            ["carrier","jump"]=>"carrierJump",
            ["carrier","favourites"]=>"carrierFavouriteAdd",
            ["carrier","favourites",_,"rename"]=>"carrierFavouriteRename",
            ["carrier","favourites",_,"remove"]=>"carrierFavouriteRemove",
            ["carrier","contracts"]=>"carrierContractOrder",
            ["carrier","contracts","clear"]=>"carrierContractClear",
            ["carrier","contracts",_,"cancel"]=>"carrierContractCancel",
            ["carrier","orders","quote"]=>"orderQuote",
            ["carrier","orders"]=>"orderPlace",
            ["carrier","orders",_,"premium"]=>"orderPremium",
            ["carrier","orders",_,"cancel"]=>"orderCancel",
            ["broker","burn"]=>"brokerBurn",
            ["guard","request"]=>"guard",
            ["guard","rules"]=>"guardRules",
            ["nav","start"]=>"navStart",
            ["nav","stop"]=>"navStop",
            ["nav","settings"]=>"navSettings",
            ["colony","facilities",_,"rename"]=>"colonyRename",
            ["colony","claim"]=>"colonyClaim",
            ["powerplay","pledge"]=>"powerplayPledge",
            ["powerplay","leave"]=>"powerplayLeave",
            ["permits",_,"buy"]=>"permitBuy",
            ["permits",_,"cancel"]=>"permitCancel",
            _=>null,
        };
        // S3b: loans.
        if(kind is null&&(route.StartsWith("bank",StringComparison.Ordinal)||route=="token"))
            return Error(409,"action_unavailable",Tr("Действие появится позже.","This action comes later."),new JsonObject{["reasonCode"]="coming_soon",["reason"]=Tr("скоро","soon")});
        if(kind is null)return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        var carrier=kind.StartsWith("carrier",StringComparison.Ordinal)||kind.StartsWith("order",StringComparison.Ordinal);
        if(carrier&&!source.CarrierServed)return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        if(kind is "guard" or "guardRules"&&!GuardServed(source))return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        if(kind.StartsWith("nav",StringComparison.Ordinal)&&!NavServed(source))return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        if(kind.StartsWith("permit",StringComparison.Ordinal)&&source.PermitCatalogue is null)return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        if(kind.StartsWith("powerplay",StringComparison.Ordinal)&&source.PowerServed is null)return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        var colony=kind is "colonyRename" or "colonyClaim";
        if(colony&&!ColonyServed(source))return Error(404,"not_found",Tr("Нет такого действия.","No such action."));
        // The navigator's STOP needs no idempotency key and ignores its body: a repeat only queues another abort.
        if(kind=="navStop")return await NavActionAsync(accountId,kind,new JsonObject(),source).ConfigureAwait(false);
        if(fields.GetValueOrDefault("idempotencyKey") is not {Length:>=8 and <=NativeTerminalLedger.MaximumKeyChars} key||!key.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='-'))
            return Error(400,"bad_request",Tr("Нужен ключ идемпотентности (idempotencyKey).","An idempotency key (idempotencyKey) is required."));
        body??=[];
        if(body.Length>MaximumActionBody)return Error(400,"bad_request",Tr("Слишком большой запрос.","Request too large."));
        JsonObject input;
        // Count materialises the members: a duplicate key throws here, not later inside the transaction.
        try{input=(body.Length==0?new JsonObject():JsonNode.Parse(body,documentOptions:new(){MaxDepth=4}) as JsonObject)??throw new JsonException();_=input.Count;}
        catch(Exception error)when(error is JsonException or ArgumentException or InvalidOperationException){return Error(400,"bad_request",Tr("Тело запроса не JSON-объект.","The request body is not a JSON object."));}
        // The stored reply holds display text: a non-Russian request hashes with its language code, so a key never replays one language's reply to
        // another (a Russian hash is unchanged and an English one keeps its "\nen", so replies stored before lt/et still replay).
        var hash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("POST\n"+route+"\n"+Convert.ToBase64String(body)+(TerminalLanguage.Code==TerminalLanguage.Russian?"":"\n"+TerminalLanguage.Code))));
        ulong claimId=0;
        // The guard probe (TerminalApiGuard.cs): memory only, under the call gate; no store transaction and no idempotency record.
        if(kind=="guard")return await GuardActionAsync(accountId,input,source).ConfigureAwait(false);
        // The AI-mode rules: one small store transaction (AccountState.GuardRules), then the memory copy the poll serves; no idempotency record.
        if(kind=="guardRules")return await GuardRulesActionAsync(accountId,input,source).ConfigureAwait(false);
        // The navigator (TerminalApiNav.cs): start and stop are memory only (the intent); the settings are one small store transaction; no idempotency record.
        if(kind.StartsWith("nav",StringComparison.Ordinal))return await NavActionAsync(accountId,kind,input,source).ConfigureAwait(false);
        if(kind is "pay" or "dispute"&&!ulong.TryParse(segments[2],NumberStyles.None,CultureInfo.InvariantCulture,out claimId))return Error(404,"claim_not_found",Tr("Иск не найден.","Claim not found."));
        try
        {
            // One pipeline for every action: the key, the stored reply and the envelope are shared; a carrier action only runs in the carrier's transaction.
            GameLinkReply Run(DatabaseState state,TerminalCarrierServices? services)
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)
                    throw new TerminalRequestException(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
                var now=clock();
                if(account.NativeTerminal?.Idempotency.FirstOrDefault(row=>row.Key==key&&now-row.Utc<=NativeTerminalLedger.KeepSeconds) is {} seen)
                {
                    if(seen.Hash!=hash)throw new TerminalRequestException(422,"idempotency_key_reused",Tr("Ключ уже использован для другого запроса.","The key was already used for another request."));
                    var replay=JsonNode.Parse(seen.Reply)!.AsObject();replay["idempotentReplay"]=true;
                    return Reply(replay,seen.Status);
                }
                // The deadline rules run first, as at the justice reads, so a quote read a moment ago and this check see the same claim.
                if(kind is "pay" or "payAll" or "dispute" or "finePay" or "finesPay")NativeJustice.Sweep(account,now);
                var c=new Context(account,source.Names,now,NativeNotoriety.Played(account),accountId,source.Journal,state,source.PaymentMission){PowerServed=source.PowerServed,PowerRanks=source.PowerRanks,PermitCatalogue=source.PermitCatalogue};
                var seq=bus?.Position(accountId)??"e0:0";
                var data=kind switch
                {
                    "pay"=>PayClaim(c,claimId,input),"dispute"=>DisputeClaim(c,claimId,input),"payAll"=>PayAll(c,input),
                    "finePay"=>PayFines(c,segments[2],input),"finesPay"=>PayFines(c,null,input),
                    "bankOpen"=>BankOpen(c,input),"bankDeposit"=>BankMove(c,segments[2],input,true),"bankWithdraw"=>BankMove(c,segments[2],input,false),
                    "brokerBurn"=>BrokerBurn(c),
                    "colonyRename"=>ColonyRename(c,segments[2],input,source.Colonisation!),
                    "colonyClaim"=>source.Colonisation!.SubmitTerminalClaim(account,input),
                    "permitBuy"=>PermitBuy(c,segments[1],input),"permitCancel"=>PermitCancel(c,segments[1]),
                    "powerplayPledge"=>PowerplayAction(c,input,leave:false),"powerplayLeave"=>PowerplayAction(c,input,leave:true),
                    "loanQuote"=>LoanQuote(c,input),"loanTake"=>LoanTake(c,input),"loanPayQuote"=>LoanPayQuote(c,segments[2],input),"loanPay"=>LoanPay(c,segments[2],input),
                    _=>CarrierAction(kind,segments,input,account,services!,now),
                };
                var reply=new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(now),["seq"]=seq},["data"]=data};
                if(Stateless(kind))return Reply(reply);
                (account.NativeTerminal??=new()).Remember(new NativeIdempotencyRecord{Key=key,Hash=hash,Status=200,Reply=Stored(reply),Utc=now});
                account.NativeTerminal.Idempotency.RemoveAll(row=>now-row.Utc>NativeTerminalLedger.KeepSeconds);
                return Reply(reply);
            }
            // A colony rename runs in the colony transaction: the source refreshes the colony sites and announces the system after the commit.
            return await (carrier?source.CarrierAsync((state,_,services)=>Run(state,services))
                :colony?source.ColonyAsync((state,_)=>Run(state,null)):source.UpdateAsync(state=>Run(state,null))).ConfigureAwait(false);
        }
        catch(TerminalRequestException error){return Error(error.Status,error.Code,error.Message,error.Details);}
        catch(NativeDataException error)when(kind=="colonyClaim"&&error.Status is 400 or 404 or 409)
        {return Error(error.Status,"claim_refused",error.Message);}
        catch(NativeCarrierRouteException error){return CarrierFailure(error.Code,error.Message,error.Status,error.Details);}
        catch(NativeCarrierOrderException error){return CarrierFailure(error.Code,error.Message,error.Status,error.Details);}
        catch(NativeCarrierContractException error){return ContractFailure(error);}
        catch(NativeDataException error)when(error.Status==401){return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));}
        catch(JusticeActionException error)
        {
            var details=error.Details is null?null:new JsonObject(error.Details.Select(pair=>KeyValuePair.Create(pair.Key,(JsonNode?)JsonValue.Create(pair.Value))));
            // The shared rules speak English for the chat; the terminal shows Russian (the shortfall reads the details).
            var message=error.Code=="insufficient_credits"&&error.Details?.GetValueOrDefault("shortfall") is >0 and var shortfall
                ?Tr("Не хватает ","Short by ")+TerminalViews.Credits(shortfall)+" cr.":Ru(error.Code,error.Message);
            return Error(error.Status,error.Code,message,details);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Error(423,"state_busy",Tr("Сервер занят, повторите.","Server busy, retry."),retryAfterMs:500);}
        catch(BankActionException error)
        {
            var details=error.Details is null?null:new JsonObject(error.Details.Select(pair=>KeyValuePair.Create(pair.Key,(JsonNode?)JsonValue.Create(pair.Value))));
            return Error(error.Status,error.Code,error.Message,details);
        }
        catch(NativeDataException error){return Error(error.Status is >=400 and <600?error.Status:409,"action_unavailable",error.Message);}
    }

    /// <summary>
    /// The reply kept for an idempotent replay. A reply over the record's bound (a pay-all of many claims) is stored compact: the claims as ids,
    /// the rest unchanged (<c>compact: true</c>), so the stored ledger always validates at the next load.
    /// </summary>
    internal static string Stored(JsonObject reply)
    {
        var text=reply.ToJsonString(TerminalViews.Json);
        if(text.Length<=NativeTerminalLedger.MaximumReplyChars)return text;
        var compact=reply.DeepClone().AsObject();var data=compact["data"]!.AsObject();
        // A route of many hops: the replay says only "done"; the terminal re-reads the route (carrier.route.changed, its next read).
        if(data.ContainsKey("route"))
        {
            compact["data"]=new JsonObject{["compact"]=true};
            return compact.ToJsonString(TerminalViews.Json);
        }
        foreach(var name in new[]{"claims","claim"})
            if(data[name] is JsonArray items)data[name]=new JsonArray(items.Select(item=>(JsonNode)new JsonObject{["id"]=item?["id"]?.DeepClone()}).ToArray());
            else if(data[name] is JsonObject item)data[name]=new JsonObject{["id"]=item["id"]?.DeepClone()};
        data["compact"]=true;
        text=compact.ToJsonString(TerminalViews.Json);
        if(text.Length<=NativeTerminalLedger.MaximumReplyChars)return text;
        compact["data"]=new JsonObject{["compact"]=true,["charged"]=data["charged"]?.DeepClone(),["balanceAfter"]=data["balanceAfter"]?.DeepClone()};
        return compact.ToJsonString(TerminalViews.Json);
    }

    /// <summary>
    /// Pledge (body {powerId}) or leave from the terminal (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D3): the same rules as the game route
    /// (NativePowerplayPledge); the game sees the change at its next commander/reputation read. A refusal is 409 <c>powerplay_refused</c> with the reason
    /// and the lock's end; nothing is stored.
    /// </summary>
    private static JsonObject PowerplayAction(Context c,JsonObject input,bool leave)
    {
        var served=c.PowerServed!;var policy=NativePowerplayPolicy.Current;
        NativePowerplayPledge.Result result;
        if(leave)result=NativePowerplayPledge.Leave(c.Account,c.Now,served,policy,"terminal");
        else
        {
            if(!uint.TryParse(Text(input,"powerId"),NumberStyles.None,CultureInfo.InvariantCulture,out var power))
                throw new TerminalRequestException(400,"bad_request",Tr("Нужен powerId.","powerId is required."));
            result=NativePowerplayPledge.Pledge(c.Account,power,c.Now,served,policy,"terminal");
            if(c.Account.NativePowerplay.PowerId!=0)NativePowerplayAssignments.Refresh(c.Account,c.Now);
        }
        var ledger=c.Account.NativePowerplay;var locked=NativePowerplayPledge.LockedUntil(ledger,policy);
        if(result.Outcome==NativePowerplayPledge.Outcome.Refused)
            throw new TerminalRequestException(409,"powerplay_refused",result.Reason=="locked"
                ?Tr("Присяга пока недоступна: действует пауза после выхода или перехода.","Pledging is not available yet: the pause after leaving or defecting is running.")
                :Tr("Этой силе присягнуть нельзя.","You cannot pledge to this Power."),
                new JsonObject{["reason"]=result.Reason,["lockedUntilUtc"]=locked>c.Now?TerminalViews.Utc(locked):null});
        var summary=NativePowerplayPledge.Summary(ledger,c.Now,result.Outcome.ToString().ToLowerInvariant());
        summary["lockedUntilUtc"]=locked>c.Now?TerminalViews.Utc(locked):null;
        summary["rank"]=NativePowerplayRanks.Served(c.Account,served,c.PowerRanks);
        return summary;
    }

    private static string? Text(JsonObject input,string name)=>input[name] is JsonValue value&&value.TryGetValue<string>(out var text)?text
        :input[name] is JsonValue number&&number.TryGetValue<ulong>(out var id)?id.ToString(CultureInfo.InvariantCulture):null;
    private static long? Number(JsonObject input,string name)=>input[name] is JsonValue value&&value.TryGetValue<long>(out var number)?number:null;
    private static NativeClaim FindClaim(Context c,ulong id)=>(c.Account.NativeJustice?.Claims??[]).FirstOrDefault(claim=>claim.Id==id)
        ??throw new TerminalRequestException(404,"claim_not_found",Tr("Иск не найден.","Claim not found."));
    /// <summary>The seqs the settle step will give this transaction's wallet rows (they are numbered in order from the ledger's sequence).</summary>
    private static JsonArray Seqs(Context c,IReadOnlyList<int> indexes)
    {
        var start=c.Account.NativeWallet?.Sequence??0;
        return new JsonArray(indexes.Select(index=>(JsonNode)JsonValue.Create(TerminalViews.Id(start+(ulong)index+1))!).ToArray());
    }

    private JsonObject PayClaim(Context c,ulong id,JsonObject input)
    {
        var mode=Text(input,"mode")??"";
        if(mode is not(NativeJusticeActions.Damages or NativeJusticeActions.Lawyer))throw new TerminalRequestException(400,"mode_unsupported",Tr("Такой способ оплаты не поддерживается.","This payment method is not supported."));
        var claim=FindClaim(c,id);
        if(Blocked(c,claim,mode) is var (code,reason))throw new TerminalRequestException(409,code,reason);
        var total=NativeJusticeActions.QuoteFor(claim,mode,c.Docked).Total;
        VerifyQuote(c,claim,mode,Text(input,"quoteId"),Number(input,"expectedTotal"),total,()=>PayAction(c,claim,mode));
        var before=NativeNotoriety.Effective(c.Account);
        var queued=NativeJusticeActions.Queue(c.Account,[claim],mode,c.Now,TerminalSource);
        var reply=QueuedReply(c,mode,[claim],queued);
        reply["claim"]=TerminalViews.ClaimItem(claim,c.Played,c.Account.NativeJustice,c.Names);
        reply["notoriety"]=new JsonObject{["before"]=before,["after"]=Math.Max(0,before-queued.Items[0].Quote.NotorietyReduction)};
        return reply;
    }
    /// <summary>The wire source of a queued claim payment (NativeJusticePayment.Source).</summary>
    private const string TerminalSource="terminal";
    /// <summary>
    /// The reply of a queued claim payment (rs93): nothing is charged yet (<c>queued: true</c>, no <c>charged</c>), the money moves at the next
    /// main-menu call (NativeJusticeActions.Settle; credits never change in flight, TEST-CHEATS.md "Why credits wait").
    /// </summary>
    private static JsonObject QueuedReply(Context c,string mode,IReadOnlyList<NativeClaim> claims,NativeJusticeActions.QueuedPayments queued)=>new()
    {
        ["mode"]=mode,["queued"]=true,["settles"]="dock",["total"]=queued.Total,["credits"]=c.Account.Commander.Credits,["available"]=queued.Available,
        ["text"]=(claims.Count==1?Tr("Оплата иска #","Payment of claim #")+claims[0].Id:Tr("Оплата исков (","Payment of claims (")+claims.Count+")")+Tr(" поставлена в очередь: "," queued: ")
            +TerminalViews.Credits(queued.Total)+Tr(" cr спишутся при следующей стыковке или скане навигационного маяка (или в главном меню)."," cr will be charged at your next docking or nav beacon scan (or at the main menu)."),
        ["walletSeq"]=new JsonArray(),["summons"]=null,
    };
    private static JsonObject PayAll(Context c,JsonObject input)
    {
        var mode=Text(input,"mode")??NativeJusticeActions.Damages;
        if(mode!=NativeJusticeActions.Damages)throw new TerminalRequestException(400,"mode_unsupported",Tr("Оплатить всё можно только по сумме ущерба.","Pay all works only with damages."));
        var claimant=Text(input,"claimant");
        var ledger=NativeJusticeActions.Ledger(c.Account);
        var claims=ledger.Claims.Where(claim=>NativeJusticeActions.Owed(claim)>0&&!NativeJustice.Queued(ledger,claim.Id)&&(claimant is null||TerminalViews.Id(claim.ClaimantId)==claimant))
            .OrderBy(claim=>claim.Id).ToList();
        if(claims.Count==0)throw new TerminalRequestException(409,"nothing_owed",Tr("Открытых исков нет.","No open claims."));
        var total=claims.Aggregate(0L,(sum,claim)=>sum+NativeJusticeActions.QuoteFor(claim,mode,c.Docked).Total);
        if(Number(input,"expectedTotal") is not {} expected||expected!=total)
            throw new TerminalRequestException(409,"quote_changed",Tr("Сумма изменилась: подтвердите ещё раз.","The amount changed: confirm again."),new JsonObject{["quote"]=new JsonObject{["mode"]=mode,["total"]=total,["claims"]=claims.Count}});
        var queued=NativeJusticeActions.Queue(c.Account,claims,mode,c.Now,TerminalSource);
        var reply=QueuedReply(c,mode,claims,queued);
        reply["claims"]=new JsonArray(claims.Select(claim=>(JsonNode)TerminalViews.ClaimItem(claim,c.Played,c.Account.NativeJustice,c.Names)).ToArray());
        return reply;
    }
    private JsonObject DisputeClaim(Context c,ulong id,JsonObject input)
    {
        var claim=FindClaim(c,id);
        var rule=NativeJusticeActions.Dispute(c.Account.NativeJustice,claim,c.Played);
        if(!rule.Available)
            throw new TerminalRequestException(409,rule.ReasonCode is "claim_not_open" or "dispute_used"?rule.ReasonCode:"action_unavailable",Ru(rule.ReasonCode,rule.Reason),
                new JsonObject{["reasonCode"]=rule.ReasonCode,["reason"]=Ru(rule.ReasonCode,rule.Reason)});
        VerifyQuote(c,claim,"dispute",Text(input,"quoteId"),null,rule.After,()=>DisputeAction(c,claim));
        var applied=NativeJusticeActions.ApplyDispute(c.Account,claim,c.Played,c.Now);
        return new JsonObject{["claim"]=TerminalViews.ClaimItem(claim,c.Played,c.Account.NativeJustice,c.Names),["before"]=applied.Before,["after"]=applied.After,["waived"]=applied.Waived,["rule"]=RuRule(claim)};
    }
}
