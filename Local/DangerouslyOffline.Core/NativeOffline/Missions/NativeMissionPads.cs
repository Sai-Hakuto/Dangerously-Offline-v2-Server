using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Landing pads of a mission's hand-in station (owner report 2026-11-18, TEST: a TWRefugeeVIP passenger offer sent a Corsair, a medium ship, to
/// Shenna Institution in Kremata, an Odyssey settlement whose only pad is small; the client denied docking "TooLarge" and the board had not greyed the
/// offer). See testing_tools/living-world/backend/MISSIONS.md "Landing pads".
/// <para><b>How the client greys an offer for the ship (PROVEN, static, build 334925).</b> The offer param switch (FUN_1420d77a0, jump table at
/// RVA 0x20E05E8) sends param type 28 to FUN_1420b1670, which compares the current ship with the fixed landing area "LandingAreaMediumZeroG" and
/// marks the param failed when the ship does not fit it; a failed param shows "$MISSIONUTIL_CONTRACT_GOTO_STATION_INVALID_VAGUE;" ("Ship Too
/// Large") and moves the offer under "Requirements Not Met". The record carries no pad size: it only says "this hand-in has no large pad". No other
/// mission param reads a pad: the client has no small-pad check (no "LandingAreaSmall" string in the executable).</para>
/// <para><b>When the official server sends it (EVIDENCE, private corpus, 727 board offers, destination pads from the economy pack).</b> Every station
/// goto in the outpost form (type 21) whose station's largest pad is medium carries type 28 (54/54 outside the mining template, whose hand-in is the giver
/// the player is docked at); no goto whose station has a large pad carries it (type 38 station or port form, 260/260). No official station, port or
/// passenger destination is small-only (0/316): the client could not grey such an offer for a medium or large ship.</para>
/// <para><b>Rules here.</b> (1) A family whose turn-in is a landing at its destination (<see cref="NativeMissionFamily.LandsAtDestination"/>) only
/// targets destinations with a medium or large pad (<see cref="Landable"/>, applied in <see cref="NativeMissionFamily.Scoped"/>). (2) An offer whose
/// hand-in station's largest pad is medium is served with the type-28 record and its station goto in the outpost form (type 21); one whose hand-in
/// has a large pad is served without type 28 and with the station form (type 38) (<see cref="Apply"/>). So a large ship sees medium-only hand-ins
/// greyed, and no offer needs a small pad. Offers stored before this rule (pads unknown) are served unchanged.</para>
/// </summary>
internal static class NativeMissionPads
{
    /// <summary>Largest pad ranks (<see cref="NativeMissionDestination.Pad"/>): none or unknown, small, medium, large.</summary>
    internal const int None=0,Small=1,Medium=2,Large=3;
    internal const string ShipTooLarge="$MISSIONUTIL_CONTRACT_GOTO_STATION_INVALID_VAGUE;";
    internal const byte ShipTooLargeType=28,OutpostGotoType=21,StationGotoType=38;
    internal const string StationGoto="$MISSIONUTIL_CONTRACT_GOTO_STATION;";

    /// <summary>The largest pad of a pack market (3 large, 2 medium, 1 small, 0 none).</summary>
    internal static int Rank((int Large,int Medium,int Small) pads)=>pads.Large>0?Large:pads.Medium>0?Medium:pads.Small>0?Small:None;
    internal static int Rank(EconomyMarket? market)=>market is null?None:Rank(market.Pads);
    /// <summary>The largest pad a station type guarantees, for a curated table without pad data (passenger route hubs). EVIDENCE (economy pack
    /// 2026-10-29, 1 in 32 shards, largest pad by type): Outpost M 983/987; Planetary Outpost L 452, M 284 of 741 (so only medium is guaranteed);
    /// Coriolis, Dodec, Orbis, Ocellus, asteroid base, Planetary Port and megaship L (the few zero rows are missing data). Settlements and unknown types
    /// guarantee nothing (None: not landable).</summary>
    internal static int RankOfType(string type)=>type.Trim().ToLowerInvariant() switch
    {
        "outpost" or "planetary outpost" or "crateroutpost"=>Medium,
        "coriolis" or "coriolis starport" or "orbis" or "orbis starport" or "ocellus" or "ocellus starport" or "dodec" or "dodec starport" or "asteroidbase" or "asteroid base"
            or "mega ship" or "megaship" or "planetary port" or "craterport"=>Large,
        _=>None,
    };
    /// <summary>Whether a ship can land there whatever its size class allows: a medium or large pad (every medium ship fits; a large ship is greyed
    /// on a medium-only one by the type-28 record).</summary>
    internal static bool Landable(NativeMissionDestination value)=>value.Pad>=Medium;

    // ---------------------------------------------------------------- destination weighting (owner request 2026-11-18)
    /// <summary>POLICY weights of the destination buckets for the courier, delivery and passenger families: orbital stations whose largest pad is
    /// medium (outposts: the common case), orbital stations with a large pad, surface stations and settlements (with a medium or large pad).</summary>
    internal const int MediumWeight=55,LargeWeight=35,PlanetaryWeight=10;
    /// <summary>POLICY: the reward factor of a surface destination (ports and settlements: the owner asked for planetary deliveries rarer and better paid).</summary>
    internal const double PlanetaryPremium=1.3;
    internal enum Bucket{Medium,Large,Planetary,Other}
    internal static Bucket BucketOf(NativeMissionDestination value)=>value.Surface||value.Settlement?(value.Pad>=Medium?Bucket.Planetary:Bucket.Other)
        :value.Pad==Large?Bucket.Large:value.Pad==Medium?Bucket.Medium:Bucket.Other;
    /// <summary>
    /// The index in <paramref name="candidates"/> that <paramref name="pick"/> selects: a bucket by <see cref="MediumWeight"/>,
    /// <see cref="LargeWeight"/> and <see cref="PlanetaryWeight"/> over the buckets that have a candidate (renormalised), then a candidate of that bucket
    /// in list order. Indices in <paramref name="avoid"/> (an earlier slot's pick) are left out while any other candidate is left. A list with no
    /// candidate in any bucket (pads unknown) falls back to <c>pick % count</c> over the candidates. Pure: no draw.
    /// </summary>
    internal static int Pick(IReadOnlyList<NativeMissionDestination> candidates,uint pick,ICollection<int>? avoid=null)
    {
        if(candidates.Count==0)throw new ArgumentException("No candidate.",nameof(candidates));
        var open=Enumerable.Range(0,candidates.Count).Where(index=>avoid is null||!avoid.Contains(index)).ToList();
        if(open.Count==0)open=[..Enumerable.Range(0,candidates.Count)];
        var buckets=new List<int>[3];
        for(var i=0;i<3;i++)buckets[i]=[];
        foreach(var index in open)if(BucketOf(candidates[index]) is var b&&b!=Bucket.Other)buckets[(int)b].Add(index);
        int[] weights=[MediumWeight,LargeWeight,PlanetaryWeight];
        var total=0;for(var i=0;i<3;i++)if(buckets[i].Count>0)total+=weights[i];
        if(total==0)return open[(int)(pick%(uint)open.Count)];
        var roll=(int)(pick%(uint)total);var rest=pick/(uint)total;
        for(var i=0;i<3;i++)
        {
            if(buckets[i].Count==0)continue;
            if(roll>=weights[i]){roll-=weights[i];continue;}
            return buckets[i][(int)(rest%(uint)buckets[i].Count)];
        }
        return buckets.First(value=>value.Count>0)[0];
    }
    /// <summary>A deterministic per-board value for a family that draws nothing for its destination (the courier): mixes the board's time and number
    /// (<see cref="NativeMissionContext.Board"/>), giver station, giver ordinal and slot (SplitMix64). No draw, so no other offer moves.</summary>
    internal static uint Mix(long now,uint board,ulong market,int ordinal,int slot)
    {
        var x=unchecked(((ulong)now*0x9E3779B97F4A7C15UL+board*0xD1B54A32D192ED03UL)^market^((ulong)(uint)ordinal<<32)^(uint)slot);
        x=unchecked((x^(x>>30))*0xBF58476D1CE4E5B9UL);x=unchecked((x^(x>>27))*0x94D049BB133111EBUL);
        return (uint)(x^(x>>31));
    }
    /// <summary><paramref name="reward"/> with the <see cref="PlanetaryPremium"/> for a surface destination (rounded to whole credits); unchanged otherwise.</summary>
    internal static double Premium(double reward,bool surface)=>surface?Math.Round(reward*PlanetaryPremium):reward;
    /// <summary>Whether a stored offer's destination is on a surface (its persisted destination kind).</summary>
    internal static bool Surface(NativeMissionOffer offer)=>offer.DestinationKind is NativeMissionDestinationKind.Port or NativeMissionDestinationKind.Settlement||offer.PortForm;

    // ---------------------------------------------------------------- the served offer
    /// <summary>The largest pad of the station where the offer is handed in (the destination for a family that lands there, else the giver); 0 when
    /// not stored (offers placed before this rule).</summary>
    internal static int HandInPad(NativeMissionFamily family,NativeMissionOffer offer)=>family.LandsAtDestination?offer.DestinationPad:offer.GiverPad;
    /// <summary>
    /// The served offer params with the official pad records (rules in the class summary): for a family that lands at its destination, or any family whose
    /// params carry the type-28 record (a giver hand-in), the type-28 record is present exactly when the hand-in's largest pad is medium, placed where the
    /// official offers carry it (after the requirement records, before the first type 27, 41 or 40 record that follows the time left; at the end when none).
    /// For a family that lands at its destination, its plain station goto ("$MISSIONUTIL_CONTRACT_GOTO_STATION;", type 21 or 38) takes the official form of
    /// that pad: outpost form 21 for medium, station form 38 for large. Unknown pads (0) leave the params unchanged.
    /// <para>Settlement, megaship and port gotos ($MISSIONUTIL_CONTRACT_GOTO_SETTLEMENT; / _MEGA_SHIP; / _PORT;) keep their wording: form 21 is the
    /// station form only, and the type-28 check reads no goto record (its handler tests the ship alone). So a medium-only settlement or port hand-in gets
    /// the type-28 record with its own goto. EVIDENCE that type 28 coexists with a settlement goto: the official planetary assassination offers
    /// (GOTO_SETTLEMENT and GOTO_PLANET, 8/8); a type-38 port goto with type 28 has no official sample (INFERRED from the handler).</para>
    /// </summary>
    internal static IReadOnlyList<EdServerMissionParam> Apply(NativeMissionFamily family,NativeMissionOffer offer,IReadOnlyList<EdServerMissionParam> list)
    {
        var landing=family.LandsAtDestination;
        if(!landing&&!list.Any(value=>value.Type==ShipTooLargeType))return list;
        var pad=HandInPad(family,offer);
        if(pad<Medium)return list;
        var output=new List<EdServerMissionParam>(list.Count+1);
        foreach(var value in list)
        {
            if(value.Type==ShipTooLargeType)continue;
            output.Add(landing&&value.Type is OutpostGotoType or StationGotoType&&value.Name.ToString()==StationGoto
                &&offer.DestinationMarketName.Length>0&&value.Value.ToString().Contains(offer.DestinationMarketName,StringComparison.Ordinal)?Goto(offer,pad):value);
        }
        if(pad==Medium)
        {
            var time=output.FindIndex(value=>value.Type==5);
            var at=output.FindIndex(Math.Max(0,time),value=>value.Type is 27 or 41 or 40);
            output.Insert(at<0?output.Count:at,new("",ShipTooLarge,ShipTooLargeType,1));
        }
        return output;
    }
    /// <summary>The destination's plain station goto in the official form of its pad (medium: outpost form 21, large: station form 38).</summary>
    internal static EdServerMissionParam Goto(NativeMissionOffer offer,int pad)
    {
        var distance=$"($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={NativeMissionFamily.F6(offer.DestinationDistance)};)";
        return pad==Medium
            ?new(StationGoto,$"{offer.DestinationMarketName}+{distance}",OutpostGotoType,0)
            :new(StationGoto,$"$MissionUtil_Station:#StationName={offer.DestinationMarketName}; {distance}",StationGotoType,0);
    }
}
