using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeMissionListener;
using static DangerouslyOffline.Core.NativeMissionTransition;

namespace DangerouslyOffline.Core;

/// <summary>
/// The INFERRED on-foot (concourse terminal) analogy families (GROUND-MISSIONS-REGISTRY.md section 7): every terminal template the official boards
/// offered that has no accepted official run, built from the closest served family (<see cref="NativeMissionFamily.InferredFrom"/>). Opt-in only (each
/// key, or the group key <see cref="NativeMissionGate.OptInOnFootAnalogy"/>), board pass 9 (its own bound, after every captured pass, so no captured
/// family's draws or places move), never replayed.
/// <para>EVIDENCE for every family here (private captures 2026-10-31 and 2026-11-05, RPC81/RPC82 offers decoded with the production layout): the template
/// id, category, short name, SD8 mission type, the offer record order, the warnings, tips and help keys, the variable keys and order, the option-1 credit
/// range, the reputation and rank values, the option-2 microresource pairs (NativeOnFootRewards tables) and the offer lifetime (q38). The client
/// localisation (build 334925) holds the _name, _description and every panel description each family can emit.</para>
/// <para>POLICY for every family here: one rank and one effect (the template's most frequent pair), option 1 drawn in the captured range, the item of the
/// most frequent offer, the analogue's objective graph, panels and results.</para>
/// </summary>
internal static class NativeOnFootAnalogy
{
    internal const int Pass=9;
    internal static readonly NativeMissionFamily[] Families=
    [
        new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.Covert),new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.Hard),
        new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.Illegal),new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.IllegalCovert),
        new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.IllegalNcd),new NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant.IllegalHard),
        new NativeOnFootMassacreIllegalFamily(),new NativeOnFootOnslaughtFamily(illegal:false),new NativeOnFootOnslaughtFamily(illegal:true),
        new NativeOnFootHeistVariantFamily(ncd:false),new NativeOnFootHeistVariantFamily(ncd:true),new NativeOnFootHackDownloadVariantFamily(offline:false),
        new NativeOnFootHackDownloadVariantFamily(offline:true),new NativeOnFootHackUploadOvertFamily(),new NativeOnFootSabotageCovertFamily(),
        new NativeOnFootContactFamily(smuggle:true),new NativeOnFootContactFamily(smuggle:false),new NativeOnFootSalvageIllegalAbandonedFamily(),new NativeOnFootSalvageIllegalFamily(),
        new NativeOnFootDefenceCanisterFamily(),new NativeOnFootOnslaughtOfflineFamily(),
        // OWNER REQUEST 2026-12-03: the station-to-station delivery on the courier template (NativeOnFootStationDeliveryFamily.cs).
        new NativeOnFootStationDeliveryFamily(),
    ];
    /// <summary>Whether a family belongs to the group (opted in by <see cref="NativeMissionGate.OptInOnFootAnalogy"/>).</summary>
    internal static bool Member(NativeMissionFamily family)=>family.OnFootBoard&&family.BoardPass==Pass&&family.InferredFrom is not null;
}

/// <summary>The terminal assassination templates without an accepted run, built from 80009 (<see cref="NativeOnFootAssassinationVariantFamily"/>).</summary>
internal enum NativeOnFootAssassinationVariant{Covert,Hard,Illegal,IllegalCovert,IllegalNcd,IllegalHard}

/// <summary>
/// Mission_OnFoot_Assassination_Covert_MB 80014 ("OnFootAssassinationCovert"), _Hard_MB 80015, AssassinationIllegal_MB 80010, AssassinationIllegal_Covert_MB
/// 80011, AssassinationIllegal_NCD_MB 80013, AssassinationIllegal_Hard_MB 80012 (categories 41 legal, 59 illegal). INFERRED from 80009 (accepted run to the
/// hand-in): the same graph (travel, approach, hunt, attacked, leave, deliver), target override, encounter, payloads and results.
/// <para>EVIDENCE (offers): the record orders (covert drops the HostileShips warning and moves the marker after the help; the illegal ones name
/// Mission_OnFootHelp_AssassinationIllegal), the variable lists (covert: no pilotName2/minorFaction/PrimaryMissionType; NCD: PrimaryMissionType before
/// minorFaction).</para>
/// <para>POLICY: covert lists no detection-failure objective (its client event is UNKNOWN; as the covert upload 80035, the job never fails on detection);
/// the NCD (no collateral damage) rule is not enforced (no client signal tells a bystander kill from the target's: a kill or crime objective could fail
/// the job on the target itself); _Hard keeps the 80009 target override (its difficulty field is UNKNOWN); the illegal target is the settlement owner,
/// the crime fallout is the client's (as the illegal ship families); merc coins as 80009.</para>
/// </summary>
internal sealed class NativeOnFootAssassinationVariantFamily(NativeOnFootAssassinationVariant variant):NativeOnFootAssassinationFamily
{
    private bool Illegal=>variant is NativeOnFootAssassinationVariant.Illegal or NativeOnFootAssassinationVariant.IllegalCovert or NativeOnFootAssassinationVariant.IllegalNcd
        or NativeOnFootAssassinationVariant.IllegalHard;
    private bool Covert=>variant is NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.IllegalCovert;
    private string Suffix=>variant switch
    {
        NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.IllegalCovert=>"_Covert",NativeOnFootAssassinationVariant.Hard or NativeOnFootAssassinationVariant.IllegalHard=>"_Hard",
        NativeOnFootAssassinationVariant.IllegalNcd=>"_NCD",_=>"",
    };
    private string Stem=>"Assassination"+(Illegal?"Illegal":"");
    protected override NativeOnFootSettlementRule TargetRule=>Illegal?NativeOnFootSettlementRule.IllegalTarget:NativeOnFootSettlementRule.LegalTarget;
    /// <summary>The legal variants keep 80009's mandatory rule (EVIDENCE: its _Covert and _Hard offers are among the 34 of 34 Anarchy-owned targets; their
    /// kills at the target are authorised); the illegal ones follow the opt-in as before (their kills are illegal work, not authorised ones).</summary>
    protected override bool MandatoryTargetRule=>!Illegal;
    public override string Key=>"OnFoot"+Stem+variant switch{NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.IllegalCovert=>"Covert",
        NativeOnFootAssassinationVariant.Hard or NativeOnFootAssassinationVariant.IllegalHard=>"Hard",NativeOnFootAssassinationVariant.IllegalNcd=>"NCD",_=>""};
    public override string Template=>$"Mission_OnFoot_{Stem}{Suffix}_MB";
    public override ulong TemplateId=>variant switch
    {
        NativeOnFootAssassinationVariant.Covert=>80014,NativeOnFootAssassinationVariant.Hard=>80015,NativeOnFootAssassinationVariant.Illegal=>80010,
        NativeOnFootAssassinationVariant.IllegalCovert=>80011,NativeOnFootAssassinationVariant.IllegalNcd=>80013,_=>80012,
    };
    public override uint Category=>Illegal?59u:41u;
    public override string ShortName=>$"OF_MB_{Stem}{(Covert?"_C":Suffix)}";
    protected override string MissionType=>$"MissionType_{Stem}{Suffix}";
    public override string? InferredFrom=>"OnFootAssassination";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>variant switch{NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.Hard=>1.98,NativeOnFootAssassinationVariant.IllegalHard=>4.62,_=>3.30};
    protected override (string Name,int Rank) RequiredRank=>variant switch
        {NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.Hard=>("Soldier",3),NativeOnFootAssassinationVariant.IllegalHard=>("Warrior",5),_=>("Gunslinger",4)};
    protected override (int Low,int High) RewardRange=>variant switch
    {
        NativeOnFootAssassinationVariant.Covert=>(219_000,472_000),NativeOnFootAssassinationVariant.Hard=>(139_000,316_000),NativeOnFootAssassinationVariant.Illegal=>(233_000,366_000),
        NativeOnFootAssassinationVariant.IllegalCovert=>(307_000,459_000),NativeOnFootAssassinationVariant.IllegalNcd=>(314_000,507_000),_=>(201_000,435_000),
    };
    protected override double MicroresourceShare=>100_000;
    private string Help=>Illegal?"Mission_OnFootHelp_AssassinationIllegal":"Mission_OnFootHelp_Assassination";
    protected override Token[] OfferLayout=>Covert
        ?[
            T(Kind.Options),T(Kind.Market81),T(Kind.Target75),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
            T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Tip,"Mission_OnFootTip_CombatAnalyser"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateAI"),T(Kind.Help,Help),T(Kind.Marker),
            T(Kind.TargetFaction),
        ]
        :[
            T(Kind.Options),T(Kind.Market81),T(Kind.Target75),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
            T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_HostileShips_Warning"),T(Kind.Tip,"Mission_OnFootTip_CombatAnalyser"),
            T(Kind.Tip,"Mission_OnFootTip_TerminalLocateAI"),T(Kind.Help,Help),T(Kind.Marker),T(Kind.TargetFaction),
        ];
    protected override string[] VariableKeys=>variant switch
    {
        NativeOnFootAssassinationVariant.Covert or NativeOnFootAssassinationVariant.IllegalCovert=>
            ["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName","DestinationSystemName","pilotName1"],
        NativeOnFootAssassinationVariant.IllegalNcd=>["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName",
            "DestinationSystemName","pilotName1","pilotName2","PrimaryMissionType","minorFaction"],
        _=>["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName","DestinationSystemName","pilotName1",
            "pilotName2","minorFaction","PrimaryMissionType"],
    };
}

/// <summary>
/// Mission_OnFoot_MassacreIllegal_MB (80056, category 61, "OF_MB_MassacreIllegal"): kill a number of a faction's people at its settlements, the illegal
/// variant of 80055. INFERRED from 80055 (accepted run to the hand-in).
/// <para>EVIDENCE (one official accept and abandon, 2026-10-31, and 5 offers): category 61 (not 80055's 43), SD8 MissionType_MassacreIllegal, the accept
/// state 3 [panel t0, Timeout t1, PlayerKillsFactionShip t2] and the abandon 3 t0 → 4 → close (as 80055); the kill objective names the offer's own target
/// tag (the accepted offer: Industrial); target tags GuardHumanoid, CitizenHumanoid, Scientist, Industrial; kills 4..11; option 1 312080..323108;
/// reputation 2.64; Gunslinger 4; the record order (target type, kills, TIME_LEFT, rank, Illegal and Fine warnings, help MassacreIllegal, target faction,
/// system, £, marker); kill log texts Mission_OnFoot_MassacreIllegal_KillTitle/_KillNotification exist in the client.</para>
/// <para>INFERRED: the objective indices, kill counting, deliver and hand-in of 80055. LIVE CHECK: whether the client reports kills of the non-AIHumanoid
/// tags. POLICY: the tag is drawn among the captured four; the target is the controlling faction of a free settlement.</para>
/// </summary>
internal sealed class NativeOnFootMassacreIllegalFamily:NativeOnFootMassacreFamily
{
    internal static readonly string[] IllegalTags=["GuardHumanoid","CitizenHumanoid","Scientist","Industrial"];
    public override string Key=>"OnFootMassacreIllegal";
    public override string Template=>"Mission_OnFoot_MassacreIllegal_MB";
    public override ulong TemplateId=>80056;
    public override uint Category=>61;
    public override string ShortName=>"OF_MB_MassacreIllegal";
    protected override string Type=>"MissionType_MassacreIllegal";
    public override string? InferredFrom=>"OnFootMassacre";
    /// <summary>POLICY (owner rule 2026-11-10): illegal work against the settlement's owner (NativeSettlementKillAuthority.Illegal).</summary>
    public override NativeSettlementKillAuthority SettlementKills=>NativeSettlementKillAuthority.Illegal;
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    public override bool EngineerInvite=>false;
    protected override string Tag(NativeMissionOffer offer)=>offer.TargetTag.Length>0?offer.TargetTag:IllegalTags[0];
    protected override (int Low,int High) KillRange=>(4,11);
    protected override (int Low,int High) RewardRange=>(312_000,323_000);
    protected override string[] Tags=>IllegalTags;
    protected override double Share=>100_000;
    protected override (string Title,string Notification) KillTexts=>("Mission_OnFoot_MassacreIllegal_KillTitle","Mission_OnFoot_MassacreIllegal_KillNotification");
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..OptionParams(offer),Target(offer),new("$MissionUtil_Contract_Kills_Required;",offer.KillCount.ToString(System.Globalization.CultureInfo.InvariantCulture),4,1),
        TimeLeft(offer.Expiry),Rank,new("","Mission_Illegal_Warning",41,0),new("","Mission_Fine_Warning",41,0),new("","Mission_OnFootHelp_MassacreIllegal",83,0),
        new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;",offer.DestinationFactionName,1,1),
        new("$MISSIONUTIL_CONTRACT_GOTO_SYSTEM;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
        new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(System.Globalization.CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),Marker,
    ];
}

/// <summary>
/// Mission_OnFoot_Onslaught_MB (80059, category 44, "OF_MB_Onslaught", "OnFootOnslaught") and Mission_OnFoot_OnslaughtIllegal_MB (80060, category 62,
/// "OF_MB_OnslaughtIllegal", "OnFootOnslaughtIllegal"): "eliminate the faction members occupying the settlement", then leave it and hand in at the giver.
/// <para>EVIDENCE (one official 80059 run 2026-11-10, accept to the hand-in, with its RPC84/86/87 and the RPC90 maps of the ship, on-foot and giver-station
/// listeners): accept → 6 [panel#8 Travel t0, Timeout#18 t1 (mission expiry); on the ship listener only Timeout#11 t3 at time 0, kind 0] → 0 [panel#4 Travel,
/// Timeout#18, in the target system ProgressOnDistanceFromSettlement#12 t2 2500 m closer] → 4 [panel#2 Find, Timeout#18, RequestEncounter#15 t2 "ME_Onslaught"
/// (the settlement, two MissionTypeStringFamily overrides and the activeMissionWrinkle "none" override, CRLF and tab; fired with Choice 1 on the ship and the
/// on-foot listener, the state stays), PlayerDies#10 t3, ProgressOnEventRecieved#13 t4 "MassacreComplete&amp;id", PlayerCommittedCrime#25 t5 (no factions,
/// kinds [26, 0, 0], u32 max)] → (t4: the client cleared the settlement; no RPC per kill) 11 [panel#3 Deliver (expiry + 1 day, field 9 0, field 14 1),
/// Timeout#21 t1 (expiry + 1 day), PlayerDies#10 t2, ProgressOnDistanceFromSettlement#14 t3 3000 m farther, on the ship only Timeout#11 t5 at 0 (fired at the
/// embark, the state stays), PlayerCommittedCrime#25 t6] → (t3, left the settlement) 3 [panel#3 Deliver, Timeout#21, SendMissionObjectiveCompleteEvent#17
/// t3 "PlayerLeavesSettlement"; the giver station VisitStation#19 t2 (kind 2, options, rank, TIME_LEFT of the mission expiry)]. Every RPC86 h148 0, b168 1.
/// The hand-in (RewardChoice 2, the microresource option): RPC87 h148 2, u70 1, b168 1, the giver alone (u8 1, effect type 1), S50 the item. The panels
/// list the target system (field 6); the record order of the travel panel in state 0 differs from states 6 and 4 (rank before the target faction, the
/// marker last).</para>
/// <para>EVIDENCE (offers, 2026-11-05 and 2026-11-10): the record order, the variables with factionToKill, help Onslaught and the HostileShips warning
/// (illegal: also the Illegal warning and Mission_MassacreNoAuth_Tip); 80059 Soldier 3 / 1.98 with option 1 194139..207335 and one Gunslinger 4 / 3.30
/// offer (option 1 about 288k, option 3 = option 1 − 100000 × (boost − 3.30)); option 2 EpoxyAdhesive 12, RecyclingLogs 24, WeaponTestData 15 (shares 100k,
/// 130k, 160k = 10000 + qty × unit); 80060 Gunslinger 4 / 3.30 (5 of 6), option 1 280799..390681. Targets: 80059 9 of 9 settlements Anarchy-owned, 80060
/// 0 of 13 (NativeOnFootSettlementRules); the crimes at the Anarchy-owned target carried no recordFactionId and got the empty reply.</para>
/// <para>INFERRED: the 6 → 0 step (its RPC85 fell between the two captures; the ship-only Timeout#11 at 0 fires on boarding, as 80009's Timeout#14);
/// PlayerDies fails through the shared chain (states 1/2, the unused indices 5 and 6, as 80009); the RequestEncounter u64 tail 0 (POLICY, the official value
/// looked like a pointer, as 80009); 80060 is 80059's graph, panels and results with its own offers (no accepted run).</para>
/// <para>POLICY: the target rule is mandatory for both (<see cref="NativeOnFootSettlementFamily"/>: legal = an Anarchy-owned settlement, illegal = a lawful
/// one), whatever the opt-in and the test mode; their kills of the target faction at the target are authorised or illegal work
/// (<see cref="NativeSettlementKillAuthority"/>); 80059's Gunslinger tier on one offer in four, option 1 283000..293000 around the one sample, option 3 boosted
/// so that it keeps the sample's 11255 credits; merc coins once, as 80009. A mission accepted under the former kill-counter table (KillCount above 0) is
/// <see cref="Retired"/> in that table's hunt states 4, 5 and 6 (its keys would be misread: the old 4/t3 kill is the new PlayerDies); in 0 and 3 both tables
/// agree and it carries on. Kept on board pass 9 and in the OnFootAnalogy group (<see cref="InferredFrom"/>: the replay corpus has no run of it yet), so its
/// opt-in is unchanged.</para>
/// </summary>
internal class NativeOnFootOnslaughtFamily(bool illegal):NativeOnFootSettlementFamily
{
    protected override NativeOnFootSettlementRule TargetRule=>illegal?NativeOnFootSettlementRule.IllegalTarget:NativeOnFootSettlementRule.LegalTarget;
    protected override bool MandatoryTargetRule=>true;
    internal const uint Briefing=6,Travel=0,Clear=4,Leave=11,Deliver=3;
    /// <summary>The former kill-counter table's hunt states (hunt 4, killed 5, cleared 6), whose keys the captured table would misread.</summary>
    internal static bool FormerHunt(uint state)=>state is 4 or 5 or 6;
    internal const string EncounterName="ME_Onslaught",ClearedEvent="MassacreComplete";
    public override IReadOnlyList<string> Encounters=>[EncounterName];
    /// <summary>EVIDENCE: the three encounter override documents, CRLF line ends and tab indents.</summary>
    internal static string TypeOverride(string missionType)=>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<StringNameOveride>\r\n\t<label>MissionTypeStringFamily</label>\r\n\t<data>{missionType}</data>\r\n</StringNameOveride>\r\n";
    internal const string WrinkleOverride="<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<dynamicOverride>\r\n\t<label>activeMissionWrinkle</label>\r\n\t<data>none</data>\r\n</dynamicOverride>\r\n";
    /// <summary>The 80059 tiers: (rank, effect, option 1 range). EVIDENCE Soldier (3 of 4 offers on 2026-11-10, all earlier ones), Gunslinger (1 of 4).</summary>
    internal const double SoldierEffect=1.98,GunslingerEffect=3.30;
    internal static readonly (int Low,int High) GunslingerRange=(283_000,293_000);
    /// <summary>POLICY: the Gunslinger option 3 keeps the sample's credits (the boost then follows the captured 100000 credits per point).</summary>
    internal const double GunslingerOptionThree=11_255;
    protected override uint AcceptState=>Briefing;
    public override string Key=>illegal?"OnFootOnslaughtIllegal":"OnFootOnslaught";
    public override string Template=>illegal?"Mission_OnFoot_OnslaughtIllegal_MB":"Mission_OnFoot_Onslaught_MB";
    public override ulong TemplateId=>illegal?80060UL:80059UL;
    public override uint Category=>illegal?62u:44u;
    public override string ShortName=>illegal?"OF_MB_OnslaughtIllegal":"OF_MB_Onslaught";
    protected override string MissionType=>illegal?"MissionType_OnslaughtIllegal":"MissionType_Onslaught";
    public override string? InferredFrom=>illegal?"OnFootOnslaught":"OnFootAssassination";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>illegal?GunslingerEffect:SoldierEffect;
    protected override (string Name,int Rank) RequiredRank=>illegal?("Gunslinger",4):("Soldier",3);
    protected override (string Name,int Rank) RequiredRankOf(NativeMissionOffer offer)=>
        illegal||offer.Options.Count>0&&offer.Options[0].Reputation>=GunslingerEffect-0.001?("Gunslinger",4):("Soldier",3);
    protected override (int Low,int High) RewardRange=>illegal?(280_000,391_000):(194_000,208_000);
    protected override double MicroresourceShare=>100_000;
    protected override long OfferSeconds=>29_400;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,8,0,Panel,Abandon,Briefing),new(Ship,18,1,Timeout,Expire,Briefing,Failed),new(Ship,11,3,Timeout,Progress,Briefing,Travel),
        new(Ship,4,0,Panel,Abandon,Travel),new(Ship,18,1,Timeout,Expire,Travel,Failed),new(Ship,12,2,Distance,Progress,Travel,Clear),
        new(Ship,2,0,Panel,Abandon,Clear),new(Ship,18,1,Timeout,Expire,Clear,Failed),new(Ship,15,2,Encounter,Progress,Clear),new(Ship,10,3,Dies,Expire,Clear,Failed),
        new(Ship,13,4,Event,Progress,Clear,Leave),new(Ship,25,5,Crime,Progress,Clear),
        new(Ship,3,0,Panel,Abandon,Leave),new(Ship,21,1,Timeout,Expire,Leave,Failed),new(Ship,10,2,Dies,Expire,Leave,Failed),new(Ship,14,3,Distance,Progress,Leave,Deliver),
        new(Ship,11,5,Timeout,Progress,Leave),new(Ship,25,6,Crime,Progress,Leave),
        new(Ship,3,0,Panel,Abandon,Deliver),new(Ship,21,1,Timeout,Expire,Deliver,Failed),new(GiverStation,19,2,Visit,TurnIn,Deliver),new(Ship,17,3,Complete,Progress,Deliver),
        ..FailureChain(5,6),
    ];
    protected override Token[] OfferLayout=>illegal
        ?[
            T(Kind.Options),T(Kind.Market81),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
            T(Kind.TargetFaction),T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_HostileShips_Warning"),T(Kind.Tip,"Mission_MassacreNoAuth_Tip"),
            T(Kind.Help,"Mission_OnFootHelp_OnslaughtIllegal"),T(Kind.Marker),
        ]
        :[
            T(Kind.Options),T(Kind.Market81),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
            T(Kind.TargetFaction),T(Kind.Help,"Mission_OnFootHelp_Onslaught"),T(Kind.Warning,"Mission_HostileShips_Warning"),T(Kind.Marker),
        ];
    /// <summary>EVIDENCE: the panel of states 6 and 4 (… TIME_LEFT, target faction, rank, marker, ASSOCIATE_ALT).</summary>
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.TargetFaction),T(Kind.Rank),
        T(Kind.Marker),T(Kind.AssociateAlt),
    ];
    /// <summary>EVIDENCE: the travel panel of state 0 (… TIME_LEFT, rank, target faction, ASSOCIATE_ALT, marker).</summary>
    internal static readonly Token[] TravelLayout=
    [
        T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.TargetFaction),
        T(Kind.AssociateAlt),T(Kind.Marker),
    ];
    protected override Token[] PanelLayoutOf(uint state)=>state==Travel?TravelLayout:PanelLayout;
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName",
        "DestinationSystemName","factionToKill","minorFaction","pilotName2","PrimaryMissionType"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch{Clear=>("Find",false,2),Leave or Deliver=>("Deliver",true,0),_=>("Travel",false,2)};
    protected override bool Delivering(uint state)=>state is Leave or Deliver;
    protected override bool ShipOnly(NativeMissionObjectiveSpec spec)=>spec is {Class:Timeout,Index:11};
    protected override IEnumerable<EdServerMissionParam> VisitTail(NativeMissionOffer offer)=>[TimeLeft(offer.Expiry)];
    /// <summary>POLICY: 80059's Gunslinger tier (<see cref="GunslingerRange"/>) on one offer in four; 80060 keeps its one tier.</summary>
    protected override void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw)
    {
        if(illegal||draw(4)!=0)return;
        var reward=GunslingerRange.Low+draw((uint)(GunslingerRange.High-GunslingerRange.Low+1));
        var boosted=Math.Round(GunslingerEffect+(reward-GunslingerOptionThree)/100_000,6);
        offer.BaseReward=reward;
        offer.Options=
        [
            new(){Credits=reward,Reputation=GunslingerEffect,Influence=GunslingerEffect,Boost=0},
            new(){Credits=reward-MicroresourceShare,Reputation=GunslingerEffect,Influence=GunslingerEffect,Boost=0},
            new(){Credits=Math.Max(MinorCredits,Math.Round(reward-100_000*(boosted-GunslingerEffect),2)),Reputation=boosted,Influence=GunslingerEffect,Boost=1},
        ];
    }
    public override bool TurnInReady(NativeMission mission)=>mission.State==Deliver;
    /// <summary>An offer the former table placed (its hidden kill count set) is accepted under this one: the count is cleared, so the new mission is never
    /// taken for a former one.</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        mission.Offer.KillCount=0;
        return base.Accepting(account,ledger,mission,accept,now);
    }
    public override bool Retired(NativeMission mission)=>mission.Offer.KillCount>0&&FormerHunt(mission.State);
    public override bool PenaltyApplied(NativeMission mission)=>base.PenaltyApplied(mission)||Retired(mission);
    /// <summary>A former kill-counter mission that steps under this table (travel 0 → 4, the deliver state's complete event) is this table's from then on.</summary>
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        // Both counters go together: the ledger refuses Kills>KillCount on load, so leaving Kills behind would make the save unreadable
        // (Fable audit 2026-11-12: a former mission at Kills=KillCount stepping under this table).
        mission.Offer.KillCount=0;mission.Kills=0;
        base.Progressed(mission,spec,now,listener,context);
    }
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            Timeout when spec.Index==11=>EdServerMissionObjectiveCodec.WriteTimeout(0,0),
            Distance=>DistancePayload(offer,spec.State==Leave?LeaveMetres:ApproachMetres,spec.State==Leave),
            Event=>EventPayload(mission,ClearedEvent),
            Encounter=>EncounterPayload(offer,EncounterName,[TypeOverride(MissionType),TypeOverride(MissionType),WrinkleOverride],0),
            // EVIDENCE: no factions, no ids, bool 0, crime kinds [26, 0, 0], none, u32 max, bools 0/0.
            Crime=>new EdServerMissionBitWriter().Count(0).Count(0).Bool(false).Count(3).U8(26).U8(0).U8(0).Count(0).U32(uint.MaxValue).Bool(false).Bool(false).ToBitField(),
            Complete when spec.State==Deliver=>CompletePayload("PlayerLeavesSettlement"),
            _=>null,
        };
    }
    /// <summary>POLICY (ground combat is mercenary work, as 80009): the pirate-mission coins by the offer's combat rank, once.</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>policy.PirateMission(mission.Offer.CombatRank);
}

/// <summary>
/// The kill-counter onslaught (the former INFERRED 80059 graph, kept for 80061 <see cref="NativeOnFootOnslaughtOfflineFamily"/>): the settlement families'
/// offer and travel/approach with the 80055 kill counting at the settlement.
/// <para>POLICY: "cleared" = a hidden kill count of the target faction's people (6..15, AIHumanoid as 80055) after the approach; the kill log uses the
/// 80055 texts; states travel 0 → hunt 4 (kill → 5 → back, the reaching kill → 6) → deliver 3 (expiry plus one day, as 80055) → hand-in at the giver; a
/// death fails through the shared chain (1/2); objective indices chosen without clashes.</para>
/// </summary>
internal abstract class NativeOnFootOnslaughtCounterFamily:NativeOnFootSettlementFamily
{
    internal const uint Travel=0,Hunt=4,Killed=5,Cleared=6,Deliver=3;
    internal const string Kill=NativeOnFootMassacreFamily.Kill;
    /// <summary>The kill objective's transition in the hunt state (for the late-kill rule).</summary>
    internal const uint KillTransition=3;
    protected override uint AcceptState=>Travel;
    public override uint Category=>44;
    protected override string MissionType=>"MissionType_Onslaught";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double MicroresourceShare=>100_000;
    protected override long OfferSeconds=>29_400;
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives{get;}=
    [
        new(Ship,1,0,Panel,Abandon,Travel),new(Ship,2,1,Timeout,Expire,Travel,Failed),new(Ship,3,2,Distance,Progress,Travel,Hunt),
        new(Ship,4,0,Panel,Abandon,Hunt),new(Ship,2,1,Timeout,Expire,Hunt,Failed),new(Ship,5,2,Dies,Expire,Hunt,Failed),new(Ship,6,KillTransition,Kill,Progress,Hunt),
        new(Ship,7,0,Trigger,Progress,Killed),new(Ship,0,1,InstantProgress,Progress,Killed),
        new(Ship,8,0,Panel,Abandon,Cleared),new(Ship,7,1,Trigger,Progress,Cleared),new(Ship,0,2,InstantProgress,Progress,Cleared),
        new(Ship,8,0,Panel,Abandon,Deliver),new(Ship,9,1,Timeout,Expire,Deliver,Failed),new(GiverStation,10,2,Visit,TurnIn,Deliver),
        ..FailureChain(11,12),
    ];
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","destinationSettlementName","destinationSettlementSystemName",
        "DestinationSystemName","factionToKill","minorFaction","pilotName2","PrimaryMissionType"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch{Hunt or Killed=>("Find",false,2),Cleared or Deliver=>("Deliver",true,0),_=>("Travel",false,2)};
    protected override bool Delivering(uint state)=>state is Cleared or Deliver;
    /// <summary>The kill objective's faction tag (80055's AIHumanoid; the offline-settlement variant names the scavengers).</summary>
    protected virtual string KillTag=>NativeOnFootMassacreFamily.TargetTag;
    /// <summary>No crime objective in this inferred table: the fight is the hunt (4) and the kill step (5).</summary>
    protected override bool ListensForCrimes(uint state)=>state is Hunt or Killed;
    /// <summary>POLICY: the hidden kill count (80055's 6..15) and its tag.</summary>
    protected override void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw)
    {
        offer.KillCount=6+(int)draw(10);offer.TargetTag=KillTag;
    }
    public override bool TurnInReady(NativeMission mission)=>mission.State==Deliver&&mission.Kills>=mission.Offer.KillCount;
    /// <summary>As 80055: a kill on the hunt key while the reply that left it is in flight still counts; the late returns change nothing.</summary>
    public override bool AcceptsEarlierKey(NativeMission mission,uint keyState,uint transition)=>(keyState,transition) switch
    {
        (Hunt,KillTransition)=>mission.State is Killed or Cleared or Deliver,(Killed,1)=>mission.State is Hunt or Cleared or Deliver,(Cleared,2)=>mission.State==Deliver,_=>false,
    };
    public override void Progressed(NativeMission mission,NativeMissionObjectiveSpec spec,long now,string listener,IReadOnlyList<EdServerMissionContextEntry> context)
    {
        switch(spec)
        {
            case {Class:Kill}:
                if(mission.State is not(Hunt or Killed))return;
                mission.Kills=Math.Min(mission.Offer.KillCount,mission.Kills+1);
                mission.State=mission.Kills>=mission.Offer.KillCount?Cleared:Killed;
                return;
            case {Class:InstantProgress,State:Killed}:if(mission.State==Killed)mission.State=Hunt;return;
            case {Class:InstantProgress,State:Cleared}:if(mission.State==Cleared)mission.State=Deliver;return;
            case {Class:Trigger}:return;
            default:if(spec.State==mission.State&&spec.Next is {} next)mission.State=next;return;
        }
    }
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            Distance=>DistancePayload(offer,ApproachMetres,false),
            Kill=>new EdServerMissionBitWriter().U64(offer.DestinationFaction).Text(KillTag).U64(offer.GiverFaction).Count(0).ToBitField(),
            Trigger=>new EdServerMissionBitWriter().U32(4).Text("Mission_OnFoot_Massacre_KillTitle").Text("Mission_OnFoot_Massacre_KillNotification").Text("").ToBitField(),
            _=>null,
        };
    }
    /// <summary>POLICY (ground combat is mercenary work, as 80055): the pirate-mission coins once per ten kills.</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>policy.PirateMission(mission.Offer.CombatRank)*Math.Max(1,mission.Offer.KillCount/10);
}

/// <summary>
/// Mission_OnFoot_Onslaught_Offline_MB (80061, category 44, "OF_MB_Onslaught_Offline", "OnFootOnslaughtOffline"): "exterminate scavengers at" a settlement
/// that is offline (powered down). INFERRED from the former 80059 inference (the kill counter, <see cref="NativeOnFootOnslaughtCounterFamily"/>): the
/// settlement offer, the travel and 2.5 km approach, the hidden kill count, the deliver stage and the hand-in at the giver. The captured 80059 run
/// (2026-11-10) is a clearance event, not a kill count; whether 80061 follows it is UNKNOWN (no accepted run), so the counter stays here.
/// <para>EVIDENCE (four terminal offers, private captures 2026-11-05 and 2026-11-08, decoded with the production codec): the template id, category, short name,
/// SD8 MissionType_Onslaught, the record order (options, 81, TIME_LEFT, the settlement records 39/85/39/22/23/30, the soldier rank, help Onslaught, marker; no
/// target-faction record and no warning), the variables (the travel ones and factionToKill, the settlement's owner faction: the pack's owner of the
/// 2026-11-08 settlement too),
/// option 1 178124 (Rookie 2 / 1.98) and 255308 (Soldier 3 / 3.30), 381919 and 390338 (Gunslinger 4 / 4.62), option 2 IonisedGas x7, RadioactivityData x10,
/// BallisticsData x15, MedicalRecords x9, q38 28946..29627 s. The client localisation holds the name, description and the Travel, Find, Deliver and Failed
/// panel descriptions (EN and RU).</para>
/// <para>EVIDENCE (the two Gunslinger offers): option 3 boosted reputation 7.96 / 7.46 with credits 47800 / 106537 = option 1 − 100000 × (boost − nominal).</para>
/// <para>POLICY: Gunslinger 4 / 4.62 (the most frequent of the captured tiers: two of the four offers), option 1 drawn in 381000..391000 around those two, option 2
/// from the table IonisedGas x7, BallisticsData x15 or MedicalRecords x9 (RadioactivityData has no catalogue id; the share is the table's: the two offers pay 160000
/// and 145000), option 3 boosted so that (boost − nominal) is 0.82 of (option 1 − 10000) / 100000 (the two offers: 0.90 and 0.75, midpoint); the panels drop the target
/// faction record the offer lacks. LIVE CHECK: the kill objective names the settlement owner with the client's scavenger faction tag "Scavenger"
/// (MissionUtil_FactionTag_Scavenger): the scavengers' own faction id is UNKNOWN, so whether the client reports their kills on this key is untested.</para>
/// <para>REC (Economy.SettlementStates, audit F-08): the target is a settlement its document serves Offline or Offline_Damaged_Human; none in range: no offer.
/// PROVEN (client Lua, Generate_Encounters): such a settlement has no staff, only scavengers (team Scavengers, criminality CriminalHere, tag Scavenger),
/// whose kills are no crime by the client's own rules. So the job holds no kill authority (audit F-09): a lawful person killed there is a crime as anywhere.</para>
/// </summary>
internal sealed class NativeOnFootOnslaughtOfflineFamily:NativeOnFootOnslaughtCounterFamily
{
    /// <summary>No rule: its offers show no reliable limit (four offers, three governments).</summary>
    protected override NativeOnFootSettlementRule TargetRule=>NativeOnFootSettlementRule.Any;
    /// <summary>No authority (F-09): the scavengers are criminals, nobody else's kill is legal work.</summary>
    public override NativeSettlementKillAuthority SettlementKills=>NativeSettlementKillAuthority.None;
    internal override bool TargetsOfflineSettlement=>true;
    internal const string ScavengerTag="Scavenger";
    public override string Key=>"OnFootOnslaughtOffline";
    public override string Template=>"Mission_OnFoot_Onslaught_Offline_MB";
    public override ulong TemplateId=>80061;
    public override string ShortName=>"OF_MB_Onslaught_Offline";
    public override string? InferredFrom=>"OnFootOnslaught";
    protected override double Effect=>4.62;
    protected override (string Name,int Rank) RequiredRank=>("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>(381_000,391_000);
    protected override double MicroresourceShare=>150_000;
    protected override long OfferSeconds=>29_100;
    protected override string KillTag=>ScavengerTag;
    protected override void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw)
    {
        base.Generated(offer,context,draw);
        // EVIDENCE: option 3 trades credits for reputation at 100000 per point; POLICY: the midpoint share of the two Gunslinger offers.
        var boosted=Math.Round(Effect+0.82*(offer.Options[0].Credits-10_000)/100_000,6);
        offer.Options[2].Reputation=boosted;offer.Options[2].Credits=Math.Max(MinorCredits,Math.Round(offer.Options[0].Credits-100_000*(boosted-Effect)));
    }
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
        T(Kind.Help,"Mission_OnFootHelp_Onslaught"),T(Kind.Marker),
    ];
    protected override Token[] PanelLayout{get;}=
    [
        T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),
    ];
    protected override string[] VariableKeys{get;}=["startStationName","startSystemName","startStationSystemName","destinationSettlementName",
        "destinationSettlementSystemName","DestinationSystemName","factionToKill"];
}

/// <summary>
/// Mission_OnFoot_Heist_MB (80041, "OF_MB_Heist", "OnFootHeistOvert") and Mission_OnFoot_Heist_NCD_MB (80043, "OF_MB_Heist_NCD", "OnFootHeistNCD"), category 68.
/// INFERRED from the covert heist 80042. EVIDENCE (offers): the 80042 record order and variables, Gunslinger 4 / 4.62 and 144470..305444 (plain, 7 of 9),
/// Soldier 3 / 3.30 and 189937..203725 (NCD, 5 of 5). POLICY: no detection-failure objective (not covert); the covert item encounter
/// "ME_SpawnHeistItem_Covert" is reused (the plain one's name is UNKNOWN and absent from the client data; the reused one is known to place the item); the
/// NCD rule is not enforced (as the NCD assassination); the item is the most frequent one offered.
/// </summary>
internal sealed class NativeOnFootHeistVariantFamily(bool ncd):NativeOnFootHeistFamily
{
    public override string Key=>ncd?"OnFootHeistNCD":"OnFootHeistOvert";
    public override string Template=>ncd?"Mission_OnFoot_Heist_NCD_MB":"Mission_OnFoot_Heist_MB";
    public override ulong TemplateId=>ncd?80043UL:80041UL;
    public override string ShortName=>ncd?"OF_MB_Heist_NCD":"OF_MB_Heist";
    protected override string MissionType=>ncd?"MissionType_Heist_NCD":"MissionType_Heist";
    public override string? InferredFrom=>"OnFootHeist";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>ncd?3.30:4.62;
    protected override (string Name,int Rank) RequiredRank=>ncd?("Soldier",3):("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>ncd?(189_000,204_000):(144_000,306_000);
    protected override (string Symbol,string Kind)? Item=>ncd?("InsightDataBank","GOODS"):("PersonalDocuments","GOODS");
    /// <summary>PROVEN (client data, the official scripts exist and differ): the plain job requests ME_SpawnHeistItem, the NCD job ME_SpawnHeistItem_NCD
    /// (its only failure is a bystander killed: the script sends HeistFailed, so the NCD graph keeps the covert one's HeistFailed listener).</summary>
    protected override (string Name,string Label) EncounterKind=>(ncd?"ME_SpawnHeistItem_NCD":"ME_SpawnHeistItem","heist");
    protected override Graph Shape=>ncd?base.Shape:base.Shape with{FailEvent=null};
}

/// <summary>
/// Mission_OnFoot_Hack_Download_MB (80031, "OF_MB_Hack_Download", "OnFootHackDownloadOvert") and Mission_OnFoot_Hack_Download_Offline_MB (80033,
/// "OF_MB_Hack_Download_Offline", "OnFootHackDownloadOffline"), category 67, SD8 MissionType_Hack_Download (both). INFERRED from the covert download 80032.
/// EVIDENCE (offers): the plain record order is 80032's; the offline one adds the Scavengers warning and the required objects (86 "+ 2:Humanoid_RepairTool+
/// 3:LargeCapacityPowerRegulator") and names no target faction; Gunslinger 4 / 3.30 and 143616..305083 (plain), Soldier 3 / 3.30 and 285173..301015 (offline).
/// POLICY: no detection-failure objective. REC (Economy.SettlementStates): the offline job targets only a settlement its document serves Offline or
/// Offline_Damaged_Human (none in range: no offer); its encounter ME_SpawnHackData_Offline (ItemEncounterScript) asks for the reactor reboot first.
/// </summary>
internal sealed class NativeOnFootHackDownloadVariantFamily(bool offline):NativeOnFootHackDownloadFamily
{
    internal override bool TargetsOfflineSettlement=>offline;
    public override string Key=>offline?"OnFootHackDownloadOffline":"OnFootHackDownloadOvert";
    public override string Template=>offline?"Mission_OnFoot_Hack_Download_Offline_MB":"Mission_OnFoot_Hack_Download_MB";
    public override ulong TemplateId=>offline?80033UL:80031UL;
    public override string ShortName=>offline?"OF_MB_Hack_Download_Offline":"OF_MB_Hack_Download";
    protected override string MissionType=>"MissionType_Hack_Download";
    public override string? InferredFrom=>"OnFootHackDownload";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override (string Name,int Rank) RequiredRank=>offline?("Soldier",3):("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>offline?(285_000,302_000):(143_000,306_000);
    protected override (string Symbol,string Kind)? Item=>offline?("EmploymentHistory","DATA"):("MedicalRecords","DATA");
    /// <summary>PROVEN (client data): the plain job requests ME_SpawnHackData, the offline one ME_SpawnHackData_Offline (served: ItemEncounterScript, with
    /// its reactor reboot objective).</summary>
    protected override (string Name,string Label) EncounterKind=>(offline?"ME_SpawnHackData_Offline":"ME_SpawnHackData","data");
    protected override Graph Shape=>base.Shape with{FailEvent=null};
    protected override Token[] OfferLayout=>offline
        ?[
            T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Time),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),
            T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Warning,"Mission_Illegal_Warning"),
            T(Kind.Warning,"Mission_OnFootTip_LocalAlarmAction"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Warning,"Mission_OnFootTip_Scavengers"),
            T(Kind.Help,"Mission_OnFootHelp_HackDownload"),T(Kind.Marker),T(Kind.Object86,"+ 2:Humanoid_RepairTool+ 3:LargeCapacityPowerRegulator"),
        ]
        :base.OfferLayout;
    protected override Token[] PanelLayout=>offline
        ?[T(Kind.Options),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),T(Kind.AssociateAlt)]
        :base.PanelLayout;
}

/// <summary>
/// Mission_OnFoot_Hack_Upload_MB (80034, category 63, "OF_MB_Hack_Upload", "OnFootHackUploadOvert"): INFERRED from the covert upload 80035 (the covert one
/// never fails on detection here either, so only the identity, rank and reward differ). EVIDENCE (offers): 80035's record order and variables, Gunslinger 4 /
/// 3.30 (4 of 8), option 1 137686..300114; the item Spyware (7 of 8) or Virus (1 of 8). POLICY: the Virus, whose ship-locker id and value the 80035 accept
/// captured (Spyware's are not).
/// </summary>
internal sealed class NativeOnFootHackUploadOvertFamily:NativeOnFootHackUploadFamily
{
    public override string Key=>"OnFootHackUploadOvert";
    public override string Template=>"Mission_OnFoot_Hack_Upload_MB";
    public override ulong TemplateId=>80034;
    public override string ShortName=>"OF_MB_Hack_Upload";
    protected override string MissionType=>"MissionType_Hack_Upload";
    /// <summary>PROVEN (client script ME_HackUpload): the overt upload's encounter, the covert one without the alarm objective.</summary>
    protected override (string Name,string Label) EncounterKind=>("ME_HackUpload","data");
    public override string? InferredFrom=>"OnFootHackUpload";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>(137_000,301_000);
}

/// <summary>
/// Mission_OnFoot_Sabotage_Power_Covert_MB (80072, category 65, "OF_MB_Sabotage_Power_C", "OnFootSabotageCovert"): INFERRED from 80071. EVIDENCE (one offer):
/// the record order (no HostileShips warning), the shorter variable list, Gunslinger 4 / 3.30, option 1 304571. POLICY: no detection-failure objective (its
/// event is UNKNOWN; as the covert upload); option 1 290000..320000 around the one sample.
/// </summary>
internal sealed class NativeOnFootSabotageCovertFamily:NativeOnFootSabotageFamily
{
    public override string Key=>"OnFootSabotageCovert";
    public override string Template=>"Mission_OnFoot_Sabotage_Power_Covert_MB";
    public override ulong TemplateId=>80072;
    public override string ShortName=>"OF_MB_Sabotage_Power_C";
    protected override string MissionType=>"MissionType_Sabotage_Power_Covert";
    public override string? InferredFrom=>"OnFootSabotage";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override (int Low,int High) RewardRange=>(290_000,320_000);
    /// <summary>PROVEN (client data): the covert job's script is ME_SabotagePower_Covert, which fails on the settlement alarm with SabotagePowerFailed;
    /// POLICY: the find state listens for it (ProgressOnEventRecieved #21, the failure chain), as the covert heist listens for HeistFailed.</summary>
    protected override (string Name,string Label) EncounterKind=>("ME_SabotagePower_Covert","powerCore");
    protected override string FailEventName=>"SabotagePowerFailed";
    internal const ushort FailObjective=21;
    protected override Graph Shape=>base.Shape with{FailEvent=FailObjective};
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Rank),T(Kind.Time),
        T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Warning,"Mission_OnFootTip_SettlementAlarmAction"),
        T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Help,"Mission_OnFootHelp_SabotagePower"),T(Kind.Marker),T(Kind.TargetFaction),T(Kind.DeliverTo),
    ];
    protected override string[] VariableKeys{get;}=["destinationSettlementName","destinationSettlementSystemName","startStationName","startSystemName","startStationSystemName",
        "DestinationSystemName","HandInSystemName","CommodityName","CommodityQuantity"];
}

/// <summary>
/// Mission_OnFoot_Smuggle_Contact_MB (80091, category 70, "OF_MB_Smuggle_Contact", "OnFootSmuggleContact") and Mission_OnFoot_Delivery_Contact_MB (80029,
/// category 55, "OF_MB_Delivery_Contact", "OnFootDeliveryContact"): carry an item to a contact NPC at a settlement, then hand in at a terminal of the giver
/// station (smuggle); the delivery pays on the hand-over itself (OWNER REQUEST 2026-12-03, <see cref="DeliveryObjectives"/>). INFERRED from the NPC smuggle contact 80092 (accepted run to the hand-in) without its giver conversation, respawn and haggle; the hand-in is the
/// settlement families' VisitStation at the giver station.
/// <para>EVIDENCE (offers): the record order (options, 81, item, the place, 76, TIME_LEFT, trade rank 14 Penniless 0, the LocateItem and CargoSpace tips,
/// the PartComplete warning, help DeliverToContact, 84, contact 75, 76 again), the variables (80092's without MissionGiverName), reputation 1.98, option 1
/// 113075..122507 (smuggle, 4 offers) and 74181..74589 (delivery, 2), q38 about 22000 s; EVIDENCE (80092): the contact encounter "ME_Delivery_Contact"
/// with its overrides, the events "DeliveryAccepted"/"DeliveryFailed", MissionBackpackItemsOnDisembark (ship listener), the RPC84 element (the settlement,
/// no items) and the item handed over in the RPC84 s20 backpack.</para>
/// <para>POLICY: states travel 7 → find 3 → deliver 6 (leave 3000 m) → hand-in 2 (80092's numbers), failure chain 8/9; one item for every offer
/// (maintenance data for new deliveries, captured recordings for smuggling and old offers). The deliver stage expires after one day (80092).</para>
/// </summary>
internal sealed class NativeOnFootContactFamily(bool smuggle):NativeOnFootSettlementFamily
{
    /// <summary>Friendly or neutral to its target (owner rule 2026-11-17): may target the architect's own colony settlement and faction.</summary>
    public override bool MayTargetOwnColony=>true;
    internal const uint Travel=7,Find=3,Deliver=6,HandIn=2,ContactFailed=8,ContactFailedShown=9;
    protected override uint AcceptState=>Travel;
    protected override uint FailedState=>ContactFailed;
    protected override uint FailedShownState=>ContactFailedShown;
    public override IReadOnlyList<string> Encounters=>[NativeNpcContactFamily.ContactEncounter];
    public override string Key=>smuggle?"OnFootSmuggleContact":"OnFootDeliveryContact";
    public override string Template=>smuggle?"Mission_OnFoot_Smuggle_Contact_MB":"Mission_OnFoot_Delivery_Contact_MB";
    public override ulong TemplateId=>smuggle?80091UL:80029UL;
    public override uint Category=>smuggle?70u:55u;
    public override string ShortName=>smuggle?"OF_MB_Smuggle_Contact":"OF_MB_Delivery_Contact";
    protected override string MissionType=>smuggle?"MissionType_Smuggle":"MissionType_Delivery";
    public override string? InferredFrom=>smuggle?"NpcSmuggleContact":"NpcDeliveryContact";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>1.98;
    protected override (string Name,int Rank) RequiredRank=>("Penniless",0);
    protected override bool TradeRank=>true;
    protected override (int Low,int High) RewardRange=>smuggle?(113_000,123_000):(72_000,75_000);
    protected override double MicroresourceShare=>smuggle?100_000:55_000;
    protected override long OfferSeconds=>22_000;
    protected override (string Symbol,string Kind)? ItemFor(NativeMissionOffer offer)=>(NativeDeliveryData.For(offer).Symbol,"GOODS");
    protected override void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw)
    {
        if(!smuggle)offer.DeliveryDataId=NativeDeliveryData.Pick(draw);
    }
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>smuggle?SmuggleObjectives:DeliveryObjectives;
    /// <summary>The deliver, hand-in and failure states (declared first: the two graphs below read it while the type initialises).</summary>
    private static readonly NativeMissionObjectiveSpec[] ReturnObjectives=
    [
        new(Ship,5,0,Panel,Abandon,Deliver),new(Ship,20,1,Timeout,Expire,Deliver,ContactFailed),new(Ship,10,2,Dies,Expire,Deliver,ContactFailed),new(Ship,13,3,Distance,Progress,Deliver,HandIn),
        new(Ship,5,0,Panel,Abandon,HandIn),new(Ship,20,1,Timeout,Expire,HandIn,ContactFailed),new(GiverStation,15,2,Visit,TurnIn,HandIn),
        ..FailureChain(24,25,26,ContactFailed,ContactFailedShown),
    ];
    /// <summary>The smuggle graph (80092's): the hand-over steps to deliver (leave 3000 m) and hand-in at a terminal of the giver station.</summary>
    private static readonly NativeMissionObjectiveSpec[] SmuggleObjectives=
    [
        new(Ship,4,0,Panel,Abandon,Travel),new(Ship,18,1,Timeout,Expire,Travel,ContactFailed),new(Ship,12,2,Distance,Progress,Travel,Find),
        new(Ship,3,0,Panel,Abandon,Find),new(Ship,18,1,Timeout,Expire,Find,ContactFailed),new(Ship,10,2,Dies,Expire,Find,ContactFailed),new(Ship,21,3,Event,Expire,Find,ContactFailed),
        new(Ship,19,4,Event,Progress,Find,Deliver),new(Ship,22,5,NativeNpcContactFamily.Backpack,Progress,Find),new(Ship,14,6,Encounter,Progress,Find),
        ..ReturnObjectives,
    ];
    /// <summary>
    /// The delivery graph (OWNER REQUEST 2026-12-03, "pay on hand-over"): the hand-over itself (DeliveryAccepted, 4/t4) is the turn-in, so the job pays when
    /// the contact takes the item, with no return to the giver (<see cref="TurnInAway"/>). The event's RPC85 carries no RewardChoice, so option 1 (credits)
    /// is paid. The deliver and hand-in states stay in the table only for a job accepted before this change (its client still holds their keys).
    /// </summary>
    private static readonly NativeMissionObjectiveSpec[] DeliveryObjectives=
    [
        new(Ship,4,0,Panel,Abandon,Travel),new(Ship,18,1,Timeout,Expire,Travel,ContactFailed),new(Ship,12,2,Distance,Progress,Travel,Find),
        new(Ship,3,0,Panel,Abandon,Find),new(Ship,18,1,Timeout,Expire,Find,ContactFailed),new(Ship,10,2,Dies,Expire,Find,ContactFailed),new(Ship,21,3,Event,Expire,Find,ContactFailed),
        new(Ship,19,4,Event,TurnIn,Find),new(Ship,22,5,NativeNpcContactFamily.Backpack,Progress,Find),new(Ship,14,6,Encounter,Progress,Find),
        ..ReturnObjectives,
    ];
    /// <summary>The delivery contact's hand-over turn-in (state find) needs no station; the smuggle hand-in and a legacy delivery's return do.</summary>
    public override bool TurnInAway(NativeMission mission)=>!smuggle&&mission.State==Find;
    public override IReadOnlyCollection<uint> LegacyStates=>smuggle?[]:[Deliver,HandIn];
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Material76),
        T(Kind.Time),T(Kind.Rank),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Warning,"Mission_PartComplete_Warning"),
        T(Kind.Help,"Mission_OnFootHelp_DeliverToContact"),T(Kind.Marker),T(Kind.Target75),T(Kind.Material76),
    ];
    /// <summary>INFERRED from 80092's panels: travel [item, options, place, TIME_LEFT, rank, 84, ASSOCIATE_ALT]; find adds the contact.</summary>
    protected override Token[] PanelLayout{get;}=
        [T(Kind.Item),T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),T(Kind.AssociateAlt)];
    private static readonly Token[] FindLayout=
    [
        T(Kind.Options),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Item),T(Kind.Time),T(Kind.Rank),T(Kind.Marker),
        T(Kind.AssociateAlt),T(Kind.Target75),
    ];
    protected override Token[] PanelLayoutOf(uint state)=>state==Find?FindLayout:PanelLayout;
    protected override string[] VariableKeys{get;}=["CommodityName","CommodityQuantity","startStationName","startSystemName","startStationSystemName","destinationSettlementName",
        "destinationSettlementSystemName","DestinationSystemName","StartStationSystemName","pilotName1"];
    protected override (string Stem,bool Deliver,byte Field9) PanelOf(uint state)=>state switch{Find=>("Find",false,2),Deliver or HandIn=>("Deliver",true,0),_=>("Travel",false,2)};
    protected override bool Delivering(uint state)=>state is Deliver or HandIn;
    public override bool TurnInReady(NativeMission mission)=>mission.State==HandIn||!smuggle&&mission.State==Find;
    protected override bool ShipOnly(NativeMissionObjectiveSpec spec)=>spec.Class==NativeNpcContactFamily.Backpack;
    /// <summary>EVIDENCE (80092): RPC84 element = the target settlement's bodysiteId, no items.</summary>
    public override IReadOnlyList<EdServerMissionVariableElement> AcceptElements(NativeMission mission)=>[new(mission.Offer.SettlementSite,[])];
    /// <summary>The item handed over at accept is carried until the contact takes it (DeliveryAccepted: state 3 -> 6).</summary>
    internal override (string List,uint Id,int Quantity,long Value)? CarriedItem(NativeMission mission)=>
        mission.State is Travel or Find?NativeDeliveryData.Row(mission):null;
    internal override bool NeedsItem(NativeMission mission)=>CarriedItem(mission) is not null;
    /// <summary>EVIDENCE (80092): the item in the backpack datas with the mission id (only that row; the suit backpack is not modelled).</summary>
    public override string AcceptBackpack(NativeMission mission)=>NativeDeliveryData.Backpack(mission);
    protected override EdServerMissionBitField? Special(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        return spec.Class switch
        {
            Distance=>DistancePayload(offer,spec.State==Deliver?LeaveMetres:ApproachMetres,spec.State==Deliver),
            Event=>EventPayload(mission,spec.Next==ContactFailed?"DeliveryFailed":"DeliveryAccepted"),
            NativeNpcContactFamily.Backpack=>new EdServerMissionBitWriter().Count(1).Text(NativeDeliveryData.For(offer).Symbol).U32(1).Count(0).ToBitField(),
            Encounter=>EncounterPayload(offer,NativeNpcContactFamily.ContactEncounter,
            [
                NativeOnFootItemFamily.ItemOverride("MicroResourceNameOverride","deliveryResourceName",NativeDeliveryData.For(offer).Symbol),
                NativeOnFootItemFamily.ItemOverride("MicroResourceQuantityOverride","deliveryResourceQuantity","1"),MissionTypeOverride(MissionType),
                NativeNpcContactFamily.ContactOverride(offer),
                "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<dynamicOverride>\n\t<label>itemType</label>\n\t<data>Item</data>\n</dynamicOverride>\n",
            ],0),
            _=>null,
        };
    }
}

/// <summary>
/// Mission_OnFoot_SalvageIllegal_BS_MB (80085, category 66, "OF_MB_SalvageIllegal_BS", "OnFootSalvageIllegalAbandoned"): take an item from an abandoned
/// settlement without the authorisation. INFERRED from 80086 (accepted run to the hand-in). EVIDENCE (5 offers): 80086's record order without record 77
/// (no authorisation is granted) and with the Illegal warning first, Soldier 3 / 3.30 (4 of 5), option 1 157294..246744, items SyntheticPathogen (3) and
/// InsightDataBank (2). POLICY: 80086's graph without its GrantAuthorisationLevel objective (the trespass is the client's); SyntheticPathogen.
/// </summary>
internal sealed class NativeOnFootSalvageIllegalAbandonedFamily:NativeOnFootSalvageAbandonedFamily
{
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    private IReadOnlyList<NativeMissionObjectiveSpec>? objectives;
    public override string Key=>"OnFootSalvageIllegalAbandoned";
    /// <summary>Illegal work against the settlement owner (owner rule 2026-11-10, <see cref="NativeOnFootSettlementFamily.IllegalWork"/>).</summary>
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_OnFoot_SalvageIllegal_BS_MB";
    public override ulong TemplateId=>80085;
    public override uint Category=>66;
    public override string ShortName=>"OF_MB_SalvageIllegal_BS";
    protected override string MissionType=>"MissionType_SalvageIllegal_BS";
    public override string? InferredFrom=>"OnFootSalvageAbandoned";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override (int Low,int High) RewardRange=>(157_000,247_000);
    protected override (string Symbol,string Kind)? Item=>("SyntheticPathogen","GOODS");
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives??=base.Objectives.Where(spec=>spec.Class!=Grant).ToArray();
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Market81),T(Kind.Item),T(Kind.Settlement),T(Kind.Planet),T(Kind.System),T(Kind.Pound),T(Kind.Market23),T(Kind.Empty30),T(Kind.Time),T(Kind.Rank),
        T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_PartComplete_Warning"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Tip,"Mission_OnFootTip_TerminalLocateItem"),
        T(Kind.Tip,"Mission_OnFootTip_UtilitySuit"),T(Kind.Help,"Mission_OnFootHelp_SalvageBodysite"),T(Kind.Marker),T(Kind.Warning,"Mission_OnFootTip_Scavengers"),
        T(Kind.Object86,"1:$Mission_OnFootTip_Ship_Prominent;+ 2:Humanoid_RepairTool"),
    ];
}

/// <summary>
/// Mission_OnFoot_SalvageIllegal_MB (80084, category 66, "OF_MB_SalvageIllegal", "OnFootSalvageIllegal"): take an item from a crash site. INFERRED from 80083
/// (the crash-site POI, its approach, spawn and client-driven expiry). EVIDENCE (9 offers): the record order (POI 82 first, the Illegal, PartComplete and
/// ShipRequired warnings, the UtilitySuit and CargoSpace tips, help Salvage, rank, marker, required objects), Rookie 2 / 3.30 (7 of 9), option 1
/// 113062..229626, EncryptedMemoryChip (4 of 9). Loc: POI and deliver panels exist.
/// </summary>
internal sealed class NativeOnFootSalvageIllegalFamily:NativeOnFootSalvageFamily
{
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    public override string Key=>"OnFootSalvageIllegal";
    public override string Template=>"Mission_OnFoot_SalvageIllegal_MB";
    public override ulong TemplateId=>80084;
    public override uint Category=>66;
    public override string ShortName=>"OF_MB_SalvageIllegal";
    protected override string MissionType=>"MissionType_SalvageIllegal";
    public override string? InferredFrom=>"OnFootSalvage";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override (int Low,int High) RewardRange=>(113_000,230_000);
    protected override Token[] OfferLayout{get;}=
    [
        T(Kind.Options),T(Kind.Poi82),T(Kind.System),T(Kind.Pound),T(Kind.Item),T(Kind.Time),T(Kind.Warning,"Mission_Illegal_Warning"),T(Kind.Warning,"Mission_PartComplete_Warning"),
        T(Kind.Warning,"Mission_OnFootTip_ShipRequired"),T(Kind.Tip,"Mission_OnFootTip_UtilitySuit"),T(Kind.Tip,"Mission_CargoSpace_Tip"),T(Kind.Help,"Mission_OnFootHelp_Salvage"),
        T(Kind.Rank),T(Kind.Marker),T(Kind.Object86,"1:$Mission_OnFootTip_Ship_Prominent;+ 2:Humanoid_RepairTool"),
    ];
}

/// <summary>
/// Mission_OnFoot_Defence_MacGuffin_MB_StandardCanister and _LiquidCanister ("OnFootDefenceCanister"): the defence 80027 with another sled. EVIDENCE (offers):
/// the same template id 80027, category, short name, record order and variables as the accepted _EscapePod; record 87 names the sled contents
/// ($Mission_OnFoot_Defence_SledContents_StandardCanister; / _LiquidCanister;); option 1 533685..1373752, ranks Soldier 3..Warrior 5. INFERRED from 80027:
/// the graph, the encounter (its CargoSledContents override names the canister), the failure chain and the hand-in. POLICY: the canister drawn per offer
/// (the template name is the offer's variant); Gunslinger 4 / 3.30. The id is shared with 80027 (one template, three sled variants): the gate and the
/// replay keep 80027 on OnFootDefence (listed first).
/// </summary>
internal sealed class NativeOnFootDefenceCanisterFamily:NativeOnFootDefenceFamily
{
    internal static readonly string[] Canisters=["StandardCanister","LiquidCanister"];
    internal const string Stem="Mission_OnFoot_Defence_MacGuffin_MB_";
    public override string Key=>"OnFootDefenceCanister";
    public override string Template=>Stem+Canisters[0];
    public override string? InferredFrom=>"OnFootDefence";
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    protected override double Effect=>3.30;
    protected override (string Name,int Rank) RequiredRank=>("Gunslinger",4);
    protected override (int Low,int High) RewardRange=>(533_000,1_374_000);
    protected override double MicroresourceShare=>145_000;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant.StartsWith(Stem,StringComparison.Ordinal)?offer.Variant:Template;
    protected override string SledContents(NativeMissionOffer offer)=>TemplateFor(offer)[Stem.Length..];
    protected override void Generated(NativeMissionOffer offer,NativeMissionContext context,Func<uint,uint> draw)=>offer.Variant=Stem+Canisters[draw((uint)Canisters.Length)];
}
