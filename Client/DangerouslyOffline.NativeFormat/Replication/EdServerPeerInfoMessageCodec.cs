using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>Calls 13 and 14 of the server-admin controller: the question about a machine and its one answer, which also carries
/// "not available" (identity all ones, nothing else). Contract: docs/contracts/protocol/EdServerPeerInfoMessageCodec.md.
/// EVIDENCE (334925 stub 959510 -> handler 96F250; record 1D3DDA0; official full-20261031-044401, 6/6 RPC14 replies to the
/// client's RPC13 for its own machine): U32 request, U64 commander id (the cmdrId of the HTTP routes), FString commander name,
/// FString active ship prototype (AnacondaMkII / SmallCombat01_NX as the player switched ships), U32 that ship's savegame
/// "fingerprint", then one compressed-count FString vector: entitlement SKUs followed by the user document's nine mode
/// capabilities in their user-XML order (SHIP .. SPACE_LEGS, OPERATIONS). Envelope flag false on all six.
/// The two FStrings are therefore not a route and a key for the self lookup (see <see cref="CreatePlayerInfoReply"/>);
/// <see cref="CreateAvailableReply"/> keeps its shared-world use unchanged.</summary>
public static class EdServerPeerInfoMessageCodec
{
    /// <summary>Private bounds for <see cref="CreatePlayerInfoReply"/> (official: 191 strings, at most 40 bytes each).</summary>
    public const int MaximumPlayerStrings=256,MaximumPlayerText=128;
    /// <summary>
    /// RPC14 player information for the client's own machine (shape in the class summary). The vector does not feed the capability
    /// array behind the docked panel's Disembark gate (the completion 1D6E380 -> 1D720B0 only fills a request record); that array is the
    /// ServerAdmin controller's replicated override 98, one key per string of this vector (<see cref="NativeCapabilitySet"/>).
    /// No entry other than the given strings is added.
    /// </summary>
    public static EdServerCallEnvelope CreatePlayerInfoReply(ulong reference,uint requestId,ulong commanderId,string commanderName,string shipName,
        uint shipFingerprint,IReadOnlyList<string> entitlements)
    {
        ArgumentNullException.ThrowIfNull(entitlements);
        if(commanderId is 0 or ulong.MaxValue||entitlements.Count>MaximumPlayerStrings)throw new ArgumentException("Invalid private player information.");
        var texts=new List<byte[]>{Text(commanderName,true),Text(shipName,true)};
        foreach(var entitlement in entitlements)texts.Add(Text(entitlement,false));
        var count=(uint)entitlements.Count+1;var exponent=System.Numerics.BitOperations.Log2(count);
        var bits=8+32+64+32+5+exponent+texts.Sum(text=>32+text.Length*8);
        var data=new byte[(bits+7)/8];var p=0;
        void Write(ulong value,int width){for(var b=0;b<width;b++,p++)if(((value>>b)&1)!=0)data[p/8]|=(byte)(1<<(p%8));}
        void String(byte[] text){Write((uint)text.Length,32);foreach(var value in text)Write(value,8);}
        Write(14,8);Write(requestId,32);Write(commanderId,64);String(texts[0]);String(texts[1]);Write(shipFingerprint,32);
        Write((uint)exponent,5);Write(count-(1U<<exponent),exponent);
        foreach(var text in texts.Skip(2))String(text);
        try{return new(reference,false,p,data);}finally{CryptographicOperations.ZeroMemory(data);}
    }
    /// <summary>Reads a <see cref="CreatePlayerInfoReply"/> body (tests and diagnostics).</summary>
    public static (uint RequestId,ulong CommanderId,string CommanderName,string ShipName,uint ShipFingerprint,IReadOnlyList<string> Entitlements)
        ReadPlayerInfoReply(EdServerCallEnvelope message)
    {
        if(message is null)throw new ArgumentNullException(nameof(message));
        if(message.Flag)throw new InvalidDataException("Invalid native player-information envelope.");
        var data=message.CopyPayload();var p=0;var limit=message.PayloadBits;
        try
        {
            ulong Read(int width)
            {
                if(p+width>limit)throw new InvalidDataException("Truncated native player information.");
                ulong value=0;for(var b=0;b<width;b++,p++)if(((data[p/8]>>(p%8))&1)!=0)value|=1UL<<b;return value;
            }
            string String()
            {
                var length=Read(32);if(length>MaximumPlayerText)throw new InvalidDataException("Native player text exceeds the private bound.");
                var bytes=new byte[(int)length];for(var index=0;index<bytes.Length;index++)bytes[index]=(byte)Read(8);return System.Text.Encoding.UTF8.GetString(bytes);
            }
            if(Read(8)!=14)throw new InvalidDataException("Invalid native player-information method.");
            var request=(uint)Read(32);var commander=Read(64);var name=String();var ship=String();var fingerprint=(uint)Read(32);
            var exponent=(int)Read(5);if(exponent>9)throw new InvalidDataException("Native player vector exceeds the private bound.");
            var count=(1UL<<exponent)+Read(exponent)-1;if(count>MaximumPlayerStrings)throw new InvalidDataException("Native player vector exceeds the private bound.");
            var values=new string[count];for(var index=0;index<values.Length;index++)values[index]=String();
            if(p!=limit)throw new InvalidDataException("Trailing native player-information bits.");
            return (request,commander,name,ship,fingerprint,values);
        }
        finally{CryptographicOperations.ZeroMemory(data.AsSpan());}
    }
    private static byte[] Text(string? value,bool allowEmpty)
    {
        var bytes=System.Text.Encoding.UTF8.GetBytes(value??"");
        if(value is null||(!allowEmpty&&bytes.Length==0)||bytes.Length>MaximumPlayerText||value.Any(char.IsControl))
            throw new ArgumentException("Invalid native player text.");
        return bytes;
    }
    /// <summary>The answer about another player of a shared world: where it listens on this machine and the key of its link.</summary>
    public static EdServerCallEnvelope CreateAvailableReply(ulong reference,uint requestId,ulong identity,string connectionDetails,string encryptionKey,uint nativeUserId)
    {
        var acceptable=identity!=NotAvailable&&nativeUserId!=0
            &&EdServerIp4Endpoint.TryParse(connectionDetails,out var endpoint)&&endpoint.Address==Loopback
            &&encryptionKey is{Length:KeyCharacters}&&!encryptionKey.AsSpan().ContainsAnyExcept(HexDigits);
        if(!acceptable)throw new ArgumentException("Invalid private peer metadata.");
        var route=System.Text.Encoding.UTF8.GetBytes(connectionDetails);
        var bits=HeadBytes*8+32+route.Length*8+32+KeyCharacters*8+32+ListCountBits;
        var payload=new byte[NativeBitRow.ByteCount(bits)];
        try
        {
            // Everything in front of the closing count is whole bytes; the count of the empty list is five clear bits.
            var p=0;
            NativeBitRow.Put(payload,ref p,ReplyMethod,8);
            NativeBitRow.Put(payload,ref p,requestId,32);
            NativeBitRow.Put(payload,ref p,identity,64);
            NativeBitRow.Put(payload,ref p,(ulong)route.Length,32);
            NativeBitRow.PutRun(payload,ref p,route,route.Length*8);
            NativeBitRow.Put(payload,ref p,KeyCharacters,32);
            foreach(var digit in encryptionKey)NativeBitRow.Put(payload,ref p,digit,8);
            NativeBitRow.Put(payload,ref p,nativeUserId,32);
            return new EdServerCallEnvelope(reference,true,bits,payload);
        }
        finally{CryptographicOperations.ZeroMemory(payload);CryptographicOperations.ZeroMemory(route);}
    }
    public static (uint RequestId, ulong MachineReference) ReadRequest(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.PayloadBits!=RequestBits)throw new InvalidDataException("Invalid native peer-info request shape.");
        var payload=message.Payload;
        var p=0;
        if(NativeBitRow.Take(payload,ref p,8)!=RequestMethod)throw new InvalidDataException("Invalid native peer-info request method.");
        var request=(uint)NativeBitRow.Take(payload,ref p,32);
        return (request,NativeBitRow.Take(payload,ref p,48));
    }
    public static EdServerCallEnvelope CreateUnavailableReply(ulong reference, uint requestId)
    {
        // Behind the identity of all ones everything is zero: two empty strings, the number, an empty list.
        Span<byte> payload=stackalloc byte[NativeBitRow.ByteCount(UnavailableBits)];
        payload.Clear();
        try
        {
            var p=0;
            NativeBitRow.Put(payload,ref p,ReplyMethod,8);
            NativeBitRow.Put(payload,ref p,requestId,32);
            NativeBitRow.Put(payload,ref p,NotAvailable,64);
            return new EdServerCallEnvelope(reference,true,UnavailableBits,payload);
        }
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);}
    }
    public static uint ReadUnavailableReply(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(!message.Flag||message.PayloadBits!=UnavailableBits)throw new InvalidDataException("Invalid native unavailable-peer reply shape.");
        var payload=message.Payload;
        var p=0;
        var method=NativeBitRow.Take(payload,ref p,8);
        var request=(uint)NativeBitRow.Take(payload,ref p,32);
        var identity=NativeBitRow.Take(payload,ref p,64);
        if(method!=ReplyMethod||identity!=NotAvailable||payload[HeadBytes..].ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Expected an explicit native unavailable-peer result.");
        return request;
    }
    private const ulong RequestMethod=13,ReplyMethod=14,NotAvailable=ulong.MaxValue;
    private const uint Loopback=0x7F000001;
    // Method, request number and identity; a request is method, request number and a 48-bit machine.
    private const int HeadBytes=1+4+8,RequestBits=8+32+48;
    private const int KeyCharacters=64,ListCountBits=5;
    // "Not available": the head, two empty strings, a number and the count of an empty list.
    private const int UnavailableBits=HeadBytes*8+32+32+32+ListCountBits;
    private static readonly System.Buffers.SearchValues<char> HexDigits=System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
}
