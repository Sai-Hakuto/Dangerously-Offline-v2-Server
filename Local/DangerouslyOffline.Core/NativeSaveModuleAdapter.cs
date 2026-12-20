using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

// The savegame upload split across the replaceable business module: the host packs a request, the module evaluates
// it on a throw-away account, the host commits the answer. The host trusts nothing the module returns: it restores
// what only the host owns and proves that nothing but uploadable runtime state differs.
public static class NativeSaveModuleAdapter
{
    private const int ProtocolVersion = 1;
    private const int MostCommanderIdLength = 128, MostSaveLength = 4 * 1024 * 1024, MostBodyBytes = 1024 * 1024, MostPayloadLength = 65_536;

    private static JsonTypeInfo<NativeCommanderSave> SaveShape => (JsonTypeInfo<NativeCommanderSave>)Wire.Json.GetTypeInfo(typeof(NativeCommanderSave));

    private static string Stored(NativeCommanderSave save) => JsonSerializer.Serialize(save, SaveShape);

    private static string ErrorPayload(string text) => new JsonObject { ["error"] = text }.ToJsonString(Wire.Json);

    public static NativeSaveModuleReply Evaluate(NativeSaveModuleRequest request)
    {
        var clamps = new NativeSavegameUpload.StateClamps();
        try
        {
            // No null guards on purpose: a request without its texts is a module failure of the runtime's own kind
            // (docs/contracts/readbusiness/SaveServices.md pins that), not a contract refusal.
            if (request.Protocol != ProtocolVersion || request.NativeUserId == 0
                || request.CommanderId.Length is < 1 or > MostCommanderIdLength || request.Revision < 0
                || request.SaveJson.Length is < 1 or > MostSaveLength || request.Body.Length > MostBodyBytes)
                throw new InvalidDataException("Invalid detached native save request.");
            var save = JsonSerializer.Deserialize(request.SaveJson, SaveShape) ?? throw new InvalidDataException("Missing detached native save.");

            // The module owns no state: everything happens on an account that exists only for this call.
            var account = new AccountState
            {
                NativeUserId = request.NativeUserId, NativeSave = save,
                Commander = new CommanderState { Id = request.CommanderId, Revision = request.Revision }
            };
            account.Commander = save.CreateInventory(account, request.Revision);

            NativeDataReply accepted;
            try
            {
                accepted = NativeSavegameUpload.Handle(account, request.Selected, request.Body, request.DockingMarkets, clamps);
            }
            catch (Exception malformed) when (malformed is InvalidDataException or JsonException)
            {
                var text = "Native save upload is malformed: " + malformed.Message;
                var category = malformed is JsonException ? typeof(JsonException).FullName : typeof(InvalidDataException).FullName;
                return new NativeSaveModuleReply(ProtocolVersion, 400, ErrorPayload(text), null, typeof(NativeDataException).FullName, text, malformed.ToString(), clamps.Notes())
                {
                    UploadErrorCategory = category
                };
            }
            var after = account.NativeSave!.ExportCurrent(account);
            return new NativeSaveModuleReply(ProtocolVersion, accepted.Status, accepted.Payload, Stored(after), null, null, null, clamps.Notes());
        }
        catch (NativeDataException refusal)
        {
            return new NativeSaveModuleReply(ProtocolVersion, refusal.Status, ErrorPayload(refusal.Message), null, refusal.GetType().FullName, refusal.Message,
                refusal.ToString(), clamps.Notes());
        }
    }

    internal static NativeSaveModuleRequest Request(AccountState account, bool selected, byte[] body, IReadOnlyCollection<ulong>? dockingAuthority = null)
    {
        if (!selected) throw new NativeDataException(409, "Select a private commander before saving.");
        if (account.NativeSave is not { } save) throw new NativeDataException(409, "Native save is not initialized.");
        ulong[]? markets = null;
        if (dockingAuthority is not null)
        {
            markets = new ulong[dockingAuthority.Count];
            var next = 0;
            foreach (var market in dockingAuthority) markets[next++] = market;
        }
        return new NativeSaveModuleRequest(ProtocolVersion, account.NativeUserId, account.Commander.Id, account.Commander.Revision, selected,
            Stored(save.ExportCurrent(account)), body, markets);
    }

    internal static NativeDataReply CommitForDispatch(AccountState account,NativeSaveModuleReply reply,IReadOnlyCollection<ulong>? dockingAuthority=null)
    {
        if(reply.UploadErrorCategory is null)return Commit(account,reply,dockingAuthority);
        if(reply.Status!=400||reply.ErrorType!=typeof(NativeDataException).FullName||string.IsNullOrEmpty(reply.Error)
            ||(reply.UploadErrorCategory!=typeof(InvalidDataException).FullName&&reply.UploadErrorCategory!=typeof(JsonException).FullName))
            throw new InvalidDataException("Invalid malformed upload diagnostic.");
        _=Commit(account,reply,dockingAuthority); // validate the rejected envelope before translating it
        throw new NativeDataException(400,reply.Error);
    }

    internal static NativeDataReply Commit(AccountState account, NativeSaveModuleReply reply, IReadOnlyCollection<ulong>? dockingAuthority = null)
    {
        if (reply is not { Protocol: ProtocolVersion, Status: >= 200 and <= 599, Payload.Length: <= MostPayloadLength })
            throw new InvalidDataException("Invalid native save module reply contract.");
        var answer = new NativeDataReply(reply.Status, reply.Payload);
        if (reply.Status >= 400)
        {
            if (reply.SaveJson is not null) throw new InvalidDataException("A rejected save returned a candidate.");
            return answer;
        }
        if (reply.Status != 200 || reply.ErrorType is not null || reply.SaveJson is not { Length: >= 1 and <= MostSaveLength })
            throw new InvalidDataException("Missing successful native save candidate.");

        var before = account.NativeSave!.ExportCurrent(account);
        var candidate = JsonSerializer.Deserialize(reply.SaveJson, SaveShape) ?? throw new InvalidDataException("Missing native save candidate.");

        // What only the host may change is taken from the host's own save, whatever the module sent.
        candidate = candidate with
        {
            StorageSlotHighWater = before.StorageSlotHighWater, VesselIdHighWater = before.VesselIdHighWater, AvatarUpdatedMs = before.AvatarUpdatedMs,
            AvatarSlots = before.AvatarSlots, ActiveAvatarSlot = before.ActiveAvatarSlot,
            MercCoins = before.MercCoins, MercCoinWeek = before.MercCoinWeek, LaunchBays = before.LaunchBays, OnFoot = before.OnFoot, TaxiBooking = before.TaxiBooking,
            ShipSystemKey = before.ShipSystemKey, ShipTransits = before.ShipTransits, Inbox = before.Inbox, Impounds = before.Impounds,
            ModHullSlots = before.ModHullSlots
        };
        candidate = NativeModuleEngineering.Restore(before, candidate);

        if (!JsonNode.DeepEquals(Guarded(before), Guarded(candidate)))
            throw new InvalidDataException("The native save module changed protected inventory or world fields.");

        // After the comparison both saves hold the same vessels in the same order.
        for (var position = 0; position < candidate.Snapshot.Vessels.Count; position++)
        {
            var was = before.Snapshot.Vessels[position];
            var now = candidate.Snapshot.Vessels[position];
            if (now.MarketLocation is { } market && market.MarketId != was.MarketLocation?.MarketId
                && (now.Id != before.Snapshot.CurrentVesselId || dockingAuthority is null || !dockingAuthority.Contains(market.MarketId)))
                throw new InvalidDataException("The native save module invented a market location.");
            var kept = now.LastLocation == was.LastLocation && now.LastMarketLocation == was.LastMarketLocation;
            var shifted = now.LastLocation == was.Location && now.LastMarketLocation == was.MarketLocation;
            if (!kept && !shifted) throw new InvalidDataException("The native save module changed a previous location pair inconsistently.");
        }

        if (string.Equals(Stored(before), Stored(candidate), StringComparison.Ordinal)) return answer;
        var revision = account.Commander.Revision;
        if (revision == long.MaxValue) throw new NativeDataException(409, "Native inventory revision exhausted.");
        var inventory = candidate.CreateInventory(account, revision + 1);
        candidate.ValidateCurrent(new AccountState { NativeUserId = account.NativeUserId, NativeSave = candidate, Commander = inventory });
        account.NativeSave = candidate;
        account.Commander = inventory;
        return answer;
    }

    private static readonly string[] OpenProfile = ["vehicleDistanceTravelled", "startupState", "atrLevel", "markedWanted", "gender"];
    private static readonly string[] OpenVessel =
    [
        "cockpitBreached", "oxygenRemainingMilliseconds", "radarRangeSelection", "weaponMode", "health", "location", "lastLocation",
        "marketLocation", "lastMarketLocation", "firegroups", "capacitors"
    ];
    private static readonly string[] OpenFuel = ["level", "reserveLevel"];
    private static readonly string[] OpenModule = ["uid", "healthMillion", "on", "priority", "boost", "damageOverride", "ammo"];

    private static void Open(JsonNode? node, string[] members)
    {
        if (node is not JsonObject target) return;
        foreach (var member in members) target.Remove(member);
    }

    // The stored form of a save without the members an upload may change. Two saves with equal views differ only
    // in runtime state; everything left in the view is out of a module's reach.
    private static JsonNode? Guarded(NativeCommanderSave save)
    {
        var tree = JsonSerializer.SerializeToNode(save, SaveShape);
        if (tree is not JsonObject root) return tree;
        root.Remove("uploadState");
        Open(root["profile"], OpenProfile);
        if (root["snapshot"] is not JsonObject snapshot) return root;
        snapshot.Remove("location");
        if (snapshot["vessels"] is not JsonArray vessels) return root;
        foreach (var vessel in vessels)
        {
            if (vessel is not JsonObject ship) continue;
            Open(ship, OpenVessel);
            Open(ship["fuel"], OpenFuel);
            foreach (var list in (string[])["modules", "fixedModules"])
            {
                if (ship[list] is not JsonArray slots) continue;
                foreach (var slot in slots) Open(slot?["module"], OpenModule);
            }
        }
        return root;
    }
}
