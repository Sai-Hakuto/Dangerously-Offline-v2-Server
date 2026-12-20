using System.Globalization;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// PUT cargo/eject (jettison; also every limpet launch, captured commodity "drones"). Captured (owned official capture, 3 of 3
/// 200): query commodityName, canID (the new canister, 14 digits), finalQty (the hold's count of that commodity AFTER the eject:
/// 12, 11, 10 for three single limpets), ownerId (= the commander, the cargo row owner), shipId, marked; empty body. Reply XML
/// &lt;data&gt;&lt;inventory&gt;&lt;item&gt;commodity, origin, owner, qty, value, xyz, marked, stolen&lt;/item&gt;…&lt;/inventory&gt;
/// &lt;lastModified&gt;&lt;sec/&gt;&lt;ms/&gt;&lt;/lastModified&gt;&lt;/data&gt; = the whole hold after the eject.
/// <para>Rules: alive (409); shipId the current ship (404 "Private vessel not found" for an unknown id); finalQty is absolute, so
/// the rows of (commodity, owner, marked) are reduced to finalQty in total: a retry with the same finalQty changes nothing, a
/// finalQty above the held count changes nothing and is answered with the hold (soft, logged cargo.eject.diverged: an eject never adds cargo). Ordinary rows are reduced before mission rows;
/// a row's value scales with its quantity. A deployed bay vehicle ejects from the server's SRV hold (Rhino slice R3, NativeSrvCargo;
/// lenient: a finalQty above it changes nothing); xyz has no save source and is omitted, as in the ship/scan and market/trade inventories. The query
/// has no stolen field and no qty; a good held both stolen and clean is resolved by <see cref="Removal"/> (POLICY).</para>
/// </summary>
internal static class NativeCargoEjectServices
{
    internal const string Eject="/2.0/elite/cargo/eject";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clockMilliseconds)
    {
        if(path!=Eject)return null;
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        NativeCombatServices.RequireAlive(account);
        var commodity=NativeProfileData.Field(query,"commodityName");
        if(commodity.Length is 0 or >64||!commodity.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_'))throw new NativeDataException(400,"Invalid native field: commodityName");
        if(!uint.TryParse(NativeProfileData.Field(query,"finalQty"),NumberStyles.None,CultureInfo.InvariantCulture,out var final))throw new NativeDataException(400,"Invalid native field: finalQty");
        var owner=ULong(query,"ownerId");var shipId=ShipId(query,"shipId");
        if(query.TryGetValue("canID",out var can)&&!ulong.TryParse(can,NumberStyles.None,CultureInfo.InvariantCulture,out _))throw new NativeDataException(400,"Invalid native field: canID");
        var marked=Flag(query,"marked",required:false)?1u:0u;
        var save=Current(account);var ship=CurrentShip(save);var now=clockMilliseconds();
        bool Match(NativeCargoSnapshot row)=>string.Equals(row.Commodity,commodity,StringComparison.OrdinalIgnoreCase)&&row.Owner==owner&&(row.Marked??0)==marked;
        if(shipId!=ship.Id)
        {
            if(NativeLaunchbay.Entries(save,ship.Id).Any(value=>value.VehicleId==shipId&&value.Deployed))
            {
                // Slice R3 (NativeSrvCargo): a launched SRV ejects from the server's SRV hold (empty for an SRV that refined nothing).
                // POLICY (lenient, the client is the one that shows the SRV hold): a finalQty above the held count changes nothing and is logged.
                var hold=account.NativeMining?.Hold(shipId)??[];
                var inHold=hold.Where(Match).Aggregate(0L,(sum,row)=>sum+row.Quantity);
                if(final>=inHold)
                {
                    if(final>inHold)NativeSrvCargo.Log("warning","srv.cargo.eject","An SRV eject named more cargo than the server's SRV hold; nothing changed.",
                        new(){["vehicleId"]=NativeSrvCargo.Number(shipId),["commodity"]=commodity,["finalQty"]=NativeSrvCargo.Number(final),["held"]=NativeSrvCargo.Number(inHold)});
                    return Reply(hold,now);
                }
                var left=Reduce(hold,Match,inHold-final);
                account.NativeMining!.SetHold(shipId,left);
                return Reply(left,now);
            }
            if(save.Snapshot.Vessels.Any(value=>value.Id==shipId))throw new NativeDataException(409,"Only the current ship can eject cargo.");
            throw new NativeDataException(404,"Private vessel not found.");
        }
        var held=ship.Cargo.Where(Match).Aggregate(0L,(sum,row)=>sum+row.Quantity);
        if(final>held)
        {
            // POLICY (soft): a reply other than 2xx logs the commander out, and the client launches a limpet or jettisons from its own hold. An eject
            // never adds cargo: a finalQty above the server's count (a hold that diverged, e.g. limpets the server never saw) changes nothing, is
            // logged and is answered with the server's hold, which the client takes as its hold.
            OfflineDiagnostics.Current?.Write("warning","cargo","cargo.eject.diverged","An eject named more cargo than the server's hold; nothing changed.",
                new Dictionary<string,string?>{["commodity"]=commodity,["finalQty"]=final.ToString(CultureInfo.InvariantCulture),["held"]=held.ToString(CultureInfo.InvariantCulture)});
            return Reply(ship.Cargo,now);
        }
        if(final==held)return Reply(ship.Cargo,now);
        var (rule,remove)=Removal(ship.Cargo,Match,final,commodity);
        if(remove==0)return Reply(ship.Cargo,now);
        var cargo=Reduce(ship.Cargo,rule,remove);
        Commit(account,WithShip(save,ship with{Cargo=cargo.ToArray()},save.Snapshot.Credits));
        return Reply(cargo,now);
    }

    /// <summary>
    /// Which rows an eject reduces, and by how much. EVIDENCE (full-20261119-231024, 2026-11-19T20:12:51Z): the query has no stolen marker and no
    /// qty, only finalQty. With one class of the good held, finalQty is that class's count (held - finalQty units leave), as before.
    /// <para>POLICY (no captured eject with stolen and clean units of one good): the client may count finalQty over the whole good or per class
    /// (stolen and clean are separate rows to it). Every valid reading is computed (total, stolen only, clean only) and the one that removes the
    /// fewest units wins, so no clean or stolen unit is lost to a misread; a zero reading (a retry, or a diverged client that adopts the replied hold)
    /// removes nothing. Ties prefer the stolen class (jettisoning usually targets stolen goods); the total reading removes stolen rows first. A
    /// reading that is not the plain total is logged (cargo.eject.ambiguous).</para>
    /// </summary>
    private static (Func<NativeCargoSnapshot,bool> Rule,long Remove) Removal(IReadOnlyList<NativeCargoSnapshot> rows,Func<NativeCargoSnapshot,bool> Match,uint final,string commodity)
    {
        long Held(Func<NativeCargoSnapshot,bool> rule)=>rows.Where(rule).Aggregate(0L,(sum,row)=>sum+row.Quantity);
        bool Stolen(NativeCargoSnapshot row)=>Match(row)&&NativeCargoDocuments.IsStolen(row);
        bool Clean(NativeCargoSnapshot row)=>Match(row)&&!NativeCargoDocuments.IsStolen(row);
        var total=Held(Match);var stolen=Held(Stolen);var clean=total-stolen;
        if(stolen==0||clean==0)return (Match,total-final);
        // Candidates in tie order: stolen, clean, total (a total reading is never below a class reading of the same finalQty).
        var readings=new List<(string Name,Func<NativeCargoSnapshot,bool> Rule,long Remove)>();
        if(final<=stolen)readings.Add(("stolen",Stolen,stolen-final));
        if(final<=clean)readings.Add(("clean",Clean,clean-final));
        readings.Add(("total",Match,total-final));
        var chosen=readings.MinBy(reading=>reading.Remove);
        if(readings.Count>1)
            OfflineDiagnostics.Current?.Write("warning","cargo","cargo.eject.ambiguous","An eject of a good held both stolen and clean; the reading that removes the fewest units was used.",
                new Dictionary<string,string?>{["commodity"]=commodity,["finalQty"]=final.ToString(CultureInfo.InvariantCulture),["stolen"]=stolen.ToString(CultureInfo.InvariantCulture),
                    ["clean"]=clean.ToString(CultureInfo.InvariantCulture),["reading"]=chosen.Name,["removed"]=chosen.Remove.ToString(CultureInfo.InvariantCulture)});
        return (chosen.Rule,chosen.Remove);
    }

    /// <summary>Removes <paramref name="remove"/> units of the matching rows: stolen rows first, then ordinary rows before mission rows; within each,
    /// the newest stack first.</summary>
    private static List<NativeCargoSnapshot> Reduce(IReadOnlyList<NativeCargoSnapshot> rows,Func<NativeCargoSnapshot,bool> Match,long remove)
    {
        var cargo=rows.ToList();
        // Stolen rows first (POLICY, Removal); then ordinary rows, then mission rows; within each, the last row first (the newest stack).
        foreach(var index in Enumerable.Range(0,cargo.Count).Where(index=>Match(cargo[index])).OrderBy(index=>NativeCargoDocuments.IsStolen(cargo[index])?0:1)
            .ThenBy(index=>NativeCargoDocuments.IsMission(cargo[index])?1:0).ThenByDescending(index=>index).ToArray())
        {
            if(remove==0)break;
            var row=cargo[index];var take=(uint)Math.Min(remove,row.Quantity);remove-=take;var left=row.Quantity-take;
            cargo[index]=row with{Quantity=left,TotalValue=left==0?0:checked((long)((Int128)row.TotalValue*left/row.Quantity))};
        }
        cargo.RemoveAll(row=>row.Quantity==0);
        return cargo;
    }

    private static NativeDataReply Reply(IEnumerable<NativeCargoSnapshot> cargo,long now)
    {
        var inventory=new XElement("inventory","");
        foreach(var row in cargo)inventory.Add(NativeCargoDocuments.Xml(row));
        return XmlReply(new XElement("data",inventory,new XElement("lastModified",new XElement("sec",now/1000),new XElement("ms",now%1000))));
    }
}
