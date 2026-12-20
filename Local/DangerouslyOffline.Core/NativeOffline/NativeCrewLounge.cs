using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// The station crew lounge (GET npccrew/market/list, PUT npccrew/market/hire). Shapes PROVEN by capture full-20261025-194220-0a8ea3
/// (one list, two hires): the lounge is an id-keyed object of five candidates, one per combat rank 0..4, with name null (the client
/// names and voices the NPC itself and sends npcName/npcVoice on hire). A hire debits exactly purchaseCost and answers
/// {credits, debt, purchaseCost, crewLounge, currentCrew}; the hired candidate leaves the lounge and a new candidate of the same rank
/// is appended; the new crew member is OnShoreLeave with hired=false and onShoreLeaveSince=false in that reply (timestamps afterwards).
/// LOCAL POLICY: candidates are derived deterministically from (commander, market, rank, generation); the per-market generation
/// counters live in NativeProfileLedger.CrewLounge, so a list is stable and a hired id never returns. faction_id is "0" (no
/// station faction is attached to a candidate locally). Hired-row nextWages/resurrectCost are captured for ranks 0 and 4 only;
/// ranks 1..3 are interpolated (POLICY). Hiring keeps the import rules: at most MaximumCrew members, total wage share below 1.
/// See testing_tools/living-world/backend/TEST-CHEATS.md.
/// </summary>
internal static class NativeCrewLounge
{
    /// <summary>Captured candidate tiers (rank = index).</summary>
    internal sealed record Tier(int Rank,int Skill,long Cost,decimal Wages,long LoungeResurrect,decimal NextWages,long HiredResurrect);
    internal static readonly Tier[] Tiers=
    [
        new(0,0,15_000,0.02m,20_000,0.06m,40_000),
        new(1,25,30_000,0.04m,40_000,0.09m,80_000),
        new(2,100,55_000,0.06m,70_000,0.12m,140_000),
        new(3,300,90_000,0.09m,120_000,0.16m,240_000),
        new(4,650,150_000,0.12m,200_000,0.2m,325_000)
    ];
    private const int MaximumMarkets=4096,MaximumName=64,MaximumVoice=99;
    /// <summary>Candidate ids live in the captured magnitude (≈1.0e18) and never collide with small imported ids.</summary>
    private const ulong IdBase=1_000_000_000_000_000_000UL,IdSpan=8_000_000_000_000_000_000UL;

    internal sealed record Candidate(ulong Id,Tier Tier,string Gender);

    internal static IReadOnlyList<Candidate> Candidates(AccountState account,ulong market)
    {
        var lounge=account.NativeProfile.CrewLounge;
        return Tiers.Select(tier=>Make(account,market,tier,lounge.GetValueOrDefault(Key(market,tier.Rank)))).ToArray();
    }
    private static string Key(ulong market,int rank)=>string.Create(CultureInfo.InvariantCulture,$"{market}:{rank}");
    private static Candidate Make(AccountState account,ulong market,Tier tier,int generation)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,$"crew-lounge:{account.NativeUserId}:{market}:{tier.Rank}:{generation}")));
        var id=IdBase+BinaryPrimitives.ReadUInt64LittleEndian(hash)%IdSpan;
        return new(id,tier,(hash[8]&1)==0?"F":"M");
    }

    /// <summary>The captured lounge row (name null, faction_id a string).</summary>
    internal static JsonObject LoungeRow(Candidate candidate,AccountState account,ulong market)=>new()
    {
        ["id"]=candidate.Id,["name"]=null,["commander_id"]=account.NativeUserId,["gender"]=candidate.Gender,["role"]="None",["fighterSlot"]=null,
        ["onShoreLeaveSince"]=null,["skillCombat"]=candidate.Tier.Skill,["rankCombat"]=candidate.Tier.Rank,["purchaseCost"]=candidate.Tier.Cost,
        ["wages"]=candidate.Tier.Wages,["totalWages"]=0,["initialSkillCombat"]=candidate.Tier.Skill,["initialRankCombat"]=candidate.Tier.Rank,
        ["initialWages"]=candidate.Tier.Wages,["hired"]=null,["homemarket_id"]=market,["faction_id"]="0",["pendingResurrect"]=false,
        ["resurrectCost"]=candidate.Tier.LoungeResurrect
    };
    internal static JsonObject Lounge(AccountState account,ulong market)
    {
        var lounge=new JsonObject();
        foreach(var candidate in Candidates(account,market))lounge[candidate.Id.ToString(CultureInfo.InvariantCulture)]=LoungeRow(candidate,account,market);
        return lounge;
    }

    /// <summary>
    /// The crew lounge at the commander's own fleet carrier (POLICY, owner request 2026-11-02): candidates only while the concourse bar (roster role
    /// bartender) is installed and running; otherwise the official empty lounge. EVIDENCE (official visitor capture full-20261030-045438, a player
    /// carrier whose bartender was "unmanned"): the starsystem entry served crewlounge "ok", the docked client still sent
    /// GET npccrew/market/list?marketId=&lt;carrier market&gt; and the reply was 200 {"crewLounge":[]} (an empty array). So the lounge screen does not
    /// depend on a service flag (the owned carrier keeps crewlounge "ok", NativeCarrierManagement.SiteServices); only its content is gated.
    /// Other carriers (synthetic, pack, another account's) are not gated here.
    /// </summary>
    internal static bool ClosedCarrierLounge(AccountState account,ulong market)
        =>account.NativeFleetCarrier?.ByMarket(market) is {} carrier&&carrier.Crew?.GetValueOrDefault(BarRole) is not {Enabled:true};
    internal const string BarRole="bartender";

    internal static NativeDataReply List(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var save=Current(account);RequireDocked(save,query);
        var market=ULong(query,"marketId");
        // Captured official empty lounge at a carrier: an array, not an object.
        if(ClosedCarrierLounge(account,market))return NativeDataReply.Json(new JsonObject{["crewLounge"]=new JsonArray()});
        return NativeDataReply.Json(new JsonObject{["crewLounge"]=Lounge(account,market)});
    }

    internal static NativeDataReply Hire(AccountState account,IReadOnlyDictionary<string,string> query,long now)
    {
        var save=Current(account);RequireDocked(save,query);
        var market=ULong(query,"marketId");var id=ULong(query,"npcId");var cost=Long(query,"cost",0);
        // POLICY: no candidates at the commander's carrier without a running bar (List serves the empty lounge there).
        if(ClosedCarrierLounge(account,market))throw new NativeDataException(404,"No local crew member is available with that identity.");
        var name=NativeProfileData.Field(query,"npcName").Trim();
        if(name.Length is 0 or >MaximumName||name.Any(char.IsControl))throw new NativeDataException(400,"Invalid native field: npcName");
        var voice=query.ContainsKey("npcVoice")?(int)Long(query,"npcVoice",0,MaximumVoice):0;
        var candidate=Candidates(account,market).FirstOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"No local crew member is available with that identity.");
        if(cost!=candidate.Tier.Cost)throw new NativeDataException(409,"Native crew price differs from the server price.");
        var profile=account.NativeProfile;
        if(profile.Crew.Count>=NativeProfileImport.MaximumCrew)throw new NativeDataException(409,"The local crew roster is full.");
        if(profile.Crew.Sum(value=>value.Wages)+candidate.Tier.Wages>=1m)throw new NativeDataException(409,"Crew shares would reach the whole income.");
        if(profile.Crew.Any(value=>value.Id==id))throw new NativeDataException(409,"That crew member is already employed.");
        var key=Key(market,candidate.Tier.Rank);
        if(!profile.CrewLounge.ContainsKey(key)&&profile.CrewLounge.Count>=MaximumMarkets)throw new NativeDataException(409,"The local crew lounge ledger is full.");
        var credits=Settle(save.Snapshot.Credits,candidate.Tier.Cost,save.Snapshot.Credits-candidate.Tier.Cost);
        Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        // The roster and the lounge generation change only after the debit committed.
        var member=new NativeCrewMember{Id=id,Name=name,Wages=candidate.Tier.Wages,TotalWages=0,Role="OnShoreLeave",Document=HiredDocument(candidate,name,voice,market,now)};
        profile.Crew.Add(member);
        profile.CrewLounge[key]=checked(profile.CrewLounge.GetValueOrDefault(key)+1);
        var rows=NativeProfileImport.CrewRows(account);
        // Captured: the member just hired reads hired=false and onShoreLeaveSince=false in the hire reply only.
        if(rows[^1] is JsonObject fresh){fresh["hired"]=false;fresh["onShoreLeaveSince"]=false;}
        // Captured order: the refilled candidate is appended after the remaining ones.
        var lounge=new JsonObject();
        var remaining=Candidates(account,market).ToList();
        var refilled=remaining.Single(value=>value.Tier.Rank==candidate.Tier.Rank);
        foreach(var value in remaining.Where(value=>value!=refilled).Append(refilled))
            lounge[value.Id.ToString(CultureInfo.InvariantCulture)]=LoungeRow(value,account,market);
        return NativeDataReply.Json(new JsonObject{["credits"]=credits,["debt"]=save.Profile.Debt,["purchaseCost"]=candidate.Tier.Cost,["crewLounge"]=lounge,["currentCrew"]=rows});
    }

    /// <summary>The captured currentCrew row shape without commander_id (CrewRow inserts it after gender).</summary>
    private static JsonElement HiredDocument(Candidate candidate,string name,int voice,ulong market,long now)
    {
        var tier=candidate.Tier;
        var row=new JsonObject
        {
            ["id"]=candidate.Id,["name"]=name,["voice"]=voice,["gender"]=candidate.Gender,["role"]="OnShoreLeave",["onShoreLeaveSince"]=now,
            ["skillCombat"]=tier.Skill,["rankCombat"]=tier.Rank,["nextRankCombat"]=tier.Rank,["progressCombat"]=0,["purchaseCost"]=tier.Cost,
            ["wages"]=tier.Wages,["nextWages"]=tier.NextWages,["totalWages"]=0,["totalKills"]=0,["initialSkillCombat"]=tier.Skill,
            ["initialRankCombat"]=tier.Rank,["initialWages"]=tier.Wages,["pendingResurrect"]=false,["resurrectCost"]=tier.HiredResurrect,
            ["hired"]=now,["homemarket_id"]=market,["faction_id"]=0
        };
        using var document=JsonDocument.Parse(row.ToJsonString());
        return document.RootElement.Clone();
    }
}
