namespace DangerouslyOffline.Core;

/// <summary>How the far-from-star premium (<see cref="NativeFarStationReward"/>) reaches a family's offers.</summary>
internal enum NativeFarStarRule
{
    /// <summary>No fixed place to travel to (signals the client places, a whole target system, the giver): no far-star premium.</summary>
    None,
    /// <summary>The family scales its own #reward before its options derive (courier, delivery, passenger bases and their variants).</summary>
    InFamily,
    /// <summary>The board scales the finished offer by the destination's distance from its star (<see cref="NativeMissionOffer.DestinationDistance"/>).</summary>
    Destination,
}

/// <summary>
/// POLICY (owner, 2026-11-21; docs/MISSION-LOGIC-SPEC.md 11.2): the premiums applied to every finished offer on the reward the client sees.
/// <list type="bullet">
/// <item>Far from the star, for <see cref="NativeFarStarRule.Destination"/> families: <see cref="NativeFarStationReward.Multiplier"/> of the destination's
/// distance ("это надбавка ко всем типам миссиям": the premium follows the place the commander must travel to, combat and ground jobs included).</item>
/// <item>Time limit (the offer's expiry from the board time): ≤ 6 h ×1.5, ≤ 24 h ×1.25, below 7 days ×1, 7 days or more ×0.75 ("до недели и больше - 0.75x /
/// в течении недели - 1x / в течении 24ч - 1.25 / в течении 6ч и меньше - 1.5"). Not applied to a test-mode offer (its short expiry is a test aid). The
/// ×0.75 tier is not applied to a combat / danger family (<see cref="Danger"/>: massacres, assassinations, war and conflict massacres, Thargoid
/// families; coordinator decision 2026-11-22 for the owner rule "danger pays": a 7-day massacre stack must not pay less with the premiums on).</item>
/// <item>Standing (EARNING-PATHS-SPEC 2.2 / 4.2, owner Q1/Q2 2026-11-22): <see cref="StandingFactor"/> of the commander's standing with the giver, read
/// when the board is generated (a reserved leg at its first placement), outside the x5 and x8 caps, bounded by the family's credit ceiling
/// (<see cref="StandingCeiling"/>).</item>
/// </list>
/// The factors multiply; the offer's #reward, every option's credits and the passenger redirect bonus scale by the product (rounded to whole credits,
/// as the director's event scale). A paid service or an offer with a negative option (a donation, a purchase) is never changed.
/// <para><b>Combined cap</b> (spec 11.2): far-star x planetary x time-limit, the distance and premium factors only (not scarcity, routes, the war or the
/// director), is at most <see cref="CombinedCap"/> of the fit. The in-family part (<see cref="NativeFarStarRule.InFamily"/>: the far-star bonus and the
/// planetary premium already in #reward) is at most x3 x1.3 = x3.9, below the cap, so the cap can only bind here, where the time tier joins: the board
/// factor is lowered to cap / in-family. One place, so no path applies it twice or skips it; without the board premiums (switch off) no product reaches it.</para>
/// <para><b>Risk and combat rank</b> (owner 2026-11-22, spec 11.2: «коверт и незаконные операции должны быть тоже дороже + какой-то процент выше в зависимости
/// от твоего ранга боевого»): <see cref="RiskMultiplier(NativeMissionRisk)"/> by <see cref="Risk"/> (covert x1.25, illegal x1.5, covert and illegal x1.75)
/// and <see cref="RankMultiplier(int)"/> (+5% per rank step above Harmless on the jobs where fighting is the job, <see cref="Ladder"/>: the Combat rank for
/// ship jobs, the Mercenary (soldier) rank for on-foot jobs; Elite +40%, Elite I-V count as Elite). They multiply outside the x5 cap; the total premium
/// factor (in-family x board, all multipliers together) is at most <see cref="TotalCap"/>. The ranks are read when the board is generated
/// (<see cref="NativeCommanderRanks.Of"/>): a rank-up while a board is listed does not reprice its offers, and a reserved leg takes the ranks of its first
/// placement.</para>
/// <para><b>Settlement shutdown</b> (owner 2026-11-22, spec 11.2: «миссии на вытаскивание реактора тоже дороже делаем - это по сути отключение поселения -
/// оно должно быть опасным и дорогим»): the jobs that take a settlement's power regulator and so shut the settlement down (<see cref="Shutdown"/>:
/// OnFootSabotage, OnFootSabotageCovert, Mission_OnFoot_Sabotage_Power*) carry <see cref="ShutdownMultiplier"/> and are danger jobs: no x0.75 week
/// tier and the Mercenary rank premium (<see cref="Ladder"/> Soldier); they keep their risk class. The x1.5 multiplies with risk and rank, outside the x5
/// cap and inside the x8 cap; their standing ceiling is <see cref="ShutdownCeiling"/>. The offline-settlement hack download that asks for the reactor
/// reboot first (OnFootHackDownloadOffline) repairs a settlement and is not one of them.</para>
/// <para>The risk premium multiplies the official fit, as the far-star and time tiers do. No family carries a server POLICY premium for illegality or
/// covertness (the x16 of VIP passengers is the VIP price, the x2 of the kill families is Cordial standing, the war raid reward is the war premium), so
/// none is reduced. The official fits of illegal and covert variants are often higher than their legal siblings, but the gaps follow the difficulty tier
/// (reputation effect, required rank), not the legality, so they are not subtracted (spec 11.2).</para>
/// </summary>
internal static class NativeMissionPremiums
{
    internal const long SixHours=6*3600,Day=24*3600,Week=7*24*3600;
    /// <summary>Spec 11.2: the product of the far-star, planetary and time-limit factors is at most this multiple of the fit.</summary>
    internal const double CombinedCap=5.0;
    /// <summary>Spec 11.2 (coordinator number for the owner rule of 2026-11-22): every premium factor together (in-family far-star and planetary, board
    /// far-star, time, risk, rank) is at most this multiple of the fit.</summary>
    internal const double TotalCap=8.0;
    /// <summary>Spec 11.2 risk premium (POLICY numbers for the owner rule 2026-11-22): covert, illegal, covert and illegal (not 1.25 x 1.5).</summary>
    internal const double CovertMultiplier=1.25,IllegalMultiplier=1.5,CovertIllegalMultiplier=1.75;
    /// <summary>Spec 11.2 rank premium: added per rank step above Harmless (Defenceless on the soldier ladder), up to <see cref="RankSteps"/> steps (Elite).</summary>
    internal const double PerRankStep=0.05;
    internal const int RankSteps=8;
    /// <summary>EARNING-PATHS-SPEC 2.2 standing table S (= stack factor K6, owner Q1 2026-11-22): Neutral and below x1 (no discount), Cordial x1.4,
    /// Friendly x2.0, Allied x2.7.</summary>
    internal const double CordialMultiplier=1.4,FriendlyMultiplier=2.0,AlliedMultiplier=2.7;
    /// <summary>EARNING-PATHS-SPEC 4.2 per-offer credit ceilings (POLICY, owner Q2 2026-11-22) that bound the standing premium: courier 8 M, VIP 10 M,
    /// kill families 30 M, on-foot 3 M; and the stack-grade ceiling of 4.2 / MISSION-LOGIC-SPEC 8.4 K5 (150 M) for the wing cargo stacks.</summary>
    internal const double CourierCeiling=8_000_000,VipCeiling=10_000_000,KillCeiling=30_000_000,OnFootCeiling=3_000_000,StackCeiling=150_000_000;
    /// <summary>Coordinator decision 2026-11-22: an illegal ship-combat family carries the x1.5 risk premium, so its ceiling is 35 M (legal kill jobs 30 M).</summary>
    internal const double IllegalKillCeiling=35_000_000;
    /// <summary>Spec 11.2 settlement shutdown premium (owner 2026-11-22 «это по сути отключение поселения - оно должно быть опасным и дорогим»; number POLICY).</summary>
    internal const double ShutdownMultiplier=1.5;
    /// <summary>Spec 4.2 / 11.2 (coordinator 2026-11-22): the standing ceiling of the settlement shutdown jobs. A sabotage offer (fit 200-320 k) with risk
    /// x1.5..x1.75, the shutdown x1.5 and an Elite rank reaches ~0.65-1.2 M near the star at Neutral (up to x8 of the fit, ~2.6 M, far out); the Allied x2.7
    /// (~3.2 M near the star) would clamp at the 3 M on-foot ceiling and hide the shutdown premium.</summary>
    internal const double ShutdownCeiling=5_000_000;

    /// <summary>The time-limit multiplier for a mission whose deadline is <paramref name="seconds"/> after the offer is made (≤ 0: no limit, ×1).</summary>
    internal static double TimeMultiplier(long seconds)=>seconds<=0?1.0:seconds<=SixHours?1.5:seconds<=Day?1.25:seconds<Week?1.0:0.75;
    /// <summary><see cref="TimeMultiplier(long)"/> for <paramref name="family"/>: a <see cref="Danger"/> family or a <see cref="PassengerTour"/> family never
    /// takes the ×0.75 week tier (×1 instead).</summary>
    internal static double TimeMultiplier(NativeMissionFamily family,long seconds)
    {
        var time=TimeMultiplier(seconds);
        return time<1.0&&(Danger(family)||PassengerTour(family))?1.0:time;
    }
    /// <summary>Coordinator decision 2026-11-23 (owner rule 2026-11-18: passenger jobs are among the best-paying): the VIP tour families keep their pay over a
    /// long deadline. The 28-day long-distance expedition would otherwise always take ×0.75; the sightseeing tours (9..17 h) never reach the week tier and
    /// are listed so a longer variant cannot either.</summary>
    private static readonly HashSet<string> PassengerTours=["LongDistanceExpedition","Sightseeing","SightseeingConflict","SightseeingRoles"];
    internal static bool PassengerTour(NativeMissionFamily family)=>PassengerTours.Contains(family.Key);
    /// <summary>A combat / danger family (spec 11.2 time-limit row): a job of the rank premium (<see cref="Ladder"/>: ship and on-foot massacres incl.
    /// war, conflict, crisis, skimmer and Thargoid, assassinations, the megaship disable, on-foot defence and onslaught, the settlement shutdown sabotage)
    /// or a Thargoid-war family.</summary>
    internal static bool Danger(NativeMissionFamily family)=>Ladder(family)!=NativePremiumLadder.None
        ||family.Key.StartsWith("TW",StringComparison.Ordinal)||NativeThargoidWarFamilies.Member(family);

    // ---------------------------------------------------------------- standing (EARNING-PATHS-SPEC 2.2, 4.2)
    /// <summary>The standing table S of a giver standing (bands of <see cref="NativeMissionFamily.Relationship(double)"/>): Hostile, Unfriendly and Neutral
    /// x1, Cordial x1.4, Friendly x2.0, Allied x2.7. A Hostile giver's board gate (offers nothing, Q12) is slice E2, not a price.</summary>
    internal static double StandingMultiplier(double standing)=>NativeMissionFamily.Relationship(standing).Name switch
        {"Cordial"=>CordialMultiplier,"Friendly"=>FriendlyMultiplier,"Allied"=>AlliedMultiplier,_=>1.0};
    /// <summary>The applied standing increment S' = max(1, S / C): C is the standing factor the family's fit already carries
    /// (<see cref="NativeMissionFamily.CapturedStanding"/>; the captured x2 of the kill families), so it is never doubled: a x2 kill family gains nothing at
    /// Cordial and Friendly and x1.35 at Allied; the conflict massacre (x1.25) x1.12 / x1.6 / x2.16.</summary>
    internal static double StandingFactor(NativeMissionFamily family,double standing)=>Math.Max(1.0,StandingMultiplier(standing)/family.CapturedStanding(standing));
    /// <summary>The credit ceiling that bounds the standing premium of <paramref name="family"/> (spec 4.2), or null (no ceiling): the settlement shutdown
    /// jobs 5 M (<see cref="ShutdownCeiling"/>), other on-foot and NPC-contact jobs 3 M, ship combat jobs (<see cref="NativePremiumLadder.Combat"/>, the TW massacre included) 30 M (illegal ones 35 M), VIP passengers 10 M, couriers 8 M, wing cargo
    /// stacks (wing delivery, collect and mining outside the Thargoid war) 150 M.</summary>
    internal static double? StandingCeiling(NativeMissionFamily family)=>
        Shutdown(family)?ShutdownCeiling
        :family.OnFootBoard||family.NpcGiver?OnFootCeiling
        :Ladder(family)==NativePremiumLadder.Combat?(IllegalCombat(family)?IllegalKillCeiling:KillCeiling)
        :family.Key.Contains("VIP",StringComparison.Ordinal)?VipCeiling:family.Key.Contains("Courier",StringComparison.Ordinal)?CourierCeiling
        :WingStack(family)?StackCeiling:null;
    /// <summary>An illegal ship-combat family (its ceiling is <see cref="IllegalKillCeiling"/>): the Combat ladder with an illegal or covert-illegal risk class.</summary>
    internal static bool IllegalCombat(NativeMissionFamily family)=>Ladder(family)==NativePremiumLadder.Combat&&Risk(family) is NativeMissionRisk.Illegal or NativeMissionRisk.CovertIllegal;
    private static bool WingStack(NativeMissionFamily family)=>!family.Key.StartsWith("TW",StringComparison.Ordinal)&&family.Key.Contains("Wing",StringComparison.Ordinal)
        &&(family.Key.Contains("Delivery",StringComparison.Ordinal)||family.Key.Contains("Collect",StringComparison.Ordinal)||family.Key.Contains("Mining",StringComparison.Ordinal));
    /// <summary>The standing factor applied to an offer already scaled by the board premiums <paramref name="premium"/>: <see cref="StandingFactor"/>,
    /// lowered so that the largest credit reward does not pass <see cref="StandingCeiling"/> because of standing, but never below 1 (the standing premium
    /// never lowers a reward; the general ceiling clamp is slice E5).</summary>
    private static (double Factor,bool Capped) Standing(NativeMissionFamily family,NativeMissionOffer offer,double premium,double standing)
    {
        var factor=StandingFactor(family,standing);
        if(factor<=1.0||StandingCeiling(family) is not {} ceiling)return (factor,false);
        var reward=Math.Max(offer.BaseReward,offer.Options.Count==0?0:offer.Options.Max(option=>option.Credits))*premium;
        if(reward<=0||reward*factor<=ceiling)return (factor,false);
        return (Math.Max(1.0,ceiling/reward),true);
    }

    /// <summary>The far-star and planetary factors the family already priced into #reward (<see cref="NativeMissionFamily.InFamilyPremium"/>; 1 when it
    /// prices neither).</summary>
    internal static double InFamilyFactor(NativeMissionFamily family,NativeMissionOffer offer)=>family.InFamilyPremium(offer);
    /// <summary>The far-star bonus of the destination and the planetary premium of a surface destination, as PricedReward applies them.</summary>
    internal static double FarAndPlanetary(NativeMissionOffer offer)=>
        NativeFarStationReward.Multiplier(offer.DestinationDistance)*(NativeMissionPads.Surface(offer)?NativeMissionPads.PlanetaryPremium:1.0);

    // ---------------------------------------------------------------- risk class (spec 11.2)
    /// <summary>Illegal jobs the name and flag rules do not catch: the ship-board families whose offer carries the client's Mission_Illegal_Warning row
    /// (the skimmer massacre, the megaship disable) and the smuggling contacts (smuggling is illegal work).</summary>
    private static readonly HashSet<string> IllegalExtra=["MassacreSkimmer","DisableMegaship","OnFootSmuggleContact","NpcSmuggleContact"];
    /// <summary>
    /// The family's risk class. <b>Covert</b>: a stealth template (<c>_Covert</c>, or <c>_NCD</c>, no collateral damage, in the template name: covert heist,
    /// hack download and upload, sabotage, assassination). <b>Illegal</b>: "Illegal" in the key (illegal massacres, assassinations, salvage, onslaught, the
    /// illegal evacuation chain), <see cref="NativeMissionFamily.IllegalWork"/> (smuggling, the illegal ship families), illegal settlement kills, or
    /// <see cref="IllegalExtra"/>. The Mission_Illegal_Warning row alone is not the rule: on foot it is on legal jobs too (the plain assassination, heist,
    /// hack, sabotage, salvage). The BLOPS names (SmuggleCovert, AssassinateCovert, MassacreIllegalBLOPS) are black-ops wording without a stealth rule:
    /// illegal only.
    /// </summary>
    internal static NativeMissionRisk Risk(NativeMissionFamily family)
    {
        var template=family.Template;
        var covert=template.Contains("_Covert",StringComparison.OrdinalIgnoreCase)||template.Contains("_NCD",StringComparison.OrdinalIgnoreCase);
        var illegal=family.Key.Contains("Illegal",StringComparison.Ordinal)||family.IllegalWork||family.SettlementKills==NativeSettlementKillAuthority.Illegal
            ||IllegalExtra.Contains(family.Key);
        return covert&&illegal?NativeMissionRisk.CovertIllegal:covert?NativeMissionRisk.Covert:illegal?NativeMissionRisk.Illegal:NativeMissionRisk.None;
    }
    internal static double RiskMultiplier(NativeMissionRisk risk)=>risk switch
        {NativeMissionRisk.Covert=>CovertMultiplier,NativeMissionRisk.Illegal=>IllegalMultiplier,NativeMissionRisk.CovertIllegal=>CovertIllegalMultiplier,_=>1.0};

    // ---------------------------------------------------------------- combat rank (spec 11.2)
    /// <summary>Ship jobs where fighting is the job: massacres (pirates, illegal, war, crisis, skimmers, Thargoids), assassinations, the megaship disable.</summary>
    private static readonly HashSet<string> SpaceCombat=
    [
        "Assassinate","AssassinationWing","AssassinateIllegal","AssassinateIllegalState","AssassinateCovert","AssassinateLegalState",
        "Massacre","MassacreSolo","MassacreIllegal","MassacreIllegalBLOPS","MassacreIllegalState","MassacreConflict","MassacreConflictWing","MassacreCrisis",
        "MassacreSkimmer","TWMassacre","DisableMegaship","NavyMassacre","NavyAssassinate",
    ];
    /// <summary>On-foot jobs where fighting is the job: massacres, assassinations, defence, the onslaught raids. Theft jobs (heist, hack, salvage) are not;
    /// the settlement shutdown sabotage (<see cref="SettlementShutdown"/>) takes the same ladder as a danger job.</summary>
    private static readonly HashSet<string> OnFootCombat=
    [
        "OnFootMassacre","OnFootMassacreIllegal","OnFootAssassination","OnFootAssassinationCovert","OnFootAssassinationHard","OnFootAssassinationIllegal",
        "OnFootAssassinationIllegalCovert","OnFootAssassinationIllegalNCD","OnFootAssassinationIllegalHard","OnFootDefence","OnFootDefenceCanister",
        "OnFootOnslaught","OnFootOnslaughtIllegal","OnFootOnslaughtOffline",
    ];
    /// <summary>The settlement shutdown jobs (spec 11.2, owner 2026-11-22): take the settlement's power regulator (Mission_OnFoot_Sabotage_Power_MB and
    /// _Covert_MB, encounters ME_SabotagePower / _Covert, item LargeCapacityPowerRegulator). Production sabotage and ME_SabotagePower_NCD are not served;
    /// TW_SpireSabotage is out of scope (TW spec 5.8).</summary>
    private static readonly HashSet<string> SettlementShutdown=["OnFootSabotage","OnFootSabotageCovert"];
    /// <summary>A settlement shutdown job (<see cref="SettlementShutdown"/>): <see cref="ShutdownMultiplier"/>, danger, Mercenary rank, <see cref="ShutdownCeiling"/>.</summary>
    internal static bool Shutdown(NativeMissionFamily family)=>SettlementShutdown.Contains(family.Key);
    internal static double ShutdownFactor(NativeMissionFamily family)=>Shutdown(family)?ShutdownMultiplier:1.0;
    /// <summary>The rank ladder of the family's rank premium: Combat for a ship combat job, Soldier (Mercenary) for an on-foot combat or settlement shutdown
    /// job, none otherwise.</summary>
    internal static NativePremiumLadder Ladder(NativeMissionFamily family)=>
        SpaceCombat.Contains(family.Key)?NativePremiumLadder.Combat
        :OnFootCombat.Contains(family.Key)||Shutdown(family)?NativePremiumLadder.Soldier:NativePremiumLadder.None;
    /// <summary>The premium factors outside the x5 cap and inside the x8 cap: risk x rank x settlement shutdown.</summary>
    internal static double Extra(NativeMissionFamily family,NativeCommanderRanks ranks)=>
        RiskMultiplier(Risk(family))*RankMultiplier(family,ranks)*ShutdownFactor(family);
    /// <summary>+5% per rank step: Harmless (0) x1, Competent (3) x1.15, Elite (8) x1.40; Elite I-V (9..13) count as Elite, below 0 as Harmless.</summary>
    internal static double RankMultiplier(int rank)=>1.0+PerRankStep*Math.Clamp(rank,0,RankSteps);
    /// <summary>The rank premium of <paramref name="family"/> for a commander of <paramref name="ranks"/> (1 for a non-combat job).</summary>
    internal static double RankMultiplier(NativeMissionFamily family,NativeCommanderRanks ranks)=>Ladder(family) switch
        {NativePremiumLadder.Combat=>RankMultiplier(ranks.Combat),NativePremiumLadder.Soldier=>RankMultiplier(ranks.Soldier),_=>1.0};

    /// <summary>The board factor for <paramref name="offer"/> made at <paramref name="now"/> for a commander of <paramref name="ranks"/>: the far-star
    /// (board-applied families) and time-limit factors, lowered so that with <see cref="InFamilyFactor"/> they stay within <see cref="CombinedCap"/>; then
    /// the risk, rank and settlement shutdown factors (<see cref="Extra"/>), the whole lowered so that with <see cref="InFamilyFactor"/> it stays within <see cref="TotalCap"/>.
    /// Then the standing factor (<see cref="Standing"/>, outside both caps) of the commander's <paramref name="standing"/> with the giver (default
    /// Neutral: x1).</summary>
    internal static double Factor(NativeMissionFamily family,NativeMissionOffer offer,long now,NativeCommanderRanks ranks=default,double standing=0)
    {
        var premium=Priced(family,offer,now,ranks).Factor;
        return premium*Standing(family,offer,premium,standing).Factor;
    }

    private static (double Factor,bool Capped,bool TotalCapped,double Uncapped) Priced(NativeMissionFamily family,NativeMissionOffer offer,long now,NativeCommanderRanks ranks)
    {
        var far=family.FarStar==NativeFarStarRule.Destination?NativeFarStationReward.Multiplier(offer.DestinationDistance):1.0;
        var time=offer.TestMode?1.0:TimeMultiplier(family,offer.Expiry-now);
        var board=far*time;var inFamily=InFamilyFactor(family,offer);
        var extra=Extra(family,ranks);
        var uncapped=inFamily*board*extra;
        var capped=inFamily*board>CombinedCap;
        if(capped)board=CombinedCap/inFamily;
        var total=board*extra;
        var totalCapped=inFamily*total>TotalCap;
        return (totalCapped?TotalCap/inFamily:total,capped,totalCapped,uncapped);
    }

    /// <summary>Scales a finished offer by <see cref="Factor"/> (before the material option derives from option 1). Returns the factor applied (1: unchanged, bit for bit).</summary>
    internal static double Apply(NativeMissionFamily family,NativeMissionOffer offer,long now,NativeCommanderRanks ranks=default,double standing=0)
    {
        if(family.PaidService||offer.Options.Any(option=>option.Credits<0))return 1.0;
        var (premium,capped,totalCapped,uncapped)=Priced(family,offer,now,ranks);
        var (loyalty,standingCapped)=Standing(family,offer,premium,standing);
        if(standingCapped)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","premiums.standingCapped",
            "An offer's standing premium was bounded by its family ceiling (EARNING-PATHS-SPEC 4.2).",
            new Dictionary<string,string?>{["family"]=family.Key,["standing"]=StandingFactor(family,standing).ToString("F4",System.Globalization.CultureInfo.InvariantCulture),
                ["applied"]=loyalty.ToString("F4",System.Globalization.CultureInfo.InvariantCulture),
                ["ceiling"]=StandingCeiling(family)!.Value.ToString("F0",System.Globalization.CultureInfo.InvariantCulture)});
        var factor=premium*loyalty;
        if(capped||totalCapped)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","premiums.capped","An offer's premiums were capped (spec 11.2).",
            new Dictionary<string,string?>{["family"]=family.Key,["uncapped"]=uncapped.ToString("F4",System.Globalization.CultureInfo.InvariantCulture),
                ["cap"]=(totalCapped?TotalCap:CombinedCap).ToString("F1",System.Globalization.CultureInfo.InvariantCulture),
                ["distanceTimeCapped"]=capped?"true":"false",["totalCapped"]=totalCapped?"true":"false"});
        if(factor==1.0)return 1.0;
        offer.BaseReward=Math.Round(offer.BaseReward*factor,MidpointRounding.AwayFromZero);
        foreach(var option in offer.Options)option.Credits=Math.Round(option.Credits*factor,MidpointRounding.AwayFromZero);
        if(offer.RedirectBonus>0)offer.RedirectBonus=Math.Round(offer.RedirectBonus*factor,MidpointRounding.AwayFromZero);
        return factor;
    }
}

/// <summary>The risk class of a family's work (spec 11.2, <see cref="NativeMissionPremiums.Risk"/>).</summary>
internal enum NativeMissionRisk{None,Covert,Illegal,CovertIllegal}
/// <summary>The rank ladder a family's rank premium reads (spec 11.2, <see cref="NativeMissionPremiums.Ladder"/>).</summary>
internal enum NativePremiumLadder{None,Combat,Soldier}
/// <summary>The commander's Combat and Mercenary (soldier) ranks as the premiums read them (0 Harmless / Defenceless .. 8 Elite, 9..13 Elite I-V).</summary>
internal readonly record struct NativeCommanderRanks(int Combat,int Soldier)
{
    /// <summary>The ranks of the imported profile (<see cref="AccountState.NativeProfile"/> "combat" and "soldier"; 0 without one), read once per board.</summary>
    internal static NativeCommanderRanks Of(AccountState account)=>
        new(account.NativeProfile?.Ranks.GetValueOrDefault("combat")??0,account.NativeProfile?.Ranks.GetValueOrDefault("soldier")??0);
}
