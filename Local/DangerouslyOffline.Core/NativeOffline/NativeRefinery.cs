using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// PUT cargo/refinery/process (cmdrId, requestingCmdrID, requestingVesselID, wingID; CSV body), sent for every refined chunk
/// (design notes; official capture full-20261119-231024).
/// <para>
/// EVIDENCE (113 exchanges, all 200): the body is one or two lines <c>bin,"commodity",added,levelAfter,completed,tally</c> separated by "\n"
/// (no trailing newline). bin 0-9; levels 0-100 (100 = 1 t); levelAfter = the bin's previous level + added; reaching 100 sets completed=1, and
/// the overflow goes into another bin as a second line with completed=0 (in the samples always the lowest free bin other than the completing
/// one; not enforced). tally counted the completed bins of that commodity (it equalled the hold's count of it in every sample and restarted
/// after the cargo was taken); it is read and not checked. requestingCmdrID equalled cmdrId and requestingVesselID the current ship in every
/// sample; wingID was 0. The reply (after the XML declaration): <c>&lt;data&gt;&lt;credits/&gt;&lt;debt/&gt;&lt;refinery&gt;</c> 10 ×
/// <c>&lt;item&gt;&lt;type/&gt;&lt;level/&gt;&lt;/item&gt;</c> (a completed bin is type "" and level 0) <c>&lt;/refinery&gt;&lt;convertedBuckets&gt;</c>
/// the completed bin indices as <c>&lt;item&gt;n&lt;/item&gt;</c> (empty when none) <c>&lt;/convertedBuckets&gt;&lt;inventory&gt;</c> the whole hold
/// <c>&lt;/inventory&gt;&lt;lastModified&gt;&lt;sec/&gt;&lt;ms/&gt;&lt;/lastModified&gt;&lt;/data&gt;</c>. A completed tonne joins the hold as
/// commodity, origin 1, originSystem = the current system, owner = the commander, value 0, merged into one stack (qty 1, 2, …).
/// </para>
/// <para>
/// Rules. 400 for a malformed body (strict CSV: the six fields, a quoted commodity of letters, digits and '_', bin &lt; 10, added ≤ levelAfter ≤ 100,
/// completed = 1 exactly when levelAfter = 100, at most one line per bin, at most 10 lines, ASCII without control characters but the line feed).
/// 409 when dead, for another commander's refinery or a nonzero wingID (wing refineries are not evidenced: wingID was 0 in every sample) or
/// another own ship; 404 for an unknown ship.
/// POLICY (guards against a fabricated body; the client's levels are otherwise trusted): a line whose commodity is not refinable
/// (<see cref="Refinable"/>) is answered softly, never with an error: any non-2xx reply logs the commander out (TEST 2026-11-23, a 400 for
/// hydrogenperoxide in an ice ring: telemetry reason=refinery-process, "Black Adder"). Its bin takes the client's level like any line, so the
/// reply's bins stay equal to the client's (FUN_1430fc540 compares every bin: "refinery-validate"); a completed bin is emptied but credits no
/// tonne and is not listed in convertedBuckets; a <c>refinery.unknown</c> diagnostic is written. 400 when the current ship has no refinery
/// fitted, or a bin is not below the fitted refinery's bin count (<see cref="BinCount"/>).
/// </para>
/// <para>
/// POLICY (divergence): the server keeps 10 bins per ship (keyed by ship id, emptied when the fitted refinery changes, dropped when the ship is
/// rebought after its loss or its refinery is taken out). Every ship document serves them as the official <c>refinery</c> member
/// (<see cref="Member"/>: the savegame and commander/ship at login, shipyard/ships/list, restock, transfer, bundle redeem and modules/trade), so a
/// relogged client restores the server's bins. The client can still differ (a reply it did not apply, bins it changed without a request), so
/// a line whose arithmetic does not match the stored bin is not refused (a refusal would fail every later chunk): the client's levelAfter is
/// taken, a <c>refinery.diverged</c> diagnostic is written, and the reply carries the resulting bins.
/// POLICY (replay): no request id is sent and levelAfter is cumulative, so a body identical to the last applied one on that ship within
/// <see cref="ReplayMilliseconds"/> is a retry: the cached reply is answered verbatim and nothing changes (no second tonne). The cache is held in
/// memory only (never written to the state file, so its size cannot make the state unloadable); after a restart a retry is applied again.
/// POLICY (full hold, not captured): a completed line that does not fit the hold (every row counts, limpets and mission cargo included) leaves
/// the bin at 100 with its commodity, is not listed in convertedBuckets, adds nothing and writes a <c>refinery.holdfull</c> diagnostic.
/// Bins: the server stores <see cref="Bins"/> per ship (the most a refinery has), and the reply and the ship member list only the fitted
/// refinery's <see cref="BinCount"/> (the client refuses a reply whose bin count differs from its own: "refinery-validate", logout).
/// </para>
/// </summary>
internal static class NativeRefinery
{
    internal const string Process="/2.0/elite/cargo/refinery/process";
    internal const int Bins=10,Full=100,MaximumBody=1024,MaximumType=64;
    /// <summary>The captured origin of a refined tonne.</summary>
    internal const ulong RefinedOrigin=1;
    internal const long ReplayMilliseconds=180_000;
    private static readonly Regex Line=new("^([0-9]{1,2}),\"([A-Za-z0-9_]{1,64})\",([0-9]{1,3}),([0-9]{1,3}),([01]),([0-9]{1,9})$",RegexOptions.CultureInvariant);
    internal sealed record Chunk(int Bin,string Commodity,int Added,int LevelAfter,bool Completed,uint Tally);
    /// <summary>
    /// The commodities a refinery may credit (lower-case symbols): every Metals and Minerals commodity of the bundled client commodity table,
    /// plus every mineable good (<see cref="NativeMiningFamily.Mineable"/>: laser, sub-surface and core yields and the ice-ring chemicals
    /// Water, LiquidOxygen, HydrogenPeroxide and Tritium). POLICY: no client table of ring yields was found (the client library holds the
    /// commodity table and localisation, no per-ring yield list), so the mineable list is game knowledge; a commodity outside it is answered
    /// softly (no tonne), never refused.
    /// </summary>
    internal static readonly IReadOnlySet<string> Refinable=Economy.EconomyReference.BundledNative.Values
        .Where(value=>value.Category is "Metals" or "Minerals").Select(value=>value.Name)
        .Concat(NativeMiningFamily.Mineable).Select(name=>name.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
    /// <summary>
    /// The bin count of a ship refinery by size (1-4) and class (1-5 = E-A). CLIENT DATA: the <c>fittable</c> resources of client blob
    /// f01b6304c69d32532e5d21ee8dfcca8bd9ba4adb carry the count as a 32-bit integer in a node the fittable root points to (root offset +520 in
    /// 337337, +504 in 334925); all 20 ship refineries give this table in both builds (testing_tools/refinery-bins). It agrees with the captured
    /// point (Int_Refinery_Size4_Class5: bucketCapacity 10 and 10 bins in every reply) and with the community table (EDCD coriolis-data "bins").
    /// The client checks the reply's bin count against its own (FUN_1430fc540 "refinery-validate", static RE 334925), so a reply with more bins
    /// than the fitted refinery has logs the commander out ("Scarlet Krait", TEST 2026-11-23, an Int_Refinery_Size3_Class5 = 8 bins answered with 10).
    /// </summary>
    private static readonly int[,] ShipBins={{1,1,2,3,4},{2,3,4,5,6},{3,4,6,7,8},{4,5,7,9,10}};
    private static readonly Regex ShipRefinery=new("^int_refinery_size([1-4])_class([1-5])$",RegexOptions.CultureInvariant);
    /// <summary>The Rhino SRV refinery and its bin count. CLIENT DATA: the same fittable field as <see cref="ShipBins"/> holds 3 for
    /// int_refinerysrv_size1_class3 in builds 334925 and 337337 (never captured in use).</summary>
    internal const string SrvRefinery="int_refinerysrv_size1_class3";
    internal const int SrvBins=3;
    /// <summary>
    /// The bin count of a fitted refinery (lower-case module name; 0 without one): <see cref="ShipBins"/> for a ship refinery, <see cref="SrvBins"/>
    /// for the Rhino's. POLICY: a refinery name the client data does not list (the client has no other) counts as <see cref="Bins"/>.
    /// </summary>
    internal static int BinCount(string module)
    {
        if(module.Length==0)return 0;
        if(module==SrvRefinery)return SrvBins;
        var match=ShipRefinery.Match(module);
        return match.Success?ShipBins[match.Groups[1].Value[0]-'1',match.Groups[2].Value[0]-'1']:Bins;
    }

    /// <summary>The refining vessel of a request: the current ship or a launched refinery SRV of it, with its bins' key, module and capacity.</summary>
    private sealed record Vessel(NativeCommanderSave Save,NativeShipSnapshot Ship,(NativeLaunchbayEntry Entry,NativeLaunchbay.Loadout Loadout)? Srv,
        uint Holder,string Module,long Capacity,uint RequestedId,long Wing);

    /// <summary>
    /// The identity checks every refinery route shares (process, vent, convert: the client sends requestingCmdrID, requestingVesselID and wingID
    /// to all three, static RE FUN_143441940/FUN_1434415d0). 409 when dead, for another commander's refinery or a nonzero wingID, or another own
    /// ship; 404 for an unknown ship. A client in step with the server never sends these.
    /// </summary>
    private static Vessel Resolve(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        if(!ulong.TryParse(NativeProfileData.Field(query,"requestingCmdrID"),NumberStyles.None,CultureInfo.InvariantCulture,out var requester))
            throw new NativeDataException(400,"Invalid native field: requestingCmdrID");
        var vesselId=ShipId(query,"requestingVesselID");
        var wing=Long(query,"wingID",0);
        NativeCombatServices.RequireAlive(account);
        if(requester!=account.NativeUserId||wing!=0)throw new NativeDataException(409,"Only the commander's own refinery is modelled.");
        var save=Current(account);var ship=CurrentShip(save);
        // The refining vessel: the current ship, or (slice R3, docs/srv/RHINO.md) a launched SRV of it that has a refinery (the Rhino).
        (NativeLaunchbayEntry Entry,NativeLaunchbay.Loadout Loadout)? srv=null;
        if(vesselId!=ship.Id)
        {
            srv=NativeSrvCargo.Deployed(save,vesselId);
            if(srv is null)
            {
                if(NativeSrvCargo.InBay(save,vesselId))throw new NativeDataException(409,"That vehicle is not launched.");
                if(save.Snapshot.Vessels.Any(value=>value.Id==vesselId))throw new NativeDataException(409,"Only the current ship can refine.");
                throw new NativeDataException(404,"Private vessel not found.");
            }
        }
        else if(FittedRefinery(ship).Length==0&&NativeSrvCargo.Piloted(save) is {} piloted&&NativeLaunchbay.Find(piloted.Template,piloted.Variant) is {} driven
            &&NativeSrvCargo.Refinery(driven).Length>0)
        {
            // POLICY (lenient, never observed): the SRV refinery may name the parent ship; while its pilot drives a refinery SRV and the ship has none,
            // the line is the SRV's.
            srv=(piloted,driven);
            NativeSrvCargo.Log("warning","srv.refinery.shipid","A refinery line named the ship while its pilot drives an SRV with a refinery; it was credited to the SRV.",
                new(){["vehicleId"]=NativeSrvCargo.Number(piloted.VehicleId)});
        }
        var holder=srv?.Entry.VehicleId??ship.Id;
        var module=srv is {} vehicle?NativeSrvCargo.Refinery(vehicle.Loadout):FittedRefinery(ship);
        var capacity=srv is {} held?NativeSrvCargo.Capacity(held.Loadout):CargoCapacity(ship);
        return new(save,ship,srv,holder,module,capacity,vesselId,wing);
    }

    /// <summary>One refined tonne merged into the hold (the captured row: origin 1, originSystem = the current system, owner, value 0).</summary>
    private static List<NativeCargoSnapshot> AddTonne(NativeCommanderSave save,List<NativeCargoSnapshot> cargo,string commodity)=>
        [..MergeCargo([..cargo,new NativeCargoSnapshot{Commodity=commodity,Owner=save.Snapshot.CommanderNativeId,Quantity=1,TotalValue=0,
            Origin=RefinedOrigin,OriginSystem=save.Profile.CurrentSystem,Marked=0}])];

    /// <summary>Stores the hold (the ship's save, or the SRV hold) and returns the save and the hold to serve.</summary>
    private static (NativeCommanderSave Save,List<NativeCargoSnapshot> Cargo) StoreHold(AccountState account,Vessel vessel,NativeMiningLedger mining,List<NativeCargoSnapshot> cargo)
    {
        if(vessel.Srv is not null){mining.SetHold(vessel.Holder,cargo);return (vessel.Save,cargo);}
        Commit(account,WithShip(vessel.Save,vessel.Ship with{Cargo=cargo.ToArray()},vessel.Save.Snapshot.Credits));
        var save=Current(account);return (save,[..CurrentShip(save).Cargo]);
    }

    private static string Lines(IEnumerable<Chunk> chunks)=>
        string.Join(";",chunks.Select(chunk=>string.Join(":",chunk.Bin,chunk.Commodity,chunk.Added,chunk.LevelAfter,chunk.Completed?1:0)));

    internal static NativeDataReply Handle(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body,Func<long> clockMilliseconds)
    {
        NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
        var text=Text(body);var chunks=Parse(text);
        var vessel=Resolve(account,query);
        var (save,ship,srv,holder,module,capacity,vesselId,wing)=vessel;
        if(chunks.Any(chunk=>chunk.Bin>=BinCount(module)))throw new NativeDataException(400,srv is null?"The ship has no refinery bin for this line.":"The vehicle has no refinery bin for this line.");
        var now=clockMilliseconds();
        var key=(account.Id,holder);
        if(Recent.TryGetValue(key,out var last)&&last.Body==text&&last.Module==module&&now-last.Milliseconds is >=0 and <=ReplayMilliseconds)return new(200,last.Reply);
        var mining=account.NativeMining??=new();
        var refinery=mining.Refinery(holder,module);

        // The bins are changed on a copy and stored only after the hold committed.
        var bins=refinery.Bins.Select(value=>UnknownMembers.Carry(value,new NativeRefineryBin{Type=value.Type,Level=value.Level})).ToList();
        var cargo=(srv is null?ship.Cargo:mining.Hold(holder)).ToList();
        var converted=new List<int>();
        foreach(var chunk in chunks)
        {
            var bin=bins[chunk.Bin];
            var previous=bin.Type.Length==0?0:string.Equals(bin.Type,chunk.Commodity,StringComparison.Ordinal)?bin.Level:-1;
            if(previous<0||previous+chunk.Added!=chunk.LevelAfter)
                OfflineDiagnostics.Current?.Write("warning","mining","refinery.diverged","A refinery bin differs from the server's; the client's level is taken.",
                    new Dictionary<string,string?>{["bin"]=chunk.Bin.ToString(CultureInfo.InvariantCulture),["commodity"]=chunk.Commodity,
                        ["serverType"]=bin.Type,["serverLevel"]=bin.Level.ToString(CultureInfo.InvariantCulture),["levelAfter"]=chunk.LevelAfter.ToString(CultureInfo.InvariantCulture)});
            // Soft (see the class POLICY): a line of a commodity that is not refinable mirrors the client's bin and credits nothing.
            var refinable=Refinable.Contains(chunk.Commodity);
            if(!refinable)
                OfflineDiagnostics.Current?.Write("warning","mining","refinery.unknown","A refinery line names a commodity that is not refinable; its bin follows the client and no tonne is credited.",
                    new Dictionary<string,string?>{["bin"]=chunk.Bin.ToString(CultureInfo.InvariantCulture),["commodity"]=chunk.Commodity,["completed"]=chunk.Completed?"1":"0"});
            if(!chunk.Completed){bin.Type=chunk.LevelAfter==0?"":chunk.Commodity;bin.Level=chunk.LevelAfter;continue;}
            // STATIC RE (FUN_1430f7860): on a 2xx reply the client empties every bin its request completed, then takes the reply's inventory and
            // checks the reply's bins. So a completed bin is always emptied here too; only the tonne depends on the server's hold.
            bin.Type="";bin.Level=0;
            if(!refinable)continue;
            if(cargo.Sum(row=>(long)row.Quantity)+1>capacity)
            {
                OfflineDiagnostics.Current?.Write("warning","mining","refinery.holdfull","A refined tonne does not fit the server's hold; the bin was emptied as the client does and no tonne was credited.",
                    new Dictionary<string,string?>{["bin"]=chunk.Bin.ToString(CultureInfo.InvariantCulture),["commodity"]=chunk.Commodity,["vessel"]=srv is null?"ship":"srv"});
                continue;
            }
            cargo=AddTonne(save,cargo,chunk.Commodity);converted.Add(chunk.Bin);
        }
        if(converted.Count>0)(save,cargo)=StoreHold(account,vessel,mining,cargo);
        if(srv is {} logged)
            NativeSrvCargo.Log("info","srv.refinery.process","An SRV refinery line was applied.",new()
            {
                ["vehicleId"]=NativeSrvCargo.Number(holder),["template"]=logged.Entry.Template,["lines"]=NativeSrvCargo.Number(chunks.Count),
                ["converted"]=NativeSrvCargo.Number(converted.Count),["held"]=NativeSrvCargo.Number(cargo.Sum(row=>(long)row.Quantity)),["capacity"]=NativeSrvCargo.Number(capacity),
                ["requestingVesselID"]=NativeSrvCargo.Number(vesselId),["wingID"]=NativeSrvCargo.Number(wing),
                // Every line as bin:commodity:added:levelAfter:completed (at most 10 lines, parser-bounded names), for the first live probe.
                ["body"]=Lines(chunks)
            });
        else
            OfflineDiagnostics.Current?.Write("info","mining","refinery.process","A ship refinery request was applied.",new Dictionary<string,string?>
            {
                ["module"]=module,["bins"]=BinCount(module).ToString(CultureInfo.InvariantCulture),
                ["converted"]=converted.Count.ToString(CultureInfo.InvariantCulture),["body"]=Lines(chunks)
            });
        var reply=Reply(save,bins.Take(BinCount(module)).ToList(),converted,cargo,now);
        refinery.Bins=bins;
        if(Recent.Count>=MaximumRecent)Recent.Clear();
        Recent[key]=new(text,module,reply,now);
        return new(200,reply);
    }

    /// <summary>
    /// PUT cargo/refinery/vent (the refinery panel's purge of one bin) and PUT cargo/refinery/convert (a full bin turned into a tonne later, for a
    /// bin that stayed full while the hold had no room). Not captured. STATIC RE (client 334925): vent sends bucketId, material,
    /// requestingCmdrID, requestingVesselID, wingID (FUN_143441940); convert the same plus finalCargoQty = the hold's count of that material
    /// after the tonne (FUN_1434415d0); both use request kind 3 like process (PUT) and send no body. The reply handlers (FUN_1430f7a90 vent,
    /// FUN_1430f7990 convert) treat a non-2xx reply as a server failure ("refinery-vent" / "refinery-convert" telemetry, logout); a 2xx reply
    /// passes the same bin check as process (FUN_1430fc540), and convert's reply also replaces the hold. So both answer the process reply shape
    /// (credits, debt, refinery, convertedBuckets, inventory, lastModified).
    /// <para>POLICY (soft: the client changed its own bin before it asked): the named bin is emptied whatever the server held in it. A bucketId
    /// outside the fitted refinery or a malformed field is logged and answered with the current bins. Convert credits one tonne of a refinable
    /// material when it fits, unless the hold already holds finalCargoQty of it (a retry). Every divergence is logged.</para>
    /// </summary>
    internal const string Vent="/2.0/elite/cargo/refinery/vent",Convert="/2.0/elite/cargo/refinery/convert";

    internal static NativeDataReply HandleBin(AccountState account,string path,string method,IReadOnlyDictionary<string,string> query,Func<long> clockMilliseconds)
    {
        // INFERRED (request kind 3, as process, which is captured as PUT); POST is accepted too so a wrong inference cannot log the owner out.
        if(method is not ("PUT" or "POST"))NativeProfileData.Verb(method,"PUT");
        NativeProfileData.OwnCommander(account,query);
        var vessel=Resolve(account,query);
        var convert=path==Convert;var kind=convert?"refinery.convert":"refinery.vent";
        // The process retry cache answers a byte-identical body verbatim; after a bin changed here that reply would carry stale bins.
        Recent.TryRemove((account.Id,vessel.Holder),out _);
        var now=clockMilliseconds();
        var mining=account.NativeMining??=new();
        var refinery=mining.Refinery(vessel.Holder,vessel.Module);
        var count=BinCount(vessel.Module);
        var bins=refinery.Bins.Select(value=>UnknownMembers.Carry(value,new NativeRefineryBin{Type=value.Type,Level=value.Level})).ToList();
        var cargo=(vessel.Srv is null?vessel.Ship.Cargo:mining.Hold(vessel.Holder)).ToList();
        var save=vessel.Save;var converted=new List<int>();
        var material=query.TryGetValue("material",out var named)?named.Trim().ToLowerInvariant():"";
        void Log(string level,string outcome)=>OfflineDiagnostics.Current?.Write(level,"mining",kind,"A refinery bin request was answered.",new Dictionary<string,string?>
        {
            ["outcome"]=outcome,["bucketId"]=query.GetValueOrDefault("bucketId"),["material"]=material.Length<=MaximumType?material:material[..MaximumType],
            ["finalCargoQty"]=query.GetValueOrDefault("finalCargoQty"),["module"]=vessel.Module,["vessel"]=vessel.Srv is null?"ship":"srv",["method"]=method
        });
        if(!int.TryParse(query.GetValueOrDefault("bucketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var index)||index>=count
            ||material.Length is 0 or >MaximumType||!material.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'))
        {
            Log("warning","ignored");
            return new(200,Reply(save,bins.Take(count).ToList(),converted,cargo,now));
        }
        var bin=bins[index];
        var outcome=bin.Type.Length==0?"server-empty":bin.Type!=material?"server-other":convert&&bin.Level!=Full?"server-partial":"matched";
        bin.Type="";bin.Level=0;
        if(convert)
        {
            var held=cargo.Where(row=>string.Equals(row.Commodity,material,StringComparison.OrdinalIgnoreCase)).Sum(row=>(long)row.Quantity);
            var final=long.TryParse(query.GetValueOrDefault("finalCargoQty"),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:held+1;
            if(!Refinable.Contains(material))outcome+=",unknown";
            else if(held>=final)outcome+=",retry";
            else if(cargo.Sum(row=>(long)row.Quantity)+1>vessel.Capacity)outcome+=",holdfull";
            else{cargo=AddTonne(save,cargo,material);converted.Add(index);(save,cargo)=StoreHold(account,vessel,mining,cargo);}
        }
        Log(outcome=="matched"?"info":"warning",outcome);
        refinery.Bins=bins;
        return new(200,Reply(save,bins.Take(count).ToList(),converted,cargo,now));
    }

    /// <summary>The last applied body per (account, ship), in memory only (the state store reloads the state for every update).</summary>
    private sealed record Applied(string Body,string Module,string Reply,long Milliseconds);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Account,uint Ship),Applied> Recent=new();
    private const int MaximumRecent=256;

    /// <summary>The body as ASCII text: no BOM and no control character but the line feed.</summary>
    private static string Text(byte[] body)
    {
        if(body.Length is 0 or >MaximumBody||body.Any(value=>value is >0x7E||value<0x20&&value!=(byte)'\n'))throw new NativeDataException(400,"Invalid native refinery body.");
        return Encoding.ASCII.GetString(body);
    }

    internal static IReadOnlyList<Chunk> Parse(string text)
    {
        var lines=text.Split('\n');
        if(lines.Length>Bins)throw new NativeDataException(400,"Invalid native refinery body.");
        var output=new List<Chunk>(lines.Length);
        foreach(var line in lines)
        {
            var match=Line.Match(line);
            if(!match.Success)throw new NativeDataException(400,"Invalid native refinery line.");
            int Number(int group)=>int.Parse(match.Groups[group].Value,NumberStyles.None,CultureInfo.InvariantCulture);
            var chunk=new Chunk(Number(1),match.Groups[2].Value.ToLowerInvariant(),Number(3),Number(4),match.Groups[5].Value=="1",
                uint.Parse(match.Groups[6].Value,NumberStyles.None,CultureInfo.InvariantCulture));
            if(chunk.Bin>=Bins||chunk.LevelAfter>Full||chunk.Added>chunk.LevelAfter||chunk.Completed!=(chunk.LevelAfter==Full)||output.Any(value=>value.Bin==chunk.Bin))
                throw new NativeDataException(400,"Invalid native refinery line.");
            output.Add(chunk);
        }
        return output;
    }

    /// <summary>The fitted refinery module's name in lower case ("" without one): a different module empties the stored bins.</summary>
    internal static string FittedRefinery(NativeShipSnapshot ship)=>FittedSlot(ship)?.Module!.Name.ToLowerInvariant()??"";
    /// <summary>The first slot holding a refinery module (null without one).</summary>
    private static NativeSlotSnapshot? FittedSlot(NativeShipSnapshot ship)=>
        ship.Modules.FirstOrDefault(slot=>slot.Module?.Name.StartsWith("int_refinery",StringComparison.OrdinalIgnoreCase)==true);

    /// <summary>
    /// The ship member <c>refinery</c> {slot, module, bucketCapacity, buckets: bucketCapacity × {type, level}} of a ship with a fitted refinery,
    /// else null (no member). EVIDENCE (full-20261119-231024): shipyard/ships/list (currentShip and the ownedShips entry of the same ship),
    /// shipyard/restock and shipyard/modules/trade carry it in every ship that has a refinery fitted, with all buckets empty too
    /// (<c>{"type":"","level":0}</c>), and omit it in every ship without one; slot is the fitted slot's name, module the module name as fitted
    /// (Int_Refinery_Size4_Class5), types are lower case as in refinery/process. The bins a restock served after mining equalled the last
    /// refinery/process reply. Read only: the stored bins are served when they were filled in the fitted module, else empty bins (the next
    /// refinery/process empties them too, <see cref="NativeMiningLedger.Refinery"/>); the ledger is never created or reordered here.
    /// </summary>
    internal static JsonObject? Member(NativeMiningLedger? mining,NativeShipSnapshot ship)
    {
        if(FittedSlot(ship) is not {Module:{} module} slot)return null;
        var fitted=module.Name.ToLowerInvariant();var count=BinCount(fitted);
        var stored=mining?.Refineries.FirstOrDefault(value=>value.ShipId==ship.Id&&value.Module==fitted)?.Bins;
        var buckets=new JsonArray();
        for(var index=0;index<count;index++)
        {
            var bin=stored is not null&&index<stored.Count?stored[index]:null;
            buckets.Add((JsonNode)new JsonObject{["type"]=bin?.Type??"",["level"]=bin?.Level??0});
        }
        return new JsonObject{["slot"]=slot.Name,["module"]=module.Name,["bucketCapacity"]=count,["buckets"]=buckets};
    }

    /// <summary>
    /// Adds <see cref="Member"/> to a ship document at the captured place: after cargoLastModified (every captured ship: cargo,
    /// cargoLastModified, refinery, passengers), else after cargo (the savegame vessel, which has no cargoLastModified), else before launchbay
    /// (the compact modules/trade ship, which has neither), else last. A ship without a refinery is left as it is.
    /// INFERRED (savegame): no captured login had a refinery fitted, so the savegame member is not seen; the current savegame vessel has
    /// the captured ship's member order, and every captured document of a refinery ship carries it, so it is served there too: the login
    /// document is the only place a relogged client can take its bins from.
    /// </summary>
    internal static void Place(JsonObject ship,NativeMiningLedger? mining,NativeShipSnapshot snapshot)
    {
        if(Member(mining,snapshot) is not {} member)return;
        var after=ship.IndexOf("cargoLastModified");
        if(after<0)after=ship.IndexOf("cargo");
        if(after>=0){ship.Insert(after+1,"refinery",member);return;}
        var bay=ship.IndexOf("launchbay");
        if(bay>=0)ship.Insert(bay,"refinery",member);else ship["refinery"]=member;
    }

    /// <summary>
    /// The savegame document with <see cref="Place"/> applied to every ship vessel that has a refinery fitted. A save without a fitted
    /// refinery is returned unchanged (byte for byte).
    /// </summary>
    internal static string Compose(string document,NativeCommanderSave current,AccountState account)
    {
        var fitted=current.Snapshot.Vessels.Where(ship=>FittedSlot(ship) is not null).ToDictionary(ship=>ship.Id);
        if(fitted.Count==0)return document;
        var root=JsonNode.Parse(document)!.AsObject();
        if(root["vessels"] is not JsonArray vessels)return document;
        foreach(var vessel in vessels.OfType<JsonObject>())
            if(vessel["type"] is JsonValue type&&type.TryGetValue<string>(out var kind)&&kind=="ship"
                &&vessel["id"] is JsonValue id&&id.TryGetValue<uint>(out var key)&&fitted.TryGetValue(key,out var ship)&&!vessel.ContainsKey("refinery"))
                Place(vessel,account.NativeMining,ship);
        return root.ToJsonString();
    }

    private static string Reply(NativeCommanderSave save,IReadOnlyList<NativeRefineryBin> bins,IReadOnlyList<int> converted,IEnumerable<NativeCargoSnapshot> cargo,long now)
    {
        // An element with no child is written with empty content so it renders as an open and a close tag, as captured.
        var refinery=new XElement("refinery","");
        foreach(var bin in bins)refinery.Add(new XElement("item",new XElement("type",bin.Type),new XElement("level",bin.Level)));
        var buckets=new XElement("convertedBuckets","");
        foreach(var index in converted)buckets.Add(new XElement("item",index));
        var inventory=new XElement("inventory","");
        foreach(var row in cargo)inventory.Add(NativeCargoDocuments.Xml(row));
        var data=new XElement("data",new XElement("credits",save.Snapshot.Credits),new XElement("debt",save.Profile.Debt),refinery,buckets,inventory,
            new XElement("lastModified",new XElement("sec",now/1000),new XElement("ms",now%1000)));
        return NativeMiningServices.XmlHeader+data.ToString(SaveOptions.DisableFormatting);
    }
}

public sealed partial class NativeMiningLedger
{
    internal const int MaximumRefineries=64;
    /// <summary>Refinery bins per ship, the most recently used last.</summary>
    public List<NativeRefineryState> Refineries{get;set;}=[];

    /// <summary>The ship's bins, created empty; emptied when the fitted refinery differs from the one they were filled in.</summary>
    internal NativeRefineryState Refinery(uint ship,string module)
    {
        var state=Refineries.FirstOrDefault(value=>value.ShipId==ship);
        if(state is null)
        {
            state=new(){ShipId=ship,Module=module,Bins=EmptyBins()};
            Refineries.Add(state);
            if(Refineries.Count>MaximumRefineries)Refineries.RemoveAt(0);
            return state;
        }
        Refineries.Remove(state);Refineries.Add(state);
        if(state.Module!=module){state.Module=module;state.Bins=EmptyBins();}
        return state;
    }
    /// <summary>Drops the ship's bins (its refinery was destroyed with the ship or taken out): the served member then shows empty bins.</summary>
    internal void Forget(uint ship)=>Refineries.RemoveAll(value=>value.ShipId==ship);
    private static List<NativeRefineryBin> EmptyBins()=>Enumerable.Range(0,NativeRefinery.Bins).Select(_=>new NativeRefineryBin()).ToList();

    /// <summary>Only what the writer can never exceed is checked (count, bins, levels, the parser's commodity characters), so a state this code
    /// wrote always loads.</summary>
    private bool ValidRefineries()=>Refineries is {Count:<=MaximumRefineries} refineries
        &&refineries.All(value=>value is {Module:not null,Bins:{Count:NativeRefinery.Bins} bins}&&bins.All(ValidBin))
        &&refineries.Select(value=>value.ShipId).Distinct().Count()==refineries.Count;
    private static bool ValidBin(NativeRefineryBin? bin)=>bin is {Type:{Length:<=NativeRefinery.MaximumType} type,Level:>=0 and <=NativeRefinery.Full}
        &&type.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')&&(type.Length>0||bin.Level==0);
}
public sealed class NativeRefineryState
{
    public uint ShipId{get;set;}
    /// <summary>The refinery module the bins were filled in (lower case; "" without one).</summary>
    public string Module{get;set;}="";
    public List<NativeRefineryBin> Bins{get;set;}=[];
}
public sealed class NativeRefineryBin
{
    public string Type{get;set;}="";
    public int Level{get;set;}
}
