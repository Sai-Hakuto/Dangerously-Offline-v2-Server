using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;

namespace DangerouslyOffline.Core;

// The persisted model of a workspace and the helpers around it. Contract: docs/contracts/core-state/Models.md.
// The property order inside every type below is the member order of state.json; never reorder, rename or retype one.

/// <summary>The serializer settings of every typed JSON call in Core, and the id, secret and digest helpers.</summary>
public static class Wire {
    public static readonly JsonSerializerOptions Json = WebOptionsOverGeneratedMetadata();

    // Web defaults; the generated context answers first, reflection only serves shapes it does not list.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The resolver chain of Wire.Json is part of the state format (Models.md, rule 1): the generated context answers first, reflection only serves shapes it does not list. The NativeAOT entry points do not use Wire.Json.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The resolver chain of Wire.Json is part of the state format (Models.md, rule 1): the generated context answers first, reflection only serves shapes it does not list. The NativeAOT entry points do not use Wire.Json.")]
    private static JsonSerializerOptions WebOptionsOverGeneratedMetadata() {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.TypeInfoResolverChain.Add(CoreJsonContext.Default.WithAddedModifier(UnknownMembers.AddTo));
        options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver { Modifiers = { UnknownMembers.AddTo } });
        return options;
    }

    /// <summary>A fresh random identifier: 32 lower-case hex digits.</summary>
    public static string Id() {
        var fresh = Guid.NewGuid();
        return fresh.ToString("N");
    }

    /// <summary>256 random bits as 64 lower-case hex digits.</summary>
    public static string Secret() {
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random);
        return Convert.ToHexStringLower(random);
    }

    /// <summary>SHA-256 of the UTF-8 text as 64 lower-case hex digits.</summary>
    public static string Digest(string value) {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>Compares two secrets without revealing where they differ; a missing text never matches.</summary>
    public static bool Equal(string? a, string? b) {
        if (a is null || b is null) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    /// <summary>A value as a JSON tree through <see cref="Json"/>, resolved for the declared shape.</summary>
    internal static JsonNode? Tree(object? value, Type shape) => JsonSerializer.SerializeToNode(value, Json.GetTypeInfo(shape));
}

/// <summary>What a player may edit on the own commander; administrators may always edit.</summary>
public sealed class Permissions {
    public bool AllowPlayerCredits { get; set; } public bool AllowPlayerCargo { get; set; }
    public bool AllowPlayerMaterials { get; set; } public bool AllowPlayerShipEditing { get; set; }
}

public static class AccountRoles {
    public const string Player = "player", Administrator = "administrator";
    public static bool IsValid(string? role) => role is Player or Administrator;
}

/// <summary>The whole content of state.json.</summary>
public sealed class DatabaseState {
    public int Schema { get; set; } = 1; public string? ServerName { get; set; } public string? GameDirectory { get; set; }
    public bool? AllowPlayerRegistration { get; set; } public Permissions Permissions { get; set; } = new Permissions();
    public Dictionary<string, AccountState> Accounts { get; set; } = new Dictionary<string, AccountState>();
    // Each state owns its copy of the bundled item list.
    public List<CatalogEntry> Catalog { get; set; } = [.. BundledData.Catalog];
    public NativeUniverseResources NativeResources { get; set; } = new NativeUniverseResources(); public long NativeResourceRevision { get; set; }
    /// <summary>Player-trade market deltas (edo-economy-delta/1 objects) keyed by decimal marketId. Committed with the
    /// account in the same state.json replace; bounded and validated per entry by NativeMarketServices, never at load.</summary>
    public Dictionary<string,JsonElement>? MarketDeltas{get;set;}=[];
    /// <summary>Background simulation state (edo-bgs/1 objects) keyed by decimal system address, and a random token replaced on every BGS
    /// write (NativeBgsServices reparses when it differs). Bounded and validated per entry by the service, never at load.</summary>
    public Dictionary<string,JsonElement>? Bgs{get;set;}=[];
    public string? BgsRevision{get;set;}
    /// <summary>
    /// The event director's stored layer (edo-director/1, docs/EVENT-DIRECTOR-SPEC.md section 5; server.json online.director.realised). Absent while the layer is off: nothing is written, so
    /// state.json is unchanged. <see cref="DirectorRevision"/> is a random token replaced on every write; each entry is validated when read, never at load.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? Director{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? DirectorRevision{get;set;}
    /// <summary>
    /// Faction wars (EDO_FACTION_WARS, TEST only; docs/faction-wars/SPEC-2026-11-20.md 3, 10.1): the faction ledger and the policy's own state (edo-fw/1), the
    /// dynamic relations (edo-fwr/1) and the materialized governance records (edo-fwg/1). Written by NativeBgsServices in the same commit as the BGS map (under
    /// its <see cref="BgsRevision"/>), validated per record when read, never at load. Absent while the switch is off: nothing is written, so state.json is unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? FactionWars{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? FactionWarRelations{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? FactionWarGovernance{get;set;}
    /// <summary>
    /// Commander interventions (EDO_INTERVENTION; docs/factions/INTERVENTION-SPEC.md 3.1, format edo-iv/1): the records and cooldowns. Written only by NativeBgsServices in
    /// the same commit as the BGS map (under its <see cref="BgsRevision"/>), validated when read, never at load. Absent until the first nomination, so state.json is unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? Interventions{get;set;}
    /// <summary>The world-event log (WorldEventLog, NEWS-STATS.md section 5): a bounded list of event objects published by the modules whose
    /// state changed, in the same transaction. Derived and rebuildable: validated per entry when read, never at load.</summary>
    public List<JsonElement>? WorldEvents{get;set;}=[];
    /// <summary>
    /// Powerplay control-score contributions of every commander (edo-ppc/1 rows, NativePowerContactServices; docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D14):
    /// shared world state, not one account's, so co-op hand-ins of two commanders meet in one place for the weekly settle (S3). Bounded; validated per
    /// row when read, never at load. Absent until the first hand-in, so state.json is unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public JsonElement? PowerplayContributions{get;set;}
    /// <summary>The bank world record (NativeBank, TerminalConcept CONCEPT.md 9.7.2): stored local banks and their fate, shared by every
    /// commander. Null in older state and while no bank is stored; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeBankWorld? NativeBanks{get;set;}
    /// <summary>1 once the log was back-filled from the state that existed before it (first run of this version).</summary>
    public int WorldEventsSeeded{get;set;}
    /// <summary>Exobiology first sellers (NativeOrganicWorld, owner decision D1): shared by every commander. Null in older state and until the first
    /// organic sale; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeOrganicWorld? NativeOrganics{get;set;}
    /// <summary>
    /// The live "accept new pilots" switch of game-port registration (docs/release/RELEASE-ONBOARDING-SPEC.md 3.2): changed by the owner
    /// without a restart. Null until the first change, and then the server.json <c>online.registration.mode</c> decides; omitted while null, so a
    /// workspace that never used the switch keeps schema 1. Writing it raises <see cref="Schema"/> to 2 (spec 3.6), which older binaries refuse.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RegistrationState? Registration{get;set;}
    /// <summary>Optional BGS ownership changes of evicted systems, keyed by address and committed under BgsRevision.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,JsonElement>? BgsOwnership{get;set;}
    /// <summary>The newest state schema this binary reads and writes. Schema 1 files are read; nothing below 1 or above this is.</summary>
    public const int CurrentSchema = 2;
    /// <summary>
    /// Account records the load set aside (fail-soft start, spec 3.3), by their key in <see cref="Accounts"/>, with the reason: they stay there
    /// untouched and are written back as they are, but sign-in, sessions and admission refuse them. Computed by every load; never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, string> SetAside { get; set; } = new(StringComparer.Ordinal);
    /// <summary>The set-aside records themselves (by reference), filled with <see cref="SetAside"/>; <see cref="IsSetAside"/> reads it in O(1).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<AccountState> SetAsideRecords { get; } = new(ReferenceEqualityComparer.Instance);
    /// <summary>Keys of the records that stayed in a group of emails equal except for letter case (the lower-case one; never stored).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> DuplicateEmailKept { get; } = new(StringComparer.Ordinal);
    /// <summary>True when this record was set aside by the load (<see cref="SetAside"/>).</summary>
    public bool IsSetAside(AccountState account) => SetAsideRecords.Contains(account);
}

/// <summary>The owner's live registration switch (state member <c>registration</c>, schema 2).</summary>
public sealed class RegistrationState {
    /// <summary>True: the game port accepts new pilots (register); false: it refuses them with code <c>closed</c>. Sign-in is never affected.</summary>
    public bool Accepting { get; set; }
}

public sealed class AccountState {
    /// <summary>The account id (also its key in the accounts table) and the number the game knows this commander by (0 until allocated).</summary>
    public string Id { get; set; } = Wire.Id(); public uint NativeUserId { get; set; }
    public NativeTutorialProfile NativeTutorial { get; set; } = new NativeTutorialProfile();
    public NativeCommanderPreferences NativePreferences { get; set; } = new NativeCommanderPreferences();
    public List<NativeBookmark> NativeBookmarks { get; set; } = new List<NativeBookmark>();
    /// <summary>The private ARX balance and what was bought with it.</summary>
    public NativeArxLedger NativeArx { get; set; } = new NativeArxLedger();
    /// <summary>Combat vouchers, crime tally, last dock and pending death; older state files load an empty ledger.</summary>
    public NativeCombatLedger NativeCombat { get; set; } = new();
    /// <summary>Frontier-justice claims and incidents (NativeJustice, FRONTIER-JUSTICE-DESIGN.md); server-side, kept by a save import; older state files load an empty ledger.</summary>
    public NativeJusticeLedger NativeJustice { get; set; } = new();
    /// <summary>Server-side faction reputation table (not part of the savegame); older state files load an empty table.</summary>
    public NativeReputationLedger NativeReputation { get; set; } = new();
    /// <summary>Server-side mission board and accepted missions (not part of the savegame); older state files load an empty ledger.</summary>
    public NativeMissionLedger NativeMissions { get; set; } = new();
    /// <summary>Server-side engineer progression and pinned blueprints (not part of the savegame); older state files load an empty ledger.</summary>
    public NativeEngineeringLedger NativeEngineering { get; set; } = new();
    /// <summary>Imported official-profile progression (ranks, squadron and perks, NPC crew); older state files load an empty ledger.</summary>
    public NativeProfileLedger NativeProfile { get; set; } = new();
    /// <summary>Bodies sent to survey/body/multiscan per system (not part of the savegame); older state files load an empty ledger.</summary>
    public NativeExplorationLedger NativeExploration { get; set; } = new();
    /// <summary>Surface body sites this commander knows of per system (beacon scan in a friendly system, mission destinations); older state files load an empty ledger.</summary>
    public NativeKnownBodySitesLedger NativeKnownBodySites { get; set; } = new();
    /// <summary>The commander's own fleet carrier (fleetcarrier/vendor/buy); older state files load an empty ledger.</summary>
    public NativeFleetCarrierLedger NativeFleetCarrier { get; set; } = new();
    /// <summary>Unix time of the last game activity (any game data call, stamped at most hourly; NativeCarrierActivity, the 30-day carrier simulation horizon); 0 in older state.</summary>
    public long LastActivityUnix { get; set; }
    /// <summary>Unix time of the last accepted commander/savegame upload, the age of the commander's reported position (<c>/carrier support</c>, CARRIER-SUPPORT.md); 0 in older state.</summary>
    public long LastSavegameUploadUnix { get; set; }
    /// <summary>Scannable claims (tourist beacons) and the codex archive entries they created; older state files load an empty ledger.</summary>
    public NativeScannableLedger NativeScannables { get; set; } = new();
    /// <summary>The last material trade (materialtrader/list undoToken); older state files load an empty ledger.</summary>
    public NativeMaterialTraderLedger NativeMaterialTrader { get; set; } = new();
    /// <summary>The last part-exchange ship purchase (ships/buy replace=1, NativeShipyardServices): a retry of that exact request is answered from
    /// the current state instead of trading in the new hull. Null until the first trade-in; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeShipTradeIn? NativeShipTradeIn { get; set; }
    /// <summary>Community-goal sign-ups, contributions, claims and generated goals (NativeCommunityGoalServices); older state files load an empty ledger.</summary>
    public NativeCommunityGoalLedger NativeCommunityGoals { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<DirectorScenario>? DirectorScenarios {get;set;}
    /// <summary>Accumulated commander statistics (commander/stats; NativeCommanderStatistics, NEWS-STATS.md); older state files load an empty ledger.</summary>
    public NativeStatisticsLedger NativeStatistics { get; set; } = new();
    /// <summary>Powerplay pledge, merits and personal assignments (NativePowerplayAssignments); older state files load an unpledged ledger.</summary>
    public NativePowerplayLedger NativePowerplay { get; set; } = new();
    /// <summary>The operator's saved copy of <see cref="NativePowerplay"/> (admin command <c>snapshot</c>/<c>restore</c>, NativePowerplayAdmin); null: none, omitted.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativePowerplayLedger? NativePowerplaySnapshot { get; set; }
    /// <summary>Colonisation claims and their construction hubs (NativeColonisationServices, docs/COLONISATION-PLAYABLE-SPEC.md); older state files
    /// (and an explicit null) load an empty ledger.</summary>
    public NativeColonisationLedger NativeColonisation { get => nativeColonisation ??= new(); set => nativeColonisation = value; }
    private NativeColonisationLedger? nativeColonisation;
    /// <summary>The wallet ledger (NativeWallet, TerminalConcept CONCEPT.md 9.1): one row per credit change. Null in older state files and until
    /// the first credit change after this version; omitted from the state file while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeWalletLedger? NativeWallet { get; set; }
    /// <summary>The commander's bank accounts and recoveries (NativeBank, CONCEPT.md 9.7.2); null until the first account; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeBankLedger? NativeBank { get; set; }
    /// <summary>Terminal action state (idempotency records, phase S2); null until the first action; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeTerminalLedger? NativeTerminal { get; set; }
    /// <summary>The shadow broker's ledger (NativeShadowBroker, docs/SHADOW-BROKER-SPEC.md): null until the first purchase; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeShadowBrokerLedger? NativeShadowBroker { get; set; }
    /// <summary>Operation completion rewards not paid yet and the tokens of the last paid ones (NativeOperationRewards, OPERATIONS.md 8b): null until
    /// the first completion; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeOperationLedger? NativeOperations { get; set; }
    /// <summary>The game's language as last sent by the game ("ru" or "en"; NativeGameLanguage): chat command mails and scans without a language
    /// follow it, also after a host restart. Null in older state files and until the game first sends one; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GameLanguage { get; set; }
    /// <summary>The player's AI-mode rules (guard probe, TEST server; GuardRules, GUARD-PROBE.md "Rules"): edited on the terminal's ГАРД tab, served with
    /// the guard poll. Null in older state files and until the first save (the defaults apply); omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DangerouslyOffline.Client.GuardRules? GuardRules { get; set; }
    /// <summary>Exobiology samples, analyses and sales (NativeOrganicServices, 2026-11-19-edo-exobiology-spec.md). Null in older state files and until the
    /// first organic request; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeOrganicLedger? NativeOrganics { get; set; }
    /// <summary>System permits bought from the terminal and purchases waiting for the main menu (NativePermitShop, docs/PERMITS.md). Null in older
    /// state files and until the first purchase; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativePermitLedger? NativePermits { get; set; }
    /// <summary>Ring mining: asteroids mined and cores cracked per body, refinery bins per ship (NativeMiningServices, NativeRefinery, 2026-11-20-edo-mining-server-design.md). Null in older
    /// state files and until the first mining request; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeMiningLedger? NativeMining { get; set; }
    /// <summary>Alarm mode: the failed-login counter and the last rescue (NativeAlarmMode, docs/ALARM-MODE.md). Null in older state files and until the
    /// first observed login (EDO_ALARM_MODE, on by default); omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeAlarmLedger? NativeAlarm { get; set; }
    /// <summary>The crime2 legal state of a 337337 commander (NativeCrime2Services, docs/v2/CRIME2-SLICE1.md). Null for legacy accounts, in older state files and
    /// until the first crime2 use; omitted while null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeCrime2Ledger? NativeCrime2 { get; set; }
    /// <summary>The 4.5 ARX store basket and last purchase receipt of a 337337 commander (NativeStore2Services, docs/v2/STORE2.md). Null for legacy
    /// accounts, in older state files and until the first basket or purchase; omitted while null. ARX and owned skus stay in <see cref="NativeArx"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeStore2Ledger? NativeStore2 { get; set; }
    /// <summary>Per-transaction wallet notes (explicit rows not yet settled); never stored.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal NativeWalletScratch? WalletScratch { get; set; }
    public NativeCommanderSave? NativeSave { get; set; } = null;
    public string Email { get; set; } = string.Empty; public string DisplayName { get; set; } = string.Empty;
    public string Role { get; set; } = AccountRoles.Player; public string PasswordSalt { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty; public bool Disabled { get; set; }
    public DateTimeOffset Created { get; set; } = TimeProvider.System.GetUtcNow();
    public CommanderState Commander { get; set; } = new CommanderState();

    /// <summary>What other users may see of an account; no password material, no native identity, no ledger.</summary>
    public object Public() => new JsonObject {
        ["id"] = Id, ["email"] = Email, ["displayName"] = DisplayName, ["role"] = Role, ["credits"] = Commander.Credits, ["disabled"] = Disabled
    };
}
public sealed class NativeArxLedger {
    /// <summary>Upper bound of a private ARX balance (grants and the stored total).</summary>
    public const int MaximumBalance=1_000_000_000;
    /// <summary>Upper bound of the owned-SKU list.</summary>
    public const int MaximumOwned=65_536;
    public int TotalBalance { get; set; } = 0;
    /// <summary>Store SKUs (module purchase_sku and itemslist sku values) bought through the private ARX store
    /// (shipyard/livery/order). Starts empty; older state files load an empty list. Never filled from an imported profile.</summary>
    public List<string> Owned {get;set;}=[];
    /// <summary>Upper bound of the undelivered store ships.</summary>
    public const int MaximumBundles=64;
    /// <summary>Loadout SKUs of ARX ship bundles bought but not yet redeemed at a shipyard (one entry per ship; a SKU may repeat).
    /// shipyard/bundles/redeem removes one entry. Older state files load an empty list.</summary>
    public List<string> Bundles {get;set;}=[];
    /// <summary>Ledger revision: +1 for every order that added an owned SKU (NativeCosmetics.Revision; the session re-sends the capability keys
    /// when it changes). Older state files load 0.</summary>
    public long Revision { get; set; } = 0L;
    internal static bool Valid(NativeArxLedger? ledger)=>ledger is {TotalBalance:>=0 and <=MaximumBalance,Owned:{} owned,Bundles:{} bundles,Revision:>=0}
        &&owned.Count<=MaximumOwned&&owned.All(NativeStoreServices.ValidSku)&&owned.Distinct(StringComparer.Ordinal).Count()==owned.Count
        &&bundles.Count<=MaximumBundles&&bundles.All(NativeStoreServices.ValidSku);
}
public sealed class NativeTutorialProfile {
    public bool HasChosenStarterPack { get; set; } public bool FlightActive { get; set; } public bool OnFootActive { get; set; }
    public NativeTutorialProgress Flight { get; set; } = new NativeTutorialProgress();
    public NativeTutorialProgress OnFoot { get; set; } = new NativeTutorialProgress();

    /// <summary>The tutorial document the game reads: the starter-pack flag and both progress records; the active flags stay private.</summary>
    public object Public() => new JsonObject {
        ["hasChosenStarterPack"] = HasChosenStarterPack,
        ["tutorials"] = new JsonObject { ["flight"] = Progress(Flight), ["on_foot"] = Progress(OnFoot) }
    };
    // Built by hand: this document is also served inside the NativeAOT runtime.
    private static JsonObject? Progress(NativeTutorialProgress? progress) =>
        progress is null ? null : new JsonObject { ["currentCheckpoint"] = progress.CurrentCheckpoint, ["complete"] = progress.Complete };
}
public sealed class NativeCommanderPreferences {
    public bool AcceptingSquadronInvites { get; set; } = true; public string PrivacyMode { get; set; } = "PRIVATE";
    /// <summary>Faction wars (owner FW-D40): true when the commander asked never to be named in war news ("/news name off"); omitted while false, so older state is unchanged. Read when a story is written.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public bool FactionWarNewsOptOut { get; set; }

    /// <summary>The settings document the game reads (snake-case member names).</summary>
    public object Public() => new JsonObject {
        ["settings"] = new JsonObject { ["accepting_squadron_invites"] = AcceptingSquadronInvites, ["privacy_mode"] = PrivacyMode }
    };
}
public sealed class NativeTutorialProgress {
    public uint CurrentCheckpoint { get; set; } public bool Complete { get; set; }
}
public sealed class CommanderState {
    public string Id { get; set; } = Wire.Id(); public string Name { get; set; } = string.Empty;
    public long Credits { get; set; } public long Revision { get; set; }
    public List<InventoryStack> Cargo { get; set; } = new List<InventoryStack>();
    public List<InventoryStack> Materials { get; set; } = new List<InventoryStack>();
    public List<ShipState> Ships { get; set; } = new List<ShipState>(); public string Source { get; set; } = "private-account";

    /// <summary>The commander as the management editors show it; the revision travels as the text member "version".</summary>
    public object Public() => new JsonObject {
        ["id"] = Id, ["name"] = Name, ["credits"] = Credits,
        ["cargo"] = Wire.Tree(Cargo, typeof(List<InventoryStack>)), ["materials"] = Wire.Tree(Materials, typeof(List<InventoryStack>)),
        ["ships"] = Wire.Tree(Ships, typeof(List<ShipState>)), ["source"] = Source,
        ["version"] = Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}
public sealed class InventoryStack {
    public string Id { get; set; } = string.Empty; public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; } public string Category { get; set; } = "cargo";
}
public sealed class ShipState {
    public string Id { get; set; } = string.Empty; public string ShipType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty; public string Ident { get; set; } = string.Empty;
    public bool Active { get; set; } public List<ModuleState> Modules { get; set; } = new List<ModuleState>();
}
public sealed class ModuleState {
    public string Slot { get; set; } = string.Empty; public string ItemId { get; set; } = string.Empty;
    public int Priority { get; set; } public bool Enabled { get; set; } = true;
    public double Health { get; set; } = 1d; public long Value { get; set; }
    public JsonObject? Engineering { get; set; } = null;
}
/// <summary>One row of the item list the management editors offer.</summary>
public sealed record CatalogEntry(
    string Id,
    string Name,
    string Category) : StateRecord;
