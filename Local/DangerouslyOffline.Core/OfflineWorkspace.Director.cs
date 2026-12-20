using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Settings;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineWorkspace
{
    // The online host owns the admission gate for mutations. No target account can be supplied.
    public async Task<JsonObject> DirectorAsync(string email, string password, string? client,
        bool localOwner, JsonObject request)
    {
        var login = await LoginAsync(email, password, client).ConfigureAwait(false);
        var token = login["token"]!.GetValue<string>();
        try
        {
            AccountState Pilot(DatabaseState state)
            {
                var caller = Authenticate(state, token);
                if (!localOwner && !IsAdministrator(caller)) throw new AdminDeniedException();
                if (!NativeContentBuild.LawAndDisorder(caller))
                    throw new InvalidOperationException("A 4.5 pilot is required for the event director.");
                return caller;
            }

            var action = request["action"]?.GetValue<string>();
            if (action is "map" or "detail")
            {
                // Read loads a detached snapshot. Do not hold the store lock while indexing the galaxy.
                var snapshot = await store.Read(state => (State: state, Pilot: Pilot(state))).ConfigureAwait(false);
                return DirectorConsole.Execute(snapshot.State, snapshot.Pilot, request, DirectoryPath);
            }

            if (action is not ("start" or "stop") || request["version"] is not JsonValue revision ||
                !revision.TryGetValue<string>(out var version) || string.IsNullOrWhiteSpace(version))
                throw new InvalidDataException("Expected a versioned event director command.");

            return await store.Update(state =>
            {
                var caller = Pilot(state);
                // Include only the fields that scenario commands can write. Never store credentials.
                var before = JsonSerializer.SerializeToElement(new
                {
                    caller.Commander.Revision, caller.DirectorScenarios, caller.NativeCommunityGoals,
                    worldEvents = WorldEventLog.Read(state).Where(item => item.Scope == caller.Id).Select(WorldEventLog.Encode).ToArray()
                }, Wire.Json);
                var response = DirectorConsole.Execute(state, caller, request, DirectoryPath);
                if (response["ok"]?.GetValue<bool>() != true)
                    throw new InvalidDataException("The event director rejected this command.");
                store.BackupDirector(caller.Commander.Id, before);
                return response;
            }).ConfigureAwait(false);
        }
        finally { Logout(token); }
    }
}
