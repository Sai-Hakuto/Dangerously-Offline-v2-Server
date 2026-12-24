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
        if(!FaithfulAccess&&!FaithfulOnFootAccess)return [];
        var changes=new List<(uint,string)>();
        if(FaithfulAccess&&catalogue is not null)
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
        // Only the faithful on-foot mode stores a stage: open rows are a presentation, so a switch back finds the real progress.
        foreach(var engineer in FaithfulOnFootAccess?NativeEngineerInvites.OnFoot:[])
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
        foreach(var (id,_) in changes)
            if(NativeEngineerInvites.FindOnFoot(id) is not {} foot||OnFootStage(account,foot,rows[Key(id)] as JsonObject)=="invited")Mail(account,id);
        return changes;
    }
    /// <summary>The engineer's name and the title and body of its invitation letter in the account's game language, set by the host. Null or no answer: no letter.</summary>
    internal Func<AccountState,uint,(string From,string Subject,string Body)?>? InvitationText{get;set;}
    private int mailed;
    /// <summary>True once after an evaluation stored a letter: the host refreshes the client's inbox when the dispatch is committed.</summary>
    internal bool TakeMailed()=>Interlocked.Exchange(ref mailed,0)!=0;
    /// <summary>
    /// The invitation letter of an engineer whose meeting was just met, stored with the stage it announces (so it is written once). STATIC: the served
    /// engineer definitions carry InvitationTitle and InvitationMessage and the client (337337) never reads the title, so the letter is the server's.
    /// INFERRED: no official capture holds such a letter; its sender is the engineer. An engineer that only became known by a referral sends none.
    /// A letter that cannot be stored never undoes the invitation.
    /// </summary>
    private void Mail(AccountState account,uint engineer)
    {
        try
        {
            if(account.NativeSave is null||InvitationText?.Invoke(account,engineer) is not {} text)return;
            var save=NativeStationModel.Current(account);
            var name=account.NativeProfile.CommanderName is {Length:>0} commander?commander:account.Commander.Name;
            var mail=NativeInboxMessage.Create(save.Inbox,Math.Max(0,(clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()))()),0,Letter(text.Subject,name),Letter(text.Body,name)) with{From=text.From};
            NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(save.Inbox,mail)});
            Interlocked.Exchange(ref mailed,1);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","engineering","invites.mail.failed","The engineer invitation letter could not be stored; the invitation is unaffected.",
                new Dictionary<string,string?>{["engineer"]=engineer.ToString(CultureInfo.InvariantCulture)},error);
        }
    }
    /// <summary>The definitions address the commander by a client token (on-foot) and break lines with br tags (ship); a letter is plain text.</summary>
    private static string Letter(string text,string commander)=>text.Replace("$#CommanderName;",commander,StringComparison.Ordinal).Replace("<br>","\n",StringComparison.OrdinalIgnoreCase);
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
        // An explicit on-foot mode never writes the free unlock into the save (EDO_ONFOOT_ENGINEER_ACCESS).
        if(policy.Access.OnFoot==NativeOnFootEngineerAccess.Same&&mode!=NativeEngineerAccessMode.Faithful&&(ledger.OnFootEngineers??policy.OnFootSeed) is {Count:>0} carried)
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
    /// ranked or barred, and rows of engineers outside the table, verbatim). A completed referral is served as ranked: the client ticks the log line
    /// "shared knowledge of another engineer" by that bit alone (123CB20, 0x10; LIVE 2026-12-23: 5/5 without the tick). Served only, the stored
    /// row stays invited. An engineer without a referral stays invited: ranked would add the line "has no outstanding donation request".
    /// </summary>
    private JsonObject FaithfulOnFoot(AccountState account)
    {
        var stored=OnFootRows(account);var result=new JsonObject();
        foreach(var engineer in NativeEngineerInvites.OnFoot)
        {
            var row=stored[Key(engineer.Id)] as JsonObject;
            var stage=OnFootStageLive(account,engineer,row);
            if(stage=="verbatim"){result[Key(engineer.Id)]=row!.DeepClone();continue;}
            var done=stage=="invited"&&engineer.Referral!=0&&NativeEngineerInvites.ReferralDone(account,engineer.Id);
            var shown=NativeEngineerInvites.OnFootRow(engineer,stage,OnFootProgress(account,engineer),done?engineer.ReferralQuantity:Collected(row),FirstVisit(row));
            if(done)shown["progression"]=new JsonArray(OnFootUnlockedWords.Select(word=>(JsonNode?)JsonValue.Create(word)).ToArray());
            result[Key(engineer.Id)]=shown;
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
    /// PUT vendors/handin?microresourceId&amp;microresourceQuantity&amp;marketId&amp;vendorType=100, JSON body {backpackUpdateData, lockerUpdateData}.
    /// STATIC (builder 341CE00): the client sends no engineer id, and marketId is "Invalid" without a market. Faithful on-foot mode only. The
    /// engineer must be invited and the commander at its market. A full hand-in introduces the next engineer (its row becomes ["known"]).
    /// <para>STATIC (reader 1E264A0): on every 200 the client drops the items the request named from its own inventory, whatever the reply says; on
    /// any other status it reports failure and keeps them. So the server takes exactly what the request says or answers 409 with nothing
    /// changed. The client removes the plain units by item and quantity (1DFCCC0), not by the body: LIVE (2026-12-23, Jude Navarro) both sides of
    /// the body were empty objects, so a body that does not name the item is the normal case. The reply {vendorId, progress, referralComplete}: progress is the collected total (193B340 writes it over the panel's count).</para>
    /// </summary>
    private NativeDataReply HandInReferral(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var shape=method+" "+string.Join(",",query.Keys.Where(key=>key is not("cmdrId" or "machineToken" or "authToken" or "machineId")).Order(StringComparer.Ordinal))+" body="+body.Length;
        lock(LoggedHandInShapes)if(LoggedHandInShapes.Count<64&&LoggedHandInShapes.Add(shape))
            OfflineDiagnostics.Current?.Write("info","engineering","referral.handin.shape","On-foot referral hand-in request shape.",new Dictionary<string,string?>{["shape"]=shape});
        NativeDataException Refused(string reason)
        {
            OfflineDiagnostics.Current?.Write("info","engineering","referral.handin.refused","On-foot referral hand-in refused; nothing changed.",new Dictionary<string,string?>{["reason"]=reason});
            return new(409,reason);
        }
        NativeProfileData.Verb(method,"PUT");
        var market=ulong.TryParse(query.GetValueOrDefault("marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var sent)?sent
            :account.NativeSave is {} save?save.OnFoot?.MarketId??DockedMarket(save):null;
        if(NativeEngineerInvites.OnFoot.FirstOrDefault(value=>value.MarketId==market&&value.Referral!=0) is not {} engineer)throw Refused("No engineer here asks for items.");
        var rows=OnFootRows(account);var key=Key(engineer.Id);var row=rows[key] as JsonObject;
        var collected=Collected(row);
        if(query.GetValueOrDefault("microresourceId")!=Key(engineer.Referral))throw Refused("This engineer asks for another item.");
        if(!int.TryParse(query.GetValueOrDefault("microresourceQuantity"),NumberStyles.None,CultureInfo.InvariantCulture,out var quantity)||quantity<=0)
            throw Refused("This is not a quantity the engineer still needs.");
        var locker=NativeOnFootLocker.Locker(account);var backpack=NativeOnFootLocker.Backpack(account);
        var inLocker=Plain(locker,engineer.Referral);var inBackpack=Plain(backpack,engineer.Referral);
        var sides=HandInSides(body,engineer.Referral);
        // A body that names a change of the item must give up exactly the requested units.
        if(sides is {} change&&change.Locker.Before-change.Locker.After+change.Backpack.Before-change.Backpack.After!=quantity)
            throw Refused("The inventory change does not match the quantity.");
        // A repeat of an applied request (its reply was lost): every named side already is what the request leaves. Checked before the outstanding
        // quantity, which the first run has already lowered.
        var applied=sides is {} done&&collected>=quantity&&(!done.Locker.Named||inLocker==done.Locker.After)&&(!done.Backpack.Named||inBackpack==done.Backpack.After);
        NativeDataReply Answer(long progress)=>NativeDataReply.Json(new JsonObject{["vendorId"]=engineer.Id,["progress"]=progress,["referralComplete"]=progress>=engineer.ReferralQuantity});
        if(collected>=engineer.ReferralQuantity)
        {
            // The panel offers nothing once the referral is complete, so a request that names no change is the repeat of the last one (its reply was lost).
            if(sides is not null&&!applied)throw Refused("This engineer needs no more items.");
            // An imported row already complete: the referral counts (Yi Shen) from now on.
            if(account.NativeEngineering.Counters.Get(NativeEngineerCounters.Referral(engineer.Id))<=0)
                {account.NativeEngineering.Counters.Add(NativeEngineerCounters.Referral(engineer.Id),1);Evaluate(account,Catalogue());}
            return Answer(collected);
        }
        if(applied)return Answer(collected);
        if(!CanVisit(account,engineer,row))throw Refused("An invitation and a visit to this engineer's workshop are required.");
        if(quantity>engineer.ReferralQuantity-collected)throw Refused("This is not a quantity the engineer still needs.");
        // Without a named change the ship locker goes first, then the backpack. Known limit: the repeat of a partial hand-in without one cannot be told
        // from a new one; the units still count for the referral.
        var takeLocker=sides is {} given?given.Locker.Before-given.Locker.After:Math.Min(inLocker,quantity);
        var takeBackpack=quantity-takeLocker;
        if(takeLocker>inLocker||takeBackpack>inBackpack)throw Refused("The items for this engineer are not in the inventory.");
        Take(locker,engineer.Referral,takeLocker);Take(backpack,engineer.Referral,takeBackpack);
        try{NativeOnFootLocker.Store(account,locker,backpack);}
        catch(InvalidDataException){throw Refused("The inventory after the hand-in is invalid.");}
        var total=collected+quantity;var complete=total>=engineer.ReferralQuantity;
        // The introduced engineer may be known already (another referrer, an import, another server mode): then it keeps its stage and is no news.
        var introduced=NativeEngineerInvites.FindOnFoot(engineer.Introduces);
        var news=complete&&introduced is not null&&OnFootStage(account,introduced,rows[Key(introduced.Id)] as JsonObject)=="unknown";
        if(row?["referral"] is JsonObject referral)
            referral["microresourceCollectedQuantity"]=total;
        else rows[key]=NativeEngineerInvites.OnFootRow(engineer,"invited",OnFootProgress(account,engineer),total,FirstVisit(row));
        account.NativeEngineering.OnFootEngineers=rows;
        if(complete)account.NativeEngineering.Counters.Add(NativeEngineerCounters.Referral(engineer.Id),1);
        var changes=Evaluate(account,Catalogue());
        if(news&&changes.All(change=>change.Id!=engineer.Introduces))Announce(account,[(engineer.Introduces,NativeEngineerUpdate.Invite)]); // else Evaluate told it
        return Answer(total);
    }
    /// <summary>What a body says about the plain (not mission) stack of the item on one side; not named: no such change, all zero.</summary>
    private readonly record struct HandInSide(bool Named,int Before,int After);
    /// <summary>Both sides of the request's body; null when it names no change of the item (LIVE: always so far), is empty or unreadable.</summary>
    private static (HandInSide Locker,HandInSide Backpack)? HandInSides(byte[] body,uint item)
    {
        HandInSide locker=default,backpack=default;
        if(body.Length==0)return null;
        try
        {
            NativeMicroresourceServices.Parse(body,root=>
            {
                var rows=0;
                HandInSide Side(string name)
                {
                    HandInSide change=default;
                    if(root.TryGetProperty(name,out var side))
                        NativeMicroresourceServices.Categories(side,ref rows,(_,id,after,before,entry)=>{if(id==item&&after<before&&!entry.TryGetProperty("missionId",out var _))change=new(true,before,after);});
                    return change;
                }
                locker=Side("lockerUpdateData");backpack=Side("backpackUpdateData");
            });
        }
        catch(NativeDataException){return null;} // logged by the parser
        return locker.Named||backpack.Named?(locker,backpack):null;
    }
    private static IEnumerable<(JsonArray List,JsonObject Row)> PlainRows(JsonObject lists,uint item)=>
        NativeOnFootLocker.Lists.Select(name=>lists[name]).OfType<JsonArray>()
            .SelectMany(list=>list.OfType<JsonObject>().Where(row=>NativeOnFootLocker.Id(row)==item&&NativeOnFootLocker.Mission(row)==0).Select(row=>(list,row))).ToArray();
    private static int Plain(JsonObject lists,uint item)=>PlainRows(lists,item).Sum(entry=>NativeOnFootLocker.Quantity(entry.Row));
    private static void Take(JsonObject lists,uint item,int quantity)
    {
        foreach(var (list,row) in PlainRows(lists,item))
        {
            var have=NativeOnFootLocker.Quantity(row);var take=Math.Min(have,quantity);
            if(take<=0)continue;
            quantity-=take;
            if(have==take)list.Remove(row);else row["quantity"]=have-take;
        }
    }

    /// <summary>
    /// PUT vendors/touch?vendorId&amp;touchType=firstTime (STATIC, builder 345D860): the pilot met an on-foot engineer. No reply is read. Remembered in
    /// every mode, so the engineer's row says firstVisit true and the next greeting is not the first one. Unlocks nothing.
    /// </summary>
    private static NativeDataReply TouchVendor(AccountState account,string method,IReadOnlyDictionary<string,string> query)
    {
        NativeProfileData.Verb(method,"PUT");
        if(uint.TryParse(query.GetValueOrDefault("vendorId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&NativeEngineerInvites.FindOnFoot(id) is not null)
        {
            var counters=account.NativeEngineering.Counters??=new();var visited=NativeEngineerCounters.Visited(id);
            if(counters.Get(visited)<=0)counters.Add(visited,1);
        }
        return NativeDataReply.Json(new JsonObject());
    }
    /// <summary>Marks the rows of the engineers the pilot has met (<see cref="TouchVendor"/>); a row that already says so is kept.</summary>
    private static JsonObject WithVisits(AccountState account,JsonObject rows)
    {
        foreach(var engineer in NativeEngineerInvites.OnFoot)
            if(rows[Key(engineer.Id)] is JsonObject row&&account.NativeEngineering.Counters?.Get(NativeEngineerCounters.Visited(engineer.Id))>0)row["firstVisit"]=true;
        return rows;
    }
}
