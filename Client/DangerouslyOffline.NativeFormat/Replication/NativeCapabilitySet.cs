namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// The client-side capability set behind the docked services panel's Disembark gate (334925).
/// EVIDENCE (static): the panel builder 1447F6060 calls vfunc +0x160 of the object at panel+0x148. That object is the session
/// provider built by 1D05100 (interface typeid 5F05C7C, registered at provider+0x4A0 by 1D5BDF0; vtable 523C140). Slot +0x160
/// is 1D252F0: it reads an int id from the dependency at iface+0x30 (typeid 5F05BAC, vfunc +0x28), forms
/// <see cref="Key"/>(id, djb2(name)) and searches the u32 array iface+0x108 (count iface+0x100; provider+0x5A8/+0x5A0).
/// The same vtable holds the RPC13 request (+0xF8 = 1D3DDA0) and the RPC14 completion (+0x110 = 1D6E380), but that completion
/// only fills the per-request record (1D720B0: +0x20 id, +0x28/+0x30 strings, +0x38 fingerprint, +0x40 vector, +0x60 done);
/// it does not write the array.
/// Writer (EVIDENCE, official full-20261031-044401 / full-20261101-000606): the array is replicated state, variable property 2 of the
/// ServerAdmin controller's primary archive (construction version 64655), i.e. override index <see cref="ControllerPropertyIndex"/>
/// (7-bit index behind 96 fixed bits) in the controller REP; every controller's first state (seq 1, base 0) carries it and nothing
/// else. It holds one <see cref="Key"/> per string of that session's RPC14 vector (SKUs and capabilities), unordered, keyed with the
/// account id of HTTP /2.0/elite/user/login (not cmdrId). The server writes it with <see cref="EdServerObjectReplicationCodec.WriteU32VectorBody"/>
/// and <see cref="Keys"/>. UNKNOWN: the client-side descriptor binding property 2 to provider +0x590 (no code displacement to it exists).
/// </summary>
public static class NativeCapabilitySet
{
    /// <summary>Capability names the client queries by hash (1447F6060, 1D1AA80, 1D15D50, 260BF00) or that the official RPC14 carries.</summary>
    public static readonly IReadOnlyList<string> KnownNames=["SHIP","MULTICREW","PLANETARY_LANDINGS","LANDING_AIRLESS","ALLOW_COMMS",
        "GATED_CONTENT","LANDING_ATMOS_TENUOUS","SPACE_LEGS","OPERATIONS","ALLOW_COBRAIV"];
    /// <summary>djb2("SPACE_LEGS"), hashed inline by 1447F6060.</summary>
    public const uint SpaceLegs=0xB60917FB;
    /// <summary>ServerAdmin primary-archive override index of the capability keys (96 fixed bits + variable property 2) and its width.</summary>
    public const int ControllerPropertyIndex=98,ControllerIndexBits=7;
    /// <summary>Upper bound on entries a diagnostic reads from client memory.</summary>
    public const int MaximumEntries=4096;

    /// <summary>The client's name hash (djb2 over the signed bytes; 1447F6060 uses MOVSX).</summary>
    public static uint Djb2(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var hash=5381u;
        foreach(var value in System.Text.Encoding.ASCII.GetBytes(name))hash=hash*33+(uint)(sbyte)value;
        return hash;
    }
    /// <summary>One integer mix step of 1D252F0 (x*0x1001, ^>>22, *0x11, ^>>9, *0x401, ^>>2, *0x81, ^>>12).</summary>
    public static uint Mix(uint value)
    {
        var a=value*0x1001u;a=(a>>22^a)*0x11u;a=(a>>9^a)*0x401u;a=(a>>2^a)*0x81u;return a>>12^a;
    }
    /// <summary>Inverse of <see cref="Mix"/> (every step is a bijection on 32 bits).</summary>
    public static uint Unmix(uint value)
    {
        var a=value^value>>12^value>>24;
        a*=Inverse(0x81u);a=UnshiftRight(a,2);
        a*=Inverse(0x401u);a=UnshiftRight(a,9);
        a*=Inverse(0x11u);a=UnshiftRight(a,22);
        return a*Inverse(0x1001u);
    }
    /// <summary>The array entry 1D252F0 searches for: Mix(Mix(id) + capability).</summary>
    public static uint Key(int id,uint capability)=>Mix(Mix((uint)id)+capability);

    /// <summary>The array the server replicates for <paramref name="id"/>: one <see cref="Key"/> per name, in the given order (the client scans linearly).</summary>
    public static uint[] Keys(int id,IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return names.Select(name=>Key(id,Djb2(name))).ToArray();
    }

    /// <summary>What a capability array holds, relative to the id the client queries with. No id value is exposed.</summary>
    public sealed record Analysis(int Count,bool SpaceLegs,int LocalKnownNames,int OtherIdsWithSpaceLegs);

    /// <summary>
    /// Classifies <paramref name="entries"/>: whether the local id holds SPACE_LEGS, how many known names it holds, and how many other
    /// ids hold SPACE_LEGS together with at least one more known name (an entry decoded under SPACE_LEGS is only counted as another id
    /// when a second known name confirms that id, so random entries do not count).
    /// </summary>
    public static Analysis Analyze(ReadOnlySpan<uint> entries,int localId)
    {
        var set=new HashSet<uint>(entries.ToArray());
        var hashes=KnownNames.Select(Djb2).ToArray();
        var local=Mix((uint)localId);
        var localKnown=hashes.Count(hash=>set.Contains(Mix(local+hash)));
        var others=new HashSet<uint>();
        foreach(var entry in set)
        {
            var idHash=Unmix(entry)-SpaceLegs;
            if(idHash==local)continue;
            if(hashes.Any(hash=>hash!=SpaceLegs&&set.Contains(Mix(idHash+hash))))others.Add(idHash);
        }
        return new(entries.Length,set.Contains(Key(localId,SpaceLegs)),localKnown,others.Count);
    }
    private static uint UnshiftRight(uint value,int shift)
    {
        var result=value;
        for(var s=shift;s<32;s+=shift)result^=value>>s;
        return result;
    }
    private static uint Inverse(uint odd)
    {
        var x=odd;
        for(var i=0;i<5;i++)x*=2-odd*x;
        return x;
    }
}
