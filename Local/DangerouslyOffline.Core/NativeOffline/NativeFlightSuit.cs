using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>Base flight clothing and its selected humanoid vessel. Both must be in the first savegame,
/// before the client can request vessel/disembark. The manifest contains no weapon, upgrade or paid cosmetic.</summary>
internal static class NativeFlightSuit
{
    internal const ulong Slot = 4_293_000_000;
    internal const uint Item = 128937264;

    internal static bool NeedsStarter(AccountState account)
    {
        if (account.NativeSave is not { OnFoot: null } save ||
            save.Snapshot.Vessels.Any(ship => ship.Id == Slot)) return false;
        var held = account.NativeProfile.OnFoot;
        return held is null || (held.CurrentLoadout is null && held.Loadouts.Count == 0 &&
            held.Suits.ValueKind == JsonValueKind.Array && held.Suits.GetArrayLength() == 0 &&
            held.WeaponRack.ValueKind == JsonValueKind.Array && held.WeaponRack.GetArrayLength() == 0);
    }

    internal static void Issue(AccountState account)
    {
        if (!NeedsStarter(account)) return;
        var save = account.NativeSave!;
        var ship = NativeStationModel.CurrentShip(save);
        var vessel = NativeVesselServices.Suit(save, Slot, ship.Location, ship.MarketLocation is null ? 0u : 1u);
        // Stored loadouts are templates. ComposeOnFoot resolves the current ship, owner and live location.
        vessel["owner"] = 0;
        vessel["humanoid"]!["forceLoadAtSpawnPoint"] = true;
        var slots = new JsonObject();
        foreach (var (slot, value) in vessel["modules"]!.AsObject())
        {
            slots[slot] = value is JsonObject item && item["id"] is JsonValue id
                ? new JsonObject { ["name"] = item["name"]!.DeepClone(), ["id"] = id.GetValue<uint>().ToString(CultureInfo.InvariantCulture), ["cosmetics"] = true }
                : new JsonObject();
        }

        // The inventory and vessel have different wire shapes, but share their module UIDs.
        var fixedSlots = new JsonObject();
        foreach (var (slot, row) in vessel["fixedModules"]!.AsObject())
        {
            var part = row!["module"]!.DeepClone().AsObject();
            part.Remove("excess");
            part.Remove("modules");
            part["slots"] = new JsonObject();
            part["slotsConfig"] = new JsonObject();
            part["usedUniqueIds"] = new JsonArray(part["uid"]!.DeepClone());
            part["modifications"] = new JsonObject { ["slots"] = null };
            if (slot == "Backpack")
            {
                // Inventory-only limits. All eleven reference saves with the base suit have these fields.
                part["itemCapacity"] = 5;
                part["componentCapacity"] = 10;
                part["dataCapacity"] = 10;
                part["consumableStackLimitMultiplier"] = 1;
                part["ammoCapacityMultiplier"] = 1;
                part["specificMultipliers"] = new JsonObject
                {
                    ["128951162"] = 0, ["128951161"] = 0, ["128951163"] = 0, ["128961251"] = 0
                };
            }
            fixedSlots[slot] = part;
        }
        var suit = new JsonObject
        {
            ["id"] = Item, ["name"] = "FlightSuit", ["uid"] = vessel["uid"]!.DeepClone(),
            ["value"] = 1000, ["free"] = false, ["health"] = vessel["health"]!.DeepClone(),
            ["on"] = true, ["priority"] = 1, ["slots"] = slots, ["slotsConfig"] = new JsonObject(),
            ["usedUniqueIds"] = new JsonArray(), ["class"] = 1, ["modifications"] = new JsonObject { ["slots"] = null },
            ["fixedSlots"] = fixedSlots, ["alive"] = null, ["avatarXML"] = new JsonObject { ["male"] = "", ["female"] = "" }
        };
        var equipment = NativeProfileImport.ValidateOnFoot(new JsonArray(suit), [], NativeOnFootLocker.Locker(account), [vessel], Slot);
        if (account.NativeProfile.OnFoot is not { } held) account.NativeProfile.OnFoot = equipment;
        else
        {
            // A previously earned locker, backpack, outstanding grants and transfer replay keys stay intact.
            held.Suits = equipment.Suits;
            held.Loadouts = equipment.Loadouts;
            held.CurrentLoadout = equipment.CurrentLoadout;
        }
    }
}
