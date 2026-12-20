using System.Globalization;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// A mission family served by the HTTP cargo depot (<see cref="NativeCargoDepotServices"/>). Collect-and-deliver (delivery 79966 and its INFERRED
/// wing/founder variants): the depot issues mission cargo at the giver and takes it back at the drop-off. Deliver-only (INFERRED mining): the
/// commander hands in his own cargo of the mission commodity at the drop-off (the giver), in parts, and nothing is collected.
/// </summary>
internal interface INativeCargoDepotFamily
{
    string Key{get;}
    /// <summary>True: collect at the giver, deliver mission-tagged units; false: deliver-only from the commander's untagged cargo.</summary>
    bool DepotCollects{get;}
    /// <summary>The market and system where deliveries are accepted.</summary>
    (ulong Market,ulong System) DepotDropOff(NativeMission mission);
}

/// <summary>
/// The mission cargo depot (HTTP, stable host; refused by the hot read module): GET mission/cargodepot/state, PUT mission/cargodepot/collect
/// and PUT mission/cargodepot/deliver for the commander's active depot missions (<see cref="INativeCargoDepotFamily"/>). The depot state is the mission ledger entry
/// (<see cref="NativeMission.Collected"/>, <see cref="NativeMission.Delivered"/>) and the hold rows marked with the mission id, so every change
/// commits with the cargo in one StateStore transaction (the caller's). Shapes captured once (private corpus, delivery run of 2026-10-27);
/// MISSIONS.md "Delivery".
/// <para>Retries are idempotent through finalQty, the units of this mission the current hold carries after the call: a collect/deliver whose
/// finalQty already equals the hold is answered with the unchanged state; any other mismatch is a 409.</para>
/// </summary>
internal static class NativeCargoDepotServices
{
    internal const string StatePath="/2.0/elite/mission/cargodepot/state",CollectPath="/2.0/elite/mission/cargodepot/collect",DeliverPath="/2.0/elite/mission/cargodepot/deliver";
    internal static bool Owns(string path)=>path is StatePath or CollectPath or DeliverPath;

    /// <param name="docking">Markets with a live docking grant in a system (the launch docking authority): like the turn-in, a granted market
    /// counts as docked, because no savegame PUT is guaranteed between docking and the depot call.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<long> nowMilliseconds,Func<ulong,IReadOnlyCollection<ulong>> docking)
    {
        if(!Owns(path))return null;
        NativeProfileData.OwnCommander(account,query);NativeProfileData.NoBody(body);
        if(ULong(query,"depotCmdrId")!=account.NativeUserId)throw new NativeDataException(403,"The cargo depot belongs to another commander.");
        var missionId=ULong(query,"missionId");
        var mission=account.NativeMissions?.Active.FirstOrDefault(value=>value.MissionId==missionId&&NativeMissionFamilies.Find(value.Offer.Family) is INativeCargoDepotFamily)
            ??throw new NativeDataException(404,"No cargo depot exists for that mission.");
        var family=(INativeCargoDepotFamily)NativeMissionFamilies.Find(mission.Offer.Family)!;
        var now=nowMilliseconds();
        if(path==StatePath)
        {
            NativeProfileData.Verb(method,"GET");
            return new(200,Write(writer=>DepotState(writer,account,mission,family)));
        }
        NativeProfileData.Verb(method,"PUT");
        // Dead (Snapshot.Alive=false or a pending death record): collect and deliver change the hold and the mission counters, so they are
        // refused before any other check, the idempotent retry included (POLICY: a retransmit of an already-applied call during death is
        // 409 and changes nothing; the client may resend after resurrect). The state GET above stays readable.
        NativeCombatServices.RequireAlive(account);
        // A failed mission stays listed until it is discarded (NativeMissionFailureChain); its cargo was released with the penalty, so the depot is closed.
        if(NativeMissionFailureChain.Done(mission))throw new NativeDataException(409,"The mission has failed.");
        var offer=mission.Offer;
        if(!string.Equals(NativeProfileData.Field(query,"commodityName"),offer.CargoCommodity,StringComparison.OrdinalIgnoreCase))
            throw new NativeDataException(409,"The cargo depot holds another commodity.");
        var quantity=(int)Long(query,"qty",1,offer.CargoQuantity);
        // Deliver-only: finalQty counts the commander's own units left aboard, which may exceed the mission quantity.
        var final=(int)Long(query,"finalQty",0,family.DepotCollects?offer.CargoQuantity:int.MaxValue);
        var save=Current(account);var ship=CurrentShip(save);
        // POLICY (deliver-only, INFERRED mining; no official depot call of such a mission is captured): the units "held" are the commander's untagged
        // rows of the commodity and finalQty is what is left of them after the hand-in; the retry rule below is the delivery one.
        var held=family.DepotCollects?Units(ship,mission.MissionId):OwnUnits(ship,offer.CargoCommodity);
        var collect=path==CollectPath;
        if(collect&&!family.DepotCollects)throw new NativeDataException(409,"This cargo depot only takes deliveries.");
        var available=offer.CargoQuantity-mission.Collected;
        // qty ≥ 1, so a hold already at finalQty, with at least qty units already counted for that operation, can only be a retry of a call that
        // committed (its reply was lost).
        if(held==final&&(collect?mission.Collected:mission.Delivered)>=quantity)return Reply(account,mission,family,save,now,collect?available+quantity:null);
        if(collect?held+quantity!=final:held-quantity!=final)throw new NativeDataException(409,"Cargo depot quantities differ from the server state.");
        if(offer.Expiry<=now/1000)throw new NativeDataException(409,"The delivery mission has expired.");
        var drop=family.DepotDropOff(mission);
        RequireAt(save,collect?offer.GiverMarket:drop.Market,collect?offer.GiverSystem:drop.System,docking);
        if(collect)
        {
            if(quantity>available)throw new NativeDataException(409,"The cargo depot has no more stock for this mission.");
            if(ship.Cargo.Sum(row=>(long)row.Quantity)+quantity>CargoCapacity(ship))throw new NativeDataException(409,"The hold lacks the free capacity.");
            if(ship.Cargo.Count(row=>row.Mission!=mission.MissionId)>=NativeMissionServices.MaximumRewardStacks)throw new NativeDataException(409,"The hold has too many cargo stacks.");
            mission.Collected+=quantity;
        }
        else
        {
            if(mission.Delivered+quantity>offer.CargoQuantity)throw new NativeDataException(409,"The delivery exceeds the mission cargo.");
            mission.Delivered+=quantity;
        }
        var next=WithShip(save,family.DepotCollects?WithUnits(ship,mission,final,save.Snapshot.CommanderNativeId):TakeOwnUnits(ship,offer.CargoCommodity,quantity),save.Snapshot.Credits);
        Commit(account,next);
        LogHold(collect?"collect":"deliver",mission,ship,CurrentShip(next),quantity);
        return Reply(account,mission,family,next,now,collect?available:null);
    }
    /// <summary>The commander's untagged clean units of a commodity in a hold (mission cargo excluded; case-insensitive symbol). EVIDENCE: the
    /// captured depot state requires_clean 1, requires_stolen 0, so stolen units are not deliverable.</summary>
    internal static int OwnUnits(NativeShipSnapshot ship,string commodity)=>
        (int)Math.Min(int.MaxValue,ship.Cargo.Where(row=>Deliverable(row,commodity)).Sum(row=>(long)row.Quantity));
    private static bool Deliverable(NativeCargoSnapshot row,string commodity)=>
        !NativeCargoDocuments.IsMission(row)&&!NativeCargoDocuments.IsStolen(row)&&string.Equals(row.Commodity,commodity,StringComparison.OrdinalIgnoreCase);
    /// <summary>The hold with <paramref name="units"/> untagged clean units of a commodity removed, row by row in hold order (each row's value pro
    /// rata). The caller has checked <see cref="OwnUnits"/> ≥ units.</summary>
    internal static NativeShipSnapshot TakeOwnUnits(NativeShipSnapshot ship,string commodity,int units)
    {
        var left=units;var rows=new List<NativeCargoSnapshot>();
        foreach(var row in ship.Cargo)
        {
            if(left<=0||!Deliverable(row,commodity)||row.Quantity==0){rows.Add(row);continue;}
            var take=(uint)Math.Min(row.Quantity,(uint)left);left-=(int)take;
            if(take<row.Quantity)rows.Add(row with{Quantity=row.Quantity-take,TotalValue=(long)Math.Round((double)row.TotalValue*(row.Quantity-take)/row.Quantity,MidpointRounding.AwayFromZero)});
        }
        if(left>0)throw new InvalidOperationException("The hold lacks the units to hand in.");
        return ship with{Cargo=rows};
    }

    /// <summary>
    /// Abandon or failure (POLICY, see <see cref="NativeDeliveryFamily.OnPenalty"/>): the mission's rows leave every hold; collected units not
    /// delivered are fined trunc(cash fine × undelivered / units), at most the balance. Returns the credit change (≤ 0).
    /// </summary>
    /// <param name="charge">False for a failure (decision 2026-11-23): the cargo leaves, no cash is charged.</param>
    internal static long Release(AccountState account,NativeMission mission,bool charge=true)
    {
        if(account.NativeSave is null)return 0;
        var save=account.NativeSave.ExportCurrent(account);
        var undelivered=Math.Max(0,mission.Collected-mission.Delivered);
        var fine=!charge||mission.Offer.CargoQuantity<=0?0:Math.Min(save.Snapshot.Credits,(long)Math.Truncate((double)mission.Offer.CashFine*undelivered/mission.Offer.CargoQuantity));
        var carrying=save.Snapshot.Vessels.Any(ship=>ship.Cargo.Any(row=>row.Mission==mission.MissionId));
        if(fine<=0&&!carrying)return 0;
        Commit(account,save with{Snapshot=save.Snapshot with
        {
            Credits=save.Snapshot.Credits-Math.Max(0,fine),
            Vessels=save.Snapshot.Vessels.Select(ship=>ship with{Cargo=ship.Cargo.Where(row=>row.Mission!=mission.MissionId).ToArray()}).ToArray(),
        }});
        return -Math.Max(0,fine);
    }

    /// <summary>Counts only (no ids beyond the mission, no commodity names): the hold before/after a committed depot call.</summary>
    private static void LogHold(string operation,NativeMission mission,NativeShipSnapshot before,NativeShipSnapshot after,int quantity)=>
        OfflineDiagnostics.Current?.Write("debug","business.missions","cargodepot."+operation,"Cargo depot call committed; server hold counts.",
            new Dictionary<string,string?>
            {
                ["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["qty"]=quantity.ToString(CultureInfo.InvariantCulture),
                ["capacity"]=CargoCapacity(after).ToString(CultureInfo.InvariantCulture),
                ["holdBefore"]=before.Cargo.Sum(row=>(long)row.Quantity).ToString(CultureInfo.InvariantCulture),
                ["holdAfter"]=after.Cargo.Sum(row=>(long)row.Quantity).ToString(CultureInfo.InvariantCulture),
                ["missionUnits"]=Units(after,mission.MissionId).ToString(CultureInfo.InvariantCulture),
                ["otherUnits"]=after.Cargo.Where(row=>row.Mission!=mission.MissionId).Sum(row=>(long)row.Quantity).ToString(CultureInfo.InvariantCulture),
                ["rows"]=after.Cargo.Count.ToString(CultureInfo.InvariantCulture),
                ["collected"]=mission.Collected.ToString(CultureInfo.InvariantCulture),["delivered"]=mission.Delivered.ToString(CultureInfo.InvariantCulture),
            });
    private static int Units(NativeShipSnapshot ship,ulong mission)=>(int)ship.Cargo.Where(row=>row.Mission==mission).Sum(row=>(long)row.Quantity);
    /// <summary>The hold with this mission's rows replaced by one row of <paramref name="units"/> (none at 0). Captured row: lowercase
    /// commodity, origin = the pick-up market, owner = the commander, marked 0, value = the cash fine pro rata (captured exact to the credit after the collect and after a partial delivery).</summary>
    private static NativeShipSnapshot WithUnits(NativeShipSnapshot ship,NativeMission mission,int units,ulong owner)
    {
        var rows=ship.Cargo.Where(row=>row.Mission!=mission.MissionId).ToList();
        if(units>0)rows.Add(new()
        {
            Commodity=mission.Offer.CargoCommodity.ToLowerInvariant(),Owner=owner,Quantity=(uint)units,Mission=mission.MissionId,Origin=mission.Offer.GiverMarket,Marked=0,
            TotalValue=(long)Math.Round((double)mission.Offer.CashFine*units/mission.Offer.CargoQuantity,MidpointRounding.AwayFromZero),
        });
        return ship with{Cargo=rows};
    }
    private static void RequireAt(NativeCommanderSave save,ulong market,ulong system,Func<ulong,IReadOnlyCollection<ulong>> docking)
    {
        var here=save.Profile.CurrentSystem;
        if((here&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask)||DockedMarket(save)!=market&&!docking(here).Contains(market))
            throw new NativeDataException(409,"The commander is not docked at the cargo depot's station.");
    }

    // ---------------------------------------------------------------- captured JSON shapes (key order as captured)
    private static NativeDataReply Reply(AccountState account,NativeMission mission,INativeCargoDepotFamily family,NativeCommanderSave save,long now,int? available)=>new(200,Write(writer=>
    {
        writer.WriteStartObject();
        writer.WriteStartArray("inventory");
        // The whole current hold, not only this mission's rows: the client replaces its hold with this array (captured full-20261028-213150:
        // the first collect listed two pre-existing trade rows without "mission" before the mission row). A mission-only array emptied the
        // client's hold of pre-existing cargo while the server still counted it (live run 8a933390: 54 + 42 shown as 42, next collect 409).
        foreach(var row in CurrentShip(save).Cargo)NativeCargoDocuments.Write(writer,row);
        writer.WriteEndArray();
        writer.WriteStartObject("lastModified");writer.WriteNumber("sec",now/1000);writer.WriteNumber("ms",now%1000);writer.WriteEndObject();
        writer.WritePropertyName("depotState");DepotState(writer,account,mission,family);
        // Captured on the collect only (54 when 54 were collected from a full depot). POLICY: the units the depot offered before this call.
        if(available is {} value)writer.WriteNumber("qtyAvailable",value);
        writer.WriteEndObject();
    }));
    /// <summary>The captured depot state (delivery). INFERRED for a deliver-only depot: requires_source 0, end location = the drop-off (the giver).</summary>
    private static void DepotState(Utf8JsonWriter writer,AccountState account,NativeMission mission,INativeCargoDepotFamily family)
    {
        var offer=mission.Offer;var commander=account.NativeUserId.ToString(CultureInfo.InvariantCulture);
        // POLICY: publish the actionable mission deadline. Official depot snapshots retain the record about six days longer,
        // but do not establish that collect/deliver remains available after the mission expires. Never advertise that retention as availability.
        var timeout=offer.Expiry;var drop=family.DepotDropOff(mission);
        var dropName=drop.Market==offer.GiverMarket?offer.GiverMarketName:offer.DestinationMarketName;
        writer.WriteStartObject();
        writer.WriteStartObject("_id");writer.WriteNumber("commander_id",account.NativeUserId);writer.WriteNumber("mission_id",mission.MissionId);writer.WriteEndObject();
        writer.WriteNumber("cash_reward",offer.BaseReward);writer.WriteNumber("cash_fine",offer.CashFine);writer.WriteNumber("rep_fine",offer.RepFine);
        writer.WriteNumber("requires_source",family.DepotCollects?1:0);writer.WriteNumber("requires_clean",1);writer.WriteNumber("requires_stolen",0);
        writer.WriteStartArray("commodities");
        writer.WriteStartObject();writer.WriteString("commodityName",offer.CargoCommodity);writer.WriteNumber("qty",offer.CargoQuantity);writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteNumber("origin",offer.GiverMarket);writer.WriteNumber("end_location",drop.Market);
        writer.WriteNumber("mission_giver_faction",offer.GiverFaction);writer.WriteNumber("mission_contact_faction",offer.GiverFaction);
        writer.WriteNumber("timeout",timeout);writer.WriteString("origin_name",offer.GiverMarketName);writer.WriteString("end_location_name",dropName);
        writer.WriteStartObject("expiresAt");writer.WriteStartObject("$date");writer.WriteString("$numberLong",(timeout*1000).ToString(CultureInfo.InvariantCulture));
        writer.WriteEndObject();writer.WriteEndObject(); // $date, then expiresAt
        Counts(writer,"collections",commander,offer.CargoCommodity,mission.Collected);
        Counts(writer,"deliveries",commander,offer.CargoCommodity,mission.Delivered);
        writer.WriteEndObject();
    }
    /// <summary>Captured {} before the first collect/deliver, then {"&lt;commander id&gt;": {"&lt;Commodity&gt;": units}}.</summary>
    private static void Counts(Utf8JsonWriter writer,string name,string commander,string commodity,int units)
    {
        writer.WriteStartObject(name);
        if(units>0){writer.WriteStartObject(commander);writer.WriteNumber(commodity,units);writer.WriteEndObject();}
        writer.WriteEndObject();
    }
    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))write(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
