using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The colony tab (TERMINAL-API.md section 17; owner 2026-11-17: «поселение как переименовывать? тут нет пункта настройки»): <c>GET colony</c> lists every
/// facility of the architect's established colonies, <c>POST colony/facilities/{marketId}/rename</c> renames one through the action pipeline (idempotency key,
/// stored reply; refusals write nothing) in the commander's store transaction (<see cref="ITerminalSource.ColonyAsync{T}"/>: the documents are refreshed
/// and systemDataChanged is sent after the commit). The rules are the port rename's (<see cref="NativeColonisationServices.TerminalRename"/>). Both answer
/// 404 <c>not_found</c> while playable colonisation is off, so the add-on hides the tab.
/// </summary>
public sealed partial class TerminalApi
{
    private static bool ColonyServed(ITerminalSource source)=>source.Colonisation is {Enabled:true};

    private async Task<GameLinkReply> ColonyReadAsync(string accountId,ITerminalSource source)
    {
        if(source.Colonisation is not {Enabled:true} colonisation)return Error(404,"not_found",Tr("Не найдено.","Not found."));
        try
        {
            return await source.ReadColonyAsync(state=>
            {
                if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
                var now=clock();var seq=bus?.Position(accountId)??"e0:0";
                var view=ColonyView(account,colonisation,source.Names);
                if(colonisation.TerminalRegistration(account) is {} menu)view["registration"]=menu;
                return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(now),["seq"]=seq},["data"]=view});
            }).ConfigureAwait(false);
        }
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
    }

    /// <summary>The <c>GET colony</c> data: the colonies with their facility rows, the name rules and how the game learns a new name.</summary>
    private static JsonObject ColonyView(AccountState account,NativeColonisationServices colonisation,ITerminalNames names)=>new()
    {
        ["colonies"]=new JsonArray(colonisation.ColonyFacilities(account).Select(colony=>(JsonNode)new JsonObject
        {
            ["systemAddr"]=TerminalViews.Id(colony.Claim.SystemAddress),["system"]=ColonySystemName(colony.Claim,names),
            ["facilities"]=new JsonArray(colony.Rows.Select(row=>(JsonNode)ColonyRow(row)).ToArray()),
        }).ToArray()),
        ["rules"]=new JsonObject
        {
            ["minChars"]=NativeColonisationServices.MinimumPortName,["maxChars"]=NativeColonisationServices.MaximumPortName,
            ["text"]=Tr("От {0} до {1} символов: буквы любого алфавита, цифры, пробел, апостроф, дефис, точка; хотя бы одна буква. Не имя другого объекта или станции системы. Все объекты, кроме основного порта, переименовываются бесплатно и без ограничений.",
                "{0} to {1} characters: letters of any alphabet, digits, space, apostrophe, hyphen, full stop; at least one letter. Not the name of another facility or station of the system. Every facility but the primary port is renamed free and without limit.",
                NativeColonisationServices.MinimumPortName,NativeColonisationServices.MaximumPortName),
        },
        ["note"]=Tr("Имя меняется на сервере сразу. Карта системы и панели покажут его после Save and Exit и Continue; вывески внутри основного порта — после полного перезапуска игры.",
            "The name changes on the server at once. The system map and panels show it after Save and Exit and Continue; the signs inside the primary port after a full game restart."),
    };

    private static string ColonySystemName(NativeColonyClaim claim,ITerminalNames names)=>
        claim.Station?.SystemName is {Length:>0} stored?stored:names.System(claim.SystemAddress) is {Length:>0} known?known:TerminalViews.Id(claim.SystemAddress);

    private static JsonObject ColonyRow(NativeColonisationServices.ColonyFacilityRow row)=>new()
    {
        ["marketId"]=TerminalViews.Id(row.MarketId),["name"]=row.Name,["kind"]=row.Kind,["kindLabel"]=ColonyKindLabel(row.Kind),["planetary"]=row.Planetary,
        ["status"]=row.Finished?"finished":"building",["served"]=row.Served,["dockable"]=row.Dockable,["renameable"]=row.Refusal is null,
        ["reason"]=row.Refusal is {} code?ColonyRefusal(code):null,["free"]=row.Free,["renamedUtc"]=row.RenamedUnix is {} at?TerminalViews.Utc(at):null,
    };

    private static string ColonyKindLabel(string kind)=>kind switch
    {
        "port"=>Tr("Основной порт","Primary port"),
        "settlement"=>Tr("Поселение Odyssey","Odyssey settlement"),
        "hub"=>Tr("Хаб","Hub"),
        _=>Tr("Орбитальная установка","Orbital installation"),
    };

    /// <summary>The terminal's text of a rename refusal code (<see cref="NativeColonisationServices.TerminalRename"/>).</summary>
    private static string ColonyRefusal(string code)=>code switch
    {
        NativeColonisationServices.RenameRightsRequired=>Tr("Своё имя основного порта требует прав на переименование ({0} ARX): купите их в игре, в панели RENAME FACILITY порта.",
            "A custom name for the primary port needs the rename rights ({0} ARX): buy them in the game, in the port's RENAME FACILITY panel.",NativeColonisationServices.RightsCost),
        NativeColonisationServices.RenameInvalid=>Tr("Имя: от {0} до {1} символов — буквы, цифры, пробел, апостроф, дефис, точка; хотя бы одна буква.",
            "Name: {0} to {1} characters — letters, digits, space, apostrophe, hyphen, full stop; at least one letter.",NativeColonisationServices.MinimumPortName,NativeColonisationServices.MaximumPortName),
        NativeColonisationServices.RenameSame=>Tr("У объекта уже это имя.","The facility already has this name."),
        NativeColonisationServices.RenameTaken=>Tr("Это имя уже носит другой объект или станция системы.","Another facility or station of the system already has this name."),
        _=>Tr("Такого объекта в ваших колониях нет.","No such facility in your colonies."),
    };

    /// <summary>POST colony/facilities/{marketId}/rename <c>{name}</c>: the rename, or a refusal (404 not_found, 409 with the code) that writes nothing.</summary>
    private static JsonObject ColonyRename(Context c,string marketText,JsonObject input,NativeColonisationServices colonisation)
    {
        if(input["name"] is not JsonValue value||!value.TryGetValue<string>(out var raw))
            throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="name"});
        var market=ulong.TryParse(marketText,NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id:0;
        if(colonisation.TerminalRename(c.Account,market,raw,out var name) is {} code)
            throw new TerminalRequestException(code==NativeColonisationServices.RenameNotFound?404:409,code,ColonyRefusal(code));
        var row=colonisation.ColonyFacilities(c.Account).SelectMany(colony=>colony.Rows).First(item=>item.MarketId==market);
        var text=Tr("Новое имя: «{0}». Игра покажет его после перезахода (Save and Exit, затем Continue).","New name: \"{0}\". The game shows it after a relog (Save and Exit, then Continue).",name!);
        if(!row.Finished)text+=Tr(" Стройплощадка уже носит это имя, готовый объект сохранит его."," The construction site carries the name now; the finished facility keeps it.");
        else if(!row.Served)text+=Tr(" Стройплощадка сменится готовым объектом, когда вы покинете систему или войдёте в игру через главное меню.",
            " The construction site gives way to the finished facility once you leave the system or enter the game through the main menu.");
        return new JsonObject{["facility"]=ColonyRow(row),["name"]=name,["text"]=text};
    }
}
