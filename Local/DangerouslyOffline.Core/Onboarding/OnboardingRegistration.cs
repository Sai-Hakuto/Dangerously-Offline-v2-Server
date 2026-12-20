using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Self-registration modes of the game port (server.json <c>online.registration.mode</c>).</summary>
public static class RegistrationModes
{
    public const string Off = "off", Invite = "invite", Open = "open";
    public static bool IsValid(string? mode) => mode is Off or Invite or Open;
}

/// <summary>Raised for a wrong or missing invite code; the endpoint counts it as a failed authentication for backoff.</summary>
public sealed class RegistrationInviteException() : UnauthorizedAccessException("The invite code is not valid.");

/// <summary>
/// The server does not accept new pilots now (server.json mode off, or the owner's live switch off): 403 with code <c>closed</c>. The text starts
/// with the one older launchers already show for a closed server; sign-in to existing accounts is never refused for this.
/// </summary>
public sealed class RegistrationClosedException(string? reason = null)
    : UnauthorizedAccessException("Registration is closed on this server." + (reason is null ? "" : " " + reason))
{
    public const string Code = "closed";
}

/// <summary>
/// Server-owned self-registration settings (server.json <c>online.registration</c>). Default: off. <see cref="InviteCode"/> is required
/// (16-128 printable characters) in invite mode; <see cref="OnboardingPack"/> optionally replaces the embedded default pack.
/// </summary>
public sealed record RegistrationSettings(string Mode = RegistrationModes.Off, string? InviteCode = null, string? OnboardingPack = null)
{
    public const int MinimumInviteLength = 16, MaximumInviteLength = 128;
    /// <summary>Never prints the invite code (records print every member by default).</summary>
    public override string ToString() => $"RegistrationSettings {{ Mode = {Mode}, InviteCode = {(InviteCode is null ? "none" : "set")}, OnboardingPack = {OnboardingPack ?? "embedded"} }}";
    public void Validate()
    {
        if (!RegistrationModes.IsValid(Mode)) throw new InvalidDataException("online.registration.mode must be off, invite or open.");
        if (Mode == RegistrationModes.Invite && (InviteCode is null || InviteCode.Length is < MinimumInviteLength or > MaximumInviteLength
            || InviteCode.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))))
            throw new InvalidDataException($"Invite registration needs online.registration.inviteCode of {MinimumInviteLength}-{MaximumInviteLength} printable characters without spaces.");
        if (OnboardingPack is not null && (string.IsNullOrWhiteSpace(OnboardingPack) || !Path.IsPathFullyQualified(OnboardingPack)))
            throw new InvalidDataException("online.registration.onboardingPack must be an absolute path.");
    }
    /// <summary>The configured pack, or the embedded default; validated and fails closed (a start that cannot build a Sidewinder save rejects
    /// the pack). The station check of each docked start is the registrar's (<see cref="OnboardingRegistrar"/>).</summary>
    public OnboardingPack LoadPack()
    {
        Validate();
        var pack = OnboardingPack is { } path ? global::DangerouslyOffline.Core.OnboardingPack.Load(path) : global::DangerouslyOffline.Core.OnboardingPack.Default;
        // Closed registration never builds a starter at startup: a data or client-build change that breaks a start must not stop the
        // owner's server. The administrator path still validates every starter save it creates.
        if (Mode != RegistrationModes.Off) OnboardingStarter.RequireStartsBuildable(pack);
        return pack;
    }
}

/// <summary>
/// The game-port registration gate: the live "accept new pilots" switch, strict request members, invite code (old configurations only:
/// constant-time over SHA256 digests, so length does not leak), then
/// <see cref="OfflineWorkspace.RegisterOnboardedAsync(string,string,string,OnboardingChoice,OnboardingPack)"/>, which checks the switch again
/// inside its transaction and makes the first pilot Administrator. Transport concerns (body cap, peer rate limit, HTTP status) stay in the server
/// endpoint. The switch (docs/release/RELEASE-ONBOARDING-SPEC.md 3.2) is the state member <see cref="DatabaseState.Registration"/>; while it is unset,
/// server.json <c>online.registration.mode</c> decides (open/invite: accepting, off: not). This gate keeps a copy of it in memory, refreshed by
/// every switch change and every registration, so the unauthenticated <c>onboarding</c> reply never reads the state file.
/// Every docked start is checked once against the server's galaxy data (<see cref="OnboardingStations"/>): with server.json open or invite at
/// construction, where no start left refuses to start (fail closed); with off, only when the switch first turns on, where no start left refuses the
/// switch instead and the server keeps running. A start that fails is logged, listed as unavailable with its reason and refused at registration.
/// </summary>
public sealed class OnboardingRegistrar
{
    private static readonly string[] Members = ["email", "password", "commanderName", "gender", "startId", "shipId", "inviteCode"];
    private readonly OfflineWorkspace workspace;
    private readonly byte[]? inviteDigest;
    private readonly Func<NativeReferencePrices?>? prices;
    private readonly Func<OnboardingStart, string?> stations;
    private readonly object startsGate = new();
    private IReadOnlyDictionary<string, string>? unavailableStarts;
    private string? startsError;
    private volatile bool accepting;
    private sealed record PilotOffer(OnboardingPack Pack, JsonObject Options);
    private volatile PilotOffer? localTestPilot;
    // Serialises the switch calls that set the memory copy, so the last commit and the memory agree (two racing admin calls).
    private readonly SemaphoreSlim switchGate = new(1, 1);
    public RegistrationSettings Settings { get; }
    public OnboardingPack Pack { get; }
    /// <summary>Starts that failed the station check, by id, with the reason (empty until checked: nothing is checked while registration was never on).</summary>
    public IReadOnlyDictionary<string, string> UnavailableStarts { get { lock (startsGate) return unavailableStarts ?? new Dictionary<string, string>(); } }
    public OnboardingRegistrar(OfflineWorkspace workspace, RegistrationSettings? settings, OnboardingPack? pack = null)
        : this(workspace, settings, pack, null, null) { }
    /// <param name="stations">The station check (null reason = offered); null: <see cref="OnboardingStations.FromWorkspace"/> of the workspace.</param>
    internal OnboardingRegistrar(OfflineWorkspace workspace, RegistrationSettings? settings, OnboardingPack? pack, Func<NativeReferencePrices?>? prices,
        Func<OnboardingStart, string?>? stations)
    {
        this.workspace = workspace; this.prices = prices;
        Settings = settings ?? new();
        Pack = pack ?? Settings.LoadPack();
        Settings.Validate();
        inviteDigest = Settings.Mode == RegistrationModes.Invite ? SHA256.HashData(Encoding.UTF8.GetBytes(Settings.InviteCode!)) : null;
        this.stations = stations ?? OnboardingStations.FromWorkspace(workspace.DirectoryPath);
        // server.json open/invite: checked now and fatal when no start is left, as before the live switch.
        if (ConfiguredAccepting) lock (startsGate) unavailableStarts = CheckStarts(Pack, this.stations);
        accepting = workspace.RegistrationAcceptingAsync(ConfiguredAccepting).GetAwaiter().GetResult();
        // Switched on live earlier while server.json says off: checked now, never fatal (a failure keeps registration closed, with its reason).
        if (accepting && !ConfiguredAccepting && EnsureStarts() is { } error)
            OfflineDiagnostics.Current?.Write("warning", "online.registration", "starts.unavailable",
                "The live registration switch is on, but no onboarding start can be offered; registration stays closed.",
                new Dictionary<string, string?> { ["reason"] = error });
    }

    /// <summary>Called at startup only, before the loopback listener starts. Existing workspaces keep the regular pack.
    /// Management always uses the regular pack, as does self-registration if the owner later reopens it.</summary>
    public async Task PrepareLocalTestPilotAsync()
    {
        if (Settings.Mode != RegistrationModes.Open || Settings.OnboardingPack is not null)
            throw new InvalidDataException("The local test pilot requires open registration and the default pack.");
        if (!await workspace.AwaitingFirstPilotAsync().ConfigureAwait(false))
        {
            await workspace.RepairLegacyTestPilotAsync().ConfigureAwait(false);
            return;
        }
        if (!accepting) return;
        var pack = OnboardingPack.LocalTestPilot();
        OnboardingStarter.RequireStartsBuildable(pack);
        localTestPilot = new(pack, BuildOptions(pack, CheckStarts(pack, stations)));
    }

    /// <summary>Checks every start; logs each one that is not offered; throws when none is left.</summary>
    private static IReadOnlyDictionary<string, string> CheckStarts(OnboardingPack pack, Func<OnboardingStart, string?> stations)
    {
        var unavailable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var start in pack.Starts)
        {
            if (stations(start) is not { } reason) continue;
            unavailable[start.Id] = reason;
            OfflineDiagnostics.Current?.Write("warning", "online.registration", "start.unavailable", "An onboarding start failed the station check and is not offered.",
                new Dictionary<string, string?> { ["start"] = start.Id, ["system"] = start.SystemAddress.ToString(CultureInfo.InvariantCulture),
                    ["market"] = start.Dock?.MarketId.ToString(CultureInfo.InvariantCulture), ["reason"] = reason });
        }
        if (unavailable.Count == pack.Starts.Count)
            throw new InvalidDataException("No onboarding start passes the station check: " + string.Join("; ", unavailable.Select(pair => pair.Key + ": " + pair.Value)));
        return unavailable;
    }

    /// <summary>
    /// The pack and station check of a gate that was not checked at construction (server.json off): run once, on the first need. Null when starts
    /// are offered; else the reason none is (kept: the pack and the galaxy data do not change while the server runs).
    /// </summary>
    private string? EnsureStarts()
    {
        lock (startsGate)
        {
            if (unavailableStarts is not null) return null;
            if (startsError is not null) return startsError;
            try
            {
                OnboardingStarter.RequireStartsBuildable(Pack);
                unavailableStarts = CheckStarts(Pack, stations);
                return null;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                // Any data problem of the pack or the galaxy files: kept, so an unauthenticated onboarding call never redoes the work.
                return startsError = error.Message;
            }
        }
    }

    /// <summary>The server.json default of the switch: open and invite accept, off does not.</summary>
    public bool ConfiguredAccepting => Settings.Mode != RegistrationModes.Off;
    /// <summary>The live switch as this gate last saw it (memory; the registration transaction reads the state itself).</summary>
    public bool Accepting => accepting;
    /// <summary>Registration is open right now: the switch is on and a start can be offered.</summary>
    public bool Enabled => accepting && (ConfiguredAccepting || EnsureStarts() is null);

    /// <summary>
    /// What the launcher's registration form needs. While not accepting: <c>{registration:"off", accepting:false}</c> (older launchers read "off" as
    /// closed); else the mode (open, or invite for an old invite configuration), <c>accepting:true</c>, <c>inviteRequired</c> and the choices.
    /// </summary>
    public JsonObject Options()
    {
        if (!Enabled) return new JsonObject { ["registration"] = RegistrationModes.Off, ["accepting"] = false };
        if (localTestPilot is { } pilot) return (JsonObject)pilot.Options.DeepClone();
        // The choices build and validate a starter save per ship; the unauthenticated endpoint serves a cached copy (refreshed at most
        // every OptionsLifetime, so a price-list change still shows up). The switch is read before the cache, never cached with it.
        var now = Environment.TickCount64;
        lock (optionsGate)
        {
            if (cachedOptions is null || now - cachedAt > (long)OptionsLifetime.TotalMilliseconds) { cachedOptions = BuildOptions(Pack, UnavailableStarts); cachedAt = now; }
            return (JsonObject)cachedOptions.DeepClone();
        }
    }
    internal static readonly TimeSpan OptionsLifetime = TimeSpan.FromMinutes(5);
    private readonly object optionsGate = new();
    private JsonObject? cachedOptions;
    private long cachedAt;
    /// <summary>The mode a launcher sees while accepting: invite only for an old invite configuration; the live switch over off reads as open.</summary>
    private string OpenMode => Settings.Mode == RegistrationModes.Invite ? RegistrationModes.Invite : RegistrationModes.Open;
    private JsonObject BuildOptions(OnboardingPack pack, IReadOnlyDictionary<string, string> unavailable)
    {
        var options = OfflineWorkspace.OnboardingOptions(pack, prices is null ? OfflineWorkspace.OnboardingPrices() : prices(), unavailable);
        var result = new JsonObject { ["registration"] = OpenMode, ["accepting"] = true, ["inviteRequired"] = inviteDigest is not null };
        foreach (var (key, value) in options.ToArray()) { options.Remove(key); result[key] = value; }
        return result;
    }

    /// <summary>
    /// Checks the gate before anything else: not accepting → <see cref="RegistrationClosedException"/>; then the members strictly; invite mode with a
    /// wrong or missing code → <see cref="RegistrationInviteException"/>; then registers (the switch is checked again inside the transaction).
    /// </summary>
    public async Task<JsonNode> RegisterAsync(JsonObject input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!accepting) throw new RegistrationClosedException();
        if (!ConfiguredAccepting && EnsureStarts() is { } none) throw new RegistrationClosedException(none);
        if (input.Any(pair => !Members.Contains(pair.Key, StringComparer.Ordinal))) throw new InvalidDataException("Unknown registration member.");
        if (inviteDigest is not null && !InviteMatches(Optional(input, "inviteCode"))) throw new RegistrationInviteException();
        var choice = new OnboardingChoice(Required(input, "gender"), Required(input, "startId"), Required(input, "shipId"));
        if (UnavailableStarts.TryGetValue(choice.StartId, out var unavailable))
            throw new InvalidDataException("That starting place is not available on this server: " + unavailable);
        Task<JsonNode> Register(OnboardingPack pack) => workspace.RegisterOnboardedAsync(Required(input, "email"), Required(input, "password"),
            Required(input, "commanderName"), choice, pack, prices ?? OfflineWorkspace.OnboardingPrices, ConfiguredAccepting);
        try
        {
            if (localTestPilot is not { } pilot) return await Register(Pack).ConfigureAwait(false);
            // Keep the in-memory gate in step with the same transaction that creates the pilot and closes registration.
            await switchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!accepting || localTestPilot is null) throw new RegistrationClosedException();
                var reply = await Register(pilot.Pack).ConfigureAwait(false);
                accepting = false;
                localTestPilot = null;
                return reply;
            }
            finally { switchGate.Release(); }
        }
        catch (RegistrationClosedException)
        {
            // The switch was turned off by something this gate did not see (another process, a restore): re-read it under the switch gate,
            // so a concurrent owner change and this refresh cannot leave the memory copy stale.
            await switchGate.WaitAsync().ConfigureAwait(false);
            try { accepting = await workspace.RegistrationAcceptingAsync(ConfiguredAccepting).ConfigureAwait(false); }
            finally { switchGate.Release(); }
            throw;
        }
    }

    /// <summary>Management API: the switch for an administrator session, <c>{accepting, source, mode}</c>.</summary>
    public Task<JsonNode> StatusAsync(string? session) => Switch(() => workspace.RegistrationStatusAsync(session, ConfiguredAccepting));
    /// <summary>Game-port admin route: the switch for an account already proved to be an administrator.</summary>
    public Task<JsonNode> StatusForAsync(string administratorId) => Switch(() => workspace.RegistrationStatusForAsync(administratorId, ConfiguredAccepting));

    /// <summary>
    /// Management API: sets the switch for an administrator session, live. Turning it on runs the start check first when it never ran (server.json
    /// off); with no start left it is refused (400) and nothing is written.
    /// </summary>
    public Task<JsonNode> SetAcceptingAsync(string? session, bool on)
        => Set(on, () => workspace.RegistrationStatusAsync(session, ConfiguredAccepting), () => workspace.SetRegistrationAcceptingAsync(session, on, ConfiguredAccepting));
    /// <summary>Game-port admin route: as <see cref="SetAcceptingAsync"/> for an account already proved to be an administrator.</summary>
    public Task<JsonNode> SetAcceptingForAsync(string administratorId, bool on)
        => Set(on, () => workspace.RegistrationStatusForAsync(administratorId, ConfiguredAccepting),
            () => workspace.SetRegistrationAcceptingForAsync(administratorId, on, ConfiguredAccepting));

    /// <param name="authorize">Checks the caller first (a non-administrator never learns the start check's reason); the write checks again.</param>
    private async Task<JsonNode> Set(bool on, Func<Task<JsonNode>> authorize, Func<Task<JsonNode>> write)
    {
        _ = await authorize().ConfigureAwait(false);
        if (on && !ConfiguredAccepting && EnsureStarts() is { } none)
            throw new InvalidDataException("New pilots cannot be accepted on this server: " + none);
        var reply = await Switch(write).ConfigureAwait(false);
        OfflineDiagnostics.Current?.Write("info", "online.registration", "accepting.changed", "The owner changed whether the server accepts new pilots.",
            new Dictionary<string, string?> { ["accepting"] = on ? "on" : "off" });
        return reply;
    }

    /// <summary>Runs one switch read or write and takes its answer as the memory copy, one call at a time.</summary>
    private async Task<JsonNode> Switch(Func<Task<JsonNode>> call)
    {
        await switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var reply = await call().ConfigureAwait(false);
            accepting = reply["accepting"]!.GetValue<bool>();
            reply["mode"] = Settings.Mode;
            return reply;
        }
        finally { switchGate.Release(); }
    }

    private bool InviteMatches(string? candidate)
        => candidate is { Length: > 0 and <= RegistrationSettings.MaximumInviteLength }
           && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)), inviteDigest);
    private static string Required(JsonObject input, string key) => Optional(input, key) ?? throw new InvalidDataException("Missing registration member: " + key);
    private static string? Optional(JsonObject input, string key)
    {
        if (input[key] is null) return null;
        if (input[key] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        throw new InvalidDataException("Registration member must be text: " + key);
    }
}
