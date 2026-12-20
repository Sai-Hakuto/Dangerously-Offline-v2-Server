using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

internal sealed unsafe partial class HotNativeReadModule
{
    /// <summary>
    /// Hands a savegame upload to the module when the generation in service has a save entry point; null means the built-in upload
    /// handler has to take it. The module only proposes a candidate: the fixed host validates and commits it through the adapter.
    /// </summary>
    internal NativeDataReply? InvokeSave(AccountState account,bool selected,byte[] body,IReadOnlyCollection<ulong>? dockingAuthority=null)
    {
        lock (gate)
        {
            FollowManifest(startingUp: false);
            if (active is not { } generation || generation.Save == null) return null;

            // The request is built outside the contract handler below: an inconsistent local save is the caller's
            // data error (400), not a failure of the business module.
            var input = JsonSerializer.SerializeToUtf8Bytes(NativeSaveModuleAdapter.Request(account, selected, body, dockingAuthority), NativeReadModuleJson.Default.NativeSaveModuleRequest);
            byte* answer = null;
            try
            {
                if (input.Length > LargestLargeMessage) throw new NativeDataException(413, "Native save module input exceeds its bound.");
                var length = 0;
                var result = Call(generation.Save, input, &answer, &length);
                if (Declined(result, answer, length)) return null;
                if (answer == null || length < 1 || length > LargestLargeMessage) throw new InvalidDataException("The save module returned a reply outside its bounds.");
                var reply = JsonSerializer.Deserialize(new ReadOnlySpan<byte>(answer, length), NativeReadModuleJson.Default.NativeSaveModuleReply)
                    ?? throw new InvalidDataException("The save module returned an empty reply.");

                // The module has no log of its own: its upload notes are written here, also for a reply that failed.
                NativeSavegameUpload.WriteNotes(reply.Notes);
                var failed = result != 0;
                if (failed || reply.Protocol != 1 || reply.ErrorType is not null)
                    OfflineDiagnostics.Current?.Write(failed ? "error" : "warning", Component, "save.module.diagnostic", "The business module reported a problem with a savegame upload.",
                        new Dictionary<string, string?>
                        {
                            ["generation"] = generation.Name, ["httpStatus"] = reply.Status.ToString(), ["exceptionType"] = reply.ErrorType, ["error"] = reply.Error, ["stackTrace"] = reply.StackTrace
                        });
                if (failed) throw new NativeDataException(500, "The active local save handler failed; inspect business.hotload diagnostics.");

                var committed = NativeSaveModuleAdapter.CommitForDispatch(account, reply, dockingAuthority);
                OfflineDiagnostics.Current?.Write(committed.Status >= 400 ? "warning" : "debug", Component, "save.module.reply", "The business module answered a savegame upload.",
                    new Dictionary<string, string?>
                    {
                        ["generation"] = generation.Name, ["httpStatus"] = committed.Status.ToString(), ["revision"] = account.Commander.Revision.ToString()
                    });
                return committed;
            }
            catch (Exception failure) when (failure is InvalidDataException or JsonException or ArgumentException)
            {
                OfflineDiagnostics.Current?.Write("error", Component, "save.module.contract.failed", "The business module broke the save contract.",
                    new Dictionary<string, string?> { ["generation"] = generation.Name }, failure);
                throw new NativeDataException(500, "The local save module contract failed; inspect business.hotload diagnostics.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(input);
                if (answer != null) generation.Release(answer);
            }
        }
    }
}
