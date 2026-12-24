using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The microresource reward option of the ground missions (GROUND-MISSIONS-STATUS.md "Microresource reward option"): offer and panel records 42/48,
/// the RPC87 hand-in S50 "&lt;symbol&gt;,&lt;qty&gt;;" with the S38 ship-material, S28 locker and S30 backpack XML, and the credit to the ship locker
/// (<see cref="NativeOnFootLocker"/>) or to the save's ship materials. Generic for any family; the space families may later share it.
/// <para>EVIDENCE (raw dumps of every official capture 2026-10-25..11-03, offers deduplicated by template, key and params):</para>
/// <list type="bullet">
/// <item>Every on-foot offer (321 of 321 with both option credits, terminal and NPC) carries the microresource at option 2: record 42
/// "$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_REWARD;" = "$&lt;symbol&gt;_Name;+2+1" (it holds the option's boost mark), record 48 "" =
/// "&lt;qty&gt;+2+1+&lt;symbol&gt;", then the option's credits "+2+0", state, reputation, influence.</item>
/// <item>Option-2 credits = option 1 − 10000 − qty × unit(symbol), exact on all 321 offers (float32 rounding aside) with one unit per symbol
/// (<see cref="OnFootUnits"/>: 5000, 7500, 10000, 15000 or 20000 credits; 84 symbols). The NPC haggle's captured option-2 offset (7500 per step) is the
/// unit of its item: the haggle adds one unit per type-79 step (offer 5 → RPC84 7 after a medium haggle, step 2).</item>
/// <item>80113 (MISSION_Scan and its _War/_CivilWar variants): 22 of 44 offers carry a ship material (15 at option 3, 7 at option 2), qty =
/// exploration rank + 4 (22/22), unit 25000 for a grade-1 material (ranks 1, 2, 4: 13 of 14) and 75000 for grade 2 (ranks 4..8: 8), the same share
/// formula.</item>
/// <item>Hand-in (5 microresource hand-ins: 80055, 80009, 80086, 80092 on foot; 80113 a ship material): S50 "&lt;symbol&gt;,&lt;qty&gt;;", S38 the commander's
/// ship materials &lt;microresources&gt;&lt;inventory&gt;…&lt;discovered&gt;, S28 the ship locker after the reward (the item added to its row or appended),
/// S30 the suit backpack; u70 is the family's (on-foot terminal 1, NPC 0, scan 1).</item>
/// </list>
/// <para>POLICY: item tables per template (<see cref="Tables"/>) are the official offers' (symbol, qty) pairs weighted by count; a pair whose share would
/// leave option 2 under <see cref="MinimumCredits"/> (official minimum 10554) is not drawn, and with none left the option stays credits only. The scan
/// draws its grade-1 or grade-2 table (<see cref="ScanMaterials"/>). A ship material is capped at its capacity; a locker row at the stack bound.</para>
/// </summary>
internal static class NativeOnFootRewards
{
    /// <summary><see cref="NativeMissionOption.Boost"/> of a microresource option (its record 42 carries the boost mark).</summary>
    internal const int Boost=4;
    internal const double ShareBase=10_000,MinimumCredits=10_000;
    internal const string RewardKey="$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_REWARD;";

    internal sealed record Reward(string Symbol,uint Id,int Unit,bool Material);
    internal readonly record struct Row(string Symbol,int Quantity,int Weight);

    /// <summary>Game data (resources/microresources id and name; unit from the official offers): symbol=id/unit, every on-foot symbol seen as a reward
    /// with a catalogue value. SmearCampaignPlans (4 offers) is left out: it has no captured bartender value.
    /// POLICY (owner 2026-12-23, ENGINEERS-UNLOCK-SPEC.md D15): the last five rows are referral items of the on-foot engineers without a captured
    /// row here; their units are ours and follow captured items of a similar bartender price (the official FinancialProjections unit was not kept).</summary>
    internal const string OnFootUnits=
        "Aerogel=128961524/5000;BallisticsData=128972286/10000;BiometricData=128964034/15000;BloodTestResults=128972289/15000;CarbonFibrePlating=128961526/5000;"
        +"CatMedia=128972291/10000;ChemicalCatalyst=128961527/7500;ChemicalExperimentData=128972293/10000;ChemicalFormulae=128972294/7500;ChemicalInventory=128972295/7500;"
        +"ChemicalPatents=128972296/15000;ChemicalSuperbase=128961528/5000;CircuitBoard=128961529/10000;CircuitSwitch=128961530/5000;ClassicEntertainment=128972298/10000;"
        +"CombatantPerformance=128972301/5000;CombatTrainingMaterial=128972300/7500;CompressionLiquefiedGas=128965840/20000;DigitalDesigns=128972305/10000;"
        +"ElectricalFuse=128961531/10000;ElectricalWiring=128961532/10000;Electromagnet=128962573/5000;EmployeeGeneticData=128972309/10000;EncryptedMemoryChip=128961533/7500;"
        +"Epinephrine=128962575/5000;EpoxyAdhesive=128961534/7500;EvacuationProtocols=128972313/7500;ExtractionYieldData=128972315/5000;GeneSequencingData=128972320/10000;"
        +"GeneticResearch=128972321/15000;GMeds=128961565/7500;Graphene=128064021/5000;HealthMonitor=128961566/7500;IonBattery=128965844/5000;IonisedGas=128961570/20000;"
        +"MaintenanceLogs=128972330/5000;ManufacturingInstructions=128972331/7500;MedicalRecords=128972332/15000;MedicalTrialRecords=128972333/15000;MetalCoil=128961538/5000;"
        +"Microelectrode=128964025/7500;MicroHydraulics=128961539/10000;MicroSuperCapacitor=128961540/7500;MicroThrusters=128961541/10000;MicroTransformer=128961542/7500;"
        +"MineralSurvey=128972335/5000;MiningAnalytics=128972336/5000;Motor=128961543/5000;MultimediaEntertainment=128972337/10000;NOCData=128972280/15000;"
        +"OperationalManual=128972341/5000;OpinionPolls=128972342/10000;OpticalFibre=128961544/5000;OpticalLens=128961545/5000;OxygenicBacteria=128962574/5000;"
        +"PatrolRoutes=128972344/10000;PharmaceuticalPatents=128972390/15000;phNeutraliser=128962576/7500;ProductionReports=128972350/7500;ProductionSchedule=128972351/7500;"
        +"RDX=128962572/5000;ReactorOutputReview=128972356/5000;RecyclingLogs=128972357/5000;RiskAssessments=128972359/5000;Scrambler=128961547/5000;"
        +"SecurityExpenses=128972361/10000;SettlementAssaultPlans=128972363/15000;SettlementDefencePlans=128972364/10000;SpectralAnalysisData=128972368/10000;"
        +"StellarActivityLogs=128972369/7500;SuitSchematic=128962609/20000;SurveillanceEquipment=128962610/7500;SurveilleanceLogs=128972370/15000;TacticalPlans=128972371/15000;"
        +"TitaniumPlating=128961549/5000;TopographicalSurveys=128972373/10000;Transmitter=128961550/7500;TroopDeploymentRecords=128972375/10000;TungstenCarbide=128961551/5000;"
        +"ViscoelasticPolymer=128961552/7500;WeaponComponent=128965845/7500;WeaponInventory=128972383/7500;WeaponSchematic=128962614/20000;WeaponTestData=128972384/10000;"
        +"GeneticRepairMeds=128962315/20000;Push=128962607/20000;InsightEntertainmentSuite=128962602/15000;FinancialProjections=128972317/5000;FactionAssociates=128972316/10000";
    /// <summary>The ship materials seen as 80113 rewards (Local/data/native-materials.json id; unit by grade: capacity 300 = grade 1, 250 = grade 2).</summary>
    internal const string MaterialUnits=
        "BulkScanData=128681612/25000;LegacyFirmware=128681610/25000;GridResistors=128673877/25000;DisruptedWakeEchoes=128681613/25000;ScrambledEmissionData=128681614/25000;"
        +"MechanicalScrap=128673881/25000;HybridCapacitors=128673887/75000;MechanicalEquipment=128673891/75000;ConsumerFirmware=128681616/75000;ArchivedEmissionData=128681620/75000";

    /// <summary>
    /// POLICY item tables per served family key: symbol:qty:offers, the template's official offers (all captures, deduplicated). Template ids and offer
    /// counts: 80055 9, 80009 24, 80027 4 (the three sled variants together), 80023 3, 80042 6, 80032 6, 80035 6, 80071 3, 80083 28 (one SmearCampaignPlans
    /// left out), 80086 2, 80092 5, 80030 7. Small tables (2..4 offers) stay as captured: their quantities and units are the template's own scale.
    /// POLICY (owner 2026-12-23): GeneticRepairMeds, Push, InsightEntertainmentSuite, FinancialProjections and FactionAssociates rows are ours, in the
    /// quantity the on-foot engineer asks for (<see cref="NativeEngineerInvites.OnFoot"/>); Push only for illegal work.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,string> TableText=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["OnFootMassacre"]="EvacuationProtocols:15:1;GeneticResearch:9:1;IonisedGas:10:1;ManufacturingInstructions:15:1;MiningAnalytics:15:1;Motor:15:1;ProductionReports:15:1;"
            +"TitaniumPlating:14:1;WeaponInventory:15:1",
        ["OnFootAssassination"]="CatMedia:8:1;ChemicalCatalyst:12:1;ChemicalFormulae:14:1;ChemicalPatents:9:1;CombatantPerformance:15:1;CompressionLiquefiedGas:5:1;"
            +"ElectricalFuse:9:1;Electromagnet:15:1;EmployeeGeneticData:8:2;EvacuationProtocols:14:1;GeneSequencingData:9:1;IonisedGas:5:1;Microelectrode:12:2;Motor:15:1;"
            +"OpinionPolls:8:1;OpticalLens:15:1;RiskAssessments:16:1;Scrambler:15:1;SecurityExpenses:9:1;SuitSchematic:5:2;WeaponSchematic:5:1",
        ["OnFootDefence"]="BloodTestResults:9:1;CircuitBoard:9:1;CircuitSwitch:15:1;NOCData:9:1",
        ["OnFootCollect"]="BiometricData:2:1;ChemicalSuperbase:7:1;MicroHydraulics:3:1",
        ["OnFootHeist"]="CompressionLiquefiedGas:14:1;OpinionPolls:8:1;PatrolRoutes:15:1;RiskAssessments:16:1;SuitSchematic:9:1;SuitSchematic:14:1;FinancialProjections:15:1;Push:5:1",
        ["OnFootHackDownload"]="CompressionLiquefiedGas:13:1;IonisedGas:14:1;MicroThrusters:9:1;NOCData:9:1;ReactorOutputReview:15:1;RiskAssessments:16:1;FinancialProjections:15:1;FactionAssociates:10:1",
        ["OnFootHackUpload"]="CompressionLiquefiedGas:14:1;EvacuationProtocols:15:1;IonisedGas:18:1;OpticalFibre:14:1;RDX:15:1;TungstenCarbide:14:1",
        ["OnFootSabotage"]="CompressionLiquefiedGas:9:1;GeneticResearch:9:1;MicroTransformer:12:1",
        ["OnFootSalvage"]="Aerogel:14:1;BloodTestResults:6:1;BloodTestResults:9:1;ChemicalExperimentData:14:1;ChemicalInventory:13:1;ClassicEntertainment:8:1;"
            +"CombatTrainingMaterial:12:1;CompressionLiquefiedGas:4:1;EmployeeGeneticData:6:1;MaintenanceLogs:24:1;MicroHydraulics:9:2;MicroTransformer:12:2;MiningAnalytics:15:1;"
            +"OpinionPolls:8:1;PharmaceuticalPatents:9:1;ReactorOutputReview:15:1;SettlementAssaultPlans:6:1;SettlementAssaultPlans:9:1;SettlementDefencePlans:8:1;"
            +"StellarActivityLogs:13:1;SuitSchematic:3:1;SurveillanceEquipment:9:1;SurveilleanceLogs:6:2;WeaponComponent:12:1;GeneticRepairMeds:5:2;InsightEntertainmentSuite:5:2",
        ["OnFootSalvageAbandoned"]="MiningAnalytics:15:1;SettlementAssaultPlans:6:1",
        ["NpcSmuggleContact"]="BiometricData:1:1;CompressionLiquefiedGas:2:1;DigitalDesigns:4:1;SpectralAnalysisData:3:1;SurveillanceEquipment:5:1",
        ["NpcDeliveryContact"]="BloodTestResults:1:1;ElectricalFuse:1:1;IonisedGas:1:1;MicroSuperCapacitor:2:1;MineralSurvey:4:1;SecurityExpenses:1:1;Transmitter:3:1",
        // INFERRED on-foot analogy families (NativeOnFootAnalogyFamilies.cs): each template's own official offers (captures 2026-10-31 and 2026-11-05,
        // deduplicated; left out at the time: SmearCampaignPlans, FinancialProjections, AirQualityReports, AtmosphericData).
        ["OnFootAssassinationCovert"]="CompressionLiquefiedGas:18:1;EvacuationProtocols:15:1;HealthMonitor:18:1;MicroThrusters:9:1;Motor:15:1;ProductionReports:15:1;phNeutraliser:12:1",
        ["OnFootAssassinationHard"]="GeneticResearch:8:1;ManufacturingInstructions:15:1;MicroHydraulics:9:1;Microelectrode:12:1;RiskAssessments:16:1",
        ["OnFootAssassinationIllegal"]="ClassicEntertainment:8:1;CompressionLiquefiedGas:16:1;MedicalRecords:9:1;NOCData:9:1;OpticalLens:15:1;RecyclingLogs:24:1;Transmitter:12:1;Push:5:1",
        ["OnFootAssassinationIllegalCovert"]="MicroThrusters:9:1;ProductionSchedule:15:1;SurveilleanceLogs:9:1",
        ["OnFootAssassinationIllegalNCD"]="CatMedia:8:1;ChemicalCatalyst:12:1;OpticalLens:15:1;WeaponSchematic:18:1",
        ["OnFootAssassinationIllegalHard"]="DigitalDesigns:15:1;TacticalPlans:15:1",
        ["OnFootMassacreIllegal"]="EncryptedMemoryChip:12:1;EvacuationProtocols:15:1;SecurityExpenses:10:1;WeaponSchematic:14:1;WeaponSchematic:15:1",
        // 80059: the 2026-11-05 offers and the four of 2026-11-10 (EpoxyAdhesive x12 twice, one at the Gunslinger tier; RecyclingLogs x24; WeaponTestData x15).
        ["OnFootOnslaught"]="ChemicalExperimentData:15:1;OpticalLens:15:1;SuitSchematic:9:1;WeaponSchematic:8:1;EpoxyAdhesive:12:2;RecyclingLogs:24:1;WeaponTestData:15:1",
        ["OnFootOnslaughtIllegal"]="ChemicalCatalyst:12:2;ElectricalFuse:9:1;EvacuationProtocols:15:1;ProductionSchedule:15:1;SecurityExpenses:10:1",
        // 80061 (4 offers, 2026-11-05 and -08): IonisedGas x7, BallisticsData x15, MedicalRecords x9; RadioactivityData x10 left out (no catalogue id).
        ["OnFootOnslaughtOffline"]="IonisedGas:7:1;BallisticsData:15:1;MedicalRecords:9:1",
        ["OnFootHeistOvert"]="BallisticsData:15:1;BiometricData:9:1;CompressionLiquefiedGas:6:1;CompressionLiquefiedGas:13:1;GeneticResearch:9:1;SurveilleanceLogs:9:1;TungstenCarbide:14:1;ViscoelasticPolymer:12:1;InsightEntertainmentSuite:5:1",
        ["OnFootHeistNCD"]="BiometricData:9:1;CompressionLiquefiedGas:8:2;IonBattery:15:1;IonisedGas:8:1",
        ["OnFootHackDownloadOvert"]="CarbonFibrePlating:14:1;CatMedia:8:1;ChemicalCatalyst:12:1;CircuitBoard:9:1;CombatantPerformance:15:1;Epinephrine:15:1;GeneSequencingData:9:1;IonBattery:15:1;IonisedGas:8:1;MedicalRecords:9:1;SettlementAssaultPlans:8:1;WeaponInventory:15:1;phNeutraliser:12:1;FactionAssociates:10:1",
        ["OnFootHackDownloadOffline"]="BiometricData:9:1;CircuitBoard:9:1;Epinephrine:15:1;TungstenCarbide:14:1;WeaponTestData:15:1;GeneticRepairMeds:5:1",
        ["OnFootHackUploadOvert"]="ChemicalPatents:9:1;CompressionLiquefiedGas:13:1;EncryptedMemoryChip:12:1;IonisedGas:14:1;MedicalRecords:9:1;RecyclingLogs:23:1;SettlementDefencePlans:8:1",
        ["OnFootSabotageCovert"]="SettlementAssaultPlans:9:1",
        ["OnFootSmuggleContact"]="BloodTestResults:6:1;ChemicalPatents:6:1;EncryptedMemoryChip:12:1;PharmaceuticalPatents:6:1",
        ["OnFootDeliveryContact"]="ChemicalPatents:3:1;MiningAnalytics:10:1",
        ["OnFootSalvageIllegalAbandoned"]="CombatTrainingMaterial:15:1;GMeds:10:1;SurveillanceEquipment:10:1;WeaponTestData:13:1",
        ["OnFootSalvageIllegal"]="ChemicalExperimentData:13:1;DigitalDesigns:13:1;Graphene:14:1;PharmaceuticalPatents:9:1;TroopDeploymentRecords:9:1;ViscoelasticPolymer:12:1;WeaponComponent:12:1;WeaponSchematic:4:1;Push:5:1",
        ["OnFootDefenceCanister"]="BloodTestResults:9:1;CircuitSwitch:15:1;CompressionLiquefiedGas:18:1;GeneticResearch:9:1;NOCData:9:1",
    };
    /// <summary>POLICY 80113 material tables by grade (symbol:offers over the 22 material offers: grade 1 14, grade 2 8); qty = rank + 4.</summary>
    internal const string ScanGrade1="DisruptedWakeEchoes:4;BulkScanData:3;GridResistors:3;LegacyFirmware:2;ScrambledEmissionData:1;MechanicalScrap:1",
        ScanGrade2="HybridCapacitors:2;MechanicalEquipment:2;ConsumerFirmware:2;ArchivedEmissionData:2";
    /// <summary>EVIDENCE: grade-2 materials at exploration ranks 5..8 (POLICY: rank 4, which showed both, takes grade 1 as 4 of its 5 offers did).</summary>
    internal const int ScanGrade2Rank=5,ScanQuantityOffset=4;

    internal static readonly IReadOnlyDictionary<string,Reward> Items=Parse(OnFootUnits,false).Concat(Parse(MaterialUnits,true)).ToDictionary(item=>item.Symbol,StringComparer.Ordinal);
    private static IEnumerable<Reward> Parse(string text,bool material)=>text.Split(';').Select(entry=>
    {
        var pair=entry.Split('=');var values=pair[1].Split('/');
        return new Reward(pair[0],uint.Parse(values[0],CultureInfo.InvariantCulture),int.Parse(values[1],CultureInfo.InvariantCulture),material);
    });
    private static readonly Dictionary<string,Row[]> Tables=TableText.ToDictionary(pair=>pair.Key,pair=>pair.Value.Split(';').Select(entry=>
    {
        var fields=entry.Split(':');
        return new Row(fields[0],int.Parse(fields[1],CultureInfo.InvariantCulture),int.Parse(fields[2],CultureInfo.InvariantCulture));
    }).ToArray(),StringComparer.Ordinal);
    private static Row[] Grade(string text,int quantity)=>text.Split(';').Select(entry=>
    {
        var fields=entry.Split(':');
        return new Row(fields[0],quantity,int.Parse(fields[1],CultureInfo.InvariantCulture));
    }).ToArray();

    /// <summary>The family's table (empty for a family without one).</summary>
    internal static IReadOnlyList<Row> Table(string family)=>Tables.TryGetValue(family,out var rows)?rows:[];
    /// <summary>EVIDENCE share: option 1 − option N = 10000 + qty × unit.</summary>
    internal static double Share(string symbol,int quantity)=>ShareBase+(double)quantity*Items[symbol].Unit;

    /// <summary>A weighted draw among the rows whose share leaves at least <see cref="MinimumCredits"/> of <paramref name="option1"/>; null when none fits.</summary>
    internal static Row? Draw(IReadOnlyList<Row> rows,double option1,Func<uint,uint> draw)
    {
        var fitting=rows.Where(row=>option1-Share(row.Symbol,row.Quantity)>=MinimumCredits).ToArray();
        if(fitting.Length==0)return null;
        var pick=draw((uint)fitting.Sum(row=>row.Weight));
        foreach(var row in fitting){if(pick<row.Weight)return row;pick-=(uint)row.Weight;}
        return fitting[^1];
    }
    /// <summary>The family's option-2 microresource for <paramref name="option1"/> credits, or null (no table, or no row fits).</summary>
    internal static Row? Draw(string family,double option1,Func<uint,uint> draw)=>Draw(Table(family),option1,draw);
    /// <summary>80113: the ship material of exploration rank <paramref name="rank"/>, or null when its share does not fit option 1.</summary>
    internal static Row? ScanMaterial(int rank,double option1,Func<uint,uint> draw)
    {
        var quantity=Math.Clamp(rank,0,8)+ScanQuantityOffset;
        return Draw(Grade(rank>=ScanGrade2Rank?ScanGrade2:ScanGrade1,quantity),option1,draw);
    }

    /// <summary>A microresource option: option 1's effects, credits option 1 − share, the reward and its boost mark.</summary>
    internal static NativeMissionOption Option(Row row,double option1,double reputation,double influence)=>new()
    {
        Credits=option1-Share(row.Symbol,row.Quantity),Reputation=reputation,Influence=influence,Boost=Boost,Microresource=row.Symbol,MicroresourceQuantity=row.Quantity,
    };
    /// <summary>Makes <paramref name="option"/> the microresource option of <paramref name="row"/> (credits option 1 − share), keeping its effects.</summary>
    internal static void Apply(NativeMissionOption option,Row row,double option1)
    {
        option.Credits=option1-Share(row.Symbol,row.Quantity);option.Boost=Boost;option.Microresource=row.Symbol;option.MicroresourceQuantity=row.Quantity;
    }
    [ThreadStatic]private static int compact;
    /// <summary>
    /// A scope in which <see cref="Records"/> writes nothing and a microresource option marks its credits record instead (the form before the reward
    /// existed): the reduced reply form of NativeMissionServices.Fit, for a reply that would not fit one local call. The mission host handles one call
    /// at a time on its thread.
    /// </summary>
    internal static IDisposable Compact(){compact++;return new CompactScope();}
    private sealed class CompactScope:IDisposable
    {
        private bool done;
        public void Dispose(){if(!done){done=true;compact--;}}
    }
    /// <summary>Records 42 and 48 of a microresource option <paramref name="number"/> (none for another option), before its credits record.</summary>
    internal static IEnumerable<EdServerMissionParam> Records(NativeMissionOption option,int number)
    {
        if(option.Microresource.Length==0||compact>0)yield break;
        yield return new(RewardKey,$"${option.Microresource}_Name;+{number}+1",42,0);
        yield return new("",$"{option.MicroresourceQuantity}+{number}+1+{option.Microresource}",48,0);
    }
    /// <summary>
    /// The option records in the captured order. A microresource option: 42, 48, then credits (not boosted), state, reputation, influence. Otherwise the
    /// boosted record first, then credits, state, reputation, influence (as every family); a credits-boost option marks its credits record (EVIDENCE on
    /// every on-foot and scan option 1: "+1+1").
    /// </summary>
    internal static IEnumerable<EdServerMissionParam> OptionParams(NativeMissionOffer offer)
    {
        string V(double value,int option,bool boosted)=>$"{NativeMissionFamily.F6(value)}+{option}+{(boosted?1:0)}";
        var state=NativeMissionFamily.StateEffect(offer);
        for(var i=0;i<offer.Options.Count;i++)
        {
            var o=offer.Options[i];var n=i+1;
            var reward=new EdServerMissionParam("$MISSIONUTIL_CONTRACT_REWARD;",V(o.Credits,n,o.Boost==0||o.Boost==Boost&&compact>0),3,0);
            var effect=new EdServerMissionParam("$MissionUtil_State_Effect;",$"{state}+{n}+0",36,0);
            var rep=new EdServerMissionParam("$MissionUtil_Reputation_Effect;",V(o.Reputation,n,o.Boost==1),34,0);
            var inf=new EdServerMissionParam("$MissionUtil_Influence_Effect;",V(o.Influence,n,o.Boost==2),35,0);
            EdServerMissionParam[] ordered=o.Boost switch{1=>[rep,reward,effect,inf],2=>[inf,reward,effect,rep],_=>[reward,effect,rep,inf]};
            foreach(var p in Records(o,n))yield return p;
            foreach(var p in ordered)yield return p;
        }
    }

    // ---------------------------------------------------------------- hand-in

    /// <summary>A prepared reward: the candidate save (ship materials), the locker and backpack after the hand-in, and the RPC87 strings.</summary>
    internal sealed record Grant(NativeCommanderSave Save,JsonObject Locker,JsonObject Backpack,bool LockerChanged,string S50,string Symbol,int Quantity,bool Material);

    /// <summary>
    /// The hand-in's microresource effects on a candidate save, nothing assigned: the mission's own items leave the locker and backpack (EVIDENCE: after
    /// the hand-in the mission item is gone), then the option's microresource is credited. Null when the option has none and the mission held no item
    /// (nothing to send). A reward symbol absent from the tables is not invented (logged, credited as nothing; S50 still names what was offered).
    /// </summary>
    internal static Grant? Prepare(AccountState account,NativeCommanderSave save,NativeMission mission,NativeMissionOption option)
    {
        var locker=NativeOnFootLocker.Locker(account);var backpack=NativeOnFootLocker.Backpack(account);
        var changed=NativeOnFootLocker.RemoveMission(locker,mission.MissionId);
        NativeOnFootLocker.RemoveMission(backpack,mission.MissionId);
        if(option.Microresource.Length==0||option.MicroresourceQuantity<1)
            return changed?new(save,locker,backpack,true,"",option.Microresource,0,false):null;
        var symbol=option.Microresource;var quantity=option.MicroresourceQuantity;
        // A ship material outside the scan table (the space families' material option, NativeMissionRewards) is found in the material catalogue by name.
        if(!Items.TryGetValue(symbol,out var item)&&BundledData.NativeMaterials.FirstOrDefault(row=>row.Name.Equals(symbol,StringComparison.OrdinalIgnoreCase)) is {} catalogued)
            item=new Reward(catalogued.Name,catalogued.Id,0,true);
        if(item is null)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","reward.microresource.unknown","A mission reward names a microresource outside the local tables; nothing was credited.",
                new Dictionary<string,string?>{["symbol"]=symbol.Length<=64?symbol:symbol[..64]});
            return new(save,locker,backpack,changed,$"{symbol},{quantity};",symbol,quantity,false);
        }
        if(item.Material)
        {
            var rows=NativeMicroresourceServices.Rows(save.Materials,BundledData.NativeMaterials).ToList();
            var index=rows.FindIndex(row=>row.Id==item.Id);
            if(index<0)
            {
                OfflineDiagnostics.Current?.Write("warning","missions","reward.material.uncatalogued","A mission reward names a ship material absent from the material catalogue; nothing was credited.",
                    new Dictionary<string,string?>{["symbol"]=symbol});
                return new(save,locker,backpack,changed,$"{symbol},{quantity};",symbol,quantity,true);
            }
            // EVIDENCE (3 official ship-material hand-ins, journal Materials counts): the stack grows by round(offered × 1.075), the squadron perk the
            // commodity reward also gets (8 → 9, 5 → 5, 12 → 13); S50 names the offered quantity.
            var credited=NativeMissionServices.RewardQuantity(quantity,account);
            var row=rows[index];var next=Math.Min(row.Capacity,row.Quantity+credited);
            if(next-row.Quantity<credited)
                OfflineDiagnostics.Current?.Write("info","missions","reward.material.capped","A mission material reward reached the material's capacity.",
                    new Dictionary<string,string?>{["symbol"]=symbol});
            // The save keeps only held stacks (catalogue rows appear at 0 in the documents): the rewarded stack is updated or added.
            var held=save.Materials.ToList();var own=held.FindIndex(stack=>stack.Id==item.Id);
            if(own>=0)held[own]=held[own] with{Quantity=next};else held.Add(row with{Quantity=next});
            return new(save with{Materials=held},locker,backpack,changed,$"{symbol},{quantity};",symbol,quantity,true);
        }
        var list=NativeOnFootLocker.ListOf(item.Id)??"items";
        if(NativeOnFootLocker.Add(locker,list,item.Id,quantity)<quantity)
            OfflineDiagnostics.Current?.Write("info","missions","reward.locker.capped","A mission microresource reward reached the locker stack bound.",
                new Dictionary<string,string?>{["symbol"]=symbol});
        return new(save,locker,backpack,true,$"{symbol},{quantity};",symbol,quantity,false);
    }
    /// <summary>The prepared locker through the import validator (InvalidDataException: the hand-in is refused, nothing assigned).</summary>
    internal static System.Text.Json.JsonElement Validate(AccountState account,Grant grant)=>NativeOnFootLocker.Validate(account,grant.Locker,grant.Backpack);
    /// <summary>Assigns a validated grant's locker and backpack (after the save commit).</summary>
    internal static void Assign(AccountState account,Grant grant,System.Text.Json.JsonElement locker)
    {
        if(grant.LockerChanged||account.NativeProfile.OnFoot is not null)NativeOnFootLocker.Assign(account,locker,grant.Backpack);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","reward.microresource","Mission microresource reward credited.",
            new Dictionary<string,string?>{["symbol"]=grant.Symbol,["quantity"]=grant.Quantity.ToString(CultureInfo.InvariantCulture),["material"]=grant.Material?"true":"false"});
    }

    /// <summary>
    /// The RPC87 strings of a grant: S50, S38 (the ship materials after the hand-in), S28 (the locker), S30 (the backpack). LOCAL POLICY: the local
    /// transport carries one call of at most <see cref="EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits"/> bits (2^18, the shared admission bound; the official hand-ins were up to 154291, so they are never reduced),
    /// so the documents are reduced until the RPC87 fits: S38 with its held (non-zero) rows only, then the documents the reward did not change go first
    /// (an on-foot item: S38, S30, S28; a ship material: S30, S28, then S38 last). S50 always stays. Each reduction is logged.
    /// </summary>
    internal static EdServerMissionWire Write(EdServerMissionTransitionResult result,Grant? grant,AccountState account)
    {
        if(grant is null||grant.S50.Length==0)return EdServerMissionBoardCodec.WriteTransitionResult(result);
        var materials=NativeMicroresourceServices.Rows(grant.Save.Materials,BundledData.NativeMaterials);
        var locker=NativeOnFootLocker.Xml("locker",grant.Locker);var backpack=NativeOnFootLocker.Xml("backpack",grant.Backpack);
        var held=MaterialsXml(materials.Where(row=>row.Quantity>0).ToArray());
        (string S38,string S28,string S30,string Step)[] variants=grant.Material?
        [
            (MaterialsXml(materials),locker,backpack,"full"),(held,locker,backpack,"materials-held"),
            (held,locker,"","no-backpack"),(held,"","","no-locker"),("","","","s50-only"),
        ]:
        [
            (MaterialsXml(materials),locker,backpack,"full"),(held,locker,backpack,"materials-held"),
            ("",locker,backpack,"no-materials"),("",locker,"","no-backpack"),("","","","s50-only"),
        ];
        foreach(var (s38,s28,s30,step) in variants)
        {
            // The codec refuses a payload above its own bound (equal to the envelope bound) with ArgumentException: that form does not fit either.
            EdServerMissionWire wire;
            try{wire=EdServerMissionBoardCodec.WriteTransitionResult(result with{S50=grant.S50,S38=s38,S28=s28,S30=s30});}
            catch(ArgumentException)when(step!="s50-only"){continue;}
            if(wire.PayloadBits<=EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits||step=="s50-only")
            {
                if(step!="full")
                    OfflineDiagnostics.Current?.Write("info","missions","reward.documents.reduced","The hand-in's inventory documents were reduced to fit one call.",
                        new Dictionary<string,string?>{["step"]=step});
                return wire;
            }
            wire.Dispose();
        }
        throw new InvalidOperationException("unreachable");
    }
    /// <summary>EVIDENCE S38 shape: &lt;microresources&gt; &lt;inventory&gt; items {id, type, capacity, qty} &lt;/inventory&gt; &lt;discovered&gt; (empty: discovery
    /// times are not tracked locally, as the HTTP document).</summary>
    internal static string MaterialsXml(IReadOnlyList<NativeMaterialStack> rows)

    {

        var text=new StringBuilder("<microresources>\r\n");

        if(rows.Count==0)text.Append("\t<inventory />\r\n");

        else

        {

            text.Append("\t<inventory>\r\n");

            foreach(var row in rows)

                text.Append("\t\t<item>\r\n\t\t\t<id>").Append(row.Id.ToString(CultureInfo.InvariantCulture)).Append("</id>\r\n\t\t\t<type>").Append(row.Type)

                    .Append("</type>\r\n\t\t\t<capacity>").Append(row.Capacity.ToString(CultureInfo.InvariantCulture)).Append("</capacity>\r\n\t\t\t<qty>")

                    .Append(row.Quantity.ToString(CultureInfo.InvariantCulture)).Append("</qty>\r\n\t\t</item>\r\n");

            text.Append("\t</inventory>\r\n");

        }

        return text.Append("\t<discovered />\r\n</microresources>\r\n").ToString();

    }

}
