using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The system permits that are neither rank nor achievement permits, sold for credits from the commander terminal, and the faction-reputation permits
/// granted at Allied (docs/PERMITS.md). A permit stays closed (absent from <see cref="NativeProfileLedger.SystemPermits"/>, the savegame's
/// systemHyperspacePermits) until it is granted.
/// <para>Purchases follow the queued-payment rule of the terminal (<see cref="NativeFinePayments"/>): <see cref="Queue"/> checks and holds the price
/// (<see cref="NativeJusticeActions.Available"/> counts <see cref="Held"/>), <see cref="Settle"/> charges and grants at a data call made from the main
/// menu, in that call's transaction; nothing moves in flight (the game compares its own balance with the server's). The client sees a new permit at
/// its next commander/savegame read.</para>
/// </summary>
internal static class NativePermitShop
{
    internal const string PriceVariable="EDO_PERMIT_PRICE_PERCENT";
    internal const string WalletSource="permit.buy",TerminalSource="terminal";
    internal const int DefaultPercent=100,MinimumPercent=10,MaximumPercent=1000,MaximumQueued=8,MaximumOwned=128;
    internal const string Frontier="frontier",Lockdown="lockdown",Landmark="landmark",Region="region";

    /// <summary>The price of each tier at 100 % (decisions D60, D62; docs/PERMITS.md "Prices"). The single price table.</summary>
    internal static readonly IReadOnlyDictionary<string,long> TierPrices=new Dictionary<string,long>(StringComparer.Ordinal)
        {[Frontier]=10_000_000,[Lockdown]=25_000_000,[Landmark]=50_000_000,[Region]=100_000_000};

    /// <summary>One permit for sale (class c). Ids and names: EVIDENCE, the official resources/permits and the client's permit_*_name texts.</summary>
    internal sealed record Offer(uint Id,string Name,string NameRu,string Tier);

    /// <summary>
    /// Every class c permit (docs/PERMITS.md): uninhabited systems the official game never opens, and the region permits (tier <see cref="Region"/>,
    /// savegame regionHyperspacePermits; owner 2026-11-28: the game opens them, an unkeyed system there is the client's own generation).
    /// </summary>
    internal static readonly IReadOnlyList<Offer> Offers=[..SystemOffers(),..RegionOffers()];
    private static IEnumerable<Offer> RegionOffers()=>
        new (uint Id,string Name)[]{(1001,"Dynasty1"),(1002,"Dynasty3"),(1003,"Dynasty4"),(1004,"Dynasty5"),(1006,"BLEIA1"),(1007,"BLEIA2"),(1008,"BLEIA3"),
            (1009,"BLEIA4"),(1010,"BLEIA5"),(1011,"DRYMAN"),(1012,"FROADIK"),(1013,"HYPONIA"),(1014,"IC4673"),(1016,"NGC2286"),(1017,"NGC3603"),
            (1018,"BOVOMIT"),(1019,"PRAEI1"),(1020,"PRAEI2"),(1022,"PRAEI4"),(1023,"PRAEI5"),(1024,"PRAEI6"),(1025,"Regor"),(1027,"SIDGOIR"),
            (1028,"TGE1"),(1029,"TGE2"),(1030,"TGE3")}
        .Select(row=>new Offer(row.Id,"Region "+row.Name,"Регион "+row.Name,Region)); // lang-ok: data (the offer's Russian name)
    internal static bool IsRegion(uint id)=>FindOffer(id) is {Tier:Region};
    private static Offer[] SystemOffers()=>
    [
        new(25,"Polaris","Polaris",Landmark),
        new(26,"Witch's Reach","Witch's Reach",Landmark),
        new(55,"Security permit","Пропуск в зону безопасности",Lockdown), // lang-ok: data (the offer's Russian name)
        new(56,"System Blocked permit","Пропуск в закрытую зону",Lockdown), // lang-ok: data (the offer's Russian name)
        new(33,"HIP 54530","HIP 54530",Frontier),new(34,"HIP 51073","HIP 51073",Frontier),new(36,"LHS 2921","LHS 2921",Frontier),
        new(37,"LHS 3091","LHS 3091",Frontier),new(38,"LHS 2894","LHS 2894",Frontier),new(39,"HR 4413","HR 4413",Frontier),
        new(40,"Bellica","Bellica",Frontier),new(41,"HIP 10332","HIP 10332",Frontier),new(42,"HIP 104941","HIP 104941",Frontier),
        new(43,"Ross 354","Ross 354",Frontier),new(44,"HIP 22182","HIP 22182",Frontier),new(45,"Wolf 262","Wolf 262",Frontier),
        new(46,"HIP 39425","HIP 39425",Frontier),new(47,"4 Sextantis","4 Sextantis",Frontier),new(48,"CD-44 1695","CD-44 1695",Frontier),
        new(49,"Alpha Hydri","Alpha Hydri",Frontier),new(50,"Mingfu","Mingfu",Frontier),new(51,"Mbooni","Mbooni",Frontier),
    ];

    /// <summary>
    /// A faction-reputation permit (class b-rep): granted when the commander's reputation with any of <see cref="Factions"/> (exact names of the pack
    /// faction index) or with <see cref="Superpower"/> is in the Allied band. Issuers: SOURCED (the community permit list); the client's own
    /// mission_*_permit texts tie each permit to a faction mission, which this rule stands in for (decision D61).
    /// </summary>
    internal sealed record ReputationRule(uint Id,string Name,IReadOnlyList<string> Factions,ulong Superpower=0);

    internal static readonly IReadOnlyList<ReputationRule> ReputationRules=
    [
        new(7,"LTT 198",["LTT 198 Order","Torval Mining Ltd"]),
        new(9,"van Maanen's Star",["Sublime Order of van Maanen's Star"]),
        new(10,"Nastrond",["Defence Party of Nastrond"]),
        new(14,"Terra Mater",["Brotherhood of Terra Mater"]),
        new(15,"Jotun",["Dukes of Jotun"]),
        new(17,"Peregrina",["Peregrina Aristocrats"]),
        new(18,"Pi Mensae",["Pi Mensae Brotherhood"]),
        new(20,"Crom",["Crom Silver Boys"]),
        new(21,"Tiliala",["Conservatives of Tiliala"]),
        new(24,"Hodack",["Hodack Prison Colony"]),
        new(27,"Sirius",["Sirius Corporation"]),
        new(28,"Alioth",[],FactionIdentity.Alliance),
        new(29,"Isinor",["Chapter of Isinor"]),
        new(31,"Luyten 347-14",["Luyten 347-14 Prison Colony"]),
    ];

    /// <summary>A permit that is never sold, with its class and the rule that grants it (shown by the terminal; the reason of a refused purchase).</summary>
    internal sealed record Closed(uint Id,string Name,string Class,string Rule,string RuleRu);

    /// <summary>The class a / b system permits (rank, reputation, story; docs/PERMITS.md), in id order.</summary>
    internal static IReadOnlyList<Closed> NotForSale{get;}=BuildClosed();

    private static IReadOnlyList<Closed> BuildClosed()
    {
        var rows=new List<Closed>();
        foreach(var rule in NativeRankRewards.Permits)
        {
            var navy=rule.Ladders.Count==1&&rule.Ladders[0] is "federation" or "empire";
            var ladder=rule.Ladders.Count==1?rule.Ladders[0]:"pilot";
            rows.Add(new(rule.Id,rule.Name,navy?"rank":"achievement",
                navy?(ladder=="federation"?"Federal Navy rank ":"Imperial Navy rank ")+rule.Rank.ToString(CultureInfo.InvariantCulture):"Elite in a Pilots' Federation rank",
                navy?(ladder=="federation"?"Ранг во флоте Федерации ":"Ранг во флоте Империи ")+rule.Rank.ToString(CultureInfo.InvariantCulture):"Элита в любом ранге Федерации пилотов")); // lang-ok: data (the rule's Russian text)
        }
        foreach(var rule in ReputationRules)
            rows.Add(new(rule.Id,rule.Name,"reputation",
                "Allied with "+(rule.Superpower==FactionIdentity.Alliance?"the Alliance":string.Join(" or ",rule.Factions)),
                "Союзник: "+(rule.Superpower==FactionIdentity.Alliance?"Альянс":string.Join(" или ",rule.Factions)))); // lang-ok: data (the rule's Russian text)
        foreach(var story in StoryPermits)
            rows.Add(new(story.Id,story.Name,"story","Story: with Elite once its system has an official key","Сюжет: с Элитой, когда у системы есть официальный ключ")); // lang-ok: data
        rows.Add(new(CqcHomeWorld,"CQC Home World","achievement","Elite in any Pilots' Federation rank","Элита в любом ранге Федерации пилотов")); // lang-ok: data
        rows.Add(new(61,"Pilots' Federation District","achievement","New commanders only","Только для новых командиров")); // lang-ok: data
        return rows.OrderBy(row=>row.Id).ToArray();
    }

    /// <summary>Story permits (class b-story): granted with Elite only when every system the served catalogue lists for them has an official key.</summary>
    internal static IReadOnlyList<(uint Id,string Name)> StoryPermits=>[(32,"LFT 509"),(60,"HIP 22460"),(65,"HIP 87621")];   // a getter: NotForSale (built earlier in the type initializer) reads it
    internal const uint CqcHomeWorld=53;

    internal static Offer? FindOffer(uint id)=>Offers.FirstOrDefault(offer=>offer.Id==id);
    internal static Closed? FindClosed(uint id)=>NotForSale.FirstOrDefault(row=>row.Id==id);

    // ---------------- price ----------------

    private static readonly Lazy<int> environmentPercent=new(()=>ParsePercent(Environment.GetEnvironmentVariable(PriceVariable)));
    private static readonly AsyncLocal<int?> overriddenPercent=new();
    /// <summary>The price scale in force: EDO_PERMIT_PRICE_PERCENT (10..1000, read once), else 100.</summary>
    internal static int Percent=>overriddenPercent.Value??environmentPercent.Value;
    /// <summary>Tests: the price scale for the current async flow.</summary>
    internal static IDisposable OverridePercent(int percent)
    {
        var before=overriddenPercent.Value;overriddenPercent.Value=percent;
        return new Restore(()=>overriddenPercent.Value=before);
    }
    private sealed class Restore(Action undo):IDisposable{public void Dispose()=>undo();}
    internal static int ParsePercent(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return DefaultPercent;
        if(int.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is >=MinimumPercent and <=MaximumPercent)return value;
        OfflineDiagnostics.Current?.Write("warning","data.authority","permit.price.invalid","Invalid permit price scale ignored (100 % applies).",
            new Dictionary<string,string?>{["variable"]=PriceVariable});
        return DefaultPercent;
    }
    internal static long Price(Offer offer)=>checked(TierPrices[offer.Tier]*Percent/100);

    // ---------------- the served catalogue ----------------

    private static readonly object cacheGate=new();
    private static string? cachedDocument;private static IReadOnlyDictionary<uint,int> cachedCatalogue=new Dictionary<uint,int>();
    /// <summary>
    /// The permit ids of a served resources/permits document with the number of systems each lists; empty for no document or an unreadable one.
    /// Only a permit the client locks (at least one system) can be sold.
    /// </summary>
    internal static IReadOnlyDictionary<uint,int> Catalogue(string? document)
    {
        if(document is null)return new Dictionary<uint,int>();
        lock(cacheGate)if(ReferenceEquals(document,cachedDocument))return cachedCatalogue;
        var found=new Dictionary<uint,int>();
        try
        {
            using var json=JsonDocument.Parse(document);
            if(json.RootElement.TryGetProperty("permits",out var permits)&&permits.ValueKind==JsonValueKind.Object)
                foreach(var permit in permits.EnumerateObject())
                    if(permit.Value.ValueKind==JsonValueKind.Object&&permit.Value.TryGetProperty("id",out var id)&&id.TryGetUInt32(out var value)
                        &&permit.Value.TryGetProperty("systems",out var systems)&&systems.ValueKind==JsonValueKind.Array)
                        found[value]=systems.GetArrayLength();
        }
        catch(JsonException){found.Clear();}
        lock(cacheGate){cachedDocument=document;cachedCatalogue=found;}
        return found;
    }
    internal static bool Served(IReadOnlyDictionary<uint,int> catalogue,uint id)=>catalogue.TryGetValue(id,out var systems)&&systems>0;

    // ---------------- state ----------------

    internal static bool Owns(AccountState account,uint id)=>(IsRegion(id)?account.NativeProfile.RegionPermits:account.NativeProfile.SystemPermits).Contains(id);
    /// <summary>Adds the permit to the savegame list of its kind (systemHyperspacePermits or regionHyperspacePermits); false when already held.</summary>
    internal static bool Add(AccountState account,uint id)
    {
        var list=IsRegion(id)?account.NativeProfile.RegionPermits:account.NativeProfile.SystemPermits;
        if(list.Contains(id))return false;
        list.Add(id);return true;
    }
    internal static NativePermitPurchase? Queued(AccountState account,uint id)=>account.NativePermits?.Pending.FirstOrDefault(item=>item.Id==id);
    /// <summary>The credits the queued purchases hold (counted by <see cref="NativeJusticeActions.Available"/>).</summary>
    internal static long Held(AccountState account)=>(account.NativePermits?.Pending??[]).Aggregate(0L,(sum,item)=>checked(sum+item.Price));

    /// <summary>Why <paramref name="id"/> cannot be bought now (code and English reason), or null.</summary>
    internal static (int Status,string Code,string Reason)? Unavailable(AccountState account,uint id,IReadOnlyDictionary<uint,int> catalogue)
    {
        if(FindOffer(id) is null)
            return FindClosed(id) is {} closed?(409,"permit_not_for_sale",closed.Name+" is not for sale: "+closed.Rule):(404,"not_found","no such permit for sale");
        if(!Served(catalogue,id))return (404,"not_found","this server does not lock that system");
        if(account.NativeSave is null)return (409,"action_unavailable","no local commander");
        if(Owns(account,id))return (409,"permit_owned","you already hold this permit");
        if(Queued(account,id) is not null)return (409,"permit_queued","its purchase is already queued");
        return null;
    }

    /// <summary>
    /// Queues the purchase of <paramref name="id"/> at today's price: the permit must be for sale, served, not held and not queued, and the credits must
    /// cover it together with everything already queued. Moves no credits. Throws <see cref="PermitShopException"/> on a refusal (nothing written).
    /// </summary>
    internal static NativePermitPurchase Queue(AccountState account,uint id,IReadOnlyDictionary<uint,int> catalogue,long now,string source=TerminalSource)
    {
        if(Unavailable(account,id,catalogue) is var (status,code,reason))throw new PermitShopException(status,code,reason);
        var offer=FindOffer(id)!;var price=Price(offer);
        var available=NativeJusticeActions.Available(account);
        if(available<price)throw new PermitShopException(409,"insufficient_credits","not enough credits",new Dictionary<string,long>{["needed"]=price,["have"]=available,["shortfall"]=price-available});
        var ledger=account.NativePermits??=new();
        if(ledger.Pending.Count>=MaximumQueued)throw new PermitShopException(409,"action_unavailable","too many purchases are queued");
        var purchase=new NativePermitPurchase{Id=id,Price=price,QueuedUtc=now,Source=source};
        ledger.Pending.Add(purchase);
        OfflineDiagnostics.Current?.Write("info","business.permits","permit.queued","A permit purchase was queued from the terminal.",Fields(purchase));
        return purchase;
    }

    /// <summary>Drops a queued purchase before it settles; false when none is queued.</summary>
    internal static bool Cancel(AccountState account,uint id)
    {
        if(account.NativePermits is not {} ledger||ledger.Pending.RemoveAll(item=>item.Id==id)==0)return false;
        OfflineDiagnostics.Current?.Write("info","business.permits","permit.cancelled","A queued permit purchase was cancelled.",
            new Dictionary<string,string?>{["permit"]=id.ToString(CultureInfo.InvariantCulture)});
        return true;
    }

    internal sealed record Settlement(IReadOnlyList<NativePermitPurchase> Granted,IReadOnlyList<(NativePermitPurchase Item,string Code)> Skipped,long Charged,long Balance);

    /// <summary>
    /// The queued purchases, at a data call with no game session selected. The queue is dropped first, so a fault never retries. Each purchase is
    /// charged at its queued price when the commander does not hold the permit by now and the credits cover it; the permit then joins
    /// systemHyperspacePermits and the purchase record. One credit commit, one wallet row per purchase. Null when nothing was queued.
    /// </summary>
    internal static Settlement? Settle(AccountState account,long now)
    {
        if(account.NativePermits is not {Pending.Count:>0} ledger)return null;
        var queue=ledger.Pending.ToList();ledger.Pending.Clear();
        if(account.NativeSave is null)return new([],queue.Select(item=>(item,"no_commander")).ToList(),0,0);
        var save=NativeStationModel.Current(account);var credits=save.Snapshot.Credits;
        var granted=new List<NativePermitPurchase>();var skipped=new List<(NativePermitPurchase,string)>();
        foreach(var item in queue)
        {
            // An id that is not for sale (taken out of the shop since it was queued, or an edited state file) is never charged nor granted.
            if(FindOffer(item.Id) is null){skipped.Add((item,"not_for_sale"));continue;}
            if(Owns(account,item.Id)){skipped.Add((item,"permit_owned"));continue;}
            if(credits<item.Price){skipped.Add((item,"insufficient_credits"));continue;}
            credits-=item.Price;granted.Add(item);
            Add(account,item.Id);
            if(!ledger.Owned.Contains(item.Id))ledger.Owned.Add(item.Id);
        }
        if(granted.Count>0)NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        foreach(var item in granted)
        {
            var name=FindOffer(item.Id)?.NameRu??item.Id.ToString(CultureInfo.InvariantCulture);
            NativeWallet.Record(account,-item.Price,NativeWallet.Other,WalletSource,"Покупка пропуска: "+name, // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
                new NativeWalletRef{Type="permit",Id=item.Id.ToString(CultureInfo.InvariantCulture)});
            OfflineDiagnostics.Current?.Write("info","business.permits","permit.bought","A queued permit purchase was charged and granted.",Fields(item));
        }
        foreach(var (item,code) in skipped)
            OfflineDiagnostics.Current?.Write("info","business.permits","permit.skipped","A queued permit purchase was not charged.",
                new Dictionary<string,string?>(Fields(item)){["reason"]=code});
        return new(granted,skipped,save.Snapshot.Credits-credits,credits);
    }

    /// <summary>
    /// Puts every purchased permit back into systemHyperspacePermits (a profile re-import replaces that list; the purchase record is kept apart).
    /// Idempotent; returns the ids added.
    /// </summary>
    internal static IReadOnlyList<uint> RestoreOwned(AccountState account)
    {
        if(account.NativePermits is not {Owned.Count:>0} ledger)return [];
        var added=ledger.Owned.Where(id=>Add(account,id)).ToList();
        if(added.Count>0)OfflineDiagnostics.Current?.Write("info","business.permits","permit.restored","Purchased permits restored to the profile.",
            new Dictionary<string,string?>{["permits"]=string.Join(",",added.Select(id=>id.ToString(CultureInfo.InvariantCulture)))});
        return added;
    }

    /// <summary>
    /// Grants every reputation permit (<see cref="ReputationRules"/>) the commander does not hold while the reputation with one of its factions is in
    /// the Allied band (<see cref="NativeReputationServices.Band"/>). <paramref name="resolve"/> maps an exact faction name to its id (the pack faction
    /// index); an unresolved name counts as not allied and is logged. Never removes a permit. Idempotent; returns the ids added.
    /// </summary>
    internal static IReadOnlyList<uint> GrantReputation(AccountState account,Func<string,ulong?> resolve,string source)
    {
        var added=new List<uint>();var unresolved=new List<string>();
        foreach(var rule in ReputationRules)
        {
            if(Owns(account,rule.Id))continue;
            var allied=rule.Superpower!=0&&Allied(account,rule.Superpower);
            foreach(var name in rule.Factions)
            {
                if(allied)break;
                if(resolve(name) is not {} id){unresolved.Add(name);continue;}
                allied=Allied(account,id);
            }
            if(!allied)continue;
            if(Add(account,rule.Id))added.Add(rule.Id);
        }
        if(added.Count>0)OfflineDiagnostics.Current?.Write("info","business.permits","permit.reputation.granted","Reputation permits granted.",
            new Dictionary<string,string?>{["source"]=source,["permits"]=string.Join(",",added.Select(id=>id.ToString(CultureInfo.InvariantCulture)))});
        // Once per name and process: the pass runs at every main-menu call.
        lock(reportedGate)unresolved.RemoveAll(name=>!reportedUnresolved.Add(name));
        if(unresolved.Count>0)OfflineDiagnostics.Current?.Write("warning","business.permits","permit.reputation.unresolved","Permit issuer factions are not in the faction index.",
            new Dictionary<string,string?>{["factions"]=string.Join("|",unresolved.Distinct(StringComparer.Ordinal))});
        return added;
    }
    /// <summary>
    /// The owner's Elite rule (2026-11-28): a commander with Elite in any Pilots' Federation ladder (<see cref="NativeRankRewards.Elite"/>) holds every
    /// rank, reputation, CQC and sellable permit, system and region alike, and every story permit whose served systems all have an official key
    /// (<paramref name="keyed"/>: NativeSystemKeys.HasOfficial). <paramref name="systems"/> gives a permit's systems in the served catalogue (null:
    /// not defined); only a permit the catalogue defines with systems is granted (the client knows no other id), and it is asked only for a permit
    /// not held yet (the caller parses the catalogue lazily). The Pilots' Federation District (new commanders) and landing permits are never granted.
    /// Never removes a permit (ranks do not fall). Idempotent; returns the ids added.
    /// </summary>
    internal static IReadOnlyList<uint> GrantElite(AccountState account,Func<uint,IReadOnlyList<ulong>?> systems,Func<ulong,bool> keyed,string source)
    {
        if(!NativeRankRewards.Elite(account))return [];
        var added=new List<uint>();
        IEnumerable<uint> plain=NativeRankRewards.Permits.Select(rule=>rule.Id).Concat(ReputationRules.Select(rule=>rule.Id)).Append(CqcHomeWorld)
            .Concat(Offers.Select(offer=>offer.Id));
        foreach(var id in plain)
            if(!Owns(account,id)&&systems(id) is {Count:>0}&&Add(account,id))added.Add(id);
        foreach(var (id,_) in StoryPermits)
            if(!Owns(account,id)&&systems(id) is {Count:>0} listed&&listed.All(keyed)&&Add(account,id))added.Add(id);
        if(added.Count>0)OfflineDiagnostics.Current?.Write("info","business.permits","permit.elite.granted","Elite permits granted.",
            new Dictionary<string,string?>{["source"]=source,["permits"]=string.Join(",",added.Select(id=>id.ToString(CultureInfo.InvariantCulture)))});
        return added;
    }

    /// <summary>The systems each permit of a served resources/permits document lists (empty for no document or an unreadable one).</summary>
    internal static IReadOnlyDictionary<uint,ulong[]> CatalogueSystems(string? document)
    {
        var found=new Dictionary<uint,ulong[]>();
        if(document is null)return found;
        // The staged reference is one string while it is served: parsed once (the main-menu pass asks at every call).
        lock(cacheGate)if(ReferenceEquals(document,cachedSystemsDocument))return cachedSystems;
        try
        {
            using var json=JsonDocument.Parse(document);
            if(json.RootElement.TryGetProperty("permits",out var permits)&&permits.ValueKind==JsonValueKind.Object)
                foreach(var permit in permits.EnumerateObject())
                    if(permit.Value.ValueKind==JsonValueKind.Object&&permit.Value.TryGetProperty("id",out var id)&&id.TryGetUInt32(out var value)
                        &&permit.Value.TryGetProperty("systems",out var systems)&&systems.ValueKind==JsonValueKind.Array)
                        found[value]=systems.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.Number&&item.TryGetUInt64(out _)).Select(item=>item.GetUInt64()).ToArray();
        }
        catch(JsonException){found.Clear();}
        lock(cacheGate){cachedSystemsDocument=document;cachedSystems=found;}
        return found;
    }
    private static string? cachedSystemsDocument;private static IReadOnlyDictionary<uint,ulong[]> cachedSystems=new Dictionary<uint,ulong[]>();

    private static readonly object reportedGate=new();private static readonly HashSet<string> reportedUnresolved=new(StringComparer.Ordinal);
    private static bool Allied(AccountState account,ulong faction)=>NativeReputationServices.Band(NativeReputationServices.Value(account,faction))=="Allied";

    private static Dictionary<string,string?> Fields(NativePermitPurchase item)=>new()
    {
        ["permit"]=item.Id.ToString(CultureInfo.InvariantCulture),["price"]=item.Price.ToString(CultureInfo.InvariantCulture),["source"]=item.Source,
    };

    /// <summary>The mail of a settlement in the game's language; null when nothing was queued.</summary>
    internal static (string Subject,string Body) Mail(Settlement result)
    {
        var lines=new List<string>();
        foreach(var item in result.Granted)
            lines.Add(Tr("Выдан пропуск: ","Permit issued: ")+Label(item.Id)+", "+NativeJustice.Credits(item.Price)+".");
        foreach(var (item,code) in result.Skipped)
            lines.Add(Tr("Не куплен: ","Not bought: ")+Label(item.Id)+" ("+(code switch
            {
                "permit_owned"=>Tr("пропуск уже есть, деньги не списаны","you already hold it; nothing charged"),
                "insufficient_credits"=>Tr("не хватило кредитов; купите снова в терминале","not enough credits; buy it again in the terminal"),
                "not_for_sale"=>Tr("больше не продаётся, деньги не списаны","no longer for sale; nothing charged"),
                _=>Tr("командир недоступен","no commander"),
            })+").");
        if(result.Granted.Count>0)
        {
            lines.Add(Tr("Списано: ","Charged: ")+NativeJustice.Credits(result.Charged)+Tr(". Ваши кредиты: ",". Your credits: ")+NativeJustice.Credits(result.Balance)+".");
            lines.Add(Tr("Система открыта для прыжка: пропуск уже в вашем профиле.","The system is open for jumps: the permit is in your profile now."));
        }
        return (Tr("Пропуска в системы","System permits"),string.Join("\n",lines));
    }
    internal static string Label(uint id)=>FindOffer(id) is {} offer?Tr(offer.NameRu,offer.Name):id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A refused permit purchase (status, code, English reason, numeric details).</summary>
internal sealed class PermitShopException(int status,string code,string message,IReadOnlyDictionary<string,long>? details=null):Exception(message)
{
    internal int Status{get;}=status;internal string Code{get;}=code;internal IReadOnlyDictionary<string,long>? Details{get;}=details;
}

/// <summary>The permit purchases of one commander (<see cref="NativePermitShop"/>): queued ones and the ids bought. Null until the first purchase.</summary>
public sealed class NativePermitLedger
{
    /// <summary>Purchases waiting for the next main-menu call, oldest first.</summary>
    public List<NativePermitPurchase> Pending{get;set;}=[];
    /// <summary>Permit ids bought (kept apart from the profile so a re-import cannot drop them).</summary>
    public List<uint> Owned{get;set;}=[];

    internal static bool Valid(NativePermitLedger? ledger)=>ledger is null||ledger.Pending is {} pending&&ledger.Owned is {} owned
        &&pending.Count<=NativePermitShop.MaximumQueued&&owned.Count<=NativePermitShop.MaximumOwned
        // Shape only: a permit later taken out of the shop must not make a stored state unloadable (Settle refuses to grant it).
        &&pending.All(item=>item is not null&&item.Id is >0 and <=ushort.MaxValue&&item.Price>0&&item.QueuedUtc>=0&&item.Source is {Length:>0 and <=32})
        &&pending.Select(item=>item.Id).Distinct().Count()==pending.Count
        &&owned.All(id=>id is >0 and <=ushort.MaxValue)&&owned.Distinct().Count()==owned.Count;
}

/// <summary>One queued permit purchase: the price is fixed when queued.</summary>
public sealed class NativePermitPurchase
{
    public uint Id{get;set;}
    public long Price{get;set;}
    public long QueuedUtc{get;set;}
    /// <summary>Where it came from: "terminal".</summary>
    public string Source{get;set;}=NativePermitShop.TerminalSource;
}
