using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Powerplay 2 personal assignments, merit leaderboard and the pledge header of commander/reputation (POWERPLAY-PACK.md, "Personal assignments").
/// EVIDENCE (capture full-20261105-015004, 11 polls about 10 min apart, values not committed): GET powerplay2/commander/assignments answers
/// {activeAssignments[5 x 18 members], highlightedSystems{attacking[3],defending[3]}}; .../assignments/progress {activeAssignments[{id,targetState,
/// currentState}]}; leaderboard/commander {tier,progress,topTen[10],rewardsUnlocked[]}. All five captured assignments had target and hand-in system
/// address 0 and null system names: they are scoped by the system's Powerplay class (targetSystemType Acquisition/Reinforcement/Undermining), not
/// by a named system.
/// POLICY (generation, tracking, merits, tier): only a pledged commander (imported pledge, NativeProfileImport) gets assignments; an unpledged one
/// gets the captured empty forms. One assignment per locally trackable kind, renewed on completion and at each weekly turn.
/// </summary>
internal static class NativePowerplayAssignments
{
    /// <summary>EVIDENCE: the twelve power ids of the captured powers/list (game definitions).</summary>
    internal static readonly IReadOnlySet<uint> PowerIds=new HashSet<uint>{200010,200020,200030,200050,200060,200070,200080,200090,200100,200120,200130,200140};
    /// <summary>EVIDENCE: the captured week's tick (powers/list powerplay.nextTick, Thursday 07:00 UTC) started turn 598; the captured turn was 597.</summary>
    internal const long TurnAnchor=1_793_862_000;internal const int AnchorTurn=598;internal const long TurnSeconds=7*24*3600;
    internal const int MaximumAssignments=5;
    internal const long MaximumMerits=1_000_000_000_000;
    internal const string Acquisition="Acquisition",Reinforcement="Reinforcement",Undermining="Undermining";

    /// <summary>
    /// One assignment kind. Icon, merits, action, activity and the system type are the captured values of the same activity (game tokens);
    /// the target is the captured sample's (POLICY: fixed). Names and texts are short English POLICY strings (the captured texts are
    /// server-localised and not reproduced); the objective carries the target in parentheses, as captured.
    /// </summary>
    internal sealed record Kind(string Activity,string Icon,long Merits,long Target,string SystemType,string Type,string Name,string Objective,string Description);
    /// <summary>
    /// Every assignment kind (never remove one: a stored row of a removed kind would make the state unloadable, §0 D5). The first four are the
    /// captured kinds that were issued before S1; "Transport Powerplay Commodities" is the fifth captured kind (Undermining, itemName = the
    /// power's undermining commodity), progressed by Power Contact hand-ins since S1. The rest are POLICY kinds of the catalogue's ethos actions
    /// (§0 D15: icon, merits and target are local choices, not captured).
    /// </summary>
    internal static readonly IReadOnlyList<Kind> Kinds=
    [
        new("Sell exotic goods","MissionIcons_Collectibles",3600,12,Acquisition,"Deliver Cargo","Sell exotic goods in Acquisition systems.",
            "Sell exotic goods ({0}) in Acquisition systems.","Sell rare goods at a market in an Acquisition system of your power."),
        new("Bounty Hunting","MissionIcons_Bounty_Powerplay",3200,245_546,Reinforcement,"Bounty Hunting","Collect bounties in Reinforcement systems.",
            "Collect bounties ({0}) in Reinforcement systems.","Destroy wanted ships in a Reinforcement system of your power; the bounty value counts."),
        new("Scan Ships and Wakes","MissionIcons_DataLink",2000,9,Reinforcement,"Scan Ships and Wakes","Scan ships and wakes in Reinforcement systems.",
            "Scan ships and wakes ({0}) in Reinforcement systems.","Scan ships and wakes in a Reinforcement system of your power."),
        new("Hand in salvage","MissionIcons_Salvage",2800,10,Reinforcement,"Deliver Cargo","Hand in salvage in Reinforcement systems.",
            "Hand in salvage ({0}) in Reinforcement systems.","Sell salvage at a market in a Reinforcement system of your power."),
        new(TransportActivity,"MissionIcons_Courier",3600,12,Undermining,"Deliver Cargo","Transport Powerplay commodities.",
            "Deliver your power's commodities ({0}) in Undermining systems.","Collect your power's undermining commodity from a Power Contact in one of its Strongholds and hand it in to a Power Contact in a system of another power."),
        new("Sell Large Profits","MissionIcons_Trade",3000,1_000_000,Acquisition,"Trade","Sell goods at a profit in Acquisition systems.",
            "Make trade profit ({0} CR) in Acquisition systems.","Sell commodities at a profit at a market in an Acquisition system of your power; the profit counts."),
        new("Sell Mined Resources","MissionIcons_Mining",2800,20,Undermining,"Deliver Cargo","Sell mined resources in Undermining systems.",
            "Sell minerals or metals ({0}) in Undermining systems.","Sell minerals or metals at a market in a system of another power."),
        new("Hand in Exploration Data","MissionIcons_Service",2400,1_000_000,Reinforcement,"Exploration","Sell exploration data in Reinforcement systems.",
            "Sell exploration data ({0} CR) in Reinforcement systems.","Sell exploration data at Universal Cartographics in a Reinforcement system of your power; the earnings count."),
        new("Complete Aid Missions","MissionIcons_Altruism",3000,2,Undermining,"Altruism","Complete aid missions in Undermining systems.",
            "Complete aid missions ({0}) in Undermining systems.","Turn in credit donation missions in a system of another power."),
        new("Commit Crimes","MissionIcons_Piracy",2000,5,Undermining,"Crime","Commit crimes in Undermining systems.",
            "Commit crimes ({0}) in Undermining systems.","Commit crimes in a system of another power."),
        new("Power Kills","MissionIcons_Massacre",3200,5,Undermining,"Power Kills","Kill agents of other powers in Undermining systems.",
            "Kill agents of other powers ({0}) in Undermining systems.","Kill personnel pledged to another power in a system of that power."),
    ];
    internal const string TransportActivity="Transport Powerplay Commodities";
    /// <summary>The captured kinds (twice as likely in a draw).</summary>
    private static readonly string[] Captured=["Sell exotic goods","Bounty Hunting","Scan Ships and Wakes","Hand in salvage",TransportActivity];

    /// <summary>
    /// The turn's set (§0 D15, POLICY, deterministic per power and turn): one Acquisition, two Reinforcement and two Undermining kinds; a captured
    /// kind is twice as likely in each draw, and "Transport Powerplay Commodities" (the Power Contact kind) is always one of the two Undermining kinds.
    /// </summary>
    internal static IReadOnlyList<Kind> Active(uint power,int turn)
    {
        if(NativePowerplayPolicy.Current.TrialAssignments)return LocalDraw;
        var hash=unchecked(power*2654435761u^(uint)turn*40503u);
        uint Next(){hash=unchecked(hash*1103515245u+12345u);return hash>>8;}
        Kind Pick(IReadOnlyList<Kind> pool)
        {
            var weighted=pool.SelectMany(kind=>Captured.Contains(kind.Activity)?new[]{kind,kind}:new[]{kind}).ToArray();
            return weighted[(int)(Next()%(uint)weighted.Length)];
        }
        var acquisition=Kinds.Where(kind=>kind.SystemType==Acquisition).ToList();
        var reinforcement=Kinds.Where(kind=>kind.SystemType==Reinforcement).ToList();
        var undermining=Kinds.Where(kind=>kind.SystemType==Undermining&&kind.Activity!=TransportActivity).ToList();
        var chosenAcquisition=Pick(acquisition);
        var first=Pick(reinforcement);reinforcement.Remove(first);
        // Transport first: an older ledger with four stored kinds gets the Power Contact kind as its fifth.
        return [Find(TransportActivity),chosenAcquisition,first,Pick(reinforcement),Pick(undermining)];
    }
    internal const string CompleteText="Well done! You completed this assignment for your power.";
    /// <summary>POLICY leaderboard tiers: merits earned this turn at which tier 1..10 starts (official tier rule unresolved).</summary>
    internal static readonly long[] TierMerits=[1,1000,2500,5000,10_000,20_000,40_000,80_000,160_000,320_000];

    /// <summary>
    /// The Powerplay control of a system: power id 0 = a known system no power controls; null = no local data (nothing counts).
    /// <paramref name="Powers"/>: the known power ids the economy pack lists as present in an uncontrolled system (the journal's
    /// Powers); activity merits (NativePowerplayMerits) count Acquisition only where the pledged power is present. Null = none listed.
    /// </summary>
    internal readonly record struct Control(uint PowerId,IReadOnlyCollection<uint>? Powers=null,string? State=null);

    /// <summary>The control of a system from its pack row: a controlled state (Exploited, Fortified, Stronghold) of a power without a known id is unknown (null), never "no power"; otherwise power id 0 with the known powers the pack lists as present (Acquisition for activity merits).</summary>
    internal static Control? ControlOf(Economy.SystemEconomy economy)
    {
        if(Economy.StarsystemProfile.PowerStates.ContainsKey(economy.PowerState))
            return Economy.StarsystemProfile.PowerIds.TryGetValue(economy.ControllingPower,out var id)
                ?new(id,null,Economy.StarsystemProfile.PowerStates.Keys.First(key=>string.Equals(key,economy.PowerState,StringComparison.OrdinalIgnoreCase))):null;
        return new(0,economy.Powers.Select(name=>Economy.StarsystemProfile.PowerIds.TryGetValue(name,out var present)?present:0u).Where(present=>present!=0).Distinct().ToArray());
    }

    internal static int Turn(long now)=>now<TurnAnchor?AnchorTurn-1-(int)((TurnAnchor-now-1)/TurnSeconds):AnchorTurn+(int)((now-TurnAnchor)/TurnSeconds);
    /// <summary>The weekly tick (Thursday 07:00 UTC) that started the turn containing <paramref name="now"/>: TurnStart(now) &lt;= now &lt; TurnStart(now)+TurnSeconds.</summary>
    internal static long TurnStart(long now)=>TurnAnchor+(long)(Turn(now)-AnchorTurn)*TurnSeconds;

    /// <summary>
    /// A commander counts as pledged only when the stored power is in the served powers/list catalogue (<paramref name="served"/>,
    /// NativePowerplayDigestServices.Serves): POLICY, so the client is never told it is pledged to a power its catalogue lacks.
    /// </summary>
    internal static bool Pledged(AccountState account,Func<uint,bool> served)=>account.NativePowerplay is {PowerId:>0} ledger&&served(ledger.PowerId);

    /// <summary>Brings the ledger to the current turn: a new turn resets merits this turn and reissues every assignment; a missing kind is issued.</summary>
    private static readonly Kind[] LocalDraw=[
        Find(TransportActivity) with{Target=1,SystemType=Reinforcement,Name="Collect supplies for your Power.",
            Objective="Collect Power commodities ({0} t) in a Stronghold.",Description="Collect one tonne of any of your Power's commodities from a Power Contact in its Stronghold. No delivery is required."},
        Find("Sell Large Profits") with{Target=1,SystemType=Reinforcement,Name="Make a trade profit in a Reinforcement system.",
            Objective="Earn a trading profit ({0} CR) in a Reinforcement system.",Description="Buy goods and sell them at a profit on the open market in a system controlled by your Power."},
        Find("Scan Ships and Wakes") with{Target=1},
        Find("Bounty Hunting") with{Target=1},
        Find("Sell Mined Resources") with{Target=1,SystemType=Reinforcement,Name="Supply minerals or metals to a Reinforcement system.",
            Objective="Sell minerals or metals ({0} t) in a Reinforcement system.",Description="Sell one tonne of minerals or metals at a market in a system controlled by your Power."}
    ];

    internal static bool LocalKind(string activity)=>LocalDraw.Any(kind=>kind.Activity==activity);
    private static Kind Definition(NativePowerplayAssignment row)=>
        row.LocalTrial?LocalDraw.Single(kind=>kind.Activity==row.Activity):Find(row.Activity);

    internal static void Refresh(AccountState account,long now)
    {
        var ledger=account.NativePowerplay??=new();
        if(ledger.PowerId==0){ledger.Assignments.Clear();return;}
        var turn=Turn(now);
        if(ledger.Turn!=turn)
        {
            // The ended turn's merits become last turn's only when it is the turn just before; a gap of a whole turn means none.
            ledger.MeritsLastTurn=ledger.Turn==turn-1?ledger.MeritsThisTurn:0;
            ledger.Turn=turn;ledger.MeritsThisTurn=0;ledger.Assignments.Clear();ledger.Race=null;
        }
        var local=NativePowerplayPolicy.Current.TrialAssignments;
        if(local)
        {
            // Only the previous one-credit test goal is retired. Preserve regular progress.
            ledger.Assignments.RemoveAll(row=>row.Activity=="Hand in Exploration Data"&&row.Target==1&&row.Current==0&&!row.LocalTrial);
            foreach(var row in ledger.Assignments)
                if(row.Target==1&&LocalKind(row.Activity))row.LocalTrial=true;
        }
        foreach(var kind in Active(ledger.PowerId,turn))
            if(!ledger.Assignments.Any(value=>value.Activity==kind.Activity)&&ledger.Assignments.Count<MaximumAssignments)
                ledger.Assignments.Add(new(){Id=++ledger.NextId,Activity=kind.Activity,Turn=turn,Target=kind.Target,LocalTrial=local});
    }

    /// <summary>Merits earned this turn as of <paramref name="now"/> (0 once the stored turn is over).</summary>
    internal static long MeritsThisTurn(AccountState account,long now,Func<uint,bool> served)=>Pledged(account,served)&&account.NativePowerplay.Turn==Turn(now)?account.NativePowerplay.MeritsThisTurn:0;
    /// <summary>
    /// Merits earned in the turn before the one containing <paramref name="now"/> (commander/reputation meritsLastTurn; EVIDENCE: the
    /// official header carried the previous week's total there after each weekly tick). Read without refreshing the ledger.
    /// </summary>
    internal static long MeritsLastTurn(AccountState account,long now,Func<uint,bool> served)
    {
        if(!Pledged(account,served))return 0;
        var ledger=account.NativePowerplay;var turn=Turn(now);
        return ledger.Turn==turn?ledger.MeritsLastTurn:ledger.Turn==turn-1?ledger.MeritsThisTurn:0;
    }

    internal static NativeDataReply Assignments(AccountState account,long now,Func<uint,bool> served,NativePowerplayCatalogue? catalogue=null)
    {
        var assignments=new JsonArray();
        if(Pledged(account,served))
        {
            Refresh(account,now);
            foreach(var row in account.NativePowerplay.Assignments)
            {
                var kind=Definition(row);
                assignments.Add(new JsonObject
                {
                    ["id"]=row.Id,["icon"]=kind.Icon,["merits"]=NativePowerplayMerits.WithRate(kind.Merits,NativePowerplayPolicy.Current.MeritRate),
                    ["turn"]=row.Turn,["targetSystemAddress"]=0,["handInSystemAddress"]=0,
                    ["targetSystemType"]=kind.SystemType,["handInSystemType"]=kind.SystemType,["assignmentName"]=kind.Name,["assignmentType"]=kind.Type,
                    ["assignmentObjectiveText"]=string.Format(CultureInfo.InvariantCulture,kind.Objective,row.Target.ToString("N0",CultureInfo.InvariantCulture)),
                    ["assignmentCompleteText"]=CompleteText,["assignmentDescriptionText"]=kind.Description,["assignmentAction"]=kind.SystemType,
                    ["assignmentActivity"]=kind.Activity,["targetSystemName"]=null,["handInSystemName"]=null,
                    // EVIDENCE (capture full-20261105-015004): the transport kind's itemName is the power's undermining commodity symbol.
                    ["itemName"]=row.Activity==TransportActivity&&!row.LocalTrial?Symbol(catalogue,account.NativePowerplay.PowerId):"",
                });
            }
        }
        // POLICY: no highlighted systems (the official choice of three attacking and three defending systems is unresolved).
        return NativeDataReply.Json(new JsonObject{["activeAssignments"]=assignments,["highlightedSystems"]=new JsonObject{["attacking"]=new JsonArray(),["defending"]=new JsonArray()}});
    }

    internal static NativeDataReply Progress(AccountState account,long now,Func<uint,bool> served)
    {
        var assignments=new JsonArray();
        if(Pledged(account,served))
        {
            Refresh(account,now);
            foreach(var row in account.NativePowerplay.Assignments)
                assignments.Add(new JsonObject{["id"]=row.Id,["targetState"]=row.Target,["currentState"]=row.Current});
        }
        return NativeDataReply.Json(new JsonObject{["activeAssignments"]=assignments});
    }

    /// <summary>
    /// The commander's own standing plus a private three-pilot table for pledged 4.5 accounts. No
    /// unlocked rewards; tier = the TierMerits bracket of the merits earned this turn (0 without any), progress = percent towards the next bracket.
    /// </summary>
    internal static NativeDataReply Leaderboard(AccountState account,long now,Func<uint,bool> served,NativePowerplayRanks.Table? ranks=null)
    {
        var merits=MeritsThisTurn(account,now,served);
        var tier=TierMerits.Count(value=>merits>=value);
        var progress=tier==0||tier==TierMerits.Length?0:(int)((merits-TierMerits[tier-1])*100/(TierMerits[tier]-TierMerits[tier-1]));
        return NativeDataReply.Json(new JsonObject{["progress"]=progress,["rewardsUnlocked"]=new JsonArray(),["tier"]=tier,["topTen"]=NativePowerplayRace.Board(account,now,served,ranks)});
    }

    /// <summary>The catalogue's symbol (game case) of the power's undermining commodity, or "".</summary>
    private static string Symbol(NativePowerplayCatalogue? catalogue,uint power)
    {
        if(catalogue?.Powers.GetValueOrDefault(power)?.Undermining is not {} symbol)return "";
        return Economy.EconomyReference.BundledNative.Values.FirstOrDefault(info=>string.Equals(info.Name,symbol,StringComparison.OrdinalIgnoreCase))?.Name??symbol;
    }

    internal static Kind Find(string activity)=>Kinds.FirstOrDefault(kind=>kind.Activity==activity)??throw new InvalidDataException("Unknown Powerplay assignment kind.");

    /// <summary>State before a dispatch on a tracked route: the bounty voucher total (npc/kill credits the difference), the balance (exploration
    /// earnings) and whether a crime uid was already recorded (a retransmitted crime/commit counts once).</summary>
    internal sealed record Mark(long BountyVouchers,long Credits=0,bool CrimeSeen=false);

    internal static Mark? Before(AccountState account,string path,Func<uint,bool> served,IReadOnlyDictionary<string,string>? query=null)=>
        Pledged(account,served)&&path is NativeCombatServices.Kill or NativeMarketServices.TradePath or ScanPath or NativeCombatServices.Crime or NativeCrime2Services.Commit
            or NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell
        ?new(account.NativeCombat.Vouchers.Where(value=>value.Type=="bounty").Sum(value=>value.Value),account.Commander.Credits,
            path==NativeCombatServices.Crime&&NativeCombatServices.CrimeReplay(account.NativeCombat,query)):null;
    internal const string ScanPath="/2.0/elite/powerplay2/ship/scan";

    /// <summary>A market sale's kinds (POLICY): Salvage category → "Hand in salvage", a commodity not created anywhere (rare) → "Sell exotic goods",
    /// Minerals or Metals → "Sell Mined Resources" (units); the committed sale's profit → "Sell Large Profits" (credits).</summary>
    private static IEnumerable<(string Activity,long Amount)> Sale(IReadOnlyDictionary<string,string> query,NativeBgsServices.Sale? sale)
    {
        if(!uint.TryParse(query.GetValueOrDefault("commodityId"),NumberStyles.None,CultureInfo.InvariantCulture,out var commodity)
            ||!long.TryParse(query.GetValueOrDefault("qty"),NumberStyles.None,CultureInfo.InvariantCulture,out var quantity)
            ||!EconomyReference.BundledNative.TryGetValue(commodity,out var info))yield break;
        var category=info.Category.Trim();
        if(string.Equals(category,"Salvage",StringComparison.OrdinalIgnoreCase))yield return ("Hand in salvage",quantity);
        else if(!info.CreatedAnywhere)yield return ("Sell exotic goods",quantity);
        if(string.Equals(category,"Minerals",StringComparison.OrdinalIgnoreCase)||string.Equals(category,"Metals",StringComparison.OrdinalIgnoreCase))
            yield return ("Sell Mined Resources",quantity);
        if(sale is {BlackMarket:false,SearchRescue:false} sold&&sold.Revenue>sold.Cost)yield return ("Sell Large Profits",sold.Revenue-sold.Cost);
    }

    /// <summary>
    /// Progress from a succeeded dispatch, one source per kind (POLICY): market sales (see <see cref="Sale"/>); bounty value newly credited by npc/kill →
    /// "Bounty Hunting"; powerplay2/ship/scan → "Scan Ships and Wakes" (one per scan, the scan's systemAddr); survey sell/multisell earnings →
    /// "Hand in Exploration Data"; a newly recorded crime/commit uid → "Commit Crimes", and an onFoot_murder naming another known power → "Power Kills".
    /// The class of the system (the commander's after the dispatch, or the scanned one) must be the kind's (NativePowerplayMerits.Classify: one rule
    /// for merits and assignments, §0, critique 4). Never throws and never changes the reply.
    /// </summary>
    internal static void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,Mark? mark,
        ulong current,Func<ulong,Control?> control,long now,NativeBgsServices.Sale? sale=null)
    {
        if(mark is null||reply.Status is <200 or >=300||account.NativePowerplay is not {PowerId:>0} ledger)return;
        try
        {
            var credits=new List<(string Activity,long Amount)>();var system=current;
            switch(path)
            {
                case ScanPath when ulong.TryParse(query.GetValueOrDefault("systemAddr"),NumberStyles.None,CultureInfo.InvariantCulture,out var scanned):
                    system=scanned;credits.Add(("Scan Ships and Wakes",1));break;
                case NativeCombatServices.Kill:
                    credits.Add(("Bounty Hunting",account.NativeCombat.Vouchers.Where(value=>value.Type=="bounty").Sum(value=>value.Value)-mark.BountyVouchers));break;
                case NativeMarketServices.TradePath when query.GetValueOrDefault("transactionType")=="sell":credits.AddRange(Sale(query,sale));break;
                case NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell:
                    credits.Add(("Hand in Exploration Data",account.Commander.Credits-mark.Credits));break;
                case NativeCrime2Services.Commit when reply.CrimeBooked is {} booking&&booking.System==current:
                    credits.Add(("Commit Crimes",1));
                    if(booking.RivalKill(ledger.PowerId))credits.Add(("Power Kills",1));
                    break;
                case NativeCombatServices.Crime when !mark.CrimeSeen&&query.GetValueOrDefault("uid") is {} uid&&account.NativeCombat.RecentCrimes.Contains(uid):
                    credits.Add(("Commit Crimes",1));
                    if(string.Equals(query.GetValueOrDefault("crimeType"),"onFoot_murder",StringComparison.OrdinalIgnoreCase)
                        &&uint.TryParse(query.GetValueOrDefault("powerId"),NumberStyles.None,CultureInfo.InvariantCulture,out var power)
                        &&power!=ledger.PowerId&&PowerIds.Contains(power))credits.Add(("Power Kills",1));
                    break;
            }
            if(system==0||credits.Count==0)return;
            var type=NativePowerplayMerits.Classify(ledger.PowerId,control(system));
            foreach(var (activity,amount) in credits)if(amount>0)Advance(account,activity,amount,type,now);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.observe.failed","Powerplay assignment progress was not recorded.",exception:error);
        }
    }

    private static string? TypeName(NativePowerplayMerits.Class type)=>type switch
    {
        NativePowerplayMerits.Class.Acquisition=>Acquisition,NativePowerplayMerits.Class.Reinforcement=>Reinforcement,NativePowerplayMerits.Class.Undermining=>Undermining,_=>null,
    };

    /// <summary>
    /// Advances the active assignment of <paramref name="activity"/> by <paramref name="amount"/> when the system class matches the kind's. A completed
    /// assignment awards its merits once (through the single award, NativePowerplayMerits.Award), counts probation down (§0 D6) and is replaced at once
    /// by a fresh one of the same kind. Returns the merits awarded (0: none). Callers keep it inside their transaction.
    /// </summary>
    internal static long Advance(AccountState account,string activity,long amount,NativePowerplayMerits.Class type,long now)
    {
        if(amount<=0||account.NativePowerplay is not {PowerId:>0} ledger||TypeName(type) is not {} name)return 0;
        Refresh(account,now);
        var row=ledger.Assignments.FirstOrDefault(item=>item.Activity==activity);
        if(row is null||row.Current>=row.Target||Definition(row).SystemType!=name)return 0;
        row.Current=Math.Min(row.Target,row.Current+amount);
        if(row.Current<row.Target)return 0;
        var kind=Definition(row);
        if(ledger.ProbationAssignmentsLeft>0)ledger.ProbationAssignmentsLeft--;
        if(!row.LocalTrial)
        {
            ledger.Assignments.Remove(row);
            ledger.Assignments.Add(new(){Id=++ledger.NextId,Activity=kind.Activity,Turn=ledger.Turn,Target=kind.Target});
        }
        var merits=NativePowerplayMerits.Award(account,"assignment",kind.Merits,now);
        OfflineDiagnostics.Current?.Write("info","business.powerplay","powerplay.assignment.completed","A Powerplay assignment was completed; its merits were awarded.",
            new Dictionary<string,string?>{["activity"]=activity,["merits"]=merits.ToString(CultureInfo.InvariantCulture),
                ["probationLeft"]=ledger.ProbationAssignmentsLeft.ToString(CultureInfo.InvariantCulture)});
        return merits;
    }
}

/// <summary>The commander's Powerplay pledge, merits and personal assignments (NativePowerplayAssignments); older state files load an unpledged ledger.</summary>
public sealed class NativePowerplayLedger
{
    /// <summary>Pledged power id (powers/list id); 0 = not pledged.</summary>
    public uint PowerId{get;set;}
    /// <summary>Pledge time (unix seconds), as imported.</summary>
    public long JoinTime{get;set;}
    public long TotalMerits{get;set;}
    public long MeritsThisTurn{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativePowerplayRace? Race{get;set;}
    /// <summary>Merits of the turn before <see cref="Turn"/> (set when the ledger rolls to a new turn); older files: 0.</summary>
    public long MeritsLastTurn{get;set;}
    /// <summary>
    /// The highest TotalMerits this pledge has reached (NativePowerplayRanks: the power rank never drops when a kill's merits are taken back);
    /// older files: 0, read as TotalMerits.
    /// </summary>
    public long PeakMerits{get;set;}
    /// <summary>The merits the power rank is computed from: the high-water mark, never below the current total.</summary>
    internal long RankMerits=>Math.Max(PeakMerits,TotalMerits);
    /// <summary>The turn the assignments and MeritsThisTurn belong to; 0 before the first refresh.</summary>
    public int Turn{get;set;}
    /// <summary>Last issued assignment id (local, per commander).</summary>
    public long NextId{get;set;}
    public List<NativePowerplayAssignment> Assignments{get;set;}=[];
    /// <summary>Bounty merits per recent kill uid (NativePowerplayMerits), taken back if that kill's bounty is withdrawn; older files: empty.</summary>
    public List<NativePowerplayKillMerit> KillMerits{get;set;}=[];
    /// <summary>The ranks whose care package was claimed (NativePowerplayCarePackages; slot = rank), ascending; older files: none claimed.</summary>
    public List<int> ClaimedPackages{get;set;}=[];
    /// <summary>Remaining material units by rank and material id after an incomplete claim. Null in older saves.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int,Dictionary<uint,int>>? PendingPackages{get;set;}

    // ---- S1 (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0): pledge, leave, defect, probation, Power Contact. Older files: the defaults.
    // These members are repaired on use (NativePowerplayPledge.Repair), never refused at load (§0 D5).
    /// <summary>Pledge counter (the collect ledger's epoch): every in-game pledge or defect, and an import of another power, adds one.</summary>
    public int Pledges{get;set;}
    /// <summary>No pledge is accepted before this unix time (leave cooldown or defect lock; stored at the event, never shortened).</summary>
    public long CooldownUntil{get;set;}
    /// <summary>The power last left or defected from (0: none) and when.</summary>
    public uint LeftPowerId{get;set;}
    public long LeftTime{get;set;}
    /// <summary>The unix time of the last in-game (or terminal/admin) pledge, leave or defect; a later profile import keeps this ledger (§0 D4).</summary>
    public long InGameChangeAt{get;set;}
    /// <summary>Assignments still to complete before rank progress counts (0: done; only an in-game pledge sets it, §0 D6).</summary>
    public int ProbationAssignmentsLeft{get;set;}
    /// <summary>Power Contact quotas: units taken in the current window and the window's start (0: no window).</summary>
    public int CommodityQuotaUsed{get;set;}
    public long CommodityQuotaWindow{get;set;}
    public int ResourceQuotaUsed{get;set;}
    public long ResourceQuotaWindow{get;set;}
    /// <summary>Espionage data handed in during <see cref="DataHandInTurn"/> (weekly cap, §0 D12).</summary>
    public int DataHandIns{get;set;}
    public int DataHandInTurn{get;set;}
    /// <summary>Power commodities this pledge collected at a Power Contact and has not handed in yet (§0 D11), oldest first.</summary>
    public List<NativePowerplayCollect> Collected{get;set;}=[];
    internal static bool Valid(NativePowerplayLedger? ledger)=>ledger is null||ledger.Assignments is {} rows
        &&(ledger.PowerId==0||NativePowerplayAssignments.PowerIds.Contains(ledger.PowerId))&&ledger.JoinTime>=0
        &&ledger.TotalMerits is >=0 and <=NativePowerplayAssignments.MaximumMerits&&ledger.MeritsThisTurn is >=0 and <=NativePowerplayAssignments.MaximumMerits
        &&ledger.MeritsLastTurn is >=0 and <=NativePowerplayAssignments.MaximumMerits&&ledger.PeakMerits is >=0 and <=NativePowerplayAssignments.MaximumMerits
        &&ledger.Turn>=0&&NativePowerplayRace.Valid(ledger.Race)&&ledger.NextId>=0&&rows.Count<=NativePowerplayAssignments.MaximumAssignments
        &&rows.All(row=>row is not null&&row.Id is >0&&row.Id<=ledger.NextId&&NativePowerplayAssignments.Kinds.Any(kind=>kind.Activity==row.Activity)
            &&row.Target>0&&row.Current>=0&&(row.LocalTrial
                ?row.Target==1&&row.Current<=row.Target&&NativePowerplayAssignments.LocalKind(row.Activity)
                :row.Current<row.Target))
        &&rows.Select(row=>row.Activity).Distinct(StringComparer.Ordinal).Count()==rows.Count
        &&ledger.KillMerits is {} kills&&kills.Count<=NativePowerplayMerits.MaximumKillMerits
        &&kills.All(row=>row is not null&&!string.IsNullOrEmpty(row.Uid)&&row.Merits is >0 and <=NativePowerplayMerits.MaximumRecordedKill&&row.Turn>=0)
        &&kills.Select(row=>row.Uid).Distinct(StringComparer.Ordinal).Count()==kills.Count
        &&ledger.ClaimedPackages is {} claimed&&claimed.Count<=NativePowerplayRanks.MaximumRank
        &&claimed.All(rank=>rank is >=NativePowerplayCarePackages.FirstRank and <=NativePowerplayRanks.MaximumRank)&&claimed.Distinct().Count()==claimed.Count
        &&(ledger.PendingPackages is not {} pending||pending.Count<=NativePowerplayRanks.MaximumRank&&!pending.Keys.Intersect(claimed).Any()
            &&pending.All(p=>p.Key is >=NativePowerplayCarePackages.FirstRank and <=NativePowerplayRanks.MaximumRank
                &&p.Value is {Count:>0 and <=6}&&p.Value.All(m=>m.Key!=0&&m.Value is >0 and <=NativePowerplayCarePackages.FullQuantity)));
}

/// <summary>Units of one power commodity collected at a Power Contact under one pledge (NativePowerContactServices).</summary>
public sealed class NativePowerplayCollect
{
    /// <summary>The hold symbol (lower case), as the cargo row stores it.</summary>
    public string Commodity{get;set;}="";
    public ulong OriginSystem{get;set;}
    public uint OriginPowerId{get;set;}
    /// <summary>The ledger's <see cref="NativePowerplayLedger.Pledges"/> at the collect.</summary>
    public int Epoch{get;set;}
    public int Units{get;set;}
}

/// <summary>The bounty merits one kill earned (NativePowerplayMerits), kept until the kill's bounty can no longer be withdrawn.</summary>
public sealed class NativePowerplayKillMerit
{
    public string Uid{get;set;}="";
    public long Merits{get;set;}
    /// <summary>The ledger turn the merits were added to.</summary>
    public int Turn{get;set;}
}

public sealed class NativePowerplayAssignment
{
    public long Id{get;set;}
    /// <summary>The kind's captured activity token (NativePowerplayAssignments.Kinds).</summary>
    public string Activity{get;set;}="";
    public int Turn{get;set;}
    public long Target{get;set;}
    public long Current{get;set;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalTrial{get;set;}
}
