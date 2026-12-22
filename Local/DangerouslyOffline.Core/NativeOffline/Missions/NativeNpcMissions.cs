using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeMissionListener;
using static DangerouslyOffline.Core.NativeMissionTransition;

namespace DangerouslyOffline.Core;

/// <summary>
/// NPC giver boards, the haggle and the giver-kill rule (testing_tools/living-world/backend/NPC-MISSIONS.md).
/// <para>EVIDENCE (official 2026-10-31, 137 NPC offers): a walking NPC's offers use RPC80 → RPC81 like the boards, told apart by u8_10: 7 near a settlement
/// (one scope id, the settlement's controlling faction; 0 or 4 offers, "none yet" = one empty offer), 6 in a station concourse (no scope ids, about ten
/// offers, re-asked about every 10 minutes); empty category list, no digest. The settlement query fires on the approach, before docking.</para>
/// </summary>
internal static partial class NativeMissionServices
{
    internal const byte NpcConcourseKind=6,NpcSettlementKind=7;
    /// <summary>EVIDENCE: 4 offers per settlement query; POLICY: 10 per concourse query (official replies held about ten), boards kept per market and kind.</summary>
    internal const int NpcSettlementOffers=4,NpcConcourseOffers=10,MaximumNpcOffers=10,MaximumNpcBoards=4;
    /// <summary>POLICY lifetimes: a concourse board 600 s (EVIDENCE: the client re-asked about every 10 minutes), a settlement board 1800 s.</summary>
    internal const long NpcConcourseSeconds=600,NpcSettlementSeconds=1800;
    /// <summary>NegotiationChoice bound (INFERENCE: 0 plain accept, 1..3 small/medium/large; only 2 captured) and the stored CreationData bound (POLICY).</summary>
    internal const int MaximumNegotiation=3,MaximumCreationData=2048;

    private static List<EdServerMissionWire> NpcBoard(AccountState account,NativeMissionLedger ledger,EdServerMissionQuery query,INativeMissionWorld world,long now,Func<int,byte[]> random,NativeMissionGate gate)
    {
        List<EdServerMissionWire> Empty()=>[EdServerMissionBoardCodec.WriteOfferMessage(new(query.Correlation,EdServerMissionOffer.Inactive))];
        var save=account.NativeSave is null?null:NativeStationModel.Current(account);var system=save?.Profile.CurrentSystem??0;
        var settlement=query.U8_10==NpcSettlementKind;
        var families=NativeMissionFamilies.Enabled(gate).Where(family=>family.NpcGiver).ToArray();
        if(save is null||system==0||families.Length==0||(query.System&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask))return Empty();
        var economy=world.System(system);var here=economy?.Market(query.Market);
        if(economy is null||here is null)return Empty();
        // A settlement giver stands at an Odyssey settlement of the current system (no docked check: the query comes on the approach); a concourse giver
        // in the docked station.
        if(settlement?StarsystemDocumentBuilder.StationType(here.Type,here.PrimaryEconomy,here.Services.Count>0).PoiType!="onFootSettlement":NativeStationModel.DockedMarket(save)!=query.Market)return Empty();
        // A replaced board is kept (within the bound) until its offers expire, so a conversation opened before the periodic re-ask can still accept.
        // An empty board (a withheld giver context, or nothing to offer) is kept until it expires, so it is not rebuilt (and the ledger written) per query.
        ledger.NpcBoards.RemoveAll(value=>value.System!=system||(value.Offers.Count>0?value.Offers.All(offer=>offer.Expiry<=now):value.ValidUntil<=now));
        var permits=world.PermitLock(account);
        var board=ledger.NpcBoards.LastOrDefault(value=>value.VanillaLike==world.VanillaLike&&value.Market==query.Market&&value.Kind==query.U8_10&&value.ValidUntil>now&&value.Generated<=now);
        if(board is null)
        {
            board=GenerateNpc(account,ledger,query,world,economy,here,system,now,random,families,permits);
            while(ledger.NpcBoards.Count>=MaximumNpcBoards)ledger.NpcBoards.RemoveAt(0);
            ledger.NpcBoards.Add(board);
        }
        var scopes=query.ScopeIds.ToHashSet();
        var renderable=new Dictionary<(ulong,ulong),bool>();
        var offers=board.Offers.Where(offer=>offer.Expiry>now&&(scopes.Count==0||scopes.Contains(offer.GiverFaction))&&NativeMissionFamilies.Find(offer.Family) is {NpcGiver:true} family&&gate.Enabled(family)
            &&SettlementAvailable(world,offer,family)&&!Locked(permits,system,offer)&&DestinationRenderable(world,offer,renderable)).ToArray();
        if(offers.Length==0)return Empty();
        return offers.Select(offer=>EdServerMissionBoardCodec.WriteOfferMessage(new(query.Correlation,Offer(offer,board.BlobA,(uint)offers.Length,now)))).ToList();
    }

    /// <summary>
    /// POLICY generation: a settlement board holds 4 offers of its controlling faction (the query's scope, else the market's controller); a concourse board
    /// 10 offers spread over the system's non-superpower factions. Each offer takes the next NPC family in turn, so the draws of one family never move
    /// another's. Draws come from the NPC board alone: the terminal and ship boards are never touched.
    /// </summary>
    private static NativeMissionBoard GenerateNpc(AccountState account,NativeMissionLedger ledger,EdServerMissionQuery query,INativeMissionWorld world,SystemEconomy economy,EconomyMarket here,
        ulong system,long now,Func<int,byte[]> random,NativeMissionFamily[] families,Func<ulong,bool>? locked)
    {
        ledger.LastNpcBoard=ledger.LastNpcBoard==uint.MaxValue?1:ledger.LastNpcBoard+1;
        var settlement=query.U8_10==NpcSettlementKind;
        var board=new NativeMissionBoard{VanillaLike=world.VanillaLike,Kind=query.U8_10,Market=query.Market,System=system,Generated=now,ValidUntil=now+(settlement?NpcSettlementSeconds:NpcConcourseSeconds),
            BlobA=(5_000_000+ledger.LastNpcBoard).ToString(CultureInfo.InvariantCulture)};
        var factions=(world.Factions(system)??[]).Where(faction=>!FactionIdentity.IsSuperpower(faction.Id)).ToArray();
        var scopes=query.ScopeIds.ToHashSet();
        var givers=settlement
            ?factions.Where(faction=>scopes.Count>0?scopes.Contains(faction.Id):faction.Name==here.ControllingFaction).Take(1).ToArray()
            :factions.Take(MaximumGivers).ToArray();
        // A withheld settlement is never a giver context (NativeMissionServices.MissionUsable): its NPC board stays empty.
        if(givers.Length==0||!MissionUsable(world,system,here))return board;
        var ranks=NativeCommanderRanks.Of(account);   // the rank premium (spec 11.2) reads the ranks once per NPC board
        var context=new NativeMissionContext(now,here.MarketId,here.Name,here.Distance,system,economy.Name,Destinations(account,world,economy,here.MarketId,locked:locked),random,
            id=>NativeReputationServices.Value(account,id),CombatRank:NativeProfileImport.Rank(account,"combat"),
            // POLICY (NativeMissionContext.FreeSettlement): the active on-foot missions' settlements, then each offer this NPC board places.
            TakenSettlements:NativeMissionContext.TakenBy(ledger),VanillaLike:world.VanillaLike);
        var site=settlement?world.PlacedBodySite(system,here)??0:0;
        var count=settlement?NpcSettlementOffers:NpcConcourseOffers;
        for(var index=0;index<count;index++)
        {
            var giver=givers[index%givers.Length];var family=families[index%families.Length];var pack=economy.Factions.FirstOrDefault(value=>value.Name==giver.Name);
            if(family.Generate(family.Scoped(context),giver,index/givers.Length).FirstOrDefault() is not {} offer)continue;
            offer.GiverFaction=giver.Id;offer.GiverName=giver.Name;offer.GiverSuperpower=giver.Superpower;offer.GiverGovernment=pack?.Government??"";offer.GiverState=pack?.State??"";
            offer.GiverMarket=here.MarketId;offer.GiverMarketName=here.Name;offer.GiverMarketDistance=here.Distance;offer.GiverSystem=system;offer.GiverSystemName=economy.Name;offer.GiverSite=site;
            offer.GiverDestinationKind=NativeMissionDestinationText.Classify(here);
            if(!world.VanillaLike&&world.MissionPremiums)NativeMissionPremiums.Apply(family,offer,now,ranks,NativeReputationServices.Value(account,giver.Id));   // far-star, time, risk, rank and standing premiums (spec 11.2, online.missions.premiums)
            offer.Token=Convert.ToHexString(random(10)).ToLowerInvariant();
            do{offer.KeyId=BitConverter.ToUInt32(random(4));}while(offer.KeyId==0||board.Offers.Any(value=>value.KeyId==offer.KeyId));
            offer.Hash=BitConverter.ToUInt32(random(4));offer.ContactSeed=BitConverter.ToUInt32(random(4));offer.ContactFemale=(random(1)[0]&1)!=0;
            offer.Relationship=NativeMissionFamily.Relationship(NativeReputationServices.Value(account,giver.Id)).Name;
            offer.Payload=Payload(account,offer);
            board.Offers.Add(offer);
            context.Take(offer);
        }
        return board;
    }

    /// <summary>
    /// LOCAL POLICY (player design rule: killing the giver fails the mission). EVIDENCE: the official game watches no giver objective and respawns the giver
    /// from CreationData at the return; a humanoid kill reports PUT npc/kill with prototype (the NPC's object group, e.g. "…SuitAI_Class1"), rank and
    /// factionId, no name. INFERENCE: prototype/rank/faction are the CreationData ObjectGroup/Rank/Faction. A reported humanoid kill in the giver's system, with the commander where the giver stands (NativeNpcContactFamily.GiverPresent),
    /// matching all three fails every such active NPC mission once: the reputation penalty applies now and the mission enters its failure chain, which the
    /// client sees on its next RPC89/RPC85. Known limit (POLICY): another NPC of the same group, rank and faction in that system matches too; a mission
    /// accepted without CreationData is never failed this way. Runs inside the npc/kill transaction, after its replay check. Returns the failed count.
    /// </summary>
    internal static int GiverKilled(AccountState account,string prototype,int rank,ulong faction,long now)
    {
        if(account.NativeMissions is not {} ledger||account.NativeSave is null||NativeCombatServices.IsDead(account))return 0;
        var save=NativeStationModel.Current(account);var system=save.Profile.CurrentSystem&FactionIdentity.SystemMask;var failed=0;
        foreach(var mission in ledger.Active.ToArray())
        {
            if(NativeMissionFamilies.Find(mission.Offer.Family) is not NativeNpcContactFamily family||family.PenaltyApplied(mission)
                ||(mission.Offer.GiverSystem&FactionIdentity.SystemMask)!=system||!NativeNpcContactFamily.GiverPresent(mission.Offer,save)
                ||!NativeNpcContactFamily.GiverMatches(mission.CreationData,prototype,rank,faction))continue;
            // The state steps first: a throw inside the penalty (the reputation or mail bound) must not fail the kill report, and the mission is
            // never penalised twice.
            mission.State=NativeNpcContactFamily.Failed;failed++;
            try{Penalty(account,ledger,mission,family,0,now,reply:false);}
            catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidDataException or OverflowException)
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","npc.giver-killed.penalty","The giver-kill penalty could not be applied.",
                    new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture)},error);
            }
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","npc.giver-killed","The NPC giver of a mission was killed: the mission fails.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=family.Key});
        }
        return failed;
    }
}

/// <summary>
/// The NPC contact jobs: a walking giver hands over an item to take to a contact NPC at a settlement, then the job returns to the giver for the hand-in.
/// Mission_OnFoot_Smuggle_Contact (80092, category 70, "OF_NPC_Smuggle_Contact"): EVIDENCE, one official run 2026-10-31 accept → contact → return → hand-in
/// (captures full-20261031-103105 and -123111). Mission_OnFoot_Delivery_Contact (80030, category 55, "OF_NPC_Delivery_Contact"): offers captured, no accepted
/// run: INFERRED from 80092 (same offer layout tail 84 75 76, same contact mechanism).
/// <para>EVIDENCE graph: accept → 5 [MissionGiverConversation#7 t0 (stage 0; fired 7 s later) → 7, Timeout#17 t1] → 7 [conversation#8 t0 (stage 2), panel#4 t1 Travel,
/// Timeout#18 t2, in the target system ProgressOnDistanceFromSettlement#12 t3 2500 m closer → 3] → 3 [conversation#8 t0, panel#3 t1 Find, Timeout#18 t2, PlayerDies#10 t3,
/// ProgressOnEventRecieved#21 t4 "DeliveryFailed&amp;id", #19 t5 "DeliveryAccepted&amp;id" → 6, MissionBackpackItemsOnDisembark#22 t6 (ship listener only),
/// RequestEncounter#14 t7 "ME_Delivery_Contact" (fired with Choice 1; the state stays)] → 6 [panel#5 t0 Deliver, Timeout#20 t1 (expiry + 1 day), PlayerDies#10 t2,
/// conversation#9 t3 (stage 3), ProgressOnDistanceFromSettlement#13 t4 3000 m farther → 2] → 2 [panel#5 t0, Timeout#20 t1, in the giver's system RequestEncounter#23 t2
/// "Encounter_RespawnMissionGiver" (the accept's CreationData), conversation#9 t3 = the hand-in (RPC85 RewardChoice), SendMissionObjectiveCompleteEvent#16 t4
/// "PlayerLeavesSettlement"]. Hand-in RPC87: h148 2, b168 1, u70 0, the giver alone (u8 1, effect type 1 = option reputation), credits = the chosen option.</para>
/// <para>POLICY: DeliveryFailed and PlayerDies enter the shared on-foot failure chain (penalty now, failed panel, "MissionFailed", InstantProgress, close) in states
/// 8/9 (uncaptured numbers); the panel abandon key abandons; a Timeout fails; option 2 is the microresource option (NativeOnFootRewards: the template's
/// item table, credited to the ship locker at the hand-in, EVIDENCE: the captured hand-in granted it with u70 0); the accept-state Timeout is accept + 1200 s (captured about 19 min); one mission item for every offer
/// (standard maintenance data for new deliveries, captured recordings for smuggling and old offers); the RequestEncounter u64 tails 0.</para>
/// </summary>
internal sealed class NativeNpcContactFamily(bool smuggle):NativeMissionFamily
{
    /// <summary>The commander must travel to the destination station or settlement: the board applies the far-star premium (NativeMissionPremiums).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.Destination;
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Conversation=5,Travel=7,Find=3,Deliver=6,Return=2,Failed=8,FailedShown=9;
    internal const string Talk="MissionGiverConversation",Backpack="MissionBackpackItemsOnDisembark",RespawnGiver="Encounter_RespawnMissionGiver",ContactEncounter="ME_Delivery_Contact";
    public override IReadOnlyList<string> Encounters=>[ContactEncounter,RespawnGiver];
    /// <summary>EVIDENCE: the mission item of the captured run (RPC84 s20 backpack datas row with the mission id).</summary>
    internal const string ItemSymbol="EnhancedInterrogationRecordings";internal const uint ItemId=128972311;internal const int ItemValue=30000;
    internal const long ConversationSeconds=1200,DeliverySeconds=NativeOnFootSettlementFamily.DeliverySeconds;
    internal const double Effect=1.98,BoostedEffect=6.01,MinorCredits=10_000;
    /// <summary>EVIDENCE: the default haggle table (131 of 137 NPC offers): small 3/1, medium 2/2, large 1/3 (types 78/79). The variant 3/1, 2/1, 2/2 of one
    /// giver faction in one window is not modelled (its rule is UNKNOWN).</summary>
    internal static readonly int[] DefaultHaggle=[3,1,2,2,1,3];
    /// <summary>POLICY fit of the one haggled sample (medium, type-79 step 2: credits ×1.350 / ×1.362): the bonus is 0.175 × step × option-1 credits; option 2
    /// gets the same bonus less step × its item's unit and step more units (EVIDENCE: the captured option-2 bonus was 15000 lower and its microresource 2
    /// units higher; 7500 is that item's unit, kept for an option stored without a microresource). Reputation, influence and option 3 are unchanged (EVIDENCE).</summary>
    internal const double BonusPerStep=0.175,MicroresourceStepCredits=7500;
    private const string Named=NativeOnFootSettlementFamily.Panel,Clock=NativeOnFootSettlementFamily.Timeout,Dies=NativeOnFootSettlementFamily.Dies,Event=NativeOnFootSettlementFamily.Event,
        Encounter=NativeOnFootSettlementFamily.Encounter,Distance=NativeOnFootSettlementFamily.Distance,Complete=NativeOnFootSettlementFamily.Complete;

    public override string Key=>smuggle?"NpcSmuggleContact":"NpcDeliveryContact";
    public override string Template=>smuggle?"Mission_OnFoot_Smuggle_Contact":"Mission_OnFoot_Delivery_Contact";
    public override ulong TemplateId=>smuggle?80092UL:80030UL;
    public override uint Category=>smuggle?70u:55u;
    public override string ShortName=>smuggle?"OF_NPC_Smuggle_Contact":"OF_NPC_Delivery_Contact";
    private string MissionType=>smuggle?"MissionType_Smuggle":"MissionType_Delivery";
    /// <summary>EVIDENCE: the template variants seen on official offers (only those are known to carry game texts).</summary>
    private string[] Variants=>smuggle?["_001","_002","_006"]:["_001","_002","_005","_007","_008"];
    /// <summary>EVIDENCE: the captured option-1 credit ranges (80092: 5 offers, 80030: 7) and option-1 minus option-2 shares (20000..50000).</summary>
    private (int Low,int High) RewardRange=>smuggle?(125_000,181_000):(79_000,113_000);
    public override bool NpcGiver=>true;
    public override int BoardPass=>-1;
    public override bool EngineerInvite=>false;
    public override bool TurnInInGiverSystem=>true;
    public override byte TurnInU70=>0;
    public override byte ProgressH148=>0;
    public override string OfferType=>MissionType;
    public override bool CloseListsPenalty=>true;
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[Ship];
    public override (uint U24,uint U28) OfferLook(NativeMissionOffer offer)=>(3,offer.NpcLook);
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant.Length>0?offer.Variant:Template+Variants[0];
    public override bool PenaltyApplied(NativeMission mission)=>mission.State is Failed or FailedShown;
    /// <summary>The family's own on-foot failure chain also takes its client Fail objectives (the Timeout) and an expired job the sweep fails (owner decision
    /// 2026-11-22: a failed mission stays listed as failed), so the shared chain (NativeMissionFailureChain) is not added.</summary>
    public override bool UsesFailureChain=>false;
    public override uint? SweepFailureState(NativeMission mission)=>Failed;
    /// <summary>As the settlement families (<see cref="NativeOnFootSettlementFamily.ActsWhileDead"/>): PlayerDies fails the job dead or alive, and the
    /// failure chain runs to its close while the commander is dead.</summary>
    public override bool ActsWhileDead(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Class==Dies&&spec.Action==NativeMissionTransition.Expire||spec.State is Failed or FailedShown;
    /// <summary>After a server-side failure (giver killed) the client may still fire keys of the state it held; they re-send the failure chain.</summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>mission.State is Failed or FailedShown&&keyState is not (Failed or FailedShown);
    public override bool TurnInReady(NativeMission mission)=>mission.State is Deliver or Return;

    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,7,0,Talk,Progress,Conversation,Travel),new(Ship,17,1,Clock,Fail,Conversation),
        new(Ship,8,0,Talk,Progress,Travel),new(Ship,4,1,Named,Abandon,Travel),new(Ship,18,2,Clock,Fail,Travel),new(Ship,12,3,Distance,Progress,Travel,Find),
        new(Ship,8,0,Talk,Progress,Find),new(Ship,3,1,Named,Abandon,Find),new(Ship,18,2,Clock,Fail,Find),new(Ship,10,3,Dies,Expire,Find,Failed),
        new(Ship,21,4,Event,Expire,Find,Failed),new(Ship,19,5,Event,Progress,Find,Deliver),new(Ship,22,6,Backpack,Progress,Find),new(Ship,14,7,Encounter,Progress,Find),
        new(Ship,5,0,Named,Abandon,Deliver),new(Ship,20,1,Clock,Fail,Deliver),new(Ship,10,2,Dies,Expire,Deliver,Failed),new(Ship,9,3,Talk,TurnIn,Deliver),
        new(Ship,13,4,Distance,Progress,Deliver,Return),
        new(Ship,5,0,Named,Abandon,Return),new(Ship,20,1,Clock,Fail,Return),new(Ship,23,2,Encounter,Progress,Return),new(Ship,9,3,Talk,TurnIn,Return),
        new(Ship,16,4,Complete,Progress,Return),
        ..NativeOnFootSettlementFamily.FailureChain(24,25,26,Failed,FailedShown),
    ];

    // ---------------------------------------------------------------- offers
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var settlements=context.Destinations.Where(value=>value.Settlement&&value.Site!=0&&context.FreeSettlement(value)&&value.Market!=context.Market&&value.BodyName.Length is >0 and <=128&&value.MarketName.Length is >0 and <=128
            &&value.SystemName.Length is >0 and <=128&&value.Faction.Name.Length is >0 and <=128
            // POLICY (Economy.SettlementStates): the recipient lives at a settlement served online.
            &&!value.OfflineSettlement).ToArray();
        // POLICY: smuggling goes to another system when one has a placed settlement (the captured run crossed 8 ly); a delivery anywhere (captured in-system).
        if(smuggle&&settlements.Any(value=>value.System!=context.System))settlements=settlements.Where(value=>value.System!=context.System).ToArray();
        if(settlements.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var target=settlements[Draw((uint)settlements.Length)];
        var (low,high)=RewardRange;var reward=low+Draw((uint)(high-low+1));var share=20_000+2_500*Draw(13);
        var offer=new NativeMissionOffer
        {
            Family=Key,DeliveryDataId=smuggle?0:NativeDeliveryData.Pick(Draw),Expiry=context.Now+22_000,BaseReward=reward,Variant=Template+Variants[Draw((uint)Variants.Length)],NpcLook=1+Draw(4),Haggle=[..DefaultHaggle],
            Options=
            [
                new(){Credits=reward,Reputation=Effect,Influence=Effect,Boost=0},
                new(){Credits=reward-share,Reputation=Effect,Influence=Effect,Boost=0},
                smuggle?new(){Credits=MinorCredits,Reputation=BoostedEffect,Influence=Effect,Boost=1}:new(){Credits=MinorCredits,Reputation=Effect,Influence=BoostedEffect,Boost=2},
            ],
            DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,DestinationSystem=target.System,DestinationSystemName=target.SystemName,
            DistanceLy=target.DistanceLy,DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,DestinationState=target.State,
            SettlementSite=target.Site,SettlementBody=target.BodyName,SettlementBodyId=target.BodyId,PilotSeeds=[Draw(1u<<22)+1],SettlementState=target.SettlementPin,
        };
        // Option 2's microresource (NativeOnFootRewards), drawn after every other draw of the offer; it replaces the drawn credits-only share.
        NativeOnFootSettlementFamily.Microresource(Key,offer,Draw);
        yield return offer;
    }
    /// <summary>EVIDENCE: q38 is the offer's seconds left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${NativeDeliveryData.For(offer).Symbol}_Name;:#CommodityQuantity=1:#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#destinationSettlementName={offer.DestinationMarketName}:#destinationSettlementSystemName={offer.DestinationSystemName}:#DestinationSystemName={offer.DestinationSystemName}"
        +$":#StartStationSystemName={offer.GiverSystemName}:#pilotName1=HumanoidAINameSeed+{offer.PilotSeeds[0]}+SeedEnd:#MissionGiverName=$MissionUtil_Mission_DefaultHandInName;{Contact(offer)}";
    /// <summary>EVIDENCE: the haggle records (name small/medium/large, the value, type 78 then 79) after the options on every NPC offer.</summary>
    internal static IEnumerable<EdServerMissionParam> HaggleParams(NativeMissionOffer offer)
    {
        var table=offer.Haggle.Count==6?offer.Haggle:[..DefaultHaggle];string[] names=["small","medium","large"];
        for(var i=0;i<6;i++)yield return new(names[i/2],table[i].ToString(CultureInfo.InvariantCulture),(byte)(78+i%2),0);
    }
    private static readonly EdServerMissionParam Rank=new("$MissionUtil_Contract_Required_Soldier_Rank;","g+$MissionUtil_Soldier_Rank_Defenceless;+0",16,0);
    private static EdServerMissionParam Tip(byte type,string key)=>new("",key,type,0);
    private static EdServerMissionParam ItemOffer(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_GOODS;",$"${NativeDeliveryData.For(offer).Symbol}_Name; (1) ",2,1);
    private static EdServerMissionParam ItemPanel(NativeMissionOffer offer)=>new("$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_GOODS;",$"{NativeDeliveryData.For(offer).Symbol},1",65,1);
    private static EdServerMissionParam Target(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Assassination_Target;",offer.PilotSeeds[0].ToString(CultureInfo.InvariantCulture),75,1);
    /// <summary>The settlement records: 39 settlement, 85 planet, 39 system, 22, 23, 30 (offer form with distances and £; panel form without).</summary>
    private static IEnumerable<EdServerMissionParam> Place(NativeMissionOffer offer,bool panel)
    {
        var system=offer.DestinationSystem.ToString(CultureInfo.InvariantCulture);var body=$"{offer.SettlementBody}:{NativeOnFootSettlementFamily.BodyAddress(offer)}";
        yield return new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_SETTLEMENT;",offer.DestinationKind),offer.DestinationMarketName,39,0);
        yield return new("$MISSIONUTIL_CONTRACT_GOTO_PLANET;",panel?body:$"{body}:{F6(offer.DestinationDistance)}",85,0);
        yield return new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",panel?offer.DestinationSystemName:$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0);
        yield return panel?new("",$"{system}:{offer.DestinationSystemName}",22,0):new(new EdServerMissionText([0xA3]),Latin1Pound(system,offer.DestinationSystemName),22,0);
        yield return new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0);
        yield return new("","",30,0);
    }
    private static EdServerMissionParam[] Tips=>[Tip(40,"Mission_OnFootTip_TerminalLocateItem"),Tip(40,"Mission_CargoSpace_Tip"),Tip(41,"Mission_PartComplete_Warning")];
    /// <summary>EVIDENCE offer layout (80092 and 80030 alike): options, haggle, 81, item, place, TIME_LEFT, rank, tips, help, 84, target 75, material 76.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..NativeOnFootSettlementFamily.OptionParams(offer),..HaggleParams(offer),new("",offer.DestinationMarket.ToString(CultureInfo.InvariantCulture),81,0),ItemOffer(offer),..Place(offer,false),
        TimeLeft(offer.Expiry),Rank,..Tips,Tip(83,"Mission_OnFootHelp_DeliverToContact"),new("","",84,0),Target(offer),
        new("$MISSIONUTIL_CONTRACT_REQUIRED_MATERIAL_SPACE;",$"{NativeDeliveryData.For(offer).Symbol},1",76,0),
    ];

    // ---------------------------------------------------------------- accept (the haggle)
    /// <summary>
    /// The accept context. EVIDENCE: NegotiationChoice u32 (always written by the client's accept builder, FUN_140f51010; 2 captured for a medium haggle) and
    /// CreationData (the giver NPC's spawn JSON). INFERENCE: 0 = plain accept, 1..3 = small/medium/large; the client rolls the haggle itself and a failed
    /// haggle sends no accept, so any received level is a success. The reward is scaled here (EVIDENCE: RPC84 already carries the scaled options).
    /// </summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        var choice=accept.Context.FirstOrDefault(entry=>entry.Key.ToString()=="NegotiationChoice"&&entry.TypeHash==EdServerMissionContextEntry.U32Type)?.Number??0;
        // POLICY: a level past 3 (the 0..3 reading is INFERENCE) is a plain accept, logged, rather than a refusal the player cannot get past.
        if(choice>NativeMissionServices.MaximumNegotiation)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","npc.negotiation.unknown","An NPC accept named an unknown haggle level; served as a plain accept.",
                new Dictionary<string,string?>{["choice"]=choice.ToString(CultureInfo.InvariantCulture),["family"]=Key});
            choice=0;
        }
        var data=accept.Context.FirstOrDefault(entry=>entry.Key.ToString()=="CreationData"&&entry.TypeHash==EdServerMissionContextEntry.StringType)?.Text.ToString();
        mission.Negotiation=(int)choice;mission.CreationData=ValidCreationData(data);
        mission.Offer.Options=Haggled(mission.Offer,(int)choice);
        mission.State=Conversation;
        return null;
    }
    /// <summary>The options after a haggle at <paramref name="choice"/> (1..3; 0 unchanged), from the offer's type-79 step of that level.</summary>
    internal static List<NativeMissionOption> Haggled(NativeMissionOffer offer,int choice)
    {
        var options=offer.Options.Select(o=>UnknownMembers.Carry(o,new NativeMissionOption{Credits=o.Credits,Reputation=o.Reputation,Influence=o.Influence,Boost=o.Boost,Commodity=o.Commodity,
            CommodityQuantity=o.CommodityQuantity,Microresource=o.Microresource,MicroresourceQuantity=o.MicroresourceQuantity})).ToList();
        if(choice is <1 or >3||options.Count<2)return options;
        var step=(offer.Haggle.Count==6?offer.Haggle:[..DefaultHaggle])[2*(choice-1)+1];
        var bonus=BonusPerStep*step*options[0].Credits;
        // Float32 on the wire (EVIDENCE: 240462.953125), so the stored value is the float the client sees.
        options[0].Credits=(float)(options[0].Credits+bonus);
        // EVIDENCE (the medium haggle, step 2): option 2's microresource grew by the step (5 → 7) and its credits by the bonus less step × the item's unit
        // (7500 = the unit of the captured item, NativeOnFootRewards); an option stored without a microresource keeps the 7500-per-step rule.
        var micro=options[1].Microresource.Length>0&&NativeOnFootRewards.Items.TryGetValue(options[1].Microresource,out var item)?item:null;
        if(micro is not null)options[1].MicroresourceQuantity+=step;
        options[1].Credits=(float)(options[1].Credits+Math.Max(0,bonus-(micro?.Unit??MicroresourceStepCredits)*step));
        return options;
    }
    /// <summary>The CreationData kept: a JSON object with ObjectGroup (string), Rank and Faction (numbers) within the bound; anything else is dropped (the
    /// mission then has no giver to respawn or to match).</summary>
    internal static string? ValidCreationData(string? data)
    {
        if(data is not {Length:>0 and <=NativeMissionServices.MaximumCreationData})return null;
        try
        {
            using var document=JsonDocument.Parse(data);var root=document.RootElement;
            return root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("ObjectGroup",out var group)&&group.ValueKind==JsonValueKind.String
                &&root.TryGetProperty("Rank",out var rank)&&rank.TryGetInt32(out _)&&root.TryGetProperty("Faction",out var faction)&&faction.TryGetUInt64(out _)?data:null;
        }
        catch(JsonException){return null;}
    }
    /// <summary>Whether a humanoid kill report (prototype, rank, faction) names the giver of <paramref name="data"/> (see NativeMissionServices.GiverKilled).</summary>
    internal static bool GiverMatches(string? data,string prototype,int rank,ulong faction)
    {
        if(ValidCreationData(data) is not {} json)return false;
        using var document=JsonDocument.Parse(json);var root=document.RootElement;
        return root.GetProperty("ObjectGroup").GetString()==prototype&&root.GetProperty("Rank").GetInt32()==rank&&root.GetProperty("Faction").GetUInt64()==faction;
    }
    /// <summary>
    /// Whether the commander can be where the giver stands (Fable audit 2026-11-12: a same-group, same-rank NPC of the giver's faction killed at another
    /// station or settlement of the system failed the job). The kill report names no place, so the commander's own market decides
    /// (<see cref="NativeTaxiServices.CommanderMarket"/>: the taxi destination they walk at, else the ship's berth): it must be the giver's market. With no
    /// market (the ship landed off the pad, or in flight) only a settlement giver (<see cref="NativeMissionOffer.GiverSite"/> set) may match; a concourse
    /// giver stands inside its station. Known limit (POLICY): off the pad, another settlement of the same system still matches.
    /// </summary>
    internal static bool GiverPresent(NativeMissionOffer offer,NativeCommanderSave save)=>
        NativeTaxiServices.CommanderMarket(save) is {} market?market==offer.GiverMarket:offer.GiverSite!=0;
    /// <summary>EVIDENCE: RPC84 element = the target settlement's bodysiteId, no items.</summary>
    public override IReadOnlyList<EdServerMissionVariableElement> AcceptElements(NativeMission mission)=>[new(mission.Offer.SettlementSite,[])];
    /// <summary>The item handed over at accept is carried until the contact takes it (DeliveryAccepted: state 3 -> 6).</summary>
    internal override (string List,uint Id,int Quantity,long Value)? CarriedItem(NativeMission mission)=>
        mission.State is Conversation or Travel or Find?NativeDeliveryData.Row(mission):null;
    internal override bool NeedsItem(NativeMission mission)=>CarriedItem(mission) is not null;
    /// <summary>EVIDENCE: RPC84 s20 lists the mission item in the backpack datas with the mission id. POLICY: only that row (the suit backpack is not modelled).</summary>
    public override string AcceptBackpack(NativeMission mission)=>NativeDeliveryData.Backpack(mission);

    // ---------------------------------------------------------------- objectives
    public override long? ExpiryOf(NativeMission mission)=>mission.State switch
        {Conversation=>mission.Accepted+ConversationSeconds,Deliver or Return=>mission.Offer.Expiry+DeliverySeconds,Failed or FailedShown=>null,_=>mission.Offer.Expiry};
    public override bool Issued(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener)
    {
        var system=NativeAssassinateFamily.ListenerSystem(listener) is {} at?at&FactionIdentity.SystemMask:0;
        return spec.Class switch
        {
            Distance=>system==(mission.Offer.DestinationSystem&FactionIdentity.SystemMask),
            Backpack=>listener.StartsWith("localplayer_ship:",StringComparison.Ordinal),
            Encounter when spec.State==Return=>mission.CreationData is not null&&mission.Offer.GiverSite!=0&&system==(mission.Offer.GiverSystem&FactionIdentity.SystemMask),
            _=>true,
        };
    }
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case Talk:return ConversationPayload(mission,spec.State switch{Conversation=>(byte)0,Travel or Find=>(byte)2,_=>(byte)3});
            case Named:return PanelPayload(mission);
            case Clock:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)(ExpiryOf(mission)??0),1);
            case Dies or NativeOnFootSettlementFamily.InstantProgress:return new EdServerMissionBitWriter().ToBitField();
            case Distance:return NativeOnFootSettlementFamily.DistancePayload(offer,spec.State==Deliver?NativeOnFootSettlementFamily.LeaveMetres:NativeOnFootSettlementFamily.ApproachMetres,spec.State==Deliver);
            case Event:return NativeOnFootSettlementFamily.EventPayload(mission,spec.Transition==4?"DeliveryFailed":"DeliveryAccepted");
            case Backpack:return new EdServerMissionBitWriter().Count(1).Text(NativeDeliveryData.For(offer).Symbol).U32(1).Count(0).ToBitField();
            case Encounter when spec.State==Return:
            {
                // EVIDENCE: the respawn encounter at the giver's settlement with the accept's CreationData, XML-escaped.
                var w=new EdServerMissionBitWriter().Text(RespawnGiver).U64(offer.GiverSite).Count(1)
                    .Text(GiverOverride(mission.CreationData));
                return w.U64(0).ToBitField();
            }
            case Encounter:
                return NativeOnFootSettlementFamily.EncounterPayload(offer,ContactEncounter,
                [
                    NativeOnFootItemFamily.ItemOverride("MicroResourceNameOverride","deliveryResourceName",NativeDeliveryData.For(offer).Symbol),NativeOnFootItemFamily.ItemOverride("MicroResourceQuantityOverride","deliveryResourceQuantity","1"),
                    NativeOnFootSettlementFamily.MissionTypeOverride(MissionType),ContactOverride(offer),
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<dynamicOverride>\n\t<label>itemType</label>\n\t<data>Item</data>\n</dynamicOverride>\n",
                ],0);
            case Complete when spec.State==Return:return NativeOnFootSettlementFamily.CompletePayload("PlayerLeavesSettlement");
            case Complete:return NativeOnFootSettlementFamily.CompletePayload("MissionFailed");
            case NativeOnFootSettlementFamily.FailedPanel:
                return new EdServerMissionBitWriter().Text(TemplateFor(offer)+"_name").Text(TemplateFor(offer)+"_FailedPanel_description").U64(mission.MissionId).Params([]).U64(Category).Text(MissionType).ToBitField();
            default:throw new InvalidDataException("NPC contact objective class is not served.");
        }
    }
    /// <summary>EVIDENCE: the contact's AI override (as the assassination target's, label AIContactTarget, the contact's name seed).</summary>
    /// <summary>The respawn encounter's override: the accept's CreationData, XML-escaped (the scenario channel reads it back, unescaped, for the
    /// giver's spawn request: EncounterScenarioScript.Texts).</summary>
    internal static string GiverOverride(string? creationData)=>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<MissionGiverOverride>\n <label>EncounterMissionGiverCreationData</label>\n <data>{System.Security.SecurityElement.Escape(creationData??"")}</data>\n</MissionGiverOverride>\n";
    internal static string ContactOverride(NativeMissionOffer offer)=>
        NativeOnFootAssassinationFamily.TargetOverride(offer).Replace("<label>AIAssassinationTarget</label>","<label>AIContactTarget</label>",StringComparison.Ordinal);
    /// <summary>
    /// MissionGiverConversation [stage u8, template ×3, variables, category, U24, U28, params, giver faction, giver market, mission id, "$MissionType_…;"]. EVIDENCE
    /// params: stage 0 [80 "1", options, rank, item (offer form), place (offer form), TIME_LEFT, tips, help "Collect", target]; stage 2 [options, item (panel form),
    /// place, TIME_LEFT, rank, tips, help, target]; stage 3 [options, rank].
    /// </summary>
    private EdServerMissionBitField ConversationPayload(NativeMission mission,byte stage)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);var options=NativeOnFootSettlementFamily.OptionParams(offer).ToArray();
        EdServerMissionParam[] parameters=stage switch
        {
            0=>[new("","1",80,0),..options,Rank,ItemOffer(offer),..Place(offer,false),TimeLeft(offer.Expiry),..Tips,Tip(83,"Mission_OnFootHelp_Collect"),Target(offer)],
            2=>[..options,ItemPanel(offer),..Place(offer,false),TimeLeft(offer.Expiry),Rank,..Tips,Tip(83,"Mission_OnFootHelp_Collect"),Target(offer)],
            _=>[..options,Rank],
        };
        return new EdServerMissionBitWriter().U8(stage).Text(template).Text(template).Text(template).Text(Variables(offer)).U32(Category).U32(OfferLook(offer).U24).U32(offer.NpcLook)
            .Params(parameters).U64(offer.GiverFaction).U64(offer.GiverMarket).U64(mission.MissionId).Text($"${MissionType};").ToBitField();
    }
    /// <summary>EVIDENCE panels: Travel (state 7) [item, options, place, TIME_LEFT, rank, 84, ASSOCIATE_ALT] and Find (3) [options, place, item, TIME_LEFT, rank, 84,
    /// ASSOCIATE_ALT, target], systems [target], field 9 2 with the params again; Deliver (6 and 2) [options, GOTO_PORT giver, 30, 23, GoTo_System, 22, TIME_LEFT,
    /// rank, ASSOCIATE], systems [giver, giver], markets [giver], field 9 0, no params, field 14 1. Every panel keeps the mission expiry.</summary>
    private EdServerMissionBitField PanelPayload(NativeMission mission)
    {
        var offer=mission.Offer;var template=TemplateFor(offer);var options=NativeOnFootSettlementFamily.OptionParams(offer).ToArray();
        var associateAlt=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1);
        if(mission.State is Deliver or Return)
            return EdServerMissionObjectiveCodec.WritePanel(new()
            {
                Template=template,Description=$"{template}_DeliverPanel_description",Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                Params=
                [
                    ..options,new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_PORT;",offer.GiverDestinationKind),$"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
                    new("","",30,0),new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
                    new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),TimeLeft(offer.Expiry),Rank,new("$MISSIONUTIL_CONTRACT_ASSOCIATE;",offer.GiverName,1,1),
                ],
                Systems=[offer.GiverSystem,offer.GiverSystem],Markets=[offer.GiverMarket],Category=Category,ShortName=ShortName,Tail=new(0,[],false,false,0,1,MissionType),
            });
        var find=mission.State==Find;
        EdServerMissionParam[] parameters=find
            ?[..options,..Place(offer,true),ItemPanel(offer),TimeLeft(offer.Expiry),Rank,new("","",84,0),associateAlt,Target(offer)]
            :[ItemPanel(offer),..options,..Place(offer,true),TimeLeft(offer.Expiry),Rank,new("","",84,0),associateAlt];
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=template,Description=$"{template}_{(find?"Find":"Travel")}Panel_description",Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,Params=parameters,
            Systems=[offer.DestinationSystem],Markets=[],Category=Category,ShortName=ShortName,Tail=new(2,parameters,false,false,0,0,MissionType),
        });
    }

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE (the hand-in RPC87): the giver alone, u8 1, one effect of type 1 at the giver system worth the option reputation, no summary.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>null;
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
