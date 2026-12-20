using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>One active war or civil war of a board system with both factions resolved in its faction table (<see cref="NativeMassacreConflictFamily.Conflicts"/>).</summary>
internal sealed record NativeMissionWar(string Type,StarsystemFaction First,StarsystemFaction Second)
{
    /// <summary>The other side of the pair for <paramref name="giver"/>, or null when the giver is not in this conflict.</summary>
    internal StarsystemFaction? Opponent(ulong giver)=>First.Id==giver?Second:Second.Id==giver?First:null;
    internal bool Civil=>Type.Equals("civilwar",StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The war massacre: Mission_Massacre_Conflict_War / Mission_Massacre_Conflict_CivilWar (one template id, the name follows the conflict type), solo
/// template 79989 (category 43, short name "MassacreConflict", opt-in key "MassacreConflict") and wing template 79990 ("MassacreConflictWing", INFERRED
/// from the solo runs). Kill N ships of the giver's war opponent in the giver's own system (its conflict zones), then collect the reward at the giver.
/// <para><b>Evidence.</b> Two complete official 79989 runs (captures full-20261107-174214 and full-20261107-194226: both accepts, every kill, both
/// redirects and both turn-ins) and 78 content-unique official offers (64 solo, 14 wing) on six boards of 2026-11-07, both conflict types.</para>
/// <para><b>The opponent (EVIDENCE + lookup).</b> Offer, variables and kill objective name the giver's war opponent (#factionToKill, type-1 target
/// faction, the PlayerKillsFactionShip target id); the target system is the giver's own (GOTO distance 0, 78/78). This server reads the pair from the
/// served starsystem document of the board system: its conflictDetails entries with status "active" and type "war"/"civilwar" (the pairs it serves
/// conflict zones for, <see cref="ConflictZones.ActivePairs"/>), with both factions resolved in that system's faction table. A giver in no such pair, or
/// whose opponent the table does not name, gets no offer (the opponent is never invented). POLICY: pending conflicts (no zones yet) offer nothing.</para>
/// <para><b>EVIDENCE state graph (both runs, every RPC85/RPC86 pair).</b></para>
/// <list type="bullet">
/// <item>0 [Timeout#27 t0 (the expiry, kind 1), PlayerKillsFactionShip#26 t1, panel#14 t2, NavBeaconInterrogated#20 t3, Timeout#24 t4 (time 0, kind 0)];
/// the client fired t4 (both missions together) → 3.</item>
/// <item>3 [the same four, Timeout#0 t4 = entering state 3 + 60 s, kind 1]; the client fired it exactly then → 21.</item>
/// <item>21 [Timeout#27 t0, Kill#26 t1, panel#14 t2, NavBeaconInterrogated#20 t3]: hunting. Every kill is ONE RPC85 t1 of ONE mission; the reply repeats
/// the objectives and the panel shows "KillsMade/TotalKills" counted by the server.</item>
/// <item>The last kill → 10 [ObjectiveCompleteVoiceNotification#22 t0, InboxMessage#8 t1 ("_CollectRewardInbox_001" with the giver's station), panel#13
/// t2 ("_CollectReward_description", no expiry, the route back to the giver)]; the client fired the voice at once → 11 [panel#13 t1].</item>
/// <item>Turn-in: RPC85 st11/t0 on the GIVER station listener with RewardChoice and PercentComplete 1.0 → RPC87 h148 2, the option's credits, factions
/// [giver u8 1 "EP_up", opponent u8 4 "EP_down"] (that order), a material option through the shared material path (u70 1, S50 "&lt;Mat&gt;,&lt;qty&gt;;").</item>
/// <item>RPC84 and the st0/t4 RPC86 list the giver station (empty) then the ship; later replies the listeners the RPC85 named; every RPC86 h148 0.</item>
/// </list>
/// <para><b>Stacking (EVIDENCE).</b> With two missions of the same giver and target active, the CLIENT chose the mission of each kill: kills 1..8 went to
/// the older mission (8 kills), whose 8th kill completed it; kills 9..17 went to the newer one. The server counts per mission key: a kill reported on
/// one mission never counts for another, and a late kill on a completed mission counts for nothing.</para>
/// <para><b>INFERRED.</b> The giver-station VisitStation (state 11, t0) payload and index (the record map was not captured; the megaship/sightseeing
/// shape: kind 2, the options, the giver contact; index <see cref="VisitStationIndex"/> is unused by the captured objectives); NavBeaconInterrogated
/// (never fired) keeps the state; the expiry Timeout fails the mission and abandon/failure penalise the giver alone (the captured 80001 abandons);
/// the cash turn-in u70 0 (as 80001/HackMegaship); the whole 79990 lifecycle (no wing run), its offer adds the captured wing records 66/67.</para>
/// <para><b>POLICY</b> (fits of the 78 offers, see the members): offers per giver, kill count, reward, options, expiry; the "cb"/"fb" reputation-required
/// variants (6 of 78 offers, paying ×1.25..×1.4 more) are not offered; no merc coins (not pirate work).</para>
/// </summary>
internal sealed class NativeMassacreConflictFamily(bool wing):NativeMissionFamily
{
    internal const int Pass=18;
    internal const uint Accepted=0,Arming=3,Hunting=21,Complete=10,Collect=11;
    internal const string Kill="PlayerKillsFactionShip",NavBeacon="NavBeaconInterrogated",Inbox="InboxMessage",Voice="ObjectiveCompleteVoiceNotification";
    /// <summary>EVIDENCE: the kill objective's faction tag (both runs).</summary>
    internal const string ConflictTag="Conflict";
    internal const string WarTemplate="Mission_Massacre_Conflict_War",CivilWarTemplate="Mission_Massacre_Conflict_CivilWar";
    internal const string War="War",CivilWar="CivilWar";
    /// <summary>EVIDENCE (two missions): the state-3 Timeout is 60 s after the mission entered state 3.</summary>
    internal const long ArmingSeconds=60;
    /// <summary>INFERRED: the giver-station VisitStation index (captured indices 0, 8, 13, 14, 20, 22, 24, 26, 27; the next unused one after them).</summary>
    internal const ushort VisitStationIndex=28;
    /// <summary>EVIDENCE q38 = seconds left, 74411..77977 s (78/78); POLICY: the expiry is drawn in that span.</summary>
    internal const long OfferSecondsMinimum=74_400,OfferSecondsSpread=3_600;
    /// <summary>POLICY: offers per giver (official boards showed several per giver; two solo and one wing keep both sides of a war within the pass bound).</summary>
    internal int OffersPerGiver=>wing?1:2;
    /// <summary>EVIDENCE fit: kills = (tier + 1) × m and #altkillcount = (tier + 1) × m' (m' ≤ m): solo m 8..10, m' 6..8 (64/64); wing m 4..8, m' 3..4 (14/14).</summary>
    internal (int Low,int High) KillFactor=>wing?(4,8):(8,10);
    internal (int Low,int High) AltFactor=>wing?(3,4):(6,8);
    /// <summary>EVIDENCE (78/78): material quantity = 4 + 2 × tier, the highest material grade option 1 pays (the shared rule).</summary>
    internal const int MaterialBase=4,MaterialPerTier=2;
    /// <summary>EVIDENCE material share: solo 48 of 64 offers, wing 10 of 14; kinds over the 58 material options: Raw 13 (grade 5 only), Manufactured 21,
    /// Encoded 24.</summary>
    internal (int Share,int Of) MaterialOdds=>wing?(10,14):(48,64);
    internal static readonly (string Kind,int Weight)[] MaterialKinds=[("Raw",13),("Manufactured",21),("Encoded",24)];
    /// <summary>EVIDENCE (78 offers): the commodity option's goods with their counts, 33..60 units, credits option 1 − units × the galactic mean.</summary>
    internal static readonly (string Name,int Weight)[] Commodities=
    [
        ("ModularTerminals",9),("InsulatingMembrane",9),("NeofabricInsulation",7),("HNShockMount",5),("ConsumerTechnology",3),("CoolingHoses",3),
        ("MicroControllers",2),("SurvivalEquipment",1),("ThermalCoolingUnits",1),("FoodCartridges",1),("GeologicalEquipment",1),("MineralExtractors",1),
        ("Nanobreakers",1),("Drones",1),
    ];
    internal const int CommodityUnitsMinimum=33,CommodityUnitsMaximum=60;
    /// <summary>EVIDENCE (the boosted reputation options): boosted = nominal + share × option 1 / 100000 with share 0.59..0.97, at least 6.01, capped
    /// at 30; its credits option 1 − 100000 × (boosted − nominal), at least 10000 (the megaship rule).</summary>
    internal const double MinimumBoosted=6.01,MaximumBoosted=30,MinimumCredits=10_000;

    public override string Key=>wing?"MassacreConflictWing":"MassacreConflict";
    public override string Template=>WarTemplate;
    /// <summary>EVIDENCE: _War on the boards of a war, _CivilWar on those of a civil war (both full localisation sets in the client, EN and RU).</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>offer.ConflictType==CivilWar?CivilWarTemplate:WarTemplate;
    public override ulong TemplateId=>wing?79990UL:79989UL;
    public override uint Category=>43;
    public override string ShortName=>wing?"MassacreConflictWing":"MassacreConflict";
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>wing?"MassacreConflict":null;
    /// <summary>INFERRED for a credits option (80001, HackMegaship); a material option answers 1 through the shared path (EVIDENCE).</summary>
    public override byte TurnInU70=>0;
    /// <summary>EVIDENCE: every RPC86 of both runs carried h148 0.</summary>
    public override byte ProgressH148=>0;
    /// <summary>EVIDENCE: RPC84 lists the giver station (no objectives) then the ship.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>EVIDENCE: the RPC86 to the st0/t4 RPC85 (named listeners: giver station, ship) listed the giver station (empty) then the ship.</summary>
    public override bool ProgressEchoesListeners=>true;
    public override bool ProgressListsGiverStation=>true;
    /// <summary>POLICY: an opt-in family stays out of the engineer invite rotation.</summary>
    public override bool EngineerInvite=>false;
    /// <summary>The material option is the family's own (<see cref="Options"/>: its quantity follows the tier), not the shared table's.</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>The conflict is the board system's own; the destination list only names the variables' station.</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;

    private static readonly NativeMissionObjectiveSpec[] objectives=
    [
        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Accepted),
        new(NativeMissionListener.Ship,26,1,Kill,NativeMissionTransition.Progress,Accepted),
        new(NativeMissionListener.Ship,14,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Accepted),
        new(NativeMissionListener.Ship,20,3,NavBeacon,NativeMissionTransition.Progress,Accepted),
        new(NativeMissionListener.Ship,24,4,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress,Accepted,Arming),
        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Arming),
        new(NativeMissionListener.Ship,26,1,Kill,NativeMissionTransition.Progress,Arming),
        new(NativeMissionListener.Ship,14,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Arming),
        new(NativeMissionListener.Ship,20,3,NavBeacon,NativeMissionTransition.Progress,Arming),
        new(NativeMissionListener.Ship,0,4,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress,Arming,Hunting),
        new(NativeMissionListener.Ship,27,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Hunting),
        new(NativeMissionListener.Ship,26,1,Kill,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,14,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Hunting),
        new(NativeMissionListener.Ship,20,3,NavBeacon,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,22,0,Voice,NativeMissionTransition.Progress,Complete,Collect),
        new(NativeMissionListener.Ship,8,1,Inbox,NativeMissionTransition.Progress,Complete),
        new(NativeMissionListener.Ship,13,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Complete),
        new(NativeMissionListener.GiverStation,VisitStationIndex,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Collect),
        new(NativeMissionListener.Ship,13,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Collect),
    ];
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives;

    /// <summary>EVIDENCE: no Timeout after the count is reached (states 10 and 11; their panel carries expiry 0).</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State is Complete or Collect?null:mission.Offer.Expiry;
    public override bool TurnInReady(NativeMission mission)=>mission.State==Collect&&mission.Kills>=mission.Offer.KillCount;
    /// <summary>EVIDENCE q38 = the seconds left on the offer (78/78).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    /// <summary>
    /// POLICY (as 80001): a kill objective of an earlier hunting state (0, 3 or 21) stays valid, because the client fires the key it holds while the reply
    /// that changed the state is in flight. Such a kill counts while the mission hunts and is ignored once the count is reached; no other key of an
    /// earlier state is accepted (the timers in particular).
    /// </summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>
        transition==1&&keyState is Accepted or Arming or Hunting&&mission.State is Accepted or Arming or Hunting or Complete or Collect;
    /// <summary>Kill counting per mission (the client names the mission of each kill), the arming timer's base, the captured state steps.</summary>
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        if(spec.Class==Kill)
        {
            if(mission.State is Complete or Collect)return; // a late kill on a completed mission counts for nothing (and never for another mission)
            mission.Kills=Math.Min(mission.Offer.KillCount,mission.Kills+1);
            if(mission.Kills>=mission.Offer.KillCount)mission.State=Complete;
            return;
        }
        if(spec.Next is not {} next)return; // the nav beacon and the inbox keep the state
        if(next==Arming)mission.TimerBase=now;
        mission.State=next;
    }

    // ---------------------------------------------------------------- conflicts
    internal static string? Signature(IReadOnlyList<NativeMissionWar>? wars)=>wars is not {Count:>0}?null:
        string.Join("|",wars.Select(w=>FormattableString.Invariant($"{w.Type}/{Math.Min(w.First.Id,w.Second.Id)}/{Math.Max(w.First.Id,w.Second.Id)}"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    internal static bool Current(NativeMissionOffer offer,IReadOnlyList<NativeMissionWar> wars)=>
        wars.Any(w=>w.Opponent(offer.GiverFaction)?.Id==offer.DestinationFaction&&offer.ConflictType==(w.Civil?CivilWar:War));

    /// <summary>The board system's active war pairs (<see cref="INativeMissionWorld.Wars"/>) whose two factions its faction table names; others are dropped.</summary>
    internal static IReadOnlyList<NativeMissionWar> Conflicts(INativeMissionWorld world,ulong system)
    {
        var pairs=world.Wars(system);
        if(pairs.Count==0)return [];
        var factions=world.Factions(system)??[];
        var output=new List<NativeMissionWar>();
        foreach(var (type,first,second) in pairs)
        {
            if(type is not ("war" or "civilwar")||first==second)continue;
            if(factions.FirstOrDefault(value=>value.Id==first) is {} a&&factions.FirstOrDefault(value=>value.Id==second) is {} b)output.Add(new(type,a,b));
        }
        return output;
    }
    /// <summary>A faction an offer may name: a minor faction with a plain name the variables and params can carry.</summary>
    private static bool Usable(StarsystemFaction faction)=>!FactionIdentity.IsSuperpower(faction.Id)&&NativeMegashipFamily.Plain(faction.Name);

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY generation: only for a giver in an active war or civil war of the board system with a resolved opponent (<see cref="NativeMissionContext.Conflicts"/>;
    /// nothing is drawn otherwise), <see cref="OffersPerGiver"/> offers, each with: the combat tier from the pooled histogram (<see cref="NativeMissionDifficulty"/>),
    /// the kill counts (<see cref="KillFactor"/>), option 1 = <see cref="PerKill"/> × 0.985..1.015 × kills, the options (<see cref="Options"/>) and the
    /// expiry. The target system is the giver's (distance 0); the variables' destination station is a station of that system, the opponent's when one is
    /// listed (POLICY: official offers named one station for both sides, rule unknown), else the giver's station.
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.Conflicts is not {Count:>0} conflicts||conflicts.FirstOrDefault(value=>value.Opponent(giver.Id) is not null) is not {} war)yield break;
        var opponent=war.Opponent(giver.Id)!;
        if(!Usable(giver)||!Usable(opponent))yield break;
        uint Draw(uint bound)=>bound==0?0:BitConverter.ToUInt32(context.Random(4))%bound;
        var home=context.System&FactionIdentity.SystemMask;
        var local=context.Destinations.Where(value=>(value.System&FactionIdentity.SystemMask)==home&&value.MarketName.Length is >0 and <=128).ToArray();
        var station=local.FirstOrDefault(value=>value.Faction.Id==opponent.Id)??local.FirstOrDefault();
        var cordial=context.Standing is {} standing&&standing(giver.Id)>4;
        for(var i=0;i<OffersPerGiver;i++)
        {
            var tier=NativeMissionDifficulty.CombatTier(BitConverter.ToUInt32(context.Random(4)));
            var (low,high)=KillFactor;var (altLow,altHigh)=AltFactor;
            var factor=low+(int)Draw((uint)(high-low+1));
            var altFactor=Math.Min(factor,altLow+(int)Draw((uint)(altHigh-altLow+1)));
            var kills=(tier+1)*factor;
            var reward=Math.Round(PerKill(tier,cordial)*(1-Jitter+Draw(3_001)/100_000.0)*kills);
            var expiry=context.Now+OfferSecondsMinimum+Draw((uint)OfferSecondsSpread);
            yield return new()
            {
                Family=Key,Expiry=expiry,BaseReward=reward,Options=Options(reward,tier,Draw),KillCount=kills,AltKillCount=(tier+1)*altFactor,CombatRank=tier,
                TargetTag=ConflictTag,ConflictType=war.Civil?CivilWar:War,
                DestinationKind=station?.Kind??NativeMissionDestinationKind.Unknown,DestinationMarket=station?.Market??context.Market,
                DestinationMarketName=station?.MarketName??context.MarketName,DestinationDistance=station?.DistanceLs??context.MarketDistance,
                DestinationSystem=context.System,DestinationSystemName=context.SystemName,DistanceLy=0,
                DestinationFaction=opponent.Id,DestinationFactionName=opponent.Name,DestinationSuperpower=opponent.Superpower,
            };
        }
    }
    /// <summary>
    /// POLICY fit of option 1 per kill, the centre of a ±<see cref="Jitter"/> draw (78 offers, contact rank 3 = Neutral unless noted): solo 56900 + 28000 ×
    /// tier (the official Neutral means by tier 56.9k, 84.8k, 111.0k, 141.6k, 169.5k, 199.1k, 224.4k, 252.3k; ranges 56.2k..58.3k at tier 0, 247.7k..256.8k
    /// at tier 7), × 1.25 at Cordial or better (EVIDENCE ×1.23..×1.27 on 10 Cordial offers); wing 56500 + 13650 × tier (56.4k..57.2k at tier 0,
    /// 152.1k..152.7k at tier 7), × 2.0 at Cordial (EVIDENCE ×1.97..×2.03, 3 offers).
    /// </summary>
    /// <summary>The captured standing factor of <see cref="PerKill"/>: wing x2.0, solo x1.25 at Cordial or better (standing &gt; 4).</summary>
    internal override double CapturedStanding(double standing)=>standing>4?(wing?2.0:1.25):1.0;
    internal double PerKill(int tier,bool cordial)=>wing?(56_500+13_650.0*tier)*(cordial?2.0:1.0):(56_900+28_000.0*tier)*(cordial?1.25:1.0);
    /// <summary>POLICY: the per-kill draw spread (official Neutral offers lie within about ±1.5% of the tier mean, one tier-0 offer at +2.4%).</summary>
    internal const double Jitter=0.015;
    /// <summary>EVIDENCE (78/78): option reputation and influence 0.66 × (tier + 1).</summary>
    internal static double Nominal(int tier)=>Math.Round(0.66*(Math.Clamp(tier,0,8)+1),6);
    /// <summary>
    /// The three options (EVIDENCE shapes, 78 offers): option 1 credits; then a commodity and a reputation boost in drawn order; a material option replaces
    /// one of the two in <see cref="MaterialOdds"/> of the offers, when option 1 pays at least grade 1 (quantity 4 + 2 × tier, the highest grade that fits:
    /// credits option 1 − (10000 + quantity × the grade's unit value), EVIDENCE 58/58; kind by <see cref="MaterialKinds"/>, Raw only at grade 5).
    /// </summary>
    internal List<NativeMissionOption> Options(double reward,int tier,Func<uint,uint> draw)
    {
        var nominal=Nominal(tier);
        var first=new NativeMissionOption{Credits=reward,Reputation=nominal,Influence=nominal,Boost=0};
        var commodity=CommodityOption(reward,nominal,draw);
        var share=0.59+draw(39)/100.0;
        var boosted=Math.Round(Math.Min(MaximumBoosted,Math.Max(MinimumBoosted,nominal+share*reward/100_000)),6);
        var boost=new NativeMissionOption{Credits=Math.Max(MinimumCredits,Math.Round(reward-100_000*(boosted-nominal),6)),Reputation=boosted,Influence=nominal,Boost=1};
        var options=draw(2)==0?new List<NativeMissionOption>{first,commodity,boost}:[first,boost,commodity];
        var (materialShare,materialOf)=MaterialOdds;
        if(draw((uint)materialOf)<materialShare&&Material(reward,tier,nominal,draw) is {} material)options[1+(int)draw(2)]=material;
        return options;
    }
    private static NativeMissionOption? Material(double reward,int tier,double nominal,Func<uint,uint> draw)
    {
        var quantity=MaterialBase+MaterialPerTier*Math.Clamp(tier,0,8);
        var grade=0;
        for(var g=5;g>=1;g--)if(NativeOnFootRewards.ShareBase+quantity*NativeMissionRewards.UnitValue[g]<=reward){grade=g;break;}
        if(grade==0)return null;
        var kinds=MaterialKinds.Where(row=>row.Kind!="Raw"||grade==5).ToArray();
        var kind=NativeMegashipFamily.Weighted(kinds,draw((uint)kinds.Sum(row=>row.Weight)));
        var names=NativeMissionRewards.Materials.Where(row=>row.Kind==kind&&row.Tier==grade).Select(row=>(row.Name,row.Count)).ToArray();
        if(names.Length==0)return null;
        return new()
        {
            Credits=Math.Round(reward-(NativeOnFootRewards.ShareBase+quantity*NativeMissionRewards.UnitValue[grade]),6),Reputation=nominal,Influence=nominal,
            Boost=NativeMissionRewards.MaterialBoost,Microresource=NativeMegashipFamily.Weighted(names,draw((uint)names.Sum(row=>row.Count))),MicroresourceQuantity=quantity,
        };
    }
    /// <summary>The commodity option: the drawn good, else the next of the table that fits; units reduced until option 1 keeps 10000.</summary>
    private static NativeMissionOption CommodityOption(double reward,double nominal,Func<uint,uint> draw)
    {
        var drawn=NativeMegashipFamily.Weighted(Commodities,draw((uint)Commodities.Sum(row=>row.Weight)));
        var start=Array.FindIndex(Commodities,row=>row.Name==drawn);
        var units=CommodityUnitsMinimum+(int)draw(CommodityUnitsMaximum-CommodityUnitsMinimum+1);
        for(var i=0;i<Commodities.Length;i++)
        {
            var name=Commodities[(start+i)%Commodities.Length].Name;var mean=NativeMissionCommodities.Mean(name);
            if(mean<=0)continue;
            var fit=(int)Math.Min(units,Math.Floor((reward-MinimumCredits)/mean));
            if(fit>=1)return new(){Credits=Math.Truncate(reward-fit*mean),Reputation=nominal,Influence=nominal,Boost=3,Commodity=name,CommodityQuantity=fit};
        }
        // No good fits (never at the official reward scale): an influence boost instead (POLICY, as the megaship families).
        return new(){Credits=MinimumCredits,Reputation=nominal,Influence=Math.Round(nominal+MinimumBoosted,6),Boost=2};
    }
    /// <summary>
    /// Test mode: the test-mode expiry and <see cref="NativeMissionTestMode.MassacreKills"/> kills (#altkillcount at most that); every option's credits scale
    /// by the kill ratio (at least 10000; quantities and boosts kept), so option 1 stays the offer's own per-kill rate times the new count.
    /// </summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(offer.KillCount>0&&offer.KillCount!=NativeMissionTestMode.MassacreKills)
        {
            var ratio=(double)NativeMissionTestMode.MassacreKills/offer.KillCount;
            offer.KillCount=NativeMissionTestMode.MassacreKills;offer.AltKillCount=Math.Clamp(offer.AltKillCount,1,offer.KillCount);
            offer.BaseReward=Math.Round(offer.BaseReward*ratio);
            for(var i=0;i<offer.Options.Count;i++)
                offer.Options[i].Credits=i==0?offer.BaseReward:Math.Max(MinimumCredits,Math.Round(offer.Options[i].Credits*ratio));
        }
        return true;
    }

    // ---------------------------------------------------------------- offer text
    private static string Count(int value)=>value.ToString(CultureInfo.InvariantCulture);
    /// <summary>EVIDENCE order (78/78): the options, the target faction (1, flag 1; this key's case), the kills (4, flag 1), the system with distance 0 (39),
    /// the £ record (22), time left, the combat rank; the wing adds the captured 66/67 records (14/14).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..NativeMegashipFamily.OptionParams(offer),
        new("$MissionUtil_Contract_Target_Faction;",offer.DestinationFactionName,1,1),
        new("$MissionUtil_Contract_Kills_Required;",Count(offer.KillCount),4,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),
        ..(wing?new EdServerMissionParam[]{new("","MissionUtil_Contract_WingRecommended",66,0),new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0)}:[]),
    ];
    /// <summary>EVIDENCE: the official variable list (78/78, in order, the repeated #startStationSystemName included); #altFactionToKill names the giver.</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#killcount={Count(offer.KillCount)}:#altkillcount={Count(offer.AltKillCount)}:#minorFaction={offer.GiverName}:#factionToKill={offer.DestinationFactionName}"
        +$":#altFactionToKill={offer.GiverName}:#AltDestinationStationSystemName={offer.DestinationSystemName}:#startStationName={offer.GiverMarketName}"
        +$":#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
        +$":#NewDestinationStationSystemName={offer.DestinationSystemName}"+Contact(offer);

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:
                // EVIDENCE: #27 the expiry (kind 1); #24 time 0 kind 0 (state 0); #0 entering state 3 + 60 s (kind 1).
                return spec.Index switch
                {
                    24=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
                    0=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,mission.TimerBase+ArmingSeconds),1),
                    _=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry),1),
                };
            // EVIDENCE: the opponent, the "Conflict" tag, the giver (the client's grouping key), scope [the conflict system].
            case Kill:return new EdServerMissionBitWriter().U64(offer.DestinationFaction).Text(ConflictTag).U64(offer.GiverFaction).Count(1).U64(offer.DestinationSystem).ToBitField();
            case NavBeacon:return new EdServerMissionBitWriter().Count(1).U64(offer.DestinationSystem).ToBitField();
            case Voice:return new EdServerMissionBitWriter().ToBitField();
            case Inbox:return CollectInbox(mission,spec);
            case EdServerMissionObjectiveCodec.Panel:return spec.Index==14?HuntingPanel(mission):CollectPanel(mission);
            case EdServerMissionObjectiveCodec.VisitStation:
                // INFERRED (megaship/sightseeing shape): kind 2, the option records, the giver's contact, the captured constant fields.
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Params=[..NativeMegashipFamily.OptionParams(offer)],Kind=2,Category=Category,StationFaction=offer.GiverFaction,
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("War massacre objective class is not served.");
        }
    }
    /// <summary>EVIDENCE the route back (inbox and panel#13): GOTO_STATION 38 (the giver as "$MissionUtil_Station"; the plain key, captured at a megaship
    /// giver; other kinds the shared label rule), the giver market (23), the giver system (39, 22).</summary>
    private static EdServerMissionParam[] ReturnTo(NativeMissionOffer offer)=>
    [
        new(offer.GiverDestinationKind==NativeMissionDestinationKind.MegaShip?"$MISSIONUTIL_CONTRACT_GOTO_STATION;"
                :NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),
            $"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
        new("",$"{offer.GiverMarket.ToString(CultureInfo.InvariantCulture)}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
        new("",$"{offer.GiverSystem.ToString(CultureInfo.InvariantCulture)}:{offer.GiverSystemName}",22,0),
    ];
    private static EdServerMissionParam Associate(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1);
    /// <summary>EVIDENCE panel#14 (states 0, 3, 21): the options, the target type (the opponent's name, type 1, flag 1), the kills made (2, flag 1), the system
    /// (39, 22 "address:name"), time left, the associate (the giver); systems [the conflict system], no markets; catalogue tail (0, [], 0, 0, 2, 0, "").</summary>
    private EdServerMissionBitField HuntingPanel(NativeMission mission)
    {
        var offer=mission.Offer;
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=TemplateFor(offer),Expiry=(ulong)Math.Max(0,offer.Expiry),MissionId=mission.MissionId,Category=Category,ShortName=ShortName,
            Params=
            [
                ..NativeMegashipFamily.OptionParams(offer),
                new("$MissionUtil_Contract_Target_Type;",offer.DestinationFactionName,1,1),
                new("$MissionUtil_SidePanel_Kills_Made;",$"$MissionUtil_SidePanel_Kills_Made_Value:#KillsMade=&{Count(mission.Kills)}:#TotalKills=&{Count(offer.KillCount)};",2,1),
                new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),
                new("",$"{offer.DestinationSystem.ToString(CultureInfo.InvariantCulture)}:{offer.DestinationSystemName}",22,0),
                TimeLeft(offer.Expiry),Associate(offer),
            ],
            Systems=[offer.DestinationSystem],Tail=new(0,[],false,false,2,0,""),
        });
    }
    /// <summary>EVIDENCE panel#13 (states 10, 11): "_CollectReward_description", expiry 0, the options, the route back, three optional rewards (45, flag 1,
    /// 0.000000), the associate; systems [the conflict system, the giver system], markets [the giver market]; the same tail.</summary>
    private EdServerMissionBitField CollectPanel(NativeMission mission)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        EdServerMissionParam optional=new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Description=template+"_CollectReward_description",Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,
            Params=[..NativeMegashipFamily.OptionParams(offer),..ReturnTo(offer),optional,optional,optional,Associate(offer)],
            Systems=[offer.DestinationSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Tail=new(0,[],false,false,2,0,""),
        });
    }
    /// <summary>EVIDENCE inbox#8: the mission, the objective index, "_CollectRewardInbox_001" with the route back, the category, title and name keys, the
    /// giver contact (seed, avatar, title) and giver record, then a u32 unique per mail (meaning unknown; POLICY from the offer hash) and "".</summary>
    private EdServerMissionBitField CollectInbox(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);var key=template+"_CollectRewardInbox_001";var words=ContactWords(offer);
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(spec.Index).Text(key).Params(ReturnTo(offer));
        w.U64(Category).Text(key+"_Title").Text(template+"_Name").Bool(false).Bool(false);
        w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32((offer.Hash^0x2C1B_3C6Du)&0x7FFF_FFFF).Text("").ToBitField();
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE (both turn-ins): the giver up first, then the opponent down (in the conflict system).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
    [
        (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
        (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,true),
    ];
    /// <summary>INFERRED (the captured 80001 abandons): the giver alone.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
