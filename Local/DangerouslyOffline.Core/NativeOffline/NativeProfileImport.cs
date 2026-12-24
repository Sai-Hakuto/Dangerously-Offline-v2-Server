using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The imported official-profile progression (AccountState.NativeProfile): ranks, squadron membership with its perks, hired NPC crew.
/// Faction reputation and engineer progression are written into their own ledgers (NativeReputation, NativeEngineering). Older state
/// files load an empty ledger, which changes nothing: no ranks (0), no squadron (squadron routes stay gaps), no crew (no shares).
/// Proven rules and policy: testing_tools/living-world/backend/PROFILE-IMPORT.md.
/// </summary>
public sealed class NativeProfileLedger
{
    /// <summary>SHA-256 of the imported bundle bytes and the commander name; an identical re-import is a no-op.</summary>
    public string? Digest{get;set;}
    /// <summary>The configured offline commander name. Later save/journal imports keep it (they never restore the official name).</summary>
    public string? CommanderName{get;set;}
    public long ImportedAt{get;set;}
    public Dictionary<string,int> Ranks{get;set;}=[];
    public Dictionary<string,double> RankProgress{get;set;}=[];
    /// <summary>Unclaimed future navy ranks, measured in rank fractions. Private save state only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,double>? NavyOverflow{get;set;}
    /// <summary>Next grade already announced by each navy. A deleted inbox message stays deleted across logins.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,int>? NotifiedNavyGrades{get;set;}
    public NativeSquadronMembership? Squadron{get;set;}
    /// <summary>Inactive imported membership, including its bank. Only the active squadron grants perks or bank access.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeSquadronMembership? ParkedSquadron{get;set;}
    /// <summary>GET resources/squadron/perks as captured (definitions). Served only when no reference document is staged.</summary>
    public JsonElement? SquadronPerks{get;set;}
    public List<NativeCrewMember> Crew{get;set;}=[];
    /// <summary>Owned system hyperspace permit ids (savegame systemHyperspacePermits), in captured order. Absent in older files (none).</summary>
    public List<uint> SystemPermits{get;set;}=[];
    /// <summary>Owned region hyperspace permit ids (savegame regionHyperspacePermits): bought or granted by the server (NativePermitShop); an
    /// import never carries them (the captured lists are empty). Absent in older files (none).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<uint> RegionPermits{get=>regionPermits??=[];set=>regionPermits=value;}
    /// <summary>The stored form of <see cref="RegionPermits"/>: omitted while empty, so a state without region permits keeps its bytes.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("regionPermits"),System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<uint>? StoredRegionPermits{get=>regionPermits is {Count:>0}?regionPermits:null;set=>regionPermits=value;}
    private List<uint>? regionPermits;
    /// <summary>GET resources/permits as captured (definitions: id, hex description, system addresses). Served only when no reference document is staged.</summary>
    public JsonElement? PermitDefinitions{get;set;}
    /// <summary>The imported on-foot inventory (suits, weapons, ship locker, suit loadouts). Absent in older files (none: empty collections).</summary>
    public NativeOnFootInventory? OnFoot{get;set;}
    /// <summary>Crew lounge generations: "marketId:tier" → candidates of that tier already hired there (NativeCrewLounge). Absent in older files (none).</summary>
    public Dictionary<string,int> CrewLounge{get;set;}=[];
    /// <summary>Technology broker recipe ids the commander unlocked (PUT techbroker/trade, NativeTechBrokerServices). Absent in older files (none).</summary>
    public List<int> TechBrokerUnlocks{get;set;}=[];
    /// <summary>Module symbols those unlocks made purchasable in outfitting (NativeShipyardServices.UnlockedOffer). Absent in older files (none).</summary>
    public List<string> TechBrokerModules{get;set;}=[];
    /// <summary>The imported owned cosmetics (official commander/dlc modules) for GET commander/dlc. Absent in older files (none: empty listing).</summary>
    public NativeCosmeticInventory? Cosmetics{get;set;}
    internal bool Imported=>Digest is not null;
}
/// <summary>
/// The commander's owned livery store modules, union of every official GET commander/dlc answer (each is one filtered slice), kept verbatim,
/// plus the livery attribute classes (attribute_code -> attribute ids, from GET shipyard/livery/categories) the dlc filters need.
/// </summary>
public sealed class NativeCosmeticInventory
{
    public List<JsonElement> Modules{get;set;}=[];
    public Dictionary<string,List<ulong>> AttributeClasses{get;set;}=[];
}
/// <summary>
/// The commander's on-foot inventory from the official GET commander/savegame, kept verbatim: top-level suits, weaponRack and shipLocker,
/// the humanoid suit-loadout vessels (owner 0 in the bundle; this server's commander id at serve time) and commander.currentLoadout.
/// Host-owned: the client's save upload never carries these members.
/// </summary>
public sealed class NativeOnFootInventory
{
    public JsonElement Suits{get;set;}
    public JsonElement WeaponRack{get;set;}
    public JsonElement ShipLocker{get;set;}
    public List<JsonElement> Loadouts{get;set;}=[];
    public ulong? CurrentLoadout{get;set;}
    /// <summary>
    /// The suit backpack as the client last reported it (NativeOnFootLocker: transferbackpack, updatebackpack, downloaddata), the four ship-locker
    /// lists. Not part of the import bundle; absent in older files and before the first report (an empty backpack).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Backpack{get;set;}
    /// <summary>Replay keys of the last applied transferbackpack bodies (NativeOnFootLocker.Remember). Absent in older files (none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? TransferReplays{get;set;}
    /// <summary>
    /// Consumables the server took from the ship locker and served in the suit at a ship disembark that the client has not yet shown it holds
    /// (NativeOnFootConsumables: catalogue id as a decimal string, units). Absent in older files and when nothing is outstanding.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,int>? ConsumableGrants{get;set;}
    /// <summary>
    /// The premium stock this commander bought in the week <see cref="PremiumWeek"/> (NativeOnFootVendorServices.PremiumKey), as "market:item name":
    /// those rows are served sold out. Absent in older files and before the first purchase; an older server ignores both members.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PremiumBought{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? PremiumWeek{get;set;}
}
/// <summary>Synthetic squadron identity plus the captured route documents (identity fields are placeholders filled at serve time).</summary>
public sealed class NativeSquadronMembership
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalFounder{get;set;}
    public uint Id{get;set;}
    public string Name{get;set;}="";
    public string Tag{get;set;}="";
    /// <summary>Σ missionRewardBoost (rewardType credits, unconditioned) of the squadron's primary and secondary perk, from the catalogue.</summary>
    public decimal MissionCreditBoost{get;set;}
    public Dictionary<string,JsonElement> Documents{get;set;}=[];
    /// <summary>
    /// The local squadron bank's credit balance (MP-06 minimum, NativeSquadronBank): null until the first local change, meaning the imported
    /// bank/state general credit account's balance. Absent in older files (null). A different re-import replaces the membership and so this value.
    /// </summary>
    public long? BankCredits{get;set;}
    /// <summary>
    /// A squadron bank transfer queued by the chat command (/squadron deposit|withdraw, NativeSquadronBank.Queue), signed: positive = the
    /// commander's credits into the bank, negative = back out. Applied at the next main-menu dispatch (NativeSquadronBank.ApplyPending); 0 = none.
    /// Absent in older files (0).
    /// </summary>
    public long PendingBankTransfer{get;set;}
}
/// <summary>One hired NPC crew member: its share of income (<see cref="Wages"/>), the running wage total and role; the captured
/// savegame row is kept verbatim (without commander_id) for the savegame and npccrew projections.</summary>
public sealed class NativeCrewMember
{
    public ulong Id{get;set;}
    public string Name{get;set;}="";
    public decimal Wages{get;set;}
    public long TotalWages{get;set;}
    public string Role{get;set;}="";
    public JsonElement Document{get;set;}
    /// <summary>INFERRED (one sample): a hired member with role None was not paid; Active, ActiveInFighter and OnShoreLeave members were.</summary>
    internal bool Paid=>Role!="None";
}

/// <summary>An imported Powerplay pledge (official commander/reputation header members).</summary>
internal sealed record NativeImportedPledge(uint PowerId,long JoinTime,long TotalMerits);

/// <summary>A validated bundle, ready to apply. Nothing is applied unless every part validated.</summary>
internal sealed record NativeProfileBundle(Dictionary<string,int> Ranks,Dictionary<string,double> RankProgress,List<NativeReputationEntry> Reputation,
    List<NativeEngineerProgress> Engineers,List<NativeCrewMember> Crew,NativeSquadronMembership? Squadron,JsonElement? Perks,List<uint> SystemPermits,JsonElement? PermitDefinitions,NativeOnFootInventory? OnFoot,NativeCosmeticInventory? Cosmetics,string Digest,
    JsonObject? OnFootEngineers=null)
{
    /// <summary>The commander's own official bookmarks (GET bookmarks); null in older bundles (the account's bookmarks are kept).</summary>
    internal List<NativeBookmark>? Bookmarks{get;init;}
    /// <summary>The Powerplay pledge (commander/reputation powerId, powerJoinTime, totalMerits); null = the member is absent (older bundles: the
    /// account's pledge is kept). <see cref="NativeImportedPledge.PowerId"/> 0 = the bundle says "not pledged".</summary>
    internal NativeImportedPledge? Powerplay{get;init;}
}

internal static class NativeProfileImport
{
    internal const string Format="edo-profile-import/1",DefaultCommanderName="Offline Pilot";
    internal const string CommanderPlaceholder="$COMMANDER$",CommanderHexPlaceholder="$COMMANDER_HEX$";
    internal const int MaximumCosmetics=4096,MaximumBundle=4<<20,MaximumDocument=1<<20,MaximumCrew=16,MaximumPermits=4096,MaximumLoadouts=64,MaximumInventory=4096;
    /// <summary>Suit loadout vessel ids live far above ship ids (captured 4293000000 + n); ship ids never reach this range.</summary>
    internal const ulong MinimumLoadoutId=4_290_000_000;
    internal static readonly string[] RankNames=["combat","trade","explore","crime","service","empire","federation","power","cqc","soldier","exobiologist","builder","learner"];
    /// <summary>Captured key order of commander/reputation rankProgress.</summary>
    internal static readonly string[] ProgressOrder=["combat","trade","explore","cqc","federation","empire","power","crime","service","soldier","exobiologist","builder","learner"];
    internal static readonly string[] SquadronDocuments=["memberInfo","memberList","managementInfo","bankState","newsList","newsFeats"];
    private static readonly string[] Roles=["Active","ActiveInFighter","OnShoreLeave","None"];
    private static readonly string[] Bands=["hostile","disliked","neutral","cordial","friendly","allied"];
    /// <summary>Identity members the server fills with its own commander id (the bundle carries 0).</summary>
    private static readonly HashSet<string> IdentityKeys=new(StringComparer.Ordinal){"ownerId","member_id","cmdr_id","user_id","commander_id","responsibleCmdrId"};

    internal static string ValidName(string? name)
    {
        var value=(name??DefaultCommanderName).Trim();
        if(value.Length is <3 or >32||value.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is ' ' or '-' or '_' or '.'))||value.Contains("  ",StringComparison.Ordinal))
            throw new InvalidDataException("The offline commander name must be 3-32 ASCII letters, digits, single spaces, '-', '_' or '.'.");
        return value;
    }

    /// <summary>Validates the whole bundle (all-or-nothing). Throws InvalidDataException on any defect.</summary>
    internal static NativeProfileBundle Parse(byte[] content,string commanderName)
    {
        if(content.Length is 0 or >MaximumBundle)throw new InvalidDataException("The profile import bundle is empty or exceeds its bound.");
        try
        {
            using var document=JsonDocument.Parse(content,new JsonDocumentOptions{MaxDepth=48});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format)
                throw new InvalidDataException($"The profile import bundle is not {Format}.");
            var ranks=new Dictionary<string,int>(StringComparer.Ordinal);
            foreach(var item in Object(root,"ranks").EnumerateObject())
            {
                if(!RankNames.Contains(item.Name)||!item.Value.TryGetInt32(out var rank)||rank is <0 or >20||!ranks.TryAdd(item.Name,rank))
                    throw new InvalidDataException("Invalid imported rank.");
            }
            var progress=new Dictionary<string,double>(StringComparer.Ordinal);
            foreach(var item in Object(root,"rankProgress").EnumerateObject())
            {
                var value=item.Value.ValueKind==JsonValueKind.Number?item.Value.GetDouble():double.NaN;
                if(!RankNames.Contains(item.Name)||!double.IsFinite(value)||value is <0 or >1||!progress.TryAdd(item.Name,value))
                    throw new InvalidDataException("Invalid imported rank progress.");
            }
            var reputation=Reputation(Array(root,"reputation"));
            var engineers=NativeEngineeringPolicy.ParseSeed(Object(root,"engineers")).Values.OrderBy(value=>value.Id).ToList();
            // The captured onfootengineers rows, verbatim: the progression snapshot is a full replacement and must keep them.
            var onFootEngineers=NativeEngineeringPolicy.ParseOnFoot(Object(root,"engineers"));
            var crew=Crew(Array(root,"crew"));
            JsonElement? perks=null;
            if(root.TryGetProperty("squadronPerks",out var perkDocument)&&perkDocument.ValueKind!=JsonValueKind.Null)
            {
                if(perkDocument.ValueKind!=JsonValueKind.Object||perkDocument.GetRawText().Length>MaximumDocument||!perkDocument.TryGetProperty("perks",out var list)
                    ||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength() is 0 or >256
                    ||list.EnumerateArray().Any(perk=>perk.ValueKind!=JsonValueKind.Object||!perk.TryGetProperty("id",out var id)||id.ValueKind!=JsonValueKind.String
                        ||!perk.TryGetProperty("perkEffects",out var effects)||effects.ValueKind!=JsonValueKind.Array))
                    throw new InvalidDataException("Invalid imported squadron perk catalogue.");
                perks=perkDocument.Clone();
            }
            NativeSquadronMembership? squadron=null;
            if(root.TryGetProperty("squadron",out var squadronElement)&&squadronElement.ValueKind!=JsonValueKind.Null)
                squadron=Squadron(squadronElement,perks);
            var (permits,definitions)=Permits(root);
            var onFoot=root.TryGetProperty("onFoot",out var onFootElement)&&onFootElement.ValueKind!=JsonValueKind.Null?OnFoot(onFootElement):null;
            var cosmetics=root.TryGetProperty("cosmetics",out var cosmeticElement)&&cosmeticElement.ValueKind!=JsonValueKind.Null?Cosmetics(cosmeticElement):null;
            var name=ValidName(commanderName);
            var digest=Convert.ToHexStringLower(SHA256.HashData([..content,0,..Encoding.UTF8.GetBytes(name)]));
            var bookmarks=root.TryGetProperty("bookmarks",out var bookmarkElement)&&bookmarkElement.ValueKind!=JsonValueKind.Null?Bookmarks(bookmarkElement):null;
            return new(ranks,progress,reputation,engineers,crew,squadron,perks,permits,definitions,onFoot,cosmetics,digest,onFootEngineers){Bookmarks=bookmarks,Powerplay=Pledge(root)};
        }
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Invalid profile import bundle: "+error.Message,error);
        }
    }

    /// <summary>Applies a validated bundle to the account inside the caller's store transaction. The engineer ledger's pins are kept.</summary>
    /// <param name="forcePowerplay">The operator's override (§0 D4): the bundle's pledge replaces an in-game pledge, leave or defect made after the last import.</param>
    internal static void Apply(AccountState account,NativeProfileBundle bundle,string commanderName,long now,bool forcePowerplay=false)
    {
        var name=ValidName(commanderName);
        var lastImport=account.NativeProfile?.ImportedAt??0;
        account.NativeReputation.Entries=bundle.Reputation.Select(Copy).ToList();
        account.NativeEngineering.Engineers=bundle.Engineers.Select(value=>value.Copy()).ToList();
        account.NativeEngineering.OnFootEngineers=bundle.OnFootEngineers?.DeepClone().AsObject();
        var previous=account.NativeProfile;
        // The on-foot inventory: the bundle's, keeping the held backpack and active mission items; without bundle on-foot data the held one (NativeOnFootLocker).
        var onFoot=NativeOnFootLocker.Imported(account,bundle.OnFoot);
        account.NativeProfile=UnknownMembers.Carry(previous,new NativeProfileLedger
        {
            // Lounge generations and test unlocks are host state, not part of the official profile: an import keeps them.
            CrewLounge=previous.CrewLounge,TechBrokerUnlocks=previous.TechBrokerUnlocks,TechBrokerModules=previous.TechBrokerModules,
            NotifiedNavyGrades=previous.NotifiedNavyGrades,
            Digest=bundle.Digest,CommanderName=name,ImportedAt=now,Ranks=new(bundle.Ranks),RankProgress=new(bundle.RankProgress),
            // The local squadron bank (MP-06 minimum) is host state: a re-import of the same squadron keeps it (else a re-import would undo a
            // squadron carrier's payment). Another squadron starts from its imported balance; a squadron carrier stays its buyer squadron's.
            // A profile refresh must neither unpark an imported bank nor replace a locally founded squadron.
            Squadron=previous.Squadron is {LocalFounder:true}||previous.ParkedSquadron is not null
                ?previous.Squadron:bundle.Squadron is {} squadron?KeepBank(previous.Squadron,squadron):null,
            ParkedSquadron=previous.ParkedSquadron,
            SquadronPerks=bundle.Perks,Crew=bundle.Crew,
            SystemPermits=[..bundle.SystemPermits],PermitDefinitions=bundle.PermitDefinitions,OnFoot=onFoot,Cosmetics=bundle.Cosmetics
        });
        if(bundle.Bookmarks is {} bookmarks)account.NativeBookmarks=bookmarks.Select(value=>value with{}).ToList();
        // The pledge: the same power keeps its turn's assignments, merits this and last turn, its rank high-water mark (the rank never
        // drops on a re-import) and its claimed care packages; another power (or none) starts a fresh ledger.
        if(bundle.Powerplay is {} pledge)ApplyPledge(account,pledge,lastImport,forcePowerplay,now);
        Rename(account,name);
    }

    /// <summary>
    /// The bundle's pledge (§0 D4). An in-game pledge, leave or defect made after the last import wins (the ledger is kept, logged) unless the operator
    /// forces the bundle. Otherwise: the same power keeps its turn's assignments, merits this and last turn, its rank high-water mark (the rank never
    /// drops on a re-import) and its claimed care packages; another power (or none) starts a fresh ledger. Either way every S1 member the bundle does not
    /// own is carried: the cooldown and lock, quotas, the data cap, probation (same power) and the collect ledger (same power); the pledge counter moves on
    /// for another power, so cargo collected under the old one never counts. NextId never decreases.
    /// </summary>
    private static void ApplyPledge(AccountState account,NativeImportedPledge pledge,long lastImport,bool force,long now)
    {
        var held=account.NativePowerplay??new();
        if(held.InGameChangeAt>0&&held.InGameChangeAt>=lastImport)
        {
            if(!force)
            {
                // The kept change stays newer than this import too, so a retried import of the same stale bundle keeps it as well.
                held.InGameChangeAt=Math.Max(held.InGameChangeAt,now);
                OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.import.kept","The in-game Powerplay change is newer than the bundle; the pledge was kept.",
                    new Dictionary<string,string?>{["powerId"]=held.PowerId.ToString(CultureInfo.InvariantCulture)});
                return;
            }
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.import.overrode","The operator forced the bundle's pledge over a newer in-game change.",
                new Dictionary<string,string?>{["powerId"]=pledge.PowerId.ToString(CultureInfo.InvariantCulture)});
        }
        var same=pledge.PowerId!=0&&pledge.PowerId==held.PowerId;
        var next=pledge.PowerId==0?new NativePowerplayLedger():same
            ?UnknownMembers.Carry(held,new NativePowerplayLedger{PowerId=pledge.PowerId,JoinTime=pledge.JoinTime,TotalMerits=pledge.TotalMerits,MeritsThisTurn=held.MeritsThisTurn,
                MeritsLastTurn=held.MeritsLastTurn,PeakMerits=held.RankMerits,Turn=held.Turn,Assignments=held.Assignments,Race=held.Race,
                ClaimedPackages=held.ClaimedPackages,PendingPackages=held.PendingPackages,KillMerits=held.KillMerits,ProbationAssignmentsLeft=held.ProbationAssignmentsLeft,Collected=held.Collected??[]})
            :new(){PowerId=pledge.PowerId,JoinTime=pledge.JoinTime,TotalMerits=pledge.TotalMerits};
        next.NextId=held.NextId;next.Pledges=same?held.Pledges:held.Pledges+1;
        next.CooldownUntil=held.CooldownUntil;next.LeftPowerId=held.LeftPowerId;next.LeftTime=held.LeftTime;
        next.CommodityQuotaUsed=held.CommodityQuotaUsed;next.CommodityQuotaWindow=held.CommodityQuotaWindow;
        next.ResourceQuotaUsed=held.ResourceQuotaUsed;next.ResourceQuotaWindow=held.ResourceQuotaWindow;
        next.DataHandIns=held.DataHandIns;next.DataHandInTurn=held.DataHandInTurn;
        account.NativePowerplay=next;
    }

    /// <summary>The configured offline commander name wherever this server emits a commander name (user document, savegame).</summary>
    internal static void Rename(AccountState account,string name)
    {
        account.Commander.Name=name;account.DisplayName=name;
        if(account.NativeSave is {} save&&save.Profile.Name!=name)account.NativeSave=save with{Profile=save.Profile with{Name=name}};
    }

    /// <summary>Keeps the imported commander name after a later native-save or journal import (they carry their own name).</summary>
    internal static void KeepName(AccountState account)
    {
        if(account.NativeProfile.CommanderName is {} name)Rename(account,name);
    }

    internal static int Rank(AccountState account,string name)=>account.NativeProfile.Ranks.GetValueOrDefault(name);

    // ---------------- economy ----------------

    /// <summary>A crew member's wage for one payment.</summary>
    internal sealed record Wage(NativeCrewMember Member,long Amount);
    /// <summary>The credited amount of an income or payment and the crew wages taken from it.</summary>
    internal sealed record Settlement(long Credited,IReadOnlyList<Wage> Wages);

    /// <summary>
    /// Mission turn-in credits. PROVEN (balance probes, MISSIONS.md): the commander's balance moves by creditDelta × (1 + missionRewardBoost)
    /// × (1 − Σ crew shares) for a gain and by −creditDelta × (1 + boost) for a donation (no crew share). POLICY: the boosted gross is
    /// truncated, then each wage is truncated (the voucher rule), credited = gross − Σ wages. creditDelta itself stays the base value.
    /// </summary>
    internal static Settlement Mission(AccountState account,long credits)
    {
        var boost=MissionBoost(account,"credits");
        if(credits==0)return new(0,[]);
        var gross=decimal.Truncate(Math.Abs(credits)*(1m+boost));
        if(gross>long.MaxValue/2)throw new OverflowException("Mission credits exceed the private bound.");
        if(credits<0)return new(-(long)gross,[]);
        return Shares(account,(long)gross);
    }
    /// <summary>
    /// Voucher redemption. PROVEN (5 samples, development/settlement/bounty, one and two crew): wage = floor(share × value) per paid crew
    /// member, earnings = total = value − Σ wages. No squadron factor: the voucher/bond perk effects are Wing-conditioned (solo here).
    /// </summary>
    internal static Settlement Voucher(AccountState account,long value)=>value<=0?new(value,[]):Shares(account,value);
    private static Settlement Shares(AccountState account,long gross)
    {
        var wages=account.NativeProfile.Crew.Where(member=>member.Paid).Select(member=>new Wage(member,(long)decimal.Truncate(gross*member.Wages))).ToList();
        return new(gross-wages.Sum(wage=>wage.Amount),wages);
    }
    /// <summary>Adds the wages to the members' running totals (the voucher reply's crew &lt;total&gt;). Call after the credits committed.</summary>
    internal static void Pay(AccountState account,Settlement settlement)
    {
        foreach(var wage in settlement.Wages)wage.Member.TotalWages=checked(wage.Member.TotalWages+wage.Amount);
        // Wallet: the income row of the capture is the gross; the wages are a separate expense row (TerminalConcept CONCEPT.md 9.1).
        var wages=settlement.Wages.Aggregate(0L,(sum,wage)=>NativeWallet.Saturate(sum,wage.Amount));
        if(wages>0)NativeWallet.Record(account,-wages,NativeWallet.Other,"crew.wages","Жалованье экипажа");
    }

    // ---------------- projections ----------------

    /// <summary>The imported membership, keeping the previous local bank balance when it is the same squadron (by id).</summary>
    internal static NativeSquadronMembership KeepBank(NativeSquadronMembership? previous,NativeSquadronMembership imported)
    {
        if(previous is {} same&&same.Id==imported.Id){imported.BankCredits=same.BankCredits;imported.PendingBankTransfer=same.PendingBankTransfer;}
        return imported;
    }

    internal static string Hex(string text)=>Convert.ToHexStringLower(Encoding.UTF8.GetBytes(text));

    /// <summary>A stored document with the identity placeholders filled: this server's commander id and the configured name.</summary>
    internal static JsonNode Identity(JsonElement document,AccountState account)
    {
        var node=JsonNode.Parse(document.GetRawText())!;
        var name=account.NativeProfile.CommanderName??account.Commander.Name;
        Fill(node,account.NativeUserId,name,Hex(name),0);
        return node;
    }
    private static void Fill(JsonNode? node,uint id,string name,string hex,int depth)
    {
        if(depth>48)throw new InvalidDataException("Imported document is nested too deeply.");
        switch(node)
        {
            case JsonObject value:
                foreach(var (key,member) in value.ToArray())
                {
                    if(IdentityKeys.Contains(key)&&member is JsonValue number&&number.GetValueKind()==JsonValueKind.Number)value[key]=id;
                    else if(member is JsonValue text&&text.GetValueKind()==JsonValueKind.String)
                    {
                        var s=text.GetValue<string>();
                        if(s==CommanderPlaceholder)value[key]=name;else if(s==CommanderHexPlaceholder)value[key]=hex;
                    }
                    else Fill(member,id,name,hex,depth+1);
                }
                break;
            case JsonArray array:
                for(var i=0;i<array.Count;i++)
                {
                    if(array[i] is JsonValue text&&text.GetValueKind()==JsonValueKind.String)
                    {
                        var s=text.GetValue<string>();
                        if(s==CommanderPlaceholder)array[i]=name;else if(s==CommanderHexPlaceholder)array[i]=hex;
                    }
                    else Fill(array[i],id,name,hex,depth+1);
                }
                break;
        }
    }

    /// <summary>The captured crew row with this server's commander id, the current role and the running wage total.</summary>
    internal static JsonObject CrewRow(NativeCrewMember member,AccountState account)
    {
        var row=JsonNode.Parse(member.Document.GetRawText())!.AsObject();
        var result=new JsonObject();
        foreach(var (key,value) in row)
        {
            result[key]=key switch{"role"=>member.Role,"totalWages"=>member.TotalWages,_=>value?.DeepClone()};
            // Captured order: commander_id follows gender.
            if(key=="gender")result["commander_id"]=account.NativeUserId;
        }
        if(!result.ContainsKey("commander_id"))result["commander_id"]=account.NativeUserId;
        return result;
    }
    internal static JsonArray CrewRows(AccountState account)=>new(account.NativeProfile.Crew.Select(member=>(JsonNode?)CrewRow(member,account)).ToArray());

    /// <summary>
    /// Savegame members the imported profile owns (absent without an import): commander.rank (captured savegame shape, the 13 ranks),
    /// commander.currentCrew (the hired crew rows), commander.squadronId (the synthetic id; the captured save carries the member's
    /// squadron id) and the top-level systemHyperspacePermits (owned permit ids; the client's save upload never carries them).
    /// </summary>
    private static JsonObject RankObject(NativeProfileLedger profile)=>
        new(RankNames.Select(name=>KeyValuePair.Create(name,(JsonNode?)JsonValue.Create(profile.Ranks.GetValueOrDefault(name)))));
    internal static string Compose(string document,AccountState account)
    {
        var profile=account.NativeProfile;
        if(!profile.Imported)
        {
            // Without an imported profile only host-owned parts are composed: crew hired in a lounge (NativeCrewLounge) and ranks earned by
            // NativeRanks (the captured 13-rank shape; absent until a first gain, so the save keeps its empty rank object).
            // Starter equipment is local. It uses the same inventory wire format without opting into imported ranks or progress.
            var outfit=NativeOnFootLocker.Equipment(account);
            var missing=outfit is null?NativeOnFootLocker.Served(account):null;
            // Rank-granted permits (NativeRankRewards) replace the save's empty systemHyperspacePermits, as for an import.
            if(profile.Squadron is null&&profile.Crew.Count==0&&profile.Ranks.Count==0&&profile.OnFoot is null&&missing is null&&profile.SystemPermits.Count==0&&profile.RegionPermits.Count==0)return document;
            var hired=JsonNode.Parse(document)!.AsObject();var own=hired["commander"]!.AsObject();
            if(profile.Squadron is {} local)own["squadronId"]=local.Id;
            if(profile.Crew.Count>0)own["currentCrew"]=CrewRows(account);
            if(profile.Ranks.Count>0)own["rank"]=RankObject(profile);
            if(profile.SystemPermits.Count>0)hired["systemHyperspacePermits"]=Permits(profile);
            if(profile.RegionPermits.Count>0)hired["regionHyperspacePermits"]=RegionPermits(profile);
            if(outfit is not null)ComposeOnFoot(hired,own,outfit,account);
            else if(missing is not null)hired["shipLocker"]=missing;
            else if(profile.OnFoot is {} held&&held.ShipLocker.ValueKind==JsonValueKind.Object)hired["shipLocker"]=JsonNode.Parse(held.ShipLocker.GetRawText());
            return hired.ToJsonString();
        }
        var root=JsonNode.Parse(document)!.AsObject();var commander=root["commander"]!.AsObject();
        commander["rank"]=RankObject(profile);
        commander["currentCrew"]=CrewRows(account);
        if(profile.Squadron is {} squadron)commander["squadronId"]=squadron.Id;
        root["systemHyperspacePermits"]=Permits(profile);
        if(profile.RegionPermits.Count>0)root["regionHyperspacePermits"]=RegionPermits(profile);
        if(profile.OnFoot is {} onFoot)ComposeOnFoot(root,commander,onFoot,account);
        else if(NativeOnFootLocker.Served(account) is {} served)root["shipLocker"]=served;
        return root.ToJsonString();
    }

    private static JsonArray Permits(NativeProfileLedger profile)=>new(profile.SystemPermits.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray());
    private static JsonArray RegionPermits(NativeProfileLedger profile)=>new(profile.RegionPermits.Select(id=>(JsonNode?)JsonValue.Create(id)).ToArray());

    /// <summary>
    /// The on-foot members (PROVEN shapes: the official savegame): top-level suits, weaponRack and shipLocker verbatim; each suit loadout
    /// appended to vessels after the ships (captured order) with this commander as owner; commander.currentLoadout = the loadout the
    /// commander wears on foot (vessel/disembark) when it is an imported one, else the imported current loadout.
    /// POLICY: the loadouts travel with the commander, so their location, lastMarketId and lastSystemAddress follow the current ship
    /// (the captured values name the official station). A loadout whose id is already a vessel id is not emitted.
    /// </summary>
    private static void ComposeOnFoot(JsonObject root,JsonObject commander,NativeOnFootInventory onFoot,AccountState account)
    {
        root["suits"]=JsonNode.Parse(onFoot.Suits.GetRawText());
        foreach(var suit in root["suits"]!.AsArray().OfType<JsonObject>())
            NativeOnFootVendorServices.PresentFlightClothing(suit);
        root["weaponRack"]=JsonNode.Parse(onFoot.WeaponRack.GetRawText());
        var vessels=root["vessels"]!.AsArray();
        var ids=vessels.Select(node=>node!["id"]!.GetValue<ulong>()).ToHashSet();
        var current=commander["currentVesselId"]?.GetValue<ulong>();
        var ship=vessels.FirstOrDefault(node=>node!["id"]!.GetValue<ulong>()==current)?.AsObject();
        var owner=commander["id"]!.GetValue<ulong>();var system=commander["currentSystem"]?.GetValue<ulong>();
        var emitted=new List<ulong>();
        foreach(var loadout in onFoot.Loadouts)
        {
            var node=Loadout(loadout,owner,ship,system);
            var id=node["id"]!.GetValue<ulong>();
            if(!ids.Add(id))continue;
            vessels.Add(node);emitted.Add(id);
        }
        var wearing=account.NativeSave?.OnFoot?.LoadoutId;
        var selected=wearing is {} worn&&emitted.Contains(worn)?worn:onFoot.CurrentLoadout is {} chosen&&emitted.Contains(chosen)?chosen:(ulong?)null;
        var suitCarries=false;
        if(selected is {} value)
        {
            commander["currentLoadout"]=value;
            // On foot (a relog at a settlement): the worn suit carries the stored backpack's mission items, as the disembark reply does (NativeOnFootLocker.ServedBackpack).
            if(wearing==value&&vessels.OfType<JsonObject>().FirstOrDefault(node=>node["id"]?.GetValue<ulong>()==value) is {} suit)
                suitCarries=NativeOnFootLocker.AttachBackpack(account,suit,"savegame");
        }
        // The ship locker last: a contact item the worn suit of this response does not carry is served there (NativeOnFootLocker.Served).
        root["shipLocker"]=(JsonNode?)NativeOnFootLocker.Served(account,suitCarries)??JsonNode.Parse(onFoot.ShipLocker.GetRawText());
        // EVIDENCE: relog after Apex resumes on foot at the destination, with the suit as current vessel
        // and the left-behind ship as parent. Do not move that ship to make the commander appear here.
        if(account.NativeSave is {} save&&save.OnFoot is {MarketId:{} market} foot&&wearing is {} suitId&&emitted.Contains(suitId))
        {
            var frame=foot.MarketFrame??new(save.Profile.CurrentSystem,new(0,0,0),new(0,0,0),false);
            var place=NativeCombatServices.Location(save,frame,new(market),false);
            foreach(var node in vessels.OfType<JsonObject>().Where(node=>emitted.Contains(node["id"]!.GetValue<ulong>())))
            {node["location"]=place.DeepClone();node["lastMarketId"]=market;node["lastSystemAddress"]=save.Profile.CurrentSystem;}
            commander["parentVesselId"]=save.Snapshot.CurrentVesselId;
            commander["currentVesselId"]=suitId;commander["currentMarket"]=market;commander["docked"]=true;
        }
    }
    /// <summary>
    /// A server-side change of the on-foot inventory (vendor trades, upgrades, loadout edits) through the same checks as an import, before it is
    /// assigned: the returned inventory is the validated copy.
    /// </summary>
    internal static NativeOnFootInventory ValidateOnFoot(JsonArray suits,JsonArray rack,JsonObject locker,IEnumerable<JsonObject> loadouts,ulong? current)
    {
        var root=new JsonObject{["suits"]=suits.DeepClone(),["weaponRack"]=rack.DeepClone(),["shipLocker"]=locker.DeepClone(),
            ["loadouts"]=new JsonArray(loadouts.Select(loadout=>(JsonNode?)loadout.DeepClone()).ToArray()),["currentLoadout"]=current};
        return OnFoot(JsonSerializer.SerializeToElement(root,CoreJsonContext.Default.JsonNode));
    }
    private static JsonObject Loadout(JsonElement loadout,ulong owner,JsonObject? ship,ulong? system)
    {
        var node=JsonNode.Parse(loadout.GetRawText())!.AsObject();
        node["owner"]=owner;
        if(ship?["location"] is JsonObject location)
        {
            node["location"]=location.DeepClone();
            if(location["type"]?.GetValue<string>()=="market"&&location["market"] is JsonValue market)node["lastMarketId"]=market.DeepClone();
            else node.Remove("lastMarketId");
        }
        if(system is {} address&&node.ContainsKey("lastSystemAddress"))node["lastSystemAddress"]=address;
        return node;
    }

    /// <summary>
    /// The imported suit loadout the client names on vessel/disembark, or null (the caller answers its default suit). Captured: the
    /// disembark currentLoadout is the savegame loadout vessel without lastMarketId, located at the disembark position.
    /// </summary>
    internal static JsonObject? DisembarkLoadout(AccountState account,ulong id,ulong owner,JsonObject location,ulong system,uint environment)
    {
        if(account.NativeProfile.OnFoot is not {} onFoot)return null;
        foreach(var loadout in onFoot.Loadouts)
        {
            if(loadout.GetProperty("id").GetUInt64()!=id)continue;
            var node=JsonNode.Parse(loadout.GetRawText())!.AsObject();
            node["owner"]=owner;node.Remove("lastMarketId");node["location"]=location;
            if(node.ContainsKey("lastSystemAddress"))node["lastSystemAddress"]=system;
            if(node["humanoid"] is JsonObject humanoid&&humanoid.ContainsKey("environmentType"))humanoid["environmentType"]=environment;
            return node;
        }
        return null;
    }

    // ---------------- validation helpers ----------------

    private static JsonElement Object(JsonElement root,string name)=>root.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Object
        ?value:throw new InvalidDataException("Missing imported object: "+name);
    private static JsonElement Array(JsonElement root,string name)=>root.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Array
        ?value:throw new InvalidDataException("Missing imported array: "+name);

    /// <summary>
    /// Optional members (older bundles have neither): systemHyperspacePermits, the owned permit ids of GET commander/savegame (u16, unique,
    /// captured order kept), and permitDefinitions, the GET resources/permits document (reference-library rules). With definitions,
    /// every owned id must be defined.
    /// </summary>
    private static (List<uint> Permits,JsonElement? Definitions) Permits(JsonElement root)
    {
        var permits=new List<uint>();
        if(root.TryGetProperty("systemHyperspacePermits",out var owned)&&owned.ValueKind!=JsonValueKind.Null)
        {
            if(owned.ValueKind!=JsonValueKind.Array||owned.GetArrayLength()>MaximumPermits)throw new InvalidDataException("Invalid imported system permits.");
            foreach(var item in owned.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.Number||!item.TryGetUInt32(out var id)||id>ushort.MaxValue||permits.Contains(id))
                    throw new InvalidDataException("Invalid imported system permit id.");
                permits.Add(id);
            }
        }
        JsonElement? definitions=null;
        if(root.TryGetProperty("permitDefinitions",out var catalogue)&&catalogue.ValueKind!=JsonValueKind.Null)
        {
            if(catalogue.ValueKind!=JsonValueKind.Object||catalogue.GetRawText().Length>MaximumDocument)
                throw new InvalidDataException("Invalid imported permit catalogue.");
            NativeReferenceLibrary.ValidatePermits(catalogue);
            var defined=catalogue.GetProperty("permits");
            if(permits.Any(id=>!defined.TryGetProperty(id.ToString(CultureInfo.InvariantCulture),out _)))
                throw new InvalidDataException("An imported system permit is not in the imported permit catalogue.");
            definitions=catalogue.Clone();
        }
        return (permits,definitions);
    }

    /// <summary>
    /// The optional on-foot inventory. Shapes are checked (suits and weaponRack arrays of objects, shipLocker exactly the four captured
    /// arrays of objects, loadouts humanoid vessels with unique ids in the loadout range and owner 0, the current loadout one of them);
    /// module contents are game data and stay verbatim.
    /// </summary>
    private static NativeOnFootInventory OnFoot(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object||value.GetRawText().Length>MaximumDocument
            ||value.EnumerateObject().Any(member=>member.Name is not("suits" or "weaponRack" or "shipLocker" or "loadouts" or "currentLoadout")))
            throw new InvalidDataException("Invalid imported on-foot inventory.");
        static bool Objects(JsonElement list)=>list.ValueKind==JsonValueKind.Array&&list.GetArrayLength()<=MaximumInventory
            &&list.EnumerateArray().All(item=>item.ValueKind==JsonValueKind.Object);
        var suits=Array(value,"suits");var rack=Array(value,"weaponRack");
        if(!Objects(suits)||!Objects(rack))throw new InvalidDataException("Invalid imported suits or weapons.");
        var locker=Object(value,"shipLocker");
        string[] lockerLists=["components","consumables","datas","items"];
        if(!locker.EnumerateObject().Select(member=>member.Name).Order(StringComparer.Ordinal).SequenceEqual(lockerLists)
            ||lockerLists.Any(name=>!Objects(locker.GetProperty(name))))
            throw new InvalidDataException("Invalid imported ship locker.");
        var loadouts=new List<JsonElement>();var ids=new HashSet<ulong>();
        foreach(var loadout in Array(value,"loadouts").EnumerateArray())
        {
            if(loadouts.Count>=MaximumLoadouts||loadout.ValueKind!=JsonValueKind.Object||!loadout.TryGetProperty("id",out var idElement)
                ||!idElement.TryGetUInt64(out var id)||id is <MinimumLoadoutId or >uint.MaxValue||!ids.Add(id)
                ||!loadout.TryGetProperty("type",out var type)||type.ValueKind!=JsonValueKind.String||type.GetString()!="humanoid"
                ||!loadout.TryGetProperty("owner",out var owner)||owner.ValueKind!=JsonValueKind.Number||owner.GetRawText()!="0")
                throw new InvalidDataException("Invalid imported suit loadout (a humanoid vessel with a unique loadout id and owner 0).");
            loadouts.Add(loadout.Clone());
        }
        ulong? current=null;
        if(value.TryGetProperty("currentLoadout",out var currentElement)&&currentElement.ValueKind!=JsonValueKind.Null)
        {
            if(currentElement.ValueKind!=JsonValueKind.Number||!currentElement.TryGetUInt64(out var chosen)||!ids.Contains(chosen))
                throw new InvalidDataException("The imported current loadout is not an imported loadout.");
            current=chosen;
        }
        return new(){Suits=suits.Clone(),WeaponRack=rack.Clone(),ShipLocker=locker.Clone(),Loadouts=loadouts,CurrentLoadout=current};
    }

    /// <summary>
    /// The optional owned cosmetics: modules are commander/dlc module objects (captured shape) that are owned, with a unique store SKU,
    /// attribute_list of ids and itemslist of objects; contents stay verbatim. attributeClasses maps an attribute_code to its ids.
    /// </summary>
    private static NativeCosmeticInventory Cosmetics(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object||value.GetRawText().Length>MaximumDocument
            ||value.EnumerateObject().Any(member=>member.Name is not("modules" or "attributeClasses")))
            throw new InvalidDataException("Invalid imported cosmetics.");
        var modules=new List<JsonElement>();var skus=new HashSet<string>(StringComparer.Ordinal);
        foreach(var module in Array(value,"modules").EnumerateArray())
        {
            if(modules.Count>=MaximumCosmetics||module.ValueKind!=JsonValueKind.Object
                ||!module.TryGetProperty("purchase_sku",out var sku)||sku.ValueKind!=JsonValueKind.String||!NativeStoreServices.ValidSku(sku.GetString()!)||!skus.Add(sku.GetString()!)
                ||!module.TryGetProperty("owned",out var owned)||owned.ValueKind!=JsonValueKind.True
                ||!module.TryGetProperty("name",out var name)||name.ValueKind!=JsonValueKind.String
                ||!module.TryGetProperty("attribute_list",out var attributes)||!Ids(attributes)
                ||!module.TryGetProperty("itemslist",out var items)||items.ValueKind!=JsonValueKind.Array
                ||items.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.Object))
                throw new InvalidDataException("Invalid imported cosmetic module (an owned commander/dlc module with a unique store SKU).");
            modules.Add(module.Clone());
        }
        var classes=new Dictionary<string,List<ulong>>(StringComparer.Ordinal);
        if(value.TryGetProperty("attributeClasses",out var map)&&map.ValueKind!=JsonValueKind.Null)
        {
            if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid imported livery attribute classes.");
            foreach(var entry in map.EnumerateObject())
            {
                if(entry.Name.Length is 0 or >64||!entry.Name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||!Ids(entry.Value))
                    throw new InvalidDataException("Invalid imported livery attribute classes.");
                classes[entry.Name]=entry.Value.EnumerateArray().Select(id=>id.GetUInt64()).ToList();
            }
        }
        return new(){Modules=modules,AttributeClasses=classes};
        static bool Ids(JsonElement list)=>list.ValueKind==JsonValueKind.Array&&list.GetArrayLength()<=MaximumInventory
            &&list.EnumerateArray().All(id=>id.ValueKind==JsonValueKind.Number&&id.TryGetUInt64(out _));
    }

    /// <summary>
    /// The optional bookmarks member: official GET bookmarks entries (captured keys: uid, bookmarkName, systemAddr, [bodyAddr], hasRings,
    /// iconName, [marketId], isCluster, [stationName], starSystemName, createdTimestamp{$date{$numberLong}}, favourite), at most the
    /// official quota, unique uids. bodyType is not part of the official entry (0).
    /// </summary>
    /// <summary>Optional "powerplay": null (not pledged) or {powerId, powerJoinTime, totalMerits}; powerId 0 or a powers/list id.</summary>
    private static NativeImportedPledge? Pledge(JsonElement root)
    {
        if(!root.TryGetProperty("powerplay",out var value))return null;
        if(value.ValueKind==JsonValueKind.Null)return new(0,0,0);
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("powerId",out var power)||!power.TryGetUInt32(out var id)
            ||!value.TryGetProperty("powerJoinTime",out var join)||!join.TryGetInt64(out var time)||time<0
            ||!value.TryGetProperty("totalMerits",out var merits)||!merits.TryGetInt64(out var total)||total is <0 or >NativePowerplayAssignments.MaximumMerits
            ||id!=0&&!NativePowerplayAssignments.PowerIds.Contains(id))
            throw new InvalidDataException("Invalid imported Powerplay pledge.");
        return id==0?new(0,0,0):new(id,time,total);
    }

    private static List<NativeBookmark> Bookmarks(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>NativeBookmarkOperations.Capacity)throw new InvalidDataException("Invalid imported bookmarks.");
        var list=new List<NativeBookmark>();
        foreach(var entry in value.EnumerateArray())
        {
            if(entry.ValueKind!=JsonValueKind.Object||entry.EnumerateObject().Any(member=>member.Name is not("uid" or "bookmarkName" or "systemAddr" or "bodyAddr" or "hasRings"
                or "iconName" or "marketId" or "isCluster" or "stationName" or "starSystemName" or "createdTimestamp" or "favourite")))
                throw new InvalidDataException("Invalid imported bookmark.");
            var created=entry.GetProperty("createdTimestamp").GetProperty("$date").GetProperty("$numberLong").GetString();
            if(!long.TryParse(created,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var createdMs))
                throw new InvalidDataException("Invalid imported bookmark time.");
            var system=entry.GetProperty("systemAddr").GetUInt64();
            var body=entry.TryGetProperty("bodyAddr",out var bodyElement)?bodyElement.GetUInt64():0;
            if(system is 0 or >0x007F_FFFF_FFFF_FFFFUL||body!=0&&(body&0x007F_FFFF_FFFF_FFFFUL)!=system)throw new InvalidDataException("Invalid imported bookmark address.");
            list.Add(new()
            {
                Id=entry.GetProperty("uid").GetUInt64(),SystemAddr=system,BodyAddr=body,
                MarketId=entry.TryGetProperty("marketId",out var market)?market.GetUInt64():0,
                BookmarkName=entry.GetProperty("bookmarkName").GetString()??"",IconName=entry.GetProperty("iconName").GetUInt32(),BodyType=0,
                IsCluster=entry.GetProperty("isCluster").GetBoolean(),HasRings=entry.GetProperty("hasRings").GetBoolean(),
                Favourite=entry.GetProperty("favourite").GetBoolean(),
                StationName=entry.TryGetProperty("stationName",out var station)?station.GetString()??"":"",
                StarSystemName=entry.GetProperty("starSystemName").GetString()??"",CreatedMs=createdMs
            });
        }
        if(!NativeBookmarkData.Valid(list))throw new InvalidDataException("Invalid imported bookmarks.");
        return list;
    }

    private static List<NativeReputationEntry> Reputation(JsonElement rows)
    {
        if(rows.GetArrayLength()>NativeReputationServices.MaximumEntries)throw new InvalidDataException("Too many imported reputation rows.");
        var result=new List<NativeReputationEntry>();var seen=new HashSet<ulong>();
        foreach(var row in rows.EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Object||!row.GetProperty("faction_id").TryGetUInt64(out var id)||id==0||!seen.Add(id))
                throw new InvalidDataException("Invalid imported reputation faction.");
            var value=Bounded(row.GetProperty("reputation"));
            var entry=new NativeReputationEntry{FactionId=id,Value=value};
            if(row.TryGetProperty("havemet",out var met))
            {
                if(met.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid imported havemet.");
                bool Band(string band)=>met.TryGetProperty(band,out var flag)&&(flag.ValueKind==JsonValueKind.True||(flag.ValueKind==JsonValueKind.False?false:throw new InvalidDataException("Invalid imported havemet flag.")));
                entry.HaveMet=new(){Hostile=Band("hostile"),Disliked=Band("disliked"),Neutral=Band("neutral"),Cordial=Band("cordial"),Friendly=Band("friendly"),Allied=Band("allied")};
                entry.Max=row.TryGetProperty("reputation_max",out var max)?Bounded(max):value;
                var last=row.TryGetProperty("lastmet",out var lastmet)?lastmet.GetString():NativeReputationServices.Neutral;
                entry.LastMet=last is not null&&Bands.Contains(last)?last:throw new InvalidDataException("Invalid imported lastmet.");
            }
            if(row.TryGetProperty("progression",out var progression))
            {
                if(progression.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid imported reputation progression.");
                var flags=new NativeReputationProgression();
                foreach(var flag in progression.EnumerateObject())
                {
                    var on=flag.Value.ValueKind==JsonValueKind.True?true:flag.Value.ValueKind==JsonValueKind.False?false:throw new InvalidDataException("Invalid imported progression flag.");
                    switch(flag.Name){case "known":flags.Known=on;break;case "invited":flags.Invited=on;break;case "ranked":flags.Ranked=on;break;
                        default:throw new InvalidDataException("Unknown imported progression flag.");}
                }
                entry.Progression=flags;
            }
            result.Add(entry);
        }
        return result;
    }
    private static double Bounded(JsonElement value)
    {
        var number=value.ValueKind==JsonValueKind.Number?value.GetDouble():double.NaN;
        return double.IsFinite(number)&&number is >=NativeReputationServices.Minimum and <=NativeReputationServices.Maximum
            ?number:throw new InvalidDataException("Imported reputation is outside [-100, 100].");
    }
    private static NativeReputationEntry Copy(NativeReputationEntry row)=>UnknownMembers.Carry(row,new NativeReputationEntry
    {
        FactionId=row.FactionId,Value=row.Value,Max=row.Max,LastMet=row.LastMet,
        HaveMet=row.HaveMet is {} met?UnknownMembers.Carry(met,new NativeHaveMet{Hostile=met.Hostile,Disliked=met.Disliked,Neutral=met.Neutral,Cordial=met.Cordial,Friendly=met.Friendly,Allied=met.Allied}):null,
        Progression=row.Progression is {} flags?UnknownMembers.Carry(flags,new(){Known=flags.Known,Invited=flags.Invited,Ranked=flags.Ranked}):null
    });

    private static List<NativeCrewMember> Crew(JsonElement rows)
    {
        if(rows.GetArrayLength()>MaximumCrew)throw new InvalidDataException("Too many imported crew members.");
        var result=new List<NativeCrewMember>();
        foreach(var row in rows.EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Object||row.GetRawText().Length>16*1024||row.TryGetProperty("commander_id",out _))
                throw new InvalidDataException("Invalid imported crew row (commander_id must be absent).");
            var id=row.GetProperty("id").GetUInt64();
            var name=row.GetProperty("name").GetString()??"";
            var wages=row.GetProperty("wages").GetDecimal();
            var total=row.GetProperty("totalWages").GetInt64();
            var role=row.GetProperty("role").GetString()??"";
            if(id==0||result.Any(value=>value.Id==id)||name.Length is 0 or >64||name.Any(char.IsControl)||wages is <0 or >0.5m||total<0||!Roles.Contains(role))
                throw new InvalidDataException("Invalid imported crew member.");
            result.Add(new(){Id=id,Name=name,Wages=wages,TotalWages=total,Role=role,Document=row.Clone()});
        }
        if(result.Sum(value=>value.Wages)>=1m)throw new InvalidDataException("Imported crew shares reach the whole income.");
        return result;
    }

    private static NativeSquadronMembership Squadron(JsonElement value,JsonElement? perks)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid imported squadron.");
        var id=value.GetProperty("id").GetUInt32();
        var name=value.GetProperty("name").GetString()??"";var tag=value.GetProperty("tag").GetString()??"";
        if(id==0||name.Length is 0 or >40||name.Any(char.IsControl)||tag.Length!=4||!tag.All(char.IsAsciiLetterOrDigit))
            throw new InvalidDataException("Invalid synthetic squadron identity.");
        var documents=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var key in SquadronDocuments)
        {
            if(!value.TryGetProperty(key,out var document)||document.ValueKind==JsonValueKind.Null)continue;
            if(document.ValueKind!=JsonValueKind.Object||document.GetRawText().Length>MaximumDocument)throw new InvalidDataException("Invalid imported squadron document: "+key);
            documents[key]=document.Clone();
        }
        if(!documents.TryGetValue("memberInfo",out var info)||!info.TryGetProperty("squadron",out var squadron)||squadron.ValueKind!=JsonValueKind.Object
            ||!info.TryGetProperty("member",out var member)||member.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("The imported squadron needs member/info {squadron, member}.");
        if(!squadron.GetProperty("id").TryGetUInt32(out var documentId)||documentId!=id||squadron.GetProperty("name").GetString()!=name||squadron.GetProperty("tag").GetString()!=tag)
            throw new InvalidDataException("The imported squadron identity differs from its member/info document.");
        decimal boost=0;
        if(squadron.TryGetProperty("perks",out var chosen)&&chosen.ValueKind==JsonValueKind.Object)
            foreach(var slot in new[]{"primary","secondary"})
                if(chosen.TryGetProperty(slot,out var perk)&&perk.ValueKind==JsonValueKind.String)boost+=PerkBoost(perks,perk.GetString()!);
        if(boost is <0 or >1)throw new InvalidDataException("Imported mission credit boost is outside [0, 1].");
        return new(){Id=id,Name=name,Tag=tag,MissionCreditBoost=boost,Documents=documents};
    }
    // Use only the active squadron. A membership with no selected perks is equivalent to solo.
    // Credit boosts are persisted by the importer. Each other reward type has its own catalogue row.
    internal static decimal MissionBoost(AccountState? account,string rewardType)
    {
        if(account?.NativeProfile?.Squadron is not {} active)return 0;
        if(rewardType=="credits")return active.MissionCreditBoost;
        if(!active.Documents.TryGetValue("memberInfo",out var info)||info.ValueKind!=JsonValueKind.Object||
            !info.TryGetProperty("squadron",out var squad)||squad.ValueKind!=JsonValueKind.Object||
            !squad.TryGetProperty("perks",out var chosen)||chosen.ValueKind!=JsonValueKind.Object)return 0;
        decimal sum=0;
        foreach(var slot in new[]{"primary","secondary"})
            if(chosen.TryGetProperty(slot,out var perk)&&perk.ValueKind==JsonValueKind.String)
                sum+=PerkBoost(account.NativeProfile.SquadronPerks,perk.GetString()!,rewardType);
        return sum is >=0 and <=1?sum:0;
    }

    private static decimal PerkBoost(JsonElement? catalogue,string perk,string rewardType="credits")
    {
        if(catalogue is not {} perks)return 0;
        foreach(var entry in perks.GetProperty("perks").EnumerateArray())
        {
            if(entry.GetProperty("id").GetString()!=perk)continue;
            decimal sum=0;
            foreach(var effect in entry.GetProperty("perkEffects").EnumerateArray())
                if(effect.ValueKind==JsonValueKind.Object&&effect.TryGetProperty("type",out var type)&&type.GetString()=="missionRewardBoost"
                    &&effect.TryGetProperty("rewardType",out var reward)&&reward.GetString()==rewardType&&!effect.TryGetProperty("conditions",out _))
                    sum+=effect.GetProperty("value").GetDecimal();
            return sum;
        }
        return 0;
    }
}
