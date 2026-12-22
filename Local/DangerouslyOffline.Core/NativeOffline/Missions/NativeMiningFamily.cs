using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// A hand-in at the giver of N units of the commander's own cargo, gated by the client's cargo check: commodity altruism 79934 and mining
/// 80007/80008 (INFERRED families, no accepted official run; owner rule 2026-11-03: mining = commodity donation, any source counts).
/// <para>The pattern is the captured one (MISSIONS.md "Salvage" and "Delivery"): the giver VisitStation (the turn-in) is issued only in the state the
/// client's CheckPlayerCargo reaches once the hold carries the units (salvage CheckPlayerCargo#20 → 15 … → 5 [VisitStation, …, CheckPlayerCargo#18]),
/// and the opposite check reports that the units left the hold (delivery t5/t6: each reply arms the other check).</para>
/// <list type="bullet">
/// <item>State 0 (gathering): ship [Timeout#0 t0 fail, panel#2 t1 abandon, CheckPlayerCargo#3 t3 "enough aboard" → 5]; the giver VisitStation#1 t2
/// only once nothing is owed any more (mining: every unit handed in through the depot) or, as a safety net, when the server's hold already covers
/// the units as the objectives are written (<see cref="Issued"/>).</item>
/// <item>State 5 (ready, the salvage return state and its numbering): giver [VisitStation#1 t0 = turn-in], ship [Timeout#0 t1, panel#2 t2,
/// CheckPlayerCargo#4 t5 "no longer enough" → 0]. POLICY: the fall-back to 0 (salvage keeps state 5 on its t5; the owner asked for the fall-back).</item>
/// </list>
/// <para>CheckPlayerCargo payload (catalogue grammar u64, str, u32, 4 bools; OLD unit 12, static RE of predicate 20B0AA0): mission = −1 (the
/// native sentinel of ordinary, non-mission cargo: the filter is exact, so the commander's own units match only −1), the commodity, the units
/// owed, DC = DD = false (the owner/provider category test is bypassed: any source counts, as <see cref="NativeCargoDepotServices.OwnUnits"/>),
/// DE = true in state 0 (fires when the hold carries at least the units) and false in state 5 (fires when it carries fewer), DF = true (armed).
/// Captured checks carried a mission id and DC/DD 1/0; this sentinel form is INFERRED (no official check on ordinary cargo is captured).</para>
/// <para>The state follows the client's report (<see cref="Reported"/>, applied also while dead): the reply never re-arms the check just fired
/// (delivery lesson, live run 8a933390). Payment never depends on the report: the turn-in still needs the owed units in the server's hold.
/// RPC86 echoes the listeners the RPC85 named (captured delivery and salvage) and lists the giver station even when it has no objective of the
/// new state, so a fall-back withdraws the station turn-in the client holds. A refused turn-in (POLICY: no official refusal is captured; the
/// official hand-in is offered only after the check passed) answers that RPC86 and, when the server's hold lacks the units, steps back to 0.</para>
/// <para>The threshold is the units owed when the objective is written; a depot hand-in (mining) changes it on the next RPC86/RPC90 only.</para>
/// </summary>
internal abstract class NativeCargoHandInFamily:NativeMissionFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Gathering=0,Ready=5;
    internal const string CheckCargo="CheckPlayerCargo";
    /// <summary>The native mission id of ordinary (non-mission) cargo: −1 (OLD unit 12).</summary>
    internal const ulong OrdinaryCargo=ulong.MaxValue;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(NativeMissionListener.Ship,0,0,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,2,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.GiverStation,1,2,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        new(NativeMissionListener.Ship,3,3,CheckCargo,NativeMissionTransition.Progress,Gathering,Ready),
        new(NativeMissionListener.GiverStation,1,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Ready),
        new(NativeMissionListener.Ship,0,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Ready),
        new(NativeMissionListener.Ship,2,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Ready),
        new(NativeMissionListener.Ship,4,5,CheckCargo,NativeMissionTransition.Progress,Ready,Gathering),
    ];
    /// <summary>Salvage's captured RPC84 form: the giver station (no objective in state 0) and the ship.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    public override bool ProgressEchoesListeners=>true;
    public override bool ProgressListsGiverStation=>true;
    /// <summary>Captured h148 0 on every salvage and delivery RPC86 (their cargo checks included).</summary>
    public override byte ProgressH148=>0;
    /// <summary>The units still owed (mining: after the depot hand-ins; altruism has no depot, so the whole quantity).</summary>
    internal static int Owed(NativeMission mission)=>Math.Max(0,mission.Offer.CargoQuantity-mission.Delivered);
    /// <summary>The cargo checks only while units are owed (a zero threshold never fires). The state-0 VisitStation only once nothing is owed, or
    /// (POLICY safety net for the INFERRED check form) when the server's hold covers the units as the objectives are written: if the client's check
    /// never fires, the hand-in still appears with the next RPC86/RPC90 (e.g. on docking) once the units are aboard, and never without them.</summary>
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now)=>spec switch
    {
        {Class:CheckCargo}=>Owed(mission)>0,
        {Action:NativeMissionTransition.TurnIn,State:Gathering}=>Owed(mission)==0||mission.HoldCovers,
        _=>true,
    };
    public override void Observe(AccountState account,NativeMission mission)=>mission.HoldCovers=TurnInReady(account,mission);
    /// <summary>The client's cargo report moves the state, dead or alive (see the class remarks).</summary>
    public override void Reported(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(spec.Class!=CheckCargo||spec.Next is not {} next)return;
        // Live evidence for the INFERRED check form (mission −1, DC/DD 0): one line per report the client fires.
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","cargo-check.reported","The client reported its hold for a cargo-gated hand-in.",
            new Dictionary<string,string?>{["family"]=Key,["mission"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),
                ["from"]=mission.State.ToString(CultureInfo.InvariantCulture),["to"]=next.ToString(CultureInfo.InvariantCulture),["owed"]=Owed(mission).ToString(CultureInfo.InvariantCulture)});
        mission.State=next;
    }
    /// <summary>The cargo checks stepped in <see cref="Reported"/>; nothing else progresses.</summary>
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now){}
    /// <summary>A key of the other state (a check or panel fired while the reply that changed the state was in flight, or the giver turn-in the client
    /// still holds after a fall-back) is served with its own spec; the reply lists the current state.</summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>keyState is Gathering or Ready;
    /// <summary>Ready once the owed units are aboard the current ship (untagged units of the commodity, any source).</summary>
    public override bool TurnInReady(AccountState account,NativeMission mission)=>
        account.NativeSave is not null&&NativeCargoDepotServices.OwnUnits(CurrentShip(Current(account)),mission.Offer.CargoCommodity)>=Owed(mission);
    /// <summary>The owed units leave the hold at the turn-in.</summary>
    public override NativeCommanderSave TurnInSave(NativeCommanderSave save,NativeMission mission)=>
        Owed(mission) is var owed and >0?WithShip(save,NativeCargoDepotServices.TakeOwnUnits(CurrentShip(save),mission.Offer.CargoCommodity,owed),save.Snapshot.Credits):save;
    /// <summary>POLICY: a turn-in refused because the hold lacks the units steps back to gathering (the RPC86 then withdraws the station turn-in and
    /// arms the "enough aboard" check again).</summary>
    public override void TurnInRefused(AccountState account,NativeMission mission)
    {
        if(Owed(mission)>0&&!TurnInReady(account,mission))mission.State=Gathering;
    }
    /// <summary>The CheckPlayerCargo payload (see the class remarks).</summary>
    protected static EdServerMissionBitField Check(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        new EdServerMissionBitWriter().U64(OrdinaryCargo).Text(mission.Offer.CargoCommodity).U32((uint)Owed(mission))
            .Bool(false).Bool(false).Bool(spec.State==Gathering).Bool(true).ToBitField();

    // ---------------------------------------------------------------- test mode
    /// <summary>
    /// Test mode (owner rule v58): the commodity is one the giver market sells (a pack row with stock above 0 and a buy price, not prohibited, an
    /// ordinary good), preferring the family's own list; without one, one sold by another market of the same system; without one either, the normal
    /// choice (logged "missions/testmode.no-local-commodity"). The pick is derived from <paramref name="drawn"/> (no board draw moves). Null: keep.
    /// <paramref name="allowed"/> (mining: <see cref="NativeMiningFamily.Mineable"/>) limits every candidate, so a family that can only ask for some
    /// goods never gets another one from a market (owner report: a mining mission asked for micro controllers).
    /// </summary>
    internal static string? TestCommodity(NativeMissionOffer offer,NativeMissionContext context,IReadOnlyList<string> preferred,int drawn,Func<string,bool>? allowed=null)
    {
        string? Pick(EconomyMarket market)
        {
            var sold=market.Commodities.Where(row=>row.Supply>0&&row.BuyPrice>0&&!market.IsProhibited(row.CommodityId)&&NativeMissionCommodities.Ordinary(row.CommodityId))
                .Select(row=>NativeMissionCommodities.Symbol(row.CommodityId)).Where(symbol=>allowed?.Invoke(symbol)!=false).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var own=sold.Where(symbol=>preferred.Contains(symbol,StringComparer.OrdinalIgnoreCase)).ToArray();
            var list=own.Length>0?own:sold;
            return list.Length==0?null:list[(int)((uint)drawn%(uint)list.Length)];
        }
        var markets=context.Economy?.Markets??[];
        if(markets.FirstOrDefault(market=>market.MarketId==context.Market) is {} giver&&Pick(giver) is {} local)return local;
        var other=markets.Where(market=>market.MarketId!=context.Market&&!market.IsFleetCarrier).Select(Pick).FirstOrDefault(symbol=>symbol is not null);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","testmode.no-local-commodity",
            "The giver market sells no commodity the mission can ask for: another market of the system, else the normal commodity.",
            new Dictionary<string,string?>{["family"]=offer.Family,["market"]=context.Market.ToString(CultureInfo.InvariantCulture),
                ["fallback"]=other is null?"normal":"system-market",["commodity"]=other??offer.CargoCommodity});
        return other;
    }
}

/// <summary>
/// Mission_Mining (template 80007, category 46, short name "Mining") and its wing template 80008 ("MiningWing", played solo): bring N tonnes of a
/// mined commodity to the giver station. INFERRED family: the private corpus holds 50 + 32 official board offers (EVIDENCE for the offer shape,
/// variables, q38 0, seven days, option 1 = trunc(1.1·#reward + 10000), the reputation tiers) and no accepted run.
/// <para>INFERRED graph: the cargo-gated hand-in at the giver (<see cref="NativeCargoHandInFamily"/>; results analogue AltruismCredits 79935, the
/// captured hand-in at the giver). Partial hand-ins follow the captured delivery depot (<see cref="NativeCargoDepotServices"/>) in deliver-only
/// mode: PUT mission/cargodepot/deliver at the giver takes untagged units of the commodity from the hold and counts them
/// (<see cref="NativeMission.Delivered"/>); the cargo check and the turn-in then ask only for the units still owed, and the turn-in takes them from
/// the hold (so a client that never calls the depot still completes in one hand-in).</para>
/// <para>POLICY: abandon or failure keeps what was handed in (no refund, no fine: the offer has no fine); option 2/3 values; the reward fit; the
/// wing template has larger quantities and no cargo params on the offer (captured 32/32), with the wing hints 66/67 after the options.</para>
/// </summary>
internal class NativeMiningFamily(bool wing):NativeCargoHandInFamily,INativeCargoDepotFamily
{
    /// <summary>Commodities of the official 80007 offers (wing: the same plus the 80008 ones).</summary>
    internal static readonly string[] Commodities=["LiquidOxygen","Water","Osmium","MethanolMonohydrateCrystals","LithiumHydroxide","Samarium","Cobalt","Praseodymium",
        "Lepidolite","Bromellite","Rutile","HydrogenPeroxide","MethaneClathrate"];
    internal static readonly string[] WingCommodities=[..Commodities,"Bertrandite","Gallite","Coltan","Indite"];
    /// <summary>
    /// The goods a commander can mine (laser, sub-surface and core mining of rings and asteroids; ice-ring chemicals and tritium), as symbols of the
    /// bundled commodity table. POLICY (game knowledge, no client table of ring yields is extracted): the refined metals the table also files under
    /// Metals (aluminium, copper, beryllium, ...), steel, the rare minerals and the goods of later releases whose source is not confirmed are left
    /// out. Every Mining offer asks for one of these (the official lists above are a subset; test mode filters the markets' goods with it).
    /// </summary>
    internal static readonly HashSet<string> Mineable=new(StringComparer.OrdinalIgnoreCase)
    {
        // Metals
        "Gold","Silver","Platinum","Palladium","Osmium","Cobalt","Praseodymium","Samarium","Lanthanum","Thallium","Thorium",
        // Minerals (laser and sub-surface)
        "Bauxite","Bertrandite","Bromellite","Coltan","Cryolite","Gallite","Goslarite","Indite","Jadeite","Lepidolite","LithiumHydroxide",
        "LowTemperatureDiamond","MethaneClathrate","MethanolMonohydrateCrystals","Moissanite","Painite","Pyrophyllite","Rutile","Taaffeite","Uraninite",
        // Minerals (core mining; "Opal" = Void Opals)
        "Alexandrite","Benitoite","Grandidierite","Monazite","Musgravite","Rhodplumsite","Serendibite","Opal",
        // Chemicals (ice rings)
        "Water","LiquidOxygen","HydrogenPeroxide","Tritium",
    };
    /// <summary>EVIDENCE (50/50 official 80007 offers): (tonnes, reputation = influence) pairs; frequency POLICY uniform.</summary>
    internal static readonly (int Units,double Reputation)[] Tiers=[(24,3.96),(28,4.62),(32,5.28),(36,5.94),(30,3.96),(35,4.62),(40,5.28),(45,5.94)];
    /// <summary>Wing tonnages within the official 48..774 range (POLICY picks), reputation 5.94 (most official wing offers).</summary>
    internal static readonly (int Units,double Reputation)[] WingTiers=[(50,5.94),(72,5.28),(84,5.94),(112,5.94),(156,5.94),(220,5.94),(280,5.94),(388,5.94)];
    /// <summary>EVIDENCE: TIME_LEFT 148..168 h after the board (both templates). POLICY: seven days.</summary>
    internal const long OfferSeconds=7*86_400;

    public override string Key=>wing?"MiningWing":"Mining";
    public override string Template=>"Mission_Mining";
    public override ulong TemplateId=>wing?80008UL:80007UL;
    public override uint Category=>46;
    public override string ShortName=>wing?"MiningWing":"Mining";
    /// <summary>INFERRED: the captured delivery turn-in (a commodity hand-in) carried u70 2.</summary>
    public override byte TurnInU70=>2;
    public override int BoardPass=>5;
    public override string? InferredFrom=>"AltruismCredits";
    public bool DepotCollects=>false;
    public (ulong Market,ulong System) DepotDropOff(NativeMission mission)=>(mission.Offer.GiverMarket,mission.Offer.GiverSystem);

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY generation: one offer per giver; a commodity, a tier and #reward = tonnes × (10000 + 2.5 × mean price) (wing: tonnes × (2 × mean + 500));
    /// rough fits over the official offers (water 30 t ≈ 0.31M, osmium 36 t 1.9M..8.5M). EVIDENCE: option 1 = trunc(1.1·#reward + 10000) (50/50).
    /// <para>Mining hotspots (<see cref="NativeMiningHotspots"/>, mission logic Diversity): a hot giver's solo offer (and the state-name family's, which generates
    /// here) asks for a good of the hot list, takes the official reputation weights and the hotspot reward factor; a wing offer is unchanged. The draws are
    /// the same ones, so no other offer moves. In the hotspot step's own stream
    /// (<see cref="NativeMiningHotspotMode.Extra"/>) only a hot giver offers.</para>
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var heat=NativeMiningHotspots.Heat(context,giver);
        if(context.MiningHotspots==NativeMiningHotspotMode.Extra&&heat is null)yield break;
        var list=heat is not null&&!wing?NativeMiningHotspots.Commodities:wing?WingCommodities:Commodities;var tiers=wing?WingTiers:Tiers;
        // Live economy (liveBoard): the same draw weights the official list by the giver's need and economy consume intensity (official mining offers
        // ask for goods the giver does not list, so the list stays); the reward carries the giver's scarcity multiplier.
        var draw=BitConverter.ToUInt32(context.Random(4));
        var commodity=context.Live?.FromList(list,draw)??list[draw%(uint)list.Length];var mean=NativeMissionCommodities.Mean(commodity);
        if(mean<=0)yield break;
        var tierDraw=BitConverter.ToUInt32(context.Random(4));
        var (units,reputation)=heat is not null&&!wing?NativeMiningHotspots.Tier(tierDraw):tiers[tierDraw%(uint)tiers.Length];
        var scarcity=context.Live?.GiverScarcity(commodity)??1;
        var reward=NativeLiveBoard.Scaled(Reward(wing,units,mean),context.VanillaLike?1:scarcity);
        // The reward evidence is all solo (80007): a wing offer keeps its price (and the stack ceiling its old reach); hot wing givers only offer more.
        if(!context.VanillaLike&&heat is not null&&!wing)reward=NativeMiningHotspots.Priced(reward,heat.Factor);
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,TradeRank=Math.Clamp(context.TradeRank,0,8),Options=Options(reward,reputation,context.Random),
            CargoCommodity=commodity,CargoQuantity=units,Scarcity=scarcity>1?scarcity:0,
        };
    }
    /// <summary>#reward POLICY fit (see <see cref="Generate"/>).</summary>
    internal static double Reward(bool wing,int units,long mean)=>Math.Round(wing?units*(2.0*mean+500):units*(10_000+2.5*mean));
    /// <summary>Test mode: a mineable commodity (<see cref="Mineable"/>) the giver market sells (<see cref="NativeCargoHandInFamily.TestCommodity"/>), 1..4 t
    /// (both templates) and the expiry; the reward is the fit on the new commodity and tonnage.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(TestCommodity(offer,context,wing?WingCommodities:Commodities,offer.CargoQuantity,Mineable.Contains) is {} commodity&&NativeMissionCommodities.Mean(commodity)>0)
        {
            // A new commodity has its own scarcity (live economy), not the drawn one's.
            if(commodity!=offer.CargoCommodity&&context.Live is {} live)offer.Scarcity=live.GiverScarcity(commodity) is var factor&&factor>1?factor:0;
            offer.CargoCommodity=commodity;
        }
        var units=NativeMissionTestMode.CargoUnits(offer.CargoQuantity);var reward=NativeLiveBoard.Scaled(Reward(wing,units,NativeMissionCommodities.Mean(offer.CargoCommodity)),context.VanillaLike?1:NativeLiveBoard.Factor(offer));
        offer.CargoQuantity=units;offer.BaseReward=reward;offer.Options=Options(reward,offer.Options[0].Reputation,context.Random);
        return true;
    }
    /// <summary>Captured layouts "credits | influence boost | commodity" (official option 2/3 are often microresources, not served). Option 2 POLICY:
    /// 10% of option 1 and the PROVEN delivery rate of 100000 credits per point; option 3 POLICY as the delivery commodity option.</summary>
    internal static List<NativeMissionOption> Options(double reward,double reputation,Func<int,byte[]> random)
    {
        var first=Math.Truncate(1.1*reward+10_000);var minor=Math.Round(0.1*first);
        var boosted=Math.Round(reputation+Math.Min(30,(first-minor)/100_000),6);
        var start=(int)(BitConverter.ToUInt32(random(4))%(uint)NativeDeliveryFamily.RewardCommodities.Length);
        var commodity=NativeDeliveryFamily.RewardCommodities[start];var mean=Math.Max(1,NativeMissionCommodities.Mean(commodity));
        var units=(int)Math.Clamp(Math.Round(0.3*first/mean),33,63);
        return
        [
            new(){Credits=first,Reputation=reputation,Influence=reputation,Boost=0},
            new(){Credits=minor,Reputation=reputation,Influence=boosted,Boost=2},
            new(){Credits=Math.Max(0,Math.Truncate(first-units*mean)),Reputation=reputation,Influence=reputation,Boost=3,Commodity=commodity,CommodityQuantity=units},
        ];
    }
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
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",$"{offer.CargoCommodity},${offer.CargoCommodity}_Name;",29,1),
        new("$MISSIONUTIL_CONTRACT_CARGO_QUANTITY;",offer.CargoQuantity.ToString(CultureInfo.InvariantCulture),9,1),
    ];
    private static EdServerMissionParam GiverStation(NativeMissionOffer offer)=>new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),
        $"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0);
    /// <summary>EVIDENCE: the official param order (80007: route to the giver, cargo, time, rank, tips, options; 80008: no cargo params, wing hints last).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        GiverStation(offer),
        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",$"{offer.GiverSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(0)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.GiverSystem.ToString(CultureInfo.InvariantCulture),offer.GiverSystemName),22,0),
        ..(wing?[]:CargoParams(offer)),
        TimeLeft(offer.Expiry),
        RequiredTradeRank(offer),
        new("","Mission_Mining_Tip",40,0),
        new("","Mission_CargoSpace_Tip",40,0),
        ..OptionParams(offer),
        ..(wing?new EdServerMissionParam[]{new("","MissionUtil_Contract_WingRecommended",66,0),new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0)}:[]),
    ];
    /// <summary>EVIDENCE: the official variable list of both templates, in order (startStationSystemName twice, as captured).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#commodityName=${offer.CargoCommodity}_Name;:#commodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}:#minorFaction={offer.GiverName}"
        +$":#reward={F6(offer.BaseReward)}:#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#startSystem={offer.GiverSystemName}:#destinationStationName={offer.GiverMarketName}:#destinationStationSystemName={offer.GiverSystemName}"
        +$":#startStationSystemName={offer.GiverSystemName}"+Contact(offer);
    /// <summary>EVIDENCE: q38 0 on every official offer of both templates.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>0;

    // ---------------------------------------------------------------- objectives (INFERRED payloads: catalogue grammars, captured param forms)
    /// <summary>The template name of the panel and the giver hand-in (default <see cref="NativeMissionFamily.Template"/>, the base name for every
    /// offer; a family whose template names carry their own client text sets, e.g. the Thargoid-war supply contracts, returns the offer's name).</summary>
    protected virtual string HandInTemplate(NativeMissionOffer offer)=>Template;
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            EdServerMissionObjectiveCodec.Timeout=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1),
            CheckCargo=>Check(mission,spec),
            EdServerMissionObjectiveCodec.Panel=>EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=HandInTemplate(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    ..CargoParams(offer),GiverStation(offer),new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                    TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),..OptionParams(offer),
                ],
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=CategoryOf(offer),Flags=BigInteger.Zero,ShortName=ShortName,
            }),
            _=>EdServerMissionObjectiveCodec.WriteVisitStation(new()
            {
                // The salvage hand-in at the giver (captured Kind 0, giver as station faction) carrying the cargo and option blocks.
                Template=HandInTemplate(offer),Params=[..CargoParams(offer),..OptionParams(offer)],Kind=0,Category=CategoryOf(offer),StationFaction=offer.GiverFaction,
                ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
            }),
        };
    }

    // ---------------------------------------------------------------- results (ready and the hold change: NativeCargoHandInFamily)
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>INFERRED (donation analogue: one faction, the giver).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}

/// <summary>
/// Mission_Altruism (template 79934, category 42, short name "Altruism"): donate N units of a commodity at the giver station. INFERRED family: 10
/// official board offers (EVIDENCE for the offer shape, variables, q38 = the seconds left, the donation reputation/influence pairs) and no
/// accepted run. Built from AltruismCredits 79935 (captured end to end): the same results and one option; the hold carries the donation instead
/// of the balance, and the hand-in is cargo-gated (<see cref="NativeCargoHandInFamily"/>: offered only once the hold carries the donation).
/// <para>POLICY: the turn-in needs the whole quantity aboard the current ship (untagged units of the commodity, any source) and takes it; credits 0;
/// 48 hours.</para>
/// </summary>
internal class NativeAltruismFamily:NativeCargoHandInFamily
{
    /// <summary>Commodities of the official offers.</summary>
    internal static readonly string[] Commodities=["Animalmeat","NaturalFabrics","EmergencyPowerCells","CoolingHoses","NeofabricInsulation","ComputerComponents","Wine",
        "InsulatingMembrane","Polymers"];
    /// <summary>EVIDENCE: TIME_LEFT 24.6..47.2 h after the board. POLICY 48 h.</summary>
    internal const long OfferSeconds=48*3600;

    public override (ulong System,ulong Faction,string Commodity,int Units)? ReliefCargo(NativeMission mission)=>
        (mission.Offer.GiverSystem,mission.Offer.GiverFaction,mission.Offer.CargoCommodity,mission.Offer.CargoQuantity);
    public override string Key=>"Altruism";
    public override string Template=>"Mission_Altruism";
    public override ulong TemplateId=>79934;
    public override uint Category=>42;
    public override string ShortName=>"Altruism";
    /// <summary>INFERRED (donation turn-in u70 3).</summary>
    public override byte TurnInU70=>3;
    public override int BoardPass=>5;
    public override string? InferredFrom=>"AltruismCredits";
    /// <summary>One offer per giver: the donation tier's (reputation, influence) (EVIDENCE: the official pairs are the donation ones), a commodity and
    /// 12..54 units (the official range; POLICY uniform).</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        // Live economy (liveBoard): aid only where a crisis state calls for it (docs/ECONOMY-LIVE.md section 5; nothing drawn otherwise), and the
        // same draw picks a good the giver needs (a buy row its states raise), else the official list.
        if(context.Live is {Aid:false})yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var tier=NativeDonationFamily.Tiers[Draw((uint)NativeDonationFamily.Tiers.Length)];
        var draw=BitConverter.ToUInt32(context.Random(4));
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=0,Options=[new(){Credits=0,Reputation=tier.Reputation,Influence=tier.Influence}],
            CargoCommodity=context.Live?.Relief(draw)??Commodities[draw%(uint)Commodities.Length],CargoQuantity=12+(int)Draw(43),
        };
    }
    /// <summary>Test mode: a commodity the giver market sells (<see cref="NativeCargoHandInFamily.TestCommodity"/>), 1..4 units and the expiry (credits 0
    /// and the tier's reputation do not depend on the commodity or the quantity).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(TestCommodity(offer,context,Commodities,offer.CargoQuantity) is {} commodity)offer.CargoCommodity=commodity;
        offer.CargoQuantity=NativeMissionTestMode.CargoUnits(offer.CargoQuantity);
        return true;
    }
    private static EdServerMissionParam[] CargoParams(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",$"{offer.CargoCommodity},${offer.CargoCommodity}_Name;",29,1),
        new("$MISSIONUTIL_CONTRACT_CARGO_QUANTITY;",offer.CargoQuantity.ToString(CultureInfo.InvariantCulture),9,1),
    ];
    /// <summary>EVIDENCE: the official param order (6 of 10 offers: the type-21 station form with the vague-route note).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..CargoParams(offer),
        GoToStation(offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",$"{offer.GiverSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(0)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.GiverSystem.ToString(CultureInfo.InvariantCulture),offer.GiverSystemName),22,0),
        TimeLeft(offer.Expiry),
        new("$MissionUtil_Reputation_Effect;",F6(offer.Options[0].Reputation),34,1),
        new("$MissionUtil_Influence_Effect;",F6(offer.Options[0].Influence),35,1),
        new("","$MISSIONUTIL_CONTRACT_GOTO_STATION_INVALID_VAGUE;",28,1),
        new("","Mission_TradeRoute_Tip",40,0),
        new("","Mission_CargoSpace_Tip",40,0),
        new("","Mission_CreditsAvailable_Tip",40,0),
    ];
    /// <summary>EVIDENCE: the official variable list (10/10).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#DestinationSystemStationName={offer.GiverSystemName}:#destinationStationName={offer.GiverMarketName}:#destinationStationSystemName={offer.GiverSystemName}"
        +Contact(offer);
    /// <summary>EVIDENCE: q38 = the seconds left on the offer (as the donation).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            EdServerMissionObjectiveCodec.Timeout=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)offer.Expiry,1),
            CheckCargo=>Check(mission,spec),
            EdServerMissionObjectiveCodec.Panel=>EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=TemplateFor(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    ..CargoParams(offer),GoToStation(offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
                    new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                    new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                    TimeLeft(offer.Expiry),new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                ],
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=CategoryOf(offer),Flags=BigInteger.Zero,ShortName=ShortName,
            }),
            _=>EdServerMissionObjectiveCodec.WriteVisitStation(new()
            {
                Template=TemplateFor(offer),Params=[..CargoParams(offer),TimeLeft(offer.Expiry)],Kind=3,Category=CategoryOf(offer),StationFaction=offer.GiverFaction,
                ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.GiverMarket,
            }),
        };
    }
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>0;
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
