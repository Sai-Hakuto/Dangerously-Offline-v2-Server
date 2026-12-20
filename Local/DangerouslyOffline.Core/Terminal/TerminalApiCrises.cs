using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>GET crises (Mission Control, TERMINAL-API.md section 12): a short store read for the commander's system, then the list outside every gate, as the reputation read does.</summary>
public sealed partial class TerminalApi
{
    private async Task<GameLinkReply> CrisisReadAsync(string accountId,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        if(source.CrisisBoard is not {} board)return Error(404,"not_found",Tr("Не найдено.","Not found."));
        NativeCrisisQuery query;
        try{query=NativeCrisisQuery.Parse(fields);}
        catch(ArgumentException error){return Error(400,"bad_request",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]=error.ParamName});}
        (bool Known,ulong System,string Seq) commander;
        try
        {
            commander=await source.ReadAsync(state=>
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return (false,0UL,"");
                return (true,account.NativeSave.Profile.CurrentSystem,bus?.Position(accountId)??"e0:0");
            }).ConfigureAwait(false);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
        if(!commander.Known)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
        var now=clock();
        var data=board.Read(commander.System,query,now);
        return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(now),["seq"]=commander.Seq},["data"]=data});
    }
}
