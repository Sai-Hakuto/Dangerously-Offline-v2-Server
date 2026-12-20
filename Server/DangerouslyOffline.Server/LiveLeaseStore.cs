using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Server;

/// <summary>
/// One live lease as it is kept on disk (docs/LEASE-RESTART.md): never the bearer itself, only its SHA-256, plus what a restart needs to
/// re-admit the same lease (account, run id, native user, session mode) and when it was issued (wall time, the only clock that survives a
/// restart). The commander name is not stored: it is read again from the account at the claim.
/// </summary>
internal sealed record PersistedLease(string TokenSha256,string AccountId,ulong RunId,uint NativeUserId,string? Mode,int? ProtocolVersion,long IssuedUnixMilliseconds,string? LayoutId)
{
    /// <summary>The range <see cref="DateTimeOffset.FromUnixTimeMilliseconds"/> accepts; a row outside it is dropped at restore, never read as a time.</summary>
    internal bool IssueInRange=>IssuedUnixMilliseconds>=DateTimeOffset.MinValue.ToUnixTimeMilliseconds()&&IssuedUnixMilliseconds<=DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
    /// <summary>Only for a row with <see cref="IssueInRange"/>.</summary>
    internal DateTimeOffset Issued=>DateTimeOffset.FromUnixTimeMilliseconds(IssuedUnixMilliseconds);
}

/// <summary>
/// The file of live leases beside admin-access.json in the data root (EDO_LEASE_PERSIST, docs/LEASE-RESTART.md). Written whole, owner-only and
/// atomically (<see cref="OwnerOnlyFile"/>) after every change of the set of leases; read once at host start. A missing file is an empty set; an
/// unreadable one is an empty set with a warning (the next write replaces it).
/// </summary>
internal sealed class LiveLeaseStore(string file)
{
    internal const string FileName="live-leases.json";
    // Old rows cannot distinguish a stock session from one admitted with different BodyIDs.
    // Expire them once on upgrade. The version change also prevents reuse on rollback.
    internal const string Format="edo-live-leases/2";
    /// <summary>More rows than any player limit can produce; a larger file is treated as damaged.</summary>
    private const int MaximumRows=4096;
    internal string FilePath{get;}=file;

    /// <summary>Lower-case hex SHA-256 of the bearer's ASCII text. The bearer is 256 random bits, so an unsalted hash cannot be reversed.</summary>
    internal static string Hash(string token)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    /// <summary>The stored leases, or an empty list (with a warning when the file exists but cannot be used). Never throws for a bad file.</summary>
    internal IReadOnlyList<PersistedLease> Load()
    {
        if(!File.Exists(FilePath))return [];
        try
        {
            var info=new FileInfo(FilePath);
            if(info.Length>1024*1024)throw new InvalidDataException("The live lease file is too large.");
            var root=JsonNode.Parse(File.ReadAllBytes(FilePath),documentOptions:new JsonDocumentOptions{MaxDepth=8})?.AsObject()
                ?? throw new InvalidDataException("The live lease file is not a JSON object.");
            if(root["format"]?.GetValue<string>()!=Format)throw new InvalidDataException("The live lease file has an unknown format.");
            if(root["leases"] is not JsonArray rows||rows.Count>MaximumRows)throw new InvalidDataException("The live lease file has no lease list.");
            var leases=new List<PersistedLease>(rows.Count);
            foreach(var row in rows)
            {
                if(row is not JsonObject item)throw new InvalidDataException("A live lease row is not an object.");
                var hash=item["tokenSha256"]?.GetValue<string>();
                var account=item["account"]?.GetValue<string>();
                if(hash is not {Length:64}||!hash.All(char.IsAsciiHexDigitLower)||string.IsNullOrEmpty(account)||account.Length>256)
                    throw new InvalidDataException("A live lease row has no valid token hash or account.");
                if(!item.TryGetPropertyValue("layoutId",out var rawLayout))
                    throw new InvalidDataException("A live lease row is missing its layout binding.");
                var layout=rawLayout?.GetValue<string>();
                if(layout is not null&&(layout.Length!=64||!layout.All(char.IsAsciiHexDigitLower)))
                    throw new InvalidDataException("A live lease row has an invalid layout binding.");
                leases.Add(new(hash,account,item["runId"]!.GetValue<ulong>(),item["nativeUser"]!.GetValue<uint>(),item["mode"]?.GetValue<string>(),
                    item["protocolVersion"]?.GetValue<int>(),item["issuedUnixMs"]!.GetValue<long>(),layout));
            }
            return leases;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException
            or FormatException or OverflowException or NullReferenceException)
        {
            OfflineDiagnostics.Current?.Write("warning","online.session","lease.store-unreadable",
                "The live lease file could not be read; no lease is restored and the file is replaced at the next write.",exception:error);
            return [];
        }
    }

    /// <summary>Replaces the file with exactly these leases (an empty list leaves an empty file, not a missing one).</summary>
    internal void Save(IEnumerable<PersistedLease> leases)
    {
        var rows=new JsonArray();
        foreach(var lease in leases)
        {
            var row=new JsonObject{["tokenSha256"]=lease.TokenSha256,["account"]=lease.AccountId,["runId"]=lease.RunId,["nativeUser"]=lease.NativeUserId,
                ["issuedUnixMs"]=lease.IssuedUnixMilliseconds,["layoutId"]=lease.LayoutId};
            if(lease.Mode is not null)row["mode"]=lease.Mode;
            if(lease.ProtocolVersion is {} protocol)row["protocolVersion"]=protocol;
            rows.Add(row);
        }
        var content=new UTF8Encoding(false).GetBytes(new JsonObject{["format"]=Format,["leases"]=rows}.ToJsonString());
        var folder=Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if(folder is not null)Directory.CreateDirectory(folder);
        OwnerOnlyFile.Write(FilePath,content,replaceExisting:true);
        OwnerOnlyFile.Restrict(FilePath);
    }
}
