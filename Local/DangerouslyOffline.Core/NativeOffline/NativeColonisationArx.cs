using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The architect's ARX-priced option (docs/COLONISATION-ARX-STATION.md): the staged catalogue's Dodec category carries skuCost 50,000 and freeBuildSku
/// FORC_FDEV_V_DODEC_BUILD_1000, the client lists it as a "Deployment Token" for 50,000 ARX and buys it with
/// PUT colonisation/constructioneffort/purchase?sku=&lt;freeBuildSku&gt; (static evidence, client 334925: popup 0x4857A40, buy 0x47C7FC0, query builder
/// 0x3413BC0, request built by ColonyConstructionModal 0x477D0A0, reply 0x47AE260). Here the token is bought from the local ARX ledger
/// (<see cref="NativeArxLedger.TotalBalance"/>, never real money) and kept on the colonisation ledger; an unused token completes, at once, one construction of
/// its category through the normal completion (<see cref="ProvideAll"/>, the path of the last delivery and of "/colony fill"): the open primary hub of a
/// template of the category when bought, or when the beacon of such a hub is launched later. It is sold only while such a claim is open (claimed or deployed).
/// <para>POLICY (owner 2026-11-17: the ARX option skips the construction and places the station at once): the official token is used from the construction
/// site's "Use Free Deployment" button, whose request and token-count source were not identified; the immediate completion replaces that step. One unused
/// token per SKU at a time; a used token may be bought again. The price is the catalogue's skuCost, never a client value.</para>
/// </summary>
internal sealed partial class NativeColonisationServices
{
    /// <summary>The client's refusal texts of a purchase (any non-2xx shows its server-error dialog, 0x47AE260; the message is for the log and the terminal).</summary>
    internal const string InsufficientBalance="InsufficientBalance",TokenHeld="TokenHeld",TokenLedgerFull="TokenLedgerFull",NoMatchingClaim="NoMatchingClaim";

    /// <summary>
    /// constructioneffort/purchase with a sku that is an ARX offer of the staged catalogue. A request repeated within <see cref="ReplaySeconds"/> of the
    /// purchase of the same SKU is answered the same, without a second charge. Refusals change nothing: an unknown SKU (409, contract logged), a held unused
    /// token of that SKU (409), no open claim of a template of the offer (409 NoMatchingClaim), a short balance (402), a full token list (409). Success: the charge, the token, its immediate use when a matching hub is open,
    /// and the balance reply in both shapes the client's readers take (<see cref="Balance"/>) with purchases {sku:1} (the store order's form).
    /// </summary>
    private NativeDataReply PurchaseToken(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        // INFERRED: the builder (0x3413BC0) appends "&sku=" to the URL parameters; a form body naming it is read only when the query has none.
        var sku=query.GetValueOrDefault("sku")??FormField(body,"sku")??"";
        if(!NativeStoreServices.ValidSku(sku)||Data()?.Offers.FirstOrDefault(offer=>offer.Sku==sku) is not {} offer)throw RefusePurchase(method,query,body);
        // Method code 3, the code of shipyard/livery/order, which the client sends as PUT; POST is accepted too.
        Writing(method);
        var ledger=account.NativeColonisation;var arx=account.NativeArx;
        var now=Clock();
        var before=arx.TotalBalance;
        void Log(string level,string name,string message,string? reason=null,NativeColonyToken? token=null)=>
            OfflineDiagnostics.Current?.Write(level,"business.colonisation",name,message,new Dictionary<string,string?>
            {
                ["sku"]=sku,["cost"]=Number(offer.Cost),["reason"]=reason,["arxBefore"]=Number(before),["arxAfter"]=Number(arx.TotalBalance),
                ["usedMarket"]=token?.UsedMarket is {} used?Number(used):null,["usedTemplate"]=token?.UsedTemplate,
            });
        NativeDataReply Refuse(int status,string reason,string code)
        {
            Log("warning","colonisation.purchase.refused","An ARX deployment token purchase was refused; nothing changed.",reason);
            return NativeDataReply.Json(new JsonObject{["message"]=code},status);
        }
        var tokens=ledger.Tokens.Where(token=>token?.Valid()==true&&token.Sku==sku).ToArray();
        if(tokens.LastOrDefault() is {} last&&now-last.BoughtUnix is >=0 and <=ReplaySeconds)
        {
            Log("info","colonisation.purchase.replay","A deployment token purchase was repeated; answered again without a second charge.",token:last);
            return TokenReply(sku,arx.TotalBalance,0);
        }
        if(tokens.Any(token=>token.Unused))return Refuse(409,"held",TokenHeld);
        // POLICY (coordinator 2026-11-17): never charge for a token nothing can use now. The commander's open primary claim (beacon launched or not yet,
        // within its deadline) must be of a template of this offer; otherwise refused and nothing is charged or stored.
        if(ledger.Open is not {} open||!offer.Templates.Contains(open.TemplateId)||Overdue(open,now))return Refuse(409,"no-claim",NoMatchingClaim);
        if(arx.TotalBalance<offer.Cost)return Refuse(402,"balance",InsufficientBalance);
        // Room for the token: the oldest used tokens make way (a record only); unused ones are never dropped.
        while(ledger.Tokens.Count>=NativeColonisationLedger.MaximumTokens&&ledger.Tokens.FindIndex(token=>token?.Valid()!=true||!token.Unused) is var spent and >=0)
            ledger.Tokens.RemoveAt(spent);
        if(ledger.Tokens.Count>=NativeColonisationLedger.MaximumTokens)return Refuse(409,"ledger-full",TokenLedgerFull);
        var bought=new NativeColonyToken{Sku=sku,Cost=offer.Cost,BoughtUnix=now};
        arx.TotalBalance-=offer.Cost;
        ledger.Tokens.Add(bought);
        RedeemTokens(account,now);
        Log("info","colonisation.purchase.token",bought.Unused
            ?"A deployment token was bought with local ARX; it completes the next matching construction."
            :"A deployment token was bought with local ARX and completed a construction at once.",token:bought);
        return TokenReply(sku,arx.TotalBalance,offer.Cost);
    }

    /// <summary>The value of <paramref name="name"/> in a short form-encoded text body (name=value&amp;...), else null.</summary>
    private static string? FormField(byte[] body,string name)
    {
        if(body.Length is 0 or >1024)return null;
        foreach(var pair in System.Text.Encoding.UTF8.GetString(body).Split('&'))
            if(pair.StartsWith(name+"=",StringComparison.Ordinal))
                try{return Uri.UnescapeDataString(pair[(name.Length+1)..].Replace('+',' '));}
                catch(UriFormatException){return null;}
        return null;
    }

    private static NativeDataReply TokenReply(string sku,int remaining,int consumed)
    {
        var reply=Balance(remaining,consumed);
        reply["purchases"]=new JsonObject{[sku]=1};
        return NativeDataReply.Json(reply);
    }

    /// <summary>
    /// Every unused token completes one open construction of its offer's templates, oldest token first: the commander's open primary hub once its beacon is
    /// launched (deployed, within its deadline), else the oldest unfinished secondary construction of such a template (none today: starports are not served as
    /// secondary constructions, <see cref="Supported"/>). The completion is <see cref="ProvideAll"/>; the token records the market and template. A token whose
    /// SKU the staged catalogue no longer offers waits.
    /// </summary>
    private void RedeemTokens(AccountState account,long now)
    {
        var ledger=account.NativeColonisation;
        if(ledger.Tokens.Count==0||Data() is not {Offers.Count:>0} catalogue)return;
        foreach(var token in ledger.Tokens.Where(token=>token?.Valid()==true&&token.Unused).ToArray())
        {
            if(catalogue.Offers.FirstOrDefault(offer=>offer.Sku==token.Sku) is not {} offer)continue;
            NativeColonyClaim claim;NativeColonyFacility? facility=null;
            if(ledger.Open is {State:NativeColonyClaim.Deployed,Depot.CreatedUnix:>0} hub&&offer.Templates.Contains(hub.TemplateId)&&!Overdue(hub,now))claim=hub;
            else
            {
                var site=ledger.Claims.Where(owner=>owner?.Valid()==true&&owner.Established)
                    .SelectMany(owner=>owner.Facilities.Where(item=>!item.IsBuilt&&offer.Templates.Contains(item.TemplateId)).Select(item=>(Claim:owner,Facility:item)))
                    .OrderBy(entry=>entry.Facility.CreatedUnix).FirstOrDefault();
                if(site.Facility is null)continue;
                (claim,facility)=site;
            }
            var depot=facility?.Depot??claim.Depot!;
            ProvideAll(claim,facility,now);
            token.UsedUnix=now;token.UsedMarket=depot.MarketId;token.UsedTemplate=facility?.TemplateId??claim.TemplateId;
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.token.used",
                "A deployment token completed a construction; the finished station replaces it like after the last delivery.",
                new Dictionary<string,string?>{["sku"]=token.Sku,["target"]=Number(claim.SystemAddress),["market"]=Number(depot.MarketId),
                    ["template"]=token.UsedTemplate,["secondary"]=facility is null?"false":"true"});
        }
    }
}
