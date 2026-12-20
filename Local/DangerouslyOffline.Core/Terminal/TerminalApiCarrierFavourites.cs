using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The owner's favourite carrier destinations (owner request 2026-11-13; TERMINAL-API.md 11.6): stored per account in <see cref="NativeTerminalLedger.Favourites"/>,
/// listed in GET carrier/route (<c>favourites</c>) and GET carrier/favourites, changed by POST carrier/favourites (add), carrier/favourites/{systemAddr}/rename and
/// carrier/favourites/{systemAddr}/remove through the carrier action pipeline (idempotency key, stored reply). A favourite is a system of the route catalogue, so the
/// planner can reach it; the terminal plots a route to it with the normal POST carrier/route/plan.
/// </summary>
public sealed partial class TerminalApi
{
    /// <summary>The favourites with their distance from the carrier now and the permit lock (null distance: a coordinate is unknown or the catalogue is loading).</summary>
    private static JsonObject FavouritesView(AccountState account,TerminalCarrierServices services)
    {
        var items=new JsonArray();
        var favourites=account.NativeTerminal?.Favourites??[];
        Func<ulong,(string Name,double? DistanceLy,bool PermitLocked)?>? describe=null;
        if(favourites.Count>0)
            try{describe=services.Routes.Describer(account);}
            catch(NativeCarrierRouteException){}   // the catalogue is loading (or no carrier): listed without distance
        foreach(var favourite in favourites)
        {
            var known=describe?.Invoke(favourite.SystemAddress);
            items.Add(new JsonObject
            {
                ["systemAddr"]=TerminalViews.Id(favourite.SystemAddress),["name"]=favourite.Name,["label"]=favourite.Label,["distanceLy"]=known?.DistanceLy,
                ["permitLocked"]=known?.PermitLocked??false,["addedUtc"]=TerminalViews.Utc(favourite.AddedUnix),
            });
        }
        return new JsonObject{["items"]=items,["limit"]=NativeTerminalLedger.MaximumFavourites};
    }

    private static JsonObject FavouriteAction(string kind,string[] segments,JsonObject input,AccountState account,TerminalCarrierServices services,long now)
    {
        _=services.Routes.Read(account);   // no_carrier without a personal carrier, as every carrier action
        var ledger=account.NativeTerminal??=new();
        var favourites=ledger.Favourites;
        switch(kind)
        {
            case "carrierFavouriteAdd":
            {
                var text=Text(input,"systemAddr");
                if(text is null||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var system)||system==0)
                    throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="systemAddr"});
                system&=NativeOwnedCarrier.SystemMask;   // a body address names its system
                var label=FavouriteLabel(input);
                var described=services.Routes.Describer(account)(system)
                    ??throw new TerminalRequestException(409,"destination_invalid",Tr("Этой системы нет в каталоге маршрутов носителя.","This system is not in the carrier route catalogue."));
                if(favourites.FirstOrDefault(item=>item.SystemAddress==system) is {} existing)
                {
                    if(label is not null)existing.Label=label;   // adding again keeps the place in the list; a label given replaces the old one
                    break;
                }
                if(favourites.Count>=NativeTerminalLedger.MaximumFavourites)
                    throw new TerminalRequestException(409,"favourites_full",Tr("Избранное заполнено: не больше {0} систем.","Favourites are full: at most {0} systems.",NativeTerminalLedger.MaximumFavourites),
                        new JsonObject{["max"]=NativeTerminalLedger.MaximumFavourites});
                var name=described.Name.Length<=NativeTerminalLedger.MaximumFavouriteNameChars?described.Name:described.Name[..NativeTerminalLedger.MaximumFavouriteNameChars];
                favourites.Add(new NativeCarrierFavourite{SystemAddress=system,Name=name,Label=label,AddedUnix=Math.Max(0,now)});
                break;
            }
            case "carrierFavouriteRename":Find(favourites,segments[2]).Label=FavouriteLabel(input);break;
            default:favourites.Remove(Find(favourites,segments[2]));break;
        }
        return new JsonObject{["favourites"]=FavouritesView(account,services)};
    }

    private static NativeCarrierFavourite Find(List<NativeCarrierFavourite> favourites,string id)
        =>ulong.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out var system)&&favourites.FirstOrDefault(item=>item.SystemAddress==system) is {} found?found
            :throw new TerminalRequestException(404,"favourite_not_found",Tr("Такой системы нет в избранном.","This system is not in the favourites."));

    /// <summary>The optional <c>label</c>: trimmed, empty or absent = none; longer than the limit or with control characters: 400 invalid_argument.</summary>
    private static string? FavouriteLabel(JsonObject input)
    {
        if(input["label"] is null)return null;
        if(Text(input,"label") is not {} raw)throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="label"});
        var label=raw.Trim();
        if(label.Length>NativeTerminalLedger.MaximumFavouriteLabelChars||label.Any(char.IsControl))
            throw new TerminalRequestException(400,"invalid_argument",Tr("Название: до {0} символов.","The label: up to {0} characters.",NativeTerminalLedger.MaximumFavouriteLabelChars),
                new JsonObject{["field"]="label",["max"]=NativeTerminalLedger.MaximumFavouriteLabelChars});
        return label.Length==0?null:label;
    }
}
