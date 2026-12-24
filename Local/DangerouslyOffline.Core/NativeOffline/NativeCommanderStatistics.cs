using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Commander statistics (GET /2.0/elite/commander/stats; NEWS-STATS.md section 3).
/// <para>EVIDENCE (158 official replies, 2026-10-25..11-01): <c>&lt;data&gt;&lt;stats&gt;</c> holds 15 <c>group</c> elements in a fixed order,
/// each <c>name</c> then <c>item</c>s of <c>type</c>, <c>name</c>, <c>value</c>. The reader FUN_142581940 (RVA 0x2581940) walks
/// stats/group/item and dispatches on the type string (string, credits, number, float, time, passenger, distance); a passenger value holds
/// <c>vip</c> and/or <c>bulk</c> children with <c>delivered</c> (and optionally <c>ejected</c>). The panel is localised from the names
/// (<c>$stat_group_%s;</c>, <c>$stat_%s;</c> built at 0x2581EC0/0x258227A). Before this pass the server replied <c>&lt;stats/&gt;</c>, so the
/// reader found zero groups and the panel stayed empty.</para>
/// <para>Values: state values are derived at read time (credits, ships, used engineers); event values accumulate in
/// <see cref="NativeStatisticsLedger"/> from succeeded routes (credit deltas and the routes' own ledgers). Everything else is 0. Which
/// actions official counts under each name is INFERENCE from the names; see NEWS-STATS.md.</para>
/// </summary>
internal sealed class NativeCommanderStatistics(Func<long> clock,Func<ulong,(double X,double Y,double Z)?> coords,Func<NativeBgsServices.Sale?> lastSale)
{
    internal const string Path="/2.0/elite/commander/stats";
    /// <summary>POLICY: wall time between two dispatches counts as played time up to this gap (a game left at the menu does not count).</summary>
    internal const long MaximumPlayGapSeconds=600;
    /// <summary>
    /// Played time is gathered in memory and written to the ledger only with another counted change, a statistics read, or once this much
    /// is pending: the store skips unchanged writes, and a per-call timestamp would rewrite state.json on every read route.
    /// </summary>
    internal const long PlayFlushSeconds=300;
    private long lastSeen,pendingPlay;

    internal sealed record Item(string Group,string Name,string Type,bool Vip=false,bool VipEjected=false,bool Bulk=false)
    {
        internal string Key=>Group+"/"+Name;
    }
    private static Item[] G(string group,params (string Name,string Type)[] items)=>items.Select(value=>new Item(group,value.Name,value.Type)).ToArray();
    private static Item P(string name,bool vip,bool ejected,bool bulk)=>new("Passengers",name,"passenger",vip,ejected,bulk);

    /// <summary>EVIDENCE: the captured group and item order, names and types (identical in all 158 official replies).</summary>
    internal static readonly IReadOnlyList<Item> Layout=
    [
        ..G("Bank_Account",("Current_Wealth","credits"),("Spent_On_Ships","credits"),("Spent_On_Outfitting","credits"),("Spent_On_Repairs","credits"),
            ("Spent_On_Fuel","credits"),("Spent_On_Ammo_Consumables","credits"),("Insurance_Claims","number"),("Spent_On_Insurance","credits"),
            ("Owned_Ship_Count","number"),("Spent_On_Suits","credits"),("Spent_On_Weapons","credits"),("Spent_On_Suit_Consumables","credits"),
            ("Suits_Owned","number"),("Weapons_Owned","number"),("Spent_On_Premium_Stock","credits"),("Premium_Stock_Bought","number"),
            ("MercCoins_Current","number"),("MercCoins_Total_Earned","number"),("MercCoins_Total_Spent","number"),("MercCoins_Spent_On_MercGear","number"),
            ("MercCoins_Spent_On_Engineering","number")),
        ..G("Combat",("Bounties_Claimed","number"),("Bounty_Hunting_Profit","credits"),("Combat_Bonds","number"),("Combat_Bond_Profits","credits"),
            ("Assassinations","number"),("Assassination_Profits","credits"),("Highest_Single_Reward","credits"),("Skimmers_Killed","number"),
            ("OnFoot_Combat_Bonds","number"),("OnFoot_Combat_Bonds_Profits","credits"),("OnFoot_Vehicles_Destroyed","number"),("OnFoot_Ships_Destroyed","number"),
            ("Dropships_Taken","number"),("Dropships_Booked","number"),("Dropships_Cancelled","number"),("ConflictZone_High","number"),
            ("ConflictZone_Medium","number"),("ConflictZone_Low","number"),("ConflictZone_Total","number"),("ConflictZone_High_Wins","number"),
            ("ConflictZone_Medium_Wins","number"),("ConflictZone_Low_Wins","number"),("ConflictZone_Total_Wins","number"),("Settlement_Defended","number"),
            ("Settlement_Conquered","number"),("OnFoot_Skimmers_Killed","number"),("OnFoot_Scavs_Killed","number")),
        ..G("Crime",("Notoriety","number"),("Fines","number"),("Total_Fines","credits"),("Bounties_Received","number"),("Total_Bounties","credits"),
            ("Highest_Bounty","credits"),("Malware_Uploaded","number"),("Settlements_State_Shutdown","number"),("Production_Sabotage","number"),
            ("Production_Theft","number"),("Total_Murders","number"),("Citizens_Murdered","number"),("Omnipol_Murdered","number"),("Guards_Murdered","number"),
            ("Data_Stolen","number"),("Goods_Stolen","number"),("Sample_Stolen","number"),("Total_Stolen","number"),("Turrets_Destroyed","number"),
            ("Turrets_Overloaded","number"),("Turrets_Total","number"),("Value_Stolen_StateChange","credits"),("Profiles_Cloned","number")),
        ..G("Smuggling",("Black_Markets_Traded_With","number"),("Black_Markets_Profits","credits"),("Resources_Smuggled","number"),("Average_Profit","credits"),
            ("Highest_Single_Transaction","credits")),
        ..G("Trading",("Markets_Traded_With","number"),("Market_Profits","credits"),("Resources_Traded","number"),("Average_Profit","credits"),
            ("Highest_Single_Transaction","credits"),("Data_Sold","number"),("Goods_Sold","number"),("Assets_Sold","number")),
        ..G("Mining",("Mining_Profits","credits"),("Quantity_Mined","number"),("Materials_Collected","number")),
        ..G("Exploration",("Systems_Visited","number"),("Exploration_Profits","credits"),("Planets_Scanned_To_Level_2","number"),("Planets_Scanned_To_Level_3","number"),
            ("Efficient_Scans","number"),("Highest_Payout","credits"),("Total_Hyperspace_Distance","distance"),("Total_Hyperspace_Jumps","number"),
            ("Greatest_Distance_From_Start","distance"),("Time_Played","time"),("OnFoot_Distance_Travelled","number"),("Shuttle_Journeys","number"),
            ("Shuttle_Distance_Travelled","distance"),("Spent_On_Shuttles","credits"),("First_Footfalls","number"),("Planet_Footfalls","number"),
            ("Settlements_Visited","number")),
        new("Passengers","Passengers_Missions_Accepted","number"),
        P("Passengers_Missions_Criminal",true,false,false),P("Passengers_Missions_Businessmen",true,false,true),P("Passengers_Missions_Tourist",true,true,true),
        P("Passengers_Missions_FreedomFighters",true,true,false),P("Passengers_Missions_ScienceTeams",true,true,true),P("Passengers_Missions_POW",false,false,true),
        new("Passengers","Passengers_Missions_Disgruntled","number"),
        P("Passengers_Missions_Refugee",false,false,true),P("Passengers_Missions_AidWorker",false,false,true),P("Passengers_Missions_Politicians",false,false,true),
        P("Passengers_Missions_Explorers",true,false,false),P("Passengers_Missions_Protestors",false,false,true),P("Passengers_Missions_Soldiers",true,true,false),
        P("Passengers_Missions_HeadOfState",true,true,false),
        ..G("Passengers",("Passengers_Missions_Bulk","number"),("Passengers_Missions_VIP","number"),("Passengers_Missions_Delivered","number"),
            ("Passengers_Missions_Ejected","number")),
        ..G("Search_And_Rescue",("SearchRescue_Traded","number"),("SearchRescue_Profit","number"),("SearchRescue_Count","number"),("Salvage_Legal_POI","credits"),
            ("Salvage_Legal_Settlements","credits"),("Salvage_Illegal_POI","credits"),("Salvage_Illegal_Settlements","credits"),("Maglocks_Opened","number"),
            ("Panels_Opened","number"),("Settlements_State_FireOut","number"),("Settlements_State_Reboot","number")),
        ..G("Squadron",("Squadron_Bank_Credits_Deposited","credits"),("Squadron_Bank_Credits_Withdrawn","credits"),("Squadron_Bank_Commodities_Deposited_Num","number"),
            ("Squadron_Bank_Commodities_Deposited_Value","credits"),("Squadron_Bank_Commodities_Withdrawn_Num","number"),("Squadron_Bank_Commodities_Withdrawn_Value","credits"),
            ("Squadron_Bank_PersonalAssets_Deposited_Num","number"),("Squadron_Bank_PersonalAssets_Deposited_Value","credits"),
            ("Squadron_Bank_PersonalAssets_Withdrawn_Num","number"),("Squadron_Bank_PersonalAssets_Withdrawn_Value","credits"),
            ("Squadron_Bank_Ships_Deposited_Num","number"),("Squadron_Bank_Ships_Deposited_Value","credits"),
            ("Squadron_Leaderboard_aegis_highestcontribution","number"),("Squadron_Leaderboard_bgs_highestcontribution","number"),
            ("Squadron_Leaderboard_bounty_highestcontribution","number"),("Squadron_Leaderboard_colonisation_contribution_highestcontribution","number"),
            ("Squadron_Leaderboard_combat_highestcontribution","number"),("Squadron_Leaderboard_cqc_highestcontribution","number"),
            ("Squadron_Leaderboard_exploration_highestcontribution","number"),("Squadron_Leaderboard_mining_highestcontribution","number"),
            ("Squadron_Leaderboard_powerplay_highestcontribution","number"),("Squadron_Leaderboard_trade_highestcontribution","number"),
            ("Squadron_Leaderboard_trade_illicit_highestcontribution","number"),("Squadron_Leaderboard_operationscore_highestcontribution","number"),
            ("Squadron_Leaderboard_podiums","number")),
        ..G("Crafting",("Count_Of_Used_Engineers","number"),("Recipes_Generated","number"),("Recipes_Generated_Rank_1","number"),("Recipes_Generated_Rank_2","number"),
            ("Recipes_Generated_Rank_3","number"),("Recipes_Generated_Rank_4","number"),("Recipes_Generated_Rank_5","number"),("Suit_Mods_Applied","number"),
            ("Weapon_Mods_Applied","number"),("Suits_Upgraded","number"),("Weapons_Upgraded","number"),("Suits_Upgraded_Full","number"),
            ("Weapons_Upgraded_Full","number"),("Suit_Mods_Applied_Full","number"),("Weapon_Mods_Applied_Full","number")),
        ..G("Crew",("NpcCrew_TotalWages","credits"),("NpcCrew_Hired","number"),("NpcCrew_Fired","number"),("NpcCrew_Died","number")),
        ..G("Multicrew",("Multicrew_Time_Total","time"),("Multicrew_Gunner_Time_Total","time"),("Multicrew_Fighter_Time_Total","time"),
            ("Multicrew_Credits_Total","credits"),("Multicrew_Fines_Total","credits")),
        ..G("Material_Trader_Stats",("Trades_Completed","number"),("Materials_Traded","number"),("Encoded_Materials_Traded","number"),("Raw_Materials_Traded","number"),
            ("Grade_1_Materials_Traded","number"),("Grade_2_Materials_Traded","number"),("Grade_3_Materials_Traded","number"),("Grade_4_Materials_Traded","number"),
            ("Grade_5_Materials_Traded","number"),("Assets_Traded_In","number"),("Assets_Traded_Out","number")),
        ..G("Exobiology",("Organic_Genus_Encountered","number"),("Organic_Species_Encountered","number"),("Organic_Variant_Encountered","number"),
            ("Organic_Data_Profits","credits"),("Organic_Data","number"),("First_Logged_Profits","credits"),("First_Logged","number"),("Organic_Systems","number"),
            ("Organic_Planets","number"),("Organic_Genus","number"),("Organic_Species","number")),
    ];
    /// <summary>
    /// The Crime group of client 337337 (4.5). EVIDENCE (official full-20261209-205116, 5 replies): <c>Notoriety</c> is gone (ship notoriety lives on the
    /// ship) and PP2_*, pfb_*, Total_Cleared_Unclaimed_*, Payoff_* and Piracy_Demands_* come after Highest_Bounty, in this order and with these types.
    /// The same replies also changed the Smuggling group (<see cref="Smuggling45"/>) and added the empty <see cref="TgEncounters"/> group.
    /// </summary>
    private static readonly Item[] Crime45=G("Crime",("Fines","number"),("Total_Fines","credits"),("Bounties_Received","number"),("Total_Bounties","credits"),
        ("Highest_Bounty","credits"),("PP2_Fines","number"),("PP2_Total_Fines","credits"),("PP2_Bounties_Received","number"),("PP2_Total_Bounties","credits"),
        ("PP2_Highest_Bounty","credits"),("pfb_received","number"),("pfb_total","credits"),("pfb_highest","credits"),("Total_Cleared_Unclaimed_Bounties","credits"),
        ("Total_Cleared_Unclaimed_Crimes","number"),("Payoff_shipscan_Count","number"),("Payoff_shipscan_Total","credits"),("Payoff_contact_Count","number"),
        ("Payoff_contact_Total","credits"),("Payoff_underworld_Count","number"),("Payoff_underworld_Total","credits"),("Piracy_Demands_Total","number"),
        ("Piracy_Demands_Trustworthy","number"),("Malware_Uploaded","number"),("Settlements_State_Shutdown","number"),("Production_Sabotage","number"),
        ("Production_Theft","number"),("Total_Murders","number"),("Citizens_Murdered","number"),("Omnipol_Murdered","number"),("Guards_Murdered","number"),
        ("Data_Stolen","number"),("Goods_Stolen","number"),("Sample_Stolen","number"),("Total_Stolen","number"),("Turrets_Destroyed","number"),
        ("Turrets_Overloaded","number"),("Turrets_Total","number"),("Value_Stolen_StateChange","credits"),("Profiles_Cloned","number"));
    /// <summary>
    /// The Smuggling group of client 337337 (4.5). EVIDENCE (official full-20261209-205116, 5 replies, all values 0): Black_Markets_Traded_With stays first,
    /// then the stolenGoods_* and illegalGoods_* items replace Black_Markets_Profits, Resources_Smuggled, Average_Profit and Highest_Single_Transaction.
    /// Counted by <see cref="Smuggled45"/>; INFERENCE (names only, the capture sold no stolen or illegal goods).
    /// </summary>
    private static readonly Item[] Smuggling45=G("Smuggling",("Black_Markets_Traded_With","number"),
        ("stolenGoods_Profits","credits"),("stolenGoods_Qty","number"),("stolenGoods_Highest_Single_Transaction","credits"),
        ("stolenGoods_Highest_ProfitPerItem","credits"),("stolenGoods_Average_Profit","credits"),
        ("illegalGoods_Profits","credits"),("illegalGoods_Qty","number"),("illegalGoods_Highest_Single_Transaction","credits"),
        ("illegalGoods_Highest_ProfitPerItem","credits"),("illegalGoods_Average_Profit","credits"));
    /// <summary>
    /// EVIDENCE (same 5 replies): an empty group after Squadron, written <c>&lt;group&gt;&lt;name&gt;TG_ENCOUNTERS&lt;/name&gt;&lt;/group&gt;</c>. An item with an
    /// empty name only opens its group (<see cref="Document(AccountState,IReadOnlyList{Item})"/>); no counter.
    /// </summary>
    private static readonly Item TgEncounters=new("TG_ENCOUNTERS","","group");
    /// <summary>
    /// The 337337 layout: <see cref="Layout"/> with the Crime and Smuggling groups replaced by <see cref="Crime45"/> and <see cref="Smuggling45"/> (same
    /// places) and <see cref="TgEncounters"/> after Squadron. Every other group is the 334925 one (EVIDENCE: same names, order and types in the 5 replies).
    /// </summary>
    internal static readonly IReadOnlyList<Item> Layout45=Build45();
    private static Item[] Build45()
    {
        var items=new List<Item>();
        foreach(var group in Layout.Select(item=>item.Group).Distinct(StringComparer.Ordinal))
        {
            items.AddRange(group switch{"Crime"=>Crime45,"Smuggling"=>Smuggling45,_=>Layout.Where(item=>item.Group==group)});
            if(group=="Squadron")items.Add(TgEncounters);
        }
        return [..items];
    }
    private static readonly HashSet<string> Keys=Layout.Concat(Layout45).Where(item=>item.Name.Length>0).Select(item=>item.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>State captured before a dispatch: balance, current system, the voucher and bounty sums (null for unrelated routes).</summary>
    /// <param name="CrimeSeen">For crime/commit: the request's uid was already recorded (a retransmission the server answers again without a record).</param>
    /// <param name="Crime2Debt">For resurrect of a 337337 commander: the crime2 record total (<see cref="Crime2Debt"/>), so a prison's crime debt is not insurance.</param>
    /// <param name="LoanNo">For resurrect of a 337337 commander: the bank ledger's loan counter, so a prison loan disbursed in the call is found.</param>
    internal sealed record Mark(long Credits,ulong System,IReadOnlyDictionary<string,(long Value,long Quantity)> Vouchers,long Fines,long Bounties,bool CrimeSeen=false,
        long Crime2Debt=0,int LoanNo=0);
    /// <summary>The crime2 record total (every faction and Power fine and bounty, and the Pilots' Federation bounty), capped at the credit maximum.</summary>
    internal static long Crime2Debt(AccountState account)
    {
        if(account.NativeCrime2 is not {} crime2)return 0;
        var total=crime2.Factions.Values.Concat(crime2.Powers.Values)
            .Aggregate(crime2.PilotsFed,(sum,entry)=>NativeCrime2Ledger.Add(sum,NativeCrime2Ledger.Add(entry.Fine,entry.Bounty)));
        return (long)Math.Min((ulong)NativeStationModel.MaximumCredits,total);
    }

    internal static Mark? Before(AccountState account,string path,IReadOnlyDictionary<string,string> query)=>path is NativeMarketServices.TradePath or NativeCombatServices.VoucherRedeem
        or NativeCombatServices.Crime or NativeCombatServices.Resurrect or NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell
        or "/2.0/elite/commander/hyperspace" or NativeShipyardServices.Buy or NativeShipyardServices.ModulesTrade or NativeStationServices.Refuel
        or NativeStationServices.Repair or NativeStationServices.Restock or NativeStationServices.CrewHire or NativeStationServices.CrewFire
        or NativeMaterialTraderServices.Trade or NativeEngineeringServices.Craft or NativeTaxiServices.Booking
        or NativeOnFootVendorServices.SuitBuy or NativeOnFootVendorServices.FittableBuy or NativeOnFootVendorServices.MicroresourceBuy
        ?new(account.Commander.Credits,account.NativeSave?.Profile.CurrentSystem??0,
            account.NativeCombat.Vouchers.GroupBy(value=>value.Type).ToDictionary(group=>group.Key,group=>(group.Sum(value=>value.Value),group.Sum(value=>value.Quantity)),StringComparer.Ordinal),
            account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Sum(value=>value.Fines),account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Sum(value=>value.Value-value.Fines),
            path==NativeCombatServices.Crime&&NativeCombatServices.CrimeReplay(account.NativeCombat,query),
            path==NativeCombatServices.Resurrect&&Crime2Resurrect(account)?Crime2Debt(account):0,
            path==NativeCombatServices.Resurrect&&Crime2Resurrect(account)?account.NativeBank?.NextLoanNo??0:0)
        :null;
    private static bool Crime2Resurrect(AccountState account)=>NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;

    /// <summary>Counts a succeeded dispatch. Never throws and never changes the reply; also accrues played time on every dispatch.</summary>
    internal void Observe(AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,Mark? mark)
    {
        try
        {
            var ledger=account.NativeStatistics??=new();
            Accrue();
            var counted=mark is not null&&reply.Status is >=200 and <300;
            if(counted||pendingPlay>=PlayFlushSeconds)Flush(ledger);
            if(mark is null||!counted)return;
            var spent=Math.Max(0,mark.Credits-account.Commander.Credits);
            var earned=Math.Max(0,account.Commander.Credits-mark.Credits);
            switch(path)
            {
                case NativeMarketServices.TradePath when query.GetValueOrDefault("transactionType")=="sell"&&lastSale() is {} sale:
                {
                    var quantity=Positive(query.GetValueOrDefault("qty"));
                    var profit=Math.Max(0,sale.Revenue-sale.Cost);
                    var group=sale.BlackMarket?"Smuggling":"Trading";
                    ledger.Add(group+"/"+(sale.BlackMarket?"Black_Markets_Profits":"Market_Profits"),profit);
                    ledger.Add(group+"/"+(sale.BlackMarket?"Resources_Smuggled":"Resources_Traded"),quantity);
                    ledger.Max(group+"/Highest_Single_Transaction",sale.Revenue);
                    ledger.Add(group+"/_Sales",1);
                    var markets=sale.BlackMarket?ledger.BlackMarkets:ledger.Markets;
                    if(!markets.Contains(sale.Market)&&markets.Count<NativeStatisticsLedger.MaximumList)markets.Add(sale.Market);
                    ledger.Set(group+"/"+(sale.BlackMarket?"Black_Markets_Traded_With":"Markets_Traded_With"),markets.Count);
                    ledger.Set(group+"/Average_Profit",Math.Round(ledger.Get(group+"/"+(sale.BlackMarket?"Black_Markets_Profits":"Market_Profits"))/Math.Max(1,ledger.Get(group+"/_Sales"))));
                    // EVIDENCE (1 of 1, full-20261108-114451): a rescue handover moves Trading as above and also SearchRescue_Traded +1, _Count +1, _Profit +list price.
                    if(sale.SearchRescue){ledger.Add("Search_And_Rescue/SearchRescue_Traded",quantity);ledger.Add("Search_And_Rescue/SearchRescue_Profit",profit);ledger.Add("Search_And_Rescue/SearchRescue_Count",1);}
                    // The 4.5 Smuggling items (Layout45); a legacy commander's ledger stays as it was.
                    if(NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2)Smuggled45(ledger,sale,quantity);
                    break;
                }
                case NativeCombatServices.VoucherRedeem:
                    foreach(var (type,before) in mark.Vouchers)
                    {
                        var after=account.NativeCombat.Vouchers.Where(value=>value.Type==type).ToArray();
                        var value=before.Value-after.Sum(row=>row.Value);var count=before.Quantity-after.Sum(row=>row.Quantity);
                        if(value<=0)continue;
                        if(type=="bounty"){ledger.Add("Combat/Bounties_Claimed",Math.Max(1,count));ledger.Add("Combat/Bounty_Hunting_Profit",value);}
                        else if(type=="bond"){ledger.Add("Combat/Combat_Bonds",Math.Max(1,count));ledger.Add("Combat/Combat_Bond_Profits",value);}
                        else continue;
                        ledger.Max("Combat/Highest_Single_Reward",value);
                    }
                    break;
                case NativeCombatServices.Crime:
                {
                    var fines=account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Sum(value=>value.Fines)-mark.Fines;
                    var bounties=account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Sum(value=>value.Value-value.Fines)-mark.Bounties;
                    if(fines>0){ledger.Add("Crime/Fines",1);ledger.Add("Crime/Total_Fines",fines);}
                    if(bounties>0){ledger.Add("Crime/Bounties_Received",1);ledger.Add("Crime/Total_Bounties",bounties);}
                    if(account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Any())ledger.Max("Crime/Highest_Bounty",account.NativeCombat.Bounties.Concat(NativeShadowBroker.AllRows(account)).Max(value=>value.Value-value.Fines));
                    // Only a newly recorded crime counts (NativeCombatServices dedups a retransmitted uid via RecentCrimes and still answers 200),
                    // by its qty (1..1000, as the combat ledger's tally adds it).
                    var recorded=!mark.CrimeSeen&&query.GetValueOrDefault("uid") is {} uid&&account.NativeCombat.RecentCrimes.Contains(uid);
                    if(recorded&&query.GetValueOrDefault("crimeType") is {} crime&&crime.Contains("murder",StringComparison.OrdinalIgnoreCase))
                        ledger.Add("Crime/Total_Murders",Math.Clamp(Positive(query.GetValueOrDefault("qty")),1,1000));
                    break;
                }
                case NativeCombatServices.Resurrect when Crime2Resurrect(account):
                {
                    // A 337337 prison (NativeCombatServices.Crime2Prison) pays the rebuy and the crime debt in one call, maybe with a prison loan
                    // disbursed in it: the insurance is the rebuy only. The loan is not income (it is added back), the settled crime debt is not
                    // insurance (it is taken out). A 337337 surrender (type=handin) settles only crime debt, so it is no insurance claim.
                    var loan=(account.NativeBank?.NextLoanNo??0)>mark.LoanNo&&account.NativeBank?.Loan is {} taken?taken.Principal:0;
                    var settled=Math.Max(0,mark.Crime2Debt-Crime2Debt(account));
                    var insurance=mark.Credits-account.Commander.Credits+loan-settled;
                    if(insurance>0){ledger.Add("Bank_Account/Insurance_Claims",1);ledger.Add("Bank_Account/Spent_On_Insurance",insurance);}
                    break;
                }
                case NativeCombatServices.Resurrect when spent>0:
                    ledger.Add("Bank_Account/Insurance_Claims",1);ledger.Add("Bank_Account/Spent_On_Insurance",spent);break;
                case NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell when earned>0:
                    ledger.Add("Exploration/Exploration_Profits",earned);ledger.Max("Exploration/Highest_Payout",earned);break;
                case "/2.0/elite/commander/hyperspace":
                {
                    var to=account.NativeSave?.Profile.CurrentSystem??0;
                    if(to==0||to==mark.System)break;
                    ledger.Add("Exploration/Total_Hyperspace_Jumps",1);
                    if(ledger.StartSystem==0)ledger.StartSystem=mark.System!=0?mark.System:to;
                    if(!ledger.Systems.Contains(to)&&ledger.Systems.Count<NativeStatisticsLedger.MaximumList)ledger.Systems.Add(to);
                    if(mark.System!=0&&!ledger.Systems.Contains(mark.System)&&ledger.Systems.Count<NativeStatisticsLedger.MaximumList)ledger.Systems.Add(mark.System);
                    ledger.Set("Exploration/Systems_Visited",ledger.Systems.Count);
                    if(Distance(mark.System,to) is {} jump)ledger.Add("Exploration/Total_Hyperspace_Distance",jump);
                    if(Distance(ledger.StartSystem,to) is {} far)ledger.Max("Exploration/Greatest_Distance_From_Start",far);
                    break;
                }
                case NativeShipyardServices.Buy when spent>0:ledger.Add("Bank_Account/Spent_On_Ships",spent);break;
                case NativeShipyardServices.ModulesTrade when spent>0:ledger.Add("Bank_Account/Spent_On_Outfitting",spent);break;
                case NativeStationServices.Refuel when spent>0:ledger.Add("Bank_Account/Spent_On_Fuel",spent);break;
                case NativeStationServices.Repair when spent>0:ledger.Add("Bank_Account/Spent_On_Repairs",spent);break;
                case NativeStationServices.Restock when spent>0:ledger.Add("Bank_Account/Spent_On_Ammo_Consumables",spent);break;
                case NativeStationServices.CrewHire:ledger.Add("Crew/NpcCrew_Hired",1);break;
                case NativeStationServices.CrewFire:ledger.Add("Crew/NpcCrew_Fired",1);break;
                case NativeMaterialTraderServices.Trade:ledger.Add("Material_Trader_Stats/Trades_Completed",1);break;
                case NativeTaxiServices.Booking when spent>0:ledger.Add("Exploration/Shuttle_Journeys",1);ledger.Add("Exploration/Spent_On_Shuttles",spent);break;
                // On-foot purchases (RNK-05): the credit decrease of a succeeded suit, weapon or consumable purchase (each accepted request is a new trade).
                case NativeOnFootVendorServices.SuitBuy when spent>0:ledger.Add("Bank_Account/Spent_On_Suits",spent);break;
                case NativeOnFootVendorServices.FittableBuy when spent>0:ledger.Add("Bank_Account/Spent_On_Weapons",spent);break;
                case NativeOnFootVendorServices.MicroresourceBuy when spent>0:ledger.Add("Bank_Account/Spent_On_Suit_Consumables",spent);break;
                case NativeEngineeringServices.Craft when !query.ContainsKey("special"):
                {
                    ledger.Add("Crafting/Recipes_Generated",1);
                    var engineer=query.GetValueOrDefault("engineerId")??query.GetValueOrDefault("engineer")??"";
                    if(ulong.TryParse(engineer,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&!ledger.Engineers.Contains(id)
                        &&ledger.Engineers.Count<NativeStatisticsLedger.MaximumList)ledger.Engineers.Add(id);
                    break;
                }
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","statistics","hook.failed","A statistics hook failed; the route's own reply is unaffected.",
                new Dictionary<string,string?>{["route"]=path},error);
        }
    }

    private double? Distance(ulong a,ulong b)
    {
        if(a==0||b==0||coords(a) is not {} from||coords(b) is not {} to)return null;
        var d=Math.Sqrt((from.X-to.X)*(from.X-to.X)+(from.Y-to.Y)*(from.Y-to.Y)+(from.Z-to.Z)*(from.Z-to.Z));
        return double.IsFinite(d)?d:null;
    }
    private static long Positive(string? text)=>long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>0?value:0;

    /// <summary>The captured document: every group and item, in captured order; derived values at read time, ledger values, else 0.</summary>
    /// <summary>Session wall time since the previous dispatch, each gap capped (POLICY; a session's first call starts the clock).</summary>
    private void Accrue()
    {
        var now=clock();
        if(lastSeen>0&&now>lastSeen)pendingPlay+=Math.Min(now-lastSeen,MaximumPlayGapSeconds);
        lastSeen=now;
    }
    private void Flush(NativeStatisticsLedger ledger){if(pendingPlay>0)ledger.Add("Exploration/Time_Played",pendingPlay);pendingPlay=0;}

    internal NativeDataReply Read(AccountState account,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        Accrue();Flush(account.NativeStatistics??=new());
        return new(200,"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"+Document(account).ToString(SaveOptions.DisableFormatting));
    }
    internal static XElement Document(AccountState account)=>Document(account,NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2?Layout45:Layout);
    internal static XElement Document(AccountState account,IReadOnlyList<Item> layout)
    {
        var ledger=account.NativeStatistics??new();
        var derived=new Dictionary<string,double>(StringComparer.Ordinal)
        {
            ["Bank_Account/Current_Wealth"]=Math.Max(0,account.Commander.Credits),
            ["Bank_Account/Owned_Ship_Count"]=account.NativeSave?.Snapshot.Vessels.Count??0,
            // EVIDENCE (2026-11-08): 7 savegame suits (FlightSuit included) = 7, and 3 suit sales took it to 4; the 13 rack weapons (fitted parts have no ammo) = 13.
            ["Bank_Account/Suits_Owned"]=account.NativeProfile.OnFoot is {Suits.ValueKind:JsonValueKind.Array} owned?owned.Suits.GetArrayLength():0,
            ["Bank_Account/Weapons_Owned"]=account.NativeProfile.OnFoot is {WeaponRack.ValueKind:JsonValueKind.Array} armed?armed.WeaponRack.EnumerateArray().Count(RackWeapon):0,
            ["Crafting/Count_Of_Used_Engineers"]=ledger.Engineers.Count,
            ["Crime/Notoriety"]=NativeNotoriety.Effective(account),
        };
        // 337337 only (see MercCoinsEarned): the balance the savegame serves as commander.mercCoins.
        if(NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2)derived["Bank_Account/MercCoins_Current"]=Math.Max(0,account.NativeSave?.MercCoins??0);
        if(NativeContentBuild.LawAndDisorder(account)&&account.NativeExploration is {} exploration)
            NativePersonalCodex.AddStatistics(exploration,ledger,derived);
        var stats=new XElement("stats");XElement? group=null;
        foreach(var item in layout)
        {
            if(group is null||group.Element("name")!.Value!=item.Group)stats.Add(group=new XElement("group",new XElement("name",item.Group)));
            if(item.Name.Length==0)continue;   // an empty group (TgEncounters): the group alone
            object value=item.Type switch
            {
                "passenger"=>Passenger(item,ledger),
                "distance"=>Format(derived.TryGetValue(item.Key,out var d)?d:ledger.Get(item.Key),true),
                _=>Format(derived.TryGetValue(item.Key,out var v)?v:ledger.Get(item.Key),false),
            };
            group.Add(new XElement("item",new XElement("type",item.Type),new XElement("name",item.Name),new XElement("value",value)));
        }
        return new XElement("data",stats);
    }
    /// <summary>A passenger value in the item's captured child shape; delivered = the ledger's "Group/Item/vip" or "/bulk" headcount, ejected 0.</summary>
    private static object[] Passenger(Item item,NativeStatisticsLedger ledger)
    {
        var parts=new List<object>();
        if(item.Vip)parts.Add(new XElement("vip",new XElement("delivered",Format(ledger.Get(item.Key+VipSuffix),false)),item.VipEjected?new XElement("ejected",0):null));
        if(item.Bulk)parts.Add(new XElement("bulk",new XElement("delivered",Format(ledger.Get(item.Key+BulkSuffix),false))));
        return [..parts];
    }

    // ---------------------------------------------------------------- direct hooks (RNK-05: the mission session and on-foot routes)

    internal const string VipSuffix="/vip",BulkSuffix="/bulk";
    /// <summary>INFERENCE (names): the server's passenger types (offer PassengerType) to the captured per-type passenger items. Medical has no item; no generated type maps to
    /// Protestors, HeadOfState or Disgruntled.</summary>
    internal static readonly IReadOnlyDictionary<string,string> PassengerItems=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["Criminal"]="Passengers_Missions_Criminal",["Business"]="Passengers_Missions_Businessmen",["Tourist"]="Passengers_Missions_Tourist",
        ["Terrorist"]="Passengers_Missions_FreedomFighters",["Scientist"]="Passengers_Missions_ScienceTeams",["POW"]="Passengers_Missions_POW",
        ["Refugee"]="Passengers_Missions_Refugee",["AidWorker"]="Passengers_Missions_AidWorker",["Politician"]="Passengers_Missions_Politicians",
        ["Explorer"]="Passengers_Missions_Explorers",["Soldier"]="Passengers_Missions_Soldiers",
    };
    /// <summary>The per-type ledger key of a delivery ("Passengers/&lt;item&gt;/vip" or "/bulk"), or null when the type has no item or the item
    /// has no such child in the captured layout (e.g. a bulk Terrorist group: FreedomFighters is VIP only). The aggregates still count it.</summary>
    internal static string? PassengerKey(string type,bool vip)=>PassengerItems.TryGetValue(type,out var name)
        &&Layout.FirstOrDefault(item=>item.Group=="Passengers"&&item.Name==name) is {} item&&(vip?item.Vip:item.Bulk)?item.Key+(vip?VipSuffix:BulkSuffix):null;

    /// <summary>Applies a counter change to the account's ledger. Never throws: a failed hook is logged and the caller's reply is unaffected.</summary>
    private static void Count(AccountState account,string hook,Action<NativeStatisticsLedger> change)
    {
        try{change(account.NativeStatistics??=new());}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","statistics","hook.failed","A statistics hook failed; the caller's reply is unaffected.",
                new Dictionary<string,string?>{["hook"]=hook},error);
        }
    }

    /// <summary>
    /// A Vista Genomics sale (organic/trade/sell, after the commit). INFERENCE from the names: Organic_Data = analyses sold, Organic_Data_Profits = the
    /// credited earnings, First_Logged / First_Logged_Profits = first-seller items and their bonus (owner decision D1); the distinct counters are
    /// derived from the commander's organic ledger (systems, planets, genera, species of sold data; variants/species/genera logged = Encountered).
    /// </summary>
    internal static void OrganicsSold(AccountState account,int items,long earnings,int firsts,long bonus)=>Count(account,"organic.sell",ledger=>
    {
        ledger.Add("Exobiology/Organic_Data",items);ledger.Add("Exobiology/Organic_Data_Profits",earnings);
        ledger.Add("Exobiology/First_Logged",firsts);ledger.Add("Exobiology/First_Logged_Profits",bonus);
        if(account.NativeOrganics is not {} organics)return;
        // organicId = variant × 10^8 + genus × 10^4 + species (testing_tools/organics-extractor).
        static long Genus(long id)=>id/10_000%10_000;
        static long Species(long id)=>id%1_000_000;
        ledger.Set("Exobiology/Organic_Systems",organics.Sold.Select(value=>value.SystemAddress).Distinct().Count());
        ledger.Set("Exobiology/Organic_Planets",organics.Sold.Select(value=>value.BodyAddress).Distinct().Count());
        ledger.Set("Exobiology/Organic_Genus",organics.Sold.Select(value=>Genus(value.OrganicId)).Distinct().Count());
        ledger.Set("Exobiology/Organic_Species",organics.Sold.Select(value=>Species(value.OrganicId)).Distinct().Count());
        ledger.Set("Exobiology/Organic_Genus_Encountered",organics.Logged.Select(value=>Genus(value.OrganicId)).Distinct().Count());
        ledger.Set("Exobiology/Organic_Species_Encountered",organics.Logged.Select(value=>Species(value.OrganicId)).Distinct().Count());
        ledger.Set("Exobiology/Organic_Variant_Encountered",organics.Logged.Select(value=>value.OrganicId).Distinct().Count());
    });

    /// <summary>A mission accepted (RPC83 success, after the offer left its board, so a retransmitted accept is refused and counts nothing).
    /// INFERENCE: Passengers_Missions_Accepted counts accepted passenger missions (official capture: far fewer accepted than passengers delivered).</summary>
    internal static void MissionAccepted(AccountState account,NativeMissionFamily family)
    {
        if(family is NativePassengerFamily)Count(account,"mission.accept",ledger=>ledger.Add("Passengers/Passengers_Missions_Accepted",1));
    }

    /// <summary>
    /// A paid mission turn-in (after the commit, in the transaction that removes the mission from the ledger, so a retransmitted turn-in finds no
    /// mission and counts nothing). <paramref name="credits"/> = the RPC87 creditDelta (the base reward).
    /// <para>EVIDENCE (official reply): each per-type passenger value and the Bulk, VIP and Delivered totals are passenger headcounts (the bulk
    /// children sum to Bulk, the VIP children to VIP, Bulk + VIP = Delivered). INFERENCE: VIP = the VIP lounge families, bulk = the others;
    /// Assassinations = assassination turn-ins (ship and on foot); Settlement_Defended = on-foot settlement defence turn-ins.</para>
    /// </summary>
    internal static void MissionTurnedIn(AccountState account,NativeMissionFamily family,NativeMission mission,long credits)
    {
        Count(account,"mission.turnin",ledger=>
        {
            switch(family)
            {
                case NativePassengerFamily when mission.Offer.PassengerCount>0:
                {
                    var count=mission.Offer.PassengerCount;var vip=family is NativePassengerVipFamily or NativeSightseeingFamily or NativeLongRangePassengerFamily;
                    ledger.Add(vip?"Passengers/Passengers_Missions_VIP":"Passengers/Passengers_Missions_Bulk",count);
                    ledger.Add("Passengers/Passengers_Missions_Delivered",count);
                    if(PassengerKey(mission.Offer.PassengerType,vip) is {} key)ledger.Add(key,count);
                    break;
                }
                case NativeAssassinateFamily or NativeOnFootAssassinationFamily:
                    ledger.Add("Combat/Assassinations",1);ledger.Add("Combat/Assassination_Profits",credits);break;
                case NativeOnFootDefenceFamily:
                    ledger.Add("Combat/Settlement_Defended",1);break;
            }
        });
    }

    /// <summary>An ended ground conflict-zone run, once (NativeSettlementCapture.Settle, after its Settled flag). Tier Low/Med/High.
    /// INFERENCE: ConflictZone_&lt;tier&gt; and _Total count zones fought to an end, _Wins those won; only ground zones have a server signal.</summary>
    internal static void GroundZoneEnded(AccountState account,string tier,bool won)
    {
        var name=tier switch{"High"=>"High","Med"=>"Medium",_=>"Low"};
        Count(account,"groundzone.end",ledger=>
        {
            ledger.Add("Combat/ConflictZone_"+name,1);ledger.Add("Combat/ConflictZone_Total",1);
            if(won){ledger.Add("Combat/ConflictZone_"+name+"_Wins",1);ledger.Add("Combat/ConflictZone_Total_Wins",1);}
        });
    }
    /// <summary>The commander's side took a settlement (NativeSettlementCapture.Apply, once per run).</summary>
    internal static void SettlementConquered(AccountState account)=>Count(account,"settlement.conquered",ledger=>ledger.Add("Combat/Settlement_Conquered",1));

    /// <summary>
    /// A committed sale of a 337337 commander, to the 4.5 Smuggling items (<see cref="Smuggling45"/>). INFERENCE (names; the capture sold no stolen or
    /// illegal goods): a stolen sale (<c>Sale.Stolen</c>: a criminal owner's open market or a black market) counts as stolenGoods_* only, any other
    /// black-market sale as illegalGoods_* (one class per sale, POLICY); any other sale counts nothing here.
    /// _Profits = revenue minus the sold units' purchase value, _Qty = units, _Highest_Single_Transaction = the largest revenue (as the 334925 item),
    /// _Highest_ProfitPerItem = the largest profit / units, _Average_Profit = _Profits / sales (EVIDENCE: the captured Trading Average_Profit times an
    /// integer, read as the sale count, is exactly Market_Profits). The sale count is the helper "Smuggling/_&lt;kind&gt;_Sales". Counters start at 0 for every commander (no back-fill).
    /// </summary>
    internal static void Smuggled45(NativeStatisticsLedger ledger,NativeBgsServices.Sale sale,long quantity)
    {
        var kind=sale.Stolen?"stolenGoods":sale.BlackMarket?"illegalGoods":null;
        if(kind is null)return;
        var prefix="Smuggling/"+kind;
        var profit=Math.Max(0,sale.Revenue-sale.Cost);
        ledger.Add(prefix+"_Profits",profit);ledger.Add(prefix+"_Qty",quantity);
        ledger.Max(prefix+"_Highest_Single_Transaction",sale.Revenue);
        if(quantity>0)ledger.Max(prefix+"_Highest_ProfitPerItem",Math.Round((double)profit/quantity));
        ledger.Add("Smuggling/_"+kind+"_Sales",1);
        ledger.Set(prefix+"_Average_Profit",Math.Round(ledger.Get(prefix+"_Profits")/Math.Max(1,ledger.Get("Smuggling/_"+kind+"_Sales"))));
    }

    // ---------------------------------------------------------------- crime2 (client 337337) hooks: the 4.5 Crime group (Layout45)

    /// <summary>
    /// A crime2 jurisdiction confirmed (crime2/confirm, an authority scan, a surrender, a death, or a crime against authority confirmed at once), inside
    /// the route's transaction. EVIDENCE (full-20261209-205116, stats 19:09:46 -> 19:19:51 around the one confirm of faction 24000 + Power 6000, two
    /// crimes): Bounties_Received +1 and Total_Bounties +24000, Highest_Bounty 24000 for the faction; PP2_Bounties_Received +1, PP2_Total_Bounties and
    /// PP2_Highest_Bounty 6000 for the Power. So one count per confirmed jurisdiction (not per crime), the faction part to the plain counters and the
    /// Power part to PP2_*. INFERENCE: Highest = the largest total a jurisdiction has held (<paramref name="held"/>; equal to the amount in the capture);
    /// a confirmed fine counts in Fines / Total_Fines (PP2_Fines / PP2_Total_Fines), as the 334925 group did.
    /// </summary>
    internal static void Crime2Confirmed(AccountState account,bool power,ulong fine,ulong bounty,ulong held)=>Count(account,"crime2.confirm",ledger=>
    {
        var prefix=power?"Crime/PP2_":"Crime/";
        if(fine>0){ledger.Add(prefix+"Fines",1);ledger.Add(prefix+"Total_Fines",fine);}
        if(bounty>0){ledger.Add(prefix+"Bounties_Received",1);ledger.Add(prefix+"Total_Bounties",bounty);ledger.Max(prefix+"Highest_Bounty",held);}
    });
    /// <summary>
    /// A dropped UCB. EVIDENCE (full-20261209-205116): each supercruise clear added the UCB's faction + Power bounty (24000 + 6000 = 30000) to
    /// Total_Cleared_Unclaimed_Bounties and 2 to Total_Cleared_Unclaimed_Crimes. INFERENCE: 2 = the two crimes (piracy and assault) committed into it; the
    /// capture cannot tell it from the two jurisdictions (faction and Power), which are also 2.
    /// </summary>
    internal static void UcbCleared(AccountState account,ulong bounty,int crimes)=>Count(account,"crime2.ucbclear",ledger=>
    {
        ledger.Add("Crime/Total_Cleared_Unclaimed_Bounties",bounty);ledger.Add("Crime/Total_Cleared_Unclaimed_Crimes",crimes);
    });
    /// <summary>A cargo demand the target surrendered to (EVIDENCE: Piracy_Demands_Total counted 1 of 4 demands, the surrendered one). INFERENCE
    /// (name): Piracy_Demands_Trustworthy counts those the client did not report as untrustworthy (the captured one was, and it stayed 0).</summary>
    internal static void PiracyDemand(AccountState account,bool trustworthy)=>Count(account,"crime2.demand",ledger=>
    {
        ledger.Add("Crime/Piracy_Demands_Total",1);
        if(trustworthy)ledger.Add("Crime/Piracy_Demands_Trustworthy",1);
    });
    /// <summary>A crime2/payoff that paid something. INFERENCE (names; the capture has no stats read after its two payoffs): Payoff_&lt;venue&gt;_Count +1 per
    /// call and _Total += the amount; venue shipscan (shipscan=1), underworld (a Record Cleaner, underworld=1) or contact (an Administrative Contact).</summary>
    internal static void Crime2Payoff(AccountState account,string venue,ulong total)=>Count(account,"crime2.payoff",ledger=>
    {
        if(total==0)return;
        ledger.Add("Crime/Payoff_"+venue+"_Count",1);ledger.Add("Crime/Payoff_"+venue+"_Total",total);
    });
    /// <summary>A Pilots' Federation bounty booked. INFERENCE (names; no capture): pfb_received +1, pfb_total += the amount, pfb_highest = the largest
    /// Pilots' Federation total held.</summary>
    internal static void PilotsFederationBounty(AccountState account,ulong amount,ulong held)=>Count(account,"crime2.pfb",ledger=>
    {
        ledger.Add("Crime/pfb_received",1);ledger.Add("Crime/pfb_total",amount);ledger.Max("Crime/pfb_highest",held);
    });

    /// <summary>A committed bartender sale (vendors/microresources/multisell). INFERENCE (Odyssey names): bartender Item = goods, Component = assets,
    /// Data = data; units sold.</summary>
    /// <summary>
    /// Bank_Account MercCoins_* (337337 only; a legacy commander keeps serving 0, as before). INFERENCE from the names (the captured replies were all 0):
    /// MercCoins_Current = the save's balance (derived at read time); Total_Earned = coins awarded (mission turn-in, operation reward);
    /// Total_Spent = every coin spend; Spent_On_MercGear = coin offers bought at outfitting (the "mercgear" rows); Spent_On_Engineering = coin prices of
    /// ship engineering crafts and on-foot suit/weapon modifications. Each hook runs after its save commit.
    /// </summary>
    internal const string MercGearSpend="MercCoins_Spent_On_MercGear",EngineeringSpend="MercCoins_Spent_On_Engineering";
    internal static void MercCoinsEarned(AccountState account,long coins)
    {
        if(coins<=0||NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return;
        Count(account,"merccoins.earn",ledger=>ledger.Add("Bank_Account/MercCoins_Total_Earned",coins));
    }
    internal static void MercCoinsSpent(AccountState account,long coins,string item)
    {
        if(coins<=0||NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return;
        Count(account,"merccoins.spend",ledger=>{ledger.Add("Bank_Account/MercCoins_Total_Spent",coins);ledger.Add("Bank_Account/"+item,coins);});
    }
    internal static void BartenderSold(AccountState account,IEnumerable<(string Category,int Quantity)> sales)=>Count(account,"bartender.sell",ledger=>
    {
        foreach(var (category,quantity) in sales)
            if(category switch{"Item"=>"Trading/Goods_Sold","Component"=>"Trading/Assets_Sold","Data"=>"Trading/Data_Sold",_=>null} is {} key)ledger.Add(key,quantity);
    });
    /// <summary>A committed premium stock purchase. The buy route itself also counts the credits under Spent_On_Suits or Spent_On_Weapons (INFERENCE).</summary>
    internal static void PremiumStockBought(AccountState account,long price)=>Count(account,"onfoot.premium",ledger=>
    {
        ledger.Add("Bank_Account/Premium_Stock_Bought",1);ledger.Add("Bank_Account/Spent_On_Premium_Stock",price);
    });
    /// <summary>A committed on-foot grade upgrade (vendors/suits/upgrade, personafittables/upgrade). INFERENCE: _Full = upgraded to the top grade.</summary>
    internal static void OnFootUpgraded(AccountState account,bool suit,bool full)=>Count(account,"onfoot.upgrade",ledger=>
    {
        var name=suit?"Suits":"Weapons";
        ledger.Add($"Crafting/{name}_Upgraded",1);
        if(full)ledger.Add($"Crafting/{name}_Upgraded_Full",1);
    });
    /// <summary>A committed on-foot engineer modification. INFERENCE: _Full = the modification that filled the item's last free slot.</summary>
    internal static void OnFootModified(AccountState account,bool suit,bool full)=>Count(account,"onfoot.modification",ledger=>
    {
        var name=suit?"Suit":"Weapon";
        ledger.Add($"Crafting/{name}_Mods_Applied",1);
        if(full)ledger.Add($"Crafting/{name}_Mods_Applied_Full",1);
    });
    private static bool RackWeapon(JsonElement entry)=>entry.ValueKind==JsonValueKind.Object&&entry.TryGetProperty("module",out var module)
        &&module.ValueKind==JsonValueKind.Object&&module.TryGetProperty("ammo",out _)&&module.TryGetProperty("name",out var name)&&name.ValueKind==JsonValueKind.String
        &&name.GetString()!.StartsWith("Wpn_",StringComparison.Ordinal);
    /// <summary>EVIDENCE: integer text for counts and credits; distances are decimal light years ("1234.5678901234").</summary>
    private static string Format(double value,bool distance)=>!double.IsFinite(value)||value<0?"0"
        :distance?Math.Round(value,10).ToString("0.##########",CultureInfo.InvariantCulture):Math.Round(value).ToString("0",CultureInfo.InvariantCulture);
    internal static bool Known(string key)=>Keys.Contains(key);
}

/// <summary>Accumulated commander statistics (AccountState.NativeStatistics; NEWS-STATS.md). Absent in older state files, which load empty.</summary>
public sealed class NativeStatisticsLedger
{
    internal const int MaximumList=100_000,MaximumValues=512;
    internal const double MaximumValue=1e15;
    /// <summary>Accumulated values keyed "Group/Item" (and "Group/_Sales" helper counters).</summary>
    public Dictionary<string,double> Values{get;set;}=new(StringComparer.Ordinal);
    public List<ulong> Systems{get;set;}=[];
    public List<ulong> Markets{get;set;}=[];
    public List<ulong> BlackMarkets{get;set;}=[];
    public List<ulong> Engineers{get;set;}=[];
    /// <summary>The first system a jump left from (Greatest_Distance_From_Start); 0 until the first jump.</summary>
    public ulong StartSystem{get;set;}
    internal double Get(string key)=>Values.TryGetValue(key,out var value)?value:0;
    internal void Add(string key,double amount){if(amount>0)Set(key,Get(key)+amount);}
    internal void Max(string key,double value){if(value>Get(key))Set(key,value);}
    internal void Set(string key,double value)
    {
        if(!double.IsFinite(value))return;
        if(!Values.ContainsKey(key)&&Values.Count>=MaximumValues)return;
        Values[key]=Math.Clamp(value,0,MaximumValue);
    }
    internal static bool Valid(NativeStatisticsLedger? ledger)=>ledger is null||ledger.Values is not null&&ledger.Values.Count<=MaximumValues
        &&ledger.Values.All(pair=>pair.Key is {Length:>0 and <=128}&&double.IsFinite(pair.Value)&&pair.Value is >=0 and <=MaximumValue)
        &&ledger.Systems is {Count:<=MaximumList}&&ledger.Markets is {Count:<=MaximumList}&&ledger.BlackMarkets is {Count:<=MaximumList}
        &&ledger.Engineers is {Count:<=MaximumList};
}
