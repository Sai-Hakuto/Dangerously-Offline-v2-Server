using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>How engineer recipes with a merc-coin price are charged (EDO_ENGINEER_PRICING).</summary>
internal enum NativeEngineerPricing
{
    /// <summary>The captured coin price is debited from the commander's coin balance (default, owner decision 2026-10-29).</summary>
    Coins,
    /// <summary>X-157: the coin price is converted to credits (<see cref="NativeEngineeringCatalogue.CreditsPerMercCoin"/>); coins are never spent.</summary>
    Credits,
}

/// <summary>
/// Mercenary coins (POLICY, owner decision 2026-10-29: coins are earned by mercenary work, i.e. pirate-kill missions and, once served,
/// ground missions). The balance is server-authoritative: <see cref="NativeCommanderSave.MercCoins"/>, served as GET commander/savegame
/// commander.mercCoins (the client reads it at login; X-177) and as the absolute mercCoins of every engineer craft and modules/trade reply.
/// The mission terminal result (RPC87) carries no coin field (X-175), so a balance earned by a turn-in reaches the client display on the
/// next savegame read (relog) or the next craft/outfitting reply.
/// <para>EDO_MERC_COINS_PER_PIRATE_MISSION = 0..1000 coins for one successful pirate-kill turn-in (0 disables the award). Default
/// <see cref="DefaultPerPirateMission"/>: the captured engineer catalogue (engineering-recipes-20261027, 147 recipes) prices 25 grade-1..3
/// recipes in coins at 5..20 coins per roll, mean and median 10 (grade 4: 10..25, grade 5: 15..30). Three coins make a typical grade-1..3
/// roll cost about 3.3 missions (5-coin roll 2, 20-coin roll 7); a whole grade is five rolls (about 17 missions at 10 coins).</para>
/// <para>EDO_ENGINEER_PRICING = coins (default) | credits. An invalid value is logged and the default is used.</para>
/// </summary>
internal sealed record NativeMercCoinPolicy(long PerPirateMission,NativeEngineerPricing Pricing)
{
    internal const string PerPirateMissionVariable="EDO_MERC_COINS_PER_PIRATE_MISSION",PricingVariable="EDO_ENGINEER_PRICING";
    internal const long DefaultPerPirateMission=3,MaximumPerMission=1_000;
    /// <summary>POLICY storage bound of the stored balance (well inside a signed 32-bit client field). Earnings stop at the official total cap
    /// (<see cref="Caps.Official"/>, 9999, <see cref="Earn"/>); a balance above it from before the caps is kept (grandfathered), so this bound stays.</summary>
    internal const long MaximumBalance=1_000_000_000;
    internal static readonly NativeMercCoinPolicy Default=new(DefaultPerPirateMission,NativeEngineerPricing.Coins);

    internal static NativeMercCoinPolicy FromEnvironment()=>Parse(Environment.GetEnvironmentVariable(PerPirateMissionVariable),Environment.GetEnvironmentVariable(PricingVariable));
    internal static NativeMercCoinPolicy Parse(string? perPirateMission,string? pricing)
    {
        long amount=DefaultPerPirateMission;
        if(!string.IsNullOrWhiteSpace(perPirateMission))
            amount=long.TryParse(perPirateMission.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value<=MaximumPerMission?value:Invalid(PerPirateMissionVariable,DefaultPerPirateMission);
        var mode=(pricing??"").Trim().ToLowerInvariant() switch
        {
            "" or "coins"=>NativeEngineerPricing.Coins,
            "credits"=>NativeEngineerPricing.Credits,
            _=>Invalid(PricingVariable,NativeEngineerPricing.Coins),
        };
        return new(amount,mode);
    }
    /// <summary>
    /// Coins for one pirate-kill turn-in. POLICY: scaled by the combat rank the offer was generated for (0..8, as its credit reward is):
    /// amount × (4 + rank) / 4, rounded down (rank 0..1 the base, rank 4 double, Elite triple).
    /// </summary>
    internal long PirateMission(int combatRank)=>PerPirateMission*(4+Math.Clamp(combatRank,0,8))/4;
    /// <summary>The balance after an award, clamped to <see cref="MaximumBalance"/> (an award never refuses a turn-in). Not used for earnings any
    /// more (<see cref="Earn"/> applies the official caps); kept for the RPC114 projection of an operation reward.</summary>
    internal static long Add(long balance,long award)=>Math.Clamp(Math.Max(0,balance)+Math.Max(0,award),0,MaximumBalance);
    private static T Invalid<T>(string variable,T fallback)
    {
        OfflineDiagnostics.Current?.Write("warning","merccoins","policy.invalid",$"{variable} is invalid; using {fallback}.");
        return fallback;
    }

    // ------------------------------------------------------------------------------------------------ official caps (savegame constants)

    /// <summary>
    /// The official merc coin caps. CAPTURE (full-20261213-132738 body 130, GET commander/savegame, semver 4.5.0.0, top-level <c>constants</c>):
    /// MercCoinWeeklySoftCap "1000", MercCoinTotalCap "9999", MercCoinWeeklyDiminishingReturnRate "0.85" (quoted strings) and MercCoinWeeklyCap 1000
    /// (a JSON number), in that order, just before PlanetaryDepositReplenishmentDelaySeconds. How the official server applies them is NOT captured
    /// (every captured savegame has mercCoinThisWeek 0 and mercCoinsInWeekAdjusted 0); <see cref="Apply"/> is the delegated economy decision
    /// (maintainer, docs/decisions/D64-merc-coin-caps.md, for the production-economy decisions log).
    /// </summary>
    internal sealed record Caps(long WeeklySoftCap,double DiminishingRate,long WeeklyCap,long TotalCap)
    {
        internal static readonly Caps Official=new(1000,0.85,1000,9999);
    }

    /// <summary>The four constants as the captured savegame carries them (types and order verbatim; fresh nodes per call).</summary>
    internal static IEnumerable<(string Key,System.Text.Json.Nodes.JsonNode Value)> SavegameConstants()
    {
        yield return ("MercCoinWeeklySoftCap",System.Text.Json.Nodes.JsonValue.Create("1000"));
        yield return ("MercCoinTotalCap",System.Text.Json.Nodes.JsonValue.Create("9999"));
        yield return ("MercCoinWeeklyDiminishingReturnRate",System.Text.Json.Nodes.JsonValue.Create("0.85"));
        yield return ("MercCoinWeeklyCap",System.Text.Json.Nodes.JsonValue.Create(1000));
    }

    /// <summary>The served savegame with <see cref="SavegameConstants"/> in its top-level <c>constants</c> (created when absent; a member already
    /// present is kept), the merge rule of NativePlanetaryMining.ComposeConstants. A document that is not a JSON object, or whose <c>constants</c> is
    /// not an object, is returned unchanged. Composed before the planetary constants, so the captured order (MercCoin* first) holds.</summary>
    internal static string ComposeConstants(string document)
    {
        if(System.Text.Json.Nodes.JsonNode.Parse(document) is not System.Text.Json.Nodes.JsonObject root)return document;
        if(root["constants"] is not System.Text.Json.Nodes.JsonObject constants)
        {
            if(root.ContainsKey("constants"))return document;
            root["constants"]=constants=new System.Text.Json.Nodes.JsonObject();
        }
        foreach(var (key,value) in SavegameConstants())
            if(!constants.ContainsKey(key))constants[key]=value;
        return root.ToJsonString();
    }

    /// <summary>The weekly counter's week: the Thursday 07:00 UTC weekly tick used by every weekly server rule (NativeCarrierUpkeep.Week; the
    /// official merc coin reset time is not captured).</summary>
    internal static long Week(long nowUnix)=>NativeCarrierUpkeep.Week(nowUnix);

    /// <summary>
    /// One earning under the caps (pure). The week's counter starts again when <paramref name="currentWeek"/> differs from the stored one.
    /// POLICY (D64): the raw award counts in full up to the weekly soft cap (of raw coins this week); the part above it counts at the diminishing
    /// rate, rounded down; the adjusted amount is then limited to what the weekly cap (of adjusted coins this week) still allows, then to the room
    /// under the total cap. A balance at or above the total cap (one earned before the caps existed) is grandfathered: never reduced, it just earns
    /// nothing more. Only earnings pass through here; spending and admin edits do not.
    /// </summary>
    internal static (long Balance,NativeMercCoinWeek Week,long Granted,bool Grandfathered) Apply(long balance,NativeMercCoinWeek? week,long award,long currentWeek,Caps caps)
    {
        balance=Math.Max(0,balance);award=Math.Max(0,award);
        var w=week is {} stored&&stored.Week==currentWeek?stored:new NativeMercCoinWeek{Week=currentWeek};
        var full=Math.Min(award,Math.Max(0,caps.WeeklySoftCap-w.Earned));
        var adjusted=full+(long)Math.Floor((award-full)*Math.Clamp(caps.DiminishingRate,0,1));
        adjusted=Math.Min(adjusted,Math.Max(0,caps.WeeklyCap-w.Adjusted));
        var grandfathered=balance>=caps.TotalCap;
        var granted=grandfathered?0:Math.Min(adjusted,caps.TotalCap-balance);
        var next=w with{Earned=Math.Min(MaximumBalance,w.Earned+award),Adjusted=Math.Min(MaximumBalance,w.Adjusted+granted)};
        return (balance+granted,next,granted,grandfathered);
    }

    private static readonly HashSet<uint> GrandfatherLogged=[];
    /// <summary>
    /// An earning of <paramref name="award"/> coins into <paramref name="save"/> under <see cref="Caps.Official"/> at <paramref name="nowUnix"/>: the save
    /// with the new balance and weekly counter, and the coins actually credited. A grandfathered balance (above the total cap) is logged once per
    /// commander and process.
    /// </summary>
    internal static (NativeCommanderSave Save,long Granted) Earn(AccountState account,NativeCommanderSave save,long award,long nowUnix)
    {
        if(award<=0)return (save,0);
        var (balance,week,granted,grandfathered)=Apply(save.MercCoins,save.MercCoinWeek,award,Week(nowUnix),Caps.Official);
        if(grandfathered)
        {
            bool first;
            lock(GrandfatherLogged){if(GrandfatherLogged.Count>=4096)GrandfatherLogged.Clear();first=GrandfatherLogged.Add(account.NativeUserId);}
            if(first)OfflineDiagnostics.Current?.Write("info","merccoins","merccoins.grandfathered",
                "The merc coin balance is at or above the official total cap; it is kept, and new earnings add nothing.",
                new Dictionary<string,string?>{["balance"]=save.MercCoins.ToString(CultureInfo.InvariantCulture),["totalCap"]=Caps.Official.TotalCap.ToString(CultureInfo.InvariantCulture)});
        }
        return (save with{MercCoins=balance,MercCoinWeek=week},granted);
    }

    /// <summary>The served weekly members (commander.mercCoinThisWeek, commander.mercCoinsInWeekAdjusted): the stored counter of the current week,
    /// else 0 (a counter from an earlier week is not served; the stored state is not changed by a read).</summary>
    internal static (long ThisWeek,long Adjusted) Served(NativeMercCoinWeek? week,long nowUnix)=>
        week is {} stored&&stored.Week==Week(nowUnix)?(stored.Earned,stored.Adjusted):(0,0);
}

/// <summary>The merc coin earnings of one week (<see cref="NativeMercCoinPolicy.Week"/>): the raw coins earned and the coins credited after the caps.</summary>
public sealed record NativeMercCoinWeek : StateRecord
{
    public long Week{get;init;}
    public long Earned{get;init;}
    public long Adjusted{get;init;}
    internal bool Valid=>Week>=0&&Earned is >=0 and <=NativeMercCoinPolicy.MaximumBalance&&Adjusted is >=0 and <=NativeMercCoinPolicy.MaximumBalance;
}
