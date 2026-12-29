using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// A surface location is local to a rotating body. The pilot's vessel is a wire-level choice.
/// The persistent fleet and the save-upload contract continue to use the mother ship.
/// </summary>
internal static class NativeSurfaceResume
{
    private const ulong SystemMask = (1UL << 55) - 1;

    internal static bool Valid(NativeLocationStringValue frame) =>
        frame.FrameFlag && (frame.Address >> 55) != 0 && (frame.Address & SystemMask) != 0 &&
        frame.Position != default &&
        double.IsFinite(frame.Position.X) && double.IsFinite(frame.Position.Y) && double.IsFinite(frame.Position.Z) &&
        double.IsFinite(frame.RotationVector.X) && double.IsFinite(frame.RotationVector.Y) && double.IsFinite(frame.RotationVector.Z);

    internal static bool Rover(NativeLaunchbayEntry entry) =>
        entry.Template is "testbuggy" or "combat_multicrew_srv_01" or NativeLaunchbay.Rhino;

    /// <summary>
    /// A body-fixed frame the commander, suit or rover can resume at: valid, in the current system, the commander alive and not riding a taxi,
    /// the current ship alive, undocked and on the same body. POLICY (docs/v2/LOGIN-RESUME-1220.md, case c): only the ship's body is compared, not
    /// its own frame kind or position: a ship dismissed or flying above the body (no capture of a dismissal) still lets the walker resume, because
    /// the walker's own body-fixed frame is what keeps the commander on the ground. A frame on another body than the ship's stays stale.
    /// </summary>
    internal static bool Matches(NativeCommanderSave save,NativeLocationStringValue frame)
    {
        if(!Valid(frame) || !save.Snapshot.Alive || save.TaxiBooking is {Boarded:true} ||
           (frame.Address & SystemMask)!=save.Profile.CurrentSystem) return false;
        var ship=save.Snapshot.Vessels.FirstOrDefault(v=>v.Id==save.Snapshot.CurrentVesselId);
        return ship is {Alive:true,MarketLocation:null} && ship.Location.Address==frame.Address;
    }

    /// <summary>
    /// The docked resume (docs/v2/LOGIN-RESUME-1220.md, cases d, e and the settlement pad): the commander left the ship docked at
    /// <see cref="NativeOnFoot.DockedMarket"/> and is still beside it. Null (the login serves the commander aboard) unless the commander is alive,
    /// on foot without a taxi or surface marker, not riding, the current ship alive and still docked (not departing) at that market in the current
    /// system, and the worn suit is a renderable loadout. A cut, destroyed or left market fails the check and the commander loads aboard (never
    /// stranded). At a fleet carrier the commander also loads aboard (<see cref="Boards"/>).
    /// </summary>
    internal static NativeShipSnapshot? Docked(AccountState account,NativeCommanderSave save)
        =>save.OnFoot?.DockedMarket is {} market&&NativeColonies.IsCarrierMarket(market)?null:Beside(account,save);

    /// <summary>
    /// OWNER RULE (2026-12-28): a session that ended on foot anywhere but at a station or settlement loads in the commander's own vehicle: on open
    /// ground the SRV they stepped out of (<see cref="ActiveRover"/>), else the ship; on a fleet carrier the ship docked there. True when such a
    /// walk is what the save holds. A taxi passenger on a carrier without the ship has no vehicle there and stays on foot.
    /// </summary>
    internal static bool Boards(AccountState account,NativeCommanderSave save)=>
        save.OnFoot is {MarketId:null} foot&&(foot.DockedMarket is {} market
            ?NativeColonies.IsCarrierMarket(market)&&Beside(account,save) is not null
            :foot.SettlementMarket is null&&OnSurface(account,save));

    private static NativeShipSnapshot? Beside(AccountState account,NativeCommanderSave save)
    {
        if(save.OnFoot is not {MarketId:null,SurfaceFrame:null,DockedMarket:{} market} foot || !save.Snapshot.Alive || save.TaxiBooking is {Boarded:true})return null;
        var ship=save.Snapshot.Vessels.FirstOrDefault(v=>v.Id==save.Snapshot.CurrentVesselId);
        if(ship is not {Alive:true,ParentShipId:null,MarketLocation:{Departing:false} docked} || docked.MarketId!=market ||
           (ship.Location.Address & SystemMask)!=save.Profile.CurrentSystem)return null;
        return SuitRendered(account,save,foot.LoadoutId)?ship:null;
    }

    /// <summary>
    /// The one "renderable suit" predicate of every login resume (surface, docked, taxi; NativeTaxiServices.EndRides keeps a marker only when it
    /// holds). It mirrors NativeProfileImport.ComposeOnFoot, which emits the worn loadout as a humanoid vessel of the login document: the composed
    /// outfit (<see cref="NativeOnFootLocker.Equipment"/>) holds a humanoid loadout with that id, and no ship or launch-bay vehicle already uses
    /// the id (ComposeOnFoot skips such a loadout). Otherwise the document serves the commander aboard and the marker must end with the login
    /// (HISTORY in EndRides: a kept marker under an aboard document refused the navigator as "not aboard").
    /// </summary>
    internal static bool SuitRendered(AccountState account,NativeCommanderSave save,ulong loadoutId) =>
        NativeOnFootLocker.Equipment(account) is {} outfit &&
        outfit.Loadouts.Any(item=>item.ValueKind==JsonValueKind.Object && item.TryGetProperty("id",out var id) && id.TryGetUInt64(out var value) &&
            value==loadoutId && item.TryGetProperty("type",out var type) && type.ValueKind==JsonValueKind.String && type.GetString()=="humanoid") &&
        !save.Snapshot.Vessels.Any(ship=>ship.Id==loadoutId) &&
        !save.LaunchBays.Values.Any(bay=>bay.Any(entry=>entry.VehicleId==loadoutId));

    /// <summary>
    /// EVIDENCE (official logins on foot at a docked market: full-20261031-044401 161818, full-20261031-083058 9543, full-20261108-114451 2698
    /// and 228614, full-20261209-201817 357): the suit is the current vessel and the ship its parent, docked true, currentMarket the market,
    /// commander location the market's ua; every suit stands at the market (type market, empty pads) with lastMarketId, forceLoadAtSpawnPoint
    /// true and the environment of the last upload (1 hangar, 2 concourse). POLICY: currentMarket is a number, as the taxi resume serves it.
    /// </summary>
    private static string ComposeDocked(string document,NativeCommanderSave save,NativeShipSnapshot ship)
    {
        var foot=save.OnFoot!;
        var root=JsonNode.Parse(document)!.AsObject();
        var commander=root["commander"]!.AsObject();
        var vessels=root["vessels"]!.AsArray();
        var suits=vessels.OfType<JsonObject>().Where(v=>v["type"]?.GetValue<string>()=="humanoid").ToArray();
        // Defensive only: SuitRendered (checked by Docked) guarantees the worn loadout is a humanoid vessel here.
        if(!suits.Any(v=>v["id"]!.GetValue<ulong>()==foot.LoadoutId))return document;
        var market=ship.MarketLocation!.MarketId;
        var place=NativeCombatServices.Location(save,ship.Location,new(market),false);
        foreach(var suit in suits)
        {
            suit["location"]=place.DeepClone();
            suit["lastMarketId"]=market;
            suit["lastSystemAddress"]=save.Profile.CurrentSystem;
            if(suit["humanoid"] is JsonObject humanoid)
            {
                humanoid["environmentType"]=foot.Environment??1;
                humanoid["forceLoadAtSpawnPoint"]=true;
            }
        }
        commander["currentLoadout"]=foot.LoadoutId;
        commander["currentVesselId"]=foot.LoadoutId;
        commander["parentVesselId"]=ship.Id;
        commander["location"]=NativeLocationStringCodec.Format(ship.Location);
        commander["currentMarket"]=market;
        commander["docked"]=true;
        return root.ToJsonString(Wire.Json);
    }

    internal static NativeLaunchbayEntry? ActiveRover(NativeCommanderSave save) =>
        NativeLaunchbay.Entries(save,save.Snapshot.CurrentVesselId).FirstOrDefault(entry=>
            entry is {Deployed:true,PlayerControlled:true,SurfaceFrame:{} frame} &&
            Rover(entry) && Matches(save,frame) && NativeLaunchbay.Find(entry.Template,entry.Variant)!=null);

    /// <summary>The commander resumes on foot at their own surface pose: only inside a settlement (<see cref="Boards"/> has the open ground).</summary>
    internal static bool Walking(AccountState account,NativeCommanderSave save) =>
        save.OnFoot?.SettlementMarket is not null && OnSurface(account,save);

    private static bool OnSurface(AccountState account,NativeCommanderSave save) =>
        save.OnFoot is {MarketId:null,SurfaceFrame:{} frame} foot && Matches(save,frame) &&
        (foot.VesselId==save.Snapshot.CurrentVesselId || ActiveRover(save)?.VehicleId==foot.VesselId) &&
        SuitRendered(account,save,foot.LoadoutId);

    /// <summary>Official surface login full-20261119-221015, responses 157 and 590: the selected suit,
    /// the commander and the other suit loadouts share a UA, independently from the ship. For an SRV
    /// use the vehicle/launch document at its last accepted UA. Never create an owned ship for an SRV.</summary>
    internal static string Compose(string document,NativeCommanderSave save,AccountState account)=>InSpaceNotNearPlanet(Resume(document,save,account),save);

    /// <summary>
    /// commander.nearplanet is served true only with a body-fixed commander location (the last field of the location is 1).
    /// EVIDENCE: in all captured official login documents the two agree, docked, on foot and flying alike. The client itself uploads
    /// nearplanet true on foot aboard a carrier close to a planet (full-20261101-000606 141254 and 152784: carrier market, environment 2
    /// and 1) and false again once aboard the ship, so echoing the last upload served a combination the official server never sends.
    /// The client's load check (334925, 1D1AA80) looks up the planet of the commander's location and offers "Your saved game is at a location
    /// that this game version does not support. Move to a safe location?" when that planet may not be landed on. INFERENCE: nearplanet is the
    /// flag that opens this check (its reader was not traced to the check). A true upload is never invented here, only dropped.
    /// After a taxi ride the pilot stands at <see cref="NativeOnFoot.MarketFrame"/> while the served commander location may still be the ship's,
    /// so that frame decides there; a ride without a captured frame keeps the upload.
    /// </summary>
    private static string InSpaceNotNearPlanet(string document,NativeCommanderSave save)
    {
        var root=JsonNode.Parse(document)!.AsObject();
        if(root["commander"] is not JsonObject commander || commander["nearplanet"] is not JsonValue near || !near.TryGetValue<bool>(out var flagged) || !flagged ||
           commander["location"] is not JsonValue place || !place.TryGetValue<string>(out var text) ||
           !NativeLocationStringCodec.TryParse(text,out var frame))return document;
        if(save.OnFoot is {MarketId:not null} away)
        {
            if(away.MarketFrame is not {} stands)return document;
            frame=stands;
        }
        if(frame.FrameFlag)return document;
        commander["nearplanet"]=false;
        return root.ToJsonString(Wire.Json);
    }

    private static string Resume(string document,NativeCommanderSave save,AccountState account)
    {
        if(Docked(account,save) is {} docked)return ComposeDocked(document,save,docked);
        var walking=Walking(account,save);
        var rover=ActiveRover(save);
        var parent=save.Snapshot.CurrentVesselId;
        // The login document is read once before commander/login ends the marker: both reads place the commander alike.
        if(save.OnFoot!=null && !walking && !Boards(account,save)) return document;
        var aboard=!walking && rover==null;
        // An altitude or proximity to a body is not proof of landing. Only project a real landing
        // recorded by the ship. In particular do not force a flying parent down for a deployed lander.
        if(aboard && !(save.UploadState is {NearPlanet:true} upload &&
            upload.VesselExtras.TryGetValue(parent,out var extra) && extra.ValueKind==JsonValueKind.Object &&
            extra.TryGetProperty("landed",out var landed) && landed.ValueKind==JsonValueKind.True &&
            Matches(save,save.Snapshot.Location))) return document;
        var root=JsonNode.Parse(document)!.AsObject();
        var commander=root["commander"]!.AsObject();
        var vessels=root["vessels"]!.AsArray();
        var ship=vessels.OfType<JsonObject>().First(v=>v["id"]!.GetValue<ulong>()==parent);
        var location=ship["location"]!.AsObject();
        location["system"]=save.Profile.CurrentSystem;
        location["systemName"]=save.SystemMetadata is {} system && system.Address==save.Profile.CurrentSystem ? system.Name : "";
        if(rover?.SurfaceFrame is {} position)
        {
            if(vessels.Any(v=>v?["id"]?.GetValue<ulong>()==rover.VehicleId)) return document;
            var stamp=rover.PurchasedAt??Math.Clamp(account.LastSavegameUploadUnix,0,NativeLaunchbay.MaximumPurchaseTime);
            var vehicle=NativeLaunchbay.VehicleDocument(save,parent,rover,position,stamp);
            if(account.NativeMining?.Hold(rover.VehicleId) is {Count:>0} rows)
                vehicle["cargo"]=new JsonArray(rows.Select(row=>(JsonNode)NativeCargoDocuments.Node(row)).ToArray());
            vessels.Add(vehicle);
        }
        if(walking)
        {
            var foot=save.OnFoot!;
            var frame=foot.SurfaceFrame!.Value;
            var suits=vessels.OfType<JsonObject>().Where(v=>v["type"]?.GetValue<string>()=="humanoid").ToArray();
            if(!suits.Any(v=>v["id"]!.GetValue<ulong>()==foot.LoadoutId)) return document;
            foreach(var suit in suits)
            {
                suit["location"]=NativeLaunchbay.UaPlace(save,frame);
                suit.Remove("lastMarketId");
                suit["lastSystemAddress"]=save.Profile.CurrentSystem;
                if(suit["humanoid"] is JsonObject humanoid)
                {
                    humanoid["environmentType"]=0;
                    humanoid["forceLoadAtSpawnPoint"]=false;
                }
            }
            commander["currentLoadout"]=foot.LoadoutId;
            commander["currentVesselId"]=foot.LoadoutId;
            commander["location"]=NativeLocationStringCodec.Format(frame);
        }
        else if(aboard)
        {
            commander["landed"]=true;
        }
        else
        {
            commander["currentVesselId"]=rover!.VehicleId;
            commander["location"]=NativeLocationStringCodec.Format(rover.SurfaceFrame!.Value);
        }
        commander["parentVesselId"]=parent;
        commander["docked"]=false;
        commander["nearplanet"]=true;
        return root.ToJsonString(Wire.Json);
    }
}
