using System.Numerics;

namespace DangerouslyOffline.NativeFormat.Replication;

public readonly record struct EdServerSoloIslandRequest(uint Correlation,ulong Address,bool FrameFlag,uint FlightMode);
/// <summary>963FA0 claim element (stride 0x40): owner, resource, candidate bytes, min, max, flagA, flagB.
/// A docked start carries one DockingBays claim; 267DB20 grants it from the reply's parallel vectors.</summary>
public sealed record EdServerIslandClaim(ulong Owner,string Resource,IReadOnlyList<byte> Candidates,uint Minimum,uint Maximum,byte FlagA,bool FlagB);
/// <summary>RPC2 request. <see cref="FlightMode"/> is the 3-bit mode (0 normal space, 1 supercruise in every capture); X/Y/Z are the
/// first three pose doubles, the position in the <see cref="Address"/> frame.</summary>
public sealed record EdServerIslandRequest(uint Correlation,ulong Address,bool FrameFlag,uint FlightMode,IReadOnlyList<EdServerIslandClaim> Claims,double X=0,double Y=0,double Z=0);
public readonly record struct EdServerIslandClaimGrant(ulong Entity,uint Value);

/// <summary>Calls 2 and 3: the island request and its assignment. Contract: docs/contracts/protocol/EdServerIslandMessageCodec.md.</summary>
public static class EdServerIslandMessageCodec
{
    public const int MaximumClaims=64,MaximumClaimResourceBytes=128,MaximumClaimCandidates=255;
    public static EdServerSoloIslandRequest ReadSoloRequest(ReadOnlySpan<byte> payload,int bits,bool alignedValues)
    {
        var request=ReadRequest(payload,bits,alignedValues);
        if(request.Claims.Count!=0)throw new NotSupportedException("This local island service admits only the zero-peer Solo request.");
        if(request.Address>0x007F_FFFF_FFFF_FFFF)throw new InvalidDataException("Noncanonical native island request.");
        return new(request.Correlation,request.Address,request.FrameFlag,request.FlightMode);
    }
    public static EdServerIslandRequest ReadRequest(ReadOnlySpan<byte> payload,int bits,bool alignedValues)
    {
        if(bits<SmallestRequestBits||bits>LargestRequestBits||payload.Length!=NativeBitRow.ByteCount(bits))
            throw new InvalidDataException("Invalid native island request bound.");
        var p=0;
        if(Read(payload,ref p,8,bits)!=RequestMethod)throw new InvalidDataException("Invalid native island request method.");
        var correlation=(uint)Read(payload,ref p,32,bits);
        var address=Read(payload,ref p,64,bits);
        // Six doubles; the first three are the position, the others are checked and dropped.
        Span<double> pose=stackalloc double[6];
        for(var i=0;i<pose.Length;i++)pose[i]=FiniteDouble(payload,ref p,bits);
        var frameFlag=Read(payload,ref p,1,bits)!=0;
        Align(payload,ref p,bits,alignedValues);
        Skip(payload,ref p,bits,[64,64]);
        var flightMode=(uint)Read(payload,ref p,3,bits);
        Skip(payload,ref p,bits,[32,64,64,64,1,1,6,64,32,32,2]);
        for(var i=0;i<3;i++)FiniteDouble(payload,ref p,bits);
        if(!float.IsFinite(BitConverter.UInt32BitsToSingle((uint)Read(payload,ref p,32,bits))))
            throw new InvalidDataException("Invalid native island radius.");
        Skip(payload,ref p,bits,[1]);
        Align(payload,ref p,bits,alignedValues);
        var announced=Compressed(payload,ref p,bits);
        if(announced>MaximumClaims)throw new InvalidDataException("Native island claim vector exceeds the private bound.");
        var claims=new EdServerIslandClaim[(int)announced];
        for(var i=0;i<claims.Length;i++)claims[i]=ReadClaim(payload,ref p,bits);
        Align(payload,ref p,bits,alignedValues);
        // Judged last: nothing may be left over, the spare bits of the last byte are clear, and the frame has an address.
        var spare=bits&7;
        var canonical=p==bits&&(spare==0||payload[^1]>>spare==0)&&address!=0;
        if(!canonical)throw new InvalidDataException("Noncanonical native island request.");
        return new(correlation,address,frameFlag,flightMode,claims,pose[0],pose[1],pose[2]);
    }
    private static EdServerIslandClaim ReadClaim(ReadOnlySpan<byte> payload,ref int p,int bits)
    {
        var owner=Read(payload,ref p,64,bits);
        var length=Read(payload,ref p,32,bits);
        if(length==0||length>MaximumClaimResourceBytes)throw new InvalidDataException("Invalid native island claim resource.");
        Span<char> name=stackalloc char[(int)length];
        for(var i=0;i<name.Length;i++)
        {
            var character=(char)Read(payload,ref p,8,bits);
            // Printable ASCII only, judged as each character arrives.
            if(character<FirstPrintable||character>LastPrintable)throw new InvalidDataException("Invalid native island claim resource.");
            name[i]=character;
        }
        var candidateCount=Compressed(payload,ref p,bits);
        if(candidateCount>MaximumClaimCandidates)throw new InvalidDataException("Native island claim candidates exceed the private bound.");
        var candidates=new byte[(int)candidateCount];
        for(var i=0;i<candidates.Length;i++)candidates[i]=(byte)Read(payload,ref p,8,bits);
        var minimum=(uint)Read(payload,ref p,32,bits);
        var maximum=(uint)Read(payload,ref p,32,bits);
        var flagA=(byte)Read(payload,ref p,8,bits);
        var flagB=Read(payload,ref p,1,bits)!=0;
        return new(owner,new string(name),candidates,minimum,maximum,flagA,flagB);
    }
    // Fields this project reads past: each has to be there, none is judged.
    private static void Skip(ReadOnlySpan<byte> payload,ref int p,int bits,ReadOnlySpan<int> widths)
    {
        foreach(var width in widths)Read(payload,ref p,width,bits);
    }
    public static EdServerCallEnvelope CreateSoloAssignment(ulong controller,uint correlation,ulong island,ulong wake)
        =>CreateAssignment(controller,correlation,island,wake,[],[]);
    // The peers are 48-bit machine numbers, not address texts.
    public static EdServerCallEnvelope CreateAssignment(ulong controller,uint correlation,ulong island,ulong wake,IReadOnlyList<ulong> peers)
        =>CreateAssignment(controller,correlation,island,wake,peers,[]);
    /// <summary>The p8/p9 vectors grant the request's claims by index (267DB20, no length check):
    /// one entry per claim, in request order. The official docked reply carried a fresh allocation
    /// and the first candidate; entity zero is a denial.</summary>
    public static EdServerCallEnvelope CreateAssignment(ulong controller,uint correlation,ulong island,ulong wake,IReadOnlyList<ulong> peers,IReadOnlyList<EdServerIslandClaimGrant> grants)
    {
        var grantCount=grants.Count;
        if(grantCount>MaximumClaims)throw new ArgumentException("Invalid native island claim grants.");
        if(!IsMachineNumber(island)||!IsMachineNumber(wake)||island==wake)
            throw new ArgumentException("Distinct fresh local island and wake sessions are required.");
        var peerCount=peers.Count;
        var peersAreRight=peerCount<=MaximumPeers;
        for(var i=0;peersAreRight&&i<peerCount;i++)
        {
            peersAreRight=IsMachineNumber(peers[i]);
            for(var earlier=0;peersAreRight&&earlier<i;earlier++)peersAreRight=peers[earlier]!=peers[i];
        }
        if(!peersAreRight)throw new ArgumentException("Invalid native island peers.");

        var grantCountBits=CountBits(grantCount);
        var bits=AssignmentHeadBits+CountBits(peerCount)+48*peerCount+grantCountBits+64*grantCount+grantCountBits+32*grantCount+ClosingTextBits;
        var payload=new byte[NativeBitRow.ByteCount(bits)];
        try
        {
            var p=0;
            Write(payload,ref p,AssignmentMethod,8);
            Write(payload,ref p,correlation,32);
            Write(payload,ref p,island,64);
            Write(payload,ref p,wake,64);
            p+=2*64; // two further sessions, zero
            WriteCount(payload,ref p,peerCount);
            for(var i=0;i<peerCount;i++)Write(payload,ref p,peers[i],48);
            // The grants go out as two vectors of the same length: the entities, then the values.
            WriteCount(payload,ref p,grantCount);
            for(var i=0;i<grantCount;i++)Write(payload,ref p,grants[i].Entity,64);
            WriteCount(payload,ref p,grantCount);
            for(var i=0;i<grantCount;i++)Write(payload,ref p,grants[i].Value,32);
            // The length of the closing text stays zero; the envelope judges the controller.
            return new EdServerCallEnvelope(controller,false,bits,payload);
        }
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);}
    }
    private const int SmallestRequestBits=1000,LargestRequestBits=8192,MaximumPeers=32;
    private const ulong RequestMethod=2,AssignmentMethod=3;
    private const char FirstPrintable=(char)0x20,LastPrintable=(char)0x7E;
    // Method, correlation and four sessions; the text length that ends an assignment.
    private const int AssignmentHeadBits=8+32+4*64,ClosingTextBits=32;
    private static bool IsMachineNumber(ulong value)=>value!=0&&value<=NativeBitRow.WidestReference;
    private static int CountBits(int count)=>5+NativeBitRow.CompactExponent((uint)count);
    private static void WriteCount(Span<byte> data,ref int p,int count)
    {var exponent=BitOperations.Log2((uint)count+1);Write(data,ref p,(uint)exponent,5);Write(data,ref p,(uint)count+1-(1U<<exponent),exponent);}
    private static ulong Compressed(ReadOnlySpan<byte> data,ref int p,int bits)
    {var exponent=(int)Read(data,ref p,5,bits);return (1UL<<exponent)+Read(data,ref p,exponent,bits)-1;}
    private static double FiniteDouble(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var value=BitConverter.Int64BitsToDouble((long)Read(data,ref p,64,bits));
        return double.IsFinite(value)?value:throw new InvalidDataException("Invalid native island coordinates.");
    }
    // The three bit helpers the members above are written with.
    private static void Align(ReadOnlySpan<byte> data,ref int p,int bits,bool enabled)
    {
        if(!enabled)return;
        // The bits up to the next byte boundary belong to the request and have to be clear.
        if(Read(data,ref p,-p&7,bits)!=0)throw new InvalidDataException("Nonzero native island alignment padding.");
    }
    private static ulong Read(ReadOnlySpan<byte> data,ref int p,int count,int limit)
    {
        if(count<0||count>64||p<0||(long)p+count>limit)throw new InvalidDataException("Truncated native island request.");
        return NativeBitRow.Take(data,ref p,count);
    }
    private static void Write(Span<byte> data,ref int p,ulong value,int count)=>NativeBitRow.Put(data,ref p,value,count);
}
