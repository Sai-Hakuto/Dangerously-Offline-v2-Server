using System.Globalization;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The main tank capacity of a ship follows its fitted tanks: the sum of 2^N t over every <c>Int_FuelTank_SizeN</c>, core and optional
/// (EVIDENCE: 513 of 513 journal Loadouts, 17 of them with extra tanks). The recorded capacity bounds jumps, scooping and refuelling, so a figure
/// that stays behind after outfitting refuses the pilot's next jump.
/// </summary>
internal static partial class NativeFuelTanks
{
    [GeneratedRegex("^int_fueltank_size([0-9])_",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]private static partial Regex Tank();

    /// <summary>The capacity of the fitted tanks in tons; null when no tank is recognised.</summary>
    internal static float? Capacity(IEnumerable<NativeSlotSnapshot> modules)
    {
        var tons=modules.Where(slot=>slot.Module is not null).Select(slot=>Tank().Match(slot.Module!.Name)).Where(match=>match.Success)
            .Sum(match=>1<<int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture));
        return tons>0?tons:null;
    }

    /// <summary>The ship with the capacity of its fitted tanks (the same object when it already agrees). A larger tank comes without fuel; a smaller one holds what fits.</summary>
    internal static NativeShipSnapshot Fit(NativeShipSnapshot ship)=>
        Capacity(ship.Modules) is {} capacity&&capacity!=ship.Fuel.Capacity
            ?ship with{Fuel=ship.Fuel with{Capacity=capacity,Level=Math.Min(ship.Fuel.Level,capacity)}}:ship;

    /// <summary>The save with every ship fitted (the same object when nothing differs).</summary>
    internal static NativeCommanderSave Fit(NativeCommanderSave save)=>
        save.Snapshot.Vessels.All(ship=>ReferenceEquals(Fit(ship),ship))?save
            :save with{Snapshot=save.Snapshot with{Vessels=save.Snapshot.Vessels.Select(Fit).ToArray()}};

    /// <summary>Corrects the ships an earlier version left with the capacity they were bought with. Returns how many; throws on a refused commit.</summary>
    internal static int Repair(AccountState account)
    {
        if(account.NativeSave is not {} held)return 0;
        var stale=held.Snapshot.Vessels.Count(ship=>!ReferenceEquals(Fit(ship),ship));
        if(stale==0)return 0;
        NativeStationModel.Commit(account,NativeStationModel.Current(account));   // every commit fits the tanks
        OfflineDiagnostics.Current?.Write("info","business.shipyard","fuel.capacity.repair","Ships got the fuel capacity of their fitted tanks.",
            new Dictionary<string,string?>{["ships"]=stale.ToString(CultureInfo.InvariantCulture)});
        return stale;
    }
}
