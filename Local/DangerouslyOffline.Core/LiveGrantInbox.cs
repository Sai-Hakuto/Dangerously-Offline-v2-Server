using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Add an amount to the balance, set the balance to a target total, or fill the ship locker to a quantity (fill-locker).</summary>
public enum LiveGrantMode { Add, SetTotal, Fill, Powerplay }

/// <summary>
/// One edo-live-grant/1 request (TEST CONVENIENCE for an owner's private world, TEST-CHEATS.md section 1b):
/// <c>{"schema":"edo-live-grant/1","command":"grant-credits"|"grant-arx","amount":N}</c> or
/// <c>{"schema":"edo-live-grant/1","command":"set-credits"|"set-arx","total":N}</c> or
/// <c>{"schema":"edo-live-grant/1","command":"fill-locker","quantity":N}</c> (TEST-CHEATS.md section 6), optionally with <c>"accountId"</c>
/// (it must name the running game's account). Unknown or duplicate fields are refused, and so is a value field of another command.
/// </summary>
/// <para>Powerplay (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0 D10): <c>{"schema":"edo-live-grant/1","command":"powerplay-&lt;end-lock|set-merits|snapshot|restore|pledge|leave&gt;","value":N}</c>
/// (value: merits for set-merits, the power id for pledge, 0 otherwise).</para>
public sealed record LiveGrantRequest(TestGrantKind Kind,LiveGrantMode Mode,long Value,string? AccountId=null)
{
    public const string Schema="edo-live-grant/1";
    public const int MaximumBytes=4096;
    public const string FillLocker="fill-locker";
    public const string PowerplayPrefix="powerplay-";
    /// <summary>The Powerplay administrator command (Mode Powerplay only).</summary>
    public string? PowerplayCommand{get;init;}
    public string Command=>Mode==LiveGrantMode.Powerplay?PowerplayPrefix+PowerplayCommand:Mode==LiveGrantMode.Fill?FillLocker:(Mode==LiveGrantMode.Add?"grant-":"set-")+(Kind==TestGrantKind.Credits?"credits":"arx");
    /// <summary>The JSON member that carries <see cref="Value"/>.</summary>
    public string ValueField=>Mode switch{LiveGrantMode.Add=>"amount",LiveGrantMode.SetTotal=>"total",LiveGrantMode.Powerplay=>"value",_=>"quantity"};

    public static LiveGrantRequest Create(string command,long value,string? accountId=null)
    {
        if(command.StartsWith(PowerplayPrefix,StringComparison.Ordinal))
        {
            var powerplay=new LiveGrantRequest(TestGrantKind.Powerplay,LiveGrantMode.Powerplay,value,accountId){PowerplayCommand=command[PowerplayPrefix.Length..]};
            powerplay.Validate();return powerplay;
        }
        var (kind,mode)=command switch
        {
            "grant-credits"=>(TestGrantKind.Credits,LiveGrantMode.Add),"grant-arx"=>(TestGrantKind.Arx,LiveGrantMode.Add),
            "set-credits"=>(TestGrantKind.Credits,LiveGrantMode.SetTotal),"set-arx"=>(TestGrantKind.Arx,LiveGrantMode.SetTotal),
            FillLocker=>(TestGrantKind.Locker,LiveGrantMode.Fill),
            _=>throw new InvalidDataException("Unknown live grant command; use grant-credits, grant-arx, set-credits, set-arx or fill-locker.")
        };
        var request=new LiveGrantRequest(kind,mode,value,accountId);request.Validate();return request;
    }
    /// <summary>Bounds that need no state: add 1..maximum, set 0..maximum, fill-locker 1..100, an optional plain account id.</summary>
    public void Validate()
    {
        if((Kind==TestGrantKind.Locker)!=(Mode==LiveGrantMode.Fill))throw new InvalidDataException("Only fill-locker fills the ship locker.");
        if((Kind==TestGrantKind.Powerplay)!=(Mode==LiveGrantMode.Powerplay))throw new InvalidDataException("Only a powerplay-* command changes the Powerplay ledger.");
        if(Mode==LiveGrantMode.Powerplay)
        {
            if(!NativePowerplayPledge.AdminCommands.Contains(PowerplayCommand))throw new InvalidDataException("Unknown Powerplay command; use powerplay-"+string.Join(", powerplay-",NativePowerplayPledge.AdminCommands)+".");
            if(Value<0||Value>NativePowerplayAssignments.MaximumMerits)throw new InvalidDataException("The Powerplay value is out of range.");
        }
        else if(Mode==LiveGrantMode.Fill)NativeOnFootVendorServices.RequireFillQuantity(Value);
        else if(Mode==LiveGrantMode.Add)TestGrants.RequireAmount(Kind,Value);else TestGrants.RequireTotal(Kind,Value);
        if(AccountId is {} id&&(id.Length is 0 or >128||id.Any(character=>char.IsControl(character)||char.IsWhiteSpace(character))))
            throw new InvalidDataException("The live grant account id is invalid.");
    }
    public byte[] ToJson()
    {
        using var buffer=new MemoryStream();
        using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();writer.WriteString("schema",Schema);writer.WriteString("command",Command);writer.WriteNumber(ValueField,Value);
            if(AccountId is not null)writer.WriteString("accountId",AccountId);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }
    public static LiveGrantRequest Parse(ReadOnlySpan<byte> json)
    {
        if(json.Length is 0 or >MaximumBytes)throw new InvalidDataException("The live grant request is empty or larger than 4096 bytes.");
        using var document=JsonDocument.Parse(json.ToArray(),new JsonDocumentOptions{MaxDepth=4});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("The live grant request must be a JSON object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);string? schema=null,command=null,account=null;long? amount=null,total=null,quantity=null,number=null;
        foreach(var property in root.EnumerateObject())
        {
            if(!seen.Add(property.Name))throw new InvalidDataException("Duplicate live grant field: "+property.Name+".");
            switch(property.Name)
            {
                case "schema":schema=Text(property);break;
                case "command":command=Text(property);break;
                case "accountId":account=Text(property);break;
                case "amount":amount=Integer(property);break;
                case "total":total=Integer(property);break;
                case "quantity":quantity=Integer(property);break;
                case "value":number=Integer(property);break;
                default:throw new InvalidDataException("Unknown live grant field: "+property.Name+".");
            }
        }
        if(schema!=Schema)throw new InvalidDataException("The live grant schema must be "+Schema+".");
        if(command?.StartsWith(PowerplayPrefix,StringComparison.Ordinal)==true)
        {
            if(amount is not null||total is not null||quantity is not null)throw new InvalidDataException("A powerplay command takes \"value\" only.");
            return Create(command,number??0,account);
        }
        if(number is not null)throw new InvalidDataException("Only a powerplay command takes \"value\".");
        var mode=command==FillLocker?LiveGrantMode.Fill:command?.StartsWith("set-",StringComparison.Ordinal)==true?LiveGrantMode.SetTotal:LiveGrantMode.Add;
        var value=mode switch
        {
            LiveGrantMode.Add=>total is null&&quantity is null?amount:throw new InvalidDataException("A grant command takes \"amount\" only."),
            LiveGrantMode.SetTotal=>amount is null&&quantity is null?total:throw new InvalidDataException("A set command takes \"total\" only."),
            _=>amount is null&&total is null?quantity:throw new InvalidDataException("fill-locker takes \"quantity\" only.")
        };
        return Create(command??throw new InvalidDataException("The live grant command is missing."),
            value??throw new InvalidDataException("The live grant value is missing."),account);
    }
    private static string Text(JsonProperty property)=>property.Value.ValueKind==JsonValueKind.String
        ?property.Value.GetString()!:throw new InvalidDataException("Live grant field "+property.Name+" must be a string.");
    private static long Integer(JsonProperty property)=>property.Value.ValueKind==JsonValueKind.Number&&property.Value.TryGetInt64(out var value)
        ?value:throw new InvalidDataException("Live grant field "+property.Name+" must be an integer.");
}

/// <summary>
/// Balances before and after one applied request (fill-locker: the ship locker's total units); <see cref="Backup"/> is null when nothing changed.
/// <see cref="Locker"/> is the per-list summary of a fill-locker request (null for the balance grants).
/// </summary>
public sealed record LiveGrantResult(long Previous,long Current,string? Backup)
{
    public IReadOnlyList<LockerFillCategory>? Locker{get;init;}
    /// <summary>The Powerplay summary (JSON text) of a powerplay-* command; null otherwise.</summary>
    public string? Powerplay{get;init;}
}

/// <summary>
/// The live test-grant channel (TEST CONVENIENCE, TEST-CHEATS.md section 1b). The owner's Tool drops one request file into
/// <c>&lt;workspace&gt;/cheat-inbox/</c>; the in-process runtime that owns the workspace polls it and applies each request through
/// its own data authority (the same store transaction and save commit as native/grant-credits), so no second writer ever touches
/// state.json while the game runs.
/// <list type="bullet">
/// <item>At most once: a request is claimed by renaming it into <c>processing/</c> before anything is applied, and its outcome is
/// written to <c>processed/&lt;id&gt;.json</c>. A claim left by a crash is reported <c>interrupted-not-retried</c>, never re-applied.
/// A request id that already has an outcome is refused.</item>
/// <item>A request waits in the inbox while <c>ready(kind)</c> is false. The runtime passes <see cref="MainMenuGate"/>: credits wait
/// for the main menu, where the next Continue reloads the commander from the server (a credit grant during flight would make the
/// client's remembered balance differ from the server's, and every purchase, which reports the client's finalCredits, would be refused
/// until then); ARX applies at once.</item>
/// <item>The timer runs on the thread pool, never on the game thread; a tick is skipped while the previous one runs; nothing
/// happens until the inbox directory exists.</item>
/// </list>
/// </summary>
public sealed class LiveGrantInbox : IDisposable
{
    public const string DirectoryName="cheat-inbox";
    public const string ResultSchema="edo-live-grant-result/1";
    private const int BatchLimit=16;
    private readonly Func<LiveGrantRequest,Task<LiveGrantResult>> apply;
    private readonly Func<TestGrantKind,bool> ready;
    private readonly TimeProvider clock;
    private Timer? timer;
    private int running;
    private bool recovered;
    public string InboxPath{get;}
    public string ProcessingPath=>Path.Combine(InboxPath,"processing");
    public string ProcessedPath=>Path.Combine(InboxPath,"processed");

    public LiveGrantInbox(string workspace,Func<LiveGrantRequest,Task<LiveGrantResult>> apply,Func<TestGrantKind,bool> ready,TimeProvider? clock=null)
    {
        InboxPath=Path.Combine(LocalPaths.Directory(workspace),DirectoryName);
        this.apply=apply;this.ready=ready;this.clock=clock??TimeProvider.System;
    }
    /// <summary>
    /// The runtime's gate. Credits only at the main menu (see the class remarks). ARX at any time: no client request reports an ARX
    /// balance for the server to compare (shipyard/livery/order is charged by price), and the store re-reads user/arcs/balance when it
    /// opens. fill-locker also waits for the main menu: the client reads the ship locker only from GET commander/savegame (on Continue);
    /// no push re-reads it (PUSH-CHANNEL.md), so the next Continue is the first point where the client shows the filled locker.
    /// </summary>
    public static Func<TestGrantKind,bool> MainMenuGate(Func<bool> atMainMenu)=>kind=>kind is TestGrantKind.Arx or TestGrantKind.Powerplay||atMainMenu();
    /// <summary>Starts polling every <paramref name="interval"/> on the thread pool.</summary>
    public void Start(TimeSpan interval)
    {
        if(timer is not null)throw new InvalidOperationException("The live grant inbox is already polling.");
        timer=new Timer(_=>Tick(),null,interval,interval);
    }
    private void Tick()
    {
        if(Interlocked.Exchange(ref running,1)!=0)return;
        _=Task.Run(async()=>
        {
            try{await ProcessOnceAsync().ConfigureAwait(false);}
            catch(Exception error){OfflineDiagnostics.Current?.Write("error","cheat.inbox","live-grant.poll.failed","Live grant inbox poll failed.",exception:error);}
            finally{Volatile.Write(ref running,0);}
        });
    }
    /// <summary>One poll: recovers interrupted claims once, then applies up to 16 waiting requests whose gate is open, in arrival
    /// order, i.e. request-name order (a held request stays in the inbox). Returns the number of requests that reached an outcome in this call.</summary>
    public async Task<int> ProcessOnceAsync()
    {
        if(!Directory.Exists(InboxPath))return 0;
        var completed=0;
        if(!recovered){completed+=Recover();recovered=true;}
        var waiting=new DirectoryInfo(InboxPath).EnumerateFiles("*.json",SearchOption.TopDirectoryOnly)
            .Where(file=>ValidId(Path.GetFileNameWithoutExtension(file.Name)))
            .OrderBy(file=>file.Name,StringComparer.Ordinal).ToArray(); // Tool ids start with a UTC timestamp: name order is arrival order
        var applied=0;
        foreach(var file in waiting)
        {
            if(applied>=BatchLimit)break;
            // A request that cannot be read or parsed is processed (rejected) at once; a valid one waits for its gate.
            if(Peek(file.FullName) is {} kind&&!ready(kind))continue;
            if(await ProcessAsync(file.FullName).ConfigureAwait(false))applied++;
        }
        return completed+applied;
    }
    private async Task<bool> ProcessAsync(string file)
    {
        var id=Path.GetFileNameWithoutExtension(file);
        Directory.CreateDirectory(ProcessingPath);Directory.CreateDirectory(ProcessedPath);
        var claim=Path.Combine(ProcessingPath,id+".json");
        try{File.Move(file,claim);}
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("warning","cheat.inbox","live-grant.claim.failed","A live grant request could not be claimed; it stays in the inbox.",
                new Dictionary<string,string?>{["requestId"]=id},error);
            return false;
        }
        // Claimed: from here the request is never applied again, whatever happens.
        var outcome=new Outcome(id);
        try
        {
            if(File.Exists(OutcomePath(id)))throw new InvalidDataException("A live grant with this request id was already processed.");
            var bytes=ReadBounded(claim);
            var request=LiveGrantRequest.Parse(bytes);outcome.Request=request;
            var result=await apply(request).ConfigureAwait(false);
            outcome.Status=result.Backup is null?"unchanged":"applied";outcome.Result=result;
        }
        catch(Exception error)when(error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {outcome.Status="rejected";outcome.Error=error.Message;}
        catch(Exception error){outcome.Status="failed";outcome.Error=error.GetType().Name+": "+error.Message;}
        try{Finish(claim,outcome);}
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            // The request is consumed either way; its claim stays in processing/ and is reported at the next start. Make the
            // real result visible now, because that later report cannot know whether it was applied.
            OfflineDiagnostics.Current?.Write("critical","cheat.inbox","live-grant.outcome.unwritten","A live grant outcome could not be written.",
                new Dictionary<string,string?>{["requestId"]=id,["status"]=outcome.Status,["previous"]=outcome.Result?.Previous.ToString(CultureInfo.InvariantCulture),
                    ["current"]=outcome.Result?.Current.ToString(CultureInfo.InvariantCulture),["backup"]=outcome.Result?.Backup},error);
        }
        return true;
    }
    /// <summary>Claims left by an interrupted run: reported, never re-applied (the backup files are the audit trail).</summary>
    private int Recover()
    {
        if(!Directory.Exists(ProcessingPath))return 0;
        var count=0;
        foreach(var claim in Directory.EnumerateFiles(ProcessingPath,"*.json",SearchOption.TopDirectoryOnly).ToArray())
        {
            var id=Path.GetFileNameWithoutExtension(claim);if(!ValidId(id))continue;
            Directory.CreateDirectory(ProcessedPath);
            Finish(claim,new Outcome(id){Status="interrupted-not-retried",
                Error="The game stopped while this request was being applied. It was not retried; compare the balance and inventory-backups before sending it again."});
            count++;
        }
        return count;
    }
    private void Finish(string claim,Outcome outcome)
    {
        var target=OutcomePath(outcome.Id);
        // A duplicate id keeps the first outcome; the refusal is recorded beside it.
        if(File.Exists(target))target=Path.Combine(ProcessedPath,outcome.Id+".duplicate-"+Guid.NewGuid().ToString("N")+".json");
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {file.Write(outcome.ToJson(clock.GetUtcNow()));file.Flush(true);}
        File.Move(temporary,target);
        File.Delete(claim);
        var fields=new Dictionary<string,string?>{["requestId"]=outcome.Id,["status"]=outcome.Status,["command"]=outcome.Request?.Command,
            ["value"]=outcome.Request?.Value.ToString(CultureInfo.InvariantCulture),["previous"]=outcome.Result?.Previous.ToString(CultureInfo.InvariantCulture),
            ["current"]=outcome.Result?.Current.ToString(CultureInfo.InvariantCulture),["backup"]=outcome.Result?.Backup,["error"]=outcome.Error};
        OfflineDiagnostics.Current?.Write(outcome.Status is "applied" or "unchanged"?"info":"warning","cheat.inbox","live-grant."+outcome.Status,
            "Owner live grant request processed.",fields);
    }
    private static TestGrantKind? Peek(string path)
    {
        try{return LiveGrantRequest.Parse(ReadBounded(path)).Kind;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException){return null;}
    }
    private static byte[] ReadBounded(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length is 0 or >LiveGrantRequest.MaximumBytes)throw new InvalidDataException("The live grant request is empty or larger than 4096 bytes.");
        var bytes=new byte[file.Length];file.ReadExactly(bytes);return bytes;
    }
    public string OutcomePath(string id)=>Path.Combine(ProcessedPath,id+".json");
    /// <summary>Request ids are 1..64 ASCII letters, digits or '-' (the Tool uses "&lt;UTC yyyyMMddHHmmssfffffff&gt;-&lt;guid&gt;").</summary>
    public static bool ValidId(string id)=>id.Length is >0 and <=64&&id.All(character=>char.IsAsciiLetterOrDigit(character)||character=='-');

    /// <summary>
    /// Tool side: drops one request into <paramref name="workspace"/>'s inbox and returns its id. Only a file is written; the store is
    /// never opened. The inbox gets an inheritable low integrity label and the request a low label before its atomic rename to
    /// <c>.json</c>, so the low-integrity AppContainer game can claim (move) it. The workspace must already hold state.json.
    /// </summary>
    private static long lastEnqueueTicks;
    public static string Enqueue(string workspace,LiveGrantRequest request)
    {
        request.Validate();
        var root=LocalPaths.Directory(workspace);
        if(!File.Exists(Path.Combine(root,"state.json")))throw new ArgumentException("The --data directory is not an offline workspace (no state.json).");
        var inbox=Path.Combine(root,DirectoryName);
        Directory.CreateDirectory(inbox);
        inbox=LocalPaths.Directory(inbox); // refuses a reparse point planted as the inbox before it is labelled
        if(!IntegrityLabel.IsLow(inbox))IntegrityLabel.SetLow(inbox,inheritable:true);
        // Strictly increasing within this process, so two requests dropped in the same clock tick keep their order.
        long ticks,last;
        do{last=Volatile.Read(ref lastEnqueueTicks);ticks=Math.Max(DateTime.UtcNow.Ticks,last+1);}
        while(Interlocked.CompareExchange(ref lastEnqueueTicks,ticks,last)!=last);
        var id=new DateTime(ticks,DateTimeKind.Utc).ToString("yyyyMMddHHmmssfffffff",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N");
        var temporary=Path.Combine(inbox,id+".tmp");
        try
        {
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(request.ToJson());file.Flush(true);}
            IntegrityLabel.SetLow(temporary);
            File.Move(temporary,Path.Combine(inbox,id+".json"));
        }
        finally{if(new FileInfo(temporary).Exists)File.Delete(temporary);}
        return id;
    }
    public static string OutcomePath(string workspace,string id)=>Path.Combine(LocalPaths.Directory(workspace),DirectoryName,"processed",id+".json");

    public void Dispose(){timer?.Dispose();timer=null;}

    private sealed class Outcome(string id)
    {
        internal string Id{get;}=id;
        internal string Status="failed";
        internal LiveGrantRequest? Request;
        internal LiveGrantResult? Result;
        internal string? Error;
        internal byte[] ToJson(DateTimeOffset now)
        {
            using var buffer=new MemoryStream();
            using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Indented=true}))
            {
                writer.WriteStartObject();
                writer.WriteString("schema",ResultSchema);writer.WriteString("id",Id);writer.WriteString("status",Status);
                writer.WriteString("processedAt",now.ToString("O",CultureInfo.InvariantCulture));
                if(Request is not null){writer.WriteString("command",Request.Command);writer.WriteNumber(Request.ValueField,Request.Value);}
                if(Result is not null)
                {
                    writer.WriteNumber("previous",Result.Previous);writer.WriteNumber("current",Result.Current);
                    if(Result.Backup is null)writer.WriteNull("backup");else writer.WriteString("backup",Result.Backup);
                    if(Result.Locker is {} lists)
                    {
                        writer.WriteStartObject("locker");
                        foreach(var list in lists)
                        {
                            writer.WriteStartObject(list.List);
                            writer.WriteNumber("catalogueRows",list.CatalogueRows);
                            if(list.Capacity is {} capacity)writer.WriteNumber("capacity",capacity);else writer.WriteNull("capacity");
                            writer.WriteNumber("unitsBefore",list.UnitsBefore);writer.WriteNumber("unitsAfter",list.UnitsAfter);
                            writer.WriteNumber("rowsRaised",list.RowsRaised);writer.WriteNumber("rowsBelowQuantity",list.RowsBelowQuantity);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndObject();
                    }
                    if(Result.Powerplay is {} powerplay){writer.WritePropertyName("powerplay");writer.WriteRawValue(powerplay);}
                }
                if(Error is not null)writer.WriteString("error",Error);
                writer.WriteEndObject();
            }
            return buffer.ToArray();
        }
    }
}
