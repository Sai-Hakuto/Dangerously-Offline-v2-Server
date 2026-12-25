using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

public sealed partial class OfflineWorkspace
{
    private const ulong SummarySystemMask = 0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>
    /// Launcher card (game route <c>summary</c>, docs: testing_tools/LauncherDesign/REWORK-SPEC.md section 9): who is on an account and
    /// where. Authenticates exactly like <c>connect</c> (<see cref="LoginAsync"/>, same "incorrect account or password" refusal), logs the
    /// session token out at once and only reads: no game lease, no save change, so it also works while that account plays.
    /// The system name comes from the save's own system metadata, else <paramref name="systemName"/> (system address → name); the docked
    /// station from <paramref name="stationName"/> (system address, market id → name). Both lookups are best effort.
    /// <paramref name="pilotEditor"/>: the host offers this caller the pilot editor; the card then says <c>pilotEditor:true</c> when there is a save to
    /// edit, and never names the member otherwise (docs/v2/TEST-PILOT-EDITOR.md).
    /// Reply: <c>{schema:1, accountId, commander, credits, ship:{type,name,ident}, location:{system,station,docked}}</c>.
    /// </summary>
    public async Task<JsonNode> CommanderSummaryAsync(string email, string password, Func<ulong, string?>? systemName = null, Func<ulong, ulong, string?>? stationName = null,
        string? client = null, bool pilotEditor = false)
    {
        var login = await LoginAsync(email, password, client).ConfigureAwait(false);
        var token = login["token"]!.GetValue<string>();
        try
        {
            var id = login["account"]!["id"]!.GetValue<string>();
            // Only plain values are read under the store's lock; the galaxy-pack name lookups run after it is released.
            var (summary, place, administrator, editable) = await store.Read(state => state.Accounts.TryGetValue(id, out var account) && !account.Disabled
                ? (Summary(account, null, null), Place(account), account.Role == AccountRoles.Administrator, account.NativeSave is not null)
                : throw new LocalSessionException(DangerouslyOffline.Client.AppText.Get("OfflineWorkspace.Text385"))).ConfigureAwait(false);
            if (summary["location"] is JsonObject location && place is { } where)
            {
                if (location["system"] is null && systemName is not null) location["system"] = Lookup(() => systemName(where.System));
                if (where.Market is ulong market && stationName is not null) location["station"] = Lookup(() => stationName(where.System, market));
            }
            if (administrator) summary["administrator"] = true;
            if (pilotEditor && editable) summary["pilotEditor"] = true;
            return summary;
        }
        finally { Logout(token); }
    }

    /// <summary>The current system address and, when docked, the market id of the current ship (null without a native save).</summary>
    private static (ulong System, ulong? Market)? Place(AccountState account)
    {
        var save = account.NativeSave;
        if (save is null || save.Snapshot.Vessels.FirstOrDefault(vessel => vessel.Id == save.Snapshot.CurrentVesselId) is not { } vessel) return null;
        return (save.Profile.CurrentSystem & SummarySystemMask, vessel.MarketLocation is { Departing: false } market ? market.MarketId : null);
    }

    private static string? Lookup(Func<string?> read)
    {
        try { return FirstText(read()); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    internal static JsonObject Summary(AccountState account, Func<ulong, string?>? systemName, Func<ulong, ulong, string?>? stationName)
    {
        var save = account.NativeSave;
        var commander = FirstText(account.Commander.Name, save?.Profile.Name, account.DisplayName) ?? "CMDR";
        JsonObject? ship = null, location = null;
        if (save is not null && save.Snapshot.Vessels.FirstOrDefault(vessel => vessel.Id == save.Snapshot.CurrentVesselId) is { } vessel)
        {
            save.ShipLabels.TryGetValue(vessel.Id, out var label);
            ship = new JsonObject { ["type"] = ShipType(vessel.Name), ["name"] = FirstText(label?.Name), ["ident"] = FirstText(label?.Ident) };
            var system = save.Profile.CurrentSystem & SummarySystemMask;
            var docked = vessel.MarketLocation is { Departing: false };
            var systemText = save.SystemMetadata is { } metadata && (metadata.Address & SummarySystemMask) == system ? FirstText(metadata.Name) : null;
            if (systemText is null && systemName is not null) systemText = Lookup(() => systemName(system));
            var station = docked && stationName is not null ? Lookup(() => stationName(system, vessel.MarketLocation!.MarketId)) : null;
            location = new JsonObject { ["system"] = systemText, ["station"] = station, ["docked"] = docked };
        }
        else if (account.Commander.Ships.FirstOrDefault(value => value.Active) is { } active)
            ship = new JsonObject { ["type"] = ShipType(active.ShipType), ["name"] = FirstText(active.Name), ["ident"] = FirstText(active.Ident) };
        return new JsonObject
        {
            ["schema"] = 1, ["accountId"] = account.Id, ["commander"] = commander,
            ["credits"] = save?.Snapshot.Credits ?? account.Commander.Credits, ["ship"] = ship, ["location"] = location
        };
    }

    /// <summary>Native type names (Krait_MkII, Federation_Corvette) shown with spaces.</summary>
    private static string ShipType(string name) => string.IsNullOrWhiteSpace(name) ? "?" : name.Replace('_', ' ').Trim();

    private static string? FirstText(params string?[] values)
        => values.Select(value => value?.Trim()).FirstOrDefault(value => !string.IsNullOrEmpty(value) && value.Length <= 128 && !value.Any(char.IsControl));
}
