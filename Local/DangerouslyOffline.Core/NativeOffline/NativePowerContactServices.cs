using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Powerplay S1 write routes (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0, §2.2; POWERPLAY-PACK.md "Pledge and the Power Contact"):
/// PUT powerplay2/pledge, powerplay2/unpledge, powerplay2/commodity/collect|deliver and powerplay2/microresource/collect|deliver.
/// <para>EVIDENCE (client 334925, static, read-only): the six PUT routes and their builders (§2.2). The pledge reply goes to the reputation parser
/// (manager vtable 0x52976F0 + 0x88 = 257A9C0), so it is answered with the commander/reputation document. The unpledge and the commodity collect
/// replies go to a cargo-side parser (+0x140); the collect reply also to the quota parser 1F3E0E0 (commodityQuota, commodityQuotaRefresh as an
/// absolute unix time). The microresource routes belong to the microresource manager, whose reply parser reads <c>locker</c>.</para>
/// <para>INFERRED: the contact query members (<c>resourceId</c>, <c>qty</c>, <c>finalQty</c>); the cargo document (credits, debt, inventory,
/// lastModified) and the locker document. POLICY: every refusal is soft (200, nothing changed, the current document, a <c>powerplay.*.refused</c>
/// row; §0 D1); <c>EDO_POWERPLAY_CONTACT=probe</c> turns the four contact routes into logging 200-no-change stubs (§0 D2).</para>
/// </summary>
internal static class NativePowerContactServices
{
    private const string Root="/2.0/elite/powerplay2/";
    internal const string PledgePath=Root+"pledge",UnpledgePath=Root+"unpledge",CollectPath=Root+"commodity/collect",DeliverPath=Root+"commodity/deliver",
        ResourceCollectPath=Root+"microresource/collect",ResourceDeliverPath=Root+"microresource/deliver";
    internal static readonly IReadOnlySet<string> Paths=new HashSet<string>(StringComparer.Ordinal){PledgePath,UnpledgePath,CollectPath,DeliverPath,ResourceCollectPath,ResourceDeliverPath};

    /// <summary>POLICY (§0 D8, D12; INFERRED "a limited number every 30 minutes"): units per window, the window, data hand-ins per weekly turn.</summary>
    internal const int CommodityQuota=25,ResourceQuota=10,DataHandInsPerTurn=50;
    internal const long QuotaWindowSeconds=1800;
    /// <summary>POLICY bounds: collect-ledger rows, units per request, contribution rows of the shared world.</summary>
    internal const int MaximumCollectRows=64,MaximumUnits=1000,MaximumContributions=2048;
    internal const string ContributionFormat="edo-ppc/1";

    /// <summary>What a contact call needs from the host (all delegates: the routes stay testable without packs).</summary>
    internal sealed record Context(long Now,Func<uint,bool> Served,NativePowerplayCatalogue Catalogue,Func<ulong,NativePowerplayAssignments.Control?> Control,
        Func<ulong,ulong,bool> ContactAt,Func<NativeDataReply> Reputation,NativePowerplayPolicy Policy)
    {
        /// <summary>The served rank table (the pledge fallback header's rankPower); null: rank 0.</summary>
        internal NativePowerplayRanks.Table? Ranks{get;init;}
        /// <summary>Stores an in-game letter (subject, text) and announces it after the commit; null: stored only.</summary>
        internal Action<string,string>? Mail{get;init;}
    }

    internal static NativeDataReply? Handle(DatabaseState state,AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Context context)
    {
        if(!Paths.Contains(path))return null;
        NativeProfileData.OwnCommander(account,query);
        NativeProfileData.Verb(method,"PUT");
        if(path is ResourceCollectPath or ResourceDeliverPath&&body.Length>0)
            query=ResourceFields(query,body);
        Probe(path,query,body.Length);
        var policy=context.Policy;
        // One policy for the whole call: the award (NativePowerplayMerits.Award) reads the same merit rate as the rules here.
        using var scope=NativePowerplayPolicy.Use(policy);
        try{return Route(state,account,path,query,context);}
        catch(NativeDataException error)when(error.Status==409)
        {
            // Soft (§0 D1): a save refusal (no vessel, a bound) becomes 200 with the unchanged document, never a failed reply on these routes.
            Refused(path[Root.Length..].Replace('/','.'),"save_refused:"+error.Message);
            // The pledge reply goes to the reputation parser (257A9C0): without a save the full document cannot be built, so its Powerplay header.
            if(path==PledgePath)return NativeDataReply.Json(Header(account,context));
            return path is ResourceCollectPath or ResourceDeliverPath?Locker(account,null):Cargo(account,context.Now);
        }
    }

    private static NativeDataReply Route(DatabaseState state,AccountState account,string path,IReadOnlyDictionary<string,string> query,Context context)
    {
        var policy=context.Policy;
        switch(path)
        {
            case PledgePath:
            {
                var power=uint.TryParse(query.GetValueOrDefault("powerId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id:0;
                var result=NativePowerplayPledge.Pledge(account,power,context.Now,context.Served,policy,"game");
                // The game shows the power as joined until its menu is closed, whatever the reply says: a refusal is explained by an in-game letter.
                if(result.Outcome==NativePowerplayPledge.Outcome.Refused)PledgeRefusedMail(account,result.Reason,context);
                if(account.NativePowerplay.PowerId!=0)NativePowerplayAssignments.Refresh(account,context.Now);
                return context.Reputation();
            }
            case UnpledgePath:
                NativePowerplayPledge.Leave(account,context.Now,context.Served,policy,"game");
                return Cargo(account,context.Now);
        }
        if(!policy.Contact)return path is ResourceCollectPath or ResourceDeliverPath?Locker(account,null):Cargo(account,context.Now);
        return path switch
        {
            CollectPath=>Collect(account,query,context),
            DeliverPath=>Deliver(state,account,query,context),
            ResourceCollectPath=>ResourceCollect(account,query,context),
            _=>ResourceDeliver(state,account,query,context),
        };
    }

    private static void PledgeRefusedMail(AccountState account,string? reason,Context context)
    {
        var send=context.Mail??((subject,text)=>NativeChatCommands.ServerMail(account,subject,text,context.Now));
        var until=DateTimeOffset.FromUnixTimeSeconds(NativePowerplayPledge.LockedUntil(account.NativePowerplay,context.Policy)).UtcDateTime.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture);
        send(TerminalLanguage.Tr("Присяга не принята","Pledge not accepted"),reason=="locked"
            ?string.Format(CultureInfo.InvariantCulture,TerminalLanguage.Tr("После смены державы действует пауза. Присягнуть снова можно с {0} UTC.","There is a pause after changing Powers. You can pledge again from {0} UTC."),until)
            :TerminalLanguage.Tr("Этой державе присягнуть нельзя: сервер её не обслуживает.","You cannot pledge to this Power: the server does not serve it."));
    }

    /// <summary>Only business fields. Never copy credentials, arbitrary query fields or the raw body.</summary>
    private static void Probe(string path,IReadOnlyDictionary<string,string> query,int bodyBytes)
    {
        var fields=new Dictionary<string,string?>{["route"]=path,["bodyBytes"]=bodyBytes.ToString(CultureInfo.InvariantCulture)};
        foreach(var key in new[]{"marketId","powerId","commodityName","resourceId","qty","finalQty"})
            if(query.TryGetValue(key,out var value)&&value.Length<=64&&value.All(char.IsAsciiLetterOrDigit))fields["q."+key]=value;
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.route.probe","A Powerplay write route was called.",fields);
    }

    // ---------------------------------------------------------------- commodities

    private sealed record Station(ulong System,ulong Market,NativePowerplayAssignments.Control? Control);

    /// <summary>The docked station when it serves a Power Contact (§0 D13: pack service Powerplay, not a fleet carrier), else null (logged).</summary>
    private static Station? Contact(AccountState account,Context context,string action)
    {
        var save=NativeStationModel.Current(account);
        if(NativeStationModel.DockedMarket(save) is not {} market){Refused(action,"not_docked");return null;}
        var system=save.Profile.CurrentSystem;
        if(!context.ContactAt(system,market)){Refused(action,"no_power_contact");return null;}
        return new(system,market,context.Control(system));
    }

    private static NativeDataReply Collect(AccountState account,IReadOnlyDictionary<string,string> query,Context context)
    {
        const string Action="collect";
        if(!NativePowerplayAssignments.Pledged(account,context.Served))return Soft(Action,"not_pledged",Cargo(account,context.Now));
        var ledger=account.NativePowerplay;NativePowerplayPledge.Repair(ledger);
        if(Contact(account,context,Action) is not {} station)return Cargo(account,context.Now);
        if(!Commodity(query,out var symbol)||context.Catalogue.Powers.GetValueOrDefault(ledger.PowerId) is not {} commodities||!commodities.Contains(symbol))
            return Soft(Action,"not_a_power_commodity",Cargo(account,context.Now));
        // EVIDENCE (client text): Stronghold systems give all three; a Fortified system gives the Acquisition commodity only.
        var state=station.Control is {PowerId:var owner} control&&owner==ledger.PowerId?control.State:null;
        var allowed=state switch{"Stronghold"=>true,"Fortified"=>symbol==commodities.Acquisition,_=>false};
        if(!allowed)return Soft(Action,"not_a_source_system",Cargo(account,context.Now));
        var requested=Units(query,"qty");
        var save=NativeStationModel.Current(account);var ship=NativeStationModel.CurrentShip(save);
        long Held()=>ship.Cargo.Where(row=>row.Commodity==symbol&&!NativeCargoDocuments.IsMission(row)).Sum(row=>(long)row.Quantity);
        var held=Held();
        if(Replay(Action,query,held,held+requested) is {} replayed)return Soft(Action,replayed,Cargo(account,context.Now),info:replayed=="replayed");
        var left=QuotaLeft(ledger.CommodityQuotaUsed,ledger.CommodityQuotaWindow,CommodityQuota,context.Now);
        var space=NativeStationModel.CargoCapacity(ship)-ship.Cargo.Sum(row=>(long)row.Quantity);
        var units=(int)Math.Min(requested,Math.Min(left,Math.Max(0,space)));
        if(units<=0)return Soft(Action,left<=0?"quota_used":"no_cargo_space",Cargo(account,context.Now));
        var commander=save.Snapshot.CommanderNativeId;
        var cargo=NativeStationModel.MergeCargo([..ship.Cargo,new NativeCargoSnapshot{Commodity=symbol,Owner=commander,Quantity=(uint)units,TotalValue=0,
            Origin=station.Market,PowerplayOrigin=station.System,Marked=0}]);
        NativeStationModel.Commit(account,NativeStationModel.WithShip(save,ship with{Cargo=cargo},save.Snapshot.Credits));
        (ledger.CommodityQuotaUsed,ledger.CommodityQuotaWindow)=Take(ledger.CommodityQuotaUsed,ledger.CommodityQuotaWindow,units,context.Now);
        ledger.Collected.Add(new(){Commodity=symbol,OriginSystem=station.System,OriginPowerId=ledger.PowerId,Epoch=ledger.Pledges,Units=units});
        if(ledger.Collected.Count>MaximumCollectRows)ledger.Collected.RemoveRange(0,ledger.Collected.Count-MaximumCollectRows);
        if(state=="Stronghold"&&(context.Policy.TrialAssignments||ledger.Assignments.Any(x=>x.LocalTrial&&x.Activity==NativePowerplayAssignments.TransportActivity)))
            NativePowerplayAssignments.Advance(account,NativePowerplayAssignments.TransportActivity,units,NativePowerplayMerits.Class.Reinforcement,context.Now);
        Done(Action,("units",units),("requested",requested));
        return Cargo(account,context.Now);
    }

    private static NativeDataReply Deliver(DatabaseState state,AccountState account,IReadOnlyDictionary<string,string> query,Context context)
    {
        const string Action="deliver";
        if(!NativePowerplayAssignments.Pledged(account,context.Served))return Soft(Action,"not_pledged",Cargo(account,context.Now));
        var ledger=account.NativePowerplay;NativePowerplayPledge.Repair(ledger);
        if(Contact(account,context,Action) is not {} station)return Cargo(account,context.Now);
        var type=NativePowerplayMerits.Classify(ledger.PowerId,station.Control);
        if(!Commodity(query,out var symbol)||context.Catalogue.Powers.GetValueOrDefault(ledger.PowerId) is not {} commodities||commodities.Of(type)!=symbol)
            return Soft(Action,"not_accepted_here",Cargo(account,context.Now));
        var requested=Units(query,"qty");
        var save=NativeStationModel.Current(account);var ship=NativeStationModel.CurrentShip(save);
        bool Matches(NativeCargoSnapshot row)=>row.Commodity==symbol&&!NativeCargoDocuments.IsMission(row);
        var held=ship.Cargo.Where(Matches).Sum(row=>(long)row.Quantity);
        if(Replay(Action,query,held,held-requested) is {} replayed)return Soft(Action,replayed,Cargo(account,context.Now),info:replayed=="replayed");
        // Only units this pledge collected elsewhere count (§0 D11: never scooped, imported or old-pledge cargo; never the collect system itself).
        var deliverable=ledger.Collected.Where(row=>row.Epoch==ledger.Pledges&&row.OriginPowerId==ledger.PowerId&&row.Commodity==symbol&&row.OriginSystem!=station.System)
            .Sum(row=>(long)row.Units);
        var units=(int)Math.Min(requested,Math.Min(deliverable,held));
        if(units<=0)return Soft(Action,deliverable<=0?"not_collected_by_this_pledge":"not_in_hold",Cargo(account,context.Now));
        // The hold: rows collected elsewhere first (their powerplayOrigin is not this system), the newest stack first within each.
        var cargo=ship.Cargo.ToList();var remove=units;
        foreach(var index in Enumerable.Range(0,cargo.Count).Where(index=>Matches(cargo[index])).OrderBy(index=>cargo[index].PowerplayOrigin==station.System?1:0).ThenByDescending(index=>index).ToArray())
        {
            if(remove==0)break;
            var row=cargo[index];var take=(uint)Math.Min(remove,row.Quantity);remove-=(int)take;
            cargo[index]=row with{Quantity=row.Quantity-take,TotalValue=row.Quantity==take?0:row.TotalValue*(row.Quantity-take)/row.Quantity};
        }
        cargo.RemoveAll(row=>row.Quantity==0);
        NativeStationModel.Commit(account,NativeStationModel.WithShip(save,ship with{Cargo=[..cargo]},save.Snapshot.Credits));
        Consume(ledger.Collected,row=>row.Epoch==ledger.Pledges&&row.Commodity==symbol&&row.OriginSystem!=station.System,units);
        var merits=Scaled(context.Catalogue.MeritsPerCommodity*units,type);
        merits=NativePowerplayMerits.Award(account,"contact-commodity",merits,context.Now);
        NativePowerplayAssignments.Advance(account,NativePowerplayAssignments.TransportActivity,units,type,context.Now);
        Contribute(state,ledger.PowerId,station.System,type,"commodity",units,context.Now);
        Done(Action,("units",units),("merits",merits));
        return Cargo(account,context.Now);
    }

    // ---------------------------------------------------------------- espionage microresources

    private static NativeDataReply ResourceCollect(AccountState account,IReadOnlyDictionary<string,string> query,Context context)
    {
        const string Action="resource.collect";
        if(!NativePowerplayAssignments.Pledged(account,context.Served))return Soft(Action,"not_pledged",Locker(account,null));
        var ledger=account.NativePowerplay;NativePowerplayPledge.Repair(ledger);
        if(Contact(account,context,Action) is not {} station)return Locker(account,null);
        if(!Resource(query,out var id)||!context.Catalogue.CollectionResources.Contains(id))return Soft(Action,"not_a_power_resource",Locker(account,null));
        // EVIDENCE (codex): espionage malware is requisitioned at a Stronghold of the pledged power.
        if(station.Control is not {PowerId:var owner,State:"Stronghold"}||owner!=ledger.PowerId)return Soft(Action,"not_a_source_system",Locker(account,null));
        var locker=NativeOnFootLocker.Locker(account);var list=locker["datas"]!.AsArray();
        var row=list.OfType<JsonObject>().FirstOrDefault(entry=>NativeOnFootLocker.Id(entry)==id&&NativeOnFootLocker.Mission(entry)==0);
        var held=row is null?0:Count(row);
        var requested=Units(query,"qty");
        if(Replay(Action,query,held,held+requested) is {} replayed)return Soft(Action,replayed,Locker(account,null),info:replayed=="replayed");
        var units=(int)Math.Min(requested,QuotaLeft(ledger.ResourceQuotaUsed,ledger.ResourceQuotaWindow,ResourceQuota,context.Now));
        if(units<=0)return Soft(Action,"quota_used",Locker(account,null));
        if(row is null)list.Add(new JsonObject{["id"]=id,["quantity"]=units});else row["quantity"]=held+units;
        NativeOnFootLocker.Store(account,locker);
        (ledger.ResourceQuotaUsed,ledger.ResourceQuotaWindow)=Take(ledger.ResourceQuotaUsed,ledger.ResourceQuotaWindow,units,context.Now);
        Done(Action,("units",units),("resourceId",id));
        return Locker(account,locker);
    }

    private static NativeDataReply ResourceDeliver(DatabaseState state,AccountState account,IReadOnlyDictionary<string,string> query,Context context)
    {
        const string Action="resource.deliver";
        if(!NativePowerplayAssignments.Pledged(account,context.Served))return Soft(Action,"not_pledged",Locker(account,null));
        var ledger=account.NativePowerplay;NativePowerplayPledge.Repair(ledger);
        if(Contact(account,context,Action) is not {} station)return Locker(account,null);
        if(!Resource(query,out var id)||!context.Catalogue.DeliveryResources.Contains(id))return Soft(Action,"not_a_deliverable",Locker(account,null));
        var type=NativePowerplayMerits.Classify(ledger.PowerId,station.Control);
        if(type==NativePowerplayMerits.Class.None)return Soft(Action,"not_accepted_here",Locker(account,null));
        var turn=NativePowerplayAssignments.Turn(context.Now);
        var usedThisTurn=ledger.DataHandInTurn==turn?ledger.DataHandIns:0;
        var locker=NativeOnFootLocker.Locker(account);
        // finalQty (INFERRED: the item's locker total after the move): a retransmit of a hand-in already applied changes nothing.
        var total=new[]{"datas","items"}.Sum(name=>locker[name]!.AsArray().OfType<JsonObject>().Where(entry=>NativeOnFootLocker.Id(entry)==id).Sum(Count));
        var asked=Units(query,"qty");
        if(Replay(Action,query,total,total-asked) is {} replayed)return Soft(Action,replayed,Locker(account,null),info:replayed=="replayed");
        // §0 D12: only rows downloaded in a system of another power (their powerplayOrigin), never mission rows.
        var rows=new List<JsonObject>();
        foreach(var name in new[]{"datas","items"})
            rows.AddRange(locker[name]!.AsArray().OfType<JsonObject>().Where(entry=>NativeOnFootLocker.Id(entry)==id&&NativeOnFootLocker.Mission(entry)==0
                &&Origin(entry) is {} origin&&NativePowerplayMerits.Classify(ledger.PowerId,context.Control(origin))==NativePowerplayMerits.Class.Undermining));
        var held=rows.Sum(Count);
        var requested=Units(query,"qty");
        var units=(int)Math.Min(requested,Math.Min(held,DataHandInsPerTurn-usedThisTurn));
        if(units<=0)return Soft(Action,held<=0?"no_eligible_rows":"weekly_cap",Locker(account,null));
        var remove=units;
        foreach(var row in rows)
        {
            if(remove==0)break;
            var count=Count(row);var take=Math.Min(remove,count);remove-=take;
            if(count==take)foreach(var name in new[]{"datas","items"})locker[name]!.AsArray().Remove(row);
            else row["quantity"]=count-take;
        }
        NativeOnFootLocker.Store(account,locker);
        ledger.DataHandInTurn=turn;ledger.DataHandIns=usedThisTurn+units;
        var merits=Scaled(context.Catalogue.MeritsPerResource*units,type);
        merits=NativePowerplayMerits.Award(account,"contact-resource",merits,context.Now);
        Contribute(state,ledger.PowerId,station.System,type,"resource",units,context.Now);
        Done(Action,("units",units),("merits",merits));
        return Locker(account,locker);
    }

    // ---------------------------------------------------------------- documents

    /// <summary>The cargo document (INFERRED shape, market/trade members) with the commodity quota (EVIDENCE: the collect reply feeds the quota parser).</summary>
    internal static NativeDataReply Cargo(AccountState account,long now)
    {
        var save=account.NativeSave?.ExportCurrent(account);
        using var inventory=NativeMarketServices.Inventory(account);
        var ledger=account.NativePowerplay??new();
        var (left,refresh)=Quota(ledger.CommodityQuotaUsed,ledger.CommodityQuotaWindow,CommodityQuota,now);
        return NativeDataReply.Json(new JsonObject
        {
            ["credits"]=account.Commander.Credits,["debt"]=save?.Profile.Debt??0,["inventory"]=JsonNode.Parse(inventory.RootElement.GetRawText()),
            ["lastModified"]=new JsonObject{["sec"]=now,["ms"]=0},["commodityQuota"]=left,["commodityQuotaRefresh"]=refresh,
        });
    }
    /// <summary>The ship-locker document of the microresource manager's replies (the <c>locker</c> member, as the vendor replies carry it).</summary>
    private static NativeDataReply Locker(AccountState account,JsonObject? locker)=>NativeDataReply.Json(new JsonObject{["locker"]=(locker??NativeOnFootLocker.Locker(account)).DeepClone()});

    /// <summary>GET commander/quota: the quotas left and their refresh times (EVIDENCE: absolute unix seconds; 0 = no running window).</summary>
    internal static JsonObject QuotaDocument(AccountState account,long now)
    {
        var ledger=account.NativePowerplay??new();
        var (commodity,commodityRefresh)=Quota(ledger.CommodityQuotaUsed,ledger.CommodityQuotaWindow,CommodityQuota,now);
        var (resource,resourceRefresh)=Quota(ledger.ResourceQuotaUsed,ledger.ResourceQuotaWindow,ResourceQuota,now);
        return new JsonObject{["commodityQuota"]=commodity,["commodityQuotaRefresh"]=commodityRefresh,["resourceQuota"]=resource,["resourceQuotaRefresh"]=resourceRefresh};
    }

    /// <summary>The Powerplay members of commander/reputation (the reputation parser reads them by name) for a commander without a save.</summary>
    internal static JsonObject Header(AccountState account,Context context)
    {
        var pledged=NativePowerplayAssignments.Pledged(account,context.Served);var ledger=account.NativePowerplay??new();
        return new JsonObject
        {
            ["powerId"]=pledged?ledger.PowerId:0,["powerJoinTime"]=pledged?ledger.JoinTime:0,["totalMerits"]=pledged?ledger.TotalMerits:0,
            ["meritsLastTurn"]=NativePowerplayAssignments.MeritsLastTurn(account,context.Now,context.Served),
            ["meritsThisTurn"]=NativePowerplayAssignments.MeritsThisTurn(account,context.Now,context.Served),
            ["rankPower"]=NativePowerplayRanks.Served(account,context.Served,context.Ranks),
        };
    }

    // ---------------------------------------------------------------- helpers

    internal static (int Left,long Refresh) Quota(int used,long window,int quota,long now)
    {
        // A window in the future (clock moved back) or past its end is a fresh window.
        if(window<=0||now<window||now>=window+QuotaWindowSeconds)return (quota,0);
        return (Math.Max(0,quota-used),window+QuotaWindowSeconds);
    }
    private static int QuotaLeft(int used,long window,int quota,long now)=>Quota(used,window,quota,now).Left;
    private static (int Used,long Window) Take(int used,long window,int units,long now)=>
        window<=0||now<window||now>=window+QuotaWindowSeconds?(units,now):(used+units,window);
    /// <summary>
    /// The finalQty check (§0 D11; INFERRED: the item's total after the move). Absent or equal to <paramref name="after"/>: go on (null). Equal to the
    /// count now: a retransmit already applied ("replayed"). Anything else: "final_quantity_differs" (soft refusal, logged with both counts).
    /// </summary>
    private static string? Replay(string action,IReadOnlyDictionary<string,string> query,long held,long after)
    {
        if(Final(query) is not {} final||final==after)return null;
        if(final==held)return "replayed";
        OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay."+action+".final","The client's final quantity differs from the server's.",
            new Dictionary<string,string?>{["finalQty"]=final.ToString(CultureInfo.InvariantCulture),["held"]=held.ToString(CultureInfo.InvariantCulture),
                ["expected"]=after.ToString(CultureInfo.InvariantCulture)});
        return "final_quantity_differs";
    }
    private static void Consume(List<NativePowerplayCollect> rows,Func<NativePowerplayCollect,bool> match,int units)
    {
        foreach(var row in rows.Where(match).ToArray())
        {
            if(units==0)break;
            var take=Math.Min(units,row.Units);row.Units-=take;units-=take;
        }
        rows.RemoveAll(row=>row.Units<=0);
    }
    /// <summary>Hand-in merits: base × the class multiplier (game definitions), rounded, at least 1 for a positive base.</summary>
    internal static long Scaled(long merits,NativePowerplayMerits.Class type)
    {
        var multiplier=type switch{NativePowerplayMerits.Class.Reinforcement=>NativePowerplayMerits.ReinforcementMultiplier,
            NativePowerplayMerits.Class.Undermining=>NativePowerplayMerits.UnderminingMultiplier,_=>NativePowerplayMerits.AcquisitionMultiplier};
        return merits<=0?0:Math.Max(1,(long)Math.Round(merits*multiplier,MidpointRounding.AwayFromZero));
    }

    /// <summary>One control-score contribution in the shared world (edo-ppc/1, §0 D14), bounded; a bad stored list is replaced, never refused.</summary>
    internal static void Contribute(DatabaseState state,uint power,ulong system,NativePowerplayMerits.Class type,string kind,int units,long now)
    {
        var rows=new JsonArray();
        if(state.PowerplayContributions is {ValueKind:JsonValueKind.Array} stored)
            foreach(var row in stored.EnumerateArray())if(row.ValueKind==JsonValueKind.Object)rows.Add(JsonNode.Parse(row.GetRawText()));
        rows.Add(new JsonObject{["format"]=ContributionFormat,["turn"]=NativePowerplayAssignments.Turn(now),["time"]=now,["system"]=system,["powerId"]=power,
            ["class"]=type.ToString().ToLowerInvariant(),["kind"]=kind,["units"]=units});
        while(rows.Count>MaximumContributions)rows.RemoveAt(0);
        state.PowerplayContributions=JsonSerializer.SerializeToElement(rows,CoreJsonContext.Default.JsonNode);
    }

    // Build 337574 sends the lowercase commodityName, including on a Stronghold pickup.
    // Keep the older numeric form and reject inconsistent pairs before any cargo mutation.
    private static bool Commodity(IReadOnlyDictionary<string,string> query,out string symbol)
    {
        symbol="";
        if(query.TryGetValue("commodityName",out var name))
        {
            if(name.Length is 0 or >128||!name.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_'))return false;
            symbol=name.ToLowerInvariant();
        }
        if(!query.TryGetValue("resourceId",out var number))return symbol.Length>0;
        if(!uint.TryParse(number,NumberStyles.None,CultureInfo.InvariantCulture,out var id)
            ||!Economy.EconomyReference.BundledNative.TryGetValue(id,out var info))return false;
        if(symbol.Length!=0&&!symbol.Equals(info.Name,StringComparison.OrdinalIgnoreCase))return false;
        symbol=info.Name.ToLowerInvariant();return true;
    }

    // 337574 sends only marketId in the query. Accept one unambiguous numeric move in the body.
    // Unsupported shapes must not pick the first item of a batch or default to an item or amount.
    private static IReadOnlyDictionary<string,string> ResourceFields(IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var result=new Dictionary<string,string>(query,StringComparer.Ordinal);
        IReadOnlyDictionary<string,string> Reject()
        {
            result.Remove("resourceId");
            return result;
        }
        if(body.Length>4096)return Reject();
        try
        {
            using var doc=JsonDocument.Parse(body,new JsonDocumentOptions{MaxDepth=6});
            var row=doc.RootElement;
            for(int i=0;i<5;i++)
            {
                if(row.ValueKind==JsonValueKind.Array)
                {
                    if(row.GetArrayLength()!=1)return Reject();
                    row=row[0];continue;
                }
                if(row.ValueKind!=JsonValueKind.Object)return Reject();
                var items=row.EnumerateObject().ToArray();
                if(items.Length!=1)break;
                var wrapper=items[0];
                if(uint.TryParse(wrapper.Name,NumberStyles.None,CultureInfo.InvariantCulture,out _))
                {
                    if(result.TryGetValue("resourceId",out var existing)&&existing!=wrapper.Name)return Reject();
                    result["resourceId"]=wrapper.Name;
                }
                else if(wrapper.Name.ToLowerInvariant() is not ("resources" or "microresources" or "microresource" or "resource" or "items" or "datas" or "data"))break;
                row=wrapper.Value;
            }
            if(row.ValueKind!=JsonValueKind.Object)return Reject();
            foreach(var field in row.EnumerateObject())
            {
                var key=field.Name.ToLowerInvariant() switch
                {
                    "id" or "resourceid" or "microresourceid"=>"resourceId",
                    "qty" or "quantity" or "count"=>"qty",
                    "finalqty" or "finalquantity"=>"finalQty",
                    _=>null
                };
                if(key is null)continue;
                if(field.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
                    ||!uint.TryParse(field.Value.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out var n))return Reject();
                var value=n.ToString(CultureInfo.InvariantCulture);
                if(result.TryGetValue(key,out var prior)&&value!=prior)return Reject();
                result[key]=value;
            }
            return result;
        }
        catch(JsonException){return Reject();}
    }
    private static bool Resource(IReadOnlyDictionary<string,string> query,out uint id)=>uint.TryParse(query.GetValueOrDefault("resourceId"),NumberStyles.None,CultureInfo.InvariantCulture,out id)&&id!=0;
    private static long Units(IReadOnlyDictionary<string,string> query,string name)=>
        long.TryParse(query.GetValueOrDefault(name),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?Math.Clamp(value,0,MaximumUnits):0;
    private static long? Final(IReadOnlyDictionary<string,string> query)=>
        long.TryParse(query.GetValueOrDefault("finalQty"),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:null;
    private static int Count(JsonObject entry)=>entry["quantity"] is JsonValue value&&value.TryGetValue<int>(out var count)&&count>=0?count:0;
    private static ulong? Origin(JsonObject entry)=>entry["powerplayOrigin"] is JsonValue value&&value.TryGetValue<ulong>(out var origin)&&origin!=0?origin:null;

    private static NativeDataReply Soft(string action,string reason,NativeDataReply reply,bool info=false)
    {
        Refused(action,reason,info);
        return reply;
    }
    private static void Refused(string action,string reason,bool info=false)=>
        OfflineDiagnostics.Current?.Write(info?"info":"warning","business.powerplay","powerplay."+action+".refused","A Powerplay contact request changed nothing.",
            new Dictionary<string,string?>{["reason"]=reason});
    private static void Done(string action,params (string Key,long Value)[] fields)=>
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay."+action+".done","A Powerplay contact request was applied.",
            fields.ToDictionary(pair=>pair.Key,pair=>(string?)pair.Value.ToString(CultureInfo.InvariantCulture)));
}
