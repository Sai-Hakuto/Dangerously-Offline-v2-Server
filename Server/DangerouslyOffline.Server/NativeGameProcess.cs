using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Server;

/// <summary>
/// Whether an owned offline launch receipt (artifacts/offline-game-*/launch.json, written by the bootstrapper) still names a running game.
/// The receipt records the process id, not the executable path, and the game can be installed anywhere (the launcher's configured
/// executable lives on the client side): the process is the launch when it is alive, started within 15 s of the receipt (no reused id) and
/// runs an image named EliteDangerous64.exe (as DirectoryAccessLease checks). This replaced a comparison with one hard-coded install path
/// (<game>\...), which never matched other installs and so silently disabled both callers' guards.
/// </summary>
internal static class NativeGameProcess
{
    internal const string ImageName="EliteDangerous64.exe";
    internal static bool IsRunningLaunch(JsonObject launch,string receipt)
    {
        try
        {
            if(launch["ProcessId"]?.GetValue<int>() is not {} processId)return false;
            using var process=Process.GetProcessById(processId);
            if(process.HasExited||Math.Abs((process.StartTime.ToUniversalTime()-File.GetLastWriteTimeUtc(receipt)).TotalSeconds)>15)return false;
            return process.MainModule?.FileName is {} image&&Path.GetFileName(image).Equals(ImageName,StringComparison.OrdinalIgnoreCase);
        }
        // Not running (ArgumentException), exited meanwhile or a malformed id (InvalidOperationException, FormatException), or not
        // inspectable by this account (Win32Exception): not a running launch, so it never blocks login or management.
        catch(Exception error)when(error is ArgumentException or InvalidOperationException or FormatException or Win32Exception){return false;}
    }
    /// <summary>Whether any process of this machine carries the game's image name. A probe that fails counts as "yes": the caller refuses rather than risks two writers.</summary>
    internal static bool AnyGameProcess()
    {
        try
        {
            var found=Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ImageName));
            foreach(var process in found)process.Dispose();
            return found.Length>0;
        }
        catch(Exception error)when(error is InvalidOperationException or Win32Exception){return true;}
    }
}

/// <summary>
/// The game host's reading of the launch receipts (docs/contracts/server/OnlineGameHost.md, rules 23-27): does an offline game of this
/// machine hold, or possibly hold, the account's save? A receipt that cannot be understood is not proof of "no game": the bootstrapper
/// may be writing it this moment. It therefore blocks while it is fresh or while a game process exists at all.
/// </summary>
internal static class OfflineLaunchReceipts
{
    /// <summary>An unreadable or invalid receipt written less than this long ago is taken for one that is being written right now.</summary>
    internal static readonly TimeSpan BeingWrittenWindow=TimeSpan.FromMinutes(2);

    /// <param name="gameProcessProbe">Is any game process running? Production: <see cref="NativeGameProcess.AnyGameProcess"/>.</param>
    /// <param name="runningLaunch">Does this receipt name a running game? Production: <see cref="NativeGameProcess.IsRunningLaunch"/>.</param>
    internal static bool BlocksAccount(string receiptFolder,string workspace,string? assumedOwner,string account,
        Func<bool>? gameProcessProbe=null,Func<JsonObject,string,bool>? runningLaunch=null,DateTime? utcNow=null)
    {
        if(!Directory.Exists(receiptFolder))return false;
        var probe=gameProcessProbe??NativeGameProcess.AnyGameProcess;
        var running=runningLaunch??NativeGameProcess.IsRunningLaunch;
        var ownWorkspace=Path.GetFullPath(workspace);
        foreach(var launchFolder in Directory.GetDirectories(receiptFolder,"offline-game-*"))
        {
            var receipt=Path.Combine(launchFolder,"launch.json");
            if(!File.Exists(receipt))continue;
            if(Read(receipt) is not {} launch)
            {
                if(PossiblyRunning(receipt,probe,utcNow))return true;
                continue;
            }
            if(launch["online"] is JsonValue flag&&flag.TryGetValue<bool>(out var wasOnline)&&wasOnline)continue;
            if(FullPathOf(TextOf(launch["workspace"])) is not {} launchWorkspace)
            {
                if(PossiblyRunning(receipt,probe,utcNow))return true;
                continue;
            }
            if(!launchWorkspace.Equals(ownWorkspace,StringComparison.OrdinalIgnoreCase))continue;
            var owner=TextOf(launch["accountId"])??assumedOwner;
            if(owner is not null&&owner!=account)continue;
            if(running(launch,receipt))return true;
        }
        return false;
    }
    /// <summary>The receipt as a JSON object; null when it cannot be read or is anything else.</summary>
    private static JsonObject? Read(string receipt)
    {
        try{return JsonNode.Parse(File.ReadAllText(receipt)) as JsonObject;}
        catch(Exception unreadable)when(unreadable is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){return null;}
    }
    /// <summary>A receipt nobody can interpret: fresh (or dated in the future) means "being written"; otherwise any game process decides.</summary>
    private static bool PossiblyRunning(string receipt,Func<bool> probe,DateTime? utcNow)
    {
        DateTime written;
        try{written=File.GetLastWriteTimeUtc(receipt);}
        catch(Exception unreadable)when(unreadable is IOException or UnauthorizedAccessException){return true;}
        return (utcNow??DateTime.UtcNow)-written<BeingWrittenWindow||probe();
    }
    private static string? FullPathOf(string? path)
    {
        if(path is null)return null;
        try{return Path.GetFullPath(path);}
        catch(Exception invalid)when(invalid is ArgumentException or NotSupportedException or PathTooLongException){return null;}
    }
    private static string? TextOf(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;
}
