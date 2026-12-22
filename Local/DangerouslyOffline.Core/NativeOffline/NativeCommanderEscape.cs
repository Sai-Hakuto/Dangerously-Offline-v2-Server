using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

public sealed record NativeEscapeReceipt(uint ShipId,ulong Address,ulong? MarketId,uint? LoadoutId,long Unix) : StateRecord;

/// <summary>
/// PUT commander/escape?cmdrId=&lt;id&gt;&amp;marketId=&lt;id|Invalid&gt; (no body): the on-foot escape pod ("Board Escape Pod" / "Start Escape",
/// EscapePodComponent, HumanoidHUD_Interaction_EscapePod_*).
/// <para>EVIDENCE (client 334925 loc text, every language): the pod "Takes you to your last visited safe location", "Removes all unregistered
/// organic data" and "Leaves your active ship at its current location".</para>
/// <para>EVIDENCE (static RE, see docs note commander-escape.md): the request is built in 1AF96B0 (url "2.0/elite/commander/escape", method 3 = PUT);
/// EscapePodComponent::TriggerEscape 1B19D40 sends it through 341F750, which appends "&amp;marketId=" + an id from the component (or "Invalid" for -1)
/// to the shared "cmdrId=" query (33FDA40); no body. EscapePodComponent::ContainedAdvance 1B035F0, on the "Escape_Local" animation event, waits for
/// completion (9A3250, which retries 5xx: the live three 501s), and when the reply is not a success (9B5480 false) disconnects with reason
/// "EscapeRequest" (the live Disconnect type=5 status=501). On success it parses the body (9A8DC0) only to release it, so the reply is 200 {}.
/// TEST 337574 requested GET commander/resurrect eight seconds after a successful escape. Keep a short-lived receipt for that exchange.</para>
/// <para>POLICY (smallest faithful state change): the local save cannot render a commander on foot at a market other than the ship's except
/// after a taxi ride (NativeOnFoot.MarketId), so the "last visited safe location" is the current ship: the commander is put back aboard it (on-foot
/// state ended, a boarded taxi ride ended, piloting the ship, location = the ship's, a long-range ride reunited with the ship's system). The ship
/// itself, its cargo, vouchers, the backpack and the rest of the save are unchanged; no death is recorded and nothing is rebought. The common case
/// (on foot at the station or carrier the ship is docked at) is exactly the official result. Unsold organic data (the active sample and the analysed,
/// unsold records) is cleared (EVIDENCE: loc text). The client's marketId is logged, not used.</para>
/// <para>Never refused for local state: any non-2xx ends the session (the live disconnect). Only another commander (401) and a wrong verb (405)
/// fail; a dead commander, no current ship, a save the validation refuses and a retry are answered 200 {} without a change.</para>
/// </summary>
internal static class NativeCommanderEscape
{
    internal const string Path="/2.0/elite/commander/escape";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        HyperspaceDestinationResolver? resolveDestination=null,NativeOrganicsTable? organics=null)
    {
        if(path!=Path)return null;
        NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
        // The builder sends no body; one that arrives anyway is logged, not refused (a 4xx would disconnect the client).
        var market=query.GetValueOrDefault("marketId");
        if(account.NativeSave is null)return Done("no-save",market,null,body.Length);
        if(account.NativeCombat.Death is not null)return Done("dead",market,null,body.Length);
        // EVIDENCE (loc text): the escape removes the unregistered organic data. Idempotent (a retry finds nothing left). Never throws.
        var organicLost=NativeOrganicServices.Died(account,organics);
        // Any non-2xx disconnects the client: a broken save or destination lookup is answered 200 {} without a change, never thrown.
        try
        {
            var save=NativeStationModel.Current(account);
            if(save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId&&vessel.ParentShipId is null) is not {} ship)
                return Done("no-current-ship",market,null,body.Length,organicLost);
            var candidate=NativeLaunchbay.Pilot(save,null) with
            {
                OnFoot=null,TaxiBooking=save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking,
                Snapshot=save.Snapshot with{Location=ship.Location}
            };
            candidate=NativeTaxiServices.Reunite(account,candidate,resolveDestination);
            var unchanged=save.OnFoot is null&&ReferenceEquals(candidate.TaxiBooking,save.TaxiBooking)&&candidate.Snapshot.Location==save.Snapshot.Location
                &&candidate.Profile.CurrentSystem==save.Profile.CurrentSystem&&ReferenceEquals(NativeLaunchbay.Pilot(save,null),save);
            if(unchanged)return Done("aboard",market,ship,body.Length,organicLost);
            NativeStationModel.Commit(account,candidate);
            account.NativeCombat.EscapeReceipt=new(ship.Id,ship.Location.Address,ship.MarketLocation?.MarketId,
                save.OnFoot?.LoadoutId is >0 and <=uint.MaxValue?(uint)save.OnFoot.LoadoutId:null,OfflineGameData.UnixNow());
            return Done("rejoined",market,ship,body.Length,organicLost);
        }
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or OverflowException
            or System.IO.IOException or System.Text.Json.JsonException)
        {return Done("refused:"+error.GetType().Name,market,null,body.Length,organicLost,"warning");}
    }

    private static NativeDataReply Done(string outcome,string? market,NativeShipSnapshot? ship,int bodyBytes,long organicLost=0,string level="info")
    {
        OfflineDiagnostics.Current?.Write(level,"business.commander","commander.escape","commander/escape answered.",
            new Dictionary<string,string?>
            {
                ["outcome"]=outcome,["marketId"]=market,
                ["shipMarket"]=ship?.MarketLocation?.MarketId.ToString(CultureInfo.InvariantCulture),
                ["organicValueLost"]=organicLost.ToString(CultureInfo.InvariantCulture),
                ["bodyBytes"]=bodyBytes.ToString(CultureInfo.InvariantCulture)
            });
        return new(200,"{}");
    }
}
