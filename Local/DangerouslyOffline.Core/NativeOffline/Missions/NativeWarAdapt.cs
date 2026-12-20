using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Which war redirect a family's missions can take (docs/TW-WAR-BOARDS-SPEC.md sections 16.3 and 16.4).</summary>
internal enum NativeWarRedirectKind
{
    /// <summary>The war changes nothing (its destination is a war system by design, its graph ends at the giver, or it carries no redirect text).</summary>
    None,
    /// <summary>The PassengerBulk graph: the passengers ask for a new destination (16.3).</summary>
    Passenger,
    /// <summary>The delivery graph (79966): kept, or the customer sends a new drop-off (16.4).</summary>
    Cargo,
}

/// <summary>
/// POLICY tunables of the war adaptation (docs/TW-WAR-BOARDS-SPEC.md section 16.7). Code constants except the cargo redirect share, which the owner sets
/// with <see cref="CargoVariable"/> (0..100; absent or invalid: <see cref="DefaultCargoRedirectPercent"/>, invalid logged once).
/// </summary>
internal sealed record NativeWarAdaptPolicy(int CargoRedirectPercent)
{
    internal const string CargoVariable="EDO_WAR_CARGO_REDIRECT";
    internal const int DefaultCargoRedirectPercent=25;
    /// <summary>Stations kept per offer for a redirect.</summary>
    internal const int FallbackStations=3;
    /// <summary>Expiry added by a redirect (the captured inbox's target time is the expiry + 1800 s).</summary>
    internal const long RedirectExtraSeconds=1800;
    /// <summary>The redirect bonus on top of the option's credits at turn-in (the passenger redirect bonus, 14.5 % of option 1).</summary>
    internal const double RedirectBonusShare=0.145;
    internal static NativeWarAdaptPolicy Default{get;}=new(DefaultCargoRedirectPercent);
    private static readonly Lazy<NativeWarAdaptPolicy> environment=new(()=>FromValue(Environment.GetEnvironmentVariable(CargoVariable)));
    internal static NativeWarAdaptPolicy FromEnvironment()=>environment.Value;
    internal static NativeWarAdaptPolicy FromValue(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return Default;
        if(int.TryParse(value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var percent)&&percent is >=0 and <=100)
        {
            if(percent!=DefaultCargoRedirectPercent)OfflineDiagnostics.Current?.Write("info","missions","war.cargo-redirect","The share of war-hit deliveries whose customer sends a new drop-off is set.",
                new Dictionary<string,string?>{["percent"]=percent.ToString(CultureInfo.InvariantCulture)});
            return new(percent);
        }
        OfflineDiagnostics.Current?.Write("warning","missions","war.cargo-redirect.invalid","EDO_WAR_CARGO_REDIRECT is not a whole number 0..100; the default share applies.",
            new Dictionary<string,string?>{["default"]=DefaultCargoRedirectPercent.ToString(CultureInfo.InvariantCulture)});
        return Default;
    }
    /// <summary>The chance that a crime in a war system of that phase is recorded (section 16.5).</summary>
    internal static double Detection(NativeThargoidWarPhase phase)=>phase switch{NativeThargoidWarPhase.Alert=>0.6,NativeThargoidWarPhase.Invasion=>0.35,_=>0.2};
    /// <summary>The credits factor of a raid offer given in or targeting a war system of that phase (section 16.5).</summary>
    internal static double RaidRewardFactor(NativeThargoidWarPhase phase)=>phase switch{NativeThargoidWarPhase.Alert=>1.25,NativeThargoidWarPhase.Invasion=>1.5,_=>1.75};
}

/// <summary>
/// A station a war redirect may switch to (docs/TW-WAR-BOARDS-SPEC.md 16.3): one of the board's destination pool, nearest to the offer's destination first,
/// stored with the offer when it is placed while a war list or the escalation exists. Its war state is checked again at the redirect.
/// </summary>
public sealed class NativeMissionFallback
{
    public ulong Market{get;set;}
    public string MarketName{get;set;}="";
    public double DistanceLs{get;set;}
    public ulong System{get;set;}
    public string SystemName{get;set;}="";
    /// <summary>Light years from the giver's system (the offer's own DistanceLy rule).</summary>
    public double DistanceLy{get;set;}
    public ulong Faction{get;set;}
    public string FactionName{get;set;}="";
    public ulong Superpower{get;set;}
    public NativeMissionDestinationKind Kind{get;set;}
    public bool Surface{get;set;}
    public string State{get;set;}="";
}

/// <summary>A mission's war decision (once per mission): the outcome, when, in which phase, the original destination and the bonus a redirect pays.</summary>
public sealed class NativeWarRedirect
{
    internal const string Redirected="redirected",Kept="kept",NoStation="no-station",NoInbox="no-inbox";
    public string Outcome{get;set;}="";
    public string Phase{get;set;}="";
    public long Decided{get;set;}
    public ulong FromMarket{get;set;}
    public string FromMarketName{get;set;}="";
    public ulong FromSystem{get;set;}
    public string FromSystemName{get;set;}="";
    /// <summary>Credits added to the turn-in (only for <see cref="Redirected"/>).</summary>
    public long Bonus{get;set;}
}

/// <summary>
/// The war adapts missions, never cancels them (owner rules 2026-11-18, docs/TW-WAR-BOARDS-SPEC.md section 16): the fallback stations of an offer, the
/// passenger and cargo redirects of an accepted mission, the redirect bonus and the raid reward factor. Pure over the mission and the war list.
/// </summary>
internal static class NativeWarAdapt
{
    /// <summary>The mission state of a war redirect: the family's redirect objectives under their own keys (no family uses 90 otherwise; tests pin it).</summary>
    internal const uint RedirectedState=90;
    /// <summary>The objective index and transition of the cargo redirect's inbox (the delivery graph uses indexes 11..21 and transitions 0..6).</summary>
    internal const ushort CargoInboxIndex=22;
    internal const uint CargoInboxTransition=7;
    internal const int MaximumName=128;

    /// <summary>EVIDENCE (client build 334925 localisation, EN and RU, checked 2026-11-18): the templates that carry
    /// <c>&lt;template&gt;_NewDestinationInbox_001</c> and its <c>_Title</c> (lowercase). A family's offer is redirected only under one of them.</summary>
    internal static readonly IReadOnlySet<string> InboxTemplates=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "mission_delivery","mission_delivery_agriculture","mission_delivery_boom","mission_delivery_civilunrest","mission_delivery_civilwar","mission_delivery_confederacy",
        "mission_delivery_cooperative","mission_delivery_democracy","mission_delivery_famine","mission_delivery_founder","mission_delivery_investment","mission_delivery_outbreak",
        "mission_delivery_rankemp","mission_delivery_rankfed","mission_delivery_retreat","mission_delivery_scoop","mission_delivery_scoop_boom","mission_delivery_scoop_bust",
        "mission_delivery_scoop_civilunrest","mission_delivery_scoop_civilwar","mission_delivery_scoop_communist","mission_delivery_scoop_famine","mission_delivery_scoop_lockdown",
        "mission_delivery_scoop_outbreak","mission_delivery_scoop_refinery","mission_delivery_scoop_war","mission_delivery_war","mission_deliverywing","mission_deliverywing_agriculture",
        "mission_deliverywing_boom","mission_deliverywing_civilunrest","mission_deliverywing_civilwar","mission_deliverywing_confederacy","mission_deliverywing_cooperative",
        "mission_deliverywing_democracy","mission_deliverywing_famine","mission_deliverywing_outbreak","mission_deliverywing_war","mission_passengerbulk",
        "mission_passengerbulk_aidworker_arriving","mission_passengerbulk_aidworker_leaving","mission_passengerbulk_business_arriving","mission_passengerbulk_business_leaving",
        "mission_passengerbulk_celebrity_arriving","mission_passengerbulk_celebrity_leaving","mission_passengerbulk_evacuation","mission_passengerbulk_evacuation_politician_leaving",
        "mission_passengerbulk_evacuation_prisonerofwar_leaving","mission_passengerbulk_evacuation_refugee_leaving","mission_passengerbulk_evacuation_tourist_leaving",
        "mission_passengerbulk_medical_arriving","mission_passengerbulk_politician_arriving","mission_passengerbulk_polprisoner_arriving","mission_passengerbulk_polprisoner_leaving",
        "mission_passengerbulk_prisonerofwar_leaving","mission_passengerbulk_protestor_arriving","mission_passengerbulk_rebel_arriving","mission_passengerbulk_rebel_leaving",
        "mission_passengerbulk_refugee_leaving","mission_passengerbulk_scientist_arriving","mission_passengerbulk_security_arriving","mission_passengerbulk_soldier_arriving",
        "mission_passengervip","mission_passengervip_celebrity_boom","mission_passengervip_celebrity_election","mission_passengervip_ceo_boom","mission_passengervip_ceo_bust",
        "mission_passengervip_ceo_expansion","mission_passengervip_criminal_boom","mission_passengervip_criminal_bust","mission_passengervip_criminal_civilunrest",
        "mission_passengervip_criminal_civilwar","mission_passengervip_criminal_famine","mission_passengervip_criminal_outbreak","mission_passengervip_doctor_bust",
        "mission_passengervip_doctor_civilunrest","mission_passengervip_doctor_civilwar","mission_passengervip_doctor_famine","mission_passengervip_doctor_outbreak",
        "mission_passengervip_doctor_war","mission_passengervip_explorer_expansion","mission_passengervip_general_bust","mission_passengervip_general_civilwar",
        "mission_passengervip_general_war","mission_passengervip_headofstate_bust","mission_passengervip_headofstate_civilunrest","mission_passengervip_headofstate_civilwar",
        "mission_passengervip_headofstate_election","mission_passengervip_headofstate_famine","mission_passengervip_headofstate_outbreak","mission_passengervip_headofstate_war",
        "mission_passengervip_politician_election","mission_passengervip_scientist_civilwar","mission_passengervip_scientist_famine","mission_passengervip_scientist_outbreak",
        "mission_passengervip_scientist_war","mission_passengervip_terrorist_civilunrest","mission_passengervip_terrorist_civilwar","mission_passengervip_terrorist_outbreak",
        "mission_passengervip_terrorist_war","mission_passengervip_tourist_boom","mission_passengervip_tourist_election","mission_passengervip_tourist_expansion",
        "mission_passengervip_whistleblower_civilunrest","mission_passengervip_whistleblower_election","mission_tw_refugeebulk","mission_tw_refugeevip",
    };

    /// <summary>The war phase of a system for these rules (16.0): Alert, Invasion or Controlled of the effective war list (file and escalation fronts), by id64 or
    /// name; never Recovery; the <c>here:</c> form names no system.</summary>
    internal static NativeThargoidWarPhase? Phase(NativeThargoidWar? war,ulong system,string systemName)=>
        war is {Configured:true}&&war.Listed(system,systemName) is {Phase:not NativeThargoidWarPhase.Recovery} listed?listed.Phase:null;
    /// <summary>Whether offers placed now carry fallback stations: a war list or the escalation exists (a front can reach a destination later).</summary>
    internal static bool Armed(NativeThargoidWar? war)=>war is not null&&(war.Systems.Count>0||war.Escalating);
    /// <summary>The redirect a mission of this family and offer can take: the family's kind, and the template's inbox text must exist.</summary>
    /// <remarks>An event director offer (<see cref="NativeMissionOffer.Event"/>) is never redirected: its hand-in relieves that event's system
    /// (NativeDirectorMissions.HandedIn).</remarks>
    internal static NativeWarRedirectKind KindOf(NativeMissionFamily family,NativeMissionOffer offer)=>
        family.WarRedirect!=NativeWarRedirectKind.None&&offer.Event is null&&InboxTemplates.Contains(family.TemplateFor(offer))?family.WarRedirect:NativeWarRedirectKind.None;

    // ---------------------------------------------------------------- placement (no draw)
    /// <summary>
    /// Section 16.3: stores up to <see cref="NativeWarAdaptPolicy.FallbackStations"/> stations of the board's destination pool on an offer of a redirectable
    /// family: never the giver station or a station of the destination's system, only stations the family could target
    /// (<see cref="NativeMissionFamily.WarFallbackCandidate"/>), with a largest pad at least the destination's. Order: the offer's own alternative destination
    /// first when it qualifies and is outside the war now (the client's inbox text names it through the altDestination variables it got at accept), then the
    /// stations outside the war now, then the others, each nearest to the destination first (pack coordinates). On a war-zone board
    /// (<paramref name="warBoard"/>: the giver in or near a war system, docs/TW-WAR-BOARDS-SPEC.md section 3) the first fallback also becomes the offer's
    /// alternative destination; a board far from the war keeps its offer bytes (only the stored fallback list is added). Nothing without a war list or the
    /// escalation (<see cref="Armed"/>). No draw.
    /// </summary>
    internal static void Prepare(NativeMissionFamily family,NativeMissionOffer offer,NativeMissionContext context,IReadOnlyList<NativeMissionDestination> pool,Func<ulong,SystemEconomy?> systems,
        bool warBoard)
    {
        var war=context.War;
        if(!Armed(war)||KindOf(family,offer)==NativeWarRedirectKind.None||offer.DestinationMarket==0)return;
        var pad=pool.FirstOrDefault(value=>value.Market==offer.DestinationMarket)?.Pad??0;
        // The family's own destination pool (calm stations for an evacuation, the medical ranker for a medical one): a fallback is a station it could target.
        pool=family.WarFallbackPool(context with{Destinations=pool},pool);
        // A passenger fallback is a station the offer's passengers may travel to (docs/MISSION-LOGIC-SPEC.md section 17), so the war-zone board's alternative
        // destination below never becomes one they may not enter.
        var group=family is NativePassengerFamily passengers?NativePassengerDestinationPolicy.GroupOf(offer.PassengerType,passengers.Evacuates):(NativePassengerGroup?)null;
        var at=systems(offer.DestinationSystem)?.Coords;
        double Distance(NativeMissionDestination value)=>at is {} p&&systems(value.System)?.Coords is {} q
            ?Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y)+(p.Z-q.Z)*(p.Z-q.Z)):double.MaxValue;
        var chosen=pool.Where(value=>value.Market!=offer.GiverMarket&&value.Market!=offer.DestinationMarket
                &&(value.System&FactionIdentity.SystemMask)!=(offer.DestinationSystem&FactionIdentity.SystemMask)
                &&value.MarketName.Length is >0 and <=MaximumName&&value.SystemName.Length is >0 and <=MaximumName&&value.Faction.Name.Length is >0 and <=MaximumName
                &&value.Pad>=Math.Max(pad,family.LandsAtDestination?NativeMissionPads.Medium:NativeMissionPads.None)
                // A landing hand-in needs a mission board (NativeMissionHandIn): the fallback pool is the unscoped board pool on the normal passes.
                &&(!family.LandsAtDestination||value.MissionBoard)&&family.WarFallbackCandidate(offer,value)
                &&(group is not {} travellers||NativePassengerDestinationPolicy.Allows(context,travellers,value)))
            .GroupBy(value=>value.Market).Select(group=>group.First())
            .Select(value=>(Value:value,Distance:Distance(value),War:Phase(war,value.System,value.SystemName) is not null))
            .OrderBy(value=>value.War||value.Value.Market!=offer.AltMarket).ThenBy(value=>value.War).ThenBy(value=>value.Distance).ThenBy(value=>value.Value.Market)
            .Take(NativeWarAdaptPolicy.FallbackStations).Select(value=>value.Value).ToList();
        if(chosen.Count==0)return;
        offer.WarFallbacks=chosen.Select(value=>new NativeMissionFallback
        {
            Market=value.Market,MarketName=value.MarketName,DistanceLs=value.DistanceLs,System=value.System,SystemName=value.SystemName,DistanceLy=value.DistanceLy,
            Faction=value.Faction.Id,FactionName=value.Faction.Name,Superpower=value.Faction.Superpower,Kind=value.Kind,Surface=value.Surface,State=value.State,
        }).ToList();
        if(!warBoard)return;
        var first=offer.WarFallbacks[0];
        offer.AltMarket=first.Market;offer.AltMarketName=first.MarketName;offer.AltDistance=first.DistanceLs;offer.AltSystem=first.System;offer.AltSystemName=first.SystemName;
        offer.AlternateDestinationKind=first.Kind;
    }
    /// <summary>Private bounds of a stored fallback list (null: none).</summary>
    internal static bool ValidFallbacks(List<NativeMissionFallback>? fallbacks)=>fallbacks is null||fallbacks.Count<=NativeWarAdaptPolicy.FallbackStations
        &&fallbacks.All(value=>value is not null&&value.Market!=0&&value.System!=0&&value.MarketName is {Length:>0 and <=MaximumName}&&value.SystemName is {Length:>0 and <=MaximumName}
            &&value.FactionName is {Length:<=MaximumName}&&value.State is {Length:<=MaximumName}&&double.IsFinite(value.DistanceLs)&&double.IsFinite(value.DistanceLy));
    internal static bool ValidRedirect(NativeWarRedirect? redirect)=>redirect is null||redirect.Outcome is {Length:>0 and <=32}&&redirect.Phase is {Length:<=32}
        &&redirect.FromMarketName is {Length:<=MaximumName}&&redirect.FromSystemName is {Length:<=MaximumName}&&redirect.Bonus>=0;

    // ---------------------------------------------------------------- an accepted mission (progress RPC85, inside the store transaction)
    /// <summary>
    /// After a progress transition of an accepted mission (NativeMissionServices.Transition): decides, once per mission, what the war changes when its
    /// destination is a war system (16.3, 16.4). Passengers in state 0 or 5 are redirected to the first fallback station outside every war system; a
    /// delivery in state 0 is redirected with <see cref="NativeWarAdaptPolicy.CargoRedirectPercent"/> (a deterministic draw from the mission secret), else kept;
    /// a delivery already partly delivered is kept. No safe station: kept. Never a failure, an abandon or a penalty. Returns true when the mission changed
    /// state. Logs <c>missions/war.redirect</c>.
    /// </summary>
    internal static bool AfterProgress(NativeThargoidWar? war,NativeMission mission,NativeMissionFamily family,NativeMissionObjectiveSpec spec,
        IReadOnlyList<DangerouslyOffline.NativeFormat.Replication.EdServerMissionContextEntry> context,long now,NativeWarAdaptPolicy policy)
    {
        if(mission.WarRedirect is not null)
        {
            // The client's answer to the redirect mail (never captured): no effect, its context logged so an owner run shows the form.
            if(mission.State==RedirectedState&&spec.State==RedirectedState&&spec.Class==NativePassengerFamily.Inbox)
                OfflineDiagnostics.Current?.Write("info","missions","war.redirect.inbox","The commander answered the war redirect mail (no effect).",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,
                        ["context"]=string.Join(";",context.Take(16).Select(entry=>$"{entry.Key}={(entry.TypeHash==DangerouslyOffline.NativeFormat.Replication.EdServerMissionContextEntry.StringType?entry.Text.ToString():entry.Number.ToString(CultureInfo.InvariantCulture))}"))});
            return false;
        }
        var kind=family.WarRedirect;
        if(kind==NativeWarRedirectKind.None)return false;
        if(kind==NativeWarRedirectKind.Passenger&&mission.State is not (0 or NativePassengerFamily.Redirected))return false;
        if(kind==NativeWarRedirectKind.Cargo&&mission.State!=0)return false;
        var offer=mission.Offer;
        if(Phase(war,offer.DestinationSystem,offer.DestinationSystemName) is not {} phase)return false;
        // The passenger destination rules (docs/MISSION-LOGIC-SPEC.md section 17): relief and armed staff bound into an Alert or Invasion system on purpose are not
        // redirected (no decision is recorded, so a later Controlled phase still redirects them); the others only to a fallback their group may enter.
        var group=family is NativePassengerFamily passengers?NativePassengerDestinationPolicy.GroupOf(offer.PassengerType,passengers.Evacuates):(NativePassengerGroup?)null;
        if(kind==NativeWarRedirectKind.Passenger&&group is {} staying&&NativePassengerDestinationPolicy.StaysInTheWar(staying,phase))return false;
        var record=new NativeWarRedirect{Phase=phase.ToString(),Decided=now,FromMarket=offer.DestinationMarket,FromMarketName=offer.DestinationMarketName,
            FromSystem=offer.DestinationSystem,FromSystemName=offer.DestinationSystemName};
        mission.WarRedirect=record;
        if(KindOf(family,offer)==NativeWarRedirectKind.None)return Decide(mission,record,NativeWarRedirect.NoInbox,null);
        if(kind==NativeWarRedirectKind.Cargo&&(mission.Delivered>0||!CargoRedirects(mission,policy)))return Decide(mission,record,NativeWarRedirect.Kept,null);
        if(offer.WarFallbacks?.FirstOrDefault(value=>Phase(war,value.System,value.SystemName) is null
                &&(group is not {} travellers||NativePassengerDestinationPolicy.AllowsFallback(war,travellers,value,offer.GiverSystem))) is not {} target)
            return Decide(mission,record,NativeWarRedirect.NoStation,null);
        var bonus=offer.RedirectBonus>0?offer.RedirectBonus:NativeWarAdaptPolicy.RedirectBonusShare*(offer.Options.Count>0?offer.Options[0].Credits:offer.BaseReward);
        record.Bonus=(long)Math.Clamp(Math.Round(bonus),0,NativeMissionServices.MaximumRedirectBonus);
        offer.DestinationMarket=target.Market;offer.DestinationMarketName=target.MarketName;offer.DestinationDistance=target.DistanceLs;
        offer.DestinationSystem=target.System;offer.DestinationSystemName=target.SystemName;offer.DistanceLy=target.DistanceLy;
        offer.DestinationFaction=target.Faction;offer.DestinationFactionName=target.FactionName;offer.DestinationSuperpower=target.Superpower;
        offer.DestinationKind=target.Kind;offer.PortForm=target.Surface;offer.DestinationState=target.State;
        offer.AltMarket=target.Market;offer.AltMarketName=target.MarketName;offer.AltDistance=target.DistanceLs;offer.AltSystem=target.System;offer.AltSystemName=target.SystemName;
        offer.AlternateDestinationKind=target.Kind;
        offer.Expiry=checked(offer.Expiry+NativeWarAdaptPolicy.RedirectExtraSeconds);
        mission.State=RedirectedState;
        return Decide(mission,record,NativeWarRedirect.Redirected,target);
    }
    private static bool Decide(NativeMission mission,NativeWarRedirect record,string outcome,NativeMissionFallback? target)
    {
        record.Outcome=outcome;
        OfflineDiagnostics.Current?.Write("info","missions","war.redirect","The war reached an accepted mission's destination (docs/TW-WAR-BOARDS-SPEC.md section 16).",
            new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=mission.Offer.Family,["outcome"]=outcome,
                ["phase"]=record.Phase,["from"]=$"{record.FromMarketName} ({record.FromSystemName})",["to"]=target is null?null:$"{target.MarketName} ({target.SystemName})",
                ["bonus"]=record.Bonus.ToString(CultureInfo.InvariantCulture)});
        return outcome==NativeWarRedirect.Redirected;
    }
    /// <summary>The deterministic cargo draw: HMAC-SHA256(mission secret, "war-cargo") mod 100 below the share.</summary>
    internal static bool CargoRedirects(NativeMission mission,NativeWarAdaptPolicy policy)
    {
        if(policy.CargoRedirectPercent<=0)return false;
        if(policy.CargoRedirectPercent>=100)return true;
        byte[] key;
        try{key=Convert.FromHexString(mission.Secret);}catch(FormatException){key=Encoding.UTF8.GetBytes(mission.Secret);}
        var hash=HMACSHA256.HashData(key,Encoding.UTF8.GetBytes("war-cargo"));
        return BitConverter.ToUInt32(hash)%100<(uint)policy.CargoRedirectPercent;
    }
    /// <summary>The credits a redirect adds to the turn-in (0 for every other mission).</summary>
    internal static long Bonus(NativeMission mission)=>mission.WarRedirect is {Outcome:NativeWarRedirect.Redirected,Bonus:>0} redirect?redirect.Bonus:0;

    // ---------------------------------------------------------------- rule 4: crime and raids (section 16.5)
    /// <summary>Whether a crime committed in a war system of <paramref name="phase"/> is recorded: SHA-256("war-crime|" + crime uid) against
    /// <see cref="NativeWarAdaptPolicy.Detection"/>, so a retransmitted crime gets the same answer.</summary>
    internal static bool Detected(string uid,NativeThargoidWarPhase phase)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes("war-crime|"+uid));
        return BitConverter.ToUInt32(hash)%10_000<(uint)Math.Round(NativeWarAdaptPolicy.Detection(phase)*10_000);
    }
    /// <summary>The raid families (section 16.5): settlement theft (heist, data download, illegal salvage on foot and the ship's illegal salvage) and
    /// destruction (on-foot massacres, onslaughts, sabotage, settlement assassinations); never a Thargoid-war family.</summary>
    internal static bool Raid(NativeMissionFamily family)=>!NativeThargoidWarFamilies.Member(family)
        &&(family is NativeSalvageIllegalFamily||RaidPrefixes.Any(prefix=>family.Key.StartsWith(prefix,StringComparison.Ordinal)));
    private static readonly string[] RaidPrefixes=["OnFootHeist","OnFootHackDownload","OnFootSalvageIllegal","OnFootSabotage","OnFootMassacre","OnFootOnslaught","OnFootAssassination"];
    /// <summary>Section 16.5: a raid offer given in a war system or targeting one pays its credits (every option and #reward) × the higher phase factor
    /// (<see cref="NativeWarAdaptPolicy.RaidRewardFactor"/>). Applied once when the offer is placed; no draw. Returns the factor (1: unchanged).</summary>
    internal static double RaidReward(NativeMissionFamily family,NativeMissionOffer offer,NativeThargoidWar? war,ulong giverSystem,string giverSystemName)
    {
        if(!Raid(family)||war is not {Configured:true})return 1;
        var factor=new[]{Phase(war,giverSystem,giverSystemName),offer.DestinationSystem==0?null:Phase(war,offer.DestinationSystem,offer.DestinationSystemName)}
            .Where(phase=>phase is not null).Select(phase=>NativeWarAdaptPolicy.RaidRewardFactor(phase!.Value)).DefaultIfEmpty(1).Max();
        if(factor<=1)return 1;
        foreach(var option in offer.Options)if(option.Credits>0)option.Credits=Math.Round(option.Credits*factor);
        if(offer.BaseReward>0)offer.BaseReward=Math.Round(offer.BaseReward*factor);
        return factor;
    }
}
