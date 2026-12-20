using System.Globalization;
using System.Xml.Linq;

namespace DangerouslyOffline.Core;

/// <summary>Remote cartography purchases. A local nav beacon always takes the separate free path.</summary>
internal sealed partial class NativeSurveyServices
{
    // The observed 4.5 quotes include 80 CR for two bodies and 160 for four. The full formula is unknown.
    internal const long SurveyBodyPrice=40;
    internal const int QuoteSeconds=600;
    internal Func<ulong,bool> TrustedSurveySystem{get;init;}=NativeSystemKeys.HasOfficial;
    private sealed record Quote(uint Commander,ulong Market,ulong Origin,long Time,ulong[] Bodies)
    {
        public long Price=>SurveyBodyPrice*Bodies.Length;
    }

    // Bounded and local to this commander's data authority. Quotes expire on restart.
    private readonly Dictionary<ulong,Quote> quotes=new();

    private ulong[] ForSale(AccountState account,ulong system)
    {
        if(!TrustedSurveySystem(system)||PermitLocked(account,system)||PackBodies(system) is not {Count:>0} pack)return [];
        // Do not fill gaps in a body's index sequence or expose hidden markers. The local pilot's
        // observations always win. No economy shard reads are needed to price this list.
        var view=View(account,system,pack,null,false,true);
        return pack.Select(index=>system|((ulong)index<<55))
            .Where(id=>!view.Own(id)&&!view.Known(id)&&!HiddenBody(id)).Distinct().Order().ToArray();
    }

    internal NativeDataReply QuoteTradeData(AccountState account,ulong market,IReadOnlyList<ulong> systems)
    {
        var list=new XElement("pricelist");
        var save=NativeStationModel.Current(account);
        var now=clock();
        if(NativeTaxiServices.CommanderMarket(save)==market&&save.Snapshot.Alive)
        {
            var origin=save.Profile.CurrentSystem;
            foreach(var system in systems.Distinct().OrderBy(v=>v&(Shards-1)))
            {
                if(system==origin)continue;
                var bodies=ForSale(account,system);
                if(bodies.Length==0){quotes.Remove(system);continue;}
                if(quotes.Count>=2048&&!quotes.ContainsKey(system))
                {
                    foreach(var old in quotes.OrderBy(p=>p.Value.Time).Take(1024).Select(p=>p.Key).ToArray())quotes.Remove(old);
                }
                quotes[system]=new(account.NativeUserId,market,origin,now,bodies);
            }
            foreach(var system in systems)
                if(quotes.TryGetValue(system,out var row)&&row.Commander==account.NativeUserId&&row.Market==market&&row.Origin==origin)
                    list.Add(new XElement("item",new XElement("systemAddr",system),
                        new XElement("bodies",row.Bodies.Select(id=>new XElement("item",id))),new XElement("price",row.Price)));
        }
        return new(200,XmlHeader+new XElement("data",list).ToString(SaveOptions.DisableFormatting));
    }

    private NativeDataReply BuyTradeData(AccountState account,ulong system)
    {
        var save=NativeStationModel.Current(account);
        var credits=save.Snapshot.Credits;
        var now=clock();
        if(!quotes.TryGetValue(system,out var quote)||quote.Commander!=account.NativeUserId||
            quote.Origin!=save.Profile.CurrentSystem||NativeTaxiServices.CommanderMarket(save)!=quote.Market||
            now<quote.Time||now-quote.Time>QuoteSeconds||!save.Snapshot.Alive)
            throw new NativeDataException(409,"Refresh the station survey price list.");
        var entry=account.NativeExploration.Systems.FirstOrDefault(s=>s.SystemAddress==system);
        if(entry is not null&&quote.Bodies.All(entry.Purchased.Contains))return PurchaseReply(quote.Bodies,credits);
        if(!ForSale(account,system).SequenceEqual(quote.Bodies))
            throw new NativeDataException(409,"The offered survey data changed.");
        if(credits<quote.Price)throw new NativeDataException(409,"Insufficient credits for survey data.");
        if((entry?.Purchased.Count??0)+quote.Bodies.Length>NativeExplorationLedger.BodyCapacity)
            throw new NativeDataException(409,"No room for all the purchased bodies.");
        var updated=save with{Snapshot=save.Snapshot with{Credits=credits-quote.Price}};
        // Validate before touching the ledger. A full ledger must never discard unsold discoveries.
        var (validated,inventory)=NativeStationModel.Validate(account,updated);
        if(!account.NativeExploration.RecordPurchase(system,quote.Bodies))
            throw new NativeDataException(409,"No room for a survey purchase.");
        account.NativeSave=validated;
        account.Commander=inventory;
        return PurchaseReply(quote.Bodies,validated.Snapshot.Credits);
    }
}
