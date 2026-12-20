using System.Globalization;
using DangerouslyOffline.Client;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// Ship-material pickup and the on-foot backpack transfer (testing_tools/living-world/backend/MICRORESOURCES.md).
/// <para>
/// PUT commander/microresources/collect?cmdrId,resourceId,qty,finalQty (empty body) is sent once per journal MaterialCollected:
/// a Raw/Manufactured/Encoded ship material (data-point and wake scans, wreckage and USS pickups), NOT an on-foot item. Captured
/// reply (16/16 exchanges, all 200): <c>{"microresources":{"inventory":{id:{id,type,capacity,qty}},"discovered":{id:{id,time}}},"newDiscovery":false}</c>
/// where the collected row already holds qty = finalQty = previous + qty. The query carries no request id (fdev-request-id is a
/// header the stable host does not see), so <c>finalQty</c> is the replay key: a retry of a committed pickup finds the stack at
/// finalQty and changes nothing.
/// </para>
/// <para>
/// PUT commander/inventory/transferbackpack (cmdrId; JSON body <c>{"backpack":{category:[{id,quantity,previousQuantity}]},"locker":{...}}</c>)
/// moves on-foot consumables between the suit backpack and the ship locker. Captured reply (6/6, all 200) is the same ship-material
/// document without newDiscovery. LOCAL POLICY: the native save's ShipLocker is an empty object (on-foot inventory is not
/// modelled), so a valid transfer is validated and acknowledged without changing state.
/// </para>
/// <para>
/// PUT commander/inventory/updatebackpack (cmdrId; JSON body <c>{category:[{id,quantity,previousQuantity}]}</c>, the backpack categories
/// without a side) reports a backpack change in the field, e.g. a consumable used (quantity = previousQuantity - 1). EVIDENCE (official
/// settlement captures 2026-10-31, all 200, reply <c>{}</c>): consumables rows (a grenade used), components and items rows (container loot picked up,
/// quantity = previousQuantity + 1), and the picked-up mission item with a fourth member <c>missionId</c> (the mission's id; sent the same
/// millisecond as the mission's CheckPlayerMicroResources RPC85). POLICY: the backpack is not modelled, so a
/// well-formed body is acknowledged without state; no conservation rule applies (items are used up or picked up), and it is not gated on a
/// dead commander (a 4xx makes the client stop syncing the backpack, and nothing is changed anyway).
/// </para>
/// <para>
/// PUT commander/inventory/downloaddata (cmdrId, bodysiteId = the settlement or "Invalid", fTime; JSON body = the updatebackpack form: the backpack
/// categories at the root, rows {id, quantity, previousQuantity[, ownerId, powerplayOrigin]}) reports data downloaded from a settlement terminal.
/// EVIDENCE (official settlement capture 2026-10-31, 1 exchange, 200): five <c>datas</c> rows (quantity 1, previousQuantity 0; the power's data with
/// ownerId and powerplayOrigin); the client sent updatebackpack with the identical body 17 ms later; the journal logged BackpackChange Added Type Data;
/// reply <c>{"backpack":{"items":[],"components":[],"consumables":[],"datas":[{id, quantity, value}]}}</c>, the server's full backpack, value = the
/// catalogue value as a string, a power's data row ordered id, ownerId, quantity, powerplayOrigin, value. RE (client 334925): the data
/// transfer component (FUN_141905fa0) adds the items to its own backpack, then builds the request (FUN_143418ec0, request at +0x338). INFERENCE
/// (a search that found no reader, see MICRORESOURCES.md): the client does not read the reply. POLICY: the data lands in the backpack, which is not modelled (as for updatebackpack and transferbackpack): the body is validated with
/// the backpack row rules and acknowledged without state; the reply's backpack lists only the downloaded rows (quantity as sent), not a full backpack.
/// </para>
/// </summary>
internal static class NativeMicroresourceServices
{
    internal const string Collect="/2.0/elite/commander/microresources/collect",TransferBackpack="/2.0/elite/commander/inventory/transferbackpack",
        UpdateBackpack="/2.0/elite/commander/inventory/updatebackpack",DownloadData="/2.0/elite/commander/inventory/downloaddata",
        UploadData="/2.0/elite/commander/inventory/uploaddata";
    /// <summary>EVIDENCE: the backpack categories of the downloaddata reply, in captured order.</summary>
    private static readonly string[] BackpackCategories=["items","components","consumables","datas"];
    /// <summary>
    /// EVIDENCE: the member order of a downloaddata reply row (id, ownerId, quantity, powerplayOrigin, value for a power's data; id, quantity, value
    /// otherwise). POLICY: missionId (never in a captured reply) follows id.
    /// </summary>
    private static readonly string[] ReplyRowOrder=["id","missionId","ownerId","quantity","powerplayOrigin","value"];
    private const int MaximumQuantity=1000,MaximumBackpackBody=64*1024,MaximumBackpackRows=1024,MaximumOnFootQuantity=100_000;
    /// <summary>
    /// On-foot categories. EVIDENCE (official settlement captures 2026-10-31: transferbackpack, updatebackpack and downloaddata bodies): consumables,
    /// items, components and <c>datas</c> (the ship-locker list name). "data" (the journal's name) was the earlier assumption; it stays accepted.
    /// </summary>
    private static readonly HashSet<string> OnFootCategories=new(StringComparer.Ordinal){"consumables","items","components","datas","data"};
    /// <summary>
    /// EVIDENCE (same captures): optional row members beside id, quantity and previousQuantity: missionId (a mission item, non-zero), ownerId and
    /// powerplayOrigin (data downloaded at a settlement; integers). Accepted, not stored: the backpack is not modelled.
    /// </summary>
    private static readonly HashSet<string> OptionalRowMembers=new(StringComparer.Ordinal){"missionId","ownerId","powerplayOrigin"};

    internal const string Eject="/2.0/elite/commander/microresources/eject",Inventory="/2.0/elite/commander/microresources/inventory",
        Synthesis="/2.0/elite/synthesis/craft",SynthesisRecipes="/2.0/elite/synthesis/recipes";
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        IReadOnlyList<NativeMaterialStack>? catalogue=null,Func<string,NativeDataReply?>? reference=null)
    {
        if(path is not(Collect or TransferBackpack or UpdateBackpack or DownloadData or UploadData or Eject or Inventory or Synthesis))return null;
        NativeProfileData.OwnCommander(account,query);
        catalogue??=BundledData.NativeMaterials;
        if(path==Inventory){NativeProfileData.Verb(method,"GET");return Reply(Rows(NativeStationModel.Current(account).Materials,catalogue),newDiscovery:null);}
        NativeProfileData.Verb(method,"PUT");
        if(path==Eject)return EjectMaterial(account,query,catalogue);
        if(path==Synthesis)return Synthesise(account,query,catalogue,reference);
        if(path==UpdateBackpack){Update(account,body);return NativeDataReply.Json(new JsonObject());}
        if(path==DownloadData)return Download(account,query,body);
        if(path==UploadData)return Download(account,query,body,upload:true);
        return path==Collect?CollectMaterial(account,query,body,catalogue):Transfer(account,body,catalogue);
    }

    private static NativeDataReply CollectMaterial(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        NativeProfileData.NoBody(body);
        var id=checked((uint)NativeStationModel.Long(query,"resourceId",1,uint.MaxValue-1));
        var quantity=(int)NativeStationModel.Long(query,"qty",1,MaximumQuantity);
        var final=(int)NativeStationModel.Long(query,"finalQty",0,MaximumQuantity);
        NativeCombatServices.RequireAlive(account);
        var save=NativeStationModel.Current(account);
        var rows=Rows(save.Materials,catalogue);
        var index=rows.FindIndex(row=>row.Id==id);
        if(index<0)
        {
            // LOCAL POLICY: a material absent from both the save and the bundled catalogue has no known type or capacity. It is not
            // invented: the pickup is acknowledged with the unchanged inventory (the client keeps flying) and recorded as a diagnostic.
            OfflineDiagnostics.Current?.Write("warning","microresources","collect.unknown","Collected material is not in the local catalogue; nothing was recorded.",
                new Dictionary<string,string?>{["resourceId"]=id.ToString(CultureInfo.InvariantCulture)});
            return Reply(rows,newDiscovery:false);
        }
        var row=rows[index];
        // Captured: qty = finalQty - previous. The stack is capped at its capacity; a finalQty above it names the capped value.
        var next=Math.Min(row.Capacity,row.Quantity+quantity);
        var target=Math.Min(row.Capacity,final);
        // Retry of a pickup that already committed (the reply was lost): the stack already holds finalQty and nothing changes.
        var replay=next!=target&&row.Quantity==target;
        if(!replay&&next!=target)
        {
            // POLICY: the client's total differs from the server's (a material change the server does not model, or a local edit while
            // the game runs). A refusal ends the session, so the pickup is still applied as the server-side delta (never the client's
            // absolute) and the reply carries the server total.
            OfflineDiagnostics.Current?.Write("warning","microresources","collect.diverged","Collected material total differs from the server inventory; the server total is kept.",
                new Dictionary<string,string?>{["resourceId"]=id.ToString(CultureInfo.InvariantCulture)});
        }
        if(!replay&&next!=row.Quantity)
        {
            rows[index]=row with{Quantity=next};
            NativeStationModel.Commit(account,save with{Materials=rows});
        }
        return Reply(Rows(NativeStationModel.Current(account).Materials,catalogue),newDiscovery:false);
    }

    /// <summary>
    /// PUT commander/microresources/eject (the right-panel discard, journal MaterialDiscarded). STATIC only (route 0x52909f8 beside collect,
    /// disconnect reason MicroResourceEject); never captured. INFERRED query: resourceId, qty[, finalQty] (the collect builder's field
    /// literals), finalQty = the stack after the discard. The stack goes down by qty, never below 0; a retry of a committed discard finds the
    /// stack already at finalQty and changes nothing. Every request answers 200 with the server inventory (spec D13): a non-2xx on a
    /// microresource route ends the session (EVIDENCE for collect). An unknown or malformed field is logged and changes nothing.
    /// </summary>
    private static NativeDataReply EjectMaterial(AccountState account,IReadOnlyDictionary<string,string> query,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        var save=NativeStationModel.Current(account);
        var rows=Rows(save.Materials,catalogue);
        long Field(string name,long minimum,long maximum)=>query.TryGetValue(name,out var text)&&long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)
            &&value>=minimum&&value<=maximum?value:-1;
        var id=Field("resourceId",1,uint.MaxValue-1);var quantity=Field("qty",1,MaximumQuantity);var final=Field("finalQty",0,MaximumQuantity);
        var index=id<0?-1:rows.FindIndex(row=>row.Id==id);
        if(index<0||quantity<0)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","eject.ignored","A material discard names no known material or quantity; nothing changed.",
                new Dictionary<string,string?>{["fields"]=string.Join(",",query.Keys.Where(key=>key!="cmdrId").Order(StringComparer.Ordinal))});
            return Reply(rows,newDiscovery:null);
        }
        var row=rows[index];
        var after=Math.Max(0,row.Quantity-(int)quantity);
        // Retry of a committed discard: the stack already holds finalQty and one more discard would not reach it.
        var replay=final>=0&&row.Quantity==final&&after!=final;
        if(!replay&&after!=row.Quantity)
        {
            rows[index]=row with{Quantity=after};
            NativeStationModel.Commit(account,save with{Materials=rows});
        }
        return Reply(Rows(NativeStationModel.Current(account).Materials,catalogue),newDiscovery:null);
    }

    /// <summary>
    /// PUT synthesis/craft (ammunition, FSD injection, AFMU and limpet refills). STATIC only (route 0x5290a58, disconnect reason MicroResourceCraft,
    /// field literals recipeId, craftCount, recipeQty); never captured. INFERRED: recipeId names a staged synthesis/recipes item (its id) and
    /// craftCount or recipeQty (default 1) the number of syntheses. All ingredients held: each ingredient qty x count leaves the ship materials
    /// (one commit). The effect (ammunition, a boost) is the client side. Every request answers 200 with the server inventory (spec D13): an
    /// unknown recipe, a missing ingredient or a malformed field changes nothing and is logged.
    /// </summary>
    private static NativeDataReply Synthesise(AccountState account,IReadOnlyDictionary<string,string> query,IReadOnlyList<NativeMaterialStack> catalogue,
        Func<string,NativeDataReply?>? reference)
    {
        var save=NativeStationModel.Current(account);
        var rows=Rows(save.Materials,catalogue);
        NativeDataReply Ignored(string reason)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","synthesis.ignored","A synthesis was not applied; nothing changed.",
                new Dictionary<string,string?>{["reason"]=reason,["fields"]=string.Join(",",query.Keys.Where(key=>key!="cmdrId").Order(StringComparer.Ordinal))});
            return Reply(Rows(save.Materials,catalogue),newDiscovery:null);
        }
        long Field(string name)=>query.TryGetValue(name,out var text)&&long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:-1;
        var recipe=Field("recipeId");
        var count=Field("craftCount") is var crafts and >0?crafts:Field("recipeQty") is var units and >0?units:1;
        if(recipe<0||count>MaximumQuantity)return Ignored("fields");
        if(SynthesisIngredients(reference?.Invoke(SynthesisRecipes),recipe) is not {} ingredients)return Ignored("recipe");
        foreach(var (id,quantity) in ingredients)
        {
            var index=rows.FindIndex(row=>row.Id==id);
            if(index<0||rows[index].Quantity<quantity*count)return Ignored("ingredients");
            rows[index]=rows[index] with{Quantity=rows[index].Quantity-(int)(quantity*count)};
        }
        NativeStationModel.Commit(account,save with{Materials=rows});
        return Reply(Rows(NativeStationModel.Current(account).Materials,catalogue),newDiscovery:null);
    }
    /// <summary>The ingredients (material id, qty) of one recipe of the staged synthesis/recipes XML (item/id, ingredients/item{id,qty}), or null.</summary>
    internal static IReadOnlyList<(uint Id,int Quantity)>? SynthesisIngredients(NativeDataReply? document,long recipe)
    {
        if(document is not {Status:200} reply)return null;
        try
        {
            var root=System.Xml.Linq.XDocument.Parse(reply.Payload).Root;
            var item=root?.Element("recipes")?.Elements("item").FirstOrDefault(element=>element.Element("id")?.Value==recipe.ToString(CultureInfo.InvariantCulture));
            if(item?.Element("ingredients") is not {} list)return null;
            var result=new List<(uint,int)>();
            foreach(var ingredient in list.Elements("item"))
            {
                if(!uint.TryParse(ingredient.Element("id")?.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var id)
                    ||!int.TryParse(ingredient.Element("qty")?.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var quantity)||quantity is <=0 or >MaximumQuantity)return null;
                result.Add((id,quantity));
            }
            return result.Count>0?result:null;
        }
        catch(System.Xml.XmlException){return null;}
    }

    private static NativeDataReply Transfer(AccountState account,byte[] body,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        var totals=new Dictionary<(string Category,uint Id,ulong Mission),(long Now,long Before)>();
        var locker=new List<NativeOnFootLocker.Reported>();var backpack=new List<NativeOnFootLocker.Reported>();
        Parse(body,root=>
        {
            var sides=root.EnumerateObject().Select(side=>side.Name).ToArray();
            if(sides.Length!=2||!sides.Contains("backpack")||!sides.Contains("locker"))
                throw new NativeDataException(400,"A native backpack transfer names exactly a backpack and a locker.");
            var count=0;
            foreach(var side in root.EnumerateObject())Categories(side.Value,ref count,(category,id,now,before,item)=>
            {
                var row=Reported(category,id,now,before,item);
                // Conservation per (category, id, missionId): a mission item is never traded for a plain stack of its id.
                totals.TryGetValue((row.List,id,row.Mission),out var sum);
                totals[(row.List,id,row.Mission)]=(sum.Now+now,sum.Before+before);
                (side.Name=="locker"?locker:backpack).Add(row);
            });
        });
        // Captured: every transfer conserves each item across backpack + locker. Anything else would create or destroy items, with one exception: the item
        // of a mission the commander holds (TEST 2026-11-21: the contact delivery's item entered the backpack with an empty locker side, 110 bytes; the 409
        // left the item in neither place and the contact could not take it). The mission, not the locker, hands it over or takes it, so its row is accepted
        // within the bound (MissionRow) and logged; a row of a mission that no longer needs its item (handed over, ended, gone) is accepted and not stored
        // (NativeOnFootLocker.Needed: the client drops it, nothing is created); a plain stack or an oversized row is still refused, and the body with it.
        var unconserved=totals.Where(pair=>pair.Value.Now!=pair.Value.Before).ToArray();
        if(unconserved.Any(pair=>!MissionRow(account,pair.Key.Mission,locker.Concat(backpack).Where(row=>(row.List,row.Id,row.Mission)==pair.Key))))
            throw new NativeDataException(409,"A native backpack transfer must conserve every item.");
        foreach(var (item,value) in unconserved)
            OfflineDiagnostics.Current?.Write("info","microresources","transfer.mission-item","A backpack transfer moved a mission item without its other side; the client's count is kept.",
                new Dictionary<string,string?>{["list"]=item.Category,["item"]=item.Id.ToString(CultureInfo.InvariantCulture),["missionId"]=item.Mission.ToString(CultureInfo.InvariantCulture),
                    ["family"]=NativeOnFootLocker.ActiveFamily(account,item.Mission),["before"]=value.Before.ToString(CultureInfo.InvariantCulture),
                    ["after"]=value.Now.ToString(CultureInfo.InvariantCulture),["direction"]=value.Now>value.Before?"in":"out",
                    ["decision"]=NativeOnFootLocker.Needed(account,item.Mission)?"accepted":"not stored (no mission needs it)"});
        // The locker side reaches the ship locker (deltas) and the backpack side the backpack report (NativeOnFootLocker). No dead gate: a conserved
        // transfer creates nothing, and a refusal would stop the client syncing.
        // A retried body (its reply was lost) is keyed by its hash, as the mission host keys its replays: it changes nothing.
        var key=NativeOnFootLocker.ReplayKey(body);
        if(!NativeOnFootLocker.Replayed(account,key))
            Apply(()=>{NativeOnFootLocker.ApplyTransfer(account,locker,backpack);NativeOnFootLocker.Remember(account,key);},"transferbackpack");
        return Reply(Rows(NativeStationModel.Current(account).Materials,catalogue),newDiscovery:null);
    }

    /// <summary>POLICY: the most units of one mission item a non-conserved transfer row may name (every served mission item is 1 unit; collect and salvage
    /// jobs carry a few).</summary>
    internal const int MaximumMissionItemUnits=20;
    /// <summary>Whether a non-conserved (list, id, missionId) may stand: a mission item with every row within the bound. A row of a mission that needs it is stored; any other is accepted and not stored (NativeOnFootLocker.KeepNeeded).</summary>
    private static bool MissionRow(AccountState account,ulong mission,IEnumerable<NativeOnFootLocker.Reported> rows)=>
        mission!=0&&rows.All(row=>row.Quantity<=MaximumMissionItemUnits&&row.Previous<=MaximumMissionItemUnits);
    /// <summary>updatebackpack: the backpack categories at the root, each row well formed and bounded; each row's quantity becomes the backpack report.</summary>
    private static void Update(AccountState account,byte[] body)
    {
        var rows=new List<NativeOnFootLocker.Reported>();
        Parse(body,root=>{var count=0;Categories(root,ref count,(category,id,now,before,item)=>rows.Add(Reported(category,id,now,before,item)));});
        Apply(()=>NativeOnFootLocker.ApplyBackpack(account,rows),"updatebackpack");
    }
    /// <summary>One validated row as a locker/backpack report ("data" is listed as datas).</summary>
    private static NativeOnFootLocker.Reported Reported(string category,uint id,int now,int before,JsonElement item)
    {
        var extra=new Dictionary<string,ulong>(StringComparer.Ordinal);ulong mission=0;
        foreach(var member in item.EnumerateObject())
        {
            if(!OptionalRowMembers.Contains(member.Name))continue;
            if(member.Name=="missionId")mission=member.Value.GetUInt64();else extra[member.Name]=member.Value.GetUInt64();
        }
        return new(category=="data"?"datas":category,id,now,before,mission,extra);
    }
    /// <summary>A report the import validator refuses (a bound) changes nothing and is logged; the route still answers as captured.</summary>
    private static void Apply(Action apply,string route)
    {
        try{apply();}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","microresources","locker.refused","An on-foot locker or backpack report was not stored.",
                new Dictionary<string,string?>{["route"]=route,["reason"]=error.Message});
        }
    }

    /// <summary>
    /// downloaddata: bodysiteId is an unsigned id or "Invalid" (RE: the builder FUN_143418ec0 writes "Invalid" for an unset site); the body has the
    /// updatebackpack form. Nothing is stored; the reply's backpack holds the downloaded rows in the captured row form (see the class summary).
    /// <para>uploaddata (<paramref name="upload"/>; the hack upload, docs/missions REMAINING-2026-11-21 section 2). RE (client 334925): the string at 0x51E8160 is
    /// built by the same function as downloaddata (FUN_143418ec0: query bodysiteId, body = the backpack change). INFERRED: a row with the uploaded item at its
    /// new quantity (the virus row with its missionId, quantity 0). POLICY (never recorded, answered 404 before): served like downloaddata (the rows sent, as
    /// the backpack member); each row joins the backpack report, so the uploaded row leaves the stored backpack and the virus does not come back at embark;
    /// a mission row whose quantity fell is noted for the scenario channel's upload safety net (<see cref="NativeScenarioFeeds.NoteUpload"/>).</para>
    /// </summary>
    private static NativeDataReply Download(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,bool upload=false)
    {
        var reported=new List<NativeOnFootLocker.Reported>();
        if(query.GetValueOrDefault("bodysiteId") is not {} site||site!="Invalid"&&!ulong.TryParse(site,NumberStyles.None,CultureInfo.InvariantCulture,out _))
            throw new NativeDataException(400,"Invalid native bodysiteId.");
        var lists=BackpackCategories.ToDictionary(name=>name,_=>new JsonArray(),StringComparer.Ordinal);
        Parse(body,root=>
        {
            var count=0;
            Categories(root,ref count,(category,id,now,before,item)=>
            {
                // EVIDENCE: the reply row is {id, quantity, value} plus the request's extra members in ReplyRowOrder; value is the catalogue value
                // as a string. POLICY: an id in neither catalogue gets "0" (no value is invented); "data" (never captured) is listed as datas.
                var members=new Dictionary<string,JsonNode?>(StringComparer.Ordinal)
                {
                    ["id"]=id,["quantity"]=now,
                    ["value"]=(NativeOnFootVendorServices.CatalogueValue(id)??0).ToString(CultureInfo.InvariantCulture)
                };
                foreach(var member in item.EnumerateObject())
                    if(OptionalRowMembers.Contains(member.Name))members[member.Name]=member.Value.GetUInt64();
                var row=new JsonObject();
                foreach(var name in ReplyRowOrder)if(members.Remove(name,out var value))row[name]=value;
                lists[category=="data"?"datas":category].Add(row);
                reported.Add(Reported(category,id,now,upload?before:0,item));
            });
        });
        // The downloaded rows join the backpack report (the client sends the identical updatebackpack right after: setting quantities is idempotent).
        Apply(()=>NativeOnFootLocker.ApplyBackpack(account,reported),upload?"uploaddata":"downloaddata");
        if(upload)
            foreach(var row in reported.Where(row=>row.Mission!=0&&row.Quantity<row.Previous))
            {
                NativeScenarioFeeds.Shared.NoteUpload(account.NativeUserId,row.Mission);
                OfflineDiagnostics.Current?.Write("info","microresources","upload.mission","A mission data item was uploaded at a data port.",
                    new Dictionary<string,string?>{["missionId"]=row.Mission.ToString(CultureInfo.InvariantCulture),["item"]=row.Id.ToString(CultureInfo.InvariantCulture)});
            }
        var backpack=new JsonObject();
        foreach(var name in BackpackCategories)backpack[name]=lists[name];
        return NativeDataReply.Json(new JsonObject{["backpack"]=backpack});
    }

    internal static void Parse(byte[] body,Action<JsonElement> read)
    {
        if(body.Length is 0 or >MaximumBackpackBody)throw new NativeDataException(400,"Invalid native backpack body.");
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions{MaxDepth=8});
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native backpack body.");
            try{read(document.RootElement);}
            catch(Exception error) when(error is NativeDataException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // LIVE (v48, 2026-11-02): an embark transfer from a settlement was refused 400 and the old catch hid which rule failed. The body's
                // structure (sides, categories, row member names and counts; no values) is logged so the next refusal names its shape.
                OfflineDiagnostics.Current?.Write("warning","microresources","backpack.refused","On-foot backpack body refused.",
                    new Dictionary<string,string?>{["reason"]=error.Message,["shape"]=Shape(document.RootElement)});
                throw;
            }
        }
        // A rule's own refusal keeps its status and text (NativeDataException is an InvalidOperationException: it is never rewrapped).
        catch(Exception error) when(error is not NativeDataException&&error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {throw new NativeDataException(400,"Invalid native backpack body.");}
    }
    /// <summary>The member names of a backpack body down to its rows, with row counts: <c>backpack{consumables[2:id,previousQuantity,quantity]}</c>. No values.</summary>
    private static string Shape(JsonElement element,int depth=0)
    {
        switch(element.ValueKind)
        {
            case JsonValueKind.Object when depth<2:
                return "{"+string.Join(",",element.EnumerateObject().Take(16).Select(member=>member.Name+Shape(member.Value,depth+1)))+"}";
            case JsonValueKind.Array:
                var members=element.EnumerateArray().Where(row=>row.ValueKind==JsonValueKind.Object).SelectMany(row=>row.EnumerateObject().Select(member=>member.Name))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(16);
                return "["+element.GetArrayLength().ToString(CultureInfo.InvariantCulture)+":"+string.Join(",",members)+"]";
            default:
                return ":"+element.ValueKind.ToString();
        }
    }

    /// <summary>
    /// One object of on-foot categories, each an array of {id, quantity, previousQuantity[, missionId, ownerId, powerplayOrigin]} (bounded in total).
    /// A row is distinct per (id, missionId): a mission item and a plain stack of the same id are two rows (the ship locker holds them so, e.g. after
    /// fill-locker tops up an id that also has a mission row); the same pair twice is refused.
    /// </summary>
    internal static void Categories(JsonElement side,ref int count,Action<string,uint,int,int,JsonElement> row)
    {
        if(side.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native backpack side.");
        foreach(var category in side.EnumerateObject())
        {
            if(!OnFootCategories.Contains(category.Name)||category.Value.ValueKind!=JsonValueKind.Array)
                throw new NativeDataException(400,"Invalid native on-foot category.");
            var seen=new HashSet<(uint Id,ulong Mission)>();
            foreach(var item in category.Value.EnumerateArray())
            {
                if(++count>MaximumBackpackRows)throw new NativeDataException(400,"Native backpack body exceeds its bound.");
                if(item.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native on-foot row.");
                // EVIDENCE: id, quantity and previousQuantity, plus the optional captured members (OptionalRowMembers; not stored).
                var extra=0;ulong mission=0;
                foreach(var member in item.EnumerateObject())
                {
                    if(member.Name is "id" or "quantity" or "previousQuantity")continue;
                    if(!OptionalRowMembers.Contains(member.Name)||member.Value.ValueKind!=JsonValueKind.Number||!member.Value.TryGetUInt64(out var value)
                        ||member.Name=="missionId"&&value==0)
                        throw new NativeDataException(400,"Invalid native on-foot row.");
                    if(member.Name=="missionId")mission=value;
                    extra++;
                }
                if(item.EnumerateObject().Count()!=3+extra)throw new NativeDataException(400,"Invalid native on-foot row.");
                var id=item.GetProperty("id").GetUInt32();
                var now=item.GetProperty("quantity").GetInt32();var before=item.GetProperty("previousQuantity").GetInt32();
                if(id==0||!seen.Add((id,mission))||now is <0 or >MaximumOnFootQuantity||before is <0 or >MaximumOnFootQuantity)
                    throw new NativeDataException(400,"Invalid native on-foot row.");
                row(category.Name,id,now,before,item);
            }
        }
    }

    /// <summary>The save's stacks followed by every catalogue material it does not hold yet (quantity 0), as the official full inventory lists.</summary>
    internal static List<NativeMaterialStack> Rows(IReadOnlyList<NativeMaterialStack> held,IReadOnlyList<NativeMaterialStack> catalogue)
    {
        var rows=held.ToList();
        rows.AddRange(catalogue.Where(definition=>held.All(row=>row.Id!=definition.Id)).Select(definition=>definition with{Quantity=0}));
        return rows;
    }
    private static NativeDataReply Reply(IReadOnlyList<NativeMaterialStack> rows,bool? newDiscovery)
    {
        var reply=new JsonObject{["microresources"]=NativeMaterials.Document(rows)};
        if(newDiscovery is {} value)reply["newDiscovery"]=value;
        return NativeDataReply.Json(reply);
    }
}
