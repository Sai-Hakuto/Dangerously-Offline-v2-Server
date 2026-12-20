using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// PRIVATE per-system RPC18 overlay: the official marker lists of captured systems, served verbatim (official order, template, title,
/// pose, tags, tail) instead of the <see cref="SystemPoi.Plan"/> rule. Built outside the repository from private captures
/// (testing_tools/living-world/backend/build_system_poi_overlay.py; the file is never committed); env <see cref="Variable"/> names the JSON
/// file. Format: <c>{"format":"edo-system-poi/1","systems":{"&lt;address&gt;":[item...]},"fixed":{"&lt;address&gt;":[{"Index":n,...item}]}}</c>,
/// item = <c>{Template,Anchor,X,Y,Z,RotX,RotY,RotZ,PoseFlag,Kind,Title,Prefab,Radius,Value,Tags,Tail}</c>.
/// - <c>systems</c>: nav beacons (kind 2) and resource sites (kind 3) of the system's latest captured reply. An empty list is a system whose
///   official reply was empty: it is served no markers (no rule markers either).
/// - <c>fixed</c> (optional; older servers ignore it): kind-0 items (fixed event / scenario sites, e.g. the SCENARIO81 crash site
///   <c>Fixed_Human_Debris</c>) that the builder found persistent (identical in every captured reply of the system over at least two
///   sessions). <c>Index</c> is the item's position in the served list; items are inserted there, so the served list keeps the official order.
///   Kind-0 items that moved between replies (checkpoints, convoys, high-threat events) are event state and are never written here.
///   An optional <c>OfficialKey</c> member (builder: the system is in the official key table) is informational; NativeSystemPoi verifies
///   captured anchors at runtime (official key served, client tree not contradicting) before serving kind-0 or ring-anchored items.
/// The November 19 capture also shows two kind-4 life clouds. Accept only the observed marker shape under systems.
/// Kind 1 and other kind-4 shapes are refused. Every item must anchor to a body of its own system. Invalid
/// content refuses the whole file (no partial overlay).
/// </summary>
public sealed class SystemPoiOverlay
{
    public const string Variable="EDO_SYSTEM_POI_OVERLAY",Format="edo-system-poi/1";
    private const long MaximumBytes=16L*1024*1024;
    private const ulong SystemMask=(1UL<<55)-1;
    private readonly IReadOnlyDictionary<ulong,IReadOnlyList<InstanceDefinitionItem>> systems;

    private SystemPoiOverlay(IReadOnlyDictionary<ulong,IReadOnlyList<InstanceDefinitionItem>> systems)=>this.systems=systems;

    public int Count=>systems.Count;

    /// <summary>The captured marker list of <paramref name="address"/>, or null when the system is not in the overlay.</summary>
    public IReadOnlyList<InstanceDefinitionItem>? Get(ulong address)=>systems.TryGetValue(address,out var items)?items:null;

    /// <summary>Reads and validates an overlay file. Throws <see cref="InvalidDataException"/> on any invalid content.</summary>
    public static SystemPoiOverlay Load(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new FileNotFoundException("System marker overlay not found.",path);
        if(info.Length>MaximumBytes)throw new InvalidDataException("System marker overlay exceeds its bound.");
        using var document=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(document.RootElement);
    }

    public static SystemPoiOverlay Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException("System marker overlay has an unsupported format.");
        if(!root.TryGetProperty("systems",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("System marker overlay lacks systems.");
        var lists=new Dictionary<ulong,List<InstanceDefinitionItem>>();
        foreach(var entry in map.EnumerateObject())
        {
            var address=Address(entry.Name);
            if(entry.Value.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("System marker overlay entry is not a list.");
            var items=new List<InstanceDefinitionItem>();
            foreach(var value in entry.Value.EnumerateArray())items.Add(Item(value,address,fixedItem:false));
            if(!lists.TryAdd(address,items))throw new InvalidDataException("System marker overlay lists a system twice.");
        }
        if(root.TryGetProperty("fixed",out var fixedMap))
        {
            if(fixedMap.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("System marker overlay fixed items are not a map.");
            var seen=new HashSet<ulong>();
            foreach(var entry in fixedMap.EnumerateObject())
            {
                var address=Address(entry.Name);
                if(entry.Value.ValueKind!=JsonValueKind.Array||!seen.Add(address))throw new InvalidDataException("System marker overlay fixed entry is invalid.");
                var placed=new List<(int Index,InstanceDefinitionItem Item)>();
                foreach(var value in entry.Value.EnumerateArray())
                {
                    if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("Index",out var index)||index.ValueKind!=JsonValueKind.Number
                        ||!index.TryGetInt32(out var position)||position is <0 or >=EdServerInstanceDefinitionMessageCodec.MaximumItems
                        ||placed.Any(p=>p.Index==position))
                        throw new InvalidDataException("System marker overlay fixed item has an invalid index.");
                    placed.Add((position,Item(value,address,fixedItem:true)));
                }
                if(!lists.TryGetValue(address,out var items))lists[address]=items=[];
                foreach(var (index,item) in placed.OrderBy(p=>p.Index))items.Insert(Math.Min(index,items.Count),item);
            }
        }
        var systems=new Dictionary<ulong,IReadOnlyList<InstanceDefinitionItem>>();
        foreach(var (address,items) in lists)
        {
            if(items.Count>EdServerInstanceDefinitionMessageCodec.MaximumItems)throw new InvalidDataException("System marker overlay entry exceeds the RPC18 bound.");
            systems.Add(address,items);
        }
        return new(systems);
    }

    private static ulong Address(string name)
        =>ulong.TryParse(name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)&&address!=0&&address<=SystemMask?address
            :throw new InvalidDataException("System marker overlay has an invalid system address.");

    private static InstanceDefinitionItem Item(JsonElement value,ulong address,bool fixedItem)
    {
        try
        {
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("System marker overlay item is not an object.");
            var tags=value.GetProperty("Tags").EnumerateArray().Select(t=>t.GetUInt32()).ToArray();
            var item=new InstanceDefinitionItem(value.GetProperty("Template").GetUInt64(),value.GetProperty("Anchor").GetUInt64(),
                Finite(value,"X"),Finite(value,"Y"),Finite(value,"Z"),Finite(value,"RotX"),Finite(value,"RotY"),Finite(value,"RotZ"),
                value.GetProperty("PoseFlag").GetBoolean(),value.GetProperty("Kind").GetByte(),value.GetProperty("Title").GetString()??"",
                value.GetProperty("Prefab").GetString()??"",value.GetProperty("Radius").GetSingle(),value.GetProperty("Value").GetSingle(),tags,value.GetProperty("Tail").GetUInt32());
            if(item.Template==0||(item.Anchor&SystemMask)!=address)throw new InvalidDataException("System marker overlay item is not anchored in its system.");
            if(fixedItem?item.Kind!=0:item.Kind is not(2 or 3)&&!LifeCloud(item))
                throw new InvalidDataException(fixedItem?"System marker overlay fixed item is not kind 0.":"Unrecognized system marker overlay item.");
            if(tags.Length>EdServerInstanceDefinitionMessageCodec.MaximumTags||!Label(item.Title)||!Label(item.Prefab))
                throw new InvalidDataException("System marker overlay item exceeds the RPC18 label or value bounds.");
            return item;
        }
        catch(Exception error)when(error is KeyNotFoundException or InvalidOperationException or FormatException)
        {throw new InvalidDataException("System marker overlay item is malformed.",error);}
    }
    // This is a recorded signal only. The RPC18 marker does not identify the occupants or prove a drop scenario.
    private static bool LifeCloud(InstanceDefinitionItem item)=>item is
        {Kind:4,Template:128842505 or 128842506,Title:"$Fixed_Event_Life_Cloud;",Prefab:"Fixed_Other_Life_Generic",
         Radius:25000,Value:45000,Tags:[4],Tail:1,PoseFlag:false,RotX:0,RotY:0,RotZ:0}
        &&item.Anchor>>55==1&&(item.X!=0||item.Y!=0||item.Z!=0);

    private static double Finite(JsonElement value,string name)
    {
        var number=value.GetProperty(name).GetDouble();
        return double.IsFinite(number)?number:throw new InvalidDataException("System marker overlay item has a non-finite pose.");
    }
    private static bool Label(string text)=>text.Length<=EdServerInstanceDefinitionMessageCodec.MaximumLabel&&text.All(c=>c is >=(char)0x20 and <=(char)0x7E);
}
