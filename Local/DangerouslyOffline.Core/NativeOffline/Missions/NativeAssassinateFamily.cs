using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Assassinate (template 79936, category 41, short name "Assassination"): kill one named pirate in a nearby system, then collect the
/// reward at the giver. Captured end to end once (private corpus run, MISSIONS.md "Assassinate"); the offer rules come from 34 official offers.
/// <para>States (PROVEN chain): 0 accepted → (InstantProgress, issued only to a ship listener in the target system) 26 hunting →
/// (PlayerAssassinatesShip) 4 killed → (ObjectiveCompleteVoiceNotification) 16 collect → VisitStation at the giver = turn-in (RPC87).
/// TrafficOverride and PlayerEventOverride transitions keep state 26. After the kill the mission has no Timeout and its panel expiry is 0.</para>
/// <para>The target NPC is spawned by the client (resource claim "pirates&lt;n&gt;&lt;name&gt;", see LocalResourceClaimAuthority); its name is generated
/// client-side from pilotName1's seed, which is also the PlayerAssassinatesShip target id.</para>
/// <para>Not sealed: the INFERRED wing template 79953 (<see cref="NativeAssassinationWingFamily"/>) reuses this graph with its own identity and
/// offer tail.</para>
/// </summary>
internal class NativeAssassinateFamily:NativeMissionFamily
{
    /// <summary>EVIDENCE: the fit doubles at Cordial or better (standing &gt; 4; the illegal and state variants multiply their own fit the same way).</summary>
    internal override double CapturedStanding(double standing)=>standing>4?2.0:1.0;
    internal const uint Hunting=26,Killed=4,Collect=16;
    internal const string PirateLord="PirateLord";
    /// <summary>The captured target ship of a rank-0 pirate lord (TrafficOverride spawn profile "PirateLordMaint" + ship). POLICY for other ranks.</summary>
    internal const string TargetShip="CobraMKIII";
    internal const string InstantProgress="InstantProgress",Assassinated="PlayerAssassinatesShip",Escaped="PlayerFailsToAssassinateShip",
        Traffic="TrafficOverride",PlayerEvent="PlayerEventOverride",VoiceNotification="ObjectiveCompleteVoiceNotification",Inbox="InboxMessage";
    /// <summary>Faction tag → the prefix of the client's target spawn resource (captured "pirates" for PirateLord). Other tags are not offered.</summary>
    internal static readonly IReadOnlyDictionary<string,string> SpawnPrefixes=new Dictionary<string,string>(StringComparer.Ordinal){[PirateLord]="pirates"};
    internal static readonly string[] CombatRanks=["Harmless","Mostly_Harmless","Novice","Competent","Expert","Master","Dangerous","Deadly","Elite"];
    /// <summary>Commodity rewards seen in official assassination offers (CARGO_TYPE_REWARD). POLICY: one is drawn per offer.</summary>
    internal static readonly string[] RewardCommodities=["MicroControllers","ArticulationMotors","NeofabricInsulation","CoolingHoses","Nanobreakers","ModularTerminals","ReactiveArmour","HydrogenFuel","Scrap"];
    internal const ulong OfferSeconds=86_400;

    public override string Key=>"Assassinate";
    public override string Template=>"Mission_Assassinate";
    public override ulong TemplateId=>79936;
    public override uint Category=>41;
    public override string ShortName=>"Assassination";
    public override byte TurnInU70=>0;
    public override byte ProgressH148=>0;
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,23,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,41,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,31,2,InstantProgress,NativeMissionTransition.Progress,0,Hunting),
        new(NativeMissionListener.Ship,33,0,Assassinated,NativeMissionTransition.Progress,Hunting,Killed),
        new(NativeMissionListener.Ship,23,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Hunting),
        new(NativeMissionListener.Ship,40,2,Escaped,NativeMissionTransition.Fail,Hunting),
        new(NativeMissionListener.Ship,41,3,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Hunting),
        new(NativeMissionListener.Ship,43,4,Traffic,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,36,5,PlayerEvent,NativeMissionTransition.Progress,Hunting),
        new(NativeMissionListener.Ship,30,0,VoiceNotification,NativeMissionTransition.Progress,Killed,Collect),
        new(NativeMissionListener.Ship,16,1,Inbox,NativeMissionTransition.Progress,Killed),
        new(NativeMissionListener.Ship,24,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Killed),
        new(NativeMissionListener.GiverStation,47,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Collect),
        new(NativeMissionListener.Ship,24,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Collect),
    ];

    /// <summary>
    /// The giver states with an official legal state name (EVIDENCE: `Mission_Assassinate_Legal_CivilWar` (raw board 2026-10-31) and
    /// `_Legal_War` (4 offers on the board of 2026-11-05); both have the complete client localisation set of `Mission_Assassinate_Legal_Corporate`,
    /// build 334925, 59 keys, checked 2026-11-05). INFERENCE: their template id (79936 by name; the wing 79953, which shares 79936's names and
    /// inherits this rule, may carry them too).
    /// </summary>
    internal static readonly string[] StateNames=["War","CivilWar"];
    /// <summary>PROVEN 34/34: Corporate givers offer the "_Legal_Corporate" variant, the others (Democracy captured) the base template. POLICY: a
    /// giver in a state of <see cref="StateNames"/> offers "_Legal_&lt;state&gt;" first (state before government, as the DeliveryWing names).</summary>
    public override string? PlacedStateName(NativeMissionOffer offer)=>StateTemplate("Mission_Assassinate_Legal",offer,StateNames);
    public override string TemplateFor(NativeMissionOffer offer)=>offer.StateName
        ??(Government(offer.GiverGovernment)=="Corporate"?"Mission_Assassinate_Legal_Corporate":Template);
    public override long? ExpiryOf(NativeMission mission)=>mission.State is Killed or Collect?null:mission.Offer.Expiry;
    /// <summary>The state-0 InstantProgress is issued only to a ship listener in the target system (captured: absent from the RPC84 ship
    /// listener in the giver system, present in the RPC90 of the target system's supercruise listener).</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        spec.Class!=InstantProgress||ListenerSystem(listener) is {} system&&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask);
    /// <summary>The system address that ends a player listener (ship "…:&lt;ship&gt;-&lt;mode&gt;:&lt;system&gt;", on foot "…:&lt;cmdr&gt;:&lt;system&gt;", SRV
    /// "…:&lt;cmdr&gt;:Vehicle:&lt;system&gt;"; all three CONFIRMED), else null.</summary>
    internal static ulong? ListenerSystem(string listener)=>NativeMissionServices.IsPlayerListener(listener)
        &&ulong.TryParse(listener[(listener.LastIndexOf(':')+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out var system)?system:null;

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation. The target system is one of the courier destination candidates in another system (official targets were
    /// 4..8 ly away); the target faction is an Anarchy faction there when the pack lists one, else a market controller there. Up to two offers
    /// per giver, with distinct target systems.
    /// <para>Rules from 34 official offers: option 1 credits = trunc(1.1·#Reward + 10000) (PROVEN 34/34); base reputation = influence =
    /// 0.66 × (combat rank requirement + 1) (PROVEN 34/34); TargetType PirateLord, AltTargetType Informant (34/34); time limit 86400 s.
    /// #Reward (rank 0) ≈ 151k..155k, doubled when the commander's standing with the giver is Cordial or better (PROVEN pattern: 13 rank-0
    /// offers, ×2.0 at standings 11.1..27.3, ×1 at no standing or −26.4); rank r adds ≈ 104k per rank (POLICY fit).</para>
    /// <para>Option layout follows the captured mission: 1 credits (boosted), 2 reputation (boosted ×9.1, 10000 credits), 3 a commodity
    /// (36..63 units) plus 10000 + 0.25·#Reward credits. Option 2/3 values are POLICY.</para>
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var targets=context.Destinations.Where(value=>TargetSystem(context,value.System)&&value.Faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(value.Faction.Id)
            &&value.Faction.Name.Length is >0 and <=128).GroupBy(value=>value.System).Select(group=>group.First()).ToArray();
        if(targets.Length==0)yield break;
        var start=(int)(BitConverter.ToUInt32(context.Random(4))%(uint)targets.Length);
        var cordial=context.Standing is {} standing&&standing(giver.Id)>4;
        for(var i=0;i<2&&i<targets.Length;i++)
        {
            var target=targets[(start+i)%targets.Length];
            // A pirate lord belongs to an anarchic faction of the target system when the pack lists one (the captured target was a pirate
            // "Crew" faction, not the controller); otherwise the controller of a market there.
            if(context.SystemFactions?.Invoke(target.System).Where(value=>Government(value.Government)=="Anarchy"&&value.Faction.Id!=giver.Id
                &&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128).Select(value=>value.Faction).FirstOrDefault() is {} pirates)
                target=target with{Faction=pirates};
            // INFERRED tier (NativeMissionDifficulty): the requirement is a per-offer tier taken from the reward jitter draw, not the commander's
            // rank; the POLICY reward slope, the reputation and the merc coins follow it (official rewards rise with the tier).
            var draw=BitConverter.ToUInt32(context.Random(4));
            var rank=Tier(draw/4_000);
            var reward=(151_000+104_000*rank+draw%4_000)*(cordial?2.0:1.0);
            var commodity=RewardCommodities[BitConverter.ToUInt32(context.Random(4))%(uint)RewardCommodities.Length];
            var quantity=36+(int)(BitConverter.ToUInt32(context.Random(4))%28);
            var seeds=Enumerable.Range(0,3).Select(_=>1+BitConverter.ToUInt32(context.Random(4))%3_000_000).ToList();
            yield return new()
            {
                Family=Key,Expiry=context.Now+(long)OfferSeconds,BaseReward=reward,Options=Options(reward,rank,commodity,quantity),
                DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
                DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
                DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,
                TargetTag=PirateLord,PilotSeeds=seeds,CombatRank=rank,
            };
        }
    }
    internal static List<NativeMissionOption> Options(double reward,int rank,string commodity,int quantity)
    {
        var nominal=Math.Round(0.66*(rank+1),6);
        return
        [
            new(){Credits=Math.Truncate(1.1*reward+10000),Reputation=nominal,Influence=nominal,Boost=0},
            new(){Credits=10000,Reputation=Math.Round(nominal*9.1,2),Influence=nominal,Boost=1},
            new(){Credits=Math.Round(10000+0.25*reward),Reputation=nominal,Influence=nominal,Boost=3,Commodity=commodity,CommodityQuantity=quantity},
        ];
    }
    /// <summary>The reward option block in the captured order (offer, panel and VisitStation params).</summary>
    private static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
    {
        string V(double value,int option,bool boosted)=>$"{F6(value)}+{option}+{(boosted?1:0)}";
        var state=NativeMissionFamily.StateEffect(offer);
        for(var i=0;i<offer.Options.Count;i++)
        {
            var o=offer.Options[i];var n=i+1;
            var reward=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_REWARD;",V(o.Credits,n,o.Boost==0),3,0);
            var effect=new EdServerMissionParam("$MissionUtil_State_Effect;",$"{state}+{n}+0",36,0);
            var rep=new EdServerMissionParam("$MissionUtil_Reputation_Effect;",V(o.Reputation,n,o.Boost==1),34,0);
            var inf=new EdServerMissionParam("$MissionUtil_Influence_Effect;",V(o.Influence,n,o.Boost==2),35,0);
            EdServerMissionParam[] ordered=o.Boost switch
            {
                1=>[rep,reward,effect,inf],
                3=>[new("$MISSIONUTIL_CONTRACT_CARGO_TYPE_REWARD;",$"{o.Commodity},${o.Commodity}_Name; ({o.CommodityQuantity}) +{n}+1",43,0),
                    new("",$"{o.CommodityQuantity}+{n}+1+0+{o.Commodity}",49,0),reward,effect,rep,inf],
                NativeMissionRewards.MaterialBoost=>[..NativeMissionRewards.MaterialRecords(o,n),reward,effect,rep,inf],
                _=>[reward,effect,rep,inf],
            };
            foreach(var p in ordered)yield return p;
        }
    }
    private static uint Seed(NativeMissionOffer offer)=>offer.PilotSeeds.Count>0?offer.PilotSeeds[0]:throw new InvalidDataException("Assassination offer without a target seed.");
    private static EdServerMissionParam TargetSeed(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Assassination_Target;",Seed(offer).ToString(CultureInfo.InvariantCulture),20,1);
    /// <summary>The offer's combat tier from a draw (<see cref="NativeMissionDifficulty.CombatTier"/>); the wing-Elite template overrides it.</summary>
    protected virtual int Tier(uint draw)=>NativeMissionDifficulty.CombatTier(draw);
    /// <summary>Whether the type 10 "+b" combat-rank param closes the offer: from the tier, <see cref="NativeMissionDifficulty.AssassinateEliteHintTier"/> (EVIDENCE at 0..3 and 5..7, INFERRED at 4).
    /// The wing template emits it itself after its wing hints.</summary>
    protected virtual bool EliteHint(NativeMissionOffer offer)=>offer.CombatRank>=NativeMissionDifficulty.AssassinateEliteHintTier;
    internal static readonly EdServerMissionParam EliteHintParam=new("$MissionUtil_Contract_Required_Combat_Rank;","+b",10,0);
    internal static EdServerMissionParam RequiredCombatRank(int rank)
    {
        var n=Math.Clamp(rank,0,8);
        return new("$MissionUtil_Contract_Required_Combat_Rank;",$"g+$MissionUtil_Combat_Rank_{CombatRanks[n]};+{n}",13,0);
    }
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..OptionParams(offer),
        TargetSeed(offer),
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        TimeLeft(offer.Expiry),
        RequiredCombatRank(offer.CombatRank),
        new("","Mission_HostileShips_Warning",41,0),
        new("","Mission_DiscoveryScanner_Tip",40,0),
        new("","Mission_FSDInterdictor_Tip",40,0),
        ..(EliteHint(offer)?[EliteHintParam]:Array.Empty<EdServerMissionParam>()),
    ];
    /// <summary>The captured variable list (34/34 official offers and the RPC84 s1). ContactSystem and NewDestinationStationSystemName name
    /// alternative-branch systems the served chain never uses: POLICY the target and giver systems.</summary>
    public override string Variables(NativeMissionOffer offer)
    {
        string Seed(int i)=>offer.PilotSeeds.Count>i?offer.PilotSeeds[i].ToString(CultureInfo.InvariantCulture):"0";
        return $":#TargetType=$MissionUtil_FactionTag_{offer.TargetTag};:#AltTargetType=$MissionUtil_FactionTag_Informant;:#minorFaction={offer.GiverName}"
            +$":#factionToKill={offer.DestinationFactionName}:#altFactionToKill={offer.GiverName}"
            +$":#pilotName1=pilotNameSeed+{Seed(0)}+SeedEnd:#pilotName2=pilotNameSeed+{Seed(1)}+SeedEnd:#pilotName3=pilotNameSeed+{Seed(2)}+SeedEnd"
            +$":#Reward={F6(offer.BaseReward)}:#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
            +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
            +$":#altDestinationStationName={offer.GiverMarketName}:#altDestinationStationSystemName={offer.GiverSystemName}"
            +$":#ContactSystem={offer.DestinationSystemName}:#NewDestinationStationSystemName={offer.GiverSystemName}"
            +(RepeatsAltSystem?$":#altDestinationStationSystemName={offer.GiverSystemName}":"")+Contact(offer);
    }
    /// <summary>Captured: every 79936 offer repeats altDestinationStationSystemName after NewDestinationStationSystemName; no 79953 offer does.</summary>
    protected virtual bool RepeatsAltSystem=>true;
    /// <summary>Captured q38 = 86400 in every official assassination offer. A test-mode offer shows the time it really has left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>offer.TestMode?(ulong)Math.Max(0,offer.Expiry-now):OfferSeconds;
    /// <summary>Test mode: the nearest other system (<see cref="NativeMissionTestTarget.System"/>); one target as always; the expiry.</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context){TestExpiry(offer,settings,context);return true;}

    // ---------------------------------------------------------------- objectives (layouts of the captured run, catalogue grammars)
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)=>Objective(mission,spec,"");
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec,string listener)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        var targetSuperpower=offer.DestinationSuperpower==0?FactionIdentity.Independent:offer.DestinationSuperpower;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1);
            case InstantProgress or VoiceNotification:return new EdServerMissionBitWriter().ToBitField();
            case Assassinated:return new EdServerMissionBitWriter().U32(Seed(offer)).Count(0).Bool(false).ToBitField();
            case Escaped:return new EdServerMissionBitWriter().U32(Seed(offer)).Bool(false).ToBitField();
            case Traffic:
            {
                // Captured: one spawn record for a supercruise listener, none for normal space.
                var w=new EdServerMissionBitWriter();
                var supercruise=listener.Contains("-supercruise:",StringComparison.Ordinal);
                w.Count(supercruise?1:0);
                if(supercruise)
                    w.U64(mission.MissionId).U32(Seed(offer)).Text("PirateLordMaint"+TargetShip).U64(offer.DestinationFaction)
                        .Text(NativeMissionTextProbe.SpawnFactionText(offer,offer.DestinationFactionName))
                        .U64(targetSuperpower).U32(1).U32(0).U32(BitConverter.SingleToUInt32Bits(1f)).Text("").Bool(false).Bool(false).Bool(false);
                // The second u64 was a process-local value in both captures (meaning unknown): the target system is written instead. i64 94 as captured.
                w.U64(mission.MissionId).U64(offer.DestinationSystem).U64(0).U64(0).U64(94).Count(1).U64(offer.DestinationSystem);
                return w.ToBitField();
            }
            case PlayerEvent:
                return new EdServerMissionBitWriter().Count(1).Text("piratelord1_playerevent").U32(BitConverter.SingleToUInt32Bits(5f)).Count(1)
                    .Text("AssTarget").U64(offer.DestinationFaction).Text(NativeMissionTextProbe.SpawnFactionText(offer,offer.DestinationFactionName))
                    .U64(targetSuperpower).U32(1).U64(mission.MissionId)
                    .U32(Seed(offer)).Text("").U32(0).Bool(false).Bool(false).U32(uint.MaxValue)
                    .U64(mission.MissionId).Count(1).U64(offer.DestinationSystem).Bool(false).ToBitField();
            case Inbox:
            {
                var w=new EdServerMissionBitWriter();
                var (body,title)=NativeMissionTextProbe.Inbox(offer,template+"_CollectRewardInbox_001",template+"_CollectRewardInbox_001_Title");
                w.U64(mission.MissionId).U32(16).Text(body).Params(GiverRoute(offer));
                w.U64(Category).Text(title).Text(template+"_Name").Bool(false).Bool(false);
                w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
                AvatarRecord(w,offer);
                // A u32 that is unique per mission in the capture (meaning unknown): a value derived from the offer hash.
                return w.U32(offer.Hash|0x8000_0000).Text("").ToBitField();
            }
            case EdServerMissionObjectiveCodec.Panel when mission.State is Killed or Collect:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=template,Description=NativeMissionTextProbe.PanelDescription(offer,template+"_CollectReward_description"),Expiry=0,MissionId=mission.MissionId,
                    Params=[..OptionParams(offer),..GiverRoute(offer),..Optional()],
                    Systems=[offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.Panel:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=template,Description=NativeMissionTextProbe.PanelDescription(offer,template+"_Beacon_description"),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        ..OptionParams(offer),TargetSeed(offer),new("$MissionUtil_Contract_BodyAddress;",",0",33,0),
                        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),
                        new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),TimeLeft(offer.Expiry),
                    ],
                    Systems=[offer.DestinationSystem],Markets=[],Category=Category,Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=template,Params=[..OptionParams(offer),..Optional()],Kind=2,Category=Category,StationFaction=offer.GiverFaction,
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Assassination objective class is not served.");
        }
    }
    /// <summary>Panel bits after the category: the u32 at catalogue field 13 is 3 in every captured assassination panel (courier 9, donation 0).</summary>
    private static readonly BigInteger PanelFlags=new BigInteger(3)<<47;
    private static EdServerMissionParam[] Optional()=>
        [new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1)];
    /// <summary>The route back to the giver (captured type-38 station form, then market, system name and system).</summary>
    private static EdServerMissionParam[] GiverRoute(NativeMissionOffer offer)=>
    [
        new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
        new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
    ];
    /// <summary>The catalogue avatar record (u64, str, u32, u64, i32, u32, str, u32, bool, bool, str) with the contact words of VisitStation.</summary>
    private static void AvatarRecord(EdServerMissionBitWriter w,NativeMissionOffer offer)
    {
        var words=ContactWords(offer);
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>Target faction tags that make the mission a pirate kill (mercenary work, NativeMercCoinPolicy). The offer's TargetTag is
    /// fixed at generation and is the same for the base and the "_Legal_Corporate" template.</summary>
    internal static readonly IReadOnlySet<string> PirateTags=new HashSet<string>(StringComparer.Ordinal){PirateLord};
    internal static bool PirateTarget(NativeMissionOffer offer)=>PirateTags.Contains(offer.TargetTag);
    /// <summary>A pirate-lord kill pays merc coins on its turn-in, scaled by the offer's combat rank (NativeMercCoinPolicy.PirateMission).</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>
        PirateTarget(mission.Offer)?policy.PirateMission(mission.Offer.CombatRank):0;
    /// <summary>Captured RPC87: [target faction (down: u8 4, EP_down, effect type 4, −reputation/−influence), giver (up)].</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
    [
        (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,true),
        (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
    ];
    /// <summary>POLICY (no assassination abandon or failure captured): the giver alone is penalised, as for a donation.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
