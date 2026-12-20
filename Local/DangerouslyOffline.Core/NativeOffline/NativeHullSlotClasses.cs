using System.Collections.Concurrent;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The client's own slot classes per hull (Local/data/hull-slot-classes.json, embedded; format edo-hull-slot-classes/1, generated from the
/// build-334925 hull slot tables by testing_tools/client-data/extract_hull_slot_classes.py). EVIDENCE: each hull's slot row carries its
/// class as a u32 at +68, and for seven official optional rows it is larger than the size in the row name (Type-7 Slot03_Size5 = 6,
/// Slot05/06_Size4 = 5, Slot07/08_Size2 = 3; Asp Scout Slot01_Size4 = 5; Keelback Slot03_Size3 = 4). Hull keys are the lowercase item
/// names, which are the ship symbols (SideWinder, Type7, Asp_Scout, Independant_Trader, ...) compared case-insensitively.
/// Covers the sized core slots, SlotNN_SizeM, dedicated compartments and sized hardpoints.
/// A hull slot mod's paired bundle declares classes on top (reference prices ships[id].slotClasses, NativeReferencePrices.HullSlotClasses,
/// <see cref="With"/>): an added compartment, a resized optional row or a resized hardpoint (the only way a hardpoint leaves the name rule).
/// </summary>
internal sealed class NativeHullSlotClasses
{
    internal const string ResourceName="hull-slot-classes.json",Format="edo-hull-slot-classes/1";
    private const int MaximumHulls=512,MaximumSlots=256,MaximumName=64;
    private readonly Dictionary<string,Dictionary<string,int>> hulls;
    /// <summary>Classes a paired mod bundle sets (reference prices ships[id].slotClasses, <see cref="With"/>); they win over the table.</summary>
    private readonly Dictionary<string,IReadOnlyDictionary<string,int>> overrides;
    private readonly ConcurrentDictionary<(string,string),bool> reported=new();
    private NativeHullSlotClasses(Dictionary<string,Dictionary<string,int>> hulls,Dictionary<string,IReadOnlyDictionary<string,int>>? overrides=null)
    {this.hulls=hulls;this.overrides=overrides??new(StringComparer.OrdinalIgnoreCase);}
    internal static readonly NativeHullSlotClasses Empty=new(new(StringComparer.OrdinalIgnoreCase));
    internal int Count=>hulls.Count;

    /// <summary>
    /// This table with the slot classes a paired mod bundle declares per hull on top (hull = the ship symbol, case-insensitive). An entry
    /// overrides the client table, also for a hardpoint (whose ordinary rule is the name, see <see cref="Override"/>), and adds a slot
    /// the table lacks (a compartment a mod appended). The receiver is unchanged.
    /// </summary>
    internal NativeHullSlotClasses With(IEnumerable<(string Hull,IReadOnlyDictionary<string,int> Classes)> declared)
    {
        var merged=new Dictionary<string,IReadOnlyDictionary<string,int>>(overrides,StringComparer.OrdinalIgnoreCase);
        foreach(var (hull,classes) in declared)
        {
            if(hull.Length is 0 or >MaximumName||classes.Count>MaximumSlots||classes.Any(pair=>pair.Key.Length is 0 or >MaximumName||pair.Value is <0 or >8))
                throw new InvalidDataException("The declared hull slot classes are invalid.");
            merged[hull]=new Dictionary<string,int>(classes,StringComparer.Ordinal);
        }
        return merged.Count==0&&overrides.Count==0?this:new(hulls,merged);
    }
    /// <summary>A class the paired bundle declares for this hull slot, or null.</summary>
    internal int? Override(string? hull,string slot)=>hull is not null&&overrides.TryGetValue(hull,out var slots)&&slots.TryGetValue(slot,out var value)?value:null;
    /// <summary>The client's own (bundled) class, ignoring declared overrides: the stock rows of a hull.</summary>
    internal int? Stock(string? hull,string slot)=>hull is not null&&hulls.TryGetValue(hull,out var slots)&&slots.TryGetValue(slot,out var value)?value:null;

    private static readonly Lazy<NativeHullSlotClasses> bundled=new(()=>
    {
        var assembly=typeof(NativeHullSlotClasses).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+ResourceName,StringComparison.Ordinal));
        if(name is null)return Empty;
        using var stream=assembly.GetManifestResourceStream(name)!;using var document=JsonDocument.Parse(stream);
        return Parse(document.RootElement);
    });
    /// <summary>The embedded table. A malformed embedded table is a build defect and throws (the tests load it).</summary>
    internal static NativeHullSlotClasses Bundled=>bundled.Value;

    internal static NativeHullSlotClasses Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String
            ||format.GetString()!=Format||!root.TryGetProperty("hulls",out var items)||items.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Unsupported hull slot class table.");
        var table=new Dictionary<string,Dictionary<string,int>>(StringComparer.OrdinalIgnoreCase);
        foreach(var hull in items.EnumerateObject())
        {
            if(table.Count>=MaximumHulls||hull.Name.Length is 0 or >MaximumName||hull.Value.ValueKind!=JsonValueKind.Object||table.ContainsKey(hull.Name))
                throw new InvalidDataException("The hull slot class table has an invalid hull.");
            var slots=new Dictionary<string,int>(StringComparer.Ordinal);
            foreach(var slot in hull.Value.EnumerateObject())
            {
                if(slots.Count>=MaximumSlots||slot.Name.Length is 0 or >MaximumName||slot.Value.ValueKind!=JsonValueKind.Number
                    ||!slot.Value.TryGetInt32(out var value)||value is <0 or >8||!slots.TryAdd(slot.Name,value))
                    throw new InvalidDataException("The hull slot class table has an invalid slot.");
            }
            table[hull.Name]=slots;
        }
        return new(table);
    }

    /// <summary>The client's class of <paramref name="slot"/> on hull <paramref name="hull"/>, or null when the hull or the slot is not in the table.</summary>
    internal int? Class(string? hull,string slot)=>Override(hull,slot)??Stock(hull,slot);
    internal bool HasHull(string hull)=>hulls.ContainsKey(hull)||overrides.ContainsKey(hull);
    /// <summary>Whether the client's own (bundled) table knows this hull.</summary>
    internal bool HasStockHull(string hull)=>hulls.ContainsKey(hull);
    /// <summary>A slot kind whose class limits the module size: sized core slots, SlotNN_SizeM and dedicated compartments (not hardpoints, armour or cosmetics).</summary>
    internal static bool Sized(string slot)=>SizedSlot.IsMatch(slot);
    private static readonly System.Text.RegularExpressions.Regex SizedSlot=new(
        "^(?:PowerPlant|MainEngines|FrameShiftDrive|LifeSupport|PowerDistributor|Radar|FuelTank|Slot[0-9]{2}_Size[0-9]+|(?:Cargo|Military|Passenger|LimpetController|FighterBay)[0-9]+)\\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The class of a sized slot, or null after logging (once per hull and slot) that the caller falls back to the slot name or the fitted
    /// module: a hull missing from the table (a mod clone such as Corsair_MkII) or a slot its table lacks.
    /// </summary>
    internal int? ClassOrReport(string? hull,string slot)
    {
        if(Class(hull,slot) is {} value)return value;
        if(hull is not null&&Sized(slot)&&reported.TryAdd((hull.ToLowerInvariant(),slot),true))
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","shipyard","slotclass.fallback",
                "No client slot class for this hull slot; the slot rule falls back to the slot name or the fitted module.",
                new Dictionary<string,string?>{["hull"]=hull,["slot"]=slot,["hullKnown"]=HasHull(hull)?"true":"false"});
        return null;
    }
}
