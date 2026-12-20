using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>How a system is run under its controller (6.10, owner FW-D28): prosperity (multiplies W_sys), security level (0 anarchy .. 3 high), the
/// controller and since when, and the ruin record. Compact keys (edo-fw/1 list "gv").</summary>
public sealed class GovernanceRecord
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("p")]public double Prosperity{get;set;}=1;
    [JsonPropertyName("q")]public double Security{get;set;}=2;
    /// <summary>The pack's served security level when the record began (the security target is this plus the controller family's offset).</summary>
    [JsonPropertyName("b")]public double BaseSecurity{get;set;}=2;
    [JsonPropertyName("c")]public string Controller{get;set;}="";
    [JsonPropertyName("cs")]public long ControllerSince{get;set;}
    /// <summary>Tick the system became ruined (−1: not ruined); <see cref="Ruins"/> counts ruins, <see cref="RuinController"/> who ruled at the ruin.</summary>
    [JsonPropertyName("r")]public long RuinedSince{get;set;}=-1;
    [JsonPropertyName("rn")]public int Ruins{get;set;}
    [JsonPropertyName("rc")]public string RuinController{get;set;}="";
    [JsonPropertyName("lw")]public long LastWar{get;set;}=long.MinValue;
    /// <summary>Materialized: a war, a controller change or a ruin happened since the pass began. Records that are not are a pure replay of the
    /// pack (family, served security, first day) and are not written (3: the map stays sparse).</summary>
    [JsonPropertyName("m")]public bool Materialized{get;set;}
    public GovernanceRecord Copy()=>(GovernanceRecord)MemberwiseClone();
}

/// <summary>Live-state pressures a governance record produces (0..1 each); the levers that would carry them are listed in spec 6.10.</summary>
public readonly record struct StatePressure(double Boom,double Bust,double CivilUnrest,double PirateAttack,double Lockdown,double CivilLiberty,double Spawn,double BountyMix);

/// <summary>
/// Controller effects (docs/faction-wars/SPEC-2026-11-20.md 6.10, owner decision FW-D28; numbers maintainer FW-D31): the controlling faction's government
/// family pulls the system's security level and prosperity toward its own targets, slowly; war and a fresh controller unsettle it; a pirate (anarchic)
/// controller ruins a system (prosperity below 0.6), a well-run one raises it to 1.2. Pure.
/// </summary>
public static class Governance
{
    /// <summary>The security level a family pulls a system toward: pirates (anarchic) to anarchy, every other family to the system's pack level plus its offset
    /// (pack security does not depend on the controller's family: 1.5 on average for each, so absolute targets would reshape the bubble).</summary>
    public static double SecurityTarget(GovernmentFamily f,double baseLevel,FactionWarOptions o)=>f==GovernmentFamily.Anarchic?o.SecurityAnarchic:Math.Clamp(baseLevel+(f switch
    {
        GovernmentFamily.Democratic=>o.SecurityDemocratic,GovernmentFamily.Corporate=>o.SecurityCorporate,GovernmentFamily.Authoritarian=>o.SecurityAuthoritarian,_=>o.SecurityUnknown,
    }),0,3);
    public static double ProsperityTarget(GovernmentFamily f,FactionWarOptions o)=>f switch
    {
        GovernmentFamily.Democratic=>o.ProsperityDemocratic,GovernmentFamily.Corporate=>o.ProsperityCorporate,GovernmentFamily.Authoritarian=>o.ProsperityAuthoritarian,
        GovernmentFamily.Anarchic=>o.ProsperityAnarchic,_=>o.ProsperityUnknown,
    };
    /// <summary>The pack's served security text as a level (0 anarchy, 1 low, 2 medium, 3 high; unknown 2).</summary>
    public static double Level(string security)
    {
        var code=StarsystemDocumentBuilder.Code(security??"");
        return code.Contains("anarchy")||code.Contains("lawless")?0:code.Contains("low")?1:code.Contains("high")?3:2;
    }
    /// <summary>One day under <paramref name="controller"/> (family <paramref name="family"/>): security and prosperity drift; returns the ruin change (+1 ruined, −1 recovered, 0).</summary>
    public static int Day(GovernanceRecord g,string controller,GovernmentFamily family,bool atWar,long tick,FactionWarOptions o)
    {
        if(g.Controller!=controller){g.Controller=controller;g.ControllerSince=tick;g.Materialized=true;}
        if(atWar){g.LastWar=tick;g.Materialized=true;}
        var security=SecurityTarget(family,g.BaseSecurity,o);
        g.Security=Math.Clamp(g.Security+(security-g.Security)*o.SecurityRate-(atWar?o.WarSecurityLoss:0),0,3);
        var target=ProsperityTarget(family,o);
        if(tick-g.ControllerSince<o.NewControllerDays)target-=o.NewControllerPenalty;
        if(g.Security<1)target-=o.LowSecurityPenalty*(1-g.Security);
        g.Prosperity=Math.Clamp(g.Prosperity+(target-g.Prosperity)*o.ProsperityRate-(atWar?o.WarProsperityLoss:0),o.ProsperityMinimum,o.ProsperityMaximum);
        if(g.RuinedSince<0&&g.Prosperity<o.RuinBelow){g.RuinedSince=tick;g.Ruins++;g.RuinController=controller;g.Materialized=true;return 1;}
        if(g.RuinedSince>=0&&g.Prosperity>=o.RecoverAbove){g.RuinedSince=-1;return -1;}
        return 0;
    }
    /// <summary>0..1: how deep in ruin (0 at the recovery line, 1 at the ruin line and below).</summary>
    public static double Ruin(GovernanceRecord g,FactionWarOptions o)=>Math.Clamp((o.RecoverAbove-g.Prosperity)/(o.RecoverAbove-o.RuinBelow),0,1)*(g.RuinedSince>=0?1:0);
    /// <summary>The live-state pressures of a system (model output; 6.10 lists the client lever of each).</summary>
    public static StatePressure Pressure(GovernanceRecord g,GovernmentFamily family,bool atWar,long tick,FactionWarOptions o)
    {
        static double C(double v)=>Math.Clamp(v,0,1);
        var fresh=tick-g.ControllerSince<o.NewControllerDays;
        return new(
            Boom:C((g.Prosperity-1.1)/0.2),
            Bust:C((0.8-g.Prosperity)/0.3),
            CivilUnrest:C(Math.Max(1-g.Security,0)+(fresh?0.5:0)+(g.Prosperity<0.7?0.3:0)),
            PirateAttack:C(1.5-g.Security)*(family==GovernmentFamily.Anarchic?1:0.5),
            Lockdown:atWar&&family==GovernmentFamily.Authoritarian?C(g.Security/3+0.2):0,
            CivilLiberty:!atWar&&family==GovernmentFamily.Democratic?C((g.Security-1.5)/1.5):0,
            Spawn:C((3-g.Security)/3),
            BountyMix:1+C((3-g.Security)/3));
    }
}
