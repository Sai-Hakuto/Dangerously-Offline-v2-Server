namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's per-account action state (AccountState.NativeTerminal, phase S2): the idempotency records of API-CONTRACT.md 5. The last
/// <see cref="MaximumKeys"/> keys for <see cref="KeepSeconds"/>, each with the request hash, the status and the reply, stored in the same
/// transaction as the action. Null in older state and until the first action.
/// </summary>
public sealed class NativeTerminalLedger
{
    public const int MaximumKeys=64,MaximumKeyChars=64,MaximumReplyChars=16*1024;
    public const long KeepSeconds=24*3600;
    public List<NativeIdempotencyRecord> Idempotency{get;set;}=[];
    /// <summary>The owner's favourite carrier destinations (owner request 2026-11-13; TERMINAL-API.md 11.6), in the order added. Absent in older state: empty.</summary>
    public List<NativeCarrierFavourite> Favourites{get;set;}=[];
    public const int MaximumFavourites=50,MaximumFavouriteNameChars=128,MaximumFavouriteLabelChars=40;

    internal static bool Valid(NativeTerminalLedger? ledger)=>ledger is null||ledger.Idempotency is {} rows&&rows.Count<=MaximumKeys
        &&rows.All(row=>row is not null&&row.Key is {Length:>0 and <=MaximumKeyChars}&&row.Hash is {Length:64}&&row.Status is >=200 and <600
            &&row.Reply is not null&&row.Reply.Length<=MaximumReplyChars&&row.Utc>=0)
        &&rows.Select(row=>row.Key).Distinct(StringComparer.Ordinal).Count()==rows.Count
        &&ledger.Favourites is {} favourites&&favourites.Count<=MaximumFavourites
        &&favourites.All(item=>item is not null&&item.SystemAddress is >0 and <=NativeOwnedCarrier.SystemMask&&item.Name is {Length:>0 and <=MaximumFavouriteNameChars}
            &&(item.Label is null||item.Label.Length is >0 and <=MaximumFavouriteLabelChars)&&item.AddedUnix>=0)
        &&favourites.Select(item=>item.SystemAddress).Distinct().Count()==favourites.Count;

    /// <summary>The live record of <paramref name="key"/>, after dropping expired ones.</summary>
    internal NativeIdempotencyRecord? Find(string key,long now)
    {
        Idempotency.RemoveAll(row=>now-row.Utc>KeepSeconds);
        return Idempotency.FirstOrDefault(row=>row.Key==key);
    }
    internal void Remember(NativeIdempotencyRecord record)
    {
        Idempotency.RemoveAll(row=>row.Key==record.Key);
        Idempotency.Add(record);
        if(Idempotency.Count>MaximumKeys)Idempotency.RemoveRange(0,Idempotency.Count-MaximumKeys);
    }
}

/// <summary>One idempotency key: the SHA-256 (hex) of method, path and body, the reply status and the reply JSON.</summary>
public sealed class NativeIdempotencyRecord
{
    public string Key{get;set;}="";
    public string Hash{get;set;}="";
    public int Status{get;set;}
    public string Reply{get;set;}="";
    public long Utc{get;set;}
}

/// <summary>One favourite carrier destination: a system of the route catalogue (its name when added), an optional owner label, the time it was added.</summary>
public sealed class NativeCarrierFavourite
{
    public ulong SystemAddress{get;set;}
    public string Name{get;set;}="";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Label{get;set;}
    public long AddedUnix{get;set;}
}
