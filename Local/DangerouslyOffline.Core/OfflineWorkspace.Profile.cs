using System.Text;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

partial class OfflineWorkspace
{
    /// <summary>
    /// native/import-profile: applies a private edo-profile-import/1 bundle (testing_tools/living-world/backend/extract_profile_import.py)
    /// to one account under the configured offline commander name. Administrator only, version-checked, all-or-nothing: the bundle is
    /// validated completely before anything changes, the state before the import is backed up (no password material), and the whole
    /// change commits in one state transaction. Re-importing the same bundle with the same name is a no-op (no backup, no revision).
    /// </summary>
    public Task<JsonNode> ImportProfileAsync(string? session,string targetId,JsonObject bundle,string? commanderName,string version,bool powerplayForce=false)
    {
        var name=NativeProfileImport.ValidName(commanderName);
        var parsed=NativeProfileImport.Parse(Encoding.UTF8.GetBytes(bundle.ToJsonString()),name);
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            if(account.NativeProfile.Digest==parsed.Digest)
                return Json(new{imported=false,unchanged=true,commander=account.Commander.Public()});
            var backup=store.BackupProfile(account);
            NativeProfileImport.Apply(account,parsed,name,clock.GetUtcNow().ToUnixTimeSeconds(),powerplayForce);
            account.Commander.Revision=checked(account.Commander.Revision+1);
            // The renamed save must still serialize completely before the transaction commits.
            account.NativeSave?.ValidateCurrent(account);
            var profile=account.NativeProfile;
            return Json(new{imported=true,backup,commander=account.Commander.Public(),ranks=profile.Ranks.Count,reputationRows=account.NativeReputation.Entries.Count,
                engineers=account.NativeEngineering.Engineers.Count,crew=profile.Crew.Count,squadron=profile.Squadron is not null,
                missionCreditBoost=profile.Squadron?.MissionCreditBoost??0m});
        });
    }
    /// <summary>
    /// native/grant-credits (TEST CONVENIENCE for an owner's private world): adds <paramref name="amount"/> credits to one account.
    /// Administrator only, version-checked; 1 ≤ amount and the resulting balance ≤ the private credit bound (9,000,000,000,000).
    /// The state before the grant is backed up (inventory-backups, no password material). With a native save the balance moves
    /// through the save commit (commander credits and savegame credits stay one value; the revision advances once).
    /// </summary>
    public Task<JsonNode> GrantCreditsAsync(string? session,string targetId,long amount,string version)
    {
        TestGrants.RequireAmount(TestGrantKind.Credits,amount);
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            var target=TestGrants.AddTarget(TestGrantKind.Credits,account.Commander.Credits,amount);
            var (before,_,backup)=TestGrants.Apply(store,account,TestGrantKind.Credits,target);
            return Json(new{granted=amount,previousCredits=before,credits=account.Commander.Credits,backup,commander=account.Commander.Public()});
        });
    }
    /// <summary>
    /// native/grant-arx (TEST CONVENIENCE for an owner's private world): adds <paramref name="amount"/> ARX to one account's private
    /// ARX balance (user/arcs/balance; spent by shipyard/livery/order). Administrator only, version-checked; 1 ≤ amount and the
    /// resulting balance ≤ 1,000,000,000 (NativeArxLedger.MaximumBalance). The state before the grant is backed up (inventory-backups,
    /// no password material) and the commander revision advances once. The savegame carries no ARX, so it is not touched.
    /// </summary>
    public Task<JsonNode> GrantArxAsync(string? session,string targetId,long amount,string version)
    {
        TestGrants.RequireAmount(TestGrantKind.Arx,amount);
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            var target=TestGrants.AddTarget(TestGrantKind.Arx,account.NativeArx.TotalBalance,amount);
            var (before,_,backup)=TestGrants.Apply(store,account,TestGrantKind.Arx,target);
            return Json(new{granted=amount,previousArx=(int)before,arx=account.NativeArx.TotalBalance,backup,commander=account.Commander.Public()});
        });
    }
    /// <summary>
    /// native/powerplay (TEST CONVENIENCE for an owner's private world; docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D10): one Powerplay command for one
    /// account (end-lock, set-merits, snapshot, restore, pledge, leave; NativePowerplayPledge.Admin). Administrator only. Allowed while the commander plays,
    /// like justice-clear: the ledger is server state that every game data call reads afresh, and the client sees a change at its next
    /// commander/reputation read. The account state is backed up first (inventory-backups). A pledge needs the Powerplay pack in this process
    /// (EDO_POWERPLAY_PACK); without it only end-lock, set-merits, snapshot and restore work.
    /// </summary>
    public Task<JsonNode> PowerplayAsync(string? session,string targetId,string command,long? value)
    {
        var powerplay=NativePowerplayDigestServices.FromEnvironment(()=>clock.GetUtcNow().ToUnixTimeSeconds());
        return store.Update<JsonNode>(state=>
        {
            _=Administrator(state,session);var account=FindAccount(state,targetId);
            var backup=store.BackupPowerplay(account);
            var result=NativePowerplayPledge.Admin(account,command,value,clock.GetUtcNow().ToUnixTimeSeconds(),powerplay.Serves,NativePowerplayPolicy.Current);
            result["backup"]=backup;
            return result;
        });
    }
    /// <summary>
    /// carrier/blind-rescue (TEST, EDO_CARRIER_BLIND_ABOARD): moves one account's commander back to the rescue point of the last blind carrier jump
    /// he rode (NativeCarrierManagement.BlindRescue: system and key before the jump, current ship undocked in space at the recorded frame), for a
    /// login the client refuses after a blind jump. Administrator only; the commander must not be in the game (management op list CommanderEdits).
    /// Without a hyperspace resolver here, authored system metadata is not restored (the pack serves the system). The record is cleared.
    /// </summary>
    public Task<JsonNode> BlindRescueAsync(string? session,string targetId)
        =>store.Update<JsonNode>(state=>
        {
            _=Administrator(state,session);
            var account=FindAccount(state,targetId);
            var outcome=NativeCarrierManagement.BlindRescue(account,clock.GetUtcNow().ToUnixTimeSeconds(),null);
            if(!outcome.Done)throw new InvalidDataException("Blind rescue refused ("+outcome.Code+"): "+outcome.Message);
            return new JsonObject{["rescued"]=true,["system"]=outcome.System.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["version"]=account.Commander.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)};
        });
    /// <summary>The outbox the justice clear notifies the running client through (test seam; the process-wide one by default).</summary>
    internal NativeServerAdminMessages ServerMessages{get;init;}=NativeServerAdminMessages.Shared;
    /// <summary>
    /// native/justice-clear: clears one account's bounties, fines and open civil claims (all, or of <paramref name="factionIds"/> / by
    /// <paramref name="claimIds"/>), the queued terminal payments of what was cleared, and notoriety when <paramref name="notoriety"/> is set
    /// (<see cref="NativeJusticeClear"/>). Administrator only. Allowed while the commander is in the game (that is its purpose): it never touches
    /// credits, cargo or anything the client holds, and every game data call reloads the state. <paramref name="version"/> null skips the
    /// optimistic check (the in-world revision moves with the saves). After the commit the running client is told by ServerAdmin RPC0
    /// (<c>crimeUpdate</c>, and <c>notoriety</c> when reset); nothing changed publishes nothing.
    /// </summary>
    public async Task<JsonNode> ClearJusticeAsync(string? session,string targetId,IReadOnlyCollection<ulong>? factionIds,IReadOnlyCollection<ulong>? claimIds,
        bool notoriety,string? version)
    {
        var request=new NativeJusticeClear.Request(factionIds,claimIds,notoriety);
        var (result,user)=await store.Update(state=>
        {
            _=Administrator(state,session);
            var account=FindAccount(state,targetId);
            if(version is not null)CheckVersion(account.Commander,version);
            return (NativeJusticeClear.Apply(account,request,clock.GetUtcNow().ToUnixTimeSeconds()),account.NativeUserId);
        }).ConfigureAwait(false);
        var pushed=NativeJusticeClear.Notify(ServerMessages,user,result,"management");
        return new JsonObject
        {
            ["changed"]=result.Changed,["scope"]=request.All?"all":"selected",["bountyRows"]=result.BountyRows,["bountyValue"]=result.BountyValue,
            ["queuedFines"]=result.QueuedFines,["claims"]=result.Claims,["queuedClaimPayments"]=result.QueuedClaimPayments,
            ["notoriety"]=new JsonObject{["before"]=result.NotorietyBefore,["after"]=result.NotorietyAfter},["rowsLeft"]=result.RowsLeft,["markedWantedCleared"]=result.MarkedWantedCleared,
            ["pushed"]=pushed,["note"]=pushed>0
                ?"The running client was told (ServerAdmin crimeUpdate: it re-reads commander/ship within about 1 s). If it was not in the game, the next login serves the cleared state."
                :"Nothing was pushed (nothing changed, or the account has no native commander)."
        };
    }
    /// <summary>
    /// fill-locker (TEST CONVENIENCE for an owner's private world, offline: server and game stopped; TEST-CHEATS.md section 6): tops every on-foot
    /// microresource of the catalogue up to <paramref name=quantity/> (1..100) in one account's imported ship locker, within the POLICY locker
    /// capacity (TestGrants.FillLocker). Administrator only, version-checked. A profile backup precedes any change and the commander revision
    /// advances once; nothing to raise writes nothing.
    /// </summary>
    public Task<JsonNode> FillLockerAsync(string? session,string targetId,long quantity,string version)
    {
        NativeOnFootVendorServices.RequireFillQuantity(quantity);
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            var (before,after,backup,categories)=TestGrants.FillLocker(store,account,quantity);
            var lists=new JsonObject();
            foreach(var list in categories)
                lists[list.List]=new JsonObject{["catalogueRows"]=list.CatalogueRows,["capacity"]=list.Capacity,["unitsBefore"]=list.UnitsBefore,
                    ["unitsAfter"]=list.UnitsAfter,["rowsRaised"]=list.RowsRaised,["rowsBelowQuantity"]=list.RowsBelowQuantity};
            return (JsonNode)new JsonObject{["filled"]=backup is not null,["quantity"]=quantity,["previousUnits"]=before,["units"]=after,["backup"]=backup,
                ["locker"]=lists,["commander"]=Json(account.Commander.Public())};
        });
    }
    /// <summary>
    /// native/squadron-bank-deposit (offline, server and game stopped; CARRIER-VENDOR.md "Squadron carrier"): moves <paramref name="amount"/> of
    /// the commander's own credits into the local squadron bank (NativeSquadronBank, MP-06 minimum), which pays for a squadron carrier. Nothing is
    /// granted. Administrator only, version-checked; a profile backup precedes the change and the commander revision advances with the save commit.
    /// Refused without an imported squadron or with fewer credits than the amount.
    /// </summary>
    public Task<JsonNode> SquadronBankDepositAsync(string? session,string targetId,long amount,string version)
    {
        if(amount<=0)throw new InvalidDataException("The deposit must be at least 1 credit.");
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            var before=NativeSquadronBank.Balance(account)??throw new InvalidDataException("This commander is not in a squadron (import a profile with a squadron first).");
            var backup=store.BackupProfile(account);
            var (credits,bank)=NativeSquadronBank.Deposit(account,amount);
            return Json(new{deposited=amount,previousBank=before,bank,credits,backup,commander=account.Commander.Public()});
        });
    }
    /// <summary>
    /// native/set-carrier-name (offline, server and game stopped): sets the vanity name of the account's owned fleet carrier, for a carrier bought
    /// before the buy request's carrierName was kept. Administrator only, version-checked; the name must be 1..64 printable ASCII characters
    /// (<see cref="NativeCarrierVendor.ValidName"/>, kept exactly as given). The carrier ledger is backed up first and the commander revision advances
    /// once; the same name again is a no-op. Served hex-encoded by fleetcarrier/info|system and the buy reply like every carrier name.
    /// </summary>
    public Task<JsonNode> SetCarrierNameAsync(string? session,string targetId,string name,string version)
    {
        var valid=NativeCarrierVendor.ValidName(name)??throw new InvalidDataException("The carrier name must be 1 to "+NativeCarrierVendor.MaximumVanityName+" printable ASCII characters.");
        return store.Update<JsonNode>(state=>
        {
            var account=AdministratorTarget(state,session,targetId,version);
            var carrier=account.NativeFleetCarrier.Carrier??throw new InvalidDataException("This commander owns no fleet carrier.");
            var previous=carrier.VanityName;
            if(previous==valid)return Json(new{changed=false,carrierId=carrier.Id,callsign=carrier.Callsign,vanityName=valid,commander=account.Commander.Public()});
            var backup=store.BackupFleetCarrier(account);
            carrier.VanityName=valid;account.Commander.Revision=checked(account.Commander.Revision+1);
            return Json(new{changed=true,carrierId=carrier.Id,callsign=carrier.Callsign,previousVanityName=previous,vanityName=valid,backup,commander=account.Commander.Public()});
        });
    }
}
