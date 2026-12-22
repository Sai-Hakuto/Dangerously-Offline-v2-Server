using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Re-anchors the station frames a save holds to the body index the server knows for the station under the systemKey it serves now.
/// EVIDENCE (live 2026-11-19): a frame address is (body &lt;&lt; 55) | system, and a station's body index belongs to the client's body tree, which the
/// client generates from the system's key. When the served key of a system changes (fallback pair -> official or client-pack key,
/// <see cref="NativeSystemKeys.MigrateSave"/>), a ship docked there keeps the old tree's index; the client then looks for the station on a body where
/// it no longer is, never logs EnteringLocation and times out after about 130 s (WaitForLocationReadyActivity-timeout). Jameson Memorial
/// (Shinrarta Dezhra): saved 63 (fallback tree), served 69 (official tree); rewriting 63 to 69 made the login work at once.
/// <para>Rewritten: every vessel's location while its marketLocation is set, its lastLocation while lastMarketLocation is set, the snapshot (commander)
/// location while it is the current vessel's frame, and the on-foot market frame. Only the body bits change; system bits, position, rotation and
/// the frame flag stay. The station's frame body comes from the caller (OfflineGameData.KnownStationFrame: the served surface placement's body,
/// else the station's own index the client reported under the served key generation); null is unknown and leaves the frame unchanged (no guess,
/// never the parent body). Fleet carriers and the host's colonisation markets are skipped (their frames follow the server's own records).</para>
/// </summary>
internal static class NativeStationBodies
{
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int BodyShift=55;
    private const uint MaximumBody=511;

    /// <summary>Login form: the served key generation decides whether the server's station facts describe the tree the client will generate.</summary>
    internal static int Reanchor(AccountState account,Func<ulong,ulong,uint?> stationFrame)=>Reanchor(account,stationFrame,ServedTree);

    /// <summary>
    /// Rewrites the stale station frames of <paramref name="account"/>'s save (see the type). <paramref name="stationFrame"/>(system, market): the
    /// station's frame body under the key the server serves, or null when unknown. <paramref name="treeMatches"/>(save, system): true when the key the
    /// client will generate <c>system</c> with is the key those facts were learned under. Returns the number of frames rewritten (0: the save is
    /// unchanged); each rewrite logs <c>save.station-body.reanchored</c> once, an unknown station <c>save.station-body.unknown</c> (debug).
    /// </summary>
    internal static int Reanchor(AccountState account,Func<ulong,ulong,uint?> stationFrame,Func<NativeCommanderSave,ulong,bool> treeMatches)
    {
        if(account.NativeSave is not {} save)return 0;
        var answers=new Dictionary<(ulong System,ulong Market),uint?>();
        var fixes=0;
        uint? Frame(ulong system,ulong market)
        {
            if(answers.TryGetValue((system,market),out var known))return known;
            uint? body=null;string? reason=null;
            if(!treeMatches(save,system))reason="key-generation";
            else
            {
                try{body=stationFrame(system,market);}
                catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    OfflineDiagnostics.Current?.Write("warning","data.authority","save.station-body.unreadable",
                        "The station's frame body could not be read; the saved frame is kept.",Fields(system,market),error);
                }
                if(body is >MaximumBody)body=null;
                if(body is null)reason??="unknown";
            }
            if(reason is not null)
            {
                var fields=Fields(system,market);fields["reason"]=reason;
                OfflineDiagnostics.Current?.Write("debug","data.authority","save.station-body.unknown",
                    "The station's frame body under the served key is not known; the saved frame is kept.",fields);
            }
            answers[(system,market)]=body;
            return body;
        }
        NativeLocationStringValue Move(NativeLocationStringValue frame,ulong market,string member)
        {
            if(market==0||ServerFramed(market))return frame;
            var system=frame.Address&SystemMask;
            if(system==0||Frame(system,market) is not {} body)return frame;
            var from=(uint)(frame.Address>>BodyShift);
            if(from==body)return frame;
            var fields=Fields(system,market);
            fields["member"]=member;fields["from"]=from.ToString(CultureInfo.InvariantCulture);fields["to"]=body.ToString(CultureInfo.InvariantCulture);
            fields["label"]="EVIDENCE";
            OfflineDiagnostics.Current?.Write("info","data.authority","save.station-body.reanchored",
                "A saved station frame named another body than the station's body under the served systemKey; it now names the station's body.",fields);
            fixes++;
            return frame with{Address=system|((ulong)body<<BodyShift)};
        }

        var snapshot=save.Snapshot;
        var current=snapshot.Vessels.FirstOrDefault(ship=>ship.Id==snapshot.CurrentVesselId);
        var location=snapshot.Location;
        var vessels=snapshot.Vessels.Select(ship=>
        {
            var moved=ship;
            if(ship.MarketLocation is {} market)
            {
                var frame=Move(ship.Location,market.MarketId,"location");
                // The commander is in the current vessel's frame (aboard, docked): the snapshot location follows it, its own pose kept.
                if(frame!=ship.Location&&ship.Id==current?.Id&&location.Address==ship.Location.Address)location=location with{Address=frame.Address};
                moved=moved with{Location=frame};
            }
            if(ship.LastMarketLocation is {} last&&ship.LastLocation is {} lastFrame)moved=moved with{LastLocation=Move(lastFrame,last.MarketId,"lastLocation")};
            return moved;
        }).ToArray();
        var onFoot=save.OnFoot;
        if(onFoot is {MarketId:{} footMarket,MarketFrame:{} footFrame})
        {
            var frame=Move(footFrame,footMarket,"onFootFrame");
            if(frame!=footFrame)
            {
                if(location.Address==footFrame.Address)location=location with{Address=frame.Address};
                onFoot=onFoot with{MarketFrame=frame};
            }
        }
        if(fixes==0)return 0;
        account.NativeSave=save with{Snapshot=snapshot with{Location=location,Vessels=vessels},OnFoot=onFoot};
        return fixes;
    }

    /// <summary>
    /// True when the key the client generates <paramref name="system"/> with is the key the server serves it with now (the generation its station
    /// facts and placements are keyed to, <see cref="NativeSystemKeys.KeyState(ulong)"/>): the save's key for the current system, the kept ship key
    /// for its system, else the table's key (sent on arrival). An imported key the table does not hold, or a saved valid key kept against a pack
    /// key, names another tree: no rewrite.
    /// </summary>
    internal static bool ServedTree(NativeCommanderSave save,ulong system)
    {
        var key=system==save.Profile.CurrentSystem?save.Profile.CurrentSystemKey:save.ShipSystemKey is {} pin&&pin.System==system?pin.Key:null;
        return key is null||NativeSystemKeys.Generation(system,system,key)==NativeSystemKeys.KeyState(system).Generation;
    }

    /// <summary>Fleet carriers (real, NPC and owned bands) and the host's colonisation markets: their frames follow the server's own records.</summary>
    internal static bool ServerFramed(ulong market)
        =>market is >=NativeColonies.ClientCarrierMarketMin and <NativeCarrierVendor.OwnedMarketLimit||NativeColonies.IsColonyMarket(market);

    private static Dictionary<string,string?> Fields(ulong system,ulong market)
        =>new(){["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture)};
}
