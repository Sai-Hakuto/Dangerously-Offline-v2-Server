using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// ServerCargoBridge canister collection on the primary session (Codex space-mission research units 7/8, official captures full-20261026-204051
/// ×2 salvage black boxes, full-20261029-213852 ×1 wreckage components). The client scoops a cargo canister and sends RPC100
/// {U32 correlation, U8 kind, record: U64 owner, U64 canister, Bool, U32 count, U64 mission, U64, U64, FString commodity, I32} (bit-packed,
/// trailing alignment); the server answers RPC101 {U32 correlation, U8 kind, U32 status, FString text} with status 200 and the hold as XML
/// (POLICY: every row, see below): &lt;?xml version="1.0" encoding="utf-8"?&gt;\n&lt;data&gt;&lt;inventory&gt;&lt;item&gt;commodity (lower case), origin 2,
/// originSystem (the current system), owner, [mission], qty (absolute), value 0, marked 0, stolen (0; 1 for the canister of a stolen-cargo
/// mission, <see cref="NativeMissionFamily.StolenCargo"/>)&lt;/item&gt;&lt;/inventory&gt;&lt;lastModified&gt;
/// &lt;sec/&gt;&lt;ms/&gt;&lt;/lastModified&gt;&lt;/data&gt;. The client applies that to its CargoUnit; CheckPlayerCargo then reports mission cargo.
/// <para>CONFIRMED: field layout, owner = commander id, the mission field = the mission id (all-ones without a mission), the commodity
/// symbol, status 200, the item members and their captured values (origin 2, value 0, marked 0, stolen 0), qty 1 then 2 for two canisters of
/// one stack. The count field equalled the resulting stack in all three samples; it is not trusted (the server counts).</para>
/// <para>POLICY: the reply lists the whole hold (every row, as cargo/eject does). All three official replies came with an otherwise empty
/// hold (journal Cargo Count 1, 1, 2), so whether the official server lists only the joined stack is not visible.</para>
/// <para>POLICY (no official refusal captured): a dead commander, another owner, a malformed or empty commodity or a full hold answer status 409
/// with an empty text and change nothing (the call is never rejected, so the client's reliable group is not rolled back). A mission id the
/// commander does not hold collects ordinary cargo.</para>
/// <para>KIND 1 = an on-foot MicroResource item pickup (CONFIRMED by static analysis of build 334925, 2026-11-21; no official capture): the
/// client's ServerCargoRegister::CreateCargoCollectRequest (FUN_141d31570) is called with kind 1 from the on-foot pickup (FUN_1430abf50) and
/// two other sites, with a record of constants: owner 0, canister = the item's network object id, flag 0, count 1, mission all-ones, 0, 0,
/// commodity "" and I32 0 (472 bits). The client keeps the item type and quantity locally; on RPC101 status 200 the on-foot handler
/// (FUN_1430af020) adds the item to the backpack and consumes the world item without reading the text; any other status only logs
/// "MicroResource collection failed" and leaves the item; a status of 500 or more raises a "Collect" failure in the second handler
/// (FUN_1433c6960). Without a reply the request stays pending (no timeout). The backpack itself reaches the server over HTTP
/// (PUT commander/inventory/updatebackpack, with the mission id for a mission item), so kind 1 changes no state here: status 200, empty text
/// (a dead commander or a missing account: 409). Live failure that found it: TEST 2026-11-21 00:02:57 UTC, on-foot collect mission
/// (ME_SpawnCollectItem), the reader refused the empty commodity and the group stalled the session.</para>
/// <para>ROBUSTNESS (POLICY): the bridge never throws for a call it cannot serve. A call whose header (correlation, kind) is readable but whose
/// record is malformed, or whose kind is unknown, is answered 409 (status below 500: the client keeps the item and logs); a call too short for
/// a header is accepted without a reply (empty array, so the call site acknowledges it in every mode). Each such reason is logged once per host.
/// Only a busy store or a failed commit (IOException / UnauthorizedAccessException) still rejects the group ("cargo-store-busy": transient,
/// nothing was written, the retransmit is served).</para>
/// </summary>
internal static class NativeCargoBridge
{
    internal const byte CollectMethod=100,ResultMethod=101;
    /// <summary>RPC100 kinds (client static analysis): 0 = a ship cargo canister, 1 = an on-foot MicroResource item.</summary>
    internal const byte CargoKind=0,MicroResourceKind=1;
    internal const uint Success=200,Refused=409;
    /// <summary>The bits before the record: method byte, U32 correlation, U8 kind.</summary>
    internal const int HeaderBits=8+32+8;
    /// <summary>The captured origin of a scooped canister (salvage and wreckage alike).</summary>
    internal const ulong ScoopedOrigin=2;
    internal sealed record Collection(uint Correlation,byte Kind,ulong Owner,ulong Canister,bool Flag,uint Count,ulong Mission,ulong Field5,ulong Field6,string Commodity,int Field8)
    {
        internal ulong? MissionId=>Mission is 0 or ulong.MaxValue?null:Mission;
    }

    internal static Collection Read(byte[] payload,int payloadBits)
    {
        if(payload.Length!=(payloadBits+7)/8||payloadBits<8||payload[0]!=CollectMethod)throw new InvalidDataException("Invalid cargo collection call.");
        var position=8;
        ulong Bits(int count)
        {
            if(position+count>payloadBits)throw new InvalidDataException("Cargo collection call truncated.");
            ulong value=0;for(var i=0;i<count;i++,position++)value|=(ulong)((payload[position/8]>>(position%8))&1)<<i;return value;
        }
        var correlation=(uint)Bits(32);var kind=(byte)Bits(8);
        var owner=Bits(64);var canister=Bits(64);var flag=Bits(1)!=0;var count=(uint)Bits(32);var mission=Bits(64);var f5=Bits(64);var f6=Bits(64);
        var length=(int)Bits(32);
        // Kind 1 (on-foot item) carries an empty commodity by construction; Apply refuses an empty one for a canister.
        if(length is <0 or >64)throw new InvalidDataException("Invalid cargo collection commodity.");
        var text=new byte[length];for(var i=0;i<length;i++)text[i]=(byte)Bits(8);
        var f8=(int)(uint)Bits(32);
        // Only the trailing alignment may follow, and it must be zero.
        if(payloadBits-position>=8||Bits(payloadBits-position)!=0)throw new InvalidDataException("Cargo collection call has trailing data.");
        return new(correlation,kind,owner,canister,flag,count,mission,f5,f6,Encoding.ASCII.GetString(text),f8);
    }

    /// <summary>The correlation and kind of an RPC100 whose record may be malformed (null when even those are missing), so it can be answered.</summary>
    internal static (uint Correlation,byte Kind)? ReadHeader(byte[] payload,int payloadBits)
    {
        if(payloadBits<HeaderBits||payload.Length<HeaderBits/8||payload[0]!=CollectMethod)return null;
        return (BitConverter.ToUInt32(payload,1),payload[5]);
    }

    /// <summary>RPC101: method byte, U32 correlation, U8 kind, U32 status, FString text (every field a whole number of bytes).</summary>
    internal static NativeMissionReply WriteResult(uint correlation,byte kind,uint status,string text)
    {
        var bytes=Encoding.UTF8.GetBytes(text);
        var payload=new byte[1+4+1+4+4+bytes.Length];
        payload[0]=ResultMethod;
        BitConverter.TryWriteBytes(payload.AsSpan(1,4),correlation);payload[5]=kind;
        BitConverter.TryWriteBytes(payload.AsSpan(6,4),status);BitConverter.TryWriteBytes(payload.AsSpan(10,4),(uint)bytes.Length);
        bytes.CopyTo(payload,14);
        if(!BitConverter.IsLittleEndian)throw new PlatformNotSupportedException();
        return new(payload.Length*8,payload);
    }

    /// <summary>Adds the canister to the current ship's hold inside the caller's transaction; returns the RPC101 status and text.</summary>
    internal static (uint Status,string Text) Apply(AccountState account,Collection collection,long nowMilliseconds)
    {
        if(account.NativeSave is null||NativeCombatServices.IsDead(account))return (Refused,"");
        var save=Current(account);var ship=CurrentShip(save);
        var commodity=collection.Commodity;
        if(collection.Owner!=save.Snapshot.CommanderNativeId||commodity.Length==0||!commodity.All(char.IsAsciiLetterOrDigit))return (Refused,"");
        if(ship.Cargo.Sum(row=>(long)row.Quantity)+1>CargoCapacity(ship))return (Refused,"");
        // A failed mission (kept listed until discarded, NativeMissionFailureChain) tags nothing: the canister is ordinary cargo.
        var tagged=collection.MissionId is {} id?account.NativeMissions?.Active.FirstOrDefault(value=>value.MissionId==id&&!NativeMissionFailureChain.Done(value)):null;
        var mission=tagged?.MissionId;
        // Stolen (EVIDENCE: a stolen-cargo mission's record, NativeMissionFamily.StolenCargo). The record's Bool field is not read: its meaning is
        // unproven (every captured collection had it 0 with clean cargo); it is logged by the host as a live-test hook.
        var stolen=tagged is not null&&NativeMissionFamilies.Find(tagged.Offer.Family)?.StolenCargo==true;
        var row=new NativeCargoSnapshot{Commodity=commodity.ToLowerInvariant(),Owner=save.Snapshot.CommanderNativeId,Quantity=1,TotalValue=0,Mission=mission,
            Origin=ScoopedOrigin,OriginSystem=save.Profile.CurrentSystem,Marked=0,Stolen=NativeCargoDocuments.StolenFlag(stolen)};
        var cargo=MergeCargo([..ship.Cargo,row]);
        Commit(account,WithShip(save,ship with{Cargo=cargo},save.Snapshot.Credits));
        // The salvage hand-in needs what was collected still aboard (NativeSalvageFamily.TurnInReady): remember the most units of the mission held.
        if(tagged is not null)
            tagged.CargoPeak=(int)Math.Max(tagged.CargoPeak,Math.Min(int.MaxValue,cargo.Where(value=>value.Mission==tagged.MissionId).Sum(value=>(long)value.Quantity)));
        // The whole hold after the collection, as the cargo/eject reply carries it: every captured RPC101 came with an otherwise empty hold, so
        // "the joined stack only" and "the whole hold" look the same there; the whole hold (absolute quantities) is right for either client rule.
        var inventory=new XElement("inventory");
        foreach(var value in cargo)inventory.Add(NativeCargoDocuments.Xml(value));
        var data=new XElement("data",inventory,new XElement("lastModified",new XElement("sec",nowMilliseconds/1000),new XElement("ms",nowMilliseconds%1000)));
        return (Success,"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"+data.ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>Kind 1, an on-foot item pickup: allowed for a living commander, no state change (the backpack arrives over HTTP updatebackpack).
    /// The record's owner, commodity and count are the client's constants and are not checked; the client checks the backpack capacity.</summary>
    internal static (uint Status,string Text) ApplyMicroResource(AccountState account)=>
        account.NativeSave is null||NativeCombatServices.IsDead(account)?(Refused,""):(Success,"");
}

/// <summary>
/// Runs <see cref="NativeCargoBridge"/> for the primary session against the durable state, like <see cref="NativeMissionHost"/>: a bounded store
/// wait (busy = the call is rejected and the client retransmits), one durable commit per collection before the reply, and a retransmitted call
/// (same bytes) answered from the cache instead of a second unit.
/// </summary>
internal sealed class NativeCargoBridgeHost(StateStore store,string accountId,Func<long> clockMilliseconds)
{
    private readonly object gate=new();
    private readonly LinkedList<(string Key,NativeMissionReply Reply)> replays=new();
    internal const int ReplayEntries=32;

    // Reasons already logged as unsupported (once per host: one host per account and process).
    private readonly HashSet<string> warned=new(StringComparer.Ordinal);

    internal NativeMissionReply[]? Handle(NativeMissionCall call)
    {
        if(call.Method!=NativeCargoBridge.CollectMethod)return null;
        NativeCargoBridge.Collection collection;
        try{collection=NativeCargoBridge.Read(call.Payload,call.PayloadBits);}
        catch(InvalidDataException error)
        {
            // Never reject the group for a call the bridge cannot read: the retransmit would fail the same way and stall the reliable window
            // (TEST 2026-11-21). Answer 409 when the correlation is readable (the client's request completes; below 500 it keeps the item),
            // else accept it without a reply.
            var header=NativeCargoBridge.ReadHeader(call.Payload,call.PayloadBits);
            Unsupported("malformed:"+error.Message,header?.Kind,call.PayloadBits);
            return header is {} readable?[NativeCargoBridge.WriteResult(readable.Correlation,readable.Kind,NativeCargoBridge.Refused,"")]:[];
        }
        if(collection.Kind is not(NativeCargoBridge.CargoKind or NativeCargoBridge.MicroResourceKind))
        {
            Unsupported("kind:"+collection.Kind.ToString(CultureInfo.InvariantCulture),collection.Kind,call.PayloadBits);
            return [NativeCargoBridge.WriteResult(collection.Correlation,collection.Kind,NativeCargoBridge.Refused,"")];
        }
        var key=Convert.ToHexString(SHA256.HashData([..BitConverter.GetBytes(call.PayloadBits),..call.Payload]));
        lock(gate)
        {
            if(replays.FirstOrDefault(entry=>entry.Key==key) is {Reply:{} cached})return [cached with{Payload=cached.Payload.ToArray()}];
            (uint,string) result;
            try
            {
                if(!store.TryUpdate(NativeMissionHost.StoreWait,state=>
                {
                    if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled)return (NativeCargoBridge.Refused,"");
                    try
                    {
                        return collection.Kind==NativeCargoBridge.MicroResourceKind?NativeCargoBridge.ApplyMicroResource(account)
                            :NativeCargoBridge.Apply(account,collection,clockMilliseconds());
                    }
                    catch(Exception error)when(error is NativeDataException or OverflowException or ArgumentException or InvalidDataException){return (NativeCargoBridge.Refused,"");}
                },out result))throw new InvalidDataException("cargo-store-busy");
            }
            // A busy store is transient (the session never counts it as poison; the retransmit is served).
            catch(InvalidDataException error)when(error.Message=="cargo-store-busy"){throw;}
            // So is a commit that failed on a lasting hold of the state file (StateStore.PersistCandidate rethrows IOException /
            // UnauthorizedAccessException after its bounded retry; nothing was written): a 409 would end the client's request and lose a
            // valid canister, so the group is rejected as busy and the client's retransmit commits it.
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new InvalidDataException("cargo-store-busy",error);}
            // Every other failure is answered 409 (nothing was committed: a throwing store operation writes nothing), never a rejection that
            // the client's retransmit would repeat.
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                Unsupported("failed:"+error.GetType().Name,collection.Kind,call.PayloadBits);
                result=(NativeCargoBridge.Refused,"");
            }
            var reply=NativeCargoBridge.WriteResult(collection.Correlation,collection.Kind,result.Item1,result.Item2);
            // Only a committed collection is replayed; a refusal is evaluated again on retransmit (the hold may have room by then).
            if(result.Item1==NativeCargoBridge.Success)
            {
                replays.AddFirst((key,reply with{Payload=reply.Payload.ToArray()}));
                while(replays.Count>ReplayEntries)replays.RemoveLast();
            }
            OfflineDiagnostics.Current?.Write("info","cargo","cargo.collect",
                collection.Kind==NativeCargoBridge.MicroResourceKind?"On-foot item collection answered.":"Canister collection answered.",
                new Dictionary<string,string?>{["status"]=result.Item1.ToString(CultureInfo.InvariantCulture),["commodity"]=collection.Commodity,
                    ["mission"]=collection.MissionId?.ToString(CultureInfo.InvariantCulture)??"",["kind"]=collection.Kind.ToString(CultureInfo.InvariantCulture),
                    // LIVE-TEST hook: the record's unexplained Bool (a stolen marker is one candidate; never used).
                    ["flag"]=collection.Flag?"1":"0",["owner"]=collection.Owner.ToString(CultureInfo.InvariantCulture)});
            return [reply];
        }
    }

    /// <summary>A call the bridge does not serve: a warning once per reason, so a client that repeats it cannot flood the log.</summary>
    private void Unsupported(string reason,byte? kind,int payloadBits)
    {
        if(reason.Length>120)reason=reason[..120];
        lock(warned){if(warned.Count>=64||!warned.Add(reason))return;}
        OfflineDiagnostics.Current?.Write("warning","cargo","cargo.collect.unsupported",
            "A cargo collection call the bridge cannot serve was answered without a state change (409, or no reply without a readable header); logged once per reason.",
            new Dictionary<string,string?>{["reason"]=reason,["kind"]=kind?.ToString(CultureInfo.InvariantCulture),
                ["payloadBits"]=payloadBits.ToString(CultureInfo.InvariantCulture)});
    }
}
