using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// One store serves one workspace folder: state.json, its exclusive lease on workspace.lock, atomic commits and backups.
// Contract: docs/contracts/core-state/StateStore.md.
public sealed class StateStore : IAsyncDisposable {
    // In-process queue of this instance (one slot); the file lease excludes other instances and processes.
    private readonly SemaphoreSlim gate = new SemaphoreSlim(initialCount: 1, maxCount: 1);
    private readonly string path, lockPath;
    private volatile bool closed;
    public string DirectoryPath { get; private init; }
    public StateStore(string directory) {
        var workspace = LocalPaths.Directory(directory);
        WorkspaceOwnership.RequireLocal(workspace);
        DirectoryPath = workspace;
        Directory.CreateDirectory(workspace);
        path = Path.Join(DirectoryPath, "state.json");
        lockPath = LocalPaths.FilePath(Path.Join(DirectoryPath, "workspace.lock"));
        using var lease = AcquireFileLease(LeaseTimeout, required: true);
        WorkspaceOwnership.RequireLocal(DirectoryPath);
        (Repairs, var opened) = OpenLocked();
        SetAsideAtOpen = opened.SetAside;
    }
    /// <summary>
    /// Account records the open set aside (fail-soft start, docs/release/RELEASE-ONBOARDING-SPEC.md 3.3), by id, with the reason. They stay in
    /// state.json untouched; sign-in, sessions and admission refuse them. Every load computes the same list again (<see cref="MarkSetAside"/>).
    /// </summary>
    public IReadOnlyDictionary<string, string> SetAsideAtOpen { get; }
    /// <summary>
    /// Derivable fields this instance repaired when it opened the store (see <see cref="NativeSaveRepair"/>); empty when the saved
    /// state needed none. Each one was also logged as a warning (save.store / save.autorepair) after the backup was written.
    /// </summary>
    public IReadOnlyList<NativeSaveRepairRecord> Repairs { get; }
    /// <summary>Name prefix of the copy of the untouched state file written before an on-open repair.</summary>
    public const string AutoRepairBackupPrefix = "state.json.bak-autorepair-";
    /// <summary>Name prefix of a file kept aside when recovery put another one in place: an unreadable state file, or a newer leftover this version refuses; also the torn first candidate of a new workspace.</summary>
    public const string UnreadablePrefix = "state.json.unreadable-";
    /// <summary>
    /// The open, under the file lease: load, repair and validate the state file once. Recovery (<see cref="RecoverLocked"/>) runs only when the file
    /// is missing or that load finds no JSON in it. A file that is JSON but refused (a newer version's, another shape, a failed check) is refused,
    /// never rolled back. Candidates next to a state that loaded are dead (every commit holds this lease) and removed.
    /// </summary>
    private (IReadOnlyList<NativeSaveRepairRecord> Repairs, DatabaseState State) OpenLocked()
    {
        if (!File.Exists(path) && !RecoverLocked())
        {
            CleanCandidates();
            return ([], new DatabaseState());
        }
        (IReadOnlyList<NativeSaveRepairRecord>, DatabaseState) opened;
        try { opened = LoadRepairedLocked(); }
        catch (JsonException)
        {
            if (IsJson(path) || !RecoverLocked()) throw;
            opened = LoadRepairedLocked();
        }
        CleanCandidates();
        return opened;
    }
    private void CleanCandidates()
    {
        // Only remove a rejection marker after the rejected bytes are gone.
        foreach (var file in Candidates(path))
            try { File.Delete(file); File.Delete(file + RejectedSuffix); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>
    /// Recovery, under the file lease, from a commit that did not finish (a power cut, a kill, a failed replace) or a damaged disk. ReplaceFile
    /// renames the state file to <c>.bak</c> and then the flushed candidate into its place; stopped in between, both are there and state.json is not.
    /// The newest file left of the state that loads and validates (<see cref="Newest"/>) takes its place; an unreadable state file is kept aside
    /// first, and so is a newer leftover that is JSON but refused (a newer version's). Returns false when nothing is left to recover from: without a
    /// state file that is a new workspace, also when its very first commit was stopped (<see cref="NothingSaved"/>; the torn candidate is set aside).
    /// A state file that is missing while something saved is left of it, none of it usable, is refused by name: opening an empty state there would
    /// let the next two commits destroy what is left.
    /// </summary>
    private bool RecoverLocked()
    {
        var missing = !File.Exists(path); var backup = path + ".bak";
        var (source, refused) = Newest(path);
        if (source is null)
        {
            if (!missing) return false;
            if (!NothingSaved(path, refused)) throw Unrecoverable(path, refused);
            foreach (var (file, _) in refused) File.Move(file, Aside());
            return false;
        }
        string? kept = null;
        if (!missing) File.Copy(path, kept = Aside(), overwrite: false);
        foreach (var (file, _) in refused)
            if (IsJson(file)) { if (file == backup) File.Copy(file, Aside(), overwrite: false); else File.Move(file, Aside()); }
        if (source != backup) File.Move(source, path, overwrite: true);
        else
        {
            // The backup stays where it is; the copy is flushed before it becomes the state file.
            var copy = Path.Combine(DirectoryPath, $"state.json.{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(source, copy, overwrite: false);
                using (var stream = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) stream.Flush(flushToDisk: true);
                File.Move(copy, path, overwrite: true);
            }
            finally { File.Delete(copy); }
        }
        OfflineDiagnostics.Current?.Write("warning", "save.store", "save.recovered",
            "The state file was missing or unreadable after a save that did not finish; the newest complete saved state was put in its place.",
            new Dictionary<string, string?> { ["targetPath"] = path, ["sourcePath"] = source, ["keptPath"] = kept });
        return true;

        string Aside() => Path.Combine(DirectoryPath, UnreadablePrefix + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8]);
    }
    /// <summary>The commit candidates next to a state file (exactly the names <see cref="PersistCandidate"/> gives).</summary>
    private static string[] Candidates(string path)
        => Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder)
            ? Directory.GetFiles(folder, "state.json.*.tmp")
                .Where(file => Path.GetFileName(file) is { Length: 47 } name && name.AsSpan(11, 32).IndexOfAnyExcept("0123456789abcdef") < 0).ToArray()
            : [];
    /// <summary>
    /// The newest usable file left of a state (candidates and <c>.bak</c>, by write time; a candidate before a backup of the same time), and the newer
    /// ones that were refused. Writes nothing. A file that cannot be read now (held by another program) throws: an older one must not win instead.
    /// </summary>
    private static (string? Source, List<(string File, Exception Error)> Refused) Newest(string path)
    {
        var refused = new List<(string, Exception)>(); var backup = path + ".bak";
        foreach (var file in Candidates(path).Where(file => !File.Exists(file + RejectedSuffix))
            .Concat(File.Exists(backup) ? [backup] : []).Select(file => (Name: file, Time: File.GetLastWriteTimeUtc(file)))
            .OrderByDescending(file => file.Time).Select(file => file.Name).ToArray())
            try { var state = Deserialize(file); NativeSaveRepair.Repair(state); Validate(state); return (file, refused); }
            catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or OutOfMemoryException)) { refused.Add((file, error)); }
        return (null, refused);
    }
    /// <summary>
    /// Whether a workspace without a state file and without a usable leftover never held a saved state: no <c>.bak</c>, and no leftover is JSON. Such
    /// leftovers are candidates cut off while they were written; next to a state that was replaced once there would be a backup.
    /// </summary>
    private static bool NothingSaved(string path, List<(string File, Exception Error)> refused)
        => !File.Exists(path + ".bak") && !refused.Exists(item => IsJson(item.File));
    private static InvalidDataException Unrecoverable(string path, List<(string File, Exception Error)> refused) => new(
        $"The saved state {path} is missing, and no file left of it can be opened: "
        + string.Join("; ", refused.Select(item => $"{Path.GetFileName(item.File)} ({(item.Error is InvalidDataException ? item.Error.Message : "not a readable saved state")})"))
        + ". Nothing was changed. Start the server version that wrote these files, or put a good copy of the state in place as state.json.", refused[0].Error);
    /// <summary>Whether the text of a file, read as <see cref="Deserialize"/> reads it, is JSON of any shape.</summary>
    private static bool IsJson(string file)
    {
        try { using var text = File.OpenText(file); using var document = JsonDocument.Parse(text.ReadToEnd()); return true; }
        catch (JsonException) { return false; }
    }
    /// <summary>
    /// Read-only check of a workspace's saved state for a pre-launch report: the repairs opening the store would make (nothing is
    /// written) and, when the state would still be refused after them, the refusal. Takes no lease (a commit is an atomic replace, so
    /// a complete file is always read); the store's own open stays authoritative. A missing or unreadable state file is judged by the file the open
    /// would recover (<see cref="Newest"/>).
    /// </summary>
    public static (IReadOnlyList<NativeSaveRepairRecord> Repairs, InvalidDataException? Error) Inspect(string directory)
    {
        var target = Path.Combine(DangerouslyOffline.Client.LocalPaths.Directory(directory), "state.json");
        // A running commit can finish between two looks: the file chosen while the state file was away is then gone, and the state file is back.
        try { return InspectFile(target); }
        catch (FileNotFoundException) when (File.Exists(target)) { return InspectFile(target); }
    }
    private static (IReadOnlyList<NativeSaveRepairRecord> Repairs, InvalidDataException? Error) InspectFile(string target)
    {
        IReadOnlyList<NativeSaveRepairRecord> repairs = [];
        try
        {
            DatabaseState state;
            if (!File.Exists(target))
            {
                var (left, refused) = Newest(target);
                if (left is null) return (repairs, NothingSaved(target, refused) ? null : Unrecoverable(target, refused));
                state = Deserialize(left);
            }
            else
                try { state = Deserialize(target); }
                catch (JsonException) when (!IsJson(target) && Newest(target).Source is { } left) { state = Deserialize(left); }
            repairs = NativeSaveRepair.Repair(state);
            Validate(state);
            return (repairs, null);
        }
        catch (InvalidDataException error) { return (repairs, error); }
        catch (JsonException error) { return (repairs, new InvalidDataException("Saved state is not readable JSON.", error)); }
    }
    /// <summary>
    /// Loads the state file once, with the on-open repair, under the file lease: applies only derivable fixes and writes them only when the repaired state then validates
    /// completely. Order: repair in memory; validate in memory (an unrecoverable problem throws here, before anything is written, with
    /// the same error <see cref="Load"/> gives); copy the untouched file to <c>state.json.bak-autorepair-{UTC}</c>; commit the repaired
    /// state with the store's atomic replace; log each repair. The rewrite is gated on the repair list, not on bytes, so a legacy
    /// file whose load-time migrations (NativeCommanderSave.OnDeserialized) re-serialize differently is left alone.
    /// </summary>
    private (IReadOnlyList<NativeSaveRepairRecord> Repairs, DatabaseState State) LoadRepairedLocked()
    {
        var state = Deserialize(path);
        var repairs = NativeSaveRepair.Repair(state);
        Validate(state);
        if (repairs.Count == 0) return (repairs, state);
        var stamp = Path.Combine(DirectoryPath, AutoRepairBackupPrefix + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        var backup = Enumerable.Range(1, 100).Select(index => index == 1 ? stamp : stamp + "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault(candidate => !File.Exists(candidate)) ?? throw new IOException("Too many auto-repair backups in one second.");
        File.Copy(path, backup, overwrite: false);
        using (var copy = new FileStream(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) copy.Flush(flushToDisk: true);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(state, Wire.Json);
        PersistCandidate(encoded);
        foreach (var repair in repairs)
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning", "save.store", "save.autorepair",
                "A derivable saved field was inconsistent and was repaired on open.", new Dictionary<string, string?>
                { ["account"] = repair.AccountId, ["field"] = repair.Field, ["old"] = repair.OldValue, ["new"] = repair.NewValue, ["backupPath"] = backup });
        return (repairs, Load());
    }
    /// <summary>The state as it is on disk, validated. A state file that went missing under a running store (a commit that failed half-way) follows
    /// the rule of the open: recovered, or refused; empty only in a workspace where nothing was ever saved.</summary>
    private DatabaseState Load() {
        if (!File.Exists(path)) return OpenLocked().State;
        var candidate = Deserialize(path);
        Validate(candidate);
        return candidate;
    }
    private static DatabaseState Deserialize(string path)
    {
        string json;
        using (var text = File.OpenText(LocalPaths.FilePath(path))) json = text.ReadToEnd();
        var model = JsonSerializer.Deserialize<DatabaseState>(json, Wire.Json) ?? throw new InvalidDataException("Empty saved state.");
        MarkSetAside(model);
        return model;
    }
    /// <summary>
    /// Fail-soft start (spec 3.3): an account record that fails an identity check is set aside instead of refusing the whole state. The checks:
    /// an unknown role; an email that equals another account's email except for letter case (sign-in compares without case). (The spec's
    /// "transfer origin key used twice" arrives with pilot transfer; no other cross-record reference is stored today.) Of such a group the record whose email is already lower case
    /// stays (sign-in lower-cases the address, so it is the one that could sign in before); the others are set aside, all of them when none is
    /// lower case. Ledger and save checks stay fatal (<see cref="Validate"/>): world steps read every account's ledgers.
    /// </summary>
    internal static void MarkSetAside(DatabaseState state)
    {
        state.SetAside.Clear(); state.SetAsideRecords.Clear(); state.DuplicateEmailKept.Clear();
        if (state.Accounts is null) return;
        foreach (var (key, account) in state.Accounts)
        {
            if (account is null) continue;
            if (!AccountRoles.IsValid(account.Role)) state.SetAside[key] = "unknown role";
        }
        foreach (var group in state.Accounts.Where(pair => pair.Value is { Email.Length: > 0 }).GroupBy(pair => pair.Value.Email, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() < 2) continue;
            var kept = group.FirstOrDefault(pair => string.Equals(pair.Value.Email, pair.Value.Email.ToLowerInvariant(), StringComparison.Ordinal)).Key;
            if (kept is not null) state.DuplicateEmailKept.Add(kept);
            var reason = "duplicate email (letter case); " + (kept is null ? "no record kept (none is lower case)" : "kept record " + kept);
            foreach (var (key, _) in group)
                if (!string.Equals(key, kept, StringComparison.Ordinal)) state.SetAside.TryAdd(key, reason);
        }
        foreach (var key in state.SetAside.Keys) state.SetAsideRecords.Add(state.Accounts[key]);
    }
    private static void Validate(DatabaseState state)
    {
            Require(state.Schema is >= 1 and <= DatabaseState.CurrentSchema, "Unsupported state schema.");
            // A schema 1 file never holds a schema 2 member: the store raises the schema when it writes one (spec 3.6).
            Require(state.Schema >= 2 || state.Registration is null, "Saved state holds a schema 2 member under schema 1.");
            var accounts = state.Accounts.Values;
            // Set-aside records (MarkSetAside) are exempt from the identity checks only; every ledger check below still applies to them.
            Require(accounts.All(a => state.IsSetAside(a) || AccountRoles.IsValid(a.Role)), "Invalid saved account role.");
            var identities = new HashSet<uint>();
            Require(accounts.All(a => a.NativeUserId == 0 || identities.Add(a.NativeUserId)), "Duplicate saved private native user identity.");
            Require(accounts.All(a => a.NativeTutorial is { Flight: not null, OnFoot: not null }), "Invalid saved native tutorial state.");
            Require(accounts.All(a => NativeArxLedger.Valid(a.NativeArx)), "Invalid saved private ARX ledger.");
            Require(accounts.All(a => a.NativePreferences?.PrivacyMode is "PRIVATE" or "SQUADRON"), "Invalid saved native commander preferences.");
            try{foreach(var account in state.Accounts.Values)(account.NativeMissions??throw new ArgumentException("Missing native mission ledger.")).Validate();}
            catch(ArgumentException error){throw new InvalidDataException("Invalid saved native mission ledger.",error);}
            Require(accounts.All(a => NativeBookmarkData.Valid(a.NativeBookmarks)), "Invalid saved native bookmarks.");
            if(state.Accounts.Values.Any(account=>!NativeExplorationLedger.Valid(account.NativeExploration)))
                throw new InvalidDataException("Invalid saved native exploration ledger.");
            if(state.Accounts.Values.Any(account=>!NativeKnownBodySitesLedger.Valid(account.NativeKnownBodySites)))
                throw new InvalidDataException("Invalid saved native known body-site ledger.");
            if(state.Accounts.Values.Any(account=>!NativeFleetCarrierLedger.Valid(account.NativeFleetCarrier)))
                throw new InvalidDataException("Invalid saved native fleet carrier ledger.");
            if(state.Accounts.Values.Any(account=>!NativeScannableLedger.Valid(account.NativeScannables)))
                throw new InvalidDataException("Invalid saved native scannable ledger.");
            if(state.Accounts.Values.Any(account=>!NativeMaterialTraderLedger.Valid(account.NativeMaterialTrader)))
                throw new InvalidDataException("Invalid saved native material trader ledger.");
            if(state.Accounts.Values.Any(account=>!NativeCommunityGoalLedger.Valid(account.NativeCommunityGoals)))
                throw new InvalidDataException("Invalid saved native community goal ledger.");
            if(state.Accounts.Values.Any(account=>!NativeEngineeringLedger.Valid(account.NativeEngineering)))
                throw new InvalidDataException("Invalid saved native engineering ledger.");
            if(state.Accounts.Values.Any(account=>!NativeStatisticsLedger.Valid(account.NativeStatistics)))
                throw new InvalidDataException("Invalid saved native statistics ledger.");
            if(state.Accounts.Values.Any(account=>!NativePowerplayLedger.Valid(account.NativePowerplay)))
                throw new InvalidDataException("Invalid saved native Powerplay ledger.");
            if(state.Accounts.Values.Any(account=>!DangerouslyOffline.Core.NativeJustice.Valid(account.NativeJustice)))
                throw new InvalidDataException("Invalid saved native justice ledger.");
            if(state.Accounts.Values.Any(account=>!DangerouslyOffline.Core.NativeWallet.Valid(account.NativeWallet)))
                throw new InvalidDataException("Invalid saved native wallet ledger.");
            if(state.Accounts.Values.Any(account=>!NativeShadowBrokerLedger.Valid(account.NativeShadowBroker)))
                throw new InvalidDataException("Invalid saved shadow broker ledger.");
            if(state.Accounts.Values.Any(account=>!NativeTerminalLedger.Valid(account.NativeTerminal)))
                throw new InvalidDataException("Invalid saved terminal action ledger.");
            if(state.Accounts.Values.Any(account=>!NativeOperationLedger.Valid(account.NativeOperations)))
                throw new InvalidDataException("Invalid saved operation reward ledger.");
            if(!NativeOrganicWorld.Valid(state.NativeOrganics)||state.Accounts.Values.Any(account=>!NativeOrganicLedger.Valid(account.NativeOrganics)))
                throw new InvalidDataException("Invalid saved exobiology state.");
            if(state.Accounts.Values.Any(account=>!NativePermitLedger.Valid(account.NativePermits)))
                throw new InvalidDataException("Invalid saved permit purchase ledger.");
            if(state.Accounts.Values.Any(account=>!NativeMiningLedger.Valid(account.NativeMining)))
                throw new InvalidDataException("Invalid saved mining state.");
            if(state.Accounts.Values.Any(account=>!NativeAlarmLedger.Valid(account.NativeAlarm)))
                throw new InvalidDataException("Invalid saved alarm mode state.");
            if(state.Accounts.Values.Any(account=>!NativeCrime2Ledger.Valid(account.NativeCrime2)))
                throw new InvalidDataException("Invalid saved crime2 ledger.");
            if(state.Accounts.Values.Any(account=>!NativeStore2Ledger.Valid(account.NativeStore2)))
                throw new InvalidDataException("Invalid saved store basket ledger.");
            if(!DangerouslyOffline.Core.NativeBank.Valid(state.NativeBanks)||state.Accounts.Values.Any(account=>!DangerouslyOffline.Core.NativeBank.Valid(account.NativeBank)))
                throw new InvalidDataException("Invalid saved bank state.");
            ValidateResources(state);
            foreach (var account in accounts)
                try { account.NativeSave?.ValidateCurrent(account); }
                catch (Exception fault) when (fault is OverflowException or InvalidOperationException or ArgumentException) {
                    throw new InvalidDataException(message: "Invalid saved native commander state.", innerException: fault);
                }
    }
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
    private static void ValidateResources(DatabaseState state)
    {
        const string errorMessage = "Invalid saved native resource configuration.";
        if (state.NativeResourceRevision < 0 || state.NativeResources is null)
            throw new InvalidDataException(errorMessage, new ArgumentException("Invalid native resource state."));
        try { state.NativeResources.Validate(); }
        catch (ArgumentException invalid) { throw new InvalidDataException(errorMessage, invalid); }
    }
    public Task<T> Read<T>(Func<DatabaseState, T> operation) => Read(operation, null);
    /// <summary>
    /// <see cref="Read{T}(Func{DatabaseState, T})"/> that calls <paramref name="entered"/> as soon as the store gate is held, before the file
    /// lease and the load (the mission board warm-up marks itself "in the store" there; a throw from it releases the gate and reads nothing).
    /// </summary>
    internal Task<T> Read<T>(Func<DatabaseState, T> operation, Action? entered) =>
        UnderLease(() => operation(Load()), entered);

    /// <summary>The state file's size and last write time: changes with every commit of any store instance or process (an atomic replace).</summary>
    internal readonly record struct FileStamp(long Length, DateTime WrittenUtc);
    /// <summary>The state file's stamp now (null: no state file yet). A stat only: no gate, no lease.</summary>
    internal FileStamp? Stamp()
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
    }
    /// <summary>
    /// The state object of this instance's latest finished update and the state file's stamp taken under its lease right after it (committed or
    /// unchanged). A caller that compares the object with the one its own operation saw knows the stamp belongs to its transaction; while
    /// <see cref="Stamp"/> still equals it, no writer has changed the file since (OfflineGameData's digest read snapshot).
    /// </summary>
    internal LastUpdateRecord? LastUpdate { get => Volatile.Read(ref lastUpdate); private set => Volatile.Write(ref lastUpdate, value); }
    private LastUpdateRecord? lastUpdate;
    /// <summary>One <see cref="LastUpdate"/> value, published as one reference (a reader never pairs one update's state with another's stamp).</summary>
    internal sealed record LastUpdateRecord(DatabaseState State, FileStamp? Stamp);

    public Task<T> Update<T>(Func<DatabaseState, T> operation) =>
        UnderLease(() => UpdateLocked(operation), null);

    private async Task<T> UnderLease<T>(Func<T> action, Action? entered)
    {
        // storeWaitMs of the caller's operation.end / rpc.work row: the wait for this gate and for the workspace.lock lease.
        long queued = Stopwatch.GetTimestamp();
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            entered?.Invoke();
            ObjectDisposedException.ThrowIf(closed, this);
            SafeFileHandle lease;
            try { lease = await AcquireFileLeaseAsync().ConfigureAwait(false); }
            finally { NativeCallTiming.AddStoreWait(queued); }
            using (lease) return action();
        }
        finally { gate.Release(); }
    }
    /// <summary>
    /// Synchronous update for callers that hold another lock (the UDP world gate). It waits at most <paramref name="wait"/>
    /// for the store, so a concurrent HTTP update that needs that other lock is never deadlocked: the caller gets false and
    /// rejects its request instead. Same transaction semantics as <see cref="Update{T}"/>: a throwing operation writes nothing.
    /// A transient hold on the state file is retried only within what is left of <paramref name="wait"/> (at least
    /// <see cref="MinimumCommitRetry"/>), not the full <see cref="CommitRetry"/>, so the world gate stays near its bound.
    /// </summary>
    internal bool TryUpdate<T>(TimeSpan wait, Func<DatabaseState, T> operation, out T result)
    {
        result = default!;
        long started = Stopwatch.GetTimestamp();
        if (!gate.Wait(wait)) { NativeCallTiming.AddStoreWait(started); return false; }
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            SafeFileHandle? lease;
            try { lease = AcquireFileLease(wait); }
            finally { NativeCallTiming.AddStoreWait(started); }
            using var held = lease;
            if (lease is null) return false;
            result = UpdateLocked(operation, () => wait - System.Diagnostics.Stopwatch.GetElapsedTime(started) is var left && left > MinimumCommitRetry ? left : MinimumCommitRetry);
            return true;
        }
        finally { gate.Release(); }
    }
    /// <param name="commitLimit">Evaluated just before the replace: the retry bound for <see cref="Commit(string,string,TimeSpan?)"/>
    /// (null: <see cref="CommitRetry"/>).</param>
    private T UpdateLocked<T>(Func<DatabaseState, T> operation, Func<TimeSpan>? commitLimit = null)
    {
        {
            // AcquireFileLease is already held, matching the migration marker writer.
            DangerouslyOffline.Client.WorkspaceOwnership.RequireLocal(DirectoryPath);
            DatabaseState next = Load();
            var previous = Encode(next);
            // Wallet anchor and terminal projection before the operation (TerminalConcept CONCEPT.md 9.1 / 9.3).
            var credits = next.Accounts.ToDictionary(pair => pair.Key, pair => pair.Value.Commander.Credits, StringComparer.Ordinal);
            var events = Events;
            // Each account's projection and events are rendered in the language of that account's terminal (TerminalLanguage.ViewerLanguage), taken once
            // here so the projections before and after the update compare in one language, whoever made the update.
            var english = events is null ? null : next.Accounts.Keys.Where(TerminalLanguage.Viewer).ToDictionary(id => id, TerminalLanguage.ViewerLanguage, StringComparer.Ordinal);
            var projections = events is null ? null : Project(next, english!, Places);
            var setAsideBefore = new HashSet<string>(next.SetAside.Keys, StringComparer.Ordinal);
            T result = operation(next);
            // The first write of a schema 2 member writes schema 2 (spec 3.6); a state without one keeps the schema it had.
            if (next.Registration is not null && next.Schema < 2) next.Schema = 2;
            // Reconciliation: every balance change is a wallet row (explicit, attributed or reconcile) before the state is encoded.
            var rows = NativeWallet.Settle(next, credits, Clock(), WalletWriter, WalletJournal);
            var encoded = Encode(next);
            if (encoded.AsSpan().SequenceEqual(previous))
            {
                // Nothing to write, but the commander may have moved inside the system (the journal place is memory only, T-124): publish that alone.
                if (events is not null && projections is not null && Places is not null
                    && next.Accounts.Any(pair => projections.TryGetValue(pair.Key, out var was) && was.Place != TerminalProjection.PlaceKey(pair.Value, Places)))
                    PublishEvents(events, projections, next, rows, english!);
                LastUpdate = new(next, Stamp());
                return result;
            }
            // The candidate passes the checks every load makes before it replaces the file (Fable audit 2026-11-12: an operation that left an invalid
            // ledger was written and the next load refused the whole save). A refused candidate fails the operation; nothing is written.
            try
            {
                // An update may resolve a set-aside record (an administrator fixes it) but never create one: that would be a broken write.
                MarkSetAside(next);
                if (next.SetAside.Keys.FirstOrDefault(id => !setAsideBefore.Contains(id)) is { } broken)
                    throw new InvalidDataException("An update would have written an account record that the load sets aside: " + next.SetAside[broken] + ".");
                Validate(next);
            }
            catch (InvalidDataException error)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("error", "save.store", "save.invalid.refused",
                    "An update would have written a state the store refuses to load; it was rejected and nothing was written.",
                    new Dictionary<string, string?> { ["targetPath"] = path }, error);
                throw;
            }
            LastUpdate = null;
            PersistCandidate(encoded, commitLimit, ReportCommitFailure);
            LastUpdate = new(next, Stamp());
            // Durable now. Terminal events are numbered and queued while the store lock is still held, so their order is the commit order
            // and no read can see this state before its events exist. Never fails the committed update.
            if (events is not null) PublishEvents(events, projections, next, rows, english!);
            return result; // committed (and published): the operation's own answer
        }
    }
    /// <summary>The bytes of a state as the state file holds them (extracted section, docs/contracts/core-state/StateStore.md).</summary>
    private static byte[] Encode(DatabaseState state) {
        var shape = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<DatabaseState>)Wire.Json.GetTypeInfo(typeof(DatabaseState));
        return JsonSerializer.SerializeToUtf8Bytes(state, shape);
    }
    private void PersistCandidate(byte[] bytes, Func<TimeSpan>? commitLimit = null,
        Action<string, Exception>? onCommitFailure = null)
    {
        var candidate = Path.Combine(DirectoryPath, $"state.json.{Guid.NewGuid():N}.tmp");
        var handle = File.OpenHandle(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var complete = false; var existed = File.Exists(path);
        try
        {
            using (handle)
            {
                RandomAccess.Write(handle, bytes, 0);
                RandomAccess.FlushToDisk(handle);
            }
            complete = true;
            try { Commit(candidate, path, commitLimit?.Invoke() ?? CommitRetry, CommitStep); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                onCommitFailure?.Invoke(candidate, error);
                throw; // Commit already retried and restored what it could.
            }
        }
        finally
        {
            // A commit that failed was reported to the caller, who may send the update again, so it must never appear later. Only when the state
            // file was lost and no usable backup is left does the complete candidate stay: it is then the only copy of the progress there is.
            if (!complete || !existed || File.Exists(path) || BackupUsable(path + ".bak")) DeleteRejected(candidate);
        }
    }
    private const string RejectedSuffix = ".rejected";
    /// <summary>A scanner may hold both the backup and the candidate beyond the retry window.
    /// Persist the rejection before returning a failure. Recovery must never replay that transaction.</summary>
    private static void DeleteRejected(string candidate)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (; ; )
            try { File.Delete(candidate); return; }
            catch (Exception error) when (Transient(error) && System.Diagnostics.Stopwatch.GetElapsedTime(started) < CommitRetry * 3) { Thread.Sleep(20); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                using var marker = new FileStream(candidate + RejectedSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
                return;
            }
    }
    /// <summary>Whether a load can recover from this backup. One that another program holds now counts: it is the state file the failed replace renamed.</summary>
    private static bool BackupUsable(string backup)
    {
        if (!File.Exists(backup)) return false;
        try { var state = Deserialize(backup); NativeSaveRepair.Repair(state); Validate(state); return true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return Transient(error); }
    }
    /// <summary>One replace-or-move step of this store's commits; a seam for fault tests.</summary>
    internal Action<string, string> CommitStep { get; set; } = ReplaceOrMove;
    /// <summary>Logs a commit that failed for good (save.store / save.atomic.failed) with the paths a person needs to recover by hand.</summary>
    private void ReportCommitFailure(string candidate, Exception error) {
        var sink = OfflineDiagnostics.Current;
        if (sink is null) return;
        var inPlace = File.Exists(path);
        var details = new Dictionary<string, string?> {
            ["targetPath"] = path,
            ["candidatePath"] = candidate,
            ["backupPath"] = path + ".bak",
            ["targetExists"] = inPlace.ToString()
        };
        // Commit puts the replaced file back when it can; when that failed too (or there never was one) nothing is in place.
        var message = inPlace
            ? "The state file could not be replaced; the state file from before this commit is in place."
            : "The state file could not be replaced and no state file is in place; a previous state, if there was one, is at the backup path. The next load recovers the backup; the candidate is kept only when no usable backup is left.";
        sink.Write("error", "save.store", "save.atomic.failed", message, details, error);
    }

    /// <summary>The terminal event log this store publishes to after each commit: the one set here, else TerminalEventBus.Current (set only in
    /// the server process, also for stores opened before it, such as the workspace's); null publishes nothing and skips the projection.</summary>
    internal TerminalEventBus? Events { get => events ?? TerminalEventBus.Current; set => events = value; }
    private TerminalEventBus? events;
    /// <summary>Display names for the published events (the game session catalogs); null leaves names out.</summary>
    internal ITerminalNames? Names { get; set; }
    /// <summary>The commanders' last journal places (the game session's; the Missions tab's groups); null: the projection and events use the save only.</summary>
    internal NativeCommanderPlaces? Places { get; set; }
    /// <summary>The writer a balance change no capture point explained is attributed to (the workspace: administrator edits, onboarding,
    /// profile imports); null writes a reconcile row (the game session store, where every change should have a capture point).</summary>
    internal (string Category, string Source, string Label)? WalletWriter { get; set; }
    /// <summary>The wallet's monthly journal in this workspace (rows beyond the newest 500 leave state.json; TERMINAL-API.md 3.1).</summary>
    internal NativeWalletJournal WalletJournal => walletJournal ??= new NativeWalletJournal(DirectoryPath);
    private NativeWalletJournal? walletJournal;
    /// <summary>Wallet row time (unix seconds); a test seam.</summary>
    internal Func<long> Clock { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static Dictionary<string, TerminalProjection>? Project(DatabaseState state, Dictionary<string, string> english, NativeCommanderPlaces? places)
    {
        static TerminalProjection Take(string id, AccountState account, DatabaseState state, Dictionary<string, string> english, NativeCommanderPlaces? places)
        { using (TerminalLanguage.Scope(english.GetValueOrDefault(id) ?? TerminalLanguage.Default)) return TerminalProjection.Take(account, state.NativeBanks, places); }
        try { return state.Accounts.Where(pair => pair.Value.NativeSave is not null).ToDictionary(pair => pair.Key, pair => Take(pair.Key, pair.Value, state, english, places), StringComparer.Ordinal); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning", "terminal.events", "projection.failed", "The terminal projection failed; this commit publishes a resync.", exception: error);
            return null;
        }
    }
    private void PublishEvents(TerminalEventBus events, Dictionary<string, TerminalProjection>? before, DatabaseState state, Dictionary<string, List<NativeWalletRow>>? rows,
        Dictionary<string, string> english)
    {
        foreach (var (id, account) in state.Accounts)
        {
            if (account.NativeSave is null) continue;
            try
            {
                using var language = TerminalLanguage.Scope(english.GetValueOrDefault(id) ?? TerminalLanguage.Default);
                if (before is null) { events.Publish(id, [("resync", new System.Text.Json.Nodes.JsonObject { ["reason"] = "gap", ["tabs"] = new System.Text.Json.Nodes.JsonArray("all") })]); continue; }
                var after = TerminalProjection.Take(account, state.NativeBanks, Places);
                events.Publish(id, TerminalProjection.Diff(before.GetValueOrDefault(id), after, account, rows?.GetValueOrDefault(id), Names, Clock(), Places));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning", "terminal.events", "publish.failed", "Terminal events of a committed update were not published.",
                    new Dictionary<string, string?> { ["account"] = id }, error);
                events.Publish(id, [("resync", new System.Text.Json.Nodes.JsonObject { ["reason"] = "gap", ["tabs"] = new System.Text.Json.Nodes.JsonArray("all") })]);
            }
        }
    }
    /// <summary>How long a commit retries a transient hold on the target, its backup or the candidate.</summary>
    internal static readonly TimeSpan CommitRetry = TimeSpan.FromSeconds(1);
    /// <summary>The least retry window <see cref="TryUpdate{T}"/> gives a commit when its wait budget is already spent.</summary>
    internal static readonly TimeSpan MinimumCommitRetry = TimeSpan.FromMilliseconds(5);
    /// <summary>
    /// Atomic replace (or first move) of a flushed candidate over <paramref name="path"/>, keeping the previous file as
    /// <c>path.bak</c>; used by this store and <see cref="SharedGalaxyStore"/>. On Windows a scanner or indexer briefly opens a
    /// just-written file without delete sharing, which fails ReplaceFile with a sharing violation; that is retried within
    /// <paramref name="limit"/> (default <see cref="CommitRetry"/>). A lasting hold or any other error is thrown as before.
    /// Every attempt re-checks the target: a ReplaceFile that renamed the target away before failing
    /// (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2) is completed by a move. If the commit still fails while the target it started with
    /// is missing and its backup holds it, the backup is renamed back first, so a failed update only fails: the next load reads
    /// the previous state. When that fails too, the next load recovers it from the backup (<see cref="RecoverLocked"/>).
    /// </summary>
    internal static void Commit(string temporary, string path, TimeSpan? limit = null) => Commit(temporary, path, limit ?? CommitRetry, ReplaceOrMove);
    /// <summary>One commit step without retry: swaps the candidate in and keeps the replaced file as <c>path.bak</c>, or moves it when there is nothing to replace.</summary>
    internal static void ReplaceOrMove(string temporary, string path) {
        if (!File.Exists(path)) { File.Move(temporary, path); return; }
        File.Replace(temporary, path, path + ".bak");
    }
    /// <param name="attempt">One replace-or-move step (<see cref="ReplaceOrMove"/>; a seam for fault tests).</param>
    internal static void Commit(string temporary, string path, TimeSpan limit, Action<string, string> attempt)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp(); var existed = File.Exists(path);
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try { attempt(temporary, path); return; }
            catch (Exception error) when (Transient(error) && System.Diagnostics.Stopwatch.GetElapsedTime(started) < limit) { Thread.Sleep(delay); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                if (existed) RestoreBackup(path);
                throw;
            }
        }
    }
    private static bool Transient(Exception error)
        => error is UnauthorizedAccessException || error is IOException && (error.HResult & 0xFFFF) is 32 or 33 or 1175 or 1176 or 1177;
    /// <summary>Renames <c>path.bak</c> back over a missing target (bounded retry). If that fails too the backup stays for recovery
    /// and the caller still sees the commit's own error.</summary>
    private static void RestoreBackup(string path)
    {
        long started = Stopwatch.GetTimestamp();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 50))
        {
            try { if (!File.Exists(path) && File.Exists(path + ".bak")) File.Move(path + ".bak", path); return; }
            catch (Exception error) when (Transient(error) && System.Diagnostics.Stopwatch.GetElapsedTime(started) < CommitRetry) { Thread.Sleep(delay); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        }
    }
    public string Backup(CommanderState commander) =>
        WriteBackup(commander.Id, () => commander.Public());

    /// <summary>Inside the admitted player's update transaction, before the first savegame is served.
    /// Older onboarded pilots can have a locker with no equipment at all.</summary>
    public void RepairMissingFlightSuit(AccountState account)
    {
        if (!account.NativeTutorial.HasChosenStarterPack || !NativeFlightSuit.NeedsStarter(account)) return;
        var before = OfflineWorkspace.PilotBackup(account, account.NativeSave!.ExportCurrent(account));
        NativeFlightSuit.Issue(account);
        account.Commander.Revision = checked(account.Commander.Revision + 1);
        account.NativeSave.ValidateCurrent(account);
        BackupTestPilot(account.Commander.Id, before);
    }

    internal string BackupTestPilot(string commanderId, JsonElement before) =>
        WriteBackup(commanderId + "-test-pilot", () => before);

    /// <summary>The newest pilot editor backups kept per commander (docs/v2/TEST-PILOT-EDITOR.md).</summary>
    public const int PilotEditorBackupsKept = 10;
    /// <summary>The before-image of a pilot editor save. The one-time repairs keep their own <c>-test-pilot</c> files, which are never pruned.</summary>
    internal string BackupPilotEditor(string commanderId, JsonElement before) =>
        WriteBackup(commanderId + "-pilot-editor", () => before);
    /// <summary>Keeps the newest <see cref="PilotEditorBackupsKept"/> pilot editor backups of the commander (after a committed save); best effort.</summary>
    /// <param name="written">The backup of that save.</param>
    internal void PrunePilotEditorBackups(string commanderId, string written) => PruneBackups(commanderId + "-pilot-editor", PilotEditorBackupsKept, written);

    internal string BackupDirector(string commanderId, JsonElement before) =>
        WriteBackup(commanderId + "-director", () => before);

    public string BackupNative(AccountState account) =>
        WriteBackup(account.Commander.Id + "-native", () => new
        {
            commander = account.Commander.Public(),
            nativeSave = account.NativeSave?.ExportCurrent(account),
            nativeTutorial = NativeTutorialSelection.FromProfile(account.NativeTutorial)
        });

    private string WriteBackup<T>(string prefix, Func<T> projection)
    {
        var folder = Directory.CreateDirectory(Path.Combine(DirectoryPath, "inventory-backups"));
        var basename = $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Wire.Id()}.json";
        using var output = File.Open(Path.Combine(folder.FullName, basename), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, projection(), Wire.Json);
        output.Flush(flushToDisk: true);
        return basename;
    }
    /// <summary>The newest alarm-mode backups kept per commander (docs/ALARM-MODE.md section 6).</summary>
    public const int AlarmBackupsKept = 5;
    /// <summary>Backup before an alarm-mode rescue: every member the rescue changes (save, missions, combat ledger, on-foot inventory, alarm ledger).
    /// Password material is never written. <see cref="PruneAlarmBackups"/> keeps the newest <see cref="AlarmBackupsKept"/> after a committed rescue.</summary>
    public string BackupAlarm(AccountState account)
    {
        var written = WriteBackup(account.Commander.Id + "-alarm", () => new JsonObject {
            ["commander"] = Wire.Tree(account.Commander.Public(), typeof(JsonNode)),
            ["nativeSave"] = Wire.Tree(account.NativeSave, typeof(NativeCommanderSave)),
            ["nativeMissions"] = Wire.Tree(account.NativeMissions, typeof(NativeMissionLedger)),
            ["nativeCombat"] = Wire.Tree(account.NativeCombat, typeof(NativeCombatLedger)),
            ["nativeProfile"] = Wire.Tree(account.NativeProfile, typeof(NativeProfileLedger)),
            ["nativeAlarm"] = Wire.Tree(account.NativeAlarm, typeof(NativeAlarmLedger))
        });
        return written;
    }
    /// <summary>Removes a backup this store wrote (a refused alarm rescue); best effort.</summary>
    public void DeleteBackup(string basename)
    {
        if (basename.Length == 0 || basename != Path.GetFileName(basename)) return;
        try { File.Delete(Path.Combine(DirectoryPath, "inventory-backups", basename)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Keeps the newest <see cref="AlarmBackupsKept"/> alarm backups of the commander (after a committed rescue); best effort.</summary>
    /// <param name="written">The backup of that rescue.</param>
    public void PruneAlarmBackups(AccountState account, string written) => PruneBackups(account.Commander.Id + "-alarm", AlarmBackupsKept, written);

    /// <param name="written">The backup just written: always the newest one, whatever the PC's clock says.</param>
    private void PruneBackups(string prefix, int kept, string written)
    {
        try
        {
            var folder = Path.Combine(DirectoryPath, "inventory-backups");
            if (!Directory.Exists(folder)) return;
            // Names sort by time (yyyyMMdd-HHmmss), then by the random id; files of one second keep an arbitrary order among themselves.
            // A file from the future is older than the moment the PC's clock was set back, so it goes before the files written since.
            var now = DateTime.UtcNow;
            foreach (var old in Directory.GetFiles(folder, prefix + "-*.json").Select(Path.GetFileName).OfType<string>()
                .Where(name => name != written && name.Length > prefix.Length + 16 && char.IsAsciiDigit(name[prefix.Length + 1]))
                .Select(name => (Name: name, Time: File.GetCreationTimeUtc(Path.Combine(folder, name))))
                .OrderBy(file => file.Time > now).ThenByDescending(file => file.Time).ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .Select(file => file.Name).Skip(kept - 1))
                File.Delete(Path.Combine(folder, old));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Backup before a profile import: everything the import replaces (name, save, reputation, engineering, profile ledger).
    /// Password material is never written.</summary>
    public string BackupProfile(AccountState account) => WriteBackup(account.Commander.Id + "-profile", () => new JsonObject {
        ["displayName"] = account.DisplayName,
        ["commander"] = Wire.Tree(account.Commander.Public(), typeof(JsonNode)),
        ["nativeSave"] = Wire.Tree(account.NativeSave, typeof(NativeCommanderSave)),
        ["nativeReputation"] = Wire.Tree(account.NativeReputation, typeof(NativeReputationLedger)),
        ["nativeEngineering"] = Wire.Tree(account.NativeEngineering, typeof(NativeEngineeringLedger)),
        ["nativeProfile"] = Wire.Tree(account.NativeProfile, typeof(NativeProfileLedger)),
        ["nativeArx"] = Wire.Tree(account.NativeArx, typeof(NativeArxLedger)),
        ["nativeBookmarks"] = Wire.Tree(account.NativeBookmarks, typeof(List<NativeBookmark>)),
        // Powerplay (S1 watch item): a profile import replaces the pledge ledger, so its backup carries it too.
        ["nativePowerplay"] = Wire.Tree(account.NativePowerplay, typeof(NativePowerplayLedger))
    });
    /// <summary>Backup before a Powerplay administrator command (native/powerplay): the Powerplay ledger and the operator's saved copy.</summary>
    public string BackupPowerplay(AccountState account) => WriteBackup(account.Commander.Id + "-powerplay", () => new JsonObject {
        ["nativePowerplay"] = Wire.Tree(account.NativePowerplay, typeof(NativePowerplayLedger)),
        ["nativePowerplaySnapshot"] = Wire.Tree(account.NativePowerplaySnapshot, typeof(NativePowerplayLedger))
    });
    /// <summary>Backup before an offline carrier rename (set-carrier-name): the owned fleet carrier ledger.</summary>
    public string BackupFleetCarrier(AccountState account) => WriteBackup(account.Commander.Id + "-fleetcarrier", () => new JsonObject {
        ["nativeFleetCarrier"] = Wire.Tree(account.NativeFleetCarrier, typeof(NativeFleetCarrierLedger))
    });
    /// <summary>Backup before the faction-id migration: every ledger it may rewrite (reputation, combat, missions, inbox).</summary>
    public string BackupFactionIds(AccountState account) => WriteBackup(account.Commander.Id + "-factionids", () => new JsonObject {
        ["nativeReputation"] = Wire.Tree(account.NativeReputation, typeof(NativeReputationLedger)),
        ["nativeCombat"] = Wire.Tree(account.NativeCombat, typeof(NativeCombatLedger)),
        ["nativeMissions"] = Wire.Tree(account.NativeMissions, typeof(NativeMissionLedger)),
        ["inbox"] = account.NativeSave is { } save ? Wire.Tree(save.Inbox, typeof(IReadOnlyList<NativeInboxMessage>)) : null
    });
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromSeconds(10);
    private const int LeasePollMilliseconds = 15;

    private SafeFileHandle OpenLease() =>
        File.OpenHandle(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>
    /// The lease is held by another handle. Windows: ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33) in the low word of the HResult.
    /// Unix: .NET emulates FileShare.None with flock(LOCK_EX|LOCK_NB) and throws the same "being used by another process" IOException with the raw
    /// errno EWOULDBLOCK as its HResult (dotnet/runtime Interop.GetExceptionForIoErrno: 11 on Linux, 35 on macOS/BSD). Before this check knew the
    /// errno, every contended lease on the Linux TEST server failed at once with that message instead of waiting (owner login 2026-12-04 12:31:09:
    /// a Powerplay digest page answered 500).
    /// </summary>
    internal static bool HeldByAnotherHandle(IOException error) =>
        OperatingSystem.IsWindows() ? (error.HResult & 0xffff) is 32 or 33
        : error.HResult == (OperatingSystem.IsLinux() ? 11 : 35);

    private async Task<SafeFileHandle> AcquireFileLeaseAsync()
    {
        var elapsed = Stopwatch.StartNew();
        for (;;)
        {
            try { return OpenLease(); }
            catch (IOException error) when (HeldByAnotherHandle(error) && elapsed.Elapsed < LeaseTimeout)
            {
                await Task.Delay(LeasePollMilliseconds).ConfigureAwait(false);
            }
        }
    }
    /// <summary>
    /// Synchronous lease for <see cref="TryUpdate{T}"/>, null after <paramref name="limit"/>. It sleeps on the calling thread: awaiting
    /// pooled delay continuations under GetResult made the bound depend on the thread pool, so a starved pool stretched a 250 ms wait
    /// to seconds while the caller held the world gate.
    /// </summary>
    private SafeFileHandle? AcquireFileLease(TimeSpan limit, bool required = false)
    {
        var elapsed = Stopwatch.StartNew();
        for (;;)
        {
            try { return OpenLease(); }
            catch (IOException error) when (HeldByAnotherHandle(error))
            {
                if (elapsed.Elapsed >= limit)
                {
                    if (required) throw;
                    return null;
                }
                Thread.Sleep(LeasePollMilliseconds);
            }
        }
    }
    /// <summary>Closes the store: an operation in progress finishes, every queued or later one is refused. No file is deleted or kept open.</summary>
    public async ValueTask DisposeAsync() {
        closed = true;
        // Passing through the gate once lets a running operation end before the caller continues.
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        gate.Release();
    }
}
