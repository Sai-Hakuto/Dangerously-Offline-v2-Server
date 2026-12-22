using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>A far system as the host lists it: every populated system of the carrier route catalogue.</summary>
internal readonly record struct NativeLongRangeSystem(ulong Address,string Name,double X,double Y,double Z);
/// <summary>The destination source of the long-distance expedition (server.json online.economy.passengerLongRange). Systems: the far candidates, or null while the catalogue is not ready.</summary>
internal sealed record NativeLongRangeOptions(Func<IEnumerable<NativeLongRangeSystem>?> Systems);
/// <summary>A far destination of one offer: system, name and the distance from the giver.</summary>
internal sealed record NativeLongRangeChoice(ulong System,string SystemName,double DistanceLy);

/// <summary>
/// The far-system view of one board (PASSENGER-ROUTES.md section 6): the candidates by distance band, read once from <see cref="NativeLongRangeOptions"/> and only when the family is enabled, with no draw until
/// the family asks. Bands come from the official distance histogram (57 offers); our catalogue only has populated systems, so an empty band falls to a nearer one.
/// </summary>
internal sealed class NativeLongRangeBoard
{
    /// <summary>EVIDENCE: the distance bands of the 57 official offers (min ly, max ly, offers); POLICY: uniform within a band and, where the catalogue has none, the nearest lower band.</summary>
    internal static readonly (double Minimum,double Maximum,int Weight)[] Bands=[(1_000,3_000,11),(3_000,8_000,7),(8_000,16_000,10),(16_000,22_000,11),(22_000,26_000,7),(26_000,60_000,11)];
    /// <summary>POLICY: the hubs that offer the template more often (LORE, PASSENGER-ROUTES.md "Sothis - Ceos"): two offers per giver. Only with passengerRoutes on.</summary>
    internal static readonly string[] HubKeys=["sothis","ceos"];
    /// <summary>POLICY: when any band holds at least this many systems, a band with fewer is treated as empty, so one remote system (the single populated system past 26,000 ly in the 2026-10-29 pack) cannot take a whole band's share.</summary>
    internal const int MinimumBandSystems=5;
    private readonly NativeLongRangeChoice[][] bands;
    internal bool Hub{get;}
    private NativeLongRangeBoard(NativeLongRangeChoice[][] bands,bool hub){this.bands=bands;Hub=hub;}

    internal static NativeLongRangeBoard? Build(NativeLongRangeOptions options,INativeMissionWorld world,SystemEconomy here,Func<ulong,bool>? locked=null)
    {
        // A null view: the catalogue is not ready or the giver has no coordinates, so this board has no far systems (and test mode, which reads no bands, also stays off).
        if((here.Coords??world.Coordinates(here.Address)) is not {} origin||options.Systems() is not {} systems)return null;
        var sets=Bands.Select(_=>new List<NativeLongRangeChoice>()).ToArray();
        var home=here.Address&FactionIdentity.SystemMask;
        foreach(var system in systems)
        {
            if((system.Address&FactionIdentity.SystemMask)==home||system.Name.Length is 0 or >128)continue;
            var ly=Math.Round(Math.Sqrt((system.X-origin.X)*(system.X-origin.X)+(system.Y-origin.Y)*(system.Y-origin.Y)+(system.Z-origin.Z)*(system.Z-origin.Z)),6);
            if(!double.IsFinite(ly)||ly<Bands[0].Minimum||locked?.Invoke(system.Address)==true)continue;
            var band=Array.FindLastIndex(Bands,value=>ly>=value.Minimum);
            sets[band].Add(new(system.Address,system.Name,ly));
        }
        if(sets.Any(set=>set.Count>=MinimumBandSystems))foreach(var set in sets)if(set.Count<MinimumBandSystems)set.Clear();
        // POLICY: LORE hubs only count when the route network itself is on, so passengerRoutes off keeps this board's offer count at the base share.
        var hub=world.PassengerRoutes is {} routes&&HubKeys.Any(key=>routes.Table.Hub(key)?.Address==home);
        return new(sets.Select(set=>set.ToArray()).ToArray(),hub);
    }
    /// <summary>One destination: a band by the official weights (an empty band falls to the nearest lower non-empty band, else the nearest higher), then a system of that band.</summary>
    internal NativeLongRangeChoice? Pick(Func<uint,uint> draw)
    {
        var pick=(int)draw((uint)Bands.Sum(value=>value.Weight));
        var at=0;for(var index=0;index<Bands.Length;index++){if(pick<Bands[index].Weight){at=index;break;}pick-=Bands[index].Weight;at=index+1;}
        foreach(var index in Enumerable.Range(0,at+1).Reverse().Concat(Enumerable.Range(at+1,Bands.Length-at-1)))
            if(bands[index].Length>0)return bands[index][draw((uint)bands[index].Length)];
        return null;
    }
}

/// <summary>
/// Mission_LongDistanceExpedition (template 80093, category 38, short name "LongDistanceExpedition"): a passenger lounge contract that flies Explorer VIPs to a far system and brings them back; the reward is
/// paid at the giver on return (official text: "You will receive your payment when you return"; "Return ... to $#StartStationName"; destinationstationsystemname = the giver 57/57; goto type 39 only). No official
/// accepted run exists, so this family is INFERRED from Sightseeing (the one passenger template with a return-to-giver graph of its own run, sharing the record tail, type 55, the exploration-rank param, the
/// Explorer trait list, Route_Tip and the inbox key set). PASSENGER-ROUTES.md section 6 lists EVIDENCE, INFERRED and POLICY.
/// <para>Graph: 0 (travel) Timeout t0, panel#6 t1, InstantProgress#51 t2 issued only to a ship listener in the destination system, PlayerDies, Arrived → 32 (visited: LocationVisitedGoHome_Inbox#29, voice, return panel#30)
/// → 33 (return: panel#30, VisitStation#31 at the giver = turn-in, Timeout, PlayerDies, Arrived). Sightseeing's scan, crime and damage objectives are left out (their effect is not modelled).</para>
/// </summary>
internal sealed class NativeLongRangePassengerFamily:NativePassengerFamily
{
    /// <summary>Its own expedition price: no far-star bonus, no planetary premium.</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>1.0;
    internal const int Pass=20;
    internal const uint Visited=32,Return=33;
    /// <summary>EVIDENCE (57/57): mission length and offer time limit (q38 2,419,200 s, not a countdown).</summary>
    internal const long ExpeditionSeconds=28*86_400;
    /// <summary>EVIDENCE (57/57 offers, 19 giver factions): the option state effect is "Boom" whatever the giver's state; those factions' other templates also say Boom on 1,770 of 1,787 offers.</summary>
    internal const string EffectState="Boom";
    private const string Instant=NativeSightseeingFamily.Instant,Voice=NativeSightseeingFamily.Voice,Explorer="Explorer";
    /// <summary>POLICY: chance per giver of one offer away from a hub; EVIDENCE: 57 of 361 lounge offers (16%), present at every sampled lounge.</summary>
    internal const uint GiverOfferPerMille=400;
    /// <summary>EVIDENCE (57 offers): passenger counts 2..8, cabin classes 1..3, exploration tiers 2..8 (0, 1 never seen) with their offer counts; base variant and state names.</summary>
    internal static readonly (int Count,int Weight)[] Counts=[(2,3),(3,8),(4,10),(5,10),(6,5),(7,12),(8,9)];
    internal static readonly (int Class,int Weight)[] Classes=[(1,7),(2,31),(3,19)];
    internal static readonly int[] TierWeights=[0,0,26,8,7,2,5,5,4];
    internal static readonly (string Name,int Weight)[] Names=[("Mission_LongDistanceExpedition",31),("Mission_LongDistanceExpedition_Explorer_Expansion",24),("Mission_LongDistanceExpedition_Explorer_Boom",2)];

    public override string Key=>"LongDistanceExpedition";
    /// <summary>Its own graph returns to the giver: the war only clears its fail mask (docs/TW-WAR-BOARDS-SPEC.md 16.3).</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    public override string Template=>"Mission_LongDistanceExpedition";
    public override ulong TemplateId=>80093;
    public override uint Category=>38;
    public override string ShortName=>"LongDistanceExpedition";
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Sightseeing";
    public override bool EngineerInvite=>false;
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    public override bool ProgressListsGiverStation=>true;
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(false,true);
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    protected override string RecordTail(NativeMissionOffer offer)=>"+1+0";
    protected override PassengerVariant[] VariantTable=>[new(Template,Explorer,2,2,8,false,NativeMissionServices.InteractionUp,false,true)];

    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,6,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,51,2,Instant,NativeMissionTransition.Progress,0,Visited),
        new(NativeMissionListener.Ship,41,3,PlayerDies,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,60,4,Arrived,NativeMissionTransition.Fail),
        // 32: the far system reached; the voice notification redirects to the giver.
        new(NativeMissionListener.Ship,29,0,Inbox,NativeMissionTransition.Progress,Visited),
        new(NativeMissionListener.Ship,42,1,Voice,NativeMissionTransition.Progress,Visited,Return),
        new(NativeMissionListener.Ship,30,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Visited),
        new(NativeMissionListener.Ship,41,3,PlayerDies,NativeMissionTransition.Fail,Visited),
        new(NativeMissionListener.Ship,60,4,Arrived,NativeMissionTransition.Fail,Visited),
        // 33: return to the giver; the turn-in at the giver station.
        new(NativeMissionListener.Ship,30,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.GiverStation,31,1,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,0,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,41,3,PlayerDies,NativeMissionTransition.Fail,Return),
        new(NativeMissionListener.Ship,60,4,Arrived,NativeMissionTransition.Fail,Return),
    ];
    /// <summary>INFERRED: the visit fires as soon as a ship listener is in the destination system (the assassinate, delivery and planetary-scan pattern); no beacon or body is needed (official location objectives are not captured).</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        spec.Class!=Instant||NativeAssassinateFamily.ListenerSystem(listener) is {} at&&(at&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask);
    /// <summary>The turn-in is at the giver (EVIDENCE: "Collect your reward from me at $#StartStationName", destinationstationsystemname = giver 57/57), passengers aboard.</summary>
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.GiverMarket,mission.Offer.GiverSystem);
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now){if(spec.Next is {} next)mission.State=next;}

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY generation: away from a hub each giver offers one expedition with chance <see cref="GiverOfferPerMille"/>, at a LORE hub (with passengerRoutes on) two. EVIDENCE (57 offers): the passenger, class and tier
    /// distributions, option 1 = 1.1 x #Reward + 10000, the Reputation 0.66 + 0.33 x tier, the 28-day length. Test mode: one VIP to a near system (<see cref="NativeMissionTestTarget.System"/>), short expiry.
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.LongRange is not {} board)yield break; // the option and the opt-in key together; none: no draw at all
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        if(context.Test is not null)
        {
            // No expedition into a system under Thargoid attack (docs/MISSION-LOGIC-SPEC.md section 17).
            var near=context.Destinations.Where(value=>TargetSystem(context,value.System)&&NativePassengerDestinationPolicy.TourStop(context,value.System,value.SystemName)).ToArray();
            if(near.Length==0)yield break;
            // The same four board bytes the pick always took (the board stream moves exactly as before); they also seed the pricing draw below.
            var bytes=context.Random(4);
            var pick=near[BitConverter.ToUInt32(bytes)%(uint)near.Length];
            yield return Offer(context,pick.System,pick.SystemName,pick.DistanceLy,Draw,TestPricedLy(board,bytes,pick.System));
            yield break;
        }
        var slots=board.Hub?2:1;
        for(var i=0;i<slots;i++)
        {
            if(!board.Hub&&Draw(1000)>=GiverOfferPerMille)continue;
            if(board.Pick(Draw) is not {} choice||!NativePassengerDestinationPolicy.TourStop(context,choice.System,choice.SystemName))continue;
            yield return Offer(context,choice.System,choice.SystemName,choice.DistanceLy,Draw);
        }
    }
    /// <summary>
    /// POLICY (coordinator 2026-11-23, owner report "for a VIP mission it's somehow cheap": a test offer to a 5.60 ly system with one VIP paid 23,046 cr):
    /// test mode shortens the trip, not the pay. A test offer is priced as a real expedition: a far system drawn from the board's bands by the official
    /// weights (<see cref="NativeLongRangeBoard.Pick"/>) on its own sub-stream, seeded by the board bytes the near pick took and the near system, so no board
    /// draw moves; the drawn passenger count is kept for the price (<see cref="TestParameters"/>). No far system in any band: the nearest band's minimum
    /// (<see cref="NativeLongRangeBoard.Bands"/>, 1,000 ly).
    /// </summary>
    internal static double TestPricedLy(NativeLongRangeBoard board,byte[] seed,ulong near)
    {
        var stream=new NativeSightseeingFamily.StopStream([..seed,..BitConverter.GetBytes(near)]);
        return board.Pick(stream.Draw)?.DistanceLy??NativeLongRangeBoard.Bands[0].Minimum;
    }
    private NativeMissionOffer Offer(NativeMissionContext context,ulong system,string name,double ly,Func<uint,uint> draw,double? pricedLy=null)
    {
        var count=Weighted(Counts,draw((uint)Counts.Sum(value=>value.Weight)));
        var cabinClass=Weighted(Classes,draw((uint)Classes.Sum(value=>value.Weight)));
        var tier=NativeMissionDifficulty.Pick(TierWeights,BitConverter.ToUInt32(context.Random(4)));
        var variant=Weighted(Names,draw((uint)Names.Sum(value=>value.Weight)));
        var seed=1+draw(3_000_000);
        var reward=ExpeditionReward(count,cabinClass,pricedLy??ly);
        return new()
        {
            Family=Key,Expiry=context.Now+ExpeditionSeconds,ListedUntil=0,BaseReward=reward,
            Options=NativeSightseeingFamily.SightseeingOptions(OptionOne(reward),NativeSightseeingFamily.Reputation(tier),context.Random),
            Variant=variant,PassengerType=Explorer,PassengerCount=count,CabinClass=cabinClass,PassengerSeed=seed,CombatRank=tier,
            DestinationSystem=system,DestinationSystemName=name,DistanceLy=ly,
        };
    }
    private static T Weighted<T>((T Value,int Weight)[] rows,uint pick)
    {
        foreach(var (value,weight) in rows){if(pick<weight)return value;pick-=(uint)weight;}
        return rows[^1].Value;
    }
    /// <summary>EVIDENCE fit of #Reward over 57 official offers (log least squares, residual ×0.85..×1.60, not rounded to a sale value by the fit), rounded to 10 cr: exp(7.7728 + 0.7964 ln ly + 0.5828 ln n + 0.1179 class).</summary>
    internal static double ExpeditionReward(int count,int cabinClass,double ly)=>
        Math.Max(10_000,Math.Round(Math.Exp(7.7728+0.7964*Math.Log(Math.Max(1,ly))+0.5828*Math.Log(Math.Max(1,count))+0.1179*cabinClass)/10)*10);
    /// <summary>EVIDENCE (57/57): option 1 credits from #Reward.</summary>
    internal static double OptionOne(double reward)=>Math.Round(1.1*reward)+10_000;
    /// <summary>Test mode: one VIP, the short expiry, the exploration tier at most the commander's rank (a live test must be able to accept the offer). The
    /// #Reward stays the generated one (the drawn passenger count and the far distance of <see cref="TestPricedLy"/>: test mode does not shrink the pay);
    /// the options are rebuilt on it for the clamped tier's reputation (the same option draws as before).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context,passengers:true);
        offer.PassengerCount=NativeMissionTestMode.VipPassengers;
        offer.CombatRank=Math.Min(offer.CombatRank,Math.Clamp(context.ExplorationRank,0,8));
        offer.Options=NativeSightseeingFamily.SightseeingOptions(OptionOne(offer.BaseReward),NativeSightseeingFamily.Reputation(offer.CombatRank),context.Random);
        return true;
    }
    /// <summary>EVIDENCE: q38 is the constant 2,419,200 on all 57 offers.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)ExpeditionSeconds;

    // ---------------------------------------------------------------- offer text
    /// <summary>EVIDENCE order (57/57, the optional 18/27/30 records omitted as Sightseeing): options, records 50/51/52, the far system (39 GOTO_System, 22), time left, exploration rank, long-distance and route tips, 55, five traits, the ThargoidWar tip.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var record=PassengerRecord(offer);
        return
        [
            ..OptionParams(offer,EffectState),new("",record,50,1),new("",record,51,1),new("",record,52,1),
            new("$MISSIONUTIL_CONTRACT_GOTO_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
            TimeLeft(offer.Expiry),NativeSalvageFamily.RequiredExplorationRank(offer.CombatRank),new("","Mission_LongDistance_Tip",40,0),new("","Mission_Route_Tip",40,0),new("","1.000000",55,1),
            ..NativeSightseeingFamily.TraitParams(offer),new("","Mission_ThargoidWar_AvoidWarStates_Tip",40,0),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (57/57, Timeout included); the tourist location is the far system's name (POLICY: the official value is a server-localised place name with no client key).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#passenger1Type=$MissionUtil_Passenger_Type_{offer.PassengerType}_VIP;:#passenger1Name=passengerNameSeed+{offer.PassengerSeed}+SeedEnd"
        +$":#passenger1Quantity={offer.PassengerCount}:#passenger1Cabin=$MissionUtil_Passenger_Cabin_Class{offer.CabinClass};"
        +$":#Timeout=timeSub+{offer.Expiry.ToString(CultureInfo.InvariantCulture)}+timeSubEnd"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#destinationstationsystemname={offer.GiverSystemName}:#TouristLocation01={offer.DestinationSystemName}:#TouristSystemName={offer.DestinationSystemName}"
        +$":#Reward={F6(offer.BaseReward)}"+Contact(offer);

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry),1);
            case Instant or Voice or PlayerDies:return new EdServerMissionBitWriter().ToBitField();
            case Arrived:
                return new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Bool(false).U64(ArrivalForbiddenStates).Text("_Passenger_InvalidSystem_ThargoidWar")
                    .Bool(true).Bool(true).U32(45).ToBitField();
            case Inbox:return NativeSightseeingFamily.Mail(Category,template,mission,29,template+"_LocationVisitedGoHome_Inbox",[]);
            case EdServerMissionObjectiveCodec.Panel:return spec.Index==30?ReturnPanel(mission,template):TravelPanel(mission,template);
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=template,Objective=template+"_LocationVisitedGoHome",Params=[..OptionParams(offer,EffectState)],Kind=0,Category=Category,
                    StationFaction=offer.GiverFaction,ContactSeed=offer.Hash,Field10=mission.PassengerCode,Field11=offer.PassengerSeed,Field12=true,Field14=3,
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Long-distance objective class is not served.");
        }
    }
    /// <summary>INFERRED from Sightseeing panel#6: records (flag 1), the far system (22, GOTO_SYSTEM, tourist site), time left, mood, running reward 0, traits, options; Systems = the far system (POLICY: the system target, as bulk lists its destination).</summary>
    private EdServerMissionBitField TravelPanel(NativeMission mission,string template)
    {
        var offer=mission.Offer;var record=PassengerRecord(offer);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,Systems=[offer.DestinationSystem],
            Params=
            [
                new("",record,50,1),new("",record,58,1),new("",record,53,1),
                new("",$"{offer.DestinationSystem.ToString(CultureInfo.InvariantCulture)}:{offer.DestinationSystemName}",22,0),new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",offer.DestinationSystemName,39,0),
                new("$MISSIONUTIL_CONTRACT_GOTO_TOURIST_SITE;",offer.DestinationSystemName,39,0),
                NativeSightseeingFamily.TimeLeftShown(offer.Expiry),NativeSightseeingFamily.Disgruntled,new("$MISSIONUTIL_CONTRACT_REWARD;","0.000000",3,1),..NativeSightseeingFamily.TraitParams(offer),..OptionParams(offer,EffectState),
            ],
        });
    }
    /// <summary>INFERRED from Sightseeing panel#30: records and flag 0, GOTO_STATION the giver, the giver market and system, time left, mood, REWARD_OPTIONAL 0, traits, options; systems [giver, giver], markets [giver]; the client's return-text key.</summary>
    private EdServerMissionBitField ReturnPanel(NativeMission mission,string template)
    {
        var offer=mission.Offer;var record=PassengerRecord(offer);
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,Description=template+"_LocationVisitedGoHome_description",
            Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],
            Params=
            [
                new("",record,50,0),new("",record,58,0),new("",record,53,0),
                new(NativeSightseeingFamily.ReturnKey(offer),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
                new("",$"{offer.GiverMarket.ToString(CultureInfo.InvariantCulture)}:{offer.GiverMarketName}",23,0),new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                new("",$"{offer.GiverSystem.ToString(CultureInfo.InvariantCulture)}:{offer.GiverSystemName}",22,0),
                NativeSightseeingFamily.TimeLeftShown(offer.Expiry),NativeSightseeingFamily.Disgruntled,new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),..NativeSightseeingFamily.TraitParams(offer),..OptionParams(offer,EffectState),
            ],
        });
    }

    // ---------------------------------------------------------------- results (Sightseeing policy: the giver only, no summary, penalty to the giver only)
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
