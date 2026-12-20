using System.Numerics;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>Referenced pose (968480): U64 anchor frame, raw position xyz and rotation vector (doubles), 1-bit flag.</summary>
public readonly record struct ScenarioPose(ulong Anchor,double X,double Y,double Z,double RotX,double RotY,double RotZ,bool Flag);

/// <summary>One typed RPC10 property: a pose, a text value or a U32 (exactly one is set, by <see cref="Tag"/>).</summary>
public sealed record ScenarioProperty(string Name,uint Tag,ScenarioPose? Pose=null,string? Text=null,uint Number=0)
{
    public static ScenarioProperty Location(ScenarioPose pose)=>new("Location",EdServerScenarioLocationMessageCodec.PoseTag,Pose:pose);
    public static ScenarioProperty Named(string name,string text)=>new(name,EdServerScenarioLocationMessageCodec.TextTag,Text:text);
    public static ScenarioProperty Count(string name,uint number)=>new(name,EdServerScenarioLocationMessageCodec.NumberTag,Number:number);
}

/// <summary>A scenario the server activates at a location: template id, anchor frame and its typed property set.</summary>
public sealed record ScenarioLocation(ulong Template,ulong Anchor,IReadOnlyList<ScenarioProperty> Properties);

/// <summary>
/// RPC10, server to client on the ServerAdmin controller, letter 23, flag clear (build 334925 descriptor 51338A8, reader 983EB0):
/// U64 template (53C900), U64 anchor (53C900), then a bit field (53C3A0): a compressed bit length (5-bit exponent of length+1, then that
/// many residual bits) followed by exactly that many bits holding a compressed property count and per property an FString name (U32 byte
/// length, bytes), a U32 type tag and the typed value: <see cref="PoseTag"/> a 968480 pose (449 bits), <see cref="TextTag"/> an FString,
/// <see cref="NumberTag"/> a U32. Unaligned like every server-to-client call.
/// Evidence (private captures, 11548 official RPC10, all re-decoded to their exact declared width): every one carries Location,
/// ScenarioName and ScenarioSpecType; the outer anchor equals the Location anchor, and the Location pose is bit-equal to the RPC18 item
/// the scenario belongs to. The official server pushed it in the RPC2 reply batch (after RPC18, before RPC3) when the island request was
/// in normal space at a beacon or resource site, and again after RPC4 pose updates inside that instance.
/// </summary>
public static class EdServerScenarioLocationMessageCodec
{
    public const byte Method=10;
    public const uint PoseTag=0xA65F_BEE4,TextTag=0xA9F0_95E3,NumberTag=0x2074_E92A;
    /// <summary>Private bounds, well above any captured push (3 properties, 24-byte names).</summary>
    public const int MaximumProperties=16,MaximumText=256;

    /// <summary>The official property set: Location (the RPC18 item pose), ScenarioName and ScenarioSpecType.</summary>
    public static ScenarioLocation Create(ulong template,ScenarioPose location,string scenarioName,uint specType)
        =>new(template,location.Anchor,[ScenarioProperty.Location(location),ScenarioProperty.Named("ScenarioName",scenarioName),ScenarioProperty.Count("ScenarioSpecType",specType)]);

    public static EdServerCallEnvelope CreatePush(ulong controller,ScenarioLocation scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if(scenario.Template==0||scenario.Anchor==0)throw new ArgumentException("A native scenario template and anchor are required.");
        if(scenario.Properties.Count>MaximumProperties)throw new ArgumentException("Too many native scenario properties.");
        var fieldBits=CountBits(scenario.Properties.Count);
        foreach(var property in scenario.Properties)fieldBits+=PropertyBits(property);
        var bits=8+64+64+CountBits(fieldBits)+fieldBits;
        var payload=new byte[(bits+7)/8];var p=0;
        Write(payload,ref p,Method,8);Write(payload,ref p,scenario.Template,64);Write(payload,ref p,scenario.Anchor,64);
        WriteCount(payload,ref p,fieldBits);WriteCount(payload,ref p,scenario.Properties.Count);
        foreach(var property in scenario.Properties)
        {
            WriteText(payload,ref p,property.Name);Write(payload,ref p,property.Tag,32);
            switch(property.Tag)
            {
                case PoseTag:
                    var pose=property.Pose!.Value;Write(payload,ref p,pose.Anchor,64);
                    foreach(var value in (ReadOnlySpan<double>)[pose.X,pose.Y,pose.Z,pose.RotX,pose.RotY,pose.RotZ])
                        Write(payload,ref p,BitConverter.DoubleToUInt64Bits(value),64);
                    Write(payload,ref p,pose.Flag?1UL:0UL,1);break;
                case TextTag:WriteText(payload,ref p,property.Text!);break;
                default:Write(payload,ref p,property.Number,32);break;
            }
        }
        if(p!=bits)throw new InvalidOperationException("Native RPC10 width mismatch.");
        return new(controller,false,p,payload);
    }

    /// <summary>Exact decode of an RPC10 payload (method byte included).</summary>
    public static ScenarioLocation ReadPush(ReadOnlySpan<byte> payload,int bits)
    {
        if(bits<8+64+64+5||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC10 bound.");
        var p=0;
        if(Read(payload,ref p,8,bits)!=Method)throw new InvalidDataException("Invalid native RPC10 method.");
        return ReadBody(payload,ref p,bits);
    }
    /// <summary>Exact decode of RPC10 argument bits (method byte excluded), the form a private capture stores.</summary>
    public static ScenarioLocation ReadPushArguments(ReadOnlySpan<byte> arguments,int bits)
    {
        if(bits<64+64+5||arguments.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC10 argument bound.");
        var p=0;return ReadBody(arguments,ref p,bits);
    }
    private static ScenarioLocation ReadBody(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var template=Read(data,ref p,64,bits);var anchor=Read(data,ref p,64,bits);
        var fieldBits=ReadCount(data,ref p,bits);
        if(fieldBits>(ulong)(bits-p))throw new InvalidDataException("Native RPC10 bit field exceeds the payload.");
        var end=p+(int)fieldBits;
        var count=ReadCount(data,ref p,end);
        if(count>MaximumProperties)throw new InvalidDataException("Native RPC10 properties exceed the private bound.");
        var properties=new ScenarioProperty[count];
        for(var i=0;i<properties.Length;i++)
        {
            var name=ReadText(data,ref p,end);var tag=(uint)Read(data,ref p,32,end);
            properties[i]=tag switch
            {
                PoseTag=>new(name,tag,Pose:ReadPose(data,ref p,end)),
                TextTag=>new(name,tag,Text:ReadText(data,ref p,end)),
                NumberTag=>new(name,tag,Number:(uint)Read(data,ref p,32,end)),
                _=>throw new InvalidDataException("Unknown native RPC10 property type."),
            };
        }
        if(p!=end||end!=bits)throw new InvalidDataException("Native RPC10 has trailing bits.");
        return new(template,anchor,properties);
    }
    private static ScenarioPose ReadPose(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var anchor=Read(data,ref p,64,bits);Span<double> v=stackalloc double[6];
        for(var i=0;i<6;i++)v[i]=BitConverter.UInt64BitsToDouble(Read(data,ref p,64,bits));
        return new(anchor,v[0],v[1],v[2],v[3],v[4],v[5],Read(data,ref p,1,bits)!=0);
    }
    private static int PropertyBits(ScenarioProperty property)
    {
        var bits=TextBits(property.Name)+32;
        return property.Tag switch
        {
            PoseTag when property.Pose is not null=>bits+64+6*64+1,
            TextTag when property.Text is not null=>bits+TextBits(property.Text),
            NumberTag=>bits+32,
            _=>throw new ArgumentException("Invalid native scenario property."),
        };
    }
    private static int CountBits(int count){var exponent=BitOperations.Log2((uint)count+1);return 5+exponent;}
    private static void WriteCount(Span<byte> data,ref int p,int count)
    {var exponent=BitOperations.Log2((uint)count+1);Write(data,ref p,(ulong)exponent,5);Write(data,ref p,(ulong)count+1-(1UL<<exponent),exponent);}
    private static ulong ReadCount(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var exponent=(int)Read(data,ref p,5,bits);
        if(exponent>31)throw new InvalidDataException("Invalid native RPC10 count.");
        return (1UL<<exponent)+Read(data,ref p,exponent,bits)-1;
    }
    private static int TextBits(string value)
    {
        if(value.Length>MaximumText||value.Any(c=>c is <(char)0x20 or >(char)0x7E))throw new ArgumentException("Invalid native scenario text.");
        return 32+8*value.Length;
    }
    private static void WriteText(Span<byte> data,ref int p,string value)
    {Write(data,ref p,(ulong)value.Length,32);foreach(var c in value)Write(data,ref p,c,8);}
    private static string ReadText(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var length=Read(data,ref p,32,bits);
        if(length>MaximumText)throw new InvalidDataException("Native RPC10 text exceeds the private bound.");
        var chars=new char[length];for(var i=0;i<chars.Length;i++)chars[i]=(char)Read(data,ref p,8,bits);
        return new string(chars);
    }
    private static ulong Read(ReadOnlySpan<byte> payload,ref int position,int width,int limit)
    {
        if(width is <0 or >64||position<0||position+width>limit)throw new InvalidDataException("Truncated native RPC10.");
        var result=0UL;
        for(var i=0;i<width;i++,position++)
            if((payload[position>>3]&(1<<(position&7)))!=0)result|=1UL<<i;
        return result;
    }
    private static void Write(Span<byte> payload,ref int position,ulong value,int width)
    {
        for(var i=0;i<width;i++,position++)
            if((value&(1UL<<i))!=0)payload[position>>3]|=(byte)(1<<(position&7));
    }
}
