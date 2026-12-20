using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Letter type the official server used for each server-to-client call method we send.
/// Source: every native-rpc "in" event paired with its native-letter dispatch in the private captures
/// full-20261025-* .. full-20261027-235247 (one letter type per method, no exceptions). The reply letter
/// mirrors the request letter (45/66/70/123 on 22 are answered on 22; 13/17/43/49-60/78/80-89 on 23 on 23;
/// RPC2 on 22 is answered with RPC3 on 23; the clock reply RPC21 is letter 20). The instance-entry pushes that follow every RPC3,
/// RPC12 (130/130) and RPC133 (172/172, also after RPC130), arrive on letter 22 (delivery class 1).</summary>
internal static class NativeReplyLetters
{
    internal static readonly IReadOnlyDictionary<byte,byte> Official=new Dictionary<byte,byte>
    {
        [3]=23,[10]=23,[12]=22,[14]=23,[18]=23,[21]=20,[44]=23,[46]=22,[52]=23,[53]=23,[54]=23,[55]=23,[62]=23,[67]=22,[71]=22,
        [79]=23,[81]=23,[82]=23,[84]=23,[86]=23,[87]=23,[90]=23,[102]=22,[133]=22,
        // ServerAdmin text message RPC0 (full-20261027-024126, full-20261101-000606: every RPC0, e.g. <engineerUpdate>): letter 22,
        // delivery class 1.
        [0]=22,
        // ServerCargoBridge collection result (full-20261026-204051 x2, full-20261029-213852 x1): letter 23.
        [101]=23,
        // Operations catalogue replies RPC103 (x5) and RPC104 (x1) (full-20261101-072857): letter 22 (OPERATIONS.md slice 2).
        [103]=22,[104]=22,
        // Operation start group (full-20261101-072857): RPC105 x2, RPC107 x3, RPC108 x10, RPC109 x6, RPC110 x10, RPC111 x1, RPC112 x1, RPC113 x4,
        // all letter 22 (OPERATIONS.md slice 4).
        [105]=22,[107]=22,[108]=22,[109]=22,[110]=22,[111]=22,[112]=22,[113]=22,
        // Operation completion RPC114 (full-20261113-023323 run 1, x1): letter 22.
        [114]=22,
        // Scenario channel (full-20261025-215931, full-20261027-004142): 148 x4, 149 x4, 150 x97, 152 x97, 153 x1, all letter 23.
        [148]=23,[149]=23,[150]=23,[152]=23,[153]=23,
    };

    /// <summary>Official letter for a reply method; a method without an official sample is a programming error.</summary>
    internal static byte For(byte method)=>Official.TryGetValue(method,out var letter)?letter
        :throw new InvalidOperationException("reply-letter-unsampled");

    internal static byte For(EdServerCallEnvelope response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if(response.PayloadBits<8)throw new InvalidDataException("reply-method-required");
        var payload=response.CopyPayload();
        try{return For(payload[0]);}
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);}
    }

    /// <summary>True when the method has no official sample or the letter matches the official one.</summary>
    internal static bool Matches(byte method,byte letter)=>!Official.TryGetValue(method,out var official)||official==letter;
}
