using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace DangerouslyOffline.Client;

// Name, size and content hash of one file.
public sealed record FileEvidence(
    string Name, long Length, string Sha256);

// Minimal classification of an executable's headers.
public sealed record PeEvidence(
    string Machine, string Format, bool Valid);

/// <summary>What one product folder declares and contains.</summary>
public sealed record ProductInspection(
    string Directory,
    string? Name,
    string? Version,
    string? Executable,
    FileEvidence? ExecutableEvidence,
    PeEvidence? Pe,
    IReadOnlyList<FileEvidence> Dictionaries,
    IReadOnlyList<string> AppConfigSections,
    IReadOnlyList<string> ServiceHosts,
    IReadOnlyList<string> Warnings,
    FileEvidence? VersionInfoEvidence = null,
    FileEvidence? AppConfigEvidence = null);

/// <summary>Read-only evidence about a game installation folder.</summary>
public sealed record InstallationInspection(
    string Kind,
    DateTimeOffset InspectedAt,
    string Directory,
    bool LauncherPresent,
    IReadOnlyList<ProductInspection> Products,
    IReadOnlyList<string> Warnings);

// Looks at an installation without starting, changing or deleting anything. Only hashes, declared names,
// header kinds, section names and host names leave this class: never secrets, full addresses or raw settings.
public sealed class GameInstallationInspector {
    private const string LauncherFile = "EDLaunch.exe";
    private const string ProductsFolder = "Products";
    private const string VersionFile = "VersionInfo.txt";
    private const string ConfigurationFile = "AppConfig.xml";
    private const string DictionaryPattern = "OodleDictionary*";
    private const int DosHeaderLength = 64;
    private const int NewHeaderOffsetAt = 60;
    private const int NewHeaderProbeLength = 26;
    private static readonly string[] SecretAttributeHints = ["token", "password", "key"];

    public async Task<InstallationInspection> InspectAsync(
        string gameDirectory, CancellationToken cancellationToken = default) {
        var folder = LocalPaths.Directory(gameDirectory);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(AppText.Get("GameInstallationInspector.Text017"));

        List<ProductInspection> found = [];
        List<string> notes = [];
        var productsRoot = Path.Combine(folder, ProductsFolder);
        if (!Directory.Exists(productsRoot)) notes.Add(AppText.Get("GameInstallationInspector.Text018"));
        else foreach (var productFolder in Directory.GetDirectories(productsRoot).Order(StringComparer.OrdinalIgnoreCase))
            found.Add(await InspectProductAsync(productFolder, cancellationToken).ConfigureAwait(false));

        return new InstallationInspection("elite-installation-evidence", DateTimeOffset.UtcNow, folder,
            File.Exists(Path.Combine(folder, LauncherFile)), found, notes);
    }

    /// <summary>Opens an existing local file for reading while other processes may still write or remove it.</summary>
    internal static FileStream OpenRead(string file)
        => new(LocalPaths.FilePath(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>True when <paramref name="path"/> lies strictly below <paramref name="root"/> by text comparison.</summary>
    internal static bool IsWithin(string root, string path) {
        var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<FileEvidence> InspectFileAsync(
        string file, CancellationToken cancel) {
        await using var content = OpenRead(file);
        var size = content.Length;
        var digest = await SHA256.HashDataAsync(content, cancel).ConfigureAwait(false);
        return new FileEvidence(Path.GetFileName(file), size, Convert.ToHexStringLower(digest));
    }

    private static async Task<ProductInspection> InspectProductAsync(string productFolder, CancellationToken cancel) {
        List<string> notes = [];

        // 1. What the product declares about itself.
        string? name = null;
        string? version = null;
        string? program = null;
        FileEvidence? versionEvidence = null;
        var versionFile = Path.Combine(productFolder, VersionFile);
        if (!File.Exists(versionFile)) notes.Add(AppText.Get("GameInstallationInspector.Text020"));
        else {
            versionEvidence = await InspectFileAsync(versionFile, cancel).ConfigureAwait(false);
            using var declared = await ParseJsonOrNullAsync(versionFile, cancel).ConfigureAwait(false);
            if (declared is null) notes.Add(AppText.Get("GameInstallationInspector.Text019"));
            else {
                name = DeclaredText(declared.RootElement, "name");
                version = DeclaredText(declared.RootElement, "Version");
                program = DeclaredText(declared.RootElement, "executable");
            }
        }

        // 2. The program it names, when that stays inside the product folder.
        FileEvidence? programEvidence = null;
        PeEvidence? headers = null;
        var target = string.IsNullOrWhiteSpace(program) ? null : Path.GetFullPath(program, productFolder);
        if (target is null) { }
        else if (!IsWithin(productFolder, target)) {
            notes.Add(AppText.Get("GameInstallationInspector.Text021"));
            program = null;
        } else if (!File.Exists(target)) notes.Add(AppText.Get("GameInstallationInspector.Text022"));
        else {
            programEvidence = await InspectFileAsync(target, cancel).ConfigureAwait(false);
            headers = await ClassifyHeadersAsync(target, cancel).ConfigureAwait(false);
        }

        // 3. Dictionary files next to it.
        List<FileEvidence> dictionaryFiles = [];
        foreach (var dictionary in Directory.GetFiles(productFolder, DictionaryPattern, SearchOption.TopDirectoryOnly).Order())
            dictionaryFiles.Add(await InspectFileAsync(dictionary, cancel).ConfigureAwait(false));

        // 4. Section names and service hosts of its configuration.
        List<string> sectionNames = [];
        List<string> hosts = [];
        FileEvidence? configurationEvidence = null;
        var configurationFile = Path.Combine(productFolder, ConfigurationFile);
        if (File.Exists(configurationFile)) {
            configurationEvidence = await InspectFileAsync(configurationFile, cancel).ConfigureAwait(false);
            var configuration = await ParseXmlOrNullAsync(configurationFile, cancel).ConfigureAwait(false);
            if (configuration is null) notes.Add(AppText.Get("GameInstallationInspector.Text023"));
            else if (configuration.Root is { } top) {
                sectionNames.AddRange(top.Elements().Select(section => section.Name.LocalName).Distinct());
                hosts.AddRange(top.DescendantsAndSelf().Attributes().Select(SafeHost).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
            }
        }

        return new ProductInspection(Path.GetFileName(productFolder), name, version, program, programEvidence, headers,
            dictionaryFiles, sectionNames, hosts, notes, versionEvidence, configurationEvidence);
    }

    private static async Task<JsonDocument?> ParseJsonOrNullAsync(string file, CancellationToken cancel) {
        await using var content = OpenRead(file);
        try { return await JsonDocument.ParseAsync(content, default, cancel).ConfigureAwait(false); }
        catch (JsonException) { return null; }
    }

    private static async Task<XDocument?> ParseXmlOrNullAsync(string file, CancellationToken cancel) {
        await using var content = OpenRead(file);
        try { return await XDocument.LoadAsync(content, LoadOptions.None, cancel).ConfigureAwait(false); }
        catch (XmlException) { return null; }
    }

    // Deliberately unguarded against a root that is not an object: that case surfaces as the framework's error.
    private static string? DeclaredText(JsonElement root, string member)
        => root.TryGetProperty(member, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

    // Only the host of a web address is ever taken, and never from an attribute whose name hints at a credential.
    private static string? SafeHost(XAttribute attribute) {
        var label = attribute.Name.LocalName;
        foreach (var hint in SecretAttributeHints)
            if (label.Contains(hint, StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(attribute.Value, UriKind.Absolute, out var address)) return null;
        return address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps ? address.Host : null;
    }

    private static async Task<PeEvidence> ClassifyHeadersAsync(string file, CancellationToken cancel) {
        var unknown = new PeEvidence("unknown", "unknown", false);
        await using var image = OpenRead(file);

        var dos = new byte[DosHeaderLength];
        if (await image.ReadAtLeastAsync(dos, dos.Length, false, cancel).ConfigureAwait(false) < dos.Length) return unknown;
        if (dos[0] != (byte)'M' || dos[1] != (byte)'Z') return unknown;

        var offset = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(NewHeaderOffsetAt));
        if (offset < DosHeaderLength || offset > image.Length - NewHeaderProbeLength) return unknown;

        var probe = new byte[NewHeaderProbeLength];
        image.Position = offset;
        if (await image.ReadAtLeastAsync(probe, probe.Length, false, cancel).ConfigureAwait(false) < probe.Length) return unknown;
        if (!probe.AsSpan(0, 4).SequenceEqual("PE\0\0"u8)) return unknown;

        var machine = BinaryPrimitives.ReadUInt16LittleEndian(probe.AsSpan(4));
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(probe.AsSpan(24));
        return new PeEvidence(
            machine switch { 0x8664 => "AMD64", 0x014C => "I386", 0xAA64 => "ARM64", _ => "0x" + machine.ToString("x4") },
            magic switch { 0x020B => "PE32+", 0x010B => "PE32", _ => "unknown" },
            true);
    }
}
