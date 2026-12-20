using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

internal static partial class NativeMissionServices
{
    internal static bool VisibleGiver(StarsystemFaction faction)=>!faction.Hidden&&!FactionIdentity.IsSuperpower(faction.Id);

    internal static ulong LocalPower(SystemEconomy economy,IReadOnlyList<StarsystemFaction> factions)
    {
        // A station owner can be foreign. Use the live system controller, including an independent takeover.
        var controller=economy.ControllingFaction;
        // A synthetic or partial table may mark its first row as controller. It cannot establish
        // jurisdiction without a named controller or a system allegiance in the economy.
        var aligned=controller?.Allegiance is {Length:>0} code?FactionIdentity.Superpower(code.ToLowerInvariant()):0;
        if(aligned==0&&controller?.Name is {Length:>0} name)
            aligned=factions.FirstOrDefault(f=>f.Name==name)?.Superpower??0;
        if(aligned==0)aligned=FactionIdentity.Superpower(economy.Allegiance.ToLowerInvariant());
        return FactionIdentity.IsAlignedSuperpower(aligned)?aligned:0;
    }

    // The packing order is unrelated to influence. A visitor must be able to work for the actual port owner
    // and earn progress with either locally represented navy. Promotions still inspect every eligible giver.
    internal static StarsystemFaction[] StationGivers(StarsystemFaction[] inScope,string owner,uint board,AccountState account,ulong market=0,ulong localPower=0)
    {
        var eligible=inScope.Where(f=>VisibleGiver(f)&&!NativeJusticeSummons.Withholds(account,f.Id)).ToArray();
        if(eligible.Length<=MaximumGivers)return eligible;
        var ranked=eligible.OrderByDescending(f=>f.Influence).ThenBy(f=>f.Id).ToArray();
        var selected=new List<StarsystemFaction>(MaximumGivers);
        void Include(StarsystemFaction? faction)
        {
            if(faction!=null&&!selected.Contains(faction)&&selected.Count<MaximumGivers)selected.Add(faction);
        }
        Include(ranked.FirstOrDefault(f=>f.Name==owner)??ranked.FirstOrDefault(f=>f.Controller));
        foreach(var navy in ranked.Where(f=>NativeRanks.Navy(f.Superpower)!=null).GroupBy(f=>f.Superpower))
            if(!selected.Any(f=>f.Superpower==navy.Key))Include(navy.First());
        // With one eligible local giver D6 limits its share. Prefer a second local if the reserved seats permit it.
        foreach(var faction in ranked.OrderByDescending(f=>localPower!=0&&f.Superpower==localPower))
        {
            if(selected.Count>=MaximumGivers-1)break;
            Include(faction);
        }
        // Always rotate one seat, including in a system with both navies and an independent owner. The board counter is shared by every station,
        // so a plain modulo repeats on a loop (two stations alternating see only every other faction): the seat is a mixed hash of the counter and
        // the market instead, so every remaining faction gets the seat over a few visits whatever the loop.
        var others=ranked.Except(selected).ToArray();
        Include(others[RotatingSeat(board,market)%(ulong)others.Length]);
        return selected.ToArray();
    }

    /// <summary>SplitMix64 finaliser of the board counter and the market: the rotating giver seat (<see cref="StationGivers"/>).</summary>
    internal static ulong RotatingSeat(uint board,ulong market)
    {
        var z=board*0x9E3779B97F4A7C15UL^market;
        z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;
        return z^(z>>31);
    }
}
