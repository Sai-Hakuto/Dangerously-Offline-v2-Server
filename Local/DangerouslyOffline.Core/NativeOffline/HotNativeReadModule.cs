using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Host side of the replaceable business module: a NativeAOT library published under the workspace folder native-business together
/// with a manifest (active.json). The manifest is looked at on every call; a changed one is validated as a whole and only then
/// switched to. Only UTF-8 JSON in native buffers crosses the boundary: the module allocates each reply and the host hands it back to
/// the module's free function exactly once. Contract: docs/contracts/core-data/HotNativeReadModule.md.
/// </summary>
internal sealed unsafe partial class HotNativeReadModule
{
    private const string Component = "business.hotload";
    private const string RoutePrefix = "/2.0/elite/", CarrierPrefix = RoutePrefix + "fleetcarrier/";
    private const int LargestManifest = 64 * 1024, LargestLibrary = 64 * 1024 * 1024, MostGenerations = 128;
    private const int LargestSmallMessage = 64 * 1024, LargestLargeMessage = 8 * 1024 * 1024;

    /// <summary>Routes a module may never claim: they bind identity, session cryptography or the authoritative save, or belong to a
    /// service of the fixed host. Paths below <see cref="RoutePrefix"/>.</summary>
    private static readonly HashSet<string> HostOwned = new(StringComparer.Ordinal)
    {
        "user", "user/login", "user/logout", "commander/login", "commander/logout", "commander/savegame", "server/list",
        "starsystem/key", "inbox", "inbox/read", "commander/ship/transfer", "shipyard/modules/transfer",
        "starsystem/dailydigest_part", "starsystem/thargoiddailydigest", "survey/info", "commander/avatarslots", "commander/avatar",
        "comms/login", "crafting/engineer/progression", "crafting/engineer", "crafting/engineer/pin", "crafting/specials",
        "crafting/engineer/remove", "crafting/quest/contribute", "squadron/member/info", "squadron/member/list",
        "squadron/management/info", "squadron/bank/state", "squadron/news/list", "squadron/news/feats",
        "crafting/engineer/craft", "resources/permits", "mission/cargodepot/state", "mission/cargodepot/collect",
        "mission/cargodepot/deliver", "fleetcarrier/vendor/list", "fleetcarrier/vendor/buy",
        "fleetcarrier/crew/jobspecifications", "squadron/season/list", "squadron/configure", "bodysite/state",
        "shipyard/livery/name", "commander/dlc"
    };
    /// <summary>The only fleet carrier reads a module may claim.</summary>
    private static readonly HashSet<string> CarrierReads = new(StringComparer.Ordinal) { "system", "info", "galaxymap", "systemmap" };

    /// <summary>One library that was mapped into the process. It is never unmapped and never changes.</summary>
    private sealed class Generation
    {
        internal required string Name { get; init; }
        internal required string File { get; init; }
        internal required string Digest { get; init; }
        internal required HashSet<string> Operations { get; init; }
        internal required SortedSet<int> RpcMethods { get; init; }
        internal required bool SaveAbi { get; init; }
        /// <summary>Held open so the mapped file cannot be replaced or deleted.</summary>
        internal required FileStream Pin { get; init; }
        internal delegate* unmanaged<byte*, int, byte**, int*, int> Read;
        internal delegate* unmanaged<byte*, int, byte**, int*, int> Rpc;
        internal delegate* unmanaged<byte*, int, byte**, int*, int> Save;
        internal delegate* unmanaged<byte*, void> Release;

        internal bool Matches(string digest, string name, HashSet<string> operations, SortedSet<int> rpcMethods, bool saveAbi)
            => Digest == digest && Name == name && Operations.SetEquals(operations) && RpcMethods.SetEquals(rpcMethods) && SaveAbi == saveAbi;
    }

    private readonly string folder;
    private readonly string manifestFile;
    private readonly object gate = new();
    private readonly Dictionary<string, Generation> generations = new(StringComparer.OrdinalIgnoreCase);
    private Generation? active;
    private string? acceptedManifest;
    private string? refusedManifest;

    internal HotNativeReadModule(string workspace)
    {
        folder = Path.Combine(Path.GetFullPath(workspace), "native-business");
        manifestFile = Path.Combine(folder, "active.json");
        lock (gate) FollowManifest(startingUp: true);
    }

    internal NativeDataReply? Invoke(AccountState account,string method,string operation,IReadOnlyDictionary<string,string> fields,byte[] body)
    {
        if (method != "GET" || !Admissible(operation)) return null;
        lock (gate)
        {
            FollowManifest(startingUp: false);
            if (active is not { } generation || !generation.Operations.Contains(operation)) return null;

            // The request is judged only once a module claims the operation.
            NativeProfileData.OwnCommander(account, fields);
            NativeProfileData.NoBody(body);
            var save = account.NativeSave ?? throw new NativeDataException(409, "A complete local commander is required.");
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in fields)
                if (!Identity(name)) query[name] = value;
            var request = JsonSerializer.SerializeToUtf8Bytes(
                new NativeReadModuleRequest(1, operation, query, save.Profile.CurrentSystem, save.Profile.LoanCeiling), NativeReadModuleJson.Default.NativeReadModuleRequest);
            if (request.Length > LargestSmallMessage) throw new NativeDataException(413, "Read module request exceeds its bound.");

            byte* answer = null;
            try
            {
                var length = 0;
                var result = Call(generation.Read, request, &answer, &length);
                if (Declined(result, answer, length)) return null;
                if (answer == null || length < 1 || length > LargestLargeMessage) throw new InvalidDataException("The read module returned a reply outside its bounds.");
                var reply = JsonSerializer.Deserialize(new ReadOnlySpan<byte>(answer, length), NativeReadModuleJson.Default.NativeReadModuleReply)
                    ?? throw new InvalidDataException("The read module returned an empty reply.");
                if (result != 0 || reply.Protocol != 1 || reply.Status is < 200 or > 599 || reply.Payload is null || reply.ErrorType is not null)
                {
                    OfflineDiagnostics.Current?.Write("error", Component, "module.invoke.failed", "The business module could not answer a read.",
                        new Dictionary<string, string?>
                        {
                            ["generation"] = generation.Name, ["path"] = operation, ["exceptionType"] = reply.ErrorType, ["error"] = reply.Error, ["stackTrace"] = reply.StackTrace
                        });
                    throw new NativeDataException(500, "The active local read handler failed; inspect business.hotload diagnostics.");
                }
                OfflineDiagnostics.Current?.Write("debug", Component, "module.reply", "The business module answered a read.",
                    new Dictionary<string, string?> { ["generation"] = generation.Name, ["path"] = operation, ["httpStatus"] = reply.Status.ToString() });
                return new NativeDataReply(reply.Status, reply.Payload);
            }
            catch (Exception failure) when (failure is InvalidDataException or JsonException or ArgumentException)
            {
                OfflineDiagnostics.Current?.Write("error", Component, "module.contract.failed", "The business module broke the read contract.",
                    new Dictionary<string, string?> { ["generation"] = generation.Name, ["path"] = operation }, failure);
                throw new NativeDataException(500, "The local read module contract failed; inspect business.hotload diagnostics.");
            }
            finally
            {
                if (answer != null) generation.Release(answer);
            }
        }
    }

    internal NativeRpcModuleReply? InvokeRpc(NativeRpcModuleRequest request)
    {
        lock (gate)
        {
            FollowManifest(startingUp: false);
            if (active is not { } generation || generation.Rpc == null) return null;
            if (request.Payload is not { Length: > 0 } letter || !generation.RpcMethods.Contains(letter[0])) return null;

            byte[]? input = null;
            byte* answer = null;
            try
            {
                input = JsonSerializer.SerializeToUtf8Bytes(request, NativeReadModuleJson.Default.NativeRpcModuleRequest);
                if (input.Length > LargestSmallMessage) throw new InvalidDataException("The RPC module request exceeds its bound.");
                var length = 0;
                var result = Call(generation.Rpc, input, &answer, &length);
                if (Declined(result, answer, length)) return null;
                if (answer == null || length < 1 || length > LargestSmallMessage) throw new InvalidDataException("The RPC module returned a reply outside its bounds.");
                var reply = JsonSerializer.Deserialize(new ReadOnlySpan<byte>(answer, length), NativeReadModuleJson.Default.NativeRpcModuleReply)
                    ?? throw new InvalidDataException("The RPC module returned an empty reply.");
                if (result != 0 || reply.Protocol != 1 || reply.Emissions is null || reply.ErrorType is not null)
                {
                    OfflineDiagnostics.Current?.Write("error", Component, "rpc.module.failed", "The business module could not handle an RPC letter.",
                        new Dictionary<string, string?>
                        {
                            ["generation"] = generation.Name, ["exceptionType"] = reply.ErrorType, ["error"] = reply.Error, ["stackTrace"] = reply.StackTrace
                        });
                    throw new InvalidDataException("The active RPC handler failed.");
                }
                if (reply.Emissions.Length > 8 || (!reply.Handled && reply.Emissions.Length != 0))
                    throw new InvalidDataException("The RPC module returned emissions it may not send.");
                OfflineDiagnostics.Current?.Write("debug", Component, "rpc.module.reply", "The business module looked at an RPC letter.",
                    new Dictionary<string, string?>
                    {
                        ["generation"] = generation.Name, ["rpcMethod"] = letter[0].ToString(), ["handled"] = reply.Handled.ToString(), ["emissions"] = reply.Emissions.Length.ToString()
                    });
                return reply.Handled ? reply : null;
            }
            catch (Exception failure) when (failure is InvalidDataException or JsonException or ArgumentException)
            {
                // The caller rejects the reliable transaction; the failure itself travels on unchanged.
                OfflineDiagnostics.Current?.Write("error", Component, "rpc.module.contract.failed", "The business module broke the RPC contract.",
                    new Dictionary<string, string?> { ["generation"] = generation.Name }, failure);
                throw;
            }
            finally
            {
                if (input is not null) CryptographicOperations.ZeroMemory(input);
                if (answer != null) generation.Release(answer);
            }
        }
    }

    internal static bool IsNativeLibraryFile(string file)
    {
        var extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsLinux() ? ".so" : null;
        if (extension is null || file is not { Length: >= 5 and <= 160 }) return false;
        foreach (var letter in file)
            if (!char.IsAsciiLetterOrDigit(letter) && letter is not ('-' or '_' or '.')) return false;
        return Path.GetFileName(file) == file && file.EndsWith(extension, StringComparison.Ordinal);
    }

    /// <summary>One native call. The request stays pinned for the call only; the reply buffer, if any, belongs to the caller afterwards.</summary>
    private static int Call(delegate* unmanaged<byte*, int, byte**, int*, int> entry, byte[] request, byte** answer, int* length)
    {
        *answer = null;
        *length = 0;
        fixed (byte* input = request) return entry(input, request.Length, answer, length);
    }

    /// <summary>The module's "not my business" answer: result 1 and no buffer at all.</summary>
    private static bool Declined(int result, byte* answer, int length) => result == 1 && answer == null && length == 0;

    /// <summary>
    /// Looks for a changed manifest and switches to the generation it names. At start-up a refused manifest fails the construction; while
    /// running it is reported once and the generation in service stays. The caller holds the lock.
    /// </summary>
    private void FollowManifest(bool startingUp)
    {
        var seen = "unreadable";
        try
        {
            if (!File.Exists(manifestFile)) return;
            RefuseLink(folder);
            RefuseLink(manifestFile);
            byte[] manifest;
            using (var source = new FileStream(manifestFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (source.Length < 1 || source.Length > LargestManifest) throw new InvalidDataException("The module manifest is empty or exceeds its bound.");
                manifest = new byte[(int)source.Length];
                source.ReadExactly(manifest);
            }
            seen = Convert.ToHexStringLower(SHA256.HashData(manifest));
            if (seen == acceptedManifest) return;

            var generation = Select(manifest);
            active = generation;
            acceptedManifest = seen;
            refusedManifest = null;
            OfflineDiagnostics.Current?.Write("info", Component, "module.activated", "A published business module generation is in service.",
                new Dictionary<string, string?>
                {
                    ["generation"] = generation.Name, ["moduleFile"] = generation.File, ["operations"] = generation.Operations.Count.ToString(),
                    ["rpcMethods"] = string.Join(',', generation.RpcMethods), ["saveAbi"] = generation.SaveAbi.ToString(),
                    ["retainedGenerations"] = generations.Count.ToString()
                });
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (startingUp) throw new InvalidDataException("The published business module cannot be used.", failure);
            if (refusedManifest == seen) return;
            refusedManifest = seen;
            OfflineDiagnostics.Current?.Write("error", Component, "module.reload.rejected", "A published business module was refused; the previous generation stays in service.",
                new Dictionary<string, string?> { ["activeGeneration"] = active?.Name }, failure);
        }
    }

    /// <summary>Validates a manifest and returns the generation it names: one loaded before, or a newly mapped library.</summary>
    private Generation Select(byte[] manifest)
    {
        using var parsed = JsonDocument.Parse(manifest);
        var root = parsed.RootElement;

        var schema = root.GetProperty("schema").GetInt32();
        var abi = root.GetProperty("abi").GetInt32();
        var image = root.GetProperty("gameSha256").GetString();
        if (schema != 1 || abi != 1 || !NativeClientBuild.IsRecognizedHash(image))
            throw new InvalidDataException("The module manifest is not for this host and a recognized client image.");

        var file = root.GetProperty("file").GetString();
        var name = root.GetProperty("generation").GetString();
        var digest = root.GetProperty("sha256").GetString();
        if (file is null || !IsNativeLibraryFile(file)
            || name is not { Length: >= 1 and <= 64 } || !name.All(static letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_')
            || digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The module manifest does not name a usable library, generation and hash.");

        var claimed = root.GetProperty("operations");
        if (claimed.ValueKind != JsonValueKind.Array || claimed.GetArrayLength() is < 1 or > 128)
            throw new InvalidDataException("The module manifest does not claim a bounded set of operations.");
        var operations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in claimed.EnumerateArray())
            if (entry.GetString() is not { } operation || !Admissible(operation) || !operations.Add(operation))
                throw new InvalidDataException("The module manifest claims an operation it may not have.");

        var rpcMethods = new SortedSet<int>();
        if (root.TryGetProperty("rpcAbi", out var rpcAbi))
        {
            if (rpcAbi.GetInt32() != 1) throw new InvalidDataException("The module manifest names an unknown RPC interface.");
            var letters = root.GetProperty("rpcMethods");
            if (letters.ValueKind != JsonValueKind.Array || letters.GetArrayLength() is < 1 or > 32)
                throw new InvalidDataException("The module manifest does not claim a bounded set of RPC letters.");
            foreach (var entry in letters.EnumerateArray())
                if (entry.ValueKind != JsonValueKind.Number || !entry.TryGetInt32(out var letter) || letter is < 0 or > 154 || !rpcMethods.Add(letter))
                    throw new InvalidDataException("The module manifest claims an RPC letter it may not have.");
        }

        var library = Path.Combine(folder, file);
        RefuseLink(library);
        var saveAbi = root.TryGetProperty("saveAbi", out var saveVersion);
        if (saveAbi && saveVersion.GetInt32() != 1) throw new InvalidDataException("The module manifest names an unknown save interface.");

        if (generations.TryGetValue(library, out var known))
        {
            // A mapped library never changes: new content needs a new file name.
            if (!known.Matches(digest, name, operations, rpcMethods, saveAbi))
                throw new InvalidDataException("The module manifest describes a loaded library differently than it was loaded.");
            return known;
        }
        if (generations.Count >= MostGenerations) throw new InvalidDataException("Too many business module generations were loaded by this process.");

        var pin = new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (pin.Length < 1 || pin.Length > LargestLibrary) throw new InvalidDataException("The module library is empty or exceeds its bound.");
            if (Convert.ToHexStringLower(SHA256.HashData(pin)) != digest) throw new InvalidDataException("The module library differs from its published hash.");
            var mapped = NativeLibrary.Load(library);
            var version = (delegate* unmanaged<int>)NativeLibrary.GetExport(mapped, "EdoReadModuleVersion");
            if (version() != 1) throw new InvalidDataException("The module library speaks another interface version.");
            var generation = new Generation
            {
                Name = name, File = file, Digest = digest, Operations = operations, RpcMethods = rpcMethods, SaveAbi = saveAbi, Pin = pin,
                Read = (delegate* unmanaged<byte*, int, byte**, int*, int>)NativeLibrary.GetExport(mapped, "EdoReadModuleInvoke"),
                Release = (delegate* unmanaged<byte*, void>)NativeLibrary.GetExport(mapped, "EdoReadModuleFree"),
                Rpc = rpcMethods.Count == 0 ? null : (delegate* unmanaged<byte*, int, byte**, int*, int>)NativeLibrary.GetExport(mapped, "EdoRpcModuleInvoke"),
                Save = saveAbi ? (delegate* unmanaged<byte*, int, byte**, int*, int>)NativeLibrary.GetExport(mapped, "EdoSaveModuleInvoke") : null
            };
            generations.Add(library, generation);
            return generation;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>Whether a module may claim an operation at all (it still has to be listed by the manifest).</summary>
    private static bool Admissible(string operation)
    {
        if (operation.Length is < 12 or > 512 || !operation.StartsWith(RoutePrefix, StringComparison.Ordinal)) return false;
        var route = operation.AsSpan(RoutePrefix.Length);
        foreach (var letter in route)
            if (!char.IsAsciiLetterOrDigit(letter) && letter is not ('/' or '_' or '-')) return false;
        if (operation.StartsWith(CarrierPrefix, StringComparison.Ordinal) && !CarrierReads.Contains(operation[CarrierPrefix.Length..])) return false;
        return !HostOwned.Contains(operation[RoutePrefix.Length..]);
    }

    /// <summary>Query fields that carry identity or session secrets never reach a module.</summary>
    private static bool Identity(string name)
    {
        foreach (var part in (ReadOnlySpan<string>)["token", "password", "machine", "auth"])
            if (name.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var whole in (ReadOnlySpan<string>)["runID", "cmdrId", "fTime"])
            if (name.Equals(whole, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void RefuseLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The business module may not be reached through a link.");
    }
}
