using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace DangerouslyOffline.Core;

/// <summary>
/// The one official shape of a hold item in every server document that carries the current hold (market/list and market/trade
/// inventory, mission/cargodepot collect/deliver/state inventory, ship/scan and cargo/eject XML inventory, commander/ship and
/// rebuy/resurrect ship cargo). Captured order (full-20261028-213150 market/list 18:44:24Z, market/trade 18:44:31Z, savegame
/// 18:55:27Z; full-20261027-024126 cargodepot 00:18:23Z, ship/scan XML 00:26:15Z): commodity, origin, [powerplayOrigin],
/// [originSystem], owner, [mission], qty, value, [xyz], marked, stolen. <c>mission</c> is present only on mission cargo and
/// carries the mission id; the client keeps such rows out of the sellable market quantity, so a missing id makes mission
/// cargo look sellable (live run be8d3544: 54 depot units offered for sale, then refused 409). The save has no xyz source
/// (omitted). <c>stolen</c> is the row's own flag (<see cref="NativeCargoSnapshot.Stolen"/>): true / 1 for stolen goods, else false / 0
/// (EVIDENCE: official fleetcarrier/info rows serve "stolen":true; every captured hold row of these routes was clean).
/// </summary>
internal static class NativeCargoDocuments
{
    /// <summary>Mission cargo: a non-zero mission id. Official ordinary rows have no mission member; an imported 0 is ordinary.</summary>
    internal static bool IsMission(NativeCargoSnapshot row)=>row.Mission is {} mission&&mission!=0;
    /// <summary>Stolen goods: only an explicit true (null and false are clean, the stored form of a clean row is null).</summary>
    internal static bool IsStolen(NativeCargoSnapshot row)=>row.Stolen is true;
    /// <summary>The stored form of the flag: true, or null for clean (never a stored false).</summary>
    internal static bool? StolenFlag(bool stolen)=>stolen?true:null;

    internal static void Write(Utf8JsonWriter writer,NativeCargoSnapshot row)
    {
        writer.WriteStartObject();
        writer.WriteString("commodity",row.Commodity);writer.WriteNumber("origin",row.Origin??0);
        if(row.PowerplayOrigin is {} powerplay)writer.WriteNumber("powerplayOrigin",powerplay);
        if(row.OriginSystem is {} originSystem)writer.WriteNumber("originSystem",originSystem);
        writer.WriteNumber("owner",row.Owner);
        if(IsMission(row))writer.WriteNumber("mission",row.Mission!.Value);
        writer.WriteNumber("qty",row.Quantity);writer.WriteNumber("value",row.TotalValue);
        writer.WriteNumber("marked",row.Marked??0);writer.WriteBoolean("stolen",IsStolen(row));
        writer.WriteEndObject();
    }

    internal static JsonObject Node(NativeCargoSnapshot row)
    {
        var output=new JsonObject{["commodity"]=row.Commodity,["origin"]=row.Origin??0};
        if(row.PowerplayOrigin is {} powerplay)output["powerplayOrigin"]=powerplay;
        if(row.OriginSystem is {} originSystem)output["originSystem"]=originSystem;
        output["owner"]=row.Owner;
        if(IsMission(row))output["mission"]=row.Mission!.Value;
        output["qty"]=row.Quantity;output["value"]=row.TotalValue;output["marked"]=row.Marked??0;output["stolen"]=IsStolen(row);
        return output;
    }

    /// <summary>XML item (ship/scan, cargo/eject, the cargo bridge): the same members, stolen as 1 or 0.</summary>
    internal static XElement Xml(NativeCargoSnapshot row)=>new("item",
        new XElement("commodity",row.Commodity),new XElement("origin",row.Origin??0),
        row.PowerplayOrigin is {} powerplay?new XElement("powerplayOrigin",powerplay):null,
        row.OriginSystem is {} originSystem?new XElement("originSystem",originSystem):null,
        new XElement("owner",row.Owner),IsMission(row)?new XElement("mission",row.Mission!.Value.ToString(CultureInfo.InvariantCulture)):null,
        new XElement("qty",row.Quantity),new XElement("value",row.TotalValue),new XElement("marked",row.Marked??0),new XElement("stolen",IsStolen(row)?1:0));
}
