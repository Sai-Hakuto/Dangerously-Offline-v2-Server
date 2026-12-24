using System.Globalization;
using System.Text;
using System.Xml.Linq;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Universal Cartographics: GET survey/trade/list/sell, PUT survey/trade/sell and PUT survey/trade/multisell (stable host only).
/// Unsold exploration data is what this commander recorded in the exploration ledger (POST survey/body/multiscan bodies and PUT
/// survey/body/scan mappings, <see cref="NativeExplorationLedger"/>) and has not sold yet.
/// <para>Official shapes (full-20261029-213852 19:56Z; full-20261025-194220 17:03Z; full-20261028-213150 18:39Z):</para>
/// <list type="bullet">
/// <item>list/sell?marketId&amp;rows&amp;startrow → <c>&lt;data&gt;&lt;totalResults/&gt;&lt;scanlist&gt;&lt;starSystem&gt;{systemAddr, value, key, bodies{item{bodyAddr,
/// bitmask, scanDate, scanValue, discoveryBonus, mappedBonus, originalScanValue, discovererData, mapperData, bodyType, efficient}},
/// efficientScans, totalMappedBonus, totalDiscoveryBonus, carrierCredits, powerMultiplier}</c>, systems ascending by address.</item>
/// <item>multisell?marketId&amp;verbose=2, body = comma-separated system addresses → <c>{earnings, credits, debt, crew{item{id, wage, total}},
/// survey OK, totalResults (systems still unsold), systems{systemAddress}, systemDetails{starSystem{systemAddress, numBodies, value,
/// totalDiscoveryBonus, totalMappedBonus}}, bodiesDiscovered, bodiesMapped}</c>.</item>
/// <item>sell?systemAddr&amp;marketId&amp;verbose=1 → <c>{earnings, credits, debt, crew, survey OK, systems{systemAddress}, bodiesDiscovered,
/// bodiesMapped, totalResults, totalDiscoveryBonus, totalMappedBonus}</c>.</item>
/// <item>PROVEN wages (316636 of 422163 with shares 0.13 + 0.12; crew totals moved by exactly 54874 and 50653): each paid crew member takes
/// floor(share × value) per system; earnings = Σ (value − wages); a crew item's <c>wage</c> is the wage of the LAST sold system (156/144
/// for a last system of 1207 and of 1205 in two captures) and <c>total</c> the member's running total after the sale.</item>
/// <item>EVIDENCE (same captures): the server computes every value (the client sends system addresses only); the multisell's value is the
/// sum of the listed scanValues (422163 = the journal's BaseValue); item <c>discoveryBonus</c> is a 0/1 first-discovery flag (scanValue =
/// originalScanValue × 2.6 on all 7 flagged items) while every system's totalDiscoveryBonus/totalMappedBonus stays 0; bitmask 7 = discovery
/// data, 15 = discovery + mapping, 8 = mapping only (7 items, all flagged first discovery); belt clusters are listed at 0.</item>
/// </list>
/// Values (EXPLORATION-PAYOUTS.md): a body with journal physics (<see cref="NativeExplorationJournal"/>) is valued by
/// <see cref="NativeExplorationValue"/>; first discovery / first mapping are the first journal Scan's WasDiscovered / WasMapped; the arrival
/// star also carries the FSS value of the system's other known bodies. POLICY for a body without physics (its journal batch has not arrived,
/// or older data): the flat values <see cref="PrimaryValue"/> (the system address itself), <see cref="BodyValue"/> and +<see cref="MappedValue"/>
/// for a mapping, bitmask 7, bodyType "" and zero flags. POLICY: mapping data sold after the body's discovery data pays the mapped value minus
/// the unmapped value. A requested system without unsold data is skipped; a request that sells nothing is refused (404). Selling needs the
/// commander docked at the named market; a pack market without "Universal Cartographics" refuses (409); the commander's own fleet carrier
/// sells at ×0.75 (SOURCED tithe) and only with its exploration crew enabled (409 otherwise): its starsystem entry serves "exploration":"ok" by the same
/// crew rule, so the market check never applies to it.
/// </summary>
internal static class NativeExplorationSaleServices
{
    internal const string List="/2.0/elite/survey/trade/list/sell",Sell="/2.0/elite/survey/trade/sell",Multisell="/2.0/elite/survey/trade/multisell";
    internal const long PrimaryValue=1_200,BodyValue=500,MappedValue=1_000;
    private const int MaximumBody=64*1024,MaximumSystems=4096,MaximumRows=1000;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const string XmlHeader="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";

    /// <summary>One listed item. Discovery/Mapping split the value between the discovery and the mapping sale records; SellsDiscovery /
    /// SellsMapping mark what the sale consumes (a belt cluster sells at 0); Original &lt; 0 lists the value itself; Bonuses = full-scan
    /// bonus bits paid with this item.</summary>
    internal sealed record BodyValueRow(ulong Body,long Discovery,long Mapping,bool SellsDiscovery,bool SellsMapping)
    {
        internal long Value=>Discovery+Mapping;
        internal long Original{get;init;}=-1;
        internal int Bitmask{get;init;}=7;
        internal bool FirstDiscovery{get;init;}
        internal bool FirstMapping{get;init;}
        internal bool Efficient{get;init;}
        internal string BodyType{get;init;}="";
        internal int Bonuses{get;init;}
        internal long ListedOriginal=>Original<0?Value:Original;
    }

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,EconomyMarket?> market,Func<long> clock,NativeRankPolicy? ranks=null,Func<ulong,NativeBodyPhysics?>? catalog=null,Func<ulong,bool?>? preexisting=null)
    {
        if(path is not(List or Sell or Multisell))return null;
        NativeProfileData.OwnCommander(account,query);
        if(path!=Multisell)NativeProfileData.NoBody(body);
        catalog=Memoised(catalog);
        var settled=MemoisedSettled(preexisting);
        var save=NativeStationModel.Current(account);
        var marketId=NativeStationModel.ULong(query,"marketId");
        // The commander's own fleet carrier (by its market id): carrier sale values (×0.75).
        var carrier=account.NativeFleetCarrier.ByMarket(marketId);
        if(path==List)
        {
            NativeProfileData.Verb(method,"GET");
            NativeStationModel.RequireCommander(save,query);
            var start=query.ContainsKey("startrow")?(int)NativeStationModel.Long(query,"startrow",0,int.MaxValue):0;
            var rows=query.ContainsKey("rows")?(int)NativeStationModel.Long(query,"rows",0,MaximumRows):MaximumRows;
            var unsold=Unsold(account,carrier is not null,catalog,settled).ToArray();
            var now=clock();
            var list=new XElement("scanlist");
            foreach(var (system,bodies) in unsold.Skip(start).Take(rows))list.Add(Listing(system,bodies,now,carrier is null?0:Tithe(system,bodies,catalog,settled)));
            return Xml(new XElement("data",new XElement("totalResults",unsold.Length),list));
        }
        NativeProfileData.Verb(method,"PUT");
        IReadOnlyList<ulong> requested;
        if(path==Sell)requested=[Address(NativeProfileData.Field(query,"systemAddr"))];
        else
        {
            if(body.Length is 0 or >MaximumBody)throw new NativeDataException(400,"Invalid native exploration selection.");
            var entries=Encoding.ASCII.GetString(body).Split(',');
            if(entries.Length>MaximumSystems)throw new NativeDataException(400,"Invalid native exploration selection.");
            requested=entries.Select(Address).Distinct().ToArray();
        }
        if(query.TryGetValue("verbose",out var verbose)&&verbose is not("0" or "1" or "2"))throw new NativeDataException(400,"Invalid native field: verbose");
        NativeCombatServices.RequireAlive(account);
        NativeStationModel.RequireCommanderAt(save,marketId);
        // The commander's own fleet carrier: its exploration crew is the office, the same rule its starsystem entry serves ("exploration":"ok" exactly while
        // that crew is enabled, NativeCarrierManagement.SiteServices). Its market view (StarsystemContentSource.WithCarriers) carries the generic carrier
        // service list without Universal Cartographics, so it is never asked (TEST 2026-12-01: 409 at the owner's carrier, the client dropped to the menu).
        if(carrier is not null)
        {
            if(carrier.Crew?.GetValueOrDefault("exploration") is not {Enabled:true})
                throw new NativeDataException(409,"This fleet carrier has no active Universal Cartographics crew.");
        }
        else if(market(save.Profile.CurrentSystem,marketId) is {} station&&!station.HasService("Universal Cartographics"))
            throw new NativeDataException(409,"This market has no Universal Cartographics office.");
        var ledger=account.NativeExploration;
        var sold=new List<(NativeScannedSystem Entry,BodyValueRow[] Bodies,long Value,NativeProfileImport.Settlement Settlement)>();
        foreach(var system in requested)
        {
            if(ledger.Systems.FirstOrDefault(value=>value.SystemAddress==system) is not {} entry)continue;
            var bodies=Values(entry,carrier is not null,catalog,settled?.Invoke(entry.SystemAddress)==true);
            if(bodies.Length==0)continue;
            var value=bodies.Sum(row=>row.Value);
            sold.Add((entry,bodies,value,NativeProfileImport.Voucher(account,value)));
        }
        var saleKey=SaleKey(path,marketId,query,body);
        if(sold.Count==0)
        {
            // The client repeats a sale it timed out on, after the first one committed: answer what the first one answered (EVIDENCE: live 2026-11-09, a 29 s multisell
            // followed by a retry, 404, client disconnect).
            if(ledger.LastSale is {} last&&last.Key==saleKey&&Math.Abs(clock()-last.Unix)<=SaleReplaySeconds)return new(200,NativeWallet.WithBalance(last.Reply,save.Snapshot.Credits));
            throw new NativeDataException(404,"No local exploration data is held for "+(path==Sell?"that system.":"those systems."));
        }
        var earnings=sold.Aggregate(0L,(sum,row)=>checked(sum+row.Settlement.Credited));
        var credits=checked(save.Snapshot.Credits+earnings);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        // The wage totals and the ledger change only after the save commit succeeded; the enclosing StateStore transaction persists all.
        foreach(var row in sold)
        {
            NativeProfileImport.Pay(account,row.Settlement);
            foreach(var item in row.Bodies)
            {
                if(item.SellsDiscovery&&!row.Entry.Sold.Contains(item.Body))row.Entry.Sold.Add(item.Body);
                if(item.SellsMapping&&!row.Entry.SoldMapped.Contains(item.Body))row.Entry.SoldMapped.Add(item.Body);
                row.Entry.Bonuses|=item.Bonuses;
            }
        }
        // Explore rank: the paid sale value (after a carrier tithe, before crew wages; RANKS.md; the official progress moved on the next
        // Periodic reputation read).
        NativeRanks.ExplorationSale(account,ranks??NativeRankPolicy.Disabled,(long)Math.Min(long.MaxValue,sold.Sum(row=>(decimal)row.Value)));
        // PROVEN: each crew item reports the wage of the last sold system and the running total after the sale. POLICY: the last system
        // that paid wages (a system worth 0, e.g. belt clusters only, settles without any).
        var crew=new XElement("crew","");
        foreach(var wage in sold.LastOrDefault(row=>row.Settlement.Wages.Count>0).Settlement?.Wages??[])
            crew.Add(new XElement("item",new XElement("id",wage.Member.Id),new XElement("wage",wage.Amount),new XElement("total",wage.Member.TotalWages)));
        var remaining=Unsold(account,carrier is not null,catalog,settled).Count();
        var systems=new XElement("systems",sold.Select(row=>new XElement("systemAddress",row.Entry.SystemAddress)));
        var head=new object[]{new XElement("earnings",earnings),new XElement("credits",credits),new XElement("debt",save.Profile.Debt),crew,new XElement("survey","OK")};
        NativeDataReply Remember(NativeDataReply reply)
        {
            ledger.LastSale=new(){Key=saleKey,Unix=clock(),Reply=reply.Payload};
            return reply;
        }
        if(path==Sell)
            return Remember(Xml(new XElement("data",head,systems,new XElement("bodiesDiscovered",""),new XElement("bodiesMapped",""),new XElement("totalResults",remaining),
                new XElement("totalDiscoveryBonus",0),new XElement("totalMappedBonus",0))));
        var details=new XElement("systemDetails",sold.Select(row=>new XElement("starSystem",new XElement("systemAddress",row.Entry.SystemAddress),
            new XElement("numBodies",row.Bodies.Length),new XElement("value",row.Value),new XElement("totalDiscoveryBonus",0),new XElement("totalMappedBonus",0))));
        return Remember(Xml(new XElement("data",head,new XElement("totalResults",remaining),systems,details,new XElement("bodiesDiscovered",""),new XElement("bodiesMapped",""))));
    }

    /// <summary>How long a repeated sale of the same selection gets the first answer instead of 404 (POLICY: longer than the client's retry).</summary>
    internal const long SaleReplaySeconds=180;
    private static string SaleKey(string path,ulong market,IReadOnlyDictionary<string,string> query,byte[] body)=>
        path+"|"+market.ToString(CultureInfo.InvariantCulture)+"|"+query.GetValueOrDefault("systemAddr")+"|"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));

    /// <summary>One catalog read per system for one request: a body lookup reads the system's whole record, and a list asks for every unsold body.</summary>
    private static Func<ulong,NativeBodyPhysics?>? Memoised(Func<ulong,NativeBodyPhysics?>? catalog)
    {
        if(catalog is null)return null;
        var bodies=new Dictionary<ulong,NativeBodyPhysics?>();
        return body=>{if(!bodies.TryGetValue(body,out var found))bodies[body]=found=catalog(body);return found;};
    }

    /// <summary>The settled rule (OfflineGameData.PreexistingSettlement: settled before the commander) once per system and sale call. POLICY: a read
    /// fault (null) counts as NOT settled here, so a transient galaxy fault never lowers a payout (the sale cannot be undone).</summary>
    private static Func<ulong,bool>? MemoisedSettled(Func<ulong,bool?>? preexisting)
    {
        if(preexisting is null)return null;
        var systems=new Dictionary<ulong,bool>();
        return system=>{if(!systems.TryGetValue(system,out var found))systems[system]=found=preexisting(system)??false;return found;};
    }

    /// <summary>Systems with unsold data, ascending by address (the captured list order). A system with nothing left to sell (<see cref="HasUnsold"/>) is
    /// skipped before its settled rule is asked: that rule reads the system's economy shard, and a cold shard costs seconds (TEST 2026-12-01: the first
    /// list asked it for all 75 ledger systems, 41 of them fully sold, and parsed 48 shards in 71 s).</summary>
    private static IEnumerable<(NativeScannedSystem System,BodyValueRow[] Bodies)> Unsold(AccountState account,bool carrier,Func<ulong,NativeBodyPhysics?>? catalog,Func<ulong,bool>? settled)=>
        account.NativeExploration.Systems.Where(HasUnsold).OrderBy(value=>value.SystemAddress)
            .Select(value=>(value,Values(value,carrier,catalog,settled?.Invoke(value.SystemAddress)==true))).Where(row=>row.Item2.Length>0);

    /// <summary>Whether <see cref="Values"/> may list anything of the system (some body not <see cref="FullySold"/>); for any other system it lists nothing,
    /// whatever its settled rule or catalog says. A pure ledger read (the background warm of the settled rule selects systems by it too).</summary>
    internal static bool HasUnsold(NativeScannedSystem system)=>Candidates(system).Any(id=>!FullySold(system,id));
    private static IEnumerable<ulong> Candidates(NativeScannedSystem system)=>system.Bodies.Concat(system.Mapped.Select(record=>record.BodyAddress)).Distinct();
    /// <summary>The body's surface mapping record. A record that holds nothing but the FSS scan's bit is the body's scan (its discovery value), never a mapping.
    /// TEST 2026-11-17: the client reports every FSS-resolved body with PUT survey/body/scan bit=2, so each such planet was listed with the full mapping value.</summary>
    private static NativeMappedBody? Mapping(NativeScannedSystem system,ulong id)=>system.Mapped.FirstOrDefault(value=>value.BodyAddress==id) is {IsMapping:true} record?record:null;
    /// <summary>Discovery data sold and, when the body has a surface mapping, the mapping sold too: nothing of the body can be listed.</summary>
    private static bool FullySold(NativeScannedSystem system,ulong id)=>system.Sold.Contains(id)&&(Mapping(system,id) is null||system.SoldMapped.Contains(id));

    /// <summary>The unsold parts of one system's bodies, in first-record order: scanned bodies, then mapped-only bodies.</summary>
    /// <param name="catalog">Physics of a body without journal physics (the galaxy store, GALAXY-STORE.md section 3: community-known, so
    /// WasDiscovered/WasMapped true); never written into the ledger. Null: the flat POLICY values.</param>
    /// <param name="settled">POLICY (NativeSurveyServices.SettledPolicy, the rule GalaxyStore.Physics applies to catalog physics): a settled system is
    /// already discovered and mapped, so no first-discovery or first-mapping multiplier, no undiscovered share of the arrival star's FSS value and no
    /// full-scan bonus is paid there, whatever the journal flags say (the client derived them from this server's earlier own credit).</param>
    internal static BodyValueRow[] Values(NativeScannedSystem system,bool carrier=false,Func<ulong,NativeBodyPhysics?>? catalog=null,bool settled=false)
    {
        var physics=system.Physics.ToDictionary(value=>value.BodyAddress);
        // The arrival star: also paid the FSS value of the system's other known bodies (EVIDENCE, NativeExplorationValue.Honk).
        var arrival=system.Physics.FirstOrDefault(value=>value.Arrival&&value.Kind==NativeBodyKind.Star);
        var rows=new List<BodyValueRow>();
        foreach(var id in Candidates(system))
        {
            // A surface mapping only (Mapping): an FSS-only record is the body's scan.
            var scan=system.Mapped.FirstOrDefault(value=>value.BodyAddress==id);
            var record=Mapping(system,id);
            // Fully sold: nothing below can list it, and old systems must not cost a galaxy read on every list.
            if(FullySold(system,id))continue;
            if(!physics.TryGetValue(id,out var known)&&Catalogued(catalog,id) is {} listed)known=listed;
            if(known is null)
            {
                // The system address of a system whose arrival star has another index is its barycentre (no value). EVIDENCE: official
                // clients multiscan the arrival star's index in such systems (5 of 5), so this only guards hand-made or reordered records.
                if(id==system.SystemAddress&&arrival is not null&&arrival.BodyAddress!=id&&record is null)continue;
                // POLICY: no journal physics for this body: the flat values.
                var flat=system.Sold.Contains(id)?0:id==system.SystemAddress?PrimaryValue:BodyValue;
                var flatMapping=record is not null&&!system.SoldMapped.Contains(id)?MappedValue:0;
                if(flat+flatMapping>0)rows.Add(new(id,flat,flatMapping,flat>0,flatMapping>0));
                continue;
            }
            var body=known.Value;
            var mapped=record is not null&&NativeExplorationValue.Mappable(body);
            var sellsDiscovery=!system.Sold.Contains(id);
            var sellsMapping=mapped&&!system.SoldMapped.Contains(id);
            if(!sellsDiscovery&&!sellsMapping)continue;
            bool firstDiscovery=!settled&&!known.WasDiscovered,firstMapping=!settled&&!known.WasMapped,efficient=record?.Efficient==true;
            var plain=NativeExplorationValue.Body(body,firstDiscovery,firstMapping,false,false,carrier);
            var full=mapped?NativeExplorationValue.Body(body,firstDiscovery,firstMapping,true,efficient,carrier):plain;
            long discovery=0,mapping,original;
            if(sellsDiscovery){discovery=plain.Value;mapping=sellsMapping?full.Value-plain.Value:0;original=sellsMapping?full.Original:plain.Original;}
            else{mapping=Math.Max(0,full.Value-plain.Value);original=Math.Max(0,full.Original-plain.Original);}
            if(sellsDiscovery&&ReferenceEquals(known,arrival))
            {
                var others=system.Physics.Where(value=>!ReferenceEquals(value,known)).ToArray();
                var share=carrier?NativeExplorationValue.CarrierShare:1;
                discovery+=NativeExplorationValue.Round(others.Sum(value=>NativeExplorationValue.Honk(value.Value,!settled&&!value.WasDiscovered))*share);
                original+=NativeExplorationValue.Round(others.Sum(value=>NativeExplorationValue.Honk(value.Value,false)));
            }
            rows.Add(new(id,discovery,mapping,sellsDiscovery,sellsMapping)
            {
                Original=original,Bitmask=!sellsDiscovery||!system.Bodies.Contains(id)&&scan?.IsDetailedScan!=true?8:sellsMapping?15:7,FirstDiscovery=firstDiscovery,
                FirstMapping=mapped&&firstMapping,Efficient=mapped&&efficient,BodyType=NativeExplorationValue.BodyType(body)
            });
        }
        return settled?rows.ToArray():Bonus(system,rows,arrival,carrier);
    }

    /// <summary>
    /// POLICY full-scan bonuses (SOURCED amounts, MEDIUM; EVIDENCE: none paid in the official sales of already-discovered systems, among them
    /// one complete FSS of 5 bodies): only in a first-discovered system (the arrival star's, else any known body's, first-scan WasDiscovered
    /// false) with a complete FSS (journal FSSAllBodiesFound): +<see cref="NativeExplorationValue.FssCompleteBonus"/> per body, and
    /// +<see cref="NativeExplorationValue.FullMapBonus"/> per planet once every journal-known planet is surface-mapped. Each is paid once,
    /// with the arrival star's row when it is sold, else the system's first row; ×0.75 at a carrier.
    /// </summary>
    private static BodyValueRow[] Bonus(NativeScannedSystem system,List<BodyValueRow> rows,NativeBodyPhysics? arrival,bool carrier)
    {
        if(rows.Count==0||system.FssBodies==0)return rows.ToArray();
        var undiscovered=arrival is not null?!arrival.WasDiscovered:system.Physics.Any(value=>!value.WasDiscovered);
        if(!undiscovered)return rows.ToArray();
        var planets=system.Physics.Where(value=>NativeExplorationValue.Mappable(value.Value)).ToArray();
        long bonus=0;var bits=0;
        if((system.Bonuses&1)==0){bonus+=system.FssBodies*NativeExplorationValue.FssCompleteBonus;bits|=1;}
        if((system.Bonuses&2)==0&&planets.Length>0&&planets.All(planet=>system.Mapped.Any(record=>record.BodyAddress==planet.BodyAddress&&record.IsMapping)))
        {bonus+=planets.Length*NativeExplorationValue.FullMapBonus;bits|=2;}
        if(bits==0)return rows.ToArray();
        var host=Math.Max(0,rows.FindIndex(row=>arrival is not null&&row.Body==arrival.BodyAddress));
        var paid=NativeExplorationValue.Round(bonus*(carrier?NativeExplorationValue.CarrierShare:1));
        rows[host]=rows[host] with{Discovery=rows[host].Discovery+paid,Original=rows[host].ListedOriginal+bonus,Bonuses=bits};
        return rows.ToArray();
    }

    /// <summary>What the carrier withheld from this system's listed values (the list's carrierCredits; INFERENCE: the field's meaning is not captured).</summary>
    private static long Tithe(NativeScannedSystem system,BodyValueRow[] bodies,Func<ulong,NativeBodyPhysics?>? catalog,Func<ulong,bool>? settled)
        =>Math.Max(0,Values(system,false,catalog,settled?.Invoke(system.SystemAddress)==true).Sum(row=>row.Value)-bodies.Sum(row=>row.Value));

    /// <summary>The catalog's physics of a body (only a valid star or planet record of that body; a read fault counts as unknown).</summary>
    private static NativeBodyPhysics? Catalogued(Func<ulong,NativeBodyPhysics?>? catalog,ulong body)
    {
        try{return catalog?.Invoke(body) is {} found&&found.BodyAddress==body&&NativeExplorationLedger.ValidPhysics(found,body&SystemMask)?found:null;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }

    private static XElement Listing(NativeScannedSystem system,BodyValueRow[] bodies,long now,long carrierCredits)
    {
        var date=DateTimeOffset.FromUnixTimeSeconds(system.ScannedUnix>0?system.ScannedUnix:now).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        var items=new XElement("bodies",bodies.Select(row=>new XElement("item",new XElement("bodyAddr",row.Body),new XElement("bitmask",row.Bitmask),new XElement("scanDate",date),
            new XElement("scanValue",row.Value),new XElement("discoveryBonus",row.FirstDiscovery?1:0),new XElement("mappedBonus",row.FirstMapping?1:0),
            new XElement("originalScanValue",row.ListedOriginal),new XElement("discovererData",""),new XElement("mapperData",""),
            new XElement("bodyType",row.BodyType),new XElement("efficient",row.Efficient?1:0))));
        return new XElement("starSystem",new XElement("systemAddr",system.SystemAddress),new XElement("value",bodies.Sum(row=>row.Value)),new XElement("key",""),items,
            new XElement("efficientScans",bodies.Count(row=>row.Efficient)),new XElement("totalMappedBonus",0),new XElement("totalDiscoveryBonus",0),
            new XElement("carrierCredits",carrierCredits),new XElement("powerMultiplier",1));
    }
    private static ulong Address(string text)=>ulong.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is not 0&&value<=SystemMask
        ?value:throw new NativeDataException(400,"Invalid native exploration selection.");
    private static NativeDataReply Xml(XElement root)=>new(200,XmlHeader+root.ToString(SaveOptions.DisableFormatting));
}
