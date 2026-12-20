using System.Buffers;
using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>A commit of player relief: the cumulative tonnes after it, in the hour it happened. It counts from the next hour boundary (spec 2.2), so a window already running keeps its price.</summary>
internal readonly record struct DirectorReliefCommit(long Hour,int Units);

/// <summary>One event of the stored layer: the event, and what only the stored layer knows about it (spec 5.1).</summary>
internal sealed record DirectorStored
{
    public required DirectorEvent Event{get;init;}
    public DirectorChapter? Chapter{get;init;}
    /// <summary>The relief target in tonnes, fixed at the first relief so a later pack or state cannot move it (0: none yet).</summary>
    public int Gap{get;init;}
    public IReadOnlyList<DirectorReliefCommit> Commits{get;init;}=[];
    /// <summary>The twist taken: 0 none, else 1 + <see cref="DirectorTwistKind"/>.</summary>
    public int Twist{get;init;}
    public long TwistAt{get;init;}
    public int Depth{get;init;}
    public string Parent{get;init;}="";
    /// <summary>How it ended early: 'p' players, 't' a twist, 'd' a developer, 0 by its shape.</summary>
    public char How{get;init;}
    /// <summary>A reverse-twist child: its kind is <see cref="DirectorKindTable.Reversed"/>.</summary>
    public bool Reversed{get;init;}
    public int Units=>Commits.Count>0?Commits[^1].Units:0;
    public double Relief=>Gap>0?Math.Min(1,Units/(double)Gap):0;
    // Mission kills and cargo share this legacy counter. Only report progress, never label it tonnes.
    internal int Progress(double resolveShare)=>How=='p'?100:Math.Clamp((int)Math.Floor(Math.Min(1,Relief/resolveShare)*100),0,99);
    /// <summary>This row with its event's relief schedule derived from <see cref="Commits"/> and <see cref="Gap"/>.</summary>
    public DirectorStored Scheduled()=>this with{Event=Event with{ReliefSteps=Gap<=0?[]:Commits.Select(commit=>new DirectorReliefStep((commit.Hour+1)*3600,Math.Min(1,commit.Units/(double)Gap))).ToArray()}};
}
/// <summary>A row of the recent ring (spec 5.2): the pace caps and the anti-repetition read it.</summary>
internal readonly record struct DirectorPaceEntry(string Kind,ulong System,long Onset,DirectorTier Tier);
/// <summary>The stored layer as read from or written to <see cref="DatabaseState.Director"/>.</summary>
internal sealed record DirectorStoreData(long Hour,IReadOnlyList<DirectorStored> Rows,IReadOnlyList<DirectorPaceEntry> History)
{
    internal static DirectorStoreData Empty{get;}=new(0,[],[]);
    internal IReadOnlyList<string> StartedWars{get;init;}=[];
}

/// <summary>
/// The codec of <see cref="DatabaseState.Director"/> (<c>edo-director/1</c>, spec 5.2, short keys, written and read by hand for NativeAOT). As built the shape differs from the spec's example:
/// the cell is not stored (it follows from the system), "d" is the duration and "r" the relief commits, because a commit must not be read as one current value. A row that fails validation
/// (an unknown kind, a system the pack no longer lists, a bad number) is skipped and dropped at the next write, never fatal (spec 5.3).
/// </summary>
internal static class DirectorStoreCodec
{
    private const int Version=1;
    internal static JsonElement Write(DirectorStoreData data)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v",Version);writer.WriteNumber("k",data.Hour);
            if(data.StartedWars.Count>0)
            {
                writer.WriteStartArray("wars");
                foreach(var id in data.StartedWars)writer.WriteStringValue(id);
                writer.WriteEndArray();
            }
            writer.WriteStartArray("e");
            foreach(var row in data.Rows)WriteRow(writer,row);
            writer.WriteEndArray();
            writer.WriteStartArray("h");
            foreach(var entry in data.History)
            {
                writer.WriteStartObject();
                writer.WriteString("kd",entry.Kind);writer.WriteNumber("sy",entry.System);writer.WriteNumber("t0",entry.Onset);writer.WriteNumber("tr",(int)entry.Tier);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using var document=JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
    private static void WriteRow(Utf8JsonWriter writer,DirectorStored row)
    {
        var item=row.Event;
        writer.WriteStartObject();
        writer.WriteString("id",item.Id);writer.WriteString("kd",item.Kind.Id);writer.WriteNumber("sy",item.System);
        writer.WriteNumber("t0",item.Onset);writer.WriteNumber("d",item.DurationHours);writer.WriteString("sd",item.Seed.ToString("x16",CultureInfo.InvariantCulture));
        writer.WriteNumber("s",item.Severity);writer.WriteString("sh",item.Shape.ToString().ToLowerInvariant());writer.WriteString("a",item.Origin.ToString());
        if(item.TargetMarket!=0)writer.WriteNumber("mk",item.TargetMarket);
        if(row.Reversed)writer.WriteNumber("rv",1);
        if(row.Parent.Length>0)writer.WriteString("p",row.Parent);
        if(row.Chapter is {} chapter)
        {
            writer.WriteStartObject("chapter");
            writer.WriteString("root",chapter.Root);writer.WriteString("path",chapter.Path);
            writer.WriteString("cause",chapter.Cause);writer.WriteString("finish",chapter.Finish);
            if(chapter.PriorPercent>0)writer.WriteNumber("priorPct",chapter.PriorPercent);
            if(chapter.Wartime)
            {
                writer.WriteString("front",chapter.Front);
                writer.WriteString("a",chapter.A);writer.WriteString("b",chapter.B);
            }
            writer.WriteEndObject();
        }
        if(row.Depth>0)writer.WriteNumber("dp",row.Depth);
        if(row.Gap>0)writer.WriteNumber("g",row.Gap);
        if(row.Commits.Count>0)
        {
            writer.WriteStartArray("r");
            foreach(var commit in row.Commits){writer.WriteStartArray();writer.WriteNumberValue(commit.Hour);writer.WriteNumberValue(commit.Units);writer.WriteEndArray();}
            writer.WriteEndArray();
        }
        if(row.Twist>0){writer.WriteNumber("x",row.Twist);writer.WriteNumber("xt",row.TwistAt);}
        if(item.Aftershock>0)writer.WriteNumber("as",item.Aftershock);
        if(item.EarlyEnd>0)writer.WriteNumber("end",item.EarlyEnd);
        if(row.How!='\0')writer.WriteString("how",row.How.ToString());
        writer.WriteEndObject();
    }
    /// <param name="table">The kinds an entry may name.</param>
    /// <param name="find">The populated system of an address (null: not in the pack).</param>
    internal static DirectorStoreData Read(JsonElement element,DirectorKindTable table,Func<ulong,DirectorSystem?> find,Func<double,DirectorTier> tierOf,int cellLy)
    {
        if(element.ValueKind!=JsonValueKind.Object||!Whole(element,"v",out var version)||version!=Version)return DirectorStoreData.Empty;
        var rows=new List<DirectorStored>();
        if(element.TryGetProperty("e",out var events)&&events.ValueKind==JsonValueKind.Array)
            foreach(var entry in events.EnumerateArray())if(TryRead(entry,table,find,tierOf,cellLy) is {} row)rows.Add(row);
        var history=new List<DirectorPaceEntry>();
        if(element.TryGetProperty("h",out var ring)&&ring.ValueKind==JsonValueKind.Array)
            foreach(var entry in ring.EnumerateArray())
            {
                if(entry.ValueKind!=JsonValueKind.Object||Word(entry,"kd") is not {Length:>0} kind||!Whole(entry,"sy",out var system)||system<=0||!Whole(entry,"t0",out var onset)||!Whole(entry,"tr",out var tier)||tier is <0 or >3)continue;
                history.Add(new(kind,(ulong)system,onset,(DirectorTier)tier));
            }
        var hour=element.TryGetProperty("k",out var k)&&k.ValueKind==JsonValueKind.Number&&k.TryGetInt64(out var value)?value:0;
        var wars=new SortedSet<string>(StringComparer.Ordinal);
        if(element.TryGetProperty("wars",out var keys)&&keys.ValueKind==JsonValueKind.Array)
            foreach(var key in keys.EnumerateArray())
                if(key.ValueKind==JsonValueKind.String&&key.GetString() is {} id&&DirectorChapter.WarId(id))wars.Add(id);
        return new DirectorStoreData(hour,rows,history){StartedWars=wars.ToArray()};
    }
    private static string? Word(JsonElement item,string name)=>item.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    private static bool Whole(JsonElement item,string name,out long value){value=0;return item.TryGetProperty(name,out var member)&&member.ValueKind==JsonValueKind.Number&&member.TryGetInt64(out value);}
    private static long Optional(JsonElement item,string name)=>Whole(item,name,out var value)?value:0;
    private static DirectorStored? TryRead(JsonElement item,DirectorKindTable table,Func<ulong,DirectorSystem?> find,Func<double,DirectorTier> tierOf,int cellLy)
    {
        try
        {
            if(item.ValueKind!=JsonValueKind.Object||Word(item,"id") is not {Length:>0} id||Word(item,"kd") is not {Length:>0} kd||Word(item,"sd") is not {Length:16} seedText||Word(item,"sh") is not {} shapeText||Word(item,"a") is not {Length:1} origin)return null;
            if(!Whole(item,"sy",out var addressNumber)||addressNumber<=0||!Whole(item,"t0",out var onset)||!Whole(item,"d",out var duration)||duration is <1 or >DirectorKindTable.MaxDurationHours)return null;
            if(!item.TryGetProperty("s",out var severity)||severity.ValueKind!=JsonValueKind.Number||!severity.TryGetDouble(out var strength)||!double.IsFinite(strength)||strength is <=0 or >1)return null;
            if(!ulong.TryParse(seedText,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var seed)||DirectorKindTable.ParseShape(shapeText) is not {} shape||find((ulong)addressNumber) is not {} system)return null;
            var reversed=Optional(item,"rv")==1;
            if((reversed?table.Reversed(kd):table.Find(kd)) is not {} kind)return null;
            var commits=new List<DirectorReliefCommit>();
            if(item.TryGetProperty("r",out var relief))
            {
                if(relief.ValueKind!=JsonValueKind.Array)return null;
                foreach(var step in relief.EnumerateArray())
                {
                    if(step.ValueKind!=JsonValueKind.Array||step.GetArrayLength()!=2||step[0].ValueKind!=JsonValueKind.Number||step[1].ValueKind!=JsonValueKind.Number||!step[0].TryGetInt64(out var hour)||!step[1].TryGetInt32(out var units)||units<0)return null;
                    commits.Add(new(hour,units));
                }
            }
            var twist=(int)Optional(item,"x");
            if(twist is <0 or >5)return null;
            var how=Word(item,"how") is {Length:1} word?word[0]:'\0';
            var built=new DirectorEvent(id,kind,DirectorCell.At(system.X,system.Y,system.Z,cellLy),system.Address,system.X,system.Y,system.Z,onset,(int)duration,strength,tierOf(strength),shape,seed,origin[0])
                {TargetMarket=(ulong)Math.Max(0,Optional(item,"mk")),EarlyEnd=Optional(item,"end"),Aftershock=Optional(item,"as")};
            DirectorChapter? chapter=null;
            if(item.TryGetProperty("chapter",out var ch)&&ch.ValueKind==JsonValueKind.Object)
            {
                var candidate=new DirectorChapter(Word(ch,"root")??"",Word(ch,"path")??"",Word(ch,"cause")??"",
                    Word(ch,"a")??"",Word(ch,"b")??"",Word(ch,"finish")??"",Word(ch,"front")??"",
                    Optional(ch,"priorPct") is >0 and <=100?(int)Optional(ch,"priorPct"):0);
                if(candidate.Valid(kd,table))chapter=candidate;
            }
            return new DirectorStored{Event=built,Chapter=chapter,Gap=(int)Math.Clamp(Optional(item,"g"),0,int.MaxValue),Commits=commits,Twist=twist,TwistAt=Optional(item,"xt"),Depth=(int)Math.Clamp(Optional(item,"dp"),0,16),Parent=Word(item,"p")??"",How=how,Reversed=reversed}.Scheduled();
        }
        catch(Exception error)when(error is FormatException or InvalidOperationException or OverflowException or JsonException)
        {return null;}
    }
}
