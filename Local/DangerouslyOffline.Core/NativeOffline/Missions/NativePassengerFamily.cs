using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_PassengerBulk (template 80094, category 35, short name "PassengerBulk"): carry a group of passengers in the ship's passenger cabins
/// from the giver's station to a destination station, offered on the passenger lounge board (RPC80 PassengerBoard). Captured end to end twice
/// (private corpus, Passengers, capture of 2026-10-26: the REBEL_ARRIVING run turned in at its destination in state 0; the AIDWORKER_ARRIVING run
/// moved to state 5 on its t4 timer, received the new-destination inbox offer, ignored it and turned in at the original destination in state 5)
/// plus 45 official offers. Shapes, proofs and policies: testing_tools/living-world/backend/MISSIONS.md "Passengers".
/// <para>All eight official variants are generated (<see cref="Variants"/>); two have a captured run. The client allocates the passengers to cabins and sends the allocation in the accept
/// context ("passenger"); the server checks it against the current ship's passenger cabins and refuses the accept otherwise.</para>
/// <para>Not sealed: the INFERRED lounge templates (VIP 80099/80101, evacuation 80095: <see cref="NativePassengerVipFamily"/>,
/// <see cref="NativePassengerEvacuationFamily"/>) reuse the cabins, graph and results with their own identity, variants and offer params (hooks
/// below; every default is the captured 80094 behaviour).</para>
/// </summary>
internal class NativePassengerFamily:NativeMissionFamily
{
    /// <summary>The far-star premium is priced inside the family (NativeFarStationReward.Scale on #reward before the options derive).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.InFamily;
    /// <summary>The far-star bonus and the planetary premium this family priced into #reward (PricedReward / Generate).</summary>
    internal override double InFamilyPremium(NativeMissionOffer offer)=>NativeMissionPremiums.FarAndPlanetary(offer);
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const string PlayerDies="PlayerDies",Arrived="PlayerArrivedInSystem2",Inbox="InboxMessage";
    /// <summary>The state the captured t4 timer moved the mission to (new-destination inbox offered).</summary>
    internal const uint Redirected=5;
    /// <summary>Private bounds: cabin slots per mission and passengers per cabin row.</summary>
    internal const int MaximumCabins=16,MaximumPassengers=1024,MaximumCabinRows=32;
    internal const string ContextKey="passenger";
    internal const string SecurityUp="$MISSIONUTIL_Interaction_Summary_SP_up";
    /// <summary>The u32 after the station faction in both captured destination VisitStations (other families carry the contact seed there).</summary>
    internal const uint VisitWord7=2269274768;
    /// <summary>Captured mission timers after a t6 re-arm: t5, t4 and t3 at +338, +398 and +458 s (identical over 5 re-arms of both runs).</summary>
    internal const long T5Seconds=338,T4Seconds=398,T3Seconds=458;
    /// <summary>The t2 failure timer before the panel expiry (captured 1445 and 1398 s). POLICY 1400.</summary>
    internal const long FailLeadSeconds=1400;
    /// <summary>POLICY: mission length (captured TIME_LEFT 11052 and 11833 s after the board was sent) and the offer's listing (q38 1211..1794 s).</summary>
    internal const long MissionSeconds=11_400,ListedSeconds=1_200;

    /// <summary>A generated variant: template name, passenger type, cabin class, passenger count range, whether option 2 is a commodity
    /// (captured AIDWORKER layout), the giver's RPC87 summary (captured EP_up for REBEL, SP_up for AIDWORKER), whether t4 redirects, and whether the
    /// RPC87 lists the giver first (captured REBEL [giver, destination], AIDWORKER [destination, giver]). Classes: cabin classes drawn per offer with
    /// their official offer counts, replacing <see cref="CabinClass"/> (null: always CabinClass). Options: 3, or 2 (credits, reputation boost).</summary>
    internal sealed record PassengerVariant(string Name,string Type,int CabinClass,int MinCount,int MaxCount,bool CommodityOption,string Summary,bool Redirect,bool GiverFirst,
        (int Class,int Weight)[]? Classes=null,int Options=3,int MinimumLevel=0,int MaximumLevel=1);
    /// <summary>
    /// The seven official PassengerBulk variants of corpus v4 plus POLITICIAN_ARRIVING (2026-11-05) and POLPRISONER_ARRIVING and SECURITY_ARRIVING
    /// (2026-11-07) (62 offers of template 80094 in corpus v4; frequency POLICY: uniform, so every variant shows and the
    /// captured two stay pairable). EVIDENCE per variant: name, passenger type (offer record 50 and #passenger1Type), cabin classes with their offer
    /// counts, the count range of the official offers, every offer's warnings and tips (HostileShips, Route, ThargoidWar: 62/62) and the option layout.
    /// REBEL (1 offer, count 16; captured run) and AIDWORKER (5 offers, 24..63; captured run) keep their earlier POLICY count ranges 8..24 and 16..48.
    /// The other eight have no accepted run: summary EP_up, no redirect, giver first (the REBEL results) are POLICY, and the commodity option follows the
    /// majority of their offers' layouts (Tourist 23/43, Business 5/10, Medical 1/1, POW 1/1 carry one; Refugee 0/1, whose one offer has two options).
    /// </summary>
    internal static readonly PassengerVariant[] Variants=
    [
        new("Mission_PassengerBulk_REBEL_ARRIVING","Terrorist",0,8,24,false,NativeMissionServices.InteractionUp,false,true,MinimumLevel:5,MaximumLevel:6),
        new("Mission_PassengerBulk_AIDWORKER_ARRIVING","AidWorker",1,16,48,true,SecurityUp,true,false),
        // Tourist: 43 offers, classes 1/2/3 = 15/17/11, 14..80 passengers.
        new("Mission_PassengerBulk","Tourist",1,14,80,true,NativeMissionServices.InteractionUp,false,true,[(1,15),(2,17),(3,11)]),
        // Business: 10 offers, classes 1/2/3 = 4/1/5, 21..80 passengers.
        new("Mission_PassengerBulk_BUSINESS_ARRIVING","Business",1,21,80,true,NativeMissionServices.InteractionUp,false,true,[(1,4),(2,1),(3,5)]),
        // One offer each: Medical class 1 x 72, POW class 1 x 80, Refugee class 1 x 36 (credits and reputation options only).
        new("Mission_PassengerBulk_MEDICAL_ARRIVING","Medical",1,72,72,true,NativeMissionServices.InteractionUp,false,true),
        new("Mission_PassengerBulk_PRISONEROFWAR_LEAVING","POW",1,80,80,true,NativeMissionServices.InteractionUp,false,true,MinimumLevel:5,MaximumLevel:6),
        new("Mission_PassengerBulk_REFUGEE_LEAVING","Refugee",1,36,36,false,NativeMissionServices.InteractionUp,false,true,Options:2),
        // Capture full-20261105-015004 (lounge, 1 offer): Politician class 3 x 36. Its option layout is not decoded: the commodity layout of the
        // majority (POLICY), as the other one-offer variants.
        new("Mission_PassengerBulk_POLITICIAN_ARRIVING","Politician",3,36,36,true,NativeMissionServices.InteractionUp,false,true),
        // Capture full-20261107-105116 (official boards of 2026-11-07): pure name variants with the bulk params and variables exactly, each name with
        // the complete client localisation set of POLITICIAN_ARRIVING (build 334925, 44 keys). POLPRISONER: 1 offer, PoliticalPrisoner class 1 x 60,
        // a cargo option. SECURITY: 2 offers, Security class 1 x 30 and x 80, one with two options (credits, reputation boost), one with a
        // micro-resource option: the two-option layout (POLICY). No accepted run: summary, redirect, giver order and display danger as the defaults.
        new("Mission_PassengerBulk_POLPRISONER_ARRIVING","PoliticalPrisoner",1,60,60,true,NativeMissionServices.InteractionUp,false,true),
        new("Mission_PassengerBulk_SECURITY_ARRIVING","Security",1,30,80,false,NativeMissionServices.InteractionUp,false,true,Options:2),
    ];
    /// <summary>Base reputation = influence of official passenger offers (3.96, 4.62, 5.28, 5.94 over 45 offers; frequency POLICY uniform).</summary>
    internal static readonly double[] Reputations=[3.96,4.62,5.28,5.94];
    /// <summary>Commodity rewards: the three of the official passenger offers first, then the delivery list (POLICY).</summary>
    internal static readonly string[] RewardCommodities=["ResonatingSeparators","SkimerComponents","NonLethalWeapons",..NativeDeliveryFamily.RewardCommodities];
    private static readonly Regex Allocation=new("^([A-Za-z0-9_]{1,64})\\+([0-9]{1,4})\\z",RegexOptions.CultureInvariant);
    private static readonly Regex CabinModule=new("^Int_PassengerCabin_Size([0-9])_Class([1-4])\\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);

    public override string Key=>"Passengers";
    public override string Template=>"Mission_PassengerBulk";
    public override ulong TemplateId=>80094;
    public override uint Category=>35;
    public override string ShortName=>"PassengerBulk";
    /// <summary>Captured u70 0 on both passenger turn-ins.</summary>
    public override byte TurnInU70=>0;
    /// <summary>Captured h148 0 on every passenger RPC86 (13/13).</summary>
    public override byte ProgressH148=>0;
    /// <summary>Captured: an RPC85 naming the destination station and the ship gets both listeners back (station first).</summary>
    public override bool ProgressEchoesListeners=>true;
    public override bool PassengerBoard=>true;
    /// <summary>The passengers ask for a new destination when theirs becomes a war system (docs/TW-WAR-BOARDS-SPEC.md 16.3); families with their own graph
    /// or a destination at war by design override it.</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.Passenger;
    /// <summary>A new destination follows the generation rule (<see cref="Generate"/>): a minor faction's station (a superpower station would move no reputation at turn-in).</summary>
    internal override bool WarFallbackCandidate(NativeMissionOffer offer,NativeMissionDestination value)=>!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant.Length>0?offer.Variant:Template;
    /// <summary>The captured graph (states 0 and 5), plus the war redirect state for a family the war redirects (<see cref="WarRedirect"/>).</summary>
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives??=WarRedirect==NativeWarRedirectKind.Passenger?[..Graph,..WarGraph]:Graph;
    private IReadOnlyList<NativeMissionObjectiveSpec>? objectives;
    private static readonly NativeMissionObjectiveSpec[] Graph=
    [
        // State 0 (captured RPC84/RPC86 order). t3 never fired in the captures (POLICY no effect); t5 fired twice without effect (PROVEN);
        // t6 (time 0) fires on every new ship listener and re-arms t3..t5 (PROVEN); t4 moved the AIDWORKER run to state 5 (PROVEN, 1 sample).
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,7,3,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,8,4,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,9,5,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,24,6,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Progress),
        new(NativeMissionListener.Ship,20,7,PlayerDies,NativeMissionTransition.Fail),
        new(NativeMissionListener.Ship,41,8,Arrived,NativeMissionTransition.Fail),
        new(NativeMissionListener.DestinationStation,0,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn),
        // State 5 (captured RPC86/RPC90): the inbox offer (its answer is not captured: POLICY no effect), and the turn-in still at the destination.
        new(NativeMissionListener.Ship,13,0,Inbox,NativeMissionTransition.Progress,Redirected),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Redirected),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Redirected),
        new(NativeMissionListener.Ship,20,3,PlayerDies,NativeMissionTransition.Fail,Redirected),
        new(NativeMissionListener.Ship,41,5,Arrived,NativeMissionTransition.Fail,Redirected),
        new(NativeMissionListener.DestinationStation,0,4,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Redirected),
    ];
    /// <summary>The war redirect (docs/TW-WAR-BOARDS-SPEC.md 16.3, NativeWarAdapt.RedirectedState): the state-5 objectives under their own keys, the inbox naming
    /// the new destination the server switched to.</summary>
    private static readonly NativeMissionObjectiveSpec[] WarGraph=
    [
        new(NativeMissionListener.Ship,13,0,Inbox,NativeMissionTransition.Progress,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,6,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,20,3,PlayerDies,NativeMissionTransition.Fail,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.Ship,41,5,Arrived,NativeMissionTransition.Fail,NativeWarAdapt.RedirectedState),
        new(NativeMissionListener.DestinationStation,0,4,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,NativeWarAdapt.RedirectedState),
    ];
    /// <summary>Death order (as the on-foot settlement and NPC contact families, 0e5ca095), for every passenger family (bulk, VIP, evacuation,
    /// crisis and Thargoid-war variants, Sightseeing, the long-distance expedition): the ship's PlayerDies fails the mission whichever arrives first,
    /// the death report (HTTP) or the PlayerDies RPC85 (UDP); before, a PlayerDies after the death report was answered unchanged and the mission
    /// outlived the death. Only a PlayerDies whose action is Fail acts: it stays terminal (the penalty once; a repeated PlayerDies finds no held
    /// mission and closes empty). Nothing else acts while dead (no turn-in, abandon, timeout or progress).</summary>
    public override bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>spec.Class==PlayerDies&&spec.Action==NativeMissionTransition.Fail;
    internal PassengerVariant VariantOf(NativeMissionOffer offer)=>KnownVariants.FirstOrDefault(value=>value.Name==offer.Variant)??VariantTable[0];
    /// <summary>Owner display POLICY, not the commander's trade rank and not an accept requirement. No shared board RNG draw.
    /// The actual passenger record's VIP+wanted tail takes precedence over its ordinary variant range.</summary>
    internal int DangerLevel(NativeMissionOffer offer)
    {
        var variant=VariantOf(offer);
        var (minimum,maximum)=RecordTail(offer)=="+1+1"?(7,8):(variant.MinimumLevel,variant.MaximumLevel);
        return minimum+(int)(offer.Hash%(uint)(maximum-minimum+1));
    }
    internal EdServerMissionParam DangerParam(NativeMissionOffer offer)=>RequiredTradeRank(DangerLevel(offer));
    // ---------------------------------------------------------------- variant hooks (defaults: the captured 80094 rules)
    /// <summary>The generated variants (default <see cref="Variants"/>).</summary>
    protected virtual PassengerVariant[] VariantTable=>Variants;
    /// <summary>The variants a giver in that pack state (letters only, e.g. "War", "CivilWar", "Expansion", "Boom") draws from; default
    /// <see cref="VariantTable"/> for every state. A family with state-specific official names returns a longer table for a matching state only, so
    /// a giver in any other state draws exactly as before (same table, same draws).</summary>
    protected virtual PassengerVariant[] VariantsFor(string state)=>VariantTable;
    /// <summary>Every variant an offer of this family can carry (the lookup of <see cref="VariantOf"/>; default <see cref="VariantTable"/>).</summary>
    protected virtual IEnumerable<PassengerVariant> KnownVariants=>VariantTable;
    /// <summary>Every variant this family can serve (<see cref="KnownVariants"/>), for the destination-rule audit (docs/MISSION-LOGIC-SPEC.md section 17).</summary>
    internal IEnumerable<PassengerVariant> ServedVariants=>KnownVariants;
    /// <summary>The giver's pack state as the board records it on the offer (NativeMissionServices.Place: the system pack faction of the giver's
    /// name), letters only; "" when unknown.</summary>
    internal static string GiverState(NativeMissionContext context,StarsystemFaction giver)
        =>new((context.Economy?.Factions.FirstOrDefault(value=>value.Name==giver.Name)?.State??"").Where(char.IsAsciiLetter).ToArray());
    /// <summary>Base reputation = influence tiers (default <see cref="Reputations"/>).</summary>
    protected virtual double[] ReputationTable=>Reputations;
    /// <summary>Mission length and the offer's listing before its random part (defaults <see cref="MissionSeconds"/>, <see cref="ListedSeconds"/>).</summary>
    protected virtual long DurationSeconds=>MissionSeconds;
    protected virtual long ListingSeconds=>ListedSeconds;
    /// <summary>Option 1 credits (default the 80094 fit <see cref="Reward(int,int,double,double)"/>).</summary>
    protected virtual double OfferReward(int count,int cabinClass,double ly,double ls)=>Reward(count,cabinClass,ly,ls);
    /// <summary>The board's factor on <see cref="OfferReward"/> (default: unchanged; the Thargoid-war evacuation applies the war file's reward scale).</summary>
    protected virtual double ScaledReward(NativeMissionContext context,double reward)=>reward;
    /// <summary>Option 1 credits as offered: <see cref="OfferReward"/> with the POLICY far-station bonus (<see cref="NativeFarStationReward"/>), the one
    /// place this family and its variants (VIP, evacuation) price an offer before its options and redirect bonus are derived. Sightseeing has its own
    /// generation and does not use it (its stops are beacons and its turn-in is at the giver). A surface destination adds the POLICY planetary premium
    /// (<see cref="NativeMissionPads.Premium"/>).</summary>
    protected double PricedReward(int count,int cabinClass,double ly,double ls,bool surface=false)=>NativeMissionPads.Premium(NativeFarStationReward.Scale(OfferReward(count,cabinClass,ly,ls),ls),surface);
    /// <summary>Option 1 of a route offer (PASSENGER-ROUTES.md): the family's price with the distance clamped to the reward fit's own range (its exp(0.046·ly) holds only there:
    /// raw, the official 54..64 ly VIP offers come out 6.7..29 times too high), times the route factor, within the route ceiling.</summary>
    protected double RoutePriced(NativePassengerRouteTable? table,double factor,int count,int cabinClass,double ly,double ls,bool surface=false)
    {
        table??=NativePassengerRouteTable.Bundled;
        return table.Priced(PricedReward(count,cabinClass,Math.Min(ly,table.FitLy),ls,surface),factor,ly);
    }
    /// <summary>Whether this family's offers can take a route destination (bulk and VIP; the evacuation and Thargoid-war variants keep their own destinations).</summary>
    protected virtual bool Routed=>Key=="Passengers";
    internal bool UsesRoutes=>Routed;
    /// <summary>Whether this family evacuates its passengers: every passenger type is then an evacuee for the destination rules
    /// (<see cref="NativePassengerDestinationPolicy"/>, docs/MISSION-LOGIC-SPEC.md section 17). Default false (the type decides).</summary>
    internal virtual bool Evacuates=>false;
    /// <summary>The destination-rule group of a variant's passengers.</summary>
    internal NativePassengerGroup GroupOf(PassengerVariant variant)=>NativePassengerDestinationPolicy.GroupOf(variant.Type,Evacuates);
    /// <summary>The system-state mask served on every <c>PlayerArrivedInSystem2</c> → Fail objective (objective 41 here, #60 of Sightseeing and the
    /// long-distance expedition): 0 for every family (OWNER RULE 2026-11-18, docs/TW-WAR-BOARDS-SPEC.md section 16.2: the war adapts missions, the server
    /// alone decides; the client never fails one for a war state). Captured: <see cref="ThargoidWarStates"/> in every sample; the client fires the objective
    /// in the system the player is in, so a mission given in or bound for a war system that EDO_TW_WORLD shows in one of those states failed at the undock
    /// or on arrival (TEST 1c2b8d2b). The record keeps its captured shape; only the forbidden-state bits are cleared.</summary>
    internal const ulong ArrivalForbiddenStates=0;
    /// <summary>The captured objective-41 mask: system states 33..36 (Thargoid probing, harvest, controlled, stronghold). Never served (see <see cref="ArrivalForbiddenStates"/>).</summary>
    internal const ulong ThargoidWarStates=0x1E_0000_0000;
    /// <summary>The two trailing fields of the passenger record (captured "+0+0" bulk; "+1+0" VIP, "+1+1" a wanted VIP).</summary>
    protected virtual string RecordTail(NativeMissionOffer offer)=>"+0+0";
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem);
    /// <summary>The passengers must be aboard: the current ship is the one whose cabins took them at accept (POLICY).</summary>
    public override bool TurnInReady(AccountState account,NativeMission mission)=>
        account.NativeSave?.ExportCurrent(account).Snapshot.CurrentVesselId==mission.PassengerVessel;
    /// <summary>t6 re-arms the passenger timers at the call's time; t4 opens the redirect state for a redirect variant (POLICY: the REBEL
    /// variant's t4 was never sent, so it has no effect there).</summary>
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now)
    {
        if(mission.State==0&&spec.Transition==6)mission.TimerBase=now;
        if(mission.State==0&&spec.Transition==4&&VariantOf(mission.Offer).Redirect)mission.State=Redirected;
    }
    /// <summary>b168/b169: captured (false, true) for the class-0 REBEL run and (true, true) for the class-1 AIDWORKER run on every RPC86 and the
    /// RPC87. POLICY: b168 follows a cabin class of at least 1 (the captures cannot tell it from the giver relationship or the variant).</summary>
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(mission.Offer.CabinClass>=1,true);

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY generation: up to two offers per giver to destination candidates (another market, a minor faction controller), each a captured
    /// variant with a count in its range, a reputation tier and alternative/slavery destinations drawn from the other candidates. Option 1 credits
    /// POLICY fit (45 official offers, log least squares; residual ×0.35..×1.85): count × exp(7.11 + 0.046·ly + 0.0525·ln(1 + ls) + 0.916·class).
    /// Option 2/3 follow the captured layouts; a reputation or influence option pays option 1 − 100000 × boost (PROVEN on the captured influence
    /// option), at least 10000 (captured REBEL); a commodity option pays trunc(option 1 − units × mean price) (the delivery rule).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var candidates=context.Destinations.Where(value=>value.Market!=context.Market&&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128).ToArray();
        // PASSENGER-ROUTES.md: only for a giver the route view lists and a family that can be routed; with no view nothing below draws, so that board is unchanged.
        var routes=context.Test is null&&Routed?context.Routes:null;
        if(candidates.Length==0&&routes is null)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        // The start draw (4 bytes, as before) picks the ordinary destinations by the POLICY weighting (NativeMissionPads.Pick; the second slot rotated).
        var startDraw=candidates.Length>0?BitConverter.ToUInt32(context.Random(4)):0u;var picked=new List<int>();
        var table=VariantsFor(GiverState(context,giver));
        var slots=routes is null?Math.Min(2,candidates.Length):2;
        for(var i=0;i<slots;i++)
        {
            var route=routes?.Pick(Key,Draw);
            if(route is null&&i>=candidates.Length)continue; // an ordinary slot needs its own candidate
            var index=route is null?NativeMissionPads.Pick(candidates,System.Numerics.BitOperations.RotateLeft(startDraw,13*i),picked):-1;
            if(index>=0)picked.Add(index);
            var destination=route?.Destination??candidates[index];
            var pool=route is {Route.Variants.Count:>0}?KnownVariants.Where(value=>route.Route.Variants.Contains(value.Name)).ToArray():table;
            if(pool.Length==0)pool=table;
            var variant=pool[Draw((uint)pool.Length)];
            // Destination rules (owner 2026-11-21, docs/MISSION-LOGIC-SPEC.md section 17): passengers who may not travel there (refugees, tourists,
            // politicians into a system under Thargoid attack, evacuees into a crisis) take another ordinary candidate they may go to, picked by the slot's
            // own start draw (no draw); with none, this slot offers nothing, but it still takes every draw of the slot (built and not yielded), so the
            // family's later slots and the board stream after it draw as before. A board where every pick is allowed draws and offers exactly as before.
            var group=GroupOf(variant);
            int[]? allowed=NativePassengerDestinationPolicy.Allows(context,group,destination)?null
                :[..Enumerable.Range(0,candidates.Length).Where(k=>NativePassengerDestinationPolicy.Allows(context,group,candidates[k]))];
            var dropped=allowed is {Length:0};
            if(allowed is {Length:>0})
            {
                if(index>=0)picked.Remove(index);
                var avoid=Enumerable.Range(0,allowed.Length).Where(position=>picked.Contains(allowed[position])).ToArray();
                index=allowed[NativeMissionPads.Pick(allowed.Select(k=>candidates[k]).ToArray(),System.Numerics.BitOperations.RotateLeft(startDraw,13*i),avoid)];
                picked.Add(index);
                destination=candidates[index];route=null;
            }
            var count=variant.MinCount+(int)Draw((uint)(variant.MaxCount-variant.MinCount+1));
            var cabinClass=variant.Classes is {} classes?CabinClassOf(classes,Draw((uint)classes.Sum(value=>value.Weight))):variant.CabinClass;
            var reputation=ReputationTable[Draw((uint)ReputationTable.Length)];
            var others=candidates.Where(value=>value.Market!=destination.Market).ToArray();
            // The alternative destination (the redirect inbox names it) follows the same rules: the drawn one, else the next allowed one in list order, else
            // the destination itself. The draw is the same either way.
            var alt=others.Length>0?Allowed(others,(int)Draw((uint)others.Length),value=>NativePassengerDestinationPolicy.Allows(context,group,value))??destination:destination;
            var slavery=others.Length>0?others[Draw((uint)others.Length)]:destination;
            var surface=destination.Surface||destination.Settlement;
            var reward=context.VanillaLike?OfferReward(count,cabinClass,destination.DistanceLy,destination.DistanceLs):ScaledReward(context,route is null?PricedReward(count,cabinClass,destination.DistanceLy,destination.DistanceLs,surface)
                :RoutePriced(routes!.Table,route.Factor,count,cabinClass,destination.DistanceLy,destination.DistanceLs,surface));
            var offer=new NativeMissionOffer
            {
                Family=Key,Expiry=context.Now+DurationSeconds+(route is null?0:NativePassengerRouteTable.ExtraSeconds(destination.DistanceLy,DurationSeconds)),RouteFactor=route?.Factor??0,RouteName=route?.Route.Name,
                PassengerWanted=route is not null&&NativePassengerRouteBoard.Wanted(route,Draw),ListedUntil=context.Now+ListingSeconds+Draw(600),BaseReward=reward,
                Options=Options(reward,reputation,variant.CommodityOption,context.Random,variant.Options),TradeRank=Math.Clamp(context.TradeRank,0,8),
                Variant=variant.Name,PassengerType=variant.Type,PassengerCount=count,CabinClass=cabinClass,PassengerSeed=1+Draw(3_000_000),PortForm=destination.Surface,
                DestinationPad=destination.Pad,DestinationKind=destination.Kind,DestinationMarket=destination.Market,DestinationMarketName=destination.MarketName,DestinationDistance=destination.DistanceLs,
                DestinationSystem=destination.System,DestinationSystemName=destination.SystemName,DistanceLy=destination.DistanceLy,
                DestinationFaction=destination.Faction.Id,DestinationFactionName=destination.Faction.Name,DestinationSuperpower=destination.Faction.Superpower,
                AlternateDestinationKind=alt.Kind,AltMarket=alt.Market,AltMarketName=alt.MarketName,AltDistance=alt.DistanceLs,AltSystem=alt.System,AltSystemName=alt.SystemName,
                SlaveryMarketName=slavery.MarketName,SlaverySystemName=slavery.SystemName,RedirectBonus=Math.Round(0.145*reward),
            };
            if(!dropped)yield return offer;
        }
    }
    /// <summary>The first destination from <paramref name="start"/> on (wrapping) that <paramref name="ok"/> accepts, or null.</summary>
    private static NativeMissionDestination? Allowed(NativeMissionDestination[] list,int start,Func<NativeMissionDestination,bool> ok)
    {
        for(var step=0;step<list.Length;step++)if(list[(start+step)%list.Length] is var value&&ok(value))return value;
        return null;
    }
    /// <summary>Test mode: the passenger count (<see cref="TestPassengers"/>), the expiry (<see cref="NativeMissionTestMode.Expiry"/>, passenger form:
    /// the failure timer at expiry - 1400 s stays in the future) and a listing that ends by then. Option 1 credits, the options and the redirect
    /// bonus are the family's own formulas on the new count, or on the drawn count where <see cref="TestKeepsDrawnPay"/> (the trip is shortened, not the pay).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context,passengers:true);
        offer.ListedUntil=Math.Min(offer.ListedUntil,offer.Expiry);
        var count=TestPassengers(offer.PassengerCount);
        var priced=TestKeepsDrawnPay?offer.PassengerCount:count;
        var surface=NativeMissionPads.Surface(offer);
        var reward=context.VanillaLike?OfferReward(priced,offer.CabinClass,offer.DistanceLy,offer.DestinationDistance):ScaledReward(context,offer.RouteFactor>0?RoutePriced(null,offer.RouteFactor,priced,offer.CabinClass,offer.DistanceLy,offer.DestinationDistance,surface)
            :PricedReward(priced,offer.CabinClass,offer.DistanceLy,offer.DestinationDistance,surface));
        offer.PassengerCount=count;offer.BaseReward=reward;offer.RedirectBonus=Math.Round(0.145*reward);
        offer.Options=Options(reward,offer.Options[0].Reputation,VariantOf(offer).CommodityOption,context.Random,VariantOf(offer).Options);
        return true;
    }
    /// <summary>Whether a test offer is priced on the drawn passenger count instead of the test count (default false: the family formula on the test count).</summary>
    protected virtual bool TestKeepsDrawnPay=>false;
    /// <summary>Test-mode passenger count (default bulk 1..2, <see cref="NativeMissionTestMode.BulkPassengers"/>).</summary>
    protected virtual int TestPassengers(int count)=>NativeMissionTestMode.BulkPassengers(count);
    internal static double Reward(int count,int cabinClass,double ly,double ls)=>
        Math.Round(count*Math.Exp(7.11+0.046*ly+0.0525*Math.Log(1+Math.Max(0,ls))+0.916*cabinClass));
    /// <summary>The cabin class of a weighted draw (<paramref name="pick"/> below the weights' sum).</summary>
    private static int CabinClassOf((int Class,int Weight)[] classes,uint pick)
    {
        foreach(var (value,weight) in classes){if(pick<weight)return value;pick-=(uint)weight;}
        return classes[^1].Class;
    }
    internal static List<NativeMissionOption> Options(double reward,double reputation,bool commodity,Func<int,byte[]> random,int count=3)
    {
        var boost=Math.Round(0.85*reward/100_000,6);
        var minor=Math.Max(10_000,Math.Round(reward-100_000*boost,6));
        var first=new NativeMissionOption{Credits=reward,Reputation=reputation,Influence=reputation,Boost=0};
        // Two options (captured REFUGEE layout): credits, then the reputation boost at option 1 - 100000 x boost.
        if(count==2)return [first,new(){Credits=minor,Reputation=Math.Round(reputation+boost,6),Influence=reputation,Boost=1}];
        var influence=new NativeMissionOption{Credits=minor,Reputation=reputation,Influence=Math.Round(reputation+boost,6),Boost=2};
        if(!commodity)return [first,new(){Credits=minor,Reputation=Math.Round(reputation+boost,6),Influence=reputation,Boost=1},influence];
        var (name,units)=RewardCommodity(reward,random);
        return [first,new(){Credits=Math.Max(0,Math.Truncate(reward-units*NativeMissionCommodities.Mean(name))),Reputation=reputation,Influence=reputation,Boost=3,
            Commodity=name,CommodityQuantity=units},influence];
    }
    /// <summary>POLICY: a reward commodity and 16..63 units worth at most option 1 (captured: 55 units worth about 96% of option 1).</summary>
    protected static (string Commodity,int Units) RewardCommodity(double reward,Func<int,byte[]> random)
    {
        var start=(int)(BitConverter.ToUInt32(random(4))%(uint)RewardCommodities.Length);
        for(var i=0;i<RewardCommodities.Length;i++)
        {
            var name=RewardCommodities[(start+i)%RewardCommodities.Length];var mean=NativeMissionCommodities.Mean(name);
            if(mean<=0)continue;
            var units=(int)Math.Min(63,Math.Floor(0.9*reward/mean));
            if(units>=16)return (name,units);
        }
        return ("Scrap",16);
    }
    /// <summary>The reward option block in the captured order: the boosted record first (credits, reputation, influence, or the commodity pair).</summary>
    protected static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer,string? stateName=null)
    {
        string V(double value,int option,bool boosted)=>$"{F6(value)}+{option}+{(boosted?1:0)}";
        var state=stateName is null?NativeMissionFamily.StateEffect(offer):(offer.EffectState??stateName)+",l";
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
    /// <summary>The passenger record "seed+count+cabin class+type+0+0" (offer types 50/51/52, panel 50/58/53, flag 1).</summary>
    protected string PassengerRecord(NativeMissionOffer offer)=>
        $"{offer.PassengerSeed}+{offer.PassengerCount}+{offer.CabinClass}+{offer.PassengerType}{RecordTail(offer)}";
    /// <summary>The destination goto (type 38): "$MISSIONUTIL_CONTRACT_GOTO_PORT;" with an empty type-30 record for a port destination,
    /// "$MISSIONUTIL_CONTRACT_GOTO_STATION;" otherwise (both official forms; POLICY: the pack's surface station types are ports).</summary>
    protected static IEnumerable<EdServerMissionParam> Goto(NativeMissionOffer offer)
    {
        yield return new(NativeMissionDestinationText.Key(offer.PortForm?"$MISSIONUTIL_CONTRACT_GOTO_PORT;":"$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.DestinationKind),
            $"$MissionUtil_Station:#StationName={offer.DestinationMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.DestinationDistance)};)",38,0);
        if(offer.PortForm)yield return new("","",30,0);
    }
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var record=PassengerRecord(offer);
        var deliverTo=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1);
        return
        [
            ..OptionParams(offer),new("",record,50,1),new("",record,51,1),new("",record,52,1),..Goto(offer),
            new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
            new("$MissionUtil_Contract_GoTo_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
            deliverTo,TimeLeft(offer.Expiry),DangerParam(offer),
            ..(offer.PortForm?new EdServerMissionParam[]{new("","",27,1),new("","",30,1)}:[]),
            new("","Mission_HostileShips_Warning",41,0),new("","Mission_Route_Tip",40,0),deliverTo,new("","Mission_ThargoidWar_AvoidWarStates_Tip",40,0),
        ];
    }
    public override string Variables(NativeMissionOffer offer)=>
        $":#passenger1Type=$MissionUtil_Passenger_Type_{offer.PassengerType};:#passenger1Name=passengerNameSeed+{offer.PassengerSeed}+SeedEnd"
        +$":#passenger1Quantity={offer.PassengerCount}:#passenger1Cabin=$MissionUtil_Passenger_Cabin_Class{offer.CabinClass};"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
        +$":#slaveryDestinationStationName={offer.SlaveryMarketName}:#slaveryDestinationStationSystemName={offer.SlaverySystemName}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}"+Contact(offer);
    /// <summary>Captured q38 = the seconds the offer stays listed (1211..1794 over 45 official offers).</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.ListedUntil-now);

    // ---------------------------------------------------------------- accept: the cabin allocation
    /// <summary>
    /// The accept context "passenger" (captured form "&lt;slot&gt;+&lt;n&gt;[/&lt;slot&gt;+&lt;n&gt;...]:0:&lt;seed&gt;:&lt;code&gt;:&lt;aboard&gt;:0", with one and with
    /// three cabin slots): the slot allocations, then 0, the passenger name seed, the client's passenger code (echoed in the RPC84 cabin list and the destination
    /// VisitStation), the passengers aboard after the accept, 0. Checked server-side against the current ship (POLICY): every slot holds an
    /// Int_PassengerCabin module of class ≥ max(1, the offer's cabin class), distinct slots, the counts sum to the offer's passengers and each cabin
    /// keeps its capacity counting the other active passenger missions on that ship. Otherwise the accept is refused (MissionNotAvailable).
    /// </summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        const string refused="MissionNotAvailable";
        var offer=mission.Offer;
        var entries=accept.Context.Where(entry=>entry.Key.ToString()==ContextKey).ToArray();
        if(entries.Length!=1||entries[0].TypeHash!=EdServerMissionContextEntry.StringType||entries[0].Text.Length>1024)return refused;
        var parts=entries[0].Text.ToString().Split(':');
        if(parts.Length!=6||!uint.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out var seed)||seed!=offer.PassengerSeed
            ||!uint.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out var code))return refused;
        var rows=parts[0].Split('/');
        if(rows.Length is 0 or >MaximumCabins)return refused;
        var save=account.NativeSave?.ExportCurrent(account);
        var ship=save?.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        if(ship is null)return refused;
        var cabins=new List<NativePassengerCabin>();
        foreach(var row in rows)
        {
            var match=Allocation.Match(row);
            if(!match.Success)return refused;
            var slot=match.Groups[1].Value;var count=int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture);
            if(count<1||cabins.Any(value=>value.Slot==slot))return refused;
            if(ship.Modules.FirstOrDefault(value=>value.Name==slot)?.Module is not {} module)return refused;
            var (capacity,cabinClass)=Capacity(module.Name);
            if(capacity==0||cabinClass<Math.Max(1,offer.CabinClass))return refused;
            var used=ledger.Active.Where(value=>value.PassengerVessel==ship.Id).SelectMany(value=>value.Cabins).Where(value=>value.Slot==slot).Sum(value=>value.Count);
            if(used+count>capacity)return refused;
            cabins.Add(new(){Slot=slot,Count=count});
        }
        if(cabins.Sum(value=>value.Count)!=offer.PassengerCount)return refused;
        // The cabin list of every active passenger mission travels in RPC84/RPC87: bound its rows so those replies always fit one call.
        if(ledger.Active.Sum(value=>value.Cabins.Count)+cabins.Count>MaximumCabinRows)return refused;
        mission.Cabins=cabins;mission.PassengerVessel=ship.Id;mission.PassengerCode=code;mission.TimerBase=now;
        return null;
    }
    /// <summary>Berths of a passenger cabin module (game data, E/D/C/B classes; the captured cabins carried ammo clip 8 for Size4_Class1 and 16 for
    /// Size5_Class1), with its class; (0, 0) for any other module.</summary>
    internal static (int Capacity,int Class) Capacity(string module)
    {
        var match=CabinModule.Match(module);
        if(!match.Success)return (0,0);
        var size=match.Groups[1].Value[0]-'0';var cabinClass=match.Groups[2].Value[0]-'0';
        int[] berths=cabinClass switch{1=>[0,0,2,4,8,16,32],2=>[0,0,0,3,6,10,16],3=>[0,0,0,0,3,6,12],_=>[0,0,0,0,0,4,8]};
        return (size<berths.Length?berths[size]:0,cabinClass);
    }
    /// <summary>The cabin list of RPC84 (captured: every allocation on the ship, the new mission's included, in the ship's slot order) and RPC87
    /// (the allocations left): slot, mission, name seed, passenger code, count, 0, true.</summary>
    internal static IReadOnlyList<EdServerMissionListEntry> CabinList(AccountState account,NativeMissionLedger ledger)
    {
        var save=account.NativeSave?.ExportCurrent(account);
        var ship=save?.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        if(ship is null)return [];
        var order=new Dictionary<string,int>(StringComparer.Ordinal);
        for(var index=0;index<ship.Modules.Count;index++)order.TryAdd(ship.Modules[index].Name,index);
        return ledger.Active.Where(mission=>mission.PassengerVessel==ship.Id&&NativeMissionFamilies.Find(mission.Offer.Family) is NativePassengerFamily)
            .SelectMany(mission=>mission.Cabins.Select(cabin=>(mission,cabin)))
            .OrderBy(value=>order.GetValueOrDefault(value.cabin.Slot,int.MaxValue)).ThenBy(value=>value.mission.MissionId)
            .Select(value=>new EdServerMissionListEntry(value.cabin.Slot,value.mission.MissionId,value.mission.Offer.PassengerSeed,value.mission.PassengerCode,(uint)value.cabin.Count,0,true,false,false))
            .ToArray();
    }
    public override IReadOnlyList<EdServerMissionListEntry> AcceptEntries(AccountState account,NativeMissionLedger ledger)=>CabinList(account,ledger);
    /// <summary>Captured RPC87 (turn-in): the allocations left, s190 = the current ship's modules XML, b198 true. POLICY: the same on abandon/failure.</summary>
    public override (IReadOnlyList<EdServerMissionListEntry> Entries,string Modules) Terminal(AccountState account,NativeMissionLedger ledger)=>
        (CabinList(account,ledger),ModulesXml(account));
    /// <summary>Maximum s190 bytes (a loadout cannot fit one call beyond this; the services also drop s190 when the whole RPC87 would not fit).</summary>
    internal const int MaximumModulesBytes=8_000;
    /// <summary>
    /// The current ship's modules (captured RPC87 s190: &lt;modules&gt; with one element per slot in the ship's slot order, empty slots as empty
    /// elements, each module id, name, value, unloaned, free, health, on, priority and its ammo). Written compactly (no indentation, no
    /// default/bundle elements) to stay within one call; "" when it would exceed <see cref="MaximumModulesBytes"/>.
    /// </summary>
    internal static string ModulesXml(AccountState account)
    {
        var save=account.NativeSave?.ExportCurrent(account);
        var ship=save?.Snapshot.Vessels.SingleOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        if(ship is null)return "";
        var text=new StringBuilder("<modules>");
        foreach(var slot in ship.Modules)
        {
            var name=SecurityElement.Escape(slot.Name);
            if(slot.Module is not {} module){text.Append(CultureInfo.InvariantCulture,$"<{name}/>");continue;}
            text.Append(CultureInfo.InvariantCulture,$"<{name}><module><id>{module.Id}</id><name>{SecurityElement.Escape(module.Name)}</name><value>{module.Value}</value><unloaned>0</unloaned>")
                .Append(CultureInfo.InvariantCulture,$"<free>{(module.Free==true?1:0)}</free><health>{module.HealthMillion}</health><on>{(module.On?1:0)}</on><priority>{module.Priority}</priority>");
            if(module.Ammo is {} ammo)text.Append(CultureInfo.InvariantCulture,$"<ammo><clip>{ammo.Clip}</clip><hopper>{ammo.Hopper}</hopper></ammo>");
            text.Append(CultureInfo.InvariantCulture,$"</module></{name}>");
        }
        text.Append("</modules>");
        return Encoding.UTF8.GetByteCount(text.ToString())<=MaximumModulesBytes?text.ToString():"";
    }

    // ---------------------------------------------------------------- objectives (layouts of the captured runs, catalogue grammars)
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:
                // t2 (bools 1,0,0) fails the mission before the panel expiry; t3..t5 (bools 1,1,0) are the re-armed timers; t6 is time 0, no flags.
                return (mission.State,spec.Transition) switch
                {
                    (0,3)=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+T3Seconds),3),
                    (0,4)=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+T4Seconds),3),
                    (0,5)=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)(mission.TimerBase+T5Seconds),3),
                    (0,6)=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
                    _=>EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry-FailLeadSeconds),1),
                };
            case PlayerDies:return new EdServerMissionBitWriter().ToBitField();
            case Arrived:
                // Captured constant in every sample: no system lists, the ThargoidWar invalid-system key.
                return new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Bool(false).U64(ArrivalForbiddenStates).Text("_Passenger_InvalidSystem_ThargoidWar")
                    .Bool(true).Bool(true).U32(45).ToBitField();
            case Inbox:
            {
                var w=new EdServerMissionBitWriter();
                w.U64(mission.MissionId).U32(13).Text(template+"_NewDestinationInbox_001");
                w.Params(
                [
                    new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.AlternateDestinationKind),$"$MissionUtil_Station:#StationName={offer.AltMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.AltDistance)};)",38,0),
                    new("",$"{offer.AltMarket}:{offer.AltMarketName}",23,0),
                    new("$MissionUtil_Contract_GoTo_System;",offer.AltSystemName,39,0),
                    new("",$"{offer.AltSystem}:{offer.AltSystemName}",22,0),
                    new("$MISSIONUTIL_CONTRACT_REWARD_BONUS;",F6(offer.RedirectBonus),45,0),
                    // A war redirect already moved the expiry by the inbox's 1800 s (NativeWarAdapt): its target time is the new expiry.
                    new("$MISSIONUTIL_CONTRACT_TARGET_TIME;",(offer.Expiry+(mission.State==NativeWarAdapt.RedirectedState?0:1800)).ToString(CultureInfo.InvariantCulture),24,0),
                    ..OptionParams(offer),
                ]);
                w.U64(Category).Text(template+"_NewDestinationInbox_001_Title").Text(template+"_Name").Bool(true).Bool(true);
                w.U32(offer.PassengerSeed).Text(PassengerAvatar(offer)).Text("");
                // The avatar record of a passenger sender: no faction, unnamed, word 5, no superpower (captured).
                w.U64(ulong.MaxValue).Text("").U32(5).U64(ulong.MaxValue).U32(0).U32(0).Text("").U32(0).Bool(false).Bool(true).Text("");
                // A u32 unique per mission in the capture (meaning unknown): a value derived from the offer hash, as for the assassination inbox.
                return w.U32(offer.Hash|0x8000_0000).Text("").ToBitField();
            }
            case EdServerMissionObjectiveCodec.Panel:
            {
                var record=PassengerRecord(offer);
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=template,Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        new("",record,50,1),new("",record,58,1),new("",record,53,1),
                        ..(offer.PassengerWanted?new EdServerMissionParam[]{new("","MissionUtil_Contract_Passenger_Wanted",41,1)}:[]),..Goto(offer),
                        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System;",offer.DestinationSystemName,39,0),
                        new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                        TimeLeft(offer.Expiry),..OptionParams(offer),
                        new("","Mission_HostileShips_Warning",41,0),new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
                    ],
                    Systems=[offer.DestinationSystem],Markets=[offer.DestinationMarket],Category=Category,ShortName=ShortName,
                });
            }
            case EdServerMissionObjectiveCodec.VisitStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=template,Params=[..OptionParams(offer)],Kind=0,Category=Category,StationFaction=offer.DestinationFaction,ContactSeed=VisitWord7,
                    Field10=mission.PassengerCode,Field11=offer.PassengerSeed,Field12=false,Field14=3,
                    GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.DestinationMarket,
                });
            default:throw new InvalidDataException("Passenger objective class is not served.");
        }
    }
    /// <summary>The passenger avatar of the inbox mail (captured layout; gender POLICY from the seed).</summary>
    private static string PassengerAvatar(NativeMissionOffer offer)
    {
        var context=offer.CabinClass switch{2=>"Business",3=>"First",4=>"Luxury",_=>"Economy"};
        return $"img://avatar:Seed:{offer.PassengerSeed}/Expression:eExpression_Neutral/Labels:Gender|{((offer.PassengerSeed&1)==0?"female":"male")}-Passenger|{offer.PassengerType}"
            +$"-PassengerStatus|Bulk-NPCType|Passenger/AvatarContext:AvatarOnShip_{context}/";
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>Captured RPC87 factions: the giver and the destination faction, both u8 1 with the option's reputation and influence at their own
    /// system. Order: captured [giver, destination] for REBEL and [destination, giver] for AIDWORKER. Two rules fit both samples (the variant, and
    /// faction name order); POLICY: the variant (name order does not hold for the other families' captured results).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)
    {
        var o=mission.Offer;
        if(o.DestinationFaction==o.GiverFaction)return [(o.GiverFaction,o.GiverSuperpower,o.GiverSystem,true,false)];
        (ulong,ulong,ulong,bool,bool) giver=(o.GiverFaction,o.GiverSuperpower,o.GiverSystem,true,false);
        (ulong,ulong,ulong,bool,bool) destination=(o.DestinationFaction,o.DestinationSuperpower,o.DestinationSystem,false,false);
        return VariantOf(o).GiverFirst?[giver,destination]:[destination,giver];
    }
    /// <summary>Captured: only the giver carries a summary ("EP_up" REBEL, "SP_up" AIDWORKER, type 1); the destination none.</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>
        faction==mission.Offer.GiverFaction?(VariantOf(mission.Offer).Summary,(byte)1):null;
    /// <summary>POLICY (no passenger abandon or failure captured): the giver and the destination faction, −(option 1 reputation), as a courier.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        mission.Offer.DestinationFaction==mission.Offer.GiverFaction
            ?[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)]
            :[(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true),(mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,false)];
}
