using System.Globalization;
using DangerouslyOffline.Client;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>Server-side engineer progression and pinned blueprints (not part of the savegame); older state files load an empty ledger.</summary>
public sealed class NativeEngineeringLedger
{
    public List<NativeEngineerProgress> Engineers{get;set;}=[];
    public List<NativeEngineeringPin> Pins{get;set;}=[];
    /// <summary>
    /// The imported on-foot engineer rows (captured onfootengineers object, keyed by engineer.id, carried verbatim). The progression
    /// snapshot is a full replacement (reader 2575C40 clears its map first), so these rows are re-sent on every GET or the client
    /// would drop them. Null (older state files, no import) falls back to the optional seed, else {}.
    /// </summary>
    public JsonObject? OnFootEngineers{get;set;}
    /// <summary>
    /// Paid mission turn-ins per allowlisted family key (Courier, AltruismCredits, Assassinate, Delivery). Counted in every access mode;
    /// only the "missions" engineer access reads it (invite.progress and the unlock). Written in the turn-in's state transaction.
    /// </summary>
    public Dictionary<string,int> MissionCompletions{get;set;}=new(StringComparer.Ordinal);
    internal const int MaximumMissionCompletions=1_000_000;
    /// <summary>Called by the mission host after a paid turn-in committed (never for refused, dead or repeated turn-ins).</summary>
    internal void RecordMission(string family)
    {
        MissionCompletions.TryGetValue(family,out var count);
        MissionCompletions[family]=Math.Min(MaximumMissionCompletions,Math.Max(0,count)+1);
    }
    internal int Completions(string family)=>MissionCompletions.TryGetValue(family,out var count)?Math.Max(0,count):0;
    /// <summary>
    /// Ledger schema (docs/engineers/ENGINEERS-UNLOCK-SPEC.md D2). 0 = written before the faithful invitations existed: the first evaluation
    /// stores every row the active access mode presents invited or unlocked, then sets <see cref="CurrentSchema"/>, so a later mode switch
    /// never hides an engineer the commander already had.
    /// </summary>
    public int Schema{get;set;}
    internal const int CurrentSchema=1;
    /// <summary>The faithful invitations' own counters (D8). Older state files load empty.</summary>
    public NativeEngineerCounters Counters{get=>counters;set=>counters=value??new();}
    private NativeEngineerCounters counters=new();
    /// <summary>EDO_ENGINEER_STAT_INVITES=official (D3): ship engineers whose stat invitation the official server would waive at the next jump.</summary>
    public List<uint> WaivedInvites{get=>waived;set=>waived=value??[];}
    private List<uint> waived=[];
    /// <summary>Bounds of the invitation members (StateStore load check); the older members keep their own route-side checks.</summary>
    internal static bool Valid(NativeEngineeringLedger? ledger)=>ledger is null||ledger.Schema>=0
        &&NativeEngineerCounters.Valid(ledger.Counters)&&ledger.WaivedInvites.Count<=64;
}
/// <summary>
/// One engineer's commander state. <see cref="Reputation"/> is in hundredths (captured values have two decimals: 0.34, 1.37, 5.4 per
/// craft), so sums stay exact. Rank progress is derived from it. Progression flags keep their captured order (known, invited, ranked);
/// invite/quest objects are carried verbatim (an invite target is a string and its progress may be null).
/// </summary>
public sealed class NativeEngineerProgress
{
    public uint Id{get;set;}
    public int Rank{get;set;}
    public long Reputation{get;set;}
    public List<string> Progression{get;set;}=[];
    public JsonObject? Invite{get;set;}
    public JsonObject? Quest{get;set;}
    internal NativeEngineerProgress Copy()=>UnknownMembers.Carry(this,new NativeEngineerProgress{Id=Id,Rank=Rank,Reputation=Reputation,Progression=[..Progression],
        Invite=Invite?.DeepClone().AsObject(),Quest=Quest?.DeepClone().AsObject()});
}
/// <summary>The blueprint family pinned at one engineer (PUT crafting/engineer/pin sends every grade of it).</summary>
public sealed class NativeEngineeringPin
{
    public uint EngineerId{get;set;}
    public List<uint> Recipes{get;set;}=[];
}

/// <summary>A re-skinned engineer slot (POLICY "own engineers", off unless EDO_ENGINEERING_RESKIN names a file).</summary>
internal sealed record EngineeringReskin(string Name,string? InviteFamily);

internal enum NativeEngineerAccessMode{Open,Simplified,Missions,Progression,Faithful,Easy}
/// <summary>EDO_ONFOOT_ENGINEER_ACCESS: how the 13 on-foot engineers are unlocked. Same (default) follows the ship engineers' mode.</summary>
internal enum NativeOnFootEngineerAccess{Same,Faithful,Open}
/// <summary>
/// ENGINEER ACCESS policy (authored, not captured; see ENGINEERING.md "Access modes"). EDO_ENGINEER_ACCESS = simplified (default) | open |
/// missions | progression | faithful | easy. faithful: the official discovery and unlock steps (NativeEngineerRequirements), see View. easy: the
/// official unlock flow (known, invited, one donation at the workshop) with a token donation for every engineer (<see cref="EasyQuest"/>,
/// EDO_ENGINEER_EASY_QUEST = credits (default, 100 credits) | commodity (1 food cartridge)). simplified: every catalogue engineer is
/// unlocked at rank 1 without grind; open: unlocked at
/// EDO_ENGINEER_OPEN_RANK = 1..5 (default 5). In both, grades are gated by rank and rank grows with successful crafts.
/// EDO_ENGINEER_INVITE_QTY = 1..100 (default 3) is the number of paid missions of the engineer's family that unlock it in missions mode.
/// An invalid value is logged; an invalid mode falls back to progression (today's behaviour), an invalid number to its default.
/// <see cref="InviteFamilies"/> is the rotation used for engineers without a re-skin invite family (allowlisted family keys only).
/// </summary>
internal sealed record NativeEngineerAccess(NativeEngineerAccessMode Mode,int OpenRank,int InviteQuantity,IReadOnlyList<string> InviteFamilies)
{
    internal const string ModeVariable="EDO_ENGINEER_ACCESS",OpenRankVariable="EDO_ENGINEER_OPEN_RANK",InviteQuantityVariable="EDO_ENGINEER_INVITE_QTY",
        EasyQuestVariable="EDO_ENGINEER_EASY_QUEST",OnFootVariable="EDO_ONFOOT_ENGINEER_ACCESS";
    internal const int DefaultOpenRank=5,DefaultInviteQuantity=3;
    /// <summary>
    /// The easy mode's donations (amounts are POLICY). Credits is the default. EVIDENCE (static, image ed5a8f8c): progression reader
    /// 2575C40 maps quest.type "credits" (_stricmp at 2576078 against the string at RVA 519F030) to kind 0 and reads no target for it;
    /// contribute completion 1F03260 kind 0 reads the reply's credits and debt. Commodity is the captured kind (metaalloys, osmium);
    /// foodcartridges is cheap and in the commodity catalogue (Local/data/native-commodities.json "FoodCartridges").
    /// </summary>
    internal static readonly EngineerQuest EasyCredits=new(EngineerQuest.Credits,100,null),EasyCommodity=new(EngineerQuest.Commodity,1,"foodcartridges");
    /// <summary>The donation every engineer not yet unlocked asks for in easy mode (unused by the other modes).</summary>
    internal EngineerQuest EasyQuest{get;init;}=EasyCredits;
    internal const string StatInvitesVariable="EDO_ENGINEER_STAT_INVITES";
    /// <summary>
    /// Faithful mode only (spec D3). false (default, "enforce"): a stat invitation is met when its counter reaches qty. true ("official"): as
    /// the official server behaved in 2/2 captures (Lei Cheung 36/50, Selene Jean 0/500), a known engineer's stat invitation counts as met
    /// at the next hyperspace jump.
    /// </summary>
    internal bool OfficialStatInvites{get;init;}
    /// <summary>The on-foot engineers' own switch (owner 2026-12-23): Same follows <see cref="Mode"/>, Faithful and Open apply whatever the ship mode is.</summary>
    internal NativeOnFootEngineerAccess OnFoot{get;init;}
    /// <summary>The mode the on-foot rows, the modification gate and the referral hand-in use.</summary>
    internal NativeEngineerAccessMode OnFootMode=>OnFoot switch
    {
        NativeOnFootEngineerAccess.Faithful=>NativeEngineerAccessMode.Faithful,NativeOnFootEngineerAccess.Open=>NativeEngineerAccessMode.Open,_=>Mode,
    };
    /// <summary>Imported or earned progression only (the behaviour before access modes existed).</summary>
    internal static readonly NativeEngineerAccess Progression=new(NativeEngineerAccessMode.Progression,DefaultOpenRank,DefaultInviteQuantity,AllFamilies());
    internal static NativeEngineerAccess Open(int rank=DefaultOpenRank)=>new(NativeEngineerAccessMode.Open,rank,DefaultInviteQuantity,AllFamilies());
    /// <summary>The default: every engineer unlocked at rank 1 (no invite, quest or referral), rank earned by crafting.</summary>
    internal static readonly NativeEngineerAccess Simplified=new(NativeEngineerAccessMode.Simplified,DefaultOpenRank,DefaultInviteQuantity,AllFamilies());
    /// <summary>The official discovery and unlock steps (ENGINEERING.md "Faithful mode").</summary>
    internal static readonly NativeEngineerAccess Faithful=new(NativeEngineerAccessMode.Faithful,DefaultOpenRank,DefaultInviteQuantity,AllFamilies());
    /// <summary>The official unlock flow with a token donation (ENGINEERING.md "Easy mode").</summary>
    internal static NativeEngineerAccess Easy(EngineerQuest? quest=null)=>
        new(NativeEngineerAccessMode.Easy,DefaultOpenRank,DefaultInviteQuantity,AllFamilies()){EasyQuest=quest??EasyCredits};
    internal static NativeEngineerAccess Missions(int quantity=DefaultInviteQuantity,IReadOnlyList<string>? families=null)=>
        new(NativeEngineerAccessMode.Missions,DefaultOpenRank,quantity,families??AllFamilies());
    /// <summary>The rank an engineer is presented unlocked at without stored progression (simplified 1, open the configured rank).</summary>
    internal int StartRank=>Mode==NativeEngineerAccessMode.Simplified?1:OpenRank;
    /// <summary>The captured families (the INFERRED ones are opt-in only: an engineer bound to one could not unlock without the opt-in).</summary>
    private static string[] AllFamilies()=>NativeMissionFamilies.Handlers.Where(family=>family.InferredFrom is null&&family.EngineerInvite).Select(family=>family.Key).ToArray();

    internal static NativeEngineerAccess FromEnvironment()=>Parse(Environment.GetEnvironmentVariable(ModeVariable),
        Environment.GetEnvironmentVariable(OpenRankVariable),Environment.GetEnvironmentVariable(InviteQuantityVariable),
        // Default rotation: families the committed mission gate generates on boards (an engineer bound to a red family could never unlock).
        NativeMissionFamilies.Enabled(NativeMissionGate.Committed).Select(family=>family.Key).ToArray(),Environment.GetEnvironmentVariable(EasyQuestVariable),
        Environment.GetEnvironmentVariable(StatInvitesVariable),Environment.GetEnvironmentVariable(OnFootVariable));
    internal static NativeEngineerAccess Parse(string? mode,string? openRank,string? inviteQuantity,IReadOnlyList<string> enabledFamilies,string? easyQuest=null,
        string? statInvites=null,string? onFoot=null)
    {
        var foot=(onFoot??"").Trim().ToLowerInvariant() switch
        {
            "" or "same"=>NativeOnFootEngineerAccess.Same,"faithful"=>NativeOnFootEngineerAccess.Faithful,"open"=>NativeOnFootEngineerAccess.Open,
            _=>Invalid(OnFootVariable,NativeOnFootEngineerAccess.Same),
        };
        var official=(statInvites??"").Trim().ToLowerInvariant() switch{""or"enforce"=>false,"official"=>true,_=>Invalid(StatInvitesVariable,false)};
        var parsed=(mode??"").Trim().ToLowerInvariant() switch
        {
            "" or "simplified"=>NativeEngineerAccessMode.Simplified,
            "open"=>NativeEngineerAccessMode.Open,
            "missions"=>NativeEngineerAccessMode.Missions,
            "progression"=>NativeEngineerAccessMode.Progression,
            "faithful"=>NativeEngineerAccessMode.Faithful,
            "easy"=>NativeEngineerAccessMode.Easy,
            _=>Invalid(ModeVariable,NativeEngineerAccessMode.Progression),
        };
        var quest=(easyQuest??"").Trim().ToLowerInvariant() switch
        {
            "" or EngineerQuest.Credits=>EasyCredits,
            EngineerQuest.Commodity=>EasyCommodity,
            _=>Invalid(EasyQuestVariable,EasyCredits),
        };
        var families=enabledFamilies.Count>0?enabledFamilies:AllFamilies();
        return new(parsed,Number(OpenRankVariable,openRank,1,5,DefaultOpenRank),Number(InviteQuantityVariable,inviteQuantity,1,100,DefaultInviteQuantity),families)
            {EasyQuest=quest,OfficialStatInvites=official,OnFoot=foot};
    }
    private static int Number(string variable,string? text,int minimum,int maximum,int fallback)
    {
        if(string.IsNullOrWhiteSpace(text))return fallback;
        return int.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>=minimum&&value<=maximum?value:Invalid(variable,fallback);
    }
    private static T Invalid<T>(string variable,T fallback)
    {
        OfflineDiagnostics.Current?.Write("warning","engineering","access.invalid",$"{variable} is invalid; using {fallback}.");
        return fallback;
    }
}

/// <summary>
/// Optional private inputs, both off by default:
/// EDO_ENGINEERING_PROGRESSION = a captured GET crafting/engineer/progression document used as the starting view of engineers the
/// ledger has not touched yet (import of a real commander's progression); EDO_ENGINEERING_RESKIN = edo-engineering-reskin/1
/// (engineer display names and a design-only invite mission family). An invalid file is logged and ignored.
/// </summary>
internal sealed class NativeEngineeringPolicy
{
    internal const string SeedVariable="EDO_ENGINEERING_PROGRESSION",ReskinVariable="EDO_ENGINEERING_RESKIN",ReskinFormat="edo-engineering-reskin/1";
    /// <summary>No seed, no re-skin, progression access (imported or earned progression only).</summary>
    internal static readonly NativeEngineeringPolicy None=new(new Dictionary<uint,NativeEngineerProgress>(),new Dictionary<uint,EngineeringReskin>());
    internal IReadOnlyDictionary<uint,NativeEngineerProgress> Seed{get;}
    internal IReadOnlyDictionary<uint,EngineeringReskin> Reskins{get;}
    internal NativeEngineerAccess Access{get;}
    /// <summary>The seed document's onfootengineers rows (validated, verbatim), used while the ledger holds none.</summary>
    internal JsonObject? OnFootSeed{get;}
    /// <summary>How coin-priced recipes are charged (EDO_ENGINEER_PRICING, NativeMercCoinPolicy). The GET documents and the craft debit read
    /// this one value, so the client's expected deltas always match the debit. Default (and <see cref="None"/>): coins, the production default.</summary>
    internal NativeEngineerPricing Pricing{get;}
    internal NativeEngineeringPolicy(IReadOnlyDictionary<uint,NativeEngineerProgress> seed,IReadOnlyDictionary<uint,EngineeringReskin> reskins,NativeEngineerAccess? access=null,
        JsonObject? onFootSeed=null,NativeEngineerPricing pricing=NativeEngineerPricing.Coins)
        {Seed=seed;Reskins=reskins;Access=access??NativeEngineerAccess.Progression;OnFootSeed=onFootSeed;Pricing=pricing;}
    internal static NativeEngineeringPolicy FromEnvironment()
    {
        IReadOnlyDictionary<uint,NativeEngineerProgress> seed=new Dictionary<uint,NativeEngineerProgress>();
        IReadOnlyDictionary<uint,EngineeringReskin> reskins=new Dictionary<uint,EngineeringReskin>();
        JsonObject? onFoot=null;
        if(Environment.GetEnvironmentVariable(SeedVariable) is {Length:>0} seedPath&&Load(seedPath,root=>new SeedDocument(ParseSeed(root),ParseOnFoot(root))) is {} document)
            {seed=document.Ship;onFoot=document.OnFoot;}
        if(Environment.GetEnvironmentVariable(ReskinVariable) is {Length:>0} reskinPath)
            reskins=Load(reskinPath,ParseReskin)??reskins;
        return new(seed,reskins,NativeEngineerAccess.FromEnvironment(),onFoot,NativeMercCoinPolicy.FromEnvironment().Pricing);
    }
    private static T? Load<T>(string path,Func<JsonElement,T> parse) where T:class
    {
        try
        {
            if(new FileInfo(path.Trim()).Length>4<<20)throw new InvalidDataException("Engineering policy file exceeds its bound.");
            using var document=JsonDocument.Parse(File.ReadAllBytes(path.Trim()),new JsonDocumentOptions{MaxDepth=16});
            return parse(document.RootElement);
        }
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            OfflineDiagnostics.Current?.Write("warning","engineering","policy.unavailable","Local engineering policy file is invalid and ignored.",exception:error);
            return null;
        }
    }
    /// <summary>Parses the captured progression shape (shipboard engineers only; on-foot engineers are not modelled).</summary>
    internal static IReadOnlyDictionary<uint,NativeEngineerProgress> ParseSeed(JsonElement root)
    {
        var result=new Dictionary<uint,NativeEngineerProgress>();
        foreach(var item in root.GetProperty("engineers").EnumerateObject())
        {
            var id=Id(item.Name);var value=item.Value;
            var rank=value.GetProperty("rank").GetInt32();var reputation=value.GetProperty("reputation").GetDouble();
            if(id==0||rank is <0 or >5||!double.IsFinite(reputation)||reputation is <0 or >100||result.Count>=256)
                throw new InvalidDataException("Invalid engineer progression row.");
            var flags=value.GetProperty("progression") is {ValueKind:JsonValueKind.Object} map
                ?map.EnumerateObject().Where(flag=>flag.Value.ValueKind==JsonValueKind.True).Select(flag=>Flag(flag.Name)).ToList():[];
            result[id]=new(){Id=id,Rank=rank,Reputation=(long)Math.Round(reputation*100,MidpointRounding.AwayFromZero),Progression=flags,
                Invite=Object(value,"invite"),Quest=Object(value,"quest")};
        }
        return result;
    }
    private sealed record SeedDocument(IReadOnlyDictionary<uint,NativeEngineerProgress> Ship,JsonObject? OnFoot);
    internal const int MaximumOnFootEngineers=64,MaximumOnFootRow=8192;
    /// <summary>
    /// The captured onfootengineers object (rows {engineer{id,market_id,market_name,name},firstVisit,invite,progression,[referral]}),
    /// kept verbatim: on-foot engineering is not modelled, but the full-replacement snapshot must carry these rows. Validated only for
    /// identity (member name = nested engineer.id, as the progression reader keys rows) and bounds. Absent or null yields null.
    /// </summary>
    internal static JsonObject? ParseOnFoot(JsonElement root)
    {
        if(!root.TryGetProperty("onfootengineers",out var map)||map.ValueKind==JsonValueKind.Null)return null;
        if(map.ValueKind!=JsonValueKind.Object||map.EnumerateObject().Count()>MaximumOnFootEngineers)throw new InvalidDataException("Invalid on-foot engineer progression.");
        var result=new JsonObject();
        foreach(var item in map.EnumerateObject())
        {
            var id=Id(item.Name);
            if(item.Name!=id.ToString(CultureInfo.InvariantCulture)||item.Value.ValueKind!=JsonValueKind.Object||item.Value.GetRawText().Length>MaximumOnFootRow||result.ContainsKey(item.Name)
                ||!item.Value.TryGetProperty("engineer",out var header)||header.ValueKind!=JsonValueKind.Object
                ||!header.TryGetProperty("id",out var nested)||!NestedId(nested,out var nestedId)||nestedId!=id)
                throw new InvalidDataException("Invalid on-foot engineer progression row.");
            result[item.Name]=JsonNode.Parse(item.Value.GetRawText());
        }
        return result;
    }
    /// <summary>The captured on-foot rows carry engineer.id as a number or as a decimal string; both are accepted.</summary>
    private static bool NestedId(JsonElement value,out uint id)
    {
        id=0;
        return value.ValueKind switch
        {
            JsonValueKind.Number=>value.TryGetUInt32(out id),
            JsonValueKind.String=>uint.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out id),
            _=>false
        };
    }
    private static IReadOnlyDictionary<uint,EngineeringReskin> ParseReskin(JsonElement root)
    {
        if(root.GetProperty("format").GetString()!=ReskinFormat)throw new InvalidDataException($"Engineering reskin file is not {ReskinFormat}.");
        var result=new Dictionary<uint,EngineeringReskin>();
        foreach(var item in root.GetProperty("engineers").EnumerateObject())
        {
            var id=Id(item.Name);
            var name=item.Value.GetProperty("name").GetString()??"";
            string? family=item.Value.TryGetProperty("inviteFamily",out var f)&&f.ValueKind==JsonValueKind.String?f.GetString():null;
            // Invite missions may only come from families this server can complete (the mission allowlist).
            if(id==0||name.Length is 0 or >64||name.Any(char.IsControl)||family is not null&&NativeMissionFamilies.Find(family) is null||result.Count>=256)
                throw new InvalidDataException("Invalid engineer reskin row.");
            result[id]=new(name,family);
        }
        return result;
    }
    private static uint Id(string text)=>uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id:throw new InvalidDataException("Invalid engineer id.");
    private static string Flag(string name)=>name.Length is >0 and <=32&&name.All(char.IsAsciiLetter)?name:throw new InvalidDataException("Invalid progression flag.");
    private static JsonObject? Object(JsonElement value,string name)
    {
        if(!value.TryGetProperty(name,out var member)||member.ValueKind==JsonValueKind.Null)return null;
        if(member.ValueKind!=JsonValueKind.Object||member.GetRawText().Length>4096)throw new InvalidDataException("Invalid engineer "+name+".");
        return JsonNode.Parse(member.GetRawText())!.AsObject();
    }
}

/// <summary>
/// The <c>&lt;engineerUpdate&gt;</c> text the official server pushed to the client's ServerAdmin controller (RPC0,
/// <see cref="NativeServerAdminMessages"/>) after a craft. EVIDENCE (private captures full-20261027-024126, 13 grade 1-3 rolls, and
/// full-20261101-000606, 5 grade-1 rolls): one message 0.05-0.29 s after every roll's reply, and the client's GET
/// crafting/engineer/progression and GET commander/reputation?trigger=EngineerUpdate started within 2 ms of it. A roll that raised the rank
/// sent only <c>type</c> rank with the engineer id and the new rank; every other roll sent <c>type</c> reputation with the cumulative
/// reputation and the id 300300, at two different engineers (its meaning is UNKNOWN; it is copied verbatim). No message followed the
/// experimental effect, and no progression re-read either. The handler 259F5C0 (XML-only: the subscription's JSON slot is a no-op, so
/// the IRC push channel cannot carry it) re-reads progression for any type and shows a message for <c>unlock</c>. Not sent: the
/// referral types invite and unlock (the captured grade-3 referral also sent a reputation message).
/// </summary>
internal static class NativeEngineerUpdate
{
    internal const uint ReputationId=300300;
    private const string Declaration="<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    internal static string Reputation(uint cmdrId,long hundredths)=>Declaration+"<engineerUpdate><type>reputation</type><id>"+ReputationId.ToString(CultureInfo.InvariantCulture)
        +"</id><cmdrId>"+cmdrId.ToString(CultureInfo.InvariantCulture)+"</cmdrId><reputation>"+(hundredths/100.0).ToString(CultureInfo.InvariantCulture)
        +"</reputation></engineerUpdate>";
    internal static string Rank(uint cmdrId,uint engineerId,int rank)=>Declaration+"<engineerUpdate><type>rank</type><id>"+engineerId.ToString(CultureInfo.InvariantCulture)
        +"</id><cmdrId>"+cmdrId.ToString(CultureInfo.InvariantCulture)+"</cmdrId><rank>"+rank.ToString(CultureInfo.InvariantCulture)+"</rank></engineerUpdate>";
    internal const string Invite="invite",Unlock="unlock";
    /// <summary>
    /// An invitation or unlock reached by a faithful evaluation (spec D10). STATIC: handler 259F5C0 knows the types invite and unlock and
    /// re-reads progression for any type; EVIDENCE: the official server pushed an engineerUpdate before the client's re-read that showed Lei
    /// Cheung and Selene Jean unlocked. INFERRED: the members (the captured rank message's type, id, cmdrId without the rank).
    /// </summary>
    internal static string Stage(uint cmdrId,uint engineerId,string type)=>Declaration+"<engineerUpdate><type>"+type+"</type><id>"+engineerId.ToString(CultureInfo.InvariantCulture)
        +"</id><cmdrId>"+cmdrId.ToString(CultureInfo.InvariantCulture)+"</cmdrId></engineerUpdate>";
}

/// <summary>
/// Shipboard engineering: GET crafting/engineer/progression, GET crafting/engineer?engineerId, PUT crafting/engineer/craft,
/// GET/PUT crafting/engineer/pin and GET crafting/specials. Recipes come from <see cref="NativeEngineeringSource"/>; commander state from
/// <see cref="NativeEngineeringLedger"/> (progression, pins) and <see cref="NativeModuleEngineering"/> (per module). Proven rules and
/// local policy are separated in testing_tools/living-world/backend/ENGINEERING.md.
/// </summary>
internal sealed partial class NativeEngineeringServices(NativeEngineeringSource recipes,NativeEngineeringPolicy policy,Func<long>? clock=null,
    NativeServerAdminMessages? serverMessages=null,Func<ulong,ulong,Economy.EconomyMarket?>? stations=null,Func<NativeModuleCatalogue?>? moduleStats=null)
{
    private readonly NativeServerAdminMessages messages=serverMessages??NativeServerAdminMessages.Shared;
    internal bool FaithfulAccess=>policy.Access.Mode==NativeEngineerAccessMode.Faithful;
    internal bool FaithfulOnFootAccess=>policy.Access.OnFootMode==NativeEngineerAccessMode.Faithful;
    /// <summary>The modification names an on-foot engineer offers (<see cref="NativeEngineerInvites.OnFootOffers"/>, set by the host). Null or no answer: not checked.</summary>
    internal Func<uint,IReadOnlySet<string>?>? OnFootOffers{get;set;}
    internal const string Progression="/2.0/elite/crafting/engineer/progression",Engineer="/2.0/elite/crafting/engineer",
        Craft="/2.0/elite/crafting/engineer/craft",Pin="/2.0/elite/crafting/engineer/pin",Specials="/2.0/elite/crafting/specials",
        Remove="/2.0/elite/crafting/engineer/remove",Contribute="/2.0/elite/crafting/quest/contribute",HandIn="/2.0/elite/vendors/handin",Touch="/2.0/elite/vendors/touch";
    /// <summary>Captured: blueprint progress after the 1st..5th roll of one grade, for grades 1, 2 and 3.</summary>
    internal static readonly double[] RollProgress=[0.2,0.4,0.6,0.85,1.0];
    /// <summary>
    /// Default reputation (hundredths) per craft by recipe grade, used when the catalogue has no specials.reputationRewards
    /// (NativeEngineeringCatalogue.ReputationRewards). Captured crafts: 0.34 (grade 1), 1.37 (grade 2), 5.40 (grade 3). Grade 4 = 27:
    /// the official GET crafting/specials reputationRewards table is {1:0.34, 2:1.37, 3:5.4, 4:27} (its grades 1..3 equal the captured
    /// crafts; client reader 12525C0 divides reward[grade] by the rank band for the workshop's gain preview, read by 124A670).
    /// Grade 5 = 0: the table has no grade-5 entry (the client preview is 0), rank 5 is the top and reputation is capped at 100.
    /// </summary>
    internal static readonly long[] ReputationPerCraft=[34,137,540,2700,0];
    internal const long MaximumReputation=10_000;

    /// <summary>
    /// <paramref name="stations"/> resolves (system, market) to the market the starsystem document serves (pack stations, synthetic and
    /// owned carriers); it gates remote-workshop crafts (see <see cref="RequireWorkshop"/>). Null: no station check.
    /// </summary>
    internal static NativeEngineeringServices FromEnvironment(Func<long>? clock=null,Func<ulong,ulong,Economy.EconomyMarket?>? stations=null,Func<NativeModuleCatalogue?>? moduleStats=null)=>
        new(NativeEngineeringSource.FromEnvironment(),NativeEngineeringPolicy.FromEnvironment(),clock,stations:stations,moduleStats:moduleStats);
    /// <summary>
    /// EVIDENCE (client 334925): the client's own progressPercent when GET crafting/specials omits it (12525C0 reads it with default 80
    /// and stores progressPercent / 100 at workshop+0x418). The official document serves 80.
    /// </summary>
    internal const double DefaultProgressPercent=80;
    /// <summary>The progressPercent this server serves and enforces: the catalogue's value, else the client default.</summary>
    internal static double ProgressPercent(NativeEngineeringCatalogue? catalogue)=>catalogue?.ProgressPercent??DefaultProgressPercent;

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(method=="PUT"&&path is NativeOnFootVendorServices.ApplySuitModification or NativeOnFootVendorServices.ApplyWeaponModification)
        {
            NativeProfileData.OwnCommander(account,query);
            var workshop=query.TryGetValue("vendorId",out var vendor)&&uint.TryParse(vendor,NumberStyles.None,CultureInfo.InvariantCulture,out var id)
                ?NativeEngineerInvites.FindOnFoot(id):null;
            if(FaithfulOnFootAccess&&(workshop is null||!CanVisit(account,workshop,OnFootRows(account)[Key(workshop.Id)] as JsonObject)))
                throw new NativeDataException(409,"An invitation and a visit to this engineer's workshop are required.");
            // In every mode a workshop fits only what its engineer offers (the served engineer definitions).
            if(workshop is not null&&OnFootOffers?.Invoke(workshop.Id) is {} offers
                &&query.TryGetValue(path==NativeOnFootVendorServices.ApplySuitModification?"suitModification":"fittableModification",out var modification)&&!offers.Contains(modification))
                throw new NativeDataException(409,"This engineer does not offer that modification.");
            return null; // The normal vendor handler validates the item and performs the transaction.
        }
        // The on-foot referral hand-in exists in the faithful on-foot mode only (spec D12); the other modes keep the vendors 404.
        if(path==Touch){NativeProfileData.OwnCommander(account,query);return TouchVendor(account,method,query);}
        if(path==HandIn&&FaithfulOnFootAccess){NativeProfileData.OwnCommander(account,query);return HandInReferral(account,method,query,body);}
        if(path is not(Progression or Engineer or Craft or Pin or Specials or Remove or Contribute))return null;
        NativeProfileData.OwnCommander(account,query);NativeProfileData.NoBody(body);
        var catalogue=recipes.Get();
        switch(path)
        {
            case Progression:
                NativeProfileData.Verb(method,"GET");
                // A configured catalogue that failed to load must not answer an empty ship branch: the client would replace its whole
                // map with it (2575C40). A failed request keeps the client's previous snapshot and is retried.
                if(catalogue is null&&recipes.Configured)throw new NativeDataException(503,"The local engineering recipe catalogue is temporarily unavailable.");
                // A read never writes: the presentation already shows a met invitation; the post-dispatch Observe stores it (spec D10).
                return ProgressionDocument(account,catalogue);
            case Engineer:
            {
                NativeProfileData.Verb(method,"GET");
                var engineer=Find(catalogue,query)
                    ??throw new NativeDataException(404,"No local engineering recipe catalogue for this engineer.");
                // Every engineer with a recipe list is served: a captured whole document (Complete) or the builder's derived list
                // (community blueprints merged with captured recipes, ENGINEERING.md "Derived recipe documents"). Complete stays
                // definition metadata; only an engineer without any recipe is a gap.
                if(engineer.Recipes.Count==0)throw new NativeDataException(404,"This engineer has no local recipe list.");
                var list=new JsonObject();
                // recipes is an object: reader 1234BE0 accepts an array but never populates from it.
                foreach(var id in engineer.Recipes)list[Key(id)]=catalogue!.Recipes[id].Served(policy.Pricing);
                return NativeDataReply.Json(new JsonObject{["engineer"]=new JsonObject{["id"]=engineer.Id,["name"]=Name(engineer),["marketId"]=engineer.MarketId},
                    ["recipes"]=list});
            }
            case Specials:
                NativeProfileData.Verb(method,"GET");
                // A failed request keeps the client's previous catalogue (12525C0 reads only a successful response).
                if(catalogue is null&&recipes.Configured)throw new NativeDataException(503,"The local engineering recipe catalogue is temporarily unavailable.");
                return SpecialsDocument(catalogue);
            case Pin when method=="PUT":return PinRecipes(account,catalogue,query); // a preference, allowed while dead (COMBAT-ROUTES.md 4c)
            case Pin:NativeProfileData.Verb(method,"GET");return PinnedDocument(account,catalogue);
            case Remove:NativeProfileData.Verb(method,"PUT");return RemoveSpecial(account,catalogue,query);
            case Contribute:NativeProfileData.Verb(method,"PUT");return ContributeToQuest(account,catalogue,query);
            // The experimental branch of the craft request carries special= and no recipeId (124FD30 -> 3415C20 with recipe -1).
            default:NativeProfileData.Verb(method,"PUT");
                return query.ContainsKey("special")?ApplySpecial(account,catalogue,query):CraftModule(account,catalogue,query);
        }
    }

    // ---------- progression ----------
    /// <summary>
    /// The stored state: the ledger row, else the imported seed, else the neutral row. Only this is ever written back. A quest stored
    /// with the legacy "material" type (the table before development) is read as "microresource" with its
    /// progress kept (<see cref="EngineerQuest.Normalised"/>); the next write of the row (a partial donation) stores the new type.
    /// </summary>
    private NativeEngineerProgress Base(AccountState account,uint id)
    {
        var state=account.NativeEngineering.Engineers.FirstOrDefault(value=>value.Id==id)?.Copy()
            ??(policy.Seed.TryGetValue(id,out var seed)?seed.Copy():new(){Id=id});
        if(state.Quest is {} quest)EngineerQuest.Normalised(quest);
        return state;
    }
    /// <summary>Captured flag members of an unlocked engineer, in captured order (rows with rank 1, 4 and 5 all carry exactly these).</summary>
    internal static readonly string[] UnlockedFlags=["known","invited","ranked"];
    private static bool Unlocked(NativeEngineerProgress state)=>state.Rank>=1&&state.Progression.Contains("ranked");
    /// <summary>
    /// What the GET shows and the craft gate checks, from <see cref="Base"/> and the access mode (POLICY, ENGINEERING.md "Access modes").
    /// Never lowers the stored rank or reputation. Flags are emitted as present members only (the client tests presence, not the value).
    /// </summary>
    private NativeEngineerProgress View(AccountState account,EngineeringEngineer engineer,NativeEngineerProgress state,NativeEngineeringCatalogue catalogue)
    {
        var access=policy.Access;
        switch(access.Mode)
        {
            case NativeEngineerAccessMode.Open or NativeEngineerAccessMode.Simplified:
            {
                if(Unlocked(state)&&state.Rank>=access.StartRank&&state.Invite is null&&state.Quest is null)return state;
                var rank=Math.Max(state.Rank,access.StartRank);
                // Reputation at least the rank's threshold, so rank and progress stay the captured pair (rank 5 = reputation 100, progress 0).
                return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=rank,Reputation=Math.Max(state.Reputation,Hundredths(catalogue.RankThresholds[rank-1])),Progression=[..UnlockedFlags]});
            }
            case NativeEngineerAccessMode.Missions:
            {
                if(Unlocked(state))return state;
                var family=InviteFamily(engineer.Id,catalogue);
                var done=account.NativeEngineering.Completions(family);
                if(done>=access.InviteQuantity)
                    return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=Math.Max(1,state.Rank),Reputation=Math.Max(state.Reputation,Hundredths(catalogue.RankThresholds[0])),Progression=[..UnlockedFlags]});
                // Captured pre-unlock shape: {known} plus invite{type,target,qty,progress}. An imported "invited" flag is kept; an imported
                // invite or quest is replaced by the authored mission invite (it is the only unlock condition in this mode).
                var flags=new List<string>{"known"};
                if(state.Progression.Contains("invited"))flags.Add("invited");
                return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=flags,
                    Invite=new JsonObject{["type"]="mission",["target"]=InviteTarget(engineer,family),["qty"]=access.InviteQuantity,["progress"]=done}});
            }
            case NativeEngineerAccessMode.Faithful:return Faithful(account,state);
            case NativeEngineerAccessMode.Easy:return Easy(state,access.EasyQuest);
            default:return state;
        }
    }
    /// <summary>
    /// Faithful mode (docs/engineers/ENGINEERS-UNLOCK-SPEC.md; ENGINEERING.md "Faithful mode"). Unlocked rows and rows carrying a quest are
    /// shown as stored (imported or earned: the official shapes). An engineer with no stored flags is unknown ([]) unless the table marks it
    /// known at start. A known engineer whose meeting requirement is not met is shown {known} + its live invite (EVIDENCE shapes: stat, rank,
    /// mission; <see cref="NativeEngineerInvites.Measure"/>). Met (or stored invited): {known,invited} + the table quest (captured shape), or
    /// unlocked at rank 1 for a captured direct unlock in compatibility mode. An imported
    /// invite object is replaced by the live one. Engineers outside the table are shown as stored. Never lowers the stored rank or reputation.
    /// </summary>
    private NativeEngineerProgress Faithful(AccountState account,NativeEngineerProgress state)
    {
        if(Unlocked(state)||NativeEngineerRequirements.Find(state.Id) is not {} rule)return state;
        var known=state.Progression.Contains("known")||state.Progression.Count==0&&rule.KnownAtStart;
        if(!known)return state;
        if(state.Quest is not null)return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known","invited"],Quest=state.Quest.DeepClone().AsObject()});
        if(!state.Progression.Contains("invited")&&MeetingFor(account,state.Id) is {Met:false} meeting)
            return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known"],Invite=meeting.Invite.Document(meeting.Progress)});
        if(QuestFor(rule) is not {} quest)return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=Math.Max(1,state.Rank),Reputation=state.Reputation,Progression=[..UnlockedFlags]});
        return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known","invited"],Quest=quest.Document(0)});
    }
    private EngineerQuest? QuestFor(EngineerRequirement rule)=>
        policy.Access.OfficialStatInvites&&NativeEngineerRequirements.CapturedDirectUnlock(rule.Id)?null:rule.Quest;
    /// <summary>The ship engineer's meeting requirement and its measured state; null for an engineer without one (none today).</summary>
    private (EngineerInvite Invite,long Progress,bool Met)? MeetingFor(AccountState account,uint id)
    {
        if(!NativeEngineerInvites.Ship.TryGetValue(id,out var invite))return null;
        var (progress,met)=NativeEngineerInvites.Measure(account,invite,World);
        if(!met&&policy.Access.OfficialStatInvites&&NativeEngineerRequirements.CapturedDirectUnlock(id)&&account.NativeEngineering.WaivedInvites.Contains(id))met=true;
        return (invite,progress,met);
    }
    /// <summary>Factions, coordinates and surface markets for the invitations (set by the host; empty in unit tests unless given).</summary>
    internal NativeEngineerWorld World{get;set;}=new();
    /// <summary>
    /// Easy mode (ENGINEERING.md "Easy mode"; POLICY on the faithful shapes). An unlocked stored row (imported or earned) is shown as
    /// stored. Every other catalogue engineer is presented invited in the captured pre-unlock shape {known,invited} + quest, with the
    /// configured token donation instead of the table's quest and referral chain. A stored quest with the same terms keeps its progress
    /// (a partial donation); any other stored or imported quest or invite is replaced. Never lowers the stored rank or reputation.
    /// </summary>
    private static NativeEngineerProgress Easy(NativeEngineerProgress state,EngineerQuest quest)
    {
        if(Unlocked(state))return state;
        var same=state.Quest is {} stored&&stored["type"] is JsonValue t&&t.TryGetValue<string>(out var type)&&type==quest.Type&&Whole(stored["qty"])==quest.Quantity
            &&(quest.Target is null||stored["target"] is JsonValue g&&g.TryGetValue<string>(out var target)&&string.Equals(target,quest.Target,StringComparison.OrdinalIgnoreCase));
        var progress=same?Math.Clamp(state.Quest!["progress"] is null?0:Whole(state.Quest["progress"]),0,quest.Quantity-1):0;
        return UnknownMembers.Carry(state,new NativeEngineerProgress{Id=state.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=["known","invited"],Quest=quest.Document(progress)});
    }
    /// <summary>
    /// The invite target. Official mission invites carry a SystemAddress as a decimal string (captured: the systems of the four
    /// mission-invite engineers resolve to Sirius, Colonia and Yoru), so the engineer's workshop system is sent when the catalogue
    /// knows it. Without it, the family key (the earlier answer). The counted family is server policy either way.
    /// </summary>
    internal static string InviteTarget(EngineeringEngineer engineer,string family)=>
        engineer.SystemAddress is {} system?system.ToString(CultureInfo.InvariantCulture):family;
    /// <summary>POLICY: the re-skin's invite family, else a rotation over the allowlisted families by catalogue order.</summary>
    internal string InviteFamily(uint id,NativeEngineeringCatalogue catalogue)
    {
        if(policy.Reskins.TryGetValue(id,out var skin)&&skin.InviteFamily is {} family)return family;
        var families=policy.Access.InviteFamilies is {Count:>0} list?list:NativeMissionFamilies.Handlers.Where(value=>value.InferredFrom is null&&value.EngineerInvite).Select(value=>value.Key).ToArray();
        var index=catalogue.Engineers.Keys.Order().TakeWhile(value=>value!=id).Count();
        return families[index%families.Count];
    }
    private string Name(EngineeringEngineer engineer)=>policy.Reskins.TryGetValue(engineer.Id,out var skin)?skin.Name:engineer.Name;
    /// <summary>
    /// The subject of an engineer.unlocked world event (NEWS-STATS.md section 5): the shown name and workshop system (0 unknown). Null when the
    /// access mode does not make the commander earn unlocks (open, simplified: every engineer is shown unlocked) or the engineer is unknown.
    /// </summary>
    internal (string Name,ulong System)? UnlockSubject(uint id)
    {
        if(policy.Access.Mode is NativeEngineerAccessMode.Open or NativeEngineerAccessMode.Simplified)return null;
        try{return recipes.Get() is {} catalogue&&catalogue.Engineers.TryGetValue(id,out var engineer)?(Name(engineer),engineer.SystemAddress??0):null;}
        catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException){return null;}
    }
    /// <summary>Captured: progress = floor(100 x (reputation - threshold[rank]) / (threshold[rank+1] - threshold[rank])); 0 at rank 0 and rank 5.</summary>
    internal static long RankProgress(IReadOnlyList<double> thresholds,int rank,long reputation)
    {
        if(rank is <1 or >=5)return 0;
        var low=Hundredths(thresholds[rank-1]);var high=Hundredths(thresholds[rank]);
        return Math.Clamp((reputation-low)*100/(high-low),0,99);
    }
    private static long Hundredths(double value)=>(long)Math.Round(value*100,MidpointRounding.AwayFromZero);
    /// <summary>
    /// Captured {engineers, onfootengineers}. The client replaces its whole map with each answer (2575C40), so both branches always
    /// carry every row: one ship row per catalogue engineer and the on-foot rows of the on-foot mode (<see cref="NativeEngineerAccess.OnFootMode"/>).
    /// </summary>
    private NativeDataReply ProgressionDocument(AccountState account,NativeEngineeringCatalogue? catalogue)
    {
        var engineers=new JsonObject();
        // Without a catalogue there are no engineer names; the ship branch is then empty (the pre-engineering local answer).
        if(catalogue is not null)
            foreach(var engineer in catalogue.Engineers.Values.OrderBy(value=>value.Id))
                engineers[Key(engineer.Id)]=Row(engineer,View(account,engineer,Base(account,engineer.Id),catalogue),catalogue);
        var onFoot=FaithfulOnFootAccess?FaithfulOnFoot(account):OnFootView(OnFootRows(account),policy.Access.OnFootMode,complete:true);
        return NativeDataReply.Json(new JsonObject{["engineers"]=engineers,["onfootengineers"]=WithVisits(account,onFoot)});
    }
    /// <summary>Progression words that present an on-foot engineer unlocked (INFERRED: reader 25796B0 maps known 0x2, invited 0x6, ranked 0x1E;
    /// the order follows the captured unlocked ship rows). No unlocked on-foot row was ever captured.</summary>
    internal static readonly string[] OnFootUnlockedWords=["known","invited","ranked"];
    /// <summary>
    /// POLICY (owner 2026-11-07): in the open, simplified and easy modes every on-foot row is presented unlocked, free, because no official
    /// on-foot unlock flow is captured. Only the progression array and the collected referral count are replaced; every other member stays verbatim. The stored rows are
    /// never written. Other modes keep the rows verbatim. A row whose progression already holds "ranked" or "barred" is kept as is.
    /// <paramref name="complete"/> (owner 2026-12-23): an engineer of the table without a row gets one (a new pilot has none, so the client
    /// knew no on-foot engineer at all), with its invitation and referral shown complete; INFERRED shape, as no unlocked row was captured.
    /// </summary>
    internal static JsonObject OnFootView(JsonObject rows,NativeEngineerAccessMode mode,bool complete=false)
    {
        if(mode is not(NativeEngineerAccessMode.Open or NativeEngineerAccessMode.Simplified or NativeEngineerAccessMode.Easy))return rows;
        if(complete)
            foreach(var engineer in NativeEngineerInvites.OnFoot)
                if(rows[Key(engineer.Id)] is null)rows[Key(engineer.Id)]=NativeEngineerInvites.OnFootRow(engineer,"known",engineer.Total,engineer.ReferralQuantity);
        foreach(var (_,node) in rows)
        {
            if(node is not JsonObject row)continue;
            var words=row["progression"] is JsonArray list?list.Select(item=>item?.GetValueKind()==JsonValueKind.String?item.GetValue<string>():"").ToArray():[];
            // Everybody is introduced here and the hand-in is not served: the client must not ask for items. Only in the served document: the
            // migration stores its view, and the real count must survive it.
            if(complete&&row["referral"] is JsonObject referral&&referral["microresourceTotalQuantity"] is {} total&&referral.ContainsKey("microresourceCollectedQuantity"))
                referral["microresourceCollectedQuantity"]=total.DeepClone();
            if(words.Any(word=>word.Equals("ranked",StringComparison.OrdinalIgnoreCase)||word.Equals("barred",StringComparison.OrdinalIgnoreCase)))continue;
            row["progression"]=new JsonArray(OnFootUnlockedWords.Select(word=>(JsonNode?)JsonValue.Create(word)).ToArray());
        }
        return rows;
    }
    private JsonObject Row(EngineeringEngineer engineer,NativeEngineerProgress state,NativeEngineeringCatalogue catalogue)
    {
        var header=new JsonObject{["id"]=engineer.Id,["name"]=Name(engineer)};
        // Captured: face and marketId accompany every known engineer and no unknown one.
        if(state.Progression.Count>0){if(engineer.Face is {} face)header["face"]=face;header["marketId"]=engineer.MarketId;}
        JsonNode flags=state.Progression.Count==0?new JsonArray():new JsonObject(state.Progression.Select(flag=>KeyValuePair.Create(flag,(JsonNode?)true)));
        var row=new JsonObject{["engineer"]=header,["rank"]=state.Rank,["progress"]=RankProgress(catalogue.RankThresholds,state.Rank,state.Reputation),
            ["reputation"]=state.Reputation/100.0,["progression"]=flags};
        if(state.Invite is {} invite)row["invite"]=invite.DeepClone();
        if(state.Quest is {} quest)row["quest"]=quest.DeepClone();
        return row;
    }

    // ---------- specials ----------
    /// <summary>
    /// GET crafting/specials, captured shape {recipes[], progressPercent, reputationThresholds{"1".."5"}, reputationRewards{"1".."n"}}.
    /// Reader 12525C0: recipes are the experimental catalogue (124F4E0); thresholds and rewards build the workshop's gain preview
    /// (reward[grade] / rank band, read by 124A670). Thresholds are the catalogue's rankThresholds and rewards the table the craft award
    /// uses (<see cref="NativeEngineeringCatalogue.ReputationRewards"/>), so the preview equals the award. progressPercent is the
    /// catalogue's value (official 80), else the client default 80 (<see cref="ProgressPercent"/>). EVIDENCE (1EFAD90): the client opens
    /// the next grade of a module's blueprint once the module's progress is strictly above progressPercent / 100; the craft gate enforces
    /// the same threshold. Without a catalogue: no specials and empty tables.
    /// </summary>
    private static NativeDataReply SpecialsDocument(NativeEngineeringCatalogue? catalogue)
    {
        var thresholds=new JsonObject();var rewards=new JsonObject();var list=new JsonArray();
        if(catalogue is not null)
        {
            for(var rank=0;rank<catalogue.RankThresholds.Count;rank++)thresholds[Key((uint)rank+1)]=catalogue.RankThresholds[rank];
            for(var grade=0;grade<catalogue.ReputationRewards.Count;grade++)rewards[Key((uint)grade+1)]=catalogue.ReputationRewards[grade]/100.0;
            foreach(var special in catalogue.Specials)list.Add(JsonNode.Parse(special.Document.GetRawText()));
        }
        return NativeDataReply.Json(new JsonObject{["recipes"]=list,["progressPercent"]=ProgressPercent(catalogue),
            ["reputationThresholds"]=thresholds,["reputationRewards"]=rewards});
    }

    // ---------- pins ----------
    private NativeDataReply PinnedDocument(AccountState account,NativeEngineeringCatalogue? catalogue)
    {
        var list=new JsonArray();
        if(catalogue is not null)
            foreach(var pin in account.NativeEngineering.Pins)
                foreach(var id in pin.Recipes)
                    if(catalogue.Recipes.TryGetValue(id,out var recipe))
                    {
                        // EVIDENCE: a captured pinned entry is the workshop recipe without its reputation member, plus engineers:[id]
                        // (official pin documents; 5/5 ids shared with a workshop document differ only by reputation). The client's
                        // grade gates read the recipe's level and name, never reputation (1F07C50, 1EFAD90).
                        var entry=recipe.Served(policy.Pricing);
                        entry.Remove("reputation");
                        entry["engineers"]=new JsonArray(JsonValue.Create(pin.EngineerId));
                        list.Add(entry);
                    }
        return NativeDataReply.Json(new JsonObject{["recipes"]=list});
    }
    private static NativeDataReply PinRecipes(AccountState account,NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        var engineer=Find(catalogue,query)??throw new NativeDataException(409,"No local engineering recipe catalogue for this engineer.");
        var text=query.TryGetValue("recipeId",out var value)?value:"";
        var ids=text.Length==0?new List<uint>():text.Split(',').Select(part=>uint.TryParse(part,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0
            ?id:throw new NativeDataException(400,"Invalid native field: recipeId")).ToList();
        if(ids.Count>5||ids.Distinct().Count()!=ids.Count||ids.Any(id=>!engineer.Recipes.Contains(id)))
            throw new NativeDataException(409,"Those recipes are not offered by this engineer.");
        // One blueprint family (same recipe name and module tag): the pin is the remote workshop's authority (RequireWorkshop).
        if(ids.Select(id=>catalogue!.Recipes.TryGetValue(id,out var recipe)?(recipe.Name,recipe.ModuleTag):throw new NativeDataException(409,"Those recipes are not offered by this engineer."))
            .Distinct().Count()>1)throw new NativeDataException(409,"A pin holds one blueprint family.");
        // POLICY: one pinned blueprint family per engineer; a new pin replaces it, an empty list clears it.
        var pins=account.NativeEngineering.Pins.Where(pin=>pin.EngineerId!=engineer.Id).ToList();
        if(ids.Count>0)pins.Add(new(){EngineerId=engineer.Id,Recipes=ids});
        account.NativeEngineering.Pins=pins;
        return new(200,"{}");
    }

    // ---------- experimental effects ----------
    /// <summary>The installed experimental marker: one modifier row {name: canonical special, value: 1, type: 3} (8/8 captured savegame
    /// markers; client selection 1F819E0 compares the type-3 row's name case-sensitively, removal 1253660 drops every type-3 row).</summary>
    internal const uint SpecialType=3;
    /// <summary>
    /// PUT crafting/engineer/craft?engineerId,slotName,special,craftCount (no recipeId; client job 124FD30). Gates: alive, docked at the
    /// engineer's market, the presented engineer unlocked (POLICY: no per-engineer experimental list or rank rule is captured), the module
    /// already carries a blueprint (client 1EC01B0), the special is in the catalogue (case-insensitive, 124AD40) and fits the module's
    /// tags without a Guardian tag. Cost: the special's microresources only; no credits or coins (the client reads no price for a special,
    /// 124F4E0, so its expected deltas are 0). Any installed marker is replaced by exactly one canonical marker; the blueprint, its
    /// type-1 values, progress and craftCount are kept (the client restores the saved craftCount). No engineer reputation is earned
    /// (POLICY, not captured). A repeat for the marker already installed is a retry: the reply is replayed without a charge.
    /// </summary>
    private NativeDataReply ApplySpecial(AccountState account,NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        NativeCombatServices.RequireAlive(account);
        if(catalogue is null)throw new NativeDataException(409,"No local engineering recipe catalogue is configured.");
        var engineer=Find(catalogue,query)??throw new NativeDataException(409,"No local engineering recipe catalogue for this engineer.");
        if(query.ContainsKey("recipeId"))throw new NativeDataException(409,"An experimental effect is applied without a recipe id.");
        if(Flag(query,"overwrite",required:false))throw new NativeDataException(409,"An experimental effect cannot overwrite a blueprint.");
        var name=NativeProfileData.Field(query,"special");
        Long(query,"craftCount",0,64); // always sent (3415C20); the module keeps its own count
        var save=Current(account);
        RequireDockedAt(save,engineer.MarketId);
        var ship=CurrentShip(save);
        var slotName=NativeProfileData.Field(query,"slotName");
        var slot=ship.Modules.SingleOrDefault(value=>value.Name==slotName)??throw new NativeDataException(404,"Unknown native slot.");
        var module=slot.Module??throw new NativeDataException(409,"The native slot is empty.");
        var current=module.Engineering??throw new NativeDataException(409,"Apply a blueprint before an experimental effect.");
        if(current.IsMerc)throw new NativeDataException(409,"Factory Merc Gear modifiers are locked.");
        if(!Unlocked(View(account,engineer,Base(account,engineer.Id),catalogue)))throw new NativeDataException(409,"This engineer is not unlocked.");
        var special=catalogue.Special(name)??throw new NativeDataException(409,"Unknown experimental effect.");
        if(!catalogue.Accepts(special,module.Name))throw new NativeDataException(409,"That experimental effect does not fit the module.");
        // POLICY: a custom blueprint with fixed experimental rows takes no further effect (stacking on a blueprint row is untested); official recipes are not affected.
        if(current.RecipeId is >=NativeEngineeringPack.FirstRecipeId and <=NativeEngineeringPack.LastRecipeId&&current.Modifiers.Any(value=>value.Type==1&&value.Name.StartsWith(NativeEngineeringPack.SpecialPrefix,StringComparison.Ordinal)))
            throw new NativeDataException(409,"This blueprint already carries a fixed experimental effect.");
        var installed=current.Modifiers.Where(value=>value.Type==SpecialType).ToArray();
        if(installed.Length==1&&installed[0].Name==special.Name&&installed[0].Value==1)return Reply(account,current,null);
        var materials=save.Materials.ToList();
        foreach(var ingredient in special.Ingredients)
        {
            var index=materials.FindIndex(row=>row.Id==ingredient.Id);
            if(index<0||materials[index].Quantity<ingredient.Quantity)throw new NativeDataException(409,"Insufficient materials for this experimental effect.");
            materials[index]=materials[index] with{Quantity=materials[index].Quantity-ingredient.Quantity};
        }
        var engineering=current with{Modifiers=[..current.Modifiers.Where(value=>value.Type!=SpecialType),new NativeModuleModifier(special.Name,1,SpecialType)]};
        CommitModule(account,save,ship,slot.Name,module with{Engineering=engineering},materials);
        return Reply(account,engineering,null);
    }
    /// <summary>
    /// PUT crafting/engineer/remove?slotName,special=1 (serializer 3443670; it names no engineer). Requires docking at a catalogue
    /// engineer's market (the request is sent from a workshop) and engineering on the module; removes every type-3 row and keeps all
    /// other rows, as the client does locally on success (1253660, which does not read the reply). Nothing is charged or refunded
    /// (POLICY, not captured). A module without a marker (a retry) answers the current state unchanged. Reply: the craft shape.
    /// </summary>
    private NativeDataReply RemoveSpecial(AccountState account,NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        NativeCombatServices.RequireAlive(account);
        if(!Flag(query,"special"))throw new NativeDataException(400,"Only the experimental effect can be removed.");
        if(catalogue is null)throw new NativeDataException(409,"No local engineering recipe catalogue is configured.");
        var save=Current(account);
        var docked=DockedMarket(save);
        if(docked is null||!catalogue.Engineers.Values.Any(value=>value.MarketId==docked))
            throw new NativeDataException(409,"Experimental effects are removed at an engineer's workshop.");
        var ship=CurrentShip(save);
        var slotName=NativeProfileData.Field(query,"slotName");
        var slot=ship.Modules.SingleOrDefault(value=>value.Name==slotName)??throw new NativeDataException(404,"Unknown native slot.");
        var module=slot.Module??throw new NativeDataException(409,"The native slot is empty.");
        var current=module.Engineering??throw new NativeDataException(409,"The module carries no engineering.");
        if(current.IsMerc)throw new NativeDataException(409,"Factory Merc Gear modifiers are locked.");
        if(current.Modifiers.All(value=>value.Type!=SpecialType))return Reply(account,current,null);
        var engineering=current with{Modifiers=current.Modifiers.Where(value=>value.Type!=SpecialType).ToArray()};
        CommitModule(account,save,ship,slot.Name,module with{Engineering=engineering},save.Materials.ToList());
        return Reply(account,engineering,null);
    }
    internal static void CommitModule(AccountState account,NativeCommanderSave save,NativeShipSnapshot ship,string slotName,NativeModuleSnapshot module,
        IReadOnlyList<NativeMaterialStack> materials)
    {
        var changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slotName?value with{Module=module}:value).ToArray()};
        Commit(account,WithShip(save,changed,save.Snapshot.Credits) with{Materials=materials});
    }

    // ---------- craft ----------
    /// <summary>
    /// Where a blueprint roll may happen. Docked at the engineer's market: any offered recipe (the workshop). Docked anywhere else: the
    /// remote workshop, only for a recipe of the blueprint family pinned at that engineer (PUT pin stores the family's ids).
    /// EVIDENCE (live v45 + client 334925): the remote craft request is the workshop request unchanged (engineerId, slotName, recipeId,
    /// craftCount, overwrite: no remote flag); the remote screen lists only GET crafting/engineer/pin?incShip=1 entries (1254260 -> 3428100,
    /// reader 1251E20 keys each by its engineers id) and decides "remote" from the docked station not being that engineer's base (1F06EB0).
    /// The station menu offers it through the station's workshop service (service 16, 47C2CA0); official journals list "engineer" in
    /// StationServices at 35 of 36 docked stations, carriers and outposts included. POLICY: a remote craft is refused only when the docked
    /// market resolves and does not list the Workshop service (the same flag that writes the document's engineer:"ok"); an unresolved
    /// market is allowed, the client having already gated the service. The rank, material, blueprint and reputation rules are the workshop's.
    /// </summary>
    private void RequireWorkshop(AccountState account,NativeCommanderSave save,EngineeringEngineer engineer,uint recipeId)
    {
        var docked=RequireDockedAt(save,null);
        if(docked==engineer.MarketId)return;
        if(!account.NativeEngineering.Pins.Any(pin=>pin.EngineerId==engineer.Id&&pin.Recipes.Contains(recipeId)))
            throw new NativeDataException(409,"Only a blueprint pinned at this engineer can be crafted away from the engineer's workshop.");
        if(stations is not null&&stations(save.Profile.CurrentSystem,docked) is {} market&&!OffersWorkshop(market))
            throw new NativeDataException(409,"This station has no remote workshop.");
    }
    /// <summary>The Spansh names <see cref="Economy.EconomyMappers.DocumentServices"/> maps to the document's engineer service.</summary>
    private static bool OffersWorkshop(Economy.EconomyMarket market)=>
        Economy.EconomyMappers.DocumentServices.Single(service=>service.Key=="engineer").Spansh.Any(market.HasService);
    /// <summary>A grade whose every modifier is fixed (min = max, as some derived recipes are): every roll gives the same blueprint.</summary>
    internal static bool Fixed(EngineeringRecipe recipe)=>recipe.Modifiers.All(range=>range.Min==range.Max);
    /// <summary>
    /// The module's craft count after one roll from <paramref name="before"/>. Captured: one roll adds one (progress 0.2 .. 1.0).
    /// POLICY: a fixed grade completes on its first roll (count 5, progress 1): further rolls could not change the module, which the
    /// client never confirms, and the next grade needs progress above the progressPercent threshold.
    /// </summary>
    internal static uint CountAfter(EngineeringRecipe recipe,uint before)=>Fixed(recipe)?(uint)RollProgress.Length:before+1;
    private NativeDataReply CraftModule(AccountState account,NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        NativeCombatServices.RequireAlive(account);
        if(catalogue is null)throw new NativeDataException(409,"No local engineering recipe catalogue is configured.");
        var engineer=Find(catalogue,query)??throw new NativeDataException(409,"No local engineering recipe catalogue for this engineer.");
        var recipeId=checked((uint)Long(query,"recipeId",1,uint.MaxValue));
        if(!engineer.Recipes.Contains(recipeId)||!catalogue.Recipes.TryGetValue(recipeId,out var recipe))
            throw new NativeDataException(409,"That recipe is not offered by this engineer.");
        var requested=(uint)Long(query,"craftCount",0,RollProgress.Length);
        var overwrite=Flag(query,"overwrite",required:false);
        var save=Current(account);
        RequireWorkshop(account,save,engineer,recipeId);
        var ship=CurrentShip(save);
        var slotName=NativeProfileData.Field(query,"slotName");
        var slot=ship.Modules.SingleOrDefault(value=>value.Name==slotName)??throw new NativeDataException(404,"Unknown native slot.");
        var module=slot.Module??throw new NativeDataException(409,"The native slot is empty.");
        if(module.Id==0||!catalogue.Fits(recipe,module.Name))throw new NativeDataException(409,"The recipe does not apply to the module in that slot.");
        var stored=Base(account,engineer.Id);
        var state=View(account,engineer,stored,catalogue);
        if(!Unlocked(state)||state.Rank<recipe.Level)throw new NativeDataException(409,"The engineer's rank does not allow this grade.");
        var current=module.Engineering;
        if(current?.IsMerc==true)throw new NativeDataException(409,"Factory Merc Gear modifiers are locked.");
        // Retry of a craft that already committed (the reply was lost): the request still names the count before that roll.
        if(current is not null&&current.RecipeId==recipeId&&current.EngineerId==engineer.Id&&requested<current.CraftCount
            &&CountAfter(recipe,requested)==current.CraftCount&&(!Fixed(recipe)||requested==0))
            return Reply(account,current,recipe);
        bool keepSpecials;
        if(overwrite||current is null)
        {
            if(requested!=0)throw new NativeDataException(409,"A new blueprint starts at craft count 0.");
            keepSpecials=false;
        }
        else if(current.RecipeId==recipeId)
        {
            if(requested!=current.CraftCount)throw new NativeDataException(409,"The craft count differs from the module's blueprint.");
            if(current.CraftCount>=RollProgress.Length)throw new NativeDataException(409,"This grade is complete; apply the next grade.");
            keepSpecials=true;
        }
        else if(catalogue.Recipes.TryGetValue(current.RecipeId,out var previous)&&previous.Convert.Contains(recipeId))
        {
            // EVIDENCE (client 1EFAD90): the next grade opens when the module's progress on this blueprint is strictly above
            // progressPercent / 100 (official 80: after the 4th roll, 0.85). The captured upgrades all followed a 5th roll, which also
            // passes. POLICY: a fixed grade counts as complete at any count (every roll gives the same blueprint; modules rolled before
            // the fixed-grade rule may hold a lower progress).
            if(!(current.Progress>ProgressPercent(catalogue)/100)&&!Fixed(previous))throw new NativeDataException(409,"Complete the current grade first.");
            if(requested!=0)throw new NativeDataException(409,"A new grade starts at craft count 0.");
            keepSpecials=true;
        }
        else throw new NativeDataException(409,"The module has another blueprint; overwrite it explicitly.");
        // The served price (EDO_ENGINEER_PRICING: coins = the captured coin and credit prices; credits = X-157 conversion, no coins), charged
        // once per roll. The request carries no price (3415C20), so the catalogue price is authoritative. Insufficient credits or coins
        // refuse before anything changes.
        var price=recipe.Price(policy.Pricing);
        var credits=save.Snapshot.Credits-price.Credits;
        if(credits<0)throw new NativeDataException(409,"Insufficient credits for this recipe.");
        var coins=save.MercCoins-price.Coins;
        if(coins<0)throw new NativeDataException(409,"Insufficient merc coins for this recipe.");
        // Ingredients are consumed from the commander's microresource inventory (captured: one unit per listed qty per roll).
        var materials=save.Materials.ToList();
        foreach(var ingredient in recipe.Ingredients)
        {
            var index=materials.FindIndex(row=>row.Id==ingredient.Id);
            if(index<0||materials[index].Quantity<ingredient.Quantity)throw new NativeDataException(409,"Insufficient materials for this recipe.");
            materials[index]=materials[index] with{Quantity=materials[index].Quantity-ingredient.Quantity};
        }
        var count=CountAfter(recipe,keepSpecials&&current!.RecipeId==recipeId?current.CraftCount:0u);
        var progress=RollProgress[count-1];
        // Captured: every recipe modifier = min + (max - min) x progress (type 1). Experimental specials (other types) survive a
        // re-roll or grade upgrade of the same blueprint and are dropped by an overwrite.
        var modifiers=recipe.Modifiers.Select(range=>new NativeModuleModifier(range.Name,range.Min+(range.Max-range.Min)*progress,1)).ToList();
        if(keepSpecials)modifiers.AddRange(current!.Modifiers.Where(old=>old.Type!=1&&modifiers.All(value=>value.Name!=old.Name)));
        // EVIDENCE (live v43 + client 334925): the workshop confirms a craft only when the module's modifier vector changes. The craft
        // request (123B3D0, vtable 51A4890) stays in state 3 of 1250D50 until its flag +8 is set (slot 0, 124E1E0); a roll that repeats
        // the module's blueprint never got there and the "crafting" spinner hung, while every roll that changed a value completed
        // (13/13). An HTTP failure releases the request (state 1 -> listener). So a roll that would not change the module is refused.
        if(current is not null&&current.Modifiers.SequenceEqual(modifiers))
            throw new NativeDataException(409,"This roll would not change the module.");
        var engineering=new NativeModuleEngineering{RecipeId=recipe.Id,EngineerId=engineer.Id,RecipeName=recipe.Name,RecipeLevel=recipe.Level,
            RecipeVersion=recipe.Version,CraftCount=count,Progress=progress,Modifiers=modifiers};
        var changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=module with{Engineering=engineering}}:value).ToArray()};
        // Captured: a recipe without a price costs no credits (13 crafts). The debit, materials and module change are one commit.
        var candidate=WithShip(save,changed,credits) with{Materials=materials,MercCoins=coins};
        Commit(account,candidate);
        NativeCommanderStatistics.MercCoinsSpent(account,save.MercCoins-coins,NativeCommanderStatistics.EngineeringSpend);   // 337337 commander/stats
        // The ledger changes only after the save commit succeeded; the enclosing StateStore transaction persists both.
        // Reputation accrues on the presented row (the gate above passed on it, so it is unlocked). In simplified, open and missions
        // mode the first craft makes the presented unlock durable; rank then grows by the captured thresholds (POLICY for grades 4-5).
        // The presented row never lowers the stored rank or reputation, so nothing earned or imported is lost.
        var next=state.Copy();
        next.Reputation=Math.Min(MaximumReputation,next.Reputation+catalogue.Reward(recipe.Level));
        while(next.Rank<5&&next.Reputation>=Hundredths(catalogue.RankThresholds[next.Rank]))next.Rank++;
        account.NativeEngineering.Engineers=[..account.NativeEngineering.Engineers.Where(value=>value.Id!=engineer.Id),next];
        // EVIDENCE (capture full-20261108-114451, Tod McQuinn): the referrals came on the first grade-up to grade 2 at rank 3, with no grade-3 craft; grade-2
        // rerolls and grade-1 crafts at rank 3 did not trigger them. INFERENCE: any grade-up to grade 2 or more at rank 3 or more; a grade-3 craft still refers.
        if(recipe.Level==3||state.Rank>=3&&recipe.Level>=2&&(current is null||current.RecipeLevel<recipe.Level))Refer(account,engineer.Id);
        // EVIDENCE: after every committed roll the official server pushed <engineerUpdate> (RPC0) and the client re-read
        // crafting/engineer/progression and commander/reputation?trigger=EngineerUpdate within 2 ms (see NativeEngineerUpdate).
        if(account.NativeUserId!=0)messages.Publish(account.NativeUserId,next.Rank>state.Rank
            ?NativeEngineerUpdate.Rank(account.NativeUserId,engineer.Id,next.Rank):NativeEngineerUpdate.Reputation(account.NativeUserId,next.Reputation));
        return Reply(account,engineering,recipe);
    }
    /// <summary>
    /// EVIDENCE (journal 2026-10-27, capture full-20261027-024126): The Dweller's first grade-3 craft made Lei Cheung known and Marsha
    /// Hicks invited in the same second; the next progression read showed both. Every grade-3 craft therefore makes the engineers this
    /// one refers (NativeEngineerRequirements, INFERENCE except The Dweller's pair) known, unless they already carry a stored flag (a
    /// repeat changes nothing). Written in the faithful and progression modes, where discovery is shown; the other modes present every
    /// engineer themselves. The meeting step after discovery is the presentation's (Faithful).
    /// </summary>
    private void Refer(AccountState account,uint referrer)
    {
        if(policy.Access.Mode is not(NativeEngineerAccessMode.Faithful or NativeEngineerAccessMode.Progression))return;
        foreach(var rule in NativeEngineerRequirements.ReferredBy(referrer))
            if(Base(account,rule.Id).Progression.Count==0)
                account.NativeEngineering.Engineers=[..account.NativeEngineering.Engineers.Where(value=>value.Id!=rule.Id),new(){Id=rule.Id,Progression=["known"]}];
    }

    // ---------- unlock donation ----------
    internal const int MaximumContribution=100_000_000;
    /// <summary>
    /// PUT crafting/quest/contribute?cmdrId,engineerId,qty,finalQty (empty body). EVIDENCE (full-20261101-000606): Felicity Farseer's
    /// quest {type:commodity, qty:1, progress:0, target:metaalloys}; qty=1, finalQty=1; reply 200 {complete:true, credits, debt,
    /// inventory:[] (the hold after the donation), lastModified{sec,ms}}, credits unchanged; the next progression read showed the row
    /// with quest removed, ranked added, rank 1, progress 0, reputation 0 (journal: EngineerContribution, then EngineerProgress Unlocked
    /// rank 1). Gates: alive, docked at the engineer's market (the commander was on foot in the base, the ship docked there), the
    /// presented row carries a quest (faithful and easy mode, or an imported quest in progression mode; the other modes never present one: 409).
    /// INFERENCE: qty is units (commodity, microresource) or credits (credits, bounty, bond); a partial donation answers complete:false and
    /// stores the accumulated progress; finalQty is accepted but not checked (in the only sample it equals qty, the progress after and
    /// the units held before). POLICY: qty above what the quest still needs is refused; credits quests debit the balance, bounty and
    /// bond quests consume held voucher value of that type, microresource quests consume the named ship material (save Materials,
    /// matched by name case-insensitively, the store crafts consume). EVIDENCE (static, image ed5a8f8c): completion 1F03260 kind 3
    /// (microresource) reads the reply's microresources object and passes it to 23FFF00, the parser the craft reply handler 12568A0
    /// also uses: inventory rows need id, qty, type and capacity. So a microresource donation also answers microresources in the craft
    /// reply's shape {inventory{id:{id,type,capacity,qty}},discovered{}}; INFERENCE: its position after lastModified (the client looks
    /// it up by name; no such reply was captured). The other kinds keep the captured members only.
    /// </summary>
    private NativeDataReply ContributeToQuest(AccountState account,NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        NativeCombatServices.RequireAlive(account);
        if(catalogue is null)throw new NativeDataException(409,"No local engineering recipe catalogue is configured.");
        var engineer=Find(catalogue,query)??throw new NativeDataException(409,"No local engineering recipe catalogue for this engineer.");
        var quantity=Long(query,"qty",1,MaximumContribution);
        if(query.ContainsKey("finalQty"))Long(query,"finalQty",0,long.MaxValue);
        var save=Current(account);
        RequireDockedAt(save,engineer.MarketId);
        var state=View(account,engineer,Base(account,engineer.Id),catalogue);
        if(state.Quest is not {} quest||Unlocked(state))throw new NativeDataException(409,"This engineer has no open unlock requirement.");
        var (type,needed,progress,target)=QuestTerms(quest);
        if(quantity>needed-progress)throw new NativeDataException(409,"The contribution exceeds what this engineer still requires.");
        var vouchers=account.NativeCombat.Vouchers;
        switch(type)
        {
            case EngineerQuest.Commodity:
            {
                var ship=CurrentShip(save);
                var cargo=ship.Cargo.ToList();
                bool Matches(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,target,StringComparison.OrdinalIgnoreCase);
                if(cargo.Where(Matches).Sum(row=>(long)row.Quantity)<quantity)throw new NativeDataException(409,"Insufficient cargo for this contribution.");
                var remaining=quantity;
                for(var index=0;index<cargo.Count&&remaining>0;)
                {
                    var row=cargo[index];
                    if(!Matches(row)||row.Quantity==0){index++;continue;}
                    var take=(uint)Math.Min(row.Quantity,remaining);remaining-=take;var left=row.Quantity-take;
                    if(left==0){cargo.RemoveAt(index);continue;}
                    cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
                    index++;
                }
                Commit(account,WithShip(save,ship with{Cargo=cargo.ToArray()},save.Snapshot.Credits));
                break;
            }
            case EngineerQuest.Microresource:
            {
                var materials=save.Materials.ToList();
                var index=materials.FindIndex(row=>string.Equals(row.Name,target,StringComparison.OrdinalIgnoreCase));
                if(index<0||materials[index].Quantity<quantity)throw new NativeDataException(409,"Insufficient materials for this contribution.");
                materials[index]=materials[index] with{Quantity=materials[index].Quantity-(int)quantity};
                Commit(account,save with{Materials=materials});
                break;
            }
            case EngineerQuest.Credits:
                if(save.Snapshot.Credits<quantity)throw new NativeDataException(409,"Insufficient credits for this contribution.");
                Commit(account,save with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-quantity}});
                break;
            case EngineerQuest.Bounty or EngineerQuest.Bond:
            {
                if(vouchers.Where(value=>value.Type==type).Sum(value=>value.Value)<quantity)throw new NativeDataException(409,"Insufficient vouchers for this contribution.");
                var remaining=quantity;var next=new List<NativeVoucher>();
                foreach(var voucher in vouchers)
                {
                    if(voucher.Type!=type||remaining==0){next.Add(voucher);continue;}
                    var take=Math.Min(voucher.Value,remaining);remaining-=take;
                    if(voucher.Value>take)next.Add(UnknownMembers.Carry(voucher,new NativeVoucher{FactionId=voucher.FactionId,FactionName=voucher.FactionName,Type=voucher.Type,Value=voucher.Value-take,
                        Quantity=voucher.Quantity,AxValue=Math.Min(voucher.AxValue,voucher.Value-take),IssuerSystem=voucher.IssuerSystem,Victims=voucher.Victims}));
                }
                vouchers=next;
                break;
            }
            default:throw new NativeDataException(409,"This unlock requirement cannot be contributed to locally.");
        }
        // The ledgers change only after the save commit succeeded; the enclosing StateStore transaction persists them with the save.
        account.NativeCombat.Vouchers=vouchers;
        var complete=progress+quantity>=needed;
        var stored=UnknownMembers.Carry(state,complete
            ?new NativeEngineerProgress{Id=engineer.Id,Rank=Math.Max(1,state.Rank),Reputation=state.Reputation,Progression=[..UnlockedFlags]}
            :new NativeEngineerProgress{Id=engineer.Id,Rank=state.Rank,Reputation=state.Reputation,Progression=[..state.Progression],Quest=WithProgress(quest,progress+quantity)});
        account.NativeEngineering.Engineers=[..account.NativeEngineering.Engineers.Where(value=>value.Id!=engineer.Id),stored];
        var after=Current(account);
        var now=(clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()))();
        // EVIDENCE (official, capture full-20261108-114451, Tod McQuinn, bounty 100000): complete, credits, debt and an emptied voucher object; no cargo members.
        if(type is EngineerQuest.Bounty or EngineerQuest.Bond)
            return NativeDataReply.Json(new JsonObject{["complete"]=complete,["credits"]=after.Snapshot.Credits,["debt"]=after.Profile.Debt,
                ["voucher"]=new JsonObject{["id"]=null,["faction_id"]=null,["type"]=null,["value"]=0,["active"]=true}});
        JsonNode inventory;
        using(var document=NativeMarketServices.Inventory(account))inventory=JsonNode.Parse(document.RootElement.GetRawText())!;
        var reply=new JsonObject{["complete"]=complete,["credits"]=after.Snapshot.Credits,["debt"]=after.Profile.Debt,
            ["inventory"]=inventory,["lastModified"]=new JsonObject{["sec"]=now,["ms"]=0}};
        if(type==EngineerQuest.Microresource)reply["microresources"]=NativeMaterials.Document(after.Materials);
        return NativeDataReply.Json(reply);
    }
    /// <summary>The quest's terms; a stored or imported quest that is not the captured shape is refused rather than guessed.</summary>
    private static (string Type,long Needed,long Progress,string? Target) QuestTerms(JsonObject quest)
    {
        var type=quest["type"] is JsonValue t&&t.TryGetValue<string>(out var text)?text:"";
        var needed=Whole(quest["qty"]);var progress=quest["progress"] is null?0:Whole(quest["progress"]);
        var target=quest["target"] is JsonValue g&&g.TryGetValue<string>(out var symbol)?symbol:null;
        if(type.Length==0||needed<=0||progress<0||progress>=needed||type is EngineerQuest.Commodity or EngineerQuest.Microresource&&string.IsNullOrEmpty(target))
            throw new NativeDataException(409,"This engineer's unlock requirement is not in a recognised shape.");
        return (type,needed,progress,target);
    }
    /// <summary>A non-negative whole quest number, else -1. Numbers from a parsed document and from the ledger's own objects (int, long or
    /// double backed) are read alike.</summary>
    private static long Whole(JsonNode? node)
    {
        if(node is not JsonValue value||value.GetValueKind()!=JsonValueKind.Number)return -1;
        var text=value.ToJsonString();
        if(long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var whole))return whole;
        return double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var real)&&real==Math.Floor(real)&&real is >=0 and <=1e15?(long)real:-1;
    }
    private static JsonObject WithProgress(JsonObject quest,long progress)
    {
        var copy=quest.DeepClone().AsObject();
        copy["progress"]=progress;
        return copy;
    }
    /// <summary>
    /// Captured reply: credits, debt, mercCoins, blueprint, progress, craftCount, cargo{inventory,lastModified}, microresources. The
    /// client stores these absolute balances (12568A0 -> 2590CC0 / 25966D0) and does not subtract the price again. mercCoins is the
    /// commander's coin balance after the craft (NativeCommanderSave.MercCoins).
    /// </summary>
    private NativeDataReply Reply(AccountState account,NativeModuleEngineering engineering,EngineeringRecipe? recipe)
    {
        var save=Current(account);
        var blueprint=new JsonArray();
        // The client installs this array as the module's whole modifier vector (124E9F0 -> 1236BB0 -> 4391B00 -> 213BA70 replaces it), so
        // the kept experimental marker (type 3, last row in every captured savegame module) must be returned too, or the client would
        // show the module without it until the next reload while the server keeps it.
        foreach(var modifier in engineering.Modifiers.Where(value=>recipe is null||value.Type!=1||recipe.Modifiers.Any(range=>range.Name==value.Name)))
            blueprint.Add(new JsonObject{["name"]=modifier.Name,["value"]=modifier.Value,["type"]=modifier.Type});
        var now=(clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()))();
        JsonNode cargo;
        using(var inventory=NativeMarketServices.Inventory(account))cargo=JsonNode.Parse(inventory.RootElement.GetRawText())!;
        return NativeDataReply.Json(new JsonObject
        {
            ["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,["mercCoins"]=save.MercCoins,["blueprint"]=blueprint,
            ["progress"]=engineering.Progress,
            ["cargo"]=new JsonObject{["inventory"]=cargo,["lastModified"]=new JsonObject{["sec"]=now,["ms"]=0}},
            ["microresources"]=NativeMaterials.Document(save.Materials),
            // Captured member order (19/19 official craft replies): craftCount comes last.
            ["craftCount"]=engineering.CraftCount
        });
    }
    private static EngineeringEngineer? Find(NativeEngineeringCatalogue? catalogue,IReadOnlyDictionary<string,string> query)
    {
        var id=checked((uint)Long(query,"engineerId",1,uint.MaxValue));
        return catalogue is not null&&catalogue.Engineers.TryGetValue(id,out var engineer)?engineer:null;
    }
    private static string Key(uint id)=>id.ToString(CultureInfo.InvariantCulture);
}
