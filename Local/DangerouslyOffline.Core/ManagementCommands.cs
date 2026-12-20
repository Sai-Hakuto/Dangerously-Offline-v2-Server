using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The table of management operations: one request (name, session token, argument object) becomes one workspace call. Only the
/// presence of arguments is checked here; authentication, authorisation and validation belong to the workspace.
/// Contract: docs/contracts/core-state/ManagementCommands.md.
/// </summary>
/// <param name="registrar">The game-port registration gate (server with an online section): the live "accept new pilots" switch; null: no switch here.</param>
public sealed class ManagementCommands(OfflineWorkspace workspace,OnboardingPack? onboarding=null,OnboardingRegistrar? registrar=null)
{
    public async Task<JsonNode> ExecuteAsync(string operation, string? token, JsonObject input) {
        // Arguments are read in table order before the workspace is called, so the first missing one is reported whoever asks.
        string Text(string member) =>
            input[member] is { } given ? given.GetValue<string>() : throw new InvalidDataException(AppText.Get("ManagementCommands.Text353") + member);
        string? Account() => input["accountId"]?.GetValue<string>();
        JsonNode Present(string member, string textKey) => input[member] ?? throw new InvalidDataException(AppText.Get(textKey));
        long Amount(string missing) => (input["amount"] ?? throw new InvalidDataException(missing)).GetValue<long>();
        OnboardingPack Pack() => onboarding ?? OnboardingPack.Default;
        // An optional non-empty list of ids, each a JSON number or a decimal string (absent: null).
        IReadOnlyCollection<ulong>? Ids(string member) {
            if (input[member] is null) return null;
            if (input[member] is not JsonArray { Count: > 0 } list) throw new InvalidDataException(member + " must be a non-empty array of ids.");
            return list.Select(item => item is JsonValue value
                && (value.TryGetValue<ulong>(out var number) || value.TryGetValue<string>(out var text)
                    && ulong.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number))
                && number != 0 ? number : throw new InvalidDataException(member + " must hold positive integer ids.")).Distinct().ToArray();
        }

        Task<JsonNode> call;
        switch (operation) {
            case "status": call = workspace.StatusAsync(); break;
            case "auth/login": call = workspace.LoginAsync(Text("email"), Text("password")); break;
            case "auth/register": call = workspace.RegisterAsync(Text("email"), Text("name"), Text("password")); break;
            case "auth/logout":
                workspace.Logout(token);
                return new JsonObject { ["loggedOut"] = true };
            case "profile": call = workspace.ProfileAsync(token); break;
            case "accounts": call = workspace.AccountsAsync(token); break;
            case "accounts/create": call = workspace.CreateAccountAsync(token, Text("email"), Text("name"), Text("password"), Text("role")); break;
            case "accounts/role": call = workspace.SetRoleAsync(token, Text("accountId"), Text("role")); break;
            case "accounts/email": call = workspace.SetEmailAsync(token, Text("accountId"), Text("email")); break;
            case "permissions": call = workspace.PermissionsAsync(token); break;
            case "permissions/update": {
                var wanted = Typed<Permissions>(Present("permissions", "ManagementCommands.Text354"), "ManagementCommands.Text354");
                call = workspace.UpdatePermissionsAsync(token, wanted);
                break;
            }
            case "settings": call = workspace.SettingsAsync(token); break;
            case "settings/update": call = workspace.UpdateSettingsAsync(token, Text("name"), Text("gameDirectory"), input["registration"]!.GetValue<bool>()); break;
            case "commander": call = workspace.CommanderAsync(token, Account()); break;
            case "catalog": call = workspace.CatalogAsync(token, input["search"]?.GetValue<string>() ?? string.Empty, Account()); break;
            case "inventory/edit": {
                var account = Account();
                var kind = EditKind(Text("edit"));
                var values = Present("values", "ManagementCommands.Text355").AsObject();
                call = workspace.EditAsync(token, account, kind, values, Text("version"));
                break;
            }
            case "journal/import": call = workspace.ImportJournalAsync(token, Text("accountId"), input["commander"]!.AsObject(), Text("version")); break;
            case "native/export": call = workspace.ExportNativeSaveAsync(token, Account()); break;
            case "native/import": {
                var account = Text("accountId");
                var save = Typed<NativeCommanderSave>(Present("save", "ManagementCommands.Text356"), "ManagementCommands.Text356");
                call = workspace.ImportNativeSaveAsync(token, account, save, Text("version"));
                break;
            }
            case "fleet": call = workspace.FleetAsync(token, Account()); break;
            case "fleet/edit": call = workspace.EditFleetAsync(token, Account(), input, Text("version")); break;
            case "native/import-profile": {
                var account = Text("accountId");
                var bundle = input["bundle"] as JsonObject ?? throw new InvalidDataException("Missing profile bundle object.");
                var force = input["powerplayForce"] switch { null => false, JsonValue flag when flag.TryGetValue<bool>(out var forced) => forced,
                    _ => throw new InvalidDataException("powerplayForce must be true or false.") };
                call = workspace.ImportProfileAsync(token, account, bundle, input["commanderName"]?.GetValue<string>(), Text("version"), force);
                break;
            }
            case "native/grant-credits": call = workspace.GrantCreditsAsync(token, Text("accountId"), Amount("Missing credit amount."), Text("version")); break;
            case "native/grant-arx": call = workspace.GrantArxAsync(token, Text("accountId"), Amount("Missing ARX amount."), Text("version")); break;
            case "native/powerplay":
                call = workspace.PowerplayAsync(token, Text("accountId"), Text("command"), input["value"] switch { null => null,
                    JsonValue number when number.TryGetValue<long>(out var value) => value, _ => throw new InvalidDataException("value must be a whole number.") });
                break;
            case "native/justice-clear":
                call = workspace.ClearJusticeAsync(token, Text("accountId"), Ids("factionIds"), Ids("claimIds"),
                    input["notoriety"] switch { null => false, JsonValue flag when flag.TryGetValue<bool>(out var reset) => reset,
                        _ => throw new InvalidDataException("notoriety must be true or false.") }, input["version"]?.GetValue<string>());
                break;
            case "native/initialize": call = workspace.InitializeNativeAsync(token, Account(), Text("version")); break;
            case "native/initialize-starter": {
                var account = Text("accountId");
                var choice = new OnboardingChoice(Text("gender"), Text("startId"), Text("shipId"));
                call = workspace.InitializeStarterAsync(token, account, choice, Pack());
                break;
            }
            case "onboarding/options": return OfflineWorkspace.OnboardingOptions(Pack());
            // The live "accept new pilots" switch (docs/release/RELEASE-ONBOARDING-SPEC.md 3.2), administrators only; no restart.
            case "registration":
                call = registrar is null ? workspace.RegistrationStatusAsync(token, false) : registrar.StatusAsync(token);
                break;
            case "registration/update": {
                var on = input["accepting"] is JsonValue flag && flag.TryGetValue<bool>(out var wanted) ? wanted
                    : throw new InvalidDataException("accepting must be true or false.");
                call = registrar?.SetAcceptingAsync(token, on) ?? throw new InvalidDataException("Registration is not configured on this server.");
                break;
            }
            case "carrier/blind-rescue": call = workspace.BlindRescueAsync(token, Text("accountId")); break;
            case "materials/prepare": call = workspace.PrepareMaterialsAsync(token, Account(), Text("version")); break;
            case "galaxy": call = workspace.GalaxyAsync(token); break;
            case "galaxy/edit": call = workspace.EditGalaxyAsync(token, Text("version"), Text("kind"), Text("key"), Text("payload")); break;
            default: throw new InvalidDataException(AppText.Get("ManagementCommands.Text357") + operation);
        }
        return await call.ConfigureAwait(false);
    }

    // Both typed arguments are shapes the generated JSON context lists.
    private static TShape Typed<TShape>(JsonNode node, string textKey) where TShape : class =>
        JsonSerializer.Deserialize(node, (JsonTypeInfo<TShape>)Wire.Json.GetTypeInfo(typeof(TShape))) ?? throw new InvalidDataException(AppText.Get(textKey));

    private static InventoryEdit EditKind(string word) => word switch {
        "credits" => InventoryEdit.Credits,
        "cargo" => InventoryEdit.Cargo,
        "materials" => InventoryEdit.Materials,
        "modules" => InventoryEdit.Modules,
        _ => throw new InvalidDataException(AppText.Get("ManagementCommands.Text358"))
    };
}
