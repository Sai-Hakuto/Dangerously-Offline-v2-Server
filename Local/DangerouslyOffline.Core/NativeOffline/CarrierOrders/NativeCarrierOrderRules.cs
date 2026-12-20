using System.Globalization;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The POLICY tables and formulas of the delivery orders (CARRIER-ORDERS.md sections 3-5): contractor classes and ships, the class mix and the
/// acceptance wait by premium, trip timing, prices and legality, and the deterministic draws. Pure functions; no state, no IO.
/// </summary>
internal static class NativeCarrierOrderRules
{
    // ---- limits and prices ----

    /// <summary>POLICY (owner): deliveries work only while the carrier is within this distance of a populated system.</summary>
    internal const double PopulatedLimitLy=50;
    /// <summary>POLICY: the average price is taken over the nearest <see cref="PriceMarkets"/> selling markets within <see cref="SearchRadiusLy"/>
    /// of the carrier, from at most <see cref="SearchSystems"/> populated systems (nearest first).</summary>
    internal const int PriceMarkets=5,SearchSystems=48;
    /// <summary>At most this many large economy shards are parsed for one vicinity (seconds and hundreds of MB each, under the commander's transaction); the systems of further
    /// large shards are left out of the scan unless their shard is already loaded.</summary>
    internal const int SearchLargeShards=2;
    internal const double SearchRadiusLy=100;
    internal const int MaximumPremium=100;
    /// <summary>The contraband categories (the Secure Warehouse's set, NativeCarrierNpcTrade): goods of these need the Secure Warehouse.</summary>
    internal static readonly string[] IllegalCategories=["Narcotics","Weapons","Slaves"];
    /// <summary>Categories never ordered (no market sells them).</summary>
    internal static readonly string[] ExcludedCategories=["NonMarketable","PowerPlay"];
    internal static bool IsIllegal(string category)=>IllegalCategories.Contains(category.Trim(),StringComparer.OrdinalIgnoreCase);

    /// <summary>avg x (100 + premium) / 100, integer, half up.</summary>
    internal static long UnitPrice(long average,int premium)=>(average*(100+premium)+50)/100;

    // ---- contractors ----

    /// <summary>A contractor ship (POLICY table: approximate typical trade builds, not checked against a source; CARRIER-ORDERS.md "Ships"): cargo per trip,
    /// laden jump range, landing pad.</summary>
    internal sealed record Ship(string Name,int Cargo,double RangeLy,string Pad);
    /// <summary>A contractor class: key (contract outlook class), ships, wing size range (1 = single ship).</summary>
    internal sealed record Class(string Key,Ship[] Ships,int MinShips=1,int MaxShips=1)
    {
        /// <summary>The class's display label in the language of the terminal request (from the key: the static table carries no text).</summary>
        internal string Label=>Key switch
        {
            "small"=>Tr("Малые","Small"),"medium"=>Tr("Средние","Medium"),"large"=>Tr("Большие","Large"),"wing"=>Tr("Звено больших","Wing of large"),_=>Key,
        };
        internal string ShipList=>MaxShips>1?MinShips+"-"+MaxShips+" x "+string.Join(", ",Ships.Select(ship=>ship.Name)):string.Join(", ",Ships.Select(ship=>ship.Name));
        /// <summary>The typical tonnes per trip (mean of the ships, times the mean wing size).</summary>
        internal int TypicalPerTrip=>(int)Math.Round(Ships.Average(ship=>ship.Cargo)*(MinShips+MaxShips)/2.0,MidpointRounding.AwayFromZero);
        internal double TypicalRange=>Ships.Min(ship=>ship.RangeLy);
        /// <summary>The ships of the class that can land at a seller (<paramref name="hasSource"/>: a seller serves that pad).</summary>
        internal Ship[] Landable(Func<string,bool> hasSource)=>Ships.Where(ship=>hasSource(ship.Pad)).ToArray();
    }
    private static readonly Ship CobraMkIII=new("Cobra Mk III",44,16,"S"),Type6=new("Type-6 Transporter",100,18,"M"),
        Python=new("Python",280,14,"M"),Type8=new("Type-8 Transporter",400,18,"M"),
        Type9=new("Type-9 Heavy",750,12,"L"),Cutter=new("Imperial Cutter",720,14,"L"),Panther=new("Panther Clipper Mk II",1000,10,"L");
    internal static readonly Class[] Classes=
    [
        new("small",[CobraMkIII,Type6]),
        new("medium",[Python,Type8]),
        new("large",[Type9,Cutter,Panther]),
        new("wing",[Type9,Cutter,Panther],2,4),
    ];
    internal static Class ClassOf(string key)=>Classes.FirstOrDefault(c=>c.Key==key)??Classes[0];

    /// <summary>
    /// The class weights by premium (POLICY, owner rule: up to ~20 % mostly small ships, higher premiums shift to medium, large and wings):
    /// small exp(-p/25), medium exp(-((p-40)/18)^2), large 1/(1+exp(-(p-50)/8)), wing 0.8/(1+exp(-(p-75)/8)), normalized over the classes
    /// with a ship that can land at a seller (<paramref name="hasSource"/>: a seller serves that pad; null = all).
    /// </summary>
    internal static double[] Mix(int premium,Func<string,bool>? hasSource=null)
    {
        double p=premium;
        double[] weights=[Math.Exp(-p/25),Math.Exp(-Math.Pow((p-40)/18,2)),1/(1+Math.Exp(-(p-50)/8)),0.8/(1+Math.Exp(-(p-75)/8))];
        for(var i=0;i<weights.Length;i++)if(hasSource is not null&&Classes[i].Landable(hasSource).Length==0)weights[i]=0;
        var sum=weights.Sum();
        return sum>0?weights.Select(w=>w/sum).ToArray():weights;
    }

    /// <summary>
    /// The mean wait until a contractor accepts, minutes (POLICY): 240 x exp(-p/15), x (1 + (10 - p)/2) below 10 % (at 0 % about a day: very low
    /// premiums may find nobody for a long time). The drawn wait adds <see cref="MinimumWaitSeconds"/>.
    /// </summary>
    internal static double FindMinutes(int premium)=>240*Math.Exp(-premium/15.0)*(premium<10?1+(10-premium)/2.0:1);
    internal const long MinimumWaitSeconds=120;

    // ---- trips ----

    /// <summary>
    /// POLICY timing of one leg (CARRIER-ORDERS.md "Trip time"): undock and clear the mass lock 60 s, each jump 55 s (charge, jump, fuel scoop),
    /// supercruise 150 s, approach and dock 90 s, cargo transfer 60 s.
    /// </summary>
    internal const long UndockSeconds=60,JumpSeconds=55,SupercruiseSeconds=150,DockSeconds=90,TransferSeconds=60;
    internal const long LegFixedSeconds=UndockSeconds+SupercruiseSeconds+DockSeconds+TransferSeconds;
    /// <summary>Jumps for <paramref name="distance"/> ly at <paramref name="range"/> ly a jump (0 in the same system).</summary>
    internal static int Jumps(double distance,double range)=>distance<=0.01?0:(int)Math.Ceiling(distance/range-1e-9);
    /// <summary>One leg between the seller and the carrier, seconds (laden there, the same jumps back: the owner's rule "laden range there and back").</summary>
    internal static long LegSeconds(double distance,double range)=>LegFixedSeconds+JumpSeconds*Jumps(distance,range);
    /// <summary>Delivery of <paramref name="tonnes"/> after the acceptance: the first laden leg, then a round trip (two legs) per further batch.</summary>
    internal static long DeliverySeconds(int tonnes,int perTrip,double distance,double range)
    {
        var trips=(tonnes+perTrip-1)/perTrip;
        var leg=LegSeconds(distance,range);
        return leg+(long)(trips-1)*2*leg;
    }

    // ---- draws ----

    /// <summary>The draw stream of (carrier, order number, attempt, purpose): the same inputs give the same contractor and wait.</summary>
    internal static CarrierSplitMix Stream(ulong carrier,long order,int attempt,int purpose)
        =>new(CarrierSplitMix.Mix(CarrierSplitMix.Mix(carrier^0x4F7264657273UL)^unchecked((ulong)order*0x9E3779B97F4A7C15UL)
            ^unchecked((ulong)attempt*0xC2B2AE3D27D4EB4FUL)^(ulong)purpose));
    /// <summary>Uniform in [0, 1) from 53 bits.</summary>
    internal static double Unit(ref CarrierSplitMix random)=>(random.Next()>>11)*(1.0/(1UL<<53));

    /// <summary>The drawn acceptance wait in seconds (exponential with the mean of <see cref="FindMinutes"/>, plus the minimum).</summary>
    internal static long Wait(ulong carrier,long order,int attempt,int premium)
    {
        var random=Stream(carrier,order,attempt,1);
        var u=Unit(ref random);
        var seconds=-Math.Log(1-u)*FindMinutes(premium)*60;
        return MinimumWaitSeconds+(long)Math.Min(seconds,365.0*86_400);
    }

    /// <summary>POLICY: invented NPC haulage companies.</summary>
    private static readonly string[] Companies=["Kestrel Haulage","Black Tide Logistics","Orion Freightworks","Lantern Bulk","Hollow Star Cargo","Meridian Carriers",
        "Iron Gull Transport","Velvet Drift Haulers","Northern Reach Supply","Copperline Freight","Saltmarsh Shipping","Quiet Comet Traders"];

    /// <summary>The contractor of (carrier, order, attempt): class by the premium mix over the classes a seller serves, a ship of it, a wing size, a company.</summary>
    internal static NativeCarrierOrderContractor Contractor(ulong carrier,long order,int attempt,int premium,Func<string,bool> hasSource)
    {
        var random=Stream(carrier,order,attempt,2);
        var mix=Mix(premium,hasSource);
        var u=Unit(ref random);
        var index=Array.FindIndex(mix,w=>w>0);
        double cumulative=0;
        for(var i=0;i<mix.Length;i++){if(mix[i]<=0)continue;cumulative+=mix[i];index=i;if(u<cumulative)break;}
        var chosen=Classes[Math.Max(0,index)];
        var landable=chosen.Landable(hasSource);
        if(landable.Length==0)landable=chosen.Ships;   // no seller fits any class: the class's ships as they are
        var ship=landable[random.Below(landable.Length)];
        var ships=(int)random.Range(chosen.MinShips,chosen.MaxShips);
        return new(){Name=Companies[random.Below(Companies.Length)],Class=chosen.Key,Ship=ship.Name,Ships=ships,PerTrip=ship.Cargo*ships,RangeLy=ship.RangeLy,
            Pad=ship.Pad};
    }

    /// <summary>Distance in ly between two coordinate triples.</summary>
    internal static double Distance(double[] a,double[] b)=>Math.Sqrt((a[0]-b[0])*(a[0]-b[0])+(a[1]-b[1])*(a[1]-b[1])+(a[2]-b[2])*(a[2]-b[2]));

    /// <summary>"FoodCartridges" -> "Food Cartridges" (a symbol spelled out when no display name is known).</summary>
    internal static string Spell(string symbol)
    {
        var text=new System.Text.StringBuilder(symbol.Length+4);
        for(var i=0;i<symbol.Length;i++)
        {
            if(i>0&&char.IsUpper(symbol[i])&&(char.IsLower(symbol[i-1])||i+1<symbol.Length&&char.IsLower(symbol[i+1])&&char.IsUpper(symbol[i-1])))text.Append(' ');
            text.Append(symbol[i]);
        }
        return text.ToString();
    }

    internal static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
