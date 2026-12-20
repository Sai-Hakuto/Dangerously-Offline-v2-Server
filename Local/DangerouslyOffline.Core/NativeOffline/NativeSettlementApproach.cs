using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// F2 early (GROUND-CONFLICT-ZONES.md "Settlement height", owner idea 2026-11-29): learn a dropship destination's base origin at the supercruise exit,
/// before the dropship needs it, and tell the client to re-read the system's document.
/// <para>EVIDENCE (client RPC5 on the primary controller, one-way, 264 argument bits: U32 id, Bool, three doubles, F32 200000, 7 zero bits): at every
/// settlement approach the client sends the placed base origin in the body frame, 0.0 m from the RPC136 request pose that follows. Official capture
/// 2026-10-31: 4 settlements, RPC5 30-60 s before RPC136 (the ground zone: 07:17:32, deploy 07:18:11, RPC136 07:18:13); TEST 2026-11-28 (Inoue's
/// Forge): RPC5 at the supercruise exit 17:10:16.5, RPC136 58 s later. RPC5 carries no body or site: the commander's held dropship booking names the
/// site, and the report is taken only within <see cref="MaximumOffset"/> of the site's served arrival (same body frame).</para>
/// <para>INFERENCE (not proven statically): the client re-resolves the dropship's set-down target from the refreshed document (the booking reply
/// parser FUN_142408860 keeps only the market id, so the target comes from the document's arrival). The live test decides it.</para>
/// </summary>
internal static class NativeSettlementApproach
{
    /// <summary>The RPC5 call width with the position (8 method bits + 264 argument bits).</summary>
    internal const int PositionBits=8+264;
    /// <summary>The farthest a report may lie from the served arrival (metres): the served heights were off by up to 4.2 km per body (EVIDENCE).</summary>
    internal const double MaximumOffset=10_000;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>The position of an RPC5 call (payload with the method byte), or null for another width, a zero or a non-finite position.</summary>
    internal static (double X,double Y,double Z)? Read(ReadOnlySpan<byte> payload,int bits)
    {
        if(bits!=PositionBits||payload.Length*8<bits||payload[0]!=5)return null;
        var (x,y,z)=(At(payload,41),At(payload,105),At(payload,169));
        if(!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(z)||x==0&&y==0&&z==0)return null;
        return (x,y,z);
    }

    private static double At(ReadOnlySpan<byte> payload,int offset)
    {
        ulong value=0;
        for(var i=0;i<64;i++)if((payload[(offset+i)/8]>>((offset+i)%8)&1)!=0)value|=1UL<<i;
        return BitConverter.UInt64BitsToDouble(value);
    }

    /// <summary>
    /// Learns the reported base origin for the commander's dropship destination (a held or boarded dropship booking in the current system to a
    /// battlesite with a served arrival). Returns the system when the store changed (the caller announces it), else null.
    /// </summary>
    internal static ulong? Learn(AccountState account,Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>> battlesites,NativeSettlementAnchors anchors,
        double x,double y,double z,long nowUnix)
    {
        if(account.NativeSave is not {} save||save.TaxiBooking is not {Dropship:true} booking)return null;
        var system=save.Profile.CurrentSystem&SystemMask;
        if(booking.System!=system)return null;
        var site=battlesites(system).FirstOrDefault(s=>s.Market==booking.Destination);
        if(site.Market==0||site.BodySite==0||site.Arrival is not {} arrival)return null;
        var offset=Math.Sqrt((arrival.X-x)*(arrival.X-x)+(arrival.Y-y)*(arrival.Y-y)+(arrival.Z-z)*(arrival.Z-z));
        if(offset>MaximumOffset)
        {
            OfflineDiagnostics.Current?.Write("info","data.authority","settlement.approach.ignored",
                "A settlement approach report lies too far from the dropship destination's served arrival; nothing learned.",
                new Dictionary<string,string?>{["market"]=site.Market.ToString(CultureInfo.InvariantCulture),["offset"]=offset.ToString("F0",CultureInfo.InvariantCulture)});
            return null;
        }
        if(!anchors.Learn(arrival.Body,site.BodySite,x,y,z,nowUnix))return null;
        OfflineDiagnostics.Current?.Write("info","data.authority","settlement.approach.learned",
            "The dropship destination's base origin was learned at the approach; the system's document is announced.",
            new Dictionary<string,string?>{["market"]=site.Market.ToString(CultureInfo.InvariantCulture),["offset"]=offset.ToString("F1",CultureInfo.InvariantCulture)});
        return system;
    }
}
