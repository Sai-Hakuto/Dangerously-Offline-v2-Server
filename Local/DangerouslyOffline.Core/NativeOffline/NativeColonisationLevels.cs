using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// A colony's levels, population and links from its finished facilities (server switch <c>online.economy.colonyLevels</c>, off by default; docs
/// COLONY-LEVELS-PIRACY-BRIEF section 4). Computed on read from the claim and the staged catalogue (nothing persisted), so an existing colony takes the rule
/// at once and loses it again when the switch is off.
/// </summary>
internal sealed partial class NativeColonisationServices
{
    /// <summary>online.economy.colonyLevels (the host sets it from server.json). Off: every port as before.</summary>
    internal bool ColonyLevels{get;set;}
    /// <summary>The host's start (document stamp of the levels: a switch turned on, or a new rule, is later than every copy served before it).</summary>
    internal long LevelsStartStamp{get;init;}
    internal const long DaySeconds=86_400;
    /// <summary>The UTC day of a Unix time (the levels and the piracy clock count whole UTC days).</summary>
    internal static long Day(long unix)=>Math.Max(0,unix)/DaySeconds;

    /// <summary>The colony's computed levels and links (null without a catalogue entry of its port template, i.e. served as before).</summary>
    internal (ColonyLevels Levels,ColonyLinks Links,IReadOnlyList<(string Pack,bool Primary)> Economies,long Stamp)? Levels(NativeColonyClaim claim,long now)
    {
        if(claim.Station is not {} station||claim.Depot is not {} depot||Data() is not {} catalogue)return null;
        var templates=catalogue.Templates;
        Template? Find(string id,bool planetary)=>templates.FirstOrDefault(template=>template.Id==id&&template.Planetary==planetary)??templates.FirstOrDefault(template=>template.Id==id);
        if(Find(claim.TemplateId,false) is not {} portTemplate)return null;
        var today=Day(now);
        ColonyFacilityEffect Effect(Template template,long finished)=>new(template.Id,template.SecurityChange,template.TechLevelChange,template.WealthChange,
            template.StandardOfLiving,template.DevelopmentLevel,template.InitialPopulation,template.MaxPopulation,Math.Max(0,today-Day(finished)));
        var port=Effect(portTemplate,station.EstablishedUnix);
        var others=new List<ColonyFacilityEffect>();var primary=new List<(ulong,string,string)>();
        var secondary=new List<(string Economy,int Count)>();var economies=new List<(string Pack,bool Primary)>();
        var stamp=Math.Max(LevelsStartStamp,Math.Max(station.EstablishedUnix,today*DaySeconds));
        foreach(var facility in claim.Facilities)
        {
            // Construction sites and failed builds never count (brief A2); a template the catalogue no longer names adds nothing.
            if(facility?.IsBuilt!=true||facility.CompletedUnix is not {} completed||Find(facility.TemplateId,facility.Planetary) is not {} template)continue;
            others.Add(Effect(template,completed));
            stamp=Math.Max(stamp,completed);
            // Links only to a facility the document serves (its depot left), so every market_id is in the document.
            if(!facility.FacilityServed||ColonySystemLevels.LinkEconomy(template.MarketEconomy,template.EconomyInfluence) is not {} pack)continue;
            var name=ColonySystemLevels.DocumentName(pack);
            var strong=facility.Depot?.BodyAddress==depot.BodyAddress;
            if(strong)primary.Add((facility.BuiltMarketId,name,facility.TemplateId));
            else if(secondary.FindIndex(link=>link.Economy==name) is var at and >=0)secondary[at]=(name,secondary[at].Count+1);
            else secondary.Add((name,1));
            economies.Add((pack,strong));
            if(facility.DepotGoneUnix is {} gone)stamp=Math.Max(stamp,gone);
        }
        var levels=ColonySystemLevels.Of(port,ColonySystemLevels.Tier(portTemplate.PrimaryRecipe??claim.Recipe),others);
        // Never below what the colony served before the rule (D57): the publication population (the port's initial population, else 5,000).
        if(levels.Population<station.Population)levels=levels with{Population=station.Population};
        return (levels,new ColonyLinks(primary,secondary),economies,Math.Min(stamp,Math.Max(now,LevelsStartStamp)));
    }

    /// <summary>A port with its levels and links (online.economy.colonyLevels), else unchanged. With colonyPiracy: Pirate Attack (B4); with
    /// colonyPiracyAnarchy: the Anarchy government once the claim's timer flipped it (B5).</summary>
    private ColonyPortSite WithLevels(ColonyPortSite port,NativeColonyClaim claim)
    {
        if(!ColonyLevels||Levels(claim,Clock()) is not {} computed)return port;
        var levels=computed.Levels with{PirateAttack=PiracyOn&&Economy.ColonyPiracy.PirateAttack(computed.Levels.PirateBases,computed.Levels.CatalogueSecurity),
            Anarchy=AnarchyOn&&claim.Piracy?.Valid()==true&&claim.Piracy.AnarchySinceDay is not null};
        return port with{Levels=levels,Population=levels.Population,Links=computed.Links,LevelsStamp=computed.Stamp,
            Economies=ColonySystemLevels.WithLinks(port.Economies,port.Economy,computed.Economies),Government=levels.Anarchy?"anarchy":port.Government};
    }

    // ---- pirate installations (online.economy.colonyPiracy, colonyPiracyAnarchy; brief slice B) ---------------------------------------------------------

    /// <summary>online.economy.colonyPiracy (needs colonyLevels; the host sets both).</summary>
    internal bool PiracyEnabled{get;set;}
    /// <summary>online.economy.colonyPiracyAnarchy (needs colonyPiracy).</summary>
    internal bool PiracyAnarchyEnabled{get;set;}
    internal bool PiracyOn=>Enabled&&ColonyLevels&&PiracyEnabled;
    private bool AnarchyOn=>PiracyOn&&PiracyAnarchyEnabled;
    /// <summary>The wallet source of a kickback row.</summary>
    internal const string PiracySource="colonisation.piracy";

    private static int PirateBases(NativeColonyClaim claim)=>claim.Facilities.Count(facility=>facility?.IsBuilt==true&&ColonySystemLevels.IsPirateBase(facility.TemplateId));

    /// <summary>
    /// B5 (colonyPiracyAnarchy): every established colony's Anarchy timers by its catalogue security sum S. S ≤ −8 for 7 days turns the controlling faction's
    /// government to Anarchy; S ≥ 0 for 7 days in Anarchy turns it back. The start days are stored on the claim, so a restart repeats nothing. While the switch
    /// is off the pending timers are cleared (nothing accrues) and nothing is served; a flip already made is kept for when it is on again. Returns the
    /// systems whose government changed (their documents are announced).
    /// </summary>
    internal IReadOnlyList<ulong> AdvancePiracy(AccountState account)
    {
        var changed=new List<ulong>();
        if(!Enabled)return changed;
        var now=Clock();var today=Day(now);
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established)continue;
            if(claim.Piracy is {} existing&&!existing.Valid())
            {
                OfflineDiagnostics.Current?.Write("warning","business.colonisation","colony.piracy.invalid","A colony's piracy record is damaged; it starts over.",
                    new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress)});
                claim.Piracy=null;
            }
            var piracy=claim.Piracy;
            if(!AnarchyOn)
            {
                if(piracy is not null){piracy.NegativeSinceDay=null;piracy.RecoverSinceDay=null;}
                continue;
            }
            if(Levels(claim,now) is not {} computed)continue;
            var sum=computed.Levels.CatalogueSecurity;
            // A record only once a timer starts: a colony that never reaches the threshold keeps none.
            if(piracy is null&&sum>Economy.ColonyPiracy.AnarchySecuritySum)continue;
            piracy??=claim.Piracy=new NativeColonyPiracy();
            if(piracy.AnarchySinceDay is null)
            {
                if(sum>Economy.ColonyPiracy.AnarchySecuritySum){piracy.NegativeSinceDay=null;continue;}
                piracy.NegativeSinceDay??=Math.Max(1,today);
                if(today-piracy.NegativeSinceDay<Economy.ColonyPiracy.AnarchyDays)continue;
                piracy.AnarchySinceDay=Math.Max(1,today);piracy.NegativeSinceDay=null;
            }
            else
            {
                if(sum<Economy.ColonyPiracy.RecoverySecuritySum){piracy.RecoverSinceDay=null;continue;}
                piracy.RecoverSinceDay??=Math.Max(1,today);
                if(today-piracy.RecoverSinceDay<Economy.ColonyPiracy.AnarchyDays)continue;
                piracy.AnarchySinceDay=null;piracy.RecoverSinceDay=null;
            }
            changed.Add(claim.SystemAddress);
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colony.piracy.government",piracy.AnarchySinceDay is null
                ?"A pirate colony's faction returned to its own government.":"A pirate colony's faction turned Anarchy.",
                new Dictionary<string,string?>{["target"]=Number(claim.SystemAddress),["securitySum"]=sum.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["anarchy"]=piracy.AnarchySinceDay is null?"false":"true"});
        }
        return changed;
    }

    /// <summary>
    /// B1-B3 (colonyPiracy): the daily kickback of every established colony with a finished Pirate Base (<see cref="NativeColonyPiracyClock"/>), credited to
    /// the commander with one wallet row per colony and catch-up, and one colonisation ledger row per paid day. <paramref name="loss"/> answers the sector's
    /// simulated daily loss of a colony system for its base count, null while the sector is not readable yet. The caller restores everything on a fault.
    /// </summary>
    internal IReadOnlyList<(ulong System,NativeColonyPiracyClock.Result Result)> PayKickbacks(AccountState account,long? horizon,Func<ulong,int,double?> loss)
    {
        var paid=new List<(ulong,NativeColonyPiracyClock.Result)>();
        if(!Enabled||account.NativeSave is null)return paid;
        var now=Clock();
        foreach(var claim in account.NativeColonisation.Claims)
        {
            if(claim?.Valid()!=true||!claim.Established)continue;
            var bases=PirateBases(claim);
            // No record yet: the clock starts with the first finished base while the switch is on; off, nothing is written. A record that exists keeps
            // moving its clock while off, so switching on later pays no backlog.
            if(claim.Piracy is null&&(bases==0||!PiracyOn))continue;
            var system=claim.SystemAddress;
            if(NativeColonyPiracyClock.Advance(claim,bases,now,PiracyOn,horizon,()=>loss(system,bases)) is not {} result)continue;
            paid.Add((system,result));
            // Only a payout or a day the cap or the horizon dropped is logged (not the daily clock step of a colony without a base or with the switch off).
            if(result.Total==0&&!(result.Enabled&&bases>0&&result.Dropped+result.Suspended>0))continue;
            if(result.Total>0)
            {
                var save=NativeStationModel.Current(account);
                NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=checked(save.Snapshot.Credits+result.Total)}});
                NativeWallet.Record(account,result.Total,NativeWallet.Other,PiracySource,"Колонизация: откат пиратской базы", // lang-ok: persisted (wallet row label)
                    place:new NativeWalletPlace{SystemAddress=system,SystemName=claim.Station?.SystemName is {Length:>0} name?name:null});
            }
            OfflineDiagnostics.Current?.Write("info","business.colonisation","colony.piracy.kickback",result.Total>0?"A pirate colony's kickback was paid.":"A pirate colony's days were dropped without a payout.",
                new Dictionary<string,string?>
                {
                    ["target"]=Number(system),["bases"]=Number((long)bases),["days"]=Number(result.Days),["paidDays"]=Number(result.Paid),["dropped"]=Number(result.Dropped),
                    ["suspended"]=Number(result.Suspended),["loss"]=Number((long)Math.Round(result.Loss)),["kickback"]=Number(result.Kickback),["total"]=Number(result.Total),
                    ["enabled"]=result.Enabled?"true":"false",
                });
        }
        return paid;
    }
}
