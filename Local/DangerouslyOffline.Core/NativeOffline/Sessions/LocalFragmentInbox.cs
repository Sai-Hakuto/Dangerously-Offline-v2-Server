using System.Security.Cryptography;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Private per-authenticated-session fragment policy. Fork before processing a packet;
/// adopt only with its reliable groups. Limits and expiry are local choices, not native quotas.
/// A message above the size bound (<see cref="EdServerFragmentCodec.MaximumIncomingMessageBytes"/>, on the wire or inflated) is dropped,
/// never refused: its parts are consumed (the reliable groups that carry them are admitted) and its later parts are dropped on arrival, so
/// one oversized message cannot wedge the receive window (TEST 2026-11-18 20:29:42.999: a refused group stalled every later group and the
/// client left the game). Malformed or conflicting input still throws: the group is refused and a retransmission may cure corruption.
/// <para>Forks share their groups copy-on-write (a fork per packet copied and rehashed every stored part: up to 16 x 340 KiB per packet at
/// the incoming bound, quadratic over a 256-part upload). A shared group is copied (references only) by the first inbox that changes it; a
/// stored part is immutable and disposed (zeroed) when its last group lets it go. Not thread-safe: one session uses its inboxes in turn.</para></summary>
internal sealed class LocalFragmentInbox:IDisposable
{
    internal const int MaximumGroups=16;
    internal const int MaximumRefusedGroups=16;
    internal const long LifetimeMilliseconds=60_000;
    /// <summary>Lifetime of a group that starts after its first part and whose message was dropped not long ago (its refusal was evicted): late
    /// parts of a dropped message that can never complete hold a group slot only briefly.</summary>
    internal const long LateLifetimeMilliseconds=5_000;
    private const int MaximumForgotten=64;
    private readonly Func<long> clock;
    private readonly Dictionary<uint,Group> groups=[];
    private readonly Dictionary<uint,Refusal> refused=[];
    private readonly Dictionary<uint,long> forgotten=[];
    private readonly List<Notice> notices=[];
    /// <summary>A stored part, shared by the group copies that hold it.</summary>
    private sealed class Shared(EdServerFragment fragment)
    {
        internal readonly EdServerFragment Fragment=fragment;
        internal int References=1;
        internal void Release(){if(--References==0)Fragment.Dispose();}
    }
    private sealed class Group(long created,long lifetime)
    {
        internal readonly long Created=created,Lifetime=lifetime;
        internal readonly Dictionary<byte,Shared> Parts=[];
        internal int? Count;
        internal int Bits;
        /// <summary>Inboxes that hold this group (a fork shares it until one of them changes it).</summary>
        internal int Owners=1;
        internal IEnumerable<EdServerFragment> Fragments=>Parts.Values.Select(part=>part.Fragment);
        /// <summary>This inbox's own copy to change: the group itself when no other inbox holds it, else a copy of its references.</summary>
        internal Group Detach()
        {
            if(Owners==1)return this;
            Owners--;
            var copy=new Group(Created,Lifetime){Count=Count,Bits=Bits};
            foreach(var (index,part) in Parts){part.References++;copy.Parts.Add(index,part);}
            return copy;
        }
        internal void Release()
        {
            if(--Owners>0)return;
            foreach(var part in Parts.Values)part.Release();
            Parts.Clear();
        }
    }
    /// <summary>A dropped message: its key drops later parts until it expires. Part indices and wire bits are counted for the diagnostics.</summary>
    private sealed class Refusal(long created,string reason,bool compressed,int refusedPart,int refusedBits)
    {
        internal readonly long Created=created;
        internal readonly string Reason=reason;
        internal readonly bool Compressed=compressed;
        internal readonly int RefusedPart=refusedPart,RefusedBits=refusedBits;
        internal bool[] Seen=new bool[EdServerFragmentCodec.MaximumParts];
        internal int Parts;
        internal long Bits;
        internal int? Last;
        internal bool Complete=>Last is int last&&Parts==last+1;
        internal void Add(EdServerFragment part)
        {
            if(!Seen[part.Part]){Seen[part.Part]=true;Parts++;Bits+=part.PayloadBits;}
            if(part.Last)Last=part.Part;
        }
        internal Refusal Copy()=>new(Created,Reason,Compressed,RefusedPart,RefusedBits){Seen=(bool[])Seen.Clone(),Parts=Parts,Bits=Bits,Last=Last};
    }
    /// <summary>One diagnostic: "dropped" when a message is refused, "dropped-total" when the last part of a dropped message arrives (its full
    /// wire size), "large" for an accepted message above the outgoing bound. The session writes them only after it adopts this inbox, so a
    /// rolled-back fork logs nothing.</summary>
    internal sealed record Notice(string Kind,string Reason,ushort MessageSequence,bool Compressed,int Parts,long WireBits,int? LastPart,bool Complete,
        int RefusedPart,int RefusedBits,int OriginalBytes);
    internal LocalFragmentInbox(Func<long> clock)=>this.clock=clock;
    internal int PendingGroups=>groups.Count;
    internal int RefusedGroups=>refused.Count;
    /// <summary>A copy for one packet: groups are shared (no part is copied or hashed), refusals and forgotten keys are copied.</summary>
    internal LocalFragmentInbox Fork()
    {
        var copy=new LocalFragmentInbox(clock);
        foreach(var (key,group) in groups){group.Owners++;copy.groups.Add(key,group);}
        foreach(var (key,refusal) in refused)copy.refused.Add(key,refusal.Copy());
        foreach(var (key,at) in forgotten)copy.forgotten.Add(key,at);
        return copy;
    }
    /// <summary>The diagnostics recorded since the last call (see <see cref="Notice"/>).</summary>
    internal IReadOnlyList<Notice> TakeNotices(){var taken=notices.ToArray();notices.Clear();return taken;}
    internal byte[]? Accept(EdServerFragment fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        if(fragment.ForwardTarget is not null)throw new InvalidDataException("fragment-forwarding-unimplemented");
        var now=clock();Expire(now);
        var key=Key(fragment);
        if(refused.TryGetValue(key,out var refusal)){Count(refusal,fragment);return null;}
        if(!groups.TryGetValue(key,out var group))
        {
            if(groups.Count>=MaximumGroups)throw new InvalidDataException("fragment-group-bound");
            // Late parts of a message dropped not long ago (its refusal was evicted): such a group can never complete, so it expires early.
            var late=fragment.Part!=0&&forgotten.ContainsKey(key);
            group=new(now,late?LateLifetimeMilliseconds:LifetimeMilliseconds);groups.Add(key,group);
        }
        if(group.Parts.TryGetValue(fragment.Part,out var previous))
        {
            var a=previous.Fragment.CopyIdentityDigest();var b=fragment.CopyIdentityDigest();
            try{if(!CryptographicOperations.FixedTimeEquals(a,b))throw new InvalidDataException("fragment-changed-duplicate");}
            finally{CryptographicOperations.ZeroMemory(a);CryptographicOperations.ZeroMemory(b);}
            return null;
        }
        if(group.Fragments.Any(x=>x.Compressed!=fragment.Compressed)
            ||group.Count is int count&&fragment.Part>=count
            ||fragment.Last&&(group.Count is int expected&&expected!=fragment.Part+1||group.Parts.Keys.Any(x=>x>fragment.Part)))
            throw new InvalidDataException("fragment-inconsistent-metadata");
        // Deterministic: the same parts can never fit, so the message is dropped and the group that carries this part is still admitted.
        if((long)group.Bits+fragment.PayloadBits>EdServerFragmentCodec.MaximumIncomingMessageBytes*8L)
        {Refuse(key,group,fragment,"fragment-message-bound",now);return null;}
        group=groups[key]=group.Detach();
        group.Parts.Add(fragment.Part,new(fragment.Clone()));group.Bits+=fragment.PayloadBits;
        if(fragment.Last)group.Count=fragment.Part+1;
        if(group.Count is not int total||group.Parts.Count!=total)return null;
        var parts=Enumerable.Range(0,total).Select(index=>group.Parts[(byte)index].Fragment).ToArray();
        byte[] result;
        try{result=EdServerFragmentCodec.Reassemble(parts);}
        catch(InvalidDataException error)when(EdServerFragmentCodec.IsBoundError(error)){Refuse(key,group,null,"fragment-inflated-bound",now);return null;}
        if(group.Bits>EdServerFragmentCodec.MaximumOutgoingMessageBytes*8||result.Length>EdServerFragmentCodec.MaximumOutgoingMessageBytes)
            notices.Add(new("large","",fragment.MessageSequence,fragment.Compressed,total,group.Bits,total-1,true,-1,0,result.Length));
        group.Release();groups.Remove(key);return result;
    }
    /// <summary>
    /// Drops the message <paramref name="fragment"/> belongs to (a skipped poison group: once one part is never accepted the message cannot
    /// complete). Its stored parts are released and its later parts are dropped on arrival. Never throws on fragment content.
    /// </summary>
    internal void Drop(EdServerFragment fragment,string reason)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var now=clock();Expire(now);
        var key=Key(fragment);
        if(refused.TryGetValue(key,out var refusal)){Count(refusal,fragment);return;}
        if(groups.TryGetValue(key,out var group)){Refuse(key,group,fragment,reason,now);return;}
        Refuse(key,null,fragment,reason,now);
    }
    private static uint Key(EdServerFragment fragment)=>((uint)fragment.Checksum<<16)|fragment.MessageSequence;
    private void Expire(long now)
    {
        foreach(var old in groups.Where(x=>now-x.Value.Created>=x.Value.Lifetime||now<x.Value.Created).Select(x=>x.Key).ToArray())
        {groups[old].Release();groups.Remove(old);}
        foreach(var old in refused.Where(x=>now-x.Value.Created>=LifetimeMilliseconds||now<x.Value.Created).Select(x=>x.Key).ToArray())
        {refused.Remove(old);Forget(old,now);}
        foreach(var old in forgotten.Where(x=>now-x.Value>=LifetimeMilliseconds||now<x.Value).Select(x=>x.Key).ToArray())forgotten.Remove(old);
    }
    /// <summary>Remembers the key of a refusal this inbox no longer holds (late parts of it expire early, <see cref="LateLifetimeMilliseconds"/>).</summary>
    private void Forget(uint key,long now)
    {
        if(forgotten.Count>=MaximumForgotten&&!forgotten.ContainsKey(key))forgotten.Remove(forgotten.MinBy(x=>x.Value).Key);
        forgotten[key]=now;
    }
    private void Refuse(uint key,Group? group,EdServerFragment? arriving,string reason,long now)
    {
        var compressed=arriving?.Compressed??group!.Fragments.First().Compressed;
        var refusal=new Refusal(now,reason,compressed,arriving?.Part??-1,arriving?.PayloadBits??0);
        if(group is not null){foreach(var part in group.Fragments)refusal.Add(part);group.Release();groups.Remove(key);}
        if(arriving is not null)refusal.Add(arriving);
        if(refused.Count>=MaximumRefusedGroups){var evicted=refused.MinBy(x=>x.Value.Created).Key;refused.Remove(evicted);Forget(evicted,now);}
        refused.Add(key,refusal);forgotten.Remove(key);
        notices.Add(Describe("dropped",refusal,(ushort)key));
    }
    private void Count(Refusal refusal,EdServerFragment fragment)
    {
        if(refusal.Complete)return;
        refusal.Add(fragment);
        if(refusal.Complete)notices.Add(Describe("dropped-total",refusal,fragment.MessageSequence));
    }
    private static Notice Describe(string kind,Refusal refusal,ushort sequence)=>new(kind,refusal.Reason,sequence,refusal.Compressed,refusal.Parts,refusal.Bits,
        refusal.Last,refusal.Complete,refusal.RefusedPart,refusal.RefusedBits,0);
    public void Dispose(){foreach(var group in groups.Values)group.Release();groups.Clear();refused.Clear();forgotten.Clear();notices.Clear();}
}
