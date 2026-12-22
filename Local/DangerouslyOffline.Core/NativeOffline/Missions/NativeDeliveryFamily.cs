using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Galactic mean prices of the bundled native commodity table (cost_mean), by commodity symbol.</summary>
internal static class NativeMissionCommodities
{
    private static readonly Lazy<EconomyReference> reference=new(()=>new EconomyReference(null));
    /// <summary>The bundled native commodity reference (names, categories, mean prices) missions name goods by.</summary>
    internal static EconomyReference Reference=>reference.Value;
    /// <summary>The mean price of a commodity symbol (case-insensitive), 0 when the table does not list it.</summary>
    internal static long Mean(string symbol)=>reference.Value.IdForSymbol(symbol) is {} id?reference.Value.MeanPrice(id):0;
    /// <summary>The inventory symbol of a commodity id (the client table's name, e.g. "Polymers").</summary>
    internal static string Symbol(uint id)=>reference.Value.Symbol(id);
    /// <summary>The commodity's market category ("" for an unknown symbol).</summary>
    internal static string Category(string symbol)=>reference.Value.IdForSymbol(symbol) is {} id?reference.Value.Category(id):"";
    /// <summary>True when the good's category is one <paramref name="state"/> (normalized) raises the need for (<see cref="StateNeeds"/>).</summary>
    internal static bool Crisis(string state,string symbol)=>StateNeeds.Need([state],Category(symbol))>1;
    /// <summary>A market good a mission can name: in the client table, marketable (not limpets) and with a mean price. Whether a market sells it is
    /// the market row's own business (stock and buy price).</summary>
    internal static bool Ordinary(uint id)=>EconomyReference.BundledNative.TryGetValue(id,out var info)&&info.MeanPrice>0
        &&!string.Equals(info.Category,"NonMarketable",StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Mission_Delivery (template 79966, category 55, short name "Delivery"): carry a load of a commodity from the giver's station (cargo depot
/// pick-up) to a station of another faction (drop-off), then turn in at the drop-off. Captured end to end once (private corpus, Delivery,
/// capture of 2026-10-27: accept, collect, partial and final delivery, turn-in with the commodity option) plus one abandon and 55 official
/// offers. Shapes, proofs and policies: testing_tools/living-world/backend/MISSIONS.md "Delivery".
/// <para>The mission stays in state 0. The cargo moves through the HTTP cargo depot (<see cref="NativeCargoDepotServices"/>); the client
/// reports it on RPC85: CheckPlayerCargo t5 once the hold carries the whole load, t6 once it no longer does (the reply arms the other check), InstantProgress t4 in the destination system, and the
/// drop-off VisitStation t0 is the turn-in (RewardChoice). RPC86 lists every listener the RPC85 named.</para>
/// <para>Not sealed: the INFERRED wing and founder templates (<see cref="NativeDeliveryVariantFamily"/>) reuse this graph, depot and results with
/// their own identity, tiers, reward fit and offer params (the hooks below); every hook's default is the captured 79966 behaviour.</para>
/// </summary>
internal class NativeDeliveryFamily:NativeMissionFamily,INativeCargoDepotFamily
{
    /// <summary>The far-star premium is priced inside the family (NativeFarStationReward.Scale on #reward before the options derive).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.InFamily;
    /// <summary>The far-star bonus and the planetary premium this family priced into #reward (PricedReward / Generate).</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>NativeMissionPremiums.FarAndPlanetary(offer);
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const string CheckPlayerCargo="CheckPlayerCargo",InstantProgress="InstantProgress";
    internal const string OutbreakDown="$MISSIONUTIL_Interaction_Summary_Outbreak_down";
    /// <summary>Cargo tiers (units, base reputation = influence, depot reputation fine) and their weight among 31 distinct official offers.
    /// The (units, reputation) pairs are PROVEN (one 67-unit offer at 4.62 is not generated); the weights and the 3.96/5.28 fines POLICY.</summary>
    internal static readonly (int Units,double Reputation,int RepFine,int Weight)[] Tiers=
        [(36,3.96,30,6),(54,4.62,30,5),(66,5.28,40,3),(98,5.94,40,16),(122,5.94,40,7)];
    /// <summary>Commodities carried by official delivery offers (POLICY: one is drawn per offer).</summary>
    internal static readonly string[] Cargo=["Clothing","SurvivalEquipment","DomesticAppliances","NonLethalWeapons","ReactiveArmour","Grain","Tea","Water","Fish",
        "FruitAndVegetables","NaturalFabrics","Liquor","BasicMedicines","PerformanceEnhancers","AgriculturalMedicines","EvacuationShelter","Polymers"];
    // Preserve the seeded EDO distribution. The recorded variant also includes the two food lines in the original offers.
    internal static readonly string[] RecordedCargo=[..Cargo,"SyntheticMeat","FoodCartridges"];
    /// <summary>Commodity rewards of official delivery offers (CARGO_TYPE_REWARD, 33..63 units).</summary>
    internal static readonly string[] RewardCommodities=["PowerGenerators","ArticulationMotors","Scrap","MineralExtractors","CoolingHoses","ReactiveArmour",
        "NeofabricInsulation","Liquor","Beer","Tea","Fish","HydrogenFuel","Nanobreakers","Cobalt","Coltan","Copper","NonLethalWeapons"];
    internal const long OfferSeconds=24*3600;
    /// <summary>
    /// The economy of a giver station that can name a delivery offer: "Agriculture" when agriculture has the largest share (ties included: the official Royal Gardens is
    /// Agri 1.4, Tourism 1.4), else "" (a smaller Agri share never named an offer, see the name rule). The pack's economies are keyed "Agri" or "Agriculture", or "$economy_Agri;" in a primary economy.
    /// </summary>
    internal static string StationEconomy(DangerouslyOffline.Core.Economy.EconomyMarket? market)
    {
        static bool Agri(string text)=>new string(text.Where(char.IsAsciiLetter).ToArray()).ToLowerInvariant().Replace("economy","") is "agri" or "agriculture";
        if(market is null)return "";
        if(market.Economies.Count>0)
        {
            var top=market.Economies.Values.Max();
            return market.Economies.Any(pair=>pair.Value>=top-1e-9&&Agri(pair.Key))?"Agriculture":"";
        }
        return Agri(market.PrimaryEconomy)?"Agriculture":"";
    }

    /// <summary>
    /// The giver states with an official 79966 state name (EVIDENCE: `Mission_Delivery_Boom` (corpus v4, captured run), `_CivilWar` (corpus v4),
    /// `_War` (6 offers on the board of 2026-11-05); each has the complete client localisation set of `Mission_Delivery_Boom`, build 334925, 24
    /// keys, checked 2026-11-05). POLICY: a giver in one of these states offers that name (template id 79966 by name, INFERENCE). Not served:
    /// `_Democracy` and `_Cooperative` (governments; EVIDENCE 13/13 and 3/3 givers of that government, but serving them would rename every such giver's offer).
    /// `_Agriculture` is the giver station's economy, see <see cref="AgricultureName"/>.
    /// </summary>
    internal static readonly string[] StateNames=["War","CivilWar","Boom"];
    public override string Key=>"Delivery";
    public override string Template=>"Mission_Delivery";
    /// <summary>The state name of <see cref="StateNames"/> for a matching giver state, chosen at placement (subclasses with their own names override both).</summary>
    public override string? PlacedStateName(NativeMissionOffer offer)=>StateTemplate(Template,offer,StateNames)??AgricultureName(offer);
    internal const string AgricultureTemplate="Mission_Delivery_Agriculture";
    /// <summary>
    /// `Mission_Delivery_Agriculture` (template 79966). EVIDENCE: 5/5 offers came from a station whose largest economy share is Agri (2 stations), 0 of 75 from any other station, one a
    /// station with a small Agri share; the giver's state or a named government comes first (Agri stations also offered _Boom 8 and _Cooperative 2 from such givers); an accepted run
    /// (2026-11-08, 98 t, Wing false) played the ordinary 79966 graph; complete 24-key client localisation. POLICY: only a giver with no state name and no government name.
    /// </summary>
    private static string? AgricultureName(NativeMissionOffer offer)=>offer.GiverEconomy=="Agriculture"
        &&!(offer.GiverGovernment.Length>0&&Government(offer.GiverGovernment) is "Democracy" or "Cooperative" or "Confederacy")?AgricultureTemplate:null;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.StateName??Template;
    public override ulong TemplateId=>79966;
    public override uint Category=>55;
    public override string ShortName=>"Delivery";
    /// <summary>Captured u70 2 on the delivery turn-in.</summary>
    public override byte TurnInU70=>2;
    /// <summary>EVIDENCE: u70 follows the option taken, not the family: commodity 2 (capture 2026-10-27 Mission_Delivery_Boom, RewardChoice 3), material 1
    /// (corpus, RewardChoice 2; set by the material grant), influence 4 (capture 2026-11-08 Mission_Delivery_Agriculture 1070759571, RewardChoice 3, the
    /// only influence choice captured for this family). INFERRED: credits 0 (Assassinate and PassengerBulk take credits with 0), reputation 4 (Courier
    /// RewardChoice 3 answers 4 and its boosted options are reputation or influence). The founder delivery has no accepted official run and keeps its previous single value.</summary>
    public override byte TurnInU70For(NativeMissionOption option)=>ShortName is not ("Delivery" or "DeliveryWing")?TurnInU70:option.Boost switch{0=>(byte)0,1 or 2=>(byte)4,_=>TurnInU70};
    /// <summary>Captured h148 0 on every delivery RPC86 (4/4).</summary>
    public override byte ProgressH148=>0;
    public override bool ProgressEchoesListeners=>true;
    /// <summary>A delivery whose destination becomes a war system completes as agreed, or its customer sends a new drop-off (docs/TW-WAR-BOARDS-SPEC.md 16.4).</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.Cargo;
    /// <summary>A new drop-off follows the generation rule: another faction's station than the giver's.</summary>
    internal override bool WarFallbackCandidate(NativeMissionOffer offer,NativeMissionDestination value)=>value.Faction.Id!=offer.GiverFaction;
    /// <summary>Collect at the giver, deliver at the destination (captured).</summary>
    public bool DepotCollects=>true;
    public (ulong Market,ulong System) DepotDropOff(NativeMission mission)=>(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem);
    // ---------------------------------------------------------------- variant hooks (defaults: the captured 79966 rules)
    /// <summary>Cargo tiers drawn by <see cref="Generate"/> (default <see cref="Tiers"/>).</summary>
    protected virtual (int Units,double Reputation,int RepFine,int Weight)[] TierTable=>Tiers;
    /// <summary>Commodities drawn by <see cref="Generate"/> (default <see cref="Cargo"/>).</summary>
    protected virtual string[] CargoTable=>Cargo;
    /// <summary>The commodity of a new offer from its draw (default a row of <see cref="CargoTable"/>).</summary>
    protected virtual string PickCargo(NativeMissionContext context,uint draw)
    {
        var table=context.VanillaLike&&ReferenceEquals(CargoTable,Cargo)?RecordedCargo:CargoTable;
        return table[draw%(uint)table.Length];
    }
    /// <summary>The cargo of a new offer: one 4-byte draw (default a row of <see cref="TierTable"/>).</summary>
    protected virtual (int Units,double Reputation,int RepFine) DrawCargo(Func<int,byte[]> random){var tier=Tier(TierTable,random);return (tier.Units,tier.Reputation,tier.RepFine);}
    /// <summary>The reward options of an offer: one 4-byte draw (default <see cref="Options"/>; the wing template has its own official layout).</summary>
    protected virtual List<NativeMissionOption> BuildOptions(double reward,double reputation,int units,long mean,Func<int,byte[]> random)=>Options(reward,reputation,random);
    /// <summary>The state named by the options' $MissionUtil_State_Effect; (default the giver's pack state).</summary>
    protected virtual string GiverStateEffect(NativeMissionOffer offer)=>offer.GiverState.Length==0?"None":offer.GiverState;
    /// <summary>The #reward of an offer (default the 79966 fit <see cref="BaseReward"/>).</summary>
    protected virtual double Reward(int units,double ly,double ls,long mean)=>BaseReward(units,ly,ls,mean);
    /// <summary>The offer's #reward: the family's fit <see cref="Reward"/> with the POLICY far-station bonus (<see cref="NativeFarStationReward"/>), the
    /// one place this family and its variants (wing, founder, smuggle) price an offer before its options are derived. A surface destination adds the
    /// POLICY planetary premium (<see cref="NativeMissionPads.Premium"/>).</summary>
    protected double PricedReward(int units,double ly,double ls,long mean,bool surface=false)=>NativeMissionPads.Premium(NativeFarStationReward.Scale(Reward(units,ly,ls,mean),ls),surface);
    /// <summary>The priced #reward as offered (default unchanged; the Thargoid-war variants apply the war file's reward scale on top).</summary>
    protected virtual double ScaledReward(NativeMissionContext context,double reward)=>reward;
    /// <summary>The rank requirement params after TIME_LEFT (default the trade rank).</summary>
    protected virtual IEnumerable<EdServerMissionParam> RankParams(NativeMissionOffer offer)=>[RequiredTradeRank(offer)];
    /// <summary>Params between the route tip and the cargo-laden tip (wing templates: the wing hints 66/67).</summary>
    protected virtual IEnumerable<EdServerMissionParam> WingParams=>[];
    /// <summary>The captured graph (state 0), plus the war redirect state for a family the war redirects (<see cref="WarRedirect"/>).</summary>
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives??=WarRedirect==NativeWarRedirectKind.Cargo?[..Graph,..WarGraph]:Graph;
    private IReadOnlyList<NativeMissionObjectiveSpec>? objectives;
    /// <summary>The captured 79966 graph (state 0).</summary>
    internal static readonly NativeMissionObjectiveSpec[] Graph=
    [
        // The pick-up VisitStation (t3) is never sent in the captures: POLICY progress without effect.
        new(NativeMissionListener.GiverStation,21,3,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,11,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,19,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,15,4,InstantProgress,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,17,5,CheckPlayerCargo,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,16,6,CheckPlayerCargo,NativeMissionTransition.Progress),
        new(NativeMissionListener.DestinationStation,20,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
    ];
    /// <summary>The war redirect (docs/TW-WAR-BOARDS-SPEC.md 16.4, NativeWarAdapt.RedirectedState; INFERRED, no official delivery redirect is captured): the state-0
    /// objectives under their own keys at the new drop-off, plus the customer's new-destination mail (the courier failure-inbox layout).</summary>
    private static readonly NativeMissionObjectiveSpec[] WarGraph=
    [
        new(NativeMissionListener.GiverStation,21,3,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,11,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,19,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,15,4,InstantProgress,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,17,5,CheckPlayerCargo,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,16,6,CheckPlayerCargo,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,NativeWarAdapt.CargoInboxIndex,NativeWarAdapt.CargoInboxTransition,NativePassengerFamily.Inbox,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.DestinationStation,20,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,NativeWarAdapt.RedirectedState),
    ];
    /// <summary>InstantProgress (t4) is issued only to a ship listener in the destination system (captured: absent from the giver-system
    /// RPC84/RPC86, present in the destination system's supercruise and normal-space replies).</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)=>
        spec.Class!=InstantProgress||NativeAssassinateFamily.ListenerSystem(listener) is {} system&&(system&FactionIdentity.SystemMask)==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask);
    /// <summary>
    /// CheckPlayerCargo t5/t6 are the client's report of its own hold (t5: it now carries the whole load; t6: it no longer does). PROVEN: every
    /// official reply disarms the check just fired and arms the other one (capture 2026-10-27: t5 after the collect → (0, 1), t6 after a partial
    /// delivery → (1, 0); capture 2026-10-28: t5 only once the third partial collect completed the load, t6 after delivering it all), and the
    /// official client fires each check once per change, never again while the reply is pending. POLICY: the arming follows the report, not the
    /// depot counts (no official sample tells the two apart). Live run 8a933390: the client's hold lost a full load the server still counted,
    /// it fired t6, our count-derived reply re-armed t6, and the client fired it again every ~30 ms (16k RPC85s) until it quit.
    /// Payment never depends on the report: the turn-in and the abandon fine read the depot counts.
    /// </summary>
    public override void Reported(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(spec.Class==CheckPlayerCargo)mission.CargoAboard=spec.Transition==5;
    }
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem);
    /// <summary>POLICY: the turn-in completes only once the depot holds every unit as delivered (the captured turn-in followed the final
    /// deliver and carried PercentComplete 1.0).</summary>
    public override bool TurnInReady(NativeMission mission)=>mission.Delivered>=mission.Offer.CargoQuantity;

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY offer generation: up to two offers per giver to courier destination candidates (another faction's market within 50 ly), a cargo
    /// tier and commodity drawn at random. PROVEN rules (all 31 distinct official offers): fine = 1.1 × units × galactic mean price; option 1
    /// credits = round(1.1·#reward + 1000); a commodity option pays trunc(1.1·#reward − reward units × mean price); a reputation option pays
    /// option 1 − 100000 × (boosted − base reputation). #reward POLICY fit (27/31 near offers within 25%): units × (449.4 + 138.0·ly +
    /// 0.395·mean) + 1697.5·√ls.
    /// </summary>
    /// <para>Live economy (<see cref="NativeMissionContext.Live"/>, liveBoard on; docs/ECONOMY-LIVE.md section 5): the same draws choose a cargo the
    /// giver SELLS and a destination weighted by its need for it (<see cref="NativeLiveBoard.Delivery"/>), and the reward carries the destination's
    /// scarcity multiplier; a giver that sells nothing a mission may name keeps the rule above (its scarcity still applies).</para>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var candidates=context.Destinations.Where(value=>value.Market!=context.Market&&value.Faction.Id!=giver.Id).ToArray();
        if(candidates.Length==0)yield break;
        var startDraw=BitConverter.ToUInt32(context.Random(4));
        var live=LiveTrade?context.Live:null;var used=new List<NativeMissionDestination>();var picked=new List<int>();
        for(var i=0;i<2&&i<candidates.Length;i++)
        {
            // POLICY destination weighting (NativeMissionPads.Pick) on the start draw (the second slot rotated, as the live pick): no extra draw.
            var index=NativeMissionPads.Pick(candidates,System.Numerics.BitOperations.RotateLeft(startDraw,13*i),picked);picked.Add(index);
            var destination=candidates[index];
            var cargoDraw=BitConverter.ToUInt32(context.Random(4));
            var commodity=PickCargo(context,cargoDraw);
            var scarcity=1.0;
            if(live is not null)
            {
                // The second offer goes elsewhere (its destination draw is the first one rotated: no extra draw).
                if(live.Delivery(candidates.Where(value=>!used.Contains(value)).ToArray(),System.Numerics.BitOperations.RotateLeft(startDraw,13*i),cargoDraw) is var (to,cargo,factor))
                    {destination=to;commodity=cargo;scarcity=factor;}
                else
                {
                    if(live.SoldCargo(cargoDraw) is {} sold)commodity=sold;
                    scarcity=live.DestinationScarcity(destination,commodity);
                }
                used.Add(destination);
            }
            var mean=NativeMissionCommodities.Mean(commodity);
            if(mean<=0)continue;
            var tier=DrawCargo(context.Random);
            yield return Shipment(context,destination,commodity,mean,tier,scarcity);
        }
    }

    /// <summary>The ordinary delivery's quote, route and fine, also used for small naval promotion consignments.</summary>
    protected NativeMissionOffer Shipment(NativeMissionContext context,NativeMissionDestination destination,string commodity,long mean,
        (int Units,double Reputation,int RepFine) tier,double scarcity)
    {
        var reward=context.VanillaLike?Reward(tier.Units,destination.DistanceLy,destination.DistanceLs,mean):NativeLiveBoard.Scaled(ScaledReward(context,PricedReward(tier.Units,destination.DistanceLy,destination.DistanceLs,mean,destination.Surface||destination.Settlement)),scarcity);
        return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,TradeRank=Math.Clamp(context.TradeRank,0,8),Options=BuildOptions(reward,tier.Reputation,tier.Units,mean,context.Random),
            DestinationPad=destination.Pad,DestinationKind=destination.Kind,DestinationMarket=destination.Market,DestinationMarketName=destination.MarketName,DestinationDistance=destination.DistanceLs,
            DestinationSystem=destination.System,DestinationSystemName=destination.SystemName,DistanceLy=destination.DistanceLy,
            DestinationFaction=destination.Faction.Id,DestinationFactionName=destination.Faction.Name,DestinationSuperpower=destination.Faction.Superpower,
            DestinationState=destination.State,DestinationGovernment=destination.Government,CargoCommodity=commodity,CargoQuantity=tier.Units,CashFine=checked(tier.Units*mean),RepFine=tier.RepFine,
            Scarcity=scarcity>1?scarcity:0,
        };
    }
    /// <summary>Whether the live economy picks this family's cargo and destination (default on; off for families whose cargo is not market trade:
    /// smuggling, Thargoid-war pods and aid).</summary>
    protected virtual bool LiveTrade=>true;
    /// <summary>Test mode: the tonnage (<see cref="TestUnits"/>) and the expiry; #reward, the cash fine and the options are the family's own formulas
    /// on the new tonnage (the tier's reputation and reputation fine are kept).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        var units=TestUnits(offer.CargoQuantity);var mean=NativeMissionCommodities.Mean(offer.CargoCommodity);
        var reward=context.VanillaLike?Reward(units,offer.DistanceLy,offer.DestinationDistance,mean):NativeLiveBoard.Scaled(ScaledReward(context,PricedReward(units,offer.DistanceLy,offer.DestinationDistance,mean,NativeMissionPads.Surface(offer))),NativeLiveBoard.Factor(offer));
        offer.CargoQuantity=units;offer.BaseReward=reward;offer.CashFine=checked(units*mean);offer.Options=BuildOptions(reward,offer.Options[0].Reputation,units,mean,context.Random);
        return true;
    }
    /// <summary>Test-mode tonnage (default 1..4 t, <see cref="NativeMissionTestMode.CargoUnits"/>).</summary>
    protected virtual int TestUnits(int units)=>NativeMissionTestMode.CargoUnits(units);
    private static (int Units,double Reputation,int RepFine,int Weight) Tier((int Units,double Reputation,int RepFine,int Weight)[] tiers,Func<int,byte[]> random)
    {
        var pick=(int)(BitConverter.ToUInt32(random(4))%(uint)tiers.Sum(tier=>tier.Weight));
        foreach(var tier in tiers){if(pick<tier.Weight)return tier;pick-=tier.Weight;}
        return tiers[^1];
    }
    /// <summary>POLICY #reward fit (see <see cref="Generate"/>), kept to float precision like the official values.</summary>
    internal static double BaseReward(int units,double ly,double ls,long mean)=>(float)(units*(449.4+138.0*ly+0.395*mean)+1697.5*Math.Sqrt(Math.Max(0,ls)));
    /// <summary>
    /// The captured mission's layout: 1 credits (boosted), 2 reputation (boosted), 3 a commodity plus credits. Option 2 POLICY: credits = 10% of
    /// option 1 and the reputation boost follows the PROVEN 100000 credits per point. Option 3 POLICY: a reward commodity and 33..63 units worth
    /// about 30% of 1.1·#reward (official commodity options ranged 1%..78%).
    /// </summary>
    internal static List<NativeMissionOption> Options(double reward,double reputation,Func<int,byte[]> random)
    {
        var first=Math.Round(1.1*reward+1000);
        var minor=Math.Round(0.1*first,6);
        var boosted=Math.Round(reputation+(first-minor)/100_000,6);
        var (commodity,units)=RewardCommodity(reward,random);
        return
        [
            new(){Credits=first,Reputation=reputation,Influence=reputation,Boost=0},
            new(){Credits=Math.Round(first-100_000*(boosted-reputation),6),Reputation=boosted,Influence=reputation,Boost=1},
            new(){Credits=Math.Max(0,Math.Truncate(1.1*reward-units*NativeMissionCommodities.Mean(commodity))),Reputation=reputation,Influence=reputation,Boost=3,
                Commodity=commodity,CommodityQuantity=units},
        ];
    }
    private static (string Commodity,int Units) RewardCommodity(double reward,Func<int,byte[]> random)
    {
        var target=0.3*1.1*reward;
        var start=(int)(BitConverter.ToUInt32(random(4))%(uint)RewardCommodities.Length);
        (string,int)? fallback=null;
        for(var i=0;i<RewardCommodities.Length;i++)
        {
            var commodity=RewardCommodities[(start+i)%RewardCommodities.Length];var mean=NativeMissionCommodities.Mean(commodity);
            if(mean<=0)continue;
            var units=(int)Math.Clamp(Math.Round(target/mean),33,63);
            fallback??=(commodity,units);
            if(units*mean is var value&&value>=0.15*1.1*reward&&value<=0.45*1.1*reward)return (commodity,units);
        }
        return fallback??("Scrap",33);
    }
    /// <summary>The reward option block in the captured order (offer, panel and drop-off VisitStation params).</summary>
    private IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
    {
        string V(double value,int option,bool boosted)=>$"{F6(value)}+{option}+{(boosted?1:0)}";
        var state=(offer.EffectState??GiverStateEffect(offer))+",l";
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
                2=>[inf,reward,effect,rep],
                3=>[new("$MISSIONUTIL_CONTRACT_CARGO_TYPE_REWARD;",$"{o.Commodity},${o.Commodity}_Name; ({o.CommodityQuantity}) +{n}+1",43,0),
                    new("",$"{o.CommodityQuantity}+{n}+1+0+{o.Commodity}",49,0),reward,effect,rep,inf],
                NativeMissionRewards.MaterialBoost=>[..NativeMissionRewards.MaterialRecords(o,n),reward,effect,rep,inf],
                _=>[reward,effect,rep,inf],
            };
            foreach(var p in ordered)yield return p;
        }
    }
    private static EdServerMissionParam[] CargoParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",$"{offer.CargoCommodity},$MissionUtil_Contract_CargoMissionCriticalWrapper:#commodity=${offer.CargoCommodity}_Name;; ({offer.CargoQuantity}) ",29,1),
        new("",$"{offer.CargoCommodity}:{offer.CargoQuantity}:mission:clean:true",74,1),
    ];
    protected static EdServerMissionParam Station(string name,string market,double ls,NativeMissionDestinationKind kind)=>
        new(NativeMissionDestinationText.Key(name,kind),$"$MissionUtil_Station:#StationName={market}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(ls)};)",38,0);
    /// <summary>Captured $MissionUtil_Contract_Fine; = 1.1 × the depot cash fine (float precision); the abandon RPC87 i150 is its truncation.</summary>
    internal static double Fine(NativeMissionOffer offer)=>(float)(1.1*offer.CashFine);
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..OptionParams(offer),..CargoParams(offer),
        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
        new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
        TimeLeft(offer.Expiry),
        ..RankParams(offer),
        new("$MissionUtil_Contract_Fine;",F6(Fine(offer)),44,1),
        new("","Mission_HostileShips_Warning",41,0),
        new("","Mission_Fine_Warning",41,0),
        new("","Mission_Route_Tip",40,0),
        ..WingParams,
        new("","Mission_CargoLaden_Tip",40,0),
    ];
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity}:#destinationStationName={offer.DestinationMarketName}"
        +$":#destinationStationSystemName={offer.DestinationSystemName}:#altDestinationStationName={(offer.AltMarketName.Length>0?offer.AltMarketName:offer.DestinationMarketName)}"
        +$":#altDestinationStationSystemName={(offer.AltMarketName.Length>0?offer.AltSystemName:offer.DestinationSystemName)}:#reward={F6(offer.BaseReward)}:#factionToKill={offer.DestinationFactionName}{Contact(offer)}";
    /// <summary>Captured q38 = 0 for every official delivery offer.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;

    // ---------------------------------------------------------------- objectives (layouts of the captured run, catalogue grammars)
    /// <summary>Panel bits after the category: catalogue field 11 = 1 (bit 45) and field 13 = 9 (bits 47..) in every delivery panel.</summary>
    private static readonly BigInteger PanelFlags=(BigInteger.One<<45)|(new BigInteger(9)<<47);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1);
            case InstantProgress:return new EdServerMissionBitWriter().ToBitField();
            case CheckPlayerCargo:
            {
                // (mission, commodity, units, 1, 0, direction, armed). Captured: t5 (direction 1) is armed while the hold carries fewer than the
                // mission's units (at accept, after a partial delivery), t6 (direction 0) while it carries them all (after the collect).
                // "Carries" is the client's last report when there is one (CargoAboard), else the depot counts: see Reported.
                var full=mission.CargoAboard??mission.Collected-mission.Delivered>=offer.CargoQuantity;
                var t5=spec.Transition==5;
                return new EdServerMissionBitWriter().U64(mission.MissionId).Text(offer.CargoCommodity).U32((uint)offer.CargoQuantity)
                    .Bool(true).Bool(false).Bool(t5).Bool(t5?!full:full).ToBitField();
            }
            case EdServerMissionObjectiveCodec.Panel:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=TemplateFor(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        ..OptionParams(offer),..CargoParams(offer),
                        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION_PickUp;",offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
                        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System_PickUp;",offer.GiverSystemName,39,0),
                        new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION_DropOff;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
                        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System_DropOff;",offer.DestinationSystemName,39,0),
                        new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                        TimeLeft(offer.Expiry),
                        new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                        new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
                    ],
                    Systems=[offer.DestinationSystem,offer.DestinationSystem],Markets=[offer.DestinationMarket],Category=CategoryOf(offer),Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.VisitStation when spec.Listener==NativeMissionListener.GiverStation:
                // The pick-up station: the drop-off route, the giver as station faction, fields 15/16 set and the drop-off market named.
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Kind=0,Category=CategoryOf(offer),StationFaction=offer.GiverFaction,
                    Params=
                    [
                        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
                        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System;",offer.DestinationSystemName,39,0),
                        new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                    ],
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,Flag15=true,Flag16=true,
                    RouteMarket=offer.DestinationMarket,RouteMarketName=offer.DestinationMarketName,
                });
            case EdServerMissionObjectiveCodec.VisitStation:
                // The drop-off station (turn-in): the option block, the destination faction as station faction, field 15 set.
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Kind=0,Category=CategoryOf(offer),StationFaction=offer.DestinationFaction,Params=[..OptionParams(offer)],
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.DestinationMarket,Flag15=true,
                });
            case NativePassengerFamily.Inbox:return RedirectInbox(mission);
            default:throw new InvalidDataException("Delivery objective class is not served.");
        }
    }
    /// <summary>
    /// The war redirect mail (docs/TW-WAR-BOARDS-SPEC.md 16.4; INFERRED): <c>&lt;template&gt;_NewDestinationInbox_001</c> from the giver contact, in the captured
    /// courier failure-inbox layout (catalogue InboxMessage: mission id, the objective index, text, params, category, title, T_Name, bools 0/0, the contact
    /// seed, avatar and title, the avatar record, a u32 unique per mission, ""); the params name the new drop-off and the bonus as the captured passenger
    /// new-destination inbox does.
    /// </summary>
    private EdServerMissionBitField RedirectInbox(NativeMission mission)
    {
        var offer=mission.Offer;var words=ContactWords(offer);var template=TemplateFor(offer);
        var superpower=offer.GiverSuperpower==0?FactionIdentity.Independent:offer.GiverSuperpower;
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(NativeWarAdapt.CargoInboxIndex).Text(template+"_NewDestinationInbox_001");
        w.Params(
        [
            Station("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
            new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
            new("$MissionUtil_Contract_GoTo_System;",offer.DestinationSystemName,39,0),
            new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
            new("$MISSIONUTIL_CONTRACT_REWARD_BONUS;",F6(mission.WarRedirect?.Bonus??0),45,0),
        ]);
        w.U64(CategoryOf(offer)).Text(template+"_NewDestinationInbox_001_Title").Text(template+"_Name")
            .Bool(false).Bool(false).U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(superpower).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32(offer.Hash|0x8000_0000).Text("").ToBitField();
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>Captured RPC87 order [giver, destination] (the reverse of courier); both u8 1, effect type 1 at their own system.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        mission.Offer.DestinationFaction==mission.Offer.GiverFaction
            ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)]
            :[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
              (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,false)];
    public override (ulong System,ulong Faction,string Commodity,int Units)? ReliefCargo(NativeMission mission)=>LiveTrade&&mission.Offer.CargoCommodity.Length>0
        ?(mission.Offer.DestinationSystem,mission.Offer.DestinationFaction,mission.Offer.CargoCommodity,mission.Offer.CargoQuantity):null;
    /// <summary>Captured: the destination faction in Outbreak reads "$MISSIONUTIL_Interaction_Summary_Outbreak_down" type 2; every other summary
    /// "EP_up" type 1. POLICY: other states keep "EP_up" (their keys are not captured for delivery).</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>
        faction==mission.Offer.DestinationFaction&&faction!=mission.Offer.GiverFaction&&mission.Offer.DestinationState.Equals("Outbreak",StringComparison.OrdinalIgnoreCase)
            ?(OutbreakDown,(byte)2):base.TurnInSummary(mission,faction,down);
    /// <summary>Captured abandon: [giver, destination], both −(option 1 reputation).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        mission.Offer.DestinationFaction==mission.Offer.GiverFaction
            ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)]
            :[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true),(mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,false)];
    /// <summary>Captured abandon: i150 = trunc(the offer's fine), q158 = the giver, s160 = the giver's name.</summary>
    public override (long I150,ulong Q158,string S160) PenaltyResult(NativeMission mission)=>
        ((long)Math.Truncate(Fine(mission.Offer)),mission.Offer.GiverFaction,mission.Offer.GiverName);
    /// <summary>
    /// POLICY (no abandon or failure with collected cargo is captured; the captured abandon had collected nothing and its creditDelta was 0):
    /// the mission's cargo leaves every hold, and collected units not delivered are fined pro rata from the depot cash fine, at most the
    /// commander's balance. The depot reputation fine is reported by the depot state only (its effect is not captured).
    /// </summary>
    public override long OnPenalty(AccountState account,NativeMission mission)=>NativeCargoDepotServices.Release(account,mission);
    /// <summary>DECISION (coordinator for the owner, 2026-11-23): a failure releases the cargo but charges no cash; its cost is the held failure fine i150
    /// (NativeMissionFailureFine) and the reputation. An abandon keeps the pro-rata cash fine.</summary>
    public override long OnPenalty(AccountState account,NativeMission mission,bool abandoned)=>NativeCargoDepotServices.Release(account,mission,charge:abandoned);
}
