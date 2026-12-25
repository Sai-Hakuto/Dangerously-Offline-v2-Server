using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

/// <summary>
/// Owns the online game sessions of this server process: one account, one lease token and one game data instance per session.
/// It admits sessions, hands each game call to the data of its session, keeps an account from being written by two parties
/// at once, and lets go of sessions that end, run out or fall silent.
/// </summary>
public sealed class OnlineGameHost : IAsyncDisposable
{
    /// <summary>
    /// All session times are monotonic timestamps of the host clock (<see cref="TimeProvider.GetTimestamp"/>), never wall time: an NTP step, a VM
    /// resume or a host sleep must not expire or silence every session at once (review 2026-11-20).
    /// </summary>
    private sealed class LiveSession(OnlineGameLease granted,OfflineGameData gameData,long openedTimestamp,TimeSpan lifetime,DateTimeOffset issued,string? layoutId)
    {
        internal OnlineGameLease Lease{get;}=granted;
        internal readonly string? LayoutId=layoutId;
        internal OfflineGameData Data{get;}=gameData;
        internal readonly RemoteIrcSession? Irc=granted.Mode==GameServerCapabilities.RemoteSolo ? new() : null;
        internal readonly SemaphoreSlim DataGate=new(1,1),WorldGate=new(1,1),IrcGate=new(1,1),OverlayGate=new(1,1);
        /// <summary>When the session was opened (a restored lease: when this process restored it); the lease ends <see cref="Lifetime"/> later.</summary>
        internal readonly long OpenedTimestamp=openedTimestamp;
        /// <summary><see cref="LeaseLifetime"/> for a new lease; what was left of it for a lease restored after a restart (never more).</summary>
        internal readonly TimeSpan Lifetime=lifetime;
        /// <summary>Wall time the lease was first issued, kept unchanged across restarts (the live lease file, docs/LEASE-RESTART.md).</summary>
        internal readonly DateTimeOffset Issued=issued;
        /// <summary>SHA-256 of the bearer, the key of the live lease file.</summary>
        internal readonly string TokenSha256=LiveLeaseStore.Hash(granted.Token);
        /// <summary>The last invoke call of any kind (the launcher's empty exchange polls and terminal keep-alives included).</summary>
        internal long LastSeenTimestamp=openedTimestamp;
        /// <summary>The game's own last sign of life while playing: an exchange that carried datagrams, or the end of a data call once armed.
        /// <see cref="NotArmed"/>: no datagram since the last commander login (loading, the main menu). See <see cref="GameSilenceLimit"/>.</summary>
        internal long LastGameTrafficTimestamp=NotArmed;
        internal volatile bool Closed,Closing,Playing;
        /// <summary>Client ports this session sent datagrams from, in the order of first use; never more than <see cref="ClientPortLimit"/>.</summary>
        internal readonly List<ushort> PortsUsed=new(ClientPortLimit);
        /// <summary>The datagram recorder has this session's keys; read and written under the world gate.</summary>
        internal bool KeysRecorded;
    }
    /// <summary>
    /// A lease read back from the live lease file at start (docs/LEASE-RESTART.md) that no game call has claimed yet. It has no game data: the
    /// first data or exchange call with its bearer rebuilds the session (<see cref="ClaimAsync"/>). It holds a seat like a session, ends with
    /// what was left of its lifetime, and lapses when no game call claims it within <see cref="RestoreClaimWindow"/>.
    /// </summary>
    private sealed class RestoredLease(PersistedLease stored,long restoredTimestamp,TimeSpan lifetime)
    {
        internal PersistedLease Stored{get;}=stored;
        internal readonly long OpenedTimestamp=restoredTimestamp;
        internal readonly TimeSpan Lifetime=lifetime;
        /// <summary>The restore, then every game call (data or exchange) that tried to claim it.</summary>
        internal long LastSeenTimestamp=restoredTimestamp;
    }
    private const int ClientPortLimit=4;
    private static readonly TimeSpan LeaseLifetime=TimeSpan.FromHours(12);
    /// <summary>A restored lease that no game call claims for this long (from the restore, then from its last claim attempt) is dropped. Longer than
    /// the 30 s call rule: the game's tunnel retries a lost server with a growing pause (up to 10 s) and the listener starts after the host.</summary>
    internal static readonly TimeSpan RestoreClaimWindow=TimeSpan.FromMinutes(2);
    /// <summary>A session without any invoke call for this long is closed (the launcher's tunnel polls every ~10 ms while the game runs).</summary>
    internal static readonly TimeSpan CallSilenceLimit=TimeSpan.FromSeconds(30);
    /// <summary>
    /// POLICY (2026-11-20, stale onlinePlayers after the client dropped a session): a playing session whose game sent no datagram and finished
    /// no data call for this long is closed like a disconnect, even while the launcher's tunnel keeps polling with empty exchanges. 60 s is the
    /// protocol's own give-up time: the server's reliable outbox (LocalReplicationSession, EdServerReliableOutbox maximumLifetime) expires and
    /// revokes the peer when a letter stays unacknowledged that long, and a connected client sends at least every second (send-idle timer,
    /// Native4C1B140). Armed only by a datagram after the commander login (loading and the main menu are not counted) and never while a data or
    /// exchange call of the session is still running (a 53 s mission board stalled the datagrams for 61 s on TEST, run d6c8d192).
    /// </summary>
    internal static readonly TimeSpan GameSilenceLimit=TimeSpan.FromSeconds(60);
    /// <summary>The game-traffic stamp of a session that is not armed.</summary>
    private const long NotArmed=long.MinValue;
    private readonly TimeProvider clock;
    private bool Expired(LiveSession session)=>clock.GetElapsedTime(session.OpenedTimestamp)>=session.Lifetime;
    private bool Lapsed(RestoredLease lease)=>clock.GetElapsedTime(lease.OpenedTimestamp)>=lease.Lifetime
        ||clock.GetElapsedTime(Interlocked.Read(ref lease.LastSeenTimestamp))>RestoreClaimWindow;
    /// <summary>The live lease file (EDO_LEASE_PERSIST); null when leases are kept in memory only.</summary>
    private readonly LiveLeaseStore? leaseStore;
    /// <summary>Restored leases not claimed yet, by the SHA-256 of their bearer. Changed only under <see cref="admission"/>.</summary>
    private readonly ConcurrentDictionary<string,RestoredLease> restored=new(StringComparer.Ordinal);
    /// <summary>Set by <see cref="DisposeAsync"/>: from then on the file keeps <see cref="retainedAtStop"/> minus revoked leases, because the
    /// sessions closed by the shutdown itself are not revoked (they come back after the restart).</summary>
    private bool stopping;
    private List<PersistedLease>? retainedAtStop;
    /// <summary>Set by a failed restore: the file is left as it is until the first real change writes the whole set again.</summary>
    private bool keepFileUntilChange;
    /// <summary>Time since the session's last game traffic; null when it is not armed.</summary>
    private TimeSpan? SinceGameTraffic(LiveSession session)
        =>Interlocked.Read(ref session.LastGameTrafficTimestamp) is var last&&last!=NotArmed ? clock.GetElapsedTime(last) : null;
    /// <summary>Sessions released by <see cref="CloseAsync"/> (each one once, whichever path closed it).</summary>
    internal int SessionsReleased;
    private const ushort ChannelPort=46001,MissionPort=46002,FirstPeerPort=47000,LastPeerPort=57000;
    private const string LoginPath="/2.0/elite/commander/login",CommanderLogoutPath="/2.0/elite/commander/logout",UserLogoutPath="/2.0/elite/user/logout";
    /// <summary>The key of this machine's owner (admin-access.json): with it a loopback launcher opens an account without a password.</summary>
    private readonly string ownerKey;
    /// <summary>Where the bootstrapper leaves the launch receipts of offline games; null when the server has no artifacts folder.</summary>
    private readonly string? receiptFolder;
    /// <summary>Owner assumed for a launch receipt that names no account: the workspace's only playable account, if it has exactly one.</summary>
    private readonly string? receiptOwner;
    /// <summary>One lock per account, taken by its game data calls and by management edits of it.</summary>
    private readonly ConcurrentDictionary<string,SemaphoreSlim> accountLocks=new(StringComparer.Ordinal);
    private readonly OfflineWorkspace saves;
    private readonly SharedWorldDirectory? world;
    private readonly OnlineServerOptions options;
    /// <summary>R3 (docs/R3-SESSION-WORKER-SPEC.md): every session's replication roles run their game logic on a worker, on unless
    /// EDO_SESSION_WORKER is 0/off/false (the rollback to the synchronous path). Read once, at host start.</summary>
    private readonly LocalSessionWorkerSettings sessionWorker=LocalSessionWorkerSettings.FromEnvironment(defaultEnabled:true);
    // The owner-installed layout pair is served locally on the pilot PC. Its identifier
    // uses the existing modSetId transport without offering any package for download.
    internal string? LayoutSetId { get; private set; }
    internal const string LayoutSuspendsModsMessage="Server mods are suspended: this server requires the galaxy systems (layout-337574).";
    internal void LoadLayoutSet(string dataRoot)
    {
        // Program loads the pin after lease restoration and before serving requests. Drop
        // incompatible seats immediately, including transitions to or from a stock galaxy.
        admission.Wait();
        try
        {
            LayoutSetId=ReadLayoutSet(dataRoot);
            DropRestored(restored.Where(pair=>pair.Value.Stored.LayoutId!=LayoutSetId).Select(pair=>pair.Key),"layout-changed");
        }
        finally{admission.Release();}
    }
    private string? ReadLayoutSet(string dataRoot)
    {
        var path=Path.Combine(dataRoot,"layout-337574.sha256");
        string id;
        try { id=File.ReadAllText(path).Trim(); }
        catch(FileNotFoundException) { return null; }
        catch(DirectoryNotFoundException) { return null; }
        if(options.Mode!=GameServerCapabilities.RemoteSolo||id.Length!=64||
            !id.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidDataException("Expected a private 337574 layout digest (64 lowercase hex characters) on a remote-solo server.");
        // Owner 2026-12-18: the layout requirement wins and never stops the server. An S1 store (EDO_SERVER_MODS, read once at start,
        // so an administrator's toggle arrives here on the restart that applies it) is suspended, with or without packages: its routes
        // go and connect checks only the layout id. The on-disk store and its switch stay intact; removing the layout file brings it back.
        if(Mods is {} suspended)
            OfflineDiagnostics.Current?.Write("warning","online.mods","mods.suspended",LayoutSuspendsModsMessage,
                new Dictionary<string,string?>{["revision"]=suspended.Active.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["packages"]=suspended.Active.Packages.ToString(System.Globalization.CultureInfo.InvariantCulture)});
        Mods=null;
        return id;
    }

    /// <summary>Report the preinstalled pair or the active downloadable set on each call.</summary>
    public GameServerCapabilities Capabilities
    {
        get
        {
            var plain=GameServerCapabilities.ForServer(options.Mode,options.PlayerLimit);
            if(LayoutSetId is {} id)return plain with
            {
                Features=[..plain.Features,GameServerCapabilities.ServerModsFeature,"preinstalled-layout-337574-v1"],
                ModSet=new(1,id,id,0,0,true,true)
            };
            if(Mods is not {} mods)return plain;
            var set=mods.Active;
            return plain with
            {
                Features=[..plain.Features,GameServerCapabilities.ServerModsFeature],
                ModSet=new(set.Revision,set.GameplaySetId,set.ManifestSha256,set.Packages,set.Bytes,false,set.Lab)
            };
        }
    }
    private readonly ConcurrentDictionary<string,LiveSession> sessions=new(StringComparer.Ordinal);
    private readonly SemaphoreSlim admission=new SemaphoreSlim(1,1);
    private readonly CancellationTokenSource hostStopping=new CancellationTokenSource();
    private readonly Task sweep;
    /// <summary>The personal terminal's event log for this process (TerminalConcept API-CONTRACT.md 6; the epoch changes with the process). Every
    /// session store publishes to it after its commits; <c>/game/events</c> streams it.</summary>
    public TerminalEventBus Events{get;}
    /// <summary>The personal terminal's read API (Kind <c>overlay</c> of <c>/game/invoke</c>), with its per-account rate limits.</summary>
    public TerminalApi Terminal{get;}
    /// <summary>The TEST-only game datagram recorder (docs/PACKET-RECORDER-SPEC.md); null unless EDO_RECORD_DATAGRAMS=1. The host disposes it.</summary>
    internal DatagramRecorder? Recorder{get;init;}
    /// <param name="leaseFile">The live lease file (EDO_LEASE_PERSIST, docs/LEASE-RESTART.md): leases are written there and the ones still valid
    /// are restored from it now. Null: leases live in memory only and a restart ends them all.</param>
    public OnlineGameHost(OfflineWorkspace workspace,string localKey,string? artifactsRoot=null,OnlineServerOptions? options=null,TimeProvider? clock=null,
        string? leaseFile=null):this(workspace,localKey,artifactsRoot,options,clock,leaseFile,null){}
    /// <param name="restoreFault">Test seam: runs at the start of the lease restore; an exception it throws is a failed restore.</param>
    internal OnlineGameHost(OfflineWorkspace workspace,string localKey,string? artifactsRoot,OnlineServerOptions? options,TimeProvider? clock,
        string? leaseFile,Action? restoreFault)
    {
        var chosen=options??new OnlineServerOptions();
        chosen.Validate();
        this.options=chosen;
        this.clock=clock??TimeProvider.System;
        saves=workspace;
        ownerKey=localKey;
        receiptFolder=artifactsRoot;
        // Session data picks up the current bus when it is created, so the bus exists before any session can.
        Events=new TerminalEventBus();
        TerminalEventBus.Current=Events;
        Terminal=new TerminalApi(Events,TerminalApi.ReleaseLabel(workspace.DirectoryPath));
        // F2 (GROUND-CONFLICT-ZONES.md "Settlement height"): learned settlement anchors persist beside the galaxy discoveries.
        DangerouslyOffline.Core.NativeSettlementAnchors.AttachWorkspace(workspace.DirectoryPath);
        if(chosen.Mode==GameServerCapabilities.Shared)world=new SharedWorldDirectory();
        receiptOwner=OnlyPlayableAccount(workspace.DirectoryPath);
        if(leaseFile is not null)
        {
            leaseStore=new LiveLeaseStore(leaseFile);
            // Restoring is a convenience: whatever goes wrong, the host starts with no restored lease rather than not at all.
            try{restoreFault?.Invoke();RestoreLeases();}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                // The file is left as it is: a transient failure (an unreadable workspace for a moment) must not discard the stored leases. It is
                // rewritten by the next real change (a grant or a close), and a stop with no change in between does not touch it.
                restored.Clear();
                keepFileUntilChange=true;
                OfflineDiagnostics.Current?.Write("warning","online.session","lease.restore-failed",
                    "Restoring live leases failed; the host starts without them and leaves the lease file as it is until the next change.",exception:error);
            }
        }
        sweep=Task.Run(SweepAsync);   // off any caller's synchronization context
    }
    /// <summary>Registered server setting (GameSettingsRegistry): off unless 1/on/true. On: live leases are kept in <see cref="LiveLeaseStore.FileName"/>
    /// in the data root and survive a server restart (docs/LEASE-RESTART.md). Off by default: a client runtime without the reconnecting tunnel
    /// never claims its restored lease, which would then hold its seat (and block an admin settings apply) for the claim window after every restart.</summary>
    public const string LeasePersistVariable="EDO_LEASE_PERSIST";
    /// <summary>The live lease file for this data root, or null unless <see cref="LeasePersistVariable"/> turns persistence on.</summary>
    public static string? LeaseFileFor(string dataRoot,string? setting)
        =>setting?.Trim().ToLowerInvariant() is "1" or "on" or "true" ? Path.Combine(dataRoot,LiveLeaseStore.FileName) : null;
    /// <summary>The session mode members a lease of this host carries (remote solo: mode and protocol; shared: none).</summary>
    private (string? Mode,int? Protocol) LeaseMode=>options.Mode==GameServerCapabilities.RemoteSolo
        ? (GameServerCapabilities.RemoteSolo,GameServerCapabilities.CurrentProtocol) : (null,null);
    /// <summary>
    /// Start: reads the live lease file and keeps, as unclaimed restored leases, those that are still valid: issued in the past and less than
    /// <see cref="LeaseLifetime"/> ago by the wall clock (a clock that went back drops the lease rather than extend it), of this host's mode, of an
    /// enabled account with a native save and the same native user, one per account (the newest), within the player limit. The file is then
    /// rewritten with exactly the kept ones. Every drop is logged with its reason.
    /// </summary>
    private void RestoreLeases()
    {
        var stored=leaseStore!.Load();
        var now=clock.GetUtcNow();
        var restoredAt=clock.GetTimestamp();
        var (mode,protocol)=LeaseMode;
        Dictionary<string,(bool Playable,uint NativeUser)> accounts;
        var state=new StateStore(saves.DirectoryPath);
        try
        {
            accounts=state.Read(database=>database.Accounts.Values.ToDictionary(row=>row.Id,
                row=>(!row.Disabled&&row.NativeSave is not null&&!database.IsSetAside(row),row.NativeUserId),StringComparer.Ordinal)).GetAwaiter().GetResult();
        }
        finally{state.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        foreach(var lease in stored.OrderByDescending(row=>row.IssuedUnixMilliseconds))
        {
            // A damaged issue time must never throw here: the host would fail to start on every restart.
            var age=lease.IssueInRange ? now-lease.Issued : TimeSpan.MinValue;
            string? refused=!lease.IssueInRange ? "issue-time-invalid"
                : age<TimeSpan.Zero ? "clock-behind-issue"
                : age>=LeaseLifetime ? "expired"
                : lease.Mode!=mode||lease.ProtocolVersion!=protocol ? "mode-changed"
                : !accounts.TryGetValue(lease.AccountId,out var row)||!row.Playable ? "account-unavailable"
                : row.NativeUser!=lease.NativeUserId ? "native-user-changed"
                : restored.Values.Any(other=>other.Stored.AccountId==lease.AccountId) ? "older-lease-of-account"
                : restored.Count>=options.PlayerLimit ? "player-limit"
                : restored.ContainsKey(lease.TokenSha256) ? "duplicate"
                : null;
            if(refused is not null)
            {
                OfflineDiagnostics.Current?.Write("info","online.session","lease.not-restored","A stored live lease was not restored.",
                    new Dictionary<string,string?>{["account"]=lease.AccountId,["reason"]=refused});
                continue;
            }
            restored[lease.TokenSha256]=new RestoredLease(lease,restoredAt,LeaseLifetime-age);
            OfflineDiagnostics.Current?.Write("info","online.session","lease.restored",
                "A live lease survived the restart; the first game call with its bearer rebuilds the session.",
                new Dictionary<string,string?>{["account"]=lease.AccountId,
                    ["remainingMinutes"]=((long)(LeaseLifetime-age).TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture)});
        }
        PersistLeases();
    }
    /// <summary>
    /// Writes the live lease file: every open session (not closing or closed) and every unclaimed restored lease. While the host stops, the set
    /// taken at the stop is written instead, less <paramref name="revoked"/>. Called only under <see cref="admission"/> (or from the constructor);
    /// a failed write is logged and never fails the caller: the leases in memory stay authoritative, and the next change writes the whole set again.
    /// </summary>
    private void PersistLeases(IReadOnlyCollection<string>? revoked=null)
    {
        if(leaseStore is null)return;
        keepFileUntilChange=false;
        List<PersistedLease> rows;
        if(stopping&&retainedAtStop is not null)
        {
            if(revoked is {Count:>0})retainedAtStop.RemoveAll(row=>revoked.Contains(row.TokenSha256));
            rows=retainedAtStop;
        }
        else rows=CurrentLeases();
        try{leaseStore.Save(rows);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","online.session","lease.store-failed",
                "The live lease file could not be written; leases in memory are unchanged and the file is written again at the next change.",exception:error);
        }
    }
    private List<PersistedLease> CurrentLeases()
    {
        var rows=new List<PersistedLease>();
        foreach(var session in sessions.Values)
        {
            if(session.Closed||session.Closing)continue;
            var lease=session.Lease;
            rows.Add(new(session.TokenSha256,lease.AccountId,lease.RunId,lease.NativeUserId,lease.Mode,lease.ProtocolVersion,session.Issued.ToUnixTimeMilliseconds(),session.LayoutId));
        }
        rows.AddRange(restored.Values.Select(lease=>lease.Stored));
        return rows;
    }
    /// <summary>The unclaimed restored lease of this bearer, when it is still valid.</summary>
    private RestoredLease? PendingFor(string? token)
    {
        if(restored.IsEmpty||token is not {Length:64}||!token.All(Uri.IsHexDigit))return null;
        return restored.TryGetValue(LiveLeaseStore.Hash(token),out var lease)&&lease.Stored.LayoutId==LayoutSetId&&!Lapsed(lease) ? lease : null;
    }
    /// <summary>Drops restored leases (under <see cref="admission"/>) and rewrites the file when any was dropped.</summary>
    private void DropRestored(IEnumerable<string> hashes,string reason)
    {
        var dropped=new List<string>();
        foreach(var hash in hashes.ToArray())
            if(restored.TryRemove(hash,out var lease))
            {
                dropped.Add(hash);
                OfflineDiagnostics.Current?.Write("info","online.session","lease.restored-dropped","A restored live lease was dropped before any game call claimed it.",
                    new Dictionary<string,string?>{["account"]=lease.Stored.AccountId,["reason"]=reason});
            }
        if(dropped.Count>0)PersistLeases(dropped);
    }
    /// <summary>The id of the single enabled account with a native save in the workspace state; null when there is none or more than one.</summary>
    private static string? OnlyPlayableAccount(string directory)
    {
        var state=new StateStore(directory);
        try
        {
            return state.Read(database=>
            {
                string? found=null;
                foreach(var account in database.Accounts.Values)
                {
                    if(account.Disabled||account.NativeSave is null||database.IsSetAside(account))continue;
                    if(found is not null)return null;
                    found=account.Id;
                }
                return found;
            }).GetAwaiter().GetResult();
        }
        finally{state.DisposeAsync().AsTask().GetAwaiter().GetResult();}
    }
    /// <summary>
    /// Launcher card (route <c>summary</c>): credentials checked like <c>connect</c>, read-only, no lease (so it works while the account
    /// plays). Station names come from the galaxy station pack (the onboarding rule: EDO_GALAXY_PACK, else {workspace}/native-resources/galaxy).
    /// </summary>
    public Task<JsonNode> SummaryAsync(string email,string password,string? client=null)=>saves.CommanderSummaryAsync(email,password,
        system=>SummaryGalaxy()?.GetSystem(system)?.Name,
        (system,market)=>SummaryGalaxy()?.GetStations(system).FirstOrDefault(station=>station.MarketId==market)?.StationName,client,PilotEditorAvailable(client));
    private DangerouslyOffline.Core.Galaxy.GalaxyStore? summaryGalaxy;
    private bool summaryGalaxyOff;
    /// <summary>Read-only packs, no discoveries files (the onboarding station check's rule); null when EDO_GALAXY_PACK is off.</summary>
    private DangerouslyOffline.Core.Galaxy.GalaxyStore? SummaryGalaxy()
    {
        if(summaryGalaxyOff)return null;
        var setting=Environment.GetEnvironmentVariable(DangerouslyOffline.Core.Galaxy.GalaxyStore.Variable);
        if(setting?.Trim().ToLowerInvariant() is "off" or "0" or "false"){summaryGalaxyOff=true;return null;}
        return LazyInitializer.EnsureInitialized(ref summaryGalaxy,()=>new(setting is {Length:>0}?setting.Trim()
            :Path.Combine(saves.DirectoryPath,"native-resources",DangerouslyOffline.Core.Galaxy.GalaxyStore.DirectoryName),null));
    }
    /// <summary>Alarm mode (EDO_ALARM_MODE, docs/ALARM-MODE.md): the failed-login counter and the commander rescue. On by default; read from the
    /// environment, a test may set it before the first session.</summary>
    public bool AlarmMode{get;set;}=NativeAlarmMode.FromEnvironment();
    /// <summary>A game session of the account is open (any state, playing or not) or a restored lease of it waits for its claim.</summary>
    private bool AccountOnline(string account)=>sessions.Values.Any(value=>!value.Closed&&value.Lease.AccountId==account)
        ||restored.Values.Any(lease=>lease.Stored.AccountId==account&&!Lapsed(lease));
    /// <summary>
    /// Alarm-mode status (route <c>alarm</c>, operation status; docs/ALARM-MODE.md section 5): credentials checked like <c>summary</c>, read-only,
    /// works while the account plays. 404 unavailable while the switch is off.
    /// </summary>
    public async Task<JsonNode> AlarmStatusAsync(string email,string password,string? client)
    {
        if(!AlarmMode)throw new NativeAlarmException(404,"unavailable","Alarm mode is off.");
        var account=await SignedInAccountAsync(email,password,client);
        var online=AccountOnline(account);
        await using var state=new StateStore(saves.DirectoryPath);
        return await state.Read(database=>
        {
            if(!database.Accounts.TryGetValue(account,out var row))throw new NativeAlarmException(409,"no_save","The commander has no save to rescue.");
            var ledger=row.NativeAlarm;
            // Wall time, like the stored attempt (OfflineGameData.UnixNow), not the host's monotonic session clock.
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var failures=NativeAlarmLogins.Effective(ledger,now,online);
            JsonNode? last=ledger?.LastRescue is {} rescue?new JsonObject{["requestId"]=rescue.RequestId,["at"]=rescue.At,["marketId"]=rescue.Market,
                ["stationName"]=rescue.StationName,["systemName"]=rescue.SystemName,["sidewinderId"]=rescue.SidewinderId}:null;
            return (JsonNode)new JsonObject{["schema"]=1,["loginFailures"]=failures,["offerAlarm"]=failures>=NativeAlarmMode.OfferThreshold,
                ["offerThreshold"]=NativeAlarmMode.OfferThreshold,["pendingLogin"]=ledger?.PendingSince is not null,["online"]=online,["lastRescue"]=last};
        });
    }
    /// <summary>
    /// Alarm-mode rescue (route <c>alarm</c>, operation rescue; docs/ALARM-MODE.md sections 5-7): credentials checked like <c>summary</c>; refused
    /// while the account has a session, an unclaimed restored lease or a running local offline game. The check and the rescue run under the
    /// admission gate and the account lock, so a connect cannot slip in between. <paramref name="stations"/> replaces the served candidates (tests).
    /// </summary>
    public async Task<JsonNode> AlarmRescueAsync(string email,string password,string? client,bool dryRun,string? requestId,
        IEnumerable<NativeAlarmStation>? stations=null)
    {
        if(!AlarmMode)throw new NativeAlarmException(404,"unavailable","Alarm mode is off.");
        if(!dryRun&&!NativeAlarmMode.ValidRequestId(requestId))throw new NativeAlarmException(409,"request_id_required","An executed rescue needs a requestId of 8-64 characters [A-Za-z0-9_-].");
        var account=await SignedInAccountAsync(email,password,client);
        if(dryRun)
        {
            // Read-only: no admission gate and no account lock (a slow candidate scan never blocks connects); the online refusal still applies.
            if(AccountOnline(account))throw new NativeAlarmException(409,"online","The commander is in a game session; close the game first.");
            var preview=NewGameData(account,null);
            try{return await preview.AlarmRescueAsync(false,null,stations);}
            finally{await preview.DisposeAsync();}
        }
        await admission.WaitAsync();
        try
        {
            var accountLock=LockOf(account);
            await accountLock.WaitAsync();
            try
            {
                if(AccountOnline(account))throw new NativeAlarmException(409,"online","The commander is in a game session; close the game first.");
                try{RefuseWhileOfflineGameRuns(account);}
                catch(ManagementBusyException){throw new NativeAlarmException(409,"online","A local offline game of this commander is running; close it first.");}
                var data=NewGameData(account,null);
                try{return await data.AlarmRescueAsync(true,requestId,stations);}
                finally{await data.DisposeAsync();}
            }
            finally{accountLock.Release();}
        }
        finally{admission.Release();}
    }
    /// <summary>The server admin tab (docs/SERVER-ADMIN-TAB.md); null when this install has no staged settings to manage.</summary>
    public DangerouslyOffline.Core.Settings.ServerSettingsAdmin? Admin{get;set;}
    /// <summary>Server-owned mod sets, S1 (docs/mods/SERVER-MODS-S1.md); null unless EDO_SERVER_MODS is on (remote solo only). Set by Program before the listener starts.</summary>
    public DangerouslyOffline.Core.Mods.ServerModStore? Mods{get;set;}
    /// <summary>The account of a sign-in that opens no game lease (<c>/game/mods/session</c>): the credentials checked as connect checks them; the
    /// management session behind the check never outlives this call.</summary>
    public async Task<string> SignedInAccountAsync(string email,string password,string? client)
    {
        var signedIn=await saves.LoginAsync(email,password,client);
        var credentialCheck=signedIn["token"]!.GetValue<string>();
        try{return signedIn["account"]!["id"]!.GetValue<string>();}
        finally{saves.Logout(credentialCheck);}
    }
    /// <summary>Administrator check of the admin route: throws when the credentials or the role are wrong.</summary>
    public Task<string> AdministratorAccountAsync(string email,string password,string? client)=>saves.AdministratorAccountAsync(email,password,client);
    /// <summary>
    /// The person at this PC: the server listens on loopback only and the call came over loopback. The address is the socket's, never a header. A tunnel
    /// or a reverse proxy running on this PC looks the same.
    /// </summary>
    private bool LocalOwner(string? client)=>System.Net.IPAddress.TryParse(options.BindAddress,out var bind)&&System.Net.IPAddress.IsLoopback(bind)
        &&System.Net.IPAddress.TryParse(client,out var peer)&&System.Net.IPAddress.IsLoopback(peer);

    internal async Task<JsonObject> DirectorAsync(string email, string password, string? client, JsonObject request)
    {
        if (options.Mode != GameServerCapabilities.RemoteSolo)
            throw new UnauthorizedAccessException("The event director requires a solo server.");
        Task<JsonObject> Execute() => saves.DirectorAsync(email, password, client, LocalOwner(client), request);
        if (request["action"]?.GetValue<string>() is "map" or "detail") return await Execute();
        JsonObject? result = null;
        if (!await WhenIdleAsync(async () => { result = await Execute(); }))
            throw new InvalidOperationException("Exit the game before changing a scenario.");
        return result!;
    }

    /// <summary>
    /// Whether this caller may use the pilot editor (docs/v2/TEST-PILOT-EDITOR.md): a solo server and its owner at the same PC, which counts as fully
    /// offline. The role does not matter; nobody else may, administrators included.
    /// </summary>
    internal bool PilotEditorAvailable(string? client)=>options.Mode==GameServerCapabilities.RemoteSolo&&LocalOwner(client);
    internal void RequirePilotEditor(string? client)
    {
        if(!PilotEditorAvailable(client))
            throw new PilotEditorException(403,"editor_unavailable","The pilot editor is available only when the server runs on this PC.");
    }

    /// <summary>
    /// The pilot editor on the signed-in pilot's own save. A save runs under the admission gate and the account lock, like the alarm rescue: it cannot
    /// race a connect or a late save upload. Only the pilot's own session, restored lease or offline game is in the way, not another pilot's.
    /// </summary>
    internal async Task<JsonNode> TestPilotAsync(string email,string password,string? client,JsonObject request)
    {
        RequirePilotEditor(client);
        var account=await SignedInAccountAsync(email,password,client);
        void RefuseWhileOnline()
        {
            const string text="Exit the game before using the pilot editor.";
            if(AccountOnline(account))throw new PilotEditorException(409,"online",text);
            try{RefuseWhileOfflineGameRuns(account);}
            catch(ManagementBusyException){throw new PilotEditorException(409,"online",text);}
        }
        if(request["action"] is JsonValue action&&action.TryGetValue<string>(out var name)&&name is ("read" or "search"))
        {
            RefuseWhileOnline();
            return await Edit();
        }
        // After the sign-in an access fault is the server's own file trouble (500), never a refused password.
        async Task<JsonNode> Edit()
        {
            try{return await saves.EditPilotAsync(account,request);}
            catch(UnauthorizedAccessException error){throw new IOException("The server could not access its files.",error);}
        }
        await admission.WaitAsync();
        try
        {
            var accountLock=LockOf(account);
            await accountLock.WaitAsync();
            try{RefuseWhileOnline();return await Edit();}
            finally{accountLock.Release();}
        }
        finally{admission.Release();}
    }
    /// <summary>Runs the action only with zero sessions, under the gate sessions open through, so the check and the action cannot race a connect. False = sessions exist; nothing ran.</summary>
    public async Task<bool> WhenIdleAsync(Func<Task> action)
    {
        await admission.WaitAsync();
        try{if(sessions.Count>0||!restored.IsEmpty)return false;await action();return true;}
        finally{admission.Release();}
    }
    public SharedWorldMember[] Members=>world?.Snapshot() ?? [];
    public int OnlinePlayers=>world is null ? sessions.Count : Members.Length;
    /// <summary>Whole seconds since the game traffic of the quietest armed playing session (see <see cref="GameSilenceLimit"/>); null when no
    /// session is armed. Reported by <c>/game/health</c> as <c>gameSilenceSeconds</c>.</summary>
    public int? GameSilenceSeconds
    {
        get
        {
            TimeSpan? longest=null;
            foreach(var session in sessions.Values)
            {
                if(session.Closed||!session.Playing||SinceGameTraffic(session) is not {} quiet)continue;
                if(longest is null||quiet>longest)longest=quiet;
            }
            return longest is {} span ? (int)Math.Max(0,span.TotalSeconds) : null;
        }
    }
    /// <summary>The game-silence rule (<see cref="GameSilenceLimit"/>): playing, armed by a datagram (<paramref name="sinceGameTraffic"/> not
    /// null), no call of the session in flight, and quiet for longer than the limit.</summary>
    internal static bool GameSilent(TimeSpan? sinceGameTraffic,bool playing,bool callInFlight)
        =>playing&&!callInFlight&&sinceGameTraffic is {} quiet&&quiet>GameSilenceLimit;
    public bool AccountActive(string? account)=>sessions.Values.Any(value=>!value.Closed&&(world is null || value.Playing)&&value.Lease.AccountId==account);
    public async Task<JsonNode> EditIdleAsync(string account,Func<Task<JsonNode>> edit)
    {
        var accountLock=LockOf(account);
        await accountLock.WaitAsync();
        try
        {
            if(AccountActive(account))throw new ManagementBusyException(AppText.Get("OnlineGameHost.Text436"));
            return await edit();
        }
        finally{accountLock.Release();}
    }
    private SemaphoreSlim LockOf(string account)=>accountLocks.GetOrAdd(account,static _=>new SemaphoreSlim(1,1));
    /// <param name="modSetId">The launcher's gameplay set id of the server's mods (connect member <c>modSetId</c>); checked against the active set
    /// on the email and password path only, under the admission gate. Ignored without a mod store.</param>
    public async Task<OnlineGameLease> OpenAsync(string? bearer,string? email,string? password,string? target,bool local,
        string? mode=null, int? protocolVersion=null, int? nativeBuild=null, string? client=null, string? modSetId=null)
    {
        if(options.Mode==GameServerCapabilities.RemoteSolo)
        {
            var compatible=mode==GameServerCapabilities.RemoteSolo&&protocolVersion==GameServerCapabilities.CurrentProtocol
                &&nativeBuild is {} requested&&GameServerCapabilities.SupportsNativeBuild(requested);
            if(!compatible)throw new InvalidDataException("Remote-solo connection requires a compatible client.");
            if(bearer is not null||target is not null)throw new UnauthorizedAccessException("Remote-solo connection requires account credentials.");
        }
        else if(mode is not null||protocolVersion is not null||nativeBuild is not null)
        {
            // Only the legacy request, without any of the three members, is a shared one.
            throw new InvalidDataException("This server accepts shared sessions only.");
        }

        if(local&&Wire.Equal(bearer,ownerKey))
            return await AdmitAsync(target??throw new InvalidDataException(AppText.Get("OnlineGameHost.Text437")),nativeBuild:nativeBuild);

        if(bearer is not null||email is null||password is null)throw new LocalSessionException(AppText.Get("OnlineGameHost.Text438"));
        var signedIn=await saves.LoginAsync(email,password,client);
        // The management session behind this sign-in only proved the password; it never outlives this call.
        var credentialCheck=signedIn["token"]!.GetValue<string>();
        try
        {
            var account=signedIn["account"]!["id"]!.GetValue<string>();
            if(target is not null&&target!=account)throw new UnauthorizedAccessException(AppText.Get("OnlineGameHost.Text439"));
            return await AdmitAsync(account,checkMods:true,modSetId:modSetId,nativeBuild:nativeBuild);
        }
        finally{saves.Logout(credentialCheck);}
    }
    /// <summary>Gives the account a session if nothing speaks against it. One admission at a time, and never while a session is being closed.</summary>
    /// <param name="checkMods">The email and password path: the mod set id must fit the active set (the local administrator key path is exempt).
    /// Checked here, under the gate the mods apply switch runs under, so a connect cannot slip in between a set switch and its check.</param>
    private async Task<OnlineGameLease> AdmitAsync(string account,bool checkMods=false,string? modSetId=null,int? nativeBuild=null)
    {
        await admission.WaitAsync();
        try // one admission at a time
        {
            if(Admin?.AdmissionBlock() is {} applying)throw new InvalidOperationException(applying);
            if(checkMods&&LayoutSetId is {} expected&&(nativeBuild is not (337574 or 337764)||modSetId!=expected))
                throw new DangerouslyOffline.Core.Mods.ServerModsException(409,modSetId is null?"mods_required":"mods_changed",
                    "This server requires build 337574 or 337764 with matching galaxy systems.","Для сервера нужна сборка 337574 или 337764 с подходящими системами галактики.");
            if(checkMods&&Mods?.AdmissionRefusal(modSetId) is {} modsRefusal)throw modsRefusal;
            RefuseWhileOfflineGameRuns(account);
            foreach(var other in sessions.Values)
                if(!other.Closed&&other.Lease.AccountId==account)throw new SaveConflictException();
            // A fresh sign-in replaces the account's restored lease that no game call has claimed (one lease per account): its bearer is refused from now on.
            DropRestored(restored.Where(pair=>pair.Value.Stored.AccountId==account).Select(pair=>pair.Key),"replaced-by-new-connect");
            if(sessions.Count+restored.Count>=options.PlayerLimit)throw new InvalidOperationException(AppText.Get("OnlineGameHost.Text440"));

            var build=nativeBuild is {} requested?GameServerCapabilities.BuildOf(requested):NativeClientBuild.FromHash(NativeClientBuild.CurrentHash);
            var (nativeUser,commander,_)=await PlayableAccountAsync(account,build.Version);
            var data=NewGameData(account,null,build.NetworkProtocol);
            string? added=null;
            try
            {
                world?.Register(data.RunId,nativeUser);
                var solo=world is null;
                var lease=new OnlineGameLease(Wire.Secret(),account,data.RunId,commander,nativeUser,
                    solo?GameServerCapabilities.RemoteSolo:null,solo?GameServerCapabilities.CurrentProtocol:null);
                OfflineDiagnostics.Current?.RegisterSecret(lease.Token);
                if(!sessions.TryAdd(lease.Token,new LiveSession(lease,data,clock.GetTimestamp(),LeaseLifetime,clock.GetUtcNow(),LayoutSetId)))throw new InvalidOperationException(AppText.Get("OnlineGameHost.Text442"));
                added=lease.Token;
                PersistLeases();
                Recorder?.Session(lease,true);
                OfflineDiagnostics.Current?.Write("info","online.session","session.opened","Authenticated private game session created.",
                    new Dictionary<string,string?>{["account"]=account});
                return lease;
            }
            catch
            {
                // A failed open leaves nothing behind: no table entry, no world seat, no open game data.
                if(added is not null){sessions.TryRemove(added,out _);PersistLeases();}
                world?.Remove(data.RunId);
                await data.DisposeAsync();
                throw;
            }
        }
        finally{admission.Release();}
    }
    /// <summary>The account checks of every admission (a new lease and a restored one): enabled, with a native save of the pinned client version
    /// that validates. Returns its native user and commander name; throws <see cref="InvalidDataException"/> otherwise.</summary>
    /// <param name="pinnedVersion">The connecting client's build; null (a restored lease) keeps the save's own recognized build.</param>
    private async Task<(uint NativeUser,string Commander,uint Version)> PlayableAccountAsync(string account,uint? pinnedVersion)
    {
        var target=pinnedVersion is {} pinned?NativeClientBuild.TryFromVersion(pinned)??throw new InvalidDataException("The pinned online client build is not recognized."):null;
        await using var state=new StateStore(saves.DirectoryPath);
        return await state.Update(database=>
        {
            if(!database.Accounts.TryGetValue(account,out var row)||row.Disabled||database.IsSetAside(row)||row.NativeSave is not {} save)
                throw new InvalidDataException(AppText.Get("OnlineGameHost.Text441"));
            if(target is null)
            {
                var own=save.Profile.GameVersion is {} kept?NativeClientBuild.TryFromVersion(kept.Version):null;
                if(own is null)throw new InvalidDataException("Saved client version differs from the pinned online client.");
                save.ValidateCurrent(row);
                state.RepairMissingFlightSuit(row);
                return (row.NativeUserId,row.DisplayName,own.Version);
            }
            if(save.Profile.GameVersion is {} recorded&&recorded.Version!=target.Version)
            {
                // A save of another recognized build is re-stamped to the connecting build (v1 stays playable and a v2 client adopts
                // a v1 save); an unrecognized version remains a refusal.
                if(NativeClientBuild.TryFromVersion(recorded.Version) is null)
                    throw new InvalidDataException("Saved client version differs from the pinned online client.");
                save=save with { Profile=save.Profile with { GameVersion=new(recorded.Name,target.Semver,target.Version,recorded.Dev) },
                    Catalogue=save.Catalogue with { PinnedVersion=target.Build } };
                row.NativeSave=save;
            }
            save.ValidateCurrent(row);
            state.RepairMissingFlightSuit(row);
            return (row.NativeUserId,row.DisplayName,target.Version);
        });
    }
    /// <summary>A session's game data. <paramref name="runId"/>: the run id of a restored lease, kept so the lease the launcher holds stays exact
    /// (the only host use of <see cref="OfflineWorldSeams"/>; its other members stay null, which keeps every other default).</summary>
    private OfflineGameData NewGameData(string account,ulong? runId,ushort? protocol=null)=>new(saves.DirectoryPath,account,world,
        networkProtocol:protocol??NativeClientBuild.FromHash(NativeClientBuild.CurrentHash).NetworkProtocol,
        economySettings:options.Economy,justiceSettings:options.Justice,bankSettings:options.Bank,
        directorSettings:options.Director,carrierSupportSettings:options.CarrierSupport,missionSettings:options.Missions,
        worldSeams:runId is {} fixedRun ? new OfflineWorldSeams{ClientRunId=fixedRun} : null,sessionWorker:sessionWorker,alarmMode:AlarmMode);
    /// <summary>
    /// The first game call (data or exchange) with the bearer of a restored lease rebuilds its session (docs/LEASE-RESTART.md): under the
    /// admission gate, with every check of a new admission again (admin settings apply, a running offline game, the account and its save, one
    /// session per account) and the stored native user. The session gets fresh game data with the stored run id, the rest of the stored lifetime
    /// and the original issue time; the game logs in again as after any reconnect. A busy refusal (settings apply, offline game) keeps the restored
    /// lease; any other refusal drops it.
    /// </summary>
    private async Task<LiveSession> ClaimAsync(string token)
    {
        await admission.WaitAsync();
        try
        {
            if(sessions.TryGetValue(token,out var claimed))return claimed;   // claimed meanwhile by a call of another channel
            var hash=LiveLeaseStore.Hash(token);
            if(!restored.TryGetValue(hash,out var pending)||Lapsed(pending)||pending.Stored.LayoutId!=LayoutSetId)
            {
                if(pending is not null)DropRestored([hash],pending.Stored.LayoutId==LayoutSetId?"lapsed":"layout-changed");
                throw new LocalSessionException(AppText.Get("OnlineGameHost.Text444"));
            }
            Interlocked.Exchange(ref pending.LastSeenTimestamp,clock.GetTimestamp());
            // The diagnostic log's secret list did not survive the restart: the bearer is redacted again from here on.
            OfflineDiagnostics.Current?.RegisterSecret(token);
            var stored=pending.Stored;
            // The stored lease's ProtocolVersion is the game-link protocol, not the native one, so it cannot name the build. A restored
            // session keeps the build of the account's save (its version was stamped at the original admission): a 337337 save stays 337337.
            if(Admin?.AdmissionBlock() is {} applying)throw new InvalidOperationException(applying);
            RefuseWhileOfflineGameRuns(stored.AccountId);
            (uint NativeUser,string Commander,uint Version) account;
            try
            {
                if(sessions.Values.Any(other=>!other.Closed&&other.Lease.AccountId==stored.AccountId))throw new SaveConflictException();
                account=await PlayableAccountAsync(stored.AccountId,null);
                if(stored.LayoutId is not null&&account.Version is not (337574 or 337764))
                    throw new InvalidDataException("The saved game build is incompatible with the required galaxy layout.");
                if(account.NativeUser!=stored.NativeUserId)throw new InvalidDataException("The account's native user changed since the lease was issued.");
            }
            catch(Exception refused)when(refused is InvalidDataException or SaveConflictException)
            {
                DropRestored([hash],refused is SaveConflictException ? "account-has-session" : "account-unavailable");
                throw new LocalSessionException(AppText.Get("OnlineGameHost.Text444"));
            }
            var data=NewGameData(stored.AccountId,stored.RunId,NativeClientBuild.TryFromVersion(account.Version)?.NetworkProtocol);
            var added=false;
            try
            {
                world?.Register(data.RunId,account.NativeUser);
                var lease=new OnlineGameLease(token,stored.AccountId,data.RunId,account.Commander,account.NativeUser,stored.Mode,stored.ProtocolVersion);
                var session=new LiveSession(lease,data,pending.OpenedTimestamp,pending.Lifetime,stored.Issued,stored.LayoutId);
                Interlocked.Exchange(ref session.LastSeenTimestamp,clock.GetTimestamp());
                if(!sessions.TryAdd(token,session))throw new InvalidOperationException(AppText.Get("OnlineGameHost.Text442"));
                added=true;
                Recorder?.Session(lease,true);
                OfflineDiagnostics.Current?.Write("info","online.session","session.restored","A live lease restored after a restart was claimed; its session is rebuilt.",
                    new Dictionary<string,string?>{["account"]=stored.AccountId});
                restored.TryRemove(hash,out _);   // last: a failure above leaves the restored lease for the next call
                return session;
            }
            catch
            {
                // As a failed open: nothing is left behind, and the restored lease stays for the next call.
                if(added)sessions.TryRemove(token,out _);
                world?.Remove(data.RunId);
                await data.DisposeAsync();
                throw;
            }
        }
        finally{admission.Release();}
    }
    /// <summary>
    /// An offline game started on this machine against the same workspace would write the same save. Its launch receipt
    /// (artifacts/offline-game-*/launch.json) blocks the account while the game it names is still running, and a receipt that
    /// cannot be understood blocks it while a game may be starting (<see cref="OfflineLaunchReceipts"/>).
    /// </summary>
    private void RefuseWhileOfflineGameRuns(string account)
    {
        if(receiptFolder is null)return;
        if(OfflineLaunchReceipts.BlocksAccount(receiptFolder,saves.DirectoryPath,receiptOwner,account))
            throw new ManagementBusyException(AppText.Get("OnlineGameHost.Text443"));
    }
    /// <summary>The account of a live lease, or null (the event stream's upgrade check; same rules as <see cref="RequireLiveBearer"/>).
    /// A restored lease that no game call claimed yet counts as live (docs/LEASE-RESTART.md): the launcher's event stream may reconnect first.</summary>
    public string? AccountFor(string? token)
    {
        if(token is not {Length:64}||!token.All(Uri.IsHexDigit))return null;
        if(sessions.TryGetValue(token,out var session))return !session.Closed&&!session.Closing&&!Expired(session)?session.Lease.AccountId:null;
        return PendingFor(token)?.Stored.AccountId;
    }
    public void RequireLiveBearer(string? token)
    {
        if(AccountFor(token) is null)throw new LocalSessionException(AppText.Get("OnlineGameHost.Text444"));
    }

    public async Task<GameLinkReply> ExecuteAsync(string? token,GameLinkRequest request)
    {
        if(token is null)throw new LocalSessionException(AppText.Get("OnlineGameHost.Text444"));
        if(!sessions.TryGetValue(token,out var session))
        {
            // Only the game's own traffic brings a restored lease back; the terminal's keep-alive (overlay) or the IRC relay does not.
            if(request.Kind is not("data" or "exchange")||PendingFor(token) is null)throw new LocalSessionException(AppText.Get("OnlineGameHost.Text444"));
            session=await ClaimAsync(token);
        }
        // Calls of one kind queue up per session; calls of different kinds may overlap.
        SemaphoreSlim turn;
        switch(request.Kind)
        {
            case "data":turn=session.DataGate;break;
            case "exchange":case "members":turn=session.WorldGate;break;
            case "irc":turn=session.IrcGate;break;
            case "overlay":turn=session.OverlayGate;break;
            default:throw new InvalidDataException(AppText.Get("OnlineGameHost.Text451"));
        }
        // A data call's queueing behind the session's data gate and the account lock is reported on its operation.end row (hostWaitMs).
        if(request.Kind=="data")NativeCallTiming.MarkQueued();
        await turn.WaitAsync();
        try
        {
            if(session.Closing||session.Closed||Expired(session))
                throw new LocalSessionException(AppText.Get("OnlineGameHost.Text445"));
            // The only place a session is kept alive: any call for the 30 s rule, only the game's own datagrams for the game-silence rule.
            var now=clock.GetTimestamp();
            Interlocked.Exchange(ref session.LastSeenTimestamp,now);
            if(request.Kind=="exchange"&&request.Datagrams is {Length:>0})Interlocked.Exchange(ref session.LastGameTrafficTimestamp,now);
            switch(request.Kind)
            {
                case "irc":
                    if(session.Irc is not {} relay)throw new InvalidDataException("IRC relay requires remote solo.");
                    return relay.Execute(request);
                case "overlay":
                    var terminalShape=request.Method is not null&&request.Path is not null&&request.Datagrams is null
                        &&(request.Body is null||request.Body.Length<=65_536)&&(request.Fields is null||request.Fields.Count<=32);
                    if(!terminalShape)throw new InvalidDataException("Invalid terminal request.");
                    return await session.Data.TerminalAsync(Terminal,request);
                case "data":
                    return await NativeCallAsync(session,request);
                case "exchange":
                    return Exchange(session,request);
                default:
                    return new GameLinkReply(200,System.Text.Json.JsonSerializer.Serialize(Members,Wire.Json));
            }
        }
        finally{turn.Release();}
    }
    /// <summary>One native game call of the session's commander, under the lock that management edits of the account also take.</summary>
    private async Task<GameLinkReply> NativeCallAsync(LiveSession session,GameLinkRequest request)
    {
        if(!GameLinkRequest.IsDataShape(request))throw new InvalidDataException(AppText.Get("OnlineGameHost.Text446"));
        var accountLock=LockOf(session.Lease.AccountId);
        try
        {
            await accountLock.WaitAsync();
            try
            {
                var result=await session.Data.InvokeAsync(request.Method!,request.Path!,request.Fields!,request.Body!);
                if(result.Status<300)
                {
                    if(request.Path==LoginPath)
                    {
                        // A new login waits for its first datagram before the game-silence rule counts (loading is not silence).
                        Interlocked.Exchange(ref session.LastGameTrafficTimestamp,NotArmed);
                        session.Playing=true;
                    }
                    else if(request.Path is CommanderLogoutPath or UserLogoutPath)
                    {
                        session.Playing=false;
                        world?.Leave(session.Lease.RunId);
                    }
                }
                return GameLinkReply.FromNative(result);
            }
            finally{accountLock.Release();}
        }
        finally
        {
            // The end of a data call (answered, failed or its wait abandoned) is game activity: a long call (a 53 s mission board) restarts the
            // silence window once it ends. Only an armed session is refreshed; the login above disarms it.
            if(Interlocked.Read(ref session.LastGameTrafficTimestamp)!=NotArmed)Interlocked.Exchange(ref session.LastGameTrafficTimestamp,clock.GetTimestamp());
        }
    }
    /// <summary>Game datagrams tunnelled through the link: to the session's own world, or in shared mode to its peers.</summary>
    private GameLinkReply Exchange(LiveSession session,GameLinkRequest request)
    {
        var packets=request.Datagrams;
        if(packets is null||packets.Length>64||request.Body is not null||request.Method is not null||request.Path is not null||request.Fields is not null)
            throw new InvalidDataException(AppText.Format("OnlineGameHost.Text447",packets?.Length,request.Body is not null,request.Method is not null,
                request.Path is not null,request.Fields is not null));
        foreach(var packet in packets)
        {
            var valid=packet is not null&&packet.ClientPort!=0&&packet.Payload is {Length:>=8 and <=1472}
                &&(packet.Port is ChannelPort or MissionPort||packet.Port is >=FirstPeerPort and <=LastPeerPort);
            if(!valid)throw new InvalidDataException(AppText.Get("OnlineGameHost.Text448"));
        }
        if(world is null&&packets.Any(packet=>packet.Port>=FirstPeerPort))
            throw new InvalidDataException("Peer routes are unavailable in remote solo.");

        var run=session.Lease.RunId;
        var answers=new List<GameDatagram>();
        // Null unless datagrams are recorded; the recorder copies what it is given, never waits and never throws.
        var tape=Recorder;
        if(tape is not null&&!session.KeysRecorded)session.KeysRecorded=tape.Keys(session.Lease,session.Data);
        foreach(var packet in packets)
        {
            if(!session.PortsUsed.Contains(packet.ClientPort))
            {
                if(session.PortsUsed.Count>=ClientPortLimit)throw new InvalidDataException(AppText.Get("OnlineGameHost.Text449"));
                session.PortsUsed.Add(packet.ClientPort);
            }
            if(packet.Port>=FirstPeerPort)
            {
                tape?.Datagram(session.Lease,DatagramRecorder.Direction.Route,DatagramRecorder.Source.None,packet.ClientPort,packet.Port,packet.Payload);
                world!.Route(run,packet);
                continue;
            }
            if(packet.Port==ChannelPort)world?.BindChannel(run,packet.ClientPort);
            tape?.Datagram(session.Lease,DatagramRecorder.Direction.In,DatagramRecorder.Source.None,packet.ClientPort,packet.Port,packet.Payload);
            foreach(var answer in session.Data.World.Receive(packet.ClientPort,packet.Port,packet.Payload))
            {
                answers.Add(new GameDatagram(packet.ClientPort,answer.SourcePort,answer.Payload));
                tape?.Datagram(session.Lease,DatagramRecorder.Direction.Out,DatagramRecorder.Source.Receive,packet.ClientPort,answer.SourcePort,answer.Payload);
            }
        }
        foreach(var port in session.PortsUsed)
            foreach(var pending in session.Data.World.Poll(port))
            {
                answers.Add(new GameDatagram(port,pending.SourcePort,pending.Payload));
                tape?.Datagram(session.Lease,DatagramRecorder.Direction.Out,DatagramRecorder.Source.Poll,port,pending.SourcePort,pending.Payload);
            }
        var routed=answers.Count;
        if(world is not null)answers.AddRange(world.Drain(run));
        if(tape is not null)
            for(var index=routed;index<answers.Count;index++)
                tape.Datagram(session.Lease,DatagramRecorder.Direction.Out,DatagramRecorder.Source.Drain,answers[index].ClientPort,answers[index].Port,answers[index].Payload);
        if(answers.Count>256)throw new InvalidDataException(AppText.Get("OnlineGameHost.Text450"));
        return new GameLinkReply(200,"",answers.ToArray());
    }
    /// <summary>Ends the lease of <paramref name="token"/> (a disconnect, or the sweep): its session is released and the lease leaves the live lease
    /// file, so it never comes back after a restart. A restored lease that no game call claimed is dropped the same way.</summary>
    public Task CloseAsync(string? token)=>CloseAsync(token,revoke:true);
    /// <param name="revoke">False only for the host's own shutdown: the session is released but its lease stays in the live lease file.</param>
    private async Task CloseAsync(string? token,bool revoke)
    {
        if(token is null)return;
        // Finish disposing the old data authority before another lease can claim its seat.
        await admission.WaitAsync();
        try // nothing is admitted while a session is being closed
        {
            if (!sessions.TryGetValue(token,out var session))
            {
                if(revoke&&token is {Length:64}&&token.All(Uri.IsHexDigit))
                {
                    var hash=LiveLeaseStore.Hash(token);
                    // A pending restored lease is dropped; while the host stops, a session the stop already released is still in the kept set.
                    if(restored.ContainsKey(hash))DropRestored([hash],"disconnected");
                    else if(stopping)PersistLeases([hash]);
                }
                return;
            }
            session.Closing=true;
            // Requests own one gate only. Close drains all three in a fixed order.
            // AccountActive remains true until the in-flight data mutation has finished.
            await session.DataGate.WaitAsync();
            await session.WorldGate.WaitAsync();
            await session.IrcGate.WaitAsync();
            await session.OverlayGate.WaitAsync();
            try{session.Closed=true;Interlocked.Increment(ref SessionsReleased);Recorder?.Session(session.Lease,false);session.Irc?.Dispose();world?.Remove(session.Lease.RunId);await session.Data.DisposeAsync();OfflineDiagnostics.Current?.Write("info","online.session","session.closed","Private game session released.",new Dictionary<string,string?>{["account"]=session.Lease.AccountId});}
            finally
            {
                // Removed even when a disposal step threw: a closed session left in the table would be closed again every cleanup pass,
                // and its gates/peer would never be released. The world peer removal is idempotent.
                try{world?.Remove(session.Lease.RunId);}
                finally
                {
                    sessions.TryRemove(token,out _);session.OverlayGate.Release();session.IrcGate.Release();session.WorldGate.Release();session.DataGate.Release();
                    if(revoke)PersistLeases([session.TokenSha256]);
                }
            }
        }
        finally{admission.Release();}
    }
    /// <summary>Every 5 s: closes idle/expired sessions, steps the banks, ticks the admin settings. One failing step is logged and the loop
    /// goes on (each session close on its own), so a single fault never stops session cleanup for the rest of the host's life.</summary>
    private async Task SweepAsync()
    {
        while(!hostStopping.IsCancellationRequested)
        {
            try{await Task.Delay(5000,hostStopping.Token);}
            catch(OperationCanceledException)when(hostStopping.IsCancellationRequested){return;}
            await CloseIdleSessionsAsync();
            try{await AdvanceBanksAsync();}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","online.session","cleanup.banks-failed","The idle bank step failed; it is retried with the next pass.",exception:error);}
            try{Admin?.Tick();}catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("warning","management","admin.settings.tick-failed","The admin settings housekeeping failed.",exception:error);}
        }
    }
    /// <summary>One cleanup pass: closes, through <see cref="CloseAsync"/> like a disconnect, each session that is past its lease, has had no
    /// call for <see cref="CallSilenceLimit"/>, or whose game fell silent (<see cref="GameSilenceLimit"/>). Each close on its own; never throws.</summary>
    internal async Task CloseIdleSessionsAsync()
    {
        foreach(var entry in sessions.ToArray())
        {
            var session=entry.Value;
            var busy=session.DataGate.CurrentCount==0||session.WorldGate.CurrentCount==0;
            var quiet=SinceGameTraffic(session);
            var gameSilent=GameSilent(quiet,session.Playing,busy);
            if(!gameSilent&&!Expired(session)&&clock.GetElapsedTime(Interlocked.Read(ref session.LastSeenTimestamp))<=CallSilenceLimit)continue;
            try
            {
                if(gameSilent)
                    OfflineDiagnostics.Current?.Write("warning","online.session","session.game-silent",
                        "The game sent no datagram and finished no data call within the silence limit while its launcher still polled; the session is closed.",
                        new Dictionary<string,string?>{["account"]=session.Lease.AccountId,
                            ["silentSeconds"]=((long)quiet!.Value.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)});
                await CloseAsync(entry.Key);
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","online.session","cleanup.close-failed","Closing an idle online session failed; it was removed.",
                new Dictionary<string,string?>{["account"]=session.Lease.AccountId},error);}
        }
        // Restored leases no game call claimed within the window (or past their lifetime) are dropped like an idle session.
        if(restored.Values.Any(Lapsed))
        {
            await admission.WaitAsync();
            try{DropRestored(restored.Where(pair=>Lapsed(pair.Value)).Select(pair=>pair.Key),"not-claimed");}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","online.session","cleanup.restored-failed","Dropping unclaimed restored leases failed; it is retried with the next pass.",exception:error);}
            finally{admission.Release();}
        }
    }
    private long nextBankStep;
    /// <summary>The bank's weekly step while nobody plays (CONCEPT.md 9.7.4: interest and rolls at the Thursday tick, autopay at its due time):
    /// every 5 minutes, through the workspace store. A session's own data calls run the same step with the live catalogs.</summary>
    private async Task AdvanceBanksAsync()
    {
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(now<nextBankStep)return;
        nextBankStep=now+300;
        try{await saves.AdvanceBanksAsync(now,options.Bank?.PaymentMission??true);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","bank","timer.failed","The bank's weekly step failed; it is retried in 5 minutes.",exception:error);}
    }
    /// <summary>The first step of a stop (also a test seam): a stop is not a revocation, so the open leases are written as they are now and stay
    /// in the file while their sessions are released. From here on only a revoking close removes a lease. Runs once.</summary>
    internal async Task BeginStopAsync()
    {
        await admission.WaitAsync();
        // After a failed restore with no change since, the file still holds the stored leases: the stop leaves it alone.
        try{if(!stopping){retainedAtStop=CurrentLeases();stopping=true;if(!keepFileUntilChange)PersistLeases();}}
        finally{admission.Release();}
    }
    /// <summary>How the stop releases one session (also a test seam): closed, its lease kept.</summary>
    internal Task ReleaseForStopAsync(string token)=>CloseAsync(token,revoke:false);
    public async ValueTask DisposeAsync(){hostStopping.Cancel();await sweep;
        await BeginStopAsync();
        foreach(var token in sessions.Keys.ToArray())
            try{await ReleaseForStopAsync(token);}   // one failing close never keeps the others, the world or the gates from being released
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","online.session","dispose.close-failed","Closing an online session at shutdown failed; it was removed.",exception:error);}
        world?.Dispose();hostStopping.Dispose();admission.Dispose();
        if(Recorder is {} tape)await tape.DisposeAsync();   // after the sessions closed, so their last records are written
        if(ReferenceEquals(TerminalEventBus.Current,Events))TerminalEventBus.Current=null;}
}
