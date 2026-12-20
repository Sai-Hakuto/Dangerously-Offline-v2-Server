using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Settings;

namespace DangerouslyOffline.Core.Mods;

/// <summary>What capabilities announce of the active set (contract section 5): counts and hashes only, never package names.</summary>
public sealed record ServerModSetSummary(int Revision, string GameplaySetId, string ManifestSha256, int Packages, long Bytes, bool Lab);

/// <summary>
/// The server side of server-owned mod sets, phase S1 (docs/mods/SERVER-MODS-S1.md, spec 3.3): the content-addressed package store, chunked uploads
/// by token, drafts, staged set manifests and the one active set, all under <c>&lt;data root&gt;/mods/</c>:
/// <c>store/&lt;sha256&gt;.edomod</c> (immutable), <c>upload/&lt;token&gt;.part</c>, <c>drafts/&lt;sha256&gt;.json</c>, <c>sets/&lt;revision&gt;/manifest.json</c>
/// (the bytes as written are the manifest; they are never re-serialised), <c>pending.json</c>, <c>active.json</c> and <c>log.jsonl</c> (who, what, when;
/// account ids only, never names, emails, passwords or tokens). Every file is written temp → flush → rename.
/// <para>
/// Locks: admin operations run under this store's gate; the switch of <c>mods.apply</c> runs inside the host's <c>WhenIdleAsync</c> (the admission
/// gate) while the store gate is held, so the order is always store gate → admission. Anything that runs under admission (the connect check
/// <see cref="AdmissionRefusal"/>, capabilities, health) reads only the immutable active snapshot and never takes the store gate.
/// </para>
/// </summary>
public sealed class ServerModStore
{
    /// <summary>Registered server setting (GameSettingsRegistry): off unless 1/on/true. TEST only; the live server never sets it.</summary>
    public const string Variable = "EDO_SERVER_MODS";
    public const string ViewFormat = "edo-server-mods/1", ActiveFormat = "edo-server-mods-active/1", PendingFormat = "edo-server-mods-pending/1";
    public const int UploadChunk = 262144, DownloadChunk = 1048576, MaxUploads = 16, MaxSessions = 256;
    public const long MaxStoreBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    public static bool Enabled(string? setting) => setting?.Trim().ToLowerInvariant() is "1" or "on" or "true";

    /// <summary>The active set as one immutable value; swapped whole by apply.</summary>
    private sealed record ActiveSet(int Revision, byte[] Manifest, string ManifestSha256, string? ActivatedUtc, string GameplaySetId, bool Lab,
        IReadOnlyDictionary<string, long> Packages)
    {
        internal ServerModSetSummary Summary => new(Revision, GameplaySetId, ManifestSha256, Packages.Count, Packages.Values.Sum(), Lab);
    }
    private sealed record PendingSet(int Revision, byte[] Manifest, string ManifestSha256, string StagedUtc, int BaseRevision);
    private sealed class Upload(string account, string kind, string sha256, long bytes, string part, DateTimeOffset expires)
    {
        internal readonly string Account = account, Kind = kind, Sha256 = sha256, Part = part;
        internal readonly long Bytes = bytes;
        internal long Received;
        internal DateTimeOffset Expires = expires;
    }
    private sealed record Session(string Account, string ManifestSha256, DateTimeOffset Expires);

    private readonly string root, storeDirectory, uploadDirectory, draftDirectory, setDirectory, activeFile, pendingFile, logFile;
    private readonly Func<int> onlinePlayers;
    private readonly Func<Func<Task>, Task<bool>> whenIdle;
    private readonly TimeProvider clock;
    private readonly long quota;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, ServerModSetPackage> store = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Upload> uploads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private volatile ActiveSet active;
    private PendingSet? pending;
    private JsonObject? lastResult;

    /// <param name="root">The mods folder (<c>Path.Combine(dataRoot, "mods")</c>); created when missing.</param>
    /// <param name="onlinePlayers">Sessions now (the number of /game/health).</param>
    /// <param name="whenIdle">The host's WhenIdleAsync: runs the action only with zero sessions under the admission gate; false = nothing ran.</param>
    /// <param name="quota">Most bytes under the mods folder (uploads in flight included); beyond it an upload is 507 <c>quota</c>.</param>
    public ServerModStore(string root, Func<int> onlinePlayers, Func<Func<Task>, Task<bool>> whenIdle, TimeProvider? clock = null, long quota = MaxStoreBytes)
    {
        this.quota = quota;
        this.root = Path.GetFullPath(root);
        storeDirectory = Path.Combine(this.root, "store");
        uploadDirectory = Path.Combine(this.root, "upload");
        draftDirectory = Path.Combine(this.root, "drafts");
        setDirectory = Path.Combine(this.root, "sets");
        activeFile = Path.Combine(this.root, "active.json");
        pendingFile = Path.Combine(this.root, "pending.json");
        logFile = Path.Combine(this.root, "log.jsonl");
        this.onlinePlayers = onlinePlayers;
        this.whenIdle = whenIdle;
        this.clock = clock ?? TimeProvider.System;
        foreach (var directory in new[] { this.root, storeDirectory, uploadDirectory, draftDirectory, setDirectory })
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        // Upload tokens live in memory, so a part from an earlier run can never be continued.
        foreach (var part in Directory.EnumerateFiles(uploadDirectory)) TryDelete(part);
        LoadStore();
        active = LoadActive();
        pending = LoadPending();
        lastResult = LoadLastResult();
    }

    /// <summary>The active set's announcement for capabilities and health (no lock: a snapshot).</summary>
    public ServerModSetSummary Active => active.Summary;

    // ---------------------------------------------------------------- connect

    /// <summary>
    /// The connect rule (contract section 5): with a non-empty active set a missing id is 409 <c>mods_required</c> and another id is 409
    /// <c>mods_changed</c>; with the empty set a missing or the empty id is admitted. Called under the admission gate, so it reads only the snapshot.
    /// </summary>
    public ServerModsException? AdmissionRefusal(string? modSetId)
    {
        var set = active;
        if (set.Packages.Count == 0) return modSetId is null || modSetId == ServerModSet.EmptySetId ? null : Changed();
        if (modSetId is null)
            return new(409, "mods_required", "This server needs mods; update the launcher.", "Этому серверу нужны моды; обновите лаунчер");
        return modSetId == set.GameplaySetId ? null : Changed();
        static ServerModsException Changed() => new(409, "mods_changed", "The server's mods have changed; press Play again.", "Моды сервера изменились; нажмите «Играть» ещё раз");
    }

    // ---------------------------------------------------------------- player download

    /// <summary><c>/game/mods/session</c> after the sign-in: a read-only token bound to the account and the active manifest, and that manifest's text.</summary>
    public JsonObject OpenSession(string account)
    {
        var set = active;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        OfflineDiagnostics.Current?.RegisterSecret(token);
        var now = clock.GetUtcNow();
        lock (sessions)
        {
            foreach (var expired in sessions.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) sessions.Remove(expired);
            if (sessions.Count >= MaxSessions) sessions.Remove(sessions.MinBy(pair => pair.Value.Expires).Key);
            sessions[token] = new(account, set.ManifestSha256, now + TokenLifetime);
        }
        Log("session", "opened", set.Revision, account);
        return new JsonObject
        {
            ["token"] = token, ["expiresIn"] = (int)TokenLifetime.TotalSeconds, ["manifest"] = Encoding.UTF8.GetString(set.Manifest), ["manifestSha256"] = set.ManifestSha256
        };
    }

    /// <summary><c>/game/mods/chunk</c>: up to 1 MiB of a package of the token's manifest, while that manifest is still the active one.</summary>
    public async Task<JsonObject> ReadChunkAsync(string? token, string? sha256, long offset)
    {
        Session? session;
        lock (sessions) session = token is not null && sessions.TryGetValue(token, out var found) && found.Expires > clock.GetUtcNow() ? found : null;
        if (session is null) throw new ServerModsException(401, "unauthorized", "The mods session is unknown or has expired.", "Сессия модов неизвестна или истекла.");
        var set = active;
        if (session.ManifestSha256 != set.ManifestSha256)
            throw new ServerModsException(409, "stale_manifest", "The server's mod set changed during the download; start again.", "Набор модов сервера изменился во время загрузки; начните заново.");
        if (sha256 is null || !set.Packages.TryGetValue(sha256, out var total))
            throw new ServerModsException(404, "not_found", "The package is not part of the server's mod set.", "Пакета нет в наборе модов сервера.");
        if (offset < 0 || offset >= total) throw new ServerModsException(400, "invalid_request", "The offset is outside the package.", "Смещение за пределами пакета.");
        var buffer = new byte[(int)Math.Min(DownloadChunk, total - offset)];
        await using (var stream = new FileStream(PackagePath(sha256), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(buffer).ConfigureAwait(false);
        }
        return new JsonObject { ["data"] = Convert.ToBase64String(buffer), ["offset"] = offset, ["total"] = total };
    }

    // ---------------------------------------------------------------- admin: read and upload

    public async Task<JsonObject> ReadAsync(string? language = null) => await Locked(language, () => Task.FromResult(View())).ConfigureAwait(false);

    /// <summary><c>mods.upload.begin</c>: <c>{present:true}</c> for content already held, else a token for <see cref="UploadChunkAsync"/>.</summary>
    public async Task<JsonObject> BeginUploadAsync(string actor, string? kind, string? sha256, long bytes, string? language = null) => await Locked(language, () =>
    {
        if (kind is not ("package" or "draft")) throw new ServerModsException(400, "invalid_request", "kind must be package or draft.", "kind должен быть package или draft.");
        if (!ModPackageFormat.IsSha256(sha256)) throw new ServerModsException(400, "invalid_request", "sha256 must be 64 lower-case hex digits.", "sha256: 64 шестнадцатеричные цифры в нижнем регистре.");
        var limit = kind == "package" ? ModPackageFormat.MaxPackage : ServerModSet.MaxDraftBytes;
        if (bytes < 1 || bytes > limit)
            throw new ServerModsException(400, "too_large", $"The {kind} must be 1 to {limit} bytes.", $"Размер ({kind}) должен быть от 1 до {limit} байт.");
        if (kind == "package" ? store.ContainsKey(sha256!) : File.Exists(DraftPath(sha256!))) return Task.FromResult(new JsonObject { ["present"] = true });
        var now = clock.GetUtcNow();
        foreach (var expired in uploads.Where(pair => pair.Value.Expires <= now).ToArray()) Drop(expired.Key);
        // One upload per account and content: a launcher that starts again replaces its own unfinished upload.
        foreach (var same in uploads.Where(pair => pair.Value.Account == actor && pair.Value.Sha256 == sha256 && pair.Value.Kind == kind).ToArray()) Drop(same.Key);
        int open;
        lock (uploads) open = uploads.Count;
        if (open >= MaxUploads) throw new ServerModsException(429, "busy", "Too many uploads at once; try again later.", "Слишком много загрузок одновременно; попробуйте позже.");
        var reserved = uploads.Values.Sum(upload => upload.Bytes - upload.Received);
        if (FolderBytes() + reserved + bytes > quota)
            throw new ServerModsException(507, "quota", "The server's mod storage is full.", "Хранилище модов на сервере заполнено.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        OfflineDiagnostics.Current?.RegisterSecret(token);
        var part = Path.Combine(uploadDirectory, Guid.NewGuid().ToString("N") + ".part");   // never named by the token: file names are not secret
        File.WriteAllBytes(part, []);
        lock (uploads) uploads[token] = new(actor, kind, sha256!, bytes, part, now + TokenLifetime);
        return Task.FromResult(new JsonObject { ["token"] = token, ["chunk"] = UploadChunk, ["expiresIn"] = (int)TokenLifetime.TotalSeconds });
    }).ConfigureAwait(false);

    /// <summary>
    /// <c>/game/mods/upload</c>: the next chunk of an upload, strictly in order (another offset is 409 <c>offset</c> with <c>received</c>). Every accepted
    /// chunk renews the token's ten minutes. The last chunk checks the SHA-256 and parses the content (a package must be visual-only; a draft must pass
    /// its own rules) and stores it; any failure deletes the upload and its token.
    /// </summary>
    public async Task<JsonObject> UploadChunkAsync(string? token, long offset, string? data, string? language = null)
    {
        // An unknown token is refused before the gate: anyone can call this route, and a flood must not queue behind a commit or an apply.
        bool known;
        lock (uploads) known = token is not null && uploads.ContainsKey(token);
        if (!known) throw new ServerModsException(401, "unauthorized", "The upload is unknown or has expired; start it again.", "Загрузка неизвестна или истекла; начните её заново.").In(language);
        return await UploadChunkLockedAsync(token!, offset, data, language).ConfigureAwait(false);
    }

    private async Task<JsonObject> UploadChunkLockedAsync(string token, long offset, string? data, string? language) => await Locked(language, async () =>
    {
        var now = clock.GetUtcNow();
        Upload? upload;
        lock (uploads) upload = uploads.GetValueOrDefault(token);
        if (upload is null || upload.Expires <= now)
        {
            if (upload is not null) Drop(token);
            throw new ServerModsException(401, "unauthorized", "The upload is unknown or has expired; start it again.", "Загрузка неизвестна или истекла; начните её заново.");
        }
        if (offset != upload.Received)
            throw new ServerModsException(409, "offset", $"The server holds {upload.Received} bytes of this upload; continue from there.",
                $"На сервере {upload.Received} байт этой загрузки; продолжайте с этого места.") { Received = upload.Received };
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data ?? ""); }
        catch (FormatException) { throw new ServerModsException(400, "invalid_request", "data must be base64.", "data должен быть в base64."); }
        if (bytes.Length is 0 or > UploadChunk || upload.Received + bytes.Length > upload.Bytes)
            throw new ServerModsException(400, "invalid_request", $"A chunk holds 1 to {UploadChunk} bytes and never more than the upload declared.",
                $"Кусок содержит от 1 до {UploadChunk} байт и не больше заявленного размера.");
        var complete = upload.Received + bytes.Length == upload.Bytes;
        await using (var stream = new FileStream(upload.Part, FileMode.Append, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
        {
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            if (complete) stream.Flush(true);
        }
        upload.Received += bytes.Length;
        upload.Expires = now + TokenLifetime;
        if (complete)
        {
            try { Commit(upload); }
            finally { Drop(token); }
        }
        return new JsonObject { ["received"] = upload.Received, ["complete"] = complete };
    }).ConfigureAwait(false);

    private void Commit(Upload upload)
    {
        var bytes = File.ReadAllBytes(upload.Part);
        if (bytes.LongLength != upload.Bytes || ModPackageFormat.Sha256Of(bytes) != upload.Sha256)
            throw new ServerModsException(400, "hash_mismatch", "The uploaded bytes do not have the announced SHA-256; the upload was deleted.",
                "Загруженные байты не совпадают с заявленным SHA-256; загрузка удалена.");
        if (upload.Kind == "package")
        {
            ModPackage package;
            try { package = ModPackageFormat.RequireVisualOnly(ModPackageFormat.Parse(bytes)); }
            catch (InvalidDataException error) { throw new ServerModsException(400, "invalid_package", "The package was refused: " + error.Message, "Пакет отклонён: " + error.Message); }
            // A file under this name that the store does not hold was skipped as damaged at start: the verified upload replaces it.
            Publish(upload.Part, PackagePath(upload.Sha256), overwrite: !store.ContainsKey(upload.Sha256));
            store[upload.Sha256] = Row(package);
            Log("upload", "stored", null, upload.Account, new() { ["kind"] = "package", ["sha256"] = upload.Sha256, ["id"] = package.Id, ["version"] = package.Version });
        }
        else
        {
            ServerModSet.ParseDraft(bytes);
            Publish(upload.Part, DraftPath(upload.Sha256), overwrite: true);   // a draft name is checked only when staged; the verified bytes win
            Log("upload", "stored", null, upload.Account, new() { ["kind"] = "draft", ["sha256"] = upload.Sha256 });
        }
    }

    // ---------------------------------------------------------------- admin: stage, discard, apply

    /// <summary><c>mods.stage</c>: builds the set manifest of an uploaded draft against the store and makes it the pending set (a new revision).</summary>
    public async Task<JsonObject> StageAsync(string actor, string? draftSha256, int baseRevision, string? language = null) => await Locked(language, () =>
    {
        var set = active;
        if (baseRevision != set.Revision)
            throw new ServerModsException(409, "stale_pending", "The active mod set changed meanwhile; refresh and save again.", "Активный набор модов тем временем изменился; обновите и сохраните заново.");
        if (!ModPackageFormat.IsSha256(draftSha256) || !File.Exists(DraftPath(draftSha256!)))
            throw new ServerModsException(400, "unknown_draft", "The draft was not uploaded.", "Черновик не загружен.");
        var draftBytes = File.ReadAllBytes(DraftPath(draftSha256!));
        if (ModPackageFormat.Sha256Of(draftBytes) != draftSha256)
            throw new ServerModsException(503, "bad_file", "A stored draft is damaged; upload it again.", "Сохранённый черновик повреждён; загрузите его заново.");
        var draft = ServerModSet.ParseDraft(draftBytes);
        var rows = new List<ServerModSetPackage>();
        foreach (var sha in draft.Packages)
        {
            if (!store.ContainsKey(sha))
                throw new ServerModsException(400, "missing_package", $"Package {sha} is not on the server; upload it first.", $"Пакета {sha} нет на сервере; сначала загрузите его.");
            var bytes = File.ReadAllBytes(PackagePath(sha));
            ModPackage package;
            try
            {
                package = ModPackageFormat.RequireVisualOnly(ModPackageFormat.Parse(bytes));
                if (package.Sha256 != sha) throw new InvalidDataException("The stored package does not have its name's SHA-256.");
            }
            catch (InvalidDataException error) { throw new ServerModsException(400, "invalid_package", "A stored package was refused: " + error.Message, "Сохранённый пакет отклонён: " + error.Message); }
            rows.Add(Row(package));
        }
        if (rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            throw new ServerModsException(400, "duplicate_id", "Two packages of the set have the same id.", "У двух пакетов набора одинаковый id.");
        if (rows.Sum(row => row.Bytes) > ServerModSet.MaxSetBytes)
            throw new ServerModsException(400, "too_large", "The packages of a set may hold at most 256 MiB.", "Пакеты набора могут занимать не больше 256 МиБ.");
        var revision = NextRevision();
        var now = clock.GetUtcNow();
        var manifest = ServerModSet.Manifest(revision, now, draft.ManagerContract, draft.BuilderVersion, draft.Lab, draft.BuildEnvironment,
            rows.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(), draft.ClientOutputs);
        var folder = Path.Combine(setDirectory, revision.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        WriteAtomic(Path.Combine(folder, "manifest.json"), manifest);
        var staged = new PendingSet(revision, manifest, ModPackageFormat.Sha256Of(manifest), ServerModSet.Utc(now), set.Revision);
        WriteAtomic(pendingFile, Encoding.UTF8.GetBytes(new JsonObject
        {
            ["format"] = PendingFormat, ["revision"] = revision, ["manifestSha256"] = staged.ManifestSha256, ["stagedBy"] = actor, ["stagedUtc"] = staged.StagedUtc,
            ["baseRevision"] = staged.BaseRevision
        }.ToJsonString()));
        pending = staged;
        Result("stage", "staged", revision, actor, new() { ["packages"] = rows.Count.ToString(CultureInfo.InvariantCulture), ["manifestSha256"] = staged.ManifestSha256 });
        return Task.FromResult(View());
    }).ConfigureAwait(false);

    public async Task<JsonObject> DiscardAsync(string actor, int? revision, string? language = null) => await Locked(language, () =>
    {
        var staged = RequirePending(revision);
        TryDelete(pendingFile);
        pending = null;
        Result("discard", "discarded", staged.Revision, actor);
        return Task.FromResult(View());
    }).ConfigureAwait(false);

    /// <summary>
    /// <c>mods.apply</c>: the pending set becomes the active one, only with nobody on the server (409 <c>players_online</c> with the count otherwise;
    /// nothing changes). The switch runs inside the host's idle gate, so no connect can be admitted between the check and the switch.
    /// </summary>
    public async Task<JsonObject> ApplyAsync(string actor, int? revision, string? language = null) => await Locked(language, async () =>
    {
        var staged = RequirePending(revision);
        if (staged.BaseRevision != active.Revision)
            throw new ServerModsException(409, "stale_pending", "The pending set was staged over another active set; save it again.", "Ожидающий набор сохранён поверх другого активного набора; сохраните его заново.");
        var players = onlinePlayers();
        if (players > 0) throw PlayersOnline(players, actor, staged.Revision);
        var activated = ServerModSet.Utc(clock.GetUtcNow());
        var switched = await whenIdle(() =>
        {
            WriteAtomic(activeFile, Encoding.UTF8.GetBytes(new JsonObject
            {
                ["format"] = ActiveFormat, ["revision"] = staged.Revision, ["manifestSha256"] = staged.ManifestSha256, ["activatedUtc"] = activated, ["activatedBy"] = actor
            }.ToJsonString()));
            TryDelete(pendingFile);
            active = Snapshot(staged.Revision, staged.Manifest, activated);
            pending = null;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (!switched) throw PlayersOnline(Math.Max(onlinePlayers(), 1), actor, staged.Revision);
        Result("apply", "applied", staged.Revision, actor, new() { ["manifestSha256"] = staged.ManifestSha256 });
        return View();
    }).ConfigureAwait(false);

    private ServerModsException PlayersOnline(int players, string actor, int revision)
    {
        Result("apply", "players_online", revision, actor);
        return new(409, "players_online", $"Players on the server: {players}. Apply again when everyone has left; nothing was changed.",
            $"Игроков на сервере: {players}. Примените снова, когда все выйдут; ничего не изменено.");
    }

    private PendingSet RequirePending(int? revision)
    {
        if (pending is not { } staged) throw new ServerModsException(400, "nothing_pending", "No mod set is pending.", "Нет ожидающего набора модов.");
        if (revision != staged.Revision)
            throw new ServerModsException(409, "stale_pending", "The pending set has changed; refresh and try again.", "Ожидающий набор изменился; обновите и повторите.");
        return staged;
    }

    // ---------------------------------------------------------------- view

    private JsonObject View()
    {
        var set = active;
        return new JsonObject
        {
            ["format"] = ViewFormat, ["onlinePlayers"] = onlinePlayers(),
            ["active"] = new JsonObject { ["revision"] = set.Revision, ["manifestSha256"] = set.ManifestSha256, ["activatedUtc"] = set.ActivatedUtc, ["manifest"] = JsonNode.Parse(set.Manifest) },
            ["pending"] = pending is { } staged ? new JsonObject
            {
                ["revision"] = staged.Revision, ["manifestSha256"] = staged.ManifestSha256, ["stagedUtc"] = staged.StagedUtc, ["baseRevision"] = staged.BaseRevision,
                ["manifest"] = JsonNode.Parse(staged.Manifest)
            } : null,
            ["store"] = new JsonObject
            {
                ["packages"] = new JsonArray(store.Values.OrderBy(row => row.Id, StringComparer.Ordinal).ThenBy(row => row.Version, StringComparer.Ordinal)
                    .Select(row => (JsonNode?)new JsonObject { ["sha256"] = row.Sha256, ["id"] = row.Id, ["version"] = row.Version, ["title"] = row.Title, ["bytes"] = row.Bytes }).ToArray()),
                ["bytes"] = store.Values.Sum(row => row.Bytes)
            },
            ["limits"] = new JsonObject { ["setBytes"] = ServerModSet.MaxSetBytes, ["packages"] = ServerModSet.MaxPackages, ["uploadChunk"] = UploadChunk, ["downloadChunk"] = DownloadChunk },
            ["lastResult"] = lastResult?.DeepClone()
        };
    }

    // ---------------------------------------------------------------- start-up state

    private void LoadStore()
    {
        foreach (var file in Directory.EnumerateFiles(storeDirectory, "*.edomod"))
        {
            var sha = Path.GetFileNameWithoutExtension(file);
            try
            {
                if (!ModPackageFormat.IsSha256(sha)) throw new InvalidDataException("The file name is not a SHA-256.");
                var package = ModPackageFormat.RequireVisualOnly(ModPackageFormat.Parse(File.ReadAllBytes(file)));
                if (package.Sha256 != sha) throw new InvalidDataException("The package does not have its name's SHA-256.");
                store[sha] = Row(package);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Warn("mods.store-skipped", "A stored mod package is damaged and was skipped; it is not served.", error);
            }
        }
    }

    /// <summary>active.json and its manifest. Anything wrong (unreadable, another hash, a package missing from the store) is a warning and the stock set.</summary>
    private ActiveSet LoadActive()
    {
        var stock = Snapshot(0, ServerModSet.Stock, null);
        if (!File.Exists(activeFile)) return stock;
        try
        {
            var record = ModPackageFormat.StrictJson(File.ReadAllBytes(activeFile)) as JsonObject ?? throw new InvalidDataException("active.json is not an object.");
            if (Text(record["format"]) != ActiveFormat || record["revision"] is not JsonValue number || !number.TryGetValue<int>(out var revision) || revision < 1)
                throw new InvalidDataException("active.json has no revision.");
            var manifest = File.ReadAllBytes(Path.Combine(setDirectory, revision.ToString(CultureInfo.InvariantCulture), "manifest.json"));
            if (ModPackageFormat.Sha256Of(manifest) != Text(record["manifestSha256"])) throw new InvalidDataException("The active manifest's SHA-256 differs from active.json.");
            var set = Snapshot(revision, manifest, Text(record["activatedUtc"]));
            foreach (var sha in set.Packages.Keys)
                if (!store.ContainsKey(sha)) throw new InvalidDataException("A package of the active set is missing from the store.");
            return set;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            Warn("mods.active-invalid", "The active mod set could not be loaded; the server runs stock (revision 0) until a set is applied.", error);
            return stock;
        }
    }

    private PendingSet? LoadPending()
    {
        if (!File.Exists(pendingFile)) return null;
        try
        {
            var record = ModPackageFormat.StrictJson(File.ReadAllBytes(pendingFile)) as JsonObject ?? throw new InvalidDataException("pending.json is not an object.");
            if (Text(record["format"]) != PendingFormat || record["revision"] is not JsonValue number || !number.TryGetValue<int>(out var revision) || revision < 1
                || record["baseRevision"] is not JsonValue basis || !basis.TryGetValue<int>(out var baseRevision))
                throw new InvalidDataException("pending.json has no revision.");
            var manifest = File.ReadAllBytes(Path.Combine(setDirectory, revision.ToString(CultureInfo.InvariantCulture), "manifest.json"));
            var sha = ModPackageFormat.Sha256Of(manifest);
            if (sha != Text(record["manifestSha256"])) throw new InvalidDataException("The pending manifest's SHA-256 differs from pending.json.");
            Snapshot(revision, manifest, null);   // the same shape checks as an active set
            if (revision <= active.Revision)
            {
                // Applied already: the apply could not delete the file (it ignores a failed delete). Nothing is pending.
                TryDelete(pendingFile);
                return null;
            }
            return new(revision, manifest, sha, Text(record["stagedUtc"]) ?? "", baseRevision);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            Warn("mods.pending-invalid", "The pending mod set could not be loaded and is ignored.", error);
            return null;
        }
    }

    /// <summary>The last stage, discard or apply in log.jsonl (its last 64 KiB), for the view's lastResult after a restart.</summary>
    private JsonObject? LoadLastResult()
    {
        try
        {
            if (!File.Exists(logFile)) return null;
            using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var start = Math.Max(0, stream.Length - 65536);
            stream.Position = start;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n');
            foreach (var line in lines.Skip(start > 0 ? 1 : 0).Reverse())
            {
                if (line.Length == 0) continue;
                if (JsonNode.Parse(line) is JsonObject record && Text(record["action"]) is "stage" or "discard" or "apply")
                    return Summary(record);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Warn("mods.log-unreadable", "The mods log could not be read; the view shows no last result.", error);
            return null;
        }
    }

    /// <summary>The active-set value of a manifest: its package hashes and sizes, gameplay id and lab flag, checked against the revision it claims.</summary>
    private static ActiveSet Snapshot(int revision, byte[] manifest, string? activatedUtc)
    {
        var node = ModPackageFormat.StrictJson(manifest) as JsonObject ?? throw new InvalidDataException("The manifest is not an object.");
        if (Text(node["format"]) != ServerModSet.ManifestFormat || node["revision"]?.GetValue<int>() != revision)
            throw new InvalidDataException("The manifest's format or revision differs.");
        var packages = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in node["packages"]?.AsArray() ?? throw new InvalidDataException("The manifest has no packages."))
        {
            var sha = Text(row?["sha256"]);
            var bytes = row?["bytes"] is JsonValue size && size.TryGetValue<long>(out var length) ? length : 0;
            if (!ModPackageFormat.IsSha256(sha) || bytes <= 0 || !packages.TryAdd(sha!, bytes)) throw new InvalidDataException("A manifest package row is malformed.");
        }
        var gameplay = Text(node["gameplaySetId"]);
        if (!ModPackageFormat.IsSha256(gameplay)) throw new InvalidDataException("The manifest has no gameplaySetId.");
        return new(revision, manifest, ModPackageFormat.Sha256Of(manifest), activatedUtc, gameplay!, node["lab"]?.GetValue<bool>() ?? false, packages);
    }

    // ---------------------------------------------------------------- files, log and helpers

    private async Task<JsonObject> Locked(string? language, Func<Task<JsonObject>> action)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        catch (ServerModsException refused) { throw refused.In(language); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("error", "management", "mods.file-fault", "A mods file could not be read or written.", exception: error);
            var full = error is IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) or 28 };
            throw new ServerModsException(full ? 507 : 503, full ? "disk_full" : "file_fault", full ? "The server's disk is full." : "A mods file on the server could not be read or written.",
                full ? "Диск сервера заполнен." : "Файл модов на сервере не удалось прочитать или записать.").In(language);
        }
        finally { gate.Release(); }
    }

    private int NextRevision()
    {
        var highest = Math.Max(active.Revision, pending?.Revision ?? 0);
        foreach (var folder in Directory.EnumerateDirectories(setDirectory))
            if (int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var used)) highest = Math.Max(highest, used);
        return highest + 1;
    }

    private long FolderBytes() => new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    /// <summary>Ends an upload and deletes its part. The table is changed only under the store gate and read without it under its own lock.</summary>
    private void Drop(string token)
    {
        Upload? upload;
        lock (uploads) uploads.Remove(token, out upload);
        if (upload is not null) TryDelete(upload.Part);
    }

    private static ServerModSetPackage Row(ModPackage package) =>
        new(package.Id, package.Version, package.Sha256, package.Bytes, package.Title, package.Author, package.Effect, package.Parts);

    private string PackagePath(string sha) => Path.Combine(storeDirectory, sha + ".edomod");
    private string DraftPath(string sha) => Path.Combine(draftDirectory, sha + ".json");

    /// <summary>Content-addressed and immutable: a file already there has the same bytes, so the part is simply dropped, unless the caller knows
    /// the file there is not a verified copy (<paramref name="overwrite"/>).</summary>
    private static void Publish(string part, string target, bool overwrite)
    {
        if (!overwrite && File.Exists(target)) { TryDelete(part); return; }
        File.Move(part, target, true);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        catch { TryDelete(temporary); throw; }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (Exception error) when (error is UnauthorizedAccessException or IOException) { } }

    private void Result(string action, string status, int revision, string actor, Dictionary<string, string?>? fields = null)
    {
        lastResult = new JsonObject { ["action"] = action, ["status"] = status, ["revision"] = revision, ["at"] = ServerModSet.Utc(clock.GetUtcNow()) };
        Log(action, status, revision, actor, fields);
    }

    private static JsonObject Summary(JsonObject record) => new()
    {
        ["action"] = Text(record["action"]), ["status"] = Text(record["status"]), ["revision"] = record["revision"]?.DeepClone(), ["at"] = Text(record["at"])
    };

    /// <summary>One line of log.jsonl and the same record in the diagnostic log. Account ids only: no names, emails, passwords or tokens.</summary>
    private void Log(string action, string status, int? revision, string account, Dictionary<string, string?>? fields = null)
    {
        var record = new JsonObject { ["at"] = ServerModSet.Utc(clock.GetUtcNow()), ["action"] = action, ["status"] = status, ["revision"] = revision, ["account"] = account };
        foreach (var (name, value) in fields ?? []) record[name] = value;
        try
        {
            lock (logFile) File.AppendAllText(logFile, record.ToJsonString() + "\n", new UTF8Encoding(false));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            Warn("mods.log-failed", "A line of the mods log could not be written.", error);
        }
        var diagnostic = new Dictionary<string, string?>(fields ?? []) { ["account"] = account, ["status"] = status, ["revision"] = revision?.ToString(CultureInfo.InvariantCulture) };
        OfflineDiagnostics.Current?.Write("info", "management", "mods." + action, "Server mods: " + action + " " + status + ".", diagnostic);
    }

    private static void Warn(string name, string message, Exception error) => OfflineDiagnostics.Current?.Write("warning", "management", name, message, exception: error);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
