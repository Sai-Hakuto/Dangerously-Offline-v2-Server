using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>The kind of an engineer's meeting (invitation) requirement (docs/engineers/ENGINEERS-UNLOCK-SPEC.md section 3).</summary>
internal enum EngineerInviteKind{Rank,Stat,Mission,Standing}

/// <summary>
/// One ship engineer's meeting requirement in the faithful access mode. Served shapes (EVIDENCE, 131 official progression reads):
/// <c>{type:"stat",target:&lt;key&gt;,qty,progress}</c>, <c>{type:"rank",target:&lt;ladder&gt;,qty:&lt;rank&gt;,progress:&lt;percent&gt;}</c> and
/// <c>{type:"mission",target:&lt;SystemAddress string&gt;,qty:0,progress:null}</c>; member order type, target, qty, progress.
/// <see cref="Standing"/> (superpower Friendly: Turner, Fortune, Dekker) was never captured and is served as a stat with the standing as
/// progress (INFERRED). <see cref="Ladder"/> is the server ladder key (combat, trade, explore, federation, empire) of a rank invite;
/// <see cref="Faction"/> and <see cref="System"/> the inviting faction and its system of a mission invite (D6), or the superpower id (2/3/5)
/// of a standing invite.
/// </summary>
internal sealed record EngineerInvite(EngineerInviteKind Kind,string Target,long Quantity,string? Ladder=null,string? Faction=null,ulong System=0,ulong Superpower=0)
{
    internal JsonObject Document(long progress)=>Kind switch
    {
        EngineerInviteKind.Mission=>new JsonObject{["type"]="mission",["target"]=Target,["qty"]=0,["progress"]=null},
        EngineerInviteKind.Rank=>new JsonObject{["type"]="rank",["target"]=Target,["qty"]=Quantity,["progress"]=progress},
        _=>new JsonObject{["type"]="stat",["target"]=Target,["qty"]=Quantity,["progress"]=progress},
    };
}

/// <summary>
/// The context an invitation needs beyond the account: faction ids by system and name (mission and standing invites), system coordinates
/// (shuttle distance) and whether a market is a surface settlement (Eleanor Bresa). Every member may be null; a missing input leaves the
/// invite unmet and is never guessed.
/// </summary>
internal sealed record NativeEngineerWorld(Func<ulong,string,ulong?>? FactionId=null,Func<ulong,(double X,double Y,double Z)?>? Coords=null,
    Func<ulong,ulong,bool?>? SurfaceMarket=null);

/// <summary>
/// Counters the faithful invitations read that no other ledger keeps (D8: a bounded store of its own, not the 512-key statistics values).
/// Keys are whitelisted (<see cref="Keys"/>); values are clamped to 0..<see cref="MaximumValue"/>; lists are bounded.
/// </summary>
public sealed class NativeEngineerCounters
{
    internal const int MaximumList=100_000;
    internal const double MaximumValue=1e12;
    /// <summary>Counter keys: mining.converted.qty (EVIDENCE key), shuttle.distance, bartender.&lt;item id&gt; and bartender.colonia.&lt;item id&gt;
    /// for the on-foot invite items, referral.&lt;engineer id&gt; (a completed on-foot referral hand-in), referral.visited.&lt;engineer id&gt; (met).</summary>
    public Dictionary<string,double> Values{get;set;}=new(StringComparer.Ordinal);
    /// <summary>Distinct markets the commander bought or sold commodities at (D4, trade.marketCount).</summary>
    public List<ulong> Markets{get;set;}=[];
    /// <summary>Distinct surface markets docked at in the Colonia system (Eleanor Bresa).</summary>
    public List<ulong> ColoniaSettlements{get;set;}=[];
    internal const string Mining="mining.converted.qty",Shuttle="shuttle.distance";
    internal static string Bartender(uint item,bool colonia)=>(colonia?"bartender.colonia.":"bartender.")+item.ToString(CultureInfo.InvariantCulture);
    internal static string Referral(uint engineer)=>"referral."+engineer.ToString(CultureInfo.InvariantCulture);
    /// <summary>The pilot has met this on-foot engineer. The name keeps the referral. prefix on purpose: an older server refuses to open a save that
    /// holds a counter outside the prefixes of <see cref="Keys"/>.</summary>
    internal static string Visited(uint engineer)=>"referral.visited."+engineer.ToString(CultureInfo.InvariantCulture);
    internal static string FactionJob(ulong system,ulong giver)=>FormattableString.Invariant($"job.{system}.{giver}");
    internal static bool Keys(string key)=>key is Mining or Shuttle||key.StartsWith("bartender.",StringComparison.Ordinal)&&key.Length<=40
        ||key.StartsWith("job.",StringComparison.Ordinal)&&key.Length<=45
        ||key.StartsWith("referral.",StringComparison.Ordinal)&&key.Length<=24;
    internal double Get(string key)=>Values.TryGetValue(key,out var value)?value:0;
    internal void Add(string key,double amount)
    {
        if(!Keys(key)||!double.IsFinite(amount)||amount<=0||!Values.ContainsKey(key)&&Values.Count>=512)return;
        Values[key]=Math.Clamp(Get(key)+amount,0,MaximumValue);
    }
    internal static bool AddTo(List<ulong> list,ulong value)
    {
        if(value==0||list.Contains(value)||list.Count>=MaximumList)return false;
        list.Add(value);return true;
    }
    internal static bool Valid(NativeEngineerCounters? counters)=>counters is null||counters.Values is not null&&counters.Values.Count<=512
        &&counters.Values.All(pair=>Keys(pair.Key)&&double.IsFinite(pair.Value)&&pair.Value is >=0 and <=MaximumValue)
        &&counters.Markets is {Count:<=MaximumList}&&counters.ColoniaSettlements is {Count:<=MaximumList};
}

/// <summary>
/// The invitations of the faithful access mode: the ship table (<see cref="Ship"/>), the on-foot table (<see cref="OnFoot"/>) and how each
/// is measured against the commander's state (<see cref="Measure"/>). Spec: docs/engineers/ENGINEERS-UNLOCK-SPEC.md sections 2-4.
/// </summary>
internal static class NativeEngineerInvites
{
    // ---------------------------------------------------------------- systems (EVIDENCE: captured mission invite targets and workshop systems)
    internal const ulong Yoru=6131367744226,Eurybia=1458309141194,Sirius=121569805492,Colonia=3238296097059;
    /// <summary>EVIDENCE: Liz Ryder's captured invite target is Eurybia's address with bit 56 set; it is served verbatim and matched by the
    /// system bits (<see cref="Economy.FactionIdentity.SystemMask"/>).</summary>
    internal const string RyderTarget="72059052347069130";

    private static EngineerInvite Rank(string target,string ladder,int rank)=>new(EngineerInviteKind.Rank,target,rank,Ladder:ladder);
    private static EngineerInvite Stat(string key,long quantity)=>new(EngineerInviteKind.Stat,key,quantity);
    private static EngineerInvite Mission(string target,ulong system,string faction)=>new(EngineerInviteKind.Mission,target,0,Faction:faction,System:system);
    private static EngineerInvite Standing(string key,ulong superpower)=>new(EngineerInviteKind.Standing,key,(long)FriendlyStanding,Superpower:superpower);
    /// <summary>The Friendly band edge (NativeReputationServices.Band).</summary>
    internal const double FriendlyStanding=35,UnfriendlyStanding=-35;

    /// <summary>Stat keys. EVIDENCE: trade.marketCount, mining.converted.qty. The others are INFERRED names (the client stores the target as a string).</summary>
    internal const string MarketCount="trade.marketCount",BlackMarketCount="trade.blackMarketCount",DistanceFromStart="exploration.distanceFromStart",
        BountyCount="combat.bountyCount",BondCount="combat.bondCount",MiningKey=NativeEngineerCounters.Mining;

    /// <summary>
    /// Ship engineers' meeting requirements (section 3.1). Rank numbers are the client's 0-based ladders; the meeting texts are the served
    /// engineer list's Prerequisite / History_Invited (STATIC) and agree with WEB.
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint,EngineerInvite> Ship=new Dictionary<uint,EngineerInvite>
    {
        [300100]=Rank("Explore","explore",2),            // Felicity Farseer: Scout
        [300160]=Stat(DistanceFromStart,300),            // Elvira Martuuk
        [300180]=Stat(BlackMarketCount,5),               // The Dweller
        [300080]=Mission(RyderTarget,Eurybia,"Eurybia Blue Mafia"),
        [300260]=Stat(BountyCount,15),                   // Tod McQuinn
        [300120]=Stat(MarketCount,50),                   // Lei Cheung (EVIDENCE shape)
        [300150]=Rank("Explore","explore",3),            // Marsha Hicks: Surveyor (History_Invited)
        [300050]=Mission("6131367744226",Yoru,"Party of Yoru"),
        [300200]=Mission("121569805492",Sirius,"Sirius Corporation"),
        [300280]=Mission("3238296097059",Colonia,"Colonia Council"),
        [300090]=Rank("Empire","empire",1),              // Hera Tani: Outsider
        [300290]=Rank("Trade","trade",3),                // Etienne Dorn: Dealer
        [300210]=Stat(MiningKey,500),                    // Selene Jean (EVIDENCE shape)
        [300130]=Rank("Combat","combat",4),              // Petra Olmanova: Expert (EVIDENCE shape)
        [300250]=Stat(BondCount,50),                     // Juri Ishmaak
        [300000]=Rank("Trade","trade",4),                // Didi Vatermann: Merchant
        [300010]=Standing("reputation.alliance",Economy.FactionIdentity.Alliance),
        [300030]=Rank("Combat","combat",3),              // Broo Tarquin: Competent
        [300270]=Standing("reputation.empire",Economy.FactionIdentity.Empire),
        [300040]=Rank("Federation","federation",3),      // The Sarge: Midshipman
        [300140]=Standing("reputation.federation",Economy.FactionIdentity.Federation),
        [300110]=Rank("Explore","explore",3),            // Ram Tah: Surveyor
        [300220]=Stat(DistanceFromStart,5000),           // Professor Palin
        [300230]=Rank("Combat","combat",6),              // Lori Jameson: Dangerous (5 is Master)
        [300300]=Stat(DistanceFromStart,5000),           // Chloe Sedesi
    };

    /// <summary>
    /// The measured progress and whether the invite is met. Rank: EVIDENCE calibration (Petra Olmanova 92..96 against journal Combat 3 at
    /// 85..90%): progress = floor(100 x cumulative ladder points / the points of the target rank), met at rank >= qty. Stat: the counter.
    /// Mission: eligible work for the inviting faction in its system. Progress is not served (null). Standing: the superpower
    /// value, floored, 0 when negative; met at >= 35.
    /// </summary>
    internal static (long Progress,bool Met) Measure(AccountState account,EngineerInvite invite,NativeEngineerWorld world)
    {
        switch(invite.Kind)
        {
            case EngineerInviteKind.Rank:
            {
                var ladder=invite.Ladder??"";
                var rank=Math.Max(0,account.NativeProfile.Ranks.GetValueOrDefault(ladder));
                var fraction=account.NativeProfile.RankProgress.GetValueOrDefault(ladder);
                if(!double.IsFinite(fraction))fraction=0;
                if(rank>=invite.Quantity)return (100,true);
                return (RankPercent(ladder,rank,Math.Clamp(fraction,0,1),(int)invite.Quantity),false);
            }
            case EngineerInviteKind.Mission:
            {
                var current=account.NativeSave?.Profile.CurrentSystem??0;
                var here=current!=0&&(current&Economy.FactionIdentity.SystemMask)==(invite.System&Economy.FactionIdentity.SystemMask);
                if(!here)return (0,false);
                var faction=invite.Faction is {} name?world.FactionId?.Invoke(invite.System,name):null;
                return (0,faction is {} id&&account.NativeEngineering.Counters.Get(NativeEngineerCounters.FactionJob(invite.System,id))>0);
            }
            case EngineerInviteKind.Standing:
            {
                var value=NativeReputationServices.Value(account,invite.Superpower);
                return ((long)Math.Max(0,Math.Floor(value)),value>=FriendlyStanding);
            }
            default:
            {
                var value=Stat(account,invite.Target);
                return ((long)Math.Min(Math.Floor(value),long.MaxValue/2),value>=invite.Quantity);
            }
        }
    }

    // Only completed work counts. Record the giver's ID, not its localized display name.
    // The progression read resolves the exact faction using the same world data as the board.
    internal static void RecordFactionJob(AccountState account,ulong origin,ulong giver)
    {
        var system=origin&Economy.FactionIdentity.SystemMask;
        if(system is not (Eurybia or Yoru or Sirius or Colonia)||giver==0)return;
        var required=system==Eurybia?NativeReputationServices.CordialEdge:FriendlyStanding;
        if(NativeReputationServices.Value(account,giver)<required)return;
        var counters=account.NativeEngineering.Counters;
        var key=NativeEngineerCounters.FactionJob(system,giver);
        if(counters.Get(key)==0)counters.Add(key,1);
    }

    /// <summary>The cumulative-points percent toward <paramref name="target"/> on the server ladder (NativeRankPolicy.Default spans), 0..99.</summary>
    internal static long RankPercent(string ladder,int rank,double fraction,int target)
    {
        if(target<=0||rank>=target)return 100;
        if(!NativeRankPolicy.Default.Ladders.TryGetValue(ladder,out var definition))return 0;
        double before=0,needed=0;
        for(var step=0;step<target;step++){var span=definition.Span(step);needed+=span;if(step<rank)before+=span;}
        before+=fraction*definition.Span(rank);
        return needed<=0?0:Math.Clamp((long)Math.Floor(100*before/needed),0,99);
    }

    /// <summary>A stat counter's value: the engineer counters (D8) or the commander statistics ledger, which already counts it.</summary>
    internal static double Stat(AccountState account,string key)
    {
        var counters=account.NativeEngineering.Counters;var statistics=account.NativeStatistics;
        return key switch
        {
            // D4: markets bought or sold at here, plus the markets the statistics ledger already counted (sales) before the counter existed.
            MarketCount=>statistics is {Markets.Count:>0}?counters.Markets.Union(statistics.Markets).Count():counters.Markets.Count,
            BlackMarketCount=>statistics?.BlackMarkets.Count??0,
            DistanceFromStart=>statistics?.Get("Exploration/Greatest_Distance_From_Start")??0,
            BountyCount=>statistics?.Get("Combat/Bounties_Claimed")??0,
            BondCount=>statistics?.Get("Combat/Combat_Bonds")??0,
            _=>counters.Get(key),
        };
    }

    // ---------------------------------------------------------------- on-foot engineers (section 3.2)

    /// <summary>
    /// One on-foot engineer. Identity, market, invite total and referral are EVIDENCE (captured rows); the meeting rule is the client's own
    /// localisation (humanoidengineer_&lt;slug&gt;_history_invited, STATIC) measured by <see cref="Progress"/>. <see cref="Referral"/> is the
    /// item the engineer asks for and <see cref="Introduces"/> the engineer the hand-in makes known (with its face).
    /// </summary>
    internal sealed record OnFootEngineer(uint Id,string Name,ulong MarketId,string MarketName,bool KnownAtStart,long Total,
        Func<AccountState,NativeEngineerWorld,long> Progress,uint Referral=0,int ReferralQuantity=0,uint Introduces=0,string Face="",uint[]? ReferredBy=null);

    // On-foot item ids (staged resources/microresources, EVIDENCE names; GeneticSample is "Biological Sample" in the client localisation).
    internal const uint OpinionPolls=128972342,SmearCampaignPlans=128972367,MultimediaEntertainment=128972337,ClassicEntertainment=128972298,CatMedia=128972291,
        GeneticSample=128961564,EmployeeGeneticData=128972309,GeneticResearch=128972321,CulinaryRecipes=128972304,CocktailRecipes=128972299;
    /// <summary>The bartender items an on-foot invitation counts (only these are kept per item, so the counter store stays small).</summary>
    internal static readonly IReadOnlySet<uint> CountedItems=new HashSet<uint>{OpinionPolls,SmearCampaignPlans,MultimediaEntertainment,ClassicEntertainment,CatMedia,
        GeneticSample,EmployeeGeneticData,GeneticResearch,CulinaryRecipes,CocktailRecipes};
    private static long Sold(AccountState account,bool colonia,params uint[] items)=>(long)items.Sum(item=>account.NativeEngineering.Counters.Get(NativeEngineerCounters.Bartender(item,colonia)));
    private static long Referred(AccountState account,uint engineer)=>ReferralDone(account,engineer)?1:0;
    /// <summary>The engineer's referral hand-in is complete: the counter (a hand-in here) or a stored row whose collected quantity reached the
    /// total (an imported row).</summary>
    internal static bool ReferralDone(AccountState account,uint engineer)
    {
        if(account.NativeEngineering.Counters.Get(NativeEngineerCounters.Referral(engineer))>0)return true;
        return FindOnFoot(engineer) is {Referral:not 0} row&&account.NativeEngineering.OnFootEngineers?[engineer.ToString(CultureInfo.InvariantCulture)] is JsonObject stored
            &&Number(stored["referral"]?["microresourceCollectedQuantity"])>=row.ReferralQuantity;
    }
    private static long Faction(AccountState account,NativeEngineerWorld world,ulong system,string name,bool friendly)
    {
        if(world.FactionId?.Invoke(system,name) is not {} id)return 0;
        var value=NativeReputationServices.Value(account,id);
        return (friendly?value>=FriendlyStanding:value<=UnfriendlyStanding)?1:0;
    }

    internal const uint Jude=400001,Domino=400002,Hero=400003,Kit=400004,Wellington=400005,Terra=400006,Uma=400007,Oden=400008,Yarden=400009,
        Baltanos=400010,Bresa=400011,Dayette=400012,YiShen=400013;
    internal static readonly IReadOnlyList<OnFootEngineer> OnFoot=
    [
        // The supported offline download (80033) needs a reactor restart. Count its paid hand-in once.
        new(Jude,"Jude Navarro",128972903,"Marshall's Drift",true,10,(account,_)=>account.NativeEngineering.Completions("OnFootHackDownloadOffline"),
            128962315,5,Terra,"EngNew03_PlayerAvatar_Female"),
        new(Domino,"Domino Green",128973159,"The Jackrabbit",true,100,(account,_)=>(long)Math.Floor(account.NativeEngineering.Counters.Get(NativeEngineerCounters.Shuttle)),
            128962607,5,Kit,"EngNew02_PlayerAvatar_Male"),
        new(Hero,"Hero Ferrari",128973415,"Nevermore Terrace",true,10,(account,_)=>(long)(account.NativeStatistics?.Get("Combat/ConflictZone_Total")??0),
            128972364,5,Wellington,"EngNew04_PlayerAvatar_Male"),
        new(Kit,"Kit Fowler",128973671,"The Last Call",false,5,(account,_)=>Sold(account,false,OpinionPolls),128962610,5,Yarden,"EngNew05_PlayerAvatar_Female",[Domino]),
        new(Wellington,"Wellington Beck",128973927,"Beck Facility",false,15,(account,_)=>Sold(account,false,MultimediaEntertainment,ClassicEntertainment,CatMedia),
            128962602,5,Uma,"EngNew04_PlayerAvatar_Female",[Hero]),
        new(Terra,"Terra Velasquez",128974183,"Rascal's Choice",false,6,(account,_)=>account.NativeEngineering.Completions("OnFootHeist"),
            128972317,15,Oden,"EngNew03_PlayerAvatar_Male",[Jude]),
        new(Uma,"Uma Laszlo",128974439,"Laszlo's Resolve",false,1,(account,world)=>Faction(account,world,Sirius,"Sirius Corporation",friendly:false),ReferredBy:[Wellington]),
        new(Oden,"Oden Geiger",128974695,"Ankh's Promise",false,20,(account,_)=>Sold(account,false,GeneticSample,EmployeeGeneticData,GeneticResearch),ReferredBy:[Terra]),
        new(Yarden,"Yarden Bond",128974951,"Salamander Bank",false,5,(account,_)=>Sold(account,false,SmearCampaignPlans),ReferredBy:[Kit]),
        new(Baltanos,"Baltanos",128986843,"The Divine Apparatus",true,1,(account,world)=>Faction(account,world,Colonia,"Colonia Council",friendly:true),
            128972316,10,YiShen,"EngNPC14_PlayerAvatar_Male"),
        new(Bresa,"Eleanor Bresa",128987099,"Bresa Modifications",true,5,(account,_)=>account.NativeEngineering.Counters.ColoniaSettlements.Count,
            128972305,10,YiShen,"EngNPC14_PlayerAvatar_Male"),
        new(Dayette,"Rosa Dayette",128986587,"Rosa's Shop",true,10,(account,_)=>Sold(account,true,CulinaryRecipes,CocktailRecipes),
            128972331,10,YiShen,"EngNPC14_PlayerAvatar_Male"),
        new(YiShen,"Yi Shen",128987355,"Eidolon Hold",false,3,(account,_)=>Referred(account,Baltanos)+Referred(account,Bresa)+Referred(account,Dayette),
            ReferredBy:[Baltanos,Bresa,Dayette]),
    ];
    internal static OnFootEngineer? FindOnFoot(uint id)=>OnFoot.FirstOrDefault(row=>row.Id==id);
    /// <summary>
    /// The modification names each on-foot engineer offers, from the served engineer definitions (crafting/engineer/list, EVIDENCE:
    /// onfootengineers[id].onfootengineer.modifications{personasuit,personaweapon}). An engineer without that member is left out (not checked).
    /// </summary>
    internal static IReadOnlyDictionary<uint,IReadOnlySet<string>> OnFootOffers(JsonElement root)
    {
        var output=new Dictionary<uint,IReadOnlySet<string>>();
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("onfootengineers",out var rows)||rows.ValueKind!=JsonValueKind.Object)return output;
        foreach(var row in rows.EnumerateObject())
        {
            if(!uint.TryParse(row.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||row.Value.ValueKind!=JsonValueKind.Object
                ||!row.Value.TryGetProperty("onfootengineer",out var definition)||definition.ValueKind!=JsonValueKind.Object
                ||!definition.TryGetProperty("modifications",out var kinds)||kinds.ValueKind!=JsonValueKind.Object)continue;
            var names=kinds.EnumerateObject().Where(kind=>kind.Value.ValueKind==JsonValueKind.Object).SelectMany(kind=>kind.Value.EnumerateObject()).Select(item=>item.Name).ToHashSet(StringComparer.Ordinal);
            if(names.Count>0)output[id]=names;
        }
        return output;
    }

    /// <summary>
    /// The invitation letter in the served engineer definitions (EVIDENCE: InvitationTitle and InvitationMessage in all 25 ship and 13 on-foot rows): the
    /// sender is the row's display name (Name, on-foot rows only), else its name. Null when the row or a text is missing.
    /// </summary>
    internal static (string From,string Subject,string Body)? Invitation(JsonElement root,uint engineer)
    {
        if(root.ValueKind!=JsonValueKind.Object)return null;
        foreach(var section in new[]{"engineers","onfootengineers"})
        {
            if(!root.TryGetProperty(section,out var rows)||rows.ValueKind!=JsonValueKind.Object
                ||!rows.TryGetProperty(engineer.ToString(CultureInfo.InvariantCulture),out var row)||row.ValueKind!=JsonValueKind.Object)continue;
            string? Text(string name)=>row.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0} text?text:null;
            if((Text("Name")??Text("name")) is {} from&&Text("InvitationTitle") is {} subject&&Text("InvitationMessage") is {} body)return (from,subject,body);
        }
        return null;
    }

    /// <summary>The captured on-foot row, member order engineer, invite, [referral], firstVisit, progression (EVIDENCE).</summary>
    internal static JsonObject OnFootRow(OnFootEngineer engineer,string word,long progress,long collected,bool firstVisit=false)
    {
        var row=new JsonObject
        {
            ["engineer"]=new JsonObject{["id"]=engineer.Id.ToString(CultureInfo.InvariantCulture),["name"]=engineer.Name,["market_id"]=engineer.MarketId,["market_name"]=engineer.MarketName},
            ["invite"]=new JsonObject{["progressTotal"]=engineer.Total,["progress"]=progress},
        };
        if(engineer.Referral!=0)row["referral"]=new JsonObject{["type"]="microresource",["microresourceId"]=engineer.Referral,
            ["microresourceTotalQuantity"]=engineer.ReferralQuantity,["microresourceCollectedQuantity"]=collected,
            ["introduce"]=new JsonObject{["vendor_id"]=engineer.Introduces,["threshold"]="ranked",["vendor_face"]=engineer.Face}};
        row["firstVisit"]=firstVisit;
        row["progression"]=new JsonArray(JsonValue.Create(word));
        return row;
    }
    /// <summary>The first progression word of a stored on-foot row (lower case), or "" when absent.</summary>
    internal static string Word(JsonObject? row)=>row?["progression"] is JsonArray list&&list.Count>0&&list[0] is JsonValue value&&value.GetValueKind()==JsonValueKind.String
        ?value.GetValue<string>().ToLowerInvariant():"";
    internal static long Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<long>(out var number)?number
        :node is JsonValue real&&real.GetValueKind()==JsonValueKind.Number&&real.TryGetValue<double>(out var d)&&double.IsFinite(d)?(long)d:0;
}
