using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// Creates the six local read documents for a validated, single-founder squadron.
/// Member and author fields use the same serve-time substitutions as NativeProfileImport.
/// The documents follow the captured GET schemas. Empty permissions,
/// neutral affiliations and absent cosmetics are local defaults pending client confirmation.
/// </summary>
internal static class NativeSquadronFactory
{
    internal static NativeSquadronMembership Create(AccountState account,uint id,string name,string tag,long now)
    {
        var timestamp=DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        var ranks=account.NativeProfile.Ranks;
        JsonObject Details(string text)=>new()
        {
            ["date"]=now,["text"]=text,["author"]=NativeProfileImport.CommanderPlaceholder,["cmdr_id"]=0,["user_id"]=0
        };
        var squadron=new JsonObject
        {
            ["id"]=id,["name"]=name,["nameDetails"]=Details(name),["nameCanBeChangedFromTs"]=now,
            ["tag"]=tag,["tagDetails"]=Details(tag),["tagCanBeChangedFromTs"]=now,
            ["ownerId"]=0,["platform"]="PC",["created"]=timestamp,["created_ts"]=now,["acceptingNewMembers"]=0,
            ["powerId"]=0,["powerName"]="",["superpowerId"]=0,["superpowerName"]="",["factionId"]=0,["factionName"]="",
            ["factionHomeSystemId"]=null,["factionHomeSystemName"]=null,["deleteAfter"]="",
            ["credits_balance"]=0,["credits_in"]=0,["credits_out"]=0,["userTags"]=new JsonArray(),
            ["memberCount"]=1,["full"]=false,["publicComms"]=false,["publicCommsOverride"]=false,["publicCommsAvailable"]=false,
            ["logo"]=new JsonArray(),["banner"]="",["description"]="",["descriptionDetails"]=Details(""),
            ["motto"]="",["mottoDetails"]=Details(""),["squadron_carrier"]=null,["isMentoring"]=false,
            ["perks"]=new JsonObject{["primary"]="",["secondary"]="",["cooldowns"]=new JsonObject{["primary"]=null,["secondary"]=null}},
            ["active7Days"]=1,["active30Days"]=1
        };
        var member=new JsonObject
        {
            ["squadron_id"]=id,["member_id"]=0,["user_id"]=0,["rank_id"]=0,["name"]=NativeProfileImport.CommanderHexPlaceholder,
            ["joined"]=timestamp,["joined_ts"]=now,["expires_ts"]=0,["status"]="MEMBER",["requested"]=timestamp,["requested_ts"]=now,
            ["requestletter"]=null,["credit_contributions"]=0,["presence"]=true,["biography"]="",
            ["lastInteractionTs"]=now,["lastSquadronInteractionTs"]=now,["lastSquadronInteractionCmdr"]=null,
            ["lastInvitedBy"]=null,["lastApprovedBy"]=null,["lastRevokedBy"]=null,["lastRejectedBy"]=null,["lastBlockedBy"]=null,
            ["deleted_by_applicant"]=false,["deleted_by_squadron"]=false,
            ["rankCombat"]=ranks.GetValueOrDefault("combat"),["rankExplore"]=ranks.GetValueOrDefault("explore"),
            ["rankTrade"]=ranks.GetValueOrDefault("trade"),["rankCqc"]=ranks.GetValueOrDefault("cqc"),
            ["soldierRank"]=ranks.GetValueOrDefault("soldier"),["exobiologistRank"]=ranks.GetValueOrDefault("exobiologist"),
            ["empireRank"]=ranks.GetValueOrDefault("empire"),["federationRank"]=ranks.GetValueOrDefault("federation"),
            ["powerRank"]=ranks.GetValueOrDefault("power"),["powerId"]=account.NativePowerplay.PowerId,
            ["lastOnline"]=timestamp,["lastOnline_ts"]=now,["lastLocationId"]=null,["lastLocation"]="",
            ["shipName"]="",["shipModel"]="",["userPlayTime"]=0,["systemAddr"]=account.NativeSave?.Profile.CurrentSystem??0
        };
        var listed=member.DeepClone().AsObject();
        listed["officer_note"]="";listed["officer_note_last_update"]=timestamp;
        listed["avatar"]="";listed["avatarXML"]="";listed["privateGroupId"]=0;
        listed["state"]="online";listed["canInviteToTeam"]=false;listed["gameVersion"]="";
        var listing=new JsonObject
        {
            ["onlineCount"]=1,["pendingCount"]=0,["recruitmentMessage"]="",["recruitmentMessageDetails"]=Details("")
        };
        var log=new JsonObject{["squadron"]=new JsonArray(),["membership"]=new JsonArray()};
        var news=new JsonObject
        {
            ["squadron_news"]=new JsonArray(),["squadron_admin_log"]=log,["squadron_activities"]=new JsonArray(),["squadron_feats"]=new JsonArray()
        };
        return new NativeSquadronMembership
        {
            Id=id,Name=name,Tag=tag,BankCredits=0,MissionCreditBoost=0,LocalFounder=true,
            Documents=new(StringComparer.Ordinal)
            {
                ["memberInfo"]=Document(new(){["squadron"]=squadron,["member"]=member,["openApplications"]=new JsonArray()}),
                ["memberList"]=Document(new(){["members"]=new JsonArray(listed),["squadron"]=listing}),
                ["managementInfo"]=Management(),
                ["bankState"]=Bank(id),
                ["newsList"]=Document(new(){["squadron"]=news}),
                ["newsFeats"]=Document(new(){["squadron_feats"]=new JsonArray()})
            }
        };
    }

    private static JsonElement Management()
    {
        var ranks=new JsonArray();
        // Rank 5 sorts directly below the founder in the native roster.
        ReadOnlySpan<int> ranking=[0,2,3,4,5,1];
        for(int rank=0;rank<ranking.Length;rank++)
            ranks.Add(new JsonObject
            {
                ["rank_id"]=rank,["name"]="$Squadron_DefaultRankName_Rank"+rank.ToString(CultureInfo.InvariantCulture)+";",
                ["permissions"]="",["ranking"]=ranking[rank],["rank_icon"]=""
            });
        return Document(new(){["permission_choices"]=new JsonArray(),["rank_permissions"]=ranks});
    }

    private static JsonElement Bank(uint id)
    {
        // One general account. The same identifier links the balance row for NativeSquadronBank.Overlay.
        var general=new JsonObject
        {
            ["account_id"]=id,["name"]="General",["type"]="general",["storage"]="credits",
            ["ranks"]=new JsonArray(),["commander_id"]=null
        };
        var bank=new JsonObject
        {
            ["walletBeginningBalance"]=0,["accounts"]=new JsonArray(general),
            ["credits"]=new JsonArray(new JsonObject{["account_id"]=id,["balance"]=0}),
            ["commodities"]=new JsonArray(),["microresources"]=new JsonArray(),["ships"]=new JsonArray(),
            ["maxGroupsPerCategory"]=5,["disallowed"]=new JsonObject{["microresources"]=new JsonArray()}
        };
        return Document(new(){["bank"]=bank});
    }

    private static JsonElement Document(JsonObject root)
    {
        using var document=JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }
}
