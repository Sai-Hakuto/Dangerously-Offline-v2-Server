using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// One-time move of stored faction ids from the ids minted before the pack's official overlay (<see cref="FactionIndex.Legacy"/>)
/// to the ids minted with it (FACTION-IDS.md). The marker is <see cref="NativeReputationLedger.FactionIdOverlay"/>: the overlay
/// digest the account was migrated to; a different (or no) marker with a ready overlay runs the migration once, in the first
/// state transaction of the session.
/// <para>
/// Map: for every name the index knows, legacy id → current id when they differ. A legacy id that is also a current id (of any name),
/// an official reserved id or a superpower is never moved: an id the client knows officially stays where it is (ambiguous count).
/// Rows of a moved id merge into an existing row of the target id: reputation adds the stored delta (rows minted locally start at 0)
/// onto the official value (clamped, rounded to 6 decimals; met flags OR-ed, the target's lastmet/max kept, max raised to the value);
/// vouchers of one (faction, type) add value, quantity and victim kills; bounties add value (murder OR-ed); crime tallies add counts.
/// Kill/clean marks, the death record, accepted missions (giver and destination) and inbox mails are remapped; a mission board that
/// names a moved id is dropped (its offers echo ids byte-for-byte; the next board request rebuilds it).
/// </para>
/// All changes are made on copies and swapped in only when complete, so a failure leaves the account untouched.
/// </summary>
internal static class NativeFactionIdMigration
{
    internal sealed record Plan(string Marker,IReadOnlyDictionary<ulong,ulong> Map,int Ambiguous);
    internal sealed record Result(int Reputation,int Merged,int Vouchers,int Other,bool BoardDropped)
    {
        internal bool Changed=>Reputation+Vouchers+Other>0||BoardDropped;
    }

    /// <summary>The legacy → current id map of <paramref name="index"/> under the host's pins (the overlay digest is the marker).</summary>
    internal static Plan Build(FactionIndex index,PinnedStarsystems? pins)
    {
        var current=pins?.Policy(index)??new FactionIdPolicy(index,null);
        var legacy=new FactionIdPolicy(index.Legacy,pins);
        var targets=new HashSet<ulong>(index.OfficialReserved);
        var map=new Dictionary<ulong,ulong>();
        var names=index.Names.Concat(pins?.GlobalNames??[]).Distinct(StringComparer.Ordinal);
        foreach(var name in names)
        {
            var now=current.Id(name);
            if(now is not {} next)continue;
            targets.Add(next);
            if(legacy.Id(name) is {} old&&old!=next)map[old]=next;
        }
        var ambiguous=0;
        foreach(var key in map.Keys.ToArray())
            if(targets.Contains(key)||FactionIdentity.IsSuperpower(key)){map.Remove(key);ambiguous++;}
        return new(index.OfficialDigest,map,ambiguous);
    }

    /// <summary>True when the account stores at least one id the plan moves (a backup is due).</summary>
    internal static bool Touches(AccountState account,Plan plan)
    {
        bool M(ulong id)=>plan.Map.ContainsKey(id);
        var combat=account.NativeCombat;
        return account.NativeReputation.Entries.Any(row=>M(row.FactionId))
            ||combat.Vouchers.Any(row=>M(row.FactionId)||row.Victims.Any(victim=>M(victim.FactionId)))
            ||combat.Bounties.Any(row=>M(row.FactionId))||NativeShadowBroker.AllRows(account).Any(row=>M(row.FactionId))||combat.Crimes.Any(row=>M(row.VictimFactionId))
            ||combat.LastKill is {} kill&&(M(kill.VictimFactionId)||M(kill.IssuerId))||combat.PendingClean is {} clean&&M(clean.VictimFactionId)
            ||combat.Death is {} death&&(M(death.KillerFactionId)||M(death.Jurisdiction)||M(death.CriminalFactionId))||combat.LastCrime is {} crime&&M(crime.FactionId)
            ||account.NativeMissions.Active.Any(mission=>M(mission.Offer.GiverFaction)||M(mission.Offer.DestinationFaction))
            ||account.NativeMissions.Board?.Offers.Any(offer=>M(offer.GiverFaction)||M(offer.DestinationFaction))==true
            ||account.NativeMissions.Reservations?.Any(offer=>M(offer.GiverFaction)||M(offer.DestinationFaction))==true
            ||account.NativeSave?.Inbox.Any(message=>message.FactionId is {} id&&M(id))==true;
    }

    /// <summary>Applies the plan and sets the marker. The account's ledgers are replaced only after every step succeeded.</summary>
    internal static Result Apply(AccountState account,Plan plan)
    {
        ulong M(ulong id)=>plan.Map.TryGetValue(id,out var next)?next:id;
        var reputation=Clone(account.NativeReputation);var combat=Clone(account.NativeCombat);var missions=Clone(account.NativeMissions);
        int moved=0,merged=0,vouchers=0,other=0;

        // Reputation: unmoved rows are the targets; a moved row merges into its target or takes its id.
        var rows=new List<NativeReputationEntry>();var byId=new Dictionary<ulong,NativeReputationEntry>();
        foreach(var row in reputation.Entries.Where(row=>!plan.Map.ContainsKey(row.FactionId))){byId.TryAdd(row.FactionId,row);rows.Add(row);}
        foreach(var row in reputation.Entries.Where(row=>plan.Map.ContainsKey(row.FactionId)))
        {
            moved++;var target=M(row.FactionId);
            if(byId.TryGetValue(target,out var existing)){Merge(existing,row);merged++;}
            else{row.FactionId=target;byId[target]=row;rows.Add(row);}
        }
        reputation.Entries=rows;reputation.FactionIdOverlay=plan.Marker;

        // Vouchers, keyed (faction, type) as aggregated at kill time.
        var voucherRows=new List<NativeVoucher>();
        foreach(var row in combat.Vouchers)
        {
            if(plan.Map.ContainsKey(row.FactionId)||row.Victims.Any(victim=>plan.Map.ContainsKey(victim.FactionId)))vouchers++;
            row.FactionId=M(row.FactionId);
            row.Victims=MergeVictims(row.Victims.Select(victim=>{victim.FactionId=M(victim.FactionId);return victim;}));
            if(voucherRows.FirstOrDefault(value=>value.FactionId==row.FactionId&&value.Type==row.Type) is {} same)
            {
                same.Value=Math.Min(same.Value+row.Value,long.MaxValue/2);same.AxValue=Math.Min(same.AxValue+row.AxValue,same.Value);same.Quantity=Math.Min(NativeCombatServices.MaximumQuantity,same.Quantity+row.Quantity);
                same.Victims=MergeVictims(same.Victims.Concat(row.Victims));
            }
            else voucherRows.Add(row);
        }
        combat.Vouchers=voucherRows;
        var bounties=new List<NativeBounty>();
        foreach(var row in combat.Bounties)
        {
            if(plan.Map.ContainsKey(row.FactionId))other++;
            row.FactionId=M(row.FactionId);
            if(bounties.FirstOrDefault(value=>value.FactionId==row.FactionId) is {} same){same.Value=Math.Min(same.Value+row.Value,long.MaxValue/2);same.Fines=Math.Min(same.Fines+row.Fines,same.Value);same.Murder|=row.Murder;same.ShipCrime|=row.ShipCrime;same.SystemAddress??=row.SystemAddress;}
            else bounties.Add(row);
        }
        combat.Bounties=bounties;
        // The shadow identity's debts move with the same rule (one row per faction).
        if(account.NativeShadowBroker?.Identity is {} shadow)
        {
            var debts=new List<NativeBounty>();
            foreach(var row in shadow.Debts)
            {
                if(plan.Map.ContainsKey(row.FactionId))other++;
                row.FactionId=M(row.FactionId);
                if(debts.FirstOrDefault(value=>value.FactionId==row.FactionId) is {} same){same.Value=Math.Min(same.Value+row.Value,NativeStationModel.MaximumCredits);same.Fines=Math.Min(same.Fines+row.Fines,same.Value);same.Murder|=row.Murder;same.ShipCrime|=row.ShipCrime;same.SystemAddress??=row.SystemAddress;}
                else debts.Add(row);
            }
            shadow.Debts=debts;
        }
        var crimes=new List<NativeCrimeTally>();
        foreach(var row in combat.Crimes)
        {
            if(plan.Map.ContainsKey(row.VictimFactionId))other++;
            row.VictimFactionId=M(row.VictimFactionId);
            if(crimes.FirstOrDefault(value=>value.VictimFactionId==row.VictimFactionId&&value.CrimeType==row.CrimeType) is {} same)same.Count=Math.Min(same.Count+row.Count,long.MaxValue/2);
            else crimes.Add(row);
        }
        combat.Crimes=crimes;
        ulong Other(ulong id){if(plan.Map.ContainsKey(id))other++;return M(id);}
        if(combat.LastKill is {} kill){kill.VictimFactionId=Other(kill.VictimFactionId);kill.IssuerId=Other(kill.IssuerId);}
        if(combat.PendingClean is {} clean)clean.VictimFactionId=Other(clean.VictimFactionId);
        if(combat.Death is {} death){death.KillerFactionId=Other(death.KillerFactionId);death.Jurisdiction=Other(death.Jurisdiction);death.CriminalFactionId=Other(death.CriminalFactionId);}
        if(combat.LastCrime is {} crime)crime.FactionId=Other(crime.FactionId);

        foreach(var mission in missions.Active){mission.Offer.GiverFaction=Other(mission.Offer.GiverFaction);mission.Offer.DestinationFaction=Other(mission.Offer.DestinationFaction);}
        foreach(var offer in missions.Reservations??[]){offer.GiverFaction=Other(offer.GiverFaction);offer.DestinationFaction=Other(offer.DestinationFaction);}
        var boardDropped=missions.Board?.Offers.Any(offer=>plan.Map.ContainsKey(offer.GiverFaction)||plan.Map.ContainsKey(offer.DestinationFaction))==true;
        if(boardDropped)missions.Board=null;

        NativeCommanderSave? save=null;
        if(account.NativeSave is {} current&&current.Inbox.Any(message=>message.FactionId is {} id&&plan.Map.ContainsKey(id)))
        {
            save=current with{Inbox=current.Inbox.Select(message=>message.FactionId is {} id&&plan.Map.ContainsKey(id)?message with{FactionId=Other(id)}:message).ToArray()};
        }

        account.NativeReputation=reputation;account.NativeCombat=combat;account.NativeMissions=missions;
        if(save is not null)account.NativeSave=save;
        return new(moved,merged,vouchers,other,boardDropped);
    }

    private static void Merge(NativeReputationEntry target,NativeReputationEntry moved)
    {
        target.Value=Math.Clamp(Math.Round(target.Value+moved.Value,6),NativeReputationServices.Minimum,NativeReputationServices.Maximum);
        if(target.HaveMet is not null||moved.HaveMet is not null)
        {
            var a=target.HaveMet??new();var b=moved.HaveMet??new();
            target.HaveMet=UnknownMembers.Carry(target.HaveMet,UnknownMembers.Carry(moved.HaveMet,new NativeHaveMet{Hostile=a.Hostile||b.Hostile,Disliked=a.Disliked||b.Disliked,Neutral=a.Neutral||b.Neutral,
                Cordial=a.Cordial||b.Cordial,Friendly=a.Friendly||b.Friendly,Allied=a.Allied||b.Allied}));
            target.LastMet??=moved.LastMet;
            target.Max=Math.Max(target.Max??target.Value,target.Value);
        }
        else if(target.Max is {} max)target.Max=Math.Max(max,target.Value);
        target.Progression??=moved.Progression;
    }

    private static List<NativeVoucherVictim> MergeVictims(IEnumerable<NativeVoucherVictim> victims)
    {
        var output=new List<NativeVoucherVictim>();
        foreach(var victim in victims)
        {
            if(output.FirstOrDefault(value=>value.FactionId==victim.FactionId) is {} same)
            {same.Kills=Math.Min(NativeCombatServices.MaximumQuantity,same.Kills+victim.Kills);if(same.SuperpowerId==0)same.SuperpowerId=victim.SuperpowerId;}
            else if(output.Count<NativeCombatServices.MaximumVictims)output.Add(victim);
        }
        return output;
    }

    private static T Clone<T>(T value)=>JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value,Wire.Json),Wire.Json)
        ??throw new InvalidDataException("A ledger could not be copied for the faction-id migration.");

    /// <summary>
    /// The plan of <paramref name="index"/>'s overlay (<paramref name="cached"/> when it is for the same digest), or null without an
    /// overlay. Building walks every index name (well under a second on the full galaxy), so callers prepare it OUTSIDE the state
    /// transaction (the UDP mission path waits for the store only briefly).
    /// </summary>
    internal static Plan? Prepare(FactionIndex index,PinnedStarsystems? pins,Plan? cached)=>index.OfficialDigest.Length==0?null
        :cached is {} known&&known.Marker==index.OfficialDigest?known:Build(index,pins);

    /// <summary>
    /// Runs the migration for one account inside the caller's state transaction when the account was not yet migrated to the plan's
    /// overlay, or when it again stores a legacy id the plan moves (a client document cached before the switch, up to
    /// <see cref="EconomyMappers.CacheSeconds"/>, still echoes legacy ids into kills, crimes and missions). A backup of the touched
    /// ledgers is written first (<paramref name="backup"/>). Never throws: a failure is reported and leaves the account (and its marker)
    /// unchanged, so the next transaction retries.
    /// </summary>
    internal static Result? Run(AccountState account,Plan plan,Func<AccountState,string> backup)
    {
        try
        {
            var touched=Touches(account,plan);
            if(account.NativeReputation.FactionIdOverlay==plan.Marker&&!touched)return null;
            var file=touched?backup(account):null;
            var result=Apply(account,plan);
            OfflineDiagnostics.Current?.Write("info","data.authority","faction.ids.migrated",
                "Stored faction ids moved to the official overlay ids.",new Dictionary<string,string?>
                {
                    ["marker"]=plan.Marker,["mapped"]=plan.Map.Count.ToString(),["ambiguous"]=plan.Ambiguous.ToString(),["reputationRows"]=result.Reputation.ToString(),
                    ["merged"]=result.Merged.ToString(),["vouchers"]=result.Vouchers.ToString(),["other"]=result.Other.ToString(),
                    ["boardDropped"]=result.BoardDropped.ToString(),["backup"]=file
                });
            return result;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","data.authority","faction.ids.migration.failed",
                "Stored faction ids could not be migrated; the account is unchanged and the migration is retried.",exception:error);
            return null;
        }
    }
}
