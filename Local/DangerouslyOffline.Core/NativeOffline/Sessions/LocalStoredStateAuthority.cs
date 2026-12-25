using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Single authenticated local peer's instance-scoped UInt32 state. New keys explicitly
/// start at zero; this is authored offline state, not imported progress or a universal server rule.
/// Values survive handle release within one location visit; remote55 detach is not synthesized.
/// <para>Location scope (2026-11-28 settlement crash): the local island id is one constant for the whole game session, and the names and keys
/// carry the client's per-instance net-object ids (0xB003xxxx at a settlement, at a POI and at the next settlement alike). Values kept across
/// locations were served as RPC54 initial values to unrelated objects of the next settlement (93 of 143 equal to what the client had set at the
/// previous one, in another system) and a recharge point crashed the client (EliteDangerous64+0x4336DF6, null model node). Every RequestIsland
/// (RPC2) names the location and starts a new visit (<see cref="BeginVisit"/>) that drops every value no live handle holds.</para>
/// <para>The same location again is a new visit too (2026-12-25): leaving to the main menu and loading at the same settlement kept the values, so
/// its eight populators read that they had already run and the settlement stayed empty. A lost connection is no exception: the game drops to the
/// main menu, its releases never arrive, and Continue asks for the same location on a new transport.</para></summary>
internal sealed class LocalStoredStateAuthority
{
    // Local safety bounds, not client limits. 1024 was too small: re-entering a finished Odyssey surface settlement
    // (2026-11-17, docs/PROTOCOL-REQUIREMENTS-SETTLEMENTS.md) registered >=998 live handles in about 1 s, the next key hit
    // the bound, the whole reliable group was rejected, every later group was receive-window-required and the client
    // fell back to the main menu (FailedToConnect). Worst-case memory at 16384 keys with 512-byte names is about 20 MB;
    // zero-valued keys are reclaimed eagerly, so the dictionaries (copied by Fork per received batch) track live state.
    internal const int MaximumKeys=16384,MaximumHandles=16384;
    // One Set fans out one reply per alias; keep that below LocalReplicationSession.MaximumQueuedReplies (2048).
    internal const int MaximumAliasesPerKey=1024;
    internal const int HighWaterStep=512;
    private sealed record Key(ulong Island,ulong Subject,string Name);
    /// <summary>The location one RequestIsland names: its frame address and 3-bit flight mode.</summary>
    internal readonly record struct Location(ulong Address,uint FlightMode);
    private readonly Dictionary<uint,Key> handles;
    private readonly Dictionary<Key,uint> values;
    private Location? visit;
    private int visitRegistrations,visitNonZeroInitial;
    internal LocalStoredStateAuthority():this([],[],null,0,0){}
    private LocalStoredStateAuthority(Dictionary<uint,Key> handles,Dictionary<Key,uint> values,Location? visit,int registrations,int nonZeroInitial)
    {this.handles=handles;this.values=values;this.visit=visit;visitRegistrations=registrations;visitNonZeroInitial=nonZeroInitial;}
    internal LocalStoredStateAuthority Fork()=>new(new(handles),new(values),visit,visitRegistrations,visitNonZeroInitial);
    // Zero is the defined initial value, so dropping zero-valued keys that have no handle is lossless. The changed values stay for a
    // client that registers again without asking for an island; its next RequestIsland drops them (BeginVisit).
    internal LocalStoredStateAuthority WithoutHandles()=>new([],values.Where(pair=>pair.Value!=0).ToDictionary(),visit,visitRegistrations,visitNonZeroInitial);
    internal Location? Visit=>visit;
    internal int VisitNonZeroInitial=>visitNonZeroInitial;
    /// <summary>
    /// A RequestIsland for <paramref name="location"/> (null: a request whose location could not be read) starts a new visit, also at the same
    /// location: every value without a live handle is dropped (the client releases the previous location's objects before it asks for the next
    /// island: 1546 releases, then RPC2, at the 2026-11-28 hyperspace jump); values a live handle still holds stay with that subscription.
    /// EVIDENCE: the official server served 0 for all 1100 keys after a new login at the same settlement, 112 of them changed before (full-20261105-015004).
    /// </summary>
    internal void BeginVisit(Location? location)
    {
        var active=handles.Values.ToHashSet();
        var droppedChanged=0;
        foreach(var key in values.Keys.Where(key=>!active.Contains(key)).ToList()){if(values[key]!=0)droppedChanged++;values.Remove(key);}
        // One line per finished visit that registered anything, so a future leak (non-zero initial values) is visible in the management log.
        if(visitRegistrations!=0||droppedChanged!=0)
            OfflineDiagnostics.Current?.Write(visitNonZeroInitial!=0?"info":"debug","protocol.stored-state","stored-state.visit",
                "Stored-state location visit ended; values without a live handle were dropped.",
                new Dictionary<string,string?>{["registrations"]=visitRegistrations.ToString(),["nonZeroInitial"]=visitNonZeroInitial.ToString(),
                    ["droppedChanged"]=droppedChanged.ToString(),["kept"]=values.Count.ToString(),["liveHandles"]=handles.Count.ToString()});
        visit=location;visitRegistrations=0;visitNonZeroInitial=0;
    }
    internal int HandleCount=>handles.Count;
    internal int KeyCount=>values.Count;
    internal uint Register(EdServerStoredStateRegistration request,ulong island)
    {
        if(request.Handle==0||island==0||request.Island!=island||string.IsNullOrEmpty(request.Name)
            ||Encoding.UTF8.GetByteCount(request.Name)>EdServerStoredStateCodec.MaximumNameBytes||request.Name.Any(char.IsControl))
            throw new InvalidDataException("stored-state-registration-context");
        var key=new Key(request.Island,request.Key,request.Name);
        if(handles.TryGetValue(request.Handle,out var existing))
        {
            if(existing!=key)throw new InvalidDataException("stored-state-handle-conflict");
            return values[key];
        }
        if(handles.Count>=MaximumHandles)throw Capacity("handles",key);
        if(values.ContainsKey(key)&&handles.Values.Count(value=>value==key)>=MaximumAliasesPerKey)throw Capacity("aliases",key);
        if(!values.ContainsKey(key)&&values.Count>=MaximumKeys)
        {
            // Zero is the defined initial value. Dropping only unsubscribed zero entries is lossless:
            // re-registration yields precisely the same value. Never evict live or changed state.
            var active=handles.Values.ToHashSet();
            var vacant=values.FirstOrDefault(pair=>pair.Value==0&&!active.Contains(pair.Key));
            if(vacant.Key is null)throw Capacity("keys",key);
            values.Remove(vacant.Key);
        }
        values.TryAdd(key,0);handles.Add(request.Handle,key);
        visitRegistrations++;if(values[key]!=0)visitNonZeroInitial++;
        // Peak demand is otherwise invisible (the 2026-11-17 incident stopped at the first rejection): mark every step.
        if(handles.Count%HighWaterStep==0)
            OfflineDiagnostics.Current?.Write("info","protocol.stored-state","stored-state.high-water","Stored-state live handles reached a step.",
                new Dictionary<string,string?>{["handles"]=handles.Count.ToString(),["keys"]=values.Count.ToString()});
        return values[key];
    }
    private InvalidDataException Capacity(string bound,Key key)
    {
        OfflineDiagnostics.Current?.Write("error","protocol.stored-state","stored-state.capacity","Stored-state registration reached a local bound.",
            new Dictionary<string,string?>{["bound"]=bound,["handles"]=handles.Count.ToString(),["keys"]=values.Count.ToString(),
                ["aliases"]=handles.Values.Count(value=>value==key).ToString()});
        return new InvalidDataException("stored-state-"+bound+"-capacity");
    }
    internal IReadOnlyList<EdServerStoredStateValue> Set(EdServerStoredStateValue update)
    {
        if(!handles.TryGetValue(update.Handle,out var key))throw new InvalidDataException("stored-state-handle-unowned");
        var changed=values[key]!=update.Value;values[key]=update.Value;
        return handles.Where(x=>x.Value==key&&(changed||x.Key==update.Handle)).Select(x=>new EdServerStoredStateValue(x.Key,update.Value)).ToArray();
    }
    internal void Release(uint handle)
    {
        if(handle==0)throw new InvalidDataException("stored-state-handle-unowned");
        if(!handles.Remove(handle,out var key))return;
        // Lossless eager reclaim (see WithoutHandles): keeps the per-batch Fork copy proportional to live state.
        if(values.TryGetValue(key,out var value)&&value==0&&!handles.ContainsValue(key))values.Remove(key);
    }
}
