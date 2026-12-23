namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Which side bans which smuggler good. EVIDENCE (economy pack 20261029c, 5,400 markets with a prohibited list, measured 2026-12-23,
/// docs/v2/BLACK-MARKETS.md): the lists follow the owner's superpower and government; nearly every cell is above 80% or below 20%.
/// A good is banned here when at least half of the listed markets of that pair ban it. A pair without data takes the independent rule of its government.
/// </summary>
public static class ContrabandLaws
{
    public const uint Slaves=128049243,ImperialSlaves=128667728,BasicNarcotics=128049212,Tobacco=128049213,CombatStabilisers=128049670,
        OnionHeadGamma=128983059,BootlegLiquor=128672306,NerveAgents=128672304,BattleWeapons=128049234,PersonalWeapons=128049233,Landmines=128672312,
        NonLethalWeapons=128049236,ReactiveArmour=128049235,Beer=128049214,Wine=128049215,Liquor=128049216,PerformanceEnhancers=128049209,
        ProgenitorCells=128049669,ConsumerTechnology=128049240;
    /// <summary>The goods this table decides. Any other good of a contraband category (rare goods) stays contraband everywhere.</summary>
    public static readonly IReadOnlySet<uint> Known=new HashSet<uint>{Slaves,ImperialSlaves,BasicNarcotics,Tobacco,CombatStabilisers,OnionHeadGamma,BootlegLiquor,
        NerveAgents,BattleWeapons,PersonalWeapons,Landmines,NonLethalWeapons,ReactiveArmour,Beer,Wine,Liquor,PerformanceEnhancers,ProgenitorCells,ConsumerTechnology};
    /// <summary>POLICY (owner 2026-12-23): what the black markets of criminal systems stock.</summary>
    public static readonly IReadOnlySet<uint> Stocked=new HashSet<uint>(Known.Where(id=>id!=ConsumerTechnology));
    private static readonly HashSet<string> governments=new(StringComparer.Ordinal)
        {"corporate","democracy","confederacy","communism","cooperative","dictatorship","feudal","patronage","theocracy"};

    /// <summary>Whether an owner bans the good; null when the table has no rule (another good, or a government without a law: anarchy, engineer, none).</summary>
    /// <param name="allegiance">Allegiance code (<see cref="StarsystemDocumentBuilder.Code"/>); anything but the three superpowers reads as independent.</param>
    /// <param name="government">Government code (<see cref="StarsystemDocumentBuilder.Government(string)"/>).</param>
    public static bool? Bans(uint good,string allegiance,string government)
    {
        if(!Known.Contains(good)||!governments.Contains(government))return null;
        var empire=allegiance=="empire";var federation=allegiance=="federation";var alliance=allegiance=="alliance";
        return good switch
        {
            Slaves=>true,
            ImperialSlaves=>federation||alliance||!empire&&government is not ("dictatorship" or "feudal" or "patronage"),
            BasicNarcotics or CombatStabilisers=>government!="dictatorship",
            Tobacco=>(government is "corporate" or "theocracy")||federation&&government!="confederacy",
            OnionHeadGamma=>empire||federation,
            BootlegLiquor=>!empire&&(government is "democracy" or "confederacy")||federation&&government=="corporate"||(federation||alliance)&&government=="theocracy"
                ||!empire&&!federation&&!alliance&&government=="cooperative",
            Liquor=>(federation||alliance)&&government=="theocracy",
            Beer or Wine=>federation&&government=="theocracy",
            NerveAgents=>(federation||alliance)&&(government is "democracy" or "confederacy")||!empire&&!federation&&!alliance&&government=="cooperative",
            BattleWeapons=>government is not ("confederacy" or "dictatorship" or "communism"),
            PersonalWeapons or Landmines=>federation||(government is "democracy" or "confederacy" or "patronage" or "theocracy")||empire&&government=="corporate",
            ConsumerTechnology=>government=="theocracy",
            _=>false,
        };
    }
    /// <summary>Allegiance and government codes of a market's owner: its controlling faction, else the system controller; the system faction's data first.</summary>
    public static (string Allegiance,string Government) Owner(EconomyMarket market,SystemEconomy? system)
    {
        var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system?.ControllingFaction?.Name??"";
        var faction=system?.Factions.FirstOrDefault(value=>value.Name==owner)??(system?.ControllingFaction is {} controller&&controller.Name==owner?controller:null);
        var government=faction?.Government is {Length:>0} own?own:market.Government is {Length:>0} local?local:system?.Government??"";
        return (StarsystemDocumentBuilder.Code(faction?.Allegiance??""),StarsystemDocumentBuilder.Government(government));
    }
}
