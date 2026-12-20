using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// One Pilots' Federation / navy ladder: its highest index and the points needed to leave each index (Spans[r] = points from r to r+1).
/// Points are the ladder's own unit: credits (trade, explore, exobiologist), experience (combat, soldier) or plain rank fractions (navies,
/// CQC: span 1). Testing_tools/living-world/backend/RANKS.md lists every default and its evidence class.
/// </summary>
internal sealed record NativeRankLadder(string Name,int Maximum,IReadOnlyList<double> Spans)
{
    /// <summary>The span of index <paramref name="rank"/>; a missing or non-positive entry counts as 1 (never a division by zero).</summary>
    internal double Span(int rank)=>Spans.Count==0?1:Spans[Math.Clamp(rank,0,Spans.Count-1)] is var span&&double.IsFinite(span)&&span>0?span:1;
}

/// <summary>A mission reward tier: offers whose credit value is at least <see cref="MinimumCredits"/> scale the mission gain by <see cref="Scale"/>.</summary>
internal sealed record NativeRankMissionTier(long MinimumCredits,double Scale);

/// <summary>
/// Server-level rank progression policy (POLICY, owner decision 2026-10-31: "every successful mission gives progress; tuning is ours").
/// Absent EDO_RANK_POLICY = <see cref="Default"/>; "off"/"0"/"false" = <see cref="Disabled"/>; otherwise the path of an
/// edo-rank-policy/1 JSON file whose members override the defaults one by one. An unreadable or invalid file is logged and the defaults
/// apply (a policy file never stops the server). Testing_tools/living-world/backend/RANKS.md documents the schema.
/// </summary>
internal sealed record NativeRankPolicy
{
    internal const string Variable="EDO_RANK_POLICY",Format="edo-rank-policy/1";
    internal const int MaximumPolicyBytes=64*1024,MaximumTiers=16,MaximumFamilies=64;
    /// <summary>Upper bound of any stored rank index; equals the profile-import bound (NativeProfileImport.Parse).</summary>
    internal const int AbsoluteMaximumRank=20;
    internal const string AnyFamily="*";

    public bool Enabled{get;init;}=true;
    public IReadOnlyDictionary<string,NativeRankLadder> Ladders{get;init;}=DefaultLadders;
    /// <summary>Gain of one successful mission, as a fraction of the current rank's span, before the tier scale.</summary>
    public double MissionFraction{get;init;}=0.05;
    public IReadOnlyList<NativeRankMissionTier> MissionTiers{get;init;}=DefaultTiers;
    /// <summary>Family key → the ladders its turn-in advances; <see cref="AnyFamily"/> covers every family not listed.</summary>
    public IReadOnlyDictionary<string,string[]> MissionLadders{get;init;}=DefaultMissionLadders;
    /// <summary>Navy gain of a 3 REP mission for a Federation- or Empire-aligned giver, as a fraction of the current navy rank.</summary>
    public double NavyMissionFraction{get;init;}=0.05;
    /// <summary>The lowest standing of an aligned giver that offers a navy promotion (owner 2026-12-20: default -100, no requirement).</summary>
    public double NavyMinimumGiverReputation{get;init;}=-100;
    /// <summary>Kill experience (npc/kill): combat for every kill, soldier for on-foot (humanoid) kills.</summary>
    public bool KillExperience{get;init;}=true;
    /// <summary>Points per credit of commodity sale profit (trade), Universal Cartographics sale value (explore) and organic data sale value (exobiologist).</summary>
    public double TradeProfitScale{get;init;}=1;
    public double ExplorationSaleScale{get;init;}=1;
    public double OrganicSaleScale{get;init;}=1;

    /// <summary>Hard caps per ladder (pilot ladders Elite V = 13, CQC Elite = 8, navies King/Admiral = 14; research note section 3.1).</summary>
    internal static readonly IReadOnlyDictionary<string,int> HardMaximum=new Dictionary<string,int>(StringComparer.Ordinal)
        {["combat"]=13,["trade"]=13,["explore"]=13,["soldier"]=13,["exobiologist"]=13,["cqc"]=8,["federation"]=14,["empire"]=14};
    internal static readonly string[] Navies=["federation","empire"];

    private static readonly IReadOnlyDictionary<string,NativeRankLadder> DefaultLadders=new Dictionary<string,NativeRankLadder>(StringComparer.Ordinal)
    {
        // Combat experience to the next rank. 25 (Harmless, "25 Harmless kills") and 2,225 (Deadly) are SOURCED (wiki); 350 (Competent) is
        // INFERRED from official captures (one same-or-lower-rank kill = 1/350 of combat rank 3); the rest and Elite I..V are POLICY.
        ["combat"]=new("combat",13,[25,75,175,350,700,1250,1750,2225,3000,3000,3000,3000,3000]),
        // Trade profit credits (wiki cumulative thresholds, labelled "estimated" there; Elite I..V approximate): SOURCED/ESTIMATED.
        ["trade"]=new("trade",13,[5_000,95_000,700_000,2_900_000,26_300_000,110_000_000,250_000_000,610_000_000,1e9,1e9,1e9,1e9,1e9]),
        // Universal Cartographics sale credits (wiki cumulative thresholds): SOURCED/ESTIMATED.
        ["explore"]=new("explore",13,[40_000,230_000,870_000,3_060_000,5_800_000,25_000_000,81_000_000,204_000_000,320_000_000,305_000_000,310_400_000,314_600_000,314_000_000]),
        // Soldier (mercenary) experience. 50 (Defenceless) is INFERRED from official captures (a rank-0 on-foot kill = 1/50, a rank-1 kill = 1.25/50);
        // the rest is POLICY (twice the combat spans).
        ["soldier"]=new("soldier",13,[50,150,350,700,1400,2500,3500,4450,6000,6000,6000,6000,6000]),
        // Organic data sale credits (wiki, post-Update 14; ESTIMATED). Fed by organic/trade/sell (NativeOrganicServices).
        ["exobiologist"]=new("exobiologist",13,[22_500_000,60_975_000,127_085_000,322_240_000,611_200_000,1_118_600_000,1_733_400_000,4_429_000_000,
            4_544_000_000,4_456_000_000,4_500_000_000,4_395_000_000,4_233_600_000]),
        // Navies and CQC: plain fractions (no point unit is documented). No source feeds CQC.
        ["federation"]=new("federation",14,[1]),["empire"]=new("empire",14,[1]),["cqc"]=new("cqc",8,[1]),
    };
    private static readonly IReadOnlyList<NativeRankMissionTier> DefaultTiers=[new(0,0.5),new(50_000,1),new(250_000,1.5),new(1_000_000,2)];
    private static readonly IReadOnlyDictionary<string,string[]> DefaultMissionLadders=new Dictionary<string,string[]>(StringComparer.Ordinal)
    {
        // Research note 3.3: combat missions → combat; hauling, courier, bulk passengers, salvage → trade; planetary scans → explore.
        ["Assassinate"]=["combat"],["Massacre"]=["combat"],["Courier"]=["trade"],["Delivery"]=["trade"],["Passengers"]=["trade"],
        ["Salvage"]=["trade"],["AltruismCredits"]=["trade"],["PlanetaryScan"]=["explore"],["Sightseeing"]=["explore"],["SightseeingConflict"]=["explore"],["LongDistanceExpedition"]=["explore"],
        // On-foot missions are mercenary work (research note 3.3); OnFootMassacre is the on-foot family of branch development
        ["OnFootMassacre"]=["soldier"],[AnyFamily]=["trade"],
        // POLICY: the on-foot settlement families (NativeOnFootSettlementFamily) are on-foot work too.
        ["OnFootAssassination"]=["soldier"],["OnFootDefence"]=["soldier"],["OnFootCollect"]=["soldier"],["OnFootHeist"]=["soldier"],
        ["OnFootHackDownload"]=["soldier"],["OnFootHackUpload"]=["soldier"],["OnFootSabotage"]=["soldier"],["OnFootSalvage"]=["soldier"],["OnFootSalvageAbandoned"]=["soldier"],
        // POLICY (2026-11-07): the later combat analogy families follow their base family instead of the trade fallback.
        ["MassacreSkimmer"]=["combat"],["MassacreSolo"]=["combat"],["NavyMassacre"]=["combat"],["NavyAssassinate"]=["combat"],["MassacreIllegal"]=["combat"],["MassacreIllegalBLOPS"]=["combat"],
        ["AssassinateIllegal"]=["combat"],["AssassinationWing"]=["combat"],
        // Megaship families (NativeMegashipFamily): DisableMegaship offers carry the combat-rank param (type 13, EVIDENCE 3/3); HackMegaship offers carry
        // none (EVIDENCE 3/3), INFERRED combat from the planetary hack templates 80120/80121/80123, whose offers carry the combat-rank param.
        ["DisableMegaship"]=["combat"],["HackMegaship"]=["combat"],
        // War massacre (NativeMassacreConflictFamily): ship kills in a conflict zone with the combat-rank param (type 13, EVIDENCE 78/78 offers).
        ["MassacreConflict"]=["combat"],["MassacreConflictWing"]=["combat"],
        // POLICY (as the megaship rule): planetary rescue offers carry the combat-rank param (type 13, EVIDENCE 22/22), so its turn-ins count as combat.
        ["RescuePlanet"]=["combat"],
        // POLICY (docs/TW-MISSIONS-SPEC.md 4.6): Thargoid-war supply, evacuation, rescue and aid delivery work is trade work (the client has no AX ladder to show).
        ["TWPassengerEvacuation"]=["trade"],["TWCollect"]=["trade"],["TWCollectWing"]=["trade"],["TWRescue"]=["trade"],["TWDelivery"]=["trade"],["TWRefugeeVIP"]=["trade"],["TWReinforcements"]=["trade"],
        // POLICY (docs/TW-MISSIONS-SPEC.md 4.6): interceptor kills count as combat (the client has no AX ladder).
        ["TWMassacre"]=["combat"],
        ["OnFootMassacreIllegal"]=["soldier"],["OnFootOnslaught"]=["soldier"],["OnFootOnslaughtIllegal"]=["soldier"],["OnFootDefenceCanister"]=["soldier"],
        ["OnFootHeistNCD"]=["soldier"],["OnFootHeistOvert"]=["soldier"],["OnFootHackDownloadOffline"]=["soldier"],["OnFootHackDownloadOvert"]=["soldier"],
        ["OnFootHackUploadOvert"]=["soldier"],["OnFootSabotageCovert"]=["soldier"],["OnFootSalvageIllegal"]=["soldier"],["OnFootSalvageIllegalAbandoned"]=["soldier"],
        ["OnFootSmuggleContact"]=["soldier"],["OnFootDeliveryContact"]=["soldier"],
        // POLICY: the station-to-station delivery is concourse work like the delivery contact (the on-foot ladder).
        ["OnFootStationDelivery"]=["soldier"],
        ["OnFootAssassinationCovert"]=["soldier"],["OnFootAssassinationHard"]=["soldier"],["OnFootAssassinationIllegal"]=["soldier"],
        ["OnFootAssassinationIllegalCovert"]=["soldier"],["OnFootAssassinationIllegalHard"]=["soldier"],["OnFootAssassinationIllegalNCD"]=["soldier"],
        // POLICY (2026-11-07): the pass-19 name variants (NativeStateVariantFamilies.cs) follow their analogue; the offline-settlement onslaught is on-foot work.
        ["CourierService"]=["trade"],["CourierDemocracy"]=["trade"],["CourierElections"]=["trade"],["MassacreIllegalState"]=["combat"],["AssassinateIllegalState"]=["combat"],["OnFootOnslaughtOffline"]=["soldier"],
        // POLICY (docs/MISSION-REGISTRY.md first batch): trade work counts as trade; salvage as trade (as Salvage); the rescues as combat (their offers carry the combat-rank param); the massacre as combat.
        ["CourierCrisis"]=["trade"],["DeliveryCrisis"]=["trade"],["CollectCrisis"]=["trade"],["SmuggleCrisis"]=["trade"],["MassacreCrisis"]=["combat"],["SalvageCrisis"]=["trade"],["RescueCrisis"]=["combat"],
        ["EvacuationIllegalExtraction"]=["combat"],["EvacuationWounded"]=["trade"],["EvacuationNames"]=["trade"],["EvacuationMedical"]=["trade"],["EvacuationWoundedRefugee"]=["trade"],["PassengerVIPCrisis"]=["trade"],
        ["EvacuationIllegal"]=["trade"],["EvacuationIllegalReturn"]=["trade"],
        // POLICY (docs/MISSION-REGISTRY.md second batch, the same split as the first): trade and passenger work as trade, assassinations as combat, the lost cargo as trade (as Salvage), scans as exploration (as PlanetaryScan).
        ["PowerCourier"]=["trade"],["PowerDelivery"]=["trade"],["CourierFleet"]=["trade"],["DeliveryFleet"]=["trade"],["CollectFleet"]=["trade"],["CourierBlockade"]=["trade"],["DeliveryLostCargo"]=["trade"],["SmuggleCovert"]=["trade"],["AssassinateCovert"]=["combat"],["AssassinateLegalState"]=["combat"],
        ["AltruismState"]=["trade"],["AltruismCreditsState"]=["trade"],["MiningState"]=["trade"],["PassengerGroupsLeaving"]=["trade"],["PassengerMedicsArriving"]=["trade"],["PassengerSoldiersArriving"]=["trade"],["PassengerScientistsArriving"]=["trade"],["PassengerProtestersArriving"]=["trade"],["SightseeingRoles"]=["explore"],
    };

    internal static readonly NativeRankPolicy Default=new();
    internal static readonly NativeRankPolicy Disabled=new(){Enabled=false};

    private static readonly object cacheGate=new();
    private static (string? Value,NativeRankPolicy Policy)? cache;
    /// <summary>The policy named by EDO_RANK_POLICY, loaded once per distinct value.</summary>
    internal static NativeRankPolicy FromEnvironment()
    {
        var value=Environment.GetEnvironmentVariable(Variable);
        lock(cacheGate)
        {
            if(cache is {} hit&&hit.Value==value)return hit.Policy;
            var policy=Resolve(value);
            cache=(value,policy);
            return policy;
        }
    }
    internal static NativeRankPolicy Resolve(string? value)
    {
        var text=(value??"").Trim();
        if(text.Length==0)return Default;
        if(text.ToLowerInvariant() is "off" or "0" or "false")return Disabled;
        try
        {
            var info=new FileInfo(text);
            if(!info.Exists||info.Length>MaximumPolicyBytes)throw new InvalidDataException("The rank policy file is missing or exceeds its bound.");
            return Parse(File.ReadAllBytes(info.FullName));
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","rank","policy.invalid","EDO_RANK_POLICY could not be used; the default rank policy applies.",
                new Dictionary<string,string?>{["reason"]=error.Message},error);
            return Default;
        }
    }

    /// <summary>Parses an edo-rank-policy/1 document (every member optional except format). Throws InvalidDataException on any defect.</summary>
    internal static NativeRankPolicy Parse(byte[] content)
    {
        if(content.Length is 0 or >MaximumPolicyBytes)throw new InvalidDataException("The rank policy is empty or exceeds its bound.");
        using var document=JsonDocument.Parse(content,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("The rank policy must be an object.");
        var policy=Default;var format=false;
        foreach(var member in root.EnumerateObject())
        {
            var value=member.Value;
            policy=member.Name switch
            {
                "format"=>value.ValueKind==JsonValueKind.String&&value.GetString()==Format&&!format?Formatted(ref format,policy):throw Invalid("format"),
                "enabled"=>policy with{Enabled=Bool(value,"enabled")},
                "missionFraction"=>policy with{MissionFraction=Number(value,"missionFraction",0,1)},
                "navyMissionFraction"=>policy with{NavyMissionFraction=Number(value,"navyMissionFraction",0,1)},
                "navyMinimumGiverReputation"=>policy with{NavyMinimumGiverReputation=Number(value,"navyMinimumGiverReputation",-100,100)},
                "killExperience"=>policy with{KillExperience=Bool(value,"killExperience")},
                "tradeProfitScale"=>policy with{TradeProfitScale=Number(value,"tradeProfitScale",0,1000)},
                "explorationSaleScale"=>policy with{ExplorationSaleScale=Number(value,"explorationSaleScale",0,1000)},
                "organicSaleScale"=>policy with{OrganicSaleScale=Number(value,"organicSaleScale",0,1000)},
                "missionTiers"=>policy with{MissionTiers=Tiers(value)},
                "missionLadders"=>policy with{MissionLadders=Families(value)},
                "ladders"=>policy with{Ladders=ParseLadders(value,policy.Ladders)},
                _=>throw Invalid(member.Name),
            };
        }
        if(!format)throw Invalid("format");
        return policy;
    }
    private static NativeRankPolicy Formatted(ref bool format,NativeRankPolicy policy){format=true;return policy;}
    private static InvalidDataException Invalid(string member)=>new("Invalid rank policy member: "+member+".");
    private static bool Bool(JsonElement value,string name)=>value.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw Invalid(name)};
    private static double Number(JsonElement value,string name,double minimum,double maximum)=>
        value.ValueKind==JsonValueKind.Number&&value.TryGetDouble(out var number)&&double.IsFinite(number)&&number>=minimum&&number<=maximum?number:throw Invalid(name);
    private static IReadOnlyList<NativeRankMissionTier> Tiers(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength() is 0 or >MaximumTiers)throw Invalid("missionTiers");
        var tiers=new List<NativeRankMissionTier>();
        foreach(var item in value.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object||item.EnumerateObject().Any(member=>member.Name is not("minimumCredits" or "scale")))throw Invalid("missionTiers");
            var minimum=item.TryGetProperty("minimumCredits",out var credits)?(long)Number(credits,"missionTiers",0,1e12):throw Invalid("missionTiers");
            var scale=item.TryGetProperty("scale",out var factor)?Number(factor,"missionTiers",0,100):throw Invalid("missionTiers");
            if(tiers.Count>0&&minimum<=tiers[^1].MinimumCredits)throw Invalid("missionTiers"); // strictly ascending
            tiers.Add(new(minimum,scale));
        }
        return tiers;
    }
    private static IReadOnlyDictionary<string,string[]> Families(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw Invalid("missionLadders");
        var families=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var member in value.EnumerateObject())
        {
            if(member.Name.Length is 0 or >64||families.Count>=MaximumFamilies||member.Value.ValueKind!=JsonValueKind.Array||member.Value.GetArrayLength()>HardMaximum.Count)
                throw Invalid("missionLadders");
            var ladders=member.Value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String&&item.GetString() is {} name&&HardMaximum.ContainsKey(name)&&!Navies.Contains(name)
                ?name:throw Invalid("missionLadders")).Distinct(StringComparer.Ordinal).ToArray();
            if(!families.TryAdd(member.Name,ladders))throw Invalid("missionLadders");
        }
        return families;
    }
    private static IReadOnlyDictionary<string,NativeRankLadder> ParseLadders(JsonElement value,IReadOnlyDictionary<string,NativeRankLadder> current)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw Invalid("ladders");
        var ladders=new Dictionary<string,NativeRankLadder>(current,StringComparer.Ordinal);
        foreach(var member in value.EnumerateObject())
        {
            if(!HardMaximum.TryGetValue(member.Name,out var cap)||member.Value.ValueKind!=JsonValueKind.Object)throw Invalid("ladders");
            var ladder=ladders[member.Name];
            foreach(var field in member.Value.EnumerateObject())
                ladder=field.Name switch
                {
                    "maximum"=>ladder with{Maximum=Number(field.Value,"ladders",0,cap) is var maximum&&maximum==Math.Floor(maximum)?(int)maximum:throw Invalid("ladders")},
                    "spans"=>ladder with{Spans=field.Value.ValueKind==JsonValueKind.Array&&field.Value.GetArrayLength() is >0 and <=AbsoluteMaximumRank
                        ?field.Value.EnumerateArray().Select(item=>Number(item,"ladders",1e-9,1e13)).ToArray():throw Invalid("ladders")},
                    _=>throw Invalid("ladders"),
                };
            ladders[member.Name]=ladder;
        }
        return ladders;
    }
}

/// <summary>The outcome of one gain: the ladder, its rank and progress before and after.</summary>
internal sealed record NativeRankChange(string Ladder,int RankBefore,double ProgressBefore,int Rank,double Progress)
{
    internal bool Promoted=>Rank>RankBefore;
}

/// <summary>
/// Rank progression (RANKS.md). State: AccountState.NativeProfile.Ranks (index) and RankProgress (0..1 within the index), the same
/// members an imported profile fills, so older state files load unchanged and an import stays authoritative.
/// <para>EVIDENCE (official captures 2026-10-25..31): rankProgress moves server-side while rank stays; the client re-reads
/// commander/reputation (triggers CharacterActivate, MissionsUpdate, meritUpdateNotification, Periodic every 10 min) and its parser
/// (client 14257b530) hands each rank to 142593670, which stores it and raises the "$RankUp_Popup_…" rank-up message only when the
/// value differs from the stored one. A promotion therefore needs no push: it appears on the next reputation read.</para>
/// <para>Hooks never fail their route: each runs after the route's last refusal point, inside its StateStore transaction, and any
/// exception is logged (rank.hook.failed) and swallowed.</para>
/// </summary>
internal static class NativeRanks
{
    /// <summary>
    /// Adds <paramref name="points"/> (the ladder's unit) with carry-over: a gain that completes the current span promotes and the rest
    /// continues in the next span. A gated navy only shows one full bar. The remaining fractions are stored separately.
    /// At the ladder maximum progress accrues up to 1 and stays there.
    /// </summary>
    internal static NativeRankChange? AddPoints(AccountState account,NativeRankPolicy policy,string ladder,double points,string source,Func<bool>? promotionAllowed=null)
    {
        if(!policy.Enabled||!double.IsFinite(points)||points<=0||!policy.Ladders.TryGetValue(ladder,out var definition))return null;
        var profile=account.NativeProfile;
        var maximum=Math.Clamp(definition.Maximum,0,NativeRankPolicy.AbsoluteMaximumRank);
        var rank=Math.Clamp(profile.Ranks.GetValueOrDefault(ladder),0,NativeRankPolicy.AbsoluteMaximumRank);
        var stored=profile.RankProgress.GetValueOrDefault(ladder);var progress=double.IsFinite(stored)?Math.Clamp(stored,0,1):0;
        var before=(Rank:rank,Progress:progress);
        var remaining=points;
        for(var guard=0;remaining>0&&guard<=NativeRankPolicy.AbsoluteMaximumRank+1;guard++)
        {
            var span=definition.Span(rank);
            if(rank>=maximum){progress=Math.Min(1,progress+remaining/span);break;}
            var need=(1-progress)*span;
            if(remaining<need){progress+=remaining/span;break;}
            if(promotionAllowed is not null&&!promotionAllowed())
            {
                if(NativeRankPolicy.Navies.Contains(ladder))
                    StoreOverflow(profile,ladder,Banked(profile,ladder)+(remaining-need)/span,maximum-rank-1);
                progress=1;break;
            }
            remaining-=need;rank++;progress=0;
        }
        progress=Math.Clamp(progress,0,1);
        if(NativeRankPolicy.Navies.Contains(ladder)&&NativeNavyPromotions.Full(progress))progress=1;
        profile.Ranks[ladder]=rank;profile.RankProgress[ladder]=progress;
        var change=new NativeRankChange(ladder,before.Rank,before.Progress,rank,progress);
        var log=new Dictionary<string,string?>{["ladder"]=ladder,["source"]=source,["points"]=Text(points),["rankBefore"]=Text(before.Rank),
            ["progressBefore"]=Text(before.Progress),["rank"]=Text(rank),["progress"]=Text(progress)};
        OfflineDiagnostics.Current?.Write("info","rank","rank.progress","Rank progress recorded.",log);
        if(change.Promoted)
        {
            OfflineDiagnostics.Current?.Write("info","rank","rank.promoted","Rank promotion recorded.",log);
            // The permits this rank reaches (Sol, Achenar, ...) are owned from the promotion on (NativeRankRewards).
            NativeRankRewards.Grant(account,"promotion:"+ladder);
        }
        return change;
    }
    /// <summary>Adds <paramref name="fraction"/> of the current rank's span (missions and navies).</summary>
    internal static NativeRankChange? AddFraction(AccountState account,NativeRankPolicy policy,string ladder,double fraction,string source,Func<bool>? promotionAllowed=null)
    {
        if(!policy.Enabled||!policy.Ladders.TryGetValue(ladder,out var definition))return null;
        var rank=Math.Clamp(account.NativeProfile.Ranks.GetValueOrDefault(ladder),0,NativeRankPolicy.AbsoluteMaximumRank);
        return AddPoints(account,policy,ladder,fraction*definition.Span(rank),source,promotionAllowed);
    }

    // Server-only fractional ranks. A full bank never unlocks a permit or skips a promotion.
    private static double Banked(NativeProfileLedger profile,string navy)=>
        profile.NavyOverflow?.GetValueOrDefault(navy) is >0 and var amount&&double.IsFinite(amount)?amount:0;
    private static void StoreOverflow(NativeProfileLedger profile,string navy,double amount,int remainingGrades)
    {
        if(amount>1e-12&&remainingGrades>0&&double.IsFinite(amount))
            (profile.NavyOverflow??=[])[navy]=Math.Min(amount,remainingGrades);
        else if(profile.NavyOverflow is {} bank)
        {
            bank.Remove(navy);
            if(bank.Count==0)profile.NavyOverflow=null;
        }
    }

    // Local tuning, not an inferred Frontier conversion: 3 REP pays one configured fraction.
    // Monotone with diminishing returns for the large REP choices (some exceed 40).
    internal static double NavyRepScale(double rep)=>double.IsFinite(rep)&&rep>0?2*(rep/(rep+3)):0;

    /// <summary>POLICY (owner 2026-12-20): a navy is earned faster in combat. A job whose ladder is combat (ship) or soldier (on foot) fills the navy
    /// bar <see cref="NavyCombatFactor"/> times the REP scale; any other job (hauling, courier, passengers, salvage, exploration) keeps the tuned pace
    /// (<see cref="NavyOtherFactor"/> 1, so the trade route maintainer balanced and the owner tested on 2026-12-20 is unchanged).</summary>
    internal const double NavyCombatFactor=1.5,NavyOtherFactor=1.0;
    internal static double NavyWorkFactor(IReadOnlyCollection<string> ladders)=>ladders.Contains("combat")||ladders.Contains("soldier")?NavyCombatFactor:NavyOtherFactor;

    // ---------------------------------------------------------------- hooks

    /// <summary>
    /// Pilot ladders keep the credit tiers. The aligned giver's navy uses the selected option's nominal positive REP,
    /// even if local faction standing has saturated. Only a valid promotion mission changes the navy rank.
    /// </summary>
    internal static void MissionTurnIn(AccountState account,NativeRankPolicy policy,string family,NativeMissionOffer offer,NativeMissionOption? selected=null)=>Safely("mission",()=>
    {
        if(!policy.Enabled)return;
        var credits=Math.Max(Math.Abs(offer.BaseReward),offer.Options.Count>0?Math.Abs(offer.Options[0].Credits):0);
        var scale=Scale(policy,credits);
        var source="mission:"+family;
        var ladders=policy.MissionLadders.TryGetValue(family,out var mapped)?mapped:policy.MissionLadders.GetValueOrDefault(NativeRankPolicy.AnyFamily)??[];
        foreach(var ladder in ladders)AddFraction(account,policy,ladder,policy.MissionFraction*scale,source);
        if(NativeNavyPromotions.IsPromotionKey(family))
        {
            if(offer.PromotionNavy is {} promoted&&Navy(offer.GiverSuperpower)==promoted)
                Promote(account,policy,promoted,offer.PromotionRank,source);
            return;
        }
        if(Navy(offer.GiverSuperpower) is {} navy&&policy.Ladders.TryGetValue(navy,out var ladderDef)
            &&account.NativeProfile.Ranks.GetValueOrDefault(navy)<ladderDef.Maximum)
        {
            var rep=(selected??offer.Options.FirstOrDefault())?.Reputation??0;
            AddFraction(account,policy,navy,policy.NavyMissionFraction*NavyRepScale(rep)*NavyWorkFactor(ladders),source,static ()=>false);
        }
    });
    /// <summary>
    /// The turn-in of a navy promotion mission: exactly one rank when the navy rank still equals <paramref name="fromRank"/> (the rank the offer was made
    /// for) and is below the ladder maximum; carry surplus into the next bar and grant the reached rank's permits. A stale
    /// promotion (the rank moved meanwhile) changes nothing. Returns the change, or null.
    /// </summary>
    internal static NativeRankChange? Promote(AccountState account,NativeRankPolicy policy,string navy,int fromRank,string source)
    {
        if(!policy.Enabled||!NativeRankPolicy.Navies.Contains(navy))return null;
        var profile=account.NativeProfile;
        var rank=profile.Ranks.GetValueOrDefault(navy);
        var stored=profile.RankProgress.GetValueOrDefault(navy);var progress=double.IsFinite(stored)?Math.Clamp(stored,0,1):0;
        var log=new Dictionary<string,string?>{["ladder"]=navy,["source"]=source,["rankBefore"]=Text(rank),["progressBefore"]=Text(progress),["offerRank"]=Text(fromRank)};
        if(!NativeNavyPromotions.Due(account,policy,navy,fromRank))
        {
            OfflineDiagnostics.Current?.Write("warning","rank","rank.promotion.stale","A navy promotion mission was turned in for a rank the commander no longer holds; no rank changes.",log);
            return null;
        }
        var future=Math.Max(0,policy.Ladders[navy].Maximum-rank-1);
        var bank=Math.Min(Banked(profile,navy),future);
        var next=NativeNavyPromotions.Full(bank)?1:bank;
        profile.Ranks[navy]=rank+1;profile.RankProgress[navy]=next;
        StoreOverflow(profile,navy,bank-next,future-1);
        log["rank"]=Text(rank+1);log["progress"]=Text(next);
        OfflineDiagnostics.Current?.Write("info","rank","rank.promoted","Rank promotion recorded.",log);
        NativeRankRewards.Grant(account,"promotion:"+navy);
        return new NativeRankChange(navy,rank,progress,rank+1,next);
    }
    /// <summary>
    /// A credited kill (npc/kill, after its replay check). EVIDENCE (full-20261031-044401): each on-foot kill moved soldier by 1/50 (target
    /// rank 0) or 1.25/50 (target rank 1) at soldier rank 0 and combat by 1/350 at combat rank 3, i.e. experience 1 + 0.25 × (target − player)
    /// (SOURCED matrix) with a floor of 1 for targets far below (INFERENCE: the Odyssey floor; the 0.5 steps of ship sessions match an even
    /// split with one NPC crew member, not modelled: POLICY). Ship and other kills: combat only; humanoid kills: combat and soldier.
    /// </summary>
    internal static void Kill(AccountState account,NativeRankPolicy policy,int targetRank,string vesselType)=>Safely("kill",()=>
    {
        if(!policy.Enabled||!policy.KillExperience)return;
        var target=Math.Clamp(targetRank,0,8);
        AddPoints(account,policy,"combat",Experience(target,Math.Min(8,account.NativeProfile.Ranks.GetValueOrDefault("combat"))),"kill:"+vesselType);
        if(vesselType=="humanoid")AddPoints(account,policy,"soldier",Experience(target,Math.Min(8,account.NativeProfile.Ranks.GetValueOrDefault("soldier"))),"kill:humanoid");
    });
    /// <summary>Commodity sale profit (sale credits − the sold units' purchase value; mined or rewarded cargo has value 0): trade.</summary>
    internal static void TradeProfit(AccountState account,NativeRankPolicy policy,long profit)=>Safely("trade",()=>
        AddPoints(account,policy,"trade",profit*policy.TradeProfitScale,"market:sell"));
    /// <summary>Universal Cartographics sale value (before crew wages): explore.</summary>
    internal static void ExplorationSale(AccountState account,NativeRankPolicy policy,long value)=>Safely("exploration",()=>
        AddPoints(account,policy,"explore",value*policy.ExplorationSaleScale,"cartographics:sell"));
    /// <summary>Organic data sale value (the paid value, first-seller bonus included, before crew wages): exobiologist (NativeOrganicServices trade/sell).</summary>
    internal static void OrganicSale(AccountState account,NativeRankPolicy policy,long value)=>Safely("organic",()=>
        AddPoints(account,policy,"exobiologist",value*policy.OrganicSaleScale,"vistagenomics:sell"));

    /// <summary>Kill experience: 1 + 0.25 × (target − player), at least 1.</summary>
    internal static double Experience(int target,int player)=>Math.Max(1,1+0.25*(target-player));
    internal static double Scale(NativeRankPolicy policy,double credits)
    {
        var scale=policy.MissionTiers.Count>0?policy.MissionTiers[0].Scale:1;
        foreach(var tier in policy.MissionTiers)if(credits>=tier.MinimumCredits)scale=tier.Scale;
        return scale;
    }
    internal static string? Navy(ulong superpower)=>superpower switch{FactionIdentity.Federation=>"federation",FactionIdentity.Empire=>"empire",_=>null};

    private static void Safely(string hook,Action action)
    {
        try{action();}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","rank","rank.hook.failed","A rank hook failed; the route result is unchanged.",
                new Dictionary<string,string?>{["hook"]=hook},error);
        }
    }
    private static string Text(double value)=>value.ToString("R",CultureInfo.InvariantCulture);
    private static string Text(int value)=>value.ToString(CultureInfo.InvariantCulture);
}
