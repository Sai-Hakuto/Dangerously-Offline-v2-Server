using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The on-foot ship locker and suit backpack (MICRORESOURCES.md "On-foot locker model"): items, components, consumables and data with quantities,
/// held in <see cref="NativeOnFootInventory"/> and persisted with the profile ledger.
/// <list type="bullet">
/// <item>Locker: imported, issued with a starter outfit, or created independently on first use. A locker-only save can retain its
/// contents when the server adds the starter suit. Every change passes the inventory validator before assignment.</item>
/// <item>Rows: {id, missionId?, ownerId?, quantity, powerplayOrigin?, value: string} (EVIDENCE: the savegame, the vendor replies and the RPC84/RPC87
/// locker XML); a mission item and a plain stack of one id are two rows; value = the catalogue value (bartender sell price or Pioneer base, the same
/// rule as downloaddata), "0" for an id in neither catalogue. A locker row at quantity 0 is removed (EVIDENCE: the multisell reply).</item>
/// <item>Backpack: the client's last report (POLICY: the server never owns the backpack: the client moves items in and out of it on its own and only
/// reports the result). transferbackpack, updatebackpack and downloaddata set each reported row to its reported quantity (rows at 0 stay, as in the
/// captured hand-in backpack XML). The one exception is the OWNER POLICY consumable restock at a ship disembark (<see cref="NativeOnFootConsumables"/>):
/// its grants are kept apart from the report and settled by the client's next reports.</item>
/// <item>Locker side of transferbackpack: applied as the delta quantity − previousQuantity to the held row, clamped at 0 (POLICY, as the material
/// pickup: the server never adopts a client absolute; a divergence is logged); a retried body (the same SHA-256, <see cref="Replayed"/>) changes nothing.</item>
/// <item>A commander death or resurrect resets the backpack report (<see cref="ClearBackpack"/>); a profile import keeps the held backpack and active mission
/// items (<see cref="Imported"/>).</item>
/// <item>Backpack reports are per row, never authoritative for a whole category (EVIDENCE: 22 updatebackpack bodies each carried one components row while the
/// later embark transfer moved 7 or 8 component rows).</item>
/// <item>Suit, weapon and loadout routes refuse a host-owned inventory (<see cref="ImportedInventory"/>): the savegame serves only its locker.</item>
/// </list>
/// </summary>
internal static class NativeOnFootLocker
{
    /// <summary>The ship-locker / backpack lists in their captured order.</summary>
    internal static readonly string[] Lists=["items","components","consumables","datas"];
    /// <summary>EVIDENCE row member order (the downloaddata reply and the locker XML).</summary>
    internal static readonly string[] RowOrder=["id","missionId","ownerId","quantity","powerplayOrigin","value"];
    /// <summary>POLICY: the largest quantity of one row (as the vendor stack bound).</summary>
    internal const int MaximumStack=NativeOnFootVendorServices.MaximumStack;

    /// <summary>The commander's on-foot inventory: the imported one, or a host-owned one created now (write paths only).</summary>
    internal static NativeOnFootInventory Inventory(AccountState account)
    {
        if(account.NativeProfile.OnFoot is {} held)return held;
        var created=NativeProfileImport.ValidateOnFoot([],[],Empty(),[],null);
        account.NativeProfile.OnFoot=created;
        return created;
    }
    /// <summary>A host-owned inventory (created by this server, no imported on-foot inventory).</summary>
    internal static bool HostOwned(AccountState account)=>account.NativeProfile.OnFoot is not null&&!account.NativeProfile.Imported;
    /// <summary>Full imported or local equipment. A locker alone does not make a loadout.</summary>
    internal static NativeOnFootInventory? Equipment(AccountState account)
    {
        var inventory = account.NativeProfile.OnFoot;
        return account.NativeProfile.Imported || inventory is { Loadouts.Count: > 0, Suits.ValueKind: JsonValueKind.Array }
            && inventory.Suits.GetArrayLength() > 0 ? inventory : null;
    }
    internal static JsonObject Empty()
    {
        var lists=new JsonObject();
        foreach(var name in Lists)lists[name]=new JsonArray();
        return lists;
    }
    /// <summary>A mutable copy of the locker (four lists; empty without an inventory).</summary>
    internal static JsonObject Locker(AccountState account)=>Copy(account.NativeProfile.OnFoot?.ShipLocker);
    /// <summary>A mutable copy of the backpack (four lists; empty before the first report).</summary>
    internal static JsonObject Backpack(AccountState account)=>Copy(account.NativeProfile.OnFoot?.Backpack);
    private static JsonObject Copy(JsonElement? element)
    {
        var lists=element is {ValueKind:JsonValueKind.Object} value?JsonNode.Parse(value.GetRawText())!.AsObject():new JsonObject();
        if(lists["data"] is JsonArray legacy&&lists["datas"] is null){lists.Remove("data");lists["datas"]=legacy;}
        foreach(var name in Lists)if(lists[name] is not JsonArray)lists[name]=new JsonArray();
        return lists;
    }

    /// <summary>
    /// Assigns a changed locker (validated as an import, InvalidDataException otherwise: nothing assigned) and, when given, the backpack. Creates the
    /// host-owned inventory when the commander has none.
    /// </summary>
    internal static void Store(AccountState account,JsonObject locker,JsonObject? backpack=null)=>Assign(account,Validate(account,locker,backpack),backpack);
    /// <summary>The locker through the import validator (InvalidDataException otherwise); nothing is assigned. The backpack is shape-checked too.</summary>
    internal static JsonElement Validate(AccountState account,JsonObject locker,JsonObject? backpack=null)
    {
        var held=account.NativeProfile.OnFoot;
        var validated=held is null?NativeProfileImport.ValidateOnFoot([],[],locker,[],null).ShipLocker:NativeOnFootVendorServices.ValidatedLocker(held,locker);
        if(backpack is not null)ValidateLists(backpack);
        return validated;
    }
    /// <summary>Assigns a locker <see cref="Validate"/> returned (and the checked backpack), creating the host-owned inventory when needed.</summary>
    internal static void Assign(AccountState account,JsonElement locker,JsonObject? backpack=null)
    {
        var onFoot=Inventory(account);
        onFoot.ShipLocker=locker;
        if(backpack is not null)onFoot.Backpack=JsonSerializer.SerializeToElement(backpack,CoreJsonContext.Default.JsonNode);
    }
    private static void ValidateLists(JsonObject lists)
    {
        if(lists.Count!=Lists.Length||Lists.Any(name=>lists[name] is not JsonArray array||array.Count>NativeProfileImport.MaximumInventory||array.Any(row=>row is not JsonObject)))
            throw new InvalidDataException("Invalid on-foot backpack.");
    }

    // ---------------------------------------------------------------- rows

    internal static uint Id(JsonObject row)=>row["id"] is JsonValue value&&value.TryGetValue<uint>(out var id)?id:0;
    internal static ulong Mission(JsonObject row)=>row["missionId"] is JsonValue value&&value.TryGetValue<ulong>(out var id)?id:0;
    internal static int Quantity(JsonObject row)=>row["quantity"] is JsonValue value&&value.TryGetValue<int>(out var count)&&count>=0?count:0;
    /// <summary>The row of (id, missionId) in a list (missionId 0: the plain stack), or null.</summary>
    internal static JsonObject? Row(JsonArray list,uint id,ulong mission)=>list.OfType<JsonObject>().FirstOrDefault(row=>Id(row)==id&&Mission(row)==mission);
    /// <summary>The ship-locker list of an on-foot id: the bartender list (items, components, datas), consumables for a Pioneer consumable, else null.</summary>
    internal static string? ListOf(uint id)=>NativeOnFootVendorServices.BartenderRows.FirstOrDefault(row=>row.Id==id)?.Locker
        ??(NativeOnFootVendorServices.Consumables.Any(item=>item.Id==id)?"consumables":null);
    /// <summary>A new row in the captured member order.</summary>
    internal static JsonObject NewRow(uint id,int quantity,ulong mission=0,IReadOnlyDictionary<string,ulong>? extra=null,long? value=null)
    {
        var row=new JsonObject{["id"]=id};
        if(mission!=0)row["missionId"]=mission;
        if(extra?.TryGetValue("ownerId",out var owner)==true)row["ownerId"]=owner;
        row["quantity"]=quantity;
        if(extra?.TryGetValue("powerplayOrigin",out var origin)==true)row["powerplayOrigin"]=origin;
        row["value"]=(value??NativeOnFootVendorServices.CatalogueValue(id)??(id==NativeNpcContactFamily.ItemId?NativeNpcContactFamily.ItemValue:0)).ToString(CultureInfo.InvariantCulture);
        return row;
    }
    /// <summary>Adds <paramref name="quantity"/> units to the (id, missionId) row of a list (a new row is appended), capped at <see cref="MaximumStack"/>.
    /// Returns the units actually added. <paramref name="value"/>: a known value for an id outside the catalogues (the upload's virus).</summary>
    internal static int Add(JsonObject lists,string list,uint id,int quantity,ulong mission=0,long? value=null)
    {
        var rows=lists[list]!.AsArray();
        if(Row(rows,id,mission) is {} held)
        {
            var next=(int)Math.Min(MaximumStack,(long)Quantity(held)+quantity);
            var added=next-Quantity(held);held["quantity"]=next;return added;
        }
        var count=Math.Min(MaximumStack,quantity);
        rows.Add(NewRow(id,count,mission,null,value));
        return count;
    }
    /// <summary>Removes every row of a mission (its mission items) from the lists. Returns whether any was removed.</summary>
    internal static bool RemoveMission(JsonObject lists,ulong mission)
    {
        var removed=false;
        foreach(var name in Lists)
        {
            var rows=lists[name]!.AsArray();
            foreach(var row in rows.OfType<JsonObject>().Where(row=>Mission(row)==mission).ToArray()){rows.Remove(row);removed=true;}
        }
        return removed;
    }

    /// <summary>The family key of the commander's active mission <paramref name="mission"/>, or null when the commander holds no such mission.</summary>
    internal static string? ActiveFamily(AccountState account,ulong mission)=>
        mission==0?null:account.NativeMissions?.Active.FirstOrDefault(value=>value.MissionId==mission)?.Offer.Family;

    /// <summary>
    /// Whether a row of <paramref name="mission"/> is still a mission item: the commander holds the mission, it has not failed, and its family still needs its
    /// items in this state (<see cref="NativeMissionFamily.NeedsItem"/>: the contact jobs only until the contact takes the item). A row of any other mission is
    /// stale (OWNER RULE 2026-11-22: a mission item stops being one as soon as its mission is handed over, handed in, abandoned, failed, expired or gone).
    /// <para>EVIDENCE (official 80092 run 2026-10-31): the hand-over sent no inventory call; the client dropped the item itself (the next embark transfer and
    /// the next RPC87 S30 backpack had no row of it); the hand-in RPC87 S28/S30 had none either. POLICY against the evidence (owner rule): the official locker
    /// kept a failed upload's virus with its missionId; here such a row is removed.</para>
    /// </summary>
    internal static bool Needed(AccountState account,ulong mission)
    {
        if(mission==0||account.NativeMissions?.Active.FirstOrDefault(value=>value.MissionId==mission) is not {} held)return false;
        if(NativeMissionFamilies.Find(held.Offer.Family) is not {} family)return true; // an unknown family is kept: nothing says its item is done
        return !family.PenaltyApplied(held)&&family.NeedsItem(held);
    }
    /// <summary>Removes the stale mission rows (<see cref="Needed"/>) of <paramref name="lists"/>; returns (missionId, rows removed) for each mission.</summary>
    private static Dictionary<ulong,int> RemoveStale(AccountState account,JsonObject lists)
    {
        var removed=new Dictionary<ulong,int>();
        foreach(var name in Lists)
        {
            var rows=lists[name]!.AsArray();
            foreach(var row in rows.OfType<JsonObject>().Where(row=>Mission(row) is var id and not 0&&!Needed(account,id)).ToArray())
            {rows.Remove(row);removed[Mission(row)]=removed.GetValueOrDefault(Mission(row))+1;}
        }
        return removed;
    }
    /// <summary>
    /// Removes every stored row (ship locker and backpack) of a mission that no longer needs its items, and logs each mission once per removal
    /// (microresources/locker.mission-item-removed: missionId, family or "gone", state, rows, where). Called after every mission call, before every client
    /// locker or backpack report, and so at login (RPC79). A store the validator refuses keeps everything (logged as refused). Returns the rows removed.
    /// </summary>
    internal static int Prune(AccountState account,string route)
    {
        if(account.NativeProfile.OnFoot is not {} onFoot)return 0;
        var lists=Locker(account);var pack=Backpack(account);
        var fromLocker=RemoveStale(account,lists);var fromPack=RemoveStale(account,pack);
        if(fromLocker.Count==0&&fromPack.Count==0)return 0;
        try{Store(account,lists,onFoot.Backpack is null?null:pack);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","locker.refused","An on-foot locker or backpack report was not stored.",
                new Dictionary<string,string?>{["route"]=route,["reason"]=error.Message});
            return 0;
        }
        var total=0;
        foreach(var mission in fromLocker.Keys.Union(fromPack.Keys))
        {
            var held=account.NativeMissions?.Active.FirstOrDefault(value=>value.MissionId==mission);
            var locker=fromLocker.GetValueOrDefault(mission);var backpack=fromPack.GetValueOrDefault(mission);total+=locker+backpack;
            OfflineDiagnostics.Current?.Write("info","microresources","locker.mission-item-removed","A mission no longer needs its item; its rows were removed.",
                new Dictionary<string,string?>{["route"]=route,["missionId"]=mission.ToString(CultureInfo.InvariantCulture),["family"]=held?.Offer.Family??"gone",
                    ["state"]=held?.State.ToString(CultureInfo.InvariantCulture),["lockerRows"]=locker.ToString(CultureInfo.InvariantCulture),
                    ["backpackRows"]=backpack.ToString(CultureInfo.InvariantCulture)});
        }
        return total;
    }

    /// <summary>
    /// The ship locker commander/savegame serves: the stored locker plus, for each active mission that must still carry its item
    /// (<see cref="NativeMissionFamily.CarriedItem"/>: the contact jobs before the hand-over), that item when the stored locker lacks it and the same response
    /// does not put it in the worn suit (<paramref name="suitCarriesBackpack"/>: the savegame's worn suit carries <see cref="ServedBackpack"/>, and that
    /// backpack holds the item); stale mission rows (<see cref="Needed"/>) are left out. Null when nothing differs (the stored locker, or the save's own empty
    /// one, is served as before).
    /// <para>POLICY (TEST 2026-11-21, the owner's contact delivery lost its item after a refused transfer): a relog brings the item back in the ship locker,
    /// unless the worn suit of the same savegame already carries it (no second copy). EVIDENCE that the client reads mission rows from the savegame locker:
    /// official login savegames 2026-10-31 listed the upload virus (datas, missionId). The read changes nothing stored; the diagnostic is written once per
    /// commander and mission per process (the savegame is composed for many internal reads).</para>
    /// </summary>
    internal static JsonObject? Served(AccountState account,bool suitCarriesBackpack=false)
    {
        // Aboard the SRV no suit is worn, but the next disembark from it serves the stored backpack (NativeVesselServices): the item counts as carried.
        var carried=suitCarriesBackpack||account.NativeSave is {OnFoot:null} save&&NativeSurfaceResume.ActiveRover(save) is not null;
        var lists=Locker(account);var pack=carried?ServedBackpack(account,log:false):null;var served=RemoveStale(account,lists).Count>0;
        foreach(var mission in account.NativeMissions?.Active??[])
        {
            if(NativeMissionFamilies.Find(mission.Offer.Family)?.CarriedItem(mission) is not {} item)continue;
            if(Row(lists[item.List]!.AsArray(),item.Id,mission.MissionId) is {} held&&Quantity(held)>0)continue;
            if(pack is not null&&Row(pack[item.List]!.AsArray(),item.Id,mission.MissionId) is {} packed&&Quantity(packed)>0)continue;
            Add(lists,item.List,item.Id,item.Quantity,mission.MissionId,item.Value);served=true;
            if(Once("locker",account,mission.MissionId))
                OfflineDiagnostics.Current?.Write("info","microresources","locker.mission-item-served","A mission's item was missing from the ship locker; the savegame serves it there.",
                    new Dictionary<string,string?>{["family"]=mission.Offer.Family,["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),
                        ["state"]=mission.State.ToString(CultureInfo.InvariantCulture),["list"]=item.List,["item"]=item.Id.ToString(CultureInfo.InvariantCulture),
                        ["quantity"]=item.Quantity.ToString(CultureInfo.InvariantCulture)});
        }
        return served?lists:null;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Kind,ulong Commander,ulong Mission),byte> Logged=new();
    private static bool Once(string kind,AccountState account,ulong mission)=>Logged.TryAdd((kind,account.NativeUserId,mission),0);

    /// <summary>
    /// The suit backpack the server serves in a loadout vessel's humanoid.backpack (vessel/disembark currentLoadout, and the worn suit of an on-foot
    /// savegame): only the stored backpack rows of the commander's active missions (their mission items) above 0, in the captured row form; null when there
    /// is none (the loadout's own backpack is kept).
    /// <para>EVIDENCE (official 80092 run, capture 2026-10-31): the client's disembark transfer moved the mission item from the locker to the backpack, and the
    /// vessel/disembark reply right after listed the backpack in currentLoadout.humanoid.backpack: five consumables and the datas row
    /// {id, missionId, quantity, value}. RE: the vessel's humanoid.backpack is one of the client's readers of the "backpack" member.</para>
    /// <para>POLICY (safety, 2026-11-22): the stored backpack is not authoritative for consumables, goods, components or data (a row the client used without a
    /// report stays above 0), and whether the client adds or replaces the served backpack is UNKNOWN, so no other row is served here (the ship disembark adds
    /// its consumable restock afterwards: <see cref="NativeOnFootConsumables.Serve"/>). Each served row is
    /// logged (microresources/backpack.mission-item-served; once per commander and mission per process for the savegame's internal reads).</para>
    /// </summary>
    internal static JsonObject? ServedBackpack(AccountState account,bool log=true,string route="disembark")
    {
        if(account.NativeProfile.OnFoot?.Backpack is null)return null;
        var stored=Backpack(account);var pack=Empty();var any=false;
        foreach(var name in Lists)
            foreach(var row in stored[name]!.AsArray().OfType<JsonObject>())
            {
                var mission=Mission(row);
                if(mission==0||Quantity(row)<=0||!Needed(account,mission)||ActiveFamily(account,mission) is not {} family)continue;
                pack[name]!.AsArray().Add(row.DeepClone());any=true;
                if(log&&(route=="disembark"||Once("backpack",account,mission)))
                    OfflineDiagnostics.Current?.Write("info","microresources","backpack.mission-item-served","A mission item of the stored backpack is served in the suit.",
                        new Dictionary<string,string?>{["route"]=route,["family"]=family,["missionId"]=mission.ToString(CultureInfo.InvariantCulture),["list"]=name,
                            ["item"]=Id(row).ToString(CultureInfo.InvariantCulture),["quantity"]=Quantity(row).ToString(CultureInfo.InvariantCulture)});
            }
        return any?pack:null;
    }
    /// <summary>Sets a loadout vessel's humanoid.backpack to <see cref="ServedBackpack"/> when there is one. Returns whether it was set.</summary>
    internal static bool AttachBackpack(AccountState account,JsonObject loadout,string route)
    {
        if(loadout["humanoid"] is not JsonObject humanoid||ServedBackpack(account,route:route) is not {} pack)return false;
        humanoid["backpack"]=pack;return true;
    }
    /// <summary>The disembark form of <see cref="AttachBackpack"/>: returns the loadout.</summary>
    internal static JsonObject WithBackpack(AccountState account,JsonObject loadout){AttachBackpack(account,loadout,"disembark");return loadout;}

    // ---------------------------------------------------------------- client reports

    /// <summary>One reported row: (list, id, quantity, previousQuantity, missionId, extra members).</summary>
    internal sealed record Reported(string List,uint Id,int Quantity,int Previous,ulong Mission,IReadOnlyDictionary<string,ulong> Extra);

    /// <summary>
    /// transferbackpack (already validated and conserved): the locker side as deltas, the backpack side as the reported quantities. Commits through
    /// <see cref="Store"/>; a row the import validator refuses leaves everything unchanged (the caller answers the transfer as before).
    /// </summary>
    internal static void ApplyTransfer(AccountState account,IReadOnlyList<Reported> locker,IReadOnlyList<Reported> backpack)
    {
        if(locker.Count==0&&backpack.Count==0)return;
        Prune(account,"transferbackpack");
        var lists=Locker(account);var pack=Backpack(account);var diverged=0;
        locker=KeepNeeded(account,locker,"transferbackpack");backpack=KeepNeeded(account,backpack,"transferbackpack");
        if(locker.Count==0&&backpack.Count==0)return;
        // Served consumables the client never took go back first, so the locker deltas below never clamp them away (NativeOnFootConsumables).
        var grants=NativeOnFootConsumables.Settle(account,lists,backpack);
        foreach(var row in locker)
        {
            var rows=lists[row.List]!.AsArray();var held=Row(rows,row.Id,row.Mission);
            var before=held is null?0:Quantity(held);
            // POLICY (TEST 2026-11-21): the item of a mission the commander holds takes the client's count. The client is the authority for what it
            // physically carries, the server never held the contact item at accept (RPC84 s20 hands it over in the backpack), and a clamped delta
            // either dropped the row or doubled it. Plain stacks keep the delta rule.
            var mission=row.Mission!=0&&Needed(account,row.Mission);
            if(before!=row.Previous)
            {
                if(mission)
                    OfflineDiagnostics.Current?.Write("info","microresources","locker.mission-item","A backpack transfer named another locker count for a mission item; the client's count is kept.",
                        new Dictionary<string,string?>{["list"]=row.List,["item"]=row.Id.ToString(CultureInfo.InvariantCulture),["missionId"]=row.Mission.ToString(CultureInfo.InvariantCulture),
                            ["server"]=before.ToString(CultureInfo.InvariantCulture),["clientBefore"]=row.Previous.ToString(CultureInfo.InvariantCulture),
                            ["clientAfter"]=row.Quantity.ToString(CultureInfo.InvariantCulture),["decision"]="client"});
                else diverged++;
            }
            var next=mission?Math.Clamp(row.Quantity,0,MaximumStack):(int)Math.Clamp((long)before+row.Quantity-row.Previous,0,MaximumStack);
            if(next==before)continue;
            if(next==0){rows.Remove(held);continue;}
            if(held is null)rows.Add(NewRow(row.Id,next,row.Mission,row.Extra.Where(pair=>pair.Key=="powerplayOrigin").ToDictionary()));
            else held["quantity"]=next;
        }
        Report(pack,backpack);
        if(diverged>0)
            OfflineDiagnostics.Current?.Write("warning","microresources","locker.diverged","A backpack transfer named a locker quantity the server does not hold; the delta was applied.",
                new Dictionary<string,string?>{["rows"]=diverged.ToString(CultureInfo.InvariantCulture)});
        Store(account,lists,pack);
        Inventory(account).ConsumableGrants=grants;
    }
    /// <summary>POLICY: the transfer bodies remembered as applied (replay keys), most recent last.</summary>
    internal const int MaximumTransferReplays=16;
    /// <summary>The replay key of a transfer body: SHA-256 of its bytes (as NativeMissionHost keys its replays).</summary>
    internal static string ReplayKey(byte[] body)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
    /// <summary>Whether the body was already applied (a retry whose reply was lost: nothing changes).</summary>
    internal static bool Replayed(AccountState account,string key)=>account.NativeProfile.OnFoot?.TransferReplays?.Contains(key)==true;
    /// <summary>Remembers an applied body (bounded, oldest dropped). Called after the transfer was stored.</summary>
    internal static void Remember(AccountState account,string key)
    {
        if(account.NativeProfile.OnFoot is not {} onFoot)return; // nothing was stored: nothing to replay
        var keys=onFoot.TransferReplays??=[];
        keys.Remove(key);keys.Add(key);
        if(keys.Count>MaximumTransferReplays)keys.RemoveRange(0,keys.Count-MaximumTransferReplays);
    }
    /// <summary>
    /// A commander death or resurrect: the suit backpack the client reported is gone (POLICY: the client rebuilds it from the loadout and reports again),
    /// so the stored report is reset to empty lists and no stale backpack is ever sent (RPC87 S30). Outstanding consumable grants (served at a disembark,
    /// never shown in a client report: <see cref="NativeOnFootConsumables"/>) go back to the ship locker first; nothing else changes.
    /// </summary>
    internal static void ClearBackpack(AccountState account)
    {
        NativeOnFootConsumables.Return(account,"death"); // served consumables the client never reported were never in the suit
        if(account.NativeProfile.OnFoot is {Backpack:{}} onFoot)onFoot.Backpack=JsonSerializer.SerializeToElement(Empty(),CoreJsonContext.Default.JsonNode);
    }
    /// <summary>
    /// A login that ends a walk beside the own ship or SRV aboard (NativeTaxiServices.EndRides): no client embark moves the backpack, so
    /// the stored one goes to the ship locker here, as the captured embark transfer does. Mission items go along into the ship; for the SRV they stay in
    /// the backpack, which the next disembark serves (<see cref="ServedBackpack"/>); the savegame locker has no second copy (<see cref="Served"/>).
    /// Units a full stack cannot take stay in the backpack; a locker the validator refuses changes nothing.
    /// <para>The remembered transfer bodies end here: the locker is as before the last disembark, so the next one may send the very same body, and taking it
    /// for a retry would leave the units in the locker while the client carries them (doubled at its next embark transfer).</para>
    /// </summary>
    internal static void Unload(AccountState account,bool intoShip)
    {
        if(account.NativeProfile.OnFoot is {} held)held.TransferReplays=null;
        NativeOnFootConsumables.Return(account,"login");
        Prune(account,"login");
        if(account.NativeProfile.OnFoot?.Backpack is null)return;
        var lists=Locker(account);var pack=Backpack(account);var moved=0;
        foreach(var name in Lists)
        {
            var rows=pack[name]!.AsArray();var locker=lists[name]!.AsArray();
            foreach(var row in rows.OfType<JsonObject>().ToArray())
            {
                var units=Quantity(row);var mission=Mission(row);
                if(units<=0||mission!=0&&!intoShip)continue;
                int added;
                if(Row(locker,Id(row),mission) is null)
                {
                    var kept=row.DeepClone().AsObject();added=Math.Min(MaximumStack,units);kept["quantity"]=added;locker.Add(kept);
                }
                else added=Add(lists,name,Id(row),units,mission);
                if(added<=0)continue;
                moved+=added;
                if(added==units)rows.Remove(row);else row["quantity"]=units-added;
            }
        }
        if(moved==0)return;
        try{Store(account,lists,pack);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","locker.refused","An on-foot locker or backpack report was not stored.",
                new Dictionary<string,string?>{["route"]="login",["reason"]=error.Message});
            return;
        }
        OfflineDiagnostics.Current?.Write("info","microresources","backpack.unloaded","A login into the own vehicle moved the suit backpack to the ship locker.",
            new Dictionary<string,string?>{["units"]=moved.ToString(CultureInfo.InvariantCulture),["into"]=intoShip?"ship":"srv"});
    }
    /// <summary>
    /// The on-foot inventory after a profile import (NativeProfileImport.Apply). A bundle without on-foot data keeps the held inventory (host-owned locker and
    /// backpack included). A bundle with on-foot data replaces it, but keeps the held backpack and every held locker row of an active mission (its mission
    /// item) the bundle lacks; held locker rows it replaces or drops are logged with counts. A merged locker the import validator refuses keeps the bundle's.
    /// </summary>
    internal static NativeOnFootInventory? Imported(AccountState account,NativeOnFootInventory? bundle)
    {
        var held=account.NativeProfile.OnFoot;
        if(bundle is null||held is null)return bundle??held;
        var active=(account.NativeMissions?.Active??[]).Select(mission=>mission.MissionId).ToHashSet();
        var previous=Locker(account);var merged=Copy(bundle.ShipLocker);
        int kept=0,replaced=0;
        foreach(var name in Lists)
            foreach(var row in previous[name]!.AsArray().OfType<JsonObject>())
            {
                var mission=Mission(row);
                if(mission!=0&&active.Contains(mission)&&Row(merged[name]!.AsArray(),Id(row),mission) is null){merged[name]!.AsArray().Add(row.DeepClone());kept++;}
                else replaced++;
            }
        var result=bundle;
        if(kept>0)
        {
            try{result=NativeProfileImport.ValidateOnFoot(Array(bundle.Suits),Array(bundle.WeaponRack),merged,
                bundle.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()),bundle.CurrentLoadout);}
            catch(InvalidDataException){result=bundle;replaced+=kept;kept=0;}
        }
        // Outstanding consumable grants are not kept: they left the held locker, which the bundle's replaces (returning them would create units).
        result.Backpack=held.Backpack;result.TransferReplays=held.TransferReplays;result.ConsumableGrants=null;
        result.PremiumBought=held.PremiumBought;result.PremiumWeek=held.PremiumWeek;
        if(replaced>0)
            OfflineDiagnostics.Current?.Write("warning","profile","import.locker.replaced","The profile import replaced locker rows the server held.",
                new Dictionary<string,string?>{["replaced"]=replaced.ToString(CultureInfo.InvariantCulture),["keptMissionRows"]=kept.ToString(CultureInfo.InvariantCulture),
                    ["hostOwned"]=(!account.NativeProfile.Imported).ToString()});
        return result;
    }
    private static JsonArray Array(JsonElement element)=>element.ValueKind==JsonValueKind.Array?JsonNode.Parse(element.GetRawText())!.AsArray():[];
    /// <summary>updatebackpack / downloaddata: each reported backpack row takes its reported quantity.</summary>
    internal static void ApplyBackpack(AccountState account,IReadOnlyList<Reported> backpack)
    {
        if(backpack.Count==0)return;
        Prune(account,"updatebackpack");
        backpack=KeepNeeded(account,backpack,"updatebackpack");
        if(backpack.Count==0)return;
        var pack=Backpack(account);var lists=Locker(account);
        var grants=NativeOnFootConsumables.Settle(account,lists,backpack);
        Report(pack,backpack);
        Store(account,lists,pack);
        Inventory(account).ConsumableGrants=grants;
    }
    /// <summary>The reported rows without those of a mission that no longer needs its items (each dropped row logged): nothing makes a stale row again.</summary>
    private static IReadOnlyList<Reported> KeepNeeded(AccountState account,IReadOnlyList<Reported> rows,string route)
    {
        var kept=new List<Reported>(rows.Count);
        foreach(var row in rows)
        {
            if(row.Mission==0||Needed(account,row.Mission)){kept.Add(row);continue;}
            OfflineDiagnostics.Current?.Write("info","microresources","locker.mission-item-dropped","A reported row of a mission that no longer needs its item was not stored.",
                new Dictionary<string,string?>{["route"]=route,["missionId"]=row.Mission.ToString(CultureInfo.InvariantCulture),["list"]=row.List,
                    ["item"]=row.Id.ToString(CultureInfo.InvariantCulture),["quantity"]=row.Quantity.ToString(CultureInfo.InvariantCulture)});
        }
        return kept;
    }
    private static void Report(JsonObject pack,IReadOnlyList<Reported> rows)
    {
        foreach(var row in rows)
        {
            var list=pack[row.List]!.AsArray();
            if(Row(list,row.Id,row.Mission) is {} held)held["quantity"]=row.Quantity;
            else list.Add(NewRow(row.Id,row.Quantity,row.Mission,row.Extra));
        }
    }

    // ---------------------------------------------------------------- XML

    /// <summary>
    /// The locker / backpack XML of RPC84 s18/s20 and RPC87 S28/S30 (EVIDENCE shape: root element, the four lists in order, an empty list self-closed
    /// "&lt;items /&gt;", each row an &lt;item&gt; with its members in the captured order, tab indentation, a trailing newline).
    /// </summary>
    internal static string Xml(string root,JsonObject lists)
    {
        var text=new StringBuilder();
        text.Append('<').Append(root).Append(">\r\n");
        foreach(var name in Lists)
        {
            var rows=(lists[name] as JsonArray)?.OfType<JsonObject>().ToArray()??[];
            if(rows.Length==0){text.Append("\t<").Append(name).Append(" />\r\n");continue;}
            text.Append("\t<").Append(name).Append(">\r\n");
            foreach(var row in rows)
            {
                text.Append("\t\t<item>\r\n");
                foreach(var member in RowOrder)
                {
                    if(row[member] is not JsonValue value)continue;
                    var shown=value.GetValueKind()==JsonValueKind.String?value.GetValue<string>():value.ToJsonString();
                    if(shown.Length==0||shown.Any(c=>!char.IsAsciiDigit(c)&&c!='-'))continue; // numbers only: nothing to escape
                    text.Append("\t\t\t<").Append(member).Append('>').Append(shown).Append("</").Append(member).Append(">\r\n");
                }
                text.Append("\t\t</item>\r\n");
            }
            text.Append("\t</").Append(name).Append(">\r\n");
        }
        text.Append("</").Append(root).Append(">\r\n");
        return text.ToString();
    }
}
