using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The stable host's space-sites file (<see cref="SpaceSites"/>, SPACE-SITES.md): env EDO_SPACE_SITES names the file ("" disables), else
/// <c>&lt;economy pack&gt;/space-sites.json</c>. Absent file or no pack: no sites, documents unchanged. The file is checked at most every
/// <see cref="CheckSeconds"/> and re-read when its size or write time changes (deployable without a restart); <see cref="Refresh"/> then
/// reports a change so the catalog drops its built documents. Invalid content serves no sites until the file changes; a transient read
/// failure keeps the last good set and is retried at the next check. Dispatch is serialized by OfflineGameData.
/// <para>With the server switch EDO_SIGHTS_BEACONS on (<see cref="SightsBeacons.FilePath"/>; docs/SIGHTS-SPAWN.md) the registry's authored tourist
/// beacons (<see cref="SightsBeacons"/>) are merged in (<see cref="SpaceSites.WithSights"/>), with the same check, reload and failure rules; an
/// invalid or absent sights file leaves the captured set as it is. Off (the default): the sights file is never read and <see cref="Current"/> is
/// the captured set exactly as before.</para>
/// </summary>
internal sealed class NativeSpaceSites(Func<long> clock,Func<string?>? overridePath=null,Func<string?>? sightsSwitch=null,Func<ulong,bool>? officialKey=null)
{
    /// <summary>
    /// The authored beacons of a system are served only when the system has an official system key (<see cref="NativeSystemKeys.HasOfficial"/>): only
    /// then does the client generate the official body tree, so the dump body index and radius the builder placed the beacon by are the client's
    /// (the same trust as NativeSystemPoi's captured anchors). Without it the client builds its own bodies and index N may be another or no body.
    /// </summary>
    private readonly Func<ulong,bool> keyed=officialKey??NativeSystemKeys.HasOfficial;
    internal const long CheckSeconds=10;
    private readonly Func<string?> configured=overridePath??(()=>Environment.GetEnvironmentVariable(SpaceSites.Variable));
    private readonly Func<string?> sightsConfigured=sightsSwitch??(()=>Environment.GetEnvironmentVariable(SightsBeacons.Variable));
    private (string Path,long Length,DateTime Written)? stamp,sightsStamp;
    private long nextCheck=long.MinValue;
    private string? reported,sightsReported;
    private SpaceSites? captured,sights;
    internal SpaceSites? Current{get;private set;}
    internal int Loads{get;private set;}
    /// <summary>Loads of the sights file (EDO_SIGHTS_BEACONS on).</summary>
    internal int SightsLoads{get;private set;}

    /// <summary>Re-checks the files (throttled); true when the served set changed since the previous call.</summary>
    internal bool Refresh(string? packRoot)
    {
        var now=clock();
        if(now<nextCheck)return false;
        nextCheck=now+CheckSeconds;
        var changed=RefreshCaptured(packRoot);
        changed|=RefreshSights(packRoot);
        if(changed)Current=sights is null?captured:SpaceSites.WithSights(captured,sights);
        return changed;
    }

    private bool RefreshCaptured(string? packRoot)
    {
        var path=configured();
        if(path is {Length:0}||path is null&&string.IsNullOrWhiteSpace(packRoot))return Clear();
        path??=Path.Combine(packRoot!,SpaceSites.FileName);
        FileInfo info;
        try{info=new FileInfo(path);if(!info.Exists)return Clear();}
        catch(Exception error)when(error is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {Report("error","Space-sites path is invalid; no space sites are served.",error);return Clear();}
        var current=(path,info.Length,info.LastWriteTimeUtc);
        if(stamp==current)return false;
        try
        {
            if(info.Length>SpaceSites.MaximumBytes)throw new InvalidDataException("Space-sites file exceeds its bound.");
            var parsed=SpaceSites.Parse(File.ReadAllBytes(path));
            stamp=current;captured=parsed;Loads++;reported=null;
            OfflineDiagnostics.Current?.Write("info","data.authority","starsystem.spacesites.loaded","Space sites loaded.",
                new Dictionary<string,string?>{["systems"]=parsed.SystemCount.ToString(CultureInfo.InvariantCulture),
                    ["sites"]=parsed.SiteCount.ToString(CultureInfo.InvariantCulture),["installations"]=parsed.InstallationCount.ToString(CultureInfo.InvariantCulture)});
            return true;
        }
        catch(Exception error)when(error is InvalidDataException or JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            stamp=current;
            Report("error","Space-sites file is invalid; no space sites are served until it changes.",error);
            var had=captured is not null;captured=null;return had;
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            Report("warning","Space-sites file could not be read; the last good set is kept and the read is retried.",error);
            return false;
        }
    }

    private bool Clear()
    {
        stamp=null;
        var had=captured is not null;captured=null;return had;
    }

    private bool RefreshSights(string? packRoot)
    {
        var path=SightsBeacons.FilePath(sightsConfigured(),packRoot);
        if(path is null)return ClearSights();
        FileInfo info;
        try{info=new FileInfo(path);if(!info.Exists){SightsReport("warning","Sights-beacons switch is on but the file is absent; no authored beacons are served.",null);return ClearSights();}}
        catch(Exception error)when(error is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {SightsReport("error","Sights-beacons path is invalid; no authored beacons are served.",error);return ClearSights();}
        var current=(path,info.Length,info.LastWriteTimeUtc);
        if(sightsStamp==current)return false;
        try
        {
            if(info.Length>SpaceSites.MaximumBytes)throw new InvalidDataException("Sights-beacons file exceeds its bound.");
            var all=SightsBeacons.Parse(File.ReadAllBytes(path));
            var parsed=all.Where(system=>keyed(system.Address));
            sightsStamp=current;sights=parsed;SightsLoads++;sightsReported=null;
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.sights.loaded",
                "Sights beacons are on (EDO_SIGHTS_BEACONS): authored tourist beacons are served (POLICY placement, docs/SIGHTS-SPAWN.md); systems without an official system key are skipped.",
                new Dictionary<string,string?>{["systems"]=parsed.SystemCount.ToString(CultureInfo.InvariantCulture),
                    ["beacons"]=parsed.SiteCount.ToString(CultureInfo.InvariantCulture),
                    ["skippedSystems"]=(all.SystemCount-parsed.SystemCount).ToString(CultureInfo.InvariantCulture)});
            return true;
        }
        catch(Exception error)when(error is InvalidDataException or JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            sightsStamp=current;
            SightsReport("error","Sights-beacons file is invalid; no authored beacons are served until it changes.",error);
            var had=sights is not null;sights=null;return had;
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            SightsReport("warning","Sights-beacons file could not be read; the last good set is kept and the read is retried.",error);
            return false;
        }
    }

    private bool ClearSights()
    {
        sightsStamp=null;
        var had=sights is not null;sights=null;return had;
    }

    private void Report(string level,string message,Exception error)
    {
        if(reported==message+error.Message)return;
        reported=message+error.Message;
        OfflineDiagnostics.Current?.Write(level,"data.authority","starsystem.spacesites",message,exception:error);
    }

    private void SightsReport(string level,string message,Exception? error)
    {
        var text=message+error?.Message;
        if(sightsReported==text)return;
        sightsReported=text;
        OfflineDiagnostics.Current?.Write(level,"data.authority","starsystem.sights",message,exception:error);
    }
}
