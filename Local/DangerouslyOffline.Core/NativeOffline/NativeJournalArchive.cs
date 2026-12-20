using System.Security.Cryptography;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Keeps every distinct journal upload of one account as a file named by its content hash, apart from the commander save. A retried
/// upload finds its receipt and is not stored again. Contract: docs/contracts/core-data/NativeJournalArchive.md.
/// </summary>
internal sealed class NativeJournalArchive(string workspace,string accountId)
{
    private const int LargestJournal = 8 * 1024 * 1024;

    /// <summary>True when this call wrote a new receipt; false when the same upload was already kept.</summary>
    internal bool Store(ReadOnlySpan<byte> body)
    {
        if (!Guid.TryParseExact(accountId, "N", out _)) throw new InvalidDataException("The journal archive needs a plain account identifier.");
        if (body.Length > LargestJournal) throw new NativeDataException(413, "Native journal exceeds the local bound.");

        var folder = LocalPaths.Directory(Path.Combine(workspace, "native-journal", accountId));
        Directory.CreateDirectory(folder);
        folder = LocalPaths.Directory(folder);

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(body, digest);
        var receipt = LocalPaths.FilePath(Path.Combine(folder, Convert.ToHexStringLower(digest) + ".bin"));
        if (File.Exists(receipt))
        {
            Confirm(receipt, body.Length, digest);
            return false;
        }

        var pending = LocalPaths.FilePath(Path.Combine(folder, ".pending-" + Guid.NewGuid().ToString("N")));
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(body);
                output.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(pending, receipt, overwrite: false);
            }
            catch (IOException) when (File.Exists(receipt))
            {
                // Another writer stored the same upload first; its receipt has to be the same content.
                Confirm(receipt, body.Length, digest);
                return false;
            }
            return true;
        }
        finally
        {
            File.Delete(pending);
        }
    }

    /// <summary>A receipt that is not the upload it is named after is reported and left as it is.</summary>
    private static void Confirm(string receipt, int length, ReadOnlySpan<byte> digest)
    {
        using var stored = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.Read);
        var same = stored.Length == length;
        if (same)
        {
            Span<byte> found = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(stored, found);
            same = CryptographicOperations.FixedTimeEquals(found, digest);
        }
        if (!same) throw new InvalidDataException("A stored journal receipt does not match its upload.");
    }
}
