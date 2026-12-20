using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>GET market and GET routes (TERMINAL-API.md section 13): one short store read for the commander's system, free hold, credits and the market deltas, then the search outside every gate, as GET crises.</summary>
public sealed partial class TerminalApi
{
    private async Task<GameLinkReply> RouteReadAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        if(source.RouteFinder is not {} finder)return Error(404,"not_found",Tr("Не найдено.","Not found."));
        NativeRouteQuery query;
        try{query=route=="routes"?NativeRouteQuery.Parse(fields):NativeRouteQuery.Parse(new Dictionary<string,string>());}
        catch(ArgumentException error){return Error(400,"bad_request",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]=error.ParamName});}
        ulong marketId=0;
        if(route=="market"&&fields.TryGetValue("market",out var marketText)&&marketText.Length>0&&!ulong.TryParse(marketText,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out marketId))
            return Error(400,"bad_request",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="market"});
        (bool Known,NativeRouteContext? Context,string Seq) commander;
        try
        {
            commander=await source.ReadAsync(state=>
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return (false,null,"");
                var save=account.NativeSave;
                var current=save.ExportCurrent(account).Snapshot;
                var vessel=current.Vessels.FirstOrDefault(ship=>ship.Id==current.CurrentVesselId);
                var free=vessel is null?0:Math.Max(0,NativeStationModel.CargoCapacity(vessel)-vessel.Cargo.Sum(row=>(long)row.Quantity));
                // The loaded state belongs to this read alone and a market commit replaces the map instead of changing it, so the reference is safe outside the store.
                return (true,new NativeRouteContext(save.Profile.CurrentSystem,free,account.Commander.Credits,state.MarketDeltas),bus?.Position(accountId)??"e0:0");
            }).ConfigureAwait(false);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
        if(!commander.Known||commander.Context is null)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
        if(!finder.TryEnter())return Busy();
        try
        {
            var seconds=clock();var now=seconds*1000;
            // The terminal's clock is Unix milliseconds for the market model, like market/list.
            var data=route=="routes"?finder.Routes(commander.Context,query,now):finder.Market(commander.Context,fields.GetValueOrDefault("system") is {Length:>0} name?name:null,marketId,now);
            return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(seconds),["seq"]=commander.Seq},["data"]=data});
        }
        finally{finder.Leave();}
    }
}
