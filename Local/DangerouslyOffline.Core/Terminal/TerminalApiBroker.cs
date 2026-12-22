using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's "Брокер" tab (docs/SHADOW-BROKER-SPEC.md 5.7): <c>GET /edo/v1/broker</c>. Absent (404) unless the broker's key is named in the mission gate, so a server without it shows no tab.
/// Reads only: purchases are made on the mission board, because a terminal debit is not seen by the client's remembered balance.
/// </summary>
public sealed partial class TerminalApi
{
    /// <summary>TEST SEAM: the mission gate the broker read consults (default: the committed gate).</summary>
    internal NativeMissionGate? BrokerGate{get;init;}
    private bool BrokerOn=>NativeMissionFamilies.Find(NativeShadowBrokerPolicy.FamilyKey) is {} family&&(BrokerGate??NativeMissionGate.Committed).Enabled(family);

    private JsonNode? Broker(Context c)
    {
        if(!BrokerOn)return null;
        var market=c.Market;var docked=c.Docked&&market!=0;var blackMarket=docked&&c.Names.HasBlackMarket(c.System,market,NativeContentBuild.LawAndDisorder(c.Account));
        var ledger=c.Account.NativeShadowBroker;
        var offers=(c.Account.NativeMissions?.Board is {} board&&docked&&board.Market==market?board.Offers:[]).Where(offer=>offer.Family==NativeShadowBrokerPolicy.FamilyKey&&offer.Expiry>c.Now).ToArray();
        var contracts=new JsonArray(offers.Select(offer=>
        {
            var option=offer.Options[0];var tier=NativeShadowBrokerPolicy.TierOf(option.Microresource);
            return (JsonNode)new JsonObject{["kind"]=option.Microresource.Length>0?"material":"identity",["material"]=option.Microresource,["tier"]=tier,["quantity"]=option.MicroresourceQuantity,
                ["gain"]=option.Microresource.Length>0?NativeMissionServices.RewardQuantity(option.MicroresourceQuantity,c.Account):0,
                ["price"]=(long)offer.BaseReward,["charge"]=NativeShadowBrokerPolicy.Charge(c.Account,(long)offer.BaseReward),["giver"]=offer.GiverName,["expires"]=TerminalViews.Utc(offer.Expiry)};
        }).ToArray());
        var limits=new JsonArray(new[]{5,4}.Select(tier=>(JsonNode)new JsonObject{["tier"]=tier,["bought"]=NativeShadowBrokerPolicy.Bought(ledger,tier,c.Now),["limit"]=NativeShadowBrokerPolicy.WeeklyLimit(tier)}).ToArray());
        var identity=NativeShadowBroker.Active(c.Account);
        return new JsonObject{["shown"]=blackMarket||identity is not null,["identity"]=Identity(c,identity,blackMarket),["identityOn"]=NativeShadowBroker.Enabled,
            ["cooldownSeconds"]=Math.Max(0,(ledger?.CooldownUntilPlayed??0)-c.Played),["docked"]=docked,["blackMarket"]=blackMarket,["station"]=docked?c.Names.Station(c.System,market):null,["contracts"]=contracts,["weeklyLimits"]=limits,
            ["note"]=Tr("Контракты берутся и сдаются на доске миссий станции: списание и материалы приходят одной сдачей.","Contracts are taken and handed in on the station's mission board: the charge and the materials come with one hand-in.")};
    }

    /// <summary>The identity's state (spec 5.7): what differs from the baseline as flags only, never the texts.</summary>
    private static JsonObject? Identity(Context c,NativeShadowIdentity? identity,bool blackMarket)
    {
        if(identity is null||c.Account.NativeSave is not {} save)return null;
        var cover=NativeShadowBroker.CoverOf(save,identity);var meter=NativeShadowBroker.Meter(identity,cover,c.Played);var (name,ident,paint)=NativeShadowBroker.Differs(save,identity);
        var refusal=NativeShadowBroker.BurnRefusal(identity,meter,blackMarket);
        return new JsonObject
        {
            ["meter"]=Math.Round(meter,1),["band"]=NativeShadowBroker.Band(meter),["bandLabel"]=NativeShadowBroker.BandLabel(meter),
            ["cover"]=cover switch{NativeShadowCover.NameAndCamo=>"nameCamo",NativeShadowCover.NameOnly=>"name",_=>"none"},
            ["coverLabel"]=cover switch{NativeShadowCover.NameAndCamo=>Tr("имя и камуфляж","name and camo"),NativeShadowCover.NameOnly=>Tr("только имя","name only"),_=>Tr("нет","none")},
            ["differs"]=new JsonObject{["name"]=name,["id"]=ident,["paint"]=paint},
            ["inShip"]=save.Snapshot.CurrentVesselId==identity.VesselId,
            ["debts"]=new JsonArray(identity.Debts.Select(row=>(JsonNode)new JsonObject{["faction"]=row.FactionName,["value"]=row.Value}).ToArray()),
            ["debtTotal"]=identity.Debts.Aggregate(0L,(sum,row)=>Math.Min(NativeStationModel.MaximumCredits,sum+row.Value)),
            ["playedLeftSeconds"]=Math.Max(0,NativeShadowBroker.LifetimePlayed-(c.Played-identity.StartPlayed)),
            ["burn"]=new JsonObject{["available"]=refusal is null,["reason"]=refusal,["warning"]=Tr("После сжигания не сдавайтесь властям: без долгов сервер откажет. Снять розыск можно оплатой у Interstellar Factors.","After burning, do not hand yourself in: with no debts the server refuses. Clear a wanted status by paying at Interstellar Factors.")},
            ["events"]=new JsonArray(identity.Events.AsEnumerable().Reverse().Select(row=>(JsonNode)new JsonObject{["kind"]=row.Kind,["delta"]=Math.Round(row.Delta,2)}).ToArray()),
        };
    }

    /// <summary>POST broker/burn: the identity and its debts are gone (spec 5.5). Docked at a Black Market station, meter under 80; a refusal writes nothing.</summary>
    private JsonObject BrokerBurn(Context c)
    {
        if(!BrokerOn||NativeShadowBroker.Active(c.Account) is not {} identity||c.Account.NativeSave is not {} save)throw new TerminalRequestException(404,"not_found",Tr("Прикрытия нет.","No cover identity."));
        var blackMarket=c.Docked&&c.Market!=0&&c.Names.HasBlackMarket(c.System,c.Market,NativeContentBuild.LawAndDisorder(c.Account));
        if(NativeShadowBroker.BurnRefusal(identity,NativeShadowBroker.Meter(identity,NativeShadowBroker.CoverOf(save,identity),c.Played),blackMarket) is {} reason)
            throw new TerminalRequestException(409,"burn_refused",reason);
        NativeShadowBroker.Burn(c.Account,identity,c.Now);
        return new JsonObject{["burned"]=true};
    }
}
