using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Settings;

/// <summary>
/// The language of the admin tab's texts (docs/SERVER-ADMIN-TAB.md "Language"). English is the default; Russian only for "ru" or a regional "ru-*", which the
/// launcher sends only when its user explicitly chose Russian. Anything else (absent, "en", "lt", "et", "auto", ...) is English. Never a protocol value.
/// </summary>
public static class AdminLanguage
{
    public static bool IsRussian(string? language) =>
        language is not null && (language.Equals("ru", StringComparison.OrdinalIgnoreCase) || language.StartsWith("ru-", StringComparison.OrdinalIgnoreCase));

    public static string Pick(string? language, string english, string russian) => IsRussian(language) ? russian : english;
}

/// <summary>Credentials were correct, the account is not an Administrator. Not a failed password guess. English unless a Russian language is given.</summary>
public sealed class AdminDeniedException(string? language = null)
    : UnauthorizedAccessException(AdminLanguage.Pick(language, "Only a server administrator can change the settings.", "Только администратор сервера может менять настройки."));

/// <summary>A refused admin operation: the HTTP status, a machine code and an English sentence for the launcher, with its Russian version for a Russian launcher.</summary>
public sealed class ServerAdminException(int status, string code, string message, string? russian = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    /// <summary>The Russian sentence; null when the refusal has no Russian text.</summary>
    public string? Russian { get; } = russian;

    /// <summary>This refusal in the requested language: the same status and code, the Russian sentence only for a Russian language.</summary>
    public ServerAdminException In(string? language) => AdminLanguage.IsRussian(language) && Russian is { } text && text != Message ? new(Status, Code, text, text) : this;
}

/// <param name="Value">null = remove the setting (the default is in force).</param>
public sealed record AdminSettingChange(string Name, string? Value);

/// <summary>
/// The server side of the launcher's server admin tab (docs/SERVER-ADMIN-TAB.md): reads the registry settings from the live files, validates and stages changes, and asks the
/// helper to apply them when nobody plays. It never writes server.json, settings.json, server.env or the staged manifest: everything it writes is under <c>admin/</c>.
/// </summary>
public sealed partial class ServerSettingsAdmin
{
    public const string Format = "edo-admin-settings/1", PendingFormat = "edo-admin-pending/1", RequestFormat = "edo-admin-apply/1", RestartFormat = "edo-admin-restart/1", ResultFormat = "edo-admin-result/1", HelperFormat = "edo-admin-helper/1";
    public const int HelperVersion = 1;
    public const string AdminDirectoryName = "admin", PendingFileName = "pending.json", RequestFileName = "apply-request.json", ClaimedFileName = "apply-claimed.json",
        ResultFileName = "apply-result.json", LastResultFileName = "last-result.json", HelperFileName = "helper.json";
    /// <summary>A request nobody claimed stops blocking connects after this, so a missing helper cannot lock players out.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60), ClaimTimeout = TimeSpan.FromMinutes(15), HungWorker = TimeSpan.FromHours(1);
    /// <summary>The refusal of a server without the tab; the route also raises it before the request is read.</summary>
    public const string Unavailable = "Server settings are not available on this server.", UnavailableRu = "Настройки сервера недоступны на этом сервере.";
    private const int MaximumChanges = 64, MaximumValueLength = 4096, MaximumResultBytes = 256 * 1024;

    /// <summary>The verifier's REQUIRED list (scripts/server/verify_staged_server.py).</summary>
    public static IReadOnlySet<string> RequiredSettings { get; } = new HashSet<string>(StringComparer.Ordinal) { "EDO_ECONOMY_PACK", "EDO_REFERENCE_PRICES", "EDO_ENGINEERING_RECIPES", "EDO_PINNED_STARSYSTEMS" };

    private readonly string serverFile, settingsFile, contractFile, adminDirectory, pendingFile, requestFile, claimedFile, resultFile, lastResultFile, helperFile;
    private readonly Func<int> onlinePlayers;
    private readonly Func<Func<Task>, Task<bool>> whenIdle;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <param name="configFile">The server's --config file; the settings, environment and manifest are its neighbours.</param>
    /// <param name="onlinePlayers">Sessions now (the same number as /game/health).</param>
    /// <param name="whenIdle">Runs the action only with zero sessions, under the gate new sessions open through; false = sessions exist and nothing ran.</param>
    public ServerSettingsAdmin(string configFile, Func<int> onlinePlayers, Func<Func<Task>, Task<bool>> whenIdle, TimeProvider? clock = null)
    {
        serverFile = Path.GetFullPath(configFile);
        var root = Path.GetDirectoryName(serverFile) ?? throw new InvalidDataException("No directory for the server configuration.");
        settingsFile = Path.Combine(root, "settings.json");
        contractFile = Path.Combine(root, "server-settings-contract.json");
        adminDirectory = Path.Combine(root, AdminDirectoryName);
        pendingFile = Path.Combine(adminDirectory, PendingFileName);
        requestFile = Path.Combine(adminDirectory, RequestFileName);
        claimedFile = Path.Combine(adminDirectory, ClaimedFileName);
        resultFile = Path.Combine(adminDirectory, ResultFileName);
        lastResultFile = Path.Combine(adminDirectory, LastResultFileName);
        helperFile = Path.Combine(adminDirectory, HelperFileName);
        this.onlinePlayers = onlinePlayers;
        this.whenIdle = whenIdle;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>The tab exists only where the staged configuration exists: a remote-solo install with settings.json beside server.json.</summary>
    public bool Available => File.Exists(serverFile) && File.Exists(settingsFile);

    // ---------------------------------------------------------------- operations
    // language: the admin tab's language (AdminLanguage); it picks the titles, descriptions and refusal sentences of the reply and never changes what is stored.

    public async Task<JsonObject> ReadAsync(string? language = null)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { RequireAvailable(); return View(Live(), language); }
        catch (ServerAdminException refused) when (AdminLanguage.IsRussian(language)) { throw refused.In(language); }
        catch (Exception error) when (IsFileFault(error)) { throw FileFault(error).In(language); }
        finally { gate.Release(); }
    }

    public async Task<JsonObject> StageAsync(string actor, IReadOnlyList<AdminSettingChange> changes, string? revision, string? language = null)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RequireAvailable();
            var live = Live();
            RequireRevision(live, revision);
            RefuseWhileApplying();
            if (changes.Count == 0) throw new ServerAdminException(400, "invalid_request", "No changes.", "Нет изменений.");
            if (changes.Count > MaximumChanges) throw new ServerAdminException(400, "invalid_request", "Too many changes at once.", "Слишком много изменений за один раз.");
            if (changes.Select(change => change.Name).Distinct(StringComparer.Ordinal).Count() != changes.Count)
                throw new ServerAdminException(400, "invalid_request", "The same setting is listed twice.", "Одна настройка указана дважды.");

            var staged = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (live.Pending is { Stale: false } current) foreach (var (name, value) in current.Changes) staged[name] = value;   // a stale diff is dropped by a new save
            var normalized = new List<AdminSettingChange>();
            foreach (var change in changes)
            {
                var setting = Find(change.Name);
                if (!Editable(setting) && setting.Kind == GameSettingKind.Path) throw Refuse(setting, PathOnServer);
                var value = Canonical(setting, change.Value, out Refusal? refusal);
                if (refusal is { } reason) throw Refuse(setting, reason);
                normalized.Add(new(setting.Name, value));
            }
            foreach (var change in normalized)
            {
                if (change.Value == live.Values.GetValueOrDefault(change.Name)) staged.Remove(change.Name);
                else staged[change.Name] = change.Value;
            }
            RequireConsistent(Merged(live.Values, staged));

            if (staged.Count == 0) TryDelete(pendingFile);
            else WritePending(live, staged, actor);
            OfflineDiagnostics.Current?.Write("info", "management", "admin.settings.staged", "Settings changes staged by the administrator.",
                new Dictionary<string, string?> { ["account"] = actor, ["names"] = string.Join(',', normalized.Select(change => change.Name)) });
            return View(Live(), language);
        }
        catch (ServerAdminException refused) when (AdminLanguage.IsRussian(language)) { throw refused.In(language); }
        catch (Exception error) when (IsFileFault(error)) { throw FileFault(error).In(language); }
        finally { gate.Release(); }
    }

    public async Task<JsonObject> DiscardAsync(string actor, string? revision, string? language = null)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RequireAvailable();
            RequireRevision(Live(), revision);
            RefuseWhileApplying();
            TryDelete(pendingFile);
            OfflineDiagnostics.Current?.Write("info", "management", "admin.settings.discarded", "Staged settings discarded.", new Dictionary<string, string?> { ["account"] = actor });
            return View(Live(), language);
        }
        catch (ServerAdminException refused) when (AdminLanguage.IsRussian(language)) { throw refused.In(language); }
        catch (Exception error) when (IsFileFault(error)) { throw FileFault(error).In(language); }
        finally { gate.Release(); }
    }

    /// <summary>Writes the apply request, only with zero sessions. Reply: the view plus <c>result</c> ("requested" or "waiting_players").</summary>
    public async Task<JsonObject> ApplyAsync(string actor, string? revision, string? language = null)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RequireAvailable();
            var live = Live();
            RequireRevision(live, revision);
            RefuseWhileApplying();
            if (live.Pending is null || live.Pending.Changes.Count == 0) throw new ServerAdminException(400, "nothing_pending", "There are no changes to apply.", "Нет изменений для применения.");
            if (live.Pending.Stale)
                throw new ServerAdminException(409, "stale", "The settings files changed after the changes were saved. Save the changes again.", "Файлы настроек изменились после сохранения. Сохраните изменения заново.");
            if (!HelperInstalled())
                throw new ServerAdminException(409, "helper_unavailable", "Apply is unavailable: the helper is not installed on the server.", "Применение недоступно: на сервере не установлен помощник.");
            if (!ContractMatches())
                throw new ServerAdminException(409, "contract_mismatch", "The settings contract on the server does not match this build. Apply is unavailable until the server is updated.",
                    "Контракт настроек на сервере не совпадает с этой сборкой. Применение недоступно до обновления.");
            RequireConsistent(Merged(live.Values, live.Pending.Changes));

            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var request = new JsonObject
            {
                ["format"] = RequestFormat, ["id"] = id, ["requestedAt"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), ["actor"] = actor,
                ["base"] = new JsonObject { ["serverJsonSha256"] = live.ServerHash, ["settingsJsonSha256"] = live.SettingsHash },
                ["changes"] = new JsonArray(live.Pending.Changes.Select(pair => (JsonNode?)new JsonObject
                {
                    ["name"] = pair.Key, ["location"] = Find(pair.Key).Location == GameSettingLocation.ServerJson ? "server" : "settings",
                    ["value"] = pair.Value, ["old"] = live.Values.GetValueOrDefault(pair.Key)
                }).ToArray())
            };
            var written = await whenIdle(() => QueueRequest(request)).ConfigureAwait(false);
            var view = View(Live(), language);
            view["result"] = written ? "requested" : "waiting_players";
            if (written) OfflineDiagnostics.Current?.Write("info", "management", "admin.settings.apply-requested", "Settings apply requested; the helper restarts the server.",
                new Dictionary<string, string?> { ["account"] = actor, ["id"] = id, ["names"] = string.Join(',', live.Pending.Changes.Keys) });
            return view;
        }
        catch (ServerAdminException refused) when (AdminLanguage.IsRussian(language)) { throw refused.In(language); }
        catch (Exception error) when (IsFileFault(error)) { throw FileFault(error).In(language); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Asks the helper to restart the server with nothing changed: the same request file, path unit, claim and result as an apply, so the service still never restarts itself.
    /// Staged changes are not touched and do not block it; only a written or claimed request does. Reply: the view plus <c>result</c> = "requested".
    /// </summary>
    public async Task<JsonObject> RestartAsync(string actor, string? language = null)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RequireAvailable();
            _ = Live();   // a broken settings file fails here, before a request exists, and not in the reply after it
            RefuseWhileApplying();
            if (!HelperInstalled())
                throw new ServerAdminException(409, "helper_unavailable", "Restart is unavailable: the helper is not installed on the server.", "Перезапуск недоступен: на сервере не установлен помощник.");
            if (onlinePlayers() > 0) throw PlayersOnline();
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var requestedAt = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            var request = new JsonObject { ["format"] = RestartFormat, ["id"] = id, ["requestedAt"] = requestedAt, ["actor"] = actor };
            if (!await whenIdle(() => QueueRequest(request)).ConfigureAwait(false)) throw PlayersOnline();
            OfflineDiagnostics.Current?.Write("info", "management", "admin.settings.restart-requested", "Server restart requested by the administrator; the helper restarts the server, no configuration changes.",
                new Dictionary<string, string?> { ["account"] = actor, ["id"] = id, ["at"] = requestedAt });
            var view = View(Live(), language);
            view["result"] = "requested";
            return view;
        }
        catch (ServerAdminException refused) when (AdminLanguage.IsRussian(language)) { throw refused.In(language); }
        catch (Exception error) when (IsFileFault(error)) { throw FileFault(error).In(language); }
        finally { gate.Release(); }
    }

    private static ServerAdminException PlayersOnline() =>
        new(409, "players_online", "There are players on the server. It can be restarted when everyone has left.", "На сервере есть игроки. Перезапустить можно, когда все выйдут.");

    /// <summary>
    /// Non-null: the message that refuses a new game session because an apply is in flight (<see cref="RequestTimeout"/>, <see cref="ClaimTimeout"/>).
    /// The connect route has no language of its own, so it is English unless a Russian language is passed.
    /// </summary>
    public string? AdmissionBlock(string? language = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (Fresh(requestFile, now, RequestTimeout) || ClaimHeld(now))
            return AdminLanguage.Pick(language, "The server is restarting. Wait a minute and try again.", "Сервер перезапускается. Подождите минуту и попробуйте снова.");
        return null;
    }

    /// <summary>Periodic (from the session cleanup loop): expires an unclaimed request, logs a finished apply into the management log and keeps its result for the tab.</summary>
    public void Tick()
    {
        try
        {
            ExpireRequest();
            ExpireClaim();
            IngestResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning", "management", "admin.settings.tick-failed", "The admin settings housekeeping failed; it runs again shortly.", exception: error);
        }
    }

    /// <summary>A file problem on the server must not read as "you are not an administrator" (an UnauthorizedAccessException is a 403 on the route) and must not carry a path to the launcher.</summary>
    private static bool IsFileFault(Exception error) => error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException;

    private static ServerAdminException FileFault(Exception error)
    {
        OfflineDiagnostics.Current?.Write("error", "management", "admin.settings.file-fault", "The admin settings files could not be read or written.", exception: error);
        return new(503, "file_fault", "The settings files on the server could not be read or written.", "Не удалось прочитать или записать файлы настроек на сервере.");
    }

    // ---------------------------------------------------------------- reading

    private sealed record PendingDiff(Dictionary<string, string?> Changes, bool Stale, string? StagedAt, string? StagedBy);
    private sealed record LiveState(Dictionary<string, string?> Values, string ServerHash, string SettingsHash, string Revision, PendingDiff? Pending);

    private LiveState Live()
    {
        var serverBytes = ReadBounded(serverFile, 65536);
        var settingsBytes = ReadBounded(settingsFile, 65536);
        var pendingBytes = File.Exists(pendingFile) ? ReadBounded(pendingFile, 256 * 1024) : null;
        var serverHash = Hash(serverBytes);
        var settingsHash = Hash(settingsBytes);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        using (var server = JsonDocument.Parse(WithoutBom(serverBytes), new JsonDocumentOptions { MaxDepth = 32 }))
        using (var settings = JsonDocument.Parse(WithoutBom(settingsBytes), new JsonDocumentOptions { MaxDepth = 8 }))
        {
            foreach (var setting in GameSettingsRegistry.All)
                values[setting.Name] = setting.Location == GameSettingLocation.SettingsJson ? SettingValue(settings.RootElement, setting.Name) : ServerValue(server.RootElement, setting.Name);
        }
        PendingDiff? pending = null;
        if (pendingBytes is not null)
        {
            var node = JsonNode.Parse(WithoutBom(pendingBytes))?.AsObject() ?? throw new InvalidDataException("Bad pending file.");
            var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, value) in node["changes"]?.AsObject() ?? [])
                changes[name] = value?.GetValue<string>();
            var stale = node["baseServerJsonSha256"]?.GetValue<string>() != serverHash || node["baseSettingsJsonSha256"]?.GetValue<string>() != settingsHash;
            pending = new(changes, stale, node["stagedAt"]?.GetValue<string>(), node["stagedBy"]?.GetValue<string>());
        }
        var revision = Hash([.. serverBytes, 0, .. settingsBytes, 0, .. pendingBytes ?? []]);
        return new(values, serverHash, settingsHash, revision, pending);
    }

    private static string? SettingValue(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ServerValue(JsonElement root, string name)
    {
        var node = root;
        foreach (var part in name.Split('.'))
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(part, out node)) return null;
        // A string is an enum value (online.missions.logic).
        return node.ValueKind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.Number => node.GetRawText(), JsonValueKind.String => node.GetString(), _ => null };
    }

    private JsonObject View(LiveState live, string? language)
    {
        var pendingValues = live.Pending?.Changes ?? [];
        var settings = new JsonArray();
        foreach (var setting in GameSettingsRegistry.All)
        {
            var row = new JsonObject
            {
                ["name"] = setting.Name, ["group"] = setting.Group, ["title"] = setting.TitleIn(language), ["description"] = setting.DescriptionIn(language),
                ["kind"] = setting.Kind.ToString().ToLowerInvariant(), ["location"] = setting.Location == GameSettingLocation.ServerJson ? "server" : "settings",
                ["default"] = setting.DefaultValue, ["restartRequired"] = setting.RestartRequired, ["required"] = RequiredSettings.Contains(setting.Name), ["editable"] = Editable(setting),
                ["value"] = live.Values.GetValueOrDefault(setting.Name),
            };
            var literals = LiteralsOf(setting);
            if (literals.Count > 0) row["values"] = new JsonArray(literals.Select(value => (JsonNode?)value).ToArray());
            if (setting.Minimum is { } minimum) row["min"] = minimum.ToString(CultureInfo.InvariantCulture);
            if (setting.Maximum is { } maximum) row["max"] = maximum.ToString(CultureInfo.InvariantCulture);
            if (setting.Needs.Count > 0) row["needs"] = new JsonArray(setting.Needs.Select(need => (JsonNode?)new JsonObject { ["setting"] = need.Setting, ["enforced"] = need.Enforced }).ToArray());
            if (pendingValues.TryGetValue(setting.Name, out var pendingValue)) row["pending"] = new JsonObject { ["value"] = pendingValue };
            settings.Add(row);
        }
        var players = onlinePlayers();
        var applying = File.Exists(claimedFile) ? "claimed" : File.Exists(requestFile) ? "requested" : null;
        var applyingAction = applying is null ? null : ActionOf(TryParse(applying == "claimed" ? claimedFile : requestFile));
        var helper = HelperInstalled();
        var contract = ContractMatches();
        var stale = live.Pending?.Stale == true;
        var count = live.Pending?.Changes.Count ?? 0;
        var blocked = applying is not null ? "in_progress" : count == 0 ? "nothing_pending" : stale ? "stale" : !helper ? "helper_unavailable" : !contract ? "contract_mismatch" : players > 0 ? "players_online" : null;
        var restartBlocked = applying is not null ? "in_progress" : !helper ? "helper_unavailable" : players > 0 ? "players_online" : null;
        return new JsonObject
        {
            ["format"] = Format, ["revision"] = live.Revision, ["onlinePlayers"] = players, ["helperAvailable"] = helper, ["contractMatches"] = contract,
            ["applying"] = applying, ["applyingAction"] = applyingAction, ["pendingCount"] = count, ["pendingStale"] = stale, ["canApply"] = blocked is null, ["blocked"] = blocked,
            ["canRestart"] = restartBlocked is null, ["restartBlocked"] = restartBlocked,
            ["settings"] = settings, ["lastResult"] = ReadLastResult(),
        };
    }

    // ---------------------------------------------------------------- validation

    // Keep legacy keys in the server contract. Only the separate test client process reads them.
    private static bool ClientOnly(GameSetting setting) => setting.Name is "EDO_HONK_TREE" or "EDO_GUARD_LOOKUP_RVA";
    public static bool Editable(GameSetting setting) => !ClientOnly(setting) && (setting.Kind != GameSettingKind.Path || LiteralsOf(setting).Count > 0);

    /// <summary>What a value may be for this setting other than a path. EDO_NPC_CARRIERS: the verifier treats anything but on/off as a path, so only those two.</summary>
    private static IReadOnlyList<string> LiteralsOf(GameSetting setting) => setting.Name == "EDO_NPC_CARRIERS" ? ["on", "off"] : setting.Values;

    private static GameSetting Find(string name) => GameSettingsRegistry.All.FirstOrDefault(setting => setting.Name == name)
        ?? throw new ServerAdminException(400, "unknown_setting", "Unknown setting.", "Неизвестная настройка.");

    /// <summary>Why a value is refused, in English and Russian.</summary>
    private readonly record struct Refusal(string English, string Russian)
    {
        public static Refusal AllowedValues(IEnumerable<string> values, string englishTail = "", string russianTail = "")
        {
            var list = string.Join(", ", values);
            return new("Allowed values: " + list + "." + englishTail, "Допустимые значения: " + list + "." + russianTail);
        }
    }

    private static readonly Refusal PathOnServer = new("A path is set only on the server.", "Путь задаётся только на сервере.");

    /// <summary>Trims and canonicalises a value; null = unset. <paramref name="refusal"/> is non-null when the value is not acceptable, in <paramref name="language"/> (English by default).</summary>
    public static string? Normalize(GameSetting setting, string? value, out string? refusal, string? language = null)
    {
        var result = Canonical(setting, value, out Refusal? reason);
        refusal = reason is { } text ? AdminLanguage.Pick(language, text.English, text.Russian) : null;
        return result;
    }

    private static string? Canonical(GameSetting setting, string? value, out Refusal? refusal)
    {
        refusal = null;
        if (ClientOnly(setting))
        {
            refusal = new("Only the test client reads this setting at launch. Starting the server again has no effect on it.",
                "Параметр читает только тестовый клиент при запуске. Перезапуск сервера на него не влияет.");
            return null;
        }
        value = value?.Trim();
        if (value is { Length: 0 }) value = null;
        if (value is null)
        {
            if (RequiredSettings.Contains(setting.Name)) refusal = new("A required setting cannot be reset.", "Обязательную настройку нельзя сбросить.");
            return null;
        }
        if (value.Length > MaximumValueLength || value.Any(c => c < ' '))
        { refusal = new("The value is too long or contains control characters.", "Значение слишком длинное или содержит управляющие символы."); return null; }
        switch (setting.Kind)
        {
            case GameSettingKind.Bool:
                if (setting.Location == GameSettingLocation.ServerJson)
                {
                    if (value is not ("true" or "false")) { refusal = new("The value must be true or false.", "Нужно значение true или false."); return null; }
                    return value;
                }
                var boolWords = setting.Values.Concat(setting.DefaultValue == "true" ? ["1", "on", "true"] : (IEnumerable<string>)["0", "off", "false"]).ToArray();
                var boolHit = boolWords.FirstOrDefault(word => word.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (boolHit is null) { refusal = Refusal.AllowedValues(boolWords.Distinct()); return null; }
                return boolHit;
            case GameSettingKind.Enum:
                var enumHit = setting.Values.FirstOrDefault(word => word.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (enumHit is null) { refusal = Refusal.AllowedValues(setting.Values); return null; }
                return enumHit;
            case GameSettingKind.Number:
                if (!value.All(char.IsAsciiDigit) || !BigInteger.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    || setting.Minimum is { } minimum && number < new BigInteger(minimum) || setting.Maximum is { } maximum && number > new BigInteger(maximum))
                {
                    var low = setting.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "0";
                    var high = setting.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "∞";
                    refusal = new($"The value must be a whole number from {low} to {high}.", $"Нужно целое число от {low} до {high}.");
                    return null;
                }
                return number.ToString(CultureInfo.InvariantCulture);
            case GameSettingKind.List:
                var items = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (setting.Values.Count > 0)
                {
                    var canon = new List<string>();
                    foreach (var item in items)
                    {
                        var hit = setting.Values.FirstOrDefault(word => word.Equals(item, StringComparison.OrdinalIgnoreCase));
                        if (hit is null) { refusal = Refusal.AllowedValues(setting.Values); return null; }
                        canon.Add(hit);
                    }
                    return canon.Count == 0 ? null : string.Join(',', canon);
                }
                if (items.Any(LooksLikePath)) { refusal = new("Paths are changed only on the server.", "Пути меняются только на сервере."); return null; }
                return items.Length == 0 ? null : string.Join(',', items);
            case GameSettingKind.Path:
                var literals = LiteralsOf(setting);
                var literal = literals.FirstOrDefault(word => word.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (literal is null)
                {
                    refusal = literals.Count > 0 ? Refusal.AllowedValues(literals, " " + PathOnServer.English, " " + PathOnServer.Russian) : PathOnServer;
                    return null;
                }
                return literal;
            default:
                if (value.Split(',', StringSplitOptions.TrimEntries).Any(LooksLikePath)) { refusal = PathOnServer; return null; }
                if (GameSettingInput.InvalidTextExample(setting.Name, value) is { } example)
                {
                    refusal = new($"Invalid format. A valid example is “{example}”.", $"Неверный формат. Например, допустимо «{example}».");
                    return null;
                }
                return value;
        }
    }

    private static bool LooksLikePath(string value) => value.StartsWith('/') || value.StartsWith('\\') || value.Contains("..", StringComparison.Ordinal) || value.Contains(":\\", StringComparison.Ordinal) || value.Contains(":/", StringComparison.Ordinal);

    private static Dictionary<string, string?> Merged(Dictionary<string, string?> values, IReadOnlyDictionary<string, string?> staged)
    {
        var merged = new Dictionary<string, string?>(values, StringComparer.Ordinal);
        foreach (var (name, value) in staged) merged[name] = value;
        return merged;
    }

    /// <summary>The verifier's <c>requires</c>, on the state the change would leave: a switch with an enforced dependency cannot be on without the other.</summary>
    private static void RequireConsistent(Dictionary<string, string?> merged)
    {
        foreach (var setting in GameSettingsRegistry.All.Where(setting => setting.Needs.Any(need => need.Enforced)))
        {
            if (merged.GetValueOrDefault(setting.Name) != "true") continue;
            foreach (var need in setting.Needs.Where(need => need.Enforced))
            {
                if (merged.GetValueOrDefault(need.Setting) == "true") continue;
                var other = GameSettingsRegistry.All.First(row => row.Name == need.Setting);
                throw new ServerAdminException(400, "dependency", $"\"{setting.Title}\" requires the setting \"{other.Title}\" to be on. Nothing was changed.",
                    $"«{setting.TitleIn("ru")}» требует включённой настройки «{other.TitleIn("ru")}». Ничего не изменено.");
            }
        }
    }

    private static ServerAdminException Refuse(GameSetting setting, Refusal reason) =>
        new(400, "invalid_value", $"\"{setting.Title}\": {reason.English} Nothing was changed.", $"«{setting.TitleIn("ru")}»: {reason.Russian} Ничего не изменено.");

    // ---------------------------------------------------------------- helper and files

    private bool HelperInstalled()
    {
        if (windowsWorker is not null) return windowsWorker.Available;
        try
        {
            if (!File.Exists(helperFile)) return false;
            var marker = JsonNode.Parse(File.ReadAllText(helperFile));
            return marker?["format"]?.GetValue<string>() == HelperFormat && marker?["version"]?.GetValue<int>() == HelperVersion;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }

    private bool ContractMatches()
    {
        try
        {
            return File.Exists(contractFile) && Text(File.ReadAllText(contractFile)) == Text(GameSettingsRegistry.RenderContract());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        static string Text(string value) => value.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    }

    private void RefuseWhileApplying()
    {
        if (File.Exists(requestFile) || File.Exists(claimedFile)) throw new ServerAdminException(409, "in_progress", "The server is already applying settings or restarting.", "Сервер уже применяет настройки или перезапускается.");
    }

    private void RequireAvailable()
    {
        if (!Available) throw new ServerAdminException(404, "unavailable", Unavailable, UnavailableRu);
    }

    private static void RequireRevision(LiveState live, string? revision)
    {
        if (revision != live.Revision) throw new ServerAdminException(409, "revision_conflict", "The settings have changed. Refresh the tab and try again.", "Настройки изменились. Обновите вкладку и повторите.");
    }

    private void WritePending(LiveState live, Dictionary<string, string?> staged, string actor)
    {
        var changes = new JsonObject();
        foreach (var (name, value) in staged) changes[name] = value;
        var node = new JsonObject
        {
            ["format"] = PendingFormat, ["baseServerJsonSha256"] = live.ServerHash, ["baseSettingsJsonSha256"] = live.SettingsHash,
            ["stagedAt"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), ["stagedBy"] = actor, ["changes"] = changes
        };
        WriteAtomic(pendingFile, Encoding.UTF8.GetBytes(node.ToJsonString()));
    }

    /// <summary>Temp file then rename: an interrupted write leaves the old content.</summary>
    private void WriteAtomic(string path, byte[] bytes)
    {
        EnsureDirectory();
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

    private void EnsureDirectory()
    {
        Directory.CreateDirectory(adminDirectory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(adminDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }

    private static byte[] ReadBounded(string path, int limit)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0 || bytes.Length > limit) throw new ServerAdminException(503, "bad_file", "A server settings file is damaged.", "Файл настроек сервера повреждён.");
        return bytes;
    }

    private static byte[] WithoutBom(byte[] bytes) => bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool Fresh(string path, DateTime now, TimeSpan limit)
    {
        var info = new FileInfo(path);
        return info.Exists && now - info.LastWriteTimeUtc < limit;
    }

    /// <summary>A helper still works on its claim. The Windows worker signs the claim with its process, so a claim left by a power loss ends at once
    /// and a slow worker keeps it, up to <see cref="HungWorker"/> (its own steps are limited to minutes); an unsigned claim (the Linux helper, an older
    /// worker) or an unclear answer counts for <see cref="ClaimTimeout"/>.</summary>
    private bool ClaimHeld(DateTime now) => File.Exists(claimedFile) && (WorkerRuns(TryParse(claimedFile)) is { } runs
        ? runs && Fresh(claimedFile, now, HungWorker)
        : Fresh(claimedFile, now, ClaimTimeout));

    /// <summary>A claim nobody holds belongs to a helper that died: this process is running, so nothing is left to roll back, and the tab must not stay locked.</summary>
    private void ExpireClaim()
    {
        if (!File.Exists(claimedFile) || ClaimHeld(clock.GetUtcNow().UtcDateTime)) return;
        var request = TryParse(claimedFile);
        if (!File.Exists(claimedFile)) return;   // the helper finished just now
        TryDelete(claimedFile);
        WriteAtomic(lastResultFile, Encoding.UTF8.GetBytes(new JsonObject
        {
            // Only a running service expires a claim, so a restart's server is up; whether it really was restarted is not known.
            ["format"] = ResultFormat, ["id"] = Text(request, "id"), ["action"] = ActionOf(request), ["status"] = ActionOf(request) == "restart" ? "restart_interrupted" : "refused", ["code"] = "interrupted",
            ["at"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), ["actor"] = Text(request, "actor"), ["changes"] = new JsonArray()
        }.ToJsonString()));
        OfflineDiagnostics.Current?.Write("warning", "management", "admin.settings.claim-expired", "The helper never finished a claimed request; the claim was dropped.", new Dictionary<string, string?> { ["account"] = Text(request, "actor"), ["action"] = ActionOf(request) });
    }

    private static JsonObject? TryParse(string path)
    {
        try { return JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static string? Text(JsonObject? node, string name) => node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string ActionOf(JsonObject? request) => Text(request, "format") == RestartFormat ? "restart" : "apply";

    private void ExpireRequest()
    {
        var info = new FileInfo(requestFile);
        if (!info.Exists || clock.GetUtcNow().UtcDateTime - info.LastWriteTimeUtc < RequestTimeout) return;
        var request = TryParse(requestFile);
        TryDelete(requestFile);
        var result = new JsonObject
        {
            ["format"] = ResultFormat, ["id"] = Text(request, "id"), ["action"] = ActionOf(request), ["status"] = "not_picked_up", ["code"] = "not_picked_up",
            ["at"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), ["actor"] = Text(request, "actor"), ["changes"] = new JsonArray()
        };
        WriteAtomic(lastResultFile, Encoding.UTF8.GetBytes(result.ToJsonString()));
        OfflineDiagnostics.Current?.Write("warning", "management", "admin.settings.not-picked-up", "The request was not claimed by the helper in time; the server keeps its configuration.",
            new Dictionary<string, string?> { ["account"] = Text(request, "actor"), ["action"] = ActionOf(request) });
    }

    private void IngestResult()
    {
        var info = new FileInfo(resultFile);
        if (!info.Exists) return;
        if (info.Length > MaximumResultBytes) throw new InvalidDataException("The apply result is too large.");
        var result = JsonNode.Parse(File.ReadAllBytes(resultFile))?.AsObject() ?? throw new InvalidDataException("Bad apply result.");
        var status = result["status"]?.GetValue<string>();
        var account = result["actor"]?.GetValue<string>();
        var code = result["code"]?.GetValue<string>();
        var level = status is "applied" or "restarted" ? "info" : status is "refused" or "rolled_back" or "restart_interrupted" ? "warning" : "error";
        var action = Text(result, "action") ?? "apply";
        OfflineDiagnostics.Current?.Write(level, "management", "admin.settings." + (status ?? "unknown"), action == "restart" ? "Server restart finished; no configuration was changed." : "Settings apply finished.",
            new Dictionary<string, string?> { ["account"] = account, ["id"] = result["id"]?.GetValue<string>(), ["action"] = action, ["code"] = code, ["status"] = status, ["at"] = Text(result, "at") });
        foreach (var change in result["changes"]?.AsArray() ?? [])
            OfflineDiagnostics.Current?.Write(level, "management", "admin.settings.change", "Setting change.",
                new Dictionary<string, string?> { ["account"] = account, ["status"] = status, ["name"] = change?["name"]?.GetValue<string>(), ["old"] = Short(change?["old"]?.GetValue<string>()), ["new"] = Short(change?["new"]?.GetValue<string>()) });
        File.Move(resultFile, lastResultFile, true);
    }

    private static string? Short(string? value) => value is { Length: > 200 } ? value[..200] + "…" : value;

    private JsonNode? ReadLastResult()
    {
        try
        {
            var path = File.Exists(resultFile) ? resultFile : File.Exists(lastResultFile) ? lastResultFile : null;
            if (path is null) return null;
            var node = JsonNode.Parse(File.ReadAllBytes(path))?.AsObject();
            return node is null ? null : new JsonObject
            {
                ["id"] = node["id"]?.GetValue<string>(), ["action"] = Text(node, "action"), ["status"] = node["status"]?.GetValue<string>(), ["code"] = node["code"]?.GetValue<string>(),
                ["at"] = node["at"]?.GetValue<string>(), ["changes"] = node["changes"]?.DeepClone()
            };
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }
}
