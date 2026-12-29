using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Shared helpers for station-service routes: query parsing, the server price
/// schedule, the captured-shape ship projection, JSON-to-XML conversion and the
/// single validated commit path. All mutations go through <see cref="Commit"/>,
/// which validates the complete candidate before touching the account, so a
/// thrown <see cref="NativeDataException"/> leaves the StateStore untouched.
/// </summary>
internal static class NativeStationModel
{
    /// <summary>Server price per ton of main or reserve fuel. Published by shipyard/prices.</summary>
    internal const long FuelCostPerTon=50;
    /// <summary>Accepted |client finalCredits - server result| in credits: max(2, 1% of the cost).</summary>
    internal static long Tolerance(long cost)=>Math.Max(2,cost/100);
    internal const uint FullHealth=1_000_000;
    /// <summary>
    /// A new or rebuilt ship: hull and shield intact (1e6), integrity and paintwork WEAR 0. Every captured ships/buy reply, rebuy and
    /// shipyard/prices of a new hull reads integrity 0 and paintwork 0 (costPerPartial 0); 1e6 there is full wear, priced as a complete
    /// integrity repair.
    /// </summary>
    internal static NativeShipHealth NewHealth=>new(FullHealth,FullHealth,true,0,0);
    internal const long MaximumCredits=9_000_000_000_000;

    // ---------- query parsing ----------
    internal static long Long(IReadOnlyDictionary<string,string> query,string field,long minimum=long.MinValue,long maximum=long.MaxValue)
    {
        var text=NativeProfileData.Field(query,field);
        return long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)&&value>=minimum&&value<=maximum
            ?value:throw new NativeDataException(400,"Invalid native field: "+field);
    }
    internal static ulong ULong(IReadOnlyDictionary<string,string> query,string field)
    {
        var text=NativeProfileData.Field(query,field);
        return ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is not(0 or ulong.MaxValue)
            ?value:throw new NativeDataException(400,"Invalid native identity: "+field);
    }
    internal static uint ShipId(IReadOnlyDictionary<string,string> query,string field)
    {
        var text=NativeProfileData.Field(query,field);
        return uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=uint.MaxValue
            ?value:throw new NativeDataException(400,"Invalid native vessel identity: "+field);
    }
    internal static bool Flag(IReadOnlyDictionary<string,string> query,string field,bool required=true)
    {
        if(!query.TryGetValue(field,out var text))return required?throw new NativeDataException(400,"Missing native field: "+field):false;
        return text switch{"1" or "true"=>true,"0" or "false"=>false,_=>throw new NativeDataException(400,"Invalid native flag: "+field)};
    }
    internal static float Quantity(IReadOnlyDictionary<string,string> query,string field)
    {
        // A required amount that can only be zero or more (fuel, tonnage); docs/contracts/core-data/Quantity.md.
        var given=NativeProfileData.Field(query,field);
        if(float.TryParse(given,NumberStyles.Float,CultureInfo.InvariantCulture,out var amount)&&float.IsFinite(amount)&&amount>=0)return amount;
        throw new NativeDataException(400,"Invalid native quantity: "+field);
    }

    // ---------- save access ----------
    internal static NativeCommanderSave Current(AccountState account)=>
        account.NativeSave?.ExportCurrent(account)??throw new NativeDataException(409,"Native vessel is not initialized.");
    internal static NativeShipSnapshot CurrentShip(NativeCommanderSave save)=>save.Snapshot.Vessels.Single(value=>value.Id==save.Snapshot.CurrentVesselId);
    /// <summary>The market the commander is docked at, when the current vessel records one.</summary>
    internal static ulong? DockedMarket(NativeCommanderSave save)=>CurrentShip(save).MarketLocation?.MarketId;
    /// <summary>A supplied marketId must match the docked market whenever the save records one.</summary>
    internal static void RequireDocked(NativeCommanderSave save,IReadOnlyDictionary<string,string> query)
    {
        if(!query.ContainsKey("marketId"))return;
        var market=ULong(query,"marketId");
        if(DockedMarket(save) is {} docked&&docked!=market)throw new NativeDataException(409,"The commander is not docked at that market.");
    }

    /// <summary>
    /// Validates a client absolute post-operation balance against the server result.
    /// Returns the server result; never a balance increase from a cost, never negative.
    /// </summary>
    internal static long Settle(long credits,long cost,long clientFinal)
    {
        if(cost<0)throw new NativeDataException(409,"Native cost cannot be negative.");
        var expected=credits-cost;
        if(expected<0)throw new NativeDataException(409,"Insufficient credits for this native operation.");
        RequireWithin(clientFinal,expected,cost);
        return expected;
    }
    /// <summary>Tolerance check in Int128 so extreme client values cannot overflow.</summary>
    internal static void RequireWithin(long clientFinal,long expected,long amount)
    {
        if(!Within(clientFinal,expected,amount))throw new NativeDataException(409,"Native balance differs from the server price.");
    }
    internal static bool Within(long clientFinal,long expected,long amount)=>Int128.Abs((Int128)clientFinal-expected)<=Tolerance(Math.Abs(amount));
    /// <summary>
    /// POLICY (repair and refuel): the client prices its own purchase from the published shipyard/prices document and sends the
    /// resulting balance; its exact formula is not pinned (no official partial-repair or partial-refuel sample). The client debit
    /// (credits - clientFinal) is accepted and charged exactly when minimumDebit &lt;= debit &lt;= maximumDebit, where maximumDebit is the
    /// server's full price for the selected parts (plus the client's 10-credit minimum and the settlement tolerance). A credit
    /// increase, a negative result or a debit outside the bounds is refused (409). Ours vs the client's debit is logged at info level
    /// for calibration. Returns the new balance (= clientFinal).
    /// </summary>
    internal static long SettleClientDebit(string operation,long credits,long cost,long clientFinal,long minimumDebit,long maximumDebit,
        IReadOnlyDictionary<string,string?>? detail=null)
    {
        if(cost<0)throw new NativeDataException(409,"Native cost cannot be negative.");
        var debit=(Int128)credits-clientFinal;
        var accepted=DebitAccepted(credits,clientFinal,minimumDebit,maximumDebit);
        var fields=new Dictionary<string,string?>
        {
            ["ours"]=cost.ToString(CultureInfo.InvariantCulture),["client"]=debit.ToString(CultureInfo.InvariantCulture),
            ["diff"]=(debit-cost).ToString(CultureInfo.InvariantCulture),["min"]=minimumDebit.ToString(CultureInfo.InvariantCulture),
            ["max"]=maximumDebit.ToString(CultureInfo.InvariantCulture),["accepted"]=accepted?"true":"false",
        };
        if(detail is not null)foreach(var (key,value) in detail)fields[key]=value;
        OfflineDiagnostics.Current?.Write(accepted?"info":"warning","business.station",operation+".settle",
            accepted?"Station purchase settled at the client debit.":"Station purchase refused: client debit outside the server bound.",fields);
        if(!accepted)throw new NativeDataException(409,debit<0?"Native station purchase cannot increase credits.":"Native balance differs from the server price.");
        return clientFinal;
    }
    /// <summary>The <see cref="SettleClientDebit"/> acceptance test, without settling or logging.</summary>
    internal static bool DebitAccepted(long credits,long clientFinal,long minimumDebit,long maximumDebit)
    {var debit=(Int128)credits-clientFinal;return clientFinal>=0&&debit>=0&&debit>=minimumDebit&&debit<=maximumDebit;}
    /// <summary>Upper bound for a client debit: the server price plus its settlement tolerance, at least the client's 10-credit minimum.</summary>
    internal static long DebitBound(long cost)=>Math.Max(RepairQuote.MinimumRepair,checked(cost+(cost>0?Tolerance(cost):0)));

    // 337337, Ogmar B 6: repair settled 10,156 Cr. The next request arrived 494 ms later
    // quoting 677 Cr correctly but computed its final balance from the balance before repair.
    // Reconcile only an exact quote against a short, contiguous history at this same dock.
    internal static long RestockFinal(AccountState account,NativeCommanderSave save,long price,long quote,long final,long now)
    {
        var balance=save.Snapshot.Credits;
        if(price<=0||price!=quote||final<0||price>balance||final<=balance-price
            ||!NativeContentBuild.LawAndDisorder(save)||DockedMarket(save) is not {} market||market==0
            ||account.NativeWallet is not {} wallet||wallet.LastBalance!=balance)return final;
        var before=balance;
        for(int i=0;i<2&&i<wallet.Rows.Count;i++)
        {
            var row=wallet.Rows[^(i+1)];
            if(row.Source is not ("station.repair" or "station.refuel")||row.Kind!=NativeWallet.Expense||row.Amount>=0
                ||row.BalanceAfter!=before||row.Place?.MarketId!=market||row.Place.SystemAddress!=save.Profile.CurrentSystem
                ||row.Utc>now||row.Utc<now-5||(Int128)before-row.Amount>long.MaxValue)break;
            before-=row.Amount;
            if(before-price==final)return balance-price;
        }
        return final;
    }

    // Observed 4.5 combined paint + integrity with full hull: a single extra credit above
    // the usual minimum. Preserve the existing bounds on zero cost and individual repairs.
    internal static long RepairDebitBound(bool currentBuild,bool combinedWear,long cost)
        =>currentBuild&&combinedWear&&cost is >0 and <RepairQuote.MinimumRepair
            ?Math.Max(DebitBound(cost),RepairQuote.MinimumRepair+1):DebitBound(cost);
    /// <summary>Bound of a requested reserve tank in tons (ship/refuel): the largest captured reserve tank is 1.14 t.</summary>
    internal const float MaximumReserveTons=1.5f;
    /// <summary>Docked-only services: the current vessel must record a market equal to the supplied one.</summary>
    internal static ulong RequireDockedAt(NativeCommanderSave save,ulong? market)
    {
        var docked=DockedMarket(save)??throw new NativeDataException(409,"The commander is not docked at a market.");
        if(market is {} value&&value!=docked)throw new NativeDataException(409,"The commander is not docked at that market.");
        return docked;
    }

    /// <summary>
    /// Services the commander uses in person (the shipyard counter, Vista Genomics, Universal Cartographics, the contacts): the commander must be at the
    /// market, on foot there (<see cref="NativeTaxiServices.CommanderMarket"/>) or aboard the ship docked there. After a taxi ride the current ship is
    /// docked elsewhere, so <see cref="RequireDockedAt"/> would refuse the commander at the counter (live 2026-12-23, shipyard/bundles/redeem).
    /// </summary>
    internal static ulong RequireCommanderAt(NativeCommanderSave save,ulong? market)
    {
        var here=NativeTaxiServices.CommanderMarket(save)??throw new NativeDataException(409,"The commander is not docked at a market.");
        if(market is {} value&&value!=here)throw new NativeDataException(409,"The commander is not at that market.");
        return here;
    }
    /// <summary>The read form of <see cref="RequireCommanderAt"/>: a supplied marketId must match the commander's market whenever the save records one.</summary>
    internal static void RequireCommander(NativeCommanderSave save,IReadOnlyDictionary<string,string> query)
    {
        if(!query.ContainsKey("marketId"))return;
        var market=ULong(query,"marketId");
        if(NativeTaxiServices.CommanderMarket(save) is {} here&&here!=market)throw new NativeDataException(409,"The commander is not at that market.");
    }

    /// <summary>
    /// Cargo capacity derivable from fitted cargo racks: Int_CargoRack_SizeN holds 2^N tons (the corrosion-resistant variant is counted the
    /// same); Int_LargeCargoRack_SizeN holds 1.5 × 2^N (journal Loadout CargoCapacity: one large size-6 rack = 96, plus a size-5 rack = 128).
    /// Ships without a recognised rack have 0. A module clone rack (mod manager module.clone) holds the explicit capacity of the price list's
    /// moduleCargoCapacity (<see cref="NativeModuleRules.Current"/>) instead of its donor's name rule; every caller sees the same table.
    /// </summary>
    internal static long CargoCapacity(NativeShipSnapshot ship)=>CargoCapacity(ship,NativeModuleRules.Current);
    internal static long CargoCapacity(NativeShipSnapshot ship,NativeModuleRules rules)=>ship.Modules.Select(slot=>slot.Module).OfType<NativeModuleSnapshot>()
        .Where(module=>module.Name.Contains("cargorack",StringComparison.OrdinalIgnoreCase)||rules.Capacity(module.Name) is not null)
        .Select(module=>(Module:module,Explicit:rules.Capacity(module.Name),Large:module.Name.Contains("largecargorack",StringComparison.OrdinalIgnoreCase),
            Match:System.Text.RegularExpressions.Regex.Match(module.Name,"_size([0-9])",System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
        .Where(rack=>rack.Explicit is not null||rack.Match.Success)
        .Sum(rack=>{var tons=rack.Explicit??1L<<int.Parse(rack.Match.Groups[1].Value,CultureInfo.InvariantCulture);tons=rack.Explicit is null&&rack.Large?tons*3/2:tons;
            return WithCapacityModifier(tons,rack.Module.Engineering);});
    internal const string CargoCapacityModifier="mod_cargorack_capacity";
    /// <summary>A custom blueprint's capacity modifier (docs/CUSTOM-ENGINEERING.md; on no official module), applied per rack and rounded down.
    /// EVIDENCE (client CustomiseCargoCapacity, 2136EE0): floor(max(0, 1 + value) x tons).</summary>
    private static long WithCapacityModifier(long tons,NativeModuleEngineering? engineering)
    {
        var modifier=engineering?.Modifiers.FirstOrDefault(value=>value.Type==1&&value.Name==CargoCapacityModifier);
        return modifier is null?tons:Math.Max(0,(long)Math.Floor(tons*(1+modifier.Value)));
    }
    /// <summary>Merges stacks with identical commodity and provenance metadata; stolen and clean units never share a stack.</summary>
    internal static NativeCargoSnapshot[] MergeCargo(IEnumerable<NativeCargoSnapshot> rows)=>rows
        .GroupBy(row=>(row.Commodity,row.Owner,row.Mission,row.PowerplayOrigin,row.Marked,row.Origin,row.OriginSystem,NativeCargoDocuments.IsStolen(row)))
        .Select(group=>group.First() with{Quantity=checked((uint)group.Sum(row=>(long)row.Quantity)),TotalValue=checked(group.Sum(row=>row.TotalValue))})
        .ToArray();

    /// <summary>Validates the full candidate, rebuilds the editable inventory and only then assigns.</summary>
    internal static void Commit(AccountState account,NativeCommanderSave save)
    {
        var (validated,inventory)=Validate(account,save);
        account.NativeSave=validated;account.Commander=inventory;
        // Every ride state change (embark, set-down, death, escape, reset to orbit, login) passes here: the ground zone's recorded start waits
        // while the commander rides a boarded dropship (LocalScenarioAuthority.DeployHold, GROUND-CONFLICT-ZONES.md "Settlement height").
        NativeScenarioFeeds.Shared.PublishDropship(account.NativeUserId,NativeScenarioFeeds.Aboard(validated));
    }
    /// <summary>The checks of <see cref="Commit"/> without assigning: the reconciled candidate and its inventory, or the refusal.</summary>
    internal static (NativeCommanderSave Save,CommanderState Inventory) Validate(AccountState account,NativeCommanderSave save)
    {
        if(save.Snapshot.Credits is <0 or >MaximumCredits)throw new NativeDataException(409,"Native credits are outside the private bound.");
        if(account.Commander.Revision is long.MaxValue)throw new NativeDataException(409,"Native inventory revision exhausted.");
        // Every committed mutation keeps the host-owned launch-bay tree and the fuel capacity in step with the fitted modules.
        save=NativeFuelTanks.Fit(NativeLaunchbay.Reconcile(save));
        var nextRevision=checked(account.Commander.Revision+1);var inventory=save.CreateInventory(account,nextRevision);
        save.ValidateCurrent(new AccountState{NativeUserId=account.NativeUserId,NativeSave=save,Commander=inventory});
        return (save,inventory);
    }
    internal static NativeCommanderSave WithShip(NativeCommanderSave save,NativeShipSnapshot ship,long credits)=>save with
        {Snapshot=save.Snapshot with{Credits=credits,Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?ship:value).ToArray()}};

    // ---------- price schedule ----------
    internal static long Ceiling(decimal value)=>value<=0?0:checked((long)decimal.Ceiling(value));
    /// <summary>
    /// Main and reserve increases are each rounded up to whole credits, then summed (decreases
    /// are free). Captured official refuels (testing_tools/living-world/backend/REFUEL-PRICE.md)
    /// match this exactly except a reserve-only top-up charged 2 credits more, within Tolerance.
    /// </summary>
    internal static long FuelCost(NativeShipFuel fuel,float level,float reserve)=>
        checked(Ceiling((decimal)Math.Max(0,level-fuel.Level)*FuelCostPerTon)+Ceiling((decimal)Math.Max(0,reserve-fuel.ReserveLevel)*FuelCostPerTon));
    internal static IEnumerable<NativeSlotSnapshot> AllSlots(NativeShipSnapshot ship)=>ship.FixedModules.Concat(ship.Modules);
    /// <summary>
    /// Captured: costPerPartialUnit = ceil(costPerUnitMass × (fuelCapacity + reserveCapacity) / 10), the price of 10% of both tanks
    /// (43, 83, 84, 163, 164, 165, 326, 646 across 40 official replies). The reserve capacity is the published one (the recorded reserve).
    /// </summary>
    internal static long FuelPartialUnitCost(NativeShipFuel fuel)=>Ceiling(FuelCostPerTon*((decimal)fuel.Capacity+(decimal)fuel.ReserveLevel)/10m);
    internal static JsonObject FuelPrices(NativeShipSnapshot ship)
    {
        // The save has no reserve tank capacity; the recorded reserve level is the only reserve value and is reported unchanged
        // as both fields. Captured levels are floats (fuelLevel 127.921738), the capacity a whole number.
        var cost=FuelCost(ship.Fuel,ship.Fuel.Capacity,ship.Fuel.ReserveLevel);
        return new JsonObject{["fuelLevel"]=ship.Fuel.Level,["fuelCapacity"]=Whole(ship.Fuel.Capacity),
            ["reserveLevel"]=ship.Fuel.ReserveLevel,["reserveCapacity"]=ship.Fuel.ReserveLevel,
            ["costPerUnitMass"]=FuelCostPerTon,["costPerPartialUnit"]=FuelPartialUnitCost(ship.Fuel),["costToRefuel"]=cost};
    }
    /// <summary>
    /// The fuel section with the reserve in TONS (as the client and the official server publish it), for the ship/refuel reply:
    /// captured replies echo the requested level and reserve (reserveLevel == reserveCapacity == the requested reserve) with costToRefuel 0.
    /// </summary>
    internal static JsonObject FuelPrices(float capacity,float level,float reserveTons,float reserveCapacityTons)
    {
        var tanks=new NativeShipFuel(capacity,level,reserveTons);
        return new JsonObject{["fuelLevel"]=level,["fuelCapacity"]=Whole(capacity),
            ["reserveLevel"]=reserveTons,["reserveCapacity"]=reserveCapacityTons,["costPerUnitMass"]=FuelCostPerTon,
            ["costPerPartialUnit"]=Ceiling(FuelCostPerTon*((decimal)capacity+(decimal)reserveCapacityTons)/10m),
            ["costToRefuel"]=FuelCost(tanks,capacity,reserveCapacityTons)};
    }
    /// <summary>
    /// Repair price rules fitted to the official shipyard/prices captures (about 40 replies, 9 hull types; every value reproduced):
    /// <list type="bullet">
    /// <item>module costPerPartial = ceil(list cost / 1000), list cost = the save's default.cost when recorded, otherwise the reference
    /// price / 0.975 (reference prices are shipyard prices; every captured costPerPartial equals ceil(reference / 975)).</item>
    /// <item>module or hull costToRepair = 0 when intact, else max(10, ceil(costPerPartial × damage / 100000)) (damage in millionths);
    /// POLICY: a module without any recorded basis is not priced 0 (see <see cref="RepairQuote.ModulePartial"/>), so a damaged
    /// part is never advertised as a free repair.</item>
    /// <item>hull costPerPartial = ceil(reference ship basevalue / 9750) + 100; shipIntegrityCosts costPerPartial = ceil(basevalue / 975),
    /// published as 0 while wear is 0.</item>
    /// <item>integrity and paint costToRepair = ceil(costPerPartial × ceil(wear / 100) / 1000); paint costPerPartial is 10.</item>
    /// <item>costToRepair (repairAll) = hull + every module; integrity and paint are separate purchases.</item>
    /// </list>
    /// The save's health.integrity and health.paintwork are WEAR (0 = new). Without a reference price the module/hull basis falls back to
    /// the recorded purchase value (POLICY: the live saves record value 0 for most fitted modules, so the reference list is preferred).
    /// </summary>
    internal sealed record RepairQuote(NativeShipSnapshot Ship,NativeReferencePrices? Prices)
    {
        internal const long MinimumRepair=10;
        internal const decimal ListFactor=0.975m;
        private ReferenceShip? Reference=>Prices?.Ship(Ship.Name);
        /// <summary>
        /// EVIDENCE (full-20261026-192450 #137098): the official document prices the cockpit like any module, from its list cost
        /// (AnacondaMkII_Cockpit default.cost 1,934,794 -> costPerPartial 1935). The reference list files cockpits and hatches as
        /// category shipdefault with cost 0, and imported saves record value 0 and no default for them, so locally they had no basis.
        /// POLICY (live 334925, Corsair cockpit 991044 published at costPerPartial 0): a damaged module priced 0 stayed "repairable"
        /// in the client, repairAll settled at 0 and the next savegame upload wrote the damage back. A module with no recorded basis
        /// therefore never publishes costPerPartial 0: a fixed-slot module takes the one captured cockpit share of the hull value
        /// (<see cref="FixedModuleShare"/> x reference basevalue, else the recorded hull value), any other module 1, so a damaged
        /// part always costs at least the 10-credit minimum.
        /// </summary>
        internal long ModulePartial(NativeModuleSnapshot module)
        {
            if(module.Default is {Cost:>0} listed&&listed.Id==module.Id)return Ceiling(listed.Cost/1000m);
            if(Prices is not null&&Prices.Modules.TryGetValue(module.Id,out var reference)&&reference.Cost>0)return Ceiling(reference.Cost/ListFactor/1000m);
            if(module.Value>0)return Ceiling(module.Value/1000m);
            var fixedSlot=Ship.FixedModules.Any(slot=>slot.Module is {} held&&held.Id==module.Id&&held.Name==module.Name);
            return Math.Max(1,fixedSlot?Ceiling(HullBase*FixedModuleShare/1000m):0);
        }
        /// <summary>The hull value basis: the reference ship basevalue when known, else the recorded hull value.</summary>
        private decimal HullBase=>Reference is {BaseValue:>0} hull?hull.BaseValue:Ship.Value.Hull;
        /// <summary>POLICY (one official sample): AnacondaMkII cockpit list cost 1,934,794 / reference basevalue 375,334,879.</summary>
        internal const decimal FixedModuleShare=1_934_794m/375_334_879m;
        internal static long DamageCost(long partial,uint health)=>health>=FullHealth||partial==0?0:
            Math.Max(MinimumRepair,Ceiling(partial*(decimal)(FullHealth-health)/100_000m));
        internal long ModuleRepair(NativeModuleSnapshot module)=>DamageCost(ModulePartial(module),module.HealthMillion);
        internal long ModuleTotal=>AllSlots(Ship).Where(slot=>slot.Module is not null).Sum(slot=>ModuleRepair(slot.Module!));
        // POLICY: as modules, a hull without any value basis is not published at 0 (a damaged hull then costs the 10-credit minimum).
        internal long HullPartial=>Reference is {BaseValue:>0} hull?HullPartialOf(hull.BaseValue):Math.Max(1,Ceiling(Ship.Value.Hull/1000m));
        /// <summary>The hull costPerPartial of a reference ship base value: ceil(basevalue / 9750) + 100 (shared with the carrier visitor economy).</summary>
        internal static long HullPartialOf(long baseValue)=>checked(Ceiling(baseValue/ListFactor/10_000m)+100);
        internal long HullRepair(uint target=FullHealth)=>Ship.Health.HullMillion>=target||HullPartial==0?0:
            Math.Max(MinimumRepair,Ceiling(HullPartial*(decimal)(Math.Min(target,FullHealth)-Ship.Health.HullMillion)/100_000m));
        internal long IntegrityPartial=>Ship.Health.IntegrityMillion==0?0:
            Reference is {BaseValue:>0} hull?Ceiling(hull.BaseValue/ListFactor/1000m):checked(HullPartial*10);
        internal static long WearCost(long partial,uint wear)=>Ceiling(partial*(decimal)Math.Ceiling(Math.Min(wear,FullHealth)/100m)/1000m);
        internal long IntegrityRepair=>WearCost(IntegrityPartial,Ship.Health.IntegrityMillion);
        internal long PaintRepair=>WearCost(PaintCostPerPartial,Ship.Health.PaintworkMillion);
        internal long RepairAll=>checked(HullRepair()+ModuleTotal);
    }
    internal const long PaintCostPerPartial=10;
    internal static JsonObject RepairPrices(NativeShipSnapshot ship,NativeReferencePrices? prices)
    {
        var quote=new RepairQuote(ship,prices);
        var modules=new JsonObject();
        foreach(var slot in AllSlots(ship))
            if(slot.Module is {} module)
                modules[slot.Name]=new JsonObject{["health"]=module.HealthMillion,["maxHealth"]=FullHealth,
                    ["costPerPartial"]=quote.ModulePartial(module),["costToRepair"]=quote.ModuleRepair(module),["name"]=module.Name};
        return new JsonObject
        {
            ["moduleCosts"]=modules,
            ["hullCosts"]=new JsonObject{["health"]=ship.Health.HullMillion,["maxHealth"]=FullHealth,
                ["costPerPartial"]=quote.HullPartial,["costToRepair"]=quote.HullRepair()},
            ["paintjobCosts"]=new JsonObject{["wear"]=Math.Min(ship.Health.PaintworkMillion,FullHealth),["maxWear"]=FullHealth,
                ["costPerPartial"]=PaintCostPerPartial,["costToRepair"]=quote.PaintRepair},
            ["shipIntegrityCosts"]=new JsonObject{["wear"]=Math.Min(ship.Health.IntegrityMillion,FullHealth),["maxWear"]=FullHealth,
                ["costPerPartial"]=quote.IntegrityPartial,["costToRepair"]=quote.IntegrityRepair},
            ["costToRepair"]=quote.RepairAll
        };
    }
    /// <summary>
    /// The rearm basis of one fitted module: its maximum load and price per round from the module catalogue (EDO_MODULE_CATALOGUE).
    /// Null (the module is reported full and rearms free) without a catalogue entry carrying both, for an official module whose engineering
    /// modifies its ammunition (kept as before; docs/CUSTOM-ENGINEERING.md has the now-known formula), and for a recorded load above the maximum.
    /// A custom pack blueprint and Merc Gear get the maxima the client computes (<see cref="NativeEngineeringPack.EngineeredAmmo"/>): the client reads only
    /// costPerRound from the quote (1E332C0) and sends its own levels, so the server must agree or the rearm is refused.
    /// </summary>
    /// <remarks>Price: a <see cref="RearmPriceCorrections"/> entry, else the catalogue costPerRound, else the family fallback. A module whose
    /// catalogue maximum is unverified (<see cref="UnverifiedMaximum"/>) is client-authoritative: Verified is false, the maximum is the held
    /// load once it holds any round (so an accepted refill always quotes full) and the catalogue maximum only while empty.</remarks>
    internal static (NativeModuleAmmo Maximum,long CostPerRound,bool Verified)? RearmBasis(NativeModuleSnapshot module,NativeModuleCatalogue? catalogue)
    {
        if(module.Ammo is not {} load||AmmoEntry(catalogue,module.Id,module.Name) is not {Ammo:{} maximum} entry
            ||(CorrectedCostPerRound(entry.Symbol)??entry.CostPerRound??FallbackCostPerRound(entry.Symbol)) is not {} perRound)return null;
        if(UnverifiedMaximum(entry.Symbol)&&!AmmoEngineered(module))
            return ((long)load.Clip+load.Hopper>0?load:maximum,perRound,false);
        if(AmmoEngineered(module))
        {
            if(NativeEngineeringPack.EngineeredAmmo(maximum,module.Engineering!) is not {} engineered)return null;
            maximum=engineered;
        }
        return load.Clip<=maximum.Clip&&load.Hopper<=maximum.Hopper?(maximum,perRound,true):null;
    }
    /// <summary>
    /// Per-symbol rearm price corrections: these win over the catalogue, for a catalogue price a capture contradicts.
    /// </summary>
    private static readonly Dictionary<string,long> RearmPriceCorrections=new(StringComparer.OrdinalIgnoreCase)
    {
        // Pacifier frag-cannon: the catalogue's 17 is EDDiscovery's fragment cannon price, which the captured Hpt_Slugshot_Gimbal_Small and
        // Hpt_Slugshot_Gimbal_Large quotes (9 per round) rejected for every other Hpt_Slugshot_* (FallbackRearmPrices). POLICY: same family price.
        ["Hpt_Slugshot_Fixed_Large_Range"]=9,
    };
    internal static long? CorrectedCostPerRound(string symbol)=>RearmPriceCorrections.TryGetValue(symbol,out var price)?price:null;
    /// <summary>
    /// Families whose catalogue maximum no captured quote or client resource confirms. Mining Volley Repeater: max unverified, 1,1 comes
    /// from coriolis alone, and the client library (334925) holds only its name, model and localisation, no clip or hopper.
    /// </summary>
    internal static bool UnverifiedMaximum(string symbol)=>symbol.StartsWith("Hpt_MiningToolV2_",StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// Per-round rearm prices for ammunition families whose catalogue entry has a maximum load but no price (no public source lists one,
    /// or a capture discredited the public value). The client reads only costPerRound from the quote and checks the load against its own
    /// maxima, so without a price it showed a 0-credit restock that refilled nothing and never cleared (live 334925, TEST 2026-11-23:
    /// five presses on Hpt_Mining_SeismChrgWarhd_Fixed_Medium, restock.unpriced reason no-entry, target 1,72, refilled nothing).
    /// A catalogue price always wins; this applies only where it is null. Matched by symbol prefix, case-insensitive.
    /// </summary>
    private static readonly (string Prefix,long CostPerRound)[] FallbackRearmPrices=
    [
        // CAPTURED: Hpt_Slugshot_Gimbal_Small and Hpt_Slugshot_Gimbal_Large quote 9 per round (EDDiscovery's 17 was rejected by that capture).
        ("Hpt_Slugshot_",9),
        // CAPTURED on Int_ShieldCellBank_Size4_Class5 (400 per cell; the public 300 was rejected by that capture). POLICY: every size and class.
        ("Int_ShieldCellBank_",400),
        // POLICY (no source prices these): core-mining charges and missiles, priced well below combat missiles (500).
        ("Hpt_Mining_SeismChrgWarhd_",15),
        ("Hpt_Mining_SubSurfDispMisle_",15),
        ("Hpt_Human_Extraction_",15),   // Sub-Surface Extraction Missile
        ("Hpt_MiningToolV2_",15),       // Mining Volley Repeater (max unverified: UnverifiedMaximum)
        // POLICY: the plasma shock family price (catalogue 9 per round on every Hpt_PlasmaShockCannon_*).
        ("Hpt_MkIIPlasmaShockAutocannon_",9),
    ];
    internal static long? FallbackCostPerRound(string symbol)
    {
        foreach(var (prefix,price) in FallbackRearmPrices)
            if(symbol.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return price;
        return null;
    }
    internal static bool AmmoEngineered(NativeModuleSnapshot module)=>AmmoEngineered(module.Engineering);
    private static bool AmmoEngineered(NativeModuleEngineering? engineering)=>engineering?.Modifiers.Any(modifier=>
        modifier.Name.Contains("ammo",StringComparison.OrdinalIgnoreCase)||modifier.Name.Contains("clip",StringComparison.OrdinalIgnoreCase))==true;
    /// <summary>PROVEN on six captured restocks: costToRearm = ((maxClip − clip) + (maxHopper − hopper)) × costPerRound.</summary>
    internal static long RearmCost(NativeModuleAmmo load,NativeModuleAmmo maximum,long perRound)=>
        checked(((long)maximum.Clip-load.Clip+((long)maximum.Hopper-load.Hopper))*perRound);
    /// <summary>
    /// Captured shape: moduleCosts per slot holding ammunition {name, roundsInClip, roundsInHopper, maxRoundsInClip, maxRoundsInHopper,
    /// costPerRound, costToRearm} and a total costToRearm. Maxima and price come from the module catalogue (<see cref="RearmBasis"/>);
    /// a module without a basis reports its recorded load as full at no cost, the same rule PUT shipyard/restock applies.
    /// </summary>
    internal static JsonObject AmmunitionPrices(NativeShipSnapshot ship,NativeModuleCatalogue? catalogue=null)
    {
        var modules=new JsonObject();long total=0;
        foreach(var slot in AllSlots(ship))
            if(slot.Module is {Ammo:{} ammo} module)
            {
                var basis=RearmBasis(module,catalogue);
                var maximum=basis?.Maximum??ammo;var perRound=basis?.CostPerRound??0;var cost=RearmCost(ammo,maximum,perRound);
                total=checked(total+cost);
                modules[slot.Name]=new JsonObject{["name"]=module.Name,["roundsInClip"]=ammo.Clip,["roundsInHopper"]=ammo.Hopper,["maxRoundsInClip"]=maximum.Clip,
                    ["maxRoundsInHopper"]=maximum.Hopper,["costPerRound"]=perRound,["costToRearm"]=cost};
            }
        return new JsonObject{["moduleCosts"]=modules,["costToRearm"]=total};
    }
    /// <summary>
    /// The 4.5 FSD Destabiliser mine launchers, which the module catalogue does not have. PROVEN (client 337337 weapon assets, read with the rule that gives the catalogue
    /// load of 117 of 120 other weapons): clip 1, reserve 1, 2 and 4. POLICY: 209 per round, the price of the ordinary mines; the client does not hold it and no
    /// recording shows one being rearmed.
    /// </summary>
    private static readonly CatalogueModule[] DestabiliserMines=
    [
        new(129051858,"Hpt_FSDDestabiliserMineLauncher_Fixed_Small",1,null,"hardpoint",null,null,new(1,1),209,null),
        new(129051857,"Hpt_FSDDestabiliserMineLauncher_Fixed_Medium",2,null,"hardpoint",null,null,new(1,2),209,null),
        new(129051859,"Hpt_FSDDestabiliserMineLauncher_Fixed_Large",3,null,"hardpoint",null,null,new(1,4),209,null),
    ];
    /// <summary>The base load and price per round of a module: the catalogue (<see cref="NativeModuleCatalogue.Ammunition"/>), else the mine launchers above.</summary>
    internal static CatalogueModule? AmmoEntry(NativeModuleCatalogue? catalogue,uint id,string name)=>catalogue?.Ammunition(id,name)
        ??Array.Find(DestabiliserMines,module=>module.Id==id&&string.Equals(module.Symbol,name,StringComparison.OrdinalIgnoreCase));
    /// <summary>A full load for a newly bought, granted or retrieved module: the base load with the ammunition modifiers of its engineering; null when the module has
    /// no known load or this server cannot compute the engineered one.</summary>
    internal static NativeModuleAmmo? FullAmmo(NativeModuleCatalogue? catalogue,uint id,string name,NativeModuleEngineering? engineering=null)=>
        AmmoEntry(catalogue,id,name)?.Ammo is not {} maximum?null:AmmoEngineered(engineering)?NativeEngineeringPack.EngineeredAmmo(maximum,engineering!):maximum;
    private static long Whole(float value)=>(long)Math.Round(value,MidpointRounding.AwayFromZero);

    // ---------- captured-shape ship projection ----------
    internal static ulong ShipValue(NativeShipSnapshot ship)=>checked(ship.Value.Hull+ship.Value.Modules);
    /// <summary>Captured sale rule: floor(90% of hull+modules); 1 sale credit delta and 3 saleValue fields agree, no full-refund window seen.</summary>
    internal static ulong SaleValue(NativeShipSnapshot ship)=>(ulong)decimal.Floor(ShipValue(ship)*0.9m);
    /// <summary>
    /// The ship's selected weapon group: the last accepted upload's firegroupSelected (kept with the upload extras, as the savegame GET serves it),
    /// clamped to its groups; 0 when never uploaded (older saves) or unset ("Invalid"). EVIDENCE: the official GET keeps it per ship
    /// (full-20261213-132738 body 000000130: a stored Mandalay with firegroupSelected 2).
    /// </summary>
    internal static uint SelectedGroup(NativeCommanderSave save,NativeShipSnapshot ship)=>
        save.UploadState?.VesselExtras.TryGetValue(ship.Id,out var extra)==true&&extra.ValueKind==JsonValueKind.Object&&extra.TryGetProperty("firegroupSelected",out var value)
            ?NativeLaunchbay.SelectedGroup(JsonValue.Create(value),ship.Firegroups.Count)??0:0;
    /// <param name="compactBay">vehicle/dock form: launchbay vehicles as {slot, commander_id} only.</param>
    internal static JsonObject Ship(NativeCommanderSave save,NativeShipSnapshot ship,bool compactBay=false)
    {
        var cargo=ship.Cargo.Sum(value=>Math.Max(0,value.TotalValue));
        var firegroups=new JsonObject();
        foreach(var group in ship.Firegroups)
            firegroups[group.Index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["primary"]=Indices(group.Primary),["secondary"]=Indices(group.Secondary)};
        var capacitors=new JsonObject();
        foreach(var capacitor in ship.Capacitors)
            capacitors[capacitor.Index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["energy"]=capacitor.EnergyMillion is {} energy?JsonValue.Create(energy):null,["pips"]=capacitor.Pips};
        return new JsonObject
        {
            ["id"]=ship.Id,["owner"]=save.Snapshot.CommanderNativeId,["type"]="ship",["name"]=ship.Name,["alive"]=ship.Alive,
            ["legalStates"]=new JsonArray(),["isHot"]=false,["isImpounded"]=save.Impounds.ContainsKey(ship.Id),["free"]=false,["cockpitBreached"]=ship.CockpitBreached,
            ["oxygenRemaining"]=ship.OxygenRemainingMilliseconds,["radarRangeSelection"]=ship.RadarRangeSelection,["weaponMode"]=ship.WeaponMode,
            ["fingerprint"]=0,["firegroupSelected"]=SelectedGroup(save,ship),
            ["health"]=new JsonObject{["hull"]=ship.Health.HullMillion,["shield"]=ship.Health.ShieldMillion,["shieldup"]=ship.Health.ShieldUp,
                ["integrity"]=ship.Health.IntegrityMillion,["paintwork"]=ship.Health.PaintworkMillion,["caustic"]=0,["scorch"]=0},
            ["fuel"]=new JsonObject{["main"]=new JsonObject{["capacity"]=Whole(ship.Fuel.Capacity),["level"]=Whole(ship.Fuel.Level)},
                ["reserve"]=new JsonObject{["capacity"]=ship.Fuel.ReserveLevel,["level"]=ship.Fuel.ReserveLevel},
                ["superchargedFSD"]=0,["lvl"]=Whole(ship.Fuel.Level),["capacity"]=Whole(ship.Fuel.Capacity)},
            ["firegroups"]=firegroups,["capacitors"]=capacitors,
            ["value"]=new JsonObject{["hull"]=ship.Value.Hull,["modules"]=ship.Value.Modules,["cargo"]=cargo,
                ["total"]=checked((long)ShipValue(ship)+cargo),["unloaned"]=ship.Value.Unloaned},
            ["saleValue"]=SaleValue(ship),["excess"]=ship.Excess,
            ["modules"]=Slots(ship.Modules),["fixedModules"]=Slots(ship.FixedModules),
            ["launchbay"]=NativeLaunchbay.Tree(save,ship.Id,compactBay)
        };
    }
    /// <summary>
    /// The full ship member of PUT shipyard/restock, in the official key order (every captured reply: full-20261025-191738,
    /// full-20261025-215931, full-20261026-222937, full-20261027-004142, full-20261027-024126): the <see cref="Ship"/> members, then
    /// location, lastLocation, reserve {lvl 1}, vanity, purchaseDate, impoundReleaseFee 0, cargo, cargoLastModified, refinery (a ship with a
    /// refinery fitted only, <see cref="NativeRefinery.Member"/>; full-20261119-231024), passengers {},
    /// volatileSpawn {isVolatile false}, lastMarketId, lastSystemAddress, launchbay. bundle/bundleSKU (bundle-bought hulls only) are
    /// omitted, as in full-20261026-222937. The live client left its rearm view unchanged on the compact projection.
    /// POLICY: the save records no purchase date or cargo timestamp; purchaseDate is a fixed placeholder and cargoLastModified the reply time.
    /// </summary>
    /// <param name="mining">The account's mining ledger: the refinery bins served (null = empty bins).</param>
    /// <param name="compactBay">launchbay vehicles as {slot, commander_id} only, the form of every captured shipyard/ships/list ship.</param>
    internal static JsonObject FullShip(NativeCommanderSave save,NativeShipSnapshot ship,NativeMiningLedger? mining,bool compactBay=false)
    {
        const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
        var compact=Ship(save,ship,compactBay);var output=new JsonObject();
        foreach(var key in compact.Select(pair=>pair.Key).Where(key=>key!="launchbay").ToArray())
        {var value=compact[key];compact.Remove(key);output[key]=value;}
        output["location"]=NativeCombatServices.Location(save,ship.Location,ship.MarketLocation,true);
        output["lastLocation"]=NativeCombatServices.Location(save,ship.LastLocation??ship.Location,ship.LastMarketLocation??ship.MarketLocation,false);
        output["reserve"]=new JsonObject{["lvl"]=1};
        output["vanity"]=NativeLiveryServices.Vanity(save.ShipLabels.GetValueOrDefault(ship.Id));
        output["purchaseDate"]=PlaceholderPurchaseDate;output["impoundReleaseFee"]=save.Impounds.GetValueOrDefault(ship.Id);
        var cargo=new JsonArray();
        foreach(var row in ship.Cargo)cargo.Add(NativeCargoDocuments.Node(row));
        output["cargo"]=cargo;
        output["cargoLastModified"]=new JsonObject{["sec"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["ms"]=0};
        if(NativeRefinery.Member(mining,ship) is {} refinery)output["refinery"]=refinery;
        output["passengers"]=new JsonObject();output["volatileSpawn"]=new JsonObject{["isVolatile"]=false};
        output["lastMarketId"]=ship.LastMarketLocation?.MarketId??ship.MarketLocation?.MarketId??0;
        output["lastSystemAddress"]=(ship.LastLocation??ship.Location).Address&SystemMask;
        var bay=compact["launchbay"];compact.Remove("launchbay");output["launchbay"]=bay;
        return output;
    }
    internal const string PlaceholderPurchaseDate="2014-12-16T00:00:00+00:00";
    // A JsonNode argument picks Add(JsonNode); the generic JsonArray.Add<uint> would resolve JsonSerializerOptions.Default reflection metadata (NativeAOT).
    private static JsonArray Indices(IReadOnlyList<uint> values){var array=new JsonArray();foreach(var value in values)array.Add((JsonNode)value);return array;}
    private static JsonObject Slots(IReadOnlyList<NativeSlotSnapshot> slots)
    {
        var output=new JsonObject();
        foreach(var slot in slots)output[slot.Name]=slot.Module is {} module?new JsonObject{["module"]=Module(module)}:new JsonObject();
        return output;
    }
    internal static JsonObject Module(NativeModuleSnapshot module)
    {
        var output=new JsonObject{["id"]=module.Id,["name"]=module.Name,["value"]=module.Value,["unloaned"]=module.Value,["free"]=module.Free??false,
            ["health"]=module.HealthMillion,["on"]=module.On,["priority"]=module.Priority};
        if(module.Ammo is {} ammo)output["ammo"]=new JsonObject{["clip"]=ammo.Clip,["hopper"]=ammo.Hopper};
        output["excess"]=module.Excess;
        module.Engineering?.Write(output);
        return output;
    }

    // 337337 shipyard reads return the slot's current crime2 value, including an explicit
    // zero after a swap or a decay. Only apply to the four observed shipyard payloads.
    internal static JsonObject YardShip(AccountState account,JsonObject document)
    {
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return document;
        var id=document["id"]!.GetValue<uint>();
        document["notoriety"]=id<=int.MaxValue
            ?account.NativeCrime2?.ShipNotoriety.GetValueOrDefault((int)id)??0d:0d;
        return document;
    }

    // ---------- XML ----------
    /// <summary>
    /// Object keys become elements; numeric/invalid keys and array entries become item; null is empty. Booleans are 1/0: every official
    /// XML reply writes flags that way (captured modules/trade bodies: on, free, alive, isHot, shieldup, inTransit; never true/false).
    /// The client reads these elements as integers, so "true" would read as 0 (a fitted module "off").
    /// </summary>
    internal static XElement Xml(string name,JsonNode? node)
    {
        var element=new XElement(ElementName(name));
        switch(node)
        {
            case null:break;
            case JsonObject value:foreach(var pair in value)element.Add(Xml(pair.Key,pair.Value));break;
            case JsonArray value:foreach(var item in value)element.Add(Xml("item",item));break;
            case JsonValue value:
                element.Value=value.GetValueKind() switch
                {
                    JsonValueKind.True=>"1",JsonValueKind.False=>"0",
                    JsonValueKind.Number=>value.ToJsonString(),
                    _=>value.GetValue<string>()
                };break;
        }
        return element;
    }
    private static string ElementName(string name)
    {
        if(name.Length==0||char.IsDigit(name[0]))return "item";
        try{return XmlConvert.VerifyName(name);}catch(XmlException){return "item";}
    }
    internal static NativeDataReply XmlReply(XElement root)=>new(200,root.ToString(SaveOptions.DisableFormatting));
    internal static XElement Balance(NativeCommanderSave save,long credits)=>new("data",new XElement("credits",credits),new XElement("debt",save.Profile.Debt));
    internal static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
