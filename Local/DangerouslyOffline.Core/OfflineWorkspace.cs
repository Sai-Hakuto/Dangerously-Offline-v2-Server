using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>The four kinds of inventory edit a management caller may ask for.</summary>
public enum InventoryEdit {
    Credits = 0,
    Cargo = 1,
    Materials = 2,
    Modules = 3
}
public class LocalSessionException(string message) : InvalidOperationException(message);
/// <summary>The caller's version is not the commander's current revision (served as 409 save_conflict).</summary>
public sealed class SaveConflictException : InvalidOperationException {
    public SaveConflictException() : base(AppText.Get("NativeTutorialSelection.Text382")) { }
}

/// <summary>
/// The management surface of one workspace folder, inside the process: accounts with their password material, sessions held in
/// memory, roles, server settings, edit permissions and the commander editors. Each operation is one store transaction, so a refusal
/// leaves state.json as it was. Contract: docs/contracts/core-state/OfflineWorkspace.md.
/// </summary>
public sealed partial class OfflineWorkspace : IAsyncDisposable {
    private const int SaltBytes = 16, HashBytes = 32, PasswordRounds = 210_000;
    private const int ShortestPassword = 8, LongestPassword = 256, LongestEmail = 254, LongestAccountName = 64;
    private const long CreditCeiling = 9_000_000_000_000;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    private readonly StateStore store; private readonly TimeProvider clock;
    private readonly LoginThrottle loginThrottle;
    // Token -> who signed in and until when. Never persisted; another instance over the same folder does not see it.
    private readonly ConcurrentDictionary<string, (string Account, DateTimeOffset Until)> sessions = new(StringComparer.Ordinal);

    public string DirectoryPath => store.DirectoryPath;
    /// <summary>Derivable saved fields the store repaired when this workspace opened it (StateStore.Repairs).</summary>
    public IReadOnlyList<NativeSaveRepairRecord> SaveRepairs => store.Repairs;
    public const bool NativeSoloReady = false; // reported by the status operation as gameIntegrationReady

    public OfflineWorkspace(string directory, TimeProvider? timeProvider = null) {
        clock = timeProvider ?? TimeProvider.System;
        loginThrottle = new LoginThrottle(clock);
        store = new StateStore(LocalPaths.Directory(directory)) {
            // A balance change made through this surface is booked as a server-side adjustment.
            WalletWriter = (NativeWallet.Other, "admin.workspace", "Изменение на сервере") // lang-ok: persisted (wallet row label; NativeWallet.RowLabel renders English)
        };
        // Fail-soft start (spec 3.3): each set-aside record is one warning; the server's program also lists them in startup-errors.log.
        foreach (var (id, reason) in store.SetAsideAtOpen)
            OfflineDiagnostics.Current?.Write("warning", "save.store", "account.set-aside",
                "An account record failed a load check and was set aside: it cannot sign in or play; the state file keeps it unchanged.",
                new Dictionary<string, string?> { ["account"] = id, ["reason"] = reason });
    }

    /// <summary>Account records the open set aside (fail-soft start), by id, with the reason (<see cref="StateStore.SetAsideAtOpen"/>).</summary>
    public IReadOnlyDictionary<string, string> SetAsideAtOpen => store.SetAsideAtOpen;

    /// <summary>The bank's weekly step for every commander while nobody plays (the game host's timer; CONCEPT.md 9.7.4): interest, rolls on the
    /// banks' last known terms, recoveries and dormant drops. Writes only when something was due.</summary>
    public Task<bool> AdvanceBanksAsync(long now, bool paymentMission = true) => store.Update(state => NativeBank.Advance(state, now, null, paymentMission));

    // ------------------------------------------------------------------ status and disposal

    public Task<JsonNode> StatusAsync() => store.Read<JsonNode>(state => new JsonObject {
        ["name"] = state.ServerName ?? AppText.Get("DesktopContext.Text107"),
        ["mode"] = "local-offline",
        ["accounts"] = state.Accounts.Count,
        // Fail-soft start: how many records are set aside (a count only; the administrator's account list names them).
        ["setAside"] = state.SetAside.Count,
        ["storage"] = DirectoryPath,
        ["firstAccountRequired"] = state.Accounts.Count == 0,
        ["networkTransport"] = false,
        ["gameIntegrationReady"] = NativeSoloReady,
        ["nativeSolo"] = AppText.Get("OfflineWorkspace.Text383")
    });

    public async ValueTask DisposeAsync() {
        sessions.Clear();
        await store.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ registration and sign-in

    public Task<JsonNode> RegisterAsync(string email, string name, string password) => store.Update<JsonNode>(state => {
        var founding = state.Accounts.Count == 0;
        if (!founding && state.AllowPlayerRegistration == false)
            throw new UnauthorizedAccessException(AppText.Get("OfflineWorkspace.Text384"));
        // Decided inside the transaction: of two racing first registrations exactly one founds the workspace.
        var created = Register(state, email, name, password, founding ? AccountRoles.Administrator : AccountRoles.Player);
        return new JsonObject { ["account"] = Shown(created) };
    });

    /// <param name="client">The caller's network address (game service: the peer IP) for the per-address failure counter; null = local.</param>
    public async Task<JsonNode> LoginAsync(string email, string password, string? client = null) {
        var address = Clean(email, LongestEmail).ToLowerInvariant();
        var refusal = AppText.Get("OfflineWorkspace.Text385");
        // Not a guess worth counting, and not worth a derivation either.
        if (password is null || password.Length > LongestPassword) throw new LocalSessionException(refusal);
        loginThrottle.Check(address, client);
        (string Id, JsonNode Shown) signedIn;
        try {
            signedIn = await store.Read(state => {
                var known = SignInAccount(state, address);
                if (known is null || known.Disabled) {
                    // Same cost as a wrong password, so the answer time does not tell whether the account exists.
                    DummyVerify(password);
                    throw new LocalSessionException(refusal);
                }
                if (!Verify(known, password)) throw new LocalSessionException(refusal);
                return (known.Id, Shown(known));
            }).ConfigureAwait(false);
        }
        catch (LocalSessionException) {
            loginThrottle.Failed(address, client);
            throw;
        }
        loginThrottle.Succeeded(address, client);
        return OpenSession(signedIn.Id, signedIn.Shown);
    }

    public void Logout(string? session) {
        if (session is not null) sessions.TryRemove(session, out _);
    }

    public Task<JsonNode> ProfileAsync(string? session) => store.Read(state => Shown(Authenticate(state, session)));

    // ------------------------------------------------------------------ accounts, roles, settings, permissions

    public Task<JsonNode> AccountsAsync(string? session) => store.Read<JsonNode>(state => {
        _ = Administrator(state, session);
        var rows = new JsonArray();
        foreach (var (key, account) in state.Accounts) {
            var row = Shown(account);
            if (state.SetAside.TryGetValue(key, out var reason)) row["setAside"] = reason;
            else if (state.DuplicateEmailKept.Contains(key)) row["duplicateEmailKept"] = true;
            rows.Add(row);
        }
        return rows;
    });

    public Task<JsonNode> PermissionsAsync(string? session) => store.Read(state => {
        var actor = Authenticate(state, session);
        var effective = IsAdministrator(actor)
            ? new Permissions { AllowPlayerCredits = true, AllowPlayerCargo = true, AllowPlayerMaterials = true, AllowPlayerShipEditing = true }
            : state.Permissions;
        return Wire.Tree(effective, typeof(Permissions))!;
    });

    public Task<JsonNode> UpdatePermissionsAsync(string? session, Permissions permissions) {
        // Detached from the caller's object before the store is entered.
        var wanted = new Permissions {
            AllowPlayerCredits = permissions.AllowPlayerCredits, AllowPlayerCargo = permissions.AllowPlayerCargo,
            AllowPlayerMaterials = permissions.AllowPlayerMaterials, AllowPlayerShipEditing = permissions.AllowPlayerShipEditing
        };
        return store.Update(state => {
            _ = Administrator(state, session);
            state.Permissions = UnknownMembers.Carry(state.Permissions, wanted);
            return Wire.Tree(state.Permissions, typeof(Permissions))!;
        });
    }

    public Task<JsonNode> SettingsAsync(string? session) => store.Read<JsonNode>(state => {
        _ = Administrator(state, session);
        return new JsonObject {
            ["serverName"] = state.ServerName ?? AppText.Get("DesktopContext.Text107"),
            ["gameDirectory"] = state.GameDirectory ?? string.Empty,
            ["allowPlayerRegistration"] = state.AllowPlayerRegistration ?? true
        };
    });

    public Task<JsonNode> UpdateSettingsAsync(string? session, string name, string gameDirectory, bool registration) => store.Update<JsonNode>(state => {
        _ = Administrator(state, session);
        state.ServerName = Clean(name, 80);
        state.GameDirectory = LocalPaths.Directory(gameDirectory);
        state.AllowPlayerRegistration = registration;
        return new JsonObject { ["saved"] = true };
    });

    public Task<JsonNode> CreateAccountAsync(string? session, string email, string name, string password, string role) => store.Update(state => {
        _ = Administrator(state, session);
        return Shown(Register(state, email, name, password, role));
    });

    /// <summary>
    /// Administrator: gives an account another email (the recovery of a record set aside as a letter-case duplicate, docs/ONBOARDING.md). The
    /// address is cleaned and lower-cased like a registration; it must not be any other account's (without letter case) nor the local-owner
    /// address. The next load re-checks the group, so the record and the one it repeated sign in again when the conflict is gone.
    /// </summary>
    public Task<JsonNode> SetEmailAsync(string? session, string targetId, string email) => store.Update(state => {
        _ = Administrator(state, session);
        var target = FindAccount(state, targetId);
        var address = Clean(email, LongestEmail).ToLowerInvariant();
        if (!address.Contains('@') || address.Any(char.IsWhiteSpace)) throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text397"));
        if (string.Equals(address, LocalOwnerEmail, StringComparison.Ordinal)
            || state.Accounts.Values.Any(other => !ReferenceEquals(other, target) && string.Equals(other.Email, address, StringComparison.OrdinalIgnoreCase)))
            throw new RegistrationConflictException(AppText.Get("OfflineWorkspace.Text398"), "email_taken");
        target.Email = address;
        return Shown(target);
    });

    public async Task<JsonNode> SetRoleAsync(string? session, string targetId, string role) {
        var (reply, changed) = await store.Update(state => {
            var actor = Administrator(state, session);
            if (string.Equals(actor.Id, targetId, StringComparison.Ordinal))
                throw new InvalidOperationException(AppText.Get("OfflineWorkspace.Text386"));
            if (!AccountRoles.IsValid(role)) throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text387"));
            var target = FindAccount(state, targetId);
            if (target.Role == role) return (Shown(target), false);
            RequireAnotherAdministrator(state, target);
            target.Role = role;
            return (Shown(target), true);
        }).ConfigureAwait(false);
        // Only once the new role is on disk: whoever held the old role signs in again.
        if (changed)
            foreach (var open in sessions)
                if (open.Value.Account == targetId) sessions.TryRemove(open.Key, out _);
        return reply;
    }

    // ------------------------------------------------------------------ commander, item list, native save

    public Task<JsonNode> CommanderAsync(string? session, string? targetId = null) =>
        store.Read(state => Json(Target(state, Authenticate(state, session), targetId).Commander.Public()));

    public Task<JsonNode> CatalogAsync(string? session, string search = "", string? targetId = null) => store.Read(state => {
        var account = Target(state, Authenticate(state, session), targetId);
        var terms = (search ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var held = account.NativeSave?.Materials;
        var found = new List<CatalogEntry>();
        foreach (var row in state.Catalog) {
            if (found.Count == 5000) break;
            var haystack = row.Id + " " + row.Name + " " + row.Category;
            if (!Array.TrueForAll(terms, term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            // A native commander can only be given materials its save has a typed row for.
            if (held is not null && row.Category is not ("cargo" or "module")
                && !held.Any(material => material.Type == row.Category && Invariant(material.Id) == row.Id)) continue;
            found.Add(row);
        }
        return Wire.Tree(found.ToArray(), typeof(CatalogEntry[]))!;
    });

    public Task<JsonNode> EditAsync(string? session, string? targetId, InventoryEdit operation, JsonObject values, string version) {
        var arguments = (JsonObject)values.DeepClone();
        return store.Update(state => {
            var actor = Authenticate(state, session);
            var account = Target(state, actor, targetId);
            var granted = operation switch {
                InventoryEdit.Credits => state.Permissions.AllowPlayerCredits,
                InventoryEdit.Cargo => state.Permissions.AllowPlayerCargo,
                InventoryEdit.Materials => state.Permissions.AllowPlayerMaterials,
                InventoryEdit.Modules => state.Permissions.AllowPlayerShipEditing,
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            if (!granted && !IsAdministrator(actor)) throw new UnauthorizedAccessException(AppText.Get("OfflineWorkspace.Text388"));
            CheckVersion(account.Commander, version);
            if (operation == InventoryEdit.Cargo && account.NativeSave is { } save
                && !TextArgument(arguments, "itemId", 160).StartsWith("native-cargo-", StringComparison.Ordinal)) {
                AddNativeCargo(state, account, save, arguments);
                return Json(account.Commander.Public());
            }
            Mutate(state, account, operation, arguments);
            // The edited inventory must still give a complete savegame.
            _ = account.NativeSave?.SerializeCurrent(account);
            account.Commander.Revision = checked(account.Commander.Revision + 1);
            return Json(account.Commander.Public());
        });
    }

    public Task<JsonNode> ImportJournalAsync(string? session, string targetId, JsonObject commander, string version) {
        var document = (JsonObject)commander.DeepClone();
        return store.Update(state => Import(state, AdministratorTarget(state, session, targetId, version), document));
    }

    public Task<JsonNode> ExportNativeSaveAsync(string? session, string? targetId = null) => store.Read(state => {
        var account = Target(state, Authenticate(state, session), targetId);
        var save = account.NativeSave ?? throw new InvalidOperationException(AppText.Get("OfflineWorkspace.Text391"));
        return Wire.Tree(save.ExportCurrent(account), typeof(NativeCommanderSave))!;
    });

    public Task<JsonNode> ImportNativeSaveAsync(string? session, string targetId, NativeCommanderSave save, string version) {
        // A private copy, taken through the same JSON the state file uses.
        var shape = (JsonTypeInfo<NativeCommanderSave>)Wire.Json.GetTypeInfo(typeof(NativeCommanderSave));
        var incoming = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(save, shape), shape)
            ?? throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text392"));
        return store.Update<JsonNode>(state => {
            var account = AdministratorTarget(state, session, targetId, version);
            NativeIdentityAllocator.Ensure(state);
            if (account.NativeSave is { } replaced) {
                // Storage and vessel ids are never handed out twice, also across an import of an older save.
                var storageFloor = NativeStoredModule.HighWater(replaced);
                if (storageFloor > NativeStoredModule.HighWater(incoming)) incoming = incoming with { StorageSlotHighWater = storageFloor };
                var vesselFloor = HighestVesselId(replaced);
                if (vesselFloor > incoming.VesselIdHighWater) incoming = incoming with { VesselIdHighWater = vesselFloor };
            }
            var inventory = incoming.CreateInventory(account, checked(account.Commander.Revision + 1));
            incoming.ValidateCurrent(Probe(account, incoming, inventory));
            var backup = store.BackupNative(account);
            account.NativeSave = incoming;
            account.Commander = inventory;
            NativeProfileImport.KeepName(account);
            // Combat state belongs to the replaced save; reputation and the other ledgers stay.
            account.NativeCombat = new NativeCombatLedger();
            NativeNotoriety.Imported(account);
            account.NativeMaterialTrader = new NativeMaterialTraderLedger();
            account.NativeShipTradeIn = null;
            return new JsonObject {
                ["imported"] = true, ["backup"] = backup, ["commander"] = Json(account.Commander.Public()), ["gameIntegrationReady"] = false
            };
        });
    }

    // ------------------------------------------------------------------ shared checks (other partial files call the named ones)

    private static AccountState FindAccount(DatabaseState state, string id) {
        if (id is not null && state.Accounts.TryGetValue(id, out var account)) return account;
        throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text393"));
    }

    private AccountState Authenticate(DatabaseState state, string? token) {
        // A session is good while it is ours, unexpired, and its account still exists and is enabled. Looking never extends it.
        if (token is not null && sessions.TryGetValue(token, out var session) && session.Until > clock.GetUtcNow()
            && state.Accounts.TryGetValue(session.Account, out var account) && !account.Disabled && !state.IsSetAside(account)) return account;
        throw new LocalSessionException(AppText.Get("OfflineWorkspace.Text394"));
    }

    private static bool IsAdministrator(AccountState account) => account.Role == AccountRoles.Administrator;

    /// <summary>The signed-in caller, who must be an administrator.</summary>
    private AccountState Administrator(DatabaseState state, string? session) {
        var caller = Authenticate(state, session);
        RequireAdministrator(caller);
        return caller;
    }

    private static void RequireAdministrator(AccountState actor) {
        if (!IsAdministrator(actor)) throw new UnauthorizedAccessException(AppText.Get("OfflineWorkspace.Text395"));
    }

    /// <summary>The account an operation with an optional target acts on: the caller's own, or (administrators only) the named one.</summary>
    private static AccountState Target(DatabaseState state, AccountState actor, string? targetId) {
        if (string.IsNullOrEmpty(targetId) || targetId == actor.Id) return actor;
        // Role first: a player must not learn which ids exist.
        RequireAdministrator(actor);
        return FindAccount(state, targetId);
    }

    /// <summary>The preamble of an administrator's edit of a named account: session, role, account, version, in that order.</summary>
    private AccountState AdministratorTarget(DatabaseState state, string? session, string targetId, string version) {
        _ = Administrator(state, session);
        var target = FindAccount(state, targetId);
        CheckVersion(target.Commander, version);
        return target;
    }

    // Kept although the caller is always another enabled administrator today.
    private static void RequireAnotherAdministrator(DatabaseState state, AccountState target) {
        if (!IsAdministrator(target) || target.Disabled) return;
        foreach (var other in state.Accounts.Values)
            if (!ReferenceEquals(other, target) && IsAdministrator(other) && !other.Disabled) return;
        throw new InvalidOperationException(AppText.Get("OfflineWorkspace.Text396"));
    }

    /// <param name="localOwner">Only <see cref="OpenLocalOwnerSessionAsync"/>: every other caller is refused the reserved local-owner address
    /// (a pilot holding it would lock the owner's tools out and would not count for the first-registrant rule).</param>
    private static AccountState Register(DatabaseState state, string email, string name, string password, string role, bool localOwner = false) {
        var address = Clean(email, LongestEmail).ToLowerInvariant();
        if (!localOwner && string.Equals(address, LocalOwnerEmail, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationConflictException(AppText.Get("OfflineWorkspace.Text398"), "email_taken");
        var displayName = Clean(name, LongestAccountName);
        var acceptable = AccountRoles.IsValid(role) && address.Contains('@') && !address.Any(char.IsWhiteSpace)
            && password is { Length: >= ShortestPassword and <= LongestPassword } && !password.Any(char.IsControl);
        if (!acceptable) throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text397"));
        if (ByEmail(state, address) is not null)
            throw new RegistrationConflictException(AppText.Get("OfflineWorkspace.Text398"), "email_taken");
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var account = new AccountState {
            Email = address, DisplayName = displayName, Role = role,
            PasswordSalt = Convert.ToBase64String(salt), PasswordHash = Convert.ToBase64String(Derive(password, salt))
        };
        account.Commander.Name = displayName;
        state.Accounts.Add(account.Id, account);
        NativeIdentityAllocator.Ensure(state);
        return account;
    }

    // Strict: a password that is not valid UTF-16 (a lone surrogate) is refused with an ArgumentException, never replaced and hashed.
    private static readonly UTF8Encoding PasswordEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] DummySalt = RandomNumberGenerator.GetBytes(SaltBytes);

    /// <summary>Spends one password derivation and discards it: the function, parameters and refusals of a real check.</summary>
    private static void DummyVerify(string password) => _ = Derive(password, DummySalt);

    // PBKDF2-HMAC-SHA256 over the UTF-8 password. Existing state files and set_account_password.py depend on these parameters.
    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(PasswordEncoding.GetBytes(password), salt, PasswordRounds, HashAlgorithmName.SHA256, HashBytes);

    // A stopped local server cannot answer a login request. Read only its account headers,
    // without opening the store, running migrations, or creating a session.
    internal sealed record LocalAccountHeader(string? Email, string? Role, bool Disabled, string? PasswordSalt, string? PasswordHash);
    internal sealed record LocalAccessIndex(Dictionary<string, LocalAccountHeader?>? Accounts);
    private static readonly JsonSerializerOptions AccessJson = new(JsonSerializerDefaults.Web) { MaxDepth = 256, TypeInfoResolver = CoreJsonContext.Default };
    private static readonly LoginThrottle StartupThrottle = new();

    /// <param name="orOnlyPilot">Also accepts an ordinary account when it is the only pilot of the server (docs/release/LAUNCHER-PILOT-CREATION.md 3).</param>
    public static bool LocalAdministrator(Stream state, string email, string? password = null, bool orOnlyPilot = false) {
        var address = email.Trim().ToLowerInvariant();
        if (address.Length is 0 or > LongestEmail) return false;
        var index = JsonSerializer.Deserialize<LocalAccessIndex>(state, AccessJson);
        if (index?.Accounts is null) return false;
        var matches = index.Accounts.Values.Where(a => string.Equals(a?.Email, address, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches is not [{ Disabled: false, PasswordHash: { Length: > 0 } hash, PasswordSalt: { Length: > 0 } salt } account]) return false;
        if (account.Role != AccountRoles.Administrator && !(orOnlyPilot && OnlyPilot(index.Accounts, address))) return false;
        if (password is null) return true; // Visibility only. Commands require a nonempty password.
        if (password.Length is 0 or > LongestPassword) return false;
        StartupThrottle.Check(address);
        var verified = Verify(new AccountState { PasswordHash = hash, PasswordSalt = salt }, password);
        if (verified) StartupThrottle.Succeeded(address);
        else StartupThrottle.Failed(address);
        return verified;
    }

    /// <summary>True when the state holds no pilot besides <paramref name="email"/>: only that account and the machine's own owner account
    /// may exist. The launcher asks it before it creates a pilot by itself, so an existing pilot never gets an unasked-for neighbour.</summary>
    public static bool NoPilotBesides(Stream state, string email)
        => JsonSerializer.Deserialize<LocalAccessIndex>(state, AccessJson)?.Accounts is not { } accounts || OnlyPilot(accounts, email);

    private static bool OnlyPilot(Dictionary<string, LocalAccountHeader?> accounts, string email)
        => accounts.Values.All(a => string.Equals(a?.Email, email, StringComparison.OrdinalIgnoreCase)
            || string.Equals(a?.Email, LocalOwnerEmail, StringComparison.OrdinalIgnoreCase));

    private static bool Verify(AccountState account, string password) {
        byte[] salt, expected;
        try {
            salt = Convert.FromBase64String(account.PasswordSalt);
            expected = Convert.FromBase64String(account.PasswordHash);
        }
        catch (Exception unreadable) when (unreadable is FormatException or ArgumentNullException) { return false; }
        return CryptographicOperations.FixedTimeEquals(Derive(password, salt), expected);
    }

    /// <summary>Any account with this email, without letter case, set-aside records included (uniqueness); an empty email never matches.</summary>
    private static AccountState? ByEmail(DatabaseState state, string address) {
        if (string.IsNullOrEmpty(address)) return null;
        foreach (var account in state.Accounts.Values)
            if (account.Email.Length > 0 && string.Equals(account.Email, address, StringComparison.OrdinalIgnoreCase)) return account;
        return null;
    }

    /// <summary>The account a sign-in with this email reaches: as <see cref="ByEmail"/>, but never a set-aside record.</summary>
    private static AccountState? SignInAccount(DatabaseState state, string address) {
        if (string.IsNullOrEmpty(address)) return null;
        foreach (var account in state.Accounts.Values)
            if (account.Email.Length > 0 && string.Equals(account.Email, address, StringComparison.OrdinalIgnoreCase) && !state.IsSetAside(account)) return account;
        return null;
    }

    private static void CheckVersion(CommanderState commander, string? version) {
        if (!string.Equals(version, Invariant(commander.Revision), StringComparison.Ordinal)) throw new SaveConflictException();
    }

    // ------------------------------------------------------------------ sessions and replies

    private JsonNode OpenSession(string accountId, JsonNode shown) {
        var now = clock.GetUtcNow();
        foreach (var open in sessions)
            if (open.Value.Until <= now) sessions.TryRemove(open.Key, out _);
        var token = Wire.Secret();
        sessions[token] = (accountId, now + SessionLifetime);
        return new JsonObject { ["token"] = token, ["account"] = shown };
    }

    private static JsonNode Shown(AccountState account) => Json(account.Public());

    /// <summary>A new copy of a tree that is JSON already, written through the generated metadata.</summary>
    private static JsonNode Json(JsonNode value) => Wire.Tree(value, typeof(JsonNode))!;

    /// <summary>A reply shape as a new tree. A tree takes the overload above; only anonymous shapes reach the reflection resolver.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Anonymous reply shapes of the management surface need the reflection resolver; not reached from the NativeAOT entry points.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Anonymous reply shapes of the management surface need the reflection resolver; not reached from the NativeAOT entry points.")]
    private static JsonNode Json(object value) =>
        value is JsonNode tree ? Json(tree) : JsonSerializer.SerializeToNode(value, value.GetType(), Wire.Json)!;

    private static string Invariant(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static NativeCommanderSave RequireSave(AccountState account, string textKey) =>
        account.NativeSave ?? throw new InvalidOperationException(AppText.Get(textKey));

    // ------------------------------------------------------------------ argument readers

    /// <summary>Trimmed text of at most <paramref name="maximum"/> characters without control characters; anything else is refused.</summary>
    private static string Clean(string? value, int maximum) {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maximum || value!.Any(char.IsControl))
            throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text399"));
        return trimmed;
    }

    private static bool ValidItemId(string? value) =>
        value is { Length: >= 1 and <= 160 } && value.All(symbol => char.IsAsciiLetterOrDigit(symbol) || symbol is '_' or '-' or '.' or ':' or '$' or ';');

    private static string TextArgument(JsonObject arguments, string member, int maximum) =>
        Clean(arguments[member]?.GetValue<string>(), maximum);

    private static string TextArgumentOr(JsonObject arguments, string member, string fallback) =>
        arguments[member] is { } given ? Clean(given.GetValue<string>(), 40) : fallback;

    private static long IntegerArgument(JsonObject arguments, string member, long minimum, long maximum) {
        if (arguments[member] is JsonValue scalar) {
            long number;
            if (scalar.TryGetValue<long>(out var wide)) number = wide;
            else if (scalar.TryGetValue<int>(out var plain)) number = plain;
            else if (scalar.TryGetValue<uint>(out var unsigned)) number = unsigned;
            else throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text400") + member);
            if (number >= minimum && number <= maximum) return number;
        }
        throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text401") + member);
    }

    private static bool BooleanArgument(JsonObject arguments, string member) =>
        arguments[member] is JsonValue scalar && scalar.TryGetValue<bool>(out var flag)
            ? flag
            : throw new InvalidDataException(AppText.Get("OfflineWorkspace.Text402") + member);
}
