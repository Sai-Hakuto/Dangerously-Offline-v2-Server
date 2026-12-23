using System.Buffers.Binary;
using System.Globalization;

namespace DangerouslyOffline.Client;

/// <summary>
/// Numbers of the game program that may be changed in the memory of our own offline game process at start (docs/CLIENT-VALUES.md;
/// owner decision 2026-12-23, experiment). Nothing on disk changes. This type holds the pure parts (switch, table, checks, rows); the
/// in-process adapter is OfflineRuntime NativeClientValueHooks.
/// The program addresses are not part of the public source; without them the setting is refused.
/// </summary>
public static class NativeClientValues
{
    public const string Variable="EDO_CLIENT_VALUES";
    public const string CoreChance="core.chance";
    /// <summary>Offsets in the spawner's entry (second argument): the ring cell and the rock index, the key of one core.</summary>
    public const int CoreCellOffset=0xA0,CoreIndexOffset=0xA8;

    /// <summary>One value: the stock bytes around it (<paramref name="Stock"/>) are compared before the float at <paramref name="Offset"/> is written.</summary>
    public sealed record Value(string Name,float Minimum,float Maximum,string Stock,int Offset,IReadOnlyDictionary<uint,int> Addresses)
    {
        public float StockValue=>BinaryPrimitives.ReadSingleLittleEndian(Convert.FromHexString(Stock).AsSpan(Offset,sizeof(float)));
    }

    public static readonly IReadOnlyList<Value> Values=
    [
        // 0.63, 0.05, 1.5. The maximum keeps the number of core objects around the ship bounded: every one is a full game object.
        new(CoreChance,0f,1f,"AE47213FCDCC4C3D0000C03F",4,new Dictionary<uint,int>())
    ];

    public const string CoreSpawnerPrologue="";
    public static int? CoreSpawner(uint build)=>null;

    /// <summary>One checked write: the value, its image address (the float itself), and whether it differs from stock.</summary>
    public sealed record Change(Value Value,int Rva,float Number)
    {
        public bool Writes=>Number!=Value.StockValue;
    }
    /// <summary>Either the changes to apply or the reason why nothing is applied.</summary>
    public sealed record Plan(IReadOnlyList<Change> Changes,string? Refusal);

    /// <summary>"name=number;name=number", invariant decimal point. All or nothing: one bad entry refuses the whole list.</summary>
    public static IReadOnlyDictionary<string,float>? Parse(string? text,out string? refusal)
    {
        refusal=null;
        if(string.IsNullOrWhiteSpace(text)){refusal="off";return null;}
        var result=new Dictionary<string,float>(StringComparer.Ordinal);
        foreach(var entry in text.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var parts=entry.Split('=',2,StringSplitOptions.TrimEntries);
            if(parts.Length!=2){refusal="format";return null;}
            if(Values.FirstOrDefault(value=>value.Name==parts[0]) is not {} known){refusal="unknown-value";return null;}
            // No thousands separator: "0,5" must be refused, never read as 5.
            if(!float.TryParse(parts[1],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number)||!float.IsFinite(number))
            {refusal="number\t"+known.Name;return null;}
            if(number<known.Minimum||number>known.Maximum){refusal="range\t"+known.Name;return null;}
            if(!result.TryAdd(known.Name,number)){refusal="duplicate\t"+known.Name;return null;}
        }
        if(result.Count==0){refusal="format";return null;}
        return result;
    }

    /// <summary>The switch text with <paramref name="name"/> set to <paramref name="number"/>, every other entry kept. Null or the stock number
    /// removes the entry; null back = nothing left, so the switch itself goes away. An unusable old text is replaced as a whole.</summary>
    public static string? With(string? text,string name,float? number)
    {
        var known=Values.FirstOrDefault(value=>value.Name==name)??throw new ArgumentException("Unknown client value.",nameof(name));
        if(number is {} asked&&!(asked>=known.Minimum&&asked<=known.Maximum))throw new ArgumentOutOfRangeException(nameof(number));
        var values=new SortedDictionary<string,float>(StringComparer.Ordinal);
        foreach(var (key,old) in Parse(text,out _)??new Dictionary<string,float>())values[key]=old;
        values.Remove(name);
        if(number is {} wanted&&wanted!=known.StockValue)values[name]=wanted;
        return values.Count==0?null:string.Join(";",values.Select(value=>value.Key+"="+value.Value.ToString("0.######",CultureInfo.InvariantCulture)));
    }

    /// <summary>Checks everything before anything is written: the switch, the session, the exact build and the stock bytes of every value.</summary>
    public static Plan Prepare(string? text,uint build,NativeHonkTree.Session session,Func<int,int,byte[]?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if(Parse(text,out var refusal) is not {} wanted)return new([],refusal);
        // Every client places the rocks itself, so two players with different numbers would see different asteroid fields.
        if(session==NativeHonkTree.Session.Shared)return new([],"shared-online");
        var changes=new List<Change>();
        foreach(var (name,number) in wanted)
        {
            var value=Values.First(row=>row.Name==name);
            if(!value.Addresses.TryGetValue(build,out var rva))return new([],"build");
            if(!Matches(rva,value.Stock,read))return new([],"stock-bytes\t"+name);
            changes.Add(new(value,rva+value.Offset,number));
        }
        return new(changes,null);
    }

    /// <summary>The core spawner's address when its entry is the pinned one, else null (the counter then stays off).</summary>
    public static int? CoreCounter(uint build,Func<int,int,byte[]?> read)
        =>CoreSpawner(build) is {} rva&&Matches(rva,CoreSpawnerPrologue,read)?rva:null;

    private static bool Matches(int rva,string expectedHex,Func<int,int,byte[]?> read)
    {
        var expected=Convert.FromHexString(expectedHex);
        byte[]? actual;
        try{actual=read(rva,expected.Length);}catch{return false;}
        return actual is not null&&actual.AsSpan().SequenceEqual(expected);
    }

    /// <summary>Distinct cores seen by the spawner (it can be entered again for the same one). Bounded; thread-safe.</summary>
    public sealed class CoreCounterState(int capacity=65536)
    {
        private readonly HashSet<(ulong Cell,uint Index)> seen=[];
        private readonly HashSet<ulong> cells=[];
        private readonly object gate=new();
        /// <summary>True for a core not seen before; <paramref name="cores"/> and <paramref name="cellCount"/> are the totals after it.</summary>
        public bool Add(ulong cell,uint index,out int cores,out int cellCount)
        {
            lock(gate)
            {
                var added=seen.Count<capacity&&seen.Add((cell,index));
                if(added)cells.Add(cell);
                cores=seen.Count;cellCount=cells.Count;
                return added;
            }
        }
    }

    public const string RowTag="CLIENT_VALUE";
    public static string SkipRow(string reason)=>"PROBE_SKIP\tclient-values\t"+reason;
    public static string AppliedRow(Change change,bool counter)=>RowTag+"\t"+(change.Writes?"applied":"stock")+"\t"+change.Value.Name+"\t"
        +Text(change.Value.StockValue)+"\t"+Text(change.Number)+"\tcounter="+(counter?"on":"off");
    /// <summary>Totals only, no addresses: the count is the result of the test run.</summary>
    public static string CoreRow(int cores,int cells)=>RowTag+"_CORE\tcores="+cores.ToString(CultureInfo.InvariantCulture)+"\tcells="+cells.ToString(CultureInfo.InvariantCulture);
    private static string Text(float number)=>number.ToString("R",CultureInfo.InvariantCulture);
}
