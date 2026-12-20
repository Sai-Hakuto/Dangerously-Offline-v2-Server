using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// Squadron reads and the hired-crew roster of an imported profile (NativeProfileImport). Without an imported squadron the commander
/// is not in a squadron: member/info answers the non-member document <c>{"openApplications":[]}</c> (LOCAL POLICY: the non-member
/// shape was never captured; every captured member/info carries squadron, member and openApplications, and a commander outside any
/// squadron can only hold the applicant-side member, here empty), and the reads that name a squadronId answer 404 (a non-member never
/// learns one). Without a staged reference document, resources/squadron/perks is the imported catalogue. Documents are served in their captured shapes with the identity placeholders
/// filled (this server's commander id, the configured name, the synthetic squadron). See PROFILE-IMPORT.md.
/// </summary>
internal static class NativeSquadronServices
{
    internal const string MemberInfo="/2.0/elite/squadron/member/info",MemberList="/2.0/elite/squadron/member/list",
        ManagementInfo="/2.0/elite/squadron/management/info",BankState="/2.0/elite/squadron/bank/state",NewsList="/2.0/elite/squadron/news/list",
        NewsFeats="/2.0/elite/squadron/news/feats",Perks="/2.0/elite/resources/squadron/perks";
    internal static readonly string[] Paths=[MemberInfo,MemberList,ManagementInfo,BankState,NewsList,NewsFeats];

    internal static NativeDataReply? Handle(AccountState account,string method,string path,
        IReadOnlyDictionary<string,string> query,byte[] body)
    {
        var profile=account.NativeProfile;
        if(path==Perks)
        {
            if(profile.SquadronPerks is not {} perks)return null;
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            return NativeDataReply.Json(perks);
        }
        var key=path switch{MemberInfo=>"memberInfo",MemberList=>"memberList",ManagementInfo=>"managementInfo",BankState=>"bankState",
            NewsList=>"newsList",NewsFeats=>"newsFeats",_=>null};
        if(key is null)return null;
        if(profile.Squadron is not {} squadron)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            if(path==MemberInfo)return NativeDataReply.Json(new JsonObject{["openApplications"]=new JsonArray()});
            throw new NativeDataException(404,"No local squadron exists with that identity.");
        }
        // A document the imported bundle does not carry stays the documented gap (501).
        if(!squadron.Documents.TryGetValue(key,out var document))return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        // Every captured squadron read except member/info names the squadron; another id is not a squadron this commander belongs to.
        if(path!=MemberInfo&&(!query.TryGetValue("squadronId",out var text)||!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id!=squadron.Id))
            throw new NativeDataException(404,"No local squadron exists with that identity.");
        var reply=NativeProfileImport.Identity(document,account);
        if(path==BankState)NativeSquadronBank.Overlay(reply,account);
        if(path==MemberInfo)SquadronCarrier(reply,account);
        return NativeDataReply.Json(reply);
    }

    /// <summary>
    /// member/info: squadron.squadron_carrier = the squadron's carrier {body_site_id, market_id, starsystem_address, vanity_name} while the commander's
    /// squadron owns one (NativeFleetCarrierLedger.SquadronCarrier of this squadron), else the stored value (null as imported).
    /// <para>EVIDENCE (capture full-20261101-000606, GET squadron/info of another squadron): squadron.squadron_carrier is an object with exactly
    /// these four members (numbers, and a string vanity_name), null for a squadron without a carrier (072857, the imported member/info); the
    /// client reads the member (literal "squadron_carrier", parser 3225960). UNKNOWN: vanity_name's encoding (hex or plain); POLICY hex, as every
    /// carrier vanity name of the fleetcarrier documents (the one captured value is not compared here: private).</para>
    /// </summary>
    internal static void SquadronCarrier(JsonNode reply,AccountState account)
    {
        if(reply["squadron"] is not JsonObject squadron||account.NativeFleetCarrier?.SquadronCarrier is not {} carrier
            ||account.NativeProfile.Squadron is not {} membership||carrier.SquadronId!=membership.Id)return;
        squadron["squadron_carrier"]=new JsonObject{["body_site_id"]=carrier.Id,["market_id"]=carrier.MarketId,["starsystem_address"]=carrier.SystemAddress,
            ["vanity_name"]=NativeProfileImport.Hex(carrier.VanityName)};
    }

    /// <summary>PUT npccrew/assign for imported crew: sets each named member's role and answers the whole roster ({"npccrew":[...]}).</summary>
    internal static NativeDataReply? Assign(AccountState account,JsonElement assignment)
    {
        var crew=account.NativeProfile.Crew;
        if(crew.Count==0)return null;
        var changes=new List<(NativeCrewMember Member,string Role)>();
        foreach(var entry in assignment.EnumerateObject())
        {
            var id=ulong.Parse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture);
            var member=crew.FirstOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"No local crew member is employed with that identity.");
            var role=entry.Value.GetProperty("role").GetString()??"";
            if(role is not("Active" or "ActiveInFighter" or "OnShoreLeave" or "None"))throw new NativeDataException(400,"Invalid native crew role.");
            changes.Add((member,role));
        }
        foreach(var (member,role) in changes)member.Role=role;
        return NativeDataReply.Json(new JsonObject{["npccrew"]=NativeProfileImport.CrewRows(account)});
    }

    /// <summary>PUT npccrew/fire for imported crew: removes the member and answers the remaining roster ({"currentCrew":[...]}).</summary>
    internal static NativeDataReply? Fire(AccountState account,ulong id)
    {
        var crew=account.NativeProfile.Crew;
        if(crew.FirstOrDefault(value=>value.Id==id) is not {} member)return null;
        crew.Remove(member);
        return NativeDataReply.Json(new JsonObject{["currentCrew"]=NativeProfileImport.CrewRows(account)});
    }
}
