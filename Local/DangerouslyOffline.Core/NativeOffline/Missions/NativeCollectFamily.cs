using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Collect (template 79954, category 55, short name "Collect"; opt-in key "Collect") and its wing template 79959 ("CollectWing", played solo;
/// opt-in key "CollectWing"): source N tonnes of a commodity and bring them to the giver station. INFERRED families: the private corpus v4 holds 47 + 22
/// content-unique official board offers (EVIDENCE: the options first, then the route to the giver (38, 23, 39 at 0 ly, 22), TIME_LEFT, the trade rank,
/// Mission_HostileShips_Warning, the CreditsAvailable and TradeRoute tips, "$MISSIONUTIL_CONTRACT_CARGO_ISSUE_FIELD;" = the commodity (type 32, flag 1)
/// and, for the wing, the hints 66/67 (69/69; "cb" reputation requirement on 6); option 1 = trunc(1.1·#reward + 10000), wing 1.2 (69/69); #CommodityValue
/// = tonnes × the galactic mean price (69/69); reputation = influence 3.96/4.62/5.28/5.94 (12/8/9/40); 16..90 t (wing 426..2151 t); q38 0; 24 h) and
/// no accepted run.
/// <para>Built from Mining 80007 (owner rule, maintainer 2026-11-03: mining = commodity donation, any-source units; collect is the same mechanic: acquire the
/// commodity any way and bring it to the giver): the giver-station hand-in graph, the deliver-only cargo depot at the giver (partial hand-ins), the
/// turn-in that takes the owed units from the hold, and the results. This supersedes the older note "maintainer 2026-10-31: capture, not analogy" for
/// building only: the families stay opt-in INFERRED until an official collect is captured.</para>
/// <para>POLICY: #reward = 2 × #CommodityValue + 51000 (fit: residual within ~2k on 40 of 47 offers), wing 0.5 × value + 151000 (fit: within ~1k on 20 of
/// 22); the commodities are those of the official offers; the template name follows the giver state for the captured "_CivilWar"/"_CivilLiberty"
/// variants, else the base name (the "_Industrial" variant follows the station economy, not known to the offer); options 2/3 as Mining.</para>
/// <para>Not sealed: the Thargoid-war supply contracts (<see cref="NativeTwCollectFamily"/>) reuse its offer shape, graph and results.</para>
/// </summary>
internal class NativeCollectFamily:NativeMiningFamily
{
    /// <summary>Commodities of the official 79954/79959 offers (those the bundled table prices are drawn).</summary>
    internal static readonly string[] CollectCommodities=["Beer","NonLethalWeapons","ConsumerTechnology","Fish","Palladium","PerformanceEnhancers","AdvancedMedicines",
        "HNShockMount","PowerGridAssembly","MagneticEmitterCoil","AutoFabricators","CoolingHoses","Coffee","NaturalFabrics","CropHarvesters","DomesticAppliances",
        "WaterPurifiers","Clothing","AtmosphericExtractors","Cryolite","Bismuth","PowerConverter","Aluminium","LiquidOxygen","NeofabricInsulation","Tantalum","Indite",
        "Thallium","ProgenitorCells","Robotics","DiagnosticSensor","ExhaustManifold","Leather","Beryllium","FruitAndVegetables","HazardousEnvironmentSuits","Gallite",
        "HeatsinkInterlink","InsulatingMembrane","Lithium","RadiationBaffle","Gallium","PowerGenerators","Gold","Pyrophyllite","Animalmeat"];
    private static readonly Lazy<string[]> priced=new(()=>CollectCommodities.Where(value=>NativeMissionCommodities.Mean(value)>0).ToArray());
    /// <summary>EVIDENCE reputation pairs and their counts over both templates.</summary>
    internal static readonly (double Reputation,int Weight)[] Reputations=[(3.96,12),(4.62,8),(5.28,9),(5.94,40)];
    internal static readonly string[] StateVariants=["CivilWar","CivilLiberty"];
    internal const long CollectOfferSeconds=24*3600;
    /// <summary>EVIDENCE (corpus v4, the W1-rewards method): 79954 15 material options of 47 offers, 79959 12 of 22.</summary>
    internal static readonly NativeMissionRewardLayout CollectLayout=new(79954,47,15,10_000,[(9,1),(10,3),(11,1),(12,10)],1,6,8),
        CollectWingLayout=new(79959,22,12,10_000,[(9,2),(10,1),(11,2),(12,7)],1,5,6);
    private readonly bool wingCollect;
    /// <summary>Whether the live economy picks the collected good (default on; the Thargoid-war supply contracts keep their own generation).</summary>
    protected virtual bool LiveCollect=>true;
    internal NativeCollectFamily(bool wing):base(wing){wingCollect=wing;}

    public override string Key=>wingCollect?"CollectWing":"Collect";
    public override string Template=>"Mission_Collect";
    public override ulong TemplateId=>wingCollect?79959UL:79954UL;
    public override uint Category=>55;
    public override string ShortName=>wingCollect?"CollectWing":"Collect";
    public override int BoardPass=>8;
    public override string? InferredFrom=>"Mining";
    public override NativeMissionRewardLayout? RewardLayout=>wingCollect?CollectWingLayout:CollectLayout;
    public override string TemplateFor(NativeMissionOffer offer)
    {
        var state=new string(offer.GiverState.Where(char.IsAsciiLetter).ToArray());
        return StateVariants.FirstOrDefault(value=>value.Equals(state,StringComparison.OrdinalIgnoreCase)) is {} s?Template+"_"+s:Template;
    }

    /// <summary>EVIDENCE (corpus v4): 20 of 88 Collect offers name Famine (foods, 10), Outbreak (medicines, 6) or CivilUnrest (Beer and NonLethalWeapons, 4) instead of
    /// Boom, on every option; no other family has an exception. INFERRED: that happens when the giver is in that state and the good is asked for because of it
    /// (<see cref="StateNeeds"/>); Civil Unrest takes any good here (2 of the 4 were Beer).</summary>
    public override string LiveEffectState(NativeMissionOffer offer)
    {
        var state=MarketModel.NormalizeState(offer.GiverState);
        return state switch
        {
            "famine" when NativeMissionCommodities.Crisis(state,offer.CargoCommodity)=>"Famine",
            "outbreak" when NativeMissionCommodities.Crisis(state,offer.CargoCommodity)=>"Outbreak",
            "civilunrest"=>"CivilUnrest",
            _=>base.LiveEffectState(offer),
        };
    }
    public override (ulong System,ulong Faction,string Commodity,int Units)? ReliefCargo(NativeMission mission)=>
        LiveCollect?(mission.Offer.GiverSystem,mission.Offer.GiverFaction,mission.Offer.CargoCommodity,mission.Offer.CargoQuantity):null;

    // ---------------------------------------------------------------- offers
    internal static long Value(int units,string commodity)=>checked(units*NativeMissionCommodities.Mean(commodity));
    /// <summary>#reward POLICY fit (see the class summary).</summary>
    internal static double CollectReward(bool wing,int units,string commodity)=>wing?Math.Round(0.5*Value(units,commodity)+151_000):2.0*Value(units,commodity)+51_000;
    /// <summary>EVIDENCE: option 1 = trunc(1.1·#reward + 10000), wing 1.2; options 2/3 the Mining layout (reputation-free influence boost, commodity).</summary>
    internal static List<NativeMissionOption> CollectOptions(bool wing,double reward,double reputation,Func<int,byte[]> random)
    {
        var options=Options(reward,reputation,random);
        var first=Math.Truncate((wing?1.2:1.1)*reward+10_000);
        options[0]=new(){Credits=first,Reputation=reputation,Influence=reputation,Boost=0};
        return options;
    }
    /// <summary>The commodities a new offer draws from (default: the official list with a mean price).</summary>
    protected virtual string[] Commodities(NativeMissionContext context,StarsystemFaction giver)=>priced.Value;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var list=Commodities(context,giver);
        if(list.Length==0)yield break;
        // Live economy (liveBoard): the same draw picks a good the giver only BUYS (EVIDENCE: 102 of 115 official collects), weighted by its need,
        // economy intensity and demand; without such a row the official list. The reward carries the giver's scarcity multiplier.
        var draw=BitConverter.ToUInt32(context.Random(4));
        var commodity=LiveCollect?context.Live?.Bring(draw)??list[draw%(uint)list.Length]:list[draw%(uint)list.Length];
        var units=wingCollect?426+(int)Draw(1726):16+(int)Draw(75);
        var pick=(int)Draw((uint)Reputations.Sum(row=>row.Weight));var reputation=Reputations[^1].Reputation;
        foreach(var (value,weight) in Reputations){if(pick<weight){reputation=value;break;}pick-=weight;}
        var scarcity=LiveCollect?context.Live?.GiverScarcity(commodity)??1:1;
        var reward=NativeLiveBoard.Scaled(CollectReward(wingCollect,units,commodity),context.VanillaLike?1:scarcity);
        yield return new()
        {
            Family=Key,Expiry=context.Now+CollectOfferSeconds,BaseReward=reward,TradeRank=Math.Clamp(context.TradeRank,0,8),
            Options=CollectOptions(wingCollect,reward,reputation,context.Random),CargoCommodity=commodity,CargoQuantity=units,Scarcity=scarcity>1?scarcity:0,
        };
    }
    /// <summary>Test mode: 1..4 t (wing <see cref="NativeMissionTestMode.WingCargoUnits"/>) and the expiry; the reward is the fit on the new tonnage.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        var units=wingCollect?NativeMissionTestMode.WingCargoUnits:NativeMissionTestMode.CargoUnits(offer.CargoQuantity);
        var reward=NativeLiveBoard.Scaled(CollectReward(wingCollect,units,offer.CargoCommodity),context.VanillaLike?1:NativeLiveBoard.Factor(offer));
        offer.CargoQuantity=units;offer.BaseReward=reward;offer.Options=CollectOptions(wingCollect,reward,offer.Options[0].Reputation,context.Random);
        return true;
    }
    /// <summary>EVIDENCE: the official order (see the class summary). The option and route records are the Mining ones.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var all=base.OfferParams(offer);
        return
        [
            ..all.Where(value=>value.Type is 3 or 34 or 35 or 36 or 42 or 43 or 48 or 49),
            ..all.Where(value=>value.Type is 38 or 23 or 39 or 22 or 5 or 14),
            new("","Mission_HostileShips_Warning",41,0),
            new("","Mission_CreditsAvailable_Tip",40,0),
            new("","Mission_TradeRoute_Tip",40,0),
            new("$MISSIONUTIL_CONTRACT_CARGO_ISSUE_FIELD;",offer.CargoCommodity,32,1),
            ..(wingCollect?new EdServerMissionParam[]{new("","MissionUtil_Contract_WingRecommended",66,0),new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0)}:[]),
        ];
    }
    /// <summary>EVIDENCE: the official variable list of both templates (69/69, in order); the destination and alternative station are the giver's.</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#destinationStationName={offer.GiverMarketName}:#destinationStationSystemName={offer.GiverSystemName}:#reward={F6(offer.BaseReward)}"
        +$":#startStationSystemName={offer.GiverSystemName}:#altDestinationStationName={offer.GiverMarketName}:#altDestinationStationSystemName={offer.GiverSystemName}"
        +$":#CommodityValue={F6(Value(offer.CargoQuantity,offer.CargoCommodity))}"+Contact(offer);
}
