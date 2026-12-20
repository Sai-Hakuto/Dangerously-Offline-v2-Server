using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Suit consumables served from the ship locker at a ship disembark (MICRORESOURCES.md "Suit consumable restock").
/// <para>EVIDENCE (official full-20261031-044401 and full-20261105-015004, 13 own-ship disembarks): the CLIENT restocks the suit itself. Before each
/// vessel/disembark it sends transferbackpack moving each consumable from the locker up to the suit's cap, and at embark it moves them back; on foot, after
/// a use (updatebackpack) the ship's Resupply sends a one-row transferbackpack (03:21:43 use, 03:21:58 top-up). The cap is the backpack module's
/// specificMultipliers[id] (1 when absent) × consumableStackLimitMultiplier: Exploration C3 took 1/3/1/1/1 and Utility C1 1/2/1/2/1 of medkit 128932270,
/// energy cell 128941245 and grenades 128951161/2/3 with tens of each in the locker. Two official gaps: the first own-ship disembark after login sent no
/// transfer (02:06:38, locker stocked, reply backpack empty), and no transfer ever carried the e-breach 128961251 (the locker held some, Utility suit
/// worn: ×2). TEST 2026-11-28 (b390b024) behaves the same.</para>
/// <para>OWNER POLICY (2026-11-28): the suit starts full at every ship disembark, e-breaches included. The server fills what the client left out: for each
/// Pioneer consumable, cap − the stored backpack row (the client's report, its own disembark transfer arrives first) is taken from the locker, never
/// more than the locker holds, recorded as an outstanding grant (<see cref="NativeOnFootInventory.ConsumableGrants"/>) and served in the disembark
/// reply's currentLoadout.humanoid.backpack (with the stored consumable rows, as the official reply listed the whole backpack).</para>
/// <para>UNKNOWN: whether the client takes the served backpack (it kept its consumables while our reply served an empty one: it ignores the reply or adds
/// to it within the cap). So a grant stays outstanding until the client's first backpack report of that id decides: previousQuantity ≥ the grant shows
/// the client holds it (adopted: the client's count owns the units from then on); a lower one shows it never got it (the grant returns to the locker).
/// An outstanding grant also returns at the next ship embark (after the client's embark transfer), at the next ship disembark (before a new grant) and at
/// a death or resurrect. Nothing is created: every granted unit is either in the client's reports or back in the locker. Each decision is logged
/// (microresources/consumable.granted|adopted|returned): the owner's next test answers the UNKNOWN.</para>
/// </summary>
internal static class NativeOnFootConsumables
{
    /// <summary>POLICY: the largest cap honoured (a hand-edited multiplier cannot empty the locker).</summary>
    internal const int MaximumCap=20;

    /// <summary>The cap of a consumable in a suit backpack module (null: no backpack, cap 0).</summary>
    internal static int Cap(JsonObject? backpack,uint id)
    {
        if(backpack is null)return 0;
        var stack=Number(backpack["consumableStackLimitMultiplier"])??1;
        var specific=Number((backpack["specificMultipliers"] as JsonObject)?[id.ToString(CultureInfo.InvariantCulture)])??1;
        var cap=Math.Floor(stack*specific);
        return cap<=0||double.IsNaN(cap)?0:(int)Math.Min(MaximumCap,cap);
    }
    // A built JsonValue keeps its CLR type (TryGetValue<double> fails on an int), so the number is read from its JSON text.
    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number
        &&double.TryParse(value.ToJsonString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var number)&&double.IsFinite(number)?number:null;

    /// <summary>
    /// The backpack module of the suit an imported loadout wears: the suit whose uid is the loadout's (EVIDENCE: TEST imported inventory, loadout uid =
    /// suit uid), else the suit type's catalogue multipliers (<see cref="NativeOnFootVendorServices.SuitKinds"/>, from the loadout name). Null: no such
    /// loadout, or a legacy partial inventory without a backpack module.
    /// </summary>
    internal static JsonObject? WornBackpack(NativeOnFootInventory onFoot,ulong loadoutId)
    {
        var loadout=onFoot.Loadouts.FirstOrDefault(entry=>entry.ValueKind==JsonValueKind.Object&&ULong(entry,"id")==loadoutId);
        if(loadout.ValueKind!=JsonValueKind.Object)return null;
        if(ULong(loadout,"uid") is {} uid&&onFoot.Suits.ValueKind==JsonValueKind.Array)
            foreach(var suit in onFoot.Suits.EnumerateArray())
                if(suit.ValueKind==JsonValueKind.Object&&ULong(suit,"uid")==uid
                    &&suit.TryGetProperty("fixedSlots",out var slots)&&slots.ValueKind==JsonValueKind.Object
                    &&slots.TryGetProperty("Backpack",out var backpack)&&backpack.ValueKind==JsonValueKind.Object)
                    return JsonNode.Parse(backpack.GetRawText())!.AsObject();
        var name=loadout.TryGetProperty("name",out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
        if(NativeOnFootVendorServices.SuitOf(name) is not {} worn)return null;
        var specific=new JsonObject();
        foreach(var (id,multiplier) in worn.Kind.Specific)specific[id.ToString(CultureInfo.InvariantCulture)]=multiplier;
        return new JsonObject{["consumableStackLimitMultiplier"]=1,["specificMultipliers"]=specific};
    }
    private static ulong? ULong(JsonElement entry,string name)=>entry.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetUInt64(out var number)?number:null;

    /// <summary>
    /// A ship disembark wearing <paramref name="loadoutId"/>: returns any outstanding grant, then grants cap − stored for each Pioneer consumable from the
    /// plain locker stack. Returns the consumable rows to serve (stored rows above 0 with the grants added), or null when nothing is granted (the reply is
    /// left as before). A locker the validator refuses grants nothing.
    /// </summary>
    internal static JsonArray? Grant(AccountState account,ulong loadoutId)
    {
        if(account.NativeProfile.OnFoot is not {} onFoot||!Return(account,"disembark"))return null; // an unreturned grant is never overwritten
        var backpack=WornBackpack(onFoot,loadoutId);
        if(backpack is null)return null;
        var lists=NativeOnFootLocker.Locker(account);var stored=NativeOnFootLocker.Backpack(account);
        var locker=lists["consumables"]!.AsArray();var carried=stored["consumables"]!.AsArray();
        var grants=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var (id,_) in NativeOnFootVendorServices.Consumables)
        {
            var held=NativeOnFootLocker.Row(carried,id,0) is {} row?NativeOnFootLocker.Quantity(row):0;
            var want=Cap(backpack,id)-held;
            if(want<=0||NativeOnFootLocker.Row(locker,id,0) is not {} stock)continue;
            var take=Math.Min(want,NativeOnFootLocker.Quantity(stock));
            if(take<=0)continue;
            var left=NativeOnFootLocker.Quantity(stock)-take;
            if(left==0)locker.Remove(stock);else stock["quantity"]=left;
            grants[Key(id)]=take;
        }
        if(grants.Count==0)return null;
        try{NativeOnFootLocker.Store(account,lists);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","consumable.refused","A consumable restock was not stored.",
                new Dictionary<string,string?>{["reason"]=error.Message});
            return null;
        }
        onFoot.ConsumableGrants=grants;
        var served=new JsonArray();
        foreach(var (id,_) in NativeOnFootVendorServices.Consumables)
        {
            var held=NativeOnFootLocker.Row(carried,id,0) is {} row?NativeOnFootLocker.Quantity(row):0;
            var count=held+grants.GetValueOrDefault(Key(id));
            if(count>0)served.Add(NativeOnFootLocker.NewRow(id,count));
        }
        OfflineDiagnostics.Current?.Write("info","microresources","consumable.granted","Suit consumables were taken from the ship locker and served at disembark.",
            new Dictionary<string,string?>{["loadout"]=loadoutId.ToString(CultureInfo.InvariantCulture),["grants"]=Describe(grants)});
        return served;
    }

    /// <summary>
    /// The client's backpack rows of a report (transferbackpack backpack side, updatebackpack): the first report of a granted id decides it (see the class
    /// summary). Returned grants are added to <paramref name="lists"/> (the locker the caller stores); the remaining grants are returned for the caller to
    /// assign after its store succeeded (null: none outstanding).
    /// </summary>
    internal static Dictionary<string,int>? Settle(AccountState account,JsonObject lists,IReadOnlyList<NativeOnFootLocker.Reported> backpack)
    {
        var held=account.NativeProfile.OnFoot?.ConsumableGrants;
        if(held is null||held.Count==0)return held;
        var grants=new Dictionary<string,int>(held,StringComparer.Ordinal);
        // The stored rows are those the grant was served on top of (any report of a granted id settles it, so they are unchanged since the grant).
        var carried=NativeOnFootLocker.Backpack(account)["consumables"]!.AsArray();
        foreach(var row in backpack)
        {
            if(row.List!="consumables"||row.Mission!=0||!grants.TryGetValue(Key(row.Id),out var granted))continue;
            grants.Remove(Key(row.Id));
            var before=NativeOnFootLocker.Row(carried,row.Id,0) is {} stored?NativeOnFootLocker.Quantity(stored):0;
            var adopted=row.Previous>=before+granted; // the client counts the whole served row, not only the grant
            if(!adopted)NativeOnFootLocker.Add(lists,"consumables",row.Id,granted);
            OfflineDiagnostics.Current?.Write("info","microresources",adopted?"consumable.adopted":"consumable.returned",
                adopted?"The client reported a served consumable: it holds the grant.":"The client's first report shows it never took a served consumable; it is back in the locker.",
                new Dictionary<string,string?>{["item"]=row.Id.ToString(CultureInfo.InvariantCulture),["granted"]=granted.ToString(CultureInfo.InvariantCulture),
                    ["served"]=(before+granted).ToString(CultureInfo.InvariantCulture),["clientBefore"]=row.Previous.ToString(CultureInfo.InvariantCulture),
                    ["clientAfter"]=row.Quantity.ToString(CultureInfo.InvariantCulture)});
        }
        return grants.Count==0?null:grants;
    }

    /// <summary>
    /// Returns every outstanding grant to the ship locker (a ship embark, a new disembark, a death or resurrect). A refused store keeps them, as does a full
    /// stack for the units it cannot take. Returns whether nothing is outstanding afterwards.
    /// </summary>
    internal static bool Return(AccountState account,string route)
    {
        if(account.NativeProfile.OnFoot is not {ConsumableGrants:{Count:>0} grants} onFoot)return true;
        var lists=NativeOnFootLocker.Locker(account);var left=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var (key,units) in grants)
            if(uint.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&units>0
                &&NativeOnFootLocker.Add(lists,"consumables",id,units) is var added&&added<units)left[key]=units-added;
        try{NativeOnFootLocker.Store(account,lists);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","consumable.refused","Outstanding suit consumables could not be returned to the locker.",
                new Dictionary<string,string?>{["route"]=route,["reason"]=error.Message});
            return false;
        }
        OfflineDiagnostics.Current?.Write("info","microresources","consumable.returned","Served suit consumables the client never reported are back in the ship locker.",
            new Dictionary<string,string?>{["route"]=route,["grants"]=Describe(grants),["kept"]=left.Count==0?null:Describe(left)});
        onFoot.ConsumableGrants=left.Count==0?null:left;
        return left.Count==0;
    }

    /// <summary>Puts the served consumable rows in a loadout vessel's humanoid.backpack (the mission rows already served are kept).</summary>
    internal static void Serve(JsonObject loadout,JsonArray? consumables)
    {
        if(consumables is null||loadout["humanoid"] is not JsonObject humanoid)return;
        if(humanoid["backpack"] is not JsonObject pack)humanoid["backpack"]=pack=NativeOnFootLocker.Empty();
        foreach(var name in NativeOnFootLocker.Lists)if(pack[name] is not JsonArray)pack[name]=new JsonArray();
        var rows=pack["consumables"]!.AsArray();
        foreach(var row in consumables.OfType<JsonObject>())
        {
            var id=NativeOnFootLocker.Id(row);
            if(NativeOnFootLocker.Row(rows,id,0) is {} held)held["quantity"]=NativeOnFootLocker.Quantity(row);else rows.Add(row.DeepClone());
        }
    }

    private static string Key(uint id)=>id.ToString(CultureInfo.InvariantCulture);
    private static string Describe(IReadOnlyDictionary<string,int> grants)=>string.Join(",",grants.Select(pair=>pair.Key+"x"+pair.Value.ToString(CultureInfo.InvariantCulture)));
}
