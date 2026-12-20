using System.Globalization;
using DangerouslyOffline.Client;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The megaship families, each built from its own official run (capture full-20261107-152316, accept → turn-in, the RPC84/85/86/87 pairs and the
/// RPC90 record maps of every listener): Mission_HackMegaship (template 80006, category 48, short name "MegashipScan": scan the megaship's data link)
/// and MISSION_DisableMegaship (template 80005, category 65, short name "MegashipDisable": shoot down N of its turret subsystems). The client does the
/// work (the megaship scan, the exposed module, the turret count): the server offers the mission against a megaship it serves, answers the accept and
/// drives the captured transitions. Opt-in keys "HackMegaship" and "DisableMegaship" (off by default).
/// <para><b>The target (EVIDENCE).</b> No market id: three fields name the megaship. Offer and state-0 panel param 33 "&lt;name&gt;,&lt;bodyAddr&gt;", offer param
/// 81 "&lt;bodyAddr&gt;:1:&lt;short name&gt;" (the 1 constant on 6/6 offers, also for 5 turrets) and the ProgressOnEventRecieved u64 = the megaship's
/// bodysiteId (both runs: the space-sites entry of that system has that bodysiteId, that name and that arrival bodyAddr; one arrival body is the
/// system's star, the bare system address). POLICY: a target is a space-sites megaship (<see cref="Candidates"/>) confirmed against the served starsystem
/// document of its system (<see cref="INativeMissionWorld.ServedMegaship"/>: present, its client-frame arrival body; <see cref="Targets"/>), so a
/// megaship the document withholds is never named; with no served candidate the family offers nothing.</para>
/// <para><b>EVIDENCE graphs</b> (transition numbers differ between the two templates; the captured order is kept):</para>
/// <list type="bullet">
/// <item>Hack: 0 [ProgressOnEventRecieved#7 t0 "DatapointScanned" → 4, panel#3 t1, Timeout#8 t2 (the expiry, kind 1)]; 4 [InboxMessage#0 t0
/// (CollectRewardMessage_001, unnamed sender), panel#4 t1 (the return to the giver, no expiry), ObjectiveCompleteVoiceNotification#6 t2 → 2];
/// 2 [panel#4 t0; giver station VisitStation#9 t1 = turn-in].</item>
/// <item>Disable: 0 [panel#3 t0 (catalogue field 13 = 2), Timeout#8 t1, ProgressOnEventRecieved#7 t2 "TurretDisabled" → 4]; 4 [InboxMessage#0 t0
/// (CollectReward_001 with the giver contact and the return records), Voice#6 t1 → 2, panel#4 t2]; 2 [giver station VisitStation#9 t0 = turn-in,
/// panel#4 t1].</item>
/// <item>The client sent no RPC85 for the first megaship scan or for single turret kills: only the completion event. The client fired the voice
/// objective right after the RPC86 that listed it (the redirect to the giver). The state-0 objectives are the same on every ship listener in every
/// system (RPC90 in the giver, transit and target systems). Every RPC86: h148 0, b168/b169 false. RPC84: [giver station (empty), ship].</item>
/// <item>Turn-in (RPC85 on the giver station listener with RewardChoice): RPC87 h148 2, the option's credits, the giver alone (u8 1, the option's
/// reputation and influence in the giver system); Hack (option 1, credits): u70 0 and no summary; Disable (option 2, a ship material): u70 1 through
/// the shared material path, S50 "&lt;Mat&gt;,&lt;qty&gt;;", and the "EP_up" summary.</item>
/// </list>
/// <para>INFERRED (never fired in the runs): Timeout in state 0 fails the mission and abandon/failure penalise the giver alone (the planetary scan's
/// rules: the closest captured scan family); states 4 and 2 carry no Timeout, so they never expire; the inbox objective changes nothing; the Disable
/// summary-less credits turn-in and the Hack summary for a material option follow their own captured turn-in (Hack none, Disable EP_up).</para>
/// <para>POLICY: target selection, offer generation and rewards (<see cref="Generate"/>).</para>
/// </summary>
internal sealed class NativeMegashipFamily(bool disable):NativeMissionFamily
{
    internal const int Pass=13;
    internal const uint Travel=0,Done=4,Return=2;
    internal const string Event="ProgressOnEventRecieved",Inbox="InboxMessage",Voice="ObjectiveCompleteVoiceNotification";
    internal const string HackEvent="DatapointScanned",DisableEvent="TurretDisabled";
    /// <summary>POLICY: a megaship is a target candidate up to this distance from the giver's system (official targets 25.6..49.6 ly, 6 offers).</summary>
    internal const double MaximumTargetLy=100;
    /// <summary>POLICY: a board confirms the targets of at most this many systems (the nearest with an eligible megaship): each confirmation reads that
    /// system's starsystem document, which the board warm-up reads ahead.</summary>
    internal const int MaximumTargetSystems=5;
    /// <summary>EVIDENCE (6/6 offers): q38 86400; POLICY: the offer and mission expire 24 h after generation (official offers ~24 h ahead).</summary>
    internal const long OfferSeconds=86_400;
    /// <summary>POLICY fit (6 official offers, both templates): option 1 ≈ 211750 × (tier + 1), residual ×0.985..×1.034.</summary>
    internal const double RewardPerTier=211_750;
    /// <summary>EVIDENCE (Hack, 1/1 completed): the scanned target listed a "Comms_Array" tag and no "Data_Points_*" tag (the data scan was the ship
    /// uplink); POLICY: a Hack target needs this tag.</summary>
    internal const string HackTag="Comms_Array";
    internal const string TurretTag="Defence_Turrets_";
    /// <summary>EVIDENCE (6 offers): the commodity option's goods with their counts, 38..50 units.</summary>
    internal static readonly (string Name,int Weight)[] Commodities=[("Nanobreakers",2),("NeofabricInsulation",1),("InsulatingMembrane",1),("CoolingHoses",1),("ArticulationMotors",1)];
    internal const int CommodityUnitsMinimum=38,CommodityUnitsMaximum=50;
    /// <summary>EVIDENCE (4/4 material options): grade-2 ship materials, quantity = tier + 4, credits option 1 − (10000 + qty × 75000).</summary>
    internal static readonly (string Name,int Weight)[] Materials=[("MechanicalEquipment",2),("ConductiveComponents",1),("ConsumerFirmware",1)];
    internal const int MaterialQuantityOffset=4,MaterialGrade=2;
    /// <summary>POLICY: the material option replaces the reputation option on 4 of 5 offers whose material fits (EVIDENCE 4 of the 5 such offers).</summary>
    internal const int MaterialShare=4,MaterialOf=5;
    /// <summary>EVIDENCE (2 boost options): the boosted reputation is at least 6.01; credits = option 1 − 100000 × boost, at least 10000.</summary>
    internal const double MinimumBoosted=6.01,MinimumCredits=10_000;

    public override string Key=>disable?"DisableMegaship":"HackMegaship";
    public override string Template=>disable?"MISSION_DisableMegaship":"Mission_HackMegaship";
    public override ulong TemplateId=>disable?80005UL:80006UL;
    public override uint Category=>disable?65u:48u;
    public override string ShortName=>disable?"MegashipDisable":"MegashipScan";
    public override int BoardPass=>Pass;
    /// <summary>EVIDENCE: the Hack turn-in (option 1, credits) answered u70 0; a material option answers 1 through the shared path.</summary>
    public override byte TurnInU70=>0;
    /// <summary>EVIDENCE: every RPC86 of both runs carried h148 0.</summary>
    public override byte ProgressH148=>0;
    /// <summary>EVIDENCE: RPC84 lists the giver station (no objectives) then the ship.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[NativeMissionListener.GiverStation,NativeMissionListener.Ship];
    /// <summary>POLICY (as the planetary scan): a refused turn-in also lists the giver station objectives the RPC85 named.</summary>
    public override bool ProgressEchoesListeners=>true;
    /// <summary>POLICY: an opt-in family stays out of the engineer invite rotation.</summary>
    public override bool EngineerInvite=>false;
    /// <summary>The template's material option is drawn by the family (<see cref="Generate"/>: quantity by tier, the commodity option kept), not by the
    /// shared table.</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.System;
    private string EventName=>disable?DisableEvent:HackEvent;
    /// <summary>EVIDENCE: #hacktarget Datalink (Hack), #disabletarget Turret (Disable).</summary>
    private string TargetTag=>disable?"Turret":"Datalink";

    private static readonly NativeMissionObjectiveSpec[] HackObjectives=
    [
        new(NativeMissionListener.Ship,7,0,Event,NativeMissionTransition.Progress,Travel,Done),
        new(NativeMissionListener.Ship,3,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Travel),
        new(NativeMissionListener.Ship,8,2,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Travel),
        new(NativeMissionListener.Ship,0,0,Inbox,NativeMissionTransition.Progress,Done),
        new(NativeMissionListener.Ship,4,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Done),
        new(NativeMissionListener.Ship,6,2,Voice,NativeMissionTransition.Progress,Done,Return),
        new(NativeMissionListener.Ship,4,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
        new(NativeMissionListener.GiverStation,9,1,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
    ];
    private static readonly NativeMissionObjectiveSpec[] DisableObjectives=
    [
        new(NativeMissionListener.Ship,3,0,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Travel),
        new(NativeMissionListener.Ship,8,1,EdServerMissionObjectiveCodec.Timeout,NativeMissionTransition.Fail,Travel),
        new(NativeMissionListener.Ship,7,2,Event,NativeMissionTransition.Progress,Travel,Done),
        new(NativeMissionListener.Ship,0,0,Inbox,NativeMissionTransition.Progress,Done),
        new(NativeMissionListener.Ship,6,1,Voice,NativeMissionTransition.Progress,Done,Return),
        new(NativeMissionListener.Ship,4,2,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Done),
        new(NativeMissionListener.GiverStation,9,0,EdServerMissionObjectiveCodec.VisitStation,NativeMissionTransition.TurnIn,Return),
        new(NativeMissionListener.Ship,4,1,EdServerMissionObjectiveCodec.Panel,NativeMissionTransition.Abandon,Return),
    ];
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>disable?DisableObjectives:HackObjectives;

    /// <summary>EVIDENCE: no Timeout objective after the completion event (states 4 and 2; their panel carries expiry 0).</summary>
    public override long? ExpiryOf(NativeMission mission)=>mission.State==Travel?mission.Offer.Expiry:null;
    /// <summary>The return state is reached only through the captured chain.</summary>
    public override bool TurnInReady(NativeMission mission)=>mission.State==Return;
    /// <summary>EVIDENCE q38 86400 (6/6); a test-mode offer shows the time it really has left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>offer.TestMode?(ulong)Math.Max(0,offer.Expiry-now):OfferSeconds;

    // ---------------------------------------------------------------- targets
    /// <summary>A plain name the offer texts can carry (param 33 splits at ',', the variables at ':').</summary>
    internal static bool Plain(string? text)=>text is {Length:>0 and <=128}&&!text.Any(c=>char.IsControl(c)||c is ',' or ':' or ';' or '$' or '#' or '|' or '+' or '£');
    /// <summary>The lower bound n of a "Defence_Turrets_n_m" tag (0 without one).</summary>
    internal static int TurretFloor(NativeMegaship ship)
    {
        foreach(var tag in ship.Tags)
            if(tag.StartsWith(TurretTag,StringComparison.Ordinal)&&tag[TurretTag.Length..].Split('_') is [var low,_]
                &&int.TryParse(low,NumberStyles.None,CultureInfo.InvariantCulture,out var floor)&&floor>0)return Math.Min(floor,99);
        return 0;
    }
    /// <summary>POLICY eligibility: a Hack target lists <see cref="HackTag"/>; a Disable target a turret tag (EVIDENCE: the captured target listed
    /// "Defence_Turrets_5_10"; the ship classes of the other official Disable targets list turret tags in the space-sites data).</summary>
    internal bool Eligible(NativeMegaship ship)=>disable?TurretFloor(ship)>0:ship.Tags.Contains(HackTag,StringComparer.Ordinal);
    /// <summary>
    /// The target candidates of a board: every space-sites megaship (<see cref="INativeMissionWorld.Megaships"/>) with a plain name, whose arrival body
    /// is in its own system, within <see cref="MaximumTargetLy"/> of the giver by the neighbour index coordinates (no pack shard is read), the giver's
    /// own system included (test mode "here"; <see cref="Generate"/> leaves it out otherwise). Not yet confirmed served (that is per drawn target).
    /// </summary>
    internal static IReadOnlyList<NativeMegaship> Candidates(INativeMissionWorld world,SystemEconomy here)
    {
        var ships=world.Megaships();
        if(ships.Count==0||(here.Coords??world.Coordinates(here.Address)) is not {} origin)return [];
        var output=new List<NativeMegaship>();
        foreach(var ship in ships.OrderBy(value=>value.System).ThenBy(value=>value.Site))
        {
            var system=ship.System&FactionIdentity.SystemMask;
            if(ship.Site==0||(ship.Body&FactionIdentity.SystemMask)!=system||!Plain(ship.Name)||!Plain(ship.SystemName))continue;
            if((system==(here.Address&FactionIdentity.SystemMask)?origin:world.Coordinates(ship.System)) is not {} at)continue;
            var ly=Math.Round(Math.Sqrt((at.X-origin.X)*(at.X-origin.X)+(at.Y-origin.Y)*(at.Y-origin.Y)+(at.Z-origin.Z)*(at.Z-origin.Z)),6);
            if(!double.IsFinite(ly)||ly>MaximumTargetLy)continue;
            output.Add(ship with{DistanceLy=ly});
        }
        return output;
    }

    /// <summary>
    /// The confirmed targets of a board (every document read of the family happens here, in the board's world inputs and its warm-up; no draw): the
    /// <see cref="Candidates"/> eligible for one of <paramref name="families"/>, outside the giver's system unless <paramref name="includeHere"/> (test
    /// mode "here"), of the nearest <see cref="MaximumTargetSystems"/> systems, each replaced by its served form (<see cref="INativeMissionWorld.ServedMegaship"/>:
    /// the served name, client-frame body and tags); a withheld one, or one whose served form is unusable or no longer eligible, is dropped.
    /// </summary>
    /// <param name="budget">The read budget of the board build or the warm-up (<see cref="NativeBoardBudget"/>; only cold checks count against it); a
    /// megaship whose served-document check is skipped is no target. Null (direct callers): every check is made.</param>
    internal static IReadOnlyList<NativeMegaship> Targets(INativeMissionWorld world,SystemEconomy here,IReadOnlyList<NativeMegashipFamily> families,bool includeHere,NativeBoardBudget? budget=null)
    {
        var output=new List<NativeMegaship>();
        foreach(var ship in TargetSystems(world,here,families,includeHere).SelectMany(group=>group))
        {
            if(budget?.Allows("megaships",world.DocumentCold(ship.System))==false)continue;
            if(world.ServedMegaship(ship.System,ship.Site,ship.Name) is not {} served||(served.Body&FactionIdentity.SystemMask)!=(ship.System&FactionIdentity.SystemMask)
                ||!Plain(served.Name)
                // A captured name the commander's game cannot read (English, Cyrillic; no label domain covers megaships) is no target (NativeMissionDisplay).
                ||!NativeMissionDisplay.Readable(served.Name))continue;
            // The served bodysiteId: the document may serve this ship under another capture's id (SpaceSitePass keeps one copy), and the client's
            // scan event names the id it renders (docs/missions/MEGASHIP-DUPLICATE.md).
            var merged=ship with{Site=served.Site,Name=served.Name,Body=served.Body,Tags=served.Tags};
            if(families.Any(family=>family.Eligible(merged))&&!output.Any(value=>value.System==merged.System&&value.Site==merged.Site))output.Add(merged);
        }
        return output;
    }
    /// <summary>The candidate systems <see cref="Targets"/> confirms, nearest first (no document read; the warm-up's preload reads their pack systems).</summary>
    internal static IEnumerable<IGrouping<ulong,NativeMegaship>> TargetSystems(INativeMissionWorld world,SystemEconomy here,IReadOnlyList<NativeMegashipFamily> families,bool includeHere)
    {
        var home=here.Address&FactionIdentity.SystemMask;
        return Candidates(world,here).Where(ship=>(includeHere||(ship.System&FactionIdentity.SystemMask)!=home)&&families.Any(family=>family.Eligible(ship)))
            .GroupBy(ship=>ship.System).OrderBy(group=>group.Min(ship=>ship.DistanceLy)).ThenBy(group=>group.Key).Take(MaximumTargetSystems).ToArray();
    }

    // ---------------------------------------------------------------- offers
    /// <summary>
    /// POLICY generation, one offer per giver: a target drawn uniformly among the family's eligible confirmed targets in other systems
    /// (<see cref="Targets"/>; test mode: the nearest); the
    /// combat tier from the pooled histogram (<see cref="NativeMissionDifficulty"/>; Hack shows no rank param, EVIDENCE, but its reputation follows a
    /// tier too); option 1 = <see cref="RewardPerTier"/> × (tier + 1) × 0.98..1.04; reputation = influence = 0.66 × (tier + 1) (EVIDENCE 6/6);
    /// options [credits, commodity, reputation boost] with the last two in drawn order, the material replacing the reputation boost
    /// (<see cref="Options"/>); Disable: 1..n turrets, n the target's turret-tag floor (official 5, 1, 1); Hack: one data link (EVIDENCE 3/3).
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.Megaships is not {Count:>0} pool)yield break;
        uint Draw(uint bound)=>bound==0?0:BitConverter.ToUInt32(context.Random(4))%bound;
        var eligible=pool.Where(ship=>TargetSystem(context,ship.System)&&Eligible(ship)).ToArray();
        if(eligible.Length==0)yield break;
        var target=context.Test is not null?eligible.OrderBy(ship=>ship.DistanceLy).ThenBy(ship=>ship.Site).First():eligible[Draw((uint)eligible.Length)];
        var tier=NativeMissionDifficulty.CombatTier(BitConverter.ToUInt32(context.Random(4)));
        var reward=Math.Round(RewardPerTier*(tier+1)*(0.98+Draw(6_001)/100_000.0));
        var count=disable?1+(int)Draw((uint)TurretFloor(target)):1;
        yield return new()
        {
            Family=Key,Expiry=context.Now+OfferSeconds,BaseReward=reward,Options=Options(reward,tier,Draw),CombatRank=tier,KillCount=count,
            DestinationKind=NativeMissionDestinationKind.MegaShip,DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
            MegashipSite=target.Site,MegashipName=target.Name,MegashipBody=target.Body,
        };
    }
    internal static T Weighted<T>((T Value,int Weight)[] rows,uint pick)
    {
        foreach(var (value,weight) in rows){if(pick<weight)return value;pick-=(uint)weight;}
        return rows[^1].Value;
    }
    /// <summary>EVIDENCE (6/6): option-1 reputation and influence of combat tier n.</summary>
    internal static double Reputation(int tier)=>Math.Round(0.66*(Math.Clamp(tier,0,8)+1),6);
    /// <summary>
    /// The three options (EVIDENCE shapes, 6 offers): option 1 credits; then a commodity option and a reputation-boost option in drawn order (the
    /// commodity sits at option 2 on 4 offers, 3 on 2; every offer keeps one); a material option replaces the reputation boost (4 of 6 offers).
    /// Commodity: 38..50 units of an official good, credits option 1 − units × the galactic mean (POLICY: official prices varied by a few percent).
    /// Reputation boost: boosted = max(6.01, nominal + 0.90..0.99 × option 1 / 100000), capped at 30; credits option 1 − 100000 × boost, at least 10000
    /// (EVIDENCE 2/2: 6.01 with 10000 on a tier-0 offer, 8.068853 with 21286.6875 on a tier-2 offer). Material: <see cref="Materials"/>, quantity
    /// tier + 4, credits option 1 − (10000 + qty × 75000) (EVIDENCE 4/4), only when that leaves 10000 (POLICY; the tier-0 offer had none).
    /// </summary>
    internal static List<NativeMissionOption> Options(double reward,int tier,Func<uint,uint> draw)
    {
        var nominal=Reputation(tier);
        var first=new NativeMissionOption{Credits=reward,Reputation=nominal,Influence=nominal,Boost=0};
        var commodity=CommodityOption(reward,nominal,draw);
        var share=0.90+draw(10)/100.0;
        var boosted=Math.Round(Math.Min(30,Math.Max(MinimumBoosted,nominal+share*reward/100_000)),6);
        var boost=new NativeMissionOption{Credits=Math.Max(MinimumCredits,Math.Round(reward-100_000*(boosted-nominal),6)),Reputation=boosted,Influence=nominal,Boost=1};
        var commodityFirst=draw(2)==0;
        var options=new List<NativeMissionOption>{first,commodityFirst?commodity:boost,commodityFirst?boost:commodity};
        var quantity=Math.Clamp(tier,0,8)+MaterialQuantityOffset;
        var materialCredits=reward-(NativeOnFootRewards.ShareBase+quantity*NativeMissionRewards.UnitValue[MaterialGrade]);
        if(materialCredits>=MinimumCredits&&draw(MaterialOf)<MaterialShare)
            options[options.IndexOf(boost)]=new()
            {
                Credits=Math.Round(materialCredits,6),Reputation=nominal,Influence=nominal,Boost=NativeMissionRewards.MaterialBoost,
                Microresource=Weighted(Materials,draw((uint)Materials.Sum(row=>row.Weight))),MicroresourceQuantity=quantity,
            };
        return options;
    }
    /// <summary>The commodity option: the drawn good, else the next one of the table that fits; units reduced until option 1 keeps 10000.</summary>
    private static NativeMissionOption CommodityOption(double reward,double nominal,Func<uint,uint> draw)
    {
        var start=Commodities.Select(row=>row.Name).ToList().IndexOf(Weighted(Commodities,draw((uint)Commodities.Sum(row=>row.Weight))));
        var units=CommodityUnitsMinimum+(int)draw(CommodityUnitsMaximum-CommodityUnitsMinimum+1);
        for(var i=0;i<Commodities.Length;i++)
        {
            var name=Commodities[(start+i)%Commodities.Length].Name;var mean=NativeMissionCommodities.Mean(name);
            if(mean<=0)continue;
            var fit=(int)Math.Min(units,Math.Floor((reward-MinimumCredits)/mean));
            if(fit>=1)return new(){Credits=Math.Truncate(reward-fit*mean),Reputation=nominal,Influence=nominal,Boost=3,Commodity=name,CommodityQuantity=fit};
        }
        // No good fits (never at the official reward scale): an influence boost instead (POLICY).
        return new(){Credits=MinimumCredits,Reputation=nominal,Influence=Math.Round(nominal+MinimumBoosted,6),Boost=2};
    }
    /// <summary>Test mode: the test-mode expiry and one turret; the target is already the nearest eligible megaship (<see cref="Generate"/>).</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        if(disable)offer.KillCount=1;
        return true;
    }

    // ---------------------------------------------------------------- offer text
    /// <summary>The option records in the captured order: option 1 credits marked, the boosted reputation first, a commodity's records 43/49 or a
    /// material's 42/48 before its credits, state, reputation and influence.</summary>
    internal static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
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
    private string Name(NativeMissionOffer offer)=>offer.MegashipName??"";
    /// <summary>The target's bodysiteId and body as served now (<see cref="Resolve"/>), else as stored.</summary>
    internal static ulong SiteOf(NativeMissionOffer offer)=>offer.ResolvedMegashipSite!=0?offer.ResolvedMegashipSite:offer.MegashipSite;
    internal static ulong BodyOf(NativeMissionOffer offer)=>offer.ResolvedMegashipSite!=0?offer.ResolvedMegashipBody:offer.MegashipBody;
    /// <summary>EVIDENCE (full-20261107-152316): the Ship Log Uplink scan is PUT scannable/scan with this groupName and the megaship's bodysiteId; the
    /// client sent the Hack RPC85 (state 0, the DatapointScanned event, whose u64 was that same bodysiteId) 15 ms later, before the scan reply.</summary>
    internal const string UplinkGroup="MegaShipRoute";
    /// <summary>
    /// Diagnostic only (no state change): an uplink scan in the target system of a held Hack mission still in state 0 is logged with the scanned
    /// and the target bodysiteId; a scan of another id explains a mission that does not progress (the client matches the event by bodysiteId;
    /// TEST 2026-11-22, docs/missions/MEGASHIP-DUPLICATE.md).
    /// </summary>
    internal static void NoteScan(AccountState account,ulong site,string group,ulong system)
    {
        if(group!=UplinkGroup||account.NativeMissions is not {} ledger)return;
        foreach(var mission in ledger.Active)
        {
            var offer=mission.Offer;
            if(offer.Family!="HackMegaship"||mission.State!=Travel
                ||(offer.DestinationSystem&FactionIdentity.SystemMask)!=(system&FactionIdentity.SystemMask))continue;
            var matched=site==SiteOf(offer);
            OfflineDiagnostics.Current?.Write(matched?"info":"warning","missions",matched?"megaship.scan.matched":"megaship.scan.other-site",
                matched?"The uplink scan names the held megaship mission's target; the client completes the objective."
                    :"The uplink scan names another bodysiteId than the held megaship mission's target; the client will not complete the objective.",
                new Dictionary<string,string?>{["missionId"]=mission.MissionId.ToString(CultureInfo.InvariantCulture),["family"]=offer.Family,
                    ["scanned"]=site.ToString(CultureInfo.InvariantCulture),["target"]=SiteOf(offer).ToString(CultureInfo.InvariantCulture),
                    ["stored"]=offer.MegashipSite.ToString(CultureInfo.InvariantCulture)});
        }
    }
    /// <summary>
    /// Read-time fallback for held megaship missions (no save edit): a mission stored with a bodysiteId the served document no longer lists (the
    /// duplicate copy SpaceSitePass now drops) targets the one served megaship of the same name in its system (<see cref="INativeMissionWorld.ServedMegaship"/>),
    /// so its scan event, panel and offer records name the ship the client renders. A mission whose stored id is served, or whose ship is not served
    /// at all, is left as stored. Run on every mission call before replies are built.
    /// </summary>
    internal static void Resolve(NativeMissionLedger ledger,INativeMissionWorld world)
    {
        foreach(var mission in ledger.Active)
        {
            var offer=mission.Offer;
            if(offer.Family is not ("HackMegaship" or "DisableMegaship")||offer.MegashipSite==0||offer.MegashipName is not {Length:>0} name)continue;
            NativeMegaship? served;
            try{served=world.ServedMegaship(offer.DestinationSystem,offer.MegashipSite,name);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){continue;}
            if(served is null||served.Site==offer.MegashipSite||(served.System&FactionIdentity.SystemMask)!=(offer.DestinationSystem&FactionIdentity.SystemMask)){offer.ResolvedMegashipSite=0;offer.ResolvedMegashipBody=0;continue;}
            offer.ResolvedMegashipSite=served.Site;offer.ResolvedMegashipBody=served.Body;
        }
    }
    private EdServerMissionParam TargetType=>new("$MissionUtil_Contract_Target_Type;","MissionUtil_FactionTag_"+TargetTag,0,1);
    private static EdServerMissionParam Kills(NativeMissionOffer offer)=>new("$MissionUtil_Contract_Kills_Required;",Math.Max(1,offer.KillCount).ToString(CultureInfo.InvariantCulture),4,1);
    private EdServerMissionParam[] Megaship(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_GOTO_MEGA_SHIP;",Name(offer),39,0),
        new("",$"{Name(offer)},{BodyOf(offer).ToString(CultureInfo.InvariantCulture)}",33,0),
    ];
    /// <summary>EVIDENCE order (6/6): options, the megaship (39, 33), the system with its distance (39, 22 "address£name (distance)"), target type and
    /// count (flag 1), then Disable only: combat rank, the illegal warning, time left; last the target record 81.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var distance=$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)";
        return
        [
            ..OptionParams(offer),..Megaship(offer),
            new("$MissionUtil_Contract_GoTo_System;",distance,39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),distance),22,0),
            TargetType,Kills(offer),
            ..(disable?new[]{NativeAssassinateFamily.RequiredCombatRank(offer.CombatRank),new("","Mission_Illegal_Warning",41,0),TimeLeft(offer.Expiry)}:[]),
            new("",$"{BodyOf(offer).ToString(CultureInfo.InvariantCulture)}:1:{ShortName}",81,0),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (6/6, in order).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#DestinationSettlementSystemName={offer.DestinationSystemName}:#destinationMegashipSystemName={offer.DestinationSystemName}:#destinationMegashipName={Name(offer)}"
        +$":#{(disable?"disabletarget":"hacktarget")}=$MissionUtil_FactionTag_{TargetTag};:#targetnumber={Math.Max(1,offer.KillCount).ToString(CultureInfo.InvariantCulture)}"+Contact(offer);

    // ---------------------------------------------------------------- objectives
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case EdServerMissionObjectiveCodec.Timeout:return EdServerMissionObjectiveCodec.WriteTimeout((ulong)Math.Max(0,offer.Expiry),1);
            // EVIDENCE: the event, 0, the target's bodysiteId, three false bools.
            case Event:return new EdServerMissionBitWriter().Text(EventName).U64(0).U64(SiteOf(offer)).Bool(false).Bool(false).Bool(false).ToBitField();
            case Voice:return new EdServerMissionBitWriter().ToBitField();
            case Inbox:return disable?GiverInbox(mission):UnnamedInbox(mission);
            case EdServerMissionObjectiveCodec.Panel:return spec.Index==3?TargetPanel(mission):ReturnPanel(mission);
            case EdServerMissionObjectiveCodec.VisitStation:
                // EVIDENCE: kind 2, the option records only, the giver's contact, the captured constant fields.
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=Template,Params=[..OptionParams(offer)],Kind=2,Category=Category,StationFaction=offer.GiverFaction,ContactSeed=offer.ContactSeed,
                    Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),
                    MissionId=mission.MissionId,Market=offer.GiverMarket,
                });
            default:throw new InvalidDataException("Megaship objective class is not served.");
        }
    }
    /// <summary>EVIDENCE the return records (panel#4 and the Disable inbox): GOTO_STATION (38, the giver as "$MissionUtil_Station", key captured at a
    /// megaship giver; POLICY the shared label rule for other kinds), the giver market (23), the giver system (39, 22).</summary>
    internal static EdServerMissionParam[] ReturnTo(NativeMissionOffer offer)=>
    [
        new(offer.GiverDestinationKind==NativeMissionDestinationKind.MegaShip?"$MISSIONUTIL_CONTRACT_GOTO_STATION;"
                :NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.GiverDestinationKind),
            $"$MissionUtil_Station:#StationName={offer.GiverMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.GiverMarketDistance)};)",38,0),
        new("",$"{offer.GiverMarket.ToString(CultureInfo.InvariantCulture)}:{offer.GiverMarketName}",23,0),
        new("$MissionUtil_Contract_GoTo_System;",offer.GiverSystemName,39,0),
        new("",$"{offer.GiverSystem.ToString(CultureInfo.InvariantCulture)}:{offer.GiverSystemName}",22,0),
    ];
    /// <summary>EVIDENCE panel#3 (state 0): time left first, options, target type and count, the megaship (39, 33), the system (39 plain, 22
    /// "address:name"); no system or market list; catalogue field 13 = 2 on Disable, 0 on Hack.</summary>
    private EdServerMissionBitField TargetPanel(NativeMission mission)
    {
        var offer=mission.Offer;
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=Template,Expiry=(ulong)Math.Max(0,offer.Expiry),MissionId=mission.MissionId,Category=Category,ShortName=ShortName,
            Params=
            [
                TimeLeft(offer.Expiry),..OptionParams(offer),TargetType,Kills(offer),..Megaship(offer),
                new("$MissionUtil_Contract_GoTo_System;",offer.DestinationSystemName,39,0),
                new("",$"{offer.DestinationSystem.ToString(CultureInfo.InvariantCulture)}:{offer.DestinationSystemName}",22,0),
            ],
            Tail=new(0,[],false,false,disable?2u:0u,0,""),
        });
    }
    /// <summary>EVIDENCE panel#4 (states 4 and 2): "_CollectReward_description", no expiry, options then the return records; systems [giver],
    /// markets [giver]; field 13 = 0.</summary>
    private EdServerMissionBitField ReturnPanel(NativeMission mission)
    {
        var offer=mission.Offer;
        return EdServerMissionObjectiveCodec.WritePanel(new()
        {
            Template=Template,Description=Template+"_CollectReward_description",Expiry=0,MissionId=mission.MissionId,Category=Category,ShortName=ShortName,
            Params=[..OptionParams(offer),..ReturnTo(offer)],Systems=[offer.GiverSystem],Markets=[offer.GiverMarket],Tail=new(0,[],false,false,0,0,""),
        });
    }
    /// <summary>EVIDENCE Disable inbox: "_CollectReward_001" with the return records, the giver contact (seed, avatar, title) and giver record (as the
    /// planetary scan inbox), then a u32 unique per mail (meaning unknown; POLICY from the offer hash).</summary>
    private EdServerMissionBitField GiverInbox(NativeMission mission)
    {
        var offer=mission.Offer;var key=Template+"_CollectReward_001";var words=ContactWords(offer);
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(0).Text(key).Params(ReturnTo(offer));
        w.U64(Category).Text(key+"_Title").Text(Template+"_Name").Bool(false).Bool(false);
        w.U32(offer.ContactSeed).Text(Avatar(offer)).Text(ContactTitle(offer));
        w.U64(offer.GiverFaction).Text(offer.GiverName).U32(words[0]).U64(words[1]|(ulong)words[2]<<32).U32(0).U32(0).Text("").U32(words[6]).Bool(false).Bool(true).Text("");
        return w.U32(MailWord(offer)).Text("").ToBitField();
    }
    /// <summary>EVIDENCE Hack inbox: "_CollectRewardMessage_001", no params, a u32 (meaning unknown; POLICY from the offer hash) with an empty avatar and
    /// title, the unnamed sender record (as the passenger mail), then a u32 unique per mail (POLICY).</summary>
    private EdServerMissionBitField UnnamedInbox(NativeMission mission)
    {
        var offer=mission.Offer;var key=Template+"_CollectRewardMessage_001";
        var w=new EdServerMissionBitWriter();
        w.U64(mission.MissionId).U32(0).Text(key).Params([]);
        w.U64(Category).Text(key+"_Title").Text(Template+"_Name").Bool(false).Bool(false);
        w.U32(unchecked(offer.Hash*0x9E3779B1u)).Text("").Text("");
        w.U64(ulong.MaxValue).Text("").U32(5).U64(ulong.MaxValue).U32(0).U32(0).Text("").U32(0).Bool(false).Bool(true).Text("");
        return w.U32(MailWord(offer)).Text("").ToBitField();
    }
    private static uint MailWord(NativeMissionOffer offer)=>(offer.Hash^0x5BD1_E995u)&0x7FFF_FFFF;

    // ---------------------------------------------------------------- results
    public override long TurnInCredits(NativeMission mission,NativeMissionOption option)=>(long)Math.Truncate(option.Credits);
    /// <summary>EVIDENCE: the giver alone.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    /// <summary>EVIDENCE (one turn-in each): Hack none, Disable "EP_up" type 1.</summary>
    public override (string Text,byte Type)? TurnInSummary(NativeMission mission,ulong faction,bool down)=>disable?base.TurnInSummary(mission,faction,down):null;
    /// <summary>INFERRED (no abandon or failure captured; as the planetary scan): the giver alone.</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];

    // ---------------------------------------------------------------- live megaship sources
    private static readonly object fileLock=new();
    private static (SpaceSites? Source,IReadOnlyList<NativeMegaship> Ships) fileCache=(null,[]);
    private static bool IsMegaship(JsonObject site)=>SpaceSites.Text(site["bodysiteprototype"])=="MegaShipBodySite";
    private static IReadOnlyList<string> Tags(JsonObject site)=>site["tags"] switch
    {
        JsonObject tags=>tags.Select(pair=>SpaceSites.Text(pair.Value)).OfType<string>().ToArray(),
        JsonArray list=>list.Select(SpaceSites.Text).OfType<string>().ToArray(),
        _=>[],
    };
    private static NativeMegaship? Read(JsonObject site,ulong system,string systemName)=>
        IsMegaship(site)&&SpaceSites.Id(site["bodysiteId"]) is {} id&&SpaceSites.Text(site["name"]) is {Length:>0} name
            &&site["instances"]?["0"]?["arrival"] is JsonObject arrival&&SpaceSites.Id(arrival["bodyAddr"]) is {} body
            ?new(system,systemName,id,name,body,Tags(site)):null;
    /// <summary>Every megaship of the host's space-sites file (MegaShipBodySite entries with their arrival body and tags), cached per loaded file.</summary>
    internal static IReadOnlyList<NativeMegaship> FromSpaceSites(SpaceSites? sites)
    {
        if(sites is null)return [];
        lock(fileLock)
        {
            if(ReferenceEquals(fileCache.Source,sites))return fileCache.Ships;
            var list=new List<NativeMegaship>();
            foreach(var system in sites.Systems)
                foreach(var site in system.Sites)
                    if(Read(site,system.Address,system.Name) is {} ship)list.Add(ship);
            fileCache=(sites,list);
            return list;
        }
    }
    private static readonly ConditionalWeakTable<string,Dictionary<ulong,NativeMegaship>> servedCache=new();
    /// <summary>The megaship <paramref name="site"/> as a served starsystem document (<paramref name="json"/>) lists it in unownedSettlements, else the one
    /// served megaship named <paramref name="name"/> (the same ship under another capture's bodysiteId, SpaceSitePass), else null; the parsed megaships
    /// are cached per document instance.</summary>
    internal static NativeMegaship? Served(string json,ulong system,ulong site,string? name=null)
    {
        var ships=servedCache.GetValue(json,text=>
        {
            var map=new Dictionary<ulong,NativeMegaship>();
            try
            {
                if(JsonNode.Parse(text) is JsonObject root&&root["starsystem"]?["unownedSettlements"] is JsonObject unowned)
                    foreach(var (_,node) in unowned)
                        if(node is JsonObject entry&&Read(entry,system,"") is {} ship)map.TryAdd(ship.Site,ship);
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
            return map;
        });
        if(ships.GetValueOrDefault(site) is {} exact)return exact;
        if(name is not {Length:>0})return null;
        NativeMegaship? named=null;
        foreach(var ship in ships.Values)
            if(ship.Name==name){if(named is not null)return null;named=ship;}
        return named;
    }
}
