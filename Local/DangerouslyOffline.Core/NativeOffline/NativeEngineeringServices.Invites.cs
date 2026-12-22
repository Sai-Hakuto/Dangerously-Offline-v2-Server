using DangerouslyOffline.Client;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// The faithful invitations (docs/engineers/ENGINEERS-UNLOCK-SPEC.md): the schema migration (D2), the evaluation of every meeting
/// requirement at the evaluation points (D10), the counters the invitations read (D4, D8, D9), the on-foot rows (D11) and the on-foot
/// referral hand-in (D12).
/// </summary>
internal sealed partial class NativeEngineeringServices
{
    // ---------------------------------------------------------------- evaluation (D2, D10)

    /// <summary>
    /// Runs the schema migration once, then (faithful mode) stores every engineer whose meeting requirement is now met: {known,invited} +
    /// its quest, or unlocked at rank 1 without a donation; on-foot rows reach ["known"] by a referral and ["invited"] by their meeting.
    /// Each stage change publishes one engineerUpdate (type invite or unlock). Returns the changes (engineer id, type).
    /// </summary>
    internal IReadOnlyList<(uint Id,string Type)> Evaluate(AccountState account,NativeEngineeringCatalogue? catalogue)=>Evaluate(account,catalogue,out _);
    /// <param name="migrated">The ship engineers the schema migration stored unlocked in this call (not news: the commander already had them).</param>
    private IReadOnlyList<(uint Id,string Type)> Evaluate(AccountState account,NativeEngineeringCatalogue? catalogue,out IReadOnlyCollection<uint> migrated)
    {
        var ledger=account.NativeEngineering;migrated=[];
        // Without the configured catalogue the ship rows cannot be migrated yet: the migration waits for a read that has it.
        if(ledger.Schema<NativeEngineeringLedger.CurrentSchema&&(catalogue is not null||!recipes.Configured))
            {migrated=Migrate(account,catalogue);ledger.Schema=NativeEngineeringLedger.CurrentSchema;}
        if(policy.Access.Mode!=NativeEngineerAccessMode.Faithful)return [];
        var changes=new List<(uint,string)>();
        if(catalogue is not null)
            foreach(var id in catalogue.Engineers.Keys.Order())
            {
                if(NativeEngineerRequirements.Find(id) is not {} rule)continue;
                var stored=Base(account,id);
                if(Unlocked(stored)||stored.Quest is not null||stored.Progression.Contains("invited"))continue;
                if(!(stored.Progression.Contains("known")||stored.Progression.Count==0&&rule.KnownAtStart))continue;
                if(MeetingFor(account,id) is {Met:false})continue;
                var donation=QuestFor(rule);
                var next=UnknownMembers.Carry(stored,donation is {} quest
                    ?new NativeEngineerProgress{Id=id,Rank=stored.Rank,Reputation=stored.Reputation,Progression=["known","invited"],Quest=quest.Document(0)}
                    :new NativeEngineerProgress{Id=id,Rank=Math.Max(1,stored.Rank),Reputation=stored.Reputation,Progression=[..UnlockedFlags]});
                ledger.Engineers=[..ledger.Engineers.Where(value=>value.Id!=id),next];
                changes.Add((id,donation is null?NativeEngineerUpdate.Unlock:NativeEngineerUpdate.Invite));
            }
        var rows=OnFootRows(account);var onFootChanged=false;
        foreach(var engineer in NativeEngineerInvites.OnFoot)
        {
            var key=Key(engineer.Id);var stored=rows[key] as JsonObject;
            var before=OnFootStage(account,engineer,stored);
            var after=OnFootStageLive(account,engineer,stored);
            if(after=="verbatim"||after==before)continue;
            rows[key]=NativeEngineerInvites.OnFootRow(engineer,after,0,Collected(stored),FirstVisit(stored));
            changes.Add((engineer.Id,NativeEngineerUpdate.Invite));
            onFootChanged=true;
        }
        // Written only when a stage changed (a seed stays the source of truth until then).
        if(onFootChanged)ledger.OnFootEngineers=rows;
        Announce(account,changes);
        return changes;
    }
    private void Announce(AccountState account,IEnumerable<(uint Id,string Type)> changes)
    {
        if(account.NativeUserId==0)return;
        foreach(var (id,type) in changes)messages.Publish(account.NativeUserId,NativeEngineerUpdate.Stage(account.NativeUserId,id,type));
    }

    /// <summary>
    /// D2: for every catalogue engineer the active mode presents invited or unlocked, the presented row is stored (rank and reputation
    /// never lowered); in the faithful mode the presentation of the version before the invitations is used (a known engineer was shown
    /// invited with its quest), for stored rows always and for the virtual known-at-start rows only on an account that was played before.
    /// An account that was never played (a commander created after this version) keeps nothing virtual in any mode: it starts with what it
    /// earns, so a later switch to faithful applies the real requirements. On-foot rows the mode transforms are stored transformed.
    /// Returns the ship engineers stored unlocked.
    /// </summary>
    private IReadOnlyCollection<uint> Migrate(AccountState account,NativeEngineeringCatalogue? catalogue)
    {
        var ledger=account.NativeEngineering;var mode=policy.Access.Mode;
        var played=Played(account);
        var kept=0;var unlocked=new List<uint>();
        if(!played&&mode!=NativeEngineerAccessMode.Faithful)return unlocked;
        if(catalogue is not null)
            foreach(var engineer in catalogue.Engineers.Values.OrderBy(value=>value.Id))
            {
                var stored=Base(account,engineer.Id);
                var presented=mode==NativeEngineerAccessMode.Faithful?LegacyFaithful(stored,played):View(account,engineer,stored,catalogue);
                if(!(presented.Progression.Contains("invited")||presented.Progression.Contains("ranked"))||Same(stored,presented))continue;
                ledger.Engineers=[..ledger.Engineers.Where(value=>value.Id!=engineer.Id),presented.Copy()];
                kept++;
                if(Unlocked(presented))unlocked.Add(engineer.Id);
            }
        if(mode!=NativeEngineerAccessMode.Faithful&&(ledger.OnFootEngineers??policy.OnFootSeed) is {Count:>0} carried)
        {
            var shown=OnFootView(carried.DeepClone().AsObject(),mode);
            if(!JsonNode.DeepEquals(shown,carried))ledger.OnFootEngineers=shown;
        }
        OfflineDiagnostics.Current?.Write("info","engineering","schema.migrated","Engineer progression migrated to the invitation schema.",
            new Dictionary<string,string?>{["mode"]=mode.ToString(),["kept"]=kept.ToString(CultureInfo.InvariantCulture)});
        return unlocked;
    }
    /// <summary>The faithful presentation before the invitations (meeting treated as met), used only by the migration.</summary>
    private static NativeEngineerProgress LegacyFaithful(NativeEngineerProgress state,bool played)
    {
        if(Unlocked(state)||NativeEngineerRequirements.Find(state.Id) is not {} rule)return state;
        var known=state.Progression.Contains("known")||state.Progression.Count==0&&rule.KnownAtStart&&played;
        if(!known)return state;
        if(state.Quest is not null)return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known","invited"],Quest=state.Quest.DeepClone().AsObject()});
        if(NativeEngineerRequirements.CapturedDirectUnlock(state.Id)||rule.Quest is not {} quest)
            return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=Math.Max(1,state.Rank),Reputation=state.Reputation,Progression=[..UnlockedFlags]});
        return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known","invited"],Quest=quest.Document(0)});
    }
    /// <summary>An account with engineering or statistics history (D2): anything stored, or any counted statistic.</summary>
    private static bool Played(AccountState account)=>account.NativeEngineering is {} ledger&&(ledger.Engineers.Count>0||ledger.Pins.Count>0
        ||ledger.MissionCompletions.Count>0||ledger.OnFootEngineers is {Count:>0})||account.NativeStatistics is {Values.Count:>0};
    private static bool Same(NativeEngineerProgress a,NativeEngineerProgress b)=>a.Rank==b.Rank&&a.Reputation==b.Reputation&&a.Progression.SequenceEqual(b.Progression)
        &&JsonNode.DeepEquals(a.Quest,b.Quest)&&JsonNode.DeepEquals(a.Invite,b.Invite);

    // ---------------------------------------------------------------- on-foot rows (D11)

    /// <summary>The stored on-foot rows (ledger, else a copy of the seed, else empty); the caller stores the object back when it changes it.</summary>
    private JsonObject OnFootRows(AccountState account)=>(account.NativeEngineering.OnFootEngineers??policy.OnFootSeed)?.DeepClone().AsObject()??new JsonObject();
    /// <summary>
    /// The stage of an on-foot engineer: "verbatim" (a stored row holding ranked or barred, kept as stored), "invited", "known" or "unknown".
    /// Stored words win; else known at start (EVIDENCE) or after any referrer's completed hand-in. The meeting is applied by
    /// <see cref="OnFootStageLive"/>.
    /// </summary>
    private static string OnFootStage(AccountState account,NativeEngineerInvites.OnFootEngineer engineer,JsonObject? stored)
    {
        var words=stored?["progression"] is JsonArray list?list.Select(item=>item is JsonValue value&&value.GetValueKind()==JsonValueKind.String?value.GetValue<string>().ToLowerInvariant():"").ToArray():[];
        if(words.Any(word=>word is "ranked" or "barred"))return "verbatim";
        var stage=words.Contains("invited")?"invited":words.Contains("known")?"known":"unknown";
        if(stage=="unknown"&&(stored is null&&engineer.KnownAtStart||engineer.ReferredBy?.Any(referrer=>NativeEngineerInvites.ReferralDone(account,referrer))==true))stage="known";
        return stage;
    }
    private long OnFootProgress(AccountState account,NativeEngineerInvites.OnFootEngineer engineer)=>Math.Max(0,engineer.Progress(account,World));
    private static long Collected(JsonObject? row)=>NativeEngineerInvites.Number(row?["referral"]?["microresourceCollectedQuantity"]);
    private static bool FirstVisit(JsonObject? row)=>row?["firstVisit"] is JsonValue value&&value.GetValueKind()==JsonValueKind.True;
    /// <summary>
    /// The faithful on-foot branch: a row for each of the 13 engineers in the captured shape with the live invite progress (stored rows with
    /// ranked or barred, and rows of engineers outside the table, verbatim).
    /// </summary>
    private JsonObject FaithfulOnFoot(AccountState account)
    {
        var stored=OnFootRows(account);var result=new JsonObject();
        foreach(var engineer in NativeEngineerInvites.OnFoot)
        {
            var row=stored[Key(engineer.Id)] as JsonObject;
            var stage=OnFootStageLive(account,engineer,row);
            result[Key(engineer.Id)]=stage=="verbatim"?row!.DeepClone()
                :NativeEngineerInvites.OnFootRow(engineer,stage,OnFootProgress(account,engineer),Collected(row),FirstVisit(row));
        }
        foreach(var (key,node) in stored)if(!result.ContainsKey(key)&&node is not null)result[key]=node.DeepClone();
        return result;
    }
    /// <summary>The stage after the meeting: a known engineer whose invite progress reached its total is invited (EVIDENCE: Domino Green
    /// ["invited"] at 113/100).</summary>
    private string OnFootStageLive(AccountState account,NativeEngineerInvites.OnFootEngineer engineer,JsonObject? row)
    {
        var stage=OnFootStage(account,engineer,row);
        return stage=="known"&&OnFootProgress(account,engineer)>=engineer.Total?"invited":stage;
    }

    // ---------------------------------------------------------------- counters and the post-dispatch hook (D4, D9, D10)

    /// <summary>State before a dispatch the counters compare with.</summary>
    internal sealed record ObserveMark(ulong System,ulong? Market,long CargoUnits,ulong TaxiId);
    internal static ObserveMark Before(AccountState account)
    {
        if(account.NativeSave is not {} save)return new(0,null,0,0);
        var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        return new(save.Profile.CurrentSystem,ship?.MarketLocation?.MarketId,ship?.Cargo.Sum(row=>(long)row.Quantity)??0,save.TaxiBooking?.Id??0);
    }
    /// <summary>
    /// After a succeeded dispatch: counts what the invitations read (in every access mode, so a later switch to faithful credits earlier play)
    /// and evaluates. Never throws and never changes the reply.
    /// </summary>
    /// <returns>The ship engineers a schema migration stored unlocked in this call (the caller keeps them out of the unlock news).</returns>
    internal IReadOnlyCollection<uint> Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,ObserveMark mark)
    {
        try
        {
            if(account.NativeSave is not {} save)return [];
            var counters=account.NativeEngineering.Counters??=new();
            var succeeded=reply.Status is >=200 and <300;
            var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
            if(succeeded)
            {
                switch(path)
                {
                    // D4: a committed buy or sell at the docked market.
                    case NativeMarketServices.TradePath when mark.Market is {} market:NativeEngineerCounters.AddTo(counters.Markets,market);break;
                    // D9: one per refined tonne the process added to the hold.
                    case NativeRefinery.Process when ship is not null&&ship.Cargo.Sum(row=>(long)row.Quantity)-mark.CargoUnits is >0 and var tons:
                        counters.Add(NativeEngineerCounters.Mining,tons);break;
                    // Count flown legs only. Cancelled bookings and replays without a system change earn nothing.
                    case NativeTaxiServices.Hyperspace when save.TaxiBooking is {Boarded:true,Dropship:false,DestinationSystem:not 0} ride
                        &&ride.Id==mark.TaxiId&&mark.System!=save.Profile.CurrentSystem:
                        if(Distance(mark.System,save.Profile.CurrentSystem) is {} ly)counters.Add(NativeEngineerCounters.Shuttle,ly);break;
                    // D3 official: a known engineer's stat invitation is waived at the next jump.
                    case "/2.0/elite/commander/hyperspace" when policy.Access.OfficialStatInvites&&save.Profile.CurrentSystem!=mark.System:
                        foreach(var (id,invite) in NativeEngineerInvites.Ship)
                            if(NativeEngineerRequirements.CapturedDirectUnlock(id)&&Base(account,id).Progression.Contains("known")&&!account.NativeEngineering.WaivedInvites.Contains(id))
                                account.NativeEngineering.WaivedInvites.Add(id);
                        break;
                }
                // Eleanor Bresa: a newly docked surface market in the Colonia system.
                if(ship?.MarketLocation?.MarketId is {} docked&&docked!=mark.Market&&(save.Profile.CurrentSystem&Economy.FactionIdentity.SystemMask)==NativeEngineerInvites.Colonia
                    &&World.SurfaceMarket?.Invoke(NativeEngineerInvites.Colonia,docked)==true)
                    NativeEngineerCounters.AddTo(counters.ColoniaSettlements,docked);
            }
            Evaluate(account,Catalogue(),out var migrated);
            return migrated;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","engineering","invites.observe.failed","The engineer invitation hook failed; the route's reply is unaffected.",
                new Dictionary<string,string?>{["route"]=path},error);
            return [];
        }
    }
    private NativeEngineeringCatalogue? Catalogue()
    {
        try{return recipes.Get();}
        catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException){return null;}
    }
    private double? Distance(ulong a,ulong b)
    {
        if(a==0||b==0||World.Coords?.Invoke(a) is not {} from||World.Coords(b) is not {} to)return null;
        var d=Math.Sqrt((from.X-to.X)*(from.X-to.X)+(from.Y-to.Y)*(from.Y-to.Y)+(from.Z-to.Z)*(from.Z-to.Z));
        return double.IsFinite(d)&&d>0?d:null;
    }
    /// <summary>
    /// A committed bartender sale (vendors/microresources/multisell): the units of the on-foot invite items, per item, and again for a
    /// sale in the Colonia system (Rosa Dayette). Never throws.
    /// </summary>
    internal static void BartenderSold(AccountState account,IEnumerable<(uint Id,int Quantity)> sales)
    {
        try
        {
            var colonia=((account.NativeSave?.Profile.CurrentSystem??0)&Economy.FactionIdentity.SystemMask)==NativeEngineerInvites.Colonia;
            var counters=account.NativeEngineering.Counters??=new();
            foreach(var (id,quantity) in sales)
            {
                if(!NativeEngineerInvites.CountedItems.Contains(id)||quantity<=0)continue;
                counters.Add(NativeEngineerCounters.Bartender(id,false),quantity);
                if(colonia)counters.Add(NativeEngineerCounters.Bartender(id,true),quantity);
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","engineering","invites.bartender.failed","The engineer bartender counter failed; the sale is unaffected.",exception:error);}
    }

    // ---------------------------------------------------------------- on-foot referral hand-in (D12)

    private static readonly HashSet<string> LoggedHandInShapes=new(StringComparer.Ordinal);
    // A taxi passenger can be at a different market from the stored vessel.
    private bool CanVisit(AccountState account,NativeEngineerInvites.OnFootEngineer engineer,JsonObject? row)
    {
        if(account.NativeSave is not {OnFoot:{} person} save||(person.MarketId??DockedMarket(save))!=engineer.MarketId)return false;
        var stage=OnFootStageLive(account,engineer,row);
        if(stage!="verbatim")return stage=="invited";
        var words=row!["progression"]!.AsArray().Select(item=>item?.ToString()).ToArray();
        return words.Contains("ranked",StringComparer.OrdinalIgnoreCase)&&!words.Contains("barred",StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>
    /// PUT vendors/handin?vendorId=&lt;on-foot engineer id&gt; (INFERRED: the OnFootEngineerProgressionComponent string block lists vendors/handin
    /// beside vendorId and referralComplete; never captured). Faithful only. The engineer must be invited (the referral is offered at the
    /// workshop) and the commander docked at its market. Up to the outstanding quantity of the referral item is taken
    /// from the ship locker, then the backpack (plain rows; mission items never). A full hand-in introduces the next engineer (its row
    /// becomes ["known"]). Every refusal is a soft 200 {referralComplete:false} with nothing changed (a 4xx may stall the menu). The query
    /// key names are logged once per shape for the live test.
    /// </summary>
    private NativeDataReply HandInReferral(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var shape=method+" "+string.Join(",",query.Keys.Where(key=>key is not("cmdrId" or "machineToken" or "authToken" or "machineId")).Order(StringComparer.Ordinal))+" body="+body.Length;
        lock(LoggedHandInShapes)if(LoggedHandInShapes.Count<64&&LoggedHandInShapes.Add(shape))
            OfflineDiagnostics.Current?.Write("info","engineering","referral.handin.shape","On-foot referral hand-in request shape.",new Dictionary<string,string?>{["shape"]=shape});
        NativeDataReply Answer(bool complete)=>NativeDataReply.Json(new JsonObject{["referralComplete"]=complete});
        if(method is not ("PUT" or "POST"))return Answer(false);
        if(!query.TryGetValue("vendorId",out var text)||!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)
            ||NativeEngineerInvites.FindOnFoot(id) is not {Referral:not 0} engineer)return Answer(false);
        var rows=OnFootRows(account);var key=Key(id);var row=rows[key] as JsonObject;
        var collected=Collected(row);
        if(collected>=engineer.ReferralQuantity)
        {
            // An imported row already complete: the referral counts (Yi Shen) from now on.
            if(account.NativeEngineering.Counters.Get(NativeEngineerCounters.Referral(id))<=0)
                {account.NativeEngineering.Counters.Add(NativeEngineerCounters.Referral(id),1);Evaluate(account,Catalogue());}
            return Answer(true);
        }
        if(!CanVisit(account,engineer,row))return Answer(false);
        var locker=NativeOnFootLocker.Locker(account);var backpack=NativeOnFootLocker.Backpack(account);
        var needed=engineer.ReferralQuantity-collected;var taken=0L;
        foreach(var lists in new[]{locker,backpack})
            foreach(var name in NativeOnFootLocker.Lists)
                if(lists[name] is JsonArray list)
                    foreach(var entry in list.OfType<JsonObject>().Where(entry=>NativeOnFootLocker.Id(entry)==engineer.Referral&&NativeOnFootLocker.Mission(entry)==0).ToArray())
                    {
                        if(taken>=needed)break;
                        var have=NativeOnFootLocker.Quantity(entry);var take=(int)Math.Min(have,needed-taken);
                        if(take<=0)continue;
                        taken+=take;
                        if(have-take==0)list.Remove(entry);else entry["quantity"]=have-take;
                    }
        if(taken==0)return Answer(false);
        try{NativeOnFootLocker.Store(account,locker,backpack);}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","engineering","referral.handin.invalid","The ship locker after the hand-in is invalid; nothing changed.",exception:error);
            return Answer(false);
        }
        var total=collected+taken;var complete=total>=engineer.ReferralQuantity;
        if(row?["referral"] is JsonObject referral)
            referral["microresourceCollectedQuantity"]=total;
        else rows[key]=NativeEngineerInvites.OnFootRow(engineer,"invited",OnFootProgress(account,engineer),total,FirstVisit(row));
        account.NativeEngineering.OnFootEngineers=rows;
        if(complete)account.NativeEngineering.Counters.Add(NativeEngineerCounters.Referral(id),1);
        Evaluate(account,Catalogue());
        if(complete)Announce(account,[(engineer.Introduces,NativeEngineerUpdate.Invite)]);
        return Answer(complete);
    }
}
