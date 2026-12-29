using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Exobiology (spec 2026-11-19-edo-exobiology-spec.md, phase 1): PUT organic/log, organic/sample, organic/analyse, GET organic/trade/list and
/// PUT organic/trade/sell (stable host only).
/// <para>EVIDENCE (official capture 2026-11-19, static RE exobiology-mining-protocol-334925.md section 1):</para>
/// <list type="bullet">
/// <item>log/sample/analyse: the client disconnects the player on ANY non-2xx reply and stalls its organics queue forever on a 2xx reply that is
/// not a JSON object. OWNER DECISION D2: these three routes always answer 200 with a JSON object; a request this server cannot place is logged
/// and answered with the current state (never a refusal).</item>
/// <item>log reply <c>{sample{organic_id, systemaddress, bodyAddr, sampleLocations{"x,y,z":1}, analysisDate:null}, knownOrganics{discoveryData{"&lt;id&gt;":
/// {organic_id}, totalExpected, unlogged}, analysed[], sold[]}, codexDiscovery[]}</c>; sample reply <c>{sample}</c>; analyse reply
/// <c>{value:"&lt;credits as a string&gt;", sample{.., analysisDate:"yyyy-MM-dd HH:mm:ss"}, knownOrganics}</c>. A log of a species while another (or the
/// same) one is in progress restarts the progress (captured: the second log of the first species started again at one location).</item>
/// <item><c>location</c> = 13 comma-separated values: boxel x, y, z of the system in units of the mass code's cell (×2^masscode), mass code, n2,
/// body id, planet-local x, y, z (the sampleLocations key), three unknown values and a flag. The system id64 and the body address
/// (bodyId &lt;&lt; 55 | system) are rebuilt from it (<see cref="NativeOrganicLocation"/>).</item>
/// <item>trade/list <c>{totalCount, totalValue, totalDiscoveryBonus, sampleList{"&lt;system&gt;":{systemKey, discoveries, discoveryBonus, value, count,
/// organics{"&lt;body&gt;":{"&lt;id&gt;":{analysisDate, value, organic{name, genus, rarity, id, codexDiscoveryId}}}}, genera{"0":..}, species{"0":..},
/// firstOnBodyCount, firstInSystem, sampleCount}}, totalResults}</c>; trade/sell (body <c>{"&lt;system&gt;":{"&lt;body&gt;":["&lt;id&gt;"]}}</c>) <c>{earnings,
/// credits, debt, crew[{id, wage, total}], organicsSold{same block, genera/species as arrays, sampleCount 3}, organicsDiscovered{}, totalResults,
/// totalDiscoveryBonus}</c>; wages are the PROVEN voucher rule (13 % + 12 % of 1 362 000 = 340 500, earnings 1 021 500).</item>
/// </list>
/// POLICY: OWNER DECISION D1: the first commander on this server to sell a species (organicId) from a body is paid ×5 (value + 4 × value bonus,
/// world-level, <see cref="NativeOrganicWorld"/>); later sellers get the value. totalExpected/unlogged are omitted while no biological signal
/// count is known for the body (the client reader treats them as optional and keeps its own values). codexDiscovery is always empty (phase 2).
/// A sale needs the commander docked at a market with Vista Genomics (a pack station listing the service, or the commander's own carrier with the
/// vistagenomics crew active); a pack market without the service refuses with 409 (a trade/sell failure does not disconnect); a market the pack
/// cannot resolve is accepted with a warning (the exploration-sale rule).
/// <para>POLICY (bounds, never silent): unsold analyses are capped at <see cref="NativeOrganicLedger.MaximumAnalysed"/> and never dropped; a new
/// analysis at the cap is refused (a 200 state reply without a value under D2, organics.analyse.full logged, the sample stays in progress). The
/// world first-sale ledger fails closed at <see cref="NativeOrganicWorld.Maximum"/>: a pair that no longer fits is paid the value only
/// (organics.world.full logged). list, sell and the death loss price an analysis by one rule (<see cref="Price(NativeOrganicAnalysis, NativeOrganicsTable?)"/>).
/// A retried analyse replays only the newest analysis, in the tracked system and on the body of a sample in progress (if any); a retried sale
/// replays through <see cref="NativeOrganicSaleReplays"/>.</para>
/// </summary>
internal static class NativeOrganicServices
{
    internal const string Log="/2.0/elite/organic/log",Sample="/2.0/elite/organic/sample",Analyse="/2.0/elite/organic/analyse",
        List="/2.0/elite/organic/trade/list",Sell="/2.0/elite/organic/trade/sell";
    internal const int SamplesNeeded=3;
    /// <summary>OWNER DECISION D1: total pay of the first seller = value × this (value + bonus).</summary>
    internal const long FirstSellerMultiplier=5;
    internal const long SaleReplaySeconds=180;
    private const int MaximumSellBody=256*1024,MaximumRows=1000;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const string Category="business.organics";

    internal static NativeDataReply? Handle(DatabaseState state,AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,EconomyMarket?> market,Func<long> clock,NativeOrganicsTable? table=null,NativeRankPolicy? ranks=null)
    {
        if(path is Log or Sample or Analyse)return Soft(account,method,path,query,body,clock,table);
        if(path is not(List or Sell))return null;
        NativeProfileData.OwnCommander(account,query);
        return path==List?TradeList(account,method,query,body,table):TradeSell(state,account,method,query,body,market,clock,table,ranks);
    }

    // ------------------------------------------------------------------ log / sample / analyse (never refused, D2)

    /// <summary>The three sampling routes: every fault (a foreign commander, a wrong verb, a body, an unparsable field, a missing save) is logged
    /// and answered 200 with a JSON object; the ledger changes only after every check passed, so a fault leaves it unchanged.</summary>
    private static NativeDataReply Soft(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clock,NativeOrganicsTable? table)
    {
        var organic=OrganicId(query);
        try
        {
            NativeProfileData.OwnCommander(account,query);
            NativeProfileData.Verb(method,"PUT");
            if(body.Length!=0)Warn("organics.request.body","A sampling request carried a body; it is ignored.",path,organic);
            var reply=path switch{Log=>LogOrSample(account,query,clock,table,organic,restart:true),Sample=>LogOrSample(account,query,clock,table,organic,restart:false),
                _=>AnalyseSample(account,clock,table,organic)};
            return reply;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning",Category,"organics.request.soft","A sampling request could not be applied; the current state was answered (D2: never refused).",
                new Dictionary<string,string?>{["route"]=path,["organicId"]=Number(organic),["status"]=error is NativeDataException refused?refused.Status.ToString(CultureInfo.InvariantCulture):"fault"},error);
            try{return NativeDataReply.Json(StateReply(account,organic,null,table,withKnown:path!=Sample));}
            catch(Exception again)when(again is not OutOfMemoryException){return NativeDataReply.Json(new JsonObject());}
        }
    }

    private static NativeDataReply LogOrSample(AccountState account,IReadOnlyDictionary<string,string> query,Func<long> clock,NativeOrganicsTable? table,long organic,bool restart)
    {
        var current=account.NativeSave?.Profile.CurrentSystem??0;
        var place=NativeOrganicLocation.Parse(query.GetValueOrDefault("location"),current);
        var ledger=account.NativeOrganics;
        var active=ledger?.Active;
        var route=restart?"log":"sample";
        ulong bodyAddress;
        if(place.Body is {} decoded)
        {
            bodyAddress=decoded;
            // The ×2^masscode reading of the cell fields is proven for mass code 3 only: on a mismatch the tracked system wins and the decoded body id is
            // kept (the warning shows on TEST which side was wrong).
            if(current!=0&&(decoded&SystemMask)!=current)
            {
                bodyAddress=(decoded&~SystemMask)|current;
                Warn("organics.location.mismatch","The sample location names another system than the tracked one; the tracked system is used.",route,organic,
                    new(){["decoded"]=Number(decoded&SystemMask),["tracked"]=Number(current)});
            }
        }
        else
        {
            // Spec section 5: the body the commander is sampling (the active sample), else the tracked system (body 0), else 0.
            bodyAddress=active?.BodyAddress??current;
            Warn("organics.location.invalid","The sample location could not be decoded; the body falls back to the active sample or the tracked system.",route,organic,
                new(){["fallback"]=Number(bodyAddress)});
        }
        if(organic<=0)throw new NativeDataException(400,"Invalid native field: organicId");
        var now=clock();
        if(!restart&&(active is null||active.OrganicId!=organic||active.BodyAddress!=bodyAddress))
        {
            Warn("organics.sample.unmatched","A sample for a species that is not in progress restarts it as a log.",route,organic,
                new(){["active"]=active is null?"none":Number(active.OrganicId)});
            restart=true;
        }
        var key=place.Key??(active is not null&&!restart?"0,0,"+active.Locations.Count.ToString(CultureInfo.InvariantCulture):"0,0,0");
        ledger=account.NativeOrganics??=new();
        if(restart)
        {
            ledger.Active=new NativeOrganicSample{OrganicId=organic,BodyAddress=bodyAddress,Locations=[key],LoggedUnix=now};
            ledger.Log(bodyAddress,organic);
        }
        else if(ledger.Active is {} running&&running.Locations.Count<SamplesNeeded&&!running.Locations.Contains(key))running.Locations.Add(key);
        else if(ledger.Active is {Locations.Count:>=SamplesNeeded})Warn("organics.sample.extra","A sample beyond the third is ignored.",route,organic);
        var sample=ledger.Active!;
        Info(restart?"organics.log":"organics.sample","Organic sample recorded.",route,organic,new(){["body"]=Number(sample.BodyAddress),["samples"]=sample.Locations.Count.ToString(CultureInfo.InvariantCulture)});
        if(!restart)return NativeDataReply.Json(new JsonObject{["sample"]=SampleJson(sample.OrganicId,sample.BodyAddress,sample.Locations,null)});
        return NativeDataReply.Json(new JsonObject
        {
            ["sample"]=SampleJson(sample.OrganicId,sample.BodyAddress,sample.Locations,null),["knownOrganics"]=Known(ledger,sample.BodyAddress),["codexDiscovery"]=new JsonArray(),
        });
    }

    private static NativeDataReply AnalyseSample(AccountState account,Func<long> clock,NativeOrganicsTable? table,long organic)
    {
        if(organic<=0)throw new NativeDataException(400,"Invalid native field: organicId");
        var ledger=account.NativeOrganics;
        // A retried analyse after a committed one: the stored result (value included), never a second value row. The request carries only organicId,
        // so the retry is matched to the NEWEST analysis overall (the one just committed): same species, within the replay window, in the tracked
        // system, and on the body of a sample in progress when there is one (a retry from another body or system is never answered with this record).
        if(ledger?.Active is not {} active||active.OrganicId!=organic)
        {
            if(ledger?.LastAnalysis() is {} done&&done.OrganicId==organic&&Math.Abs(clock()-done.AnalysedUnix)<=SaleReplaySeconds
                &&account.NativeSave?.Profile.CurrentSystem is var tracked&&(tracked is null or 0||done.SystemAddress==tracked)
                &&(ledger.Active is null||ledger.Active.BodyAddress==done.BodyAddress))
            {
                Info("organics.analyse.repeat","An analysis already recorded was answered again.","analyse",organic);
                return NativeDataReply.Json(AnalysedReply(ledger,done));
            }
            Warn("organics.analyse.unmatched","An analysis for a species that is not in progress was answered without a value.","analyse",organic);
            return NativeDataReply.Json(StateReply(account,organic,null,table,withKnown:true));
        }
        if(active.Locations.Count<SamplesNeeded)
        {
            Warn("organics.analyse.early","An analysis with fewer than three samples was answered without a value (D2: never refused).","analyse",organic,
                new(){["samples"]=active.Locations.Count.ToString(CultureInfo.InvariantCulture)});
            return NativeDataReply.Json(new JsonObject{["sample"]=SampleJson(active.OrganicId,active.BodyAddress,active.Locations,null),["knownOrganics"]=Known(ledger,active.BodyAddress)});
        }
        // Spec section 5: a body and species already analysed (sold or not) answers the stored result; the progress ends either way.
        if(ledger.Find(active.BodyAddress,organic) is {} known)
        {
            ledger.Active=null;
            Warn("organics.analyse.duplicate","This species on this body was already analysed; the stored result was answered.","analyse",organic);
            return NativeDataReply.Json(AnalysedReply(ledger,known));
        }
        // POLICY (unsold-data cap): unsold analyses are never dropped. At MaximumAnalysed the new analysis is refused before any change (D2 turns
        // the refusal into a 200 state reply without a value, organics.analyse.full is logged); the sample stays in progress, so the commander can
        // sell at Vista Genomics and analyse it again.
        if(ledger.Analysed.Count>=NativeOrganicLedger.MaximumAnalysed)
        {
            Warn("organics.analyse.full","The unsold organic data is full; the analysis was not recorded (sell at Vista Genomics first).","analyse",organic,
                new(){["analysed"]=ledger.Analysed.Count.ToString(CultureInfo.InvariantCulture),["maximum"]=NativeOrganicLedger.MaximumAnalysed.ToString(CultureInfo.InvariantCulture)});
            throw new NativeDataException(409,"The unsold organic data is full.");
        }
        var value=table?.Value(organic,"analyse")??0;
        var record=new NativeOrganicAnalysis{SystemAddress=active.BodyAddress&SystemMask,BodyAddress=active.BodyAddress,OrganicId=organic,Value=value,
            AnalysedUnix=clock(),Locations=[..active.Locations]};
        ledger.Active=null;
        ledger.Add(record);
        Info("organics.analyse","Organic analysis recorded.","analyse",organic,new(){["body"]=Number(record.BodyAddress),["value"]=Number(value)});
        return NativeDataReply.Json(AnalysedReply(ledger,record));
    }

    private static JsonObject AnalysedReply(NativeOrganicLedger ledger,NativeOrganicAnalysis record)=>new()
    {
        // EVIDENCE: value is a JSON string in the analyse reply (numbers in list and sell).
        ["value"]=record.Value.ToString(CultureInfo.InvariantCulture),
        ["sample"]=SampleJson(record.OrganicId,record.BodyAddress,record.Locations,record.AnalysedUnix),["knownOrganics"]=Known(ledger,record.BodyAddress),
    };

    /// <summary>The reply when a request cannot be applied: the active sample of that species (or an empty one on its last known body).</summary>
    private static JsonObject StateReply(AccountState account,long organic,long? analysed,NativeOrganicsTable? table,bool withKnown)
    {
        var ledger=account.NativeOrganics;
        var active=ledger?.Active is {} running&&running.OrganicId==organic?running:null;
        var bodyAddress=active?.BodyAddress??ledger?.Active?.BodyAddress??account.NativeSave?.Profile.CurrentSystem??0;
        var reply=new JsonObject{["sample"]=SampleJson(organic,bodyAddress,active?.Locations??[],analysed)};
        if(withKnown)reply["knownOrganics"]=Known(ledger,bodyAddress);
        return reply;
    }

    private static JsonObject SampleJson(long organic,ulong bodyAddress,IReadOnlyList<string> locations,long? analysed)
    {
        var points=new JsonObject();
        foreach(var key in locations)points[key]=1;
        return new JsonObject
        {
            ["organic_id"]=organic,["systemaddress"]=bodyAddress&SystemMask,["bodyAddr"]=bodyAddress,["sampleLocations"]=points,
            ["analysisDate"]=analysed is {} unix?Date(unix):null,
        };
    }

    /// <summary>knownOrganics of one body: the species this commander logged there (discoveryData), analysed and sold ids. totalExpected/unlogged
    /// are omitted (no biological signal count is known; spec 3.3 leaves their meaning open).</summary>
    private static JsonObject Known(NativeOrganicLedger? ledger,ulong bodyAddress)
    {
        var discovery=new JsonObject();
        var analysed=new JsonArray();var sold=new JsonArray();
        if(ledger is not null)
        {
            foreach(var entry in ledger.Logged.Where(value=>value.BodyAddress==bodyAddress))
                discovery[entry.OrganicId.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["organic_id"]=entry.OrganicId};
            foreach(var id in ledger.Analysed.Where(value=>value.BodyAddress==bodyAddress).Select(value=>value.OrganicId)
                .Concat(ledger.Sold.Where(value=>value.BodyAddress==bodyAddress).Select(value=>value.OrganicId)).Distinct())analysed.Add(id);
            foreach(var id in ledger.Sold.Where(value=>value.BodyAddress==bodyAddress).Select(value=>value.OrganicId).Distinct())sold.Add(id);
        }
        return new JsonObject{["discoveryData"]=discovery,["analysed"]=analysed,["sold"]=sold};
    }

    // ------------------------------------------------------------------ Vista Genomics

    private static NativeDataReply TradeList(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body,NativeOrganicsTable? table)
    {
        NativeProfileData.Verb(method,"GET");
        NativeProfileData.NoBody(body);
        var save=NativeStationModel.Current(account);
        NativeStationModel.RequireCommander(save,query);
        var start=query.ContainsKey("startrow")?(int)NativeStationModel.Long(query,"startrow",0,int.MaxValue):0;
        var rows=query.ContainsKey("rows")?(int)NativeStationModel.Long(query,"rows",0,MaximumRows):MaximumRows;
        var items=(account.NativeOrganics?.Analysed??[]).Select(record=>Item(record,table,"list")).ToArray();
        var systems=Group(items).ToArray();
        var list=new JsonObject();
        foreach(var system in systems.Skip(start).Take(rows))list[Number(system.Key)]=SystemBlock(account,save,system.Key,system.Value,listed:true);
        return NativeDataReply.Json(new JsonObject
        {
            ["totalCount"]=items.Length,["totalValue"]=items.Sum(item=>item.Value),["totalDiscoveryBonus"]=0,["sampleList"]=list,["totalResults"]=systems.Length,
        });
    }

    private static NativeDataReply TradeSell(DatabaseState state,AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,EconomyMarket?> market,Func<long> clock,NativeOrganicsTable? table,NativeRankPolicy? ranks)
    {
        NativeProfileData.Verb(method,"PUT");
        if(query.TryGetValue("verbose",out var verbose)&&verbose is not("0" or "1"))throw new NativeDataException(400,"Invalid native field: verbose");
        var marketId=NativeStationModel.ULong(query,"marketId");
        var selection=Selection(body);
        NativeCombatServices.RequireAlive(account);
        var save=NativeStationModel.Current(account);
        NativeStationModel.RequireCommanderAt(save,marketId);
        if(account.NativeFleetCarrier.ByMarket(marketId) is {} carrier)
        {
            if(carrier.Crew?.GetValueOrDefault("vistagenomics") is not {Enabled:true})
                throw new NativeDataException(409,"This fleet carrier has no active Vista Genomics crew.");
        }
        else if(market(save.Profile.CurrentSystem,marketId) is not {} station)
            // The exploration-sale rule: a market the pack cannot resolve (galaxy-store or colony stations, no pack) is not refused, only logged.
            Warn("organics.sell.market-unknown","The docked market is not in the pack; Vista Genomics is assumed.","sell",0,new(){["market"]=Number(marketId)});
        else if(!station.HasService("Vista Genomics"))throw new NativeDataException(409,"This market has no Vista Genomics office.");
        var ledger=account.NativeOrganics??=new();
        var saleKey=Number(marketId)+"|"+Convert.ToHexString(SHA256.HashData(body));
        var sold=new List<(NativeOrganicAnalysis Record,Priced Item)>();
        var world=state.NativeOrganics;
        // Indexes built once per sale (selection × ledger and × world stay linear): the first unsold record of each (body, species), as a scan
        // in list order found it; the records already taken by this sale; the world's (body, species) pairs already sold once.
        var unsold=new Dictionary<(ulong,long),NativeOrganicAnalysis>();
        foreach(var record in ledger.Analysed)unsold.TryAdd((record.BodyAddress,record.OrganicId),record);
        var taken=new HashSet<NativeOrganicAnalysis>(ReferenceEqualityComparer.Instance);
        var firstSold=world?.Index()??[];
        // POLICY (fail closed): the world ledger holds at most NativeOrganicWorld.Maximum pairs; a pair that no longer fits is not first (no ×5),
        // logged once per sale, so a full ledger can never pay the bonus again for a pair already sold.
        var room=NativeOrganicWorld.Maximum-(world?.FirstSold.Count??0);
        var full=false;
        var unpriced=0;
        foreach(var (system,bodyAddress,organic) in selection)
        {
            if((bodyAddress&SystemMask)!=system)continue;
            if(!unsold.TryGetValue((bodyAddress,organic),out var record))continue;
            if(!taken.Add(record))continue;
            var item=Item(record,table,"sell");
            // A missing price is recoverable. Preserve the analysis and its first-sale eligibility.
            if(item.Value<=0){unpriced++;continue;}
            // D1: the first seller of this species from this body on this server (world-level) is paid value + 4 × value.
            var first=!firstSold.Contains((bodyAddress,organic));
            if(first&&room<=0){first=false;full=true;}
            if(first)room--;
            sold.Add((record,item with{Bonus=first?checked(item.Value*(FirstSellerMultiplier-1)):0,First=first}));
        }
        if(unpriced>0)Warn("organics.sell.unpriced","Unpriced analyses remain available for sale.","sell",0,
            new(){["items"]=unpriced.ToString(CultureInfo.InvariantCulture)});
        if(full)Warn("organics.world.full","The server's first-sale ledger is full; a first sale was paid without the discovery bonus.","sell",0,
            new(){["maximum"]=NativeOrganicWorld.Maximum.ToString(CultureInfo.InvariantCulture)});
        if(sold.Count==0)
        {
            // A retried sale after the committed one answers the same reply (the exploration rule); otherwise the official empty-voucher pattern: earnings 0.
            if(ledger.LastSale is {} last&&last.Key==saleKey&&Math.Abs(clock()-last.Unix)<=SaleReplaySeconds)
            {
                if(NativeOrganicSaleReplays.Find(last) is {} replay)return new(200,NativeWallet.WithBalance(replay,save.Snapshot.Credits));
                Warn("organics.sell.replay-lost","A retried sale's first reply is no longer held (a restart since a large sale); earnings 0 were answered.","sell",0,
                    new(){["market"]=Number(marketId)});
            }
            if(unpriced==0)Warn("organics.sell.empty","A sale named no unsold analysis; earnings 0 were answered.","sell",0,new(){["market"]=Number(marketId),["listed"]=selection.Count.ToString(CultureInfo.InvariantCulture)});
            return NativeDataReply.Json(new JsonObject
            {
                ["earnings"]=0,["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,["crew"]=new JsonArray(),["organicsSold"]=new JsonObject(),
                ["organicsDiscovered"]=new JsonObject(),["totalResults"]=0,["totalDiscoveryBonus"]=0,
            });
        }
        var gross=sold.Aggregate(0L,(sum,row)=>checked(sum+row.Item.Value+row.Item.Bonus));
        var settlement=NativeProfileImport.Voucher(account,gross);
        var credits=checked(save.Snapshot.Credits+settlement.Credited);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        // The wage totals, the ledgers and the counters change only after the save commit succeeded; the enclosing StateStore transaction persists all.
        NativeProfileImport.Pay(account,settlement);
        ledger.MarkSold(sold.Select(row=>row.Record).ToArray());
        // First pairs were checked against the index above and are distinct (one record per pair), and room bounded their count.
        foreach(var (record,_) in sold.Where(row=>row.Item.First))(state.NativeOrganics??=new()).FirstSold.Add(new(){BodyAddress=record.BodyAddress,OrganicId=record.OrganicId});
        NativeRanks.OrganicSale(account,ranks??NativeRankPolicy.Disabled,gross);
        var bonus=sold.Sum(row=>row.Item.Bonus);
        NativeCommanderStatistics.OrganicsSold(account,sold.Count,settlement.Credited,sold.Count(row=>row.Item.First),bonus);
        var crew=new JsonArray();
        foreach(var wage in settlement.Wages)crew.Add(new JsonObject{["id"]=wage.Member.Id,["wage"]=wage.Amount,["total"]=wage.Member.TotalWages});
        var soldBlocks=new JsonObject();var discovered=new JsonObject();
        var groups=Group(sold.Select(row=>row.Item)).ToArray();
        foreach(var group in groups)soldBlocks[Number(group.Key)]=SystemBlock(account,save,group.Key,group.Value,listed:false);
        foreach(var row in sold.Where(row=>row.Item.First))
        {
            var bodyKey=Number(row.Record.BodyAddress);
            var entry=discovered[bodyKey] as JsonObject??new JsonObject();
            entry[row.Record.OrganicId.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["organic_id"]=row.Record.OrganicId,["discoveryBonus"]=row.Item.Bonus};
            discovered[bodyKey]=entry;
        }
        var reply=NativeDataReply.Json(new JsonObject
        {
            ["earnings"]=settlement.Credited,["credits"]=credits,["debt"]=save.Profile.Debt,["crew"]=crew,["organicsSold"]=soldBlocks,
            ["organicsDiscovered"]=discovered,["totalResults"]=groups.Length,["totalDiscoveryBonus"]=bonus,
        });
        ledger.LastSale=NativeOrganicSaleReplays.Record(saleKey,clock(),reply.Payload);
        Info("organics.sell","Organic data sold.","sell",0,new(){["market"]=Number(marketId),["items"]=sold.Count.ToString(CultureInfo.InvariantCulture),
            ["value"]=Number(gross),["bonus"]=Number(bonus),["earnings"]=Number(settlement.Credited)});
        return reply;
    }

    /// <summary>One priced analysis: the table's value of the species (the stored analyse value when the table lacks it).</summary>
    internal sealed record Priced(ulong System,ulong Body,long OrganicId,long Value,long AnalysedUnix,NativeOrganicsTable.Species? Species)
    {
        internal long Bonus{get;init;}
        internal bool First{get;init;}
    }
    private static Priced Item(NativeOrganicAnalysis record,NativeOrganicsTable? table,string route)
    {
        var species=table?.Find(record.OrganicId);
        if(species is null)table?.Value(record.OrganicId,route);
        return new(record.SystemAddress,record.BodyAddress,record.OrganicId,Price(record,species),record.AnalysedUnix,species);
    }
    /// <summary>The ONE value rule of an analysis for trade/list, trade/sell and the death loss (vouchersLost.organic): the species table's current
    /// value, else the value stored at the analysis.</summary>
    internal static long Price(NativeOrganicAnalysis record,NativeOrganicsTable? table)=>Price(record,table?.Find(record.OrganicId));
    private static long Price(NativeOrganicAnalysis record,NativeOrganicsTable.Species? species)=>species?.Value??record.Value;
    private static IEnumerable<KeyValuePair<ulong,Priced[]>> Group(IEnumerable<Priced> items)=>
        items.GroupBy(item=>item.System).OrderBy(group=>group.Key).Select(group=>new KeyValuePair<ulong,Priced[]>(group.Key,group.ToArray()));

    /// <summary>One system block of list (genera/species as objects keyed "0".., counters 0) or sell (arrays, D1 counters, sampleCount 3 per item).</summary>
    private static JsonObject SystemBlock(AccountState account,NativeCommanderSave save,ulong system,Priced[] items,bool listed)
    {
        var organics=new JsonObject();
        foreach(var body in items.GroupBy(item=>item.Body).OrderBy(group=>group.Key))
        {
            var entries=new JsonObject();
            foreach(var item in body.OrderBy(item=>item.OrganicId))
            {
                var entry=new JsonObject{["analysisDate"]=Date(item.AnalysedUnix),["value"]=item.Value};
                if(item.Bonus>0)entry["discoveryBonus"]=item.Bonus;
                entry["organic"]=new JsonObject
                {
                    ["name"]=item.Species is {} known?"Codex_Ent_"+known.Variant+"_Name":"",["genus"]=item.Species?.Genus??"",["rarity"]=item.Value,
                    ["id"]=item.OrganicId,["codexDiscoveryId"]=item.Species?.CodexId??0,
                };
                entries[item.OrganicId.ToString(CultureInfo.InvariantCulture)]=entry;
            }
            organics[Number(body.Key)]=entries;
        }
        var genera=items.Select(item=>item.Species?.Genus??"").Where(name=>name.Length>0).Distinct().ToArray();
        var species=items.Select(item=>item.OrganicId%1_000_000).Distinct().ToArray();
        var firsts=items.Count(item=>item.First);
        var bonus=items.Sum(item=>item.Bonus);
        var block=new JsonObject
        {
            ["systemKey"]=SystemKey(account,save,system),["discoveries"]=listed?0:firsts,["discoveryBonus"]=listed?0:bonus,["value"]=items.Sum(item=>item.Value),
            ["count"]=items.Length,["organics"]=organics,
        };
        if(listed)
        {
            var g=new JsonObject();for(var i=0;i<genera.Length;i++)g[i.ToString(CultureInfo.InvariantCulture)]=genera[i];
            var s=new JsonObject();for(var i=0;i<species.Length;i++)s[i.ToString(CultureInfo.InvariantCulture)]=species[i];
            block["genera"]=g;block["species"]=s;block["firstOnBodyCount"]=0;block["firstInSystem"]=false;block["sampleCount"]=0;
        }
        else
        {
            block["genera"]=new JsonArray(genera.Select(name=>(JsonNode)JsonValue.Create(name)!).ToArray());
            block["species"]=new JsonArray(species.Select(id=>(JsonNode)JsonValue.Create(id)).ToArray());
            block["firstOnBodyCount"]=firsts;block["firstInSystem"]=firsts>0;block["sampleCount"]=SamplesNeeded*items.Length;
        }
        return block;
    }

    /// <summary>The pinned key rule of the other routes (the saved key for the current system, else the table's key or address ^ 1); a system without
    /// an official key is logged (a list/sell fault does not disconnect).</summary>
    private static string SystemKey(AccountState account,NativeCommanderSave save,ulong system)
    {
        if(save.Profile.CurrentSystem==system)return save.Profile.CurrentSystemKey;
        if(!NativeSystemKeys.HasKey(system))Warn("organics.systemkey.missing","No official system key is known for a listed system; the fallback key is sent.","list",0,new(){["system"]=Number(system)});
        return NativeSystemKeys.Text(system);
    }

    /// <summary>The sale body <c>{"&lt;system&gt;":{"&lt;body&gt;":["&lt;id&gt;", ..]}}</c> (ids as strings, as captured, or numbers).</summary>
    internal static List<(ulong System,ulong Body,long OrganicId)> Selection(byte[] body)
    {
        if(body.Length is 0 or >MaximumSellBody)throw new NativeDataException(400,"Invalid native organic selection.");
        var output=new List<(ulong,ulong,long)>();
        try
        {
            using var document=JsonDocument.Parse(body);
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native organic selection.");
            foreach(var system in document.RootElement.EnumerateObject())
            {
                var systemAddress=Address(system.Name);
                if(system.Value.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native organic selection.");
                foreach(var planet in system.Value.EnumerateObject())
                {
                    var bodyAddress=Address(planet.Name,body:true);
                    if(planet.Value.ValueKind!=JsonValueKind.Array)throw new NativeDataException(400,"Invalid native organic selection.");
                    foreach(var item in planet.Value.EnumerateArray())
                    {
                        long id=item.ValueKind switch
                        {
                            JsonValueKind.String when long.TryParse(item.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var text)=>text,
                            JsonValueKind.Number when item.TryGetInt64(out var number)=>number,
                            _=>0,
                        };
                        if(id<=0)throw new NativeDataException(400,"Invalid native organic selection.");
                        output.Add((systemAddress,bodyAddress,id));
                    }
                }
            }
        }
        catch(JsonException){throw new NativeDataException(400,"Invalid native organic selection.");}
        return output;
    }
    private static ulong Address(string text,bool body=false)=>ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0&&(body||value<=SystemMask)
        ?value:throw new NativeDataException(400,"Invalid native organic selection.");

    // ------------------------------------------------------------------ death

    /// <summary>A commander death (ship or off-ship, wherever vouchers are forfeited): the active sample and every analysed, unsold record are lost.
    /// Returns the lost value (deathReport vouchersLost.organic). Never throws.</summary>
    internal static long Died(AccountState account,NativeOrganicsTable? table=null)
    {
        try
        {
            if(account.NativeOrganics is not {} ledger||ledger.Active is null&&ledger.Analysed.Count==0)return 0;
            var lost=ledger.Analysed.Aggregate(0L,(sum,record)=>NativeWallet.Saturate(sum,Price(record,table)));
            var count=ledger.Analysed.Count;
            ledger.Active=null;ledger.Analysed=[];
            OfflineDiagnostics.Current?.Write("info",Category,"organics.death.lost","Unsold organic data was lost with the commander.",
                new Dictionary<string,string?>{["analyses"]=count.ToString(CultureInfo.InvariantCulture),["value"]=Number(lost)});
            return lost;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning",Category,"organics.death.failed","Organic data could not be cleared at the death; the death is unaffected.",exception:error);
            return 0;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static long OrganicId(IReadOnlyDictionary<string,string> query)=>
        query.TryGetValue("organicId",out var text)&&long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id is >0 and <=uint.MaxValue?id:0;
    internal static string Date(long unix)=>DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,NativeScannableLedger.MaximumUnix)).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static void Info(string name,string message,string route,long organic,Dictionary<string,string?>? fields=null)=>Write("info",name,message,route,organic,fields);
    private static void Warn(string name,string message,string route,long organic,Dictionary<string,string?>? fields=null)=>Write("warning",name,message,route,organic,fields);
    private static void Write(string level,string name,string message,string route,long organic,Dictionary<string,string?>? fields)
    {
        fields??=[];
        fields["route"]=route;
        if(organic>0)fields["organicId"]=Number(organic);
        OfflineDiagnostics.Current?.Write(level,Category,name,message,fields);
    }
}

/// <summary>
/// The organics request field <c>location</c>: "bx, by, bz, masscode, n2, bodyId, x, y, z, a, b, c, flag". EVIDENCE (one official sample, mass code 3):
/// fields 1-3 are the system's boxel coordinates × 2^masscode (5024 = 628 × 8), so the boxel index is the field shifted right by the mass code;
/// fields 1-5 rebuild the system id64 (public layout: mass code in the low 3 bits, then z, y, x boxel indexes of 14−mc, 13−mc, 14−mc bits, then n2 of
/// 11 + 3·mc bits) and field 6 is the body id (bodyAddr = bodyId &lt;&lt; 55 | system). INFERENCE for the other mass codes (the ×2^mc reading): the caller
/// cross-checks the result against the tracked system and logs a mismatch. Fields 7-9 are the planet-local position, echoed as the
/// sampleLocations key in the shortest round-trip form of each number.
/// </summary>
internal static class NativeOrganicLocation
{
    internal sealed record Place(ulong? Body,string? Key);

    internal static Place Parse(string? text,ulong tracked=0)
    {
        if(string.IsNullOrWhiteSpace(text)||text.Length>512)return new(null,null);
        var parts=text.Split(',');
        if(parts.Length<9)return new(null,null);
        string? key=null;
        var position=new double[3];
        var parsed=true;
        for(var i=0;i<3;i++)parsed&=double.TryParse(parts[6+i].Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out position[i])&&double.IsFinite(position[i]);
        if(parsed)key=string.Join(",",position.Select(value=>value.ToString("R",CultureInfo.InvariantCulture)));
        ulong? body=null;
        if(Int(parts[0],out var x)&&Int(parts[1],out var y)&&Int(parts[2],out var z)&&Int(parts[3],out var mc)&&Int(parts[4],out var n2)&&Int(parts[5],out var id)
            &&SystemAddress(x,y,z,(int)mc,n2) is {} system&&id<=511)
            body=((ulong)id<<55)|system;
        return new(body,key);
    }
    private static bool Int(string text,out long value)=>long.TryParse(text.Trim(),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out value)&&value>=0;

    /// <summary>The system id64 of a location's first five fields (cell coordinates × 2^mc), or null when they do not fit the public layout.</summary>
    internal static ulong? SystemAddress(long x,long y,long z,int masscode,long n2)
    {
        if(masscode is <0 or >7)return null;
        var mask=(1L<<masscode)-1;
        if(((x|y|z)&mask)!=0)return null;
        return Id64(masscode,x>>masscode,y>>masscode,z>>masscode,n2);
    }

    /// <summary>Public id64 layout from boxel indexes: masscode (3 bits) | z (14−mc) | y (13−mc) | x (14−mc) | n2 (11 + 3·mc); null when a part does not fit.</summary>
    internal static ulong? Id64(int masscode,long boxelX,long boxelY,long boxelZ,long n2)
    {
        if(masscode is <0 or >7)return null;
        int zBits=14-masscode,yBits=13-masscode,xBits=14-masscode,nBits=11+3*masscode;
        if(boxelX<0||boxelY<0||boxelZ<0||n2<0||boxelZ>=1L<<zBits||boxelY>=1L<<yBits||boxelX>=1L<<xBits||n2>=1L<<nBits)return null;
        ulong value=(ulong)masscode;var shift=3;
        value|=(ulong)boxelZ<<shift;shift+=zBits;
        value|=(ulong)boxelY<<shift;shift+=yBits;
        value|=(ulong)boxelX<<shift;shift+=xBits;
        value|=(ulong)n2<<shift;
        return value;
    }
}

/// <summary>
/// The species table <c>organics-334925.json</c> (format edo-organics/1, built by testing_tools/organics-extractor from the
/// client's organics resource; never committed): <c>{"format", "client", "count", "organics":{"&lt;organicId&gt;":{variant, genus, species, speciesId,
/// codexId, value}}}</c>. Explicit overrides and existing workspace files take precedence over the packaged server catalogue.
/// Without a price, the stored analysis value applies. Zero-valued analyses remain unsold until a price is available.
/// </summary>
internal sealed class NativeOrganicsTable
{
    internal const string Variable="EDO_ORGANICS_TABLE",FileName="organics-334925.json",Format="edo-organics/1";
    internal const long RetrySeconds=30;
    private const int MaximumFile=8*1024*1024,MaximumEntries=16384;
    internal sealed record Species(long OrganicId,string Variant,string Genus,string SpeciesName,long CodexId,long Value);
    private readonly string? path;
    private readonly Func<long> clock;
    private IReadOnlyDictionary<long,Species>? loaded;
    private long nextAttempt=long.MinValue;
    private bool missingReported;
    private readonly HashSet<long> unknownReported=[];

    internal NativeOrganicsTable(string? path,Func<long>? clock=null)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
    internal static NativeOrganicsTable ForWorkspace(string workspace)=>
        Resolve(workspace,AppContext.BaseDirectory,Environment.GetEnvironmentVariable(Variable));
    internal static NativeOrganicsTable Resolve(string workspace,string serverFolder,string? configured)
    {
        if(!string.IsNullOrWhiteSpace(configured))return new(configured);
        var local=Path.Combine(Path.GetFullPath(workspace),"native-resources",FileName);
        var bundled=Path.Combine(serverFolder,FileName);
        return new(File.Exists(local)||!File.Exists(bundled)?local:bundled);
    }
    internal static NativeOrganicsTable FromEntries(IEnumerable<Species> entries)=>new(null){loaded=entries.ToDictionary(entry=>entry.OrganicId)};

    internal Species? Find(long organicId)=>Table() is {} table&&table.TryGetValue(organicId,out var found)?found:null;
    /// <summary>The species value, or 0 with a warning (once per id) when the table lacks it.</summary>
    internal long Value(long organicId,string route)
    {
        if(Find(organicId) is {} found)return found.Value;
        lock(unknownReported)
            if(loaded is not null&&unknownReported.Count<1024&&unknownReported.Add(organicId))
                OfflineDiagnostics.Current?.Write("warning","business.organics","organics.table.unknown","An organic id is not in the species table; its value is 0.",
                    new Dictionary<string,string?>{["organicId"]=organicId.ToString(CultureInfo.InvariantCulture),["route"]=route});
        return 0;
    }
    private IReadOnlyDictionary<long,Species>? Table()
    {
        if(loaded is not null)return loaded;
        if(path is null||!File.Exists(path))
        {
            if(!missingReported){missingReported=true;OfflineDiagnostics.Current?.Write("warning","business.organics","organics.table.missing",
                "The organics species table is not installed; organic values are 0 (build it with testing_tools/organics-extractor).");}
            return null;
        }
        var now=clock();
        if(now<nextAttempt)return null;
        try
        {
            var file=new FileInfo(path);
            if(file.Length>MaximumFile)throw new InvalidDataException("The organics table exceeds its bound.");
            loaded=Parse(File.ReadAllBytes(path));
            OfflineDiagnostics.Current?.Write("info","business.organics","organics.table.loaded","The organics species table was loaded.",
                new Dictionary<string,string?>{["count"]=loaded.Count.ToString(CultureInfo.InvariantCulture),["sha256"]=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))});
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            nextAttempt=now+RetrySeconds;
            OfflineDiagnostics.Current?.Write("warning","business.organics","organics.table.invalid","The organics species table is invalid; organic values are 0.",exception:error);
        }
        return loaded;
    }
    internal static IReadOnlyDictionary<long,Species> Parse(byte[] content)
    {
        using var document=JsonDocument.Parse(content);
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format
            ||!root.TryGetProperty("organics",out var organics)||organics.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("The organics table has an unsupported shape.");
        var output=new Dictionary<long,Species>();
        foreach(var entry in organics.EnumerateObject())
        {
            if(output.Count>=MaximumEntries)throw new InvalidDataException("The organics table holds too many entries.");
            if(!long.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id is <=0 or >uint.MaxValue)
                throw new InvalidDataException("The organics table holds an invalid id.");
            var value=entry.Value;
            var species=new Species(id,Text(value,"variant"),Text(value,"genus"),Text(value,"species"),value.GetProperty("codexId").GetInt64(),value.GetProperty("value").GetInt64());
            if(species.Value is <0 or >1_000_000_000||species.CodexId<0||species.Variant.Length==0)throw new InvalidDataException("The organics table holds an invalid entry.");
            output[id]=species;
        }
        if(root.TryGetProperty("count",out var count)&&count.GetInt32()!=output.Count)throw new InvalidDataException("The organics table count does not match its entries.");
        return output;
    }
    private static string Text(JsonElement value,string name)=>value.GetProperty(name).GetString() is {Length:<=128} text&&text.All(c=>c is >=' ' and <='~')
        ?text:throw new InvalidDataException("The organics table holds an invalid "+name+".");
}

/// <summary>A commander's exobiology state (not part of the savegame); null in older state files and until the first organic request.</summary>
public sealed class NativeOrganicLedger
{
    internal const int MaximumLogged=65_536,MaximumAnalysed=4096,MaximumSold=65_536,MaximumKey=96;
    /// <summary>The species in progress (log + samples), or null.</summary>
    public NativeOrganicSample? Active{get;set;}
    /// <summary>Every (body, species) this commander logged, oldest first (knownOrganics.discoveryData).</summary>
    public List<NativeOrganicKey> Logged{get;set;}=[];
    /// <summary>Analysed, unsold data, oldest first (trade/list); lost at a death.</summary>
    public List<NativeOrganicAnalysis> Analysed{get;set;}=[];
    /// <summary>Sold analyses (knownOrganics.sold; a retried analyse answers them).</summary>
    public List<NativeOrganicAnalysis> Sold{get;set;}=[];
    /// <summary>The last committed sale (a timed-out client repeats it; the first reply is answered again).</summary>
    public NativeOrganicSale? LastSale{get;set;}

    internal void Log(ulong body,long organic)
    {
        if(Logged.Any(value=>value.BodyAddress==body&&value.OrganicId==organic))return;
        Logged.Add(new(){BodyAddress=body,OrganicId=organic});
        if(Logged.Count>MaximumLogged)Logged.RemoveRange(0,Logged.Count-MaximumLogged);
    }
    internal NativeOrganicAnalysis? Find(ulong body,long organic)=>
        Analysed.Concat(Sold).FirstOrDefault(value=>value.BodyAddress==body&&value.OrganicId==organic);
    /// <summary>The newest analysis, unsold or sold (the latest AnalysedUnix; on a tie the one recorded last).</summary>
    internal NativeOrganicAnalysis? LastAnalysis()
    {
        NativeOrganicAnalysis? newest=null;
        foreach(var value in Sold.Concat(Analysed))if(newest is null||value.AnalysedUnix>=newest.AnalysedUnix)newest=value;
        return newest;
    }
    /// <summary>Adds an unsold analysis. Never trims: the caller refuses a new analysis at <see cref="MaximumAnalysed"/> (unsold data is never dropped).</summary>
    internal void Add(NativeOrganicAnalysis record)
    {
        if(Analysed.Count>=MaximumAnalysed)throw new InvalidOperationException("The unsold organic data is full.");
        Analysed.Add(record);
    }
    /// <summary>Moves sold records from Analysed to Sold, in the given order (the sold history keeps the newest MaximumSold).</summary>
    internal void MarkSold(IReadOnlyCollection<NativeOrganicAnalysis> records)
    {
        var set=new HashSet<NativeOrganicAnalysis>(records,ReferenceEqualityComparer.Instance);
        Analysed.RemoveAll(set.Contains);
        Sold.AddRange(records);
        if(Sold.Count>MaximumSold)Sold.RemoveRange(0,Sold.Count-MaximumSold);
    }
    internal static bool Valid(NativeOrganicLedger? ledger)=>ledger is null||ledger.Logged is {Count:<=MaximumLogged} logged&&ledger.Analysed is {Count:<=MaximumAnalysed} analysed
        &&ledger.Sold is {Count:<=MaximumSold} sold
        &&logged.All(value=>value is {OrganicId:>0})
        &&analysed.Concat(sold).All(value=>value is {OrganicId:>0,Locations:{Count:<=NativeOrganicServices.SamplesNeeded}}&&value.Value>=0&&value.AnalysedUnix is >=0 and <=NativeScannableLedger.MaximumUnix
            &&value.Locations.All(ValidKey))
        &&(ledger.Active is null||ledger.Active is {OrganicId:>0,Locations:{Count:>=1 and <=NativeOrganicServices.SamplesNeeded}}&&ledger.Active.Locations.All(ValidKey))
        &&(ledger.LastSale is null||ledger.LastSale is {Key:not null,Reply:not null,ReplyHash:null or {Length:64}});
    private static bool ValidKey(string? key)=>key is {Length:>0 and <=MaximumKey}&&key.All(c=>c is >='0' and <='9' or '.' or ',' or '-' or 'E' or 'e' or '+');
}
public sealed class NativeOrganicSample
{
    public long OrganicId{get;set;}
    public ulong BodyAddress{get;set;}
    /// <summary>The sampleLocations keys ("x,y,z"), first sample first; at most three.</summary>
    public List<string> Locations{get;set;}=[];
    public long LoggedUnix{get;set;}
}
public sealed class NativeOrganicKey
{
    public ulong BodyAddress{get;set;}
    public long OrganicId{get;set;}
}
public sealed class NativeOrganicAnalysis
{
    public ulong SystemAddress{get;set;}
    public ulong BodyAddress{get;set;}
    public long OrganicId{get;set;}
    /// <summary>The species value when analysed (0 without a species table); list and sell prefer the table's current value.</summary>
    public long Value{get;set;}
    public long AnalysedUnix{get;set;}
    public List<string> Locations{get;set;}=[];
}
/// <summary>The last committed sale: the market and SHA-256 of the sale body (<see cref="Key"/>), its time, the SHA-256 of the reply and the reply
/// itself only while it is small (<see cref="NativeOrganicSaleReplays"/>). Older state holds the full reply and no hash; it loads unchanged.</summary>
public sealed class NativeOrganicSale
{
    public string Key{get;set;}="";
    public long Unix{get;set;}
    /// <summary>The first reply when at most <see cref="NativeOrganicSaleReplays.MaximumStoredReply"/> characters, else "" (held in memory only).</summary>
    public string Reply{get;set;}="";
    /// <summary>SHA-256 (hex) of the first reply; null in older state.</summary>
    public string? ReplyHash{get;set;}
}

/// <summary>
/// The replay of a retried trade/sell (a timed-out client repeats the sale within <see cref="NativeOrganicServices.SaleReplaySeconds"/>). POLICY: the
/// state keeps a small reply in full and only the hash of a large one (the state stays small); every reply is also held in memory, content-addressed
/// by its hash (a few recent ones), so a retry is answered with the same bytes (only the balance is that of now). A replay needs the state's sale (key and time, checked by the caller)
/// AND its hash to match, so a rolled-back sale can never be replayed. After a restart a large sale's retry finds no reply: the caller answers the
/// empty-sale pattern (earnings 0, credits unchanged) with a warning; nothing is paid twice either way.
/// </summary>
internal static class NativeOrganicSaleReplays
{
    internal const int MaximumStoredReply=16*1024,MaximumHeld=32;
    private static readonly Dictionary<string,string> held=new(StringComparer.Ordinal);
    private static readonly Queue<string> order=new();

    internal static NativeOrganicSale Record(string key,long unix,string reply)
    {
        var hash=Hash(reply);
        lock(held)
        {
            if(held.TryAdd(hash,reply))
            {
                order.Enqueue(hash);
                while(order.Count>MaximumHeld)held.Remove(order.Dequeue());
            }
        }
        return new(){Key=key,Unix=unix,Reply=reply.Length<=MaximumStoredReply?reply:"",ReplyHash=hash};
    }

    /// <summary>The first reply of this sale, or null when it is no longer held.</summary>
    internal static string? Find(NativeOrganicSale sale)
    {
        if(sale.ReplyHash is null)return sale.Reply.Length>0?sale.Reply:null;   // older state: the full reply was stored
        if(sale.Reply.Length>0&&Hash(sale.Reply)==sale.ReplyHash)return sale.Reply;
        lock(held)return held.TryGetValue(sale.ReplyHash,out var reply)?reply:null;
    }
    private static string Hash(string reply)=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(reply)));
}

/// <summary>World-level exobiology state shared by every commander of this server (OWNER DECISION D1): the (body, species) pairs already sold
/// once. Null in older state and until the first sale; omitted while null.</summary>
public sealed class NativeOrganicWorld
{
    internal const int Maximum=262_144;
    public List<NativeOrganicKey> FirstSold{get;set;}=[];
    /// <summary>The (body, species) pairs as a set, built once per sale.</summary>
    internal HashSet<(ulong,long)> Index()=>FirstSold.Select(value=>(value.BodyAddress,value.OrganicId)).ToHashSet();
    internal static bool Valid(NativeOrganicWorld? world)=>world is null||world.FirstSold is {Count:<=Maximum} sold&&sold.All(value=>value is {OrganicId:>0});
}
