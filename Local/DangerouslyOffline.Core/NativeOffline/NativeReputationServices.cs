using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Read-only faction lookup over the local starsystem documents (pack-built). Null = not known locally.</summary>
internal interface INativeFactionDirectory
{
    /// <summary>The minor factions of one system's document, or null when no document can be built for it.</summary>
    IReadOnlyList<StarsystemFaction>? Factions(ulong systemAddress);
    /// <summary>True while faction ids cannot be minted consistently (a required pack faction index or configured pins are unavailable).</summary>
    bool FactionIdsUnavailable{get;}
    /// <summary>Pinned systems whose document lists the id: pinned official ids need not encode their home (FACTION-COHERENCE.md).</summary>
    IReadOnlyList<ulong> PinnedListings(ulong factionId)=>[];
}

/// <summary>Directory with no documents (no economy pack, unit tests).</summary>
internal sealed class NoFactionDirectory:INativeFactionDirectory
{
    internal static readonly NoFactionDirectory Instance=new();
    public IReadOnlyList<StarsystemFaction>? Factions(ulong systemAddress)=>null;
    public bool FactionIdsUnavailable=>false;
}

/// <summary>
/// Numbers of the reputation rules. PROVEN values are the captured ones (F-REPUTATION-FIGHTERS.md sections 3-4); the bond
/// deltas are one captured sample (7 kills / 14 qty) applied per redemption as LOCAL POLICY. Exploration-sale effects are
/// unknown and off by default (0); EDO_REPUTATION_EXPLORATION_PER_MCR / EDO_REPUTATION_EXPLORATION_SUPERPOWER_PER_MCR set the
/// station-faction and its superpower's gain per 1,000,000 credits of sale value.
/// </summary>
internal sealed record NativeReputationPolicy
{
    internal const string ExplorationVariable="EDO_REPUTATION_EXPLORATION_PER_MCR",ExplorationSuperpowerVariable="EDO_REPUTATION_EXPLORATION_SUPERPOWER_PER_MCR";
    internal static readonly NativeReputationPolicy Default=new();
    /// <summary>Baseline multiplier before any active reputation perk. Penalties never get a perk.</summary>
    public double MissionFactor{get;init;}=1.0;
    /// <summary>Faction aligned with a superpower (2/3/5) on a gain: × 2.5 while the commander's standing with that superpower is at
    /// least <see cref="MissionAlliedThreshold"/>, else × 2.0. Captured for Federation only (2.5 at 90.2-91.5 and 90.8; 2.0 at 87.6-88.9).</summary>
    public double MissionAlignedGain{get;init;}=2.5;
    public double MissionAlignedGainBelowAllied{get;init;}=2.0;
    public double MissionAlliedThreshold{get;init;}=90;
    /// <summary>Faction aligned with a superpower on a penalty (abandon): × 2.5 (3/3 Federation samples at 89.4-91.8).</summary>
    public double MissionAlignedPenalty{get;init;}=2.5;
    /// <summary>The aligned superpower itself: 0.3 × the nominal effect (× MissionFactor on gains); 8/8 Federation samples.</summary>
    public double MissionSuperpowerShare{get;init;}=0.3;
    /// <summary>Captured sample: awarding faction absent → +16 at bond redemption.</summary>
    public double BondAwardingDelta{get;init;}=16;
    /// <summary>EVIDENCE (1 of 1, full-20261108-114451, faction absent before): +15 at bounty redemption, unlike the +16 of the earlier bond sample.</summary>
    public double BountyAwardingDelta{get;init;}=15;
    /// <summary>Captured sample: victim faction absent → −7.5 at bond redemption.</summary>
    public double BondVictimDelta{get;init;}=-7.5;
    /// <summary>PROVEN ratio (one sample): victim superpower delta = 0.12 × victim delta.</summary>
    public double VictimSuperpowerShare{get;init;}=0.12;
    /// <summary>PROVEN (one sample): voucher/redeem bond reply rep = originalValue / 20000.</summary>
    public decimal RedeemRepDivisor{get;init;}=20000m;
    public double ExplorationPerMillionCredits{get;init;}
    public double ExplorationSuperpowerPerMillionCredits{get;init;}
    internal bool ExplorationEnabled=>ExplorationPerMillionCredits!=0||ExplorationSuperpowerPerMillionCredits!=0;

    internal static NativeReputationPolicy FromEnvironment()=>new()
    {
        ExplorationPerMillionCredits=Rate(ExplorationVariable),ExplorationSuperpowerPerMillionCredits=Rate(ExplorationSuperpowerVariable)
    };
    private static double Rate(string variable)
    {
        var text=Environment.GetEnvironmentVariable(variable);
        if(string.IsNullOrWhiteSpace(text))return 0;
        if(double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out var value)&&double.IsFinite(value)&&Math.Abs(value)<=NativeReputationServices.Maximum)return value;
        OfflineDiagnostics.Current?.Write("warning","data.authority","reputation.policy.invalid","Invalid reputation policy value ignored (exploration stays off).",
            new Dictionary<string,string?>{["variable"]=variable});
        return 0;
    }
}

/// <summary>
/// The per-commander faction reputation table (AccountState.NativeReputation), as the official server keeps it: one table, served
/// whole by commander/reputation, every other surface (factioninfo commanderReputation, journal MyReputation, mission-offer
/// reputations) a copy of it, values in [−100, +100], rows only ever added. The client never uploads a value; only the rules here
/// change it. Every change happens inside the dispatch's StateStore transaction, so it commits atomically with the credits it
/// accompanies and a rejected request writes nothing. Shapes, proofs and policies: testing_tools/living-world/backend/REPUTATION.md.
/// </summary>
internal static class NativeReputationServices
{
    private static double GainFactor(AccountState account,NativeReputationPolicy rules)=>
        rules.MissionFactor*(1+(double)NativeProfileImport.MissionBoost(account,"reputation"));
    internal const double Minimum=-100,Maximum=100;
    /// <summary>Bound on stored rows (the captured table held about 100). A full table saturates: new factions are not added, existing rows still change.</summary>
    internal const int MaximumEntries=2048;
    internal const string Neutral="neutral";
    /// <summary>Superpower rows the captured table always lists first (2, 3, 5, 10); emitted at 0 when not stored (LOCAL POLICY seed, output only).</summary>
    internal static readonly ulong[] Seeds=[FactionIdentity.Empire,FactionIdentity.Federation,FactionIdentity.Alliance,FactionIdentity.PilotsFederation];

    /// <summary>Stored value, 0 when absent (the captured projections read 0 for a faction missing from the table).</summary>
    internal static double Value(AccountState account,ulong faction)=>Clamp(Find(account.NativeReputation,faction)?.Value??0);

    /// <summary>
    /// Mission accept / first contact (INFERRED from ordering): creates a "met" row at 0 with havemet.neutral and lastmet "neutral"
    /// when the faction has no row; a plain row gains the met fields at its current value (LOCAL POLICY). Never changes the value.
    /// </summary>
    internal static void Met(AccountState account,ulong faction)
    {
        RequireFaction(faction);
        if(faction==FactionIdentity.Independent)return;
        var row=Find(account.NativeReputation,faction)??Add(account.NativeReputation,faction);
        if(row is null||row.HaveMet is not null)return;
        row.Max=Clamp(row.Value);row.HaveMet=new(){Neutral=true};row.LastMet??=Neutral;
    }

    /// <summary>
    /// Mission turn-in (RPC85 → RPC87): giver value += <see cref="NativeReputationPolicy.MissionFactor"/> × the nominal effect
    /// (PROVEN 4/4), clamped; the row is a met row (created by <see cref="Met"/> if absent) and reputation_max follows the running
    /// maximum. Superpower effects of aligned givers are unobserved and not applied. Returns the stored delta.
    /// </summary>
    internal static double ApplyMissionEffect(AccountState account,ulong faction,double effect,NativeReputationPolicy? policy=null)
    {
        RequireFaction(faction);RequireDelta(effect);
        if(faction==FactionIdentity.Independent)return 0;
        Met(account,faction);
        var row=Find(account.NativeReputation,faction);
        if(row is null)return 0;
        var delta=Change(row,(effect>0?GainFactor(account,policy??NativeReputationPolicy.Default):1)*effect);
        row.Max=Math.Max(row.Max??row.Value,row.Value);
        return delta;
    }

    /// <summary>
    /// One RPC87 faction effect (turn-in, abandon or failure). <paramref name="nominal"/> is the effect's U32 float as sent.
    /// Stored delta = nominal × (MissionFactor if positive) × alignment multiplier; the aligned superpower also changes by
    /// MissionSuperpowerShare × nominal (× MissionFactor if positive). The giver gets a met row (<see cref="Met"/>); other factions
    /// plain rows (captured: the courier destination faction appeared as a plain row). Unaligned factions (superpower 0/4) get × 1,
    /// which equals <see cref="ApplyMissionEffect"/>. Returns the faction's stored delta.
    /// </summary>
    internal static double ApplyMissionReputation(AccountState account,ulong faction,ulong superpower,double nominal,bool giver,NativeReputationPolicy? policy=null)
    {
        RequireFaction(faction);RequireDelta(nominal);
        var rules=policy??NativeReputationPolicy.Default;
        if(faction==FactionIdentity.Independent||FactionIdentity.IsSuperpower(faction))return 0;
        var bonus=nominal>0?GainFactor(account,rules):1;
        var aligned=FactionIdentity.IsAlignedSuperpower(superpower);
        var multiplier=!aligned?1:nominal<0?rules.MissionAlignedPenalty
            :Value(account,superpower)>=rules.MissionAlliedThreshold?rules.MissionAlignedGain:rules.MissionAlignedGainBelowAllied;
        var delta=nominal*bonus*multiplier;double applied;
        if(giver)
        {
            Met(account,faction);
            var row=Find(account.NativeReputation,faction);
            if(row is null)applied=0;
            else{applied=Change(row,delta);row.Max=Math.Max(row.Max??row.Value,row.Value);}
        }
        else applied=Adjust(account,faction,delta);
        if(aligned)Adjust(account,superpower,rules.MissionSuperpowerShare*nominal*bonus);
        return applied;
    }

    /// <summary>
    /// Bond redemption (values from one captured sample, applied per redemption): awarding faction += A, each recorded victim
    /// faction += B, and each victim's aligned superpower (2/3/5) += share × B. Rows created here are plain rows (captured).
    /// </summary>
    internal static void ApplyBondRedemption(AccountState account,ulong awarding,IEnumerable<NativeVoucherVictim> victims,NativeReputationPolicy? policy=null)
    {
        var rules=policy??NativeReputationPolicy.Default;
        Adjust(account,awarding,rules.BondAwardingDelta);
        foreach(var victim in victims.DistinctBy(value=>value.FactionId))
        {
            if(victim.FactionId==awarding)continue;
            Adjust(account,victim.FactionId,rules.BondVictimDelta);
            if(FactionIdentity.IsAlignedSuperpower(victim.SuperpowerId))Adjust(account,victim.SuperpowerId,rules.VictimSuperpowerShare*rules.BondVictimDelta);
        }
    }

    /// <summary>
    /// Bounty redemption: the issuer gains <see cref="NativeReputationPolicy.BountyAwardingDelta"/> (no victim side) and its aligned superpower
    /// 0.3 x that. EVIDENCE (1 of 1, full-20261108-114451): Wolf 406 Transport &amp; Co (Alliance) +15, Alliance +4.5.
    /// </summary>
    internal static void ApplyBountyRedemption(AccountState account,ulong awarding,ulong superpower=0,NativeReputationPolicy? policy=null)
    {
        var rules=policy??NativeReputationPolicy.Default;
        Adjust(account,awarding,rules.BountyAwardingDelta);
        if(FactionIdentity.IsAlignedSuperpower(superpower))Adjust(account,superpower,rules.MissionSuperpowerShare*rules.BountyAwardingDelta);
    }

    /// <summary>
    /// Exploration-data sale to the docked station's faction. The captured effect exists but its formula is unknown: with the
    /// default policy this changes nothing. Enabled, faction += rate × value / 1e6 and its aligned superpower += its own rate × value / 1e6.
    /// </summary>
    internal static void ApplyExplorationSale(AccountState account,ulong stationFaction,ulong superpower,long saleValue,NativeReputationPolicy policy)
    {
        if(!policy.ExplorationEnabled||saleValue<=0)return;
        var millions=saleValue/1_000_000d;
        if(stationFaction!=0)Adjust(account,stationFaction,policy.ExplorationPerMillionCredits*millions);
        if(FactionIdentity.IsAlignedSuperpower(superpower))Adjust(account,superpower,policy.ExplorationSuperpowerPerMillionCredits*millions);
    }

    /// <summary>Mission-offer Payload reputations: the superpowers 2/3/5 and the giver, copied from the table (0 when absent).</summary>
    internal static IReadOnlyList<(ulong FactionId,double Reputation)> OfferReputations(AccountState account,ulong giver)=>
        new[]{FactionIdentity.Federation,FactionIdentity.Empire,FactionIdentity.Alliance,giver}.Where(id=>id!=0).Distinct().Select(id=>(id,Value(account,id))).ToArray();

    /// <summary>
    /// Lower edge of the Cordial band for the reputation-change mail (POLICY inside the proven window (1.71072, 3.19275]: official
    /// UP_Cordial at 0 → 3.225 (Autocracy of Carughman) and 0 → 3.19275 (The Dark Wheel), DOWN_Neutral at 3.19275 → −0.10725, no mail for
    /// −8.25 → 0.35, and a row at 1.71072 whose next gain mailed UP_Cordial). It is not the mission contact-title edge (4, Relationship).
    /// </summary>
    internal const double CordialEdge=2.5;
    /// <summary>
    /// The band a stored value falls in, for the reputation-change mail. Friendly from 35 (official UP_Friendly between 30.8794 and 38.0854);
    /// Allied from 90, Unfriendly at −35 and below, Hostile at −90 and below: POLICY (the usual ED bands, not captured as mail edges).
    /// </summary>
    internal static string Band(double value)=>Clamp(value) switch
        {<=-90=>"Hostile",<=-35=>"Unfriendly",<CordialEdge=>"Neutral",<35=>"Cordial",<90=>"Friendly",_=>"Allied"};
    private static readonly string[] BandOrder=["Hostile","Unfriendly","Neutral","Cordial","Friendly","Allied"];

    /// <summary>
    /// The server-authored reputation-change mail of one minor faction whose band changed from <paramref name="before"/> to <paramref name="after"/>,
    /// added to the commander's inbox in the caller's transaction. Captured shape (official GET inbox, 12 items): subject
    /// "$Inbox_Reputation_Change_Title:#MinorFaction=&lt;name&gt;;", body "$MISSION_UTIL_FACTION_{UP|DOWN}_&lt;Band&gt;:#MinorFaction=&lt;name&gt;:#CommanderName=&lt;cmdr&gt;;",
    /// from/icon "", messageType 0, embargo 0, unread, factionId the faction, dated at the change. Captured keys: UP_Cordial, UP_Friendly, UP_Allied,
    /// DOWN_Neutral; the others follow the same pattern (POLICY). One mail names the band reached, also when a change crosses several (POLICY:
    /// every captured mail crossed one edge). Superpowers, Independent and nameless factions get none (every captured mail names a minor faction).
    /// The havemet/lastmet fields are not touched: officially they follow later, not with the mail. Returns whether a mail was added.
    /// </summary>
    internal static bool BandMail(AccountState account,ulong faction,string name,double before,double after,long now)
    {
        if(faction is 0 or FactionIdentity.Independent||FactionIdentity.IsSuperpower(faction)||string.IsNullOrWhiteSpace(name)||account.NativeSave is null)return false;
        var (from,to)=(Band(before),Band(after));
        if(from==to)return false;
        var direction=Array.IndexOf(BandOrder,to)>Array.IndexOf(BandOrder,from)?"UP":"DOWN";
        var save=NativeStationModel.Current(account);
        var commander=account.NativeProfile.CommanderName??account.Commander.Name;
        var message=NativeInboxMessage.Create(save.Inbox,Math.Max(0,now),0,
            $"$Inbox_Reputation_Change_Title:#MinorFaction={name};",
            $"$MISSION_UTIL_FACTION_{direction}_{to}:#MinorFaction={name}:#CommanderName={commander};") with{FactionId=faction};
        NativeStationModel.Commit(account,save with{Inbox=NativeInboxMessage.Prepend(save.Inbox,message)});
        return true;
    }

    /// <summary>Plain-row change of one faction (no-op for 0, Independent and a zero delta). Returns the applied delta.</summary>
    internal static double Adjust(AccountState account,ulong faction,double delta)
    {
        RequireDelta(delta);
        if(faction is 0 or FactionIdentity.Independent||delta==0)return 0;
        var row=Find(account.NativeReputation,faction)??Add(account.NativeReputation,faction);
        if(row is null)return 0;
        var applied=Change(row,delta);
        if(row.HaveMet is not null)row.Max=Math.Max(row.Max??row.Value,row.Value);
        return applied;
    }

    /// <summary>commander/reputation (captured 17-key shape). rank/rankProgress are the profile's ranks (imported or earned, NativeRanks); 0 without any.</summary>
    /// <param name="powerRanks">The served catalogue's rank table (NativePowerplayDigestServices.RankTable); null = no pack, rankPower 0.</param>
    internal static NativeDataReply Document(AccountState account,NativeCommanderSave save,IReadOnlyList<string> ranks,long now,Func<uint,bool> served,
        NativePowerplayRanks.Table? powerRanks=null)
    {
        var stored=new Dictionary<ulong,NativeReputationEntry>();
        foreach(var row in account.NativeReputation.Entries)if(row.FactionId is not(0 or FactionIdentity.Independent))stored.TryAdd(row.FactionId,row);
        var items=Seeds.Where(seed=>!stored.ContainsKey(seed)).Select(seed=>(Id:seed,Item:new JsonObject{["faction_id"]=seed,["reputation"]=0})).ToList();
        foreach(var row in stored.Values)
        {
            var item=new JsonObject{["faction_id"]=row.FactionId,["reputation"]=Number(row.Value)};
            if(row.HaveMet is {} met)
            {
                item["reputation_max"]=Number(row.Max??row.Value);
                item["havemet"]=new JsonObject{["hostile"]=met.Hostile,["disliked"]=met.Disliked,["neutral"]=met.Neutral,["cordial"]=met.Cordial,
                    ["friendly"]=met.Friendly,["allied"]=met.Allied};
                item["lastmet"]=row.LastMet??Neutral;
            }
            if(row.Progression is {} flags)
            {
                var progression=new JsonObject();
                if(flags.Known)progression["known"]=true;
                if(flags.Invited)progression["invited"]=true;
                if(flags.Ranked)progression["ranked"]=true;
                item["progression"]=progression;
            }
            items.Add((row.FactionId,item));
        }
        // Captured order: ascending faction_id (the superpowers 2, 3, 5, 10 first).
        var rows=new JsonArray();
        foreach(var (_,item) in items.OrderBy(value=>value.Id))rows.Add(item);
        // Ranks and rank progress come from the profile ledger (imported and/or earned by NativeRanks; captured key orders); 0 without any. EVIDENCE: the
        // client compares each rank with the one it holds and shows the rank-up message on a change (RANKS.md), so a promotion needs only this read.
        var profile=account.NativeProfile;var powerplay=NativePowerplayAssignments.Pledged(account,served)?account.NativePowerplay:new();
        JsonObject Ranks()=>new(ranks.Select(name=>KeyValuePair.Create(name,(JsonNode?)JsonValue.Create(profile.Ranks.GetValueOrDefault(name)))));
        JsonObject Progress()=>new(NativeProfileImport.ProgressOrder.Select(name=>KeyValuePair.Create(name,(JsonNode?)ProgressNumber(profile.RankProgress.GetValueOrDefault(name)))));
        return NativeDataReply.Json(new JsonObject
        {
            // Pledge header from the Powerplay ledger (imported pledge plus merits of completed assignments and activities; 0 when not pledged
            // or the power is not in the served powers/list catalogue). EVIDENCE: a pledged official commander had nonzero powerId,
            // powerJoinTime, totalMerits, meritsThisTurn and (after a weekly tick) meritsLastTurn; power_id and powerTs 0. rankPower is the
            // POLICY rank of the ledger's merits in the served rank table (NativePowerplayRanks): the client reads its power rank only from
            // this field, and the captured official commander's 0 is unexplained.
            ["powerId"]=powerplay.PowerId,["powerJoinTime"]=powerplay.PowerId==0?0:powerplay.JoinTime,["totalMerits"]=powerplay.PowerId==0?0:powerplay.TotalMerits,
            ["meritsLastTurn"]=NativePowerplayAssignments.MeritsLastTurn(account,now,served),["meritsThisTurn"]=NativePowerplayAssignments.MeritsThisTurn(account,now,served),
            // CAPTURE (full-20261213-132738 body 1256, 4.5): dailyScoreLimit 200000 (a control-score limit; no local control score, so scoreThisDay stays 0).
            ["rankPower"]=NativePowerplayRanks.Served(account,served,powerRanks),["scoreThisDay"]=0,["dailyScoreLimit"]=DailyScoreLimit,
            ["power_id"]=0,["powerTs"]=0,["votesRemaining"]=0,["powerRankStats"]=new JsonArray(),["reputations"]=rows,
            ["rank"]=Ranks(),["rankProgress"]=Progress(),["loanCeiling"]=save.Profile.LoanCeiling,["alliedCount"]=AlliedCount(account)
        });
    }

    /// <summary>CAPTURE (full-20261213-132738 body 1256): the official commander/reputation dailyScoreLimit.</summary>
    internal const int DailyScoreLimit=200_000;

    /// <summary>LOCAL POLICY (formula unresolved): stored non-superpower rows at or above 90.</summary>
    internal static int AlliedCount(AccountState account)=>account.NativeReputation.Entries.DistinctBy(value=>value.FactionId)
        .Count(value=>!FactionIdentity.IsSuperpower(value.FactionId)&&Clamp(value.Value)>=90);

    /// <summary>
    /// starsystem/factioninfo item (captured shape). Superpowers: name, empty home, influence 0, majorFactionID 0, one blank
    /// factionInfluence item. Minor factions: name/home/influence from the home system's document (home = id &amp; SystemMask);
    /// an id no local document knows gets empty strings and 0 (LOCAL POLICY). commanderReputation is the table value.
    /// </summary>
    internal static XElement FactionInfo(AccountState account,ulong id,INativeFactionDirectory directory,ulong currentSystem=0)
    {
        var reputation=Format(Value(account,id));
        if(FactionIdentity.IsSuperpower(id))
            return Item(id,FactionIdentity.SuperpowerName(id),"","0",reputation,0,new XElement("item",new XElement("address",""),new XElement("name",""),new XElement("influence","0")));
        var home=FactionIdentity.HomeSystem(id);
        // The home system's document first; a home without market data has no pack document, so the current system's
        // document (where the client met the faction) is the fallback, with influence for that system.
        // A pinned official id that does not encode its home (e.g. Pilots' Federation Local Branch) is found in the pinned system that lists it.
        var faction=(home==0?null:directory.Factions(home)?.FirstOrDefault(value=>value.Id==id))
            ??(currentSystem==0||currentSystem==home?null:directory.Factions(currentSystem)?.FirstOrDefault(value=>value.Id==id))
            ??directory.PinnedListings(id).Select(system=>directory.Factions(system)?.FirstOrDefault(value=>value.Id==id)).FirstOrDefault(value=>value is not null);
        if(faction is null)
            return Item(id,"","","0",reputation,0,new XElement("item",new XElement("address",""),new XElement("name",""),new XElement("influence","0")));
        var influence=Format(faction.Influence);
        return Item(id,faction.Name,faction.HomeSystemName,influence,reputation,faction.Superpower,
            new XElement("item",new XElement("address",faction.ListedSystem),new XElement("name",faction.ListedSystemName),new XElement("influence",influence)));
    }
    private static XElement Item(ulong id,string name,string home,string influence,string reputation,ulong major,XElement factionInfluence)=>
        new("item",new XElement("factionID",id),new XElement("factionName",name),new XElement("homeSystemName",home),new XElement("influence",influence),
            new XElement("commanderReputation",reputation),new XElement("majorFactionID",major),new XElement("factionInfluence",factionInfluence));

    /// <summary>
    /// One printed form for every reputation float: 6 significant digits (the captured values look like %g floats: 77.3349, 1.71072,
    /// 53.3818), integers without a decimal point, and no exponent (|x| &lt; 1e-4 prints 0).
    /// </summary>
    internal static string Format(double value)=>!double.IsFinite(value)||Math.Abs(value)<1e-4?"0":value.ToString("G6",CultureInfo.InvariantCulture);
    internal static string Format(decimal value)=>Format((double)value);
    private static JsonNode Number(double value)=>JsonValue.Create(double.Parse(Format(Clamp(value)),CultureInfo.InvariantCulture));
    /// <summary>
    /// A rankProgress fraction in fixed-point form (no exponent, like <see cref="Format(double)"/>), clamped to [0,1]. Unlike reputation it keeps
    /// every round-trip digit: the captured fractions carry full doubles (0.5718571428571428) and small steps matter (captured trade +0.00001
    /// per mission at Elite I), which the G6 / below-1e-4-is-0 reputation form would erase. A double below 1e-5 would serialize as "1E-05";
    /// the decimal of its round-trip text writes "0.00001" (values below 1e-28 print 0).
    /// </summary>
    internal static JsonNode ProgressNumber(double value)=>JsonValue.Create(!double.IsFinite(value)||value<=0?0m:value>=1?1m
        :decimal.Parse(value.ToString("R",CultureInfo.InvariantCulture),NumberStyles.Float,CultureInfo.InvariantCulture));

    private static NativeReputationEntry? Find(NativeReputationLedger ledger,ulong faction)=>ledger.Entries.FirstOrDefault(value=>value.FactionId==faction);
    private static NativeReputationEntry? Add(NativeReputationLedger ledger,ulong faction)
    {
        if(ledger.Entries.Count>=MaximumEntries)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","reputation.full","Reputation table is full; a new faction was not added.");
            return null;
        }
        var row=new NativeReputationEntry{FactionId=faction};ledger.Entries.Add(row);return row;
    }
    private static double Change(NativeReputationEntry row,double delta)
    {
        var before=Clamp(row.Value);
        row.Value=Clamp(Math.Round(before+delta,6));
        return row.Value-before;
    }
    private static double Clamp(double value)=>double.IsFinite(value)?Math.Clamp(value,Minimum,Maximum):0;
    private static void RequireFaction(ulong faction){if(faction==0)throw new ArgumentException("A reputation change needs a faction id.");}
    private static void RequireDelta(double delta)
    {if(!double.IsFinite(delta)||Math.Abs(delta)>2*Maximum)throw new ArgumentOutOfRangeException(nameof(delta),"A reputation change must be finite and within the table range.");}
}

/// <summary>Per-account reputation table (AccountState.NativeReputation). Absent in older state files, which load as empty.</summary>
public sealed class NativeReputationLedger
{
    public List<NativeReputationEntry> Entries{get;set;}=[];
    /// <summary>
    /// Faction-id migration marker: the official-overlay digest (<see cref="Economy.FactionIndex.OfficialDigest"/>) whose ids this
    /// account's stored rows, vouchers and missions were moved to (<see cref="NativeFactionIdMigration"/>); null in older state.
    /// </summary>
    public string? FactionIdOverlay{get;set;}
}
/// <summary>
/// One table row. Plain rows carry only the value; "met" rows (first mission contact) also carry the running maximum, the
/// havemet band flags and the stored lastmet band (captured: lastmet is not a function of the value, so it is stored).
/// </summary>
public sealed class NativeReputationEntry
{
    public ulong FactionId{get;set;}
    public double Value{get;set;}
    public double? Max{get;set;}
    public NativeHaveMet? HaveMet{get;set;}
    public string? LastMet{get;set;}
    /// <summary>Engineer-faction progression flags carried by the captured table (imported profiles only; emitted after the value).</summary>
    public NativeReputationProgression? Progression{get;set;}
}
/// <summary>Captured reputation-row progression object: only the true flags, in the order known, invited, ranked.</summary>
public sealed class NativeReputationProgression
{
    public bool Known{get;set;}
    public bool Invited{get;set;}
    public bool Ranked{get;set;}
}
public sealed class NativeHaveMet
{
    public bool Hostile{get;set;}
    public bool Disliked{get;set;}
    public bool Neutral{get;set;}
    public bool Cordial{get;set;}
    public bool Friendly{get;set;}
    public bool Allied{get;set;}
}
