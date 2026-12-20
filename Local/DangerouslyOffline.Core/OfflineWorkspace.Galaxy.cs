using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// The administrator's view of the shared galaxy file (docs/contracts/core-state/OfflineWorkspace.md, rules 44 to 46).
partial class OfflineWorkspace {
    /// <summary>
    /// Server start: makes sure the shared galaxy knows the home system of every enabled commander whose save describes one.
    /// Only reads state.json; the systems are written to the galaxy file after the store is released.
    /// </summary>
    public async Task InitializeSharedGalaxyAsync() {
        var seeds = await store.Read(state => {
            var known = new HashSet<ulong>();
            var first = new List<NativeSystemMetadata>();
            foreach (var account in state.Accounts.Values)
                if (!account.Disabled && account.NativeSave?.SystemMetadata is { } metadata && known.Add(metadata.Address)) first.Add(metadata);
            return first;
        }).ConfigureAwait(false);
        SeedSharedGalaxy(DirectoryPath, seeds);
    }

    /// <summary>Adds each commander's home system to the shared galaxy. A full galaxy refuses new systems (the 4096 limit):
    /// that home system stays out, a warning is logged and the server still starts.</summary>
    internal static void SeedSharedGalaxy(string directory, IEnumerable<NativeSystemMetadata> seeds) {
        var full = AppText.Get("SharedGalaxyStore.Text366");
        foreach (var seed in seeds) {
            try { new SharedGalaxyStore(directory).System(seed.Address, seed); }
            catch (ArgumentException refused) when (refused.Message.StartsWith(full, StringComparison.Ordinal)) {
                OfflineDiagnostics.Current?.Write("warning", "shared.galaxy", "seed.refused",
                    "A commander's home system was not added because the shared galaxy is full.", exception: refused);
            }
        }
    }

    public async Task<JsonNode> GalaxyAsync(string? token) {
        await RequireAdministratorSessionAsync(token).ConfigureAwait(false);
        return GalaxyView();
    }

    public async Task<JsonNode> EditGalaxyAsync(string? token, string version, string kind, string key, string payload) {
        await RequireAdministratorSessionAsync(token).ConfigureAwait(false);
        new SharedGalaxyStore(DirectoryPath).Update(version, kind, key, payload);
        return GalaxyView();
    }

    private Task<bool> RequireAdministratorSessionAsync(string? token) => store.Read(state => {
        _ = Administrator(state, token);
        return true;
    });

    // Built outside the state transaction: the galaxy has its own file and its own lease.
    private JsonObject GalaxyView() => GalaxyView(new SharedGalaxyStore(DirectoryPath).Snapshot(), new NativeReferenceLibrary(DirectoryPath));

    internal static JsonObject GalaxyView(SharedGalaxyState galaxy, NativeReferenceLibrary reference) {
        var systems = new JsonArray();
        foreach (var (address, document) in galaxy.Systems) systems.Add((JsonNode)new JsonObject { ["address"] = address, ["payload"] = document });
        var definitions = new JsonArray();
        foreach (var operation in SharedGalaxyStore.DefinitionOperations) {
            var overridden = galaxy.Definitions.TryGetValue(operation, out var replacement);
            definitions.Add((JsonNode)new JsonObject {
                ["operation"] = operation,
                // An override without a value does not hide the reference document.
                ["payload"] = replacement ?? reference.Read(operation)?.Payload ?? string.Empty,
                ["overridden"] = overridden
            });
        }
        return new JsonObject {
            ["version"] = galaxy.Revision.ToString(CultureInfo.InvariantCulture), ["systems"] = systems, ["definitions"] = definitions
        };
    }
}
