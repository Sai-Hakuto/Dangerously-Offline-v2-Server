using System.Globalization;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Powerplay S2 rank rewards (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §7, §0 D16-D17; POWERPLAY-PACK.md "Rank rewards: power modules and perks").
/// <para>EVIDENCE (the served powers/list <c>perks[]</c>, game definitions): each power lists 12 module rewards (<c>type: "module"</c>, a module long-name
/// token, a per-power <c>unlockRank</c> 34..97) and perks with a signed percent <c>value</c>, an <c>unlockRank</c> and an <c>availability</c> ("occupied":
/// territory the power controls; "uncontrolled": territory it does not). The client hub lists them by rank (<c>$PP2_Hub_Perk_Module:#moduleName=</c>,
/// "Available to be fitted in outfitting"). The leave dialog says leaving loses "module access and earned perks".</para>
/// <para>POLICY: a module family is unlocked while the commander's served rank (NativePowerplayRanks.Served: 0 on probation or unpledged) reaches its
/// unlockRank in the pledged power's table; the perk token names size 1 of the Prismatic shield, and every size of the family unlocks with it (INFERRED).
/// Unlocked families join outfitting at every station (list and buy alike, NativeShipyardServices via ShipyardCatalogue.Unlocked) and carrier contracts
/// at the ordinary price; locked ones stay contract black market (×10). Owned modules are never removed: fitted and stored ones stay after a leave, they
/// just cannot be bought. A perk applies only where the server sets the price and the client takes it from the server (§7.2): the rebuy
/// (controlled_rebuy, the served powerMultiplier) and the weapon module cost (weaponModuleCost, the served outfitting cost). The rest is not applied
/// (each reason in POWERPLAY-PACK.md).</para>
/// </summary>
internal sealed class NativePowerplayRewards(Func<uint,bool> served,Func<NativePowerplayRanks.Table?> table,Func<NativePowerplayCatalogue?> catalogue,
    Func<ulong,NativePowerplayAssignments.Control?> control)
{
    internal const string ControlledRebuy="controlled_rebuy",WeaponModuleCost="weaponModuleCost";
    private static readonly Regex Size=new("_Size[0-9]+_",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);

    /// <summary>The module symbols the commander's rank unlocks now (none unpledged, on probation or without a pack).</summary>
    internal IReadOnlyCollection<string> Modules(AccountState account)=>Unlocked(account,served,table(),catalogue());
    /// <summary>The perk's percent in <paramref name="system"/> (0 when none applies).</summary>
    internal double Percent(AccountState account,string perk,ulong system)=>Percent(account,perk,control(system),served,table(),catalogue());
    /// <summary>The rebuy multiplier (served as powerMultiplier and charged): 1 + controlled_rebuy / 100 in the pledged power's territory, never below 0.</summary>
    internal double RebuyMultiplier(AccountState account)=>Multiplier(Percent(account,ControlledRebuy,account.NativeSave?.Profile.CurrentSystem??0));
    /// <summary>The weapon cost multiplier in <paramref name="system"/> (weaponModuleCost; hardpoint and utility weapons, Hpt_).</summary>
    internal double WeaponMultiplier(AccountState account,ulong system)=>Multiplier(Percent(account,WeaponModuleCost,system));

    internal static double Multiplier(double percent)=>Math.Max(0,1+percent/100);

    internal static IReadOnlyCollection<string> Unlocked(AccountState account,Func<uint,bool> served,NativePowerplayRanks.Table? table,NativePowerplayCatalogue? catalogue)
    {
        var rank=NativePowerplayRanks.Served(account,served,table);
        if(rank<=0||catalogue?.Perks.GetValueOrDefault(account.NativePowerplay.PowerId) is not {} perks)return [];
        var symbols=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var perk in perks.Where(value=>value.Type=="module"&&value.UnlockRank<=rank))
            foreach(var symbol in Family(perk.Name))symbols.Add(symbol);
        return symbols;
    }

    /// <summary>
    /// The family of a rewarded module: every Powerplay row of the module table (NativeLockedModules) that differs only in its _SizeN_ part
    /// (the Prismatic shield token names size 1; INFERRED all sizes unlock together), or the symbol alone when the table has no such row.
    /// </summary>
    internal static IReadOnlyList<string> Family(string symbol)
    {
        var key=Size.Replace(symbol,"_Size*_");
        var rows=NativeLockedModules.Table.Where(row=>row.Set==LockedModuleSet.Powerplay&&string.Equals(Size.Replace(row.Symbol,"_Size*_"),key,StringComparison.OrdinalIgnoreCase))
            .Select(row=>row.Symbol).ToArray();
        return rows.Length>0?rows:[symbol];
    }

    /// <summary>
    /// The best value of <paramref name="perk"/> the commander's rank reaches (the largest magnitude: rebuy and cost perks are negative, payouts
    /// positive), when its availability matches the system: occupied = the pledged power controls it (Exploited, Fortified or Stronghold);
    /// uncontrolled = it does not. Unknown control (no pack row): 0.
    /// </summary>
    internal static double Percent(AccountState account,string perk,NativePowerplayAssignments.Control? control,Func<uint,bool> served,NativePowerplayRanks.Table? table,
        NativePowerplayCatalogue? catalogue)
    {
        var rank=NativePowerplayRanks.Served(account,served,table);
        if(rank<=0||control is not {} owner||catalogue?.Perks.GetValueOrDefault(account.NativePowerplay.PowerId) is not {} perks)return 0;
        var occupied=owner.PowerId!=0&&owner.PowerId==account.NativePowerplay.PowerId;
        var values=perks.Where(value=>value.Type=="perk"&&value.Name==perk&&value.UnlockRank<=rank
            &&(value.Availability=="occupied"?occupied:value.Availability=="uncontrolled"&&!occupied)).Select(value=>value.Value).ToArray();
        return values.Length==0?0:values.MaxBy(Math.Abs);
    }

    /// <summary>A cost after a multiplier, rounded half up to whole credits (a multiplier of 1 changes nothing).</summary>
    internal static long Apply(long cost,double multiplier)=>multiplier==1?cost:(long)Math.Round(cost*multiplier,MidpointRounding.AwayFromZero);

    internal static void Log(string what,long before,long after,double multiplier)=>
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.perk."+what,"A Powerplay perk changed a price.",
            new Dictionary<string,string?>{["before"]=before.ToString(CultureInfo.InvariantCulture),["after"]=after.ToString(CultureInfo.InvariantCulture),
                ["multiplier"]=multiplier.ToString(CultureInfo.InvariantCulture)});
}
