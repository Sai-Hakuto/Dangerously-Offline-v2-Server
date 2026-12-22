using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>The prices and limits of the shadow broker (docs/SHADOW-BROKER-SPEC.md 5.6); every value is POLICY except <see cref="NativeMissionRewards.UnitValue"/> (EVIDENCE fit 306/306).</summary>
internal static class NativeShadowBrokerPolicy
{
    internal const string FamilyKey="ShadowBroker";
    /// <summary>Givers that offer a material contract (one each), the first of them.</summary>
    internal const int MaterialGivers=2;
    /// <summary>An unaccepted or unpaid contract lasts as long as a donation.</summary>
    internal const long OfferSeconds=4*3600;
    /// <summary>The premium over what an official reward gives up for one unit.</summary>
    internal const decimal Premium=1.6m;
    internal const long WeekSeconds=7*24*3600;
    /// <summary>Purchase rows kept (one per hand-in, oldest out): well above what the weekly limits and the offer bound allow.</summary>
    internal const int MaximumPurchases=64;

    internal static int Pack(int tier)=>tier>=4?3:tier==3?6:12;
    internal static long Price(int tier,int quantity)=>(long)decimal.Truncate(NativeMissionRewards.UnitValue[tier]*quantity*Premium);
    /// <summary>Units of a tier one commander may buy in a rolling week; null: no limit.</summary>
    internal static int? WeeklyLimit(int tier)=>tier switch{5=>6,4=>12,_=>null};
    /// <summary>The tier of a material the broker sells, 0 for any other name.</summary>
    internal static int TierOf(string material)=>NativeMissionRewards.Materials.FirstOrDefault(row=>row.Name.Equals(material,StringComparison.OrdinalIgnoreCase)).Tier;
    /// <summary>Within a week of now on either side: a purchase dated further ahead was made while the PC clock was wrong, and would count until that date came round.</summary>
    private static bool InWeek(NativeShadowPurchase row,long now)=>Math.Abs(now-row.Unix)<WeekSeconds;
    /// <summary>Units of a tier bought in the rolling week.</summary>
    internal static int Bought(NativeShadowBrokerLedger? ledger,int tier,long now)=>ledger?.Purchases.Where(row=>row.Tier==tier&&InWeek(row,now)).Sum(row=>row.Units)??0;
    internal static int Left(NativeShadowBrokerLedger? ledger,int tier,long now)=>WeeklyLimit(tier) is {} limit?Math.Max(0,limit-Bought(ledger,tier,now)):int.MaxValue;
    internal static bool WithinLimit(NativeShadowBrokerLedger? ledger,string material,int units,long now)=>units<=Left(ledger,TierOf(material),now);
    /// <summary>A contract the commander can still take: a tier (weights by rarity) whose whole pack fits the week's limit, then a material of that tier weighted by its official count. Null when none fits.</summary>
    internal static (int Tier,string Material,int Quantity)? Pick(NativeShadowBrokerLedger? ledger,long now,Func<uint,uint> draw)
    {
        (int Tier,int Weight)[] open=TierWeights.Where(row=>Pack(row.Tier)<=Left(ledger,row.Tier,now)).ToArray();
        if(open.Length==0)return null;
        var pick=draw((uint)open.Sum(row=>row.Weight));var tier=open[^1].Tier;
        foreach(var row in open){if(pick<row.Weight){tier=row.Tier;break;}pick-=(uint)row.Weight;}
        var names=NativeMissionRewards.Materials.Where(row=>row.Tier==tier).ToArray();
        var which=draw((uint)names.Sum(row=>row.Count));var name=names[^1].Name;
        foreach(var row in names){if(which<row.Count){name=row.Name;break;}which-=(uint)row.Count;}
        return (tier,name,Pack(tier));
    }
    private static readonly (int Tier,int Weight)[] TierWeights=[(1,3),(2,3),(3,3),(4,2),(5,1)];
    internal static void Bought(AccountState account,string material,int units,long now)
    {
        if(WeeklyLimit(TierOf(material)) is null)return; // only the tiers with a limit are counted, so no other purchase can push a limited row out of the bound
        var ledger=account.NativeShadowBroker??=new();
        ledger.Purchases.RemoveAll(row=>!InWeek(row,now));
        ledger.Purchases.Add(new(){Unix=now,Tier=TierOf(material),Units=units});
        if(ledger.Purchases.Count>MaximumPurchases)ledger.Purchases.RemoveRange(0,ledger.Purchases.Count-MaximumPurchases);
    }
    /// <summary>The credits a price takes from this commander (<see cref="NativeProfileImport.Mission"/>, the turn-in's own call: the imported squadron perk raises it).</summary>
    internal static long Charge(AccountState account,long price)
    {
        try{return Math.Abs(NativeProfileImport.Mission(account,-price).Credited);}
        catch(OverflowException){return price;}
    }
}

/// <summary>The temporary ship identity's rules (NativeShadowBrokerIdentity.cs).</summary>
internal static partial class NativeShadowBroker{}

/// <summary>The commander's dealings with the shadow broker. Absent in older state files and until the first purchase.</summary>
public sealed class NativeShadowBrokerLedger
{
    /// <summary>Material hand-ins of the last week (the weekly limits).</summary>
    public List<NativeShadowPurchase> Purchases{get;set;}=[];
    /// <summary>The active ship identity (NativeShadowBroker); null when none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeShadowIdentity? Identity{get;set;}
    /// <summary>Identities bought so far (the next id).</summary>
    public ulong NextIdentity{get;set;}
    /// <summary>Played seconds before which no new identity can be bought (the cooldown after any ending).</summary>
    public long CooldownUntilPlayed{get;set;}
    /// <summary>How the last identity ended ("burn", "expiry" or "exposure"); null before the first ending.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LastEnding{get;set;}
    internal static bool Valid(NativeShadowBrokerLedger? ledger)=>ledger is null||ledger.Purchases is not null&&ledger.Purchases.Count<=NativeShadowBrokerPolicy.MaximumPurchases
        &&ledger.Purchases.All(row=>row is not null&&row.Tier is >=0 and <=5&&row.Units is >=0 and <=1000)
        &&ledger.Identity is null or {IsValid:true}&&ledger.LastEnding is null or {Length:<=16};
}
public sealed class NativeShadowPurchase
{
    public long Unix{get;set;}
    public int Tier{get;set;}
    public int Units{get;set;}
}
