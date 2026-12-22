using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Core;

/// <summary>
/// Blank starter commanders from the server onboarding pack (docs/ONBOARDING.md). These paths only ever create a save for an account
/// that has none; they never read, clone or change another account, and no existing save format changes.
/// </summary>
public sealed partial class OfflineWorkspace
{
    /// <summary>Commander names for self-registration: letters, digits, space and . _ ' - (3-32 characters, trimmed).</summary>
    private static readonly Regex CommanderNamePattern = new(@"^[\p{L}\p{N}][\p{L}\p{N} ._'-]{1,30}[\p{L}\p{N}]$", RegexOptions.CultureInvariant);
    private static readonly Lazy<NativeReferencePriceSource> onboardingPrices = new(NativeReferencePriceSource.FromEnvironment);

    /// <summary>
    /// Self-service registration: creates an account and its blank starter commander in one transaction (both or neither).
    /// The caller (the game-port registration gate, <see cref="OnboardingRegistrar"/>) has already checked the request members and the invite code.
    /// Inside the transaction (docs/release/RELEASE-ONBOARDING-SPEC.md 3.2): the live "accept new pilots" switch (<see cref="DatabaseState.Registration"/>,
    /// else <paramref name="acceptingWhenUnset"/>) refuses with <see cref="RegistrationClosedException"/>; the account becomes Administrator when it is
    /// the workspace's first pilot (<see cref="IsFirstPilot"/>), else Player, so of two racing first registrations exactly one is Administrator; a
    /// duplicate email or commander name, the reserved local-owner address, or a choice the pack does not offer or the server cannot build, is refused.
    /// </summary>
    public Task<JsonNode> RegisterOnboardedAsync(string email, string password, string commanderName, OnboardingChoice choice, OnboardingPack pack)
        => RegisterOnboardedAsync(email, password, commanderName, choice, pack, () => onboardingPrices.Value.Get());
    internal Task<JsonNode> RegisterOnboardedAsync(string email, string password, string commanderName, OnboardingChoice choice, OnboardingPack pack,
        Func<NativeReferencePrices?> prices, bool acceptingWhenUnset = true)
    {
        ArgumentNullException.ThrowIfNull(choice); ArgumentNullException.ThrowIfNull(pack);
        var name = CommanderName(commanderName);
        var (start, ship, gender) = choice.Resolve(pack);
        return store.Update(state =>
        {
            if (!Accepting(state, acceptingWhenUnset)) throw new RegistrationClosedException();
            var first = IsFirstPilot(state);
            if (pack.IsLocalTestPilot && !first) throw new RegistrationClosedException();
            var role = first ? AccountRoles.Administrator : AccountRoles.Player;
            RequireUniqueName(state, name, null);
            var account = Register(state, email, name, password, role);
            var commander = CreateStarter(state, account, start, ship, gender, pack, prices());
            if (pack.IsLocalTestPilot)
            {
                // All or nothing, even across two processes racing to register. Grant only the system permit, no rank.
                account.NativeProfile.SystemPermits.Add(52); // Founders World (Shinrarta Dezhra), NativeRankRewards
                account.NativeArx.TotalBalance = 100_000;
            }
            return Json(new { account = account.Public(), commander, start = start.Id, ship = ship.Id, gender });
        });
    }

    /// <summary>
    /// The first-registrant rule (D2: "the FIRST profile on a fresh server becomes admin"): the workspace holds no account at all except, at most,
    /// the machine's local owner account (<see cref="OpenLocalOwnerSessionAsync"/>, made by the owner key's tools; its password nobody knows and it
    /// never plays). This is stricter than "no enabled Administrator": a workspace that already has pilots never hands the role to a newcomer, even
    /// when its only administrator is the local owner or every administrator is disabled (the owner repairs roles with his own tools). Set-aside
    /// and disabled records count as accounts. The local-owner address cannot be registered (<see cref="Register"/>), so it cannot be faked.
    /// </summary>
    private static bool IsFirstPilot(DatabaseState state)
        => state.Accounts.Values.All(account => string.Equals(account.Email, LocalOwnerEmail, StringComparison.OrdinalIgnoreCase));

    internal Task<bool> AwaitingFirstPilotAsync() => store.Read(IsFirstPilot);

    /// <summary>The live switch: the state member when the owner has set it, else the server.json default.</summary>
    private static bool Accepting(DatabaseState state, bool whenUnset) => state.Registration?.Accepting ?? whenUnset;

    /// <summary>Reads the live switch without a session (the registration gate's start-up and refresh read; it reveals nothing else).</summary>
    internal Task<bool> RegistrationAcceptingAsync(bool whenUnset) => store.Read(state => Accepting(state, whenUnset));

    /// <summary>Administrator view of the switch: <c>{accepting, source}</c>, source "state" (set live) or "config" (server.json default).</summary>
    public Task<JsonNode> RegistrationStatusAsync(string? session, bool whenUnset) => store.Read<JsonNode>(state =>
    {
        _ = Administrator(state, session);
        return RegistrationReply(state, whenUnset);
    });

    /// <summary>Sets the switch for an administrator session (management API). Takes effect for the next registration; no restart.</summary>
    public Task<JsonNode> SetRegistrationAcceptingAsync(string? session, bool accepting, bool whenUnset)
        => store.Update<JsonNode>(state =>
        {
            _ = Administrator(state, session);
            state.Registration = UnknownMembers.Carry(state.Registration, new RegistrationState { Accepting = accepting });
            return RegistrationReply(state, whenUnset);
        });

    /// <summary>
    /// Sets the switch for an account the caller already proved to be an administrator (the game-port admin route signs in on every call):
    /// the role and the account are checked again inside the transaction.
    /// </summary>
    public Task<JsonNode> SetRegistrationAcceptingForAsync(string administratorId, bool accepting, bool whenUnset)
        => store.Update<JsonNode>(state =>
        {
            if (!state.Accounts.TryGetValue(administratorId, out var actor) || actor.Disabled || state.IsSetAside(actor))
                throw new LocalSessionException(AppText.Get("OfflineWorkspace.Text394"));
            RequireAdministrator(actor);
            state.Registration = UnknownMembers.Carry(state.Registration, new RegistrationState { Accepting = accepting });
            return RegistrationReply(state, whenUnset);
        });

    /// <summary>The switch as the game-port admin route reads it, for an account checked like <see cref="SetRegistrationAcceptingForAsync"/>.</summary>
    public Task<JsonNode> RegistrationStatusForAsync(string administratorId, bool whenUnset) => store.Read<JsonNode>(state =>
    {
        if (!state.Accounts.TryGetValue(administratorId, out var actor) || actor.Disabled || state.IsSetAside(actor))
            throw new LocalSessionException(AppText.Get("OfflineWorkspace.Text394"));
        RequireAdministrator(actor);
        return RegistrationReply(state, whenUnset);
    });

    private static JsonObject RegistrationReply(DatabaseState state, bool whenUnset) => new()
    {
        ["accepting"] = Accepting(state, whenUnset), ["source"] = state.Registration is null ? "config" : "state"
    };

    /// <summary>
    /// Administrator path: gives an existing account that has no native save yet (e.g. created with accounts/create) a blank starter
    /// commander from the pack. Refused when the account already has a save or any inventory. Unlike <see cref="InitializeNativeAsync"/>
    /// nothing is copied from another commander.
    /// </summary>
    public Task<JsonNode> InitializeStarterAsync(string? session, string targetId, OnboardingChoice choice, OnboardingPack pack)
        => InitializeStarterAsync(session, targetId, choice, pack, () => onboardingPrices.Value.Get());
    internal Task<JsonNode> InitializeStarterAsync(string? session, string targetId, OnboardingChoice choice, OnboardingPack pack, Func<NativeReferencePrices?> prices)
    {
        ArgumentNullException.ThrowIfNull(choice); ArgumentNullException.ThrowIfNull(pack);
        var (start, ship, gender) = choice.Resolve(pack);
        return store.Update(state =>
        {
            var caller = Authenticate(state, session);
            RequireAdministrator(caller);
            var account = FindAccount(state, targetId);
            var commander = CreateStarter(state, account, start, ship, gender, pack, prices());
            return Json(new { account = account.Public(), commander, start = start.Id, ship = ship.Id, gender });
        });
    }

    /// <summary>Starts, ships (with current availability) and policy of a pack, as the launcher renders them.</summary>
    /// <remarks>This administrator listing does not run the station check; the registration gate passes its result in
    /// (<see cref="OnboardingRegistrar.UnavailableStarts"/>), and a start listed there is shown unavailable with its reason.</remarks>
    public static JsonObject OnboardingOptions(OnboardingPack pack) => OnboardingOptions(pack, OnboardingPrices());
    /// <summary>The server price list the starter hulls are built from (EDO_REFERENCE_PRICES), or null when none is loaded.</summary>
    internal static NativeReferencePrices? OnboardingPrices() => onboardingPrices.Value.Get();
    internal static JsonObject OnboardingOptions(OnboardingPack pack, NativeReferencePrices? prices, IReadOnlyDictionary<string, string>? unavailableStarts = null)
    {
        var starts = new JsonArray();
        foreach (var start in pack.Starts)
        {
            var row = new JsonObject { ["id"] = start.Id, ["displayName"] = start.DisplayName, ["systemName"] = start.SystemName,
                ["stationName"] = start.StationName, ["docked"] = start.Dock is not null };
            string? reason = null;
            row["available"] = unavailableStarts?.TryGetValue(start.Id, out reason) != true;
            if (reason is not null) row["reason"] = reason;
            starts.Add(row);
        }
        var ships = new JsonArray();
        foreach (var (ship, unavailable) in OnboardingStarter.Availability(pack, prices))
        {
            var row = new JsonObject { ["id"] = ship.Id, ["displayName"] = ship.DisplayName, ["available"] = unavailable is null };
            if (unavailable is not null) row["reason"] = unavailable;
            ships.Add(row);
        }
        return new JsonObject
        {
            ["format"] = OnboardingPack.Format, ["packVersion"] = pack.Version,
            ["genders"] = pack.IsLocalTestPilot ? new JsonArray(OnboardingChoice.Female) : new JsonArray(OnboardingChoice.Male, OnboardingChoice.Female),
            ["starts"] = starts, ["ships"] = ships,
            ["startingCredits"] = pack.StartingCredits,
            ["commanderName"] = new JsonObject { ["minLength"] = 3, ["maxLength"] = 32, ["pattern"] = CommanderNamePattern.ToString() },
            ["password"] = new JsonObject { ["minLength"] = 8, ["maxLength"] = 256 }
        };
    }

    private static JsonNode CreateStarter(DatabaseState state, AccountState account, OnboardingStart start, OnboardingShip ship, string gender, OnboardingPack pack, NativeReferencePrices? prices)
    {
        if (account.NativeSave is not null) throw new InvalidOperationException("That account already has a commander; onboarding only creates new ones.");
        if (account.Disabled) throw new InvalidOperationException("That account is disabled.");
        if (account.Commander.Ships.Count > 0 || account.Commander.Cargo.Count > 0 || account.Commander.Materials.Count > 0 || account.Commander.Credits != 0)
            throw new InvalidOperationException("That account already holds inventory; onboarding only creates new commanders.");
        var built = OnboardingStarter.Build(account.NativeUserId, account.DisplayName, start, ship, gender, pack, prices);
        var (save, inventory) = OnboardingStarter.Validate(built, account);
        account.NativeSave = save; account.Commander = inventory;
        NativeFlightSuit.Issue(account);
        // Explicit new-commander tutorial policy of the pack; validated against the save just committed.
        account.NativeTutorial = new NativeTutorialUpdate
        {
            Version = account.Commander.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            NativeTutorial = new()
            {
                HasChosenStarterPack = true,
                Flight = new() { CurrentCheckpoint = 0, Complete = pack.TutorialsComplete },
                OnFoot = new() { CurrentCheckpoint = 0, Complete = pack.TutorialsComplete }
            }
        }.ValidateFor(account);
        // Same catalogue rows as native/initialize, so the management editor can list the zero-count materials.
        foreach (var row in save.Materials)
        {
            var id = row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!state.Catalog.Any(value => value.Id == id && value.Category == row.Type)) state.Catalog.Add(new(id, row.Name, row.Type));
        }
        return Json(inventory.Public());
    }

    private static string CommanderName(string? value)
    {
        var name = value?.Trim() ?? "";
        if (!CommanderNamePattern.IsMatch(name) || name.Contains("  ", StringComparison.Ordinal))
            throw new InvalidDataException("Commander names are 3-32 letters, digits, spaces or . _ ' - and start and end with a letter or digit.");
        return name;
    }

    /// <summary>A commander name may not repeat any account's display name or native commander name (case-insensitive).</summary>
    private static void RequireUniqueName(DatabaseState state, string name, string? exceptAccount)
    {
        if (state.Accounts.Values.Any(account => account.Id != exceptAccount && (string.Equals(account.DisplayName.Trim(), name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(account.Commander.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)
                || account.NativeSave is { } save && string.Equals(save.Profile.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))))
            throw new RegistrationConflictException("That commander name is already taken.", "name_taken");
    }
}
