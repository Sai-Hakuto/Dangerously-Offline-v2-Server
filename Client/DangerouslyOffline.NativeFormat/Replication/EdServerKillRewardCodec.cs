using System.Numerics;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One issuer's share of a kill reward: the issuing faction (a minor faction, a superpower or a Powerplay power id) and the credits.</summary>
public readonly record struct KillRewardShare(ulong Faction,ulong Credits);
/// <summary>The decoded RPC130. <see cref="Kind"/> 1 is a bounty, 0 a combat bond (a conflict zone kill), 4 was seen once without shares.</summary>
public sealed record KillRewardCall(byte Kind,IReadOnlyList<ulong> Commanders,IReadOnlyList<KillRewardShare> Shares,ulong VictimFaction,uint Detail,uint Rank,byte OnFootZone);

/// <summary>
/// Client controller call RPC130, letter 22: the reward the client worked out for a kill, sent within milliseconds of its PUT npc/kill.
/// Layout (105 of 105 official calls decode exactly; victim faction and rank equal the paired npc/kill, and the credits equal the client
/// journal's Bounty / FactionKillBond rows): U8 kind, vector&lt;U64&gt; commander ids, align, vector&lt;(U64, U64)&gt;, align, U64 victim
/// faction, U32 detail, U32 rank, U8 on-foot zone flag. The first pair is not a share (two small numbers of unknown meaning); every further
/// pair is (issuing faction, credits). Vectors carry the compact count of <see cref="EdServerObjectIdListNotificationCodec"/>.
/// A clean victim earns nothing and the client sends no RPC130 for it.
/// </summary>
public static class EdServerKillRewardCodec
{
    public const byte Method=130,Bounty=1,Bond=0;
    public const int MaximumCommanders=16,MaximumShares=32;

    /// <summary>Exact decode (method byte included); false for any other layout, trailing bits, nonzero padding or an exceeded bound.</summary>
    public static bool TryRead(ReadOnlySpan<byte> payload,int bits,out KillRewardCall? call)
    {
        call=null;var p=0;
        if(bits<8||payload.Length!=(bits+7)/8||!Read(payload,ref p,8,bits,out var method)||method!=Method||!Read(payload,ref p,8,bits,out var kind)
            ||!Count(payload,ref p,bits,MaximumCommanders,out var people))return false;
        var commanders=new ulong[people];
        for(var i=0;i<people;i++)if(!Read(payload,ref p,64,bits,out commanders[i]))return false;
        if(!Align(payload,ref p,bits)||!Count(payload,ref p,bits,MaximumShares+1,out var pairs))return false;
        var shares=new List<KillRewardShare>();
        for(var i=0;i<pairs;i++)
        {
            if(!Read(payload,ref p,64,bits,out var key)||!Read(payload,ref p,64,bits,out var value))return false;
            if(i>0)shares.Add(new(key,value));
        }
        if(!Align(payload,ref p,bits)||!Read(payload,ref p,64,bits,out var victim)||!Read(payload,ref p,32,bits,out var detail)
            ||!Read(payload,ref p,32,bits,out var rank)||!Read(payload,ref p,8,bits,out var zone)||p!=bits)return false;
        call=new((byte)kind,commanders,shares,victim,(uint)detail,(uint)rank,(byte)zone);return true;
    }

    /// <summary>Test/author helper: a well-formed payload (method byte included).</summary>
    public static byte[] Create(KillRewardCall call,out int bits)
    {
        if(call.Commanders.Count>MaximumCommanders||call.Shares.Count>MaximumShares)throw new ArgumentException("Too many RPC130 entries.");
        var buffer=new byte[64+call.Commanders.Count*8+(call.Shares.Count+1)*16];var p=0;
        Write(buffer,ref p,Method,8);Write(buffer,ref p,call.Kind,8);WriteCount(buffer,ref p,call.Commanders.Count);
        foreach(var commander in call.Commanders)Write(buffer,ref p,commander,64);
        p=(p+7)&~7;WriteCount(buffer,ref p,call.Shares.Count+1);Write(buffer,ref p,9001,64);Write(buffer,ref p,9007,64);
        foreach(var share in call.Shares){Write(buffer,ref p,share.Faction,64);Write(buffer,ref p,share.Credits,64);}
        p=(p+7)&~7;Write(buffer,ref p,call.VictimFaction,64);Write(buffer,ref p,call.Detail,32);Write(buffer,ref p,call.Rank,32);Write(buffer,ref p,call.OnFootZone,8);
        bits=p;return buffer.AsSpan(0,(p+7)/8).ToArray();
    }

    private static bool Count(ReadOnlySpan<byte> payload,ref int position,int limit,int maximum,out int count)
    {
        count=0;
        if(!Read(payload,ref position,5,limit,out var exponent)||!Read(payload,ref position,(int)exponent,limit,out var rest))return false;
        var value=(1UL<<(int)exponent)+rest-1;
        if(value>(ulong)maximum)return false;
        count=(int)value;return true;
    }
    private static void WriteCount(Span<byte> payload,ref int position,int count)
    {
        var exponent=BitOperations.Log2((uint)count+1);
        Write(payload,ref position,(ulong)exponent,5);Write(payload,ref position,(ulong)count+1-(1UL<<exponent),exponent);
    }
    private static bool Align(ReadOnlySpan<byte> payload,ref int position,int limit)
        =>position%8==0||Read(payload,ref position,8-position%8,limit,out var padding)&&padding==0;
    private static bool Read(ReadOnlySpan<byte> payload,ref int position,int width,int limit,out ulong value)
    {
        value=0;
        if(position+width>limit)return false;
        for(var i=0;i<width;i++,position++)if((payload[position>>3]&(1<<(position&7)))!=0)value|=1UL<<i;
        return true;
    }
    private static void Write(Span<byte> payload,ref int position,ulong value,int width)
    {for(var i=0;i<width;i++,position++)if((value&(1UL<<i))!=0)payload[position>>3]|=(byte)(1<<(position&7));}
}
