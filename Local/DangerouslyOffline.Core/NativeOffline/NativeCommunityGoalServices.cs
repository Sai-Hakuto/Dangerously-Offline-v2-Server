using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Emulated community goals (testing_tools/living-world/backend/COMMUNITY-GOALS.md): GET initiative/list, GET initiative/commander/list,
/// PUT initiative/optin, PUT initiative/optout, PUT initiative/redeem, the dailydigest "initiatives" markers and the contribution hooks on
/// market/trade (sell), voucher/redeem and survey/trade/sell|multisell.
/// <list type="bullet">
/// <item>Goals: the private pack (<see cref="PackVariable"/> = path of community-goals.json) plus, unless the pack disables it, the POLICY
/// generator (<see cref="CommunityGoalGenerator"/>). <see cref="PackVariable"/>=off disables both (every list is empty, as before).</item>
/// <item>Progress: <see cref="CommunityGoalModel"/> (deterministic emulated community, this commander's contribution on top).</item>
/// <item>Shapes: EVIDENCE initiative/list and commander/list (27 + 284 official replies; only non-contributing views were captured), optin
/// (1 reply), dailydigest initiatives (4 systems). STATIC: optin/optout/redeem are PUT with cmdrId + initiativeId (FUN_143433030 /
/// FUN_143440de0 append "&amp;initiativeId="); redeem sends Accept: application/xml (FUN_1409a5230), optin does not. INFERENCE: the redeem
/// and optout replies (never captured).</item>
/// <item>Hooks run inside the dispatching transaction after the route succeeded; they never throw (a failure is logged and the route's reply
/// stands) and only count for goals the commander signed up for before contributing (SOURCED).</item>
/// </list>
/// </summary>
internal sealed partial class NativeCommunityGoalServices
{
    internal const string List="/2.0/elite/initiative/list",CommanderList="/2.0/elite/initiative/commander/list",OptIn="/2.0/elite/initiative/optin",
        OptOut="/2.0/elite/initiative/optout",Redeem="/2.0/elite/initiative/redeem";
    internal const string PackVariable="EDO_COMMUNITY_GOALS";
    /// <summary>POLICY: a finished goal stays listed and claimable this long after its end. After it the reward is credited in the next main-menu window
    /// (<see cref="SettleLapsed"/>; SOURCED: unclaimed rewards were auto-credited after two weeks).</summary>
    internal const long RetentionSeconds=14*86400;
    /// <summary>POLICY: generated goals are placed in the current system or a faction home system within this distance.</summary>
    internal const double SiteRadiusLy=50;
    private const int MaximumSiteSystems=8;
    private readonly Func<long> clock;
    private readonly Func<ulong,SystemEconomy?> systems;
    private readonly Func<ulong,IReadOnlyList<StarsystemFaction>?> factions;
    private readonly string? packPath;
    private readonly bool disabled;
    private CommunityGoalPack? pack;private long nextPackAttempt=long.MinValue;
    /// <summary>A pack that failed to load is retried after this many seconds (as the daily digest).</summary>
    internal const long PackRetrySeconds=30;

    /// <param name="pack">Pack path; null reads <see cref="PackVariable"/>; "" = no pack (generator on); "off" = feature disabled.</param>
    internal NativeCommunityGoalServices(string? pack,Func<long> clock,Func<ulong,SystemEconomy?> systems,Func<ulong,IReadOnlyList<StarsystemFaction>?> factions)
    {
        pack??=Environment.GetEnvironmentVariable(PackVariable)??"";pack=pack.Trim();
        disabled=pack.ToLowerInvariant() is "off" or "0" or "false" or "disabled";
        packPath=disabled||pack.Length==0?null:pack;
        this.clock=clock;this.systems=systems;this.factions=factions;
    }

    private CommunityGoalPack? Pack()
    {
        if(pack is not null||packPath is null)return pack;
        var now=clock();
        if(now<nextPackAttempt)return null;
        try
        {
            pack=CommunityGoalPack.Load(packPath);
            OfflineDiagnostics.Current?.Write("info","community.goals","pack.loaded","Community goal pack loaded.",
                new Dictionary<string,string?>{["goals"]=pack.Goals.Count.ToString(CultureInfo.InvariantCulture),["generator"]=pack.Generator.Enabled?"on":"off"});
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            pack=null;nextPackAttempt=now+PackRetrySeconds;
            OfflineDiagnostics.Current?.Write("error","community.goals","pack.invalid","Community goal pack is unusable; only generated goals are served.",exception:error);
        }
        return pack;
    }
    private CommunityGoalGeneratorSettings Generator=>Pack()?.Generator??CommunityGoalGeneratorSettings.Default;

    // ------------------------------------------------------------------ goals

    /// <summary>Every goal instance the commander can see now or claim (pack instances, then generated goals), after the generator ran.</summary>
    internal IReadOnlyList<CommunityGoal> Goals(AccountState account,long now)
    {
        if(disabled)return [];
        var ledger=account.NativeCommunityGoals;
        Generate(account,ledger,now);
        var output=new List<CommunityGoal>();
        foreach(var goal in Pack()?.Instances(now,RetentionSeconds)??[])if(output.All(value=>value.Id!=goal.Id))output.Add(goal);
        foreach(var goal in ledger.Generated)if(output.All(value=>value.Id!=goal.Id))output.Add(goal);
        Prune(ledger,now);
        return output;
    }

    private void Generate(AccountState account,NativeCommunityGoalLedger ledger,long now)
    {
        var settings=Generator;
        // Goals stored below FirstId come from an earlier generator range that pack occurrences may now use: dropped.
        ledger.Generated.RemoveAll(goal=>goal.Action is not {SettledUnix:0}
            &&(goal.ExpiryUnix+RetentionSeconds<now&&!Owed(Entry(ledger,goal.Id))||goal.Id<CommunityGoalGenerator.FirstId));
        if(!settings.Enabled||now<CommunityGoalGenerator.Anchor)return;
        var slot=CommunityGoalGenerator.Slot(now,settings);
        // A slot number counted in another interval means nothing here: restart at the current slot (no back-fill, ids may repeat only
        // as already-stored goals, which are kept).
        if(ledger.GeneratorIntervalDays!=settings.IntervalDays)
        {
            if(ledger.GeneratorSlot>=0)ledger.GeneratorSlot=slot-1;
            ledger.GeneratorIntervalDays=settings.IntervalDays;
        }
        if(slot<=ledger.GeneratorSlot)return;
        var sites=Sites(account);
        if(sites.Count==0)return; // retried on the next read while this slot is current
        // Slots whose window is still open; the first run back-fills them all, later runs only the slots not yet seen.
        var back=(settings.DurationDays+settings.IntervalDays-1)/settings.IntervalDays;
        for(var s=Math.Max(Math.Max(0,slot-back+1),ledger.GeneratorSlot+1);s<=slot;s++)
        {
            if(CommunityGoalGenerator.SlotStart(s,settings)+settings.DurationDays*86400L<=now)continue;
            CommunityGoal? goal;
            try{goal=CommunityGoalGenerator.Create(s,settings,sites);}
            catch(InvalidDataException error)
            {
                // A market-data site the goal contract rejects (e.g. an over-long name) skips the slot instead of failing the route.
                OfflineDiagnostics.Current?.Write("warning","community.goals","goal.generation.failed","A generated community goal was invalid; the slot is skipped.",exception:error);
                continue;
            }
            // Keep standalone combat, mining and exploration, and every advertised legacy goal.
            // New generic trade calls yield to funded procurement. Never double book a market row.
            if(goal is not null&&goal.GoalType is "trade" or "mining"&&
               (goal.GoalType=="trade"&&OrdersEnabled(account)||ledger.Generated.Any(g=>g.Action is not null
                   &&g.MarketId==goal.MarketId&&g.ExpiryUnix>now&&goal.Counts(g.Commodities[0]))))continue;
            if(goal is not null&&ledger.Generated.All(value=>value.Id!=goal.Id))
            {
                ledger.Generated.Add(goal);
                OfflineDiagnostics.Current?.Write("info","community.goals","goal.generated","Community goal generated.",new Dictionary<string,string?>
                    {["id"]=goal.Id.ToString(CultureInfo.InvariantCulture),["activity"]=goal.ActivityType,["system"]=goal.SystemAddress.ToString(CultureInfo.InvariantCulture),
                     ["market"]=goal.MarketId.ToString(CultureInfo.InvariantCulture)});
            }
        }
        ledger.GeneratorSlot=slot;
        while(ledger.Generated.Count>NativeCommunityGoalLedger.MaximumGenerated)
            ledger.Generated.Remove(ledger.Generated.Where(goal=>goal.Action is null).OrderBy(goal=>Owed(Entry(ledger,goal.Id))).First());
    }

    /// <summary>Generator sites: markets of the current system and of the home systems of its factions within <see cref="SiteRadiusLy"/>,
    /// each with a controlling faction the system's faction table resolves.</summary>
    private List<CommunityGoalSite> Sites(AccountState account)
    {
        var output=new List<CommunityGoalSite>();
        if(account.NativeSave?.Profile.CurrentSystem is not {} current||current==0||systems(current) is not {} here)return output;
        var list=new List<SystemEconomy>{here};
        foreach(var home in (factions(current)??[]).Select(faction=>faction.HomeSystem&FactionIdentity.SystemMask).Distinct().Take(64))
        {
            if(list.Count>=MaximumSiteSystems)break;
            if(home==0||list.Any(value=>value.Address==home)||systems(home) is not {} other)continue;
            if(here.Coords is {} p&&other.Coords is {} q&&Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y)+(p.Z-q.Z)*(p.Z-q.Z))<=SiteRadiusLy)list.Add(other);
        }
        foreach(var system in list)
        {
            var table=factions(system.Address);if(table is null)continue;
            foreach(var market in system.Markets)
            {
                if(market.IsFleetCarrier||market.Name.Length is 0 or >128)continue;
                if(system.Name.Length is 0 or >128||system.Address is 0 or >FactionIdentity.SystemMask)continue;
                if(table.FirstOrDefault(value=>value.Id>0&&value.Name==market.ControllingFaction&&!FactionIdentity.IsSuperpower(value.Id)&&value.Name.Length is >0 and <=128) is not {} faction)continue;
                var source=system.Factions.FirstOrDefault(value=>value.Name==faction.Name);
                var government=source?.Government??"";var allegiance=source?.Allegiance is {Length:>0} named?named:faction.Allegiance;
                if(government.Length>32||allegiance.Length>32)continue;
                output.Add(new(system.Address,system.Name,market,faction,government,allegiance));
            }
        }
        return output;
    }

    private static NativeCommunityGoalEntry? Entry(NativeCommunityGoalLedger ledger,ulong id)=>ledger.Entries.FirstOrDefault(value=>value.Id==id);
    private static NativeCommunityGoalEntry Ensure(NativeCommunityGoalLedger ledger,CommunityGoal goal)
    {
        if(Entry(ledger,goal.Id) is {} found){found.ExpiryUnix=goal.ExpiryUnix;return found;}
        if(ledger.Entries.Count>=NativeCommunityGoalLedger.MaximumEntries)
            ledger.Entries.Remove(ledger.Entries.OrderBy(value=>value.Subscribed&&!value.Redeemed?1:0).ThenBy(value=>value.ExpiryUnix).First());
        var entry=new NativeCommunityGoalEntry{Id=goal.Id,ExpiryUnix=goal.ExpiryUnix};
        ledger.Entries.Add(entry);return entry;
    }
    private static void Prune(NativeCommunityGoalLedger ledger,long now)=>ledger.Entries.RemoveAll(entry=>entry.ExpiryUnix>0
        &&entry.ExpiryUnix+RetentionSeconds<now&&!Owed(entry)&&!ledger.Generated.Any(g=>g.Id==entry.Id&&g.Action is {SettledUnix:0}));
    /// <summary>A joined goal with a contribution whose reward was not paid yet: it and its goal stay stored until <see cref="SettleLapsed"/> decided it.</summary>
    private static bool Owed(NativeCommunityGoalEntry? entry)=>entry is {Subscribed:true,Redeemed:false,Contribution:>0};

    /// <summary>
    /// The rewards whose claim window (<see cref="RetentionSeconds"/>) passed unclaimed, credited once each: only in the main-menu window, where the client
    /// reads the balance again before it plays (OfflineGameData.Dispatch). A goal the loaded pack no longer has, or one that paid nothing at this standing,
    /// is closed without a payment; while a configured pack cannot be read its entries wait.
    /// </summary>
    internal void SettleLapsed(AccountState account)
    {
        var ledger=account.NativeCommunityGoals;var now=clock();
        // Every main-menu call passes here: nothing is read while no reward can have lapsed (a goal never ends before its sign-up).
        if(disabled||!ledger.Entries.Any(entry=>Owed(entry)&&entry.SubscribedUnix+RetentionSeconds<now))return;
        foreach(var entry in ledger.Entries.Where(entry=>Owed(entry)&&entry.SubscribedUnix+RetentionSeconds<now).ToArray())
        {
            var goal=ledger.Generated.FirstOrDefault(value=>value.Id==entry.Id)??Pack()?.Find(entry.Id);
            if(goal is null&&packPath is not null&&pack is null)continue;
            if(now<=(goal is null?entry.ExpiryUnix:End(goal,entry))+RetentionSeconds)continue;
            var reward=goal is null?0:State(goal,entry,now).Reward;
            if(reward>0)
            {
                var save=NativeStationModel.Current(account);
                NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=checked(save.Snapshot.Credits+reward)}});
                NativeWallet.Record(account,reward,NativeWallet.Mission,"cg.reward","Награда общественной цели", // lang-ok: persisted (wallet row label)
                    place:new NativeWalletPlace{SystemAddress=goal!.SystemAddress,SystemName=goal.SystemName.Length>0?goal.SystemName:null});
            }
            entry.Redeemed=true;entry.RewardPaid=reward;
            OfflineDiagnostics.Current?.Write("info","community.goals","goal.lapsed.settled",reward>0?"An unclaimed community goal reward was credited.":"An unclaimed community goal closed without a reward.",
                new Dictionary<string,string?>{["id"]=entry.Id.ToString(CultureInfo.InvariantCulture),["reward"]=reward.ToString(CultureInfo.InvariantCulture)});
        }
        ledger.Generated.RemoveAll(goal=>goal.Action is not {SettledUnix:0}&&goal.ExpiryUnix+RetentionSeconds<now&&!Owed(Entry(ledger,goal.Id)));
        Prune(ledger,now);
    }

    private static CommunityGoalState State(CommunityGoal goal,NativeCommunityGoalEntry? entry,long now)=>
        CommunityGoalModel.Evaluate(goal,now,entry is {Subscribed:true}||goal.Action is not null?entry?.Contribution??0:0,Completion(goal,entry));
    /// <summary>The early-completion instant: the stored one (set by every counted contribution), else, for an entry without one (seeded or older
    /// state), the crossing computed from its sign-up, the earliest instant its contribution can have counted. 0 = none before the expiry.</summary>
    private static long Completion(CommunityGoal goal,NativeCommunityGoalEntry? entry)=>entry is not {Subscribed:true,Contribution:>0}?0
        :entry.CompletedUnix>0?entry.CompletedUnix:CommunityGoalModel.Crossing(goal,entry.SubscribedUnix,entry.Contribution);
    /// <summary>The instant the goal ended (expiry or early completion).</summary>
    private static long End(CommunityGoal goal,NativeCommunityGoalEntry? entry)=>Completion(goal,entry) is var completed&&completed>0&&completed<goal.ExpiryUnix?completed:goal.ExpiryUnix;
    /// <summary>
    /// World events of the goals' lifecycle (NEWS-STATS.md section 5): launched (at its start), the community's highest tier reached while it
    /// runs, concluded (at its end: expiry or early completion). Goals are a function of the clock, so their state changes when the clock
    /// crosses a phase; this runs before a news read and the ids (goal id, start, phase, tier) make a repeat a no-op; every time is the goal's
    /// own (start, tier crossing, end), so when it runs does not matter. Read-only: the goals the commander already has (pack instances and
    /// stored generated goals; the generator itself only runs on the goal routes). Generated goals are this commander's own (scope =
    /// account); pack goals are public.
    /// </summary>
    internal void PublishLifecycle(AccountState account,long now,IWorldEventSink sink)
    {
        if(disabled)return;
        var goals=new List<CommunityGoal>();
        foreach(var goal in (Pack()?.Instances(now,RetentionSeconds)??[]).Concat(account.NativeCommunityGoals.Generated))
            if(goal.StartUnix<=now&&goal.ExpiryUnix+RetentionSeconds>=now&&goals.All(value=>value.Id!=goal.Id))goals.Add(goal);
        foreach(var goal in goals.OrderBy(value=>value.StartUnix).ThenBy(value=>value.Id))
        {
            var entry=Entry(account.NativeCommunityGoals,goal.Id);
            if(goal.Action is {} action)
            {
                PublishOrder(account,goal,action,entry,now,sink);
                continue;
            }
            foreach(var item in GoalEvents(goal,State(goal,entry,now),End(goal,entry),goal.Source=="generator"?account.Id:"",now,sink.Contains))sink.Publish(item);
        }
    }
    /// <summary>
    /// The lifecycle events of one goal at <paramref name="now"/> (<paramref name="end"/>: its expiry or early completion). <paramref name="known"/>
    /// skips computing an event the log already has (the tier crossing is a bisection over the fill curve).
    /// </summary>
    internal static IEnumerable<WorldEvent> GoalEvents(CommunityGoal goal,CommunityGoalState state,long end,string scope,long now,Func<string,bool>? known=null)
    {
        if(goal.StartUnix>now)yield break;
        var key=$"cg:{goal.Id}:{goal.StartUnix}";
        // The news (NativeNewsStories) renders these per reader: an English reader gets the goal's English texts (goalEn, subtitleEn, successEn) when
        // the pack has them (CommunityGoal.Texts), else the primary ones (a Cyrillic one falls back to a generic English phrase).
        var english=goal.Texts?.GetValueOrDefault("en");
        IReadOnlyDictionary<string,string> Data(params (string,object?)[] extra)=>WorldEventLog.Payload([("goal",goal.Title),("subtitle",goal.Subtitle),
            ("goalEn",english?.Title),("subtitleEn",english?.Subtitle),
            ("market",goal.MarketId),("marketName",goal.MarketName),("systemName",goal.SystemName),("faction",goal.Faction.Name),("start",goal.StartUnix),
            ("expiry",goal.ExpiryUnix),("tiers",goal.Tiers.Count),("thread",key),..extra]);
        string[] factions=goal.Faction.Name.Length>0?[goal.Faction.Name]:[];
        yield return new(key+":launched",goal.StartUnix,WorldEventKinds.GoalLaunched,goal.SystemAddress,factions,[],scope,Data());
        if(state.Complete)
            yield return new(key+":concluded",Math.Max(goal.StartUnix,Math.Min(now,end)),WorldEventKinds.GoalConcluded,goal.SystemAddress,factions,[],scope,
                Data(("tier",state.TierReached),("success",state.TierReached>0?goal.Success:goal.Fail),("successEn",state.TierReached>0?english?.Success:english?.Fail)));
        else if(state.TierReached>0&&$"{key}:tier:{state.TierReached}" is var tier&&known?.Invoke(tier)!=true)
            yield return new(tier,CommunityGoalModel.TierCrossing(goal,state.TierReached,state.Contribution,now),WorldEventKinds.GoalTier,goal.SystemAddress,factions,[],scope,
                Data(("tier",state.TierReached),("tierLabel",goal.Tiers[state.TierReached-1].Label)));
    }
    /// <summary>The goals for a route; an unexpected generator or pack failure fails only this route (nothing is written).</summary>
    private IReadOnlyList<CommunityGoal> RouteGoals(AccountState account,long now)
    {
        try{return Goals(account,now);}
        catch(Exception error)when(error is not(NativeDataException or OutOfMemoryException))
        {
            OfflineDiagnostics.Current?.Write("error","community.goals","goals.failed","Community goals could not be built; the route is refused.",exception:error);
            throw new NativeDataException(503,"Community goals are unavailable.");
        }
    }
    /// <summary>List visibility: running goals, and finished goals the commander signed up for until claimed or past retention (EVIDENCE: after
    /// the end only the goal the commander had joined stayed in initiative/list).</summary>
    private static bool Visible(CommunityGoal goal,NativeCommunityGoalEntry? entry,CommunityGoalState state,long now,bool subscribedOnly)
    {
        if(now<goal.StartUnix)return false;
        var subscribed=entry is {Subscribed:true};
        if(subscribedOnly&&!subscribed)return false;
        if(goal.Action is not null&&state.Complete&&state.Reward==0)return false;
        return !state.Complete||subscribed&&!entry!.Redeemed&&now<=End(goal,entry)+RetentionSeconds;
    }

    // ------------------------------------------------------------------ routes

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path is not(List or CommanderList or OptIn or OptOut or Redeem))return null;
        NativeProfileData.OwnCommander(account,query);NativeProfileData.NoBody(body);
        var now=clock();
        if(path is List or CommanderList)
        {
            NativeProfileData.Verb(method,"GET");
            var ledger=account.NativeCommunityGoals;
            var items=new XElement("initiatives","");
            var language=NativeGameLanguage.Of(account);   // the bulletin texts in the game's language (CommunityGoal.For)
            foreach(var goal in RouteGoals(account,now).OrderByDescending(value=>value.Id))
            {
                var entry=Entry(ledger,goal.Id);var state=State(goal,entry,now);
                if(!Visible(goal,entry,state,now,path==CommanderList))continue;
                items.Add(Item(goal.For(language),entry,state,now));
            }
            return NativeStationModel.XmlReply(new XElement("data",items));
        }
        NativeProfileData.Verb(method,"PUT");
        NativeCombatServices.RequireAlive(account);
        var id=NativeStationModel.ULong(query,"initiativeId");
        var known=RouteGoals(account,now).FirstOrDefault(value=>value.Id==id);
        var tag=NativeStationServices.OptInTag(query.GetValueOrDefault("cmdrId")??"",id);
        if(path is OptIn or OptOut)
        {
            // EVIDENCE (1 of 1): {"status":200,"message":"Subscribed","tag":<12 base-36 chars>}. An id this host does not know is still
            // acknowledged without state (the earlier stateless behaviour; replaying an official sign-up must not fail).
            if(known is null)return NativeDataReply.Json(new JsonObject{["status"]=200,["message"]=path==OptIn?"Subscribed":"Unsubscribed",["tag"]=tag});
            var ledger=account.NativeCommunityGoals;
            var entry=Entry(ledger,id);var state=State(known,entry,now);
            if(path==OptIn)
            {
                if(state.Complete&&entry is not {Subscribed:true})throw new NativeDataException(409,"That community goal has ended.");
                entry=Ensure(ledger,known);
                if(!entry.Subscribed){entry.Subscribed=true;entry.SubscribedUnix=now;}
                return NativeDataReply.Json(new JsonObject{["status"]=200,["message"]="Subscribed",["tag"]=tag});
            }
            // POLICY optout (journal CommunityGoalDiscard): the sign-up and the contribution are discarded; a claimed goal is left as it is.
            // A finished goal keeps its outcome (discarding then would reopen a goal the contribution had completed): acknowledged, unchanged.
            if(entry is {Redeemed:false}&&!state.Complete)
            {
                entry.Subscribed=false;
                // Dropping a subscription cannot un-deliver a paid, committed shipment.
                if(known.Action is null){entry.Contribution=0;entry.CompletedUnix=0;}
            }
            // INFERENCE: the optin reply shape with message "Unsubscribed" (no optout reply was captured).
            return NativeDataReply.Json(new JsonObject{["status"]=200,["message"]="Unsubscribed",["tag"]=tag});
        }
        // Redeem: the reward of a finished goal at its own market, once.
        if(known is null)throw new NativeDataException(404,"No local community goal exists with that identity.");
        {
            var ledger=account.NativeCommunityGoals;
            var entry=Entry(ledger,id);var state=State(known,entry,now);
            if(entry is not {Subscribed:true}||state.Contribution<=0)throw new NativeDataException(409,"Nothing was contributed to that community goal.");
            if(!state.Complete)throw new NativeDataException(409,"That community goal is still running.");
            if(entry.Redeemed)throw new NativeDataException(409,"That community goal reward was already claimed.");
            if(now>End(known,entry)+RetentionSeconds)throw new NativeDataException(409,"That community goal reward has lapsed.");
            if(state.Reward<=0)throw new NativeDataException(409,"That community goal paid no reward at this standing.");
            var save=NativeStationModel.Current(account);
            NativeStationModel.RequireCommanderAt(save,known.MarketId);
            var credits=checked(save.Snapshot.Credits+state.Reward);
            NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
            entry.Redeemed=true;entry.RewardPaid=state.Reward;
            OfflineDiagnostics.Current?.Write("info","community.goals","goal.redeemed","Community goal reward paid.",new Dictionary<string,string?>
                {["id"]=id.ToString(CultureInfo.InvariantCulture),["tier"]=state.TierReached.ToString(CultureInfo.InvariantCulture),
                 ["row"]=state.RewardRow.ToString(CultureInfo.InvariantCulture),["reward"]=state.Reward.ToString(CultureInfo.InvariantCulture)});
            // INFERENCE (no redeem reply captured; STATIC: the client asks for XML): the balance members the other credit-paying station
            // replies carry (voucher/redeem, survey/trade/sell), so the client's balance follows the server's.
            return NativeStationModel.XmlReply(new XElement("data",new XElement("earnings",state.Reward),new XElement("credits",credits),new XElement("debt",save.Profile.Debt)));
        }
    }


    /// <summary>One initiative/list item in the captured member order. Hex-encoded UTF-8 (EVIDENCE, raw bodies): tier labels, the bulletin texts,
    /// systemName and marketName; plain: iconOverride, the faction members and the overrides.</summary>
    internal static XElement Item(CommunityGoal goal,NativeCommunityGoalEntry? entry,CommunityGoalState state,long now)
    {
        var rows=goal.Rows;
        var levels=new XElement("rewardLevels",goal.RewardLevels.Select(level=>new XElement("item",new XElement("contribution",level))));
        var tiers=new XElement("rewardTiers",goal.Tiers.Select(tier=>new XElement("item",new XElement("label",Hex(tier.Label)),new XElement("target",tier.Target),
            new XElement("cash",tier.Cash.Select(value=>new XElement("item",value))),
            new XElement("reputation",rows.Select(_=>new XElement("item",0))),new XElement("merccoins",rows.Select(_=>new XElement("item",0))),
            new XElement("bonus",tier.Bonus))));
        var allegiance=StarsystemDocumentBuilder.Code(goal.Faction.Allegiance);var government=StarsystemDocumentBuilder.Code(goal.Faction.Government);
        var faction=new XElement("targetFaction",new XElement("id",goal.Faction.Id),new XElement("name",goal.Faction.Name),new XElement("homesystem_id",goal.Faction.HomeSystem),
            new XElement("government_id",DailyDigestDocument.GovernmentIds.TryGetValue(government,out var governmentId)?governmentId:0),new XElement("government_name",government),
            new XElement("group_id",""),new XElement("type",StarsystemDocumentBuilder.FactionType(government,allegiance)),
            new XElement("parent_id",StarsystemDocumentBuilder.MajorFactionIds.TryGetValue(allegiance,out var parent)?parent:0),
            new XElement("parent_name",StarsystemDocumentBuilder.MajorFactionNames.TryGetValue(allegiance,out var parentName)?parentName:goal.Faction.Allegiance),
            new XElement("hidden",0));
        var item=new XElement("item",new XElement("id",goal.Id),new XElement("activityType",goal.ActivityType),new XElement("goalType",goal.GoalType),
            new XElement("market_id",goal.MarketId),new XElement("expiry",goal.ExpiryUnix),new XElement("complete",state.Complete?1:0),
            new XElement("final_state",state.Complete?"success":"active"),new XElement("linked_cg_final_state",""),new XElement("hidden",0),new XElement("qty",state.Total));
        if(goal.IconOverride.Length>0)item.Add(new XElement("iconOverride",goal.IconOverride));
        item.Add(new XElement("reward_conf",new XElement("topNContributors",goal.TopNContributors),levels,tiers),faction,
            new XElement("bulletin",new XElement("title",Hex(goal.Title)),new XElement("subtitle",Hex(goal.Subtitle)),new XElement("body",Hex(goal.Body)),
                new XElement("success",state.Complete?Hex(goal.Success):""),new XElement("fail",Hex(goal.Fail))),
            new XElement("overrides",new XElement("contributiontext",""),new XElement("globaltext",""),new XElement("unittext",goal.UnitText)),
            new XElement("systemName",Hex(goal.SystemName)),new XElement("systemAddr",goal.SystemAddress),new XElement("marketName",Hex(goal.MarketName)),
            // EVIDENCE: a non-contributor has commanderContributionQty "" and commanderPercentile 100; STATIC: the parser reads the quantity as an
            // integer, so a contribution is written as its decimal value (INFERENCE).
            new XElement("dynamic",new XElement("currentQty",state.Total),new XElement("numContributors",state.Contributors),
                new XElement("commanderContributionQty",state.Contribution>0?state.Contribution.ToString(CultureInfo.InvariantCulture):""),
                new XElement("commanderPercentile",state.Percentile),new XElement("commanderSubscribed",entry is {Subscribed:true}?1:0),
                new XElement("unixTimestamp",now),new XElement("complete",state.Complete?1:0)));
        return item;
    }
    internal static string Hex(string text)=>Convert.ToHexString(Encoding.UTF8.GetBytes(text)).ToLowerInvariant();

    /// <summary>
    /// dailydigest_part "initiatives" members of the systems hosting a listed goal. EVIDENCE (4 official systems):
    /// <c>[{"id":"&lt;goal id&gt;","hidden":0,"title":&lt;plain text&gt;,"market_id":"&lt;market id&gt;","expiry":"yyyy-MM-dd HH:mm:ss"}]</c>, after securityLevel.
    /// </summary>
    internal IReadOnlyDictionary<ulong,string> DigestInitiatives(AccountState account)
    {
        var output=new Dictionary<ulong,string>();
        if(disabled)return output;
        var now=clock();var ledger=account.NativeCommunityGoals;var language=NativeGameLanguage.Of(account);
        foreach(var group in Goals(account,now).Where(goal=>{var entry=Entry(ledger,goal.Id);return Visible(goal,entry,State(goal,entry,now),now,false);})
            .OrderByDescending(goal=>goal.Id).GroupBy(goal=>goal.SystemAddress))
        {
            var list=new JsonArray();
            foreach(var goal in group)
                list.Add(new JsonObject{["id"]=goal.Id.ToString(CultureInfo.InvariantCulture),["hidden"]=0,["title"]=goal.For(language).Title,
                    ["market_id"]=goal.MarketId.ToString(CultureInfo.InvariantCulture),
                    ["expiry"]=DateTimeOffset.FromUnixTimeSeconds(goal.ExpiryUnix).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)});
            output[group.Key]=list.ToJsonString();
        }
        return output;
    }

    // ------------------------------------------------------------------ contribution hooks

    /// <summary>State captured before a hooked route runs (vouchers held, exploration items sold); null for other routes.</summary>
    internal sealed record Mark(IReadOnlyList<(ulong Faction,string Type,long Value)>? Vouchers,IReadOnlyDictionary<ulong,(int Sold,int Mapped)>? Exploration);

    internal Mark? Before(AccountState account,string path)
    {
        if(disabled)return null;
        try
        {
            return path switch
            {
                NativeCombatServices.VoucherRedeem=>new(account.NativeCombat.Vouchers.Select(value=>(value.FactionId,value.Type,value.Value)).ToArray(),null),
                NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell=>new(null,
                    account.NativeExploration.Systems.GroupBy(value=>value.SystemAddress).ToDictionary(group=>group.Key,group=>(group.Sum(value=>value.Sold.Count),group.Sum(value=>value.SoldMapped.Count)))),
                _=>null,
            };
        }
        catch(Exception error)when(error is not OutOfMemoryException){Failed(path,error);return null;}
    }

    /// <summary>Counts a succeeded route toward the commander's subscribed, running goals. Never throws.</summary>
    internal void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,Mark? mark)
    {
        if(disabled||reply.Status!=200)return;
        try
        {
            var now=clock();
            switch(path)
            {
                case NativeMarketServices.TradePath:
                {
                    // Sales only, not to the black market: units of a counted commodity sold at a trade or mining goal's market.
                    if(query.GetValueOrDefault("transactionType")!="sell"||query.GetValueOrDefault("blackMarket") is "1" or "true")return;
                    if(!uint.TryParse(query.GetValueOrDefault("commodityId"),NumberStyles.None,CultureInfo.InvariantCulture,out var commodity)
                        ||!long.TryParse(query.GetValueOrDefault("qty"),NumberStyles.None,CultureInfo.InvariantCulture,out var quantity)||quantity<=0
                        ||!ulong.TryParse(query.GetValueOrDefault("marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var market))return;
                    Credit(account,now,goal=>goal.GoalType is "trade" or "mining"&&goal.MarketId==market&&goal.Counts(commodity),quantity,path);
                    break;
                }
                case NativeCombatServices.VoucherRedeem when mark?.Vouchers is {} before:
                {
                    // Value of the voucher rows the redemption removed, per type, while docked in a combat goal's system (any market there).
                    // POLICY: a combatbond goal (the captured combat activity) counts bonds and bounties; a pack bounty goal counts bounties only.
                    var after=account.NativeCombat.Vouchers;
                    var system=account.NativeSave?.Profile.CurrentSystem??0;
                    foreach(var type in before.Select(value=>value.Type).Distinct())
                    {
                        long removed=before.Where(value=>value.Type==type).Sum(value=>value.Value)-after.Where(value=>value.Type==type).Sum(value=>value.Value);
                        if(removed<=0)continue;
                        if(type is not("bond" or "bounty"))continue;
                        Credit(account,now,goal=>goal.GoalType=="combat"&&(goal.ActivityType=="combatbond"||goal.ActivityType=="bounty"&&type=="bounty")&&goal.SystemAddress==system,removed,path);
                    }
                    break;
                }
                case NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell when mark?.Exploration is {} before:
                {
                    // POLICY (SOURCED for exploration CGs: a scan counts 1, a mapping 3 in total): each newly sold discovery item 1, each newly
                    // sold mapping item 2 more, at an exploration goal's market.
                    if(!ulong.TryParse(query.GetValueOrDefault("marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var market))return;
                    long units=0;
                    foreach(var group in account.NativeExploration.Systems.GroupBy(value=>value.SystemAddress))
                    {
                        var (sold,mapped)=before.GetValueOrDefault(group.Key);
                        units+=Math.Max(0,group.Sum(value=>value.Sold.Count)-sold)+2L*Math.Max(0,group.Sum(value=>value.SoldMapped.Count)-mapped);
                    }
                    if(units>0)Credit(account,now,goal=>goal.GoalType=="exploration"&&goal.MarketId==market,units,path);
                    break;
                }
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException){Failed(path,error);}
    }

    private void Credit(AccountState account,long now,Func<CommunityGoal,bool> matches,long amount,string path)
    {
        var ledger=account.NativeCommunityGoals;
        // Orders require the market's committed receipt. Query parameters are insufficient proof.
        foreach(var goal in Goals(account,now).Where(goal=>goal.Action is null&&matches(goal)).ToArray())
        {
            var entry=Entry(ledger,goal.Id);
            if(entry is not {Subscribed:true}||entry.SubscribedUnix>now)continue;
            if(now<goal.StartUnix||State(goal,entry,now).Complete)continue;
            entry.Contribution=Math.Min(CommunityGoalModel.MaximumContribution,entry.Contribution+amount);
            entry.ExpiryUnix=goal.ExpiryUnix;
            // The (possibly future) instant the sum reaches the top tier, recomputed from this contribution on; 0 = not before the expiry.
            entry.CompletedUnix=CommunityGoalModel.Crossing(goal,now,entry.Contribution);
            OfflineDiagnostics.Current?.Write("info","community.goals","goal.contribution","Community goal contribution counted.",new Dictionary<string,string?>
                {["id"]=goal.Id.ToString(CultureInfo.InvariantCulture),["route"]=path,["amount"]=amount.ToString(CultureInfo.InvariantCulture),
                 ["total"]=entry.Contribution.ToString(CultureInfo.InvariantCulture)});
        }
    }
    private static void Failed(string path,Exception error)=>OfflineDiagnostics.Current?.Write("warning","community.goals","hook.failed",
        "A community goal hook failed; the route's own reply is unaffected.",new Dictionary<string,string?>{["route"]=path},error);
}
