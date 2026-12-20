using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed record ServerConfiguration(string Workspace,string DataRoot,int Port=48080,string? ArtifactsRoot=null,bool Background=false,OnlineServerOptions? Online=null)
{
    private const string ConfigOption = "--config";
    private const string WorkspaceOption = "--workspace";
    private const string DataRootOption = "--data-root";
    private const string PortOption = "--port";
    private const string ArtifactsOption = "--artifacts-root";
    private const string BackgroundOption = "--background";
    private static readonly string[] OptionNames = [ConfigOption, WorkspaceOption, DataRootOption, PortOption, ArtifactsOption, BackgroundOption];

    /// <summary>Where the management listener answers: always the IPv4 loopback literal, always below <c>/api/</c>.</summary>
    public string Address
    {
        get { return "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + "/api/"; }
    }

    /// <summary>
    /// Absolute path of the configuration file this record was read from, null when the record came from defaults and the
    /// command line alone. It is neither written to nor read from the file itself.
    /// </summary>
    [JsonIgnore]
    public string? ConfigFile { get; init; }

    /// <summary>The private installer writes this opt-in beside game-client.json. It must never activate on a LAN listener.</summary>
    internal bool LocalTestPilotRequested()
    {
        var marker = new FileInfo(Path.Combine(DataRoot, "local-test-pilot.flag"));
        if (!marker.Exists) return false;
        if (marker.Length > 128 || File.ReadAllText(marker.FullName).Trim() != "edo-local-test-pilot/1")
            throw new InvalidDataException("Invalid local-test-pilot.flag.");
        if (Online is not { Enabled: true, BindAddress: "127.0.0.1", Mode: GameServerCapabilities.RemoteSolo,
                Registration: { Mode: RegistrationModes.Open, OnboardingPack: null } })
            throw new InvalidDataException("The local test pilot requires remote-solo on 127.0.0.1 with open registration and the default pack.");
        return true;
    }

    public static ServerConfiguration Load(string[] args)
        => Load(args, ProductStorage.Parent, () => ProductStorage.Root);

    internal static ServerConfiguration Load(string[] args, string parent, Func<string> resolveRoot)
    {
        var given = ReadPairs(args);

        var explicitFile = given.ContainsKey(ConfigOption);
        var applicationData = explicitFile ? Path.Combine(parent, ProductStorage.ProductName) : resolveRoot();
        var defaultDataRoot = Path.Combine(applicationData, "Server");
        var defaultWorkspace = Path.Combine(applicationData, "Offline");

        string? file = null;
        if (given.TryGetValue(ConfigOption, out var named))
        {
            file = named;
            // A shortcut can still name the former location after another component moved it.
            // Never redirect an existing config or start a migration for an explicit deployment.
            if (!File.Exists(named) && Path.IsPathFullyQualified(applicationData))
            {
                var relocated = ProductStorage.Rebase(Path.GetFullPath(named), applicationData);
                if (File.Exists(relocated)) file = relocated;
            }
        }
        else
        {
            var conventional = Path.Combine(defaultDataRoot, "server.json");
            if (File.Exists(conventional)) file = conventional;
        }

        ServerConfiguration start;
        if (file is null)
        {
            start = new ServerConfiguration(defaultWorkspace, defaultDataRoot);
        }
        else
        {
            var text = File.ReadAllText(file);
            start = JsonSerializer.Deserialize<ServerConfiguration>(text, Wire.Json)
                ?? throw new InvalidDataException(AppText.Get("ServerConfiguration.Text462"));
        }

        if (file is not null && Path.GetFullPath(file).Equals(Path.Combine(defaultDataRoot, "server.json"),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            start = start with {
                DataRoot = ProductStorage.Rebase(start.DataRoot, applicationData),
                Workspace = ProductStorage.Rebase(start.Workspace, applicationData),
                ArtifactsRoot = start.ArtifactsRoot is null ? null : ProductStorage.Rebase(start.ArtifactsRoot, applicationData)
            };
        }

        var workspace = Path.GetFullPath(given.TryGetValue(WorkspaceOption, out var workspaceText) ? workspaceText : start.Workspace);
        var dataRoot = Path.GetFullPath(given.TryGetValue(DataRootOption, out var dataRootText) ? dataRootText : start.DataRoot);
        var port = given.TryGetValue(PortOption, out var portText) ? int.Parse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture) : start.Port;
        var artifacts = given.TryGetValue(ArtifactsOption, out var artifactsText) ? artifactsText : start.ArtifactsRoot;
        var background = given.TryGetValue(BackgroundOption, out var backgroundText) ? bool.Parse(backgroundText) : start.Background;

        var loaded = new ServerConfiguration(workspace, dataRoot, port, artifacts, background, start.Online)
        {
            ConfigFile = file is null ? null : Path.GetFullPath(file)
        };
        if (loaded.Port < 1024 || loaded.Port > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        return loaded;
    }

    /// <summary>The command line as option name to value. Checked as a whole before any file is looked at.</summary>
    private static Dictionary<string, string> ReadPairs(string[] args)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        var wellFormed = args.Length % 2 == 0;
        for (var index = 0; wellFormed && index < args.Length; index += 2)
        {
            wellFormed = Array.IndexOf(OptionNames, args[index]) >= 0 && pairs.TryAdd(args[index], args[index + 1]);
        }
        if (!wellFormed) throw new ArgumentException(AppText.Get("ServerConfiguration.Text461"));
        return pairs;
    }
}

public sealed record LocalAdministratorAccess(string Address,string Key)
{
    private const int KeyLength = 64;

    public static LocalAdministratorAccess Open(string root,string address)
    {
        var file = Path.Combine(root, "admin-access.json");
        string key;
        if (File.Exists(file))
        {
            var stored = JsonSerializer.Deserialize<LocalAdministratorAccess>(File.ReadAllText(file), Wire.Json)
                ?? throw new InvalidDataException(AppText.Get("ServerConfiguration.Text463"));
            key = stored.Key;
        }
        else
        {
            key = Wire.Secret();
        }

        if (key.Length != KeyLength || !key.All(Uri.IsHexDigit))
            throw new InvalidDataException(AppText.Get("ServerConfiguration.Text463"));

        var access = new LocalAdministratorAccess(address, key);
        var content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(JsonSerializer.Serialize(access, Wire.Json));
        // The secret never exists in a file others can read, and a reader never sees a half-written file.
        OwnerOnlyFile.Write(file, content, replaceExisting: true);
        OwnerOnlyFile.Restrict(file);
        return access;
    }
}

/// <summary>Limits a secret file of the data folder to the account the server runs as (and, on Windows, Local System).</summary>
internal static class OwnerOnlyFile
{
    /// <summary>How a secret file is created: new, for this process alone, and outside Windows owner read and write only (0600) from the start.</summary>
    internal static FileStreamOptions CreateOptions()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    /// <summary>
    /// Puts a secret file in place in one step: the content goes to a restricted temporary file in the same folder, is flushed to
    /// the disk and is then moved onto the target. Returns false, leaving the target as it is, when <paramref name="replaceExisting"/>
    /// is false and the target exists (also when another process created it meanwhile). The temporary file never survives the call.
    /// </summary>
    internal static bool Write(string file, byte[] content, bool replaceExisting)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var stream = new FileStream(temporary, CreateOptions());
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Windows has no creation mode: the still empty file gets its access rules before any content is written.
                    stream.Dispose();
                    RestrictOnWindows(temporary);
                    stream = new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.None);
                }
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            finally { stream.Dispose(); }

            try { File.Move(temporary, file, overwrite: replaceExisting); }
            catch (IOException) when (!replaceExisting && File.Exists(file))
            {
                File.Delete(temporary);
                return false;
            }
            return true;
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception leftover) when (leftover is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static void Restrict(string file)
    {
        if (OperatingSystem.IsWindows()) RestrictOnWindows(file);
        else File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictOnWindows(string file)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("The process account has no security identifier.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule present in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            security.RemoveAccessRuleSpecific(present);
        foreach (var trustee in new[] { owner, system })
            security.AddAccessRule(new FileSystemAccessRule(trustee, FileSystemRights.FullControl, AccessControlType.Allow));
        info.SetAccessControl(security);
    }
}
