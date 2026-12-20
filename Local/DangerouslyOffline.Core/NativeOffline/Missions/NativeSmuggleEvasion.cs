using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// OWNER REQUEST (2026-11-23): a ship scan may miss the smuggled cargo, so the mission survives it. POLICY throughout; docs/missions/SMUGGLE-SCAN.md 5.
/// <para>Applies to every objective of class PlayerScanned whose action is Fail (today the Smuggle graph and the families built on it). On a miss the RPC85
/// is answered with RPC86 and the mission state unchanged: the answer the server already gives a refused turn-in (EVIDENCE: captured official refused
/// turn-ins keep the mission) and a key of an earlier state. The scan objective then rests for <see cref="QuietSeconds"/> (it is left out of every reply and
/// record map), so the client cannot fire it again at once; a late report inside the window is answered as missed again, without a roll.</para>
/// <para>Chance = base (server.json online.missions.smuggleEvasion, default 30 %) + the scan system's security (anarchy or lawless +20, low +10, medium 0,
/// high -15, unknown 0) + the modifiers of the commander's current ship (<see cref="ShipModifiers"/>, none yet), clamped to 5..60 %. Base 0 turns it off.</para>
/// <para>The roll is deterministic: HMAC of the mission secret over the minute of the scan, so a retransmission (and any report in the same minute) gets
/// the same answer and each later scan is a new roll.</para>
/// </summary>
internal static class NativeSmuggleEvasion
{
    internal const int DefaultBase=30,Minimum=5,Maximum=60;
    internal const long QuietSeconds=120,BucketSeconds=60;
    internal const string Scanned="PlayerScanned";

    /// <summary>Whether the objective is a scan that fails its mission.</summary>
    internal static bool Applies(NativeMissionObjectiveSpec spec)=>spec.Class==Scanned&&spec.Action==NativeMissionTransition.Fail;

    /// <summary>The security term (percent points) of the scan system.</summary>
    internal static int SecurityTerm(MissionSecurity security)=>security switch
        {MissionSecurity.Anarchy=>20,MissionSecurity.Low=>10,MissionSecurity.High=>-15,_=>0};

    /// <summary>
    /// The modifiers (source, percent points) the commander's current ship adds. None yet. TODO (owner 2026-11-23, SMUGGLE-SCAN.md 5): a cargo concealment
    /// module (new, or an existing module repurposed) adds its percent here; the roll and the clamp stay as they are.
    /// </summary>
    internal static IReadOnlyList<(string Source,int Percent)> ShipModifiers(NativeShipSnapshot? ship)=>[];

    /// <summary>The chance in percent: 0 when the base is 0 (off), else base + security + ship modifiers clamped to <see cref="Minimum"/>..<see cref="Maximum"/>.</summary>
    internal static int Chance(int basePercent,MissionSecurity security,IEnumerable<(string Source,int Percent)> modifiers)
    {
        if(basePercent<=0)return 0;
        long total=basePercent+SecurityTerm(security);
        foreach(var (_,percent) in modifiers)total+=percent;
        return (int)Math.Clamp(total,Minimum,Maximum);
    }

    /// <summary>The deterministic roll 0..99 of this mission's scan at <paramref name="now"/> (per minute).</summary>
    internal static int Roll(NativeMission mission,long now)
    {
        var bucket=Math.Max(0,now)/BucketSeconds;
        byte[] key;
        try{key=mission.Secret.Length>0?Convert.FromHexString(mission.Secret):[];}
        catch(FormatException){key=[];}
        if(key.Length==0)key=BitConverter.GetBytes(mission.MissionId);
        var text=Encoding.UTF8.GetBytes("smuggle.scan|"+mission.MissionId.ToString(CultureInfo.InvariantCulture)+"|"+bucket.ToString(CultureInfo.InvariantCulture));
        return (int)(BitConverter.ToUInt32(HMACSHA256.HashData(key,text))%100);
    }

    /// <summary>The scan system's security (the commander's current system in the mission world; unknown without one).</summary>
    internal static MissionSecurity SecurityOf(AccountState account,INativeMissionWorld world)
    {
        var system=account.NativeSave?.Profile.CurrentSystem??0;
        if(system==0)return MissionSecurity.Unknown;
        try{return world.System(system&FactionIdentity.SystemMask) is {} economy?MissionContextCodes.Security(economy.Security):MissionSecurity.Unknown;}
        catch(Exception error)when(error is IOException or InvalidDataException){return MissionSecurity.Unknown;}
    }

    /// <summary>
    /// Whether this scan missed the cargo. Inside a quiet window: yes, without a roll. Otherwise the roll against <see cref="Chance"/>; a miss opens the quiet
    /// window (a state change: the host caches the reply for a retransmission). Logged either way.
    /// </summary>
    internal static bool Evaded(AccountState account,NativeMission mission,INativeMissionWorld world,long now)
    {
        if(now<mission.ScanQuietUntil){Log("smuggle.scan.quiet",mission,-1,-1,MissionSecurity.Unknown);return true;}
        var security=SecurityOf(account,world);
        NativeShipSnapshot? ship=null;
        try{if(account.NativeSave is {} save)ship=NativeStationModel.CurrentShip(save.ExportCurrent(account));}
        catch(Exception error)when(error is NativeDataException or InvalidOperationException){ship=null;}
        var chance=Chance(world.SmuggleEvasion,security,ShipModifiers(ship));
        if(chance<=0)return false;
        var roll=Roll(mission,now);
        var evaded=roll<chance;
        if(evaded)mission.ScanQuietUntil=now+QuietSeconds;
        Log(evaded?"smuggle.scan.evaded":"smuggle.scan.detected",mission,chance,roll,security);
        return evaded;
    }

    private static void Log(string name,NativeMission mission,int chance,int roll,MissionSecurity security)=>
        OfflineDiagnostics.Current?.Write("info","missions",name,name=="smuggle.scan.detected"?"A ship scan found the mission cargo.":"A ship scan missed the mission cargo; the mission continues.",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                ["chance"]=chance.ToString(CultureInfo.InvariantCulture),["roll"]=roll.ToString(CultureInfo.InvariantCulture),["security"]=security.ToString()});
}
