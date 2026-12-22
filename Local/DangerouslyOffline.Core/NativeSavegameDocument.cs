using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

// ---- The typed save as state.json stores it. Member names, their order and their attributes are the stored format. ----

// What hulls and modules exist, and where that knowledge was taken from.
public sealed record NativeSavegameCatalogue : StateRecord
{
    public required string Source { get; init; }                 public required string PinnedVersion { get; init; }
    public required bool ValidationPending { get; init; }        public required IReadOnlyList<NativeShipDefinition> Ships { get; init; }
    public required IReadOnlyList<NativeModuleDefinition> Modules { get; init; }   // every module kind a slot may hold
}

// A hull: its ordinary slots and its fixed slots, each in the order the game lists them.
public sealed record NativeShipDefinition(
    [property: JsonRequired] string Name, [property: JsonRequired] IReadOnlyList<NativeSlotDefinition> Modules, [property: JsonRequired] IReadOnlyList<NativeSlotDefinition> FixedModules) : StateRecord;

public sealed record NativeSlotDefinition(
    [property: JsonRequired] string Name, [property: JsonRequired] bool RequiredModule, string? ResourceDefaultName = null) : StateRecord;

public sealed record NativeModuleDefinition(
    [property: JsonRequired] uint Id, [property: JsonRequired] string Name) : StateRecord
{
    // A factory-engineered variant can share the ordinary module symbol, never its ID.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool MercVariant{get;init;}
}

// The commander's core values and all vessels.
public sealed record NativeSavegameSnapshot : StateRecord
{
    public required ulong CommanderNativeId { get; init; }       public required long Credits { get; init; }
    public required bool Alive { get; init; }                    public required NativeLocationStringValue Location { get; init; }
    public required uint CurrentVesselId { get; init; }          public required uint ParentVesselId { get; init; }
    public required IReadOnlyList<NativeShipSnapshot> Vessels { get; init; }       // every ship the commander owns
}

// One vessel. The two market members are left out of the stored form when the vessel is at no market.
public sealed record NativeShipSnapshot : StateRecord
{
    public required uint Id { get; init; }                       public required string Name { get; init; }
    public required bool Alive { get; init; }                    public required bool CockpitBreached { get; init; }
    public required ulong Excess { get; init; }                  public required uint OxygenRemainingMilliseconds { get; init; }
    public required uint RadarRangeSelection { get; init; }      public required uint WeaponMode { get; init; }
    public required NativeShipFuel Fuel { get; init; }           public required NativeShipValues Value { get; init; }
    public required NativeShipHealth Health { get; init; }       public required NativeLocationStringValue Location { get; init; }
    public required IReadOnlyList<NativeSlotSnapshot> Modules { get; init; }             // the ordinary slots, in hull order
    public required IReadOnlyList<NativeSlotSnapshot> FixedModules { get; init; }        // the slots that cannot be refitted
    public required IReadOnlyList<NativeFiregroupSnapshot> Firegroups { get; init; }     // numbered from 0 without gaps
    public required IReadOnlyList<NativeCapacitorSnapshot> Capacitors { get; init; }     // numbered from 0 without gaps
    public required IReadOnlyList<NativeCargoSnapshot> Cargo { get; init; }              // rows are told apart by position
    public uint? ParentShipId { get; init; }                     public NativeLocationStringValue? LastLocation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NativeMarketLocation? MarketLocation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NativeMarketLocation? LastMarketLocation { get; init; }
}

// Fuel is single precision, as the game holds it.
public sealed record NativeShipFuel(
    [property: JsonRequired] float Capacity, [property: JsonRequired] float Level, [property: JsonRequired] float ReserveLevel) : StateRecord;

public sealed record NativeShipValues(
    [property: JsonRequired] ulong Unloaned, [property: JsonRequired] ulong Hull, [property: JsonRequired] ulong Modules) : StateRecord;

public sealed record NativeShipHealth(
    [property: JsonRequired] uint HullMillion, [property: JsonRequired] uint ShieldMillion, [property: JsonRequired] bool ShieldUp,
    [property: JsonRequired] uint IntegrityMillion, [property: JsonRequired] uint PaintworkMillion) : StateRecord;

public sealed record NativeSlotSnapshot(
    [property: JsonRequired] string Name, [property: JsonRequired] NativeModuleSnapshot? Module) : StateRecord;

public sealed record NativeModuleDefaultSnapshot(
    [property: JsonRequired] uint Id, [property: JsonRequired] string Name, [property: JsonRequired] uint Cost) : StateRecord;

public sealed record NativeModuleAmmo(
    [property: JsonRequired] uint Clip, [property: JsonRequired] uint Hopper) : StateRecord;

// A fitted or stored module. The last three members belong to the host and are stored only when they are set.
public sealed record NativeModuleSnapshot : StateRecord
{
    public required uint Id { get; init; }                       public required string Name { get; init; }
    public required ulong Value { get; init; }                   public required ulong Excess { get; init; }
    public required bool On { get; init; }                       public required uint Priority { get; init; }
    public required uint HealthMillion { get; init; }            public NativeModuleDefaultSnapshot? Default { get; init; }
    public ulong? Uid { get; init; }                             public uint? Boost { get; init; }
    public uint? DamageOverride { get; init; }                   public bool? Free { get; init; }
    public NativeModuleAmmo? Ammo { get; init; }                 public uint? Class { get; init; }
    /// <summary>Server-owned blueprint state (NativeModuleEngineering); absent on unengineered modules and in older files.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NativeModuleEngineering? Engineering { get; init; }
    /// <summary>A "hot" module (POLICY: a black-market shipyard contract, CARRIER-CONTRACTS.md): served as the captured stored-module isHot/cleanCost pair
    /// (NativeShipyardServices.StoredEntry); absent on every other module and in older files. Host-owned (kept across a savegame upload like Engineering).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Hot { get; init; }
    /// <summary>The cleaning fee served with <see cref="Hot"/> (captured cleanCost).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? CleanCost { get; init; }
}

public sealed record NativeFiregroupSnapshot(
    [property: JsonRequired] uint Index, [property: JsonRequired] IReadOnlyList<uint> Primary, [property: JsonRequired] IReadOnlyList<uint> Secondary) : StateRecord;

public sealed record NativeCapacitorSnapshot(
    [property: JsonRequired] uint Index, [property: JsonRequired] uint Pips, [property: JsonRequired] uint? EnergyMillion) : StateRecord;

// One cargo row; TotalValue is the worth of the whole row, not of one unit.
public sealed record NativeCargoSnapshot : StateRecord
{
    public required string Commodity { get; init; }              public required ulong Owner { get; init; }
    public required uint Quantity { get; init; }                 public required long TotalValue { get; init; }
    public ulong? Mission { get; init; }                         public ulong? PowerplayOrigin { get; init; }
    public uint? Marked { get; init; }                           public ulong? Origin { get; init; }
    public ulong? OriginSystem { get; init; }                    // the last five say where a row came from, when known
    // Stolen goods (docs/v2/LAW-AND-DISORDER-RULES.md section 9, "Stolen cargo flag"): true only; a clean row stays null and is not
    // stored, so a save written before the flag existed reads as clean and keeps its bytes. Read it through NativeCargoDocuments.IsStolen.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Stolen { get; init; }
}

// Checks a typed save against its catalogue and writes the "startup" document: the commander's core values and
// every vessel under the member names the game reads. Nothing is produced unless the whole input is sound.
public static class NativeSavegameDocument
{
    private const uint Absent = uint.MaxValue;
    private const int MostVessels = 128, MostSlots = 512, MostGroups = 1024, MostCargoRows = 1024, MostDefinitions = 16_384;
    private const int MostWeapons = 1024, WeaponCeiling = 1024, MostCargoUnits = 65_535;
    private const int NameLength = 200, SourceLength = 512, VersionLength = 128;

    public static string Serialize(NativeSavegameSnapshot snapshot, NativeSavegameCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(catalogue);
        Inspect(snapshot, catalogue);

        var output = new ArrayBufferWriter<byte>(4096);
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartObject();
            json.WriteStartObject("commander");
            json.WriteNumber("credits", snapshot.Credits);
            json.WriteString("location", NativeLocationStringCodec.Format(snapshot.Location));
            json.WriteBoolean("alive", snapshot.Alive);
            json.WriteNumber("currentVesselId", snapshot.CurrentVesselId);
            json.WriteNumber("parentVesselId", snapshot.ParentVesselId);
            json.WriteEndObject();
            json.WriteStartArray("vessels");
            foreach (var vessel in snapshot.Vessels) Vessel(json, vessel);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    // The module object exactly as a ship carries it, without any check (no catalogue is needed for it).
    internal static JsonElement ModuleDocument(NativeModuleSnapshot module)
    {
        var output = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(output)) Module(json, module);
        using var parsed = JsonDocument.Parse(output.WrittenMemory);
        return parsed.RootElement.Clone();
    }

    // ---------------------------------------------------------------- the check

    private static ArgumentException Fault(string what) => new("Native save: " + what + ".");

    private static void Text(string? value, int most, string what)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > most)
            throw Fault(what + " must be a text of 1 to " + most.ToString(CultureInfo.InvariantCulture) + " characters");
        foreach (var character in value)
            if (char.IsControl(character)) throw Fault(what + " holds a control character");
    }

    private static int Size<T>(IReadOnlyList<T>? list, int most, string what)
    {
        if (list is null) throw Fault(what + " are missing");
        if (list.Count > most) throw Fault("too many " + what);
        return list.Count;
    }

    private static void Place(NativeLocationStringValue place, string what)
    {
        if (place.Address == 0) throw Fault(what + " has no address");
        var text = NativeLocationStringCodec.Format(place);
        if (!NativeLocationStringCodec.TryParse(text, out var back) || back != place) throw Fault(what + " does not survive its text form");
    }

    private static void Inspect(NativeSavegameSnapshot snapshot, NativeSavegameCatalogue catalogue)
    {
        Text(catalogue.Source, SourceLength, "catalogue source");
        Text(catalogue.PinnedVersion, VersionLength, "pinned version");
        if (Size(catalogue.Ships, MostDefinitions, "hull definitions") == 0) throw Fault("the catalogue lists no hull");
        Size(catalogue.Modules, MostDefinitions, "module definitions");

        var hulls = new Dictionary<string, NativeShipDefinition>(StringComparer.Ordinal);
        foreach (var hull in catalogue.Ships)
        {
            if (hull is null) throw Fault("a hull definition is missing");
            Text(hull.Name, NameLength, "hull definition name");
            if (!hulls.TryAdd(hull.Name, hull)) throw Fault("hull definition names repeat");
            SlotDefinitions(hull.Modules);
            SlotDefinitions(hull.FixedModules);
        }

        var identities = new Dictionary<(string Name,uint Id),bool>();
        var ordinary = new HashSet<string>(StringComparer.Ordinal);
        var taken = new HashSet<uint>();
        foreach (var definition in catalogue.Modules)
        {
            if (definition is null) throw Fault("a module definition is missing");
            Text(definition.Name, NameLength, "module definition name");
            if (definition.MercVariant && definition.Id==0) throw Fault("a vendor module needs an identity");
            if (!definition.MercVariant&&!ordinary.Add(definition.Name)) throw Fault("module definition names repeat");
            if (!identities.TryAdd((definition.Name,definition.Id),definition.MercVariant)) throw Fault("module definitions repeat");
            if (definition.Id != 0 && !taken.Add(definition.Id)) throw Fault("module definition identities repeat");
        }

        if (snapshot.CommanderNativeId is 0 or ulong.MaxValue) throw new ArgumentException("Native save: the commander has no identity.", nameof(snapshot));
        Place(snapshot.Location, "commander location");
        if (Size(snapshot.Vessels, MostVessels, "vessels") == 0) throw Fault("the save holds no vessel");

        var ids = new HashSet<uint>();
        foreach (var vessel in snapshot.Vessels)
        {
            if (vessel is null) throw Fault("a vessel is missing");
            if (vessel.Id == Absent || !ids.Add(vessel.Id)) throw Fault("vessel identities must be present and distinct");
        }
        if (snapshot.CurrentVesselId == Absent || !ids.Contains(snapshot.CurrentVesselId)) throw Fault("the current vessel is not among the vessels");
        if (snapshot.ParentVesselId == Absent || !ids.Contains(snapshot.ParentVesselId)) throw Fault("the parent vessel is not among the vessels");

        foreach (var vessel in snapshot.Vessels)
        {
            Text(vessel.Name, NameLength, "hull name");
            if (!hulls.TryGetValue(vessel.Name, out var hull)) throw Fault("a vessel names a hull the catalogue does not list");
            if (vessel.Fuel is null || vessel.Value is null || vessel.Health is null) throw Fault("fuel, value and health of a vessel are needed");
            if (!float.IsFinite(vessel.Fuel.Capacity) || !float.IsFinite(vessel.Fuel.Level) || !float.IsFinite(vessel.Fuel.ReserveLevel))
                throw Fault("fuel numbers must be finite");
            Place(vessel.Location, "vessel location");
            if (vessel.LastLocation is { } previous) Place(previous, "previous vessel place");
            vessel.MarketLocation?.Validate();
            vessel.LastMarketLocation?.Validate();
            if (vessel.LastMarketLocation is not null && vessel.LastLocation is null) throw Fault("a previous market needs a previous place");
            if (vessel.ParentShipId is { } parent && (parent == Absent || !ids.Contains(parent))) throw Fault("the parent ship is not among the vessels");
            Slots(vessel.Modules, hull.Modules, false, identities);
            Slots(vessel.FixedModules, hull.FixedModules, true, identities);
            Groups(vessel.Firegroups);
            Capacitors(vessel.Capacitors);
            Cargo(vessel.Cargo);
        }
    }

    private static void SlotDefinitions(IReadOnlyList<NativeSlotDefinition>? slots)
    {
        Size(slots, MostSlots, "slot definitions");
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var slot in slots!)
        {
            if (slot is null) throw Fault("a slot definition is missing");
            Text(slot.Name, NameLength, "slot definition name");
            if (slot.ResourceDefaultName is not null) Text(slot.ResourceDefaultName, NameLength, "default module name of a slot");
            if (!names.Add(slot.Name)) throw Fault("slot definition names repeat within one list");
        }
    }

    private static void Slots(IReadOnlyList<NativeSlotSnapshot>? held, IReadOnlyList<NativeSlotDefinition> defined, bool fixedList, Dictionary<(string Name,uint Id),bool> identities)
    {
        if (Size(held, MostSlots, "slots") != defined.Count) throw Fault("a vessel must carry exactly the slots of its hull");
        for (var position = 0; position < defined.Count; position++)
        {
            var slot = held![position];
            var definition = defined[position];
            if (slot is null || !string.Equals(slot.Name, definition.Name, StringComparison.Ordinal)) throw Fault("slots must follow the hull definition");
            if (slot.Module is not { } module)
            {
                if (definition.RequiredModule) throw Fault("a required slot is empty");
                continue;
            }
            Listed(module.Name, module.Id, definition, fixedList, identities,module.Engineering?.IsMerc==true);
            module.Engineering?.Validate();
            if (module.Default is { } standard) Listed(standard.Name, standard.Id, definition, fixedList, identities);
        }
    }

    // A module (or the default it replaces) must be listed under its own identity; identity 0 belongs to fixed
    // slots and to the slot whose definition names that very module as its default.
    private static void Listed(string? name, uint id, NativeSlotDefinition slot, bool fixedList, Dictionary<(string Name,uint Id),bool> identities,bool merc=false)
    {
        Text(name, NameLength, "module name");
        if (!identities.TryGetValue((name!,id),out var variant)||variant&&!merc) throw Fault("a module does not match the catalogue");
        if (id == 0 && !fixedList && !string.Equals(slot.ResourceDefaultName, name, StringComparison.Ordinal))
            throw Fault("a module without identity sits in a slot that does not name it");
    }

    private static void Groups(IReadOnlyList<NativeFiregroupSnapshot>? groups)
    {
        var count = Size(groups, MostGroups, "weapon groups");
        for (var position = 0; position < count; position++)
        {
            var group = groups![position];
            if (group is null || group.Index != (uint)position) throw Fault("weapon groups must be numbered from 0 without gaps");
            Weapons(group.Primary);
            Weapons(group.Secondary);
        }
    }

    private static void Weapons(IReadOnlyList<uint>? numbers)
    {
        Size(numbers, MostWeapons, "weapon numbers");
        foreach (var number in numbers!)
            if (number >= WeaponCeiling) throw Fault("a weapon number is out of range");
    }

    private static void Capacitors(IReadOnlyList<NativeCapacitorSnapshot>? capacitors)
    {
        var count = Size(capacitors, MostGroups, "capacitors");
        for (var position = 0; position < count; position++)
            if (capacitors![position] is not { } capacitor || capacitor.Index != (uint)position) throw Fault("capacitors must be numbered from 0 without gaps");
    }

    private static void Cargo(IReadOnlyList<NativeCargoSnapshot>? rows)
    {
        Size(rows, MostCargoRows, "cargo rows");
        foreach (var row in rows!)
        {
            if (row is null) throw Fault("a cargo row is missing");
            Text(row.Commodity, NameLength, "commodity");
            if (row.Quantity > MostCargoUnits) throw Fault("a cargo row holds too many units");
            if (row.Quantity == 0) continue;
            var each = row.TotalValue / row.Quantity;
            if (each < -int.MaxValue || each > int.MaxValue) throw Fault("the unit value of a cargo row is out of range");
        }
    }

    // ---------------------------------------------------------------- the writers

    private static void Vessel(Utf8JsonWriter json, NativeShipSnapshot vessel)
    {
        json.WriteStartObject();
        json.WriteString("type", "ship");
        json.WriteNumber("id", vessel.Id);
        json.WriteString("name", vessel.Name);
        if (vessel.ParentShipId is { } parent) json.WriteNumber("parentShipId", parent);
        json.WriteBoolean("alive", vessel.Alive);
        json.WriteBoolean("cockpitBreached", vessel.CockpitBreached);
        json.WriteNumber("excess", vessel.Excess);
        json.WriteNumber("oxygenRemaining", vessel.OxygenRemainingMilliseconds);
        json.WriteNumber("radarRangeSelection", vessel.RadarRangeSelection);
        json.WriteNumber("weaponMode", vessel.WeaponMode);

        // Fuel stays single precision all the way into the writer.
        json.WriteStartObject("fuel");
        json.WriteNumber("capacity", vessel.Fuel.Capacity);
        json.WriteNumber("lvl", vessel.Fuel.Level);
        json.WriteEndObject();
        json.WriteStartObject("reserve");
        json.WriteNumber("lvl", vessel.Fuel.ReserveLevel);
        json.WriteEndObject();

        json.WriteStartObject("value");
        json.WriteNumber("unloaned", vessel.Value.Unloaned);
        json.WriteNumber("hull", vessel.Value.Hull);
        json.WriteNumber("modules", vessel.Value.Modules);
        json.WriteEndObject();

        json.WriteStartObject("health");
        json.WriteNumber("hull", vessel.Health.HullMillion);
        json.WriteNumber("shield", vessel.Health.ShieldMillion);
        json.WriteBoolean("shieldup", vessel.Health.ShieldUp);
        json.WriteNumber("integrity", vessel.Health.IntegrityMillion);
        json.WriteNumber("paintwork", vessel.Health.PaintworkMillion);
        json.WriteEndObject();

        Where(json, "location", vessel.Location, vessel.MarketLocation);
        if (vessel.LastLocation is { } before) Where(json, "lastLocation", before, vessel.LastMarketLocation);
        SlotObject(json, "modules", vessel.Modules);
        SlotObject(json, "fixedModules", vessel.FixedModules);

        json.WriteStartObject("firegroups");
        foreach (var group in vessel.Firegroups)
        {
            json.WriteStartObject(group.Index.ToString(CultureInfo.InvariantCulture));
            Numbers(json, "primary", group.Primary);
            Numbers(json, "secondary", group.Secondary);
            json.WriteEndObject();
        }
        json.WriteEndObject();

        json.WriteStartObject("capacitors");
        foreach (var capacitor in vessel.Capacitors)
        {
            json.WriteStartObject(capacitor.Index.ToString(CultureInfo.InvariantCulture));
            json.WriteNumber("pips", capacitor.Pips);
            if (capacitor.EnergyMillion is { } energy) json.WriteNumber("energy", energy);
            json.WriteEndObject();
        }
        json.WriteEndObject();

        json.WriteStartArray("cargo");
        foreach (var row in vessel.Cargo)
        {
            json.WriteStartObject();
            json.WriteString("commodity", row.Commodity);
            if (row.Origin is { } origin) json.WriteNumber("origin", origin);
            if (row.PowerplayOrigin is { } power) json.WriteNumber("powerplayOrigin", power);
            if (row.OriginSystem is { } system) json.WriteNumber("originSystem", system);
            json.WriteNumber("owner", row.Owner);
            if (row.Mission is { } mission) json.WriteNumber("mission", mission);
            json.WriteNumber("qty", row.Quantity);
            json.WriteNumber("value", row.TotalValue);
            if (row.Marked is { } marked) json.WriteNumber("marked", marked);
            json.WriteBoolean("stolen", row.Stolen is true);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    // A place with or without the market the vessel is at. The departing flag of a market is host state only.
    private static void Where(Utf8JsonWriter json, string member, NativeLocationStringValue place, NativeMarketLocation? market)
    {
        json.WriteStartObject(member);
        json.WriteString("type", market is null ? "ua" : "market");
        json.WriteString("ua", NativeLocationStringCodec.Format(place));
        if (market is not null)
        {
            json.WriteNumber("market", market.MarketId);
            if (market.ValidLandingPads is not null) json.WriteString("validLandingPads", market.ValidLandingPads);
        }
        json.WriteEndObject();
    }

    private static void SlotObject(Utf8JsonWriter json, string member, IReadOnlyList<NativeSlotSnapshot> slots)
    {
        json.WriteStartObject(member);
        foreach (var slot in slots)
        {
            json.WriteStartObject(slot.Name);
            if (slot.Module is not null)
            {
                json.WritePropertyName("module");
                Module(json, slot.Module);
            }
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    private static void Module(Utf8JsonWriter json, NativeModuleSnapshot module)
    {
        json.WriteStartObject();
        json.WriteString("name", module.Name);
        json.WriteNumber("id", module.Id);
        json.WriteNumber("value", module.Value);
        json.WriteNumber("excess", module.Excess);
        json.WriteBoolean("on", module.On);
        json.WriteNumber("priority", module.Priority);
        json.WriteNumber("health", module.HealthMillion);
        if (module.Default is { } standard)
        {
            json.WriteStartObject("default");
            json.WriteNumber("id", standard.Id);
            json.WriteString("name", standard.Name);
            json.WriteNumber("cost", standard.Cost);
            json.WriteEndObject();
        }
        if (module.Uid is { } uid) json.WriteNumber("uid", uid);
        if (module.Boost is { } boost) json.WriteNumber("boost", boost);
        if (module.DamageOverride is { } damage) json.WriteNumber("damageOverride", damage);
        if (module.Free is { } free) json.WriteBoolean("free", free);
        if (module.Class is { } grade) json.WriteNumber("class", grade);
        if (module.Ammo is { } ammo)
        {
            json.WriteStartObject("ammo");
            json.WriteNumber("clip", ammo.Clip);
            json.WriteNumber("hopper", ammo.Hopper);
            json.WriteEndObject();
        }
        module.Engineering?.Write(json);
        json.WriteEndObject();
    }

    private static void Numbers(Utf8JsonWriter json, string member, IReadOnlyList<uint> numbers)
    {
        json.WriteStartArray(member);
        foreach (var number in numbers) json.WriteNumberValue(number);
        json.WriteEndArray();
    }
}
