using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Settings;

/// <summary>A one-shot worker for installed Windows servers. No service, registry entry or elevated task.</summary>
public sealed class WindowsSettingsWorker
{
    private readonly string root;
    private readonly string exe;
    private readonly string tools;
    private readonly string config;
    private readonly string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private WindowsSettingsWorker(string directory, string executable)
    {
        root = directory;
        exe = executable;
        tools = Path.Combine(root, "app", "tools");
        config = Path.Combine(root, "config", "server.json");
    }

    private static WindowsSettingsWorker? Locate()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } image) return null;
        var directory = new FileInfo(image).Directory?.Parent?.Parent;
        if (directory?.Parent is null || image.StartsWith(@"\\",StringComparison.Ordinal) ||
            !string.Equals(Path.Combine(directory.FullName,"app","server","DangerouslyOffline.Server.exe"),image,StringComparison.OrdinalIgnoreCase))
            return null;
        return new(directory.FullName,image);
    }

    internal static WindowsSettingsWorker? For(string file)
    {
        var worker = Locate();
        return worker is not null && string.Equals(worker.config,file,StringComparison.OrdinalIgnoreCase) ? worker : null;
    }

    private static bool Plain(string name)
    {
        for (var info = new FileInfo(name); ; )
        {
            if ((File.GetAttributes(info.FullName) & FileAttributes.ReparsePoint) != 0) return false;
            if (info.Directory is not { } parent) return true;
            info = new FileInfo(parent.FullName);
        }
    }

    internal bool Available
    {
        get
        {
            try
            {
                var marker = Path.Combine(root,"config","install.json");
                if (!File.Exists(shell) || !Plain(exe) || !Plain(marker) || !Plain(config) || !Plain(Path.Combine(root,"config","settings.json"))) return false;
                foreach (var name in new[]{"Start-EdoServer","Stop-EdoServer","Get-EdoServerStatus","EdoServer.Common"})
                    if (!Plain(Path.Combine(tools,name+".ps1"))) return false;
                var admin = Path.Combine(root,"config",ServerSettingsAdmin.AdminDirectoryName);
                if (Directory.Exists(admin) && !Plain(admin)) return false;
                var receipt=JsonNode.Parse(File.ReadAllBytes(marker)) as JsonObject;
                return (string?)receipt?["format"]=="edo-server-install/1" && (string?)receipt?["state"]=="installed";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return false; }
        }
    }

    internal void Launch(string hash)
    {
        if (!Available) throw new IOException("Windows settings worker not available.");
        using var child = Process.Start(new ProcessStartInfo(exe) {
            WorkingDirectory=Path.GetDirectoryName(exe)!, UseShellExecute=false, CreateNoWindow=true,
            ArgumentList={"--windows-settings-request",hash,Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}
        });
        if (child is null) throw new IOException("Windows settings worker could not start.");
    }

    public static async Task<int> RunAsync(string hash, int pid)
    {
        var worker=Locate();
        if (worker is null || !worker.Available || pid <= 0 || hash.Length!=64 || !hash.All(char.IsAsciiHexDigit)) return 2;
        var admin = new ServerSettingsAdmin(worker.config,()=>0,_=>Task.FromResult(false));
        // Give the authenticated HTTP request time to return its acknowledgement.
        await Task.Delay(850).ConfigureAwait(false);
        return await admin.RunWindowsRequestAsync(hash, () => worker.IdleOwnerAsync(pid),
            ()=>worker.InvokeAsync("Stop-EdoServer"),worker.StartAsync).ConfigureAwait(false) ? 0 : 1;
    }

    private async Task<bool> IdleOwnerAsync(int pid)
    {
        var status=await StatusAsync().ConfigureAwait(false);
        return status is not null && (bool?)status["running"]==true && (int?)status["pid"]==pid && (int?)status["onlinePlayers"]==0;
    }

    private async Task<bool> StartAsync()
    {
        if (!await InvokeAsync("Start-EdoServer").ConfigureAwait(false)) return false;
        var status=await StatusAsync().ConfigureAwait(false);
        return status is not null && (bool?)status["running"]==true && (string?)status["gameListener"]=="ok";
    }

    private async Task<JsonObject?> StatusAsync()
    {
        JsonObject? status=null;
        return await InvokeAsync("Get-EdoServerStatus",text=>status=JsonNode.Parse(text.TrimStart('\uFEFF'))?.AsObject()).ConfigureAwait(false)
            ? status : null;
    }

    private async Task<bool> InvokeAsync(string script,Action<string>? read=null)
    {
        // Only fixed, installed scripts and this executable's root. Never interpolate a setting or a command from the request.
        var start = new ProcessStartInfo(shell) {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true, WorkingDirectory=tools,
            ArgumentList={"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",Path.Combine(tools,script+".ps1"),"-InstallDir",root}
        };
        if (read is not null) start.ArgumentList.Add("-Json");
        if (script=="Stop-EdoServer"){ start.ArgumentList.Add("-WaitSec");start.ArgumentList.Add("90"); }
        start.Environment.Remove("PSModulePath");
        using var process=Process.Start(start) ?? throw new IOException("Could not start the server control script.");
        var output=process.StandardOutput.ReadToEndAsync();
        var errors=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(170));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch(OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            return false;
        }
        // Script diagnostics may include local connection information. Never echo them into the UI or log.
        await Task.WhenAll(output,errors).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (process.ExitCode!=0) return false;
        read?.Invoke(output.Result);
        return true;
    }
}

public sealed partial class ServerSettingsAdmin
{
    private WindowsSettingsWorker? windowsWorker;
    public void UseInstalledWindowsWorker() => windowsWorker=WindowsSettingsWorker.For(serverFile);

    private Task QueueRequest(JsonObject request)
    {
        var bytes=Encoding.UTF8.GetBytes(request.ToJsonString());
        WriteAtomic(requestFile,bytes);
        if (windowsWorker is not null)
        {
            try { windowsWorker.Launch(Hash(bytes)); }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                TryDelete(requestFile);
                throw new ServerAdminException(503,"helper_unavailable","Unable to start the Windows settings helper.","Не удалось запустить обработчик настроек Windows.");
            }
        }
        return Task.CompletedTask;
    }

    // Exercise the exact production checks and file transaction against disposable installations in tests.
    internal async Task<bool> RunWindowsRequestAsync(string requestHash, Func<Task<bool>> idleOwner, Func<Task<bool>> stop, Func<Task<bool>> start)
    {
        if (!Fresh(requestFile,clock.GetUtcNow().UtcDateTime,RequestTimeout) || File.Exists(claimedFile)) return false;
        var bytes=ReadBounded(requestFile,1024*1024);
        if(Hash(bytes)!=requestHash) return false;
        var request=JsonNode.Parse(bytes)?.AsObject() ?? throw new InvalidDataException();
        try { File.Move(requestFile,claimedFile); }
        catch(IOException){ return false; }
        var restart=Text(request,"format")==RestartFormat;
        var status="refused";
        var code="invalid_request";
        var changes=new JsonArray();
        var succeeded=false;
        try
        {
            if (Hash(ReadBounded(claimedFile,1024*1024))!=requestHash || !restart && Text(request,"format")!=RequestFormat) return false;
            SignClaim(request);
            var live=Live();
            var beforeServer=ReadBounded(serverFile,65536);
            var beforeSettings=ReadBounded(settingsFile,65536);
            var nextServer=beforeServer;
            var nextSettings=beforeSettings;
            if(!restart)
            {
                code="stale";
                if (live.Pending is not { Stale:false } pending || !ContractMatches() ||
                    Text(request["base"] as JsonObject,"serverJsonSha256")!=live.ServerHash ||
                    Text(request["base"] as JsonObject,"settingsJsonSha256")!=live.SettingsHash ||
                    Hash(beforeServer)!=live.ServerHash || Hash(beforeSettings)!=live.SettingsHash) return false;
                code="invalid_value";
                var rows=request["changes"] as JsonArray ?? throw new InvalidDataException();
                var distinct=new HashSet<string>(StringComparer.Ordinal);
                if(rows.Count==0 || rows.Count!=pending.Changes.Count) return false;
                var config=JsonNode.Parse(WithoutBom(beforeServer))!.AsObject();
                var settings=JsonNode.Parse(WithoutBom(beforeSettings))!.AsObject();
                var editServer=false;
                var editSettings=false;
                foreach(var node in rows)
                {
                    var row=node as JsonObject ?? throw new InvalidDataException();
                    var name=Text(row,"name") ?? throw new InvalidDataException();
                    var setting=Find(name);
                    var value=Text(row,"value");
                    var server=setting.Location==GameSettingLocation.ServerJson;
                    var old=live.Values.GetValueOrDefault(name);
                    if(!Editable(setting) || !distinct.Add(name) || !pending.Changes.TryGetValue(name,out var staged) || staged!=value ||
                        Text(row,"old")!=old || Text(row,"location")!=(server?"server":"settings") ||
                        Canonical(setting,value,out var error)!=value || error is not null) return false;
                    if(server)
                    {
                        SetOnlineValue(config,setting,value);
                        editServer=true;
                    }
                    else
                    {
                        if(value is null) settings.Remove(name); else settings[name]=value;
                        editSettings=true;
                    }
                    changes.Add(new JsonObject { ["name"]=name,["old"]=old,["new"]=value });
                }
                RequireConsistent(Merged(live.Values,pending.Changes));
                if(editServer) nextServer=WriteDocument(config);
                if(editSettings) nextSettings=WriteDocument(settings);
                if(nextServer.Length>65536 || nextSettings.Length>65536) return false;
                code="backup_failed";
                // A later unrelated edit must not overwrite the only backup of a custom path.
                WriteAtomic(Path.Combine(adminDirectory,$"previous-server-{live.ServerHash}.json"),beforeServer);
                WriteAtomic(Path.Combine(adminDirectory,$"previous-settings-{live.SettingsHash}.json"),beforeSettings);
            }
            code="players_online";
            if(!await idleOwner().ConfigureAwait(false)) return false;
            code="stop_failed";
            if(!await stop().ConfigureAwait(false)) return false;
            try
            {
                code="stale";
                if(Live().Revision!=live.Revision) throw new InvalidDataException("Settings changed during restart.");
                code="write_failed";
                if(!ReferenceEquals(beforeSettings,nextSettings)) WriteAtomic(settingsFile,nextSettings);
                if(!ReferenceEquals(beforeServer,nextServer)) WriteAtomic(serverFile,nextServer);
                code="start_failed";
                if(await start().ConfigureAwait(false))
                {
                    succeeded=true;
                    if(!restart) TryDelete(pendingFile);
                    status=restart?"restarted":"applied";
                    code="ok";
                    return true;
                }
            }
            catch(Exception e) when(IsWorkerFailure(e)) { /* Restore only the exact files this transaction wrote. */ }

            status=restart?"restart_failed":"rollback_failed";
            if(code=="start_failed" && !await stop().ConfigureAwait(false)) return false;
            if(!restart && code!="stale")
            {
                if(!RestoreIfUnchanged(serverFile,beforeServer,nextServer) || !RestoreIfUnchanged(settingsFile,beforeSettings,nextSettings))
                    return false;
            }
            if(await start().ConfigureAwait(false)) status=restart?"restarted":"rolled_back";
            succeeded=status=="restarted";
            return succeeded;
        }
        catch(Exception e) when(IsWorkerFailure(e)) { return false; }
        finally
        {
            var result=new JsonObject { ["format"]=ResultFormat,["id"]=Text(request,"id"),["actor"]=Text(request,"actor"),
                ["action"]=restart?"restart":"apply",["status"]=status,["code"]=code,["at"]=clock.GetUtcNow().ToString("O",CultureInfo.InvariantCulture),
                ["changes"]=succeeded ? changes : new JsonArray() };
            WriteAtomic(resultFile,Encoding.UTF8.GetBytes(result.ToJsonString()));
            TryDelete(claimedFile);
        }
    }

    // Names this process in the claim, so the server can tell a worker that died from one that is slow.
    private void SignClaim(JsonObject request)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var self=Process.GetCurrentProcess();
        var claim=request.DeepClone().AsObject();
        claim["worker"]=new JsonObject { ["pid"]=self.Id,["startedUtc"]=self.StartTime.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture) };
        // The server may read the claim at this moment. Unsigned it still counts, for ClaimTimeout: never a reason to refuse the change.
        try { WriteAtomic(claimedFile,Encoding.UTF8.GetBytes(claim.ToJsonString())); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Whether the process that signed the claim still runs. Null: not signed, or Windows does not say. A process number is reused, so
    /// only the same start time means the same process.</summary>
    private static bool? WorkerRuns(JsonObject? claim)
    {
        if (!OperatingSystem.IsWindows() || claim?["worker"] is not JsonObject worker || worker["pid"] is not JsonValue number ||
            !number.TryGetValue<int>(out var pid) || pid<=0 || !DateTime.TryParse(Text(worker,"startedUtc"),CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out var started)) return null;
        try
        {
            using var process=Process.GetProcessById(pid);
            return (process.StartTime.ToUniversalTime()-started).Duration()<TimeSpan.FromSeconds(2) && !process.HasExited;
        }
        catch(ArgumentException) { return false; }                            // no process has this number
        catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    private static byte[] WriteDocument(JsonObject document)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            document.WriteTo(writer);
        return buffer.ToArray();
    }
    private static bool IsWorkerFailure(Exception e) => IsFileFault(e) || e is ServerAdminException or TimeoutException or
        FormatException or ArgumentException or System.ComponentModel.Win32Exception;

    private bool RestoreIfUnchanged(string path,byte[] original,byte[] candidate)
    {
        var current=ReadBounded(path,65536);
        if(current.AsSpan().SequenceEqual(original)) return true;
        if(!current.AsSpan().SequenceEqual(candidate)) return false;
        WriteAtomic(path,original);
        return true;
    }

    private static void SetOnlineValue(JsonObject config,GameSetting setting,string? value)
    {
        var parts=setting.Name.Split('.');
        if(parts.Length!=3 || parts[0]!="online") throw new InvalidDataException();
        var online=config["online"]?.AsObject() ?? throw new InvalidDataException();
        if(value is null)
        {
            if(online[parts[1]] is JsonObject block)
            {
                block.Remove(parts[2]);
                if(block.Count==0) online.Remove(parts[1]);
            }
            return;
        }
        var group=(online[parts[1]]??=new JsonObject()).AsObject();
        group[parts[2]]=setting.Kind switch {
            GameSettingKind.Bool=>JsonValue.Create(value=="true"),
            GameSettingKind.Number=>JsonNode.Parse(value),
            GameSettingKind.Enum=>JsonValue.Create(value),
            _=>throw new InvalidDataException()
        };
    }
}
