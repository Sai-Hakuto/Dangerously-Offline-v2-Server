using System.Reflection;
using System.Text.Json;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>Host bank switches, server.json <c>online.bank</c> (TERMINAL-API.md 9). Absent block or member = the default.</summary>
/// <param name="PaymentMission">On (default): an overdue loan assigns the server-side payment mission (NativeServerMissions). Off: no mission is
/// assigned and an existing one is removed at the next step (the switch for a live test that misbehaves).</param>
public sealed record BankSettings(bool PaymentMission=true);

/// <summary>
/// The bank's tunables in one place (TerminalConcept CONCEPT.md 9.7.10). Every number is POLICY. The state table is the owner's raised table of
/// 9.7.3 (maintainer 2026-11-07, commit d663f6e: "high risk, high reward"; stable rows like Japan or the USA, decline rows like Turkey or Ukraine) and
/// the central terms are the raised 9.7.9 table. Rates are percent per real calendar week. Only ever raise rates unless maintainer says otherwise.
/// </summary>
internal static class NativeBankPolicy
{
    internal const int Version=1;
    /// <summary>One state row: deposit and loan rate (%/wk), loan limit factor, weekly freeze / haircut / closure probability, the haircut's
    /// loss fraction, and the risk badge.</summary>
    internal sealed record StateRow(string Key,double Deposit,double Loan,double Limit,double Freeze,double Haircut,double HaircutLoss,double Closure,int Badge);
    internal const int Low=0,Moderate=1,High=2,Critical=3;
    internal static readonly StateRow None=new("none",0.25,2.50,1.0,0,0,0,0,Low);
    private static readonly StateRow Bust=new("bust",1.50,5.00,0.5,0.03,0.01,0.10,0.0025,Moderate);
    internal static readonly IReadOnlyDictionary<string,StateRow> States=new Dictionary<string,StateRow>(StringComparer.Ordinal)
    {
        ["none"]=None,
        ["boom"]=new("boom",0.20,2.25,1.2,0,0,0,0,Low),
        ["investment"]=new("investment",0.25,2.25,1.0,0,0,0,0,Low),
        ["expansion"]=new("expansion",0.30,2.50,1.0,0,0,0,0,Low),
        ["election"]=new("election",0.35,2.75,1.0,0.005,0,0,0,Low),
        ["bust"]=Bust,["infrastructurefailure"]=Bust,["naturaldisaster"]=Bust,["drought"]=Bust,["blight"]=Bust,["pirateattack"]=Bust,["terrorism"]=Bust,
        ["lockdown"]=new("lockdown",1.50,5.00,0.5,0.20,0.005,0.10,0.0025,Moderate),
        ["outbreak"]=new("outbreak",2.00,6.00,0.5,0.04,0.01,0.10,0.005,High),
        ["retreat"]=new("retreat",2.50,6.50,0.5,0.04,0.015,0.10,0.005,High),
        ["civilunrest"]=new("civilunrest",2.50,6.50,0.5,0.05,0.015,0.10,0.005,High),
        ["famine"]=new("famine",3.00,7.00,0.5,0.05,0.02,0.10,0.0075,High),
        ["war"]=new("war",5.00,9.00,0,0.10,0.04,0.25,0.03,Critical),
        ["civilwar"]=new("civilwar",6.00,10.00,0,0.12,0.05,0.25,0.04,Critical),
    };
    internal static readonly string[] BadgeCodes=["low","moderate","high","critical"];
    /// <summary>The risk badge labels by badge index, in the language of the terminal request (built per access: never cache the array).</summary>
    internal static string[] BadgeLabels=>[Tr("НИЗКИЙ","LOW"),Tr("УМЕРЕННЫЙ","MODERATE"),Tr("ВЫСОКИЙ","HIGH"),Tr("КРИТИЧЕСКИЙ","CRITICAL")];
    /// <summary>The display name of a normalized state key in the language of the terminal request (Russian outside one).</summary>
    internal static string StateLabel(string key)=>key switch
    {
        "none"=>Tr("Нет особых состояний","No special state"),"boom"=>Tr("Бум","Boom"),"investment"=>Tr("Инвестиции","Investment"),
        "expansion"=>Tr("Экспансия","Expansion"),"election"=>Tr("Выборы","Election"),"bust"=>Tr("Спад","Bust"),
        "infrastructurefailure"=>Tr("Отказ инфраструктуры","Infrastructure Failure"),"naturaldisaster"=>Tr("Стихийное бедствие","Natural Disaster"),
        "drought"=>Tr("Засуха","Drought"),"blight"=>Tr("Неурожай","Blight"),"pirateattack"=>Tr("Нападение пиратов","Pirate Attack"),
        "terrorism"=>Tr("Терроризм","Terrorist Attack"),"lockdown"=>Tr("Изоляция","Lockdown"),"outbreak"=>Tr("Эпидемия","Outbreak"),
        "retreat"=>Tr("Отступление","Retreat"),"civilunrest"=>Tr("Гражданские беспорядки","Civil Unrest"),"famine"=>Tr("Голод","Famine"),
        "war"=>Tr("Война","War"),"civilwar"=>Tr("Гражданская война","Civil War"),"publicholiday"=>Tr("Праздник","Public Holiday"),
        "civilliberty"=>Tr("Гражданские свободы","Civil Liberty"),_=>key,
    };
    /// <summary>"Civil Unrest", "civil_unrest", "CivilUnrest" → "civilunrest".</summary>
    internal static string Normalize(string state)=>new string((state??"").Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Economy modifiers (added to the loan rate; risk multiplied).</summary>
    internal static (double Loan,double Risk) Economy(string economy)=>Normalize(economy) switch
    {
        "hightech" or "industrial" or "refinery"=>(-0.25,1.0),"colony"=>(0.5,1.5),"prison"=>(1.0,1.5),_=>(0,1.0),
    };
    /// <summary>Trait modifiers (loan rate points, risk factor).</summary>
    internal static (double Loan,double Risk) Trait(string trait)=>trait switch{"conservative"=>(-0.25,0.75),"aggressive"=>(0.25,1.25),_=>(0,1.0)};
    /// <summary>Controlling-faction reputation: Allied −0.25, Unfriendly +0.5; Hostile refuses service (null).</summary>
    internal static double? Reputation(double value)=>value<=-90?null:value<=-35?0.5:value>=90?-0.25:0;

    internal const long DepositInterestCap=100_000_000,InsuredPerAccount=1_000_000;
    internal const double ClosureRecovery=0.5,ClosureRecoveryWar=0.3;
    internal const int RecoveryDelayWeeks=4,CatchUpWeeks=8;
    internal const int MaxAccounts=16,MaxWorldBanks=64,MaxBankEvents=8,MaxRecoveries=32;
    internal const long DormantDropSeconds=14*86_400;

    // Central banks (9.7.9, raised table).
    internal const double CentralBaseDeposit=0.15,CentralBaseLoan=3.00,CentralBaseLimit=1.0,CentralPremiumDeposit=0.35,CentralPremiumLoan=2.00,
        CentralPremiumLimit=1.5,CentralDepositCap=0.50,CentralLoanFloor=1.00;
    /// <summary>Rank perk bands (navy index 0–14, or Alliance reputation): loan delta, deposit delta, rank-cap factor.</summary>
    internal static (double Loan,double Deposit,double Limit,int Band) NavyPerk(int rank)=>rank switch
    {
        >=13=>(-1.00,0.06,2.0,4),>=10=>(-0.75,0.04,1.5,3),>=7=>(-0.50,0.02,1.25,2),>=4=>(-0.25,0,1.1,1),_=>(0,0,1.0,0),
    };
    internal static (double Loan,double Deposit,double Limit,int Band) AlliancePerk(double reputation)=>reputation switch
    {
        >=90=>(-0.75,0.04,1.5,3),>=60=>(-0.50,0.02,1.25,2),>=35=>(-0.25,0,1.1,1),_=>(0,0,1.0,0),
    };

    /// <summary>The central bank registry (Local/data/banks-central.v1.json, embedded).</summary>
    internal static IReadOnlyList<CentralBank> Central=>central.Value;
    private static readonly Lazy<IReadOnlyList<CentralBank>> central=new(LoadCentral);
    internal sealed record CentralGate(string Kind,string? Ladder,ulong Faction,double Minimum,string Label);
    internal sealed record CentralBank(string Id,string Name,string Code,ulong System,string SystemName,ulong MarketId,string Station,CentralGate Gate,string? Perks,double? PremiumDeposit);
    private static IReadOnlyList<CentralBank> LoadCentral()
    {
        var assembly=typeof(NativeBankPolicy).Assembly;
        var name=assembly.GetManifestResourceNames().Single(resource=>resource.EndsWith(".banks-central.v1.json",StringComparison.Ordinal));
        using Stream stream=assembly.GetManifestResourceStream(name)!;
        using var document=JsonDocument.Parse(stream);
        var root=document.RootElement;
        if(root.GetProperty("format").GetString()!="edo-banks-central/1")throw new InvalidDataException("Unsupported central bank registry.");
        var list=new List<CentralBank>();
        foreach(var bank in root.GetProperty("banks").EnumerateArray())
        {
            var gate=bank.GetProperty("gate");
            list.Add(new(bank.GetProperty("id").GetString()!,bank.GetProperty("name").GetString()!,bank.GetProperty("code").GetString()!,
                bank.GetProperty("system").GetUInt64(),bank.GetProperty("systemName").GetString()!,bank.GetProperty("marketId").GetUInt64(),bank.GetProperty("station").GetString()!,
                new(gate.GetProperty("kind").GetString()!,gate.TryGetProperty("ladder",out var ladder)?ladder.GetString():null,
                    gate.TryGetProperty("faction",out var faction)?faction.GetUInt64():0,gate.GetProperty("minimum").GetDouble(),gate.GetProperty("label").GetString()!),
                bank.GetProperty("perks").ValueKind==JsonValueKind.String?bank.GetProperty("perks").GetString():null,
                bank.GetProperty("premiumDeposit").ValueKind==JsonValueKind.Number?bank.GetProperty("premiumDeposit").GetDouble():null));
        }
        if(list.Select(bank=>bank.Id).Distinct().Count()!=list.Count||list.Select(bank=>bank.MarketId).Distinct().Count()!=list.Count)
            throw new InvalidDataException("Duplicate central bank id or station.");
        return list;
    }
    internal static CentralBank? CentralAt(ulong marketId)=>Central.FirstOrDefault(bank=>bank.MarketId==marketId);

    /// <summary>
    /// The premium gate's label in the language of the terminal request: the registry's (Russian) label, or for an English request one built from the
    /// gate's kind, ladder and minimum (the registry carries no English text; lt/et translate it through En, the rank names stay the game's English).
    /// </summary>
    internal static string GateLabel(CentralGate gate)
    {
        if(!English)return gate.Label;
        var minimum=(int)gate.Minimum;
        return gate.Kind switch
        {
            "navy" when gate.Ladder=="federation"=>En("Premium terms: Federal Navy, {0} or higher",FederationRank(minimum)),
            "navy" when gate.Ladder=="empire"=>En("Premium terms: Imperial Navy, {0} or higher",EmpireRank(minimum)),
            "reputation"=>En("Premium terms: {0}, {1}",gate.Faction==DangerouslyOffline.Core.Economy.FactionIdentity.Alliance?En("Alliance"):En("faction"),gate.Minimum>=90?En("Allied"):En("reputation {0} or higher",minimum)),
            "elite"=>En("Premium terms: Elite in any Pilots' Federation rank"),
            _=>En("Premium terms"),
        };
    }
    private static string FederationRank(int rank)=>rank switch
    {
        <=0=>"None",1=>"Recruit",2=>"Cadet",3=>"Midshipman",4=>"Petty Officer",5=>"Chief Petty Officer",6=>"Warrant Officer",7=>"Ensign",8=>"Lieutenant",
        9=>"Lieutenant Commander",10=>"Post Commander",11=>"Post Captain",12=>"Rear Admiral",13=>"Vice Admiral",_=>"Admiral",
    };
    private static string EmpireRank(int rank)=>rank switch
    {
        <=0=>"None",1=>"Outsider",2=>"Serf",3=>"Master",4=>"Squire",5=>"Knight",6=>"Lord",7=>"Baron",8=>"Viscount",9=>"Count",10=>"Earl",11=>"Marquis",
        12=>"Duke",13=>"Prince",_=>"King",
    };
}
