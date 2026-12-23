using System.Buffers;
using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Offline commodity market routes backed by the local economy pack (see testing_tools/living-world/backend/ECONOMY-HOOKS.md):
/// GET market/list, PUT market/trade and GET starsystem/marketdata.
/// <list type="bullet">
/// <item>Pack location: constructor argument, normally the EDO_ECONOMY_PACK environment variable. Absent or invalid pack →
/// empty commodity maps (list/marketdata) and 409 for trades; never 501 and never invented prices.</item>
/// <item>Market resolution: marketId inside the save's Profile.CurrentSystem shard entry; unknown → empty commodities.</item>
/// <item>Delta persistence: DatabaseState.MarketDeltas (edo-economy-delta/1 objects keyed by marketId), mutated in the same
/// StateStore.Update callback as the account, so credits, cargo and market stock reach disk in one state.json replace or not
/// at all. At most <see cref="MaximumMarketDeltas"/> markets are kept (least recently traded evicted on write), each at most
/// <see cref="MaximumDeltaBytes"/>. Pre-existing &lt;state dir&gt;/economy/*.json files from the earlier layout are ignored.
/// An entry that fails validation is logged, served as baseline for reads and blocks trades at that market (409) until an
/// operator repairs or removes it; it is never overwritten or evicted.</item>
/// <item>Presence: trades require the current vessel's MarketLocation to name exactly the traded market (else 409; a
/// LastMarketLocation does not count). The save invariant keeps that vessel in Profile.CurrentSystem, where the market is
/// resolved. MarketLocation.Departing does not block (it still names the market).
/// list and marketdata stay readable without docking.</item>
/// <item>Credits are authoritative here: the credit delta is the server model unit price × qty. The client unitPrice only
/// has to lie within the model tolerance (stale-client check). Client finalCredits/finalQty are compared, never adopted.</item>
/// <item>Cargo: the current vessel's NativeCargoSnapshot rows. Buys merge into a non-mission row of the commander's own
/// stack or append a new row (owner = commander native id, commodity = lowercase native name). Sells consume non-mission
/// rows. Buys must fit NativeStationModel.CargoCapacity of the current vessel counting every row (mission cargo included).
/// Stolen goods (NativeCargoSnapshot.Stolen): stolen=1 sells only stolen rows, stolen=0 trades only clean rows; never a stolen purchase.</item>
/// </list>
/// </summary>
internal sealed partial class NativeMarketServices
{
    internal const string PackVariable="EDO_ECONOMY_PACK";
    internal const string ListPath="/2.0/elite/market/list",TradePath="/2.0/elite/market/trade",MarketDataPath="/2.0/elite/starsystem/marketdata";
    internal const int MaximumMarketDataSystems=8;
    internal const long MaximumDeltaBytes=1<<20;
    internal const int MaximumMarketDeltas=4096;
    private const long MaximumCredits=9_000_000_000_000;
    private const int MaximumCargoStacks=1024;
    private readonly object gate=new();
    private readonly string? packDirectory;
    private readonly Func<long> clock;
    private readonly IReadOnlyDictionary<uint,NativeCommodityInfo>? nativeOverride;
    private readonly EconomyModelOptions options;
    private readonly NativeRankPolicy ranks;
    internal const long PackRetryMilliseconds=30_000;
    private long nextOpenAttempt=long.MinValue;
    private (EconomyPack Pack,EconomyReference Reference,IReadOnlyDictionary<uint,NativeCommodityInfo> Native)? loaded;

    internal NativeMarketServices(string? packDirectory,Func<long>? clock=null,
        IReadOnlyDictionary<uint,NativeCommodityInfo>? native=null,EconomyModelOptions? options=null,NativeRankPolicy? ranks=null)
    {
        this.ranks=ranks??NativeRankPolicy.Disabled;
        this.packDirectory=string.IsNullOrWhiteSpace(packDirectory)?null:packDirectory.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        nativeOverride=native;
        this.options=options??EconomyModelOptions.Default;this.options.Validate();
    }
    /// <param name="economy">Host economy switches (server.json online.economy, docs/ECONOMY-DYNAMIC.md); null = all off.</param>
    internal static NativeMarketServices FromEnvironment(EconomySettings? economy=null,IShockSource? shocks=null)=>new(Environment.GetEnvironmentVariable(PackVariable),
        options:(economy??new()).Apply(EconomyModelOptions.FromEnvironment()) with{Shocks=shocks},ranks:NativeRankPolicy.FromEnvironment());

    /// <summary>Must run inside the StateStore.Update that owns <paramref name="state"/>: trades mutate account and market deltas together.</summary>
    internal NativeDataReply? Handle(DatabaseState state,AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path is not(ListPath or TradePath or MarketDataPath))return null;
        LastSale=null;LastTrade=null;
        NativeProfileData.Verb(method,path==TradePath?"PUT":"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(path==TradePath)NativeCombatServices.RequireAlive(account);
        return path switch
        {
            ListPath=>CarrierBlackMarketRefusal(account,query)??new(200,List(state,account,query)),
            TradePath=>Trade(state,account,query),
            _=>new(200,MarketData(state,query,NativeContentBuild.LawAndDisorder(account))),
        };
    }

    /// <summary>
    /// market/list?blackmarket=1 at a fleet carrier without a running Secure Warehouse (every synthetic carrier; the owned one unless its blackmarket
    /// service is installed and enabled). EVIDENCE (official visitor capture, a carrier whose blackmarket is suspended): 410
    /// {"status":410,"message":"blackmarket not currently available at this market","tag":&lt;12 base-36 chars&gt;}. Null otherwise.
    /// </summary>
    private NativeDataReply? CarrierBlackMarketRefusal(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        if(!Flag(query,"blackmarket")||!query.ContainsKey("marketId"))return null;
        var marketId=MarketId(query);
        if(account.NativeFleetCarrier?.ByMarket(marketId) is {} owned)
        {
            if(owned.Crew?.GetValueOrDefault("blackmarket") is {Enabled:true})return null;
        }
        else if(Resolve(account.NativeSave?.Profile.CurrentSystem??0,marketId) is not {Market.IsFleetCarrier:true})return null;
        return NativeDataReply.Json(new System.Text.Json.Nodes.JsonObject{["status"]=410,["message"]="blackmarket not currently available at this market",
            ["tag"]=NativeStationServices.OptInTag(query.GetValueOrDefault("cmdrId")??"",marketId)},410);
    }
    private string List(DatabaseState state,AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var marketId=MarketId(query);
        var blackMarket=Flag(query,"blackmarket");var searchRescue=Flag(query,"searchrescue");
        if(blackMarket&&searchRescue)throw new NativeDataException(400,"Native market list selects one variant only.");
        using var inventory=Inventory(account);
        if(!searchRescue&&OwnerRows(account,marketId,blackMarket) is {} rows)return EconomyMappers.MarketList(inventory.RootElement,rows,allowsDumping:!blackMarket);
        return ListFor(state,account.NativeSave?.Profile.CurrentSystem??0,marketId,inventory.RootElement,blackMarket,searchRescue,NativeContentBuild.LawAndDisorder(account));
    }

    // ---- the colonisation test aid's carrier hold sale (TEST server only, NativeColonisationServices.StockCarrier) ----

    /// <summary>
    /// True while the carrier hold sale is on: the colonisation test aids (EDO_COLONISATION_TESTAID=1, set by OfflineGameData). Null or false: the owned
    /// carrier's commodity market stays as before (no rows; the hold is not offered), so the live server is unchanged.
    /// </summary>
    internal Func<bool>? HoldSale{get;set;}
    /// <summary>
    /// The commander's personal carrier when <paramref name="marketId"/> is its market, the hold sale is on and the hold has goods; else null.
    /// POLICY (TEST aid): the internal cargo hold (<see cref="NativeOwnedCarrier.CargoHold"/>) is offered in the carrier's own commodity market, one row
    /// per stocked commodity at <see cref="NativeColonisationServices.HoldUnitPrice"/> per tonne, so the owner can take it aboard (cargotransfer is not served).
    /// </summary>
    private NativeOwnedCarrier? HoldCarrier(AccountState account,ulong marketId)=>HoldSale?.Invoke()==true
        &&NativeCarrierManagement.OrderCarrier(account) is {CargoHold.Count:>0} carrier&&carrier.MarketId==marketId?carrier:null;
    private EconomyReference HoldReference()=>Pack()?.Reference??new EconomyReference(null);
    /// <summary>The hold rows of the market/list map: stock = tonnes held, buyPrice = the nominal unit price, nothing bought from the commander.</summary>
    private IReadOnlyList<MarketCommodity> HoldRows(NativeOwnedCarrier carrier)
    {
        var reference=HoldReference();
        return (carrier.CargoHold??[]).Select(row=>(Id:(uint)row.Id,row.Quantity)).Select(row=>new MarketCommodity(row.Id,reference.Name(row.Id),reference.Category(row.Id),
            reference.Symbol(row.Id),row.Quantity,NativeColonisationServices.HoldUnitPrice,0,0,0,"",reference.MeanPrice(row.Id),0,3,0,1,reference.Rare(row.Id))).ToArray();
    }
    /// <summary>
    /// A purchase from the hold sale: the tonnes leave the carrier's hold (an emptied row is removed, an empty hold is stored as none) and join the current
    /// ship's cargo as a market purchase does; the commander pays the nominal price (to no one: a test aid). Every check runs before anything moves;
    /// a failed commit restores the hold, the save, the credits and the cargo.
    /// </summary>
    private NativeDataReply HoldPurchase(AccountState account,NativeCommanderSave save,NativeOwnedCarrier carrier,uint commodityId,long quantity,long? finalQuantity,long? finalCredits,
        Func<int,string,NativeDataException> rejected)
    {
        var reference=HoldReference();
        var hold=carrier.CargoHold!;
        var index=hold.FindIndex(row=>row.Id==commodityId);
        if(quantity>hold[index].Quantity)throw rejected(409,"The carrier's cargo hold holds less of that commodity than the purchase.");
        var current=save.ExportCurrent(account).Snapshot;
        var commanderId=current.CommanderNativeId;
        var vessel=current.Vessels.Single(ship=>ship.Id==current.CurrentVesselId);
        var cargo=vessel.Cargo.ToList();
        // Clean rows only: a purchase never joins a stolen stack.
        bool Good(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&reference.IdForSymbol(row.Commodity)==commodityId;
        bool Matches(NativeCargoSnapshot row)=>Good(row)&&!NativeCargoDocuments.IsStolen(row);
        var held=cargo.Where(Matches).Sum(row=>(long)row.Quantity);
        var other=cargo.Where(Good).Sum(row=>(long)row.Quantity)-held;
        long cost,nextCredits;
        try{cost=checked(NativeColonisationServices.HoldUnitPrice*quantity);nextCredits=checked(account.Commander.Credits-cost);}
        catch(OverflowException){throw new NativeDataException(409,"Native market trade exceeds the credit bound.");}
        if(nextCredits<0)throw new NativeDataException(409,"Insufficient credits for this native market trade.");
        if(cargo.Sum(row=>(long)row.Quantity)+quantity>NativeStationModel.CargoCapacity(vessel))
            throw new NativeDataException(409,"Insufficient cargo capacity for this native market purchase.");
        var stack=cargo.FindIndex(row=>Matches(row)&&row.Owner==commanderId&&row.Quantity+quantity<=ushort.MaxValue);
        if(stack>=0)cargo[stack]=cargo[stack] with{Quantity=checked(cargo[stack].Quantity+(uint)quantity),TotalValue=checked(cargo[stack].TotalValue+cost)};
        else
        {
            if(cargo.Count>=MaximumCargoStacks||quantity>ushort.MaxValue)throw new NativeDataException(409,"Native cargo exceeds its local bound.");
            cargo.Add(new NativeCargoSnapshot{Commodity=reference.Symbol(commodityId).ToLowerInvariant(),Owner=commanderId,Quantity=(uint)quantity,TotalValue=cost,
                Origin=carrier.MarketId,Marked=0});
        }
        if(finalQuantity is {} reportedQuantity&&!FinalQuantityAgrees(reportedQuantity,held+quantity,other))
            throw new NativeDataException(409,"Native market final quantity differs from the local cargo.");
        if(finalCredits is {} reportedCredits&&reportedCredits!=nextCredits)
            throw new NativeDataException(409,"Native market final balance differs from the local credit calculation.");
        if(account.Commander.Revision is long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");

        var now=clock();
        var previous=(Save:save,Credits:account.Commander.Credits,Cargo:account.Commander.Cargo,Revision:account.Commander.Revision,
            Hold:hold.Select(row=>UnknownMembers.Carry(row,new NativeCarrierStock{Id=row.Id,Quantity=row.Quantity})).ToList());
        var vessels=save.Snapshot.Vessels.Select(ship=>ship.Id==save.Snapshot.CurrentVesselId?ship with{Cargo=cargo.ToArray()}:ship).ToArray();
        var candidate=save with{Snapshot=save.Snapshot with{Credits=nextCredits,Vessels=vessels}};
        NativeDataReply reply;
        try
        {
            hold[index].Quantity-=checked((int)quantity);
            if(hold[index].Quantity==0)hold.RemoveAt(index);
            if(hold.Count==0)carrier.CargoHold=null;   // an empty stock list is stored as none (NativeCarrierStock.Valid)
            account.NativeSave=candidate;account.Commander.Credits=nextCredits;
            account.Commander.Cargo=cargo.Select((row,i)=>new InventoryStack{Id=NativeCommanderProjection.CargoKey(i),Name=row.Commodity,Quantity=checked((int)row.Quantity),Category="cargo"}).ToList();
            account.Commander.Revision=checked(previous.Revision+1);
            candidate.ValidateCurrent(account);
            using var inventory=Inventory(account);
            reply=new(200,EconomyMappers.MarketTrade(nextCredits,save.Profile.Debt,inventory.RootElement,now,OwnerRows(account,carrier.MarketId,false)??[],allowsDumping:true));
        }
        catch
        {
            account.NativeSave=previous.Save;account.Commander.Credits=previous.Credits;account.Commander.Cargo=previous.Cargo;account.Commander.Revision=previous.Revision;
            carrier.CargoHold=previous.Hold;
            throw;
        }
        OfflineDiagnostics.Current?.Write("info","business.colonisation","colonisation.testaid.holdsale","A commodity was taken from the carrier's cargo hold (colonisation test aid).",
            new Dictionary<string,string?>{["commodityId"]=commodityId.ToString(CultureInfo.InvariantCulture),["quantity"]=quantity.ToString(CultureInfo.InvariantCulture),
                ["carrierMarket"]=carrier.MarketId.ToString(CultureInfo.InvariantCulture),["holdLeft"]=NativeCarrierManagement.HoldStocked(carrier).ToString(CultureInfo.InvariantCulture)});
        return reply;
    }
    /// <summary>market/list body for an explicit system and market.</summary>
    /// <param name="lawAndDisorder">Use 4.5 placement and the local contraband supply model.</param>
    internal string ListFor(DatabaseState state,ulong systemAddress,ulong marketId,JsonElement inventory,bool blackMarket=false,bool searchRescue=false,bool lawAndDisorder=false)
    {
        IReadOnlyList<MarketCommodity> commodities=[];
        if(Placed(Resolve(systemAddress,marketId),lawAndDisorder) is {} found)
        {
            var delta=LoadDelta(state,marketId).State;
            var snapshot=MarketModel.Evaluate(found.Market,found.System,delta,clock(),found.Reference,options,lawAndDisorder);
            commodities=searchRescue?MarketModel.SearchRescue(found.Market,found.Reference):Commodities(snapshot,delta,found.System,found.Market,found.Reference,found.Native,inventory,blackMarket);
        }
        return EconomyMappers.MarketList(inventory,commodities,allowsDumping:AllowsDumping(blackMarket&&!searchRescue));
    }

    /// <summary>
    /// The client's finalQty after a trade. POLICY (no official stolen trade is captured): the client lists stolen and clean units of a good as
    /// separate rows, and whether finalQty counts the traded class or every non-mission unit of the good is unknown, so either is accepted (equal
    /// when the hold holds one class only); anything else is refused as before.
    /// </summary>
    internal static bool FinalQuantityAgrees(long reported,long classAfter,long otherClass)
    {
        if(reported==classAfter)return true;
        if(otherClass<=0||reported!=classAfter+otherClass)return false;
        OfflineDiagnostics.Current?.Write("info","business.market","trade.finalqty.whole","The client's finalQty counted the stolen and clean units of the good together.",
            new Dictionary<string,string?>{["finalQty"]=reported.ToString(CultureInfo.InvariantCulture),["classAfter"]=classAfter.ToString(CultureInfo.InvariantCulture)});
        return true;
    }

    private NativeDataReply Trade(DatabaseState state,AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var save=account.NativeSave??throw new NativeDataException(409,"Native vessel is not initialized.");
        var marketId=MarketId(query);
        var kind=NativeProfileData.Field(query,"transactionType") switch{"buy"=>TradeKind.Buy,"sell"=>TradeKind.Sell,
            _=>throw new NativeDataException(400,"Invalid native market transaction type.")};
        if(!uint.TryParse(NativeProfileData.Field(query,"commodityId"),NumberStyles.None,CultureInfo.InvariantCulture,out var commodityId)||commodityId==0)
            throw new NativeDataException(400,"Invalid native commodity identity.");
        var blackMarket=Flag(query,"blackMarket");var stolen=Flag(query,"stolen");
        var unitPrice=Number(query,"unitPrice",required:true)!.Value;var quantity=Number(query,"qty",required:true)!.Value;
        var finalQuantity=Number(query,"finalQty",required:false);var finalCredits=Number(query,"finalCredits",required:false);
        // Rejections log the trade identity (no balance): the client's commodity, quantity, unit price and kind.
        // Hold refusals add the counts the decision used (live 2026-11-23: a limpet purchase answered 409 "final quantity differs" because the client
        // did not know the hold the swap had moved into the new ship; only the exception text named it).
        NativeDataException Rejected(int status,string message,params (string Key,long Value)[] extra)
        {
            var fields=new Dictionary<string,string?>
            {
                ["commodityId"]=commodityId.ToString(CultureInfo.InvariantCulture),["qty"]=quantity.ToString(CultureInfo.InvariantCulture),
                ["unitPrice"]=unitPrice.ToString(CultureInfo.InvariantCulture),["transactionType"]=kind==TradeKind.Buy?"buy":"sell",
                ["blackMarket"]=blackMarket?"1":"0",["marketId"]=marketId.ToString(CultureInfo.InvariantCulture),
            };
            foreach(var (key,value) in extra)fields[key]=value.ToString(CultureInfo.InvariantCulture);
            OfflineDiagnostics.Current?.Write("warning","business.market","trade.rejected",message,fields);
            return new NativeDataException(status,message);
        }
        if(unitPrice<=0||quantity<=0)throw Rejected(400,"Native market price and quantity must be positive.");
        // Stolen goods (docs/v2 LAW-AND-DISORDER-RULES.md section 9, "Stolen cargo flag"): nobody sells them (400). A stolen sale is backed by the
        // hold's stolen rows (below) and priced by EconomyTrade: a black market fences them for every build; a 337337 commander may also sell them on
        // the open market of a criminal owner (EconomyTrade.CriminalOwner); any other open market refuses them.
        var lawAndDisorder=NativeContentBuild.LawAndDisorder(account);
        if(stolen&&kind==TradeKind.Buy)throw new NativeDataException(400,"Stolen goods are never sold.");
        // Authoritative presence: the current vessel records exactly this market (a previous market or none is rejected).
        // The save invariant already pins that vessel's frame to Profile.CurrentSystem, where the market is resolved.
        // Deliberately the ship's market, unlike crime/pay (which also accepts NativeTaxiServices.CommanderMarket): every sale and purchase, the rescue handover included, moves cargo
        // in the current ship's hold, and after a taxi ride that ship is docked somewhere else.
        NativeStationModel.RequireDockedAt(save,marketId);
        // The colonisation test aid's hold sale (TEST server only): a purchase of a stocked commodity at the own carrier comes from its cargo hold.
        if(kind==TradeKind.Buy&&!blackMarket&&HoldCarrier(account,marketId) is {} holder&&holder.CargoHold!.Any(row=>row.Id==commodityId))
            return HoldPurchase(account,save,holder,commodityId,quantity,finalQuantity,finalCredits,(status,message)=>Rejected(status,message));
        // The owned carrier's Secure Warehouse (POLICY owner 2026-12-01): the black-market screen of the own carrier trades with its stock, not the empty market model.
        if((blackMarket||lawAndDisorder)&&WarehouseCarrier(account,marketId) is {} warehouse)
        {
            if(stolen||!blackMarket&&HoldCarrier(account,marketId)?.CargoHold?.Any(row=>row.Id==commodityId)==true)
                throw Rejected(409,"The carrier does not offer that trade.");
            return WarehouseTrade(account,save,warehouse,commodityId,kind,quantity,unitPrice,finalQuantity,finalCredits,blackMarket,(status,message)=>Rejected(status,message));
        }
        var found=Placed(Resolve(save.Profile.CurrentSystem,marketId),lawAndDisorder)??throw new NativeDataException(409,"No local market data for this market.");
        var now=clock();
        var (delta,invalid)=LoadDelta(state,marketId);
        if(invalid)throw new NativeDataException(409,"The local market delta is invalid; trades at this market are blocked until it is repaired.");
        var result=EconomyTrade.Apply(found.Market,found.System,delta,new TradeRequest(commodityId,kind,quantity,unitPrice,blackMarket,stolen,lawAndDisorder),now,found.Reference,options);
        if(!result.Accepted)throw Rejected(result.Rejection==EconomyTrade.RejectQuantity?400:409,"Native market trade rejected: "+result.Rejection);

        var current=save.ExportCurrent(account).Snapshot;
        var commanderId=current.CommanderNativeId;
        var vessel=current.Vessels.Single(ship=>ship.Id==current.CurrentVesselId);
        var cargo=vessel.Cargo.ToList();
        // The traded class: stolen=1 moves only stolen rows, stolen=0 only clean rows (a clean sale never launders stolen goods; a purchase never
        // joins a stolen stack). Mission cargo is never traded.
        bool Good(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&found.Reference.IdForSymbol(row.Commodity)==commodityId;
        bool Matches(NativeCargoSnapshot row)=>Good(row)&&NativeCargoDocuments.IsStolen(row)==stolen;
        var held=cargo.Where(Matches).Sum(row=>(long)row.Quantity);
        var other=cargo.Where(Good).Sum(row=>(long)row.Quantity)-held;
        var credits=account.Commander.Credits;
        // Credits are charged at the server model price; the client unitPrice only passed the staleness tolerance check.
        // Search and Rescue handover: EVIDENCE (1 of 1, full-20261108-114451) the credited amount is list price - floor(share x list) per paid NPC crew member, the
        // voucher settlement (+21900 on a 29200 list row with crew shares 13% and 12%; the crew totals rose by 3796 and 3504). Without crew the commander gets the list price.
        // Ordinary sales pay no wages (the silver sale added nothing to NpcCrew_TotalWages), so only the rescue branch settles.
        long creditDelta,nextCredits,soldValue=0;NativeProfileImport.Settlement? rescueSettlement=null;
        try
        {
            creditDelta=checked(result.ModelUnitPrice*quantity*(kind==TradeKind.Buy?-1:1));
            if(result.SearchRescue)rescueSettlement=NativeProfileImport.Voucher(account,creditDelta);
            nextCredits=checked(credits+(rescueSettlement?.Credited??creditDelta));
        }
        catch(OverflowException){throw new NativeDataException(409,"Native market trade exceeds the credit bound.");}
        if(nextCredits<0)throw new NativeDataException(409,"Insufficient credits for this native market trade.");
        if(nextCredits>MaximumCredits)throw new NativeDataException(409,"Native market trade exceeds the credit bound.");
        if(kind==TradeKind.Buy)
        {
            var cost=-creditDelta;
            // Every row occupies the hold, mission cargo included.
            if(cargo.Sum(row=>(long)row.Quantity)+quantity>NativeStationModel.CargoCapacity(vessel))
                throw Rejected(409,"Insufficient cargo capacity for this native market purchase.",("holdUsed",cargo.Sum(row=>(long)row.Quantity)),("capacity",NativeStationModel.CargoCapacity(vessel)),("vesselId",vessel.Id));
            var index=cargo.FindIndex(row=>Matches(row)&&row.Owner==commanderId&&row.Quantity+quantity<=ushort.MaxValue);
            if(index>=0)cargo[index]=cargo[index] with{Quantity=checked(cargo[index].Quantity+(uint)quantity),TotalValue=checked(cargo[index].TotalValue+cost)};
            else
            {
                if(cargo.Count>=MaximumCargoStacks||quantity>ushort.MaxValue)throw new NativeDataException(409,"Native cargo exceeds its local bound.");
                // Captured buy row (full-20261028-213150 18:40:14Z): origin = the market bought at, marked 0.
                cargo.Add(new NativeCargoSnapshot{Commodity=found.Reference.Symbol(commodityId).ToLowerInvariant(),Owner=commanderId,Quantity=(uint)quantity,TotalValue=cost,
                    Origin=marketId,Marked=0});
            }
        }
        else
        {
            if(held<quantity)throw new NativeDataException(409,"Insufficient cargo for this native market sale.");
            var remaining=quantity;soldValue=0;
            for(var index=0;index<cargo.Count&&remaining>0;)
            {
                var row=cargo[index];
                if(!Matches(row)||row.Quantity==0){index++;continue;}
                var take=(uint)Math.Min(row.Quantity,remaining);remaining-=take;
                var left=row.Quantity-take;
                // Purchase value of the sold units (the trade-rank profit basis): the row's value share, saturating (never refuses a sale).
                soldValue=(long)Math.Min(long.MaxValue,soldValue+(decimal)row.TotalValue*take/row.Quantity);
                if(left==0){cargo.RemoveAt(index);continue;}
                // Proportional remaining value, widened so the division happens last (no per-unit truncation).
                cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
                index++;
            }
        }
        var heldAfter=kind==TradeKind.Buy?held+quantity:held-quantity;
        if(finalQuantity is {} reportedQuantity&&!FinalQuantityAgrees(reportedQuantity,heldAfter,other))
            throw Rejected(409,"Native market final quantity differs from the local cargo.",("finalQty",reportedQuantity),("held",held),("heldAfter",heldAfter),("otherClass",other),("vesselId",vessel.Id));
        if(finalCredits is {} reportedCredits&&reportedCredits!=nextCredits)
            throw Rejected(409,"Native market final balance differs from the local credit calculation.");
        if(account.Commander.Revision is long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");

        // Commit: baseline cargo and the editable cargo keys are rebuilt together, so ExportCurrent reproduces this list.
        var nextDeltas=ReferenceEquals(result.State,delta)?null:WithDelta(state,marketId,EconomyDeltaJson.Prune(result.State,now,found.Market,found.System,found.Reference,options,lawAndDisorder));
        var previous=(Save:save,Credits:account.Commander.Credits,Cargo:account.Commander.Cargo,Revision:account.Commander.Revision,Deltas:state.MarketDeltas);
        var vessels=save.Snapshot.Vessels.Select(ship=>ship.Id==save.Snapshot.CurrentVesselId?ship with{Cargo=cargo.ToArray()}:ship).ToArray();
        var candidate=save with{Snapshot=save.Snapshot with{Credits=nextCredits,Vessels=vessels}};
        NativeDataReply reply;
        try
        {
            account.NativeSave=candidate;account.Commander.Credits=nextCredits;
            account.Commander.Cargo=cargo.Select((row,index)=>new InventoryStack{Id=NativeCommanderProjection.CargoKey(index),Name=row.Commodity,Quantity=checked((int)row.Quantity),Category="cargo"}).ToList();
            account.Commander.Revision=checked(previous.Revision+1);
            candidate.ValidateCurrent(account);
            using(var inventory=Inventory(account))
            {
                var commodities=Commodities(result.Snapshot,result.State,found.System,found.Market,found.Reference,found.Native,inventory.RootElement,blackMarket);
                reply=new(200,EconomyMappers.MarketTrade(nextCredits,save.Profile.Debt,inventory.RootElement,now,commodities,allowsDumping:AllowsDumping(blackMarket)));
            }
            // Same in-memory state as the account: the surrounding StateStore.Update persists both in one replace or neither.
            if(nextDeltas is not null)state.MarketDeltas=nextDeltas;
        }
        catch
        {
            account.NativeSave=previous.Save;account.Commander.Credits=previous.Credits;account.Commander.Cargo=previous.Cargo;account.Commander.Revision=previous.Revision;
            state.MarketDeltas=previous.Deltas;
            throw;
        }
        if(rescueSettlement is not null)NativeProfileImport.Pay(account,rescueSettlement);
        // Trade rank: sale profit = credits received − the sold units' purchase value (RANKS.md), after the commit succeeded. A rescue handover is ranked on the list
        // price, before crew wages (INFERRED from the stats: Market_Profits and SearchRescue_Profit rose by the list price, 29200, not by the credited 21900; the rank progress itself was not captured).
        // Limpets are a consumable bought back below cost (99 of 100): never trade profit or a BGS sale (review 2026-11-24). A bottom-price sale (opportunistic buyer,
        // result.Bottom) ranks on credits minus the cargo's purchase value, so a good bought anywhere and sold at the bottom price never ranks; cargo without a purchase value
        // (scooped, collected) sold at the bottom price does not rank either, so scooping and dumping cannot farm the trade rank. Mined goods at a real consumer still rank.
        var limpets=commodityId==MarketModel.DronesId;
        if(kind==TradeKind.Sell&&!limpets&&creditDelta-soldValue>0&&!(result.Bottom&&soldValue==0))NativeRanks.TradeProfit(account,ranks,creditDelta-soldValue);
        // The BGS hook reads the committed sale (owner as the served document shows it: the BGS overlay applies through SystemView).
        // A bottom sale relieves nothing (review 2026-11-24): dumping goods nobody consumes at a large station must not shorten a famine or a director crisis, so the
        // event relief (OfflineGameData: director Realised.Relieve) gets no trade and the BGS hook gets the Bottom flag (no Relieve; the trade-influence record stays).
        LastTrade=result.Bottom?null:new(found.Market,found.System,found.Reference,commodityId,(int)quantity,kind,blackMarket,result.SearchRescue,now,MarketModel.WindowStart(now,marketId,options)??now);
        if(kind==TradeKind.Sell&&!limpets)LastSale=new(save.Profile.CurrentSystem,marketId,
            found.Market.ControllingFaction.Length>0?found.Market.ControllingFaction:found.System.ControllingFaction?.Name??"",creditDelta,soldValue,blackMarket,result.SearchRescue,
            found.Reference.Category(commodityId),(int)quantity,result.Bottom,Stolen:stolen);
        OfflineDiagnostics.Current?.Write("info","economy","market.trade","Local market trade committed.",new Dictionary<string,string?>
            {["kind"]=kind.ToString(),["quantity"]=quantity.ToString(CultureInfo.InvariantCulture),["creditDelta"]=creditDelta.ToString(CultureInfo.InvariantCulture)});
        return reply;
    }

    private string MarketData(DatabaseState state,IReadOnlyDictionary<string,string> query,bool lawAndDisorder=false)
    {
        var parts=NativeProfileData.Field(query,"systemAddr").Split(',');
        if(parts.Length is 0 or >MaximumMarketDataSystems)throw new NativeDataException(400,"Native market data accepts 1 to 8 systems.");
        var addresses=new List<ulong>();
        foreach(var part in parts)
        {
            if(!ulong.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0)throw new NativeDataException(400,"Invalid native system address.");
            if(!addresses.Contains(address))addresses.Add(address);
        }
        var systems=new List<MarketDataSystem>();
        if(Pack() is {} pack)
        {
            var now=clock();
            foreach(var address in addresses)
                if(System(pack.Pack,pack.Reference,address) is {} found&&Placed(found,lawAndDisorder) is var system)
                    systems.Add(EconomyMappers.ForSystem(system,market=>MarketModel.ForMarketData(market,system,LoadDelta(state,market.MarketId).State,
                        now,pack.Reference,options,lawAndDisorder),now/1000,lawAndDisorder:lawAndDisorder));
        }
        return EconomyMappers.StarsystemMarketData(systems,lawAndDisorder);
    }

    /// <summary>
    /// list/trade commodity maps carry the market's priced rows and, from the native commodities it does not trade, the goods its black market fences
    /// (a commodity without any price is not served: MarketModel.Listing); goods illegal here are written
    /// with legality "I", their black-market price and the black-market offer's stock and buy price from <paramref name="delta"/>
    /// (MarketModel.Listing). blackmarket=1 serves the black market's own goods and the stolen inventory goods (MarketModel.SellingBlackMarket), or nothing
    /// without a black market; with purchases switched off, the official map: the same rows plus stolen inventory goods (MarketModel.BlackMarket).
    /// </summary>
    private IReadOnlyList<MarketCommodity> Commodities(MarketSnapshot snapshot,MarketDeltaState? delta,SystemEconomy system,EconomyMarket market,EconomyReference reference,
        IReadOnlyDictionary<uint,NativeCommodityInfo> native,JsonElement inventory,bool blackMarket)
    {
        if(!blackMarket)return MarketModel.Listing(snapshot,market,system,reference,native.Keys,options,delta);
        var stolen=EconomyMappers.StolenCommodities(inventory,reference);
        var rows=MarketModel.BlackMarket(snapshot,market,system,reference,native.Keys,stolen,options,delta);
        return AllowsDumping(blackMarket)?rows:MarketModel.SellingBlackMarket(rows,snapshot,market,system,reference,stolen,EconomyMappers.HeldCommodities(inventory,reference),options);
    }
    /// <summary>
    /// The reply's allowsDumping. On the black-market screen the client offers purchases only when it is false (MarketModel.SellingBlackMarket), so it is
    /// false exactly while black markets sell (POLICY, EconomyModelOptions.BlackMarketBuys); every other reply is true, as captured.
    /// </summary>
    private bool AllowsDumping(bool blackMarket)=>!(blackMarket&&options.BlackMarketBuys);

    private (EconomyPack Pack,EconomyReference Reference,IReadOnlyDictionary<uint,NativeCommodityInfo> Native)? Pack()
    {
        lock(gate)
        {
            if(loaded is not null||packDirectory is null)return loaded;
            // A failed open is retried after a short backoff instead of being cached for the host lifetime.
            var now=clock();
            if(now<nextOpenAttempt)return null;
            try
            {
                var pack=EconomyPack.Open(packDirectory,blackMarketEverywhere:EconomyPack.BlackMarketEverywhereFromEnvironment());var native=nativeOverride??EconomyReference.BundledNative;
                loaded=(pack,new EconomyReference(pack.Commodities,native),native);
            }
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                nextOpenAttempt=now+PackRetryMilliseconds;
                OfflineDiagnostics.Current?.Write("warning","economy","pack.unavailable","Local economy pack is invalid; market routes serve empty markets.",exception:error);
            }
            return loaded;
        }
    }
    /// <summary>Pack market for shipyard/outfitting offers; null when the pack or market is absent.</summary>
    internal EconomyMarket? Market(ulong systemAddress,ulong marketId)=>Resolve(systemAddress,marketId)?.Market;
    /// <summary>Pack system (name, coordinates) for ship transfer quotes; null when the pack or system is absent.</summary>
    internal SystemEconomy? SystemInfo(ulong systemAddress)=>systemAddress==0||Pack() is not {} pack?null:System(pack.Pack,pack.Reference,systemAddress);
    /// <summary>
    /// Use the same placement for list, trade and marketdata. The 4.5 starsystem document
    /// and the mission board also retain catalogued black markets outside Criminal.
    /// </summary>
    private static SystemEconomy Placed(SystemEconomy system,bool lawAndDisorder)=>EconomyTrade.PlacedBlackMarkets(system,lawAndDisorder);
    private static (SystemEconomy System,EconomyMarket Market,EconomyReference Reference,IReadOnlyDictionary<uint,NativeCommodityInfo> Native)? Placed(
        (SystemEconomy System,EconomyMarket Market,EconomyReference Reference,IReadOnlyDictionary<uint,NativeCommodityInfo> Native)? found,bool lawAndDisorder)
    {
        if(found is not {} value||!lawAndDisorder)return found;
        var system=Placed(value.System,true);
        return (system,MarketModel.WithLimpets(system.Market(value.Market.MarketId)!),value.Reference,value.Native);
    }
    private (SystemEconomy System,EconomyMarket Market,EconomyReference Reference,IReadOnlyDictionary<uint,NativeCommodityInfo> Native)? Resolve(ulong systemAddress,ulong marketId)
    {
        if(systemAddress==0||Pack() is not {} pack)return null;
        var system=System(pack.Pack,pack.Reference,systemAddress);
        return system?.Market(marketId) is {} market?(system,MarketModel.WithLimpets(market),pack.Reference,pack.Native):null;
    }

    /// <summary>
    /// The host's view of a pack system shared with the starsystem document (set by OfflineGameData): the pack's carrier markets are
    /// replaced by the synthetic carriers the document serves, so every carrier the client can dock at resolves here and no other does.
    /// </summary>
    internal Func<SystemEconomy,SystemEconomy>? SystemView{get;set;}
    /// <summary>
    /// The part of <see cref="SystemView"/> that sets prices: the BGS overlay, the live states and the conflict overrides, without the carriers (carriers are in no route). The route finder runs a reconstructed
    /// system through this and <see cref="ListedRows"/>, so its numbers are market/list's (docs/ECONOMY-ROUTES.md). Null: the pack system as it is.
    /// </summary>
    internal Func<SystemEconomy,SystemEconomy>? PricingView{get;set;}
    internal EconomyModelOptions Options=>options;
    /// <summary>The commodity reference of the opened pack; null without a pack.</summary>
    internal EconomyReference? Reference=>Pack()?.Reference;
    internal long PackBuiltUnix=>Pack()?.Pack.BuiltUnix??0;
    /// <summary>A system from the route index as market/list would see it: the host's pricing view, then the generated rows of a market without any (the same two steps as <see cref="System"/>).</summary>
    internal SystemEconomy PricedSystem(SystemEconomy system,EconomyReference reference)
    {
        var view=PricingView?.Invoke(system)??system;
        if(!options.GenerateMissingMarkets||!view.Markets.Any(MarketGenerator.NeedsRows))return view;
        return view with{Markets=view.Markets.Select(market=>MarketGenerator.Fill(market,view,reference)).ToArray()};
    }
    /// <summary>A market with its generated rows when it has none and may have some (<see cref="MarketGenerator.Fill"/>): the single-market form of the step in <see cref="PricedSystem"/>.</summary>
    internal EconomyMarket FilledMarket(EconomyMarket market,SystemEconomy view,EconomyReference reference)=>options.GenerateMissingMarkets?MarketGenerator.Fill(market,view,reference):market;
    /// <summary>The rows of market/list for one market (MarketModel.Evaluate and MarketModel.Listing, no empty universe rows): the route answer and the station read are this list.</summary>
    internal IReadOnlyList<MarketCommodity> ListedRows(SystemEconomy system,EconomyMarket market,MarketDeltaState? delta,long nowUnixMs,EconomyReference reference)
    {
        var snapshot=MarketModel.Evaluate(market,system,delta,nowUnixMs,reference,options);
        return MarketModel.Listing(snapshot,market,system,reference,[],options,delta);
    }
    /// <summary>The sale the last handled request committed (null for every other request); read by the BGS hook in the same dispatch.</summary>
    internal NativeBgsServices.Sale? LastSale{get;private set;}
    /// <summary>The trade committed by the last market/trade (sale or purchase; event relief reads it). <see cref="WindowMs"/>: the start of the price window the trade was charged in.</summary>
    internal TradeFact? LastTrade{get;private set;}
    internal sealed record TradeFact(EconomyMarket Market,SystemEconomy System,EconomyReference Reference,uint Commodity,int Units,TradeKind Kind,bool BlackMarket,bool SearchRescue,long NowMs,long WindowMs);
    /// <summary>Systems absent from the pack (the galaxy store's Synthesize; set by OfflineGameData). Null: absent systems stay absent.</summary>
    internal Func<ulong,SystemEconomy?>? Fallback{get;set;}
    /// <summary>True when the commander's colonisation hub is in this system (set by OfflineGameData); null: none.</summary>
    internal Func<ulong,bool>? Colonised{get;set;}
    /// <summary>The established colony of a system without stations (slice 2): the same system the starsystem document builds. Null or none: the Colonised rule.</summary>
    internal Func<ulong,ColonyPortSite?>? ColonyPort{get;set;}
    /// <summary>The opened economy pack (thread-safe lazy open with the routes' backoff), shared with the galaxy store; null without one.</summary>
    internal EconomyPack? OpenPack()=>Pack()?.Pack;

    /// <summary>
    /// A malformed or unreadable shard is logged and treated as absent, so one bad shard cannot fail a whole request. A commodity market without
    /// rows gets the generated ones (S6, <see cref="EconomyModelOptions.GenerateMissingMarkets"/>), so list, trade and marketdata agree.
    /// </summary>
    private SystemEconomy? System(EconomyPack pack,EconomyReference reference,ulong address)
    {
        try
        {
            var system=pack.GetSystem(address);
            // A populated system the pack lists without markets: the galaxy store's stations, as the starsystem document serves them. An unreadable
            // store keeps the pack system (its factions and population) rather than failing the whole system.
            system=NativeStarsystemCatalog.WithStoreStations(system,Fallback is {} stations?candidate=>
            {
                try{return stations(candidate);}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
            }:null);
            // A system the pack authoritatively lacks: the galaxy store's station-pack system when it has factions (the same rule the starsystem
            // document uses), so missions, transfer quotes and market routes resolve the stations that document serves.
            if(system is null&&Fallback is {} fallback&&pack.AbsenceIsAuthoritative(address)&&fallback(address) is {Factions.Count:>0} synthesized)system=synthesized;
            // A system without stations that holds the commander's colonisation hub (EDO_COLONISATION): an empty system, so the view adds the hub
            // market as the starsystem document serves it (docs/COLONISATION-PLAYABLE-SPEC.md 4.1).
            if(system is null&&ColonyPort?.Invoke(address) is {} established&&pack.AbsenceIsAuthoritative(address))system=ColonyDepots.System(established,new SystemEconomy(address,"",[],null,[]));
            if(system is null&&Colonised?.Invoke(address)==true&&pack.AbsenceIsAuthoritative(address))system=new SystemEconomy(address,"",[],null,[]);
            if(system is not null&&SystemView is {} view)system=view(system);
            if(system is null||!options.GenerateMissingMarkets||!system.Markets.Any(MarketGenerator.NeedsRows))return system;
            var source=system;
            return source with{Markets=source.Markets.Select(market=>MarketGenerator.Fill(market,source,reference)).ToArray()};
        }
        catch(Exception error) when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","shard.invalid","Local economy shard is unreadable; the system is served without market data.",exception:error);
            return null;
        }
    }
    private static string Key(ulong marketId)=>marketId.ToString(CultureInfo.InvariantCulture);
    /// <summary>
    /// Absent → (null,false). A malformed, oversized or foreign entry is logged and reported as (null,true): reads serve the
    /// baseline, trades at that market are refused, and the entry is left for an operator (never overwritten).
    /// </summary>
    internal static (MarketDeltaState? State,bool Invalid) LoadDelta(DatabaseState state,ulong marketId)
    {
        return state.MarketDeltas is {} deltas?LoadDelta(deltas,marketId):(null,false);
    }
    /// <summary><see cref="LoadDelta(DatabaseState,ulong)"/> over a captured delta map (the loaded state is private to the read that loaded it, and a commit replaces the map instead of changing it).</summary>
    internal static (MarketDeltaState? State,bool Invalid) LoadDelta(IReadOnlyDictionary<string,JsonElement> deltas,ulong marketId)
    {
        if(!deltas.TryGetValue(Key(marketId),out var value))return (null,false);
        try{return (Parse(value,marketId),false);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","delta.invalid","Local market delta is invalid; reads use the baseline and trades are refused.",
                new Dictionary<string,string?>{["marketId"]=Key(marketId)},error);
            return (null,true);
        }
    }
    private static MarketDeltaState Parse(JsonElement value,ulong marketId)
    {
        try
        {
            var bytes=global::System.Text.Encoding.UTF8.GetBytes(value.GetRawText());
            if(bytes.Length>MaximumDeltaBytes)throw new InvalidDataException("Local market delta exceeds its size bound.");
            var parsed=EconomyDeltaJson.Deserialize(bytes);
            return parsed.MarketId==marketId?parsed:throw new InvalidDataException("Local market delta belongs to another market.");
        }
        catch(InvalidOperationException error){throw new InvalidDataException("Local market delta is not a JSON value.",error);}
    }
    /// <summary>
    /// Copy of the committed map with this market's delta replaced (null removes it). Beyond <see cref="MaximumMarketDeltas"/>
    /// the least recently traded valid entries are evicted; invalid entries and the written market are kept.
    /// </summary>
    private static Dictionary<string,JsonElement> WithDelta(DatabaseState state,ulong marketId,MarketDeltaState? next)
    {
        var key=Key(marketId);
        var result=new Dictionary<string,JsonElement>(state.MarketDeltas??[],StringComparer.Ordinal);
        if(next is null){result.Remove(key);return result;}
        var bytes=EconomyDeltaJson.Serialize(next);
        if(bytes.Length>MaximumDeltaBytes)throw new NativeDataException(409,"Local market delta exceeds its size bound.");
        using(var document=JsonDocument.Parse(bytes))result[key]=document.RootElement.Clone();
        if(result.Count<=MaximumMarketDeltas)return result;
        var candidates=new List<(string Key,long Last)>();
        foreach(var (other,value) in result)
        {
            if(other==key||!ulong.TryParse(other,NumberStyles.None,CultureInfo.InvariantCulture,out var id))continue;
            try{var parsed=Parse(value,id);candidates.Add((other,parsed.Commodities.Count==0?long.MinValue:parsed.Commodities.Values.Max(item=>item.UpdatedUnixMs)));}
            catch(InvalidDataException){}
        }
        var evicted=candidates.OrderBy(item=>item.Last).ThenBy(item=>item.Key,StringComparer.Ordinal).Take(result.Count-MaximumMarketDeltas).ToArray();
        foreach(var item in evicted)result.Remove(item.Key);
        OfflineDiagnostics.Current?.Write("info","economy","delta.evicted","Least recently traded local market deltas were evicted.",
            new Dictionary<string,string?>{["count"]=evicted.Length.ToString(CultureInfo.InvariantCulture)});
        return result;
    }

    /// <summary>
    /// The current hold in the official item shape (<see cref="NativeCargoDocuments"/>): commodity, origin, owner, [mission], qty,
    /// value, marked, stolen. Mission cargo carries its mission id, which the client uses to keep it out of the sellable quantity.
    /// </summary>
    internal static JsonDocument Inventory(AccountState account)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            if(account.NativeSave?.ExportCurrent(account).Snapshot is {} snapshot)
                foreach(var row in snapshot.Vessels.Single(ship=>ship.Id==snapshot.CurrentVesselId).Cargo)
                    NativeCargoDocuments.Write(writer,row);
            writer.WriteEndArray();
        }
        return JsonDocument.Parse(buffer.WrittenMemory);
    }
    private static ulong MarketId(IReadOnlyDictionary<string,string> query)=>
        ulong.TryParse(NativeProfileData.Field(query,"marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0
            ?id:throw new NativeDataException(400,"Invalid native market identity.");
    private static bool Flag(IReadOnlyDictionary<string,string> query,string field)=>!query.TryGetValue(field,out var text)?false:text switch
        {"1" or "true"=>true,"0" or "false"=>false,_=>throw new NativeDataException(400,"Invalid native market flag: "+field)};
    private static long? Number(IReadOnlyDictionary<string,string> query,string field,bool required)
    {
        if(!query.TryGetValue(field,out var text)){if(required)throw new NativeDataException(400,"Missing native field: "+field);return null;}
        return long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)?value:throw new NativeDataException(400,"Invalid native number: "+field);
    }
}
