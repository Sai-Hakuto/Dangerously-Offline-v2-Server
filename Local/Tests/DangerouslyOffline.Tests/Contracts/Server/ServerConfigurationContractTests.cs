using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;
using DangerouslyOffline.Server;
using Xunit;

namespace DangerouslyOffline.Tests.Contracts.Server;

/// <summary>docs/contracts/server/ServerConfiguration.md and OnlineServerOptions.md (OpenCertificate): the public types called directly,
/// with synthetic files in a temporary folder.</summary>
public sealed class ServerConfigurationContractTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "edo-server-config-" + Guid.NewGuid().ToString("N"));
    public ServerConfigurationContractTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static string En(string key) => AppText.Catalog("en-US")[key];
    private string Config(string json) { var file = Path.Combine(root, "server-" + Guid.NewGuid().ToString("N") + ".json"); File.WriteAllText(file, json); return file; }
    private string AccessFile => Path.Combine(root, "admin-access.json");
    private string Current => Path.Combine(root, ProductStorage.ProductName);
    private string DefaultFolder => Path.Combine(Current, "Server");
    private ServerConfiguration LoadLocal(params string[] args) =>
        ServerConfiguration.Load(args, root, () => ProductStorage.Resolve(root, Directory.Move, _ => { }));

    // ------------------------------------------------------------------ the record

    [Fact]
    public void RecordDefaultsAndTheManagementAddress()
    {
        var configuration = new ServerConfiguration("w", "d");
        Assert.Equal(48080, configuration.Port);
        Assert.Null(configuration.ArtifactsRoot);
        Assert.False(configuration.Background);
        Assert.Null(configuration.Online);
        Assert.Null(configuration.ConfigFile);
        Assert.Equal("http://127.0.0.1:48080/api/", configuration.Address);
        Assert.Equal("http://127.0.0.1:50123/api/", (configuration with { Port = 50123 }).Address);
    }

    [Fact]
    public void SerializedFormIsCamelCaseCarriesTheAddressAndNeverTheConfigFile()
    {
        var configuration = new ServerConfiguration("w", "d", 50001, Background: true, Online: new("127.0.0.1", 50002)) { ConfigFile = "x.json" };
        var json = JsonNode.Parse(JsonSerializer.Serialize(configuration, Wire.Json))!.AsObject();
        Assert.Equal(["workspace", "dataRoot", "port", "artifactsRoot", "background", "online", "address"], json.Select(pair => pair.Key).ToArray());
        Assert.Equal("http://127.0.0.1:50001/api/", json["address"]!.GetValue<string>());
        var online = json["online"]!.AsObject();
        Assert.Equal("127.0.0.1", online["bindAddress"]!.GetValue<string>());
        Assert.Equal(50002, online["port"]!.GetValue<int>());
        Assert.True(online["enabled"]!.GetValue<bool>());
        Assert.Equal("shared", online["mode"]!.GetValue<string>());
        Assert.False(online.ContainsKey("playerLimit"));
        Assert.False(online.ContainsKey("effectiveRegistration"));
        // The integration programs write this form and the server reads it back.
        var loaded = ServerConfiguration.Load(["--config", Config(json.ToJsonString())]);
        Assert.Equal(50001, loaded.Port);
        Assert.True(loaded.Background);
        Assert.Equal(50002, loaded.Online!.Port);
    }

    // ------------------------------------------------------------------ Load: arguments

    [Theory]
    [InlineData("--config")]
    [InlineData("--port", "5000", "--background")]
    [InlineData("--bogus", "1")]
    [InlineData("--Port", "5000")]
    [InlineData("-port", "5000")]
    [InlineData("port", "5000")]
    [InlineData("--port", "5000", "--port", "5000")]
    [InlineData("--port", "5000", "--port", "5001")]
    [InlineData("--port=5000", "x")]
    [InlineData("stray")]
    public void ArgumentsMustBeKnownNameValuePairsEachGivenOnce(params string[] arguments)
    {
        var error = Assert.Throws<ArgumentException>(() => ServerConfiguration.Load(arguments));
        Assert.Equal(En("ServerConfiguration.Text461"), error.Message);
        Assert.Null(error.ParamName);
    }

    [Fact]
    public void ArgumentSyntaxIsCheckedBeforeTheConfigurationFileIsRead()
    {
        var missing = Path.Combine(root, "missing.json");
        Assert.Throws<ArgumentException>(() => ServerConfiguration.Load(["--config", missing, "--bogus", "1"]));
        Assert.Throws<FileNotFoundException>(() => ServerConfiguration.Load(["--config", missing]));
    }

    [Fact]
    public void AValueMayLookLikeAnOptionName()
    {
        var file = Config("""{"workspace":"w","dataRoot":"d"}""");
        var loaded = ServerConfiguration.Load(["--config", file, "--artifacts-root", "--port"]);
        Assert.Equal("--port", loaded.ArtifactsRoot);
    }

    // ------------------------------------------------------------------ Load: the file

    [Fact]
    public void FileMembersAreReadCaseInsensitivelyUnknownMembersAreIgnoredAndFoldersBecomeAbsolute()
    {
        var workspace = Path.Combine(root, "ws");
        var file = Config(new JsonObject
        {
            ["Workspace"] = workspace, ["DATAROOT"] = "relative-data", ["port"] = "50010", ["artifactsRoot"] = "relative-artifacts", ["background"] = true,
            ["address"] = "http://ignored.invalid/", ["configFile"] = "ignored.json", ["somethingElse"] = new JsonObject { ["a"] = 1 },
            ["online"] = new JsonObject
            {
                ["bindAddress"] = "127.0.0.1", ["port"] = 50011, ["enabled"] = false, ["mode"] = "remote-solo", ["maxPlayers"] = 1, ["unknownSwitch"] = true,
                ["economy"] = new JsonObject { ["liveStates"] = true, ["passengerLongRange"] = false },
                ["director"] = new JsonObject { ["enabled"] = false, ["seed"] = 0 },
                ["carrierSupport"] = new JsonObject { ["enabled"] = false, ["tritiumTonnes"] = 25, ["cooldownSeconds"] = 900, ["maxPositionAgeSeconds"] = 300 },
                ["registration"] = new JsonObject { ["mode"] = "off" }
            }
        }.ToJsonString());
        var loaded = ServerConfiguration.Load(["--config", file]);
        Assert.Equal(Path.GetFullPath(workspace), loaded.Workspace);
        Assert.Equal(Path.GetFullPath("relative-data"), loaded.DataRoot);                 // against the current directory
        Assert.Equal(50010, loaded.Port);                                                  // a number may be written as a string
        Assert.Equal("relative-artifacts", loaded.ArtifactsRoot);                          // kept exactly as written
        Assert.True(loaded.Background);
        Assert.Equal("http://127.0.0.1:50010/api/", loaded.Address);
        Assert.Equal(Path.GetFullPath(file), loaded.ConfigFile);
        var online = loaded.Online!;
        Assert.Equal(("127.0.0.1", 50011, false, "remote-solo", 1), (online.BindAddress, online.Port, online.Enabled, online.Mode, online.MaxPlayers));
        Assert.Equal(1, online.PlayerLimit);
        Assert.True(online.Economy!.LiveStates);
        Assert.False(online.Director!.Enabled);
        Assert.False(online.CarrierSupport!.Enabled);
    }

    [Fact]
    public void MissingMembersTakeTheRecordDefaults()
    {
        var loaded = ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d","online":{}}""")]);
        Assert.Equal(48080, loaded.Port);
        Assert.False(loaded.Background);
        Assert.Null(loaded.ArtifactsRoot);
        var online = loaded.Online!;
        Assert.Equal(("0.0.0.0", 48081, true, "shared"), (online.BindAddress, online.Port, online.Enabled, online.Mode));
        Assert.Null(online.MaxPlayers);
        Assert.Equal(32, online.PlayerLimit);
        Assert.Null(online.Registration);
        Assert.Null(online.Economy);
        Assert.Null(ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d"}""")]).Online);
    }

    [Fact]
    public void LoadDoesNotValidateTheOnlineSection()
    {
        var loaded = ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d","online":{"bindAddress":"not-an-address","port":1,"mode":"bogus"}}""")]);
        Assert.Equal("not-an-address", loaded.Online!.BindAddress);
        Assert.Throws<InvalidDataException>(() => loaded.Online.Validate());
    }

    [Fact]
    public void BrokenConfigurationFiles()
    {
        var empty = Assert.Throws<InvalidDataException>(() => ServerConfiguration.Load(["--config", Config("null")]));
        Assert.Equal(En("ServerConfiguration.Text462"), empty.Message);
        Assert.Throws<JsonException>(() => ServerConfiguration.Load(["--config", Config("{")]));
        Assert.Throws<JsonException>(() => ServerConfiguration.Load(["--config", Config("")]));
        Assert.Throws<JsonException>(() => ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d",}""")]));       // no trailing commas
        Assert.Throws<JsonException>(() => ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d","port":"x"}""")]));
        Assert.Throws<JsonException>(() => ServerConfiguration.Load(["--config", Config("[]")]));
        Assert.Throws<FileNotFoundException>(() => ServerConfiguration.Load(["--config", Path.Combine(root, "absent.json")]));
        Assert.Throws<DirectoryNotFoundException>(() => ServerConfiguration.Load(["--config", Path.Combine(root, "absent", "server.json")]));
        // A file without the two folders cannot be completed.
        Assert.Throws<ArgumentNullException>(() => ServerConfiguration.Load(["--config", Config("{}")]));
        Assert.Throws<ArgumentNullException>(() => ServerConfiguration.Load(["--config", Config("""{"workspace":"w"}""")]));
    }

    // ------------------------------------------------------------------ Load: overrides and the port rule

    [Fact]
    public void CommandLineValuesReplaceFileValues()
    {
        var file = Config("""{"workspace":"file-ws","dataRoot":"file-data","port":50020,"artifactsRoot":"file-artifacts","background":true}""");
        var workspace = Path.Combine(root, "cli-ws");
        var loaded = ServerConfiguration.Load(["--background", "false", "--artifacts-root", "cli-artifacts", "--port", "50021", "--data-root", "cli-data", "--workspace", workspace, "--config", file]);
        Assert.Equal(Path.GetFullPath(workspace), loaded.Workspace);
        Assert.Equal(Path.GetFullPath("cli-data"), loaded.DataRoot);
        Assert.Equal(50021, loaded.Port);
        Assert.Equal("cli-artifacts", loaded.ArtifactsRoot);
        Assert.False(loaded.Background);
        Assert.Equal(Path.GetFullPath(file), loaded.ConfigFile);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    public void BackgroundValuesAreTheFrameworkBooleanWords(string text, bool expected)
        => Assert.Equal(expected, ServerConfiguration.Load(["--config", Config("""{"workspace":"w","dataRoot":"d"}"""), "--background", text]).Background);

    [Fact]
    public void BadOverrideValues()
    {
        var file = Config("""{"workspace":"w","dataRoot":"d"}""");
        Assert.Throws<FormatException>(() => ServerConfiguration.Load(["--config", file, "--background", "yes"]));
        Assert.Throws<FormatException>(() => ServerConfiguration.Load(["--config", file, "--background", "1"]));
        Assert.Throws<FormatException>(() => ServerConfiguration.Load(["--config", file, "--port", "abc"]));
        Assert.Throws<FormatException>(() => ServerConfiguration.Load(["--config", file, "--port", "50000.0"]));
        Assert.Throws<OverflowException>(() => ServerConfiguration.Load(["--config", file, "--port", "99999999999"]));
        Assert.Equal(50030, ServerConfiguration.Load(["--config", file, "--port", " 50030 "]).Port);
    }

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void ThePortMustBeUnprivilegedWhereverItCameFrom(int port, bool accepted)
    {
        var fromFile = Config("{\"workspace\":\"w\",\"dataRoot\":\"d\",\"port\":" + port + "}");
        var plain = Config("""{"workspace":"w","dataRoot":"d"}""");
        if (accepted)
        {
            Assert.Equal(port, ServerConfiguration.Load(["--config", fromFile]).Port);
            Assert.Equal(port, ServerConfiguration.Load(["--config", plain, "--port", port.ToString()]).Port);
            return;
        }
        Assert.Equal("Port", Assert.Throws<ArgumentOutOfRangeException>(() => ServerConfiguration.Load(["--config", fromFile])).ParamName);
        Assert.Equal("Port", Assert.Throws<ArgumentOutOfRangeException>(() => ServerConfiguration.Load(["--config", plain, "--port", port.ToString()])).ParamName);
    }

    [Fact]
    public void WithoutAConfigurationFileTheDefaultsAreTheLocalApplicationDataFolders()
    {
        var loaded = LoadLocal();
        Assert.Equal(Path.Combine(Current, "Offline"), loaded.Workspace);
        Assert.Equal(DefaultFolder, loaded.DataRoot);
        Assert.Equal(48080, loaded.Port);
        Assert.Null(loaded.Online);
        Assert.Null(loaded.ConfigFile);
        Assert.False(loaded.Background);
        var workspace = Path.Combine(root, "only-cli");
        var overridden = LoadLocal("--workspace", workspace, "--port", "50040");
        Assert.Equal((Path.GetFullPath(workspace), DefaultFolder, 50040), (overridden.Workspace, overridden.DataRoot, overridden.Port));
        Assert.Null(overridden.ConfigFile);
    }

    [Fact]
    public void ASecondLegacyTreeCannotRedirectTheCurrentConfigToTheOldSave()
    {
        var old = Path.Combine(root, ProductStorage.LegacyName, "Server");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(DefaultFolder);
        var original = new ServerConfiguration(Path.Combine(old, "Workspace"), old);
        var text = JsonSerializer.Serialize(original, Wire.Json);
        File.WriteAllText(Path.Combine(old, "server.json"), text);
        File.WriteAllText(Path.Combine(DefaultFolder, "server.json"), text);
        var current = LoadLocal();
        Assert.Equal(DefaultFolder, current.DataRoot);
        Assert.Equal(Path.Combine(DefaultFolder, "Workspace"), current.Workspace);
        Assert.Equal(old, LoadLocal("--config", Path.Combine(old, "server.json")).DataRoot);
        Assert.Equal(text, File.ReadAllText(Path.Combine(old, "server.json")));
    }

    [Fact]
    public void MovedConfigurationKeepsItsBytesAndFindsItsWorkspaceOnRestartAndRollback()
    {
        var old = Path.Combine(root, ProductStorage.LegacyName);
        var data = Path.Combine(old, "Server");
        var file = Path.Combine(data, "server.json");
        var original = new ServerConfiguration(Path.Combine(data, "Workspace"), data, ArtifactsRoot: root);
        Directory.CreateDirectory(original.Workspace);
        File.WriteAllText(file, JsonSerializer.Serialize(original, Wire.Json));
        var before = File.ReadAllBytes(file);
        File.WriteAllText(Path.Combine(original.Workspace, "state.json"), "previous save");
        Assert.Equal(data, LoadLocal("--config", file).DataRoot);
        Assert.False(Directory.Exists(Current));
        foreach (var config in new[] { LoadLocal(), LoadLocal(), LoadLocal("--config", file) })
        {
            Assert.Equal(DefaultFolder, config.DataRoot);
            Assert.Equal(root, config.ArtifactsRoot);
            Assert.Equal("previous save", File.ReadAllText(Path.Combine(config.Workspace, "state.json")));
            Assert.Equal(before, File.ReadAllBytes(config.ConfigFile!));
        }
        Directory.Move(Current, old);
        Assert.Equal(original.Workspace, LoadLocal("--config", file).Workspace);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    // ------------------------------------------------------------------ LocalAdministratorAccess.Open

    [Fact]
    public void FirstOpenCreatesAKeyAndLaterOpensKeepItButRewriteTheAddress()
    {
        var first = LocalAdministratorAccess.Open(root, "http://127.0.0.1:50050/api/");
        Assert.Equal("http://127.0.0.1:50050/api/", first.Address);
        Assert.Matches("^[0-9a-f]{64}$", first.Key);
        var file = AccessFile;
        var stored = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal(["address", "key"], stored.Select(pair => pair.Key).ToArray());
        Assert.Equal(first.Key, stored["key"]!.GetValue<string>());
        Assert.Equal(first.Address, stored["address"]!.GetValue<string>());
        Assert.DoesNotContain('\n', File.ReadAllText(file));
        Assert.NotEqual(0xEF, File.ReadAllBytes(file)[0]);

        var second = LocalAdministratorAccess.Open(root, "http://127.0.0.1:50051/api/");
        Assert.Equal(first.Key, second.Key);
        Assert.Equal("http://127.0.0.1:50051/api/", second.Address);
        Assert.Equal("http://127.0.0.1:50051/api/", JsonNode.Parse(File.ReadAllText(file))!["address"]!.GetValue<string>());

        var other = Path.Combine(root, "other");
        Directory.CreateDirectory(other);
        Assert.NotEqual(first.Key, LocalAdministratorAccess.Open(other, "a").Key);
    }

    [Fact]
    public void AnExistingKeyIsAcceptedInEitherLetterCaseAndKeptAsWritten()
    {
        var key = new string('A', 32) + new string('f', 16) + "0123456789abcdef";
        File.WriteAllText(Path.Combine(root, "admin-access.json"), new JsonObject { ["ADDRESS"] = "old", ["Key"] = key, ["extra"] = 1 }.ToJsonString());
        var access = LocalAdministratorAccess.Open(root, "new");
        Assert.Equal(key, access.Key);
        var stored = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "admin-access.json")))!.AsObject();
        Assert.Equal(["address", "key"], stored.Select(pair => pair.Key).ToArray());
        Assert.Equal("new", stored["address"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"address":"a","key":"abc"}""")]
    [InlineData("""{"address":"a","key":"zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz"}""")]
    [InlineData("""{"address":"a","key":"00000000000000000000000000000000000000000000000000000000000000000"}""")]
    [InlineData("""{"address":"a","key":""}""")]
    public void AnEmptyFileOrAKeyThatIsNotSixtyFourHexDigitsIsRefusedAndLeftAlone(string content)
    {
        var file = AccessFile;
        File.WriteAllText(file, content);
        var error = Assert.Throws<InvalidDataException>(() => LocalAdministratorAccess.Open(root, "http://127.0.0.1:50052/api/"));
        Assert.Equal(En("ServerConfiguration.Text463"), error.Message);
        Assert.Equal(content, File.ReadAllText(file));
    }

    [Fact]
    public void OtherBrokenAccessFilesFailWithTheParserOrANullFailure()
    {
        var file = AccessFile;
        File.WriteAllText(file, "{");
        Assert.Throws<JsonException>(() => LocalAdministratorAccess.Open(root, "a"));
        File.WriteAllText(file, """{"address":"a"}""");
        Assert.Throws<NullReferenceException>(() => LocalAdministratorAccess.Open(root, "a"));
        Assert.Throws<DirectoryNotFoundException>(() => LocalAdministratorAccess.Open(Path.Combine(root, "absent"), "a"));
    }

    [Fact]
    public void TheAccessFileIsPrivateToTheAccountOnUnix()
    {
        if (OperatingSystem.IsWindows()) return;
        LocalAdministratorAccess.Open(root, "a");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(root, "admin-access.json")));
    }

    [Fact]
    public void TheAccessFileGrantsOnlyTheAccountAndSystemOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        LocalAdministratorAccess.Open(root, "a");
        AssertPrivateWindowsFile(Path.Combine(root, "admin-access.json"));
    }

    // ------------------------------------------------------------------ secret files: creation mode and atomic writing (changed after 2026-11-19 review)

    private string[] TemporaryFiles() => Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories);

    [Fact]
    public void SecretFilesAreOwnerOnlyFromTheirCreation()
    {
        var options = OwnerOnlyFile.CreateOptions();
        Assert.Equal((FileMode.CreateNew, FileAccess.Write, FileShare.None), (options.Mode, options.Access, options.Share));
        LocalAdministratorAccess.Open(root, "a");
        using var certificate = new OnlineServerOptions("127.0.0.1", 50066).OpenCertificate(root);
        var pfx = Path.Combine(root, "game-server.pfx");
        if (OperatingSystem.IsWindows())
        {
            // Windows has no creation mode (setting one throws there): the temporary file gets the two-rule access list while it is
            // still empty, and the list travels with the file when it is moved into place. The suite runs on Windows; the 0600
            // assertions below run when it is run on Linux.
            Assert.Null(options.UnixCreateMode);
            AssertPrivateWindowsFile(AccessFile);
            AssertPrivateWindowsFile(pfx);
            return;
        }
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(ownerOnly, options.UnixCreateMode);
        // A file made with these options is 0600 before anything restricts it afterwards.
        var probe = Path.Combine(root, "probe.secret");
        using (new FileStream(probe, options)) Assert.Equal(ownerOnly, File.GetUnixFileMode(probe));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(AccessFile));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(pfx));
    }

    [Fact]
    public void TheWriterAloneLeavesAPrivateFileAndNoTemporaryFile()
    {
        // OwnerOnlyFile.Write without the Restrict step that follows it in both callers: the moved file is already private.
        var file = Path.Combine(root, "written.secret");
        Assert.True(OwnerOnlyFile.Write(file, [1, 2, 3], replaceExisting: true));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(file));
        AssertPrivateWindowsFile(file);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.True(OwnerOnlyFile.Write(file, [4, 5], replaceExisting: true));
        Assert.Equal([4, 5], File.ReadAllBytes(file));
        AssertPrivateWindowsFile(file);
        Assert.Equal([file], Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void AFileThatAppearedMeanwhileIsKeptWhenTheWriterMayNotReplace()
    {
        // The certificate store is written with replaceExisting false: a store another process created first stays untouched.
        var file = Path.Combine(root, "game-server.pfx");
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.False(OwnerOnlyFile.Write(file, [9, 9, 9, 9], replaceExisting: false));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(file));
        Assert.Equal([file], Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void AFailedWriteRemovesItsTemporaryFileAndLeavesTheTargetAlone()
    {
        var blocked = Path.Combine(root, "blocked");
        Directory.CreateDirectory(blocked);                                                       // a folder where the file should go: the move fails
        Assert.ThrowsAny<Exception>(() => OwnerOnlyFile.Write(blocked, [1], replaceExisting: true));
        Assert.True(Directory.Exists(blocked));
        Assert.Equal([blocked], Directory.GetFileSystemEntries(root));
        Assert.Throws<DirectoryNotFoundException>(() => OwnerOnlyFile.Write(Path.Combine(root, "absent", "x"), [1], replaceExisting: true));
    }

    [Fact]
    public void RepeatedOpensLeaveExactlyTheThreeFilesOfTheDataRoot()
    {
        for (var run = 0; run < 3; run++)
        {
            LocalAdministratorAccess.Open(root, "http://127.0.0.1:5007" + run + "/api/");
            using var certificate = new OnlineServerOptions("127.0.0.1", 50067).OpenCertificate(root);
        }
        Assert.Empty(TemporaryFiles());
        Assert.Equal(["admin-access.json", "game-client.json", "game-server.pfx"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
    }

    private static void AssertPrivateWindowsFile(string file)
    {
        if (!OperatingSystem.IsWindows()) return;
        var security = new FileInfo(file).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>().ToArray();
        var expected = new[] { System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value, new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null).Value };
        Assert.Equal(expected.Order().ToArray(), rules.Select(rule => rule.IdentityReference.Value).Order().ToArray());
        Assert.All(rules, rule =>
        {
            Assert.Equal(System.Security.AccessControl.AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(System.Security.AccessControl.FileSystemRights.FullControl, rule.FileSystemRights);
            Assert.False(rule.IsInherited);
        });
    }

    // ------------------------------------------------------------------ OnlineServerOptions.OpenCertificate

    [Fact]
    public void FirstOpenCreatesTheCertificateAndTheClientProfileLaterOpensReuseIt()
    {
        var options = new OnlineServerOptions("127.0.0.1", 50060);
        var before = DateTimeOffset.UtcNow;
        using var certificate = options.OpenCertificate(root);
        var pfx = Path.Combine(root, "game-server.pfx");
        Assert.True(File.Exists(pfx));
        Assert.True(certificate.HasPrivateKey);
        Assert.Equal("CN=DangerouslyOffline private server", certificate.Subject);
        Assert.Equal(certificate.Subject, certificate.Issuer);
        using (var rsa = certificate.GetRSAPublicKey()!) Assert.Equal(3072, rsa.KeySize);
        Assert.Equal("sha256RSA", certificate.SignatureAlgorithm.FriendlyName, ignoreCase: true);
        // Valid from five minutes before creation for five years.
        Assert.InRange(certificate.NotBefore.ToUniversalTime(), before.AddMinutes(-6).UtcDateTime, before.AddMinutes(-4).UtcDateTime);
        Assert.InRange(certificate.NotAfter.ToUniversalTime(), before.AddYears(5).AddMinutes(-1).UtcDateTime, before.AddYears(5).AddMinutes(1).UtcDateTime);
        var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single();
        Assert.True(constraints.Critical);
        Assert.False(constraints.CertificateAuthority);
        Assert.False(constraints.HasPathLengthConstraint);
        var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().Single();
        Assert.True(usage.Critical);
        Assert.Equal(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, usage.KeyUsages);
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Equal(["localhost"], names.EnumerateDnsNames().ToArray());
        Assert.Equal(["127.0.0.1"], names.EnumerateIPAddresses().Select(address => address.ToString()).ToArray());
        Assert.Equal(3, certificate.Extensions.Count);

        var profileFile = Path.Combine(root, "game-client.json");
        var profile = JsonNode.Parse(File.ReadAllText(profileFile))!.AsObject();
        Assert.Equal(["address", "certificateSha256"], profile.Select(pair => pair.Key).ToArray());
        Assert.Equal("https://127.0.0.1:50060/game/", profile["address"]!.GetValue<string>());
        var pin = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
        Assert.Equal(pin, profile["certificateSha256"]!.GetValue<string>());
        Assert.DoesNotContain('\n', File.ReadAllText(profileFile));

        // The stored file is a PKCS#12 store without a password that holds the same certificate.
        using (var stored = X509CertificateLoader.LoadPkcs12FromFile(pfx, null, X509KeyStorageFlags.EphemeralKeySet)) Assert.Equal(certificate.RawData, stored.RawData);

        var bytes = File.ReadAllBytes(pfx);
        File.Delete(profileFile);
        using var again = new OnlineServerOptions("0.0.0.0", 50061).OpenCertificate(root);
        Assert.Equal(certificate.RawData, again.RawData);
        Assert.Equal(bytes, File.ReadAllBytes(pfx));
        var rewritten = JsonNode.Parse(File.ReadAllText(profileFile))!;
        Assert.Equal("https://localhost:50061/game/", rewritten["address"]!.GetValue<string>());      // the any-address is advertised as localhost
        Assert.Equal(pin, rewritten["certificateSha256"]!.GetValue<string>());
        using var named = new OnlineServerOptions("192.0.2.7", 50062).OpenCertificate(root);
        Assert.Equal("https://192.0.2.7:50062/game/", JsonNode.Parse(File.ReadAllText(profileFile))!["address"]!.GetValue<string>());
        AssertPrivateWindowsFile(pfx);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(pfx));
    }

    [Fact]
    public void AnExistingCertificateFileIsLoadedAsItIsAndKeepsItsPin()
    {
        // A deployed server already has game-server.pfx (made by an earlier build); players pinned its SHA-256.
        // The server must present exactly that certificate and never regenerate or rewrite the file.
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=earlier build", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddYears(2));
        var pfx = Path.Combine(root, "game-server.pfx");
        File.WriteAllBytes(pfx, made.Export(X509ContentType.Pkcs12));
        var bytes = File.ReadAllBytes(pfx);
        var expected = Convert.ToHexStringLower(SHA256.HashData(made.RawData));

        using var loaded = new OnlineServerOptions("127.0.0.1", 50063).OpenCertificate(root);
        Assert.Equal(made.RawData, loaded.RawData);
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(bytes, File.ReadAllBytes(pfx));
        var profile = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "game-client.json")))!;
        Assert.Equal(expected, profile["certificateSha256"]!.GetValue<string>());
    }

    [Fact]
    public void EveryDataRootGetsItsOwnCertificate()
    {
        var other = Path.Combine(root, "other");
        Directory.CreateDirectory(other);
        using var first = new OnlineServerOptions("127.0.0.1", 50063).OpenCertificate(root);
        using var second = new OnlineServerOptions("127.0.0.1", 50063).OpenCertificate(other);
        Assert.NotEqual(first.RawData, second.RawData);
    }

    [Fact]
    public void InvalidOptionsAreRefusedBeforeAnyFileIsTouched()
    {
        var port = Assert.Throws<InvalidDataException>(() => new OnlineServerOptions("127.0.0.1", 80).OpenCertificate(root));
        Assert.Equal(En("OnlineServerOptions.Text456"), port.Message);
        Assert.Equal(En("OnlineServerOptions.Text456"), Assert.Throws<InvalidDataException>(() => new OnlineServerOptions("::1", 50064).OpenCertificate(root)).Message);
        Assert.Equal(En("OnlineServerOptions.Text456"), Assert.Throws<InvalidDataException>(() => new OnlineServerOptions("localhost", 50064).OpenCertificate(root)).Message);
        Assert.Equal("Invalid game server mode or session limit.", Assert.Throws<InvalidDataException>(() => new OnlineServerOptions("127.0.0.1", 50064, Mode: "remote-solo", MaxPlayers: 2).OpenCertificate(root)).Message);
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void AStoredFileThatIsNotACertificateStoreFailsAndIsNotReplaced()
    {
        var pfx = Path.Combine(root, "game-server.pfx");
        File.WriteAllBytes(pfx, [1, 2, 3]);
        Assert.ThrowsAny<CryptographicException>(() => new OnlineServerOptions("127.0.0.1", 50065).OpenCertificate(root));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(pfx));
        Assert.False(File.Exists(Path.Combine(root, "game-client.json")));
        Assert.Throws<DirectoryNotFoundException>(() => new OnlineServerOptions("127.0.0.1", 50065).OpenCertificate(Path.Combine(root, "absent")));
    }
}
