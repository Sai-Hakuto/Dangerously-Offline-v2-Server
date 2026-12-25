using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Station services (refuel, repair, restock, prices), crew lounge
/// and station read services. Costs come from the single
/// server price schedule in NativeStationModel, which shipyard/prices publishes,
/// so the client's absolute finalCredits is checked against the same numbers.
/// NPC crew come from an imported profile or the station crew lounge (NativeCrewLounge: generated candidates, hire debits the
/// captured price); npccrew/assign and fire act on the roster. Exploration data sales are NativeExplorationSaleServices. Local news is
/// NativeNewsServices and statistics NativeCommanderStatistics (NEWS-STATS.md). Community goals (initiative/*) are NativeCommunityGoalServices. factioninfo
/// projects the commander reputation table (NativeReputationServices).
/// </summary>
internal static class NativeStationServices
{
    internal const string Prices="/2.0/elite/shipyard/prices",Refuel="/2.0/elite/ship/refuel",Repair="/2.0/elite/ship/repair",Restock="/2.0/elite/shipyard/restock",
        CrewList="/2.0/elite/npccrew/market/list",CrewHire="/2.0/elite/npccrew/market/hire",
        CrewFire="/2.0/elite/npccrew/fire",CrewAssign="/2.0/elite/npccrew/assign",
        FactionInfo="/2.0/elite/starsystem/factioninfo";
    internal const long DronePrice=100;
    private const int MaximumFormBytes=64*1024,MaximumListEntries=4096,MaximumFactionInfoItems=256;

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        INativeFactionDirectory? factions=null,Func<NativeReferencePrices?>? reference=null,Func<NativeModuleCatalogue?>? modules=null)
    {
        if(path is not(Prices or Refuel or Repair or Restock or CrewList or CrewHire
            or CrewFire or CrewAssign or FactionInfo))return null;
        NativeProfileData.OwnCommander(account,query);
        if(path is not(Restock or CrewAssign or Repair))NativeProfileData.NoBody(body);
        if(path is Refuel or Repair or Restock or CrewHire or CrewFire or CrewAssign)NativeCombatServices.RequireAlive(account);
        switch(path)
        {
            case Prices:
            {
                NativeProfileData.Verb(method,"GET");var ship=CurrentShip(Current(account));
                // Captured sections: ammunition, fuel, repair, vehicles (SRV restock by module id), fighters (by module id), drones (limpet unit
                // price, 100 in every capture). The fighter list comes from the private reference prices; the SRV list is the captured constant.
                var fighters=new JsonObject();
                foreach(var fighter in reference?.Invoke()?.Fighters??[])
                    fighters[fighter.Id.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["name"]=fighter.Name,["variant"]=fighter.Variant,["restock"]=fighter.Restock};
                // EVIDENCE (full-20261031-123111): the official fighters list also prices the Nomad (Lander01) rows; one the reference list lacks is added.
                foreach(var row in NativeLaunchbay.StoreVehiclePrices)
                    if(!fighters.ContainsKey(row.Id.ToString(CultureInfo.InvariantCulture)))
                        fighters[row.Id.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["name"]=row.Name,["variant"]=row.Variant,["restock"]=row.Restock};
                var vehicles=new JsonObject();
                foreach(var vehicle in NativeLaunchbay.Vehicles)
                    vehicles[vehicle.Id.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["name"]=vehicle.Name,["variant"]=vehicle.Variant,["restock"]=vehicle.Restock};
                return NativeDataReply.Json(new JsonObject{["prices"]=new JsonObject{["ammunition"]=AmmunitionPrices(ship,modules?.Invoke()),["fuel"]=FuelPrices(ship),["repair"]=RepairPrices(ship,reference?.Invoke()),
                    ["vehicles"]=vehicles,["fighters"]=fighters,["drones"]=DronePrice},
                    // Official reply (capture full-20261028-213150): the document names the ship it prices, {"shipId":<currentVesselId>,
                    // "shipName":"<hull symbol>"}. Without them the client keeps re-fetching (234 GETs in 30 min live vs 3 officially).
                    ["shipId"]=ship.Id,["shipName"]=ship.Name});
            }
            case Refuel:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
                var level=Quantity(query,"level");var reserve=Quantity(query,"reserve");var final=Long(query,"finalCredits");
                // UNITS (official captures, 28 refuels): the query level and reserve are TONS; every captured request asks for the full
                // main tank and the full reserve tank (reserve == the published reserveCapacity). The save's reserve.lvl (ReserveLevel) is
                // a FILL FRACTION (captured savegame reserve.lvl x reserveCapacity == the prices reserveLevel: 0.17344 x 1.14 = 0.19772,
                // 0.86146 x 1.08 = 0.93038). The two are never compared or subtracted. Live 409 (334925, Corsair 0.41 t reserve): the stored
                // fraction 0.915 was compared with the requested 0.41 t and refused as "cannot remove fuel".
                // The client is authoritative for its current fuel (the server learns it only from savegame uploads, which may lag), so
                // a target below the stored main level is not refused. Bounds: main within the recorded tank, reserve within MaximumReserveTons.
                if(level>ship.Fuel.Capacity||reserve>MaximumReserveTons)
                    throw new NativeDataException(409,"Native fuel exceeds the recorded tank bound.");
                // The client prices the refuel from its own current fuel and sends the balance; official replies settle at exactly that
                // finalCredits (credits == finalCredits, debit == the published costToRefuel in every capture). POLICY (SettleClientDebit):
                // accept its debit up to the price of both requested tanks filled from empty (plus tolerance and the 10-credit minimum),
                // never a credit increase or a negative balance; a debit is required when the main tank rises above the stored main level.
                var mainRise=Math.Max(0,level-ship.Fuel.Level);
                var bound=checked(Ceiling((decimal)level*FuelCostPerTon)+Ceiling((decimal)reserve*FuelCostPerTon));
                var credits=SettleClientDebit("refuel",save.Snapshot.Credits,Ceiling((decimal)mainRise*FuelCostPerTon),final,mainRise>0?1:0,
                    DebitBound(bound),new Dictionary<string,string?>
                    {
                        ["level"]=level.ToString("R",CultureInfo.InvariantCulture),["reserve"]=reserve.ToString("R",CultureInfo.InvariantCulture),
                        ["storedLevel"]=ship.Fuel.Level.ToString("R",CultureInfo.InvariantCulture),
                        ["storedReserveFraction"]=ship.Fuel.ReserveLevel.ToString("R",CultureInfo.InvariantCulture),
                        ["capacity"]=ship.Fuel.Capacity.ToString("R",CultureInfo.InvariantCulture),["fromEmpty"]=bound.ToString(CultureInfo.InvariantCulture),
                    });
                // The reserve tank is stored full (fraction 1): the captured post-refuel savegame uploads report reserve.lvl 1.
                var changed=ship with{Fuel=ship.Fuel with{Level=level,ReserveLevel=1f}};
                var candidate=WithShip(save,changed,credits);
                if(!changed.Equals(ship)||credits!=save.Snapshot.Credits)Commit(account,candidate);
                // Official reply: the requested level as fuelLevel, the requested reserve tons as reserveLevel and reserveCapacity.
                return XmlReply(new XElement("data",new XElement("credits",credits),new XElement("debt",candidate.Profile.Debt),
                    Xml("prices",FuelPrices(ship.Fuel.Capacity,level,reserve,reserve))));
            }
            case Repair:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
                // Client request builder (EliteDangerous64.exe 334925, 0x14344e600): either "&repairAll=1" alone, or an optional
                // "&hull=<uint>" followed by "&paintwork=<0|1>&integrity=<0|1>"; "&finalCredits=" always ends the query.
                // Official captures: paintwork=1&integrity=0, paintwork=0&integrity=1, hull=1000000&paintwork=1&integrity=1 (each debits the
                // published costToRepair of the selected parts; wear goes to 0) and repairAll=1 (hull + modules, wear unchanged).
                // Live (334925): the hull form carries a 2-byte body, read as a module selection list (RepairSelection).
                var all=Flag(query,"repairAll",false);var final=Long(query,"finalCredits");
                uint? hullTarget=query.ContainsKey("hull")?(uint)Long(query,"hull",0,FullHealth):null;
                var integrity=Flag(query,"integrity",false);var paint=Flag(query,"paintwork",false);
                // Logged before parsing so an unexpected live shape (400/404) still leaves a trace; length and shape only.
                if(body.Length!=0)OfflineDiagnostics.Current?.Write("info","business.station","repair.body","ship/repair carried a module selection body.",
                    new Dictionary<string,string?>{["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture),["bodyShape"]=RepairBodyShape(body)});
                var selected=RepairSelection(ship,body);
                // POLICY: a query with no part selected at all (never captured) is a full repair, as repairAll.
                if(!all&&hullTarget is null&&!query.ContainsKey("integrity")&&!query.ContainsKey("paintwork")&&selected.Count==0)all=true;
                var quote=new RepairQuote(ship,reference?.Invoke());
                if(all)hullTarget=FullHealth;
                bool Selected(NativeSlotSnapshot slot)=>slot.Module is not null&&(all||selected.Contains(slot.Name));
                var hullCost=hullTarget is {} target?quote.HullRepair(target):0;
                var moduleCost=AllSlots(ship).Where(Selected).Sum(slot=>quote.ModuleRepair(slot.Module!));
                var integrityCost=integrity?quote.IntegrityRepair:0;var paintCost=paint?quote.PaintRepair:0;
                var cost=checked(hullCost+moduleCost+integrityCost+paintCost);
                // POLICY (SettleClientDebit): the client totals its selection from the published document and charges at least
                // 10 credits (captured: a 1-credit paint job settled 9 lower). Its debit is charged when it is at most our price for the
                // selected parts (with tolerance, at least 10); any selection may cost the client minimum even when we price it 0.
                var combinedWear=!all&&hullTarget==FullHealth&&hullCost==0&&moduleCost==0&&paintCost>0&&integrityCost>0;
                var bound=RepairDebitBound(NativeContentBuild.LawAndDisorder(account),combinedWear,cost);
                var credits=SettleClientDebit("repair",save.Snapshot.Credits,cost,final,cost>0?1:0,bound,new Dictionary<string,string?>
                {
                    ["variant"]=all?"repairAll":hullTarget is not null?"hull":"wear",["hull"]=hullTarget?.ToString(CultureInfo.InvariantCulture),
                    ["integrity"]=integrity?"1":"0",["paintwork"]=paint?"1":"0",["hullCost"]=hullCost.ToString(CultureInfo.InvariantCulture),
                    ["moduleCost"]=moduleCost.ToString(CultureInfo.InvariantCulture),["integrityCost"]=integrityCost.ToString(CultureInfo.InvariantCulture),
                    ["paintCost"]=paintCost.ToString(CultureInfo.InvariantCulture),["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture),
                    ["bodyShape"]=RepairBodyShape(body),["modules"]=string.Join(',',selected),
                });
                NativeSlotSnapshot Fix(NativeSlotSnapshot slot)=>Selected(slot)?slot with{Module=slot.Module! with{HealthMillion=FullHealth}}:slot;
                var changed=ship with{Health=ship.Health with{HullMillion=hullTarget is {} hull?Math.Max(hull,ship.Health.HullMillion):ship.Health.HullMillion,
                        IntegrityMillion=integrity?0:ship.Health.IntegrityMillion,PaintworkMillion=paint?0:ship.Health.PaintworkMillion},
                    Modules=ship.Modules.Select(Fix).ToArray(),FixedModules=ship.FixedModules.Select(Fix).ToArray()};
                var candidate=WithShip(save,changed,credits);
                // Persist whenever anything changed (a damaged part is never priced 0: RepairQuote.ModulePartial).
                var damaged=!changed.Health.Equals(ship.Health)||AllSlots(ship).Any(slot=>Selected(slot)&&slot.Module!.HealthMillion<FullHealth);
                if(credits!=save.Snapshot.Credits||damaged)Commit(account,candidate);
                return XmlReply(new XElement("data",new XElement("credits",credits),new XElement("debt",candidate.Profile.Debt),Xml("prices",RepairPrices(changed,quote.Prices))));
            }
            case Restock:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);var ship=CurrentShip(save);
                var clientCost=Long(query,"cost",0);var final=Long(query,"finalCredits");var catalogue=modules?.Invoke();
                // Client builder (EliteDangerous64.exe 334925: per-item 0x141e4a230, rearm-all 0x141e4a2c0, entry formatter 0x141e1a130):
                //   ammo[<slot>]=<clip>,<hopper>          the levels AFTER the purchase: total=current+bought, clip=min(total,maxClip),
                //                                        hopper=total-clip (so the hopper may fall while the clip refills);
                //   launchbay[<slot>][SubSlot<i>]=<n>     n vehicle rebuilds bought for that bay subslot (fighter or SRV).
                // Rearm-all joins entries with '&' and also emits a separator for an item that formats to nothing (empty segments).
                // The query cost is bought x unit price, raised to 10 when between 1 and 10. Captured (6 of 6): full-rearm ammo bodies.
                var form=RestockForm(body);
                long price=0;var refill=new Dictionary<string,NativeModuleAmmo>(StringComparer.Ordinal);var met=new List<string>();
                foreach(var (slot,target) in form.Ammo)
                {
                    // Every slot the quote covers (AllSlots: fixed and ordinary, utility TinyHardpoint<n> heat sinks, chaff and point
                    // defence included) can be listed.
                    var module=AllSlots(ship).FirstOrDefault(entry=>entry.Name==slot)?.Module??throw new NativeDataException(404,"Unknown native ammunition slot.");
                    // A target the stored load already meets (same or more rounds) adds nothing and is kept unchanged (never lowered).
                    // Rearm-all lists full slots too (captured), so this alone is not a stale request; see the settlement below.
                    if(module.Ammo is {} held&&(long)held.Clip+held.Hopper>=(long)target.Clip+target.Hopper
                        &&(RearmBasis(module,catalogue) is not {Verified:true} limit||target.Clip<=limit.Maximum.Clip&&target.Hopper<=limit.Maximum.Hopper)){met.Add(slot);continue;}
                    if(module.Ammo is not {} load||RearmBasis(module,catalogue) is not {} basis)
                    {
                        // No proven maximum or price: the quote reported this load as full at no cost, so it is kept unchanged.
                        OfflineDiagnostics.Current?.Write("warning","business.station","restock.unpriced","Restock slot has no rearm basis; its load is kept.",
                            new Dictionary<string,string?>{["slot"]=slot,["module"]=module.Name,["reason"]=UnpricedReason(module,catalogue),
                                ["target"]=string.Create(CultureInfo.InvariantCulture,$"{target.Clip},{target.Hopper}")});
                        continue;
                    }
                    // An unverified maximum (RearmBasis.Verified false) takes the client's target, priced by the rounds it adds.
                    if(basis.Verified&&(target.Clip>basis.Maximum.Clip||target.Hopper>basis.Maximum.Hopper))
                    {
                        // Logged so a catalogue maximum that disagrees with the client's own can be corrected from the log.
                        OfflineDiagnostics.Current?.Write("warning","business.station","restock.above-maximum","Restock target exceeds the catalogue maximum.",
                            new Dictionary<string,string?>{["slot"]=slot,["module"]=module.Name,
                                ["target"]=string.Create(CultureInfo.InvariantCulture,$"{target.Clip},{target.Hopper}"),
                                ["maximum"]=string.Create(CultureInfo.InvariantCulture,$"{basis.Maximum.Clip},{basis.Maximum.Hopper}")});
                        throw new NativeDataException(409,"Native rearm target exceeds the catalogue maximum.");
                    }
                    price=checked(price+RearmCost(load,target,basis.CostPerRound));refill[slot]=target;
                }
                var bays=NativeLaunchbay.Entries(save,ship.Id);var restocked=new List<NativeLaunchbayEntry>();
                foreach(var (slot,subSlot,count) in form.Bays)
                {
                    var entry=bays.FirstOrDefault(value=>value.Slot==slot&&value.SubSlot==subSlot)??throw new NativeDataException(404,"No launch-bay subslot is recorded there.");
                    if(count==0)continue;
                    var capacity=NativeLaunchbay.BayLayout(AllSlots(ship).FirstOrDefault(value=>value.Name==slot)?.Module?.Name)?.Rebuilds??entry.Rebuilds;
                    if((long)entry.Rebuilds+count>capacity)throw new NativeDataException(409,"Native launch-bay restock exceeds the bay capacity.");
                    price=checked(price+NativeLaunchbay.RestockPrice(entry,reference?.Invoke())*count);
                    restocked.Add(entry with{Rebuilds=entry.Rebuilds+count});
                }
                var detail=new Dictionary<string,string?>
                {
                    ["clientCost"]=clientCost.ToString(CultureInfo.InvariantCulture),["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture),
                    ["ammo"]=string.Join(',',form.Ammo.Select(value=>value.Slot)),["refilled"]=string.Join(',',refill.Keys),["met"]=string.Join(',',met),
                    ["bays"]=string.Join(',',form.Bays.Select(value=>value.Slot+"/"+value.SubSlot+"x"+value.Count.ToString(CultureInfo.InvariantCulture))),
                };
                long credits;
                // POLICY (SettleClientDebit), as repair and refuel: the client totals its selection from the published prices; its debit
                // is charged when it is at most our price (with tolerance, at least the 10-credit client minimum). A zero price settles at 0.
                long minimum=price>0?1:0,maximum=price==0?0:DebitBound(price);
                var reconciled=RestockFinal(account,save,price,clientCost,final,OfflineGameData.UnixNow());
                if(reconciled!=final)
                {
                    detail["balanceReconciled"]="recent-station-purchase";
                    final=reconciled;
                }
                if(met.Count==0||DebitAccepted(save.Snapshot.Credits,final,minimum,maximum))
                    credits=SettleClientDebit("restock",save.Snapshot.Credits,price,final,minimum,maximum,detail);
                else
                {
                    // POLICY: a debit outside the bound on a request naming an already met load was priced from a stale view (live
                    // 334925: a second press of the same heat-sink rearm resent the identical body and debit after the first had been
                    // applied, and its 409 left the client's rearm view waiting). It settles at the server price of what it still adds
                    // (0 for a pure repeat) and the reply carries the server balance, which resyncs the client.
                    if(price>save.Snapshot.Credits)throw new NativeDataException(409,"Insufficient credits for this native operation.");
                    credits=save.Snapshot.Credits-price;
                    detail["ours"]=price.ToString(CultureInfo.InvariantCulture);
                    detail["client"]=((Int128)save.Snapshot.Credits-final).ToString(CultureInfo.InvariantCulture);
                    OfflineDiagnostics.Current?.Write("warning","business.station","restock.stale",
                        "Restock named an already met ammunition load; settled at the server price.",detail);
                }
                NativeSlotSnapshot Refill(NativeSlotSnapshot slot)=>refill.TryGetValue(slot.Name,out var full)?slot with{Module=slot.Module! with{Ammo=full}}:slot;
                var rearmed=ship with{Modules=ship.Modules.Select(Refill).ToArray(),FixedModules=ship.FixedModules.Select(Refill).ToArray()};
                var candidate=refill.Count>0||restocked.Count>0||credits!=save.Snapshot.Credits?WithShip(save,rearmed,credits):save;
                foreach(var entry in restocked)candidate=NativeLaunchbay.With(candidate,ship.Id,entry);
                if(!ReferenceEquals(candidate,save))Commit(account,candidate);
                var committed=ReferenceEquals(candidate,save)?save:Current(account);
                // Official reply (full-20261025-191738 16:37:12 heat sinks, full-20261026-222937 19:33:58, full-20261027-024126 23:53:05):
                // {credits, debt, ship} with the full ship document (FullShip) carrying the new per-module ammo. No prices block; no
                // captured client re-GETs shipyard/prices after a restock, so this ship is its only refresh of the rearm view.
                return NativeDataReply.Json(new JsonObject{["credits"]=credits,["debt"]=committed.Profile.Debt,["ship"]=YardShip(account,FullShip(committed,CurrentShip(committed),account.NativeMining))});
            }
            case CrewList:
                NativeProfileData.Verb(method,"GET");
                return NativeCrewLounge.List(account,query);
            case CrewHire:
                NativeProfileData.Verb(method,"PUT");
                return NativeCrewLounge.Hire(account,query,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            case CrewFire:
                NativeProfileData.Verb(method,"PUT");Current(account);
                return NativeSquadronServices.Fire(account,ULong(query,"npcId"))
                    ??throw new NativeDataException(404,"No local crew member is employed with that identity.");
            case CrewAssign:
            {
                NativeProfileData.Verb(method,"PUT");Current(account);
                if(body.Length>MaximumFormBytes)throw new NativeDataException(413,"Native crew assignment exceeds its bound.");
                using var document=NativeJson.Parse(body);
                if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Native crew assignment requires an object.");
                foreach(var entry in document.RootElement.EnumerateObject())
                {
                    if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out _)||entry.Value.ValueKind!=JsonValueKind.Object
                        ||!entry.Value.TryGetProperty("role",out var role)||role.ValueKind!=JsonValueKind.String)
                        throw new NativeDataException(400,"Invalid native crew assignment.");
                    if(account.NativeProfile.Crew.Count==0)throw new NativeDataException(404,"No local crew member is employed with that identity.");
                }
                // Imported crew: roles change and the whole roster answers; otherwise the empty roster.
                return NativeSquadronServices.Assign(account,document.RootElement)??NativeDataReply.Json(new JsonObject{["npccrew"]=new JsonArray()});
            }
            case FactionInfo:
            {
                NativeProfileData.Verb(method,"GET");
                var list=NativeProfileData.Field(query,"factionIdList");
                var parts=list.Length==0?[]:list.Split(',');
                var ids=new List<ulong>();
                foreach(var part in parts)
                {
                    if(!ulong.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var id))throw new NativeDataException(400,"Invalid native faction list.");
                    ids.Add(id);
                }
                if(list.Length>MaximumFormBytes||ids.Count>MaximumFactionInfoItems)throw new NativeDataException(400,"Invalid native faction list.");
                // Captured: one item per requested id, commanderReputation copied from the commander reputation table.
                var data=new XElement("data");
                foreach(var id in ids)data.Add(NativeReputationServices.FactionInfo(account,id,factions??NoFactionDirectory.Instance,account.NativeSave?.Profile.CurrentSystem??0));
                return XmlReply(data);
            }
            default:throw new InvalidOperationException("Unhandled station path.");
        }
    }

    /// <summary>The captured 12-character base-36 reply tag (initiative opt-in, market refusals): a stable digest of commander and identity.</summary>
    internal static string OptInTag(string commander,ulong initiative)
    {
        const string Alphabet="0123456789abcdefghijklmnopqrstuvwxyz";
        var hash=System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,$"initiative-optin:{commander}:{initiative}")));
        return string.Concat(hash.Take(12).Select(value=>Alphabet[value%Alphabet.Length]));
    }

    /// <summary>
    /// The optional ship/repair body (live 334925: 2 bytes on the hull form, shape not captured): a module selection. Accepted shapes:
    /// empty, a JSON array of slot or module names (or objects naming one in slot/slotName/name/module), a JSON object (empty = no
    /// modules; array values are selections, other keys are slot names) or <c>prefix[slot]=value</c> form fields. Names match a fitted
    /// slot by slot name, else by module name (case-insensitive). Returns slot names; an unknown or empty slot is 404.
    /// </summary>
    internal static IReadOnlySet<string> RepairSelection(NativeShipSnapshot ship,byte[] body)
    {
        if(body.Length>MaximumFormBytes)throw new NativeDataException(413,"Native repair selection exceeds its bound.");
        var names=new List<string>();
        void Add(string? name)
        {
            if(string.IsNullOrWhiteSpace(name)||names.Count>=MaximumListEntries)throw new NativeDataException(400,"Invalid native repair selection.");
            names.Add(name.Trim());
        }
        void Items(JsonArray array)
        {
            foreach(var item in array)
                Add(item switch
                {
                    JsonValue value when value.TryGetValue<string>(out var text)=>text,
                    JsonObject entry=>new[]{"slot","slotName","name","module"}.Select(key=>entry[key] is JsonValue named&&named.TryGetValue<string>(out var text)?text:null)
                        .FirstOrDefault(text=>text is not null),
                    _=>null,
                });
        }
        var text=Encoding.UTF8.GetString(body).Trim().Trim('\0').Trim();
        if(text.Length==0)return new HashSet<string>(StringComparer.Ordinal);
        if(text[0] is '[' or '{')
        {
            JsonNode? node;
            try{node=JsonNode.Parse(text);}catch(JsonException){throw new NativeDataException(400,"Invalid native repair selection.");}
            if(node is JsonArray array)Items(array);
            else if(node is JsonObject obj)
                foreach(var (key,value) in obj)
                    if(value is JsonArray nested)Items(nested);else Add(key);
            else throw new NativeDataException(400,"Invalid native repair selection.");
        }
        else
            foreach(var pair in text.Split('&',StringSplitOptions.RemoveEmptyEntries))
            {
                var name=Uri.UnescapeDataString(pair.IndexOf('=') is var at and >=0?pair[..at]:pair);
                var open=name.IndexOf('[');
                Add(open>=0&&name.EndsWith(']')?name[(open+1)..^1]:name);
            }
        var slots=AllSlots(ship).ToArray();var selected=new HashSet<string>(StringComparer.Ordinal);
        foreach(var name in names)
        {
            var slot=slots.FirstOrDefault(value=>string.Equals(value.Name,name,StringComparison.OrdinalIgnoreCase))
                ??slots.FirstOrDefault(value=>value.Module is not null&&string.Equals(value.Module.Name,name,StringComparison.OrdinalIgnoreCase));
            if(slot?.Module is null)throw new NativeDataException(404,"Unknown native repair slot.");
            selected.Add(slot.Name);
        }
        return selected;
    }
    /// <summary>Log-safe description of a repair body: its kind and entry count, never its values.</summary>
    internal static string RepairBodyShape(byte[] body)
    {
        var text=Encoding.UTF8.GetString(body.AsSpan(0,Math.Min(body.Length,MaximumFormBytes))).Trim().Trim('\0').Trim();
        if(text.Length==0)return "empty";
        try
        {
            return JsonNode.Parse(text) switch{JsonArray array=>"json-array:"+array.Count,JsonObject obj=>"json-object:"+obj.Count,_=>"json-scalar"};
        }
        catch(JsonException){return "form:"+text.Split('&',StringSplitOptions.RemoveEmptyEntries).Length;}
    }

    /// <summary>Reads bounded <c>prefix[key]=value</c> form fields and returns their keys.</summary>
    internal static IReadOnlyList<string> Form(byte[] body,string prefix)=>FormEntries(body,prefix).Select(entry=>entry.Key).ToArray();
    /// <summary>Reads bounded <c>prefix[key]=value</c> form fields as (key, unescaped value) in body order.</summary>
    internal static IReadOnlyList<(string Key,string Value)> FormEntries(byte[] body,string prefix)
    {
        if(body.Length>MaximumFormBytes)throw new NativeDataException(413,"Native form exceeds its bound.");
        if(body.Length==0)return [];
        var entries=new List<(string Key,string Value)>();
        foreach(var pair in Encoding.UTF8.GetString(body).Split('&'))
        {
            var separator=pair.IndexOf('=');
            var name=Uri.UnescapeDataString(separator<0?pair:pair[..separator]);
            if(!name.StartsWith(prefix+"[",StringComparison.Ordinal)||!name.EndsWith(']')||name.Length<=prefix.Length+2||entries.Count>=MaximumListEntries)
                throw new NativeDataException(400,"Invalid native form field.");
            var key=name[(prefix.Length+1)..^1];
            if(entries.Any(entry=>string.Equals(entry.Key,key,StringComparison.Ordinal)))throw new NativeDataException(400,"Duplicate native form field.");
            entries.Add((key,separator<0?"":Uri.UnescapeDataString(pair[(separator+1)..])));
        }
        return entries;
    }
    /// <summary>A parsed shipyard/restock body: ammunition targets and launch-bay rebuild purchases, in body order.</summary>
    internal sealed record RestockRequest(IReadOnlyList<(string Slot,NativeModuleAmmo Target)> Ammo,IReadOnlyList<(string Slot,string SubSlot,uint Count)> Bays);
    /// <summary>
    /// Reads the restock form (client builder 0x141e1a130): <c>ammo[&lt;slot&gt;]=&lt;clip&gt;,&lt;hopper&gt;</c> and
    /// <c>launchbay[&lt;slot&gt;][&lt;subslot&gt;]=&lt;count&gt;</c>, raw or percent-encoded. Empty segments (the rearm-all builder writes a
    /// separator for an item that formats to nothing) are skipped. Any other field is 400 and its name (bounded) is logged.
    /// </summary>
    internal static RestockRequest RestockForm(byte[] body)
    {
        if(body.Length>MaximumFormBytes)throw new NativeDataException(413,"Native form exceeds its bound.");
        var ammo=new List<(string,NativeModuleAmmo)>();var bays=new List<(string,string,uint)>();var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in Encoding.UTF8.GetString(body).Split('&'))
        {
            if(pair.Length==0)continue;
            var separator=pair.IndexOf('=');
            var name=Uri.UnescapeDataString(separator<0?pair:pair[..separator]);
            var value=separator<0?null:Uri.UnescapeDataString(pair[(separator+1)..]);
            string[]? keys=value is null||seen.Count>=MaximumListEntries?null:BracketKeys(name,"ammo",1)??BracketKeys(name,"launchbay",2);
            if(keys is null)
            {
                OfflineDiagnostics.Current?.Write("warning","business.station","restock.field","Restock body carried a field outside the official form.",
                    new Dictionary<string,string?>{["field"]=LogSafe(name),["hasValue"]=value is null?"false":"true",["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)});
                throw new NativeDataException(400,"Invalid native form field.");
            }
            if(!seen.Add(name))throw new NativeDataException(400,"Duplicate native form field.");
            if(keys.Length==1)ammo.Add((keys[0],AmmoTarget(value!)));
            else bays.Add((keys[0],keys[1],uint.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var count)?count
                :throw new NativeDataException(400,"Invalid native launch-bay restock count.")));
        }
        return new(ammo,bays);
    }
    /// <summary><c>prefix[k1]...[kN]</c> with exactly <paramref name="count"/> non-empty bracketed keys (no nested brackets), else null.</summary>
    private static string[]? BracketKeys(string name,string prefix,int count)
    {
        if(!name.StartsWith(prefix+"[",StringComparison.Ordinal)||!name.EndsWith(']'))return null;
        var inner=name[(prefix.Length+1)..^1].Split("][");
        return inner.Length==count&&inner.All(key=>key.Length is >0 and <=NativeLaunchbay.MaximumName&&key.IndexOfAny(['[',']'])<0)?inner:null;
    }
    /// <summary>A rejected field name for the log: at most 64 printable ASCII characters, others as '?'.</summary>
    private static string LogSafe(string value)=>new(value.Take(64).Select(ch=>ch is >=' ' and <='~'?ch:'?').ToArray());
    private static string UnpricedReason(NativeModuleSnapshot module,NativeModuleCatalogue? catalogue)=>
        module.Ammo is null?"no-load":AmmoEngineered(module)?"engineered":catalogue is null?"no-catalogue"
        :AmmoEntry(catalogue,module.Id,module.Name) is not {Ammo:not null} entry?"no-entry"
        :entry.CostPerRound is null&&FallbackCostPerRound(entry.Symbol) is null?"no-price":"load-above-maximum";
    /// <summary>A restock target <c>clip,hopper</c> (two unsigned integers).</summary>
    private static NativeModuleAmmo AmmoTarget(string value)
    {
        var parts=value.Split(',');
        return parts.Length==2&&uint.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var clip)
            &&uint.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var hopper)?new(clip,hopper)
            :throw new NativeDataException(400,"Invalid native ammunition target.");
    }
}
