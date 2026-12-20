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
            account.NativeEngineering
        }, Wire.Json);

    // The caller holds the server's admission gate. There is no account selector in the request.
    public async Task<JsonNode> EditLocalTestPilotAsync(string email, string password, string? client, JsonObject request)
    {
        var login = await LoginAsync(email, password, client).ConfigureAwait(false);
        var token = login["token"]!.GetValue<string>();
        try
        {
            AccountState Pilot(DatabaseState state)
            {
                var self = Administrator(state, token);
                if (self.Disabled || self.NativeSave is null || !IsTestPilotEmail(self.Email))
                    throw new UnauthorizedAccessException("This profile is not the local test pilot.");
                return self;
            }

            switch (request["action"]?.GetValue<string>())
            {
                case "read":
                    return await store.Read(state => TestView(Pilot(state), state.NativeResources)).ConfigureAwait(false);
                case "search":
                    var permits = await store.Read(state => PilotPermits(Pilot(state), state.NativeResources)).ConfigureAwait(false);
                    var query = request["query"]?.GetValue<string>()?.Trim() ?? "";
                    if (query.Length > 96 || query.Any(char.IsControl))
                        throw new InvalidDataException("Enter a system name.");
                    return new JsonObject { ["ok"] = true, ["results"] = TestDestinations(query, permits) };
                case "save":
                    if (request["changes"] is not JsonObject changes || changes.Count == 0 ||
                        changes.Any(p => p.Key is not ("resources" or "navigation" or "name") || p.Value is null))
                        throw new InvalidDataException("Invalid test pilot changes.");
                    return await store.Update(state =>
                    {
                        var account = Pilot(state);
                        CheckVersion(account.Commander, request["version"]?.GetValue<string>());
                        var revision = checked(account.Commander.Revision + 1);
                        // Keep only editable data. Do not write account credentials, session metadata or the request.
                        account.NativeSave = account.NativeSave!.ExportCurrent(account);
                        var before = PilotBackup(account, account.NativeSave);
                        if (changes["resources"] is { } resources)
                            ApplyTestResources(account, resources as JsonObject ?? throw new InvalidDataException("Invalid resources."));
                        if (changes["navigation"] is { } navigation)
                            ApplyTestNavigation(account, navigation as JsonObject ?? throw new InvalidDataException("Invalid location."), state.NativeResources);
                        var save = account.NativeSave!;
                        if (changes["name"] is { } field)
                        {
                            var name = CommanderName(field.GetValue<string>());
                            RequireUniqueName(state, name, account.Id);
                            account.DisplayName = name;
                            account.NativeProfile.CommanderName = name;
                            save = save with { Profile = save.Profile with { Name = name } };
                        }
                        save = NativeLaunchbay.Reconcile(save);
                        var inventory = save.CreateInventory(account, revision);
                        save.ValidateCurrent(Probe(account, save, inventory));
                        account.NativeSave = save;
                        account.Commander = inventory;
                        var view = TestView(account, state.NativeResources);
                        store.BackupTestPilot(account.Commander.Id, before);
                        return view;
                    }).ConfigureAwait(false);
                default:
                    throw new InvalidDataException("Unknown test pilot action.");
            }
        }
        finally { Logout(token); }
    }

    private static bool IsTestPilotEmail(string email) =>
        email.Length == "test-".Length + 32 + "@pilot.invalid".Length && email.StartsWith("test-", StringComparison.OrdinalIgnoreCase) &&
        email.EndsWith("@pilot.invalid", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(email.AsSpan(5, 32), "N", out _);

    private JsonNode TestView(AccountState account, NativeUniverseResources fallback) => new JsonObject
    {
        ["ok"] = true,
        ["version"] = Invariant(account.Commander.Revision),
        ["name"] = account.DisplayName,
        ["resources"] = TestResources(account),
        ["navigation"] = TestNavigation(account, fallback)
    };
}
