using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineWorkspace
{
    // Before listening, on marked loopback installations only. Identify the old auto-name by the
    // account's matching suffix, never by a display name prefix or by a pilot's gender alone.
    internal Task RepairLegacyTestPilotAsync() => store.Update(state =>
    {
        if (state.Accounts.Count != 1) return false;
        var account = state.Accounts.Values.Single();
        if (!IsAdministrator(account) || account.Disabled || !IsTestPilotEmail(account.Email)
            || account.NativeSave is not { } original || state.IsSetAside(account)) return false;
        const string previousDefault = "Тест пилот";
        if (original.LocalTestStarter && account.DisplayName != previousDefault)
        {
            store.RepairMissingFlightSuit(account);
            return false;
        }
        var oldName = original.LocalTestStarter ? previousDefault : "TestPilot-" + account.Email.Substring(5, 16).ToLowerInvariant();
        if (account.DisplayName != oldName || original.Profile.Name != oldName || account.Commander.Name != oldName) return false;
        const string name = "Test Pilot";
        var saved = original.ExportCurrent(account);
        var before = PilotBackup(account, saved);
        var untouched = !original.LocalTestStarter && saved.AvatarUpdatedMs == 0 && saved.Profile.Avatar.Length == 0 && saved.Profile.AvatarXml.Length == 0;
        var updated = saved with { LocalTestStarter = true,
            Profile = saved.Profile with { Name = name, Gender = untouched ? "F" : saved.Profile.Gender } };
        var inventory = updated.CreateInventory(account, checked(account.Commander.Revision + 1));
        updated.ValidateCurrent(Probe(account, updated, inventory));
        account.NativeSave = updated;
        account.Commander = inventory;
        account.DisplayName = name;
        account.NativeProfile.CommanderName = name;
        NativeFlightSuit.Issue(account);
        updated.ValidateCurrent(account);
        store.BackupTestPilot(inventory.Id, before);
        return true;
    });

    internal static JsonElement PilotBackup(AccountState account, NativeCommanderSave save) =>
        JsonSerializer.SerializeToElement(new
        {
            account.DisplayName, account.Commander, nativeSave = save, account.NativeCombat,
            account.NativeArx, account.NativeProfile, account.NativeExploration, account.NativeMaterialTrader,
            account.NativeEngineering, account.NativeWallet
        }, Wire.Json);

    /// <summary>
    /// The pilot editor (docs/v2/TEST-PILOT-EDITOR.md) for the signed-in pilot's own save. The host decides who may call it (a solo server and a caller
    /// on the same PC), checks the password, and holds the admission gate and the account lock around a save. The request never names an account.
    /// A refusal writes nothing; an accepted save changes the named fields, their mirrors and the revision.
    /// </summary>
    public async Task<JsonNode> EditPilotAsync(string accountId, JsonObject request)
    {
        AccountState Pilot(DatabaseState state) =>
            state.Accounts.TryGetValue(accountId, out var self) && !self.Disabled && !state.IsSetAside(self) && self.NativeSave is not null
                ? self : throw new PilotEditorException(409, "no_save", "This pilot has no save to edit yet. Start the game once.");

        switch (Text(request, "action"))
        {
            case "read":
                WarmPilotNames();
                return await store.Read(state => PilotView(Pilot(state), state.NativeResources)).ConfigureAwait(false);
            case "search":
                var permits = await store.Read(state => TryPermits(Pilot(state), state.NativeResources, null)).ConfigureAwait(false);
                var query = request["query"] is null ? "" : Text(request, "query")!.Trim();
                if (query.Length > 96 || query.Any(char.IsControl))
                    throw new InvalidDataException("Enter a system name.");
                return new JsonObject { ["ok"] = true, ["results"] = GalaxyRead(() => TestDestinations(query, permits), true) };
            case "save":
                if (request["changes"] is not JsonObject changes || changes.Count == 0 ||
                    changes.Any(p => p.Key is not ("resources" or "navigation" or "name") || p.Value is null))
                    throw new InvalidDataException("Invalid pilot changes.");
                string? backup = null, commander = null;
                try
                {
                    var view = await store.Update(state =>
                    {
                        var account = Pilot(state);
                        CheckVersion(account.Commander, Text(request, "version"));
                        var revision = checked(account.Commander.Revision + 1);
                        // The state as stored, before anything is exported or rebuilt: only then does the file bring back exactly this pilot.
                        // It holds editable data only, never account credentials, session metadata or the request.
                        var before = PilotBackup(account, account.NativeSave!);
                        if (changes["resources"] is { } resources)
                            ApplyTestResources(account, resources as JsonObject ?? throw new InvalidDataException("Invalid resources."));
                        if (changes["navigation"] is { } navigation)
                        {
                            var place = navigation as JsonObject ?? throw new InvalidDataException("Invalid location.");
                            GalaxyRead(() => { ApplyTestNavigation(account, place, state.NativeResources); return true; }, false);
                        }
                        if (changes.ContainsKey("name")) RenamePilot(state, account, Text(changes, "name")!);
                        account.Commander.Revision = revision;
                        account.NativeSave!.ValidateCurrent(account);
                        var reply = PilotView(account, state.NativeResources);
                        commander = account.Commander.Id;
                        try { backup = store.BackupPilotEditor(commander, before); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            throw new PilotEditorException(503, "backup_failed", "The backup could not be written, so nothing was changed. Check the free space and the access rights of the server's data folder.");
                        }
                        return reply;
                    }).ConfigureAwait(false);
                    store.PrunePilotEditorBackups(commander!, backup!);
                    return view;
                }
                catch when (backup is not null)
                {
                    // Not committed: the file would describe a change that never happened. When the state cannot be read the file stays (a copy too many is harmless).
                    var written = await StoredRevisionAsync(accountId).ConfigureAwait(false);
                    if (written is not null && written == Text(request, "version")) store.DeleteBackup(backup);
                    throw;
                }
            default:
                throw new InvalidDataException("Unknown pilot editor action.");
        }
    }

    /// <summary>A file fault of the galaxy data as its own refusal: never a refused sign-in (UnauthorizedAccessException) or an unnamed server error.</summary>
    /// <param name="any">The input was checked before: every fault is the data's.</param>
    private static T GalaxyRead<T>(Func<T> read, bool any)
    {
        try { return read(); }
        catch (Exception error) when (any ? GalaxyFault(error) : error is IOException or UnauthorizedAccessException or JsonException or NativeDataException or KeyNotFoundException)
        {
            throw new PilotEditorException(400, "galaxy_unreadable", GalaxyText);
        }
    }

    private async Task<string?> StoredRevisionAsync(string accountId)
    {
        try { return await store.Read(state => state.Accounts.TryGetValue(accountId, out var row) ? Invariant(row.Commander.Revision) : null).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException) { return null; }
    }

    private static string? Text(JsonObject source, string member) => source[member] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new InvalidDataException("Expected text in field: " + member)
    };

    /// <summary>The registration's rules (pattern, unique name). The current name is no change, even one an import brought that the rules would refuse.</summary>
    private static void RenamePilot(DatabaseState state, AccountState account, string wanted)
    {
        if (wanted == account.DisplayName) return;
        var name = CommanderName(wanted);
        if (name == account.DisplayName) return;
        RequireUniqueName(state, name, account.Id);
        NativeProfileImport.Rename(account, name);
        account.NativeProfile.CommanderName = name;   // a later import keeps the chosen name (NativeProfileImport.KeepName)
    }

    /// <summary>
    /// The save an edit starts from. The stored one as it is when the inventory is its unedited view, so that nothing the edit does not name is
    /// rewritten; else the save with the inventory's newer values written back, as every game call reads it.
    /// </summary>
    private static NativeCommanderSave EditBase(AccountState account)
    {
        var save = account.NativeSave ?? throw new InvalidDataException("The pilot has no native save.");
        var view = save.CreateInventory(account, account.Commander.Revision);
        return JsonSerializer.SerializeToUtf8Bytes(view, Wire.Json).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(account.Commander, Wire.Json))
            ? save : save.ExportCurrent(account);
    }

    /// <summary>Puts an edited save and its inventory into the account at the same revision, after the full check; a failure changes nothing.</summary>
    private static void AssignEdited(AccountState account, NativeCommanderSave save)
    {
        if (account.Commander.Revision == long.MaxValue) throw new InvalidDataException("The save's revision is exhausted.");
        var inventory = save.CreateInventory(account, account.Commander.Revision);
        save.ValidateCurrent(Probe(account, save, inventory));
        account.NativeSave = save;
        account.Commander = inventory;
    }

    private static bool IsTestPilotEmail(string email) =>
        email.Length == "test-".Length + 32 + "@pilot.invalid".Length && email.StartsWith("test-", StringComparison.OrdinalIgnoreCase) &&
        email.EndsWith("@pilot.invalid", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(email.AsSpan(5, 32), "N", out _);

    /// <summary>
    /// The editable view. <c>blocked</c> lists what cannot be edited now and why ({part, id?, code, message}); an unreadable part never hides the rest.
    /// </summary>
    private JsonNode PilotView(AccountState account, NativeUniverseResources fallback)
    {
        var blocked = new JsonArray();
        return new JsonObject
        {
            ["ok"] = true,
            ["version"] = Invariant(account.Commander.Revision),
            ["name"] = account.DisplayName,
            ["resources"] = TestResources(account, blocked),
            ["navigation"] = TestNavigation(account, fallback, blocked),
            ["blocked"] = blocked
        };
    }

    private static void Block(JsonArray? blocked, string part, string code, string message, string? id = null, string? name = null)
    {
        if (blocked is null) return;
        var row = new JsonObject { ["part"] = part, ["code"] = code, ["message"] = message };
        if (id is not null) row["id"] = id;
        if (name is not null) row["name"] = name;
        blocked.Add(row);
    }
}

/// <summary>
/// A refusal of the pilot editor with its HTTP status and stable code. Not a kind of UnauthorizedAccessException: a refused address is not a failed
/// password guess (LoginThrottle.IsFailedGuess).
/// </summary>
public sealed class PilotEditorException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
