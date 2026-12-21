using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DangerouslyOffline.Core;
using DangerouslyOffline.Client;
using DangerouslyOffline.Server;

// The frame of this program is a set of local functions at the end of the file (docs/contracts/server/Program.md, "Extracted sections");
// the statements between the calls are this project's code and stay.
TextWriter originalOutput=Console.Out,originalError=Console.Error;
const int Succeeded=0;         // exit code: the contract was exported, or the server ran and was asked to stop
string? startupErrorLog=null;   // set by PrepareDataRoot as soon as the logs folder exists
var exitWait=new ProcessExitWait();   // a process exit (SIGTERM) waits here until the run below has released everything
try {
    args=RemoveLanguageOption(args);
    if(args is ["--windows-settings-request",var requestHash,var parent]
        && int.TryParse(parent, out var parentPid))
        return await DangerouslyOffline.Core.Settings.WindowsSettingsWorker.RunAsync(requestHash,parentPid);
    if(args is ["--export-settings-contract",var contractPath])
    {
        // New file only (FileMode.CreateNew): a deployed contract is replaced deliberately, with its reviewed manifest.
        using var contractFile=new FileStream(Path.GetFullPath(contractPath),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        contractFile.Write(new System.Text.UTF8Encoding(false).GetBytes(DangerouslyOffline.Core.Settings.GameSettingsRegistry.RenderContract()));
        Console.WriteLine("Exported "+DangerouslyOffline.Core.Settings.GameSettingsRegistry.EnvironmentNames.Count+" server setting names; no setting values or credentials.");
        return Succeeded;
    }
    var options=LoadConfiguration(args);
    var localTestPilot=options.LocalTestPilotRequested();
    var runId=PrepareDataRoot(options,path=>startupErrorLog=path);
    using var consoleLog=OpenConsoleLog(options,runId);
    using var diagnostics=OpenDiagnostics(options,runId);
    // settings.json is gated before start (verify_staged_server.py); this shows anything that reached the process another way. Names only.
    foreach(var unknown in DangerouslyOffline.Core.Settings.GameSettingsRegistry.UnknownOnServer(Environment.GetEnvironmentVariables().Keys.Cast<string>()))
        diagnostics.Write("warning","online.settings","environment.unknown","An EDO_* variable is not a registered server setting.",new Dictionary<string,string?>{["name"]=unknown});
    await using var workspace=OpenWorkspace(options);
    // Derivable save fields repaired on open (also in the diagnostic log as save.store/save.autorepair, with the backup path).
    foreach(var repair in workspace.SaveRepairs)Console.WriteLine("Save auto-repaired: "+repair);
    ReportSetAside(workspace,startupErrorLog);
    var access=OpenAdministratorAccess(options);
    // EDO_RECORD_DATAGRAMS=1 (test servers only, docs/PACKET-RECORDER-SPEC.md): null otherwise, and then nothing is created or written.
    // EDO_LEASE_PERSIST (off unless 1/on/true, docs/LEASE-RESTART.md): live leases survive a restart in live-leases.json beside admin-access.json.
    var leaseFile=OnlineGameHost.LeaseFileFor(options.DataRoot,Environment.GetEnvironmentVariable(OnlineGameHost.LeasePersistVariable));
    await using var online=new OnlineGameHost(workspace,access.Key,options.ArtifactsRoot,options.Online,leaseFile:leaseFile){TestPilotEditorEnabled=localTestPilot,Recorder=DatagramRecorder.FromEnvironment(workspace.DirectoryPath)};
    PublishGameHost(online);
    // The launcher's server admin tab: only on a remote-solo install whose settings.json sits beside server.json (docs/SERVER-ADMIN-TAB.md).
    if(options.Online is {Enabled:true,Mode:GameServerCapabilities.RemoteSolo}&&options.ConfigFile is {} configFile)
    {
        var settingsAdmin=new DangerouslyOffline.Core.Settings.ServerSettingsAdmin(configFile,()=>online.OnlinePlayers,online.WhenIdleAsync);
        if(settingsAdmin.Available){
            settingsAdmin.UseInstalledWindowsWorker();
            online.Admin=settingsAdmin;
            settingsAdmin.Tick();
        }
    }
    // EDO_SERVER_MODS (TEST only, docs/mods/SERVER-MODS-S1.md): read once; on a remote-solo server the mod store lives in <data root>/mods. Off: nothing is created.
    if(options.Online is {Enabled:true,Mode:GameServerCapabilities.RemoteSolo}
        &&DangerouslyOffline.Core.Mods.ServerModStore.Enabled(Environment.GetEnvironmentVariable(DangerouslyOffline.Core.Mods.ServerModStore.Variable)))
    {
        online.Mods=new DangerouslyOffline.Core.Mods.ServerModStore(Path.Combine(options.DataRoot,"mods"),()=>online.OnlinePlayers,online.WhenIdleAsync);
        diagnostics.Write("info","online.mods","mods.enabled","Server mod sets are on (EDO_SERVER_MODS).",
            new Dictionary<string,string?>{["revision"]=online.Mods.Active.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["packages"]=online.Mods.Active.Packages.ToString(System.Globalization.CultureInfo.InvariantCulture)});
    }
    if(options.Online is {Enabled:true,Mode:GameServerCapabilities.RemoteSolo})
        online.LoadLayoutSet(options.DataRoot);
    // With registration on, a bad onboarding pack stops startup (fail closed). With it off, a bad custom pack must not take the
    // owner's server down: it is logged and the embedded default serves the administrator path only.
    var registration=options.Online?.EffectiveRegistration??new RegistrationSettings();
    if(registration.InviteCode is {} invite)diagnostics.RegisterSecret(invite);
    OnboardingPack onboarding;
    try{onboarding=registration.LoadPack();}
    catch(Exception error)when(registration.Mode==RegistrationModes.Off&&error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    {
        diagnostics.Write("warning","online.registration","pack.rejected","Custom onboarding pack rejected while registration is off; embedded default kept.",exception:error);
        onboarding=OnboardingPack.Default;
    }
    OnlineGameService.Registrar=new OnboardingRegistrar(workspace,registration,onboarding);
    if(localTestPilot)await OnlineGameService.Registrar.PrepareLocalTestPilotAsync();
    // server.json online.economy (docs/ECONOMY-DYNAMIC.md): logged once so the owner can see which market layer the sessions serve.
    diagnostics.Write("info","online.economy","settings","Economy switches for game sessions.",
        new Dictionary<string,string?>{["stateMarketEffects"]=(options.Online?.Economy?.StateMarketEffects??false)?"on":"off",
            ["liveStates"]=(options.Online?.Economy?.LiveStates??false)?"on":"off",["liveBoard"]=(options.Online?.Economy?.LiveBoard??false)?"on":"off",
            ["passengerRoutes"]=(options.Online?.Economy?.PassengerRoutes??false)?"on":"off",
            ["liveImpact"]=(options.Online?.Economy?.LiveImpact??false)?"on":"off",["neighbourField"]=(options.Online?.Economy?.NeighbourField??false)?"on":"off",
            ["colonyLevels"]=(options.Online?.Economy?.ColonyLevels??false)?"on":"off",["colonyPiracy"]=(options.Online?.Economy?.ColonyPiracy??false)?"on":"off",
            ["colonyPiracyAnarchy"]=(options.Online?.Economy?.ColonyPiracyAnarchy??false)?"on":"off",
            ["opportunisticSellPercent"]=(options.Online?.Economy?.OpportunisticSellPercent??DangerouslyOffline.Core.Economy.EconomySettings.DefaultOpportunisticSellPercent).ToString(System.Globalization.CultureInfo.InvariantCulture)});
    diagnostics.Write("info","online.director","settings","Event director switches for game sessions.",
        new Dictionary<string,string?>{["enabled"]=(options.Online?.Director?.Enabled??false)?"on":"off",["markets"]=(options.Online?.Director?.Markets??false)?"on":"off",
            ["states"]=(options.Online?.Director?.States??false)?"on":"off",["news"]=(options.Online?.Director?.News??false)?"on":"off",["devCommands"]=(options.Online?.Director?.DevCommands??false)?"on":"off",
            ["realised"]=(options.Online?.Director?.Realised??false)?"on":"off",["missions"]=(options.Online?.Director?.Missions??false)?"on":"off"});
    // server.json online.missions (docs/MISSION-LOGIC-SPEC.md 13.4): logged once so the owner can see which board logic the sessions serve.
    diagnostics.Write("info","online.missions","settings","Mission switches for game sessions.",
        new Dictionary<string,string?>{["logic"]=(options.Online?.Missions?.Logic??"off").ToLowerInvariant(),
            ["smuggleEvasion"]=(options.Online?.Missions?.SmuggleEvasion??new DangerouslyOffline.Core.MissionSettings().SmuggleEvasion).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["scanDefenders"]=(options.Online?.Missions?.ScanDefenders??false)?"on":"off",
            ["inSystemShare"]=(options.Online?.Missions?.InSystemShare??new DangerouslyOffline.Core.MissionSettings().InSystemShare).ToString(System.Globalization.CultureInfo.InvariantCulture)});
    // server.json online.justice (FRONTIER-JUSTICE-DESIGN.md slices 1-2): logged once so the owner can see the misfire reply and the harassment rule.
    diagnostics.Write("info","online.justice","settings","Justice switches for game sessions.",
        new Dictionary<string,string?>{["misfireReply"]=(options.Online?.Justice?.MisfireZeroFine??false)?"fine0":"empty",
            ["harassment"]=(options.Online?.Justice?.HarassmentEnabled??true)?"on":"off",
            ["summons"]=(options.Online?.Justice?.Summons??false)?"on":"off",
            ["crime2Prison"]=(options.Online?.Justice?.Crime2Prison??true)?"on":"off",
            ["crime2PrisonLoan"]=(options.Online?.Justice?.Crime2PrisonLoan??true)?"on":"off"});
    // server.json online.carrierSupport (CARRIER-SUPPORT.md): logged once so the owner can see the switch and its cost.
    diagnostics.Write("info","online.carrier","settings","Carrier support switches for game sessions.",
        new Dictionary<string,string?>{["support"]=(options.Online?.CarrierSupport?.Enabled??false)?"on":"off",
            ["tritium"]=(options.Online?.CarrierSupport?.TritiumTonnes??CarrierSupportSettings.DefaultTritium).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["cooldownSeconds"]=(options.Online?.CarrierSupport?.CooldownSeconds??CarrierSupportSettings.DefaultCooldown).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["sameSystemJump"]=(options.Online?.CarrierSupport?.SameSystemJump??true)?"on":"off"});
    ConnectEditHook(online);
    using var onlineCertificate=OpenGameCertificate(options);
    if(options.Online is {Enabled:true,Mode:GameServerCapabilities.Shared})await workspace.InitializeSharedGalaxyAsync();
    using var shutdown=CreateStopSource();
    ManagementService.Configure(workspace,options,access.Key,shutdown.Cancel,onboarding,OnlineGameService.Registrar);
    await using var server=new ServerTransport(options.Port,options.Online,onlineCertificate);
    await RunUntilStoppedAsync(server,options,diagnostics,shutdown,exitWait);
    return Succeeded;
}
catch(Exception failure) {
    return ReportFailure(failure,startupErrorLog,originalError);
}
finally
{
    // Restore the original streams after the run has disposed its log writer.
    Console.SetOut(originalOutput);
    Console.SetError(originalError);
    // Last: every using declaration above has been disposed by now, so a waiting process exit may go on.
    exitWait.RunEnded();
}

// ---- The frame of the program (docs/contracts/server/Program.md, "Extracted sections"): one local function per step of the run.

// Fail-soft start (docs/release/RELEASE-ONBOARDING-SPEC.md 3.3): each set-aside account record is a console line and a startup-errors.log
// line "<UTC time> WARNING account.set-aside ..." (smoke_check.py reports these as a warning, not as a start failure). The server starts.
static void ReportSetAside(OfflineWorkspace workspace,string? startupErrorLog)
{
    foreach(var (id,reason) in workspace.SetAsideAtOpen)
    {
        var line=DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",System.Globalization.CultureInfo.InvariantCulture)
            +" WARNING account.set-aside account="+id+" reason="+reason;
        Console.WriteLine("Account record set aside: "+id+" ("+reason+")");
        if(startupErrorLog is null)continue;
        try{File.AppendAllText(startupErrorLog,line+Environment.NewLine);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){Console.Error.WriteLine("startup-errors.log: "+error.Message);}
    }
}

// Rule 2: the language option is applied and taken out before anything else reads the arguments.
static string[] RemoveLanguageOption(string[] args)
{
    return AppText.ConfigureArguments(args);
}

// Rule 4.
static ServerConfiguration LoadConfiguration(string[] args)
{
    return ServerConfiguration.Load(args);
}

// Rules 5-7: the data folder becomes the current directory, the run gets its id, and from the logs folder on failures have a file.
static string PrepareDataRoot(ServerConfiguration options,Action<string> failureLogKnown)
{
    Directory.CreateDirectory(options.DataRoot);
    Directory.SetCurrentDirectory(options.DataRoot);
    var runId="management-"+Guid.NewGuid().ToString("N");
    var logs=LogsFolder(options);
    Directory.CreateDirectory(logs);
    failureLogKnown(Path.Combine(logs,"startup-errors.log"));
    return runId;
}

static string LogsFolder(ServerConfiguration options)
{
    return Path.Combine(options.DataRoot,"logs");
}

// Rule 8: a background server has no console anyone reads, so its console text goes to a file of the run.
static TextWriter? OpenConsoleLog(ServerConfiguration options,string runId)
{
    if(!options.Background)return null;
    var file=new StreamWriter(Path.Combine(LogsFolder(options),runId+".console.log"),append:true,new System.Text.UTF8Encoding(false)){AutoFlush=true};
    var shared=TextWriter.Synchronized(file);
    Console.SetOut(shared);
    Console.SetError(shared);
    return shared;
}

// Rule 9.
static OfflineDiagnosticLog OpenDiagnostics(ServerConfiguration options,string runId)
{
    var log=new OfflineDiagnosticLog(Path.Combine(LogsFolder(options),runId),"management",runId);
    OfflineDiagnostics.Current=log;
    return log;
}

// Rule 11.
static OfflineWorkspace OpenWorkspace(ServerConfiguration options)
{
    return new OfflineWorkspace(options.Workspace);
}

// Rule 13: the key file is rewritten with the management address of this run.
static LocalAdministratorAccess OpenAdministratorAccess(ServerConfiguration options)
{
    return LocalAdministratorAccess.Open(options.DataRoot,options.Address);
}

// Rule 15.
static void PublishGameHost(OnlineGameHost host)
{
    OnlineGameService.Host=host;
}

// Rule 17: management edits of an account wait for, and are refused during, its online session.
static void ConnectEditHook(OnlineGameHost host)
{
    ManagementService.EditOnlineIdle=host.EditIdleAsync;
}

// Rule 18: no enabled online section, no certificate and no file touched.
static X509Certificate2? OpenGameCertificate(ServerConfiguration options)
{
    if(options.Online is not {Enabled:true} game)return null;
    return game.OpenCertificate(options.DataRoot);
}

// Rule 20, first sentence.
static CancellationTokenSource CreateStopSource()
{
    return new CancellationTokenSource();
}

// Rules 24-26: a console interrupt or a process exit asks for the stop; a requested stop is the normal end of the run.
// The process-exit hook stays installed after this function: exitWait.RunEnded() removes it once the run has disposed everything.
static async Task RunUntilStoppedAsync(ServerTransport server,ServerConfiguration options,OfflineDiagnosticLog diagnostics,CancellationTokenSource stopSource,ProcessExitWait exitWait)
{
    ConsoleCancelEventHandler onInterrupt=(_,interrupt)=>
    {
        interrupt.Cancel=true;
        stopSource.Cancel();
    };
    Console.CancelKeyPress+=onInterrupt;
    exitWait.Install(stopSource.Cancel);
    try
    {
        Console.WriteLine(AppText.Get("Program.Text458")+options.Address);
        Console.WriteLine(AppText.Get("Program.Text459")+options.Workspace);
        Console.WriteLine(AppText.Get("Program.Text460")+LogsFolder(options));
        diagnostics.Write("info","management","server.start","Local Kestrel management host starting.",
            new Dictionary<string,string?>{["address"]=options.Address,["workspace"]=options.Workspace});
        await server.RunAsync(stopSource.Token);
    }
    catch(OperationCanceledException)when(stopSource.IsCancellationRequested)
    {
        // Asked to stop: not a failure.
    }
    finally
    {
        Console.CancelKeyPress-=onInterrupt;
        // From here on nothing reaches the log through the ambient reference; the log object is closed by its owner.
        OfflineDiagnostics.Current=null;
    }
}

// Rule 28: the failure goes to the start-up error log (once it is known) and to the error stream the process started with.
static int ReportFailure(Exception error,string? failureLog,TextWriter originalError)
{
    var text=error.ToString();
    if(failureLog is not null)
    {
        var entry=DateTimeOffset.UtcNow.ToString("O",System.Globalization.CultureInfo.InvariantCulture)+" "+text+Environment.NewLine;
        try{File.AppendAllText(failureLog,entry);}
        catch(Exception unwritable)when(unwritable is IOException or UnauthorizedAccessException){}
    }
    try{originalError.WriteLine(text);}
    catch(Exception unwritable)when(unwritable is IOException or ObjectDisposedException){}
    return 1;
}
